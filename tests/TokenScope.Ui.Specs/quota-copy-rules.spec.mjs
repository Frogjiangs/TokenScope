// The five rules in app.js for the copy that the next OpenAI page starts from (saveLastGoodDashboardSlice), with several
// pages on one storage. write() is what hiding a page does and write(true) what closing it does.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { compileFunction, runInNewContext } from "node:vm";
import { compact, unpack } from "../../src/TokenScope.App/wwwroot/last-replies.js";
import * as coverage from "../../src/TokenScope.App/wwwroot/quota-history-coverage.js";

// Use the page fixture from openai-kept without registering its tests a second time.
const read = path => readFile(new URL(path, import.meta.url), "utf8");
const kept = await read("./openai-kept.spec.mjs"), first = kept.indexOf("function between("), last = kept.indexOf("function thinnedPage(");
assert.ok(first >= 0 && last > first);
const shared = { assert, runInNewContext, compact, unpack, ...coverage };
const { storage, minute, hour, noon, iso } = compileFunction(kept.slice(first, last) + "\nreturn { storage, minute, hour, noon, iso };",
  ["app", ...Object.keys(shared)])(await read("../../src/TokenScope.App/wwwroot/app.js"), ...Object.values(shared));

const key = "tokenscope-dashboard-last-good-v2:quotaHistory", at = seconds => noon + seconds * 1000;
function browser() {
  const stored = new Map(), pages = [];
  let now = noon;
  return {
    stored,
    // A page draws what is kept first. /live names its login afterwards, if at all.
    open(login = null) {
      const page = storage(stored, now, null);
      pages.push(page);
      page.state.quotaHistoryRangeKey = "1";
      page.restore();
      if (login) page.live(login);
      return page;
    },
    go(seconds) {
      const wait = at(seconds) - now;
      now += wait;
      for (const page of pages) page.later(wait);
    },
    disk() {
      if (!stored.has(key)) return null;
      const { account = null, savedAt } = JSON.parse(stored.get(key)), page = storage(new Map(stored), now, null);
      const { points } = page.curve("quotaHistory"), shown = points.at(-1).windowName;
      return { account, at: (Date.parse(savedAt) - noon) / 1000, shown, used: points.filter(p => p.windowName === shown).map(p => p.usedPercent) };
    },
  };
}

const run = (points, accountKey) => ({ windowName: points[0].windowName, seriesKey: points[0].seriesKey, accountKey, accountKeySource: "codex_account_id",
  from: points[0].observedAt, through: points.at(-1).observedAt, resetTimes: [] });
// Three polls a minute apart in both windows. The secondary one is ten percent lower. Without an owner no login is known for them.
function answer(seconds, owner, used) {
  const windows = ["primary", "secondary"].map((windowName, index) => [2, 1, 0].map(i => ({ windowName, source: "codex_app_server_v2",
    seriesKey: String(index + 1).repeat(64), observedAt: iso(at(seconds - 30 - 60 * i)), usedPercent: used - 10 * index - i,
    remainingPercent: 100 - used + 10 * index + i, resetsAt: iso(noon + 4 * hour), breakBefore: false })));
  return { generatedAt: iso(at(seconds)), windowStart: iso(at(seconds) - 24 * hour), windowEnd: iso(at(seconds)), points: windows.flat(),
    accountRuns: owner ? windows.map(points => run(points, owner)) : [], resetEvents: [], localBoundaries: [] };
}
// A later answer in which one of those primary polls turns out to be another login's.
function reassigned(snapshot, seconds, index, owner) {
  const primary = snapshot.points.slice(0, 3), own = snapshot.accountRuns[0]?.accountKey;
  const parts = [primary.slice(0, index), primary.slice(index + 1)].filter(points => own && points.length).map(points => run(points, own));
  return { ...snapshot, generatedAt: iso(at(seconds)), windowEnd: iso(at(seconds)),
    accountRuns: [...parts, run([primary[index]], owner), ...snapshot.accountRuns.slice(1)] };
}
function receive(page, snapshot, seconds) {
  page.accept(snapshot, page.requestKey(), at(seconds));
  page.render();
}
const used = page => Array.from(page.state.quotaHistoryPlot, point => point.source.usedPercent);
const meta = page => page.node("#quota-history-meta").textContent;

for (const closesLast of ["earlier", "later"]) {
  test(`1: of two pages the answer received last stays when the page with the ${closesLast} one closes last`, () => {
    const b = browser(), one = b.open("A"), two = b.open("A");
    b.go(60);
    receive(one, answer(60, "A", 13), 60);
    b.go(120);
    receive(two, answer(120, "A", 23), 120);
    const [first, second] = closesLast === "earlier" ? [two, one] : [one, two];
    first.write(true);
    second.write(true);
    assert.deepEqual(b.disk(), { account: "A", at: 120, shown: "primary", used: [21, 22, 23] });
    assert.equal(one.writes.length, closesLast === "earlier" ? 0 : 1);
    assert.equal(two.writes.length, 1);
    assert.deepEqual(used(b.open()), [21, 22, 23]);
  });
}

test("1: a hidden page of the old login that closes later leaves the copy of the new one", () => {
  const b = browser(), old = b.open("A");
  b.go(60);
  receive(old, answer(60, "A", 13), 60);
  old.write();
  b.go(90);
  receive(old, answer(90, "A", 14), 90);
  old.write(); // Within ten minutes, so this one is still to be written.
  const page = b.open("B");
  b.go(120);
  receive(page, answer(120, "B", 33), 120);
  page.write(true);
  b.go(180);
  old.write(true);
  assert.equal(old.writes.length, 1);
  assert.deepEqual(b.disk(), { account: "B", at: 120, shown: "primary", used: [31, 32, 33] });
});

test("1: an answer received later replaces the copy of another login as a whole", () => {
  const b = browser(), old = b.open("A"), page = b.open("B");
  b.go(60);
  receive(page, answer(60, "B", 33), 60);
  page.write(true);
  b.go(120);
  receive(old, answer(120, "A", 13), 120);
  old.write(true);
  assert.deepEqual(b.disk(), { account: "A", at: 120, shown: "primary", used: [11, 12, 13] });
  assert.doesNotMatch(b.stored.get(key), /"B"/);
  const back = b.open();
  assert.deepEqual(used(back), [11, 12, 13]);
  back.live("B");
  assert.deepEqual(used(back), []);
});

for (const login of ["A", "B"]) {
  test(`2: closing while a preview waits for its login leaves the copy from before, and once ${login} is known the next close writes ${login === "A" ? "it" : "what was accepted last"}`, () => {
    const b = browser(), seed = b.open("A");
    b.go(60);
    receive(seed, answer(60, null, 13), 60);
    seed.write(true);
    const before = b.stored.get(key), page = b.open("A");
    b.go(90);
    receive(page, answer(90, null, 14), 90); // Accepted, and not written yet.
    page.live(new Error("offline"));
    b.go(600); // None of A's polls falls between the readings from before.
    receive(page, answer(600, "A", 23), 600);
    assert.equal(page.state.quotaHistoryUnconfirmed, true);
    assert.deepEqual(used(page), [21, 22, 23]);
    page.write();
    page.write(true);
    assert.deepEqual(page.writes, []);
    assert.equal(b.stored.get(key), before);
    assert.deepEqual(used(b.open()), [11, 12, 13]);

    page.live(login);
    page.write(true);
    assert.equal(page.writes.length, 1);
    assert.deepEqual(b.disk(), login === "A" ? { account: "A", at: 600, shown: "primary", used: [21, 22, 23] }
      : { account: null, at: 90, shown: "primary", used: [12, 13, 14] });
    assert.deepEqual(used(page), b.disk().used);
  });
}

for (const written of [false, true]) {
  test(`2: a preview keeps following the newest answer when that names the owner of all of it, with the copy ${written ? "" : "not "}written`, () => {
    const b = browser(), page = b.open("B"), polls = answer(60, null, 13);
    // A reading of this PC is all that is left of the accepted answer once A owns the polls.
    const local = { ...polls.points[0], source: "codex_jsonl", seriesKey: null, observedAt: iso(at(-240)), usedPercent: 7, remainingPercent: 93 };
    const later = (seconds, owner) => ({ ...polls, generatedAt: iso(at(seconds)), windowEnd: iso(at(seconds)), points: [local, ...polls.points],
      accountRuns: owner ? answer(60, owner, 13).accountRuns : [] });
    b.go(60);
    receive(page, later(60), 60);
    if (written) page.write(true);
    page.live(new Error("offline"));
    for (const [seconds, owner] of [[120, null], [180, "A"]]) {
      b.go(seconds);
      receive(page, later(seconds, owner), seconds);
      assert.deepEqual(used(page), [11, 12, 13]);
      assert.equal(page.state.quotaHistoryLastSuccess, at(seconds));
      assert.match(page.node("#quota-history-badge").textContent, /正在确认账户/);
    }
    assert.equal(b.disk(), null);
    page.live("B");
    assert.deepEqual(used(page), [7]);
    page.write(true);
    assert.deepEqual(b.disk(), { account: null, at: 180, shown: "primary", used: [7] });
  });
}

test("2: a restored copy is not written again, not even when another page has removed it", () => {
  const b = browser(), seed = b.open("A");
  b.go(60);
  receive(seed, answer(60, "A", 13), 60);
  seed.write(true);
  const page = b.open("A"), other = b.open("B"); // B is confirmed in the other page only.
  assert.equal(b.disk(), null);
  page.choose("secondary");
  page.choose("primary");
  page.write();
  page.write(true);
  assert.deepEqual(used(page), [11, 12, 13]);
  assert.deepEqual([page.writes, other.writes], [[], []]);
  assert.equal(b.disk(), null);
});

test("3: after another window was chosen the same answer is written once more, and only once", () => {
  const b = browser(), page = b.open("A");
  b.go(60);
  receive(page, answer(60, "A", 23), 60);
  page.write();
  assert.deepEqual(b.disk(), { account: "A", at: 60, shown: "primary", used: [21, 22, 23] });
  page.choose("secondary");
  b.go(60 + 30 * 60);
  page.write();
  assert.equal(page.writes.length, 1, "one save of the panels an hour while the page stays open");
  b.go(60 + 60 * 60);
  page.write();
  assert.equal(page.writes.length, 2);
  assert.deepEqual(b.disk(), { account: "A", at: 60, shown: "secondary", used: [11, 12, 13] });
  page.choose("primary");
  page.choose("secondary");
  b.go(60 + 180 * 60);
  page.write();
  page.write(true);
  assert.equal(page.writes.length, 2);
  const back = b.open();
  assert.equal(back.state.quotaHistoryWindow, "secondary");
  assert.deepEqual(used(back), [11, 12, 13]);
  back.write(true);
  assert.deepEqual(back.writes, []);
});

for (const from of ["the page that wrote them", "a page that restored them", "a page that is offline"]) {
  test(`4: readings withdrawn in ${from} leave the disk at once, and the next hide writes what is left`, () => {
    const b = browser(), seed = b.open("A"), original = answer(60, "A", 13);
    b.go(60);
    receive(seed, original, 60);
    seed.write();
    const page = from === "the page that wrote them" ? seed : b.open("A");
    if (from === "a page that is offline") page.live(new Error("offline"));
    b.go(120);
    receive(page, reassigned(original, 120, 1, "B"), 120);
    assert.deepEqual(used(page), [11, 13]);
    assert.equal(b.disk(), null);
    b.go(120 + 60 * 60);
    page.write();
    // Offline the later answer was not accepted. The one from before keeps its time.
    assert.deepEqual(b.disk(), { account: "A", at: from === "a page that is offline" ? 60 : 120, shown: "primary", used: [11, 13] });
    page.write(true);
    assert.equal(page.writes.length, page === seed ? 2 : 1);
    assert.deepEqual(used(b.open("A")), [11, 13]);
  });
}

for (const [owner, stays] of [["A", false], [null, false], ["C", true]]) {
  test(`4: a change of login ${stays ? "leaves" : "removes"} a copy ${owner === "A" ? "of the login before" : owner ? "of a third login" : "without a login"}`, () => {
    const b = browser(), page = b.open("A"), other = b.open(owner ?? "A");
    b.go(60);
    receive(page, answer(60, "A", 13), 60);
    b.go(120);
    receive(other, answer(120, owner, 53), 120);
    other.write(true);
    const copy = b.disk();
    assert.deepEqual(copy, { account: owner, at: 120, shown: "primary", used: [51, 52, 53] });
    page.live("B");
    assert.deepEqual(used(page), []);
    assert.deepEqual(b.disk(), stays ? copy : null);
    page.write(true);
    assert.deepEqual(page.writes, []);
  });
}

// 6,000 polls of one login that neither rows nor columns get under the limit, so that the page has to thin them.
function sampled() {
  const b = browser(), seed = b.open("A"), snapshot = answer(60, "A", 13), [poll] = snapshot.points;
  const primary = Array.from({ length: 6000 }, (_, i) => ({ ...poll, usedPercent: i * 1499 / 100000, remainingPercent: (10000000 - i * 1499) / 100000,
    observedAt: iso(at(60) - (6000 - i) * 10000).replace(".000", "." + (1000000 + i * 7919 % 9000000)) }));
  snapshot.points.splice(0, 3, ...primary);
  snapshot.accountRuns[0] = run(primary, "A");
  b.go(60);
  receive(seed, snapshot, 60);
  assert.equal(used(seed).length, 6000);
  seed.write(true);
  const page = b.open("A"), shown = used(page).length;
  assert.ok(shown > 500 && shown <= 1200, String(shown));
  assert.match(meta(page), new RegExp(` · ${shown} 个历史读数（保存前 6000 个）`));
  b.go(120);
  return { b, page, shown, snapshot, primary };
}

for (const change of ["a reading on the curve is withdrawn", "a reading that was left out is withdrawn", "the other window gets an answer"]) {
  test(`5: a thinned copy no longer says how many readings it stood for once ${change}`, () => {
    const { b, page, shown, snapshot, primary } = sampled(), seen = new Set(Array.from(page.state.quotaHistoryPlot, point => point.source.observedAt));
    const onCurve = change.includes("on the curve"), later = { ...snapshot, generatedAt: iso(at(120)), windowEnd: iso(at(120)) };
    if (change.startsWith("the other")) {
      receive(page, { ...later, points: answer(120, "A", 23).points.slice(3), accountRuns: answer(120, "A", 23).accountRuns.slice(1) }, 120);
    } else {
      const poll = primary.slice(1000).find(point => seen.has(point.observedAt) === onCurve);
      receive(page, { ...later, points: [poll], accountRuns: [run([poll], "B")] }, 120);
    }
    const left = shown - (onCurve ? 1 : 0), check = p => {
      assert.equal(used(p).length, left);
      assert.match(meta(p), new RegExp(` · ${left} 个历史读数 · \\d+ 个展示点`));
    };
    check(page);
    page.write(true);
    check(b.open("A"));
  });
}

test("5: only the last thinning counts, also when a page saves an answer after restoring a thinned copy", () => {
  const { b, page, snapshot } = sampled();
  receive(page, { ...snapshot, generatedAt: iso(at(120)), windowEnd: iso(at(120)), points: snapshot.points.slice(1) }, 120);
  assert.match(meta(page), / · 5999 个历史读数 · /);
  page.write(true);
  assert.match(meta(b.open("A")), /（保存前 5999 个）/);
});

// As the installed build and the candidates in between left them. What they noted for each other is not read.
for (const [by, extra, inside] of [
  ["the installed build", {}, {}],
  ["a candidate", { loginAt: iso(at(59)) }, { readingCountSources: { primary: "codex_app_server_v2" }, readingCountExcluded: { primary: [[1, 2]] },
    windowReceipts: { primary: at(60), secondary: at(30) } }],
]) for (const columns of [false, true]) {
  if (columns && by === "the installed build") continue; // It only knew rows.
  test(`a copy that ${by} wrote ${columns ? "by column" : "by row"} is drawn and replaced as before`, () => {
    const b = browser(), { points, accountRuns, ...rest } = answer(60, "A", 13), page = b.open();
    const value = { ...rest, ...(by === "the installed build" ? {} : { accountRuns }), ...inside, points: [points[5], ...points.slice(0, 3)] };
    const slice = { savedAt: iso(at(60)), requestKey: page.requestKey(), account: "A", ...extra };
    b.stored.set(key, columns ? compact({ ...slice, value: { quotaColumnsV1: value } })
      : JSON.stringify({ ...slice, value: { ...value, points: page.foldRows(value.points) } }));
    b.go(90);
    const back = b.open("A");
    assert.deepEqual(used(back), [11, 12, 13]);
    assert.equal(back.state.quotaHistoryLastSuccess, at(60));
    back.choose("secondary");
    assert.deepEqual(used(back), [3]);
    back.choose("primary");
    back.write(true);
    assert.deepEqual(back.writes, []);
    b.go(120);
    receive(back, answer(120, "A", 23), 120);
    back.write(true);
    assert.deepEqual(b.disk(), { account: "A", at: 120, shown: "primary", used: [21, 22, 23] });
    assert.doesNotMatch(b.stored.get(key), /loginAt|readingCount/);
  });
}
