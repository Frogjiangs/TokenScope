// Real bootstrap store, production mix, Hero and comparison renderer. Only the DOM,
// clock and the two existing reads are supplied by the fixture.
import assert from "node:assert/strict";
import test from "node:test";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { createShelf } from "../../src/TokenScope.App/wwwroot/last-replies.js";
import { createVariantOrchestrator, DEFAULT_PRODUCTION_CONFIG, parseVariantConfig } from "../../src/TokenScope.App/wwwroot/variant-loader.js";
import { createGlanceShell } from "../../src/TokenScope.App/wwwroot/glance-shell.js";
import { createOverviewView } from "../../src/TokenScope.App/wwwroot/overview-dashboard.js";
import { renderHeroModels } from "../../src/TokenScope.App/wwwroot/variants/v4/overview-panels.js";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import { liveQuota } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import { liveMeteredQuote } from "../../src/TokenScope.App/wwwroot/openai-capacity.js";
import { createCodexFixture, createMeteredQuote, createRing } from "./helpers/capacity-harness.mjs";
import { bootstrap, wirePacket } from "./supplier-store.spec.mjs";

const now = Date.parse("2026-12-27T10:00:00Z");
const stamp = delta => new Date(now + delta).toISOString();
const scope = { bootId: "B1", scopeEpoch: 1 };
const reading = { observedAt: stamp(-60000), resetsAt: stamp(3600000), remainingPercent: 40 };
const interval = { value: 100, low90: 80, high90: 125 };
const astra = "gpt-6.3-astra", sol = "gpt-6.2-sol", opus = "claude-opus-5-6", fable = "claude-fable-5-2", neon = "gemini-4-neon";
const model = (modelId, leftTokens, confidenceTier = "T1", change = {}) => ({
  modelId, confidenceTier, priceTier: "exact_official", multiplierBeta: 1, roundUsd: interval, leftUsd: 40,
  usdPerMillion: 2, roundTokens: 50000, leftTokens, relativeHalfWidth90: 0.225, basisCode: "calibrated", ...change,
});
function pool(figureId, models, change = {}) {
  const [first, second] = figureId.split(".");
  return { figureId, slot: first === "claude" ? second : first === "openai" ? "current" : first,
    windowMinutes: figureId.endsWith(".5h") ? 300 : 10080, ...reading,
    poolConfidenceTier: "T1", poolRoundUsd: interval, sharing: "exclusive_scenarios", unavailableReason: null, models, ...change };
}
const oa5 = pool("openai.5h", [model(astra, 1101), model(sol, 1102, "T3", {
  roundUsd: { value: 65, low90: 30, high90: 135 }, basisCode: "regime_change" })]);
const oa7 = pool("openai.7d", [model(astra, 1201), model('new-<img src="x">', 1202, "T2", {
  priceTier: "family_prior", basisCode: "pool_extrapolated", usdPerMillion: 4.25 })]);
const personal = pool("claude.personal.7d", [model(opus, 2101, "T2"), model(fable, 2199)]);
const own = pool("claude.personal.7d.scoped-fable-5-2", [model(fable, 2201, "T3")], { remainingPercent: 18 });
const school = pool("claude.school.5h", [model(opus, 2301, "T1")]);
const gg5 = pool("google.gemini.5h", [model(neon, 3101, "T2")]);
const gg7 = pool("google.gemini.7d", [model("other", 3299), model(neon, 3201, "T3")]);
const other = pool("google-2.gemini.5h", [model(neon, 3301)]);
const all = [oa5, oa7, personal, own, school, gg5, gg7, other];
const providerOf = row => row.figureId.split(".")[0].split("-")[0];
function figure(row) {
  const provider = providerOf(row);
  return { id: row.figureId, provider: provider === "claude" ? "anthropic" : provider,
    slot: provider === "google" ? "gemini" : row.slot, minutes: row.windowMinutes, source: "official",
    left: row.remainingPercent, readAt: row.observedAt, resetsAt: row.resetsAt, staleAt: stamp(900000),
    account: provider === "openai" ? null : "native-" + row.slot, hold: null };
}
const legacy = () => ({
  openai: { ...reading, models: [{ modelId: astra, leftTokens: 9101, roundTokens: 50000 }], unpriced: { [sol]: "legacy-note" } },
  anthropic: { accounts: [{ ...reading, slot: "personal", windowScope: "weekly_all", models: [{ modelId: opus, leftTokens: 9201, roundTokens: 50000 }] }] },
  google: { windows: [{ ...reading, windowKind: "weekly", leftTokens: 9301, roundTokens: 50000 }] },
});
function answer(pools = all, forecastProviders = ["openai", "claude", "google"], of = scope) {
  return { ...legacy(), forecastProviders, forecasts: forecastProviders.map(provider => ({
    schemaVersion: 4, methodVersion: "unified-bayesian-v1", provider, asOf: stamp(0), ...of,
    pools: pools.filter(row => providerOf(row) === provider),
  })) };
}
const flush = () => new Promise(done => setImmediate(done));

class Node extends EventTarget {
  dataset = {};
  parts = new Map();
  rows = [];
  constructor(doc) { super(); this.ownerDocument = doc; }
  querySelector(selector) {
    if (!this.parts.has(selector)) this.parts.set(selector, new Node(this.ownerDocument));
    return this.parts.get(selector);
  }
  querySelectorAll(selector) { return selector === ".uf-model-summary[data-model-id]" ? this.rows : []; }
  cloneNode() { return new Node(this.ownerDocument); }
  set innerHTML(html) {
    this.html = html;
    this.firstChild = this.firstElementChild = {};
    this.rows = [...html.matchAll(/<article class="uf-model-summary" data-model-id="([^"]+)"[^>]*data-figure-id="([^"]+)"/g)]
      .map(([, modelId, figureId]) => Object.assign(new Node(this.ownerDocument), { dataset: { modelId, figureId } }));
  }
  get innerHTML() { return this.html ?? ""; }
  contains(el) { return [...this.parts.values()].includes(el); }
  focus() { this.ownerDocument.activeElement = this; }
  setAttribute() {}
  removeAttribute() {}
  append() {}
}
async function page(t, { pools = all, early = false, cached } = {}) {
  t.mock.timers.enable({ apis: ["Date", "setTimeout"], now });
  const slots = new Map(), requests = [], updates = [], paths = [];
  const window = Object.assign(new EventTarget(), { location: { protocol: "http:" }, setTimeout, clearTimeout });
  const doc = Object.assign(new EventTarget(), { defaultView: window, hidden: false, activeElement: null,
    head: { querySelector: () => ({}) }, body: { dataset: { providerView: "overview" } },
    getElementById(id) { if (!slots.has(id)) slots.set(id, new Node(doc)); return slots.get(id); } });
  doc.documentElement = new Node(doc);
  let packet, seq = 0, view;
  const store = createSupplierStore({ navigationId: "production-forecast", includeQuickLook: true,
    fetchJson: async path => { paths.push(path); return packet; } });
  const lastReplies = createShelf({ owner: () => store.fence(), storage: {
    getItem: key => cached && key.endsWith(":hero-estimates") ? JSON.stringify({ ...scope, data: cached }) : null } });
  const send = async (rows = pools.map(figure), of = scope) => {
    packet = { ...wirePacket(bootstrap, { at: Date.now(), ...of, snapshotSeq: ++seq }), quota: rows };
    assert.equal((await store.request(bootstrap, { force: true })).status, "accepted");
    view?.render("store");
    await flush();
  };
  if (!early) await send();
  const still = () => ({ dispose() {} });
  const app = createVariantOrchestrator({
    document: doc, store, lastReplies, shell: createGlanceShell(doc), config: parseVariantConfig("", DEFAULT_PRODUCTION_CONFIG),
    format: { localZone: () => "Etc/UTC", number: String, formatTokens: String, formatPercent: String,
      modelSeries: () => "model-1", resetLabel: value => value.slice(11, 16) },
    onForecastUpdate: conversions => updates.push(conversions),
    heroApi: (path, options) => new Promise((resolve, reject) => requests.push({ path, options, resolve, reject })),
    importModule: async path => path === "./shared-cards-ui.js" ? cards
      : path === "./shared-charts-ui.js" ? { createSyncCrosshairBus: () => ({}) }
      : path === "./overview-dashboard.js" ? { createOverviewView }
      : { slots: { heroModels: renderHeroModels, usageSummary: still, quotaHistoryChart: still, tokenFlowChart: still } },
  });
  const root = doc.getElementById("overview-dashboard");
  view = (await app.loadView("overview"))(root);
  t.after(() => { liveQuota.current = null; view.dispose(); store.dispose(); });
  view.render("mount");
  await flush();
  const compare = root.querySelector("#ov-compare [data-live]");
  const hero = () => doc.getElementById("ov-r1a").innerHTML;
  return {
    app, requests, paths, send, store, compare, doc, hero, updates, lastReplies,
    column: name => hero().split('<section class="v4-col" data-brand="' + name + '"')[1].split("</section>")[0],
    async resolve(data, i = requests.length - 1) { requests[i].resolve(data); await flush(); },
    async fail(status) { requests.at(-1).reject(Object.assign(new Error("failed"), { status })); await flush(); },
    async tick(ms) { t.mock.timers.tick(ms); await flush(); },
    async refresh() { window.dispatchEvent(new Event("focus")); await flush(); },
    live(value) { liveQuota.current = value; window.dispatchEvent(new Event("tokenscope:quota-reading")); },
  };
}

test("one Hero read populates all four production columns and every model/window in the comparison", async t => {
  const h = await page(t);
  await h.resolve(answer());
  assert.deepEqual(h.paths.map(path => path.split("?")[0]), [bootstrap]);
  assert.deepEqual(h.requests.map(r => [r.path, r.options]), [["/api/v1/overview/hero-estimates", { cache: "no-store" }]]);
  assert.equal(h.updates.at(-1), h.app.conversions);
  assert.ok(h.app.conversions.unifiedEnabled("anthropic"));
  assert.equal(h.app.conversions.unified(h.store.figures.get(gg5.figureId)).modelsById.get(neon).leftTokens, 3101);
  assert.equal(h.hero().match(/<section class="v4-col"/g).length, 4);
  assert.ok(h.hero().includes('href="#ov-compare"'));
  assert.match(h.column("openai"), /本轮实测[\s\S]*1101[\s\S]*正在校准[\s\S]*1102/);
  assert.match(h.column("openai"), /\$100[^]*\$65/);
  assert.match(h.column("anthropic"), /按共享额度推算[\s\S]*2101[\s\S]*机构[\s\S]*本轮实测[\s\S]*2301[\s\S]*正在校准[\s\S]*2201/);
  assert.match(h.column("google"), /正在校准[\s\S]*3201[\s\S]*按共享额度推算[\s\S]*3101/);
  assert.match(h.column("deepseek"), /今天用了/);
  assert.ok(!/1201|2199|3299|3301|9101|9201|9301|legacy-note|折合 30 天/.test(h.hero()));
  const html = h.compare.innerHTML;
  for (const row of all) {
    assert.ok(html.includes('data-figure-id="' + row.figureId + '"'), row.figureId);
    for (const m of row.models) assert.ok(html.includes('data-value="' + m.leftTokens + '"'), m.modelId);
  }
  for (const label of ["整轮折合 API 价（90% 可能的范围）", "$65（$30–$135）", "50,000 Token", "剩余折合 API 价", "同系列标价",
    "$4.25", "额度标准可能变了，正在重新校准", "按共享额度和 API 标价推算", "估算截止 10:00", "各行不能相加", "额度不能相加",
    "实例 2", "new-&lt;img src=&quot;x&quot;&gt;", "<summary"]) assert.ok(html.includes(label), label);
  assert.ok(!/<img |9101|9201|9301/.test(html));
});

test("no fence yet: a fast prefetched Hero waits for bootstrap and does not add another read", async t => {
  const h = await page(t, { early: true });
  await h.resolve(answer());
  assert.equal(h.app.conversions.unified(figure(oa5)), null);
  await h.send();
  await h.tick(3000);
  assert.equal(h.requests.length, 1);
  assert.ok(h.hero().includes("1101") && h.compare.innerHTML.includes("1101"));
});

test("bootstrap catching up during the first Hero read does not request the same estimates twice", async t => {
  const h = await page(t, { early: true });
  await h.send();
  await h.resolve(answer());
  await h.tick(3000);
  assert.equal(h.requests.length, 1);
  assert.ok(h.hero().includes("1101") && h.compare.innerHTML.includes("1101"));
});

test("individual model withdrawals and T4 respect other models in the same pool", async t => {
  const h = await page(t);
  await h.resolve(answer());
  await h.refresh();
  const t4 = { ...oa5, models: [model(astra, 1199, "T4")] };
  await h.resolve(answer([t4, { ...own, models: [model("model-2", 2299)] }, personal, school, gg5]));
  assert.ok(h.column("openai").includes("只有官方读数"));
  assert.ok(!/1101|1102|1199|9101/.test(h.column("openai")));
  assert.ok(!/2199|2201|2299/.test(h.column("anthropic")));
  assert.ok(h.column("anthropic").includes("2101") && h.column("anthropic").includes("2301"));
  assert.ok(!/1101|1102|1199|9101/.test(h.compare.innerHTML));
  assert.ok(h.compare.innerHTML.includes("2299"));
});

test("bad estimates never enter the shelf and a conflicting wire epoch clears a retained quote", async t => {
  const h = await page(t);
  await h.resolve(answer());
  await h.refresh();
  const invalid = answer([{ ...oa5, models: [model("malformed", -1)] }, gg5]);
  await h.resolve(invalid);
  assert.ok(h.column("openai").includes("上次估算") && h.column("openai").includes("1101"));
  assert.ok(!JSON.stringify(h.lastReplies.take("hero-estimates")).includes("malformed"));
  assert.ok(h.column("google").includes("3101") && !h.column("google").includes("3201"));
  await h.tick(2500);
  await h.resolve(answer(all, ["openai"], { ...scope, scopeEpoch: 2 }));
  assert.ok(!/1101|1102|9101/.test(h.column("openai")));
});

test("cached and partial rollouts use only enabled columns, rollback restores the original quotes", async t => {
  const h = await page(t, { cached: answer(all, ["openai"]) });
  assert.ok(h.column("openai").includes("1101"));
  assert.ok(h.column("anthropic").includes("9201") && h.column("google").includes("9301"));
  await h.resolve(answer(all, ["claude"]));
  assert.ok(h.column("openai").includes("9101") && h.column("anthropic").includes("2101"));
  assert.ok(!h.column("openai").includes("1101"));
  await h.refresh();
  await h.resolve(legacy());
  assert.ok(h.hero().includes("9101") && h.hero().includes("9201") && h.hero().includes("9301"));
  assert.ok(!/uf-model-summary|本轮实测/.test(h.compare.innerHTML));
  assert.equal(h.app.conversions.unifiedEnabled("claude"), false);
});

test("a verified live metered preview cannot fill a missing enabled model or a T4", async t => {
  const h = await page(t, { pools: [oa7] });
  const preview = createCodexFixture({ ...reading, windowMinutes: 10080, usedPercent: 60 });
  preview.capacity.models[0].metered = createMeteredQuote({ remainingPercent: 40, remainingTokens: 557200000 });
  const live = { ...createRing(preview.window), preview };
  assert.equal(liveMeteredQuote(live).models[0].leftTokens, 557200000);
  await h.resolve(answer([oa7], ["openai"]));
  h.live(live);
  assert.ok(!/557200000|legacy-note/.test(h.column("openai")));
  assert.ok(h.column("openai").includes("1201"));
  await h.refresh();
  const t4 = { ...oa7, poolConfidenceTier: "T4", unavailableReason: "insufficient_initial_evidence", poolRoundUsd: null, models: [] };
  await h.resolve(answer([t4], ["openai"]));
  assert.ok(!/1201|557200000|9101|换算中/.test(h.column("openai")));
  assert.ok(h.column("openai").includes("只有官方读数") && h.compare.innerHTML.includes("数据还不够，稍后换算"));
  await h.tick(3000);
  assert.equal(h.requests.length, 2);
});

test("zero, official-only, pool interval, missing Neon, then explicit withdrawals never revive earlier prices", async t => {
  const zero = { ...oa5, remainingPercent: 0, models: [model(astra, 0, "T2", { leftUsd: 0 })] };
  const only = { ...gg7, models: gg7.models.slice(0, 1) };
  const bare = { ...gg5, models: [] };
  const t4 = { ...personal, poolConfidenceTier: "T4", poolRoundUsd: null, models: [], unavailableReason: "no_verified_readings",
    observedAt: null, remainingPercent: null, resetsAt: null };
  const h = await page(t, { pools: [zero, gg5, gg7, personal, own, school] });
  await h.resolve(answer([zero, bare, only, t4, own, school]));
  assert.ok(h.column("openai").includes("已用完") && h.column("openai").includes('aria-label="0 Token"'));
  assert.ok(h.column("anthropic").includes("机构") && h.column("anthropic").includes("只有官方读数"));
  assert.ok(h.column("google").includes("官方剩余 40%") && !/3299|9301/.test(h.column("google")));
  assert.ok(h.compare.innerHTML.includes("uf-pool-only") && h.compare.innerHTML.includes("$100（$80–$125）"));
  await h.refresh();
  await h.resolve(answer([]));
  assert.ok(!/换算中|只有官方读数|2201|2301|9301/.test(h.hero()));
  assert.ok(!h.compare.innerHTML.includes("uf-model-summary"));
  await h.tick(4000);
  assert.equal(h.requests.length, 2);
});

test("one failed provider holds its marked last conversion and retries, while the others withdraw or update", async t => {
  const h = await page(t);
  await h.resolve(answer());
  const row = h.compare.rows.find(row => row.dataset.modelId === astra);
  row.querySelector("details").open = true;
  row.querySelector("summary").focus();
  await h.refresh();
  const next = answer([school, { ...gg5, models: [model(neon, 4101)] }]);
  next.forecasts.shift();
  await h.resolve(next);
  assert.ok(/上次估算\n09:59 按 40%/.test(h.column("openai")) && h.column("openai").includes("1101"));
  assert.ok(h.column("google").includes("4101") && !h.column("google").includes("上次估算"));
  assert.ok(!h.column("anthropic").includes("2201"));
  assert.ok(h.compare.innerHTML.includes("上次预估") && h.compare.innerHTML.includes("4101"));
  const retained = h.compare.rows.find(r => r.dataset.modelId === astra);
  assert.equal(retained.querySelector("details").open, true);
  assert.ok(h.doc.activeElement === retained.querySelector("summary"));
  await h.tick(2499);
  assert.equal(h.requests.length, 2);
  await h.tick(1);
  assert.equal(h.requests.length, 3);
  await h.resolve(answer([]));
  assert.ok(!/上次估算|1101|4101/.test(h.hero()));
});

test("saved round prices follow live readings while the fit keeps its original time", async t => {
  const row = { ...personal, calculatedAt: stamp(-600000) };
  const h = await page(t, { pools: [row] });
  await h.resolve(answer([row], ["claude"]));
  assert.match(h.hero(), /09:50 估算/);
  assert.match(h.compare.innerHTML, /估算截止 09:50/);
  const latest = { ...figure(row), left: 30, readAt: stamp(-30000) };
  await h.send([latest]);
  assert.ok(h.hero().includes("15000") && h.hero().includes("09:50 估算"));
  assert.match(h.compare.innerHTML, /data-value="15000"/);
  const quote = h.app.conversions.unified(h.store.figures.get(row.figureId));
  assert.equal(quote.modelsById.get(opus).leftUsd, 30);
  assert.equal(quote.modelsById.get(opus).roundTokens, 50000);
  // An older hero response can arrive after the newer quota packet.
  await h.refresh();
  await h.resolve(answer([row], ["claude"]));
  assert.equal(h.app.conversions.unified(h.store.figures.get(row.figureId)).modelsById.get(opus).leftTokens, 15000);
  await h.send([{ ...latest, readAt: stamp(-15000), left: 0 }]);
  assert.equal(h.app.conversions.unified(h.store.figures.get(row.figureId)).modelsById.get(opus).leftTokens, 0);
  await h.send([{ ...latest, readAt: stamp(-10000), left: 75, account: "other" }]);
  assert.equal(h.app.conversions.unified(h.store.figures.get(row.figureId)), null);
});

test("an estimate that outlives a failed refresh keeps the time when it was made beside that of its reading", async t => {
  const row = { ...personal, calculatedAt: stamp(-600000) }, h = await page(t, { pools: [row] });
  await h.resolve(answer([row], ["claude"]));
  await h.refresh();
  await h.fail(503);
  assert.match(h.hero(), /09:50 估算\n按 09:59 的 40%/);
  assert.doesNotMatch(h.hero(), /上次估算/);
});

test("pending and failed refreshes keep a proven basis, never a refill, zero, changed account or 409", async t => {
  const h = await page(t, { pools: [personal] });
  await h.resolve(answer([personal], ["claude"]));
  const later = { ...figure(personal), left: 30, readAt: stamp(-30000) };
  await h.send([later]);
  assert.ok(h.hero().includes("上次估算\n09:59 按 40%") && h.hero().includes("2101"));
  assert.ok(h.compare.innerHTML.includes("官方剩余 30%") && h.compare.innerHTML.includes("上次预估"));
  await h.tick(2000);
  await h.fail(503);
  assert.ok(h.hero().includes("上次估算\n09:59 按 40%") && h.hero().includes("2101"));
  const c = h.app.conversions;
  for (const change of [{ left: 0 }, { left: 90 }, { account: "other" }, { state: "conflict" }, { state: "reset" },
    { hold: "unconfirmed" }, { minutes: 300 }, { resetsAt: stamp(7200000) }])
    assert.equal(c.unified({ ...later, state: "current", ...change }), null, JSON.stringify(change));
  await h.tick(2500);
  await h.fail(409);
  assert.ok(!h.hero().includes("2101") && !h.compare.innerHTML.includes("2101"));
  assert.equal(h.lastReplies.take("hero-estimates"), null);
});

test("same-time account changes, scope changes, late answers and restarts cannot reuse the prior estimate", async t => {
  const h = await page(t, { pools: [personal] });
  await h.resolve(answer([personal], ["claude"]));
  await h.refresh();
  await h.send([{ ...figure(personal), account: "new" }]);
  assert.ok(!h.hero().includes("2101"));
  await h.resolve(answer([personal], ["claude"]));
  assert.ok(!h.hero().includes("2101"));
  await h.refresh();
  const newer = { ...scope, scopeEpoch: 2 };
  await h.send([figure(personal)], newer);
  await h.resolve(answer([personal], ["claude"]), 2);
  assert.equal(h.requests.length, 4);
  assert.ok(!h.hero().includes("2101"));
  await h.resolve(answer([personal], ["claude"], newer));
  assert.ok(h.hero().includes("2101"));
  await h.send([figure(personal)], { bootId: "B2", scopeEpoch: 2 });
  assert.ok(!h.hero().includes("2101"));
  await h.resolve(answer([personal], ["claude"], newer));
  assert.ok(!h.hero().includes("2101") && !h.hero().includes("9201"));
});

test("production matching rejects inconsistent provider, instance, slot, window, and reading", async t => {
  const h = await page(t, { pools: [gg5, other] });
  const c = h.app.conversions;
  const google2 = h.store.figures.get(other.figureId);
  const data = answer([other], ["google"]);
  data.forecasts[0].pools[0] = { ...other, slot: "google" };
  await h.resolve(data);
  assert.equal(c.unified(google2), null);
  assert.ok(c.unifiedFailed("google"));
  for (const row of [{ ...other, windowMinutes: 10080 }, { ...other, slot: "school" }, { ...other, figureId: "openai.5h" }]) {
    await h.refresh();
    await h.resolve({ ...data, forecasts: [{ ...data.forecasts[0], pools: [row] }] });
    assert.equal(c.unified(google2), null);
  }
  await h.refresh();
  await h.resolve(answer([other], ["google"]));
  assert.ok(c.unified(google2));
  for (const change of [{ provider: "openai" }, { slot: "other" }, { minutes: 10080 }, { left: 42 }, { readAt: stamp(-59000) },
    { resetsAt: null }, { resetsAt: stamp(3720001) }]) assert.equal(c.unified({ ...google2, ...change }), null);
  assert.ok(c.unified({ ...google2, resetsAt: stamp(3720000) }));
  assert.equal(c.unified(h.store.figures.get(gg5.figureId)), null);
  assert.ok(!h.column("google").includes("3301") && h.compare.innerHTML.includes("3301"));
});
