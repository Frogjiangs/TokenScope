// Review of rel/r39: what the page kept in the browser, after another version, a full or damaged store and another account.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { pathToFileURL } from "node:url";
import { runInNewContext } from "node:vm";

const web = process.env.WEB ? pathToFileURL(process.env.WEB + "/") : new URL("../../src/TokenScope.App/wwwroot/", import.meta.url);
const app = await readFile(new URL("app.js", web), "utf8");
const between = (from, to) => app.slice(app.indexOf(from), app.indexOf(to));
const source = between("const dashboardLastGoodCacheKey", "const staleDashboardRecoveryMessage")
  + between("function readLastGoodDashboardCache()", "const state = {")
  + between("function saveLastGoodDashboardSlice(", "function sessionWithoutCapturedContent(");
const together = "tokenscope-dashboard-last-good-v2", start = Date.parse("2026-12-21T15:00:00Z"), day = 86400000;

function open(stored = new Map(), { now = start, room = Infinity } = {}) {
  class Clock extends Date { constructor(...a) { super(...(a.length ? a : [now])); } static now() { return now; } }
  const size = () => [...stored].reduce((sum, [k, v]) => sum + k.length + v.length, 0);
  const localStorage = { get length() { return stored.size; }, key: i => [...stored.keys()][i] ?? null, getItem: key => stored.get(key) ?? null,
    setItem(key, value) {
      if (size() - (stored.get(key)?.length ?? -key.length) + value.length > room) throw Object.assign(new Error("full"), { name: "QuotaExceededError" });
      stored.set(key, value);
    }, removeItem: key => stored.delete(key) };
  const [cache, save, discard, write] = runInNewContext(source
    + "\n[lastGoodDashboardCache, saveLastGoodDashboardSlice, discardLastGoodDashboardSlice, writeLastGoodDashboardSlices]", { localStorage, Date: Clock, JSON });
  return { stored, save, discard, hide: () => write(), close: () => write(true), later(ms) { now += ms; },
    values: () => Object.fromEntries(Object.entries(cache.slices).map(([name, slice]) => [name, slice.value])) };
}
const slice = (value, savedAt = start - 60000, requestKey = "/x") => ({ savedAt: new Date(savedAt).toISOString(), requestKey, value });

test("C1 the entry of the version before is taken over also when the store has no room for a second copy", () => {
  const big = "x".repeat(4000), stored = new Map([[together, JSON.stringify({ version: 2, slices: { overview: slice({ used: 7 }), sessionCatalog: slice({ big }) } })]]);
  const room = [...stored].reduce((sum, [k, v]) => sum + k.length + v.length, 0) + 200;
  const page = open(stored, { room });
  assert.equal(page.values().overview?.used, 7);
  assert.equal(page.values().sessionCatalog?.big.length, 4000, "the page itself starts from what was kept");
  page.save("overview", { used: 8 }, "/x");
  page.close();
  assert.equal(open(stored).values().overview?.used, 8);
});

test("C2 going back to the version before finds a store that it understands or none, never half of one", () => {
  const page = open();
  page.save("overview", { used: 1 }, "/live");
  page.close();
  assert.equal(page.stored.get(together), undefined, "the daily version reads only this key: " + [...page.stored.keys()]);
});

test("C3 a full store keeps an answer that is whole, old or new", () => {
  const stored = new Map(), first = open(stored);
  first.save("overview", { used: 1 }, "/live");
  first.save("sessionCatalog", { rows: "y".repeat(3000) }, "/sessions");
  first.close();
  const room = [...stored].reduce((sum, [k, v]) => sum + k.length + v.length, 0) + 10;
  const second = open(stored, { now: start + 60000, room });
  second.save("sessionCatalog", { rows: "z".repeat(9000) }, "/sessions");
  second.save("overview", { used: 2 }, "/live");
  second.close();
  const third = open(stored, { now: start + 120000 }).values();
  assert.equal(third.overview?.used, 2, "one answer that does not fit kept the others from being written");
  assert.match(third.sessionCatalog?.rows ?? "", /^(y{3000}|z{9000})$/);
});

test("C4 damaged entries of every kind start an empty page, not a broken one", () => {
  const whole = JSON.stringify(slice({ used: 3 }));
  for (const text of ["", "null", "0", "[]", "\"x\"", whole.slice(0, -1), whole.slice(0, 20), "{\"savedAt\":\"nonsense\",\"requestKey\":\"/x\",\"value\":{}}",
    "{\"savedAt\":\"2026-12-21T14:00:00Z\",\"value\":{\"used\":3}}", "\u0000\uffff"]) {
    for (const key of [together, together + ":overview"]) {
      const page = open(new Map([[key, text]]));
      assert.deepEqual(page.values(), {}, key + " = " + JSON.stringify(text));
      page.save("overview", { used: 4 }, "/x");
      page.close();
      assert.deepEqual(open(page.stored).values(), { overview: { used: 4 } });
    }
  }
});

test("C5 names that belong to other parts of the page or to the language are left alone", () => {
  const stored = new Map([["tokenscope-dashboard-view-v1", "{}"], [together + "x:overview", "keep"], ["tokenscope-last-reply-v1:codex-forecast", "{}"],
    [together + ":__proto__", JSON.stringify(slice({ polluted: true }))], [together + ":toString", JSON.stringify(slice(1))]]);
  open(stored);
  assert.equal({}.polluted, undefined);
  assert.equal(stored.get(together + "x:overview"), "keep");
  assert.equal(stored.get("tokenscope-dashboard-view-v1"), "{}");
});

test("C6 a clock that was set back does not keep an old answer for good", () => {
  const stored = new Map(), ahead = open(stored, { now: start + 40 * day });
  ahead.save("overview", { used: 9 }, "/live");
  ahead.close();
  const page = open(stored, { now: start });
  page.save("overview", { used: 10 }, "/live");
  page.close();
  assert.deepEqual(open(stored, { now: start + 1000 }).values(), { overview: { used: 10 } }, "the answer dated in the future stays for good");
});
