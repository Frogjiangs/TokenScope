// The page keeps its last answers for the next time it is opened. They are written when it is left, not while it is in use.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { runInNewContext } from "node:vm";

const app = await readFile(new URL("../../src/TokenScope.App/wwwroot/app.js", import.meta.url), "utf8");
const between = (from, to) => app.slice(app.indexOf(from), app.indexOf(to));
const source = between("const dashboardLastGoodCacheKey", "const staleDashboardRecoveryMessage")
  + between("function readLastGoodDashboardCache()", "const state = {")
  + between("function saveLastGoodDashboardSlice(", "function sessionWithoutCapturedContent(");
const together = "tokenscope-dashboard-last-good-v2", start = Date.parse("2026-12-21T15:00:00Z"), day = 86400000;

function open(stored = new Map(), now = start) {
  const writes = [];
  class Clock extends Date { constructor(...a) { super(...(a.length ? a : [now])); } static now() { return now; } }
  const localStorage = { get length() { return stored.size; }, key: i => [...stored.keys()][i] ?? null, getItem: key => stored.get(key) ?? null,
    setItem(key, value) { stored.set(key, value); writes.push([key, value.length]); }, removeItem: key => stored.delete(key) };
  const [cache, save, discard, write] = runInNewContext(source
    + "\n[lastGoodDashboardCache, saveLastGoodDashboardSlice, discardLastGoodDashboardSlice, writeLastGoodDashboardSlices]", { localStorage, Date: Clock, JSON });
  return { stored, writes, save, discard, hide: () => write(), close: () => write(true), later(ms) { now += ms; },
    values: () => Object.fromEntries(Object.entries(cache.slices).map(([name, slice]) => [name, slice.value])) };
}
const sessions = { items: Array.from({ length: 200 }, (_, i) => ({ id: i, title: "任务 " + i })) };

test("an hour of answers writes nothing; leaving the page writes the last of each once", () => {
  const page = open();
  page.save("sessionCatalog", sessions, "/sessions");
  for (let used = 1; used <= 600; used++) { page.later(6000); page.save("overview", { used }, "/live"); }
  assert.deepEqual(page.writes, []);
  page.close();
  assert.equal(page.writes.length, 2);
  assert.deepEqual(open(page.stored).values(), { sessionCatalog: sessions, overview: { used: 600 } });
  page.save("overview", { used: 601 }, "/live");
  page.close();
  assert.equal(page.writes.length, 3, "The large answer that did not change was written again.");
  assert.deepEqual(open(page.stored).values(), { sessionCatalog: sessions, overview: { used: 601 } });
});

test("a page that is hidden after every short look writes at most every ten minutes", () => {
  const page = open();
  for (let look = 0; look < 40; look++) {
    page.save("overview", { look }, "/live");
    page.hide();
    page.later(30000);
  }
  assert.equal(page.writes.length, 2);
  assert.deepEqual(open(page.stored).values(), { overview: { look: 20 } });
});

test("two open pages do not put each other's answers back to older ones", () => {
  const first = open(), second = open(first.stored, start + 1000);
  first.save("sessionCatalog", sessions, "/sessions");
  first.save("overview", { used: 1 }, "/live");
  second.save("usageSummary", { today: 5 }, "/summary");
  second.save("overview", { used: 2 }, "/live");
  second.close();
  first.close();
  assert.deepEqual(open(first.stored, start + 2000).values(), { overview: { used: 2 }, usageSummary: { today: 5 }, sessionCatalog: sessions });
});

test("answers kept by an earlier version are taken over once, and what is old or damaged is not shown", () => {
  const slice = (value, savedAt = start - day) => ({ savedAt: new Date(savedAt).toISOString(), requestKey: "/x", value });
  const stored = new Map([[together, JSON.stringify({ version: 2, slices: { overview: slice({ used: 7 }), historySeries: slice([1], start - 31 * day) } })],
    [together + ":usageSummary", "{"], [together + ":sessionCatalog", JSON.stringify(slice([2], start - 31 * day))], ["unrelated", "1"]]);
  assert.deepEqual(open(stored).values(), { overview: { used: 7 } });
  assert.deepEqual([...stored.keys()].sort(), [together + ":overview", "unrelated"]);
  assert.deepEqual(open(stored).values(), { overview: { used: 7 } });
  assert.deepEqual(open(new Map([[together, "{"]])).values(), {});
});

test("a withdrawn answer is gone for the next page too, written or not", () => {
  for (const written of [true, false]) {
    const page = open();
    page.save("sessionCatalog", sessions, "/sessions");
    page.save("overview", { used: 1 }, "/live");
    if (written) page.close();
    page.discard("sessionCatalog");
    page.close();
    assert.deepEqual(open(page.stored).values(), { overview: { used: 1 } });
    assert.ok(![...page.stored.values()].some(value => value.includes("任务")));
  }
});

test("a full or blocked storage never disturbs the page", () => {
  const page = open();
  page.stored.set = () => { throw new Error("QuotaExceededError"); };
  page.save("overview", { used: 1 }, "/live");
  page.close();
  assert.deepEqual(page.values(), { overview: { used: 1 } });
});
