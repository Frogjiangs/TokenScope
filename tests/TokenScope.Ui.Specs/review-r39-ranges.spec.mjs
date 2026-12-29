// The other cards of the Codex page keep what they have shown. A curve, a list, a report or the reading of a session
// says which range or session it belongs to until the answer for the chosen one is there, and counts that an answer
// leaves out stay with their time.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { runInNewContext } from "node:vm";
import * as dashboard from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import { pathToFileURL } from "node:url";

const web = process.env.WEB ? pathToFileURL(process.env.WEB + "/") : new URL("../../src/TokenScope.App/wwwroot/", import.meta.url);
const app = await readFile(new URL("app.js", web), "utf8");
function cut(from, to) {
  const a = app.indexOf(from), b = app.indexOf(to, a);
  assert.ok(a >= 0 && b > a, from);
  return app.slice(a, b);
}
const whole = name => cut("function " + name + "(", "\n}") + "\n}";
const handler = start => cut(start, "\n});") + "\n});";
const source = [
  cut("const historyRanges = Object.freeze({", "const quotaHistoryRanges"),
  ...["formatInteger", "lastSuccessLabel", "usageAnalyticsSnapshotDate", "usageAnalyticsFreshnessPresentation", "sessionCatalogPath",
    "applySessionCatalogPage", "historyBackfillStatusFacts", "advancedAnalyticsRunwayPath"].map(whole),
  cut("function acknowledgeSessionTitleRefresh(", "// A-51: the two first-screen charts"),
  cut("function usageAnalyticsPath()", "function dashboardCardIsVisible("),
  cut("async function refreshHistorySeriesOnly(", "async function refreshSelectedContentAnalytics()"),
  cut("function speedSampleHasTiming(", "function renderLiveOverview()"),
  cut("function renderSessionCatalogControls(", "function renderSessions("),
  cut("async function refreshAuxiliary(", "function scheduleLowPriorityAuxiliary("),
  cut("function renderUsageAnalytics()", "function formatHistoryTime("),
  cut("function tokenFlowTimeCoverageState(", "function renderContentAnalytics()"),
  cut("function runwaySessionChoices()", "function renderAdvancedRunway()"),
  cut("function advancedAnalyticsDateValue(", "function advancedAnalyticsDownload("),
  handler('$(".history-range-switcher").addEventListener("click"'),
  handler('$("#history-custom-range").addEventListener("submit"'),
  handler('$(".usage-range-switcher").addEventListener("click"'),
  handler('$("#speed-range")?.addEventListener("change"'),
].join("\n");

const minute = 60000, hour = 60 * minute, noon = Date.parse("2026-12-21T17:00:00Z");
const clock = at => new Date(at).toLocaleTimeString("zh-CN");
const settle = async () => { for (let i = 0; i < 6; i++) await new Promise(resolve => setImmediate(resolve)); };

function page() {
  let now = noon;
  const iso = (delta = 0) => new Date(now + delta).toISOString();
  class Clock extends Date {
    constructor(...at) { super(...(at.length ? at : [now])); }
    static now() { return now; }
  }
  const nodes = new Map(), timers = [], asked = [], seen = { rows: [] };
  class Node {
    constructor(name) { Object.assign(this, { name, textContent: "", innerHTML: "", title: "", className: "", value: "", style: {}, dataset: {}, attributes: {}, listeners: {}, offsetWidth: 100 }); }
    classList = { toggle() {}, add() {}, remove() {}, contains: () => true };
    setAttribute(name, value) { this.attributes[name] = String(value); }
    removeAttribute(name) { delete this.attributes[name]; }
    addEventListener(type, work) { this.listeners[type] = work; }
    querySelector(child) { return child === ".subagent-trace" ? null : node(this.name + " " + child); }
    getBoundingClientRect() { return { left: 0, top: 0, width: 900, height: 260 }; }
    focus() {}
  }
  const node = name => nodes.get(name) ?? nodes.set(name, new Node(name)).get(name);
  const buttons = (kind, keys) => keys.map(key => Object.assign(new Node(kind + key), { dataset: { [kind]: String(key) } }));
  const history = buttons("historyRange", [1, 24, 168, "custom"]), usage = buttons("usageRange", [0, 24, 168, 720]);
  const state = {
    cacheProvenance: {}, accountingMode: "exact", overview: { activeSessions: [] },
    historyRangeKey: "24", historySeries: null, historySeriesRequestKey: null, historySeriesError: null, historyPlot: null,
    speed: null, speedRangeHours: 24, speedRequestRevision: 0, speedPlot: [], usageAnalytics: null, usageRangeHours: 24, usageTab: "projects",
    sessionCatalog: null, sessionCatalogRequestKey: null, sessionCatalogRevision: 0, sessionOffset: 0, sessionLimit: 2, sessionFilter: "",
    sessionSort: { key: "lastEventAt", direction: "desc" }, usageReportRevision: 0, usageReport: null, otel: null,
    contentAnalyticsRequestRevision: 0, auxiliarySliceLastAttempt: {}, auxiliarySliceLastSuccess: {}, auxiliaryHistoryRevision: 0, sessionTitleRefreshRevision: 0, sessionTitleRefreshCommittedRevision: 0, contentAnalyticsObservedGeneration: null, runwaySessionId: "", runwayContext: { sessionId: "" },
  };
  const run = runInNewContext(source + "\n({ refreshHistorySeriesOnly, refreshSpeed, renderSpeed, refreshSelectedUsageAnalytics, refreshSessionCatalog, refreshAuxiliary,"
    + " renderSessionCatalogControls, refreshUsageReport, renderOtel, applyContentStorageSnapshot, syncRunwaySession, renderRunwayContext })", {
    state, token: "token", view: "full", $: node, $$: name => name === "[data-history-range]" ? history : name === "[data-usage-range]" ? usage : [],
    Date: Clock, URLSearchParams, AbortController, queueMicrotask, setTimeout: (work, ms) => timers.push({ at: now + ms, work }),
    document: { hidden: false, activeElement: null, getElementById: () => null }, window: { dispatchEvent() {} },
    api: (path, options) => new Promise((resolve, reject) => asked.push({ path, options, resolve, reject })),
    apiRequestWasAborted: error => error.name === "AbortError", usageAnalyticsRequestTimeoutMilliseconds: 60000,
    waitSteps: dashboard.waitSteps, waitNote: dashboard.waitNote, localZone: () => "America/New_York", integer: { format: String },
    historyGeometry: { width: 900, height: 260, left: 0, right: 900, top: 12, bottom: 218 }, renderHistoryAxis() {}, formatHistoryTime: String,
    formatTokens: value => Number.isFinite(value) ? String(value) : "未知", formatRelative: () => "刚刚", formatProgressPercent: value => value + "%",
    formatSessionTimestamp: value => value && clock(value), nonBlank: value => value?.trim?.() || null, escapeHtml: value => String(value ?? ""),
    projectIdentityOf: item => ({ displayName: item.label }), isRootSession: () => true, isUserTask: () => true, sessionRowsForRender: () => [],
    sessionDisplayTitle: item => item.title, shortSessionId: String, sessionCoverageLabel: String, advancedAnalyticsReason: String,
    advancedAnalyticsCardIsVisible: () => true, dashboardCardIsVisible: () => true, advancedAnalyticsApplyFilter() {}, renderOtelConfigWizard() {},
    saveDashboardViewPreferences() {}, auxiliarySliceIsDue: name => name === "sessionCatalog" || name === "usageSummary", nearDashboardPanel: () => true, acceptUsageSummary() {}, renderUsageCapacityEstimate() {}, scheduleLowPriorityAuxiliary() {}, CustomEvent, refreshMilliseconds: 0, saveLastGoodDashboardSlice() {}, syncTodaySubagents() {}, scheduleSessionTitleRefresh() {},
    renderSessionView: () => { seen.rows = state.sessionCatalog?.items ?? []; run.renderSessionCatalogControls(seen.rows); },
  });
  return { state, run, node, asked, iso, history, usage, seen, time: () => new Clock(),
    pass(ms) {
      now += ms;
      for (const timer of timers.splice(0)) if (timer.at <= now) timer.work(); else timers.push(timer);
    },
    // The newest request that is still waiting gets its answer.
    async answer(value, request = asked.at(-1)) { request.resolve(value); await settle(); },
    async fail(error = "timeout", request = asked.at(-1)) { request.reject(new Error(error)); await settle(); },
    pick(name, dataset) { node(name).listeners.click({ target: { closest: () => ({ dataset }) } }); },
  };
}


// Review of rel/r39: random sequences over every control of the OpenAI page. Each answer carries the range, page or
// session it was made for, so what is drawn can be compared with what it is named. SEEDS and FROM choose the run.
const seeds = Number(process.env.SEEDS ?? 100), from = Number(process.env.FROM ?? 1), steps = Number(process.env.STEPS ?? 60);
function random(seed) {
  let a = seed >>> 0;
  return () => { a = (a + 0x6D2B79F5) >>> 0; let t = a; t = Math.imul(t ^ (t >>> 15), t | 1); t ^= t + Math.imul(t ^ (t >>> 7), t | 61); return ((t ^ (t >>> 14)) >>> 0) / 4294967296; };
}
const labelOf = { 1: "1 小时", 24: "24 小时", 168: "7 天" };
const speedLabel = { 1: "近 1 小时", 24: "近 24 小时", 168: "近 7 天" };
const usageLabel = { 0: "全部历史", 24: "24 小时", 168: "7 天", 720: "30 天" };
const curveOf = h => h.node("#history-chart .line-path").attributes.d;

const controls = {
  history: {
    open(h) { void h.run.refreshHistorySeriesOnly(); },
    choose(h, r) { const key = [1, 24, 168][Math.floor(r() * 3)]; h.pick(".history-range-switcher", { historyRange: String(key) }); },
    refresh(h) { void h.run.refreshHistorySeriesOnly(); },
    mine: request => request.path.startsWith("/api/v1/history/series"),
    make(h, request) {
      const hours = Number(new URLSearchParams(request.path.split("?")[1]).get("hours")), size = hours === 1 ? 1 : hours === 24 ? 5 : 240;
      return { hours, serial: ++h.serial, bucketMinutes: size, windowStart: h.iso(-hours * hour), windowEnd: h.iso(),
        points: [3, 2, 1].map((ago, i) => ({ bucketStart: h.iso(-ago * size * minute), totalTokens: h.serial * (i + 1), hasSamples: true, coverageState: "exact" })) };
    },
    view(h) {
      const value = h.state.historySeries, title = h.node("#history-title").textContent, badge = h.node("#history-badge").textContent;
      return { has: Boolean(curveOf(h)), data: value?.hours, serial: value?.serial, chosen: Number(h.state.historyRangeKey),
        named: Object.keys(labelOf).map(Number).find(key => title.startsWith(labelOf[key])), other: badge.includes("上一范围"), busy: /正在|等待读取/.test(badge), text: title + " | " + badge };
    },
  },
  speed: {
    open(h) { void h.run.refreshSpeed({ force: true }); },
    choose(h, r) { const value = String([1, 24, 168][Math.floor(r() * 3)]); h.node("#speed-range").value = value; h.node("#speed-range").listeners.change({ currentTarget: { value } }); },
    refresh(h) { void h.run.refreshSpeed({ force: true }); },
    mine: request => request.path.startsWith("/api/v1/speed"),
    make(h, request) {
      const hours = Number(/hours=(\d+)/.exec(request.path)[1]);
      return { hours, serial: ++h.serial, indexing: false, latest: { observedAt: h.iso(-5000), tokensPerSecond: h.serial, outputTokens: 10, activeSeconds: 2, model: "m" },
        points: [], buckets: [], bucketMinutes: 5, windowStart: h.iso(-hours * hour), windowEnd: h.iso() };
    },
    view(h) {
      const value = h.state.speed, meta = h.node("#speed-meta").textContent, badge = h.node("#speed-badge").textContent;
      return { has: h.node("#speed-value").textContent !== "未知" && h.node("#speed-value").textContent !== "", data: value?.hours, serial: value?.serial, chosen: h.state.speedRangeHours,
        named: Object.keys(speedLabel).map(Number).find(key => meta.startsWith(speedLabel[key])), other: badge.includes("上一范围"), busy: /正在/.test(badge), text: meta + " | " + badge };
    },
  },
  usage: {
    open(h) { void h.run.refreshSelectedUsageAnalytics(); },
    choose(h, r) { const key = [0, 24, 168, 720][Math.floor(r() * 4)]; h.pick(".usage-range-switcher", { usageRange: String(key) }); },
    refresh(h) { void h.run.refreshSelectedUsageAnalytics({ force: true }); },
    mine: request => request.path.startsWith("/api/v1/analytics/usage"),
    make(h, request) {
      const hours = Number(/hours=(\d+)/.exec(request.path)[1]);
      return { windowHours: hours, lifetime: hours === 0, serial: ++h.serial, generatedAt: h.iso(), projects: [{ key: "p", label: "p", periodExactDeltaTokens: h.serial, sessionCount: 1, lastEventAt: h.iso() }], models: [], tools: [], subAgents: [] };
    },
    view(h) {
      const value = h.state.usageAnalytics, list = h.node("#usage-list").innerHTML, badge = h.node("#usage-analytics-badge").textContent;
      return { has: list.includes("rank-row"), data: value?.windowHours, serial: value?.serial, chosen: h.state.usageRangeHours,
        named: Object.keys(usageLabel).map(Number).find(key => list.includes(usageLabel[key] + " Token 用量")), other: badge.includes("上一范围"), busy: /正在/.test(badge), text: list.replace(/<[^>]+>/g, " ").replace(/\s+/g, " ").slice(0, 120) + " | " + badge };
    },
  },
  sessions: {
    open(h) { h.state.sessionCatalogRequestKey = null; void h.run.refreshSessionCatalog(); },
    choose(h, r) {
      if (r() < .3) { h.state.sessionFilter = ["", "x", "y"][Math.floor(r() * 3)]; h.state.sessionOffset = 0; }
      else h.state.sessionOffset = [0, 2, 4][Math.floor(r() * 3)];
      void h.run.refreshSessionCatalog();
    },
    refresh(h) { void h.run.refreshSessionCatalog(); },
    background(h) { void h.run.refreshAuxiliary({ includeHistory: false, force: true }); },
    mine: request => request.path.startsWith("/api/v1/sessions/page") || request.path.startsWith("/api/v1/usage/"),
    make(h, request) {
      if (!request.path.startsWith("/api/v1/sessions/page")) return { generatedAt: h.iso(), periods: [] };
      const asked = new URLSearchParams(request.path.split("?")[1]), offset = Number(asked.get("offset")), filter = asked.get("filter") ?? "";
      const serial = ++h.serial;
      return { offset, limit: 2, total: 6, items: [0, 1].map(i => ({ sessionId: filter + offset + "-" + i, serial, tag: filter + offset })) };
    },
    view(h) {
      h.run.renderSessionCatalogControls(h.state.sessionCatalog?.items ?? []);
      const rows = h.state.sessionCatalog?.items ?? [], line = h.node("#session-page-summary").textContent, page = /第 (\d+) \/ \d+ 页/.exec(line)?.[1];
      const chosen = h.state.sessionFilter + h.state.sessionOffset, data = rows[0]?.tag;
      // The line names a page only while nothing says that another one is on its way.
      return { has: rows.length > 0, data, serial: rows[0]?.serial, chosen, named: page === undefined ? data : h.state.sessionFilter + (Number(page) - 1) * 2,
        other: /正在按服务器目录刷新|仍为上次的目录/.test(line), busy: /正在/.test(line), text: rows.map(row => row.sessionId) + " | " + line, loose: true };
    },
  },
  context: {
    ids: ["a", "b", "c"],
    open(h) { this.choose(h, () => 0); },
    choose(h, r) {
      const id = this.ids[Math.floor(r() * 3)];
      h.state.overview.activeSessions = this.ids.map(one => ({ sessionId: one, title: "task-" + one, lastEventAt: h.iso(one === id ? 0 : -hour) }));
      h.run.syncRunwaySession();
    },
    refresh(h) { h.run.syncRunwaySession(true); },
    mine: request => /runway/.test(request.path),
    make(h, request) {
      const id = new URLSearchParams(request.path.split("?")[1]).get("sessionId") ?? /sessionId=([^&]+)/.exec(request.path)?.[1];
      const serial = ++h.serial;
      return { context: { sessionId: id, latest: { observedAt: h.iso(), contextTokens: 1, contextWindow: 100000, remainingTokens: (this.ids.indexOf(id) + 1) * 10000 + serial }, sampleCount: 6, pairCount: 15,
        coverageMinutes: 10, interval: { method: "point_only" }, detail: "x" } };
    },
    view(h) {
      const html = h.node("#runway-context-reading").innerHTML, note = html.match(/<div class="context-message">(.*?)<\/div>/)?.[1] ?? "";
      const left = Number(html.match(/剩余 Token<\/span><strong>(.*?)<\/strong>/)?.[1]), data = Number.isFinite(left) ? this.ids[Math.floor(left / 10000) - 1] : undefined;
      const chosen = h.state.runwayContext.sessionId, named = /以下为上一会话的读数：task-(\w)/.exec(note)?.[1] ?? chosen;
      return { has: Number.isFinite(left), data, serial: left % 10000, chosen, named, other: /上一会话/.test(note), busy: /正在/.test(note), text: note + " | " + left };
    },
  },
  report: {
    open(h) { this.choose(h, () => 0); },
    choose(h, r) {
      const group = ["model", "project", "session"][Math.floor(r() * 3)];
      Object.entries({ from: r() < .1 ? "2027-01-01" : "2026-12-01", to: "2026-12-21", period: "day", group }).forEach(([name, value]) => { h.node("#usage-report-" + name).value = value; });
      void h.run.refreshUsageReport();
    },
    refresh(h) { void h.run.refreshUsageReport(); },
    mine: request => request.path.startsWith("/api/v1/reports/usage"),
    make(h, request) {
      const group = ["model", "project", "session"].findIndex(one => request.path.includes(one)), serial = ++h.serial, tokens = (group + 1) * 10000 + serial;
      return { timeZone: "America/New_York", period: "day", groupBy: "model", truncated: false, totals: { totalTokens: tokens, sessionCount: 3, auxiliarySessionCount: 0, technicalTaskCount: 0 },
        rows: [{ periodStart: h.iso(-hour), periodEnd: h.iso(), dimensionKey: "m", dimensionLabel: "GPT", totalTokens: tokens, sessionCount: 3, coverage: "exact" }] };
    },
    view(h) {
      const tokens = Number(h.node("#usage-report-summary").innerHTML.match(/<strong>(.*?)<\/strong>/)?.[1]), groups = ["model", "project", "session"];
      const badge = h.node("#usage-report-badge").textContent, data = Number.isFinite(tokens) ? groups[Math.floor(tokens / 10000) - 1] : undefined;
      const wrong = h.node("#usage-report-from").value === "2027-01-01", chosen = wrong ? "none" : h.node("#usage-report-group").value;
      const exported = !h.node("#usage-report-csv").disabled && !h.state.usageReportPath?.includes(data) ? " EXPORT OF ANOTHER REPORT" : "";
      return { has: Number.isFinite(tokens), data, serial: tokens % 10000, chosen, named: exported ? "export" : data, other: badge.includes("上一范围"),
        busy: /正在/.test(badge), text: tokens + " | " + badge + exported, rest: wrong };
    },
  },
};

for (const [name, control] of Object.entries(controls)) test(`review: ${name} never names a range wrongly, loses its numbers or goes back to an older answer`, async () => {
  const problems = new Map(), note = (kind, seed, step, view) => { if (!problems.has(kind)) problems.set(kind, []); problems.get(kind).push({ seed, step, text: view.text }); };
  for (let seed = from; seed < from + seeds; seed++) {
    const r = random(seed), h = page();
    h.serial = 0;
    let had = false, newest = new Map();
    const waiting = () => h.asked.filter(request => control.mine(request) && !request.done);
    const settleOne = async (request, how) => {
      request.done = true;
      if (how === "fail") await h.fail("timeout", request);
      else if (how === "abort") { const error = new Error("aborted"); error.name = "AbortError"; request.reject(error); await settle(); }
      else await h.answer(request.value ??= control.make(h, request), request);
    };
    const look = (step, final) => {
      const view = control.view(h);
      if (view.has) had = true; else if (had) note("numbers gone", seed, step, view);
      if (view.has && view.data !== undefined) {
        if (view.named !== view.data) note(`drawn ${view.data} named ${view.named}`.replace(/\d+/g, "N"), seed, step, view);
        if (view.data !== view.chosen && !view.other) note("other range not said", seed, step, view);
        if (view.data === view.chosen && view.other && !view.loose) note("own range called another", seed, step, view);
        const last = newest.get(view.data) ?? 0;
        if (view.serial < last) note("older answer drawn over a newer one of the same range", seed, step, view);
        newest.set(view.data, Math.max(last, view.serial));
      }
      if (final && !view.rest && (view.busy || view.data !== view.chosen)) note("still reading after every answer", seed, step, view);
    };
    control.open(h); await settle();
    for (let step = 0; step < steps; step++) {
      const p = r();
      if (p < .3) control.choose(h, r);
      else if (p < .4) control.refresh(h);
      else if (p < .45 && control.background) control.background(h);
      else if (p < .85 && waiting().length) { const list = waiting(), q = r(); // answers may be made in one order and arrive in another
        const request = list[Math.floor(r() * list.length)];
        if (q < .25) request.value ??= control.make(h, request); else await settleOne(request, q < .75 ? "ok" : q < .92 ? "fail" : "abort"); }
      else h.pass(Math.floor(r() * 20000));
      await settle();
      look(step, false);
    }
    // Quiet: every request is answered in order. A last visit of the page's own refresh follows.
    for (let i = 0; i < 40 && waiting().length; i++) await settleOne(waiting()[0], "ok");
    control.refresh(h); await settle();
    for (let i = 0; i < 40 && waiting().length; i++) await settleOne(waiting()[0], "ok");
    look(steps, true);
  }
  for (const [kind, list] of problems) console.log(name, "|", kind, "|", list.length, "| first", JSON.stringify(list[0]));
  assert.equal(problems.size, 0, [...problems].map(([kind, list]) => `${kind}: ${list.length}`).join("; "));
});

// ------------------------------------------------------------ the list of tasks against the page's own background read
const rowsNow = h => h.seen.rows.map(item => item.sessionId).join(), pageLineNow = h => h.node("#session-page-summary").textContent;
const tasksOf = (offset, ids, more = {}) => ({ items: ids.map(id => ({ sessionId: id })), offset, limit: 2, total: 6, ...more });
const abortError = () => Object.assign(new Error("aborted"), { name: "AbortError" });
const requestFor = (h, part) => h.asked.findLast(request => request.path.includes(part) && !request.done);

test("review S1: rows of page 1 are never named page 2, also when the page's background read takes the turn and is broken off", async () => {
  const h = page();
  void h.run.refreshSessionCatalog();
  await h.answer(tasksOf(0, ["a", "b"]));
  assert.equal(rowsNow(h), "a,b");
  h.state.sessionOffset = 2;                       // the user goes to page 2
  void h.run.refreshSessionCatalog();
  const second = h.asked.at(-1);
  void h.run.refreshAuxiliary({ includeHistory: false, force: true });
  await settle();
  await h.answer(tasksOf(2, ["c", "d"]), second);  // its answer comes while the background read holds the turn
  const summary = requestFor(h, "/usage/summary");
  summary.done = true;
  summary.reject(abortError());                    // the window is brought back: every request of the page is broken off
  await settle();
  h.run.renderSessionCatalogControls(h.state.sessionCatalog?.items ?? []);
  assert.ok(rowsNow(h) !== "a,b" || !/第 2 \/ 3 页/.test(pageLineNow(h)), "the rows of page 1 stand under: " + pageLineNow(h));
});
