// Percentages, conversions and failures arrive one by one. Nothing that has been shown may leave the screen
// before something newer takes its place. These cases run the real store, loader and quota cards; only the
// clock, the network and the page are stand-ins.
import assert from "node:assert/strict";
import { test } from "node:test";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import { createShelf } from "../../src/TokenScope.App/wwwroot/last-replies.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { liveQuota } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import { createVariantOrchestrator, parseVariantConfig } from "../../src/TokenScope.App/wwwroot/variant-loader.js";
import { renderHeroModels } from "../../src/TokenScope.App/wwwroot/variants/v4/overview-panels.js";
import { bootstrap, wirePacket } from "./supplier-store.spec.mjs";
import { quotaOf } from "./quota-list.mjs";

const start = Date.parse("2026-12-21T15:00:00Z");
const minute = 60000, hour = 60 * minute, day = 24 * hour;
const iso = time => new Date(time).toISOString();
const settled = () => new Promise(done => setImmediate(done));

class Slot extends EventTarget {
  dataset = {};
  frames = [];
  nodes = new Map();
  #html = "";
  get innerHTML() { return this.#html; }
  set innerHTML(html) { this.#html = html; this.frames.push(html); }
  querySelector(selector) {
    if (!selector.includes("[data-live]")) return null;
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

// One meter of each vendor: the official reading as the overview packet carries it, and the
// conversion reply for it.
const meters = {
  openai: {
    reading: { provider: "openai", slot: null, scopeKey: "current", poolKey: "primary", pool: null },
    reset: start + 5 * day,
    reply: (reading, tokens) => ({ openai: { windowLabel: "7 天主窗", basis: "full", ...reading,
      models: tokens == null ? [] : [{ modelId: "gpt-6.3-astra", leftTokens: tokens, roundTokens: 9000 }] } }),
  },
  anthropic: {
    reading: { provider: "anthropic", slot: "personal", scopeKey: "account-a", poolKey: "week",
      pool: { slot: "personal", scope: "weekly_all" } },
    reset: start + 2 * day,
    reply: (reading, tokens) => ({ anthropic: { accounts: [{ slot: "personal", windowScope: "weekly_all",
      windowLabel: "7 天周窗", ...reading, models: tokens == null ? []
        : [{ modelId: "claude-opus-5-6", leftTokens: tokens, roundTokens: 9000 }] }] } }),
  },
  google: {
    reading: { provider: "google", slot: null, scopeKey: "instance-a", poolKey: "week",
      pool: { groupName: "Gemini Models", windowSeconds: 604800 } },
    reset: start + 3 * day,
    reply: (reading, tokens) => ({ google: { windows: [{ windowKind: "weekly",
      windowLabel: "7 天周窗", ...reading, ...(tokens == null ? {} : { leftTokens: tokens, roundTokens: 9000 }) }] } }),
  },
};
const reply = (vendor, percent, tokens, observedAt, resetsAt = meters[vendor].reset) => ({ asOf: iso(Date.now()),
  openai: { models: [] }, anthropic: { accounts: [] }, google: { windows: [] },
  ...meters[vendor].reply({ remainingPercent: percent, observedAt: iso(observedAt),
    resetsAt: resetsAt == null ? null : iso(resetsAt) }, tokens) });

async function open(t, vendor, { percent = 88, tokens = 4905, observedAt = start - 6 * minute, cached = null,
  resetAt = meters[vendor].reset, first = true, change: opening = {} } = {}) {
  t.mock.timers.enable({ apis: ["setTimeout", "Date"], now: start });
  liveQuota.current = null;
  const window = Object.assign(new EventTarget(), {
    location: { protocol: "http:" }, setTimeout: (...args) => setTimeout(...args), clearTimeout: id => clearTimeout(id),
    sessionStorage: { getItem: () => null, setItem() {} },
  });
  const slots = new Map();
  const document = Object.assign(new EventTarget(), {
    hidden: false, body: { dataset: { providerView: "overview" } }, head: { querySelector: () => null, append() {} },
    documentElement: new Slot(), defaultView: window, createElement: () => new Slot(),
    getElementById(id) { if (!slots.has(id)) slots.set(id, new Slot()); return slots.get(id); },
  });
  // What is due now has run, as in a page that is idle for a moment.
  const flush = async () => { await settled(); t.mock.timers.tick(0); await settled(); };
  let packet, seq = 0, list = [];
  const store = createSupplierStore({ navigationId: "quote-hold", includeQuickLook: true, fetchJson: async () => {
    if (!packet) throw Object.assign(new Error("offline"), { status: 503 });
    return packet;
  } });
  const lastReplies = createShelf({ owner: () => store.fence(), storage: {
    getItem: key => cached && key.endsWith(":hero-estimates") ? JSON.stringify({ bootId: "B1", scopeEpoch: 1, data: cached }) : null } });
  const requests = [];
  const still = () => ({ dispose() {} });
  const orchestrator = createVariantOrchestrator({ document, store, lastReplies, shell: {}, api: null,
    config: parseVariantConfig("?variant=v2&mix=hero:v4,quota:v3,flow:v3&preview=0"),
    accountLabels: { school: "机构", personal: "个人" },
    heroApi: () => new Promise((resolve, reject) => requests.push({ resolve, reject })),
    format: { localZone: () => "Etc/UTC", number: String, formatTokens: String, modelSeries: () => "model-1",
      windowLabel: () => "7 天" },
    importModule: async path => path === "./shared-cards-ui.js" ? cards
      : path === "./shared-charts-ui.js" ? { createSyncCrosshairBus: () => ({}) }
      : path === "./overview-dashboard.js" ? { createOverviewView: () => ({ render() {}, dispose() {} }) }
      : { slots: { heroModels: renderHeroModels, usageSummary: still, quotaHistoryChart: still, tokenFlowChart: still } } });
  const hero = document.getElementById("ov-r1a");
  const column = html => html.split('<section class="v4-col"').find(part => part.startsWith(` data-brand="${vendor}"`))
    ?.replace(/<[^>]*>/g, " ").replace(/\s+/g, " ") ?? "";
  const page = {
    document, window, requests, store, hero,
    text: () => column(hero.innerHTML),
    frames: () => hero.frames.map(column),
    async tick(ms) { t.mock.timers.tick(ms); await flush(); },
    async lose() {
      packet = null;
      assert.equal((await store.request(bootstrap + "?tz=UTC", { force: true })).status, "failed");
      await flush();
    },
    async read(change = {}, { scopeEpoch = 1, bootId = "B1", more = [], none = false } = {}) {
      const now = Date.now(), first = { ...meters[vendor].reading, remainingPercent: percent, observedAt, resetAt,
        state: "active", basis: "native", reasons: [], ...change };
      const several = [first, ...more.map(other => ({ ...first, ...other }))];
      const rows = several.map(({ pool, ...own }) => ({ ...own, model: null, usedPercent: own.remainingPercent == null ? null : 100 - own.remainingPercent,
        observedAt: iso(own.observedAt), resetAt: own.resetAt == null ? null : iso(own.resetAt),
        validUntil: iso(now + 10 * minute), fullTokens: null, remainingTokens: null, limitingFamilies: [] }));
      packet = wirePacket(bootstrap + "?tz=UTC", { at: now, snapshotSeq: ++seq, scopeEpoch, bootId });
      for (const view of ["overview", "openai", "anthropic", "google"]) {
        const mine = !none && (view === "overview" || view === vendor);
        packet.views[view].balances = mine ? rows : [];
        packet.views[view].quotaHistory = mine ? several.map(({ scopeKey, poolKey, pool }) => ({ provider: vendor, scopeKey, poolKey,
          points: [], reasons: [], ...(pool ? { pool } : {}) })) : [];
      }
      // An answer of a service that has read nothing yet has no list.
      if (!none) packet.quota = list = quotaOf(several, list);
      assert.equal((await store.request(bootstrap + "?tz=UTC", { force: true })).status, "accepted");
      await flush();
    },
    async answer(index, data) { requests[index].resolve(data); await flush(); },
    async fail(index) { requests[index].reject(new Error("offline")); await flush(); },
    async show(hidden) {
      document.hidden = hidden;
      document.dispatchEvent(new Event("visibilitychange"));
      await flush();
    },
    async live(current) {
      liveQuota.current = current;
      window.dispatchEvent(new Event("tokenscope:quota-reading"));
      await flush();
    },
  };
  if (first) await page.read(opening);
  const view = (await orchestrator.loadView("overview"))(document.getElementById("overview-dashboard"));
  store.subscribe("overview", () => true, () => view.render("store"));
  view.render("mount");
  await flush();
  t.after(() => { view.dispose(); store.dispose(); liveQuota.current = null; });
  if (first && !cached) {
    assert.equal(requests.length, 1);
    await page.answer(0, reply(vendor, percent, tokens, observedAt, resetAt));
    assert.match(page.text(), new RegExp(`约 ${tokens}\\b`), "the first conversion is on screen");
    await page.tick(2000);
  }
  hero.frames.length = 0;
  return page;
}

// The first reading and its conversion, and the newer percentage beside that earlier conversion.
const old = text => /88%/.test(text) && /约 4905\b/.test(text) && !/87\.6%/.test(text);
const mixed = text => /87\.6%/.test(text) && /约 4905\b/.test(text) && /上次估算 14:54 按 88%/.test(text);
const bare = text => !/约 \d/.test(text);
const everyFrame = (page, pattern) => { for (const frame of page.frames()) assert.match(frame, pattern); };

for (const vendor of Object.keys(meters)) {
  const later = { remainingPercent: 87.6, observedAt: start - minute };

  test(`${vendor}: a newer percentage is shown at once and the Tokens stay with the one they were made from`, async t => {
    const page = await open(t, vendor);
    await page.tick(200);
    await page.read(later);
    assert.equal(page.requests.length, 2, "asked at once, not after the eight second pause");
    assert.ok(mixed(page.text()), page.text());
    if (vendor !== "anthropic") assert.match(page.text(), /14:59 读数/, "the percentage has its own time");
    await page.tick(760);
    await page.answer(1, reply(vendor, 87.6, 5107, start - minute));
    assert.match(page.text(), /约 5107\b/);
    assert.doesNotMatch(page.text(), /88%|14:54/);
    everyFrame(page, /约 (4905|5107)\b/);
    await page.tick(5000);
    assert.equal(page.requests.length, 2, "the answered reading asks no more");
    assert.match(page.text(), /约 5107\b/);
  });

  test(`${vendor}: a conversion that takes twenty seconds blanks nothing`, async t => {
    const page = await open(t, vendor);
    await page.read(later);
    // The same reading comes again with every packet. It does not ask again.
    for (let i = 0; i < 20; i++) {
      await page.tick(1000);
      await page.read(later);
      assert.ok(mixed(page.text()), page.text());
    }
    assert.equal(page.requests.length, 2);
    await page.answer(1, reply(vendor, 87.6, 5107, start - minute));
    assert.match(page.text(), /约 5107\b/);
    everyFrame(page, /约 (4905|5107)\b/);
  });

  test(`${vendor}: failed conversions keep both numbers, say so and retry at their own pace`, async t => {
    const page = await open(t, vendor);
    await page.read(later);
    await page.tick(100);
    await page.fail(1);
    assert.equal(page.requests.length, 2);
    assert.ok(mixed(page.text()), page.text());
    assert.match(page.hero.innerHTML, /换算更新失败/);
    await page.tick(2100);
    await page.read({ remainingPercent: 86.9, observedAt: start - 20000 });
    assert.match(page.text(), /86\.9%.*约 4905\b/);
    await page.tick(399);
    assert.equal(page.requests.length, 2, "the retry of a failed request keeps its own pace");
    await page.tick(1);
    assert.equal(page.requests.length, 3);
    await page.fail(2);
    assert.match(page.text(), /86\.9%.*约 4905\b/);
    await page.tick(8000);
    assert.equal(page.requests.length, 4);
    await page.answer(3, reply(vendor, 86.9, 5060, start - 20000));
    assert.match(page.text(), /86\.9%.*约 5060\b/);
    assert.doesNotMatch(page.hero.innerHTML, /换算更新失败/);
    everyFrame(page, /约 (4905|5060)\b/);
  });

  test(`${vendor}: three readings in a row share requests and end on the newest`, async t => {
    const page = await open(t, vendor);
    await page.read(later);
    await page.tick(300);
    await page.read({ remainingPercent: 87.2, observedAt: start - 40000 });
    await page.tick(300);
    await page.read({ remainingPercent: 86.9, observedAt: start - 20000 });
    assert.equal(page.requests.length, 2, "one request at a time");
    assert.match(page.text(), /86\.9%/);
    assert.match(page.text(), /约 4905\b/);
    assert.match(page.text(), /上次估算 14:54 按 88%/);
    await page.tick(100);
    await page.answer(1, reply(vendor, 87.6, 5107, start - minute));
    assert.match(page.text(), /86\.9%/, "a late answer never takes the newer percentage away");
    assert.match(page.text(), /约 5107\b/, "it is nearer than the conversion before it");
    assert.match(page.text(), /上次估算 14:59 按 87\.6%/);
    await page.tick(1999);
    assert.equal(page.requests.length, 2, "readings that follow each other closely share a request");
    await page.tick(1);
    assert.equal(page.requests.length, 3);
    await page.answer(2, reply(vendor, 86.9, 5060, start - 20000));
    assert.match(page.text(), /86\.9%/);
    assert.match(page.text(), /约 5060\b/);
    assert.doesNotMatch(page.text(), /87\.6%|88%/);
    everyFrame(page, /约 \d/);
    await page.tick(60000);
    assert.equal(page.requests.length, 3);
  });

  const lost = { remainingPercent: null, basis: "gap", observedAt: start - minute };
  for (const [name, change, why] of [
    ["a conflict", { ...lost, state: "conflict", reasons: ["conflict"] }, true],
    ["an expired reading", { ...lost, state: "expired", reasons: ["expired"] }],
    ["an old reading that names what was used", { ...lost, usedPercent: 12.4, state: "stale", reasons: ["stale"] }],
    ["a lost connection", { ...lost, state: "disconnected", reasons: ["disconnected"] }],
  ]) test(`${vendor}: ${name} leaves the last reading on screen, with its time`, async t => {
    const page = await open(t, vendor);
    await page.read(change);
    await page.tick(16 * minute);
    await page.read({ ...change, observedAt: start - minute });
    assert.match(page.text(), /上次 88% · 14:54/);
    everyFrame(page, /88%/);
    if (why) {
      assert.match(page.text(), /来源不一致/);
      assert.ok(bare(page.text()), "nobody knows which reading the Tokens would be of: " + page.text());
    } else {
      everyFrame(page, /约 4905\b/);
      assert.match(page.hero.innerHTML, /data-state="aged"/);
    }
    // The next good reading takes over as if nothing had happened.
    await page.read({ remainingPercent: 87, observedAt: start + 15 * minute });
    assert.match(page.text(), /87%/);
    assert.doesNotMatch(page.text(), /上次 [\d<>]/);
    assert.match(page.text(), /约 4905\b/);
  });

  test(`${vendor}: nothing vanishes when no newer reading arrives for fourteen, twenty and sixty-four minutes`, async t => {
    const page = await open(t, vendor);
    await page.tick(8 * minute);
    await page.read();
    assert.doesNotMatch(page.text(), /上次/);
    assert.ok(old(page.text()), page.text());
    for (const more of [6, 44]) {
      await page.tick(more * minute);
      await page.read();
      assert.match(page.text(), /上次/);
      assert.match(page.text(), /上次 88% · 14:54/);
      assert.match(page.text(), /约 4905\b/);
    }
    everyFrame(page, /88%/);
    everyFrame(page, /约 4905\b/);
  });

  test(`${vendor}: a packet without the meter changes nothing on screen`, async t => {
    const page = await open(t, vendor);
    await page.read({}, { none: true });
    assert.ok(old(page.text()), page.text());
    assert.doesNotMatch(page.text(), /上次/, "a missing row is no newer reading and no failure");
    await page.read(later);
    assert.ok(mixed(page.text()), page.text());
  });

  test(`${vendor}: when the newest source falls silent an older reading does not take its place`, async t => {
    const page = await open(t, vendor);
    await page.read(later);
    assert.ok(mixed(page.text()), page.text());
    await page.read({ observedAt: start - 3 * minute });
    assert.ok(mixed(page.text()), page.text());
    await page.read({ remainingPercent: 87.8, observedAt: start - 2 * minute });
    assert.ok(mixed(page.text()), page.text());
    await page.read({ remainingPercent: 87.1, observedAt: start - 1000 });
    assert.match(page.text(), /87\.1%/);
  });

  test(`${vendor}: three failed requests keep the numbers, and their time runs out by itself`, async t => {
    const page = await open(t, vendor);
    for (let i = 0; i < 3; i++) await page.lose();
    assert.ok(old(page.text()) && !/上次/.test(page.text()), page.text());
    await page.tick(12 * minute);
    assert.match(page.text(), /上次 88% · 14:54/);
    assert.match(page.text(), /约 4905\b/);
    await page.read({ ...later, observedAt: start + 11 * minute });
    assert.match(page.text(), /87\.6%.*约 4905 上次估算 14:54 按 88%/);
    assert.doesNotMatch(page.text(), /上次 [\d<>]/);
    everyFrame(page, /约 4905\b/);
  });

  test(`${vendor}: once its reset has passed the old number only stands as the one before the reset`, async t => {
    const page = await open(t, vendor, { resetAt: start + 10 * minute });
    await page.tick(10 * minute);
    await page.read({ resetAt: start + 10 * minute });
    assert.match(page.text(), /已重置，等新读数/);
    assert.match(page.text(), /上次 88% · 14:54/);
    assert.ok(bare(page.text()), page.text());
    assert.doesNotMatch(page.text(), /官方剩余 \d|100%/);
    await page.read({ remainingPercent: 99, observedAt: start + 10 * minute, resetAt: start + 10 * minute + 5 * hour });
    assert.match(page.text(), /99%/);
    assert.doesNotMatch(page.text(), /88%|已重置/);
  });

  for (const [name, change, expected] of [
    ["the next period", { ...later, remainingPercent: 99, resetAt: meters[vendor].reset + 5 * hour }, /99%/],
    ["a real zero", { ...later, remainingPercent: 0 }, /(?<!\d)0%/],
    ["an early reset that keeps its end", { ...later, remainingPercent: 100 }, /100%/],
  ]) test(`${vendor}: ${name} takes the old group off the screen at once`, async t => {
    const page = await open(t, vendor);
    await page.read(change);
    assert.match(page.text(), expected);
    assert.doesNotMatch(page.text(), /约 \d|88%/);
    for (const frame of page.frames()) assert.doesNotMatch(frame, /约 4905\b/);
  });

  test(`${vendor}: another account takes the old group off the screen at once`, async t => {
    const page = await open(t, vendor);
    if (vendor === "openai") {
      const lead = { source: "codex_app_server_v2", accountKeySource: "codex_account_id", accountKey: "account-a",
        planType: "pro", limitId: "codex", windowName: "primary", windowMinutes: 10080, usedPercent: 12,
        observedAt: iso(start - 5 * minute), resetsAt: iso(meters.openai.reset) };
      await page.live({ remainingPercent: 88, lead });
      assert.match(page.text(), /约 4905\b/);
      await page.live({ remainingPercent: 87, lead: { ...lead, accountKey: "account-b", usedPercent: 13,
        observedAt: iso(start - minute), resetsAt: iso(meters.openai.reset + hour) } });
      assert.match(page.text(), /87%/);
    } else {
      await page.read({ ...later, scopeKey: "account-b", resetAt: meters[vendor].reset + hour });
      assert.match(page.text(), /87\.6%/);
    }
    assert.doesNotMatch(page.text(), /约 \d|88%/);
  });

  test(`${vendor}: an account that has no reading yet is not given the one of the account before`, async t => {
    const page = await open(t, vendor);
    if (vendor === "openai") return page.window.dispatchEvent(new Event("tokenscope:quota-scope-changed"));
    await page.read({ ...lost, state: "stale", reasons: ["stale"], scopeKey: "account-b" });
    assert.doesNotMatch(page.text(), /88%|约 \d/);
  });

  test(`${vendor}: a service that was started anew leaves the last numbers on screen`, async t => {
    const page = await open(t, vendor);
    await page.read({}, { bootId: "B2", none: true });
    assert.ok(old(page.text()) && /上次 88% · 14:54/.test(page.text()), page.text());
    await page.read(later, { bootId: "B2" });
    assert.ok(mixed(page.text()), page.text());
    everyFrame(page, /约 4905\b/);
  });

  if (vendor !== "openai") test(`${vendor}: with a new generation another account takes the old group off the screen`, async t => {
    const page = await open(t, vendor);
    await page.read({ ...later, scopeKey: "account-b", resetAt: meters[vendor].reset + hour }, { scopeEpoch: 2 });
    assert.match(page.text(), /87\.6%/);
    assert.doesNotMatch(page.text(), /约 \d|88%/);
  });

  test(`${vendor}: a reply without a conversion leaves the earlier one and asks no more`, async t => {
    const page = await open(t, vendor);
    await page.read(later);
    await page.answer(1, reply(vendor, 87.6, null, start - minute));
    assert.ok(mixed(page.text()), page.text());
    await page.tick(900);
    assert.equal(page.requests.length, 2);
  });

  test(`${vendor}: coming back after hours shows the last group in the first frame`, async t => {
    const page = await open(t, vendor);
    await page.show(true);
    await page.read(later);
    assert.equal(page.requests.length, 1, "a hidden page asks for nothing");
    await page.tick(3 * hour);
    await page.show(false);
    assert.match(page.text(), /上次.*87\.6%.*14:59/);
    everyFrame(page, /约 4905\b/);
    assert.equal(page.requests.length, 2);
    await page.tick(180);
    await page.answer(1, reply(vendor, 87.6, 5107, start - minute));
    assert.match(page.text(), /约 5107\b/);
    everyFrame(page, /约 \d/);
  });

  test(`${vendor}: a stored conversion stands beside the current percentage under its own`, async t => {
    const page = await open(t, vendor, { cached: reply(vendor, 88, 4905, start - 6 * minute), percent: 87.6,
      observedAt: start - minute });
    assert.ok(mixed(page.text()), page.text());
  });

  test(`${vendor}: a first look without any reading says so and invents no number`, async t => {
    const page = await open(t, vendor, { cached: { openai: { models: [] }, anthropic: { accounts: [] }, google: { windows: [] } },
      percent: null, change: { ...lost, state: "unavailable", observedAt: start - minute } });
    assert.match(page.text(), /暂无读数/);
    assert.doesNotMatch(page.text(), /\d%|约 \d/);
  });
}

test("a live Codex percentage is shown at once beside the conversion of the one before", async t => {
  const page = await open(t, "openai");
  const lead = { source: "codex_app_server_v2", accountKeySource: "codex_account_id", accountKey: "account-a",
    planType: "pro", limitId: "codex", windowName: "primary", windowMinutes: 10080, resetsAt: iso(meters.openai.reset) };
  const at = seconds => iso(start - seconds * 1000);
  await page.live({ remainingPercent: 88, lead: { ...lead, usedPercent: 12, observedAt: at(200) } });
  assert.match(page.text(), /14:56 读数/, "an equal percentage takes over the newer reading time");
  await page.live({ remainingPercent: 87, lead: { ...lead, usedPercent: 13, observedAt: at(30) } });
  assert.match(page.text(), /官方剩余 87%.*14:59 读数.*约 4905 上次估算 14:54 按 88%/);
  assert.equal(page.requests.length, 2);
  await page.answer(1, reply("openai", 87, 4850, start - 30000));
  assert.match(page.text(), /87%.*14:59 读数.*约 4850\b/);
  assert.doesNotMatch(page.text(), /88%/);
  // A percentage read from this PC's own session file has no account yet. Its reset identifies the same limit.
  const local = { ...lead, source: "codex_jsonl", accountKeySource: null, accountKey: null };
  await page.live({ remainingPercent: 86, lead: { ...local, usedPercent: 14, observedAt: at(10) } });
  assert.match(page.text(), /官方剩余 86%.*约 4850 上次估算 14:59 按 87%/);
  // The service stops being read. The percentage and the Tokens stay.
  await page.live({ remainingPercent: 86, lead: { ...local, usedPercent: 14, observedAt: at(10), isLastGood: true, isStale: true } });
  assert.match(page.text(), /86%.*约 4850\b/);
  await page.live({ remainingPercent: 90, lead: { ...local, usedPercent: 10, observedAt: at(5),
    resetsAt: iso(meters.openai.reset + 3 * hour) } });
  assert.match(page.text(), /上次 90% · 14:59/, "a round that no reading with an account has confirmed yet");
  assert.doesNotMatch(page.text(), /约 \d|8[67]%/);
});

test("anthropic: a session that ends together with the week does not borrow the conversion of the week", async t => {
  const page = await open(t, "anthropic");
  const week = { ...meters.anthropic.reading, remainingPercent: 88, observedAt: start - 6 * minute };
  const session = { poolKey: "session", pool: { slot: "personal", scope: "five_hour" }, remainingPercent: 60, observedAt: start - minute };
  await page.read(session, { more: [week] });
  assert.match(page.text(), /60% 5 小时额度/);
  assert.doesNotMatch(page.text(), /60% 7 天额度|约 \d/);
  await page.answer(1, { ...reply("anthropic", 60, 700, start - minute), anthropic: { accounts: [{ slot: "personal", windowScope: "five_hour",
    windowLabel: "5 小时", remainingPercent: 60, observedAt: iso(start - minute), resetsAt: iso(meters.anthropic.reset),
    models: [{ modelId: "claude-opus-5-6", leftTokens: 700, roundTokens: 9000 }] }] } });
  assert.match(page.text(), /60% 5 小时额度/);
  assert.match(page.text(), /约 700\b/);
});

test("another OpenAI plan takes the old group off the screen at once", async t => {
  const page = await open(t, "openai");
  const lead = { source: "codex_app_server_v2", accountKeySource: "codex_account_id", accountKey: "account-a", planType: "pro",
    limitId: "codex", windowName: "primary", windowMinutes: 10080, usedPercent: 12, observedAt: iso(start - 5 * minute),
    resetsAt: iso(meters.openai.reset) };
  await page.live({ remainingPercent: 88, lead });
  assert.match(page.text(), /约 4905\b/);
  await page.live({ remainingPercent: 60, lead: { ...lead, planType: "plus", usedPercent: 40, observedAt: iso(start - minute),
    resetsAt: iso(meters.openai.reset + 2 * day) } });
  assert.match(page.text(), /60%/);
  assert.doesNotMatch(page.text(), /约 \d|88%/);
});

test("google: a reading that fits two pools leaves the last known one and names the disagreement", async t => {
  const page = await open(t, "google");
  await page.read({ remainingPercent: 87.6, observedAt: start - minute }, { more: [{ poolKey: "week-2", remainingPercent: 60 }] });
  assert.match(page.text(), /来源不一致.*上次 88% · 14:54/);
  assert.doesNotMatch(page.text(), /60%|约 \d/);
  await page.read({ remainingPercent: 87.2, observedAt: start - 20000 });
  assert.match(page.text(), /官方剩余 87\.2%/);
  assert.match(page.text(), /约 4905\b/);
});

// The Google meter of these cases as its five-hour window.
function fiveHours(t) {
  const { reading, reply: weekly } = meters.google;
  t.after(() => Object.assign(meters.google, { reading, reply: weekly }));
  Object.assign(meters.google, { reading: { ...reading, poolKey: "session", pool: { groupName: "Gemini Models", windowSeconds: 18000 } },
    reply: (own, tokens) => { const { google } = weekly(own, tokens); Object.assign(google.windows[0],
      { windowKind: "5h", windowLabel: "5 小时" }); return { google }; } });
  return { poolKey: reading.poolKey, pool: reading.pool };
}

test("google: the time beside both windows is not newer than the percentage that is kept", async t => {
  const week = fiveHours(t), { reply: session } = meters.google;
  meters.google.reply = (own, tokens) => {
    const answer = session(own, tokens);
    answer.google.windows.push({ ...own, windowKind: "weekly", windowLabel: "7 天周窗", remainingPercent: 96, resetsAt: iso(start + 3 * day) });
    return answer;
  };
  const page = await open(t, "google", { resetAt: start + 3 * hour });
  assert.match(page.text(), /5 小时额度 88% · 14:54 读数/);
  await page.read({ remainingPercent: 87.6, observedAt: start - minute },
    { more: [{ ...week, remainingPercent: 95, resetAt: start + 3 * day }] });
  assert.match(page.text(), /7 天额度 95% · 5 小时额度 87\.6% · 14:59 读数/);
  assert.match(page.text(), /上次估算 14:54 按 88%/);
  assert.match(page.text(), /约 4905\b/);
});

test("an unused five-hour Gemini window keeps its conversion while its end moves with each reading", async t => {
  fiveHours(t);
  // The service dates a reading when it has arrived, a few seconds after Google computed the end.
  const end = (observedAt, late) => observedAt + 5 * hour - late;
  const first = start - 6 * minute, second = start - minute;
  const page = await open(t, "google", { percent: 100, tokens: 1344, observedAt: first, resetAt: end(first, 6000) });
  await page.read({ remainingPercent: 100, observedAt: second, resetAt: end(second, 9000) });
  assert.match(page.text(), /100%.*14:59 读数/);
  assert.match(page.text(), /约 1344\b/);
  for (const frame of page.frames()) assert.match(frame, /约 1344\b/);
  // The first debit fixes the end. The conversion of the unused window stays beside it under its own percentage.
  await page.read({ remainingPercent: 99.5, observedAt: start - 10000, resetAt: start - 2 * minute + 5 * hour });
  assert.match(page.text(), /99\.5%.*约 1344 上次估算 14:54 按 100%/);
  // A window that was already in use before then is another one.
  await page.read({ remainingPercent: 60, observedAt: start - 5000, resetAt: start + 2 * hour });
  assert.match(page.text(), /官方剩余 60%/);
  assert.doesNotMatch(page.text(), /约 \d/);
});
