// The usage card, the list of quota windows and the badges of the process and history cards keep what they have
// shown. Their numbers come with several answers; one that is late, fails or lacks a part takes none of them away.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { runInNewContext } from "node:vm";
import { previewResetMatches } from "../../src/TokenScope.App/wwwroot/openai-capacity.js";
import { resetLabel } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import * as quota from "../../src/TokenScope.App/wwwroot/quota-figures.js";

const app = await readFile(new URL("../../src/TokenScope.App/wwwroot/app.js", import.meta.url), "utf8");
function cut(from, to) {
  const a = app.indexOf(from), b = app.indexOf(to, a);
  assert.ok(a >= 0 && b > a, from);
  return app.slice(a, b);
}
const source = [
  cut("const quotaSourceLabels = Object.freeze({", "function speedSampleHasTiming("),
  cut("function renderProcesses()", "function renderSessionCatalogControls("),
  cut('window.addEventListener("tokenscope:quota-scope-changed"', "function renderUsageAnalytics()"),
  cut("function chartNiceScale(", "function formatHistoryTime("),
  cut("function tokenFlowTimeCoverageState(", "function renderDimension("),
  cut("function historyBackfillStatusFacts(", "\n}") + "\n}",
].join("\n");

const minute = 60000, hour = 60 * minute, noon = Date.parse("2026-12-21T17:00:00Z");
const finished = { cycles: 6, medianTokens: 3078000000 };

function page() {
  let now = noon, scopeChanged;
  const iso = (delta = 0) => new Date(now + delta).toISOString();
  class Clock extends Date {
    constructor(...at) { super(...(at.length ? at : [now])); }
    static now() { return now; }
  }
  const nodes = new Map(), timers = [];
  const node = name => nodes.get(name) ?? nodes.set(name, { textContent: "", innerHTML: "", title: "", className: "", style: {}, dataset: {},
    offsetWidth: 100, flags: {}, classList: { toggle(flag, on) { nodes.get(name).flags[flag] = on; }, add() {}, remove() {}, contains: () => true },
    setAttribute() {}, removeAttribute() {}, querySelector: child => node(name + " " + child),
    getBoundingClientRect: () => ({ left: 0, top: 0, width: 900, height: 260 }) }).get(name);
  const state = { cacheProvenance: {}, accountingMode: "exact", quotaScopeRevision: 0, historyPlot: null };
  const run = runInNewContext(source + "\n({ renderQuota, renderUsageCapacityEstimate, renderProcesses, renderHistory })", { ...quota,
    state, $: node, $$: () => [], Date: Clock, Event, view: "full", liveQuota: { current: null },
    document: { hidden: true, getElementById: () => null },
    window: { dispatchEvent() {}, addEventListener(name, listener) { scopeChanged = listener; } },
    setTimeout: (work, ms) => timers.push({ at: now + ms, work }), refresh() {}, renderLiveReadStatus() {},
    previewResetMatches: (lead, preview) => previewResetMatches(lead, preview, now), resetLabel, escapeHtml: String,
    nonBlank: value => value?.trim?.() || null, formatInteger: String, integer: { format: String }, formatBytes: String,
    formatCapacityTokens: value => (value / 1e8).toFixed(2) + " 亿",
    formatProgressPercent: value => value.toFixed(1) + "%", formatHistoryTime: String, formatRelative: () => "刚刚",
    usageAnalyticsSnapshotDate: snapshot => Number.isFinite(Date.parse(snapshot?.generatedAt)) ? new Date(snapshot.generatedAt) : null,
    lastSuccessLabel: value => value ? value.toLocaleTimeString("zh-CN") : "未知",
    historyGeometry: { width: 900, height: 260, left: 0, right: 900, top: 12, bottom: 218 }, renderHistoryAxis() {},
    selectedHistoryRange: () => ({ key: "24", label: "24 小时", hours: 24, bucketMinutes: 5 }), historyRangeRequestKey: () => "24",
  });
  const draw = () => { run.renderQuota(state.overview?.codex); run.renderUsageCapacityEstimate(); };
  const tile = key => ["span", "strong", "small"].map(part => node(`[data-capacity-metric="${key}"] ${part}`).textContent);
  const end = noon + 3 * 24 * hour;
  const reading = (used, change = {}) => ({ windowName: "primary", windowMinutes: 10080, limitId: "codex", planType: "pro", usedPercent: used,
    source: "codex_app_server_v2", observedAt: iso(-1000), fetchedAt: iso(), resetsAt: new Date(end).toISOString(),
    accountKey: "a", accountKeySource: "codex_account_id", isStale: false, isLastGood: false, hasConflict: false, ...change });
  return {
    state, node, iso, reading, end, draw,
    pass(ms) {
      now += ms;
      for (const timer of timers.splice(0)) if (timer.at <= now) timer.work(); else timers.push(timer);
    },
    // The live answer comes every few seconds, the bill of the cycle once a minute.
    live(lead, windows = lead ? [lead] : [], preview) {
      const named = name => windows.find(one => one.windowName === name) ?? null;
      state.overview = { generatedAt: iso(), codex: { quotaAssessment: { lead, windows, primary: named("primary"), secondary: named("secondary") } } };
      state.overviewError = null;
      state.capacityPreview = preview;
      draw();
    },
    liveFails() { state.overviewError = "timeout"; draw(); },
    bill(used, change = {}) {
      const { reading: seen, completed = finished, ...rest } = change;
      state.usageCapacity = { generatedAt: iso(), state: "reported", reason: "reported", quotaWindowName: "primary", quotaWindowMinutes: 10080,
        quotaSampleCount: 42, currentCycleUsedPercent: used,
        currentCycleReading: { observedAt: iso(-1000), resetsAt: new Date(end).toISOString(), freshUntil: iso(15 * minute), state: "fresh",
          accountKey: "a", accountKeySource: "codex_account_id", ...seen },
        capacity: { version: 1, models: [], completedUsage: completed }, ...rest };
      state.usageCapacityError = null;
      draw();
    },
    billFails() { state.usageCapacityError = "HTTP 503"; draw(); },
    scopeChanges() { scopeChanged(); },
    get used() { return tile("quota-delta"); },
    get cycles() { return tile("capacity"); },
    get windows() { return node("#quota-windows").innerHTML; },
    get source() { return node("#quota-source-badge").textContent; },
    processes(data, error = null) { state.processes = data; state.processesError = error; run.renderProcesses(); return node("#process-source-badge").textContent; },
    history(series, change = {}) { Object.assign(state, change); run.renderHistory(series); return node("#history-badge").textContent; },
  };
}
const stamp = at => new Date(at).toLocaleString("zh-CN", { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit" });
const kept = ["近期满额用量", "30.78 亿", "最近 6 次用满一轮，取中间值"];
function opened(used = 54) {
  const h = page();
  h.live(h.reading(used));
  h.bill(used);
  assert.deepEqual(h.used, ["本周期已用", used.toFixed(1) + "%", "7 天额度 · 42 个读数"]);
  assert.deepEqual(h.cycles, kept);
  return h;
}

test("a new percentage leaves the completed cycles in place, also when their next answer takes 20 seconds", () => {
  const h = opened();
  h.pass(30000);
  for (const wait of [0, 1000, 19000]) {
    h.pass(wait);
    h.live(h.reading(55));
    assert.deepEqual(h.used, ["本周期已用", "55.0%", "7 天额度 · 42 个读数"], "the new percentage is there at once");
    assert.deepEqual(h.cycles, kept);
  }
  h.bill(55, { quotaSampleCount: 43 });
  assert.deepEqual(h.used, ["本周期已用", "55.0%", "7 天额度 · 43 个读数"]);
  assert.deepEqual(h.cycles, kept);
});

test("failed requests, one or many, leave both numbers and say so", () => {
  const h = opened();
  h.pass(30000);
  h.live(h.reading(55));
  const at = h.reading(55).observedAt;
  for (let i = 0; i < 4; i++) {
    h.billFails();
    assert.equal(h.used[1], "55.0%");
    assert.deepEqual(h.cycles.slice(1), ["30.78 亿", "最近 6 次用满一轮 · 更新失败"]);
    h.pass(minute);
  }
  h.liveFails();
  assert.deepEqual(h.used, ["上次已用", "55.0%", "更新失败 · 观测 " + stamp(at)]);
  assert.equal(h.cycles[1], "30.78 亿");
  h.live(h.reading(56));
  h.bill(56);
  assert.deepEqual(h.used, ["本周期已用", "56.0%", "7 天额度 · 42 个读数"]);
  assert.deepEqual(h.cycles, kept);
});

test("a reading of a quarter of an hour ago stays as the last one, by its time", () => {
  const h = opened(), at = h.reading(54).observedAt;
  h.pass(16 * minute);
  h.draw();
  assert.deepEqual(h.used.slice(0, 2), ["上次已用", "54.0%"]);
  assert.ok(h.used[2].endsWith(" · 观测 " + stamp(at)), h.used[2]);
  assert.equal(h.cycles[1], "30.78 亿");
});

test("an answer without the reading, or an older one that comes late, does not go back", () => {
  const h = opened();
  h.state.measuredCapacity = { window: { ...h.reading(54), plan: "pro", remainingPercent: 46, freshness: { state: "fresh" } }, completed: finished };
  h.pass(20000);
  h.live(h.reading(55));
  assert.equal(h.used[1], "55.0%");
  h.live(null);
  assert.deepEqual(h.used.slice(0, 2), ["本周期已用", "55.0%"]);
  assert.deepEqual(h.cycles, kept);
  h.state.measuredCapacity = null;
  h.draw();
  assert.equal(h.used[1], "55.0%");
  assert.equal(h.cycles[1], "30.78 亿");
});

test("a conflict of the sources leaves the reading before it as the last one", () => {
  const h = opened(), at = h.reading(54).observedAt;
  h.pass(20000);
  h.live(h.reading(null, { hasConflict: true }));
  assert.deepEqual(h.used, ["上次已用", "54.0%", "来源不一致 · 观测 " + stamp(at)]);
  assert.equal(h.cycles[1], "30.78 亿");
  assert.match(h.windows, /来源冲突[\s\S]*46\.0% 剩余/);
  assert.equal(h.source, "来源冲突 · Codex 官方应用服务 · 当前待核");
  h.pass(20000);
  h.live(h.reading(55));
  assert.deepEqual(h.used.slice(0, 2), ["本周期已用", "55.0%"]);
  assert.match(h.windows, /45\.0% 剩余/);
});

test("a reset ends the percentage in words, not the completed cycles, and a real zero is shown at once", () => {
  const h = page();
  const soon = new Date(noon + 5 * minute).toISOString();
  h.live(h.reading(54, { resetsAt: soon }));
  h.bill(54, { reading: { resetsAt: soon } });
  h.pass(6 * minute);
  h.draw();
  assert.deepEqual(h.used, ["本周期已用", "已重置", "等新读数 · 重置前已用 54.0%"]);
  assert.equal(h.cycles[1], "30.78 亿");
  assert.match(h.windows, /已过重置点[\s\S]*已重置，等新读数[\s\S]*重置前余 46\.0%/);
  h.live(h.reading(0));
  assert.deepEqual(h.used, ["本周期已用", "0.0%", "7 天额度"], "the readings of the old cycle are not counted for the new one");
  assert.deepEqual(h.cycles, kept);
  assert.match(h.windows, /100\.0% 剩余/);
  h.pass(20000);
  h.liveFails();
  assert.deepEqual(h.used.slice(0, 2), ["上次已用", "0.0%"]);
});

test("another account never sees the numbers of the one before", () => {
  const h = opened();
  h.pass(20000);
  h.live(h.reading(12, { accountKey: "b" }));
  assert.equal(h.used[1], "12.0%");
  assert.deepEqual(h.cycles.slice(1), ["待读", "正在读取新账户"]);
  h.bill(12, { reading: { accountKey: "b" }, completed: null });
  assert.deepEqual(h.cycles.slice(1), ["暂无", "暂无同户触顶记录"], "its own answer names no completed cycle");
  h.live(null);
  assert.equal(h.used[1], "12.0%");
  assert.doesNotMatch(h.windows, /46\.0%/);
  assert.match(h.windows, /88\.0% 剩余/);
});

test("another plan or window of the same account starts anew", () => {
  for (const change of [{ planType: "plus" }, { windowMinutes: 300 }]) {
    const h = opened();
    h.pass(20000);
    h.state.usageCapacity = null;
    h.live(h.reading(12, change));
    assert.deepEqual(h.cycles.slice(1), ["待读", "正在读取"]);
  }
});

test("another scope of the service keeps the numbers until a reading names the account", () => {
  const h = opened(), at = h.reading(54).observedAt;
  h.pass(20000);
  h.scopeChanges();
  assert.deepEqual(h.used, ["上次已用", "54.0%", "正在确认账户 · 观测 " + stamp(at)]);
  assert.deepEqual(h.cycles.slice(1), ["30.78 亿", "最近 6 次用满一轮 · 正在确认账户"]);
  assert.match(h.windows, /46\.0% 剩余/);
  assert.equal(h.source, "正在确认账户 · Codex 官方应用服务 · 当前待核");
  h.pass(5000);
  assert.match(h.used[2], /^账户范围未确认 · 观测 /);
  assert.match(h.source, /^账户范围未确认 · /);
  h.live(h.reading(54));
  assert.deepEqual(h.used.slice(0, 2), ["本周期已用", "54.0%"]);
  assert.deepEqual(h.cycles, kept);
  assert.equal(h.source, "实时 · Codex 官方应用服务");
  h.scopeChanges();
  h.live(h.reading(12, { accountKey: "b" }));
  assert.equal(h.used[1], "12.0%");
  assert.equal(h.cycles[1], "待读");
});

test("a reading of this computer without an account does not take the completed cycles away", () => {
  const h = opened();
  h.state.usageCapacity = null;
  h.pass(20000);
  h.live(h.reading(55, { source: "codex_jsonl", accountKey: null, accountKeySource: null }));
  assert.deepEqual(h.used, ["本机窗口已用", "55.0%", "7 天 · 账户未核对"]);
  assert.deepEqual(h.cycles.slice(1), ["30.78 亿", "最近 6 次用满一轮 · 账户未核对"]);
});

test("a window that an answer leaves out keeps its last reading in the list", () => {
  const h = page();
  const short = h.reading(20, { windowName: "secondary", windowMinutes: 300, resetsAt: h.iso(hour) });
  h.live(h.reading(54), [h.reading(54), short]);
  assert.match(h.windows, /46\.0% 剩余[\s\S]*80\.0% 剩余/);
  h.live(h.reading(55));
  assert.match(h.windows, /45\.0% 剩余[\s\S]*上次有效[\s\S]*80\.0% 剩余/);
  h.live(null);
  assert.match(h.windows, /上次有效[\s\S]*45\.0% 剩余[\s\S]*80\.0% 剩余/);
  assert.equal(h.source, "上次有效 · Codex 官方应用服务 · 当前待核");
  h.liveFails();
  assert.match(h.windows, /更新失败[\s\S]*45\.0% 剩余/);
  h.pass(2 * hour);
  h.live(null);
  assert.match(h.windows, /45\.0% 剩余[\s\S]*已重置，等新读数[\s\S]*重置前余 80\.0%/);
  h.live(h.reading(56));
  assert.doesNotMatch(h.windows, /80\.0%/, "the service has no such window any more");
  assert.match(h.windows, /44\.0% 剩余/);
});

test("a card that never had a number says so and invents none", () => {
  const h = page();
  h.draw();
  assert.deepEqual([h.used[1], h.cycles[1], h.source], ["待读", "待读", "未收到有效读数"]);
  assert.doesNotMatch(h.windows, /%/);
  h.billFails();
  assert.deepEqual([h.used[1], h.cycles[1]], ["读取失败", "读取失败"]);
  h.state.usageCapacityError = null;
  h.live(h.reading(54));
  assert.equal(h.used[1], "54.0%");
  assert.deepEqual(h.cycles.slice(1), ["待读", "正在读取"], "no answer yet is not an answer that there is none");
  h.bill(54, { completed: null });
  assert.deepEqual(h.cycles.slice(1), ["暂无", "暂无同户触顶记录"]);
});

test("the page's own copy of the last visit shows the completed cycles at once", () => {
  const h = page(), at = h.reading(54).observedAt;
  h.bill(54);
  h.pass(3 * hour);
  h.state.cacheProvenance = { overview: true, usageCapacity: true };
  h.draw();
  assert.deepEqual(h.used.slice(0, 2), ["上次已用", "54.0%"]);
  assert.ok(h.used[2].endsWith(" · 观测 " + stamp(at)), h.used[2]);
  assert.equal(h.cycles[1], "30.78 亿");
});

test("the process card names an incomplete or failed sample beside what it says anyway", () => {
  const h = page();
  assert.equal(h.processes(null), "等待读取");
  assert.equal(h.processes(null, "timeout"), "暂不可用");
  const sample = { observedAt: h.iso(), samplingComplete: true, totalWorkingSetBytes: 4096, totalPrivateMemoryBytes: 2048, totalCpuPercent: 1.5, processes: [] };
  assert.equal(h.processes(sample), "系统取样 · 最长 5 秒延迟");
  assert.equal(h.processes({ ...sample, samplingComplete: false, skippedProcessCount: 1 }), "系统取样 · 最长 5 秒延迟 · 部分未取到");
  const read = new Date(sample.observedAt).toLocaleTimeString("zh-CN");
  assert.equal(h.processes(sample, "timeout"), `系统取样 · ${read} 的读数 · 更新失败`);
  assert.equal(h.node("#process-memory").textContent, "4096");
});

test("the history badge keeps how far the logs were read when a request fails", () => {
  const h = page();
  const series = { bucketMinutes: 5, windowStart: h.iso(-15 * minute), windowEnd: h.iso(),
    points: [15, 10, 5].map(ago => ({ bucketStart: h.iso(-ago * minute), totalTokens: 1000, hasSamples: true, coverageState: "exact" })) };
  assert.equal(h.history(null), "等待读取");
  assert.equal(h.history(null, { historySeriesError: "timeout" }), "暂不可用");
  const read = "精确入账 · 历史日志已扫描 99.8%";
  assert.equal(h.history(series, { historySeriesError: null, backfill: { executionState: "progress", observedProgressPercent: 99.8 } }), read);
  assert.equal(h.history(series, { historySeriesError: "timeout" }), read + " · 更新失败");
  assert.equal(h.history(series, { historySeriesError: null, cacheProvenance: { historySeries: true } }), read + " · 上次读取");
});
