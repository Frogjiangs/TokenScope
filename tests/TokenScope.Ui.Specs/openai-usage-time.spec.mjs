import assert from "node:assert/strict";
import { test } from "node:test";
import { createOpenAiUsage } from "../../src/TokenScope.App/wwwroot/openai-usage.js";
import { usageLifetime } from "../../src/TokenScope.App/wwwroot/quote-hold.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { createUsageHold, days, standingUsage } from "../../src/TokenScope.App/wwwroot/usage-hold.js";
import { readVariantData } from "../../src/TokenScope.App/wwwroot/variant-loader.js";
import { bootstrap, wirePacket } from "./supplier-store.spec.mjs";

const ids = ["today", "yesterday", "7d", "30d", "all", "48h"];
const minute = 60000, day = 1440 * minute, noon = Date.parse("2026-12-21T12:00:00Z");
// OpenAI projections of a complete ledger, an incomplete one with just today's rows, and a missing one.
// No timestamps are attached to the counts here. The store and both views have to keep them.
const full = { exact: [101, 0, 101, 101, 101, 101], estimate: [5, 0, 5, 5, 5, 5] };
const partial = { exact: [31, null, 31, 31, 31, 31], estimate: [7, 0, 7, 7, 7, 7] };
const missing = { exact: Array(6).fill(null), estimate: Array(6).fill(null) };

function page(t, start = noon, tz = "Etc/UTC", midnight = noon - day / 2) {
  t.mock.timers.enable({ apis: ["Date", "setTimeout"], now: start });
  const doc = Object.assign(new EventTarget(), { defaultView: new EventTarget() });
  const cells = ids.map(usagePeriod => ({ dataset: { usagePeriod }, strong: {}, small: { removeAttribute() {} },
    querySelector(name) { return this[name]; } }));
  const status = {}, note = {}, mode = { getAttribute: () => "true" };
  const strip = { querySelectorAll: () => cells.slice(0, -1), querySelector: key => ({
    "#usage-summary-status": status, '[data-capacity-metric="rolling48"]': cells.at(-1), '[data-accounting-mode="inclusive"]': mode,
  })[key] };
  const root = { ownerDocument: doc, querySelector: key => key === "#usage-summary-strip" ? strip : note };
  let reply, seq = 0;
  const store = createSupplierStore({ fetchJson: async () => reply, storage: { getItem: () => null, setItem() {} } });
  const card = createOpenAiUsage(root, { store, format: { formatTokens: String, number: String, localZone: () => tz } });
  const settle = createUsageHold(["openai", "anthropic", "google", "deepseek"], (a, b) => days(tz)(new Date(a)) === days(tz)(new Date(b)));
  card.activate();
  t.after(() => { card.dispose(); store.dispose(); });

  async function send({ exact, estimate }, flags = {}, zone = tz) {
    const at = Date.now();
    reply = wirePacket(bootstrap, { at, snapshotSeq: ++seq, coverage: "partial", ...flags });
    reply.tz = zone;
    const from = [midnight, midnight - day, midnight - 6 * day, midnight - 29 * day, null, at - 2 * day];
    for (const view of ["openai", "overview"]) for (const row of reply.views[view].usage) {
      const i = ids.indexOf(row.period);
      const part = row.parts.find(p => p.provider === "openai");
      part.exact = part.nativeExact = exact[i];
      row.exact = view === "openai" ? exact[i] : row.parts.reduce((sum, p) => sum + (p.exact ?? 0), 0);
      row.openaiEstimatedDelta = estimate[i];
      row.from = from[i] === null ? null : new Date(from[i]).toISOString();
      if (row.period === "yesterday") row.to = new Date(midnight).toISOString();
    }
    assert.equal((await store.request(bootstrap + "?tz=" + encodeURIComponent(zone))).status, "accepted");
    if (zone !== tz) return; // another zone refreshed while the page was away
    card.render();
    const { panel } = readVariantData(store, tz);
    const overview = standingUsage(settle, ids, panel.usage, panel.header.asOf);
    assert.deepEqual(cells.map(c => c.strong.textContent), overview.map(row => String(row.parts.find(p => p.provider === "openai").exact ?? "未核")));
  }
  function badge(text) {
    assert.equal(status.textContent, text);
    assert.equal(status.className, "source-badge " + (text === "本地精确" ? "exact" : "partial"));
    if (text.includes("更新")) assert.ok(note.textContent.startsWith(text + "。"), note.textContent);
  }
  return { send, badge, cells, note, store, card, tick: ms => t.mock.timers.tick(ms), exactOnly() {
    mode.getAttribute = () => "false";
    doc.defaultView.dispatchEvent(new Event("tokenscope:accounting-mode"));
  } };
}

test("an expired packet with no OpenAI readings cannot renew any of their times", async t => {
  const p = page(t);
  await p.send(full);
  p.badge("本地精确");
  p.tick(2 * minute);
  await p.send(missing, { bootId: "B2" });
  p.tick(usageLifetime - 1);
  p.badge("12:00 的用量 · 更新中");
  p.tick(21); // the card's own expiry timer
  p.badge("12:00 的用量 · 更新中");
  assert.deepEqual(p.cells.map(c => c.strong.textContent), full.exact.map(String));
  assert.equal(p.cells[1].dataset.reading, "zero");
  assert.equal(p.cells[5].small.textContent, "上次读取 12:00 · +估 5");
  assert.match(p.note.textContent, /独立估算，不计入精确数/);
  p.exactOnly();
  assert.equal(p.cells[0].small.textContent, "");
  assert.equal(p.cells[0].strong.textContent, "101");
});

test("mixed readings date both the earlier zero and the new counts, even after a later failure", async t => {
  const p = page(t);
  await p.send(full);
  p.tick(minute);
  await p.send(partial);
  p.badge("读取时间 12:00–12:01 · 更新中");
  assert.equal(p.cells[0].strong.textContent, "31");
  assert.equal(p.cells[1].strong.textContent, "0");
  assert.match(p.cells[5].small.textContent, /12:01 · \+估 7/);
  p.tick(minute);
  await p.send(missing, { refreshState: "failed" });
  p.tick(usageLifetime + 20);
  p.badge("读取时间 12:00–12:01 · 更新失败");
  assert.equal(p.cells[5].small.textContent, "上次读取 12:01 · +估 7");
});

test("returning to the original zone keeps each reading through expiry and the next missing reply", async t => {
  const p = page(t);
  await p.send(full);
  p.tick(minute);
  await p.send(partial);
  p.card.deactivate();
  p.tick(minute);
  await p.send(missing, {}, "Africa/Abidjan"); // same offset, distinct packet
  p.card.activate();
  const check = () => {
    p.badge("读取时间 12:00–12:01 · 更新中");
    assert.deepEqual(p.cells.map(c => c.strong.textContent), ["31", "0", "31", "31", "31", "31"]);
    assert.equal(p.cells[1].dataset.reading, "zero");
    assert.equal(p.cells[5].small.textContent, "上次读取 12:01 · +估 7");
  };
  check();
  p.tick(usageLifetime + 20);
  check();
  await p.send(missing);
  check();
});

test("a different zone cannot postpone expiry or redate a whole minute of readings", async t => {
  const p = page(t);
  await p.send(full);
  p.card.deactivate();
  p.tick(minute);
  await p.send(missing, {}, "Asia/Shanghai");
  p.card.activate();
  p.badge("本地精确");
  assert.equal(p.cells[5].small.textContent, "截至 12:00 · +估 5");
  p.tick(usageLifetime - minute + 20);
  p.badge("12:00 的用量 · 更新中");
  assert.equal(p.cells[5].small.textContent, "上次读取 12:00 · +估 5");
});

test("a single rechecked zero dates only its own row, even when the next reply is empty", async t => {
  const p = page(t);
  await p.send(full);
  p.tick(2 * minute);
  const [row] = p.store.query({ ns: { route: bootstrap, canonicalTz: "Etc/UTC" },
    provider: "openai", poolScope: "usage", timeRange: "yesterday" });
  assert.equal(p.store.put(row.key, row.value).status, "accepted");
  p.card.render();
  p.badge("读取时间 12:00–12:02 · 更新中");
  assert.equal(p.cells[5].small.textContent, "上次读取 12:00 · +估 5");
  p.tick(minute);
  await p.send(missing);
  p.badge("读取时间 12:00–12:02 · 更新中");
  assert.equal(p.cells[1].dataset.reading, "zero");
  assert.equal(p.cells[5].small.textContent, "上次读取 12:00 · +估 5");
});

test("only a range across a clock change distinguishes the two local offsets", async t => {
  const p = page(t, Date.parse("2026-11-01T05:20Z"), "America/New_York", Date.parse("2026-11-01T04:00Z"));
  await p.send(full);
  p.tick(30000);
  await p.send(partial);
  p.badge("01:20 的用量 · 更新中");
  p.tick(60 * minute);
  await p.send(partial);
  p.badge("读取时间 01:20 GMT-4–01:20 GMT-5 · 更新中");
  assert.equal(p.cells[5].small.textContent, "上次读取 01:20 · +估 7");
  p.tick(minute);
  await p.send(full);
  p.tick(minute);
  await p.send(partial);
  p.badge("读取时间 01:21–01:22 · 更新中");
});

test("an old packet with some new counts still dates the held 48 hours separately", async t => {
  const p = page(t);
  await p.send(full);
  p.tick(2 * minute);
  await p.send({ exact: [null, null, 42, 42, 42, null], estimate: Array(6).fill(0) });
  p.tick(usageLifetime + 20);
  p.badge("读取时间 12:00–12:02 · 更新中");
  assert.equal(p.cells[5].small.textContent, "上次读取 12:00");
});

test("no known count has no time, and a new verified zero clears the old reading", async t => {
  const p = page(t);
  p.badge("读取中");
  await p.send(missing);
  p.tick(usageLifetime + 20);
  p.badge("无已核用量");
  assert.equal(p.cells[5].strong.textContent, "未核");
  await p.send(full);
  p.tick(minute);
  await p.send(missing);
  p.badge("12:01 的用量 · 更新中");
  p.tick(minute);
  await p.send({ exact: Array(6).fill(0), estimate: Array(6).fill(0) });
  p.badge("本地精确");
  assert.ok(p.cells.every(c => c.strong.textContent === "0"));
  p.tick(usageLifetime + 20);
  p.badge("12:03 的用量 · 更新中");
});

test("local midnight drops both civil days and dates the remaining readings in their own zone", async t => {
  const p = page(t, Date.parse("2026-12-21T04:58Z"), "America/New_York", Date.parse("2026-12-20T05:00Z"));
  await p.send(full);
  p.tick(minute);
  await p.send(missing);
  p.tick(usageLifetime + 20);
  p.badge("12/20 23:58 的用量 · 更新中");
  assert.deepEqual(p.cells.map(c => c.strong.textContent), ["未核", "未核", "101", "101", "101", "101"]);
  assert.equal(p.cells[5].small.textContent, "上次读取 12/20 23:58 · +估 5");
});
