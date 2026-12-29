// "整轮与剩余容量" on the Claude page keeps what it has shown for an account. Its request runs every half
// minute and with every new reading; none of that may empty the card.
import assert from "node:assert/strict";
import test, { beforeEach, afterEach, mock } from "node:test";
import { createClaudeForecast } from "../../src/TokenScope.App/wwwroot/claude-forecast.js";

const start = Date.parse("2026-12-21T21:00:00.000Z"), minute = 60000, hour = 3600000;
beforeEach(() => mock.timers.enable({ apis: ["setTimeout", "Date"], now: start }));
afterEach(() => mock.timers.reset());
const iso = (delta = 0) => new Date(Date.now() + delta).toISOString();
const settle = async () => { for (let i = 0; i < 6; i++) await new Promise(resolve => setImmediate(resolve)); };
const clock = at => new Intl.DateTimeFormat("zh-CN", { hour: "2-digit", minute: "2-digit", hourCycle: "h23" }).format(Date.parse(at));

const pool = (scope, left, change = {}) => ({ limitScope: scope, windowKey: "limit:" + scope, source: "claude_config_cache", isActive: true,
  state: "observed", observedAt: iso(-20000), resetsAt: new Date(start + (scope === "five_hour" ? 2 : 90) * hour).toISOString(),
  percent: 100 - left, usedPercent: 100 - left, fullPercent: 100, remainingPercent: left, capacityState: "active", ...change });
const without = (scope, state) => pool(scope, 0, { percent: null, usedPercent: null, fullPercent: null, remainingPercent: null,
  capacityState: state, capacityDetail: state === "inactive" ? "此池未生效" : null });
const facts = (tokens = 4321) => ({ from: iso(-24 * hour), to: iso(), keepWarmCalls: 7, keepWarmEstimatedUsd: 1.25,
  verifiedCreditsTokens: tokens, models: [], weeklyScopedShares: [], poolDeltas: [] });

const accounts = { personal: "a", school: "b", other: "d" };
const link = (name, change = {}) => ({ status: "verified", accountKey: accounts[name].repeat(10), orgKey: accounts[name].repeat(8), plan: "max", tier: "x20", ...change });
function overview(readings, { scope, usage = facts(), links = {} } = {}) {
  const accountModels = Object.entries(readings).map(([name, pools]) => ({ accountKey: accounts[name].repeat(64), label: name,
    identityMap: links[name] ?? link(name), quota: { status: "observed", pools }, recorded24h: usage }));
  return { generatedAt: usage?.to ?? iso(), capacityMethod: "claude.capacity.v1", quotaSummary: { collectorState: "watching", replayPending: false },
    accountScope: scope ? accounts[scope].repeat(64) : accountModels.length === 1 ? accountModels[0].accountKey : "all", accountModels, canCalibrateAccount: true };
}
// What the service answers about the readings of one overview.
function answer(of, at = iso()) {
  const head = { provider: "claude", schemaVersion: 3, methodVersion: "claude.capacity.v1", mode: "as_of", generatedAt: at, recordedThrough: at };
  const rows = of.accountModels.filter(row => of.accountScope === "all" || row.accountKey === of.accountScope).map(row => {
    const { status, ...account } = row.identityMap;
    return { ...head, account: { status: "verified", ...account }, pools: structuredClone(row.quota.pools), basisText: "没有套餐与 Token 的兑换率。" };
  });
  return of.accountScope === "all" ? { ...head, accounts: rows } : rows[0];
}

function card(shelf) {
  const nodes = new Map(), asked = [];
  const node = id => nodes.get(id) ?? nodes.set(id, { textContent: "", innerHTML: "", attributes: {}, setAttribute(name, value) { this.attributes[name] = value; }, replaceChildren() { this.innerHTML = ""; } }).get(id);
  const root = { dataset: {}, querySelector: node };
  const ui = createClaudeForecast(root, path => new Promise((resolve, reject) => asked.push({ path, resolve, reject })), () => true, shelf);
  return {
    ui, asked, root,
    get body() { return node("#claude-forecast-body").innerHTML; },
    get status() { return node("#claude-forecast-status").textContent; },
    get button() { return node("#claude-forecast-refresh").textContent; },
    async sees(data, force) { void ui.update(data, force); await settle(); },
    async answers(data) { asked.shift().resolve(data); await settle(); },
    async fails(status) { asked.shift().reject(Object.assign(new Error("failed"), status ? { status } : {})); await settle(); },
    async tick(ms) { mock.timers.tick(ms); await settle(); },
  };
}
async function opened(readings = { personal: [pool("five_hour", 94), pool("weekly_all", 71)] }, shelf) {
  const c = card(shelf), data = overview(readings);
  await c.sees(data);
  await c.answers(answer(data));
  return c;
}
const holds = (c, when, { five = 94, week = 71 } = {}) => {
  assert.match(c.body, new RegExp("5 小时额度[\\s\\S]*剩余 " + five + "%[\\s\\S]*7 天额度[\\s\\S]*剩余 " + week + "%"), when + ": both percentages");
  assert.match(c.body, /近 24 小时 · 已核记录[\s\S]*保活 7 次[\s\S]*4,321 Token/, when + ": the day's record");
  assert.doesNotMatch(c.body, /cf-skeleton|正在核对|正在读取|缺少同账户/, when);
};

test("a new reading does not empty the card while its answer is awaited", async () => {
  const c = await opened();
  holds(c, "read");
  await c.tick(10000);
  const next = overview({ personal: [pool("five_hour", 93), pool("weekly_all", 70.8)] });
  await c.sees(next);
  assert.equal(c.asked.length, 1, "the new reading is asked for at once");
  holds(c, "while it is asked for");
  assert.match(c.status, /^已核对账户与额度池/, "an ordinary refresh is not announced");
  assert.equal(c.button, "刷新额度");
  await c.answers(answer(next));
  holds(c, "answered", { five: 93, week: 70.8 });
});

test("the day's record stays between two answers, and an incomplete overview leaves the last one with its time", async () => {
  const c = await opened();
  const until = iso();
  await c.tick(10000);
  await c.sees(overview({ personal: [pool("five_hour", 94, { observedAt: iso(-30000) }), pool("weekly_all", 71, { observedAt: iso(-30000) })] }));
  holds(c, "an overview with the same readings");
  assert.doesNotMatch(c.body, /已核记录 · 截至/, "its own record is complete");
  await c.sees(overview({ personal: [pool("five_hour", 94, { observedAt: iso(-30000) }), pool("weekly_all", 71, { observedAt: iso(-30000) })] }, { usage: null }));
  holds(c, "an overview without a record");
  assert.match(c.body, new RegExp("已核记录 · 截至 " + clock(new Date(Date.parse(until) + 10000).toISOString())));
});

test("an answer that takes 20 seconds leaves the numbers and says how the wait goes", async () => {
  const c = await opened();
  await c.tick(20000);
  const next = overview({ personal: [pool("five_hour", 92), pool("weekly_all", 70)] });
  await c.sees(next);
  for (const [ms, says] of [[900, /^已核对账户与额度池 · \S+ \S+$/], [100, /更新中$/], [4000, /^更新较慢，上次核实于 /], [15000, /^更新较慢/]]) {
    await c.tick(ms);
    holds(c, "after " + ms + " ms more");
    assert.match(c.status, says);
  }
  await c.answers(answer(next));
  holds(c, "answered", { five: 92, week: 70 });
  assert.match(c.status, /^已核对账户与额度池/);
});

test("readings that change faster than the answers arrive still reach the card", async () => {
  const c = await opened();
  let left = 94;
  for (let i = 0; i < 4; i++) {
    await c.tick(10000);
    const now = overview({ personal: [pool("five_hour", --left), pool("weekly_all", 71)] });
    await c.sees(now);
    await c.tick(10000);
    await c.sees(overview({ personal: [pool("five_hour", --left), pool("weekly_all", 71)] }));
    assert.equal(c.asked.length, 1, "one request at a time");
    await c.answers(answer(now));
    holds(c, "round " + i, { five: left + 1 });
    assert.equal(c.asked.length, 1, "the readings that came meanwhile are asked for at once");
    c.asked.shift().reject(new Error("dropped"));
    await settle();
  }
});

test("failures keep the numbers, the third in a row says so, and an ended service is named", async () => {
  const c = await opened();
  const same = () => overview({ personal: [pool("five_hour", 94, { observedAt: iso(-20000) }), pool("weekly_all", 71)] });
  for (const says of [/^更新失败 · 额度读取失败/, /^更新失败/, /^连续 3 次失败 · /]) {
    await c.tick(minute);
    await c.sees(same());
    await c.fails();
    holds(c, String(says));
    assert.match(c.status, says);
    assert.match(c.status, /上次核实于 /);
    assert.equal(c.button, "重试额度");
  }
  await c.tick(minute);
  await c.sees(same());
  await c.fails(401);
  assert.match(c.status, /^连接中断 · /);
  assert.match(c.body, /上次剩余 94%[\s\S]*读数 · 连接中断/);
  const back = same();
  await c.sees(back);
  await c.answers(answer(back));
  holds(c, "answered again");
  assert.doesNotMatch(c.body + c.status, /失败|连接中断|上次/);
});

test("when the account's ledger cannot be read the card keeps the last quota", async () => {
  const c = await opened();
  c.ui.fail("账户读取失败，请重试原生账本。");
  holds(c, "ledger failed");
  assert.match(c.status, /账户读取失败/);
});

test("a reading of a quarter of an hour ago stays as the last one", async () => {
  const c = await opened();
  const read = clock(iso(-20000));
  await c.tick(15 * minute);
  holds(c, "expired");
  assert.match(c.body, /上次剩余 94%[\s\S]*读数 · 等新读数/);
  assert.ok(c.body.includes(read), "with the time it was read");
  assert.doesNotMatch(c.body, /<b>剩余 94%/, "not as the current one");
});

test("a reset ends one pool in words and leaves the other alone", async () => {
  const c = await opened({ personal: [pool("five_hour", 94, { resetsAt: new Date(start + 30000).toISOString() }), pool("weekly_all", 71)] });
  await c.tick(29000);
  holds(c, "a second before");
  await c.tick(1000);
  assert.match(c.body, /5 小时额度[\s\S]*已重置，等新读数[\s\S]*重置前余 94%/);
  assert.match(c.body, /7 天额度[\s\S]*<b>剩余 71%/);
  // The service knows of the reset and has no reading yet.
  const waiting = overview({ personal: [without("five_hour", "reset_pending"), pool("weekly_all", 71)] });
  await c.sees(waiting);
  await c.answers(answer(waiting));
  assert.match(c.body, /已重置，等新读数[\s\S]*重置前余 94%/);
  const next = overview({ personal: [pool("five_hour", 100, { resetsAt: new Date(start + 5 * hour).toISOString() }), pool("weekly_all", 71)] });
  await c.sees(next);
  await c.answers(answer(next));
  holds(c, "the new period", { five: 100 });
  assert.doesNotMatch(c.body, /重置前|已重置/);
});

test("after its reset a shared pool that is no longer listed waits for a reading; that of one model is given up", async () => {
  const end = new Date(start + 30000).toISOString();
  const c = await opened({ personal: [pool("five_hour", 94, { resetsAt: end }), pool("weekly_all", 71), pool("weekly_opus", 33, { resetsAt: end })] });
  await c.tick(40000);
  const left = overview({ personal: [pool("weekly_all", 71)] });
  await c.sees(left);
  await c.answers(answer(left));
  assert.match(c.body, /7 天额度[\s\S]*<b>剩余 71%/);
  assert.match(c.body, /5 小时额度[\s\S]*已重置，等新读数[\s\S]*重置前余 94%/);
  assert.doesNotMatch(c.body, /Opus/);
});

test("a pool that comes without a percentage keeps the last one; one that is switched off does not", async () => {
  const c = await opened();
  const gap = overview({ personal: [without("five_hour", "unavailable"), pool("weekly_all", 71)] });
  await c.sees(gap);
  await c.answers(answer(gap));
  holds(c, "no percentage");
  assert.match(c.body, /上次剩余 94%/);
  const off = overview({ personal: [without("five_hour", "inactive"), pool("weekly_all", 71)] });
  await c.sees(off);
  await c.answers(answer(off));
  assert.match(c.body, /此池未生效/);
  assert.doesNotMatch(c.body, /94%/);
});

test("a real zero is shown and kept like any number", async () => {
  const c = await opened({ personal: [pool("five_hour", 0), pool("weekly_all", 71)] });
  assert.match(c.body, /<b>剩余 0%/);
  await c.tick(minute);
  await c.sees(overview({ personal: [pool("five_hour", 0, { observedAt: iso(-80000) }), pool("weekly_all", 71, { observedAt: iso(-80000) })] }));
  await c.fails();
  assert.match(c.body, /<b>剩余 0%/);
});

test("another account shows its own numbers only, at once if it was shown before", async () => {
  const both = { personal: [pool("five_hour", 94), pool("weekly_all", 71)], school: [pool("five_hour", 33), pool("weekly_all", 12)] };
  const c = card(), personal = overview(both, { scope: "personal" }), school = overview(both, { scope: "school" });
  await c.sees(personal);
  await c.answers(answer(personal));
  c.ui.clear("正在读取所选账户");
  await c.sees(school);
  assert.doesNotMatch(c.body, /94%|71%/, "nothing of the account before");
  assert.match(c.body, /正在读取/);
  await c.answers(answer(school));
  assert.match(c.body, /剩余 33%[\s\S]*剩余 12%/);
  c.ui.clear("正在读取所选账户");
  c.ui.show(personal);
  holds(c, "chosen again, before the ledger has answered");
  assert.equal(c.asked.length, 0, "which asks for nothing");
  await c.sees(personal);
  holds(c, "back to the first");
  assert.doesNotMatch(c.body, /33%|12%/);
  assert.equal(c.asked.length, 1, "and it is read again");
  c.ui.clear("正在读取所选账户");
  c.ui.show(overview({ other: [pool("five_hour", 50)] }));
  assert.match(c.status, /正在读取所选账户/, "one that was never shown waits for the ledger");
});

test("the same handle with another organization or plan starts anew; a link that is missing for a moment does not", async () => {
  for (const change of [{ orgKey: "c".repeat(8) }, { plan: "pro" }]) {
    const c = await opened();
    await c.sees(overview({ personal: [pool("five_hour", 50), pool("weekly_all", 40)] }, { links: { personal: link("personal", change) } }));
    assert.doesNotMatch(c.body, /94%|71%/);
  }
  const c = await opened();
  await c.sees(overview({ personal: [pool("five_hour", 94), pool("weekly_all", 71)] }, { links: { personal: { status: "unlinked" } } }));
  assert.match(c.body, /上次剩余 94%[\s\S]*读数 · 待核对[\s\S]*上次剩余 71%/);
  assert.match(c.status, /关联待核对/);
});

test("one of two accounts that an answer leaves out keeps its numbers", async () => {
  const both = { personal: [pool("five_hour", 94), pool("weekly_all", 71)], school: [pool("five_hour", 33), pool("weekly_all", 12)] };
  const c = card(), data = overview(both);
  await c.sees(data);
  await c.answers(answer(data));
  await c.tick(minute);
  const next = overview({ personal: [pool("five_hour", 90), pool("weekly_all", 70)], school: [pool("five_hour", 33), pool("weekly_all", 12)] });
  await c.sees(next);
  const half = answer(next);
  half.accounts.pop();
  await c.answers(half);
  assert.match(c.body, /剩余 90%[\s\S]*剩余 70%[\s\S]*剩余 33%[\s\S]*剩余 12%/);
});

test("an account that never had a number says what is going on and invents none", async () => {
  const c = card(), data = overview({ personal: [pool("five_hour", 94), pool("weekly_all", 71)] }, { usage: null });
  await c.sees(data);
  assert.match(c.status, /^正在读取/);
  await c.tick(1000);
  assert.match(c.status, /^仍在读取/);
  await c.tick(4000);
  assert.match(c.status, /^未收到本次读数，继续更新/);
  await c.fails();
  assert.match(c.status, /^额度读取失败/);
  assert.doesNotMatch(c.body, /\d%/);
  await c.sees(data);
  await c.answers(answer(data));
  assert.match(c.body, /剩余 94%[\s\S]*剩余 71%/);
});

test("a card that is opened again shows its last numbers at once, by their time, until the new ones are there", async () => {
  // What the browser keeps is text.
  let text = "null";
  const shelf = { last: name => name === "claude-forecast" ? { data: JSON.parse(text), at: 0, current: false } : null,
    put(name, data) { assert.equal(name, "claude-forecast"); text = JSON.stringify(data); } };
  const last = overview({ personal: [pool("five_hour", 94), pool("weekly_all", 71)] });
  await opened(undefined, shelf);
  mock.timers.tick(20 * minute);
  const c = card(shelf);
  await c.sees(last);
  holds(c, "before any answer");
  assert.match(c.body, /上次剩余 94%[\s\S]*读数 · 等新读数[\s\S]*上次剩余 71%/);
  await c.tick(20000);
  holds(c, "after 20 seconds");
  const next = overview({ personal: [pool("five_hour", 90), pool("weekly_all", 70)] });
  await c.sees(next);
  await c.answers(answer(last));
  await c.answers(answer(next));
  assert.match(c.body, /<b>剩余 90%[\s\S]*<b>剩余 70%/);
  assert.doesNotMatch(c.body, /94%|71%|上次/);
  for (const change of [{ orgKey: "c".repeat(8) }, { plan: "pro" }]) {
    const other = card(shelf);
    await other.sees(overview({ personal: [pool("five_hour", 50), pool("weekly_all", 40)] }, { links: { personal: link("personal", change) } }));
    assert.doesNotMatch(other.body, /90%|70%/, "an account that belongs elsewhere now");
  }
});
