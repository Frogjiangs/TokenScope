import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { runInNewContext } from "node:vm";
import { createShelf } from "../../src/TokenScope.App/wwwroot/last-replies.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import {
  applyVariantConfig, createVariantOrchestrator, DEFAULT_PRODUCTION_CONFIG, isCompareHash,
  parseVariantConfig, readVariantData, SLOT_IDS,
} from "../../src/TokenScope.App/wwwroot/variant-loader.js";
import { previewUrl } from "../../src/TokenScope.App/wwwroot/preview-bar.js";
import {
  bootstrap, observations, scheme, sentinel, snapshot, wirePacket,
} from "./supplier-store.spec.mjs";

const webRoot = new URL("../../src/TokenScope.App/wwwroot/", import.meta.url);
const now = Date.parse("2026-12-13T19:00:00Z");
const tz = "Etc/UTC";
const partial = "?variant=v4&mix=hero:v2,quota:v3,anthropic:v2,google:v1&preview=0";
const slotRoots = ["ov-r1a", "ov-r1b", "ov-r2a", "ov-r2b", "anthropic-view", "google-view"];
const belowFold = ["#ov-breakdown", "#ov-compare", "#ov-models48h"].map(id => id + " [data-live]");
const turn = () => new Promise(resolve => queueMicrotask(resolve));

function browserWindow(t) {
  const original = globalThis.window;
  globalThis.window = { location: { protocol: "http:" }, setTimeout, clearTimeout };
  t.after(() => { globalThis.window = original; });
}

class Element extends EventTarget {
  dataset = {};
  attrs = new Map();
  children = [];
  nodes = new Map();
  innerHTML = "";
  setAttribute(key, value) { this.attrs.set(key, String(value)); }
  getAttribute(key) { return this.attrs.get(key) ?? null; }
  removeAttribute(key) { this.attrs.delete(key); }
  append(child) { this.children.push(child); }
  querySelector(selector) {
    const match = selector.match(/^link\[rel="stylesheet"\]\[href="(.+)"\]$/);
    if (match) return this.children.find(el => el.rel === "stylesheet" && el.getAttribute("href") === match[1]);
    return this.nodes.get(selector) ?? null;
  }
  cloneNode() {
    const result = new Element();
    for (const [key, node] of this.nodes) result.nodes.set(key, node.cloneNode());
    result.innerHTML = this.innerHTML;
    return result;
  }
}

function fakeDocument() {
  const roots = new Map([...slotRoots, "overview-dashboard", "claude-dashboard", "t3-dashboard"]
    .map(id => [id, new Element()]));
  for (const selector of belowFold) roots.get("overview-dashboard").nodes.set(selector, new Element());
  const saved = new Map();
  return {
    head: new Element(), documentElement: new Element(),
    getElementById: id => roots.get(id) ?? null,
    createElement: () => new Element(),
    defaultView: { sessionStorage: { getItem: key => saved.get(key), setItem: (key, value) => saved.set(key, value) } },
  };
}

function scenario(t) {
  let options = { at: now };
  let clock = now;
  const store = createSupplierStore({
    now: () => clock, navigationId: "variant-spec",
    fetchJson: async path => wirePacket(path, options),
  });
  t.after(() => store.dispose());
  return {
    store,
    send(path, next = {}) {
      options = { at: now, ...next };
      return store.request(path, { force: true });
    },
    setClock(at) { clock = at; },
  };
}

test("opt-in parsing preserves defaults and fills six slots from the base", () => {
  assert.deepEqual(parseVariantConfig("?preview=1&supplier=google"), { enabled: false });
  assert.deepEqual(parseVariantConfig("?variant=v5"), { enabled: false });
  assert.deepEqual(parseVariantConfig("?variant=off", "v3"), { enabled: false });
  assert.equal(parseVariantConfig("", "v3").baseVariant, "v3");
  assert.deepEqual(parseVariantConfig(partial), {
    enabled: true, baseVariant: "v4", preview: "0",
    slotVariants: { hero: "v2", usage: "v4", quota: "v3", flow: "v4", anthropic: "v2", google: "v1" },
  });
  const mix = parseVariantConfig("?mix=flow:v2,quota:v0,hero:v4:extra,__proto__:v2,flow:v3");
  assert.equal(mix.preview, "1");
  assert.equal(mix.baseVariant, "v1");
  assert.deepEqual(mix.slotVariants, { hero: "v1", usage: "v1", quota: "v1", flow: "v3", anthropic: "v1", google: "v1" });
});

test("version attributes and styles are applied once, including the base layout", () => {
  const document = fakeDocument();
  applyVariantConfig(document, { enabled: false });
  assert.equal(document.documentElement.dataset.uiVariant, undefined);
  assert.equal(document.head.children.length, 0);
  const config = parseVariantConfig("?variant=v4&mix=hero:v2,usage:v2,quota:v3,flow:v3,anthropic:v2,google:v2");
  applyVariantConfig(document, config);
  applyVariantConfig(document, config);
  assert.equal(document.documentElement.dataset.uiVariant, "v4");
  for (const [index, slot] of SLOT_IDS.entries()) {
    const attr = "data-slot-variant-" + slot;
    assert.equal(document.documentElement.getAttribute(attr), config.slotVariants[slot]);
    assert.equal(document.getElementById(slotRoots[index]).getAttribute(attr), config.slotVariants[slot]);
  }
  for (const id of ["anthropic-view", "google-view", "claude-dashboard", "t3-dashboard"]) {
    assert.equal(document.getElementById(id).getAttribute("data-variant-unified"), "true");
  }
  assert.deepEqual(document.head.children.map(el => el.getAttribute("href")).sort(),
    ["/variants/v2/variant.css?v=a55", "/variants/v3/variant.css?v=a55", "/variants/v4/variant.css?v=a55"]);
});

test("preview links replace only preview parameters and serialize six slots", () => {
  const start = "http://localhost/?supplier=google&variant=v2&mix=google:v1&preview=1#t3-limits";
  const config = parseVariantConfig(partial);
  const mixed = new URL(previewUrl(start, { variant: config.baseVariant, mix: config.slotVariants }));
  assert.deepEqual(parseVariantConfig(mixed.search).slotVariants, config.slotVariants);
  assert.equal(mixed.searchParams.get("supplier"), "google");
  assert.equal(mixed.hash, "#t3-limits");
  const version = new URL(previewUrl(start, { variant: "v3" }));
  assert.deepEqual([...version.searchParams], [["supplier", "google"], ["variant", "v3"]]);
  assert.equal(previewUrl(start), "http://localhost/?supplier=google#t3-limits");
  assert.equal(parseVariantConfig(new URL(previewUrl(start, { defaultVariant: "v4" })).search, "v4").enabled, false);
});

test("normalization keeps exact period/model values, alternatives, account boundaries and Google source identity", async t => {
  const { store, send, setClock } = scenario(t);
  t.mock.method(Date, "now", () => now);
  const [boot, latest] = [await send(bootstrap + "?tz=UTC"), await send(snapshot + "?view=overview&tz=UTC", { snapshotSeq: 2 })];
  assert.equal(boot.status, "accepted");
  assert.equal(latest.status, "accepted");
  await send(scheme, { snapshotSeq: 3 });
  await send(observations, { snapshotSeq: 4 });
  const data = readVariantData(store, "UTC");
  const { panel, schemeB, agObs } = data;
  assert.equal(panel.header.snapshotSeq, 2);
  assert.equal(panel.usage.find(row => row.period === "today").exact, 900000);
  assert.equal(panel.usage.find(row => row.period === "today").openaiEstimatedDelta, 5);
  assert.deepEqual(panel.balances.filter(row => row.provider === "openai").map(row => row.remainingTokens), [111111, 111112]);
  assert.equal(panel.balances.find(row => row.provider === "google" && row.poolKey).remainingTokens, null);
  assert.equal(panel.models.find(row => row.provider === "google").exact, sentinel.google);
  assert.deepEqual(panel.googleMeta.get(JSON.stringify(["opaque-google", "primary"])), {
    groupName: "Fixture group", poolName: "Fixture pool", windowSeconds: 18000,
  });
  assert.equal(schemeB.header.snapshotSeq, 3);
  assert.equal(schemeB.activeAccount, "school");
  assert.deepEqual(schemeB.accounts.map(row => row.exact48h), [sentinel.school, sentinel.personal]);
  assert.equal(schemeB.accounts[0].flow[0].exact, sentinel.school);
  assert.equal(schemeB.accounts[1].flow[0].exact, sentinel.personal);
  assert.equal(schemeB.accounts[1].pools[0].remainingTokens, null);
  assert.equal(agObs.header.snapshotSeq, 4);
  assert.equal(agObs.instances[0].pools[0].current.remainingPercent, 68);
  assert.equal(agObs.instances[0].pools[0].history.length, 2);
  assert.equal(agObs.flow[0].bucketSeconds, 3600);
  assert.equal(agObs.flow[0].buckets[0].exact, sentinel.google);

  setClock(now + 360000);
  const expired = readVariantData(store, "UTC");
  assert.equal(expired.panel.balances[0].remainingTokens, null);
  assert.equal(expired.schemeB.accounts[0].pools[0].remainingPercent, null);
  assert.equal(expired.agObs.pools[0].current.remainingPercent, null);
  assert.equal(expired.agObs.pools[0].withdrawalReason, "expired");
});

async function reopenNative(t, route, packet) {
  const storage = fakeDocument().defaultView.sessionStorage;
  const open = () => createSupplierStore({ storage, now: () => now, navigationId: "reopen", fetchJson: async () => packet });
  const live = open();
  assert.equal((await live.request(route)).status, "accepted");
  // Reading Claude's account summaries last moves them behind the balances in the cache.
  live.query({ poolScope: "usage" });
  live.dispose();
  const kept = open();
  t.after(() => kept.dispose());
  return readVariantData(kept, tz);
}

test("reopened Google history keeps the packet cutoff and each instance's own check time", async t => {
  const packet = wirePacket(observations, { at: now, remainingPercent: 13 });
  const [earlier] = wirePacket(observations, { at: now - 30000, remainingPercent: 60 }).instances;
  packet.instances.unshift({ ...earlier, instanceKey: "other-google" });
  const { agObs } = await reopenNative(t, observations, packet);
  assert.equal(agObs.header.persisted, true);
  assert.equal(agObs.header.asOf, packet.asOf);
  assert.equal(agObs.header.validUntil, packet.validUntil);
  assert.deepEqual(agObs.pools.map(pool => pool.current.checkedAt), packet.instances.map(i => i.pools[0].current.checkedAt));
  assert.deepEqual(agObs.pools.map(pool => pool.history.at(-1).remainingPercent), [60, 13]);
});

test("reopened Claude history keeps the packet cutoff when a balance precedes the account summaries", async t => {
  const packet = wirePacket(scheme, { at: now });
  packet.accounts[0] = wirePacket(scheme, { at: now - 30000 }).accounts[0];
  const { schemeB } = await reopenNative(t, scheme, packet);
  assert.equal(schemeB.header.asOf, packet.asOf);
  assert.deepEqual(schemeB.accounts.map(a => a.pools[0].observedAt), packet.accounts.map(a => a.pools[0].observedAt));
});

test("generation change drops prior account and observation rows; older day/reset membership does not leak", async t => {
  const { store, send } = scenario(t);
  let clock = now;
  t.mock.method(Date, "now", () => clock);
  await send(bootstrap + "?tz=UTC");
  await send(scheme, { snapshotSeq: 2 });
  await send(scheme, { snapshotSeq: 3, dropPool: true });
  let { schemeB } = readVariantData(store, "UTC");
  assert.deepEqual(schemeB.accounts.map(row => row.pools.map(pool => pool.poolKey)), [["primary"], ["primary"]]);
  await send(observations, { snapshotSeq: 4 });
  clock += 86400000;
  await send(snapshot + "?view=overview&tz=UTC", { snapshotSeq: 5, at: clock, remainingPercent: 36 });
  const { panel } = readVariantData(store, "UTC");
  assert.equal(panel.usage.filter(row => row.period === "today").length, 1);
  assert.equal(panel.balances.filter(row => row.provider === "openai").length, 2);
  assert.deepEqual(panel.balances.filter(row => row.provider === "openai").map(row => row.remainingPercent), [36, 36]);
  await send(bootstrap + "?tz=UTC", { bootId: "B2", scopeEpoch: 1, remainingPercent: 23 });
  assert.equal((await send(observations, { bootId: "B1", snapshotSeq: 99 })).status, "rejected");
  const fresh = readVariantData(store, "UTC");
  assert.equal(fresh.panel.header.bootId, "B2");
  assert.equal(fresh.panel.googleMeta.size, 0);
  assert.deepEqual(fresh.schemeB.accounts.map(row => row.pools.length), [0, 0]);
  assert.deepEqual(fresh.agObs.pools, []);
});

function harness(t, store, api, heroApi = null, kept = null) {
  const document = fakeDocument();
  if (heroApi) {
    Object.assign(document.defaultView, { location: { protocol: "http:" }, addEventListener() {},
      setTimeout, clearTimeout });
    document.addEventListener = () => {};
  }
  const calls = [], contexts = new Map(), imports = [];
  const keys = ["heroModels", "usageSummary", "quotaHistoryChart", "tokenFlowChart", "anthropicView", "googleView"];
  const syncBus = {};
  let buses = 0;
  const format = { localZone: () => tz };
  const importModule = async path => {
    imports.push(path);
    if (path === "./shared-cards-ui.js") return { renderBalanceRing() {} };
    if (path === "./shared-charts-ui.js") return { createSyncCrosshairBus() { ++buses; return syncBus; } };
    if (path === "./overview-dashboard.js") return { createOverviewView(detached) {
      return {
        render() {
          detached.dataset.ovState = "ready";
          for (const selector of belowFold) detached.querySelector(selector).innerHTML = "<table>" + selector + "</table>";
        },
        dispose() { calls.push("dispose:legacy"); },
      };
    } };
    const variant = path.split("/")[2];
    return { slots: Object.fromEntries(keys.map(key => [key, (root, ctx) => {
      assert.ok(root instanceof Element);
      assert.equal(ctx.variantId, variant);
      contexts.set(key, ctx);
      calls.push("mount:" + key);
      return {
        render(reason) { calls.push(key + ":" + reason); },
        activate() { calls.push("activate:" + key); },
        deactivate() { calls.push("deactivate:" + key); },
        refreshEstimates() { calls.push("estimates:" + key); },
        dispose() { calls.push("dispose:" + key); },
      };
    }])) };
  };
  const lastReplies = kept && createShelf({ storage: { getItem: () => JSON.stringify(kept) }, owner: () => store.fence() });
  const orchestrator = createVariantOrchestrator({ document, config: parseVariantConfig(partial),
    store, api, heroApi, lastReplies, format, accountLabels: { school: "机构", personal: "个人" }, shell: {}, importModule });
  t.after(() => { assert.equal(buses, 1); });
  const mount = async (id, rootId) => {
    const view = (await orchestrator.loadView(id))(document.getElementById(rootId));
    t.after(() => view.dispose());
    view.render("mount");
    return view;
  };
  return { document, calls, contexts, imports, syncBus, mount };
}

test("a delayed estimate repaints supplier cards without recreating their charts", async t => {
  const { store, send } = scenario(t);
  await send(bootstrap);
  let resolve;
  const h = harness(t, store, null, () => new Promise(done => { resolve = done; }));
  await h.mount("overview", "overview-dashboard");
  await h.mount("anthropic", "anthropic-view");
  await h.mount("google", "google-view");
  h.calls.length = 0;
  resolve({openai:{models:[{}]}, anthropic:{accounts:[{remainingPercent:40}]}, google:{windows:[]}});
  await new Promise(done => setImmediate(done));
  assert.deepEqual(h.calls.filter(x => x.startsWith("estimates:")), ["estimates:anthropicView", "estimates:googleView"]);
  assert.ok(!h.calls.some(x => x.endsWith("View:interaction")));
});

test("A late hero from a different scope cannot overwrite a new overview", async t => {
  const { store, send } = scenario(t);
  await send(bootstrap);
  const requests = [];
  const h = harness(t, store, null, () => new Promise(resolve => requests.push(resolve)));
  const view = await h.mount("overview", "overview-dashboard");
  const ctx = h.contexts.get("heroModels");
  assert.equal(requests.length, 1);
  const complete = remainingPercent => ({ openai: { models: [{}] },
    anthropic: { accounts: [{ remainingPercent }] }, google: { windows: [] } });
  await send(bootstrap, { scopeEpoch: 2, snapshotSeq: 2 });
  view.render("store");
  requests[0](complete(90));
  await new Promise(done => setImmediate(done));
  assert.equal(ctx.heroEstimates, null);
  assert.equal(requests.length, 2);
  requests[1](complete(20));
  await new Promise(done => setImmediate(done));
  assert.equal(ctx.heroEstimates.anthropic.accounts[0].remainingPercent, 20);
});

// The service gives its last conversion at once and reads the next one meanwhile. A glance lasts a few
// seconds, so the page must come back for that one by itself, and stop when it has it.
async function openWithEstimates(t) {
  // Before the store starts its own timers, or it could not clear them again.
  t.mock.timers.enable({ apis: ["setTimeout", "Date"], now });
  const { store, send } = scenario(t);
  await send(bootstrap);
  const answers = [];
  const h = harness(t, store, null, () => new Promise(resolve => answers.push(resolve)));
  await h.mount("overview", "overview-dashboard");
  return {
    ctx: h.contexts.get("heroModels"),
    asked: () => answers.length,
    after: milliseconds => { t.mock.timers.tick(milliseconds); return answers.length; },
    async answer(rest = {}) {
      answers.at(-1)({ openai: { models: [{}] }, anthropic: { accounts: [] }, google: { windows: [] }, ...rest });
      await new Promise(done => setImmediate(done));
    },
  };
}

test("an answer whose successor is being read is followed up within the same glance", async t => {
  const page = await openWithEstimates(t);
  assert.equal(page.asked(), 1);
  await page.answer({ refreshing: true });
  assert.equal(page.after(499), 1);
  assert.equal(page.after(1), 2, "The page kept the aged figure until the cooldown had passed.");
  await page.answer({ refreshing: true });
  assert.equal(page.after(1000), 3);
  await page.answer();
  assert.equal(page.after(60000), 3, "A settled figure was still followed up.");
});

function offerAnswer(asOf, until, rest) {
  return { asOf: new Date(asOf).toISOString(), anthropic: { accounts: ["personal", "school"].map(slot =>
    ({ slot, offer: { until: new Date(until).toISOString(), factor: 2 } })) }, ...rest };
}

test("the end of an official offer fetches the figures anew although nothing was read", async t => {
  const page = await openWithEstimates(t);
  await page.answer(offerAnswer(now, now + 3600000));
  assert.equal(page.after(3600000), 1, "It was asked before the offer had ended.");
  assert.equal(page.after(1000), 2, "The page went on with the figures of the offer.");
  await page.answer();
  assert.equal(page.after(3600000), 2);
});

test("an answer from before the end of an official offer that arrives after it is replaced, once", async t => {
  const page = await openWithEstimates(t);
  page.after(2500);
  await page.answer(offerAnswer(now, now + 1000));
  assert.equal(page.after(0), 2, "The figures of the offer stayed after its end.");
  // Whatever comes back, this end is not asked for again.
  await page.answer(offerAnswer(now, now + 1000));
  assert.equal(page.after(3600000), 2);
});

test("following up an answer does not put off the end of an official offer", async t => {
  const page = await openWithEstimates(t);
  await page.answer(offerAnswer(now, now + 1000, { refreshing: true }));
  assert.equal(page.after(500), 2);
  page.after(1000);
  // Asked before the end, answered after it.
  await page.answer(offerAnswer(now + 500, now + 1000));
  assert.equal(page.after(499), 2);
  assert.equal(page.after(1), 3, "The follow-up had cancelled the request for the end.");
  await page.answer();
  assert.equal(page.after(3600000), 3);
});

test("a service that never finishes reading is not asked forever", async t => {
  const page = await openWithEstimates(t);
  for (let i = 0; i < 12; i++) {
    const before = page.asked();
    await page.answer({ refreshing: true });
    if (page.after(60000) === before) break;
  }
  assert.equal(page.asked(), 7);
});

test("the price of a newer reading is fetched at once, and once for that reading", async t => {
  const page = await openWithEstimates(t);
  const at = seconds => new Date(now + seconds * 1000).toISOString();
  const [first, second, third, disputed] = [[-40], [-30], [-20], [-20, "conflict"]].map(([seconds, hold = null]) => async () => {
    page.ctx.figures.take([{ id: "claude.school.5h", provider: "anthropic", slot: "school", minutes: 300, source: "claude_native", left: 39,
      readAt: at(seconds), staleAt: at(900), resetsAt: at(86400), hold }], "B1/1");
    await turn();
  });
  await page.answer();
  assert.equal(page.after(4000), 1);
  await first();
  assert.equal(page.after(0), 2, "The price stayed away until the cooldown had passed.");
  await page.answer();
  await first();
  assert.equal(page.after(60000), 2, "A reading that cannot be priced was asked for again and again.");
  await second();
  assert.equal(page.after(0), 3);
  await third();
  assert.equal(page.after(0), 3, "One request at a time.");
  await page.answer();
  // An older reading that comes late does not take the place of the newer one, whose price is still open.
  await first();
  assert.equal(page.after(1999), 3, "Readings that follow each other closely must share a request.");
  assert.equal(page.after(1), 4);
  await page.answer();
  for (const reading of [third, first, disputed]) await reading();
  assert.equal(page.after(60000), 4, "Once for that reading. A dispute brings none that has a price.");
});

test("Only a pool descriptor of the very same packet can seed an official reading, live or kept from the last look", async t => {
  let sample;
  const storage = new Map();
  const start = () => createSupplierStore({ now: () => now, navigationId: "scope",
    storage: { setItem: (k,v) => storage.set(k,v), getItem: k => storage.get(k) }, fetchJson: async () => sample });
  const store = start();
  t.after(() => store.dispose());
  sample = wirePacket(bootstrap + "?tz=UTC", { at: now });
  const google = sample.views.overview.quotaHistory.find(x => x.provider === "google");
  google.pool = { groupName: "Gemini Models", windowSeconds: 604800 };
  assert.equal((await store.request(bootstrap + "?tz=UTC")).status, "accepted");
  const live = readVariantData(store, "UTC").panel.nativeQuota;
  assert.equal(live.length, 1);
  assert.equal(live[0].pool.windowSeconds, 604800);
  store.save();
  const [[name, text]] = storage;
  const kept = start();
  t.after(() => kept.dispose());
  assert.ok(readVariantData(kept, "Etc/UTC").panel.balances.length);
  assert.deepEqual(readVariantData(kept, "Etc/UTC").panel.nativeQuota, live);
  // The same rows, but the charts with their descriptors came with another packet.
  const mixed = JSON.parse(text), [packet] = mixed.packets;
  const chart = row => row.key[2].startsWith("hist:");
  mixed.packets = [{ ...packet, rows: packet.rows.filter(row => !chart(row)) },
    { ...packet, fence: { ...packet.fence, snapshotSeq: packet.fence.snapshotSeq + 1 }, rows: packet.rows.filter(chart) }];
  storage.set(name, JSON.stringify(mixed));
  const other = start();
  t.after(() => other.dispose());
  assert.ok(readVariantData(other, "Etc/UTC").panel.balances.length);
  assert.ok(readVariantData(other, "Etc/UTC").panel.history.length);
  assert.deepEqual(readVariantData(other, "Etc/UTC").panel.nativeQuota, []);
});

test("a kept conversion waits for the first packet and belongs to that run of the service and that account scope alone", async t => {
  const data = { asOf: new Date().toISOString(), openai: { models: [{}] },
    anthropic: { accounts: [{ remainingPercent: 8 }] }, google: { windows: [] } };
  for (const [bootId, scopeEpoch, expected, stored = data] of [["B1", 1, data], ["B2", 1, null], ["B1", 2, null],
    ["B1", 1, null, { ...data, google: { windows: {} } }],
    ["B1", 1, null, { ...data, anthropic: { accounts: [null] } }]]) {
    const { store, send } = scenario(t);
    const h = harness(t, store, null, () => new Promise(() => {}), { bootId, scopeEpoch, data: stored });
    const view = await h.mount("overview", "overview-dashboard");
    const ctx = h.contexts.get("heroModels");
    assert.equal(ctx.heroEstimates, null);
    await send(bootstrap);
    view.render("store");
    assert.deepEqual(ctx.heroEstimates, expected);
  }
});

test("verified model alternatives publish a single Codex percentage only if they agree", async t => {
  for (const disagree of [false, true]) {
    const sample = wirePacket(bootstrap + "?tz=UTC", { at: now });
    for (const view of [sample.views.overview, sample.views.openai]) {
      const models = view.balances.filter(b => b.provider === "openai");
      for (const m of models) m.scopeKey = "current";
      if (disagree) models[1].remainingPercent = 11;
    }
    const store = createSupplierStore({ now: () => now, fetchJson: async () => sample });
    t.after(() => store.dispose());
    assert.equal((await store.request(bootstrap + "?tz=UTC")).status, "accepted");
    const active = readVariantData(store, "UTC").panel.nativeQuota;
    assert.deepEqual(active.map(x => x.remainingPercent), disagree ? [] : [68]);
  }
});

test("first paint never sweeps unselected extended ranges, an explicit range still works", async t => {
  const { store, send } = scenario(t);
  await send(bootstrap);
  const oldWindow = globalThis.window;
  globalThis.window = { location: { protocol: "http:" }, setTimeout };
  t.after(() => { globalThis.window = oldWindow; });
  const requested = [];
  const h = harness(t, store, async path => {
    if (path.startsWith("/api/v1/quota/sampling-coverage")) return { interruptions: [] };
    requested.push(path);
    return wirePacket(path, { at: now, snapshotSeq: 3 });
  }, async () => ({ openai: { models: [{}] }, anthropic: { accounts: [{ remainingPercent: 25 }] }, google: { windows: [] } }));
  await h.mount("overview", "overview-dashboard");
  await new Promise(resolve => setTimeout(resolve, 360));
  assert.deepEqual(requested, []);
  const ctx = h.contexts.get("quotaHistoryChart");
  assert.equal(await ctx.setQuotaRange(14), true);
  assert.equal(ctx.rangeState.quotaDays, 14);
  assert.equal(requested.length, 1);
});

test("a later empty successful quote withdraws old account estimates and does not start a retry loop", async t => {
  const {store,send} = scenario(t);
  await send(bootstrap);
  let ms = now, calls = 0;
  t.mock.method(Date, "now", () => ms);
  const empty = { openai: { models: [] }, anthropic: { accounts: [] }, google: { windows: [] } };
  const h = harness(t, store, null, async () => ++calls === 1 ? {
    openai: {models: [{leftTokens:123}]}, anthropic:{accounts:[{slot:"school",remainingPercent:12}]},
    google:{windows:[]}
  } : empty);
  const view = await h.mount("overview","overview-dashboard");
  await new Promise(resolve=>setImmediate(resolve));
  const ctx = h.contexts.get("heroModels");
  assert.equal(ctx.heroEstimates.openai.models[0].leftTokens, 123);
  ms += 10000;
  view.render("store");
  await new Promise(resolve=>setImmediate(resolve));
  assert.deepEqual(ctx.heroEstimates,empty);
  ms += 2500;
  view.render("store");
  await new Promise(resolve=>setImmediate(resolve));
  assert.equal(calls,2);
});

test("a failed quote stops showing a pending result and repeated paints share the retry delay", async t => {
  const { store, send } = scenario(t);
  await send(bootstrap);
  let calls = 0;
  const h = harness(t, store, null, async () => { calls++; throw new Error("offline"); });
  const view = await h.mount("overview","overview-dashboard");
  await new Promise(resolve=>setImmediate(resolve));
  view.render("store");
  await new Promise(resolve=>setImmediate(resolve));
  assert.equal(calls,1);
  assert.equal(h.contexts.get("heroModels").heroStatus,"failed");
});

test("a valid empty Google result must not start a rapid polling loop", async t => {
  const { store, send } = scenario(t);
  await send(bootstrap);
  let calls = 0;
  const h = harness(t, store, null, async () => {
    calls++;
    return { openai: { models: [{}] }, anthropic: { accounts: [{ remainingPercent: 50 }] },
      google: { windows: [] } };
  });
  await h.mount("overview", "overview-dashboard");
  await new Promise(resolve => setTimeout(resolve, 2100));
  assert.equal(calls, 1);
});

test("mixed slots mount in their real roots, share one bus and preserve exact detail outputs", async t => {
  const { store, send } = scenario(t);
  await send(bootstrap);
  await send(scheme, { snapshotSeq: 2 });
  const { document, calls, contexts, imports, syncBus, mount } = harness(t, store, () => assert.fail("unexpected api call"));
  const [, anth, gg] = await Promise.all([mount("overview", "overview-dashboard"),
    mount("anthropic", "anthropic-view"), mount("google", "google-view")]);
  assert.equal(imports.filter(path => path === "./variants/v2/index.js").length, 1);
  assert.equal(imports.filter(path => path === "./shared-charts-ui.js").length, 1);
  assert.equal(imports.filter(path => path === "./shared-cards-ui.js").length, 1);
  assert.equal(contexts.size, 6);
  assert.ok([...contexts.values()].every(ctx => ctx.syncBus === syncBus && ctx.store === store));
  assert.equal(contexts.get("usageSummary").panel.usage[0].exact, 900000);
  assert.ok(!document.head.children.some(el => el.getAttribute("href").includes("preview-bar")));
  assert.equal(document.getElementById("overview-dashboard").dataset.ovState, "ready");
  for (const selector of belowFold) {
    assert.equal(document.getElementById("overview-dashboard").querySelector(selector).innerHTML,
      "<table>" + selector + "</table>");
  }
  // 48h models and the displayed daily curves live in bootstrap, not the
  // detailed account or observation packet. A page must refresh both.
  assert.deepEqual(anth.routes(), [scheme, bootstrap]);
  assert.deepEqual(gg.routes(), [observations, bootstrap]);
  anth.activate();
  const context = contexts.get("anthropicView");
  context.schemeB.setActiveAccount("personal");
  await turn();
  assert.equal(context.schemeB.activeAccount, "personal");
  assert.equal(store.selection("anthropic.slot"), 1);
  assert.equal(document.defaultView.sessionStorage.getItem("tokenscope-anthropic-slot-v1"), "personal");
  assert.ok(calls.includes("anthropicView:interaction"));
  gg.deactivate();
  assert.ok(calls.includes("activate:anthropicView"));
  assert.ok(calls.includes("deactivate:googleView"));
  context.setFilter("quota", "anthropic");
  await turn();
  assert.equal(context.filterState.quotaProvider, "anthropic");
  assert.equal(calls.filter(call => call === "mount:heroModels").length, 1);
  assert.equal(calls.filter(call => call === "mount:quotaHistoryChart").length, 2);
});

test("range requests abort superseded work and retain last curves on error, stale revision and old boot", async t => {
  const { store, send } = scenario(t);
  await send(bootstrap);
  const pending = [];
  const api = (path, { signal }) => new Promise((resolve, reject) => pending.push({
    path, signal, reject, answer: opts => resolve(wirePacket(path, opts)),
  }));
  const { mount, contexts } = harness(t, store, api);
  const overview = await mount("overview", "overview-dashboard");
  const ctx = contexts.get("quotaHistoryChart"), state = ctx.rangeState;
  const seeded = state.quotaData;
  assert.equal(seeded.length, 3);
  assert.equal(state.flowData.length, 3);

  const first = ctx.setQuotaRange(7);
  const second = ctx.setQuotaRange(14);
  assert.equal(state.quotaLoading, true);
  assert.strictEqual(state.quotaData, seeded);
  assert.equal(pending[0].path, "/api/v1/overview/quota-history?days=7&view=overview&tz=Etc%2FUTC");
  assert.equal(pending[0].signal.aborted, true);
  pending[1].answer({ snapshotSeq: 3, remainingPercent: 75 });
  assert.equal(await second, true);
  assert.equal(state.quotaDays, 14);
  const last = state.quotaData;
  assert.equal(last[0].points.at(-1).usedPercent, 25);
  pending[0].answer({ snapshotSeq: 4, remainingPercent: 9 });
  assert.equal(await first, false);
  assert.strictEqual(state.quotaData, last);

  const failure = ctx.setQuotaRange(30);
  pending[2].reject(new Error("offline"));
  assert.equal(await failure, false);
  assert.equal(state.quotaDays, 14);
  assert.equal(state.quotaError, "request_failed");
  assert.strictEqual(state.quotaData, last);

  const low = ctx.setQuotaRange(1);
  pending[3].answer({ snapshotSeq: 5, codex: 2, remainingPercent: 9 });
  assert.equal(await low, false);
  assert.equal(state.quotaError, "stale");
  assert.strictEqual(state.quotaData, last);

  const flow = ctx.setFlowRange("6h", "6h", 300);
  assert.equal(pending[4].path, "/api/v1/overview/token-flow?range=6h&bucketSeconds=300&view=overview&tz=Etc%2FUTC");
  pending[4].answer({ snapshotSeq: 6 });
  assert.equal(await flow, true);
  assert.equal(state.flowKey, "6h");
  assert.equal(state.flowData.find(row => row.provider === "google").bucketSeconds, 3600);
  const lastFlow = state.flowData;
  const failedFlow = ctx.setFlowRange("7d", "7d", 3600);
  pending[5].answer({ snapshotSeq: 7, refreshState: "failed" });
  assert.equal(await failedFlow, false);
  assert.equal(state.flowError, "refresh_failed");
  assert.strictEqual(state.flowData, lastFlow);

  const olderBoot = ctx.setQuotaRange(7);
  await send(bootstrap, { bootId: "B2", scopeEpoch: 2, remainingPercent: 55 });
  overview.render("store");
  assert.equal(pending[6].signal.aborted, true);
  pending[6].answer({ bootId: "B1", snapshotSeq: 99 });
  assert.equal(await olderBoot, false);
  assert.equal(state.quotaLoading, false);
  // The ranges that were chosen and their curves stay until this run of the service has answered for them.
  assert.equal(state.quotaDays, 14);
  assert.strictEqual(state.quotaData, last);
  assert.equal(state.flowKey, "6h");
  assert.strictEqual(state.flowData, lastFlow);

  // Switching from 90d to 7d with an independently cached snapshotSeq (same inputRevisions)
  // or while another route advances global snapshotSeq mid-flight must NOT trigger false "stale".
  const r90 = ctx.setQuotaRange(90);
  pending[7].answer({ bootId: "B2", scopeEpoch: 2, snapshotSeq: 12, inputRevisions: { codex: 5, claude: 5, t3: 5, ag: 5, backfill: 5 } });
  assert.equal(await r90, true);
  assert.equal(state.quotaDays, 90);
  const r7 = ctx.setQuotaRange(7);
  await send(observations, { bootId: "B2", scopeEpoch: 2, snapshotSeq: 15, inputRevisions: { codex: 5, claude: 6, t3: 5, ag: 5, backfill: 5 } });
  pending[8].answer({ bootId: "B2", scopeEpoch: 2, snapshotSeq: 11, inputRevisions: { codex: 5, claude: 5, t3: 5, ag: 5, backfill: 5 } });
  assert.equal(await r7, true);
  assert.equal(state.quotaDays, 7);
  assert.equal(state.quotaError, null);
});

test("an explicit flow request can catch up to a slow rebuild without accepting a stale or wrong-boot packet", async t => {
  const { store, send } = scenario(t);
  await send(bootstrap, { snapshotSeq: 3 });
  let calls = 0;
  const answers = [{ snapshotSeq: 1 }, { snapshotSeq: 3 }, { snapshotSeq: 2 }, { snapshotSeq: 2 }, { bootId: "old" }];
  const { mount, contexts } = harness(t, store, async path => wirePacket(path, answers[calls++]));
  await mount("overview", "overview-dashboard");
  const { setFlowRange, rangeState } = contexts.get("quotaHistoryChart");
  assert.equal(await setFlowRange("6h", "6h", 300), true);
  assert.equal(calls, 2);
  assert.equal(rangeState.flowKey, "6h");
  assert.equal(await setFlowRange("24h", "24h", 900), false);
  assert.equal(calls, 4);
  assert.equal(rangeState.flowError, "stale");
  assert.equal(await setFlowRange("7d", "7d", 3600), false);
  assert.equal(calls, 5);
  assert.equal(rangeState.flowKey, "6h");
});

test("two four-second backend waits keep the original 6h selection until its rebuild publishes", async t => {
  const { store, send } = scenario(t);
  await send(bootstrap, { snapshotSeq: 9 });
  let clock = now, calls = 0;
  t.mock.method(Date, "now", () => clock);
  const { mount, contexts } = harness(t, store, async path => {
    clock += 4000;
    return wirePacket(path, { snapshotSeq: ++calls < 3 ? 4 : 10 });
  });
  await mount("overview", "overview-dashboard");
  const { setFlowRange, rangeState } = contexts.get("quotaHistoryChart");
  assert.equal(await setFlowRange("6h", "6h", 300), true);
  assert.equal(calls, 3);
  assert.equal(rangeState.flowKey, "6h");
  assert.equal(rangeState.flowHeader.snapshotSeq, 10);
});

test("browser range cache reuses same-version ranges without requests and refetches an older cached range", async t => {
  browserWindow(t);
  t.mock.method(Date, "now", () => now);
  const { store, send } = scenario(t);
  await send(bootstrap, { snapshotSeq: 10 });
  const requested = [];
  let answer = { at: now, snapshotSeq: 10, remainingPercent: 40 };
  const h = harness(t, store, async path => {
    requested.push(path);
    return wirePacket(path, answer);
  });
  const view = await h.mount("overview", "overview-dashboard");
  const ctx = h.contexts.get("quotaHistoryChart"), state = ctx.rangeState;
  assert.equal(state.quotaHeader.inputRevisions.codex, 10);
  assert.equal(await ctx.setQuotaRange(7), true);
  assert.equal(requested.length, 1);
  assert.equal(state.quotaHeader.inputRevisions.codex, 10);
  assert.equal(state.quotaData[0].points.at(-1).usedPercent, 60);

  // Back to the seeded 1d window: an explicit same-version hit makes no request.
  assert.equal(await ctx.setQuotaRange(1), true);
  assert.equal(requested.length, 1);
  assert.equal(state.quotaHeader.inputRevisions.codex, 10);

  // Bootstrap advances to revision 11; the cached 7d packet (revision 10) is older.
  await send(bootstrap, { snapshotSeq: 11 });
  view.render("store");
  assert.equal(state.quotaHeader.inputRevisions.codex, 11);
  answer = { at: now, snapshotSeq: 11, remainingPercent: 41 };
  assert.equal(await ctx.setQuotaRange(7), true);
  assert.equal(requested.length, 2);
  assert.equal(state.quotaDays, 7);
  assert.equal(state.quotaError, null);
  assert.equal(state.quotaHeader.inputRevisions.codex, 11);
  assert.equal(state.quotaData[0].points.at(-1).usedPercent, 59);

  // Same-version ranges still switch back and forth without new requests.
  assert.equal(await ctx.setQuotaRange(1), true);
  assert.equal(await ctx.setQuotaRange(7), true);
  assert.equal(requested.length, 2);
  assert.equal(state.quotaHeader.inputRevisions.codex, 11);
});

test("browser seed keeps explicitly fetched 1d and 1h headers over an older bootstrap and over older asOf", async t => {
  browserWindow(t);
  t.mock.method(Date, "now", () => now);
  const { store, send } = scenario(t);
  await send(bootstrap, { snapshotSeq: 10 });
  const requested = [];
  const h = harness(t, store, async path => {
    requested.push(path);
    if (path.includes("/api/v1/overview/token-flow")) {
      const packet = wirePacket(path, { at: now + 5000, snapshotSeq: 12 });
      packet.tokenFlow[0].buckets[0].exact = 777777;
      return packet;
    }
    return wirePacket(path, { at: now + 5000, snapshotSeq: 12, remainingPercent: 33 });
  });
  const view = await h.mount("overview", "overview-dashboard");
  const ctx = h.contexts.get("quotaHistoryChart"), state = ctx.rangeState;

  // Explicitly reselect the already-active defaults: this fetches, not cache-hits.
  assert.equal(await ctx.setQuotaRange(1), true);
  assert.equal(await ctx.setFlowRange("1h", "1h", 60), true);
  assert.equal(requested.length, 2);
  assert.equal(state.quotaHeader.inputRevisions.codex, 12);
  assert.equal(state.quotaHeader.snapshotSeq, 12);
  assert.equal(Date.parse(state.quotaHeader.asOf), now + 5000);
  assert.equal(state.quotaData[0].points.at(-1).usedPercent, 67);
  assert.equal(state.flowHeader.inputRevisions.codex, 12);
  assert.equal(state.flowHeader.snapshotSeq, 12);
  assert.equal(Date.parse(state.flowHeader.asOf), now + 5000);
  assert.equal(state.flowData[0].buckets[0].exact, 777777);

  // Another store broadcast seeds the older bootstrap (revision 10) back in the browser.
  await send(observations, { snapshotSeq: 10 });
  view.render("store");
  assert.equal(state.quotaHeader.inputRevisions.codex, 12);
  assert.equal(state.quotaHeader.snapshotSeq, 12);
  assert.equal(Date.parse(state.quotaHeader.asOf), now + 5000);
  assert.equal(state.quotaData[0].points.at(-1).usedPercent, 67);
  assert.equal(state.flowHeader.inputRevisions.codex, 12);
  assert.equal(state.flowHeader.snapshotSeq, 12);
  assert.equal(Date.parse(state.flowHeader.asOf), now + 5000);
  assert.equal(state.flowData[0].buckets[0].exact, 777777);

  // The same revisions with an older asOf must not roll back the explicit headers either.
  await send(bootstrap, { snapshotSeq: 12 });
  view.render("store");
  assert.equal(state.quotaHeader.snapshotSeq, 12);
  assert.equal(Date.parse(state.quotaHeader.asOf), now + 5000);
  assert.equal(state.quotaData[0].points.at(-1).usedPercent, 67);
  assert.equal(state.flowHeader.snapshotSeq, 12);
  assert.equal(Date.parse(state.flowHeader.asOf), now + 5000);
  assert.equal(state.flowData[0].buckets[0].exact, 777777);

  // The seeded 1d cache also kept the explicit revision 12 copy.
  assert.equal(await ctx.setQuotaRange(7), true);
  assert.equal(await ctx.setQuotaRange(1), true);
  assert.equal(requested.length, 3);
  assert.equal(state.quotaHeader.inputRevisions.codex, 12);
  assert.equal(Date.parse(state.quotaHeader.asOf), now + 5000);
  assert.equal(state.quotaData[0].points.at(-1).usedPercent, 67);
});

test("a newer overview keeps the independent day's sequence check tied to the original answer", async t => {
  browserWindow(t);
  const { store, send } = scenario(t);
  await send(bootstrap);
  const inputs = store.fence().inputRevisions;
  const answer = { at: now + 1000, snapshotSeq: 2, inputRevisions: inputs, remainingPercent: 50 };
  const h = harness(t, store, async path => wirePacket(path, answer));
  const view = await h.mount("overview", "overview-dashboard");
  const ctx = h.contexts.get("quotaHistoryChart"), state = ctx.rangeState;
  assert.ok(await ctx.setQuotaRange(1));
  await send(bootstrap, { at: now + 2000, snapshotSeq: 3, inputRevisions: inputs });
  view.render("store");
  const latest = state.quotaData;
  assert.ok(await ctx.setQuotaRange(1), "an identical replay cannot replace the later overview");
  assert.equal(state.quotaData, latest);
  answer.remainingPercent = 68;
  assert.equal(await ctx.setQuotaRange(1), false);
  assert.equal(state.quotaError, "same_seq_mismatch");
  Object.assign(answer, { at: now, snapshotSeq: 4 });
  assert.equal(await ctx.setQuotaRange(1), false);
  assert.equal(state.quotaError, "stale");
  assert.equal(state.quotaData, latest);
});

test("expired browser cache refresh reports failures and keeps the cached range", async t => {
  browserWindow(t);
  let ms = now;
  t.mock.method(Date, "now", () => ms);
  for (const [mode, error, expectedCalls] of [["request_failed", "request_failed", 2],
    ["refresh_failed", "refresh_failed", 2], ["stale", "stale", 3]]) {
    ms = now;
    const { store, send } = scenario(t);
    await send(bootstrap, { snapshotSeq: 10 });
    const calls = [];
    const api = async path => {
      const index = calls.length;
      calls.push(path);
      if (index === 0) return wirePacket(path, { at: now, snapshotSeq: 10, remainingPercent: 40 });
      if (mode === "request_failed") throw new Error("offline");
      if (mode === "refresh_failed") return wirePacket(path, { at: now, snapshotSeq: 11, refreshState: "failed" });
      return wirePacket(path, { at: now, snapshotSeq: 9 });
    };
    const h = harness(t, store, api);
    await h.mount("overview", "overview-dashboard");
    const ctx = h.contexts.get("quotaHistoryChart"), state = ctx.rangeState;
    assert.equal(await ctx.setQuotaRange(7), true);
    assert.equal(calls.length, 1);
    assert.equal(await ctx.setQuotaRange(1), true);
    assert.equal(calls.length, 1);
    ms += 90001;
    assert.equal(await ctx.setQuotaRange(7), false);
    assert.equal(calls.length, expectedCalls);
    assert.equal(state.quotaDays, 7);
    assert.equal(state.quotaLoading, false);
    assert.equal(state.quotaError, error);
    assert.equal(state.quotaHeader.inputRevisions.codex, 10);
    assert.equal(state.quotaHeader.snapshotSeq, 10);
    assert.equal(state.quotaData[0].points.at(-1).usedPercent, 60);
  }
});

test("expired browser cache refresh keeps retrying a slow rebuild before publishing", async t => {
  browserWindow(t);
  const { store, send } = scenario(t);
  await send(bootstrap, { snapshotSeq: 10 });
  let clock = now, calls = 0;
  t.mock.method(Date, "now", () => clock);
  const packets = [
    { snapshotSeq: 10, remainingPercent: 40 },
    { snapshotSeq: 9 }, { snapshotSeq: 9 },
    { snapshotSeq: 11, remainingPercent: 52 },
  ];
  const h = harness(t, store, async path => {
    clock += 4000;
    return wirePacket(path, { at: now, ...packets[Math.min(calls++, packets.length - 1)] });
  });
  await h.mount("overview", "overview-dashboard");
  const ctx = h.contexts.get("quotaHistoryChart"), state = ctx.rangeState;
  assert.equal(await ctx.setQuotaRange(7), true);
  assert.equal(calls, 1);
  assert.equal(await ctx.setQuotaRange(1), true);
  assert.equal(calls, 1);
  clock += 90001;
  assert.equal(await ctx.setQuotaRange(7), true);
  assert.equal(calls, 4);
  assert.equal(state.quotaDays, 7);
  assert.equal(state.quotaError, null);
  assert.equal(state.quotaHeader.snapshotSeq, 11);
  assert.equal(state.quotaData[0].points.at(-1).usedPercent, 48);
});

test("independently cached ranges with the same inputs retain their own as-of clocks", async t => {
  browserWindow(t);
  t.mock.method(Date, "now", () => now);
  const { store, send } = scenario(t);
  await send(bootstrap, { snapshotSeq: 10, at: now });
  const requested = [];
  const h = harness(t, store, async path => {
    requested.push(path);
    const days = new URL(path, "http://localhost").searchParams.get("days");
    return wirePacket(path, { snapshotSeq: 10, at: days === "7" ? now + 4000 : now - 3000 });
  });
  await h.mount("overview", "overview-dashboard");
  const ctx = h.contexts.get("quotaHistoryChart"), state = ctx.rangeState;
  assert.equal(await ctx.setQuotaRange(7), true);
  assert.equal(await ctx.setQuotaRange(1), true);
  assert.equal(Date.parse(state.quotaHeader.asOf), now);
  assert.equal(await ctx.setQuotaRange(14), true);
  assert.equal(Date.parse(state.quotaHeader.asOf), now - 3000);
  assert.equal(await ctx.setQuotaRange(7), true);
  assert.equal(Date.parse(state.quotaHeader.asOf), now + 4000);
  assert.equal(requested.length, 2, "a range switch should not re-fetch identical input revisions");
});

test("browser range cache ignores unrelated header fields and never crosses boot or account scope", async t => {
  browserWindow(t);
  t.mock.method(Date, "now", () => now);
  const { store, send } = scenario(t);
  await send(bootstrap, { snapshotSeq: 10 });
  const requested = [];
  let identity = { bootId: "B1", scopeEpoch: 1, snapshotSeq: 10 };
  const h = harness(t, store, async path => {
    requested.push(path);
    return wirePacket(path, { at: now, ...identity, remainingPercent: 41 });
  });
  const view = await h.mount("overview", "overview-dashboard");
  const ctx = h.contexts.get("quotaHistoryChart"), state = ctx.rangeState;
  assert.equal(await ctx.setQuotaRange(7), true);
  assert.equal(requested.length, 1);

  // Only snapshotSeq and unrelated header fields change; revisions and asOf stay the same.
  await send(bootstrap, { at: now, snapshotSeq: 11, coverage: "partial", reasons: ["warming"],
    inputRevisions: { codex: 10, claude: 10, t3: 10, ag: 10, backfill: 10 } });
  view.render("store");
  assert.equal(state.quotaHeader.inputRevisions.codex, 10);
  assert.equal(await ctx.setQuotaRange(1), true);
  assert.equal(state.quotaHeader.inputRevisions.codex, 10);
  assert.equal(await ctx.setQuotaRange(7), true);
  assert.equal(state.quotaDays, 7);
  assert.equal(state.quotaHeader.inputRevisions.codex, 10);
  assert.equal(state.quotaData[0].points.at(-1).usedPercent, 59);
  assert.equal(requested.length, 1);

  // A new boot/account generation must never reuse the earlier cache. The range on screen is read again by itself.
  await send(bootstrap, { bootId: "B2", scopeEpoch: 1, snapshotSeq: 1 });
  const before = state.quotaData;
  identity = { bootId: "B2", scopeEpoch: 1, snapshotSeq: 1 };
  view.render("store");
  assert.equal(requested.length, 2);
  assert.strictEqual(state.quotaData, before);
  assert.equal(await ctx.setQuotaRange(7), true);
  assert.equal(requested.length, 3);
  assert.equal(state.quotaHeader.bootId, "B2");
  assert.equal(state.quotaHeader.inputRevisions.codex, 1);
});

// The grid of a flow exists before anything has been counted.
function withoutCounts(packet) {
  for (const series of packet.tokenFlow ?? Object.values(packet.views).flatMap(panel => panel.tokenFlow))
    for (const bucket of series.buckets) Object.assign(bucket, { exact: null, openaiEstimatedDelta: null, gap: "no_coverage" });
  return packet;
}

async function independentHour(t, counts, readAgain) {
  browserWindow(t);
  let clock = now, overview = wirePacket(bootstrap, { at: now, googleBucket: 60 });
  t.mock.method(Date, "now", () => clock);
  const store = createSupplierStore({ now: () => clock, navigationId: "variant-spec", fetchJson: async () => overview });
  t.after(() => store.dispose());
  const send = async () => assert.equal((await store.request(bootstrap + "?tz=UTC", { force: true })).status, "accepted");
  await send();
  const calls = [];
  const h = harness(t, store, async path => {
    calls.push(path);
    const answer = wirePacket(path, { at: clock, googleBucket: 60, bootId: overview.bootId, snapshotSeq: 2,
      inputRevisions: overview.inputRevisions });
    if (overview.bootId === "B1") answer.tokenFlow.forEach((row, i) => row.buckets.at(-1).exact = counts[i]);
    else if (answer.range === "1h") readAgain?.(answer);
    return answer;
  });
  const view = await h.mount("overview", "overview-dashboard");
  const { setFlowRange, rangeState: state } = h.contexts.get("tokenFlowChart");
  clock += 60000;
  assert.ok(await setFlowRange("1h", "1h", 60));
  assert.deepEqual(state.flowData.map(row => row.buckets.at(-1).exact), counts);
  let seq = 0;
  async function pending(elapsed, coverage, fill) {
    clock += elapsed;
    overview = wirePacket(bootstrap, { at: clock, bootId: "B2", googleBucket: 60, coverage,
      snapshotSeq: ++seq, refreshState: "refreshing", refreshPending: true });
    fill(overview);
    await send();
    for (let i = 0; i < 3; ++i) view.render("store");
    return overview;
  }
  return { state, setFlowRange, calls, pending };
}

test("a restarting overview cannot date its empty flow with the independent hour or replace that hour", async t => {
  const { state, setFlowRange, calls, pending } = await independentHour(t, [734, 0, 826]);
  const { flowHeader, flowData } = state;
  for (const coverage of ["unavailable", "partial"]) {
    await pending(5000, coverage, withoutCounts);
    assert.equal(state.flowHeader, flowHeader);
    assert.equal(state.flowData, flowData);
    assert.equal(flowHeader.asOf, flowData[0].buckets.at(-1).to);
  }
  assert.ok(await setFlowRange("6h", "6h", 300));
  assert.ok(await setFlowRange("1h", "1h", 60));
  assert.equal(calls.length, 3, "a borrowed hour cannot serve a fresh cache hit after a restart");
  assert.equal(state.flowHeader.bootId, "B2");
});

async function restartingFlow(t, elapsed, readAgain) {
  const page = await independentHour(t, [734, 211, 826], readAgain);
  const independent = structuredClone(page.state.flowData);
  const overview = await page.pending(elapsed, "partial", packet => {
    for (const panel of Object.values(packet.views)) {
      withoutCounts({ tokenFlow: panel.tokenFlow.filter(row => row.provider !== "openai") });
      panel.tokenFlow.reverse();
    }
  });
  return { ...page, independent, overview };
}

test("a partial flow after restart takes a real zero and retains each unread provider's independent hour", async t => {
  const { state, independent, overview } = await restartingFlow(t, 60000);
  assert.equal(state.flowHeader.asOf, overview.asOf);
  const current = Object.fromEntries(state.flowData.map(row => [row.provider, row.buckets.at(-1)]));
  assert.deepEqual([current.openai.exact, current.openai.to], [0, overview.asOf]);
  for (const row of independent.slice(1)) assert.deepEqual(current[row.provider], row.buckets.at(-1));
});

test("a partial flow after restart cannot make borrowed counts a fresh cache hit", async t => {
  const { state, setFlowRange, calls, overview } = await restartingFlow(t, 10000, withoutCounts);
  assert.ok(await setFlowRange("6h", "6h", 300));
  assert.ok(await setFlowRange("1h", "1h", 60));
  assert.equal(calls.length, 3, "even the old overview is less than 90 seconds old");
  assert.equal(state.flowHeader.asOf, overview.asOf);
  assert.deepEqual(state.flowData.map(row => row.buckets.at(-1).exact), [null, null, null]);
  assert.ok(await setFlowRange("6h", "6h", 300));
  assert.ok(await setFlowRange("1h", "1h", 60));
  assert.equal(calls.length, 3, "confirmed gaps are reusable");
});

test("a partial flow after restart still keeps the missing lines when the hour is read again", async t => {
  const { state, setFlowRange, independent, overview } = await restartingFlow(t, 60000, answer => {
    withoutCounts(answer);
    Object.assign(answer, { coverage: "partial", refreshState: "refreshing", refreshPending: true });
    Object.assign(answer.tokenFlow[1].buckets.at(-1), { exact: 0, gap: null });
  });
  assert.ok(await setFlowRange("1h", "1h", 60));
  const current = Object.fromEntries(state.flowData.map(row => [row.provider, row.buckets.at(-1)]));
  assert.deepEqual([current.openai.exact, current.openai.to], [0, overview.asOf]);
  assert.deepEqual([current.anthropic.exact, current.anthropic.to], [0, overview.asOf]);
  assert.deepEqual(current.google, independent[2].buckets.at(-1));
});

for (const coverage of ["unavailable", "partial"]) test("a flow without a count is no answer while the service is reading, coverage " + coverage, async t => {
  browserWindow(t);
  let clock = now, overview, answer;
  t.mock.method(Date, "now", () => clock);
  const store = createSupplierStore({ now: () => clock, navigationId: "variant-spec", fetchJson: async () => overview });
  t.after(() => store.dispose());
  const calls = [];
  const h = harness(t, store, async path => { calls.push(path); return answer(path); });
  const view = await h.mount("overview", "overview-dashboard"), { setFlowRange, rangeState: state } = h.contexts.get("quotaHistoryChart");
  const same = { inputRevisions: { codex: 5, claude: 5, t3: 5, ag: 5, backfill: 5 } };
  const receive = async packet => {
    overview = packet;
    assert.equal((await store.request(bootstrap + "?tz=UTC", { force: true })).status, "accepted");
    view.render("store");
  };
  const counted = () => state.flowData.some(series => series.buckets.some(bucket => bucket.exact != null));
  const reading = { coverage, refreshState: "refreshing", refreshPending: true };
  await receive(withoutCounts(wirePacket(bootstrap, { at: clock, snapshotSeq: 1, ...reading, ...same })));
  assert.ok(state.flowData.length && !counted());
  answer = path => wirePacket(path, { at: clock, snapshotSeq: 2, ...same });
  assert.equal(await setFlowRange("6h", "6h", 300), true);
  assert.equal(await setFlowRange("1h", "1h", 60), true);
  assert.equal(calls.length, 2, "the empty hour of the overview was taken for an answer");
  assert.ok(counted());

  // The hour stays while the service is reading the next overview, or another range.
  const flow = state.flowData, header = state.flowHeader;
  clock += 5000;
  await receive(withoutCounts(wirePacket(bootstrap, { at: clock, snapshotSeq: 3, ...reading, ...same })));
  assert.equal(state.flowData, flow);
  assert.equal(state.flowHeader, header);
  answer = path => withoutCounts(wirePacket(path, { at: clock, snapshotSeq: 4, ...reading, ...same }));
  assert.equal(await setFlowRange("24h", "24h", 900), false);
  assert.deepEqual([state.flowKey, state.flowError, state.flowData, state.flowHeader], ["1h", "refresh_pending", flow, header]);

  // Both ranges are of the same moment. Given out again, they are no younger.
  clock += 90000;
  answer = path => wirePacket(path, { at: now, snapshotSeq: 5, ...same });
  for (const [key, seconds] of [["6h", 300], ["1h", 60], ["6h", 300], ["1h", 60]]) {
    const before = calls.length;
    assert.equal(await setFlowRange(key, key, seconds), true);
    assert.equal(calls.length, before + 1, key);
    assert.equal(Date.parse(state.flowHeader.asOf), now);
  }

  // A ledger with gaps has no count for a quiet hour, not even 0. That has been read all the same, and the chart goes on.
  await receive(withoutCounts(wirePacket(bootstrap, { at: clock, snapshotSeq: 6, coverage: "partial", ...same })));
  assert.deepEqual([counted(), Date.parse(state.flowHeader.asOf)], [false, clock]);
  answer = path => withoutCounts(wirePacket(path, { at: clock, snapshotSeq: 7, coverage: "partial", ...same }));
  assert.equal(await setFlowRange("6h", "6h", 300), true);
  assert.deepEqual([counted(), Date.parse(state.flowHeader.asOf)], [false, clock]);
  const before = calls.length;
  for (const [key, seconds] of [["1h", 60], ["6h", 300]]) assert.equal(await setFlowRange(key, key, seconds), true);
  assert.equal(calls.length, before, "both have just been read");
});

async function flowPage(t) {
  browserWindow(t);
  let clock = now, bootId = "B1", seq = 0, overview, hour;
  t.mock.method(Date, "now", () => clock);
  const store = createSupplierStore({ now: () => clock, navigationId: "variant-spec", fetchJson: async () => overview });
  t.after(() => store.dispose());
  const keys = ["openai", "anthropic", "google"], calls = [];
  function packet(path, counts, mode) {
    const answer = withoutCounts(wirePacket(path, { at: clock, bootId, snapshotSeq: ++seq,
      inputRevisions: { codex: 1, claude: 1, t3: 1, ag: 1, backfill: 1 }, googleBucket: path.includes("6h") ? 300 : 60,
      coverage: counts.includes(null) ? "partial" : "complete", refreshState: mode, refreshPending: mode === "refreshing" }));
    for (const panel of answer.views ? Object.values(answer.views) : [answer]) for (const row of panel.tokenFlow) {
      const exact = counts[keys.indexOf(row.provider)];
      if (exact != null) Object.assign(row.buckets.at(-1), { exact, gap: null });
    }
    return answer;
  }
  const h = harness(t, store, async path => {
    calls.push(path.includes("6h") ? "6h" : "1h");
    return path.includes("6h") ? packet(path, [7, 8, 9], "ready") : packet(path, ...hour);
  });
  const view = await h.mount("overview", "overview-dashboard");
  const { setFlowRange, rangeState: state } = h.contexts.get("tokenFlowChart");
  const line = provider => state.flowData.find(row => row.provider === provider);
  return {
    state, calls, line,
    readings: () => keys.map(key => {
      const { exact, to } = line(key).buckets.at(-1);
      return [exact, (Date.parse(to) - now) / 1000];
    }),
    async send(seconds, counts, mode = "ready", boot = bootId) {
      if (boot !== bootId) { bootId = boot; seq = 0; }
      clock = now + seconds * 1000;
      overview = packet(bootstrap, counts, mode);
      assert.equal((await store.request(bootstrap + "?tz=UTC", { force: true })).status, "accepted");
      view.render("store");
      await turn();
    },
    async range(seconds, counts, mode = "ready") {
      clock = now + seconds * 1000;
      hour = [counts, mode];
      const key = counts ? "1h" : "6h";
      assert.ok(await setFlowRange(key, key, counts ? 60 : 300));
    },
  };
}

for (const value of [null, 211]) test("the hidden hour keeps " + (value ?? "a confirmed gap") + " and a real zero across restart", async t => {
  const page = await flowPage(t);
  await page.send(0, [10, 12, 13]);
  await page.range(60, [734, value, 0]);
  const google = page.line("google");
  await page.range(65);
  await page.send(135, [0, null, null], "refreshing", "B2");
  assert.equal(page.state.flowKey, "6h");
  assert.deepEqual(page.readings(), [[7, 135], [8, 135], [9, 135]]);
  await page.range(140, [0, null, null], "refreshing");
  assert.equal(page.state.flowKey, "1h");
  assert.deepEqual(page.calls, ["1h", "6h", "6h", "1h"]);
  assert.deepEqual(page.readings(), [[0, 140], [value, value == null ? 140 : 60], [0, 60]]);
  assert.deepEqual(page.line("google"), google);
  if (value == null) assert.ok(page.line("anthropic").buckets.every(b => b.exact === null && b.gap === "no_coverage"));
});

test("rotating partial flow readings keep each supplier's own buckets in the same boot", async t => {
  const page = await flowPage(t);
  await page.send(0, [734, 211, 0]);
  await page.send(15, [0, null, null], "refreshing");
  assert.deepEqual(page.readings(), [[0, 15], [211, 0], [0, 0]]);
  await page.send(30, [null, 0, null], "refreshing");
  assert.deepEqual(page.readings(), [[0, 15], [0, 30], [0, 0]]);
  await page.send(45, [null, null, 639], "refreshing");
  assert.deepEqual(page.readings(), [[0, 15], [0, 30], [639, 45]]);
  await page.send(60, [null, 17, null]);
  await page.send(75, [null, null, 0], "refreshing");
  assert.deepEqual(page.readings(), [[null, 75], [17, 60], [0, 75]]);
  assert.deepEqual(page.calls, []);
});

test("a failed flow rebuild cannot turn unread suppliers into confirmed gaps", async t => {
  const page = await flowPage(t);
  await page.send(0, [734, 211, 0]);
  await page.send(75, [0, null, null], "refreshing", "B2");
  await page.send(75, [0, null, null], "failed");
  assert.deepEqual(page.readings(), [[0, 75], [211, 0], [0, 0]]);
  await page.send(90, [null, null, null], "failed");
  assert.deepEqual(page.readings(), [[0, 75], [211, 0], [0, 0]]);
  assert.equal(Date.parse(page.state.flowHeader.asOf), now + 75000);
  await page.send(105, [null, null, null]);
  assert.deepEqual(page.readings(), [[null, 105], [null, 105], [null, 105]]);
});

test("a late reply older than a confirmed gap cannot revive prior values after a newer refreshing overview", async t => {
  browserWindow(t);
  let clock = now, pendingOverview, pendingHour, path;
  t.mock.method(Date, "now", () => clock);
  const store = createSupplierStore({ navigationId: "gap-floor-spec", now: () => clock,
    fetchJson: () => new Promise(resolve => { pendingOverview = resolve; }) });
  t.after(() => store.dispose());
  const h = harness(t, store, request => new Promise(resolve => { path = request; pendingHour = resolve; }));
  const view = await h.mount("overview", "overview-dashboard");
  const { rangeState: state, setFlowRange } = h.contexts.get("tokenFlowChart");
  const keys = ["openai", "anthropic", "google"];
  function make(route, sec, seq, values, mode) {
    const packet = withoutCounts(wirePacket(route, { at: now + sec * 1000, snapshotSeq: seq, googleBucket: 60,
      inputRevisions: { codex: 1, claude: 1, ag: 1, t3: 1, backfill: 1 },
      coverage: "partial", refreshState: mode, refreshPending: mode === "refreshing" }));
    for (const panel of packet.views ? Object.values(packet.views) : [packet]) for (const row of panel.tokenFlow) {
      const value = values[keys.indexOf(row.provider)];
      if (value != null) Object.assign(row.buckets.at(-1), { exact: value, gap: null });
    }
    return packet;
  }
  async function sendOverview(packet) {
    const sent = store.request(bootstrap + "?tz=UTC", { force: true });
    await turn();
    pendingOverview(structuredClone(packet));
    assert.equal((await sent).status, "accepted");
    view.render("store");
    await turn();
  }
  await sendOverview(make(bootstrap, 0, 1, [10, 12, 13], "ready"));
  clock = now + 60000;
  await sendOverview(make(bootstrap, 60, 2, [734, null, 0], "ready"));
  const req = setFlowRange("1h", "1h", 60);
  await turn();
  clock = now + 61000;
  await sendOverview(make(bootstrap, 61, 3, [0, null, null], "refreshing"));
  pendingHour(structuredClone(make(path, 50, 2, [50, 99, 50], "ready")));
  assert.equal(await req, true);
  await turn();
  assert.ok(state.flowData.find(row => row.provider === "anthropic").buckets.every(b => b.exact === null && b.gap === "no_coverage"));
  assert.equal(state.flowData.find(row => row.provider === "google").buckets.at(-1).exact, 0);
  assert.equal(state.flowData.find(row => row.provider === "openai").buckets.at(-1).exact, 0);
});

test("empty extended quota and flow ranges still respect the 45-second silent refresh throttle", async t => {
  browserWindow(t);
  let clock = now, seq = 0, overview;
  t.mock.method(Date, "now", () => clock);
  const store = createSupplierStore({ now: () => clock, navigationId: "empty-45s", fetchJson: async () => overview });
  t.after(() => store.dispose());
  const calls = [];
  const h = harness(t, store, async path => {
    calls.push(path);
    const packet = wirePacket(path, { at: clock, snapshotSeq: ++seq });
    if (packet.quotaHistory) packet.quotaHistory = packet.quotaHistory.map(line => ({ ...line, points: [] }));
    if (packet.tokenFlow) packet.tokenFlow = [];
    return packet;
  });
  const view = await h.mount("overview", "overview-dashboard");
  const ctx = h.contexts.get("quotaHistoryChart");
  async function pushOverview(deltaMs) {
    clock += deltaMs;
    overview = wirePacket(bootstrap, { at: clock, snapshotSeq: ++seq });
    assert.equal((await store.request(bootstrap + "?tz=UTC", { force: true })).status, "accepted");
    view.render("store");
    await turn();
  }
  await pushOverview(0);
  assert.equal(await ctx.setQuotaRange(7), true);
  assert.equal(await ctx.setFlowRange("6h", "6h", 300), true);
  assert.equal(calls.length, 2);

  // Live overview ticks +15s and +30s (still < 45s): neither empty extended range may bypass the 45s throttle.
  await pushOverview(15000);
  await pushOverview(15000);
  assert.equal(calls.length, 2, "empty extended ranges must not silently refetch on every overview under 45s");

  // Once >= 45s elapsed from the last empty answer, each extended range refreshes silently once.
  await pushOverview(15000);
  assert.equal(calls.length, 4);
  assert.ok(calls[2].includes("/api/v1/overview/quota-history?days=7"));
  assert.ok(calls[3].includes("/api/v1/overview/token-flow?range=6h"));

  // Next +15s after that empty silent refresh stays throttled again.
  await pushOverview(15000);
  assert.equal(calls.length, 4);
});

test("overview flow keeps fixed vendor order even when store LRU order or packet order is scrambled", async t => {
  const packet = wirePacket(bootstrap + "?tz=UTC", { at: now });
  const deepseekFlow = { ...packet.views.overview.tokenFlow[0], provider: "deepseek" };
  packet.views.overview.tokenFlow = [
    deepseekFlow,
    packet.views.overview.tokenFlow[2], // google
    packet.views.overview.tokenFlow[1], // anthropic
    packet.views.overview.tokenFlow[0], // openai
  ];
  const store = createSupplierStore({ now: () => now, navigationId: "flow-order", fetchJson: async () => packet });
  t.after(() => store.dispose());
  assert.equal((await store.request(bootstrap + "?tz=UTC")).status, "accepted");
  // Touch google flow entry via query to move it to the tail of the store's LRU map behind deepseek.
  store.query({ provider: "google", poolScope: "flow" });
  const data = readVariantData(store, "UTC");
  assert.deepEqual(data.panel.flow.map(row => row.provider), ["openai", "anthropic", "google", "deepseek"]);
});

test("new files use no native tooltip attributes and default entry retains the same three factories", async () => {
  for (const name of ["variant-loader.js", "preview-bar.js", "preview-bar.css"]) {
    assert.doesNotMatch(await readFile(new URL(name, webRoot), "utf8"), /\btitle\s*=/i);
  }
  const providers = await readFile(new URL("providers.js", webRoot), "utf8");
  assert.match(providers, /else attachDefaultViews\(\)/);
  assert.match(providers, /overview: async \(\) => .*\.createOverviewView,/);
  assert.match(providers, /anthropic: async \(\) => .*\.createAnthropicView,/);
  assert.match(providers, /google: \(\) => t3Glance\.createGoogleView,/);
  assert.match(providers, /attachGlanceView\(id, load, deps\)/);
});

test("V2 compare reveal handles link click, keyboard focus, direct hash, descendant target, refresh, and layout switch", async t => {
  for (const [hash, expected] of [
    ["#ov-compare", true], ["#ov-compare-openai", true],
    ["#ov-compare-openai-primary-gpt-6.3-astra", true], ["#ov-compare-google", true],
    ["", false], ["#", false], ["#token=fixture", false], ["#ov-r1a", false],
    ["#ov-breakdown", false], ["#ov-comparex", false],
  ]) {
    assert.equal(isCompareHash(hash), expected, hash);
  }

  class RevealNode extends EventTarget {
    constructor(doc, id = "", tag = "div") {
      super();
      this.ownerDocument = doc;
      this.id = id;
      this.tagName = tag;
      this.dataset = {};
      this.attrs = new Map();
      this.children = [];
      this.parent = null;
      this.hidden = false;
      this.innerHTML = "";
      this.scrolls = 0;
      this.focusCalls = [];
      this.rect = { top: 1200, bottom: 1800, height: 600, width: 390 };
    }
    setAttribute(name, value) {
      if (name === "id") this.id = String(value);
      else if (name.startsWith("data-")) {
        this.dataset[name.slice(5).replace(/-([a-z])/g, (_, c) => c.toUpperCase())] = String(value);
      } else this.attrs.set(name, String(value));
    }
    getAttribute(name) {
      if (name === "id") return this.id || null;
      if (name.startsWith("data-")) {
        return this.dataset[name.slice(5).replace(/-([a-z])/g, (_, c) => c.toUpperCase())] ?? null;
      }
      return this.attrs.get(name) ?? null;
    }
    hasAttribute(name) { return this.getAttribute(name) !== null; }
    removeAttribute(name) {
      if (name.startsWith("data-")) delete this.dataset[name.slice(5).replace(/-([a-z])/g, (_, c) => c.toUpperCase())];
      else this.attrs.delete(name);
    }
    set tabIndex(value) { this.setAttribute("tabindex", String(value)); }
    get tabIndex() { return Number(this.getAttribute("tabindex") ?? -1); }
    append(...nodes) {
      for (const node of nodes) { node.parent = this; this.children.push(node); }
    }
    contains(node) { return node === this || this.children.some(child => child.contains(node)); }
    matches(selector) {
      return selector.split(",").some(part => {
        const s = part.trim();
        if (s === "[hidden]") return this.hidden;
        if (s === 'a[href^="#"]') return this.tagName === "a" && (this.getAttribute("href") ?? "").startsWith("#");
        if (s === 'a[href="#ov-compare"]') return this.tagName === "a" && this.getAttribute("href") === "#ov-compare";
        if (s === 'a[href^="#ov-compare-"]') return this.tagName === "a" && (this.getAttribute("href") ?? "").startsWith("#ov-compare-");
        if (s === ".uf-window") return this.attrs.get("class") === "uf-window";
        if (s === ".ov-basis") return this.attrs.get("class") === "ov-basis";
        if (s === "section") return this.tagName === "section";
        if (s === 'section[id^="ov-compare-"]') return this.tagName === "section" && this.id.startsWith("ov-compare-");
        if (s === "#ov-compare") return this.id === "ov-compare";
        if (s === "#ov-compare-h") return this.id === "ov-compare-h";
        if (s === "h2" || s === "h3" || s === "h4") return this.tagName === s;
        const linkMatch = /^link\[rel="stylesheet"\]\[href="(.+)"\]$/.exec(s);
        if (linkMatch) return this.rel === "stylesheet" && this.getAttribute("href") === linkMatch[1];
        const idMatch = /^\[id="([^"]+)"\]$/.exec(s);
        if (idMatch) return this.id === idMatch[1];
        return false;
      });
    }
    closest(selector) { return this.matches(selector) ? this : this.parent?.closest(selector) ?? null; }
    querySelector(selector) {
      for (const child of this.children) {
        if (child.matches(selector)) return child;
        const found = child.querySelector(selector);
        if (found) return found;
      }
      return null;
    }
    querySelectorAll() { return []; }
    cloneNode() {
      const copy = new RevealNode(this.ownerDocument, this.id, this.tagName);
      for (const [k, v] of this.attrs) copy.attrs.set(k, v);
      for (const child of this.children) copy.append(child.cloneNode());
      return copy;
    }
    getClientRects() { return this.closest("[hidden]") ? [] : [this.rect]; }
    getBoundingClientRect() { return this.rect; }
    scrollIntoView(opts) { this.scrolls++; this.lastScroll = opts; }
    focus(opts) { this.ownerDocument.activeElement = this; this.focusCalls.push(opts); }
  }

  async function setup({ initialHash = "", shellHidden = false, variantQuery = "" } = {}) {
    const { store, send } = scenario(t);
    await send(bootstrap);
    const rafs = new Map();
    let nextRaf = 1;
    const win = Object.assign(new EventTarget(), {
      location: new URL("http://localhost/" + variantQuery + initialHash),
      innerHeight: 844,
      setTimeout, clearTimeout,
      sessionStorage: { getItem() { return null; }, setItem() {} },
      requestAnimationFrame(fn) { const id = nextRaf++; rafs.set(id, fn); return id; },
      cancelAnimationFrame(id) { rafs.delete(id); },
    });
    const doc = Object.assign(new EventTarget(), {
      defaultView: win, hidden: false, activeElement: null,
      head: null, documentElement: null, body: null,
      createElement: tag => new RevealNode(doc, "", tag),
      querySelector: () => null,
      getElementById(id) { return byId.get(id) ?? null; },
    });
    const byId = new Map();
    const make = (id, tag = "div", cls = "") => {
      const el = new RevealNode(doc, id, tag);
      if (cls) el.setAttribute("class", cls);
      if (id) byId.set(id, el);
      return el;
    };
    doc.head = make("", "head");
    doc.documentElement = make("", "html");
    doc.body = make("", "body");
    doc.body.dataset.providerView = "overview";
    const shell = make("app-shell", "div");
    shell.hidden = shellHidden;
    const overview = make("overview-dashboard", "main");
    const r1a = make("ov-r1a", "section");
    const r1b = make("ov-r1b", "section");
    const r2a = make("ov-r2a", "section");
    const r2b = make("ov-r2b", "section");
    const breakdown = make("ov-breakdown", "section");
    const compare = make("ov-compare", "section");
    const compareHeading = make("ov-compare-h", "h2");
    const compareLive = make("", "div");
    const models48h = make("ov-models48h", "section");
    compare.append(compareHeading, compareLive);
    for (const host of [breakdown, models48h]) host.append(make("", "div"));
    const link = make("", "a");
    link.setAttribute("href", "#ov-compare");
    r1a.append(link);
    overview.append(r1a, r1b, r2a, r2b, breakdown, compare, models48h);
    shell.append(overview);
    doc.body.append(shell);
    for (const id of ["anthropic-view", "google-view", "claude-dashboard", "t3-dashboard"]) make(id, "section");
    const liveMap = new Map([
      ["#ov-breakdown [data-live]", breakdown.children[0]],
      ["#ov-compare [data-live]", compareLive],
      ["#ov-models48h [data-live]", models48h.children[0]],
    ]);
    const origQs = overview.querySelector.bind(overview);
    overview.querySelector = sel => liveMap.get(sel) ?? origQs(sel);
    overview.cloneNode = () => {
      const detached = new RevealNode(doc, "overview-dashboard", "main");
      const clones = new Map([...liveMap.keys()].map(sel => [sel, new RevealNode(doc)]));
      detached.querySelector = sel => clones.get(sel) ?? null;
      return detached;
    };

    const config = parseVariantConfig(variantQuery, DEFAULT_PRODUCTION_CONFIG);
    const still = () => ({ dispose() {} });
    const orchestrator = createVariantOrchestrator({
      document: doc, config, store, shell: {}, api: null,
      format: { localZone: () => tz }, accountLabels: { school: "机构", personal: "个人" },
      importModule: async path => path === "./shared-cards-ui.js" ? {}
        : path === "./shared-charts-ui.js" ? { createSyncCrosshairBus: () => ({}) }
        : path === "./overview-dashboard.js" ? { createOverviewView: () => ({ render() {}, dispose() {} }) }
        : { slots: { heroModels: still, usageSummary: still, quotaHistoryChart: still, tokenFlowChart: still } },
    });
    const view = (await orchestrator.loadView("overview"))(overview);
    t.after(() => view.dispose());
    view.render("mount");
    const flushRaf = () => {
      const batch = [...rafs.values()];
      rafs.clear();
      for (const fn of batch) fn();
    };
    return { doc, win, shell, overview, r1a, link, compare, compareHeading, compareLive, view, make, byId, flushRaf };
  }

  // 1. Default v2 starts collapsed, reveals synchronously on link click, aligns & focuses on rAF, preserves summary focus on refresh, collapses on Back.
  const page = await setup();
  assert.equal(page.compare.getAttribute("data-v2-revealed"), null);
  page.link.focus();
  const clickEvent = new Event("click", { cancelable: true });
  Object.defineProperties(clickEvent, { target: { value: page.link }, button: { value: 0 } });
  page.overview.dispatchEvent(clickEvent);
  assert.equal(clickEvent.defaultPrevented, false);
  assert.equal(page.compare.getAttribute("data-v2-revealed"), "true");
  page.win.location.hash = "#ov-compare";
  page.win.dispatchEvent(new Event("hashchange"));
  page.flushRaf();
  assert.equal(page.compare.scrolls, 1);
  assert.equal(page.doc.activeElement, page.compareHeading);
  assert.equal(page.compareHeading.getAttribute("tabindex"), "-1");

  const summary = page.make("", "summary");
  page.compareLive.append(summary);
  summary.focus();
  const scrollsBefore = page.compare.scrolls;
  page.view.render("interaction", ["tables"]);
  page.flushRaf();
  assert.equal(page.compare.getAttribute("data-v2-revealed"), "true");
  assert.equal(page.compare.scrolls, scrollsBefore);
  assert.equal(page.doc.activeElement, summary);

  page.win.location.hash = "";
  page.win.dispatchEvent(new Event("hashchange"));
  assert.equal(page.compare.getAttribute("data-v2-revealed"), null);

  // 2. Direct descendant hash with initially hidden #app-shell reveals immediately and aligns once shell & target appear.
  const direct = await setup({ initialHash: "#ov-compare-openai-primary-gpt-6.3-astra", shellHidden: true });
  assert.equal(direct.compare.getAttribute("data-v2-revealed"), "true");
  direct.flushRaf();
  assert.equal(direct.compare.scrolls, 0);
  direct.shell.hidden = false;
  const oaSection = direct.make("ov-compare-openai", "section");
  const ufWin = direct.make("", "div", "uf-window");
  const anchor = direct.make("ov-compare-openai-primary-gpt-6.3-astra", "span");
  anchor.setAttribute("tabindex", "-1");
  const h4 = direct.make("", "h4");
  ufWin.append(anchor, h4);
  oaSection.append(ufWin);
  direct.compareLive.append(oaSection);
  direct.view.render("store");
  direct.flushRaf();
  assert.equal(ufWin.scrolls, 1);
  assert.equal(direct.doc.activeElement, h4);

  // 3. Switching layout clears v2 reveal outside v2 and restores it for v2 with compare hash.
  applyVariantConfig(direct.doc, parseVariantConfig("?variant=v4"));
  assert.equal(direct.compare.getAttribute("data-v2-revealed"), null);
  applyVariantConfig(direct.doc, parseVariantConfig("?variant=off", DEFAULT_PRODUCTION_CONFIG));
  assert.equal(direct.doc.documentElement.dataset.uiVariant, undefined);
  assert.equal(direct.compare.getAttribute("data-v2-revealed"), null);
  applyVariantConfig(direct.doc, parseVariantConfig("", DEFAULT_PRODUCTION_CONFIG));
  assert.equal(direct.compare.getAttribute("data-v2-revealed"), "true");
});

test("app.js preserves #ov-compare hashes while stripping token/view fragments, and providers.js switches without persisting", async () => {
  const [appSrc, providersSrc] = await Promise.all([
    readFile(new URL("app.js", webRoot), "utf8"),
    readFile(new URL("providers.js", webRoot), "utf8"),
  ]);
  const start = appSrc.indexOf("const query = new URLSearchParams(location.search);");
  const end = appSrc.indexOf("// Opening a newer instance's address", start);
  assert.ok(start >= 0 && end > start, "startup fragment block missing");
  const snippet = appSrc.slice(start, end);
  function runStartup({ search = "", hash = "", storedToken = "" }) {
    const store = new Map(storedToken ? [["tokenscope-token", storedToken]] : []);
    const replaced = [];
    runInNewContext(snippet, {
      URLSearchParams,
      location: { pathname: "/", search, hash },
      sessionStorage: { getItem: k => store.get(k) ?? null, setItem: (k, v) => store.set(k, v) },
      history: { replaceState: (_s, _t, url) => replaced.push(url) },
    });
    return { token: store.get("tokenscope-token") ?? "", replaced };
  }
  assert.deepEqual(runStartup({ search: "?case=1440", hash: "#token=fixture" }),
    { token: "fixture", replaced: ["/?case=1440"] });
  assert.deepEqual(runStartup({ search: "?case=1440", hash: "#ov-compare", storedToken: "fixture" }),
    { token: "fixture", replaced: [] });
  assert.deepEqual(runStartup({ search: "?case=1440", hash: "#ov-compare-openai-primary-gpt-6.3-astra", storedToken: "fixture" }),
    { token: "fixture", replaced: [] });
  assert.deepEqual(runStartup({ search: "?token=leak&case=1440", hash: "#ov-compare", storedToken: "fixture" }),
    { token: "fixture", replaced: ["/?case=1440#ov-compare"] });
  assert.deepEqual(runStartup({ search: "", hash: "#view=compact&token=abc" }),
    { token: "abc", replaced: ["/"] });

  assert.match(providersSrc, /if\s*\(!config\.enabled\)\s*\{\s*applyVariantConfig\(document,\s*config\);/);
  assert.match(providersSrc, /addEventListener\("hashchange",\s*\(\)\s*=>\s*\{[\s\S]*?isOverviewCompareHash\(location\.hash\)[\s\S]*?applyProvider\("overview",\s*\{\s*persist:\s*false\s*\}\)/);
});
