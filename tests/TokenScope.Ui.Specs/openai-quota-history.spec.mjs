// Resolve the history and /live reads in either order, with the real chart,
// panel cache and prewarm handlers and no browser or running service.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { runInNewContext } from "node:vm";
import { expandQuotaCoverage, localQuotaGapReadings, markServiceBreaks, quotaHistoryHasGap } from "../../src/TokenScope.App/wwwroot/quota-history-coverage.js";

const app = await readFile(new URL("../../src/TokenScope.App/wwwroot/app.js", import.meta.url), "utf8");
function between(from, to) {
  const start = app.indexOf(from), end = app.indexOf(to, start);
  assert.ok(start >= 0 && end > start, from);
  return app.slice(start, end);
}
const code = between("const quotaHistoryRanges =", "let initialHistoryRequestKey")
  + between("const state = {", "const cachedOverviewAt =")
  + between("function saveLastGoodDashboardSlice(", "function sessionWithoutCapturedContent(")
  + between("function lastSuccessLabel(", "function usageAnalyticsSnapshotDate(")
  + between("function cycleAccount(", "// Another plan or window")
  + between("function chartNiceScale(", "function formatHistoryTime(")
  + between("async function refreshAdvancedAnalytics(", "function advancedAnalyticsPathData(")
  + between("function renderQuotaRates(", "// Keep the all-session burn windows")
  + between("function renderAdvancedRunway(", "function advancedAnalyticsDateValue(")
  + between("function quotaWindowLabel(", "function quotaFetchedLabel(")
    + between("function quotaHistoryWindowLabel(", "function initializeAdvancedAnalyticsControls(")
  + between("async function refreshForegroundVisibleSlices(", "function resumeDashboardFromForeground(")
  + between("let codexGlanceBridge;", "function redrawQuotaHistoryIfResized(")
  + `codexGlanceBridge = bridge;
     ({ state, refresh: refreshQuotaHistory, restore: showKeptPanels, hover: showQuotaHistoryPoint,
        foreground: runForegroundRefresh, runway: refreshAdvancedAnalytics, lastTimeLabel,
        prewarm: prewarmCodexGlance, adopt: adoptCodexGlancePrewarm })`;

const at = minute => new Date(minute * 60000).toISOString();
const settle = () => new Promise(resolve => setImmediate(resolve));
function curve(seriesKey, used = 12) {
  const windowName = "primary";
  return {
    windowStart: at(0), windowEnd: at(10),
    points: [1, 2, 3].map(i => ({ windowName, seriesKey, source: "codex_app_server_v2",
      observedAt: at(i), usedPercent: used + i, remainingPercent: 100 - used - i })),
    resetEvents: [{ windowName, seriesKey, observedAt: at(2), beforeUsedPercent: 90, afterUsedPercent: used + 2 }],
    localBoundaries: [{ windowName, source: "codex_jsonl", observedAt: at(2) }],
  };
}

function page(kept, cards = {}) {
  const slices = {}, requests = [], listeners = {}, entries = new Map(), nodes = new Map();
  if (kept) {
    const value = curve(kept);
    slices.quotaHistory = { account: kept, savedAt: at(11), requestKey: "range:1:1",
      value: { ...value, points: { rows: value.points.map(point => [point]) } } };
  }
  const dataset = { provider: "codex" }, liveQuota = { current: null };
  const document = { body: { dataset }, hidden: false };
  let finishLive;
  const node = id => {
    if (!nodes.has(id)) nodes.set(id, {
      querySelector: node, closest: node, style: {}, classList: { add() {}, toggle() {} }, clientWidth: 900,
      setAttribute(key, value) { this[key] = value; }, removeAttribute(key) { delete this[key]; },
    });
    return nodes.get(id);
  };
  const ui = runInNewContext(code, {
    AbortController, initialViewPreferences: {}, initialDashboardMode: "basic", lastGoodDashboardCache: { slices },
    unwrittenDashboardSlices: new Set(), glanceChartInitialRange: () => ({ key: "1" }),
    window: { addEventListener(name, fn) { listeners[name] = fn; }, dispatchEvent() {} }, document, Event,
    refresh: () => new Promise(resolve => { finishLive = resolve; }),
    abortPageApiRequests() {}, renewPageRequestController() {}, connectEvents() {}, dashboardCardIsVisible: () => false,
    refreshAuxiliary() {}, refreshForegroundUsageSummary() {}, acknowledgeTelemetrySliceRefreshes() {},
    advancedAnalyticsVisibleCards: () => cards, advancedAnalyticsFlowPath: () => "/flow",
    advancedAnalyticsRefreshMilliseconds: { idle: 60000 }, advancedAnalyticsScheduleRefresh() {}, syncRunwaySession() {}, formatTokens: String,
    liveQuota, token: "fixture", view: "full", queueMicrotask, advancedAnalyticsCardIsVisible: () => dataset.provider === "codex",
    api: path => new Promise((resolve, reject) => requests.push({ path, resolve, reject })), apiRequestWasAborted: () => false,
    selectedHistoryRange: () => ({ invalid: true }), advancedAnalyticsRunwayPath: () => "/runway",
    renderRunwayContext() {}, advancedAnalyticsBurnMinutes: [60], advancedAnalyticsProvenanceLabel: String, formatCompactCardInteger: String,
    bridge: { storeKey: (...parts) => JSON.stringify(parts), store: {
      put(key, value, meta) { entries.set(key, { ...meta, value }); }, peek: key => entries.get(key),
    } },
    $: node, escapeHtml: String, quotaSourceLabel: String, nonBlank: value => value || null, integer: { format: String },
    expandQuotaCoverage, localQuotaGapReadings, quotaHistoryHasGap, markServiceBreaks,
    renderHistoryAxis() {}, renderProcesses() {}, renderSpeed() {}, renderAdvancedTokenFlow() {},
  });
  return { ...ui, node, slices, requests, dataset, document,
    live(account) {
      ui.state.overview = {};
      liveQuota.current = account === undefined ? null
        : { lead: { accountKeySource: account ? "codex_account_id" : "none", accountKey: account } };
      listeners["tokenscope:quota-reading"]();
      finishLive?.();
    },
    scopeChanged() {
      ++ui.state.quotaScopeRevision;
      liveQuota.current = null;
      listeners["tokenscope:quota-scope-changed"]();
    },
  };
}

test("an initial history failure is distinct from a refresh failure with an existing curve", async () => {
  const p = page();
  p.live("A");
  const initial = p.refresh();
  p.requests[0].reject(new Error("first read failed"));
  await initial;
  assert.equal(p.node("#quota-history-badge").textContent, "暂不可用");
  assert.match(p.node("#quota-history-meta").textContent, /first read failed/);
  assert.equal(p.node(".quota-history-line").d, "");
  const good = p.refresh();
  p.requests[1].resolve(curve("A"));
  await good;
  const before = p.node(".quota-history-line").d;
  assert.ok(before);
  const retry = p.refresh();
  p.requests[2].reject(new Error("refresh failed"));
  await retry;
  assert.equal(p.node(".quota-history-line").d, before);
  assert.match(p.node("#quota-history-badge").textContent, /刷新失败/);
});

test("a late response from A cannot populate B or complete B's pending read", async () => {
  const p = page();
  p.live("A");
  const first = p.refresh();
  p.live("B");
  p.requests[0].resolve(curve("A"));
  await first;
  assert.equal(p.slices.quotaHistory, undefined);
  assert.equal(p.state.quotaHistory, null);
  assert.equal(p.requests.length, 2);
  assert.equal(p.state.quotaHistoryLoading, true);
  const next = curve("B");
  p.requests[1].resolve(next);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(p.state.quotaHistory, next);
  assert.equal(p.slices.quotaHistory.account, "B");
});

test("a confirmed switch removes a fresh curve and its reset and hover layers even off screen", async () => {
  const p = page();
  p.live("A");
  const read = p.refresh();
  p.requests[0].resolve(curve("A"));
  await read;
  p.hover(p.state.quotaHistoryPlot[1]);
  assert.ok(p.node(".quota-reset-markers").innerHTML);
  assert.ok(p.node(".quota-local-markers").innerHTML);
  p.dataset.provider = "overview";
  p.live("B");
  assert.equal(p.node(".quota-history-line").d, "");
  for (const layer of [".quota-history-single-sample", ".quota-history-grid", ".quota-reset-markers", ".quota-reset-points",
    ".quota-local-readings", ".quota-local-markers", ".quota-local-points", "#quota-history-tooltip"]) {
    assert.equal(p.node(layer).innerHTML, "", layer);
  }
  assert.equal(p.node("#quota-history-tooltip").hidden, true);
  assert.equal(p.state.quotaHistoryHover, null);
  assert.equal(p.state.quotaHistoryPlot.length, 0);
  assert.equal(p.state.quotaHistoryBoundaries, null);
  assert.equal(p.state.quotaHistoryPlotOf, null);
  assert.equal(p.state.quotaHistoryLastSuccess, 0);
  assert.equal(p.requests.length, 1);
});

test("an idle panel restore after /live confirms B cannot bring back A", () => {
  const p = page("A");
  p.dataset.provider = "overview";
  p.live("B");
  p.restore();
  assert.equal(p.state.quotaHistory, null);
});

function runwayReading(burnPercentPerHour, totalTokens) {
  return {
    tokenBurn: [{ windowMinutes: 60, state: "known", totalTokens, tokensPerMinute: 21 }],
    quota: { modes: [{ mode: "recent", sourceMetric: "officialTrend60m", horizonMinutes: 60, burnPercentPerHour }] },
  };
}

for (const account of ["B", "A"]) test(`/live ${account} before idle restore keeps Token burn and only the matching quota rate`, () => {
  const p = page("A");
  p.dataset.provider = "overview";
  const { tokenBurn, quota } = runwayReading(4.1, 1234);
  p.slices.runway = { account: "A", savedAt: at(11), requestKey: "/runway", value: { tokenBurn, quota } };
  p.live(account);
  assert.equal(p.state.runway, null, "the first screen still leaves this panel for idle time");
  assert.equal(p.node("#advanced-burn-windows").innerHTML, undefined);
  p.restore();
  assert.equal(p.requests.length, 0);
  assert.equal(p.state.runwayLastSuccess.getTime(), Date.parse(at(11)));
  assert.equal(p.state.runway.tokenBurn, tokenBurn);
  assert.match(p.node("#advanced-burn-windows").innerHTML, /1234/);
  const rates = p.node("#quota-rate-evidence");
  if (account === "B") {
    assert.doesNotMatch(rates.innerHTML ?? "", /4\.10/);
    assert.equal(p.state.runway.quota, null);
    assert.equal(rates.textContent, "正在读取额度观测");
  } else {
    assert.equal(p.state.runway.quota, quota);
    assert.match(rates.innerHTML, /4\.10 点\/h/);
  }
});

for (const [when, change, keep] of [
  ["same account", p => p.live("A"), true],
  ["new account", p => p.live("B"), false],
  ["A to B to A", p => { p.live("B"); p.live("A"); }, false],
  ["scope change", p => p.scopeChanged(), false],
  ["scope change then B", p => { p.scopeChanged(); p.live("B"); }, false],
]) test(`runway waiting for token flow keeps Token burn and checks the rate at commit: ${when}`, async () => {
  const p = page(null, { flow: true, runway: true });
  p.slices.runway = { account: "A", savedAt: at(11), requestKey: "/runway", value: runwayReading(3.2, 1000) };
  p.live("A");
  p.restore();
  const read = p.runway(), next = runwayReading(4.1, 1234);
  const [flow, runway] = p.requests;
  assert.deepEqual(p.requests.map(r => r.path), ["/flow", "/runway"]);
  runway.resolve(next);
  await settle();
  change(p);
  flow.resolve({});
  await read;
  assert.equal(p.state.runway.tokenBurn, next.tokenBurn);
  assert.match(p.node("#advanced-burn-windows").innerHTML, /1234/);
  assert.equal(p.state.runway.quota, keep ? next.quota : null);
  assert.equal(p.slices.runway.value, p.state.runway);
  assert.equal(p.slices.runway.account, keep ? "A" : undefined);
  assert.equal(p.node("#quota-rate-evidence").innerHTML.includes("4.10"), keep);
  assert.equal(p.requests.filter(r => r.path === "/runway").length, 1);
});

for (const account of ["A", "B"]) for (const early of [true, false])
test(`/live ${account} arriving ${early ? "before" : "after"} a parallel runway read with a kept A owner`, async () => {
  const p = page(null, { runway: true });
  p.slices.runway = { account: "A", savedAt: at(11), requestKey: "/runway", value: runwayReading(3.2, 1000) };
  const read = p.runway(), next = runwayReading(4.1, 1234);
  assert.deepEqual(p.requests.map(r => r.path), ["/runway"]);
  if (early) p.live(account);
  p.requests[0].resolve(next);
  await read;
  if (!early) p.live(account);
  assert.equal(p.state.runway.tokenBurn, next.tokenBurn);
  assert.equal(p.state.runway.quota, account === "A" ? next.quota : null);
  assert.equal(p.slices.runway?.value.quota ?? null, p.state.runway.quota);
  assert.equal(p.node("#quota-rate-evidence").innerHTML.includes("4.10"), account === "A");
  assert.equal(p.requests.length, 1);
});

for (const beforeFlow of [true, false]) for (const old of ["A", null])
test(`the first live account cannot sign an earlier rate: previous ${old}, before flow ${beforeFlow}`, async () => {
  const p = page(null, { flow: true, runway: true });
  if (old) p.state.shownQuota = { account: old };
  const read = p.runway(), reading = runwayReading(4.1, 1234);
  const [flow, runway] = p.requests;
  runway.resolve(reading);
  await settle();
  if (beforeFlow) p.live("B");
  flow.resolve({});
  await read;
  if (!beforeFlow) p.live("B");
  assert.equal(p.state.runway.tokenBurn, reading.tokenBurn);
  assert.equal(p.state.runway.quota, null);
  assert.ok(!p.slices.runway?.value.quota);
  assert.doesNotMatch(p.node("#quota-rate-evidence").innerHTML ?? "", /4\.10/);
});

test("an empty answer while the account is unnamed leaves the last readable curve", async () => {
  const p = page("A");
  p.restore();
  p.live(null);
  const shown = p.state.quotaHistory;
  const read = p.refresh();
  p.requests[0].resolve({ points: [] });
  await read;
  assert.equal(p.state.quotaHistory, shown);
  assert.equal(p.slices.quotaHistory.account, "A");
  assert.match(p.node("#quota-history-badge").textContent, /正在确认账户/);
});

test("an empty prewarm before the idle restore does not replace a kept curve while unnamed", async () => {
  const p = page("A");
  p.dataset.provider = "overview";
  p.live(null);
  const warm = p.prewarm();
  p.requests[0].resolve({ points: [] });
  await warm;
  p.adopt();
  p.restore();
  assert.equal(p.state.quotaHistoryPlot.length, 3);
  assert.match(p.node("#quota-history-badge").textContent, /正在确认账户/);
});

test("a parallel start with a kept owner cannot relabel an early history response at first /live", async () => {
  const p = page("A");
  p.restore();
  const read = p.refresh();
  p.requests[0].resolve(curve("A"));
  await read;
  p.live("B");
  assert.equal(p.state.quotaHistory, null);
  assert.equal(p.slices.quotaHistory, undefined);
});

for (const late of [false, true]) test(`a prewarm for A completed ${late ? "after" : "before"} B is ignored`, async () => {
  const p = page();
  p.dataset.provider = "overview";
  p.live("A");
  const warm = p.prewarm();
  if (late) p.live("B");
  p.requests[0].resolve(curve("A"));
  await warm;
  if (!late) p.live("B");
  p.adopt();
  assert.equal(p.state.quotaHistory, null);
  assert.equal(p.slices.quotaHistory, undefined);
});

test("a scope change keeps the last look but rejects an earlier outstanding read", async () => {
  const p = page("A");
  p.restore();
  p.live("A");
  const shown = p.state.quotaHistory;
  const pending = p.refresh();
  p.scopeChanged();
  p.requests[0].resolve(curve("A", 55));
  await pending;
  assert.equal(p.state.quotaHistory, shown);
  assert.match(p.node("#quota-history-badge").textContent, /正在确认账户/);
  p.live("B");
  assert.equal(p.state.quotaHistory, null);
});

test("the kept curve stays while unnamed and a same-account prewarm keeps the selected instant", async () => {
  const p = page("A");
  p.restore();
  p.hover(p.state.quotaHistoryPlot[1]);
  p.live(null);
  assert.ok(p.node(".quota-history-line").d);
  assert.match(p.node("#quota-history-badge").textContent, /正在确认账户/);
  p.dataset.provider = "overview";
  const warm = p.prewarm();
  p.live("A");
  const newer = curve("A", 30);
  p.requests[0].resolve(newer);
  await warm;
  p.adopt();
  assert.equal(p.state.quotaHistory, newer);
  assert.equal(p.state.quotaHistoryHover.source.usedPercent, 32);
  assert.equal(p.slices.quotaHistory.account, "A");
  assert.equal(p.requests.length, 1);
  p.dataset.provider = "codex";
  const foreground = p.refresh();
  p.live("A");
  assert.equal(p.state.quotaHistoryHover.source.usedPercent, 32);
  p.requests[1].resolve(curve("A", 40));
  await foreground;
  assert.equal(p.state.quotaHistoryHover.source.usedPercent, 42);
  assert.equal(p.requests.length, 2);
});

test("adopting the same empty prewarm again after confirmation cannot erase the kept curve", async () => {
  const p = page("A");
  p.dataset.provider = "overview";
  p.restore();
  const kept = p.slices.quotaHistory, shown = p.state.quotaHistory;
  const warm = p.prewarm();
  p.requests[0].resolve({ points: [] });
  await warm;
  p.adopt();
  assert.equal(p.state.quotaHistory, shown);
  p.live("A");
  p.adopt();
  assert.equal(p.state.quotaHistory, shown);
  assert.equal(p.slices.quotaHistory, kept);
  assert.equal(p.state.quotaHistoryLastSuccess, Date.parse(kept.savedAt));
  assert.equal(p.requests.length, 1);
});

for (const account of [null, undefined]) test(`a missing ${account === null ? "account" : "lead"} dates the curve even before the next read`, async () => {
  const p = page();
  p.live("A");
  const read = p.refresh();
  p.requests[0].resolve(curve("A"));
  await read;
  const when = p.lastTimeLabel(p.state.quotaHistoryLastSuccess);
  p.live(account);
  const badge = p.node("#quota-history-badge");
  assert.ok(badge.textContent.includes(when), badge.textContent);
  assert.match(badge.textContent, /正在确认账户/);
  assert.ok(p.node(".quota-history-line").d);
  assert.equal(p.requests.length, 1);
});

test("an empty week without an account keeps the day and its original time and range", async () => {
  const p = page();
  p.live("A");
  const day = p.refresh(), shown = curve("A");
  p.requests[0].resolve(shown);
  await day;
  const time = p.state.quotaHistoryLastSuccess, slice = p.slices.quotaHistory;
  p.live(null);
  p.state.quotaHistoryRangeKey = "7";
  const week = p.refresh();
  p.requests[1].resolve({ points: [] });
  await week;
  assert.equal(p.state.quotaHistory, shown);
  assert.equal(p.state.quotaHistoryLastSuccess, time);
  assert.equal(p.state.quotaHistorySnapshotRequestKey, "range:1:1");
  assert.equal(p.slices.quotaHistory, slice);
  assert.ok(p.node(".quota-history-line").d);
  const badge = p.node("#quota-history-badge").textContent;
  assert.ok(badge.includes(p.lastTimeLabel(time)), badge);
  assert.match(badge, /正在确认账户/);
  assert.match(badge, /上一范围/);
});

for (const early of [true, false]) test(`an ownerless history arriving ${early ? "before" : "after"} first confirmation never becomes B's`, async () => {
  const p = page();
  p.live(null);
  const read = p.refresh();
  if (!early) p.live("B");
  p.requests[0].resolve(curve("A"));
  await read;
  if (early) p.live("B");
  assert.equal(p.slices.quotaHistory, undefined);
  assert.equal(p.state.quotaHistory, null);
  assert.equal(p.requests.length, 2);
  assert.equal(p.state.quotaHistoryLoading, true);
  const next = curve("B");
  p.requests[1].resolve(next);
  await settle();
  assert.equal(p.state.quotaHistory, next);
  assert.equal(p.slices.quotaHistory.account, "B");
  assert.equal(p.requests.length, 2);
});

test("an ownerless prewarm cannot cross first confirmation even if it has not been adopted", async () => {
  const p = page();
  p.dataset.provider = "overview";
  const warm = p.prewarm();
  p.requests[0].resolve(curve("A"));
  await warm;
  p.live("B");
  p.adopt();
  assert.equal(p.state.quotaHistory, null);
  assert.equal(p.slices.quotaHistory, undefined);
  assert.equal(p.requests.length, 1);
});

test("a scope's new history arriving before its account cannot overwrite the previous owner's slice", async () => {
  const p = page("A");
  p.restore();
  p.live("A");
  const slice = p.slices.quotaHistory, shown = p.state.quotaHistory;
  p.scopeChanged();
  p.requests[0].resolve(curve("B", 55));
  await settle();
  assert.equal(p.slices.quotaHistory, slice);
  assert.equal(p.state.quotaHistory, shown);
  assert.match(p.node("#quota-history-badge").textContent, /上次.*正在确认账户/);
  p.live("B");
  assert.equal(p.state.quotaHistory, null);
  assert.equal(p.slices.quotaHistory, undefined);
  assert.equal(p.requests.length, 2);
  p.requests[1].resolve(curve("B", 56));
  await settle();
  assert.equal(p.slices.quotaHistory.account, "B");
  assert.equal(p.state.quotaHistoryPlot[0].source.usedPercent, 57);
});

test("local readings remain available without a named account and are never claimed by the first sign-in", async () => {
  const p = page();
  p.live(null);
  const read = p.refresh();
  const local = curve(null);
  for (const point of local.points) point.source = "codex_jsonl";
  p.requests[0].resolve(local);
  await read;
  assert.equal(p.state.quotaHistoryPlot.length, 3);
  assert.match(p.node("#quota-history-badge").textContent, /本机记录.*账户未核实/);
  assert.equal(p.slices.quotaHistory.value, local);
  p.live("B");
  assert.equal(p.slices.quotaHistory?.account, undefined);
  assert.equal(p.state.quotaHistory, local);
  p.requests[1].resolve(local);
  await settle();
  assert.equal(p.slices.quotaHistory.account, undefined, "a later copy of the same local observations has no verified owner");
  const idle = page();
  idle.slices.quotaHistory = { ...p.slices.quotaHistory, value: { ...local, points: { rows: local.points.map(point => [point]) } } };
  idle.live("B");
  idle.restore();
  assert.equal(idle.state.quotaHistoryPlot.length, 3);
  assert.equal(idle.slices.quotaHistory.account, undefined);
});

test("a different range supersedes a queued refresh of the old one", async () => {
  const p = page();
  p.live("A");
  const day = p.refresh();
  await p.refresh();
  p.state.quotaHistoryRangeKey = "7";
  const week = p.refresh(), shown = curve("A", 33);
  p.requests[1].resolve(shown);
  await week;
  p.requests[0].resolve(curve("A"));
  await day;
  assert.equal(p.state.quotaHistory, shown);
  assert.equal(p.slices.quotaHistory.requestKey, "range:7:7");
  assert.equal(p.requests.length, 2);
});

test("A to B to A supersedes pending reads and prewarms even when the first A is last to answer", async () => {
  const p = page();
  p.live("A");
  p.dataset.provider = "overview";
  const warm = p.prewarm();
  p.dataset.provider = "codex";
  const old = p.refresh();
  p.live("B");
  p.live("A");
  p.live("A");
  assert.equal(p.requests.length, 4);
  const latest = curve("A", 42);
  p.requests[3].resolve(latest);
  await settle();
  p.requests[2].resolve(curve("B"));
  p.requests[1].resolve(curve("A"));
  p.requests[0].resolve(curve("A"));
  await Promise.all([warm, old]);
  p.adopt();
  assert.equal(p.state.quotaHistory, latest);
  assert.equal(p.slices.quotaHistory.value, latest);
  assert.equal(p.requests.length, 4);
});

test("foreground confirmation starts one B read without waiting for the suspended A read", async () => {
  const p = page();
  p.live("A");
  const foreground = p.foreground();
  p.live("B");
  await settle();
  assert.equal(p.requests.length, 2);
  const next = curve("B");
  p.requests[1].resolve(next);
  await settle();
  assert.equal(p.state.quotaHistory, next);
  p.requests[0].resolve(curve("A"));
  await foreground;
  assert.equal(p.state.quotaHistory, next);
  assert.equal(p.requests.length, 2);
});

for (const early of [false, true]) test(`with a known owner the parallel first read is enough, history ${early ? "first" : "last"}`, async () => {
  const p = page("A");
  p.restore();
  const first = p.refresh(), next = curve("A", 41);
  if (!early) p.live("A");
  p.requests[0].resolve(next);
  await first;
  if (early) p.live("A");
  assert.equal(p.state.quotaHistory, next);
  assert.equal(p.slices.quotaHistory.account, "A");
  assert.equal(p.slices.quotaHistory.value, next);
  assert.doesNotMatch(p.node("#quota-history-badge").textContent, /上次|正在确认账户/);
  assert.equal(p.requests.length, 1);
});

test("setPlotReadout keeps collapsed disclosure focusable and mouse hover never drops summary focus", () => {
  const readoutSrc = between("function setPlotReadout(", "function renderChartGridLines(");
  const ctx = {};
  const setPlotReadout = runInNewContext(readoutSrc + "\nsetPlotReadout", ctx);
  const parent = { style: {}, closest: () => null };
  const caption = { hidden: false, open: false, style: {} };
  const readout = { hidden: true, style: {}, previousElementSibling: caption, parentElement: parent };
  setPlotReadout(readout, true);
  assert.equal(caption.hidden, false, "collapsed disclosure must stay in DOM/Tab order instead of hidden=true");
  assert.equal(caption.style.display, "block", "override realtime's display:none while reading");
  assert.equal(caption.style.visibility, "visible", "inline visibility overrides providers.css visibility:hidden");
  assert.equal(caption.style.opacity, "0");
  assert.equal(caption.style.pointerEvents, "none");
  assert.equal(readout.hidden, false);
  assert.equal(parent.style.display, "grid");
  setPlotReadout(readout, false);
  assert.equal(caption.hidden, false);
  assert.equal(caption.style.display, "");
  assert.equal(caption.style.opacity, "");
  assert.equal(caption.style.visibility, "");
  assert.equal(caption.style.pointerEvents, "");
  assert.equal(readout.hidden, true);
  // Opened details stays fully visible even while hovering a chart point.
  caption.open = true;
  setPlotReadout(readout, true);
  assert.equal(caption.hidden, false);
  assert.equal(caption.style.opacity, "");
  assert.equal(readout.hidden, false);
  // Summary focus and details toggle listeners are wired in app.js for both OpenAI charts.
  assert.match(app, /bindChartDisclosureFocus\(\$\("#history-tooltip"\),\s*clearHistoryHover\)/);
  assert.match(app, /bindChartDisclosureFocus\(\$\("#quota-history-tooltip"\),\s*clearQuotaHistoryHover\)/);
});

test("OpenAI quota history pointer hover inside an explicit missing-collection gap reports 缺采断档", () => {
  const gapCode = between("function setPlotReadout(", "function renderChartGridLines(")
    + between("function clearQuotaHistoryHover(", "function quotaReadingEvents(")
    + between("function pickQuotaHistoryPoint(", '$("#quota-history-chart").addEventListener("pointermove"');
  const nodes = new Map();
  const node = id => {
    if (!nodes.has(id)) nodes.set(id, {
      style: {}, hidden: true, innerHTML: "", dataset: {},
      setAttribute(k, v) { this[k] = v; }, removeAttribute(k) { delete this[k]; },
    });
    return nodes.get(id);
  };
  const t0 = Date.UTC(2026, 11, 24, 10, 0), t1 = Date.UTC(2026, 11, 24, 15, 0);
  const before = { x: 100, y: 80, time: t0, source: { remainingPercent: 80, usedPercent: 20, source: "codex_app_server_v2" } };
  const after = { x: 600, y: 120, time: t1, source: { remainingPercent: 60, usedPercent: 40, source: "codex_app_server_v2", breakBefore: true } };
  const state = {
    quotaHistoryPlot: [before, after],
    quotaHistoryHover: null,
    quotaHistoryBoundaries: null,
  };
  const pick = runInNewContext(gapCode + "\npickQuotaHistoryPoint", {
    state, $: node, escapeHtml: String, quotaHistoryHasGap,
    formatChartInstant: ms => new Date(ms).toISOString().slice(0, 16),
    quotaReadingEvents: () => ({}),
    quotaHistoryReadout: p => `<b>剩余 ${p.source.remainingPercent}%</b>`,
  });
  const chartEl = { getBoundingClientRect: () => ({ left: 0, width: 900 }) };
  // Mid-gap hover (x=350, far from 100 and 600) reports 缺采断档 and hides point marker while showing crosshair.
  pick({ target: { dataset: {} }, currentTarget: chartEl, clientX: 350 });
  const tip = node("#quota-history-tooltip");
  assert.equal(tip.hidden, false);
  assert.match(tip.innerHTML, /缺采断档/);
  assert.match(tip.innerHTML, /2026-12-24T12:30/);
  assert.match(tip.innerHTML, /无观测读数/);
  assert.match(tip.innerHTML, /80\.0% → 60\.0%/);
  assert.equal(node("#quota-history-chart .quota-history-point").hidden, true);
  assert.equal(node("#quota-history-chart .quota-history-crosshair").x1, "350.00");
  // Near endpoint hover (x=103, within 6px snap radius of before.x=100) still snaps to the endpoint reading.
  pick({ target: { dataset: {} }, currentTarget: chartEl, clientX: 103 });
  assert.match(tip.innerHTML, /剩余 80%/);
  assert.equal(state.quotaHistoryHover, before);
});
