// What the panels of the OpenAI page leave for the next page: how much is written and when, that a curve comes back as it
// was drawn, and in which order panels that nobody sees yet are read.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { runInNewContext } from "node:vm";
import { compact, unpack } from "../../src/TokenScope.App/wwwroot/last-replies.js";
import { expandQuotaCoverage, localQuotaGapReadings, markServiceBreaks, quotaHistoryForAccount, quotaHistoryReviser, quotaHistoryHasGap } from "../../src/TokenScope.App/wwwroot/quota-history-coverage.js";

const app = await readFile(new URL("../../src/TokenScope.App/wwwroot/app.js", import.meta.url), "utf8");
function between(from, to) {
  const a = app.indexOf(from), b = app.indexOf(to, a);
  assert.ok(a >= 0 && b > a, from);
  return app.slice(a, b);
}
const plain = value => JSON.parse(JSON.stringify(value));
const minute = 60000, hour = 60 * minute, noon = Date.parse("2026-12-22T17:00:00Z"), iso = at => new Date(at).toISOString();

function storage(stored = new Map(), now = noon, accountKey = "A") {
  const writes = [], folds = [], nodes = new Map();
  const requests = [], document = { hidden: true };
  const node = id => {
    if (!nodes.has(id)) nodes.set(id, { querySelector: node, clientWidth: 900, style: {}, classList: { add() {}, toggle() {} },
      addEventListener(name, fn) { this[name] = fn; },
      setAttribute(key, value) { this[key] = value; }, removeAttribute(key) { delete this[key]; } });
    return nodes.get(id);
  };
  class Clock extends Date { constructor(...at) { super(...(at.length ? at : [now])); } static now() { return now; } }
  const state = { quotaHistoryWindow: "primary", quotaHistoryRangeKey: "90", quotaHistoryPlot: [], quotaHistoryPlotOf: null, quotaHistoryRequestRevision: 0, cacheProvenance: {} };
  const liveQuota = { current: { windows: [{ windowName: "primary", accountKey }] } };
  const events = node("window");
  const page = runInNewContext(between("const dashboardLastGoodCacheKey", "const staleDashboardRecoveryMessage")
    + between("function readLastGoodDashboardCache()", "const state = {") + between("function saveLastGoodDashboardSlice(", "function sessionWithoutCapturedContent(")
    + between("function hydrateLastGoodSlice(", "const cachedOverviewAt =") + between("const quotaHistoryRanges =", "let initialHistoryRequestKey")
    + between("function advancedAnalyticsParseLocalDate(", "function advancedAnalyticsReportPath(")
    + between("function lastSuccessLabel(", "function usageAnalyticsSnapshotDate(") + between("function setPlotReadout(", "function formatHistoryTime(")
    + between("function pickQuotaHistoryPoint(", '$("#runway-session").addEventListener("change"')
    + between("function quotaWindowLabel(", "function quotaFetchedLabel(")
    + between("function quotaHistoryWindowLabel(", "function quotaHistoryReadIsCurrent(") + between("function keptAccountRemark(", "const panelAnsweredAt =")
    + between("let codexGlanceBridge;", "function codexGlanceReads(")
    + between("function confirmQuotaHistoryAccount(", "function redrawQuotaHistoryIfResized(")
    + `\n({ slices: lastGoodDashboardCache.slices, save: saveLastGoodDashboardSlice, write: writeLastGoodDashboardSlices, foldRows, unfoldRows, eachCurve,
        accept: acceptQuotaHistory, render: renderQuotaHistory, restore: showKeptPanels, split: quotaHistorySplitSegments, keep: quotaHistoryForKeeping,
        requestKey: () => quotaHistorySelectionRequestKey(quotaHistoryRangeSelection()) })`, {
    compact, unpack, quotaHistoryForAccount, quotaHistoryReviser, liveQuota, document, window: events, apiRequestWasAborted: () => false,
    token: "fixture", view: "full", advancedAnalyticsCardIsVisible: () => true, saveDashboardViewPreferences() {},
    api(path) { return new Promise((_, reject) => requests.push({ path, reject })); },
    cycleAccount: win => win.accountKey,
    $: node, escapeHtml: String, quotaSourceLabel: String, nonBlank: value => typeof value === "string" && value.trim() ? value.trim() : null, integer: { format: String },
    expandQuotaCoverage, localQuotaGapReadings, markServiceBreaks, quotaAccountOfNow: () => liveQuota.current?.windows[0].accountKey ?? null, renderHistoryAxis() {}, renderProcesses() {}, advancedAnalyticsRunwayPath: () => "/runway",
    // Observe row encodings even when they exceed the storage cap.
    JSON: { parse: JSON.parse, stringify(slice) {
      const text = JSON.stringify(slice);
      if (slice.value?.points?.rows) folds.push(text);
      return text;
    } },
    state, quotaHistoryHasGap, Date: Clock, localStorage: { get length() { return stored.size; }, key: i => [...stored.keys()][i] ?? null, getItem: key => stored.get(key) ?? null,
      setItem(key, value) { stored.set(key, value); writes.push([key.split(":").at(-1), value.length]); }, removeItem: key => stored.delete(key) },
  });
  return { ...page, state, stored, writes, folds, node, document, later(ms) { now += ms; }, open: account => storage(stored, now, account),
    live(accountKey) {
      // A failed /live leaves the previous reading in place. An empty reply clears it.
      if (accountKey instanceof Error) state.overviewError = accountKey.message;
      else {
        state.overviewError = null;
        liveQuota.current = accountKey ? { windows: ["primary", "secondary"].map(windowName => ({ windowName, accountKey })) } : null;
      }
      events["tokenscope:quota-reading"]();
    },
    scopeChanged() {
      liveQuota.current = null;
      events["tokenscope:quota-scope-changed"]();
    },
    choose(value) { node("#quota-history-window").change({ currentTarget: { value } }); },
    range(value) {
      node("#quota-history-range").change({ currentTarget: { value } });
      assert.equal(requests.at(-1).path, `/api/v1/quota/history?days=${value}`);
    },
    async offline() {
      assert.ok(state.quotaHistoryLoading);
      for (const request of requests) request.reject(new Error("offline"));
      await new Promise(setImmediate);
      assert.equal(state.quotaHistoryError, "offline");
    },
    curve: name => plain(page.eachCurve(page.slices[name].value, page.unfoldRows)) };
}

// Feed the previous thinned row format back through the reader even when all the points now fit by column.
function thinnedPage(page) {
  const slice = page.slices.quotaHistory;
  const text = JSON.stringify({ ...slice, value: page.eachCurve(page.keep(slice.value, true), page.foldRows) });
  assert.ok(text.length <= 150000, "thinned rows: " + text.length);
  const [key] = page.stored.keys();
  return storage(new Map([[key, text]]));
}

// A day as in daily use: two windows, each from the account and from the local records, a reading a minute.
function day(minutes = 1440) {
  const points = Array.from({ length: minutes }, (_, i) => ["primary", "secondary"].flatMap(windowName => ["codex_app_server_v2", "codex_jsonl"].map(source => ({
    observedAt: iso(noon + (i - minutes) * minute).replace("Z", "1234+00:00"), windowName, usedPercent: 10 + Math.floor(i / 60), remainingPercent: 90 - Math.floor(i / 60),
    resetsAt: "2026-12-28T05:15:00+00:00", source, provenance: "official", seriesKey: source === "codex_jsonl" ? null : "0123456789abcdef", breakBefore: false })))).flat();
  return { generatedAt: iso(noon), windowStart: iso(noon - minutes * minute), windowEnd: iso(noon), points, resetEvents: [], localBoundaries: [] };
}
function draw(page, snapshot, drawn = snapshot.points.filter(point => point.windowName === "primary" && point.seriesKey)) {
  const time = point => Date.parse(point.observedAt);
  page.state.quotaHistoryPlot = drawn.map((point, i) => ({ x: i, y: point.usedPercent, time: time(point), source: { ...point, time: time(point) } }));
  page.state.quotaHistoryPlotOf = snapshot;
  return drawn;
}

test("rows of a curve come back exactly, also when their fields change", () => {
  const { foldRows, unfoldRows } = storage();
  for (const rows of [[], [{ a: 1 }], [{ a: 1, b: null }, { a: 1, b: null }, { a: 0, b: "x" }, { a: 0 }, { a: 0, c: [1] }, { c: [1], a: 0 }], day(5).points])
    assert.deepEqual(plain(unfoldRows(plain(foldRows(rows)))), rows);
});

test("a day of quota history of half a megabyte is kept as the drawn curve, with every other window still named", () => {
  const page = storage(), snapshot = day(), drawn = draw(page, snapshot);
  assert.ok(JSON.stringify(snapshot).length > 500000);
  page.save("quotaHistory", snapshot, "range:1:1", "acct-a");
  page.write(true);
  assert.ok(page.writes[0][1] < 150000, "written: " + page.writes[0][1]);
  assert.deepEqual([...page.stored.values()], [page.folds[0]]);
  const next = page.open(), points = next.curve("quotaHistory").points;
  assert.deepEqual(points.filter(point => point.windowName === "primary"), drawn);
  assert.equal(points.filter(point => point.windowName === "secondary").length, 1);
  assert.equal(next.slices.quotaHistory.account, "acct-a");
});

test("closing on secondary reopens its actual curve unless a window has already been chosen", () => {
  const page = storage(), snapshot = day(2);
  page.accept(snapshot, page.requestKey(), noon);
  page.render();
  page.choose("secondary");
  const line = p => p.node(".quota-history-line").d;
  assert.match(line(page), / L/);
  page.write(true);
  const next = page.open();
  next.restore();
  assert.equal(next.state.quotaHistoryWindow, "secondary");
  assert.equal(next.node("#quota-history-window").value, "secondary");
  assert.deepEqual(plain(next.state.quotaHistoryPlot), plain(page.state.quotaHistoryPlot));
  assert.equal(line(next), line(page));
  assert.deepEqual(next.writes, []);
  const chosen = page.open();
  chosen.choose("secondary");
  chosen.choose("primary");
  chosen.restore();
  assert.equal(chosen.state.quotaHistoryWindow, "primary");
  assert.equal(chosen.state.quotaHistoryPlot.length, 1);
  const different = page.open();
  different.state.quotaHistoryRangeKey = "1";
  different.restore();
  assert.equal(different.state.quotaHistoryWindow, "primary");
  assert.equal(different.state.quotaHistoryPlot.length, 0);
});

function receivePrimary(page, accountKey, remaining, received = noon, generated = received) {
  const snapshot = day(remaining[0].length);
  snapshot.generatedAt = snapshot.windowEnd = iso(generated);
  snapshot.windowStart = iso(generated - 24 * hour);
  snapshot.points = snapshot.points.filter(p => p.seriesKey);
  snapshot.accountRuns = ["primary", "secondary"].map((windowName, index) => {
    const rows = snapshot.points.filter(p => p.windowName === windowName);
    rows.forEach((row, i) => {
      row.observedAt = iso(generated - (rows.length - i) * minute);
      row.remainingPercent = remaining[index][i];
      row.usedPercent = 100 - row.remainingPercent;
      row.resetsAt = iso(noon + [4, 144][index] * hour);
    });
    return { windowName, seriesKey: rows[0].seriesKey, accountKey, accountKeySource: "codex_account_id",
      from: rows[0].observedAt, through: rows.at(-1).observedAt, resetTimes: [] };
  });
  page.state.quotaHistoryRangeKey = "1";
  page.accept(snapshot, page.requestKey(), received);
  page.render();
  assert.deepEqual(Array.from(page.state.quotaHistoryPlot, p => p.source.remainingPercent), remaining[0]);
}

function hidePrimary() {
  const page = storage();
  receivePrimary(page, "A", [[65, 64], [84, 79]]);
  page.write();
  assert.equal(page.writes.length, 1);
  page.later(5000);
  return page;
}

test("closing after a hidden save and a window switch keeps the new curve at the original receipt time", () => {
  const page = hidePrimary();
  page.choose("secondary");
  const live = plain(page.state.quotaHistoryPlot), line = page.node(".quota-history-line").d;
  assert.deepEqual(live.map(p => p.source.remainingPercent), [84, 79]);
  assert.match(line, / L/);
  page.write(); // A second hide is still throttled.
  assert.equal(page.writes.length, 1);
  page.write(true);

  const next = page.open();
  next.state.quotaHistoryRangeKey = "1";
  next.restore();
  assert.equal(next.node("#quota-history-window").value, "secondary");
  assert.deepEqual(plain(next.state.quotaHistoryPlot), live);
  assert.equal(next.node(".quota-history-line").d, line);
  assert.equal(next.state.quotaHistoryLastSuccess, noon);
  assert.equal(next.slices.quotaHistory.account, "A");
  assert.equal(page.writes.length, 2);

  next.choose("primary"); // Only its last point was kept.
  assert.equal(next.state.quotaHistoryPlot.length, 1);
  next.write(true);
  assert.deepEqual(next.writes, []);
});

test("switches share the hourly save and returning to the saved window adds no write", () => {
  const page = hidePrimary();
  page.choose("secondary");
  page.later(10 * minute);
  page.write();
  assert.equal(page.writes.length, 1);
  page.later(50 * minute);
  page.write();
  assert.equal(page.writes.length, 2);
  assert.equal(page.open().curve("quotaHistory").points.at(-1).windowName, "secondary");
  page.choose("primary");
  page.choose("secondary");
  page.write(true);
  assert.equal(page.writes.length, 2);
});

test("receiving the identical curve again does not rewrite it, but a changed reading still saves", () => {
  const page = hidePrimary();
  page.accept(page.state.quotaHistory, page.requestKey(), noon);
  page.render();
  page.write(true);
  assert.equal(page.writes.length, 1);
  page.accept(day(3), page.requestKey(), noon);
  page.render();
  page.write(true);
  assert.equal(page.writes.length, 2);
});

test("a window switch saves the same answer once more, also while other dates load or /live is down", () => {
  const loading = hidePrimary(), offline = hidePrimary();
  loading.range("7");
  offline.live(new Error("offline"));
  assert.equal(offline.state.cacheProvenance.quotaHistory, true);
  for (const page of [loading, offline]) {
    page.choose("secondary");
    page.write(true);
    page.write(true);
    assert.equal(page.writes.length, 2);
    const next = page.open();
    next.state.quotaHistoryRangeKey = "1";
    next.restore();
    assert.equal(next.state.quotaHistoryWindow, "secondary");
    assert.deepEqual(used(next), [16, 21]);
    assert.equal(next.state.quotaHistoryLastSuccess, noon);
  }
});

test("a window switch leaves another tab's later answer intact", () => {
  const page = hidePrimary(), other = page.open();
  other.state.quotaHistoryRangeKey = "1";
  other.accept(day(3), other.requestKey(), noon + 5000);
  other.render();
  other.write(true);
  assert.equal(other.writes.length, 1);
  page.later(5000);
  page.choose("secondary");
  page.write(true);
  assert.equal(page.writes.length, 1);
  assert.equal(page.open().slices.quotaHistory.savedAt, iso(noon + 5000));
});

const used = page => Array.from(page.state.quotaHistoryPlot, p => p.source.usedPercent);
const oldReceipt = noon + 1000;

function closeAndReopen(old) {
  old.write(true);
  const next = old.open(null);
  next.state.quotaHistoryRangeKey = "1";
  next.restore();
  return next;
}

test("after an identical hidden save is skipped, switching windows still saves while that text remains", () => {
  const stored = new Map(), old = storage(stored, oldReceipt), other = storage(stored, oldReceipt);
  for (const page of [old, other]) {
    page.live("A");
    receivePrimary(page, "A", [[91, 90, 89], [81, 80, 79]], oldReceipt);
  }
  other.write();
  assert.equal(other.writes.length, 1);
  old.write();
  assert.deepEqual(old.writes, []);
  old.later(5000);
  old.choose("secondary");
  assert.deepEqual(used(old), [19, 20, 21]);
  const next = closeAndReopen(old);
  assert.equal(old.writes.length, 1);
  assert.equal(next.state.quotaHistoryLastSuccess, oldReceipt);
  assert.equal(next.state.quotaHistoryWindow, "secondary");
  assert.deepEqual(used(next), [19, 20, 21]);
});

for (const [reason, sinceSave] of [["the ten-minute page limit", 2 * minute], ["the hourly panel limit", 11 * minute]]) {
  test(`after a hidden save is skipped for ${reason}, closing the only tab keeps its latest reading`, () => {
    const old = storage(new Map(), noon - sinceSave);
    old.live("A");
    receivePrimary(old, "A", [[94, 93, 92], [84, 83, 82]], noon - sinceSave);
    old.write();
    old.later(sinceSave + 1000);
    receivePrimary(old, "A", [[91, 90, 89], [81, 80, 79]], oldReceipt);
    old.later(1000);
    old.write();
    assert.equal(old.writes.length, 1);
    old.later(5000);
    const next = closeAndReopen(old);
    assert.equal(old.writes.length, 2);
    assert.equal(next.state.quotaHistoryLastSuccess, oldReceipt);
    assert.deepEqual(used(next), [9, 10, 11]);
    next.live("A");
    assert.deepEqual(used(next), [9, 10, 11]);
    assert.deepEqual(next.writes, []);
  });
}

const dates = { quotaHistoryRangeKey: "custom", quotaHistoryCustomFrom: "2026-12-18", quotaHistoryCustomTo: "2026-12-22" };
const unsignedAt = noon + 6 * minute + 789;

function reopenDates(page, account) {
  page.write(true);
  const next = page.open(account);
  Object.assign(next.state, dates);
  next.restore();
  if (account) next.live(account);
  next.document.hidden = false;
  return next;
}

// The second reply advances only the unsigned window. B's other window comes from disk.
function mixedWindows(count, windowName) {
  const seed = storage(), snapshot = day(count);
  const official = snapshot.points.filter(p => p.seriesKey);
  const points = official.filter(p => p.windowName === windowName);
  const { seriesKey, observedAt, usedPercent } = points[1];
  Object.assign(points[0], { usedPercent: 90, remainingPercent: 10, resetsAt: observedAt });
  const reset = { windowName, seriesKey, observedAt, beforeUsedPercent: 90, afterUsedPercent: usedPercent };
  const run = { windowName, seriesKey, accountKey: "B", accountKeySource: "codex_account_id",
    from: points[0].observedAt, through: points.at(-1).observedAt, resetTimes: [observedAt] };
  Object.assign(seed.state, dates);
  seed.live("B");
  seed.accept({ ...snapshot, points, accountRuns: [run], resetEvents: [reset] }, seed.requestKey(), noon);
  seed.render();
  const page = reopenDates(seed, "B");
  page.later(unsignedAt - noon);
  page.accept({ ...snapshot, generatedAt: iso(unsignedAt - 9500), accountRuns: [],
    points: official.filter(p => p.windowName !== windowName) }, page.requestKey(), unsignedAt);
  page.choose("primary");
  assert.equal(page.state.quotaHistory.points.length, 2 * count);
  assert.equal(page.state.quotaHistory.accountRuns[0].accountKey, "B");
  return page;
}

for (const [count, format] of [[2048, "rows"], [3456, "columns"]]) {
  test(`changing accounts during a date request removes B's curve, resets and hover (${format})`, async () => {
    const page = reopenDates(mixedWindows(count, "primary"), "B");
    const { state, node } = page, old = state.quotaHistoryPlotOf;
    assert.equal(!!page.slices.quotaHistory.value.quotaColumnsV1, format === "columns");
    node("#quota-history-custom-from").value = dates.quotaHistoryCustomFrom;
    node("#quota-history-custom-to").value = "2026-12-21";
    node("#quota-history-custom-range").submit({ preventDefault() {} });
    assert.equal(state.quotaHistoryRequestKey, "custom:2026-12-18:2026-12-21:5");
    assert.equal(state.quotaHistorySnapshotRequestKey, "custom:2026-12-18:2026-12-22:5");
    assert.equal(state.quotaHistoryPlot.length, count);
    const line = node(".quota-history-line"), single = node(".quota-history-single-sample");
    const markers = node(".quota-reset-markers"), targets = node(".quota-reset-points");
    const oldSample = single.innerHTML, tooltip = node("#quota-history-tooltip");
    assert.ok(line.d.includes(" L") && oldSample && markers.innerHTML && targets.innerHTML);
    const boundaryTime = state.quotaHistoryBoundaries.official[0].time;
    node("#quota-history-chart").pointermove({ target: { dataset: { boundaryTime } } });
    assert.equal(state.quotaHistoryHover.time, boundaryTime);
    assert.equal(tooltip.hidden, false);
    assert.match(tooltip.innerHTML, /90%/);

    // The unsigned secondary may still show its one saved point.
    const remaining = () => [
      state.quotaHistory?.points.some(p => p.windowName === "primary") && "snapshot",
      state.quotaHistoryPlot.some(p => p.source.windowName === "primary") && "points",
      state.quotaHistoryPlotOf === old && "plot source",
      line.d.includes(" L") && "line", single.innerHTML === oldSample && "single sample",
      state.quotaHistoryBoundaries?.official.length && "resets",
      markers.innerHTML && "markers", targets.innerHTML && "reset targets",
      state.quotaHistoryHover && "hover", !tooltip.hidden && "tooltip",
      tooltip.innerHTML && "tooltip content",
      !node("#quota-history-chart .quota-history-point").hidden && "hover point",
      !("hidden" in node("#quota-history-chart .quota-history-crosshair")) && "crosshair",
    ].filter(Boolean);
    page.live("A");
    const confirmed = remaining();
    await page.offline();
    assert.deepEqual({ confirmed, failed: remaining() }, { confirmed: [], failed: [] });
  });

  for (const [gap, interrupt] of [
    ["", null],
    [" after an empty /live", page => page.live(null)],
    [" after a failed /live", page => page.live(new Error("offline"))],
    [" after hiding during a failed /live", page => { page.live(new Error("offline")); page.write(); }],
    [" after a scope change", page => page.scopeChanged()],
  ]) test(`changing accounts${gap} before saving an unsigned window preserves every reading and its receipt on reopen (${format})`, async () => {
    const readings = p => plain(p.state.quotaHistoryPlot.map(point => point.source));
    const page = mixedWindows(count, "secondary"), live = readings(page);
    assert.equal(live.length, count);
    assert.equal(page.writes.length, 0);
    page.later(minute);
    interrupt?.(page);
    page.later(2 * minute);
    page.live("A");
    assert.equal(page.state.quotaHistoryAccount, "A");
    await page.offline();
    assert.deepEqual(readings(page), live);
    assert.equal(page.state.quotaHistoryLastSuccess, unsignedAt);
    const next = reopenDates(page, null);
    assert.equal(next.state.quotaHistoryPlot.length, count);
    assert.deepEqual(readings(next), live);
    assert.equal(next.state.quotaHistory.points.length, count);
    assert.equal(next.state.quotaHistory.accountRuns.length, 0);
    assert.equal(next.state.quotaHistory.resetEvents.length, 0);
    assert.equal(next.state.quotaHistoryLastSuccess, unsignedAt);
    assert.equal(next.slices.quotaHistory.savedAt, iso(unsignedAt));
    assert.equal(next.slices.quotaHistory.account, undefined);
    assert.equal(!!next.slices.quotaHistory.value.quotaColumnsV1, format === "columns");
  });
}

for (const timing of ["after the old tab hides", "after the old tab confirms A", "no other tab"]) {
  test(`closing the unsigned primary after a failed /live leaves the copy that was received last (${timing})`, async () => {
    const old = mixedWindows(3, "secondary"), received = unsignedAt - 1000;
    const other = timing !== "no other tab" && storage(old.stored, received, null);
    const resetAt = iso(received - 2 * minute);
    if (other) {
      Object.assign(other.state, dates);
      other.restore();
      // Same generation, earlier receipt. Only the login confirmation and save come later.
      const primary = plain(old.state.quotaHistory.points.filter(p => p.windowName === "primary"));
      const windowName = "secondary", seriesKey = "b".repeat(64);
      const points = [90, 22, 23].map((usedPercent, i) => ({ ...primary[i], windowName, seriesKey,
        observedAt: iso(received - (3 - i) * minute), usedPercent, remainingPercent: 100 - usedPercent,
        resetsAt: i ? iso(received + 144 * hour) : resetAt }));
      const generatedAt = old.state.quotaHistory.generatedAt;
      other.accept({ generatedAt, windowStart: iso(noon - hour), windowEnd: generatedAt, points: [...primary, ...points],
        accountRuns: [{ windowName, seriesKey, accountKey: "A", accountKeySource: "codex_account_id",
          from: points[0].observedAt, through: points.at(-1).observedAt, resetTimes: [resetAt] }],
        resetEvents: [{ windowName, seriesKey, observedAt: resetAt, beforeUsedPercent: 90, afterUsedPercent: 22 }],
        localBoundaries: [] }, other.requestKey(), received);
      assert.equal(other.state.pendingQuotaHistory.receivedAt, received);
    }
    function saveA(delay) {
      other.later(unsignedAt - received + delay);
      other.live("A");
      other.choose("secondary");
      assert.deepEqual(used(other), [90, 22, 23]);
      other.write(true);
      assert.equal(old.open().slices.quotaHistory.account, "A");
    }

    old.live(new Error("offline"));
    old.choose("secondary");
    old.choose("primary");
    const primary = used(old);
    old.document.hidden = true;
    old.write();
    assert.equal(old.open().slices.quotaHistory.account, "B");
    if (timing === "after the old tab hides") saveA(1000);
    old.later(minute);
    old.document.hidden = false;
    old.live("A");
    await old.offline();
    assert.deepEqual(used(old), primary);
    assert.equal(old.state.quotaHistoryLastSuccess, unsignedAt);
    if (timing === "after the old tab confirms A") saveA(2 * minute);
    old.later(2 * minute);
    if (!other) {
      old.write(); // Still within the ten-minute hide limit.
      assert.equal(old.stored.size, 0);
    }
    const next = reopenDates(old, "A");
    assert.deepEqual({ account: next.slices.quotaHistory.account, window: next.state.quotaHistoryWindow,
      used: used(next), resets: Array.from(next.state.quotaHistoryBoundaries.official, e => e.observedAt),
      received: next.state.quotaHistoryLastSuccess },
    { account: undefined, window: "primary", used: primary, resets: [], received: unsignedAt });
  });
}

test("a long secondary curve comes back by column with every reading before a fresh answer", () => {
  const page = storage(), snapshot = day(6000);
  page.accept(snapshot, page.requestKey(), noon);
  page.choose("secondary");
  page.write(true);
  assert.equal(page.writes.length, 1);
  assert.ok(page.writes[0][1] < 150000);
  const legacy = thinnedPage(page).curve("quotaHistory");
  assert.equal(legacy.readingCounts.secondary, 6000);
  assert.ok(legacy.points.length > 500 && legacy.points.length <= 1201);
  const next = page.open();
  assert.ok(next.slices.quotaHistory.value.quotaColumnsV1);
  next.restore();
  assert.equal(next.state.quotaHistoryWindow, "secondary");
  assert.equal(next.state.quotaHistoryPlot.length, 6000);
  assert.deepEqual(plain(next.state.quotaHistoryPlot), plain(page.state.quotaHistoryPlot));
});

test("a curve too long even by column falls back to drawn rows with the original reading count", () => {
  const page = storage(), snapshot = day(6000);
  // Fractional usage and different subsecond poll times defeat repeated runs and shared time suffixes.
  snapshot.points.forEach((p, index) => {
    const i = Math.floor(index / 4);
    p.usedPercent = i * 1499 / 100000;
    p.remainingPercent = (10000000 - i * 1499) / 100000;
    p.observedAt = p.observedAt.replace(".0001234", "." + (1000000 + i * 7919 % 9000000));
  });
  draw(page, snapshot);
  page.save("quotaHistory", snapshot, "range:7:7");
  assert.ok(compact(page.keep(snapshot)).length > 150000);
  page.write(true);
  assert.ok(page.writes[0][1] < 150000, "written: " + page.writes[0][1]);
  assert.deepEqual([...page.stored.values()], [page.folds[1]]);
  const value = page.open().curve("quotaHistory");
  assert.equal(value.readingCounts.primary, 6000);
  assert.ok(value.points.length > 500 && value.points.length <= 1201, String(value.points.length));
});

test("thinning the kept curve preserves 50-minute runs without bridging outages, local readings or explicit breaks", () => {
  const page = storage(), snapshot = day(1), [account, local] = snapshot.points;
  // The plot marks a two-hour outage, a local run in an account gap, and a break only 50 minutes apart.
  snapshot.points = Array.from({ length: 1500 }, (_, i) => {
    const usedPercent = 100 * i / 1499;
    return { ...(i >= 600 && i < 900 ? local : account), usedPercent, remainingPercent: 100 - usedPercent,
      observedAt: iso(noon - (1500 - i) * 50 * minute - (i < 300 ? 2 * hour : 0)), breakBefore: i > 0 && i % 300 === 0 };
  });
  snapshot.windowStart = snapshot.points[0].observedAt;
  draw(page, snapshot, snapshot.points);
  assert.ok(JSON.stringify(page.foldRows(snapshot.points)).length > 150000);
  page.save("quotaHistory", snapshot, "range:90:90");
  page.write(true);
  assert.ok(page.writes[0][1] <= 150000);
  const { points } = thinnedPage(page).curve("quotaHistory");
  assert.equal(points.length, 1200);

  for (const start of [0, 300, 600, 900, 1200]) {
    const first = snapshot.points[start], last = snapshot.points[start + 299];
    const run = points.filter(p => p.observedAt >= first.observedAt && p.observedAt <= last.observedAt);
    assert.equal(run[0].observedAt, first.observedAt);
    assert.equal(run.at(-1).observedAt, last.observedAt);
    assert.ok(run.every(p => p.source === first.source && p.seriesKey === first.seriesKey));
    if (start) assert.equal(run[0].breakBefore, true);
    let skipped = false;
    for (let i = 1; i < run.length; i++) {
      const previous = Date.parse(run[i - 1].observedAt), time = Date.parse(run[i].observedAt);
      assert.equal(run[i].breakBefore || quotaHistoryHasGap(previous, time, run[i].continuousSince), false, run[i].observedAt);
      if (time - previous <= hour) continue;
      skipped = true;
      if (start) assert.ok(quotaHistoryHasGap(Date.parse(snapshot.points[start - 1].observedAt), time, run[i].continuousSince));
    }
    assert.ok(skipped);
  }
  const next = page.open();
  assert.ok(next.slices.quotaHistory.value.quotaColumnsV1);
  assert.deepEqual(next.curve("quotaHistory").points, snapshot.points);
});

test("alternating 6- and 14-reading quota cycles fit the page cache and reopen without false gaps", () => {
  const page = storage(), points = [], resetEvents = [], cycles = [];
  const windowName = "primary", seriesKey = "a".repeat(64), start = Date.parse("2026-10-01T00:00:00Z");
  const at = minutes => iso(start + minutes * minute).replace(".000Z", "+00:00");
  const endpoints = (first, last) => [first.observedAt, last.observedAt, last.usedPercent, last.remainingPercent, last.resetsAt];
  // Only the sparse cycles acquire intervals over an hour when the page thins the curve.
  for (let cycle = 0; cycle < 150; cycle++) {
    const count = cycle % 2 ? 14 : 6, resetsAt = at((cycle + 1) * 300);
    for (let i = 0; i < count; i++) {
      const observedAt = at(cycle * 300 + Math.floor(i * 300 / count)).replace("+00:00", ".1234567+00:00");
      if (cycle && !i) resetEvents.push({ observedAt, windowName, beforeUsedPercent: points.at(-1).usedPercent, afterUsedPercent: 1, seriesKey });
      points.push({ observedAt, windowName, usedPercent: i + 1, remainingPercent: 99 - i, resetsAt,
        source: "codex_app_server_v2", provenance: 0, seriesKey, breakBefore: false });
    }
    cycles.push(endpoints(points.at(-count), points.at(-1)));
  }
  const snapshot = { generatedAt: at(129600), windowStart: at(0), windowEnd: at(129600), points, resetEvents, localBoundaries: [], schemaVersion: 1, provider: "codex" };
  const original = plain(snapshot);
  const checkChart = p => {
    const runs = p.split(p.state.quotaHistoryPlot);
    assert.deepEqual(Array.from(runs, run => endpoints(run[0].source, run.at(-1).source)), cycles);
    assert.equal(p.node(".quota-history-line").d.match(/M/g).length, cycles.length);
  };
  page.accept(snapshot, "range:90:90", noon);
  page.render();
  assert.equal(page.state.quotaHistoryPlot.length, 1500);
  checkChart(page);
  const live = plain(page.state.quotaHistoryPlot);
  page.write(true);
  assert.deepEqual(snapshot, original);
  assert.deepEqual(plain(page.state.quotaHistoryPlot), live);

  assert.ok(page.folds[0].length > 150000);
  const legacy = thinnedPage(page);
  assert.equal(legacy.slices.quotaHistory.value.points.rows.length, 1050);
  legacy.restore();
  assert.equal(legacy.state.quotaHistoryPlot.length, 1050);
  assert.equal(legacy.state.quotaHistory.readingCounts.primary, 1500);
  assert.match(legacy.node("#quota-history-meta").textContent, /1050 个历史读数（保存前 1500 个）/);
  checkChart(legacy);

  const next = page.open();
  next.restore();
  assert.equal(next.state.quotaHistoryPlot.length, 1500);
  assert.match(next.node("#quota-history-meta").textContent, /1500 个历史读数 · \d+ 个展示点/);
  assert.deepEqual(plain(next.state.quotaHistoryPlot), live);
  assert.equal(next.node(".quota-history-line").d, page.node(".quota-history-line").d);
  assert.equal(page.writes.length, 1);
  assert.ok(page.writes[0][1] <= 150000);
  assert.ok(next.slices.quotaHistory.value.quotaColumnsV1);
  checkChart(next);
});

// Start at local midnight, just as the custom range picker does.
const quotaStart = new Date(2026, 8, 24).getTime();
const quotaAt = minutes => iso(quotaStart + minutes * minute).replace(".000Z", "+00:00");
function quotaPoint(minutes, usedPercent = 35, resetsAt = null) {
  return { observedAt: quotaAt(minutes).replace("+00:00", ".1234567+00:00"), windowName: "primary", usedPercent,
    remainingPercent: 100 - usedPercent, resetsAt, source: "codex_app_server_v2", provenance: 0, seriesKey: "a".repeat(64), breakBefore: false };
}

// Use the actual thinning pass, including the independent reading in the official gap.
function sampledWindow(windowName, localOnly = false) {
  const seed = storage(), other = windowName === "primary" ? "secondary" : "primary";
  const local = at => ({ ...quotaPoint(at, 7), windowName, source: "codex_jsonl", seriesKey: null });
  const points = Array.from({ length: 1500 }, (_, i) => localOnly ? local(i)
    : { ...quotaPoint(i < 750 ? i : i + 90), windowName });
  if (!localOnly) points.splice(750, 0, local(780));
  const tail = { ...quotaPoint(1600), windowName: other };
  const first = localOnly ? tail : points[0], last = localOnly ? tail : points.at(-1);
  const run = { windowName: first.windowName, seriesKey: first.seriesKey, accountKey: "A", accountKeySource: "codex_account_id",
    from: first.observedAt, through: last.observedAt, resetTimes: [] };
  seed.accept({ generatedAt: iso(noon), windowStart: quotaAt(0), windowEnd: iso(noon),
    points: [...points, tail], accountRuns: [run], resetEvents: [], localBoundaries: [] }, seed.requestKey(), noon);
  seed.choose(windowName);
  seed.write(true);
  const page = thinnedPage(seed);
  if (windowName === "primary") return page;
  const [key] = page.stored.keys();
  page.stored.set(key, compact({ ...page.slices.quotaHistory, value: { quotaColumnsV1: page.curve("quotaHistory") } }));
  return page.open();
}

for (const [windowName, change] of [["primary", "switch"], ["secondary", "switch"], ["primary", "reassignment"]]) {
  test(`a ${change} withdraws the sampled ${windowName} count from the local gap on screen and on disk`, () => {
    const page = sampledWindow(windowName);
    page.restore();
    page.live("A");
    const meta = p => p.node("#quota-history-meta").textContent;
    assert.match(meta(page), /个历史读数（保存前 1500 个）.*另有 1 个本机观测点/);
    const check = p => {
      assert.equal(p.state.quotaHistoryWindow, windowName);
      assert.equal(p.state.quotaHistoryLastSuccess, noon);
      assert.deepEqual(Array.from(p.state.quotaHistoryPlot, ({ source }) =>
        [source.observedAt, source.usedPercent, source.source]), [[quotaPoint(780).observedAt, 7, "codex_jsonl"]]);
      assert.match(meta(p), /1 个观测点 · 1 个展示点/);
      assert.doesNotMatch(meta(p), /保存前/);
      assert.equal(p.state.quotaHistory.readingCounts?.[windowName], undefined);
    };
    page.later(minute);
    if (change === "switch") page.live("B");
    else {
      const [run] = page.state.quotaHistory.accountRuns;
      page.accept({ generatedAt: iso(noon + minute), points: [quotaPoint(0)],
        accountRuns: [{ ...run, accountKey: "B" }], resetEvents: [] }, page.requestKey(), noon + minute);
      page.render();
    }
    check(page);
    assert.equal(page.stored.size, 0);
    page.write(true);
    const next = page.open(change === "switch" ? "B" : "A");
    next.restore();
    check(next);
  });
}

test("the count left on a legacy copy goes with the first answer for the other window, also in the next save", () => {
  const old = sampledWindow("primary"), history = old.curve("quotaHistory");
  const points = history.points.filter(p => p.source === "codex_jsonl");
  assert.equal(points.length, 1);
  // Old pages removed the official points and their runs, leaving an
  // unqualified count in the folded row. No count source was recorded.
  const [key] = old.stored.keys();
  const { readingCountSources, ...legacy } = history;
  const value = { ...legacy, points: old.foldRows(points), accountRuns: [], resetEvents: [] };
  const stored = new Map([[key, JSON.stringify({ ...old.slices.quotaHistory, account: null, value })]]);
  const page = storage(stored, noon, "B");
  const check = p => {
    assert.match(p.node("#quota-history-meta").textContent, /1 个观测点 · 1 个展示点/);
    assert.doesNotMatch(p.node("#quota-history-meta").textContent, /保存前/);
    assert.equal(p.state.quotaHistoryPlot[0].source.observedAt, points[0].observedAt);
    assert.equal(p.state.quotaHistoryLastSuccess, noon);
  };
  page.restore();
  page.live("B");
  const point = { ...quotaPoint(1600), windowName: "secondary" };
  page.later(minute);
  page.accept({ generatedAt: iso(noon + minute), windowStart: quotaAt(0), windowEnd: iso(noon + minute),
    points: [point], accountRuns: [{ windowName: "secondary", seriesKey: point.seriesKey, accountKey: "B",
      accountKeySource: "codex_account_id", from: point.observedAt, through: point.observedAt }], resetEvents: [] },
  page.requestKey(), noon + minute);
  page.render();
  check(page);
  page.write(true);
  const next = page.open("B");
  assert.equal(next.curve("quotaHistory").readingCounts?.primary, undefined);
  next.restore();
  check(next);
});

test("an older local-only sample still has its count when every bucket has equal extrema", () => {
  const old = sampledWindow("primary", true), [key] = old.stored.keys();
  const { readingCountSources, ...value } = old.slices.quotaHistory.value;
  const page = storage(new Map([[key, JSON.stringify({ ...old.slices.quotaHistory, value })]]));
  page.restore();
  page.live("A");
  assert.equal(page.state.quotaHistoryPlot.length, 601);
  assert.equal(page.state.quotaHistory.readingCounts.primary, 1500);
  assert.match(page.node("#quota-history-meta").textContent, /601 个观测点（保存前 1500 个）/);
});

test("a different login inside a thinned run invalidates its count even if the cut point was not saved", () => {
  const page = sampledWindow("primary");
  page.restore();
  page.live("A");
  const times = p => Array.from(p.state.quotaHistoryPlot, point => point.time);
  const kept = times(page);
  assert.match(page.node("#quota-history-meta").textContent, /保存前 1500 个/);
  const omitted = Array.from({ length: 750 }, (_, i) => quotaPoint(i))
    .find(p => !kept.includes(Date.parse(p.observedAt)));
  assert.ok(omitted);
  const [run] = page.state.quotaHistory.accountRuns;
  page.later(minute);
  page.accept({ generatedAt: iso(noon + minute), windowStart: quotaAt(0), windowEnd: iso(noon + minute),
    points: [omitted], accountRuns: [{ ...run, accountKey: "B", from: omitted.observedAt, through: omitted.observedAt }],
    resetEvents: [] }, page.requestKey(), noon + minute);
  page.render();
  page.write(true);
  const next = page.open("A");
  next.restore();
  for (const p of [page, next]) {
    assert.deepEqual(times(p), kept);
    assert.equal(p.state.quotaHistory.accountRuns.filter(r => r.windowName === "primary").length, 2);
    assert.doesNotMatch(p.node("#quota-history-meta").textContent, /保存前/);
    assert.equal(p.state.quotaHistoryLastSuccess, noon);
  }
});

test("a sampled local window keeps its readings and receipt, but not its count, when the other window updates and is withdrawn", () => {
  const page = sampledWindow("secondary", true);
  page.restore();
  page.live("A");
  const points = plain(page.state.quotaHistoryPlot), meta = p => p.node("#quota-history-meta").textContent;
  const check = p => {
    assert.equal(p.state.quotaHistoryLastSuccess, noon);
    assert.deepEqual(plain(p.state.quotaHistoryPlot), points);
    assert.match(meta(p), new RegExp(` · ${points.length} 个观测点 · `));
  };
  assert.match(meta(page), /个观测点（保存前 1500 个）/);
  const [run] = page.state.quotaHistory.accountRuns;
  const fresh = Array.from({ length: 1300 }, (_, i) => quotaPoint(1600 + i));
  page.accept({ generatedAt: iso(noon + minute), windowStart: quotaAt(0), windowEnd: iso(noon + minute),
    points: fresh, accountRuns: [{ ...run, through: fresh.at(-1).observedAt }], resetEvents: [] }, page.requestKey(), noon + minute);
  page.choose("primary");
  assert.doesNotMatch(meta(page), /保存前/);
  assert.deepEqual(plain(page.keep(page.state.quotaHistory, true).readingCounts), { primary: 1300 });
  page.choose("secondary");
  check(page);
  page.write(true);
  page.live("B");
  check(page);
  page.write(true);
  const next = page.open("B");
  next.restore();
  check(next);
});

for (const outside of [-60, 1500]) {
  test(`a custom date keeps each offscreen run and reset once (${outside < 0 ? "before" : "after"} the day)`, () => {
    const now = quotaStart + 36 * hour, page = storage(new Map(), now);
    const range = { quotaHistoryRangeKey: "custom", quotaHistoryCustomFrom: "2026-09-24", quotaHistoryCustomTo: "2026-09-24" };
    const inside = quotaPoint(30, 7), { windowName, seriesKey } = inside;
    const evidence = (at, shift = 0) => {
      const observedAt = quotaPoint(at).observedAt;
      const run = { windowName, seriesKey, accountKey: "A", accountKeySource: "codex_account_id",
        from: quotaAt(at - 10), through: quotaAt(at + 10 + shift), resetTimes: [observedAt] };
      const reset = { windowName, seriesKey, observedAt, beforeObservedAt: quotaAt(at - 5 - shift),
        beforeUsedPercent: 80, afterUsedPercent: 7 };
      return { run, reset, local: { ...reset, seriesKey: null, source: "codex_jsonl" } };
    };
    const visible = evidence(30), old = evidence(outside), updated = evidence(outside, 1);
    const read = (p, i, rows) => {
      const received = now + i * minute;
      // Only the secondary advances. Sampling missed the primary and its
      // only new reset is outside the selected day, so it adds no point.
      p.accept({ generatedAt: iso(received), windowStart: iso(received - 48 * hour), windowEnd: iso(received),
        points: i ? [{ ...quotaPoint(60, 45), windowName: "secondary" }] : [inside],
        accountRuns: rows.map(r => r.run), resetEvents: rows.map(r => r.reset),
        localBoundaries: rows.map(r => r.local) }, p.requestKey(), received);
      p.render();
    };
    const check = (p, expected) => {
      const { accountRuns, resetEvents, localBoundaries } = p.state.quotaHistory;
      assert.deepEqual([accountRuns.length, resetEvents.length, localBoundaries.length], Array(3).fill(expected.length));
      assert.deepEqual(plain(accountRuns), expected.map(e => e.run));
      assert.deepEqual(plain(resetEvents), expected.map(e => e.reset));
      assert.deepEqual(plain(localBoundaries), expected.map(e => e.local));
      assert.deepEqual(used(p), [7]);
      assert.equal(p.state.quotaHistoryLastSuccess, now);
      assert.deepEqual(Array.from(p.state.quotaHistoryBoundaries.official, e => e.observedAt), [inside.observedAt]);
    };
    Object.assign(page.state, range);
    read(page, 0, outside < 0 ? [old, visible] : [visible, old]);
    for (const i of [1, 2]) {
      read(page, i, [old]);
      check(page, [old, visible]);
    }
    page.write(true);
    const next = page.open();
    Object.assign(next.state, range);
    next.restore();
    check(next, [old, visible]);
    // The timestamp is unchanged, but both the run end and the preceding
    // reading differ. Keep the new evidence first and the old evidence too.
    for (const i of [3, 4]) {
      read(next, i, [updated]);
      check(next, [updated, old, visible]);
    }
  });
}

for (const [tail, later] of [
  ["a reading two minutes into the next day", quotaPoint(1442, 33)],
  ["a later local reading that day", { ...quotaPoint(60, 68), source: "codex_jsonl", seriesKey: null }],
]) {
  test(`closing on secondary keeps the selected day's primary reset despite ${tail}`, () => {
    const now = quotaStart + 36 * hour, page = storage(new Map(), now);
    const range = { quotaHistoryRangeKey: "custom", quotaHistoryCustomFrom: "2026-09-24", quotaHistoryCustomTo: "2026-09-24" };
    const { observedAt, windowName, seriesKey } = quotaPoint(0);
    const reset = { observedAt, windowName, seriesKey, beforeUsedPercent: 80, afterUsedPercent: 7.5 };
    const secondary = { ...quotaPoint(30, 45), windowName: "secondary", seriesKey: "b".repeat(64) };
    const points = [secondary, later];
    const run = ({ windowName, seriesKey, observedAt }) => ({ windowName, seriesKey, accountKey: "A",
      accountKeySource: "codex_account_id", from: observedAt, through: observedAt, resetTimes: [] });
    // Sampling skipped the first primary run. Its verified reset carries the only official reading that day.
    const snapshot = { generatedAt: iso(now), windowStart: iso(now - 48 * hour), windowEnd: iso(now),
      points, resetEvents: [], localBoundaries: [], accountRuns: [
        { ...run(reset), from: quotaAt(-4), through: quotaAt(2), resetTimes: [observedAt], additionalResets: [reset] },
        ...points.filter(p => p.seriesKey).map(run),
      ] };
    const checkPrimary = p => {
      assert.equal(p.state.quotaHistoryWindow, "primary");
      assert.deepEqual({
        points: Array.from(p.state.quotaHistoryPlot, ({ source }) =>
          [source.source, source.observedAt, source.usedPercent, source.remainingPercent]),
        resets: Array.from(p.state.quotaHistoryBoundaries.official, event => event.observedAt),
      }, { points: [["codex_app_server_v2", observedAt, 7.5, 92.5]], resets: [observedAt] });
      assert.match(p.node("#quota-history-summary").textContent, /\b1 次账户确认重置/);
    };
    Object.assign(page.state, range);
    page.live("A");
    page.accept(snapshot, page.requestKey(), now);
    page.render();
    checkPrimary(page);
    page.choose("secondary");
    assert.deepEqual(used(page), [45]);
    page.write(true);
    assert.ok(page.writes[0][1] <= 150000);

    const next = page.open();
    Object.assign(next.state, range);
    next.restore();
    next.live("A");
    assert.equal(next.state.quotaHistoryWindow, "secondary");
    assert.deepEqual(used(next), [45]);
    next.choose("primary");
    checkPrimary(next);
  });
}

for (const [from, to] of [["2026-09-23", "2026-09-23"], ["2026-09-24", "2026-09-25"]]) {
  test(`saving while ${from} to ${to} loads keeps the secondary reset for September 24`, async () => {
    const selected = "2026-09-24", now = quotaStart + 36 * hour, page = storage(new Map(), now);
    const range = { quotaHistoryRangeKey: "custom", quotaHistoryCustomFrom: selected, quotaHistoryCustomTo: selected };
    const windowName = "secondary", seriesKey = "b".repeat(64), observedAt = quotaAt(0);
    const secondary = (at, used) => ({ ...quotaPoint(at, used), windowName, seriesKey, observedAt: quotaAt(at) });
    const reset = { windowName, seriesKey, observedAt, beforeUsedPercent: 90, afterUsedPercent: 43 };
    const run = { windowName, seriesKey, accountKey: "A", accountKeySource: "codex_account_id",
      from: quotaAt(-30), through: quotaAt(1440), resetTimes: [observedAt] };
    const select = (p, start, end) => {
      p.node("#quota-history-custom-from").value = start;
      p.node("#quota-history-custom-to").value = end;
      p.node("#quota-history-custom-range").submit({ preventDefault() {} });
      assert.ok(p.state.quotaHistoryLoading);
    };
    Object.assign(page.state, range);
    page.live("A");
    const key = page.requestKey();
    page.accept({ generatedAt: iso(now), windowStart: iso(now - 48 * hour), windowEnd: iso(now),
      points: [secondary(-30, 90), secondary(0, 43), quotaPoint(30, 33), secondary(1440, 63)],
      resetEvents: [reset], localBoundaries: [], accountRuns: [run] }, key, now);
    page.render();
    assert.deepEqual(used(page), [33]);
    select(page, from, to);
    assert.notEqual(page.state.quotaHistoryRequestKey, key);
    assert.equal(page.state.quotaHistorySnapshotRequestKey, key);
    page.write();
    await page.offline();
    select(page, selected, selected);
    await page.offline();
    page.write(true);

    const next = page.open();
    const kept = next.curve("quotaHistory").points.filter(p => p.windowName === windowName).map(p => [p.observedAt, p.usedPercent]);
    Object.assign(next.state, range);
    next.restore();
    next.live("A");
    assert.deepEqual(used(next), [33]);
    next.choose("secondary");
    const shown = () => ({ points: used(next), resets: Array.from(next.state.quotaHistoryBoundaries.official, e => e.observedAt) });
    const reopened = shown(), expected = { points: [43], resets: [observedAt] };
    select(next, selected, selected);
    await next.offline();
    assert.deepEqual({ kept, reopened, offline: shown() }, { kept: [[observedAt, 43]], reopened: expected, offline: expected });
  });
}

test("90 days of half-hour resets keep the filtered readings, events and owner once", () => {
  const page = storage(), minutes = 90 * 1440;
  const points = Array.from({ length: 1500 }, (_, i) => {
    const at = Math.floor(i * minutes / 1500);
    return quotaPoint(at, 1 + at % 30, quotaAt(at + 30 - at % 30));
  });
  points.at(-1).continuousSince = points[0].observedAt;
  const { windowName, seriesKey } = points[0];
  const resetEvents = Array.from({ length: minutes / 30 - 1 }, (_, i) => ({
    windowName, seriesKey, observedAt: quotaPoint((i + 1) * 30).observedAt, beforeUsedPercent: 30, afterUsedPercent: 1,
  }));
  const owner = { windowName, seriesKey, from: points[0].observedAt, through: quotaAt(minutes),
    accountKey: "A", accountKeySource: "codex_account_id", resetTimes: resetEvents.map(e => e.observedAt) };
  const foreign = quotaPoint(-1, 96);
  const snapshot = { generatedAt: quotaAt(minutes), windowStart: quotaAt(-1), windowEnd: quotaAt(minutes),
    points: [foreign, ...points], resetEvents: [{ ...resetEvents[0], observedAt: foreign.observedAt }, ...resetEvents],
    localBoundaries: [{ ...resetEvents[0], seriesKey: null, source: "codex_jsonl" }],
    accountRuns: [{ ...owner, accountKey: "B", from: foreign.observedAt, through: foreign.observedAt, resetTimes: [foreign.observedAt] }, owner] };
  page.accept(snapshot, page.requestKey(), noon);
  page.render();
  const live = plain(page.state.quotaHistory);
  assert.deepEqual(live.points, points);
  assert.deepEqual(live.resetEvents, resetEvents);
  assert.ok(compact(page.keep(page.state.quotaHistory)).length > 150000);
  page.write(true);
  assert.equal(page.writes.length, 1);
  assert.ok(page.writes[0][1] <= 150000);
  assert.deepEqual(plain(page.state.quotaHistory), live);

  const next = page.open();
  next.restore();
  assert.equal(next.slices.quotaHistory.account, "A");
  assert.equal(next.state.quotaHistoryWindowAccount, "A");
  assert.equal(next.state.cacheProvenance.quotaHistory, true);
  assert.deepEqual(plain(next.state.quotaHistoryPlot), plain(page.state.quotaHistoryPlot));
  assert.deepEqual(plain(next.state.quotaHistoryBoundaries), plain(page.state.quotaHistoryBoundaries));
  assert.deepEqual(plain(next.state.quotaHistory.resetEvents), resetEvents);
  assert.deepEqual(plain(next.state.quotaHistory.localBoundaries), snapshot.localBoundaries);
  assert.deepEqual(plain(next.state.quotaHistory.accountRuns), live.accountRuns.map(({ resetTimes, ...run }) => run));
});

function checkQuotaReopen({ runs, resetEvents = [], range = {}, segments, visible, minimum }) {
  const page = storage(), generatedAt = iso(noon).replace(".000Z", "+00:00");
  const snapshot = { generatedAt, windowStart: iso(noon - 90 * 24 * hour).replace(".000Z", "+00:00"), windowEnd: generatedAt,
    points: runs.flat(), resetEvents, localBoundaries: [], schemaVersion: 1, provider: "codex" };
  const original = plain(snapshot);
  const endpoints = runs.slice(0, segments).map(run => [run[0].observedAt, run.at(-1).observedAt]);
  const checkChart = p => {
    const drawn = p.split(p.state.quotaHistoryPlot);
    const meta = p.node("#quota-history-meta").textContent;
    assert.ok(meta.includes(`${visible} 个历史读数`), meta);
    assert.match(meta, /\d+ 个展示点/);
    assert.doesNotMatch(meta, /原始分钟样本/);
    assert.deepEqual(Array.from(drawn, run => [run[0].source.observedAt, run.at(-1).source.observedAt]), endpoints);
    assert.equal(p.node(".quota-history-line").d.match(/M/g).length, segments);
    assert.deepEqual(plain(p.state.quotaHistoryBoundaries.official), original.resetEvents.map(event => ({ ...event, time: Date.parse(event.observedAt) })));
  };
  Object.assign(page.state, range);
  page.accept(snapshot, page.requestKey(), noon);
  page.render();
  const live = plain(page.state.quotaHistoryPlot);
  assert.equal(live.length, visible);
  checkChart(page);
  page.write(true);
  assert.deepEqual(snapshot, original);
  assert.deepEqual(plain(page.state.quotaHistoryPlot), live);

  const next = page.open();
  Object.assign(next.state, range);
  next.restore();
  const restored = next.state.quotaHistoryPlot;
  assert.ok(restored.length >= minimum,
    `folded ${page.folds.map(text => text.length).join(" → ")} chars, ${page.writes.length} writes, reopened ${restored.length} of ${visible} points (minimum ${minimum})`);
  assert.deepEqual(page.writes.map(([name]) => name), ["quotaHistory"]);
  assert.ok(page.writes[0][1] <= 150000, "written: " + page.writes[0][1]);
  assert.equal(next.state.quotaHistory.readingCounts?.primary ?? restored.length, visible);
  assert.deepEqual(plain(next.state.quotaHistory.resetEvents), original.resetEvents);
  assert.deepEqual(plain(next.state.quotaHistory.localBoundaries), original.localBoundaries);
  checkChart(next);

  // A thinned curve may add continuity evidence. Every field already on a reading must survive.
  const byTime = new Map(live.map(({ source }) => [source.observedAt, source]));
  let previous = -Infinity;
  for (const { source } of restored) {
    assert.ok(source.time > previous);
    previous = source.time;
    const before = byTime.get(source.observedAt);
    assert.ok(before, source.observedAt);
    for (const key of Object.keys(before)) assert.equal(source[key], before[key], `${source.observedAt} ${key}`);
  }
}

test("150 five-hour quota cycles of 10 readings each reopen with all 1500 readings and resets", () => {
  const runs = [], resetEvents = [];
  for (let cycle = 0; cycle < 150; cycle++) {
    const resetsAt = quotaAt((cycle + 1) * 300);
    const run = Array.from({ length: 10 }, (_, i) => quotaPoint(cycle * 300 + i * 30, i + 1, resetsAt));
    const { observedAt, windowName, seriesKey } = run[0];
    if (cycle) resetEvents.push({ observedAt, windowName, beforeUsedPercent: 10, afterUsedPercent: 1, seriesKey });
    runs.push(run);
  }
  checkQuotaReopen({ runs, resetEvents, segments: 150, visible: 1500, minimum: 1500 });
});

test("33 custom days of alternating singletons and pairs reopen with all 679 readings in 453 segments", () => {
  const runs = [];
  for (let i = 0; i < 500; i++) {
    const start = i * 210, first = quotaPoint(start + 90);
    // Only the tail carries the start of the pair on the wire.
    runs.push([quotaPoint(start)], [first, { ...quotaPoint(start + 120), continuousSince: first.observedAt }]);
  }
  const range = { quotaHistoryRangeKey: "custom", quotaHistoryCustomFrom: "2026-09-24", quotaHistoryCustomTo: "2026-10-26" };
  checkQuotaReopen({ runs, range, segments: 453, visible: 679, minimum: 679 });
});

test("a custom range ending today keeps a reading and both kinds of reset at the clock's exact millisecond", () => {
  const now = new Date(2026, 11, 22, 12).getTime(), page = storage(new Map(), now);
  const date = "2026-12-22", range = { quotaHistoryRangeKey: "custom", quotaHistoryCustomFrom: date, quotaHistoryCustomTo: date };
  const points = [87, 12].map((used, i) => ({ ...quotaPoint(0, used, iso(now + i * 5 * hour)), observedAt: iso(now + (i - 1) * minute) }));
  const { observedAt, windowName, seriesKey } = points[1];
  const reset = { observedAt, windowName, seriesKey, beforeUsedPercent: 87, afterUsedPercent: 12 };
  const snapshot = { generatedAt: iso(now), windowStart: iso(now - 24 * hour), windowEnd: iso(now), points,
    resetEvents: [reset], localBoundaries: [{ ...reset, seriesKey: null, source: "codex_jsonl" }] };
  const check = p => {
    assert.deepEqual(Array.from(p.state.quotaHistoryPlot, p => p.source.usedPercent), [87, 12]);
    for (const kind of ["official", "local"])
      assert.deepEqual(Array.from(p.state.quotaHistoryBoundaries[kind], marker => marker.time), [now]);
  };
  Object.assign(page.state, range);
  page.accept(snapshot, page.requestKey(), now);
  page.render();
  check(page);
  page.write(true);
  const next = storage(new Map(page.stored), now + 1);
  Object.assign(next.state, range);
  next.restore();
  check(next);
});

test("what nobody has drawn, or what is too large, leaves the one before", () => {
  const page = storage();
  page.save("speed", { points: [{ a: 1 }] }, "/speed");
  page.write(true);
  page.save("speed", { points: [{ a: "x".repeat(200000) }] }, "/speed");
  page.save("quotaHistory", day(3), "range:1:1");
  page.write(true);
  assert.deepEqual(page.writes.map(([name]) => name), ["speed"]);
  assert.deepEqual(page.open().curve("speed").points, [{ a: 1 }]);
});

test("a page that is hidden after every short look writes the panels once an hour, and when it is closed", () => {
  const page = storage(), count = name => page.writes.filter(([one]) => one === name).length;
  const snapshot = day(2);
  draw(page, snapshot);
  for (let look = 0; look < 360; look++) { // three hours
    page.save("overview", { look }, "/live");
    page.save("speed", { points: [{ look }] }, "/speed");
    page.save("quotaHistory", snapshot, page.requestKey());
    page.write();
    page.later(30000);
  }
  assert.equal(count("overview"), 18, "as before");
  assert.equal(count("speed"), 3);
  assert.equal(count("quotaHistory"), 3);
  page.write(true);
  assert.equal(count("quotaHistory"), 4);
  assert.equal(page.open().curve("speed").points[0].look, 359);
});

// The order of the reads.
function reader({ provider = "codex", hidden = [], answered = {} } = {}) {
  const asked = [], waiting = [], now = noon;
  const state = { wantedCards: new Set(), unseenRun: 0, readWaiters: [], auxiliaryLoading: false, advancedAnalyticsLoading: false, cacheProvenance: { usageCapacity: true, speed: true, advancedFlow: true, runway: true, ...answered.provenance },
    auxiliarySliceLastSuccess: { sessionCatalog: 0, usageCapacity: 0 }, ...answered.state };
  const document = { hidden: false, body: { dataset: { provider } } };
  const read = (...ids) => () => new Promise(done => {
    asked.push(ids.filter(id => state.wantedCards.has(id)).join());
    waiting.push(done);
  });
  const context = { state, document, token: "t", view: "full", Date: class extends Date { static now() { return now; } }, whenIdle: async () => {},
    advancedAnalyticsRefreshMilliseconds: { active: 30000 }, auxiliarySliceRefreshMilliseconds: { sessionCatalog: 600000 }, adoptCodexGlancePrewarm() {},
    $: name => ({ classList: { contains: () => hidden.some(id => name.includes(id)) } }),
    refreshSpeed: read("speed"), refreshAuxiliary: read("usage-summary", "sessions"),
    refreshAdvancedAnalytics: read("advanced-token-flow", "runway-analytics") };
  const reads = runInNewContext(between("const panelAnsweredAt = Object.freeze({", 'window.addEventListener("tokenscope:glance-prewarm"') + "\n({ readRestOfCodexPage, readAheadForCodex })", context);
  const settle = async () => { for (let i = 0; i < 5; i++) await new Promise(setImmediate); };
  return { ...reads, state, document, asked, settle, async answer(index = 0) { waiting.splice(index, 1)[0](); await settle(); } };
}
const panels = ["sessions", "speed", "advanced-token-flow", "runway-analytics"];

test("a cold page asks for its panels one after the other, from the top down, and leaves none marked", async () => {
  const page = reader();
  void page.readRestOfCodexPage();
  await page.settle();
  for (let i = 0; i < panels.length; i++) { assert.deepEqual(page.asked, panels.slice(0, i + 1)); await page.answer(); }
  assert.equal(page.state.wantedCards.size, 0);
});

test("reopening refreshes the kept flow, burn and session context in one analytics pass alongside the catalog", async () => {
  const page = reader({ answered: { provenance: { sessionCatalog: true, speed: false },
    state: { auxiliaryLoading: true, speedLastSuccess: new Date(noon) } } });
  const finished = page.readRestOfCodexPage();
  await page.settle();
  assert.deepEqual(page.asked, [], "summary and capacity still have priority");
  page.state.auxiliaryLoading = false;
  for (const done of page.state.readWaiters.splice(0)) done();
  await page.settle();
  assert.deepEqual(page.asked, ["sessions", "advanced-token-flow,runway-analytics"], "both reads start before either answers");
  await page.answer(1);
  assert.ok(page.state.wantedCards.has("runway-analytics"), "the catalog can still change the selected session");
  await page.answer();
  await finished;
  assert.equal(page.state.wantedCards.size, 0);
  assert.equal(page.asked.length, 2, "no duplicate reads");
});

test("reopening skips a hidden flow and keeps speed in its own pass", async () => {
  const page = reader({ hidden: ["advanced-token-flow"], answered: { provenance: { sessionCatalog: true } } });
  const finished = page.readRestOfCodexPage();
  await page.settle();
  assert.deepEqual(page.asked, ["sessions", "runway-analytics"]);
  await page.answer();
  assert.equal(page.asked.length, 2);
  await page.answer();
  assert.deepEqual(page.asked, ["sessions", "runway-analytics", "speed"]);
  await page.answer();
  await finished;
  assert.equal(page.state.wantedCards.size, 0);
});

test("a pending overview idle callback cannot cancel the page that opened in the meantime", async () => {
  const page = reader({ provider: "overview", answered: { provenance: { sessionCatalog: true, speed: false },
    state: { speedLastSuccess: new Date(noon) } } });
  const ahead = page.readAheadForCodex();
  page.document.body.dataset.provider = "codex";
  const opened = page.readRestOfCodexPage();
  await page.settle();
  assert.deepEqual(page.asked, ["sessions", "advanced-token-flow,runway-analytics"]);
  await page.answer();
  await page.answer();
  await Promise.all([ahead, opened]);
  assert.equal(page.state.wantedCards.size, 0);
});

test("it waits for the first screen, and does not ask for a hidden card or one that has just been answered", async () => {
  const page = reader({ hidden: ["sessions"], answered: { provenance: { speed: false }, state: { speedLastSuccess: new Date(noon - 5000), auxiliaryLoading: true } } });
  void page.readRestOfCodexPage();
  await page.settle();
  assert.deepEqual(page.asked, []);
  page.state.auxiliaryLoading = false;
  for (const done of page.state.readWaiters.splice(0)) done();
  await page.settle();
  await page.answer();
  assert.deepEqual(page.asked, ["advanced-token-flow", "runway-analytics"]);
});

test("reading ahead stops when the window is put away or the page is opened, which then goes on by itself", async () => {
  const away = reader({ provider: "overview" });
  void away.readAheadForCodex();
  await away.settle();
  assert.deepEqual(away.asked, ["usage-summary"]);
  away.document.hidden = true;
  await away.answer();
  assert.equal(away.asked.length, 1);
  const opened = reader({ provider: "overview" });
  void opened.readAheadForCodex();
  await opened.settle();
  opened.document.body.dataset.provider = "codex";
  void opened.readRestOfCodexPage();
  await opened.answer();
  await opened.answer();
  assert.deepEqual(opened.asked.filter(id => id === "sessions").length, 1);
});

test("reading ahead does not repeat within ten minutes", async () => {
  const at = new Date(noon - 9 * minute), page = reader({ provider: "overview", answered: { provenance: { usageCapacity: false, speed: false, advancedFlow: false, runway: false },
    state: { auxiliarySliceLastSuccess: { sessionCatalog: +at, usageCapacity: +at }, speedLastSuccess: at, advancedFlowLastSuccess: at, runwayLastSuccess: at } } });
  await page.readAheadForCodex();
  assert.deepEqual(page.asked, []);
});

test("a kept quota number says nothing of its account only while that is the one signed in", () => {
  const remark = ({ kept, live, answered = true }) => runInNewContext(between("function quotaAccountOfNow()", "// What the last look left") + between("function cycleAccount(", "// Another plan or window") + "\nkeptAccountRemark('runway')", {
    lastGoodDashboardCache: { slices: { runway: { account: kept } } }, state: { overview: {}, cacheProvenance: { overview: !answered } },
    liveQuota: { current: live && { lead: { accountKey: live, accountKeySource: "codex_account_id" } } } });
  assert.equal(remark({ kept: "a", live: "a" }), "");
  assert.equal(remark({ kept: "a", answered: false }), "", "The live reading is still on its way.");
  for (const one of [{ kept: "a" }, { kept: "a", live: "b" }, { live: "a" }]) assert.equal(remark(one), " · 正在确认账户", JSON.stringify(one));
});

test("a restored copy loses its sampled count with the first claim that cuts it, even at a reading the sample left out", () => {
  const primary = Array.from({ length: 1500 }, (_, i) => quotaPoint(i < 750 ? i + 1 : i + 91, 1 + 5 * (i % 15)));
  const earlier = { ...quotaPoint(0), seriesKey: "b".repeat(64) };
  // An older service leaves the key out; its runs then say null.
  const unnamed = primary.map(({ seriesKey, ...point }) => point);
  const run = (first, last = first, accountKey = "A") => ({ windowName: first.windowName, seriesKey: first.seriesKey ?? null,
    accountKey, accountKeySource: "codex_account_id", from: first.observedAt, through: last.observedAt, resetTimes: [] });
  function receive(page, points, accountRuns, at = noon) {
    page.later(at - noon);
    page.accept({ generatedAt: iso(at), windowStart: quotaAt(0), windowEnd: iso(at), points, accountRuns,
      resetEvents: [], localBoundaries: [] }, page.requestKey(), at);
    page.render();
  }
  const plotted = p => Array.from(p.state.quotaHistoryPlot, ({ source }) => [source.observedAt, source.source, source.usedPercent]);
  const meta = p => p.node("#quota-history-meta").textContent;
  const breaks = p => p.state.quotaHistory.points.filter(point => point.breakBefore).length;

  for (const [name, points, runs, other] of [
    ["an unclaimed series", primary, []],
    ["a series without a key", unnamed, [run(unnamed[0], unnamed.at(-1))]],
    ["an earlier series that is not drawn", [earlier, ...primary], [run(earlier), run(primary[0], primary.at(-1))], earlier],
  ]) {
    const seed = storage();
    receive(seed, points, runs);
    seed.write(true);
    const page = thinnedPage(seed);
    page.restore();
    page.live("A");
    const kept = plotted(page), before = breaks(page), seen = new Set(kept.map(([at]) => at));
    assert.match(meta(page), new RegExp(` · ${kept.length} 个历史读数（保存前 1500 个）`), name);
    const claimed = other ?? points.find(point => !seen.has(point.observedAt));
    assert.ok(claimed && !seen.has(claimed.observedAt), name);
    receive(page, [{ ...claimed, seriesKey: claimed.seriesKey ?? null }], [run(claimed, claimed, "B")], noon + minute);
    page.write(true);
    const next = page.open("A");
    next.restore();
    next.live("A");
    for (const p of [page, next]) {
      assert.deepEqual(plotted(p), kept, name);
      assert.equal(breaks(p), before + (other ? 0 : 1), name);
      assert.ok(!p.state.quotaHistory.accountRuns.some(r => r.accountKey === "B"), name);
      assert.match(meta(p), new RegExp(` · ${kept.length} 个历史读数 · `), name);
      assert.equal(p.state.quotaHistoryLastSuccess, noon, name);
    }
  }

  // Saving on secondary intentionally leaves just the last local reading of a sampled primary.
  const secondary = Array.from({ length: 8 }, (_, i) => ({ ...quotaPoint(1600 + i, 11 + i), windowName: "secondary" }));
  const page = sampledWindow("primary", true);
  page.restore();
  page.live("A");
  assert.match(meta(page), /个观测点（保存前 1500 个）/);
  const tail = plotted(page).slice(-1);
  receive(page, secondary, [run(secondary[0], secondary.at(-1))], noon + minute);
  page.choose("secondary");
  page.write(true);
  const next = page.open();
  next.restore();
  assert.deepEqual(plotted(next), secondary.map(point => [point.observedAt, point.source, point.usedPercent]));
  assert.equal(next.state.quotaHistoryLastSuccess, noon + minute);
  next.choose("primary");
  const check = p => {
    assert.deepEqual(plotted(p), tail);
    assert.match(meta(p), / · 1 个观测点 · 1 个展示点/);
    assert.equal(p.state.quotaHistoryLastSuccess, noon);
  };
  check(next);
  next.live("B");
  check(next);
  next.write(true);
  const switched = next.open("B");
  switched.restore();
  check(switched);
});

test("mixed official-local thinning, already-excluded claims, custom dates and preview rollback identity stay exact", () => {
  const S_MAIN = "a".repeat(64), DAY = 24 * hour;
  const ptAt = (ms, used, extra = {}) => ({
    observedAt: iso(ms), windowName: "primary", usedPercent: used, remainingPercent: 100 - used,
    resetsAt: null, source: "codex_app_server_v2", provenance: "exact", seriesKey: S_MAIN, breakBefore: false, ...extra,
  });
  const mkRun = (first, last = first, accountKey = "A") => ({
    windowName: first.windowName, seriesKey: first.seriesKey ?? null, accountKey,
    accountKeySource: "codex_account_id", from: first.observedAt, through: last.observedAt, resetTimes: [],
  });
  const seedThinned = (snapshot, { who = "A", setup = () => {} } = {}) => {
    const p = storage(new Map(), noon, who);
    setup(p);
    p.accept(snapshot, p.requestKey(), noon);
    p.render();
    p.write(true);
    return thinnedPage(p);
  };

  // 1. Mixed official (1200 -> 800 kept) + local gap (400 kept): count is official-only so an omitted official claim clears it.
  {
    const official = [
      ...Array.from({ length: 800 }, (_, i) => ptAt(noon - 60 * DAY + i * 30 * minute, 10 + (i % 50))),
      ...Array.from({ length: 400 }, (_, i) => ptAt(noon - 16 * DAY + i * 30 * minute, 20 + (i % 50))),
    ];
    const local = Array.from({ length: 400 }, (_, i) => ptAt(noon - 38 * DAY + i * 30 * minute, 5 + (i % 40),
      { source: "codex_jsonl", seriesKey: null }));
    const all = { generatedAt: iso(noon), windowStart: iso(noon - 90 * DAY), windowEnd: iso(noon),
      points: [...official, ...local].sort((a, b) => Date.parse(a.observedAt) - Date.parse(b.observedAt)),
      resetEvents: [], localBoundaries: [], accountRuns: [] };
    const page = seedThinned(all);
    page.restore();
    page.live("A");
    const kept = new Set(page.state.quotaHistory.points.map(p => p.observedAt));
    const cut = official.find(p => !kept.has(p.observedAt));
    assert.ok(cut);
    assert.equal(page.state.quotaHistory.readingCounts?.primary, 1200);
    page.later(minute);
    page.accept({ generatedAt: iso(noon + minute), windowStart: all.windowStart, windowEnd: iso(noon + minute),
      points: [cut], accountRuns: [mkRun(cut, cut, "B")], resetEvents: [], localBoundaries: [] },
      page.requestKey(), noon + minute);
    page.render();
    assert.equal(page.state.quotaHistory.readingCounts?.primary, undefined);
    page.write(true);
    const reopened = page.open("A");
    reopened.restore();
    assert.equal(reopened.state.quotaHistoryPlot.length, page.state.quotaHistoryPlot.length);
    assert.equal(reopened.state.quotaHistory.readingCounts?.primary, undefined);
  }

  // 2. Preview rollback keeps exact object identity when readingCounts did not change, so closing saves accepted updates.
  {
    const own = Array.from({ length: 1500 }, (_, i) => ptAt(noon - 60 * DAY + i * 10 * minute, 10 + (i % 60)));
    const secOld = [ptAt(noon - 2 * hour, 12, { windowName: "secondary" })];
    const secNew = [ptAt(noon + 10 * minute, 24, { windowName: "secondary" })];
    const all = { generatedAt: iso(noon), windowStart: iso(noon - 90 * DAY), windowEnd: iso(noon),
      points: [...own, ...secOld], resetEvents: [], localBoundaries: [], accountRuns: [] };
    const page = seedThinned(all);
    page.restore();
    page.live("A");
    page.later(10 * minute);
    page.accept({ generatedAt: iso(noon + 10 * minute), windowStart: all.windowStart, windowEnd: iso(noon + 10 * minute),
      points: secNew, accountRuns: [mkRun(secNew[0], secNew[0], "A")], resetEvents: [], localBoundaries: [] },
      page.requestKey(), noon + 10 * minute);
    page.render();
    page.live(null);
    const theirs = ptAt(noon - 30 * DAY, 55);
    page.later(minute);
    page.accept({ generatedAt: iso(noon + 11 * minute), windowStart: all.windowStart, windowEnd: iso(noon + 11 * minute),
      points: [theirs], accountRuns: [mkRun(theirs, theirs, "B")], resetEvents: [], localBoundaries: [] },
      page.requestKey(), noon + 11 * minute);
    page.render();
    page.live("A");
    assert.equal(page.state.quotaHistory, page.slices.quotaHistory.value);
    const beforeWrites = page.writes.length;
    page.write(true);
    assert.equal(page.writes.length - beforeWrites, 1);
    const reopened = page.open("A");
    reopened.restore();
    reopened.choose("secondary");
    assert.equal(reopened.state.quotaHistory.points.filter(p => p.windowName === "secondary").at(-1)?.usedPercent, 24);
  }

  // 3. A foreign claim already excluded when thinning an unclaimed curve does not drop the count or add extra writes,
  // while a new foreign claim outside the excluded span still drops the count.
  {
    const theirs = Array.from({ length: 10 }, (_, i) => ptAt(noon - 75 * DAY + i * 5 * minute, 40 + i));
    const own = Array.from({ length: 1500 }, (_, i) => ptAt(noon - 60 * DAY + i * 10 * minute, 10 + (i % 60)));
    const secA = ptAt(noon - minute, 15, { windowName: "secondary" });
    const claim = mkRun(theirs[0], theirs.at(-1), "B");
    const all = { generatedAt: iso(noon), windowStart: iso(noon - 90 * DAY), windowEnd: iso(noon),
      points: [...theirs, ...own, secA], resetEvents: [], localBoundaries: [], accountRuns: [claim, mkRun(secA, secA, "A")] };
    const page = seedThinned(all);
    page.restore();
    page.live("A");
    assert.equal(page.state.quotaHistory.readingCounts?.primary, 1500);
    page.live(null);
    const beforeWrites = page.writes.length;
    page.later(minute);
    page.accept({ ...all, generatedAt: iso(noon + minute), windowEnd: iso(noon + minute) },
      page.requestKey(), noon + minute);
    page.render();
    assert.equal(page.state.quotaHistory.readingCounts?.primary, 1500);
    assert.equal(page.writes.length - beforeWrites, 0);
    const newCut = own[25];
    page.later(minute);
    page.accept({ ...all, generatedAt: iso(noon + 2 * minute), windowEnd: iso(noon + 2 * minute),
      accountRuns: [claim, mkRun(secA, secA, "A"), mkRun(newCut, newCut, "B")] }, page.requestKey(), noon + 2 * minute);
    page.render();
    assert.equal(page.state.quotaHistory.readingCounts?.primary, undefined);
  }

  // 4. Custom date selection ignores a foreign claim after the chosen end date.
  {
    const setup = p => Object.assign(p.state, {
      quotaHistoryRangeKey: "custom", quotaHistoryCustomFrom: "2026-11-12", quotaHistoryCustomTo: "2026-12-12",
    });
    const drawn = Array.from({ length: 1500 }, (_, i) => ptAt(noon - 39 * DAY + i * 25 * minute, 10 + (i % 60)));
    const recent = Array.from({ length: 5 }, (_, i) => ptAt(noon - 4 * DAY + i * 5 * minute, 30 + i));
    const secA = ptAt(noon - 11 * DAY, 15, { windowName: "secondary" });
    const first = { generatedAt: iso(noon), windowStart: iso(noon - 41 * DAY), windowEnd: iso(noon),
      points: [...drawn, ...recent, secA], resetEvents: [], localBoundaries: [], accountRuns: [mkRun(secA, secA, "A")] };
    const seed = storage(new Map(), noon, "A");
    setup(seed);
    seed.accept(first, seed.requestKey(), noon);
    seed.render();
    seed.write(true);
    const slice = seed.slices.quotaHistory;
    const text = JSON.stringify({ ...slice, value: seed.eachCurve(seed.keep(slice.value, true), seed.foldRows) });
    const [key] = seed.stored.keys();
    const page = storage(new Map([[key, text]]), noon, "A");
    setup(page);
    page.restore();
    page.live("A");
    assert.equal(page.state.quotaHistory.readingCounts?.primary, 1500);
    page.live(null);
    page.later(minute);
    page.accept({ ...first, generatedAt: iso(noon + minute), windowEnd: iso(noon + minute),
      accountRuns: [mkRun(secA, secA, "A"), mkRun(recent[0], recent.at(-1), "B")] }, page.requestKey(), noon + minute);
    page.render();
    assert.equal(page.state.quotaHistory.readingCounts?.primary, 1500);
  }
});
