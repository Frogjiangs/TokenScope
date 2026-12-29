import { readFileSync } from "node:fs";
import assert from "node:assert/strict";
import { test } from "node:test";
import { createOverviewView } from "../../src/TokenScope.App/wwwroot/overview-dashboard.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { createConversions } from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import { ACCOUNT_LABELS, createGlanceShell } from "../../src/TokenScope.App/wwwroot/glance-shell.js";
import { formatTokens, formatPercent, modelSeries, number } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import { quotaOf } from "./quota-list.mjs";

const html = readFileSync(new URL("../../src/TokenScope.App/wwwroot/index.html", import.meta.url), "utf8");
const css = readFileSync(new URL("../../src/TokenScope.App/wwwroot/overview-dashboard.css", import.meta.url), "utf8");
const script = readFileSync(new URL("../../src/TokenScope.App/wwwroot/overview-dashboard.js", import.meta.url), "utf8");
const bootPath = "/api/v1/overview/bootstrap";
const snapshotPath = "/api/v1/overview/snapshot";
const agPath = "/api/v1/t3/antigravity/observations";
const vendors = ["openai", "anthropic", "google"];
const periods = ["today", "yesterday", "7d", "30d", "all", "48h"];
const observed = new Date(Date.now() - 120000).toISOString();
const asOf = new Date(Date.now() + 300000).toISOString();
const resetAt = new Date(Date.now() + 1800000).toISOString();
const validUntil = new Date(Date.now() + 600000).toISOString();
const before = seconds => new Date(Date.parse(asOf) - seconds * 1000).toISOString();

function header(snapshotSeq = 1, scopeEpoch = 0, bootId = "host-a") {
  return {
    schemaVersion: 1, bootId, scopeEpoch, snapshotSeq,
    inputRevisions: { codex: snapshotSeq, claude: 1, t3: 1, ag: 0, backfill: 0 },
    asOf, validUntil, coverage: "partial", refreshState: "ready", refreshPending: false, reasons: [],
  };
}
const base = { tz: "UTC", scope: "all", recordedThroughBySource: { codex: asOf, claude: asOf, t3: asOf, ag: null } };
function balance(provider, fields) {
  return { provider, scopeKey: null, slot: null, poolKey: null, model: null, observedAt: observed,
    resetAt, usedPercent: 40, remainingPercent: 60, fullTokens: null, remainingTokens: null,
    limitingFamilies: [], state: "ready", basis: "native", validUntil, reasons: [], ...fields };
}
// The pools as the server lists them. The balances of the packet above are no longer what a card is drawn from.
const pools = {
  week: { provider: "openai" },
  school: { provider: "anthropic", scopeKey: "school-scope", pool: { slot: "school", scope: "five_hour" }, remainingPercent: 43 },
  personal: { provider: "anthropic", scopeKey: "personal-scope", pool: { slot: "personal", scope: "weekly_all" }, remainingPercent: 28 },
  extra: { provider: "anthropic", scopeKey: "personal-scope", pool: { slot: "personal", scope: "weekly_sonnet" }, remainingPercent: 1 },
  gemini: { provider: "google", scopeKey: "ag-slot", pool: { groupName: "Gemini Models", windowSeconds: 604800 }, remainingPercent: 77 },
};
const quota = (change = {}) => quotaOf(Object.entries({ ...pools, ...change }).filter(([, row]) => row)
  .map(([name, row]) => ({ observedAt: observed, resetAt, remainingPercent: 60, ...pools[name], ...row })));
// What the reading of Codex is worth, which arrives on its own.
const worth = () => ({ openai: { remainingPercent: 60, observedAt: observed, resetsAt: resetAt, models: [
  { modelId: "gpt-6.3-astra", leftTokens: 42001, roundTokens: 111001 }, { modelId: "gpt-6.2-sol", leftTokens: 46002, roundTokens: 121001 }] },
  anthropic: { accounts: [] }, google: { windows: [] } });
const cells = html => [...html.matchAll(/<tr>(.*?)<\/tr>/gs)].map(([, row]) => [...row.matchAll(/<t[hd][^>]*>(.*?)<\/t[hd]>/gs)].map(([, cell]) => cell));
const stamp = "(?:\\d\\d/\\d\\d )?" + observed.slice(11, 16);
const last = left => new RegExp(`^上次 ${left}% · ${stamp}$`);
function packet(snapshotSeq = 1, bucketSeconds = 3600, scopeEpoch = 0, bootId = "host-a") {
  const gap = { basis: "gap", state: "unavailable", observedAt: null, resetAt: null,
    validUntil: null, remainingPercent: null, usedPercent: null };
  const balances = [
    balance("openai", { poolKey: "shared", model: "gpt-6.3-astra", fullTokens: 111001, remainingTokens: 42001, basis: "full" }),
    balance("openai", { poolKey: "shared", model: "gpt-6.2-sol", fullTokens: 121001, remainingTokens: 46002, basis: "preview" }),
    balance("anthropic", { poolKey: "five-hour", scopeKey: "school-scope", slot: "school", model: "claude-opus-5-6", limitingFamilies: ["opus"], remainingPercent: 43 }),
    balance("anthropic", { ...gap, model: "claude-fable-5-2", slot: "school", reasons: ["pool_unavailable"] }),
    ...["claude-opus-5-6", "claude-fable-5-2"].map(model => balance("anthropic", {
      poolKey: "seven-day-opus", scopeKey: "personal-scope", slot: "personal", model,
      limitingFamilies: ["opus", "fable"], remainingPercent: 28 })),
    balance("anthropic", { poolKey: "six-extra", scopeKey: "personal-scope", slot: "personal", remainingPercent: 1 }),
    balance("google", { ...gap, model: "gemini-4-neon", reasons: ["mapping_unavailable"] }),
    ...Array.from({ length: 3 }, (_, i) => balance("google", { scopeKey: "ag-slot", poolKey: `ag-opaque-${i}` })),
  ];
  const usage = periods.map((period, i) => ({
    period, from: before(3600 * (i + 1)), to: asOf, exact: i === 1 ? 0 : i === 3 ? null : 177 + i,
    openaiEstimatedDelta: i === 1 ? 0 : i === 3 ? null : 9, coverage: i === 0 ? "complete" : "partial", reasons: [],
    parts: vendors.map((provider, j) => ({
      provider, exact: i === 1 ? 0 : i === 3 ? null : [130, 40, 7][j],
      nativeExact: null, t3Unique: null, pendingKnown: null, mismatchCount: 0,
      coverage: i === 3 ? "unavailable" : "complete", reasons: [],
    })),
  }));
  const tokenFlow = vendors.map(provider => ({
    provider, bucketSeconds: provider === "google" ? bucketSeconds : 60, reasons: [],
    buckets: [
      { from: before(provider === "google" ? bucketSeconds : 120), to: before(provider === "google" ? 0 : 60),
        exact: provider === "google" ? 7123 : 0, openaiEstimatedDelta: provider === "openai" ? 4 : null, gap: null },
      ...provider === "google" ? [] : [{ from: before(60), to: asOf, exact: 12000, openaiEstimatedDelta: null, gap: null }],
    ],
  }));
  const quotaHistory = [{
    provider: "openai", scopeKey: null, poolKey: "shared", reasons: [],
    points: [3600, 3000, 2400, 1800, 1200, 600].map((seconds, i) => ({
      at: before(seconds), usedPercent: i === 2 ? null : 10 + i, gap: i === 2 ? "no_history" : null,
      resetAt: i < 4 ? before(1700) : resetAt,
    })),
  }];
  const models48h = [{ provider: "google", model: null, exact: 99, reasons: [] }];
  const overview = { balances, usage, quotaHistory, tokenFlow, models48h, reasons: [] };
  const views = { overview };
  for (const provider of vendors) views[provider] = {
    balances: balances.filter(b => b.provider === provider),
    usage: [], reasons: [],
    quotaHistory: quotaHistory.filter(x => x.provider === provider),
    tokenFlow: tokenFlow.filter(x => x.provider === provider),
    models48h: models48h.filter(x => x.provider === provider),
  };
  return { ...header(snapshotSeq, scopeEpoch, bootId), ...base, defaultView: "overview", views, quota: quota() };
}

function observation(seq, epoch, instanceKey = "ag-slot", poolKey = "ag-opaque-0") {
  return { ...header(seq, epoch), instances: [{ instanceKey, state: "ready", reasons: [], pools: [{
    poolKey, poolName: "全名池", groupName: "仅匹配的组", windowSeconds: 18000,
    mappingSource: "explicit", current: { checkedAt: observed, resetAt, remainingPercent: 1, usedPercent: 99, state: "observed" },
    history: [], transitions: [], fullTokens: null, remainingTokens: null, reasons: [],
  }] }] };
}

// Exercise the real handlers and generated HTML without a browser or dependencies.
class Element extends EventTarget {
  constructor(ownerDocument) {
    super();
    this.ownerDocument = ownerDocument;
    this.children = new Map();
    this.attrs = new Map();
    this.dataset = {};
    this.hidden = false;
    this.textContent = "";
    this.html = "";
    this.periods = [];
  }
  set innerHTML(html) {
    if (this.periods.includes(this.ownerDocument.activeElement)) this.ownerDocument.activeElement = null;
    this.html = html;
    this.periods = [...html.matchAll(/<button[^>]+data-period="([^"]+)"/g)].map(([, period]) => {
      const button = new Element(this.ownerDocument);
      button.dataset.period = period;
      button.focus = () => {
        this.ownerDocument.activeElement = button;
        fire(this.parent, "focusin", { target: button });
      };
      return button;
    });
  }
  get innerHTML() { return this.html; }
  get firstChild() { return this.periods[0]; }
  closest(selector) { return selector === "button[data-period]" && this.dataset.period ? this : null; }
  querySelector(selector) {
    return this.children.get(selector) ?? this.periods.find(button => selector === `[data-period="${button.dataset.period}"]`) ?? null;
  }
  querySelectorAll(selector) {
    assert.equal(selector, "button[data-period]");
    return this.periods;
  }
  getBoundingClientRect() { return { width: 600, height: 152, left: 0, top: 0 }; }
  contains(el) { return this === el || this.periods.includes(el); }
  setAttribute(attr, value) { this.attrs.set(attr, value); }
  removeAttribute(attr) { this.attrs.delete(attr); }
  toggleAttribute(attr, set) { set ? this.attrs.set(attr, "") : this.attrs.delete(attr); }
}

function fixture(t, storage = null) {
  let response = packet();
  let time = Date.now();
  const doc = { activeElement: null };
  const root = new Element(doc);
  const node = (parent, selector) => {
    const el = new Element(doc);
    el.parent = parent;
    parent.children.set(selector, el);
    return el;
  };
  const r1a = node(root, "#ov-r1a");
  const r1b = node(root, "#ov-r1b");
  const r2a = node(root, "#ov-r2a");
  const r2b = node(root, "#ov-r2b");
  const band = node(root, "#ov-r1b-band");
  const balances = node(r1a, ".glance-body");
  node(r1a, ".source-badge");
  node(r1b, ".source-badge");
  const grid = node(r1b, ".glance-periods");
  const breakdown = node(root, "#ov-breakdown [data-live]");
  const compare = node(root, "#ov-compare [data-live]");
  const models = node(root, "#ov-models48h [data-live]");
  const chart = slot => ({
    plot: node(slot, ".glance-plot"), dock: node(slot, ".plot-readout"),
    caption: node(slot, ".glance-caption"), legend: node(slot, ".chart-legend"),
  });
  const history = chart(r2a);
  const flow = chart(r2b);
  const conversions = createConversions();
  conversions.take(worth());
  const store = createSupplierStore({
    storage, includeQuickLook: true,
    fetchJson: async () => {
      if (response instanceof Error) throw response;
      return structuredClone(response);
    },
    navigationId: "spec", now: () => time, schedule: { timeout: () => () => {} },
  });
  const format = { formatTokens, formatPercent, modelSeries, number, localZone: () => "UTC",
    resetLabel: value => value, windowLabel: seconds => seconds === 18000 ? "5 小时" : "未给时长" };
  const view = createOverviewView(root, { store, shell: createGlanceShell(doc), format, accountLabels: ACCOUNT_LABELS, conversions });
  t.after(() => { view.dispose(); store.dispose(); });
  return { root, r1a, r1b, r2a, r2b, balances, grid, band, breakdown, compare, models, history, flow, store, view, conversions,
    setTime(value) { time = value; store.figures.tick(); },
    // The chips of the card and the rows of the table, by pool.
    chips: provider => Object.fromEntries([...balances.html.split(`data-series="${provider}"`)[1].split('data-series="')[0]
      .matchAll(/data-state="(\w+)".*?<strong>([^<]*)<\/strong><small class="ov-value">([^<]*)<\/small>/gs)].map(([, state, name, text]) => [name, { state, text }])),
    rows: provider => cells(compare.html.split(`id="ov-compare-${provider}"`)[1].split("</tbody>")[0].split("<tbody>")[1]),
    async accept(reply = packet(), path = bootPath) {
      response = reply;
      const outcome = await store.request(path, { reason: "spec", force: true });
      view.render("fixture");
      return outcome;
    },
  };
}
function fire(el, type, attrs = {}) {
  const event = new Event(type, { cancelable: true });
  for (const [key, value] of Object.entries(attrs)) Object.defineProperty(event, key, { value });
  el.dispatchEvent(event);
  return event;
}

test("frozen shell, five tabs, visible C-08 targets and out-of-plot docks", () => {
  const shell = html.slice(html.indexOf('<main id="overview-dashboard"'), html.indexOf('<main id="dashboard-grid"'));
  assert.match(html, /<\/header>\s*<main id="overview-dashboard"/);
  const tabs = [...html.matchAll(/role="tab" data-provider="(overview|openai|anthropic|google|deepseek)"[^>]*>([^<]+)<\/button>/g)];
  assert.deepEqual(tabs.map(match => match.slice(1)), 
    [["overview", "总览"], ["openai", "OpenAI"], ["anthropic", "Anthropic"], ["google", "Google"], ["deepseek", "DeepSeek"]]);
  assert.match(tabs[0][0], /aria-selected="true"/);
  for (const id of ["overview", ...vendors, "deepseek"]) assert.match(html, new RegExp(`data-provider-view="${id}"`));
  assert.match(html, /\/glance-shell\.css\?v=shell1/);
  assert.match(html, /\/overview-dashboard\.css\?v=shell1/);
  assert.doesNotMatch(shell + script + css, /(?:\btitle\s*=|setAttribute\(["']title["']|\b\.title\s*=)/);
  for (const id of ["ov-breakdown", "ov-compare", "ov-models48h"]) {
    assert.doesNotMatch(shell.match(new RegExp(`<section id="${id}"[^>]*>`))[0], /\bhidden\b/);
  }
  assert.match(shell, /<\/div>\s*<div id="ov-quota-reading-dock" class="chart-context"/);
  assert.match(shell, /<\/div>\s*<div id="ov-token-reading-dock" class="chart-context"/);
  assert.match(css, /block-size: calc\(5 \* var\(--ov-band-lh\)\)/);
});

test("Q02: same shared pool renders both alternatives and one ring, never combined capacities", async t => {
  const f = fixture(t);
  assert.equal((await f.accept()).status, "accepted");
  const openai = f.balances.html.split('data-series="anthropic"')[0];
  assert.equal((openai.match(/class="glance-ring"/g) ?? []).length, 1);
  assert.deepEqual(f.chips("openai"), { "7 天额度": { state: "live", text: "60%" } });
  const [week, ...others] = f.rows("openai");
  assert.deepEqual([week.slice(0, 4), others], [["7 天额度", "60%", "Astra 42,001；Sol 46,002", "Astra 111,001；Sol 121,001"], []]);
  assert.equal(week[4], resetAt);
  assert.match(week[5], new RegExp(`^${stamp}$`), "the time is the one of the reading");
  for (const model of ["GPT-6.3 Astra", "GPT-6.2 Sol"]) assert.match(f.compare.html, new RegExp(model + "</strong><span>7 天额度：60%.*?整池按此模型折算 · 二选一，不可相加"));
  assert.doesNotMatch(f.balances.html + f.compare.html, /88,003|232,002/);
  assert.deepEqual(f.chips("anthropic"), { "个人 · 7 天额度": { state: "live", text: "28%" }, "个人 · Sonnet 7 天额度": { state: "live", text: "1%" },
    "机构 · 5 小时额度": { state: "live", text: "43%" } });
  // Two models share the week of the personal account. It is one row, with the names of both.
  const claude = f.rows("anthropic");
  assert.deepEqual(claude.map(row => row.slice(0, 3)), [["个人 · 7 天额度", "Opus / Fable", "28%"], ["个人 · Sonnet 7 天额度", "Sonnet", "1%"], ["机构 · 5 小时额度", "Opus", "43%"]]);
  // A conversion comes for the limit that counts now. For any other pool none is on its way.
  assert.deepEqual(claude.map(row => row[3]), ["换算中", "未换算", "换算中"]);
  assert.match(f.balances.html, /href="#ov-compare-anthropic"/);
  assert.match(f.models.html, /未知模型.*99/);
  assert.ok(JSON.parse(f.r1a.dataset.renderKey).length > 0);
});

test("a model without optional diagnostics cannot break the next switch to overview", async t => {
  const f = fixture(t), data = packet();
  data.views.overview.models48h.push({ provider: "deepseek", model: "Flash", exact: 42 });
  assert.equal((await f.accept(data)).status, "accepted");
  assert.match(f.models.html, /DeepSeek · Flash.*42.*已核/s);
});

test("uses server exact and parts, and distinguishes zero, partial and unavailable delta", async t => {
  const f = fixture(t);
  await f.accept();
  assert.match(f.grid.html, /今日.*精确用量：177 Token.*OpenAI：130 Token.*Anthropic：40 Token.*Google：7 Token/s);
  assert.match(f.grid.html, /昨日.*精确用量：0 Token.*\+ OpenAI 估算差额 0（不计入）/s);
  assert.match(f.grid.html, /近 7 天.*精确用量：179 Token/);
  assert.match(f.grid.html, /近 30 天.*精确用量：未核.*部分覆盖.*OpenAI 估算层不可用/s);
  assert.equal((f.breakdown.html.match(/<th scope="row">/g) ?? []).length, 7);
  assert.match(f.breakdown.html, /<td>179<\/td><td>130<\/td><td>40<\/td><td>7<\/td><td>未核<\/td><td>\+ OpenAI 估算差额 9（不计入）<\/td>/);
});

test("H07 delegates mouse, focus, keyboard activation/Esc and touch click on the same slot", async t => {
  const f = fixture(t);
  await f.accept();
  const [week, month, all] = f.grid.periods;
  const rows = /<div>OpenAI：130<\/div><div>Anthropic：40<\/div><div>Google：7<\/div><div>DeepSeek：未核<\/div><div>\+ OpenAI 估算差额 9（不计入）<\/div>/;
  fire(f.r1b, "mouseenter", { target: week });
  assert.match(f.band.html, rows);
  fire(f.r1b, "mouseleave", { target: week });
  assert.match(f.band.html, /完整表/);
  fire(f.r1b, "pointerover", { target: week, pointerType: "mouse" });
  assert.match(f.band.html, rows);
  fire(f.r1b, "pointerout", { target: week, pointerType: "mouse" });
  assert.match(f.band.html, /完整表/);
  fire(f.r1b, "focus", { target: month });
  assert.match(f.band.html, /OpenAI：未核/);
  fire(f.r1b, "blur", { target: month });
  assert.match(f.band.html, /完整表/);
  assert.ok(fire(f.r1b, "keydown", { target: all, key: "Enter" }).defaultPrevented);
  assert.equal(all.attrs.get("aria-expanded"), "true");
  assert.equal(all.attrs.has("data-open"), true);
  fire(f.r1b, "pointerover", { target: month, pointerType: "mouse" });
  assert.match(f.band.html, rows);
  assert.equal(month.attrs.get("aria-expanded"), "false");
  assert.equal(all.attrs.get("aria-expanded"), "true");
  fire(f.r1b, "blur", { target: all });
  assert.match(f.band.html, rows);
  fire(f.r1b, "keydown", { target: all, key: "Escape" });
  assert.match(f.band.html, /完整表/);
  fire(f.r1b, "keydown", { target: month, key: " " });
  assert.match(f.band.html, /OpenAI：未核/);
  fire(f.r1b, "pointerover", { target: week, pointerType: "touch" });
  fire(f.r1b, "click", { target: week, pointerType: "touch" });
  assert.match(f.band.html, rows);
  assert.equal(week.attrs.has("data-open"), true);
  fire(f.r1b, "click", { target: week, pointerType: "touch" });
  assert.match(f.band.html, /完整表/);
  assert.match(f.breakdown.html, /<td>179<\/td><td>130<\/td><td>40<\/td><td>7<\/td>/);
});

test("bucketSeconds drives fine lines, unscaled 3600s segments and readable mismatch", async t => {
  const f = fixture(t);
  assert.equal((await f.accept()).status, "accepted");
  assert.match(f.flow.plot.html, /data-series="google"[^>]+data-granularity="hour" d="M50\.00,12 H588\.00"/);
  assert.match(f.flow.legend.html, /60 分钟桶：7,123 Token/);
  fire(f.flow.plot, "keydown", { key: "Home" });
  assert.match(f.flow.dock.textContent, /精确用量：0 Token.*\+ OpenAI 估算差额 4/);
  assert.equal(f.flow.dock.hidden, false);
  assert.equal(f.flow.caption.hidden, true);
  await f.accept(packet(2, 60));
  assert.match(f.flow.plot.html, /data-series="google"[^>]+data-granularity="line"/);
  assert.doesNotMatch(f.flow.plot.html, /data-granularity="hour"/);
  await f.accept(packet(3, 300));
  assert.doesNotMatch(f.flow.plot.html, /data-series="google"/);
  assert.match(f.flow.legend.html, /粒度 300 秒与请求 60 秒不符，未绘制，数值见图外读数/);
  fire(f.flow.plot, "keydown", { key: "ArrowDown" });
  assert.match(f.flow.dock.textContent, /Google.*300 秒桶.*7,123 Token/);
  fire(f.flow.plot, "keydown", { key: "Escape" });
  assert.equal(f.flow.dock.hidden, true);
});

test("quota history uses remaining percentage, separate segments for gaps and resets", async t => {
  const f = fixture(t);
  await f.accept();
  assert.equal((f.history.plot.html.match(/<path [^>]*data-series="openai"/g) ?? []).length, 2);
  assert.equal((f.history.plot.html.match(/<circle [^>]*data-series="openai"/g) ?? []).length, 1);
  fire(f.history.plot, "keydown", { key: "Home" });
  assert.match(f.history.dock.textContent, /剩余 90\.0%/);
  fire(f.history.plot, "keydown", { key: "ArrowRight" });
  fire(f.history.plot, "keydown", { key: "ArrowRight" });
  assert.match(f.history.dock.textContent, /该池尚无历史观测/);
});

test("11-key Header fence, Google opaque key join and no bleed across epochs and boots", async t => {
  const f = fixture(t);
  const first = packet();
  assert.equal(Object.keys(header()).length, 11);
  for (const key of Object.keys(header())) {
    const incomplete = { ...first };
    delete incomplete[key];
    assert.equal((await f.accept(incomplete)).reason, "schema", key);
  }
  assert.equal((await f.accept({ ...first, unrecognized: true })).reason, "schema");
  assert.equal((await f.accept(first)).status, "accepted");
  const google = text => assert.deepEqual(f.chips("google"), { "Gemini · 7 天额度": { state: "live", text } });
  google("77%");
  // An answer about the pools of Antigravity (1%) brings no number of its own, whosever it is.
  for (const [seq, ...of] of [[2, "wrong-instance"], [3, "ag-slot", "different-ag-opaque-0"], [4]]) {
    assert.equal((await f.accept(observation(seq, 0, ...of), agPath)).status, "accepted");
    google("77%");
    assert.deepEqual(f.rows("google").map(row => row.slice(0, 2)), [["Gemini · 7 天额度", "77%"]]);
    assert.doesNotMatch(f.balances.html + f.compare.html, /仅匹配的组/);
  }
  await f.accept({ ...header(5), ...base, view: "google", panel: first.views.google }, `${snapshotPath}?view=google`);
  assert.equal(f.chips("openai")["7 天额度"].text, "60%", "a packet of one supplier leaves the others");
  assert.match(f.grid.html, /精确用量：177 Token/);
  assert.equal((await f.accept({ ...packet(6, 60, 1), quota: quota({ gemini: { scopeKey: "ag-new", remainingPercent: 66 } }) })).status, "accepted");
  google("66%");
  assert.equal((await f.accept(observation(7, 0), agPath)).reason, "epoch");
  assert.equal((await f.accept({ ...packet(8, 60, 0), quota: quota() })).reason, "epoch");
  google("66%");
  assert.equal((await f.accept({ ...packet(1, 300, 0, "host-b"), quota: quota({ gemini: { scopeKey: "ag-new", remainingPercent: 65 } }) })).status, "accepted");
  google("65%");
  assert.equal((await f.accept(packet(99, 3600, 1, "host-a"))).reason, "stale_boot");
  google("65%");
  assert.match(f.flow.legend.html, /粒度 300 秒/);
});

test("expiry turns current capacities into the last ones, by name and time, and keeps usage", async t => {
  const f = fixture(t);
  await f.accept();
  f.setTime(Date.parse(observed) + 14 * 60000);
  f.view.render("expiry");
  assert.equal(f.rows("openai")[0][1], "60%", "a quarter of an hour has not passed");
  f.setTime(Date.parse(observed) + 16 * 60000);
  f.view.render("expiry");
  const old = f.chips("openai")["7 天额度"];
  assert.equal(old.state, "aged");
  assert.match(old.text, last(60));
  for (const provider of ["openai", "anthropic"]) for (const { state } of Object.values(f.chips(provider))) assert.equal(state, "aged");
  const [row] = f.rows("openai");
  assert.match(row[1], last(60));
  assert.match(row[2], new RegExp(`^Astra 42,001；Sol 46,002（按 60% · ${stamp}）$`), "what it was worth stays, by the reading it was made from");
  assert.match(row[3], /^Astra 111,001；Sol 121,001（按 60% · /);
  f.setTime(Date.parse(resetAt));
  f.view.render("reset");
  assert.deepEqual(f.chips("openai"), { "7 天额度": { state: "gap", text: "已重置，等新读数" } });
  assert.match(f.rows("openai")[0][1], new RegExp(`^已重置，等新读数 · 上次 60% · ${stamp}$`));
  assert.doesNotMatch(f.rows("openai")[0].slice(2, 4).join(), /42,001|111,001/, "of the new round nothing is known yet");
  assert.match(f.grid.html, /精确用量：177 Token/);
});

test("each Google pool has a place of its own, and Neon names the one it draws from", async t => {
  const f = fixture(t);
  const other = { provider: "google", scopeKey: "ag-slot", pool: { groupName: "Claude and GPT", windowSeconds: 18000 }, remainingPercent: 88 };
  const session = { ...pools.gemini, pool: { groupName: "Gemini Models", windowSeconds: 18000 }, remainingPercent: 99 };
  await f.accept({ ...packet(), quota: quota({ session, other }) });
  const live = text => ({ state: "live", text });
  const three = { "Gemini · 5 小时额度": live("99%"), "Gemini · 7 天额度": live("77%"), "其他模型 · 5 小时额度": live("88%") };
  assert.deepEqual(f.chips("google"), three);
  assert.deepEqual(f.rows("google").map(row => row.slice(0, 2)), [["Gemini · 5 小时额度", "99%"], ["Gemini · 7 天额度", "77%"], ["其他模型 · 5 小时额度", "88%"]]);
  assert.deepEqual(f.rows("google").map(row => row[2]), ["换算中", "换算中", "未换算"]);
  assert.match(f.compare.html, /Neon<\/strong><span>Gemini · 7 天额度：77% · .*?。整组共用一个池/);
  assert.doesNotMatch(f.balances.html + f.compare.html, /名称未对齐|组名与池名|未约定的原因/);
  await f.accept({ ...packet(3), quota: quota({ session, other, week2: { ...other, pool: { ...other.pool, windowSeconds: 604800 }, remainingPercent: 87 } }) });
  assert.deepEqual(f.chips("google"), { ...three, "其他模型 · 7 天额度": live("87%") });
  assert.equal(f.rows("google").length, 4);
});

test("first render is loading, then persisted and live states never overwrite shell coverage", async t => {
  const values = new Map();
  const storage = { getItem: key => values.get(key) ?? null, setItem: (key, value) => values.set(key, value) };
  const f = fixture(t, storage);
  f.root.dataset.state = "partial";
  f.view.render();
  assert.match(f.balances.html, /正在读取/);
  assert.doesNotMatch(f.balances.html + f.history.caption.textContent + f.flow.caption.textContent, /缺测/);
  assert.equal(f.root.dataset.state, "partial");
  assert.equal(f.root.dataset.ovState, "refreshing");
  await f.accept();
  assert.equal(f.root.dataset.state, "partial");
  assert.equal(f.root.dataset.ovState, "ready");
  f.store.save();
  const restored = fixture(t, storage);
  // As providers.js does with what the browser kept of the figures.
  restored.store.figures.recall(f.store.figures.all());
  const fence = restored.store.fence;
  for (const getFence of [fence, () => null]) {
    restored.store.fence = getFence;
    restored.view.render();
    assert.equal(restored.chips("openai")["7 天额度"].state, "aged", "nobody has confirmed it yet");
    assert.match(restored.chips("openai")["7 天额度"].text, last(60));
    assert.match(restored.rows("openai")[0][2], /^Astra 42,001；Sol 46,002/);
    assert.match(restored.grid.html, /精确用量：177 Token/);
    assert.equal(restored.r1a.querySelector(".source-badge").textContent, `上次打开 ${asOf.slice(11, 16)} 的快照 · 正在刷新`);
    assert.equal(restored.root.dataset.ovState, "refreshing");
    assert.equal(restored.root.dataset.refreshPending, "true");
  }
  restored.store.fence = fence;
  await restored.accept(packet(2));
  assert.deepEqual(restored.chips("openai"), { "7 天额度": { state: "live", text: "60%" } });
  assert.equal(restored.root.dataset.ovState, "ready");
  assert.doesNotMatch(restored.r1a.querySelector(".source-badge").textContent, /上次打开/);
});

test("accepted usage advances while a regressing OpenAI key keeps its dominating balance across routes", async t => {
  const f = fixture(t);
  const first = packet(10);
  first.views.overview.usage = [];
  first.views.overview.balances = first.views.openai.balances;
  assert.equal((await f.accept(first)).status, "accepted");
  const [row] = f.rows("openai");
  assert.deepEqual(row.slice(1, 3), ["60%", "Astra 42,001；Sol 46,002"]);
  // It was begun before the reading that is on the page, and has the one before that.
  const next = { ...packet(11), quota: quota({ week: { remainingPercent: 88, observedAt: new Date(Date.parse(observed) - 60000).toISOString() } }) };
  next.inputRevisions.codex = 9;
  next.views.overview.usage[0].exact = 481;
  assert.equal((await f.accept(next)).status, "accepted");
  assert.ok(f.store.stats().rejected.revision_regress > 0);
  assert.match(f.grid.html, /精确用量：481 Token/);
  assert.deepEqual(f.rows("openai")[0], row);
  const snapshot = { ...header(12), ...base, view: "overview", panel: next.views.overview };
  snapshot.inputRevisions.codex = 9;
  snapshot.panel.usage[0].exact = 482;
  await f.accept(snapshot, snapshotPath);
  assert.match(f.grid.html, /精确用量：482 Token/);
  assert.deepEqual(f.rows("openai")[0], row);
  assert.doesNotMatch(f.balances.html + f.compare.html, /88%/);
  const later = new Date(Date.parse(resetAt) + 7 * 86400000).toISOString();
  await f.accept({ ...packet(13), quota: quota({ week: { remainingPercent: 99, observedAt: new Date(Date.parse(observed) + 60000).toISOString(), resetAt: later } }) });
  assert.equal(f.chips("openai")["7 天额度"].text, "99%");
  assert.deepEqual(f.rows("openai")[0].slice(1, 5), ["99%", "换算中", "换算中", later], "another round is worth something else");
});

test("Escape remains dismissed after the store repaints a focused period", async t => {
  const f = fixture(t);
  await f.accept();
  const week = f.grid.periods[0];
  week.focus();
  assert.match(f.band.html, /OpenAI：130/);
  fire(f.r1b, "keydown", { target: week, key: "Escape" });
  const next = packet(2);
  next.views.overview.usage[2].exact++;
  await f.accept(next);
  assert.notEqual(week, f.grid.periods[0]);
  assert.equal(f.root.ownerDocument.activeElement, f.grid.periods[0]);
  assert.match(f.band.html, /完整表/);
  assert.equal(f.grid.periods[0].attrs.get("aria-expanded"), "false");
  f.grid.periods[1].focus();
  assert.match(f.band.html, /OpenAI：未核/);
});

test("responsive charts use CSS pixels, skip hidden sizes, preserve readout and disconnect", async t => {
  const observers = new Map();
  const original = globalThis.ResizeObserver;
  globalThis.ResizeObserver = class {
    constructor(callback) { this.callback = callback; }
    observe(plot) { this.plot = plot; observers.set(plot, this.callback); }
    disconnect() { observers.delete(this.plot); }
  };
  t.after(() => { if (original) globalThis.ResizeObserver = original; else delete globalThis.ResizeObserver; });
  const f = fixture(t);
  assert.equal(observers.size, 2);
  const { plot, dock } = f.history;
  let rect = { width: 0, height: 0, left: 30 };
  plot.getBoundingClientRect = () => rect;
  await f.accept();
  assert.match(plot.html, /viewBox="0 0 560 170"/);
  rect = { width: 760.1, height: 188.9, left: 30 };
  observers.get(plot)();
  assert.match(plot.html, /viewBox="0 0 760 189" preserveAspectRatio="xMidYMid meet"/);
  assert.match(plot.html, /<rect x="44" y="8" width="708" height="161"/);
  assert.match(plot.html, /<circle [^>]*r="2\.2"/);
  fire(plot, "pointermove", { clientX: 30 + 48 + 700 * (1 - 2400 / 86400) });
  assert.match(dock.textContent, /该池尚无历史观测/);
  rect.width = 0;
  observers.get(plot)();
  assert.match(plot.html, /viewBox="0 0 760 189"/);
  rect.width = 525;
  observers.get(plot)();
  assert.match(plot.html, /viewBox="0 0 525 189"/);
  assert.match(dock.textContent, /该池尚无历史观测/);
  f.view.dispose();
  assert.equal(observers.size, 0);
});

test("W4 coverage, accounting gaps and disconnection have explicit copy", async t => {
  const f = fixture(t);
  const first = packet();
  first.views.overview.usage[0].reasons = ["native_coverage_unknown", "t3_coverage_unknown", "coverage_unknown",
    "openai_coverage_unknown", "anthropic_coverage_unknown", "google_coverage_unknown", "no_coverage",
    "undated_turn", "pending_usage", "t3_hourly_buckets", "refresh_pending", "refresh_failed", "balance_unavailable"];
  first.views.overview.models48h[0].reasons = ["model_unknown"];
  await f.accept(first);
  assert.doesNotMatch(f.breakdown.html + f.models.html, /未约定的原因/);
  assert.match(f.models.html, /未上报模型名称/);
  assert.match(f.breakdown.html, /T3 覆盖状态待确认/);
  await f.accept(Object.assign(new Error("offline"), { status: 401 }));
  assert.equal(f.r1a.querySelector(".source-badge").textContent, "连接中断 · 保留上次读数");
  // The numbers stay as they are, and grow old by their own time.
  assert.deepEqual(f.rows("openai")[0].slice(1, 3), ["60%", "Astra 42,001；Sol 46,002"]);
  f.setTime(Date.parse(observed) + 16 * 60000);
  f.view.render("offline");
  assert.match(f.rows("openai")[0][1], last(60));
  assert.match(f.rows("openai")[0][2], /^Astra 42,001；Sol 46,002（按 60% · /);
});
