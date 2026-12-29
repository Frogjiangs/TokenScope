import assert from "node:assert/strict";
import { getEventListeners } from "node:events";
import { existsSync, readFileSync, readdirSync } from "node:fs";
import { test } from "node:test";
import * as charts from "../../src/TokenScope.App/wwwroot/shared-charts-ui.js";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { applyVariantConfig, DEFAULT_PRODUCTION_CONFIG, parseVariantConfig } from "../../src/TokenScope.App/wwwroot/variant-loader.js";
import { renderQuotaHistoryChart, renderTokenFlowChart } from "../../src/TokenScope.App/wwwroot/variants/v2/charts-wiring.js";
import { slots } from "../../src/TokenScope.App/wwwroot/variants/v2/index.js";

const web = new URL("../../src/TokenScope.App/wwwroot/", import.meta.url);
const variant = new URL("variants/v2/", web);
const minute = 60000, hour = 60 * minute;
const end = Date.parse("2026-12-13T18:00:00Z");
const at = n => new Date(end + n * minute).toISOString();
const color = provider => provider === "deepseek" ? "var(--series-deepseek, #5186f8)" : "var(--series-" + provider + ")";
const drain = () => new Promise(resolve => setImmediate(resolve));
const quotaLine = (provider, scopeKey, poolKey, points) => ({ provider, scopeKey, poolKey, points, reasons: [] });
const observation = (n, usedPercent, gap = null) => ({ at: at(n), usedPercent, gap });
const bucket = (from, to, exact, gap = null) => ({ from: at(from), to: at(to), exact, gap });
const flowLine = (provider, bucketSeconds, buckets) => ({ provider, bucketSeconds, buckets, reasons: [] });
const base = {
  schemaVersion: 1, bootId: "unit-boot", scopeEpoch: 1, snapshotSeq: 1,
  inputRevisions: { codex: 1, claude: 1, t3: 1, ag: 1, backfill: 1 },
  asOf: at(0), validUntil: null, coverage: "complete", refreshState: "ready", refreshPending: false, reasons: [],
};

function dataKey(name) { return name.slice(5).replace(/-([a-z])/g, (_, c) => c.toUpperCase()); }
function simple(el, selector) {
  const structural = selector.replace(/\[[^\]]*\]/g, "");
  const tag = /^[a-z][\w-]*/.exec(structural);
  if (tag && el.tagName !== tag[0]) return false;
  for (const [, id] of structural.matchAll(/#([\w-]+)/g)) if (el.id !== id) return false;
  for (const [, name] of structural.matchAll(/\.([\w-]+)/g)) if (!el.classList.contains(name)) return false;
  for (const [, name, value] of selector.matchAll(/\[([\w-]+)(?:=["']?([^"']*?)["']?)?\]/g)) {
    const actual = el.getAttribute(name);
    if (actual === null || value != null && actual !== value) return false;
  }
  return true;
}

function matches(el, selector) {
  const pieces = selector.trim().split(/\s+(?![^\[]*\])/);
  if (!simple(el, pieces.pop())) return false;
  for (const part of pieces.reverse()) {
    do { el = el.parent; } while (el && !simple(el, part));
    if (!el) return false;
  }
  return true;
}

// Node DOM for the real shared renderer and delegated events. Grid geometry
// is a deterministic fixture; browser pixels are checked in the L3 gate.
class Element extends EventTarget {
  constructor(doc, tag) {
    super();
    this.ownerDocument = doc;
    this.tagName = tag;
  }
  children = [];
  attrs = new Map();
  dataset = {};
  style = { setProperty(name, value) { this[name] = value; } };
  clientWidth = 600;
  text = "";
  clearCount = 0;
  scrollCount = 0;
  listened = new Set();
  classList = {
    contains: name => this.className.split(" ").includes(name),
    toggle: (name, enabled = !this.classList.contains(name)) => {
      const names = new Set(this.className.split(" ").filter(Boolean));
      enabled ? names.add(name) : names.delete(name);
      this.className = [...names].join(" ");
      return enabled;
    },
    add: name => this.classList.toggle(name, true),
    remove: name => this.classList.toggle(name, false),
    replace: (oldName, name) => {
      if (!this.classList.contains(oldName)) return false;
      this.classList.remove(oldName);
      this.classList.add(name);
      return true;
    },
  };
  addEventListener(type, callback, options) {
    this.listened.add(type);
    super.addEventListener(type, callback, options);
  }
  get id() { return this.getAttribute("id") ?? ""; }
  set id(id) { this.setAttribute("id", id); }
  get className() { return this.getAttribute("class") ?? ""; }
  set className(val) { this.setAttribute("class", val); }
  get firstElementChild() { return this.children[0] ?? null; }
  get parentElement() { return this.parent ?? null; }
  get previousElementSibling() { return this.parent?.children[this.parent.children.indexOf(this) - 1] ?? null; }
  get nextElementSibling() { return this.parent?.children[this.parent.children.indexOf(this) + 1] ?? null; }
  get textContent() { return this.text + this.children.map(child => child.textContent).join(""); }
  set textContent(val) { this.replaceChildren(); this.text = String(val); }
  get hidden() { return this.attrs.has("hidden"); }
  set hidden(value) { value ? this.setAttribute("hidden", "") : this.removeAttribute("hidden"); }
  getAttribute(name) {
    return (name.startsWith("data-") ? this.dataset[dataKey(name)] : this.attrs.get(name)) ?? null;
  }
  setAttribute(name, value) {
    if (name.startsWith("data-")) this.dataset[dataKey(name)] = String(value);
    else this.attrs.set(name, String(value));
  }
  hasAttribute(name) { return this.getAttribute(name) !== null; }
  toggleAttribute(name, force = !this.hasAttribute(name)) {
    force ? this.setAttribute(name, "") : this.removeAttribute(name);
    return force;
  }
  before(node) {
    node.remove();
    node.parent = this.parent;
    this.parent.children.splice(this.parent.children.indexOf(this), 0, node);
  }
  removeAttribute(name) {
    if (name.startsWith("data-")) delete this.dataset[dataKey(name)];
    else this.attrs.delete(name);
  }
  append(...nodes) {
    for (let node of nodes) {
      if (typeof node === "string") {
        const text = this.ownerDocument.createElement("#text");
        text.text = node;
        node = text;
      }
      node.remove();
      node.parent = this;
      this.children.push(node);
    }
  }
  appendChild(node) { this.append(node); return node; }
  remove() {
    if (this.contains(this.ownerDocument.activeElement)) this.ownerDocument.activeElement = null;
    if (this.parent) this.parent.children.splice(this.parent.children.indexOf(this), 1);
    this.parent = null;
  }
  replaceChildren(...nodes) {
    this.clearCount++;
    for (const child of [...this.children]) child.remove();
    this.text = "";
    this.append(...nodes);
  }
  contains(node) { return node === this || this.children.some(child => child.contains(node)); }
  matches(selector) { return selector.split(",").some(s => s.trim() === ":popover-open" ? this.popped : matches(this, s)); }
  closest(selector) { return this.matches(selector) ? this : this.parent?.closest(selector) ?? null; }
  querySelectorAll(selector) {
    return this.children.flatMap(child => [...(child.matches(selector) ? [child] : []), ...child.querySelectorAll(selector)]);
  }
  querySelector(selector) { return this.querySelectorAll(selector)[0] ?? null; }
  one(selector) {
    const result = this.querySelector(selector);
    assert.ok(result, "missing " + selector);
    return result;
  }
  focus(options) {
    this.focusOptions = options;
    const old = this.ownerDocument.activeElement;
    if (old === this) return;
    if (old) {
      fire(old, "blur", { relatedTarget: this }, false);
      fire(old, "focusout", { relatedTarget: this });
    }
    this.ownerDocument.activeElement = this;
    fire(this, "focus", { relatedTarget: old }, false);
    fire(this, "focusin", { relatedTarget: old });
  }
  click() { return fire(this, "click"); }
  showPopover() { this.popped = true; }
  hidePopover() { this.popped = false; }
  scrollTo() { this.scrollCount++; }
  getBoundingClientRect() {
    let top = 0, height = 260;
    if (this.classList.contains("chart-legend")) {
      const context = this.previousElementSibling;
      const rows = Number(!context.firstElementChild.classList.contains("ts-reading-active")) +
        Number(!context.children[1].hidden);
      top = 280 + (this.ownerDocument.chartContextGrid ? 38 : 38 * rows);
      height = 22;
    }
    return { x: 10, y: top, left: 10, top, right: 610, bottom: top + height, width: 600, height };
  }
  set innerHTML(markup) { this.replaceChildren(); fragment(this, markup); }
  get innerHTML() { return this.children.map(child => child.outerHTML).join(""); }
  get outerHTML() {
    if (this.tagName === "#text") return this.text;
    return "<" + this.tagName + [...this.attrs].map(([k, v]) => " " + k + '="' + v + '"').join("")
      + ">" + this.text + this.innerHTML + "</" + this.tagName + ">";
  }
}

function fire(el, type, attrs = {}, bubbles = true) {
  const event = new Event(type, { cancelable: true });
  Object.defineProperties(event, Object.fromEntries(Object.entries({ target: el, ...attrs }).map(([key, value]) =>
    [key, { value }])));
  let stopped = false;
  event.stopPropagation = () => { stopped = true; };
  for (let node = el; node && !stopped; node = node.parent) {
    node.dispatchEvent(event);
    if (!bubbles) break;
  }
  return event;
}

function fragment(root, markup) {
  const stack = [root];
  const voidTags = new Set(["br", "hr", "input", "meta", "link", "img", "source", "wbr"]);
  for (const chunk of markup.match(/<!--[\s\S]*?-->|<[^>]*>|[^<]+/g) ?? []) {
    if (chunk.startsWith("<!")) continue;
    const closing = /^<\/([\w-]+)/.exec(chunk);
    if (closing) {
      const index = stack.findLastIndex(node => node.tagName === closing[1]);
      if (index > 0) stack.length = index;
      continue;
    }
    const start = /^<([\w-]+)/.exec(chunk);
    const parent = stack.at(-1);
    if (!start) {
      // Preserve text for reading assertions without adding text to .children.
      parent.text += chunk.replaceAll("&amp;", "&").replaceAll("&quot;", '"');
      continue;
    }
    const node = root.ownerDocument.createElement(start[1]);
    for (const [, name, dq, sq, plain] of chunk.slice(start[0].length, -1)
      .matchAll(/([^\s=/>]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+)))?/g)) {
      node.setAttribute(name, (dq ?? sq ?? plain ?? "").replaceAll("&quot;", '"').replaceAll("&#39;", "'")
        .replaceAll("&lt;", "<").replaceAll("&gt;", ">").replaceAll("&amp;", "&"));
    }
    parent.append(node);
    if (!voidTags.has(node.tagName) && !chunk.endsWith("/>")) stack.push(node);
  }
}

function fixture() {
  const cssPath = new URL("variant.css", variant);
  const css = existsSync(cssPath) ? readFileSync(cssPath, "utf8") : null;
  const grid = /\.chart-context\s*\{[^{}]*\bdisplay\s*:\s*grid[^{}]*grid-template-areas\s*:\s*["']ctx["']/.test(css ?? "");
  const overlap = /\.chart-context\s*>\s*:is\(\.glance-caption,\s*\.plot-readout\)\s*\{[^{}]*grid-area\s*:\s*ctx/.test(css ?? "");
  const doc = new Element(null, "#document");
  Object.assign(doc, {
    ownerDocument: doc, chartContextGrid: css ? grid && overlap : true, activeElement: null,
    createElement: tag => new Element(doc, tag), createElementNS: (_ns, tag) => new Element(doc, tag),
    getElementById: id => doc.querySelector("#" + id), location: new URL("http://localhost/"),
    defaultView: Object.assign(new EventTarget(), { innerWidth: 1440, innerHeight: 900, scrollTo() { doc.scrollCount++; } }),
  });
  doc.defaultView.document = doc;
  const body = readFileSync(new URL("index.html", web), "utf8")
    .replace(/<script\b[\s\S]*?<\/script>/gi, "");
  fragment(doc, body);
  doc.documentElement = doc.one("html");
  doc.head = doc.one("head");
  doc.body = doc.one("body");
  return doc;
}

function record() {
  const draws = [];
  const bundle = { ...charts };
  for (const key of ["renderMultiQuotaChart", "renderMultiTokenFlowChart"]) {
    bundle[key] = (el, opts) => {
      const handle = charts[key](el, opts);
      const call = { el, opts, destroyed: 0, hovers: [] };
      draws.push(call);
      return {
        destroy() { call.destroyed++; handle.destroy(); },
        setExternalHover(t) { call.hovers.push(t); handle.setExternalHover(t); },
      };
    };
  }
  return { charts: bundle, draws, last: () => draws.at(-1) };
}

function context(rec, extra = {}) {
  return { ...rec, cards, tz: "UTC", panel: { header: base, balances: [], usage: [], history: [], flow: [], models: [],
    googleMeta: new Map() }, rangeState: { quotaDays: 1, flowKey: "1h" }, filterState: {},
    accountLabels: { school: "机构", personal: "个人" }, schemeB: { activeAccount: "school", header: base, accounts: [] },
    agObs: { header: base, pools: [], flow: [], usage: [], instances: [] }, store: { fence: () => base },
    format: { modelSeries: () => "model-1", windowLabel: seconds => seconds + " 秒",
      number: value => Number(value).toLocaleString("zh-CN"), formatTokens: String }, ...extra };
}
const active = slot => slot.one("button[data-range][aria-pressed=true]").dataset.range;

test("actual quota engine keeps the reading dock and legend in place; time and focus survive replacement", () => {
  const doc = fixture(), slot = doc.one("#ov-r2a"), rec = record(), ctx = context(rec);
  ctx.panel.history = [quotaLine("openai", "official", "primary", [
    observation(-54, 20), observation(-48, 16, "gap"), observation(-42, 0, "reset"),
  ])];
  let handle = renderQuotaHistoryChart(slot, ctx);
  const frame = () => slot.one(".ts-chart-frame");
  const legend = slot.one(".chart-legend"), dock = slot.one(".plot-readout");
  const rect = legend.getBoundingClientRect();
  assert.equal(frame().contains(dock), false);
  assert.equal(slot.one(".v2-chart-host").classList.contains("glance-plot"), false);
  frame().focus();
  fire(frame(), "keydown", { key: "Home" });
  assert.match(dock.textContent, /80%/);
  assert.deepEqual(legend.getBoundingClientRect(), rect);
  assert.equal(slot.one(".chart-legend"), legend);

  const first = rec.last();
  handle.dispose();
  handle.dispose();
  handle = renderQuotaHistoryChart(slot, ctx);
  assert.equal(first.destroyed, 1);
  assert.equal(doc.activeElement, frame());
  assert.deepEqual(frame().focusOptions, { preventScroll: true });
  assert.ok(rec.last().hovers.includes(Date.parse(at(-54))));
  assert.match(dock.textContent, /80%/);

  fire(frame(), "keydown", { key: "ArrowRight" });
  assert.match(dock.textContent, /84%/);
  fire(frame(), "keydown", { key: "PageDown" });
  assert.match(dock.textContent, /100%.*重置/);
  fire(frame(), "keydown", { key: "PageUp" });
  assert.match(dock.textContent, /80%/);
  fire(frame(), "keydown", { key: "Escape" });
  assert.equal(rec.last().hovers.at(-1), null);
  assert.equal(dock.hidden, true);
  fire(frame(), "pointermove", { clientX: 590, pointerType: "mouse" });
  assert.equal(dock.hidden, false);
  assert.deepEqual(legend.getBoundingClientRect(), rect);
  fire(frame(), "pointerout", { relatedTarget: legend, pointerType: "mouse" });
  assert.equal(rec.last().hovers.at(-1), null);
  assert.equal(dock.hidden, true);
  fire(frame(), "pointerup", { clientX: 590, pointerType: "touch" });
  assert.equal(dock.hidden, false);
  slot.one("button[data-range]").focus();
  assert.equal(rec.last().hovers.at(-1), null);
  fire(frame(), "click", { clientX: 590 });
  assert.equal(dock.hidden, false);
  const clears = slot.clearCount;
  const readoutClears = dock.one(".ts-chart-readout").clearCount;
  const chart = slot.one(".ts-chart");
  handle.deactivate();
  assert.equal(dock.one(".ts-chart-readout").clearCount, readoutClears);
  assert.equal(slot.one(".ts-chart"), chart);
  assert.equal(slot.clearCount, clears);
  assert.equal(doc.scrollCount, 0);
  for (const event of ["pointerover", "pointerout", "focusin", "focusout", "click", "keydown"]) assert.ok(slot.listened.has(event));
  assert.equal(slot.querySelectorAll("[title]").length, 0);
  handle.dispose();
});

test("overview preserves per-slot requested pills, committed labels and anchors on failure, and commits an empty packet", async () => {
  const doc = fixture(), quota = doc.one("#ov-r2a"), flow = doc.one("#ov-r2b"), rec = record(), ctx = context(rec);
  ctx.rangeState.quotaData = [quotaLine("openai", "official", "primary", [observation(-20, 23)])];
  let q, f, selected, fail;
  const remount = slot => {
    if (slot === "quota") { q?.dispose(); q = renderQuotaHistoryChart(quota, ctx); }
    else { f?.dispose(); f = renderTokenFlowChart(flow, ctx); }
  };
  ctx.setQuotaRange = days => {
    selected = days;
    ctx.rangeState.quotaLoading = true;
    remount("quota");
    return new Promise(resolve => {
      fail = () => {
        Object.assign(ctx.rangeState, { quotaLoading: false, quotaError: "request_failed" });
        remount("quota");
        resolve(false);
      };
    });
  };
  let requestedFlow;
  ctx.setFlowRange = (...args) => { requestedFlow = args; ctx.rangeState.flowLoading = true; remount("flow"); };
  ctx.setFilter = (kind, key) => { ctx.filterState[kind + "Provider"] = key; remount(kind); };
  remount("quota");
  remount("flow");
  assert.deepEqual(quota.querySelectorAll("button[data-range]").map(el => el.dataset.range), ["1d", "7d", "14d", "30d"]);
  assert.deepEqual(flow.querySelectorAll("button[data-range]").map(el => el.dataset.range), ["1h", "6h", "24h", "7d"]);
  assert.deepEqual(quota.querySelectorAll("button[data-filter]").map(el => el.dataset.filter), ["all", "openai", "anthropic", "google"]);
  quota.one('button[data-range="14d"]').click();
  assert.equal(selected, 14);
  assert.equal(active(quota), "14d");
  assert.equal(active(flow), "1h");
  assert.match(quota.one(".glance-caption").textContent, /更新中 · 仍显示已提交窗口.*近 1 天.*本地时间.*18:00/);
  assert.equal(quota.querySelector(".v2-chart-status"), null);
  flow.one('button[data-range="24h"]').click();
  assert.deepEqual(requestedFlow, ["24h", "24h", 900]);
  assert.equal(active(flow), "24h");
  assert.match(flow.one("h2").textContent, /近 1 小时/);
  fail();
  assert.equal(active(quota), "1d");
  assert.match(quota.textContent, /更新失败.*请求失败/);
  quota.one('button[data-chart-action="retry"]').click();
  assert.equal(selected, 14);
  assert.equal(active(quota), "14d");
  assert.doesNotMatch(quota.textContent, /更新失败/);
  Object.assign(ctx.rangeState, { quotaDays: 14, quotaLoading: false, quotaError: null, quotaData: [],
    quotaHeader: { ...base, asOf: at(12) } });
  remount("quota");
  assert.equal(active(quota), "14d");
  assert.equal(rec.last().opts.endMs, Date.parse(at(12)));
  assert.equal(rec.last().opts.startMs, Date.parse(at(12)) - 14 * 24 * hour);
  assert.ok(rec.last().opts.series.every(line => line.points.length === 0));
  assert.equal(quota.one(".ts-chart-frame").classList.contains("empty"), true);
  quota.one('button[data-filter="google"]').click();
  assert.equal(rec.last().opts.activeFilterKey, "google");
  assert.equal(ctx.filterState.flowProvider, undefined);
  q.dispose();
  f.dispose();
});

test("R1: retry chooses the latest failed window after two failures and another store render", () => {
  const doc = fixture(), slot = doc.one("#ov-r2a"), ctx = context(record());
  let handle;
  const requests = [];
  const paint = (loading, error) => {
    Object.assign(ctx.rangeState, { quotaLoading: loading, quotaError: error });
    handle?.dispose();
    handle = renderQuotaHistoryChart(slot, ctx);
  };
  ctx.setQuotaRange = days => { requests.push(days); paint(true, null); };
  paint(false, null);
  for (const key of ["7d", "30d"]) {
    slot.one(`button[data-range="${key}"]`).click();
    assert.equal(active(slot), key);
    paint(false, "superseded");
    assert.equal(active(slot), "1d");
    assert.match(slot.one(".v2-chart-status").textContent, /请求已被更新的请求取代/);
  }
  paint(false, "superseded");
  slot.one('button[data-chart-action="retry"]').click();
  assert.deepEqual(requests, [7, 30, 30]);
  assert.equal(active(slot), "30d");
  handle.dispose();
});

test("chart captions and failures localize store, coverage and shared glance reasons", () => {
  const doc = fixture(), slot = doc.one("#ov-r2b"), ctx = context(record(), { tz: "America/New_York" });
  ctx.panel.flow = [{ ...flowLine("anthropic", 60, []), reasons: ["pending_usage", "no_scale", "future_reason"] }];
  ctx.rangeState.flowError = "stale_boot";
  const handle = renderTokenFlowChart(slot, ctx);
  assert.match(slot.one(".glance-caption").textContent, /本地时间.*来源重叠用量待核实.*无绝对容量刻度/);
  assert.match(slot.one(".v2-chart-status").textContent, /服务已重启/);
  assert.doesNotMatch(slot.textContent, /stale_boot|pending_usage|no_scale|future_reason|America\/New_York/);
  handle.dispose();
});

test("projected quota honors explicit resets and keeps the reset deadline and zero readings", t => {
  const doc = fixture(), slot = doc.one("#ov-r2a"), rec = record(), ctx = context(rec);
  ctx.panel.history = [quotaLine("openai", "official", "primary", [
    { ...observation(-45, 100), resetAt: at(-40) },
    { ...observation(-40, 0, "gap"), reset: true, resetAt: end + minute },
    { ...observation(-35, 10, "reset"), reset: false },
    observation(-30, 0, "reset"),
  ])];
  const q = renderQuotaHistoryChart(slot, ctx);
  t.after(() => q.dispose());
  assert.deepEqual(rec.last().opts.series[0].points, [
    { at: at(-45), remainingPercent: 0, resetAt: end - 40 * minute },
    { at: at(-40), remainingPercent: 100, isReset: true, resetAt: end + minute },
    { at: at(-35), breakBefore: true, remainingPercent: 90 },
    { at: at(-30), remainingPercent: 100, isReset: true },
  ]);
  const frame = slot.one(".ts-chart-frame");
  fire(frame, "keydown", { key: "Home" });
  fire(frame, "keydown", { key: "ArrowRight" });
  assert.match(slot.one(".plot-readout").textContent, /100%.*重置/);
});

test("old Claude reset tags distinguish seconds of drift from a new window and defer to explicit flags", t => {
  const doc = fixture(), slot = doc.one("#ov-r2a"), rec = record(), ctx = context(rec);
  const deadline = end - 90 * minute;
  ctx.panel.history = [quotaLine("anthropic", school.scopeKey, "shared-key", [
    { ...observation(-115, 100, "reset"), resetAt: deadline + 3000 },
    { ...observation(-120, 90), resetAt: at(-90) },
    { ...observation(-80, 0, "reset"), resetAt: deadline + 3000 },
    { ...observation(-70, 100, "reset"), resetAt: at(80), reset: false },
    { ...observation(-45, 0, "reset"), resetAt: at(90) },
    { ...observation(-10, null, "reset"), resetAt: at(90), reset: true },
  ])];
  const q = renderQuotaHistoryChart(slot, ctx);
  t.after(() => q.dispose());
  assert.deepEqual(rec.last().opts.series[0].points, [
    { at: at(-120), remainingPercent: 10, resetAt: deadline },
    { at: at(-115), remainingPercent: 0, resetAt: deadline + 3000 },
    { at: at(-80), remainingPercent: 100, resetAt: deadline + 3000, isReset: true },
    { at: at(-70), breakBefore: true, remainingPercent: 0, resetAt: end + 80 * minute },
    { at: at(-45), remainingPercent: 100, resetAt: end + 90 * minute, isReset: true },
    { at: at(-10), isGap: true, resetAt: end + 90 * minute, isReset: true },
  ]);
  assert.equal(slot.querySelectorAll(".quota-reset-marker").length, 3);
});

test("a missing Claude reading keeps its gap without turning three seconds of deadline drift into a reset", t => {
  const doc = fixture(), slot = doc.one("#ov-r2a"), rec = record(), ctx = context(rec);
  const noon = -6 * 60, deadline = end + noon * minute;
  ctx.panel.history = [quotaLine("anthropic", school.scopeKey, "shared-key", [
    { ...observation(noon - 60, 90), resetAt: at(noon) },
    { ...observation(noon - 40, null, "missing_percent"), resetAt: at(noon) },
    { ...observation(noon - 20, 100, "reset"), resetAt: deadline + 3000 },
  ])];
  const q = renderQuotaHistoryChart(slot, ctx);
  t.after(() => q.dispose());
  assert.deepEqual(rec.last().opts.series[0].points, [
    { at: at(noon - 60), remainingPercent: 10, resetAt: deadline },
    { at: at(noon - 40), isGap: true, resetAt: deadline },
    { at: at(noon - 20), remainingPercent: 0, resetAt: deadline + 3000 },
  ]);
  assert.equal(slot.querySelectorAll(".gap-marker").length, 1);
  assert.equal(slot.querySelector(".quota-reset-marker"), null);
  const frame = slot.one(".ts-chart-frame"), dock = slot.one(".plot-readout");
  fire(frame, "keydown", { key: "End" });
  assert.match(dock.textContent, /0%/);
  assert.doesNotMatch(dock.textContent, /重置/);
  fire(frame, "keydown", { key: "ArrowLeft" });
  assert.doesNotMatch(dock.textContent, /%/);
});

const noon = -6 * 60;
const timed = (n, used, deadline, gap) => ({ ...observation(n, used, gap), resetAt: at(deadline) });

function quotaHistory(t, source, points, provider = "anthropic") {
  const ctx = context(record());
  const slot = fixture().one(source === "projected" ? "#ov-r2a" : provider === "google" ? "#gg-r2a" : "#an-r2a");
  if (source === "projected") {
    ctx.panel.history = [{ ...quotaLine(provider, school.scopeKey, "shared-key", points), pool: { windowSeconds: 18000 } }];
  } else if (provider === "google") {
    ctx.agObs.pools = [{ instanceKey: "site", poolKey: "p", windowSeconds: 18000,
      history: points.map(p => ({ checkedAt: p.at, resetAt: p.resetAt, reset: p.reset,
        remainingPercent: p.usedPercent == null ? null : 100 - p.usedPercent,
        state: p.usedPercent == null ? "missing" : p.resetAt ? "observed" : "no_reset" })),
      transitions: points.filter(p => p.gap).map(p => ({ to: p.at, kind: p.gap })),
    }];
  } else {
    ctx.schemeB.accounts = [{ ...school, history: points.map(p => ({
      ...school.history[0], observedAt: p.at, resetAt: p.resetAt, usedPercent: p.usedPercent, reset: p.reset,
      state: p.gap && p.gap !== "reset" ? p.gap : "observed",
    })) }];
  }
  const chart = renderQuotaHistoryChart(slot, ctx);
  t.after(() => chart.dispose());
  const frame = slot.one(".ts-chart-frame");
  return {
    slot, frame, points: ctx.last().opts.series[0].points,
    read(key) {
      fire(frame, "keydown", { key });
      return slot.one(".ts-readout-val").textContent;
    },
  };
}

function assertSeparateWindows(slot, markers = 0) {
  assert.equal(slot.querySelectorAll(".ts-bridge-path").length, 0);
  assert.equal(slot.querySelectorAll(".quota-reset-marker").length, markers);
  const runs = slot.one(".quota-history-line").getAttribute("d").match(/M/g)?.length ?? 0;
  assert.equal(runs + slot.querySelectorAll(".history-singletons circle").length, 2);
}

for (const source of ["projected", "native"]) {
  function inspectClaude(t, gap, usedPercent, last = 50) {
    const { slot, read } = quotaHistory(t, source, [
      timed(noon - 60, 50, noon), timed(noon - 40, usedPercent, noon, gap),
      timed(noon - 20, 100 - last, noon + 3 / 60, "reset"),
    ]);
    assert.equal(read("End"), last + "%");
    const middle = read("ArrowLeft");
    assert.equal(read("ArrowLeft"), "50%");
    assert.equal(slot.querySelector(".quota-reset-marker"), null);
    return { slot, middle };
  }

  test(`${source} Claude conflicts and unused inactive pools stop both flat lines and bridges`, t => {
    for (const [gap, used, label] of [["conflict", null, "冲突"], ["inactive", 0, "未生效"], ["inactive", null, "未生效"]]) {
      for (const last of [50, 0]) {
        const { slot, middle } = inspectClaude(t, gap, used, last);
        assert.equal(middle, label);
        assert.equal(slot.one(".quota-history-line").getAttribute("d"), "");
        assert.equal(slot.querySelector(".ts-bridge-path"), null);
      }
    }
  });

  test(`${source} Claude keeps measured inactive usage and the normal missing-percent rule`, t => {
    assert.equal(inspectClaude(t, "inactive", 8).middle, "92%");
    assert.equal(inspectClaude(t, "inactive", 100).middle, "0%");
    assert.equal(inspectClaude(t, "missing_percent", null).middle, "50%");
    const changed = inspectClaude(t, "missing_percent", null, 0);
    assert.equal(changed.middle, "暂无");
    assert.ok(changed.slot.querySelector(".ts-bridge-path"));
  });

  for (const last of [50, 90]) {
    test(`${source} Claude never connects two observations across noon, ending at ${last}%`, t => {
      const { slot, frame, read } = quotaHistory(t, source, [
        timed(noon - 20, 50, noon), timed(noon + 30, 100 - last, noon + 300),
      ]);
      const { left, width } = frame.getBoundingClientRect();
      fire(frame, "pointermove", { clientX: left + width * (1 + (noon + 5) / 1440), pointerType: "mouse" });
      assert.match(frame.getAttribute("aria-valuetext"), /12:05.*已重置/);
      assert.equal(slot.one(".ts-readout-val").textContent, "已重置");
      assert.equal(read("Home"), "50%");
      assert.equal(read("End"), last + "%");
      assertSeparateWindows(slot);
    });
  }

  test(`${source} Claude does not borrow a balance when the missing sample carries the next deadline`, t => {
    for (const last of [0, 90]) {
      const history = [timed(noon - 10, 100, noon), timed(noon + 5, null, noon + 300, "missing_percent"),
        timed(noon + 15, 100 - last, noon + 300)];
      for (const reset of [undefined, true]) {
        history[2].reset = reset;
        const { slot, read } = quotaHistory(t, source, history);
        assert.equal(read("End"), last + "%");
        assert.equal(read("ArrowLeft"), "暂无");
        assert.equal(read("ArrowLeft"), "0%");
        assertSeparateWindows(slot, reset ? 1 : 0);
      }
    }
  });

  test(`${source} Claude keeps a deadline across real untimed usage and expires it only once`, t => {
    const { slot, points, read } = quotaHistory(t, source, [
      timed(noon - 20, 0, noon), observation(noon - 10, 100), observation(noon, 100),
      observation(noon + 5, 0), timed(noon + 15, 10, noon + 300),
    ]);
    assert.deepEqual(points.map(p => p.remainingPercent), [100, 0, 0, 100, 90]);
    assert.deepEqual(points.filter(p => p.breakBefore).map(p => p.at), [at(noon)]);
    assert.ok(points.slice(1, 4).every(p => p.resetAt === undefined));
    assert.deepEqual(["Home", "ArrowRight", "ArrowRight", "ArrowRight", "End"].map(read),
      ["100%", "0%", "0%", "100%", "90%"]);
    assertSeparateWindows(slot);
  });

  test(`${source} Claude compares real deadlines across untimed readings and a gap before expiry`, t => {
    for (const shift of [121 / 60, 10]) {
      const { slot, points, read } = quotaHistory(t, source, [
        timed(noon - 60, 12, noon), observation(noon - 50, 100, "reset"),
        timed(noon - 40, null, noon + shift, "missing_percent"), timed(noon - 20, 40, noon + shift),
      ]);
      assert.equal(read("End"), "60%");
      assert.equal(read("ArrowLeft"), "暂无");
      assert.equal(read("ArrowLeft"), "0%");
      assert.equal(points.find(p => p.at === at(noon - 50)).resetAt, undefined);
      assert.equal(slot.querySelectorAll(".quota-reset-marker").length, 0);
      if (shift === 10) assertSeparateWindows(slot);
      else assert.equal(slot.querySelectorAll(".ts-bridge-path").length, 1);
    }
  });
}

test("a reported reset without a deadline retires the old cutoff even before a missing reading", t => {
  for (const source of ["projected", "native"]) {
    const { slot, read } = quotaHistory(t, source, [
      timed(noon - 60, 100, noon), { ...observation(noon - 30, 0), reset: true },
      observation(noon + 5, null, "missing_percent"), timed(noon + 15, 0, noon + 300),
    ]);
    assert.equal(read("End"), "100%");
    assert.equal(read("ArrowLeft"), "100%");
    assertSeparateWindows(slot, 1);
  }
});

for (const [provider, source] of [["google", "native"], ["google", "projected"], ["openai", "projected"]]) {
  // Google can tag an ordinary gap. OpenAI uses that tag to separate account runs.
  const gap = provider === "google" ? "gap" : null;
  test(`${source} ${provider} separates windows across missing percentages and deadlines`, t => {
    for (const last of [0, 90]) {
      const { slot, read } = quotaHistory(t, source, [
        timed(noon - 20, 50, noon), observation(noon - 15, null, "missing"), observation(noon - 10, 100, gap),
        observation(noon + 5, null, "missing"), timed(noon + 15, 100 - last, noon + 300, gap),
        timed(noon + 25, 0, noon + 300),
      ], provider);
      assert.equal(read("End"), "100%");
      assert.equal(read("ArrowLeft"), last + "%");
      assert.equal(read("ArrowLeft"), "暂无");
      assert.equal(read("ArrowLeft"), "0%");
      assert.equal(slot.querySelectorAll(".ts-bridge-path").length, 1, "only the earlier same-window gap");
      assert.equal(slot.querySelectorAll(".quota-reset-marker").length, 0);
    }
  });

  test(`${source} ${provider} keeps an unused moving window together, but a real zero rules out idleness`, t => {
    for (const used of [0, 100]) {
      const { slot, points, read } = quotaHistory(t, source, [
        timed(-540, 0, -240), observation(-510, used), timed(-480, 0, -180, gap),
        timed(-180, 0, 120, gap), timed(-150, 0, 150, gap),
      ], provider);
      assert.deepEqual(points.filter(p => p.breakBefore).map(p => p.at), used ? [at(-480), at(-180)] : [at(-180)]);
      assert.equal(read("Home"), "100%");
      assert.equal(read("ArrowRight"), 100 - used + "%");
      assert.equal(read("End"), "100%");
      assert.equal(slot.querySelectorAll(".ts-bridge-path").length, 0);
      assert.equal(slot.querySelectorAll(".quota-reset-marker").length, 0);
      assert.equal(slot.one(".quota-history-line").getAttribute("d").match(/M/g).length, 2);
    }
  });
}

test("Claude gaps preserve old reset tags with no earlier deadline or a crossed window and honor explicit flags", t => {
  const doc = fixture(), slot = doc.one("#ov-r2a"), rec = record(), ctx = context(rec);
  const deadline = end - 180 * minute;
  ctx.panel.history = [quotaLine("anthropic", school.scopeKey, "shared-key", [
    observation(-270, null, "missing_percent"),
    { ...observation(-240, 90, "reset"), resetAt: deadline },
    { ...observation(-210, null, "missing_percent"), resetAt: deadline },
    { ...observation(-175, 0, "reset"), resetAt: deadline + 3000 },
    { ...observation(-140, null, "missing_percent"), reset: true, resetAt: at(120) },
    { ...observation(-100, 0, "reset"), reset: false, resetAt: at(180) },
  ])];
  const q = renderQuotaHistoryChart(slot, ctx);
  t.after(() => q.dispose());
  const points = rec.last().opts.series[0].points;
  assert.deepEqual(points.filter(p => p.isReset).map(p => p.at), [at(-240), at(-175), at(-140)]);
  assert.deepEqual(points.filter(p => !p.isGap).map(p => p.remainingPercent), [10, 100, 100]);
  assert.equal(slot.querySelectorAll(".quota-reset-marker").length, 3);
  assert.equal(slot.querySelector(".ts-bridge-path"), null);
});

test("inactive and missing readings keep reported resets without connecting equal balances across them", t => {
  const doc = fixture(), slot = doc.one("#ov-r2a"), rec = record(), ctx = context(rec);
  const ten = -8 * 60;
  ctx.panel.history = [quotaLine("anthropic", school.scopeKey, "shared-key", [
    observation(ten, 100),
    { ...observation(ten + 1, 0, "inactive"), reset: true, resetAt: at(ten + 301) },
    observation(ten + 2, 100),
    { ...observation(ten + 30, null), reset: true, resetAt: end },
    observation(ten + 31, 0),
  ])];
  const q = renderQuotaHistoryChart(slot, ctx);
  t.after(() => q.dispose());
  assert.deepEqual(rec.last().opts.series[0].points, [
    { at: at(ten), remainingPercent: 0 },
    { at: at(ten + 1), isGap: true, isInactive: true, isReset: true, resetAt: Date.parse(at(ten + 301)) },
    { at: at(ten + 2), remainingPercent: 0 },
    { at: at(ten + 30), isGap: true, isReset: true, resetAt: end },
    { at: at(ten + 31), remainingPercent: 100 },
  ]);
  assert.equal(slot.querySelectorAll(".quota-reset-marker").length, 2);
  assert.equal(slot.one(".quota-history-line").getAttribute("d"), "");
  assert.equal(slot.querySelector(".ts-bridge-path"), null);
});

test("local OpenAI resets at the clipped start and inside the chart are breaks, never account markers", t => {
  const slot = fixture().one("#ov-r2a"), ctx = context(record());
  ctx.panel.history = [quotaLine("openai", "legacy", "primary", [
    { ...timed(-150, 20, 60, "reset"), reset: true }, timed(-140, 20, 60),
    timed(-100, 100, 60, "reset"), timed(-90, 0, 60),
    { ...timed(-50, 0, 60), reset: true }, timed(-40, 80, 60),
  ])];
  const chart = renderQuotaHistoryChart(slot, ctx);
  t.after(() => chart.dispose());
  const line = ctx.last().opts.series[0];
  assert.equal(slot.querySelectorAll(".quota-reset-marker").length, 0);
  assert.equal(slot.querySelector(".quota-reset-legend"), null);
  assert.match(slot.one(".chart-legend").textContent, /OpenAI · 本机记录（账户未核实） · 5 小时会话池/);
  assert.equal(line.localObservations, true);
  assert.ok(line.points.every(p => !p.isReset && p.resetAt === end + hour));
  assert.deepEqual(line.points.filter(p => p.breakBefore).map(p => p.at), [-150, -100, -50].map(at));
  assert.deepEqual(line.points.map(p => p.remainingPercent), [80, 80, 0, 100, 100, 20]);
  assert.equal(slot.one('.quota-history-line[data-source="local"]').getAttribute("d").match(/M/g).length, 3);
  assert.equal(slot.querySelectorAll(".ts-bridge-path").length, 0);
  const frame = slot.one(".ts-chart-frame");
  for (const [i, value] of ["80%", "80%", "0%", "100%", "100%", "20%"].entries()) {
    fire(frame, "keydown", { key: i ? "ArrowRight" : "Home" });
    assert.equal(slot.one(".ts-readout-val").textContent, value);
    assert.match(slot.one(".ts-readout-label").textContent, /账户未核实/);
    assert.doesNotMatch(slot.one(".ts-readout-meta").textContent, /重置/);
  }
});

test("a local OpenAI break leaves simultaneous verified and other-provider resets with their owners", t => {
  const slot = fixture().one("#ov-r2a"), ctx = context(record());
  const rows = [observation(-150, 50), observation(-110, 50, "reset"),
    { ...observation(-70, 0, "gap"), reset: true }, observation(-40, 0)];
  ctx.panel.history = [
    quotaLine("openai", "legacy", "secondary", rows.map(p => p.reset ? { ...p, usedPercent: null } : p)),
    quotaLine("openai", "verified", "secondary", rows),
    quotaLine("anthropic", "legacy", "secondary", [{ ...observation(-40, 0), reset: true }]),
  ];
  const chart = renderQuotaHistoryChart(slot, ctx);
  t.after(() => chart.dispose());
  const [local, official, other] = ctx.last().opts.series;
  assert.deepEqual(local.points.filter(p => p.breakBefore).map(p => p.at), [at(-110), at(-70)]);
  assert.ok(local.points[2].isGap);
  assert.ok(local.points.every(p => !p.isReset));
  assert.deepEqual(official.points.filter(p => p.isReset).map(p => p.at), [at(-110), at(-70)]);
  assert.ok(!official.localObservations && !other.localObservations);
  assert.equal(official.label, "OpenAI · 7 天全模型池");
  assert.deepEqual(slot.querySelectorAll(".quota-reset-marker").map(m => m.getAttribute("aria-label")),
    [official, official, other].map(line => line.label + " · 重置"));
  const frame = slot.one(".ts-chart-frame");
  fire(frame, "keydown", { key: "End" });
  fire(frame, "keydown", { key: "ArrowLeft" });
  assert.equal(slot.one(".ts-readout-val").textContent, "暂无");
  assert.match(slot.querySelectorAll(".ts-chart-reading")[1].textContent, /100%.*重置/);
});

test("OpenAI history names and dashes follow the published duration, with old keys as a fallback", () => {
  const doc = fixture(), slot = doc.one("#ov-r2a"), rec = record(), ctx = context(rec);
  for (const [key, seconds, name, dash] of [
    ["primary", 604800, "7 天全模型池", "6 4"], ["primary", 18000, "5 小时会话池"],
    ["secondary", 18000, "5 小时会话池"], ["primary", 86400, "额度池"],
    ["secondary", 86400, "额度池"], ["primary", undefined, "5 小时会话池"],
    ["secondary", null, "7 天全模型池", "6 4"],
  ]) {
    const row = quotaLine("openai", "official", key, [observation(-5, 0)]);
    if (seconds !== undefined) row.pool = { windowSeconds: seconds };
    ctx.panel.history = [row];
    const q = renderQuotaHistoryChart(slot, ctx);
    const line = rec.last().opts.series[0];
    assert.deepEqual([line.label, line.dash], ["OpenAI · " + name, dash], key + " " + seconds);
    q.dispose();
  }
});

test("quota history uses its own pool identity ahead of current account and Google metadata", t => {
  const doc = fixture(), slot = doc.one("#ov-r2a"), rec = record(), ctx = context(rec);
  ctx.schemeB.accounts = [school];
  ctx.panel.googleMeta.set(JSON.stringify(["site", "p"]), { groupName: "当前池", windowSeconds: 18000 });
  ctx.rangeState.quotaData = [
    { ...quotaLine("anthropic", school.scopeKey, "shared-key", [observation(-20, 15)]),
      pool: { slot: "personal", scope: "weekly_scoped", model: "claude-fable-5-2" } },
    { ...quotaLine("google", "site", "p", [observation(-20, 10)]),
      pool: { poolName: "历史周池", windowSeconds: 604800 } },
  ];
  const q = renderQuotaHistoryChart(slot, ctx);
  t.after(() => q.dispose());
  const [account, google] = rec.last().opts.series;
  assert.equal(account.label, "Anthropic · 个人 · 7 天 Fable 池");
  assert.equal(account.color, "var(--v2-series-anthropic-personal)");
  assert.equal(account.dash, "1 4");
  assert.equal(google.label, "Google · 历史周池");
  assert.equal(google.dash, "6 4");
});

test("pool dashes and colors are exact; real steps, partial, gaps and measured zero keep their meanings", () => {
  const doc = fixture(), rec = record(), ctx = context(rec);
  const school = { slot: "school", scopeKey: "selected", pools: [
    { poolKey: "p1", scope: "five_hour" }, { poolKey: "p2", scope: "weekly_all" }, { poolKey: "p3", scope: "weekly_opus" },
  ] };
  ctx.schemeB.accounts = [school, personal];
  ctx.panel.history = [
    ...school.pools.map(pool => quotaLine("anthropic", school.scopeKey, pool.poolKey, [observation(-45, 35)])),
    quotaLine("anthropic", personal.scopeKey, "shared-key", [observation(-45, 19)]),
    quotaLine("google", "site", "p", [observation(-50, 42), observation(-45, 40, "reset"), observation(-40, 120)]),
  ];
  ctx.panel.googleMeta.set(JSON.stringify(["site", "p"]), { poolName: "原生池", windowSeconds: 604800 });
  const q = renderQuotaHistoryChart(doc.one("#ov-r2a"), ctx);
  const quota = rec.last().opts.series;
  assert.deepEqual(quota.filter(line => line.provider === "anthropic").map(line => [line.color, line.dash]),
    [[color("anthropic"), undefined], [color("anthropic"), "6 4"], [color("anthropic"), "1 4"],
      ["var(--v2-series-anthropic-personal)", undefined]]);
  assert.deepEqual(doc.querySelectorAll("#ov-r2a .legend-line").map(node => node.style.color), quota.map(line => line.color));
  assert.match(quota[3].label, /个人 · 5 小时会话池/);
  assert.equal(Object.hasOwn(quota[0], "dash"), false);
  const native = quota.find(line => line.provider === "google");
  assert.equal(native.color, color("google"));
  assert.equal(native.dash, "6 4");
  assert.match(native.label, /原生池/);
  assert.deepEqual(native.points, [
    { at: at(-50), remainingPercent: 58 }, { at: at(-45), breakBefore: true, remainingPercent: 60 },
    { at: at(-40), isGap: true },
  ]);

  ctx.panel.flow = [
    flowLine("openai", 60, [{ ...bucket(-60, -59, 0), openaiEstimatedDelta: 99 },
      bucket(-59, -58, null, "no_coverage"), bucket(-58, -57, 7, "partial")]),
    flowLine("google", 3600, [bucket(-60, 0, 130, "partial")]),
    flowLine("anthropic", 300, [bucket(-60, -55, 41)]),
  ];
  const slot = doc.one("#ov-r2b"), f = renderTokenFlowChart(slot, ctx);
  const flow = rec.last().opts.series;
  assert.ok(flow.every(line => !Object.hasOwn(line, "dash") && line.color === color(line.provider)));
  assert.equal(flow[0].points[0].totalTokens, 0);
  assert.equal(flow[0].points[1].isGap, true);
  assert.deepEqual(flow[0].points.map(p => p.totalTokens), [0, null, 7]);
  const hourly = flow.find(line => line.provider === "google");
  assert.equal(hourly.granularity, "hour");
  assert.equal(hourly.bucketSeconds, 3600);
  assert.deepEqual(hourly.points, [{ at: at(-60), to: at(0), totalTokens: 130, isGap: false, partial: true }]);
  assert.match(slot.one(".chart-legend").textContent, /Google · 60 分钟均值/);
  assert.equal(slot.one(".chart-y-unit").textContent, "Token/分");
  const frame = slot.one(".ts-chart-frame"), dock = slot.one(".plot-readout");
  fire(frame, "click", { clientX: 310 });
  assert.match(dock.textContent, /130.*部分覆盖/);
  fire(frame, "click", { clientX: 12 });
  assert.match(dock.textContent, /OpenAI 0/);
  assert.doesNotMatch(dock.textContent, /99/);
  assert.match(frame.getAttribute("aria-valuetext"), /部分覆盖/);
  assert.match(slot.textContent, /300 秒桶.*不绘制.*41 Token/);
  q.dispose();
  f.dispose();
});

function endpointStore(t) {
  let seq = 1;
  const calls = [];
  const common = { tz: "UTC", scope: "all", recordedThroughBySource: { codex: null, claude: null, t3: null, ag: null } };
  const store = createSupplierStore({ navigationId: "v2-tests", now: () => end,
    fetchJson(path, { signal }) {
      const url = new URL(path, "http://localhost");
      const { searchParams: p } = url;
      const args = Object.fromEntries(p);
      const header = { ...base, ...common, snapshotSeq: seq++, view: p.get("view") };
      if (url.pathname.endsWith("snapshot")) return { ...header, panel: {
        balances: [], usage: [], quotaHistory: [], tokenFlow: [], models48h: [],
      } };
      return new Promise((resolve, reject) => {
        calls.push({ args, signal, reject, finish(rows, extra = {}) {
          const body = args.days != null ? { days: +args.days, quotaHistory: rows }
            : { range: args.range, bucketSeconds: +args.bucketSeconds, tokenFlow: rows };
          resolve({ ...header, ...body, ...extra });
        } });
      });
    } });
  t.after(() => store.dispose());
  return { calls, store, last: () => calls.at(-1), ready: store.request("/api/v1/overview/snapshot?view=overview&tz=UTC") };
}

const school = {
  slot: "school", scopeKey: "scope-school", state: "ready", historyTruncated: true, reasons: [],
  exact48h: 0, models48h: [{ model: null, exact: 0, subagent: 0 }], bottlenecks: [],
  pools: [{ poolKey: "shared-key", scope: "five_hour", source: "native" }],
  history: [{ poolKey: "shared-key", scope: "five_hour", source: "native", observedAt: at(-10), usedPercent: 4, state: "observed" },
    { poolKey: "shared-key", scope: "five_hour", source: "other", observedAt: at(-8), usedPercent: 8, state: "inactive" }],
  flow: [bucket(-60, -59, 11)],
};
const personal = { ...school, slot: "personal", scopeKey: "scope-personal", historyTruncated: false,
  history: [{ ...school.history[0], usedPercent: 87 }], flow: [bucket(-60, -59, 22)] };

test("Claude detail keeps native readings and deadlines separate by account and source despite clock jitter", t => {
  const doc = fixture(), rec = record(), ctx = context(rec);
  const reading = { ...school.history[0], scope: "weekly_scoped", resetAt: at(60) };
  const moved = end + hour + 3000;
  ctx.schemeB.accounts = [personal, { ...school,
    pools: [{ ...reading, model: "claude-opus" }, { ...reading, source: "other", model: "claude-sonnet" }],
    history: [
      { ...reading, observedAt: at(-8), usedPercent: 100, resetAt: moved },
      { ...reading, source: "other", observedAt: at(-9), usedPercent: 0, resetAt: at(100) },
      { ...reading, observedAt: at(-10), usedPercent: 0 },
      { ...reading, observedAt: at(-7), usedPercent: 0, reset: true },
      { ...reading, observedAt: at(-6), usedPercent: null, state: "missing_percent", reset: true },
    ],
  }];
  ctx.panel.history = [quotaLine("anthropic", personal.scopeKey, reading.poolKey, [
    { ...observation(-8, 100), reset: true },
  ])];
  const q = renderQuotaHistoryChart(doc.one("#an-r2a"), ctx);
  t.after(() => q.dispose());
  const [native, other] = rec.last().opts.series;
  assert.deepEqual(native.points, [
    { at: at(-10), remainingPercent: 100, resetAt: end + hour },
    { at: at(-8), remainingPercent: 0, resetAt: moved },
    { at: at(-7), remainingPercent: 100, isReset: true, resetAt: end + hour },
    { at: at(-6), isGap: true, isReset: true, resetAt: end + hour },
  ]);
  assert.equal(native.label, "Anthropic · 机构 · 7 天 Opus 池");
  assert.equal(other.label, "Anthropic · 机构 · 7 天 Sonnet 池");
  assert.deepEqual(other.points, [{ at: at(-9), remainingPercent: 100, resetAt: end + 100 * minute }]);
});

test("native Google keeps deadlines, real cuts and reported resets while ignoring seconds of drift", t => {
  const doc = fixture(), rec = record(), ctx = context(rec);
  const moved = end + hour - 2000;
  ctx.agObs.pools = [{ instanceKey: "site", poolKey: "p", groupName: "Fixture group",
    history: [
      { checkedAt: at(-10), remainingPercent: 0, resetAt: at(60) },
      { checkedAt: at(-9), remainingPercent: 10, resetAt: moved },
      { checkedAt: at(-8), remainingPercent: 10, resetAt: moved },
      { checkedAt: at(-7), remainingPercent: 100, resetAt: at(120), reset: true },
      { checkedAt: at(-6), remainingPercent: null, state: "missing", resetAt: at(120), reset: true },
    ],
    transitions: [
      { from: at(-10), to: at(-9), kind: "reset_changed" }, { from: at(-9), to: at(-8), kind: "gap" },
      { from: at(-8), to: at(-7), kind: "reset_changed" },
    ],
  }];
  const q = renderQuotaHistoryChart(doc.one("#gg-r2a"), ctx);
  t.after(() => q.dispose());
  assert.deepEqual(rec.last().opts.series[0].points, [
    { at: at(-10), remainingPercent: 0, resetAt: end + hour },
    { at: at(-9), remainingPercent: 10, resetAt: moved },
    { at: at(-8), isGap: true }, { at: at(-8), remainingPercent: 10, resetAt: moved },
    { at: at(-7), remainingPercent: 100, isReset: true, resetAt: end + 2 * hour },
    { at: at(-6), isGap: true, isReset: true, resetAt: end + 2 * hour },
  ]);
});

test("provider ranges survive store remounts; A→B→A cannot publish an old account or old request", async t => {
  const ep = endpointStore(t);
  assert.equal((await ep.ready).status, "accepted");
  const doc = fixture(), slot = doc.one("#an-r2a"), rec = record(), ctx = context(rec, { store: ep.store });
  ctx.schemeB.accounts = [school, personal];
  let handle;
  const remount = () => { handle?.dispose(); handle = renderQuotaHistoryChart(slot, ctx); };
  t.after(() => handle.dispose());
  remount();
  assert.match(slot.textContent, /历史记录已截断/);
  assert.deepEqual(rec.last().opts.series.map(line => line.points[0]), [
    { at: at(-10), remainingPercent: 96 }, { at: at(-8), remainingPercent: 92 },
  ]);
  slot.one('button[data-range="7d"]').click();
  await drain();
  const oldSchool = ep.last();
  assert.deepEqual(oldSchool.args, { days: "7", tz: "UTC", view: "anthropic" });
  remount();
  assert.equal(active(slot), "7d");
  assert.equal(oldSchool.signal.aborted, false);

  ctx.schemeB.activeAccount = "personal";
  remount();
  assert.equal(oldSchool.signal.aborted, true);
  assert.equal(active(slot), "1d");
  assert.equal(rec.last().opts.series[0].points[0].remainingPercent, 13);
  slot.one('button[data-range="14d"]').click();
  await drain();
  const oldPersonal = ep.last();
  ctx.schemeB.activeAccount = "school";
  remount();
  slot.one('button[data-range="30d"]').click();
  await drain();
  const current = ep.last();
  oldPersonal.finish([quotaLine("anthropic", personal.scopeKey, "shared-key", [observation(-4, 20)])]);
  oldSchool.finish([quotaLine("anthropic", school.scopeKey, "shared-key", [observation(-4, 30)])]);
  await drain();
  assert.equal(active(slot), "30d");
  assert.equal(rec.last().opts.series[0].points[0].remainingPercent, 96);
  current.finish([
    quotaLine("anthropic", school.scopeKey, "shared-key", [observation(-4, 40)]),
    quotaLine("anthropic", personal.scopeKey, "shared-key", [observation(-4, 99)]),
  ], { asOf: at(1) });
  await drain();
  assert.equal(handle.extended, true);
  assert.equal(rec.last().opts.endMs, Date.parse(at(1)));
  assert.equal(rec.last().opts.series.length, 1);
  assert.equal(rec.last().opts.series[0].points[0].remainingPercent, 60);
  slot.one('button[data-range="7d"]').click();
  await drain();
  ep.last().reject(new Error("fixture failure"));
  await drain();
  assert.equal(active(slot), "30d");
  assert.match(slot.textContent, /更新失败/);
  assert.equal(rec.last().opts.endMs, Date.parse(at(1)));
  slot.one('button[data-chart-action="retry"]').click();
  await drain();
  ep.last().finish([], { snapshotSeq: 1, asOf: at(-30) });
  await drain();
  assert.equal(active(slot), "30d", "a stale accepted empty packet cannot borrow the last range's header");
  assert.match(slot.textContent, /响应已过时/);
  slot.one('button[data-range="1d"]').click();
  assert.equal(handle.extended, false);
  assert.equal(rec.last().opts.series[0].points[0].remainingPercent, 96);
});

test("Anthropic all-account flow is explicit; Google fallback keeps its own clock and reset targets are only cuts", async t => {
  const ep = endpointStore(t);
  await ep.ready;
  const doc = fixture(), rec = record(), ctx = context(rec, { store: ep.store });
  ctx.schemeB.accounts = [school, personal];
  const slot = doc.one("#an-r2b"), handle = renderTokenFlowChart(slot, ctx);
  t.after(() => handle.dispose());
  assert.match(slot.one("h2").textContent, /机构/);
  assert.equal(rec.last().opts.filterOptions.length, 0);
  assert.deepEqual(slot.querySelectorAll("button[data-range]").map(el => el.dataset.range), ["1h", "6h", "24h", "7d"]);
  assert.equal(slot.one('.v2-scope button[aria-pressed=true]').dataset.chartAction, "account");
  assert.match(slot.one(".glance-caption").textContent, /6h 及以上为全账户/);
  slot.one('button[data-range="1h"]').click();
  assert.equal(ep.calls.length, 0);
  slot.one('button[data-chart-action="aggregate"]').click();
  await drain();
  assert.match(slot.one("h2").textContent, /机构/);
  assert.equal(active(slot), "1h");
  assert.deepEqual(ep.last().args, { bucketSeconds: "60", range: "1h", tz: "UTC", view: "anthropic" });
  ep.last().finish([flowLine("anthropic", 60, [bucket(-60, -59, 33)])]);
  await drain();
  assert.equal(slot.one("h2").textContent, "Anthropic 全账户 · 近 1 小时 Token 流");
  assert.equal(slot.one('.v2-scope button[aria-pressed=true]').dataset.chartAction, "aggregate");
  assert.equal(rec.last().opts.series[0].points[0].totalTokens, 33);
  slot.one('button[data-range="7d"]').click();
  await drain();
  assert.equal(active(slot), "7d");
  assert.deepEqual(ep.last().args, { bucketSeconds: "3600", range: "7d", tz: "UTC", view: "anthropic" });
  handle.selectAccount();
  assert.equal(ep.last().signal.aborted, true);
  ep.last().finish([]);
  await drain();
  assert.equal(slot.one("h2").textContent, "Anthropic 机构 · 近 1 小时 Token 流");
  assert.equal(rec.last().opts.series[0].points[0].totalTokens, 11);
  slot.one('button[data-range="6h"]').click();
  await drain();
  assert.equal(ep.last().args.range, "6h");
  assert.equal(slot.one("h2").textContent, "Anthropic 机构 · 近 1 小时 Token 流");
  ep.last().finish([flowLine("anthropic", 300, [bucket(-5, 0, 44)])]);
  await drain();
  assert.equal(slot.one("h2").textContent, "Anthropic 全账户 · 近 6 小时 Token 流");
  assert.equal(rec.last().opts.series[0].points[0].totalTokens, 44);
  slot.one('button[data-chart-action="account"]').click();
  assert.equal(active(slot), "1h");
  assert.equal(rec.last().opts.series[0].points[0].totalTokens, 11);

  ctx.agObs.header = { ...base, asOf: at(-8) };
  ctx.agObs.overviewHeader = { ...base, asOf: at(-2) };
  ctx.agObs.pools = [{ instanceKey: "site", poolKey: "p", groupName: "Fixture group", windowSeconds: 18000,
    history: [{ checkedAt: at(-10), remainingPercent: 40, state: "observed" },
      { checkedAt: at(-9), remainingPercent: 95, state: "observed" }],
    transitions: [{ from: at(-10), to: at(-9), kind: "reset_changed" }] }];
  ctx.agObs.flow = [flowLine("google", 3600, [bucket(-62, -2, 47)])];
  const gq = renderQuotaHistoryChart(doc.one("#gg-r2a"), ctx);
  assert.equal(rec.last().opts.endMs, Date.parse(at(-8)));
  assert.deepEqual(rec.last().opts.series[0].points, [
    { at: at(-10), remainingPercent: 40 }, { at: at(-9), remainingPercent: 95, breakBefore: true },
  ]);
  assertSeparateWindows(doc.one("#gg-r2a"));
  const ggFlow = doc.one("#gg-r2b"), gf = renderTokenFlowChart(ggFlow, ctx);
  t.after(() => { gq.dispose(); gf.dispose(); });
  assert.equal(rec.last().opts.endMs, Date.parse(at(-2)));
  assert.equal(rec.last().opts.series[0].granularity, "hour");
  ggFlow.one('button[data-range="6h"]').click();
  await drain();
  assert.equal(active(ggFlow), "6h");
  assert.deepEqual(ep.last().args, { bucketSeconds: "300", range: "6h", tz: "UTC", view: "google" });
  ep.last().finish([], { asOf: at(-1) });
  await drain();
  assert.equal(active(ggFlow), "6h");
  assert.equal(rec.last().opts.endMs, Date.parse(at(-1)));
  assert.ok(rec.last().opts.series.every(line => line.points.length === 0));
});

test("Anthropic account selection restores the personal live feed and both scope labels", async t => {
  const ep = endpointStore(t);
  await ep.ready;
  const doc = fixture(), rec = record(), ctx = context(rec, { store: ep.store });
  ctx.schemeB.accounts = [school, personal];
  const view = slots.anthropicView(doc.one("#anthropic-view"), ctx);
  t.after(() => view.dispose());
  ctx.schemeB.setActiveAccount = slot => {
    ctx.schemeB.activeAccount = slot;
    ep.store.bumpSelection("anthropic.slot");
    view.render();
  };
  view.render();
  const slot = doc.one("#an-r2b");
  const aggregate = slot.one('button[data-chart-action="aggregate"]');
  aggregate.focus();
  aggregate.click();
  await drain();
  ep.last().finish([flowLine("anthropic", 60, [bucket(-60, -59, 33)])]);
  await drain();
  assert.equal(doc.activeElement, slot.one('.v2-scope button[aria-pressed=true]'));
  assert.equal(slot.one("h2").textContent, "Anthropic 全账户 · 近 1 小时 Token 流");
  doc.one('button[data-slot-account="personal"]').click();
  assert.equal(slot.one("h2").textContent, "Anthropic 个人 · 近 1 小时 Token 流");
  assert.equal(slot.one(".v2-chart-host").getAttribute("aria-label"), slot.one("h2").textContent);
  assert.equal(slot.one('.v2-scope button[aria-pressed=true]').textContent, "个人");
  assert.equal(rec.last().opts.series[0].points[0].totalTokens, 22);
});

test("R2: Google returns from extended windows to the latest live 1d and 1h series", async t => {
  const ep = endpointStore(t);
  await ep.ready;
  const doc = fixture(), rec = record(), ctx = context(rec, { store: ep.store });
  const q = doc.one("#gg-r2a"), f = doc.one("#gg-r2b");
  const latest = slot => rec.draws.findLast(draw => slot.contains(draw.el)).opts;
  const update = n => {
    ctx.panel.header = { ...base, asOf: at(n) };
    ctx.panel.history = [quotaLine("google", "site", "p", [observation(n - 1, 20 + n)])];
    ctx.panel.flow = [flowLine("google", 3600, [bucket(n - 60, n, 50 + n)])];
  };
  update(0);
  const view = slots.googleView(doc.one("#google-view"), ctx);
  t.after(() => view.dispose());
  view.render();
  q.one('button[data-range="7d"]').click();
  await drain();
  ep.last().finish([quotaLine("google", "site", "p", [observation(-1, 78)])]);
  await drain();
  f.one('button[data-range="6h"]').click();
  await drain();
  ep.last().finish([flowLine("google", 3600, [bucket(-60, 0, 666)])]);
  await drain();
  update(1);
  view.render();
  assert.deepEqual([active(q), active(f)], ["7d", "6h"]);
  assert.equal(latest(q).series[0].points[0].remainingPercent, 22);
  assert.equal(latest(f).series[0].points[0].totalTokens, 666);
  q.one('button[data-range="1d"]').click();
  f.one('button[data-range="1h"]').click();
  await drain();
  assert.equal(ep.calls.length, 2, "default windows must not fetch and freeze another packet");
  for (const n of [1, 2]) {
    if (n === 2) { update(n); view.render(); }
    assert.deepEqual([active(q), active(f)], ["1d", "1h"]);
    assert.equal(latest(q).endMs, Date.parse(at(n)));
    assert.equal(latest(q).series[0].points[0].remainingPercent, 80 - n);
    assert.equal(latest(f).series[0].points[0].totalTokens, 50 + n);
  }
  f.one('button[data-range="24h"]').click();
  await drain();
  f.one('button[data-range="1h"]').click();
  assert.equal(ep.last().signal.aborted, true);
  ep.last().finish([]);
  await drain();
  assert.equal(active(f), "1h");
  assert.equal(latest(f).series[0].points[0].totalTokens, 52);
});

const livePool = {
  state: "active", basis: "native", observedAt: at(-1), validUntil: at(30), resetAt: at(90), remainingPercent: 81,
};

test("R3: native Google links retain focus by instance and pool across remounts without assigning Neon a pool", t => {
  t.mock.method(Date, "now", () => end);
  const doc = fixture(), ctx = context(record()), root = doc.one("#ov-r1a");
  const row = { ...livePool, provider: "google", model: "gemini-4-neon", poolKey: "shared",
    reasons: ["no_proven_binding"] };
  const primary = { ...row, scopeKey: "g1", remainingPercent: 79 };
  const other = { ...row, scopeKey: 'g2"&' };
  const id = pool => JSON.stringify([pool.scopeKey, pool.poolKey]);
  ctx.panel.googleMeta.set(id(primary), { groupName: "Gemini 4 系列共享池", windowSeconds: 18000 });
  ctx.panel.googleMeta.set(id(other), { groupName: "共享周池", windowSeconds: 604800 });
  ctx.panel.balances = [primary];
  slots.heroModels(root, ctx).dispose();
  const google = root.one('[data-brand="google"]');
  assert.equal(google.querySelectorAll(".ts-balance-ring").length, 1);
  assert.match(google.one("a[data-pool]").textContent, /79%.*Antigravity 原生池 · Gemini 4 系列共享/s);
  assert.equal(google.one(".v2-unmapped .balance-primary").textContent, "映射未证");
  assert.doesNotMatch(google.one(".v2-unit").getAttribute("aria-label"), /79%/);
  ctx.panel.balances = [other, primary];
  slots.heroModels(root, ctx).dispose();
  const links = root.querySelectorAll('a[href="#ov-compare-google"]');
  assert.deepEqual(links.map(a => a.dataset.pool), [id(primary), id(other)]);
  links[1].focus();
  ctx.panel.balances = [primary, { ...row, scopeKey: "g3" }, other];
  slots.heroModels(root, ctx).dispose();
  assert.equal(doc.activeElement, root.querySelectorAll("a[data-pool]")[2]);
  assert.equal(doc.activeElement.dataset.pool, id(other));
  assert.deepEqual(doc.activeElement.focusOptions, { preventScroll: true });
});

test("all seven native pool names agree in the overview, account cards and both quota legends", t => {
  t.mock.method(Date, "now", () => end);
  const doc = fixture(), ctx = context(record()), root = doc.one("#ov-r1a");
  const cases = [
    ["five_hour", "5 小时会话池"], ["weekly_all", "7 天全模型池"], ["weekly_opus", "7 天 Opus 池"],
    ["weekly_sonnet", "7 天 Sonnet 池"], ["weekly_scoped", "7 天 Fable 池", "claude-fable-5-2"],
    ["weekly_oauth_apps", "7 天 OAuth 应用池"], ["weekly_cowork", "7 天 Cowork 池"],
  ];
  const pools = cases.map(([scope, , model], index) => ({
    ...livePool, scope, model, poolKey: "pool-" + index, source: "native",
  }));
  ctx.schemeB.accounts = [{ ...personal, pools, history: [] }];
  ctx.schemeB.activeAccount = "personal";
  ctx.panel.history = pools.map(p => quotaLine("anthropic", personal.scopeKey, p.poolKey, [observation(-9, 19)]));
  const view = slots.anthropicView(doc.one("#anthropic-view"), ctx);
  t.after(() => view.dispose());
  view.render();
  const overview = slots.quotaHistoryChart(doc.one("#ov-r2a"), ctx);
  t.after(() => overview.dispose());
  const expected = cases.map(([, name]) => name);
  const meters = doc.querySelectorAll('#an-r1a [data-account="personal"] .v2-native-pools .balance-meter span');
  assert.deepEqual(meters.map(el => el.textContent.split(" · ")[0]), expected);
  for (const chart of ["#an-r2a", "#ov-r2a"]) {
    const legends = doc.querySelectorAll(chart + " .ts-chart-key").filter(el => el.textContent.includes("Anthropic"));
    assert.deepEqual(legends.map(el => el.textContent.split(" · ")[2]), expected);
  }
  for (const [index, pool] of pools.entries()) {
    ctx.panel.balances = [{ ...pool, provider: "anthropic", slot: "personal", scopeKey: personal.scopeKey,
      limitingFamilies: ["fable"] }];
    slots.heroModels(root, ctx).dispose();
    assert.equal(root.one('[data-model-id="claude-fable-5-2"] .balance-full').textContent, expected[index]);
  }
});

test("identical live windows share only the header ring; distinct and tied limits retain their resets", t => {
  t.mock.method(Date, "now", () => end);
  const doc = fixture(), ctx = context(record()), root = doc.one("#ov-r1a");
  const common = { ...livePool, provider: "openai", scopeKey: "one", poolKey: "primary", remainingPercent: 84,
    basis: "full", fullTokens: 500 };
  const astra = { ...common, model: "gpt-6.3-astra", remainingTokens: 310 };
  const sol = { ...common, model: "gpt-6.2-sol", remainingTokens: 420 };
  const p = { ...livePool, provider: "anthropic", scopeKey: personal.scopeKey, slot: "personal", poolKey: "p",
    scope: "five_hour", limitingFamilies: ["opus", "fable"] };
  const week = { ...p, scope: "weekly_all", poolKey: "week", resetAt: at(180) };
  ctx.schemeB.accounts = [{ ...personal, pools: [p, week], bottlenecks: ["opus", "fable"].map(family => ({
    family, applicablePoolKeys: ["p", "week"], limitingPoolKeys: ["p", "week"], remainingPercent: 81,
  })) }];
  ctx.schemeB.activeAccount = "personal";
  ctx.panel.balances = [astra, sol, p, { ...p }, week];
  slots.heroModels(root, ctx).dispose();
  const openai = root.one('[data-brand="openai"]');
  assert.equal(openai.querySelectorAll(".ts-balance-ring").length, 1);
  assert.deepEqual(openai.querySelectorAll(".balance-primary").map(el => el.textContent), ["约 310", "约 420"]);
  const pair = root.one('[data-brand="anthropic"] .v2-pair');
  assert.equal(pair.querySelectorAll(".ts-balance-ring").length, 1);
  assert.match(pair.textContent, /并列限制.*分池重置/s);
  for (const detail of pair.querySelectorAll(".balance-full")) {
    assert.match(detail.textContent, /^5 小时会话池 · .*19:30；7 天全模型池 · .*21:00$/);
  }
  const view = slots.anthropicView(doc.one("#anthropic-view"), ctx);
  t.after(() => view.dispose());
  view.render();
  const account = doc.one('#an-r1a [data-account="personal"]');
  assert.equal(account.querySelectorAll(".ts-hero-card .ts-balance-ring").length, 0);
  assert.equal(account.querySelectorAll(".v2-native-pools .ts-balance-ring").length, 2);
  assert.match(account.one(".balance-full").textContent, /5 小时会话池 · 重置 .*19:30；7 天全模型池 · 重置 .*21:00/);
  ctx.panel.balances = [astra, { ...sol, resetAt: at(91) }, p, { ...week, limitingFamilies: ["fable"] }];
  slots.heroModels(root, ctx).dispose();
  assert.equal(root.querySelectorAll('[data-brand="openai"] .ts-balance-ring').length, 2);
  assert.equal(root.querySelector('[data-brand="anthropic"] .v2-pair'), null);
  ctx.panel.balances = [p, { ...week, remainingPercent: 50 }];
  slots.heroModels(root, ctx).dispose();
  assert.match(root.one('[data-model-id="claude-fable-5-2"]').textContent, /未取得.*并列限制池读数不一致/s);
});

test("Google model card sends the reader to actual pools only when available", t => {
  const doc = fixture(), ctx = context(record()), root = doc.one("#google-view");
  const view = slots.googleView(root, ctx);
  t.after(() => view.dispose());
  view.render();
  const note = () => root.one(".v2-unmapped .ts-hero-status").textContent;
  assert.equal(note(), "本机尚无 Antigravity 读数");
  ctx.agObs.instances = [{ instanceKey: "g", state: "ready", pools: [{ poolName: "原生池", windowSeconds: 18000 }] }];
  view.render();
  assert.equal(note(), "查看下方 Antigravity 原生池");
});

test("all six usage periods render inline provider values, percentage shares and proportion bars with zero popovers", () => {
  const doc = fixture(), ctx = context(record()), root = doc.one("#ov-r1b");
  ctx.panel.header = null;
  ctx.panel.usage = [];
  let handle = slots.usageSummary(root, ctx);
  assert.match(root.textContent, /正在同步/);
  assert.doesNotMatch(root.textContent, /尚未收到本期快照/);
  assert.equal(root.querySelectorAll(".ts-usage-delta").length, 0, "loading cards carry no estimate line");
  handle.dispose();

  ctx.panel.header = { bootId: "boot", scopeEpoch: 1, snapshotSeq: 1 };
  ctx.panel.usage = ["today", "yesterday", "7d", "30d", "90d", "all"].map(period => ({
    period, exact: 200, coverage: "complete", openaiEstimatedDelta: 4,
    parts: [
      { provider: "openai", exact: 120 },
      { provider: "anthropic", exact: 60 },
      { provider: "google", exact: 20 },
    ],
  }));
  handle = slots.usageSummary(root, ctx);
  assert.equal(root.querySelectorAll(".ts-usage-card").length, 6);
  assert.equal(root.querySelectorAll("button[data-period]").length, 0);
  assert.equal(root.querySelector("#ov-r1b-band"), null);
  assert.deepEqual(root.querySelectorAll(".ts-usage-delta").map(el => el.textContent), Array(6).fill("+估 4 (OpenAI)"));
  assert.equal(root.querySelectorAll(".v2-share-bar").length, 6);
  for (const period of ["today", "yesterday", "7d", "30d", "90d", "all"]) {
    const card = root.one(`.ts-usage-card[data-period="${period}"]`);
    assert.match(card.textContent, /60\.0%/);
    assert.match(card.textContent, /30\.0%/);
    assert.match(card.textContent, /10\.0%/);
  }
  handle.dispose();
});

test("usage cards add the OpenAI estimate only when it is positive, as one unbroken line", () => {
  const doc = fixture(), ctx = context(record()), root = doc.one("#ov-r1b");
  const parts = [{ provider: "openai", exact: 120 }, { provider: "anthropic", exact: 60 }, { provider: "google", exact: 20 }];
  const deltas = [["today", 4], ["yesterday", 0], ["7d", null], ["30d", undefined], ["90d", -3], ["all", 12345]];
  ctx.panel.header = { bootId: "boot", scopeEpoch: 1, snapshotSeq: 1 };
  ctx.panel.usage = deltas.map(([period, delta]) => ({
    period, exact: 200, coverage: "complete", parts, ...(delta === undefined ? {} : { openaiEstimatedDelta: delta }),
  }));
  const handle = slots.usageSummary(root, ctx);
  const card = period => root.one(`.ts-usage-card[data-period="${period}"]`);
  assert.deepEqual(deltas.map(([period]) => card(period).querySelector(".ts-usage-delta")?.textContent ?? null),
    ["+估 4 (OpenAI)", null, null, null, null, "+估 12345 (OpenAI)"]);
  for (const [period] of deltas.slice(1, -1)) assert.doesNotMatch(card(period).textContent, /估|\(OpenAI\)/, period);
  assert.doesNotMatch(root.textContent, /\+估 0|估算未取得/);
  assert.equal(root.querySelectorAll(".v2-delta-source, .v2-delta-muted").length, 0);
  handle.dispose();
  const css = readFileSync(new URL("variant.css", variant), "utf8");
  assert.match(css, /#ov-r1b \.ts-usage-card small\.ts-usage-delta\s*\{\s*white-space:\s*nowrap;/);
});

test("the usage strip names an earlier reading of a supplier also when the packet itself is old", t => {
  const doc = fixture(), ctx = context(record()), root = doc.one("#ov-r1b"), ids = ["today", "yesterday", "7d", "30d", "90d", "all"];
  let now;
  t.mock.method(Date, "now", () => now);
  const total = parts => parts.reduce((sum, p) => sum + p.exact, 0);
  const row = (readings, readAt) => {
    const parts = Object.entries({ openai: null, anthropic: null, google: null, deepseek: null, ...readings })
      .map(([provider, minutes]) => ({ provider, exact: 10, ...(minutes !== null && { readAt: at(minutes) }) }));
    const including = parts.filter(p => p.readAt).map(({ provider, readAt }) => ({ provider, readAt }));
    return { exact: total(parts), parts, ...(readAt !== undefined ? { readAt: at(readAt) } : including.length && { including }) };
  };
  // The packet is of 18:02. `rows` replaces what all six cards have.
  function strip(seconds, common, rows = {}, header = {}) {
    now = end + 2 * minute + seconds * 1000;
    ctx.panel.header = { ...base, asOf: at(2), ...header };
    ctx.panel.usage = ids.map(period => ({ period, ...(rows[period] ?? common) }));
    slots.usageSummary(root, ctx).dispose();
    assert.ok(root.querySelectorAll(".ts-usage-value").every(el => el.textContent === "40"));
    return root.querySelector(".v2-context")?.textContent.trim() ?? "";
  }
  const held = row({ openai: 0 });
  assert.equal(strip(5, held), "OpenAI 18:00 的用量 · 更新中");
  assert.equal(strip(95, held), "18:02 的用量（含 OpenAI 18:00） · 更新中");
  assert.equal(strip(95, held, {}, { refreshState: "failed" }), "18:02 的用量（含 OpenAI 18:00） · 更新失败");
  assert.equal(strip(95, row({ openai: 0, deepseek: -24 * 60 })), "18:02 的用量（含 OpenAI 18:00、DeepSeek 12/12 18:00） · 更新中");
  // Without an earlier one, or with one of the same minute, the line is as before.
  assert.equal(strip(5, row({})), "");
  assert.equal(strip(95, row({})), "18:02 的用量 · 更新中");
  assert.equal(strip(95, row({ google: 2 })), "18:02 的用量 · 更新中");
  // The cards may hold different readings of one supplier. The line names the earliest.
  assert.equal(strip(95, held, { today: row({ openai: -5 }), all: row({ openai: 1 }) }), "18:02 的用量（含 OpenAI 17:55） · 更新中");
  // Totals that the packet did not have are not of its time either.
  const whole = row({ openai: 0, anthropic: 1, google: 1, deepseek: 1 }, 1);
  for (const seconds of [5, 95]) assert.equal(strip(seconds, whole), "18:01 的用量（含 OpenAI 18:00） · 更新中");
  assert.equal(strip(95, row({}), { today: whole }), "18:02 的用量（含 OpenAI 18:00、Anthropic 18:01、Google 18:01、DeepSeek 18:01） · 更新中");
});

const collapsedOverview = [
  'html[data-ui-variant="v2"] body[data-provider="overview"] :is(#dashboard-nav, #nav-toggle)',
  'html[data-ui-variant="v2"] #overview-dashboard > .glance-below',
];

test("V2 overview gives each chart a full-width row and drops its anchor bar; provider pages keep the chart pair", () => {
  const css = readFileSync(new URL("variant.css", variant), "utf8").replace(/\/\*[\s\S]*?\*\//g, "");
  const rule = selector => {
    const at = css.indexOf(selector + " {");
    assert.ok(at >= 0, "missing rule " + selector);
    return css.slice(at, css.indexOf("\n}", at));
  };
  const area = (slot, value) => new RegExp(String.raw`\[data-slot="${slot}"\]\s*\{\s*grid-area:\s*${value.replaceAll("/", String.raw`\/`)};`);
  const overview = rule('html[data-ui-variant="v2"] #overview-dashboard');
  assert.match(overview, area("r2a", "3 / 1 / 4 / -1"));
  assert.match(overview, area("r2b", "4 / 1 / 5 / -1"));
  const providers = /html\[data-ui-variant="v2"\] #overview-dashboard,\s*html\[data-slot-variant-anthropic="v2"\] #anthropic-view,\s*html\[data-slot-variant-google="v2"\] #google-view \{[\s\S]*?\n\}/.exec(css)?.[0];
  assert.ok(providers, "shared overview / provider grid");
  assert.match(providers, area("r2a", "3 / 1 / 4 / 7"));
  assert.match(providers, area("r2b", "3 / 7 / 4 / -1"));
  for (const selector of collapsedOverview) {
    const block = rule(selector);
    for (const declaration of ["block-size: 0;", "min-block-size: 0;", "padding: 0;", "margin: 0;", "border: 0;",
      "overflow: hidden;", "pointer-events: none;", "interactivity: inert;", "visibility: hidden;"]) {
      assert.ok(block.includes(declaration), selector + " · " + declaration);
    }
  }
});

test("V2 reveals #ov-compare below both charts on target/hash while keeping other below-fold tables collapsed", () => {
  const css = readFileSync(new URL("variant.css", variant), "utf8").replace(/\/\*[\s\S]*?\*\//g, "");
  const collapseAt = css.indexOf('html[data-ui-variant="v2"] #overview-dashboard > .glance-below {');
  const revealSelector = 'html[data-ui-variant="v2"] #overview-dashboard > #ov-compare:is(:target, :has(:target), [data-v2-revealed="true"])';
  const revealAt = css.indexOf(revealSelector + " {");
  assert.ok(collapseAt >= 0 && revealAt > collapseAt, "reveal rule must follow collapsed .glance-below rule");
  const revealBlock = css.slice(revealAt, css.indexOf("\n}", revealAt));
  for (const decl of [
    "grid-area: auto / 1 / auto / -1;",
    "align-self: start;",
    "block-size: auto;",
    "pointer-events: auto;",
    "interactivity: auto;",
    "visibility: visible;",
    "padding: var(--card-pad);",
    "border: 1px solid var(--line);",
    "overflow-x: auto;",
    "outline: 2px solid var(--accent-2);",
    "@media (max-width: 900px)",
    "margin-block-end: 12px;",
    "@media (max-width: 600px)",
    "padding: 12px;",
  ]) {
    assert.ok(revealBlock.includes(decl), "reveal rule missing " + decl);
  }
  const doc = fixture();
  const compare = doc.one("#ov-compare");
  applyVariantConfig(doc, parseVariantConfig("", DEFAULT_PRODUCTION_CONFIG));
  assert.equal(compare.getAttribute("data-v2-revealed"), null);
  doc.location.hash = "#ov-compare";
  applyVariantConfig(doc, parseVariantConfig("", DEFAULT_PRODUCTION_CONFIG));
  assert.equal(compare.getAttribute("data-v2-revealed"), "true");
  doc.location.hash = "#ov-compare-openai-primary-gpt-6.3-astra";
  applyVariantConfig(doc, parseVariantConfig("?variant=v2"));
  assert.equal(compare.getAttribute("data-v2-revealed"), "true");
  applyVariantConfig(doc, parseVariantConfig("?variant=v4"));
  assert.equal(compare.getAttribute("data-v2-revealed"), null);
  applyVariantConfig(doc, parseVariantConfig("?variant=off", DEFAULT_PRODUCTION_CONFIG));
  assert.equal(doc.documentElement.dataset.uiVariant, undefined);
  assert.equal(doc.documentElement.getAttribute("data-slot-variant-hero"), null);
  assert.equal(doc.one("#anthropic-view").getAttribute("data-variant-unified"), null);
  assert.equal(compare.getAttribute("data-v2-revealed"), null);
});

test("remounts retain exactly one listener per persistent target and disposal releases each one", () => {
  const doc = fixture(), ctx = context(record()), usage = doc.one("#ov-r1b"), chart = doc.one("#ov-r2a");
  const host = chart.one(".glance-plot");
  const events = ["pointerover", "pointerout", "focusin", "focusout", "click", "keydown"];
  function check(expected) {
    for (const [target, types] of [[chart, events], [host, ["pointerleave"]]]) {
      for (const type of types) assert.equal(getEventListeners(target, type).length, expected, (target.id || "global") + " " + type);
    }
  }
  for (let i = 0; i < 4; i++) {
    const u = slots.usageSummary(usage, ctx), q = slots.quotaHistoryChart(chart, ctx);
    check(1);
    assert.equal(usage.querySelectorAll(".ts-usage-card").length, 6);
    u.dispose();
    q.dispose();
    check(0);
  }
});

test("V2 sources have no native tooltip, concealment, placeholder timer or destructive switch; mixed slot scopes stay independent", () => {
  for (const name of readdirSync(variant).filter(name => /\.(js|css)$/.test(name))) {
    const src = readFileSync(new URL(name, variant), "utf8");
    // Only the two zero-height overview rules above need a fallback for engines without inert.
    let checked = src;
    if (name === "variant.css") for (const selector of collapsedOverview) {
      const start = checked.indexOf(selector + " {");
      const end = checked.indexOf("}", start);
      assert.ok(start >= 0 && end > start, selector);
      checked = checked.slice(0, start) + checked.slice(start, end).replace("visibility: hidden;", "") + checked.slice(end);
    }
    const rules = [
      /阶段\s*A/,
      /\btitle\s*=|\.title\s*=|setAttribute\(\s*["']title["']/i,
      /\.hidden\s*=\s*true\b|\bdisplay\s*:\s*none\b|\.style\.display\s*=\s*["']none|visibility\s*:\s*hidden\b|<\s*details\b/i,
      /\bscrollTo\s*\(\s*0\b/,
    ];
    for (const rule of rules) assert.equal(rule.exec(checked)?.[0], undefined, name + " · " + rule);
    const nonCalendar = src.replace(/midnight = setTimeout\(\(\) => \{\s*cards\.usage\(dates\.at\(Date\.now\(\)\)\);\s*watchDay\(\);\s*\}, hi - Date\.now\(\)\);/, "");
    assert.equal(/\bsetTimeout\s*\(/.test(nonCalendar), false, name + " contains a non-calendar timer");
  }
  const doc = fixture();
  for (const [query, baseId, slots] of [
    ["?variant=v1&mix=hero:v2,usage:v2", "v1", { hero: "v2", usage: "v2", quota: "v1" }],
    ["?variant=v2&mix=hero:v1,quota:v4", "v2", { hero: "v1", usage: "v2", quota: "v4" }],
    ["?variant=v1&mix=anthropic:v2", "v1", { anthropic: "v2", google: "v1" }],
    ["?variant=v1&mix=google:v2", "v1", { anthropic: "v1", google: "v2" }],
  ]) {
    applyVariantConfig(doc, parseVariantConfig(query));
    assert.equal(doc.documentElement.dataset.uiVariant, baseId);
    for (const [slot, value] of Object.entries(slots)) {
      assert.equal(doc.documentElement.getAttribute("data-slot-variant-" + slot), value);
    }
  }
});

test("real V2 sibling integration: all six slots, interactions and preserved legacy targets", t => {
    const doc = fixture(), rec = record(), ctx = context(rec);
    ctx.schemeB.accounts = [school, personal];
    ctx.panel.usage = ["today", "yesterday", "7d", "30d", "90d", "all"].map(period => ({
      period, exact: 177, openaiEstimatedDelta: 9, coverage: "partial", parts: [
        { provider: "openai", exact: 130 }, { provider: "anthropic", exact: 40 }, { provider: "google", exact: 7 },
      ], reasons: [],
    }));
    ctx.accountLabels = { school: "机构", personal: "个人" };
    ctx.schemeB.setActiveAccount = slot => { ctx.schemeB.activeAccount = slot; };
    ctx.slotVariants = Object.fromEntries(["hero", "usage", "quota", "flow", "anthropic", "google"].map(name => [name, "v2"]));
    const ids = ["ov-r1a", "ov-r1b", "ov-r2a", "ov-r2b", "anthropic-view", "google-view"];
    const roots = ids.map(id => doc.one("#" + id));
    for (const root of roots) root.hidden = false;
    const [hero, firstUsage, ...other] = Object.values(slots).map((mount, index) => mount(roots[index], ctx));
    let usage = firstUsage;
    t.after(() => { for (const handle of [hero, usage, ...other]) handle.dispose?.(); });
    for (const handle of other) handle.activate?.();
    const [heroRoot, usageRoot, , , anRoot, ggRoot] = roots;
    for (const root of roots) assert.equal(root.querySelectorAll("[title]").length, 0);
    assert.deepEqual(heroRoot.querySelectorAll(".ts-hero-card h3").map(node => node.textContent.trim()),
      ["GPT-6.3 Astra", "GPT-6.2 Sol", "Opus 5.6", "Opus 5.6", "Fable 5.2", "Gemini 4 Neon"]);
    assert.match(usageRoot.textContent, /177/);
    assert.match(usageRoot.textContent, /估[^0-9]*9/);
    assert.doesNotMatch(usageRoot.textContent, /186/);
    assert.equal(usageRoot.querySelectorAll(".ts-usage-card").length, 6);
    assert.equal(usageRoot.querySelectorAll("button[data-period]").length, 0);
    assert.match(usageRoot.one('.ts-usage-card[data-period="90d"]').textContent, /73\.4%/);
    usage.dispose();
    usage = slots.usageSummary(usageRoot, ctx);
    assert.equal(usageRoot.querySelectorAll(".ts-usage-card").length, 6);
    const oldTitle = doc.one("#t3-title");
    const accountScope = doc.one("#claude-account-scope");
    assert.equal(accountScope.getAttribute("aria-label"), "账本范围");
    assert.equal(anRoot.getAttribute("data-v2-ready"), "true");
    assert.equal(ggRoot.getAttribute("data-v2-ready"), "true");
    const chartNodes = [anRoot, ggRoot].flatMap(root => root.querySelectorAll(".ts-chart"));
    const counts = roots.map(root => root.clearCount);
    for (const handle of [usage, ...other]) handle.deactivate?.();
    assert.deepEqual(roots.map(root => root.clearCount), counts);
    assert.equal(doc.scrollCount, 0);
    assert.equal(doc.one("#t3-title"), oldTitle);
    assert.equal(doc.one("#claude-account-scope"), accountScope);
    assert.notEqual(accountScope.getAttribute("aria-label"), "账本范围");
    assert.deepEqual([anRoot, ggRoot].flatMap(root => root.querySelectorAll(".ts-chart")), chartNodes);
    for (const [root, prefix] of [[anRoot, "an"], [ggRoot, "gg"]]) {
      assert.ok(root.one("#" + prefix + "-r2a .ts-chart"));
      assert.ok(root.one("#" + prefix + "-r2b .ts-chart"));
    }
  });

function firstQuotaReading(slot, minuteOffset) {
  const frame = slot.one(".ts-chart-frame");
  const { left, width } = frame.getBoundingClientRect();
  fire(frame, "pointermove", { clientX: left + width * (1 + minuteOffset / 1440), pointerType: "mouse" });
  const cell = slot.one(".ts-chart-reading");
  assert.ok(frame.getAttribute("aria-valuetext").includes(cell.textContent));
  return cell.one(".ts-readout-val").textContent;
}

for (const used of [30, 40]) {
  test(`OpenAI account change stops the line and hover even with the same deadline, ending at ${100 - used}%`, t => {
    for (const next of [timed(-20, used, 60, "gap"), observation(-20, used, "gap")]) {
      const { slot, read } = quotaHistory(t, "projected", [timed(-60, 30, 60), next], "openai");
      assert.equal(firstQuotaReading(slot, -40), "暂无");
      assert.equal(read("Home"), "70%");
      assert.equal(read("End"), 100 - used + "%");
      assertSeparateWindows(slot);
    }
  });
}

function nativeGooglePool({ scopeKey, poolKey, points }) {
  return { instanceKey: scopeKey, poolKey, groupName: poolKey, windowSeconds: 604800,
    history: points.map(({ at, usedPercent, resetAt, gap }) => ({
      checkedAt: at, usedPercent, remainingPercent: usedPercent == null ? null : 100 - usedPercent, resetAt,
      state: gap === "conflict" ? "conflict" : usedPercent == null ? "missing" : "observed",
    })),
    transitions: points.slice(1).map((p, i) => ({ from: points[i].at, to: p.at,
      kind: p.gap || points[i].usedPercent == null ? "gap" : "flat" })),
  };
}

for (const source of ["projected", "native"]) {
  function show(t, ...rows) {
    const ctx = context(record()), slot = fixture().one(source === "native" ? "#gg-r2a" : "#ov-r2a");
    if (source === "native") ctx.agObs.pools = rows.map(nativeGooglePool);
    else ctx.panel.history = rows;
    const chart = renderQuotaHistoryChart(slot, ctx);
    t.after(() => chart.dispose());
    return slot;
  }
  const row = (pool, ...points) => quotaLine("google", "site", pool, points);

  test(`${source} Google conflicts block equal and changed balances, ordinary missing percentages still bridge`, t => {
    for (const gap of ["missing", "conflict"]) for (const used of [50, 100]) {
      const slot = show(t, row("A", timed(-40, 50, 60), observation(-30, null, gap), timed(-20, used, 60, "gap")));
      assert.equal(firstQuotaReading(slot, -30), gap === "conflict" ? "冲突" : used === 50 ? "50%" : "暂无");
      if (gap === "conflict") assertSeparateWindows(slot);
      else assert.equal(slot.querySelectorAll(".ts-bridge-path").length, used === 50 ? 0 : 1);
    }
  });

  test(`${source} Google keeps a real zero only at checks where its pool is present`, t => {
    const slot = show(t, row("A", timed(-40, 100, 60), timed(-20, 100, 60, "gap")),
      row("B", timed(-30, 17, 60), timed(-10, 19, 60, "gap")));
    assert.deepEqual([-40, -30, -20, -10].map(n => firstQuotaReading(slot, n)), ["0%", "暂无", "0%", "暂无"]);
    assert.equal(slot.querySelectorAll(".ts-bridge-path").length, 0);
    assert.equal(slot.querySelectorAll(".history-singletons circle").length, 4);
  });

  test(`${source} Google counts missing checks, carries absence past a valueless return and separates instances`, t => {
    const slot = show(t, row("A", timed(-40, 50, 60), observation(-20, null, "missing"), timed(-10, 50, 60, "gap")),
      row("B", observation(-30, null, "missing")),
      quotaLine("google", "other", "A", [timed(-5, 10, 60)]));
    assert.deepEqual([-30, -20, -10, -5].map(n => firstQuotaReading(slot, n)), ["暂无", "暂无", "50%", "50%"]);
  });
}

test("Google ignores an empty overview while native history changes, then follows a populated projection", t => {
  const ctx = context(record()), doc = fixture(), slot = doc.one("#gg-r2a");
  const view = slots.googleView(doc.one("#google-view"), ctx);
  t.after(() => view.dispose());
  const draws = () => ctx.draws.filter(draw => slot.contains(draw.el));
  const native = used => nativeGooglePool(quotaLine("google", "site", "A", [timed(-40, used, 60), timed(-30, used, 60)]));
  ctx.panel.header = { ...base, asOf: at(-50) };
  ctx.panel.history = [{ ...quotaLine("google", null, null, []), reasons: ["no_history"] }];
  ctx.agObs.pools = [native(37)];
  view.render();
  assert.equal(draws().at(-1).opts.endMs, end);
  assert.equal(firstQuotaReading(slot, -30), "63%");
  ctx.agObs.pools = [native(47)];
  view.render();
  assert.equal(firstQuotaReading(slot, -30), "53%");
  ctx.agObs.pools = [native(47)];
  view.render();
  assert.equal(draws().length, 2);
  ctx.panel.header = base;
  ctx.panel.history = [quotaLine("google", "site", "A", [timed(-30, 100, 60)])];
  view.render();
  assert.equal(firstQuotaReading(slot, -30), "0%");
  ctx.agObs.pools = [native(57)];
  view.render();
  assert.equal(draws().length, 3);
  ctx.panel.history = [quotaLine("google", "site", "A", [observation(-30, null, "conflict")])];
  view.render();
  assert.ok(draws().at(-1).opts.series[0].points[0].conflict, "a disputed observation is not an empty overview");
});
