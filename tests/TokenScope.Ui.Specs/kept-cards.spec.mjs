// The other cards of the Codex page keep what they have shown. A curve, a list, a report or the reading of a session
// says which range or session it belongs to until the answer for the chosen one is there, and counts that an answer
// leaves out stay with their time.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { runInNewContext } from "node:vm";
import * as dashboard from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";

const app = await readFile(new URL("../../src/TokenScope.App/wwwroot/app.js", import.meta.url), "utf8");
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
    contentAnalyticsRequestRevision: 0, contentAnalyticsObservedGeneration: null, runwaySessionId: "", runwayContext: { sessionId: "" },
  };
  const run = runInNewContext(source + "\n({ refreshHistorySeriesOnly, refreshSpeed, renderSpeed, refreshSelectedUsageAnalytics, refreshSessionCatalog,"
    + " renderSessionCatalogControls, refreshUsageReport, renderOtel, applyContentStorageSnapshot, syncRunwaySession })", {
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
    saveDashboardViewPreferences() {}, saveLastGoodDashboardSlice() {}, syncTodaySubagents() {}, scheduleSessionTitleRefresh() {},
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

// ------------------------------------------------------------ the curve of the past
const curve = h => h.node("#history-chart .line-path").attributes.d;
const title = h => ["title", "badge", "meta"].map(part => h.node("#history-" + part).textContent);
function series(h, hours, tokens) {
  const size = hours === 1 ? 1 : hours === 24 ? 5 : 240;
  return { bucketMinutes: size, windowStart: h.iso(-hours * hour), windowEnd: h.iso(),
    points: [3, 2, 1].map((ago, i) => ({ bucketStart: h.iso(-ago * size * minute), totalTokens: tokens * (i + 1), hasSamples: true, coverageState: "exact" })) };
}
async function openHistory() {
  const h = page();
  void h.run.refreshHistorySeriesOnly();
  await h.answer(series(h, 24, 1000));
  assert.deepEqual(title(h).slice(0, 2), ["24 小时精确 Token 流", "精确入账"]);
  assert.match(title(h)[2], /3 个有记录桶/);
  assert.ok(curve(h));
  return h;
}
const readingCurve = ["24 小时精确 Token 流", "正在更新 · 显示上一范围", "正在读取新范围 · 当前曲线仍为上一范围。"];

test("the curve of the last range stays under its own name while another one takes 20 seconds", async () => {
  const h = await openHistory(), drawn = curve(h);
  h.pick(".history-range-switcher", { historyRange: "168" });
  for (const wait of [0, 1000, 19000]) {
    h.pass(wait);
    await settle();
    assert.deepEqual(title(h), readingCurve);
    assert.equal(curve(h), drawn);
  }
  assert.deepEqual(h.history.map(button => button.attributes["aria-pressed"]), ["false", "false", "true", "false"], "the chosen range is marked at once");
  await h.answer(series(h, 168, 7000));
  assert.deepEqual(title(h).slice(0, 2), ["7 天精确 Token 流", "精确入账"]);
  assert.match(title(h)[2], /4 小时\/点/);
  assert.notEqual(curve(h), drawn);
});

test("a new range that cannot be read, once or often, leaves the curve; going back needs no request", async () => {
  const h = await openHistory(), drawn = curve(h), counts = title(h)[2];
  h.pick(".history-range-switcher", { historyRange: "168" });
  for (let i = 0; i < 3; i++) {
    await h.fail();
    assert.deepEqual(title(h), ["24 小时精确 Token 流", "刷新失败 · 显示上一范围", "新范围读取失败：timeout · 当前曲线仍为上一范围。"]);
    assert.equal(curve(h), drawn);
    void h.run.refreshHistorySeriesOnly();
  }
  h.pick(".history-range-switcher", { historyRange: "24" });
  assert.deepEqual(title(h), ["24 小时精确 Token 流", "精确入账", counts]);
  assert.equal(curve(h), drawn);
});

test("a late answer for a range that is no longer chosen is not drawn", async () => {
  const h = await openHistory(), drawn = curve(h);
  h.pick(".history-range-switcher", { historyRange: "168" });
  const late = h.asked.at(-1);
  h.pick(".history-range-switcher", { historyRange: "1" });
  await h.answer(series(h, 168, 7000), late);
  assert.deepEqual(title(h), readingCurve);
  assert.equal(curve(h), drawn);
  assert.match(h.asked.at(-1).path, /hours=1$/);
  await h.answer(series(h, 1, 0));
  assert.deepEqual(title(h).slice(0, 2), ["1 小时精确 Token 流", "精确入账"], "a real zero is drawn at once");
  assert.ok(h.state.historyPlot.points.every(point => point.totalTokens === 0));
});

test("dates that make no range leave the curve, and so does leaving a range of one's own", async () => {
  const h = await openHistory(), drawn = curve(h);
  const own = (from, to) => {
    h.node("#history-custom-from").value = from;
    h.node("#history-custom-to").value = to;
    h.node("#history-custom-range").listeners.submit({ preventDefault() {} });
  };
  h.pick(".history-range-switcher", { historyRange: "custom" });
  own("2026-12-20", "2026-12-01");
  assert.deepEqual(title(h), ["24 小时精确 Token 流", "刷新失败 · 显示上一范围",
    "新范围读取失败：请选择有效的历史开始与结束日期 · 当前曲线仍为上一范围。"]);
  assert.equal(curve(h), drawn);
  assert.equal(h.asked.length, 1);
  own("2026-12-15", "2026-12-20");
  assert.deepEqual(title(h), readingCurve);
  await h.answer({ ...series(h, 168, 500), bucketMinutes: 60 });
  assert.deepEqual(title(h).slice(0, 2), ["自定义日期精确 Token 流", "精确入账"]);
  const days = curve(h);
  h.pick(".history-range-switcher", { historyRange: "24" });
  assert.deepEqual(title(h), ["自定义日期精确 Token 流", ...readingCurve.slice(1)]);
  assert.equal(curve(h), days);
});

test("a history that was never read says so", async () => {
  const h = page();
  void h.run.refreshHistorySeriesOnly();
  await h.fail();
  assert.equal(title(h)[1], "暂不可用");
  assert.ok(!curve(h));
});

// ------------------------------------------------------------ the speed
const speed = h => ["value", "badge", "meta"].map(part => h.node("#speed-" + part).textContent);
const speedLine = h => h.node("#speed-chart .speed-line-path").attributes.d;
function speeds(h, rate, change = {}) {
  const timing = { outputTokens: rate * 10, activeSeconds: 10, tokensPerSecond: rate };
  return { generatedAt: h.iso(), bucketSeconds: 60, latest: { ...timing, observedAt: h.iso(-5000), model: "gpt-5.6-sol" },
    points: [10, 9].map(ago => ({ ...timing, samples: 2, bucketStart: h.iso(-ago * minute) })), ...change };
}
async function openSpeed() {
  const h = page();
  void h.run.refreshSpeed();
  await h.answer(speeds(h, 42.5));
  assert.deepEqual(speed(h), ["42.5", "按日志估算", "近 24 小时 · 4 个计时样本 · 加权平均 42.5 tok/s · 峰值桶 42.5 tok/s"]);
  return h;
}
const speedRange = (h, hours) => h.node("#speed-range").listeners.change({ currentTarget: { value: String(hours) } });

test("the speed of the last range stays while another one is slow or fails", async () => {
  const h = await openSpeed(), [, , text] = speed(h), drawn = speedLine(h);
  assert.ok(drawn);
  speedRange(h, 168);
  for (const wait of [0, 20000]) {
    h.pass(wait);
    assert.deepEqual(speed(h), ["42.5", "正在更新 · 显示上一范围", text]);
    assert.equal(speedLine(h), drawn);
  }
  assert.equal(h.node("#speed-range").value, "168");
  for (let i = 0; i < 3; i++) {
    await h.fail();
    assert.deepEqual(speed(h), ["42.5", "刷新失败 · 显示上一范围", "近 24 小时 · 刷新失败：timeout · 保留上次有效记录"]);
    assert.equal(speedLine(h), drawn);
    void h.run.refreshSpeed();
  }
  await h.answer(speeds(h, 0));
  assert.deepEqual(speed(h).slice(0, 2), ["0", "按日志估算"], "a real zero is shown at once");
  assert.match(speed(h)[2], /^近 7 天 · 4 个计时样本/);
});

test("the last sample stays while the service builds its index again", async () => {
  const h = await openSpeed(), seen = h.node("#speed-observed").textContent;
  void h.run.refreshSpeed();
  await h.answer(speeds(h, 1, { latest: null, points: [], indexing: true }));
  assert.deepEqual(speed(h).slice(0, 2), ["42.5", "历史索引中"]);
  assert.equal(h.node("#speed-observed").textContent, seen, "by its own time");
  void h.run.refreshSpeed();
  await h.answer(speeds(h, 1, { latest: null, points: [] }));
  assert.deepEqual(speed(h).slice(0, 2), ["未知", "暂无计时样本"], "a finished index without a sample is an answer");
});

test("a speed that was never read invents none", async () => {
  const h = page();
  void h.run.refreshSpeed();
  assert.deepEqual(speed(h).slice(0, 2), ["未知", "正在读取"]);
  await h.fail();
  assert.deepEqual(speed(h).slice(0, 2), ["未知", "读取失败"]);
});

// ------------------------------------------------------------ where the Tokens went
const usageBadge = h => h.node("#usage-analytics-badge").textContent, usageList = h => h.node("#usage-list").innerHTML;
const usages = (h, hours, tokens) => ({ generatedAt: h.iso(), windowHours: hours, lifetime: hours === 0, models: [], tools: [], subAgents: [],
  projects: tokens === null ? [] : [{ key: "a", label: "TokenScope", periodExactDeltaTokens: tokens, sessionCount: 2, lastEventAt: h.iso() }] });

test("the list of the last range stays, by its name, while another one is slow or fails", async () => {
  const h = page();
  void h.run.refreshSelectedUsageAnalytics();
  assert.match(usageList(h), /正在聚合使用维度/);
  await h.answer(usages(h, 24, 4200));
  assert.equal(usageBadge(h), "精确增量");
  const drawn = usageList(h);
  assert.match(drawn, /4200 Token<[\s\S]*24 小时 Token 用量/);
  h.pick(".usage-range-switcher", { usageRange: "168" });
  for (const wait of [0, 20000]) {
    h.pass(wait);
    assert.equal(usageBadge(h), "正在更新 · 显示上一范围");
    assert.equal(usageList(h), drawn);
  }
  assert.deepEqual(h.usage.map(button => button.attributes["aria-pressed"]), ["false", "false", "true", "false"]);
  for (let i = 0; i < 3; i++) {
    await h.fail();
    assert.equal(usageBadge(h), "刷新失败 · 显示上一范围");
    assert.equal(usageList(h), drawn);
    void h.run.refreshSelectedUsageAnalytics();
  }
  await h.answer(usages(h, 168, 0));
  assert.equal(usageBadge(h), "精确增量");
  assert.match(usageList(h), /0 Token<[\s\S]*7 天 Token 用量/, "a real zero is shown at once");
  h.pick(".usage-range-switcher", { usageRange: "0" });
  assert.match(usageList(h), /7 天 Token 用量/);
  await h.answer(usages(h, 0, null));
  assert.match(usageList(h), /该维度尚无可归因数据/);
  assert.equal(usageBadge(h), "精确增量");
});

test("a list that was never read says so", async () => {
  const h = page();
  void h.run.refreshSelectedUsageAnalytics();
  await h.fail();
  assert.equal(usageBadge(h), "暂不可用");
  assert.doesNotMatch(usageList(h), /Token/);
});

// ------------------------------------------------------------ the list of tasks
const rows = h => h.seen.rows.map(item => item.sessionId).join(), pageLine = h => h.node("#session-page-summary").textContent;
const tasks = (offset, ids, total = 5) => ({ items: ids.map(id => ({ sessionId: id })), offset, limit: 2, total });

test("the tasks of the last page stay until the next page, or its failure, is there", async () => {
  const h = page();
  void h.run.refreshSessionCatalog();
  assert.equal(pageLine(h), "正在按服务器目录刷新…");
  await h.answer(tasks(0, ["a", "b"]));
  assert.equal(rows(h), "a,b");
  assert.match(pageLine(h), /第 1 \/ 3 页 · 1–2 \/ 5$/);
  void h.run.refreshSessionCatalog();
  assert.match(pageLine(h), /第 1 \/ 3 页/, "a refresh of the same page says nothing");
  await h.answer(tasks(0, ["a", "b"]));
  h.state.sessionOffset = 2;
  void h.run.refreshSessionCatalog();
  h.pass(20000);
  assert.equal(rows(h), "a,b");
  assert.equal(pageLine(h), "正在按服务器目录刷新…");
  for (let i = 0; i < 3; i++) {
    await h.fail();
    assert.equal(rows(h), "a,b");
    assert.equal(pageLine(h), "目录暂不可用：timeout · 仍为上次的目录");
    void h.run.refreshSessionCatalog();
  }
  const slow = h.asked.at(-1);
  h.state.sessionFilter = "none";
  h.state.sessionOffset = 0;
  void h.run.refreshSessionCatalog();
  await h.answer(tasks(2, ["c", "d"]), slow);
  assert.equal(rows(h), "a,b", "a late page of the filter before is not drawn");
  await h.answer(tasks(0, [], 0));
  assert.equal(rows(h), "", "no task is a real answer");
  assert.match(pageLine(h), /第 0 \/ 0 页 · 0–0 \/ 0$/);
});

// ------------------------------------------------------------ the report
const reported = h => [h.node("#usage-report-badge").textContent, h.node("#usage-report-summary").innerHTML.match(/<strong>(.*?)<\/strong>/)?.[1]];
const reportLine = h => h.node("#usage-report-meta").textContent, exports = h => ["json", "csv"].map(kind => !h.node("#usage-report-" + kind).disabled);
const report = (h, tokens) => ({ timeZone: "America/New_York", period: "day", groupBy: "model", truncated: false,
  totals: { totalTokens: tokens, sessionCount: 3, auxiliarySessionCount: 0, technicalTaskCount: 0 },
  rows: [{ periodStart: h.iso(-hour), periodEnd: h.iso(), dimensionKey: "m", dimensionLabel: "GPT", totalTokens: tokens, sessionCount: 3, coverage: "exact" }] });
function reportFor(h, group, from = "2026-12-01") {
  Object.entries({ from, to: "2026-12-21", period: "day", group }).forEach(([name, value]) => { h.node("#usage-report-" + name).value = value; });
  void h.run.refreshUsageReport();
}
async function openReport() {
  const h = page();
  reportFor(h, "model");
  assert.deepEqual(reported(h), ["正在生成", "未知"]);
  await h.answer(report(h, 91000));
  assert.deepEqual(reported(h), ["本地精确", "91000"]);
  assert.deepEqual(exports(h), [true, true]);
  return h;
}

test("the report stays while it is read again, slowly or without success", async () => {
  const h = await openReport(), made = clock(h.iso()), table = h.node("#usage-report-rows").innerHTML;
  h.pass(minute);
  void h.run.refreshUsageReport();
  assert.deepEqual(reported(h), ["本地精确", "91000"], "nothing moves at first");
  assert.deepEqual(exports(h), [false, false], "nothing is exported while a newer one is on its way");
  h.pass(1000);
  assert.deepEqual(reported(h), [dashboard.waitNote(1000, made), "91000"]);
  h.pass(19000);
  assert.deepEqual(reported(h), [dashboard.waitNote(20000, made), "91000"]);
  assert.ok(reported(h)[0].includes(made), reported(h)[0]);
  for (let i = 0; i < 3; i++) {
    await h.fail();
    assert.deepEqual(reported(h), ["更新失败", "91000"]);
    assert.equal(h.node("#usage-report-rows").innerHTML, table);
    assert.ok(reportLine(h).startsWith(`报表生成失败：timeout · 仍为 ${made} 的上一份报表 · `), reportLine(h));
    assert.deepEqual(exports(h), [false, false]);
    void h.run.refreshUsageReport();
  }
  await h.answer(report(h, 0));
  assert.deepEqual(reported(h), ["本地精确", "0"], "a real zero is shown at once");
  assert.deepEqual(exports(h), [true, true]);
});

test("another report is announced beside the last one, which keeps its rows and its time", async () => {
  const h = await openReport(), made = clock(h.iso());
  reportFor(h, "project");
  const slow = h.asked.at(-1);
  assert.deepEqual(reported(h), ["正在更新 · 显示上一范围", "91000"]);
  assert.ok(reportLine(h).startsWith(`正在生成最新条件对应的报表 · 当前仍为 ${made} 的上一份报表 · `), reportLine(h));
  await h.fail();
  assert.deepEqual(reported(h), ["刷新失败 · 显示上一范围", "91000"]);
  reportFor(h, "session");
  await h.answer(report(h, 5), slow);
  assert.deepEqual(reported(h), ["正在更新 · 显示上一范围", "91000"], "a late answer for older controls is not drawn");
  reportFor(h, "session", "2027-01-01");
  assert.deepEqual(reported(h), ["刷新失败 · 显示上一范围", "91000"]);
  assert.match(reportLine(h), /^报表生成失败：开始日期必须早于或等于结束日期 · 仍为 /);
  reportFor(h, "session");
  await h.answer(report(h, 77));
  assert.deepEqual(reported(h), ["本地精确", "77"]);
  assert.deepEqual(exports(h), [true, true]);
});

test("a report that was never made says so and invents none", async () => {
  const h = page();
  reportFor(h, "model");
  await h.fail();
  assert.deepEqual(reported(h), ["暂不可用", "未知"]);
  assert.deepEqual(exports(h), [false, false]);
});

// ------------------------------------------------------------ the receiver of the official telemetry
test("counts that one answer of the receiver leaves out stay with their time", () => {
  const h = page(), shown = () => ["events", "conversations", "tokens", "batch", "last-event"].map(part => h.node("#otel-" + part).textContent);
  const receive = (change, error = null) => {
    if (change) h.state.otel = { state: "running", enabled: true, port: 4318, lastBatch: { insertedEvents: 5 },
      summary: { since: h.iso(-hour), eventCount: 88, conversationCount: 2, lastObservedAt: h.iso(), usage: { reportedTotalTokens: 8800 } }, ...change };
    if (change) h.state.otelLastSuccess = h.time();
    h.state.otelError = error;
    h.run.renderOtel();
  };
  h.run.renderOtel();
  assert.deepEqual(shown(), ["未知", "未知", "未知", "未知", "等待接收器状态"]);
  receive({ summary: null, lastBatch: null });
  assert.deepEqual(shown(), ["未知", "未知", "未知", "未知", "汇总暂不可用"], "nothing is invented");
  receive({});
  const read = clock(h.iso());
  assert.deepEqual(shown(), ["88", "2", "8800", "5 新增", "最近 刚刚"]);
  h.pass(15000);
  for (const change of [{ summary: null, lastBatch: null }, { state: "unavailable", summary: null, lastBatch: null }]) {
    receive(change);
    assert.deepEqual(shown(), ["88", "2", "8800", "5 新增", read + " 的读数 · 汇总暂不可用"]);
  }
  receive(null, "timeout");
  assert.deepEqual(shown().slice(0, 4), ["88", "2", "8800", "5 新增"]);
  receive({ summary: { eventCount: 0, conversationCount: 0, usage: { reportedTotalTokens: 0 } } });
  assert.deepEqual(shown(), ["0", "0", "0", "5 新增", "等待 Codex 重启后上报"], "a real zero is shown at once");
});

// ------------------------------------------------------------ the saved text
test("the counts of the saved text stay when the service only let go of its caches, and leave with deleted messages", () => {
  const h = page(), { state } = h;
  const storage = (generation, messageCount) => h.run.applyContentStorageSnapshot({ analyticsGeneration: generation, messageCount });
  const read = () => Object.assign(state, { contentAnalytics: { messageCount: 120 }, contentSessions: { sessions: [] }, contentAnalyticsValidatedRequestKey: "content",
    contentAnalyticsObservedGeneration: Math.max(3, state.contentAnalyticsObservedGeneration ?? 0), lowPriorityRefreshQueued: false });
  read();
  assert.equal(storage(3, 120), false);
  const revision = state.contentAnalyticsRequestRevision;
  assert.equal(storage(4, 121), true);
  assert.equal(state.contentAnalytics?.messageCount, 120, "the counts stay until the new ones are there");
  assert.ok(state.contentSessions);
  assert.ok(state.contentAnalyticsRequestRevision > revision, "an answer that was on its way is not taken");
  assert.equal(state.contentAnalyticsValidatedRequestKey, null);
  assert.equal(state.lowPriorityRefreshQueued, true, "the new ones are asked for");
  assert.equal(storage(3, 1), false, "a late older answer changes nothing");
  assert.ok(state.contentAnalytics);
  assert.equal(storage(5, 100), true);
  assert.equal(state.contentAnalytics, null, "deleted messages leave the page at once");
  assert.equal(state.contentSessions, null);
  read();
  state.contentStorage = null;
  assert.equal(storage(6, 100), true);
  assert.equal(state.contentAnalytics, null, "without an earlier count nothing says that no message was deleted");
});

// ------------------------------------------------------------ the context of a session
const context = h => h.node("#runway-context-reading").innerHTML;
const note = h => context(h).match(/<div class="context-message">(.*?)<\/div>/)?.[1] ?? "";
const left = h => context(h).match(/剩余 Token<\/span><strong>(.*?)<\/strong>/)?.[1];
const session = (h, id, title, ago) => ({ sessionId: id, title, lastEventAt: h.iso(-ago) });
const contextOf = (h, id, remaining) => ({ context: { sessionId: id, latest: { observedAt: h.iso(), contextTokens: 59100, contextWindow: 100000, remainingTokens: remaining },
  sampleCount: 6, pairCount: 15, coverageMinutes: 10, interval: { method: "point_only" }, detail: "按本段有序斜率计算。" } });
async function openContext() {
  const h = page();
  h.state.overview.activeSessions = [session(h, "a", "first", 60000)];
  h.run.syncRunwaySession();
  assert.equal(note(h), "正在读取该会话");
  assert.equal(left(h), undefined);
  await h.answer(contextOf(h, "a", 40900));
  assert.deepEqual([note(h), left(h)], ["", "40900"]);
  return h;
}

test("when another main task takes over, the reading of the one before stays under its name", async () => {
  const h = await openContext();
  h.state.overview.activeSessions.push(session(h, "b", "second", 0));
  h.run.syncRunwaySession();
  for (const wait of [0, 20000]) {
    h.pass(wait);
    assert.deepEqual([note(h), left(h)], ["正在读取该会话 · 以下为上一会话的读数：first · a", "40900"]);
  }
  await h.fail();
  assert.deepEqual([note(h), left(h)], ["会话上下文读取失败 · 以下为上一会话的读数：first · a", "40900"]);
  h.run.syncRunwaySession(true);
  await h.answer(contextOf(h, "x", 1));
  assert.deepEqual([note(h), left(h)], ["未返回所选会话的上下文读数 · 以下为上一会话的读数：first · a", "40900"]);
  h.run.syncRunwaySession(true);
  await h.answer(contextOf(h, "b", 0));
  assert.deepEqual([note(h), left(h)], ["", "0"], "a real zero is shown at once");
});

test("a session that was read before has its last reading at once; a late answer of the other is not drawn", async () => {
  const h = await openContext();
  h.state.overview.activeSessions.push(session(h, "b", "second", 0));
  h.run.syncRunwaySession();
  await h.answer(contextOf(h, "b", 7));
  h.state.overview.activeSessions[0] = session(h, "a", "first", -minute);
  h.run.syncRunwaySession();
  assert.deepEqual([note(h), left(h)], ["正在更新该会话", "40900"]);
  const slow = h.asked.at(-1);
  await h.fail();
  assert.deepEqual([note(h), left(h)], ["会话上下文读取失败 · 保留该会话上次读数", "40900"]);
  h.run.syncRunwaySession(true);
  const old = h.asked.at(-1);
  assert.notEqual(old, slow);
  h.state.overview.activeSessions[1] = session(h, "b", "second", -2 * minute);
  h.run.syncRunwaySession();
  assert.ok(old.options.signal.aborted);
  assert.deepEqual([note(h), left(h)], ["正在更新该会话", "7"]);
  await h.answer(contextOf(h, "a", 1), old);
  assert.equal(left(h), "7");
  await h.answer(contextOf(h, "b", 6));
  assert.deepEqual([note(h), left(h)], ["", "6"]);
});
