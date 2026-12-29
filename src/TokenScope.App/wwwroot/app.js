import { formatTokens as tokenAmount, resetLabel, modelSeries, localZone, sourceCoverage, liveQuota, waitSteps, waitNote } from "./t3-dashboard.js";
import { createTodaySubagents } from "./today-subagents.js";
import { previewResetMatches } from "./openai-capacity.js?v=point4";
import { recentLedger } from "./openai-usage.js";
import { codexLimit, pageFigures, quotaWords } from "./quota-figures.js";
import { expandQuotaCoverage, localQuotaGapReadings, quotaHistoryForAccount, quotaHistoryReviser, quotaHistoryHasGap, loadQuotaInterruptions, markServiceBreaks } from "./quota-history-coverage.js";
import { compact, unpack } from "./last-replies.js";

const query = new URLSearchParams(location.search);
const fragment = new URLSearchParams(location.hash.replace(/^#/, ""));
const view = query.get("view") || fragment.get("view") || "full";
const token = fragment.get("token") || sessionStorage.getItem("tokenscope-token") || "";
if (token) sessionStorage.setItem("tokenscope-token", token);
const hasAuthFragment = fragment.has("token") || fragment.has("view");
if (hasAuthFragment || query.has("token")) {
  query.delete("token");
  const cleanQuery = query.toString();
  const keepHash = hasAuthFragment ? "" : location.hash;
  history.replaceState(null, "", `${location.pathname}${cleanQuery ? `?${cleanQuery}` : ""}${keepHash}`);
}
// Opening a newer instance's address in this tab only changes the fragment,
// which does not reload the page; adopt its token and start over.
window.addEventListener("hashchange", () => {
  const next = new URLSearchParams(location.hash.replace(/^#/, "")).get("token");
  if (next && next !== sessionStorage.getItem("tokenscope-token")) {
    sessionStorage.setItem("tokenscope-token", next);
    location.reload();
  }
});
document.body.dataset.view = view;
// A fresh page opens on the overview (initializeProviderSwitch in providers.js). Named here already, the
// browser does not lay out the whole OpenAI page first, card by card, only to hide it a moment later. Its
// cards get their places when it is first shown ("tokenscope:codex-shown").
if (view === "full" && !query.has("supplier") && performance.getEntriesByType("navigation")[0]?.type !== "reload")
  document.body.dataset.provider = "overview";
const overlayStrip = document.querySelector("#overlay-strip");
if (overlayStrip) overlayStrip.hidden = view !== "overlay";

const telemetryRefreshMinimumMilliseconds = 10000;
const apiRequestTimeoutMilliseconds = 30000;
const usageAnalyticsRequestTimeoutMilliseconds = 120000;
const contentAnalyticsRequestTimeoutMilliseconds = 120000;
const slowAnalyticsRetryMilliseconds = 300000;
const sessionTitleRefreshMinimumMilliseconds = 5000;
const auxiliaryRefreshMilliseconds = Object.freeze({
  visible: 60000,
  hidden: 120000,
});
const auxiliarySliceRefreshMilliseconds = Object.freeze({
  // The last day by model and the subagents of today. The counts of the periods are the overview's.
  usageSummary: 60000,
  usageCapacity: 15 * 60000,
  sessionCatalog: 10 * 60000,
});
const advancedAnalyticsRefreshMilliseconds = Object.freeze({
  active: 30000,
  idle: 120000,
});
const telemetrySliceRefreshMilliseconds = Object.freeze({
  history: 15000,
  advanced: 15000,
  quota: 60000,
});
const eventReconnectDelaysMilliseconds = Object.freeze([
  5000,
  10000,
  20000,
  30000,
]);
const eventReconnectJitterMilliseconds = 750;
const dashboardViewPreferencesKey = "tokenscope-dashboard-view-v1";
const dashboardLastGoodCacheKey = "tokenscope-dashboard-last-good-v2";
const dashboardLastGoodMaximumAgeMilliseconds = 30 * 24 * 60 * 60 * 1000;
const dashboardLastGoodWriteMilliseconds = 10 * 60 * 1000;
// The panels further down the OpenAI page. While the page stays open they are written once an hour at most.
const dashboardPanelSlices = new Set(["speed", "quotaHistory", "advancedFlow", "runway", "runwayContext", "processes"]);
const dashboardPanelWriteMilliseconds = 60 * 60 * 1000;
const dashboardPanelMaximumLength = 150000;
const staleDashboardRecoveryMessage =
  "此页面属于已结束的 TokenScope 实例，请从系统托盘重新打开仪表盘。";

function readDashboardViewPreferences() {
  try {
    const parsed = JSON.parse(localStorage.getItem(dashboardViewPreferencesKey) || "{}");
    return parsed && typeof parsed === "object" ? parsed : {};
  } catch {
    return {};
  }
}

const initialViewPreferences = readDashboardViewPreferences();
const initialDashboardMode = ["basic", "advanced"].includes(
  initialViewPreferences.dashboardMode,
)
  ? initialViewPreferences.dashboardMode
  : "basic";
document.body.dataset.dashboardMode = initialDashboardMode;

// Every slice has an entry of its own, so that a changed one is written without all the others.
function readLastGoodDashboardCache() {
  const slices = {}, own = dashboardLastGoodCacheKey + ":";
  const keep = (name, slice) => {
    const savedAt = Date.parse(slice?.savedAt);
    const usable = Number.isFinite(savedAt)
      && savedAt - Date.now() <= 24 * 60 * 60 * 1000 // later than that it was written while the clock was wrong
      && Date.now() - savedAt <= dashboardLastGoodMaximumAgeMilliseconds
      && typeof slice.requestKey === "string"
      && slice.value != null;
    if (usable) slices[name] = slice;
    return usable;
  };
  try {
    for (const key of Array.from({ length: localStorage.length }, (_, i) => localStorage.key(i))) {
      if (!key.startsWith(own)) continue;
      let usable = false;
      try { usable = keep(key.slice(own.length), JSON.parse(localStorage.getItem(key))); } catch { /* damaged */ }
      if (!usable) localStorage.removeItem(key);
    }
    const together = localStorage.getItem(dashboardLastGoodCacheKey); // one entry held them all until r38
    if (together) {
      localStorage.removeItem(dashboardLastGoodCacheKey);
      for (const [name, slice] of Object.entries(JSON.parse(together).slices ?? {}))
        if (keep(name, slice)) localStorage.setItem(own + name, JSON.stringify(slice));
    }
  } catch { /* Storage is optional. */ }
  return { version: 2, slices };
}

const lastGoodDashboardCache = readLastGoodDashboardCache();
const unwrittenDashboardSlices = new Set();
let dashboardSlicesWrittenAt = -Infinity;
const dashboardPanelWrittenAt = new Map();

const state = {
  overview: null,
  overviewError: null,
  instanceExpired: false,
  processes: null,
  processesError: null,
  usageSummary: null,
  usageSummaryError: null,
  usageSummaryLastSuccess: null,
  usageCapacity: null,
  usageCapacityError: null,
  usageCapacityLastSuccess: null,
  accountingMode: ["exact", "inclusive"].includes(
    initialViewPreferences.accountingMode,
  )
    ? initialViewPreferences.accountingMode
    : "inclusive",
  usageAnalytics: null,
  usageAnalyticsError: null,
  usageAnalyticsLastSuccess: null,
  usageTab: "projects",
  usageRangeHours: [0, 24, 168, 720].includes(initialViewPreferences.usageRangeHours)
    ? initialViewPreferences.usageRangeHours
    : 24,
  sessionCatalog: null,
  sessionCatalogError: null,
  sessionCatalogLoading: false,
  sessionCatalogRevision: 0,
  sessionCatalogRequestKey: null,
  sessionCatalogRequestController: null,
  sessionCatalogOptimistic: false,
  sessionContentSuppressed: false,
  sessionTitleRefreshTimer: null,
  sessionTitleRefreshRunning: false,
  sessionTitleRefreshQueued: false,
  sessionTitleRefreshRevision: 0,
  sessionTitleRefreshCommittedRevision: 0,
  lastSessionTitleRefresh: 0,
  sessionOffset: 0,
  sessionLimit: [25, 50, 100].includes(initialViewPreferences.sessionLimit)
    ? initialViewPreferences.sessionLimit
    : 50,
  sessionFilter: "",
  sessionSort: { key: "lastEventAt", direction: "desc" },
  sessionSortExplicit: false,
  sessionScope: initialViewPreferences.sessionScopeExplicit === true
    && ["current", "history", "all"].includes(
      initialViewPreferences.sessionScope,
    )
    ? initialViewPreferences.sessionScope
    : "all",
  sessionScopeExplicit: initialViewPreferences.sessionScopeExplicit === true,
  historySeries: null,
  historySeriesError: null,
  historySeriesLastSuccess: null,
  historySeriesRequestKey: null,
  historySeriesLoading: false,
  historySeriesInFlightRequestKey: null,
  historySeriesRefreshQueued: false,
  // A-51: opens on the last hour; a range the user picked is kept.
  historyRangeKey: glanceChartInitialRange("history").key,
  historyRangeExplicit: glanceChartInitialRange("history").explicit,
  historyCustomFrom: typeof initialViewPreferences.historyCustomFrom === "string"
    ? initialViewPreferences.historyCustomFrom
    : "",
  historyCustomTo: typeof initialViewPreferences.historyCustomTo === "string"
    ? initialViewPreferences.historyCustomTo
    : "",
  historyPlot: null,
  historySelection: null,
  speed: null,
  speedError: null,
  speedLoading: false,
  speedRequestRevision: 0,
  speedRequestHours: null,
  speedSnapshotHours: null,
  speedRefreshQueued: false,
  speedRangeHours: [1, 24, 168].includes(initialViewPreferences.speedRangeHours)
    ? initialViewPreferences.speedRangeHours : 24,
  speedPlot: [],
  speedPointIndex: -1,
  speedSelectedTime: null,
  speedScale: null,
  speedScaleHours: null,
  speedBucketMilliseconds: 0,
  advancedFlow: null,
  advancedFlowError: null,
  advancedFlowLoading: false,
  advancedFlowRequestKey: null,
  advancedFlowLastSuccess: null,
  advancedFlowRangeKey: ["60", "300", "900", "3600", "86400", "604800", "custom"]
    .includes(initialViewPreferences.advancedFlowRangeKey)
    ? initialViewPreferences.advancedFlowRangeKey
    : "300",
  advancedFlowRangeSeconds: Number(initialViewPreferences.advancedFlowRangeKey) || 300,
  advancedFlowCustomFrom:
    typeof initialViewPreferences.advancedFlowCustomFrom === "string"
      ? initialViewPreferences.advancedFlowCustomFrom
      : "",
  advancedFlowCustomTo:
    typeof initialViewPreferences.advancedFlowCustomTo === "string"
      ? initialViewPreferences.advancedFlowCustomTo
      : "",
  advancedFlowBucketSeconds: 5,
  advancedFlowGroupBy: "none",
  advancedFlowFilterKind: "none",
  advancedFlowFilterValue: "",
  advancedFlowPlot: [],
  advancedFlowPointIndex: -1,
  advancedFlowSelectedTime: null,
  advancedFlowScale: null,
  advancedFlowScaleKey: null,
  advancedFlowSlots: null,
  runway: null,
  runwayError: null,
  runwayRequestKey: null,
  runwayLastSuccess: null,
  runwaySessionId: "",
  runwayContext: { sessionId: "", request: null, snapshot: null, error: null },
  quotaHistory: null,
  quotaHistoryError: null,
  quotaHistoryFailedKey: null,
  quotaHistoryFailedAt: 0,
  quotaHistoryLoading: false,
  quotaHistoryRequestRevision: 0,
  quotaHistoryRequestKey: null,
  quotaHistorySnapshotRequestKey: null,
  quotaHistoryRefreshQueued: false,
  quotaHistoryLastSuccess: 0,
  quotaHistoryRenderedWidth: 0,
  // A-51: opens on the last day; a range the user picked is kept.
  quotaHistoryRangeKey: glanceChartInitialRange("quota").key,
  quotaHistoryRangeExplicit: glanceChartInitialRange("quota").explicit,
  quotaHistoryCustomFrom: typeof initialViewPreferences.quotaHistoryCustomFrom === "string"
    ? initialViewPreferences.quotaHistoryCustomFrom
    : "",
  quotaHistoryCustomTo: typeof initialViewPreferences.quotaHistoryCustomTo === "string"
    ? initialViewPreferences.quotaHistoryCustomTo
    : "",
  quotaHistoryWindow: "primary",
  quotaHistoryPlot: [],
  quotaHistoryBoundaries: null,
  usageReport: null,
  usageReportError: null,
  usageReportPath: null,
  usageReportLoading: false,
  usageReportRevision: 0,
  advancedAnalyticsLoading: false,
  advancedAnalyticsRefreshQueued: false,
  advancedAnalyticsTimer: null,
  deferredAnalysisTimer: null,
  otel: null,
  otelError: null,
  otelLastSuccess: null,
  otelConfigWizard: {
    preview: null,
    backupPath: null,
    currentSha256: null,
    busy: false,
    lastAction: null,
  },
  contentAnalytics: null,
  contentAnalyticsError: null,
  contentAnalyticsLastSuccess: null,
  contentSessions: null,
  contentSessionsError: null,
  contentSessionsLastSuccess: null,
  compatibility: null,
  compatibilityError: null,
  compatibilityLastSuccess: null,
  backfill: null,
  backfillError: null,
  backfillLastSuccess: null,
  backfillRequestInFlight: false,
  contentStorage: null,
  contentStorageError: null,
  contentStorageLastSuccess: null,
  sourceDoctor: null,
  sourceDoctorError: null,
  sourceDoctorLastSuccess: null,
  sourceDoctorLoading: false,
  sourceDoctorRepairPreview: null,
  sourceDoctorRepairResult: null,
  sourceDoctorRepairBusy: false,
  settings: null,
  loading: false,
  refreshQueued: false,
  refreshQueuedForceAuxiliary: false,
  refreshRevision: 0,
  quotaScopeRevision: 0,
  quotaScopeChangedAt: 0,
  // What the usage card and the list of quota windows last showed, see keepShownCycle and standingQuota.
  shownCycle: null,
  shownQuota: null,
  usageSummaryRequestRevision: 0,
  usageSummaryInFlight: false,
  refreshRequestController: null,
  auxiliaryLoading: false,
  auxiliaryRefreshQueued: false,
  auxiliaryRefreshQueuedIncludeHistory: false,
  auxiliaryRefreshQueuedForce: false,
  auxiliaryHistoryRevision: 0,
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
  lowPriorityLoading: false,
  lowPriorityRefreshQueued: false,
  usageAnalyticsValidatedRequestKey: null,
  usageAnalyticsLastAutomaticAttempt: 0,
  contentAnalyticsValidatedRequestKey: null,
  contentAnalyticsLastAutomaticAttempt: 0,
  contentAnalyticsRequestRevision: 0,
  contentAnalyticsObservedGeneration: null,
  lastSuccess: null,
  lastAuxiliaryRefresh: 0,
  lastAuxiliaryAttempt: 0,
  refreshTimer: null,
  eventSource: null,
  eventReconnectTimer: null,
  eventReconnectAttempt: 0,
  telemetryRefreshTimer: null,
  telemetrySliceRefreshTimer: null,
  lowPriorityRefreshTimer: null,
  slowAnalyticsAgeTimer: null,
  lastTelemetryRefresh: 0,
  telemetrySliceDirty: { history: false, advanced: false, quota: false },
  lastTelemetrySliceRefresh: { history: 0, advanced: 0, quota: 0 },
  pageRequestController: new AbortController(),
  settingsSaveQueue: Promise.resolve(),
  settingsRevision: 0,
  layoutProfileKey: null,
  layoutProfileResizeTimer: null,
  layoutAutoArrangeTimer: null,
  layoutResizeObserver: null,
  layoutResizeFrame: null,
  layoutResizePendingCards: new Set(),
  layoutEditing: false,
  foregroundResumeTimer: null,
  lastForegroundResumeAt: 0,
  foregroundRefreshRunning: false,
  foregroundRefreshQueued: false,
  foregroundTelemetryCatchUpArmed: false,
  foregroundTelemetryCatchUpQueued: false,
  foregroundTelemetryCatchUpRunning: false,
  dashboardMode: initialDashboardMode,
  cacheProvenance: {
    overview: false,
    usageSummary: false,
    usageCapacity: false,
    usageAnalytics: false,
    sessionCatalog: false,
    historySeries: false,
    speed: false,
    quotaHistory: false,
    advancedFlow: false,
    runway: false,
    processes: false,
  },
  sessionCatalogKeptAt: null,
  speedLastSuccess: null,
  // The reading of a session that the last page left, see showKeptPanels.
  runwayKept: null,
  keptPanelsShown: false,
  quotaHistoryPlotOf: null,
  // Cards that are read although nobody sees them yet, see readUnseenPanels.
  wantedCards: new Set(),
  unseenRun: 0,
  readWaiters: [],
};

function hydrateLastGoodSlice(name, requestKey, apply) {
  const slice = lastGoodDashboardCache.slices[name];
  if (!slice || slice.requestKey !== requestKey) return null;
  apply(slice.value);
  state.cacheProvenance[name] = true;
  return new Date(slice.savedAt);
}

const cachedOverviewAt = hydrateLastGoodSlice(
  "overview",
  "/api/v1/live",
  value => { state.overview = value; },
);
const cachedSummaryAt = hydrateLastGoodSlice(
  "usageSummary",
  "/api/v1/usage/summary",
  value => {
    state.usageSummary = value;
    recentLedger.current = value?.recentLedger ?? null;
  },
);
const cachedCapacityAt = hydrateLastGoodSlice(
  "usageCapacity",
  "/api/v1/usage/capacity",
  // Not a previous version's personalized projection.
  value => { state.usageCapacity = value?.capacity?.version === 1 ? value : null; },
);
// The way titles are shown comes with the settings, which are not here yet. The last page knew it.
const keptTitleMode = /titleMode=[^&]*/.exec(lastGoodDashboardCache.slices.sessionCatalog?.requestKey)?.[0];
const initialSessionRequestKey = sessionCatalogPath().replace(/titleMode=[^&]*/, mode => keptTitleMode ?? mode);
const cachedCatalogAt = hydrateLastGoodSlice(
  "sessionCatalog",
  initialSessionRequestKey,
  value => {
    applySessionCatalogPage(value);
    state.sessionCatalogRequestKey = initialSessionRequestKey;
  },
);
const historyRanges = Object.freeze({
  1: { key: "1", hours: 1, bucketMinutes: 1, label: "1 小时" },
  6: { key: "6", hours: 6, bucketMinutes: 2, label: "6 小时" },
  24: { key: "24", hours: 24, bucketMinutes: 5, label: "24 小时" },
  168: { key: "168", hours: 168, bucketMinutes: 240, label: "7 天" },
  720: { key: "720", hours: 720, bucketMinutes: 360, label: "30 天" },
  2160: { key: "2160", hours: 2160, bucketMinutes: 1440, label: "90 天" },
  all: { key: "all", hours: null, bucketMinutes: 1440, label: "全部历史" },
  custom: { key: "custom", hours: null, bucketMinutes: 60, label: "自定义日期" },
});
const quotaHistoryRanges = Object.freeze({
  1: { key: "1", days: 1, label: "最近 1 天" },
  7: { key: "7", days: 7, label: "最近 7 天" },
  30: { key: "30", days: 30, label: "最近 30 天" },
  90: { key: "90", days: 90, label: "最近 90 天" },
  180: { key: "180", days: 180, label: "最近 180 天" },
  366: { key: "366", days: 366, label: "全部可用历史" },
  custom: { key: "custom", days: null, label: "自定义日期" },
});
let initialHistoryRequestKey = null;
try {
  initialHistoryRequestKey = historySeriesPath();
} catch {
  initialHistoryRequestKey = null;
}
const cachedHistoryAt = initialHistoryRequestKey
  ? hydrateLastGoodSlice(
    "historySeries",
    initialHistoryRequestKey,
    value => {
      state.historySeries = value;
      state.historySeriesRequestKey = initialHistoryRequestKey;
    },
  )
  : null;
const initialUsageAnalyticsRequestKey = usageAnalyticsPath();
const cachedUsageAnalyticsAt = hydrateLastGoodSlice(
  "usageAnalytics",
  initialUsageAnalyticsRequestKey,
  value => { state.usageAnalytics = value; },
);
state.lastSuccess = cachedOverviewAt;
state.sessionCatalogKeptAt = cachedCatalogAt;
state.usageSummaryLastSuccess = usageAnalyticsSnapshotDate(
  state.usageSummary,
) || cachedSummaryAt;
state.usageCapacityLastSuccess = usageAnalyticsSnapshotDate(
  state.usageCapacity,
) || cachedCapacityAt;
state.historySeriesLastSuccess = cachedHistoryAt;
state.usageAnalyticsLastSuccess = usageAnalyticsSnapshotDate(
  state.usageAnalytics,
) || cachedUsageAnalyticsAt;
const initialCachedAt = [
  cachedOverviewAt,
  cachedSummaryAt,
  cachedCapacityAt,
  cachedCatalogAt,
  cachedHistoryAt,
  cachedUsageAnalyticsAt,
].filter(Boolean).sort((left, right) => right - left)[0] || null;

const $ = (selector) => document.querySelector(selector);
const $$ = (selector) => [...document.querySelectorAll(selector)];
const integer = new Intl.NumberFormat("zh-CN");
const historyGeometry = Object.freeze({
  width: 900,
  height: 260,
  left: 0,
  right: 900,
  top: 12,
  bottom: 218,
});
const layoutPresets = Object.freeze({
  balanced: {
    cardOrder: [
      "runway-analytics", "usage-summary", "quota-history", "history", "quota", "usage-reports",
      "live", "runtime", "processes", "sessions", "speed", "advanced-token-flow",
      "tools", "content", "diagnostics", "otel",
    ],
    cardSpans: {
      "speed": 12, "usage-summary": 7, quota: 12, live: 6, runtime: 6, history: 6, processes: 12,
      sessions: 12, tools: 4, content: 12,
      diagnostics: 12, otel: 12, "advanced-token-flow": 12,
      "runway-analytics": 5, "usage-reports": 12, "quota-history": 6,
    },
  },
  monitoring: {
    cardOrder: [
      "usage-summary", "quota", "live", "runtime", "processes", "sessions",
      "runway-analytics", "speed", "advanced-token-flow", "history", "quota-history",
      "diagnostics", "otel", "usage-reports", "tools", "content",
    ],
    cardSpans: {
      "speed": 12, "usage-summary": 12, quota: 4, live: 4, runtime: 4, sessions: 12, diagnostics: 4,
      otel: 8, history: 8, processes: 5, tools: 6, content: 12,
      "advanced-token-flow": 8, "runway-analytics": 4,
      "usage-reports": 12, "quota-history": 12,
    },
  },
  analysis: {
    cardOrder: [
      "usage-summary", "quota", "live", "runtime", "processes", "sessions",
      "speed", "advanced-token-flow", "runway-analytics", "history", "quota-history", "tools",
      "usage-reports", "content", "diagnostics", "otel",
    ],
    cardSpans: {
      "speed": 12, "usage-summary": 12, history: 8, tools: 4, processes: 5, sessions: 12, quota: 4,
      runtime: 4, live: 4, content: 8, diagnostics: 4,
      otel: 8, "advanced-token-flow": 8, "runway-analytics": 4,
      "usage-reports": 12, "quota-history": 12,
    },
  },
});
// The stock layout until r51: the two cards left a third of their row empty.
const narrowPairLayout = Object.freeze({
  cardOrder: layoutPresets.balanced.cardOrder,
  cardSpans: { ...layoutPresets.balanced.cardSpans, live: 4, runtime: 4 },
});
const forecastFirstLayout = Object.freeze({
  cardOrder: ["runway-analytics", "quota", "usage-summary", "usage-reports", "quota-history", "history",
    ...layoutPresets.balanced.cardOrder.slice(6)],
  cardSpans: { ...narrowPairLayout.cardSpans, "runway-analytics": 12, "usage-summary": 12,
    "quota-history": 12, history: 12 },
});
const previousBalancedLayout = Object.freeze({
  cardOrder: [
    "usage-summary", "quota", "live", "runtime", "processes", "sessions",
    "speed", "advanced-token-flow", "runway-analytics", "history", "quota-history",
    "usage-reports", "tools", "content", "diagnostics", "otel",
  ],
  cardSpans: {
    "speed": 12, "usage-summary": 12, quota: 8, live: 4, runtime: 4, history: 8, processes: 12,
    sessions: 12, tools: 4, content: 12,
    diagnostics: 12, otel: 12, "advanced-token-flow": 12,
    "runway-analytics": 12, "usage-reports": 12, "quota-history": 12,
  },
});
const serverDefaultLayout = Object.freeze({
  cardOrder: previousBalancedLayout.cardOrder,
  cardSpans: {
    ...previousBalancedLayout.cardSpans, quota: 4, processes: 5, tools: 5,
    diagnostics: 5, "advanced-token-flow": 8, "runway-analytics": 4,
  },
});
const legacyBalancedLayout = Object.freeze({
  cardOrder: [
    "usage-summary", "quota", "live", "runtime", "advanced-token-flow",
    "runway-analytics", "usage-reports", "history", "processes", "sessions",
    "tools", "content", "diagnostics", "otel",
    "quota-history",
  ],
  cardSpans: {
    "usage-summary": 12, quota: 4, live: 4, runtime: 4, history: 8, processes: 4,
    sessions: 12, tools: 5, content: 12,
    diagnostics: 5, otel: 12, "advanced-token-flow": 8,
    "runway-analytics": 4, "usage-reports": 12, "quota-history": 12,
  },
});
const layoutSupportedSpans = Object.freeze([2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]);
const layoutMinimumSpans = Object.freeze({
  "usage-summary": 2,
  quota: 2,
  live: 2,
  runtime: 2,
  processes: 2,
  sessions: 2,
  speed: 2,
  "advanced-token-flow": 2,
  "runway-analytics": 2,
  history: 2,
  "quota-history": 2,
  "usage-reports": 2,
  tools: 2,
  content: 2,
  diagnostics: 2,
  otel: 2,
});
const layoutHeightStep = 20;
const layoutMaximumHeight = 1_400;
const layoutMinimumHeights = Object.freeze({
  "usage-summary": 260,
  quota: 220,
  live: 180,
  runtime: 180,
  processes: 240,
  sessions: 320,
  speed: 300,
  "advanced-token-flow": 300,
  "runway-analytics": 260,
  history: 280,
  "quota-history": 300,
  "usage-reports": 320,
  tools: 240,
  content: 280,
  diagnostics: 240,
  otel: 280,
});
const cardLabels = Object.freeze({
  "usage-summary": "Token 用量总览",
  quota: "模型容量对照",
  live: "活动主任务",
  runtime: "进程树",
  history: "Token 流",
  speed: "生成速度",
  "advanced-token-flow": "实时 Token 流",
  "runway-analytics": "模型余额预测",
  "quota-history": "额度消耗与重置历史",
  "usage-reports": "使用报表",
  processes: "进程与内存明细",
  sessions: "任务与后台活动",
  tools: "使用维度",
  content: "内容分析",
  diagnostics: "来源诊断",
  otel: "OpenTelemetry",
});
const layoutScrollRegionSelectors = Object.freeze({
  quota: ".quota-window-list",
  processes: ".process-tree",
  sessions: ".table-wrap",
  "runway-analytics": ".layout-card-content",
  "usage-reports": ".advanced-report-table-wrap",
  tools: ".usage-rank-list",
  diagnostics: ".diagnostic-list",
});

function combineApiRequestSignals(includePageSignal, ...externalSignals) {
  const signals = [
    includePageSignal ? state.pageRequestController?.signal : null,
    ...externalSignals,
  ].filter((signal, index, items) =>
    signal && items.indexOf(signal) === index);
  if (signals.length < 2) {
    return {
      signal: signals[0],
      dispose: () => {},
    };
  }

  const controller = new AbortController();
  const subscriptions = [];
  const abortFrom = signal => {
    if (!controller.signal.aborted) controller.abort(signal.reason);
  };
  for (const signal of signals) {
    if (signal.aborted) {
      abortFrom(signal);
      break;
    }
    const onAbort = () => abortFrom(signal);
    signal.addEventListener("abort", onAbort, { once: true });
    subscriptions.push([signal, onAbort]);
  }
  return {
    signal: controller.signal,
    dispose: () => {
      subscriptions.forEach(([signal, onAbort]) =>
        signal.removeEventListener("abort", onAbort));
    },
  };
}

function abortPageApiRequests() {
  state.pageRequestController?.abort();
}

function renewPageRequestController() {
  if (
    state.pageRequestController
    && !state.pageRequestController.signal.aborted
  ) return;
  state.pageRequestController = new AbortController();
}

// The busy indicator follows the request, never replaces the previous value.
// Multiple reads can share a card (health, session and content summaries).
const readBlocks = new Map([
  ["live", "#overview,[data-card-id=live]"], ["processes", "[data-card-id=runtime],[data-card-id=processes]"],
  ["usage/capacity", "#usage-capacity-estimate"],
  ["sessions/page", "#sessions"], ["history/series", "#realtime"], ["quota/history", ".quota-history-card"],
  ["speed", "#speed"], ["analytics/token-flow", "#realtime-analysis"], ["analytics/runway", ".runway-legacy"],
  ["analytics/usage", "#analytics"], ["analytics/content", ".content-card"], ["content/storage", ".content-card"],
  ["reports/usage", ".usage-report-card"], ["otel/status", ".otel-card"], ["doctor", "#source-doctor-panel"],
  ["compatibility", "#health"], ["backfill/status", "#health"],
]);
const readsInFlight = new WeakMap();
function markReading(blocks, change) {
  for (const block of blocks) {
    const count = (readsInFlight.get(block) || 0) + change;
    readsInFlight.set(block, count);
    if (count) block.setAttribute("aria-busy","true");
    else block.removeAttribute("aria-busy");
  }
}

async function api(path, options = {}) {
  const {
    signal: externalSignal,
    timeoutMilliseconds: requestedTimeoutMilliseconds,
    pageScoped = true,
    ...requestOptions
  } = options;
  const timeoutMilliseconds = Number.isFinite(requestedTimeoutMilliseconds)
    ? Math.max(1000, Math.min(120000, requestedTimeoutMilliseconds))
    : apiRequestTimeoutMilliseconds;
  const timeoutController = new AbortController();
  const timeoutError = new Error(
    `本地数据请求超过 ${Math.ceil(timeoutMilliseconds / 1000)} 秒未完成`,
  );
  timeoutError.name = "TimeoutError";
  timeoutError.code = "api_timeout";
  const timeoutHandle = setTimeout(
    () => timeoutController.abort(timeoutError),
    timeoutMilliseconds,
  );
  const requestSignals = combineApiRequestSignals(
    pageScoped,
    externalSignal,
    timeoutController.signal,
  );
  const selector = path.startsWith("/api/v1/analytics/runway?sessionId=")
    ? "#runway-context-reading" : readBlocks.get(path.split("?")[0].replace("/api/v1/", ""));
  const blocks = selector ? $$(selector) : [];
  markReading(blocks, 1);
  try {
    const response = await fetch(path, {
      ...requestOptions,
      signal: requestSignals.signal,
      headers: {
        "X-TokenScope-Token": token,
        "Content-Type": "application/json",
        ...(options.headers || {}),
      },
    });
    if (!response.ok) {
      const message = response.status === 401
        ? staleDashboardRecoveryMessage
        : `${response.status} ${response.statusText}`;
      const error = new Error(message);
      error.status = response.status;
      error.code = response.status === 401 ? "stale_dashboard_token" : "http_error";
      throw error;
    }
    if (response.status === 204) return null;
    const contentType = response.headers.get("content-type") || "";
    return contentType.includes("application/json")
      ? await response.json()
      : await response.text();
  } catch (error) {
    if (
      timeoutController.signal.aborted
      && timeoutController.signal.reason === timeoutError
    ) throw timeoutError;
    throw error;
  } finally {
    clearTimeout(timeoutHandle);
    markReading(blocks, -1);
    requestSignals.dispose();
  }
}

function apiRequestWasAborted(error) {
  return error?.name === "AbortError" || error?.code === "ABORT_ERR";
}

function formatTokens(value) {
  return tokenAmount(value);
}

function formatCapacityTokens(value) {
  return Number.isFinite(value) && Math.abs(value) < 10000
    ? tokenAmount(value) + " Token" : tokenAmount(value);
}

function formatInteger(value) {
  return Number.isFinite(value) ? integer.format(value) : "未知";
}

function formatCompactCardInteger(value) {
  return view === "compact" ? formatInteger(value) : formatTokens(value);
}

function lastSuccessLabel(value) {
  return value instanceof Date && Number.isFinite(value.getTime())
    ? value.toLocaleTimeString("zh-CN")
    : "未知";
}

// When a card shows what an earlier look left: "上次 10:51:09", with the date if that was another day.
function lastTimeLabel(value) {
  const at = new Date(value);
  const day = at.toDateString() === new Date().toDateString() ? "" : `${at.getMonth() + 1}/${at.getDate()} `;
  return "上次 " + day + lastSuccessLabel(at);
}

function usageAnalyticsSnapshotDate(snapshot) {
  const timestamp = Date.parse(snapshot?.generatedAt);
  return Number.isFinite(timestamp) ? new Date(timestamp) : null;
}

function usageAnalyticsFreshnessPresentation(
  snapshot,
  error,
  browserCached,
  now = Date.now(),
) {
  if (!snapshot) {
    return {
      stale: Boolean(error),
      badge: error ? "暂不可用" : "等待读取",
      badgeClass: "partial",
      prefix: "",
      generatedAt: null,
    };
  }
  const generatedAt = usageAnalyticsSnapshotDate(snapshot);
  const ageMilliseconds = generatedAt
    ? Math.max(0, now - generatedAt.getTime())
    : null;
  const serverCached = Number.isFinite(ageMilliseconds)
    && ageMilliseconds >= 30000;
  const ageLabel = Number.isFinite(ageMilliseconds)
    ? ageMilliseconds < 60000
      ? `${Math.max(1, Math.ceil(ageMilliseconds / 1000))} 秒`
      : ageMilliseconds < 60 * 60000
        ? `${Math.ceil(ageMilliseconds / 60000)} 分钟`
        : `${Math.ceil(ageMilliseconds / (60 * 60000))} 小时`
    : "时间未知";
  if (error) {
    return {
      stale: true,
      badge: "上次有效数据",
      badgeClass: "partial",
      prefix: `数据可能已过期 · 快照${generatedAt ? `生成于 ${formatRelative(generatedAt)}` : "生成时间未知"}；${error}。`,
      generatedAt,
    };
  }
  if (browserCached) {
    return {
      stale: true,
      badge: "本地缓存",
      badgeClass: "partial",
      prefix: `本地上次有效数据 · 快照${generatedAt ? `生成于 ${formatRelative(generatedAt)}` : "生成时间未知"}。`,
      generatedAt,
    };
  }
  if (!generatedAt) {
    return {
      stale: true,
      badge: "时间未知",
      badgeClass: "partial",
      prefix: "快照生成时间未知；不把本次取回时间当作数据更新时间。",
      generatedAt: null,
    };
  }
  if (serverCached) {
    return {
      stale: true,
      badge: `缓存 ${ageLabel}`,
      statusLabel: "服务端缓存",
      badgeClass: "partial",
      prefix: `服务端缓存快照 · 生成于 ${formatRelative(generatedAt)}。`,
      generatedAt,
    };
  }
  return {
    stale: false,
    badge: "精确增量",
    badgeClass: "exact",
    prefix: "",
    generatedAt,
  };
}

function auxiliarySliceIsDue(slice, now = Date.now(), force = false) {
  if (force) return true;
  const cadence = auxiliarySliceRefreshMilliseconds[slice];
  const lastAttempt = Number(state.auxiliarySliceLastAttempt[slice] || 0);
  const lastSuccess = Number(state.auxiliarySliceLastSuccess[slice] || 0);
  if (!lastSuccess) {
    return !lastAttempt
      || now - lastAttempt >= auxiliaryRefreshMilliseconds.visible;
  }
  return now - lastSuccess >= cadence
    && (!lastAttempt
      || now - lastAttempt >= auxiliaryRefreshMilliseconds.visible);
}

function formatBytes(value) {
  if (!Number.isFinite(value)) return "未知";
  const units = ["B", "KB", "MB", "GB"];
  let unit = 0;
  let current = value;
  while (current >= 1024 && unit < units.length - 1) {
    current /= 1024;
    unit++;
  }
  return `${current.toFixed(current >= 100 ? 0 : 1)} ${units[unit]}`;
}

// Unfinished progress never rounds up to "100%": 99.99 % shows as 99.9 %.
function formatProgressPercent(value) {
  if (!Number.isFinite(value)) return "未知";
  if (value >= 100) return "100%";
  return value >= 99
    ? `${(Math.floor(value * 10) / 10).toFixed(1)}%`
    : `${Math.floor(value)}%`;
}

function formatRelative(value) {
  if (!value) return "未知";
  const seconds = Math.round((new Date(value) - new Date()) / 1000);
  if (!Number.isFinite(seconds)) return "时间未知";
  const abs = Math.abs(seconds);
  if (abs < 60) return seconds < 0 ? `${abs} 秒前` : `${abs} 秒后`;
  const minutes = Math.round(abs / 60);
  if (minutes < 60) return seconds < 0 ? `${minutes} 分钟前` : `${minutes} 分钟后`;
  const hours = Math.round(minutes / 60);
  if (hours < 48) return seconds < 0 ? `${hours} 小时前` : `${hours} 小时后`;
  const days = Math.round(hours / 24);
  return seconds < 0 ? `${days} 天前` : `${days} 天后`;
}

function escapeHtml(value = "") {
  return String(value)
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#039;");
}

function nonBlank(value) {
  return typeof value === "string" && value.trim() ? value.trim() : null;
}

function formatSessionTimestamp(value) {
  const timestamp = Date.parse(value);
  if (!Number.isFinite(timestamp)) return null;
  const date = new Date(timestamp);
  const pad = part => String(part).padStart(2, "0");
  return `${pad(date.getMonth() + 1)}-${pad(date.getDate())}`
    + ` ${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

function projectIdentityOf(item = {}) {
  const project = item.project && typeof item.project === "object" ? item.project : {};
  return {
    projectId:
      nonBlank(project.projectId)
      || nonBlank(item.projectId),
    displayName:
      nonBlank(project.displayName)
      || nonBlank(item.projectDisplayName)
      || nonBlank(item.projectName),
    canonicalDisplayName:
      nonBlank(project.canonicalDisplayName)
      || nonBlank(project.worktreeDisplayName)
      || nonBlank(item.projectName),
    displayAlias:
      nonBlank(project.displayAlias),
    repositoryDisplayAlias:
      nonBlank(project.repositoryDisplayAlias),
    worktreeDisplayAlias:
      nonBlank(project.worktreeDisplayAlias),
    path:
      nonBlank(project.observedPath)
      || nonBlank(project.rootPath)
      || nonBlank(item.projectPath),
    source:
      nonBlank(project.source)
      || nonBlank(item.projectSource),
    confidence:
      project.confidence
      ?? item.projectConfidence
      ?? null,
    repositoryId: nonBlank(project.repositoryId),
    repositoryDisplayName: nonBlank(project.repositoryDisplayName),
    worktreeId: nonBlank(project.worktreeId),
    worktreeDisplayName: nonBlank(project.worktreeDisplayName),
  };
}

function shortSessionId(value) {
  const sessionId = nonBlank(value);
  if (!sessionId) return "未知";
  const canonicalUuid = sessionId.match(
    /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-([0-9a-f]{12})$/i,
  );
  if (canonicalUuid) return canonicalUuid[1];
  return sessionId.toLowerCase().startsWith("file-")
    ? sessionId.slice(0, 18)
    : sessionId.slice(0, 12);
}

function sessionShortId(item) {
  return shortSessionId(item?.sessionId);
}

function sessionParentId(item) {
  return nonBlank(item?.parentSessionId)
    || nonBlank(item?.forkedFromSessionId)
    || nonBlank(item?.parentId);
}

function sessionKind(item) {
  const raw = (
    nonBlank(item?.sessionKind)
    || nonBlank(item?.kind)
    || nonBlank(item?.lineageKind)
    || ""
  ).toLowerCase();
  if (raw === "root" || raw === "main" || raw === "task") return "root";
  if (raw === "fork_ambiguous" || raw === "ambiguous") return "fork_ambiguous";
  if (raw === "subagent" || raw === "sub_agent") return "subagent";
  if (raw === "fork" || raw === "child") {
    return "fork";
  }
  return sessionParentId(item) ? "fork" : "root";
}

function isRootSession(item) {
  return sessionKind(item) === "root";
}

function sessionTaskVisibility(item) {
  const value = nonBlank(item?.taskVisibility)?.toLowerCase();
  if (value === "user") return "user";
  if (value?.startsWith("technical")) return value;
  return isRootSession(item) ? "user" : "technical_session";
}

function isUserTask(item) {
  return sessionTaskVisibility(item) === "user";
}

function sessionKindLabel(item) {
  const kind = sessionKind(item);
  if (kind === "fork_ambiguous") return "独立任务 · 来源待确认";
  if (kind === "subagent") return "子代理";
  if (kind === "fork") return "独立分叉任务";
  if (!isUserTask(item)) {
    const visibilityLabels = {
      technical_validation: "自动验证任务",
      technical_automation: "自动化后台任务",
      technical_agent: "后台代理任务",
      technical_unresolved: "归属待确认的后台任务",
      technical_unattributed: "未归属后台任务",
      technical_session: "后台会话",
    };
    return visibilityLabels[sessionTaskVisibility(item)] || "后台活动";
  }
  return "独立任务";
}

function sessionExactDeltaTokens(item) {
  return Number.isFinite(item?.exactDeltaTokens) ? item.exactDeltaTokens : null;
}

function sessionUsesOfficialTitle() {
  return state.settings?.sessionTitleDisplayMode !== "stable";
}

function sessionShowsContentContext() {
  return state.settings?.sessionTitleDisplayMode === "official";
}

function sessionShowsOfficialSubtitle() {
  return state.settings?.sessionTitleDisplayMode !== "stable";
}

function sessionOfficialTitle(item) {
  const officialTitle = nonBlank(item?.officialTitle);
  if (officialTitle) return officialTitle;
  return String(item?.titleProvenance || "").toLowerCase() === "codex_session_index"
    ? nonBlank(item?.displayTitle)
    : null;
}

function sessionFallbackTimeLabel(item) {
  const timestamp = Date.parse(item?.startedAt || item?.lastEventAt);
  if (!Number.isFinite(timestamp)) return null;
  return new Date(timestamp).toLocaleString("zh-CN", {
    month: "2-digit",
    day: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
    hour12: false,
  });
}

function sessionPendingOfficialTitle(item) {
  const project = projectIdentityOf(item);
  const projectLabel = project.source !== "unknown"
    && project.displayName !== "未归属项目"
    ? project.displayName
    : null;
  return ["未命名任务", projectLabel, sessionFallbackTimeLabel(item)]
    .filter(Boolean)
    .join(" · ");
}

function sessionAgentPrefix(item) {
  const kind = sessionKind(item);
  return kind === "fork"
    ? "分支"
    : kind === "fork_ambiguous" ? "分支?" : "子代理";
}

function sessionAgentFallbackTitle(item) {
  const prefix = sessionAgentPrefix(item);
  const path = nonBlank(item?.agentPath);
  const pathLeaf = path?.split(/[\\/]/).filter(Boolean).at(-1) || null;
  const project = projectIdentityOf(item);
  const projectLabel = project.source === "unknown"
    || project.displayName === "未归属项目"
    ? null
    : project.displayName;
  const descriptor =
    nonBlank(item?.agentRole)
    || pathLeaf
    || projectLabel;
  return [prefix, descriptor].filter(Boolean).join(" · ");
}

function sessionDisplayTitle(item) {
  const officialTitle = sessionOfficialTitle(item);
  const storedTitle = nonBlank(item?.displayTitle);
  const provenance = String(item?.titleProvenance || "").toLowerCase();
  if (storedTitle && provenance === "manual_alias") return storedTitle;
  if (!isRootSession(item)) {
    if (sessionUsesOfficialTitle() && officialTitle) {
      return officialTitle;
    }
    const nickname = nonBlank(item?.agentNickname);
    if (nickname) return nickname;
    return state.settings?.sessionTitleDisplayMode === "stable"
      ? sessionAgentPrefix(item)
      : sessionAgentFallbackTitle(item);
  }
  if (sessionUsesOfficialTitle() && officialTitle) return officialTitle;
  if (!isUserTask(item)) return "未命名后台活动";
  return sessionUsesOfficialTitle()
    ? sessionPendingOfficialTitle(item)
    : "任务";
}

function sessionTitleProvenance(item) {
  const storedTitle = nonBlank(item?.displayTitle);
  const provenance = String(item?.titleProvenance || "").toLowerCase();
  if (storedTitle && provenance === "manual_alias") return "manual_alias";
  if (!isRootSession(item)) {
    if (sessionUsesOfficialTitle() && sessionOfficialTitle(item)) {
      return nonBlank(item?.officialTitleProvenance) || "codex_session_index";
    }
    if (nonBlank(item?.agentNickname)) return "agent nickname";
    if (state.settings?.sessionTitleDisplayMode !== "stable") {
      if (nonBlank(item?.agentRole)) return "agent role";
      if (nonBlank(item?.agentPath)) return "agent path";
      return "metadata fallback";
    }
    return "branch id";
  }
  if (sessionUsesOfficialTitle() && sessionOfficialTitle(item)) {
    return nonBlank(item?.officialTitleProvenance)
      || (provenance === "codex_session_index" ? provenance : null)
      || "codex_session_index";
  }
  return sessionUsesOfficialTitle()
    ? "official title pending"
    : "task id";
}

function sessionTitleSourceLabel(value) {
  const labels = {
    manual_alias: "手工名称",
    "agent nickname": "子代理名称",
    codex_session_index: "Codex 官方标题",
    "agent role": "子代理角色",
    "agent path": "子代理路径",
    "metadata fallback": "技术元数据回退",
    "branch id": "分支任务编号",
    "official title pending": "等待官方标题",
    "task id": "稳定任务编号",
  };
  const normalized = String(value || "").toLowerCase();
  return labels[normalized] || "来源待确认";
}

function sessionCoverageLabel(value) {
  const labels = {
    live_exact: "实时记录·完整",
    full: "完整",
    full_with_gaps: "完整（有跳过的记录）",
    partial: "部分缺失",
    historical_exact: "回填·完整",
    legacy_unknown: "旧数据（精度未知）",
    unindexed_session: "会话索引待补全",
  };
  const normalized = String(value || "").toLowerCase();
  return labels[normalized] || (nonBlank(value) ? "覆盖状态待确认" : "覆盖未知");
}

function sessionSourceScopeLabel(value) {
  const labels = {
    active: "", // not archived, as every visible task is; whether it runs is the first column's
    archived: "原始记录已归档",
    missing: "原始记录已移出或缺失",
    unknown: "原始记录状态待确认",
  };
  return labels[String(value || "").toLowerCase()] ?? labels.unknown;
}

function sessionPromptPreview(item) {
  return isRootSession(item) ? nonBlank(item?.promptPreview) : null;
}

function sessionMergeKey(item, fallback) {
  const sessionId = nonBlank(item?.sessionId);
  if (!sessionId) return fallback;
  return `${nonBlank(item?.provider) || "codex"}:${sessionId}`.toLocaleLowerCase("en-US");
}

function isSessionActive(item, now = Date.now()) {
  const lastEvent = Date.parse(item?.lastEventAt);
  return Number.isFinite(lastEvent) && now - lastEvent < 10 * 60 * 1000;
}

function mergeSessionRecord(existing, live) {
  if (!existing) return { ...live };
  live ||= {};
  const merged = { ...existing, ...live };
  const preserveWhenMissing = [
    "displayTitle",
    "officialTitle",
    "officialTitleProvenance",
    "officialTitleUpdatedAt",
    "promptPreview",
    "titleUpdatedAt",
    "derivedTitle",
    "titleProvenance",
    "projectId",
    "projectDisplayName",
    "projectName",
    "projectPath",
    "projectSource",
    "projectConfidence",
    "exactDeltaTokens",
    "sessionKind",
    "taskVisibility",
    "sourceScope",
    "parentSessionId",
    "childSessionCount",
    "threadSource",
    "agentNickname",
    "agentRole",
    "agentPath",
    "agentDepth",
  ];
  preserveWhenMissing.forEach(key => {
    const missing = merged[key] == null
      || merged[key] === ""
      || (Array.isArray(merged[key]) && merged[key].length === 0);
    if (missing && existing[key] != null) {
      merged[key] = existing[key];
    }
  });
  [
    "displayTitle",
    "officialTitle",
    "officialTitleProvenance",
    "officialTitleUpdatedAt",
    "promptPreview",
    "titleUpdatedAt",
    "derivedTitle",
    "titleProvenance",
    "projectId",
    "projectDisplayName",
    "projectName",
    "projectPath",
    "projectSource",
    "projectConfidence",
    "taskVisibility",
    "sourceScope",
  ].forEach(key => {
    if (Object.hasOwn(existing, key)) merged[key] = existing[key];
  });
  if (existing.project || live.project) {
    merged.project = { ...(live.project || {}), ...(existing.project || {}) };
  }
  return merged;
}

function mergeSessionRows(
  liveSessions = [],
  catalogSessions = [],
  { catalogAuthoritative = false } = {},
) {
  if (!catalogSessions.length) {
    return catalogAuthoritative ? [] : liveSessions.map(item => ({ ...item }));
  }
  const liveByKey = new Map(
    liveSessions.map((item, index) => [
      sessionMergeKey(item, `live-${index}`),
      item,
    ]),
  );
  return catalogSessions.map((item, index) => {
    const key = sessionMergeKey(item, `catalog-${index}`);
    return mergeSessionRecord(item, liveByKey.get(key));
  });
}

function visibleSessionRows(sessions) {
  return sessions.filter(item =>
    Boolean(sessionOfficialTitle(item))
    && String(item?.sourceScope || "").toLowerCase() === "active");
}

function optimisticSessionSortValue(item, key) {
  if (key === "status") return isSessionActive(item) ? 1 : 0;
  if (key === "title") return sessionDisplayTitle(item).toLocaleLowerCase("zh-CN");
  if (key === "project") {
    return projectIdentityOf(item).displayName.toLocaleLowerCase("zh-CN");
  }
  if (key === "model") return String(item?.model || "").toLocaleLowerCase("zh-CN");
  if (key === "tokens") return sessionExactDeltaTokens(item) ?? -1;
  if (key === "context") return Number(item?.contextPercentEstimate) || -1;
  if (key === "coverage") return sessionCoverageLabel(item?.coverage);
  return Date.parse(item?.lastEventAt) || 0;
}

function optimisticallySortSessionCatalog() {
  const items = state.sessionCatalog?.items;
  if (!Array.isArray(items) || items.length < 2) return false;
  const direction = state.sessionSort.direction === "asc" ? 1 : -1;
  const key = state.sessionSort.key;
  state.sessionCatalog.items = items
    .map((item, index) => ({ item, index }))
    .sort((left, right) => {
      const leftValue = optimisticSessionSortValue(left.item, key);
      const rightValue = optimisticSessionSortValue(right.item, key);
      const comparison = typeof leftValue === "number" && typeof rightValue === "number"
        ? leftValue - rightValue
        : String(leftValue).localeCompare(String(rightValue), "zh-CN", {
            numeric: true,
            sensitivity: "base",
          });
      return comparison * direction || left.index - right.index;
    })
    .map(entry => entry.item);
  state.sessionCatalogOptimistic = true;
  return true;
}

function projectTrustLabel(project) {
  const source = nonBlank(project?.source);
  const confidence = nonBlank(project?.confidence)?.toLowerCase();
  if (!source || source === "unknown") return "未归属";
  if (confidence === "low" || source === "observed_cwd") {
    return "按文件夹推测";
  }
  const sourceLabels = {
    git_worktree: "Git 仓库识别",
    project_manifest: "项目清单识别",
    session_metadata: "会话元数据识别",
    observed_cwd: "工作目录识别",
  };
  const confidenceLabels = {
    high: "高可信",
    low: "低可信",
    unknown: "可信度未知",
  };
  return `${sourceLabels[source] || "项目来源已识别"} · ${
    confidenceLabels[confidence] || formatProjectConfidence(project?.confidence)
  }`;
}

function formatProjectConfidence(value) {
  if (typeof value === "number" && Number.isFinite(value)) {
    const percent = value >= 0 && value <= 1 ? value * 100 : value;
    return `${Math.round(percent)}%`;
  }
  const label = nonBlank(value);
  if (label?.toLowerCase() === "high") return "高可信";
  if (label?.toLowerCase() === "low") return "低可信";
  if (label?.toLowerCase() === "unknown") return "可信度未知";
  return label || "未知";
}

function updateSessionSortHeaders() {
  $$("[data-session-sort]").forEach(button => {
    const selected = state.sessionSortExplicit
      && button.dataset.sessionSort === state.sessionSort.key;
    const direction = selected ? state.sessionSort.direction : null;
    const header = button.closest("th");
    header?.setAttribute(
      "aria-sort",
      direction === "asc" ? "ascending" : direction === "desc" ? "descending" : "none",
    );
    button.classList.toggle("active", selected);
    button.dataset.direction = direction || "";
    button.title = selected
      ? `当前${direction === "asc" ? "升序" : "降序"}；点击切换`
      : "点击按此列升序排列";
  });
}

function sessionCatalogPath({ includeActivityAggregate = true } = {}) {
  const parameters = new URLSearchParams({
    offset: String(state.sessionOffset),
    limit: String(state.sessionLimit),
    sort: state.sessionSort.key,
    direction: state.sessionSort.direction,
    titleMode: state.settings?.sessionTitleDisplayMode || "smart",
    scope: "current",
    visibleTitledOnly: "true",
    includeActivityAggregate: String(includeActivityAggregate),
  });
  if (state.sessionFilter) parameters.set("filter", state.sessionFilter);
  return `/api/v1/sessions/page?${parameters}`;
}

function applySessionCatalogPage(page) {
  const items = Array.isArray(page?.items) ? page.items : [];
  state.sessionCatalog = {
    items: state.sessionContentSuppressed
      ? items.map(sessionWithoutCapturedContent)
      : items,
    offset: Number.isFinite(page?.offset) ? Math.max(0, page.offset) : state.sessionOffset,
    limit: Number.isFinite(page?.limit) ? Math.max(1, page.limit) : state.sessionLimit,
    total: Number.isFinite(page?.total) ? Math.max(0, page.total) : 0,
    sort: nonBlank(page?.sort) || state.sessionSort.key,
    direction: nonBlank(page?.direction) || state.sessionSort.direction,
    scope: nonBlank(page?.scope) || state.sessionScope,
    generatedAt: nonBlank(page?.generatedAt)
      || state.sessionCatalog?.generatedAt
      || null,
    archivedAndOther: page?.archivedAndOther
      ?? state.sessionCatalog?.archivedAndOther
      ?? null,
  };
  state.sessionOffset = state.sessionCatalog.offset;
  state.sessionLimit = state.sessionCatalog.limit;
  state.sessionScope = state.sessionCatalog.scope;
  state.sessionCatalogOptimistic = false;
}

function sessionRowsForRender() {
  const liveSessions = state.overview?.activeSessions || [];
  if (!state.sessionCatalog) return [];
  return mergeSessionRows(
    liveSessions,
    state.sessionCatalog.items,
    { catalogAuthoritative: true },
  );
}

function knownSessionTitle(sessionId) {
  const expected = nonBlank(sessionId)?.toLocaleLowerCase("en-US");
  if (!expected) return "未命名任务";
  const match = sessionRowsForRender().find(item =>
    nonBlank(item?.sessionId)?.toLocaleLowerCase("en-US") === expected);
  return match ? sessionDisplayTitle(match) : "未命名任务";
}

function saveDashboardViewPreferences() {
  try {
    localStorage.setItem(dashboardViewPreferencesKey, JSON.stringify({
      historyRangeKey: state.historyRangeKey,
      historyRangeExplicit: state.historyRangeExplicit,
      historyCustomFrom: state.historyCustomFrom,
      historyCustomTo: state.historyCustomTo,
      speedRangeHours: state.speedRangeHours,
      quotaHistoryRangeKey: state.quotaHistoryRangeKey,
      quotaHistoryRangeExplicit: state.quotaHistoryRangeExplicit,
      quotaHistoryCustomFrom: state.quotaHistoryCustomFrom,
      quotaHistoryCustomTo: state.quotaHistoryCustomTo,
      advancedFlowRangeKey: state.advancedFlowRangeKey,
      advancedFlowCustomFrom: state.advancedFlowCustomFrom,
      advancedFlowCustomTo: state.advancedFlowCustomTo,
      dashboardMode: state.dashboardMode,
      usageRangeHours: state.usageRangeHours,
      sessionLimit: state.sessionLimit,
      sessionScope: state.sessionScope,
      sessionScopeExplicit: state.sessionScopeExplicit,
      accountingMode: state.accountingMode,
    }));
  } catch {
    // Storage can be disabled by policy; the current view remains functional.
  }
}

// The page is in use for hours and gets an answer every few seconds. They stay in memory. What the next page starts from
// is written when this one closes and, for a page that never gets to that, at most every ten minutes when it is hidden.
// It is shown until that page has its own first answer. These are all the rules for it:
// 1. A page writes its own whole copies. One on disk that was received later stays. None is merged, taken over or edited.
// 2. The quota history is written while it is the curve on screen: a fresh answer of a confirmed login, or of none, never
//    a preview or a restored copy. Until then the one before stays, and the next hide or close tries again.
// 3. After another window was chosen the same answer is written once more. A copy has the whole curve of one window only.
// 4. Readings withdrawn from memory take the copy on disk with them, unless it is another login's. What is left, also of
//    a restored copy, waits for the next write.
// 5. Only thinning for a save counts readings. A restored copy that is changed or joined to an answer loses the number.
function saveLastGoodDashboardSlice(name, value, requestKey, account = null, receivedAt = Date.now()) {
  if (value == null || !requestKey) return;
  lastGoodDashboardCache.slices[name] = { savedAt: new Date(receivedAt).toISOString(), requestKey, value };
  if (account) lastGoodDashboardCache.slices[name].account = account;
  unwrittenDashboardSlices.add(name);
}

// Neighbours on a curve differ in one or two fields. Only those are kept; a row with other fields is kept whole.
function foldRows(rows) {
  let last = null;
  return { rows: rows.map(row => {
    const names = Object.keys(row);
    const alike = last && names.length === Object.keys(last).length && names.every(name => name in last);
    const kept = alike ? Object.fromEntries(names.filter(name => row[name] !== last[name]).map(name => [name, row[name]])) : [row];
    last = row;
    return kept;
  }) };
}

function unfoldRows(folded) {
  let last;
  return folded.rows.map(row => last = Array.isArray(row) ? row[0] : { ...last, ...row });
}

function eachCurve(value, change) {
  if (value.quotaColumnsV1) return unpack(value.quotaColumnsV1);
  if (Array.isArray(value.series)) return { ...value, series: value.series.map(one => ({ ...one, points: change(one.points) })) };
  return value.points ? { ...value, points: change(value.points) } : value;
}

// A day of quota history has 5,900 readings of all windows and sources, 560 KB. Kept are those on the drawn curve, and
// the last displayable one of every other window. Put the drawn window last for showKeptPanels.
function quotaHistoryForKeeping(snapshot, thin = false) {
  if (state.quotaHistoryPlotOf !== snapshot) return null;
  const plot = state.quotaHistoryPlot, shown = state.quotaHistoryWindow.toLowerCase(), others = new Map();
  for (const point of snapshot.points) {
    const group = others.get(point.windowName);
    if (group) group.push(point);
    else others.set(point.windowName, [point]);
  }
  for (const name of others.keys()) if (String(name).toLowerCase() === shown) others.delete(name);
  // The server returns through now even when the selected end is earlier.
  // Use the same window and source as the chart, including recovered resets.
  const range = state.quotaHistoryDrawnRange ?? (state.quotaHistoryRangeKey === "custom" && quotaHistoryRangeSelection());
  const last = [...others.values()].map(group => {
    const visible = range?.start != null ? group.filter(point => {
      const time = Date.parse(point.observedAt);
      return time >= range.start && (time < range.end || (range.includeEnd && time === range.end));
    }) : group;
    return quotaHistorySeriesCandidates(visible).at(-1) ?? group.at(-1);
  });
  const drawn = thin ? quotaHistoryDisplayPoints(plot, 1200) : plot;
  // The plot already marks outages, resets and source changes. Thinning can
  // put two retained neighbours over an hour apart within one such run.
  // Store its start once (foldRows shares it), without editing the live plot.
  const starts = new Map();
  if (drawn.length < plot.length)
    for (const run of quotaHistorySplitSegments(drawn))
      for (const p of run) starts.set(p, run[0].time);
  // How many readings the thinned curve stands for.
  const kind = plot.at(-1)?.source.source, count = thin && plot.filter(point => point.source.source === kind).length;
  return { ...snapshot, ...(thin ? { readingCounts: { [shown]: count } } : {}), points: [...last, ...drawn.map(p => {
    const { time, ...point } = p.source;
    // Keep the same fields across dense and sparse runs. A change of
    // shape makes foldRows store every field of the next reading.
    if (starts.size) point.continuousSince ??= starts.get(p);
    return point;
  })] };
}

// A restored copy stays as it was stored. It has only the last reading of the windows that were not shown.
const quotaHistoryIsStored = value => Boolean(value.quotaColumnsV1 || value.points?.rows);

function dashboardSliceText(name, slice) {
  if (!dashboardPanelSlices.has(name)) return JSON.stringify(slice);
  const stored = quotaHistoryIsStored(slice.value), quota = name === "quotaHistory" && !stored;
  const full = quota ? quotaHistoryForKeeping(slice.value) : slice.value;
  if (!full) return null;
  const rows = value => JSON.stringify({ ...slice, value: stored ? value : eachCurve(value, foldRows) });
  const text = rows(full);
  if (text.length <= dashboardPanelMaximumLength) return text;
  if (!quota) return null;

  // Try all readings by column before thinning. The account filter has already
  // used resetTimes to select resetEvents. Keep the runs and the actual events.
  if (slice.account && Array.isArray(full.accountRuns))
    full.accountRuns = full.accountRuns.map(({ resetTimes, ...run }) => run);
  if (Array.isArray(full.accountRuns) && full.accountRuns.some(r => r.coverageFrom != null || r.coverageThrough != null))
    full.accountRuns = full.accountRuns.map(r => Object.hasOwn(r, "coverageFrom") && Object.hasOwn(r, "coverageThrough")
      ? r : { ...r, coverageFrom: r.coverageFrom ?? null, coverageThrough: r.coverageThrough ?? null });
  if (full.points.some(p => p.continuousSince != null))
    full.points = full.points.map(p => Object.hasOwn(p, "continuousSince") ? p : { ...p, continuousSince: null });
  const columns = compact({ ...slice, value: { quotaColumnsV1: full } });
  if (columns.length <= dashboardPanelMaximumLength) return columns;
  const thin = rows(quotaHistoryForKeeping(slice.value, true));
  return thin.length <= dashboardPanelMaximumLength ? thin : null; // Otherwise the one before stays.
}

// A restored copy only gets here after a withdrawal: it is what was on disk, without those readings.
const quotaHistoryIsWritable = value => quotaHistoryIsStored(value)
  || value === state.quotaHistoryPlotOf && state.quotaHistoryPlot.length > 0 && !state.quotaHistoryUnconfirmed;

function writeLastGoodDashboardSlices(closing = false) {
  if (!closing && Date.now() - dashboardSlicesWrittenAt < dashboardLastGoodWriteMilliseconds) return;
  dashboardSlicesWrittenAt = Date.now();
  for (const name of unwrittenDashboardSlices) {
    if (!closing && Date.now() - dashboardPanelWrittenAt.get(name) < dashboardPanelWriteMilliseconds) continue;
    const key = dashboardLastGoodCacheKey + ":" + name, slice = lastGoodDashboardCache.slices[name];
    if (name === "quotaHistory" && !quotaHistoryIsWritable(slice.value)) continue;
    unwrittenDashboardSlices.delete(name);
    try {
      // Another tab may have kept a later answer.
      const before = localStorage.getItem(key), savedAt = /^\{"savedAt":"([^"]+)"/.exec(before)?.[1];
      const text = savedAt > slice.savedAt ? null : dashboardSliceText(name, slice);
      if (!text || text === before) continue;
      localStorage.setItem(key, text);
      if (dashboardPanelSlices.has(name)) dashboardPanelWrittenAt.set(name, Date.now());
    } catch {
      // Storage is optional.
    }
  }
}

function discardLastGoodDashboardSlice(name, account = lastGoodDashboardCache.slices[name]?.account) {
  delete lastGoodDashboardCache.slices[name];
  unwrittenDashboardSlices.delete(name);
  try {
    const key = dashboardLastGoodCacheKey + ":" + name;
    // Another tab may have kept the answer of another login.
    const owner = (name === "quotaHistory" || name === "runway") && JSON.parse(localStorage.getItem(key))?.account;
    if (!owner || owner === account) localStorage.removeItem(key);
  } catch {
    // In-memory withdrawal still protects the current page.
  }
}

function sessionWithoutCapturedContent(item) {
  const displayTitle = nonBlank(item?.displayTitle);
  return {
    ...item,
    promptPreview: null,
    derivedTitle: displayTitle,
    titleProvenance: displayTitle ? item.titleProvenance : null,
    titleUpdatedAt: displayTitle ? item.titleUpdatedAt : null,
  };
}

function withdrawSessionCatalogContent() {
  state.sessionContentSuppressed = true;
  state.refreshRevision += 1;
  state.refreshRequestController?.abort();
  state.refreshRequestController = null;
  state.loading = false;
  state.refreshQueued = false;
  state.refreshQueuedForceAuxiliary = false;
  renewPageRequestController();
  state.sessionCatalogRevision += 1;
  state.sessionCatalogRequestController?.abort();
  state.sessionCatalogRequestController = null;
  state.sessionCatalogLoading = false;
  state.auxiliarySliceLastAttempt.sessionCatalog = 0;
  state.auxiliarySliceLastSuccess.sessionCatalog = 0;
  if (state.sessionCatalog) {
    state.sessionCatalog = {
      ...state.sessionCatalog,
      items: state.sessionCatalog.items.map(sessionWithoutCapturedContent),
    };
  }
  if (state.overview) {
    state.overview = {
      ...state.overview,
      activeSessions: Array.isArray(state.overview.activeSessions)
        ? state.overview.activeSessions.map(sessionWithoutCapturedContent)
        : [],
    };
  }
  discardLastGoodDashboardSlice("sessionCatalog");
  discardLastGoodDashboardSlice("overview");
  if (state.overview) renderSessionView();
  scheduleRefresh();
}

function renderSessionView() {
  renderSessions(sessionRowsForRender());
  syncRunwaySession();
}

function acknowledgeSessionTitleRefresh(revision) {
  if (!Number.isFinite(revision)) return;
  state.sessionTitleRefreshCommittedRevision = Math.max(
    state.sessionTitleRefreshCommittedRevision,
    revision,
  );
  state.sessionTitleRefreshQueued =
    state.sessionTitleRefreshCommittedRevision < state.sessionTitleRefreshRevision;
}

async function refreshSessionCatalog({
  resetOffset = false,
  renderAfter = true,
  optimisticSort = false,
} = {}) {
  if (!token) return;
  if (resetOffset) state.sessionOffset = 0;
  const requestedPath = sessionCatalogPath({
    includeActivityAggregate: false,
  });
  const sessionTitleRevision = state.sessionTitleRefreshRevision;
  if (optimisticSort) optimisticallySortSessionCatalog();
  if (state.sessionCatalogRequestKey !== requestedPath) {
    // Another page, filter or order. The rows of the last one stay until its own are there.
    state.sessionCatalogRequestKey = null;
    state.cacheProvenance.sessionCatalog = false;
  }
  state.sessionCatalogRequestController?.abort();
  const requestController = new AbortController();
  state.sessionCatalogRequestController = requestController;
  const revision = ++state.sessionCatalogRevision;
  state.sessionCatalogLoading = true;
  state.sessionCatalogError = null;
  if (renderAfter && state.overview) renderSessionView();
  try {
    const page = await api(requestedPath, { signal: requestController.signal });
    if (revision !== state.sessionCatalogRevision) return;
    applySessionCatalogPage(page);
    acknowledgeSessionTitleRefresh(sessionTitleRevision);
    state.sessionCatalogRequestKey = requestedPath;
    state.sessionCatalogOptimistic = false;
    state.cacheProvenance.sessionCatalog = false;
    saveLastGoodDashboardSlice(
      "sessionCatalog",
      state.sessionCatalog,
      sessionCatalogPath(),
    );
    if (
      state.sessionCatalog.items.length === 0
      && state.sessionCatalog.total > 0
      && state.sessionOffset > 0
    ) {
      state.sessionOffset =
        Math.floor((state.sessionCatalog.total - 1) / state.sessionLimit)
        * state.sessionLimit;
      return refreshSessionCatalog({ renderAfter });
    }
  } catch (error) {
    if (revision !== state.sessionCatalogRevision) return;
    if (requestController.signal.aborted) return;
    state.sessionCatalogError = String(error.message || error);
  } finally {
    if (revision === state.sessionCatalogRevision) {
      state.sessionCatalogLoading = false;
      if (state.sessionCatalogRequestController === requestController) {
        state.sessionCatalogRequestController = null;
      }
      if (renderAfter && state.overview) renderSessionView();
      if (
        state.sessionTitleRefreshQueued
        && !state.sessionTitleRefreshRunning
        && !document.hidden
      ) scheduleSessionTitleRefresh();
    }
  }
}

function selectedHistoryRange() {
  const selected = historyRanges[state.historyRangeKey] || historyRanges[24];
  if (selected.key !== "custom") return selected;
  const from = advancedAnalyticsParseLocalDate(state.historyCustomFrom);
  const inclusiveTo = advancedAnalyticsParseLocalDate(state.historyCustomTo);
  if (!from || !inclusiveTo) return { ...selected, invalid: true };
  const to = new Date(inclusiveTo);
  to.setDate(to.getDate() + 1);
  if (from >= to) return { ...selected, invalid: true };
  return {
    ...selected,
    from,
    to,
    hours: (to - from) / (60 * 60 * 1000),
  };
}

// The range an answer was read for, from the address it was asked at.
function historyRangeOf(path) {
  const asked = new URLSearchParams(path.split("?")[1]);
  if (asked.has("all")) return historyRanges.all;
  if (!asked.has("from")) return historyRanges[asked.get("hours")] ?? historyRanges[24];
  const from = new Date(asked.get("from")), to = new Date(asked.get("to"));
  return { ...historyRanges.custom, from, to, hours: (to - from) / (60 * 60 * 1000) };
}

function historySeriesPath(range = selectedHistoryRange()) {
  if (range.invalid) throw new Error("请选择有效的历史开始与结束日期。");
  const parameters = new URLSearchParams({
    bucketMinutes: String(range.bucketMinutes),
    fill: "true",
  });
  if (range.key === "all") {
    parameters.set("all", "true");
  } else if (range.key === "custom") {
    parameters.set("from", range.from.toISOString());
    parameters.set("to", range.to.toISOString());
  } else {
    parameters.set("hours", String(range.hours));
  }
  return `/api/v1/history/series?${parameters}`;
}

function historyRangeRequestKey(range = selectedHistoryRange()) {
  if (range.key === "custom") {
    return `${range.key}:${range.from?.toISOString() || "invalid"}:${range.to?.toISOString() || "invalid"}`;
  }
  return range.key;
}

// A-51: the two first-screen charts open on the last hour of Token flow and
// the last day of quota history. A range the user picked stays. Older saved
// views wrote the previous defaults (24 hours / 90 days) together with every
// other preference, so a saved range only counts as the user's own when it
// carries the explicit mark or differs from that previous default. Runs
// while `state` is being built: it may only read `initialViewPreferences`.
function glanceChartInitialRange(chart) {
  const [saved, explicit, allowed, glanceDefault, previousDefault] = chart === "quota"
    ? [initialViewPreferences.quotaHistoryRangeKey, initialViewPreferences.quotaHistoryRangeExplicit,
      ["1", "7", "30", "90", "180", "366", "custom"], "1", "90"]
    : [initialViewPreferences.historyRangeKey, initialViewPreferences.historyRangeExplicit,
      ["1", "6", "24", "168", "720", "2160", "all", "custom"], "1", "24"];
  const chosen = allowed.includes(saved)
    && explicit !== false
    && (explicit === true || saved !== previousDefault);
  return chosen
    ? { key: saved, explicit: true }
    : { key: glanceDefault, explicit: false };
}

function usageAnalyticsPath() {
  return `/api/v1/analytics/usage?hours=${state.usageRangeHours}&limit=12`;
}

function contentAnalyticsRequestKey() {
  const captureState = state.settings?.captureMessageContent === true
    ? "enabled"
    : state.settings?.captureMessageContent === false
      ? "disabled"
      : "unknown";
  return `content:720:8:8:${captureState}`;
}

function contentAnalyticsGeneration(snapshot) {
  const value = snapshot?.analyticsGeneration;
  const numeric = value === null || value === undefined ? NaN : Number(value);
  return Number.isSafeInteger(numeric) && numeric >= 0 ? numeric : null;
}

function resetDisplayedContentAnalytics() {
  state.contentAnalyticsRequestRevision += 1;
  state.contentAnalyticsValidatedRequestKey = null;
  state.contentAnalyticsLastAutomaticAttempt = 0;
  state.contentAnalytics = null;
  state.contentAnalyticsError = null;
  state.contentAnalyticsLastSuccess = null;
  state.contentSessions = null;
  state.contentSessionsError = null;
  state.contentSessionsLastSuccess = null;
}

function contentAnalyticsSnapshotMayCommit(snapshot) {
  const generation = contentAnalyticsGeneration(snapshot);
  if (
    generation !== null
    && state.contentAnalyticsObservedGeneration !== null
    && generation < state.contentAnalyticsObservedGeneration
  ) return false;
  if (generation !== null) {
    state.contentAnalyticsObservedGeneration = generation;
  }
  return true;
}

function applyContentStorageSnapshot(snapshot) {
  const previousGeneration = state.contentAnalyticsObservedGeneration;
  const previousCount = state.contentStorage?.messageCount;
  const generation = contentAnalyticsGeneration(snapshot);
  if (
    generation !== null
    && previousGeneration !== null
    && generation < previousGeneration
  ) return false;
  state.contentStorage = snapshot;
  state.contentStorageError = null;
  state.contentStorageLastSuccess = new Date();
  if (generation === null) return false;
  state.contentAnalyticsObservedGeneration = generation;
  if (previousGeneration === null || previousGeneration === generation) {
    return false;
  }

  // The generation also moves when the service only lets go of its caches. Deleted messages leave the page at once;
  // otherwise the counts stay until the new ones have been read.
  if (Number.isFinite(previousCount) && snapshot.messageCount >= previousCount) {
    state.contentAnalyticsRequestRevision += 1;
    state.contentAnalyticsValidatedRequestKey = null;
    state.contentAnalyticsLastAutomaticAttempt = 0;
  } else resetDisplayedContentAnalytics();
  state.contentAnalyticsObservedGeneration = generation;
  state.lowPriorityRefreshQueued = true;
  return true;
}

function usageRangeLabel(hours = state.usageRangeHours) {
  if (hours === 0) return "全部历史";
  if (hours === 24) return "24 小时";
  if (hours === 168) return "7 天";
  if (hours === 720) return "30 天";
  return `${integer.format(hours)} 小时`;
}

function dashboardCardIsVisible(cardId) {
  if (state.wantedCards?.has(cardId)) return true;
  const card = $(`[data-card-id="${CSS.escape(cardId)}"]`);
  return Boolean(
    card
    && !card.classList.contains("layout-hidden")
    && getComputedStyle(card).display !== "none"
    && card.getClientRects().length > 0,
  );
}

async function refresh({
  forceAuxiliary = false,
  deferAuxiliary = false,
  foreground = false,
} = {}) {
  if (!token) return;
  if (state.loading && !foreground) {
    state.refreshQueued = true;
    state.refreshQueuedForceAuxiliary ||= forceAuxiliary;
    return;
  }
  if (foreground) state.refreshRequestController?.abort();
  const requestController = new AbortController();
  const revision = ++state.refreshRevision;
  const quotaGeneration = state.quotaScopeRevision;
  state.refreshRequestController = requestController;
  state.loading = true;
  try {
    const lastAuxiliaryActivity = Math.max(
      state.lastAuxiliaryRefresh,
      state.lastAuxiliaryAttempt,
    );
    const auxiliaryDue = forceAuxiliary
      || !lastAuxiliaryActivity
      || Date.now() - lastAuxiliaryActivity >= (
        document.hidden
          ? auxiliaryRefreshMilliseconds.hidden
          : auxiliaryRefreshMilliseconds.visible
      );
    if (auxiliaryDue && !deferAuxiliary) {
      void refreshAuxiliary({
        includeHistory: false,
        force: forceAuxiliary,
      });
    }
    const refreshOverview = api(
      foreground ? "/api/v1/live/foreground-refresh" : "/api/v1/live",
      foreground
        ? { method: "POST", signal: requestController.signal }
        : { signal: requestController.signal },
    )
      .then(({capacityPreview, ...value}) => {
        if (revision !== state.refreshRevision || quotaGeneration !== state.quotaScopeRevision) return;
        // Do not persist the server's short-lived capacity preview in localStorage.
        state.capacityPreview = capacityPreview;
        state.overview = state.sessionContentSuppressed
          ? {
              ...value,
              activeSessions: Array.isArray(value?.activeSessions)
                ? value.activeSessions.map(sessionWithoutCapturedContent)
                : [],
            }
          : value;
        state.overviewError = null;
        state.instanceExpired = false;
        renderStaleDashboardBlocker();
        state.lastSuccess = new Date();
        state.cacheProvenance.overview = false;
        // The recovery poll must also recover a missed graph notification.
        // The existing per-slice timer keeps this bounded during normal SSE.
        state.telemetrySliceDirty.history ||= dashboardCardIsVisible("history");
        saveLastGoodDashboardSlice(
          "overview",
          state.overview,
          "/api/v1/live",
        );
        renderLiveOverview();
        if (foreground && !capacityPreview && value.codex?.quotaAssessment?.lead?.source === "codex_jsonl"
            && !document.hidden && document.body?.dataset?.providerView === "overview")
          window.dispatchEvent(new Event("tokenscope:foreground-quota"));
        if (dashboardCardIsVisible("speed")) void refreshSpeed();
      })
      .catch(error => {
        if (revision !== state.refreshRevision || quotaGeneration !== state.quotaScopeRevision || apiRequestWasAborted(error)) return;
        state.instanceExpired ||= error?.code === "stale_dashboard_token";
        renderStaleDashboardBlocker();
        state.overviewError = String(error?.message || error || "总览暂不可用");
        if (state.capacityPreview?.possibleOffLedger)
          state.capacityPreview = { ...state.capacityPreview, possibleOffLedger: false };
        renderLiveOverview();
      });
    const refreshProcesses = api("/api/v1/processes", {
      signal: requestController.signal,
    })
      .then(value => {
        if (revision !== state.refreshRevision) return;
        state.processes = value;
        state.processesError = null;
        state.cacheProvenance.processes = false;
        saveLastGoodDashboardSlice("processes", value, "/api/v1/processes");
        renderProcesses();
      })
      .catch(error => {
        if (revision !== state.refreshRevision || apiRequestWasAborted(error)) return;
        state.instanceExpired ||= error?.code === "stale_dashboard_token";
        renderStaleDashboardBlocker();
        state.processesError = String(error?.message || error || "进程数据暂不可用");
        renderProcesses();
      });
    // Only the foreground flush is a commit barrier for the next ledger
    // and graph reads. Process sampling has its own revision and error UI.
    if (foreground) await refreshOverview;
    else await Promise.all([refreshOverview, refreshProcesses]);
    if (revision !== state.refreshRevision) return;
    if (state.instanceExpired) setHealth("stale", "页面已过期");
  } catch (error) {
    if (revision !== state.refreshRevision || apiRequestWasAborted(error)) return;
    setHealth("stale", "连接失败");
    $("#freshness").textContent = error.message;
    render();
  } finally {
    if (revision !== state.refreshRevision) return;
    if (state.refreshRequestController === requestController) {
      state.refreshRequestController = null;
    }
    state.loading = false;
    // Pace from completion, not from request start. A large local database can
    // keep /live busy longer than the nominal refresh interval; anchoring SSE
    // throttling at request start then caused continuous writes to launch the
    // next expensive snapshot immediately after the previous one completed.
    state.lastTelemetryRefresh = Date.now();
    clearTimeout(state.telemetryRefreshTimer);
    state.telemetryRefreshTimer = null;
    scheduleTelemetrySliceRefresh();
    if (state.refreshQueued && !document.hidden) {
      const queuedForceAuxiliary = state.refreshQueuedForceAuxiliary;
      state.refreshQueued = false;
      state.refreshQueuedForceAuxiliary = false;
      // The queued pass only catches up live telemetry. Auxiliary freshness is
      // decided by its own attempt/success clock; forcing it here turns one
      // slow local query into an immediate full-dashboard retry loop.
      queueMicrotask(() => void refresh({
        forceAuxiliary: queuedForceAuxiliary,
      }));
    } else {
      scheduleRefresh();
    }
  }
}

async function refreshAuxiliary({ includeHistory = true, force = false } = {}) {
  if (document.hidden) return;
  if (state.auxiliaryLoading) {
    state.auxiliaryRefreshQueued = true;
    state.auxiliaryRefreshQueuedIncludeHistory ||= includeHistory;
    state.auxiliaryRefreshQueuedForce ||= force;
    return;
  }
  state.auxiliaryLoading = true;
  state.lastAuxiliaryAttempt = Date.now();
  const historyRevision = state.auxiliaryHistoryRevision;
  let requestAborted = false;
  let requestedUsageAnalyticsPath = null;
  const now = Date.now();
  const requestedCards = {
    usageSummary: dashboardCardIsVisible("usage-summary")
      && auxiliarySliceIsDue("usageSummary", now, force),
    usageCapacity: dashboardCardIsVisible("usage-summary")
      && auxiliarySliceIsDue("usageCapacity", now, force),
    sessions: dashboardCardIsVisible("sessions") && nearDashboardPanel("#sessions")
      && auxiliarySliceIsDue("sessionCatalog", now, force),
    history: includeHistory && dashboardCardIsVisible("history"),
  };
  const sessionTitleRevision = requestedCards.sessions
    ? state.sessionTitleRefreshRevision
    : null;
  let catalogRevision = null;
  try {
    const requestedSessionCatalogPath = requestedCards.sessions
      ? sessionCatalogPath()
      : null;
    requestedUsageAnalyticsPath = dashboardCardIsVisible("tools")
      ? usageAnalyticsPath()
      : null;
    const priorityRequest = async (
      slice,
      request,
      onSuccess,
      onFailure,
    ) => {
      state.auxiliarySliceLastAttempt[slice] = Date.now();
      try {
        const value = await request();
        if (onSuccess(value) === false) return false;
        const generatedAt = usageAnalyticsSnapshotDate(value);
        state.auxiliarySliceLastSuccess[slice] = generatedAt
          ? Math.min(Date.now(), generatedAt.getTime())
          : Date.now();
        return true;
      } catch (error) {
        if (apiRequestWasAborted(error)) {
          requestAborted = true;
          state.auxiliarySliceLastAttempt[slice] = 0;
          return false;
        }
        onFailure(String(error.message || error));
        return false;
      }
    };

    if (requestedCards.sessions) {
      catalogRevision = ++state.sessionCatalogRevision;
      state.sessionCatalogLoading = true;
    }
    if (requestedCards.usageSummary) {
      const summaryRevision = state.usageSummaryRequestRevision =
        (state.usageSummaryRequestRevision || 0) + 1;
      state.usageSummaryInFlight = true;
      await priorityRequest(
        "usageSummary",
        () => api("/api/v1/usage/summary"),
        value => {
          if (summaryRevision !== state.usageSummaryRequestRevision) return false;
          acceptUsageSummary(value);
        },
        error => {
          if (summaryRevision !== state.usageSummaryRequestRevision) return;
          state.usageSummaryError = error;
        },
      ).finally(() => {
        if (summaryRevision === state.usageSummaryRequestRevision) state.usageSummaryInFlight = false;
      });
    }
    // Keep heavy reads serial. Finish the two first-screen tiles before
    // starting a catalog scan and recheck visibility after each wait.
    if (requestedCards.usageCapacity && !requestAborted && !document.hidden
        && dashboardCardIsVisible("usage-summary")) {
      const quotaGeneration = state.quotaScopeRevision;
      await priorityRequest(
        "usageCapacity",
        () => api("/api/v1/usage/capacity"),
        value => {
          if (quotaGeneration !== state.quotaScopeRevision) return;
          state.usageCapacity = value;
          state.usageCapacityError = null;
          state.usageCapacityLastSuccess = usageAnalyticsSnapshotDate(value);
          state.cacheProvenance.usageCapacity = false;
          renderUsageCapacityEstimate();
          saveLastGoodDashboardSlice(
            "usageCapacity",
            value,
            "/api/v1/usage/capacity",
          );
        },
        error => {
          if (quotaGeneration !== state.quotaScopeRevision) return;
          state.usageCapacityError = error;
          renderUsageCapacityEstimate();
        },
      );
    }
    if (requestedCards.sessions && !requestAborted && !document.hidden
        && dashboardCardIsVisible("sessions") && nearDashboardPanel("#sessions")
        && catalogRevision === state.sessionCatalogRevision) {
      await priorityRequest(
        "sessionCatalog",
        () => api(requestedSessionCatalogPath),
        value => {
          if (
            requestedSessionCatalogPath !== sessionCatalogPath()
            || catalogRevision !== state.sessionCatalogRevision
          ) return false;
          applySessionCatalogPage(value);
          acknowledgeSessionTitleRefresh(sessionTitleRevision);
          state.sessionCatalogRequestKey = requestedSessionCatalogPath;
          state.cacheProvenance.sessionCatalog = false;
          state.sessionCatalogError = null;
          state.sessionCatalogLoading = false;
          renderSessionView();
          saveLastGoodDashboardSlice(
            "sessionCatalog",
            state.sessionCatalog,
            requestedSessionCatalogPath,
          );
          return true;
        },
        error => {
          if (catalogRevision !== state.sessionCatalogRevision) return;
          state.sessionCatalogError = error;
          state.sessionCatalogLoading = false;
          renderSessionView();
        },
      );
    }
    if (requestAborted) return;

    if (
      requestedCards.history
      && historyRevision === state.auxiliaryHistoryRevision
    ) await refreshHistorySeriesOnly();
    state.lastAuxiliaryRefresh = Date.now();
  } catch (error) {
    $("#freshness").textContent = `辅助数据刷新失败：${error.message}`;
  } finally {
    if (
      catalogRevision !== null
      && catalogRevision === state.sessionCatalogRevision
    ) {
      state.sessionCatalogLoading = false;
      if (state.sessionCatalog && state.sessionCatalogRequestKey === null && !state.sessionCatalogError && !document.hidden)
        queueMicrotask(() => void refreshSessionCatalog());
    }
    if (
      state.sessionTitleRefreshQueued
      && !state.sessionTitleRefreshRunning
      && !document.hidden
      && !state.sessionCatalogLoading
    ) scheduleSessionTitleRefresh();
    state.auxiliaryLoading = false;
    for (const done of state.readWaiters?.splice(0) ?? []) done();
    if (state.auxiliaryRefreshQueued && !document.hidden) {
      const queuedIncludeHistory = state.auxiliaryRefreshQueuedIncludeHistory;
      const queuedForce = state.auxiliaryRefreshQueuedForce;
      state.auxiliaryRefreshQueued = false;
      state.auxiliaryRefreshQueuedIncludeHistory = false;
      state.auxiliaryRefreshQueuedForce = false;
      queueMicrotask(() => void refreshAuxiliary({
        includeHistory: queuedIncludeHistory,
        force: queuedForce,
      }));
    }
  }
  if (!requestAborted) {
    scheduleLowPriorityAuxiliary(
      requestedUsageAnalyticsPath,
      state.dashboardMode === "advanced" ? 3000 : 0,
    );
  }
}

function scheduleLowPriorityAuxiliary(
  requestedUsageAnalyticsPath,
  delayMilliseconds = 0,
) {
  clearTimeout(state.lowPriorityRefreshTimer);
  state.lowPriorityRefreshTimer = setTimeout(() => {
    state.lowPriorityRefreshTimer = null;
    if (document.hidden) return;
    void refreshLowPriorityAuxiliary(requestedUsageAnalyticsPath);
  }, Math.max(0, delayMilliseconds));
}

function scheduleSlowAnalyticsAgeRefresh() {
  clearTimeout(state.slowAnalyticsAgeTimer);
  state.slowAnalyticsAgeTimer = null;
  if (document.hidden) return;
  state.slowAnalyticsAgeTimer = setTimeout(() => {
    state.slowAnalyticsAgeTimer = null;
    if (document.hidden) return;
    renderUsageCapacityEstimate();
    renderUsageAnalytics();
    renderContentAnalytics();
    scheduleSlowAnalyticsAgeRefresh();
  }, 60000);
}

function prepareSlowAnalyticsForVisibleResume() {
  if (
    state.usageAnalyticsValidatedRequestKey
    && !state.usageAnalyticsError
  ) {
    state.usageAnalyticsValidatedRequestKey = null;
    state.usageAnalyticsLastAutomaticAttempt = 0;
  }
  if (
    state.contentAnalyticsValidatedRequestKey
    && !state.contentAnalyticsError
  ) {
    state.contentAnalyticsValidatedRequestKey = null;
    state.contentAnalyticsLastAutomaticAttempt = 0;
  }
}

async function refreshLowPriorityAuxiliary(requestedUsageAnalyticsPath) {
  if (document.hidden) return;
  if (state.lowPriorityLoading) {
    state.lowPriorityRefreshQueued = true;
    return;
  }
  const requestedCards = {
    diagnostics: dashboardCardIsVisible("diagnostics"),
    history: dashboardCardIsVisible("history"),
    otel: dashboardCardIsVisible("otel"),
    content: dashboardCardIsVisible("content"),
    tools: dashboardCardIsVisible("tools"),
  };
  const requestCompatibility = requestedCards.diagnostics;
  const requestBackfill = requestedCards.diagnostics || requestedCards.history;
  const requestOtel = requestedCards.diagnostics || requestedCards.otel;
  const now = Date.now();
  const requestedContentAnalyticsKey = contentAnalyticsRequestKey();
  const requestContentAnalytics = requestedCards.content
    && state.contentAnalyticsValidatedRequestKey !== requestedContentAnalyticsKey
    && (
      !state.contentAnalyticsLastAutomaticAttempt
      || now - state.contentAnalyticsLastAutomaticAttempt
        >= slowAnalyticsRetryMilliseconds
    );
  const requestContentStorage = requestedCards.content;
  const requestUsage = requestedCards.tools
    && requestedUsageAnalyticsPath
    && state.usageAnalyticsValidatedRequestKey !== requestedUsageAnalyticsPath
    && (
      !state.usageAnalyticsLastAutomaticAttempt
      || now - state.usageAnalyticsLastAutomaticAttempt
        >= slowAnalyticsRetryMilliseconds
    );
  if (
    !requestCompatibility
    && !requestBackfill
    && !requestOtel
    && !requestContentAnalytics
    && !requestContentStorage
    && !requestUsage
  ) return;
  if (requestUsage) state.usageAnalyticsLastAutomaticAttempt = now;
  if (requestContentAnalytics) state.contentAnalyticsLastAutomaticAttempt = now;
  const contentAnalyticsRevision = requestContentAnalytics
    ? ++state.contentAnalyticsRequestRevision
    : null;
  state.lowPriorityLoading = true;
  try {
    const requests = [
      requestCompatibility
        ? () => api("/api/v1/compatibility")
        : () => Promise.resolve(null),
      requestBackfill
        ? () => api("/api/v1/backfill/status")
        : () => Promise.resolve(null),
      requestOtel
        ? () => api("/api/v1/otel/status")
        : () => Promise.resolve(null),
      requestUsage
        ? () => api(requestedUsageAnalyticsPath, {
          timeoutMilliseconds: usageAnalyticsRequestTimeoutMilliseconds,
        })
        : () => Promise.resolve(null),
      requestContentAnalytics ? () => api("/api/v1/analytics/content", {
        method: "POST",
        timeoutMilliseconds: contentAnalyticsRequestTimeoutMilliseconds,
        body: JSON.stringify({
          hours: 24 * 30,
          limit: 8,
          sessionLimit: 8,
          keywords: null,
        }),
      }) : () => Promise.resolve(null),
      requestContentStorage
        ? () => api("/api/v1/content/storage")
        : () => Promise.resolve(null),
    ];
    const [
      compatibility,
      backfill,
      otel,
      usage,
      content,
      contentStorage,
    ] = await allSettledWithConcurrency(requests, 1);
    if (requestCompatibility && compatibility.status === "fulfilled") {
      state.compatibility = compatibility.value;
      state.compatibilityError = null;
      state.compatibilityLastSuccess = new Date();
    } else if (requestCompatibility) {
      state.compatibilityError = String(
        compatibility.reason || "兼容性状态暂不可用",
      );
    }
    if (requestBackfill && backfill.status === "fulfilled") {
      state.backfill = backfill.value;
      state.backfillError = null;
      state.backfillLastSuccess = new Date();
    } else if (requestBackfill) {
      state.backfillError = String(backfill.reason || "历史回填状态暂不可用");
    }
    if (requestOtel && otel.status === "fulfilled") {
      state.otel = otel.value;
      state.otelError = null;
      state.otelLastSuccess = new Date();
    } else if (requestOtel) {
      state.otelError = String(otel.reason || "官方 OTel 状态暂不可用");
    }
    if (
      requestContentAnalytics
      && contentAnalyticsRevision === state.contentAnalyticsRequestRevision
    ) {
      if (content.status === "fulfilled") {
        if (contentAnalyticsSnapshotMayCommit(content.value)) {
          state.contentAnalytics = content.value;
          state.contentAnalyticsError = null;
          state.contentAnalyticsLastSuccess = usageAnalyticsSnapshotDate(content.value)
            || new Date();
          state.contentAnalyticsValidatedRequestKey = requestedContentAnalyticsKey;
          state.contentSessions = content.value;
          state.contentSessionsError = null;
          state.contentSessionsLastSuccess = state.contentAnalyticsLastSuccess;
        } else {
          state.contentAnalyticsLastAutomaticAttempt = 0;
          state.lowPriorityRefreshQueued = true;
        }
      } else if (apiRequestWasAborted(content.reason)) {
        state.contentAnalyticsLastAutomaticAttempt = 0;
      } else {
        state.contentAnalyticsError = String(
          content.reason || "内容聚合暂不可用",
        );
        state.contentSessionsError = state.contentAnalyticsError;
      }
    }
    if (
      requestUsage
      && usage.status === "fulfilled"
      && requestedUsageAnalyticsPath === usageAnalyticsPath()
    ) {
      state.usageAnalytics = usage.value;
      state.usageAnalyticsError = null;
      state.usageAnalyticsLastSuccess = usageAnalyticsSnapshotDate(usage.value);
      state.usageAnalyticsValidatedRequestKey = requestedUsageAnalyticsPath;
      state.cacheProvenance.usageAnalytics = false;
      saveLastGoodDashboardSlice(
        "usageAnalytics",
        usage.value,
        requestedUsageAnalyticsPath,
      );
    } else if (requestUsage && usage.status === "rejected") {
      if (apiRequestWasAborted(usage.reason)) {
        state.usageAnalyticsLastAutomaticAttempt = 0;
      } else {
        state.usageAnalyticsError = String(
          usage.reason || "使用维度暂不可用",
        );
      }
    }
    if (requestContentStorage && contentStorage.status === "fulfilled") {
      applyContentStorageSnapshot(contentStorage.value);
    } else if (requestContentStorage) {
      state.contentStorageError = String(
        contentStorage.reason || "内容存储状态暂不可用",
      );
    }
    render();
  } finally {
    state.lowPriorityLoading = false;
    if (state.lowPriorityRefreshQueued && !document.hidden) {
      state.lowPriorityRefreshQueued = false;
      const currentUsagePath = dashboardCardIsVisible("tools")
        ? usageAnalyticsPath()
        : null;
      queueMicrotask(() => void refreshLowPriorityAuxiliary(currentUsagePath));
    }
  }
}

async function refreshHistorySeriesOnly() {
  if (document.hidden || !token) return;
  const requestedRange = selectedHistoryRange();
  if (requestedRange.invalid) {
    state.historySeriesError = "请选择有效的历史开始与结束日期";
    renderHistory(state.historySeries);
    return;
  }
  const requestedKey = historyRangeRequestKey(requestedRange);
  const requestedPath = historySeriesPath(requestedRange);
  if (state.historySeriesLoading) {
    // An SSE signal can arrive while the same range is still being read. The
    // in-flight response may predate that signal, so coalesce exactly one
    // follow-up read even when the request key is unchanged.
    state.historySeriesRefreshQueued = true;
    return;
  }
  state.historySeriesLoading = true;
  state.historySeriesInFlightRequestKey = requestedPath;
  try {
    const series = await api(requestedPath);
    if (historyRangeRequestKey() !== requestedKey) {
      state.historySeriesRefreshQueued = true;
      return;
    }
    state.historySeries = series;
    state.historySeriesRequestKey = requestedPath;
    state.historySeriesError = null;
    state.historySeriesLastSuccess = new Date();
    state.cacheProvenance.historySeries = false;
    renderHistory(state.historySeries);
    saveLastGoodDashboardSlice("historySeries", series, requestedPath);
  } catch (error) {
    if (apiRequestWasAborted(error)) return;
    if (historyRangeRequestKey() !== requestedKey) {
      state.historySeriesRefreshQueued = true;
      return;
    }
    state.historySeriesError = String(error.message || error);
    renderHistory(state.historySeries);
  } finally {
    if (state.historySeriesInFlightRequestKey === requestedPath) {
      state.historySeriesInFlightRequestKey = null;
    }
    state.historySeriesLoading = false;
    if (state.historySeriesRefreshQueued && !document.hidden) {
      state.historySeriesRefreshQueued = false;
      queueMicrotask(() => void refreshHistorySeriesOnly());
    }
  }
}

async function refreshSelectedHistory() {
  // The chosen range is marked at once. The curve of the last one stays until the new one has been read.
  state.historySeriesError = null;
  renderHistory(state.historySeries);
  await refreshHistorySeriesOnly();
}

async function refreshSelectedUsageAnalytics({ force = false } = {}) {
  const requestedPath = usageAnalyticsPath();
  const requestPath = force
    ? `${requestedPath}&refresh=true`
    : requestedPath;
  state.usageAnalyticsError = null;
  state.usageAnalyticsLastAutomaticAttempt = Date.now();
  const revision = state.usageAnalyticsRevision = (state.usageAnalyticsRevision ?? 0) + 1;
  renderUsageAnalytics();
  try {
    const usage = await api(requestPath, {
      timeoutMilliseconds: usageAnalyticsRequestTimeoutMilliseconds,
    });
    if (requestedPath !== usageAnalyticsPath() || revision !== state.usageAnalyticsRevision) return;
    state.usageAnalytics = usage;
    state.usageAnalyticsError = null;
    state.usageAnalyticsLastSuccess = usageAnalyticsSnapshotDate(usage);
    state.usageAnalyticsValidatedRequestKey = requestedPath;
    state.cacheProvenance.usageAnalytics = false;
    saveLastGoodDashboardSlice("usageAnalytics", usage, requestedPath);
  } catch (error) {
    if (requestedPath !== usageAnalyticsPath() || revision !== state.usageAnalyticsRevision) return;
    if (apiRequestWasAborted(error)) {
      state.usageAnalyticsLastAutomaticAttempt = 0;
      state.usageAnalyticsValidatedRequestKey = null;
    } else {
      state.usageAnalyticsError = String(error.message || error);
    }
  }
  renderUsageAnalytics();
}

async function refreshSelectedContentAnalytics() {
  const requestedKey = contentAnalyticsRequestKey();
  const revision = ++state.contentAnalyticsRequestRevision;
  state.contentAnalyticsError = null;
  state.contentSessionsError = null;
  state.contentAnalyticsLastAutomaticAttempt = Date.now();
  renderContentAnalytics();
  try {
    const content = await api("/api/v1/analytics/content", {
      method: "POST",
      timeoutMilliseconds: contentAnalyticsRequestTimeoutMilliseconds,
      body: JSON.stringify({
        hours: 24 * 30,
        limit: 8,
        sessionLimit: 8,
        keywords: null,
        refresh: true,
      }),
    });
    if (
      revision !== state.contentAnalyticsRequestRevision
      || requestedKey !== contentAnalyticsRequestKey()
    ) return;
    if (!contentAnalyticsSnapshotMayCommit(content)) {
      state.contentAnalyticsLastAutomaticAttempt = 0;
      return;
    }
    state.contentAnalytics = content;
    state.contentAnalyticsError = null;
    state.contentAnalyticsLastSuccess = usageAnalyticsSnapshotDate(content)
      || new Date();
    state.contentAnalyticsValidatedRequestKey = requestedKey;
    state.contentSessions = content;
    state.contentSessionsError = null;
    state.contentSessionsLastSuccess = state.contentAnalyticsLastSuccess;
  } catch (error) {
    if (
      revision !== state.contentAnalyticsRequestRevision
      || requestedKey !== contentAnalyticsRequestKey()
    ) return;
    if (apiRequestWasAborted(error)) {
      state.contentAnalyticsLastAutomaticAttempt = 0;
      state.contentAnalyticsValidatedRequestKey = null;
    } else {
      state.contentAnalyticsError = String(error.message || error);
      state.contentSessionsError = state.contentAnalyticsError;
    }
  }
  renderContentAnalytics();
}

function scheduleRefresh() {
  clearTimeout(state.refreshTimer);
  state.refreshTimer = null;
  if (document.hidden) return;
  const active = state.overview?.codex?.activeSessionCount > 0;
  // SSE requests an immediate refresh on real telemetry changes. Keep this
  // timer as a bounded recovery poll instead of duplicating every SSE update.
  const delay = active
    ? Math.max(
        state.settings?.activeRefreshMilliseconds || 1500,
        telemetryRefreshMinimumMilliseconds,
      )
    : (state.settings?.idleRefreshMilliseconds || 15000);
  state.refreshTimer = setTimeout(refresh, delay);
}

async function allSettledWithConcurrency(taskFactories, maximumConcurrency) {
  const results = new Array(taskFactories.length);
  const workerCount = Math.min(
    Math.max(1, maximumConcurrency),
    taskFactories.length,
  );
  let nextIndex = 0;
  const workers = Array.from({ length: workerCount }, async () => {
    while (nextIndex < taskFactories.length) {
      const index = nextIndex++;
      try {
        results[index] = {
          status: "fulfilled",
          value: await taskFactories[index](),
        };
      } catch (reason) {
        results[index] = { status: "rejected", reason };
      }
    }
  });
  await Promise.all(workers);
  return results;
}

const quotaSourceLabels = Object.freeze({
  codex_app_server_v2: "Codex 官方应用服务",
  codex_jsonl: "Codex 本地会话记录",
  legacy_flat: "旧版兼容来源",
});

function quotaSourceLabel(source) {
  return quotaSourceLabels[source] || "来源未知";
}

// A limit is called by its length, as on every other page. Its place in the reply names it only when no length is known.
function quotaWindowLabel(name, minutes) {
  if (minutes > 0) return quotaDurationLabel(minutes) + "额度";
  const normalized = String(name || "").toLocaleLowerCase("en-US");
  if (normalized === "primary") return "当前额度";
  if (normalized === "secondary") return "另一份额度";
  return nonBlank(name) || "其他额度";
}

function validQuotaTimestamp(value) {
  if (!value) return null;
  const timestamp = new Date(value);
  return Number.isFinite(timestamp.getTime()) ? timestamp : null;
}

function quotaDurationLabel(minutes) {
  if (!Number.isFinite(minutes) || minutes <= 0) return "窗口未知";
  if (minutes % (24 * 60) === 0) return `${minutes / (24 * 60)} 天`;
  if (minutes % 60 === 0) return `${minutes / 60} 小时`;
  return `${minutes} 分钟`;
}

function quotaFetchedLabel(value) {
  const fetchedAt = validQuotaTimestamp(value);
  return fetchedAt
    ? fetchedAt.toLocaleString("zh-CN", {
      month: "numeric",
      day: "numeric",
      hour: "2-digit",
      minute: "2-digit",
      second: "2-digit",
    })
    : "未知";
}

function quotaPresentation(codex) {
  const assessment = codex?.quotaAssessment || {};
  const windows = Array.isArray(assessment.windows) ? assessment.windows : [];
  const sources = Array.isArray(assessment.sources) ? assessment.sources : [];
  const severity = ["normal", "stale", "warning", "critical"].includes(
    String(codex?.quotaSeverity || "").toLocaleLowerCase("en-US"))
    ? String(codex.quotaSeverity).toLocaleLowerCase("en-US")
    : "stale";
  return {
    windows,
    primary: assessment.primary || null,
    secondary: assessment.secondary || null,
    lead: assessment.lead || null,
    sourceLabels: sources.map(quotaSourceLabel),
    hasFresh: assessment.hasFresh === true,
    hasStale: assessment.hasStale === true,
    hasConflict: assessment.hasConflict === true,
    maximumFreshUsedPercent:
      typeof assessment.maximumFreshUsedPercent === "number"
        ? assessment.maximumFreshUsedPercent
        : null,
    severity,
  };
}

function quotaRemainingPercent(quotaWindow) {
  if (quotaWindow?.windowMinutes === 0 && !quotaWindow.resetsAt) return null;
  const usedPercent = quotaWindow?.usedPercent;
  return Number.isFinite(usedPercent)
    ? Math.max(0, Math.min(100, 100 - usedPercent))
    : null;
}

// The source of an earlier reading is this page's own cache (true) or the answer before the failed one (its error).
function quotaWindowStatus(window, fromCache = false) {
  if (window.hasConflict) return { label: "来源冲突", className: "conflict" };
  if (window.resetsAt && Date.parse(window.resetsAt) <= Date.now()) {
    return { label: "已过重置点", className: "stale" };
  }
  if (fromCache) return { label: fromCache === true ? "缓存值" : "更新失败", className: "stale" };
  if (window.isStale && window.isLastGood) {
    return { label: "上次有效", className: "stale" };
  }
  if (window.isStale) return { label: "已过期", className: "stale" };
  if (!validQuotaTimestamp(window.resetsAt)) return { label: "缺重置时刻", className: "stale" };
  if (!validQuotaTimestamp(window.observedAt)) return { label: "缺观测时刻", className: "stale" };
  return { label: "实时", className: "live" };
}

function quotaObservedLabel(window) {
  return validQuotaTimestamp(window?.observedAt) ? quotaFetchedLabel(window.observedAt) : "未报告观测时间";
}

const figureSeen = value => new Date(value).toDateString() === new Date().toDateString()
  ? new Date(value).toLocaleTimeString("zh-CN", { hour: "2-digit", minute: "2-digit", hourCycle: "h23" })
  : new Date(value).toLocaleString("zh-CN", { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hourCycle: "h23" });

function quotaWindowRow(name, window, fromCache = false, summarized = false) {
  const label = quotaWindowLabel(name, window?.windowMinutes);
  if (!window) {
    return `
      <div class="quota-window-row missing" data-quota-window="${escapeHtml(name)}">
        <strong>${escapeHtml(label)}</strong><span>未知</span>
        <small>来源未提供；不会按 0 或“无限”处理</small>
      </div>`;
  }

  if (window.windowMinutes === 0 && !window.resetsAt) {
    return `<div class="quota-window-row missing" data-quota-window="${escapeHtml(name)}">
      <strong>${escapeHtml(label)}</strong><span>未报告有效时长与重置点</span>
      <small>最近记录 ${escapeHtml(quotaFetchedLabel(window.fetchedAt))} · ${escapeHtml(quotaSourceLabel(window.source))}</small></div>`;
  }
  const status = quotaWindowStatus(window, fromCache);
  if (summarized && status.className === "live") {
    return `<div class="quota-window-row live" data-quota-window="${escapeHtml(name)}">
      <strong>${escapeHtml(label)}</strong><span>${escapeHtml(quotaSourceLabel(window.source))}</span>
      <small>观测 ${escapeHtml(quotaObservedLabel(window))} · 抓取 ${escapeHtml(quotaFetchedLabel(window.fetchedAt))}</small></div>`;
  }
  const remainingPercent = quotaRemainingPercent(window);
  const resetText = window.resetsAt ? `重置 ${resetLabel(window.resetsAt)}` : "未报告重置时间";
  const over = remainingPercent != null && status.label === "已过重置点";
  const figure = pageFigures.current?.all().find(row => row.provider === "openai" && row.minutes === window.windowMinutes);
  if (figure) {
    const words = quotaWords(figure, figureSeen);
    return `<div class="quota-window-row ${words.ring === "live" ? "live" : figure.state === "conflict" ? "conflict" : "stale"}" data-quota-window="${escapeHtml(window.windowName)}">
      <div><strong>${escapeHtml(label)}</strong></div>
      <span>${escapeHtml(words.text)}${words.ring === "live" ? " 剩余" : ""}</span>
      <small>${escapeHtml([words.note, figure.resetsAt && "重置 " + resetLabel(figure.resetsAt), quotaSourceLabel(figure.source),
        words.ring === "live" && "观测 " + figureSeen(figure.readAt)].filter(Boolean).join(" · "))}</small>
    </div>`;
  }
  return `
    <div class="quota-window-row ${status.className}" data-quota-window="${escapeHtml(window.windowName)}">
      <div><strong>${escapeHtml(label)}</strong><small>${escapeHtml(status.label)}</small></div>
      <span>${remainingPercent == null ? "未知" : over ? "已重置，等新读数" : `${remainingPercent.toFixed(1)}% 剩余`}</span>
      <small>${over ? `重置前余 ${remainingPercent.toFixed(1)}% · ` : ""}${escapeHtml(resetText)} · ${escapeHtml(quotaSourceLabel(window.source))} · 观测 ${escapeHtml(quotaObservedLabel(window))} · 抓取 ${escapeHtml(quotaFetchedLabel(window.fetchedAt))}</small>
    </div>`;
}

// A window that an answer leaves out or cannot read keeps its last reading, by name and time.
function standingQuota(windows, lead) {
  const held = state.shownQuota, account = cycleAccount(lead);
  const same = held && (!account || !held.account || account === held.account);
  const rows = new Map(windows);
  const last = window => ({ ...window, isStale: true, isLastGood: true });
  for (const [name, window] of same ? held.rows : []) {
    const given = rows.get(name);
    if (quotaRemainingPercent(given) != null) continue;
    // The service has no such window any more once its own answer does without it after the reset.
    if (lead && !given && Date.parse(window.resetsAt) <= Date.now()) continue;
    rows.set(name, { ...last(window), hasConflict: given?.hasConflict === true });
  }
  const read = quotaRemainingPercent(lead) != null;
  const shown = { rows, lead: read || !same || !held.lead ? lead : { ...last(held.lead), hasConflict: lead?.hasConflict === true } };
  state.shownQuota = { account: account ?? (same ? held.account : null), lead: read ? lead : same ? held.lead : null,
    rows: [...rows].filter(([, window]) => quotaRemainingPercent(window) != null),
    revision: account || !same ? state.quotaScopeRevision : held.revision };
  return shown;
}

function renderQuota(codex) {
  const fromCache = state.cacheProvenance.overview;
  const quota = quotaPresentation(codex);
  const lead = quota.lead;
  const remainingPercent = quotaRemainingPercent(lead);
  if (lead && !fromCache) {
    const key = JSON.stringify([lead.accountKeySource,lead.accountKey,lead.planType,lead.limitId,lead.windowName,
      lead.windowMinutes,lead.resetsAt,remainingPercent,lead.isStale,lead.isLastGood,lead.hasConflict,lead.source,
      Boolean(state.overviewError), quota.windows.map(w => [w.windowName,w.accountKey,w.isStale,w.isLastGood,w.hasConflict])]);
    const changed = liveQuota.current?.key !== key ||
      liveQuota.current?.preview?.possibleOffLedger !== state.capacityPreview?.possibleOffLedger ||
      liveQuota.current?.preview?.generatedAt !== state.capacityPreview?.generatedAt;
    liveQuota.current = { key, remainingPercent, lead, windows:quota.windows, preview:state.capacityPreview,
      snapshotAt:state.overview?.generatedAt };
    if (!changed && !lead.accountKey && !state.capacityPreview)
      window.dispatchEvent(new Event("tokenscope:local-quota"));
    if (document.getElementById("quick-look")?.hidden === false)
      window.dispatchEvent(new Event("tokenscope:live-windows"));
    if (changed) window.dispatchEvent(new Event("tokenscope:quota-reading"));
  } else if (!fromCache && !lead && liveQuota.current) {
    liveQuota.current = null;
    window.dispatchEvent(new Event("tokenscope:live-windows"));
    window.dispatchEvent(new Event("tokenscope:quota-reading"));
  }
  const primaryAndSecondary = [
    ["primary", quota.primary],
    ["secondary", quota.secondary],
  ];
  const otherWindows = quota.windows
    .filter(item => !["primary", "secondary"].includes(
      item.windowName.toLocaleLowerCase("en-US")))
    .map(item => [item.windowName, item]);
  const shown = standingQuota([...primaryAndSecondary, ...otherWindows], lead);
  const known = quotaRemainingPercent(shown.lead) != null;
  const status = known && quotaWindowStatus(shown.lead, fromCache || state.overviewError);
  const historical = status && status.className !== "live";
  const quotaBadge = $("#quota-source-badge");
  quotaBadge.textContent = !known ? "未收到有效读数"
    : (quotaScopeRemark(state.shownQuota) || status.label) + " · " + quotaSourceLabel(shown.lead.source) + (historical ? " · 当前待核" : "");
  quotaBadge.className = "source-badge " + (!known ? "partial"
    : historical ? "warning" : shown.lead.source === "codex_app_server_v2" ? "official" : "exact");

  $("#quota-windows").innerHTML = [...shown.rows]
    .map(([name, window]) => quotaWindowRow(name, window, fromCache || state.overviewError,
      window?.windowName === lead?.windowName && !$("#forecast-models").classList.contains("layout-hidden")))
    .join("");
}

// Whether the estimates are shown: beside the counts of the card, and in the curve below it.
function renderAccountingMode() {
  $$("[data-accounting-mode]").forEach(button => {
    const selected = button.dataset.accountingMode === state.accountingMode;
    button.classList.toggle("active", selected);
    button.setAttribute("aria-pressed", String(selected));
  });
  window.dispatchEvent(new Event("tokenscope:accounting-mode"));
}

function renderUsageCapacityEstimate() {
  const estimate = state.usageCapacity;
  const note = $("#usage-capacity-note");
  const metric = key => $(`[data-capacity-metric="${key}"]`);
  // What has been used is the other side of the figure that every page shows. The branches below still tell of the cycles.
  const figure = pageFigures.current && codexLimit(pageFigures.current), used100 = figure && quotaWords(figure, figureSeen, true);
  const present = (key, label, value, detail, prior = false) => {
    if (key === "quota-delta" && figure) {
      label = "本周期已用";
      value = used100.text;
      detail = [quotaDurationLabel(figure.minutes) + "额度", used100.note || used100.ring === "live" && figureSeen(figure.readAt) + " 读数"].filter(Boolean).join(" · ");
      prior = used100.ring !== "live";
    }
    const tile = metric(key);
    if (!tile) return;
    tile.querySelector("span").textContent = label;
    tile.querySelector("strong").textContent = value;
    tile.querySelector("small").textContent = detail;
    tile.classList?.toggle("prior-reading", prior);
  };
  // A cheap live reading can be newer than the independently refreshed 48h bill.
  // Use it directly, never relabel a cached model estimate after a switch.
  const live = state.cacheProvenance.overview || state.overviewError ? null : state.overview?.codex?.quotaAssessment;
  const lead = live?.windows?.find(w => w.windowName === estimate?.quotaWindowName &&
    w.windowMinutes === estimate?.quotaWindowMinutes) || live?.lead;
  const reading = estimate?.currentCycleReading;
  // A disputed reading has no percentage. It still puts a time on the conflict,
  // including while the other request is in flight or has only an older result.
  const measured = state.measuredCapacity;
  const w = measured?.window;
  const disputed = reading?.state === "conflict" || estimate?.reason === "conflict";
  const missingReset = reading?.state === "unanchored" || estimate?.reason === "missing_reset_boundary";
  const pending = [];
  if (disputed || missingReset) pending.push({
    ...reading, windowName: estimate.quotaWindowName, windowMinutes: estimate.quotaWindowMinutes,
    observedAt: reading?.observedAt ?? estimate.generatedAt,
  });
  if (w?.hasConflict) pending.push(w);
  if (lead?.hasConflict) pending.push(lead);
  const blocked = candidate => candidate && pending.some(issue => {
    if (issue.windowName && candidate.windowName && issue.windowName !== candidate.windowName) return false;
    if (issue.windowMinutes && candidate.windowMinutes && issue.windowMinutes !== candidate.windowMinutes) return false;
    if (candidate.accountKeySource === "codex_account_id" && issue.accountKeySource === "codex_account_id" &&
        issue.accountKey && candidate.accountKey && issue.accountKey !== candidate.accountKey) return false;
    return !(Date.parse(candidate.observedAt) > Date.parse(issue.observedAt));
  });
  const used = estimate?.currentCycleUsedPercent;
  const valid = estimate?.capacity?.version === 1 && Number.isFinite(used) && used >= 0 && used <= 100;
  const previous = valid ? capacityReadingWarning(estimate, state, Date.now()) : "";
  const stamp = value => Number.isFinite(Date.parse(value))
    ? new Date(value).toLocaleString("zh-CN", {month:"2-digit",day:"2-digit",hour:"2-digit",minute:"2-digit"})
    : "时点未知";
  // This is a description of the account's completed cycles, not the
  // capacity of today's model or a ratio of today's usage to quota.
  // It stays the same when only the reading of the present cycle changes.
  const completedCycles = (completed, remark, missing, why, prior = false) => {
    const hasHistory = completed?.cycles > 0 && Number.isFinite(completed.medianTokens);
    present("capacity", "近期满额用量", hasHistory ? formatCapacityTokens(completed.medianTokens) : missing,
      hasHistory ? "最近 " + completed.cycles + " 次用满一轮" + (remark ? " · " + remark : "，取中间值") : why, prior);
  };
  const failure = state.usageCapacityError ? "更新失败" : "";
  // An answer about this account that names no completed cycle is not the same as no answer yet.
  const currentUsage = (win, periodUsed, count, completed, answered) => {
    const shown = keepShownCycle(win, periodUsed, count, completed);
    const period = shown.windowMinutes ? quotaDurationLabel(shown.windowMinutes) + "额度" : "官方额度";
    const samples = shown.count > 0 ? " · " + formatInteger(shown.count) + " 个读数" : "";
    present("quota-delta", "本周期已用", shown.usedPercent.toFixed(1) + "%", period + samples);
    if (answered) completedCycles(shown.completed, "", "暂无", "暂无同户触顶记录");
    else completedCycles(shown.completed, failure, failure ? "读取失败" : "待读",
      failure ? "读取失败" : shown.switched ? "正在读取新账户" : "正在读取");
    note.textContent = "";
  };
  const available = quotaRemainingPercent(lead);
  const newerBill = valid && !previous && reading?.accountKey === w?.accountKey &&
    estimate.quotaWindowName === w?.windowName && estimate.quotaWindowMinutes === w?.windowMinutes &&
    Date.parse(reading?.observedAt) > Date.parse(w?.observedAt);
  // The model panel already has an independently verified current reading.
  // Do not make the summary wait on a later catalog/48h request for it.
  if (w?.accountKey && w.accountKeySource === "codex_account_id" && !newerBill && !blocked(w) &&
      w.freshness?.state === "fresh" && !w.hasConflict && Number.isFinite(w.usedPercent) &&
      Date.parse(w.resetsAt) > Date.now() && Date.parse(w.observedAt) <= Date.now() &&
      Date.now() - Date.parse(w.observedAt) < 15 * 60000 &&
      (!lead || ((!lead.accountKey || lead.accountKey === w.accountKey) &&
        lead.windowName === w.windowName && lead.windowMinutes === w.windowMinutes &&
        lead.planType === w.plan && Date.parse(lead.resetsAt) === Date.parse(w.resetsAt) &&
        (available === w.remainingPercent || Date.parse(lead.observedAt) < Date.parse(w.observedAt))))) {
    currentUsage(w, w.usedPercent,
      !previous && valid && reading?.accountKey === w.accountKey && reading.resetsAt === w.resetsAt
        ? estimate.quotaSampleCount : null, measured.completed, true);
    return;
  }
  const preview = state.capacityPreview;
  const peer = Date.parse(preview?.verifiedPeerAt);
  const verifiedPeer = ["codex_app_server_v2", "codex_jsonl"].includes(lead?.source) && !lead.accountKey &&
    peer > Date.now() - 15*60000 && peer <= Date.now() && peer <= Date.parse(lead.observedAt);
  if (lead && !blocked(lead) && ((lead.accountKeySource === "codex_account_id" && lead.accountKey) || verifiedPeer) &&
      Number.isFinite(available) &&
      !lead.isStale && !lead.hasConflict && !lead.isLastGood && Date.parse(lead.resetsAt) > Date.now() &&
      Date.parse(lead.observedAt) <= Date.now() && Date.now()-Date.parse(lead.observedAt) < 15*60000 &&
      (!valid || !reading || previous === "切换账户前" || Date.parse(lead.observedAt) >= Date.parse(reading.observedAt))) {
    const match = (verifiedPeer || preview?.window?.accountKey === lead.accountKey) && preview?.window?.windowName === lead.windowName &&
      preview.window.windowMinutes === lead.windowMinutes && preview.window.plan === lead.planType &&
      previewResetMatches(lead,preview);
    // The percentage moves on before the next answer about the completed cycles of the same account and window.
    const { accountKey, accountKeySource } = verifiedPeer ? preview.window ?? {} : lead;
    const bill = estimate?.capacity?.version === 1 && accountKey && reading?.accountKey === accountKey &&
      estimate.quotaWindowName === lead.windowName && estimate.quotaWindowMinutes === lead.windowMinutes;
    const same = bill && valid && !previous && Date.parse(reading.resetsAt) === Date.parse(lead.resetsAt);
    const quoted = match ? preview.capacity : null;
    currentUsage({ ...lead, accountKey, accountKeySource }, 100 - available, same ? estimate.quotaSampleCount : null,
      quoted?.completedUsage ?? (bill ? estimate.capacity.completedUsage : null), Boolean(quoted || (bill && !failure)));
    return;
  }
  const last = lastCycleReading(lead, available, measured,
    valid && !disputed && !missingReset && previous !== "切换账户前" ? estimate : null);
  // Known from the bill alone, as on a page that was just opened, it has to outlast a service that was started again.
  if (last && cycleAccount(last) && !(Date.parse(state.shownCycle?.observedAt) >= Date.parse(last.observedAt)))
    state.shownCycle = { ...last, estimated: false, revision: state.quotaScopeRevision };
  // The local window may be observed before its account is confirmed.
  // Show only that observation. No model capacity or history crosses over.
  if (lead && !blocked(lead) && !lead.accountKey && ["codex_jsonl","codex_app_server_v2"].includes(lead.source)
      && !lead.isStale && !lead.isLastGood && !lead.hasConflict
      && Number.isFinite(available) && available >= 0 && available <= 100
      && Date.parse(lead.observedAt) <= Date.now() && Date.now()-Date.parse(lead.observedAt) < 15*60000
      && Date.parse(lead.resetsAt) > Date.now()
      && (!valid || !reading || Date.parse(lead.observedAt) >= Date.parse(reading.observedAt))) {
    present("quota-delta", "本机窗口已用", (100 - available).toFixed(1) + "%",
      (lead.windowMinutes ? quotaDurationLabel(lead.windowMinutes) + " · " : "") + "账户未核对");
    completedCycles(last && sameCycleSlot(last, lead) && !quotaScopeRemark(last) ? last.completed : null, "账户未核对", "待核", "按账户统计");
    note.textContent = "";
    return;
  }
  const contested = pending.length > 0 && (!valid || blocked({ ...reading, windowName: estimate.quotaWindowName,
    windowMinutes: estimate.quotaWindowMinutes }));
  if (valid && !previous && !contested) {
    currentUsage({ ...reading, windowName: estimate.quotaWindowName, windowMinutes: estimate.quotaWindowMinutes }, used,
      estimate.quotaSampleCount, estimate.capacity.completedUsage, true);
    return;
  }
  // Without a current reading the last one of this account and window stays, by name and time. Once its
  // cycle is over it only tells how that one ended.
  if (last) {
    const account = cycleAccount(lead) ? "" : quotaScopeRemark(last);
    const lost = state.instanceExpired ? "连接中断" : state.overviewError ? "更新失败" : failure;
    const why = account || (blocked(last) ? disputed || w?.hasConflict || lead?.hasConflict ? "来源不一致" : "待核对"
      : previous === "切换账户前" ? "账户已切换" : last.estimated ? previous : lost || "等新读数");
    const lastUsed = last.usedPercent.toFixed(1) + "%";
    if (Date.parse(last.resetsAt) <= Date.now()) present("quota-delta", "本周期已用", "已重置", "等新读数 · 重置前已用 " + lastUsed, true);
    else present("quota-delta", "上次已用", lastUsed, why + " · 观测 " + stamp(last.observedAt), true);
    completedCycles(last.completed, account || lost || (previous === "账户未核对" ? previous : ""),
      previous === "切换账户前" ? "待读" : "待核", why, true);
    note.textContent = "";
    return;
  }
  if (contested) {
    const why = missingReset && !disputed ? "新读数缺重置时间" : "官方读数冲突";
    present("quota-delta", "本周期已用", "待核", why);
    present("capacity", "近期满额用量", "待核", why);
    note.textContent = "";
    return;
  }
  const why = failure ? "读取失败" : !estimate ? "正在读取" : previous === "切换账户前" ? "账户已切换" : "等待官方读数";
  const phase = failure ? "读取失败" : "待读";
  const span = estimate?.capacity?.version === 1 && estimate?.estimateWindowStart && estimate?.estimateWindowEnd
    && Number.isFinite(estimate?.quotaPercentDelta) ? "仅观测到区间增量 " + estimate.quotaPercentDelta.toFixed(1) + " 个百分点" : "";
  present("quota-delta", "本周期已用", phase, span || why);
  present("capacity", "近期满额用量", phase, why);
  const prior = estimate?.capacity?.version === 1 && !valid && estimate.previousCycle;
  note.textContent = prior ? "上窗已用 " + prior.usedPercent.toFixed(1) + "% · 观测 " + stamp(prior.observedAt)
    : "";
}

function cycleAccount(win) {
  return win?.accountKeySource === "codex_account_id" && win.accountKey ? win.accountKey : null;
}

// Another plan or window has cycles of its own.
function sameCycleSlot(a, b) {
  const plans = [a.plan ?? a.planType, b.plan ?? b.planType];
  return a.windowName === b.windowName && (!a.windowMinutes || !b.windowMinutes || a.windowMinutes === b.windowMinutes)
    && (plans.some(plan => !plan || plan === "unknown") || plans[0] === plans[1]);
}

// The percentage, its number of readings and the completed cycles come with different answers. Each stays until a
// newer one of the same account and window is there, and a late answer changes nothing that is newer.
function keepShownCycle(win, usedPercent, count, completed) {
  const held = state.shownCycle, accountKey = cycleAccount(win);
  const next = { accountKey, accountKeySource: win.accountKeySource, windowName: win.windowName, windowMinutes: win.windowMinutes,
    plan: win.plan ?? win.planType, usedPercent, count, completed, observedAt: win.observedAt, resetsAt: win.resetsAt,
    revision: state.quotaScopeRevision };
  if (!accountKey) return next;
  const same = held?.accountKey === accountKey;
  next.switched = Boolean(held && (!same || held.switched));
  if (same && sameCycleSlot(held, next)) {
    next.completed ??= held.completed;
    if (Math.abs(Date.parse(held.resetsAt) - Date.parse(next.resetsAt)) <= 120000) next.count ??= held.count;
    if (Date.parse(held.observedAt) > Date.parse(next.observedAt) && Date.parse(held.resetsAt) > Date.now())
      Object.assign(next, { usedPercent: held.usedPercent, observedAt: held.observedAt, resetsAt: held.resetsAt });
  }
  state.shownCycle = next;
  return next;
}

// The newest percentage of this account and window that was in order when it was read, whoever reported it.
function lastCycleReading(lead, available, measured, estimate) {
  const w = measured?.window, billed = estimate && { ...estimate.currentCycleReading, windowName: estimate.quotaWindowName, windowMinutes: estimate.quotaWindowMinutes };
  // After a change of scope the first answer that names an account decides, also when it is only the bill.
  const named = cycleAccount(lead) ? lead : cycleAccount(w) ? w : quotaScopeRemark(state.shownCycle) && cycleAccount(billed) ? billed : null;
  const known = [
    state.shownCycle,
    cycleAccount(lead) && !lead.hasConflict && Number.isFinite(available) && { ...lead, usedPercent: 100 - available },
    cycleAccount(w) && !w.hasConflict && Number.isFinite(w.usedPercent) && { ...w, completed: measured.completed },
    billed && { ...billed, usedPercent: estimate.currentCycleUsedPercent, completed: estimate.capacity.completedUsage, estimated: true },
  ].filter(one => one && (!named || (sameCycleSlot(one, named) && (!cycleAccount(one) || one.accountKey === named.accountKey))))
    .sort((a, b) => (Date.parse(b.observedAt) || 0) - (Date.parse(a.observedAt) || 0));
  if (!known.length) return null;
  const account = cycleAccount(known[0]);
  return { ...known[0], completed: known.find(one => one.completed && cycleAccount(one)
    && (!account || one.accountKey === account))?.completed };
}

// The service reads other accounts than before, maybe of another supplier. Until a reading names the account,
// the last numbers carry that remark.
function quotaScopeRemark(held) {
  if (!held || !("revision" in held) || held.revision === state.quotaScopeRevision) return "";
  return Date.now() - state.quotaScopeChangedAt < 5000 ? "正在确认账户" : "账户范围未确认";
}

function capacityReadingWarning(snapshot, dashboard, now) {
  const reading = snapshot.currentCycleReading;
  if (!reading || !Number.isFinite(Date.parse(reading.observedAt))) return "读数时点未报告";
  if (reading.state === "unanchored") return "新读数缺重置时间";
  const live = dashboard.cacheProvenance.overview ? null : dashboard.overview?.codex?.quotaAssessment;
  const peer = live?.windows?.find(w => w.windowName === snapshot.quotaWindowName
    && w.windowMinutes === snapshot.quotaWindowMinutes);
  const account = peer?.accountKeySource === "codex_account_id" ? peer : live?.lead;
  if (reading.accountKeySource === "codex_account_id" && account?.accountKeySource === "codex_account_id"
      && reading.accountKey !== account.accountKey) return "切换账户前";
  if (Date.parse(reading.resetsAt) <= now) return "已过重置点";
  const peerIsCurrent = peer && Date.parse(peer.observedAt) >= Date.parse(reading.observedAt);
  if (reading.state === "conflict" || peerIsCurrent && peer.hasConflict) return "读数待核";
  if (reading.state === "stale" || Date.parse(reading.freshUntil) <= now || peerIsCurrent && peer.isStale) return "读数过期";
  if (dashboard.usageCapacityError) return "更新失败";
  if (dashboard.cacheProvenance.usageCapacity) return "本地缓存";
  if (peerIsCurrent
      && (peer.usedPercent !== snapshot.currentCycleUsedPercent
        || Date.parse(peer.resetsAt) !== Date.parse(reading.resetsAt))) return "已有不同读数";
  if (reading.state !== "fresh") return "时效待核";
  if (reading.accountKeySource !== "codex_account_id" || account?.accountKeySource !== "codex_account_id"
      || !reading.accountKey || !account.accountKey) return "账户未核对";
  return "";
}

function speedSampleHasTiming(sample) {
  return Number.isFinite(sample?.outputTokens) && sample.outputTokens >= 0
    && Number.isFinite(sample?.activeSeconds) && sample.activeSeconds > 0
    && Number.isFinite(sample?.tokensPerSecond) && sample.tokensPerSecond >= 0;
}

function speedHistoryGeometry(snapshot, hours, previousScale = null) {
  const parsedEnd = Date.parse(snapshot?.generatedAt || "");
  const end = Number.isFinite(parsedEnd) ? parsedEnd : Date.now();
  const start = end - hours * 3600000;
  const bucketMilliseconds = Number.isFinite(snapshot?.bucketSeconds) && snapshot.bucketSeconds > 0
    ? snapshot.bucketSeconds * 1000 : 60000;
  const raw = (Array.isArray(snapshot?.points) ? snapshot.points : [])
    .map(point => ({ ...point, time: Date.parse(point.bucketStart) }))
    .filter(point => Number.isFinite(point.time) && point.time >= start - bucketMilliseconds && point.time <= end)
    .sort((left, right) => left.time - right.time);
  const valid = raw.filter(point => speedSampleHasTiming(point) && point.samples > 0);
  const maximum = valid.reduce((peak, point) => Math.max(peak, point.tokensPerSecond), 0);
  // Round tok/s ticks on the shared scale; the peak bucket stays inside it.
  const scale = chartNiceScale(maximum, { minimumStep: 0.01, previous: previousScale });
  const segments = [];
  const points = [];
  let segment = [];
  const flush = () => { if (segment.length) segments.push(segment); segment = []; };
  for (const point of raw) {
    if (!speedSampleHasTiming(point) || !(point.samples > 0)) { flush(); continue; }
    if (segment.length && point.time - segment.at(-1).time > bucketMilliseconds * 1.5) flush();
    const plotted = {
      ...point,
      x: Math.max(0, Math.min(900, (point.time - start) / (end - start) * 900)),
      y: 180 - Math.min(scale.max, point.tokensPerSecond) / scale.max * 160,
    };
    segment.push(plotted);
    points.push(plotted);
  }
  flush();
  const outputTokens = valid.reduce((sum, point) => sum + point.outputTokens, 0);
  const activeSeconds = valid.reduce((sum, point) => sum + point.activeSeconds, 0);
  return { start, end, maximum, scale, bucketMilliseconds, points, segments, outputTokens, activeSeconds,
    samples: valid.reduce((sum, point) => sum + point.samples, 0),
    average: activeSeconds > 0 ? outputTokens / activeSeconds : null };
}

function speedNumber(value) {
  return Number.isFinite(value)
    ? new Intl.NumberFormat("zh-CN", { maximumFractionDigits: 1 }).format(value) : "未知";
}

function hideSpeedPoint({ keepSelection = false } = {}) {
  $("#speed-chart .speed-crosshair")?.setAttribute("hidden", "");
  $("#speed-chart .speed-point")?.setAttribute("hidden", "");
  if (!keepSelection) state.speedSelectedTime = null;
  setChartText($("#speed-detail"), "指向曲线、轻点或用左右方向键查看计时样本；没有计时证据的区间留空。");
}

function showSpeedPoint(point, index) {
  if (!point) return;
  state.speedPointIndex = index;
  state.speedSelectedTime = point.time;
  const crosshair = $("#speed-chart .speed-crosshair");
  const marker = $("#speed-chart .speed-point");
  crosshair?.removeAttribute("hidden");
  crosshair?.setAttribute("x1", point.x.toFixed(2));
  crosshair?.setAttribute("x2", point.x.toFixed(2));
  // An HTML marker stays round on the stretched SVG.
  if (marker) {
    marker.removeAttribute("hidden");
    marker.style.left = `${(point.x / 9).toFixed(3)}%`;
    marker.style.top = `${(point.y / 2.2).toFixed(3)}%`;
  }
  const bucket = state.speedBucketMilliseconds || 0;
  setChartText($("#speed-detail"),
    `${formatChartBucketRange(point.time, bucket)} · ${speedNumber(point.tokensPerSecond)} tok/s · `
    + `${formatTokens(point.outputTokens)} 输出 Token / ${speedNumber(point.activeSeconds)} 秒 · `
    + `${formatInteger(point.samples)} 个计时样本`);
}

function renderSpeed() {
  const card = $('[data-card-id="speed"]');
  const chart = $("#speed-chart");
  if (!card || !chart) return;
  const snapshot = state.speed;
  // While the service builds its index an answer has no last sample; the one that was shown keeps its own time.
  const latest = speedSampleHasTiming(snapshot?.latest) ? snapshot.latest : snapshot?.indexing ? state.speedLatest ?? null : null;
  state.speedLatest = latest;
  // The curve of the last range stays, under its own name, until the chosen one has been read.
  const hours = snapshot ? state.speedSnapshotHours ?? state.speedRangeHours : state.speedRangeHours;
  const rangeLabel = hours === 1 ? "近 1 小时" : hours === 168 ? "近 7 天" : "近 24 小时";
  const kept = Boolean(snapshot && state.cacheProvenance?.speed);
  const stale = Boolean(state.speedError && snapshot) || kept;
  card.classList.toggle("data-stale", stale);
  setChartText($("#speed-value"), latest ? speedNumber(latest.tokensPerSecond) : "未知");
  // Without a timed sample the headline is a status, styled apart from a value.
  $('[data-card-id="speed"] .speed-reading')?.classList.toggle("is-unknown", !latest);
  setChartText($("#speed-model"), latest?.model || "暂无计时样本");
  const observed = Date.parse(latest?.observedAt || "");
  setChartText($("#speed-observed"), Number.isFinite(observed)
    ? `最近记录 ${formatChartInstant(observed, { seconds: true })}` : "等待含计时证据的响应记录");
  setChartText($("#speed-output"), latest ? formatTokens(latest.outputTokens) : "未知");
  setChartText($("#speed-duration"), latest ? `${speedNumber(latest.activeSeconds)} 秒` : "未知");
  const badge = $("#speed-badge");
  // A background refresh of the range already on screen keeps the steady
  // label; "reading" is shown only while a new range has nothing to show.
  const steadyLabel = snapshot?.indexing ? "历史索引中" : latest ? "按日志估算" : "暂无计时样本";
  const otherRange = hours !== state.speedRangeHours;
  setChartText(badge, kept && !otherRange
    ? lastTimeLabel(state.speedLastSuccess) + (state.speedError ? " · 更新失败" : state.speedLoading ? " · 更新中" : "")
    : state.speedError ? otherRange ? "刷新失败 · 显示上一范围" : snapshot ? "上次有效记录" : "读取失败"
    : otherRange ? "正在更新 · 显示上一范围" : state.speedLoading && !snapshot ? "正在读取" : steadyLabel);
  badge.className = `source-badge ${state.speedError || otherRange || kept || !latest ? "partial" : "derived"}`;
  $("#speed-range").value = String(state.speedRangeHours);
  const previousScale = state.speedScaleHours === hours ? state.speedScale : null;
  const geometry = speedHistoryGeometry(snapshot, hours, previousScale);
  state.speedScale = geometry.points.length ? geometry.scale : null;
  state.speedScaleHours = hours;
  state.speedBucketMilliseconds = geometry.bucketMilliseconds;
  const path = chart.querySelector(".speed-line-path");
  path.setAttribute("d", geometry.segments.map(segment => segment.map((point, index) =>
    `${index ? "L" : "M"}${point.x.toFixed(2)},${point.y.toFixed(2)}`).join(" ")).join(" "));
  chart.querySelector(".speed-single-points").innerHTML = geometry.segments
    .filter(segment => segment.length === 1).map(([point]) =>
      `<circle cx="${point.x.toFixed(2)}" cy="${point.y.toFixed(2)}" r="3"><title>${escapeHtml(speedNumber(point.tokensPerSecond))} tok/s</title></circle>`).join("");
  chart.classList.toggle("empty", geometry.points.length === 0);
  setChartText(chart.querySelector(".empty-state"), state.speedError && !snapshot
    ? `速度数据读取失败：${state.speedError}` : snapshot?.indexing
      ? "正在索引历史计时；没有证据的时间段不会填成 0。" : "所选范围暂无可验证计时样本。");
  const yAxis = $("#speed-y-axis");
  if (geometry.points.length) {
    renderChartValueAxis(yAxis, geometry.scale, chartAxisLabels(geometry.scale, "plain"), { top: 20, bottom: 180, height: 220 });
  } else if (yAxis) {
    yAxis.innerHTML = "";
  }
  renderChartGridLines(chart.querySelector(".speed-grid"), geometry.scale, { left: 0, right: 900, top: 20, bottom: 180 });
  const xAxis = $("#speed-x-axis");
  if (xAxis) {
    const width = chart.getBoundingClientRect?.().width || 900;
    const markup = chartTimeAxisMarkup(chartTimeTicks(geometry.start, geometry.end,
      width / (hours > 24 ? 70 : 86)));
    if (xAxis.innerHTML !== markup && !globalThis.__tsI18n?.sameMarkup(xAxis, markup)) xAxis.innerHTML = markup;
  }
  setChartText($("#speed-meta"), state.speedError
    ? `${rangeLabel} · 刷新失败：${state.speedError}${snapshot ? " · 保留上次有效记录" : ""}`
    : `${rangeLabel} · ${formatInteger(geometry.samples)} 个计时样本 · 加权平均 ${speedNumber(geometry.average)} tok/s · 峰值桶 ${speedNumber(geometry.points.length ? geometry.maximum : null)} tok/s`);
  state.speedPlot = geometry.points;
  // Re-show the sample the user is reading after the frequent re-renders.
  const selected = state.speedSelectedTime;
  const keptIndex = Number.isFinite(selected)
    ? geometry.points.findIndex(point => point.time === selected)
    : -1;
  if (keptIndex >= 0) {
    showSpeedPoint(geometry.points[keptIndex], keptIndex);
  } else {
    state.speedPointIndex = -1;
    hideSpeedPoint();
  }
}

async function refreshSpeed({ force = false } = {}) {
  if (!token || document.hidden || !dashboardCardIsVisible("speed")) return;
  const hours = state.speedRangeHours;
  if (state.speedLoading && state.speedRequestHours === hours) {
    state.speedRefreshQueued ||= force;
    return;
  }
  const revision = ++state.speedRequestRevision;
  state.speedLoading = true;
  state.speedRequestHours = hours;
  state.speedError = null;
  renderSpeed();
  try {
    const snapshot = await api(`/api/v1/speed?hours=${hours}`);
    if (revision !== state.speedRequestRevision || hours !== state.speedRangeHours) return;
    state.speed = snapshot;
    state.speedSnapshotHours = hours;
    state.speedLastSuccess = new Date();
    state.cacheProvenance.speed = false;
    saveLastGoodDashboardSlice("speed", snapshot, `/api/v1/speed?hours=${hours}`);
  } catch (error) {
    if (revision !== state.speedRequestRevision || apiRequestWasAborted(error)) return;
    state.speedError = String(error.message || error);
  } finally {
    if (revision !== state.speedRequestRevision) return;
    state.speedLoading = false;
    state.speedRequestHours = null;
    renderSpeed();
    if (state.speedRefreshQueued && !document.hidden) {
      state.speedRefreshQueued = false;
      queueMicrotask(() => void refreshSpeed({ force: true }));
    }
  }
}

function renderLiveOverview() {
  const overview = state.overview;
  const codex = overview?.codex || {};
  const liveSessions = overview?.activeSessions || [];
  const overviewStale = Boolean(
    overview
    && (state.overviewError || state.cacheProvenance.overview),
  );
  for (const cardId of ["quota", "live"]) {
    $(`[data-card-id="${cardId}"]`)?.classList.toggle("data-stale", overviewStale);
  }
  renderQuota(codex);
  const sourceDescription = overview ? sourceCoverage(overview.coverage || codex.coverage, "codex") : "";
  $("#codex-gaps").textContent = sourceDescription;
  const disclosure = $("#codex-sources");
  if (disclosure) {
    disclosure.hidden = !sourceDescription;
    const coverage = overview?.coverage || codex.coverage;
    const partial = coverage?.sources?.filter(source => source.status !== "ok").length || 0;
    const longLines = coverage?.unreadFiles?.codexOversizedLines;
    const archived = coverage?.unreadFiles?.codexZst;
    const gaps = [longLines > 0 && `${longLines} 行过长`, archived > 0 && `${archived} 个压缩文件未读`,
      partial && `${partial} 个来源未读完`].filter(Boolean);
    $("#codex-sources-status").textContent = gaps.length ? gaps.join(" · ")
      : longLines === 0 && archived === 0 ? "查看来源" : "部分来源状态未报告";
  }
  renderUsageCapacityEstimate();
  const activeSessionCount = Number.isFinite(codex.activeSessionCount)
    ? codex.activeSessionCount
    : null;
  $("#active-session-count").textContent = formatInteger(activeSessionCount);
  const liveCard = $('[data-card-id="live"]');
  const pulse = liveCard?.querySelector(".pulse-dot");
  const idle = activeSessionCount === 0;
  const hasActiveSession = activeSessionCount != null && activeSessionCount > 0;
  liveCard?.classList.toggle("idle", idle);
  pulse?.classList.toggle("idle", !hasActiveSession);
  if (pulse) {
    pulse.setAttribute(
      "aria-label",
      activeSessionCount == null
        ? "活动主任务状态未知"
        : idle
          ? "当前没有活动主任务"
          : "存在活动主任务",
    );
  }
  $("#indexed-session-count").textContent = formatInteger(codex.indexedSessions);
  $("#child-session-count").textContent = formatInteger(codex.childSessionCount);
  $("#active-child-session-count").textContent =
    Number.isFinite(codex.activeChildSessionCount)
      ? `${integer.format(codex.activeChildSessionCount)} 活动`
      : "未知";
  $("#freshness").textContent = state.instanceExpired
    ? staleDashboardRecoveryMessage
    : state.overviewError
      ? overview
        ? `上次 ${state.lastSuccess?.toLocaleTimeString("zh-CN") || "时间未知"}`
        : "查看诊断"
      : state.lastSuccess
        ? `总览 ${state.lastSuccess.toLocaleTimeString("zh-CN")}`
        : "等待总览";

  renderDiagnostics(overview?.diagnostics || []);
  renderOverlay(codex, liveSessions);
  syncRunwaySession();
}

function render() {
  renderLiveOverview();
  renderProcesses();
  renderSessionView();
  renderUsageAnalytics();
  renderOtel();
  renderHistory(state.historySeries);
  renderSpeed();
  renderQuotaHistory();
  renderContentAnalytics();
}

function processTreeEntries(processes = []) {
  const items = (Array.isArray(processes) ? processes : [])
    .filter(item => item && Number.isInteger(item.processId));
  const byId = new Map(items.map(item => [item.processId, item]));
  const children = new Map();
  for (const item of items) {
    const parentId = Number.isInteger(item.parentProcessId)
      ? item.parentProcessId
      : null;
    if (parentId == null || parentId === item.processId || !byId.has(parentId)) {
      continue;
    }
    if (!children.has(parentId)) children.set(parentId, []);
    children.get(parentId).push(item);
  }

  const compare = (left, right) =>
    (Number(right.workingSetBytes) || 0) - (Number(left.workingSetBytes) || 0)
    || left.processId - right.processId;
  for (const siblings of children.values()) siblings.sort(compare);
  const roots = items
    .filter(item =>
      !Number.isInteger(item.parentProcessId)
      || item.parentProcessId === item.processId
      || !byId.has(item.parentProcessId))
    .sort(compare);
  const visited = new Set();
  const ordered = [];
  const visit = (item, depth) => {
    if (visited.has(item.processId)) return;
    visited.add(item.processId);
    ordered.push({ item, depth: Math.min(12, Math.max(0, depth)) });
    for (const child of children.get(item.processId) || []) {
      visit(child, depth + 1);
    }
  };
  for (const root of roots) visit(root, 0);
  for (const orphan of [...items].sort(compare)) {
    if (!visited.has(orphan.processId)) {
      visit(
        orphan,
        Number.isInteger(orphan.treeDepth)
          ? Math.min(12, Math.max(0, orphan.treeDepth))
          : 0);
    }
  }
  return ordered;
}

function processDisplayInfo(item = {}) {
  const technicalName = nonBlank(item.name) || "未知进程";
  const normalized = technicalName.toLocaleLowerCase("en-US");
  if (item.processRole === "codex-root") {
    return {
      label: "Codex 主程序",
      purpose: "承载 Codex 应用或命令行任务",
      technicalName,
    };
  }
  const known = [
    [/^codex$/, "Codex 工作进程", "执行 Codex 后台工作"],
    [/^chatgpt$/, "界面进程", "Codex 桌面界面与渲染"],
    [/msedgewebview2|webview2/, "界面渲染", "显示 Codex 界面"],
    [/codex[-_ ]?app[-_ ]?server|app[-_ ]?server/, "任务协调", "调度会话、请求与工具"],
    [/crashpad|werfault/, "故障报告", "收集异常信息"],
    [/^(node_repl|node|nodejs)$/, "任务执行器", "运行工具调用或子任务"],
    [/^(python|pythonw|py)$/, "脚本工具", "Python 任务"],
    [/^(git|git-remote-.+)$/, "仓库工具", "Git 操作"],
    [/^(rg|ripgrep)$/, "文件搜索", "检索文件内容"],
    [/^(powershell|pwsh|cmd)$/, "任务终端", "执行命令、构建或测试"],
    [/^(conhost|windowsterminal)$/, "控制台宿主", "承载任务终端"],
  ];
  const match = known.find(([pattern]) => pattern.test(normalized));
  return match
    ? { label: match[1], purpose: match[2], technicalName }
    : {
        label: "辅助进程",
        purpose: "由 Codex 进程树启动",
        technicalName,
      };
}

function processDisplayEntries(processes = []) {
  const ordered = processTreeEntries(processes);
  const byId = new Map(
    ordered.map(({ item }) => [item.processId, item]),
  );
  const trustedRootId = item => {
    const visited = new Set();
    let current = item;
    while (current && !visited.has(current.processId)) {
      visited.add(current.processId);
      if (current.processRole === "codex-root") {
        return current.classificationTrusted === false
          ? null
          : current.processId;
      }
      current = Number.isInteger(current.parentProcessId)
        ? byId.get(current.parentProcessId)
        : null;
    }
    return null;
  };
  const groups = new Map();
  for (const entry of ordered) {
    const { item } = entry;
    if (item.processRole === "codex-root" || item.classificationTrusted === false) {
      continue;
    }
    const rootId = trustedRootId(item);
    if (rootId == null) continue;
    const key = `${rootId}:${processDisplayInfo(item).label}`;
    if (!groups.has(key)) groups.set(key, []);
    groups.get(key).push(entry);
  }

  const emitted = new Set();
  const sumFinite = (members, property) => {
    const values = members
      .map(({ item }) => Number(item[property]))
      .filter(Number.isFinite);
    return values.length ? values.reduce((total, value) => total + value, 0) : null;
  };
  return ordered.flatMap(entry => {
    const { item } = entry;
    if (item.processRole === "codex-root" || item.classificationTrusted === false) {
      return [entry];
    }
    const rootId = trustedRootId(item);
    if (rootId == null) return [entry];
    const key = `${rootId}:${processDisplayInfo(item).label}`;
    const members = groups.get(key) || [];
    if (members.length < 3) return [entry];
    if (emitted.has(key)) return [];
    emitted.add(key);
    const memberItems = members.map(member => member.item);
    return [{
      depth: 1,
      item: {
        ...item,
        parentProcessId: rootId,
        processRole: "descendant",
        workingSetBytes: sumFinite(members, "workingSetBytes"),
        privateMemoryBytes: sumFinite(members, "privateMemoryBytes"),
        cpuPercent: sumFinite(members, "cpuPercent"),
        threadCount: sumFinite(members, "threadCount"),
        responding: memberItems.every(member => member.responding !== false),
        groupedProcesses: memberItems,
      },
    }];
  });
}

function renderProcesses() {
  renderLiveReadStatus();
  if (view === "overlay") renderOverlayProcesses();
  const data = state.processes;
  const card = $('[data-card-id="runtime"]');
  const badge = $("#process-source-badge");
  const kept = Boolean(data && state.cacheProvenance?.processes);
  card?.classList.toggle("data-stale", Boolean(state.processesError && data) || kept);
  if (badge) {
    const samplingIncomplete = data?.samplingComplete === false;
    badge.textContent = !data ? state.processesError ? "暂不可用" : "等待读取"
      : kept ? `${lastTimeLabel(data.observedAt)} · ${state.processesError ? "更新失败" : "更新中"}`
      : state.processesError ? `系统取样 · ${lastSuccessLabel(new Date(data.observedAt))} 的读数 · 更新失败`
      : "系统取样 · 最长 5 秒延迟" + (samplingIncomplete ? " · 部分未取到" : "");
    badge.className = `source-badge ${
      state.processesError || !data || samplingIncomplete || kept ? "partial" : "exact"
    }`;
    badge.title = state.processesError || "";
  }
  if (!data) {
    $("#process-memory").textContent = "未知";
    $("#process-private-memory").textContent = "未知";
    $("#process-cpu").textContent = "未知";
    $("#process-count").textContent = "未知";
    $("#process-list").innerHTML = state.processesError
      ? `<div class="empty-state compact">暂不可用 · ${escapeHtml(state.processesError)}</div>`
      : '<div class="empty-state compact">等待进程数据；尚未取样不代表 0。</div>';
    return;
  }
  const processes = Array.isArray(data.processes) ? data.processes : [];
  const rootCount = Number.isInteger(data.rootProcessCount)
    ? data.rootProcessCount
    : processes.filter(item => item.processRole === "codex-root").length;
  const descendantCount = Number.isInteger(data.descendantProcessCount)
    ? data.descendantProcessCount
    : Math.max(0, processes.length - rootCount);
  $("#process-memory").textContent = formatBytes(data.totalWorkingSetBytes);
  $("#process-memory").title =
    `已识别 Codex 进程树工作集总和：${rootCount} 个主进程、${descendantCount} 个子进程`
    + `${data.samplingComplete === false ? `；${formatInteger(data.skippedProcessCount)} 个进程取样失败` : ""}`;
  $("#process-private-memory").textContent = formatBytes(data.totalPrivateMemoryBytes);
  $("#process-cpu").textContent = Number.isFinite(data.totalCpuPercent)
    ? `${data.totalCpuPercent.toFixed(1)}%`
    : "未知";
  $("#process-count").textContent = `${rootCount} / ${descendantCount}`;
  $("#process-count").title =
    `${processes.length} 个进程：${rootCount} 个 Codex 主进程，${descendantCount} 个子进程`;
  const container = $("#process-list");
  if (!processes.length) {
    container.innerHTML = '<div class="empty-state compact">尚未发现 Codex 进程</div>';
    return;
  }
  const displayEntries = processDisplayEntries(processes);
  const maxMemory = Math.max(
    ...displayEntries.flatMap(({ item }) => [
      Number(item.workingSetBytes) || 0,
      Number(item.privateMemoryBytes) || 0,
    ]),
    1);
  const processLabels = new Map(
    processes.map(item => [item.processId, processDisplayInfo(item).label]),
  );
  container.innerHTML = displayEntries.map(({ item, depth }) => {
    const display = processDisplayInfo(item);
    const groupedProcesses = Array.isArray(item.groupedProcesses)
      ? item.groupedProcesses
      : [];
    const groupCount = groupedProcesses.length;
    const workingSet = item.workingSetBytes;
    const privateBytes = typeof item.privateMemoryBytes === "number"
      && Number.isFinite(item.privateMemoryBytes)
      ? Math.max(0, item.privateMemoryBytes)
      : null;
    const cpu = typeof item.cpuPercent === "number" && Number.isFinite(item.cpuPercent)
      ? `${item.cpuPercent.toFixed(1)}%`
      : "未知";
    const memoryBar = bytes => Number.isFinite(bytes)
      ? '<i style="width:' + (bytes / maxMemory * 100) + '%"></i>' : '<span class="unobserved" aria-label="未记录"></span>';
    const role = item.processRole === "descendant"
      ? { label: groupCount > 1 ? "聚合子进程" : "辅助进程", className: "descendant" }
      : { label: "主进程", className: "root" };
    const parentLabel = Number.isInteger(item.parentProcessId)
      ? processLabels.get(item.parentProcessId) || "上级进程未显示"
      : "Codex 进程组";
    const parentTechnical = Number.isInteger(item.parentProcessId)
      ? `父 PID ${item.parentProcessId}`
      : "无父 PID";
    const threads = Number.isInteger(item.threadCount)
      ? `${item.threadCount} 线程`
      : "线程未知";
    const started = item.startedAt ? ` · 启动于 ${formatRelative(item.startedAt)}` : "";
    const responseState = item.responding === false ? " · 未响应" : "";
    const technicalDetails = groupCount > 1
      ? `程序 / PID：${groupedProcesses.map(process =>
          `${nonBlank(process.name) || "未知进程"} (${process.processId})`).join("；")}`
      : `${display.technicalName} · PID ${item.processId} · ${parentTechnical} · ${parentLabel} · ${threads}${started}${responseState}`;
    return `
    <div class="rank-row process-tree-row${depth === 0 ? " tree-root" : ""}" style="--tree-depth:${depth}" data-process-id="${item.processId}">
      <div class="process-tree-name">
        <i aria-hidden="true"></i>
        <div>
          <strong>${escapeHtml(display.label)}${groupCount > 1 ? ` ×${integer.format(groupCount)}` : ""}</strong>
          <small>${escapeHtml(display.purpose)}</small>
          <details open class="process-technical-details">
            <summary>技术详情</summary>
            <span>${escapeHtml(role.label)} · ${escapeHtml(technicalDetails)}</span>
          </details>
        </div>
      </div>
      <span class="process-resource-values">
        <b>内存 ${formatBytes(workingSet)}</b>
        <small>独占 ${formatBytes(privateBytes)} · CPU ${cpu}</small>
      </span>
      <div class="process-memory-bars" title="两条使用同一刻度：当前占用内存 / 独占内存">
        <div class="rank-track working-set">${memoryBar(workingSet)}</div>
        <div class="rank-track private-bytes">${memoryBar(privateBytes)}</div>
      </div>
    </div>`;
  }).join("");
}

function renderSessionCatalogControls(sessions) {
  const page = state.sessionCatalog;
  const total = page?.total ?? sessions.length;
  const pageItemCount = Array.isArray(page?.items) ? page.items.length : sessions.length;
  const start = total > 0 ? state.sessionOffset + 1 : 0;
  const end = Math.min(state.sessionOffset + pageItemCount, total);
  const pageNumber = total > 0
    ? Math.floor(state.sessionOffset / state.sessionLimit) + 1
    : 0;
  const pageCount = total > 0 ? Math.ceil(total / state.sessionLimit) : 0;
  const scopeLabel = "Codex 当前可见且有正式名称的任务";
  const summary = $("#session-page-summary");
  // The rows are still those of the page, filter or order before.
  const earlierPage = page && state.sessionCatalogRequestKey === null;
  const pageText = (state.sessionCatalogLoading && (!page || state.sessionCatalogOptimistic)) || (earlierPage && !state.sessionCatalogError)
    ? state.sessionCatalogOptimistic
      ? "当前页已即时排序 · 正在核对全部任务…"
      : "正在按服务器目录刷新…"
    : state.sessionCatalogError
      ? `目录暂不可用：${state.sessionCatalogError}${earlierPage || state.cacheProvenance.sessionCatalog ? " · 仍为上次的目录" : ""}`
      : `${state.cacheProvenance.sessionCatalog ? lastTimeLabel(state.sessionCatalogKeptAt) + " · " : ""}`
        + `${scopeLabel} · 第 ${integer.format(pageNumber)} / ${integer.format(pageCount)} 页`
        + ` · ${integer.format(start)}–${integer.format(end)} / ${integer.format(total)}`;
  if (summary.textContent !== pageText) summary.textContent = pageText;
  summary.classList.toggle("error", Boolean(state.sessionCatalogError));
  for (const [button, atLimit] of [[$("#session-page-prev"), state.sessionOffset <= 0], [$("#session-page-next"), end >= total]]) {
    if (atLimit && !state.sessionCatalogLoading && button === document.activeElement) {
      summary.focus({ preventScroll: true });
    }
    button.disabled = atLimit && button !== document.activeElement;
    button.ariaDisabled = String(state.sessionCatalogLoading || atLimit);
  }
  $("#session-page-size").value = String(state.sessionLimit);
  const sortLabels = {
    status: "状态",
    title: "任务名称",
    project: "项目",
    model: "模型",
    tokens: "Token 用量",
    context: "上下文占用",
    lastEventAt: "最近活动",
    coverage: "数据完整性",
  };
  const sortText =
    `${state.sessionSortExplicit
      ? sortLabels[state.sessionSort.key] || state.sessionSort.key
      : "默认：最近活动"}`
    + ` · ${state.sessionSort.direction === "asc" ? "升序" : "降序"}`
    + (state.sessionCatalogOptimistic ? " · 排序中…" : "");
  const sortSummary = $("#session-sort-summary");
  if (sortSummary.textContent !== sortText) sortSummary.textContent = sortText;
  const filterInput = $("#session-filter-input");
  if (document.activeElement !== filterInput && filterInput.value !== state.sessionFilter) {
    filterInput.value = state.sessionFilter;
  }
  $("#session-filter-clear").disabled = !state.sessionFilter;
}

function renderSessions(sessions) {
  const tbody = $("#session-table");
  if (state.sessionCatalog || state.sessionCatalogError) tbody.removeAttribute("data-pending");
  updateSessionSortHeaders();
  const lineageSummary = $("#session-lineage-summary");
  if (lineageSummary.textContent !== "可见任务独立计量") lineageSummary.textContent = "可见任务独立计量";
  lineageSummary.className = "source-badge exact";

  const visibleSessions = visibleSessionRows(sessions);
  const archivedAndOther = state.sessionCatalog?.archivedAndOther || null;
  renderSessionCatalogControls(visibleSessions);
  if (!visibleSessions.length && !archivedAndOther) {
    const message = state.sessionCatalogLoading
      ? "正在从完整任务目录加载…"
      : state.sessionFilter
        ? "当前筛选没有匹配的任务。"
        : "正在索引任务，或当前没有可用数据。";
    tbody.innerHTML = `<tr><td colspan="8" class="empty-state">${escapeHtml(message)}</td></tr>`;
    return;
  }
  const now = Date.now();
  const sessionsById = new Map(
    sessions
      .filter(item => nonBlank(item?.sessionId))
      .map(item => [
        nonBlank(item.sessionId).toLocaleLowerCase("en-US"),
        item,
      ]),
  );
  const taskRows = visibleSessions.map(item => {
    const treeDepth = 0;
    const active = isSessionActive(item, now);
    const context = item.contextPercentEstimate;
    const project = projectIdentityOf(item);
    const projectLabel = project.displayName || "未归属工作区";
    const title = sessionDisplayTitle(item);
    const kindLabel = sessionKindLabel(item);
    const parentId = sessionParentId(item);
    const parentItem = parentId
      ? sessionsById.get(parentId.toLocaleLowerCase("en-US"))
      : null;
    const parentTitle = parentItem ? sessionDisplayTitle(parentItem) : null;
    const exactDelta = sessionExactDeltaTokens(item);
    const exactDeltaLabel = exactDelta == null ? "未覆盖" : formatTokens(exactDelta);
    const sourceScopeLabel = sessionSourceScopeLabel(item.sourceScope);
    const projectPathTitle = project.path
      ? ` title="${escapeHtml(project.path)}"`
      : "";
    const sessionId = nonBlank(item.sessionId) || "";
    const repositoryLine = project.repositoryId
      ? `<small class="project-scope" title="${escapeHtml(project.repositoryId)}">仓库 · ${escapeHtml(project.repositoryDisplayName || "已识别")}</small>`
      : "";
    const worktreeLine = project.worktreeId
      ? `<small class="project-scope" title="${escapeHtml(project.worktreeId)}">临时工作副本 · ${escapeHtml(project.worktreeDisplayName || project.canonicalDisplayName || "默认")}</small>`
      : "";
    const canonicalLine = project.displayAlias
      && project.canonicalDisplayName
      && project.canonicalDisplayName !== project.displayName
      ? `<small class="project-scope">原名 · ${escapeHtml(project.canonicalDisplayName)}</small>`
      : "";
    const contextClass = Number.isFinite(context)
      && context >= (state.settings?.contextCriticalPercent || 90)
      ? "critical"
      : Number.isFinite(context)
        && context >= (state.settings?.contextWarningPercent || 75) ? "warning" : "";
    return `<tr class="session-row root" data-session-depth="0">
      <td><span class="session-state ${active ? "live" : ""}" title="${active ? "活动" : "空闲"}"></span></td>
      <td class="session-title-cell">
        <div class="session-title-stack" style="--session-depth:${treeDepth};--session-indent:${Math.min(treeDepth, 5) * 18}px">
          <div class="session-title-row">
            <strong title="${escapeHtml(title)}${sessionId ? ` · 技术标识 ${escapeHtml(sessionId)}` : ""}">${escapeHtml(title)}</strong>
          </div>
          <small class="identity-badges">
            <span class="identity-badge lineage-kind">${escapeHtml(kindLabel)}</span>
            ${parentId ? `<span class="identity-badge" title="${escapeHtml(parentTitle || "来源任务未在当前页")}">有来源关系 · 独立计量</span>` : ""}
          </small>
        </div>
      </td>
      <td class="project-cell">
        <div class="project-title-row">
          <strong${projectPathTitle}>${escapeHtml(projectLabel)}</strong>
        </div>
        <small class="identity-badges">
          <span class="identity-badge">${escapeHtml(projectTrustLabel(project))}</span>
        </small>
        ${repositoryLine}${worktreeLine}${canonicalLine}
      </td>
      <td class="session-model">${escapeHtml(item.model || "未知")}</td>
      <td class="${exactDelta == null ? "not-covered" : "exact-delta"}">${escapeHtml(exactDeltaLabel)}</td>
      <td class="context-cell">${Number.isFinite(context) ? `${context.toFixed(0)}%` : "未知"}
        <div class="context-bar ${contextClass}"><i style="width:${Math.min(Math.max(context || 0, 0), 100)}%"></i></div>
      </td>
      <td>${formatRelative(item.lastEventAt)}</td>
      <td class="session-coverage-cell">
        <span class="source-badge ${item.coverage === "live_exact" || item.coverage === "full" ? "exact" : "partial"}">${escapeHtml(sessionCoverageLabel(item.coverage))}</span>
        ${sourceScopeLabel ? `<small>${escapeHtml(sourceScopeLabel)}</small>` : ""}
      </td>
    </tr>`;
  }).join("");
  const emptyFilteredRow = !visibleSessions.length
    ? `<tr><td colspan="8" class="empty-state">${escapeHtml(
      state.sessionFilter
        ? "当前筛选没有匹配的可见任务。"
        : "当前没有可见且已有正式名称的任务。",
    )}</td></tr>`
    : "";
  const aggregateRow = archivedAndOther
    ? renderArchivedAndOtherSessionRow(archivedAndOther)
    : "";
  tbody.innerHTML = `${emptyFilteredRow}${taskRows}${aggregateRow}`;
}

function renderArchivedAndOtherSessionRow(summary) {
  const exact = summary?.exactDeltaTokens;
  const archivedExact = summary?.archivedExactDeltaTokens;
  const otherExact = summary?.otherExactDeltaTokens;
  const archivedCount = summary?.archivedConversationCount;
  const otherCount = summary?.otherActivityCount;
  const detail = `${formatInteger(archivedCount)} 个已归档对话 · `
    + `${formatInteger(otherCount)} 条其他不可见活动`;
  const tokenDetail = `已归档 ${formatTokens(archivedExact)} · `
    + `其他 ${formatTokens(otherExact)}`;
  return `<tr class="session-row archived-other" data-session-summary="archived-and-other">
    <td><span class="session-state" title="汇总"></span></td>
    <td class="session-title-cell">
      <div class="session-title-stack" style="--session-indent:0px">
        <div class="session-title-row"><strong>已归档与其他</strong></div>
        <small class="identity-badges">
          <span class="identity-badge lineage-kind">合计行</span>
          <span class="identity-badge" title="${escapeHtml(detail)}">${escapeHtml(detail)}</span>
        </small>
      </div>
    </td>
    <td class="project-cell"><strong>所有项目合计</strong><small class="project-scope">只是汇总显示，不改动各任务</small></td>
    <td>多模型</td>
    <td class="exact-delta" title="${escapeHtml(tokenDetail)}">${escapeHtml(formatTokens(exact))}</td>
    <td class="context-cell">未知</td>
    <td>${summary?.lastEventAt ? formatRelative(summary.lastEventAt) : "未知"}</td>
    <td class="session-coverage-cell"><span class="source-badge exact">新增 Token 合计</span><small>分叉时继承的上下文不重复计算</small></td>
  </tr>`;
}

const todaySubagents = createTodaySubagents({
  api, escapeHtml, formatInteger,
  context: () => ({
    ledger: state.usageSummary?.recentLedger,
    cached: !!state.usageSummaryError || state.cacheProvenance.usageSummary,
    stableTitles: state.settings?.sessionTitleDisplayMode === "stable",
  }),
});

function syncTodaySubagents(force = false) {
  if (state.usageTab !== "subAgents" || document.hidden || !dashboardCardIsVisible("tools")) return;
  const panel = $("#usage-list .subagent-trace");
  if (panel) void todaySubagents.sync(panel, force);
}
window.addEventListener("tokenscope:usage-ledger", () => queueMicrotask(() => syncTodaySubagents()));
window.addEventListener("tokenscope:meter-observed", () => {
  state.measuredCapacity = liveQuota.measured;
  renderUsageCapacityEstimate();
});
window.addEventListener("tokenscope:quota-figures", () => {
  if (state.overview?.codex) renderQuota(state.overview.codex);
  renderUsageCapacityEstimate();
});
window.addEventListener("tokenscope:quota-scope-changed", () => {
  ++state.quotaScopeRevision;
  state.quotaScopeChangedAt = Date.now();
  state.capacityPreview = null;
  state.measuredCapacity = null;
  state.usageCapacity = null;
  state.usageCapacityError = null;
  state.usageCapacityLastSuccess = null;
  if (state.overview?.codex) {
    state.overview = { ...state.overview, codex: { ...state.overview.codex, quotaAssessment: null } };
    renderQuota(state.overview.codex);
  }
  renderUsageCapacityEstimate();
  setTimeout(() => {
    if (quotaScopeRemark(state.shownQuota) && state.overview?.codex) renderQuota(state.overview.codex);
    if (quotaScopeRemark(state.shownCycle)) renderUsageCapacityEstimate();
  }, 5000);
  if (!document.hidden) void refresh({ foreground: true, deferAuxiliary: true });
});

function renderUsageAnalytics() {
  let container = $("#usage-list");
  const note = $("#usage-attribution-note");
  const badge = $("#usage-analytics-badge");
  const data = state.usageAnalytics;
  const freshness = usageAnalyticsFreshnessPresentation(
    data,
    state.usageAnalyticsError,
    state.cacheProvenance.usageAnalytics,
  );
  const selectedRangeLabel = usageRangeLabel();
  // The list of the last range stays, each row under its own range, until the chosen one has been read.
  const otherRange = Boolean(data) && (data.lifetime ? 0 : data.windowHours) !== state.usageRangeHours;
  $$("[data-usage-range]").forEach(button => {
    const selected = Number(button.dataset.usageRange) === state.usageRangeHours;
    button.classList.toggle("active", selected);
    button.setAttribute("aria-pressed", String(selected));
  });
  $('[data-card-id="tools"]')?.classList.toggle("data-stale", freshness.stale);
  if (badge) {
    badge.textContent = !otherRange ? freshness.badge
      : state.usageAnalyticsError ? "刷新失败 · 显示上一范围" : "正在更新 · 显示上一范围";
    badge.className = `source-badge ${otherRange ? "partial" : freshness.badgeClass}`;
  }
  $$(".usage-tab").forEach(button => {
    const selected = button.dataset.usageTab === state.usageTab;
    button.classList.toggle("active", selected);
    button.setAttribute("aria-selected", String(selected));
    button.tabIndex = selected ? 0 : -1;
    if (selected) container.setAttribute("aria-labelledby", button.id);
  });

  const isSubAgent = state.usageTab === "subAgents";
  if (isSubAgent) {
    if (!container.querySelector(".subagent-trace")) {
      container.tabIndex = 0;
      container.innerHTML = '<section class="subagent-trace" aria-label="今日子代理用量"></section>'
        + '<section class="subagent-events" aria-label="协作事件"><h3></h3><div class="rank-list"></div></section>';
      container.scrollTop = 0;
    }
    syncTodaySubagents();
    container.querySelector(".subagent-events h3").textContent =
      `${data ? usageRangeLabel(data.windowHours) : selectedRangeLabel} · 协作事件`;
    container = container.querySelector(".subagent-events .rank-list");
  } else if (container.querySelector(".subagent-trace")) {
    container.removeAttribute("tabindex");
  }
  if (!data) {
    note.textContent = state.usageAnalyticsError
      ? `暂不可用 · ${state.usageAnalyticsError}`
      : "等待首次使用维度聚合；尚未取样不代表 0。";
    container.innerHTML = `<div class="empty-state compact">${
      state.usageAnalyticsError ? escapeHtml(state.usageAnalyticsError) : "正在聚合使用维度…"
    }</div>`;
    return;
  }

  note.removeAttribute("title");
  const dimensions = state.usageTab === "projects" || state.usageTab === "models";
  const stalePrefix = freshness.prefix;
  if (dimensions) {
    const dataRangeLabel = data.lifetime ? "全部历史" : usageRangeLabel(data.windowHours);
    const dimensionExplanation = state.usageTab === "projects"
      ? "“项目”是任务实际工作的文件夹或 Git 仓库，不是任务名称"
      : "“模型”是该任务记录到的 Codex 模型标识";
    note.textContent = `${stalePrefix}${dimensionExplanation}。${dataRangeLabel} Token 用量按任务${
      state.usageTab === "projects" ? "项目" : "模型"
    }归因；子代理和分支活动的 Token 已归入所属任务；${
      data.lifetime ? "按全部历史精确 Token 排序；" : ""
    }未覆盖区间不以 0 代替。`;
    const sourceRows = data[state.usageTab] || [];
    const technicalOnlyRows = state.usageTab === "projects"
      ? sourceRows.filter(item =>
        (Number(item.sessionCount) || 0) === 0
        && (Number(item.technicalTaskCount) || 0) > 0)
      : [];
    const rows = state.usageTab === "projects"
      ? sourceRows.filter(item => !technicalOnlyRows.includes(item))
      : sourceRows;
    const technicalSummary = technicalOnlyRows.length
      ? {
          key: "technical:collapsed",
          label: "后台活动（已折叠明细）",
          periodExactDeltaTokens: technicalOnlyRows.every(item=>Number.isFinite(item.periodExactDeltaTokens))
            ? technicalOnlyRows.reduce((sum, item) => sum + item.periodExactDeltaTokens, 0) : null,
          sessionCount: 0,
          activeSessionCount: 0,
          technicalTaskCount: technicalOnlyRows
            .reduce((sum, item) => sum + (Number(item.technicalTaskCount) || 0), 0),
          auxiliarySessionCount: technicalOnlyRows
            .reduce((sum, item) => sum + (Number(item.auxiliarySessionCount) || 0), 0),
          lastEventAt: technicalOnlyRows
            .map(item => item.lastEventAt)
            .filter(Boolean)
            .sort()
            .at(-1),
          collapsedTechnicalProjectCount: technicalOnlyRows.length,
        }
      : null;
    const displayRows = technicalSummary ? [...rows, technicalSummary] : rows;
    if (!displayRows.length) {
      container.innerHTML = '<div class="empty-state compact">该维度尚无可归因数据</div>';
      return;
    }

    const max = Math.max(
      ...displayRows.map(item => Math.abs(
        Number.isFinite(item.periodExactDeltaTokens)
          ? item.periodExactDeltaTokens
          : 0)),
      1);
    container.innerHTML = displayRows.map(item => {
      const hasExactDelta = Number.isFinite(item.periodExactDeltaTokens);
      const score = Math.abs(hasExactDelta ? item.periodExactDeltaTokens : 0);
      const isTechnicalSummary = item.key === "technical:collapsed";
      const project = state.usageTab === "projects" && !isTechnicalSummary
        ? projectIdentityOf(item)
        : null;
      const label = project
        ? project.displayName || item.label || "未归属项目"
        : item.label || item.key || "未标记";
      const labelTooltip = isTechnicalSummary
        ? `折叠 ${integer.format(item.collapsedTechnicalProjectCount)} 个只包含自动化、实验或归属待确认任务的项目条目；Token 未被删除。`
        : project?.path || label;
      const technicalTaskCount = Number(item.technicalTaskCount) || 0;
      const auxiliarySessionCount = Number(item.auxiliarySessionCount) || 0;
      const attributionCounts = isTechnicalSummary
        ? `${integer.format(technicalTaskCount)} 个后台任务 · ${integer.format(auxiliarySessionCount)} 条后台活动`
        : `${formatInteger(item.sessionCount)} 个任务`
          + `${technicalTaskCount ? ` · ${integer.format(technicalTaskCount)} 个后台任务` : ""}`
          + `${auxiliarySessionCount ? ` · ${integer.format(auxiliarySessionCount)} 条已归并后台活动` : ""}`;
      return `
        <div class="rank-row usage-rank-row${isTechnicalSummary ? " technical-summary" : ""}">
          <div class="usage-rank-title">
            <strong title="${escapeHtml(labelTooltip)}">${escapeHtml(label)}</strong>
            <small>Token 用量 · ${formatRelative(item.lastEventAt)}</small>
          </div>
          <span><b class="${hasExactDelta ? "exact-delta" : "not-covered"}">${
            hasExactDelta ? `${formatTokens(item.periodExactDeltaTokens)} Token` : "未覆盖"
          }</b><small>${dataRangeLabel} Token 用量 · ${attributionCounts}${
            item.activeSessionCount ? ` · ${integer.format(item.activeSessionCount)} 个活动任务` : ""
          }</small></span>
          <div class="rank-track"><i style="width:${score / max * 100}%"></i></div>
        </div>`;
    }).join("");
    return;
  }

  note.textContent = stalePrefix + (isSubAgent
    ? "范围只切换协作事件。事件和调用 ID 不代表响应次数或代理人数。"
    : "工具榜展示观测事件数，并单列不同 call ID、关联会话与项目数。");
  const rows = data[state.usageTab] || [];
  if (!rows.length) {
    container.innerHTML = `<div class="empty-state compact">${
      isSubAgent ? "尚无已索引子代理活动事件" : "尚无已索引工具事件"
    }</div>`;
    return;
  }

  const max = Math.max(...rows.map(item => item.eventCount || 0), 1);
  container.innerHTML = rows.map(item => {
    const label = item.namespace ? `${item.namespace} · ${item.name}` : item.name;
    return `
      <div class="rank-row usage-rank-row">
        <div class="usage-rank-title">
          <strong title="${escapeHtml(label)}">${escapeHtml(label)}</strong>
          <small>${integer.format(item.sessionCount)} 会话 · ${integer.format(item.projectCount)} 项目 · ${formatRelative(item.lastUsedAt)}</small>
        </div>
        <span><b>${integer.format(item.eventCount)} 事件</b><small>${integer.format(item.observedDistinctCallIds)} 个观测 call ID</small></span>
        <div class="rank-track"><i style="width:${item.eventCount / max * 100}%"></i></div>
      </div>`;
  }).join("");
}

function renderOtel() {
  const data = state.otel;
  const badge = $("#otel-badge");
  const button = $("#otel-copy-config");
  if (!data) {
    badge.textContent = state.otelError ? "暂不可用" : "等待数据";
    badge.className = "source-badge partial";
    $("#otel-state").textContent = state.otelError || "等待接收器状态";
    $("#otel-events").textContent = "未知";
    $("#otel-last-event").textContent = "等待接收器状态";
    $("#otel-conversations").textContent = "未知";
    $("#otel-transport").textContent = "API / SSE / WS 未报告";
    $("#otel-tokens").textContent = "未知";
    $("#otel-token-breakdown").textContent = "输入、缓存与输出未报告";
    $("#otel-batch").textContent = "未知";
    $("#otel-batch-detail").textContent = "尚未收到 OTLP JSON";
    button.disabled = true;
    renderOtelConfigWizard();
    return;
  }

  const given = data.state !== "unavailable"
    && data.summary
    && typeof data.summary === "object"
    ? data.summary
    : null;
  if (given) state.otelShown = { summary: given, batch: data.lastBatch, at: state.otelLastSuccess };
  // An answer without its summary takes no count away. The last one stays, with its time.
  const summary = given ?? state.otelShown?.summary ?? null;
  const usage = summary?.usage && typeof summary.usage === "object"
    ? summary.usage
    : null;
  const batch = data.lastBatch ?? (given ? null : state.otelShown?.batch);
  const stale = Boolean(state.otelError);
  const stateLabels = {
    running: "本机接收器运行中",
    listening: "接收器已监听，等待 Codex 配置与首批上报",
    degraded: "接收器降级，JSONL 采集不受影响",
    disabled: "官方 OTel 接收器已关闭",
    stopped: "接收器已停止",
    unavailable: "此运行环境未接入 OTel",
  };
  const lastReceivedAt = data.lastReceivedAtUtc || batch?.receivedAtUtc;
  const receiverLabel = stateLabels[data.state] || `接收器：${data.state || "未知"}`;
  $("#otel-state").textContent = stale
    ? `状态刷新失败；上次成功 ${state.otelLastSuccess?.toLocaleTimeString("zh-CN") || "未知"}`
    : data.restartRequired
      ? "设置待应用：请先重启 TokenScope"
      : lastReceivedAt
        ? `${receiverLabel} · 最近批次 ${formatRelative(lastReceivedAt)}`
        : receiverLabel;
  $("#otel-endpoint").textContent = data.endpoint || `http://127.0.0.1:${data.port || "未知"}/v1/logs`;
  $("#otel-boundary-note").textContent = summary?.since
    ? `汇总窗口从 ${new Date(summary.since).toLocaleString("zh-CN")} 至今；不并入 JSONL 总览。`
      + " OTel 明细默认保留 14 天且最多 25 万行，每 6 小时清理。"
    : "OTel 汇总窗口暂不可用；明细默认保留 14 天且最多 25 万行。";
  $("#otel-events").textContent = Number.isFinite(summary?.eventCount)
    ? integer.format(summary.eventCount)
    : "未知";
  $("#otel-last-event").textContent = summary && !given
    ? `${lastSuccessLabel(state.otelShown.at)} 的读数 · 汇总暂不可用`
    : summary?.lastObservedAt
    ? `最近 ${formatRelative(summary.lastObservedAt)}`
    : summary ? "等待 Codex 重启后上报" : "汇总暂不可用";
  $("#otel-conversations").textContent = Number.isFinite(summary?.conversationCount)
    ? integer.format(summary.conversationCount)
    : "未知";
  const apiRequests = Number.isFinite(summary?.apiRequestCount)
    ? integer.format(summary.apiRequestCount)
    : "未知";
  const sseEvents = Number.isFinite(summary?.sseEventCount)
    ? integer.format(summary.sseEventCount)
    : "未知";
  const websocketEvents =
    Number.isFinite(summary?.websocketRequestCount)
    && Number.isFinite(summary?.websocketEventCount)
      ? integer.format(summary.websocketRequestCount + summary.websocketEventCount)
      : "未知";
  $("#otel-transport").textContent =
    `API / SSE / WS ${apiRequests} / ${sseEvents} / ${websocketEvents}`;
  $("#otel-tokens").textContent = formatTokens(usage?.reportedTotalTokens);
  $("#otel-token-breakdown").textContent =
    `输入 ${formatTokens(usage?.inputTokens)} · 缓存 ${formatTokens(usage?.cachedInputTokens)}`
    + ` · 输出 ${formatTokens(usage?.outputTokens)}`;
  $("#otel-batch").textContent = batch
    ? `${Number.isFinite(batch.insertedEvents) ? integer.format(batch.insertedEvents) : "未知"} 新增`
    : "未知";
  $("#otel-batch-detail").textContent = batch
    ? `${Number.isFinite(batch.duplicateEvents) ? integer.format(batch.duplicateEvents) : "未知"} 重复 · `
      + `${Number.isFinite(batch.unknownRecords) ? integer.format(batch.unknownRecords) : "未知"} 未知 · `
      + `${Number.isFinite(batch.malformedRecords) ? integer.format(batch.malformedRecords) : "未知"} 异常`
      + (lastReceivedAt ? ` · 接收 ${formatRelative(lastReceivedAt)}` : "")
    : "尚未收到 OTLP JSON";
  const acceptsConfig = ["running", "listening"].includes(data.state);
  button.disabled =
    stale || !data.enabled || data.restartRequired || !acceptsConfig;

  const ready =
    !stale && data.enabled && data.state === "running" && !data.restartRequired;
  badge.textContent = ready
    ? "遥测就绪"
    : stale
      ? "上次有效数据"
      : data.restartRequired
      ? "需要重启"
      : data.state === "listening"
        ? "正在监听"
      : data.enabled ? "遥测异常" : "已关闭";
  badge.className = `source-badge ${ready ? "official" : "partial"}`;
  renderOtelConfigWizard();
}

// Shared value axis for the native charts (UX25): zero-based, four equal
// intervals and a round step, so the gridlines never move while the labels
// stay short. The peak always fits; nothing is clipped or rescaled away. A
// live chart may pass its previous scale: it is kept while it still holds the
// peak and the peak fills at least 40% of it, so a moving window does not
// rescale the whole curve on every refresh (UX35).
function chartNiceScale(peak, {
  intervals = 4,
  minimumStep = 0,
  integer = false,
  previous = null,
} = {}) {
  const top = Number.isFinite(peak) && peak > 0 ? peak : 0;
  const floorStep = Number.isFinite(minimumStep) && minimumStep > 0
    ? minimumStep
    : 0;
  if (
    previous
    && previous.intervals === intervals
    && previous.integer === integer
    && previous.step >= floorStep
    && previous.max >= top
    && top >= previous.max * 0.4
  ) return previous;
  const raw = Math.max(top / intervals, floorStep, Number.EPSILON);
  const power = 10 ** Math.floor(Math.log10(raw));
  let step = [1, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10]
    .map(factor => Number((factor * power).toPrecision(12)))
    .find(candidate =>
      candidate >= raw * (1 - 1e-9)
      && (!integer || Number.isInteger(candidate)))
    ?? Number((10 * power).toPrecision(12));
  if (integer) step = Math.max(1, Math.ceil(step));
  if (step < floorStep) step = floorStep;
  return {
    step,
    max: step * intervals,
    intervals,
    integer,
    ticks: Array.from({ length: intervals + 1 }, (_, index) =>
      Number((step * index).toPrecision(12))),
  };
}

function chartTickDecimals(values) {
  for (let decimals = 0; decimals <= 3; decimals += 1) {
    const factor = 10 ** decimals;
    if (values.every(value =>
      Math.abs(value * factor - Math.round(value * factor)) < 1e-6)) {
      return decimals;
    }
  }
  return 3;
}

// One unit and one precision per axis, from the same 万/亿 ladder as the
// readings. A unit is used only when it keeps every tick within one decimal.
function chartAxisLabels(scale, kind = "tokens") {
  const ticks = Array.isArray(scale?.ticks) ? scale.ticks : [];
  const format = (value, decimals) => new Intl.NumberFormat("zh-CN", {
    minimumFractionDigits: decimals,
    maximumFractionDigits: decimals,
  }).format(value);
  if (kind !== "tokens") {
    const decimals = chartTickDecimals(ticks);
    return ticks.map(value => value === 0 ? "0" : format(value, decimals));
  }
  const max = Math.max(0, ...ticks);
  const units = [[1e8, " 亿"], [1e4, " 万"], [1, ""]]
    .filter(([unit]) => unit === 1 || max >= unit);
  for (const [unit, suffix] of units) {
    const decimals = chartTickDecimals(ticks.map(value => value / unit));
    if (unit === 1 || decimals <= 1) {
      return ticks.map(value => value === 0
        ? "0"
        : format(value / unit, decimals) + suffix);
    }
  }
  return ticks.map(value => format(value, 0));
}

// Labels sit in CSS pixels beside the stretched SVG; each tick is placed at
// the same fraction of the plot height as its gridline.
function renderChartValueAxis(container, scale, labels, {
  top,
  bottom,
  height,
}) {
  if (!container) return;
  const markup = (scale?.ticks || []).map((value, index) => {
    const y = bottom - (bottom - top) * value / scale.max;
    return `<span data-tick="${index}" style="top:${(y / height * 100).toFixed(3)}%">`
      + `${escapeHtml(labels[index] ?? "")}</span>`;
  }).join("");
  if (container.innerHTML !== markup && !globalThis.__tsI18n?.sameMarkup(container, markup)) container.innerHTML = markup;
}

function setPlotReadout(readout, selected) {
  // Only a collapsed caption shares the reading's slot. Keep it in the DOM
  // and focusable (without hidden or visibility:hidden) so hovering a chart
  // never drops keyboard focus from its <summary>.
  const caption = readout.previousElementSibling;
  const hideCaption = Boolean(caption && selected && !caption.open);
  if (caption) {
    caption.hidden = false;
    const box = readout.parentElement;
    const stacked = Boolean(box?.closest?.("#quota-trend"));
    if (hideCaption) {
      if (caption.style) {
        // #realtime otherwise sets display:none, #quota-trend visibility:hidden.
        caption.style.display = "block";
        caption.style.visibility = "visible";
        caption.style.opacity = "0";
        caption.style.pointerEvents = "none";
        if (!stacked) caption.style.gridArea = "1 / 1";
      }
      if (!stacked && box?.style) {
        box.style.display = "grid";
        box.style.gridTemplateColumns = "minmax(0, 1fr)";
      }
      if (!stacked && readout.style) readout.style.gridArea = "1 / 1";
    } else {
      if (caption.style) {
        caption.style.display = "";
        caption.style.visibility = "";
        caption.style.opacity = "";
        caption.style.pointerEvents = "";
        caption.style.gridArea = "";
      }
      if (box?.style) {
        box.style.display = "";
        box.style.gridTemplateColumns = "";
      }
      if (readout.style) readout.style.gridArea = "";
    }
  }
  readout.hidden = !selected;
}

function renderChartGridLines(group, scale, {
  left,
  right,
  top,
  bottom,
}) {
  if (!group) return;
  const markup = (scale?.ticks || []).map(value => {
    const y = (bottom - (bottom - top) * value / scale.max).toFixed(2);
    return `<line${value === 0 ? ' class="baseline"' : ""} x1="${left}" y1="${y}" x2="${right}" y2="${y}"></line>`;
  }).join("");
  if (group.innerHTML !== markup && !globalThis.__tsI18n?.sameMarkup(group, markup)) group.innerHTML = markup;
}

// Evenly spaced clock ticks aligned to local time; day steps start at local
// midnight. Every label is the local time of its own tick.
function chartTimeTicks(start, end, slots) {
  if (!Number.isFinite(start) || !Number.isFinite(end) || !(end > start)) {
    return [];
  }
  const span = end - start;
  const count = Math.max(2, Math.min(8, Math.floor(slots) || 2));
  const dayMilliseconds = 24 * 60 * 60 * 1000;
  const step = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200]
    .map(seconds => seconds * 1000)
    .find(candidate => candidate >= span / count)
    ?? Math.ceil(span / count / dayMilliseconds) * dayMilliseconds;
  const daily = step >= dayMilliseconds;
  const pattern = daily
    ? { month: "numeric", day: "numeric" }
    : span > dayMilliseconds
      ? { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hourCycle: "h23" }
      : step < 60000
        ? { hour: "2-digit", minute: "2-digit", second: "2-digit", hourCycle: "h23" }
        : { hour: "2-digit", minute: "2-digit", hourCycle: "h23" };
  const formatter = new Intl.DateTimeFormat("zh-CN", pattern);
  let tick;
  if (daily) {
    const first = new Date(start);
    first.setHours(0, 0, 0, 0);
    if (first.getTime() < start) first.setDate(first.getDate() + 1);
    tick = first.getTime();
  } else {
    const offset = new Date(start).getTimezoneOffset() * 60000;
    tick = Math.ceil((start - offset) / step) * step + offset;
  }
  const ticks = [];
  while (tick <= end && ticks.length < 24) {
    ticks.push({
      time: tick,
      fraction: (tick - start) / span,
      label: formatter.format(new Date(tick)),
    });
    if (daily) {
      const next = new Date(tick);
      next.setDate(next.getDate() + Math.round(step / dayMilliseconds));
      tick = next.getTime();
    } else {
      tick += step;
    }
  }
  // Too narrow for two round ticks: label the two real ends instead.
  if (ticks.length < 2) {
    return [start, end].map((time, index) => ({
      time,
      fraction: index,
      label: formatter.format(new Date(time)),
    }));
  }
  return ticks;
}

function chartTimeAxisMarkup(ticks) {
  return ticks.map(tick => {
    const shift = tick.fraction < .06 ? 0 : tick.fraction > .94 ? 100 : 50;
    return `<span style="left:${(tick.fraction * 100).toFixed(3)}%;transform:translateX(-${shift}%)">`
      + `${escapeHtml(tick.label)}</span>`;
  }).join("");
}

// One absolute local instant for chart readouts: the time a point was
// observed, never a distance from the moment the chart is being read.
function formatChartInstant(value, { seconds = false } = {}) {
  const time = value instanceof Date ? value.getTime() : Number(value);
  if (!Number.isFinite(time)) return "时间未知";
  return new Intl.DateTimeFormat("zh-CN", {
    year: "numeric",
    month: "2-digit",
    day: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
    ...(seconds ? { second: "2-digit" } : {}),
    hourCycle: "h23",
  }).format(new Date(time));
}

function formatChartBucketRange(start, durationMilliseconds, { seconds = false } = {}) {
  if (!Number.isFinite(start)) return "时间未知";
  const end = start + Math.max(0, Number(durationMilliseconds) || 0);
  const clock = new Intl.DateTimeFormat("zh-CN", {
    hour: "2-digit",
    minute: "2-digit",
    ...(seconds ? { second: "2-digit" } : {}),
    hourCycle: "h23",
  });
  const sameDay = new Date(start).toDateString() === new Date(end).toDateString();
  return `${formatChartInstant(start, { seconds })}–${sameDay
    ? clock.format(new Date(end))
    : formatChartInstant(end, { seconds })}`;
}

function setChartText(node, text) {
  if (node && node.textContent !== text) node.textContent = text;
}

function formatHistoryTime(value, includeDate = true) {
  return new Intl.DateTimeFormat("zh-CN", includeDate
    ? { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hour12: false }
    : { hour: "2-digit", minute: "2-digit", hour12: false })
    .format(new Date(value));
}

// Keep labels in CSS pixels outside the stretched SVG. The geometry is shared
// with hover and keyboard hit testing. Dates advance by local calendar day.
function renderHistoryAxis(start, end, hours, max, quota = false) {
  const prefix = quota ? "#quota-history-" : "#history-";
  const axis = $(prefix + "axis");
  const values = $(prefix + "values");
  if (!(end > start)) {
    axis.replaceChildren();
    values.replaceChildren();
    return;
  }
  const top = quota ? 14 : historyGeometry.top, bottom = quota ? 220 : historyGeometry.bottom;
  // Quota ticks keep their absolute labels even when showing a narrow band.
  const scale = quota
    ? max
    : max && typeof max === "object" ? max : chartNiceScale(max, { integer: true, minimumStep: 1 });
  const valueLabels = quota
    ? scale.ticks.map(value => (value + scale.offset) + "%")
    : chartAxisLabels(scale, "tokens");
  renderChartValueAxis(values, scale, valueLabels, { top, bottom, height: 260 });
  const slots = Math.min(8, Math.max(2, Math.floor(axis.clientWidth / 90)));
  const tick = new Date(start);
  const days = hours >= 48;
  const step = days ? Math.ceil(hours / (24 * slots))
    : [1,2,5,10,15,30,60,120,180,240,360,720,1440].find(n => n >= hours*60/slots);
  if (days) tick.setHours(0,0,0,0);
  else tick.setMinutes(Math.floor(tick.getMinutes()/step)*step,0,0);
  if (!days && step >= 60) tick.setHours(Math.floor(tick.getHours()/(step/60))*(step/60));
  let labels = "";
  let labelCount = 0;
  while (tick <= end) {
    const fraction = (tick - start) / (end - start);
    if (fraction >= 0 && fraction <= 1) {
      const label = days ? `${tick.getMonth()+1}/${tick.getDate()}` : formatHistoryTime(tick, false);
      labels += `<span style="left:${fraction * 100}%;transform:translateX(-${fraction < .06 ? 0 : fraction > .94 ? 100 : 50}%)">${label}</span>`;
      labelCount += 1;
    }
    if (days) tick.setDate(tick.getDate()+step);
    else tick.setTime(tick.getTime()+step*60000);
  }
  // A narrow plot can fit fewer round ticks than it needs to be read; then
  // the two real ends of the plotted window are labelled instead.
  if (labelCount < 2) {
    labels = chartTimeAxisMarkup([
      { fraction: 0, label: formatHistoryTime(start, true) },
      { fraction: 1, label: formatHistoryTime(end, true) },
    ]);
  }
  if (axis.innerHTML !== labels && !globalThis.__tsI18n?.sameMarkup(axis, labels)) axis.innerHTML = labels;
}

function tokenFlowTimeCoverageState(point) {
  const raw = point?.coverageState || point?.timeCoverageState;
  const explicit = typeof raw === "string" && raw.trim()
    ? raw.trim().toLowerCase()
    : null;
  if (["exact", "estimated", "no_event", "pending", "partial", "source_gap", "unavailable"]
    .includes(explicit)) return explicit;
  if (point?.hasSamples === true) return "exact";
  if (point?.hasEstimatedSamples === true) return "estimated";
  return "unavailable";
}

function tokenFlowBreaksContinuity(point) {
  return ["source_gap", "unavailable"].includes(
    tokenFlowTimeCoverageState(point),
  );
}

function tokenFlowHasRecordedValue(point) {
  return Boolean(point.hasSamples && Number.isFinite(point.totalTokens) && point.totalTokens > 0);
}

function tokenFlowHasPartialValue(point) {
  return tokenFlowHasRecordedValue(point)
    && (tokenFlowBreaksContinuity(point) || ["partial", "pending"].includes(tokenFlowTimeCoverageState(point)));
}

// The bucket that was still running when the series was read. The server calls it "pending" only while it is empty and
// "exact" from its first Token on, so it is told by its time. What it has so far is no fall in use.
function tokenFlowRunningPoint(points, bucketMilliseconds, readAt) {
  return points.find(point => point.time <= readAt && readAt < point.time + bucketMilliseconds
    && !tokenFlowBreaksContinuity(point)) ?? null;
}

function softenedTokenFlowPath(points, precision = 1, tension = 0.18) {
  if (!points.length) return "";
  if (points.length === 1) {
    const point = points[0];
    return `M${point.x.toFixed(precision)},${point.y.toFixed(precision)} l.01,0`;
  }
  let path = `M${points[0].x.toFixed(precision)},${points[0].y.toFixed(precision)}`;
  for (let index = 1; index < points.length; index++) {
    const previous = points[index - 1];
    const current = points[index];
    const offset = Math.max(0, (current.x - previous.x) * tension);
    path += ` C${(previous.x + offset).toFixed(precision)},${previous.y.toFixed(precision)}`
      + ` ${(current.x - offset).toFixed(precision)},${current.y.toFixed(precision)}`
      + ` ${current.x.toFixed(precision)},${current.y.toFixed(precision)}`;
  }
  return path;
}

function tokenFlowPlotWindow(points, fallbackStart, fallbackEnd) {
  const times = (Array.isArray(points) ? points : [])
    .map(point => Number.isFinite(point?.time)
      ? point.time
      : Date.parse(point?.bucketStart))
    .filter(Number.isFinite)
    .sort((left, right) => left - right);
  if (times.length > 1 && times.at(-1) > times[0]) {
    return { start: times[0], end: times.at(-1) };
  }
  const start = Number.isFinite(fallbackStart) ? fallbackStart : times[0] ?? 0;
  const end = Number.isFinite(fallbackEnd) && fallbackEnd > start
    ? fallbackEnd
    : start + 1;
  return { start, end };
}

function tokenFlowTrailingUnknown(
  points,
  bucketMilliseconds,
  preferredCutoff = null,
) {
  const timeline = new Map();
  (Array.isArray(points) ? points : []).forEach(point => {
    const time = Number.isFinite(point?.time)
      ? point.time
      : Date.parse(point?.bucketStart);
    if (!Number.isFinite(time)) return;
    const breaksContinuity = tokenFlowBreaksContinuity(point) && !tokenFlowHasRecordedValue(point);
    const existing = timeline.get(time) || {
      time,
      breaksContinuity: true,
      states: new Set(),
    };
    existing.breaksContinuity &&= breaksContinuity;
    if (breaksContinuity) {
      existing.states.add(tokenFlowTimeCoverageState(point));
    }
    timeline.set(time, existing);
  });
  const buckets = [...timeline.values()]
    .sort((left, right) => left.time - right.time);
  let firstUnknownIndex = buckets.length;
  while (
    firstUnknownIndex > 0
    && buckets[firstUnknownIndex - 1].breaksContinuity
  ) {
    firstUnknownIndex -= 1;
  }
  if (firstUnknownIndex <= 0 || firstUnknownIndex === buckets.length) {
    return null;
  }
  const firstUnknown = buckets[firstUnknownIndex];
  const lastKnown = buckets[firstUnknownIndex - 1];
  const boundedBucketMilliseconds = Number.isFinite(bucketMilliseconds)
    && bucketMilliseconds > 0
    ? bucketMilliseconds
    : Math.max(1, firstUnknown.time - lastKnown.time);
  const preferred = preferredCutoff == null
    ? Number.NaN
    : Number(preferredCutoff);
  const cutoff = Number.isFinite(preferred)
    && preferred >= lastKnown.time
    && preferred <= firstUnknown.time + boundedBucketMilliseconds
    ? preferred
    : firstUnknown.time;
  const states = new Set(
    buckets.slice(firstUnknownIndex)
      .flatMap(bucket => [...bucket.states]),
  );
  return {
    cutoff,
    firstUnknownAt: firstUnknown.time,
    lastUnknownAt: buckets.at(-1).time,
    bucketMilliseconds: boundedBucketMilliseconds,
    unknownBucketCount: buckets.length - firstUnknownIndex,
    reason: states.has("source_gap") ? "source_gap" : "unavailable",
  };
}

function tokenFlowUnknownTailPlotWindow(plotWindow, tail, windowEnd) {
  if (!tail) return plotWindow;
  const materializedTailEnd = tail.lastUnknownAt + tail.bucketMilliseconds;
  const preferredEnd = Number.isFinite(windowEnd) && windowEnd > tail.cutoff
    ? windowEnd
    : materializedTailEnd;
  return {
    start: plotWindow.start,
    end: Math.max(plotWindow.end, preferredEnd),
  };
}

function clearTokenFlowUnknownTail(group, label) {
  if (group) {
    group.hidden = true;
    group.querySelector("rect")?.setAttribute("width", "0");
  }
  if (label) {
    label.hidden = true;
    label.removeAttribute("data-align");
    label.style.left = "";
  }
}

function renderTokenFlowUnknownTail({
  group,
  label,
  tail,
  start,
  end,
  left,
  right,
  top,
  bottom,
  labelText,
}) {
  clearTokenFlowUnknownTail(group, label);
  if (
    !group
    || !label
    || !tail
    || !Number.isFinite(start)
    || !Number.isFinite(end)
    || end <= start
    || !Number.isFinite(tail.cutoff)
    || tail.cutoff <= start
    || tail.cutoff > end + tail.bucketMilliseconds
  ) return false;
  const duration = Math.max(1, end - start);
  const x = left
    + Math.max(0, Math.min(1, (tail.cutoff - start) / duration))
      * (right - left);
  const rect = group.querySelector("rect");
  const line = group.querySelector("line");
  rect?.setAttribute("x", x.toFixed(2));
  rect?.setAttribute("y", String(top));
  rect?.setAttribute("width", Math.max(0, right - x).toFixed(2));
  rect?.setAttribute("height", String(bottom - top));
  line?.setAttribute("x1", x.toFixed(2));
  line?.setAttribute("x2", x.toFixed(2));
  line?.setAttribute("y1", String(top));
  line?.setAttribute("y2", String(bottom));
  group.hidden = false;
  label.textContent = labelText;
  label.style.left = `${x / 9}%`;
  label.hidden = false;
  // Put the label left of the boundary near the right edge, or whenever its
  // text would not fit in the space that remains to the right of the line.
  const plotWidth = label.parentElement?.clientWidth || 0;
  const roomRight = plotWidth ? plotWidth * (right - x) / Math.max(1, right - left) - 6 : Infinity;
  if (x > left + (right - left) * .72 || (label.offsetWidth || 0) > roomRight) label.dataset.align = "end";
  return true;
}

function historyGapPresentation(points, maximumShortGapBuckets = 3) {
  let missingRun = 0;
  let missingStartIndex = -1;
  let maximumMissingRun = 0;
  let previousObservedIndex = -1;
  let observedCount = 0;
  const shortGapPairs = [];
  const gapSpans = [];
  const finishMissingRun = toIndex => {
    if (!missingRun) return;
    const missingEndIndex = missingStartIndex + missingRun - 1;
    const states = points.slice(missingStartIndex, missingEndIndex + 1)
      .map(tokenFlowTimeCoverageState);
    const span = {
      fromIndex: previousObservedIndex >= 0 ? previousObservedIndex : null,
      startIndex: missingStartIndex,
      endIndex: missingEndIndex,
      toIndex: Number.isInteger(toIndex) ? toIndex : null,
      missingCount: missingRun,
      kind: missingRun <= maximumShortGapBuckets ? "short" : "long",
      reason: states.includes("source_gap") ? "source_gap" : "unavailable",
    };
    gapSpans.push(span);
    if (
      span.fromIndex !== null
      && span.toIndex !== null
      && span.kind === "short"
    ) {
      shortGapPairs.push([span.fromIndex, span.toIndex]);
    }
  };
  points.forEach((point, index) => {
    if (tokenFlowBreaksContinuity(point)) {
      if (!missingRun) missingStartIndex = index;
      missingRun += 1;
      return;
    }
    if (point.hasSamples) observedCount += 1;
    maximumMissingRun = Math.max(maximumMissingRun, missingRun);
    finishMissingRun(index);
    missingRun = 0;
    missingStartIndex = -1;
    previousObservedIndex = index;
  });
  maximumMissingRun = Math.max(maximumMissingRun, missingRun);
  finishMissingRun(null);
  return {
    observedCount,
    maximumMissingRun,
    coveragePercent: points.length
      ? (points.length - points.filter(tokenFlowBreaksContinuity).length)
        / points.length * 100
      : 0,
    noEventCount: points.filter(point =>
      tokenFlowTimeCoverageState(point) === "no_event").length,
    pendingCount: points.filter(point =>
      tokenFlowTimeCoverageState(point) === "pending").length,
    shortGapPairs,
    gapSpans,
  };
}

function tokenFlowGapBridgePath() {
  return "";
}

function tokenFlowGapMarkers(points, gapSpans) {
  // An unobserved period is not a reported source failure. Keep its blank
  // path and hover details without painting a fault marker for every pause.
  const sourceSpans = gapSpans.flatMap(span => {
    const result = [];
    let start = null;
    for (let index = span.startIndex; index <= span.endIndex + 1; index += 1) {
      if (index <= span.endIndex && tokenFlowTimeCoverageState(points[index]) === "source_gap") {
        start ??= index;
      } else if (start !== null) {
        const missingCount = index - start;
        result.push({ startIndex: start, endIndex: index - 1, missingCount,
          kind: missingCount <= 3 ? "short" : "long", reason: "source_gap" });
        start = null;
      }
    }
    return result;
  });
  return sourceSpans.flatMap(span => {
    const firstGapPoint = points[span.startIndex];
    const lastGapPoint = points[span.endIndex];
    if (!Number.isFinite(firstGapPoint?.x) || !Number.isFinite(lastGapPoint?.x)) {
      return [];
    }
    const fromPoint = points[span.startIndex - 1];
    const toPoint = points[span.endIndex + 1];
    const rawLeft = Number.isFinite(fromPoint?.x)
      ? (fromPoint.x + firstGapPoint.x) / 2
      : firstGapPoint.x;
    const rawRight = Number.isFinite(toPoint?.x)
      ? (lastGapPoint.x + toPoint.x) / 2
      : lastGapPoint.x;
    const center = (rawLeft + rawRight) / 2;
    const width = Math.max(3, rawRight - rawLeft);
    const left = width === 3 ? center - width / 2 : rawLeft;
    const reason = span.reason === "source_gap" ? "来源缺口" : "未观测区间";
    return [`<g class="gap-marker ${span.kind}"><title>${reason}（${span.missingCount} 个时间桶）：未补零、未跨越拟合</title>`
      + `<rect x="${left.toFixed(1)}" y="10" width="${width.toFixed(1)}" height="210"></rect>`
      + `<line x1="${(left + width / 2).toFixed(1)}" y1="10"`
      + ` x2="${(left + width / 2).toFixed(1)}" y2="220"></line></g>`];
  });
}

function clearTokenFlowGapPresentation(gapLine, gapMarkers) {
  gapLine?.setAttribute("d", "");
  if (gapMarkers) gapMarkers.innerHTML = "";
}

// The selected bucket is remembered by its start time, so a refresh that
// redraws the series shows the same bucket again instead of dropping the
// reading the user is looking at (UX26 / UX35).
function clearHistoryHover({ keepSelection = false } = {}) {
  const chart = $("#history-chart");
  const tooltip = $("#history-tooltip");
  chart.querySelector(".hover-crosshair").classList.remove("visible", "gap");
  chart.querySelector(".point-marker").hidden = true;
  setPlotReadout(tooltip, false);
  if (!keepSelection && state.historySelection) state.historySelection = null;
}

function nearestHistoryPoint(points, targetTime) {
  let low = 0;
  let high = points.length - 1;
  while (low < high) {
    const middle = Math.floor((low + high) / 2);
    if (points[middle].time < targetTime) low = middle + 1;
    else high = middle;
  }
  if (low === 0) return points[0];
  const previous = points[low - 1];
  const current = points[low];
  return Math.abs(previous.time - targetTime) <= Math.abs(current.time - targetTime)
    ? previous
    : current;
}

function showHistoryHover(event) {
  const plot = state.historyPlot;
  if (!plot?.points.length) return;
  const chart = $("#history-chart");
  const svg = chart.querySelector("svg");
  const svgBounds = svg.getBoundingClientRect();
  const relativeX = Math.min(
    historyGeometry.right,
    Math.max(
      historyGeometry.left,
      (event.clientX - svgBounds.left) / Math.max(svgBounds.width, 1) * historyGeometry.width,
    ),
  );
  const targetTime = plot.start
    + (relativeX - historyGeometry.left)
      / (historyGeometry.right - historyGeometry.left)
      * (plot.end - plot.start);
  const point = event.point || nearestHistoryPoint(plot.points, targetTime);
  state.historySelection = {
    time: point.time,
    pinned: event.pinned ?? (event.pointerType ? event.pointerType !== "mouse" : true),
  };
  const crosshair = chart.querySelector(".hover-crosshair");
  const marker = chart.querySelector(".point-marker");
  crosshair.setAttribute("x1", point.x.toFixed(1));
  crosshair.setAttribute("x2", point.x.toFixed(1));
  crosshair.classList.add("visible");
  crosshair.classList.toggle("gap", tokenFlowBreaksContinuity(point));

  if (!tokenFlowBreaksContinuity(point) || tokenFlowHasRecordedValue(point)) {
    marker.style.left = `${point.x / historyGeometry.width * 100}%`;
    marker.style.top = `${point.y / historyGeometry.height * 100}%`;
    marker.hidden = false;
  } else {
    marker.hidden = true;
  }

  const tooltip = $("#history-tooltip");
  const bucketEnd = point.time + plot.bucketMinutes * 60 * 1000;
  const coverageState = tokenFlowTimeCoverageState(point);
  const running = plot.running === point.time;
  const span = plot.bucketMinutes === 1 ? "这一分钟" : `这 ${plot.bucketLabel}`;
  // A curve kept from before is read after its last bucket has ended.
  const soFar = Date.now() < bucketEnd ? `${span}还没过完，目前` : `读取时${span}还没过完，当时`;
  tooltip.innerHTML = point.hasSamples
    ? `<strong>${escapeHtml(formatHistoryTime(point.time))}–${escapeHtml(formatHistoryTime(bucketEnd, false))}</strong>
       <b>${running ? soFar + " " : ""}${formatInteger(point.totalTokens)} Token</b>
       <span>输入 ${formatInteger(point.inputTokens)} · 缓存读 ${formatInteger(point.cachedInputTokens)} · 缓存写 ${formatInteger(point.cacheWriteInputTokens)} · 输出 ${formatInteger(point.outputTokens)} · 推理&nbsp;${formatInteger(point.reasoningOutputTokens)}</span>
       ${state.accountingMode === "inclusive" && point.hasEstimatedSamples
    ? `<small>含保守估算 ${formatInteger(point.estimatedTotalTokens)} Token；精确 ${formatInteger(point.exactTotalTokens)} Token</small>`
    : "<small>全部来自精确账本</small>"}
       ${tokenFlowHasPartialValue(point) ? "<small>该桶部分覆盖，只显示已记录量</small>" : ""}`
    : coverageState === "no_event"
      ? `<strong>${escapeHtml(formatHistoryTime(point.time))}–${escapeHtml(formatHistoryTime(bucketEnd, false))}</strong>
         <b>0 Token</b><span>本地精确事件流在此桶未记录 Token 事件。</span>`
      : coverageState === "pending"
        ? `<strong>${escapeHtml(formatHistoryTime(point.time))}–${escapeHtml(formatHistoryTime(bucketEnd, false))}</strong>
           <b>${soFar}还没有记录</b>`
        : coverageState === "source_gap"
          ? `<strong>${escapeHtml(formatHistoryTime(point.time))}–${escapeHtml(formatHistoryTime(bucketEnd, false))}</strong>
             <b class="gap">来源链在此重建</b><span>检测到基线或重置证据，不能把该桶推算为 0。</span>`
          : `<strong>${escapeHtml(formatHistoryTime(point.time))}–${escapeHtml(formatHistoryTime(bucketEnd, false))}</strong>
             <b class="gap">${point.coverageReason === "continuity_not_observed" ? "区间缺少连续观测" : "超出精确覆盖"}</b><span>本地来源没有足够证据；该桶不参与统计。</span>`;
  setPlotReadout(tooltip, true);
}

// A-51: one short local reading of a coverage range for the compact card.
// The year appears only when it is not the current one and the date only
// once when both ends share a day; a missing end is named, never blank.
function tokenFlowCoverageSpan(start, end, missing = "暂无精确样本") {
  const known = value => Number.isFinite(value);
  if (!known(start) && !known(end)) return missing;
  const currentYear = new Date().getFullYear();
  const two = value => String(value).padStart(2, "0");
  const day = date => (date.getFullYear() === currentYear ? "" : `${date.getFullYear()}/`)
    + `${two(date.getMonth() + 1)}/${two(date.getDate())}`;
  const clock = date => `${two(date.getHours())}:${two(date.getMinutes())}`;
  const instant = value => known(value)
    ? `${day(new Date(value))} ${clock(new Date(value))}`
    : missing;
  if (known(start) && known(end)
    && new Date(start).toDateString() === new Date(end).toDateString()) {
    return `${instant(start)}–${clock(new Date(end))}`;
  }
  return `${instant(start)}–${instant(end)}`;
}

function renderHistory(series) {
  const chosen = selectedHistoryRange();
  // The curve of the last range stays, under its own name, until the chosen one has been read.
  const otherRange = Boolean(series && state.historySeriesRequestKey
    && (chosen.invalid || state.historySeriesRequestKey !== historySeriesPath(chosen)));
  const range = otherRange ? historyRangeOf(state.historySeriesRequestKey) : chosen;
  const chart = $("#history-chart");
  const area = chart.querySelector(".area-path");
  const line = chart.querySelector(".line-path");
  const gapLine = chart.querySelector(".gap-path");
  const gapMarkers = chart.querySelector(".gap-markers");
  const marker = chart.querySelector(".point-marker");
  const grid = chart.querySelector(".chart-grid");
  const meta = $("#history-meta");
  const digest = $("#history-summary");
  const coverage = $("#history-coverage");
  const badge = $("#history-badge");
  const emptyState = chart.querySelector(".empty-state");
  const svg = chart.querySelector("svg");
  const unknownTail = $("#history-unknown-tail");
  const unknownTailLabel = $("#history-unknown-tail-label");
  const tailStatus = $("#history-tail-status");
  const stale = Boolean(
    series
    && (state.historySeriesError || state.cacheProvenance.historySeries),
  );
  $('[data-card-id="history"]')?.classList.toggle("data-stale", stale);
  const notice = otherRange
    ? state.historySeriesError
      ? `新范围读取失败：${state.historySeriesError} · 当前曲线仍为上一范围。`
      : "正在读取新范围 · 当前曲线仍为上一范围。"
    : stale
      ? `数据可能已过期 · 上次成功 ${lastSuccessLabel(state.historySeriesLastSuccess)}`
        + (state.historySeriesError
          ? ` · 刷新失败：${state.historySeriesError}`
          : " · 正在刷新")
      : "";
  const seriesHasEstimate = (series?.points || [])
    .some(point => point?.hasEstimatedSamples === true
      || (Number(point?.estimatedInputTokens) || 0) > 0
      || (Number(point?.estimatedCachedInputTokens) || 0) > 0
      || (Number(point?.estimatedCacheWriteInputTokens) || 0) > 0
      || (Number(point?.estimatedOutputTokens) || 0) > 0
      || (Number(point?.estimatedReasoningOutputTokens) || 0) > 0
      || (Number(point?.estimatedTotalTokens) || 0) > 0);
  const showingEstimate =
    state.accountingMode === "inclusive" && seriesHasEstimate;
  if (badge) {
    const backfillFacts = state.backfill
      ? historyBackfillStatusFacts(state.backfill)
      : null;
    const backfillIsPartial = Boolean(
      state.backfillError
      || (backfillFacts
        && (!backfillFacts.observedComplete || backfillFacts.hasHistoricalGaps)),
    );
    const accountingLabel = showingEstimate
      ? "已入账：精确 + 估算"
      : "精确入账";
    let backfillLabel = "";
    if (state.backfillError) {
      backfillLabel = state.backfill
        ? " · 历史回填状态陈旧"
        : " · 历史回填状态不可用";
    } else if (backfillFacts && !backfillFacts.observedComplete) {
      backfillLabel = Number.isFinite(backfillFacts.progress)
        ? ` · 历史日志已扫描 ${formatProgressPercent(backfillFacts.progress)}`
        : " · 历史日志尚未扫完";
    } else if (backfillFacts?.hasHistoricalGaps) {
      backfillLabel = " · 上次扫描范围已处理，但有历史质量缺口";
    } else if (backfillFacts?.observedComplete) {
      backfillLabel = " · 上次扫描范围已处理";
    }
    setChartText(badge, otherRange
      ? state.historySeriesError ? "刷新失败 · 显示上一范围" : "正在更新 · 显示上一范围"
      : series
      ? `${accountingLabel}${backfillLabel}${state.historySeriesError ? " · 更新失败" : stale ? " · 上次读取" : ""}`
      : state.historySeriesError ? "暂不可用" : "等待读取");
    badge.className = `source-badge ${
      stale || otherRange || !series || backfillIsPartial
        ? "partial"
        : showingEstimate
          ? "derived"
          : "exact"
    }`;
    badge.title = backfillFacts
      ? `${backfillFacts.executionLabel}；${backfillFacts.qualityLabel}；${backfillFacts.updatedLabel}`
      : state.backfillError || "";
  }
  $("#history-title").textContent =
    `${range.label}${state.accountingMode === "exact" ? "精确" : "完整"} Token 流`;
  $$("[data-history-range]").forEach(button => {
    const selected = button.dataset.historyRange === chosen.key;
    button.classList.toggle("active", selected);
    button.setAttribute("aria-pressed", String(selected));
  });
  $("#history-custom-range").hidden = chosen.key !== "custom";
  svg.setAttribute("aria-label", `${range.label}已观测 Token 增量图`);
  if (
    series
    && state.historyPlot?.series === series
    && state.historyPlot?.rangeKey === historyRangeRequestKey(range)
    && state.historyPlot?.accountingMode === state.accountingMode
  ) {
    if (digest) setChartText(digest, otherRange ? "显示上一范围"
      : stale ? `上次成功 ${lastSuccessLabel(state.historySeriesLastSuccess)} · 查看记录` : state.historyPlot.digest);
    setChartText(meta, notice || state.historyPlot.counts);
    return;
  }
  // Horizontal lines sit on the value ticks (every scale has four equal
  // intervals); the zero line is the baseline. Unlabelled vertical quarter
  // lines did not match the clock ticks, so the time axis carries the X.
  renderChartGridLines(grid, { max: 4, ticks: [0, 1, 2, 3, 4] }, historyGeometry);
  clearHistoryHover({ keepSelection: true });
  clearTokenFlowGapPresentation(gapLine, gapMarkers);
  marker.hidden = true;
  state.historyPlot = null;

  if (!series) {
    if (digest) digest.textContent = state.historySeriesError ? "读取失败 · 查看详情" : "记录与覆盖范围";
    clearTokenFlowUnknownTail(unknownTail, unknownTailLabel);
    if (tailStatus) {
      tailStatus.textContent = "当前视图末尾没有可标记的精确观测边界。";
    }
    chart.classList.add("empty");
    area.setAttribute("d", "");
    line.setAttribute("d", "");
    $("#history-axis").innerHTML = "";
    $("#history-values").innerHTML = "";
    chart.querySelector(".history-singletons").innerHTML = "";
    const runningLayer = chart.querySelector(".history-running");
    if (runningLayer) runningLayer.innerHTML = "";
    meta.textContent = state.historySeriesError
      ? `${range.bucketMinutes} 分钟/点 · 暂不可用`
      : `${range.bucketMinutes} 分钟/点 · 正在加载`;
    emptyState.textContent = state.historySeriesError
      ? `Token 序列读取失败：${state.historySeriesError}`
      : "正在读取用量";
    coverage.textContent =
      `数据库覆盖范围：等待读取 · 当前视图：${range.label}`;
    coverage.title = "";
    return;
  }

  const bucketMinutes = Number.isFinite(series.bucketMinutes)
    ? series.bucketMinutes
    : range.bucketMinutes;
  const points = (Array.isArray(series.points) ? series.points : [])
    .map(item => {
      const time = Date.parse(item.bucketStart);
      const tokenValue = value => Number.isFinite(value) ? value : null;
      const exact = {
        inputTokens: tokenValue(item.inputTokens),
        cachedInputTokens: tokenValue(item.cachedInputTokens),
        cacheWriteInputTokens: tokenValue(item.cacheWriteInputTokens),
        outputTokens: tokenValue(item.outputTokens),
        reasoningOutputTokens: tokenValue(item.reasoningOutputTokens),
        totalTokens: tokenValue(item.totalTokens),
      };
      const estimated = {
        inputTokens: tokenValue(item.estimatedInputTokens),
        cachedInputTokens: tokenValue(item.estimatedCachedInputTokens),
        cacheWriteInputTokens: tokenValue(item.estimatedCacheWriteInputTokens),
        outputTokens: tokenValue(item.estimatedOutputTokens),
        reasoningOutputTokens: tokenValue(item.estimatedReasoningOutputTokens),
        totalTokens: tokenValue(item.estimatedTotalTokens),
      };
      const inclusiveValue = (wireValue, exactValue, estimatedValue) =>
        Number.isFinite(wireValue)
          ? wireValue
          : Number.isFinite(exactValue) || Number.isFinite(estimatedValue)
            ? (exactValue ?? 0) + (estimatedValue ?? 0) : null;
      const inclusive = {
        inputTokens: inclusiveValue(
          item.inclusiveInputTokens,
          exact.inputTokens,
          estimated.inputTokens,
        ),
        cachedInputTokens: inclusiveValue(
          item.inclusiveCachedInputTokens,
          exact.cachedInputTokens,
          estimated.cachedInputTokens,
        ),
        cacheWriteInputTokens: inclusiveValue(
          item.inclusiveCacheWriteInputTokens,
          exact.cacheWriteInputTokens,
          estimated.cacheWriteInputTokens,
        ),
        outputTokens: inclusiveValue(
          item.inclusiveOutputTokens,
          exact.outputTokens,
          estimated.outputTokens,
        ),
        reasoningOutputTokens: inclusiveValue(
          item.inclusiveReasoningOutputTokens,
          exact.reasoningOutputTokens,
          estimated.reasoningOutputTokens,
        ),
        totalTokens: inclusiveValue(
          item.inclusiveTotalTokens,
          exact.totalTokens,
          estimated.totalTokens,
        ),
      };
      const displayed =
        state.accountingMode === "inclusive" ? inclusive : exact;
      const missingTotal = !Number.isFinite(displayed.totalTokens) && tokenFlowTimeCoverageState(item) !== "no_event";
      const coverageState = missingTotal ? "unavailable" : state.accountingMode === "inclusive"
        && item.hasSamples !== true
        && item.hasEstimatedSamples === true
        ? "estimated"
        : tokenFlowTimeCoverageState(item);
      return {
        ...item,
        time,
        hasSamples: !missingTotal && (item.hasSamples === true
          || (state.accountingMode === "inclusive"
            && item.hasEstimatedSamples === true)),
        hasEstimatedSamples: item.hasEstimatedSamples === true,
        coverageState,
        exactTotalTokens: exact.totalTokens,
        estimatedTotalTokens: estimated.totalTokens,
        ...displayed,
        totalTokens: coverageState === "no_event" ? 0 : displayed.totalTokens,
      };
    })
    .filter(item => Number.isFinite(item.time))
    .sort((left, right) => left.time - right.time);
  const observed = points.filter(item => item.hasSamples);
  const drawable = points.filter(item => !tokenFlowBreaksContinuity(item) || tokenFlowHasRecordedValue(item));
  const gapPresentation = historyGapPresentation(points);
  const missed = points.filter(point => tokenFlowTimeCoverageState(point) === "unavailable").length;
  const gaps = points.filter(point => tokenFlowTimeCoverageState(point) === "source_gap").length;
  const bucketLabel = bucketMinutes >= 60 && bucketMinutes % 60 === 0
    ? `${integer.format(bucketMinutes / 60)} 小时/点`
    : `${integer.format(bucketMinutes)} 分钟/点`;
  const bucketMilliseconds = bucketMinutes * 60 * 1000;
  const running = tokenFlowRunningPoint(points, bucketMilliseconds, Date.parse(series.generatedAt));
  const digestText = [bucketLabel, `${integer.format(observed.length)} 个时间段有记录`, running && "最后一点还没过完",
    missed && `${integer.format(missed)} 段未观测`, gaps && `${integer.format(gaps)} 段有缺口`,
    points.some(tokenFlowHasPartialValue) && "部分覆盖"].filter(Boolean).join(" · ");
  if (digest) setChartText(digest,
    (stale ? `上次成功 ${lastSuccessLabel(state.historySeriesLastSuccess)} · ` : "") + digestText);
  const counts = `${bucketLabel} · ${integer.format(points.length)} 个时间桶`
    + ` · ${integer.format(observed.length)} 个有记录桶`
    + ` · ${integer.format(gapPresentation.noEventCount)} 个无事件桶`
    + ` · ${integer.format(missed)} 个无观测桶`
    + ` · ${integer.format(gaps)} 个来源缺口桶`
    + (running ? " · 最后一点还没过完" : "")
    + (points.some(tokenFlowHasPartialValue) ? " · 部分覆盖的桶仅显示已记录量" : "");
  setChartText(meta, notice || counts);

  const effectiveFrom = Date.parse(series.effectiveFrom || series.windowStart);
  const effectiveTo = Date.parse(series.effectiveTo || series.windowEnd);
  const databaseStart = Date.parse(series.databaseCoverageStart);
  const databaseEnd = Date.parse(series.databaseCoverageEnd);
  const exactStart = Date.parse(series.exactCoverageStart);
  const exactEnd = Date.parse(series.exactCoverageEnd);
  const estimatedStart = Date.parse(series.estimatedCoverageStart);
  const estimatedEnd = Date.parse(series.estimatedCoverageEnd);
  const formatBoundary = value => Number.isFinite(value)
    ? new Date(value).toLocaleString("zh-CN", {
      year: "numeric",
      month: "2-digit",
      day: "2-digit",
      hour: "2-digit",
      minute: "2-digit",
      hour12: false,
    })
    : "暂无精确样本";
  // Both estimate bounds missing means the ledger holds no estimated
  // samples; say so once instead of printing an empty range twice.
  const hasEstimateCoverage = Number.isFinite(estimatedStart) || Number.isFinite(estimatedEnd);
  const estimateCoverage = hasEstimateCoverage
    ? `${formatBoundary(estimatedStart)} 至 ${formatBoundary(estimatedEnd)}`
    : "库内无估算样本";
  const fullCoverage = state.accountingMode === "inclusive"
    ? `数据库可用覆盖（精确 + 估算）：${formatBoundary(databaseStart)} 至 ${formatBoundary(databaseEnd)}`
      + ` · 精确：${formatBoundary(exactStart)} 至 ${formatBoundary(exactEnd)}`
      + ` · 估算：${estimateCoverage}`
      + ` · 当前视图：${formatBoundary(effectiveFrom)} 至 ${formatBoundary(effectiveTo)}`
    : `数据库精确数据覆盖：${formatBoundary(exactStart)} 至 ${formatBoundary(exactEnd)}`
      + ` · 当前视图：${formatBoundary(effectiveFrom)} 至 ${formatBoundary(effectiveTo)}`;
  // A-51: the compact card prints the same four ranges in short local form
  // beside the bucket counts; the full sentence stays on the element.
  const databaseSpan = tokenFlowCoverageSpan(databaseStart, databaseEnd);
  const exactSpan = tokenFlowCoverageSpan(exactStart, exactEnd);
  const exactMatchesDatabase = exactSpan === databaseSpan
    && Number.isFinite(exactStart) && Number.isFinite(exactEnd);
  const viewSpan = tokenFlowCoverageSpan(effectiveFrom, effectiveTo);
  setChartText(coverage, state.accountingMode === "inclusive"
    ? `库内可用 ${databaseSpan}`
      + ` · 精确 ${exactMatchesDatabase ? "同库内范围" : exactSpan}`
      + ` · 估算 ${hasEstimateCoverage ? tokenFlowCoverageSpan(estimatedStart, estimatedEnd) : "库内无估算样本"}`
      + ` · 当前视图 ${viewSpan}`
    : `库内精确 ${exactSpan} · 当前视图 ${viewSpan}`);
  if (coverage.title !== fullCoverage) coverage.title = fullCoverage;

  const fallbackEnd = Date.now();
  const fallbackHours = Number.isFinite(range.hours) ? range.hours : 24;
  const fallbackStart = fallbackEnd - fallbackHours * 60 * 60 * 1000;
  let start = Date.parse(series.windowStart);
  let end = Date.parse(series.windowEnd);
  if (!Number.isFinite(start)) start = points[0]?.time ?? fallbackStart;
  if (!Number.isFinite(end)) end = points.at(-1)?.time ?? fallbackEnd;
  if (start === end) end = start + bucketMinutes * 60 * 1000;
  const basePlotWindow = tokenFlowPlotWindow(points, start, end);
  const trailingUnknown = tokenFlowTrailingUnknown(
    points,
    bucketMilliseconds,
    exactEnd,
  );
  const plotWindow = tokenFlowUnknownTailPlotWindow(
    basePlotWindow,
    trailingUnknown,
    end,
  );
  start = plotWindow.start;
  end = plotWindow.end;
  const viewHours = Math.max(1, (end - start) / (60 * 60 * 1000));
  const peak = Math.max(0, ...drawable.map(item => Number(item.totalTokens) || 0));
  const scale = chartNiceScale(peak, { integer: true, minimumStep: 1 });
  const max = scale.max;
  renderHistoryAxis(start, end, viewHours, scale);
  setChartText($("#history-y-unit"), `Token/${bucketLabel.replace("/点", "")}`);
  const plotDuration = Math.max(1, end - start);
  const plotted = points.map(item => ({
    ...item,
    x: historyGeometry.left
      + Math.max(0, Math.min(1, (item.time - start) / plotDuration))
        * (historyGeometry.right - historyGeometry.left),
    y: historyGeometry.bottom
      - Math.max(0, item.totalTokens) / max
        * (historyGeometry.bottom - historyGeometry.top),
  }));
  const trailingUnknownBoundaryLabel =
    state.accountingMode === "inclusive" && showingEstimate
      ? "可用数据截至"
      : "精确观测截至";
  const trailingUnknownLabel = trailingUnknown
    ? `${trailingUnknownBoundaryLabel} ${formatHistoryTime(trailingUnknown.cutoff, viewHours > 12)}`
    : "";
  const showsTrailingUnknown = renderTokenFlowUnknownTail({
    group: unknownTail,
    label: unknownTailLabel,
    tail: trailingUnknown,
    start,
    end,
    left: historyGeometry.left,
    right: historyGeometry.right,
    top: historyGeometry.top,
    bottom: historyGeometry.bottom,
    labelText: trailingUnknownLabel,
  });
  const trailingUnknownDescription = showsTrailingUnknown
    ? `${trailingUnknownLabel}；其后为${trailingUnknown.reason === "source_gap" ? "来源链缺口" : "未观测区间"}，不延长曲线、不拟合且不补零。`
    : "当前视图末尾没有未观测区间。";
  if (tailStatus) {
    setChartText(tailStatus, trailingUnknownDescription);
  }
  svg.setAttribute(
    "aria-label",
    `${range.label}已观测 Token 增量图${showsTrailingUnknown ? `；${trailingUnknownDescription}` : ""}`,
  );
  state.historyPlot = {
    series,
    counts,
    digest: digestText,
    rangeKey: historyRangeRequestKey(range),
    points: plotted,
    start,
    end,
    viewHours,
    scale,
    bucketMinutes,
    bucketLabel: bucketLabel.replace("/点", ""),
    running: running?.time,
    accountingMode: state.accountingMode,
  };

  const segments = [];
  let segment = [];
  plotted.forEach(point => {
    const previous = segment.at(-1);
    const gap = previous && point.time - previous.time > bucketMilliseconds * 1.5;
    const missing = tokenFlowBreaksContinuity(point);
    if (missing || gap) {
      if (segment.length) segments.push(segment);
      segment = [];
    }
    if (!missing) segment.push(point);
    else if (tokenFlowHasRecordedValue(point)) segments.push([point]);
  });
  if (segment.length) segments.push(segment);
  // The solid curve ends with the last whole bucket. A dashed one leads on to the hollow point.
  const last = running && segments.findLast(items => items.at(-1).time === running.time);
  const unfinished = last?.pop();
  if (last && !last.length) segments.splice(segments.indexOf(last), 1);
  const runningLayer = chart.querySelector(".history-running");
  if (runningLayer) runningLayer.innerHTML = !unfinished ? ""
    : (last.length ? `<path d="${softenedTokenFlowPath([last.at(-1), unfinished])}"></path>` : "")
      + `<circle cx="${unfinished.x.toFixed(1)}" cy="${unfinished.y.toFixed(1)}" r=".1"></circle>`.repeat(2);
  const linePath = segments
    .map(items => softenedTokenFlowPath(items))
    .join(" ");
  const areaPath = segments
    .filter(items => items.length > 1)
    .map(items => {
      const curve = softenedTokenFlowPath(items).replace(/^M/, "L");
      return `M${items[0].x.toFixed(1)},${historyGeometry.bottom} ${curve}`
        + ` L${items.at(-1).x.toFixed(1)},${historyGeometry.bottom} Z`;
    })
    .join(" ");
  chart.querySelector(".history-singletons").innerHTML = segments.filter(items=>items.length === 1)
    .map(([point])=> '<circle cx="'+point.x+'" cy="'+point.y+'" r="4" fill="var(--accent)"></circle>').join("");
  line.setAttribute("d", linePath);
  gapLine.setAttribute("d", tokenFlowGapBridgePath());
  if (gapMarkers) {
    gapMarkers.innerHTML = tokenFlowGapMarkers(
      plotted,
      gapPresentation.gapSpans,
    ).join("");
  }
  area.setAttribute("d", areaPath);
  chart.classList.toggle("empty", drawable.length === 0);
  emptyState.textContent = points.length
    ? "所选范围没有可绘制记录；未观测区间保留为空白。"
    : "所选范围尚无时间桶。";
  // A refresh redraws the series; the reading that was selected by touch,
  // keyboard or a pointer still over the chart is shown again for the same
  // bucket start. A bucket that has left the window is not replaced.
  const selection = state.historySelection;
  if (selection && Number.isFinite(selection.time)) {
    const kept = plotted.find(point => point.time === selection.time);
    if (kept) showHistoryHover({ point: kept, pinned: selection.pinned });
    else state.historySelection = null;
  }
}

function renderDimension(containerSelector, items) {
  const container = $(containerSelector);
  if (!items?.length) {
    container.innerHTML = '<div class="empty-state compact">暂无聚合</div>';
    return;
  }

  const max = Math.max(...items.map(item => item.messageCount).filter(Number.isFinite), 1);
  const isProjectDimension = containerSelector === "#content-projects";
  container.innerHTML = items.map(item => {
    const project = isProjectDimension ? projectIdentityOf(item) : null;
    const label = project
      ? project.displayName || item.label || "未归属项目"
      : item.label || item.key || "未标记";
    const tooltip = project?.path || item.detail || "";
    return `
      <div class="rank-row">
        <strong${tooltip ? ` title="${escapeHtml(tooltip)}"` : ""}>${escapeHtml(label)}</strong>
        <span>${integer.format(item.messageCount)} 条</span>
        <div class="rank-track"><i style="width:${item.messageCount / max * 100}%"></i></div>
      </div>`;
  }).join("");
}

function renderContentAnalytics() {
  const snapshot = state.contentAnalytics;
  const sessionSnapshot = state.contentSessions;
  const badge = $("#content-analytics-badge");
  const disabled = $("#content-analytics-disabled");
  const body = $("#content-analytics-body");
  const captureState = typeof state.settings?.captureMessageContent === "boolean"
    ? state.settings.captureMessageContent
    : typeof snapshot?.captureEnabled === "boolean"
      ? snapshot.captureEnabled
      : null;
  const captureEnabled = captureState === true;
  const refreshButton = $("#content-analytics-refresh");
  if (refreshButton && (globalThis.__tsI18n?.sourceText(refreshButton) ?? refreshButton.textContent) !== "刷新中…") {
    refreshButton.disabled = !captureEnabled;
  }
  const contentGeneratedAt = usageAnalyticsSnapshotDate(snapshot);
  const contentAgeMilliseconds = contentGeneratedAt
    ? Math.max(0, Date.now() - contentGeneratedAt.getTime())
    : null;
  const contentServerCached = Number.isFinite(contentAgeMilliseconds)
    && contentAgeMilliseconds >= 30000;
  const contentAgeLabel = Number.isFinite(contentAgeMilliseconds)
    ? contentAgeMilliseconds < 60000
      ? `${Math.max(1, Math.ceil(contentAgeMilliseconds / 1000))} 秒`
      : contentAgeMilliseconds < 60 * 60000
        ? `${Math.ceil(contentAgeMilliseconds / 60000)} 分钟`
        : `${Math.ceil(contentAgeMilliseconds / (60 * 60000))} 小时`
    : null;
  const contentStale = Boolean(
    (state.contentAnalyticsError && snapshot)
    || (state.contentSessionsError && sessionSnapshot),
  );
  const contentError = state.contentAnalyticsError || state.contentSessionsError;
  $('[data-card-id="content"]')?.classList.toggle("data-stale", contentStale);
  if (state.contentStorage) {
    const retention = state.contentStorage.retention;
    $("#content-purge-status").textContent =
      (state.contentStorageError
        ? `上次有效数据 · 上次成功 ${lastSuccessLabel(state.contentStorageLastSuccess)}；${state.contentStorageError}。`
        : "")
      + ` 内容索引现有 ${formatInteger(state.contentStorage.messageCount)} 条。`
      + (retention?.message ? ` ${retention.message}` : "");
  } else if (state.contentStorageError) {
    $("#content-purge-status").textContent =
      `暂不可用 · ${state.contentStorageError}；消息数未知。`;
  }

  const setUnavailableContent = message => {
    $("#content-message-count").textContent = "未知";
    $("#content-session-count").textContent = "未知";
    $("#content-character-count").textContent = "未知";
    $("#content-window").textContent = "未知";
    for (const selector of ["#content-projects", "#content-models", "#content-roles"]) {
      $(selector).innerHTML =
        `<div class="empty-state compact">${escapeHtml(message)}</div>`;
    }
    $("#content-sessions").innerHTML =
      `<div class="empty-state compact">${escapeHtml(message)}</div>`;
  };

  badge.textContent = captureState === false
    ? "内容分析已关闭"
    : contentError
      ? snapshot ? "上次有效数据" : "暂不可用"
      : captureState == null
        ? "等待数据"
        : snapshot?.state === "available"
          ? contentServerCached ? `缓存 ${contentAgeLabel}` : "聚合已就绪"
          : "内容分析已启用";
  badge.className = `source-badge ${
    captureEnabled && snapshot && !contentError && !contentServerCached
      ? "official"
      : "partial"
  }`;
  badge.title = contentError
    ? `刷新失败：${contentError}`
    : contentGeneratedAt
      ? `快照生成于 ${formatRelative(contentGeneratedAt)}`
      : "快照生成时间未知";
  disabled.hidden = captureState !== false;
  body.hidden = captureState === false;

  if (captureState === false) {
    $("#content-analytics-notice").textContent =
      "内容保存开关已关闭；内容聚合尚未执行。";
    setUnavailableContent("内容分析已停用；没有执行聚合。");
    return;
  }

  if (captureState == null) {
    $("#content-analytics-notice").textContent =
      "等待内容保存设置；未知状态不会显示为停用或 0。";
    setUnavailableContent("等待首次内容聚合状态。");
    return;
  }

  if (!snapshot) {
    const message = state.contentAnalyticsError
      ? `暂不可用 · ${state.contentAnalyticsError}`
      : "正在读取本地聚合；尚未取样不代表 0。";
    $("#content-analytics-notice").textContent = message;
    setUnavailableContent(message);
    return;
  }

  $("#content-analytics-notice").textContent = state.contentAnalyticsError
    ? `上次有效数据 · 上次成功 ${lastSuccessLabel(state.contentAnalyticsLastSuccess)}；当前请求不可用：${state.contentAnalyticsError}`
    : `${contentServerCached
      ? `服务端缓存快照 · 生成于 ${formatRelative(contentGeneratedAt)}。`
      : ""}${snapshot.notice || "只展示本地聚合计数，不返回消息正文。"}`;
  $("#content-message-count").textContent = formatInteger(snapshot.messageCount);
  $("#content-session-count").textContent = formatInteger(snapshot.sessionCount);
  $("#content-character-count").textContent = formatTokens(snapshot.characterCount);
  $("#content-window").textContent = Number.isFinite(snapshot.windowHours)
    ? `${Math.round(snapshot.windowHours / 24)} 天`
    : "未知";
  renderDimension("#content-projects", snapshot.projects);
  renderDimension("#content-models", snapshot.models);
  renderDimension("#content-roles", snapshot.roles);

  const sessions = Array.isArray(sessionSnapshot?.sessions)
    ? sessionSnapshot.sessions
    : Array.isArray(snapshot.sessions)
      ? snapshot.sessions
      : null;
  const sessionContainer = $("#content-sessions");
  sessionContainer.innerHTML = sessions == null
    ? `<div class="empty-state compact">${
      escapeHtml(
        state.contentSessionsError
          ? `暂不可用 · ${state.contentSessionsError}；上次成功 ${lastSuccessLabel(state.contentSessionsLastSuccess)}`
          : "等待会话聚合。",
      )
    }</div>`
    : sessions.length ? sessions.slice(0, 8).map(item => {
    const project = projectIdentityOf(item);
    const label = project.displayName || "未归属项目";
    const title = sessionDisplayTitle(item);
    const officialTitle = sessionOfficialTitle(item);
    const titleSource = sessionTitleProvenance(item);
    const officialTitleSource =
      nonBlank(item.officialTitleProvenance) || "codex_session_index";
    const officialTitleIsPrimary =
      Boolean(officialTitle)
      && officialTitle === title
      && titleSource === officialTitleSource
      && sessionUsesOfficialTitle();
    const showOfficialTitleSubtitle = sessionShowsOfficialSubtitle();
    const promptPreview = sessionPromptPreview(item);
    const showContentDerivedTitleContext = sessionShowsContentContext();
    const sessionId = nonBlank(item.sessionId) || "";
    return `
      <div class="session-summary">
        <div>
          <div class="content-session-title-row">
            <strong title="${escapeHtml(title)}${sessionId ? ` · 技术标识 ${escapeHtml(sessionId)}` : ""}">${escapeHtml(title)}</strong>
            ${officialTitleIsPrimary ? '<span class="session-title-source">Codex 官方标题</span>' : ""}
          </div>
          ${showOfficialTitleSubtitle && officialTitle && officialTitle !== title ? `<small class="session-official-title" title="${escapeHtml(officialTitle)}"><span>官方副标题</span>${escapeHtml(officialTitle)}</small>` : ""}
          ${showContentDerivedTitleContext && promptPreview ? `<small class="session-prompt-preview" title="${escapeHtml(promptPreview)}"><span>提示词摘要</span>${escapeHtml(promptPreview)}</small>` : ""}
          <small><span${project.path ? ` title="${escapeHtml(project.path)}"` : ""}>${escapeHtml(label)}</span> · ${escapeHtml(item.model || "未知")}</small>
        </div>
        <span>${integer.format(item.messageCount)} 条 · ${formatTokens(item.characterCount)} 字符</span>
      </div>`;
  }).join("") : '<div class="empty-state compact">暂无会话聚合</div>';

}

function normalizeDiagnosticState(value) {
  const sourceState = String(value || "").toLowerCase();
  if (["healthy", "running", "ready"].includes(sourceState)) return "healthy";
  if (sourceState === "error" || sourceState === "failed") return "error";
  if ([
    "degraded", "stale", "unavailable", "restart_required", "action_required",
  ].includes(sourceState)) {
    return "degraded";
  }
  if ([
    "neutral", "partial", "paused", "disabled", "listening", "stopped", "configured",
    "awaiting", "awaiting_telemetry", "waiting", "waiting_for_idle",
    "no_eligible_files", "not_started", "progress_observed", "completed_with_gaps",
    "unknown",
  ].includes(sourceState)) {
    return "neutral";
  }
  return "degraded";
}

const optionalDiagnosticSources = new Set([
  "codex-official-otel",
  "codex-otel-integration",
  "codex-fork-lineage",
  "codex-session-title-index",
  "codex-session-title-coverage",
  "codex-history-backfill",
  "codex-source-continuity",
]);

function diagnosticAffectsGlobalHealth(sourceId) {
  return !optionalDiagnosticSources.has(String(sourceId || ""));
}

const cliAccessFailureCodes = new Set([
  "probe_access_denied",
  "candidate_access_denied",
  "windowsapps_candidate_skipped",
  "local_install_scan_failed",
]);

function describeResolvedCli(cli) {
  switch (cli?.discoverySource) {
    case "local_install":
      return "正在使用 %LOCALAPPDATA%\\OpenAI\\Codex\\bin\\*\\codex.exe 中可访问的 CLI。";
    case "active_process":
      return "正在使用 LocalAppData 中当前 Codex 进程对应的 CLI。";
    case "explicit_fallback":
      return "正在使用 TOKENSCOPE_CODEX_CLI_PATH 明确指定的 CLI。";
    case "path":
      return "正在使用 PATH 中已通过版本探测的 CLI；请确认该文件来源可信。";
    default:
      return "正在使用后端已验证为可访问的 Codex CLI。";
  }
}

function cliAccessPresentation(cli) {
  const failureCodes = Array.isArray(cli?.failureCodes)
    ? cli.failureCodes.map(code => String(code))
    : [];
  const accessCodes = failureCodes.filter(code => cliAccessFailureCodes.has(code));
  if (!accessCodes.length) return null;

  if (cli?.state === "ready") {
    return {
      summary: "已绕过受限入口",
      message: "受限的 Codex CLI 入口已安全跳过，未执行该候选。",
      guidance: `${describeResolvedCli(cli)} 无需提权，也不要关闭 Windows 安全策略。`,
    };
  }

  return {
    summary: "CLI访问被拒绝",
    message: "未找到可安全执行的 Codex CLI；受限或不可读取的候选已被拒绝。",
    guidance:
      "优先核对 %LOCALAPPDATA%\\OpenAI\\Codex\\bin\\*\\codex.exe 是否存在且当前用户可读取。"
      + "必要时将 TOKENSCOPE_CODEX_CLI_PATH 设置为可信的 codex.exe，"
      + "或修复/重装 Codex；不建议提权运行 TokenScope，也不要关闭 Windows 安全策略。",
  };
}

function otelIntegrationStateSummary(integrationState) {
  return {
    ready: "已就绪",
    restart_required: "需重启",
    awaiting: "等待遥测",
    awaiting_telemetry: "等待遥测",
    action_required: "需要处理",
    configured: "已配置",
  }[integrationState] || String(integrationState || "未知");
}

function otelIntegrationStateGuidance(integrationState) {
  return {
    ready: "Codex CLI、config.toml 与遥测接收均已由状态 API 确认。",
    restart_required: "配置已变更；请重启 Codex，再等待新的遥测批次。",
    awaiting: "配置已就绪，正在等待 Codex 上报首批遥测。",
    awaiting_telemetry: "配置已就绪，正在等待 Codex 上报首批遥测。",
    action_required: "CLI 或 OTel 配置需要处理；展开查看 API 返回的分类与问题代码。",
    configured: "配置已读取，但状态 API 尚未确认遥测接收。",
  }[integrationState] || "集成状态无法归类；展开查看 API 返回的原始状态与问题代码。";
}

function otelIntegrationDiagnosticRow() {
  const integration = state.otel?.integration;
  const integrationErrorCode = state.otel?.integrationErrorCode;
  if (!integration && !integrationErrorCode) return null;
  if (!integration) {
    return {
      sourceId: "codex-otel-integration",
      state: "degraded",
      message: String(integrationErrorCode),
      summary: "诊断不可用",
      technicalDetails: [
        ["诊断错误代码", integrationErrorCode],
      ],
    };
  }

  const cli = integration.cli || {};
  const accessPresentation = cliAccessPresentation(cli);
  const integrationSummary = otelIntegrationStateSummary(integration.state);
  const integrationGuidance = otelIntegrationStateGuidance(integration.state);
  const accessIsSupplemental =
    accessPresentation && integration.state !== "ready";
  const details = [
    ["CLI 状态", cli.state],
    ["CLI 路径", cli.executablePath],
    ["CLI 版本", cli.version],
    ["CLI 来源", cli.discoverySource],
    ["Codex 配置路径", integration.configPath],
    ["配置文件", integration.configExists === true
      ? "已找到" : integration.configExists === false ? "未找到" : null],
    ["配置更新时间", integration.configLastWriteAtUtc
      ? new Date(integration.configLastWriteAtUtc).toLocaleString("zh-CN") : null],
    ["[otel] 表数量", Number.isInteger(integration.otelTableCount)
      ? String(integration.otelTableCount) : null],
    ["Endpoint 分类", integration.endpointState],
    ["Protocol 分类", integration.protocolState],
    ["Prompt 日志分类", integration.logUserPromptState],
    ["重启分类", integration.restartState],
    ["配置问题代码", integration.issueCodes?.length
      ? integration.issueCodes.join(" · ") : "无"],
    ["CLI 探测代码", cli.failureCodes?.length
      ? cli.failureCodes.join(" · ") : "无"],
  ].filter(([, value]) => value !== null && value !== undefined && value !== "");
  return {
    sourceId: "codex-otel-integration",
    state: integration.state,
    message: accessIsSupplemental
      ? `integration.state=${String(integration.state || "unknown")}；${accessPresentation.message}`
      : accessPresentation?.message
        || `integration.state=${String(integration.state || "unknown")}`,
    summary: accessIsSupplemental
      ? integrationSummary
      : accessPresentation?.summary || integrationSummary,
    guidance: accessIsSupplemental
      ? `${integrationGuidance} 补充：${accessPresentation.summary}。${accessPresentation.guidance}`
      : accessPresentation?.guidance,
    technicalDetails: details,
  };
}

function diagnosticPresentation(item) {
  const sourceLabels = {
    "claude-attribution-worker": "Claude 账户归属服务",
    "codex-local-jsonl": "Codex 本地会话采集",
    "codex-schema-compatibility": "Codex 数据格式兼容性",
    "codex-fork-lineage": "Codex 分叉链路完整性",
    "codex-session-lifecycle": "Codex 会话来源生命周期",
    "codex-session-title-index": "Codex 官方标题索引读取",
    "codex-session-title-coverage": "Codex 主任务标题覆盖",
    "codex-app-server-quota": "Codex 官方额度采集",
    "codex-schema-v4-metadata-replay": "Codex 元数据回放兼容性",
    "codex-history-backfill": "低开销历史回填",
    "codex-source-continuity": "Codex 源连续性审计",
    "codex-accounting-quality": "Token 统计一致性",
    "codex-official-otel": "Codex 官方 OTel 接收器",
    "codex-otel-integration": "Codex CLI 与 OTel 配置",
    "tokenscope-diagnostics-query": "TokenScope 诊断查询",
  };
  const stateLabels = {
    healthy: "正常",
    running: "正常",
    ready: "已就绪",
    restart_required: "需重启",
    awaiting: "等待遥测",
    awaiting_telemetry: "等待遥测",
    action_required: "需要处理",
    configured: "已配置待确认",
    partial: "部分链路",
    degraded: "降级",
    error: "错误",
    failed: "失败",
    neutral: "未启用",
    paused: "已暂停",
    disabled: "已关闭",
    listening: "等待上报",
    stopped: "已停止",
    stale: "数据陈旧",
    unavailable: "不可用",
    waiting: "等待运行",
    waiting_for_idle: "等待空闲",
    no_eligible_files: "暂无符合条件的文件",
    not_started: "尚未开始",
    progress_observed: "已观察部分进度",
    completed_with_gaps: "已完成，有历史缺口",
    unknown: "未知",
  };
  const sourceId = String(item.sourceId || "unknown-source");
  const sourceState = String(item.state || "unknown").toLowerCase();
  const message = String(item.message || "后端未提供原始说明");
  // The supervisor calls an absent optional worker healthy because there is
  // nothing to restart. Distinguish that case from a worker that has stopped.
  const notInstalled = sourceId === "claude-attribution-worker"
    && message.startsWith("此安装没有 Claude 账户归属 worker");
  const permissionDenied =
    /access\s+(is\s+)?denied|permission\s+denied|unauthori[sz]ed|拒绝访问|权限不足/i.test(message);
  let guidance;
  if (notInstalled) {
    guidance = "此安装未包含归属服务，当前不监管该组件。";
  } else if (item.guidance) {
    guidance = String(item.guidance);
  } else if (permissionDenied) {
    guidance = "后端报告访问被拒绝；请展开核对实际路径或端口，再检查当前用户权限。";
  } else if (sourceId === "codex-local-jsonl") {
    guidance = normalizeDiagnosticState(sourceState) === "healthy"
      ? "本地 JSONL 会话文件正在按后端报告正常采集。"
      : "本地会话采集未完全正常；展开查看后端提供的文件读取原因。";
  } else if (sourceId === "codex-schema-compatibility") {
    guidance = normalizeDiagnosticState(sourceState) === "healthy"
      ? "当前已观测结构可安全解析，未知可选字段不会伪造数据。"
      : "发现结构变化；最后可信 Token 样本保持不变。";
  } else if (sourceId === "codex-fork-lineage") {
    guidance = sourceState === "partial"
      ? "部分历史分叉或子代理缺少可验证父链；TokenScope 保守保留部分覆盖且不会猜测关系。"
      : "已观测分叉与子代理具有可验证链路，或当前尚未发现链路缺口。";
  } else if (sourceId === "codex-session-lifecycle") {
    guidance = sourceState === "partial"
      ? "部分来源尚无法确认；访问被拒绝或扫描不完整时会按“未知”保守保留。仅连续确认缺失、超过 7 天且完全无数据的非主任务空壳默认从目录隐藏，可随时用“显示历史空壳”恢复查看；Token 统计不受影响。"
      : "会话来源生命周期已完成确认；默认隐藏仅作用于严格判定的历史空壳，不删除任何数据。";
  } else if (sourceId === "codex-session-title-index") {
    guidance = normalizeDiagnosticState(sourceState) === "healthy"
      ? "Codex 官方标题索引已读取到当前末尾；手动别名仍具有最高显示优先级。"
      : "官方标题索引缺失、被锁定、访问被拒绝或尚未读完；缺失标题会明确标为待索引并附带短 ID。";
  } else if (sourceId === "codex-session-title-coverage") {
    guidance = sourceState === "waiting"
      ? "暂无可评估的主任务；出现任务后将独立计算官方标题覆盖率。"
      : sourceState === "partial"
        ? "索引读取状态与标题覆盖率分开计算；仍有主任务等待官方标题关联，主标题会明确显示待索引短 ID。"
        : "当前主任务均已关联官方标题；子代理按昵称、角色或路径语义独立命名。";
  } else if (sourceId === "codex-history-backfill") {
    guidance = normalizeDiagnosticState(sourceState) === "healthy"
      ? "上次历史回填诊断未报告解析缺口；这不证明当前正在运行，也不证明全部历史完整。"
      : "历史回填状态未确认或有质量缺口；实时会话采集不依赖它。";
  } else if (sourceId === "codex-source-continuity") {
    guidance = sourceState === "partial"
      ? "曾检测到来源文件缩短或被替换；无法重新证明的区间已从精确统计中排除，当前采集健康度由“Codex 本地会话采集”单独报告。"
      : "来源文件连续性当前未发现需要隔离的区间。";
  } else if (sourceId === "codex-accounting-quality") {
    guidance = sourceState === "degraded"
      ? "发现同一 Token 序位的冲突观测；冲突数据已隔离并从精确统计中排除，当前总量按保守口径显示。"
      : "Token 逻辑身份、序位与精确统计当前一致；历史未知证据和已被规范副本替代的审计行不会进入精确总量。";
  } else if (sourceId === "codex-official-otel") {
    guidance = normalizeDiagnosticState(sourceState) === "healthy"
      ? "本机 OTel 接收器状态正常；数据继续与 JSONL 总览隔离。"
      : "OTel 未就绪或未启用；JSONL 采集保持独立，详情以状态 API 为准。";
  } else if (sourceId === "codex-otel-integration") {
    guidance = otelIntegrationStateGuidance(sourceState);
  } else {
    guidance = "此状态由本地采集后端上报；展开可查看原始 sourceId 与说明。";
  }
  return {
    label: sourceLabels[sourceId] || sourceId,
    stateLabel: notInstalled ? "未安装" : stateLabels[sourceState] || sourceState.toUpperCase(),
    normalizedState: notInstalled ? "neutral" : normalizeDiagnosticState(sourceState),
    summary: sourceId === "codex-source-continuity" && sourceState === "partial"
      ? "不可信区间已保守排除"
      : null,
    affectsGlobalHealth: diagnosticAffectsGlobalHealth(sourceId),
    guidance,
    message,
    sourceId,
  };
}

function compatibilityAnomalyCounts(report) {
  const anomalies = Array.isArray(report?.recentAnomalies)
    ? report.recentAnomalies
    : [];
  return {
    degrading: anomalies.filter(item => item?.degradesCompatibility !== false).length,
    safelyHandled: anomalies.filter(item => item?.degradesCompatibility === false).length,
  };
}

function historyBackfillStatusFacts(backfill) {
  const stateValue = value => String(value || "").trim().toLowerCase();
  const countValue = (...values) => {
    const value = values.find(candidate => Number.isFinite(candidate));
    return value === undefined ? 0 : Math.max(0, Math.trunc(value));
  };
  const observedFiles = countValue(backfill?.observedFiles);
  const completedFiles = countValue(backfill?.completedFiles);
  const parseErrors = countValue(
    backfill?.parseErrors,
    backfill?.cumulativeParseErrors,
  );
  const skippedOversizedLines = countValue(
    backfill?.skippedOversizedLines,
    backfill?.cumulativeSkippedOversizedLines,
  );
  const issueCount = parseErrors + skippedOversizedLines;
  const legacyState = stateValue(backfill?.state);
  const knownExecutionStates = new Set([
    "complete", "completed", "progress", "progress_observed", "not_started",
    "no_eligible_files", "waiting", "waiting_for_idle", "queued", "running", "disabled",
    "unavailable", "paused", "failed", "error", "degraded",
  ]);
  const explicitExecutionState = stateValue(backfill?.executionState);
  const executionState = explicitExecutionState
    || (knownExecutionStates.has(legacyState) ? legacyState : "unknown");
  const legacyQualityState = [
    "healthy", "partial", "degraded", "error", "failed", "unknown",
  ].includes(legacyState)
    ? legacyState
    : "";
  const qualityState = stateValue(backfill?.qualityState)
    || legacyQualityState
    || (issueCount > 0 ? "partial" : "unknown");
  const progressCandidate = [
    backfill?.observedProgressPercent,
    backfill?.coveragePercent,
  ].find(candidate => Number.isFinite(candidate));
  const progress = progressCandidate === undefined
    ? null
    : Math.max(0, Math.min(100, progressCandidate));
  const observedComplete = ["complete", "completed"].includes(executionState)
    && Number.isFinite(progress)
    && progress >= 100 - 0.001;
  const hasHistoricalGaps = ["partial", "degraded", "error", "failed"].includes(
    qualityState,
  ) || issueCount > 0;
  const explicitSchedulerState = stateValue(
    backfill?.schedulerState || backfill?.automaticSchedulerState,
  );
  const schedulerState = explicitSchedulerState
    || (["waiting_for_idle", "queued", "running", "disabled"].includes(executionState)
      ? executionState
      : backfill?.enabled === false
        ? "disabled"
        : backfill?.automaticSchedulerAvailable === false
          ? "unavailable"
          : "idle");
  const schedulerLabel = {
    running: "调度运行中",
    queued: "调度排队中",
    startup_buffer: "调度等待启动",
    progress: "调度持续推进",
    complete: "调度空闲",
    no_eligible_files: "调度等待下次扫描",
    waiting_for_idle: "调度等待低活动",
    waiting: "调度等待中",
    failed: "调度将在稍后重试",
    stopped: "调度已停止",
    disabled: "调度已关闭",
    unavailable: "调度不可用",
    paused: "调度已暂停",
    idle: "调度空闲",
  }[schedulerState] || "调度状态未知";
  const executionLabel = {
    complete: "上次扫描范围已处理",
    completed: "上次扫描范围已处理",
    progress: "上次扫描尚未处理完",
    progress_observed: "上次扫描尚未处理完",
    not_started: "尚未开始扫描",
    no_eligible_files: "上次扫描暂无符合条件来源",
    waiting: "尚未开始新的扫描",
    waiting_for_idle: "尚未开始新的扫描",
    running: "当前批次执行中",
    queued: "等待共享执行通道",
    startup_buffer: "等待首次自动扫描",
    stopped: "自动扫描已停止",
    disabled: "尚无扫描执行",
    unavailable: "扫描执行器不可用",
    paused: "上次扫描已暂停",
    failed: "上次扫描失败",
    error: "上次扫描失败",
    degraded: "上次扫描需检查",
    unknown: "扫描状态未知",
  }[executionState] || "扫描状态未知";
  const qualityLabel = {
    healthy: "已观察质量未报缺口",
    partial: "历史质量有缺口",
    degraded: "历史质量需检查",
    error: "历史质量需检查",
    failed: "历史质量需检查",
    unknown: "历史质量未知",
  }[qualityState] || "历史质量未知";
  const updatedAt = Date.parse(backfill?.diagnosticUpdatedAt || "");
  const updatedLabel = Number.isFinite(updatedAt)
    ? `诊断更新 ${new Date(updatedAt).toLocaleString("zh-CN")}`
    : "诊断时间未知";
  const progressLabel = Number.isFinite(progress)
    ? `${formatProgressPercent(progress)} 全源字节已观察`
    : "全源覆盖未知";
  const fileSummary = `${completedFiles} 个检查点文件完成 · ${progressLabel}`;
  const issueSummary = `${parseErrors} 解析错误 · ${skippedOversizedLines} 超大行跳过`;
  return {
    observedFiles,
    completedFiles,
    parseErrors,
    skippedOversizedLines,
    issueCount,
    executionState,
    qualityState,
    schedulerState,
    schedulerLabel,
    executionLabel,
    qualityLabel,
    observedComplete,
    hasHistoricalGaps,
    progress,
    updatedLabel,
    fileSummary,
    issueSummary,
  };
}

function historyBackfillDiagnosticPresentation(backfill) {
  const facts = historyBackfillStatusFacts(backfill);
  const qualityPresentationState = {
    healthy: "healthy",
    partial: "partial",
    degraded: "degraded",
    error: "error",
    failed: "error",
    unknown: "unknown",
  }[facts.qualityState] || "unknown";
  const backendMessage = String(backfill?.message || "").trim();
  const message = `${backendMessage || `${facts.executionLabel}；${facts.qualityLabel}。`} ${facts.updatedLabel}。`.trim();
  const summary = `${facts.schedulerLabel} · ${facts.executionLabel} · ${facts.qualityLabel}`
    + ` · ${facts.fileSummary} · ${facts.updatedLabel}`;
  let guidance;
  if (facts.hasHistoricalGaps) {
    guidance = `累计 ${facts.issueSummary}；这是历史质量证据，不代表 scheduler 正在运行。`;
  } else if (facts.observedComplete) {
    guidance = "上次扫描当时观察到的范围已处理，且未报告解析缺口；这不证明当前全部历史完整。";
  } else if (facts.executionState === "running") {
    guidance = "scheduler 明确报告当前批次运行中；历史质量仍以独立质量状态为准。";
  } else if (facts.executionState === "queued") {
    guidance = "scheduler 正在等待共享执行通道，尚未开始新的扫描；历史质量仍以独立质量状态为准。";
  } else if (facts.executionState === "waiting_for_idle") {
    guidance = "scheduler 正在等待低活动条件；等待状态不等于历史质量健康或扫描已完成。";
  } else {
    guidance = "这里只呈现已保存的 scheduler、扫描与质量证据；未知状态不会推断为正在运行或健康。";
  }
  return {
    state: qualityPresentationState,
    message,
    summary,
    guidance,
  };
}

function syncHistoryBackfillAction() {
  const button = $("#history-backfill-now");
  if (!button) return;
  const manualAvailable = state.backfill?.manualAvailable !== false;
  button.disabled = state.backfillRequestInFlight || !manualAvailable;
  button.setAttribute("aria-disabled", String(button.disabled));
  if (state.backfillRequestInFlight) {
    button.textContent = "补读中…";
    button.title = "正在补读一批旧记录";
  } else if (manualAvailable) {
    button.textContent = "补读一批旧记录";
    button.title = "补读一批还没读过的旧记录；不会改写源会话文件";
  } else {
    button.textContent = "暂时不能补读";
    button.title = "当前宿主未提供历史回填执行器";
  }
}

function diagnosticPriority(row) {
  if (row.normalizedState === "error" || row.item.state === "action_required") return 0;
  // This probe reports cumulative fetch errors, not failures of the current sample.
  if (row.sourceId === "codex-app-server-quota" && row.normalizedState === "healthy") return 3;
  if (row.normalizedState === "degraded" || ["partial", "completed_with_gaps"].includes(row.item.state)
      || row.item.parseErrors > 0 || row.item.skippedOversizedLines > 0) return 1;
  return row.normalizedState === "neutral" ? 2 : 3;
}

function renderLiveReadStatus() {
  const liveStatus = $("#live-read-status");
  const errors = [
    state.overviewError && `本机总览：${state.overviewError}`,
    state.processesError && `进程取样：${state.processesError}`,
  ].filter(Boolean);
  liveStatus.textContent = errors.join(" · ");
  liveStatus.hidden = !errors.length;
}

function quotaCollectionStatus(rows) {
  const official = rows.find(row => row.sourceId === "codex-app-server-quota");
  const link = $("#quota-collection");
  const stale = state.overviewError || state.cacheProvenance.overview;
  const label = official ? official.stateLabel : "状态未报告";
  const time = formatSessionTimestamp(official?.item.lastSuccessAt);
  const stamp = time ? " · 上次成功 " + time : "";
  const text = (stale ? "上次诊断 · " : "") + "官方额度采集" + label + stamp + " · 查看诊断";
  if (link.textContent !== text) link.textContent = text;
  link.dataset.state = official?.normalizedState || "neutral";
  return official;
}

let lastDiagnosticsMarkup = "";

function renderDiagnostics(items) {
  renderLiveReadStatus();
  syncHistoryBackfillAction();
  const container = $("#diagnostic-list");
  const badge = $("#diagnostic-badge");
  const rows = [...items];
  if (state.compatibility) {
    const existing = rows.findIndex(item => item.sourceId === "codex-schema-compatibility");
    if (existing >= 0) rows.splice(existing, 1);
    const anomalyCounts = compatibilityAnomalyCounts(state.compatibility);
    const schemaProfile =
      state.compatibility.capabilities?.schemaProfile || "Codex schema";
    rows.push({
      sourceId: "codex-schema-compatibility",
      state: state.compatibilityError
        ? "stale"
        : state.compatibility.state === "compatible" ? "healthy" : "degraded",
      message: state.compatibilityError
        ? `上次成功 ${lastSuccessLabel(state.compatibilityLastSuccess)}；刷新失败：${state.compatibilityError}`
        : state.compatibility.state === "compatible"
          ? anomalyCounts.safelyHandled
            ? `${schemaProfile} · 0 个需处理异常 · 已安全处理 ${anomalyCounts.safelyHandled} 个兼容性提示（包括分叉身份提示）`
            : `${schemaProfile} · 未观察到结构漂移`
          : `${schemaProfile} · ${anomalyCounts.degrading} 个需处理异常 · ${anomalyCounts.safelyHandled} 个已安全处理提示`,
      summary: state.compatibilityError
        ? `上次有效数据 · ${anomalyCounts.degrading} 需处理 / ${anomalyCounts.safelyHandled} 已处理`
        : `${state.compatibility.state === "compatible" ? "兼容" : "需检查"} · ${anomalyCounts.degrading} 需处理 / ${anomalyCounts.safelyHandled} 已处理`,
    });
  } else if (state.compatibilityError) {
    rows.push({
      sourceId: "codex-schema-compatibility",
      state: "unavailable",
      message: state.compatibilityError,
      summary: "暂不可用",
    });
  }
  if (state.backfill) {
    const existing = rows.findIndex(item => item.sourceId === "codex-history-backfill");
    if (existing >= 0) rows.splice(existing, 1);
    const presentation = historyBackfillDiagnosticPresentation(state.backfill);
    rows.push({
      sourceId: "codex-history-backfill",
      state: state.backfillError ? "stale" : presentation.state,
      message: state.backfillError
        ? `上次成功 ${lastSuccessLabel(state.backfillLastSuccess)}；刷新失败：${state.backfillError}`
        : presentation.message,
      summary: state.backfillError
        ? "上次有效数据"
        : presentation.summary,
      guidance: state.backfillError ? null : presentation.guidance,
    });
  } else if (state.backfillError) {
    rows.push({
      sourceId: "codex-history-backfill",
      state: "unavailable",
      message: state.backfillError,
      summary: "暂不可用",
    });
  }
  const integration = otelIntegrationDiagnosticRow();
  if (integration) {
    const existing = rows.findIndex(item => item.sourceId === integration.sourceId);
    if (existing >= 0) rows.splice(existing, 1);
    rows.push(integration);
  }

  if (!rows.length) {
    quotaCollectionStatus([]);
    lastDiagnosticsMarkup = "";
    container.innerHTML = '<div class="empty-state compact">采集器正在启动</div>';
    badge.textContent = "正在初始化";
    badge.className = "source-badge partial";
    if (state.overviewError) setHealth("error", "总览失败");
    else setHealth("stale", "采集器启动中");
    return;
  }
  const presentations = rows.map(item => ({ item, ...diagnosticPresentation(item) }));
  const official = quotaCollectionStatus(presentations);
  presentations.sort((a, b) => diagnosticPriority(a) - diagnosticPriority(b));
  const problems = presentations.filter(row => diagnosticPriority(row) <= 1);
  const priority = diagnosticPriority(presentations[0]);
  const urgent = problems.filter(row => diagnosticPriority(row) === 0).length;
  badge.textContent = problems.length
    ? [urgent && `${urgent} 项需处理`, problems.length > urgent && `${problems.length - urgent} 项需检查`].filter(Boolean).join(" · ")
    : priority === 2 ? "含未启用或等待项" : "正常";
  badge.className = "source-badge " + ["error", "warning", "derived", "official"][priority];

  // A live refresh must not reset a disclosure or drop its keyboard focus.
  const previous = new Map([...container.querySelectorAll("details")].map(el => [el.dataset.source, el]));
  const focused = document.activeElement?.closest("#diagnostic-list details");
  const markup = presentations.map(item => {
    const severity = diagnosticPriority(item);
    const prior = previous.get(item.sourceId);
    const open = prior && Number(prior.dataset.priority) <= severity ? prior.open : severity <= 1;
    const stamp = formatSessionTimestamp(item.item.lastSuccessAt);
    const counts = [
      item.item.summary !== item.stateLabel && (item.item.summary ?? item.summary),
      Number.isFinite(item.item.coveragePercent) ? `覆盖 ${item.item.coveragePercent.toFixed(0)}%` : null,
      Number.isFinite(item.item.parseErrors)
        ? (item.sourceId === "codex-app-server-quota" ? "累计 " : "") + formatInteger(item.item.parseErrors) + " 错误"
        : null,
      item.item.skippedOversizedLines ? `${formatInteger(item.item.skippedOversizedLines)} 行过长` : null,
      stamp && `上次成功 ${stamp}`,
    ].filter(Boolean).join(" · ");
    return `
    <div class="diagnostic-row ${["error", "degraded", "neutral", "healthy"][severity]}">
      <i aria-hidden="true"></i>
      <div class="diagnostic-copy">
        <div class="diagnostic-title">
          <strong>${escapeHtml(item.label)}</strong>
          <span class="diagnostic-state">${escapeHtml(item.stateLabel)}</span>
        </div>
        ${counts ? `<small>${escapeHtml(counts)}</small>` : ""}
        ${severity <= 1 ? `<small>${escapeHtml(item.guidance)}</small>` : ""}
        <details data-source="${escapeHtml(item.sourceId)}" data-priority="${severity}"${open ? " open" : ""}>
          <summary>查看后端原始信息</summary>
          ${severity > 1 ? `<p>${escapeHtml(item.guidance)}</p>` : ""}
          <code>${escapeHtml(item.sourceId)}</code>
          <p>${escapeHtml(item.message)}</p>
          ${item.item.technicalDetails?.length ? `
            <dl class="diagnostic-facts">
              ${item.item.technicalDetails.map(([label, value]) => `
                <div><dt>${escapeHtml(label)}</dt><dd>${escapeHtml(value)}</dd></div>
              `).join("")}
            </dl>` : ""}
        </details>
      </div>
    </div>`;
  }).join("");
  if (lastDiagnosticsMarkup !== markup) {
    container.innerHTML = markup;
    lastDiagnosticsMarkup = markup;
  }
  if (focused && !focused.isConnected) {
    const selector = `details[data-source="${CSS.escape(focused.dataset.source)}"] summary`;
    const target = container.querySelector(selector) || $("#health h2");
    if (target.tagName === "H2") target.tabIndex = -1;
    target.focus({ preventScroll: true });
  }
  const collector = presentations.find(row => row.sourceId === "codex-local-jsonl");
  // A working session watcher does not certify the separate quota probe.
  // Cumulative fetch errors do not override a subsequently healthy probe.
  const quotaIssue = official && official.normalizedState !== "healthy";
  if (state.overviewError || state.cacheProvenance.overview) {
    setHealth(state.overviewError ? "error" : "stale", state.overviewError ? "总览失败" : "总览缓存");
  } else if (quotaIssue && collector?.normalizedState !== "error") {
    const level = official.normalizedState === "neutral" ? "stale" : official.normalizedState;
    setHealth(level, official.item.state === "waiting" ? "额度待采集" : "额度采集" + official.stateLabel);
  } else if (!collector) {
    setHealth("stale", "采集待确认");
  } else {
    const level = diagnosticPriority(collector);
    setHealth(["error", "degraded", "stale", "healthy"][level],
      ["用量采集失败", "用量有缺口", "用量" + collector.stateLabel, official ? "采集在线" : "用量采集在线"][level]);
  }
}

async function doctorRequest(path, options = {}) {
  const response = await fetch(path, {
    ...options,
    headers: {
      "X-TokenScope-Token": token,
      "Content-Type": "application/json",
      ...(options.headers || {}),
    },
  });
  const contentType = response.headers.get("content-type") || "";
  const payload = contentType.includes("application/json")
    ? await response.json()
    : null;
  if (!response.ok) {
    const error = new Error(payload?.message || payload?.error || `${response.status} ${response.statusText}`);
    error.status = response.status;
    error.payload = payload;
    throw error;
  }
  return payload;
}

function doctorStateLabel(value) {
  const labels = {
    healthy: "正常",
    degraded: "需检查",
    corrupt: "已损坏",
    unavailable: "不可用",
    dry_run: "演练完成",
    blocked: "已阻止",
    prepared: "等待重启应用",
    backup_created: "备份已创建",
    backup_created_unverified: "备份待验证",
    retry_required: "需要重试",
    failed: "失败",
  };
  return labels[String(value || "").toLowerCase()] || String(value || "未知");
}

function doctorRepairPreviewAllowsApply(preview, action) {
  if (!preview?.dryRun || preview.action !== action) return false;
  if (preview.state === "dry_run") return true;
  return Boolean(
    preview.dataLossExpected
    && preview.errorCode === "data_loss_confirmation_required",
  );
}

async function downloadSupportSummary() {
  const button = $("#support-summary-download");
  const status = $("#support-summary-status");
  if (!button || !status) return;
  button.disabled = true;
  status.textContent = "正在生成脱敏诊断摘要…";
  try {
    const payload = await api("/api/v1/support/summary");
    const timestamp = new Date().toISOString().replace(/[:.]/g, "-");
    advancedAnalyticsDownload(
      new Blob([JSON.stringify(payload, null, 2)], {
        type: "application/json;charset=utf-8",
      }),
      `tokenscope-support-${timestamp}.json`,
    );
    status.textContent = "已下载脱敏诊断摘要；分享前仍建议人工复核。";
  } catch (error) {
    status.textContent = `导出失败：${String(error?.message || error)}`;
  } finally {
    button.disabled = false;
  }
}

function doctorSettingsRecoveryLabel(value) {
  const text = nonBlank(value);
  if (!text) return "设置存储未报告加载或恢复问题。";
  if (/primary settings were unreadable[\s\S]*backup was loaded/i.test(text)) {
    return "主设置文件无法读取；损坏文件已隔离，并已从备份安全恢复。";
  }
  if (/primary settings were missing; the backup was loaded/i.test(text)) {
    return "主设置文件缺失，已从备份安全恢复。";
  }
  if (/settings recovery failed/i.test(text)) {
    return "主设置和备份均无法加载，当前使用安全默认设置；请核对隔离文件与备份。";
  }
  return text;
}

function doctorRecommendationLabel(value) {
  const text = String(value || "").trim();
  if (/^No repair action is currently recommended\.$/i.test(text)) {
    return "当前无需执行修复。";
  }
  if (/Settings were loaded with a recovery issue/i.test(text)) {
    return "设置已通过备份恢复；替换当前配置前，请先核对隔离出的损坏文件与备份。";
  }
  if (/Run a dry-run database repair first/i.test(text)) {
    return "先执行数据库安全演练；真实重建会先创建备份，并仅在重启时应用。";
  }
  const denied = text.match(/^(\d+) path operation\(s\) are access-denied/i);
  if (denied) {
    return `有 ${denied[1]} 个路径操作被拒绝访问；TokenScope 会在不更改 ACL 的前提下重试。仅在确认精确路径后，才手动修复所有权或权限。`;
  }
  const degraded = text.match(/^(\d+) other path operation\(s\) are degraded/i);
  if (degraded) {
    return `有 ${degraded[1]} 个其他路径操作处于降级状态；同级来源仍会继续工作，后续扫描会记录恢复。`;
  }
  if (/Source diagnostics could not be queried/i.test(text)) {
    return "来源诊断暂时无法查询；请重试深度检查，若仍降级，再检查数据库访问和锁定状态。";
  }
  return text;
}

function doctorDatabaseMessage(value) {
  const text = String(value || "").trim();
  return /SQLite quick_check and integrity_check returned ok\.?/i.test(text)
    ? "SQLite 快速检查和完整性检查均正常。"
    : text;
}

function renderSourceDoctor() {
  const snapshot = state.sourceDoctor;
  const badge = $("#source-doctor-badge");
  const results = $("#doctor-results");
  const controls = $("#doctor-repair-controls");
  const status = $("#doctor-status");
  if (!badge || !results || !controls) return;

  if (state.sourceDoctorLoading && !snapshot) {
    badge.textContent = "检查中";
    badge.className = "source-badge partial";
    results.innerHTML =
      '<div class="empty-state compact">正在运行完整数据库完整性检查…</div>';
  } else if (!snapshot) {
    badge.textContent = state.sourceDoctorError ? "暂不可用" : "尚未运行";
    badge.className = "source-badge partial";
    results.innerHTML = `<div class="empty-state compact">${
      escapeHtml(state.sourceDoctorError || "尚未运行；展开或点击按钮后才读取深度检查接口。")
    }</div>`;
  } else {
    const database = snapshot.database || {};
    const paths = Array.isArray(snapshot.paths) ? snapshot.paths : [];
    const sources = Array.isArray(snapshot.sources) ? snapshot.sources : [];
    const titleSources = sources
      .filter(item => [
        "codex-session-title-index",
        "codex-session-title-coverage",
      ].includes(String(item?.sourceId || "")))
      .map(item => ({ item, ...diagnosticPresentation(item) }));
    const degradedPaths = paths.filter(item => item.state === "degraded");
    const recoveredPaths = paths.filter(item => item.state === "recovered");
    const settingsIssue = nonBlank(snapshot.settingsLoadIssue);
    const recommendations = Array.isArray(snapshot.recommendations)
      ? snapshot.recommendations
      : [];
    const checks = [
      ...(database.quickCheck || []),
      ...(database.integrityCheck || []),
    ];
    badge.textContent = state.sourceDoctorError
      ? `上次有效 · ${doctorStateLabel(snapshot.state)}`
      : doctorStateLabel(snapshot.state);
    badge.className =
      `source-badge ${
        snapshot.state === "healthy" && !state.sourceDoctorError
          ? "official"
          : "partial"
      }`;
    badge.title = state.sourceDoctorError
      ? `上次成功 ${lastSuccessLabel(state.sourceDoctorLastSuccess)}；${state.sourceDoctorError}`
      : "";
    results.innerHTML = `
      ${state.sourceDoctorError ? `
        <div class="doctor-stale-notice">
          上次有效数据 · 上次成功 ${escapeHtml(lastSuccessLabel(state.sourceDoctorLastSuccess))}
          · ${escapeHtml(state.sourceDoctorError)}
        </div>` : ""}
      <div class="doctor-summary-grid">
        <div>
          <span>数据库</span>
          <strong>${escapeHtml(doctorStateLabel(database.state))}</strong>
          <small>${escapeHtml(doctorDatabaseMessage(database.message || database.errorCode) || "后端未提供说明")}</small>
        </div>
        <div>
          <span>文件 / Schema</span>
          <strong>${Number.isFinite(database.databaseBytes) ? formatBytes(database.databaseBytes) : "未知"} · v${escapeHtml(database.schemaVersion ?? "未知")}</strong>
          <small>WAL ${Number.isFinite(database.walBytes) ? formatBytes(database.walBytes) : "未知"} · SHM ${Number.isFinite(database.shmBytes) ? formatBytes(database.shmBytes) : "未知"} · 页 ${Number.isFinite(database.pageCount) ? integer.format(database.pageCount) : "未知"} / 空闲 ${Number.isFinite(database.freePageCount) ? integer.format(database.freePageCount) : "未知"}</small>
        </div>
        <div>
          <span>来源路径</span>
          <strong>${integer.format(degradedPaths.length)} 异常 · ${integer.format(recoveredPaths.length)} 已恢复</strong>
          <small>共记录 ${integer.format(paths.length)} 个有退避或恢复历史的路径操作</small>
        </div>
        <div>
          <span>设置恢复</span>
          <strong>${settingsIssue ? "存在问题" : "未报告问题"}</strong>
          <small>${escapeHtml(doctorSettingsRecoveryLabel(settingsIssue))}</small>
        </div>
      </div>
      ${checks.length ? `
        <div class="doctor-issue-block">
          <strong>SQLite 检查结果</strong>
          <div class="doctor-path-list">
            ${checks.map(item => `<div class="doctor-path-item"><code>${escapeHtml(item)}</code></div>`).join("")}
          </div>
        </div>` : ""}
      ${titleSources.length ? `
        <div class="doctor-issue-block">
          <strong>会话标题状态</strong>
          <div class="doctor-path-list">
            ${titleSources.map(source => `
              <div class="doctor-path-item">
                <strong>${escapeHtml(source.label)} · ${escapeHtml(source.stateLabel)}</strong>
                <small>${escapeHtml(source.guidance)}</small>
                <small>覆盖率 ${Number.isFinite(source.item.coveragePercent) ? source.item.coveragePercent.toFixed(2) + "%" : "未知"} · ${escapeHtml(source.message)}</small>
              </div>`).join("")}
          </div>
        </div>` : ""}
      ${paths.length ? `
        <div class="doctor-issue-block">
          <strong>路径退避与恢复</strong>
          <div class="doctor-path-list">
            ${paths.map(item => {
              const retry = item.nextRetryAt
                ? `下次重试 ${formatRelative(item.nextRetryAt)}`
                : item.recoveredAt
                  ? `已恢复 ${formatRelative(item.recoveredAt)}`
                  : "无待定重试";
              return `
                <div class="doctor-path-item">
                  <code>${escapeHtml(item.path || "未知")}</code>
                  <small>${escapeHtml(item.scope || "未知")} · ${escapeHtml(item.operation || "未知")} · ${escapeHtml(doctorStateLabel(item.state))}
                    ${item.errorCode ? ` · ${escapeHtml(item.errorCode)}` : ""}
                    · 尝试 ${integer.format(item.attempts || 0)} · 连续失败 ${integer.format(item.consecutiveFailures || 0)} · ${escapeHtml(retry)}
                  </small>
                </div>`;
            }).join("")}
          </div>
        </div>` : ""}
      ${recommendations.length ? `
        <div class="doctor-issue-block">
          <strong>后端建议</strong>
          <div class="doctor-path-list">
            ${recommendations.map(item => `<div class="doctor-path-item"><small>${escapeHtml(doctorRecommendationLabel(item))}</small></div>`).join("")}
          </div>
        </div>` : ""}`;
  }

  controls.disabled =
    !snapshot
    || state.sourceDoctorLoading
    || state.sourceDoctorRepairBusy;
  $("#doctor-run").disabled =
    state.sourceDoctorLoading
    || state.sourceDoctorRepairBusy;
  if (state.sourceDoctorLoading) {
    status.textContent = "正在运行完整数据库与来源检查，请稍候…";
  }
  renderDoctorRepairState();
}

function renderDoctorRepairState() {
  const preview = state.sourceDoctorRepairPreview;
  const result = state.sourceDoctorRepairResult;
  const action = $("#doctor-repair-action").value;
  const confirmation = $("#doctor-repair-confirmation").value;
  const dataLossRow = $("#doctor-data-loss-row");
  const allowDataLoss = $("#doctor-allow-data-loss");
  const applyButton = $("#doctor-repair-apply");
  const dryRunButton = $("#doctor-repair-dry-run");
  const previewPanel = $("#doctor-repair-preview");
  const resultPanel = $("#doctor-repair-result");
  if (!previewPanel || !resultPanel) return;

  const dataLossExpected =
    Boolean(preview?.dataLossExpected)
    && action === "rebuild";
  dataLossRow.hidden = !dataLossExpected;
  if (!dataLossExpected) allowDataLoss.checked = false;
  const previewAllowsApply =
    doctorRepairPreviewAllowsApply(preview, action);
  dryRunButton.disabled =
    state.sourceDoctorRepairBusy
    || state.sourceDoctorLoading
    || !state.sourceDoctor;
  applyButton.disabled =
    state.sourceDoctorRepairBusy
    || !previewAllowsApply
    || confirmation !== "REPAIR DATABASE"
    || (dataLossExpected && !allowDataLoss.checked);

  previewPanel.textContent = preview
    ? `${doctorStateLabel(preview.state)}：${preview.message}`
      + (preview.dataLossExpected
        ? " 此重建将创建空数据库，必须完成额外数据丢失确认。"
        : " 演练未改变任何文件。")
    : "尚无演练结果；真实按钮保持锁定。";

  resultPanel.hidden = !result;
  if (!result) return;
  $("#doctor-repair-result-title").textContent =
    `${doctorStateLabel(result.state)}：${result.message}`;
  const paths = [
    ["备份", result.backupPath],
    ["重建候选", result.candidatePath],
    ["候选完整性", result.candidate
      ? `${doctorStateLabel(result.candidate.state)} · ${result.candidate.message || "未知"}`
      : null],
    ["待应用清单", result.pendingManifestPath],
    ["待应用状态", result.pendingManifestPath
      ? "已准备；尚未替换实时数据库"
      : "无待应用清单"],
    ["需重启", result.restartRequired ? "是；重启 TokenScope 后应用" : "否"],
    ["数据丢失预期", result.dataLossExpected ? "是" : "否"],
    ["错误代码", result.errorCode],
  ].filter(([, value]) => value);
  $("#doctor-repair-paths").innerHTML = paths.map(([label, value]) => `
    <div><dt>${escapeHtml(label)}</dt><dd>${escapeHtml(value)}</dd></div>
  `).join("");
}

async function doctorInspect() {
  if (state.sourceDoctorLoading || state.sourceDoctorRepairBusy) return;
  state.sourceDoctorLoading = true;
  state.sourceDoctorError = null;
  $("#doctor-status").textContent =
    "正在运行完整 integrity_check；此操作可能比普通诊断更久…";
  renderSourceDoctor();
  try {
    state.sourceDoctor = await doctorRequest("/api/v1/doctor");
    state.sourceDoctorLastSuccess = new Date();
    $("#doctor-status").textContent =
      `检查完成：${doctorStateLabel(state.sourceDoctor.state)}；未执行任何修复。`;
  } catch (error) {
    state.sourceDoctorError =
      error.status === 403
        ? "访问数据库或来源路径被拒绝；请核对当前用户权限。"
        : error.status === 503
          ? "深度检查服务暂不可用；请稍后重试。"
          : `深度检查失败：${error.message}`;
    $("#doctor-status").textContent =
      `${state.sourceDoctorError}${state.sourceDoctor ? "；继续显示上次成功结果。" : ""}`;
  } finally {
    state.sourceDoctorLoading = false;
    renderSourceDoctor();
  }
}

async function doctorRepairDryRun() {
  if (state.sourceDoctorRepairBusy || !state.sourceDoctor) return;
  const action = $("#doctor-repair-action").value;
  state.sourceDoctorRepairBusy = true;
  state.sourceDoctorRepairPreview = null;
  $("#doctor-status").textContent =
    `正在演练 ${action === "backup" ? "验证备份" : "重建候选"}；不会改变文件…`;
  renderSourceDoctor();
  try {
    state.sourceDoctorRepairPreview = await doctorRequest(
      "/api/v1/doctor/database/repair",
      {
        method: "POST",
        body: JSON.stringify({
          dryRun: true,
          action,
          confirmation: null,
          allowDataLoss: false,
        }),
      },
    );
    $("#doctor-status").textContent =
      "安全演练完成；真实操作仍需精确输入确认。";
  } catch (error) {
    if (error.payload?.before) {
      state.sourceDoctorRepairPreview = error.payload;
      $("#doctor-status").textContent =
        `安全演练已阻止风险操作：${error.payload.message}`;
    } else {
      $("#doctor-status").textContent =
        `安全演练失败：${error.message}；未执行真实修复。`;
    }
  } finally {
    state.sourceDoctorRepairBusy = false;
    renderSourceDoctor();
  }
}

async function doctorRepairApply() {
  const action = $("#doctor-repair-action").value;
  const preview = state.sourceDoctorRepairPreview;
  const confirmation = $("#doctor-repair-confirmation").value;
  const allowDataLoss =
    Boolean(preview?.dataLossExpected)
    && $("#doctor-allow-data-loss").checked;
  if (
    state.sourceDoctorRepairBusy
    || !doctorRepairPreviewAllowsApply(preview, action)
    || confirmation !== "REPAIR DATABASE"
    || (preview.dataLossExpected && !allowDataLoss)
  ) return;

  state.sourceDoctorRepairBusy = true;
  $("#doctor-status").textContent =
    action === "backup"
      ? "正在创建并验证备份；实时数据库不会被替换…"
      : "正在创建备份与候选；实时数据库仅会在重启时尝试原子替换…";
  renderSourceDoctor();
  try {
    state.sourceDoctorRepairResult = await doctorRequest(
      "/api/v1/doctor/database/repair",
      {
        method: "POST",
        body: JSON.stringify({
          dryRun: false,
          action,
          confirmation: "REPAIR DATABASE",
          allowDataLoss,
        }),
      },
    );
    state.sourceDoctorRepairPreview = null;
    $("#doctor-repair-confirmation").value = "";
    $("#doctor-allow-data-loss").checked = false;
    $("#doctor-status").textContent =
      state.sourceDoctorRepairResult.restartRequired
        ? "修复候选已准备；请查看路径并重启 TokenScope 以应用。"
        : "备份操作完成；实时数据库未被替换。";
  } catch (error) {
    if (error.payload?.before) {
      state.sourceDoctorRepairResult = error.payload;
      $("#doctor-status").textContent =
        `真实操作未完成：${error.payload.message}`;
    } else {
      $("#doctor-status").textContent =
        `真实操作失败：${error.message}；请确认实时数据库是否保持原状。`;
    }
  } finally {
    state.sourceDoctorRepairBusy = false;
    renderSourceDoctor();
  }
}

function renderOverlay(codex, sessions) {
  const quota = quotaPresentation(codex);
  const cached = state.cacheProvenance.overview || state.overviewError;
  const otherWindows = quota.windows.filter(item => !["primary", "secondary"].includes(
    item.windowName.toLocaleLowerCase("en-US")));
  const overlayWindows = [
    ["primary", quota.primary],
    ["secondary", quota.secondary],
    ...otherWindows.map(item => [item.windowName, item]),
  ];
  $("#overlay-quota").innerHTML = overlayWindows
    .map(([name, window]) => {
      const remainingPercent = quotaRemainingPercent(window);
      const scope = escapeHtml(quotaWindowLabel(name, window?.windowMinutes));
      if (remainingPercent == null) return `<span>${scope} · 余量未知</span>`;
      const status = quotaWindowStatus(window, cached);
      const previous = status.className !== "live";
      const when = escapeHtml(quotaObservedLabel(window));
      return `<span class="${status.className}">${scope}
        <b>${previous ? "上次剩余" : "剩余"} ${remainingPercent.toFixed(0)}%</b>
        <time>观测 ${when}</time>${previous ? " · " + status.label + "，当前待核" : ""}</span>`;
    })
    .join("");
  const lead = quota.lead;
  $("#overlay-quota-detail").textContent = !lead
    ? "尚未收到额度窗口读数"
    : [
      quotaWindowLabel(lead.windowName, lead.windowMinutes),
      quota.sourceLabels.join(" + "),
      lead.resetsAt ? `重置 ${resetLabel(lead.resetsAt)}` : "未报告重置时间",
      `抓取 ${quotaFetchedLabel(lead.fetchedAt)}`,
    ].join(" · ");
  $(".overlay-quota-cell").dataset.quotaState = !lead
    ? "stale"
    : quota.severity === "normal"
      ? "live"
      : quota.severity;
  $("#overlay-sessions").textContent = formatInteger(codex.activeSessionCount);
  const activeCutoff = Date.now() - 10 * 60 * 1000;
  const activeSessions = sessions.filter(
    item => isRootSession(item)
      && new Date(item.lastEventAt).getTime() >= activeCutoff);
  $("#overlay-project").textContent = activeSessions[0]
    ? projectIdentityOf(activeSessions[0]).displayName || "未归属项目"
    : "未知";
  const contextValues = activeSessions
    .map(item => item.contextPercentEstimate)
    .filter(Number.isFinite);
  const maxContext = contextValues.length ? Math.max(...contextValues) : null;
  $("#overlay-context").textContent = Number.isFinite(maxContext)
    ? `${maxContext.toFixed(0)}%`
    : "未知";
  renderOverlayProcesses();
}

function renderOverlayProcesses() {
  const processOverview = state.processes;
  const processes = Array.isArray(processOverview?.processes)
    ? processOverview.processes
    : [];
  const rootCount = Number.isInteger(processOverview?.rootProcessCount)
    ? processOverview.rootProcessCount
    : processOverview
      ? processes.filter(item => item.processRole === "codex-root").length
      : null;
  const descendantCount = Number.isInteger(processOverview?.descendantProcessCount)
    ? processOverview.descendantProcessCount
    : processOverview && Number.isFinite(rootCount)
      ? Math.max(0, processes.length - rootCount)
      : null;
  $("#overlay-memory").textContent = formatBytes(processOverview?.totalWorkingSetBytes);
  $("#overlay-memory-detail").textContent =
    `独占内存 ${formatBytes(processOverview?.totalPrivateMemoryBytes)}`
    + ` · 主进程 ${formatInteger(rootCount)} / 子进程 ${formatInteger(descendantCount)}`;
}

function setHealth(status, text) {
  if (state.instanceExpired) {
    status = "stale";
    text = "页面已过期";
  }
  const pill = $("#source-health");
  const nextClassName = `status-pill ${status}`;
  if (pill.className !== nextClassName) pill.className = nextClassName;
  const label = pill.querySelector("span");
  if (label.textContent !== text) label.textContent = text;
  const orb = $("#overlay-health");
  const nextOrbClassName = `status-orb ${status}`;
  if (orb.className !== nextOrbClassName) orb.className = nextOrbClassName;
  const overlayStatus = $("#overlay-status-text");
  if (overlayStatus.textContent !== text) overlayStatus.textContent = text;
  renderStaleDashboardBlocker();
}

function renderStaleDashboardBlocker() {
  const blocker = $("#stale-dashboard-blocker");
  const shell = $("#app-shell");
  if (!blocker || !shell) return;
  blocker.hidden = !state.instanceExpired;
  shell.inert = state.instanceExpired;
  if (state.instanceExpired) {
    shell.setAttribute("aria-hidden", "true");
  } else {
    shell.removeAttribute("aria-hidden");
  }
}

function applyTheme(theme) {
  const titles = { graphite:"石墨灰", midnight:"午夜", colorblind:"色觉友好", light:"浅色", "high-contrast":"高对比度" };
  document.documentElement.dataset.theme = theme;
  const toggle = $("#theme-toggle");
  toggle.title = "主题：" + (titles[theme] || theme) + " · 点击切换";
  toggle.setAttribute("aria-label", toggle.title);
}

function showDashboard() {
  $("#startup").remove();
  $("#app-shell").hidden = false;
  if (view === "full") refreshLayoutMasonry();
}

// Persist presentation only. Never cache the token or a settings payload.
// The server stays authoritative and can change the theme on another screen.
function restoreAppearance() {
  try {
    const saved = JSON.parse(localStorage.getItem("tokenscope-appearance:" + monitorLayoutKey()));
    if (!saved?.theme || !saved.layout) return false;
    applyTheme(saved.theme);
    placeCards(presentationLayout(saved.layout));
    return true;
  } catch { return false; }
}

function rememberAppearance() {
  if (!state.settings) return;
  const { theme } = state.settings;
  const { cardOrder, cardSpans, cardHeights, hiddenCards } = activeLayout();
  try {
    localStorage.setItem("tokenscope-appearance:" + monitorLayoutKey(),
      JSON.stringify({theme, layout:{cardOrder,cardSpans,cardHeights,hiddenCards}}));
  } catch { /* Storage is optional. */ }
}

async function loadSettings() {
  try {
    state.settings = await api("/api/v1/settings");
    applyTheme(state.settings.theme);
    document.documentElement.dataset.reduceMotion = String(
      state.settings.reduceMotion === true,
    );
    $("#setting-capture").checked = state.settings.captureMessageContent;
    $("#setting-content-retention").value = state.settings.contentRetentionDays;
    $("#setting-session-title-mode").value =
      state.settings.sessionTitleDisplayMode || "smart";
    $("#setting-quota-warning").value = state.settings.quotaWarningPercent;
    $("#setting-quota-critical").value = state.settings.quotaCriticalPercent;
    $("#setting-context-warning").value = state.settings.contextWarningPercent;
    $("#setting-context-critical").value = state.settings.contextCriticalPercent;
    $("#setting-theme").value = state.settings.theme;
    $("#setting-reduce-motion").checked = state.settings.reduceMotion === true;
    $("#setting-otel-enabled").checked = state.settings.codexOtelEnabled;
    $("#setting-otel-port").value = state.settings.codexOtelPort;
    $("#setting-otel-copy").disabled =
      !state.settings.codexOtelEnabled
      || Boolean(state.otelError)
      || !["running", "listening"].includes(state.otel?.state)
      || Boolean(state.otel?.restartRequired);
    $("#setting-backfill-enabled").checked = state.settings.historyBackfillEnabled;
    $("#setting-backfill-idle").checked = state.settings.historyBackfillOnlyWhenIdle;
    $("#setting-backfill-files").value = state.settings.historyBackfillMaxFilesPerBatch;
    $("#setting-backfill-mib").value = state.settings.historyBackfillMaxMiBPerBatch;
    $("#setting-backfill-chunk").value = state.settings.historyBackfillChunkMiB;
    $("#setting-backfill-delay").value = state.settings.historyBackfillDelayMilliseconds;
    $("#setting-otel-status").textContent = state.otel?.restartRequired
      ? `设置目标为 ${state.settings.codexOtelEnabled ? `端口 ${state.settings.codexOtelPort}` : "关闭"}；请先重启 TokenScope，再复制配置。`
      : state.settings.codexOtelEnabled
        ? `本次运行使用端口 ${state.otel?.port || state.settings.codexOtelPort}；设置变更需重启 TokenScope。`
      : "接收器已关闭；还需在 Codex config.toml 设置 exporter = \"none\" 并重启 Codex，避免离线端口重试。";
    applySavedLayout();
    rememberAppearance();
    renderContentAnalytics();
  } catch {
    state.settings = null;
  }
}

async function persistSettings(patch) {
  if (!state.settings) throw new Error("设置尚未加载");
  const revision = ++state.settingsRevision;
  state.settings = { ...state.settings, ...patch };
  const payload = JSON.parse(JSON.stringify(state.settings));
  const operation = state.settingsSaveQueue
    .catch(() => undefined)
    .then(() => api("/api/v1/settings", {
      method: "POST",
      body: JSON.stringify(payload),
    }));
  state.settingsSaveQueue = operation;
  try {
    const saved = await operation;
    if (revision === state.settingsRevision) {
      state.settings = saved;
      applyTheme(saved.theme);
      rememberAppearance();
      document.documentElement.dataset.reduceMotion = String(saved.reduceMotion === true);
      applySavedLayout();
    }
    return saved;
  } catch (error) {
    if (revision === state.settingsRevision) await loadSettings();
    throw error;
  }
}

function stopEvents() {
  state.eventSource?.abort();
  state.eventSource = null;
  clearTimeout(state.eventReconnectTimer);
  state.eventReconnectTimer = null;
}

function markTelemetrySlicesDirty() {
  state.telemetrySliceDirty.history ||= dashboardCardIsVisible("history");
  state.telemetrySliceDirty.advanced ||=
    advancedAnalyticsCardIsVisible("advanced-token-flow")
    || advancedAnalyticsCardIsVisible("runway-analytics");
  state.telemetrySliceDirty.quota ||=
    advancedAnalyticsCardIsVisible("quota-history");
}

function acknowledgeTelemetrySliceRefreshes() {
  const now = Date.now();
  for (const name of ["history", "advanced", "quota"]) {
    state.telemetrySliceDirty[name] = false;
    state.lastTelemetrySliceRefresh[name] = now;
  }
  clearTimeout(state.telemetrySliceRefreshTimer);
  state.telemetrySliceRefreshTimer = null;
}

function scheduleTelemetrySliceRefresh() {
  clearTimeout(state.telemetrySliceRefreshTimer);
  state.telemetrySliceRefreshTimer = null;
  if (document.hidden || !token) return;
  const pending = Object.entries(state.telemetrySliceDirty)
    .filter(([, dirty]) => dirty === true);
  if (!pending.length) return;
  const now = Date.now();
  const delay = Math.max(0, Math.min(...pending.map(([name]) =>
    state.lastTelemetrySliceRefresh[name]
      + telemetrySliceRefreshMilliseconds[name]
      - now)));
  state.telemetrySliceRefreshTimer = setTimeout(() => {
    state.telemetrySliceRefreshTimer = null;
    if (document.hidden) return;
    const attemptedAt = Date.now();
    const runIfDue = (name, visible, refreshSlice) => {
      if (!state.telemetrySliceDirty[name]) return;
      if (!visible) {
        state.telemetrySliceDirty[name] = false;
        return;
      }
      if (
        attemptedAt - state.lastTelemetrySliceRefresh[name]
        < telemetrySliceRefreshMilliseconds[name]
      ) return;
      state.telemetrySliceDirty[name] = false;
      state.lastTelemetrySliceRefresh[name] = attemptedAt;
      void refreshSlice();
    };
    runIfDue(
      "history",
      dashboardCardIsVisible("history"),
      refreshHistorySeriesOnly,
    );
    runIfDue(
      "advanced",
      advancedAnalyticsCardIsVisible("advanced-token-flow")
        || advancedAnalyticsCardIsVisible("runway-analytics"),
      refreshAdvancedAnalytics,
    );
    runIfDue(
      "quota",
      advancedAnalyticsCardIsVisible("quota-history"),
      refreshQuotaHistory,
    );
    scheduleTelemetrySliceRefresh();
  }, Math.max(0, delay));
}

function stopPageActivity({ abortRequests = false } = {}) {
  stopEvents();
  state.eventReconnectAttempt = 0;
  state.foregroundTelemetryCatchUpArmed = false;
  state.foregroundTelemetryCatchUpQueued = false;
  if (abortRequests) abortPageApiRequests();
  clearTimeout(state.refreshTimer);
  clearTimeout(state.telemetryRefreshTimer);
  clearTimeout(state.telemetrySliceRefreshTimer);
  clearTimeout(state.sessionTitleRefreshTimer);
  clearTimeout(state.lowPriorityRefreshTimer);
  clearTimeout(state.slowAnalyticsAgeTimer);
  clearTimeout(state.layoutProfileResizeTimer);
  clearTimeout(state.layoutAutoArrangeTimer);
  if (state.layoutResizeFrame !== null) {
    cancelAnimationFrame(state.layoutResizeFrame);
    state.layoutResizeFrame = null;
  }
  state.layoutResizePendingCards.clear();
  clearTimeout(state.advancedAnalyticsTimer);
  clearTimeout(state.deferredAnalysisTimer);
  state.refreshTimer = null;
  state.telemetryRefreshTimer = null;
  state.telemetrySliceRefreshTimer = null;
  state.sessionTitleRefreshTimer = null;
  state.lowPriorityRefreshTimer = null;
  state.slowAnalyticsAgeTimer = null;
  state.layoutProfileResizeTimer = null;
  state.layoutAutoArrangeTimer = null;
  state.advancedAnalyticsTimer = null;
  state.deferredAnalysisTimer = null;
}

function requestTelemetryRefresh() {
  if (document.hidden) return;
  markTelemetrySlicesDirty();
  if (state.foregroundTelemetryCatchUpArmed) {
    state.foregroundTelemetryCatchUpArmed = false;
    state.foregroundTelemetryCatchUpQueued = true;
    if (!state.foregroundRefreshRunning) {
      void runForegroundTelemetryCatchUp();
    }
    return;
  }
  const now = Date.now();
  const elapsed = now - state.lastTelemetryRefresh;
  if (
    elapsed >= telemetryRefreshMinimumMilliseconds
    && !state.loading
  ) {
    state.lastTelemetryRefresh = now;
    void refresh();
    return;
  }

  if (state.telemetryRefreshTimer) return;
  state.telemetryRefreshTimer = setTimeout(() => {
    state.telemetryRefreshTimer = null;
    if (document.hidden) return;
    state.lastTelemetryRefresh = Date.now();
    void refresh();
  }, Math.max(
    100,
    telemetryRefreshMinimumMilliseconds - elapsed,
  ));
}

function scheduleSessionTitleRefresh() {
  if (
    document.hidden
    || !token
    || !dashboardCardIsVisible("sessions")
    || !state.sessionTitleRefreshQueued
    || state.sessionTitleRefreshRunning
    || state.sessionTitleRefreshTimer
  ) return;
  const elapsed = Date.now() - state.lastSessionTitleRefresh;
  const delay = Math.max(0, sessionTitleRefreshMinimumMilliseconds - elapsed);
  state.sessionTitleRefreshTimer = setTimeout(() => {
    state.sessionTitleRefreshTimer = null;
    if (document.hidden || !token || !state.sessionTitleRefreshQueued) return;
    void runSessionTitleRefresh();
  }, delay);
}

async function runSessionTitleRefresh() {
  if (document.hidden || !token) return;
  if (!dashboardCardIsVisible("sessions")) {
    state.sessionTitleRefreshQueued = true;
    return;
  }
  if (state.sessionTitleRefreshRunning) {
    state.sessionTitleRefreshQueued = true;
    return;
  }
  // A user-initiated sort/filter/page request is authoritative for the same
  // catalog. Keep one trailing title refresh instead of aborting that request.
  if (state.sessionCatalogLoading) {
    state.sessionTitleRefreshQueued = true;
    return;
  }
  state.sessionTitleRefreshRunning = true;
  state.sessionTitleRefreshQueued = false;
  try {
    await refreshSessionCatalog({ renderAfter: true });
  } finally {
    state.sessionTitleRefreshRunning = false;
    state.lastSessionTitleRefresh = Date.now();
    state.sessionTitleRefreshQueued =
      state.sessionTitleRefreshCommittedRevision < state.sessionTitleRefreshRevision;
    if (state.sessionTitleRefreshQueued && !document.hidden) {
      scheduleSessionTitleRefresh();
    }
  }
}

function requestSessionTitleRefresh() {
  if (document.hidden || !token) return;
  state.sessionTitleRefreshRevision += 1;
  state.sessionTitleRefreshQueued = true;
  scheduleSessionTitleRefresh();
}

function connectEvents() {
  if (!token || document.hidden) return;
  if (state.eventSource && !state.eventSource.signal.aborted) return;
  clearTimeout(state.eventReconnectTimer);
  state.eventReconnectTimer = null;
  const controller = new AbortController();
  state.eventSource = controller;
  void (async () => {
    try {
      const response = await fetch("/api/v1/events", {
        headers: { "X-TokenScope-Token": token, "X-TokenScope-Quota": "1" },
        signal: controller.signal,
      });
      if (!response.ok || !response.body) throw new Error(`SSE ${response.status}`);
      state.eventReconnectAttempt = 0;
      const reader = response.body.getReader();
      const decoder = new TextDecoder();
      let buffer = "";
      while (!controller.signal.aborted) {
        const { done, value } = await reader.read();
        if (done) throw new Error("SSE stream closed");
        buffer += decoder.decode(value, { stream: true });
        let boundary = buffer.indexOf("\n\n");
        while (boundary >= 0) {
          const event = buffer.slice(0, boundary);
          buffer = buffer.slice(boundary + 2);
          const eventName = event
            .split(/\r?\n/)
            .map(line => line.trim())
            .find(line => line.startsWith("event:"))
            ?.slice("event:".length)
            .trim();
          if (eventName === "telemetry") requestTelemetryRefresh();
          if (eventName === "session_titles") requestSessionTitleRefresh();
          if (eventName === "quota") {
            const line = event.split(/\r?\n/).find(part => part.startsWith("data:"));
            try {
              if (line && !controller.signal.aborted && state.eventSource === controller)
                window.dispatchEvent(new CustomEvent("tokenscope:quota", { detail: JSON.parse(line.slice(5)) }));
            } catch { /* An invalid hint must not interrupt the normal telemetry stream. */ }
          }
          boundary = buffer.indexOf("\n\n");
        }
      }
    } catch {
      if (state.eventSource !== controller) return;
      state.eventSource = null;
      if (!controller.signal.aborted && !document.hidden) {
        setHealth("stale", "实时通道重连中");
        const reconnectIndex = Math.min(
          state.eventReconnectAttempt,
          eventReconnectDelaysMilliseconds.length - 1,
        );
        const reconnectDelay =
          eventReconnectDelaysMilliseconds[reconnectIndex]
          + Math.floor(Math.random() * eventReconnectJitterMilliseconds);
        state.eventReconnectAttempt = Math.min(
          reconnectIndex + 1,
          eventReconnectDelaysMilliseconds.length - 1,
        );
        state.eventReconnectTimer = setTimeout(
          connectEvents,
          reconnectDelay,
        );
      }
    }
  })();
}

function updateDashboardModeControls() {
  $$("button[data-dashboard-mode]").forEach(button => {
    const selected = button.dataset.dashboardMode === state.dashboardMode;
    button.classList.toggle("active", selected);
    button.setAttribute("aria-pressed", String(selected));
  });
  $$(".advanced-nav-link").forEach(link => {
    link.setAttribute(
      "aria-hidden",
      String(view === "full" && state.dashboardMode === "basic"),
    );
  });
}

function setDashboardMode(mode, { persist = true, refresh = true } = {}) {
  const next = mode === "advanced" ? "advanced" : "basic";
  state.dashboardMode = next;
  document.body.dataset.dashboardMode = next;
  updateDashboardModeControls();
  if (persist) saveDashboardViewPreferences();
  if (state.settings) applySavedLayout();
  if (!refresh || !token || next !== "advanced") return;
  const auxiliaryFresh = state.lastAuxiliaryRefresh
    && Date.now() - state.lastAuxiliaryRefresh
      < auxiliaryRefreshMilliseconds.visible;
  if (auxiliaryFresh) {
    scheduleLowPriorityAuxiliary(
      dashboardCardIsVisible("tools") ? usageAnalyticsPath() : null,
      3000,
    );
  } else {
    void refreshAuxiliary();
  }
  scheduleVisibleAnalysisRefresh(250);
}

function installDashboardModeControls() {
  $$("button[data-dashboard-mode]").forEach(button => {
    button.addEventListener("click", () => {
      setDashboardMode(button.dataset.dashboardMode);
    });
  });
  setDashboardMode(state.dashboardMode, { persist: false, refresh: false });
}

function installTableEdges() {
  // End the initial viewport on a complete row. A user-sized card, or a
  // stacked record taller than the viewport, keeps its own scroll budget.
  const tables = new ResizeObserver(entries => requestAnimationFrame(() => {
    for (const {target: table} of entries) {
      const panel = table.parentElement;
      const cap = parseFloat(getComputedStyle(panel).maxHeight);
      const bounds = table.getBoundingClientRect();
      let bottom = 0;
      if (bounds.height > cap && panel.scrollWidth <= panel.clientWidth && !panel.closest(".layout-height-fixed")) {
        const top = panel.getBoundingClientRect().top + panel.clientTop - panel.scrollTop;
        for (const row of table.tBodies[0].rows) {
          const end = row.getBoundingClientRect().bottom - top;
          if (end + 2 > cap) break;
          bottom = end;
        }
      }
      panel.style.height = bottom ? Math.ceil(bottom + 2) + "px" : "";
    }
  }));
  for (const table of $$("#sessions table, .advanced-report-table")) tables.observe(table);
}

function installDashboardNavigation() {
  if (view === "overlay") return;
  const bar = $(".topbar");
  if (view === "full") installTableEdges();
  const menu = $("#dashboard-nav");
  const toggle = $("#nav-toggle");
  const narrow = matchMedia("(max-width: 1000px)");
  const setOpen = open => {
    toggle.hidden = view !== "full" || !narrow.matches;
    toggle.setAttribute("aria-expanded", String(open));
    menu.hidden = narrow.matches && !open;
  };
  setOpen(false);
  narrow.addEventListener("change", () => setOpen(false));
  toggle.addEventListener("click", () => setOpen(menu.hidden));
  bar.addEventListener("keydown", event => {
    if (event.key === "Escape" && !toggle.hidden && !menu.hidden) {
      event.stopPropagation();
      setOpen(false);
      toggle.focus({ preventScroll: true });
    }
  });
  const dismiss = event => {
    if (!toggle.hidden && !menu.hidden && !menu.contains(event.target) && event.target !== toggle) setOpen(false);
  };
  document.addEventListener("pointerdown", dismiss);
  document.addEventListener("focusin", dismiss);
  let previousBarHeight = bar.offsetHeight;
  new ResizeObserver(() => {
    const height = bar.offsetHeight;
    document.documentElement.style.setProperty("--topbar-height", height + "px");
    // A delayed status can wrap the sticky bar just after a drill-through.
    // Only correct a newly covered heading that still holds focus.
    const target = document.activeElement;
    if (height > previousBarHeight && bar.querySelector("#quick-look-toggle[data-ql-back]") &&
        target?.matches("#forecast-models,#an-r1a,#an-r1b,#gg-r1a,#gg-r1b,#ds-channels")) {
      const top = target.getBoundingClientRect().top;
      if (top >= previousBarHeight - 1 && top < height + 8)
        window.scrollBy({top:top-height-10,behavior:"instant"});
    }
    previousBarHeight = height;
  }).observe(bar);

  // The forecast badge distinguishes an unread window, missing reset,
  // expired observation and failed request. A refresh removes its retry
  // button temporarily; retain the last settled state until the next result.
  const forecast = $("#model-forecast-panel");
  const forecastBadge = $("#model-forecast-badge");
  const alert = $("#reading-issues");
  const updateAlert = () => {
    const collector = $(".collector-link");
    const status = (globalThis.__tsI18n?.sourceText(forecastBadge) ?? forecastBadge.textContent).split(" · ")[0];
    const pending = forecast.ariaBusy === "true" || status === "读取中" || status === "刷新中";
    if (pending && !collector.hidden) return;
    const issue = forecastBadge.classList.contains("partial");
    if (!issue && !collector.hidden && document.activeElement === alert) collector.focus({ preventScroll: true });
    alert.hidden = !issue || collector.hidden;
    if (alert.hidden) return;
    const failed = status.includes("失败");
    const label = failed ? "容量读取失败" : status;
    alert.classList.toggle("failed", failed);
    if ((globalThis.__tsI18n?.sourceText(alert) ?? alert.textContent) !== label || !alert.hasAttribute("aria-label")) {
      // On a two-line phone header keep “官方窗口” and “重置时刻” intact.
      const split = label.match(/^(未读到|官读缺|等待|暂无|新窗)(.{2,4})$/u);
      if (split) alert.replaceChildren(split[1], document.createElement("wbr"), split[2]);
      else alert.textContent = label;
      alert.setAttribute("aria-label", "套餐额度 · " + label);
    }
  };
  const observer = new MutationObserver(updateAlert);
  observer.observe(forecast, { attributes: true, attributeFilter: ["aria-busy"] });
  observer.observe(forecastBadge, { childList: true });
  observer.observe(document.body, { attributes: true, attributeFilter: ["data-provider"] });
  updateAlert();

  function followDashboardLink(event) {
    const link = event.target.closest('a[href^="#"]');
    if (!link) return;
    event.preventDefault();
    event.stopPropagation();
    setOpen(false);
    const anchor = $(link.hash);
    if (!anchor) return;
    if (anchor.matches("details")) anchor.open = true;
    const card = anchor.closest(".card");
    if (card?.classList.contains("layout-hidden")) {
      void openSettings(card.dataset.cardId);
      return;
    }
    if (view === "full" && card?.dataset.displayTier === "advanced" && state.dashboardMode !== "advanced") {
      setDashboardMode("advanced", { persist: false });
      refreshLayoutMasonry();
    }
    // A single overview now contains several independently useful readings.
    // Jump to the requested one, not the top of its containing card.
    const diagnostic = link.id === "quota-collection"
      ? $('#diagnostic-list details[data-source="codex-app-server-quota"]') : null;
    if (diagnostic) diagnostic.open = true;
    const detail = diagnostic ? diagnostic.querySelector("summary")
      : link === alert ? forecast.querySelector("[data-retry-forecast]") || forecast
      : anchor.id === "forecast-models" ? $("#forecast-title")
      : anchor.matches("select, #claude-pools, #claude-recent-title, #claude-comparison") ? anchor : null;
    let section = diagnostic?.closest(".diagnostic-row") || detail || card || anchor;
    const target = detail || section.querySelector(".card-head h2, h2, summary") || section;
    if (!target.getClientRects().length) {
      const fallback = $("#t3-refresh");
      if (fallback.getClientRects().length) fallback.focus();
      return;
    }
    if (!target.matches("summary, select, button")) target.tabIndex = -1;
    // The menu has just closed; ResizeObserver runs after this click handler.
    if (narrow.matches) document.documentElement.style.setProperty("--topbar-height", bar.offsetHeight + "px");
    // Keep keyboard focus on retry without scrolling the explanation out of
    // view. On a short screen the button itself still takes priority.
    if (link === alert && card && forecast.dataset.emptyFailure === "true"
        && target.getBoundingClientRect().bottom - card.getBoundingClientRect().top + bar.offsetHeight + 10 <= window.innerHeight)
      section = card;
    target.focus({ preventScroll: true });
    section.scrollIntoView({ block: "start", behavior: "instant" });
  }
  bar.addEventListener("click", followDashboardLink);
  $("#quota-collection").addEventListener("click", followDashboardLink);
}

function monitorLayoutKey() {
  const available = window.screen || {};
  return [
    view,
    Number(available.availLeft || 0),
    Number(available.availTop || 0),
    Number(available.availWidth || window.innerWidth || 0),
    Number(available.availHeight || window.innerHeight || 0),
  ].join(":");
}

function legacyLayoutProfileForKey(profiles, stableKey) {
  const prefix = `${stableKey}:`;
  return Object.entries(profiles || {})
    .filter(([key]) => key.startsWith(prefix) && /^\d+$/.test(key.slice(prefix.length)))
    .sort((left, right) => {
      const leftUpdated = Date.parse(left[1]?.updatedAt) || 0;
      const rightUpdated = Date.parse(right[1]?.updatedAt) || 0;
      return rightUpdated - leftUpdated;
    })
    .map(([, profile]) => profile)[0] || null;
}

function activeLayout() {
  if (!state.settings) return null;
  const key = monitorLayoutKey();
  state.layoutProfileKey = key;
  const saved = state.settings.layoutProfiles?.[key]
    || legacyLayoutProfileForKey(state.settings.layoutProfiles, key);
  if (saved) return presentationLayout(saved);
  const cardOrder = state.settings.cardOrder || [];
  const cardSpans = state.settings.cardSpans || {};
  const hiddenCards = state.settings.hiddenCards || [];
  if (cardOrder.length === 0 && Object.keys(cardSpans).length === 0 && hiddenCards.length === 0) {
    return layoutPresets.balanced;
  }
  return presentationLayout({
    cardOrder,
    cardSpans,
    cardHeights: {},
    hiddenCards,
  });
}

function layoutMatches(preset) {
  const layout = activeLayout();
  if (!layout || !preset) return false;
  const order = layout.cardOrder || [];
  if (order.length !== preset.cardOrder.length
      || order.some((id, index) => id !== preset.cardOrder[index])) {
    return false;
  }
  return Object.entries(preset.cardSpans)
    .every(([id, span]) => layout.cardSpans?.[id] === span);
}

function layoutExactlyMatches(layout, preset) {
  if (
    !layout
    || !preset
    || (layout.hiddenCards || []).length !== 0
    || Object.keys(layout.cardHeights || {}).length !== 0
  ) return false;
  const order = layout.cardOrder || [];
  const expectedOrder = preset.cardOrder || [];
  if (
    order.length !== expectedOrder.length
    || order.some((id, index) => id !== expectedOrder[index])
  ) {
    return false;
  }
  const expectedSpans = Object.entries(preset.cardSpans || {});
  const actualSpanKeys = Object.keys(layout.cardSpans || {});
  return actualSpanKeys.length === expectedSpans.length
    && expectedSpans.every(([id, span]) => layout.cardSpans?.[id] === span);
}

function presentationLayout(layout) {
  // Match stock layouts before the first paint, whether read from cache or settings.
  // Server normalization appends the speed card to the earliest default.
  const normalizedLegacy = {
    cardOrder: [...legacyBalancedLayout.cardOrder, "speed"],
    cardSpans: { ...legacyBalancedLayout.cardSpans, speed: 12 },
  };
  const oldDefaults = [narrowPairLayout, forecastFirstLayout, serverDefaultLayout, previousBalancedLayout, legacyBalancedLayout, normalizedLegacy];
  return oldDefaults.some(preset => layoutExactlyMatches(layout, preset))
    ? layoutPresets.balanced
    : layout;
}

function updateLayoutPresetButtons() {
  $$("[data-layout-preset]").forEach(button => {
    const selected = layoutMatches(layoutPresets[button.dataset.layoutPreset]);
    button.classList.toggle("active", selected);
    button.setAttribute("aria-pressed", String(selected));
  });
}

function layoutMinimumSpan(cardId) {
  return layoutMinimumSpans[cardId] || 2;
}

function normalizeLayoutSpan(value, minimum = 2) {
  const requested = Number.isFinite(Number(value)) ? Number(value) : 12;
  const supported = layoutSupportedSpans.find(span => span >= requested) || 12;
  return layoutSupportedSpans.find(span => span >= Math.max(minimum, supported)) || 12;
}

function layoutCardSpan(card) {
  const matched = [...card.classList]
    .map(className => /^span-(\d+)$/.exec(className))
    .find(Boolean);
  return normalizeLayoutSpan(
    matched ? Number(matched[1]) : 12,
    layoutMinimumSpan(card.dataset.cardId),
  );
}

function setLayoutCardSpan(card, span, { animate = false } = {}) {
  [...card.classList]
    .filter(className => /^span-\d+$/.test(className))
    .forEach(className => card.classList.remove(className));
  card.classList.add(`span-${span}`);
  if (animate) {
    card.classList.remove("layout-auto-adjusted");
    requestAnimationFrame(() => card.classList.add("layout-auto-adjusted"));
    setTimeout(() => card.classList.remove("layout-auto-adjusted"), 450);
  }
}

function layoutMinimumHeight(cardId) {
  return layoutMinimumHeights[cardId] || 180;
}

function normalizeLayoutHeight(value, cardId) {
  const numeric = Number(value);
  if (!Number.isFinite(numeric) || numeric <= 0) return null;
  const minimum = layoutMinimumHeight(cardId);
  const snapped = minimum
    + Math.round((numeric - minimum) / layoutHeightStep) * layoutHeightStep;
  return Math.max(
    minimum,
    Math.min(layoutMaximumHeight, snapped),
  );
}

function layoutCardHeight(card) {
  return normalizeLayoutHeight(card.dataset.layoutHeight, card.dataset.cardId);
}

function setLayoutCardHeight(card, height, { animate = false } = {}) {
  const normalized = normalizeLayoutHeight(height, card.dataset.cardId);
  if (normalized === null) {
    delete card.dataset.layoutHeight;
    card.classList.remove("layout-height-fixed");
    card.style.removeProperty("--layout-card-height");
  } else {
    card.dataset.layoutHeight = String(normalized);
    card.classList.add("layout-height-fixed");
    card.style.setProperty("--layout-card-height", `${normalized}px`);
  }
  if (animate) {
    card.classList.remove("layout-auto-adjusted");
    requestAnimationFrame(() => card.classList.add("layout-auto-adjusted"));
    setTimeout(() => card.classList.remove("layout-auto-adjusted"), 450);
  }
  requestAnimationFrame(() => updateLayoutMasonryCard(card));
  return normalized;
}

function captureLayoutPositions() {
  return new Map(
    $$("#dashboard-grid > .card[data-card-id]")
      .filter(card => !card.classList.contains("layout-hidden"))
      .map(card => [card, card.getBoundingClientRect()]),
  );
}

function animateLayoutReflow(previousPositions) {
  if (!previousPositions?.size
      || document.documentElement.dataset.reduceMotion === "true"
      || matchMedia("(prefers-reduced-motion: reduce)").matches) return;
  requestAnimationFrame(() => {
    previousPositions.forEach((previous, card) => {
      if (!card.isConnected || card.classList.contains("layout-floating")) return;
      const next = card.getBoundingClientRect();
      const deltaX = previous.left - next.left;
      const deltaY = previous.top - next.top;
      if (Math.abs(deltaX) < 1 && Math.abs(deltaY) < 1) return;
      card.animate(
        [
          { transform: `translate(${deltaX}px, ${deltaY}px)` },
          { transform: "translate(0, 0)" },
        ],
        { duration: 170, easing: "cubic-bezier(.2,.8,.2,1)" },
      );
    });
  });
}

function updateLayoutMasonryCard(card) {
  const grid = $("#dashboard-grid");
  if (!grid || !card?.isConnected || card.parentElement !== grid) return;
  const style = getComputedStyle(grid);
  if (style.display === "none") return;
  if (style.display !== "grid") {
    card.style.removeProperty("grid-row-end");
    delete card.dataset.layoutRows;
    return;
  }
  const rowHeight = Number.parseFloat(style.gridAutoRows);
  const rowGap = Number.parseFloat(style.rowGap);
  if (!Number.isFinite(rowHeight) || rowHeight <= 0) return;
  const gap = Number.isFinite(rowGap) ? rowGap : 0;
  const height = card.getBoundingClientRect().height;
  const rows = Math.max(1, Math.ceil((height + gap) / (rowHeight + gap)));
  if (card.dataset.layoutRows === String(rows)) return;
  card.dataset.layoutRows = String(rows);
  card.style.gridRowEnd = `span ${rows}`;
}

// Restoring DOM focus during a forecast redraw happens before the grid
// consumes its new row spans. Keep the visible control in place across
// that layout batch, accounting for any scroll anchoring Chrome already did.
function forecastLayoutAnchor() {
  const active = document.activeElement;
  if (!active?.closest("#model-forecast-panel, #model-comparison")) return;
  const before = active.getBoundingClientRect();
  if (before.top >= window.innerHeight || before.bottom <= $(".topbar").getBoundingClientRect().bottom) return;
  return () => {
    if (active !== document.activeElement) return;
    const delta = active.getBoundingClientRect().top - before.top;
    if (Math.abs(delta) >= 1) window.scrollBy({ top: delta, behavior: "instant" });
  };
}

function refreshLayoutMasonry() {
  $$("#dashboard-grid > .card").forEach(updateLayoutMasonryCard);
  const preview = $("#dashboard-grid > .layout-drop-preview");
  if (preview) updateLayoutMasonryCard(preview);
}

function layoutUsesGridColumns() {
  const grid = $("#dashboard-grid");
  return Boolean(grid && getComputedStyle(grid).display === "grid");
}

function updateLayoutSizeControls(card = null) {
  const widthAdjustable = layoutUsesGridColumns();
  const cards = card ? [card] : $$(".card[data-card-id]");
  cards.forEach(item => {
    const span = layoutCardSpan(item);
    const minimum = layoutMinimumSpan(item.dataset.cardId);
    const height = layoutCardHeight(item);
    const widthLabel = item.querySelector(".layout-width-label");
    const heightLabel = item.querySelector(".layout-height-label");
    if (widthLabel) widthLabel.textContent = widthAdjustable ? `${span}/12` : "全宽";
    if (heightLabel) heightLabel.textContent = height === null ? "自动" : `${height}px`;
    const widthDecrease = item.querySelector('[data-layout-width="-1"]');
    const widthIncrease = item.querySelector('[data-layout-width="1"]');
    const heightDecrease = item.querySelector('[data-layout-height="-1"]');
    const heightIncrease = item.querySelector('[data-layout-height="1"]');
    const heightAuto = item.querySelector('[data-layout-height="auto"]');
    if (widthDecrease) widthDecrease.disabled = !widthAdjustable || span <= minimum;
    if (widthIncrease) widthIncrease.disabled = !widthAdjustable || span >= 12;
    if (heightDecrease) {
      heightDecrease.disabled = height !== null
        && height <= layoutMinimumHeight(item.dataset.cardId);
    }
    if (heightIncrease) heightIncrease.disabled = height !== null && height >= layoutMaximumHeight;
    if (heightAuto) heightAuto.disabled = height === null;
  });
}

function autoArrangeLayout({
  preferredId = null,
  persist = false,
  announce = true,
  animate = true,
} = {}) {
  if (view !== "full") return 0;
  const cards = $$("#dashboard-grid > .card[data-card-id]").filter(card =>
    !card.classList.contains("layout-hidden")
    && getComputedStyle(card).display !== "none");
  refreshLayoutMasonry();
  if (animate) cards.forEach(card => {
    card.classList.remove("layout-auto-adjusted");
    requestAnimationFrame(() => card.classList.add("layout-auto-adjusted"));
    setTimeout(() => card.classList.remove("layout-auto-adjusted"), 450);
  });
  updateLayoutSizeControls();
  if (announce) {
    const status = $("#layout-edit-status");
    if (status) status.textContent = preferredId
      ? "已按当前宽高重新排布；其他卡片尺寸保持不变。"
      : "已按当前宽高紧凑填空；没有放大或缩小任何卡片。";
  }
  if (persist) persistLayout();
  return cards.length;
}

function scheduleLayoutAutoArrange() {
  clearTimeout(state.layoutAutoArrangeTimer);
  state.layoutAutoArrangeTimer = setTimeout(() => {
    state.layoutAutoArrangeTimer = null;
    if (!state.settings || view !== "full") return;
    autoArrangeLayout({ announce: false, animate: false });
  }, 0);
}

function placeCards(layout) {
  const grid = $("#dashboard-grid");
  grid.classList?.toggle("glance-layout", layoutExactlyMatches(layout, layoutPresets.balanced));
  // Reattaching an unchanged focused card on resize loses its anchor and scroll position.
  let anchor = grid.firstElementChild;
  normalizeLayoutCardOrder(layout.cardOrder).forEach(id => {
    const card = grid.querySelector(`[data-card-id="${CSS.escape(id)}"]`);
    if (!card) return;
    if (card !== anchor) grid.insertBefore(card, anchor);
    else anchor = card.nextElementSibling;
  });
  const hidden = new Set(layout.hiddenCards || []);
  $$(".card[data-card-id]").forEach(card => {
    const savedSpan = layout.cardSpans?.[card.dataset.cardId];
    if (Number.isInteger(savedSpan)) {
      setLayoutCardSpan(
        card,
        normalizeLayoutSpan(savedSpan, layoutMinimumSpan(card.dataset.cardId)),
      );
    }
    setLayoutCardHeight(card, layout.cardHeights?.[card.dataset.cardId]);
    card.classList.toggle("layout-hidden", hidden.has(card.dataset.cardId));
  });
  return hidden;
}

function applySavedLayout() {
  if (!state.settings) return;
  const layout = activeLayout();
  if (!layout) return;
  const previousAdvancedVisibility = advancedAnalyticsVisibleCards();
  const previousQuotaVisibility = advancedAnalyticsCardIsVisible("quota-history");
  const previousSpeedVisibility = dashboardCardIsVisible("speed");
  const hidden = placeCards(layout);
  const nextAdvancedVisibility = advancedAnalyticsVisibleCards();
  const nextQuotaVisibility = advancedAnalyticsCardIsVisible("quota-history");
  if (
    previousAdvancedVisibility.flow !== nextAdvancedVisibility.flow
    || previousAdvancedVisibility.runway !== nextAdvancedVisibility.runway
    || previousQuotaVisibility !== nextQuotaVisibility
  ) {
    advancedAnalyticsScheduleRefresh();
    if (
      (!previousAdvancedVisibility.flow && nextAdvancedVisibility.flow)
      || (!previousAdvancedVisibility.runway && nextAdvancedVisibility.runway)
    ) {
      void refreshAdvancedAnalytics();
    }
    if (!previousQuotaVisibility && nextQuotaVisibility) {
      void refreshQuotaHistory();
    }
  }
  if (!previousSpeedVisibility && dashboardCardIsVisible("speed")) {
    void refreshSpeed({ force: true });
  }
  renderCardVisibilitySettings(hidden);
  updateLayoutSizeControls();
  const status = $("#layout-transfer-status");
  if (status) status.textContent = `当前显示器档案：${state.layoutProfileKey}`;
  updateLayoutPresetButtons();
  scheduleLayoutAutoArrange();
}

function normalizeLayoutCardOrder(savedOrder) {
  const defaultOrder = layoutPresets.balanced.cardOrder;
  const known = new Set(defaultOrder);
  const result = [];
  for (const id of savedOrder || []) {
    if (known.has(id) && !result.includes(id)) result.push(id);
  }
  for (const id of defaultOrder) {
    if (result.includes(id)) continue;
    const defaultIndex = defaultOrder.indexOf(id);
    let inserted = false;
    for (let index = defaultIndex - 1; index >= 0; index--) {
      const anchor = result.indexOf(defaultOrder[index]);
      if (anchor >= 0) {
        result.splice(anchor + 1, 0, id);
        inserted = true;
        break;
      }
    }
    if (!inserted) result.push(id);
  }
  return result;
}

function currentLayout(hiddenCards = null) {
  const spans = {};
  const heights = {};
  $$(".card[data-card-id]").forEach(card => {
    const match = [...card.classList]
      .map(className => /^span-(\d+)$/.exec(className))
      .find(Boolean);
    if (match) spans[card.dataset.cardId] = Number(match[1]);
    const height = layoutCardHeight(card);
    if (height !== null) heights[card.dataset.cardId] = height;
  });
  return {
    cardOrder: $$(".card[data-card-id]").map(card => card.dataset.cardId),
    cardSpans: spans,
    cardHeights: heights,
    hiddenCards: hiddenCards
      ? [...hiddenCards]
      : $$(".card[data-card-id].layout-hidden").map(card => card.dataset.cardId),
  };
}

function renderCardVisibilitySettings(hiddenCards = null) {
  const container = $("#card-visibility-settings");
  if (!container) return;
  const hidden = hiddenCards || new Set(activeLayout()?.hiddenCards || []);
  if (container.childElementCount) {
    for (const input of container.querySelectorAll("[data-card-visibility]")) {
      input.checked = !hidden.has(input.dataset.cardVisibility);
    }
    return;
  }
  container.innerHTML = Object.entries(cardLabels).map(([id, label]) => `
    <label>
      <input type="checkbox" data-card-visibility="${escapeHtml(id)}"
        ${hidden.has(id) ? "" : "checked"}>
      <span>${escapeHtml(label)}</span>
    </label>`).join("");
}

async function persistLayoutValue(layout) {
  if (!state.settings) throw new Error("设置尚未加载");
  const key = monitorLayoutKey();
  const profile = {
    schemaVersion: 2,
    cardOrder: [...(layout.cardOrder || [])],
    cardSpans: { ...(layout.cardSpans || {}) },
    cardHeights: { ...(layout.cardHeights || {}) },
    hiddenCards: [...(layout.hiddenCards || [])],
    updatedAt: new Date().toISOString(),
  };
  const layoutProfiles = { ...(state.settings.layoutProfiles || {}) };
  const legacyPrefix = `${key}:`;
  Object.keys(layoutProfiles)
    .filter(candidate => candidate.startsWith(legacyPrefix)
      && /^\d+$/.test(candidate.slice(legacyPrefix.length)))
    .forEach(candidate => delete layoutProfiles[candidate]);
  layoutProfiles[key] = profile;
  return persistSettings({
    cardOrder: [...profile.cardOrder],
    cardSpans: { ...profile.cardSpans },
    hiddenCards: [...profile.hiddenCards],
    layoutProfiles,
  });
}

function persistLayout() {
  const layout = currentLayout();
  $("#dashboard-grid").classList.toggle("glance-layout", layoutExactlyMatches(layout, layoutPresets.balanced));
  void persistLayoutValue(layout).catch(error => {
    setHealth("degraded", "布局保存失败");
    $("#freshness").textContent = error.message;
  });
}

function setLayoutEditing(enabled) {
  const active = view === "full" && enabled === true;
  if (!active) state.layoutInteractionCancel?.();
  state.layoutEditing = active;
  document.body.classList.toggle("layout-editing", active);
  const grid = $("#dashboard-grid");
  grid?.classList.toggle("layout-editing", active);
  $$(".card[data-card-id]").forEach(card => {
    card.draggable = false;
    card.classList.remove("dragging", "layout-floating", "layout-resizing");
  });
  $$(".layout-drag-handle").forEach(handle => {
    handle.draggable = false;
    handle.tabIndex = active ? 0 : -1;
  });
  $$(".layout-resize-handle").forEach(handle => {
    handle.tabIndex = active ? 0 : -1;
  });
  $$(".size-button").forEach(button => {
    button.tabIndex = active ? 0 : -1;
  });
  const autoPack = $("#layout-auto-pack");
  if (autoPack) autoPack.tabIndex = view === "full" ? 0 : -1;
  updateLayoutSizeControls();
  const toggle = $("#layout-edit-toggle");
  if (toggle) {
    toggle.classList.toggle("active", active);
    toggle.setAttribute("aria-pressed", String(active));
    toggle.textContent = active ? "完成布局" : "布局 DIY";
  }
  const status = $("#layout-edit-status");
  if (status) {
    status.textContent = active
      ? layoutUsesGridColumns()
        ? "拖动“移动”可实时预览落位；右下角可同时调宽高；每张卡片的尺寸互不篡改。"
        : "窄屏卡片固定全宽；拖动可实时预览顺序，右下角只调整高度。"
      : "布局浏览模式；卡片不会被拖动。";
  }
  refreshLayoutMasonry();
}

function installLayoutEditing() {
  const grid = $("#dashboard-grid");
  if (grid.dataset.layoutEditing === "installed") return;
  grid.dataset.layoutEditing = "installed";
  const cards = $$(".card[data-card-id]");
  cards.forEach(card => {
    card.draggable = false;
    let content = card.querySelector(":scope > .layout-card-content");
    if (!content) {
      content = document.createElement("div");
      content.className = "layout-card-content";
      while (card.firstChild) content.append(card.firstChild);
      card.append(content);
    }
    const previousScrollRegion = card.querySelector(".layout-card-scroll-region");
    previousScrollRegion?.classList.remove("layout-card-scroll-region");
    const scrollSelector = layoutScrollRegionSelectors[card.dataset.cardId];
    const scrollRegion = scrollSelector ? card.querySelector(scrollSelector) : null;
    scrollRegion?.classList.add("layout-card-scroll-region");
    card.classList.toggle("layout-scroll-managed", Boolean(scrollRegion));
  });
  if (view !== "full") {
    setLayoutEditing(false);
    applySavedLayout();
    return;
  }
  $$(".card[data-card-id]").forEach(card => {
    const head = card.querySelector(".card-head");
    if (!head) return;
    let tools = head.querySelector(".card-tools");
    if (!tools) {
      tools = document.createElement("div");
      tools.className = "card-tools";
      [...head.children].slice(1).forEach(child => tools.append(child));
      head.append(tools);
    }
    if (!tools.querySelector(".layout-drag-handle")) {
      const handle = document.createElement("button");
      handle.className = "layout-drag-handle";
      handle.type = "button";
      handle.title = "拖动卡片；移动时会实时显示落位";
      handle.setAttribute("aria-label", `拖动${cardLabels[card.dataset.cardId] || "卡片"}`);
      handle.textContent = "⠿ 移动";
      tools.append(handle);
    }
    if (!tools.querySelector(".layout-size-controls")) {
      const controls = document.createElement("span");
      controls.className = "layout-size-controls";
      controls.setAttribute("role", "group");
      controls.setAttribute(
        "aria-label",
        `调整${cardLabels[card.dataset.cardId] || "卡片"}宽度和高度`,
      );
      controls.innerHTML = `
        <span class="layout-axis-label" aria-hidden="true">宽</span>
        <button class="size-button" type="button" data-layout-width="-1"
          title="缩小宽度" aria-label="缩小卡片宽度">−</button>
        <span class="layout-width-label" aria-hidden="true">${layoutCardSpan(card)}/12</span>
        <button class="size-button" type="button" data-layout-width="1"
          title="放大宽度" aria-label="放大卡片宽度">+</button>
        <span class="layout-axis-divider" aria-hidden="true"></span>
        <span class="layout-axis-label" aria-hidden="true">高</span>
        <button class="size-button" type="button" data-layout-height="-1"
          title="降低高度" aria-label="降低卡片高度">−</button>
        <span class="layout-height-label" aria-hidden="true">自动</span>
        <button class="size-button" type="button" data-layout-height="1"
          title="增加高度" aria-label="增加卡片高度">+</button>
        <button class="size-button layout-height-auto" type="button" data-layout-height="auto"
          title="恢复自动高度" aria-label="恢复卡片自动高度">自</button>`;
      tools.append(controls);
    }
    if (!card.querySelector(":scope > .layout-resize-handle")) {
      const resizeHandle = document.createElement("button");
      resizeHandle.className = "layout-resize-handle";
      resizeHandle.type = "button";
      resizeHandle.title = "拖动以同时调整宽度和高度";
      resizeHandle.setAttribute(
        "aria-label",
        `拖动调整${cardLabels[card.dataset.cardId] || "卡片"}宽度和高度`,
      );
      resizeHandle.textContent = "↘";
      card.append(resizeHandle);
    }
  });
  if ("ResizeObserver" in window && !state.layoutResizeObserver) {
    state.layoutResizeObserver = new ResizeObserver(entries => {
      entries.forEach(entry => state.layoutResizePendingCards.add(entry.target));
      if (state.layoutResizeFrame !== null) return;
      state.layoutResizeFrame = requestAnimationFrame(() => {
        state.layoutResizeFrame = null;
        const pendingCards = [...state.layoutResizePendingCards];
        state.layoutResizePendingCards.clear();
        const keepFocusPosition = forecastLayoutAnchor();
        pendingCards.forEach(updateLayoutMasonryCard);
        // A cached series does not need new points on resize, but its
        // time labels must follow the available width, including DIY spans.
        const plot = state.historyPlot;
        if (plot && pendingCards.some(card => card.id === "realtime") && $("#history-axis").clientWidth) {
          renderHistoryAxis(plot.start, plot.end, plot.viewHours, plot.scale);
        }
        keepFocusPosition?.();
      });
    });
    cards.forEach(card => state.layoutResizeObserver.observe(card));
    state.layoutResizeObserver.observe($("#capacity-details"));
    state.layoutResizeObserver.observe($("#ledger-change"));
  }
  setLayoutEditing(false);
  applySavedLayout();
  let interaction = null;
  let resizeFrame = null;
  let applyResize = null;

  const removeFloatingStyles = card => {
    ["left", "top", "width", "height"].forEach(property => card.style.removeProperty(property));
    card.classList.remove("dragging", "layout-floating", "layout-resizing");
  };

  const finishInteraction = (commit = true, finalPointer = null) => {
    if (!interaction) return;
    const current = interaction;
    if (resizeFrame !== null) {
      cancelAnimationFrame(resizeFrame);
      resizeFrame = null;
    }
    if (commit && current.type === "resize" && applyResize) {
      applyResize(current, finalPointer || current.pendingEvent);
    }
    interaction = null;
    if (current.captureTarget?.hasPointerCapture?.(current.pointerId)) {
      current.captureTarget.releasePointerCapture(current.pointerId);
    }
    document.body.classList.remove("layout-interacting");
    if (current.type === "drag-pending") return;
    const before = captureLayoutPositions();
    if (current.type === "drag") {
      if (commit) grid.insertBefore(current.card, current.placeholder);
      else if (current.originalNext?.parentElement === grid) {
        grid.insertBefore(current.card, current.originalNext);
      } else grid.append(current.card);
      current.placeholder.remove();
      removeFloatingStyles(current.card);
      updateLayoutMasonryCard(current.card);
      animateLayoutReflow(before);
      const label = cardLabels[current.card.dataset.cardId] || "卡片";
      $("#layout-edit-status").textContent = commit
        ? `已移动“${label}”；预览位置已应用，所有卡片宽高保持原值。`
        : `已取消移动“${label}”。`;
    } else if (current.type === "resize") {
      if (!commit) {
        setLayoutCardSpan(current.card, current.originalSpan);
        setLayoutCardHeight(current.card, current.originalHeight);
      }
      current.indicator.remove();
      current.card.classList.remove("layout-resizing");
      refreshLayoutMasonry();
      animateLayoutReflow(before);
      updateLayoutSizeControls(current.card);
      const label = cardLabels[current.card.dataset.cardId] || "卡片";
      const height = layoutCardHeight(current.card);
      $("#layout-edit-status").textContent = commit
        ? `已调整“${label}”：宽 ${layoutUsesGridColumns() ? `${layoutCardSpan(current.card)}/12` : "窄屏全宽"}，高 ${height ?? "自动"}${height ? "px" : ""}；其他卡片尺寸未改变。`
        : `已取消调整“${label}”。`;
    }
    if (commit) persistLayout();
  };
  state.layoutInteractionCancel = () => finishInteraction(false);

  const activateDrag = event => {
    const pending = interaction;
    if (!pending || pending.type !== "drag-pending") return;
    const card = pending.card;
    const rect = card.getBoundingClientRect();
    const placeholder = document.createElement("div");
    placeholder.className = `layout-drop-preview span-${layoutCardSpan(card)}`;
    placeholder.setAttribute("aria-hidden", "true");
    placeholder.style.height = `${rect.height}px`;
    const label = document.createElement("span");
    label.textContent = `放置“${cardLabels[card.dataset.cardId] || "卡片"}”`;
    placeholder.append(label);
    grid.insertBefore(placeholder, card);
    const originalNext = card.nextSibling;
    card.classList.add("dragging", "layout-floating");
    card.style.left = `${rect.left}px`;
    card.style.top = `${rect.top}px`;
    card.style.width = `${rect.width}px`;
    card.style.height = `${rect.height}px`;
    document.body.append(card);
    document.body.classList.add("layout-interacting");
    updateLayoutMasonryCard(placeholder);
    interaction = {
      ...pending,
      type: "drag",
      placeholder,
      originalNext,
      offsetX: pending.startX - rect.left,
      offsetY: pending.startY - rect.top,
      lastPlacement: null,
    };
    $("#layout-edit-status").textContent = "正在移动：虚线区域是最终落位，周边卡片会实时避让。";
    moveDrag(event);
  };

  const moveDrag = event => {
    if (!interaction || interaction.type !== "drag") return;
    const current = interaction;
    current.card.style.left = `${event.clientX - current.offsetX}px`;
    current.card.style.top = `${event.clientY - current.offsetY}px`;
    const hovered = document.elementFromPoint(event.clientX, event.clientY)
      ?.closest("#dashboard-grid > .card[data-card-id]");
    if (hovered) {
      const rect = hovered.getBoundingClientRect();
      const middleY = rect.top + rect.height / 2;
      const withinHorizontalBand = Math.abs(event.clientY - middleY) <= rect.height / 4;
      const beforeTarget = withinHorizontalBand
        ? event.clientX < rect.left + rect.width / 2
        : event.clientY < middleY;
      const placement = `${hovered.dataset.cardId}:${beforeTarget ? "before" : "after"}`;
      if (placement !== current.lastPlacement) {
        const alreadyPlaced = beforeTarget
          ? current.placeholder.nextSibling === hovered
          : hovered.nextSibling === current.placeholder;
        if (!alreadyPlaced) {
          const positions = captureLayoutPositions();
          grid.insertBefore(current.placeholder, beforeTarget ? hovered : hovered.nextSibling);
          updateLayoutMasonryCard(current.placeholder);
          animateLayoutReflow(positions);
        }
        current.lastPlacement = placement;
      }
    } else {
      const gridRect = grid.getBoundingClientRect();
      if (event.clientY > gridRect.bottom - 24 && grid.lastElementChild !== current.placeholder) {
        const positions = captureLayoutPositions();
        grid.append(current.placeholder);
        updateLayoutMasonryCard(current.placeholder);
        animateLayoutReflow(positions);
        current.lastPlacement = "end";
      }
    }
    if (event.clientY < 56) window.scrollBy(0, -14);
    else if (event.clientY > window.innerHeight - 56) window.scrollBy(0, 14);
  };

  applyResize = (current, pointer) => {
    if (!pointer) return;
    const deltaX = pointer.clientX - current.startX;
    const deltaY = pointer.clientY - current.startY;
    const gridStyle = getComputedStyle(grid);
    let nextSpan = current.originalSpan;
    if (gridStyle.display === "grid") {
      const gap = Number.parseFloat(gridStyle.columnGap) || 0;
      const unit = (grid.clientWidth - gap * 11) / 12 + gap;
      nextSpan = Math.max(
        layoutMinimumSpan(current.card.dataset.cardId),
        Math.min(12, Math.round((current.startWidth + deltaX + gap) / unit)),
      );
    }
    const nextHeight = Math.abs(deltaY) < layoutHeightStep / 2
      ? current.originalHeight
      : normalizeLayoutHeight(current.startHeight + deltaY, current.card.dataset.cardId);
    if (layoutCardSpan(current.card) === nextSpan
        && layoutCardHeight(current.card) === nextHeight) return;
    const positions = captureLayoutPositions();
    setLayoutCardSpan(current.card, nextSpan);
    setLayoutCardHeight(current.card, nextHeight);
    refreshLayoutMasonry();
    animateLayoutReflow(positions);
    updateLayoutSizeControls(current.card);
    current.indicator.textContent = `宽 ${nextSpan}/12 · 高 ${nextHeight ?? "自动"}${nextHeight ? "px" : ""}`;
  };

  const moveResize = event => {
    if (!interaction || interaction.type !== "resize") return;
    const current = interaction;
    current.pendingEvent = event;
    if (resizeFrame !== null) return;
    resizeFrame = requestAnimationFrame(() => {
      resizeFrame = null;
      if (!interaction || interaction !== current) return;
      applyResize(current, current.pendingEvent);
    });
  };

  grid.addEventListener("pointerdown", event => {
    if (!state.layoutEditing || event.button !== 0) return;
    const dragHandle = event.target.closest(".layout-drag-handle");
    const resizeHandle = event.target.closest(".layout-resize-handle");
    if (!dragHandle && !resizeHandle) return;
    const card = event.target.closest(".card[data-card-id]");
    if (!card) return;
    event.preventDefault();
    const captureTarget = resizeHandle || dragHandle;
    captureTarget.setPointerCapture?.(event.pointerId);
    if (resizeHandle) {
      const rect = card.getBoundingClientRect();
      const indicator = document.createElement("span");
      indicator.className = "layout-resize-indicator";
      indicator.textContent = `宽 ${layoutCardSpan(card)}/12 · 高 ${layoutCardHeight(card) ?? "自动"}`;
      card.append(indicator);
      card.classList.add("layout-resizing");
      document.body.classList.add("layout-interacting");
      interaction = {
        type: "resize",
        pointerId: event.pointerId,
        card,
        startX: event.clientX,
        startY: event.clientY,
        startWidth: rect.width,
        startHeight: rect.height,
        originalSpan: layoutCardSpan(card),
        originalHeight: layoutCardHeight(card),
        captureTarget,
        indicator,
      };
      $("#layout-edit-status").textContent = layoutUsesGridColumns()
        ? "正在调整：向左/右改变宽度，向上/下改变高度。"
        : "正在调整：窄屏保持全宽，向上/下改变高度。";
      return;
    }
    interaction = {
      type: "drag-pending",
      pointerId: event.pointerId,
      card,
      startX: event.clientX,
      startY: event.clientY,
      captureTarget,
    };
  });

  window.addEventListener("pointermove", event => {
    if (!interaction || event.pointerId !== interaction.pointerId) return;
    if (interaction.type === "drag-pending") {
      if (Math.hypot(event.clientX - interaction.startX, event.clientY - interaction.startY) < 5) return;
      activateDrag(event);
    } else if (interaction.type === "drag") moveDrag(event);
    else if (interaction.type === "resize") moveResize(event);
  });
  window.addEventListener("pointerup", event => {
    if (!interaction || event.pointerId !== interaction.pointerId) return;
    finishInteraction(true, event);
  });
  window.addEventListener("pointercancel", event => {
    if (!interaction || event.pointerId !== interaction.pointerId) return;
    finishInteraction(false);
  });

  grid.addEventListener("click", event => {
    const button = event.target.closest("[data-layout-width], [data-layout-height]");
    if (!button) return;
    event.stopPropagation();
    if (!state.layoutEditing) return;
    const card = button.closest(".card");
    if (!card) return;
    const positions = captureLayoutPositions();
    let detail = "";
    if (button.dataset.layoutWidth) {
      const current = layoutCardSpan(card);
      const currentIndex = layoutSupportedSpans.indexOf(current);
      const direction = Number(button.dataset.layoutWidth) < 0 ? -1 : 1;
      const minimum = layoutMinimumSpan(card.dataset.cardId);
      let nextIndex = Math.max(0, Math.min(
        layoutSupportedSpans.length - 1,
        currentIndex + direction,
      ));
      while (layoutSupportedSpans[nextIndex] < minimum && nextIndex > 0) nextIndex--;
      const next = layoutSupportedSpans[nextIndex];
      if (!next || next === current) return;
      setLayoutCardSpan(card, next, { animate: true });
      detail = `宽 ${next}/12`;
    } else if (button.dataset.layoutHeight === "auto") {
      if (layoutCardHeight(card) === null) return;
      setLayoutCardHeight(card, null, { animate: true });
      detail = "高度自动";
    } else {
      const direction = Number(button.dataset.layoutHeight) < 0 ? -1 : 1;
      const current = layoutCardHeight(card);
      const measured = card.getBoundingClientRect().height;
      const base = current ?? Math.round(measured / layoutHeightStep) * layoutHeightStep;
      const next = normalizeLayoutHeight(base + direction * layoutHeightStep, card.dataset.cardId);
      if (next === current) return;
      setLayoutCardHeight(card, next, { animate: true });
      detail = `高 ${next}px`;
    }
    refreshLayoutMasonry();
    animateLayoutReflow(positions);
    updateLayoutSizeControls(card);
    const status = $("#layout-edit-status");
    if (status) {
      const label = cardLabels[card.dataset.cardId] || "卡片";
      status.textContent = `已将“${label}”调整为${detail}；其他卡片宽高没有变化。`;
    }
    persistLayout();
  });
  grid.addEventListener("keydown", event => {
    if (!state.layoutEditing) return;
    const resizeHandle = event.target.closest(".layout-resize-handle");
    const dragHandle = event.target.closest(".layout-drag-handle");
    if (resizeHandle) {
      const card = resizeHandle.closest(".card");
      const selector = {
        ArrowLeft: '[data-layout-width="-1"]',
        ArrowRight: '[data-layout-width="1"]',
        ArrowUp: '[data-layout-height="-1"]',
        ArrowDown: '[data-layout-height="1"]',
        Home: '[data-layout-height="auto"]',
      }[event.key];
      if (!selector) return;
      event.preventDefault();
      card.querySelector(selector)?.click();
      return;
    }
    if (!dragHandle || !["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown"].includes(event.key)) return;
    const card = dragHandle.closest(".card");
    const visible = $$("#dashboard-grid > .card[data-card-id]")
      .filter(item => !item.classList.contains("layout-hidden"));
    const index = visible.indexOf(card);
    const direction = ["ArrowLeft", "ArrowUp"].includes(event.key) ? -1 : 1;
    const target = visible[index + direction];
    if (!target) return;
    event.preventDefault();
    const positions = captureLayoutPositions();
    grid.insertBefore(card, direction < 0 ? target : target.nextSibling);
    refreshLayoutMasonry();
    animateLayoutReflow(positions);
    persistLayout();
    $("#layout-edit-status").textContent = `已用键盘移动“${cardLabels[card.dataset.cardId] || "卡片"}”。`;
  });
  $("#layout-auto-pack")?.addEventListener("click", () => {
    autoArrangeLayout({ persist: true, announce: true });
  });
  $("#layout-edit-toggle")?.addEventListener("click", () => {
    setLayoutEditing(!state.layoutEditing);
  });
  document.addEventListener("keydown", event => {
    if (event.key === "Escape" && state.layoutEditing && !$("#settings-dialog").open) {
      if (interaction) {
        finishInteraction(false);
        return;
      }
      setLayoutEditing(false);
      $("#layout-edit-toggle")?.focus();
    }
  });
}

$("#session-table").closest("table").querySelector("thead").addEventListener("click", event => {
  const button = event.target.closest("[data-session-sort]");
  if (!button) return;
  const key = button.dataset.sessionSort;
  if (!state.sessionSortExplicit || state.sessionSort.key !== key) {
    state.sessionSort = { key, direction: "asc" };
    state.sessionSortExplicit = true;
  } else if (state.sessionSort.direction === "asc") {
    state.sessionSort = { key, direction: "desc" };
  } else {
    state.sessionSort = { key: "lastEventAt", direction: "desc" };
    state.sessionSortExplicit = false;
  }
  void refreshSessionCatalog({ resetOffset: true, optimisticSort: true });
});

$("#usage-summary-strip").addEventListener("click", event => {
  const button = event.target.closest("[data-accounting-mode]");
  if (!button) return;
  const requested = button.dataset.accountingMode;
  if (!["exact", "inclusive"].includes(requested)) return;
  state.accountingMode = requested;
  state.historyPlot = null;
  saveDashboardViewPreferences();
  renderAccountingMode();
  renderHistory(state.historySeries);
});
renderAccountingMode();

$("#history-backfill-now").addEventListener("click", async event => {
  const button = event.currentTarget;
  if (state.backfillRequestInFlight
      || state.backfill?.manualAvailable === false) {
    return;
  }
  state.backfillRequestInFlight = true;
  syncHistoryBackfillAction();
  try {
    const result = await api("/api/v1/history/backfill/run", { method: "POST" });
    const labels = {
      progress: "已回填一批",
      complete: "本批扫描完成",
      no_eligible_files: "本批暂无符合条件文件",
      waiting_for_idle: "等待空闲",
      disabled: "回填未启用",
      Progress: "已回填一批",
      Complete: "本批扫描完成",
      NoEligibleFiles: "本批暂无符合条件文件",
      WaitingForIdle: "等待空闲",
      Disabled: "回填未启用",
      0: "回填未启用",
      1: "等待空闲",
      2: "本批暂无符合条件文件",
      3: "已回填一批",
      4: "本批扫描完成",
    };
    button.textContent = labels[result?.status] || "本批已完成";
    await refresh({ deferAuxiliary: true });
    await Promise.all([
      refreshAuxiliary({ force: true }),
      refreshAdvancedAnalytics(),
      refreshQuotaHistory(),
    ]);
    acknowledgeTelemetrySliceRefreshes();
  } catch (error) {
    button.textContent = "回填失败";
    button.title = String(error.message || error);
  } finally {
    setTimeout(() => {
      state.backfillRequestInFlight = false;
      syncHistoryBackfillAction();
    }, 2500);
  }
});

$("#session-filter-form").addEventListener("submit", event => {
  event.preventDefault();
  state.sessionFilter = $("#session-filter-input").value.trim();
  void refreshSessionCatalog({ resetOffset: true });
});

$("#session-filter-clear").addEventListener("click", () => {
  state.sessionFilter = "";
  $("#session-filter-input").value = "";
  $("#session-filter-input").focus();
  void refreshSessionCatalog({ resetOffset: true });
});

$("#session-page-size").addEventListener("change", event => {
  const requested = Number(event.currentTarget.value);
  state.sessionLimit = [25, 50, 100].includes(requested) ? requested : 50;
  saveDashboardViewPreferences();
  void refreshSessionCatalog({ resetOffset: true });
});

$("#session-page-prev").addEventListener("click", () => {
  if (state.sessionCatalogLoading || state.sessionOffset <= 0) return;
  state.sessionOffset = Math.max(0, state.sessionOffset - state.sessionLimit);
  void refreshSessionCatalog();
});

$("#session-page-next").addEventListener("click", () => {
  if (state.sessionCatalogLoading) return;
  const total = state.sessionCatalog?.total || 0;
  if (state.sessionOffset + state.sessionLimit >= total) return;
  state.sessionOffset += state.sessionLimit;
  void refreshSessionCatalog();
});

$(".history-range-switcher").addEventListener("click", event => {
  const button = event.target.closest("[data-history-range]");
  if (!button) return;
  const key = button.dataset.historyRange;
  if (!historyRanges[key] || key === state.historyRangeKey) return;
  state.historyRangeKey = key;
  state.historyRangeExplicit = true;
  saveDashboardViewPreferences();
  void refreshSelectedHistory();
});

$("#history-custom-range").addEventListener("submit", event => {
  event.preventDefault();
  state.historyCustomFrom = $("#history-custom-from").value;
  state.historyCustomTo = $("#history-custom-to").value;
  state.historyRangeExplicit = true;
  saveDashboardViewPreferences();
  void refreshSelectedHistory();
});

const historySvg = $("#history-chart svg");
historySvg.addEventListener("pointermove", showHistoryHover);
historySvg.addEventListener("pointerdown", showHistoryHover);
// A touch or pen tap keeps its reading after the finger lifts; only a mouse
// leaving an unfocused chart hides it. Vertical swipes still scroll the page
// (touch-action: pan-y in the chart CSS).
historySvg.addEventListener("pointerleave", event => {
  if (event.pointerType === "mouse" && document.activeElement !== $("#history-chart")) {
    clearHistoryHover();
  }
});

// Bucket-by-bucket reading for keyboard users: arrows step one point,
// PageUp/PageDown ten, Home/End jump to the ends, Escape hides the reading.
// Focus shows the remembered point or the latest point that has a reading.
function bindHistoryKeys(chart, getPoints, show, clear, { getSelectedTime, latest } = {}) {
  let current;
  const selectedTime = () => (getSelectedTime ? getSelectedTime() : current);
  chart.addEventListener("keydown", event => {
    const points = getPoints();
    if (!points?.length || !["ArrowLeft","ArrowRight","Home","End","PageUp","PageDown","Escape"].includes(event.key)) return;
    event.preventDefault();
    if (event.key === "Escape") { current = null; clear(); return; }
    const index = points.findIndex(p => p.time === selectedTime());
    const from = index < 0 ? points.length - 1 : index;
    const next = event.key === "Home" ? 0 : event.key === "End" ? points.length - 1
      : event.key === "PageUp" ? Math.max(0, from - 10)
        : event.key === "PageDown" ? Math.min(points.length - 1, from + 10)
          : event.key === "ArrowRight" ? (index < 0 ? from : Math.min(index + 1, points.length - 1))
            : index < 0 ? from : Math.max(0, index - 1);
    current = points[next].time;
    show(points[next]);
  });
  chart.addEventListener("focus", () => {
    const points = getPoints();
    if (!points?.length) return;
    const remembered = points.find(p => p.time === selectedTime());
    const point = remembered || (latest ? latest(points) : null) || points.at(-1);
    current = point.time;
    show(point);
  });
  chart.addEventListener("blur", () => { current = null; clear(); });
}
const latestReadablePoint = points =>
  [...points].reverse().find(point => !tokenFlowBreaksContinuity(point)) || points.at(-1);
bindHistoryKeys($("#history-chart"), () => state.historyPlot?.points,
  point => showHistoryHover({ point, pinned: true }), clearHistoryHover,
  { getSelectedTime: () => state.historySelection?.time, latest: latestReadablePoint });
bindHistoryKeys($("#quota-history-chart"), () => state.quotaHistoryPlot, showQuotaHistoryPoint, clearQuotaHistoryHover,
  { getSelectedTime: () => state.quotaHistoryHover?.time });
function bindChartDisclosureFocus(tooltip, clear) {
  const caption = tooltip?.previousElementSibling;
  if (!caption) return;
  caption.querySelector?.("summary")?.addEventListener("focus", () => {
    if (!tooltip.hidden) clear();
  });
  caption.addEventListener("toggle", () => {
    if (!tooltip.hidden) setPlotReadout(tooltip, true);
  });
}
bindChartDisclosureFocus($("#history-tooltip"), clearHistoryHover);
bindChartDisclosureFocus($("#quota-history-tooltip"), clearQuotaHistoryHover);

$(".usage-tabs").addEventListener("click", event => {
  const button = event.target.closest("[data-usage-tab]");
  if (!button) return;
  state.usageTab = button.dataset.usageTab;
  renderUsageAnalytics();
});
$(".usage-tabs").addEventListener("keydown", event => {
  if (!["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) return;
  const tabs = $$(".usage-tab");
  const current = tabs.indexOf(document.activeElement);
  if (current < 0) return;
  event.preventDefault();
  const next = event.key === "Home"
    ? 0
    : event.key === "End"
      ? tabs.length - 1
      : (current + (event.key === "ArrowRight" ? 1 : -1) + tabs.length) % tabs.length;
  state.usageTab = tabs[next].dataset.usageTab;
  renderUsageAnalytics();
  tabs[next].focus();
});

$(".usage-range-switcher").addEventListener("click", event => {
  const button = event.target.closest("[data-usage-range]");
  if (!button) return;
  const hours = Number(button.dataset.usageRange);
  if (![0, 24, 168, 720].includes(hours) || hours === state.usageRangeHours) return;
  state.usageRangeHours = hours;
  saveDashboardViewPreferences();
  void refreshSelectedUsageAnalytics();
});

$("#usage-analytics-refresh").addEventListener("click", async () => {
  const button = $("#usage-analytics-refresh");
  syncTodaySubagents(true);
  button.disabled = true;
  button.textContent = "刷新中…";
  try {
    await refreshSelectedUsageAnalytics({ force: true });
  } finally {
    button.disabled = false;
    button.textContent = "刷新归属";
  }
});

$("#content-analytics-refresh").addEventListener("click", async () => {
  const button = $("#content-analytics-refresh");
  button.disabled = true;
  button.textContent = "刷新中…";
  try {
    await refreshSelectedContentAnalytics();
  } finally {
    button.disabled = state.settings?.captureMessageContent !== true;
    button.textContent = "刷新内容";
  }
});

async function writeClipboardText(value) {
  if (navigator.clipboard?.writeText) {
    await navigator.clipboard.writeText(value);
    return;
  }

  const temporary = document.createElement("textarea");
  temporary.value = value;
  temporary.setAttribute("readonly", "");
  temporary.style.position = "fixed";
  temporary.style.left = "-10000px";
  temporary.style.opacity = "0";
  document.body.append(temporary);
  temporary.select();
  const copied = document.execCommand("copy");
  temporary.remove();
  if (!copied) throw new Error("浏览器拒绝访问剪贴板");
}

async function otelConfigRequest(path, body) {
  const response = await fetch(path, {
    method: "POST",
    headers: {
      "X-TokenScope-Token": token,
      "Content-Type": "application/json",
    },
    ...(body === undefined ? {} : { body: JSON.stringify(body) }),
  });
  const contentType = response.headers.get("content-type") || "";
  const payload = contentType.includes("application/json")
    ? await response.json()
    : null;
  if (!response.ok) {
    const error = new Error(payload?.error || `${response.status} ${response.statusText}`);
    error.status = response.status;
    error.code = payload?.errorCode || null;
    error.payload = payload;
    throw error;
  }
  return payload;
}

function otelConfigRuntimeReady() {
  return Boolean(
    state.otel
    && !state.otelError
    && state.otel.enabled
    && ["running", "listening"].includes(state.otel.state)
    && !state.otel.restartRequired,
  );
}

function otelConfigErrorGuidance(error) {
  if (error?.payload?.state === "rolled_back") {
    return "应用后的语义检查失败，但原配置已自动恢复。请重新预览；也可改用手工片段。";
  }
  if (error?.payload?.issueCodes?.includes("otel_user_owned_configuration")) {
    return "检测到你已有的 [otel] 配置；TokenScope 已保持原文件不变。请复制手工片段，并在确认现有 exporter、metrics 与 trace 需求后自行合并。";
  }
  if (error?.payload?.state === "blocked" && error.payload.message) {
    return error.payload.message + " 原文件未更改。";
  }
  if (error?.status === 403) {
    return "无法写入 Codex config.toml。请检查文件权限、只读属性或安全软件拦截后重试。";
  }
  if (error?.status === 409) {
    return "配置、端口或预览哈希已变化。若刚修改 OTel 设置，请先重启 TokenScope；否则重新预览后再确认。";
  }
  if (error?.status === 422) {
    return "自动生成的配置未通过语义校验，原文件未被替换。请检查现有 [otel] 结构，或使用手工片段。";
  }
  if (error?.status === 503) {
    return "OTel 接收器尚未监听。请先处理端口冲突或启动状态，并重启 TokenScope 后再试。";
  }
  return `配置操作失败：${error?.message || "未知错误"}。可保留现状并使用手工片段。`;
}

function renderOtelConfigWizard() {
  const wizard = state.otelConfigWizard;
  const panel = $("#otel-config-wizard");
  const previewButton = $("#otel-preview-config");
  if (!panel || !previewButton) return;

  const applyConfirm = $("#otel-apply-confirm");
  const rollbackConfirm = $("#otel-rollback-confirm");
  const applyButton = $("#otel-apply-config");
  const rollbackButton = $("#otel-rollback-config");
  const refreshButton = $("#otel-refresh-preview");
  const resultPanel = $("#otel-config-result");
  const runtimeReady = otelConfigRuntimeReady();
  const preview = wizard.preview;
  const canApply =
    preview?.state === "ready"
    && preview.hasChanges
    && runtimeReady;
  const canRollback =
    Boolean(wizard.backupPath)
    && Boolean(wizard.currentSha256);
  const hasAppliedResult =
    wizard.lastAction === "applied"
    || wizard.lastAction === "rolled_back";

  panel.hidden =
    !preview
    && !wizard.backupPath
    && !hasAppliedResult
    && wizard.lastAction !== "error";
  previewButton.disabled = wizard.busy || !runtimeReady;
  refreshButton.disabled = wizard.busy || !runtimeReady;
  applyConfirm.disabled = wizard.busy || !canApply;
  applyButton.disabled =
    wizard.busy
    || !canApply
    || !applyConfirm.checked;
  rollbackConfirm.disabled = wizard.busy || !canRollback;
  rollbackButton.disabled =
    wizard.busy
    || !canRollback
    || !rollbackConfirm.checked;

  const stateLabel = wizard.busy
    ? "处理中"
    : wizard.lastAction === "applied"
      ? "已应用"
      : wizard.lastAction === "rolled_back"
        ? "已回滚"
        : wizard.lastAction === "unchanged"
          ? "无需更改"
        : preview?.state === "unchanged"
          ? "无需更改"
          : preview?.state === "blocked"
            ? "已阻止"
            : wizard.lastAction === "error"
              ? "需要处理"
              : "预览";
  $("#otel-wizard-state").textContent = stateLabel;
  $("#otel-wizard-state").className =
    `source-badge ${["已应用", "已回滚", "无需更改"].includes(stateLabel) ? "official" : "partial"}`;
  $("#otel-config-diff").textContent =
    preview?.diff
    || (preview?.issueCodes?.length
      ? preview.issueCodes.includes("otel_user_owned_configuration")
        ? "检测到用户已有 [otel] 配置。为防止覆盖 exporter、metrics 或 trace 设置，自动应用已关闭；请复制手工片段后自行合并。"
        : "无法安全生成差异：" + preview.issueCodes.join(", ")
      : "尚未生成配置差异。");

  resultPanel.hidden = !hasAppliedResult && !canRollback;
  const backupLabel =
    wizard.backupPath
    || "原配置不存在，因此没有可回滚的旧文件。";
  $("#otel-backup-path").textContent = backupLabel;
  $("#otel-backup-path").title = wizard.backupPath || "";
  $("#otel-config-result-title").textContent =
    wizard.lastAction === "rolled_back"
      ? "配置已回滚，需重启 Codex；下方为回滚前安全备份"
      : "配置已应用，需重启 Codex";
}

async function otelConfigPreview() {
  const wizard = state.otelConfigWizard;
  const status = $("#otel-config-status");
  wizard.busy = true;
  wizard.lastAction = "previewing";
  status.textContent = "正在读取 config.toml 并生成脱敏差异；不会写入文件…";
  renderOtelConfigWizard();
  try {
    const preview = await otelConfigRequest("/api/v1/otel/config/preview");
    wizard.preview = preview;
    wizard.lastAction = "previewed";
    $("#otel-apply-confirm").checked = false;
    status.textContent = preview.state === "unchanged"
      ? "当前 Codex OTel 配置已匹配，无需写入；仍可查看脱敏差异。"
      : "预览完成且尚未写入。请检查脱敏差异并勾选明确确认。";
  } catch (error) {
    wizard.preview = error.payload?.state ? error.payload : null;
    wizard.lastAction = "error";
    $("#otel-apply-confirm").checked = false;
    status.textContent = otelConfigErrorGuidance(error);
  } finally {
    wizard.busy = false;
    renderOtelConfigWizard();
  }
}

async function otelConfigApply() {
  const wizard = state.otelConfigWizard;
  const preview = wizard.preview;
  const status = $("#otel-config-status");
  if (!preview?.originalSha256 || !$("#otel-apply-confirm").checked) return;

  wizard.busy = true;
  status.textContent = "正在创建相邻备份、原子写入并复核 config.toml…";
  renderOtelConfigWizard();
  try {
    const result = await otelConfigRequest(
      "/api/v1/otel/config/apply",
      {
        expectedOriginalSha256: preview.originalSha256,
        confirmed: true,
      },
    );
    wizard.preview = null;
    wizard.backupPath = result.backupPath || null;
    wizard.currentSha256 = result.currentSha256 || null;
    wizard.lastAction = result.state === "unchanged" ? "unchanged" : "applied";
    $("#otel-apply-confirm").checked = false;
    $("#otel-rollback-confirm").checked = false;
    status.textContent = result.state === "unchanged"
      ? "配置在应用前已匹配，无需写入。"
      : "配置已应用并完成备份。请重启 Codex；收到新的干净批次后再判断链路是否闭环。";
    void refresh({ forceAuxiliary: true });
  } catch (error) {
    if (error.status === 409) wizard.preview = null;
    wizard.lastAction = "error";
    $("#otel-apply-confirm").checked = false;
    status.textContent = otelConfigErrorGuidance(error);
  } finally {
    wizard.busy = false;
    renderOtelConfigWizard();
  }
}

async function otelConfigRollback() {
  const wizard = state.otelConfigWizard;
  const status = $("#otel-config-status");
  if (
    !wizard.backupPath
    || !wizard.currentSha256
    || !$("#otel-rollback-confirm").checked
  ) return;

  wizard.busy = true;
  status.textContent = "正在校验当前文件并从所示备份回滚…";
  renderOtelConfigWizard();
  try {
    const result = await otelConfigRequest(
      "/api/v1/otel/config/rollback",
      {
        backupPath: wizard.backupPath,
        expectedCurrentSha256: wizard.currentSha256,
        confirmed: true,
      },
    );
    wizard.preview = null;
    wizard.backupPath = result.backupPath || null;
    wizard.currentSha256 = result.currentSha256 || null;
    wizard.lastAction = "rolled_back";
    $("#otel-rollback-confirm").checked = false;
    status.textContent =
      "配置已回滚并保留回滚前安全备份。请重启 Codex；如需撤销本次回滚，可再次确认下方备份。";
    void refresh({ forceAuxiliary: true });
  } catch (error) {
    wizard.lastAction = "error";
    $("#otel-rollback-confirm").checked = false;
    status.textContent = otelConfigErrorGuidance(error);
  } finally {
    wizard.busy = false;
    renderOtelConfigWizard();
  }
}

function otelDraftMatchesRuntime() {
  const runtime = state.otel;
  if (!runtime) return false;
  const enabled = $("#setting-otel-enabled").checked;
  const port = Number($("#setting-otel-port").value);
  return enabled
    && !state.otelError
    && runtime.enabled
    && ["running", "listening"].includes(runtime.state)
    && !runtime.restartRequired
    && enabled === runtime.enabled
    && port === runtime.port;
}

async function copyOtelConfiguration(button, status) {
  button.disabled = true;
  status.textContent = "正在生成仅限本机的配置片段…";
  try {
    const result = await api("/api/v1/otel/config-snippet", { method: "POST" });
    await writeClipboardText(result.snippet);
    status.textContent =
      "已复制（包含本机接收 secret）。请合并到 config.toml（不要重复 [otel]）并重启 Codex；粘贴后请手动用非敏感内容覆盖剪贴板。";
  } catch (error) {
    status.textContent = `复制失败：${error.message}`;
  } finally {
    button.disabled = button.id === "setting-otel-copy"
      ? !otelDraftMatchesRuntime()
      : Boolean(state.otelError)
        || !state.otel?.enabled
        || !["running", "listening"].includes(state.otel?.state)
        || Boolean(state.otel?.restartRequired);
  }
}

$("#otel-preview-config").addEventListener("click", () => {
  void otelConfigPreview();
});
$("#otel-refresh-preview").addEventListener("click", () => {
  void otelConfigPreview();
});
$("#otel-apply-confirm").addEventListener("change", () => {
  renderOtelConfigWizard();
});
$("#otel-apply-config").addEventListener("click", () => {
  void otelConfigApply();
});
$("#otel-rollback-confirm").addEventListener("change", () => {
  renderOtelConfigWizard();
});
$("#otel-rollback-config").addEventListener("click", () => {
  void otelConfigRollback();
});
$("#source-doctor-panel").addEventListener("toggle", event => {
  if (
    event.currentTarget.open
    && !state.sourceDoctor
    && !state.sourceDoctorLoading
  ) {
    void doctorInspect();
  }
});
$("#doctor-run").addEventListener("click", () => {
  void doctorInspect();
});
$("#support-summary-download").addEventListener("click", () => {
  void downloadSupportSummary();
});
$("#doctor-repair-action").addEventListener("change", () => {
  state.sourceDoctorRepairPreview = null;
  $("#doctor-repair-confirmation").value = "";
  $("#doctor-allow-data-loss").checked = false;
  renderDoctorRepairState();
});
$("#doctor-repair-dry-run").addEventListener("click", () => {
  void doctorRepairDryRun();
});
$("#doctor-repair-confirmation").addEventListener("input", () => {
  renderDoctorRepairState();
});
$("#doctor-allow-data-loss").addEventListener("change", () => {
  renderDoctorRepairState();
});
$("#doctor-repair-apply").addEventListener("click", () => {
  void doctorRepairApply();
});
$("#otel-copy-config").addEventListener("click", event => {
  void copyOtelConfiguration(event.currentTarget, $("#otel-config-status"));
});
$("#setting-otel-copy").addEventListener("click", event => {
  void copyOtelConfiguration(event.currentTarget, $("#setting-otel-status"));
});
$("#setting-otel-enabled").addEventListener("change", event => {
  $("#setting-otel-copy").disabled = !event.currentTarget.checked
    || !otelDraftMatchesRuntime();
});
$("#setting-otel-port").addEventListener("input", () => {
  $("#setting-otel-copy").disabled = !otelDraftMatchesRuntime();
});
$("[data-layout-preset]")?.parentElement.addEventListener("click", event => {
  const button = event.target.closest("[data-layout-preset]");
  if (!button) return;
  const preset = layoutPresets[button.dataset.layoutPreset];
  const status = $("#layout-preset-status");
  if (!preset || !state.settings) {
    status.textContent = "设置尚未加载，暂时无法应用布局。";
    return;
  }
  if (button.ariaDisabled === "true") return;
  button.ariaDisabled = "true";
  status.textContent = "正在保存布局预设…";
  void persistLayoutValue({
    cardOrder: [...preset.cardOrder],
    cardSpans: { ...preset.cardSpans },
    cardHeights: { ...(activeLayout()?.cardHeights || {}) },
    hiddenCards: [...(activeLayout()?.hiddenCards || [])],
  }).then(() => {
    status.textContent = `${button.querySelector("strong").textContent}布局已应用；仍可拖拽并逐卡调整宽高。`;
  }).catch(error => {
    status.textContent = `布局保存失败：${error.message}`;
  }).finally(() => {
    button.ariaDisabled = "false";
  });
});

$("#card-visibility-settings")?.addEventListener("change", event => {
  const input = event.target.closest("[data-card-visibility]");
  if (!input || !state.settings) return;
  const hidden = new Set(activeLayout()?.hiddenCards || []);
  if (input.checked) hidden.delete(input.dataset.cardVisibility);
  else hidden.add(input.dataset.cardVisibility);
  if (hidden.size >= Object.keys(cardLabels).length) {
    input.checked = true;
    hidden.delete(input.dataset.cardVisibility);
    $("#layout-transfer-status").textContent = "至少保留一张可见卡片。";
    return;
  }
  const card = $(`[data-card-id="${CSS.escape(input.dataset.cardVisibility)}"]`);
  card?.classList.toggle("layout-hidden", !input.checked);
  autoArrangeLayout({
    preferredId: input.checked ? input.dataset.cardVisibility : null,
    announce: false,
  });
  if (
    input.dataset.cardVisibility === "advanced-token-flow"
    || input.dataset.cardVisibility === "runway-analytics"
  ) {
    advancedAnalyticsScheduleRefresh();
    if (input.checked) void refreshAdvancedAnalytics();
  }
  if (input.checked) {
    void refreshAuxiliary();
    scheduleVisibleAnalysisRefresh(250);
  }
  void persistLayoutValue(currentLayout(hidden)).catch(error => {
    $("#layout-transfer-status").textContent = `卡片设置保存失败：${error.message}`;
  });
});

$("#layout-export")?.addEventListener("click", () => {
  const payload = {
    kind: "tokenscope-layout",
    schemaVersion: 2,
    exportedAt: new Date().toISOString(),
    sourceProfileKey: monitorLayoutKey(),
    profile: currentLayout(),
  };
  const blob = new Blob([JSON.stringify(payload, null, 2)], {
    type: "application/json",
  });
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement("a");
  anchor.href = url;
  anchor.download = `tokenscope-layout-${Date.now()}.json`;
  anchor.click();
  setTimeout(() => URL.revokeObjectURL(url), 0);
  $("#layout-transfer-status").textContent = "当前显示器布局已导出。";
});

$("#layout-import")?.addEventListener("click", () => {
  $("#layout-import-file")?.click();
});

$("#layout-reset")?.addEventListener("click", async () => {
  const status = $("#layout-transfer-status");
  try {
    await persistLayoutValue({
      cardOrder: [...layoutPresets.balanced.cardOrder],
      cardSpans: { ...layoutPresets.balanced.cardSpans },
      cardHeights: {},
      hiddenCards: [],
    });
    status.textContent = "当前显示器已恢复均衡默认布局。";
  } catch (error) {
    status.textContent = `恢复默认失败：${error.message}`;
  }
});

$("#layout-import-file")?.addEventListener("change", async event => {
  const file = event.currentTarget.files?.[0];
  event.currentTarget.value = "";
  if (!file) return;
  const status = $("#layout-transfer-status");
  try {
    if (file.size > 256 * 1024) throw new Error("文件超过 256 KiB");
    const imported = JSON.parse(await file.text());
    const profile = imported?.kind === "tokenscope-layout"
      ? imported.profile
      : imported;
    if (
      !profile
      || !Array.isArray(profile.cardOrder)
      || typeof profile.cardSpans !== "object"
      || profile.cardSpans === null
      || !Array.isArray(profile.hiddenCards || [])
    ) {
      throw new Error("不是有效的 TokenScope 布局");
    }
    await persistLayoutValue({
      cardOrder: profile.cardOrder,
      cardSpans: profile.cardSpans,
      cardHeights: profile.cardHeights || {},
      hiddenCards: profile.hiddenCards || [],
    });
    status.textContent = "布局已校验、导入并保存到当前显示器档案。";
  } catch (error) {
    status.textContent = `布局导入失败：${error.message}`;
  }
});

async function openSettings(cardId) {
  await loadSettings();
  const dialog = $("#settings-dialog");
  if (dialog.open) return;
  dialog.showModal();
  if (cardId) dialog.querySelector(`[data-card-visibility="${CSS.escape(cardId)}"]`)?.focus();
}
$("#settings-open").addEventListener("click", () => void openSettings());
$("#settings-close").addEventListener("click", () => $("#settings-dialog").close());
$("#settings-cancel").addEventListener("click", () => $("#settings-dialog").close());
$("#settings-form").addEventListener("submit", async event => {
  event.preventDefault();
  const previousCaptureMessageContent = state.settings?.captureMessageContent;
  const next = {
    captureMessageContent: $("#setting-capture").checked,
    contentRetentionDays: Number($("#setting-content-retention").value),
    sessionTitleDisplayMode: $("#setting-session-title-mode").value,
    quotaWarningPercent: Number($("#setting-quota-warning").value),
    quotaCriticalPercent: Number($("#setting-quota-critical").value),
    contextWarningPercent: Number($("#setting-context-warning").value),
    contextCriticalPercent: Number($("#setting-context-critical").value),
    theme: $("#setting-theme").value,
    reduceMotion: $("#setting-reduce-motion").checked,
    codexOtelEnabled: $("#setting-otel-enabled").checked,
    codexOtelPort: Number($("#setting-otel-port").value),
    historyBackfillEnabled: $("#setting-backfill-enabled").checked,
    historyBackfillOnlyWhenIdle: $("#setting-backfill-idle").checked,
    historyBackfillMaxFilesPerBatch: Number($("#setting-backfill-files").value),
    historyBackfillMaxMiBPerBatch: Number($("#setting-backfill-mib").value),
    historyBackfillChunkMiB: Number($("#setting-backfill-chunk").value),
    historyBackfillDelayMilliseconds: Number($("#setting-backfill-delay").value),
  };
  try {
    await persistSettings(next);
    $("#settings-dialog").close();
    await loadSettings();
    const contentCaptureChanged = previousCaptureMessageContent
      !== state.settings?.captureMessageContent;
    if (contentCaptureChanged) {
      if (!state.settings?.captureMessageContent) {
        withdrawSessionCatalogContent();
      } else {
        state.sessionContentSuppressed = false;
      }
      resetDisplayedContentAnalytics();
      renderContentAnalytics();
      if (dashboardCardIsVisible("content")) {
        await refreshSelectedContentAnalytics();
      }
    }
    await refresh({ forceAuxiliary: true });
  } catch (error) {
    $("#freshness").textContent = `设置保存失败：${error.message}`;
  }
});
$("#theme-toggle").addEventListener("click", async () => {
  if (!state.settings) return;
  const themes = ["graphite", "midnight", "light", "colorblind", "high-contrast"];
  const theme = themes[(themes.indexOf(state.settings.theme) + 1) % themes.length];
  applyTheme(theme);
  try {
    await persistSettings({ theme });
  } catch (error) {
    $("#freshness").textContent = `主题保存失败：${error.message}`;
  }
});
$("#content-purge").addEventListener("click", async () => {
  const confirmation = window.prompt(
    "将执行应用层安全清除并压缩；不承诺底层存储、备份或取证级不可恢复。\n输入 DELETE CONTENT 以继续：");
  if (confirmation !== "DELETE CONTENT") {
    $("#content-purge-status").textContent = "未执行：确认文字不匹配。";
    return;
  }

  const button = $("#content-purge");
  button.disabled = true;
  $("#content-purge-status").textContent = "正在执行应用层安全清除并压缩…";
  withdrawSessionCatalogContent();
  let purgeResponseReceived = false;
  try {
    const result = await api("/api/v1/content/purge", {
      method: "POST",
      pageScoped: false,
      timeoutMilliseconds: contentAnalyticsRequestTimeoutMilliseconds,
      body: JSON.stringify({ confirmation }),
    });
    purgeResponseReceived = true;
    $("#content-purge-status").textContent = result.notice;
    resetDisplayedContentAnalytics();
    const purgeGeneration = contentAnalyticsGeneration(result);
    if (purgeGeneration !== null) {
      state.contentAnalyticsObservedGeneration = purgeGeneration;
    }
    if (result.storage) {
      state.contentStorage = result.storage;
      state.contentStorageError = null;
      state.contentStorageLastSuccess = new Date();
    }
    renderContentAnalytics();
    await refreshSelectedContentAnalytics();
    await refreshSessionCatalog({ renderAfter: true });
    await refresh();
    state.sessionContentSuppressed = false;
  } catch (error) {
    // A timeout/cancellation can arrive after the database commit but before
    // the response is read. Never keep displaying the pre-purge aggregate when
    // the mutation outcome is unknown.
    withdrawSessionCatalogContent();
    resetDisplayedContentAnalytics();
    renderContentAnalytics();
    $("#content-purge-status").textContent = purgeResponseReceived
      ? `清除已执行，但刷新失败：${error.message}`
      : `清除结果未确认；旧内容快照已撤下：${error.message}`;
    scheduleRefresh();
  } finally {
    button.disabled = false;
  }
});

const advancedAnalyticsFilterKeys = new Set([
  "sessionId",
  "projectId",
  "model",
  "tool",
  "agent",
]);
const advancedAnalyticsSeriesColors = 6;
const advancedAnalyticsBurnMinutes = Object.freeze([1, 5, 15, 30, 60]);
const advancedAnalyticsReasonLabels = Object.freeze({
  no_quota_samples: "尚无官方额度样本。",
  latest_quota_sample_is_stale: "最新额度样本已过期，旧斜率不会继续预测。",
  quota_window_has_reset: "已过预计重置时间，等待读取新周期。",
  quota_reset_time_unknown: "官方样本未提供重置时间，不能推断本周期耗尽。",
  quota_source_is_not_official_live: "额度来源不是官方实时值，不能预测耗尽。",
  quota_samples: "缺同一周期的配对读数。",
  interval_evidence: "服务未给出该时段的有效斜率。",
  continuous_activity_not_measured: "仅有按自然时间采集的速度，缺连续活跃时长。",
  no_closed_span: "缺同窗不同时刻的官方读数。",
  no_positive_trend: "未观测到正向净增。",
  quota_reading_decrease: "官方读数出现回落。",
  quota_reading_conflict: "同一时刻的官方读数不一致。",
  no_official_readings: "等待官方读数。",
  same_reset_quota_samples: "同周期读数尚未覆盖消耗变化，等待下一次跳变。",
  quota_samples_do_not_form_a_stable_slope: "额度样本尚未形成稳定消耗斜率。",
  session_filter_required: "输入会话 ID 或选择会话以读取上下文容量。",
  no_context_observations: "该会话尚无可用 OTel 上下文样本。",
  latest_context_observation_is_stale: "最新上下文样本已过期。",
  post_compaction_context_samples: "等待压缩后的下一次上下文读数。",
  context_samples_do_not_form_a_stable_slope: "上下文样本尚未形成稳定增长斜率。",
  no_positive_burn_observed: "当前没有正向额度消耗斜率。",
  no_positive_context_growth_observed: "当前没有正向上下文增长斜率。",
  no_exact_samples_in_window: "窗口内没有精确 Token 样本。",
});

function advancedAnalyticsApplyFilter(parameters, kind, value) {
  const normalizedKind = advancedAnalyticsFilterKeys.has(kind) ? kind : "none";
  const normalizedValue = nonBlank(value);
  if (normalizedKind !== "none" && normalizedValue) {
    parameters.set(normalizedKind, normalizedValue);
  }
}

function advancedFlowCustomSelection() {
  const from = new Date(state.advancedFlowCustomFrom);
  const to = new Date(state.advancedFlowCustomTo);
  if (!Number.isFinite(from.getTime()) || !Number.isFinite(to.getTime())) {
    return { error: "请选择有效的开始和结束时间。" };
  }
  if (from >= to) return { error: "开始时间必须早于结束时间。" };
  if (to - from > 90 * 24 * 60 * 60 * 1000) {
    return { error: "实时 Token 流的自定义范围最多为 90 天。" };
  }
  return { from, to };
}

function advancedAnalyticsFlowPath() {
  const parameters = new URLSearchParams({
    bucketSeconds: String(state.advancedFlowBucketSeconds),
    fill: "true",
    groupBy: state.advancedFlowGroupBy,
    seriesLimit: state.advancedFlowGroupBy === "none" ? "1" : "6",
    pointLimit: "600",
  });
  if (state.advancedFlowRangeKey === "custom") {
    const custom = advancedFlowCustomSelection();
    if (custom.error) throw new Error(custom.error);
    parameters.set("from", custom.from.toISOString());
    parameters.set("to", custom.to.toISOString());
  } else {
    parameters.set("lastSeconds", String(state.advancedFlowRangeSeconds));
  }
  advancedAnalyticsApplyFilter(
    parameters,
    state.advancedFlowFilterKind,
    state.advancedFlowFilterValue,
  );
  return `/api/v1/analytics/token-flow?${parameters}`;
}

function advancedAnalyticsRunwayPath(sessionId = "") {
  const parameters = new URLSearchParams();
  if (sessionId) parameters.set("sessionId", sessionId);
  const queryString = parameters.toString();
  return `/api/v1/analytics/runway${queryString ? `?${queryString}` : ""}`;
}

// A custom layout can place an expensive secondary panel on the first
// screen. Use its real position and prefetch one scroll ahead.
function nearDashboardPanel(selector) {
  if (typeof IntersectionObserver !== "function") return true;
  if (state.wantedCards?.has(selector.slice(1))) return true;
  // During a tab switch every masonry panel briefly has the coordinates
  // of the first row. Trust the browser's post-layout intersection first.
  if (state.nearPanels && !state.nearPanels.has(selector)) return false;
  const rect = $(selector)?.getBoundingClientRect();
  return Boolean(rect && rect.top <= window.innerHeight + 450 && rect.bottom >= -450);
}

function observeDashboardPanels() {
  if (typeof IntersectionObserver !== "function") return;
  state.nearPanels = new Set();
  const observer = new IntersectionObserver(changes => {
    for (const change of changes) {
      const selector = "#" + change.target.id;
      if (change.isIntersecting) state.nearPanels.add(selector);
      else state.nearPanels.delete(selector);
    }
    if (!token || document.hidden || document.body.dataset.provider !== "codex") return;
    const entering = changes.filter(change => change.isIntersecting).map(change => change.target.id);
    if (entering.includes("sessions") && !state.sessionCatalogLoading
        && auxiliarySliceIsDue("sessionCatalog", Date.now(), false)) {
      void refreshAuxiliary({ includeHistory: false });
    }
    // Its answer may have come while it was out of sight.
    if (entering.includes("realtime-analysis")) renderAdvancedTokenFlow();
    if (entering.includes("capacity-details")) renderAdvancedRunway();
    if (entering.some(id => id === "capacity-details" || id === "realtime-analysis")) {
      const visible = advancedAnalyticsVisibleCards();
      const due = (last, path, current) => !last || path !== current
        || Date.now() - last.getTime() >= advancedAnalyticsRefreshMilliseconds.active;
      if ((visible.flow && due(state.advancedFlowLastSuccess, state.advancedFlowRequestKey, advancedAnalyticsFlowPath())) ||
          (visible.runway && due(state.runwayLastSuccess, state.runwayRequestKey, advancedAnalyticsRunwayPath()))) {
        if (!state.advancedAnalyticsLoading || (visible.flow && !state.advancedFlowLoading) ||
            (visible.runway && !state.runwayLoading)) void refreshAdvancedAnalytics();
      }
    }
  }, { rootMargin: "450px 0px" });
  for (const selector of ["#capacity-details", "#realtime-analysis", "#sessions"]) {
    const node = $(selector);
    if (node) observer.observe(node);
  }
}

function advancedAnalyticsCardIsVisible(cardId) {
  if (
    view === "overlay"
    || (view === "compact" && cardId !== "runway-analytics")
    || !["full", "compact"].includes(view)
  ) {
    return false;
  }
  if (state.wantedCards?.has(cardId)) return true;
  // The observed burn and session data now live below the customizable cards.
  if (cardId === "runway-analytics") return Boolean($("#capacity-details")?.getClientRects().length)
    && nearDashboardPanel("#capacity-details");
  if (cardId === "advanced-token-flow" && !nearDashboardPanel("#realtime-analysis")) return false;
  return dashboardCardIsVisible(cardId);
}

function advancedAnalyticsVisibleCards() {
  return {
    flow: advancedAnalyticsCardIsVisible("advanced-token-flow"),
    runway: advancedAnalyticsCardIsVisible("runway-analytics"),
  };
}

function scheduleVisibleAnalysisRefresh(delayMilliseconds = 1200) {
  clearTimeout(state.deferredAnalysisTimer);
  state.deferredAnalysisTimer = null;
  if (document.hidden || !token) return;
  state.deferredAnalysisTimer = setTimeout(() => {
    state.deferredAnalysisTimer = null;
    if (document.hidden) return;
    void refreshAdvancedAnalytics();
    if (dashboardCardIsVisible("speed")) void refreshSpeed({ force: true });
    // A first-screen quota read still running or under a minute old is
    // already current; this deferred pass only fills a missing curve.
    if (advancedAnalyticsCardIsVisible("quota-history") && !quotaHistoryReadIsCurrent()) {
      void refreshQuotaHistory();
    }
    if (
      advancedAnalyticsCardIsVisible("usage-reports")
      && !state.usageReportLoading
    ) {
      void refreshUsageReport();
    }
  }, Math.max(0, delayMilliseconds));
}

function advancedAnalyticsScheduleRefresh() {
  clearTimeout(state.advancedAnalyticsTimer);
  state.advancedAnalyticsTimer = null;
  if (document.hidden || !token) return;
  const visibleCards = advancedAnalyticsVisibleCards();
  const quotaVisible = advancedAnalyticsCardIsVisible("quota-history");
  if (!visibleCards.flow && !visibleCards.runway && !quotaVisible) return;
  const active = state.overview?.codex?.activeSessionCount > 0;
  const delay = active
    ? advancedAnalyticsRefreshMilliseconds.active
    : advancedAnalyticsRefreshMilliseconds.idle;
  state.advancedAnalyticsTimer = setTimeout(() => {
    state.advancedAnalyticsTimer = null;
    if (visibleCards.flow || visibleCards.runway) {
      void refreshAdvancedAnalytics();
    } else {
      advancedAnalyticsScheduleRefresh();
    }
    if (quotaVisible) void refreshQuotaHistory();
  }, delay);
}

async function refreshAdvancedAnalytics() {
  if (!token || document.hidden) return;
  const visibleCards = advancedAnalyticsVisibleCards();
  if (!visibleCards.flow && !visibleCards.runway) {
    advancedAnalyticsScheduleRefresh();
    return;
  }
  if (state.advancedAnalyticsLoading) {
    state.advancedAnalyticsRefreshQueued = true;
    return;
  }
  state.advancedAnalyticsLoading = true;
  state.advancedFlowLoading = visibleCards.flow;
  state.runwayLoading = visibleCards.runway;
  const flowPath = visibleCards.flow ? advancedAnalyticsFlowPath() : null;
  const runwayPath = visibleCards.runway ? advancedAnalyticsRunwayPath() : null;
  if (visibleCards.runway) {
    // One batch runs at a time. A switch can invalidate its rate even after
    // runway answers, while Promise.allSettled is still waiting for flow.
    state.runwayRateRead = { account: quotaAccountOfNow() ?? state.shownQuota?.account
      ?? lastGoodDashboardCache.slices.runway?.account ?? state.quotaHistoryAccount };
    syncRunwaySession(true);
  }
  for (const [visible, name, draw] of [
    [visibleCards.flow, "advancedFlow", renderAdvancedTokenFlow],
    [visibleCards.runway, "runway", renderAdvancedRunway],
  ]) {
    if (!visible) continue;
    // A panel far down is read again when somebody comes to it. Until then it says when its numbers are from.
    // One in sight is read every two minutes at least and keeps its steady label.
    if (state[name] && Date.now() - state[name + "LastSuccess"] >= 2 * advancedAnalyticsRefreshMilliseconds.idle)
      state.cacheProvenance[name] = true;
    if (!state[name] || state.cacheProvenance[name]) draw();
  }
  try {
    const [flow, runway] = await Promise.allSettled([
      visibleCards.flow ? api(flowPath) : Promise.resolve(null),
      visibleCards.runway ? api(runwayPath) : Promise.resolve(null),
    ]);
    if (visibleCards.flow && flowPath === advancedAnalyticsFlowPath()) {
      if (flow.status === "fulfilled") {
        state.advancedFlow = flow.value;
        state.advancedFlowRequestKey = flowPath;
        state.advancedFlowLastSuccess = new Date();
        state.advancedFlowError = null;
        state.cacheProvenance.advancedFlow = false;
        // The next page starts without a filter. It has no use for the curve of one.
        if (state.advancedFlowGroupBy === "none" && state.advancedFlowFilterKind === "none" && state.advancedFlowBucketSeconds === 5)
          saveLastGoodDashboardSlice("advancedFlow", flow.value, flowPath);
      } else if (!apiRequestWasAborted(flow.reason)) {
        state.advancedFlowError = String(flow.reason || "实时 Token 流暂不可用");
      }
    } else {
      if (visibleCards.flow) state.advancedAnalyticsRefreshQueued = true;
    }
    if (visibleCards.runway && runwayPath === advancedAnalyticsRunwayPath()) {
      if (runway.status === "fulfilled") {
        const rate = state.runwayRateRead;
        state.runway = rate ? runway.value : { ...runway.value, quota: null };
        state.runwayRequestKey = runwayPath;
        state.runwayLastSuccess = new Date();
        state.runwayError = null;
        state.cacheProvenance.runway = false;
        saveLastGoodDashboardSlice("runway", state.runway, runwayPath, rate?.account);
      } else if (!apiRequestWasAborted(runway.reason)) {
        state.runwayError = String(runway.reason || "额度读取失败");
      }
    } else {
      if (visibleCards.runway) state.advancedAnalyticsRefreshQueued = true;
    }
    state.advancedFlowLoading = false;
    state.runwayLoading = false;
    const currentVisibleCards = advancedAnalyticsVisibleCards();
    if (visibleCards.flow && currentVisibleCards.flow) {
      renderAdvancedTokenFlow();
    }
    if (visibleCards.runway && currentVisibleCards.runway) {
      renderAdvancedRunway();
    }
  } finally {
    state.advancedFlowLoading = false;
    state.runwayLoading = false;
    state.runwayRateRead = null;
    state.advancedAnalyticsLoading = false;
    for (const done of state.readWaiters?.splice(0) ?? []) done();
    if (state.advancedAnalyticsRefreshQueued) {
      state.advancedAnalyticsRefreshQueued = false;
      queueMicrotask(() => void refreshAdvancedAnalytics());
    } else {
      advancedAnalyticsScheduleRefresh();
    }
  }
}

function advancedAnalyticsPathData(
  points,
  windowStart,
  windowEnd,
  maximumTokens,
  bucketSeconds,
) {
  const width = 900;
  const height = 205;
  const left = 0;
  const top = 20;
  const duration = Math.max(1, windowEnd - windowStart);
  const boundedMaximum = Math.max(1, maximumTokens);
  const segments = [];
  let current = [];
  const flush = () => {
    if (current.length) segments.push(current);
    current = [];
  };
  [...points]
    .sort((leftPoint, rightPoint) =>
      Date.parse(leftPoint.bucketStart) - Date.parse(rightPoint.bucketStart))
    .forEach(point => {
      const time = Date.parse(point.bucketStart);
      if (
        tokenFlowBreaksContinuity(point)
        || !Number.isFinite(time)
        || !Number.isFinite(point.totalTokens)
      ) {
        flush();
        return;
      }
      const previous = current.at(-1);
      if (previous && bucketSeconds > 0 && time - Date.parse(previous.source.bucketStart) > bucketSeconds * 1500) flush();
      const x = left + Math.max(
        0,
        Math.min(1, (time - windowStart) / duration),
      ) * width;
      const boundedTokens = Math.max(
        0,
        Math.min(boundedMaximum, point.totalTokens),
      );
      const y = top + height - boundedTokens / boundedMaximum * height;
      current.push({
        x,
        y,
        source: point,
        coverageState: tokenFlowTimeCoverageState(point),
      });
    });
  flush();
  const paths = segments.map(segment =>
    softenedTokenFlowPath(segment, 2, 0.18));
  return {
    paths,
    points: segments.flat(),
  };
}

function advancedAnalyticsProvenanceLabel(value) {
  const labels = {
    0: "官方实时",
    1: "本地精确",
    2: "推算值",
    3: "过期或未知",
    OfficialLive: "官方实时",
    LocalExact: "本地精确",
    DerivedEstimate: "推算值",
    StaleOrUnknown: "过期或未知",
  };
  return labels[value] || "来源未知";
}

function advancedFlowHidePoint({ keepSelection = false } = {}) {
  $("#advanced-flow-crosshair")?.setAttribute("hidden", "");
  $("#advanced-flow-point")?.setAttribute("hidden", "");
  const tooltip = $("#advanced-flow-tooltip");
  if (tooltip) tooltip.hidden = true;
  if (!keepSelection) {
    state.advancedFlowPointIndex = -1;
    state.advancedFlowSelectedTime = null;
  }
}

function advancedFlowBucketLabel(seconds) {
  const value = Number(seconds) || 0;
  if (value >= 3600 && value % 3600 === 0) return `${integer.format(value / 3600)} 小时`;
  if (value >= 60 && value % 60 === 0) return `${integer.format(value / 60)} 分钟`;
  return `${integer.format(value)} 秒`;
}

// One reading per time bucket that lists every series at that bucket (UX26):
// recorded Token, a confirmed zero, a bucket still open, a confirmed source
// gap and an unobserved bucket are all different words; none becomes 0.
function advancedFlowReadingValue(entry) {
  if (entry.state === "source_gap") return "来源缺口 · 不补 0";
  if (entry.state === "unavailable" || !Number.isFinite(entry.value)) return "未观测 · 不补 0";
  if (entry.state === "no_event") return "0 Token · 已确认无事件";
  if (entry.state === "pending") return `${formatInteger(entry.value)} Token · 这一格还没过完`;
  return `${formatInteger(entry.value)} Token`;
}

function advancedFlowShowPoint(bucket, index) {
  if (!bucket) {
    advancedFlowHidePoint();
    return;
  }
  state.advancedFlowPointIndex = index;
  state.advancedFlowSelectedTime = bucket.time;
  const crosshair = $("#advanced-flow-crosshair");
  const marker = $("#advanced-flow-point");
  const tooltip = $("#advanced-flow-tooltip");
  crosshair?.removeAttribute("hidden");
  crosshair?.setAttribute("x1", bucket.x.toFixed(2));
  crosshair?.setAttribute("x2", bucket.x.toFixed(2));
  if (marker) {
    if (Number.isFinite(bucket.y)) {
      marker.removeAttribute("hidden");
      marker.style.left = `${bucket.x / 900 * 100}%`;
      marker.style.top = `${bucket.y / 260 * 100}%`;
    } else {
      marker.setAttribute("hidden", "");
    }
  }
  if (!tooltip) return;
  const multiple = bucket.entries.length > 1;
  const markup =
    `<strong>${escapeHtml(formatChartBucketRange(bucket.time, bucket.duration, { seconds: bucket.duration < 60000 }))}</strong>`
    + bucket.entries.map(entry =>
      `<span class="advanced-flow-reading"><i class="${entry.className}${multiple ? ` shape-${entry.slot}` : ""}" aria-hidden="true"></i>`
      + `<b>${escapeHtml(advancedFlowReadingValue(entry))}</b>`
      + `<em>${escapeHtml(entry.label)}</em></span>`).join("")
    + `<small>每桶 ${escapeHtml(advancedFlowBucketLabel(bucket.duration / 1000))} · 本地时间</small>`;
  if (tooltip.innerHTML !== markup && !globalThis.__tsI18n?.sameMarkup(tooltip, markup)) tooltip.innerHTML = markup;
  tooltip.hidden = false;
  // Beside the crosshair, flipped or clamped so it never leaves the plot
  // (the chart frame no longer clips, so overflow would scroll the page).
  const chart = $("#advanced-flow-chart");
  const width = chart?.clientWidth || 900;
  const tooltipWidth = tooltip.offsetWidth || 0;
  const pointLeft = bucket.x / 900 * width;
  const left = pointLeft + 9 + tooltipWidth <= width
    ? pointLeft + 9
    : pointLeft - 9 - tooltipWidth >= 0
      ? pointLeft - 9 - tooltipWidth
      : Math.max(0, width - tooltipWidth);
  delete tooltip.dataset.align;
  tooltip.style.left = `${left.toFixed(1)}px`;
  tooltip.style.top = "8px";
}

function advancedFlowNearestPoint(clientX) {
  const chart = $("#advanced-flow-chart");
  const buckets = state.advancedFlowPlot;
  if (!chart || !buckets.length) return null;
  const bounds = (chart.querySelector("svg") || chart).getBoundingClientRect();
  if (bounds.width <= 0) return null;
  const targetX = (clientX - bounds.left) / bounds.width * 900;
  let bestIndex = 0;
  buckets.forEach((bucket, index) => {
    if (Math.abs(bucket.x - targetX) < Math.abs(buckets[bestIndex].x - targetX)) bestIndex = index;
  });
  return { point: buckets[bestIndex], index: bestIndex };
}

// Colour follows the series, not its rank: survivors keep their slot when
// the ranking or the series count changes; only new series take free slots.
function advancedFlowSeriesSlots(keys, requestKey) {
  const previous = state.advancedFlowSlots?.requestKey === requestKey
    ? state.advancedFlowSlots.map
    : new Map();
  const next = new Map();
  keys.forEach(key => { if (previous.has(key)) next.set(key, previous.get(key)); });
  const used = new Set(next.values());
  keys.forEach(key => {
    if (next.has(key)) return;
    let slot = 0;
    while (used.has(slot)) slot += 1;
    next.set(key, slot);
    used.add(slot);
  });
  state.advancedFlowSlots = { requestKey, map: next };
  return next;
}

function renderAdvancedTokenFlow() {
  const badge = $("#advanced-flow-badge");
  const meta = $("#advanced-flow-meta");
  const chart = $("#advanced-flow-chart");
  const card = chart?.closest(".advanced-flow-card");
  const paths = $("#advanced-flow-paths");
  const legend = $("#advanced-flow-legend");
  const unknownTail = $("#advanced-flow-unknown-tail");
  const unknownTailLabel = $("#advanced-flow-unknown-tail-label");
  const accessibleSummary = $("#advanced-flow-accessible-summary");
  if (!badge || !meta || !chart || !paths || !legend) return;
  const snapshot = state.advancedFlow;
  const currentRequestKey = advancedAnalyticsFlowPath();
  const snapshotMatchesCurrentRequest = Boolean(
    snapshot && state.advancedFlowRequestKey === currentRequestKey,
  );
  if (snapshot && !snapshotMatchesCurrentRequest) {
    badge.textContent = state.advancedFlowError
      ? "刷新失败 · 显示上一范围"
      : "正在更新 · 显示上一范围";
    badge.className = "source-badge partial";
    meta.textContent = state.advancedFlowError
      ? `新范围读取失败：${state.advancedFlowError} · 当前曲线仍为上一范围。`
      : "正在读取新范围 · 当前曲线仍为上一范围。";
    return;
  }
  if (state.advancedFlowError && !snapshot) {
    badge.textContent = "暂不可用";
    badge.className = "source-badge partial";
    meta.textContent = `实时 Token 流读取失败：${state.advancedFlowError}`;
    chart.classList.add("empty");
    card?.classList.add("is-empty-data");
    paths.innerHTML = "";
    legend.innerHTML = "";
    $("#advanced-flow-y-axis")?.replaceChildren();
    $("#advanced-flow-x-axis")?.replaceChildren();
    $("#advanced-flow-peaks")?.replaceChildren();
    clearTokenFlowUnknownTail(unknownTail, unknownTailLabel);
    if (accessibleSummary) {
      accessibleSummary.textContent = "实时 Token 流读取失败；没有可展示的精确观测边界。";
    }
    state.advancedFlowPlot = [];
    advancedFlowHidePoint();
    return;
  }

  if (!snapshot) {
    badge.textContent = state.advancedFlowLoading ? "正在读取" : "等待读取";
    badge.className = "source-badge partial";
    card?.classList.add("is-empty-data");
    chart.classList.add("empty");
    paths.innerHTML = "";
    legend.innerHTML = "";
    $("#advanced-flow-y-axis")?.replaceChildren();
    $("#advanced-flow-x-axis")?.replaceChildren();
    $("#advanced-flow-peaks")?.replaceChildren();
    state.advancedFlowPlot = [];
    advancedFlowHidePoint();
    clearTokenFlowUnknownTail(unknownTail, unknownTailLabel);
    if (accessibleSummary) {
      accessibleSummary.textContent = "正在读取精确 Token 增量样本。";
    }
    return;
  }

  const series = (Array.isArray(snapshot.series) ? [...snapshot.series] : [])
    .sort((left, right) =>
      (Number(right.totalTokens) || 0) - (Number(left.totalTokens) || 0));
  const observed = series.flatMap(item =>
    (Array.isArray(item.points) ? item.points : [])
      .filter(point => point.hasSamples === true));
  const continuous = series.flatMap(item =>
    (Array.isArray(item.points) ? item.points : [])
      .filter(point => !tokenFlowBreaksContinuity(point)));
  const windowStart = Date.parse(snapshot.windowStart);
  const windowEnd = Date.parse(snapshot.windowEnd);
  const actualBucket = Number(snapshot.bucketSeconds) || 0;
  const flowPoints = series.flatMap(item =>
    Array.isArray(item.points) ? item.points : []);
  const basePlotWindow = tokenFlowPlotWindow(
    flowPoints,
    windowStart,
    windowEnd,
  );
  const trailingUnknown = tokenFlowTrailingUnknown(
    flowPoints,
    actualBucket * 1000,
  );
  const plotWindow = tokenFlowUnknownTailPlotWindow(
    basePlotWindow,
    trailingUnknown,
    windowEnd,
  );
  const trailingUnknownLabel = trailingUnknown
    ? `精确观测截至 ${new Date(trailingUnknown.cutoff).toLocaleTimeString("zh-CN", {
      hour: "2-digit", minute: "2-digit", second: "2-digit",
    })}`
    : "";
  const showsTrailingUnknown = renderTokenFlowUnknownTail({
    group: unknownTail,
    label: unknownTailLabel,
    tail: trailingUnknown,
    start: plotWindow.start,
    end: plotWindow.end,
    left: 0,
    right: 900,
    top: 20,
    bottom: 225,
    labelText: trailingUnknownLabel,
  });
  const trailingUnknownDescription = showsTrailingUnknown
    ? `${trailingUnknownLabel}；其后为${trailingUnknown.reason === "source_gap" ? "来源链缺口" : "未观测区间"}，曲线在此停止，不拟合且不补零。`
    : "当前视图末尾没有未观测区间。";
  const observedPeak = Math.max(
    0,
    ...observed.map(point =>
      Number.isFinite(point.totalTokens) ? Math.max(0, point.totalTokens) : 0),
  );
  const hasObserved = observed.length > 0
    && Number.isFinite(windowStart)
    && Number.isFinite(windowEnd)
    && windowEnd > windowStart;
  const hasContinuousCoverage = continuous.length > 0
    && Number.isFinite(windowStart)
    && Number.isFinite(windowEnd)
    && windowEnd > windowStart;
  chart.classList.toggle("empty", !hasContinuousCoverage);
  card?.classList.toggle("is-empty-data", !hasContinuousCoverage);
  // Round, zero-based value axis outside the plot (UX25). The same request
  // keeps its axis while the moving window's peak still fits (UX35).
  const scale = chartNiceScale(observedPeak, {
    integer: true,
    minimumStep: 1,
    previous: state.advancedFlowScaleKey === currentRequestKey ? state.advancedFlowScale : null,
  });
  state.advancedFlowScale = scale;
  state.advancedFlowScaleKey = currentRequestKey;
  const maximumTokens = scale.max;
  const bucketMilliseconds = Math.max(1, actualBucket) * 1000;
  const bucketLabel = advancedFlowBucketLabel(actualBucket);
  const multiple = series.length > 1;
  const slots = advancedFlowSeriesSlots(
    series.map(item => String(item.key || item.label || "")),
    currentRequestKey,
  );
  const slotOf = item =>
    (slots.get(String(item.key || item.label || "")) || 0) % advancedAnalyticsSeriesColors;
  const lineSeries = item => state.advancedFlowGroupBy === "none" && !multiple
    ? "series-all"
    : state.advancedFlowGroupBy === "model"
      ? modelSeries(item.key || item.label)
      : "series-" + slotOf(item);
  const geometries = hasContinuousCoverage
    ? series.map((item, seriesIndex) => ({
      item,
      seriesIndex,
      geometry: advancedAnalyticsPathData(
        Array.isArray(item.points) ? item.points : [],
        plotWindow.start,
        plotWindow.end,
        maximumTokens,
        actualBucket,
      ),
    }))
    : [];
  // Every bucket start inside the plotted window is one readable stop, with
  // one entry per series; gaps stay readable as gaps.
  const plotDuration = Math.max(1, plotWindow.end - plotWindow.start);
  const bucketsByTime = new Map();
  if (hasContinuousCoverage) {
    series.forEach((item, seriesIndex) => {
      (Array.isArray(item.points) ? item.points : []).forEach(point => {
        const time = Date.parse(point.bucketStart);
        if (!Number.isFinite(time) || time < plotWindow.start || time > plotWindow.end) return;
        if (!bucketsByTime.has(time)) bucketsByTime.set(time, []);
        const value = Number.isFinite(point.totalTokens) ? Math.max(0, point.totalTokens) : null;
        bucketsByTime.get(time).push({
          seriesIndex,
          label: item.label || item.key || "未命名",
          className: lineSeries(item),
          slot: slotOf(item),
          value: tokenFlowBreaksContinuity(point) ? null : value,
          state: tokenFlowTimeCoverageState(point),
        });
      });
    });
  }
  state.advancedFlowPlot = [...bucketsByTime.entries()]
    .sort(([left], [right]) => left - right)
    .map(([time, entries]) => {
      const readable = entries.filter(entry => Number.isFinite(entry.value));
      const top = readable.reduce((best, entry) => !best || entry.value > best.value ? entry : best, null);
      return {
        time,
        duration: bucketMilliseconds,
        x: Math.max(0, Math.min(1, (time - plotWindow.start) / plotDuration)) * 900,
        y: top ? 225 - Math.min(maximumTokens, top.value) / maximumTokens * 205 : Number.NaN,
        entries: entries.sort((left, right) => left.seriesIndex - right.seriesIndex),
      };
    });
  paths.innerHTML = hasContinuousCoverage
    ? geometries.map(({ item, geometry }) =>
      geometry.paths.map(pathData => `
        <path class="advanced-flow-line ${lineSeries(item)}"
          d="${pathData}"></path>`).join("")).join("")
    : "";
  const peaks = $("#advanced-flow-peaks");
  if (peaks) {
    // With several series, each one carries its own shape at its peak and
    // in the legend, so identity never rests on colour alone.
    peaks.innerHTML = hasContinuousCoverage && multiple
      ? geometries.map(({ item, geometry }) => {
        const peak = geometry.points.reduce((best, point) =>
          Number.isFinite(point.source.totalTokens)
          && (!best || point.source.totalTokens > best.source.totalTokens) ? point : best, null);
        if (!peak || !(peak.source.totalTokens > 0)) return "";
        return `<span class="advanced-flow-peak ${lineSeries(item)} shape-${slotOf(item)}"`
          + ` style="left:${(peak.x / 9).toFixed(3)}%;top:${(peak.y / 2.6).toFixed(3)}%"></span>`;
      }).join("")
      : "";
  }
  const yAxis = $("#advanced-flow-y-axis");
  if (hasContinuousCoverage) {
    renderChartValueAxis(yAxis, scale, chartAxisLabels(scale, "tokens"), { top: 20, bottom: 225, height: 260 });
  } else if (yAxis) {
    yAxis.innerHTML = "";
  }
  renderChartGridLines(chart.querySelector(".advanced-flow-grid"), scale, { left: 0, right: 900, top: 20, bottom: 225 });
  setChartText($("#advanced-flow-y-unit"), `Token/${bucketLabel}`);
  const xAxis = $("#advanced-flow-x-axis");
  if (xAxis) {
    const plotWidth = chart.getBoundingClientRect?.().width || 900;
    const fine = plotDuration <= 30 * 60 * 1000;
    const markup = chartTimeAxisMarkup(chartTimeTicks(
      plotWindow.start,
      plotWindow.end,
      plotWidth / (fine ? 104 : plotDuration > 24 * 60 * 60 * 1000 ? 118 : 86),
    ));
    if (xAxis.innerHTML !== markup && !globalThis.__tsI18n?.sameMarkup(xAxis, markup)) xAxis.innerHTML = markup;
  }

  const coverage = snapshot.coverage || {};
  const coveragePercent = Number.isFinite(coverage.coveragePercent)
    ? coverage.coveragePercent.toFixed(1)
    : "0.0";
  const gapCount = Number.isFinite(coverage.filledGapPointCount)
    ? coverage.filledGapPointCount
    : 0;
  const sampleCount = Number.isFinite(coverage.observedSampleCount)
    ? coverage.observedSampleCount
    : observed.length;
  const requestedBucket = Number(snapshot.requestedBucketSeconds) || actualBucket;
  const lowGranularity = snapshot.downsampled === true || actualBucket >= 15;
  const kept = Boolean(state.cacheProvenance?.advancedFlow);
  const showingLastGood = Boolean(state.advancedFlowError);
  setChartText(badge, showingLastGood
    ? "刷新失败 · 显示上次有效曲线"
    : kept ? lastTimeLabel(state.advancedFlowLastSuccess) + (state.advancedFlowLoading ? " · 更新中" : "")
    : hasObserved
      ? "本地精确"
      : hasContinuousCoverage ? "范围内无 Token 事件" : "暂无精确覆盖");
  badge.className = `source-badge ${hasContinuousCoverage && !showingLastGood && !kept ? "exact" : "partial"}`;
  setChartText(meta, `${showingLastGood
    ? `刷新失败：${state.advancedFlowError} · 上次成功 ${lastSuccessLabel(state.advancedFlowLastSuccess)} · `
    : ""}`
    + `${actualBucket} 秒/点${snapshot.downsampled ? `（请求 ${requestedBucket} 秒，服务端保留下采样）` : ""}`
    + ` · ${integer.format(sampleCount)} 个精确样本`
    + ` · 连续覆盖 ${coveragePercent}% · ${integer.format(gapCount)} 个数据缺口（未运行或记录无法核实的时段）`
    + `${coverage.noEventPointCount ? ` · ${integer.format(coverage.noEventPointCount)} 个无事件桶` : ""}`
    + `${lowGranularity ? " · 当前粒度较低，可缩短时间窗或选择更细请求粒度" : ""}`
    + `${showsTrailingUnknown ? ` · ${trailingUnknownLabel}，其后未知` : ""}`);
  meta.title = snapshot.attributionPolicy || "";
  // Not a live region: it is the chart's description, read on focus.
  if (accessibleSummary) {
    accessibleSummary.textContent = hasContinuousCoverage
      ? `实时 Token 流显示 ${integer.format(series.length)} 个系列、`
        + `${integer.format(sampleCount)} 个精确样本；纵轴为每 ${bucketLabel} 桶的 Token，`
        + `刻度 0 至 ${chartAxisLabels(scale, "tokens").at(-1)}。${trailingUnknownDescription}`
      : `当前筛选范围没有连续的精确来源覆盖；来源空档不会显示为零。${trailingUnknownDescription}`;
  }
  const legendMarkup = series.length
    ? series.map(item => `
      <div title="${escapeHtml(item.attribution || snapshot.attributionPolicy || "")}">
        <i class="${lineSeries(item)}${multiple ? ` shape-${slotOf(item)}` : ""}"></i>
        <span>${escapeHtml(item.label || item.key || "未命名")}</span>
        <strong>${formatTokens(item.totalTokens)}</strong>
      </div>`).join("")
    : '<span class="empty-state compact">没有可展示的系列</span>';
  if (legend.innerHTML !== legendMarkup && !globalThis.__tsI18n?.sameMarkup(legend, legendMarkup)) legend.innerHTML = legendMarkup;
  // Keep the bucket the user is reading through a refresh (UX35): the same
  // bucket start is shown again; when it has scrolled out of the window a
  // focused chart moves to the nearest bucket instead of losing the reading.
  const selected = state.advancedFlowSelectedTime;
  if (Number.isFinite(selected) && state.advancedFlowPlot.length) {
    let index = state.advancedFlowPlot.findIndex(bucket => bucket.time === selected);
    if (index < 0 && document.activeElement === chart) {
      index = state.advancedFlowPlot.reduce((best, bucket, at) =>
        Math.abs(bucket.time - selected) < Math.abs(state.advancedFlowPlot[best].time - selected) ? at : best, 0);
    }
    if (index >= 0) advancedFlowShowPoint(state.advancedFlowPlot[index], index);
    else advancedFlowHidePoint();
  } else {
    advancedFlowHidePoint({ keepSelection: Number.isFinite(selected) });
  }
}

function advancedAnalyticsReason(reason) {
  return advancedAnalyticsReasonLabels[reason?.replace(/^insufficient_/, "")]
    || (nonBlank(reason) ? "服务返回：" + reason : "未返回本时段的消耗读数。");
}

// The native runway endpoint remains the source of measured Token speeds and
// observed changes only. All exhaustion times come from the same v2 pace.
function renderQuotaRates(quota) {
  const panel = $("#quota-rate-evidence");
  const labels = { recent: "近 1 小时", intermittent: "近 12 小时", continuous_active: "持续活跃时" };
  const modes = Array.isArray(quota?.modes) ? quota.modes : [];
  const observed = quota?.observedAt ? formatSessionTimestamp(quota.observedAt) : null;
  const reset = quota?.resetsAt ? formatSessionTimestamp(quota.resetsAt) : null;
  const scope = [observed && "截至 " + observed, reset && reset + " 重置",
    Number.isFinite(quota?.sampleCount) && formatInteger(quota.sampleCount) + " 个读数"].filter(Boolean);
  const header = scope.length ? `<div>额度观测 · ${scope.join(" · ")}</div>` : "";
  const lines = modes.map(mode => {
    // The old compatibility endpoint could return an unrelated wall pace.
    // Only a matching source and horizon identify an observed difference.
    const observedSlice = (mode.mode === "recent" && mode.sourceMetric === "officialTrend60m" && mode.horizonMinutes === 60)
      || (mode.mode === "intermittent" && mode.sourceMetric === "officialTrend12h" && mode.horizonMinutes === 720);
    const rate = observedSlice && Number.isFinite(mode.burnPercentPerHour)
      ? mode.burnPercentPerHour.toFixed(2) + " 点/h"
      : mode.reason ? advancedAnalyticsReason(mode.reason) : "未核实该时段的官方读数";
    const last = mode.observationEndedAt ? formatSessionTimestamp(mode.observationEndedAt) : "";
    const facts = [last && "截至 " + last, Number.isFinite(mode.sampleCount) ? formatInteger(mode.sampleCount) + " 个读数" : "",
      Number.isFinite(mode.coverageMinutes) ? "覆盖 " + mode.coverageMinutes.toFixed(1) + " 分钟" : "",
      Number.isFinite(mode.activeIntervalCount) ? mode.activeIntervalCount + " 个消耗段" : ""];
    return `<div><strong>${labels[mode.mode] || "观测速度"}</strong>${escapeHtml(rate)}
      <small>${facts.filter(Boolean).join(" · ")}</small></div>`;
  });
  panel.innerHTML = header + lines.join("") || "未返回同窗额度变化记录";
}

// Keep the all-session burn windows on their original, unfiltered request.
// A session filter also scopes tokenBurn; use only context from that response.
function runwaySessionChoices() {
  const byId = new Map();
  for (const item of [...(state.overview?.activeSessions || []), ...sessionRowsForRender()]) {
    const id = nonBlank(item.sessionId);
    if (!id || !isUserTask(item) || !isRootSession(item)) continue;
    if (item.sourceScope && item.sourceScope !== "active") continue;
    const previous = byId.get(id);
    if (!previous || Date.parse(item.lastEventAt) >= Date.parse(previous.lastEventAt)) byId.set(id,item);
  }
  return [...byId.values()].sort((a,b) => Date.parse(b.lastEventAt)-Date.parse(a.lastEventAt));
}

function syncRunwaySession(refresh = false) {
  if (document.hidden || !token || !advancedAnalyticsCardIsVisible("runway-analytics")) return;
  const picker = $("#runway-session");
  const rows = runwaySessionChoices();
  const filter = state.advancedFlowFilterKind === "sessionId" && nonBlank(state.advancedFlowFilterValue);
  const automatic = filter || rows[0]?.sessionId || "";
  const current = state.runwaySessionId || automatic;
  const labels = new Map(rows.map(row=>[row.sessionId,sessionDisplayTitle(row) + " · " + shortSessionId(row.sessionId)]));
  const label = id => labels.get(id) || shortSessionId(id);
  const autoLabel = filter ? "跟随会话筛选" : "跟随最近主任务";
  const choices = [["",autoLabel + (automatic ? " · "+label(automatic) : "")],
    ...labels];
  if (state.runwaySessionId && !labels.has(current)) choices.push([current,label(current)]);
  const options = choices.map(([id,text])=>`<option value="${escapeHtml(id)}">${escapeHtml(text)}</option>`).join("");
  if (picker.innerHTML !== options && !globalThis.__tsI18n?.sameMarkup(picker, options)) {
    picker.innerHTML = options;
  }
  if (picker.value !== state.runwaySessionId) picker.value = state.runwaySessionId;
  const previous = state.runwayContext;
  if (current !== previous.sessionId) {
    previous.request?.abort();
    // Which main task is the latest one can change every few seconds. A session that was read before has its last
    // reading at once; for a new one the reading of the session before stays, under that session's name.
    const readings = state.runwayReadings ??= new Map();
    state.runwayContext = { sessionId:current, request:null, snapshot:readings.get(current) ?? null, error:null, asked:false,
      before:previous.snapshot ? { label:label(previous.sessionId), snapshot:previous.snapshot } : previous.before };
  }
  const selected = state.runwayContext;
  if (!current) return renderRunwayContext();
  if (selected.request || (!refresh && selected.asked && (selected.snapshot || selected.error))) return;
  void refreshRunwayContext(selected);
}

async function refreshRunwayContext(selected) {
  const controller = new AbortController();
  selected.request = controller;
  selected.asked = true;
  renderRunwayContext();
  try {
    const snapshot = await api(advancedAnalyticsRunwayPath(selected.sessionId),{signal:controller.signal});
    if (selected !== state.runwayContext) return;
    if (snapshot?.context?.sessionId !== selected.sessionId) {
      selected.error = "未返回所选会话的上下文读数";
      return;
    }
    selected.snapshot = snapshot.context;
    selected.error = null;
    const readings = state.runwayReadings ??= new Map();
    readings.delete(selected.sessionId);
    readings.set(selected.sessionId, snapshot.context);
    if (readings.size > 8) readings.delete(readings.keys().next().value);
    saveLastGoodDashboardSlice("runwayContext", { sessionId: selected.sessionId, context: snapshot.context }, "/api/v1/analytics/runway");
  } catch (error) {
    if (selected !== state.runwayContext || apiRequestWasAborted(error)) return;
    selected.error = "会话上下文读取失败";
  } finally {
    selected.request = null;
    if (selected === state.runwayContext) renderRunwayContext();
  }
}

function contextReadingMarkup(context) {
  const {latest, interval = {}, reasonCode, sampleCount, pairCount, coverageMinutes} = context;
  const methods = {point_only:"单对点值", observed_range:"实测极值", order_statistics:"次序统计", no_elapsed_pair:"无异时读数对"};
  const n = Number.isFinite;
  const decimal = value => !n(value) ? "未报告" : value !== 0 && Math.abs(value) < .01
    ? value.toPrecision(2) : value.toLocaleString("zh-CN",{maximumFractionDigits:2});
  const observed = formatSessionTimestamp(latest?.observedAt || context.observationEndedAt);
  const tokens = latest?.contextTokens ?? context.currentContextTokens;
  const limit = latest?.contextWindow ?? context.contextWindow;
  const remaining = latest?.remainingTokens;
  const growth = context.growthTokensPerMinute;
  const rateBand = n(interval.growthLow) && n(interval.growthHigh)
    ? decimal(interval.growthLow) + " 至 " + decimal(interval.growthHigh) + " Token/分" : "";
  const method = methods[interval.method] || "服务未返回区间方法";
  const rank = interval.method === "order_statistics" ? " · 排序位 "+formatInteger(interval.rank) : "";
  const facts = [formatInteger(sampleCount)+" 个读数", "覆盖 "+decimal(coverageMinutes)+" 分钟",
    formatInteger(pairCount)+" 对斜率", method+rank];
  const field = (label,value,note="")=>`<div><span>${label}</span><strong>${value}</strong>${note ? `<small>${note}</small>` : ""}</div>`;
  const reason = context.detail || advancedAnalyticsReason(reasonCode || context.reason);
  return `<div class="context-evidence">
      <span>${context.isStale ? "历史读数 · " : ""}${observed ? "本地 "+observed : "尚无观测时间"}</span>
      <span>${facts.join(" · ")}</span>
    </div>
    <div class="context-metrics">
      ${field("上下文上限（Token）", n(limit) ? formatInteger(limit) : "等待读数")}
      ${field("已占用 Token", n(tokens) ? formatInteger(tokens) : "等待读数")}
      ${field("剩余 Token",n(remaining) ? formatInteger(remaining) : "等待读数")}
      ${field("增长速度（Token/分）",n(growth) ? decimal(growth) : "等待异时读数",rateBand)}
    </div>
    <p class="context-reason" data-reason="${escapeHtml(reasonCode)}">${escapeHtml(reason)}</p>`;
}

function renderRunwayContext() {
  const box = $("#runway-context-reading");
  const {sessionId,request,snapshot,error,before} = state.runwayContext;
  const message = error ? error + (snapshot ? " · 保留该会话上次读数" : "")
    : request ? snapshot ? "正在更新该会话" : "正在读取该会话"
    : sessionId && !snapshot ? "等待恢复会话读取" : "";
  const other = !snapshot && before ? `以下为上一会话的读数：${escapeHtml(before.label)}` : "";
  const reading = snapshot ?? before?.snapshot;
  const kept = reading && reading === state.runwayKept?.snapshot ? lastTimeLabel(state.runwayKept.at) : "";
  const text = [kept, message, other].filter(Boolean).join(" · ");
  box.innerHTML = (text ? `<div class="context-message">${text}</div>` : "")
    + (snapshot || other ? contextReadingMarkup(snapshot ?? before.snapshot) : !sessionId ? "等待最近主任务，或在实时 Token 流按会话 ID 筛选。" : "");
}

function renderAdvancedRunway() {
  const badge = $("#runway-badge");
  const burnContainer = $("#advanced-burn-windows");
  const card = burnContainer?.closest("#capacity-details");
  if (!badge || !burnContainer) return;
  renderRunwayContext();
  const snapshot = state.runway;
  const snapshotMatchesCurrentRequest = Boolean(
    snapshot && state.runwayRequestKey === advancedAnalyticsRunwayPath(),
  );
  if (snapshot && !snapshotMatchesCurrentRequest) {
    badge.textContent = state.runwayError
      ? "刷新失败 · 显示上一范围"
      : "正在更新 · 显示上一范围";
    badge.className = "source-badge partial";
    return;
  }
  if (state.runwayError && !snapshot) {
    badge.textContent = "暂不可用";
    badge.className = "source-badge partial";
    burnContainer.innerHTML =
      `<div class="empty-state compact">速度读取失败：${escapeHtml(state.runwayError)}</div>`;
    card?.classList.add("is-empty-data");
    renderQuotaRates(null);
    return;
  }
  if (!snapshot) {
    badge.textContent = "等待读取";
    badge.className = "source-badge partial";
    card?.classList.add("is-empty-data");
    return;
  }
  const burn = Array.isArray(snapshot.tokenBurn) ? snapshot.tokenBurn : [];
  burnContainer.innerHTML = advancedAnalyticsBurnMinutes.map(windowMinutes => {
    const item = burn.find(candidate => candidate.windowMinutes === windowMinutes) || {};
    const known = item.state === "known";
    return `
      <div class="burn-window ${known ? "known" : "unknown"}"
        title="${escapeHtml(known ? advancedAnalyticsProvenanceLabel(item.provenance) : advancedAnalyticsReason(item.reason))}">
        <span>${windowMinutes} 分钟</span>
        <strong>${formatCompactCardInteger(item.totalTokens)}</strong>
        <small>${Number.isFinite(item.tokensPerMinute)
          ? `${formatCompactCardInteger(item.tokensPerMinute)} / 分钟`
          : escapeHtml(advancedAnalyticsReason(item.reason))}</small>
      </div>`;
  }).join("");
  const minute = burn.find(item => item.windowMinutes === 60)?.tokensPerMinute;
  card?.classList.toggle("is-empty-data", !burn.length && !snapshot.quota);
  const kept = Boolean(state.cacheProvenance?.runway);
  badge.textContent = state.runwayError
    ? "刷新失败 · 上次成功 " + lastSuccessLabel(state.runwayLastSuccess)
    : kept ? lastTimeLabel(state.runwayLastSuccess) + keptAccountRemark("runway") + (state.runwayLoading ? " · 更新中" : "")
    : Number.isFinite(minute) ? "近 60 分钟 " + formatTokens(minute) + " Token/分" : "读取于 " + lastSuccessLabel(state.runwayLastSuccess);
  badge.className = "source-badge " + (state.runwayError || kept ? "partial" : "exact");
  badge.title = state.runwayError || "";
  if (kept && !snapshot.quota) $("#quota-rate-evidence").textContent = "正在读取额度观测";
  else renderQuotaRates(snapshot.quota);
}

function advancedAnalyticsDateValue(date) {
  const year = date.getFullYear();
  const month = String(date.getMonth() + 1).padStart(2, "0");
  const day = String(date.getDate()).padStart(2, "0");
  return `${year}-${month}-${day}`;
}

function advancedAnalyticsDateTimeLocalValue(date) {
  const pad = value => String(value).padStart(2, "0");
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`
    + `T${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

function advancedAnalyticsParseLocalDate(value) {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value || "");
  if (!match) return null;
  const date = new Date(
    Number(match[1]),
    Number(match[2]) - 1,
    Number(match[3]),
    0,
    0,
    0,
    0,
  );
  return date.getFullYear() === Number(match[1])
    && date.getMonth() === Number(match[2]) - 1
    && date.getDate() === Number(match[3])
    ? date
    : null;
}

function advancedAnalyticsReportPath() {
  const from = advancedAnalyticsParseLocalDate($("#usage-report-from").value);
  const inclusiveTo = advancedAnalyticsParseLocalDate($("#usage-report-to").value);
  if (!from || !inclusiveTo) throw new Error("请选择有效的开始与结束日期");
  const to = new Date(inclusiveTo);
  to.setDate(to.getDate() + 1);
  if (from >= to) throw new Error("开始日期必须早于或等于结束日期");
  const parameters = new URLSearchParams({
    from: from.toISOString(),
    to: to.toISOString(),
    period: $("#usage-report-period").value,
    groupBy: $("#usage-report-group").value,
    dimensionLimit: "50",
    rowLimit: "500",
    tz: localZone(),
  });
  advancedAnalyticsApplyFilter(
    parameters,
    $("#usage-report-filter-kind").value,
    $("#usage-report-filter-value").value,
  );
  return `/api/v1/reports/usage?${parameters}`;
}

// The last report stays, together with the path it was made for, until another one is there. Only that pair can be
// exported, and not while the page is waiting for a newer one.
async function refreshUsageReport() {
  if (!token) return;
  const revision = ++state.usageReportRevision;
  let path;
  try {
    path = advancedAnalyticsReportPath();
  } catch (error) {
    state.usageReportLoading = false;
    state.usageReportError = error.message;
    state.usageReportAsked = null;
    renderAdvancedUsageReport();
    return;
  }
  state.usageReportLoading = true;
  state.usageReportError = null;
  state.usageReportAsked = { path, at: Date.now() };
  renderAdvancedUsageReport();
  for (const step of waitSteps) setTimeout(() => {
    if (revision === state.usageReportRevision && state.usageReportLoading) renderAdvancedUsageReport();
  }, step);
  try {
    const report = await api(path);
    if (revision !== state.usageReportRevision) return;
    // Commit the payload and its export path together. A response for older
    // controls can never pair with the latest path.
    state.usageReport = report;
    state.usageReportPath = path;
    state.usageReportLastSuccess = new Date();
    state.usageReportError = null;
  } catch (error) {
    if (revision !== state.usageReportRevision) return;
    state.usageReportError = String(error.message || error);
  } finally {
    if (revision === state.usageReportRevision) {
      state.usageReportLoading = false;
      renderAdvancedUsageReport();
    }
  }
}

function advancedAnalyticsCoverageLabel(value) {
  const normalized = String(value || "").split("+").filter(Boolean);
  if (!normalized.length) return "已观测";
  return normalized.map(sessionCoverageLabel).join(" + ");
}

function advancedAnalyticsReportPeriodLabel(row, period) {
  const start = new Date(row.periodStart);
  const end = new Date(row.periodEnd);
  if (!Number.isFinite(start.getTime()) || !Number.isFinite(end.getTime())) {
    return "未知";
  }
  const date = value => value.toLocaleDateString(
    "zh-CN",
    { year: "numeric", month: "2-digit", day: "2-digit" },
  );
  if (period === "month") {
    return start.toLocaleDateString("zh-CN", { year: "numeric", month: "long" });
  }
  if (period === "week") {
    return `${date(start)} – ${date(new Date(end.getTime() - 1))}`;
  }
  if (period === "total") {
    return `${date(start)} – ${date(new Date(end.getTime() - 1))}`;
  }
  return date(start);
}

function advancedAnalyticsCollapseTechnicalReportRows(reportRows, groupBy) {
  if (!["session", "project"].includes(String(groupBy || "").toLowerCase())) {
    return { rows: reportRows, collapsedRows: 0, summaryRows: 0 };
  }
  const periods = new Map();
  reportRows.forEach(row => {
    const key = `${row.periodStart || ""}|${row.periodEnd || ""}`;
    if (!periods.has(key)) periods.set(key, []);
    periods.get(key).push(row);
  });
  const displayRows = [];
  let collapsedRows = 0;
  let summaryRows = 0;
  periods.forEach(periodRows => {
    const technicalRows = periodRows.filter(row =>
      (Number(row.sessionCount) || 0) === 0
      && (Number(row.technicalTaskCount) || 0) > 0);
    if (!technicalRows.length) {
      displayRows.push(...periodRows);
      return;
    }
    displayRows.push(...periodRows.filter(row => !technicalRows.includes(row)));
    const first = technicalRows[0];
    const sum = field => technicalRows.every(row => Number.isFinite(row[field]))
      ? technicalRows.reduce((total, row) => total + row[field], 0) : null;
    const coverage = [...new Set(technicalRows.flatMap(row =>
      String(row.coverage || "").split("+").filter(Boolean)))].join("+");
    const totalTokens = sum("totalTokens");
    displayRows.push({
      ...first,
      dimensionKey: `technical:collapsed:${first.periodStart || summaryRows}`,
      dimensionLabel: "后台活动（已折叠明细）",
      inputTokens: sum("inputTokens"),
      cachedInputTokens: sum("cachedInputTokens"),
      cacheWriteInputTokens: sum("cacheWriteInputTokens"),
      outputTokens: sum("outputTokens"),
      reasoningOutputTokens: sum("reasoningOutputTokens"),
      totalTokens,
      sampleCount: sum("sampleCount"),
      sessionCount: 0,
      technicalTaskCount: sum("technicalTaskCount"),
      auxiliarySessionCount: sum("auxiliarySessionCount"),
      coverage,
      collapsedTechnicalRowCount: technicalRows.length,
    });
    collapsedRows += technicalRows.length;
    summaryRows += 1;
  });
  return { rows: displayRows, collapsedRows, summaryRows };
}

function renderAdvancedUsageReport() {
  const badge = $("#usage-report-badge");
  const meta = $("#usage-report-meta");
  const summary = $("#usage-report-summary");
  const rows = $("#usage-report-rows");
  const jsonButton = $("#usage-report-json");
  const csvButton = $("#usage-report-csv");
  if (!badge || !meta || !summary || !rows || !jsonButton || !csvButton) return;
  const reportReady = Boolean(
    !state.usageReportLoading
    && !state.usageReportError
    && state.usageReport
    && state.usageReportPath,
  );
  jsonButton.disabled = !reportReady;
  csvButton.disabled = !reportReady;
  const report = state.usageReport;
  if (!report && state.usageReportError) {
    badge.textContent = "暂不可用";
    badge.className = "source-badge partial";
    meta.textContent = `报表生成失败：${state.usageReportError}`;
    summary.innerHTML = `
      <div><span>总 Token</span><strong>未知</strong></div>
      <div><span>任务</span><strong>未知</strong></div>
      <div><span>时区</span><strong>未知</strong></div>`;
    rows.innerHTML =
      `<tr><td colspan="8" class="empty-state compact">${escapeHtml(state.usageReportError)}</td></tr>`;
    return;
  }
  if (!report && state.usageReportLoading) {
    badge.textContent = "正在生成";
    badge.className = "source-badge partial";
    meta.textContent = "正在按本地日期边界生成报表…";
    summary.innerHTML = `
      <div><span>总 Token</span><strong>未知</strong></div>
      <div><span>任务</span><strong>未知</strong></div>
      <div><span>时区</span><strong>未知</strong></div>`;
    rows.innerHTML =
      '<tr><td colspan="8" class="empty-state compact">正在生成最新条件对应的报表…</td></tr>';
    return;
  }
  if (!report) return;
  const madeAt = lastSuccessLabel(state.usageReportLastSuccess);
  const otherReport = (state.usageReportLoading || state.usageReportError) && state.usageReportPath !== state.usageReportAsked?.path;
  const notice = state.usageReportError ? `报表生成失败：${state.usageReportError} · 仍为 ${madeAt} 的上一份报表`
    : otherReport ? `正在生成最新条件对应的报表 · 当前仍为 ${madeAt} 的上一份报表` : "";
  const totals = report.totals || {};
  const reportRows = Array.isArray(report.rows) ? report.rows : [];
  const technicalPresentation =
    advancedAnalyticsCollapseTechnicalReportRows(reportRows, report.groupBy);
  const displayRows = technicalPresentation.rows;
  badge.textContent = state.usageReportError ? otherReport ? "刷新失败 · 显示上一范围" : "更新失败"
    : otherReport ? "正在更新 · 显示上一范围"
    : state.usageReportLoading && waitNote(Date.now() - state.usageReportAsked.at, madeAt)
      || (report.truncated ? "精确数据 · 已截断" : "本地精确");
  badge.className = `source-badge ${report.truncated || notice ? "partial" : "exact"}`;
  meta.textContent =
    (notice && notice + " · ")
    + `${report.timeZone || "UTC"} · ${displayRows.length} 行`
    + ` · ${report.truncated ? "已达服务端行/维度上限" : "未截断"}`
    + (technicalPresentation.collapsedRows
      ? ` · 页面将 ${technicalPresentation.collapsedRows} 条纯技术明细折叠为 ${technicalPresentation.summaryRows} 行；下载保留原始分组`
      : "");
  meta.title = report.attributionPolicy || "";
  summary.innerHTML = `
    <div><span>总 Token</span><strong>${formatTokens(totals.totalTokens)}</strong></div>
    <div><span>任务</span><strong>${formatInteger(totals.sessionCount)}</strong>
      <small>${formatInteger(totals.auxiliarySessionCount)} 条后台活动已归并 · ${formatInteger(totals.technicalTaskCount)} 个未归属后台任务</small></div>
    <div><span>时区</span><strong>${escapeHtml(report.timeZone || "UTC")}</strong></div>`;
  rows.innerHTML = displayRows.length
    ? displayRows.map(row => {
      const isTechnicalSummary =
        String(row.dimensionKey || "").startsWith("technical:collapsed:");
      const dimensionDetail = isTechnicalSummary
        ? `${formatInteger(row.technicalTaskCount)} 个未归属后台任务 · `
          + `${formatInteger(row.auxiliarySessionCount)} 条后台活动 · `
          + `Token 未删除，下载保留 ${formatInteger(row.collapsedTechnicalRowCount)} 条原始分组`
        : `${formatInteger(row.sessionCount)} 个任务`
          + `${row.technicalTaskCount ? ` · ${integer.format(row.technicalTaskCount)} 个未归属后台任务` : ""}`
          + `${row.auxiliarySessionCount ? ` · ${integer.format(row.auxiliarySessionCount)} 条后台活动已归并` : ""}`;
      return `
      <tr>
        <td>${escapeHtml(advancedAnalyticsReportPeriodLabel(row, report.period))}</td>
        <td title="${escapeHtml(isTechnicalSummary ? "后台活动汇总" : row.dimensionKey || "")}"><strong>${escapeHtml(row.dimensionLabel || "未命名")}</strong>
          <small>${escapeHtml(dimensionDetail)}</small></td>
        <td>${formatTokens(row.inputTokens)}</td>
        <td>${formatTokens(row.cachedInputTokens)}</td>
        <td>${formatTokens(row.outputTokens)}</td>
        <td>${formatTokens(row.reasoningOutputTokens)}</td>
        <td><strong>${formatTokens(row.totalTokens)}</strong></td>
        <td><span class="report-coverage">${escapeHtml(advancedAnalyticsCoverageLabel(row.coverage))}</span></td>
      </tr>`;
    }).join("")
    : '<tr><td colspan="8" class="empty-state compact">该范围没有精确 Token 增量。</td></tr>';
}

function advancedAnalyticsDownload(blob, filename) {
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement("a");
  anchor.href = url;
  anchor.download = filename;
  document.body.append(anchor);
  anchor.click();
  anchor.remove();
  setTimeout(() => URL.revokeObjectURL(url), 0);
}

async function advancedAnalyticsDownloadCsv() {
  if (
    state.usageReportLoading
    || state.usageReportError
    || !state.usageReport
    || !state.usageReportPath
  ) return;
  const button = $("#usage-report-csv");
  const committedPath = state.usageReportPath;
  let outcomeMessage = null;
  button.disabled = true;
  try {
    const response = await fetch(`${committedPath}&format=csv`, {
      headers: { "X-TokenScope-Token": token },
    });
    if (!response.ok) throw new Error(`${response.status} ${response.statusText}`);
    advancedAnalyticsDownload(
      await response.blob(),
      `tokenscope-usage-${advancedAnalyticsDateValue(new Date())}.csv`,
    );
    outcomeMessage = "CSV 已按当前过滤条件导出。";
  } catch (error) {
    outcomeMessage = `CSV 下载失败：${error.message}`;
  } finally {
    renderAdvancedUsageReport();
    if (outcomeMessage) $("#usage-report-meta").textContent = outcomeMessage;
  }
}

function quotaHistoryWindowLabel(value) {
  // The history names no length. The limit of the same name on the page does.
  const name = String(value || "").toLowerCase();
  const window = [...state.shownQuota?.rows ?? []].find(([key]) => String(key).toLowerCase() === name)?.[1];
  return quotaWindowLabel(value, window?.windowMinutes);
}

function quotaHistoryRangeSelection() {
  const range = quotaHistoryRanges[state.quotaHistoryRangeKey] || quotaHistoryRanges[90];
  if (Number.isFinite(range.days)) {
    return {
      ...range,
      requestDays: range.days,
      start: null,
      end: null,
      error: null,
    };
  }
  const from = advancedAnalyticsParseLocalDate(state.quotaHistoryCustomFrom);
  const inclusiveTo = advancedAnalyticsParseLocalDate(state.quotaHistoryCustomTo);
  if (!from || !inclusiveTo) {
    return { ...range, error: "请选择有效的开始与结束日期" };
  }
  const today = new Date();
  today.setHours(0, 0, 0, 0);
  if (from > inclusiveTo) {
    return { ...range, error: "开始日期必须早于或等于结束日期" };
  }
  if (inclusiveTo > today) {
    return { ...range, error: "结束日期不能晚于今天" };
  }
  const oldest = new Date(today);
  oldest.setDate(oldest.getDate() - 365);
  if (from < oldest) {
    return { ...range, error: "额度历史目前最多支持最近 366 天" };
  }
  const exclusiveTo = new Date(inclusiveTo);
  exclusiveTo.setDate(exclusiveTo.getDate() + 1);
  const end = Math.min(exclusiveTo.getTime(), Date.now());
  if (from.getTime() >= end) {
    return { ...range, error: "当前日期范围内还没有可展示的时间" };
  }
  return {
    ...range,
    requestDays: Math.max(
      1,
      Math.min(366, Math.ceil((Date.now() - from.getTime()) / 86400000)),
    ),
    start: from.getTime(),
    end,
    includeEnd: end < exclusiveTo.getTime(),
    label: `${state.quotaHistoryCustomFrom} 至 ${state.quotaHistoryCustomTo}`,
    error: null,
  };
}

function quotaHistorySelectionRequestKey(range) {
  return state.quotaHistoryRangeKey === "custom"
    ? `custom:${state.quotaHistoryCustomFrom}:${state.quotaHistoryCustomTo}:${range.requestDays}`
    : `range:${state.quotaHistoryRangeKey}:${range.requestDays}`;
}

function quotaHistoryLinearPathData(points) {
  if (!points.length) return "";
  let data = `M${points[0].x.toFixed(2)},${points[0].y.toFixed(2)}`;
  for (let index = 1; index < points.length; index += 1) {
    const current = points[index];
    data += ` L${current.x.toFixed(2)},${current.y.toFixed(2)}`;
  }
  return data;
}

function quotaHistorySeriesIdentity(point) {
  const sample = point?.source && typeof point.source === "object"
    ? point.source
    : point;
  const seriesKey = String(sample?.seriesKey || "").trim();
  if (seriesKey) return `series:${seriesKey}`;
  const source = String(sample?.source || "unknown").trim();
  const provenance = String(sample?.provenance || "unknown").trim();
  return `legacy:${source}:${provenance}`;
}

function currentQuotaWindowAccount() {
  const win = liveQuota.current?.windows?.find(w => w.windowName === state.quotaHistoryWindow);
  return !win || win.isLastGood || win.isStale || win.hasConflict || win.waiting || state.overviewError
    ? null : cycleAccount(win);
}

function quotaHistoryDisplayDomain(points, requestedStart, requestedEnd) {
  const requestedDuration = requestedEnd - requestedStart;
  const times = points.map(point => Number(point.time)).filter(Number.isFinite);
  if (!times.length || !Number.isFinite(requestedDuration) || requestedDuration <= 0) {
    return { start: requestedStart, end: requestedEnd, narrowed: false };
  }
  const availableStart = Math.min(...times);
  const availableEnd = Math.max(...times);
  const availableDuration = Math.max(0, availableEnd - availableStart);
  if (availableDuration > requestedDuration * .75) {
    return { start: requestedStart, end: requestedEnd, narrowed: false };
  }
  const padding = Math.max(
    Math.min(6 * 60 * 60 * 1000, requestedDuration * .02),
    availableDuration * .1,
    60 * 1000,
  );
  let start = Math.max(requestedStart, availableStart - padding);
  let end = Math.min(requestedEnd, availableEnd + padding);
  if (end <= start) {
    start = Math.max(requestedStart, availableStart - padding);
    end = Math.min(requestedEnd, availableStart + padding);
  }
  return {
    start,
    end,
    narrowed: true,
    availableStart,
    availableEnd,
    availableDuration,
  };
}

function quotaHistoryBreakAtResets(points, resetEvents) {
  const resets = resetEvents.map(item => Number(item.time))
    .filter(Number.isFinite)
    .sort((left, right) => left - right);
  return points.map((point, index) => {
    if (!index) return point;
    const previous = points[index - 1];
    const crossesReset = resets.some(time => time > previous.time && time <= point.time);
    // Quota history contains minute observations, not continuous samples.
    const unobserved = quotaHistoryHasGap(previous.time, point.time, point.source.continuousSince);
    if (!crossesReset && !unobserved) return point;
    return {
      ...point,
      source: { ...point.source, breakBefore: true },
    };
  });
}

function quotaHistoryAvailableSpanLabel(domain) {
  if (!domain.narrowed) return "";
  const minutes = Math.max(1, Math.round(domain.availableDuration / 60000));
  const span = minutes >= 1440
    ? `${(minutes / 1440).toFixed(minutes % 1440 ? 1 : 0)} 天`
    : minutes >= 60
      ? `${(minutes / 60).toFixed(minutes % 60 ? 1 : 0)} 小时`
      : `${minutes} 分钟`;
  return ` · 可用跨度 ${span}，横轴已聚焦实际观测范围`;
}

function quotaHistoryDisplayBudget(chartWidth, start, end) {
  const width = Number.isFinite(chartWidth) && chartWidth > 0
    ? chartWidth
    : 900;
  const durationDays = Number.isFinite(start) && Number.isFinite(end) && end > start
    ? (end - start) / 86400000
    : 90;
  const pointsPerPixel = durationDays <= 1.5
    ? 1.35
    : durationDays <= 7.5
      ? 1
      : durationDays <= 31
        ? .72
        : durationDays <= 90
          ? .55
          : .42;
  return Math.max(180, Math.min(1200, Math.round(width * pointsPerPixel)));
}

function quotaHistorySplitSegments(points) {
  const segments = [];
  const activeSegments = new Map();
  points.forEach(point => {
    const identity = quotaHistorySeriesIdentity(point);
    let segment = activeSegments.get(identity);
    const sample = point?.source && typeof point.source === "object"
      ? point.source
      : point;
    if (!segment || sample?.breakBefore === true) {
      segment = [];
      segments.push(segment);
      activeSegments.set(identity, segment);
    }
    segment.push(point);
  });
  return segments;
}

function quotaHistorySeriesCandidates(points) {
  const official = points.filter(point =>
    String(point?.source || "").toLowerCase() === "codex_app_server_v2");
  const scopedOfficial = official.filter(point =>
    String(point?.seriesKey || "").trim().length > 0);
  // Keep the approved official series whenever it is available. Local
  // readings in its gaps are selected and displayed separately.
  return scopedOfficial.length ? scopedOfficial : official.length ? official
    : points.filter(point => point.source === "codex_jsonl" && !point.seriesKey);
}

function quotaHistorySelectPreferredSeries(points) {
  const candidates = quotaHistorySeriesCandidates(points)
    .sort((left, right) => Number(left.time) - Number(right.time));
  if (!candidates.length) return [];
  const currentIdentity = quotaHistorySeriesIdentity(candidates.at(-1));
  return candidates.filter(point =>
    quotaHistorySeriesIdentity(point) === currentIdentity);
}

function quotaHistoryDownsampleSegment(points, targetCount) {
  if (targetCount <= 0 || !points.length) return [];
  if (points.length <= targetCount) return [...points];
  if (targetCount === 1) {
    return [points[0].source?.breakBefore === true ? points[0] : points.at(-1)];
  }
  if (targetCount === 2) return [points[0], points.at(-1)];
  if (targetCount === 3) {
    const first = points[0];
    const last = points.at(-1);
    const duration = Math.max(1, last.x - first.x);
    const middle = points.slice(1, -1).reduce((best, point) => {
      const expectedY = first.y + (last.y - first.y) * (point.x - first.x) / duration;
      const distance = Math.abs(point.y - expectedY);
      return !best || distance > best.distance ? { point, distance } : best;
    }, null)?.point || points[Math.floor(points.length / 2)];
    return [first, middle, last];
  }

  const bucketCount = Math.max(1, Math.floor((targetCount - 2) / 2));
  const interiorLength = points.length - 2;
  const selected = [points[0]];
  for (let bucket = 0; bucket < bucketCount; bucket += 1) {
    const from = 1 + Math.floor(interiorLength * bucket / bucketCount);
    const to = 1 + Math.floor(interiorLength * (bucket + 1) / bucketCount);
    const bucketPoints = points.slice(from, Math.max(from + 1, to));
    const lowest = bucketPoints.reduce(
      (best, point) => point.y < best.y ? point : best,
      bucketPoints[0],
    );
    const highest = bucketPoints.reduce(
      (best, point) => point.y > best.y ? point : best,
      bucketPoints[0],
    );
    if (lowest === highest) {
      selected.push(lowest);
    } else if (lowest.x < highest.x) {
      selected.push(lowest, highest);
    } else {
      selected.push(highest, lowest);
    }
  }
  selected.push(points.at(-1));
  return selected;
}

function quotaHistoryAllocateSegmentBudgets(segments, budget) {
  const totalPoints = segments.reduce((sum, segment) => sum + segment.length, 0);
  const target = Math.max(
    0,
    Math.min(totalPoints, Number.isFinite(budget) ? Math.floor(budget) : totalPoints),
  );
  const allocations = segments.map(() => 0);
  if (!target) return allocations;

  // Keep every real continuity segment visible when the display budget permits it.
  for (let index = 0; index < segments.length && index < target; index += 1) {
    allocations[index] = 1;
  }

  // A second point preserves both endpoints. Remaining points are assigned by
  // current sampling density, which keeps large series useful without allowing
  // per-segment rounding to exceed the shared chart budget.
  let remaining = target - allocations.reduce((sum, value) => sum + value, 0);
  while (remaining > 0) {
    let selectedIndex = -1;
    let selectedScore = -1;
    for (let index = 0; index < segments.length; index += 1) {
      if (allocations[index] >= segments[index].length) continue;
      const needsEndpoint = allocations[index] === 1 && segments[index].length > 1;
      const score = needsEndpoint
        ? Number.MAX_SAFE_INTEGER + segments[index].length
        : segments[index].length / (allocations[index] + 1);
      if (score > selectedScore) {
        selectedScore = score;
        selectedIndex = index;
      }
    }
    if (selectedIndex < 0) break;
    allocations[selectedIndex] += 1;
    remaining -= 1;
  }
  return allocations;
}

function quotaHistoryDisplayPoints(points, budget) {
  if (points.length <= budget) return [...points];
  const segments = quotaHistorySplitSegments(points);
  const allocations = quotaHistoryAllocateSegmentBudgets(segments, budget);
  return segments
    .flatMap((segment, index) => quotaHistoryDownsampleSegment(
      segment,
      allocations[index],
    ))
    .sort((left, right) => left.x - right.x || (left.time || 0) - (right.time || 0));
}

function quotaHistoryClusterResetEvents(events, start, end, chartWidth) {
  if (!events.length || !Number.isFinite(start) || !Number.isFinite(end) || end <= start) {
    return [];
  }
  const width = Number.isFinite(chartWidth) && chartWidth > 0 ? chartWidth : 900;
  const durationDays = (end - start) / 86400000;
  const rangeDensity = durationDays <= 7
    ? 1
    : durationDays <= 31
      ? .85
      : durationDays <= 90
        ? .7
        : .6;
  const maximumAnchors = Math.max(
    6,
    Math.min(36, Math.floor(width / 36 * rangeDensity)),
  );
  const buckets = new Map();
  [...events].sort((left, right) => left.time - right.time).forEach(item => {
    const ratio = Math.max(0, Math.min(1, (item.time - start) / (end - start)));
    const bucket = Math.min(maximumAnchors - 1, Math.floor(ratio * maximumAnchors));
    if (!buckets.has(bucket)) buckets.set(bucket, []);
    buckets.get(bucket).push(item);
  });
  return [...buckets.values()].map(items => ({
    count: items.length,
    firstTime: items[0].time,
    lastTime: items.at(-1).time,
    time: items.reduce((sum, item) => sum + item.time, 0) / items.length,
    items,
  })).sort((left, right) => left.time - right.time);
}

function quotaHistorySegmentedPathData(points) {
  return quotaHistorySplitSegments(points)
    .map(quotaHistoryLinearPathData)
    .filter(Boolean)
    .join(" ");
}

function clearQuotaHistoryHover() {
  state.quotaHistoryHover = null;
  $("#quota-history-chart .quota-history-crosshair")?.setAttribute("hidden", "");
  const point = $("#quota-history-chart .quota-history-point");
  if (point) point.hidden = true;
  const tooltip = $("#quota-history-tooltip");
  if (tooltip) {
    setPlotReadout(tooltip, false);
    // The chart can still reference a hidden description.
    if (tooltip.innerHTML) tooltip.innerHTML = "";
  }
}

function legacyQuotaWindow() {
  const snapshot = state.quotaHistory;
  return snapshot?.legacyWindows?.includes(state.quotaHistoryWindow)
    || ((state.cacheProvenance?.quotaHistory || state.quotaHistoryUnconfirmed)
      && !Array.isArray(snapshot?.accountRuns));
}

function showQuotaHistoryPoint(point) {
  if (!point) {
    clearQuotaHistoryHover();
    return;
  }
  state.quotaHistoryHover = point;
  const crosshair = $("#quota-history-chart .quota-history-crosshair");
  crosshair?.removeAttribute("hidden");
  crosshair?.setAttribute("x1", point.x.toFixed(2));
  crosshair?.setAttribute("x2", point.x.toFixed(2));
  const marker = $("#quota-history-chart .quota-history-point");
  if (marker) {
    marker.style.left = `${point.x / 900 * 100}%`;
    marker.style.top = `${point.y / 260 * 100}%`;
    marker.hidden = false;
  }
  const tooltip = $("#quota-history-tooltip");
  if (!tooltip) return;
  tooltip.innerHTML = quotaHistoryReadout(point, quotaReadingEvents(point.time));
  setPlotReadout(tooltip, true);
}

function showQuotaHistoryGap(before, after, targetX) {
  state.quotaHistoryHover = null;
  const crosshair = $("#quota-history-chart .quota-history-crosshair");
  crosshair?.removeAttribute("hidden");
  crosshair?.setAttribute("x1", targetX.toFixed(2));
  crosshair?.setAttribute("x2", targetX.toFixed(2));
  const marker = $("#quota-history-chart .quota-history-point");
  if (marker) marker.hidden = true;
  const tooltip = $("#quota-history-tooltip");
  if (!tooltip) return;
  // The cursor lies strictly between these two x positions. Only the time
  // follows it. The percentages below are the two actual observations.
  const atTime = Math.round(before.time + (after.time - before.time) * (targetX - before.x) / (after.x - before.x));
  const spanHours = (after.time - before.time) / 3600000;
  const spanText = spanHours >= 24
    ? `${(spanHours / 24).toFixed(1)} 天`
    : spanHours >= 1
      ? `${spanHours.toFixed(1)} 小时`
      : `${Math.max(1, Math.round((after.time - before.time) / 60000))} 分钟`;
  const beforeRem = Number(before.source.remainingPercent);
  const afterRem = Number(after.source.remainingPercent);
  const deltaText = Number.isFinite(beforeRem) && Number.isFinite(afterRem)
    ? `（剩余 ${beforeRem.toFixed(1)}% → ${afterRem.toFixed(1)}%）`
    : "";
  tooltip.innerHTML = `<strong>${escapeHtml(formatChartInstant(atTime))} · 缺采断档</strong>`
    + `<b>无观测读数</b>`
    + `<span>断档区间 ${escapeHtml(formatChartInstant(before.time))} 至 ${escapeHtml(formatChartInstant(after.time))}（约 ${escapeHtml(spanText)}）${escapeHtml(deltaText)}</span>`
    + `<small>期间无可用观测，不插值补点</small>`;
  setPlotReadout(tooltip, true);
}

// Samples visit the sorted plot in order, so each event list is walked once.
// An individual selection starts with its own cursor.
function quotaReadingEvents(time, cursor = {}) {
  const events = state.quotaHistoryBoundaries;
  function around(kind) {
    const list = events?.[kind];
    if (!list?.length) return {};
    let index = cursor[kind] ?? 0;
    while (list[index]?.time < time) index++;
    cursor[kind] = index;
    const here = list[index]?.time === time ? list[index] : null;
    while (list[index]?.time === time) index++;
    return { here, next: list[index] };
  }
  const official = around("official"), pending = around("unverified");
  return { officialHere: official.here, nextOfficial: official.next, pendingHere: pending.here,
    nextPending: pending.next, nextLocal: around("local").next };
}

function quotaHistoryReadout(point, { officialHere, nextOfficial, pendingHere, nextPending, nextLocal }, instant = formatChartInstant) {
  // A historical reading keeps the instants it had (I18): when it was
  // observed, the reset target reported at that moment, and the boundary
  // actually observed after it. Nothing is a countdown from "now".
  const reportedReset = Date.parse(point.source.resetsAt);
  const boundary = point.localBoundary;
  const local = point.source.source === "codex_jsonl";
  const legacy = !local && legacyQuotaWindow();
  const unverifiedAccount = !local && !legacy && Boolean(point.unverifiedAccount);
  const usedPercent = Number(point.source.usedPercent);
  const facts = [];
  if (officialHere && !local) {
    const reset = legacy ? "重置记录（账户未核实）" : "本读数检出账户确认重置";
    facts.push(`${reset} · 已用 ${Number(officialHere.beforeUsedPercent)}% → ${Number(officialHere.afterUsedPercent)}%`);
  }
  if (pendingHere && !local) facts.push("此处的重置记录归属待核实");
  if (unverifiedAccount) facts.push("该读数无登录凭证，不计入账户确认重置");
  const reportedBy = officialHere ? "新窗" : "当时";
  facts.push(Number.isFinite(reportedReset)
    ? `${reportedBy}报告的重置目标：${instant(reportedReset)}`
    : `${reportedBy}未报告重置目标`);
  if (!local) {
    if (legacy) {
      // Old records have no account proof. A nearer pending event must
      // not be skipped when naming the next record in that window.
      if (nextPending && (!nextOfficial || nextPending.time <= nextOfficial.time))
        facts.push(`下一条重置记录 · ${instant(nextPending.time)}（归属待核实）`);
      else if (nextOfficial) facts.push(`下一条重置记录 · ${instant(nextOfficial.time)}`);
      else if (!pendingHere) facts.push("所选范围内其后未见重置记录");
    } else {
      if (nextPending) facts.push(`其后有重置记录归属待核实 · ${instant(nextPending.time)}`);
      if (nextOfficial) facts.push(`下次确认重置：${instant(nextOfficial.time)} 检出`);
      else if (!nextPending && !pendingHere) facts.push("所选范围内其后未见账户确认重置");
    }
  }
  if (nextLocal) {
    const previous = Date.parse(nextLocal.previousObservedAt);
    facts.push(`其后本机换窗：${Number.isFinite(previous)
      ? `${instant(previous)} 至 ${instant(nextLocal.time)} 之间`
      : `${instant(nextLocal.time)} 观测`}（账户未核实）`);
  } else if (local) {
    facts.push("所选范围内其后未见本机换窗");
  }
  return `<strong>${escapeHtml(instant(point.time, { seconds: local }))} 观测 · 本地时间</strong>`
    + `<b>剩余 ${Number(point.source.remainingPercent).toFixed(1)}%`
    + `${Number.isFinite(usedPercent) ? ` · 已用 ${usedPercent.toFixed(1)}%` : ""}</b>`
    + (boundary
      ? `<span>本机换窗 · 已用 ${Number(boundary.beforeUsedPercent)}% → ${Number(boundary.afterUsedPercent)}%</span>`
      : "")
    + facts.map(fact => `<span>${escapeHtml(fact)}</span>`).join("")
    + `<small>来源：${escapeHtml(quotaSourceLabel(point.source.source))}${local || legacy ? "（账户未核实）" : unverifiedAccount ? "（登录未核实）" : ""}</small>`;
}

// A hidden, inert copy of each distinct text layout shares the live readout's
// grid row. Tabular digits have equal widths, but decimal and exponent signs
// and the split around the arrow matter. Let the browser wrap these on resize.
function sizeQuotaHistoryReadout(points) {
  const tip = $("#quota-history-tooltip");
  if (!tip?.parentElement) return;
  let size = tip.parentElement.querySelector(".quota-readout-size");
  const boundaries = state.quotaHistoryBoundaries;
  if (!points.length || !(boundaries?.official.length || boundaries?.local.length || boundaries?.unverified?.length || points.some(point => point.unverifiedAccount))) {
    size?.remove();
    return;
  }

  const rows = new Map(), cursor = {};
  for (const point of points) {
    const events = quotaReadingEvents(point.time, cursor);
    const { officialHere, nextOfficial, pendingHere, nextPending, nextLocal } = events;
    const reset = point.localBoundary || officialHere;
    const shape = [
      point.source.source, !!point.source.resetsAt, !!point.unverifiedAccount, !!officialHere, !!pendingHere,
      !!nextOfficial, !!nextPending, nextPending?.time <= nextOfficial?.time,
      !!nextLocal, !!nextLocal?.previousObservedAt,
      reset && `${Number(reset.beforeUsedPercent)}/${Number(reset.afterUsedPercent)}`.replace(/\d/g, "0"),
    ].join("|");
    const used = Number(point.source.usedPercent);
    const digits = Number(point.source.remainingPercent).toFixed(1).length + (Number.isFinite(used) ? used.toFixed(1).length : 0);
    if (digits > (rows.get(shape)?.digits ?? 0)) rows.set(shape, { point, events, digits });
  }
  // One example of each fixed-width date format is enough for layout.
  const dates = {};
  const stamp = (time, options) => dates[options?.seconds ? "second" : "minute"] ??= formatChartInstant(time, options);
  const html = [...rows.values()].map(({ point, events }) =>
    `<div class="plot-readout">${quotaHistoryReadout(point, events, stamp)}</div>`).join("");
  if (!size) {
    size = document.createElement("div");
    size.className = "quota-readout-size";
    size.inert = true;
    size.setAttribute("aria-hidden", "true");
    tip.after(size);
  }
  if (size.innerHTML !== html && !globalThis.__tsI18n?.sameMarkup(size, html)) size.innerHTML = html;
}

function renderQuotaLocalLegend(readings) {
  const legend = $("#quota-local-readings-legend");
  if (legend) legend.hidden = !readings.length;
}

function clearQuotaLocalLayers(chart) {
  sizeQuotaHistoryReadout([]);
  for (const selector of [".quota-local-markers", ".quota-local-points", ".quota-local-readings"]) {
    const layer = chart.querySelector(selector);
    if (layer) layer.innerHTML = "";
  }
  renderQuotaLocalLegend([]);
}

function renderQuotaHistory() {
  const card = $('[data-card-id="quota-history"]');
  const chart = $("#quota-history-chart");
  const badge = $("#quota-history-badge");
  const meta = $("#quota-history-meta");
  const digest = $("#quota-history-summary");
  const path = chart?.querySelector(".quota-history-line");
  const singleSampleLayer = chart?.querySelector(".quota-history-single-sample");
  const grid = chart?.querySelector(".quota-history-grid");
  const emptyState = chart?.querySelector(".empty-state");
  const resetsLayer = chart?.querySelector(".quota-reset-markers");
  const resetPointsLayer = chart?.querySelector(".quota-reset-points");
  if (
    !card
    || !chart
    || !badge
    || !meta
    || !path
    || !singleSampleLayer
    || !grid
    || !resetsLayer
    || !resetPointsLayer
  ) return;
  let range = quotaHistoryRangeSelection();
  const snapshot = state.quotaHistory;
  const displayRequestKey = quotaHistorySelectionRequestKey(range);
  const priorRange = snapshot && state.quotaHistorySnapshotRequestKey !== displayRequestKey;
  const rangeError = range.error;
  const failure = rangeError || (state.quotaHistoryError ? "读取失败 · 查看详情" : "");
  if (digest && !snapshot) digest.textContent = failure || "额度观测明细";
  function labelPriorRange() {
    if (digest) digest.textContent = failure || "显示上一范围";
    badge.textContent = (rangeError ? "日期无效" : state.quotaHistoryError ? "刷新失败" : "正在更新") + " · 显示上一范围";
    if (state.quotaHistoryLastSuccess) {
      badge.textContent = lastTimeLabel(state.quotaHistoryLastSuccess) + keptAccountRemark("quotaHistory")
        + " · " + badge.textContent;
    }
    badge.className = "source-badge partial";
    meta.textContent = rangeError ? `${rangeError} · 当前曲线仍为上一范围。` : state.quotaHistoryError
      ? `新范围读取失败：${state.quotaHistoryError} · 当前曲线仍为上一范围。`
      : "正在读取新范围 · 当前曲线仍为上一范围。";
  }
  if (priorRange) {
    if (state.quotaHistoryPlotOf === snapshot && state.quotaHistoryDrawnWindow === state.quotaHistoryWindow)
      return labelPriorRange();
    // A login can change while the next date range is loading. Redraw
    // only the surviving windows, against the dates they came from.
    if (state.quotaHistoryDrawnRange) range = state.quotaHistoryDrawnRange;
  }
  if (!snapshot) {
    badge.textContent = state.quotaHistoryError ? "暂不可用" : state.quotaHistoryLoading ? "正在更新" : "等待读取";
    const legend = card.querySelector(".quota-reset-legend")?.nextSibling;
    if (legend) legend.textContent = "账户确认重置";
    badge.className = "source-badge partial";
    meta.textContent = state.quotaHistoryError ? `额度历史读取失败：${state.quotaHistoryError}`
      : state.quotaHistoryLoading ? range.error || `正在加载${range.label} · ${quotaHistoryWindowLabel(state.quotaHistoryWindow)}，完成后显示新范围。`
      : "纵轴显示剩余额度，重置时刻在曲线上标记。";
    setChartText(emptyState, rangeError || (state.quotaHistoryError ? "额度历史没读到，原因在下面的详情里。" : "正在读额度历史…"));
    chart.classList.add("empty");
    path.setAttribute("d", "");
    for (const layer of [grid, singleSampleLayer, resetsLayer, resetPointsLayer,
      $("#quota-history-axis"), $("#quota-history-values"), $("#quota-history-tooltip")]) {
      if (layer) layer.innerHTML = "";
    }
    clearQuotaLocalLayers(chart);
    state.quotaHistoryPlot = [];
    state.quotaHistoryPlotOf = state.quotaHistoryBoundaries = null;
    state.quotaHistoryDrawnRange = state.quotaHistoryDrawnWindow = null;
    clearQuotaHistoryHover();
    return;
  }
  const allPoints = Array.isArray(snapshot.points) ? snapshot.points : [];
  const windows = [...new Set(allPoints
    .map(point => nonBlank(point.windowName))
    .filter(Boolean))]
    .sort((left, right) => {
      const order = value => String(value).toLowerCase() === "primary"
        ? 0
        : String(value).toLowerCase() === "secondary" ? 1 : 2;
      return order(left) - order(right) || left.localeCompare(right, "zh-CN");
    });
  const windowSelect = $("#quota-history-window");
  if (windows.length) {
    if (!windows.some(value =>
      value.toLowerCase() === state.quotaHistoryWindow.toLowerCase())) {
      state.quotaHistoryWindow = windows[0];
    }
    windowSelect.innerHTML = windows.map(value =>
      `<option value="${escapeHtml(value)}">${escapeHtml(quotaHistoryWindowLabel(value))}</option>`,
    ).join("");
    windowSelect.value = windows.find(value =>
      value.toLowerCase() === state.quotaHistoryWindow.toLowerCase())
      || windows[0];
  }
  if (range.error) {
    badge.textContent = "日期无效";
    badge.className = "source-badge partial";
    meta.textContent = range.error;
    setChartText(emptyState, range.error);
    chart.classList.add("empty");
    path.setAttribute("d", "");
    singleSampleLayer.innerHTML = "";
    resetsLayer.innerHTML = "";
    resetPointsLayer.innerHTML = "";
    clearQuotaLocalLayers(chart);
    state.quotaHistoryPlot = [];
    clearQuotaHistoryHover();
    return;
  }
  let unfilteredPoints = allPoints
    .filter(point =>
      String(point.windowName || "").toLowerCase()
        === state.quotaHistoryWindow.toLowerCase())
    .map(point => ({ ...point, time: Date.parse(point.observedAt) }))
    .filter(point =>
      Number.isFinite(point.time)
      && Number.isFinite(point.remainingPercent))
    .sort((left, right) => left.time - right.time);
  // A custom end date may exclude the reading that proves a whole run.
  // Expand it within its window and series before clipping the chart.
  if (unfilteredPoints.some(p => p.continuousSince != null)) {
    unfilteredPoints = quotaHistorySplitSegments(unfilteredPoints).flatMap(expandQuotaCoverage)
      .sort((a, b) => a.time - b.time);
  }
  const bounds = snapshot.windowBounds?.[state.quotaHistoryWindow] ?? snapshot;
  const start = range.start ?? Date.parse(bounds.windowStart);
  const end = range.end ?? Date.parse(bounds.windowEnd);
  const validWindow = Number.isFinite(start) && Number.isFinite(end) && end > start;
  // Exclude the following local midnight, but include the current instant when today is selected.
  const includeEnd = range.end == null || range.includeEnd;
  const inSelection = time => validWindow && time >= start && (time < end || (includeEnd && time === end));
  const windowPoints = unfilteredPoints.filter(point => inSelection(point.time));
  const preferred = quotaHistorySelectPreferredSeries(windowPoints);
  const points = preferred.at(-1)?.source === "codex_app_server_v2"
    ? markServiceBreaks(preferred, state.quotaInterruptions) : preferred;
  const selectedSeriesKey = nonBlank(points.at(-1)?.seriesKey);
  const local = points.at(-1)?.source === "codex_jsonl";
  const supplemental = points.length && !local ? localQuotaGapReadings([points],
    windowPoints.filter(point => point.source === "codex_jsonl" && !point.seriesKey)) : [];
  const events = local ? snapshot.localBoundaries : snapshot.resetEvents;
  const resetEvents = (Array.isArray(events) ? events : [])
    .filter(item => String(item.windowName || "").toLowerCase() === state.quotaHistoryWindow.toLowerCase()
      && (local ? item.source === "codex_jsonl" && !item.seriesKey
        : nonBlank(item.seriesKey) === selectedSeriesKey))
    .map(item => ({ ...item, time: Date.parse(item.observedAt) }))
    .filter(item => inSelection(item.time));
  const boundaryAt = new Map(local ? resetEvents.map(item => [item.time, item]) : []);
  const legacy = !local && legacyQuotaWindow();
  const officialLabel = legacy ? "重置记录（账户未核实）" : "账户确认重置";
  const eventLabel = local ? "本机换窗" : officialLabel;
  const unresolved = local ? [] : (snapshot.unverifiedResets ?? [])
    .filter(item => item.windowName === state.quotaHistoryWindow && nonBlank(item.seriesKey) === selectedSeriesKey)
    .map(item => ({ ...item, time: Date.parse(item.observedAt) }))
    .filter(item => inSelection(item.time)).sort((a, b) => a.time - b.time)
    // Earlier caches repeated a pending marker for every refresh.
    .filter((item, index, rows) => !index || rows[index - 1].time !== item.time);
  const resetCountLabel = legacy && !resetEvents.length && unresolved.length
    ? "" : `${integer.format(resetEvents.length)} 次${eventLabel}`;
  const pendingLabel = unresolved.length
    ? `${integer.format(unresolved.length)} 条重置记录归属待核实 · ${unresolved.length > 1 ? "最近 " : ""}${formatChartInstant(unresolved.at(-1).time)}`
    : "";
  // One key per marker type in both modes: the dashed edge with a filled dot
  // is an account-confirmed reset; a local rollout boundary always uses the
  // dotted edge with an open diamond, whether or not an official series exists.
  const legend = card.querySelector(".quota-reset-legend")?.nextSibling;
  if (legend) legend.textContent = officialLabel;
  const localLegend = card.querySelector(".quota-local-legend-item .quota-local-legend")?.nextSibling;
  if (localLegend) {
    localLegend.textContent = "本机换窗 · 账户未核实";
    if (localLegend.parentElement) localLegend.parentElement.title = local
      ? "本机换窗时，重置目标推进，已用比例回落"
      : "本机换窗不会断开官方曲线，也不计入账户重置";
  }
  // With an official series selected, local rollout boundaries stay on the
  // same time axis as their own marker type: same window name and range,
  // never a break in the official curve and never an account-confirmed reset.
  const parallelLocalEvents = local
    ? []
    : (Array.isArray(snapshot.localBoundaries) ? snapshot.localBoundaries : [])
      .filter(item => String(item.windowName || "").toLowerCase() === state.quotaHistoryWindow.toLowerCase()
        && item.source === "codex_jsonl" && !item.seriesKey)
      .map(item => ({ ...item, time: Date.parse(item.observedAt) }))
      .filter(item => inSelection(item.time))
      .sort((left, right) => left.time - right.time);
  chart.classList.toggle("has-pending-resets", unresolved.length > 0);
  chart.classList.toggle("has-parallel-boundaries", parallelLocalEvents.length > 0);
  state.quotaHistoryBoundaries = {
    official: local ? [] : [...resetEvents].sort((left, right) => left.time - right.time),
    local: local ? [...resetEvents].sort((left, right) => left.time - right.time) : parallelLocalEvents,
    ...(unresolved.length ? { unverified: unresolved } : {}),
  };
  const top = 14;
  const bottom = 220;
  // Focus short movements without removing any observed point or reset.
  // The 20-point minimum keeps a one-point step at or below 5% of the plot.
  let low = 100, high = 0;
  const readings = [...points, ...supplemental];
  for (const point of readings) {
    low = Math.min(low, point.remainingPercent);
    high = Math.max(high, point.remainingPercent);
  }
  const span = readings.length > 1 && high > low && high - low <= 15 ? 20 : 100;
  const offset = Math.max(0, Math.min(100 - span, 5 * Math.round(((high + low - span) / 2) / 5)));
  const scale = { max:span, offset, ticks:[0, span/4, span/2, span*3/4, span] };
  renderChartGridLines(grid, scale, { left: 0, right: 900, top, bottom });
  const displayDomain = quotaHistoryDisplayDomain([...readings, ...resetEvents, ...parallelLocalEvents], start, end);
  const displayStart = displayDomain.start;
  const displayEnd = displayDomain.end;
  renderHistoryAxis(displayStart, displayEnd, (displayEnd - displayStart) / 3600000, scale, true);
  // Label unclaimed official readings in memory during render only so saved
  // snapshots keep their wire rows intact while the UI clearly marks them.
  const verifiedRuns = !local && !legacy && Array.isArray(snapshot.accountRuns)
    ? snapshot.accountRuns
      .filter(run => run?.accountKeySource === "codex_account_id" && run.accountKey
        && String(run.windowName || "").toLowerCase() === state.quotaHistoryWindow.toLowerCase()
        && nonBlank(run.seriesKey) === selectedSeriesKey)
      .map(run => ({ from: Date.parse(run.from), through: Date.parse(run.through) }))
      .filter(run => Number.isFinite(run.from) && Number.isFinite(run.through) && run.from <= run.through)
      .sort((a, b) => a.from - b.from)
    : [];
  // Both lists are in time order, including when stored runs overlap.
  let nextRun = 0, verifiedThrough = -Infinity;
  const unclaimed = time => {
    while (nextRun < verifiedRuns.length && verifiedRuns[nextRun].from <= time)
      verifiedThrough = Math.max(verifiedThrough, verifiedRuns[nextRun++].through);
    return verifiedRuns.length > 0 && time > verifiedThrough;
  };
  const plotPoint = (point, localBoundary, unverifiedAccount = false) => ({
    x: Math.max(0, Math.min(900, (point.time - displayStart) / (displayEnd - displayStart) * 900)),
    y: bottom - (point.remainingPercent - offset) / span * (bottom - top),
    time: point.time,
    source: point,
    localBoundary,
    unverifiedAccount,
  });
  const plottedMain = quotaHistoryBreakAtResets(
    points.map(point => plotPoint(point, boundaryAt.get(point.time), unclaimed(point.time))),
    resetEvents,
  );
  const localBoundaryAt = new Map(parallelLocalEvents.map(item => [item.time, item]));
  const plottedLocal = supplemental.map(point => plotPoint(point, localBoundaryAt.get(point.time)));
  const plotted = [...plottedMain, ...plottedLocal].sort((a, b) => a.time - b.time);
  const visibleResetEvents = resetEvents.filter(item =>
    item.time >= displayStart && item.time <= displayEnd);
  const chartWidth = chart.getBoundingClientRect?.().width || chart.clientWidth || 900;
  state.quotaHistoryRenderedWidth = chartWidth;
  const displayBudget = quotaHistoryDisplayBudget(chartWidth, displayStart, displayEnd);
  const displayPlotted = quotaHistoryDisplayPoints(plottedMain, displayBudget);
  const displayLocal = quotaHistoryDisplayPoints(plottedLocal, displayBudget);
  const localReadingsLayer = chart.querySelector(".quota-local-readings");
  if (localReadingsLayer) {
    localReadingsLayer.innerHTML = displayLocal.length
      ? `<path d="${quotaHistorySegmentedPathData(displayLocal)}"></path>`
        + quotaHistorySplitSegments(displayLocal).filter(segment => segment.length === 1)
          .map(([p]) => `<circle cx="${p.x.toFixed(2)}" cy="${p.y.toFixed(2)}" r=".1"></circle>`).join("")
      : "";
  }
  renderQuotaLocalLegend(displayLocal);
  const resetClusters = quotaHistoryClusterResetEvents(
    visibleResetEvents,
    displayStart,
    displayEnd,
    chartWidth,
  );
  path.setAttribute(
    "d",
    quotaHistorySegmentedPathData(displayPlotted),
  );
  const singletonDisplaySegments = quotaHistorySplitSegments(displayPlotted)
    .filter(segment => segment.length === 1);
  singleSampleLayer.innerHTML = singletonDisplaySegments
    .map(([point]) =>
      `<circle cx="${point.x.toFixed(2)}" cy="${point.y.toFixed(2)}" r="5">`
      + `<title>${escapeHtml(formatChartInstant(point.time, { seconds: true }))}`
      + ` · 剩余 ${Number(point.source.remainingPercent).toFixed(1)}%</title></circle>`)
    .join("");
  const confirmedClusters = local ? [] : resetClusters.map(cluster => {
    const first = formatChartInstant(cluster.firstTime, { seconds: true });
    const label = cluster.count === 1
      ? `${eventLabel} · ${first} 检出`
      : `${cluster.count} 次${eventLabel}（已聚合） · 检出区间 ${first} 至 ${formatChartInstant(cluster.lastTime, { seconds: true })}`;
    return { ...cluster, label };
  });
  resetsLayer.innerHTML = validWindow
    ? confirmedClusters.map(cluster => {
        const x = Math.max(0, Math.min(900, (cluster.time - displayStart) / (displayEnd - displayStart) * 900));
        return `<g class="quota-reset-marker" transform="translate(${x.toFixed(2)} 0)">`
          + `<title>${escapeHtml(cluster.label)}</title>`
          + `<line x1="0" y1="${top}" x2="0" y2="${bottom}"></line></g>`;
      }).join("")
    : "";
  resetPointsLayer.innerHTML = validWindow
    ? confirmedClusters.map(cluster => {
        const x = Math.max(0, Math.min(900, (cluster.time - displayStart) / (displayEnd - displayStart) * 900));
        // A single confirmed reset is a pointer/touch target for the reading
        // that detected it, like a single local boundary; minutes share pixels.
        const single = cluster.count === 1;
        return `<i class="quota-reset-point" data-reset-count="${cluster.count}"`
          + (single ? ` data-boundary-time="${cluster.firstTime}"` : "")
          + ` aria-label="${escapeHtml(cluster.label)}" role="img"`
          + ` style="left:${(x / 9).toFixed(3)}%;`
          + (single ? "pointer-events:auto;" : "")
          + `top:${((top + 5) / 2.6).toFixed(3)}%"></i>`;
      }).join("")
    : "";
  // The rollout series' own boundaries (local mode) or the parallel ones
  // beside an official series; single markers point at the first reading.
  const visibleLocalEvents = (local ? resetEvents : parallelLocalEvents).filter(item =>
    item.time >= displayStart && item.time <= displayEnd);
  const localClusters = quotaHistoryClusterResetEvents(
    visibleLocalEvents,
    displayStart,
    displayEnd,
    chartWidth,
  );
  const localLabel = cluster => {
    const first = cluster.items[0];
    const previous = Date.parse(first?.previousObservedAt);
    return cluster.count === 1
      ? `本机换窗（账户未核实）· ${Number.isFinite(previous) ? `${formatChartInstant(previous)} 至 ` : ""}${formatChartInstant(cluster.firstTime)}`
      : `${cluster.count} 次本机换窗（账户未核实）· ${formatChartInstant(cluster.firstTime)} 至 ${formatChartInstant(cluster.lastTime)}`;
  };
  const localMarkersLayer = chart.querySelector(".quota-local-markers");
  const localPointsLayer = chart.querySelector(".quota-local-points");
  if (localMarkersLayer) {
    localMarkersLayer.innerHTML = validWindow
      ? localClusters.map(cluster => {
          const x = Math.max(0, Math.min(900, (cluster.time - displayStart) / (displayEnd - displayStart) * 900));
          return `<g class="quota-local-marker" transform="translate(${x.toFixed(2)} 0)">`
            + `<title>${escapeHtml(localLabel(cluster))}</title>`
            + `<line x1="0" y1="${top}" x2="0" y2="${bottom}"></line></g>`;
        }).join("")
      : "";
  }
  if (localPointsLayer) {
    localPointsLayer.innerHTML = validWindow
      ? localClusters.map(cluster => {
          const x = Math.max(0, Math.min(900, (cluster.time - displayStart) / (displayEnd - displayStart) * 900));
          return `<i class="quota-local-point" data-local-count="${cluster.count}"`
            + (cluster.count === 1 ? ` data-boundary-time="${cluster.firstTime}"` : "")
            + ` aria-label="${escapeHtml(localLabel(cluster))}" role="img"`
            + ` style="left:${(x / 9).toFixed(3)}%;`
            + (cluster.count === 1 ? "pointer-events:auto;" : "")
            + `top:${((bottom - 5) / 2.6).toFixed(3)}%"></i>`;
        }).join("")
      : "";
  }
  state.quotaHistoryPlot = plotted;
  state.quotaHistoryPlotOf = snapshot;
  state.quotaHistoryDrawnRange = range;
  state.quotaHistoryDrawnWindow = state.quotaHistoryWindow;
  setChartText(emptyState, "尚无可展示的额度历史；未知区间不会填成 100%。");
  chart.classList.toggle("empty", plotted.length === 0);
  sizeQuotaHistoryReadout(plotted);
  const hovered = state.quotaHistoryHover;
  if (hovered) showQuotaHistoryPoint(plotted.find(point =>
    point.time === hovered.time && quotaHistorySeriesIdentity(point) === quotaHistorySeriesIdentity(hovered)));
  else if ($("#quota-history-tooltip")?.hidden === false) clearQuotaHistoryHover();
  const sources = [...new Set(points.map(point => quotaSourceLabel(point.source)))];
  // The snapshot already matches this range, so a background re-read keeps
  // the steady label instead of flashing "updating" every minute (UX35).
  const receipt = snapshot.windowReceipts?.[state.quotaHistoryWindow];
  if (Number.isFinite(receipt)) state.quotaHistoryLastSuccess = receipt;
  const carried = Number.isFinite(receipt) && Object.values(snapshot.windowReceipts).some(at => at > receipt);
  const kept = Boolean(legacy || carried || state.cacheProvenance?.quotaHistory || state.quotaHistoryUnconfirmed
    || (state.quotaHistoryError && state.quotaHistoryLastSuccess));
  const named = snapshot.accountRuns?.find(run => run.windowName === state.quotaHistoryWindow
    && nonBlank(run.seriesKey) === selectedSeriesKey);
  state.quotaHistoryWindowAccount = named ? currentQuotaWindowAccount() : null;
  const unverified = Array.isArray(snapshot.accountRuns) && !local
    && (!named || state.quotaHistoryWindowAccount !== named.accountKey);
  const unverifiedOfficialCount = !local && named
    ? plottedMain.filter(point => point.unverifiedAccount).length : 0;
  const refreshState = kept
    ? lastTimeLabel(state.quotaHistoryLastSuccess) + keptAccountRemark("quotaHistory")
      + (state.quotaHistoryError ? " · 刷新失败" : state.quotaHistoryLoading ? " · 更新中" : "")
    : state.quotaHistoryError
    ? "刷新失败 · 显示上次有效曲线"
    : local ? "本机记录 · 账户未核实"
      : unverified ? (named ? "官方历史 · 非当前窗口" : "历史记录 · 账户未核实")
      : supplemental.length ? "官方读数 · 含本机缺口观测"
      : unverifiedOfficialCount ? "官方读数"
        : plotted.length ? "当前官方连续系列" : "无历史样本";
  setChartText(badge, refreshState + (unverifiedOfficialCount ? " · 含登录未核实旧读数" : ""));
  if (digest) setChartText(digest, [range.label, quotaHistoryWindowLabel(state.quotaHistoryWindow),
    resetCountLabel, pendingLabel,
    unverifiedOfficialCount && `${integer.format(unverifiedOfficialCount)} 个登录未核实读数`,
    parallelLocalEvents.length && `${integer.format(parallelLocalEvents.length)} 次本机换窗`,
    supplemental.length && `${integer.format(supplemental.length)} 个补充观测`,
    span < 100 && `纵轴 ${offset}%–${offset + span}%`].filter(Boolean).join(" · "));
  badge.className = `source-badge ${plotted.length && !local && !unverified && !unverifiedOfficialCount && !supplemental.length && !state.quotaHistoryError && !kept ? "official" : "partial"}`;
  // The server already samples long ranges. A thinned browser copy may
  // also carry the number of readings it represented when it was saved.
  const savedCount = snapshot.readingCounts?.[state.quotaHistoryWindow.toLowerCase()];
  meta.textContent = `${state.quotaHistoryError ? `刷新失败：${state.quotaHistoryError} · ` : ""}${range.label} · ${quotaHistoryWindowLabel(state.quotaHistoryWindow)} · `
    + [resetCountLabel, pendingLabel].filter(Boolean).join(" · ")
    + (unresolved.length > 1 ? `（此前 ${unresolved.slice(0, -1).map(e => formatChartInstant(e.time)).join("、")}）` : "")
    + `${visibleResetEvents.length !== resetEvents.length
      ? ` · 当前聚焦范围内 ${integer.format(visibleResetEvents.length)} 次`
      : ""}`
    + `${resetClusters.length !== visibleResetEvents.length
      ? ` · ${integer.format(resetClusters.length)} 个聚合标记`
      : ""}`
    + `${parallelLocalEvents.length
      ? ` · 另有 ${integer.format(parallelLocalEvents.length)} 次本机换窗（账户未核实，不计入重置）`
      : ""}`
    + ` · ${integer.format(plottedMain.length)} ${local ? "个观测点" : "个历史读数"}`
    + (unverifiedOfficialCount ? ` · 其中 ${integer.format(unverifiedOfficialCount)} 个登录未核实（不计入账户重置）` : "")
    + (savedCount > plottedMain.length ? `（保存前 ${integer.format(savedCount)} 个）` : "")
    + ` · ${integer.format(displayPlotted.length)} 个展示点`
    + (supplemental.length ? ` · 缺口内另有 ${integer.format(supplemental.length)} 个本机观测点` : "")
    + (span < 100 ? " · 纵轴 " + offset + "%–" + (offset + span) + "%" : "")
    + quotaHistoryAvailableSpanLabel(displayDomain)
    + `${sources.length ? ` · ${sources.join(" + ")}` : ""}`;
  if (priorRange) labelPriorRange();
}

async function refreshQuotaHistory() {
  if (
    !token
    || view !== "full"
    || !advancedAnalyticsCardIsVisible("quota-history")
  ) return;
  const range = quotaHistoryRangeSelection();
  if (range.error) {
    invalidateQuotaHistoryReads();
    state.quotaHistoryFailedKey = null;
    state.quotaHistoryFailedAt = 0;
    state.quotaHistoryError = range.error;
    renderQuotaHistory();
    return;
  }
  const requestKey = quotaHistorySelectionRequestKey(range);
  if (state.quotaHistoryLoading && state.quotaHistoryRequestKey === requestKey) {
    state.quotaHistoryRefreshQueued = true;
    return;
  }
  const revision = ++state.quotaHistoryRequestRevision;
  const requestedOwner = state.quotaHistoryAccount;
  state.quotaHistoryRefreshQueued = false;
  state.quotaHistoryLoading = true;
  state.quotaHistoryRequestKey = requestKey;
  // A retry has not renewed this curve yet. Removing the last failure
  // on every attempt also shifts the open history details by a line.
  if (!state.quotaHistory || state.quotaHistoryFailedKey !== requestKey) {
    state.quotaHistoryError = null;
    state.quotaHistoryFailedAt = 0;
  }
  renderQuotaHistory();
  try {
    const snapshot = await api(
      `/api/v1/quota/history?days=${range.requestDays}`,
      { headers: { "X-TokenScope-Account-Runs": "1" } },
    );
    if (revision !== state.quotaHistoryRequestRevision) return;
    // An older service cannot confirm an in-flight request made before
    // first sign-in. Only that case needs a second, named read.
    if (!requestedOwner && state.quotaHistoryAccount && !Array.isArray(snapshot?.accountRuns)
        && !localQuotaHistory(snapshot)) {
      state.quotaHistoryRefreshQueued = true;
      return;
    }
    const accepted = acceptQuotaHistory(snapshot, requestKey, Date.now());
    const owner = state.quotaHistoryAccount;
    if (!requestedOwner && owner && Array.isArray(snapshot?.accountRuns)
        && (!accepted || (state.quotaScopeRevision && snapshotPredatesLivePoll(snapshot, state.quotaHistory, owner)))) {
      if (accepted) {
        state.cacheProvenance.quotaHistory = true;
        renderQuotaHistory();
      }
      state.quotaHistoryRefreshQueued = true;
    }
  } catch (error) {
    if (revision !== state.quotaHistoryRequestRevision) return;
    if (!apiRequestWasAborted(error)) {
      state.quotaHistoryFailedKey = requestKey;
      state.quotaHistoryFailedAt = Date.now();
      state.quotaHistoryError = String(error.message || error);
      // A later login can confirm the owner of an older reply. It cannot
      // turn this failed attempt into a successful refresh.
      if (state.pendingQuotaHistory?.requestKey === requestKey)
        state.pendingQuotaHistory.failed = state.quotaHistoryError;
    }
  } finally {
    if (revision !== state.quotaHistoryRequestRevision) return;
    state.quotaHistoryLoading = false;
    state.quotaHistoryRequestKey = null;
    renderQuotaHistory();
    if (state.quotaHistoryRefreshQueued && !document.hidden) {
      state.quotaHistoryRefreshQueued = false;
      queueMicrotask(() => void refreshQuotaHistory());
    }
  }
}

function historyHasQuotaPoll(history, account, win) {
  if (!win?.observedAt || !Number.isFinite(win.usedPercent) || win.isLastGood || win.isStale
      || win.hasConflict || win.waiting || cycleAccount(win) !== account) return false;
  const at = Date.parse(win.observedAt);
  return history.points.some(point => point.windowName === win.windowName && point.source === "codex_app_server_v2"
    && point.observedAt === win.observedAt && point.usedPercent === win.usedPercent
    && history.accountRuns?.some(run => cycleAccount(run) === account && run.windowName === win.windowName
      && run.seriesKey === point.seriesKey && Date.parse(run.from) <= at && at <= Date.parse(run.through)));
}

function snapshotPredatesLivePoll(snapshot, history, account) {
  const current = liveQuota.current, end = Date.parse(snapshot?.windowEnd);
  if (!current || !account || state.overviewError || !Number.isFinite(end)) return false;
  const list = current.windows?.length ? current.windows : current.lead ? [current.lead] : [];
  return list.some(win => win?.observedAt && Number.isFinite(win.usedPercent)
    && !win.isLastGood && !win.isStale && !win.hasConflict && !win.waiting
    && cycleAccount(win) === account && end < Date.parse(win.observedAt)
    && (!history || !historyHasQuotaPoll(history, account, win)));
}

function acceptQuotaHistory(snapshot, requestKey, receivedAt, laterFailure = null) {
  // Warm and foreground reads can complete out of order. Receipt time
  // alone does not tell which snapshot was built last.
  if (state.quotaHistorySnapshotRequestKey === requestKey
      && Date.parse(snapshot?.generatedAt) < Date.parse(state.quotaHistory?.generatedAt)) return;
  if (!laterFailure && state.quotaHistoryError && state.quotaHistoryFailedKey === requestKey
      && (state.quotaHistoryFailedAt || 0) > receivedAt) {
    laterFailure = state.quotaHistoryError;
  }
  const account = state.overviewError ? null : quotaAccountOfNow();
  const saved = lastGoodDashboardCache.slices.quotaHistory;
  // An empty answer supplies no evidence of a withdrawal, even when
  // /live has just recovered. Don't replay it or renew the saved time.
  if (!snapshot?.points?.length && ((!account || requestKey === state.quotaHistorySnapshotRequestKey)
      && state.quotaHistory?.points?.length
      || state.keptPanelsShown === false && saved && (!account || requestKey === saved.requestKey))) return;
  if (Array.isArray(snapshot?.accountRuns)) {
    // Local readings are not tied to a login. If only the other window
    // is local, keep the old one on screen until /live settles its owner.
    const localFirst = !account && saved?.account && saved.requestKey === requestKey && localQuotaHistory(snapshot);
    if (!account && (localFirst || !localQuotaHistory(snapshot))) {
      // A response can lead /live. Do not relabel it or replace the
      // previous confirmed curve until its actual owner can be checked.
      const pending = state.pendingQuotaHistory;
      if (pending && pending.requestKey === requestKey
          && Date.parse(snapshot.generatedAt) < Date.parse(pending.snapshot.generatedAt)) return;
      state.pendingQuotaHistory = { snapshot, requestKey, receivedAt, scope: state.quotaScopeRevision,
        ...(laterFailure ? { failed: laterFailure } : {}) };
      // A restored anonymous history can advance while the login is unknown.
      // Protect only a named curve and independent, local readings.
      if (!localFirst) {
        // A signed correction can withdraw an old point even while /live
        // is offline, without admitting any readings from the preview.
        if (snapshot.accountRuns.length && saved?.requestKey === requestKey)
          reconcileQuotaHistoryOwners(snapshot, saved.account ?? null, saved);
        if (saved?.account || localQuotaHistory(state.quotaHistory ?? saved?.value)) return;
        snapshot = quotaHistoryForAccount(snapshot, null, quotaHistoryRangeSelection());
      }
    } else if (account) {
      const matching = quotaHistoryForAccount(snapshot, account, quotaHistoryRangeSelection());
      // A later read can prove that particular points in a kept window
      // belonged to someone else, even when it supplies no replacement.
      if (snapshot.accountRuns.length && saved?.requestKey === requestKey
          && (!saved.account || saved.account === account)) {
        reconcileQuotaHistoryOwners(snapshot, account, saved);
      }
      // Another login can own the secondary window while the primary
      // still has independent readings. Judge the filtered result.
      if (snapshot.accountRuns.length && !matching.points.length) return;
      snapshot = matching;
      state.pendingQuotaHistory = null;
    }
    snapshot = retainOtherQuotaWindows(snapshot, localFirst ? saved.account : account, requestKey, receivedAt);
  }
  // An older service without account runs cannot identify the next login.
  if (!account && state.quotaScopeRevision && !state.quotaHistoryAccount && saved?.account
      && !Array.isArray(snapshot?.accountRuns)) return;
  const local = localQuotaHistory(snapshot);
  state.quotaHistory = snapshot;
  state.quotaHistorySnapshotRequestKey = requestKey;
  state.quotaHistoryLastSuccess = receivedAt;
  state.quotaHistoryFailedKey = laterFailure ? requestKey : null;
  if (!laterFailure) state.quotaHistoryFailedAt = 0;
  state.quotaHistoryError = laterFailure;
  state.quotaHistoryUnconfirmed = !account && !local && Boolean(snapshot?.points?.length);
  state.cacheProvenance.quotaHistory = false;
  const anonymous = independentQuotaHistory(snapshot);
  if (account && saved?.account && saved.account !== account) discardLastGoodDashboardSlice("quotaHistory");
  if (account || local) saveLastGoodDashboardSlice("quotaHistory", snapshot, requestKey, anonymous ? null : account, receivedAt);
  return true;
}

function decodedQuotaHistory(value) {
  if (value?.quotaColumnsV1) {
    try { return unpack(value.quotaColumnsV1); } catch { return null; }
  }
  return Array.isArray(value?.points?.rows) ? eachCurve(value, unfoldRows) : value;
}

// Removing a login withdraws its own windows. A different, explicitly
// unsigned window and independent rollout readings are still useful.
function unsignedQuotaHistory(snapshot) {
  if (!Array.isArray(snapshot?.accountRuns) || !Array.isArray(snapshot.points)) return null;
  const named = new Set(snapshot.accountRuns.map(run => run.windowName));
  for (const window of snapshot.legacyWindows ?? []) named.add(window);
  const points = snapshot.points.filter(p => !named.has(p.windowName)
    || (p.source === "codex_jsonl" && !p.seriesKey));
  if (!points.length) return null;
  const { legacyWindows, unverifiedResets, readingCounts, ...unsigned } = snapshot;
  return { ...unsigned, points, accountRuns: [], resetEvents: [] };
}

// A carried window may be last in the array irrespective of when it
// arrived. Date the envelope by the newest window that still has data.
function latestQuotaReceipt(history, savedAt) {
  let latest;
  if (history.windowReceipts) {
    for (const { windowName } of history.points) {
      const at = history.windowReceipts[windowName];
      if (Number.isFinite(at) && (latest == null || at > latest)) latest = at;
    }
  }
  return latest ?? Date.parse(savedAt);
}

// Readings of the accepted answer are withdrawn, here and on disk. What is
// left keeps its receipt time, and a restored copy stays a stored one.
function withdrawQuotaReadings(saved, history) {
  discardLastGoodDashboardSlice("quotaHistory", saved.account ?? state.quotaHistoryAccount);
  if (!history) return;
  const value = !quotaHistoryIsStored(saved.value) ? history
    : saved.value.quotaColumnsV1 ? JSON.parse(compact({ quotaColumnsV1: history })) : eachCurve(history, foldRows);
  saveLastGoodDashboardSlice("quotaHistory", value, saved.requestKey,
    independentQuotaHistory(history) ? null : saved.account, latestQuotaReceipt(history, saved.savedAt));
}

// Applies what an answer proves about the owners of readings that were
// accepted before, whether or not that answer itself can be shown.
function reconcileQuotaHistoryOwners(snapshot, account, saved) {
  const reviser = quotaHistoryReviser(snapshot, account);
  if (!reviser) return;
  function revise(history) {
    const next = reviser(history);
    if (next === history || !next?.readingCounts) return next;
    const { readingCounts, ...rest } = next;
    return rest;
  }
  const kept = decodedQuotaHistory(saved.value), left = revise(kept);
  // A preview on screen makes way for this answer as a whole.
  if (state.quotaHistory && !state.quotaHistoryUnconfirmed && state.quotaHistorySnapshotRequestKey === saved.requestKey) {
    state.quotaHistory = state.quotaHistory === kept ? left : revise(state.quotaHistory);
    if (!state.quotaHistory) {
      state.quotaHistorySnapshotRequestKey = null;
      state.quotaHistoryLastSuccess = 0;
      state.cacheProvenance.quotaHistory = false;
    }
  }
  if (left !== kept) withdrawQuotaReadings(saved, left);
}

// One response can advance only one window. Keep the other window's
// observations, boundaries and original time together, never across ranges.
function retainOtherQuotaWindows(next, account, requestKey, receivedAt) {
  const saved = lastGoodDashboardCache.slices.quotaHistory;
  const displayed = state.quotaHistorySnapshotRequestKey === requestKey;
  let prior = displayed ? state.quotaHistory
    : saved?.requestKey === requestKey ? decodedQuotaHistory(saved.value) : null;
  if (!prior?.points?.length) return next;
  const legacy = !Array.isArray(prior.accountRuns);
  if (legacy && (!account || saved?.account !== account)) return next;
  if (!account && (prior.accountRuns?.length || prior.legacyWindows?.length)) {
    prior = unsignedQuotaHistory(prior);
    if (!prior) return next;
  } else if (prior.accountRuns?.some(run => run.accountKey !== account)) {
    prior = quotaHistoryForAccount(prior, account, quotaHistoryRangeSelection());
  }
  const current = new Set();
  for (const point of next.points) current.add(point.windowName);
  const retained = point => !current.has(point.windowName);
  const extra = prior.points.filter(retained);
  if (!extra.length) return next;
  // A pre-upgrade row has no per-point account proof. A newer reply
  // for a different window cannot verify or retire that row.
  const legacyWindows = legacy || prior.legacyWindows?.length
    ? [...new Set(extra.filter(p => p.source === "codex_app_server_v2"
      && (legacy || prior.legacyWindows.includes(p.windowName))).map(p => p.windowName))]
    : [];
  const previousAt = displayed ? state.quotaHistoryLastSuccess : Date.parse(saved.savedAt);
  const windowReceipts = Object.fromEntries([...current].map(name => [name, receivedAt]));
  // Keep the original query interval with the receipt of each window.
  const windowBounds = {};
  for (const windowName of new Set(extra.map(point => point.windowName))) {
    windowReceipts[windowName] = prior.windowReceipts?.[windowName] ?? previousAt;
    const { windowStart, windowEnd } = prior.windowBounds?.[windowName] ?? prior;
    if (windowStart && windowEnd && (windowStart !== next.windowStart || windowEnd !== next.windowEnd))
      windowBounds[windowName] = { windowStart, windowEnd };
  }
  function joined(name) {
    const fresh = next[name] ?? [], kept = (prior[name] ?? []).filter(retained);
    const rows = [...fresh, ...kept];
    // Custom dates can leave a run and its resets outside the plot but
    // in both replies. Keep the fresh copy first, comparing full evidence
    // since even resets at the same instant can have different predecessors.
    if (!kept.length || !fresh.some(retained)) return rows;
    const seen = new Set();
    return rows.filter(row => {
      if (!retained(row)) return true;
      const key = JSON.stringify(row);
      if (seen.has(key)) return false;
      seen.add(key);
      return true;
    });
  }
  const unverifiedResets = prior.unverifiedResets?.filter(retained);
  return { ...next, ...(legacyWindows.length ? { legacyWindows } : {}),
    ...(unverifiedResets?.length ? { unverifiedResets } : {}), windowReceipts,
    ...(Object.keys(windowBounds).length ? { windowBounds } : {}),
    points: [...next.points, ...extra], accountRuns: joined("accountRuns"),
    resetEvents: joined("resetEvents"), localBoundaries: joined("localBoundaries") };
}

function localQuotaHistory(snapshot) {
  const points = decodedQuotaHistory(snapshot)?.points;
  return Array.isArray(points) && points.length > 0 && points.every(point => point?.source === "codex_jsonl" && !point.seriesKey);
}

// A slice with explicitly unclaimed readings belongs to no login. Old
// replies without any run metadata cannot make that guarantee.
function independentQuotaHistory(snapshot) {
  snapshot = decodedQuotaHistory(snapshot);
  return Array.isArray(snapshot?.accountRuns) && !snapshot.accountRuns.length && !snapshot.legacyWindows?.length
    || localQuotaHistory(snapshot);
}

// True while the selected range is being read, or when its curve was read
// successfully within the quota slice cadence. A deferred pass then has
// nothing to add; the slice timer and the analytics timer keep it current.
function quotaHistoryReadIsCurrent(
  maximumAgeMilliseconds = telemetrySliceRefreshMilliseconds.quota,
) {
  const range = quotaHistoryRangeSelection();
  if (range.error) return false;
  const requestKey = quotaHistorySelectionRequestKey(range);
  if (state.quotaHistoryLoading && state.quotaHistoryRequestKey === requestKey) return true;
  return Boolean(state.quotaHistory)
    && state.quotaHistorySnapshotRequestKey === requestKey
    && !state.quotaHistoryError
    && !state.cacheProvenance?.quotaHistory
    && Date.now() - (Number(state.quotaHistoryLastSuccess) || 0) < maximumAgeMilliseconds;
}

// A-51: quota history and the recent Token flow are first-screen charts.
// Their first reads start beside /live, and again once the saved layout is
// on screen, instead of waiting behind the sequential summary, catalog and
// capacity reads. Each goes through the chart's own refresh function and
// slice clock, so a telemetry signal that arrives meanwhile waits for the
// normal cadence rather than repeating the read. Returns whether the Token
// flow read is covered, so the start-up auxiliary batch can skip it.
function startGlanceChartFirstReads() {
  if (!token || document.hidden || view !== "full") return false;
  // The supplier switch names the opening view right after this module yields.
  // Until then no OpenAI card is hidden, although a fresh open lands on the
  // overview: reading two charts nobody sees would take two of the browser's
  // six connections in front of the overview's own first packet.
  if (document.body.dataset.provider !== "codex") return false;
  const now = Date.now();
  let historyCovered = false;
  if (dashboardCardIsVisible("history")) {
    let requestedPath = null;
    try {
      requestedPath = historySeriesPath();
    } catch {
      requestedPath = null;
    }
    const current = Boolean(requestedPath)
      && state.historySeriesRequestKey === requestedPath
      && !state.cacheProvenance.historySeries
      && !state.historySeriesError;
    if (!current && !state.historySeriesLoading) {
      state.telemetrySliceDirty.history = false;
      state.lastTelemetrySliceRefresh.history = now;
      void refreshHistorySeriesOnly();
    }
    // Like a foreground read, this one supersedes the history tail of an
    // auxiliary batch that is queued or already running.
    state.auxiliaryHistoryRevision += 1;
    state.auxiliaryRefreshQueuedIncludeHistory = false;
    historyCovered = true;
  }
  if (advancedAnalyticsCardIsVisible("quota-history") && !quotaHistoryReadIsCurrent()) {
    state.telemetrySliceDirty.quota = false;
    state.lastTelemetrySliceRefresh.quota = now;
    void refreshQuotaHistory();
  }
  return historyCovered;
}

function initializeAdvancedAnalyticsControls() {
  const today = new Date();
  const from = new Date(today);
  from.setDate(from.getDate() - 29);
  if (!advancedAnalyticsParseLocalDate(state.historyCustomFrom)) {
    state.historyCustomFrom = advancedAnalyticsDateValue(from);
  }
  if (!advancedAnalyticsParseLocalDate(state.historyCustomTo)) {
    state.historyCustomTo = advancedAnalyticsDateValue(today);
  }
  const quotaFrom = new Date(today);
  quotaFrom.setDate(quotaFrom.getDate() - 6);
  if (!advancedAnalyticsParseLocalDate(state.quotaHistoryCustomFrom)) {
    state.quotaHistoryCustomFrom = advancedAnalyticsDateValue(quotaFrom);
  }
  if (!advancedAnalyticsParseLocalDate(state.quotaHistoryCustomTo)) {
    state.quotaHistoryCustomTo = advancedAnalyticsDateValue(today);
  }
  if (advancedFlowCustomSelection().error) {
    const flowFrom = new Date(today.getTime() - 24 * 60 * 60 * 1000);
    state.advancedFlowCustomFrom = advancedAnalyticsDateTimeLocalValue(flowFrom);
    state.advancedFlowCustomTo = advancedAnalyticsDateTimeLocalValue(today);
  }
  $("#history-custom-from").value = state.historyCustomFrom;
  $("#history-custom-to").value = state.historyCustomTo;
  $("#quota-history-custom-from").value = state.quotaHistoryCustomFrom;
  $("#quota-history-custom-to").value = state.quotaHistoryCustomTo;
  $("#advanced-flow-range").value = state.advancedFlowRangeKey;
  $("#advanced-flow-custom-from").value = state.advancedFlowCustomFrom;
  $("#advanced-flow-custom-to").value = state.advancedFlowCustomTo;
  $("#advanced-flow-custom-range").hidden =
    state.advancedFlowRangeKey !== "custom";
  const quotaOldest = new Date(today);
  quotaOldest.setDate(quotaOldest.getDate() - 365);
  $("#quota-history-custom-from").min = advancedAnalyticsDateValue(quotaOldest);
  $("#quota-history-custom-to").min = advancedAnalyticsDateValue(quotaOldest);
  $("#quota-history-custom-from").max = advancedAnalyticsDateValue(today);
  $("#quota-history-custom-to").max = advancedAnalyticsDateValue(today);
  $("#quota-history-custom-range").hidden = state.quotaHistoryRangeKey !== "custom";
  if (!$("#usage-report-from").value) {
    $("#usage-report-from").value = advancedAnalyticsDateValue(from);
  }
  if (!$("#usage-report-to").value) {
    $("#usage-report-to").value = advancedAnalyticsDateValue(today);
  }
  const updateFlowFilter = () => {
    const disabled = $("#advanced-flow-filter-kind").value === "none";
    $("#advanced-flow-filter-value").disabled = disabled;
    if (disabled) $("#advanced-flow-filter-value").value = "";
  };
  const updateReportFilter = () => {
    const disabled = $("#usage-report-filter-kind").value === "none";
    $("#usage-report-filter-value").disabled = disabled;
    if (disabled) $("#usage-report-filter-value").value = "";
  };
  updateFlowFilter();
  updateReportFilter();
  $("#quota-history-range").value = state.quotaHistoryRangeKey;
  $("#quota-history-window").value = state.quotaHistoryWindow;
  $("#advanced-flow-filter-kind").addEventListener("change", updateFlowFilter);
  $("#usage-report-filter-kind").addEventListener("change", updateReportFilter);
}

$("#speed-range")?.addEventListener("change", event => {
  const hours = Number(event.currentTarget.value);
  if (![1, 24, 168].includes(hours)) return;
  state.speedRangeHours = hours;
  saveDashboardViewPreferences();
  void refreshSpeed({ force: true });
});
function pickSpeedPoint(event) {
  if (!state.speedPlot.length) return;
  const bounds = (event.currentTarget.querySelector("svg") || event.currentTarget).getBoundingClientRect();
  const x = (event.clientX - bounds.left) / Math.max(1, bounds.width) * 900;
  let nearest = 0;
  state.speedPlot.forEach((point, index) => {
    if (Math.abs(point.x - x) < Math.abs(state.speedPlot[nearest].x - x)) nearest = index;
  });
  showSpeedPoint(state.speedPlot[nearest], nearest);
}
// Pointer, touch and keyboard read the same samples; a tap keeps its
// reading, a mouse leaving an unfocused chart hides it.
$("#speed-chart")?.addEventListener("pointermove", pickSpeedPoint);
$("#speed-chart")?.addEventListener("pointerdown", pickSpeedPoint);
$("#speed-chart")?.addEventListener("pointerleave", event => {
  if (event.pointerType === "mouse" && event.currentTarget !== document.activeElement) hideSpeedPoint();
});
$("#speed-chart")?.addEventListener("focus", () => {
  if (!state.speedPlot.length) return;
  const kept = state.speedPlot.findIndex(point => point.time === state.speedSelectedTime);
  const index = kept >= 0 ? kept : state.speedPlot.length - 1;
  showSpeedPoint(state.speedPlot[index], index);
});
$("#speed-chart")?.addEventListener("blur", () => hideSpeedPoint());
$("#speed-chart")?.addEventListener("keydown", event => {
  if (!state.speedPlot.length) return;
  if (event.key === "Escape") {
    event.preventDefault();
    hideSpeedPoint();
    return;
  }
  const kept = state.speedPlot.findIndex(point => point.time === state.speedSelectedTime);
  let index = kept < 0 ? state.speedPlot.length - 1 : kept;
  if (event.key === "ArrowLeft") index = kept < 0 ? index : Math.max(0, index - 1);
  else if (event.key === "ArrowRight") index = kept < 0 ? index : Math.min(state.speedPlot.length - 1, index + 1);
  else if (event.key === "PageUp") index = Math.max(0, index - 10);
  else if (event.key === "PageDown") index = Math.min(state.speedPlot.length - 1, index + 10);
  else if (event.key === "Home") index = 0;
  else if (event.key === "End") index = state.speedPlot.length - 1;
  else return;
  event.preventDefault();
  showSpeedPoint(state.speedPlot[index], index);
});

function pickAdvancedFlowPoint(event) {
  const nearest = advancedFlowNearestPoint(event.clientX);
  if (nearest) advancedFlowShowPoint(nearest.point, nearest.index);
}
// Pointer, touch and keyboard read the same buckets. A tap keeps its
// reading after the finger lifts; a mouse leaving an unfocused chart hides it.
$("#advanced-flow-chart").addEventListener("pointermove", pickAdvancedFlowPoint);
$("#advanced-flow-chart").addEventListener("pointerdown", pickAdvancedFlowPoint);
$("#advanced-flow-chart").addEventListener("pointerleave", event => {
  if (event.pointerType === "mouse" && event.currentTarget !== document.activeElement) {
    advancedFlowHidePoint();
  }
});
$("#advanced-flow-chart").addEventListener("focus", () => {
  const buckets = state.advancedFlowPlot;
  if (!buckets.length) return;
  let index = buckets.findIndex(bucket => bucket.time === state.advancedFlowSelectedTime);
  if (index < 0) {
    index = buckets.length - 1;
    while (index > 0 && !buckets[index].entries.some(entry => Number.isFinite(entry.value))) index -= 1;
  }
  advancedFlowShowPoint(buckets[index], index);
});
$("#advanced-flow-chart").addEventListener("blur", () => advancedFlowHidePoint());
$("#advanced-flow-chart").addEventListener("keydown", event => {
  const buckets = state.advancedFlowPlot;
  if (!buckets.length) return;
  if (event.key === "Escape") {
    event.preventDefault();
    advancedFlowHidePoint();
    return;
  }
  const current = buckets.findIndex(bucket => bucket.time === state.advancedFlowSelectedTime);
  const from = current < 0 ? buckets.length - 1 : current;
  let next;
  if (event.key === "ArrowLeft") next = current < 0 ? from : Math.max(0, from - 1);
  else if (event.key === "ArrowRight") next = current < 0 ? from : Math.min(buckets.length - 1, from + 1);
  else if (event.key === "PageUp") next = Math.max(0, from - 10);
  else if (event.key === "PageDown") next = Math.min(buckets.length - 1, from + 10);
  else if (event.key === "Home") next = 0;
  else if (event.key === "End") next = buckets.length - 1;
  else return;
  event.preventDefault();
  advancedFlowShowPoint(buckets[next], next);
});

function pickQuotaHistoryPoint(event) {
  if (!state.quotaHistoryPlot.length) return;
  // Many readings can occupy one pixel. The marker targets the first
  // reading in the new window, not whichever row is closest after rounding.
  const markedTime = Number(event.target.dataset.boundaryTime);
  if (Number.isFinite(markedTime)) {
    const marked = state.quotaHistoryPlot.find(point => point.time === markedTime);
    if (marked) return showQuotaHistoryPoint(marked);
  }
  const bounds = event.currentTarget.getBoundingClientRect();
  const width = Math.max(bounds.width, 1);
  const targetX = (event.clientX - bounds.left) / width * 900;
  const snapX = 6 * 900 / width;
  const plot = state.quotaHistoryPlot;
  let lo = 0, hi = plot.length;
  while (lo < hi) {
    const mid = (lo + hi) >> 1;
    if (plot[mid].x <= targetX) lo = mid + 1;
    else hi = mid;
  }
  const before = plot[lo - 1], after = plot[lo];
  if (before && after && targetX - before.x > snapX && after.x - targetX > snapX) {
    const hasBoundary = (state.quotaHistoryBoundaries?.official ?? []).some(e => e.time > before.time && e.time <= after.time)
      || (state.quotaHistoryBoundaries?.local ?? []).some(e => e.time > before.time && e.time <= after.time);
    const isGap = quotaHistoryHasGap(before.time, after.time, after.source?.continuousSince)
      || (after.source?.breakBefore === true && !hasBoundary);
    if (isGap) {
      showQuotaHistoryGap(before, after, targetX);
      return;
    }
  }
  // Preserve the first reading on a tie, also for simultaneous samples.
  let nearest = !before || (after && after.x - targetX < targetX - before.x) ? lo : lo - 1;
  while (nearest > 0 && plot[nearest - 1].x === plot[nearest].x) nearest--;
  showQuotaHistoryPoint(plot[nearest]);
}
// Touch and pen taps keep the reading; a mouse leaving an unfocused chart
// hides it.
$("#quota-history-chart").addEventListener("pointermove", pickQuotaHistoryPoint);
$("#quota-history-chart").addEventListener("pointerdown", pickQuotaHistoryPoint);
$("#quota-history-chart").addEventListener("pointerleave", event => {
  if (event.pointerType === "mouse" && document.activeElement !== event.currentTarget) {
    clearQuotaHistoryHover();
  }
});
$("#quota-history-window").addEventListener("change", event => {
  state.quotaHistoryWindowExplicit = true; // A delayed cache restore must respect even a switch back to primary.
  state.quotaHistoryWindow = event.currentTarget.value;
  renderQuotaHistory();
  const slice = lastGoodDashboardCache.slices.quotaHistory;
  if (slice && slice.value === state.quotaHistoryPlotOf) unwrittenDashboardSlices.add("quotaHistory");
});
$("#quota-history-range").addEventListener("change", event => {
  const key = event.currentTarget.value;
  if (!quotaHistoryRanges[key]) return;
  state.quotaHistoryRangeKey = key;
  state.quotaHistoryRangeExplicit = true;
  $("#quota-history-custom-range").hidden = key !== "custom";
  saveDashboardViewPreferences();
  if (key === "custom") {
    $("#quota-history-custom-from").focus();
    void refreshQuotaHistory();
    return;
  }
  void refreshQuotaHistory();
});
$("#quota-history-custom-range").addEventListener("submit", event => {
  event.preventDefault();
  state.quotaHistoryCustomFrom = $("#quota-history-custom-from").value;
  state.quotaHistoryCustomTo = $("#quota-history-custom-to").value;
  state.quotaHistoryRangeExplicit = true;
  saveDashboardViewPreferences();
  void refreshQuotaHistory();
});

$("#runway-session").addEventListener("change", event => {
  state.runwaySessionId = event.target.value;
  syncRunwaySession();
});

$("#advanced-flow-form").addEventListener("submit", event => {
  event.preventDefault();
  const rangeKey = $("#advanced-flow-range").value;
  const customFrom = $("#advanced-flow-custom-from").value;
  const customTo = $("#advanced-flow-custom-to").value;
  if (rangeKey === "custom") {
    state.advancedFlowCustomFrom = customFrom;
    state.advancedFlowCustomTo = customTo;
    const custom = advancedFlowCustomSelection();
    if (custom.error) {
      state.advancedFlowError = custom.error;
      renderAdvancedTokenFlow();
      return;
    }
  }
  state.advancedFlowRangeKey = rangeKey;
  state.advancedFlowRangeSeconds = Number(rangeKey) || 300;
  state.advancedFlowBucketSeconds = Number($("#advanced-flow-bucket").value) || 5;
  state.advancedFlowGroupBy = $("#advanced-flow-group").value;
  state.advancedFlowFilterKind = $("#advanced-flow-filter-kind").value;
  state.advancedFlowFilterValue = $("#advanced-flow-filter-value").value.trim();
  if (state.advancedFlowFilterKind === "sessionId" && state.advancedFlowFilterValue) state.runwaySessionId = "";
  saveDashboardViewPreferences();
  void refreshAdvancedAnalytics();
});

$("#advanced-flow-range").addEventListener("change", event => {
  const custom = event.currentTarget.value === "custom";
  $("#advanced-flow-custom-range").hidden = !custom;
  if (custom) $("#advanced-flow-custom-from").focus();
});

$("#usage-report-form").addEventListener("submit", event => {
  event.preventDefault();
  void refreshUsageReport();
});

$("#usage-report-json").addEventListener("click", () => {
  if (
    state.usageReportLoading
    || state.usageReportError
    || !state.usageReport
    || !state.usageReportPath
  ) return;
  advancedAnalyticsDownload(
    new Blob(
      [JSON.stringify(state.usageReport, null, 2)],
      { type: "application/json;charset=utf-8" },
    ),
    `tokenscope-usage-${advancedAnalyticsDateValue(new Date())}.json`,
  );
  $("#usage-report-meta").textContent = "JSON 已按当前过滤条件导出。";
});

$("#usage-report-csv").addEventListener("click", () => {
  void advancedAnalyticsDownloadCsv();
});

function acceptUsageSummary(value) {
  state.usageSummary = value;
  recentLedger.current = value.recentLedger ?? null;
  state.usageSummaryError = null;
  state.usageSummaryLastSuccess = usageAnalyticsSnapshotDate(value);
  state.cacheProvenance.usageSummary = false;
  if (value.recentLedger) window.dispatchEvent(new CustomEvent("tokenscope:usage-ledger", { detail: value.recentLedger }));
  saveLastGoodDashboardSlice("usageSummary", value, "/api/v1/usage/summary");
}

async function refreshForegroundUsageSummary() {
  if (document.hidden || !token || !dashboardCardIsVisible("usage-summary")) return;
  const revision = state.usageSummaryRequestRevision =
    (state.usageSummaryRequestRevision || 0) + 1;
  state.auxiliarySliceLastAttempt.usageSummary = Date.now();
  state.usageSummaryInFlight = true;
  try {
    const value = await api("/api/v1/usage/summary");
    if (revision !== state.usageSummaryRequestRevision) return;
    acceptUsageSummary(value);
    state.auxiliarySliceLastSuccess.usageSummary = Math.min(Date.now(), state.usageSummaryLastSuccess?.getTime() ?? Infinity);
  } catch (error) {
    if (revision !== state.usageSummaryRequestRevision) return;
    if (apiRequestWasAborted(error)) {
      state.auxiliarySliceLastAttempt.usageSummary = 0;
      return;
    }
    state.usageSummaryError = String(error.message || error);
  } finally {
    if (revision === state.usageSummaryRequestRevision) state.usageSummaryInFlight = false;
  }
}

async function refreshForegroundVisibleSlices({ includeAuxiliary = true } = {}) {
  if (document.hidden || !token) return;
  const historyVisible = dashboardCardIsVisible("history");
  if (historyVisible) {
    // This foreground history read supersedes the history tail of any older
    // auxiliary batch. The auxiliary data itself may still finish normally.
    state.auxiliaryHistoryRevision += 1;
    state.auxiliaryRefreshQueuedIncludeHistory = false;
  }
  // Auxiliary cards manage their own loading/error/last-good state. Do not
  // let one slow catalog or summary request hold the foreground generation
  // open after the three telemetry slices have independently settled.
  if (includeAuxiliary) {
    // Start the visible ledger with the charts, not behind the collector
    // flush. Keep the normal cadence for expensive catalog/capacity work.
    const lastAuxiliaryActivity = Math.max(
      state.lastAuxiliaryRefresh,
      state.lastAuxiliaryAttempt,
    );
    if (
      !lastAuxiliaryActivity
      || Date.now() - lastAuxiliaryActivity
        >= auxiliaryRefreshMilliseconds.visible
    ) {
      void refreshAuxiliary({ includeHistory: false });
    }
    if (!state.usageSummaryInFlight && dashboardCardIsVisible("usage-summary")) {
      void refreshForegroundUsageSummary();
    }
  } else {
    void refreshForegroundUsageSummary();
    window.dispatchEvent(new Event("tokenscope:ledger-committed"));
  }
  if (dashboardCardIsVisible("speed")) void refreshSpeed({ force: true });
  await Promise.allSettled([
    historyVisible ? refreshHistorySeriesOnly() : Promise.resolve(),
    refreshAdvancedAnalytics(),
    refreshQuotaHistory(),
  ]);
  acknowledgeTelemetrySliceRefreshes();
}

async function runForegroundTelemetryCatchUp() {
  if (
    document.hidden
    || !token
    || state.foregroundRefreshRunning
    || state.foregroundTelemetryCatchUpRunning
    || !state.foregroundTelemetryCatchUpQueued
  ) return;
  state.foregroundTelemetryCatchUpRunning = true;
  try {
    state.foregroundTelemetryCatchUpQueued = false;
    await Promise.all([
      refresh({ deferAuxiliary: true }),
      refreshForegroundVisibleSlices({ includeAuxiliary: false }),
    ]);
  } finally {
    state.foregroundTelemetryCatchUpRunning = false;
    if (state.foregroundTelemetryCatchUpQueued && !document.hidden) {
      queueMicrotask(() => void runForegroundTelemetryCatchUp());
    }
  }
}

async function runForegroundRefresh() {
  if (document.hidden || !token) return;
  if (state.foregroundRefreshRunning) {
    state.foregroundRefreshQueued = true;
    // A prior foreground generation may be waiting on a request that never
    // settles. Abort its shared page generation so its loading gates release;
    // the owning loop will renew the controller before the queued pass.
    abortPageApiRequests();
    return;
  }
  state.foregroundRefreshRunning = true;
  try {
    do {
      state.foregroundRefreshQueued = false;
      abortPageApiRequests();
      renewPageRequestController();
      connectEvents();
      state.foregroundTelemetryCatchUpArmed = true;
      // Start visible graphs immediately, but establish a second slice read
      // after the foreground endpoint has durably flushed known file changes.
      // Otherwise the first parallel summary/history request can win the race
      // against the commit and keep showing its pre-focus snapshot.
      const foregroundLive = refresh({ foreground: true, deferAuxiliary: true });
      const immediateSlices = refreshForegroundVisibleSlices();
      state.quotaHistoryAfterLive = true;
      await foregroundLive;
      state.quotaHistoryAfterLive = false;
      const postCommitSlices = refreshForegroundVisibleSlices({
        includeAuxiliary: false,
      });
      await Promise.all([immediateSlices, postCommitSlices]);
      if (state.foregroundTelemetryCatchUpQueued && !document.hidden) {
        state.foregroundTelemetryCatchUpQueued = false;
        await Promise.all([
          refresh({ deferAuxiliary: true }),
          refreshForegroundVisibleSlices({ includeAuxiliary: false }),
        ]);
      }
    } while (state.foregroundRefreshQueued && !document.hidden);
  } finally {
    state.quotaHistoryAfterLive = false;
    state.foregroundRefreshRunning = false;
    if (state.foregroundTelemetryCatchUpQueued && !document.hidden) {
      queueMicrotask(() => void runForegroundTelemetryCatchUp());
    }
  }
}

function resumeDashboardFromForeground() {
  if (document.hidden || !token) return;
  scheduleSlowAnalyticsAgeRefresh();
  // Restoring a window reports its visibility and its focus one after the
  // other. The second report must not abort the refresh the first has just sent.
  const now = Date.now();
  if (now - state.lastForegroundResumeAt < 150) return;
  state.lastForegroundResumeAt = now;
  if (state.foregroundRefreshRunning) {
    state.foregroundRefreshQueued = true;
    abortPageApiRequests();
    return;
  }
  clearTimeout(state.foregroundResumeTimer);
  state.foregroundResumeTimer = setTimeout(() => {
    state.foregroundResumeTimer = null;
    if (document.hidden) return;
    void runForegroundRefresh();
  }, 0);
}

document.addEventListener("visibilitychange", () => {
  if (document.hidden) {
    // Stop future polling while hidden, but let the bounded in-flight reads
    // settle. Aborting them here used to surface a lifecycle cancellation as
    // a real source failure and left auxiliary cards stale until a later poll.
    // The next time the page is shown is a return of its own, however soon.
    state.lastForegroundResumeAt = 0;
    stopPageActivity();
    writeLastGoodDashboardSlices();
  } else {
    // A hidden dashboard can outlive the server's idle heavy-cache lifetime.
    // Revalidate successful keys once on visibility restoration, while a real
    // failed attempt keeps its five-minute backoff. Ordinary focus events do
    // not pass through this branch and therefore cannot trigger cold scans.
    prepareSlowAnalyticsForVisibleResume();
    resumeDashboardFromForeground();
  }
});
window.addEventListener("focus", resumeDashboardFromForeground);
let codexGlanceBridge;
// /live may arrive before the idle restore, or temporarily omit the account.
state.quotaHistoryAccount = lastGoodDashboardCache.slices.quotaHistory?.account ?? null;
let quotaHistoryGeneration = 0;

function invalidateQuotaHistoryReads() {
  ++quotaHistoryGeneration;
  ++state.quotaHistoryRequestRevision;
  state.quotaHistoryLoading = state.quotaHistoryRefreshQueued = false;
  state.quotaHistoryRequestKey = null;
}

function codexGlanceReads() {
  const range = quotaHistoryRangeSelection();
  const historyRange = selectedHistoryRange();
  return [
    !range.error && { kind: "quotaHistory", generation: quotaHistoryGeneration, range: String(state.quotaHistoryRangeKey),
      requestKey: quotaHistorySelectionRequestKey(range), path: "/api/v1/quota/history?days=" + range.requestDays },
    !historyRange.invalid && { kind: "historySeries", range: historyRange.key,
      requestKey: historySeriesPath(historyRange), path: historySeriesPath(historyRange) },
  ].filter(Boolean);
}

function codexGlanceKey({ kind, path, range, requestKey, generation }) {
  return codexGlanceBridge.storeKey({ route: path.split("?")[0], canonicalTz: "-" },
    "openai", "local", "legacy:" + kind, range, "req:" + requestKey + (kind === "quotaHistory" ? ":" + generation : ""));
}

async function prewarmCodexGlance() {
  if (view !== "full" || document.hidden || document.body.dataset.provider === "codex" || !token) return;
  await Promise.all(codexGlanceReads().map(async read => {
    const key = codexGlanceKey(read);
    try {
      const value = await api(read.path, read.kind === "quotaHistory"
        ? { headers: { "X-TokenScope-Account-Runs": "1" } } : {});
      // An empty read made without /live must not turn into an authoritative
      // empty range when this same prewarm is adopted again after sign-in.
      if (read.kind === "quotaHistory" && (read.generation !== quotaHistoryGeneration
          || (!quotaAccountOfNow() && !value?.points?.length))) return;
      codexGlanceBridge.store.put(key, value, { route: key.route, receivedAt: Date.now() });
    } catch { /* each card owns its foreground error and retry */ }
  }));
}

function adoptCodexGlancePrewarm() {
  if (!codexGlanceBridge) return;
  for (const read of codexGlanceReads()) {
    const entry = codexGlanceBridge.store.peek(codexGlanceKey(read));
    if (!entry) continue;
    if (read.kind === "quotaHistory" && !state.quotaHistoryLoading
        && entry.receivedAt > state.quotaHistoryLastSuccess
        && (state.pendingQuotaHistory?.requestKey !== read.requestKey || entry.receivedAt > state.pendingQuotaHistory.receivedAt)) {
      acceptQuotaHistory(entry.value, read.requestKey, entry.receivedAt);
      renderQuotaHistory();
    }
    if (read.kind === "historySeries" && !state.historySeriesLoading
        && entry.receivedAt > state.historySeriesLastSuccess) {
      state.historySeries = entry.value;
      state.historySeriesRequestKey = read.requestKey;
      state.historySeriesError = null;
      state.historySeriesLastSuccess = new Date(entry.receivedAt);
      state.cacheProvenance.historySeries = false;
      renderHistory(state.historySeries);
      saveLastGoodDashboardSlice("historySeries", entry.value, read.requestKey);
    }
  }
}

const whenIdle = () => new Promise(done => window.requestIdleCallback
  ? window.requestIdleCallback(done, { timeout: 2000 }) : setTimeout(done, 200));

// The account whose quota the live reading names; null while no reading has named one.
function quotaAccountOfNow() {
  return cycleAccount(liveQuota.current?.lead);
}

// A kept quota number belongs to the account that was read then.
function keptAccountRemark(name) {
  const account = lastGoodDashboardCache.slices[name]?.account;
  const current = quotaAccountOfNow();
  if (name === "quotaHistory" && current
      && (account === current && legacyQuotaWindow()
        || !account && !state.overviewError && independentQuotaHistory(state.quotaHistory)))
    return " · 账户未核实";
  if (name === "quotaHistory" && current && !state.quotaHistoryUnconfirmed
      && state.quotaHistoryWindowAccount === current && state.quotaHistoryAccount === current) return "";
  const waiting = name !== "quotaHistory" && (!state.overview || state.cacheProvenance.overview);
  return account && (waiting || current === account) ? "" : " · 正在确认账户";
}

// What the last look left on the panels that the first six slices do not cover, each with its own time.
function showKeptPanels() {
  if (state.keptPanelsShown) return;
  state.keptPanelsShown = true;
  const show = (name, requestKey, apply, draw) => {
    if (state[name]) return; // An answer that is here already is newer.
    try {
      const at = hydrateLastGoodSlice(name, requestKey, value => apply(eachCurve(value, unfoldRows)));
      if (at) draw(at);
    } catch { discardLastGoodDashboardSlice(name); }
  };
  const quotaRange = quotaHistoryRangeSelection();
  if (!quotaRange.error) {
    const requestKey = quotaHistorySelectionRequestKey(quotaRange);
    show("quotaHistory", requestKey, value => { state.quotaHistory = value; }, at => {
      state.quotaHistorySnapshotRequestKey = requestKey;
      state.quotaHistoryLastSuccess = at.getTime();
      // quotaHistoryForKeeping writes the other windows' last readings first.
      const savedWindow = state.quotaHistory.points?.at(-1)?.windowName;
      if (!state.quotaHistoryWindowExplicit && state.quotaHistoryWindow === "primary" && typeof savedWindow === "string")
        state.quotaHistoryWindow = savedWindow;
      renderQuotaHistory();
    });
  }
  show("processes", "/api/v1/processes", value => { state.processes = value; }, renderProcesses);
  show("speed", `/api/v1/speed?hours=${state.speedRangeHours}`, value => { state.speed = value; }, at => {
    state.speedSnapshotHours = state.speedRangeHours;
    state.speedLastSuccess = at;
    renderSpeed();
  });
  let flowPath = null;
  try { flowPath = advancedAnalyticsFlowPath(); } catch { /* an unfinished range of the user's own */ }
  show("advancedFlow", flowPath, value => { state.advancedFlow = value; }, at => {
    state.advancedFlowRequestKey = flowPath;
    state.advancedFlowLastSuccess = at;
    renderAdvancedTokenFlow();
  });
  const context = lastGoodDashboardCache.slices.runwayContext;
  if (context?.value.context && !state.runwayContext.snapshot && !state.runwayContext.request) {
    const { sessionId, context: snapshot } = context.value;
    state.runwayKept = { snapshot, at: context.savedAt };
    state.runwayReadings = new Map([[sessionId, snapshot]]);
    state.runwayContext = { sessionId, request: null, snapshot, error: null, asked: false };
    renderRunwayContext();
  }
  show("runway", advancedAnalyticsRunwayPath(), value => { state.runway = value; }, at => {
    state.runwayRequestKey = advancedAnalyticsRunwayPath();
    state.runwayLastSuccess = at;
    renderAdvancedRunway();
  });
}

// When a panel has had its last answer in this page. What an earlier page left does not count.
const panelAnsweredAt = Object.freeze({
  "usage-summary": () => state.cacheProvenance.usageCapacity ? 0 : state.auxiliarySliceLastSuccess.usageCapacity,
  sessions: () => state.auxiliarySliceLastSuccess.sessionCatalog,
  speed: () => state.cacheProvenance.speed ? 0 : state.speedLastSuccess,
  "advanced-token-flow": () => state.cacheProvenance.advancedFlow ? 0 : state.advancedFlowLastSuccess,
  "runway-analytics": () => state.cacheProvenance.runway ? 0 : state.runwayLastSuccess,
});

const readSettled = async name => {
  while (state[name]) await new Promise(done => state.readWaiters.push(done));
};

// Each batch waits for the first screen and the preceding batch. A later call takes over from an earlier one.
async function readUnseenPanels(batches, olderThan, goesOn) {
  // A delayed prewarm or chart completion from the previous view must not supersede the active view.
  if (!goesOn()) return;
  const run = ++state.unseenRun;
  for (const batch of batches) {
    await readSettled("auxiliaryLoading");
    await readSettled("advancedAnalyticsLoading");
    await whenIdle();
    if (run !== state.unseenRun || !token || document.hidden || !goesOn()) return;
    const group = Array.isArray(batch) ? batch : [batch];
    const wanted = group.filter(id => {
      if (id !== "runway-analytics" && $(`[data-card-id="${id}"]`)?.classList.contains("layout-hidden")) return false;
      return Date.now() - Number(panelAnsweredAt[id]()) >= olderThan;
    });
    if (!wanted.length) continue;
    for (const id of wanted) state.wantedCards.add(id);
    try {
      const reads = [];
      if (wanted.includes("sessions") || wanted.includes("usage-summary")) reads.push(refreshAuxiliary({ includeHistory: false }));
      if (wanted.includes("speed")) reads.push(refreshSpeed());
      if (wanted.includes("advanced-token-flow") || wanted.includes("runway-analytics")) reads.push(refreshAdvancedAnalytics());
      await Promise.all(reads);
    } finally {
      for (const id of wanted) state.wantedCards.delete(id);
    }
  }
}

function readRestOfCodexPage() {
  // On reopen we already have a session to follow. Revalidate the kept analytics together with the catalog
  // so getting a new context doesn't wait for a catalog scan and a separate flow request.
  const { sessionCatalog, advancedFlow, runway } = state.cacheProvenance;
  const catalog = ["sessions"], batches = [catalog, ["speed"]];
  for (const [id, kept] of [["advanced-token-flow", advancedFlow], ["runway-analytics", runway]]) {
    if (sessionCatalog && kept) catalog.push(id);
    else batches.push([id]);
  }
  return readUnseenPanels(batches, advancedAnalyticsRefreshMilliseconds.active, () => document.body.dataset.provider === "codex");
}

// While the overview is shown: what takes the OpenAI page longest, so that it is there when that page is opened.
async function readAheadForCodex() {
  const ahead = () => view === "full" && document.body.dataset.provider !== "codex";
  const age = auxiliarySliceRefreshMilliseconds.sessionCatalog;
  if (!ahead() || document.hidden) return;
  await whenIdle();
  if (!ahead()) return;
  if (!(Date.now() - state.quotaHistoryLastSuccess < age && !state.cacheProvenance.quotaHistory)) adoptCodexGlancePrewarm();
  await readUnseenPanels([["usage-summary"], ["sessions"], ["speed"], ["advanced-token-flow"], ["runway-analytics"]], age, ahead);
}

window.addEventListener("tokenscope:glance-prewarm", event => {
  codexGlanceBridge = event.detail;
  const first = prewarmCodexGlance();
  event.detail.waitUntil(first);
  // Not waited for: the forecast, the first card of that page, is read next.
  void first.then(readAheadForCodex);
});

function confirmQuotaHistoryAccount(account) {
  const first = !state.quotaHistoryAccountChecked;
  state.quotaHistoryAccountChecked = true;
  if (state.overviewError) account = null;
  if (!account) {
    if (state.quotaHistory?.points?.length && !state.quotaHistoryUnconfirmed && !localQuotaHistory(state.quotaHistory)) {
      state.cacheProvenance.quotaHistory = true;
      renderQuotaHistory();
    }
    return;
  }
  const previous = state.quotaHistoryAccount;
  const pending = state.pendingQuotaHistory;
  state.pendingQuotaHistory = null;
  const saved = lastGoodDashboardCache.slices.quotaHistory;
  const displayed = previous ?? saved?.account ?? state.quotaHistoryLastLogin;
  const selection = quotaHistoryRangeSelection();
  const selected = selection.error ? null : quotaHistorySelectionRequestKey(selection);
  // The unsigned preview of the pending reply may have replaced an
  // independent window on screen. Reconcile against the accepted answer,
  // not the preview that is itself about to be checked.
  if (pending && pending.requestKey === selected && state.quotaHistoryUnconfirmed && saved?.requestKey === pending.requestKey
      && state.quotaHistorySnapshotRequestKey === pending.requestKey) {
    state.quotaHistory = decodedQuotaHistory(saved.value);
    state.quotaHistoryLastSuccess = Date.parse(saved.savedAt);
    state.quotaHistoryUnconfirmed = false;
    state.cacheProvenance.quotaHistory = saved.value !== state.quotaHistory;
  }
  if (saved && saved.value === state.quotaHistory && !state.quotaHistoryUnconfirmed
      && (!saved.account || saved.account === account)
      && !snapshotPredatesLivePoll(state.quotaHistory, state.quotaHistory, account))
    state.cacheProvenance.quotaHistory = false;
  state.quotaHistoryLastLogin = account;
  const reread = previous || state.quotaHistoryLoading || state.quotaHistory;
  const unconfirmedRuns = state.quotaHistoryUnconfirmed && Array.isArray(state.quotaHistory?.accountRuns)
    && !independentQuotaHistory(state.quotaHistory);
  const earlierRange = unconfirmedRuns && pending && pending.requestKey !== selected
    && pending.requestKey === state.quotaHistorySnapshotRequestKey;
  // Detach the previous login before the pending packet can carry any
  // independent window forward. Its new evidence also applies to that window.
  if (previous !== account || unconfirmedRuns) {
    // A transient /live failure changes the badge even for a freshly
    // received slice. Only the accepted object can have a pending save.
    const accepted = saved && saved.value === state.quotaHistory;
    const pendingWrite = accepted && unwrittenDashboardSlices.has("quotaHistory");
    const unsigned = unsignedQuotaHistory(state.quotaHistory);
    if (saved && saved.account !== account && (saved.account || !independentQuotaHistory(saved.value)))
      withdrawQuotaReadings(saved, accepted ? unsigned : unsignedQuotaHistory(decodedQuotaHistory(saved.value)));
    if ((saved?.account !== account || state.quotaHistoryUnconfirmed) && !independentQuotaHistory(state.quotaHistory)) {
      // The one-day preview may still be on screen while seven days are
      // loading. The displayed preview includes any independent window
      // carried forward with its own receipt, missing from the latest packet.
      const kept = earlierRange
        ? quotaHistoryForAccount(state.quotaHistory, account, state.quotaHistoryDrawnRange ?? {})
        : unsigned;
      state.quotaHistory = kept?.points.length ? kept : null;
      state.quotaHistoryUnconfirmed = false;
      state.cacheProvenance.quotaHistory = Boolean(state.quotaHistory && !pendingWrite);
      if (!state.quotaHistory) {
        state.quotaHistorySnapshotRequestKey = state.quotaHistoryError = null;
        state.quotaHistoryLastSuccess = 0;
      }
    }
  }
  // Apply the same window-by-window filter whichever request finishes
  // first. A packet containing only the old login still needs a reread.
  if (pending && pending.requestKey === selected
      && acceptQuotaHistory(pending.snapshot, pending.requestKey, pending.receivedAt, pending.failed)) {
    const switched = displayed && displayed !== account;
    // A scope notification has already invalidated the old request and
    // started a new one. Keep that read even if an older packet contains
    // a past run of the login that just returned.
    const afterChange = pending.scope !== state.quotaScopeRevision;
    const keepRequest = state.quotaScopeRevision && !previous && state.quotaHistoryLoading
      && state.quotaHistoryRequestKey === pending.requestKey;
    if (switched && !keepRequest) invalidateQuotaHistoryReads();
    state.quotaHistoryAccount = account;
    const lead = liveQuota.current?.lead;
    const hasPoll = historyHasQuotaPoll(state.quotaHistory, account, lead)
      && (liveQuota.current.windows ?? []).every(win =>
        win.windowName === lead.windowName || cycleAccount(win) !== account
        || win.isLastGood || win.isStale || win.hasConflict || win.waiting
        || historyHasQuotaPoll(state.quotaHistory, account, win));
    if (switched && !first && !hasPoll) state.cacheProvenance.quotaHistory = true;
    renderQuotaHistory();
    if (switched && !keepRequest && !document.hidden && !state.quotaHistoryAfterLive) {
      if (afterChange || (!first && !hasPoll) || localQuotaHistory(state.quotaHistory))
        void refreshQuotaHistory();
    }
    return;
  }
  if (previous !== account || unconfirmedRuns) {
    // The first parallel request can still prove the newly confirmed
    // login. That says nothing about the curve already on screen.
    const readingSelection = selected === state.quotaHistoryRequestKey
      && (earlierRange && previous === account || !previous && state.quotaScopeRevision);
    const keepRequest = state.quotaHistoryLoading &&
      (readingSelection || !previous && (first || pending) && !state.quotaScopeRevision);
    state.quotaHistoryAccount = account;
    if (!keepRequest) invalidateQuotaHistoryReads();
    if (reread) renderQuotaHistory();
    // The foreground pass already asks again as soon as /live settles.
    if (reread && !keepRequest && !document.hidden && !state.quotaHistoryAfterLive) void refreshQuotaHistory();
  } else if (state.quotaHistoryUnconfirmed && !Array.isArray(state.quotaHistory?.accountRuns)) {
    // Only older services rely on the previous, still valid login.
    // A reply with per-run evidence always goes through the filter above.
    state.quotaHistoryUnconfirmed = false;
    saveLastGoodDashboardSlice("quotaHistory", state.quotaHistory, state.quotaHistorySnapshotRequestKey, account, state.quotaHistoryLastSuccess);
    renderQuotaHistory();
  } else if (pending || state.cacheProvenance.quotaHistory || (state.quotaHistory?.accountRuns?.length
      && state.quotaHistoryWindowAccount !== currentQuotaWindowAccount())) {
    renderQuotaHistory();
  }
}

window.addEventListener("tokenscope:quota-reading", () => {
  const account = quotaAccountOfNow();
  confirmQuotaHistoryAccount(account);
  if (account && state.runwayRateRead?.account !== account) state.runwayRateRead = null;
  const slice = lastGoodDashboardCache.slices.runway;
  if (!liveQuota.current || !slice) return;
  if (account && slice.account !== account && slice.value?.quota) {
    discardLastGoodDashboardSlice("runway");
    // /live can beat the idle restore. Leave the machine's burn windows
    // for that pass, with their original time and without the old rate.
    const value = { ...slice.value, quota: null };
    if (state.runway) state.runway = value;
    else lastGoodDashboardCache.slices.runway = { ...slice, account: null, value };
  } else if (!state.cacheProvenance.runway) return;
  if (state.runway) renderAdvancedRunway();
});
window.addEventListener("tokenscope:quota-scope-changed", () => {
  // Reject in-flight answers. A packet already received has per-run
  // ownership evidence to reconcile once the new login is known.
  invalidateQuotaHistoryReads();
  state.quotaHistoryAccount = null;
  state.runwayRateRead = null;
  for (const name of ["quotaHistory", "runway"]) if (state[name]) state.cacheProvenance[name] = true;
  if (state.quotaHistory) renderQuotaHistory();
  if (state.runway) renderAdvancedRunway();
  if (!document.hidden) void refreshQuotaHistory();
});
function redrawQuotaHistoryIfResized() {
  const chart = $("#quota-history-chart");
  const width = chart?.getBoundingClientRect?.().width || chart?.clientWidth || 0;
  if (width > 0 && Math.abs(width - state.quotaHistoryRenderedWidth) > 2) renderQuotaHistory();
}

// A reload or drill-through that opens on OpenAI still starts both charts beside /live.
window.addEventListener("tokenscope:codex-opened", () => { startGlanceChartFirstReads(); });
// Cards that changed while nobody saw them, or never had a place, get it before the page's first frame.
window.addEventListener("tokenscope:codex-shown", () => { showKeptPanels(); refreshLayoutMasonry(); });
window.addEventListener("tokenscope:codex-selected", () => {
  adoptCodexGlancePrewarm();
  redrawQuotaHistoryIfResized();
  if (!state.usageSummary) void refreshAuxiliary({ force: true, includeHistory: false });
  void refreshForegroundVisibleSlices().then(readRestOfCodexPage);
});
window.addEventListener("resize", () => {
  clearTimeout(state.layoutProfileResizeTimer);
  state.layoutProfileResizeTimer = setTimeout(() => {
    state.layoutProfileResizeTimer = null;
    if (!state.settings) return;
    applySavedLayout();
    redrawQuotaHistoryIfResized();
    if (state.layoutEditing) {
      const status = $("#layout-edit-status");
      if (status) status.textContent = layoutUsesGridColumns()
        ? "拖动“移动”可实时预览落位；右下角可同时调宽高；每张卡片的尺寸互不篡改。"
        : "窄屏卡片固定全宽；拖动可实时预览顺序，右下角只调整高度。";
    }
  }, 250);
});
window.addEventListener("beforeunload", () => {
  stopPageActivity({ abortRequests: true });
  writeLastGoodDashboardSlices(true);
});

initializeAdvancedAnalyticsControls();
observeDashboardPanels();
installDashboardModeControls();
installDashboardNavigation();
if (!token) {
  showDashboard();
  setHealth("stale", "缺少本地令牌");
  $("#freshness").textContent = "请从 TokenScope 托盘重新打开";
} else {
  installLayoutEditing();
  const prepainted = restoreAppearance();
  if (prepainted) showDashboard();
  if (initialCachedAt) {
    render();
    $("#freshness").textContent =
      `上次成功缓存 ${initialCachedAt.toLocaleTimeString("zh-CN")} · 正在刷新`;
    setHealth("stale", "正在刷新缓存数据");
  }
  // The overview comes first. Its hidden neighbour is filled in when the browser has time, or when it is opened.
  if (document.body.dataset.provider === "overview") void whenIdle().then(showKeptPanels);
  else showKeptPanels();
  if (!document.hidden) connectEvents();
  const settingsTask = loadSettings().finally(() => {
    if (!prepainted) showDashboard();
  });
  const firstUsefulDataTask = refresh({ deferAuxiliary: true });
  if (view === "full") {
    void loadQuotaInterruptions(api, document).then(gaps => {
      state.quotaInterruptions = gaps;
      if (gaps.length && state.quotaHistory) renderQuotaHistory();
    });
  }
  // A-51: both first-screen charts read beside /live; a layout that only
  // appears with the settings starts them as soon as it is on screen.
  startGlanceChartFirstReads();
  // A settings failure still surfaces through the Promise.all below.
  void settingsTask.then(startGlanceChartFirstReads, () => {});
  await Promise.all([settingsTask, firstUsefulDataTask]);
  const glanceHistoryRead = startGlanceChartFirstReads();
  await refreshAuxiliary({ includeHistory: !glanceHistoryRead });
  scheduleVisibleAnalysisRefresh();
  scheduleSlowAnalyticsAgeRefresh();
  if (document.body.dataset.provider === "codex") void readRestOfCodexPage();
}
