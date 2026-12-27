// What a page showed last is written once, when it is hidden or closed. It has to come back exactly as it was,
// and only to the same run of the service and the same account scope.
import assert from "node:assert/strict";
import { test } from "node:test";
import { compact, createShelf, unpack } from "../../src/TokenScope.App/wwwroot/last-replies.js";

const again = value => unpack(JSON.parse(compact(value)));

// A repeatable source of chance.
function dice(seed) {
  let state = seed;
  const roll = n => (state = state * 48271 % 2147483647) % n;
  return { roll, pick: list => list[roll(list.length)] };
}

test("rows of every shape come back as they were", () => {
  const words = ["", "|", "a|b", "~", "0", "z9", "无读数", "😀", "\\u4e2d", "\"", "\n", "2026-12-21T23:59:59.123Z"];
  for (let seed = 1; seed <= 400; seed++) {
    const { roll, pick } = dice(seed);
    const start = 1766000000000 + roll(1e9);
    const makers = [
      i => new Date(start + i * 60000).toISOString(), i => new Date(start + i * roll(100000)).toISOString(),
      () => pick(words), () => pick([null, "active", "observed"]), () => roll(100) / 7, () => pick([0, 1, true, false, null]),
      i => i, () => "same", () => null, i => words.slice(0, i % words.length).join(""), () => pick(["账户", "account"]),
      i => "x".repeat(i % 50) + "|",
    ];
    const names = Array.from({ length: 1 + roll(6) }, (_, i) => pick(["at", "资", "resetAt", "v", "columns", "runs"]) + i);
    const columns = names.map(() => pick(makers));
    const rows = Array.from({ length: roll(60) }, (_, i) => Object.fromEntries(names.map((name, n) => [name, columns[n](i)])));
    // One row that differs in shape is as good as a hundred.
    if (rows.length && roll(4) === 0) pick([() => rows.push({}), () => rows.push(null), () => rows.push({ other: 1 }),
      () => { rows[roll(rows.length)][names[0]] = { deep: [1, rows.length] }; }, () => rows.push([1, 2])])();
    const value = pick([rows, { rows, more: [rows, "text"] }, { points: rows, reasons: ["过期"], n: null }]);
    assert.deepEqual(again(value), value, "seed " + seed);
    assert.equal(JSON.stringify(again(value)), JSON.stringify(value), "the order of the fields, seed " + seed);
  }
});

test("a chart takes a fraction of its text and is stored with one byte for a character", () => {
  const points = Array.from({ length: 1440 }, (_, i) => ({ at: new Date(1766000000000 + i * 60000).toISOString(),
    usedPercent: Math.floor(i / 90), resetAt: "2026-12-24T15:00:00.000Z", gap: null }));
  const line = { provider: "anthropic", label: "个人 · 周窗", points };
  const text = compact(line);
  assert.ok(text.length < JSON.stringify(line).length / 5, text.length + " of " + JSON.stringify(line).length);
  assert.doesNotMatch(text, /[\u0100-\uffff]/, "one other character doubles what the browser stores");
  assert.deepEqual(unpack(JSON.parse(text)), line);
});

test("a name that the packing uses itself is refused instead of misread", () => {
  assert.throws(() => compact({ "~": ["at"], rows: 1, columns: [] }), /Reserved/);
  assert.throws(() => unpack({ "~": ["at"], rows: 3, columns: [{ values: ["a"] }] }), /Damaged/);
});

function browser() {
  const texts = new Map(), writes = [];
  return { texts, writes, getItem: key => texts.get(key) ?? null,
    setItem(key, value) { writes.push(key); texts.set(key, value); } };
}
const run = { bootId: "B1", scopeEpoch: 3, snapshotSeq: 9 };

test("an answer stays in memory until the page is left, then it is written once", () => {
  const storage = browser(), shelf = createShelf({ storage, owner: () => run });
  for (let i = 0; i < 50; i++) shelf.put("claude-overview", { i });
  assert.deepEqual(storage.writes, []);
  assert.deepEqual(shelf.take("claude-overview"), { i: 49 }, "a view that opens meanwhile gets the latest");
  shelf.save();
  shelf.save();
  assert.equal(storage.writes.length, 1);
  assert.deepEqual(createShelf({ storage, owner: () => ({ ...run, snapshotSeq: 10 }) }).take("claude-overview"), { i: 49 });
});

test("an answer never crosses to another run of the service, another account scope or an unknown one", () => {
  const storage = browser();
  let owner = run;
  const shelf = createShelf({ storage, owner: () => owner });
  shelf.put("hero-estimates", { n: 1 });
  shelf.save();
  shelf.put("codex-forecast", { n: 2 });
  for (owner of [{ ...run, bootId: "B2" }, { ...run, scopeEpoch: 4 }, null, undefined]) {
    assert.equal(shelf.take("hero-estimates"), null, "written before");
    assert.equal(shelf.take("codex-forecast"), null, "still in memory");
  }
  shelf.put("codex-forecast", { n: 3 });
  owner = run;
  assert.deepEqual(shelf.take("codex-forecast"), { n: 2 }, "an answer without a known owner is not kept");
});

test("the last answer is given out across restarts and logins by its own name only, and says that it is another's", t => {
  t.mock.timers.enable({ apis: ["Date"], now: 1766000000000 });
  const storage = browser();
  let owner = run;
  const shelf = createShelf({ storage, owner: () => owner });
  shelf.put("claude-overview:current", { n: 1 });
  assert.deepEqual(shelf.last("claude-overview:current"), { data: { n: 1 }, at: 1766000000000, current: true }, "still in memory");
  shelf.save();
  t.mock.timers.tick(60000);
  for (owner of [{ ...run, bootId: "B2" }, { ...run, scopeEpoch: 4 }, null, undefined])
    assert.deepEqual(shelf.last("claude-overview:current"), { data: { n: 1 }, at: 1766000000000, current: false });
  assert.equal(shelf.last("claude-overview:another"), null);
  owner = run;
  assert.deepEqual(shelf.last("claude-overview:current"), { data: { n: 1 }, at: 1766000000000, current: true });
});

test("a tab that was left behind does not put an older answer back", t => {
  t.mock.timers.enable({ apis: ["Date"], now: 1766000000000 });
  const storage = browser(), old = createShelf({ storage, owner: () => run }), current = createShelf({ storage, owner: () => run });
  old.put("hero-estimates", { n: 1 });
  old.put("codex-forecast", { n: 1 });
  t.mock.timers.tick(60000);
  current.put("hero-estimates", { n: 2 });
  current.save();
  old.save();
  const next = createShelf({ storage, owner: () => run });
  assert.deepEqual([next.take("hero-estimates"), next.take("codex-forecast")], [{ n: 2 }, { n: 1 }]);
});

test("no storage, a full one, a blocked one or a damaged text never disturbs the page", () => {
  const blocked = { getItem() { throw new Error("SecurityError"); }, setItem() { throw new Error("QuotaExceededError"); } };
  for (const storage of [null, blocked, { getItem: () => "{\"bootId\":\"B1\"", setItem() {} }, { getItem: () => "null", setItem() {} }]) {
    const shelf = createShelf({ storage, owner: () => run });
    assert.equal(shelf.take("hero-estimates"), null);
    assert.equal(shelf.last("claude-overview:current")?.data, undefined);
    shelf.put("hero-estimates", { n: 1 });
    shelf.save();
    assert.equal(shelf.take("hero-estimates"), null);
  }
});

test("an answer that is too large leaves the smaller ones their place", () => {
  const storage = browser(), shelf = createShelf({ storage, owner: () => run, limit: 500 });
  shelf.put("claude-overview", { text: "7".repeat(600) });
  shelf.put("hero-estimates", { n: 1 });
  shelf.save();
  assert.deepEqual([...storage.texts.keys()], ["tokenscope-last-reply-v1:hero-estimates"]);
});
