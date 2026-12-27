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
  const timers = new Map(), open = [], nodes = new Map();
  const node = selector => nodes.get(selector) ?? nodes.set(selector, new Element()).get(selector);
  class Time extends Date {
    constructor(...args) { super(...(args.length ? args : [now])); }
    static now() { return now; }
  }
  const liveQuota = { current: null };
  const ctx = runInNewContext(source + "\n({providerState, openForecast, renderForecast, syncLiveForecast, resetForecastScope:()=>resetForecastScope(),"
    + "reopen(shelf) { lastReplies = shelf; recallForecast(); openForecast(); }})", {
    ...shared, ...capacity, watchBuild: () => () => {}, liveQuota, Date: Time, AbortController, AbortSignal,
    document: { body: { dataset: { view: "full" } }, querySelector: node, activeElement: null, hidden: false },
    window: { innerHeight: 720, scrollBy() {} }, matchMedia: () => ({ matches: true }),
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
    now: () => now,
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
function everyNumber(h, when, { left = 46 } = {}) {
  assert.match(ring(h), new RegExp("剩余 " + left + "%"), when + ": official percentage");
  assert.match(ring(h), /balance-primary"[^>]*>400\.00 万/, when + ": remaining Tokens");
  assert.match(ring(h), /balance-full"[^>]*>880\.00 万/, when + ": Tokens of the window");
  assert.match(rows(h), /880\.00 万[\s\S]*400\.00 万/, when + ": table");
  assert.match(bill(h), /9,827\.61 credits/, when + ": paid balance");
  assert.match(bill(h), /159 笔本机记录/, when + ": unsettled calls");
  assert.match(bill(h), /2,345 Token · 4 笔/, when + ": bill of the window");
  assert.match(h.node("#quota-rate-observations").innerHTML, /777 Token\/h/, when + ": throughput");
  assert.doesNotMatch(ring(h) + rows(h) + bill(h), /等待官方读数|当前额度待核|未返回按模型容量|正在读取/, when);
}
async function opened(first = {}) {
  const h = page();
  h.openForecast();
  await settle();
  await h.answer(reply(h, first));
  return h;
}

test("the minute's refresh changes nothing on the page until its answer is there", async () => {
  const h = await opened();
  const data = reply(h);
  // The live answer carries a light conversion of the same reading, as it does in daily use.
  await h.hears({ ...live(data), preview: { ...data, credits: undefined, diagnostics: undefined, pace: undefined } });
  everyNumber(h, "read");
  await h.tick(minute);
  assert.equal(h.asking("quota-forecast"), 1, "the refresh is under way");
  everyNumber(h, "at the start of a refresh");
  assert.doesNotMatch(badge(h), /更新中/, "an ordinary refresh is not announced");
  await h.tick(900);
  everyNumber(h, "after 0.9 s");
  await h.answer(reply(h, { left: 45, tokens: 3900000 }));
  assert.match(ring(h), /官方剩余 45%[\s\S]*390\.00 万/, "the answer replaces the numbers at once");
});

test("an answer that takes 20 seconds leaves every number in place and says how the wait goes", async () => {
  const h = await opened();
  const taken = h.now() - 30000, read = () => clock(taken, h.now());
  await h.tick(minute);
  for (const [after, says] of [[500, /^估算/], [1000, /更新中/], [3000, /更新中/], [4000, /^更新较慢，上次核实于 /], [11400, /^更新较慢/]]) {
    await h.tick(after);
    everyNumber(h, "after " + after + " ms more");
    assert.match(badge(h), says);
  }
  assert.ok(badge(h).includes(read()), "the time is the one of the numbers");
  await h.answer(reply(h, { left: 44, tokens: 3800000 }));
  assert.match(ring(h), /官方剩余 44%[\s\S]*380\.00 万/);
  assert.match(badge(h), /^估算/);
});

test("a failed refresh keeps the numbers, the third in a row says so, and the next answer ends it", async () => {
  const h = await opened();
  for (const says of ["更新失败", "更新失败", "连续 3 次失败"]) {
    await h.tick(minute);
    await h.fail(500);
    everyNumber(h, says);
    assert.equal(badge(h), says);
    assert.match(ring(h), /上次成功[\s\S]*data-retry-forecast/, "the retry stays at hand");
    assert.match(bill(h), /以下为 \d\d:\d\d 的读数/, "the bill has its own time");
  }
  await h.tick(minute);
  await h.answer(reply(h));
  everyNumber(h, "after the failures");
  assert.doesNotMatch(ring(h) + badge(h), /失败|data-retry-forecast/);
});

test("a request without an answer and an ended service keep the numbers too", async () => {
  const h = await opened();
  await h.tick(minute + 30000);
  assert.match(ring(h), /容量请求超时/);
  everyNumber(h, "after 30 seconds without an answer");
  await h.tick(minute);
  await h.fail(401);
  everyNumber(h, "after the service ended");
  assert.match(ring(h), /连接中断[\s\S]*实例已结束/);
});

test("an expired reading stays as the last one, with its time", async () => {
  const h = await opened();
  const taken = h.now() - 30000, read = () => clock(taken, h.now());
  for (let i = 0; i < 15; i++) { await h.tick(minute); await h.fail(503); }
  everyNumber(h, "after a quarter of an hour");
  assert.match(ring(h), /上次剩余 46%/);
  assert.ok(ring(h).includes(read() + " 读数 · 等新读数"));
  assert.ok(ring(h).includes("（按 46% · " + read() + "）"), "the Tokens name their reading");
  assert.doesNotMatch(ring(h), /官方剩余/, "the last reading is not called the current one");
});

test("a service that calls its reading outdated or disputed does not take the numbers away", async () => {
  for (const [change, says] of [[{ freshness: { state: "stale" }, phase: "stale" }, /等新读数/],
    [{ hasConflict: true, phase: "conflict", remainingPercent: null, usedPercent: null }, /来源不一致/]]) {
    const h = await opened();
    await h.tick(minute);
    const data = reply(h, change);
    for (const row of data.capacity.models) row.fullTokens = row.remainingTokens = null;
    await h.answer(data);
    everyNumber(h, String(says));
    assert.match(ring(h), /上次剩余 46%/);
    assert.match(ring(h), says);
  }
});

test("a newer percentage is shown at once and the Tokens say what they were converted from", async () => {
  const h = await opened();
  const taken = h.now() - 30000, read = () => clock(taken, h.now());
  await h.tick(20000);
  await h.hears(live(reply(h, { read: 1000, left: 44 })));
  assert.equal(h.asking("quota-forecast"), 1, "the conversion is asked for");
  everyNumber(h, "before the conversion", { left: 44 });
  assert.match(ring(h), /官方剩余 44%/);
  assert.ok(ring(h).includes("（按 46% · " + read() + "）"));
  assert.ok(rows(h).includes("按 46% · " + read() + " 换算"));
  await h.answer(reply(h, { left: 44, tokens: 3800000 }));
  assert.match(ring(h), /官方剩余 44%[\s\S]*380\.00 万/);
  assert.doesNotMatch(ring(h), /按 46%/);
});

test("a real zero is shown at once and stays zero", async () => {
  const h = await opened();
  await h.tick(20000);
  await h.hears(live(reply(h, { read: 1000, left: 0 })));
  assert.match(ring(h), /官方剩余 0%/);
  await h.answer(reply(h, { left: 0, tokens: 0, phase: "exhausted" }));
  assert.match(ring(h), /官方剩余 0%[\s\S]*balance-primary"[^>]*>0</);
  await h.tick(minute);
  await h.fail(500);
  assert.match(ring(h), /官方剩余 0%[\s\S]*balance-primary"[^>]*>0</, "a zero is kept like any other number");
});

test("an answer without conversions leaves the last ones, dated", async () => {
  for (const without of [data => { data.capacity.models = []; }, data => { data.capacity.models[0].fullTokens = data.capacity.models[0].remainingTokens = null; }]) {
    const h = await opened();
    const taken = h.now() - 30000, read = () => clock(taken, h.now());
    await h.tick(minute);
    const data = reply(h);
    without(data);
    await h.answer(data);
    everyNumber(h, "no conversions");
    assert.ok(ring(h).includes("（按 46% · " + read() + "）"));
  }
});

test("a reset ends the numbers of the old period in words, and only then", async () => {
  const h = await opened({ resets: start + 40000 });
  await h.tick(39000);
  everyNumber(h, "a second before the reset");
  await h.tick(2000);
  assert.match(ring(h), /已重置，等新读数/);
  assert.match(ring(h), /重置前 [^<]*余 46%/, "the old percentage only appears as the one before the reset");
  assert.doesNotMatch(ring(h) + rows(h), /400\.00 万|官方剩余 46%|上次剩余/);
  assert.match(ring(h), /balance-feature[\s\S]*GPT-6\.2 Sol/, "the card stays where it was");
  assert.match(bill(h), /9,827\.61 credits/, "the paid balance has nothing to do with the period");
  await h.answer(reply(h, { left: 100, tokens: 8800000, resets: start + 6 * hour }));
  assert.match(ring(h), /官方剩余 100%[\s\S]*880\.00 万/);
  assert.doesNotMatch(ring(h), /重置前|已重置/);
});

test("two sources that differ by seconds about the end of a period do not end it", async () => {
  const h = await opened();
  await h.tick(20000);
  await h.hears(live(reply(h, { read: 1000, resets: start + 3 * hour + 7000 })));
  everyNumber(h, "another reset second");
  assert.doesNotMatch(ring(h), /已重置/);
});

test("the earlier of two ends of one period ends its numbers", async () => {
  const h = await opened({ resets: start + 40000 });
  await h.tick(10000);
  await h.hears(live(reply(h, { read: 1000, resets: start + 39000 })));
  await h.tick(28500);
  everyNumber(h, "before either of them");
  await h.tick(600);
  assert.match(ring(h), /已重置，等新读数/);
  assert.doesNotMatch(ring(h) + rows(h), /400\.00 万|官方剩余 46%|上次剩余/);
});

test("another account never sees the numbers of the one before", async () => {
  const h = await opened();
  await h.tick(20000);
  await h.hears(live(reply(h, { read: 1000, account: "scope-b", left: 88 })));
  assert.match(ring(h), /官方剩余 88%/);
  assert.doesNotMatch(ring(h) + rows(h) + bill(h), /46%|400\.00 万|9,827\.61|2,345 Token/);
  await h.answer(reply(h, { account: "scope-b", left: 88, tokens: 7000000 }));
  assert.match(ring(h), /官方剩余 88%[\s\S]*700\.00 万/);
});

// What the browser kept of the last look, for a page that is opened again.
const shelf = kept => ({ kept, take(name) { return name === "codex-forecast" && this.kept ? structuredClone(this.kept) : null; },
  put(name, data) { assert.equal(name, "codex-forecast"); this.kept = data; } });
async function reopened(last, away) {
  const h = page(), kept = shelf(last(h));
  await h.tick(away);
  h.reopen(kept);
  await settle();
  return { h, kept };
}

test("a page that is opened again shows its last numbers at once, by their time, until the new ones are there", async () => {
  const { h, kept } = await reopened(reply, 20 * minute);
  const read = () => clock(start - 30000, h.now());
  assert.equal(h.asking("quota-forecast"), 1);
  for (const wait of [0, 1000, 27000]) {
    await h.tick(wait);
    everyNumber(h, "after " + wait + " ms more");
    assert.match(ring(h), /上次剩余 46%/, "it is not called the current one");
    assert.ok(ring(h).includes(read() + " 读数 · 等新读数"));
    assert.ok(bill(h).includes("以下为 " + clock(start, h.now()) + " 的读数"));
  }
  await h.answer(reply(h, { left: 40, tokens: 3500000 }));
  assert.match(ring(h), /官方剩余 40%[\s\S]*350\.00 万/);
  assert.doesNotMatch(ring(h) + rows(h) + bill(h), /46%|400\.00 万|以下为/);
  assert.equal(kept.kept.window.remainingPercent, 40, "the next look starts from here");
});

test("a page that is opened again after a reset, on another account or with an unusable copy shows none of the old numbers as current", async () => {
  const reset = await reopened(h => reply(h, { resets: start + 5 * minute }), 20 * minute);
  assert.match(ring(reset.h), /已重置，等新读数/);
  assert.match(ring(reset.h), /重置前 [^<]*余 46%/);
  assert.doesNotMatch(ring(reset.h) + rows(reset.h), /400\.00 万|官方剩余 46%|上次剩余/);
  const other = await reopened(reply, 20 * minute);
  await other.h.hears(live(reply(other.h, { read: 1000, account: "scope-b", left: 88 })));
  assert.match(ring(other.h), /官方剩余 88%/);
  assert.doesNotMatch(ring(other.h) + rows(other.h) + bill(other.h), /46%|400\.00 万|9,827\.61/);
  for (const copy of [null, {}, { ...reply(page()), schemaVersion: 1 }]) {
    const { h } = await reopened(() => copy, minute);
    assert.doesNotMatch(ring(h) + rows(h), /\d%|万/);
    await h.answer(reply(h));
    everyNumber(h, "its own answer");
  }
});

test("another scope of the service keeps the numbers until a reading names the account", async () => {
  for (const other of [false, true]) {
    const h = await opened();
    h.resetForecastScope();
    await settle();
    everyNumber(h, "right after the change");
    assert.match(badge(h), /正在确认账户/);
    await h.tick(5000);
    assert.match(badge(h), /账户范围未确认/);
    everyNumber(h, "five seconds later");
    await h.hears(live(reply(h, { read: 1000, ...(other ? { account: "scope-b", left: 88 } : {}) })));
    if (other) assert.doesNotMatch(ring(h) + rows(h) + bill(h), /46%|400\.00 万|9,827\.61/);
    else {
      everyNumber(h, "the same account");
      assert.doesNotMatch(badge(h) + ring(h), /确认/);
    }
  }
});

test("another plan of the same account ends the conversion, not the paid balance", async () => {
  const h = await opened();
  await h.tick(20000);
  await h.hears(live(reply(h, { read: 1000, plan: "plus", left: 90 })));
  assert.match(ring(h), /官方剩余 90%/);
  assert.match(ring(h), /套餐已变，等新换算/);
  assert.doesNotMatch(ring(h) + rows(h), /400\.00 万/);
  assert.match(bill(h), /9,827\.61 credits/);
});

test("a page that never had a number says so, step by step, and invents none", async () => {
  const h = page();
  h.openForecast();
  await settle();
  assert.match(ring(h), /正在读取容量/);
  await h.tick(1000);
  assert.match(ring(h), /仍在读取容量/);
  await h.tick(4000);
  assert.match(ring(h), /未收到本次读数，继续更新/);
  assert.doesNotMatch(ring(h) + rows(h), /\d%|\d 万/);
  await h.fail(500);
  assert.equal(badge(h), "读取失败");
  assert.match(ring(h), /容量读取失败[\s\S]*data-retry-forecast/);
  await h.tick(minute);
  await h.answer(reply(h));
  everyNumber(h, "the first answer");
});
