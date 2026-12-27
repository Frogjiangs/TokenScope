// The OpenAI page keeps what it has shown. A refresh, a slow or failed request, an expired or disputed reading
// never empties a place that had a number; only another account, another plan or a reset ends it, in words.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { runInNewContext } from "node:vm";
import * as capacity from "../../src/TokenScope.App/wwwroot/openai-capacity.js";
import * as t3 from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import * as quota from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import { ACCOUNT_LABELS } from "../../src/TokenScope.App/wwwroot/glance-shell.js";

const shared = { ...t3, ...quota, ACCOUNT_LABELS };

const file = await readFile(new URL("../../src/TokenScope.App/wwwroot/providers.js", import.meta.url), "utf8");
const source = file.slice(0, file.indexOf("// ------------------------------------------------------------ Claude Code"))
  .replace(/^import .+;\r?\n/gm, "");
const start = Date.now(), minute = 60000, hour = 3600000;
const settle = async () => { for (let i = 0; i < 3; i++) await new Promise(resolve => setImmediate(resolve)); };

class Element {
  attributes = new Map();
  dataset = {};
  innerHTML = "";
  textContent = "";
  getAttribute(name) { return this.attributes.get(name); }
  setAttribute(name, value) { this.attributes.set(name, value); }
  removeAttribute(name) { this.attributes.delete(name); }
  querySelector() { return null; }
  querySelectorAll() { return []; }
}

// The page's own clock and timers. A request stays open until the test answers it.
function page() {
  let now = start, id = 0;
  const timers = new Map(), open = [], nodes = new Map(), told = [];
  const sheet = { body: { dataset: { view: "full" } }, querySelector: selector => node(selector), activeElement: null, hidden: false };
  const node = selector => nodes.get(selector) ?? nodes.set(selector, new Element()).get(selector);
  class Time extends Date {
    constructor(...args) { super(...(args.length ? args : [now])); }
    static now() { return now; }
  }
  const liveQuota = { current: null };
  const ctx = runInNewContext(source + "\n({providerState, openForecast, renderForecast, syncLiveForecast, resetForecastScope:()=>resetForecastScope(),"
    + "reopen(shelf) { lastReplies = shelf; recallForecast(); openForecast(); }})", {
    ...shared, ...capacity, watchBuild: () => () => {}, liveQuota, Date: Time, AbortController, AbortSignal,
    document: sheet, Event,
    window: { innerHeight: 720, scrollBy() {}, dispatchEvent(event) { told.push(event.type); } }, matchMedia: () => ({ matches: true }),
    sessionStorage: { getItem: () => "fixture-token" },
    setTimeout: (fn, delay = 0) => { timers.set(++id, { at: now + delay, fn }); return id; },
    clearTimeout: key => { timers.delete(key); },
    fetch: (route, { signal } = {}) => new Promise((resolve, reject) => {
      const request = { route, resolve, reject };
      open.push(request);
      signal?.addEventListener("abort", () => {
        if (!open.includes(request)) return;
        open.splice(open.indexOf(request), 1);
        reject(Object.assign(new Error("aborted"), { name: "AbortError" }));
      });
    }),
  });
  const take = part => {
    const i = open.findIndex(request => request.route.includes(part));
    assert.ok(i >= 0, "no open request for " + part);
    return open.splice(i, 1)[0];
  };
  return {
    ...ctx, liveQuota, node,
    now: () => now, told: () => told.filter(type => type === "tokenscope:meter-observed").length,
    async away(ms) { sheet.hidden = true; await this.tick(ms); sheet.hidden = false; ctx.openForecast(); },
    asking: part => open.filter(request => request.route.includes(part)).length,
    async tick(ms) {
      for (const end = now + ms; ;) {
        const due = [...timers].filter(([, t]) => t.at <= end).sort((a, b) => a[1].at - b[1].at)[0];
        if (!due) { now = end; break; }
        timers.delete(due[0]);
        now = Math.max(now, due[1].at);
        due[1].fn();
        await settle();
      }
      await settle();
    },
    async answer(data, part = "quota-forecast") {
      take(part).resolve({ ok: true, json: async () => data });
      await settle();
    },
    async fail(status = 500, part = "quota-forecast") {
      take(part).resolve({ ok: false, status, statusText: "failed", json: async () => ({}) });
      await settle();
    },
    async hears(reading) {
      liveQuota.current = reading;
      ctx.syncLiveForecast();
      await settle();
    },
  };
}

const iso = at => new Date(at).toISOString();
// A full reply: official percentage, two models, paid credits, the bill of the window and its throughput.
function reply(h, { left = 46, read = 30000, account = "scope-a", plan = "pro", resets = start + 3 * hour, tokens = 4000000, ...window } = {}) {
  const at = h.now();
  const win = { windowKey: account + resets, accountKey: account, accountKeySource: "codex_account_id", plan, limitId: "codex",
    windowName: "primary", windowMinutes: 300, observedAt: iso(at - read), resetsAt: iso(resets), remainingPercent: left,
    usedPercent: left === null ? null : 100 - left, phase: "active", freshness: { state: "fresh", sources: [] },
    unsettled: { from: iso(at - 60000), through: iso(at), calls: 159, tokens: 321 }, ...window };
  return { schemaVersion: 2, provider: "codex", generatedAt: iso(at), quality: { methodVersion: "codex-capacity-v1" }, window: win,
    windows: win.windowKey ? [{ ...win }] : [], binding: { windowKey: win.windowKey },
    diagnostics: { rawResetSeconds: [], modelCosts: [{ modelId: "gpt-6.2-sol", tokens: 2345, calls: 4, includedUnits: 5, paidCredits: 8, apiUsd: .025 }] },
    capacity: { version: 1, basisText: "按本窗口官读及适用价卡计费分量。", models: [
      { modelId: "gpt-6.2-sol", basisText: "本窗价格条件界。", fullTokens: { low: 8800000, high: 8800000 }, remainingTokens: { low: tokens, high: tokens } },
      { modelId: "unknown-rate", basisText: "未收录该模型标准档费率。", fullTokens: null, remainingTokens: null }] },
    credits: { balance: "9827.61" }, models: [{ modelId: "gpt-6.2-sol", label: "GPT-6.2 Sol" }],
    pace: { wall60m: { tokensPerHour: 777, unitsPerHour: 1 }, wall24h: { tokensPerHour: 12000, unitsPerHour: 7 } } };
}
const live = (data, change = {}) => {
  const lead = { ...data.window, planType: data.window.plan, source: "codex_app_server_v2", ...change };
  return { key: JSON.stringify([lead.accountKey, lead.resetsAt, lead.usedPercent, lead.observedAt]), lead, windows: [lead],
    remainingPercent: 100 - lead.usedPercent };
};
// A time as the page names it at the moment `now`. A run around midnight has readings of the day before.
const clock = (at, now) => new Date(at).toLocaleString("zh-CN", { hour: "2-digit", minute: "2-digit",
  ...(new Date(at).toDateString() !== new Date(now).toDateString() && { month: "2-digit", day: "2-digit" }) });

const ring = h => h.node("#model-forecast-panel").innerHTML;
const rows = h => h.node("#model-comparison").innerHTML;
const bill = h => h.node("#capacity-support").innerHTML;
const badge = h => h.node("#model-forecast-badge").textContent;

// Review of rel/r39: random sequences over the conversion panel of the OpenAI page. Every Token number names in its
// digits the account, the period and the percentage it was made for. SEEDS and FROM choose the run.
const seeds = Number(process.env.SEEDS ?? 60), from = Number(process.env.FROM ?? 1), steps = Number(process.env.STEPS ?? 50);
function random(seed) {
  let a = seed >>> 0;
  return () => { a = (a + 0x6D2B79F5) >>> 0; let t = a; t = Math.imul(t ^ (t >>> 15), t | 1); t ^= t + Math.imul(t ^ (t >>> 7), t | 61); return ((t ^ (t >>> 14)) >>> 0) / 4294967296; };
}
const code = w => (w.account === "a" ? 1000 : 2000) + (w.period % 8) * 100 + w.left;   // drawn as "1146.00 万"
const decode = n => ({ account: n >= 2000 ? "b" : "a", period: Math.floor(n % 1000 / 100), left: n % 100 });

// The estimate of a week: the whole says account and period, what is left of it also the percentage.
const fullOf = w => (w.account === "a" ? 1300000000 : 2900000000) + (w.period % 8) * 37000000;
const meaning = new Map();
for (const account of ["a", "b"]) for (let period = 0; period < 8; period++) {
  const note = (value, one) => meaning.set(value, [...meaning.get(value) ?? [], one]);
  note(fullOf({ account, period }), { account, period });
  for (let left = 0; left < 100; left++) note(Math.round(fullOf({ account, period }) * left / 100), { account, period, left });
}

for (const weekly of [false, true]) test(`review: the conversion panel never shows a number of another account or period, and loses none (${weekly ? "weekly window, estimate per model" : "five hours, price bounds"})`, async () => {
  const problems = new Map(), note = (kind, seed, step, text) => { if (!problems.has(kind)) problems.set(kind, []); problems.get(kind).push({ seed, step, text }); };
  let drawn = 0;
  const kinds = new Set();
  for (let seed = from; seed < from + seeds; seed++) {
    const r = random(seed), h = page();
    const worlds = { a: { account: "a", period: 1, left: 80, resets: start + 50 * minute }, b: { account: "b", period: 1, left: 60, resets: start + 95 * minute } };
    let world = worlds.a, heard = null, told = false, last = null, step = 0;
    const make = w => {
      const data = reply(h, { left: w.left, read: 1000, account: "scope-" + w.account, resets: w.resets, tokens: code(w) * 10000, ...(weekly && { windowMinutes: 10080, windowName: "primary" }) });
      if (weekly) data.capacity.models[0].metered = { fullTokens: fullOf(w), remainingTokens: Math.round(fullOf(w) * w.left / 100), remainingPercent: w.left, apiRefRoundUsd: 100, usdPerMillion: 1 };
      return data;
    };
    const roll = () => { for (const w of Object.values(worlds)) while (w.resets <= h.now()) { w.period++; w.left = 99; w.resets += 5 * hour; } };
    const trail = [];
    const look = () => {
      const text = ring(h) + rows(h), plain = ring(h).replace(/<[^>]+>/g, " ").replace(/\s+/g, " ").trim();
      // The exact value is the title of a number; those of the whole window are the same for everybody and left out.
      const numbers = [...text.matchAll(/<strong class="(?:balance-primary|balance-full|oa-cap-bound)[^"]*" title="([\d,]+)"/g)]
        .map(m => Number(m[1].replaceAll(",", ""))).map(n => weekly ? n : n / 10000).filter(n => weekly ? meaning.has(n) : n >= 1000 && n < 3000);
      if (weekly) kinds.add(/data-metered/.test(text) ? "estimate" : "bounds");
      const shownPercent = /(?:官方|上次)剩余 (\d+)%/.exec(plain)?.[1];
      drawn += numbers.length;
      const where = JSON.stringify(trail.slice(-7)) + " || " + plain.slice(0, 260);
      for (const n of new Set(numbers)) {
        const all = weekly ? meaning.get(n) : [decode(n)];
        const of = all.find(one => heard && one.account === heard.account && one.period === heard.period % 8 && (one.left === undefined || one.left === Number(shownPercent)))
          ?? all.find(one => heard && one.account === heard.account && one.period === heard.period % 8) ?? all[0];
        if (heard && of.account !== heard.account) note("number of another account", seed, step, n + " " + where);
        else if (heard && of.period !== heard.period % 8) note("number of another period", seed, step, n + " " + where);
        else if (shownPercent !== undefined && of.left !== undefined && Number(shownPercent) !== of.left && !plain.includes("按 " + of.left + "%")) note("number of another percentage without saying so", seed, step, n + " " + where);
      }
      const key = heard && heard.account + "/" + heard.period, over = heard && heard.resets <= h.now();
      if (last && last.key === key && last.had && !numbers.length && !over) note("numbers gone", seed, step, where);
      if (over && numbers.length) note("numbers of a period that is over", seed, step, where);
      if (heard && !over && shownPercent === undefined && last?.percent) note("percentage gone", seed, step, where);
      last = { key, had: last?.key === key ? last.had || numbers.length > 0 : numbers.length > 0, percent: shownPercent !== undefined };
    };
    h.openForecast(); await settle();
    const late = [];
    for (step = 0; step < steps; step++) {
      const p = r();
      roll();
      if (p < .22) { world.left = Math.max(0, world.left - Math.floor(r() * 4)); trail.push("use " + world.account + world.left); }
      else if (p < .45) { heard = { ...world }; told = true; trail.push("hear " + world.account + world.period + ":" + world.left); await h.hears(live(make(world))); }
      else if (p < .7 && h.asking("quota-forecast")) {
        // Half of the replies were made before the last change of the world: they come late.
        const w = r() < .5 && late.length ? late.pop() : { ...world };
        // As long as no live reading has named an account, the newest reply does.
        if (!heard || (!told && w.account !== heard.account)) heard = { ...w };
        if (w.account === heard.account && (w.period > heard.period || (w.period === heard.period && w.left < heard.left))) heard = { ...w };
        trail.push("reply " + w.account + w.period + ":" + w.left);
        const data = make(w);
        if (w.resets <= h.now()) { trail.push("(over)"); }
        await h.answer(data);
        if (w.account !== heard.account) trail.push("(other account)");
      }
      else if (p < .78 && h.asking("quota-forecast")) { trail.push("fail"); await h.fail(); }
      else if (p < .82) { late.push({ ...world }); world = world === worlds.a ? worlds.b : worlds.a; trail.push("switch " + world.account); }
      else { const ms = Math.floor(r() ** 3 * 20 * minute); trail.push("+" + Math.round(ms / 1000) + "s"); await h.tick(ms); roll(); }
      look();
    }
  }
  console.log("panel | numbers looked at", drawn, weekly ? "weekly " + [...kinds] : "five hours");
  for (const [kind, list] of problems) console.log("panel |", weekly ? "weekly" : "five hours", "|", kind, "|", list.length, "| first", JSON.stringify(list[0]).slice(0, 900));
  assert.ok(drawn > 500, "the run hardly drew any number");
  assert.equal(problems.size, 0, [...problems].map(([kind, list]) => `${kind}: ${list.length}`).join("; "));
});

test("review R7: the usage card is told at once when its reading is no longer current, also when the page comes back", async () => {
  const open = async () => { const h = page(); h.openForecast(); await settle(); await h.answer(reply(h, { read: 1000 })); assert.equal(h.told(), 1); return h; };
  const back = await open();
  await back.away(40 * minute);                                // nothing has been answered yet
  assert.equal(back.told(), 2, "after 40 minutes hidden the card still shows the old percentage as the current one");
  const stays = await open();
  for (let i = 0; i < 16; i++) { await stays.tick(minute); while (stays.asking("quota-forecast")) await stays.fail(); }
  assert.ok(stays.told() > 1, "a quarter of an hour without a new reading and the card was not told");
});

test("review P1: the last reading of the new period stays when it is a quarter of an hour old and no conversion ever came", async () => {
  const h = page();
  h.openForecast(); await settle();
  await h.answer(reply(h, { resets: start + 10 * minute }));
  await h.tick(9 * minute);
  while (h.asking("quota-forecast")) await h.fail();
  await h.tick(2 * minute);
  await h.hears(live(reply(h, { read: 1000, left: 96, resets: start + 5 * hour })));
  assert.match(ring(h), /官方剩余 96%/, "the new period's own reading");
  const words = () => ring(h).replace(/<[^>]+>/g, " ").replace(/\s+/g, " ").trim().slice(0, 300);
  const seen = [];
  for (let i = 0; i < 9; i++) {
    await h.tick(2 * minute);
    while (h.asking("quota-forecast")) await h.fail();
    seen.push([2 * (i + 1), /96%/.test(ring(h)), words().slice(0, 160)]);
  }
  const lost = seen.find(([, there]) => !there);
  assert.equal(lost, undefined, "96% was read in this period and left the page after " + lost?.[0] + " minutes: " + lost?.[2]);
});
