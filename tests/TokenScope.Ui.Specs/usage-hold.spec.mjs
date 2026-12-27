import assert from "node:assert/strict";
import { test } from "node:test";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { countOf, createUsageHold, days, heldUsage, standingUsage } from "../../src/TokenScope.App/wwwroot/usage-hold.js";
import { readVariantData } from "../../src/TokenScope.App/wwwroot/variant-loader.js";
import { bootstrap, scheme, wirePacket } from "./supplier-store.spec.mjs";

const tz = "Etc/UTC", providers = ["openai", "anthropic", "google", "deepseek"];
const periods = ["today", "yesterday", "7d", "30d", "90d", "48h", "all"];
const start = Date.parse("2026-12-13T19:00:00Z");
const sameDay = (a, b) => days(tz)(new Date(a)) === days(tz)(new Date(b));

function packet(at, snapshotSeq, counts, scopeEpoch = 2) {
  const reply = wirePacket(bootstrap, { at, snapshotSeq, scopeEpoch, coverage: "partial", refreshPending: true });
  reply.views.deepseek = { balances: [], quotaHistory: [], tokenFlow: [] };
  for (const [view, panel] of Object.entries(reply.views)) {
    if (scopeEpoch === 2) panel.balances = [];
    const suppliers = view === "overview" ? providers : [view];
    panel.usage = periods.map(period => {
      const parts = suppliers.map(provider => ({ provider, exact: counts[providers.indexOf(provider)] }));
      const known = parts.flatMap(p => p.exact ?? []);
      const midnight = at - at % 86400000;
      const from = period === "48h" ? at - 48 * 3600000 : midnight - (period === "yesterday" ? 86400000 : 0);
      return { period, parts, from: new Date(from).toISOString(), to: period === "yesterday" ? new Date(midnight).toISOString() : reply.asOf,
        openaiEstimatedDelta: suppliers.includes("openai") && counts[0] != null ? counts[0] ? 5 : 0 : null,
        exact: known.length ? known.reduce((a, b) => a + b) : null };
    });
    panel.models48h = panel.usage[0].parts.filter(p => p.exact > 0).map(p => ({ ...p, model: "m" + snapshotSeq }));
  }
  return reply;
}

for (const hours of [1, 6]) test("reopening a partial ledger after " + hours + "h keeps only comparable counts once", async t => {
  let now = start, text, reply;
  t.mock.method(Date, "now", () => now);
  const storage = { getItem: () => text, setItem: (_, value) => { text = value; } };
  const open = () => {
    const store = createSupplierStore({ storage, fetchJson: async () => structuredClone(reply),
      schedule: { timeout() {}, cancel() {} } });
    const settle = createUsageHold(providers, sameDay);
    const read = () => {
      const { panel } = readVariantData(store, tz);
      return standingUsage(settle, periods, panel.usage, panel.header?.asOf);
    };
    return { store, read };
  };
  let page = open();
  async function send(wire, route = bootstrap) {
    reply = wire;
    assert.equal((await page.store.request(route)).status, "accepted");
  }
  const initial = packet(start, 1, [111111, 222222, 333333, 444444], 1);
  await send(initial);
  page.read();
  await send(wirePacket(scheme, { at: start, snapshotSeq: 2 }), scheme);
  now += hours * 3600000;
  if (hours === 6) await send({ ...packet(now - 1000, 2, [null, null, null, null]), coverage: "unavailable" });
  const partial = packet(now, 3, [null, 0, 8888, 0]);
  await send(partial);
  const displayed = page.read();
  for (const row of displayed) {
    const keep = hours === 1 || ["48h", "all"].includes(row.period);
    assert.deepEqual(row.parts.map(p => p.exact), [keep ? 111111 : null, 0, 8888, 0]);
    assert.equal(row.exact, keep ? 119999 : 8888);
    assert.equal(row.openaiEstimatedDelta, keep ? 5 : null);
  }
  for (let i = 0; i < 2; i++) {
    page.store.dispose();
    page = open();
    const usage = page.read();
    assert.deepEqual(usage, displayed);
    const { panel, schemeB } = readVariantData(page.store, tz);
    assert.deepEqual(countOf({ ...panel, usage }, "openai", "48h", String),
      { exact: 111111, held: true, note: initial.asOf + " 的读数" });
    const [single] = page.store.query({ provider: "openai", poolScope: "usage", timeRange: "48h" });
    const card = createUsageHold(["openai"], sameDay)("48h", single.asOf, single.value);
    assert.deepEqual([card.exact, card.readAt], [111111, initial.asOf]);
    assert.deepEqual(panel.models.filter(m => m.provider === "google").map(m => m.model), ["m3"]);
    assert.equal(panel.balances.length, 0);
    assert.ok(schemeB.accounts.every(a => !a.scopeKey));
    await send(partial);
    assert.equal(page.store.stats().rejected.same_seq_mismatch, 0);
    assert.deepEqual(page.read(), displayed);
  }
  // The next packet lost the whole 48h count and a different supplier elsewhere.
  const next = packet(++now, 4, [null, 1, null, 0]);
  const gap = next.views.overview.usage.find(row => row.period === "48h");
  gap.exact = null;
  for (const part of gap.parts) part.exact = null;
  await send(next);
  const mixed = page.read(), previous = mixed.find(row => row.period === "48h");
  assert.equal(previous.exact, 119999);
  assert.equal(previous.readAt, partial.asOf);
  assert.deepEqual(previous.parts.map(p => p.readAt), [initial.asOf, partial.asOf, partial.asOf, partial.asOf]);
  assert.equal(mixed.find(row => row.period === "all").exact, 120000);
  page.store.dispose();
  page = open();
  assert.deepEqual(page.read(), mixed);
  await send(packet(++now, 5, [0, 0, 0, 0]));
  page.store.dispose();
  page = open();
  assert.ok(page.read().every(row => row.exact === 0 && row.openaiEstimatedDelta === 0
    && !row.including && row.parts.every(p => !p.readAt)));
  page.store.dispose();
});

for (const [drawn, taken] of [[0, 28], [28, 0]]) test(`a page that was away shows the ${taken} that the store took, not the ${drawn} that it drew before`, async t => {
  let now = start, text, reply;
  t.mock.method(Date, "now", () => now);
  const storage = { getItem: () => text, setItem: (_, value) => { text = value; } };
  const open = () => {
    const store = createSupplierStore({ storage, fetchJson: async () => structuredClone(reply), schedule: { timeout() {}, cancel() {} } });
    const all = createUsageHold(providers, sameDay), google = createUsageHold(["google"], sameDay), openai = createUsageHold(["openai"], sameDay);
    return { store, overview() {
      const { panel } = readVariantData(store, tz);
      return standingUsage(all, periods, panel.usage, panel.header.asOf);
    }, details() {
      const { agObs } = readVariantData(store, tz), rows = store.query({ provider: "openai", poolScope: "usage" });
      return [standingUsage(openai, periods, rows.map(row => row.value), rows[0].asOf), standingUsage(google, periods, agObs.usage, agObs.overviewHeader.asOf)];
    } };
  };
  let page = open();
  const send = async wire => { reply = wire; assert.equal((await page.store.request(bootstrap)).status, "accepted"); page.overview(); };
  await send(packet(start, 1, [drawn, 1, drawn, 4]));
  assert.ok(page.details().flat().every(row => row.exact === drawn && !row.readAt));
  now += 60000;
  const seen = packet(now, 2, [taken, 1, taken, 4]);
  await send(seen);
  // The service starts again and reads two of the four ledgers first.
  now += 60000;
  await send({ ...packet(now, 1, [null, 1, null, 4]), bootId: "B2" });
  const back = page.details();
  for (const [i, rows] of back.entries()) for (const row of rows)
    assert.deepEqual([row.exact, row.readAt, row.parts.map(p => [p.exact, p.readAt]), row.openaiEstimatedDelta],
      [taken, seen.asOf, [[taken, seen.asOf]], i ? null : taken ? 5 : 0], row.period);
  assert.deepEqual(page.details(), back, "drawn again");
  for (const row of page.overview()) assert.deepEqual([row.exact, row.parts[2].exact, row.parts[2].readAt], [5 + 2 * taken, taken, seen.asOf]);
  page.store.dispose();
  page = open();
  assert.deepEqual(page.details(), back, "opened again");
  for (const [i, count] of [31, 0].entries()) {
    now += 60000;
    await send({ ...packet(now, i + 2, [count, 1, count, 4]), bootId: "B2" });
    assert.ok(page.details().flat().every(row => row.exact === count && !row.readAt && !row.parts[0].readAt));
  }
  page.store.dispose();
});

// Whole hours are enough for these zones.
function midnightOf(zone, at) {
  const day = days(zone);
  let from = at - at % 3600000;
  while (day(from - 1) === day(at)) from -= 3600000;
  return from;
}
const iso = at => new Date(at).toISOString();

for (const [zone, begin] of [["Etc/UTC", "2026-12-13T19:00:00Z"], ["America/New_York", "2026-10-31T20:00:00Z"], ["Asia/Shanghai", "2026-12-31T10:00:00Z"]])
  test("however seldom a page is drawn, each count is the last one of its days and the total is their sum, in " + zone, t => {
    let now = Date.parse(begin), seed = 7;
    t.mock.method(Date, "now", () => now);
    const random = n => (seed = seed * 48271 % 2147483647) % n;
    const same = (a, b) => days(zone)(new Date(a)) === days(zone)(new Date(b));
    const ids = ["today", "7d", "48h"], chance = [1, 2, 5, 17];
    const lanes = [providers, ["google"], ["openai"]].map(suppliers => ({ suppliers, stored: new Map(), last: new Map(),
      pages: chance.map(() => createUsageHold(suppliers, same)) }));
    let away = 0, both = 0;
    for (let step = 0; step < 500; step++) {
      now += 1000 * (1 + random(step % 9 ? 900 : 20000));
      const asOf = iso(now), read = providers.map(() => random(3) ? null : random(4) * random(1000)), estimate = random(3) ? null : random(9);
      const drawn = chance.map(n => !random(n));
      for (const { suppliers, stored, last, pages } of lanes) for (const id of ids) {
        const parts = suppliers.map(provider => ({ provider, exact: read[providers.indexOf(provider)] })), known = parts.filter(p => p.exact !== null);
        const value = { period: id, parts, from: iso(id === "48h" ? now - 48 * 3600000 : midnightOf(zone, now) - (id === "7d" ? 6 * 86400000 : 0)), to: asOf,
          exact: known.length ? known.reduce((sum, p) => sum + p.exact, 0) : null, openaiEstimatedDelta: suppliers.includes("openai") ? estimate : null };
        const row = { asOf, value, key: { canonicalTz: zone, timeRange: id } }, previous = stored.get(id);
        const kept = previous && heldUsage(suppliers, previous, row);
        const wire = kept ? { ...value, heldUsage: kept } : value;
        stored.set(id, { asOf, value: wire, heldUsage: kept });
        // What was read, by supplier, without any of the code above.
        const facts = last.get(id) ?? last.set(id, new Map()).get(id);
        const comparable = fact => fact && (id === "48h" || same(fact.at, asOf)) ? fact : undefined;
        for (const { provider, exact } of known) facts.set(provider, { exact, at: asOf });
        if (known.length) facts.set("total", { at: asOf });
        if (value.openaiEstimatedDelta !== null) facts.set("estimate", { exact: value.openaiEstimatedDelta, at: asOf });
        const counts = suppliers.map(provider => comparable(facts.get(provider)));
        const expected = { parts: counts.map(fact => [fact?.exact ?? null, fact && fact.at !== asOf ? fact.at : undefined]),
          exact: counts.some(Boolean) ? counts.reduce((sum, fact) => sum + (fact?.exact ?? 0), 0) : null,
          readAt: known.length ? undefined : comparable(facts.get("total"))?.at, estimate: comparable(facts.get("estimate"))?.exact ?? null };
        both += Number(new Set(counts.filter(fact => fact && fact.at !== asOf).map(fact => fact.at)).size > 1);
        for (const [i, settle] of [...pages, createUsageHold(suppliers, same)].entries()) {
          if (drawn[i] === false) { away++; continue; }
          const got = settle(id, asOf, wire);
          assert.deepEqual({ parts: got.parts.map(p => [p.exact, p.readAt]), exact: got.exact, readAt: got.readAt, estimate: got.openaiEstimatedDelta ?? null },
            expected, `${id} of ${suppliers} at ${asOf}, page ${i}`);
        }
      }
    }
    assert.ok(away > 5000 && both > 500, [away, both].join());
  });

test("a count of another day or another time zone gives way to the comparable one, also an earlier one", t => {
  const zone = "America/New_York", evening = Date.parse("2026-12-14T04:50:00Z"), night = evening + 15 * 60000;
  t.mock.method(Date, "now", () => night + 60000);
  const same = (a, b) => days(zone)(new Date(a)) === days(zone)(new Date(b));
  const row = (at, exact, from = midnightOf(zone, at)) => ({ period: "today", from: iso(from), to: iso(at), exact, parts: [{ provider: "google", exact }] });
  const kept = { at: iso(night), parts: [{ provider: "google", exact: 28, readAt: iso(night) }], exact: 28, readAt: iso(night) };
  const missing = row(night + 60000, null), settled = (settle, wire) => {
    const { exact, readAt } = settle("today", missing.to, wire);
    return [exact, readAt];
  };
  // Ten minutes before midnight the page showed the count of the day before.
  const page = () => { const settle = createUsageHold(["google"], same); settle("today", iso(evening), row(evening, 900)); return settle; };
  assert.deepEqual(settled(page(), { ...missing, heldUsage: kept }), [28, kept.at]);
  assert.deepEqual(settled(page(), missing), [null, undefined]);
  // The computer came from a zone whose day had begun hours before. That count is the later one, but of other hours.
  const moved = from => {
    const settle = createUsageHold(["google"], same);
    settle("today", iso(night + 30000), row(night + 30000, 900, from));
    return settle;
  };
  const elsewhere = midnightOf("Asia/Shanghai", night);
  assert.deepEqual(settled(moved(elsewhere), { ...missing, heldUsage: kept }), [28, kept.at]);
  assert.deepEqual(settled(moved(elsewhere), missing), [null, undefined]);
  assert.deepEqual(settled(moved(), { ...missing, heldUsage: kept }), [900, iso(night + 30000)]);
});

test("when the page and the store each have a later count, the total is made of the ones that stand", () => {
  const at = minute => iso(start + minute * 60000);
  const row = (...exact) => ({ period: "7d", exact: exact.some(n => n !== null) ? exact.reduce((sum, n) => sum + (n ?? 0), 0) : null,
    parts: exact.map((n, i) => ({ provider: providers[i], exact: n })) });
  const page = () => {
    const settle = createUsageHold(providers, sameDay);
    settle("7d", at(0), row(100, 1, 10, null));
    assert.equal(settle("7d", at(3), row(130, null, null, null)).exact, 141);
    return settle;
  };
  // Another route told the store about Google and DeepSeek in between.
  const held = { at: at(1), parts: [{ provider: "openai", exact: 100, readAt: at(0) }, { provider: "google", exact: 28, readAt: at(1) },
    { provider: "deepseek", exact: 4, readAt: at(1) }] };
  const settle = page(), wire = { ...row(null, null, null, null), heldUsage: { ...held, exact: 132, readAt: at(1) } };
  for (let i = 0; i < 2; i++) {
    const whole = settle("7d", at(4), wire);
    assert.deepEqual([whole.exact, whole.readAt, whole.including], [163, at(3), undefined]);
    assert.deepEqual(whole.parts.map(p => [p.exact, p.readAt]), [[130, at(3)], [1, at(0)], [28, at(1)], [4, at(1)]]);
  }
  const own = page()("7d", at(4), { ...row(null, 7, null, null), heldUsage: held });
  assert.deepEqual([own.exact, own.readAt, own.parts.map(p => p.exact)], [169, undefined, [130, 7, 28, 4]]);
  assert.deepEqual(own.including, [["openai", 3], ["google", 1], ["deepseek", 1]].map(([provider, n]) => ({ provider, readAt: at(n) })));
});
