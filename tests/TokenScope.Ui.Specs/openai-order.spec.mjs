// Separate pages share only the clock and localStorage. Each runs the dashboard's
// own prewarm, selection, quota chart, account change and close/restore paths.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { runInNewContext } from "node:vm";
import * as coverage from "../../src/TokenScope.App/wwwroot/quota-history-coverage.js";
import { createSupplierStore, storeKey } from "../../src/TokenScope.App/wwwroot/supplier-store.js";

const app = await readFile(new URL("../../src/TokenScope.App/wwwroot/app.js", import.meta.url), "utf8");
function between(from, to) {
  const start = app.indexOf(from), end = app.indexOf(to, start);
  assert.ok(start >= 0 && end > start, from);
  return app.slice(start, end);
}
const code = between("const auxiliaryRefreshMilliseconds =", "const cachedOverviewAt =")
  + between("const quotaHistoryRanges =", "let initialHistoryRequestKey")
  + between("function advancedAnalyticsParseLocalDate(", "function advancedAnalyticsReportPath(")
  + between("function formatInteger(", "function usageAnalyticsSnapshotDate(")
  + between("function escapeHtml(", "function formatSessionTimestamp(")
  + between("function saveLastGoodDashboardSlice(", "function sessionWithoutCapturedContent(")
  + between("function glanceChartInitialRange(", "function usageAnalyticsPath(")
  + between("async function refresh({", "async function refreshAuxiliary(")
  + between("const quotaSourceLabels =", "function renderAccountingMode()")
  + between("function cycleAccount(", "// Another plan or window")
  + between("function quotaScopeRemark(", "function capacityReadingWarning(")
  + between("function renderLiveOverview()", "function render()")
  + between('window.addEventListener("tokenscope:quota-scope-changed"', "function renderUsageAnalytics()")
  + between("function chartNiceScale(", "function formatHistoryTime(")
  + between("function quotaWindowLabel(", "function quotaFetchedLabel(")
    + between("function quotaHistoryWindowLabel(", "function initializeAdvancedAnalyticsControls(")
  + between('$("#quota-history-window").addEventListener("change"', '$("#quota-history-range").addEventListener("change"')
  + between("async function refreshForegroundVisibleSlices(", "async function runForegroundTelemetryCatchUp(")
  + between('document.addEventListener("visibilitychange"', 'window.addEventListener("focus", resumeDashboardFromForeground)')
  + between("let codexGlanceBridge;", 'window.addEventListener("resize", () => {')
  + between('window.addEventListener("beforeunload"', "initializeAdvancedAnalyticsControls();")
  + "\n({ state, refresh, refreshQuotaHistory, showKeptPanels, dashboardLastGoodCacheKey, unfoldRows, writeLastGoodDashboardSlices });";

const start = Date.parse("2026-12-24T17:00:00Z"), iso = ms => new Date(ms).toISOString();
const A = "a".repeat(10), B = "b".repeat(10), minute = 60000;
function overview(now, primary, secondary) {
  const windows = [primary, secondary].flatMap((accountKey, i) => accountKey ? [{
    accountKey, accountKeySource: "codex_account_id", source: "codex_app_server_v2",
    windowName: i ? "secondary" : "primary", windowMinutes: i ? 10080 : 300, usedPercent: accountKey === A ? 13 : 33,
    observedAt: iso(now - (i + 1) * minute), fetchedAt: iso(now - (i + 1) * minute), resetsAt: iso(start + 120 * minute),
    isStale: false, isLastGood: false, hasConflict: false,
  }] : []);
  return { generatedAt: iso(now), codex: { quotaAssessment: { windows, lead: windows[0] ?? null,
    primary: windows[0] ?? null, secondary: windows[1] ?? null, hasFresh: !!windows.length } } };
}

// Different accounts can share a series. Only the runs carry the native identity.
function curve(used, generatedAt = start, accountKey = A, windowName = "primary") {
  const seriesKey = (windowName === "primary" ? "1" : "2").repeat(64);
  const points = [2, 1, 0].map(i => ({ windowName, source: "codex_app_server_v2", seriesKey,
    observedAt: iso(generatedAt - (i + 1) * minute), resetsAt: iso(start + 120 * minute),
    usedPercent: used - i, remainingPercent: 100 - used + i }));
  return { generatedAt: iso(generatedAt), windowStart: iso(generatedAt - 86400000), windowEnd: iso(generatedAt),
    points, resetEvents: [], accountRuns: [{ windowName, seriesKey, from: points[0].observedAt,
      through: points.at(-1).observedAt, accountKey, accountKeySource: "codex_account_id", resetTimes: [] }] };
}

function combined(...parts) {
  return { ...parts.at(-1), points: parts.flatMap(p => p.points), resetEvents: parts.flatMap(p => p.resetEvents),
    accountRuns: parts.flatMap(p => p.accountRuns) };
}

function withReset(snapshot) {
  const [before, after] = snapshot.points, { windowName, seriesKey, observedAt } = after;
  Object.assign(before, { usedPercent: 90, remainingPercent: 10, resetsAt: observedAt });
  snapshot.resetEvents.push({ windowName, seriesKey, observedAt, beforeUsedPercent: 90, afterUsedPercent: after.usedPercent });
  snapshot.accountRuns[0].resetTimes.push(observedAt);
  return snapshot;
}

async function answer(request, value) {
  if (value instanceof Error) request.reject(value);
  else request.resolve(value);
  await new Promise(setImmediate);
}

function chart(page) {
  return { used: Array.from(page.state.quotaHistoryPlot, point => point.source.usedPercent),
    path: page.node(".quota-history-line").d.match(/[ML]/g)?.join("") ?? "" };
}

function resets(page) {
  return Array.from(page.state.quotaHistoryBoundaries?.official ?? [], event => event.observedAt);
}

function browser(data = new Map()) {
  let now = start;
  class Clock extends Date { constructor(...args) { super(...(args.length ? args : [now])); } static now() { return now; } }
  const localStorage = { get length() { return data.size; }, key: i => [...data.keys()][i] ?? null,
    getItem: key => data.get(key) ?? null, setItem: (key, value) => data.set(key, value), removeItem: key => data.delete(key) };
  async function open(provider = "overview", account = A, secondary, { beforeIdle = false } = {}) {
    const dataset = { provider }, liveQuota = {}, events = {}, requests = [], liveRequests = [], nodes = new Map();
    const document = { hidden: false, body: { dataset }, getElementById: () => null,
      addEventListener(name, fn) { events[name] = fn; } };
    const store = createSupplierStore({ navigationId: "fixture", now: Clock.now, fetchJson() {} });
    function node(id) {
      if (!nodes.has(id)) nodes.set(id, { querySelector: node, clientWidth: 900, style: {},
        classList: { add() {}, toggle() {}, contains: () => false },
        addEventListener(name, fn) { this[name] = fn; },
        setAttribute(key, value) { this[key] = value; }, removeAttribute(key) { delete this[key]; } });
      return nodes.get(id);
    }
    const { state, refresh, refreshQuotaHistory, showKeptPanels, dashboardLastGoodCacheKey, unfoldRows, writeLastGoodDashboardSlices } = runInNewContext(code, {
      ...coverage, Date: Clock, localStorage, liveQuota, token: "fixture", view: "full", Event, AbortController, queueMicrotask,
      document,
      window: {
        addEventListener(name, fn) {
          const previous = events[name];
          events[name] = event => { previous?.(event); fn(event); };
        },
        dispatchEvent(e) { events[e.type]?.(e); }, requestIdleCallback() {},
      },
      api(path) {
        if (path === "/api/v1/processes") return Promise.resolve({});
        const pending = path === "/api/v1/live" || path === "/api/v1/live/foreground-refresh" ? liveRequests : requests;
        return new Promise((resolve, reject) => pending.push({ path, resolve, reject }));
      },
      apiRequestWasAborted: () => false, advancedAnalyticsCardIsVisible: () => dataset.provider === "codex",
      selectedHistoryRange: () => ({ invalid: true }), advancedAnalyticsRunwayPath: () => "/runway",
      $: node, integer: { format: String }, pageFigures: {}, resetLabel: String, sourceCoverage: () => "",
      renderStaleDashboardBlocker() {}, renderUsageCapacityEstimate() {}, renderDiagnostics() {}, renderOverlay() {}, syncRunwaySession() {},
      scheduleTelemetrySliceRefresh() {}, scheduleRefresh() {}, setTimeout() {}, clearTimeout() {},
      renderProcesses() {}, renderHistoryAxis() {}, dashboardCardIsVisible: () => false, refreshLayoutMasonry() {},
      refreshAuxiliary() {}, refreshAdvancedAnalytics() {}, acknowledgeTelemetrySliceRefreshes() {}, stopPageActivity() {},
    });
    function liveReply(done) {
      const request = liveRequests.shift();
      return async (primary, other) => {
        const failed = primary instanceof Error;
        await answer(request, failed || primary?.codex ? primary : overview(now, primary, other));
        await done;
        assert.equal(state.overviewError, failed ? primary.message : null);
      };
    }
    const beginLive = () => liveReply(refresh({ deferAuxiliary: true }));
    const live = (...owners) => beginLive()(...owners);
    // On the overview, /live can finish before idle restore or the first codex-shown.
    if (!beforeIdle) showKeptPanels();
    if (account) await live(account, secondary);
    return { state, live, beginLive, dataset, requests, node, close: events.beforeunload, read: refreshQuotaHistory,
      hide() { document.hidden = true; events.visibilitychange(); },
      opened() {
        const reply = beginLive();
        events["tokenscope:codex-opened"]();
        return reply;
      },
      scopeChanged() {
        // The provider clears the shared reading before dispatching to both dashboard listeners.
        liveQuota.current = null;
        events["tokenscope:quota-scope-changed"]();
        assert.equal(liveRequests[0]?.path, "/api/v1/live/foreground-refresh");
        return liveReply();
      },
      flush() { writeLastGoodDashboardSlices(true); },
      choose(value) { node("#quota-history-window").change({ currentTarget: { value } }); },
      saved() {
        const slice = JSON.parse(localStorage.getItem(dashboardLastGoodCacheKey + ":quotaHistory"));
        return slice && { account: slice.account, savedAt: slice.savedAt, points: unfoldRows(slice.value.points) };
      },
      last: () => state.quotaHistoryPlot.at(-1)?.source.usedPercent,
      warm() { events["tokenscope:glance-prewarm"]({ detail: { store, storeKey, waitUntil() {} } }); },
      select() {
        dataset.provider = "codex";
        events["tokenscope:codex-shown"]();
        events["tokenscope:codex-selected"]();
      },
    };
  }
  return { open, advance(ms) { return now += ms; } };
}

test("a late older prewarm cannot roll back the same account and range on return or reload", async () => {
  const { open, advance } = browser(), p = await open();
  p.warm();
  const old = curve(13);
  p.select();
  const [prewarm, detail] = p.requests;
  assert.equal(prewarm.path, detail.path);
  await answer(detail, curve(43, advance(1000)));
  assert.equal(p.last(), 43);
  advance(1000);
  await answer(prewarm, old);
  p.dataset.provider = "overview";
  p.select();
  const onReturn = p.last();
  await answer(p.requests[2], new Error("offline"));
  p.close();
  assert.deepEqual({ onReturn, reopened: (await open("codex")).last() }, { onReturn: 43, reopened: 43 });
});

for (const owner of [A, B]) test("the prewarm another tab received last is the copy that stays, over a saved " + (owner === B ? "replacement" : "current") + " account", async () => {
  const { open, advance } = browser(), late = await open(), first = await open("codex", owner);
  late.warm();
  first.select();
  await answer(first.requests[0], curve(43, advance(1000), owner));
  first.close();
  advance(1000);
  await answer(late.requests[0], curve(13));
  late.select();
  await answer(late.requests[1], new Error("offline"));
  late.close();
  const back = await open("codex", null);
  assert.equal(back.last(), 13);
  assert.equal(back.state.quotaHistoryLastSuccess, start + 2000);
  await back.live(owner);
  assert.equal(back.last(), owner === A ? 13 : undefined);
});

test("a second page confirming B leaves the first page's saved B curve intact", async () => {
  const { open, advance } = browser(), seed = await open();
  seed.select();
  await answer(seed.requests[0], curve(13));
  seed.close();
  const first = await open("codex"), second = await open();
  assert.deepEqual([first.last(), second.last()], [13, 13]);
  await first.live(B);
  await answer(first.requests[0], curve(33, advance(1000), B));
  first.close();
  assert.equal((await open("codex", B)).last(), 33, "the first page saved B");
  await second.live(B);
  second.close();
  assert.equal((await open("codex", B)).last(), 33);
});

test("adopting a prewarm 120 seconds later keeps its receipt time across reload", async () => {
  const { open, advance } = browser(), p = await open();
  p.warm();
  const receivedAt = advance(1000);
  await answer(p.requests[0], curve(13));
  advance(120000);
  p.select();
  assert.equal(p.last(), 13);
  assert.equal(p.state.quotaHistoryLastSuccess, receivedAt);
  await answer(p.requests[1], new Error("offline"));
  p.close();
  const reopened = await open("codex");
  assert.equal(reopened.last(), 13);
  assert.equal(reopened.state.quotaHistoryLastSuccess - receivedAt, 0);
});

test("B's primary window cannot claim A's secondary readings or resets, including after reload", async () => {
  const { open } = browser(), p = await open("overview", B, A);
  p.select();
  const secondary = withReset(curve(13, start - minute, A, "secondary")), primary = withReset(curve(33, start, B));
  await answer(p.requests[0], combined(secondary, primary));
  assert.deepEqual(Array.from(p.state.quotaHistoryBoundaries.official, e => e.observedAt), primary.accountRuns[0].resetTimes);
  assert.match(p.node("#quota-history-badge").className, /\bofficial\b/);

  function windows(page) {
    const primary = page.last();
    page.choose("secondary");
    const badge = page.node("#quota-history-badge");
    // An explicitly separate historical series may retain its own markers.
    const historical = !/\bofficial\b/.test(badge.className) && /历史|其他账[号户]|非当前|上次.*正在确认账户/.test(badge.textContent);
    const reading = page.state.quotaHistoryPlot.find(p => p.source.windowName === "secondary");
    const reset = page.state.quotaHistoryBoundaries?.official.some(e => e.windowName === "secondary")
      || page.state.quotaHistoryWindow === "secondary" && (page.node(".quota-reset-markers").innerHTML
        || /[1-9]\d* 次账户确认重置/.test(page.node("#quota-history-summary").textContent));
    return { primary, claimsA: !historical && !!reading, countsAReset: !historical && !!reset };
  }
  const shown = windows(p);
  p.close();
  const saved = p.saved();
  const savedAsB = saved.account === B && saved.points.some(point => point.windowName === "secondary");
  const reopened = windows(await open("codex", B, A));
  const expected = { primary: 33, claimsA: false, countsAReset: false };
  assert.deepEqual({ shown, savedAsB, reopened }, { shown: expected, savedAsB: false, reopened: expected });
});

for (const [keepLater, used] of [[true, 0], [false, 7.5]]) {
  test(`custom dates show B's primary reset once with ${keepLater ? "B readings only past the end" : "no retained B readings"}`, async () => {
    const p = await browser().open("overview", B, B);
    const observedAt = "2026-12-20T13:02:00.1234567+00:00", time = Date.parse(observedAt);
    const secondary = withReset(curve(23, time + 10 * minute, B, "secondary"));
    const a = withReset(curve(13, time + 20 * minute, A));
    const later = withReset(curve(33, start, B));
    const packet = combined({ ...secondary, points: [] }, a, { ...later, points: keepLater ? later.points : [] });
    packet.windowStart = iso(start - 10 * 86400000);
    // Sampling skipped B's entire first run. Only the verified run carries this reset.
    const [primary] = later.accountRuns;
    packet.accountRuns.unshift({ ...primary, from: iso(time - 4 * minute), through: iso(time + 2 * minute),
      resetTimes: [observedAt], additionalResets: [{ windowName: primary.windowName, seriesKey: primary.seriesKey,
        observedAt, beforeUsedPercent: 80, afterUsedPercent: used }] });

    Object.assign(p.state, { quotaHistoryRangeKey: "custom", quotaHistoryCustomFrom: "2026-12-15", quotaHistoryCustomTo: "2026-12-23" });
    p.dataset.provider = "codex";
    const read = p.read();
    await answer(p.requests[0], packet);
    await read;
    assert.ifError(p.state.quotaHistoryError);
    assert.deepEqual({ resets: resets(p), plot: Array.from(p.state.quotaHistoryPlot, point =>
      [point.time, point.source.usedPercent, point.source.remainingPercent]) },
      { resets: [observedAt], plot: [[time, used, 100 - used]] });
    assert.match(p.node("#quota-history-summary").textContent, /\b1 次账户确认重置/);
  });
}

test("A → B → A in one series leaves two disconnected A runs even after close and restore", async () => {
  const { open } = browser(), p = await open();
  p.select();
  const packet = combined(curve(7, start - 6 * minute), curve(10, start - 3 * minute, B), curve(13));
  // No gap, reset or breakBefore. The sampled tail covers the whole V12 series.
  packet.points.at(-1).continuousSince = packet.points[0].observedAt;
  await answer(p.requests[0], packet);
  const shown = chart(p);
  p.close();
  const expected = { used: [5, 6, 7, 11, 12, 13], path: "MLLMLL" };
  assert.deepEqual([shown, chart(await open("codex"))], [expected, expected]);
});

test("offline cold history keeps A → B → A separate and follows the next minute before A is confirmed", async () => {
  const { open, advance } = browser(), p = await open("codex", null);
  const reply = p.opened();
  const packet = combined(curve(6, start - 6 * minute), curve(9, start - 3 * minute, B), curve(12));
  // All three runs are adjacent in the same sampled stream. Only accountRuns distinguishes them.
  packet.points.at(-1).continuousSince = packet.points[0].observedAt;
  const newer = structuredClone(packet);
  await answer(p.requests[0], packet);
  await reply(new Error("offline"));
  function waiting() {
    const badge = p.node("#quota-history-badge");
    assert.match(badge.textContent, /正在确认账户/);
    assert.doesNotMatch(badge.className, /\bofficial\b/);
    p.flush();
    assert.ok(!p.saved()?.account, "unconfirmed history cannot be saved under any account");
    return chart(p);
  }
  const first = waiting();
  const now = advance(minute), last = newer.points.at(-1);
  newer.generatedAt = newer.windowEnd = iso(now);
  newer.windowStart = iso(now - 86400000);
  newer.points.push({ ...last, observedAt: iso(start), usedPercent: 13, remainingPercent: 87 });
  delete last.continuousSince;
  newer.accountRuns.at(-1).through = iso(start);
  const read = p.read();
  assert.equal(p.requests[1].path, p.requests[0].path);
  await answer(p.requests[1], newer);
  await read;
  const next = waiting();
  await p.live(A);
  assert.equal(p.requests.length, 2, "the latest history already proves both A runs");
  const confirmed = { used: [4, 5, 6, 10, 11, 12, 13], path: "MLLMLLL" };
  assert.deepEqual(chart(p), confirmed);
  assert.match(p.node("#quota-history-badge").className, /\bofficial\b/);
  p.close();
  const saved = p.saved();
  assert.equal(saved.account, A);
  assert.deepEqual(saved.points.map(point => point.usedPercent), confirmed.used);
  assert.deepEqual(chart(await open("codex")), confirmed);
  assert.deepEqual({ first, next }, {
    first: { used: [4, 5, 6, 7, 8, 9, 10, 11, 12], path: "MLLMLLMLL" },
    next: { used: [4, 5, 6, 7, 8, 9, 10, 11, 12, 13], path: "MLLMLLMLLL" },
  });
});

test("offline history keeps unclaimed samples separate and counts only resets proved within a run", async () => {
  const { open } = browser(), p = await open("codex", null);
  const reply = p.opened();
  const a = withReset(curve(6, start - 9 * minute)), b = withReset(curve(9, start - 6 * minute, B));
  const unknown = curve(90, start - 3 * minute), back = curve(13);
  unknown.accountRuns = [];
  const packet = combined(a, b, unknown, back);
  // The last drop crosses from an unclaimed poll into A. Neither run vouches for that reset.
  packet.resetEvents.push({ ...a.resetEvents[0], observedAt: back.points[0].observedAt, afterUsedPercent: 11 });
  await answer(p.requests[0], packet);
  await reply(new Error("offline"));
  const waiting = { ...chart(p), resets: resets(p) };
  await p.live(A);
  const own = a.accountRuns[0].resetTimes;
  assert.deepEqual(resets(p), own);
  assert.deepEqual(chart(p), { used: [90, 5, 6, 88, 89, 90, 11, 12, 13], path: "MMLMLLMLL" });
  assert.match(p.node("#quota-history-badge").className, /\bpartial\b/);
  assert.match(p.node("#quota-history-badge").textContent, /登录未核实/);
  p.close();
  assert.deepEqual(resets(await open("codex")), own);
  assert.deepEqual(waiting, { used: [90, 5, 6, 90, 8, 9, 88, 89, 90, 11, 12, 13],
    path: "MMLMMLMLLMLL", resets: [...own, ...b.accountRuns[0].resetTimes] });
});

for (const owner of [A, B]) {
  test(`scope change with A-only history first ${owner === A ? "keeps A when A returns" : "withdraws A and reads B on confirmation"}`, async () => {
    const { open, advance } = browser(), p = await open();
    p.select();
    const a = withReset(curve(13));
    await answer(p.requests[0], a);
    p.flush();
    assert.equal(p.saved().account, A);
    const previous = { used: [90, 12, 13], path: "MML" };
    assert.deepEqual(chart(p), previous);
    advance(3 * minute);
    const reply = p.scopeChanged();
    assert.deepEqual(chart(p), previous);
    await answer(p.requests[1], withReset(curve(13)));
    assert.deepEqual(chart(p), previous);
    assert.match(p.node("#quota-history-badge").textContent, /正在确认账户/);
    await reply(owner);
    let expected = previous, history = a;
    if (owner === B) {
      assert.deepEqual({ ...chart(p), resets: resets(p), reads: p.requests.length, keptA: p.saved()?.account === A },
        { used: [], path: "", resets: [], reads: 3, keptA: false });
      assert.equal(p.requests[2].path, p.requests[1].path);
      history = withReset(curve(33, advance(minute), B));
      expected = { used: [90, 32, 33], path: "MML" };
      await answer(p.requests[2], history);
    }
    assert.equal(p.requests.length, owner === A ? 2 : 3);
    assert.deepEqual(chart(p), expected);
    assert.deepEqual(resets(p), history.accountRuns[0].resetTimes);
    p.close();
    assert.equal(p.saved().account, owner);
    const restored = await open("codex", owner);
    assert.deepEqual(chart(restored), expected);
    assert.deepEqual(resets(restored), history.accountRuns[0].resetTimes);
  });
}

for (const historyFirst of [true, false]) {
  test(`scope change uses only B's verified run when A+B history arrives ${historyFirst ? "before" : "after"} B is confirmed`, async () => {
    const { open, advance } = browser(), p = await open();
    p.select();
    const a = curve(13);
    await answer(p.requests[0], a);
    p.flush();
    const savedA = p.saved();
    assert.equal(savedA.account, A);

    const b = withReset(curve(33, advance(3 * minute), B));
    const expected = { used: [90, 32, 33], path: "MML", resets: [b.resetEvents[0].observedAt] };
    const reply = p.scopeChanged();
    assert.equal(p.requests[1].path, p.requests[0].path);
    if (!historyFirst) {
      await reply(B);
      assert.equal(p.last(), undefined, "A must leave as soon as B is known");
      assert.notEqual(p.saved()?.account, A);
      // Confirmation may supersede a read that has not answered yet.
      if (p.requests[1] !== p.requests.at(-1)) await answer(p.requests[1], new Error("offline"));
    }
    await answer(p.requests.at(-1), combined(a, b));
    if (historyFirst) {
      assert.deepEqual({ ...chart(p), resets: resets(p) }, { used: [11, 12, 13], path: "MLL", resets: [] });
      assert.match(p.node("#quota-history-badge").textContent, /正在确认账户/);
      p.flush();
      assert.deepEqual(p.saved(), savedA);
      await reply(B);
    }
    assert.deepEqual({ ...chart(p), resets: resets(p) }, expected, "B is ready without waiting for another read");
    assert.match(p.node("#quota-history-badge").className, /\bofficial\b/);
    if (historyFirst) assert.equal(p.requests.length, 2, "the same-range reply already proved B");
    p.flush();
    assert.equal(p.saved().account, B);
    assert.deepEqual(p.saved().points.map(point => point.usedPercent), expected.used);

    const next = p.requests.length, refresh = p.read();
    await answer(p.requests[next], new Error("offline"));
    await refresh;
    assert.deepEqual({ ...chart(p), resets: resets(p) }, expected);
    p.close();
    const restored = await open("codex", B);
    assert.deepEqual({ ...chart(restored), resets: resets(restored) }, expected);
  });
}

test("restored anonymous history follows an offline refresh without claiming the returning login", async () => {
  const { open, advance } = browser(), seed = await open();
  seed.select();
  const old = { ...curve(12), accountRuns: [] };
  await answer(seed.requests[0], old);
  seed.close();
  assert.ok(seed.saved() && !seed.saved().account);

  const p = await open("codex", null);
  assert.equal(p.last(), 12);
  const reply = p.opened();
  await reply(new Error("offline"));
  assert.equal(p.requests[0].path, seed.requests[0].path);
  const next = curve(13, advance(minute));
  await answer(p.requests[0], { ...next, points: [old.points[0], ...next.points], accountRuns: [] });
  function checkAnonymous(page) {
    assert.deepEqual(chart(page), { used: [10, 11, 12, 13], path: "MLLL" });
    const badge = page.node("#quota-history-badge");
    assert.match(badge.textContent, /正在确认账户|账户未核实/);
    assert.doesNotMatch(badge.className, /\bofficial\b/);
    page.flush();
    assert.ok(!page.saved()?.account);
  }
  checkAnonymous(p);
  await p.live(A);
  checkAnonymous(p);
  p.close();
  checkAnonymous(await open("codex", null));
});

test("an empty foreground history while unnamed cannot erase A's curve, reset or receipt time when A returns", async () => {
  const { open, advance } = browser(), p = await open();
  p.select();
  const a = withReset(curve(13));
  const expected = { used: [90, 12, 13], path: "MML", resets: [a.resetEvents[0].observedAt] };
  await answer(p.requests[0], a);
  p.flush();
  const saved = p.saved();
  assert.equal(saved.account, A);
  const reply = p.scopeChanged();
  assert.equal(p.requests[1].path, p.requests[0].path);
  await answer(p.requests[1], { ...curve(13, advance(minute)), points: [], accountRuns: [], resetEvents: [] });
  assert.deepEqual({ ...chart(p), resets: resets(p) }, expected);
  assert.match(p.node("#quota-history-badge").textContent, /正在确认账户/);
  await reply(A);
  assert.deepEqual({ ...chart(p), resets: resets(p) }, expected);
  p.close();
  assert.deepEqual(p.saved(), saved, "the empty read cannot renew the original receipt time");
  const restored = await open("codex", A);
  assert.deepEqual({ ...chart(restored), resets: resets(restored) }, expected);
});

for (const historyFirst of [true, false]) {
  test(`cold open uses one verified history read when ${historyFirst ? "history" : "/live"} arrives first`, async () => {
    const { open } = browser(), p = await open("codex", null);
    const reply = p.opened();
    assert.equal(p.requests.length, 1, "history starts beside /live");
    const history = () => answer(p.requests[0], curve(13));
    if (historyFirst) await history();
    await reply(A);
    if (!historyFirst) await history();
    assert.deepEqual({ reads: p.requests.length, used: p.last() }, { reads: 1, used: 13 });
    assert.match(p.node("#quota-history-badge").className, /\bofficial\b/);
    p.close();
    assert.equal((await open("codex")).last(), 13);
  });
}

for (const gap of [null, new Error("offline")]) {
  test(`A's recovery after /live ${gap ? "fails" : "omits the lead"} cannot save B as A`, async () => {
    const { open, advance } = browser(), p = await open();
    p.select();
    await answer(p.requests[0], curve(13));
    assert.equal(p.last(), 13);
    const original = p.state.quotaHistoryLastSuccess;
    const read = p.read();
    await p.live(gap);
    await answer(p.requests[1], curve(33, advance(3 * minute), B));
    await read;
    const waiting = p.last();
    advance(minute);
    await p.live(A);
    const recovered = p.last();
    p.close();
    const saved = p.saved();
    const savedAsA = saved.account === A && saved.points.some(point => point.usedPercent === 33);
    const reopened = await open("codex");
    assert.deepEqual({ waiting, recovered, savedAsA, reopened: reopened.last() },
      { waiting: 13, recovered: 13, savedAsA: false, reopened: 13 });
    assert.equal(reopened.state.quotaHistoryLastSuccess, original);
  });
}

test("a cold history from A is withdrawn once the first live account is B", async () => {
  const p = await browser().open("codex", null);
  const reply = p.opened();
  await answer(p.requests[0], curve(13));
  await reply(B);
  assert.notEqual(p.last(), 13);
  p.close();
  assert.ok(!p.saved()?.points.some(point => point.usedPercent === 13));
});

test("a window without active account evidence stays historical until that window is confirmed", async () => {
  const p = await browser().open("overview", A);
  p.select();
  await answer(p.requests[0], combined(curve(13), curve(28, start, A, "secondary")));
  p.choose("secondary");
  assert.equal(p.last(), 28);
  assert.doesNotMatch(p.node("#quota-history-badge").className, /\bofficial\b/);
  await p.live(A, A);
  assert.match(p.node("#quota-history-badge").className, /\bofficial\b/);
  await p.live(A, B);
  assert.doesNotMatch(p.node("#quota-history-badge").className, /\bofficial\b/);
});

function emptyHistory(at) {
  return { ...curve(13, at), points: [], accountRuns: [] };
}

function unsignedHistory(kind, history = curve(12)) {
  const packet = { ...history, accountRuns: [] };
  if (kind === "local") for (const point of packet.points) Object.assign(point, { source: "codex_jsonl", seriesKey: null });
  return packet;
}

function readings(page) {
  return { ...chart(page), resets: resets(page) };
}

// An old page requested history as A, learned of B, then saved A's late
// response under B. Seed the old row format independently of today's writer.
function legacyRowsUnderB() {
  const a = withReset(curve(14));
  const { accountRuns, points, ...history } = a;
  const rows = points.map(point => [point]);
  const slice = { savedAt: iso(start), requestKey: "range:1:1", account: B, value: { ...history, points: { rows } } };
  const fixture = browser(new Map([["tokenscope-dashboard-last-good-v2:quotaHistory", JSON.stringify(slice)]]));
  fixture.advance(4 * minute);
  return { ...fixture, a };
}

test("the old B label alone cannot verify the restored 14% history, even after B signs in", async () => {
  const { open } = legacyRowsUnderB(), p = await open("codex", null);
  function check(step) {
    assert.deepEqual(chart(p), { used: [90, 13, 14], path: "MML" }, step);
    const badge = p.node("#quota-history-badge");
    assert.ok(badge.textContent.includes(new Date(start).toLocaleTimeString("zh-CN")), step);
    assert.doesNotMatch(badge.className, /\bofficial\b/, step);
    assert.match(badge.textContent, /未核实|正在确认账户/, step);
  }
  check("restored");
  await p.live(B);
  check("B confirmed, no history reply");
});

test("an A run covering B's legacy rows withdraws their points and reset before B's own history arrives", async () => {
  const { open, advance, a } = legacyRowsUnderB(), p = await open("codex", B);
  assert.equal(p.last(), 14);
  const read = p.read(), now = advance(minute);
  await answer(p.requests[0], { ...a, generatedAt: iso(now), windowEnd: iso(now) });
  await read;
  assert.ifError(p.state.quotaHistoryError);
  function shown(page) {
    return { used: Array.from(page.state.quotaHistoryPlot, point => point.source.usedPercent),
      line: !!page.node(".quota-history-line").d, resets: resets(page),
      markers: !!(page.node(".quota-reset-markers").innerHTML || page.node(".quota-reset-points").innerHTML),
      counted: /[1-9]\d* 次账户确认重置/.test(page.node("#quota-history-summary").textContent) };
  }
  const first = shown(p);
  p.close();
  const reopened = await open("codex", null), cold = shown(reopened);
  await reopened.live(B);
  const confirmed = shown(reopened);

  const next = reopened.read(), b = curve(33, advance(3 * minute), B);
  await answer(reopened.requests[0], combined(a, b));
  await next;
  const expected = { used: [31, 32, 33], path: "MLL", resets: [] };
  assert.deepEqual(readings(reopened), expected);
  assert.match(reopened.node("#quota-history-badge").className, /\bofficial\b/);
  reopened.close();
  assert.equal(reopened.saved().account, B);
  assert.deepEqual(readings(await open("codex", B)), expected);
  const empty = { used: [], line: false, resets: [], markers: false, counted: false };
  assert.deepEqual({ first, cold, confirmed }, { first: empty, cold: empty, confirmed: empty });
});

test("a later A run on the same series cannot erase non-overlapping legacy history or renew its time", async () => {
  const { open, advance, a } = legacyRowsUnderB(), p = await open("codex", B);
  const read = p.read();
  // Same values and series, but none of the old minutes belong to this run.
  await answer(p.requests[0], withReset(curve(14, advance(minute))));
  await read;
  assert.ifError(p.state.quotaHistoryError);
  function check(page) {
    assert.deepEqual(readings(page), { used: [90, 13, 14], path: "MML", resets: a.accountRuns[0].resetTimes });
    assert.equal(page.state.quotaHistoryLastSuccess, start);
  }
  check(p);
  p.close();
  check(await open("codex", B));
});

async function seedHistory(open, packet) {
  const seed = await open();
  seed.select();
  await answer(seed.requests[0], packet);
  seed.close();
  return seed;
}

// Let the chart arrive offline, then start the next same-range read before the
// first successful /live. The caller controls which response crosses sign-in.
async function offlineRetry(page, first, advance) {
  const reply = page.opened();
  await answer(page.requests[0], first);
  await reply(new Error("offline"));
  assert.equal(page.last(), first.points.at(-1).usedPercent);
  assert.match(page.node("#quota-history-badge").textContent, /正在确认账户/);
  advance(minute);
  const done = page.read();
  assert.equal(page.requests[1].path, page.requests[0].path);
  return async value => {
    await answer(page.requests[1], value);
    await done;
  };
}

for (const repeatFirst of [false, true]) {
  test(`A-only history cannot become B's when the retry fails ${repeatFirst ? "after" : "before"} B's second notification`, async () => {
    const { open, advance } = browser(), p = await open("codex", null);
    const retry = await offlineRetry(p, withReset(curve(13)), advance);
    assert.deepEqual(resets(p), [iso(start - 2 * minute)]);
    function shown(page) {
      return { last: page.last(), line: !!page.node(".quota-history-line").d, resets: resets(page),
        markers: !!page.node(".quota-reset-markers").innerHTML,
        runOfA: !!page.state.quotaHistory?.accountRuns?.some(run => run.accountKey === A) };
    }
    await p.live(B);
    const first = shown(p);
    // Same login, now with a secondary window. This actually dispatches a second reading.
    const repeat = () => p.live(B, B);
    const fail = () => retry(new Error("offline"));
    await (repeatFirst ? repeat() : fail());
    const middle = shown(p);
    advance(minute);
    await (repeatFirst ? fail() : repeat());
    p.close();
    const empty = { last: undefined, line: false, resets: [], markers: false, runOfA: false };
    const saved = p.saved();
    assert.deepEqual({ first, middle, closed: shown(p), reopened: shown(await open("codex", B, B)),
      persisted: saved?.points.length ? { asB: saved.account === B, used: saved.points.map(point => point.usedPercent) } : null },
      { first: empty, middle: empty, closed: empty, reopened: empty, persisted: null });
  });
}

for (const order of [["history", "B", "repeat"], ["B", "history", "repeat"], ["B", "repeat", "history"]]) {
  test(`only B's part of a newer A+B retry survives an initially empty history: ${order.join(" → ")}`, async () => {
    const { open, advance } = browser();
    await seedHistory(open, emptyHistory(start));
    const p = await open("codex", null), a = withReset(curve(13, advance(3 * minute)));
    const retry = await offlineRetry(p, a, advance);
    const b = withReset(curve(33, advance(2 * minute), B));
    const expected = { used: [90, 32, 33], path: "MML", resets: b.accountRuns[0].resetTimes };
    let received, confirmed = false;
    for (const step of order) {
      const now = advance(minute);
      if (step === "history") {
        received = now;
        await retry(combined(a, b));
      } else {
        await p.live(B, step === "repeat" ? B : undefined);
        confirmed = true;
      }
      if (confirmed) {
        assert.deepEqual(readings(p), received ? expected : { used: [], path: "", resets: [] }, step);
        p.flush();
        assert.deepEqual(p.saved()?.points.map(point => point.usedPercent) ?? [], received ? expected.used : [], step);
      }
    }
    p.close();
    const saved = p.saved();
    assert.equal(saved.account, B);
    assert.equal(saved.savedAt, iso(received));
    assert.deepEqual(readings(await open("codex", B, B)), expected);
  });
}

for (const later of ["A-only", "empty"]) {
  test(`pending A+B proves B immediately and a newer ${later} response cannot displace B`, async () => {
    const { open, advance } = browser(), p = await open("codex", null);
    const a = withReset(curve(13, start - 3 * minute)), b = withReset(curve(33, start, B));
    const retry = await offlineRetry(p, combined(a, b), advance);
    await p.live(B);
    const expected = { used: [90, 32, 33], path: "MML", resets: b.accountRuns[0].resetTimes };
    assert.deepEqual(readings(p), expected);
    assert.match(p.node("#quota-history-badge").className, /\bofficial\b/);
    const now = advance(2 * minute);
    await retry(later === "empty" ? emptyHistory(now) : withReset(curve(14, now)));
    assert.deepEqual(readings(p), expected);
    await p.live(B, B);
    p.close();
    assert.equal(p.saved().account, B);
    assert.equal(p.saved().savedAt, iso(start));
    assert.deepEqual(readings(await open("codex", B, B)), expected);
  });
}

for (const kind of ["anonymous", "local"]) {
  test(`a direct switch from A to B keeps ${kind} readings unsigned until B's history is verified`, async () => {
    const { open, advance } = browser(), p = await open();
    p.select();
    await answer(p.requests[0], unsignedHistory(kind));
    p.flush();
    const before = p.saved();
    assert.ok(before && !before.account);
    advance(minute);
    await p.live(B);
    await p.live(B, B);
    p.flush();
    assert.deepEqual(readings(p), { used: [10, 11, 12], path: "MLL", resets: [] });
    assert.doesNotMatch(p.node("#quota-history-badge").className, /\bofficial\b/);
    assert.deepEqual(p.saved(), before);
    const read = p.requests[1] ? null : p.read();
    const b = withReset(curve(33, advance(3 * minute), B));
    await answer(p.requests[1], combined(withReset(curve(13)), b));
    await read;
    const expected = { used: [90, 32, 33], path: "MML", resets: b.accountRuns[0].resetTimes };
    assert.deepEqual(readings(p), expected);
    p.close();
    assert.equal(p.saved().account, B);
    assert.deepEqual(readings(await open("codex", B, B)), expected);
  });
}

for (const kind of ["anonymous", "local", "verified A"]) {
  for (const order of ["empty before login", "failure before login", "empty after login"]) {
    test(`restored ${kind} history keeps its ownership, readings and original time on ${order}`, async () => {
      const { open, advance } = browser();
      const history = kind === "verified A" ? withReset(curve(13)) : unsignedHistory(kind);
      const seed = await seedHistory(open, history), saved = structuredClone(seed.saved());
      assert.ok(saved && (kind === "verified A" ? saved.account === A : !saved.account));
      const p = await open("codex", null), reply = p.opened();
      assert.equal(p.requests[0].path, seed.requests[0].path);
      const expected = { ...readings(seed), received: start };
      function check(page, step) {
        assert.deepEqual({ ...readings(page), received: page.state.quotaHistoryLastSuccess }, expected, step);
        if (kind !== "verified A") {
          const badge = page.node("#quota-history-badge");
          assert.doesNotMatch(badge.className, /\bofficial\b/);
          assert.match(badge.textContent, /正在确认账户|账户未核实/);
        }
      }
      check(p, "restored");
      const now = advance(minute);
      if (order === "empty after login") await reply(A);
      await answer(p.requests[0], order === "failure before login" ? new Error("offline") : emptyHistory(now));
      check(p, "history answered");
      if (order !== "empty after login") await reply(A);
      check(p, "account confirmed");
      if (p.requests[1]) await answer(p.requests[1], new Error("offline"));
      advance(minute);
      await p.live(A, A);
      check(p, "second notification");
      p.close();
      // Each page unfolds the cached rows in its own VM.
      assert.deepEqual(structuredClone(p.saved()), saved);
      check(await open("codex", null), "reopened");
    });
  }
}

for (const scenario of [
  { name: "mixed history arrives before B", mixed: true },
  { name: "mixed history arrives after B", mixed: true, loginFirst: true },
  { name: "unsigned history arrives between a failed /live and a switch to B" },
]) {
  test(`the newer anonymous primary survives reload when ${scenario.name}`, async () => {
    const { open, advance } = browser(), p = await open();
    const old = { ...unsignedHistory(), points: curve(12, start - 3 * minute).points };
    p.select();
    await answer(p.requests[0], old);
    p.flush();
    assert.equal(p.last(), 12);
    const saved = p.saved();
    assert.ok(saved && !saved.account);

    const at = advance(4 * minute);
    let packet = { ...curve(13, at), accountRuns: [] };
    packet.points = [...old.points, packet.points.at(-1)];
    let confirm, read;
    if (scenario.mixed) {
      // Only A's secondary has an owner and a confirmed reset.
      packet = combined(withReset(curve(23, at - minute, A, "secondary")), packet);
      packet.points.sort((a, b) => Date.parse(a.observedAt) - Date.parse(b.observedAt));
      confirm = p.scopeChanged();
    } else {
      await p.live(new Error("offline"));
      read = p.read();
      confirm = p.live;
    }

    let received = at;
    if (scenario.loginFirst) {
      received = advance(minute);
      await confirm(B);
      // B may reuse the in-flight read or replace it.
      if (p.requests[1] !== p.requests.at(-1)) await answer(p.requests[1], new Error("superseded"));
    }
    const next = p.requests.length;
    await answer(p.requests.at(-1), packet);
    await read;
    if (!scenario.loginFirst) {
      assert.equal(p.last(), 13);
      advance(minute);
      await confirm(B);
    }

    const used = [10, 11, 12, 13];
    function check(page, step) {
      assert.deepEqual({ used: chart(page).used, resets: resets(page), received: page.state.quotaHistoryLastSuccess },
        { used, resets: [], received }, step);
      const { points, accountRuns, resetEvents } = page.state.quotaHistory;
      assert.ok(points.every(point => point.windowName === "primary"), step);
      assert.ok(!accountRuns?.length && !resetEvents?.length, step);
      const badge = page.node("#quota-history-badge");
      assert.doesNotMatch(badge.className, /\bofficial\b/, step);
      assert.doesNotMatch(badge.textContent, /当前官方/, step);
    }
    check(p, "B and history both present");
    for (const retry of p.requests.slice(next)) await answer(retry, new Error("offline"));
    check(p, "after any failed reread");
    advance(minute);
    await p.live(B, B);
    check(p, "second B notification");
    p.close();
    const kept = p.saved();
    assert.ok(kept && !kept.account);
    assert.deepEqual({ savedAt: kept.savedAt, points: kept.points.map(point => [point.windowName, point.usedPercent]) },
      { savedAt: iso(received), points: used.map(value => ["primary", value]) });
    check(await open("codex", B, B), "reopened");
  });
}

async function saveWindows(open, owner, packet) {
  const p = await open("codex", owner, owner);
  p.select();
  await answer(p.requests.at(-1), packet);
  p.flush();
  assert.equal(p.saved().account, owner);
  return p;
}

function checkUnsignedWindow(page, windowName, last, received, step) {
  assert.deepEqual({ windowName: page.node("#quota-history-window").value, last: page.last(),
    received: page.state.quotaHistoryLastSuccess, resets: resets(page) }, { windowName, last, received, resets: [] }, step);
  assert.ok(!page.state.quotaHistory.accountRuns?.some(run => run.windowName === windowName), step);
  const badge = page.node("#quota-history-badge");
  assert.doesNotMatch(badge.className, /\bofficial\b/, step);
  assert.doesNotMatch(badge.textContent, /当前官方/, step);
}

for (const order of ["direct switch", "B after restore", "B before restore"]) {
  test(`a saved anonymous primary outlives A's secondary on ${order}`, async () => {
    const { open, advance } = browser();
    const primary = { ...curve(12, start - 6 * minute), accountRuns: [] };
    const secondary = withReset(curve(23, start - 3 * minute, A, "secondary"));
    let p = await saveWindows(open, A, combined(primary, secondary));
    const initial = p.requests.at(-1), saved = p.saved();
    assert.ok(saved.points.some(point => point.windowName === "secondary" && point.usedPercent === 23));
    assert.deepEqual(saved.points.filter(point => point.windowName === "primary").map(point => point.usedPercent), [10, 11, 12]);
    function checkPrimary(page, step) {
      checkUnsignedWindow(page, "primary", 12, start, step);
      assert.deepEqual(chart(page), { used: [10, 11, 12], path: "MLL" }, step);
    }
    checkPrimary(p, "saved together");
    advance(4 * minute);
    if (order === "direct switch") {
      await p.live(B, B);
    } else {
      p.close();
      if (order === "B after restore") {
        p = await open("codex", null);
        checkPrimary(p, "restored before sign-in");
        await p.opened()(B, B);
      } else {
        p = await open("overview", B, B, { beforeIdle: true });
        p.select();
      }
    }

    function checkOnlyPrimary(page, step) {
      checkPrimary(page, step);
      const { points, accountRuns, resetEvents } = page.state.quotaHistory;
      assert.ok(points.every(point => point.windowName === "primary") && !accountRuns?.length && !resetEvents?.length, step);
    }
    checkOnlyPrimary(p, "B confirmed, no history reply");
    const rereads = p.requests.filter(request => request !== initial && request.path === initial.path);
    assert.ok(rereads.length, "reread the same range for B");
    for (const request of rereads) await answer(request, new Error("offline"));
    checkOnlyPrimary(p, "reread failed");
    p.close();
    assert.ok(p.saved() && !p.saved().account);
    checkOnlyPrimary(await open("codex", null), "reopened before another account check");
  });
}

for (const win of ["primary", "secondary"]) {
  test(`B's verified ${win} survives an older A run alongside new anonymous readings in the other window`, async () => {
    const { open, advance } = browser(), other = win === "primary" ? "secondary" : "primary";
    const olderA = () => withReset(curve(13, start - 8 * minute, A, win));
    const b = withReset(curve(33, start - 2 * minute, B, win));
    const p = await saveWindows(open, B, combined(olderA(), b));
    function checkB(page, step) {
      assert.deepEqual({ window: page.node("#quota-history-window").value, ...readings(page),
        received: page.state.quotaHistoryLastSuccess }, { window: win, used: [90, 32, 33], path: "MML",
        resets: b.accountRuns[0].resetTimes, received: start }, step);
      assert.ok(page.state.quotaHistory.accountRuns?.some(run => run.windowName === win && run.accountKey === B), step);
    }
    checkB(p, "verified B");
    assert.match(p.node("#quota-history-badge").className, /\bofficial\b/);
    const received = advance(6 * minute);
    await p.live(B, B);
    const read = p.read();
    const anonymous = { ...curve(22, received - 2 * minute, A, other), accountRuns: [] };
    await answer(p.requests.at(-1), combined(olderA(), anonymous));
    await read;
    checkB(p, "mixed reply");
    advance(minute);
    p.choose(other);
    checkUnsignedWindow(p, other, 22, received, "new anonymous window");
    assert.deepEqual(chart(p), { used: [20, 21, 22], path: "MLL" });
    p.choose(win);
    checkB(p, "selected again");
    p.close();
    const restored = await open("codex", B, B);
    checkB(restored, "reopened");
    restored.choose(other);
    checkUnsignedWindow(restored, other, 22, received, "reopened anonymous window");
  });
}

async function readSameRange(page, packet) {
  const index = page.requests.length, done = page.read();
  assert.equal(page.requests[index].path, page.requests[0].path);
  await answer(page.requests[index], packet);
  await done;
  assert.ifError(page.state.quotaHistoryError);
}

function checkVerifiedWindow(page, history, received, step) {
  const { windowName, accountKey, resetTimes } = history.accountRuns[0];
  assert.deepEqual({ windowName: page.node("#quota-history-window").value, last: page.last(),
    received: page.state.quotaHistoryLastSuccess, resets: resets(page) },
    { windowName, last: history.points.at(-1).usedPercent, received, resets: resetTimes }, step);
  assert.ok(page.state.quotaHistory.accountRuns.some(run =>
    run.windowName === windowName && run.accountKey === accountKey), step);
}

function checkRetainedPrimary(page, primary, step) {
  if (primary.accountRuns.length) checkVerifiedWindow(page, primary, start, step);
  else checkUnsignedWindow(page, "primary", primary.points.at(-1).usedPercent, start, step);
  assert.deepEqual(chart(page).used, primary.points.map(point => point.usedPercent), step);
}

for (const previous of ["anonymous", "B"]) {
  for (const overlap of [true, false]) {
    test(`B's secondary update ${overlap ? "withdraws" : "keeps"} the ${previous} primary when A owns ${overlap ? "those same" : "earlier"} polls`, async () => {
      const { open, advance } = browser(), p = await open("codex", B, B);
      const first = withReset(curve(33, start, B));
      if (previous === "anonymous") first.accountRuns = [];
      p.select();
      await answer(p.requests[0], first);
      p.flush();
      assert.equal(p.saved().account ?? null, previous === "B" ? B : null);
      checkRetainedPrimary(p, first, "initial primary");

      // Same series and values in both cases. In the control A's run ends before the held polls.
      const received = advance(6 * minute), a = withReset(curve(33, overlap ? start : start - 8 * minute, A));
      if (overlap) assert.deepEqual(a.points, first.points);
      const secondary = withReset(curve(43, received, B, "secondary"));
      await readSameRange(p, combined(a, secondary));
      const primaryValues = history => Array.from(history.points)
        .filter(point => point.windowName === "primary").map(point => point.usedPercent);
      const shown = primaryValues(p.state.quotaHistory);
      p.close();
      const saved = p.saved(), restored = await open("codex", B, B);
      assert.equal(saved.account, B);
      const expected = overlap ? [] : [90, 32, 33];
      assert.deepEqual({ shown, saved: primaryValues(saved), reopened: primaryValues(restored.state.quotaHistory) },
        { shown: expected, saved: expected, reopened: expected });
      function check(page, step) {
        if (!overlap) return checkRetainedPrimary(page, first, step);
        const { accountRuns, resetEvents } = page.state.quotaHistory;
        assert.ok([...accountRuns, ...resetEvents].every(row => row.windowName === "secondary"), step);
        checkVerifiedWindow(page, secondary, received, step);
        assert.deepEqual(chart(page).used, [90, 42, 43], step);
      }
      check(p, "after A is verified");
      check(restored, "reopened");
      if (!overlap) {
        restored.choose("secondary");
        checkVerifiedWindow(restored, secondary, received, "new B window");
      }
    });
  }
}

for (const owner of [A, B]) {
  for (const historyFirst of [true, false]) {
    test(`a restored anonymous primary survives a secondary-only reply ${historyFirst ? "before" : "after"} confirming ${owner === A ? "A" : "B"}`, async () => {
      const { open, advance } = browser(), primary = unsignedHistory();
      const seed = await seedHistory(open, primary);
      const p = await open("codex", null);
      checkRetainedPrimary(p, primary, "restored before sign-in");
      const received = advance(4 * minute), reply = p.opened();
      assert.equal(p.requests[0].path, seed.requests[0].path);
      const secondary = withReset(curve(43, received, owner, "secondary"));
      if (!historyFirst) await reply(owner, owner);
      await answer(p.requests[0], secondary);
      assert.ifError(p.state.quotaHistoryError);
      if (historyFirst) {
        checkRetainedPrimary(p, primary, "waiting for /live");
        advance(minute);
        await reply(owner, owner);
      }
      checkRetainedPrimary(p, primary, "both replies received");
      p.close();
      assert.equal(p.saved().account, owner);
      const restored = await open("codex", owner, owner);
      checkRetainedPrimary(restored, primary, "reopened");
      restored.choose("secondary");
      checkVerifiedWindow(restored, secondary, received, "reopened verified window");
    });
  }
}

for (const local of [true, false]) {
  test(`a secondary-only ${local ? "local" : "anonymous official"} reply keeps B's primary and reset`, async () => {
    const { open, advance } = browser(), primary = withReset(curve(33, start, B));
    const p = await saveWindows(open, B, primary);
    const received = advance(6 * minute), secondary = { ...curve(22, received, A, "secondary"), accountRuns: [] };
    if (local) for (const point of secondary.points) Object.assign(point, { source: "codex_jsonl", seriesKey: null });
    await readSameRange(p, secondary);
    checkRetainedPrimary(p, primary, "secondary updated");
    p.choose("secondary");
    checkUnsignedWindow(p, "secondary", 22, received, "new secondary");
    assert.deepEqual(chart(p).used, [20, 21, 22]);
    p.choose("primary");
    p.close();
    assert.equal(p.saved().account, B);
    const restored = await open("codex", B, B);
    checkRetainedPrimary(restored, primary, "reopened");
    restored.choose("secondary");
    checkUnsignedWindow(restored, "secondary", 22, received, "reopened secondary");
    const { source, seriesKey } = restored.state.quotaHistoryPlot.at(-1).source;
    assert.equal(source, local ? "codex_jsonl" : "codex_app_server_v2");
    if (local) assert.ok(!seriesKey);
  });
}

async function pageWithLateAAfterSavedB() {
  const { open, advance } = browser(), p = await open("codex", A);
  const a = curve(13);
  await readSameRange(p, a);
  p.flush();
  assert.equal(p.saved().account, A);

  const other = await open("codex", A), b = curve(33, advance(4 * minute), B);
  const late = p.read();
  await other.live(B);
  await answer(other.requests.at(-1), combined(a, b));
  other.close();
  assert.equal(p.saved().account, B);
  assert.deepEqual(p.saved().points.map(point => point.usedPercent), [31, 32, 33]);

  // Both timestamps are newer than the other tab's save, but only that tab has confirmed B.
  const received = advance(1000);
  await answer(p.requests.at(-1), { ...combined(a, b), generatedAt: iso(received), windowEnd: iso(received) });
  await late;
  assert.equal(p.state.quotaHistoryLastSuccess, received);
  assert.deepEqual(chart(p).used, [11, 12, 13]);
  return { open, advance, p, a, b };
}

test("a later A reply in a tab that never confirmed B is what the next page starts from, until B is confirmed there", async () => {
  const { open, p } = await pageWithLateAAfterSavedB();
  p.close();
  assert.equal(p.saved().account, A);
  const reopened = await open("codex", null);
  assert.deepEqual(chart(reopened).used, [11, 12, 13]);
  await reopened.live(B);
  assert.deepEqual(chart(reopened).used, []);
  assert.equal(p.saved(), null);
});

for (const success of [true, false]) {
  for (const notify of [false, true]) {
    test(`A → B → A restores both A runs when B's reread ${success ? "succeeds" : "fails"} ${notify ? "with" : "without"} a scope change before A returns`, async () => {
      const { open, advance, p, a, b } = await pageWithLateAAfterSavedB();
      advance(1000);
      const reread = p.requests.length;
      await p.live(B);
      assert.equal(p.state.quotaHistoryAccount, B);
      await answer(p.requests[reread], success ? combined(a, b) : new Error("offline"));
      assert.equal(p.state.quotaHistoryError, success ? null : "offline");
      assert.equal(p.last(), success ? 33 : undefined);

      const back = curve(17, advance(4 * minute), A), next = p.requests.length;
      const confirm = notify ? p.scopeChanged() : p.live;
      await confirm(A);
      assert.equal(p.state.quotaHistoryAccount, A);
      // A scope change can start a read that confirmation supersedes.
      if (p.requests[next] !== p.requests.at(-1)) await answer(p.requests[next], new Error("superseded"));
      await answer(p.requests.at(-1), combined(a, b, back));
      const expected = { used: [11, 12, 13, 15, 16, 17], path: "MLLMLL" };
      assert.deepEqual(chart(p), expected, "both A runs are visible before closing");
      p.close();

      const saved = p.saved(), reopened = await open("codex", null), waiting = chart(reopened);
      await reopened.live(A);
      assert.deepEqual({ savedForA: saved?.account === A, used: saved?.points.map(point => point.usedPercent),
        waiting, confirmed: chart(reopened) }, { savedForA: true, used: expected.used, waiting: expected, confirmed: expected });
    });
  }
}

// These logins are seconds apart. Give each /live its own matching poll in the shared series.
function loginSample(at, owner) {
  const live = overview(at, owner), lead = live.codex.quotaAssessment.lead;
  const packet = curve(lead.usedPercent, at, owner), observedAt = iso(at - 1000);
  lead.observedAt = lead.fetchedAt = observedAt;
  packet.points = [{ ...packet.points.at(-1), observedAt }];
  Object.assign(packet.accountRuns[0], { from: observedAt, through: observedAt });
  return { live, packet };
}

for (const savedB of [false, true]) {
  for (const order of ["first", "last", "after history", "newer"]) {
    const newerA = order === "newer", historyFirst = order === "after history";
    // Only a tab that had B's readings itself takes the copy of that login along when it changes to A.
    const kept = !savedB || order === "first";
    const effect = `${newerA ? "a newer A" : `an older A arriving ${order}`} ${kept ? "keeps" : "withdraws"}`;
    test(`/live login order: ${effect} the other tab's B (${savedB ? "with" : "without"} B saved by the old tab)`, async () => {
      const { open, advance } = browser(), p = await open("codex", null), a = curve(13);
      await p.opened()(A);
      await answer(p.requests[0], a);
      assert.equal(p.last(), 13);
      const b = curve(33, advance(4 * minute + 39000), B);
      await p.live(B);
      if (savedB) {
        await answer(p.requests.at(-1), combined(a, b));
        void p.read();
      }
      const pending = p.requests.at(-1);
      assert.equal(p.state.quotaHistoryAccount, B);
      assert.equal(p.state.quotaHistoryLoading, true);
      assert.equal(p.last(), savedB ? 33 : undefined);

      // Hiding stops further polls but leaves the outstanding /live and B history in flight.
      const first = loginSample(advance(15000), newerA ? B : A), deliver = p.beginLive();
      p.hide();
      assert.equal(p.saved()?.account ?? null, savedB ? B : null);
      if (order === "first") await deliver(first.live);
      const other = await open(historyFirst ? "overview" : "codex", null);
      if (historyFirst) await other.live(overview(Date.parse(first.live.generatedAt) - 7000, B));
      if (newerA) await other.opened()(first.live);
      const second = loginSample(advance(8000), newerA ? A : B);
      const confirmB = historyFirst && other.beginLive();
      if (historyFirst) other.select();
      else if (!newerA) await other.opened()(second.live);
      // B's history is generated and saved after both /live snapshots, even when A is newer.
      const independent = unsignedHistory("local", curve(23, start + 3 * minute, A, "secondary"));
      const received = advance(1000);
      await receiveHistory(other, received, a, independent, b, first.packet, second.packet);
      if (confirmB) await confirmB(second.live);
      other.choose("secondary");
      checkUnsignedWindow(other, "secondary", 23, received, "independent window before closing");
      other.choose("primary");
      other.close();
      const before = p.saved(), primary = history => Array.from(history?.points ?? [])
        .filter(point => point.windowName === "primary").map(point => point.usedPercent);
      assert.equal(before.account, B);
      assert.deepEqual(primary(before), [31, 32, 33, 33]);

      advance(1000);
      if (order !== "first") await deliver(newerA ? second.live : first.live);
      assert.equal(p.state.quotaHistoryAccount, A);
      assert.equal(p.state.overview.generatedAt > other.state.overview.generatedAt, newerA);
      const after = p.saved();
      await answer(pending, combined(a, independent, b));
      p.close();
      const saved = p.saved(), reopened = await open("codex", null);
      const drawn = () => reopened.state.quotaHistoryWindow === "primary"
        ? Array.from(reopened.state.quotaHistoryPlot, point => point.source.usedPercent) : [];
      const waiting = drawn();
      await reopened.live(B);
      const confirmed = drawn();
      reopened.choose("secondary");
      if (kept) checkUnsignedWindow(reopened, "secondary", 23, received, "independent window after B signs back in");
      const expected = kept ? [31, 32, 33, 33] : [];
      assert.deepEqual({ after: primary(after), saved: primary(saved), waiting, confirmed },
        { after: expected, saved: expected, waiting: expected, confirmed: expected });
      assert.deepEqual(saved, kept ? before : null);
    });
  }
}

// Only the inclusive part of this old series covered by the new run belongs to A.
// The reset in withReset needs both the first and the second poll.
function reassignedToA(history, first, last = first) {
  const points = history.points.slice(first, last + 1);
  const resetEvents = first === 0 && last >= 1 ? history.resetEvents : [];
  const run = { ...history.accountRuns[0], accountKey: A, from: points[0].observedAt,
    through: points.at(-1).observedAt, resetTimes: resetEvents.map(event => event.observedAt) };
  return { ...history, points, resetEvents, accountRuns: [run] };
}

async function receiveHistory(page, at, ...parts) {
  const packet = combined(...parts);
  packet.points.sort((a, b) => Date.parse(a.observedAt) - Date.parse(b.observedAt));
  const done = page.state.quotaHistoryLoading ? null : page.read();
  const request = page.requests.at(-1);
  assert.equal(request.path, "/api/v1/quota/history?days=1");
  await answer(request, { ...packet, generatedAt: iso(at), windowStart: iso(at - 86400000), windowEnd: iso(at), localBoundaries: [] });
  await done;
  assert.ifError(page.state.quotaHistoryError);
  assert.equal(page.state.quotaHistoryLoading, false);
}

function checkResetDisplay(page, times, step) {
  assert.deepEqual(resets(page), times, step);
  const count = page.node("#quota-history-summary").textContent.match(/(\d+) 次账户确认重置/);
  assert.equal(Number(count?.[1] ?? 0), times.length, step);
  assert.equal(!!page.node(".quota-reset-markers").innerHTML, !!times.length, step);
  assert.equal(!!page.node(".quota-reset-points").innerHTML, !!times.length, step);
}

function checkReassignedWindow(page, original, used, path, times, step) {
  const { windowName, seriesKey } = original.accountRuns[0];
  const runs = Array.from(page.state.quotaHistory.accountRuns ?? []).filter(run =>
    run.windowName === windowName && run.seriesKey === seriesKey && run.accountKey === B);
  // Check all old instants, including those no longer sampled in the saved chart.
  const owned = original.points.filter(point => runs.some(run => Date.parse(run.from) <= Date.parse(point.observedAt)
    && Date.parse(point.observedAt) <= Date.parse(run.through))).map(point => point.usedPercent);
  assert.equal(page.node("#quota-history-window").value, windowName, step);
  assert.equal(page.state.quotaHistoryLastSuccess, start, step);
  assert.deepEqual(chart(page), { used, path }, step);
  checkResetDisplay(page, times, step);
  assert.deepEqual({ owned, resetTimes: runs.flatMap(run => run.resetTimes ?? []) }, { owned: used, resetTimes: times }, step);
}

for (const [index, name, used, path] of [
  [0, "pre-reset poll", [32, 33], "ML"],
  [1, "reset poll", [90, 33], "MM"],
  [2, "later poll", [90, 32], "MM"],
]) {
  test(`reassigning B's ${name} to A preserves only the remaining ownership and valid resets`, async () => {
    const { open, advance } = browser(), p = await open("codex", B, B);
    const primary = withReset(curve(33, start, B));
    await receiveHistory(p, start, primary);
    checkVerifiedWindow(p, primary, start, "before reassignment");
    const at = advance(6 * minute), secondary = withReset(curve(43, at, B, "secondary"));
    await receiveHistory(p, at, reassignedToA(primary, index), secondary);
    const times = index === 2 ? [iso(start - 2 * minute)] : [];
    checkReassignedWindow(p, primary, used, path, times, "after reassignment");
    p.close();
    const restored = await open("codex", B, B);
    checkReassignedWindow(restored, primary, used, path, times, "reopened");
    restored.choose("secondary");
    checkVerifiedWindow(restored, secondary, at, "independent secondary");
  });
}

for (const reopen of [true, false]) {
  test(`A's reset leaves B's 43% intact when the secondary has ${reopen ? "only its last poll" : "all three polls"}`, async () => {
    const { open, advance } = browser(), seed = await open("codex", B, B);
    const secondary = withReset(curve(43, start, B, "secondary"));
    await receiveHistory(seed, start, curve(33, start, B), secondary);
    if (reopen) seed.close();
    const p = reopen ? await open("codex", B, B) : seed;
    const prior = p.state.quotaHistory;
    assert.deepEqual(Array.from(prior.points).filter(point => point.windowName === "secondary")
      .map(point => point.usedPercent), reopen ? [43] : [90, 42, 43]);
    assert.ok(prior.resetEvents.some(event => event.windowName === "secondary"));

    const at = advance(6 * minute), primary = withReset(curve(38, at, B));
    await receiveHistory(p, at, reassignedToA(secondary, 0, 1), primary);
    p.choose("secondary");
    checkReassignedWindow(p, secondary, [43], "M", [], "after reassignment");
    p.close();
    const restored = await open("codex", B, B);
    checkReassignedWindow(restored, secondary, [43], "M", [], "reopened");
    restored.choose("primary");
    checkVerifiedWindow(restored, primary, at, "new primary");
  });
}

for (const historyFirst of [true, false]) {
  test(`only the unclaimed 10% survives when A's partial run arrives ${historyFirst ? "before" : "after"} B is confirmed`, async () => {
    const { open, advance } = browser(), seed = await open("codex", A, A), primary = curve(12);
    await receiveHistory(seed, start, { ...primary, accountRuns: [] }, withReset(curve(23, start, A, "secondary")));
    seed.close();
    assert.equal(seed.saved().account, A);

    const p = await open("codex", null), at = advance(6 * minute), confirm = p.opened();
    const secondary = withReset(curve(43, at, B, "secondary"));
    if (!historyFirst) await confirm(B, B);
    await receiveHistory(p, at, reassignedToA(primary, 1, 2), secondary);
    if (historyFirst) await confirm(B, B);
    assert.equal(p.state.quotaHistoryAccount, B);
    assert.equal(p.state.quotaHistoryLoading, false);
    function check(page, step) {
      checkUnsignedWindow(page, "primary", 10, start, step);
      assert.deepEqual(chart(page).used, [10], step);
    }
    check(p, "both replies received");
    p.close();
    const saved = p.saved();
    assert.equal(saved.account, B);
    assert.deepEqual(saved.points.filter(point => point.windowName === "primary").map(point => point.usedPercent), [10]);
    const restored = await open("codex", B, B);
    check(restored, "reopened");
    restored.choose("secondary");
    checkVerifiedWindow(restored, secondary, at, "B's secondary");
  });
}

for (const written of [false, true]) {
  test(`withdrawing B's primary preserves the secondary ${written ? "after" : "before"} the first save`, async () => {
    const { open, advance } = browser(), p = await open("codex", B, B);
    const primary = withReset(curve(33, start, B)), secondary = withReset(curve(43, start, B, "secondary"));
    await receiveHistory(p, start, primary, secondary);
    if (written) p.flush();
    assert.equal(!!p.saved(), written);
    await receiveHistory(p, advance(6 * minute), reassignedToA(primary, 0, 2));
    function check(page, step) {
      checkVerifiedWindow(page, secondary, start, step);
      checkResetDisplay(page, secondary.accountRuns[0].resetTimes, step);
      assert.ok(page.state.quotaHistory.points.every(point => point.windowName === "secondary"), step);
    }
    check(p, "only primary withdrawn");
    assert.deepEqual(chart(p).used, [90, 42, 43]);
    p.close();
    check(await open("codex", B, B), "reopened");
  });
}

for (const removeAll of [false, true]) {
  test(`a correction dates the saved slice by its newest remaining ${removeAll ? "secondary" : "primary"} window`, async () => {
    const { open, advance } = browser(), p = await open("codex", B, B);
    const side = curve(53, start, B, "secondary");
    await receiveHistory(p, start, side);
    const first = advance(4 * minute), primary = curve(13, first, B);
    await receiveHistory(p, first, primary);
    p.choose("primary");
    p.flush();
    assert.equal(p.saved().savedAt, iso(first));
    const recent = advance(4 * minute), more = withReset(curve(33, recent, B));
    await receiveHistory(p, recent, primary, more);
    const cut = removeAll ? [reassignedToA(primary, 0, 2), reassignedToA(more, 0, 2)] : [reassignedToA(more, 2)];
    await receiveHistory(p, advance(minute), ...cut);
    p.close();
    const restored = await open("codex", B, B);
    assert.equal(p.saved().savedAt, iso(removeAll ? start : recent));
    assert.equal(restored.state.quotaHistoryLastSuccess, removeAll ? start : recent);
    assert.deepEqual(chart(restored).used, removeAll ? [51, 52, 53] : [11, 12, 13, 90, 32]);
    assert.deepEqual(resets(restored), removeAll ? [] : more.accountRuns[0].resetTimes);
  });
}

test("a secondary-only reply leaves legacy primary rows at their original time and unverified", async () => {
  const { open, advance, a } = legacyRowsUnderB(), p = await open("codex", B, B);
  function check(page, step) {
    assert.equal(page.node("#quota-history-window").value, "primary", step);
    assert.equal(page.state.quotaHistoryLastSuccess, start, step);
    assert.deepEqual(chart(page), { used: [90, 13, 14], path: "MML" }, step);
    assert.deepEqual(resets(page), a.accountRuns[0].resetTimes, step);
    const legend = page.node(".quota-reset-legend").nextSibling = {};
    for (const i of [0, 1]) {
      page.state.quotaHistoryHover = page.state.quotaHistoryPlot[i];
      page.choose("primary");
      const tip = page.node("#quota-history-tooltip").innerHTML;
      assert.match(tip, /账户未核实/, step);
      assert.doesNotMatch(tip, /确认重置/, step);
      if (i === 1) assert.match(tip, /90% → 13%/, step);
    }
    for (const label of [legend.textContent, page.node("#quota-history-summary").textContent,
      page.node("#quota-history-meta").textContent, page.node(".quota-reset-markers").innerHTML,
      page.node(".quota-reset-points").innerHTML]) {
      assert.match(label, /重置记录（账户未核实）/, step);
      assert.doesNotMatch(label, /账户确认重置/, step);
    }
    const badge = page.node("#quota-history-badge");
    assert.match(badge.textContent, /未核实|正在确认账户/, step);
    assert.doesNotMatch(badge.className, /\bofficial\b/, step);
  }
  check(p, "legacy primary");
  const at = advance(2 * minute), secondary = withReset(curve(43, at, B, "secondary"));
  await receiveHistory(p, at, secondary);
  check(p, "only secondary updated");
  p.close();
  const restored = await open("codex", B, B);
  check(restored, "reopened");
  restored.choose("secondary");
  checkVerifiedWindow(restored, secondary, at, "verified secondary");
  checkResetDisplay(restored, secondary.accountRuns[0].resetTimes, "verified secondary");
  assert.equal(restored.node(".quota-reset-legend").nextSibling.textContent, "账户确认重置");
});

test("the unverified primary keeps its time and status while a new range loads and fails", async () => {
  const { open, advance } = legacyRowsUnderB(), p = await open("codex", B, B);
  const at = advance(2 * minute);
  await receiveHistory(p, at, curve(43, at, B, "secondary"));
  p.state.quotaHistoryRangeKey = "7";
  const reading = p.read();
  const check = () => {
    const label = p.node("#quota-history-badge").textContent;
    assert.match(label, /显示上一范围/);
    assert.match(label, /账户未核实/);
    assert.ok(label.includes(new Date(start).toLocaleTimeString("zh-CN")));
    assert.deepEqual(chart(p).used, [90, 13, 14]);
  };
  check();
  await answer(p.requests.at(-1), new Error("offline"));
  await reading;
  check();
});

test("an ambiguous legacy reset keeps its time without claiming there were no later records", async () => {
  const a = withReset(curve(14)), {accountRuns, points, ...value} = a;
  points.unshift({ ...points[0], observedAt: iso(start - 8 * minute), usedPercent: 80, remainingPercent: 20 });
  const saved = { savedAt: iso(start), requestKey: "range:1:1", account: B,
    value: { ...value, points: { rows: points.map(point => [point]) } } };
  const { open, advance } = browser(new Map([["tokenscope-dashboard-last-good-v2:quotaHistory", JSON.stringify(saved)]]));
  const p = await open("codex", B, B);
  const at = advance(minute), stamp = new Date(start - 2 * minute).toLocaleTimeString("zh-CN",
    { hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
  await receiveHistory(p, at, reassignedToA(a, 1), withReset(curve(43, at, B, "secondary")));
  function check(page) {
    assert.deepEqual(chart(page).used, [80, 13, 14]);
    assert.deepEqual(resets(page), []);
    for (const selector of ["#quota-history-summary", "#quota-history-meta"]) {
      const label = page.node(selector).textContent;
      assert.match(label, /1 条重置记录归属待核实/);
      assert.ok(label.includes(stamp), label);
      assert.doesNotMatch(label, /0 次重置记录/);
    }
    for (const index of [0, 1]) {
      page.state.quotaHistoryHover = page.state.quotaHistoryPlot[index];
      page.choose("primary");
      const label = page.node("#quota-history-tooltip").innerHTML;
      assert.match(label, /归属待核实/);
      assert.ok(label.includes(stamp), label);
      if (!index) assert.doesNotMatch(label, /其后未见重置记录/);
    }
  }
  check(p);
  p.close();
  check(await open("codex", B, B));
});

test("a reset with an ambiguous old high reading is reported separately from verified resets", async () => {
  const {open, advance} = browser(), p = await open("codex", B, B);
  const old = withReset(curve(33, start, B));
  await receiveHistory(p, start, old);
  await receiveHistory(p, advance(minute), reassignedToA(old, 0));
  const check = page => {
    checkResetDisplay(page, [], "no verified reset");
    assert.match(page.node("#quota-history-summary").textContent, /1 条重置记录归属待核实/);
    assert.match(page.node("#quota-history-meta").textContent, /1 条重置记录归属待核实/);
    page.state.quotaHistoryHover = page.state.quotaHistoryPlot[0];
    page.choose("primary");
    assert.match(page.node("#quota-history-tooltip").innerHTML, /归属待核实/);
  };
  check(p);
  p.close();
  check(await open("codex", B, B));
});

function windowValues(history, name) {
  return Array.from(history?.points ?? []).filter(point => point.windowName === name).map(point => point.usedPercent);
}

async function failAnyHistoryRetry(page) {
  if (page.state.quotaHistoryLoading) await answer(page.requests.at(-1), new Error("offline"));
  assert.equal(page.state.quotaHistoryLoading, false);
}

function checkUnclaimedPoll(page, used, step) {
  // A withdrawal can clear the model but leave the previous line and reset on screen.
  assert.deepEqual(chart(page), { used: [used], path: "M" }, step);
  checkUnsignedWindow(page, "primary", used, start, step);
  checkResetDisplay(page, [], step);
  assert.deepEqual(windowValues(page.state.quotaHistory, "primary"), [used], step);
}

test("the unclaimed 10% stays visible when only A's correction precedes B's first confirmation", async () => {
  const { open, advance } = browser(), seed = await open("codex", B, B), primary = curve(12);
  await receiveHistory(seed, start, unsignedHistory("anonymous", primary));
  seed.close();
  const p = await open("codex", null), confirm = p.opened();
  await receiveHistory(p, advance(6 * minute), reassignedToA(primary, 1, 2));
  advance(minute);
  await confirm(B, B);
  checkUnclaimedPoll(p, 10, "B confirmed");
  await failAnyHistoryRetry(p);
  checkUnclaimedPoll(p, 10, "after any failed reread");
  p.close();
  checkUnclaimedPoll(await open("codex", B, B), 10, "reopened");
});

for (const written of [false, true]) {
  for (const mixed of [false, true]) {
    test(`B's return keeps only 12% of the ${written ? "saved" : "pending"} anonymous primary ${mixed ? "with" : "without"} a new secondary`, async () => {
      const { open, advance } = browser(), p = await open("codex", B, B), primary = withReset(curve(12));
      await receiveHistory(p, start, unsignedHistory("anonymous", primary));
      assert.deepEqual(chart(p).used, [90, 11, 12]);
      if (written) p.flush();
      assert.equal(!!p.saved(), written);
      await p.live(null);
      const at = advance(6 * minute), secondary = withReset(curve(43, at, B, "secondary"));
      await receiveHistory(p, at, reassignedToA(primary, 0, 1), ...(mixed ? [secondary] : []));
      advance(minute);
      await p.live(B, B);
      await failAnyHistoryRetry(p);
      checkUnclaimedPoll(p, 12, "B returned");
      advance(minute);
      await p.live(B, B);
      checkUnclaimedPoll(p, 12, "B confirmed again");
      p.close();
      assert.deepEqual(windowValues(p.saved(), "primary"), [12]);
      const restored = await open("codex", B, B);
      checkUnclaimedPoll(restored, 12, "reopened");
      if (mixed) {
        restored.choose("secondary");
        checkVerifiedWindow(restored, secondary, at, "new secondary");
        checkResetDisplay(restored, secondary.accountRuns[0].resetTimes, "new secondary");
      }
    });
  }
}

test("a local secondary arriving before B's confirmation preserves the unverified legacy primary", async () => {
  const { open, advance, a } = legacyRowsUnderB(), p = await open("codex", null);
  const confirm = p.opened(), at = advance(2 * minute);
  await receiveHistory(p, at, unsignedHistory("local", curve(43, at, B, "secondary")));
  advance(minute);
  await confirm(B, B);
  await failAnyHistoryRetry(p);
  function check(page, step) {
    assert.deepEqual(readings(page), { used: [90, 13, 14], path: "MML", resets: [a.resetEvents[0].observedAt] }, step);
    assert.equal(page.node("#quota-history-window").value, "primary", step);
    assert.equal(page.state.quotaHistoryLastSuccess, start, step);
    const badge = page.node("#quota-history-badge");
    assert.match(badge.textContent, /未核实|正在确认账户/, step);
    assert.doesNotMatch(badge.className, /\bofficial\b/, step);
  }
  check(p, "B confirmed");
  p.close();
  const restored = await open("codex", B, B);
  check(restored, "reopened");
  restored.choose("secondary");
  checkUnsignedWindow(restored, "secondary", 43, at, "reopened local secondary");
  assert.equal(restored.state.quotaHistoryPlot.at(-1).source.source, "codex_jsonl");
});

test("a manually selected secondary survives closing after a login gap and withdrawal of B's primary", async () => {
  const { open, advance } = browser(), p = await open("codex", B, B);
  const primary = withReset(curve(33, start, B)), secondary = withReset(curve(43, start, B, "secondary"));
  await receiveHistory(p, start, primary, secondary);
  p.choose("secondary");
  assert.equal(p.saved(), null);
  await p.live(null);
  await receiveHistory(p, advance(6 * minute), reassignedToA(primary, 0, 2));
  advance(minute);
  await p.live(B, B);
  await failAnyHistoryRetry(p);
  function check(page, step) {
    checkVerifiedWindow(page, secondary, start, step);
    assert.deepEqual(chart(page), { used: [90, 42, 43], path: "MML" }, step);
    checkResetDisplay(page, secondary.accountRuns[0].resetTimes, step);
    assert.deepEqual(windowValues(page.state.quotaHistory, "primary"), [], step);
  }
  check(p, "before close");
  p.close();
  check(await open("codex", B, B), "reopened");
});

for (const [index, reopen] of [[0, false], [0, true], [2, false]]) {
  const tail = index === 2;
  test(`a compact secondary loses only its ${tail ? "last" : "pre-reset"} poll when reassigned ${reopen ? "after reopening" : "on the saving page"}`, async () => {
    const { open, advance } = browser(), seed = await open("codex", B, B);
    const secondary = withReset(curve(43, start, B, "secondary"));
    await receiveHistory(seed, start, curve(33, start, B), secondary);
    if (reopen) seed.close();
    else seed.flush();
    assert.deepEqual(windowValues(seed.saved(), "secondary"), [43]);
    const p = reopen ? await open("codex", B, B) : seed;
    assert.deepEqual(windowValues(p.state.quotaHistory, "secondary"), reopen ? [43] : [90, 42, 43]);
    await receiveHistory(p, advance(6 * minute), reassignedToA(secondary, index));
    const full = tail ? { used: [90, 42], path: "MM" } : { used: [42, 43], path: "ML" };
    const compact = { used: [full.used.at(-1)], path: "M" };
    const times = tail ? secondary.accountRuns[0].resetTimes : [];
    function check(page, expected, step) {
      page.choose("secondary");
      assert.equal(page.node("#quota-history-window").value, "secondary", step);
      assert.deepEqual(chart(page), expected, step);
      assert.equal(page.state.quotaHistoryLastSuccess, start, step);
      checkResetDisplay(page, times, step);
      const runs = Array.from(page.state.quotaHistory.accountRuns).filter(run => run.windowName === "secondary");
      assert.ok(runs.length && runs.every(run => run.accountKey === B), step);
      assert.deepEqual(runs.flatMap(run => run.resetTimes ?? []), times, step);
    }
    check(p, reopen ? compact : full, "after reassignment");
    p.close();
    const saved = windowValues(p.saved(), "secondary");
    check(await open("codex", B, B), saved.length === 1 ? compact : full, "reopened");
  });
}

test("a switch to A immediately rereads official history after a local reply with another read in flight", async () => {
  const { p, advance } = await localSecondaryBeforeLogin(false);
  advance(minute);
  const reading = p.read(), pending = p.requests.at(-1), count = p.requests.length;
  await p.live(A, A);
  assert.equal(p.requests.length, count + 1, "request A's history as soon as login is confirmed");
  assert.equal(p.requests.at(-1).path, pending.path);
  assert.deepEqual(windowValues(p.state.quotaHistory, "primary"), [], "B is withdrawn");
  await answer(pending, new Error("superseded"));
  await reading;
  const at = advance(1000), own = curve(17, at, A);
  await answer(p.requests.at(-1), own);
  assert.deepEqual(windowValues(p.state.quotaHistory, "primary"), [15, 16, 17]);
  if (p.state.quotaHistoryWindow !== "primary") p.choose("primary");
  checkVerifiedWindow(p, own, at, "A's official curve");
});

test("when /live recovers before history, the badge still dates the last good curve", async () => {
  const { open, advance } = browser(), p = await open("codex", B, B);
  await receiveHistory(p, start, curve(33, start, B));
  advance(minute);
  await p.live(new Error("offline"));
  const reading = p.read();
  await failAnyHistoryRetry(p);
  await reading;
  advance(30 * minute);
  await p.live(B, B);
  assert.deepEqual(chart(p).used, [31, 32, 33]);
  assert.equal(p.state.quotaHistoryLastSuccess, start);
  const badge = p.node("#quota-history-badge");
  assert.ok(badge.textContent.includes(new Date(start).toLocaleTimeString("zh-CN")), badge.textContent);
  assert.doesNotMatch(badge.className, /\bofficial\b/);
});

for (const gap of [null, new Error("offline")]) {
  test(`B's return clears A's cold preview when /live ${gap ? "fails" : "omits the lead"} before the first history arrives`, async () => {
    const { open, advance } = browser(), p = await open("codex", null), reply = p.opened();
    const early = p.requests[0];
    advance(1000);
    await reply(B, B);
    advance(15000);
    await p.live(gap);
    await answer(early, withReset(curve(13)));
    advance(15000);
    await p.live(B, B);
    assert.deepEqual(chart(p), { used: [], path: "" });
    checkResetDisplay(p, [], "no reset from A");
    assert.ok(!p.state.quotaHistory?.accountRuns?.some(run => run.accountKey === A));
    p.close();
    assert.deepEqual(windowValues(p.saved(), "primary"), []);
  });
}

// The scope notification starts both requests. B is confirmed before the history read can help.
async function checkScopeRecovery(open, advance, p, check) {
  advance(1000);
  const confirm = p.scopeChanged();
  advance(1000);
  await confirm(B, B);
  check(p, "B confirmed");
  await failAnyHistoryRetry(p);
  check(p, "after any failed reread");
  p.close();
  const restored = await open("codex", B, B);
  check(restored, "reopened");
  return restored;
}

for (const written of [false, true]) {
  for (const mixed of [false, true]) {
    test(`a scope change keeps the unclaimed 12% of a ${written ? "saved" : "pending"} primary ${mixed ? "with" : "without"} a new B secondary`, async () => {
      const { open, advance } = browser(), primary = withReset(curve(12));
      let p = await open("codex", B, B);
      await receiveHistory(p, start, unsignedHistory("anonymous", primary));
      if (written) p.close();
      advance(5 * minute);
      if (written) p = await open("codex", B, B);
      assert.equal(!!p.saved(), written);
      advance(15000);
      await p.live(null);
      const at = advance(1000), secondary = withReset(curve(43, at, B, "secondary"));
      await receiveHistory(p, at, reassignedToA(primary, 0, 1), ...(mixed ? [secondary] : []));
      const restored = await checkScopeRecovery(open, advance, p, (page, step) => checkUnclaimedPoll(page, 12, step));
      if (mixed) {
        assert.equal(windowValues(restored.state.quotaHistory, "secondary").at(-1), 43);
        restored.choose("secondary");
        checkVerifiedWindow(restored, secondary, at, "B's new secondary");
      }
    });
  }
}

async function localSecondaryBeforeLogin(legacy) {
  const { open, advance, a } = legacy ? legacyRowsUnderB() : browser();
  const primary = a ?? withReset(curve(33, start, B));
  if (!legacy) {
    const seed = await open("codex", B, B);
    await receiveHistory(seed, start, primary);
    seed.close();
    advance(4 * minute);
  }
  const p = await open("codex", null);
  const expected = { used: windowValues(primary, "primary"), path: "MML", resets: primary.accountRuns[0].resetTimes };
  assert.deepEqual(readings(p), expected, "restored primary");
  await p.opened()(new Error("offline"));
  const at = advance(1000);
  await receiveHistory(p, at, unsignedHistory("local", curve(43, at, B, "secondary")));
  return { open, advance, p, at, expected };
}

for (const legacy of [false, true]) {
  test(`a scope change keeps the ${legacy ? "legacy" : "verified"} primary alongside a local secondary when B returns`, async () => {
    const { open, advance, p, at, expected } = await localSecondaryBeforeLogin(legacy);
    const restored = await checkScopeRecovery(open, advance, p, (page, step) => {
      assert.deepEqual(readings(page), expected, step);
      assert.equal(page.state.quotaHistoryLastSuccess, start, step);
      assert.equal(windowValues(page.state.quotaHistory, "secondary").at(-1), 43, step);
    });
    restored.choose("secondary");
    checkUnsignedWindow(restored, "secondary", 43, at, "local secondary");
  });
}

test("hiding during a preview preserves the pending anonymous curve for close", async () => {
  const { open, advance } = browser(), p = await open("codex", B, B), primary = unsignedHistory("anonymous");
  await receiveHistory(p, start, primary);
  advance(minute);
  await p.live(null);
  await receiveHistory(p, advance(1000), curve(17, start - 8 * minute, A));
  advance(15000);
  const confirm = p.beginLive();
  p.hide();
  await confirm(B, B);
  checkRetainedPrimary(p, primary, "B confirmed while hidden");
  p.close();
  assert.deepEqual(windowValues(p.saved(), "primary"), [10, 11, 12]);
  checkRetainedPrimary(await open("codex", B, B), primary, "reopened");
});

for (const last of ["failed", "omitted", "hidden-first"]) {
  test(`an older A cannot withdraw a later B confirmation on close (${last})`, async () => {
    const { open, advance } = browser(), old = await open("overview", B), other = await open("overview", B);
    const a = loginSample(advance(10000), A), deliverA = old.beginLive();
    old.hide();
    const b = loginSample(advance(5000), B), deliverB = other.beginLive();
    other.select();
    // History includes both polls but arrives before the second confirmation of B.
    await receiveHistory(other, advance(1000), curve(33, start, B), a.packet, b.packet);
    if (last === "hidden-first") other.hide();
    await deliverB(b.live);
    if (last !== "hidden-first") {
      advance(15000);
      await other.live(last === "failed" ? new Error("offline") : null);
    }
    other.close();
    const expected = [31, 32, 33, 33];
    assert.deepEqual(windowValues(old.saved(), "primary"), expected);
    await deliverA(a.live);
    assert.equal(old.state.quotaHistoryAccount, A);
    old.close();
    assert.deepEqual(windowValues(old.saved(), "primary"), expected);
    assert.deepEqual(chart(await open("codex", B)).used, expected);
  });
}

for (const invalid of [false, true]) {
  test(`the collapsed quota summary states the ${invalid ? "date error" : "failed read"} while keeping the old curve`, async () => {
    const { open, advance } = browser(), p = await open("codex", B);
    await receiveHistory(p, start, curve(33, start, B));
    advance(2 * minute);
    const previous = chart(p);
    if (invalid) Object.assign(p.state, { quotaHistoryRangeKey: "custom",
      quotaHistoryCustomFrom: "2026-12-23", quotaHistoryCustomTo: "2026-12-21" });
    else p.state.quotaHistoryRangeKey = "7";
    const read = p.read();
    if (!invalid) await answer(p.requests.at(-1), new Error("offline"));
    await read;
    assert.deepEqual(chart(p), previous);
    assert.equal(p.state.quotaHistoryLastSuccess, start);
    const summary = p.node("#quota-history-summary").textContent;
    assert.match(summary, invalid ? /开始日期必须早于或等于结束日期/ : /读取失败/);
    const badge = p.node("#quota-history-badge").textContent;
    assert.match(badge, /显示上一范围/);
    assert.ok(badge.includes(new Date(start).toLocaleTimeString("zh-CN")), badge);
    assert.match(p.node("#quota-history-meta").textContent, invalid ? /开始日期必须早于或等于结束日期/ : /offline/);
  });
}

test("a legacy readout presents the earliest later reset even when two unverified records arrive out of order", async () => {
  const original = withReset(curve(14, start, B));
  const { accountRuns, ...old } = original;
  const cycles = [600, 300, 0].map(offset => withReset(curve(14, start - offset * minute, B)));
  const points = cycles.flatMap(part => [
    { ...part.points[0], observedAt: iso(Date.parse(part.generatedAt) - 8 * minute), usedPercent: 80, remainingPercent: 20 },
    ...part.points,
  ]);
  const resetEvents = cycles.flatMap(part => part.resetEvents);
  const row = { savedAt: iso(start), requestKey: "range:1:1", account: B,
    value: { ...old, resetEvents, points: { rows: points.map(point => [point]) } } };
  const { open, advance } = browser(new Map([["tokenscope-dashboard-last-good-v2:quotaHistory", JSON.stringify(row)]]));
  const p = await open("codex", B, B);
  for (const index of [5, 1]) {
    const at = advance(minute);
    await receiveHistory(p, at, reassignedToA({ ...original, points, resetEvents }, index), curve(43, at, B, "secondary"));
  }
  const clock = index => new Date(resetEvents[index].observedAt).toLocaleTimeString("zh-CN",
    { hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
  function check(page) {
    assert.deepEqual(resets(page), [resetEvents[2].observedAt]);
    const read = index => {
      page.state.quotaHistoryHover = page.state.quotaHistoryPlot[index];
      page.choose("primary");
      return page.node("#quota-history-tooltip").innerHTML;
    };
    for (const [index, next] of [[0, 0], [1, 1], [3, 1]]) {
      const label = read(index);
      assert.match(label, /归属待核实/);
      assert.ok(label.includes(clock(next)), label);
      assert.ok(!label.includes(clock(2)), label);
    }
    const mixed = read(4);
    assert.match(mixed, /归属待核实/);
    assert.match(mixed, /下一条重置记录/);
    assert.ok(mixed.includes(clock(2)), mixed);
  }
  check(p);
  p.close();
  check(await open("codex", B, B));
});

test("a disputed reset in a legacy saved curve is counted once before the next refresh of its window", async () => {
  const side = curve(2, start, B, "secondary");
  const { windowName, seriesKey, observedAt } = side.points[0];
  const mark = { windowName, seriesKey, observedAt };
  const saved = { savedAt: iso(start), requestKey: "range:1:1", account: B,
    value: { ...side, points: { rows: side.points.map(p => [p]) },
      unverifiedResets: [mark, mark, { ...mark, observedAt: observedAt.replace("Z", "+00:00") }, mark] } };
  const { open, advance } = browser(new Map([["tokenscope-dashboard-last-good-v2:quotaHistory", JSON.stringify(saved)]]));
  const check = page => {
    page.choose("secondary");
    assert.deepEqual(chart(page).used, [0, 1, 2]);
    assert.equal(page.state.quotaHistoryLastSuccess, start);
    assert.deepEqual(resets(page), []);
    assert.equal(page.state.quotaHistoryBoundaries.unverified.length, 1);
    assert.match(page.node("#quota-history-summary").textContent, /1 条重置记录归属待核实/);
  };
  const p = await open("codex", B, B);
  check(p);
  const at = advance(minute);
  await receiveHistory(p, at, curve(33, at, B));
  check(p);
  p.close();
  check(await open("codex", B, B));
});

test("a sampled reset that loses confirmation does not claim the preceding time was missing", async () => {
  const data = new Map([["tokenscope-dashboard-view-v1",
    JSON.stringify({ quotaHistoryRangeKey: "90", quotaHistoryRangeExplicit: true })]]);
  const { open, advance } = browser(data), p = await open("codex", B, B);
  const at = offset => iso(start + offset * minute);
  const side = curve(0, start, A, "secondary"), series = side.accountRuns[0];
  const poll = offset => ({ ...side.points.at(-1), observedAt: at(offset) });
  const edge = offset => ({ ...series, from: at(offset), through: at(offset) });
  const reset = { windowName: "secondary", seriesKey: series.seriesKey, beforeObservedAt: at(-25),
    observedAt: at(-23), beforeUsedPercent: 80, afterUsedPercent: 0 };
  const own = { ...series, from: at(-25), through: at(-3), accountKey: B,
    resetTimes: [reset.observedAt], additionalResets: [reset] };
  // Sampling returned neither of B's original readings. Later evidence
  // disputes the confirming poll, while the low point still belongs to B.
  const read = async (when, runs) => {
    const packet = combined({ ...side, points: [poll(-26), poll(-2)], accountRuns: runs }, curve(12, when, B));
    const ready = p.read();
    assert.equal(p.requests.at(-1).path, "/api/v1/quota/history?days=90");
    await answer(p.requests.at(-1), { ...packet, windowStart: iso(when - 90 * 86400000), localBoundaries: [] });
    await ready;
    assert.ifError(p.state.quotaHistoryError);
  };
  await read(start, [edge(-26), own, edge(-2)]);
  p.choose("secondary");
  assert.deepEqual(resets(p), [reset.observedAt]);
  await read(advance(minute), [edge(-26), edge(-2)]);
  function check(page) {
    page.choose("secondary");
    assert.deepEqual(chart(page).used, [0]);
    assert.deepEqual(resets(page), []);
    assert.equal(page.state.quotaHistoryLastSuccess, start);
    page.state.quotaHistoryHover = page.state.quotaHistoryPlot[0];
    page.choose("secondary");
    const text = page.node("#quota-history-tooltip").innerHTML;
    assert.match(text, /归属待核实/);
    assert.doesNotMatch(text, /缺少前一笔|检出账户确认重置/);
  }
  check(p);
  p.close();
  check(await open("codex", B, B));
});

test("offline corrections also withdraw the older saved copy when an anonymous update is still pending", async () => {
  const { open, advance } = browser(), seed = await open("codex", B), old = curve(12, start - 5 * minute);
  await receiveHistory(seed, start, unsignedHistory("anonymous", old));
  seed.close();
  const p = await open("codex", B), tail = curve(13, start - 4 * minute).points.at(-1);
  const update = { ...old, points: [...old.points, tail],
    accountRuns: [{ ...old.accountRuns[0], through: tail.observedAt }] };
  await receiveHistory(p, advance(minute), unsignedHistory("anonymous", update));
  assert.deepEqual(chart(p).used, [10, 11, 12, 13]);
  assert.deepEqual(windowValues(p.saved(), "primary"), [10, 11, 12]);
  await p.live(new Error("offline"));
  const at = advance(minute);
  await receiveHistory(p, at, update, loginSample(at, B).packet);
  p.close();
  const back = await open("codex", B);
  assert.equal(back.saved(), null);
  assert.equal(back.last(), undefined);
});

test("a login recovery after two previews keeps the earlier ownership correction and original receipt", async () => {
  const { open, advance } = browser(), p = await open("codex", B);
  const old = curve(12, start - 5 * minute);
  await receiveHistory(p, start, unsignedHistory("anonymous", old));
  await p.live(new Error("offline"));
  await receiveHistory(p, advance(minute), reassignedToA(old, 0));
  const at = advance(minute);
  await receiveHistory(p, at, loginSample(at, A).packet);
  await p.live(B);
  assert.deepEqual(chart(p).used, [11, 12]);
  p.close();
  const back = await open("codex", B);
  assert.deepEqual(chart(back).used, [11, 12]);
  assert.equal(back.state.quotaHistoryLastSuccess, start);
  assert.ok(!back.saved().account);
});

test("retrying the same quota history keeps its failure detail until the result arrives", async () => {
  const { open, advance } = browser(), p = await open("codex", B, B);
  await receiveHistory(p, start, curve(33, start, B));
  const read = p.read();
  await answer(p.requests.at(-1), new Error("503 Service Unavailable"));
  await read;
  const meta = () => p.node("#quota-history-meta").textContent;
  const failed = meta();
  assert.match(failed, /503 Service Unavailable/);
  const retry = p.read();
  assert.ok(p.state.quotaHistoryLoading);
  assert.equal(meta(), failed);
  assert.equal(p.state.quotaHistoryLastSuccess, start);
  await answer(p.requests.at(-1), curve(36, advance(minute), B));
  await retry;
  assert.doesNotMatch(meta(), /503|失败/);
  assert.equal(p.last(), 36);

  const next = p.read();
  await answer(p.requests.at(-1), new Error("offline"));
  await next;
  p.state.quotaHistoryRangeKey = "7";
  const changed = p.read();
  assert.doesNotMatch(meta(), /offline/);
  assert.match(meta(), /上一范围/);
  await answer(p.requests.at(-1), curve(42, advance(minute), B));
  await changed;
  assert.equal(p.last(), 42);
});

test("an invalid date cancels a pending range change before its late reply can displace the chart", async () => {
  const { open, advance } = browser(), p = await open("codex", B, B);
  await receiveHistory(p, start, curve(33, start, B));
  const original = chart(p);
  p.state.quotaHistoryRangeKey = "7";
  const read = p.read(), request = p.requests.at(-1);
  Object.assign(p.state, { quotaHistoryRangeKey: "custom",
    quotaHistoryCustomFrom: "2026-12-24", quotaHistoryCustomTo: "2026-12-21" });
  await p.read();
  await answer(request, curve(61, advance(minute), B));
  await read;
  assert.deepEqual(chart(p), original);
  assert.equal(p.state.quotaHistoryLastSuccess, start);
  assert.match(p.node("#quota-history-summary").textContent, /开始日期必须早于或等于结束日期/);
  p.state.quotaHistoryRangeKey = "1";
  const valid = p.read();
  assert.doesNotMatch(p.node("#quota-history-meta").textContent, /开始日期|失败/);
  await answer(p.requests.at(-1), curve(39, advance(minute), B));
  await valid;
  assert.equal(p.last(), 39);
});

// Reuse the page fixture with the real foreground resume loop so hide -> show
// -> second hide exercises immediate and post-live foreground reads in order.
const resumeCode = between("function abortPageApiRequests(", "// The busy indicator")
  + between("function stopPageActivity(", "function requestTelemetryRefresh(")
  + between("async function runForegroundTelemetryCatchUp(", 'document.addEventListener("visibilitychange"')
  + code;

function foregroundBrowser(data = new Map()) {
  let now = start;
  class Clock extends Date { constructor(...args) { super(...(args.length ? args : [now])); } static now() { return now; } }
  const localStorage = { get length() { return data.size; }, key: i => [...data.keys()][i] ?? null,
    getItem: key => data.get(key) ?? null, setItem: (key, value) => data.set(key, value), removeItem: key => data.delete(key) };
  async function open(provider = "overview", account = A, secondary) {
    const dataset = { provider }, liveQuota = {}, events = {}, requests = [], liveRequests = [], nodes = new Map();
    const document = { hidden: false, body: { dataset }, getElementById: () => null,
      addEventListener(name, fn) { events[name] = fn; } };
    function node(id) {
      if (!nodes.has(id)) nodes.set(id, { querySelector: node, clientWidth: 900, style: {},
        classList: { add() {}, toggle() {}, contains: () => false },
        addEventListener(name, fn) { this[name] = fn; },
        setAttribute(key, value) { this[key] = value; }, removeAttribute(key) { delete this[key]; } });
      return nodes.get(id);
    }
    const { state, refresh, refreshQuotaHistory, showKeptPanels, dashboardLastGoodCacheKey, unfoldRows } = runInNewContext(resumeCode, {
      ...coverage, Date: Clock, localStorage, liveQuota, token: "fixture", view: "full", Event, AbortController, queueMicrotask,
      document,
      window: {
        addEventListener(name, fn) {
          const previous = events[name];
          events[name] = event => { previous?.(event); fn(event); };
        },
        dispatchEvent(e) { events[e.type]?.(e); }, requestIdleCallback() {},
      },
      api(path) {
        if (path === "/api/v1/processes") return Promise.resolve({});
        const pending = path === "/api/v1/live" || path === "/api/v1/live/foreground-refresh" ? liveRequests : requests;
        return new Promise((resolve, reject) => pending.push({ path, resolve, reject }));
      },
      apiRequestWasAborted: () => false, advancedAnalyticsCardIsVisible: () => dataset.provider === "codex",
      selectedHistoryRange: () => ({ invalid: true }), advancedAnalyticsRunwayPath: () => "/runway",
      $: node, integer: { format: String }, pageFigures: {}, resetLabel: String, sourceCoverage: () => "",
      renderStaleDashboardBlocker() {}, renderUsageCapacityEstimate() {}, renderDiagnostics() {}, renderOverlay() {}, syncRunwaySession() {},
      scheduleTelemetrySliceRefresh() {}, scheduleRefresh() {}, clearTimeout() {}, cancelAnimationFrame() {},
      setTimeout(fn, ms) { if (ms === 0) fn(); },
      scheduleSlowAnalyticsAgeRefresh() {}, prepareSlowAnalyticsForVisibleResume() {},
      connectEvents() {}, stopEvents() {}, refreshForegroundUsageSummary() {},
      renderProcesses() {}, renderHistoryAxis() {}, dashboardCardIsVisible: () => false, refreshLayoutMasonry() {},
      refreshAuxiliary() {}, refreshAdvancedAnalytics() {}, acknowledgeTelemetrySliceRefreshes() {},
    });
    function liveReply(done) {
      const request = liveRequests.shift();
      return async (primary, other) => {
        const failed = primary instanceof Error;
        await answer(request, failed || primary?.codex ? primary : overview(now, primary, other));
        await done;
        assert.equal(state.overviewError, failed ? primary.message : null);
      };
    }
    const beginLive = () => liveReply(refresh({ deferAuxiliary: true }));
    const live = (...owners) => beginLive()(...owners);
    showKeptPanels();
    if (account) await live(account, secondary);
    return { state, live, dataset, requests, node, close: events.beforeunload, read: refreshQuotaHistory,
      hide() { document.hidden = true; events.visibilitychange(); },
      show() {
        document.hidden = false;
        events.visibilitychange();
        const request = liveRequests.shift();
        assert.equal(request?.path, "/api/v1/live/foreground-refresh");
        return body => answer(request, body);
      },
      opened() {
        const reply = beginLive();
        events["tokenscope:codex-opened"]();
        return reply;
      },
      choose(value) { node("#quota-history-window").change({ currentTarget: { value } }); },
      saved() {
        const slice = JSON.parse(localStorage.getItem(dashboardLastGoodCacheKey + ":quotaHistory"));
        return slice && { account: slice.account, savedAt: slice.savedAt, points: unfoldRows(slice.value.points) };
      },
      select() {
        dataset.provider = "codex";
        events["tokenscope:codex-shown"]();
        events["tokenscope:codex-selected"]();
      },
    };
  }
  const go = seconds => {
    const target = start + seconds * 1000;
    assert.ok(target >= now);
    return now = target;
  };
  return { open, go };
}

function plotCheck(page) {
  const list = page.state.quotaHistoryPlot;
  const circle = page.node(".quota-history-single-sample").innerHTML ?? "";
  for (const point of list) {
    assert.ok(point.x >= 0 && point.x <= 900 && point.y >= 14 && point.y <= 220);
  }
  if (list.length === 1) {
    assert.match(circle, /<circle cx="[\d.]+" cy="[\d.]+"/);
    assert.ok(circle.includes((100 - list[0].source.usedPercent).toFixed(1) + "%"), circle);
  } else if (list.length > 1) {
    assert.match(page.node(".quota-history-line").d, /M.*L/);
  }
  return {
    used: Array.from(list, point => point.source.usedPercent),
    observed: Array.from(list, point => point.source.observedAt),
    account: list.length ? page.state.quotaHistoryWindowAccount : null,
    at: list.length ? page.state.quotaHistoryLastSuccess : null,
  };
}

function localSecondarySample(used, atSeconds) {
  const packet = unsignedHistory("local", curve(used, start + (atSeconds + 60) * 1000, B, "secondary"));
  packet.points = packet.points.slice(-1);
  return packet;
}

test("a late B confirmation after a throttled second hide blocks an older A on close and reload", async () => {
  const { open, go } = foregroundBrowser();
  const prior = curve(33, go(50), B), peer = await open("codex", B);
  await receiveHistory(peer, go(51), prior);
  go(52);
  const page = await open("codex", null), live = page.opened();
  go(52.5);
  peer.hide();
  assert.equal(peer.saved()?.account, B);
  assert.equal(peer.saved()?.savedAt, iso(start + 51000));

  const a = loginSample(go(54), A);
  await live(a.live);
  await receiveHistory(page, go(55), prior, a.packet);
  assert.deepEqual(plotCheck(page).used, [13]);

  const built = go(60), confirm = peer.show();
  assert.equal(peer.requests.length, 2, "foreground resume starts its immediate history read beside /live");
  const received = go(61);
  await receiveHistory(peer, built, prior, a.packet);
  assert.deepEqual(plotCheck(peer).used, [31, 32, 33]);
  go(61.5);
  peer.hide();
  assert.equal(peer.saved()?.savedAt, iso(start + 51000), "second hide stays throttled on disk");

  const b = loginSample(go(63), B);
  b.live.codex.quotaAssessment.lead.usedPercent = 34;
  await confirm(b.live);
  assert.equal(peer.state.overview.generatedAt, b.live.generatedAt);
  assert.equal(peer.state.quotaHistoryAccount, B);
  assert.equal(peer.state.foregroundRefreshRunning, false);
  assert.equal(peer.requests.length, 2, "hidden confirmation does not start the post-live history read");
  assert.equal(peer.state.quotaHistoryLastSuccess, received);

  go(64);
  page.close();
  go(65);
  peer.close();
  const savedAccount = peer.saved()?.account;

  const back = await open("codex", null), first = plotCheck(back);
  await back.live(b.live);
  const confirmed = plotCheck(back);
  const observed = prior.points.map(point => point.observedAt);
  assert.deepEqual(
    { savedAccount, first, confirmed },
    {
      savedAccount: B,
      first: { used: [31, 32, 33], observed, account: null, at: received },
      confirmed: { used: [31, 32, 33], observed, account: B, at: received },
    },
  );
});

test("a local secondary kept through a later primary-only answer is plotted from its own left edge, also after closing", async () => {
  const { open, go } = foregroundBrowser(), page = await open("codex", B), prior = curve(33, go(0), B);
  // Two seconds later the day no longer starts before this reading.
  const observed = 57 - 86400, edge = localSecondarySample(23, observed), secondaryAt = go(56);
  await receiveHistory(page, secondaryAt, prior, edge);
  const primaryAt = go(59);
  await receiveHistory(page, primaryAt, prior);

  const check = (p, primary, account) => {
    p.choose("primary");
    assert.deepEqual(plotCheck(p), { used: primary, observed: prior.points.slice(-primary.length).map(point => point.observedAt), account, at: primaryAt });
    p.choose("secondary");
    assert.deepEqual(plotCheck(p), { used: [23], observed: [iso(start + observed * 1000)], account: null, at: secondaryAt });
    assert.ok(p.state.quotaHistoryPlot.every(point => point.source.source === "codex_jsonl" && !point.source.seriesKey));
    assert.doesNotMatch(p.node("#quota-history-badge").className, /\bofficial\b/);
    const { windowStart, windowEnd } = p.state.quotaHistory.windowBounds.secondary;
    assert.deepEqual([Date.parse(windowStart), Date.parse(windowEnd)], [secondaryAt - 86400000, secondaryAt]);
  };
  check(page, [31, 32, 33], B);
  page.close(); // On secondary, so only the last primary reading is kept.
  const back = await open("codex", null);
  assert.equal(back.state.quotaHistoryWindow, "secondary");
  check(back, [33], null);
  await back.live(B);
  check(back, [33], B);
});

test("keeps unclaimed official readings visible and labeled when the same window also has verified runs for the active login", async () => {
  const { open, advance } = browser(), p = await open("codex", A, A);
  const u = curve(86, start - 9 * minute, A);
  u.accountRuns = [];
  // Unclaimed drop 85 -> 10 inside U, not backed by any AccountRun.
  u.points[1].usedPercent = 85;
  u.points[1].remainingPercent = 15;
  u.points[2].usedPercent = 10;
  u.points[2].remainingPercent = 90;
  const b = withReset(curve(22, start - 5 * minute, B));
  const a = withReset(curve(14, start, A));
  a.points.at(-1).continuousSince = u.points[0].observedAt;
  const packet = combined(u, b, a);
  packet.resetEvents.unshift({
    windowName: "primary", seriesKey: u.points[0].seriesKey,
    observedAt: u.points[2].observedAt, beforeUsedPercent: 85, afterUsedPercent: 10,
  });

  await receiveHistory(p, start, packet);
  assert.deepEqual(chart(p), { used: [84, 85, 10, 90, 13, 14], path: "MLLMML" });
  assert.deepEqual(resets(p), a.accountRuns[0].resetTimes);
  assert.match(p.node("#quota-history-badge").className, /\bpartial\b/);
  assert.doesNotMatch(p.node("#quota-history-badge").className, /\bofficial\b/);
  assert.match(p.node("#quota-history-badge").textContent, /登录未核实/);
  assert.match(p.node("#quota-history-summary").textContent, /3 个登录未核实读数/);
  assert.match(p.node("#quota-history-meta").textContent, /3 个登录未核实/);

  // Hovering an unclaimed point labels 登录未核实; hovering A's verified point does not.
  p.state.quotaHistoryHover = p.state.quotaHistoryPlot[0];
  p.choose("primary");
  const uTip = p.node("#quota-history-tooltip").innerHTML;
  assert.match(uTip, /登录未核实/);
  p.state.quotaHistoryHover = p.state.quotaHistoryPlot.at(-1);
  p.choose("primary");
  const aTip = p.node("#quota-history-tooltip").innerHTML;
  assert.doesNotMatch(aTip, /登录未核实/);
  p.state.quotaHistoryHover = null;
  p.flush();

  // A later snapshot assigns the latter half of U (u.points[1..2]) to B; reviser removes them in memory & storage.
  const laterAt = advance(2 * minute);
  const later = {
    ...packet, generatedAt: iso(laterAt), windowEnd: iso(laterAt),
    accountRuns: [
      { windowName: "primary", seriesKey: u.points[0].seriesKey, accountKey: B, accountKeySource: "codex_account_id",
        from: u.points[1].observedAt, through: u.points[2].observedAt, resetTimes: [] },
      ...packet.accountRuns,
    ],
  };
  await receiveHistory(p, laterAt, later);
  assert.deepEqual(chart(p), { used: [84, 90, 13, 14], path: "MMML" });
  assert.match(p.node("#quota-history-summary").textContent, /1 个登录未核实读数/);
  p.close();
  const reopened = await open("codex", A, A);
  assert.deepEqual(chart(reopened), { used: [84, 90, 13, 14], path: "MMML" });
  assert.match(reopened.node("#quota-history-badge").textContent, /登录未核实/);
});

test("a delayed overview prewarm cannot cancel the active OpenAI panel read", async () => {
  const settle = () => new Promise(done => setImmediate(done));
  const source = between("const readSettled =", "function readRestOfCodexPage(");
  const buildUnseen = (calls, idles) => {
    const state = { unseenRun: 0, auxiliaryLoading: false, advancedAnalyticsLoading: false, readWaiters: [],
      wantedCards: new Set(), auxiliarySliceLastSuccess: { sessionCatalog: 0 }, speedLastSuccess: 0, cacheProvenance: {} };
    const dataset = { provider: "codex" };
    const readUnseenPanels = runInNewContext(source + "\nreadUnseenPanels", {
      state, token: "fixture", document: { hidden: false, body: { dataset } },
      $: () => ({ classList: { contains: () => false } }),
      panelAnsweredAt: { sessions: () => 0, speed: () => 0 }, Date,
      whenIdle: () => new Promise(done => idles.push(done)),
      refreshAuxiliary: async () => { calls.push("sessions"); },
      refreshSpeed: async () => { calls.push("speed"); },
      refreshAdvancedAnalytics: async () => { calls.push("advanced"); },
    });
    return { state, dataset, readUnseenPanels };
  };

  // The page is already on OpenAI when the stale overview prewarm wakes up.
  const calls = [], idles = [];
  const { state, dataset, readUnseenPanels } = buildUnseen(calls, idles);
  const active = readUnseenPanels(["sessions", "speed"], 1000, () => dataset.provider === "codex");
  await settle();
  assert.equal(state.unseenRun, 1);
  const stale = readUnseenPanels(["usage-summary", "sessions"], 1000, () => dataset.provider !== "codex");
  await stale;
  assert.equal(state.unseenRun, 1, "an inactive overview read must not take over the active codex run");
  idles.shift()(); await settle();
  assert.deepEqual(calls, ["sessions"]);
  idles.shift()(); await settle();
  await active;
  assert.deepEqual(calls, ["sessions", "speed"]);
  assert.equal(state.wantedCards.size, 0);

  // A newer read of the same active page still takes over an earlier one.
  const laterCalls = [], laterIdles = [];
  const later = buildUnseen(laterCalls, laterIdles);
  const first = later.readUnseenPanels(["sessions"], 1000, () => later.dataset.provider === "codex");
  await settle();
  const second = later.readUnseenPanels(["sessions"], 1000, () => later.dataset.provider === "codex");
  await settle();
  assert.equal(later.state.unseenRun, 2);
  laterIdles.shift()(); await settle();
  await first;
  assert.deepEqual(laterCalls, [], "the superseded run must stop before reading");
  laterIdles.shift()(); await settle();
  await second;
  assert.deepEqual(laterCalls, ["sessions"]);
});

test("readAheadForCodex stops after its idle wait when the provider has switched", async () => {
  const settle = () => new Promise(done => setImmediate(done));
  const source = between("async function readAheadForCodex(", 'window.addEventListener("tokenscope:glance-prewarm"');
  const idles = [], calls = [], dataset = { provider: "overview" };
  const state = { quotaHistoryLastSuccess: 0, cacheProvenance: { quotaHistory: false },
    auxiliarySliceLastSuccess: { sessionCatalog: 0 }, unseenRun: 0, readWaiters: [], wantedCards: new Set() };
  const readAheadForCodex = runInNewContext(source + "\nreadAheadForCodex", {
    view: "full", document: { hidden: false, body: { dataset } }, token: "fixture", state, Date,
    auxiliarySliceRefreshMilliseconds: { sessionCatalog: 600000 },
    whenIdle: () => new Promise(done => idles.push(done)),
    adoptCodexGlancePrewarm: () => { calls.push("adopt"); },
    readUnseenPanels: async () => { calls.push("read"); },
  });
  const read = readAheadForCodex();
  await settle();
  assert.equal(idles.length, 1);
  dataset.provider = "codex";
  idles.shift()();
  await read;
  assert.deepEqual(calls, [], "the delayed prewarm must neither adopt nor read panels after the switch");
});
