// A page that is closed and opened again starts from what it showed last. The real store, loader, quota and usage
// cards run here; only the clock, the network and the page elements are stand-ins.
import assert from "node:assert/strict";
import { test } from "node:test";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import { createShelf } from "../../src/TokenScope.App/wwwroot/last-replies.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { createVariantOrchestrator, parseVariantConfig } from "../../src/TokenScope.App/wwwroot/variant-loader.js";
import { renderUsageSummary } from "../../src/TokenScope.App/wwwroot/variants/v2/overview-panels.js";
import { renderHeroModels } from "../../src/TokenScope.App/wwwroot/variants/v4/overview-panels.js";
import { bootstrap, wirePacket } from "./supplier-store.spec.mjs";
import { quotaOf } from "./quota-list.mjs";

const start = Date.parse("2026-12-21T15:00:00Z"), minute = 60000, hour = 60 * minute, day = 24 * hour;
const iso = time => new Date(time).toISOString();
const settled = () => new Promise(done => setImmediate(done));

class Slot extends EventTarget {
  dataset = {};
  frames = [];
  nodes = new Map();
  #html = "";
  get innerHTML() { return this.#html; }
  set innerHTML(html) { this.#html = html; this.frames.push(html.replace(/<[^>]*>/g, " ").replace(/\s+/g, " ")); }
  get text() { return this.frames.at(-1) ?? ""; }
  get ownerDocument() { return { activeElement: null }; }
  querySelector(selector) {
    if (selector === ".v4-ds-open") return null;
    if (!this.nodes.has(selector)) this.nodes.set(selector, new Slot());
    return this.nodes.get(selector);
  }
  cloneNode() { return new Slot(); }
  contains() { return false; }
  closest() { return null; }
  setAttribute() {}
  removeAttribute() {}
  append() {}
}

// One browser: what is stored in it outlives a page. Requests stay open until the test answers them.
function browser(t) {
  t.mock.timers.enable({ apis: ["setTimeout", "Date"], now: start });
  const texts = new Map(), storage = { getItem: key => texts.get(key) ?? null, setItem: (key, value) => texts.set(key, value) };
  let seq = 0;
  // The packet and the conversions as the service has them now.
  const packet = ({ left = 60, exact = 1000, bootId = "B1", scopeEpoch = 1, resets = start + 2 * day } = {}) => {
    const now = Date.now(), wire = wirePacket(bootstrap + "?tz=UTC", { at: now, bootId, scopeEpoch, snapshotSeq: ++seq });
    const row = { provider: "anthropic", slot: "personal", scopeKey: "account-a", poolKey: "week", model: null, remainingPercent: left,
      usedPercent: 100 - left, observedAt: iso(now - minute), resetAt: iso(resets), validUntil: iso(now + 10 * minute), state: "active",
      basis: "native", fullTokens: null, remainingTokens: null, limitingFamilies: [], reasons: [] };
    const chart = { provider: "anthropic", scopeKey: "account-a", poolKey: "week", reasons: [], pool: { slot: "personal", scope: "weekly_all" },
      points: Array.from({ length: 600 }, (_, i) => ({ at: iso(now - (600 - i) * minute), usedPercent: 30, resetAt: iso(resets), gap: null })) };
    for (const view of ["overview", "anthropic"]) Object.assign(wire.views[view], { balances: [row], quotaHistory: [chart] });
    wire.quota = quotaOf([{ ...row, pool: chart.pool }]);
    const { usage } = wire.views.overview;
    usage.push({ ...usage.find(({ period }) => period === "all"), period: "90d" });
    for (const period of usage) {
      Object.assign(period, { exact: exact + period.period.length });
      period.parts.push({ ...period.parts[0], provider: "deepseek", exact: 7, nativeExact: 7 });
    }
    return wire;
  };
  const conversion = ({ left = 60, tokens = 4905, resets = start + 2 * day } = {}) => ({ asOf: iso(Date.now()), openai: { models: [] }, google: { windows: [] },
    anthropic: { accounts: [{ slot: "personal", windowScope: "weekly_all", windowLabel: "7 天周窗", remainingPercent: left,
      observedAt: iso(Date.now() - minute), resetsAt: iso(resets), models: [{ modelId: "claude-opus-5-6", leftTokens: tokens, roundTokens: 9000 }] }] } });
  async function open() {
    const asked = { packets: [], conversions: [] }, charts = {};
    const later = list => () => new Promise((resolve, reject) => list.push({ resolve, reject }));
    const window = Object.assign(new EventTarget(), { location: { protocol: "http:" }, sessionStorage: { getItem: () => null, setItem() {} },
      setTimeout: (...args) => setTimeout(...args), clearTimeout: id => clearTimeout(id) });
    const slots = new Map();
    const document = Object.assign(new EventTarget(), { hidden: false, body: { dataset: { providerView: "overview" } },
      head: { querySelector: () => ({}) }, documentElement: new Slot(), defaultView: window, createElement: () => new Slot(),
      getElementById(id) { if (!slots.has(id)) slots.set(id, new Slot()); return slots.get(id); } });
    const store = createSupplierStore({ navigationId: "first-look", includeQuickLook: true, storage, fetchJson: later(asked.packets) });
    const lastReplies = createShelf({ storage, owner: () => store.fence() });
    // As providers.js does.
    store.figures.recall(lastReplies.last("quota")?.data ?? []);
    store.figures.subscribe(() => lastReplies.put("quota", store.figures.all()));
    const chart = name => (_slot, ctx) => { charts[name] = ctx.panel[name].flatMap(line => line.points ?? line.buckets).length; return { dispose() {} }; };
    const orchestrator = createVariantOrchestrator({ document, store, lastReplies, shell: {}, api: null, heroApi: later(asked.conversions),
      config: parseVariantConfig("?variant=v2&mix=hero:v4,quota:v3,flow:v3&preview=0"), accountLabels: { school: "学校", personal: "个人" },
      format: { localZone: () => "Etc/UTC", number: String, formatTokens: String, modelSeries: () => "model-1", windowLabel: () => "7 天" },
      importModule: async path => path === "./shared-cards-ui.js" ? cards
        : path === "./shared-charts-ui.js" ? { createSyncCrosshairBus: () => ({}) }
        : path === "./overview-dashboard.js" ? { createOverviewView: () => ({ render() {}, dispose() {} }) }
        : { slots: { heroModels: renderHeroModels, usageSummary: renderUsageSummary, quotaHistoryChart: chart("history"), tokenFlowChart: chart("flow") } } });
    const view = (await orchestrator.loadView("overview"))(document.getElementById("overview-dashboard"));
    const stop = store.subscribe("overview", () => true, () => view.render("store"));
    view.render("mount");
    await settled();
    const quota = document.getElementById("ov-r1a"), usage = document.getElementById("ov-r1b");
    const page = {
      asked, charts, store,
      quota: () => quota.text, usage: () => usage.text, frames: () => [...quota.frames, ...usage.frames],
      async reads(change) {
        const answer = store.request(bootstrap + "?tz=UTC", { force: true });
        await settled();
        asked.packets.pop().resolve(packet(change));
        assert.equal((await answer).status, "accepted");
        await settled();
      },
      async converts(change) { asked.conversions.pop().resolve(conversion(change)); await settled(); },
      close() { stop(); view.dispose(); lastReplies.save(); store.dispose(); },
    };
    t.after(() => { stop(); view.dispose(); });
    return page;
  }
  return { open, texts, async tick(ms) { t.mock.timers.tick(ms); await settled(); } };
}
const card = (text, label) => text.split(new RegExp("(?=" + label + " )"))[1]?.split(/ (?=今日 |昨日 |近 7 天 |近 30 天 |全部历史 )/)[0] ?? "";

test("a page that is opened again is complete before the service has answered anything", async t => {
  const tab = browser(t), before = await tab.open();
  await before.reads();
  await before.converts();
  assert.match(before.quota(), /个人 60%[\s\S]*约 4905 /);
  const shown = [before.quota(), before.usage(), before.charts.history, before.charts.flow];
  assert.ok(before.charts.history >= 600 && before.charts.flow > 0);
  before.close();

  // At once: what was there.
  const after = await tab.open();
  assert.deepEqual([after.usage(), after.charts.history, after.charts.flow], shown.slice(1));
  assert.match(after.quota(), /个人 上次 60% · 14:59[\s\S]*约 4905 /, "the quota says that it is the last one until the service has answered");
  for (const frame of after.frames()) assert.doesNotMatch(frame, /正在同步|等待读数|正在换算|读取中|未核/, "nothing waits");
  await tab.tick(minute);
  await after.reads({ left: 58, exact: 2000 });
  assert.match(after.quota(), /个人 58%/, "the new packet takes its place");
  assert.match(after.quota(), /60% · 14:59[\s\S]*约 4905 /, "the conversion says what it was made from");
  assert.match(card(after.usage(), "今日"), /2005/);
  after.close();
});

test("what an old look shows is named by its time", async t => {
  const tab = browser(t), before = await tab.open();
  await before.reads();
  await before.converts();
  before.close();
  await tab.tick(20 * minute);
  const after = await tab.open();
  assert.match(after.quota(), /个人 上次 60% · 14:59/);
  assert.match(after.quota(), /约 4905 /);
  assert.match(after.usage(), /15:00 的用量 · 更新中/);
  assert.match(card(after.usage(), "今日"), /1005/);
  await after.reads({ left: 50, exact: 3000 });
  assert.doesNotMatch(after.quota() + after.usage(), /上次 \d|的用量/);
  assert.match(card(after.usage(), "今日"), /3005/);
  after.close();
});

test("a new day and a new period do not inherit the numbers of the old ones", async t => {
  const tab = browser(t), before = await tab.open(), resets = start + 5 * hour;
  await before.reads({ resets });
  await before.converts({ resets });
  before.close();
  await tab.tick(10 * hour);
  const after = await tab.open();
  for (const label of ["今日", "昨日"]) {
    assert.match(card(after.usage(), label), /新的一天，等新读数/);
    assert.doesNotMatch(card(after.usage(), label), /\d{4}/);
  }
  assert.match(card(after.usage(), "全部历史"), /1003/, "the total since the beginning goes on");
  assert.match(after.usage(), /15:00 的用量/);
  assert.match(after.quota(), /已重置，等新读数[\s\S]*重置前/);
  assert.doesNotMatch(after.quota(), /约 \d/);
  after.close();
});

test("another run of the service or another account scope takes the whole old look away at once", async t => {
  for (const other of [{ bootId: "B2" }, { scopeEpoch: 2 }]) {
    const tab = browser(t), before = await tab.open();
    await before.reads();
    await before.converts();
    before.close();
    const after = await tab.open();
    assert.match(after.quota(), /60%/);
    await after.reads({ ...other, left: 91, exact: 7000 });
    assert.match(after.quota(), /91%/);
    assert.doesNotMatch(after.quota() + after.usage(), /60%|4905|100\d/, JSON.stringify(other));
    after.close();
    // Nor does the page after that bring it back.
    const last = await tab.open();
    assert.match(last.quota(), /91%/);
    assert.doesNotMatch(last.quota() + last.usage(), /60%|4905|100\d/);
    last.close();
    t.mock.timers.reset();
  }
});

test("counts that no packet renews while the page stays open are named by their time after ninety seconds", async t => {
  const tab = browser(t), page = await tab.open();
  await page.reads();
  await tab.tick(89000);
  assert.doesNotMatch(page.usage(), /的用量/);
  await tab.tick(1100);
  assert.match(page.usage(), /15:00 的用量 · 更新中/);
  assert.match(card(page.usage(), "今日"), /1005/, "and stay");
  await page.reads({ exact: 2000 });
  assert.doesNotMatch(page.usage(), /的用量/);
  page.close();
});
