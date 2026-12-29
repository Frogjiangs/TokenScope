// Every packet repeats nearly all of the packet before it. What did not change is not stored, computed
// or drawn again, what nobody sees is not drawn at all, and what did change is never missed.
import assert from "node:assert/strict";
import { test } from "node:test";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import { createGlanceShell } from "../../src/TokenScope.App/wwwroot/glance-shell.js";
import { createOverviewView } from "../../src/TokenScope.App/wwwroot/overview-dashboard.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import * as loader from "../../src/TokenScope.App/wwwroot/variant-loader.js";
import { renderHeroModels } from "../../src/TokenScope.App/wwwroot/variants/v4/overview-panels.js";
import { renderUsageSummary } from "../../src/TokenScope.App/wwwroot/variants/v2/overview-panels.js";
import { bootstrap, wirePacket } from "./supplier-store.spec.mjs";

const at = Date.parse("2026-12-13T19:00:00Z");
const path = bootstrap + "?tz=UTC";
const flush = () => new Promise(done => setImmediate(done));
// The helper has its own file, so that an older version of the page fails only its own case.
const { paintSlot } = await import("../../src/TokenScope.App/wwwroot/paint-slot.js").catch(() => ({}));

// A page element that has whatever part is asked for and counts how often its markup is written or read.
class Node extends EventTarget {
  dataset = {};
  attrs = new Map();
  parts = new Map();
  writes = [];
  reads = 0;
  textContent = "";
  ownerDocument = { activeElement: null };
  classList = { toggle() {} };
  #html = "";
  #child = null;
  get innerHTML() { this.reads++; return this.#html; }
  set innerHTML(html) { this.#html = html; this.#child = html ? {} : null; this.writes.push(html); }
  get firstChild() { return this.#child; }
  get firstElementChild() { return this.#child; }
  querySelector(selector) {
    if (selector === ".v4-ds-open") return null;
    if (!this.parts.has(selector)) this.parts.set(selector, new Node());
    return this.parts.get(selector);
  }
  querySelectorAll() { return []; }
  cloneNode() { return this.copy ??= new Node(); }
  getBoundingClientRect() { return { width: 600, height: 152, left: 0, top: 0 }; }
  contains() { return false; }
  closest() { return null; }
  getAttribute(key) { return this.attrs.get(key) ?? null; }
  setAttribute(key, value) { this.attrs.set(key, value); }
  removeAttribute(key) { this.attrs.delete(key); }
  toggleAttribute() {}
  insertAdjacentHTML() {}
  append() {}
  focus() {}
}

function storeWith(t) {
  let packet, clock = at;
  const store = createSupplierStore({ navigationId: "unchanged", now: () => clock,
    fetchJson: async () => structuredClone(packet), schedule: { timeout: () => 0, cancel() {} } });
  t.after(() => store.dispose());
  return {
    store,
    clock(value) { clock = value; },
    async send(options = {}, change = () => {}) {
      packet = wirePacket(path, { at, ...options });
      change(packet);
      assert.equal((await store.request(path, { force: true })).status, "accepted");
      await flush();
    },
    values: () => new Map(store.query({}).map(entry => [entry.key.id, entry.value])),
  };
}

test("an equal value keeps its identity and size in the next packet; a changed one is replaced", async t => {
  const { store, send, values } = storeWith(t);
  await send();
  const before = values();
  assert.ok(before.size > 20);
  await send({ snapshotSeq: 2 });
  assert.equal(store.header(bootstrap).snapshotSeq, 2);
  for (const [id, value] of values()) assert.equal(value, before.get(id), id);
  await send({ snapshotSeq: 3 }, packet => { packet.views.overview.usage[0].exact++; });
  const changed = [...values()].filter(([id, value]) => value !== before.get(id));
  assert.equal(changed.length, 1);
  assert.equal(changed[0][1].exact, 900001);
  // The budget counts the same bytes as a store that has only ever seen the last packet.
  const fresh = storeWith(t);
  await fresh.send({ snapshotSeq: 3 }, packet => { packet.views.overview.usage[0].exact++; });
  assert.deepEqual([store.stats().entries, store.stats().bytes], [fresh.store.stats().entries, fresh.store.stats().bytes]);
});

test("the store version stands still only while every reading does", async t => {
  const { store, send, clock } = storeWith(t);
  await send();
  const first = store.version();
  assert.equal(store.version(), first);
  await send({ snapshotSeq: 2 });
  const second = store.version();
  assert.notEqual(second, first);
  clock(at + 5 * 60000); // the readings expire now, whether or not a timer has run
  assert.notEqual(store.version(), second);
});

test("equal markup keeps its nodes; other markup and foreign changes are painted", () => {
  const slot = new Node();
  assert.equal(paintSlot(slot, "<p>a</p>"), true);
  const { firstChild } = slot;
  assert.equal(paintSlot(slot, "<p>a</p>"), false);
  assert.equal(slot.firstChild, firstChild);
  assert.equal(paintSlot(slot, "<p>b</p>"), true);
  slot.innerHTML = "<p>somebody else</p>";
  assert.equal(paintSlot(slot, "<p>b</p>"), true);
  assert.equal(slot.writes.at(-1), "<p>b</p>");
});

async function overview(t) {
  const feed = storeWith(t);
  const slots = new Map();
  const document = Object.assign(new EventTarget(), {
    hidden: false, body: { dataset: { providerView: "overview" } }, head: { querySelector: () => ({}) },
    documentElement: new Node(), defaultView: { sessionStorage: { getItem() {}, setItem() {} } },
    getElementById(id) { if (!slots.has(id)) slots.set(id, new Node()); return slots.get(id); },
  });
  const seen = { contexts: {}, details: null, tables: 0, asked: 0, page: [] };
  const still = name => (_slot, ctx) => { (seen.contexts[name] ??= []).push(ctx); return { dispose() {} }; };
  const orchestrator = loader.createVariantOrchestrator({ document, store: feed.store, shell: {}, api: null,
    heroApi: async () => { seen.asked++; return { openai: { models: [] }, anthropic: { accounts: [] }, google: { windows: [] } }; },
    config: loader.parseVariantConfig("?variant=v2&mix=hero:v4,quota:v3,flow:v3&preview=0"),
    accountLabels: { school: "机构", personal: "个人" },
    format: { localZone: () => "Etc/UTC", number: String, formatTokens: String, modelSeries: () => "model-1", windowLabel: () => "7 天" },
    importModule: async name => name === "./shared-cards-ui.js" ? cards
      : name === "./shared-charts-ui.js" ? { createSyncCrosshairBus: () => ({}) }
      : name === "./overview-dashboard.js" ? { createOverviewView(root, deps) {
          seen.details = deps;
          seen.root = root;
          return { render() {
            const text = "<table>" + seen.tables + "</table>";
            for (const id of ["ov-breakdown", "ov-compare", "ov-models48h"]) {
              const table = root.querySelector("#" + id + " [data-live]");
              if (table.writes.at(-1) !== text) table.innerHTML = text;
            }
          }, dispose() {} };
        } }
      : { slots: { heroModels: renderHeroModels, usageSummary: renderUsageSummary,
          quotaHistoryChart: still("quota"), tokenFlowChart: still("flow"),
          anthropicView: () => ({ render: reason => seen.page.push(reason), refreshEstimates: () => seen.page.push("estimates"), dispose() {} }) } } });
  await feed.send();
  const view = (await orchestrator.loadView("overview"))(document.getElementById("overview-dashboard"));
  t.after(() => view.dispose());
  let now = at;
  t.mock.method(Date, "now", () => now);
  view.render("mount");
  await flush(); // the first conversions
  return { ...feed, seen, view, orchestrator, slot: id => document.getElementById(id), later(ms) { now += ms; },
    show(id) { document.body.dataset.providerView = id; } };
}

test("a packet without a visible change leaves the quota and usage cards alone", async t => {
  const page = await overview(t);
  const hero = page.slot("ov-r1a"), usage = page.slot("ov-r1b");
  const drawn = [hero.writes.length, usage.writes.length];
  assert.ok(drawn.every(n => n > 0));
  for (let seq = 2; seq < 5; seq++) {
    await page.send({ snapshotSeq: seq });
    page.view.render("store");
  }
  assert.deepEqual([hero.writes.length, usage.writes.length], drawn);
  await page.send({ snapshotSeq: 9 }, packet => { packet.views.overview.usage[0].exact++; });
  page.view.render("store");
  assert.equal(usage.writes.length, drawn[1] + 1);
});

test("a chart is gone through once per reading, range and filter", async t => {
  const page = await overview(t);
  const { quota, flow } = page.seen.contexts;
  const drawn = () => [quota.length, flow.length];
  const [{ panel }] = quota;
  assert.deepEqual(drawn(), [1, 1]);
  page.view.render("store");
  page.view.render("interaction", ["quota", "flow"]);
  assert.deepEqual(drawn(), [1, 1], "the later notices of the same packet have nothing to add");
  quota[0].setFilter("quota", "google");
  await flush();
  assert.deepEqual(drawn(), [2, 1]);
  assert.equal(quota[0].panel, panel, "the filter needs no new reading");
  await page.send({ snapshotSeq: 2 });
  page.view.render("store");
  assert.deepEqual(drawn(), [3, 2]);
  assert.notEqual(quota[0].panel, panel);
  // The chart has already replaced its status by "reading". It gets it back even if the range stays as it was.
  await quota[0].setQuotaRange(0);
  page.view.render("interaction", ["quota", "flow"]);
  assert.deepEqual(drawn(), [4, 2]);
});

test("the older overview behind the exact tables draws no charts, and its unchanged tables are not copied again", async t => {
  const page = await overview(t);
  assert.equal(page.seen.details.charts, false);
  const source = page.seen.root.querySelector("#ov-compare [data-live]");
  const target = page.slot("overview-dashboard").querySelector("#ov-compare [data-live]");
  assert.equal(target.writes.at(-1), "<table>0</table>");
  const reads = source.reads;
  page.view.render("store");
  assert.equal(source.reads, reads);
  page.seen.tables = 1;
  page.view.render("store");
  assert.equal(target.writes.at(-1), "<table>1</table>");
});

test("without charts the older overview still fills its tables", async t => {
  const feed = storeWith(t);
  await feed.send();
  const root = new Node();
  const view = createOverviewView(root, { store: feed.store, shell: createGlanceShell({ activeElement: null }), charts: false, accountLabels: {},
    format: { formatTokens: String, formatPercent: String, resetLabel: String, modelSeries: () => "model-1", number: String,
      localZone: () => "Etc/UTC", windowLabel: () => "7 天" } });
  t.after(() => view.dispose());
  view.render();
  assert.match(root.querySelector("#ov-models48h [data-live]").writes.at(-1), /gpt-6\.3-astra/);
  for (const id of ["#ov-r2a", "#ov-r2b"]) assert.deepEqual(root.querySelector(id).querySelector(".glance-plot").writes, []);
});

test("a page that nobody sees is not drawn by packets, ranges or conversions, but its conversions stay current", async t => {
  const page = await overview(t);
  const { seen, view } = page, usage = page.slot("ov-r1b"), { quota } = seen.contexts;
  const anthropic = (await page.orchestrator.loadView("anthropic"))(page.slot("anthropic-view"));
  t.after(() => anthropic.dispose());
  anthropic.render("mount");
  await page.send({ snapshotSeq: 2 });
  anthropic.render("store");
  quota.at(-1).setFilter("quota", "google");
  await flush();
  assert.deepEqual(seen.page, []);
  // The other way round: the page is opened, and packets go on arriving for the overview behind it.
  anthropic.render("switch");
  page.show("anthropic");
  assert.deepEqual(seen.page, ["switch"]);
  const drawn = [usage.writes.length, quota.length], { asked } = seen;
  page.later(9000);
  await page.send({ snapshotSeq: 3 }, packet => { packet.views.overview.usage[0].exact++; });
  view.render("store");
  await flush();
  assert.deepEqual([usage.writes.length, quota.length], drawn);
  assert.equal(seen.asked, asked + 1, "The conversions of the hidden overview grew old.");
  assert.deepEqual(seen.page, ["switch", "estimates"]);
  view.render("switch");
  page.show("overview");
  assert.deepEqual([usage.writes.length, quota.length], [drawn[0] + 1, drawn[1] + 1]);
  assert.match(usage.writes.at(-1), /900001/);
});
