import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { compileFunction, runInNewContext } from "node:vm";
import * as coverage from "../../src/TokenScope.App/wwwroot/quota-history-coverage.js";
import * as lastReplies from "../../src/TokenScope.App/wwwroot/last-replies.js";
import { createSupplierStore, storeKey } from "../../src/TokenScope.App/wwwroot/supplier-store.js";

// Use the page fixture from openai-order without registering its tests a second time.
const read = path => readFile(new URL(path, import.meta.url), "utf8");
const order = await read("./openai-order.spec.mjs");
function fixture(from, through = from) {
  const start = order.indexOf(from), last = order.indexOf(through, start), end = order.indexOf("\n}", last);
  assert.ok(start >= 0 && last >= start && end > last, from);
  return order.slice(start, end + 2) + "\n";
}
const rawBrowser = fixture("function between(", "function browser(")
  .replace("removeItem: key => data.delete(key) };", "removeItem: key => data.delete(key) }, allPages = [];")
  .replace("Date: Clock, localStorage, liveQuota,",
    `Date: Clock, localStorage: Object.create(localStorage, {
      getItem: { value: k => localStorage.getItem(k) }, key: { value: i => localStorage.key(i) }, length: { get: () => localStorage.length },
      setItem: { value(k, v) { localStorage.setItem(k, v); for (const other of allPages) if (other !== events) other.storage?.({ key: k, newValue: v }); } },
      removeItem: { value(k) { localStorage.removeItem(k); for (const other of allPages) if (other !== events) other.storage?.({ key: k, newValue: null }); } },
    }), liveQuota,`)
  .replace("addEventListener(name, fn) { events[name] = fn; } };",
    "addEventListener(name, fn) { events[name] = fn; } };\n    allPages.push(events);");
const load = compileFunction(rawBrowser
  + fixture("function unsignedHistory(") + fixture("function loginSample(") + fixture("async function receiveHistory(")
  + fixture("function legacyRowsUnderB(") + fixture("function windowValues(")
  + "return { browser, curve, combined, answer, chart, unsignedHistory, loginSample, receiveHistory,"
  + " legacyRowsUnderB, windowValues, overview, A, B, start, minute, iso };",
  ["app", "assert", "runInNewContext", "coverage", "createSupplierStore", "storeKey"]);
const { browser, curve, combined, answer, chart, unsignedHistory, loginSample, receiveHistory,
  legacyRowsUnderB, windowValues, overview, A, B, start, minute, iso } =
  load(await read("../../src/TokenScope.App/wwwroot/app.js"), assert, runInNewContext, { ...coverage, ...lastReplies }, createSupplierStore, storeKey);

for (const kind of ["earlier A", "local"]) {
  test(`a scope change with /live first still shows A's new poll after a gap reply containing B and ${kind}`, async () => {
    const { open, advance } = browser(), p = await open("codex", B);
    const earlier = kind === "local" ? unsignedHistory("local", curve(43, start - 10 * minute)) : curve(7, start - 10 * minute);
    const b = curve(33, start, B);
    await receiveHistory(p, start, earlier, b);
    advance(15000);
    await p.live(null);
    await receiveHistory(p, advance(1000), earlier, b);
    assert.equal(p.last(), 33);

    const a = loginSample(advance(15000), A), first = p.requests.length;
    await p.scopeChanged()(a.live);
    // Either keep the read started by the notification or replace it on confirmation.
    for (const request of p.requests.slice(first)) await answer(request, combined(earlier, b, a.packet));
    assert.equal(p.last(), 13);
    assert.ok(!chart(p).used.includes(33));
  });
}

test("a second /live update for B does not restart a seven-day read over a cold anonymous preview", async () => {
  const { open, advance } = browser(), p = await open("codex", B);
  advance(15000);
  await p.live(null);
  await receiveHistory(p, advance(6000), unsignedHistory("anonymous"));
  assert.equal(p.last(), 12);
  p.state.quotaHistoryRangeKey = "7";
  void p.read();
  const at = advance(9000), b = loginSample(at, B);
  await p.live(b.live);
  const pending = p.requests.at(-1), count = p.requests.length;
  assert.equal(pending.path, "/api/v1/quota/history?days=7");
  const next = loginSample(advance(15000), B);
  next.live.codex.quotaAssessment.lead.usedPercent = 34;
  await p.live(next.live);
  await answer(pending, { ...b.packet, windowStart: iso(at - 7 * 86400000) });
  assert.equal(p.requests.length, count, "same login, same range, still within the request timeout");
  assert.equal(p.last(), 33);
});

for (const kind of ["local", "anonymous"]) {
  test(`a failed ${kind} history refresh does not put a confirmed login back in the waiting state`, async () => {
    const { open, advance } = browser(), p = await open("codex", B);
    await receiveHistory(p, start, unsignedHistory(kind, curve(33, start, B)));
    advance(minute);
    await p.live(B);
    const read = p.read();
    await answer(p.requests.at(-1), new Error("offline"));
    await read;
    const badge = p.node("#quota-history-badge");
    assert.equal(p.last(), 33);
    assert.match(badge.textContent, /失败/);
    assert.doesNotMatch(badge.className, /\bofficial\b/);
    assert.doesNotMatch(badge.textContent, /正在确认账户/);
  });
}

test("after a late A meets a newer saved B overview, a fresh A login can keep its history on reload", async () => {
  const { open, advance } = browser(), old = await open("overview", B), other = await open("overview", B);
  const a = loginSample(advance(10000), A), deliverA = old.beginLive();
  const b = loginSample(advance(5000), B), deliverB = other.beginLive();
  other.select();
  const history = [curve(33, start, B), a.packet, b.packet];
  await receiveHistory(other, advance(1000), ...history);
  other.hide(); // Save the curve before the newer confirmation is written with the overview.
  await deliverB(b.live);
  other.close();
  assert.equal(old.saved().account, B);
  await deliverA(a.live);

  const again = loginSample(advance(15000), A);
  await old.scopeChanged()(again.live);
  old.select();
  await receiveHistory(old, advance(1000), ...history, again.packet);
  assert.deepEqual(chart(old).used, [13, 13]);
  old.close();
  assert.deepEqual(chart(await open("codex", A)).used, [13, 13]);
});

for (const [owners, local] of [["B"], ["A"], ["A+B"], ["A", "primary"], ["A+B", "secondary"]]) {
  const preview = owners + (local ? ` with a local ${local}` : "");
  test(`B returns during a seven-day read and filters the one-day preview of ${preview}`, async () => {
    const { open, advance } = browser(), p = await open("codex", null), initial = p.opened();
    advance(1000);
    await initial(B);
    const received = advance(15000);
    await p.live(null);
    // The first reply was built on open and arrives while /live has no login.
    const parts = [];
    if (local) parts.push(unsignedHistory("local", curve(43, start - 20 * minute, B, local)));
    if (owners.includes("A")) parts.push(curve(13, start - 10 * minute, A));
    if (owners.includes("B")) parts.push(curve(33, start, B));
    await receiveHistory(p, start, ...parts);
    if (owners.includes("B")) assert.equal(p.last(), 33);
    p.state.quotaHistoryRangeKey = "7";
    const read = p.read(), seven = p.requests.at(-1);
    assert.equal(seven.path, "/api/v1/quota/history?days=7");
    advance(3000);
    await p.live(B);
    const retained = chart(p).used, receipt = p.state.quotaHistoryLastSuccess;
    const label = p.node("#quota-history-badge").textContent;
    const history = p.state.quotaHistory;
    assert.ok(!history?.accountRuns?.some(run => run.accountKey === A));
    if (local) assert.deepEqual(windowValues(history, local), [41, 42, 43]);

    const at = advance(1000), next = loginSample(at, B).packet;
    Object.assign(next.points[0], { usedPercent: 34, remainingPercent: 66 });
    await answer(seven, { ...combined(...parts, next), windowStart: iso(at - 7 * 86400000) });
    await read;
    const expected = owners.includes("B") ? [31, 32, 33] : local ? [41, 42, 43] : [];
    assert.deepEqual({ retained, reads: p.requests.length, latest: p.last() }, { retained: expected, reads: 2, latest: 34 });
    if (owners.includes("B")) {
      assert.ok(history.accountRuns.some(run => run.accountKey === B));
      assert.doesNotMatch(label, /正在确认账户/, "the selected window and live login already agree");
    }
    if (expected.length) {
      assert.equal(receipt, received);
      assert.match(label, /显示上一范围/);
      assert.ok(label.includes(new Date(received).toLocaleTimeString("zh-CN")), label);
    }
    assert.doesNotMatch(p.node("#quota-history-badge").textContent, /上一范围/);
  });
}

for (const current of [true, false]) {
  const poll = current ? "the exact live poll" : "only an earlier poll at the same percentage";
  test(`B changes to A without notification and the gap reply contains ${poll}`, async () => {
    const { open, advance } = browser(), p = await open("codex", B), b = curve(33, start, B);
    await receiveHistory(p, start, b);
    advance(minute);
    await p.live(null);
    const a = loginSample(advance(10000), A), confirm = p.beginLive();
    const parts = current ? [b, a.packet] : [loginSample(start - 10 * minute, A).packet, b];
    await receiveHistory(p, advance(1000), ...parts);
    assert.equal(p.requests.length, 2);
    await confirm(a.live);
    if (!current) {
      assert.equal(p.requests.length, 3, "the earlier 13% cannot stand in for this login");
      await receiveHistory(p, advance(1000), ...parts, a.packet);
    }
    assert.equal(p.last(), 13);
    assert.ok(!chart(p).used.includes(33));
    assert.equal(p.state.quotaHistoryPlot.at(-1).source.observedAt, a.live.codex.quotaAssessment.lead.observedAt);
    assert.equal(p.requests.length, current ? 2 : 3);
  });
}

test("an offline /live keeps the unverified account warning on legacy history under B", async () => {
  const { open, advance } = legacyRowsUnderB(), p = await open("codex", B);
  const badge = p.node("#quota-history-badge");
  assert.match(badge.textContent, /账户未核实/);
  advance(minute);
  await p.live(new Error("offline"));
  assert.deepEqual(chart(p).used, [90, 13, 14]);
  assert.doesNotMatch(badge.className, /\bofficial\b/);
  assert.ok(badge.textContent.includes(new Date(start).toLocaleTimeString("zh-CN")), badge.textContent);
  assert.match(badge.textContent, /账户未核实/);
});

for (const owner of [B, A]) {
  test(`confirming ${owner === B ? "B" : "A"} from an older reply keeps the same-range failure after a scope change`, async () => {
    const { open, advance } = browser(), p = await open("codex", B);
    const a = curve(7, start - 10 * minute, A), b = curve(33, start, B);
    await receiveHistory(p, start, a, b);
    advance(minute);
    await p.live(null);
    const newer = loginSample(advance(8000), B).packet;
    Object.assign(newer.points[0], { usedPercent: 34, remainingPercent: 66 });
    const received = advance(1000);
    await receiveHistory(p, received, a, b, newer);
    advance(15 * minute);
    const confirm = p.scopeChanged(), request = p.requests.at(-1);
    assert.equal(request.path, "/api/v1/quota/history?days=1");
    await answer(request, new Error("offline"));
    const badge = p.node("#quota-history-badge");
    assert.match(badge.textContent, /失败/);
    await confirm(owner);
    assert.equal(p.last(), owner === B ? 34 : 7);
    assert.equal(p.state.quotaHistoryLastSuccess, received);
    assert.match(badge.textContent, /失败/);
    assert.ok(badge.textContent.includes(new Date(received).toLocaleTimeString("zh-CN")), badge.textContent);
    assert.doesNotMatch(badge.className, /\bofficial\b/);
    assert.match(p.node("#quota-history-meta").textContent, /offline/);

    const at = advance(1000), fresh = owner === B ? 35 : 13;
    await receiveHistory(p, at, curve(fresh, at, owner));
    assert.equal(p.last(), fresh);
    assert.equal(p.state.quotaHistoryLastSuccess, at);
    assert.doesNotMatch(badge.textContent, /失败/);
  });
}

// A cold page with no saved curve has no SVG path yet.
const plotted = page => Array.from(page.state.quotaHistoryPlot, point => point.source.usedPercent);

function poll(at, owner, used) {
  const { live, packet } = loginSample(at, owner);
  live.codex.quotaAssessment.lead.usedPercent = used;
  Object.assign(packet.points[0], { usedPercent: used, remainingPercent: 100 - used });
  return { live, packet };
}

for (const gap of ["fails", "loses the primary owner"]) {
  test(`closing after /live ${gap} keeps B's unsaved manually selected window`, async () => {
    const { open, advance } = browser(), p = await open("codex", B, B);
    await receiveHistory(p, start, curve(33, start, B), curve(33, start - minute, B, "secondary"));
    const select = p.node("#quota-history-window");
    for (const name of ["secondary", "primary"]) {
      assert.ok(select.innerHTML.includes(`value="${name}"`));
      p.choose(name);
      assert.equal(select.value, name);
    }
    assert.equal(p.saved(), null);
    const conflict = overview(advance(2 * minute), B, B);
    Object.assign(conflict.codex.quotaAssessment.lead, { hasConflict: true, accountKey: null, accountKeySource: null });
    await p.live(gap === "fails" ? new Error("offline") : conflict);
    assert.deepEqual(plotted(p), [31, 32, 33]);
    p.close();
    advance(minute);
    const restored = await open("codex", B, B);
    assert.deepEqual(plotted(restored), [31, 32, 33]);
    assert.equal(restored.state.quotaHistoryWindow, "primary");
    assert.equal(restored.state.quotaHistoryLastSuccess, start);
    assert.equal(restored.saved().account, B);
  });
}

for (const hide of [false, true]) {
  test(`closing ${hide ? "after hiding" : "directly"} during a preview leaves the copy from before`, async () => {
    const { open, advance } = browser(), p = await open("codex", null), confirm = p.opened();
    const early = curve(12, start - 5 * minute), first = { ...early, points: early.points.slice(0, 2) };
    const received = advance(3000), b = loginSample(received, B);
    await confirm(b.live);
    await receiveHistory(p, start, unsignedHistory("anonymous", first)); // Built before B's first poll, delivered after it.
    p.flush();
    await receiveHistory(p, start + 1000, unsignedHistory("anonymous", early));
    assert.deepEqual(plotted(p), [10, 11, 12]);
    advance(2 * minute);
    await p.live(new Error("offline"));
    await receiveHistory(p, advance(1000), unsignedHistory("anonymous", early), b.packet);
    assert.deepEqual(plotted(p), [10, 11, 12, 33]);
    if (hide) p.hide();
    p.close();
    const restored = await open("codex", B);
    assert.deepEqual(plotted(restored), [10, 11]);
    assert.equal(restored.state.quotaHistoryLastSuccess, received);
    assert.ok(!restored.saved().account);
  });
}

for (const written of [false, true]) {
  test(`an offline correction removes only the reassigned point from B's ${written ? "stored" : "unsaved"} curve`, async () => {
    const { open, advance } = browser(), p = await open("codex", B, B);
    const primary = curve(33, start, B), secondary = curve(33, start - minute, B, "secondary");
    await receiveHistory(p, start, primary, secondary);
    p.choose("secondary");
    p.choose("primary");
    if (written) p.hide();
    advance(2 * minute);
    await p.live(new Error("offline"));
    const run = primary.accountRuns[0];
    await receiveHistory(p, advance(1000), { ...primary, accountRuns: [
      { ...run, through: primary.points[0].observedAt, accountKey: A },
      { ...run, from: primary.points[1].observedAt },
    ] }, secondary);
    // A later partial answer does not cancel that correction or admit a new poll.
    const next = advance(minute);
    await receiveHistory(p, next, loginSample(next, A).packet);
    p.close();
    const back = await open("codex", B, B);
    assert.deepEqual(plotted(back), [32, 33]);
    assert.equal(back.saved().account, B);
    assert.equal(back.state.quotaHistoryLastSuccess, start);
    assert.ok(!back.state.quotaHistory.accountRuns.some(r => r.windowName === "primary" && r.from < primary.points[1].observedAt));
    back.choose("secondary");
    assert.equal(back.last(), 33);
  });
}

for (const all of [false, true]) {
  test(`an offline preview cannot replay ${all ? "all" : "the first"} claimed readings from a restored anonymous curve`, async () => {
    const { open, advance } = browser(), initial = await open("codex", B);
    const early = curve(12, start - 5 * minute);
    await receiveHistory(initial, start, unsignedHistory("anonymous", early));
    initial.close();
    const p = await open("codex", null);
    assert.deepEqual(plotted(p), [10, 11, 12]);
    await p.live(new Error("offline"));
    if (!all) early.accountRuns[0].through = early.points[0].observedAt;
    const at = advance(2 * minute);
    await receiveHistory(p, at, early, loginSample(at, B).packet);
    assert.deepEqual(plotted(p), [10, 11, 12, 33]);
    p.close();
    const back = await open("codex", B);
    assert.deepEqual(plotted(back), all ? [] : [11, 12]);
    if (!all) assert.equal(back.state.quotaHistoryLastSuccess, start);
    assert.ok(!back.saved()?.account);
  });
}

test("successive previews can withdraw an earlier anonymous reading but cannot restore or renew it", async () => {
  const { open, advance } = browser(), p = await open("codex", B);
  const original = curve(12, start - 5 * minute);
  await receiveHistory(p, start, unsignedHistory("anonymous", original));
  p.flush();
  await p.live(new Error("offline"));
  const first = original.points[0].observedAt;
  const claimed = { ...original, accountRuns: [{ ...original.accountRuns[0], through: first }] };
  await receiveHistory(p, advance(minute), claimed);
  assert.equal(p.saved(), null);
  await receiveHistory(p, advance(minute), unsignedHistory("anonymous", original));
  p.close(); // The later preview is still on screen.
  assert.equal(p.saved(), null);
  assert.deepEqual(plotted(await open("codex", B)), []);
});

test("closing an anonymous preview cannot displace another page's confirmed login", async () => {
  const { open, advance } = browser(), p = await open("codex", B);
  const other = await open("codex", A);
  await receiveHistory(other, start, curve(13));
  const original = unsignedHistory("anonymous", curve(12, start - 5 * minute));
  await receiveHistory(p, advance(minute), original);
  await p.live(new Error("offline"));
  await receiveHistory(p, advance(minute), original, curve(33, advance(0), B));
  other.close();
  p.close();
  assert.equal(p.saved().account, A);
  assert.deepEqual(plotted(await open("codex", A)), [11, 12, 13]);
});

test("a recovered /live keeps the receipt of the last history before an outage until a new history succeeds", async () => {
  const { open, advance } = browser(), p = await open("codex", B), b = curve(33, start, B);
  const history = (...later) => {
    const packet = combined(b, ...later);
    packet.accountRuns = [{ ...b.accountRuns[0], through: packet.points.at(-1).observedAt }];
    return packet;
  };
  await receiveHistory(p, start, b);
  advance(minute);
  await p.live(new Error("offline"));
  const more = poll(advance(1000), B, 34), received = advance(1000);
  await receiveHistory(p, received, history(more.packet));
  advance(30 * minute);
  const read = p.read();
  await answer(p.requests.at(-1), new Error("offline"));
  await read;
  const fresh = poll(advance(minute), B, 35);
  await p.live(fresh.live);
  const badge = p.node("#quota-history-badge");
  assert.deepEqual(plotted(p), [31, 32, 33, 34]);
  assert.equal(p.state.quotaHistoryLastSuccess, received);
  assert.ok(badge.textContent.includes(new Date(received).toLocaleTimeString("zh-CN")), badge.textContent);
  assert.doesNotMatch(badge.className, /\bofficial\b/);
  await receiveHistory(p, advance(1000), history(more.packet, fresh.packet));
  assert.equal(p.last(), 35);
  assert.match(badge.className, /\bofficial\b/);
});

async function reopenWithPoll(open, live) {
  const page = await open("codex", null);
  await page.live(live);
  return plotted(page);
}

for (const lateClose of [false, true]) {
  test(`A's new poll survives when the B page closes ${lateClose ? "after A returns" : "while A is offline"}`, async () => {
    const { open, advance } = browser(), p = await open("codex", A), other = await open("codex", A);
    const first = curve(13);
    await receiveHistory(p, start, first);
    const b = loginSample(advance(minute), B);
    await other.live(b.live);
    if (lateClose) {
      assert.ok(other.state.quotaHistoryLoading);
      other.hide(); // B's history finishes while hidden and is still unsaved when A returns.
      await p.live(b.live);
      await receiveHistory(p, advance(500), first, b.packet);
    } else await p.live(new Error("offline"));
    await receiveHistory(other, advance(500), first, b.packet);
    assert.deepEqual(plotted(other), [33]);
    if (!lateClose) other.close();
    const again = poll(advance(minute), A, 17);
    await p.live(again.live);
    await receiveHistory(p, advance(1000), first, b.packet, again.packet);
    assert.deepEqual(plotted(p), [11, 12, 13, 17]);
    if (lateClose) other.close();
    p.close();
    assert.deepEqual(await reopenWithPoll(open, again.live), [11, 12, 13, 17]);
  });
}

for (const third of [false, true]) {
  test(`late A replies leave B's curve, though not the overview, when ${third ? "two older pages close last" : "B closes last"}`, async () => {
    const stored = new Map(), { open, advance } = browser(stored), first = await open("overview", B);
    const second = third && await open("overview", B), other = await open("overview", null);
    // Stagger the one-minute idle reads. Both late replies can share the same cached /live.
    const initial = other.beginLive(), a = loginSample(advance(5000), A);
    advance(3000);
    await initial(overview(start, B));
    a.live.generatedAt = iso(advance(52000));
    const late = first.beginLive(), later = second && second.beginLive();
    first.hide();
    if (second) second.hide();
    const b = poll(advance(8000), B, 34), confirm = other.beginLive();
    other.select();
    await receiveHistory(other, advance(500), curve(33, start, B), a.packet, b.packet);
    other.hide();
    await confirm(b.live);
    if (third) other.close();
    advance(100);
    await late(a.live);
    first.close();
    if (third) {
      advance(100);
      await later(a.live);
      second.close();
    } else other.close();
    const kept = JSON.parse(stored.get("tokenscope-dashboard-last-good-v2:overview"));
    assert.equal(kept.value.generatedAt, a.live.generatedAt);
    assert.deepEqual(await reopenWithPoll(open, b.live), [31, 32, 33, 34]);
  });
}

function checkHistoryReceipt(page, at) {
  const label = page.node("#quota-history-badge").textContent;
  assert.equal(page.state.quotaHistoryLastSuccess, at);
  assert.ok(label.includes(new Date(at).toLocaleTimeString("zh-CN")), label);
}

for (const kind of ["local", "anonymous"]) {
  test(`B returns during a seven-day read with an earlier ${kind} secondary and a newer primary`, async () => {
    const { open, advance } = browser(), p = await open("codex", B, B);
    const other = unsignedHistory(kind, curve(43, start, B, "secondary"));
    if (kind === "anonymous") await receiveHistory(p, start, other);
    advance(minute);
    await p.live(null);
    const secondaryAt = kind === "local" ? advance(1000) : start;
    if (kind === "local") await receiveHistory(p, secondaryAt, curve(33, start, B), other);
    p.choose("secondary");
    const primaryAt = advance(minute);
    await receiveHistory(p, primaryAt, curve(13, start - 10 * minute, A), curve(34, primaryAt, B));
    assert.deepEqual(plotted(p), [41, 42, 43]);

    p.state.quotaHistoryRangeKey = "7";
    const read = p.read(), seven = p.requests.at(-1);
    assert.equal(seven.path, "/api/v1/quota/history?days=7");
    advance(1000);
    await p.live(B, B);
    const select = p.node("#quota-history-window"), badge = p.node("#quota-history-badge");
    function checkPreview() {
      assert.equal(select.value, "secondary");
      assert.deepEqual(plotted(p), [41, 42, 43]);
      checkHistoryReceipt(p, secondaryAt);
      assert.match(badge.textContent, /显示上一范围/);
      assert.ok(select.innerHTML.includes('value="primary"'));
      assert.deepEqual(windowValues(p.state.quotaHistory, "primary"), [32, 33, 34]);
      assert.ok(!p.state.quotaHistory.accountRuns.some(run => run.accountKey === A));
    }
    checkPreview();
    await answer(seven, new Error("offline"));
    await read;
    checkPreview();
    assert.match(badge.textContent, /失败/);
    p.choose("primary");
    assert.deepEqual(plotted(p), [32, 33, 34]);
    checkHistoryReceipt(p, primaryAt);
    p.choose("secondary");
    checkPreview();
    assert.equal(p.requests.length, 3);
  });
}

async function checkLoginPolls(missing) {
  const { open, advance } = browser(), p = await open("codex", B, B);
  const old = curve(7, start - 10 * minute, A, "secondary"), b = curve(33, start, B, "secondary");
  await receiveHistory(p, start, old, b);
  p.choose("secondary");
  advance(minute);
  await p.live(null);
  const at = advance(10000), { live, packet: primary } = loginSample(at, A);
  const secondary = curve(14, at, A, "secondary"), observedAt = iso(at + 5000);
  secondary.points = [{ ...secondary.points.at(-1), observedAt }];
  Object.assign(secondary.accountRuns[0], { from: observedAt, through: observedAt });
  const q = live.codex.quotaAssessment;
  q.secondary = { ...q.lead, windowName: "secondary", windowMinutes: 10080, usedPercent: 14, observedAt, fetchedAt: observedAt };
  q.windows.push(q.secondary);
  // The reply can precede the second poll, or include it but only an older 13% primary.
  const gap = [old, b, missing === "primary" ? loginSample(start - 10 * minute, A).packet : primary];
  if (missing !== "secondary") gap.push(secondary);
  const delay = missing === "secondary" ? 1000 : 6000;
  await receiveHistory(p, advance(delay), ...gap);
  live.generatedAt = iso(advance(7000 - delay));
  await p.live(live);
  assert.equal(p.requests.length, missing ? 3 : 2, missing && `missing ${missing} poll`);
  if (missing) await receiveHistory(p, advance(1000), old, b, primary, secondary);
  assert.equal(p.node("#quota-history-window").value, "secondary");
  assert.equal(p.last(), 14);
  assert.equal(p.state.quotaHistoryPlot.at(-1).source.observedAt, observedAt);
  assert.ok(!plotted(p).includes(33));
  p.choose("primary");
  assert.equal(p.last(), 13);
  assert.equal(p.state.quotaHistoryPlot.at(-1).source.observedAt, q.primary.observedAt);
  assert.equal(p.requests.length, missing ? 3 : 2);
}

test("switching from B to A rereads history when either live window lacks its current poll", async () => {
  await checkLoginPolls("primary");
  await checkLoginPolls("secondary");
});

test("switching from B to A reuses the gap reply when both live windows match", async () => {
  await checkLoginPolls();
});

for (const replay of [false, true]) {
  test(`B's prewarm adopted ${replay ? "twice" : "once"} keeps the later failure until a fresh history succeeds`, async () => {
    const { open, advance } = browser(), p = await open("codex", B);
    await receiveHistory(p, start, curve(33, start, B));
    p.dataset.provider = "overview";
    advance(minute);
    await p.live(null);
    p.warm();
    const received = advance(1000);
    await answer(p.requests.at(-1), curve(34, received, B));
    p.select();
    advance(1000);
    await answer(p.requests.at(-1), new Error("offline"));
    const badge = p.node("#quota-history-badge");
    assert.match(badge.textContent, /失败/);
    if (replay) {
      p.dataset.provider = "overview";
      advance(1000);
      p.select();
    }
    advance(1000);
    await p.live(B);
    assert.equal(p.last(), 34);
    assert.match(badge.textContent, /失败/);
    assert.doesNotMatch(badge.className, /\bofficial\b/);
    assert.match(p.node("#quota-history-meta").textContent, /offline/);
    checkHistoryReceipt(p, received);

    const fresh = advance(minute);
    await receiveHistory(p, fresh, curve(35, fresh, B));
    assert.equal(p.last(), 35);
    assert.equal(p.state.quotaHistoryLastSuccess, fresh);
    assert.doesNotMatch(badge.textContent, /失败/);
  });
}

test("confirming B keeps the seven-day read started after a scope change", async () => {
  const { open, advance } = browser(), p = await open("codex", B);
  await receiveHistory(p, start, curve(33, start, B));
  advance(minute);
  await p.live(null);
  await receiveHistory(p, advance(1000), curve(34, start + minute, B));
  const confirm = p.scopeChanged(), earlier = p.requests.at(-1);
  assert.equal(earlier.path, "/api/v1/quota/history?days=1");
  p.state.quotaHistoryRangeKey = "7";
  const read = p.read(), seven = p.requests.at(-1);
  assert.equal(seven.path, "/api/v1/quota/history?days=7");
  const at = advance(2000);
  await confirm(B);
  await answer(seven, { ...curve(35, at, B), windowStart: iso(at - 7 * 86400000) });
  await read;
  assert.deepEqual({ used: p.last(), reads: p.requests.length }, { used: 35, reads: 4 });
  await answer(earlier, new Error("offline"));
  assert.equal(p.last(), 35);
  assert.equal(p.state.quotaHistoryLastSuccess, at);
  assert.doesNotMatch(p.node("#quota-history-badge").textContent, /上一范围|失败/);
});

test("a hidden B confirmation protects the three earlier points on reload even before its poll enters history", async () => {
  const { open, advance } = browser(), peer = await open("overview", B);
  const a = loginSample(advance(minute), A), page = await open("codex", null);
  await page.opened()(a.live);
  const history = [curve(33, start, B), a.packet];
  await receiveHistory(page, advance(1000), ...history);
  assert.deepEqual(plotted(page), [13]);

  const built = advance(5000), confirm = peer.beginLive();
  peer.select();
  const b = poll(advance(2000), B, 34), received = advance(500);
  await receiveHistory(peer, built, ...history);
  peer.hide();
  advance(500);
  await confirm(b.live);
  assert.deepEqual(plotted(peer), [31, 32, 33]);
  advance(1000);
  page.close();
  peer.close();

  const back = await open("codex", null);
  assert.deepEqual(plotted(back), [31, 32, 33]);
  await back.live(b.live);
  assert.deepEqual(plotted(back), [31, 32, 33]);
  checkHistoryReceipt(back, received);
});

for (const local of [true, false]) {
  test(`B's later copy stays when A closes last, and A's login ${local ? "keeps only its local secondary" : "clears it"} on reload`, async () => {
    const { open, advance } = browser(), peer = await open("overview", B);
    const a = loginSample(advance(minute), A), page = await open("codex", null);
    await page.opened()(a.live);
    const history = [curve(33, start, B), a.packet];
    await receiveHistory(page, advance(1000), ...history);
    assert.deepEqual(plotted(page), [13]);

    const observed = advance(2000);
    const secondary = local ? unsignedHistory("local", curve(23, observed + minute, B, "secondary"))
      : curve(23, start, B, "secondary");
    if (local) secondary.points = secondary.points.slice(-1);
    const built = advance(2000);
    peer.beginLive(); // Only the original B login has been confirmed when this page closes.
    peer.select();
    const secondaryAt = advance(2500);
    await receiveHistory(peer, built, ...history, secondary);
    assert.deepEqual(plotted(peer), [31, 32, 33]);
    peer.close();
    const copy = JSON.stringify(peer.saved());
    advance(1000);
    page.close();
    assert.equal(JSON.stringify(page.saved()), copy);

    const back = await open("codex", null);
    assert.deepEqual(plotted(back), [31, 32, 33]);
    await back.live({ ...a.live, generatedAt: iso(advance(1000)) });
    const left = back.state.quotaHistory ?? { points: [] };
    assert.deepEqual([windowValues(left, "primary"), windowValues(left, "secondary")], [[], local ? [23] : []]);
    if (!local) return;
    back.choose("secondary");
    assert.deepEqual(plotted(back), [23]);
    const point = back.state.quotaHistoryPlot[0].source;
    assert.equal(point.source, "codex_jsonl");
    assert.ok(!point.seriesKey);
    assert.equal(point.observedAt, iso(observed));
    checkHistoryReceipt(back, secondaryAt);
  });
}

test("a later A poll at the same percentage survives reload after an older A reply lost to B", async () => {
  const { open, advance } = browser(), page = await open("overview", B), peer = await open("overview", B);
  const first = loginSample(advance(minute), A), late = page.beginLive();
  const b = poll(advance(5000), B, 34), history = [curve(33, start, B), first.packet, b.packet];
  await peer.live(b.live);
  peer.select();
  await receiveHistory(peer, advance(1000), ...history);
  peer.close();
  advance(1000);
  await late(first.live);
  assert.deepEqual(plotted(await open("codex", null)), [31, 32, 33, 34]);

  const again = loginSample(advance(minute), A);
  await page.live(again.live);
  page.select();
  const received = advance(1000);
  await receiveHistory(page, received, ...history, again.packet);
  advance(1000);
  page.close();
  const back = await open("codex", null);
  await back.live(again.live);
  assert.deepEqual(plotted(back), [13, 13]);
  assert.deepEqual(Array.from(back.state.quotaHistoryPlot, p => p.source.observedAt),
    [first.packet.points[0].observedAt, again.packet.points[0].observedAt]);
  checkHistoryReceipt(back, received);
});

async function checkRetainedLoginRead(pollIn) {
  const { open, advance } = browser(), p = await open("codex", B), b = curve(33, start, B);
  await receiveHistory(p, start, b);
  advance(minute - 5000);
  await p.live(null);
  const newer = poll(advance(1000), B, 34).packet;
  await receiveHistory(p, advance(1000), b, newer);
  const built = advance(1000), confirm = p.scopeChanged(), retained = p.requests.at(-1);
  const beforeA = { ...combined(b, newer), generatedAt: iso(built), windowStart: iso(built - 86400000), windowEnd: iso(built) };
  const a = loginSample(advance(6000), A);
  await confirm(a.live);
  assert.deepEqual(plotted(p), []);
  assert.equal(p.requests.length, 3, "wait for the retained read");
  advance(1000);
  await answer(retained, pollIn === "first" ? combined(b, newer, a.packet) : beforeA);
  if (pollIn !== "first") {
    assert.deepEqual(plotted(p), []);
    assert.equal(p.requests.length, 4, "the snapshot ended before A's first poll");
    if (pollIn === "retry") await receiveHistory(p, advance(1000), b, newer, a.packet);
    else await answer(p.requests.at(-1), beforeA);
  }
  assert.deepEqual(plotted(p), pollIn === "neither" ? [] : [13]);
  assert.equal(p.requests.length, pollIn === "first" ? 3 : 4);
  assert.equal(p.state.quotaHistoryLoading, false);
}

test("a retained read containing only B before A's first poll triggers at most one retry", async () => {
  await checkRetainedLoginRead("retry");
  await checkRetainedLoginRead("neither");
});

test("a retained read containing A's exact poll needs no retry", () => checkRetainedLoginRead("first"));

test("confirming B without a gap packet keeps the seven-day read started after notification", async () => {
  const { open, advance } = browser(), p = await open("codex", B), b = curve(33, start, B);
  await receiveHistory(p, start, b);
  advance(15000);
  await p.live(null);
  advance(1000);
  const confirm = p.scopeChanged(), one = p.requests.at(-1);
  assert.equal(one.path, "/api/v1/quota/history?days=1");
  advance(1000);
  p.state.quotaHistoryRangeKey = "7";
  const read = p.read(), seven = p.requests.at(-1);
  assert.equal(seven.path, "/api/v1/quota/history?days=7");
  const latest = poll(advance(2000), B, 35);
  await confirm(latest.live);
  const received = advance(1000);
  await answer(seven, { ...combined(b, latest.packet), generatedAt: iso(received),
    windowStart: iso(received - 7 * 86400000), windowEnd: iso(received) });
  await read;
  await answer(one, new Error("obsolete"));
  if (p.requests.at(-1) !== seven) await answer(p.requests.at(-1), new Error("offline"));
  assert.deepEqual({ used: p.last(), reads: p.requests.length }, { used: 35, reads: 3 });
  assert.equal(p.state.quotaHistoryLastSuccess, received);
  assert.ifError(p.state.quotaHistoryError);
  assert.doesNotMatch(p.node("#quota-history-badge").textContent, /上一范围|失败/);
});

for (const current of [false, true]) {
  test(`after notification A's history precedes /live with ${current ? "both exact polls" : "an older secondary"}`, async () => {
    const { open, advance } = browser(), p = await open("codex", B, B);
    const old = curve(7, start - 10 * minute, A, "secondary"), b = curve(33, start, B, "secondary");
    await receiveHistory(p, start, old, b);
    p.choose("secondary");
    advance(minute);
    await p.live(null);
    const at = advance(10000), { live, packet: primary } = loginSample(at, A), confirm = p.scopeChanged();
    const secondary = curve(14, at, A, "secondary"), observedAt = iso(at + 5000);
    secondary.points = [{ ...secondary.points.at(-1), observedAt }];
    Object.assign(secondary.accountRuns[0], { from: observedAt, through: observedAt });
    const q = live.codex.quotaAssessment;
    q.secondary = { ...q.lead, windowName: "secondary", windowMinutes: 10080, usedPercent: 14, observedAt, fetchedAt: observedAt };
    q.windows.push(q.secondary);
    const received = advance(current ? 6000 : 1000);
    await receiveHistory(p, received, old, b, primary, ...(current ? [secondary] : []));
    assert.equal(p.last(), 33);
    live.generatedAt = iso(advance(current ? 1000 : 6000));
    await confirm(live);
    let secondaryAt = received;
    if (!current) {
      assert.deepEqual(windowValues(p.state.quotaHistory, "primary"), [13]);
      assert.ok(!plotted(p).includes(33));
      if (p.last() === 7) {
        const badge = p.node("#quota-history-badge");
        assert.doesNotMatch(badge.textContent, /当前官方/);
        assert.doesNotMatch(badge.className, /\bofficial\b/);
        assert.equal(p.state.quotaHistoryLastSuccess, received);
      }
      assert.equal(p.requests.length, 3);
      // Only the missing window returns. The known primary keeps its own receipt.
      secondaryAt = advance(1000);
      await receiveHistory(p, secondaryAt, old, b, secondary);
    }
    p.choose("secondary");
    assert.equal(p.last(), 14);
    assert.equal(p.state.quotaHistoryPlot.at(-1).source.observedAt, observedAt);
    assert.equal(p.state.quotaHistoryLastSuccess, secondaryAt);
    p.choose("primary");
    assert.deepEqual(plotted(p), [13]);
    assert.equal(p.state.quotaHistoryPlot.at(-1).source.observedAt, q.primary.observedAt);
    assert.equal(p.state.quotaHistoryLastSuccess, received);
    assert.equal(p.requests.length, current ? 2 : 3);
  });
}

test("a prewarm first adopted after a foreground failure keeps that failure until the next success", async () => {
  const { open, advance } = browser(), p = await open("codex", B), b = curve(33, start, B);
  await receiveHistory(p, start, b);
  p.dataset.provider = "overview";
  advance(minute);
  await p.live(null);
  const next = poll(advance(1000), B, 34);
  p.warm();
  const warm = p.requests.at(-1);
  p.select();
  const front = p.requests.at(-1), badge = p.node("#quota-history-badge");
  assert.notEqual(warm, front);
  assert.equal(warm.path, front.path);
  const received = advance(1000);
  await answer(warm, combined(b, next.packet));
  advance(1000);
  await answer(front, new Error("offline"));
  assert.match(badge.textContent, /失败/);
  p.dataset.provider = "overview";
  advance(1000);
  p.select();
  advance(1000);
  await p.live(next.live);
  assert.equal(p.last(), 34);
  assert.equal(p.requests.length, 4);
  assert.equal(p.state.quotaHistoryError, "offline");
  assert.match(badge.textContent, /失败/);
  assert.doesNotMatch(badge.className, /\bofficial\b/);
  assert.match(p.node("#quota-history-meta").textContent, /offline/);
  checkHistoryReceipt(p, received);
  const latest = poll(advance(2000), B, 35);
  await receiveHistory(p, advance(1000), b, latest.packet);
  assert.equal(p.last(), 35);
  assert.doesNotMatch(badge.textContent, /失败/);
  assert.equal(p.requests.length, 4);
});

for (const oldIsNamed of [false, true]) for (const recover of [false, true]) {
  test(`an offline claim clears ${oldIsNamed ? "named" : "anonymous"} disk history after ${oldIsNamed ? "anonymous" : "named"} accept (${recover ? "recover" : "close"} first)`, async () => {
    const { open, advance } = browser();
    const b = curve(33, start - 5 * minute, B), unsigned = { ...b, accountRuns: [] };
    const claimed = { ...b, accountRuns: [{ ...b.accountRuns[0], accountKey: A }] };
    const seed = await open("codex", B);
    await receiveHistory(seed, start, oldIsNamed ? b : unsigned);
    seed.close();
    const p = await open("codex", B);
    await receiveHistory(p, advance(minute), oldIsNamed ? unsigned : b);
    advance(minute);
    await p.live(new Error("offline"));
    await receiveHistory(p, advance(1000), claimed);
    if (recover) await p.live(B);
    p.close();
    const back = await open("codex", B);
    assert.equal(back.saved(), null);
    assert.deepEqual(plotted(back), []);
    assert.equal(back.state.quotaHistoryLastSuccess, 0);
  });
}

test("two disjoint offline claims remove every B reading from both disk and memory", async () => {
  const { open, advance } = browser(), b = curve(33, start - 5 * minute, B);
  const part = (i, j, owner) => {
    const points = b.points.slice(i, j + 1);
    return { ...b, points, accountRuns: [{ ...b.accountRuns[0], from: points[0].observedAt,
      through: points.at(-1).observedAt, accountKey: owner }] };
  };
  const seed = await open("codex", B);
  await receiveHistory(seed, start, b);
  seed.close();
  const p = await open("codex", B), lastTwo = part(1, 2, B);
  await receiveHistory(p, advance(minute), { ...lastTwo, points: b.points });
  assert.deepEqual(plotted(p), [31, 32, 33]);
  assert.equal(p.state.quotaHistoryPlot[0].unverifiedAccount, true);
  assert.equal(p.state.quotaHistoryPlot[1].source.breakBefore, true);
  await p.live(new Error("offline"));
  await receiveHistory(p, advance(minute), part(0, 0, A), lastTwo);
  await receiveHistory(p, advance(minute), part(1, 2, A));
  p.close();
  const back = await open("codex", B);
  assert.equal(back.saved(), null);
  assert.deepEqual(plotted(back), []);
});

test("confirming B after a repeated offline preview saves only the remaining independent local reading", async () => {
  const { open, advance } = browser(), p = await open("codex", B);
  const b = curve(33, start - 5 * minute, B), unsigned = { ...b, accountRuns: [] };
  const claimed = { ...b, accountRuns: [{ ...b.accountRuns[0], accountKey: A }] };
  const local = { ...unsigned, points: [{ ...b.points[1], source: "codex_jsonl", seriesKey: null,
    observedAt: iso(start - 7.5 * minute), usedPercent: 21, remainingPercent: 79 }] };
  await receiveHistory(p, start, unsigned, local);
  assert.deepEqual(plotted(p), [31, 32, 33]);
  await p.live(new Error("offline"));
  await receiveHistory(p, advance(minute), unsigned, local);
  await receiveHistory(p, advance(minute), claimed, local);
  await p.live(B);
  assert.deepEqual(plotted(p), [21]);
  p.close();
  const back = await open("codex", B);
  assert.deepEqual(plotted(back), [21]);
  assert.equal(back.state.quotaHistoryPlot[0].source.source, "codex_jsonl");
  assert.equal(back.saved().account, undefined);
  assert.equal(Date.parse(back.saved().savedAt), start + 2 * minute);
});

test("steady single-account refreshes with an older foreign run in window do not re-read localStorage", async () => {
  const raw = new Map();
  let gets = 0, sets = 0, dels = 0;
  const store = {
    get size() { return raw.size; },
    keys: () => raw.keys(),
    get(k) { gets++; return raw.get(k); },
    set(k, v) { sets++; return raw.set(k, v); },
    delete(k) { dels++; return raw.delete(k); },
  };
  const { open, advance } = browser(store);
  const aOld = curve(13, start - 30 * minute, A), b0 = curve(33, start, B);
  const seed = await open("codex", B);
  await receiveHistory(seed, start, aOld, b0);
  seed.close();
  const p = await open("codex", B);
  gets = sets = dels = 0;
  for (let i = 1; i <= 3; i++) {
    const t = advance(minute);
    await receiveHistory(p, t, aOld, b0, poll(t, B, 33 + i).packet);
  }
  assert.deepEqual({ gets, sets, dels, last: p.last() }, { gets: 0, sets: 0, dels: 0, last: 36 });
});

test("a retained login read older than the live secondary poll marks provenance while retrying or hidden", async () => {
  for (const hidden of [false, true]) {
    const { open, advance } = browser(), p = await open("codex", B, B);
    const oldA = curve(7, start - 10 * minute, A, "secondary"), bSec = curve(33, start, B, "secondary");
    await receiveHistory(p, start, oldA, bSec);
    p.choose("secondary");
    advance(minute);
    await p.live(null);
    const at = advance(10000), { live, packet: primary } = loginSample(at, A);
    const confirm = p.scopeChanged(), retained = p.requests.at(-1);
    const secObs = iso(at + 5000);
    const q = live.codex.quotaAssessment;
    q.secondary = { ...q.lead, windowName: "secondary", windowMinutes: 10080, usedPercent: 14, observedAt: secObs, fetchedAt: secObs };
    q.windows.push(q.secondary);
    const built = advance(1000);
    live.generatedAt = iso(advance(5000));
    await confirm(live);
    if (hidden) p.hide();
    await answer(retained, { ...combined(oldA, bSec, primary), generatedAt: iso(built),
      windowStart: iso(built - 86400000), windowEnd: iso(built) });
    assert.equal(p.last(), 7);
    assert.equal(p.state.cacheProvenance.quotaHistory, true);
    assert.doesNotMatch(p.node("#quota-history-badge").className, /\bofficial\b/);
    assert.equal(p.requests.length, hidden ? 2 : 3);
  }
});

for (const priorKind of ["anonymous", "empty"]) {
  test(`scope change from ${priorKind} B history to A rereads when A's secondary lags /live`, async () => {
    const { open, advance } = browser(), p = await open("codex", B, B);
    const oldA = curve(7, start - 10 * minute, A, "secondary");
    if (priorKind === "anonymous") {
      await receiveHistory(p, start, unsignedHistory("anonymous", curve(33, start, B, "secondary")));
      p.choose("secondary");
    }
    advance(minute);
    await p.live(null);
    const at = advance(10000), { live, packet: primary } = loginSample(at, A);
    const confirm = p.scopeChanged(), secObs = iso(at + 5000);
    const q = live.codex.quotaAssessment;
    q.secondary = { ...q.lead, windowName: "secondary", windowMinutes: 10080, usedPercent: 14, observedAt: secObs, fetchedAt: secObs };
    q.windows.push(q.secondary);
    await receiveHistory(p, advance(1000), oldA, primary);
    live.generatedAt = iso(advance(6000));
    await confirm(live);
    p.choose("secondary");
    assert.equal(p.last(), 7);
    assert.equal(p.state.cacheProvenance.quotaHistory, true);
    assert.doesNotMatch(p.node("#quota-history-badge").className, /\bofficial\b/);
    assert.equal(p.requests.length, priorKind === "anonymous" ? 3 : 2);
  });
}

for (const splitClaim of [false, true]) {
  test(`an anonymous disk copy ${splitClaim ? "split between A and B" : "confirmed for B"} cannot replay B's points after switching to A`, async () => {
    const { open, advance } = browser(), b = curve(33, start - 5 * minute, B);
    const seed = await open("codex", B);
    await receiveHistory(seed, start, { ...b, accountRuns: [] });
    seed.close();
    const p = await open("codex", B);
    const reply = splitClaim ? {
      ...b,
      accountRuns: [
        { ...b.accountRuns[0], through: b.points[0].observedAt, accountKey: A },
        { ...b.accountRuns[0], from: b.points[1].observedAt, accountKey: B },
      ],
    } : b;
    await receiveHistory(p, advance(minute), reply);
    if (!splitClaim) assert.deepEqual(p.saved()?.points.map(x => x.usedPercent), [31, 32, 33]);
    else assert.equal(p.saved(), null);
    advance(minute);
    await p.live(A);
    p.close();
    const backA = await open("codex", A);
    assert.equal(backA.saved(), null);
    assert.deepEqual(plotted(backA), []);
  });
}

test("confirming B after a repeated preview on a custom date keeps the in-range other window reading and thins oversize payloads", async () => {
  const { open, advance } = browser(), p = await open("codex", B, B);
  p.state.quotaHistoryRangeKey = "custom";
  p.state.quotaHistoryCustomFrom = "2026-12-23";
  p.state.quotaHistoryCustomTo = "2026-12-23";
  const day = 86400000;
  const pri = curve(33, start - day, B, "primary"), priUnsigned = { ...pri, accountRuns: [] };
  const priClaimed = { ...pri, accountRuns: [{ ...pri.accountRuns[0], accountKey: A }] };
  const priLocal = { ...priUnsigned, points: [{ ...pri.points[1], source: "codex_jsonl", seriesKey: null,
    observedAt: iso(start - day - 2.5 * minute), usedPercent: 21, remainingPercent: 79 }] };
  const secBoth = {
    ...curve(59, start - minute, B, "secondary"),
    points: [...curve(51, start - day, B, "secondary").points, ...curve(59, start - minute, B, "secondary").points],
    accountRuns: [],
  };
  const sendCustom = async (at, ...parts) => {
    const packet = combined(...parts);
    packet.points.sort((a, b) => Date.parse(a.observedAt) - Date.parse(b.observedAt));
    const done = p.state.quotaHistoryLoading ? null : p.read();
    await answer(p.requests.at(-1), { ...packet, generatedAt: iso(at),
      windowStart: iso(at - 2 * day), windowEnd: iso(at), localBoundaries: [] });
    await done;
  };
  await sendCustom(start, priUnsigned, priLocal, secBoth);
  await p.live(new Error("offline"));
  await sendCustom(advance(minute), priUnsigned, priLocal, secBoth);
  await sendCustom(advance(minute), priClaimed, priLocal, secBoth);
  await p.live(B, B);
  p.close();
  const back = await open("codex", B, B, { beforeIdle: true });
  back.state.quotaHistoryRangeKey = "custom";
  back.state.quotaHistoryCustomFrom = "2026-12-23";
  back.state.quotaHistoryCustomTo = "2026-12-23";
  back.select();
  assert.deepEqual(plotted(back), [21]);
  back.choose("secondary");
  assert.deepEqual(plotted(back), [51]);

  // Oversize unshaped local payload falls back to thinning instead of returning null.
  const b2 = browser(), p2 = await b2.open("codex", B);
  const seriesKey = "1".repeat(64), endMs = start - 5 * minute, oldestMs = endMs - 2500 * 5000 - 30000;
  const realPt = (w, src, sk, t, u, extra = {}) => ({
    observedAt: iso(t), windowName: w, usedPercent: u, remainingPercent: 100 - u,
    resetsAt: iso(start + 120 * minute), source: src, provenance: "exact", seriesKey: sk, breakBefore: false, ...extra,
  });
  const offPts = [
    realPt("primary", "codex_app_server_v2", seriesKey, oldestMs, 31, { continuousSince: iso(oldestMs) }),
    realPt("primary", "codex_app_server_v2", seriesKey, endMs - 60000, 32, { continuousSince: iso(oldestMs) }),
    realPt("primary", "codex_app_server_v2", seriesKey, endMs, 33, { continuousSince: iso(oldestMs) }),
  ];
  const offU = { generatedAt: iso(start), windowStart: iso(start - day), windowEnd: iso(start),
    points: offPts, resetEvents: [], accountRuns: [] };
  const offC = { ...offU, accountRuns: [{ windowName: "primary", seriesKey, from: offPts[0].observedAt,
    through: offPts.at(-1).observedAt, accountKey: A, accountKeySource: "codex_account_id", resetTimes: [] }] };
  const localPts = Array.from({ length: 2500 }, (_, i) =>
    realPt("primary", "codex_jsonl", null, oldestMs + 15000 + i * 5000, (i * 13) % 100));
  localPts.push({ windowName: "primary", source: "codex_jsonl", provenance: "exact", seriesKey: null,
    observedAt: iso(endMs - 2000), usedPercent: 21, remainingPercent: 79, breakBefore: false });
  const locSnap = { ...offU, points: localPts };
  await receiveHistory(p2, start, offU, locSnap);
  await p2.live(new Error("offline"));
  await receiveHistory(p2, b2.advance(minute), offU, locSnap);
  await receiveHistory(p2, b2.advance(minute), offC, locSnap);
  await p2.live(B);
  p2.close();
  const back2 = await b2.open("codex", B);
  assert.ok(back2.state.quotaHistory?.points.length > 500 && back2.state.quotaHistory.points.length <= 1200);
  assert.equal(back2.state.quotaHistory.readingCounts?.primary, 2501);
});

test("a correction reaches the disk with the page's own later copy, also after a range switch, while sliding foreign runs stay zero-read", async () => {
  // 1. Peer saves [31,32,33] after page 1 already applied A:[31]. The later answer of page 1 replaces it when that closes.
  {
    const { open, advance } = browser(), all = curve(33, start - 5 * minute, B);
    const part = (i, j, owner) => {
      const points = all.points.slice(i, j + 1);
      return { ...all, points, accountRuns: [{ ...all.accountRuns[0], from: points[0].observedAt,
        through: points.at(-1).observedAt, accountKey: owner }] };
    };
    const lastTwo = part(1, 2, B);
    const seed = await open("codex", B);
    await receiveHistory(seed, start, { ...lastTwo, points: all.points });
    seed.close();
    const one = await open("codex", B), two = await open("codex", B);
    await receiveHistory(two, advance(minute), all);
    await receiveHistory(one, advance(minute), part(0, 0, A), lastTwo);
    two.close();
    await receiveHistory(one, advance(minute), part(0, 0, A), lastTwo);
    one.close();
    const third = await open("codex", B);
    assert.deepEqual(plotted(third), [32, 33]);
  }

  // 2. Receiving A:[31] on a 7-day range must not hide the same correction after returning to the 1-day range.
  {
    const { open, advance } = browser(), all = curve(33, start - 5 * minute, B);
    const part = (i, j, owner) => {
      const points = all.points.slice(i, j + 1);
      return { ...all, points, accountRuns: [{ ...all.accountRuns[0], from: points[0].observedAt,
        through: points.at(-1).observedAt, accountKey: owner }] };
    };
    const seed = await open("codex", B);
    await receiveHistory(seed, start, all);
    seed.close();
    const p = await open("codex", B);
    p.state.quotaHistoryRangeKey = "7";
    {
      const at = advance(minute), read7 = p.read();
      await answer(p.requests.at(-1), { ...combined(part(0, 0, A), part(1, 2, B)),
        generatedAt: iso(at), windowStart: iso(at - 7 * 86400000), windowEnd: iso(at), localBoundaries: [] });
      await read7;
    }
    p.state.quotaHistoryRangeKey = "1";
    await receiveHistory(p, advance(minute), all);
    await p.live(new Error("offline"));
    await receiveHistory(p, advance(minute), part(0, 0, A), part(1, 2, B));
    p.close();
    const third = await open("codex", B);
    assert.deepEqual(plotted(third), [32, 33]);
  }

  // 3. A foreign session sliding off the left edge of a 1-day window does not re-read localStorage.
  {
    const raw = new Map();
    let gets = 0;
    const store = {
      get size() { return raw.size; }, keys: () => raw.keys(),
      get(k) { gets++; return raw.get(k); }, set: (k, v) => raw.set(k, v), delete: k => raw.delete(k),
    };
    const { open, advance } = browser(store), day = 86400000, model = curve(5, start, A);
    const first = start - day + 500;
    const session = Array.from({ length: 30 }, (_, i) => ({
      ...model.points[0], observedAt: iso(first + (i + 1) * minute), usedPercent: 5 + i, remainingPercent: 95 - i,
    }));
    const old = at => {
      const points = session.filter(pt => Date.parse(pt.observedAt) >= at - day);
      return { ...model, points, accountRuns: [{ ...model.accountRuns[0], from: points[0].observedAt, through: points.at(-1).observedAt }] };
    };
    const b = curve(33, start, B), seed = await open("codex", B);
    await receiveHistory(seed, start, old(start), b);
    seed.close();
    const p = await open("codex", B);
    gets = 0;
    for (let i = 1; i <= 5; i++) {
      const at = advance(minute);
      await receiveHistory(p, at, old(at), b, loginSample(at, B).packet);
    }
    assert.equal(gets, 0);
  }
});

test("a switch away from B removes an anonymous disk copy, also when storage is full or B owned only part of it", async () => {
  // 1. Nothing has to be written to withdraw it.
  {
    const raw = new Map();
    let full = false;
    const store = {
      get size() { return raw.size; }, keys: () => raw.keys(),
      get: k => raw.get(k), delete: k => raw.delete(k),
      set(k, v) { if (full) throw new Error("QuotaExceededError"); return raw.set(k, v); },
    };
    const { open, advance } = browser(store);
    const early = curve(30, start - 10 * minute, B), late = curve(33, start - 5 * minute, B);
    const seed = await open("codex", B);
    await receiveHistory(seed, start, { ...combined(early, late), accountRuns: [] });
    seed.close();
    const p = await open("codex", B);
    await receiveHistory(p, advance(minute), { ...early, accountRuns: [] }, late);
    full = true;
    advance(minute);
    await p.live(A);
    assert.equal(p.saved(), null);
    full = false;
    assert.deepEqual(plotted(await open("codex", A)), []);
  }

  // 2. A copy without a login can hold what B turned out to own, so none of it stays.
  {
    const { open, advance } = browser(), sk = "1".repeat(64), n = 2500;
    const mk = i => ({
      observedAt: iso(start - (n - i) * 5000), windowName: "primary", usedPercent: (i * 13) % 100,
      remainingPercent: 100 - ((i * 13) % 100), resetsAt: iso(start + 120 * minute),
      source: "codex_app_server_v2", provenance: "exact", seriesKey: sk, breakBefore: false,
    });
    const pts = Array.from({ length: n }, (_, i) => mk(i));
    const { resetsAt: _omit, ...odd } = mk(n);
    pts.push({ ...odd, observedAt: iso(start - 1000) });
    const base = { points: pts, resetEvents: [], accountRuns: [] };
    const seed = await open("codex", B);
    await receiveHistory(seed, start, base);
    seed.close();
    const p = await open("codex", B);
    assert.equal(p.state.quotaHistory?.readingCounts?.primary, 2501);
    await receiveHistory(p, advance(minute), {
      ...base,
      accountRuns: [{ windowName: "primary", seriesKey: sk, from: pts[1250].observedAt,
        through: pts.at(-1).observedAt, accountKey: B, accountKeySource: "codex_account_id", resetTimes: [] }],
    });
    advance(minute);
    await p.live(A);
    assert.equal(p.saved(), null);
    p.close();
    assert.deepEqual(plotted(await open("codex", A)), []);
  }
});

test("a corrected answer that has to be thinned keeps multi-hour breaks and the preferred official series", async () => {
  const day = 86400000, hour = 3600000, sk = "1".repeat(64);
  const mkPt = (w, src, s, t, u, extra = {}) => ({
    observedAt: iso(t), windowName: w, usedPercent: u, remainingPercent: 100 - u,
    resetsAt: iso(start + 2 * hour), source: src, provenance: "exact", seriesKey: s, breakBefore: false, ...extra,
  });

  // 1. Unshaped local payload with a 3-hour outage preserves 2 strokes instead of connecting across the gap.
  {
    const { open, advance } = browser(), p = await open("codex", B);
    const endMs = start - 5 * minute, beforeGap = endMs - 4 * hour - 1250 * 4000;
    const pts = [];
    for (let i = 0; i < 1250; i++) pts.push(mkPt("primary", "codex_jsonl", null, beforeGap + i * 4000, 10 + (i % 50)));
    for (let i = 0; i < 1249; i++) pts.push(mkPt("primary", "codex_jsonl", null, endMs - 1250 * 4000 + i * 4000, 30 + (i % 50)));
    pts.push({ windowName: "primary", source: "codex_jsonl", provenance: "exact", seriesKey: null,
      observedAt: iso(endMs), usedPercent: 45, remainingPercent: 55, breakBefore: false });
    const offU = { generatedAt: iso(start), windowStart: iso(start - day), windowEnd: iso(start),
      points: [mkPt("primary", "codex_app_server_v2", sk, beforeGap - 10000, 31)], resetEvents: [], accountRuns: [] };
    const offC = { ...offU, accountRuns: [{ windowName: "primary", seriesKey: sk, from: offU.points[0].observedAt,
      through: offU.points[0].observedAt, accountKey: A, accountKeySource: "codex_account_id", resetTimes: [] }] };
    const locSnap = { ...offU, points: pts };
    await receiveHistory(p, start, offU, locSnap);
    await p.live(new Error("offline"));
    await receiveHistory(p, advance(minute), offU, locSnap);
    await receiveHistory(p, advance(minute), offC, locSnap);
    await p.live(B);
    p.close();
    const back = await open("codex", B);
    assert.equal((back.node(".quota-history-line").d?.match(/M/g) ?? []).length, 2);
  }

  // 2. Mixed 3 unclaimed official points + 2500 unshaped local points keeps the 3 official points without miscounting.
  {
    const { open, advance } = browser(), p = await open("codex", B);
    const endMs = start - 5 * minute, t0 = endMs - 2500 * 4000 - 30000;
    const keepOff = [0, 1, 2].map(i => mkPt("primary", "codex_app_server_v2", sk, endMs - (3 - i) * minute, 60 + i));
    const cutOff = mkPt("primary", "codex_app_server_v2", "2".repeat(64), t0 - 10000, 31);
    const localPts = Array.from({ length: 2499 }, (_, i) => mkPt("primary", "codex_jsonl", null, t0 + i * 4000, 10 + (i % 50)));
    localPts.push({ windowName: "primary", source: "codex_jsonl", provenance: "exact", seriesKey: null,
      observedAt: iso(endMs - 2000), usedPercent: 21, remainingPercent: 79, breakBefore: false });
    const baseSnap = { generatedAt: iso(start), windowStart: iso(start - day), windowEnd: iso(start),
      points: [cutOff, ...keepOff, ...localPts], resetEvents: [], accountRuns: [] };
    const claimed = { ...baseSnap, accountRuns: [{ windowName: "primary", seriesKey: cutOff.seriesKey,
      from: cutOff.observedAt, through: cutOff.observedAt, accountKey: A, accountKeySource: "codex_account_id", resetTimes: [] }] };
    await receiveHistory(p, start, baseSnap);
    await p.live(new Error("offline"));
    await receiveHistory(p, advance(minute), baseSnap);
    await receiveHistory(p, advance(minute), claimed);
    await p.live(B);
    p.close();
    const back = await open("codex", B);
    assert.deepEqual(plotted(back), [60, 61, 62]);
    assert.equal(back.state.quotaHistory?.readingCounts?.primary, undefined);
  }
});

test("a live primary poll change during a lagging secondary retry does not mark the stale secondary as official", async () => {
  const { open, advance } = browser(), p = await open("codex", B, B);
  const oldA = curve(7, start - 10 * minute, A, "secondary"), bSec = curve(33, start, B, "secondary");
  await receiveHistory(p, start, oldA, bSec);
  p.choose("secondary");
  advance(minute);
  await p.live(null);
  const at = advance(10000), { live, packet: primary } = loginSample(at, A);
  const confirm = p.scopeChanged(), retained = p.requests.at(-1), secObs = iso(at + 5000);
  const q = live.codex.quotaAssessment;
  q.secondary = { ...q.lead, windowName: "secondary", windowMinutes: 10080, usedPercent: 14, observedAt: secObs, fetchedAt: secObs };
  q.windows.push(q.secondary);
  const built = advance(1000);
  live.generatedAt = iso(advance(5000));
  await confirm(live);
  await answer(retained, { ...combined(oldA, bSec, primary), generatedAt: iso(built),
    windowStart: iso(built - 86400000), windowEnd: iso(built) });
  // Next /live changes primary from 13% to 14%, triggering confirmQuotaHistoryAccount(A) while retry is in flight.
  const nextLive = loginSample(advance(15000), A).live;
  nextLive.codex.quotaAssessment.lead.usedPercent = 14;
  nextLive.codex.quotaAssessment.lead.remainingPercent = 86;
  nextLive.codex.quotaAssessment.secondary = q.secondary;
  nextLive.codex.quotaAssessment.windows.push(q.secondary);
  await p.live(nextLive);
  // Redraw secondary while the retry is still pending.
  p.choose("primary");
  p.choose("secondary");
  assert.equal(p.last(), 7);
  assert.equal(p.state.cacheProvenance.quotaHistory, true);
  assert.doesNotMatch(p.node("#quota-history-badge").className, /\bofficial\b/);
});
