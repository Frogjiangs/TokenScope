// A-51 glance charts: quota consumption/reset history and the recent Token
// flow open on the last day and the last hour, start their first reads beside
// /live instead of behind the heavy summary/capacity/catalog reads, do not
// repeat those reads during start-up, keep a range the user picked, and stay
// compact without dropping any control, count, gap, reset, axis or keyboard
// reading. Offline: app.js functions run in a VM with a fake API and clock.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { runInNewContext } from "node:vm";
import { loadQuotaInterruptions } from "../../src/TokenScope.App/wwwroot/quota-history-coverage.js";

const read = name => readFile(new URL(`../../src/TokenScope.App/wwwroot/${name}`, import.meta.url), "utf8");
const [js, html, css] = await Promise.all([read("app.js"), read("index.html"), read("styles.css")]);

function between(from, to, { includeEnd = false } = {}) {
  const start = js.indexOf(from);
  assert.ok(start >= 0, `${from.trim()} could not be found in app.js.`);
  const end = js.indexOf(to, start + from.length);
  assert.ok(end > start, `${to.trim()} could not be found after ${from.trim()}.`);
  return js.slice(start, includeEnd ? end + to.length : end);
}

const source = {
  cadences: between("const auxiliaryRefreshMilliseconds", "const eventReconnectDelaysMilliseconds"),
  state: between("const state = {", "\nfunction hydrateLastGoodSlice"),
  ranges: between("const historyRanges = Object.freeze({", "let initialHistoryRequestKey"),
  auxiliaryDue: between("function auxiliarySliceIsDue(", "function formatBytes("),
  historyRange: between("function selectedHistoryRange()", "function usageAnalyticsPath()"),
  refresh: between("async function refresh({", "\nasync function refreshAuxiliary("),
  auxiliary: between("async function refreshAuxiliary(", "function scheduleLowPriorityAuxiliary("),
  historyRead: between("async function refreshHistorySeriesOnly(", "async function refreshSelectedUsageAnalytics"),
  sliceTimer: between("function scheduleTelemetrySliceRefresh()", "function stopPageActivity"),
  deferred: between("function scheduleVisibleAnalysisRefresh(", "function advancedAnalyticsScheduleRefresh()"),
  parseDate: between("function advancedAnalyticsParseLocalDate(", "\n}\n", { includeEnd: true }),
  quotaRange: between("function quotaHistoryRangeSelection()", "function quotaHistoryLinearPathData("),
  quotaRead: between("async function refreshQuotaHistory()", "function initializeAdvancedAnalyticsControls()"),
  bootstrap: between("  const settingsTask = loadSettings()", "scheduleSlowAnalyticsAgeRefresh();", { includeEnd: true }),
};

const silent = [
  "renderStaleDashboardBlocker", "renderLiveOverview", "renderProcesses", "renderHistory",
  "renderQuotaHistory", "acceptUsageSummary", "renderSessionView", "renderUsageCapacityEstimate",
  "render", "setHealth", "saveLastGoodDashboardSlice", "scheduleRefresh", "refreshSpeed",
  "refreshAdvancedAnalytics", "refreshUsageReport", "refreshForegroundUsageSummary",
  "applySessionCatalogPage", "acknowledgeSessionTitleRefresh", "scheduleSessionTitleRefresh",
  "scheduleLowPriorityAuxiliary", "scheduleSlowAnalyticsAgeRefresh", "connectEvents", "quotaAccountOfNow",
];

const flush = async (rounds = 12) => {
  for (let round = 0; round < rounds; round += 1) await new Promise(resolve => setImmediate(resolve));
};

// Runs the real start-up block of app.js with the real chart, slice-timer,
// live and auxiliary functions. Only the network, the clock, rendering and
// card visibility are simulated.
function startup({
  prefs = {},
  prepainted = true,
  opening = "codex",
  visible = ["history", "quota-history", "usage-summary", "sessions"],
} = {}) {
  const clock = { now: Date.parse("2026-12-12T21:00:00Z") };
  const startedAt = clock.now;
  const requests = [];
  const timers = new Map();
  let timerId = 0;
  let shellVisible = prepainted;
  let finishSettings = null;
  const context = {
    console, URLSearchParams, AbortController, queueMicrotask, loadQuotaInterruptions,
    Date: class extends Date { static now() { return clock.now; } },
    token: "local-test-token",
    view: "full",
    document: { hidden: false, body: { dataset: opening ? { provider: opening } : {} } },
    lastGoodDashboardCache: { slices: {} },
    initialViewPreferences: prefs,
    initialDashboardMode: "basic",
    api: path => new Promise((resolve, reject) => {
      requests.push({ path, resolve, reject, at: clock.now - startedAt, settled: false });
    }),
    apiRequestWasAborted: () => false,
    setTimeout: (callback, delay) => {
      timerId += 1;
      timers.set(timerId, { callback, due: clock.now + Math.max(0, Number(delay) || 0) });
      return timerId;
    },
    clearTimeout: id => { timers.delete(id); },
    dashboardCardIsVisible: id => shellVisible && visible.includes(id),
    nearDashboardPanel: () => true,
    advancedAnalyticsCardIsVisible: id => id === "quota-history" && shellVisible && visible.includes(id),
    loadSettings: () => new Promise(resolve => { finishSettings = resolve; }),
    showDashboard: () => { shellVisible = true; },
    $: () => ({ textContent: "" }),
    usageAnalyticsSnapshotDate: () => null,
    sessionCatalogPath: () => "/api/v1/sessions/page?limit=50",
    usageAnalyticsPath: () => "/api/v1/analytics/usage?hours=24&limit=12",
    sessionWithoutCapturedContent: value => value,
    ...Object.fromEntries(silent.map(name => [name, () => {}])),
    bootstrapDone: null,
    inspect: null,
    openCharts: null,
  };
  runInNewContext(`${source.cadences}
${source.ranges}
${source.state}
${source.auxiliaryDue}
${source.historyRange}
${source.refresh}
${source.auxiliary}
${source.historyRead}
${source.sliceTimer}
${source.deferred}
${source.parseDate}
${source.quotaRange}
${source.quotaRead}
const prepainted = ${prepainted};
inspect = () => state;
openCharts = () => startGlanceChartFirstReads();
bootstrapDone = (async () => {
${source.bootstrap}
})();`, context);
  const settle = (prefix, outcome, value) => {
    const request = requests.find(item => !item.settled && item.path.startsWith(prefix));
    assert.ok(request, `No pending request for ${prefix}; seen: ${requests.map(item => item.path).join(", ")}`);
    request.settled = true;
    if (outcome === "reject") request.reject(value);
    else request.resolve(value);
  };
  return {
    context,
    requests,
    state: () => context.inspect(),
    paths: () => requests.map(item => item.path),
    count: prefix => requests.filter(item => item.path.startsWith(prefix)).length,
    pending: prefix => requests.some(item => !item.settled && item.path.startsWith(prefix)),
    resolve: (prefix, value = {}) => settle(prefix, "resolve", value),
    reject: (prefix, error) => settle(prefix, "reject", error),
    finishSettings: () => { assert.ok(finishSettings, "settings were never requested"); finishSettings(); },
    advance: async milliseconds => {
      const target = clock.now + milliseconds;
      for (;;) {
        const next = [...timers.entries()]
          .filter(([, timer]) => timer.due <= target)
          .sort((left, right) => left[1].due - right[1].due)[0];
        if (!next) break;
        timers.delete(next[0]);
        clock.now = Math.max(clock.now, next[1].due);
        next[1].callback();
        await flush();
      }
      clock.now = target;
      await flush();
    },
  };
}

const HISTORY = "/api/v1/history/series";
const QUOTA = "/api/v1/quota/history";
const LIVE = "/api/v1/live";

async function finishStartup(run) {
  if (run.pending(HISTORY)) run.resolve(HISTORY, { points: [], bucketMinutes: 1 });
  if (run.pending(QUOTA)) run.resolve(QUOTA, { points: [] });
  await flush();
  run.finishSettings();
  await flush();
  run.resolve(LIVE, { codex: {} });
  run.resolve("/api/v1/processes", {});
  await flush();
  for (const prefix of ["/api/v1/usage/summary", "/api/v1/usage/capacity", "/api/v1/sessions/page"]) {
    if (run.pending(prefix)) run.resolve(prefix, { generatedAt: null, items: [] });
    await flush();
  }
  await run.context.bootstrapDone;
  await flush();
}

const localDate = (year, month, day, hour, minute) => new Date(year, month - 1, day, hour, minute);
const two = value => String(value).padStart(2, "0");
const shortInstant = date => `${date.getFullYear() === new Date().getFullYear() ? "" : `${date.getFullYear()}/`}`
  + `${two(date.getMonth() + 1)}/${two(date.getDate())} ${two(date.getHours())}:${two(date.getMinutes())}`;

const tests = [
  ["the glance charts open on the last hour and the last day; a range the user picked stays", () => {
    const pick = prefs => {
      const context = { initialViewPreferences: prefs, result: null };
      runInNewContext(`${source.historyRange}
        result = { history: glanceChartInitialRange("history"), quota: glanceChartInitialRange("quota") };`, context);
      return JSON.parse(JSON.stringify(context.result));
    };
    assert.deepEqual(pick({}), {
      history: { key: "1", explicit: false }, quota: { key: "1", explicit: false },
    });
    // A saved view written with another preference only carried the old default.
    assert.deepEqual(pick({ historyRangeKey: "24", quotaHistoryRangeKey: "90" }), {
      history: { key: "1", explicit: false }, quota: { key: "1", explicit: false },
    });
    // Any other saved range was a choice the old default could not have made.
    assert.deepEqual(pick({ historyRangeKey: "168", quotaHistoryRangeKey: "7" }), {
      history: { key: "168", explicit: true }, quota: { key: "7", explicit: true },
    });
    assert.deepEqual(pick({ historyRangeKey: "custom", quotaHistoryRangeKey: "custom" }), {
      history: { key: "custom", explicit: true }, quota: { key: "custom", explicit: true },
    });
    // A user who picked the old default again keeps it once it is marked.
    assert.deepEqual(pick({
      historyRangeKey: "24", historyRangeExplicit: true,
      quotaHistoryRangeKey: "90", quotaHistoryRangeExplicit: true,
    }), { history: { key: "24", explicit: true }, quota: { key: "90", explicit: true } });
    // A view saved without a choice follows the current default; junk is ignored.
    assert.deepEqual(pick({
      historyRangeKey: "6", historyRangeExplicit: false, quotaHistoryRangeKey: "bogus",
    }), { history: { key: "1", explicit: false }, quota: { key: "1", explicit: false } });
  }],
  ["the explicit choice is saved and only set by the range controls", () => {
    const save = between("function saveDashboardViewPreferences()", "function saveLastGoodDashboardSlice(");
    const stored = {};
    runInNewContext(`${save}\nsaveDashboardViewPreferences();`, {
      dashboardViewPreferencesKey: "tokenscope-dashboard-view-v1",
      localStorage: { setItem: (key, value) => { stored[key] = JSON.parse(value); } },
      state: { historyRangeKey: "6", historyRangeExplicit: true, quotaHistoryRangeKey: "1", quotaHistoryRangeExplicit: false },
    });
    const saved = stored["tokenscope-dashboard-view-v1"];
    assert.equal(saved.historyRangeKey, "6");
    assert.equal(saved.historyRangeExplicit, true);
    assert.equal(saved.quotaHistoryRangeKey, "1");
    assert.equal(saved.quotaHistoryRangeExplicit, false);
    const handlers = [
      between('$(".history-range-switcher").addEventListener("click"', "\n});\n"),
      between('$("#history-custom-range").addEventListener("submit"', "\n});\n"),
      between('$("#quota-history-range").addEventListener("change"', "\n});\n"),
      between('$("#quota-history-custom-range").addEventListener("submit"', "\n});\n"),
    ];
    for (const handler of handlers) {
      assert.match(handler, /state\.(?:quotaHistoryRangeExplicit|historyRangeExplicit) = true;[\s\S]*saveDashboardViewPreferences\(\)/);
    }
    assert.equal((js.match(/RangeExplicit = true;/g) || []).length, 4,
      "Only the four range controls mark a range as the user's own.");
  }],
  ["start-up reads both charts beside /live and before the heavy auxiliary reads", async () => {
    const run = startup();
    await flush();
    const history = run.requests.find(item => item.path.startsWith(HISTORY));
    const quota = run.requests.find(item => item.path.startsWith(QUOTA));
    assert.ok(history && quota, `Both chart reads must start at once; seen ${run.paths().join(", ")}`);
    const coverage = "/api/v1/quota/sampling-coverage";
    const samePage = loadQuotaInterruptions(run.context.api, run.context.document);
    await flush();
    assert.equal(run.count(coverage), 1, "both consumers share one service coverage read");
    run.resolve(coverage, { gaps: [] });
    await samePage;
    assert.equal(history.at, 0);
    assert.equal(quota.at, 0);
    assert.ok(run.pending(LIVE), "The chart reads must not wait for /live.");
    assert.equal(run.count("/api/v1/usage/summary"), 0, "Nothing heavy starts before the charts.");
    assert.match(history.path, /bucketMinutes=1\b/);
    assert.match(history.path, /hours=1\b/);
    assert.ok(quota.path.endsWith("days=1"));
    await finishStartup(run);
    assert.equal(run.count("/api/v1/usage/summary"), 1, "The auxiliary batch still runs after /live.");
    assert.equal(run.count(HISTORY), 1, "The auxiliary batch must not read the Token flow again.");
    await run.advance(1200);
    assert.equal(run.count(QUOTA), 1, "The deferred analysis pass must not read a quota curve that is current.");
    // The first telemetry signal waits for the normal slice cadence.
    await run.advance(13000);
    assert.equal(run.count(HISTORY), 1);
    await run.advance(2000);
    assert.equal(run.count(HISTORY), 2, "The Token flow keeps its 15-second live cadence.");
    assert.equal(run.count(QUOTA), 1);
  }],
  ["an overview that opens first keeps both chart reads out of the start-up requests", async () => {
    // A saved layout is painted before the supplier switch has named the view, so at this point
    // the OpenAI cards still have a box.
    const cards = ["history", "quota-history", "usage-summary", "sessions"];
    const run = startup({ opening: null, visible: cards });
    await flush();
    assert.equal(run.count(HISTORY) + run.count(QUOTA), 0, `Seen ${run.paths().join(", ")}`);
    assert.ok(run.pending(LIVE));
    run.context.document.body.dataset.provider = "overview";
    cards.length = 0;
    run.finishSettings();
    await flush();
    run.resolve(LIVE, { codex: {} });
    run.resolve("/api/v1/processes", {});
    await run.context.bootstrapDone;
    await run.advance(1200);
    assert.equal(run.count(HISTORY) + run.count(QUOTA), 0, "The hidden OpenAI cards stay cold.");
  }],
  ["a page that opens on OpenAI reads both charts as soon as the view is named, and only once", async () => {
    const run = startup({ opening: null });
    await flush();
    run.context.document.body.dataset.provider = "codex";
    run.context.openCharts();
    await flush();
    assert.equal(run.count(HISTORY), 1);
    assert.equal(run.count(QUOTA), 1);
    assert.ok(run.pending(LIVE), "The charts must not wait for /live.");
    await finishStartup(run);
    await run.advance(1200);
    assert.equal(run.count(HISTORY), 1);
    assert.equal(run.count(QUOTA), 1);
  }],
  ["a layout that appears with the settings starts the charts before /live finishes", async () => {
    const run = startup({ prepainted: false });
    await flush();
    assert.equal(run.count(HISTORY) + run.count(QUOTA), 0, "Hidden cards stay cold.");
    run.finishSettings();
    await flush();
    assert.equal(run.count(HISTORY), 1);
    assert.equal(run.count(QUOTA), 1);
    assert.ok(run.pending(LIVE), "The charts must not wait for /live once the layout is on screen.");
    await finishStartup(run);
    await run.advance(1200);
    assert.equal(run.count(HISTORY), 1);
    assert.equal(run.count(QUOTA), 1);
  }],
  ["a range the user picked is what start-up reads", async () => {
    const run = startup({ prefs: { historyRangeKey: "168", quotaHistoryRangeKey: "30" } });
    await flush();
    const history = run.requests.find(item => item.path.startsWith(HISTORY));
    assert.match(history.path, /hours=168\b/);
    assert.match(history.path, /bucketMinutes=240\b/);
    assert.ok(run.requests.find(item => item.path.startsWith(QUOTA)).path.endsWith("days=30"));
    assert.equal(run.state().historyRangeExplicit, true);
    assert.equal(run.state().quotaHistoryRangeExplicit, true);
    const legacy = startup({ prefs: { historyRangeKey: "24", quotaHistoryRangeKey: "90" } });
    await flush();
    assert.match(legacy.requests.find(item => item.path.startsWith(HISTORY)).path, /hours=1\b/);
    assert.ok(legacy.requests.find(item => item.path.startsWith(QUOTA)).path.endsWith("days=1"));
  }],
  ["a hidden Token flow stays cold and the auxiliary batch keeps its own visibility rule", async () => {
    const run = startup({ visible: ["quota-history", "usage-summary", "sessions"] });
    await flush();
    assert.equal(run.count(HISTORY), 0);
    assert.equal(run.count(QUOTA), 1);
    await finishStartup(run);
    await run.advance(20000);
    assert.equal(run.count(HISTORY), 0);
    assert.equal(run.count(QUOTA), 1);
  }],
  ["a failed first Token flow read is retried as soon as the layout is confirmed", async () => {
    const run = startup();
    await flush();
    run.reject(HISTORY, new Error("temporary"));
    await flush();
    assert.equal(run.state().historySeriesError, "temporary");
    run.finishSettings();
    await flush();
    assert.equal(run.count(HISTORY), 2, "The retry starts before /live and the auxiliary batch.");
    assert.ok(run.pending(LIVE));
    await finishStartup(run);
    assert.equal(run.count(HISTORY), 2, "The auxiliary batch does not add a third read.");
  }],
  ["the deferred pass still refreshes a quota curve that is no longer current", async () => {
    const run = startup();
    await flush();
    run.resolve(QUOTA, { points: [] });
    run.resolve(HISTORY, { points: [], bucketMinutes: 1 });
    await flush();
    await run.advance(61000);
    await finishStartup(run);
    await run.advance(1200);
    assert.equal(run.count(QUOTA), 2, "A curve read more than a minute ago is read again.");
  }],
  ["the current-read check follows the selected range, in-flight reads and failures", () => {
    const check = (patch, now = 100000) => {
      const context = {
        state: {
          quotaHistory: { points: [] }, quotaHistoryError: null, quotaHistoryLoading: false,
          quotaHistoryRequestKey: null, quotaHistorySnapshotRequestKey: "range:1:1",
          quotaHistoryLastSuccess: 90000, quotaHistoryRangeKey: "1",
          quotaHistoryCustomFrom: "", quotaHistoryCustomTo: "", ...patch,
        },
        Date: class extends Date { static now() { return now; } },
        telemetrySliceRefreshMilliseconds: { quota: 60000 },
        result: null,
      };
      runInNewContext(`${source.ranges}${source.parseDate}${source.quotaRange}${source.quotaRead}
        result = quotaHistoryReadIsCurrent();`, context);
      return context.result;
    };
    assert.equal(check({}), true);
    assert.equal(check({}, 151000), false, "Older than the quota slice cadence.");
    assert.equal(check({ quotaHistoryError: "500" }), false);
    assert.equal(check({ quotaHistoryRangeKey: "7" }), false, "Another range is not current.");
    assert.equal(check({ quotaHistory: null, quotaHistoryLoading: true, quotaHistoryRequestKey: "range:1:1" }), true);
  }],
  ["start-up reads stay off in hidden pages and non-full views", () => {
    for (const [view, hidden] of [["full", true], ["compact", false], ["overlay", false]]) {
      let reads = 0;
      const context = {
        token: "local-test-token", view, document: { hidden },
        dashboardCardIsVisible: () => true, advancedAnalyticsCardIsVisible: () => true,
        refreshHistorySeriesOnly: () => { reads += 1; }, refreshQuotaHistory: () => { reads += 1; },
        state: {}, result: null,
      };
      runInNewContext(`${source.quotaRead}\nresult = startGlanceChartFirstReads();`, context);
      assert.equal(context.result, false);
      assert.equal(reads, 0, `${view}/${hidden} must not read the glance charts`);
    }
  }],
  ["the coverage line keeps all four ranges in short local form; the full sentence stays on it", () => {
    const helpers = between("function chartNiceScale(", "function formatHistoryTime(");
    const history = between("function tokenFlowTimeCoverageState(", "function renderDimension(");
    const year = new Date().getFullYear();
    const run = (mode, coverage) => {
      const nodes = new Map();
      const node = selector => {
        if (!nodes.has(selector)) nodes.set(selector, {
          textContent: "", innerHTML: "", attributes: {}, style: {}, hidden: false, offsetWidth: 100,
          classList: { toggle() {}, add() {}, remove() {} },
          setAttribute(name, value) { this.attributes[name] = value; },
          removeAttribute(name) { delete this.attributes[name]; },
          querySelector: child => node(child),
          getBoundingClientRect: () => ({ left: 0, top: 0, width: 900, height: 200 }),
        });
        return nodes.get(selector);
      };
      const start = localDate(year, 12, 12, 20, 31);
      const series = {
        bucketMinutes: 1,
        windowStart: start.toISOString(), windowEnd: new Date(start.getTime() + 3 * 60000).toISOString(),
        points: [0, 1, 2].map(index => ({
          bucketStart: new Date(start.getTime() + index * 60000).toISOString(),
          totalTokens: index === 1 ? 0 : 1000 * (index + 1),
          hasSamples: index !== 1,
          coverageState: index === 1 ? "no_event" : "exact",
        })),
        ...coverage,
      };
      const context = {
        state: { accountingMode: mode, cacheProvenance: {}, historySeriesError: null, historyPlot: null },
        series, $: node, $$: () => [],
        historyGeometry: { width: 900, height: 260, left: 0, right: 900, top: 12, bottom: 218 },
        selectedHistoryRange: () => ({ key: "1", label: "1 小时", hours: 1, bucketMinutes: 1 }),
        historyRangeRequestKey: () => "1", renderHistoryAxis: () => {}, escapeHtml: String,
        integer: { format: String }, formatInteger: value => String(value), formatHistoryTime: String,
        lastSuccessLabel: () => "test",
      };
      runInNewContext(`${helpers}${history}\nrenderHistory(series);`, context);
      return { coverage: node("#history-coverage"), meta: node("#history-meta").textContent };
    };
    const database = [localDate(year - 1, 9, 22, 10, 0), localDate(year, 12, 12, 21, 30)];
    const estimate = [localDate(year, 10, 1, 8, 0), localDate(year, 11, 30, 23, 0)];
    const view = [localDate(year, 12, 12, 20, 31), localDate(year, 12, 12, 21, 31)];
    const ranges = {
      databaseCoverageStart: database[0].toISOString(), databaseCoverageEnd: database[1].toISOString(),
      exactCoverageStart: database[0].toISOString(), exactCoverageEnd: database[1].toISOString(),
      effectiveFrom: view[0].toISOString(), effectiveTo: view[1].toISOString(),
    };
    const span = ([from, to]) => from.toDateString() === to.toDateString()
      ? `${shortInstant(from)}–${two(to.getHours())}:${two(to.getMinutes())}`
      : `${shortInstant(from)}–${shortInstant(to)}`;
    const withEstimate = run("inclusive", {
      ...ranges, estimatedCoverageStart: estimate[0].toISOString(), estimatedCoverageEnd: estimate[1].toISOString(),
    });
    assert.equal(withEstimate.coverage.textContent,
      `库内可用 ${span(database)} · 精确 同库内范围 · 估算 ${span(estimate)} · 当前视图 ${span(view)}`);
    assert.match(span(database), new RegExp(`^${year - 1}/09/22 10:00–12/12 21:30$`), "Another year is spelled out.");
    assert.match(withEstimate.coverage.title, /^数据库可用覆盖（精确 \+ 估算）：.* · 精确：.* · 估算：.* · 当前视图：/);
    const exactOnly = run("inclusive", { ...ranges, exactCoverageStart: estimate[0].toISOString() });
    assert.match(exactOnly.coverage.textContent, new RegExp(`· 精确 ${span([estimate[0], database[1]])} · 估算 库内无估算样本 ·`));
    const exact = run("exact", ranges);
    assert.equal(exact.coverage.textContent, `库内精确 ${span(database)} · 当前视图 ${span(view)}`);
    assert.match(exact.coverage.title, /^数据库精确数据覆盖：/);
    const missing = run("exact", { effectiveFrom: view[0].toISOString(), effectiveTo: view[1].toISOString() });
    assert.match(missing.coverage.textContent, /^库内精确 暂无精确样本 · 当前视图 /, "A missing range is named.");
    for (const count of ["个时间桶", "个有记录桶", "个无事件桶", "个无观测桶", "个来源缺口桶"]) {
      assert.ok(exact.meta.includes(count), `${count} stays in the bucket counts`);
    }
    assert.match(exact.meta, /^1 分钟\/点 · 3 个时间桶 · 2 个有记录桶 · 1 个无事件桶 · 0 个无观测桶 · 0 个来源缺口桶$/,
      "The bucket width leads the raw counts; the Token unit stays on the value axis.");
  }],
  ["both cards keep their identity, every control, legend and keyboard reading", () => {
    const card = (pattern, label) => {
      const match = html.match(pattern);
      assert.ok(match, `${label} card could not be isolated`);
      return match[0];
    };
    const flow = card(/<section id="realtime" class="card chart-card[^"]*" data-card-id="history">[\s\S]*?\n      <\/section>/, "Token flow");
    const quota = card(/<section[^>]*class="card quota-history-card[^"]*" data-card-id="quota-history"[^>]*>[\s\S]*?\n      <\/section>/, "quota history");
    assert.doesNotMatch(flow + quota, /data-display-tier/, "Both charts show in basic and advanced view.");
    assert.match(flow, /<h2 id="history-title">1 小时完整 Token 流<\/h2>/);
    assert.match(flow, /data-history-range="1" class="active" aria-pressed="true">1 小时</);
    assert.equal((flow.match(/data-history-range="/g) || []).length, 8);
    assert.equal((flow.match(/aria-pressed="true"/g) || []).length, 1);
    assert.match(flow, /id="history-backfill-now"/);
    assert.match(flow, /id="history-custom-range"/);
    assert.match(flow, /<div class="history-facts">\s*<div id="history-meta" class="history-meta" role="status" aria-live="polite">[^<]*<\/div>\s*<div id="history-coverage" class="history-coverage" role="status" aria-live="polite">/);
    assert.match(flow, /Token\/1 分钟/);
    assert.match(flow, /id="history-chart" tabindex="0" aria-label="[^"]*左右键[^"]*Home\/End/);
    assert.match(flow, /未观测断线 · 虚线边界表示已确认的来源缺口/);
    assert.match(flow, /悬停或按左右键看明细/);
    assert.match(quota, /id="quota-history-window"/);
    assert.match(quota, /id="quota-history-range"/);
    assert.doesNotMatch(quota.match(/<select id="quota-history-range">[\s\S]*?<\/select>/)[0], /selected/,
      "Without a saved choice the range opens on its first option, the last day.");
    assert.match(quota, /<select id="quota-history-range">\s*<option value="1">最近 1 天<\/option>/);
    for (const option of ["7", "30", "90", "180", "366", "custom"]) assert.match(quota, new RegExp(`<option value="${option}">`));
    assert.match(quota, /id="quota-history-chart" tabindex="0" aria-label="[^"]*左右键[^"]*Home\/End/);
    assert.match(quota, /观测到的额度重置/);
    assert.match(quota, /quota-local-legend-item/);
    assert.match(quota, /本地时间 · 停采、重置或间隔超 1 小时断线，不补零/);
  }],
  ["compact styles stay inside the two cards and keep axes, focus rings and targets readable", () => {
    const start = css.indexOf("/* A-51 glance charts:");
    assert.ok(start >= 0, "The glance chart block is missing.");
    // The shared below-axis readout (.plot-readout) belongs to another author;
    // only this block's own card-scoped rules are checked here.
    const block = css.slice(start)
      .replace(/\/\*[\s\S]*?\*\//g, "")
      .replace(/[^{}]*\.plot-readout[^{}]*\{[^}]*\}/g, "");
    const selectors = [...block.matchAll(/(?:^|[;}]\s*)([^;{}@]+)\{/g)].map(match => match[1].trim())
      .filter(selector => selector && !selector.startsWith("@"));
    assert.ok(selectors.length >= 10);
    for (const selector of selectors) {
      for (const part of selector.split(/,(?![^()]*\))/)) {
        assert.match(part, /#realtime|\.quota-history-card/, `${part.trim()} must stay scoped to the two chart cards`);
      }
    }
    const desktop = block.slice(block.indexOf("@media (min-width: 761px)"));
    const height = desktop.match(/:not\(\.layout-height-fixed\) \.quota-history-chart \{\s*height: clamp\((\d+)px, (\d+)vh, (\d+)px\);/);
    assert.ok(height, "The desktop plot height must scale with the viewport and skip user-sized cards.");
    assert.ok(Number(height[1]) >= 170 && Number(height[3]) <= 220, "Plots stay within 170-220px.");
    assert.equal(Number(height[1]) <= 900 * Number(height[2]) / 100, true);
    assert.match(block.slice(0, block.indexOf("@media")), /#realtime:not\(\.layout-height-fixed\) \.history-chart,\s*\.quota-history-card:not\(\.layout-height-fixed\) \.quota-history-chart \{ height: 200px; \}/,
      "Narrow screens keep a full 200px plot.");
    const ring = css.match(/\.history-chart:focus-visible, \.quota-history-chart:focus-visible \{ outline: (\d+)px solid var\(--accent\); outline-offset: (\d+)px; \}/);
    assert.ok(ring);
    const reach = Number(ring[1]) + Number(ring[2]);
    assert.ok(Number(block.match(/\.chart-y-unit \{ bottom: calc\(100% \+ (\d+)px\); \}/)[1]) > reach, "The unit caption stays outside the focus ring.");
    assert.ok(Number(block.match(/\.chart-legend \{\s*margin-top: (\d+)px;/)[1]) > reach, "The legend stays below the focus ring.");
    for (const [, value] of block.matchAll(/min-height: (\d+)px/g)) {
      assert.ok(Number(value) >= 24, "Compact controls keep a 24px target.");
    }
    for (const control of ["#realtime .history-range-switcher button", "#realtime #history-backfill-now", ".quota-history-card .inline-select select"]) {
      assert.ok(block.indexOf(control) > block.indexOf("@media (min-width: 761px)"),
        `${control} is only compacted on desktop; touch layouts keep their larger targets`);
    }
    assert.match(block, /body\[data-view="full"\]:not\(\.layout-editing\) :is\(#realtime, \.quota-history-card\)\.card \{\s*padding: clamp\(/,
      "Layout editing keeps its own padding for the resize controls.");
    assert.doesNotMatch(block, /display:\s*none|visibility:\s*hidden|text-overflow|-webkit-line-clamp|overflow:\s*hidden/,
      "Nothing is hidden or clipped to save space.");
  }],
  ["start-up wiring: charts first, settings follow-up, auxiliary batch without a second Token flow read", () => {
    const bootstrap = source.bootstrap;
    const order = [
      "const firstUsefulDataTask = refresh({ deferAuxiliary: true });",
      "startGlanceChartFirstReads();",
      "void settingsTask.then(startGlanceChartFirstReads",
      "await Promise.all([settingsTask, firstUsefulDataTask]);",
      "const glanceHistoryRead = startGlanceChartFirstReads();",
      "await refreshAuxiliary({ includeHistory: !glanceHistoryRead });",
      "scheduleVisibleAnalysisRefresh();",
    ].map(fragment => bootstrap.indexOf(fragment));
    assert.ok(order.every(index => index >= 0), "Start-up fragments are missing.");
    assert.deepEqual([...order].sort((left, right) => left - right), order, "Start-up order changed.");
    assert.match(source.deferred, /advancedAnalyticsCardIsVisible\("quota-history"\) && !quotaHistoryReadIsCurrent\(\)/);
  }],
];

let passed = 0;
for (const [name, run] of tests) {
  try {
    await run();
    passed += 1;
    process.stdout.write(`PASS ${name}\n`);
  } catch (error) {
    process.stdout.write(`FAIL ${name}\n${error?.stack || error}\n`);
  }
}
process.stdout.write(`RESULT total=${tests.length} passed=${passed} failed=${tests.length - passed}\n`);
if (passed !== tests.length) process.exitCode = 1;
