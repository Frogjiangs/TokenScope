// The ledger part of the Claude page keeps what it has shown for an account: the pools, the 48 hours, the periods,
// the window, the chart and the sessions. An answer that is late, fails or lacks a part takes none of it away.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { runInNewContext } from "node:vm";
import * as t3 from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import * as quota from "../../src/TokenScope.App/wwwroot/quota-figures.js";

import { ACCOUNT_LABELS } from "../../src/TokenScope.App/wwwroot/glance-shell.js";

const shared = { ...t3, ...quota, ACCOUNT_LABELS };

const source = await readFile(new URL("../../src/TokenScope.App/wwwroot/providers.js", import.meta.url), "utf8");
function cut(from, to) {
  const a = source.indexOf(from), b = source.indexOf(to, a);
  assert.ok(a >= 0 && b > a, from);
  return source.slice(a, b);
}
const code = cut("const claudeRefreshMilliseconds", "\n") + "\n" + cut("function escapeHtml(", "// ---------------------------------------------------------------- switch")
  + cut("// ------------------------------------------------------------ Claude Code", 'document.addEventListener("visibilitychange"');

const minute = 60000, hour = 60 * minute, noon = Date.parse("2026-12-21T17:00:00Z");
const key = { school: "a".repeat(64), personal: "b".repeat(64) }, label = { school: "机构", personal: "个人" };
const at = time => new Date(time).toLocaleTimeString("zh-CN", { hour: "2-digit", minute: "2-digit" });
const settle = async () => { for (let i = 0; i < 6; i++) await new Promise(resolve => setImmediate(resolve)); };
const plain = html => html.replace(/<[^>]*>/g, " ").replaceAll("&gt;", ">").replaceAll("&lt;", "<").replace(/\s+/g, " ").trim();

// What the browser kept of the last look, for a page that is opened again. `current` is false when the service was
// started anew or a login changed since then.
const ledger = "claude-overview:current";
const shelf = (kept = {}, current = true) => ({ kept, last: name => name in kept ? structuredClone({ data: kept[name], at: 0, current }) : null,
  put(name, value) { kept[name] = JSON.parse(JSON.stringify(value)); } });

function page({ from = noon, lastReplies = null, provider = "claude" } = {}) {
  let now = from, last = 0;
  const iso = (delta = 0) => new Date(now + delta).toISOString();
  class Clock extends Date {
    constructor(...from) { super(...(from.length ? from : [now])); }
    static now() { return now; }
  }
  const nodes = new Map(), timers = new Map(), asked = [];
  class Node {
    constructor(name) { Object.assign(this, { name, innerHTML: "", dataset: {}, style: {}, value: "", listeners: {}, attributes: {}, hidden: false }); }
    get textContent() { return plain(this.innerHTML); }
    set textContent(value) { this.innerHTML = String(value).replaceAll("<", "&lt;"); }
    get children() { return this.innerHTML ? [this] : []; }
    get nextElementSibling() { return node(this.name + " button"); }
    get valueAsNumber() { return Number(this.value); }
    classList = { toggle() {}, add() {}, remove() {} };
    setAttribute(name, value) { this.attributes[name] = String(value); }
    getAttribute(name) { return this.attributes[name] ?? null; }
    removeAttribute(name) { delete this.attributes[name]; if (name === "data-account-scope") delete this.dataset.accountScope; }
    toggleAttribute(name, on) { if (on) this.attributes[name] = ""; else delete this.attributes[name]; }
    addEventListener(type, work) { this.listeners[type] = work; }
    dispatchEvent(event) { this.listeners[event.type]?.(event); }
    querySelector() { return null; }
    querySelectorAll() { return ["#claude-buckets", "#claude-pages"].includes(this.name) ? [node(this.name + " 0"), node(this.name + " 1")] : []; }
    reset() {} focus() {} scrollIntoView() {}
  }
  const node = name => nodes.get(name) ?? nodes.set(name, new Node(name)).get(name);
  const state = { provider, claudeOverview: null, claudeAccount: "current", claudeRequest: 0, claudeTimeline: null, claudeSessions: null,
    claudeError: null, claudeTimer: null, claudeSelection: 0, claudeRange: { hours: 24, bucket: 15, window: false }, budgetFormDirty: false };
  const form = [new Node("percent"), new Node("budget")];
  const run = runInNewContext(code + "\n({ refreshClaude, readClaudeAhead, initializeClaudeControls, look: typeof lookAtClaude === 'function' ? lookAtClaude : () => {}, end: typeof endClaudeLook === 'function' ? endClaudeLook : () => {} })", {
    ...shared, providerState: state, viewMode: "full", $: node, Date: Clock, URLSearchParams, Event, lastReplies, t3Dashboard: null, readToken: () => "token",
    document: { hidden: false, activeElement: null, querySelectorAll: selector => selector.includes("calibration") ? form : [] },
    api: path => new Promise((resolve, reject) => asked.push({ path, resolve, reject })),
    setTimeout: (work, ms) => { timers.set(++last, { at: now + ms, work }); return last; }, clearTimeout: id => timers.delete(id),
  });
  node("#claude-account-scope").value = "current";
  run.initializeClaudeControls();

  const counts = (tokens, messages) => ({ messages, totalTokens: tokens, inputTokens: tokens, outputTokens: 0, cacheWrite5mTokens: 0,
    cacheWrite1hTokens: 0, cacheWriteTokens: 0, cacheReadTokens: 0, subagentTokens: 0, subagentMessages: 0, costUsd: tokens / 1e6, sessions: 2 });
  // Each part has a number of its own, ten times as large for the second account.
  const size = { school: 1, personal: 10 };
  const rolling = (name, hours, tokens) => ({ accountScope: key[name], scope: "main_and_subagents", status: "observed", from: iso(-hours * hour),
    to: iso(), generatedAt: iso(), totals: counts(tokens, 9), models: [{ model: "claude-opus-5-6", label: "Claude Opus 5.6", totals: counts(tokens, 9) }] });
  const pool = (scope, left, change = {}) => ({ limitScope: scope, windowKey: "limit:" + scope, source: "claude_config_cache", isActive: true,
    state: "observed", observedAt: iso(-20000), resetsAt: new Date(noon + (scope === "five_hour" ? 2 : 90) * hour).toISOString(), percent: 100 - left,
    usedPercent: 100 - left, fullPercent: 100, remainingPercent: left, capacityState: "active", ...change });
  const row = (name, pools, change = {}) => ({ accountKey: key[name], label: label[name], isCurrent: name === "school", totals: counts(5550000 * size[name], 55),
    identityMap: { status: "verified", accountKey: name, orgKey: name, plan: "max", tier: "x20" }, quota: { status: "observed", pools }, ...change });
  const pools = { school: () => [pool("five_hour", 94), pool("weekly_all", 71), pool("weekly_opus", 33)], personal: () => [pool("five_hour", 82), pool("weekly_all", 64)] };
  function overview(name = "school", { school = pools.school(), personal = pools.personal(), ...change } = {}) {
    const n = size[name];
    return { generatedAt: iso(), capacityMethod: "claude.capacity.v1", accountScope: key[name], canCalibrateAccount: true, budgets: {}, limits: {},
      collector: { state: "watching", projectRoots: ["D:/one/projects", "D:/two/projects"], filesTracked: 3, lastScanAt: iso() },
      coverage: { unreadFiles: { claudeRootsMissing: 0 }, sources: [] },
      quotaSummary: { collectorState: "watching", replayPending: false, lastPassAt: iso() },
      accountModels: [row("school", school), row("personal", personal)],
      rolling48HoursExact: rolling(name, 48, 1110000 * n), rolling24HoursExact: rolling(name, 24, 2220000 * n), rolling1HoursExact: rolling(name, 1, 330000 * n),
      periods: [{ key: "today", label: "今日", totals: counts(4440000 * n, 44) }, { key: "7d", label: "近 7 天", totals: counts(6660000 * n, 66) }],
      models: [{ model: "claude-opus-5-6", label: "Claude Opus 5.6", totals: counts(7770000 * n, 77), tokenShare: 1, priced: true, costPerMillionTokens: 1 }],
      activeBlock: { start: iso(-hour), end: new Date(noon + 2 * hour).toISOString() }, fiveHour: { usedTokens: 880001 * n, usedUsd: 8 },
      weekly: { usedTokens: 9990001 * n, usedUsd: 99 }, recentBlocks: [], observedRates7d: [], desktopQuota: { observedAt: iso(-minute), fiveHourPercent: 6, sevenDayPercent: 29 },
      overlap: { range: "7d", from: iso(-168 * hour), to: iso(), timeZone: shared.localZone(), claudeTokens: { confirmed: 1230001 * n, unverified: {} } }, ...change };
  }
  const timeline = (name, { hours = 24, bucket = 15 } = {}) => ({ accountScope: key[name], mode: "range", generatedAt: iso(), start: iso(-hours * hour), end: iso(),
    bucketMinutes: bucket, windows: [], series: [{ model: "claude-opus-5-6", label: "Claude Opus 5.6", totalTokens: 45670 * hours * size[name], costUsd: 1,
      points: [{ bucketStart: iso(-2 * hour), totalTokens: 45670 * hours * size[name], messages: 3 }] }] });
  const sessions = name => ({ accountScope: key[name], generatedAt: iso(), total: 3 * size[name], sessions: [{ sessionId: name, title: label[name] + "的会话", project: "p",
    models: ["Claude Opus 5.6"], prompts: 1, messages: 2, totals: counts(3210000 * size[name], 2), lastAt: iso() }] });

  const waiting = part => asked.filter(one => one.path.includes("/claude/" + part));
  const take = (part, done) => { const one = waiting(part)[0]; assert.ok(one, "a request for " + part); asked.splice(asked.indexOf(one), 1); done(one); return settle(); };
  const p = {
    state, iso, pool, accountRow: row, rolling, overview, timeline, sessions, waiting, form,
    text: name => node("#claude-" + name).textContent,
    html: name => node("#claude-" + name).innerHTML,
    flag: (name, attribute) => attribute in node("#claude-" + name).attributes,
    freshness: () => node("#provider-freshness").textContent,
    async pass(ms) {
      const until = now + ms;
      for (;;) {
        const due = [...timers].filter(([, timer]) => timer.at <= until).sort((a, b) => a[1].at - b[1].at)[0];
        if (!due) break;
        timers.delete(due[0]);
        now = due[1].at;
        due[1].work();
        await settle();
      }
      now = until;
      await settle();
    },
    answers: (data, part = "overview") => take(part, one => one.resolve(data)),
    fails: (status, part = "overview") => take(part, one => one.reject(Object.assign(new Error("failed"), status ? { status } : {}))),
    // The next round, ten seconds later.
    async round(make) { await p.pass(10000); if (make) await p.answers(make()); },
    async roundFails(status) { await p.pass(10000); await p.fails(status); },
    async details(name = "school", range) {
      while (waiting("timeline").length) await p.answers(timeline(name, range), "timeline");
      while (waiting("sessions").length) await p.answers(sessions(name), "sessions");
    },
    async open(make = () => overview()) { void run.refreshClaude({ force: true }); await settle(); await p.answers(make()); await p.details(); },
    refresh: () => { void run.refreshClaude({ force: true }); return settle(); },
    // The link of the card of an account.
    // `account` is what the card knows of it; `jumps` is each time that the page was sent to the tables or told not to wait.
    jumps: [],
    look(slot, account) { p.found = run.look({ slot, account, settled: there => p.jumps.push([slot, there]) }); return settle(); },
    listed: () => node("#claude-account-scope").value,
    // As the switch between the pages does it.
    leave() { run.end(); state.provider = "overview"; state.claudeRequest++; },
    enter() { state.provider = "claude"; void run.refreshClaude(); return settle(); },
    readAhead: () => run.readClaudeAhead(),
    async choose(value) { const select = node("#claude-account-scope"); select.value = value; select.dispatchEvent({ type: "change" }); await settle(); },
    async range(hours, bucket) {
      node("#claude-timeline-range").listeners.click({ target: { closest: () => ({ dataset: { hours: String(hours), bucket: String(bucket) } }) },
        currentTarget: { querySelectorAll: () => [] } });
      await settle();
    },
    // The rows of one account as "name | reading | reset | source".
    rows(name) {
      const pane = node("#claude-pools").innerHTML.split("<section").find(part => part.includes(label[name])) ?? "";
      return pane.split('<div class="claude-pool-row">').slice(1).map(part =>
        [...part.matchAll(/<(span|small)>([\s\S]*?)<\/\1>/g)].map(match => plain(match[2])).join(" | "));
    },
    row(name, first) { return p.rows(name).find(one => one.startsWith(first + " |")) ?? ""; },
  };
  return p;
}

const amounts = { school: { exact: /111 万/, day: /222 万/, hour: /33 万/, today: /444 万/, models: /777 万/, window: /880,001/, overlap: /1,230,001/, account: /555 万/, session: /321 万/, chart: /109\.6 万/ },
  personal: { exact: /1,110 万/, day: /2,220 万/, hour: /330 万/, today: /4,440 万/, models: /7,770 万/, window: /8,800,010/, overlap: /12,300,010/, account: /5,550 万/, session: /3,210 万/, chart: /1,096\.1 万/ } };
const places = { exact: "exact", day: "exact", hour: "exact", today: "periods", models: "models", window: "block", overlap: "overlap",
  account: "account-summary", session: "sessions-body", chart: "timeline-legend" };
function holds(p, when, { name = "school", without = [] } = {}) {
  for (const [part, amount] of Object.entries(amounts[name])) if (!without.includes(part)) assert.match(p.text(places[part]), amount, when + ": " + part);
}
const none = (p, when, name) => {
  for (const [part, amount] of Object.entries(amounts[name])) assert.doesNotMatch(p.text(places[part]), new RegExp("(^|[^\\d,.])" + amount.source), when + ": " + part);
};
const poolsHold = (p, when) => {
  assert.match(p.row("school", "5 小时额度"), /\| 余 94% · 已用 6% \|/, when);
  assert.match(p.row("school", "7 天额度"), /\| 余 71% · 已用 29% \|/, when);
  assert.match(p.row("school", "Opus 7 天额度"), /\| 余 33% · 已用 67% \|/, when);
  assert.match(p.row("personal", "5 小时额度"), /\| 余 82% · 已用 18% \|/, when);
};

test("an answer that takes 20 seconds leaves every number and says how the wait goes", async () => {
  const p = page();
  await p.open();
  holds(p, "opened");
  poolsHold(p, "opened");
  await p.round();
  assert.equal(p.waiting("overview").length, 1);
  assert.doesNotMatch(p.text("pools"), /更新/, "a short wait is not mentioned");
  await p.pass(1000);
  assert.match(p.text("pools"), new RegExp("核对于 " + at(noon) + " · 更新中"));
  await p.pass(4000);
  assert.match(p.text("pools"), /更新较慢/);
  await p.pass(15000);
  holds(p, "after 20 seconds");
  poolsHold(p, "after 20 seconds");
  await p.answers(p.overview("school", { school: [p.pool("five_hour", 90), p.pool("weekly_all", 70)] }));
  assert.match(p.row("school", "5 小时额度"), /余 90%/);
  assert.doesNotMatch(p.text("pools"), /更新/);
});

// The ledger names an account by its own label. Which one it is in the list of quota figures the service says with it.
test("an account row has the number of all other pages, and a limit that does not count has none", async t => {
  const figures = quota.createQuotaFigures({ now: () => noon + 60000 }), p = page();
  quota.pageFigures.current = figures;
  t.after(() => { quota.pageFigures.current = null; figures.dispose(); });
  const figure = (id, left, hold = null) => ({ id, provider: "anthropic", slot: id.split(".")[1], minutes: 10080, source: "claude_native", left,
    readAt: p.iso(-5000), staleAt: p.iso(890000), resetsAt: p.iso(90 * hour), hold });
  figures.take([figure("claude.personal.7d", 63.6), figure("claude.school.7d", 100, "inactive")]);
  const named = data => ({ ...data, accountModels: data.accountModels.map(row => ({ ...row, slot: row.accountKey === key.school ? "school" : "personal" })) });
  await p.open();
  assert.match(p.row("personal", "7 天额度"), /余 64%/, "an account that the service cannot place has its own readings");
  await p.round(() => named(p.overview()));
  assert.match(p.row("personal", "7 天额度"), /\| 余 63\.6% · 已用 36\.4% \|/);
  assert.equal(p.row("school", "7 天额度"), "", "the school account has no week (the user, 2026-12-16)");
  assert.match(p.row("school", "5 小时额度"), /余 94%/, "a limit without a figure has its own reading");
});

test("failed answers take nothing away; the third in a row and an ended service are named", async () => {
  const p = page();
  await p.open();
  await p.roundFails();
  holds(p, "one failure");
  poolsHold(p, "one failure");
  assert.match(p.text("read-status"), new RegExp("更新失败 · 账户用量读取失败 · 上次账本：机构 · " + at(noon)));
  assert.ok(p.form.every(field => field.disabled), "nothing is entered while the account cannot be read");
  await p.roundFails();
  await p.roundFails();
  assert.match(p.text("read-status"), /连续 3 次失败/);
  holds(p, "three failures");
  poolsHold(p, "three failures");
  await p.roundFails(401);
  assert.match(p.text("read-status"), /连接中断/);
  assert.match(p.row("school", "7 天额度"), new RegExp("上次余 71% · 已用 29% .* " + at(noon - 20000) + " 读数 · 连接中断"));
  holds(p, "the service ended");
  await p.round(() => p.overview());
  poolsHold(p, "read again");
  assert.doesNotMatch(p.text("read-status"), /失败|中断/);
});

test("a reading of a quarter of an hour ago and a reset are named on time, also while the answers fail", async () => {
  const p = page();
  await p.open(() => p.overview("school", { school: [p.pool("five_hour", 94, { resetsAt: p.iso(20 * minute) }), p.pool("weekly_all", 71)] }));
  for (let i = 0; i < 90; i++) await p.roundFails();
  assert.match(p.row("school", "5 小时额度"), new RegExp("上次余 94% · 已用 6% .* " + at(noon - 20000) + " 读数 · 等新读数"));
  assert.match(p.row("personal", "7 天额度"), /上次余 64%/);
  for (let i = 0; i < 30; i++) await p.roundFails();
  assert.match(p.row("school", "5 小时额度"), new RegExp("已重置，等新读数 · 重置前余 94% \\| 原定 " + at(noon + 20 * minute)));
  assert.match(p.row("school", "7 天额度"), /上次余 71%/, "the other pool goes on");
  holds(p, "after 20 minutes");
});

test("after its reset a pool that the source no longer lists waits for a reading, and the others stay", async () => {
  const p = page();
  await p.open(() => p.overview("school", { school: [p.pool("five_hour", 94, { resetsAt: p.iso(15000) }), p.pool("weekly_all", 71), p.pool("weekly_opus", 33, { resetsAt: p.iso(15000) })] }));
  await p.round(() => p.overview("school", { school: [p.pool("weekly_all", 71)] }));
  assert.match(p.row("school", "5 小时额度"), /上次余 94%/, "before the reset it is only missing");
  assert.match(p.row("school", "Opus 7 天额度"), /上次余 33%/);
  await p.round(() => p.overview("school", { school: [p.pool("weekly_all", 71)] }));
  assert.match(p.row("school", "5 小时额度"), /已重置，等新读数 · 重置前余 94%/);
  assert.doesNotMatch(p.text("pools"), /已用未报告|Opus/, "no invented gap; the pool of one model has been given up");
  assert.match(p.row("school", "7 天额度"), /\| 余 71%/);
  assert.match(p.row("personal", "5 小时额度"), /\| 余 82%/);
  await p.round(() => p.overview("school", { school: [p.pool("five_hour", 100, { resetsAt: p.iso(5 * hour) }), p.pool("weekly_all", 71)] }));
  assert.match(p.row("school", "5 小时额度"), /\| 余 100% · 已用 0% \|/);
});

test("a pool without a matched percentage keeps the last one and its reason; one that is switched off does not", async () => {
  const p = page();
  await p.open();
  const gap = (state, change = {}) => p.pool("weekly_all", 71, { remainingPercent: null, fullPercent: null, capacityState: state, ...change });
  await p.round(() => p.overview("school", { school: [p.pool("five_hour", 94), gap("missing_percent", { percent: null, usedPercent: null }), p.pool("weekly_opus", 33)] }));
  assert.match(p.row("school", "7 天额度"), new RegExp("上次余 71% · 已用 29% .* " + at(noon - 20000) + " 读数 · 等新读数"));
  await p.round(() => p.overview("school", { school: [p.pool("five_hour", 94), gap("conflict", { percent: 40 }), p.pool("weekly_opus", 33)] }));
  assert.match(p.row("school", "7 天额度"), new RegExp("上次余 71% · 原报 40%（" + at(noon) + "）.*来源不一致"));
  await p.round(() => p.overview("school", { school: [p.pool("five_hour", 94), gap("unverified", { percent: 30 }), p.pool("weekly_opus", 33)] }));
  assert.match(p.row("school", "7 天额度"), /上次余 70% · 已用 30%.*待核对/);
  // No reading of the account at all: the reason stands below its last numbers.
  await p.round(() => { const data = p.overview(); data.accountModels[0].quota = { status: "unavailable", detail: "尚未完成额度读数的首次核对。", pools: [] }; return data; });
  assert.match(p.text("pools"), /尚未完成额度读数的首次核对/);
  assert.deepEqual(p.rows("school").map(row => row.split(" | ")[1]), ["上次余 94% · 已用 6%", "上次余 70% · 已用 30%", "上次余 33% · 已用 67%"]);
  await p.round(() => p.overview("school", { school: [p.pool("five_hour", 94), gap("inactive", { state: "inactive", isActive: false, percent: 0 })] }));
  assert.match(p.row("school", "7 天额度"), /未生效 · 原报 0%/);
  assert.doesNotMatch(p.row("school", "7 天额度"), /7[01]%/);
  // The same handle with another plan has pools of its own.
  await p.round(() => { const data = p.overview("school", { school: [] }); data.accountModels[0].identityMap.plan = "pro"; return data; });
  assert.doesNotMatch(p.rows("school").join(), /94%|33%/);
});

test("a part that an answer lacks is the last one with its time; an empty one is an answer", async () => {
  const p = page();
  await p.open();
  await p.round(() => p.overview("school", { rolling48HoursExact: undefined, periods: [], models: undefined, activeBlock: undefined, fiveHour: undefined,
    weekly: undefined, overlap: undefined, desktopQuota: null }));
  holds(p, "parts are missing");
  assert.match(p.text("block"), /Claude 桌面版 .* 29%/);
  assert.match(p.text("read-status"), new RegExp("服务未返回近 48 小时原生分项.*近 48 小时、.*各周期用量.*为 " + at(noon) + " 的读数，等新读数"));
  assert.match(p.text("exact"), new RegExp("滚动 48 小时 · " + at(noon) + " 读数"));
  assert.ok(p.flag("exact", "data-stale"));
  await p.pass(3 * minute);
  // Still missing three minutes later: the time stays that of the numbers.
  await p.answers(p.overview("school", { rolling48HoursExact: { ...p.rolling("school", 48, 5), accountScope: key.personal } }));
  assert.match(p.text("exact"), new RegExp("滚动 48 小时 · " + at(noon) + " 读数 .*111 万"));
  assert.match(p.text("read-status"), new RegExp("账户或时间不匹配.*近 48 小时为 " + at(noon) + " 的读数"));
  const empty = hours => ({ ...p.rolling("school", hours, 0), status: "empty", totals: null, models: [] });
  await p.round(() => p.overview("school", { rolling1HoursExact: empty(1) }));
  assert.match(p.text("exact"), /近 60 分钟 没有原生响应/);
  await p.round(() => p.overview("school", { rolling1HoursExact: undefined }));
  assert.doesNotMatch(p.text("exact"), /33 万/, "an ended number does not come back");
});

test("while the ledger is read again its zeros replace nothing", async () => {
  const p = page();
  await p.open();
  const nothing = { messages: 0, totalTokens: 0, costUsd: 0, sessions: 0 };
  await p.round(() => {
    const data = p.overview("school", { collector: { state: "catching_up", projectRoots: ["D:/one/projects"], transcriptScanPending: true, lastScanAt: null },
      models: [], activeBlock: null, fiveHour: { usedTokens: 0, usedUsd: 0 }, weekly: { usedTokens: 0, usedUsd: 0 } });
    for (const hours of [48, 24, 1]) data[`rolling${hours}HoursExact`] = { ...p.rolling("school", hours, 0), status: "partial", totals: null, models: [], detail: "原生转录还在扫描，只统计已入账的响应。" };
    data.periods = data.periods.map(period => ({ ...period, totals: nothing }));
    data.accountModels = data.accountModels.map(row => ({ ...row, totals: nothing }));
    return data;
  });
  holds(p, "read again");
  assert.match(p.text("read-status"), new RegExp("正在回放原生响应 · 近 48 小时、.*为 " + at(noon) + " 的读数，等新读数"));
  await p.round(() => p.overview());
  holds(p, "done");
  assert.doesNotMatch(p.text("read-status"), /读数|回放/);
});

test("an account that only has calls Claude Code made on its own keeps their count while the ledger is read again", async () => {
  const p = page(), counts = totalTokens => ({ messages: 0, totalTokens, costUsd: totalTokens / 1e6, sessions: 0 });
  const only = (tokens, change) => { const data = p.overview("school", change);
    data.periods = data.periods.map(period => ({ ...period, totals: counts(tokens) }));
    data.accountModels = data.accountModels.map(row => ({ ...row, totals: counts(tokens) }));
    return data; };
  const again = { collector: { state: "catching_up", projectRoots: ["D:/one/projects"], transcriptScanPending: true, lastScanAt: null } };
  await p.open(() => only(7001));
  assert.match(p.text("periods"), /今日 7,001/);
  await p.round(() => only(0, again));
  assert.match(p.text("periods"), /今日 (已记 )?7,001/);
  await p.round(() => only(7302, again));
  assert.match(p.text("periods"), /今日 (已记 )?7,302/, "a newer count is taken");
  // One with calls of its own waits for those, too: what came first of the rest is not all.
  const q = page();
  await q.open();
  await q.round(() => only(7302, again));
  assert.match(q.text("periods"), /今日 (已记 )?444 万/);
});

test("a real zero takes the place of a number at once", async () => {
  const p = page();
  await p.open();
  await p.round(() => p.overview("school", { school: [p.pool("five_hour", 0), p.pool("weekly_all", 71)], rolling1HoursExact: p.rolling("school", 1, 0) }));
  assert.match(p.row("school", "5 小时额度"), /\| 余 0% · 已用 100% \|/);
  assert.match(p.text("exact"), /近 60 分钟 0 Token\/时/);
  await p.roundFails();
  assert.match(p.row("school", "5 小时额度"), /余 0%/, "and is kept like any number");
  assert.match(p.text("exact"), /近 60 分钟 0 Token\/时/);
});

test("another account never shows the numbers of the last one, and its own at once if it was open before", async () => {
  const p = page();
  await p.open();
  await p.choose(key.personal);
  none(p, "chosen", "school");
  assert.match(p.text("exact"), /正在读取所选账户/);
  poolsHold(p, "the pools are those of all accounts");
  assert.match(p.html("pools"), /data-selected="true">[\s\S]*?个人/);
  await p.pass(1000);
  assert.match(p.text("exact"), /仍在读取所选账户/);
  await p.pass(4000);
  assert.match(p.text("exact"), /未收到本次读数，继续更新/);
  await p.answers(p.overview("personal", { school: [p.pool("five_hour", 91), p.pool("weekly_all", 70)] }));
  none(p, "before its details", "school");
  await p.details("personal");
  holds(p, "personal", { name: "personal" });
  // Back to the first one: everything it showed, before any answer, but not its older pool readings.
  await p.choose(key.school);
  holds(p, "back");
  none(p, "back", "personal");
  assert.match(p.row("school", "5 小时额度"), /余 91%/, "an earlier answer brings no older reading back");
  assert.doesNotMatch(p.text("timeline-status") + p.text("sessions-status"), /等待账户确认|正在读取/);
  await p.fails();
  holds(p, "back, and the request failed");
});

const slotted = (p, name, change) => p.overview(name, { accountModels: ["school", "personal"].map(slot =>
  p.accountRow(slot, [p.pool("five_hour", 94), p.pool("weekly_all", 71)], { slot })), ...change });

test("the link of a card opens the tables of its own account, for this look only", async () => {
  const p = page();
  await p.open(() => slotted(p, "school"));
  assert.equal(p.text("recent-title"), "机构 · 各模型用量");
  await p.look("personal");
  assert.equal(p.text("recent-title"), "个人 · 各模型用量", "named before its numbers are there");
  none(p, "asked for", "school");
  assert.match(p.waiting("overview")[0].path, new RegExp("account=" + key.personal));
  await p.answers(slotted(p, "personal"));
  await p.details("personal");
  assert.equal(p.text("recent-title"), "个人 · 各模型用量");
  assert.match(p.text("exact-models"), /1,110 万/);
  // Leaving the page ends the look. The account that the page follows is the one it was.
  p.leave();
  assert.equal(p.state.claudeAccount, "current");
  await p.enter();
  assert.equal(p.text("recent-title"), "机构 · 各模型用量");
  assert.match(p.text("exact-models"), /48 小时 111 万/);
  none(p, "back", "personal");
  assert.match(p.waiting("overview")[0].path, /account=current/);
});

test("the card of the account that the page follows ends the look at the other one, and a pick stays", async () => {
  const p = page();
  await p.open(() => slotted(p, "school"));
  await p.look("school");
  assert.deepEqual([p.state.claudeAccount, p.waiting("overview").length], ["current", 0], "it is there already");
  await p.look("personal");
  await p.answers(slotted(p, "personal"));
  await p.look("school");
  assert.deepEqual([p.state.claudeAccount, p.text("recent-title")], ["current", "机构 · 各模型用量"]);
  await p.look("personal");
  await p.choose(key.personal);
  p.leave();
  assert.equal(p.state.claudeAccount, key.personal, "picked in the list, it is what the page follows");
});

test("a card that is clicked before the first answer gets its account as soon as the accounts are known", async () => {
  const p = page();
  void p.refresh();
  await p.look("personal");
  await p.answers(slotted(p, "school"));
  assert.equal(p.text("recent-title"), "个人 · 各模型用量");
  assert.match(p.waiting("overview")[0].path, new RegExp("account=" + key.personal));
});

// The last card that was clicked stands until its account can be told. Until then the tables on the page keep their name.
const nameless = (p, name = "school") => { const data = slotted(p, name); data.accountModels[1].slot = null; return data; };
test("a card whose account the ledger does not name yet leaves the page alone, and opens it with the answer that does", async () => {
  const p = page();
  await p.open(() => nameless(p));
  await p.look("personal");
  assert.deepEqual([p.found, p.text("recent-title"), p.waiting("overview").length, p.jumps.length], [false, "机构 · 各模型用量", 0, 0]);
  holds(p, "asked for, not known");
  await p.round(() => nameless(p));
  assert.deepEqual([p.text("recent-title"), p.jumps.length], ["机构 · 各模型用量", 0]);
  await p.round(() => slotted(p, "school"));
  assert.deepEqual([p.text("recent-title"), p.jumps, p.listed()], ["个人 · 各模型用量", [["personal", true]], key.personal], "the list says it at once");
  assert.match(p.waiting("overview")[0].path, new RegExp("account=" + key.personal));
  await p.answers(slotted(p, "personal"));
  assert.match(p.text("exact-models"), /1,110 万/);
  // The other card in the meantime takes its place, and so does a pick or leaving.
  const q = page();
  await q.open(() => nameless(q));
  await q.look("personal");
  await q.look("school");
  assert.deepEqual(q.jumps, [["personal", false], ["school", true]]);
  await q.round(() => slotted(q, "school"));
  assert.equal(q.text("recent-title"), "机构 · 各模型用量");
  await q.round(() => nameless(q));
  await q.look("personal");
  q.leave();
  assert.deepEqual(q.jumps.at(-1), ["personal", false]);
});

test("a card names its account by the key, also where the ledger has no name for it or no single desktop login", async () => {
  const p = page();
  await p.open(() => nameless(p));
  await p.look("personal", key.personal.slice(0, 16));
  assert.deepEqual([p.found, p.state.claudeAccount, p.listed()], [true, key.personal, key.personal]);
  const q = page();
  void q.refresh();
  await q.look("personal");
  const unknown = slotted(q, "school", { accountScope: "unavailable", canCalibrateAccount: false });
  for (const row of unknown.accountModels) row.isCurrent = false;
  await q.answers(unknown);
  assert.deepEqual([q.state.claudeAccount, q.text("recent-title")], [key.personal, "个人 · 各模型用量"]);
});

test("a ledger that was kept from before another login does not say who a card is now", async () => {
  const made = page(), before = slotted(made, "school"), other = "c".repeat(64);
  const p = page({ lastReplies: shelf({ [ledger]: before }, false) });
  await p.refresh();
  await p.look("personal");
  assert.deepEqual([p.found, p.text("recent-title"), p.state.claudeAccount], [false, "机构 · 各模型用量", "current"]);
  const fresh = slotted(p, "school");
  fresh.accountModels[1].accountKey = other;
  await p.answers(fresh);
  assert.equal(p.state.claudeAccount, other);
  // With its key a card is found in the kept one too, and the answer about another desktop login does not take it away.
  const q = page({ lastReplies: shelf({ [ledger]: before }, false) });
  await q.refresh();
  await q.look("school", key.school.slice(0, 16));
  assert.deepEqual([q.found, q.waiting("overview").length], [true, 1], "it is on the page already");
  const switched = slotted(q, "personal");
  switched.accountModels.forEach(row => { row.isCurrent = row.slot === "personal"; });
  await q.answers(switched);
  assert.deepEqual([q.state.claudeAccount, q.text("recent-title")], [key.school, "机构 · 各模型用量"]);
});

test("the same account under its other name changes nothing on the page", async () => {
  const p = page();
  await p.open();
  await p.choose(key.school);
  holds(p, "by name");
  poolsHold(p, "by name");
  assert.doesNotMatch(p.text("exact") + p.text("timeline-status") + p.text("sessions-status"), /正在读取|正在更新|等待账户确认/);
});

test("a desktop login that cannot be told for the moment keeps the account's page and says so", async () => {
  const p = page();
  await p.open();
  const unknown = () => { const data = p.overview("school", { accountScope: "unavailable", canCalibrateAccount: false, school: [p.pool("five_hour", 93), p.pool("weekly_all", 71)], periods: [], models: [] });
    data.accountModels.forEach(row => { row.isCurrent = false; });
    for (const hours of [48, 24, 1]) data[`rolling${hours}HoursExact`] = { ...p.rolling("school", hours, 0), accountScope: "unavailable", status: "unavailable", totals: null, models: [] };
    return data; };
  await p.round(unknown);
  holds(p, "unknown");
  assert.match(p.text("read-status"), new RegExp("正在确认账户 · 上次账本：机构 · " + at(noon)));
  assert.match(p.row("school", "5 小时额度"), /\| 余 93%/, "its pools are still read");
  assert.ok(p.form.every(field => field.disabled));
  assert.equal(p.state.displayedAccount, null);
  await p.pass(5000);
  assert.match(p.text("read-status"), /账户范围未确认/);
  await p.pass(5000);
  await p.answers(unknown());
  holds(p, "still unknown");
  assert.match(p.text("read-status"), /账户范围未确认/);
  await p.round(() => { const data = p.overview("personal"); data.accountModels.forEach(row => { row.isCurrent = row.label === "个人"; }); return data; });
  await p.details("personal");
  holds(p, "another login", { name: "personal" });
  none(p, "another login", "school");
  assert.doesNotMatch(p.text("read-status"), /账户范围|确认账户/);
});

test("another range keeps the chart until its own is there, and one that was open before is back at once", async () => {
  const p = page();
  await p.open();
  await p.range(168, 60);
  assert.match(p.text("timeline-legend"), amounts.school.chart);
  assert.match(p.text("timeline-caption"), /^正在更新 · 显示上一范围 · 机构 .*每 15 分钟/);
  await p.fails(undefined, "timeline");
  assert.match(p.text("timeline-legend"), amounts.school.chart);
  assert.match(p.text("timeline-caption"), /^刷新失败 · 显示上一范围/);
  assert.match(p.text("timeline-status"), /走势读取失败/);
  await p.range(168, 60);
  await p.answers(p.timeline("school", { hours: 168, bucket: 60 }), "timeline");
  assert.match(p.text("timeline-legend"), /767\.3 万/);
  assert.match(p.text("timeline-caption"), /^机构 .*每 1 小时/);
  await p.range(24, 15);
  assert.match(p.text("timeline-legend"), amounts.school.chart, "before any answer");
  assert.doesNotMatch(p.text("timeline-caption"), /上一范围/);
  await p.pass(1000);
  assert.match(p.text("timeline-caption"), /^更新中 · 机构/);
});

test("an answer in another format or about another account is turned away and nothing is lost", async () => {
  const p = page();
  await p.open();
  await p.round(() => p.overview("school", { capacityMethod: "claude.capacity.v2" }));
  holds(p, "another format");
  poolsHold(p, "another format");
  assert.match(p.text("read-status"), /账本版本已变，请重新加载仪表盘/);
  await p.round(() => p.overview("personal"));
  holds(p, "another account");
  assert.match(p.text("read-status"), /账户读数不匹配/);
  await p.round(() => p.overview());
  assert.doesNotMatch(p.text("read-status"), /失败|不匹配|版本/);
});

test("before the first answer the page says how it goes and invents no number", async () => {
  const p = page();
  void p.refresh();
  await settle();
  await p.pass(1000);
  assert.match(p.text("exact"), /仍在读取/);
  assert.match(p.text("pools"), /仍在读取额度池/);
  await p.pass(4000);
  assert.match(p.text("exact"), /未收到本次读数，继续更新/);
  await p.fails();
  assert.match(p.text("read-status"), /账户用量读取失败/);
  for (const name of ["exact", "pools", "periods", "models", "block", "timeline", "sessions-body"]) assert.doesNotMatch(p.text(name), /\d+(\.\d+)?%|Token/, name);
  await p.round();
  await p.answers(p.overview("school", { school: [], personal: [] }));
  assert.match(p.row("school", "5 小时额度"), /已用未报告/, "an account that never had a reading says so");
  assert.match(p.text("exact"), /111 万/);
});

test("a page that is opened again shows everything of its last look, by its time, until the new one has been read", async () => {
  for (const current of [true, false]) {
    const first = shelf();
    await page({ lastReplies: first }).open();
    const p = page({ lastReplies: shelf(first.kept, current), from: noon + 2 * minute });
    await p.refresh();
    for (const wait of [0, 1000, 25000]) {
      await p.pass(wait);
      holds(p, "after " + wait + " ms more");
      poolsHold(p, "after " + wait + " ms more");
      assert.equal(p.freshness(), "上次 " + at(noon));
      assert.ok(p.flag("exact", "data-stale"));
      assert.match(p.text("read-status"), current ? /上次账本：机构 · .* · 正在更新/ : /上次账本：机构 · .* · 正在确认账户/);
      assert.match(p.text("timeline-caption"), new RegExp("更新于 " + at(noon)));
      assert.match(p.text("sessions-badge"), new RegExp(at(noon)));
    }
  }
});

test("a page that is opened again asks for its chart and sessions at once, and once", async () => {
  const lastReplies = shelf();
  await page({ lastReplies }).open();
  const p = page({ lastReplies, from: noon + 2 * minute });
  await p.refresh();
  // The chart and the sessions are asked for at once, and once.
  await p.details();
  holds(p, "while the ledger is still being read");
  await p.answers(p.overview("school", { rolling48HoursExact: p.rolling("school", 48, 9990000) }));
  assert.match(p.text("exact"), /999 万/);
  assert.doesNotMatch(p.freshness(), /上次/);
  assert.ok(!p.flag("exact", "data-stale"));
  assert.equal(p.waiting("timeline").length + p.waiting("sessions").length, 0);
  assert.equal(lastReplies.kept[ledger].rolling48HoursExact.totals.totalTokens, 9990000, "the next look starts from here");
});

test("opened while the service is only starting, the chart and the sessions come with the ledger and not half a minute later", async () => {
  const lastReplies = shelf();
  await page({ lastReplies }).open();
  const p = page({ lastReplies, from: noon + 2 * minute });
  await p.refresh();
  await p.fails(0, "timeline");
  await p.fails(0, "sessions");
  await p.pass(800);
  await p.answers(p.overview());
  assert.deepEqual([p.waiting("timeline").length, p.waiting("sessions").length], [1, 1]);
  await p.details();
  holds(p, "with the ledger");
  // An answer counts for half a minute, a failure only until the next ledger.
  await p.round(() => p.overview());
  assert.equal(p.waiting("timeline").length + p.waiting("sessions").length, 0);
});

test("the periods name their account, and what all accounts and none used", async () => {
  const p = page(), told = data => ({ ...data, budgets: { weeklyUsd: 500 }, weekly: { ...data.weekly, usedPercent: 19.8 },
    periods: data.periods.map(row => ({ ...row, allTokens: row.totals.totalTokens + 120000, unassignedTokens: 50000 })) });
  await p.open(() => told(p.overview()));
  assert.equal(p.text("periods-account"), "机构 · 各周期用量");
  assert.match(p.text("periods"), /今日 444 万 .* 全部账户 456 万 · 未归属 5 万 .*近 7 天 666 万 .* 全部账户 678 万 · 未归属 5 万/);
  // The last seven days have one number. The budget is set against it.
  assert.match(p.text("block"), /近 7 天 · 本机周预算 \$500(\.00)?，已用 19\.8%/);
  assert.doesNotMatch(p.text("block"), /滚动 7 天|9,990,001/);
  await p.choose("all");
  await p.answers({ ...told(p.overview()), accountScope: "all", canCalibrateAccount: false });
  assert.equal(p.text("periods-account"), "全部本机记录 · 各周期用量");
  assert.match(p.text("periods"), /今日 444 万 .* 其中未归属 5 万/);
  assert.doesNotMatch(p.text("periods"), /全部账户/);
});

test("what Claude Code used on its own is named in every amount that has it, and what for", async () => {
  const p = page();
  const side = (tokens, costUsd, since = null) => ({ tokens, costUsd, since, parts: [{ kind: "search", tokens: tokens * .75, costUsd: costUsd * .5 },
    { kind: "keep_warm", tokens: tokens * .25, costUsd: costUsd * .5 }] });
  const began = p.iso(-30 * hour);
  await p.open(() => {
    const data = p.overview();
    data.rolling48HoursExact.side = side(120000, 3.4, began);
    Object.assign(data.periods[1], { side: side(4000, 5, began) });
    return data;
  });
  assert.match(p.text("exact"), /其中后台调用 12 万 Token · \$3\.40 ?（\d\d\/\d\d \d\d:\d\d 起记全） 搜索 9 万 · \$1\.70 保温 3 万 · \$1\.70/);
  assert.match(p.text("periods"), /近 7 天 666 万 .*其中后台调用 4,000 Token · \$5\.00/);
  assert.equal(p.text("periods").split("后台调用").length, 2, "only where there are any");
  assert.match(p.text("periods-account"), /^机构 · 各周期用量 · 后台调用 \d\d\/\d\d \d\d:\d\d 起记全$/, "said once for all of them");
  // Nobody is known of a few of them, and no response is: that is still an amount.
  const lone = (hours, tokens) => {
    const row = p.rolling("school", hours, tokens);
    for (const totals of [row.totals, row.models[0].totals]) totals.messages = 0;
    return { ...row, side: side(tokens, 2) };
  };
  await p.round(() => {
    const data = p.overview("school", { rolling48HoursExact: lone(48, 7000), rolling24HoursExact: lone(24, 5000) });
    data.periods = data.periods.map(period => ({ ...period, totals: { ...period.totals, messages: 0, sessions: 0, totalTokens: 7000 }, side: side(7000, 2) }));
    return data;
  });
  assert.match(p.text("exact"), /7,000 Token 0 次调用 .*近 24 小时 · 5,000 Token/);
  assert.doesNotMatch(p.text("exact") + p.text("read-status") + p.text("periods"), /缺少|无响应记录|读数/);
});

test("the kept ledger of an earlier day does not name its today that of a new one", async () => {
  const lastReplies = shelf();
  await page({ lastReplies }).open();
  const p = page({ lastReplies, from: noon + 24 * hour });
  await p.refresh();
  holds(p, "the next day", { without: ["today", "window"] });
  assert.match(p.text("periods"), /^今日\s*新的一天，等新读数/);
  assert.match(p.text("read-status"), /上次账本.*正在更新/);
  assert.match(p.freshness(), /上次 12\/21/);
});

test("a kept ledger of another choice of account or of another method is not shown, and one of the account before leaves", async () => {
  const lastReplies = shelf();
  await page({ lastReplies }).open();
  const data = lastReplies.kept[ledger];
  for (const [kept, choice] of [[{}, "current"], [{ [ledger]: data }, key.personal], [{ [ledger]: { ...data, capacityMethod: "older" } }, "current"]]) {
    const p = page({ lastReplies: shelf(kept) });
    p.state.claudeAccount = choice;
    await p.refresh();
    none(p, "nothing of another ledger", "school");
  }
  const p = page({ lastReplies });
  await p.refresh();
  holds(p, "before the answer");
  const other = p.overview("personal");
  for (const row of other.accountModels) row.isCurrent = row.label === "个人";
  await p.answers(other);
  none(p, "after another account signed in", "school");
  holds(p, "after another account signed in", { name: "personal", without: ["session", "chart"] });
});

test("the first look after the update begins with the ledger that the version before kept", async () => {
  const first = shelf();
  await page({ lastReplies: first }).open();
  const before = { "claude-overview": { account: "current", data: first.kept[ledger] } };
  const p = page({ lastReplies: shelf(before, false), from: noon + hour });
  await p.refresh();
  holds(p, "before any answer", { without: ["session", "chart"] });
  assert.match(p.text("read-status"), new RegExp("上次账本：机构 · " + at(noon) + " · 正在确认账户"));
  await p.choose(key.personal);
  none(p, "it is of the account it names only", "school");
});

test("an answer that comes after the page was left is what the next look begins with", async () => {
  const lastReplies = shelf(), p = page({ lastReplies });
  await p.refresh();
  // Five seconds are too short for the ledger: the overview is chosen before it has been read.
  await p.pass(5000);
  p.leave();
  await p.answers(p.overview());
  assert.equal(p.text("exact").includes("111 万"), false, "the hidden page is not drawn");
  assert.equal(lastReplies.kept[ledger].rolling48HoursExact.totals.totalTokens, 1110000);
  await p.pass(minute);
  await p.enter();
  assert.match(p.text("exact"), /111 万/, "before any answer of the second look");
  assert.equal(p.freshness(), "上次 " + at(noon + 5000));
  // The chart and the sessions of a look that was as short come in the same way.
  assert.deepEqual([p.waiting("timeline").length, p.waiting("sessions").length], [1, 1]);
  p.leave();
  await p.details();
  await p.enter();
  holds(p, "the third look");
});

test("a late answer replaces no newer one, and none of another account or format is kept", async () => {
  const lastReplies = shelf(), p = page({ lastReplies });
  await p.open();
  const late = p.overview("school", { rolling48HoursExact: p.rolling("school", 48, 5) });
  await p.pass(10000);
  p.leave();
  await p.answers(p.overview("school", { rolling48HoursExact: p.rolling("school", 48, 8880000) }));
  assert.equal(lastReplies.kept[ledger].rolling48HoursExact.totals.totalTokens, 8880000);
  for (const wrong of [late, p.overview("personal"), p.overview("school", { capacityMethod: "older" }), p.overview("school", { accountScope: "unavailable" }), null]) {
    await p.enter();
    p.leave();
    await p.answers(wrong);
    assert.equal(lastReplies.kept[ledger].rolling48HoursExact.totals.totalTokens, 8880000);
  }
  await p.enter();
  assert.match(p.text("exact"), /888 万/, "it is newer than what the page last showed");
});

test("another account is drawn at once if the browser kept its last look", async () => {
  const first = shelf(), q = page({ lastReplies: first });
  await q.open();
  await q.choose(key.personal);
  await q.answers(q.overview("personal"));
  await q.details("personal");
  const p = page({ lastReplies: shelf(first.kept, false), from: noon + hour });
  await p.open();
  await p.choose(key.personal);
  holds(p, "chosen", { name: "personal", without: ["session", "chart"] });
  none(p, "chosen", "school");
});

test("the first opening of all asks for the ledger while the overview is shown, and the page takes that answer", async () => {
  const lastReplies = shelf(), p = page({ lastReplies, provider: "overview" });
  p.readAhead();
  p.readAhead();
  await settle();
  assert.equal(p.waiting("overview").length, 1);
  await p.pass(3000);
  await p.enter();
  assert.equal(p.waiting("overview").length, 1, "it is not asked for twice");
  await p.answers(p.overview());
  assert.match(p.text("exact"), /111 万/);
  p.leave();
  p.readAhead();
  assert.equal(p.waiting("overview").length, 0, "there is one to begin with now");
  // A failure on the way is the page's own to repair.
  const q = page({ lastReplies: shelf(), provider: "overview" });
  q.readAhead();
  await q.enter();
  await q.fails();
  assert.equal(q.waiting("overview").length, 1);
  await q.answers(q.overview());
  assert.match(q.text("exact"), /111 万/);
});

test("a kept chart that another version left and that cannot be drawn gives way to a new one", async () => {
  const lastReplies = shelf();
  await page({ lastReplies }).open();
  delete lastReplies.kept["claude-timeline"].result.series;
  const p = page({ lastReplies, from: noon + 2 * minute });
  await p.refresh();
  assert.equal(p.waiting("timeline").length, 1);
  await p.details();
  holds(p, "its own is there", { without: [] });
});

test("a part that an answer lacks is the newest one that was shown, also when that one came late", async () => {
  const p = page({ lastReplies: shelf() });
  await p.open();
  await p.pass(10000);
  p.leave();
  await p.answers(p.overview("school", { rolling48HoursExact: p.rolling("school", 48, 8880000) }));
  await p.pass(minute);
  await p.enter();
  await p.answers(p.overview("school", { rolling48HoursExact: undefined }));
  assert.match(p.text("exact"), /888 万/);
});

test("nothing can be entered while the account of a kept ledger is being confirmed", async () => {
  const first = shelf();
  await page({ lastReplies: first }).open();
  const p = page({ lastReplies: shelf(first.kept, false), from: noon + 2 * minute });
  await p.refresh();
  assert.ok(p.form.every(field => field.disabled));
  assert.equal(p.state.displayedAccount, null);
  await p.answers(p.overview());
  assert.ok(p.form.every(field => !field.disabled));
  assert.equal(p.state.displayedAccount, "current");
});

test("coming back after the current window has ended, the chart waits for the ledger to name the next one", async () => {
  const p = page({ lastReplies: shelf() });
  p.state.claudeRange = { hours: 5, bucket: 5, window: true };
  const chart = block => ({ ...p.timeline("school", { hours: 5, bucket: 5 }), mode: "window", start: block.start, end: block.end });
  await p.refresh();
  const first = p.overview();
  await p.answers(first);
  await p.answers(chart(first.activeBlock), "timeline");
  await p.details();
  p.leave();
  await p.pass(3 * hour);
  await p.enter();
  assert.equal(p.waiting("timeline").length, 0);
  const next = { start: p.iso(-10 * minute), end: p.iso(5 * hour - 10 * minute) };
  await p.answers(p.overview("school", { activeBlock: next }));
  await p.answers(chart(next), "timeline");
  assert.doesNotMatch(p.text("timeline-status"), /失败/);
});

test("a ledger that was asked for ahead is not taken over after a login changed", () => {
  const changed = cut("const fence = glanceStore.fence();\n    if (lastGlanceFence", "lastGlanceFence = fence;");
  assert.match(changed, /claudeAhead = null;/);
});

test("the first bar of 24 hours covers what is left of its quarter and keeps its amount", async () => {
  const p = page();
  await p.open();
  const step = 15 * 60000, end = Date.parse(p.iso()) + 7 * 60000 + 13000, begin = end - 24 * hour;
  const slot = Math.floor(begin / step) * step;
  const answer = p.timeline("school");
  Object.assign(answer, { generatedAt: new Date(end).toISOString(), start: new Date(begin).toISOString(), end: new Date(end).toISOString() });
  answer.series[0].points = [{ bucketStart: new Date(slot).toISOString(), totalTokens: 1234567, messages: 3 }];
  await p.range(24, 15);
  await p.answers(answer, "timeline");
  const bar = p.html("timeline").match(/<rect class="[^"]*" x="([\d.]+)" y="[\d.]+" width="([\d.]+)"/);
  assert.ok(bar, "the use of the first quarter is drawn");
  const whole = 900 * step / (24 * hour), left = 900 * (slot + step - begin) / (24 * hour);
  assert.ok(Math.abs(bar[1] - left * .07) < .01 && Math.abs(bar[2] - left * .86) < .01 && left < whole, `x ${bar[1]}, width ${bar[2]}, a whole one ${whole}`);
});
