import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import { test } from "node:test";
import * as charts from "../../src/TokenScope.App/wwwroot/shared-charts-ui.js";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import { drawnFrom, quotaOf, withFigures } from "./quota-list.mjs";
import { bootstrap, wirePacket } from "./supplier-store.spec.mjs";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { parseVariantConfig, readVariantData } from "../../src/TokenScope.App/wwwroot/variant-loader.js";
import { slots as v4 } from "../../src/TokenScope.App/wwwroot/variants/v4/index.js";
import {
  renderQuotaHistoryChart, renderTokenFlowChart,
} from "../../src/TokenScope.App/wwwroot/variants/v4/charts-wiring.js";

const variant = new URL("../../src/TokenScope.App/wwwroot/variants/v4/", import.meta.url);
const end = Date.parse("2026-12-13T21:00:00Z");
const minute = 60000, hour = 60 * minute, day = 24 * hour;
const at = offset => new Date(end + offset * minute).toISOString();
const header = { asOf: at(0) };

// Exercise the shared chart DOM and actual EventTarget listeners, not a second chart.
class Element extends EventTarget {
  attrs = new Map();
  dataset = {};
  children = [];
  style = {};
  clientWidth = 600;
  text = "";
  open = false;

  constructor(doc, tag) {
    super();
    this.ownerDocument = doc;
    this.tagName = tag;
  }
  classList = {
    contains: name => this.className.split(/\s+/).includes(name),
    toggle: (name, enabled = !this.classList.contains(name)) => {
      const names = new Set(this.className.split(/\s+/).filter(Boolean));
      enabled ? names.add(name) : names.delete(name);
      this.className = [...names].join(" ");
      return enabled;
    },
    add: name => this.classList.toggle(name, true),
    remove: name => this.classList.toggle(name, false),
  };
  get className() { return this.getAttribute("class") ?? ""; }
  set className(value) { this.setAttribute("class", value); }
  get id() { return this.getAttribute("id") ?? ""; }
  set id(value) { this.setAttribute("id", value); }
  get hidden() { return this.getAttribute("hidden") !== null; }
  set hidden(value) { value ? this.setAttribute("hidden", "") : this.removeAttribute("hidden"); }
  get firstElementChild() { return this.children[0] ?? null; }
  get previousElementSibling() {
    return this.parent?.children[this.parent.children.indexOf(this) - 1] ?? null;
  }
  get textContent() { return this.text + this.children.map(child => child.textContent).join(""); }
  set textContent(value) { this.replaceChildren(); this.text = String(value); }
  getAttribute(key) {
    if (key.startsWith("data-")) {
      return this.dataset[key.slice(5).replace(/-([a-z])/g, (_, letter) => letter.toUpperCase())] ?? this.attrs.get(key) ?? null;
    }
    return this.attrs.get(key) ?? null;
  }
  setAttribute(key, value) {
    if (key.startsWith("data-")) this.dataset[key.slice(5).replace(/-([a-z])/g, (_, letter) => letter.toUpperCase())] = String(value);
    else this.attrs.set(key, String(value));
  }
  removeAttribute(key) {
    if (key.startsWith("data-")) delete this.dataset[key.slice(5).replace(/-([a-z])/g, (_, letter) => letter.toUpperCase())];
    else this.attrs.delete(key);
  }
  toggleAttribute(key, enabled) { enabled ? this.setAttribute(key, "") : this.removeAttribute(key); }
  showPopover() { this.open = true; }
  hidePopover() { this.open = false; }
  contains(node) { return node === this || this.children.some(child => child.contains(node)); }
  append(...nodes) {
    for (const node of nodes) {
      node.remove();
      this.children.push(node);
      node.parent = this;
    }
  }
  remove() {
    if (this.parent) this.parent.children.splice(this.parent.children.indexOf(this), 1);
    if (this.contains(this.ownerDocument.activeElement)) this.ownerDocument.activeElement = this.ownerDocument.body;
    this.parent = null;
  }
  replaceChildren(...nodes) {
    for (const child of [...this.children]) child.remove();
    this.text = "";
    this.append(...nodes);
  }
  matches(selector) {
    if (selector === ":popover-open") return this.open;
    return selector.split(",").some(branch => {
      const tokens = branch.trim().match(/\[[^\]]+\]|[.#]?[\w-]+|\*/g) ?? [];
      return tokens.every(token => {
        if (token === "*") return true;
        if (token.startsWith(".")) return this.classList.contains(token.slice(1));
        if (token.startsWith("#")) return this.id === token.slice(1);
        if (!token.startsWith("[")) return this.tagName === token;
        const [key, value] = token.slice(1, -1).split("=");
        const actual = this.getAttribute(key);
        return value === undefined ? actual !== null : actual === value.replace(/^["']|["']$/g, "");
      });
    });
  }
  closest(selector) { return this.matches(selector) ? this : this.parent?.closest(selector) ?? null; }
  querySelectorAll(selector) {
    return this.children.flatMap(child => [
      ...(child.matches(selector) ? [child] : []), ...child.querySelectorAll(selector),
    ]);
  }
  querySelector(selector) { return this.querySelectorAll(selector)[0] ?? null; }
  getBoundingClientRect() { return { width: this.clientWidth, left: 10, right: 10 + this.clientWidth, top: 0, bottom: 260, height: 260 }; }
  set innerHTML(markup) {
    // This fixture only needs the static tags and quoted attributes emitted by the shared card templates.
    const parsed = this.ownerDocument.createElement("fragment"), stack = [parsed];
    for (const [token, end, tag, attrs] of markup.matchAll(/<(\/?)([\w-]+)((?:[^>"']|"[^"]*"|'[^']*')*)>|[^<]+/g)) {
      if (!tag) {
        stack.at(-1).append(Object.assign(this.ownerDocument.createElement("text-node"), { text: token }));
      } else if (end) {
        stack.pop();
      } else {
        const node = this.ownerDocument.createElement(tag);
        for (const [, key, double, single, plain] of attrs.matchAll(/([^\s/=]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+)))?/g)) {
          node.setAttribute(key, double ?? single ?? plain ?? "");
        }
        stack.at(-1).append(node);
        if (!/\/$/.test(attrs) && !["br", "hr", "input", "img"].includes(tag)) stack.push(node);
      }
    }
    this.replaceChildren(...parsed.children);
  }
  focus(opts) {
    const prev = this.ownerDocument.activeElement;
    if (prev === this) return;
    prev?.dispatchEvent(new Event("blur"));
    this.ownerDocument.activeElement = this;
    this.focusOptions = opts;
    this.dispatchEvent(new Event("focus"));
  }
}

function fire(el, type, props = {}) {
  assert.ok(el, "interactive target is mounted");
  const event = new Event(type, { cancelable: true });
  for (const [key, value] of Object.entries(props)) Object.defineProperty(event, key, { value });
  el.dispatchEvent(event);
  return event;
}

function fixtures(t) {
  const doc = Object.assign(new EventTarget(), {
    createElement: tag => new Element(doc, tag), createElementNS: (_ns, tag) => new Element(doc, tag),
    defaultView: Object.assign(new EventTarget(), { innerWidth: 1024, innerHeight: 768 }),
    getElementById: id => doc.body.querySelector("#" + id),
  });
  doc.activeElement = doc.body = doc.createElement("body");
  const school = {
    slot: "school", scopeKey: "opaque-school", state: "ready", historyTruncated: true,
    history: [
      ...[-120, -31, -30, -29, -28, -2].map((offset, i) => ({
        poolKey: "five", scope: "five_hour", source: "desktop", observedAt: at(offset),
        usedPercent: [4, 5, 6, null, 100, 14][i], state: offset === -29 ? "missing_percent" : "observed",
      })),
      ...["weekly_all", "weekly_opus"].flatMap(scope => [-31, -30, -29].map(offset => ({
        poolKey: scope, scope, source: "desktop", observedAt: at(offset), state: "observed", usedPercent: 30,
      }))),
    ],
    flow: [],
  };
  const personal = { slot: "personal", scopeKey: "opaque-personal", state: "ready", history: [], flow: [] };
  const quotaPoints = [-120, -31, -30, -29, -28, -2].map((offset, i) => ({
    at: at(offset), usedPercent: [2, 8, 9, null, 100, 3][i], gap: offset === -2 ? "reset" : null,
  }));
  const bucket = (offset, exact, gap = null) => ({ from: at(offset), to: at(offset + 1), exact, gap });
  const flowPoints = [bucket(-30, 0), bucket(-29, null, "no_coverage"), bucket(-28, 55), bucket(-2, 89)];
  school.flow = flowPoints;
  const openaiQuota = { provider: "openai", scopeKey: "opaque-openai", poolKey: "primary", points: quotaPoints };
  const googleQuota = { provider: "google", scopeKey: "opaque-google", poolKey: "gg-pool", points: quotaPoints };
  const openaiFlow = { provider: "openai", bucketSeconds: 60,
    buckets: flowPoints.map(p => ({ ...p, openaiEstimatedDelta: 4 })) };
  const googleFlow = { provider: "google", bucketSeconds: 60, buckets: flowPoints };
  const bus = charts.createSyncCrosshairBus();
  const subscribe = bus.subscribe;
  let listeners = 0;
  bus.subscribe = fn => {
    ++listeners;
    const off = subscribe(fn);
    return () => { if (off()) --listeners; };
  };
  const calls = [];
  const render = (kind, fn) => (el, options) => {
    calls.push({ kind, el, ...options });
    return fn(el, options);
  };
  const requests = [];
  const ctx = {
    tz: "UTC", slotVariants: parseVariantConfig("?variant=v4").slotVariants,
    syncBus: bus, charts: {
      renderMultiQuotaChart: render("quota", charts.renderMultiQuotaChart),
      renderMultiTokenFlowChart: render("flow", charts.renderMultiTokenFlowChart),
    },
    panel: { header, history: [openaiQuota, googleQuota], flow: [openaiFlow], googleMeta: new Map() },
    schemeB: { header, activeAccount: "school", accounts: [school, personal] },
    agObs: { header, overviewHeader: header, instances: [{ instanceKey: "opaque-google", pools: [] }], pools: [], flow: [googleFlow] },
    rangeState: {
      quotaDays: 1, quotaHeader: header, quotaData: [openaiQuota], quotaLoading: false,
      flowKey: "1h", flowHeader: header, flowData: [openaiFlow], flowLoading: false,
    },
    filterState: { quotaProvider: "all", flowProvider: "all" },
    setFilter(kind, value) { requests.push([kind, value]); ctx.filterState[kind + "Provider"] = value; },
    setQuotaRange(days) { requests.push(["quota", days]); ctx.rangeState.quotaLoading = true; },
    setFlowRange(key, range, seconds) { requests.push(["flow", key, range, seconds]); ctx.rangeState.flowLoading = true; },
  };
  withFigures(ctx);
  const mounts = [];
  t.after(() => mounts.forEach(handle => handle.dispose()));
  function pair(prefix, hide = false) {
    const parent = doc.createElement("section");
    doc.body.append(parent);
    if (hide) parent.setAttribute("hidden", "");
    const slots = ["a", "b"].map(suffix => {
      const slot = doc.createElement("section");
      slot.id = prefix + "-r2" + suffix;
      slot.setAttribute("aria-labelledby", slot.id + "-h");
      slot.setAttribute("aria-busy", "true");
      const oldPlot = doc.createElement("div");
      oldPlot.className = "glance-plot";
      slot.append(oldPlot);
      parent.append(slot);
      return slot;
    });
    const mount = index => {
      const renderer = [renderQuotaHistoryChart, renderTokenFlowChart][index];
      const handle = renderer(slots[index], ctx);
      mounts.push(handle);
      return handle;
    };
    return { parent, slots, mount, handles: [mount(0), mount(1)] };
  }
  return { doc, bus, subscribe, ctx, calls, requests, pair, count: () => listeners };
}

const badge = slot => slot.querySelector(".v4-sync");
const state = slot => badge(slot).dataset.state;
const frame = slot => slot.querySelector(".ts-chart-frame");
const cross = slot => slot.querySelector(".hover-crosshair");
const visible = slot => cross(slot).classList.contains("visible");
const reading = slot => slot.querySelector(".plot-readout");
const rangeButton = (slot, key) => slot.querySelector('button[data-range="' + key + '"]');

test("all six chart slots mount the frozen shared-engine anchors and only paired Overview slots show a badge", t => {
  const { ctx, calls, pair } = fixtures(t);
  const all = ["ov", "an", "gg"].flatMap(prefix => pair(prefix).slots);
  assert.deepEqual(calls.map(call => call.syncSourceId), ["ov-quota", "ov-flow", "an-quota", "an-flow", "gg-quota", "gg-flow"]);
  assert.deepEqual(calls.map(call => call.chartId), all.map(slot => "v4-" + slot.id));
  for (const [i, slot] of all.entries()) {
    const [head, plot, context, legend] = slot.children;
    const [heading, sync] = head.children;
    const [caption, dock] = context.children;
    assert.equal(slot.children.length, 4);
    assert.ok(slot.classList.contains("v4-chart"));
    assert.equal(head.className, "card-head");
    assert.equal(heading.tagName, "h2");
    assert.equal(heading.id, slot.getAttribute("aria-labelledby"));
    assert.equal(sync, badge(slot));
    assert.equal(sync.getAttribute("role"), null);
    assert.equal(sync.getAttribute("aria-live"), null);
    assert.equal(state(slot), "idle");
    assert.equal(plot.className, "v4-plot");
    assert.equal(plot.getAttribute("tabindex"), null);
    assert.equal(context.className, "chart-context v4-readout");
    assert.equal(caption.tagName, "p");
    assert.equal(caption.className, "glance-caption");
    assert.equal(dock.previousElementSibling, caption);
    assert.equal(dock.id, slot.id + "-readout");
    assert.equal(dock.hidden, true);
    assert.equal(legend.className, "chart-legend v4-legend");
    const call = calls[i];
    assert.equal(call.el, plot);
    assert.equal(call.syncBus, ctx.syncBus);
    assert.equal(call.timezone, ctx.tz);
    assert.equal(call.readoutEl, dock);
    assert.equal(call.legendEl, legend);
    assert.equal(slot.querySelectorAll("[title], title, details, .glance-plot, .glance-body, .glance-periods, .glance-period, .glance-band").length, 0);
    if (i >= 2) {
      assert.equal(slot.getAttribute("aria-busy"), null);
      assert.equal(slot.querySelectorAll("button").length, 0);
    }
  }

  const mixed = fixtures(t);
  mixed.ctx.slotVariants = parseVariantConfig("?variant=v1&mix=hero:v4,flow:v4").slotVariants;
  const [quota, flow] = mixed.pair("ov").slots;
  assert.equal(badge(quota), null);
  assert.equal(badge(flow), null);
  assert.ok(mixed.pair("gg").slots.every(slot => badge(slot)));
});

for (const prefix of ["ov", "an", "gg"]) {
  test(prefix + " charts link real timestamp, not x-position, for pointer, click, touch and keyboard", t => {
    const { doc, pair, bus, subscribe } = fixtures(t);
    const [quota, flow] = pair(prefix).slots;
    const events = [];
    t.after(subscribe(event => events.push(event)));
    fire(frame(quota), "pointermove", { clientX: 10 + 600 * 47 / 48 });
    assert.deepEqual(events, [{ sourceId: prefix + "-quota", atMs: end - 30 * minute }]);
    assert.equal(cross(quota).getAttribute("x1"), "881.25");
    assert.equal(cross(flow).getAttribute("x1"), "450.00");
    assert.equal(visible(quota), true);
    assert.equal(visible(flow), true);
    assert.equal(state(quota), "active");
    assert.equal(state(flow), "active");
    assert.match(reading(quota).textContent, /20:30/);
    assert.match(reading(flow).textContent, /20:30.* 0/);
    assert.ok(reading(flow).previousElementSibling.classList.contains("ts-reading-active"));

    fire(frame(quota), "pointerleave");
    assert.equal(state(flow), "idle");
    assert.equal(reading(flow).hidden, true);
    assert.equal(visible(flow), false);
    assert.equal(fire(frame(quota), "keydown", { key: "Home" }).defaultPrevented, true);
    assert.equal(events.at(-1).atMs, end - 2 * hour);
    assert.equal(state(flow), "outside");
    assert.equal(state(quota), "active");
    assert.equal(visible(flow), false);
    assert.equal(reading(flow).hidden, true);

    fire(frame(flow), "click", { clientX: 310 });
    assert.deepEqual(events.at(-1), { sourceId: prefix + "-flow", atMs: end - 30 * minute });
    bus.clear(prefix + "-quota");
    assert.equal(state(quota), "active", "a stale clear does not override the newer source");
    assert.equal(visible(quota), true);
    fire(frame(flow), "pointerup", { pointerType: "touch", clientX: 320 });
    assert.equal(events.at(-1).atMs, end - 29 * minute);
    assert.match(reading(flow).textContent, /暂无/);
    assert.equal(flow.querySelectorAll(".point-marker").filter(node => !node.hidden).length, 0);
    fire(frame(flow), "keydown", { key: "Escape" });
    assert.equal(state(quota), "idle");
    assert.equal(state(flow), "idle");
    assert.equal(visible(quota), false);
    frame(flow).focus();
    assert.equal(doc.activeElement, frame(flow));
    assert.equal(events.at(-1).sourceId, prefix + "-flow");
    fire(frame(flow), "keydown", { key: "Home" });
    assert.equal(cross(quota).getAttribute("x1"), "881.25");
    fire(frame(flow), "blur");
    assert.equal(state(quota), "idle");
    assert.equal(visible(quota), false);
  });
}

test("hidden slots do not render or subscribe; switching and disposal release both engine and badge", t => {
  const { pair, count, bus, calls } = fixtures(t);
  const active = pair("ov");
  const next = pair("an", true);
  const inactive = pair("gg", true);
  assert.equal(calls.length, 2);
  assert.equal(count(), 4);
  for (const handle of next.handles) handle.activate();
  assert.equal(calls.length, 2);
  for (const slot of next.slots) assert.equal(frame(slot), null);
  bus.emit("ov-quota", end - 30 * minute);
  for (const slot of [...next.slots, ...inactive.slots]) assert.equal(state(slot), "idle");

  active.parent.setAttribute("hidden", "");
  next.parent.removeAttribute("hidden");
  for (const handle of active.handles) handle.deactivate();
  for (const handle of next.handles) {
    handle.activate();
    handle.activate();
  }
  assert.equal(calls.length, 4);
  assert.equal(count(), 4);
  const [quota, flow] = next.slots;
  fire(frame(quota), "keydown", { key: "End" });
  assert.equal(state(flow), "active");

  const original = frame(flow);
  next.handles[1].dispose();
  next.handles[1].dispose();
  next.handles[1].activate();
  assert.equal(count(), 2);
  assert.equal(state(flow), "idle");
  assert.equal(frame(flow), null);
  assert.equal(fire(original, "keydown", { key: "Home" }).defaultPrevented, false);
  bus.emit("an-quota", end - 30 * minute);
  assert.equal(state(flow), "idle");
  next.handles[0].dispose();
  assert.equal(count(), 0);
});

test("quota gap and zero remain distinct; 5h, weekly, and dedicated pool strokes use the frozen dash codes", t => {
  const { ctx, calls, pair } = fixtures(t);
  const { slots: [quota], handles } = pair("an");
  const [solid, weekly, dedicated] = calls[0].series;
  assert.equal(Object.hasOwn(solid, "dash"), false);
  assert.equal(weekly.dash, "10 3 2 3");
  assert.equal(dedicated.dash, "2 4");
  assert.deepEqual(quota.querySelectorAll(".line-path").map(path => path.style.strokeDasharray), [undefined, "10 3 2 3", "2 4"]);
  assert.match(solid.label, /Anthropic · 机构 · 5 小时额度/);
  assert.match(weekly.label, /7 天额度/);
  assert.match(dedicated.label, /Opus 7 天额度/);
  assert.match(quota.querySelector(".glance-caption").textContent, /历史截断 · 最新 2,000 条/);
  assert.deepEqual(solid.points.find(p => p.at === at(-29)), { at: at(-29), remainingPercent: null, isGap: true });
  assert.deepEqual(solid.points.find(p => p.at === at(-28)), { at: at(-28), remainingPercent: 0 });

  handles[0].deactivate();
  ctx.schemeB.activeAccount = "personal";
  handles[0].activate();
  assert.equal(calls.at(-1).series[0].points.length, 0);
  assert.doesNotMatch(quota.textContent, /机构/);
});

for (const [prefix, provider, poolKey] of [["ov", "openai", "primary"], ["gg", "google", "gg-pool"]]) {
  test(prefix + " quota history shows a reset reported across a gap, keeps real zeros and hands on when each round ends", t => {
    const draw = points => {
      const { ctx, calls, pair } = fixtures(t);
      const row = { provider, scopeKey: "opaque-" + provider, poolKey, points };
      ctx.rangeState.quotaData = ctx.panel.history = [row];
      const { slots: [quota] } = pair(prefix);
      return { points: calls[0].series[0].points, markers: quota.querySelectorAll(".quota-reset-marker").length,
        legend: quota.querySelector(".v4-legend").textContent };
    };
    const hole = offset => ({ at: at(offset), remainingPercent: null, isGap: true });
    const ends = end - 210 * minute, next = end + 90 * minute;

    const told = draw([
      { at: at(-300), usedPercent: 100, resetAt: at(-210), gap: null, reset: false },
      { at: at(-200), usedPercent: 0, resetAt: at(90), gap: "gap", reset: true },
      { at: at(-150), usedPercent: 20, resetAt: at(90), gap: "gap", reset: false },
      { at: at(-100), usedPercent: 100, resetAt: at(90), gap: "reset", reset: false },
      { at: at(-50), usedPercent: null, resetAt: null, gap: "missing", reset: false },
      { at: at(-20), usedPercent: null, resetAt: null, gap: "missing", reset: true },
    ]);
    assert.deepEqual(told.points, [
      { at: at(-300), remainingPercent: 0, resetAt: ends },
      hole(-200), { at: at(-200), remainingPercent: 100, isReset: true, resetAt: next },
      ...(provider === "openai" ? [{ at: at(-150), remainingPercent: 80, resetAt: next, breakBefore: true }]
        : [hole(-150), { at: at(-150), remainingPercent: 80, resetAt: next }]),
      hole(-100), { at: at(-100), remainingPercent: 0, resetAt: next },
      hole(-50), { ...hole(-20), isReset: true },
    ]);
    assert.equal(told.markers, 2, "only the resets that the service reports, also one without a percentage");
    assert.match(told.legend, /额度重置/);

    // Packets from before the field: the tag is all there is. What it said for Google and Claude is the next test.
    if (provider === "google") return;
    const tagged = draw([
      { at: at(-300), usedPercent: 100, gap: null },
      { at: at(-200), usedPercent: 0, gap: "reset" },
      { at: at(-150), usedPercent: 20, gap: "gap" },
      { at: at(-100), usedPercent: 100, resetAt: null, gap: "reset_changed" },
      { at: at(-50), usedPercent: null, gap: "reset" },
    ]);
    assert.deepEqual(tagged.points, [
      { at: at(-300), remainingPercent: 0 },
      { at: at(-200), remainingPercent: 100, isReset: true },
      { at: at(-150), remainingPercent: 80, breakBefore: true },
      { at: at(-100), remainingPercent: 0, breakBefore: true },
      hole(-50),
    ]);
    assert.equal(tagged.markers, 1);
  });
}

test("OpenAI local history splits at reported and old tagged resets without claiming account resets", t => {
  const { ctx, calls, pair } = fixtures(t);
  const local = { provider: "openai", scopeKey: "legacy", poolKey: "primary", points: [
    { at: at(-200), usedPercent: 20, gap: "reset", reset: true }, { at: at(-190), usedPercent: 100 },
    { at: at(-180), usedPercent: 0, reset: true, resetAt: at(90) }, { at: at(-170), usedPercent: 10 },
    { at: at(-160), usedPercent: 10, gap: "reset" }, { at: at(-150), usedPercent: 30 },
    { at: at(-140), usedPercent: 40, gap: "gap" }, { at: at(-130), usedPercent: 45 },
    { at: at(-120), usedPercent: 50, breakBefore: true }, { at: at(-110), usedPercent: 60 },
  ] };
  ctx.rangeState.quotaData = [local, { provider: "openai", scopeKey: "verified", poolKey: "primary", points: [
    { at: at(-190), usedPercent: 80 }, { at: at(-180), usedPercent: 0, reset: true },
    { at: at(-60), usedPercent: 5, gap: "reset" },
  ] }];
  const { slots: [quota] } = pair("ov");
  const [observed, verified] = calls[0].series;
  assert.deepEqual(observed.points.filter(p => p.isReset).map(p => p.at), []);
  assert.match(quota.querySelector(".v4-legend").textContent, /OpenAI · 本机记录（账户未核实） · 5 小时额度/);
  assert.equal(observed.localObservations, true);
  const readings = observed.points.filter(p => !p.isGap);
  assert.deepEqual(readings.map(p => [p.at, p.remainingPercent]), local.points.map(p => [p.at, 100 - p.usedPercent]));
  assert.equal(readings[2].resetAt, end + 90 * minute);
  assert.equal(quota.querySelector('[data-source="local"]').getAttribute("d").match(/M/g).length, 5);
  assert.equal(quota.querySelectorAll(".ts-bridge-path").length, 0);
  assert.equal(verified.label, "OpenAI · 5 小时额度");
  assert.deepEqual(verified.points.filter(p => p.isReset).map(p => p.at), [at(-180), at(-60)]);
  assert.deepEqual(quota.querySelectorAll(".quota-reset-marker").map(m => m.getAttribute("aria-label")),
    Array(2).fill(verified.label + " · 重置"));
});

test("the reset tag of an old packet counts only where it meant a reset, and one round counts once", t => {
  const { ctx, calls, pair } = fixtures(t);
  // Minutes, used, end of the round, tag. The last column: whether that reading is the first after a reset.
  const rows = [
    ["google", "an unused pool moves its reset time on with every reading", [
      [-300, 40, -210, null], [-200, 0, 100, "reset", true], [-190, 0, 110, "reset"], [-180, 0, 120, "reset"], [-60, 10, 120, null]]],
    ["google", "the round before is not in the packet", [[-100, 0, 200, "reset"], [-90, 0, 210, "reset"]]],
    ["google", "the end of a round is read once more, then the next one begins", [
      [-100, 50, -90, null], [-85, 0, -90, "reset", true], [-84, 0, -90, null], [-80, 0, 220, "reset"]]],
    ["google", "only an old end is known", [[-85, 50, -90, null], [-80, 0, 220, "reset", true]]],
    ["google", "nothing was read when the round ended", [
      [-100, 50, -90, null], [-88, null, null, "missing"], [-80, 0, 220, "reset", true]]],
    ["google", "a gap is no reset, also past the end: a new packet leaves a false out", [[-100, 50, -90, null], [-80, 50, 220, "gap"]]],
    ["anthropic", "a few seconds of difference, no reset time, the end, a round filled up before its end", [
      [-300, 40, -210, null], [-290, 41, -209.95, "reset"], [-280, 42, null, "reset"], [-200, 1, 90, "reset", true],
      [-100, 0, 200, "reset", true]]],
    ["anthropic", "no deadlines at all: nothing speaks against the tag", [[-100, 50, null, null], [-80, 0, null, "reset", true]]],
    ["openai", "confirmed resets", [[-300, 40, 100, null], [-290, 0, 100, "reset", true], [-100, 0, null, "reset", true]]],
  ];
  ctx.rangeState.quotaData = rows.map(([provider, , points], i) => ({ provider, scopeKey: "s" + i, poolKey: "p", points:
    points.map(([offset, usedPercent, ends, gap]) => ({ at: at(offset), usedPercent, resetAt: ends === null ? null : at(ends), gap })) }));
  pair("ov");
  for (const [i, [provider, what, points]] of rows.entries()) {
    const drawn = calls[0].series[i].points;
    assert.deepEqual(drawn.filter(p => p.isReset).map(p => p.at), points.filter(p => p[4]).map(p => at(p[0])), provider + ": " + what);
    assert.deepEqual(drawn.filter(p => !p.isGap).map(p => [p.at, p.remainingPercent]),
      points.filter(p => p[1] !== null).map(p => [at(p[0]), 100 - p[1]]), provider + " keeps every reading: " + what);
    for (const [offset, , , gap, reset] of points) {
      if (!gap || reset) continue;
      const here = drawn.filter(p => p.at === at(offset));
      if (provider === "anthropic" && gap === "reset") {
        assert.ok(here.every(p => !p.isGap && !p.breakBefore), "clock correction stays on the same line");
      } else assert.ok(here.some(p => p.isGap || p.breakBefore), provider + " breaks the line: " + what);
    }
  }
});

test("an OpenAI pool is named and dashed by the length of its window, by its key only where a packet has no length", t => {
  const weekly = ["OpenAI · 7 天额度", "10 3 2 3"], short = ["OpenAI · 5 小时额度", undefined];
  const main = ["OpenAI · 主额度池", undefined], other = ["OpenAI · 副额度池", undefined];
  const cases = [
    ["primary", { windowSeconds: 604800 }, weekly], ["primary", { windowSeconds: 18000 }, short],
    ["secondary", { windowSeconds: 604800 }, weekly], ["secondary", { windowSeconds: 18000 }, short],
    ["primary", { windowSeconds: null }, main], ["secondary", { windowSeconds: null }, other],
    ["primary", { windowSeconds: 86400 }, main], ["tertiary", { windowSeconds: null }, ["OpenAI · 额度池未标明", undefined]],
    ["primary", undefined, short], ["secondary", undefined, weekly], ["primary", null, short], ["secondary", {}, weekly],
  ];
  for (const [poolKey, pool, [label, dash]] of cases) {
    const { ctx, calls, pair } = fixtures(t);
    Object.assign(ctx.rangeState.quotaData[0], { poolKey, pool });
    const { slots: [quota] } = pair("ov");
    const [line] = calls[0].series;
    assert.deepEqual([line.label, line.dash, quota.querySelector(".line-path").style.strokeDasharray], [label, dash, dash],
      poolKey + " " + JSON.stringify(pool));
  }
});

test("native Claude and Google readings hand on when their round ends, in milliseconds", t => {
  const { ctx, calls, pair } = fixtures(t);
  const hole = offset => ({ at: at(offset), remainingPercent: null, isGap: true });
  const [school] = ctx.schemeB.accounts;
  school.history = [[-300, 100, -210], [-200, 0, 90], [-150, null, 90, "missing_percent"], [-100, 20, 90], [-50, 30, null], [-40, 40]]
    .map(([offset, usedPercent, ends, state = "observed"]) => ({ poolKey: "five", scope: "five_hour", source: "desktop",
      observedAt: at(offset), usedPercent, state, ...(ends === undefined ? {} : { resetAt: ends && at(ends) }) }));
  const next = end + 90 * minute;
  pair("an");
  assert.deepEqual(calls[0].series[0].points, [
    { at: at(-300), remainingPercent: 0, resetAt: end - 210 * minute },
    { at: at(-200), remainingPercent: 100, resetAt: next, breakBefore: true },
    { ...hole(-150), resetAt: next },
    { at: at(-100), remainingPercent: 80, resetAt: next },
    { at: at(-50), remainingPercent: 70 }, { at: at(-40), remainingPercent: 60, resetAt: next },
  ]);

  ctx.panel.history = [];
  ctx.agObs.pools = [{
    instanceKey: "opaque-google", poolKey: "native-only", groupName: "原生组", windowSeconds: 18000,
    history: [[-30, 0, 90, "observed"], [-20, null, 90, "missing"], [-10, 100, null, "no_reset"], [-5, 90, 290, "observed"]]
      .map(([offset, remainingPercent, ends, state]) => ({ checkedAt: at(offset), remainingPercent, resetAt: ends && at(ends), state })),
    transitions: [[-30, -20, "gap"], [-20, -10, "gap"], [-10, -5, "gap"]].map(([from, to, kind]) => ({ from: at(from), to: at(to), kind })),
  }];
  pair("gg");
  assert.deepEqual(calls.findLast(call => call.syncSourceId === "gg-quota").series[0].points, [
    { at: at(-30), remainingPercent: 0, resetAt: next }, { ...hole(-20), resetAt: next },
    hole(-10), { at: at(-10), remainingPercent: 100 },
    { at: at(-5), remainingPercent: 90, resetAt: end + 290 * minute, breakBefore: true },
  ]);
});

test("native Claude keeps one line through clock drift and marks only reported resets", t => {
  const { ctx, calls, pair } = fixtures(t);
  const [school] = ctx.schemeB.accounts;
  const sample = { ...school.history[0], resetAt: at(60) };
  school.history = [
    { ...sample, observedAt: at(-40), usedPercent: 90 },
    { ...sample, observedAt: at(-39), usedPercent: 100, resetAt: end + hour + 3000 },
    { ...sample, observedAt: at(-38), usedPercent: 0, resetAt: at(120), reset: false },
    { ...sample, observedAt: at(-37), usedPercent: 100, resetAt: at(120), reset: true },
    { ...sample, observedAt: at(-6), usedPercent: null, state: "missing_percent", reset: true },
  ];
  const { slots: [quota] } = pair("an");
  assert.deepEqual(calls[0].series[0].points, [
    { at: at(-40), remainingPercent: 10, resetAt: end + hour },
    { at: at(-39), remainingPercent: 0, resetAt: end + hour + 3000 },
    { at: at(-38), remainingPercent: 100, resetAt: end + 2 * hour, breakBefore: true },
    { at: at(-37), remainingPercent: 0, resetAt: end + 2 * hour, isReset: true },
    { at: at(-6), remainingPercent: null, isGap: true, resetAt: end + hour, isReset: true },
  ]);
  assert.equal(quota.querySelectorAll(".quota-reset-marker").length, 2);
});

test("native Google ignores small reset_changed shifts but keeps gaps, new windows and reported resets", t => {
  const { ctx, calls, pair } = fixtures(t);
  ctx.panel.history = [];
  ctx.agObs.pools = [{
    instanceKey: "opaque-google", poolKey: "native-only", groupName: "原生组",
    history: [
      { checkedAt: at(-40), remainingPercent: 10, resetAt: at(60) },
      { checkedAt: at(-39), remainingPercent: 0, resetAt: end + hour - 3000 },
      { checkedAt: at(-38), remainingPercent: 0, resetAt: at(63) },
      { checkedAt: at(-37), remainingPercent: 100, resetAt: at(73), reset: false },
      { checkedAt: at(-36), remainingPercent: 100, resetAt: at(120), reset: true },
      { checkedAt: at(-5), remainingPercent: null, state: "missing", resetAt: at(120), reset: true },
    ],
    transitions: [-39, -38, -37, -36].map(to => ({ from: at(to - 1), to: at(to), kind: "reset_changed" })),
  }];
  const { slots: [quota] } = pair("gg");
  assert.deepEqual(calls[0].series[0].points, [
    { at: at(-40), remainingPercent: 10, resetAt: end + hour },
    { at: at(-39), remainingPercent: 0, resetAt: end + hour - 3000 },
    { at: at(-38), remainingPercent: 0, resetAt: end + 63 * minute },
    { at: at(-37), remainingPercent: 100, resetAt: end + 73 * minute, breakBefore: true },
    { at: at(-36), remainingPercent: 100, resetAt: end + 2 * hour, isReset: true },
    { at: at(-5), remainingPercent: null, isGap: true, resetAt: end + 2 * hour, isReset: true },
  ]);
  assert.equal(quota.querySelectorAll(".quota-reset-marker").length, 2);
});

test("Google retains an in-window projected reset without a percentage on the projection clock", t => {
  const { ctx, calls, pair } = fixtures(t);
  ctx.agObs.header = { asOf: at(5) };
  ctx.panel.history = [{ ...ctx.panel.history[1], points: [
    { at: at(-30), usedPercent: null, gap: "missing", reset: true, resetAt: at(60) },
  ] }];
  const { slots: [quota], handles, mount } = pair("gg");
  assert.equal(calls[0].endMs, end);
  assert.deepEqual(calls[0].series[0].points, [
    { at: at(-30), remainingPercent: null, isGap: true, resetAt: end + hour, isReset: true },
  ]);
  assert.match(quota.querySelector(".v4-legend").textContent, /额度重置/);

  ctx.panel.history[0].points[0].at = at(0);
  handles[0].dispose();
  mount(0);
  assert.equal(calls.at(-1).endMs, end + 5 * minute);
  assert.doesNotMatch(quota.querySelector(".v4-legend").textContent, /额度重置/);
});

test("a quota line is named by the pool published with its points before anything the live page knows", t => {
  const { ctx, calls, pair } = fixtures(t);
  const [school] = ctx.schemeB.accounts;
  const { points } = ctx.panel.history[0];
  school.pools = [{ poolKey: "a", scope: "five_hour" }, { poolKey: "b", scope: "weekly_scoped", model: "claude-fable-5-2" }];
  ctx.panel.googleMeta.set(JSON.stringify(["opaque-google", "gg-pool"]), { groupName: "旧组", windowSeconds: 18000 });
  const claude = (scopeKey, poolKey, pool) => ({ provider: "anthropic", scopeKey, poolKey, pool, points });
  const google = pool => ({ provider: "google", scopeKey: "opaque-google", poolKey: "gg-pool", pool, points });
  ctx.rangeState.quotaData = [
    claude("opaque-retired", "gone", { slot: "personal", scope: "weekly_all" }),
    claude(school.scopeKey, "a", { slot: "school", scope: "weekly_opus" }),
    claude(school.scopeKey, "b", { slot: "school", scope: "weekly_scoped", model: null }),
    claude(school.scopeKey, "a"),
    google({ groupName: "同包组", windowSeconds: 604800 }),
    google(),
  ];
  pair("ov");
  assert.deepEqual(calls[0].series.slice(0, 6).map(line => [line.label, line.dash, line.color]), [
    ["Anthropic · 个人 · 7 天额度", "10 3 2 3", "var(--v4-anthropic-personal)"],
    ["Anthropic · 机构 · Opus 7 天额度", "2 4", "var(--series-anthropic)"],
    ["Anthropic · 机构 · Fable 7 天额度", "2 4", "var(--series-anthropic)"],
    ["Anthropic · 机构 · 5 小时额度", undefined, "var(--series-anthropic)"],
    ["Google · 同包组", "10 3 2 3", "var(--series-google)"],
    ["Google · 旧组", undefined, "var(--series-google)"],
  ]);
});

test("range requests preserve the accepted chart and focused controls; success and failure clear busy", t => {
  const { doc, ctx, calls, requests, pair } = fixtures(t);
  const { slots: [quota, flow], handles, mount } = pair("ov");
  assert.deepEqual(quota.querySelectorAll("button[data-range]").map(node => node.dataset.range), ["1d", "7d", "14d", "30d"]);
  assert.deepEqual(flow.querySelectorAll("button[data-range]").map(node => node.dataset.range), ["1h", "6h", "24h", "7d"]);
  const week = rangeButton(quota, "7d");
  week.focus();
  fire(week, "click");
  assert.deepEqual(requests.at(-1), ["quota", 7]);
  assert.equal(week.getAttribute("aria-busy"), "true");
  assert.equal(week.getAttribute("aria-pressed"), "false");
  assert.equal(rangeButton(quota, "1d").getAttribute("aria-pressed"), "true");
  assert.equal(quota.dataset.v4PendingRange, "7d");
  handles[0].dispose();
  assert.equal(quota.dataset.v4Focus, "range:7d");
  const pending = mount(0);
  assert.equal(calls.at(-1).startMs, end - day);
  assert.equal(doc.activeElement, rangeButton(quota, "7d"));
  assert.deepEqual(doc.activeElement.focusOptions, { preventScroll: true });
  assert.equal(doc.activeElement.getAttribute("aria-busy"), "true");

  ctx.rangeState.quotaDays = 7;
  ctx.rangeState.quotaHeader = { asOf: at(20) };
  ctx.rangeState.quotaData = [];
  ctx.rangeState.quotaLoading = false;
  pending.dispose();
  mount(0);
  assert.equal(calls.at(-1).endMs, end + 20 * minute);
  assert.equal(calls.at(-1).startMs, end + 20 * minute - 7 * day);
  assert.equal(doc.activeElement.getAttribute("aria-pressed"), "true");
  assert.equal(doc.activeElement.getAttribute("aria-busy"), null);
  assert.equal(quota.dataset.v4PendingRange, undefined);
  assert.ok(quota.querySelector(".empty-state"), "accepted empty result must not fall back to seed data");

  const sixHours = rangeButton(flow, "6h");
  sixHours.focus();
  fire(sixHours, "click");
  assert.deepEqual(requests.at(-1), ["flow", "6h", "6h", 300]);
  ctx.rangeState.flowLoading = false;
  ctx.rangeState.flowError = "request_failed";
  handles[1].dispose();
  const failed = mount(1);
  assert.equal(calls.at(-1).endMs, end);
  assert.equal(calls.at(-1).startMs, end - hour);
  assert.equal(rangeButton(flow, "1h").getAttribute("aria-pressed"), "true");
  assert.equal(doc.activeElement, rangeButton(flow, "6h"));
  assert.equal(doc.activeElement.getAttribute("aria-busy"), null);
  assert.match(flow.querySelector(".glance-caption").textContent, /更新失败 · 请求失败/);
  assert.match(flow.querySelector(".glance-caption").textContent, /估算差额.*\+4 Token（未计入）/);

  const filter = flow.querySelector('button[data-filter="openai"]');
  filter.focus();
  fire(filter, "click");
  assert.deepEqual(requests.at(-1), ["flow", "openai"]);
  assert.equal(ctx.filterState.quotaProvider, "all");
  failed.dispose();
  mount(1);
  assert.equal(doc.activeElement.dataset.filter, "openai");
  assert.deepEqual(doc.activeElement.focusOptions, { preventScroll: true });
});

test("chart frame focus is restored across redraw without taking focus from another control", t => {
  const { doc, pair } = fixtures(t);
  const { slots: [quota], handles, mount } = pair("ov");
  frame(quota).focus();
  handles[0].dispose();
  const next = mount(0);
  assert.equal(doc.activeElement, frame(quota));
  assert.deepEqual(doc.activeElement.focusOptions, { preventScroll: true });
  const elsewhere = doc.createElement("button");
  doc.body.append(elsewhere);
  next.dispose();
  elsewhere.focus();
  mount(0);
  assert.equal(doc.activeElement, elsewhere);
});

test("Google prefers in-window W4 history, falls back to separately anchored native pools, and keeps real hourly flow", t => {
  const { ctx, calls, pair } = fixtures(t);
  ctx.agObs.header = { asOf: at(5) };
  ctx.agObs.overviewHeader = { asOf: at(10) };
  const instance = ctx.agObs.instances[0];
  ctx.agObs.instances.push({ instanceKey: "opaque-other", pools: [] });
  const native = {
    instanceKey: instance.instanceKey, poolKey: "native-only", groupName: "原生组", windowSeconds: 604800,
    history: [{ checkedAt: at(-30), remainingPercent: 1, state: "observed" },
      { checkedAt: at(-29), remainingPercent: 12, state: "observed" }],
    transitions: [{ from: at(-30), to: at(-29), kind: "reset_changed" }],
  };
  ctx.agObs.pools = [native, { ...native, instanceKey: "opaque-other" }];
  ctx.agObs.flow = [{ provider: "google", bucketSeconds: 3600,
    buckets: [{ from: at(-50), to: at(10), exact: 12345 }] }];
  const { slots: [quota, flow], handles, mount } = pair("gg");
  assert.equal(calls[0].endMs, end);
  assert.doesNotMatch(quota.textContent, /原生组/);
  assert.equal(calls[1].endMs, end + 10 * minute);
  assert.equal(calls[1].series[0].granularity, "hour");
  assert.equal(flow.querySelector(".line-path").getAttribute("data-granularity"), "hour");
  assert.match(flow.textContent, /每点 60 分钟/);

  ctx.panel.history = [{ ...ctx.panel.history[1], points: [{ at: at(-30), usedPercent: null }] }];
  handles[0].dispose();
  mount(0);
  const call = calls.at(-1);
  assert.equal(call.endMs, end + 5 * minute);
  assert.deepEqual(call.series.map(line => line.label), ["Google · 实例 1 · 原生组", "Google · 实例 2 · 原生组"]);
  assert.equal(new Set(call.series.map(line => line.id)).size, 2);
  assert.deepEqual(call.series[0].points.map(p => [p.remainingPercent, p.breakBefore]), [[1, undefined], [12, true]]);
  assert.equal(quota.querySelectorAll(".quota-reset-markers").length, 0);
  assert.doesNotMatch(quota.textContent, /opaque/);
});

test("unanchored samples do not fabricate windows, and mismatched buckets show exact data outside the plot", t => {
  const { ctx, calls, pair } = fixtures(t);
  ctx.rangeState.quotaHeader = ctx.panel.header = null;
  ctx.rangeState.flowData[0] = { provider: "openai", bucketSeconds: 300,
    buckets: [{ from: at(-30), to: at(-25), exact: 12345 }] };
  const { slots: [quota, flow] } = pair("ov");
  assert.ok(Number.isNaN(calls[0].endMs));
  assert.match(quota.querySelector(".empty-state").textContent, /未取得本窗口的时间锚点/);
  assert.equal(quota.querySelectorAll("svg").length, 0);
  assert.equal(flow.querySelectorAll("svg").length, 0);
  assert.match(flow.querySelector(".glance-caption").textContent, /300 秒桶与请求粒度不符.*20:30至.*20:35.*12,345 Token/);
});

function cardContext(ctx) {
  const { format } = new Intl.NumberFormat("en-US");
  Object.assign(ctx, { cards, accountLabels: { school: "机构", personal: "个人" }, format: {
    number: format, formatTokens: format, modelSeries: () => "model-1", windowLabel: () => "5 小时",
  } });
  ctx.schemeB.accounts.forEach(account => { account.pools = []; });
  Object.assign(ctx.panel, { balances: [], models: [], usage: [] });
  ctx.agObs.usage = [];
}

function providerRoot(doc, prefix) {
  const root = doc.createElement("section");
  for (const suffix of ["r1a", "r1b", "r2a", "r2b"]) {
    const slot = doc.createElement("section");
    slot.id = prefix + "-" + suffix;
    root.append(slot);
  }
  doc.body.append(root);
  return root;
}

function currentWindow() {
  const now = Date.now();
  return { observedAt: new Date(now).toISOString(), validUntil: new Date(now + hour).toISOString(),
    resetAt: new Date(now + day).toISOString() };
}

test("W1 DOM has no details or titles, and opens the usage panel by pointer, focus and click", async t => {
  const { slots: { heroModels: renderHeroModels, usageSummary: renderUsageSummary } } = await import(new URL("index.js", variant));
  const { doc, ctx } = fixtures(t);
  const hero = doc.createElement("section");
  const usage = doc.createElement("section");
  doc.body.append(hero, usage);
  cardContext(ctx);
  Object.assign(ctx.panel, {
    balances: [], models: [],
    usage: [{ period: "7d", coverage: "complete", exact: 177, openaiEstimatedDelta: 4,
      parts: [{ provider: "openai", exact: 130 }, { provider: "anthropic", exact: 40 }, { provider: "google", exact: 7 }] }],
  });
  ctx.heroEstimates = nothing();
  redraw(ctx, drawnFrom([], ctx.heroEstimates));
  const heroHandle = renderHeroModels(hero, ctx);
  const usageHandle = renderUsageSummary(usage, ctx);
  t.after(() => { heroHandle.dispose(); usageHandle.dispose(); });
  assert.equal(hero.querySelectorAll("details, [title], title").length, 0);
  assert.equal(usage.querySelectorAll("details, [title], title").length, 0);
  const pop = usage.querySelector(".v4-pop");
  const button = usage.querySelector('button[data-period="7d"]');
  for (const event of ["pointerover", "focusin", "click"]) {
    fire(usage, event, { target: button });
    assert.equal(pop.matches(":popover-open"), true, event);
    assert.equal(button.getAttribute("aria-expanded"), "true", event);
    assert.equal(button.getAttribute("data-open"), "", event);
    assert.equal(button.getAttribute("aria-controls"), pop.id);
    assert.match(pop.textContent, /177/);
    assert.equal(pop.querySelectorAll("details, [title], title").length, 0);
    assert.equal(fire(usage, "keydown", { key: "Escape", target: button }).defaultPrevented, true);
    assert.equal(pop.matches(":popover-open"), false);
    assert.equal(button.getAttribute("aria-expanded"), "false");
    assert.equal(button.getAttribute("data-open"), null);
  }
});

test("V4 index exposes six renderers; provider DOM keeps every component row and activates only the visible view", async t => {
  const { meta, slots } = await import(new URL("index.js", variant));
  assert.equal(meta.id, "v4");
  assert.deepEqual(Object.keys(slots).sort(), ["anthropicView", "googleView", "heroModels",
    "quotaHistoryChart", "tokenFlowChart", "usageSummary"]);
  assert.equal(slots.quotaHistoryChart, renderQuotaHistoryChart);
  assert.equal(slots.tokenFlowChart, renderTokenFlowChart);
  const { doc, ctx, calls, count } = fixtures(t);
  cardContext(ctx);
  const an = providerRoot(doc, "an"), gg = providerRoot(doc, "gg");
  gg.setAttribute("hidden", "");
  ctx.schemeB.setActiveAccount = slot => { ctx.schemeB.activeAccount = slot; };
  ctx.schemeB.accounts[0].models48h = [{
    model: "claude-opus-5-5", exact: 5, components: { input: 0, cache_read: null, output: 5 },
  }];
  const anthropic = slots.anthropicView(an, ctx), google = slots.googleView(gg, ctx);
  t.after(() => { anthropic.dispose(); google.dispose(); });
  anthropic.render("switch");
  anthropic.activate();
  google.render("switch");
  assert.equal(calls.length, 2);
  assert.equal(count(), 4);
  assert.equal(doc.body.querySelectorAll("details, [title], title").length, 0);
  const rows = an.querySelectorAll("tr[data-component]");
  assert.deepEqual(rows.map(row => row.dataset.component),
    ["input", "cache_read", "cache_write_5m", "cache_write_1h", "cache_write_unsplit", "output"]);
  assert.equal(rows[0].querySelector("td").textContent, "0");
  assert.match(rows[1].textContent, /来源未报告/);
  const ledger = an.querySelector("table.v4-models");
  assert.deepEqual(ledger.querySelector("thead").querySelectorAll("th").slice(1).map(th => th.textContent),
    ["已核", "其中子代理"]);
  for (const row of rows) {
    assert.equal(row.closest("table"), ledger);
    const cells = row.querySelectorAll("td");
    assert.equal(cells.length, 2);
    assert.ok(cells[0].textContent);
    assert.equal(cells[1].textContent, "", "a component is not a subagent subtotal");
  }
  const hero = an.querySelector("#an-r1a");
  const personal = hero.querySelector('button[data-slot-account="personal"]');
  for (const event of ["pointerover", "focusin"]) {
    fire(hero, event, { target: personal });
    assert.match(hero.querySelector(".v4-status").textContent, /切换用量与图表至个人/);
    assert.equal(ctx.schemeB.activeAccount, "school");
  }
  fire(hero, "click", { target: personal });
  anthropic.render("interaction");
  assert.equal(ctx.schemeB.activeAccount, "personal");
  assert.equal(calls.at(-2).series[0].points.length, 0, "school quota must not remain after account switch");
  assert.equal(count(), 4);
  an.setAttribute("hidden", "");
  gg.removeAttribute("hidden");
  anthropic.deactivate();
  google.activate();
  assert.equal(count(), 4);
  assert.equal(doc.body.querySelectorAll("details, [title], title").length, 0);
  assert.equal(an.querySelector(".ts-chart-frame"), null);
  assert.ok(gg.querySelector(".ts-chart-frame"));
  google.dispose();
  assert.equal(count(), 0);
});

test("same-account Fable metadata names both cards and legends; every other pool and conversion reason stays visible", t => {
  const { ctx, doc, pair } = fixtures(t);
  cardContext(ctx);
  const [school, personal] = ctx.schemeB.accounts;
  const pool = (poolKey, scope, remainingPercent, more) => ({
    poolKey, scope, remainingPercent, state: "active", source: "native", ...currentWindow(), ...more,
  });
  const labels = ["7 天额度", "OAuth 应用 7 天额度", "Cowork 7 天额度", "Sonnet 7 天额度"];
  personal.pools = [
    pool("session", "five_hour", 70),
    pool("custom", "weekly_scoped", 41, { model: "claude-fable-5-2" }),
    pool("weekly", "weekly_all", 74, { conversionReasons: ["missing_subscription_weights"] }),
    pool("oauth", "weekly_oauth_apps", 80, { conversionReasons: ["no_scale"] }),
    pool("cowork", "weekly_cowork", 85),
    pool("sonnet", "weekly_sonnet", 92),
  ];
  school.pools = [pool("custom", "weekly_scoped", 59)];
  personal.bottlenecks = [
    { family: "opus", applicablePoolKeys: ["session", "weekly"], limitingPoolKeys: ["session"], remainingPercent: 70 },
    { family: "fable", applicablePoolKeys: ["session", "weekly", "custom"], limitingPoolKeys: ["custom"], remainingPercent: 41 },
  ];
  personal.history = personal.pools.flatMap(({ poolKey, scope, source }) => [-2, -1].map(offset =>
    ({ poolKey, scope, source, observedAt: at(offset), state: "observed", usedPercent: 17 })));
  ctx.schemeB.activeAccount = "personal";
  ctx.panel.balances = personal.pools.map((p, index) => ({
    provider: "anthropic", scopeKey: personal.scopeKey, slot: "personal", poolKey: p.poolKey, basis: "native",
    ...currentWindow(), state: "active", remainingPercent: p.remainingPercent,
    limitingFamilies: index === 0 ? ["opus"] : index === 1 ? ["fable"] : [],
  }));
  ctx.rangeState.quotaData = [school, personal].map(account => ({
    provider: "anthropic", scopeKey: account.scopeKey, poolKey: "custom", points: ctx.panel.history[0].points,
  }));
  const an = providerRoot(doc, "an"), view = v4.anthropicView(an, ctx);
  t.after(() => view.dispose());
  view.render("switch");
  const personalColumn = an.querySelectorAll(".v4-account")[1];
  {
    const fable = personalColumn.querySelector('[data-model-id="claude-fable-5-2"]');
    assert.equal(fable.querySelector(".balance-forecast").querySelector("span").textContent, "Fable 7 天额度 · 剩余");
    assert.equal(fable.querySelector(".balance-primary").textContent, "41%");
  }
  const extra = personalColumn.querySelector(".v4-pools").querySelectorAll(".ts-balance-overview");
  assert.deepEqual(extra.map(card => card.querySelector(".balance-meter").querySelector("strong").textContent), labels);
  assert.deepEqual(extra.map(card => card.querySelector(".v4-pool-percent").textContent),
    ["剩 74%", "剩 80%", "剩 85%", "剩 92%"]);
  for (const card of extra) {
    assert.equal(card.querySelector(".ts-balance-ring").dataset.state, "live");
    assert.match(card.textContent, /观测/);
    assert.match(card.querySelector(".balance-reset").textContent, /下次重置/);
  }
  const status = personalColumn.querySelector(".ts-hero-status").textContent;
  assert.match(status, /原生比例 · 未换算 Token；缺订阅扣量权重；无绝对容量刻度/);
  const providerLegend = an.querySelector("#an-r2a").querySelector(".v4-legend");
  const keys = providerLegend.querySelectorAll(".ts-chart-key").map(key => key.textContent);
  assert.deepEqual(keys, ["5 小时额度", "Fable 7 天额度", ...labels].map(name => "Anthropic · 个人 · " + name));
  const [overview] = pair("ov").slots;
  const [left, right] = overview.querySelector(".v4-legend").querySelectorAll(".ts-chart-key");
  assert.equal(left.textContent, "Anthropic · 机构 · 专属 7 天额度");
  assert.equal(right.textContent, "Anthropic · 个人 · Fable 7 天额度");
  assert.equal(left.querySelector("i").style.color, "var(--series-anthropic)");
  assert.equal(right.querySelector("i").style.color, "var(--v4-anthropic-personal)");
  assert.equal(providerLegend.querySelector("i").style.color, "var(--v4-anthropic-personal)");
});

test("a lone Anthropic flow is solid, including a filtered Overview; multiple providers keep distinct strokes", t => {
  const { ctx, pair, calls } = fixtures(t);
  const [, accountFlow] = pair("an").slots;
  assert.ok(accountFlow.querySelector(".line-path"));
  assert.equal(accountFlow.querySelector(".line-path").style.strokeDasharray, undefined);
  assert.equal(accountFlow.querySelector(".legend-line").style.borderTopStyle, undefined);
  ctx.rangeState.flowData.push({ provider: "anthropic", bucketSeconds: 60, buckets: ctx.schemeB.accounts[0].flow });
  const { slots: [, flow], handles, mount } = pair("ov");
  assert.equal(calls.at(-1).series.find(line => line.provider === "anthropic").dash, "6 4");
  handles[1].dispose();
  ctx.filterState.flowProvider = "anthropic";
  mount(1);
  assert.equal(flow.querySelector(".line-path").style.strokeDasharray, undefined);
  assert.equal(flow.querySelector(".legend-line").style.borderTopStyle, undefined);
});

test("Google puts current balances first without discarding superseded pools", t => {
  const { ctx, doc } = fixtures(t);
  cardContext(ctx);
  const instance = ctx.agObs.instances[0];
  const win = currentWindow();
  const pool = { instanceKey: instance.instanceKey, poolKey: "session", groupName: "Current Gemini", windowSeconds: 18000,
    current: { ...win, checkedAt: win.observedAt, state: "observed", remainingPercent: 0 } };
  instance.pools.push({ ...pool, poolKey: "previous", groupName: "Old Gemini", current: null }, pool);
  ctx.agObs.pools = instance.pools;
  const gg = providerRoot(doc, "gg"), view = v4.googleView(gg, ctx);
  t.after(() => view.dispose());
  view.render("switch");
  const cards = gg.querySelector(".v4-observed").querySelectorAll("article");
  assert.equal(cards.length, 2);
  assert.match(cards[0].textContent, /Current Gemini/);
  assert.match(cards[1].textContent, /Old Gemini/);
});

for (const multiple of [false, true]) {
  test("Google instance numbers reflect publication order on native cards and charts: " + (multiple ? "two" : "one"), t => {
    const { ctx, doc, pair } = fixtures(t);
    cardContext(ctx);
    const instance = ctx.agObs.instances[0];
    const window = currentWindow();
    const pool = { instanceKey: instance.instanceKey, poolKey: "gg-pool", groupName: "共享池", windowSeconds: 18000,
      current: { ...window, checkedAt: window.observedAt, state: "observed", remainingPercent: 77 } };
    instance.pools.push(pool);
    if (multiple) ctx.agObs.instances.unshift({ instanceKey: "other", pools: [{ ...pool, instanceKey: "other" }] });
    ctx.agObs.pools = ctx.agObs.instances.flatMap(item => item.pools);
    ctx.panel.googleMeta.set(JSON.stringify([instance.instanceKey, pool.poolKey]), pool);
    ctx.panel.balances = [{ provider: "google", scopeKey: instance.instanceKey, poolKey: pool.poolKey,
      ...window, state: "observed", remainingPercent: 77 }];
    ctx.rangeState.quotaData = [ctx.panel.history[1]];
    ctx.format.formatTokens = n => n.toExponential(1);
    ctx.agObs.usage = ["7d", "30d", "all"].map(period => ({ period, exact: 12345678, coverage: "complete" }));
    const gg = providerRoot(doc, "gg"), view = v4.googleView(gg, ctx);
    t.after(() => view.dispose());
    view.render("switch");
    const [quota] = pair("ov").slots;
    const label = multiple ? "Google · 实例 2 · 共享池" : "Google · 共享池";
    for (const slot of [quota, gg.querySelector("#gg-r2a")]) {
      assert.equal(slot.querySelector(".ts-chart-key").textContent, label);
    }
    const observed = gg.querySelector(".v4-observed");
    if (multiple) {
      assert.deepEqual(observed.querySelectorAll(".ts-provider-pill").map(node => node.textContent), ["实例 1", "实例 2"]);
    } else {
      assert.doesNotMatch(observed.textContent, /实例/);
      assert.equal(observed.querySelector(".v4-pool-percent").textContent, "剩 77%");
    }
    const long = gg.querySelector(".v4-long");
    assert.equal(long.querySelectorAll(".ts-usage-exact").length, 0);
    assert.deepEqual(long.querySelectorAll(".ts-usage-value").map(el => el.textContent), Array(3).fill("12,345,678"));
  });
}

test("cold overview mounts all columns with the loader's inherited services", t => {
  const { ctx, doc } = fixtures(t);
  cardContext(ctx);
  redraw(ctx, drawnFrom([], nothing()));
  ctx.heroEstimates = null;
  const hero = doc.createElement("section");
  const handle = v4.heroModels(hero, Object.assign(Object.create(ctx), { variantId: "v4" }));
  t.after(() => handle.dispose());
  for (const brand of ["openai", "anthropic", "google"]) {
    assert.ok(hero.querySelector(`.v4-col[data-brand="${brand}"]`));
  }
  assert.equal(ctx.heroEstimates, null);
});

const redraw = (ctx, { figures, conversions }) => Object.defineProperties(ctx, { figures: { configurable: true, value: figures }, conversions: { configurable: true, value: conversions } });
function nothing() { return { openai: { models: [] }, anthropic: { accounts: [] }, google: { windows: [] } }; }
// `rows` are the balances of a packet and `before` those of the one before it. Without them the figures are those of the conversions.
function heroMatrix(t, estimates, { rows, before = [], usage = [] } = {}) {
  const { ctx, doc } = fixtures(t);
  cardContext(ctx);
  ctx.panel.usage = usage;
  ctx.heroEstimates = { ...nothing(), ...estimates };
  redraw(ctx, drawnFrom(rows, ctx.heroEstimates, quotaOf(before)));
  const hero = doc.createElement("section");
  const handle = v4.heroModels(hero, ctx);
  t.after(() => handle.dispose());
  const column = brand => hero.querySelector(`.v4-col[data-brand="${brand}"]`);
  return {
    hero, column, note: brand => column(brand).querySelector(".v4-usd-note")?.textContent.replaceAll("\u00a0", " ").replaceAll("\u2060", ""),
    statuses: brand => column(brand).querySelectorAll(".ts-hero-card")
      .map(card => card.querySelector(".ts-hero-status").textContent.replaceAll("\u00a0", " ").replaceAll("\u2060", "")),
  };
}

test("a conflict names itself with the last reading behind it and no Tokens, while a newer zero is live", t => {
  t.mock.method(Date, "now", () => end);
  const openai = { windowLabel: "7 天主窗", observedAt: at(-4), resetsAt: at(300), remainingPercent: 56,
    apiRefLeftUsd: 112, apiRefRoundUsd: 200,
    models: [{ modelId: "gpt-6.3-astra", leftTokens: 1234567, roundTokens: 2222222 }] };
  const row = { provider: "openai", scopeKey: "current", poolKey: "primary", state: "active",
    observedAt: at(-4), resetAt: at(300), remainingPercent: 56, basis: "native" };
  const render = next => heroMatrix(t, { openai }, { rows: [next], before: [row] }).column("openai");
  const disputed = render({ ...row, state: "conflict", observedAt: at(-2), remainingPercent: null, basis: "gap" });
  assert.match(disputed.textContent, /来源不一致.*上次 56% · 20:56/s);
  assert.doesNotMatch(disputed.textContent, /官方剩余|1,234,567|\$112/);
  assert.equal(disputed.querySelector(".ts-balance-ring").getAttribute("data-state"), "gap");
  const newer = render({ ...row, observedAt: at(-1), remainingPercent: 0 });
  assert.match(newer.textContent, /已用完.*20:59 读数/s);
  assert.equal(newer.querySelector(".ts-balance-ring").getAttribute("data-state"), "live");
  assert.doesNotMatch(newer.textContent, /1,234,567|来源不一致/);
});

test("the price of an earlier reading stands under its own percentage and time, that of this one under the percentage", t => {
  t.mock.method(Date, "now", () => end);
  const quote = { slot: "school", observedAt: at(-5), resetsAt: at(60), remainingPercent: 40,
    windowScope: "five_hour", windowLabel: "5 小时", models: [{ modelId: "claude-opus-5-6", leftTokens: 1234567, roundTokens: 9e6 }] };
  const row = (minute, remainingPercent) => ({ provider: "anthropic", slot: "school", scopeKey: "s", poolKey: "five",
    pool: { slot: "school", scope: "five_hour" }, state: "active", basis: "native", observedAt: at(minute), resetAt: at(60), remainingPercent });
  const card = (minute, left) => heroMatrix(t, { anthropic: { accounts: [quote] } }, { rows: [row(minute, left)] }).column("anthropic").textContent;
  assert.match(card(-1, 39), /机构 39%/);
  assert.match(card(-1, 39), /1,234,567\s+上次估算\s+20:55 按 40%/);
  assert.match(card(-1, 40), /40%.*1,234,567/s, "the same percentage read again is worth the same");
  assert.doesNotMatch(card(-1, 40), /上次估算/);
  assert.match(card(-5, 40), /40%.*1,234,567/s);
  assert.doesNotMatch(card(-5, 40), /上次估算/);
  assert.doesNotMatch(card(-6, 39), /1,234,567/, "made from a reading that this page has not got");
});

function threeSuppliers(t) {
  t.mock.method(Date, "now", () => end);
  const model = (modelId, leftTokens, roundTokens) => ({ modelId, leftTokens, roundTokens, apiRefLeftUsd: 1, apiRefRoundUsd: 2 });
  const quote = (minute, remainingPercent, n) => ({ observedAt: at(minute), resetsAt: at(300), remainingPercent,
    apiRefLeftUsd: 1700 + n, apiRefRoundUsd: 5600 + n });
  const reply = (minute, percent, n) => ({
    openai: { ...quote(minute, percent, n), windowLabel: "7 天主窗", models: ["gpt-6.3-astra", "gpt-6.2-sol"].map(id => model(id, 1000 + n, 7000 + n)) },
    anthropic: { accounts: [{ ...quote(minute, percent, n), slot: "personal", windowScope: "weekly_all", windowLabel: "7 天周窗",
      models: ["claude-opus-5-6", "claude-fable-5-2"].map(id => model(id, 1000 + n, 7000 + n)) }] },
    google: { windows: ["weekly", "5h"].map(windowKind => ({ ...quote(minute, percent, n), windowKind, leftTokens: 1000 + n, roundTokens: 7000 + n })) },
  });
  const row = (provider, rest) => ({ provider, scopeKey: "s", state: "active", basis: "native", observedAt: at(-1), resetAt: at(300), remainingPercent: 32, ...rest });
  const rows = [row("openai", { scopeKey: "current", poolKey: "primary" }),
    row("anthropic", { slot: "personal", poolKey: "w", pool: { slot: "personal", scope: "weekly_all" } }),
    row("google", { poolKey: "w", pool: { groupName: "Gemini Models", windowSeconds: 604800 } }),
    row("google", { poolKey: "h", pool: { groupName: "Gemini Models", windowSeconds: 18000 } })];
  const cardsOf = estimates => {
    const { hero, column } = heroMatrix(t, estimates, { rows });
    const row = column("anthropic").querySelector(".v4-acct-meta").textContent.replaceAll("\u00a0", " ").replaceAll("\u2060", "");
    return { row, column, cards: hero.querySelectorAll(".ts-hero-card").filter(card => card.dataset.provider !== "deepseek").map(card => ({
      left: card.querySelector(".balance-primary").textContent, round: card.querySelector(".balance-full").textContent,
      beside: card.querySelector(".ts-hero-sub")?.textContent ?? "" })) };
  };
  return { reply, cardsOf };
}

test("an older estimate says so beside each number, and the new one replaces what is left, the round and the basis at once", t => {
  const { reply, cardsOf } = threeSuppliers(t);
  const before = cardsOf(reply(-60, 33, 1)), after = cardsOf(reply(-1, 32, 2));
  assert.equal(before.cards.length, 6);
  for (const card of before.cards) assert.deepEqual(card, { left: "约 1,001", round: "约 7,001", beside: "上次估算\n20:00 按 33%" });
  for (const card of after.cards) assert.deepEqual(card, { left: "约 1,002", round: "约 7,002", beside: "" });
  assert.match(before.row, / · 上次余 \$1,701 \/ \$5,601$/);
  assert.match(after.row, / · 余 \$1,702 \/ 整轮 \$5,602$/);
});

test("cards that draw on one limit cannot be read as amounts to add up", t => {
  const { reply, cardsOf } = threeSuppliers(t);
  const { column } = cardsOf(reply(-1, 32, 2));
  const labels = brand => column(brand).querySelectorAll(".balance-forecast").map(node => node.querySelector("span").textContent);
  assert.deepEqual(labels("openai"), ["只用 Astra 时剩余 Token", "只用 Sol 时剩余 Token"]);
  assert.deepEqual(labels("anthropic"), ["只用 Opus 时剩余 Token", "只用 Fable 时剩余 Token"]);
  assert.deepEqual(labels("google"), ["只看 7 天额度时剩余 Token", "只看 5 小时额度时剩余 Token"]);
  assert.deepEqual(["openai", "anthropic", "google"].map(brand => column(brand).querySelector(".v4-col-note").textContent),
    ["两个模型共用一份额度", "Opus、Fable 共用个人额度", "两份额度同时生效"]);
});

test("a limit that is confirmed to be used up says so with its reset; an old zero and an unused limit do not", t => {
  t.mock.method(Date, "now", () => end);
  const quote = { slot: "school", observedAt: at(-1), resetsAt: at(60), remainingPercent: 0, windowScope: "five_hour", windowLabel: "5 小时",
    apiRefLeftUsd: 0, apiRefRoundUsd: 193, models: [{ modelId: "claude-opus-5-6", leftTokens: 0, roundTokens: 2345 }] };
  const mine = { ...quote, slot: "personal", windowScope: "weekly_all", remainingPercent: 30, models: [{ modelId: "claude-opus-5-6", leftTokens: 300, roundTokens: 1000 }] };
  const row = (slot, scope, rest) => ({ provider: "anthropic", slot, scopeKey: slot, poolKey: scope, pool: { slot, scope }, state: "active", basis: "native",
    observedAt: at(-1), resetAt: at(60), remainingPercent: 30, ...rest });
  const draw = school => {
    const column = heroMatrix(t, { anthropic: { accounts: [quote, mine] } }, { rows: [row("personal", "weekly_all"), row("school", "five_hour", school)] }).column("anthropic");
    const line = column.querySelectorAll(".v4-acct-row")[1], peer = column.querySelector(".v4-peer-acct");
    return { spent: line.getAttribute("data-spent") != null, text: [line, peer].map(node => node.textContent.replaceAll("\u00a0", " ").replaceAll("\u2060", "").replace(/\s+/g, " ").trim()) };
  };
  assert.deepEqual(draw({ remainingPercent: 0 }), { spent: true,
    text: ["机构 已用完 5 小时额度 今天 22:00 重置 · 整轮 $193", "机构 · 已用完 · 今天 22:00 重置 整轮 2,345"] });
  const old = draw({ remainingPercent: 0, observedAt: at(-40) });
  assert.equal(old.spent, false);
  assert.match(old.text[0], /^机构 上次 0% · 20:20/);
  assert.equal(draw({ remainingPercent: 100 }).spent, false);
});

test("the corner of the Fable card names the limit that counts, the shared one or its own, by what is left of each", t => {
  t.mock.method(Date, "now", () => end);
  const row = (scope, remainingPercent, model) => ({ provider: "anthropic", slot: "personal", scopeKey: "p", poolKey: scope, pool: { slot: "personal", scope, model },
    state: "active", basis: "native", observedAt: at(-1), resetAt: at(300), remainingPercent });
  const corner = (shared, own, change) => heroMatrix(t, {}, { rows: [row("weekly_all", shared), { ...row("weekly_scoped", own, "claude-fable-5-2"), ...change }] }).column("anthropic")
    .querySelectorAll(".ts-hero-card")[1].querySelector(".ts-provider-pill").textContent;
  assert.equal(corner(30, 99.3), "个人共用 · 7 天额度 30%");
  assert.equal(corner(60, 12), "Fable 专用 · 7 天额度 12%");
  assert.equal(corner(60, 0), "Fable 专用 · 7 天额度 已用完");
  assert.equal(corner(60, 0, { observedAt: at(-40) }), "Fable 专用 · 7 天额度", "an old reading stands with its time in the card, not here as one of now");
});

test("the live store preserves an explicitly inactive week when the session has no reset time", async t => {
  t.mock.method(Date, "now", () => end);
  const path = bootstrap + "?tz=UTC";
  const sample = wirePacket(path, { at: end });
  const {balances, quotaHistory} = sample.views.overview;
  const school = balances.find(b => b.provider === "anthropic" && b.slot === "school");
  Object.assign(school, { usedPercent: 0, remainingPercent: 100, resetAt: null });
  const history = quotaHistory.find(row => row.provider === "anthropic");
  history.pool = { slot: "school", scope: "five_hour" };
  balances.push({ ...school, poolKey: "weekly", state: "inactive", validUntil: null,
    remainingPercent: null, reasons: ["inactive"] });
  quotaHistory.push({ ...history, poolKey: "weekly", pool: { slot: "school", scope: "weekly_all" } });
  const store = createSupplierStore({ now: () => end, fetchJson: async () => sample });
  t.after(() => store.dispose());
  assert.equal((await store.request(path)).status, "accepted");
  const { nativeQuota } = readVariantData(store, "UTC").panel;
  const week = nativeQuota.find(r => r.pool?.scope === "weekly_all");
  assert.equal(week.state, "inactive");
  assert.equal(week.remainingPercent, null);
  assert.ok(week.reasons.includes("inactive"));
  const quote = { slot: "school", observedAt: at(-5), resetsAt: at(60), remainingPercent: 3,
    windowScope: "five_hour", models: [] };
  const card = heroMatrix(t, { anthropic: { accounts: [quote] } }, { rows: nativeQuota }).column("anthropic");
  assert.match(card.textContent, /机构 100%/);
  assert.doesNotMatch(card.textContent, /机构 3%/);
});

test("a current exhausted shared week beats a simultaneous five-hour quote, even when a model was priced", t => {
  t.mock.method(Date, "now", () => end);
  const quote = { slot: "personal", observedAt: at(-1), resetsAt: at(30), remainingPercent: 60,
    windowScope: "five_hour", windowLabel: "5 小时", models: [
      { modelId: "claude-fable-5-2", leftTokens: 1234567, roundTokens: 2222222 }] };
  const row = { provider: "anthropic", slot: "personal", state: "active", basis: "native",
    observedAt: at(-1), validUntil: at(9), poolKey: "p", scopeKey: "account", resetAt: at(30),
    pool: { slot: "personal", scope: "five_hour" }, remainingPercent: 60, usedPercent: 40 };
  const week = { ...row, pool: { slot: "personal", scope: "weekly_all" }, poolKey: "w",
    remainingPercent: 0, usedPercent: 100, resetAt: at(200) };
  const view = changes => heroMatrix(t, { anthropic: { accounts: [quote] } },
    { rows: [row, { ...week, ...changes }] }).column("anthropic").textContent;
  assert.match(view({}), /个人 已用完/);
  assert.doesNotMatch(view({}), /个人 60%|1,234,567/);
  assert.match(view({ remainingPercent: 100, usedPercent: 0, observedAt: at(0) }), /个人 60%/);
  assert.match(view({ state: "inactive" }), /个人 60%/);
  assert.match(view({ resetAt: at(-1) }), /个人 60%/);
});

test("a verified unused Claude pool supersedes an exhausted quote without borrowing its reset or prices", t => {
  t.mock.method(Date, "now", () => end);
  const price = { slot: "personal", windowScope: "weekly_all", windowLabel: "7 天周窗",
    observedAt: at(-7), resetsAt: at(200), remainingPercent: 0, apiRefLeftUsd: 0, apiRefRoundUsd: 723,
    models: [{ modelId: "claude-fable-5-2", leftTokens: 0, roundTokens: 1234567 }] };
  const native = { provider: "anthropic", basis: "native", slot: "personal", scopeKey: "p", poolKey: "w",
    pool: { slot: "personal", scope: "weekly_all" }, observedAt: at(-1), validUntil: at(14),
    usedPercent: 0, remainingPercent: 100, state: "active", resetAt: null };
  const view = override => heroMatrix(t, { anthropic: { accounts: [price] } },
    { rows: [{ ...native, ...override }] }).column("anthropic").textContent;
  assert.match(view({}), /个人 100%/);
  assert.doesNotMatch(view({}), /个人 0%|1,234,567|723|重置 未|重置 来源/);
  const short = { ...native, poolKey: "session", pool: { slot: "personal", scope: "five_hour" } };
  const week = { ...native, observedAt: at(-2), usedPercent: 100, remainingPercent: 0, resetAt: at(60) };
  const both = state => heroMatrix(t, {}, { rows: [short, { ...week, state }] })
    .column("anthropic").textContent;
  assert.match(both("active"), /个人 已用完/);
  assert.doesNotMatch(both("stale"), /个人 100%/);
  assert.match(both("inactive"), /个人 100%/);
  for (const row of [{ remainingPercent: 75 }, { state: "conflict" }, { state: "inactive" }, { pool: { slot: "personal", scope: "weekly_scoped" } }]) {
    assert.doesNotMatch(view(row), /个人 100%/);
  }
});

test("a Claude reading that is no longer current is dated the same way in its account and on its card, with its window", t => {
  t.mock.method(Date, "now", () => end);
  for (const [scope, label] of [["five_hour", "5 小时额度"], ["weekly_all", "7 天额度"]]) for (const left of [0, 80]) {
    const row = { provider: "anthropic", slot: "personal", scopeKey: "p", poolKey: scope, pool: { slot: "personal", scope }, state: "active",
      observedAt: at(-85), resetAt: at(60), remainingPercent: left };
    const account = heroMatrix(t, {}, { rows: [row] }).column("anthropic");
    const fable = account.querySelectorAll(".ts-hero-card").find(card => card.textContent.includes("Fable")).textContent;
    assert.ok(account.textContent.includes(`个人 上次 ${left}% · 19:35`), account.textContent);
    assert.ok(fable.includes(label) && fable.includes(`上次 ${left}% · 19:35`), fable);
    assert.doesNotMatch(account.textContent, /1,234,567|换算中/);
  }
});

test("withdrawals retire only the corresponding provider, account and window", t => {
  t.mock.method(Date, "now", () => end);
  const price = { observedAt: at(-4), resetsAt: at(300), remainingPercent: 72,
    apiRefLeftUsd: 144, apiRefRoundUsd: 200, leftTokens: 1234567, roundTokens: 2222222 };
  const anthropic = { accounts: ["school", "personal"].map(slot => ({
    ...price, slot, windowScope: "five_hour", windowLabel: "5 小时", remainingPercent: slot === "personal" ? 72 : 61,
    models: [{ modelId: slot === "personal" ? "claude-fable-5-2" : "claude-opus-5-6", ...price }] })) };
  const google = { windows: [{ ...price, windowKind: "weekly", windowLabel: "7 天周窗" },
    { ...price, windowKind: "5h", windowLabel: "5 小时", remainingPercent: 87, leftTokens: 654321 }] };
  const claude = slot => ({ provider: "anthropic", slot, scopeKey: slot, pool: { slot, scope: "five_hour" }, remainingPercent: slot === "personal" ? 72 : 61 });
  const gemini = (windowSeconds, remainingPercent) => ({ provider: "google", scopeKey: "g", pool: { groupName: "Gemini Models", windowSeconds }, remainingPercent });
  const all = [claude("personal"), claude("school"), gemini(604800, 72), gemini(18000, 87)]
    .map(row => ({ ...row, state: "active", observedAt: at(-4), resetAt: at(300) }));
  const lost = [all[0], all[2]];
  const { column } = heroMatrix(t, { anthropic, google }, { before: all, rows: all.map(row => lost.includes(row)
    ? { ...row, state: "disconnected", observedAt: at(-1), remainingPercent: null } : row) });
  assert.match(column("anthropic").textContent, /个人 上次 72% · 20:56/);
  assert.match(column("anthropic").textContent, /机构 61%/);
  assert.match(column("google").textContent, /上次 72% · 20:56.*1,234,567/s);
  assert.match(column("google").textContent, /5 小时额度 87%/);
  assert.match(column("google").textContent, /7 天额度 · 5 小时额度 87%/, "the headline has the old number and its time already");
  assert.match(column("google").textContent, /654,321/);
  const restored = heroMatrix(t, { anthropic, google }, { before: all, rows: all.map(row => lost.includes(row)
    ? { ...row, observedAt: at(0), remainingPercent: 0 } : row) }).column;
  assert.match(restored("anthropic").textContent, /个人 已用完/);
  assert.match(restored("google").textContent, /已用完.*7 天额度/s);
});

test("hero matrix keeps OpenAI per-model USD on each model card and nowhere else", t => {
  t.mock.method(Date, "now", () => end);
  const model = (modelId, apiRefLeftUsd, apiRefRoundUsd, weightRatio) => ({
    modelId, leftTokens: 1000, roundTokens: 2000, apiRefLeftUsd, apiRefRoundUsd, weightRatio });
  const openai = { windowLabel: "7 天主窗", remainingPercent: 60, observedAt: at(0), resetsAt: at(300),
    apiRefLeftUsd: 1377, apiRefRoundUsd: 2295,
    models: [model("gpt-6.3-astra", 1377, 2295, 1), model("gpt-6.2-sol", 572, 954, 2.41)] };
  const split = heroMatrix(t, { openai });
  assert.equal(split.note("openai"), undefined, "the dollars stand on the model cards alone");
  assert.deepEqual(split.statuses("openai"), [
    "下次重置 明天 02:00\n余 $1,377 / 整轮 $2,295",
    "下次重置 明天 02:00\n余 $572 / 整轮 $954\n同等 API 金额，扣额度约为 Astra 的 2.41 倍",
  ]);
  assert.equal(split.hero.textContent.match(/按 API 价折算/g).length, 1, "what the dollars are is said once for the whole card");
  assert.doesNotMatch(split.hero.textContent, /\$3,249/, "per-model allowances are never summed");
  assert.doesNotMatch(split.hero.textContent, /(余|轮) \$|整轮\u00a0/u, "a line never ends between a word and its amount");
  openai.models[1] = model("gpt-6.2-sol", 1300, 2200, 1);
  assert.equal(heroMatrix(t, { openai }).note("openai"), undefined);
});

test("hero matrix shows Gemini 4 Neon API-equivalent USD on both window cards, not in the header", t => {
  t.mock.method(Date, "now", () => end);
  const win = (windowKind, windowLabel, apiRefLeftUsd, apiRefRoundUsd) => ({
    windowKind, windowLabel, poolLabel: "Gemini", remainingPercent: 76, observedAt: at(0), resetsAt: at(300),
    leftTokens: 1000, roundTokens: 2000, apiRefLeftUsd, apiRefRoundUsd });
  const { note, statuses } = heroMatrix(t, { google: {
    windows: [win("5h", "5 小时", 395, 440), win("weekly", "周窗", 1525, 2008)] } },
    { usage: [{ period: "48h", parts: [{ provider: "google", exact: 4321, coverage: "complete" }] }] });
  assert.equal(note("google"), "近 48 小时已用 4,321");
  assert.deepEqual(statuses("google"), [
    "下次重置 明天 02:00\n余 $1,525 / 整轮 $2,008",
    "下次重置 明天 02:00\n余 $395 / 整轮 $440",
  ]);
  assert.equal(heroMatrix(t, {}).note("google"), undefined, "no empty USD note without a reading");
});

test("the title line has the total of today that the usage strip has, with its time if it is older", t => {
  t.mock.method(Date, "now", () => end);
  const line = usage => heroMatrix(t, {}, { usage }).hero.querySelector(".v4-today")?.textContent;
  assert.equal(line([{ period: "today", exact: 4321, parts: [] }]), "今日 4,321 Token");
  assert.equal(line([{ period: "today", exact: 0, parts: [] }]), "今日 0 Token", "a real zero is a count");
  assert.equal(line([{ period: "today", exact: 4321, readAt: at(-65), parts: [] }]), "今日 4,321 Token · 19:55 的读数");
  assert.equal(line([{ period: "today", exact: null, parts: [] }, { period: "yesterday", exact: 9, parts: [] }]), undefined);
});

function periodData(period, exact, parts) {
  const midnight = new Date().toISOString().slice(0, 10) + "T00:00:00Z";
  return { period, from: midnight, to: midnight, exact, coverage: "complete", openaiEstimatedDelta: 4,
    parts: ["openai", "anthropic", "google", "deepseek"].map((provider, i) => ({ provider, exact: parts[i] })) };
}

test("daily proportion bars use exact provider values only, keeping zero, unknown and inconsistent totals distinct", t => {
  const { ctx, doc } = fixtures(t);
  cardContext(ctx);
  const usage = doc.createElement("section");
  ctx.panel.usage = [periodData("today", 180, [130, 40, 7, 3]), periodData("yesterday", 15, [0, 10, 5, 0])];
  let handle = v4.usageSummary(usage, ctx);
  t.after(() => handle.dispose());
  const days = usage.querySelector(".v4-daily").querySelectorAll(".ts-usage-card");
  for (const [i, card] of days.entries()) {
    const bar = card.querySelector(".v4-proportions");
    assert.ok(bar, "valid four-provider day should have a proportion bar: " + card.textContent);
    assert.equal(card.querySelector(".ts-provider-list").previousElementSibling, bar);
    assert.equal(bar.getAttribute("aria-hidden"), "true");
    assert.deepEqual(bar.children.map(el => el.dataset.provider), ["openai", "anthropic", "google", "deepseek"]);
    assert.deepEqual(bar.children.map(el => el.style.backgroundColor),
      ["var(--series-openai)", "var(--series-anthropic)", "var(--series-google)", "var(--series-deepseek, #5186f8)"]);
    assert.deepEqual(bar.children.map(el => el.style.flexGrow), i ? ["0", "10", "5", "0"] : ["130", "40", "7", "3"]);
    assert.equal(card.querySelector(".ts-usage-delta").textContent, "+估 4");
  }
  handle.dispose();
  ctx.panel.usage = [periodData("today", 0, [0, 0, 0, 0]), periodData("yesterday", 15, [null, 10, 5, 0])];
  handle = v4.usageSummary(usage, ctx);
  assert.equal(usage.querySelectorAll(".v4-proportions").length, 0);
  assert.equal(usage.querySelector(".ts-usage-value").textContent, "0");
  assert.match(usage.querySelector('[data-period="yesterday"]').textContent, /未核/);
  handle.dispose();
  ctx.panel.usage = [periodData("today", 181, [130, 40, 7, 3])];
  handle = v4.usageSummary(usage, ctx);
  assert.equal(usage.querySelector(".v4-proportions"), null);
});

test("all three long cards stay compact; pinned details remount with fresh data and remain inside the usage slot", t => {
  const { ctx, doc } = fixtures(t);
  cardContext(ctx);
  const usage = doc.createElement("section");
  usage.id = "ov-r1b";
  doc.body.append(usage);
  ctx.format.formatTokens = n => n.toExponential(1);
  const periods = ["7d", "30d", "all"];
  ctx.panel.header = { bootId: "boot", scopeEpoch: 1, snapshotSeq: 1 };
  ctx.panel.usage = periods.map((key, i) => periodData(key, 1000177 + i, [1000130 + i, 40, 7, 0]));
  let handle = v4.usageSummary(usage, ctx);
  t.after(() => handle.dispose());
  const buttons = () => usage.querySelectorAll("button[data-period]");
  const popup = () => usage.querySelector(".v4-pop");
  function expanded(period) {
    for (const button of buttons()) {
      const active = button.dataset.period === period;
      assert.equal(button.getAttribute("aria-expanded"), String(active));
      assert.equal(button.getAttribute("data-open"), active ? "" : null);
    }
    assert.equal(popup().matches(":popover-open"), Boolean(period));
  }
  let bounds = { left: 470, right: 990 };
  usage.getBoundingClientRect = () => bounds;
  const pop = popup();
  pop.getBoundingClientRect = () => ({ width: Math.min(332, parseFloat(pop.style.maxWidth)), height: 180 });
  assert.deepEqual(buttons().map(b => b.dataset.period), periods);
  expanded(null);
  for (const [i, button] of buttons().entries()) {
    assert.equal(button.querySelectorAll(".ts-usage-exact").length, 0);
    const exact = ctx.format.number(ctx.panel.usage[i].exact);
    assert.ok(button.getAttribute("aria-label").includes(exact));
    button.getBoundingClientRect = () => ({ left: 486 + i * 166, width: 156, top: 380, bottom: 505 });
    fire(usage, "pointerover", { target: button, pointerType: "mouse" });
    expanded(periods[i]);
    assert.ok(pop.textContent.includes(exact));
    const left = parseFloat(pop.style.left);
    assert.ok(left >= bounds.left && left + pop.getBoundingClientRect().width <= bounds.right);
  }
  bounds = { left: 24, right: 304 };
  fire(doc.defaultView, "resize");
  assert.ok(parseFloat(pop.style.left) >= bounds.left);
  assert.ok(parseFloat(pop.style.left) + pop.getBoundingClientRect().width <= bounds.right);
  const pinned = buttons()[1];
  pinned.focus();
  fire(usage, "click", { target: pinned });
  fire(usage, "pointerover", { target: buttons()[0] });
  expanded("30d");
  ctx.panel = { ...ctx.panel, header: { ...ctx.panel.header, snapshotSeq: 2 },
    usage: [periodData("30d", 2000178, [2000131, 40, 7, 0])] };
  handle.dispose();
  expanded(null);
  handle = v4.usageSummary(usage, ctx);
  expanded("30d");
  assert.notEqual(doc.activeElement, pinned);
  assert.equal(doc.activeElement, buttons()[1]);
  assert.deepEqual(doc.activeElement.focusOptions, { preventScroll: true });
  assert.match(popup().textContent, /2,000,178/);
  fire(usage, "pointerout", { target: buttons()[1], relatedTarget: doc.body });
  expanded("30d");
  fire(usage, "click", { target: buttons()[1] });
  expanded(null);
  fire(usage, "click", { target: buttons()[2] });
  expanded("all");
  handle.deactivate();
  expanded(null);
  handle.dispose();
  handle = v4.usageSummary(usage, ctx);
  expanded(null);
});

const read = file => readFileSync(new URL(file, variant), "utf8");
function checkHoverParity(source, file) {
  const lines = source.split(/\r?\n/);
  for (const [index, line] of lines.entries()) {
    const target = line.match(/(\w+)\.addEventListener\(\s*["']pointerover["']/)?.[1];
    if (!target) continue;
    const adjacent = lines.slice(Math.max(0, index - 30), index + 31).join("\n");
    assert.match(adjacent, new RegExp(target + String.raw`\.addEventListener\(\s*["'](?:focusin|keydown)["']`), file);
    assert.match(adjacent, new RegExp(target + String.raw`\.addEventListener\(\s*["']click["']`), file);
  }
}

test("V4 source parity: no native tooltip, hidden content, fabricated zero, synthetic capacity, or mouse-only reveal", t => {
  const files = readdirSync(variant).filter(file => /\.(?:js|css)$/.test(file));
  const bannedWords = [["主导", "时段"], ["纯", "段"], ["单模型", "段"]].map(parts => parts.join(""));
  for (const file of files) {
    const source = read(file);
    assert.doesNotMatch(source, /\btitle\s*=|setAttribute\(\s*["']title["']/, file);
    assert.doesNotMatch(source, /display\s*:\s*none|visibility\s*:\s*hidden|\.hidden\s*=\s*true|style\.display\s*=\s*["']none/i, file);
    assert.doesNotMatch(source, /\?\?\s*0\b|\b(?:usedPercent|remainingPercent)\s*\|\|\s*0\b/, file);
    assert.doesNotMatch(source, /(?:remaining|full|capacity)Tokens\s*\+|\b(?:total|combined)(?:Remaining|Capacity)|(?:合计|总计)\s*(?:剩余可用|整轮可用|可用容量)/i, file);
    assert.doesNotMatch(source, /\bauth\s*\.\s*label\b|\.startsWith\(\s*["']gemini/i, file);
    assert.doesNotMatch(source, /\.innerHTML\s*=\s*["']\s*["']|\.replaceChildren\(\s*\)|\bsetTimeout\s*\(/, file);
    assert.ok(bannedWords.every(word => !source.includes(word)), file);
    if (file.endsWith(".js")) {
      checkHoverParity(source, file);
      continue;
    }
    const css = source.replace(/\/\*[\s\S]*?\*\//g, "");
    for (const [, selectors, block] of css.matchAll(/([^{};]+)\{([^{}]*)\}/g)) {
      if (!selectors.includes(":hover") || !/\b(?:opacity|display|visibility|max-height|pointer-events)\s*:/.test(block)) continue;
      assert.match(selectors, /:focus-visible/, file);
      assert.match(selectors, /\[aria-expanded\s*=\s*["']true["']\]/, file);
    }
  }
  return t.test("W1/W2/W3 vocabulary is identical", () => {
    const vocabulary = ["5 小时额度", "7 天额度", "Opus 7 天额度", "Fable 7 天额度",
      "OAuth 应用 7 天额度", "Cowork 7 天额度", "Sonnet 7 天额度",
      "专属 7 天额度", "池名待方案 B 读数", "实例 "];
    const chartSource = read("charts-wiring.js");
    for (const word of vocabulary) assert.ok(chartSource.includes(word), "charts: " + word);
    for (const file of ["provider-views.js"]) {
      const source = read(file);
      assert.match(source, /"claude-opus-5-6"\s*:\s*"opus"/, file);
      assert.match(source, /"claude-fable-5-2"\s*:\s*"fable"/, file);
      for (const word of vocabulary) assert.ok(source.includes(word), file + ": " + word);
    }
  });
});

const sample = (m, usedPercent, gap = null, until = 60) =>
  ({ at: at(m), usedPercent, gap, resetAt: until == null ? null : at(until) });

// Send the same observations through each public packet shape and the actual shared renderer.
function quotaPlot(t, prefix, provider, points, others = []) {
  const { ctx, pair, bus, calls } = fixtures(t);
  const rows = [{ points }, ...others].map(({ points, scopeKey = "one" }, i) => ({
    provider, scopeKey, poolKey: "pool" + i, points, reasons: [], pool: { windowSeconds: 18000 },
  }));
  ctx.rangeState.quotaData = ctx.panel.history = prefix === "ov" ? rows : [];
  if (prefix === "an") {
    ctx.schemeB.accounts[0].history = points.map(p => ({
      poolKey: "five", scope: "five_hour", source: "desktop", observedAt: p.at,
      state: p.gap ?? "observed", usedPercent: p.usedPercent, resetAt: p.resetAt,
    }));
  } else if (prefix === "gg") {
    ctx.agObs.pools = rows.map(row => ({
      ...row.pool, poolKey: row.poolKey, instanceKey: row.scopeKey,
      history: row.points.map(p => ({
        checkedAt: p.at, resetAt: p.resetAt, remainingPercent: p.usedPercent == null ? null : 100 - p.usedPercent,
        state: p.gap === "conflict" ? "conflict" : p.usedPercent == null ? "missing" : p.resetAt ? "observed" : "no_reset",
      })),
      transitions: row.points.slice(1).map((p, i) => {
        const prev = row.points[i];
        return { from: prev.at, to: p.at, kind: p.gap === "gap" || prev.usedPercent == null || p.usedPercent == null
          || !prev.resetAt || !p.resetAt ? "gap" : prev.resetAt !== p.resetAt ? "reset_changed" : "flat" };
      }),
    }));
  }
  const { slots: [slot] } = pair(prefix);
  function read(m, index = 0) {
    bus.emit("probe", end + m * minute);
    const entry = reading(slot).querySelectorAll(".ts-chart-reading")[index];
    assert.ok(frame(slot).getAttribute("aria-valuetext").includes(entry.textContent));
    return entry.querySelector(".ts-readout-val").textContent + entry.querySelector(".ts-readout-meta").textContent;
  }
  function separate(markers = 0) {
    assert.equal(slot.querySelector(".quota-history-line").getAttribute("d"), "");
    assert.equal(slot.querySelectorAll(".ts-bridge-path").length, 0);
    assert.equal(slot.querySelectorAll(".quota-reset-marker").length, markers);
  }
  return { read, separate, slot, series: calls[0].series };
}

for (const used of [30, 40]) {
  test("OpenAI keeps both accounts' observations without joining a switch to " + (100 - used) + "%", t => {
    for (const edge of [{ gap: "gap" }, { breakBefore: true }]) {
      const { read, separate } = quotaPlot(t, "ov", "openai", [sample(-40, 30), { ...sample(-20, used), ...edge }]);
      assert.deepEqual([-40, -30, -20].map(m => read(m)), ["70%", "暂无", 100 - used + "%"]);
      separate();
    }
  });
}

test("an unverified OpenAI record past its deadline reads as expired, not reset, beside a verified reset at that instant", t => {
  // Between the two local readings only the verified account was read, after both deadlines had passed.
  const { read, slot, series } = quotaPlot(t, "ov", "openai",
    [sample(-40, 80, null, -35), { ...sample(-30, 0, "reset", 270), reset: true }],
    [{ scopeKey: "legacy", points: [sample(-40, 30, null, -35), { ...sample(-20, 10, "reset", 280), reset: true }] }]);
  assert.deepEqual([-40, -33, -30].map(m => read(m)), ["20%", "已重置", "100% · 重置"]);
  assert.deepEqual(slot.querySelectorAll(".quota-reset-marker").map(m => m.getAttribute("aria-label")),
    [series[0].label + " · 重置"]);
  assert.match(reading(slot).querySelectorAll(".ts-readout-label")[1].textContent, /本机记录（账户未核实）/);
  // A passed deadline does not prove that this account was reset.
  assert.deepEqual([-40, -38, -33, -30, -20].map(m => read(m, 1)), ["70%", "暂无", "已到期", "已到期", "90%"]);
});

for (const prefix of ["ov", "an"]) {
  test(prefix + " Claude distinguishes conflicting, inactive and missing percentages between equal readings", t => {
    for (const [gap, used, expected] of [["conflict", null, "冲突"], ["inactive", 0, "未生效"],
      ["inactive", null, "未生效"], ["inactive", 8, "92%"], ["inactive", 100, "0%"], ["missing_percent", null, "50%"]]) {
      const { read, separate } = quotaPlot(t, prefix, "anthropic",
        [sample(-40, 50), sample(-30, used, gap), sample(-20, 50)]);
      assert.equal(read(-30), expected);
      if (!expected.endsWith("%")) separate();
    }
  });
  test(prefix + " Claude plots real inactive usage, including exhaustion, without inventing an unused balance", t => {
    const { read } = quotaPlot(t, prefix, "anthropic", [
      sample(-40, 0), sample(-30, 8, "inactive"), sample(-20, 100, "inactive"), sample(-10, 0, "inactive"),
    ]);
    assert.deepEqual([-40, -30, -20, -10].map(m => read(m)), ["100%", "92%", "0%", "未生效"]);
  });
}

test("a Claude reset does not turn an inactive zero into a balance", t => {
  const { read, separate } = quotaPlot(t, "ov", "anthropic", [
    sample(-40, 42, null, -35), { ...sample(-30, 0, "inactive", 240), reset: true },
  ]);
  assert.equal(read(-40), "58%");
  assert.equal(read(-30), "未生效 · 重置");
  separate(1);
});

test("old Claude reset tags straddling a three-second clock correction keep one continuous window", t => {
  const { read, slot } = quotaPlot(t, "ov", "anthropic", [
    sample(-40, 45, null, -30 - 1 / 60), sample(-30, 46, "reset", -30 + 2 / 60),
  ]);
  assert.equal(read(-30), "54%");
  assert.equal(read(-35), "55%");
  assert.equal(slot.querySelectorAll(".quota-reset-marker").length, 0);
  assert.equal(slot.querySelectorAll(".ts-bridge-path").length, 0);
});

for (const prefix of ["ov", "gg"]) {
  test(prefix + " Google preserves a conflict through a gap, but ordinary missing percentages still bridge", t => {
    for (const [state, expected] of [["conflict", "冲突"], ["missing", "50%"]]) {
      const { read, separate } = quotaPlot(t, prefix, "google",
        [sample(-40, 50), sample(-30, null, state, null), sample(-20, 50, "gap")]);
      assert.equal(read(-30), expected);
      if (state === "conflict") separate();
    }
  });
  test(prefix + " Google stops at the last check of this instance, including an absent pool's return without a value", t => {
    for (const back of [[], [sample(-25, null, "missing")]]) {
      const { read, separate } = quotaPlot(t, prefix, "google",
        [sample(-40, 100), ...back, sample(-20, 100, "gap")],
        [{ points: [sample(-30, 17), sample(-10, null, "missing")] }]);
      assert.deepEqual([-40, -30, -20, -10].map(m => read(m)), ["0%", "暂无", "0%", "暂无"]);
      assert.equal(read(-30, 1), "83%");
      separate();
    }
  });
  test(prefix + " Google does not retire or split another instance's real zero", t => {
    const { read } = quotaPlot(t, prefix, "google", [sample(-40, 100), sample(-20, 100, "gap")],
      [{ scopeKey: "another", points: [sample(-30, 17), sample(-10, 19)] }]);
    assert.deepEqual([read(-30), read(-10)], ["0%", "0%"]);
  });
}

for (const [prefix, provider] of [["an", "anthropic"], ["gg", "google"], ["ov", "anthropic"], ["ov", "google"]]) {
  test(prefix + " " + provider + " does not carry a reading past two expired deadlines three minutes apart", t => {
    const { read, separate } = quotaPlot(t, prefix, provider, [sample(-40, 50, null, -38), sample(-30, 70, null, -35)]);
    assert.deepEqual([-40, -33, -30].map(m => read(m)), ["50%", "已重置", "30%"]);
    separate();
  });
  for (const used of [50, 70]) {
    test(prefix + " " + provider + " does not connect windows ending at " + (100 - used) + "%", t => {
      const { read, separate } = quotaPlot(t, prefix, provider, [sample(-40, 50, null, -35), sample(-30, used)]);
      assert.deepEqual([-40, -33, -30].map(m => read(m)), ["50%", "已重置", 100 - used + "%"]);
      separate();
    });
  }
  test(prefix + " " + provider + " keeps the last measured deadline through missing or untimed readings", t => {
    const { read, slot } = quotaPlot(t, prefix, provider, [
      sample(-60, 50, null, -35), sample(-50, 50, null, null),
      sample(-45, null, provider === "google" ? "missing" : "missing_percent"), sample(-30, 50),
    ]);
    assert.equal(read(-50), "50%");
    assert.equal(read(-45), "暂无");
    assert.equal(read(-30), "50%");
    assert.equal(slot.querySelectorAll(".ts-bridge-path").length, 0);
  });
}

test("a remounted v4 chart follows the selected pool and instant through refresh, Escape and blur", t => {
  const { ctx, doc, pair } = fixtures(t);
  const row = (poolKey, used) => ({ provider: "openai", poolKey, scopeKey: "one", points: [sample(-40, used), sample(-20, 40)] });
  ctx.rangeState.quotaData = [row("primary", 10), row("secondary", 25)];
  const { slots: [slot, peer], handles, mount } = pair("ov");
  let handle = handles[0];
  function redraw(used) {
    ctx.rangeState.quotaData = [row("secondary", used), row("primary", 10)];
    handle.dispose();
    handle = mount(0);
  }
  frame(slot).focus();
  const key = key => fire(frame(slot), "keydown", { key });
  key("Home");
  key("ArrowUp");
  assert.match(frame(slot).getAttribute("aria-valuetext"), /20:20.*7 天额度 75%/);
  redraw(26);
  assert.equal(doc.activeElement, frame(slot));
  assert.match(frame(slot).getAttribute("aria-valuetext"), /20:20.*7 天额度 74%.*5 小时额度 90%/);
  assert.match(frame(peer).getAttribute("aria-valuetext"), /20:20/);
  key("Escape");
  for (const usage of [27, 28]) {
    redraw(usage);
    assert.equal(doc.activeElement, frame(slot));
    for (const chart of [slot, peer]) {
      assert.equal(reading(chart).hidden, true);
      assert.equal(frame(chart).getAttribute("aria-valuetext"), null);
      assert.equal(state(chart), "idle");
    }
  }
  key("Home");
  redraw(29);
  rangeButton(slot, "7d").focus();
  redraw(30);
  assert.equal(doc.activeElement, rangeButton(slot, "7d"));
  assert.ok(reading(slot).hidden && reading(peer).hidden);
});

for (const [source, focused] of [["quota", false], ["flow", false], ["flow", true]]) {
  test("stationary " + source + " pointer survives a quota remount with focus on " + (focused ? "quota" : "body"), t => {
    const { ctx, doc, pair } = fixtures(t);
    const { slots: [quota, flow], handles, mount } = pair("ov");
    const from = source === "quota" ? quota : flow;
    const redraw = () => {
      handles[0].dispose();
      handles[0] = mount(0);
    };
    const hover = () => fire(frame(from), "pointermove", { pointerType: "mouse", clientX: from === quota ? 10 + 600 * 47 / 48 : 310 });
    if (focused) frame(quota).focus();
    hover();
    assert.match(reading(quota).textContent, /20:30.*91%/);
    const [row] = ctx.rangeState.quotaData;
    ctx.rangeState.quotaData = [{ ...row, points: [sample(-30, 100)] }];
    redraw();
    assert.equal(doc.activeElement, focused ? frame(quota) : doc.body);
    for (const slot of [quota, flow]) {
      assert.equal(state(slot), "active");
      assert.ok(visible(slot) && !reading(slot).hidden);
      const expected = slot === quota ? /20:30.* 0%/ : /20:30.* 0/;
      assert.match(reading(slot).textContent, expected);
      assert.match(frame(slot).getAttribute("aria-valuetext"), expected);
    }
    fire(frame(from), "pointerleave", { pointerType: "mouse" });
    redraw();
    assert.ok(reading(quota).hidden && reading(flow).hidden);
    hover();
    if (focused) fire(frame(quota), "keydown", { key: "Escape" });
    else ctx.rangeState.quotaData = [{ ...row, scopeKey: "other" }];
    redraw();
    assert.ok(reading(quota).hidden && reading(flow).hidden);
  });
}

test("staggered v4 flow remount links the selected bucket start and follows an exact quota instant", t => {
  const { ctx, pair, subscribe } = fixtures(t), events = [];
  t.after(subscribe(e => events.push(e)));
  const chosen = end - 30 * minute;
  const row = (provider, offset, value) => ({ provider, bucketSeconds: 60,
    buckets: [7, value, 8].map((exact, i) => {
      const from = chosen + offset + (i - 1) * minute;
      return { from: new Date(from).toISOString(), to: new Date(from + minute).toISOString(), exact };
    }) });
  const held = row("anthropic", 0, 42);
  ctx.rangeState.flowData = [row("openai", 0, 900), held];
  const { slots: [quota, flow], handles, mount } = pair("ov");
  const remount = offset => {
    ctx.rangeState.flowHeader = { asOf: new Date(end + offset).toISOString() };
    ctx.rangeState.flowData = [held, row("openai", offset, 900)];
    handles[1].dispose();
    handles[1] = mount(1);
  };
  fire(frame(flow), "pointermove", { pointerType: "mouse", clientX: 310 });
  remount(15001);
  assert.match(frame(flow).getAttribute("aria-valuetext"), /OpenAI 900.*Anthropic 42/);
  assert.deepEqual(events.at(-1), { sourceId: "ov-flow", atMs: chosen + 15001 });
  assert.equal(cross(flow).getAttribute("x1"), "450.00");
  assert.equal(cross(quota).getAttribute("x1"), (900 * (day - 30 * minute + 15001) / day).toFixed(2));
  fire(frame(quota), "pointermove", { pointerType: "mouse", clientX: 10 + 600 * 47 / 48 });
  remount(18000);
  assert.deepEqual(events.at(-1), { sourceId: "ov-quota", atMs: chosen });
  assert.match(frame(flow).getAttribute("aria-valuetext"), /OpenAI 7/);
  fire(frame(flow), "keydown", { key: "Escape" });
  remount(19000);
  assert.ok(reading(flow).hidden && reading(quota).hidden);
});

test("v4 flow returns from a held series and keeps both cursors on the same bucket across remount", t => {
  const { ctx, pair, doc } = fixtures(t);
  const rows = time => wirePacket(bootstrap, { at: time, googleBucket: 60 }).views.overview.tokenFlow;
  ctx.rangeState.flowData = rows(end);
  const held = ctx.rangeState.flowData[1];
  for (const [i, b] of held.buckets.entries()) b.exact = i + 12;
  const { slots: [quota, flow], handles, mount } = pair("ov");
  const remount = () => {
    handles.forEach(handle => handle.dispose());
    handles[0] = mount(0);
    handles[1] = mount(1);
  };
  const key = key => fire(doc.activeElement, "keydown", { key });
  const read = () => frame(flow).getAttribute("aria-valuetext");
  const cursors = () => [read(), cross(flow).getAttribute("x1"), cross(quota).getAttribute("x1")];
  frame(flow).focus();
  key("Home");
  for (let i = 0; i < 3; i++) key("PageDown");
  key("ArrowUp");
  assert.match(read(), /20:30[^；]*；Anthropic 42；/);

  const [current, , google] = rows(end + 15000);
  current.buckets[28].exact = 3;
  current.buckets[29].exact = 7;
  Object.assign(current.buckets[30], { exact: null, gap: "no_coverage" });
  ctx.rangeState.quotaHeader = ctx.rangeState.flowHeader = { asOf: at(.25) };
  ctx.rangeState.flowData = [current, google, held];
  remount();
  assert.match(read(), /^[^；]+；Anthropic 42；/);
  key("ArrowDown");
  assert.match(read(), /^[^；]+；Google /);
  key("ArrowDown");
  const picked = cursors();
  assert.match(picked[0], /^[^；]+；OpenAI (7|暂无)；/);
  remount();
  assert.ok(visible(flow) && visible(quota));
  assert.deepEqual(cursors(), picked);
  const gap = picked[0].includes("OpenAI 暂无");
  key("ArrowLeft");
  assert.match(read(), gap ? /20:30；OpenAI 7；.*Anthropic 42/ : /20:29；OpenAI 3；/);
  key("ArrowLeft");
  assert.match(read(), gap ? /20:29；OpenAI 7；/ : /20:28；OpenAI 3；/);
  key("ArrowRight"); key("ArrowRight");
  assert.deepEqual(cursors(), picked);
  if (!gap) { key("ArrowRight"); key("ArrowRight"); }
  assert.match(read(), /20:30；OpenAI 暂无；/);
});

test("a focused quota chart restores its linked flow when both provider charts remount", t => {
  const { ctx, doc } = fixtures(t);
  cardContext(ctx);
  const root = providerRoot(doc, "an"), view = v4.anthropicView(root, ctx);
  t.after(() => view.dispose());
  view.render("switch");
  const quota = root.querySelector("#an-r2a"), flow = root.querySelector("#an-r2b");
  frame(quota).focus();
  fire(frame(quota), "keydown", { key: "ArrowLeft" });
  assert.match(frame(flow).getAttribute("aria-valuetext"), /20:32/);
  ctx.schemeB.header = { asOf: at(1) };
  view.render("refresh");
  assert.equal(doc.activeElement, frame(quota));
  for (const slot of [quota, flow]) {
    assert.equal(state(slot), "active");
    assert.match(frame(slot).getAttribute("aria-valuetext"), /20:32/);
  }
  fire(frame(quota), "keydown", { key: "Escape" });
  assert.ok(reading(quota).hidden && reading(flow).hidden);
});

test("Escape on focused flow dismisses a quota hover that rolled outside the flow window", t => {
  const { ctx, doc } = fixtures(t);
  cardContext(ctx);
  const root = providerRoot(doc, "an"), view = v4.anthropicView(root, ctx);
  t.after(() => view.dispose());
  view.render("switch");
  const quota = root.querySelector("#an-r2a"), flow = root.querySelector("#an-r2b");
  function refresh(offset) {
    const previous = frame(flow);
    ctx.schemeB.header = { asOf: at(offset) };
    view.render("refresh");
    assert.ok(frame(flow) !== previous && doc.activeElement === frame(flow));
  }
  function assertClosed() {
    for (const slot of [quota, flow]) {
      assert.equal(state(slot), "idle");
      assert.ok(reading(slot).hidden && !visible(slot));
      assert.equal(frame(slot).getAttribute("aria-valuetext"), null);
    }
  }
  frame(flow).focus();
  fire(frame(quota), "pointermove", { pointerType: "mouse", clientX: 10 + 600 * 47 / 48 });
  assert.match(reading(flow).textContent, /20:30.* 0/);
  refresh(31);
  assert.match(reading(quota).textContent, /20:30.*94%/);
  assert.equal(state(flow), "outside");
  assert.ok(reading(flow).hidden && !visible(flow));
  assert.equal(frame(flow).getAttribute("aria-valuetext"), null);
  assert.ok(fire(frame(flow), "keydown", { key: "Escape" }).defaultPrevented);
  assertClosed();
  refresh(32);
  assertClosed();
});

for (const [prefix, provider] of [["an", "anthropic"], ["gg", "google"], ["ov", "anthropic"], ["ov", "google"]]) {
  test(prefix + " " + provider + " stops an untimed last reading at its window deadline", t => {
    const { read } = quotaPlot(t, prefix, provider, [sample(-50, 70, null, -30), sample(-40, 70, null, null)]);
    assert.deepEqual([-40, -31, -30].map(m => read(m)), ["30%", "30%", "已重置"]);
  });
}

for (const prefix of ["ov", "gg"]) {
  test(prefix + " Google keeps an idle rolling window together but does not span an entire untimed window", t => {
    const idle = quotaPlot(t, prefix, "google", [sample(-540, 0, null, -240), sample(-480, 0, "gap", -180)]);
    assert.equal(idle.read(-510), "100%");
    const expired = quotaPlot(t, prefix, "google", [sample(-610, 0, null, null), sample(-225, 0, "gap", null)]);
    assert.equal(expired.read(-360), "暂无");
    expired.separate();
  });
}

test("Google uses the independent day cutoff for projected history and the native clock for an empty projection", t => {
  const { ctx, pair, calls } = fixtures(t);
  ctx.panel.header = { asOf: at(-50) };
  ctx.panel.historyHeader = { asOf: at(-10) };
  ctx.panel.history = [{ ...ctx.panel.history[1], points: [sample(-20, 100), sample(-10, 0)] }];
  ctx.agObs.pools = [{
    instanceKey: "opaque-google", poolKey: "native", groupName: "原生组",
    history: [-40, -30].map(m => ({ checkedAt: at(m), state: "observed", remainingPercent: 63, resetAt: at(60) })),
    transitions: [{ from: at(-40), to: at(-30), kind: "flat" }],
  }];
  const { slots: [slot], handles, mount } = pair("gg");
  assert.equal(calls[0].endMs, end - 10 * minute);
  assert.deepEqual(calls[0].series[0].points.map(p => p.remainingPercent), [0]);
  ctx.panel.historyHeader = { asOf: at(-50) };
  ctx.panel.history = [{ provider: "google", scopeKey: null, poolKey: null, reasons: ["no_history"], points: [] }];
  handles[0].dispose();
  mount(0);
  assert.equal(calls.at(-1).endMs, end);
  fire(frame(slot), "keydown", { key: "End" });
  assert.match(frame(slot).getAttribute("aria-valuetext"), /20:30.*原生组 63%/);
});

for (const other of [true, false]) {
  test("Google ignores checks at the day cutoff when determining " + (other ? "pool absence" : "the last deadline"), t => {
    const { ctx, pair, calls, bus } = fixtures(t);
    const row = ctx.panel.history[1];
    ctx.panel.header = { asOf: at(5) };
    ctx.panel.historyHeader = { asOf: at(-10) };
    const points = [sample(-50, 100, null, other ? 60 : -25), sample(-40, 100, null, other ? 60 : null)];
    const edge = sample(-10, 10, null, 90);
    ctx.panel.history = [{ ...row, points: other ? points : [...points, edge] },
      { ...row, poolKey: "other", points: other ? [edge] : [] }];
    const { slots: [slot] } = pair("gg");
    assert.deepEqual(calls[0].series.map(line => line.points.length), [2, 0]);
    bus.emit("probe", end - 20 * minute);
    const cell = reading(slot).querySelector(".ts-chart-reading");
    assert.equal(cell.querySelector(".ts-readout-val").textContent, other ? "0%" : "已重置");
    assert.ok(frame(slot).getAttribute("aria-valuetext").includes(cell.textContent));
  });
}

test("a new day packet corrects a stationary Google hover and keeps both charts linked without focus", t => {
  const { ctx, doc } = fixtures(t);
  cardContext(ctx);
  const row = ctx.panel.history[1];
  ctx.panel.historyHeader = { asOf: at(-10), snapshotSeq: 1 };
  ctx.panel.history = [{ ...row, points: [sample(-30, 10)] }];
  const root = providerRoot(doc, "gg"), view = v4.googleView(root, ctx);
  t.after(() => view.dispose());
  view.render("switch");
  const quota = root.querySelector("#gg-r2a"), flow = root.querySelector("#gg-r2b");
  fire(frame(quota), "pointermove", { pointerType: "mouse", clientX: 10 + 600 * (1 - 20 / 1440) });
  assert.match(reading(quota).textContent, /20:30.*90%/);
  ctx.panel.historyHeader = { asOf: at(-10), snapshotSeq: 2 };
  ctx.panel.history = [{ ...row, points: [sample(-30, 100)] }];
  view.render("refresh");
  assert.equal(doc.activeElement, doc.body);
  assert.match(reading(quota).textContent, /20:30.* 0%/);
  assert.match(reading(flow).textContent, /20:30.* 0/);
  assert.ok([quota, flow].every(slot => state(slot) === "active" && visible(slot)));
  fire(frame(flow), "pointermove", { pointerType: "mouse", clientX: 310 });
  ctx.panel.historyHeader = { asOf: at(-10), snapshotSeq: 3 };
  ctx.panel.history = [{ ...row, scopeKey: "other", points: [sample(-30, 90)] }];
  view.render("refresh");
  assert.ok(reading(quota).hidden && reading(flow).hidden);
});

test("Google redraws for a new day packet alone and reuses its charts across identical readings and ledger-only changes", t => {
  const { ctx, doc, calls } = fixtures(t);
  cardContext(ctx);
  const row = ctx.panel.history[1];
  ctx.panel.header = { asOf: at(-50) };
  ctx.panel.historyHeader = { asOf: at(-50), snapshotSeq: 1 };
  ctx.panel.history = [{ ...row, points: [sample(-55, 36)] }];
  const root = providerRoot(doc, "gg"), view = v4.googleView(root, ctx);
  t.after(() => view.dispose());
  view.render("switch");
  const slot = root.querySelector("#gg-r2a");
  const first = frame(slot);
  ctx.panel.historyHeader = { asOf: at(-10), snapshotSeq: 2 };
  ctx.panel.history = [{ ...row, points: [sample(-55, 36), sample(-20, 100)] }];
  view.render("refresh");
  const updated = frame(slot);
  assert.ok(updated !== first, "a new history packet replaces the old chart");
  assert.equal(calls.at(-2).endMs, end - 10 * minute);
  fire(updated, "keydown", { key: "End" });
  assert.match(updated.getAttribute("aria-valuetext"), /20:40.* 0%/);
  ctx.panel.historyHeader = { ...ctx.panel.historyHeader };
  view.render("refresh");
  ctx.panel.header = { asOf: at(-5) };
  view.render("refresh");
  assert.ok(frame(slot) === updated, "the same history does not remount the chart");
  assert.equal(calls.length, 4);
});

test("v4 overview single-provider flow uses that series' own cutoff, keeps shared axes, zeros, explicit gaps and combined mode", t => {
  const whole = Date.parse("2026-12-13T19:00:00Z");
  const googleEnd = whole - 3 * minute - 24000;
  const anthropicEnd = whole - 2 * minute;
  t.mock.method(Date, "now", () => whole + 5 * hour);
  const { ctx, calls, pair } = fixtures(t);
  const rows = ms => wirePacket(bootstrap, { at: ms, googleBucket: 60 }).views.overview.tokenFlow;
  const google = rows(googleEnd).find(row => row.provider === "google");
  Object.assign(google.buckets.at(-1), { exact: null, gap: "no_coverage" });
  google.buckets.at(-2).exact = 0;
  google.buckets.at(-3).exact = 420;
  const anthropic = rows(anthropicEnd).find(row => row.provider === "anthropic");
  const openai = rows(whole).find(row => row.provider === "openai");
  const wholeHeader = { asOf: new Date(whole).toISOString() };
  ctx.panel.header = ctx.rangeState.quotaHeader = ctx.rangeState.flowHeader = wholeHeader;
  ctx.rangeState.flowData = [openai, anthropic, google];
  const { slots: [quota, flow], handles, mount } = pair("ov");
  const caption = () => flow.querySelector(".glance-caption").textContent;

  assert.match(caption(), /截至 12\/13 19:00/);
  assert.equal(calls[1].startMs, whole - hour);
  assert.equal(calls[1].endMs, whole);
  assert.equal(flow.children.length, 4);

  fire(flow.querySelector('button[data-filter="google"]'), "click");
  assert.match(caption(), /截至 12\/13 18:56/);
  assert.doesNotMatch(caption(), /截至 12\/13 19:00/);

  handles[1].dispose();
  handles[1] = mount(1);
  assert.match(caption(), /截至 12\/13 18:56/);
  assert.doesNotMatch(caption(), /截至 12\/13 19:00/);
  assert.equal(calls.at(-1).startMs, whole - hour);
  assert.equal(calls.at(-1).endMs, whole);
  fire(frame(flow), "keydown", { key: "End" });
  assert.match(frame(flow).getAttribute("aria-valuetext"), /18:55–18:56；Google 暂无/);
  assert.equal(cross(flow).getAttribute("x1"), (900 * (googleEnd - minute - (whole - hour)) / hour).toFixed(2));
  assert.equal(state(quota), "active");
  fire(frame(flow), "keydown", { key: "ArrowLeft" });
  assert.match(frame(flow).getAttribute("aria-valuetext"), /18:54–18:55；Google 0/);

  fire(flow.querySelector('button[data-filter="anthropic"]'), "click");
  assert.match(caption(), /截至 12\/13 18:58/);
  fire(flow.querySelector('button[data-filter="all"]'), "click");
  assert.match(caption(), /截至 12\/13 19:00/);

  const midnight = Date.parse("2026-12-14T00:00:15Z");
  const beforeMidnight = Date.parse("2026-12-13T23:59:00Z");
  ctx.panel.header = ctx.rangeState.flowHeader = { asOf: new Date(midnight).toISOString() };
  ctx.rangeState.flowData = [
    rows(midnight).find(row => row.provider === "openai"),
    rows(beforeMidnight).find(row => row.provider === "anthropic"),
  ];
  ctx.filterState.flowProvider = "anthropic";
  handles[1].dispose();
  handles[1] = mount(1);
  assert.match(caption(), /截至 12\/13 23:59/);
  assert.doesNotMatch(caption(), /12\/14 00:00/);
  assert.equal(calls.at(-1).endMs, midnight);
  fire(flow.querySelector('button[data-filter="all"]'), "click");
  assert.match(caption(), /截至 12\/14 00:00/);
});

test("v4 single-provider flow never infers cutoff from last non-null value and falls back when cutoff is unknown", t => {
  t.mock.method(Date, "now", () => end + 5 * hour);
  const { ctx, calls, pair } = fixtures(t);
  const bucket = (offset, exact, gap = null) => ({ from: at(offset), to: at(offset + 1), exact, gap });
  const { slots: [, flow], handles, mount } = pair("ov");
  const caption = () => flow.querySelector(".glance-caption").textContent;
  const repaint = (provider, flowData, flowHeader = header) => {
    ctx.filterState.flowProvider = provider;
    ctx.rangeState.flowHeader = flowHeader;
    ctx.rangeState.flowData = flowData;
    handles[1].dispose();
    handles[1] = mount(1);
  };

  // All buckets explicit no_coverage: cutoff is still the series' last bucket end.
  repaint("google", [{ provider: "google", bucketSeconds: 60, buckets: [
    bucket(-6, null, "no_coverage"), bucket(-5, null, "no_coverage"),
  ] }]);
  assert.match(caption(), /截至 12\/13 20:56/);
  assert.doesNotMatch(caption(), /21:00/);

  // Non-zero and zero buckets followed by trailing no_coverage: cutoff is the last bucket end, not the last non-null.
  repaint("google", [{ provider: "google", bucketSeconds: 60, buckets: [
    bucket(-10, 999), bucket(-9, 0), bucket(-8, null, "no_coverage"), bucket(-7, null, "no_coverage"),
  ] }]);
  assert.match(caption(), /截至 12\/13 20:54/);
  assert.doesNotMatch(caption(), /20:51|20:52|21:00/);

  // Missing supplier never borrows another supplier's snapshot time.
  repaint("deepseek", [{ provider: "openai", bucketSeconds: 60, buckets: [bucket(-1, 10)] }]);
  assert.doesNotMatch(caption(), /截至/);
  assert.match(caption(), /DeepSeek：无观测/);

  // Empty buckets or trailing bucket with missing `to` falls back without borrowing endMs or earlier buckets.
  repaint("google", [{ provider: "google", bucketSeconds: 60, buckets: [] }]);
  assert.doesNotMatch(caption(), /截至/);
  repaint("google", [{ provider: "google", bucketSeconds: 60, buckets: [
    bucket(-5, 12), { from: at(-4), to: null, exact: null, gap: "no_coverage" },
  ] }]);
  assert.doesNotMatch(caption(), /截至/);

  // Mismatched bucket granularity omits plotted cutoff while keeping the mismatch description.
  repaint("google", [{ provider: "google", bucketSeconds: 300, buckets: [
    { from: at(-10), to: at(-5), exact: 77 },
  ] }]);
  assert.doesNotMatch(caption(), /截至/);
  assert.match(caption(), /300 秒桶与请求粒度不符.*20:50至.*20:55.*77 Token/);

  // A retained series older than the visible 1h window keeps its own cutoff and the shared axis.
  repaint("google", [{ provider: "google", bucketSeconds: 60, buckets: [
    { from: at(-71), to: at(-70), exact: 15 },
  ] }]);
  assert.match(caption(), /截至 12\/13 19:50/);
  assert.match(caption(), /Google：无观测/);
  assert.equal(calls.at(-1).startMs, end - hour);
  assert.equal(calls.at(-1).endMs, end);

  // Unanchored window does not fabricate a cutoff.
  ctx.panel.header = null;
  repaint("google", [{ provider: "google", bucketSeconds: 60, buckets: [bucket(-5, 10)] }], null);
  assert.doesNotMatch(caption(), /截至/);
  assert.match(flow.querySelector(".empty-state").textContent, /未取得本窗口的时间锚点/);
});

test("v4 provider flow views and extended ranges use the active curve's own cutoff on shared axes", t => {
  t.mock.method(Date, "now", () => end + 5 * hour);
  const { ctx, calls, pair } = fixtures(t);
  const bucket = (offset, exact, gap = null, minutes = 1) => ({ from: at(offset), to: at(offset + minutes), exact, gap });

  ctx.agObs.overviewHeader = header;
  ctx.agObs.flow = [{ provider: "google", bucketSeconds: 60, buckets: [
    bucket(-6, 0), bucket(-5, null, "no_coverage"),
  ] }];
  const gg = pair("gg");
  const ggFlow = gg.slots[1];
  assert.match(ggFlow.querySelector(".glance-caption").textContent, /截至 12\/13 20:56/);
  assert.doesNotMatch(ggFlow.querySelector(".glance-caption").textContent, /21:00/);
  assert.equal(calls.at(-1).endMs, end);
  fire(frame(ggFlow), "keydown", { key: "End" });
  assert.match(frame(ggFlow).getAttribute("aria-valuetext"), /20:55–20:56；Google 暂无/);
  fire(frame(ggFlow), "keydown", { key: "ArrowLeft" });
  assert.match(frame(ggFlow).getAttribute("aria-valuetext"), /20:54–20:55；Google 0/);
  ctx.agObs.flow = [];
  gg.handles[1].dispose();
  gg.handles[1] = gg.mount(1);
  assert.doesNotMatch(ggFlow.querySelector(".glance-caption").textContent, /截至/);

  ctx.schemeB.header = header;
  ctx.schemeB.activeAccount = "personal";
  ctx.schemeB.accounts[1].flow = [bucket(-5, 0), bucket(-4, null, "collector_lag")];
  const an = pair("an");
  const anFlow = an.slots[1];
  assert.match(anFlow.querySelector(".glance-caption").textContent, /截至 12\/13 20:57/);
  assert.doesNotMatch(anFlow.querySelector(".glance-caption").textContent, /21:00/);
  assert.equal(calls.at(-1).endMs, end);
  ctx.schemeB.accounts[1].flow = [];
  an.handles[1].dispose();
  an.handles[1] = an.mount(1);
  assert.doesNotMatch(anFlow.querySelector(".glance-caption").textContent, /截至/);

  ctx.rangeState.flowKey = "6h";
  ctx.rangeState.flowHeader = header;
  ctx.rangeState.flowData = [
    { provider: "openai", bucketSeconds: 300, buckets: [bucket(-5, 10, null, 5)] },
    { provider: "google", bucketSeconds: 300, buckets: [bucket(-10, 0, null, 5)] },
  ];
  ctx.filterState.flowProvider = "google";
  const ov = pair("ov");
  const ovFlow = ov.slots[1];
  assert.match(ovFlow.querySelector(".glance-caption").textContent, /截至 12\/13 20:55/);
  assert.equal(calls.at(-1).startMs, end - 6 * hour);
  assert.equal(calls.at(-1).endMs, end);
  fire(ovFlow.querySelector('button[data-filter="all"]'), "click");
  assert.match(ovFlow.querySelector(".glance-caption").textContent, /截至 12\/13 21:00/);
});

test("Google summary card keeps timestamp and 读数 joined so 读 and 数 never split across lines", t => {
  t.mock.method(Date, "now", () => end);
  const gemini = (windowSeconds, remainingPercent) => ({
    provider: "google", scopeKey: "g", state: "active", basis: "native",
    observedAt: at(-1), resetAt: at(300), remainingPercent,
    pool: { groupName: "Gemini Models", windowSeconds },
  });
  const { column } = heroMatrix(t, {}, { rows: [gemini(604800, 66.8), gemini(18000, 72.5)] });
  const meter = column("google").querySelector(".balance-meter");
  assert.match(meter?.querySelector("span")?.textContent ?? "", /7 天额度 66\.8% · 5 小时额度 72\.5% · 20:59 读数/);
  const sharedCss = readFileSync(new URL("../../src/TokenScope.App/wwwroot/shared-cards-ui.css", import.meta.url), "utf8");
  assert.match(sharedCss, /\.ts-balance-overview\s+\.balance-meter\s*>\s*div\s*>\s*span\s*\{[^}]*word-break:\s*keep-all;[^}]*text-wrap:\s*pretty;/);
});
