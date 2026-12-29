import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { test } from "node:test";
import * as shared from "../../src/TokenScope.App/wwwroot/shared-charts-ui.js";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import * as format from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import { parseVariantConfig } from "../../src/TokenScope.App/wwwroot/variant-loader.js";
import { slots as v1 } from "../../src/TokenScope.App/wwwroot/variants/v1/index.js";
import { renderQuotaHistoryChart, renderTokenFlowChart } from "../../src/TokenScope.App/wwwroot/variants/v1/charts-wiring.js";

const variant = new URL("../../src/TokenScope.App/wwwroot/variants/v1/", import.meta.url);
const hour = 3600000, minute = 60000, day = 24 * hour;
const end = Date.parse("2026-12-13T16:00:00Z");
const at = (minutes, anchor = end) => anchor + minutes * minute;
const iso = time => new Date(time).toISOString();
const stamp = n => iso(at(n));
const fence = { bootId: "boot-a", scopeEpoch: 1 };
const providers = ["openai", "anthropic", "google"];
const slots = ["ov-r2a", "ov-r2b", "an-r2a", "an-r2b", "gg-r2a", "gg-r2b"];

class Element extends EventTarget {
  constructor(doc, tag) {
    super();
    this.ownerDocument = doc;
    this.tag = tag;
    this.children = [];
    this.attrs = new Map();
    this.dataset = {};
    this.style = {};
    this.events = new Set();
    this.clientWidth = 600;
  }
  classList = {
    contains: name => this.className.split(" ").includes(name),
    add: (...names) => names.forEach(name => this.classList.toggle(name, true)),
    remove: (...names) => names.forEach(name => this.classList.toggle(name, false)),
    toggle: (name, enabled = !this.classList.contains(name)) => {
      const classes = new Set(this.className.split(" ").filter(Boolean));
      enabled ? classes.add(name) : classes.delete(name);
      this.className = [...classes].join(" ");
    },
  };
  get className() { return this.getAttribute("class") ?? ""; }
  set className(name) { this.setAttribute("class", name); }
  get hidden() { return this.attrs.has("hidden"); }
  set hidden(value) { value ? this.setAttribute("hidden", "") : this.removeAttribute("hidden"); }
  get textContent() { return (this.text ?? "") + this.children.map(node => node.textContent).join(""); }
  set textContent(value) { this.text = String(value); this.removeChildren(); }
  get previousElementSibling() { return this.parent?.children[this.parent.children.indexOf(this) - 1] ?? null; }
  get firstElementChild() { return this.children.find(node => node.tag !== "#text") ?? null; }
  getAttribute(name) {
    if (this.attrs.has(name)) return this.attrs.get(name);
    if (name.startsWith("data-")) return this.dataset[name.slice(5).replace(/-([a-z])/g, (_, c) => c.toUpperCase())] ?? null;
    return null;
  }
  setAttribute(name, value) { this.attrs.set(name, String(value)); }
  hasAttribute(name) { return this.getAttribute(name) !== null; }
  removeAttribute(name) { this.attrs.delete(name); }
  addEventListener(type, listener, options) {
    this.events.add(type);
    super.addEventListener(type, listener, options);
  }
  contains(node) { return node === this || this.children.some(child => child.contains(node)); }
  append(...nodes) {
    for (const node of nodes) {
      if (node.tag === "#fragment") this.append(...node.children);
      else {
        node.remove();
        this.children.push(node);
        node.parent = this;
      }
    }
  }
  detach() {
    if (this.parent) this.parent.children.splice(this.parent.children.indexOf(this), 1);
    this.parent = null;
  }
  remove() {
    if (this.contains(this.ownerDocument.activeElement)) this.ownerDocument.activeElement = null;
    this.detach();
  }
  removeChildren() { for (const child of [...this.children]) child.remove(); }
  replaceChildren(...nodes) { this.removeChildren(); this.text = ""; this.append(...nodes); }
  getBoundingClientRect() { return { left: 10, width: this.clientWidth, height: 260 }; }
  querySelector(selector) { return this.querySelectorAll(selector)[0] ?? null; }
  querySelectorAll(selector) { return this.children.flatMap(node => node.all(selector)); }
  matches(selector) {
    const attr = /^([a-z]+)?\[([^=\]]+)(?:="([^"]+)")?\]$/i.exec(selector);
    if (attr) return (!attr[1] || this.tag === attr[1])
      && (attr[3] === undefined ? this.hasAttribute(attr[2]) : this.getAttribute(attr[2]) === attr[3]);
    if (selector.startsWith("#")) return this.id === selector.slice(1);
    if (selector.startsWith(".")) return selector.slice(1).split(".").every(c => this.classList.contains(c));
    return selector === "*" || selector === this.tag;
  }
  closest(selector) { return this.matches(selector) ? this : this.parent?.closest(selector) ?? null; }
  all(selector = "*") { return [...(this.matches(selector) ? [this] : []), ...this.querySelectorAll(selector)]; }
  focus(options) {
    this.ownerDocument.focuses.push({ target: this, options });
    const previous = this.ownerDocument.activeElement;
    if (previous === this) return;
    if (previous) fire(previous, "blur");
    this.ownerDocument.activeElement = this;
    fire(this, "focus");
  }
}

// Parse the variant's generated fragments into the same nodes the renderer
// queries. Chart SVG still comes from the real shared renderer's DOM calls.
function parseMarkup(doc, markup) {
  const fragment = doc.createDocumentFragment(), stack = [fragment];
  const voidElements = /^(?:br|hr|img|input|link|meta|wbr)$/i;
  for (const [token] of markup.matchAll(/<\/?[a-z](?:"[^"]*"|'[^']*'|[^'"<>])*>|[^<]+/gi)) {
    const current = stack.at(-1);
    if (token.startsWith("</")) {
      assert.equal(token.slice(2, -1).trim(), current.tag, "balanced fixture template");
      stack.pop();
    } else if (token.startsWith("<")) {
      const [, tag, attributes] = /^<([-\w]+)([\s\S]*?)\/?>$/.exec(token);
      const node = doc.createElement(tag);
      for (const [, name, double, single, plain] of attributes.matchAll(/([^\s=]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s]+)))?/g)) {
        const value = double ?? single ?? plain ?? "";
        node.setAttribute(name, value);
        if (name === "id") node.id = value;
        if (name.startsWith("data-")) node.dataset[name.slice(5).replace(/-([a-z])/g, (_, c) => c.toUpperCase())] = value;
        if (name === "style") node.style.display = /(?:^|;)\s*display\s*:\s*([^;]+)/i.exec(value)?.[1].trim();
      }
      current.append(node);
      if (!voidElements.test(tag) && !token.endsWith("/>")) stack.push(node);
    } else if (token.trim()) {
      const text = doc.createElement("#text");
      text.textContent = token;
      current.append(text);
    }
  }
  assert.equal(stack.length, 1);
  return fragment;
}

class Template extends Element {
  set innerHTML(markup) { this.content = parseMarkup(this.ownerDocument, markup); }
}

function fire(element, type, properties = {}) {
  assert.ok(element, "event target");
  const event = new Event(type, { cancelable: true });
  for (const [key, value] of Object.entries(properties)) Object.defineProperty(event, key, { value });
  element.dispatchEvent(event);
}

function line(provider, scopeKey, poolKey, points = []) {
  return { provider, scopeKey, poolKey, points: points.map(([n, usedPercent, gap]) => ({
    at: stamp(n), usedPercent, gap,
  })), reasons: [] };
}

function flow(provider, bucketSeconds, from, exact, gap) {
  return { provider, bucketSeconds, buckets: [{
    from: iso(from), to: iso(from + bucketSeconds * 1000), exact, gap, openaiEstimatedDelta: 99,
  }] };
}

function context(extra = {}) {
  const header = { ...fence, asOf: stamp(0) };
  const school = {
    slot: "school", scopeKey: "opaque-school", pools: [{ poolKey: "opaque-five", scope: "five_hour" }],
    history: [], flow: flow("anthropic", 60, at(-1), 340).buckets,
  };
  const personal = { slot: "personal", scopeKey: "opaque-personal", pools: [], history: [], flow: [] };
  const data = {
    tz: "UTC",
    panel: { header, balances: [], usage: [], models: [], googleMeta: new Map(), flow: [flow("anthropic", 60, at(-1), 805)] },
    rangeState: { quotaDays: 1, quotaHeader: header, quotaData: [], flowKey: "1h", flowHeader: header, flowData: [] },
    schemeB: { header, activeAccount: "school", accounts: [school, personal] },
    agObs: { header, overviewHeader: header, instances: [], pools: [], flow: [], usage: [] },
    accountLabels: { school: "机构", personal: "个人" },
    cards,
    format,
    store: { fence: () => fence },
    ...extra,
  };
  return data;
}

function fixture(t, ctx = context()) {
  const doc = new EventTarget();
  Object.assign(doc, {
    activeElement: null, focuses: [],
    createElement: tag => tag === "template" ? new Template(doc, tag) : new Element(doc, tag),
    createElementNS: (ns, tag) => new Element(doc, tag),
    createDocumentFragment: () => new Element(doc, "#fragment"),
  });
  const root = doc.createElement("main");
  const calls = [];
  const charts = Object.fromEntries(["renderMultiQuotaChart", "renderMultiTokenFlowChart"].map(method =>
    [method, (host, opts) => {
      const handle = shared[method](host, opts);
      const call = { method, opts, destroyed: 0, hover: [] };
      calls.push(call);
      return {
        destroy: () => { call.destroyed++; handle.destroy(); },
        setExternalHover: time => {
          call.hover.push({ time, active: doc.activeElement });
          handle.setExternalHover(time);
        },
      };
    }]));
  ctx.charts = charts;
  const handles = new Map();
  function slot(id) {
    return root.children.find(node => node.id === id) ?? (() => {
      const node = doc.createElement("section");
      node.id = id;
      node.setAttribute("aria-labelledby", id + "-h");
      root.append(node);
      return node;
    })();
  }
  function render(id) {
    handles.get(id)?.dispose();
    const node = slot(id);
    const renderer = id.endsWith("a") ? renderQuotaHistoryChart : renderTokenFlowChart;
    handles.set(id, renderer(node, ctx));
    return node;
  }
  t.after(() => { for (const handle of handles.values()) handle.dispose(); });
  return { ctx, doc, calls, slot, render, root, handles, options: () => calls.at(-1).opts };
}

const pill = (node, key) => node.querySelector('[data-range="' + key + '"]');
const pressed = (node, key) => pill(node, key)?.getAttribute("aria-pressed");
const frame = node => node.querySelector(".ts-chart-frame");
const legend = node => node.querySelector(".v1-legend").textContent;
const stateText = node => node.querySelector(".v1-chart-state").textContent;

function providerFixture(t, f, provider) {
  const prefix = provider === "anthropic" ? "an" : "gg";
  const root = f.slot(provider + "-view");
  const [left, right, quota, flow] = ["r1a", "r1b", "r2a", "r2b"].map(id => f.slot(prefix + "-" + id));
  root.append(left, right, quota, flow);
  const view = v1[provider + "View"](root, f.ctx);
  t.after(() => view.dispose());
  view.render("mount");
  return { root, left, right, quota, flow, view };
}

test("BN-10 / BN-11: every slot mounts the shared engine and its own dock with null initial headers", t => {
  const f = fixture(t);
  Object.assign(f.ctx.rangeState, { quotaHeader: null, flowHeader: null });
  f.ctx.panel.header = f.ctx.schemeB.header = f.ctx.agObs.header = f.ctx.agObs.overviewHeader = null;
  for (const id of slots) {
    const node = f.render(id);
    const quota = id.endsWith("a");
    const opts = f.options();
    assert.equal(f.calls.at(-1).method, quota ? "renderMultiQuotaChart" : "renderMultiTokenFlowChart");
    assert.equal(opts.chartId, "v1-" + id.slice(0, 2) + (quota ? "-quota" : "-flow"));
    assert.equal(opts.syncBus, null);
    assert.deepEqual(opts.filterOptions, []);
    assert.equal(opts.startMs, undefined);
    assert.equal(opts.endMs, undefined);
    assert.ok(frame(node).classList.contains("empty"));
    const dock = node.children.find(child => child.classList.contains("v1-dock"));
    assert.equal(dock.children[0].className, "glance-caption");
    assert.equal(dock.children[1], opts.readoutEl);
    assert.equal(opts.readoutEl.id, id + "-readout");
    assert.equal(opts.readoutEl.classList.contains("token-reading-dock"), !quota);
    assert.equal(opts.readoutEl.getAttribute("aria-atomic"), "true");
    assert.ok(node.querySelector(".empty-state").textContent.length > 0);
    auditDom(node);
  }
  const toggle = f.slot("an-r2b").querySelector(".v1-machine-flow");
  assert.equal(toggle.getAttribute("data-v1-machine-flow"), "");
  assert.equal(toggle.getAttribute("aria-pressed"), "false");
  assert.equal(toggle.textContent, "查看全机流");
});

test("BN-7 / BN-9: legacy W4 gaps break the same pool, only OpenAI's reset gap marks reset", t => {
  const f = fixture(t);
  const { panel, rangeState } = f.ctx;
  panel.googleMeta.set(JSON.stringify(["instance-a", "pool-a"]), { groupName: "共享池", windowSeconds: 18000 });
  panel.googleMeta.set(JSON.stringify(["instance-a", "pool-b"]), { poolName: "周池", windowSeconds: 604800 });
  rangeState.quotaData = [
    line("openai", "key-a", "primary", [[-9, 9], [-6, 100, "gap"], [-5, null, "conflict"], [-3, 2, "reset"]]),
    line("openai", "key-a", "secondary", [[-8, 15]]),
    line("google", "instance-a", "pool-a", [[-10, 13], [-5, 30, "reset"], [-3, 45]]),
    line("google", "instance-a", "pool-b", [[-9, 33]]),
  ];
  const node = f.render("ov-r2a");
  const { series, adaptiveY, rangeOptions, startMs, endMs } = f.options();
  assert.equal(adaptiveY, true);
  assert.deepEqual(rangeOptions.map(opt => opt.days), [1, 7, 14, 30]);
  assert.deepEqual([startMs, endMs], [end - day, end]);
  const [primary, secondary, unknown, google, weekly] = series;
  assert.deepEqual([primary.label, secondary.label], ["OpenAI · 5 小时主池", "OpenAI · 7 天池"]);
  assert.deepEqual(series.map(item => item.dash), ["", "10 4", "", "", "10 4"]);
  assert.deepEqual(primary.points, [
    { at: at(-9), remainingPercent: 91, isGap: false, isReset: false },
    { at: at(-9) + 1, remainingPercent: null, isGap: true, breakBefore: true },
    { at: at(-6), remainingPercent: 0, isGap: false, isReset: false },
    { at: at(-5), remainingPercent: null, isGap: true, isReset: false, conflict: true },
    { at: at(-3), remainingPercent: 98, isGap: false, isReset: true },
  ]);
  assert.deepEqual(google.points[1], { at: at(-10) + 1, remainingPercent: null, isGap: true, breakBefore: true });
  assert.deepEqual(google.points[2], { at: at(-5), remainingPercent: 70, isGap: false, isReset: false });
  assert.equal(unknown.provider, "anthropic");
  assert.match(legend(node), /Anthropic · 暂无数据/);
  assert.equal(secondary.points.length, 1);
  assert.equal(weekly.points.length, 1);
  assert.equal(node.all(".quota-reset-marker").length, 1);
  assert.ok(node.all(".gap-marker").length > 0);
  assert.doesNotMatch(node.textContent, /key-a|instance-a|pool-a/);
});

test("OpenAI local history splits at reported and old tagged resets without claiming account resets", t => {
  const f = fixture(t);
  const local = line("openai", "legacy", "primary", [
    [-200, 20, "reset"], [-190, 100], [-180, 0], [-170, 10], [-160, 10, "reset"], [-150, 30],
    [-140, 40, "gap"], [-130, 45], [-120, 50], [-110, 60],
  ]);
  local.points[0].reset = true;
  Object.assign(local.points[2], { reset: true, resetAt: stamp(90) });
  local.points[8].breakBefore = true;
  const account = line("openai", "verified", "primary", [[-190, 80], [-180, 0], [-60, 5, "reset"]]);
  account.points[1].reset = true;
  f.ctx.rangeState.quotaData = [local, account];
  const node = f.render("ov-r2a");
  const [observed, verified] = f.options().series;
  assert.deepEqual(observed.points.filter(p => p.isReset).map(p => p.at), []);
  assert.match(legend(node), /OpenAI · 本机记录（账户未核实） · 5 小时主池/);
  assert.equal(observed.localObservations, true);
  const readings = observed.points.filter(p => !p.isGap);
  assert.deepEqual(readings.map(p => [p.at, p.remainingPercent]), local.points.map(p => [Date.parse(p.at), 100 - p.usedPercent]));
  assert.equal(readings[2].resetAt, at(90));
  assert.equal(node.querySelector('[data-source="local"]').getAttribute("d").match(/M/g).length, 5);
  assert.equal(node.all(".ts-bridge-path").length, 0);
  assert.equal(verified.label, "OpenAI · 5 小时主池");
  assert.deepEqual(verified.points.filter(p => p.isReset).map(p => p.at), [at(-180), at(-60)]);
  assert.deepEqual(node.all(".quota-reset-marker").map(m => m.getAttribute("aria-label")), Array(2).fill(verified.label + " · 重置"));
});

test("W4 honors explicit resets independently of gaps and passes real zeroes and reset times to the chart", t => {
  const f = fixture(t);
  const primary = line("openai", "key-a", "primary", [[-90, 8], [-70, 100, "gap"], [-50, 0, "reset"]]);
  Object.assign(primary.points[1], { reset: true, resetAt: stamp(-60) });
  Object.assign(primary.points[2], { reset: false, resetAt: at(5) });
  const school = line("anthropic", "opaque-school", "opaque-five", [[-400, 40], [-300, 0, "gap"]]);
  Object.assign(school.points[1], { reset: true, resetAt: stamp(20) });
  f.ctx.rangeState.quotaData = [primary, school];
  const node = f.render("ov-r2a");
  const [openai, anthropic] = f.options().series;
  assert.deepEqual(openai.points.map(p => [p.remainingPercent, p.isReset, p.resetAt]), [
    [92, false, undefined], [null, undefined, undefined], [0, true, at(-60)],
    [null, undefined, undefined], [100, false, at(5)],
  ]);
  assert.equal(anthropic.points.at(-1).isReset, true, "Anthropic gap carries the explicit reset flag");
  const markers = node.all(".quota-reset-marker");
  assert.equal(markers.length, 2, `expected two distinct reset markers, got ${markers.length}`);
});

test("W4 keeps both resets selectable four minutes apart even when one has no value and the marker is shared", t => {
  const f = fixture(t);
  const primary = line("openai", "key-a", "primary", [[-90, 8], [-60, null], [-30, 8]]);
  const school = line("anthropic", "opaque-school", "opaque-five", [[-56, 0]]);
  primary.points[1].reset = true;
  school.points[0].reset = true;
  f.ctx.rangeState.quotaData = [primary, school];
  const node = f.render("ov-r2a");
  const markers = node.all(".quota-reset-marker");
  assert.equal(markers.length, 1);
  assert.match(markers[0].getAttribute("aria-label"), /OpenAI.*机构/);
  const chart = frame(node);
  chart.focus();
  fire(chart, "keydown", { key: "Home" });
  fire(chart, "keydown", { key: "ArrowRight" });
  assert.match(chart.getAttribute("aria-valuetext"), /15:00.*OpenAI[^；]*暂无 · 重置/);
  fire(chart, "keydown", { key: "ArrowRight" });
  assert.match(chart.getAttribute("aria-valuetext"), /15:04.*机构[^；]*100% · 重置/);
  assert.match(chart.getAttribute("aria-valuetext"), /OpenAI[^；]*暂无；/);
});

test("W4 labels and styles OpenAI windows by the reported duration before the pool key", t => {
  const f = fixture(t);
  const pool = (key, poolKey, windowSeconds) => ({
    ...line("openai", key, poolKey, [[-5, 25]]), pool: { windowSeconds },
  });
  f.ctx.rangeState.quotaData = [
    pool("key-a", "primary", 604800), pool("key-a", "secondary", 18000),
    pool("key-b", "primary", 86400), pool("key-b", "secondary", null),
  ];
  f.render("ov-r2a");
  assert.deepEqual(f.options().series.filter(s => s.provider === "openai").map(s => [s.label, s.dash]), [
    ["OpenAI · 7 天池", "10 4"], ["OpenAI · 5 小时池", ""],
    ["OpenAI · 池名未核对", "3 3"], ["OpenAI · 7 天池", "10 4"],
  ]);
});

test("W4 labels use the history packet's pool and series IDs follow the pool across reordering", t => {
  const f = fixture(t);
  const five = line("anthropic", "opaque-school", "opaque-five", [[-5, 25]]);
  five.pool = { scope: "weekly_scoped", model: "Claude Fable", slot: "personal" };
  const google = line("google", "instance-a", "pool-a", [[-6, 40]]);
  google.pool = { groupName: "共享池", windowSeconds: 18000 };
  f.ctx.panel.googleMeta.set(JSON.stringify(["instance-a", "pool-a"]), { poolName: "旧池", windowSeconds: 604800 });
  const other = line("google", "instance-a", "pool-b", [[-4, 20]]);
  f.ctx.rangeState.quotaData = [five, google, other];
  const node = f.render("ov-r2a");
  const [, anthropic, first, second] = f.options().series;
  assert.equal(anthropic.label, "个人 · 7 天 Fable 池");
  assert.equal(anthropic.color, "var(--v1-anthropic-personal)");
  assert.equal(first.label, "实例 1 · 共享池 · 5 小时");
  assert.notEqual(first.id, second.id);
  f.ctx.rangeState.quotaData = [other, google];
  f.render("ov-r2a");
  assert.deepEqual(f.options().series.slice(-2).map(item => item.id), [second.id, first.id]);
  assert.doesNotMatch(node.textContent, /instance-a|pool-a|旧池/);
});

function assertDisconnectedQuota(node, resets = 0) {
  assert.ok(node.all(".gap-marker").length >= 1);
  assert.equal(node.all(".quota-reset-marker").length, resets);
  assert.equal(node.all(".ts-bridge-path").length, 0, "no dashed bridge across a window boundary");
  const paths = node.all(".quota-history-line");
  assert.equal(paths.length, 1, "one pool stays one series");
  assert.equal(paths[0].getAttribute("d").match(/M/g)?.length, 2, "separate SVG runs before and after the cut");
}

test("Anthropic W4 gap:reset breaks the same series and retains the first post-reset reading", t => {
  const f = fixture(t);
  f.ctx.rangeState.quotaDays = 7;
  f.ctx.rangeState.quotaData = [
    line("anthropic", "opaque-school", "opaque-five", [[-45, 59], [-40, 68], [-38, 1, "reset"], [-37, 2]]),
  ];
  const node = f.render("ov-r2a");
  const school = f.options().series.find(item => item.provider === "anthropic");
  assertDisconnectedQuota(node);
  assert.deepEqual(school.points[2], { at: at(-40) + 1, remainingPercent: null, isGap: true, breakBefore: true });
  assert.deepEqual(school.points[3], { at: at(-38), remainingPercent: 99, isGap: false, isReset: false });
});

test("W4 cuts at a reset without a percentage even after a missing reading", t => {
  const f = fixture(t);
  for (const after of [100, 0]) {
    const school = line("anthropic", "opaque-school", "opaque-five", [
      [-90, 90], [-80, 100], [-70, null, "missing"], [-60, null, "reset"], [-50, after], [-40, 5],
    ]);
    f.ctx.rangeState.quotaData = [school];
    assertDisconnectedQuota(f.render("ov-r2a"));
    school.points[3].reset = true;
    assertDisconnectedQuota(f.render("ov-r2a"), 1);
    const points = f.options().series.find(s => s.provider === "anthropic").points;
    assert.deepEqual(points.map(p => p.remainingPercent), [10, 0, null, null, 100 - after, 95]);
    assert.equal(points[3].isReset, true);
  }
});

test("W4 ignores seconds of drift in a legacy Claude reset tag and keeps ordinary gaps bridgeable", t => {
  const f = fixture(t);
  const school = line("anthropic", "opaque-school", "opaque-five", [
    [-90, 90], [-80, 100, "reset"], [-70, 95, "gap"], [-60, 99],
  ]);
  school.points[0].resetAt = stamp(60);
  school.points[1].resetAt = at(60) + 3000;
  f.ctx.rangeState.quotaData = [school];
  const node = f.render("ov-r2a");
  const points = f.options().series.find(s => s.provider === "anthropic").points;
  assert.deepEqual(points.map(p => p.remainingPercent), [10, 0, null, 5, 1]);
  assert.equal(node.all(".quota-reset-marker").length, 0);
  assert.equal(node.all(".ts-bridge-path").length, 1);
});

test("native W2 merges sources per pool and cuts on a changed or elapsed resetAt without a reset marker", t => {
  const f = fixture(t);
  const school = f.ctx.schemeB.accounts[0];
  const reading = (n, usedPercent, reset, fields = {}) => ({
    observedAt: stamp(n), resetAt: stamp(reset), usedPercent, state: "observed",
    poolKey: "opaque-five", scope: "five_hour", source: "t3_provider_log", ...fields,
  });
  const resetAt = at(70) + 123;
  school.history = [
    reading(-9, 9, 10), reading(-8, 14, 10, { source: "claude_config_cache" }),
    reading(-7, 2, 70, { resetAt: iso(resetAt) }), reading(-1, 33, 70, { resetAt }),
  ];
  const node = f.render("an-r2a");
  assert.equal(f.options().series.length, 1);
  assert.equal(f.options().series[0].dash, "");
  assert.equal(f.options().series[0].points.at(-1).resetAt, resetAt);
  assert.deepEqual(f.options().series[0].points.map(point => point.remainingPercent), [91, 86, null, 98, 67]);
  assert.doesNotMatch(legend(node), /· 线 \d/);
  assertDisconnectedQuota(node);
  assert.deepEqual(f.options().series[0].points[2], { at: at(-8) + 1, remainingPercent: null, isGap: true, breakBefore: true });

  school.history = [
    reading(-9, 9, -7), reading(-8, 14, -7), reading(-7, 2, -7),
    reading(-6, 4, -7, { state: "conflict" }), reading(-1, 33, 70),
  ];
  f.render("an-r2a");
  assert.deepEqual(f.options().series[0].points.map(point => point.remainingPercent), [91, 86, null, 98, null, 67]);
  assert.equal(node.all(".quota-reset-marker").length, 0);
  assert.equal(node.all(".ts-bridge-path").length, 0, "a conflict cannot hide a window change");

  school.history = [
    reading(-9, 9, 10, { resetAt: null }), reading(-8, 14, 10, { resetAt: null }),
    reading(-7, 2, 70), reading(-1, 33, 70),
  ];
  f.render("an-r2a");
  assert.deepEqual(f.options().series[0].points.map(point => point.remainingPercent), [91, 86, null, 98, 67]);
  assertDisconnectedQuota(node);
});

test("native W2 ignores seconds of drift but separates equal zeroes when the deadline moves ten minutes", t => {
  const f = fixture(t);
  const deadline = at(60) + 3000;
  const school = f.ctx.schemeB.accounts[0];
  school.history = [
    [-90, 90, stamp(60)], [-80, 100, deadline], [-70, 100, deadline + 10 * minute], [-60, 5, stamp(70)],
  ].map(([n, usedPercent, resetAt]) => ({
    poolKey: "opaque-five", scope: "five_hour", state: "observed", observedAt: stamp(n), usedPercent, resetAt,
  }));
  const node = f.render("an-r2a");
  const points = f.options().series[0].points;
  assert.deepEqual(points.map(p => p.remainingPercent), [10, 0, null, 0, 95]);
  assert.equal(points[1].resetAt, deadline);
  assertDisconnectedQuota(node);

  school.history.splice(2, 0, {
    ...school.history[2], observedAt: stamp(-75), state: "missing_percent", usedPercent: null,
  });
  assertDisconnectedQuota(f.render("an-r2a"));
  assert.deepEqual(f.options().series[0].points.map(p => p.remainingPercent), [10, 0, null, 0, 95]);
});

test("native W2 keeps reported resets on a real zero and on a missing percentage", t => {
  const f = fixture(t);
  const sample = { poolKey: "opaque-five", scope: "five_hour", state: "observed", resetAt: stamp(60) };
  f.ctx.schemeB.accounts[0].history = [
    { ...sample, observedAt: stamp(-100), usedPercent: 90 },
    { ...sample, observedAt: stamp(-90), usedPercent: 100, reset: true },
    { ...sample, observedAt: stamp(-60), usedPercent: null, state: "missing_percent", reset: true },
    { ...sample, observedAt: stamp(-30), usedPercent: 100 },
  ];
  const node = f.render("an-r2a");
  assert.deepEqual(f.options().series[0].points.map(p => [p.remainingPercent, p.isReset]), [
    [10, false], [0, true], [null, true], [0, false],
  ]);
  assert.equal(node.all(".quota-reset-marker").length, 2);
  assert.equal(node.all(".ts-bridge-path").length, 0);
});

test("native W3 keeps distinct instances and non-reset cuts", t => {
  const f = fixture(t);
  const resetAt = at(30) + 456;
  const google = (instanceKey, remainingPercent) => ({
    instanceKey, poolKey: "opaque-shared", groupName: "共享池", windowSeconds: 604800,
    history: [-8, -7, -6, -4, -3, -2].map(n => ({
      checkedAt: stamp(n), resetAt: iso(n < -6 ? resetAt - 10 * minute : resetAt), remainingPercent, state: "observed",
    })),
    transitions: [
      { to: stamp(-7), kind: "fall_unverified" }, { to: stamp(-6), kind: "reset_changed" },
      { to: stamp(-3), kind: "gap" },
    ],
  });
  f.ctx.agObs.pools = [google("index-key-1", 79), google("index-key-2", 44)];
  const node = f.render("gg-r2a");
  const { series } = f.options();
  assert.deepEqual(series.map(item => item.label), ["实例 1 · 共享池 · 每周", "实例 2 · 共享池 · 每周"]);
  assert.notEqual(series[0].id, series[1].id);
  assert.equal(series[0].points.at(-1).resetAt, resetAt);
  assert.deepEqual(series.map(item => item.points.map(point => point.remainingPercent)), [
    [79, 79, null, 79, 79, null, 79, 79], [44, 44, null, 44, 44, null, 44, 44],
  ]);
  assert.equal(node.all(".quota-reset-marker").length, 0);
  assert.equal(node.all(".gap-marker").length, 2);
  assert.deepEqual(node.all(".quota-history-line").map(path => path.getAttribute("d").match(/M/g).length), [2, 2],
    "equal balances join across a plain gap but not a window change");
});

function googleReading(n, remainingPercent, resetAt, state = "observed") {
  return { checkedAt: stamp(n), remainingPercent, resetAt, state };
}

function googleGap(before, middle, next, remaining) {
  const history = [
    googleReading(-260, 0, before, before == null ? "no_reset" : "observed"),
    googleReading(-250, 0, middle, middle == null ? "no_reset" : "observed"),
    googleReading(-235, null, null, "missing"),
    googleReading(-225, remaining, next), googleReading(-215, remaining, next),
  ];
  const transitions = [middle == null ? "gap" : "flat", "gap", "gap", "flat"].map((kind, i) => ({
    from: history[i].checkedAt, to: history[i + 1].checkedAt, kind,
  }));
  return { instanceKey: "one", poolKey: "p", windowSeconds: 18000, history, transitions };
}

for (const after of [0, 90]) {
  test(`native W3 keeps the noon cutoff across a percentage-only zero before a new ${after}% reading`, t => {
    const f = fixture(t);
    for (const known of [true, false]) {
      f.ctx.agObs.pools = [googleGap(stamp(-240), known ? stamp(-240) : null, stamp(60), after)];
      const node = f.render("gg-r2a"), chart = frame(node);
      const read = key => {
        fire(chart, "keydown", { key });
        return chart.getAttribute("aria-valuetext");
      };
      assert.ok(read("End").endsWith(" " + after + "%"));
      assert.ok(read("ArrowLeft").endsWith(" " + after + "%"));
      assert.match(read("ArrowLeft"), /12:05.*暂无$/);
      assert.match(read("ArrowLeft"), /11:50.* 0%$/);
      const zero = f.options().series[0].points.find(p => p.at === at(-250));
      assert.equal(zero.resetAt, known ? at(-240) : undefined);
      assertDisconnectedQuota(node);
    }
  });
}

test("native W3 compares the next deadline across a percentage-only reading before expiry", t => {
  const f = fixture(t);
  for (const after of [0, 90]) {
    f.ctx.agObs.pools = [googleGap(stamp(-180), null, stamp(-170), after)];
    assertDisconnectedQuota(f.render("gg-r2a"));

    f.ctx.agObs.pools = [googleGap(stamp(-180), null, at(-180) + 121000, after)];
    const node = f.render("gg-r2a");
    assert.equal(node.all(".ts-bridge-path").length, after === 0 ? 0 : 1);
    assert.equal(node.querySelector(".quota-history-line").getAttribute("d").match(/M/g).length, after === 0 ? 1 : 2);
    assert.equal(node.all(".quota-reset-marker").length, 0);
  }
});

test("native W3 expires a known deadline only once across consecutive percentage-only readings", t => {
  const f = fixture(t);
  const history = [googleReading(-260, 0, stamp(-240)),
    ...[-250, -245, -240, -230].map(n => googleReading(n, 0, null, "no_reset")),
    googleReading(-220, 0, stamp(60))];
  f.ctx.agObs.pools = [{
    instanceKey: "one", poolKey: "p", history,
    transitions: history.slice(1).map(p => ({ to: p.checkedAt, kind: "gap" })),
  }];
  assertDisconnectedQuota(f.render("gg-r2a"));
  const points = f.options().series[0].points;
  assert.deepEqual(points.filter(p => p.breakBefore).map(p => p.at), [at(-245) + 1]);
  assert.deepEqual(points.filter(p => !p.isGap).map(p => [p.remainingPercent, p.resetAt]), [
    [0, at(-240)], [0, undefined], [0, undefined], [0, undefined], [0, undefined], [0, at(60)],
  ]);
});

test("native W3 never carries a deadline past a reported reset or into another pool or instance", t => {
  const f = fixture(t);
  const reset = googleGap(stamp(-240), null, stamp(30), 0);
  reset.history[1].reset = true;
  f.ctx.agObs.pools = [
    reset,
    { ...googleGap(null, null, stamp(60), 0), poolKey: "q" },
    { ...googleGap(null, null, stamp(90), 0), instanceKey: "two" },
  ];
  const node = f.render("gg-r2a");
  assert.equal(node.all(".quota-reset-marker").length, 1);
  for (const line of f.options().series) {
    assert.ok(!line.points.some(p => p.breakBefore), "no inferred cut without a current deadline");
  }
});

test("native W3 keeps deadline drift continuous and a plain gap bridgeable", t => {
  const f = fixture(t);
  const shifted = at(60) + 121000;
  f.ctx.agObs.pools = [{
    instanceKey: "one", poolKey: "p",
    history: [
      googleReading(-100, 45, stamp(60)), googleReading(-90, 41, shifted),
      googleReading(-80, 40, iso(shifted - 3000)), googleReading(-40, 0, shifted),
    ],
    transitions: [
      { from: stamp(-100), to: stamp(-90), kind: "reset_changed" },
      { from: stamp(-90), to: stamp(-80), kind: "reset_changed" },
      { from: stamp(-80), to: stamp(-40), kind: "gap" },
    ],
  }];
  const node = f.render("gg-r2a");
  assert.deepEqual(f.options().series[0].points.map(p => p.remainingPercent), [45, 41, 40, null, 0]);
  assert.equal(f.options().series[0].points[1].resetAt, shifted);
  assert.equal(node.all(".gap-marker").length, 1);
  assert.equal(node.all(".ts-bridge-path").length, 1);
  assert.equal(node.all(".quota-reset-marker").length, 0);
});

test("native W3 compares real readings across missing percentages and conflicts", t => {
  const f = fixture(t);
  const pool = {
    instanceKey: "one", poolKey: "p",
    history: [
      googleReading(-100, 10, stamp(60)), googleReading(-90, 0, stamp(60)),
      googleReading(-80, null, stamp(70), "missing"), googleReading(-70, null, null, "conflict"),
      googleReading(-60, 91, stamp(70)), googleReading(-50, 80, stamp(70)),
    ],
    transitions: [-80, -70, -60].map(n => ({ from: stamp(n - 10), to: stamp(n), kind: "gap" })),
  };
  f.ctx.agObs.pools = [pool];
  assertDisconnectedQuota(f.render("gg-r2a"));
  assert.deepEqual(f.options().series[0].points.map(p => p.remainingPercent), [10, 0, null, null, 91, 80]);
  assert.equal(f.options().series[0].points[4].breakBefore, true);
});

test("native W3 cuts a gap at an expired deadline even when the next deadline is unknown", t => {
  const f = fixture(t);
  f.ctx.agObs.pools = [{
    instanceKey: "one", poolKey: "p",
    history: [
      googleReading(-100, 10, stamp(-60)), googleReading(-90, 0, stamp(-60)),
      googleReading(-60, 91, null, "no_reset"), googleReading(-50, 91, null, "no_reset"),
    ],
    transitions: [{ to: stamp(-60), kind: "gap" }, { to: stamp(-50), kind: "gap" }],
  }];
  assertDisconnectedQuota(f.render("gg-r2a"));
  assert.deepEqual(f.options().series[0].points.map(p => p.remainingPercent), [10, 0, null, 91, null, 91]);
});

test("native W3 keeps idle full readings together until the five-hour window elapses", t => {
  const f = fixture(t);
  f.ctx.agObs.pools = [{
    instanceKey: "one", poolKey: "p", windowSeconds: 18000,
    history: [-540, -480, -180, -150].map(n => googleReading(n, 100, stamp(n + 300))),
    transitions: [-480, -180, -150].map(to => ({ to: stamp(to), kind: "gap" })),
  }];
  assertDisconnectedQuota(f.render("gg-r2a"));
  assert.deepEqual(f.options().series[0].points.filter(p => p.isGap).map(p => Boolean(p.breakBefore)),
    [false, true, false]);

  const pool = f.ctx.agObs.pools[0];
  pool.history.splice(1, 0, googleReading(-510, 100, null, "no_reset"));
  pool.transitions.push({ to: stamp(-510), kind: "gap" });
  for (const remaining of [100, 0]) {
    pool.history[1].remainingPercent = remaining;
    f.render("gg-r2a");
    assert.deepEqual(f.options().series[0].points.filter(p => p.isGap).map(p => Boolean(p.breakBefore)),
      [false, remaining !== 100, true, false], "a real zero rules out an idle moving window");
  }
});

test("native W3 keeps a legacy reset_changed cut without deadlines", t => {
  const f = fixture(t);
  f.ctx.agObs.pools = [{
    instanceKey: "one", poolKey: "p",
    history: [-120, -110, -100, -90].map(n => googleReading(n, 0, null, "no_reset")),
    transitions: [{ to: stamp(-100), kind: "reset_changed" }],
  }];
  assertDisconnectedQuota(f.render("gg-r2a"));
});

test("native W3 honors reported resets on a zero and a missing reading", t => {
  const f = fixture(t);
  f.ctx.agObs.pools = [{
    instanceKey: "one", poolKey: "p",
    history: [
      googleReading(-110, 0, stamp(20)), { ...googleReading(-100, 0, stamp(60)), reset: true },
      { ...googleReading(-50, null, stamp(60), "missing"), reset: true }, googleReading(-40, 73, stamp(60)),
    ],
    transitions: [{ to: stamp(-100), kind: "reset_changed" }, { to: stamp(-50), kind: "gap" }],
  }];
  const node = f.render("gg-r2a");
  assert.equal(node.all(".quota-reset-marker").length, 2);
  assert.equal(node.all(".ts-bridge-path").length, 0);
  assert.deepEqual(f.options().series[0].points.map(p => [p.remainingPercent, p.isReset]), [
    [0, false], [0, true], [null, true], [73, false],
  ]);
});

test("overview clicks preserve the pending pill and accepted window, then adopt success or restore on failure", t => {
  const f = fixture(t);
  f.ctx.rangeState.quotaData = [line("openai", "key", "primary", [[-19, 3]])];
  f.ctx.rangeState.flowData = [flow("openai", 60, at(-1), 1)];
  const calls = [];
  f.ctx.setQuotaRange = days => { calls.push(days); f.ctx.rangeState.quotaLoading = true; };
  f.ctx.setFlowRange = (...args) => { calls.push(args); f.ctx.rangeState.flowLoading = true; };
  let node = f.render("ov-r2a");
  const flowNode = f.render("ov-r2b");
  const liveFlowFrame = frame(flowNode);
  pill(node, "14d").focus();
  fire(pill(node, "14d"), "click");
  node = f.render("ov-r2a");
  assert.deepEqual(calls, [14]);
  assert.equal(pressed(node, "14d"), "true");
  assert.equal(f.doc.activeElement, pill(node, "14d"));
  assert.deepEqual(f.doc.focuses.at(-1).options, { preventScroll: true });
  assert.equal(f.options().startMs, end - day);
  assert.match(stateText(node), /仍显示近 1 天/);
  fire(pill(node, "30d"), "click");
  f.render("ov-r2a");
  assert.equal(pressed(node, "30d"), "true");
  Object.assign(f.ctx.rangeState, { quotaDays: 30, quotaLoading: false, quotaHeader: { asOf: stamp(1) } });
  f.render("ov-r2a");
  assert.equal(f.options().startMs, at(1) - 30 * day);
  assert.equal(pressed(node, "30d"), "true");
  fire(pill(node, "7d"), "click");
  Object.assign(f.ctx.rangeState, { quotaLoading: false, quotaError: "request_failed" });
  f.render("ov-r2a");
  assert.equal(pressed(node, "30d"), "true");
  assert.match(stateText(node), /更新失败，仍显示近 30 天/);
  assert.equal(frame(flowNode), liveFlowFrame);
  for (const [key, seconds] of [["6h", 300], ["24h", 900], ["7d", 3600], ["1h", 60]]) {
    fire(pill(flowNode, key), "click");
    f.render("ov-r2b");
    assert.equal(pressed(flowNode, key), "true");
    assert.equal(f.options().startMs, end - hour);
    assert.deepEqual(calls.at(-1), [key, key, seconds]);
  }
});

test("provider windows use the exact route, accepted scope and packet, retaining old content on failure or late response", async t => {
  const f = fixture(t);
  const requests = [], queries = [];
  f.ctx.store.request = (path, { signal }) => new Promise(resolve => requests.push({ path, signal, resolve }));
  f.ctx.store.query = params => {
    queries.push(params);
    const row = (scopeKey, requestSeq, extra = {}) => ({
      view: "anthropic", fence, requestSeq, asOf: stamp(4), key: { poolScope: "hist:pool" },
      value: line("anthropic", scopeKey, "opaque-five", [[-2, 8]]), ...extra,
    });
    return [
      row("opaque-school", 2), row("opaque-personal", 2), row("opaque-school", 1),
      row("opaque-school", 3, { fence: { ...fence, scopeEpoch: 0 } }),
      row("opaque-school", 4, { view: "overview" }), row("opaque-school", 5, { key: { poolScope: "pool:now" } }),
    ];
  };
  f.ctx.requestRender = () => assert.fail("provider completion may not ask the loader to rerender");
  const node = f.render("an-r2a");
  fire(pill(node, "7d"), "click");
  assert.equal(f.options().startMs, end - day);
  assert.equal(pressed(node, "7d"), "true");
  const old = requests.at(-1);
  assert.equal(old.path, "/api/v1/overview/quota-history?view=anthropic&tz=UTC&days=7");

  fire(pill(node, "14d"), "click");
  assert.equal(old.signal.aborted, true);
  const latest = requests.at(-1);
  assert.match(latest.path, /days=14$/);
  f.render("an-r2a"); // the store subscription may run before request settles
  latest.resolve({ status: "accepted" });
  await Promise.resolve();
  assert.deepEqual(queries, [{
    ns: { route: "/api/v1/overview/quota-history", canonicalTz: "UTC" },
    provider: "anthropic", timeRange: "14d",
  }]);
  assert.deepEqual(f.options().series.map(item => item.points[0].remainingPercent), [92]);
  assert.equal(f.options().endMs, at(4));
  assert.equal(pressed(node, "14d"), "true");

  old.resolve({ status: "accepted" });
  await Promise.resolve();
  assert.equal(queries.length, 1);
  assert.equal(pressed(node, "14d"), "true");
  fire(pill(node, "30d"), "click");
  requests.at(-1).resolve({ status: "failed" });
  await Promise.resolve();
  assert.equal(pressed(node, "14d"), "true");
  assert.match(stateText(node), /更新失败，仍显示近 14 天/);

  fire(pill(node, "7d"), "click");
  const cancelled = requests.at(-1);
  f.ctx.schemeB.activeAccount = "personal";
  f.render("an-r2a");
  assert.equal(cancelled.signal.aborted, true);
  assert.equal(pressed(node, "1d"), "true");
  assert.match(node.textContent, /个人/);
  f.ctx.schemeB.activeAccount = "school";
  f.render("an-r2a");
  assert.equal(pressed(node, "14d"), "true");
  fire(pill(node, "1d"), "click");
  assert.equal(f.options().endMs, end);
});

test("Anthropic scope toggle uses provider-owned scope and never presents machine flow as account flow", async t => {
  const f = fixture(t);
  f.ctx.rangeState.flowHeader = { asOf: stamp(20) };
  f.ctx.rangeState.flowKey = "7d";
  f.ctx.panel.flow.push(flow("openai", 60, at(-1), 9999));
  const node = f.render("an-r2b");
  const toggle = () => node.querySelector(".v1-machine-flow");
  assert.equal(f.options().rangeOptions.length, 0);
  assert.equal(f.options().series[0].points[0].totalTokens, 340);
  toggle().focus();
  node.dataset.v1Scope = "machine";
  f.render("an-r2b");
  assert.equal(f.doc.activeElement, toggle());
  assert.equal(toggle().getAttribute("aria-pressed"), "true");
  assert.equal(toggle().textContent, "返回本户");
  assert.equal(f.options().rangeOptions.length, 4);
  assert.equal(f.options().endMs, end);
  assert.equal(f.options().series[0].points[0].totalTokens, 805);
  assert.match(frame(node).getAttribute("aria-label"), /Token 流/);
  assert.match(legend(node), /全机 · 含未归属/);
  let requested;
  f.ctx.store.request = async path => { requested = path; return { status: "accepted" }; };
  f.ctx.store.query = () => [300, 900].map(seconds => ({
    view: "anthropic", fence, requestSeq: 1, asOf: stamp(6),
    key: { poolScope: "flow", resetAtOrBucket: "b:" + seconds },
    value: flow("anthropic", seconds, at(-35), seconds),
  }));
  fire(pill(node, "6h"), "click");
  await Promise.resolve();
  assert.equal(requested, "/api/v1/overview/token-flow?view=anthropic&tz=UTC&range=6h&bucketSeconds=300");
  assert.equal(f.options().startMs, at(6) - 6 * hour);
  assert.equal(f.options().series[0].points[0].totalTokens, 300);

  node.dataset.v1Scope = "account";
  f.render("an-r2b");
  assert.equal(f.options().rangeOptions.length, 0);
  assert.equal(f.options().series[0].points[0].totalTokens, 340);
});

test("Google keeps the real 3600s interval and displays a horizontal hour with a truthful exact readout", t => {
  const f = fixture(t);
  f.ctx.agObs.flow = [flow("google", 3600, end - hour, 135)];
  const node = f.render("gg-r2b");
  const { series, startMs, endMs } = f.options();
  assert.equal(series[0].bucketSeconds, 3600);
  assert.equal(series[0].granularity, "hour");
  assert.equal(series[0].points.length, 1);
  assert.equal(series[0].points[0].at, end - hour);
  assert.equal(series[0].points[0].totalTokens, 135);
  assert.deepEqual([startMs, endMs], [end - hour, end]);
  assert.equal(node.querySelector(".line-path").getAttribute("data-granularity"), "hour");
  const width = Number(frame(node).querySelector("svg").getAttribute("viewBox").split(" ")[2]);
  const stroke = node.querySelector(".line-path").getAttribute("d");
  assert.match(stroke, /^M0\.00,\d+\.\d+ H\d+\.\d+$/);
  assert.equal(Number(stroke.split(" H")[1]), width);
  assert.match(legend(node), /每点 60 分钟/);
  fire(frame(node), "pointerup", { clientX: 310, pointerType: "touch" });
  assert.match(node.querySelector(".plot-readout").textContent, /135 · 15:00–16:00/);
  assert.doesNotMatch(node.querySelector(".plot-readout").textContent, /234/);
});

test("mixed bucket sizes retain separate counts; gaps and partial exact buckets stay distinct", t => {
  const f = fixture(t);
  f.ctx.rangeState.flowData = [
    { provider: "openai", bucketSeconds: 60, buckets: [
      ...flow("openai", 60, at(-4), 0).buckets,
      ...flow("openai", 60, at(-3), null, "no_coverage").buckets,
      ...flow("openai", 60, at(-2), 124, "partial").buckets,
    ] },
    flow("anthropic", 30, at(-5), 5678), flow("google", 3600, end - hour, 775),
  ];
  const node = f.render("ov-r2b");
  assert.deepEqual(f.options().series.map(item => item.points.map(point => point.totalTokens)), [[0, null, 124], [], [775], []]);
  assert.match(node.textContent, /部分桶仅显示已核实用量/);
  assert.match(node.textContent, /5,678 Token/);
  assert.match(node.textContent, /原桶数值见图例下方/);
});

test("BN-12: remount restores an exact keyboard instant before focus and cleans up the old chart", t => {
  const f = fixture(t);
  f.ctx.rangeState.quotaData = [line("openai", "key", "primary", [[-22, 9], [-17, 19, "gap"], [-5, 42]])];
  const node = f.render("ov-r2a");
  const original = frame(node);
  const gradient = node.querySelector("linearGradient").getAttribute("id");
  original.focus();
  fire(original, "keydown", { key: "Home" });
  assert.match(original.getAttribute("aria-valuetext"), /91%/);
  // Keep the same cursor instant in a differently scaled SVG coordinate system.
  const svg = original.querySelector("svg"), cross = original.querySelector(".hover-crosshair.visible");
  svg.viewBox = { baseVal: { width: Number(svg.getAttribute("viewBox").split(" ")[2]) / 2 } };
  cross.setAttribute("x1", Number(cross.getAttribute("x1")) / 2);
  f.render("ov-r2a");
  assert.notEqual(frame(node), original);
  assert.notEqual(node.querySelector("linearGradient").getAttribute("id"), gradient);
  assert.equal(f.calls[0].destroyed, 1);
  assert.deepEqual(f.calls.at(-1).hover, [{ time: at(-22), active: null }]);
  assert.equal(f.doc.activeElement, frame(node));
  assert.deepEqual(f.doc.focuses.at(-1).options, { preventScroll: true });
  assert.match(frame(node).getAttribute("aria-valuetext"), /91%/);
  assert.equal(node.querySelector(".plot-readout").hidden, false);
  fire(frame(node), "keydown", { key: "ArrowRight" });
  f.render("ov-r2a");
  assert.equal(f.calls.at(-1).hover[0].time, at(-22) + 1);
  assert.match(frame(node).getAttribute("aria-valuetext"), /OpenAI[^；]*暂无/);
  fire(frame(node), "keydown", { key: "Escape" });
  assert.equal(node.querySelector(".plot-readout").hidden, true);
  f.render("ov-r2a");
  assert.equal(f.doc.activeElement, frame(node));
  assert.equal(node.querySelector(".plot-readout").hidden, true);
  assert.equal(frame(node).querySelector(".hover-crosshair.visible"), null);
  assert.equal(frame(node).getAttribute("aria-valuetext"), null);
  fire(frame(node), "keydown", { key: "Home" });
  f.render("ov-r2a");
  fire(frame(node), "pointerleave", { pointerType: "mouse" });
  assert.equal(node.querySelector(".plot-readout").hidden, true);
  const handle = f.handles.get("ov-r2a");
  handle.dispose();
  handle.dispose();
  assert.equal(f.calls.at(-1).destroyed, 1);
});

const requiredPeerEvents = ["focusin", "keydown", "click"];
const nativeTitle = /\btitle\s*=|\bsetAttribute\s*\(\s*["']title["']\s*,|\.title\s*=/i;
const resetDom = /\bscrollTo\s*\(\s*0\s*,\s*0\s*\)|\bscrollTop\s*=\s*0\b|\binnerHTML\s*=\s*(?:"\s*"|'\s*'|\x60\s*\x60)|\breplaceChildren\s*\(\s*\)/;
const fakeLoading = /\b(?:minSkeletonMs|fakeSkeleton|artificialDelay|simulateFastSwitch|fakeTransitionMs)\b|(?:setTimeout|setInterval)\s*\([^;]{0,400}(?:skeleton|placeholder)/i;
const aggregateQuota = /\bMath\.max\s*\(\s*\.\.\.\s*[\w.]*pools\b|\b(?:total|combined|allProviders|crossProvider)(?:remaining|capacity)\w*|\b(?:(?:remaining|full)Tokens)\b[^\n]*(?:\+|\breduce\b)|(?:\+|\breduce\b)[^\n]*\b(?:(?:remaining|full)Tokens)\b/i;
const ttl = "(?:cache_?)?write_?";
const ttl5 = ttl + "5m\\w*", ttl1 = ttl + "1h\\w*";
const mixTtl = new RegExp("(?:" + ttl5 + "|" + ttl1 + ")\\s*[+=]\\s*(?:[\\w.]+\\.)?(?:" +
  ttl1 + "|" + ttl5 + ")\\b|(?:^|\\b)\\w*\\.(?:reduce|sum)\\([^;]*" + ttl +
  "(?:5m|1h)\\w*[^;]*" + ttl + "(?:5m|1h)\\w*", "i");
const moneyBalance = /\b(?:subscriptionBalanceUsd|remainingSubscriptionUsd|planBalanceUsd|remainingPlanUsd)\b|\b(?:subscription|plan)Balance\s*[:=]\s*[\w.]*(?:api|cost|usd|spent)\w*|\b(?:monthlyPlanUsd|subscriptionPriceUsd|planBudgetUsd)\s*-\s*[^;\n]*(?:cost|usd|spent)/i;
const banned = [
  nativeTitle, resetDom, fakeLoading, aggregateQuota, mixTtl, moneyBalance,
  /阶段\s*[A-Z]|· 线 \d/,
  /\bdisplay\s*:\s*none\b|\.hidden\s*=\s*true\b|<\s*details\b/i,
  /\bauth\s*(?:\??\.\s*|\[\s*["'])label\b/i,
  /\bcase\s+["']gemini|\.startsWith\s*\(\s*["']gemini|\/\^gemini/i,
  /主导(?:时段)|纯(?:段)|单模型(?:段)/,
];
const declarations = /([\w$.]+)\s*\.\s*addEventListener\s*\(\s*["'](pointerover|focusin|keydown|click)["']/g;

function auditSource(source, file) {
  for (const rule of banned) assert.doesNotMatch(source, rule, file);
  const events = [...source.matchAll(declarations)].map(match => ({
    target: match[1], name: match[2], line: source.slice(0, match.index).split("\n").length,
  }));
  for (const entry of events.filter(event => event.name === "pointerover")) {
    for (const event of requiredPeerEvents) {
      assert.ok(events.some(candidate => candidate.target === entry.target && candidate.name === event
        && Math.abs(candidate.line - entry.line) <= 30), file + ":" + entry.line + " " + entry.target + " lacks " + event);
    }
  }
}

function auditDom(node) {
  for (const el of node.all()) {
    assert.equal(el.getAttribute("title"), null);
    assert.notEqual(el.tag, "details");
    assert.notEqual(el.style.display, "none");
    if (el.events.has("pointerover")) for (const event of requiredPeerEvents) assert.ok(el.events.has(event));
    for (const [key, value] of el.attrs) assert.doesNotMatch(key + " " + value, aggregateQuota);
  }
}

test("BN-5 / BN-6: all V1 sources pass scanner parity (including other workers' files when present)", () => {
  const files = readdirSync(variant, { recursive: true }).filter(file => /\.(?:js|mjs|css|html)$/.test(file));
  assert.ok(files.includes("charts-wiring.js"));
  for (const file of files) auditSource(readFileSync(new URL(file.replaceAll("\\", "/"), variant), "utf8"), file);
});

test("cold usage cards wait for data; exact long-period counts and coverage exceptions remain in the breakdown", t => {
  const f = fixture(t);
  const usage = f.slot("ov-r1b"), { panel } = f.ctx;
  panel.header = null;
  const initial = v1.usageSummary(usage, f.ctx);
  assert.deepEqual(usage.all(".ts-usage-value").map(node => node.textContent), Array(5).fill("读取中"));
  assert.equal(usage.all(".ts-provider-row").length, 0);
  assert.equal(usage.all(".ts-usage-delta").length, 0);
  assert.doesNotMatch(usage.textContent, /未核|未取得|缺少/);
  initial.dispose();

  panel.header = { asOf: stamp(0) };
  panel.usage = ["today", "yesterday", "7d", "30d", "all", "48h"].map(period => ({
    period, exact: 123456, openaiEstimatedDelta: 9, coverage: period === "30d" ? "partial" : "complete",
    parts: [...providers, "deepseek"].map((provider, i) => ({
      provider, exact: [123400, 40, 7, 9][i], coverage: period === "30d" && i === 2 ? "partial" : "complete",
    })),
  }));
  const ready = v1.usageSummary(usage, f.ctx);
  t.after(() => ready.dispose());
  assert.equal(usage.all(".ts-provider-row").length, 8);
  const triggers = usage.all(".ts-usage-trigger");
  assert.equal(triggers.length, 3);
  for (const target of triggers) {
    assert.equal(target.querySelector(".ts-usage-value").textContent, "12.3 万");
    assert.equal(target.querySelector(".ts-usage-exact"), null);
    fire(usage, "focusin", { target });
    const band = usage.querySelector("#v1-usage-band");
    assert.match(band.textContent, /精确合计\s*123,456/);
    assert.equal(band.all(".ts-provider-row").length, 4);
    assert.equal(band.querySelector(".ts-usage-coverage")?.textContent,
      target.dataset.period === "30d" ? "Google：部分覆盖" : undefined);
  }
});

test("Anthropic keeps the school/personal card grouping, pool names and separate line colors across views", t => {
  const f = fixture(t);
  const now = Date.now();
  const { schemeB, panel, rangeState } = f.ctx;
  schemeB.header = { asOf: iso(now) };
  const [school, personal] = schemeB.accounts;
  const pool = (key, scope, model) => ({
    poolKey: key, scope, model, state: "active", remainingPercent: 75,
    observedAt: iso(now - minute), resetAt: iso(now + hour), validUntil: iso(now + minute),
  });
  school.pools = [pool("primary", "five_hour"), pool("weekly", "weekly_all"), pool("apps", "weekly_oauth_apps")];
  personal.pools = [pool("primary", "five_hour"), pool("family", "weekly_scoped", "Claude Fable")];
  school.models48h = [{ model: "claude-opus-5-5", exact: 110, subagent: 10,
    components: { cacheWrite5m: 81, cacheWrite1h: 29 } }];
  for (const account of schemeB.accounts) {
    const { slot, scopeKey } = account;
    account.state = "ready";
    account.bottlenecks = [];
    for (const item of account.pools) {
      const { poolKey } = item;
      const family = poolKey === "family" ? "fable" : poolKey === "apps" || (slot === "school" && poolKey === "primary") ? null : "opus";
      if (family) account.bottlenecks.push({ family, applicablePoolKeys: [poolKey],
        limitingPoolKeys: [poolKey], remainingPercent: item.remainingPercent });
      panel.balances.push({ ...item, provider: "anthropic", slot, scopeKey, limitingFamilies: family ? [family] : [] });
      rangeState.quotaData.push(line("anthropic", scopeKey, poolKey, [[-5, 25]]));
    }
  }
  const hero = f.slot("ov-r1a");
  const controller = v1.heroModels(hero, f.ctx);
  t.after(() => controller.dispose());
  const { left, right, view } = providerFixture(t, f, "anthropic");
  for (const node of [hero, left]) {
    const accounts = node.all(".v1-account");
    assert.deepEqual(accounts.map(a => [a.dataset.account, a.dataset.modelCount, a.all(".ts-hero-card").length]),
      [["school", "1", 1], ["personal", "2", 2]]);
    assert.match(node.textContent, /原生比例 · 未换算 Token/);
    for (const name of ["7 天全模型池", "7 天 OAuth 应用池", "7 天 Fable 池"]) assert.ok(node.textContent.includes(name));
  }
  assert.deepEqual(right.querySelector(".v1-components").all("dd").map(node => node.textContent), ["81", "29"]);
  f.render("ov-r2a");
  const lines = f.options().series.filter(item => item.provider === "anthropic");
  assert.deepEqual(lines.map(item => item.label), ["机构 · 5 小时会话池", "机构 · 7 天全模型池",
    "机构 · 7 天 OAuth 应用池", "个人 · 5 小时会话池", "个人 · 7 天 Fable 池"]);
  assert.deepEqual([lines[0].dash, lines[3].dash], ["", ""]);
  assert.equal(lines[0].color, "var(--v1-anthropic)");
  assert.equal(lines[3].color, "var(--v1-anthropic-personal)");
  schemeB.activeAccount = "personal";
  view.render("interaction");
  assert.equal(f.options().series[0].color, lines[3].color);
});

test("Google names the ring briefly and keeps exact instance and pool metadata away from the model mapping", t => {
  const f = fixture(t);
  f.ctx.now = () => end;
  const pool = {
    instanceKey: "opaque-instance", poolKey: "opaque-pool", groupName: "Gemini 4 系列共享池",
    poolName: "Gemini 4 5 小时会话池", windowSeconds: 18000,
    current: { checkedAt: stamp(-1), resetAt: stamp(50), remainingPercent: 79, state: "observed" },
  };
  f.ctx.agObs.pools = [pool, { ...pool, poolKey: "opaque-week", groupName: "周池",
    poolName: "周额度", windowSeconds: 604800, current: { ...pool.current, resetAt: stamp(900) } }];
  const { left } = providerFixture(t, f, "google");
  const meter = left.querySelector(".balance-meter");
  assert.equal(meter.querySelector("strong").textContent, "Gemini 4 共享池 · 5h · 剩 79%");
  assert.match(meter.querySelector("span").textContent, /实例 1 · Gemini 4 系列共享池 · Gemini 4 5 小时会话池/);
  const model = left.querySelector('[data-model-id="gemini-4-neon"]');
  assert.equal(model.querySelector(".balance-primary").textContent, "未证实");
  assert.equal(model.querySelector(".ts-balance-ring"), null);
  assert.doesNotMatch(left.textContent, /opaque-/);
});

test("hidden provider ticks defer both chart rebuilds until activation", t => {
  const f = fixture(t);
  const { view, quota, flow } = providerFixture(t, f, "anthropic");
  const original = [frame(quota), frame(flow)];
  view.deactivate();
  f.ctx.schemeB.activeAccount = "personal";
  view.render("store");
  view.render("switch");
  assert.equal(f.calls.length, 2);
  assert.equal(frame(quota), original[0]);
  assert.equal(frame(flow), original[1]);
  view.activate();
  assert.equal(f.calls.length, 4);
  assert.deepEqual(f.calls.map(call => call.destroyed), [1, 1, 0, 0]);
  assert.match(flow.textContent, /个人/);
});

test("V1 entry mounts and disposes six renderers; scan every mounted slot and the expanded breakdown", t => {
  const f = fixture(t);
  const mixed = search => parseVariantConfig(search).slotVariants;
  assert.deepEqual(parseVariantConfig(""), { enabled: false });
  assert.deepEqual(mixed("?variant=v1&mix=usage:v2,flow:v4"), {
    hero: "v1", usage: "v2", quota: "v1", flow: "v4", anthropic: "v1", google: "v1",
  });
  assert.deepEqual(mixed("?variant=v2&mix=hero:v1,google:v1"), {
    hero: "v1", usage: "v2", quota: "v2", flow: "v2", anthropic: "v2", google: "v1",
  });
  assert.equal(v1.quotaHistoryChart, renderQuotaHistoryChart);
  assert.equal(v1.tokenFlowChart, renderTokenFlowChart);
  const parts = providers.map((provider, i) => ({
    provider, exact: [130, 40, 7][i], coverage: "complete", pendingKnown: 20,
  }));
  f.ctx.panel.usage = ["today", "yesterday", "7d", "30d", "all", "48h"]
    .map(period => ({ period, exact: 177, openaiEstimatedDelta: 9, coverage: "complete", from: stamp(-60), to: stamp(0), parts }));
  const hero = f.slot("ov-r1a"), usage = f.slot("ov-r1b");
  const anthropic = f.slot("anthropic-view"), google = f.slot("google-view");
  const slotA = f.slot("an-r2a"), slotB = f.slot("an-r2b");
  anthropic.append(f.slot("an-r1a"), f.slot("an-r1b"), slotA, slotB);
  google.append(f.slot("gg-r1a"), f.slot("gg-r1b"), f.slot("gg-r2a"), f.slot("gg-r2b"));
  const controllers = [
    v1.heroModels(hero, f.ctx), v1.usageSummary(usage, f.ctx),
    v1.quotaHistoryChart(f.slot("ov-r2a"), f.ctx), v1.tokenFlowChart(f.slot("ov-r2b"), f.ctx),
    v1.anthropicView(anthropic, f.ctx), v1.googleView(google, f.ctx),
  ];
  t.after(() => { for (const controller of controllers) controller.dispose(); });
  controllers[4].render("mount");
  controllers[5].render("mount");
  assert.equal(f.calls.length, 6);
  assert.doesNotMatch(usage.textContent, /\b186\b/);
  const period = usage.querySelector('button[data-period="7d"]');
  const band = usage.querySelector("#v1-usage-band");
  fire(usage, "pointerover", { target: period, pointerType: "mouse" });
  assert.equal(period.getAttribute("aria-expanded"), "true");
  assert.match(band.textContent, /177/);
  assert.match(band.textContent, /\+估\s*9/);
  auditDom(f.root);
  fire(usage, "keydown", { key: "Escape" });
  assert.equal(period.getAttribute("aria-expanded"), "false");

  const before = frame(slotA), toggle = slotB.querySelector(".v1-machine-flow");
  toggle.focus();
  fire(anthropic, "click", { target: toggle });
  assert.equal(slotB.dataset.v1Scope, "machine");
  assert.equal(frame(slotA), before);
  assert.equal(f.doc.activeElement, slotB.querySelector(".v1-machine-flow"));
  fire(anthropic, "click", { target: anthropic.querySelector('button[data-slot-account="school"]') });
  assert.equal(slotB.dataset.v1Scope, "account");
  assert.equal(frame(slotA), before);
  auditDom(f.root);
});

test("BN-5: scanner parity rejects unsafe markup, wrong-target disclosure, clear-and-jump, and quota arithmetic", () => {
  const listener = (node, name) => node + '.addEventListener("' + name + '", fn);';
  const good = ["pointerover", ...requiredPeerEvents].map(name => listener("button", name)).join("\n");
  assert.doesNotThrow(() => auditSource(good, "positive"));
  assert.throws(() => auditSource(good.replace("button.addEventListener", "another.addEventListener"), "wrong element"));
  assert.throws(() => auditSource(good.replace("\n", "\n".repeat(31)), "out of window"));
  const bad = [
    "<div " + 'title' + '="hint">', 'el.setAttribute(' + '"title", "hidden")',
    "window.scroll" + "To(0, 0)", "parent.scroll" + "Top = 0",
    'root.inner' + 'HTML = ""', "root.replace" + "Children()",
    "setTimeout(() => " + "showPlaceholder(), 100)",
    "Math." + "max(...pools)", "old.write" + "1h = old.write5m",
    "x.write5" + "m + x.write1h", "remainingSub" + "scriptionUsd = 10",
  ];
  for (const text of bad) assert.throws(() => auditSource(text, "negative fixture"));
});

function quotaLine(provider, samples, poolKey = "p", scopeKey = "one") {
  const row = line(provider, scopeKey, poolKey, samples);
  for (const point of row.points) {
    point.resetAt = provider === "google" && point.gap === "conflict" ? null : stamp(60);
  }
  return row;
}

// Send the same checks through the projected and native packet shapes, then
// inspect the shared chart's actual cursor, including times between samples.
function quotaProbe(t, id, rows) {
  const f = fixture(t);
  const { ctx } = f;
  if (id === "ov-r2a") ctx.rangeState.quotaData = rows;
  if (id === "an-r2a") {
    ctx.schemeB.accounts[0].history = rows[0].points.map(p => ({
      poolKey: rows[0].poolKey, scope: "five_hour", source: "t3_provider_log",
      observedAt: p.at, resetAt: p.resetAt, usedPercent: p.usedPercent, state: p.gap ?? "observed",
    }));
  }
  if (id === "gg-r2a") {
    ctx.agObs.pools = rows.map(({ scopeKey, poolKey, points }) => ({
      instanceKey: scopeKey, poolKey, groupName: poolKey, windowSeconds: 604800,
      history: points.map(p => ({
        checkedAt: p.at, resetAt: p.resetAt, usedPercent: p.usedPercent,
        remainingPercent: p.usedPercent == null ? null : 100 - p.usedPercent,
        state: p.gap === "conflict" ? "conflict" : p.usedPercent == null ? "missing" : "observed",
      })),
      transitions: points.slice(1).map((p, i) => ({
        from: points[i].at, to: p.at,
        kind: p.gap === "gap" || p.usedPercent == null || points[i].usedPercent == null ? "gap" : "flat",
      })),
    }));
  }
  let engine;
  const render = ctx.charts.renderMultiQuotaChart;
  ctx.charts.renderMultiQuotaChart = (host, opts) => (engine = render(host, opts));
  const node = f.render(id);
  const first = f.options().series.findIndex(s => s.provider === rows[0].provider);
  function read(n, offset = 0) {
    engine.setExternalHover(at(n));
    const entry = node.all(".ts-chart-reading")[first + offset];
    assert.ok(frame(node).getAttribute("aria-valuetext").includes(entry.textContent));
    return entry.querySelector(".ts-readout-val").textContent + entry.querySelector(".ts-readout-meta").textContent;
  }
  return { node, read };
}

for (const used of [30, 40]) {
  test(`W4 OpenAI account switch with a shared deadline never spans 70% to ${100 - used}%`, t => {
    const row = quotaLine("openai", [[-40, 30], [-20, used, "gap"]], "secondary");
    const { node, read } = quotaProbe(t, "ov-r2a", [row]);
    assert.deepEqual([read(-40), read(-30), read(-20)], ["70%", "暂无", (100 - used) + "%"]);
    assert.equal(node.all(".ts-bridge-path").length, 0);
    assert.equal(node.querySelector(".quota-history-line").getAttribute("d"), "");
    assert.equal(node.all(".quota-reset-marker").length, 0);
  });
}

for (const id of ["ov-r2a", "an-r2a"]) {
  const claude = (t, gap, used, last = 50) => quotaProbe(t, id, [
    quotaLine("anthropic", [[-40, 50], [-30, used, gap], [-20, last]], "opaque-five", "opaque-school"),
  ]);
  for (const [gap, used, state] of [["conflict", null, "冲突"], ["inactive", 0, "未生效"], ["inactive", null, "未生效"]]) {
    test(`${id} Claude ${gap} with usage ${used} stops matching and changing balances`, t => {
      for (const last of [50, 100]) {
        const { node, read } = claude(t, gap, used, last);
        assert.deepEqual([read(-40), read(-30), read(-20)], ["50%", state, (100 - last) + "%"]);
        assert.equal(node.querySelector(".quota-history-line").getAttribute("d"), "");
        assert.equal(node.all(".ts-bridge-path").length, 0);
      }
    });
  }

  test(`${id} Claude keeps nonzero inactive usage, including an exhausted pool`, t => {
    for (const used of [8, 100]) {
      const { read } = claude(t, "inactive", used);
      assert.equal(read(-30), (100 - used) + "%");
    }
  });

  test(`${id} Claude missing_percent still joins equal balances and bridges changed balances`, t => {
    assert.equal(claude(t, "missing_percent", null).read(-30), "50%");
    const { node, read } = claude(t, "missing_percent", null, 100);
    assert.equal(read(-30), "暂无");
    assert.ok(node.querySelector(".ts-bridge-path"));
  });
}

test("W4 Claude inactive zero keeps the reset marker without claiming a full balance", t => {
  const row = quotaLine("anthropic", [[-40, 42], [-30, 0, "inactive"]]);
  row.points[0].resetAt = stamp(-35);
  row.points[1].reset = true;
  const { node, read } = quotaProbe(t, "ov-r2a", [row]);
  assert.deepEqual([read(-40), read(-30)], ["58%", "未生效 · 重置"]);
  assert.equal(node.all(".quota-reset-marker").length, 1);
});

for (const id of ["ov-r2a", "gg-r2a"]) {
  test(`${id} Google conflict blocks equal balances and dashed bridges`, t => {
    for (const last of [50, 100]) {
      const { node, read } = quotaProbe(t, id, [
        quotaLine("google", [[-40, 50], [-30, null, "conflict"], [-20, last, "gap"]]),
      ]);
      assert.deepEqual([read(-40), read(-30), read(-20)], ["50%", "冲突", (100 - last) + "%"]);
      assert.equal(node.querySelector(".quota-history-line").getAttribute("d"), "");
      assert.equal(node.all(".ts-bridge-path").length, 0);
    }
  });

  test(`${id} Google keeps a returning pool's real zeroes and stops its tail when only another pool reports`, t => {
    const { node, read } = quotaProbe(t, id, [
      quotaLine("google", [[-40, 100], [-20, 100, "gap"]]),
      quotaLine("google", [[-30, 17], [-10, 19, "gap"]], "other"),
    ]);
    assert.deepEqual([read(-40), read(-30), read(-20), read(-10)], ["0%", "暂无", "0%", "暂无"]);
    assert.deepEqual([read(-30, 1), read(-20, 1), read(-10, 1), read(-5, 1)], ["83%", "暂无", "81%", "81%"]);
    assert.equal(node.all(".quota-history-line").length, 2);
    assert.ok(node.all(".quota-history-line").every(path => path.getAttribute("d") === ""));
    assert.equal(node.all(".ts-bridge-path").length, 0);
    assert.equal(node.all(".quota-reset-marker").length, 0);
  });

  test(`${id} Google splits even a flat transition when a check omitted the pool`, t => {
    const { node, read } = quotaProbe(t, id, [
      quotaLine("google", [[-45, 100], [-40, 100], [-30, 100], [-25, 100]]),
      quotaLine("google", [[-35, 17], [-10, null, "missing"]], "other"),
    ]);
    assert.deepEqual([read(-35), read(-30), read(-10)], ["暂无", "0%", "暂无"]);
    const path = node.querySelector(".quota-history-line").getAttribute("d");
    assert.equal(path.match(/M/g)?.length, 2);
    assert.doesNotMatch(path, /H900/);
  });

  test(`${id} Google counts valueless checks and remembers an absence through a valueless return`, t => {
    const { read } = quotaProbe(t, id, [
      quotaLine("google", [[-40, 100], [-25, null, "missing"], [-20, 100, "gap"]]),
      quotaLine("google", [[-30, null, "missing"], [-10, null, "missing"]], "other"),
    ]);
    assert.deepEqual([read(-30), read(-25), read(-20), read(-10)], ["暂无", "暂无", "0%", "暂无"]);
  });

  test(`${id} a missing Google percentage counts as present and another instance cannot retire the pool`, t => {
    const { read } = quotaProbe(t, id, [
      quotaLine("google", [[-40, 100], [-30, null, "missing"], [-20, 100, "gap"]]),
      quotaLine("google", [[-30, 17], [-20, 17]], "other"),
      quotaLine("google", [[-35, 19], [-10, 19, "gap"]], "p", "two"),
    ]);
    assert.deepEqual([read(-35), read(-30), read(-10)], ["0%", "0%", "0%"]);
  });
}

for (const rawHandle of [false, true]) {
  test(`v1 staggered overview flow preserves exact bucket across same-data redraws (${rawHandle ? "real handle" : "wrapped handle"})`, t => {
    const line60 = (provider, asOf, base) => ({
      provider, bucketSeconds: 60, reasons: [],
      buckets: Array.from({ length: 60 }, (_, i) => {
        const from = asOf - (60 - i) * minute;
        return { from: iso(from), to: iso(from + minute), exact: base + i, gap: null };
      }),
    });
    for (const lag of [14993, 29987]) {
      for (const how of ["keys", "mouse"]) {
        const f = fixture(t);
        if (rawHandle) f.ctx.charts = shared;
        const rows = [line60("openai", end - lag, 100), line60("google", end, 300)];
        let node;
        const paint = () => {
          f.ctx.rangeState.flowHeader = { ...fence, asOf: iso(end) };
          f.ctx.rangeState.flowData = rows;
          node = f.render("ov-r2b");
        };
        paint();
        if (how === "keys") {
          frame(node).focus();
          fire(frame(node), "keydown", { key: "Home" });
        }
        let moved = 0;
        for (let k = 1; k < 58; k++) {
          if (how === "keys") {
            fire(frame(node), "keydown", { key: "ArrowRight" });
          } else {
            fire(frame(node), "pointermove", { pointerType: "mouse", clientX: 10 + 600 * (k + .3) / 60 });
          }
          const before = frame(node).getAttribute("aria-valuetext");
          paint();
          const after = frame(node).getAttribute("aria-valuetext");
          if (before !== after) moved++;
        }
        assert.equal(moved, 0, `lag=${lag} how=${how} rawHandle=${rawHandle}`);
      }
    }
  });
}

test("v1 wrapped-handle redraw keeps true flow holes as 暂无 without snapping to adjacent real buckets", t => {
  // 1h hole: bucket 2 starts at +20ms with exact=999; hovering inside the hole at 2m - 1ms must stay 暂无 (x1=30.00).
  {
    const f = fixture(t);
    const startMs = end - 60 * minute;
    const buckets = [];
    for (let i = 0; i < 59; i++) {
      if (i === 1) continue;
      const from = startMs + i * minute + 20;
      buckets.push({ from: iso(from), to: iso(from + minute), exact: i === 2 ? 999 : 100 + i, gap: null });
    }
    const rows = [{ provider: "openai", bucketSeconds: 60, reasons: [], buckets }];
    let node;
    const paint = () => {
      f.ctx.rangeState.flowHeader = { ...fence, asOf: iso(end) };
      f.ctx.rangeState.flowData = rows;
      node = f.render("ov-r2b");
    };
    paint();
    fire(frame(node), "pointermove", { pointerType: "mouse", clientX: 10 + 600 * ((2 * minute - 1) / (60 * minute)) });
    assert.match(frame(node).getAttribute("aria-valuetext"), /OpenAI 暂无/);
    assert.equal(frame(node).querySelector(".hover-crosshair.visible")?.getAttribute("x1"), "30.00");
    paint();
    assert.match(frame(node).getAttribute("aria-valuetext"), /OpenAI 暂无/);
    assert.doesNotMatch(frame(node).getAttribute("aria-valuetext"), /OpenAI 999/);
    assert.equal(frame(node).querySelector(".hover-crosshair.visible")?.getAttribute("x1"), "30.00");
  }

  // 24h hole: bucket 11 starts at +400ms with exact=888; hovering inside hole at 11*15m must stay 暂无 across redraw.
  {
    const f = fixture(t);
    const span = 24 * 60 * minute;
    const startMs = end - span;
    const bMs = 15 * minute;
    const buckets = [];
    for (let i = 0; i < 95; i++) {
      if (i === 10) continue;
      const from = startMs + i * bMs + 400;
      buckets.push({ from: iso(from), to: iso(from + bMs), exact: i === 11 ? 888 : 100 + i, gap: null });
    }
    const rows = [{ provider: "openai", bucketSeconds: 900, reasons: [], buckets }];
    let node;
    const paint = () => {
      f.ctx.rangeState.flowKey = "24h";
      f.ctx.rangeState.flowHeader = { ...fence, asOf: iso(end) };
      f.ctx.rangeState.flowData = rows;
      node = f.render("ov-r2b");
    };
    paint();
    fire(frame(node), "pointermove", { pointerType: "mouse", clientX: 10 + 600 * ((11 * bMs) / span) });
    assert.match(frame(node).getAttribute("aria-valuetext"), /OpenAI 暂无/);
    paint();
    assert.match(frame(node).getAttribute("aria-valuetext"), /OpenAI 暂无/);
    assert.doesNotMatch(frame(node).getAttribute("aria-valuetext"), /OpenAI 888/);
  }
});

test("v1 wrapped-handle redraw preserves 10 ms micro-staggered overview buckets and 1 ms BN-12 quota gaps", t => {
  const line = (provider, asOf, count, base) => ({
    provider, bucketSeconds: 60, reasons: [],
    buckets: Array.from({ length: count }, (_, i) => {
      const from = asOf - (count - i) * minute;
      return { from: iso(from), to: iso(from + minute), exact: base + i, gap: null };
    }),
  });
  for (const [label, rows] of [
    ["oa-lag-59990-gg-0", [line("openai", end - 59990, 59, 100), line("google", end, 60, 300)]],
    ["oa-lag-5-gg-lag-15", [line("openai", end - 5, 60, 100), line("google", end - 15, 60, 300)]],
    ["oa-lag-15-gg-lag-5", [line("openai", end - 15, 60, 100), line("google", end - 5, 60, 300)]],
  ]) {
    const f = fixture(t);
    let node;
    const paint = () => {
      f.ctx.rangeState.flowHeader = { ...fence, asOf: iso(end) };
      f.ctx.rangeState.flowData = rows;
      node = f.render("ov-r2b");
    };
    paint();
    frame(node).focus();
    fire(frame(node), "keydown", { key: "Home" });
    let moved = 0;
    for (let k = 0; k < 58; k++) {
      if (k > 0) fire(frame(node), "keydown", { key: "ArrowRight" });
      const before = frame(node).getAttribute("aria-valuetext");
      paint();
      const after = frame(node).getAttribute("aria-valuetext");
      if (before !== after) moved++;
    }
    assert.equal(moved, 0, label);
  }

  for (const days of [1, 30]) {
    const f = fixture(t);
    const t0 = end - 120 * minute;
    const rows = [
      { provider: "openai", scopeKey: "o1", poolKey: "primary",
        points: [{ at: iso(t0), usedPercent: 20, gap: null }, { at: iso(t0 + 30 * minute), usedPercent: 35, gap: "gap" }] },
      { provider: "google", scopeKey: "g1", poolKey: "primary",
        points: [{ at: iso(t0 - 10 * minute), usedPercent: 50, gap: null }, { at: iso(t0 + 2), usedPercent: 55, gap: null }] },
    ];
    let node;
    const paint = () => {
      f.ctx.rangeState.quotaDays = days;
      f.ctx.rangeState.quotaHeader = { ...fence, asOf: iso(end) };
      f.ctx.rangeState.quotaData = rows;
      node = f.render("ov-r2a");
    };
    paint();
    frame(node).focus();
    fire(frame(node), "keydown", { key: "Home" });
    for (let i = 0; i < 6; i++) {
      if (i > 0) fire(frame(node), "keydown", { key: "ArrowRight" });
      const before = frame(node).getAttribute("aria-valuetext");
      paint();
      const after = frame(node).getAttribute("aria-valuetext");
      assert.equal(after, before, `days=${days} step=${i}`);
    }
  }
});
