import { withFigures } from "./quota-list.mjs";
import assert from "node:assert/strict";
import { readdir, readFile } from "node:fs/promises";
import { test } from "node:test";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import * as charts from "../../src/TokenScope.App/wwwroot/shared-charts-ui.js";
import * as format from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import { createGlanceShell, ACCOUNT_LABELS } from "../../src/TokenScope.App/wwwroot/glance-shell.js";
import { createQuotaFigures, googleFigureId } from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { createVariantOrchestrator, parseVariantConfig, readVariantData } from "../../src/TokenScope.App/wwwroot/variant-loader.js";
import { renderQuotaHistoryChart, renderTokenFlowChart } from "../../src/TokenScope.App/wwwroot/variants/v3/charts-wiring.js";
import { bootstrap, history, observations, scheme, sentinel, wirePacket } from "./supplier-store.spec.mjs";

const web = new URL("../../src/TokenScope.App/wwwroot/", import.meta.url);
const v3 = new URL("variants/v3/", web);
const appMarkup = await readFile(new URL("index.html", web), "utf8");
const glanceMarkup = appMarkup.slice(appMarkup.indexOf('<main id="overview-dashboard"'),
  appMarkup.indexOf('<main id="dashboard-grid"'));
const variant = () => import(new URL("index.js", v3));
const stamp = ms => new Date(ms).toISOString();
const now = Date.parse("2026-12-13T19:00:00Z");
const minute = 60000, hour = 60 * minute, day = 24 * hour;
const turn = () => new Promise(resolve => setImmediate(resolve));
const slotsExpected = ["heroModels", "usageSummary", "quotaHistoryChart", "tokenFlowChart", "anthropicView", "googleView"];
const below = ["ov-breakdown", "ov-compare", "ov-models48h"];
const decode = value => value.replace(/&(amp|lt|gt|quot|#39);/g, (_, name) =>
  ({ amp: "&", lt: "<", gt: ">", quot: '"', "#39": "'" })[name]);
const encode = value => value.replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" })[c]);
const plain = value => String(value).replace(/\u00a0/g, " ");
const fromData = name => name.slice(5).replace(/-([a-z])/g, (_, c) => c.toUpperCase());

// Small DOM for the actual shared charts, readout and variant renderers. It
// supports only the selector and markup subset those renderers use.
class Node extends EventTarget {
  constructor(doc, tag) {
    super();
    this.ownerDocument = doc;
    this.tagName = tag;
  }
  children = [];
  attrs = new Map();
  dataset = {};
  style = { setProperty(name, value) { this[name] = String(value); } };
  hidden = false;
  clientWidth = 630;
  clientLeft = 0;
  clientTop = 0;
  text = "";
  classList = {
    contains: key => this.className.split(/\s+/).includes(key),
    toggle: (key, enabled = !this.classList.contains(key)) => {
      const classes = new Set(this.className.split(/\s+/).filter(Boolean));
      enabled ? classes.add(key) : classes.delete(key);
      this.className = [...classes].join(" ");
      return enabled;
    },
    add: (...keys) => keys.forEach(key => this.classList.toggle(key, true)),
    remove: (...keys) => keys.forEach(key => this.classList.toggle(key, false)),
  };
  get id() { return this.getAttribute("id") ?? ""; }
  set id(value) { this.setAttribute("id", value); }
  get className() { return this.getAttribute("class") ?? ""; }
  set className(value) { this.setAttribute("class", value); }
  get childNodes() { return this.children; }
  get childElementCount() { return this.children.length; }
  get firstElementChild() { return this.children[0] ?? null; }
  get lastElementChild() { return this.children.at(-1) ?? null; }
  get parentElement() { return this.parent ?? null; }
  get previousElementSibling() { return this.parent?.children[this.parent.children.indexOf(this) - 1] ?? null; }
  get textContent() { return this.text + this.children.map(node => node.textContent).join(""); }
  set textContent(value) { this.replaceChildren(); this.text = String(value); }
  get innerHTML() {
    return encode(this.text) + this.children.map(node => node.outerHTML).join("");
  }
  set innerHTML(markup) { this.replaceChildren(parse(this.ownerDocument, markup)); }
  get outerHTML() {
    return "<" + this.tagName + [...this.attrs].map(([key, value]) => " " + key + '="' + encode(value) + '"').join("")
      + ">" + this.innerHTML + "</" + this.tagName + ">";
  }
  getAttribute(name) {
    return (name.startsWith("data-") ? this.dataset[fromData(name)] : this.attrs.get(name)) ?? null;
  }
  hasAttribute(name) { return this.getAttribute(name) !== null; }
  setAttribute(name, value) {
    this.attrs.set(name, String(value));
    if (name.startsWith("data-")) this.dataset[fromData(name)] = String(value);
    if (name === "hidden") this.hidden = true;
  }
  removeAttribute(name) {
    this.attrs.delete(name);
    if (name.startsWith("data-")) delete this.dataset[fromData(name)];
    if (name === "hidden") this.hidden = false;
  }
  toggleAttribute(name, force = !this.hasAttribute(name)) {
    if (force) this.setAttribute(name, "");
    else this.removeAttribute(name);
    return force;
  }
  append(...nodes) {
    for (const node of nodes) {
      if (node.tagName === "#fragment") this.append(...node.children);
      else {
        node.remove();
        this.children.push(node);
        node.parent = this;
      }
    }
  }
  remove() {
    if (!this.parent) return;
    if (this.contains(this.ownerDocument.activeElement)) this.ownerDocument.activeElement = null;
    this.parent.children.splice(this.parent.children.indexOf(this), 1);
    this.parent = null;
  }
  replaceChildren(...nodes) {
    for (const old of [...this.children]) old.remove();
    this.text = "";
    this.append(...nodes);
  }
  insertAdjacentHTML(where, text) {
    const fragment = parse(this.ownerDocument, text);
    if (where === "beforeend") this.append(fragment);
    else if (where === "beforebegin" || where === "afterend") {
      const parent = this.parent;
      const index = parent.children.indexOf(this) + Number(where === "afterend");
      const nodes = [...fragment.children];
      for (const node of nodes) node.parent = parent;
      parent.children.splice(index, 0, ...nodes);
    } else assert.fail("Unsupported insertion: " + where);
  }
  matches(selector) {
    const attrs = [...selector.matchAll(/\[([\w-]+)(?:=["']?([^"'\]]+)["']?)?\]/g)];
    if (!attrs.every(([, name, value]) => value === undefined
      ? this.hasAttribute(name) : this.getAttribute(name) === value)) return false;
    const rest = selector.replace(/\[[^\]]+\]/g, "");
    const tag = /^\w[\w-]*/.exec(rest)?.[0];
    const id = /#([\w-]+)/.exec(rest)?.[1];
    return (!tag || this.tagName === tag) && (!id || this.id === id)
      && [...rest.matchAll(/\.([\w-]+)/g)].every(([, key]) => this.classList.contains(key));
  }
  querySelectorAll(selector) {
    return [...new Set(selector.split(/\s*,\s*/).flatMap(part => {
      const segments = part.trim().replace(/\s*>\s*/g, ">").split(/(>|\s+)/);
      const search = (node, segment, base) => {
        const key = segments[segment];
        const matched = key === ":scope" ? [node]
          : (base === ">" ? node.children : node.descendants()).filter(child => child.matches(key));
        return segment + 1 === segments.length ? matched
          : matched.flatMap(child => search(child, segment + 2, segments[segment + 1]));
      };
      return search(this, 0);
    }))];
  }
  descendants() { return this.children.flatMap(child => [child, ...child.descendants()]); }
  querySelector(selector) { return this.querySelectorAll(selector)[0] ?? null; }
  closest(selector) { return this.matches(selector) ? this : this.parent?.closest(selector) ?? null; }
  contains(target) { return Boolean(target && (target === this || this.children.some(child => child.contains(target)))); }
  focus(options) {
    this.focusOptions = options;
    this.ownerDocument.activeElement = this;
    fire(this, "focus");
    fire(this, "focusin");
  }
  click() { fire(this, "click"); }
  getBoundingClientRect() { return { width: this.clientWidth, height: 250, left: 10, top: 10, bottom: 260 }; }
  cloneNode(deep) {
    const node = this.ownerDocument.createElement(this.tagName);
    for (const [name, value] of this.attrs) node.setAttribute(name, value);
    node.text = this.text;
    if (deep) node.append(...this.children.map(child => child.cloneNode(true)));
    return node;
  }
}

function parse(doc, markup) {
  const root = doc.createDocumentFragment(), stack = [root];
  for (const [token] of markup.matchAll(/<!--[\s\S]*?-->|<\/?[\w-]+(?:\s+(?:"[^"]*"|'[^']*'|[^'">])*)?\/?>|[^<]+|</g)) {
    const parent = stack.at(-1);
    if (token.startsWith("<!--")) continue;
    if (token.startsWith("</")) { stack.pop(); continue; }
    const tag = /^<([\w-]+)/.exec(token)?.[1];
    if (!tag) { parent.text += decode(token); continue; }
    const node = doc.createElement(tag);
    for (const [, name, quoted, single, bare] of token.slice(tag.length + 1).matchAll(
      /([\w:-]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+)))?/g)) {
      node.setAttribute(name, decode(quoted ?? single ?? bare ?? ""));
    }
    parent.append(node);
    if (!token.endsWith("/>") && !["br", "hr", "img", "input", "meta", "link", "wbr"].includes(tag)) stack.push(node);
  }
  return root;
}

function fire(target, type, attrs = {}) {
  const event = new Event(type, { cancelable: true });
  for (const [name, value] of Object.entries({ target, ...attrs })) Object.defineProperty(event, name, { value });
  for (let node = target; node; node = type === "focus" ? null : node.parent) node.dispatchEvent(event);
  return event;
}

function documentFixture() {
  const doc = new Node(null, "#document");
  doc.ownerDocument = doc;
  doc.createDocumentFragment = () => new Node(doc, "#fragment");
  doc.createElement = tag => {
    const node = new Node(doc, tag);
    if (tag === "template") {
      node.content = doc.createDocumentFragment();
      Object.defineProperty(node, "innerHTML", { set(markup) { node.content.replaceChildren(parse(doc, markup)); } });
    }
    return node;
  };
  doc.createElementNS = (_, tag) => doc.createElement(tag);
  doc.getElementById = id => doc.querySelector("#" + id);
  doc.activeElement = null;
  doc.defaultView = { sessionStorage: new Map() };
  doc.append(doc.documentElement = doc.createElement("html"));
  doc.documentElement.append(doc.head = doc.createElement("head"), doc.body = doc.createElement("body"));
  doc.body.innerHTML = glanceMarkup + '<section id="claude-dashboard"></section><section id="t3-dashboard"></section>';
  return doc;
}

const must = (root, selector) => {
  const node = root.querySelector(selector);
  assert.ok(node, "Missing " + selector);
  return node;
};
const pressed = (root, kind, key) => must(root, "[data-" + kind + '="' + key + '"]').getAttribute("aria-pressed");
const plot = slot => must(slot, ".ts-chart-frame");

function packet(path, opts = {}) {
  const wire = wirePacket(path, { at: now, ...opts });
  if (path.startsWith(observations)) {
    const { pools } = wire.instances[0];
    const seed = pools[0];
    seed.groupName = "Gemini 4 Neon Pro"; // A name is not an identity join.
    for (const [i, groupName] of ["Gemini Lite", "Claude pool", "Gemini Weekly"].entries()) {
      pools.push({ ...seed, poolKey: "pool-" + i, groupName, poolName: groupName,
        windowSeconds: i === 2 ? 604800 : 18000,
        transitions: i === 2 ? [{ kind: "rise", to: stamp(now - minute), deltaPoints: 2 }] : [] });
    }
  }
  if (path.startsWith(bootstrap)) {
    for (const view of [wire.views.overview, wire.views.google]) {
      const seed = view.balances.find(row => row.provider === "google");
      const native = { ...seed, model: null };
      Object.assign(seed, native);
      for (let i = 0; i < 3; i++) view.balances.push({ ...native, poolKey: "pool-" + i });
      view.balances.push({ ...native, model: "gemini-4-neon", poolKey: null, scopeKey: null, resetAt: null,
        remainingPercent: null, usedPercent: null, state: "unavailable", basis: "gap", reasons: ["no_proven_binding"] });
    }
    const openai = wire.views.overview.balances.filter(row => row.provider === "openai");
    openai[0].remainingTokens = 3_939_000_000;
    openai[1].remainingTokens = 100_000_000;
  }
  return wire;
}

async function fixture(t, overrides = {}) {
  t.mock.method(Date, "now", () => now);
  const doc = documentFixture();
  const fetches = [];
  const store = createSupplierStore({ now: () => now, navigationId: "v3-spec", fetchJson: async path => {
    fetches.push(path);
    return packet(path, overrides);
  } });
  t.after(() => store.dispose());
  for (const route of [bootstrap + "?tz=UTC", scheme, observations]) assert.equal((await store.request(route)).status, "accepted");
  const data = readVariantData(store, "UTC");
  const ctx = { ...data, store, shell: createGlanceShell(doc), cards, charts, accountLabels: ACCOUNT_LABELS, format, tz: "UTC",
    rangeState: { quotaDays: 1, quotaData: data.panel.history, flowKey: "1h", flowData: data.panel.flow },
    filterState: { quotaProvider: "all", flowProvider: "all" },
    setFilter(kind, key) { this.filterState[kind + "Provider"] = key; },
  };
  withFigures(ctx);
  return { doc, ctx, fetches, get: id => doc.getElementById(id) };
}

function mount(t, render, slot, ctx) {
  const handle = render(slot, ctx);
  t.after(() => handle.dispose());
  return handle;
}

test("T01: V3 exports the six registered A-55 slot renderers", async () => {
  const { meta, slots } = await variant();
  assert.equal(meta.id, "v3");
  assert.deepEqual(Object.keys(slots), slotsExpected);
  assert.ok(Object.values(slots).every(fn => typeof fn === "function"));
});

test("T02: matrix has three four-row pillars, with three independent provider inventories", async t => {
  const { ctx, get } = await fixture(t);
  const { slots } = await variant();
  const root = get("ov-r1a");
  mount(t, slots.heroModels, root, ctx);
  const pillars = must(root, ".v3-matrix").children;
  assert.deepEqual(pillars.map(node => node.dataset.v3Pillar), ["openai", "anthropic", "google"]);
  assert.deepEqual(pillars.map(node => node.children.length), [4, 4, 4]);
  assert.deepEqual(pillars.map(node => must(node, ".v3-meters").querySelectorAll(".ts-balance-ring").length), [1, 2, 1]);
  assert.deepEqual(pillars.map(node => must(node, ".v3-cards").querySelectorAll(".v3-cell").length), [2, 3, 4]);
});

test("T03: OpenAI reports one model's capacity with an exact accessible value, not a sum", async t => {
  const { ctx, get } = await fixture(t);
  const { slots } = await variant();
  const root = get("ov-r1a");
  mount(t, slots.heroModels, root, ctx);
  const pillar = must(root, '[data-v3-pillar="openai"]');
  assert.match(pillar.textContent, /约\s*39\.39\s*亿/);
  assert.match(pillar.innerHTML, /aria-label="[^"]*3,939,000,000/);
  assert.doesNotMatch(pillar.textContent, /40\.39\s*亿|(?:合计|总计).{0,10}(?:剩余|容量)/);
});

test("T04: Anthropic native percentages preserve named bottlenecks without token capacities", async t => {
  const { ctx, get } = await fixture(t);
  const { slots } = await variant();
  const school = ctx.schemeB.accounts.find(row => row.slot === "school");
  for (const pool of school.pools) pool.fullTokens = 9_876_543;
  const row = ctx.panel.balances.find(b => b.provider === "anthropic" && b.slot === "school");
  row.fullTokens = 9_876_543;
  ctx.panel.balances.push({ ...row, poolKey: "weekly" });
  const root = get("ov-r1a");
  mount(t, slots.heroModels, root, ctx);
  const pillar = must(root, '[data-v3-pillar="anthropic"]');
  const notes = must(pillar, ".v3-cards").querySelectorAll(".ts-hero-sub");
  assert.ok(notes.some(note => /并列瓶颈/.test(note.textContent) &&
    /5 小时额度/.test(note.textContent) && /7 天额度/.test(note.textContent)));
  assert.doesNotMatch(pillar.textContent, /9[,，]?876[,，]?543|987\.65|opaque-school|poolKey|scopeKey/);
});

test("T05: four Google pools stay distinct from an unbound Neon model row", async t => {
  const { ctx, get } = await fixture(t);
  const { slots } = await variant();
  const rows = ctx.panel.balances.filter(row => row.provider === "google");
  assert.equal(rows.filter(row => row.poolKey !== null).length, 4);
  assert.equal(rows.find(row => row.model === "gemini-4-neon").poolKey, null);
  assert.equal(ctx.agObs.pools.length, 4);
  const root = get("ov-r1a");
  mount(t, slots.heroModels, root, ctx);
  const google = must(root, '[data-v3-pillar="google"]');
  const cells = must(google, ".v3-cards").querySelectorAll(".v3-cell");
  assert.equal(cells.length, 4, "Neon plus three non-highlighted real pools");
  assert.match(cells[0].textContent, /未证实/);
  assert.match(cells[0].textContent, /近\s*48\s*小时已核/);
  assert.match(must(google, ".v3-meters").textContent, /Gemini Weekly/);
  assert.ok(cells.slice(1).every(cell => !cell.textContent.includes("Gemini Weekly")));
  ctx.panel.googleMeta.clear();
  slots.heroModels(root, ctx).dispose();
  assert.match(must(root, '[data-v3-pillar="google"]').textContent, /名称未对齐/);
});

test("T06: withdrawal takes stale percentages out of the current headline", async t => {
  const { ctx, get } = await fixture(t);
  const { slots } = await variant();
  for (const row of ctx.panel.balances.filter(b => b.provider === "openai")) {
    row.withdrawalReason = "expired";
    row.historicalReading = { asOf: stamp(now - minute), value: { ...row } };
    row.remainingPercent = row.remainingTokens = null;
  }
  const root = get("ov-r1a");
  mount(t, slots.heroModels, root, ctx);
  const openai = must(root, '[data-v3-pillar="openai"]');
  const meters = must(openai, ".v3-meters");
  assert.ok(meters.querySelector('[data-state="withdrawn"]'));
  assert.doesNotMatch(must(meters, "strong").textContent, /%/);
  assert.match(openai.textContent, /已撤/);
  assert.match(openai.textContent, /18:59/);
});

test("T07: usage keeps meaningful daily rows and native disclosure buttons", async t => {
  const { ctx, get } = await fixture(t);
  const { slots } = await variant();
  const root = get("ov-r1b");
  mount(t, slots.usageSummary, root, ctx);
  assert.equal(root.querySelectorAll(".ts-usage-card").length, 5);
  for (const key of ["today", "yesterday"]) {
    const card = must(root, '[data-period="' + key + '"]');
    assert.deepEqual(card.querySelectorAll("tr").map(row => row.dataset.provider),
      ["openai", "anthropic", "google", "deepseek"]);
    assert.match(must(card, ".ts-usage-delta").textContent, /\+估\s*5/);
    assert.match(must(card, ".ts-usage-value").textContent, /90/);
  }
  for (const key of ["7d", "30d", "all"]) assert.ok(must(root, 'button[data-period="' + key + '"][aria-expanded]'));
  assert.equal(get("ov-r1b-band").childNodes.length, 0);
});

test("T08: actual shell.readout previews by focus and mouse, pins by click/touch, and restores by Escape or outside tap", async t => {
  const { ctx, get, doc } = await fixture(t);
  const { slots } = await variant();
  const root = get("ov-r1b");
  mount(t, slots.usageSummary, root, ctx);
  const button = must(root, 'button[data-period="7d"]'), band = get("ov-r1b-band");
  fire(button, "pointerover", { pointerType: "touch" });
  assert.equal(band.childNodes.length, 0);
  fire(button, "pointerover", { pointerType: "mouse" });
  assert.deepEqual(band.querySelectorAll("tr").map(row => row.dataset.provider),
    ["openai", "anthropic", "google", "deepseek"]);
  fire(button, "pointerout", { relatedTarget: doc.body });
  assert.equal(band.childNodes.length, 0);
  button.focus();
  assert.match(band.textContent, /OpenAI.*Anthropic.*Google.*DeepSeek/s);
  button.click();
  assert.equal(button.getAttribute("aria-expanded"), "true");
  assert.ok(button.hasAttribute("data-open"));
  button.click();
  assert.equal(button.getAttribute("aria-expanded"), "false");
  assert.equal(band.childNodes.length, 0);
  fire(button, "click", { pointerType: "touch" });
  assert.equal(button.getAttribute("aria-expanded"), "true");
  assert.equal(fire(button, "keydown", { key: "Escape" }).defaultPrevented, true);
  assert.strictEqual(doc.activeElement, button);
  assert.equal(band.childNodes.length, 0);
  fire(button, "click", { pointerType: "touch" });
  fire(doc.body, "pointerdown", { pointerType: "touch" });
  assert.equal(band.childNodes.length, 0);
  assert.equal(button.getAttribute("aria-expanded"), "false");
});

test("the supplier flow distinguishes a quiet hour from missing samples and counts both Claude accounts", async t => {
  const { ctx, get } = await fixture(t);
  const blank = () => Array.from({length:60}, (_,i)=>({ from: stamp(now - hour + i*minute), exact:0, gap:null }));
  const gg = get("gg-r2b"), an = get("an-r2b");
  const flow = ctx.rangeState.flowData.find(row=>row.provider === "google");
  Object.assign(flow,{ bucketSeconds:60, buckets:blank() });
  mount(t, renderTokenFlowChart, gg, ctx);
  assert.match(must(gg, ".glance-caption").textContent,/本时段用量 0 Token/);
  for (const change of [{gap:"partial"},{gap:"unavailable"},{exact:null},{exact:100}]) {
    flow.buckets[1]={...blank()[1],...change};
    mount(t, renderTokenFlowChart, gg, ctx);
    assert.doesNotMatch(must(gg, ".glance-caption").textContent,/本时段用量 0 Token/);
  }
  ctx.schemeB.accounts.forEach(a=>a.flow=blank());
  ctx.schemeB.accounts[1].flow[3].exact=1000;
  mount(t, renderTokenFlowChart, an, ctx);
  assert.match(must(an, ".glance-caption").textContent,/1 个有用量/);
  assert.doesNotMatch(must(an, ".glance-caption").textContent,/本时段用量 0 Token/);
});

test("T09: real charts mark quota gaps/resets and draw full 3600-second Google steps, not subdivided data", async t => {
  const { ctx, get } = await fixture(t);
  const quota = get("ov-r2a"), gg = get("gg-r2b");
  const line = ctx.rangeState.quotaData.find(row => row.provider === "openai");
  line.points = [
    { at: stamp(now - 3 * minute), usedPercent: 20, resetAt: stamp(now) },
    { at: stamp(now - 2 * minute), usedPercent: null, resetAt: stamp(now), gap: "missing" },
    { at: stamp(now - minute), usedPercent: 1, resetAt: stamp(now + hour), gap: "reset", reset: true },
  ];
  let quotaOpts;
  ctx.charts = { ...charts, renderMultiQuotaChart(host, opts) {
    quotaOpts = opts;
    return charts.renderMultiQuotaChart(host, opts);
  } };
  mount(t, renderQuotaHistoryChart, quota, ctx);
  assert.equal(quotaOpts.startMs, now - day);
  assert.equal(quotaOpts.endMs, now);
  assert.deepEqual(quotaOpts.series.find(row => row.provider === "openai").points.map(p =>
    [p.remainingPercent, p.isGap, p.isReset]), [[80, false, false], [null, true, false], [99, false, true]]);
  assert.deepEqual(quota.querySelectorAll("[data-filter]").map(node => node.textContent),
    ["全部", "OpenAI", "Anthropic", "Google"]);
  assert.equal(quota.querySelectorAll("[data-range]").length, 5);
  assert.ok(quota.querySelector(".gap-marker"));
  assert.ok(quota.querySelector(".quota-reset-marker"));

  mount(t, renderTokenFlowChart, gg, ctx);
  const path = must(gg, 'path[data-granularity="hour"][data-provider="google"]');
  assert.match(path.getAttribute("d"), /^M0\.00,[\d.]+ H900\.00$/);
  fire(plot(gg), "pointermove", { clientX: 10 + 0.9 * plot(gg).clientWidth, pointerType: "mouse" });
  assert.match(must(gg, ".plot-readout").textContent, /33\.3 万.*18:00–19:00/);
  assert.match(must(gg, ".glance-caption").textContent, /每点 60 分钟/);

  ctx.rangeState.flowData.find(row => row.provider === "openai").bucketSeconds = 120;
  const ov = get("ov-r2b");
  mount(t, renderTokenFlowChart, ov, ctx);
  assert.doesNotMatch(must(ov, ".chart-legend").textContent, /OpenAI/);
  assert.match(must(ov, ".glance-caption").textContent, /OpenAI 粒度 120 秒与请求 60 秒不符/);
});

test("Google period footer keeps three equal one-period cells and long figures inside their own column", async t => {
  const { ctx, get } = await fixture(t);
  const { createGoogleVariantView } = await import(new URL("provider-views.js", v3));
  for (const [period, exact] of [["today", 761000], ["yesterday", 39655000], ["7d", 12345678901]]) {
    const row = ctx.agObs.usage.find(item => item.period === period);
    Object.assign(row, { exact, coverage: period === "7d" ? "partial" : "complete", reasons: [] });
  }
  const view = mount(t, createGoogleVariantView, get("google-view"), ctx);
  view.render("mount");
  const foot = must(get("gg-r1a"), '.v3-foot[data-v3-foot="google-periods"]');
  assert.equal(foot.children.length, 3);
  assert.ok(foot.children.every(cell => cell.classList.contains("v3-foot-period")));
  assert.deepEqual(foot.children.map(cell => cell.children.length), [2, 2, 2]);
  assert.match(foot.children[0].textContent, /^今日.*76\.1 万/s);
  assert.match(foot.children[1].textContent, /^昨日.*3,965\.5 万/s);
  assert.match(foot.children[2].textContent, /^近 7 天 · 部分覆盖.*123\.46 亿/s);
  assert.match(must(foot.children[2], ".v3-foot-value").getAttribute("aria-label"), /12,345,678,901/);
  const css = await readFile(new URL("variant.css", v3), "utf8");
  assert.match(css, /#gg-r1a \.v3-foot\[data-v3-foot="google-periods"\]\s*\{[^}]*grid-template-columns:\s*repeat\(3,\s*minmax\(0,\s*1fr\)\)/);
  assert.match(css, /\.v3-foot\[data-v3-foot="google-periods"\]\s*>\s*\.v3-foot-period\s*\{[^}]*min-inline-size:\s*0/);
  assert.match(css, /\.v3-foot\[data-v3-foot="google-periods"\]\s+\.v3-foot-period\s*>\s*:is\(\.v3-foot-label,\s*\.v3-foot-value\)\s*\{[^}]*overflow-wrap:\s*anywhere/);
});

test("Overview draws local quota observations only on their own track and preserves the first resumed sample", async t => {
  const { ctx, get } = await fixture(t);
  const quota = get("ov-r2a");
  const line = (scopeKey, values) => ({
    provider: "openai", scopeKey, poolKey: "primary", reasons: [],
    points: values.map(([offset, usedPercent, gap]) => ({
      at: stamp(now + offset * minute + 7000), usedPercent, gap, resetAt: stamp(now + day),
    })),
  });
  ctx.rangeState.quotaData = [
    line("verified-main", [[-180, 65], [-179, 65], [-41, 70, "gap"], [-40, 70]]),
    line("legacy", [[-179, 40], [-100, 65], [-90, 70], [-41, 40], [-35, 40]]),
  ];
  mount(t, renderQuotaHistoryChart, quota, ctx);
  const official = quota.querySelectorAll('path[data-provider="openai"]').find(path => !path.hasAttribute("data-source"));
  const local = must(quota, 'path[data-source="local"]');
  assert.equal((official.getAttribute("d").match(/M/g) || []).length, 2);
  assert.doesNotMatch(official.getAttribute("d"), /V/, "The official stroke never connects 65% to 70% across the gap.");
  assert.match(local.getAttribute("d"), / V/, "The local decline is drawn from its recorded positions.");
  assert.doesNotMatch(local.getAttribute("d"), /H900/);
  assert.equal(quota.querySelectorAll(".ts-bridge-path").length, 0);
  assert.equal(quota.querySelectorAll(".quota-reset-marker").length, 0);
  assert.match(must(quota, ".chart-legend").textContent, /本机记录（账户未核实）/);
  fire(plot(quota), "keydown", { key: "Home" });
  fire(plot(quota), "keydown", { key: "ArrowRight" });
  fire(plot(quota), "keydown", { key: "ArrowRight" });
  const readout = must(quota, ".plot-readout");
  assert.match(readout.textContent, /17:20:07.*OpenAI 缺采.*本机·未核 35%/);
  const detail = must(quota, ".ts-quota-gap-detail");
  assert.equal(detail.hidden, false);
  assert.match(detail.textContent, /16:01–18:19 没有读数，前后从 35% 降到 30%/);
  assert.match(plot(quota).getAttribute("aria-valuetext"), /本机·未核 35%.*没有读数，前后从 35% 降到 30%/);
  fire(plot(quota), "keydown", { key: "ArrowRight" });
  assert.match(readout.textContent, /本机·未核 30%/);
  fire(plot(quota), "keydown", { key: "ArrowRight" });
  assert.match(readout.textContent, /OpenAI 30%.*本机·未核 暂无/);
  assert.match(detail.textContent, /没有读数，前后从 35% 降到 30%/);
  assert.doesNotMatch(plot(quota).getAttribute("aria-valuetext"), /没有读数/);
});

test("Overview first paint never invents pools while provider metadata and coverage settle", async t => {
  const { ctx, get } = await fixture(t);
  const quota = get("ov-r2a");
  const realScheme = ctx.schemeB, realGoogle = ctx.agObs;
  const [school, personal] = realScheme.accounts;
  const google = ctx.rangeState.quotaData.find(row => row.provider === "google");
  const anthropic = (account, poolKey) => ({ ...google, provider: "anthropic", scopeKey: account.scopeKey, poolKey });
  school.pools = [{ poolKey: "opaque-a", scope: "weekly_all" }];
  personal.pools = [{ poolKey: "opaque-b", scope: "weekly_all" }];
  const ai = ctx.rangeState.quotaData.find(row => row.provider === "openai");
  ctx.rangeState.quotaData = [ai, anthropic(school, "opaque-a"), anthropic(personal, "opaque-b"),
    { ...google, poolKey: "pool-1" }, { ...google, poolKey: "pool-2" }];
  ctx.panel.googleMeta.clear();
  ctx.schemeB = { accounts: [] };
  ctx.agObs = { pools: [] };
  let finish;
  ctx.api = () => new Promise(resolve => { finish = resolve; });
  ctx.panel.pendingQuotaSources = ["anthropic", "google"];
  const paint = () => mount(t, renderQuotaHistoryChart, quota, ctx);
  paint();
  const pill = must(quota, '[data-filter="all"]');
  assert.doesNotMatch(quota.textContent, /Gemini 额度池|Anthropic · 其他 7 天额度/);
  assert.equal(quota.querySelectorAll(".quota-history-line").length, 0);
  await turn();
  ctx.agObs = realGoogle;
  ctx.panel.pendingQuotaSources = ["anthropic"];
  paint();
  finish({ gaps: [] });
  await turn();
  assert.doesNotMatch(quota.textContent, /Gemini 额度池|Anthropic · 其他 7 天额度/);
  assert.equal(quota.querySelectorAll(".quota-history-line").length, 0);
  ctx.schemeB = realScheme;
  ctx.panel.pendingQuotaSources = [];
  paint();
  assert.equal(must(quota, '[data-filter="all"]'), pill);
  assert.match(quota.textContent, /Google · Gemini Weekly · 7 天额度/);
  assert.match(quota.textContent, /Anthropic · 个人 · 7 天额度/);
  assert.doesNotMatch(quota.textContent, /机构|Claude pool|Gemini 额度池/);
  const first = must(quota, ".quota-history-line");
  paint();
  assert.equal(must(quota, ".quota-history-line"), first);
});

test("A self-contained quota history displays immediately even with both provider pages stalled", async t => {
  const { ctx, get } = await fixture(t);
  const quota = get("ov-r2a");
  const origin = ctx.rangeState.quotaData.find(row => row.provider === "google");
  const make = (provider, scopeKey, poolKey, pool) => ({ ...origin, provider, scopeKey, poolKey, pool });
  ctx.panel.googleMeta.clear();
  ctx.agObs = { pools: [] };
  ctx.schemeB = { accounts: [] };
  ctx.panel.pendingQuotaSources = ["anthropic", "google"];
  ctx.rangeState.quotaData = [
    make("anthropic", "a", "opaque-1", { slot: "school", scope: "weekly_all" }),
    make("anthropic", "b", "opaque-2", { slot: "personal", scope: "five_hour" }),
    make("anthropic", "b", "opaque-3", { slot: "personal", scope: "weekly_all" }),
    make("anthropic", "b", "opaque-4", { slot: "personal", scope: "weekly_scoped", model: "fable" }),
    make("google", "g", "old", { poolName: "Claude and GPT weekly", windowSeconds: 604800 }),
    make("google", "g", "short", { poolName: "Session", groupName: "Gemini Models", windowSeconds: 18000 }),
    make("google", "g", "week", { poolName: "Weekly", groupName: "Gemini Models", windowSeconds: 604800 }),
  ];
  const paint = () => mount(t, renderQuotaHistoryChart, quota, ctx);
  paint();
  const names = () => must(quota, ".chart-legend").textContent;
  assert.match(names(), /个人 · 7 天额度/);
  assert.match(names(), /个人 · Fable 7 天额度/);
  assert.match(names(), /Google · Gemini · 7 天额度/);
  assert.equal(quota.querySelectorAll(".quota-history-line").length, 3);
  const before = names(), first = must(quota, ".quota-history-line");
  // The live store may return rows in another order as the timestamp moves.
  // Reordering alone must leave paths, shades and legend positions intact.
  const controls = must(quota, '[data-filter="all"]');
  ctx.rangeState.quotaData = [...ctx.rangeState.quotaData].reverse();
  paint();
  assert.equal(names(), before);
  assert.equal(must(quota, ".quota-history-line"), first);
  assert.equal(must(quota, '[data-filter="all"]'), controls);
  // Stale detail responses cannot relabel data in a more recent history packet.
  ctx.panel.pendingQuotaSources = [];
  ctx.panel.googleMeta.set(JSON.stringify(["g", "week"]), { windowSeconds: 18000 });
  ctx.schemeB.accounts = [{ scopeKey: "b", slot: "school", pools: [] }];
  paint();
  assert.equal(names(), before);
  assert.equal(must(quota, ".quota-history-line"), first);
});

test("overview keeps same-name Google segments in stable shades without suppressing new samples", async t => {
  const { ctx, get } = await fixture(t);
  const base = ctx.rangeState.quotaData.find(row => row.provider === "google");
  const same = { groupName: "Gemini Models", windowSeconds: 604800 };
  const old = { ...base, poolKey: "z", pool: { ...same, poolName: "Gemini Models · Weekly" } };
  const current = { ...base, poolKey: "a", pool: { ...same, poolName: "Weekly" },
    points: base.points.map((p, i) => ({ ...p, usedPercent: 42 + i })) };
  const slot = get("ov-r2a");
  const paint = lines => {
    ctx.rangeState.quotaData = lines;
    mount(t, renderQuotaHistoryChart, slot, ctx);
    return slot.querySelectorAll(".quota-history-line").map(el => [el.style.color, el.getAttribute("d")]);
  };
  const first = paint([old, current]);
  assert.equal(first.length, 2);
  assert.notEqual(first[0][0], first[1][0]);
  assert.notEqual(first[0][1], first[1][1]);
  const original = must(slot, ".quota-history-line");
  assert.deepEqual(paint([current, old]), first);
  assert.equal(must(slot, ".quota-history-line"), original);
  const updated = { ...current, points: current.points.map(p => ({ ...p, usedPercent: 63 })) };
  const after = paint([updated, old]);
  assert.deepEqual(after.map(a => a[0]), first.map(a => a[0]));
  assert.notDeepEqual(after, first);
  fire(plot(slot), "keydown", { key: "End" });
  assert.match(plot(slot).getAttribute("aria-valuetext"), /37%/);
});

test("OpenAI and Overview share their coverage request within one dashboard only", async () => {
  const { loadQuotaInterruptions } = await import(new URL("quota-history-coverage.js", web));
  const doc = {};
  let calls = 0;
  const read = async () => { calls++; return { gaps: [] }; };
  await Promise.all([loadQuotaInterruptions(read, doc), loadQuotaInterruptions(() => read(), doc)]);
  assert.equal(calls, 1);
  await loadQuotaInterruptions(read, {});
  assert.equal(calls, 2);
  const fail = async () => { throw new Error("fixture unavailable"); };
  const other = {};
  await loadQuotaInterruptions(fail, other);
  await loadQuotaInterruptions(read, other);
  assert.equal(calls, 3);
});

test("A cold history awaiting its first data never reports zero samples as a completed observation", async t => {
  const { ctx, get } = await fixture(t);
  const quota = get("ov-r2a");
  ctx.rangeState.quotaHeader = { ...ctx.panel.header, refreshPending: true };
  ctx.rangeState.quotaData = [{ provider: "google", poolKey: null, scopeKey: null, points: [] }];
  mount(t, renderQuotaHistoryChart, quota, ctx);
  assert.match(quota.textContent, /正在核对/);
  assert.doesNotMatch(quota.textContent, /0 条线/);
  const pill = must(quota, '[data-range="7d"]');
  ctx.rangeState.quotaHeader.refreshPending = false;
  mount(t, renderQuotaHistoryChart, quota, ctx);
  assert.equal(pill, must(quota, '[data-range="7d"]'));
  assert.match(quota.textContent, /暂无额度历史观测/);
});

test("an actual 40 minute service outage splits the official line only, even below the time threshold", async t => {
  const { ctx, get } = await fixture(t);
  const quota = get("ov-r2a");
  const at = minutes => stamp(now + minutes * minute);
  ctx.api = async path => {
    assert.match(path, /quota\/sampling-coverage/);
    return { gaps: [
      {start: at(-60), end: at(-21), state: "service_not_running"},
      {start: at(-14), end: at(-12), state: "not_sampled"}
    ] };
  };
  const line = (scopeKey, offsets) => ({
    provider: "openai", scopeKey, poolKey: "primary", reasons: [],
    points: offsets.map(offset => ({ at: at(offset), usedPercent: offset < -25 ? 73 : 74, resetAt: at(125) }))
  });
  ctx.rangeState.quotaData = [line("verified-main", [-62,-61,-20,-10]),line("legacy", [-56,-23,-13])];
  mount(t, renderQuotaHistoryChart, quota, ctx);
  await new Promise(resolve => setImmediate(resolve));
  const official = quota.querySelectorAll('path[data-provider="openai"]').find(p => !p.hasAttribute("data-source"));
  assert.equal((official.getAttribute("d").match(/M/g) || []).length, 2);
  assert.match(must(quota, 'path[data-source="local"]').getAttribute("d"), / V/);
});

test("a thinned official series keeps the same coverage in Overview and OpenAI", async t => {
  const { ctx, get } = await fixture(t);
  const slot = get("ov-r2a");
  const point = mins => ({ at: stamp(now - mins * minute), usedPercent: 40, resetAt: stamp(now + day) });
  const line = (scopeKey, points) => ({ provider: "openai", scopeKey, poolKey: "primary", points });
  for (const [since, gap] of [[point(140).at, false], [point(20).at, true], [undefined, true]]) {
    ctx.rangeState.quotaData = [line("official", [point(101), point(100), { ...point(20), continuousSince: since }, point(19)]),
      line("legacy", [point(60)])];
    mount(t, renderQuotaHistoryChart, slot, ctx);
    assert.equal(!!slot.querySelector('path[data-source="local"]'), gap);
    const official = slot.querySelectorAll('path[data-provider="openai"]').find(p => !p.hasAttribute("data-source"));
    assert.equal((official.getAttribute("d").match(/M/g) || []).length, gap ? 2 : 1);
  }
  ctx.rangeState.quotaData = [
    line("official", [{ ...point(100), continuousSince: point(120).at }, point(90)]),
    line("legacy", [point(110)]),
  ];
  mount(t, renderQuotaHistoryChart, slot, ctx);
  assert.ok(!slot.querySelector('path[data-source="local"]'), "the first surviving point can prove earlier official coverage");
  ctx.rangeState.quotaData = [
    line("official", [point(101), point(100), { ...point(20), continuousSince: point(50).at }, point(19)]),
    line("legacy", [point(60), point(40)]),
  ];
  mount(t, renderQuotaHistoryChart, slot, ctx);
  assert.equal(must(slot, 'path[data-source="local"]').getAttribute("d"), "",
    "only the reading at -60 survives; the run that starts at -50 covers -40");
  assert.equal(must(slot, ".history-singletons").children.length, 1);
});

const quotaAt = mins => now - 12 * hour + mins * minute;
const quotaLine = (scopeKey, rows, poolKey = "primary") => ({
  provider: "openai", scopeKey, poolKey,
  points: rows.map(([offset, usedPercent, since, gap]) => ({
    at: stamp(quotaAt(offset)), usedPercent, gap, resetAt: stamp(now + day),
    ...(since != null ? { continuousSince: stamp(quotaAt(since)) } : {}),
  })),
});

test("Overview draws sparse official runs and fills only the gaps outside their original coverage", async t => {
  const { ctx, get } = await fixture(t);
  const slot = get("ov-r2a");
  ctx.rangeState.quotaData = [
    quotaLine("legacy", [[5, 1], [20, 2], [75, 3], [150, 4], [265, 5], [350, 6], [530, 7], [650, 8]]),
    quotaLine("official", [[220, 10, 10], [30, 0], [125, 5], [310, 12], [400, 16], [490, 20, 310], [600, 100]]),
  ];
  const drawn = quotaSpy(ctx);
  mount(t, renderQuotaHistoryChart, slot, ctx);
  const [official, local] = drawn();
  assert.deepEqual(official.points.map(p => [p.remainingPercent, p.breakBefore]), [
    [100, false], [95, false], [90, false], [88, true], [84, false], [80, false], [0, true],
  ]);
  assert.deepEqual(local.points.map(p => p.at), [5, 265, 530].map(quotaAt));
  assert.match(must(slot, ".glance-caption").textContent, /10 次读数/);
  const path = slot.querySelectorAll('path[data-provider="openai"]').find(p => !p.hasAttribute("data-source"));
  assert.equal(path.getAttribute("d").match(/M/g).length, 2);
});

test("Overview keeps a short explicit gap and never lends coverage to a second series in the same window", async t => {
  const { ctx, get } = await fixture(t);
  ctx.rangeState.quotaData = [
    quotaLine("one", [[10, 0], [100, 5], [190, 10, 10], [215, 15, null, "gap"], [245, 20]]),
    quotaLine("two", [[40, 7], [130, 9], [240, 11]]),
    quotaLine("legacy", [[70, 1], [200, 2], [225, 3]]),
  ];
  const drawn = quotaSpy(ctx);
  mount(t, renderQuotaHistoryChart, get("ov-r2a"), ctx);
  const [one, two, local] = drawn();
  assert.deepEqual(one.points.map(p => p.breakBefore), [false, false, false, true, false]);
  assert.deepEqual(two.points.map(p => p.breakBefore), [false, true, true]);
  assert.deepEqual(local.points.map(p => p.at), [quotaAt(200)]);
});

test("Overview expands local lines before dropping covered tails and keeps windows separate", async t => {
  const { ctx, get } = await fixture(t);
  ctx.rangeState.quotaData = [
    quotaLine("official", [[0, 10], [320, 15], [400, 20, 320]]),
    quotaLine("legacy", [[40, 0], [130, 5], [220, 10], [340, 15], [400, 20, 40]]),
    quotaLine("legacy", [[40, 0], [130, 5], [220, 10], [340, 15, 40]], "secondary"),
  ];
  const drawn = quotaSpy(ctx);
  mount(t, renderQuotaHistoryChart, get("ov-r2a"), ctx);
  const locals = drawn().filter(line => line.localObservations);
  assert.deepEqual(locals.map(line => line.points.map(p => p.at)), [
    [40, 130, 220].map(quotaAt), [40, 130, 220, 340].map(quotaAt),
  ]);
  assert.deepEqual(locals.map(line => line.points.map(p => p.breakBefore)),
    [[true, false, false], [false, false, false, false]]);
});

test("Overview applies a service interruption inside a sparse run only to official readings", async t => {
  const { ctx, get } = await fixture(t);
  const slot = get("ov-r2a");
  ctx.api = async () => ({ gaps: [
    { start: stamp(quotaAt(25)), end: stamp(quotaAt(90)), state: "service_not_running" },
    { start: stamp(quotaAt(155)), end: stamp(quotaAt(175)), state: "service_not_running" },
  ] });
  ctx.rangeState.quotaData = [
    quotaLine("official", [[0, 10], [130, 15], [225, 20], [320, 25, 90]]),
    quotaLine("legacy", [[55, 1], [110, 2], [150, 3], [185, 4], [260, 5]]),
  ];
  mount(t, renderQuotaHistoryChart, slot, ctx);
  await turn();
  assert.match(must(slot, ".glance-caption").textContent, /7 次读数/);
  assert.match(must(slot, 'path[data-source="local"]').getAttribute("d"), / V/);
  fire(plot(slot), "keydown", { key: "Home" });
  fire(plot(slot), "keydown", { key: "ArrowRight" });
  fire(plot(slot), "keydown", { key: "ArrowRight" });
  assert.match(must(slot, ".plot-readout").textContent, /09:10.*OpenAI 85%/);
});

test("Overview gap detail compares only actual endpoints of a single known cycle", async t => {
  const { ctx, get } = await fixture(t);
  const quota = get("ov-r2a");
  const boundary = (offset, remaining, reset, gap) => ({
    at: stamp(now + offset * minute + 3000), usedPercent: 100 - remaining, resetAt: reset, gap,
  });
  const reset = stamp(now + day);
  const row = (scopeKey, ...points) => ({ provider: "google", poolKey: "example-gemini", scopeKey, reasons: [], points });
  const before = boundary(-174, 55.2195, reset);
  const after = boundary(-34, 48.0232, reset, "gap");
  const render = rows => {
    ctx.rangeState.quotaData = rows;
    mount(t, renderQuotaHistoryChart, quota, ctx);
  };
  const hover = offset => fire(plot(quota), "pointermove", {
    clientX: 10 + (1 + offset / (24 * 60)) * plot(quota).clientWidth, pointerType: "mouse",
  });
  render([row("one", before, after)]);
  assert.match(must(quota, ".ts-quota-gap-detail").textContent, /没有读数，前后从 55\.22% 降到 48\.02%/);
  hover(-90);
  const detail = must(quota, ".ts-quota-gap-detail");
  assert.match(must(quota, ".plot-readout").textContent, /Google 缺采/);
  assert.match(detail.textContent, /16:06–18:26 没有读数，前后从 55\.22% 降到 48\.02%/);
  assert.ok(plot(quota).querySelectorAll(".point-marker").every(p => p.hidden));
  hover(-20);
  assert.equal(detail.style.visibility, "hidden", "the newest gap is unrelated to this reading");
  fire(plot(quota), "pointerleave", { pointerType: "mouse" });
  assert.notEqual(detail.style.visibility, "hidden");
  assert.match(detail.textContent, /没有读数，前后从 55\.22% 降到 48\.02%/);

  for (const rows of [
    [row("one", before, { ...after, resetAt: stamp(now + 2 * day) })],
    [row("one", { ...before, resetAt: null }, after)],
    [row("one", before), row("two", after)],
  ]) {
    render(rows);
    hover(-90);
    assert.equal(detail.hidden, true);
    assert.doesNotMatch(plot(quota).getAttribute("aria-valuetext"), /降7\.20点/);
  }
});

for (const input of ["mouse", "touch", "keyboard"]) {
  test("Overview keeps the " + input + " flow reading when minute boundaries move", async t => {
    const { ctx, get, doc } = await fixture(t);
    const slot = get("ov-r2b");
    function paint(end, base) {
      ctx.rangeState.flowHeader = { asOf: stamp(end) };
      ctx.rangeState.flowData = ["openai", "anthropic"].map((provider, n) => ({
        provider, bucketSeconds: 60, buckets: Array.from({ length: 60 }, (_, i) => ({
          from: stamp(end - hour + i * minute), exact: base + n * 100 + i,
        })),
      }));
      if (end !== now) ctx.rangeState.flowData.reverse();
      return mount(t, renderTokenFlowChart, slot, ctx);
    }
    const first = paint(now, 100);
    const frame = plot(slot), dock = must(slot, ".plot-readout");
    const key = key => fire(frame, "keydown", { key });
    if (input === "keyboard") {
      frame.focus();
      key("Home");
      for (let i = 0; i < 4; i++) key("PageDown");
      key("ArrowUp");
    } else {
      fire(frame, input === "touch" ? "pointerup" : "pointermove",
        { pointerType: input, clientX: 10 + frame.clientWidth * 40 / 60 });
      if (input === "touch") fire(frame, "pointerleave", { pointerType: input });
    }
    const keyboard = input === "keyboard";
    assert.match(frame.getAttribute("aria-valuetext"), keyboard ? /18:40–18:41；Anthropic 240/ : /18:40–18:41；OpenAI 140/);
    first.dispose();
    // 18:40:15–18:41:15 (index 39) still covers 45s of the minute we chose.
    paint(now + 75000, 500);
    await turn();
    assert.strictEqual(plot(slot), frame);
    assert.equal(doc.activeElement === frame, keyboard);
    assert.equal(dock.hidden, false);
    assert.equal(frame.getAttribute("aria-valuetext"), "12/13 18:40–18:41；" +
      (keyboard ? "Anthropic 639；OpenAI 539" : "OpenAI 539；Anthropic 639"));
    assert.equal(must(frame, ".hover-crosshair.visible").getAttribute("x1"), "585.00");
    assert.equal(frame.getAttribute("aria-valuenow"), "39");
    if (keyboard) {
      key("ArrowLeft");
      assert.match(frame.getAttribute("aria-valuetext"), /18:39–18:40；Anthropic 638/);
      fire(frame, "blur");
    } else if (input === "touch") key("Escape");
    else fire(frame, "pointerleave", { pointerType: input });
    paint(now + 90000, 700);
    assert.equal(dock.hidden, true);
    assert.equal(frame.getAttribute("aria-valuetext"), null);
  });
}

for (const [key, count, seconds] of [["1h", 60, 60], ["6h", 72, 300], ["24h", 96, 900],
  ["7d", 168, 3600], ["30d", 180, 14400], ["90d", 180, 43200]]) {
  test("rolling " + key + " flow stays anchored to the original bucket across repeated refreshes", async t => {
    const { ctx, get } = await fixture(t), slot = get("ov-r2b");
    const width = seconds * 1000, chosen = count * 2 / 3, start = now - count * width;
    const burst = start + chosen * width + width / 3; // 18:40:20 for 1h
    function paint(shift) {
      ctx.rangeState.flowKey = key;
      ctx.rangeState.flowHeader = { asOf: stamp(now + shift) };
      ctx.rangeState.flowData = [{ provider: "openai", bucketSeconds: seconds,
        buckets: Array.from({ length: count }, (_, i) => {
          const from = start + shift + i * width;
          return { from: stamp(from), exact: from <= burst && burst < from + width ? 900 : 0 };
        }) }];
      mount(t, renderTokenFlowChart, slot, ctx);
    }
    paint(0);
    const frame = plot(slot), step = key === "1h" ? 15000 : 60000;
    fire(frame, "pointermove", { pointerType: "mouse", clientX: 10 + frame.clientWidth * chosen / count });
    assert.match(frame.getAttribute("aria-valuetext"), /OpenAI 900$/);
    for (const [shift, index, tokens] of [[step, chosen, 900], [width / 2 - 1, chosen, 0],
      [width / 2, chosen - 1, 900], [width / 2 + 1, chosen - 1, 900], [width, chosen - 1, 900],
      [width + step, chosen - 1, 900], [width * 2 + step, chosen - 2, 900]]) {
      paint(shift);
      assert.equal(must(slot, ".ts-readout-val").textContent, String(tokens), "shift " + shift);
      assert.equal(frame.getAttribute("aria-valuenow"), String(index), "shift " + shift);
    }
  });
}

test("staggered v3 flow follows the selected account while the other keeps its older curve", async t => {
  const { ctx, get } = await fixture(t), slot = get("an-r2b");
  const [a, b] = ctx.schemeB.accounts;
  const buckets = (shift, value) => [7, value, 8].map((exact, i) => ({
    from: stamp(now - (21 - i) * minute + shift), exact, gap: exact == null ? "no_coverage" : null,
  }));
  b.flow = buckets(0, 42);
  const paint = (shift, value) => {
    a.flow = buckets(shift, value);
    ctx.schemeB.header = { asOf: stamp(now + shift) };
    mount(t, renderTokenFlowChart, slot, ctx);
  };
  paint(0, 900);
  const frame = plot(slot);
  fire(frame, "pointermove", { pointerType: "mouse", clientX: 10 + frame.clientWidth * 2 / 3 });
  ctx.schemeB.accounts = [b, a];
  for (const [shift, value] of [[15000, 900], [16000, null], [17000, 0]]) {
    paint(shift, value);
    assert.equal(frame.querySelectorAll(".line-path").length, 2);
    assert.deepEqual(slot.querySelectorAll(".ts-readout-val").map(el => el.textContent), [String(value ?? "暂无"), "42"]);
    assert.equal(must(frame, ".hover-crosshair.visible").getAttribute("x1"), "600.00");
  }
  a.scopeKey = "replacement";
  paint(17000, 0);
  assert.equal(frame.getAttribute("aria-valuetext"), null);
  assert.ok(must(slot, ".plot-readout").hidden);
});

async function personalFlowOnly(t) {
  const { ctx, get } = await fixture(t), slot = get("an-r2b");
  const burst = now - 20 * minute + 20000;
  function paint(shift = 0, scopeKey = "personal-a") {
    const { asOf, accounts: [, personal] } = wirePacket(scheme, { at: now + shift });
    personal.scopeKey = scopeKey;
    personal.exact48h = personal.models48h[0].exact = 900;
    for (const b of personal.flow) b.exact = Date.parse(b.from) <= burst && burst < Date.parse(b.to) ? 900 : 0;
    ctx.schemeB = { header: { asOf }, activeAccount: "personal",
      accounts: [{ slot: "school", state: "missing", scopeKey: null, flow: [] }, personal] };
    mount(t, renderTokenFlowChart, slot, ctx);
  }
  paint();
  assert.equal(pressed(slot, "filter", "all"), "true");
  return { slot, paint, read: () => plot(slot).getAttribute("aria-valuetext") };
}

test("v3 flow with an empty school slot follows the personal minute through a half-bucket tie", async t => {
  const { slot, paint, read } = await personalFlowOnly(t);
  const key = key => fire(plot(slot), "keydown", { key });
  plot(slot).focus();
  key("Home");
  for (let i = 0; i < 4; i++) key("PageDown");
  assert.match(read(), /个人 900/);
  paint(15000);
  assert.match(read(), /个人 900/);
  // Both neighbours overlap the original minute by 30s. Only the earlier one contains 18:40:20.
  paint(30000);
  assert.match(read(), /个人 900/);
  assert.match(read(), /机构 暂无/);
  assert.equal(plot(slot).getAttribute("aria-valuenow"), "39");
  key("ArrowLeft");
  assert.match(read(), /个人 0/);
  assert.equal(plot(slot).getAttribute("aria-valuenow"), "38");
});

test("v3 flow with an empty school slot clears the hover when an identical personal total changes owners", async t => {
  const { slot, paint, read } = await personalFlowOnly(t);
  fire(plot(slot), "pointermove", { pointerType: "mouse", clientX: 10 + plot(slot).clientWidth * 40 / 60 });
  assert.match(read(), /个人 900/);
  paint(0, "personal-b");
  assert.equal(read(), null);
  assert.ok(must(slot, ".plot-readout").hidden);
});

async function personalStoreFlow(t) {
  const doc = documentFixture(), root = doc.getElementById("anthropic-view");
  const slot = doc.getElementById("an-r2b");
  let offset = 0, seq = 0, switched = false;
  t.mock.method(Date, "now", () => now + offset);
  const store = createSupplierStore({ navigationId: "v3-owner", now: () => now + offset, fetchJson: async path => {
    assert.ok(path.startsWith(scheme));
    const reply = wirePacket(path, { at: now + offset, snapshotSeq: ++seq, scopeEpoch: switched ? 2 : 1, coverage: "partial" });
    const [school, personal] = reply.accounts;
    Object.assign(school, { state: "missing", scopeKey: null, reasons: ["missing_account"], flow: [],
      history: [], pools: [], bottlenecks: [], models48h: [], exact48h: null });
    if (switched) personal.scopeKey = "personal-b";
    const events = switched ? [[now - 22000, 75]] : [[now - 36 * minute - 16000, 613], [now - 22000, 184]];
    personal.exact48h = personal.models48h[0].exact = events.reduce((sum, [, n]) => sum + n, 0);
    for (const b of personal.flow) {
      b.exact = events.find(([at]) => Date.parse(b.from) <= at && at < Date.parse(b.to))?.[1] ?? 0;
    }
    return reply;
  } });
  t.after(() => store.dispose());
  const send = async () => assert.equal((await store.request(scheme, { force: true })).status, "accepted");
  await send();
  const loader = createVariantOrchestrator({ document: doc, store, shell: createGlanceShell(doc),
    config: parseVariantConfig("?variant=v3&preview=0"), accountLabels: ACCOUNT_LABELS,
    format: { ...format, localZone: () => "UTC" }, importModule: path => import(new URL(path, web)) });
  const view = (await loader.loadView("anthropic"))(root);
  t.after(() => view.dispose());
  view.render("mount");
  assert.equal(pressed(slot, "filter", "all"), "true");
  const frame = plot(slot);
  const key = key => fire(frame, "keydown", { key });
  const read = () => ({
    text: frame.getAttribute("aria-valuetext"),
    index: frame.getAttribute("aria-valuenow"),
    x: frame.querySelector(".hover-crosshair.visible")?.getAttribute("x1") ?? null,
    visible: !must(slot, ".plot-readout").hidden,
    values: slot.querySelectorAll(".ts-readout-val").map(b => b.textContent),
  });
  const refresh = async (dt, replace = false) => {
    offset = dt; switched = replace;
    await send(); view.render("store"); await turn();
    assert.strictEqual(plot(slot), frame);
    return read();
  };
  frame.focus();
  assert.match(read().text, /个人 184；机构 暂无/);
  key("ArrowUp");
  assert.match(read().text, /机构 暂无；个人 184/);
  key("Escape");
  assert.deepEqual([read().text, read().visible, doc.activeElement === frame], [null, false, true]);
  return { read, key, refresh, point: () => fire(frame, "pointermove", {
    pointerType: "mouse", clientX: 10 + frame.clientWidth * 24 / 60,
  }) };
}

test("v3 flow re-hovered after empty school rotation and Escape keeps the measured zero across a 14 s roll", async t => {
  const { point, read, refresh, key } = await personalStoreFlow(t);
  point();
  const selected = read();
  assert.match(selected.text, /机构 暂无；个人 0/);
  assert.deepEqual([selected.index, selected.x], ["24", "360.00"]);
  const rolled = await refresh(14000);
  point();
  const again = read();
  assert.deepEqual(rolled, again);
  assert.match(rolled.text, /机构 暂无；个人 0/);
  assert.deepEqual([rolled.index, rolled.x], ["24", "360.00"]);
  key("ArrowLeft");
  const left = read();
  assert.match(left.text, /机构 暂无；个人 613/);
  assert.deepEqual([left.index, left.x], ["23", "345.00"]);
});

test("v3 flow re-selected with End after empty school rotation and Escape clears when personal changes owners", async t => {
  const { key, read, refresh } = await personalStoreFlow(t);
  key("End");
  assert.match(read().text, /机构 暂无；个人 184/);
  const switched = await refresh(0, true);
  assert.deepEqual([switched.text, switched.visible, switched.x], [null, false, null]);
  key("End");
  assert.match(read().text, /个人 75(?:；|$)/);
});

test("v3 flow returns from a held series and moves one displayed minute per arrow", async t => {
  const { ctx, get, doc } = await fixture(t, { googleBucket: 60 }), slot = get("ov-r2b");
  const paint = () => mount(t, renderTokenFlowChart, slot, ctx);
  const key = key => fire(doc.activeElement, "keydown", { key });
  const read = () => plot(slot).getAttribute("aria-valuetext");
  const held = ctx.rangeState.flowData.find(row => row.provider === "anthropic");
  for (const [i, b] of held.buckets.entries()) b.exact = i + 12;
  paint();
  plot(slot).focus();
  key("Home");
  for (let i = 0; i < 3; i++) key("PageDown");
  key("ArrowUp");
  assert.match(read(), /18:30[^；]*；Anthropic 42；/);

  // The pending Anthropic line now follows OpenAI and Google, which have rolled by 15s.
  const [current, , google] = wirePacket(bootstrap, { at: now + 15000, googleBucket: 60 }).views.overview.tokenFlow;
  current.buckets[28].exact = 3;
  current.buckets[29].exact = 7;
  Object.assign(current.buckets[30], { exact: null, gap: "no_coverage" });
  ctx.rangeState.flowHeader = { asOf: stamp(now + 15000) };
  ctx.rangeState.flowData = [current, google, held];
  paint();
  assert.match(read(), /^[^；]+；Anthropic 42；/);
  key("ArrowDown");
  assert.match(read(), /^[^；]+；Google /);
  key("ArrowDown");
  const picked = read();
  assert.match(picked, /^[^；]+；OpenAI (7|暂无)；/);
  paint();
  assert.equal(read(), picked);
  // Either landing steps across the shared timeline, including staggered sibling ticks and gaps.
  const gap = picked.includes("OpenAI 暂无");
  key("ArrowLeft");
  assert.match(read(), gap ? /18:30；OpenAI 7；.*Anthropic 42/ : /18:29；OpenAI 3；/);
  key("ArrowLeft");
  assert.match(read(), gap ? /18:29；OpenAI 7；/ : /18:28；OpenAI 3；/);
  key("ArrowRight"); key("ArrowRight");
  assert.equal(read(), picked, "left and right must return to the displayed minute");
  if (!gap) { key("ArrowRight"); key("ArrowRight"); }
  assert.match(read(), /18:30；OpenAI 暂无；/);
});

test("Anthropic flow drops a reading when the same slot receives a different account with identical totals", async t => {
  const { ctx, get } = await fixture(t);
  const slot = get("an-r2b"), account = ctx.schemeB.accounts.find(row => row.slot === "school");
  const paint = () => mount(t, renderTokenFlowChart, slot, ctx);
  paint();
  const filter = must(slot, '[data-filter="school"]');
  filter.click();
  const frame = plot(slot), dock = must(slot, ".plot-readout");
  fire(frame, "keydown", { key: "Home" });
  assert.match(frame.getAttribute("aria-valuetext"), /机构/);
  account.scopeKey = "replacement-scope";
  paint();
  assert.equal(dock.hidden, true);
  assert.equal(dock.textContent, "");
  assert.equal(frame.getAttribute("aria-valuetext"), null);
  assert.equal(filter.getAttribute("aria-pressed"), "true");
  account.flow[0].exact = 42;
  paint();
  assert.equal(dock.hidden, true);
  fire(frame, "keydown", { key: "Home" });
  assert.match(frame.getAttribute("aria-valuetext"), /机构 42/);
  assert.doesNotMatch(slot.outerHTML, /replacement-scope|opaque-school/);
  ctx.rangeState.flowLoading = true;
  account.scopeKey = "another-scope";
  paint();
  assert.equal(dock.hidden, true, "a pending range may keep the current account only");
  assert.equal(frame.getAttribute("aria-valuetext"), null);
});

test("Overview keeps real Token totals with incomplete coverage and distinguishes absent buckets", async t => {
  const { ctx, get } = await fixture(t);
  const flow = get("ov-r2b");
  ctx.rangeState.flowData = [{
    provider: "openai", bucketSeconds: 60, buckets: [
      { from: stamp(now - 3 * minute), exact: null, gap: "no_coverage" },
      { from: stamp(now - 2 * minute), exact: 12345, gap: "partial" },
      { from: stamp(now - minute), exact: 23456, gap: "source_gap" },
    ],
  }];
  mount(t, renderTokenFlowChart, flow, ctx);
  assert.match(must(flow, ".glance-caption").textContent, /2 个点只记到一部分/);
  const readout = must(flow, ".plot-readout");
  fire(plot(flow), "keydown", { key: "Home" });
  assert.match(readout.textContent, /OpenAI 暂无/);
  fire(plot(flow), "keydown", { key: "ArrowRight" });
  assert.match(readout.textContent, /12,345.*部分覆盖/);
  fire(plot(flow), "keydown", { key: "ArrowRight" });
  assert.match(readout.textContent, /23,456.*部分覆盖/);
});

function rangeRequest(ctx, kind) {
  const requests = [];
  ctx[kind === "quota" ? "setQuotaRange" : "setFlowRange"] = (...args) => {
    ctx.rangeState[kind + "Loading"] = true;
    ctx.rangeState[kind + "Error"] = null;
    return new Promise(resolve => requests.push({ args, resolve }));
  };
  return requests;
}

test("a withdrawn quota leaves the chart even while a requested range is loading", async t => {
  const { ctx, get } = await fixture(t);
  const slot = get("gg-r2a");
  mount(t, renderQuotaHistoryChart, slot, ctx);
  assert.ok(slot.querySelectorAll(".quota-history-line").length);
  ctx.rangeState.quotaLoading = true;
  ctx.rangeState.quotaData = ctx.rangeState.quotaData.filter(line => line.provider !== "google");
  mount(t, renderQuotaHistoryChart, slot, ctx);
  assert.equal(slot.querySelectorAll(".quota-history-line").length, 0);
  assert.match(must(slot, "[data-v3-chart-status]").textContent, /读取中/);
});

for (const sameAccount of [false, true])
test("Google 7-day history " + (sameAccount ? "survives a new scope for the same account" : "leaves when the account changes")
    + " during a 14-day request", async t => {
  t.mock.method(Date, "now", () => now);
  const doc = documentFixture();
  globalThis.window = { location: { protocol: "http:" } }; // Enable the loader's silent range re-read.
  t.after(() => { delete globalThis.window; });
  let epoch = 1;
  const google = row => row.provider === "google";
  const nextRef = sameAccount ? "ref-a" : "ref-b";
  function reply(path, { headers }) {
    const scopeKey = "g" + epoch, poolKey = "p" + epoch;
    const pool = { groupName: "Gemini Models", poolName: "Weekly", windowSeconds: 604800 };
    // Both cases get a fresh snapshot, new scope and new balance. Only membership differs.
    const wire = wirePacket(path, { at: epoch === 1 ? now - 5000 : now, scopeEpoch: epoch,
      snapshotSeq: epoch, remainingPercent: epoch === 1 ? 68 : 21, coverage: "partial" });
    if (wire.instances) {
      wire.instances[0].instanceKey = scopeKey;
      Object.assign(wire.instances[0].pools[0], pool, { poolKey });
      return wire;
    }
    // Give both loaders the same range payload, including the one predating the opt-in header.
    if (wire.quotaHistory || headers?.["X-TokenScope-History-Refs"] === "1")
      wire.historyMembers = { google: [{ scopeKey, slot: null, historyRef: epoch === 1 ? "ref-a" : nextRef }], anthropic: null };
    for (const panel of wire.views ? [wire.views.overview, wire.views.google] : [wire]) {
      if (panel.balances) Object.assign(panel.balances.find(google), { scopeKey, poolKey });
      const line = panel.quotaHistory.find(google);
      Object.assign(line, { scopeKey, poolKey, pool });
      // The weekly packet, unlike the one-day bootstrap, has a point two days back.
      if (wire.days === 7) Object.assign(line.points[0], { at: stamp(now - 2 * day), usedPercent: epoch === 1 ? 10 : 40 });
    }
    return wire;
  }

  const store = createSupplierStore({ now: () => now, navigationId: "v3-week", includeQuickLook: true, fetchJson: reply });
  t.after(() => store.dispose());
  const feed = async path => assert.equal((await store.request(path)).status, "accepted", path);
  const boot = bootstrap + "?tz=UTC";
  await feed(boot);
  await feed(observations);
  const requests = [];
  const loader = createVariantOrchestrator({ document: doc, config: parseVariantConfig("?variant=v3&preview=0"),
    store, shell: createGlanceShell(doc), accountLabels: ACCOUNT_LABELS, format: { ...format, localZone: () => "UTC" },
    api: (path, options) => new Promise((resolve, reject) => requests.push({
      path, signal: options.signal, answer: () => resolve(reply(path, options)), reject,
    })),
  });
  const view = (await loader.loadView("google"))(doc.getElementById("google-view"));
  t.after(() => view.dispose());
  view.render("mount");
  const slot = doc.getElementById("gg-r2a");
  function requested(days) {
    const request = requests.shift();
    assert.ok(request.path.startsWith(history + "?days=" + days + "&"), request.path);
    return request;
  }
  async function choose(days) {
    must(slot, 'button[data-range="' + days + 'd"]').click();
    await turn();
    assert.match(chartStatus(slot), /读取中/);
    return requested(days);
  }
  const percentages = text => text?.match(/[\d.]+%/g) ?? [];
  function chart(key) {
    const frame = plot(slot);
    if (key) fire(frame, "keydown", { key });
    return {
      lines: slot.querySelectorAll(".quota-history-line").map(path => path.getAttribute("d")),
      readout: percentages(must(slot, ".plot-readout").textContent),
      aria: percentages(frame.getAttribute("aria-valuetext")),
    };
  }

  function checkWeek(start, end) {
    const path = must(slot, ".quota-history-line").getAttribute("d");
    assert.match(path, /^M/);
    const reading = value => ({ lines: [path], readout: [value], aria: [value] });
    assert.deepEqual(chart("Home"), reading(start));
    assert.deepEqual(chart("End"), reading(end));
    return reading(end);
  }

  const week = await choose(7);
  week.answer();
  await turn();
  const first = checkWeek("90%", "68%");
  const fortnight = await choose(14);
  assert.deepEqual(chart("End"), first);

  epoch = 2;
  await feed(boot);
  view.render("snapshot");
  const line = readVariantData(store, "UTC").panel.history.find(google);
  assert.deepEqual([line.scopeKey, line.historyRef, 100 - line.points.at(-1).usedPercent], ["g2", nextRef, 21]);
  const afterBootstrap = chart();
  await feed(observations);
  view.render("snapshot");
  await turn();
  const live = readVariantData(store, "UTC").agObs.pools[0];
  assert.deepEqual([live.instanceKey, live.current.remainingPercent], ["g2", 21]);
  assert.ok(fortnight.signal.aborted);
  const reread = requested(7);
  const whileReading = chart("End");
  fortnight.reject(new Error("aborted"));
  reread.reject(new Error("offline"));
  await turn();
  assert.match(chartStatus(slot), /读取失败/);
  assert.equal(pressed(slot, "range", "7d"), "true");
  const expected = sameAccount ? first : { lines: [], readout: [], aria: [] };
  assert.deepEqual({ afterBootstrap, whileReading, afterFailure: chart("End") },
    { afterBootstrap: expected, whileReading: expected, afterFailure: expected });

  const retry = await choose(7);
  retry.answer();
  await turn();
  assert.match(chartStatus(slot), /截至/);
  const next = checkWeek("60%", "21%");
  assert.notDeepEqual(next.lines, first.lines);
});

test("T10: failed and superseded selections restore committed pills, keep curves, and cannot repaint disposed slots", async t => {
  const { ctx, get } = await fixture(t);
  const root = get("gg-r2a"), req = rangeRequest(ctx, "quota");
  const live = mount(t, renderQuotaHistoryChart, root, ctx);
  const prior = plot(root);
  const pill = key => must(root, '[data-range="' + key + '"]');
  pill("7d").click();
  pill("14d").click();
  pill("7d").click();
  assert.deepEqual(req.map(x => x.args), [[7], [14], [7]]);
  assert.strictEqual(plot(root), prior);
  assert.equal(pressed(root, "range", "7d"), "true");
  req[0].resolve(false);
  req[1].resolve(false);
  await turn();
  assert.equal(pressed(root, "range", "7d"), "true");
  assert.match(must(root, "[data-v3-chart-status]").textContent, /读取中/);

  ctx.rangeState.quotaLoading = false;
  ctx.rangeState.quotaError = "request_failed";
  req[2].resolve(false);
  await turn();
  assert.strictEqual(plot(root), prior);
  assert.equal(pressed(root, "range", "1d"), "true");
  assert.equal(pressed(root, "range", "7d"), "false");
  assert.ok(pill("1d").classList.contains("active"));
  assert.ok(!pill("7d").classList.contains("active"));
  assert.match(must(root, "[data-v3-chart-status]").textContent, /本机读取失败/);
  pill("7d").click();
  live.dispose();
  await turn();
  req[3].resolve(false);
  await turn();
  assert.equal(root.querySelector(".ts-chart"), null);
});

test("T11: overview filters survive remount; Anthropic pills and rows agree and aggregate flow remains visible", async t => {
  const { ctx, get } = await fixture(t);
  const ov = get("ov-r2a");
  const first = renderQuotaHistoryChart(ov, ctx);
  const anthPill = must(ov, '[data-filter="anthropic"]');
  anthPill.click();
  anthPill.focus();
  first.dispose();
  ctx.rangeState.quotaData[0].points[0].usedPercent = 42;
  mount(t, renderQuotaHistoryChart, ov, ctx);
  assert.equal(ctx.filterState.quotaProvider, "anthropic");
  assert.equal(pressed(ov, "filter", "anthropic"), "true");
  assert.equal(ov.ownerDocument.activeElement, anthPill);
  assert.equal(ov.ownerDocument.activeElement.dataset.filter, "anthropic");
  assert.doesNotMatch(must(ov, ".chart-legend").textContent, /OpenAI|Google/);

  const an = get("an-r2b"), aq = get("an-r2a"), requests = rangeRequest(ctx, "flow");
  for (const id of ["an-r1a", "an-r1b"]) must(get(id), ".glance-body").innerHTML = '<button class="v3-pool-row" aria-pressed="false"></button>';
  mount(t, renderQuotaHistoryChart, aq, ctx);
  let activeFilterKey;
  ctx.charts = { ...charts, renderMultiTokenFlowChart(host, opts) {
    activeFilterKey = opts.activeFilterKey;
    return charts.renderMultiTokenFlowChart(host, opts);
  } };
  mount(t, renderTokenFlowChart, an, ctx);
  must(an, '[data-filter="school"]').click();
  assert.equal(an.dataset.v3Filter, "school");
  assert.equal(aq.dataset.v3Filter, "school");
  assert.equal(must(get("an-r1a"), ".v3-pool-row").getAttribute("aria-pressed"), "true");
  assert.equal(must(get("an-r1b"), ".v3-pool-row").getAttribute("aria-pressed"), "false");
  assert.match(must(an, ".chart-legend").textContent, /机构/);
  assert.doesNotMatch(must(an, ".chart-legend").textContent, /个人/);

  const before = plot(an);
  must(an, '[data-range="6h"]').click();
  assert.deepEqual(requests[0].args, ["6h", "6h", 300]);
  assert.strictEqual(plot(an), before);
  ctx.rangeState.flowKey = "6h";
  ctx.rangeState.flowData = wirePacket("/api/v1/overview/token-flow?range=6h&bucketSeconds=300").tokenFlow;
  ctx.rangeState.flowLoading = false;
  requests[0].resolve(true);
  await turn();
  assert.deepEqual(an.querySelectorAll('[data-filter][aria-disabled="true"]').map(el => el.textContent), ["机构", "个人"]);
  assert.equal(pressed(an, "filter", "all"), "true");
  assert.strictEqual(plot(an), before);
  assert.ok(!plot(an).classList.contains("empty"));
  assert.match(must(an, ".chart-legend").textContent, /Anthropic 合计/);
  assert.match(must(an, ".glance-caption").textContent, /只有近 1 小时分账号/);
  assert.equal(an.dataset.v3Filter, "school", "remember account for returning to 1h");
});

test("a dedicated Neon effort variant has one real usage card and never borrows an unbound pool", async t => {
  const { ctx, get } = await fixture(t);
  const { createGoogleVariantView } = await import(new URL("provider-views.js", v3));
  const model = ctx.panel.models.find(row => row.provider === "google");
  model.model = "gemini-4-neon-xhigh";
  model.exact = 40392469;
  const view = mount(t, createGoogleVariantView, get("google-view"), ctx);
  view.render("mount");
  const root = get("gg-r1a");
  assert.equal(root.querySelectorAll("[data-v3-card]").length, 1);
  assert.match(root.textContent, /Gemini 4 Neon.*[Xx]High/s);
  assert.match(root.textContent, /40,392,469/);
  assert.doesNotMatch(root.textContent, /未记录 Neon|额度对应未证实|68%/);
  model.exact = 0;
  view.render("store");
  assert.match(must(root, ".balance-primary").textContent, /^0$/);
  ctx.panel.models.push({provider:"google",model:"gemini-4-neon",exact:42,reasons:[]});
  view.render("store");
  assert.equal(root.querySelectorAll("[data-v3-card]").length, 2);
});

test("an unconfirmed model limit may show a matching window estimate, never one of another account or reset", async t => {
  const { ctx, get } = await fixture(t);
  const { createAnthropicVariantView } = await import(new URL("provider-views.js", v3));
  const a = ctx.schemeB.accounts.find(r => r.slot === "personal");
  const pool = a.pools.find(p => p.scope === "weekly_all");
  a.state = "partial";
  a.pools = [pool];
  a.bottlenecks[0] = { family: "opus", remainingPercent: null, gap:"pool_unavailable",
    applicablePoolKeys:[pool.poolKey], limitingPoolKeys:[] };
  const quote = {slot:"personal", windowScope:"weekly_all", remainingPercent:pool.remainingPercent,
    observedAt:pool.observedAt, resetsAt:pool.resetAt, models:[{modelId:"claude-opus-5-6",
      remainingPercent:pool.remainingPercent, resetsAt:pool.resetAt, leftTokens:7362, roundTokens:10826}]};
  ctx.heroEstimates = { asOf: stamp(now), anthropic: {accounts:[quote]} };
  const view = mount(t, createAnthropicVariantView, get("anthropic-view"), ctx);
  const card = () => must(get("an-r1b"), '[data-v3-card="anthropic:personal:opus"]');
  view.render("mount");
  assert.match(card().textContent, /7 天额度.*预计.*7,?362/s);
  assert.doesNotMatch(card().textContent, /其他限制未确认/);
  const entry = must(card(), "a.v3-basis");
  assert.equal(entry.getAttribute("href"), "#claude-pools");
  assert.equal(card().querySelectorAll("a.v3-basis").length, 1);
  const basis = plain(entry.getAttribute("aria-label"));
  assert.match(basis, /预计剩余 7,362 Token/);
  assert.match(basis, /重置 今天 20:00 · 按这份额度估算 · 查看各账户额度/);
  assert.doesNotMatch(get("an-r1a").textContent, /7,?362/);
  for (const change of [{slot:"school"}, {resetsAt:stamp(now + 50000)}]) {
    ctx.heroEstimates.anthropic.accounts = [{...quote,...change}];
    view.render("store");
    assert.doesNotMatch(card().textContent, /7,?362/);
  }
  // An estimate of an earlier percentage of the same window is named by it.
  ctx.heroEstimates.anthropic.accounts = [{ ...quote, observedAt: stamp(now - 3600000), remainingPercent: quote.remainingPercent + 1,
    models: [{ ...quote.models[0], remainingPercent: quote.remainingPercent + 1 }] }];
  view.render("store");
  assert.match(card().textContent, new RegExp(`7 天额度 ${quote.remainingPercent + 1}% · 18:00.*7,?362`, "s"));
  // A row that the store withdrew keeps it as well, and after its lifetime says from when it is.
  ctx.heroEstimates.anthropic.accounts = [quote];
  pool.observedAt = stamp(now - 3600000);
  quote.observedAt = pool.observedAt;
  view.render("store");
  assert.match(card().textContent, new RegExp(`7 天额度 ${quote.remainingPercent}% · 18:00.*7,?362`, "s"));
});

test("an official offer is one plain line on the account for which it counts, until it ends", async t => {
  const { ctx, get } = await fixture(t);
  const { createAnthropicVariantView } = await import(new URL("provider-views.js", v3));
  const row = { slot: "personal", windowScope: "", models: [], offer: { until: stamp(now + 3600000), factor: 2, source: "https://support.claude.com/" } };
  ctx.heroEstimates = { asOf: stamp(now), anthropic: { accounts: [row, { ...row, slot: "school", offer: undefined }] } };
  const view = mount(t, createAnthropicVariantView, get("anthropic-view"), ctx);
  const lines = id => [...get(id).querySelectorAll("[data-v3-offer]")].map(line => plain(line.textContent));
  view.render("mount");
  assert.equal(lines("an-r1b").length, 1);
  assert.match(lines("an-r1b")[0], /^官方活动：到 \d\d\/\d\d 20:00 前，用量只算一半$/);
  assert.equal(must(get("an-r1b"), "[data-v3-offer]").getAttribute("title"), null);
  // The cards of both accounts share four rows. With a fifth part the foot lay under the models on a wide screen.
  for (const id of ["an-r1a", "an-r1b"]) assert.equal(must(get(id), ".glance-body").children.length, 4);
  assert.deepEqual(lines("an-r1a"), []);
  row.offer = { ...row.offer, factor: 1.5 };
  view.render("store");
  assert.match(lines("an-r1b")[0], /前，用量只算 67%$/);
  row.offer = { ...row.offer, until: stamp(now) };
  view.render("store");
  assert.deepEqual(lines("an-r1b"), []);
});

test("Gemini estimates require the unique matching live group even if a retired name looks similar", async t => {
  const { ctx, get } = await fixture(t);
  const { createGoogleVariantView } = await import(new URL("provider-views.js", v3));
  const pools = ctx.agObs.instances[0].pools, pool = pools[0];
  pool.groupName = "Gemini Models";
  const quote = { windowKind:"5h", resetsAt: pool.current.resetAt, observedAt:pool.current.checkedAt,
    remainingPercent:pool.current.remainingPercent, leftTokens: 3672, roundTokens: 5400 };
  ctx.heroEstimates = { google:{windows:[quote]} };
  const view = mount(t, createGoogleVariantView, get("google-view"), ctx);
  const shown = () => get("gg-r1a").querySelector(".v3-gg-estimates");
  view.render("mount");
  assert.match(shown().textContent, /5 小时.*3,?672/s);
  // Two of the same moment that differ: nobody can tell which one the estimate belongs to.
  const other = { ...pool, poolKey:"another", current: { ...pool.current, remainingPercent: pool.current.remainingPercent - 5 } };
  pools.push(other);
  view.render("store");
  assert.equal(shown()?.textContent, undefined);
  other.current = null;
  view.render("store");
  assert.ok(shown());
  pool.current = {...pool.current, remainingPercent:0};
  view.render("store");
  assert.equal(shown()?.textContent, undefined);
  assert.match(get("gg-r1a").querySelector(".v3-window-cards").textContent, /额度剩余.*0%/s);
  assert.doesNotMatch(get("gg-r1a").textContent, /3,?672/);
  pools.pop();
  pool.current = {...pool.current, resetAt:stamp(now - 1)};
  view.render("store");
  assert.match(get("gg-r1a").querySelector(".v3-window-cards").textContent, /已重置.*重置前.*0%/s);
});

test("Google calls that name no model keep their Tokens, say why, and are given to no model", async t => {
  const { ctx, get } = await fixture(t);
  const { createGoogleVariantView } = await import(new URL("provider-views.js", v3));
  ctx.panel.models = [{ provider: "google", model: "gemini-4-neon-xhigh", exact: 900, reasons: [] },
    { provider: "google", model: null, exact: 56397880, reasons: ["model_unknown"] }];
  mount(t, createGoogleVariantView, get("google-view"), ctx).render("mount");
  const cells = get("gg-r1a").querySelectorAll('[data-v3-cards="gg-models"] .v3-cell');
  const cell = cells.find(node => node.getAttribute("data-v3-card") === "google:-:unknown");
  assert.equal(cells.length, 2);
  assert.match(cell.textContent, /未记录模型名[\s\S]*56,397,880 Token[\s\S]*来源没写模型名，多为自动压缩上下文/u);
  assert.match(must(cell, ".v3-basis").getAttribute("aria-label"), /来源没写模型名/u);
  assert.doesNotMatch(cells.find(node => node !== cell).textContent, /来源没写模型名/u);
});

test("Google default view keeps current Gemini before old names and preserves every card", async t => {
  const { ctx, get } = await fixture(t);
  const { createGoogleVariantView } = await import(new URL("provider-views.js", v3));
  const instance = ctx.agObs.instances[0];
  const base = instance.pools[0];
  const live = { ...base, poolKey: "new", poolName: "Session", groupName: "Gemini Models",
    current: { state: "observed", remainingPercent: 0, usedPercent: 100, checkedAt: stamp(now - 60000), resetAt: stamp(now + 3600000) } };
  instance.pools = [
    { ...live, poolKey: "retired", poolName: "Gemini Models · 5-hour", current: null,
      history: [{ state: "observed", remainingPercent: 12, usedPercent: 88, checkedAt: stamp(now - 3 * hour), resetAt: stamp(now - 2 * hour) }] },
    { ...live, poolKey: "other", groupName: "Claude and GPT", poolName: "shared", current: { ...live.current, remainingPercent: 34, usedPercent: 66 } },
    live,
  ];
  ctx.agObs.pools = instance.pools;
  // One list for the whole page, as in the real one: both names of a pool have the very same figure.
  Object.defineProperty(ctx, "figures", { value: ctx.figures });
  const view = mount(t, createGoogleVariantView, get("google-view"), ctx);
  view.render("mount");
  const cells = get("gg-r1b").querySelectorAll(".v3-cell");
  assert.equal(cells.length, 3);
  assert.match(cells[0].textContent, /^\s*Gemini · 5 小时\s*0%/);
  assert.equal(must(cells[0], '[data-state="live"]').getAttribute("aria-label").includes("0%"), true);
  assert.match(cells[1].textContent, /Claude\/GPT · 5 小时.*34%.*读数/s);
  assert.ok(cells[1].querySelector('[data-state="live"]'), "a pool of other models is as current as those of Gemini");
  assert.equal(cells[2].querySelector('[data-state="live"]'), null);
  assert.ok(cells[2].closest(".v3-past-pools"), "a retired pool remains available separately from current readings");
  assert.match(cells[2].textContent, /16:00 · 余 12%/, "with its own last reading");
  assert.ok(must(cells[2], "a").getAttribute("aria-label").includes("Fixture")
    || must(cells[2], "a").getAttribute("aria-label").includes("Gemini"));
});

test("Google limits have one name each, and an old reading makes room only for a new one of the same limit", async t => {
  const { ctx, get } = await fixture(t);
  const { createGoogleVariantView } = await import(new URL("provider-views.js", v3));
  const instance = ctx.agObs.instances[0], base = instance.pools[0];
  const read = (left, ago, reset) => ({ state: "observed", remainingPercent: left, usedPercent: 100 - left, checkedAt: stamp(now - ago), resetAt: stamp(now + reset) });
  const pool = (poolKey, groupName, poolName, windowSeconds, current) => ({ ...base, poolKey, groupName, poolName, windowSeconds, current, history: [current], transitions: [], reasons: [] });
  const week = 604800, old = pool("old-week", null, "Weekly", week, read(18.3, 6 * hour, 5 * 24 * hour));
  const live = pool("week", "Gemini Models", "Weekly", week, read(6.6, minute, 5 * 24 * hour));
  const others = [pool("other-old", "Claude and GPT models", "Claude and GPT models · Weekly", week, read(16.8, 9 * 24 * hour, 24 * hour)),
    pool("other", null, "Claude and GPT weekly", week, read(99.5, minute, 48 * hour))];
  let figures = ctx.figures;
  Object.defineProperty(ctx, "figures", { get: () => figures });
  const draw = pools => {
    instance.pools = pools; ctx.agObs.pools = pools;
    // The figure of every pool by its own name, as the server makes them.
    const list = new Map(pools.map(p => [googleFigureId(0, p), p]).reverse());
    figures = createQuotaFigures({ now: () => now, setTimer: () => 0, clearTimer() {} });
    figures.take([...list].map(([id, p]) => ({ id, provider: "google", slot: id.split(".")[1], minutes: p.windowSeconds / 60, left: p.current.remainingPercent,
      readAt: p.current.checkedAt, staleAt: stamp(at(p.current.checkedAt) + 17 * minute), resetsAt: p.current.resetAt, hold: null })));
    const view = mount(t, createGoogleVariantView, get("google-view"), ctx);
    view.render("mount");
    return get("gg-r1b").querySelectorAll(".v3-cell").map(cell => [Boolean(cell.closest(".v3-past-pools")), plain(cell.textContent).replace(/\s+/g, " ").trim()]);
  };
  const at = Date.parse, all = draw([old, live, ...others]);
  assert.deepEqual(all.map(([past, text]) => [past, text.match(/^(Gemini|Claude\/GPT) · 7 天/)?.[0]]),
    [[false, "Gemini · 7 天"], [false, "Claude/GPT · 7 天"], [true, "Claude/GPT · 7 天"], [true, "Gemini · 7 天"]].sort((a, b) => a[0] - b[0]), JSON.stringify(all));
  assert.match(must(get("gg-r1b"), ".v3-past-pools h3").textContent, /以前的读数 · 2/);
  const former = all.filter(([past]) => past).map(([, text]) => text).join(" | ");
  assert.match(former, /上次 18\.3% · 13:00 · 重置 12\/18/, "number, time and reset go along");
  assert.match(former, /上次 16\.8% · 12\/04/);
  assert.doesNotMatch(former, /来源写作/, "only on hover and focus");
  const origins = get("gg-r1b").querySelectorAll("[data-origin]").map(node => [node.getAttribute("data-origin"), node.getAttribute("aria-label")]);
  assert.deepEqual(origins.map(([origin]) => origin).sort(), ["来源写作 Claude and GPT models · Weekly", "来源写作 Weekly"]);
  for (const [origin, spoken] of origins) assert.ok(spoken.includes(origin), "said by a screen reader as well");
  // T3 has been silent for an hour: the latest one is old as well, and every place stays as it is.
  const silent = draw([old, { ...live, current: read(6.6, hour, 5 * 24 * hour) }]);
  assert.deepEqual(silent.map(([past]) => past), [false, true]);
  assert.match(silent[0][1], /^Gemini · 7 天 ?上次 6\.6% · 18:00/);
  // The later one is over too, and nothing new has been read: the older one does not come back beside it under the same name.
  const over = draw([old, { ...live, current: read(6.6, hour, -minute) }]);
  assert.deepEqual(over.map(([past]) => past), [false, true]);
  assert.match(over[0][1], /已重置，等新读数.*6\.6%/);
  // Nothing new: all keep their places. The bare word is no proof of Gemini by itself.
  const alone = draw([old, others[0]]);
  assert.ok(alone.every(([past]) => !past), JSON.stringify(alone));
  assert.ok(alone.some(([, text]) => /^Weekly ?7 天/.test(text)), JSON.stringify(alone));
});

test("Claude opening with an unverified reading shows it as the last one, never as an active balance", async t => {
  const { ctx, get } = await fixture(t);
  const { createAnthropicVariantView } = await import(new URL("provider-views.js", v3));
  const account = ctx.schemeB.accounts.find(row => row.slot === "school");
  const pool = account.pools.find(row => row.scope === "five_hour");
  Object.assign(pool, { state: "withdrawn", withdrawalReason: "no_valid_until", usedPercent: null, remainingPercent: null,
    historicalReading: { asOf: pool.observedAt, value: { state: "unverified", usedPercent: 43, remainingPercent: null } } });
  for (const m of account.bottlenecks) Object.assign(m, { gap: "pool_unavailable", remainingPercent: null });
  account.state = "partial";
  account.reasons = ["collector_lag"];
  // The server has not been able to verify this reading.
  const figures = ctx.figures;
  figures.take([{ id: "claude.school.5h", provider: "anthropic", slot: "school", minutes: 300, source: "claude_native", left: 57, readAt: pool.observedAt,
    staleAt: stamp(now + 600000), resetsAt: pool.resetAt, hold: "unconfirmed" }]);
  Object.defineProperty(ctx, "figures", { value: figures });
  const view = mount(t, createAnthropicVariantView, get("anthropic-view"), ctx);
  view.render("mount");
  const meter = must(get("an-r1a"), ".v3-meters");
  assert.match(meter.textContent, /上次 57% · 18:59/);
  assert.doesNotMatch(meter.textContent, /已撤|有效期/);
  assert.equal(meter.querySelector('[data-state="live"]'), null);
  assert.ok(meter.querySelector('[data-state="aged"]'));
});

test("T11b: the account cards and the line below them add up to the overview, and say when logs were not read", async t => {
  const { createAnthropicVariantView } = await import(new URL("provider-views.js", v3));
  for (const partial48h of [false, true]) {
    t.mock.restoreAll();
    t.mock.method(Date, "now", () => now);
    const doc = documentFixture();
    const store = createSupplierStore({ now: () => now, navigationId: "v3-rest", fetchJson: async path => {
      const wire = packet(path);
      return path.startsWith(scheme) ? { ...wire, unassigned48h: 1234, otherAssigned48h: 56,
        accounts: wire.accounts.map(account => ({ ...account, partial48h, models48h: account.models48h.map(row => ({ ...row, side: 7, sideUsd: .5 })) })) } : wire;
    } });
    t.after(() => store.dispose());
    for (const route of [bootstrap + "?tz=UTC", scheme]) assert.equal((await store.request(route)).status, "accepted");
    const data = readVariantData(store, "UTC"), root = doc.getElementById("anthropic-view");
    mount(t, createAnthropicVariantView, root, withFigures({ ...data, store, shell: createGlanceShell(doc), cards, charts, accountLabels: ACCOUNT_LABELS, format, tz: "UTC",
      rangeState: { quotaDays: 1, quotaData: data.panel.history, flowKey: "1h", flowData: data.panel.flow },
      filterState: { quotaProvider: "all", flowProvider: "all" }, setFilter() {} })).render();
    assert.match(must(root, ".v3-ledger").textContent, /近 48 小时全机未归属 1,?234 Token、其他账户 56 Token 另列。/);
    for (const account of ["school", "personal"])
      assert.deepEqual(root.querySelectorAll(`[data-v3-foot="${account}"] .v3-foot-label`).map(node => node.textContent),
        ["今日", "近 48 小时"].map(label => label + (partial48h ? " · 部分覆盖" : "")));
    // The store hands on what the service says of each model.
    assert.match(must(root, '[data-v3-foot="personal"]').textContent, /后台调用 [\d,]+（\$/);
  }
});

test("T11d: a card says what its account used today, and the first one what all accounts did, as the overview does", async t => {
  const { ctx, get } = await fixture(t);
  const { createAnthropicVariantView } = await import(new URL("provider-views.js", v3));
  const root = get("anthropic-view"), view = mount(t, createAnthropicVariantView, root, ctx);
  const [school, personal] = ["school", "personal"].map(slot => ctx.schemeB.accounts.find(row => row.slot === slot));
  school.exact48h = 900; school.models48h = [{ model: "claude-opus-5-6", exact: 700, today: 300, subagent: 0 }, { model: "claude-fable-5-2", exact: 200, today: 45, subagent: 0 }];
  personal.exact48h = 0; personal.models48h = [];
  view.render("mount");
  const foot = slot => must(root, `[data-v3-foot="${slot}"]`).querySelectorAll(".v3-foot-value").map(node => node.textContent);
  assert.deepEqual([foot("school"), foot("personal")], [["345", "900"], ["0", "0"]], "today comes first");
  assert.match(must(root, '[data-v3-foot="school"]').textContent, /近 48 小时其中子代理 0/);
  assert.doesNotMatch(root.textContent, /后台调用/, "nothing is said of calls nobody made");
  // The calls Claude Code made on its own are in the 48 hours, and are named beside the subagents.
  Object.assign(school.models48h[0], { side: 100, sideUsd: 3 });
  Object.assign(school.models48h[1], { side: 20, sideUsd: .4 });
  view.render("store");
  assert.match(must(root, '[data-v3-foot="school"]').textContent, /近 48 小时其中子代理 0 · 后台调用 120（\$3\.40）/);
  assert.doesNotMatch(must(root, '[data-v3-foot="personal"]').textContent, /后台调用/);
  const overview = ctx.panel.usage.find(row => row.period === "today").parts.find(part => part.provider === "anthropic").exact;
  assert.equal(get("an-r1a").querySelector(".v3-all-today"), null, "the count of all accounts is not one of the school account");
  assert.match(must(root, ".v3-ledger .v3-all-today").getAttribute("aria-label"), new RegExp(`所有账号今日共 精确 ${format.number(overview)} Token`));
  assert.equal(root.querySelectorAll(".v3-all-today").length, 1, "once on the page");
  // A 0 that is only what could be read so far is not the 0 of a day without use.
  const part = ctx.panel.usage.find(row => row.period === "today").parts.find(part => part.provider === "anthropic");
  for (const coverage of ["complete", "partial"]) {
    Object.assign(part, { exact: 0, coverage });
    view.render("store");
    const line = must(root, ".v3-all-today");
    assert.equal(must(line, "b").textContent, "0");
    assert.equal(line.textContent.includes("· 部分覆盖"), coverage === "partial");
  }
  // A reading of yesterday says nothing about today, and the page of the version before had no such number.
  for (const change of [() => { school.flow = [{ from: stamp(now - 25 * hour), to: stamp(now - 24 * hour), exact: 1, gap: null }]; },
    () => { school.flow = []; delete school.models48h[0].today; }]) {
    change();
    view.render("store");
    assert.deepEqual(foot("school"), ["等新读数", "900"]);
  }
});

test("T11e: the two limits of Fable are told apart by name, and the card says by which one it counts", async t => {
  const { createAnthropicVariantView } = await import(new URL("provider-views.js", v3));
  for (const [own, shared, badge, note] of [[99.3, 30, /个人共用余 30%/, /按较低的共用额度算/], [12, 30, /Fable 专用余 12%/, /按较低的专用额度算/],
    [30, 30, /个人共用余 30%/, /· 按共用额度算/]]) {
    t.mock.restoreAll();
    const { ctx, get } = await fixture(t);
    const figures = createQuotaFigures({ now: () => now, setTimer: () => 0, clearTimer() {} });
    const figure = (id, left) => ({ id, provider: "anthropic", slot: "personal", minutes: 10080, left, readAt: stamp(now - minute), staleAt: stamp(now + 10 * minute),
      resetsAt: stamp(now + 48 * hour), hold: null });
    figures.take([figure("claude.personal.7d", shared), figure("claude.personal.7d.scoped-fable", own)]);
    Object.defineProperty(ctx, "figures", { value: figures });
    Object.defineProperty(ctx, "conversions", { value: { of: row => row && ({ remainingPercent: row.left, same: true, observedAt: row.readAt,
      models: [{ modelId: "claude-fable-5-2", leftTokens: 287, roundTokens: 956 }] }), awaited: () => false, unified: () => null } });
    mount(t, createAnthropicVariantView, get("anthropic-view"), ctx).render("mount");
    const card = must(get("an-r1b"), '[data-v3-card="anthropic:personal:fable"]').textContent;
    assert.match(card, badge);
    assert.match(card, note);
    assert.deepEqual(get("an-r1b").querySelectorAll(".v3-pool-name").map(node => node.textContent), ["Fable 专用"]);
  }
});

test("T11f: a link to the tables below says whose card or which model it was, and what the cards count", async t => {
  const { ctx, get } = await fixture(t);
  const { createAnthropicVariantView, createGoogleVariantView } = await import(new URL("provider-views.js", v3));
  const told = [], hear = root => { root.dispatchEvent = event => { told.push([event.type, event.detail]); return true; }; };
  const an = get("anthropic-view"), gg = get("google-view");
  hear(an); hear(gg);
  mount(t, createAnthropicVariantView, an, ctx).render("mount");
  assert.deepEqual(["school", "personal"].map(slot => must(an, `[data-v3-foot="${slot}"] a.v3-link`).getAttribute("data-v3-usage")), ["school", "personal"]);
  ctx.panel.models = [{ provider: "google", model: "gemini-4-neon-xhigh", exact: 8616, reasons: [] }, { provider: "google", model: null, exact: 64, reasons: [] },
    { provider: "openai", model: "gpt-6.3-astra", exact: 5, reasons: [] }];
  mount(t, createGoogleVariantView, gg, ctx).render("mount");
  assert.deepEqual(told.at(-1), ["tokenscope:google-models", { asOf: ctx.panel.header.asOf, models: [["gemini-4-neon-xhigh", 8616], ["", 64]] }]);
  assert.deepEqual(gg.querySelectorAll("[data-v3-model]").map(link => link.getAttribute("data-v3-model")), ["gemini-4-neon-xhigh", ""]);
});

test("T11g: the link to the tables waits in its place for an account that the ledger does not know, and needs one", async t => {
  const { ctx, get } = await fixture(t);
  const { createAnthropicVariantView } = await import(new URL("provider-views.js", v3));
  const root = get("anthropic-view"), told = [], jumps = [], pass = root.dispatchEvent.bind(root);
  let known = true;
  root.dispatchEvent = event => {
    if (event.type !== "tokenscope:claude-account") return pass(event);
    told.push(event.detail);
    if (known) jumps.push(event.detail.settled(true));
    return true;
  };
  const personal = ctx.schemeB.accounts.find(row => row.slot === "personal");
  const view = mount(t, createAnthropicVariantView, root, ctx);
  view.render("mount");
  const link = slot => root.querySelector(`[data-v3-usage="${slot}"]`);
  const click = slot => fire(link(slot), "click").defaultPrevented;
  assert.equal(click("school"), false, "the ledger has it: the page goes there");
  assert.deepEqual([told.at(-1).slot, jumps], ["school", [false]], "the link itself does that");
  known = false;
  assert.equal(click("school"), true);
  assert.deepEqual([link("school").textContent, link("personal").textContent], ["正在核对账户", "各模型用量 ↓"]);
  assert.equal(told.at(-1).settled(true), true, "now the page is to go there");
  assert.equal(link("school").textContent, "各模型用量 ↓");
  // The card itself can learn who it is while it waits.
  const header = ctx.store.header;
  let logins = [];
  ctx.store = { ...ctx.store, header: route => route === scheme ? { ...header(route), logins } : header(route) };
  assert.equal(click("school"), true);
  assert.equal(told.at(-1).account, undefined);
  logins = [{ slot: "school", accountKey: "a".repeat(16) }];
  view.render("store");
  assert.equal(told.at(-1).account, "a".repeat(16));
  assert.equal(link("school").textContent, "正在核对账户");
  told.at(-1).settled(true);
  Object.assign(personal, { state: "missing", scopeKey: null, reasons: ["missing_account"], exact48h: null, pools: [], models48h: [] });
  mount(t, createAnthropicVariantView, root, ctx).render("mount");
  assert.equal(link("personal"), null, "there is no table of an account that is not there");
  assert.match(must(root, '[data-v3-foot="personal"]').textContent, /未找到该账户/);
  assert.ok(link("school"));
});

test("T11c: the line below the account cards does not come and go while nothing is outside them", async t => {
  const { ctx, get } = await fixture(t);
  const { createAnthropicVariantView } = await import(new URL("provider-views.js", v3));
  const root = get("anthropic-view"), view = mount(t, createAnthropicVariantView, root, ctx);
  const line = (unassigned48h, otherAssigned48h) => {
    Object.assign(ctx.schemeB, { unassigned48h, otherAssigned48h });
    view.render("store");
    return must(root, ".v3-ledger p").textContent;
  };
  view.render("mount");
  // The service says 0 when it has read everything, and nothing while it is a moment behind.
  assert.equal(line(0, 0), line(null, null));
  assert.equal(line(0, 56), line(null, 56));
  assert.match(line(0, 56), /近 48 小时全机其他账户 56 Token 另列。/);
});

test("T12: provider views use native gaps, real pool cards, and an explicit ledger boundary", async t => {
  const { ctx, get, doc, fetches } = await fixture(t);
  const { createAnthropicVariantView, createGoogleVariantView } = await import(new URL("provider-views.js", v3));
  const anth = get("anthropic-view"), google = get("google-view");
  const school = ctx.schemeB.accounts.find(row => row.slot === "school");
  Object.assign(school.pools[0], { usedPercent: null, remainingPercent: null });
  Object.assign(school.bottlenecks[0], { remainingPercent: null, gap: "pool_unavailable" });
  Object.assign(ctx.agObs.pools[0], { current: { ...ctx.agObs.pools[0].current, usedPercent: null, remainingPercent: null }, history: [] });
  const googleView = mount(t, createGoogleVariantView, google, ctx);
  const anthView = mount(t, createAnthropicVariantView, anth, ctx);
  for (const [view, root] of [[anthView, anth], [googleView, google]]) {
    view.render?.("mount");
    assert.ok(root.hasAttribute("data-v3-ready"));
    assert.ok(must(root, ".v3-ledger"));
    assert.equal(root.querySelectorAll("[aria-busy]").length, 0);
  }
  const schoolPanel = get("an-r1a");
  assert.equal(schoolPanel.querySelectorAll(".v3-pool-row").length, 1, "weekly-all pool belongs to R1 meter");
  const nativeGap = must(schoolPanel, ".v3-pool-row");
  assert.equal(nativeGap.dataset.state, "gap");
  assert.doesNotMatch(nativeGap.textContent, /\b0%/);
  nativeGap.click();
  assert.equal(get("an-r2a").dataset.v3Filter, "school");
  assert.equal(pressed(get("an-r2a"), "filter", "school"), "true");
  assert.equal(get("gg-r1b").querySelectorAll(".v3-cell").length, 3, "a pool that never had a reading says nothing");
  assert.equal(google.querySelector(".v3-refresh"), null);
  const legacy = doc.createElement("button");
  legacy.id = "t3-limit-refresh";
  legacy.addEventListener("click", () => assert.fail("Refresh must not proxy legacy limits"));
  get("t3-dashboard").append(legacy);
  googleView.render("store");
  const before = fetches.length;
  must(google, ".v3-refresh").click();
  await turn();
  assert.ok(fetches.slice(before).some(path => path.startsWith(observations)));
});

test("T13: unchanged remount reuses one chart; interior sample edits invalidate and teardown detaches its listeners", async t => {
  const { ctx, get } = await fixture(t);
  const root = get("ov-r2a");
  let destroyed = 0;
  ctx.charts = { ...charts, renderMultiQuotaChart(host, opts) {
    const handle = charts.renderMultiQuotaChart(host, opts);
    return { destroy() { destroyed++; handle.destroy(); } };
  } };
  const row = ctx.rangeState.quotaData[0];
  row.points.splice(1, 0, { ...row.points[0], at: stamp(now - 30 * minute), usedPercent: 23 });
  const first = renderQuotaHistoryChart(root, ctx);
  const original = plot(root);
  first.dispose();
  const second = renderQuotaHistoryChart(root, ctx);
  await turn();
  assert.strictEqual(plot(root), original);
  assert.equal(destroyed, 0);
  row.points[1].usedPercent = 8;
  second.dispose();
  const last = renderQuotaHistoryChart(root, ctx);
  const changed = plot(root);
  assert.notEqual(changed, original);
  assert.equal(destroyed, 1);
  last.dispose();
  await turn();
  assert.equal(destroyed, 2);
  assert.equal(root.querySelector(".ts-chart"), null);
  assert.equal(fire(changed, "keydown", { key: "End" }).defaultPrevented, false);
});

async function overviewMix(t, mode, api, slotModule = null) {
  const f = await fixture(t);
  const { doc, ctx, get } = f;

  const loader = createVariantOrchestrator({ document: doc, config: parseVariantConfig(mode),
    store: ctx.store, shell: ctx.shell, accountLabels: ACCOUNT_LABELS, api,
    format: { ...format, localZone: () => "UTC" },
    importModule(path) {
      if (slotModule && path.endsWith("/v3/index.js")) return Promise.resolve(slotModule);
      if (path.endsWith("/v1/index.js")) return Promise.resolve({ slots: Object.fromEntries(slotsExpected.map(key => [key, () => ({})])) });
      if (path === "./overview-dashboard.js") return Promise.resolve({
        createOverviewView: () => ({ render() {}, dispose() {} }),
      });
      return import(new URL(path, web));
    },
  });
  const view = (await loader.loadView("overview"))(get("overview-dashboard"));
  t.after(() => view.dispose());
  view.render("mount");
  return { ...f, loader };
}

function selectorParts(list) {
  let depth = 0, start = 0;
  const parts = [];
  for (let i = 0; i < list.length; i++) {
    if (list[i] === "(" || list[i] === "[") depth++;
    else if (list[i] === ")" || list[i] === "]") depth--;
    else if (list[i] === "," && depth === 0) {
      parts.push(list.slice(start, i).trim());
      start = i + 1;
    }
  }
  return [...parts, list.slice(start).trim()];
}

function scopedSelector(selector) {
  selector = selector.replace(/^:root\[data-theme=["'][\w-]+["']\]\s+/, "");
  const rootTokens = /^:root(?:\[data-theme=["'][\w-]+["']\])?:is\(/.exec(selector);
  if (rootTokens) {
    return selectorParts(selector.slice(rootTokens[0].length, selector.lastIndexOf(")")))
      .every(part => /^\[data-(?:ui-variant|slot-variant-\w+)\s*=\s*["']v3["']\]$/.test(part));
  }
  const group = /^(?:body\[data-view=["']full["']\]\s+)?:(?:is|where)\(/.exec(selector);
  if (group) {
    let depth = 1, i = group[0].length;
    for (; depth && i < selector.length; i++) {
      if (selector[i] === "(") depth++;
      if (selector[i] === ")") depth--;
    }
    return selectorParts(selector.slice(group[0].length, i - 1)).every(scopedSelector);
  }
  return /^(?:html\[data-ui-variant=["']v3["']\]\s+body\[data-view=["']full["']\]\s+#overview-dashboard\b|#overview-dashboard\s*>\s*#ov-r[12][ab]\[data-slot-variant-(?:hero|usage|quota|flow)=["']v3["']\]|(?:body\[data-view=["']full["']\]\s+)?#(?:anthropic-view\[data-slot-variant-anthropic|google-view\[data-slot-variant-google)=["']v3["']\]|html\[data-slot-variant-(?:anthropic|google)=["']v3["']\]\s+#(?:anthropic|google)-view\[data-v3-ready\]:not\(\[hidden\]\)\s*~\s*#(?:claude|t3)-dashboard\[data-variant-unified=["']true["']\])/.test(selector);
}

test("T14: selector rules stay scoped; a mixed hero mount adds no other V3 slot outputs", async t => {
  const css = (await readFile(new URL("variant.css", v3), "utf8")).replace(/\/\*[\s\S]*?\*\//g, "");
  for (const [, selectors] of css.matchAll(/([^{};]+)\{/g)) {
    if (selectors.trimStart().startsWith("@")) continue;
    for (const part of selectorParts(selectors)) assert.ok(scopedSelector(part), "Unscoped V3 selector: " + part);
  }
  const { get } = await overviewMix(t, "?mix=hero:v3&preview=0", () => assert.fail("Unexpected range call"));
  assert.ok(get("ov-r1a").querySelector(".v3-matrix"));
  for (const id of ["ov-r1b", "ov-r2a", "ov-r2b", "anthropic-view", "google-view"]) {
    assert.equal(get(id).querySelector(".v3-matrix,.ts-chart,[data-v3-chart-status],.ts-usage-card"), null);
  }
});

const forbidden = [
  ["H03/H04", /\.hidden\s*=\s*true\b|\bdisplay\s*(?::|=\s*["'])\s*none\b|visibility\s*:\s*hidden|<details\b/i],
  ["H07", /\btitle\s*=|setAttribute\s*\(\s*["'\x60]title\b|mouseenter|mouseover|pointerenter|pointerover|onmouse/i],
  ["Q02", /\b(?:remainingTokens|fullTokens|capacityTokens)\s*\+|\+=\s*\S*(?:remainingTokens|fullTokens|capacityTokens)|(?:sum|reduce)\s*\([^;\n]*(?:remainingTokens|fullTokens|capacityTokens)|(?:total|combined|crossProvider)(?:remaining|capacity|fullCycle)(?:Tokens|Capacity)/i],
  ["Q03", /\bauth(?:(?:\s*\??\.\s*label|_?label)\b|\s*\[\s*['"]label['"]\s*\])|\b(?:guessPool|inferPool|mapPoolByPrefix)\w*|startsWith\s*\(\s*['"]gemini['"]|\/\^gemini|(?:google|antigravity|ag)\w*\.?(?:remaining|full|capacity)Tokens/i],
  ["Q04", /\bMath\.(?:max|min)\s*\(\s*\.\.\.|订阅余额|剩余美元|subscriptionBalanceUsd|planBalanceUsd|\b(?:cacheWrite(?:Tokens|Weight|Price)?|unknownTtlWeight)\s*(?:\*|=|\?\?)\s*(?:1\.25|2(?:\.0)?)\b/i],
  ["U01", /\b(?:scrollTo|scrollIntoView)\s*\(|\bscrollTop\s*=|replaceChildren\(\s*\)|innerHTML\s*=\s*(['"\x60])\1|\b(?:window|globalThis)\.(?:current|active)(?:Forecast|Quota|Overview|ProviderState|ProviderData|Usage)\s*=(?!=)/i],
  ["U02", /\bsetTimeout\s*\(|\b(?:minSkeletonMs|fakeSkeleton|artificialDelay|simulateFastSwitch|fakeTransitionMs)\b/i],
  ["W08", /主导(?:时段|块|区间|段|模型|观测)|纯(?:段|块|单模型)|单模型(?:段|块|跨度|时段)|\b(?:dominant_?blocks?|dominant_?models?|dominant_?share|dominantCount|dominance|pure_?span\w*|single_?model_?(?:span|block)\w*|sole_?model|observed_single_model)\b/i],
  ["C-04/C-07", /\?\?\s*0\b|样本不足|暂不可估|暂不预测|证据不足|(?:高|中等?|低)置信|["'](?:—|--)["']/],
  ["slot fidelity", /<svg\b|createElementNS|\bpolyline\b|\?\s*["'\x60]\s*<(?:table|tbody|tr|td|th)\b/i],
];

test("T15: local drift guards check every V3 JS/CSS source", async () => {
  const names = (await readdir(v3)).filter(name => /\.(?:js|mjs|css)$/.test(name));
  const expected = ["charts-wiring.js", "overview-panels.js", "provider-views.js", "index.js", "variant.css"];
  const findings = expected.filter(name => !names.includes(name)).map(name => "Missing V3 source: " + name);
  for (const file of names) {
    const source = await readFile(new URL(file, v3), "utf8");
    for (const [rule, pattern] of forbidden) {
      const hit = pattern.exec(source);
      if (hit) findings.push(file + ":" + source.slice(0, hit.index).split("\n").length + " " + rule + " " + hit[0]);
    }
  }
  assert.deepEqual(findings, []);
});

test("T16: all alternate themes include overrides and the high-contrast variant stays flat", async () => {
  const css = await readFile(new URL("variant.css", v3), "utf8");
  for (const theme of ["light", "midnight", "colorblind", "high-contrast"]) {
    assert.match(css, new RegExp('data-theme=["\\x27]?' + theme + '["\\x27]?\\]'));
  }
  const highContrast = [...css.matchAll(/([^{};]+)\{([^{}]*)\}/g)]
    .filter(([, selector]) => /data-theme=["']?high-contrast\b/.test(selector)).map(([, , rules]) => rules).join(";");
  assert.match(highContrast, /--v3-pop-shadow:\s*none\b/);
  assert.match(highContrast, /--v3-wash:\s*0%/);
});

test("T17: variant keeps chart axis sizing and removes legacy micro chips", async t => {
  const css = await readFile(new URL("variant.css", v3), "utf8");
  assert.doesNotMatch(css, /--fs-axis|font-size:\s*(?:\d|1[01])px\b/);
  const { get } = await overviewMix(t, "?variant=v3&preview=0", () => assert.fail("Unexpected range call"));
  assert.equal(get("overview-dashboard").querySelector(".ov-chip"), null);
});

test("T18: a missing estimate is explained; a true zero remains a separate estimate", async t => {
  const { ctx, get } = await fixture(t);
  const { slots } = await variant();
  const root = get("ov-r1b");
  const period = ctx.panel.usage.find(row => row.period === "today");
  period.openaiEstimatedDelta = null;
  const a = slots.usageSummary(root, ctx);
  assert.match(must(root, '[data-period="today"]').textContent, /OpenAI 估算层不可用/);
  period.openaiEstimatedDelta = 0;
  a.dispose();
  mount(t, slots.usageSummary, root, ctx);
  assert.match(must(root, '[data-period="today"]').textContent, /\+估\s*0/);
});

test("T19: all rendered variant nodes avoid native tooltip attributes", async t => {
  const { ctx, get, doc } = await fixture(t);
  const { slots } = await variant();
  for (const [i, id] of ["ov-r1a", "ov-r1b", "ov-r2a", "ov-r2b", "anthropic-view", "google-view"].entries()) {
    mount(t, slots[slotsExpected[i]], get(id), ctx).render?.("mount");
  }
  assert.equal(doc.querySelectorAll("[title]").length, 0);
});

test("T20: overview loading and a real loader range failure do not clear charts or change legacy ledger HTML", async t => {
  let fail;
  const { get } = await overviewMix(t, "?mix=quota:v3&preview=0",
    path => new Promise((_, reject) => { assert.match(path, /quota-history\?days=7/); fail = reject; }),
    { slots: { quotaHistoryChart: renderQuotaHistoryChart } });
  const tableHtml = () => below.map(id => get(id).innerHTML);
  const before = tableHtml();
  const root = get("ov-r2a"), plotted = plot(root);
  must(root, '[data-range="7d"]').click();
  await turn();
  assert.strictEqual(plot(root), plotted);
  assert.equal(pressed(root, "range", "7d"), "true");
  fail(new Error("fixture: offline"));
  await turn();
  assert.equal(pressed(root, "range", "1d"), "true");
  assert.equal(pressed(root, "range", "7d"), "false");
  assert.strictEqual(plot(root), plotted);
  assert.match(must(root, "[data-v3-chart-status]").textContent, /读取失败/);
  assert.deepEqual(tableHtml(), before);
});

test("T21: report Node fixture paint medians against the design's soft 8 ms reference", async t => {
  const { ctx } = await fixture(t);
  const { slots } = await variant();
  for (const [id, render] of [["ov-r1a", slots.heroModels], ["ov-r1b", slots.usageSummary]]) {
    const samples = Array.from({ length: 7 }, () => {
      const root = documentFixture().getElementById(id);
      const start = performance.now();
      const handle = render(root, { ...ctx, shell: createGlanceShell(root.ownerDocument) });
      const ms = performance.now() - start;
      handle.dispose();
      return ms;
    }).sort((a, b) => a - b);
    t.diagnostic(id + " median " + samples[3].toFixed(2) + " ms (8 ms soft reference)");
  }
});

const chartStatus = slot => must(slot, "[data-v3-chart-status]").textContent;

test("T22: a shared range that settles after switching to Anthropic repaints Anthropic, not just Overview", async t => {
  let deliver;
  const { get, loader } = await overviewMix(t, "?variant=v3&preview=0", path => {
    assert.match(path, /quota-history\?days=7/);
    return new Promise(resolve => { deliver = resolve; });
  });
  const anthropic = (await loader.loadView("anthropic"))(get("anthropic-view"));
  t.after(() => anthropic.dispose());
  anthropic.render("mount");
  const ov = get("ov-r2a"), an = get("an-r2a");
  assert.equal(pressed(an, "range", "1d"), "true");
  must(ov, '[data-range="7d"]').click();
  await turn();
  // The user opens Anthropic before the 7-day request lands.
  anthropic.render("switch");
  assert.match(chartStatus(an), /读取中/);
  assert.equal(pressed(an, "range", "7d"), "true", "the pending shared range is shown as chosen everywhere");
  deliver(wirePacket(history + "?days=7&view=overview&tz=UTC", { at: now }));
  await turn();
  await turn();
  assert.equal(pressed(an, "range", "7d"), "true");
  assert.equal(pressed(an, "range", "1d"), "false");
  assert.doesNotMatch(chartStatus(an), /读取中/);
  assert.match(chartStatus(an), /截至/);
  assert.match(must(an, ".card-head h2").textContent, /近 7 天额度历史/);
  assert.match(must(an, ".glance-caption").textContent, /^近 7 天/);
  assert.equal(pressed(ov, "range", "7d"), "true");
  assert.doesNotMatch(chartStatus(ov), /读取中/);
});

test("T23: a keyless no-history sentinel line is not a pool: no phantom legend and no count", async t => {
  const { ctx, get } = await fixture(t);
  ctx.rangeState.quotaData = [...ctx.rangeState.quotaData.filter(row => row.provider !== "google"),
    { provider: "google", scopeKey: null, poolKey: null, points: [], reasons: ["no_history"] }];
  const ov = get("ov-r2a"), gg = get("gg-r2a");
  mount(t, renderQuotaHistoryChart, ov, ctx);
  mount(t, renderQuotaHistoryChart, gg, ctx);
  assert.doesNotMatch(must(ov, ".chart-legend").textContent, /Google|名称未对齐/);
  assert.match(must(ov, ".glance-caption").textContent, /近 24 小时 · 1 条线/);
  assert.match(must(ov, ".glance-caption").textContent, /Google 还没有额度历史/);
  assert.doesNotMatch(must(gg, ".chart-legend").textContent, /Google|名称未对齐/);
  assert.match(must(gg, ".glance-caption").textContent, /0 条线/);
  assert.doesNotMatch(must(gg, ".glance-caption").textContent, /1 条线/);
});

test("T24: a 0.04% sliver reads <0.1% on Overview and Anthropic, never a false 0%", async t => {
  const { ctx, get } = await fixture(t);
  const { slots } = await variant();
  const { createAnthropicVariantView } = await import(new URL("provider-views.js", v3));
  for (const row of ctx.panel.balances.filter(b => b.provider === "anthropic")) {
    Object.assign(row, { remainingPercent: 0.04, usedPercent: 99.96 });
  }
  for (const account of ctx.schemeB.accounts) {
    for (const pool of account.pools) Object.assign(pool, { remainingPercent: 0.04, usedPercent: 99.96 });
    for (const row of account.bottlenecks) row.remainingPercent = 0.04;
  }
  const hero = get("ov-r1a");
  mount(t, slots.heroModels, hero, ctx);
  const pillar = must(hero, '[data-v3-pillar="anthropic"]').textContent;
  assert.match(pillar, /<0\.1%/);
  assert.doesNotMatch(pillar, /(?<![<>\d.])0%/);
  mount(t, createAnthropicVariantView, get("anthropic-view"), ctx).render("mount");
  // Organization's top meter is its 5-hour pool, its only real limit; Personal's is the all-model weekly pool.
  for (const [id, pool] of [["an-r1a", /5 小时额度 <0\.1%/], ["an-r1b", /7 天额度 <0\.1%/]]) {
    const text = must(get(id), ".glance-body").textContent;
    assert.match(text, /余 <0\.1% · 已用 >99\.9%/);
    assert.match(text, pool);
    assert.doesNotMatch(text, /(?<![<>\d.])0%|(?<![\d.])100%/);
  }
});

test("T25: Overview draws only Personal's weekly pools (Organization and 5h hidden, solid, vendor first); Anthropic keeps Organization's 5-hour pool in its colour", async t => {
  const { ctx, get } = await fixture(t);
  const personal = ctx.schemeB.accounts.find(row => row.slot === "personal");
  personal.pools.push({ ...personal.pools[1], poolKey: "fable", scope: "weekly_fable" });
  // The fixture's Anthropic line is Organization's 5-hour pool; Organization's weekly pool and two Personal weekly pools join it.
  const seed = ctx.rangeState.quotaData.find(row => row.provider === "anthropic");
  const copy = (slot, poolKey) => ({ ...seed, scopeKey: "opaque-" + slot, poolKey, points: seed.points.map(p => ({ ...p })) });
  ctx.rangeState.quotaData.push(copy("school", "weekly"), copy("personal", "weekly"), copy("personal", "fable"));
  const drawn = quotaSpy(ctx);
  const legendKey = (root, label) =>
    must(root.querySelectorAll(".ts-chart-key").find(node => node.textContent.startsWith(label)), ".legend-line");
  // The main account-wide line matches the provider button on Overview.
  const expected = [["Anthropic · 个人 · 7 天额度", "var(--v3-anthropic)", undefined],
    ["Anthropic · 个人 · Fable 7 天额度", "var(--v3-pool-scoped)", undefined]];
  const ov = get("ov-r2a");
  mount(t, renderQuotaHistoryChart, ov, ctx);
  assert.deepEqual(drawn().filter(line => line.provider === "anthropic").map(line => [line.label, line.color, line.dash]), expected);
  for (const [label, color] of expected) {
    const key = legendKey(ov, label);
    assert.equal(key.style.color, color, label + " legend matches its line");
    assert.equal(key.style.borderTopStyle, undefined, label + " legend key is solid");
  }
  assert.doesNotMatch(must(ov, ".chart-legend").textContent, /机构|5 小时/);
  // The Anthropic page names the account first and tells one account's pools apart by dash. Organization keeps only its
  // 5-hour pool there; its weekly pool leaves this page too.
  const an = get("an-r2a");
  mount(t, renderQuotaHistoryChart, an, ctx);
  assert.deepEqual(drawn().map(line => [line.label, line.color, line.dash]), [
    ["机构 · 5 小时额度", "var(--v3-acct-school)", undefined],
    ["个人 · 7 天额度", "var(--v3-acct-personal)", "6 4"],
    ["个人 · Fable 7 天额度", "var(--v3-acct-personal)", "1 4"],
  ]);
  assert.equal(legendKey(an, "机构 · 5 小时额度").style.color, "var(--v3-acct-school)");
  assert.doesNotMatch(must(an, ".chart-legend").textContent, /机构 · 7 天/);
});

test("T26: one naming rule labels pool rows and legends alike; a limit has one row and lines that are numbered per account", async t => {
  const { ctx, get } = await fixture(t);
  const { slots } = await variant();
  const { createAnthropicVariantView } = await import(new URL("provider-views.js", v3));
  const personal = ctx.schemeB.accounts.find(row => row.slot === "personal");
  const base = personal.pools[0];
  // The session goes on under another key: what was read last counts.
  personal.pools.push({ ...base, poolKey: "scoped-fable", scope: "weekly_scoped", model: "claude-fable-5-2", source: "transcript_limit_event", remainingPercent: 37, usedPercent: 63 },
    { ...base, poolKey: "zz-session", scope: "five_hour", observedAt: stamp(now - 1000), remainingPercent: 61, usedPercent: 39 });
  personal.bottlenecks.find(row => row.family === "fable").limitingPoolKeys = ["scoped-fable"];
  const w4 = ctx.panel.balances.find(b => b.provider === "anthropic" && b.slot === "personal");
  w4.limitingFamilies = ["opus"];
  ctx.panel.balances.push({ ...w4, poolKey: "scoped-fable", limitingFamilies: ["fable"] });
  ctx.rangeState.quotaData.push(...["scoped-fable", "zz-session"].map(poolKey => ({ provider: "anthropic",
    scopeKey: "opaque-personal", poolKey, reasons: [], points: [{ at: stamp(now - hour), usedPercent: 10, resetAt: null, gap: null }] })));
  const hero = get("ov-r1a");
  mount(t, slots.heroModels, hero, ctx);
  const card = must(hero, '[data-v3-card="anthropic:personal:fable"]');
  assert.match(card.textContent, /瓶颈 · Fable 7 天额度/);
  mount(t, createAnthropicVariantView, get("anthropic-view"), ctx).render("mount");
  const rows = get("an-r1b").querySelectorAll(".v3-pool-name").map(node => node.textContent);
  assert.deepEqual(rows, ["5 小时额度", "Fable 专用"]);
  const [session, fable] = get("an-r1b").querySelectorAll(".v3-pool-row");
  assert.match(session.textContent, /余 61% · 已用 39%/);
  assert.match(fable.textContent, /余 37% · 已用 63%.*触顶记录/s, "the source is the one of this very pool");
  assert.equal(must(fable, ".v3-pool-swatch").dataset.dash, "dedicated");
  assert.match(must(get("an-r1b"), '[data-v3-card="anthropic:personal:fable"]').textContent, /37%.*受 Fable 专用额度限制/s, "the card has the number of the row that holds this model");
  const legend = must(get("an-r2a"), ".chart-legend").textContent;
  assert.match(legend, /个人 · Fable 7 天额度/);
  assert.match(legend, /个人 · 5 小时额度 · 2/);
});

test("T27: the Google mast follows the Neon binding; cached pools join once; the bound reading is not repeated", async t => {
  const { ctx, get } = await fixture(t);
  const { slots } = await variant();
  const root = get("ov-r1a");
  mount(t, slots.heroModels, root, ctx);
  const google = () => must(root, '[data-v3-pillar="google"]');
  assert.equal(must(google(), ".v3-mast .source-badge").textContent, "本机观测 · 未证映射");
  // The backend binds Neon to the 5-hour pool; W4 lists only that pool, the rest stay in the observation cache.
  const primary = ctx.panel.balances.find(b => b.provider === "google" && b.poolKey === "primary");
  ctx.panel.balances = [...ctx.panel.balances.filter(b => b.provider !== "google"), { ...primary, model: "gemini-4-neon" }];
  for (const pool of ctx.agObs.pools.filter(p => p.poolKey !== "primary")) pool.current = { ...pool.current, remainingPercent: 88 };
  slots.heroModels(root, ctx).dispose();
  const pillar = google();
  assert.equal(must(pillar, ".v3-mast .source-badge").textContent, "已证映射");
  assert.match(must(pillar, ".v3-meters").textContent, /Antigravity 68%.*Neon 已证池/s);
  const cells = must(pillar, ".v3-cards").querySelectorAll(".v3-cell");
  assert.equal(cells.length, 4, "Neon plus the three cached pools W4 did not list");
  assert.match(cells[0].textContent, /已证对应/);
  assert.doesNotMatch(cells[0].textContent, /68%/, "the bound pool's reading lives in the ring only");
  assert.ok(cells.slice(1).every(cell => /88%/.test(cell.textContent)));
  // Only the bound pool exists: one content-sized Neon card, never a stretched empty one.
  ctx.agObs.pools.splice(0, ctx.agObs.pools.length, ...ctx.agObs.pools.filter(p => p.poolKey === "primary"));
  slots.heroModels(root, ctx).dispose();
  assert.equal(must(google(), ".v3-cards").getAttribute("data-count"), "1");
});

test("T28: the period breakdown opens above its card, and beside it when the viewport top is too close", async t => {
  const { ctx, get } = await fixture(t);
  const { slots } = await variant();
  const root = get("ov-r1b");
  mount(t, slots.usageSummary, root, ctx);
  const band = get("ov-r1b-band"), button = must(root, 'button[data-period="7d"]');
  const rect = (top, height, left, width) => () => ({ top, height, left, width, bottom: top + height, right: left + width });
  root.clientWidth = 1400;
  root.getBoundingClientRect = rect(560, 300, 0, 1400);
  band.getBoundingClientRect = rect(0, 250, 0, 351);
  button.getBoundingClientRect = rect(680, 175, 600, 260);
  button.click();
  await turn();
  assert.equal(band.getAttribute("data-v3-dir"), "up");
  assert.equal(band.style["--v3-pop-y"], "112px", "the band's bottom edge sits 8px above the card");
  button.click();
  assert.equal(band.childNodes.length, 0);
  root.getBoundingClientRect = rect(0, 300, 0, 1400);
  button.getBoundingClientRect = rect(120, 175, 600, 260);
  button.click();
  await turn();
  assert.equal(band.getAttribute("data-v3-dir"), "left");
  assert.ok(Number.parseFloat(band.style["--v3-pop-x"]) + 351 <= 600, "beside the card, not over it");
  assert.ok(Number.parseFloat(band.style["--v3-pop-y"]) >= 8, "clamped to the viewport top");
});

test("T29: no internal stage/scheme jargon in any V3 source, visible text or accessible label", async t => {
  for (const file of await readdir(v3)) {
    assert.doesNotMatch(await readFile(new URL(file, v3), "utf8"), /阶段\s*A|方案\s*B/, file);
  }
  const { ctx, get } = await fixture(t);
  const { slots } = await variant();
  const ids = ["ov-r1a", "ov-r1b", "ov-r2a", "ov-r2b", "anthropic-view", "google-view"];
  for (const [i, id] of ids.entries()) mount(t, slots[slotsExpected[i]], get(id), ctx).render?.("mount");
  for (const id of ids) {
    const root = get(id);
    assert.doesNotMatch(root.textContent, /阶段\s*A|方案\s*B/, id);
    for (const node of root.descendants()) {
      for (const value of [...node.attrs.values(), ...Object.values(node.dataset)]) assert.doesNotMatch(value, /阶段\s*A|方案\s*B/, id);
    }
  }
  assert.match(must(get("ov-r1a"), '[data-v3-pillar="anthropic"] .v3-mast .source-badge').textContent, /原生额度 · 未换算 Token/);
});

test("T30: layout keeps natural card heights, a content-sized lone Google card and one value-and-chevron group", async () => {
  const css = (await readFile(new URL("variant.css", v3), "utf8")).replace(/\/\*[\s\S]*?\*\//g, "");
  assert.match(css, /\[data-v3-cards="google"\]\[data-count="1"\]\s*\{\s*grid-auto-rows:\s*auto;\s*align-content:\s*start;/);
  assert.match(css, /\[data-v3-cards="anthropic"\]\s*\{\s*grid-auto-rows:\s*auto;/);
  assert.match(css, /\.v3-cards\[data-v3-cards\]\s*\{\s*grid-auto-rows:\s*auto;\s*align-content:\s*start;/);
  assert.match(css, /\.balance-primary\s*\{\s*display:\s*inline-flex;\s*flex-wrap:\s*nowrap;/);
  assert.match(css, /#ov-r1b-band\s*\{[^}]*transform:\s*translateY\(-100%\)/);
});

function quotaSpy(ctx) {
  const opts = [];
  ctx.charts = { ...charts, renderMultiQuotaChart(host, o) { opts.push(o); return charts.renderMultiQuotaChart(host, o); } };
  return () => opts.at(-1).series;
}

test("T31: Overview keeps Google to its Gemini weekly pools, drawn solid; the Google page keeps every pool", async t => {
  const { ctx, get } = await fixture(t);
  const seed = ctx.rangeState.quotaData.find(row => row.provider === "google");
  const meta = (poolKey, groupName, poolName) => ctx.panel.googleMeta.set(JSON.stringify([seed.scopeKey, poolKey]),
    { groupName, poolName, windowSeconds: 604800 });
  // Antigravity's weekly pool for Claude and GPT models, matched by its group name or by its pool name alone.
  meta("pool-0", null, "GPT-OSS 120B");
  meta("pool-1", "Claude and GPT models", "Claude and GPT models");
  meta("pool-2", "Gemini Weekly", "Gemini Weekly");
  ctx.rangeState.quotaData.push(...["pool-0", "pool-1", "pool-2"].map(poolKey => ({ ...seed, poolKey,
    points: seed.points.map(p => ({ ...p })) })));
  const drawn = quotaSpy(ctx);
  const ov = get("ov-r2a");
  mount(t, renderQuotaHistoryChart, ov, ctx);
  assert.deepEqual(drawn().filter(line => line.provider === "google").map(line => [line.label, line.dash]),
    [["Google · Gemini Weekly · 7 天额度", undefined]]);
  const legend = must(ov, ".chart-legend").textContent;
  assert.match(legend, /Google · Gemini Weekly · 7 天额度/);
  assert.doesNotMatch(legend, /Claude and GPT|GPT-OSS/);
  assert.ok(ov.querySelectorAll('path[data-provider="google"]').every(path => path.style.strokeDasharray === undefined));
  mount(t, renderQuotaHistoryChart, get("gg-r2a"), ctx);
  assert.deepEqual(drawn().map(line => [line.label, line.dash]), [
    ["Google · Gemini 4 Neon Pro · 5 小时额度", undefined],
    ["Google · GPT-OSS 120B · 7 天额度", "6 4"],
    ["Google · Claude/GPT · 7 天额度", "6 4"],
    ["Google · Gemini Weekly · 7 天额度", "6 4"],
  ]);
});

test("T32: an inactive pool's real readings are plotted; only a never-used inactive pool leaves Overview; Cowork, OAuth and Organization weekly pools leave both pages", async t => {
  const { ctx, get } = await fixture(t);
  const [school, personal] = ["school", "personal"].map(slot => ctx.schemeB.accounts.find(row => row.slot === slot));
  for (const account of [school, personal]) {
    const weekly = account.pools[1];
    account.pools.push({ ...weekly, poolKey: "oauth", scope: "weekly_oauth_apps" }, { ...weekly, poolKey: "cowork", scope: "weekly_cowork" });
  }
  personal.pools.push({ ...personal.pools[1], poolKey: "scoped-fable", scope: "weekly_scoped", model: "claude-fable-5-2" },
    { ...personal.pools[1], poolKey: "opus", scope: "weekly_opus" });
  const resetAt = stamp(now + day);
  const hourly = (count, used, gap = null) => Array.from({ length: count }, (_, i) => ({
    at: stamp(now - (count - i) * hour), usedPercent: used(i), resetAt, gap }));
  const line = (slot, poolKey, points) => ({ provider: "anthropic", scopeKey: "opaque-" + slot, poolKey, reasons: [], points });
  ctx.rangeState.quotaDays = 7;
  ctx.rangeState.quotaData = [ctx.rangeState.quotaData.find(row => row.provider === "openai"),
    // Organization's only real limit is its 5-hour pool: its weekly, OAuth and Cowork pools are not drawn, even while they move.
    line("school", "primary", hourly(2, i => 40 + i)),
    ...["weekly", "oauth", "cowork"].map(poolKey => line("school", poolKey, hourly(2, i => 10 + i))),
    line("personal", "weekly", hourly(2, i => 30 + i)),
    // Personal's OAuth and Cowork pools leave too, and so does a Cowork pool known only by its key.
    ...["oauth", "cowork", "retired-cowork"].map(poolKey => line("personal", poolKey, hourly(2, i => 20 + i))),
    // The source tags both pools inactive: Personal's Opus pool never moved off 0% ...
    line("personal", "opus", hourly(130, () => 0, "inactive")),
    // ... while Personal's Fable pool rose from 0% to 19.8% used across 130 native readings.
    line("personal", "scoped-fable", hourly(130, i => Math.round(i * 198 / 129) / 10, "inactive"))];
  const drawn = quotaSpy(ctx);
  const ov = get("ov-r2a");
  mount(t, renderQuotaHistoryChart, ov, ctx);
  const overview = drawn().filter(line => line.provider === "anthropic");
  assert.deepEqual(overview.map(line => [line.label, line.color, line.dash]), [
    ["Anthropic · 个人 · 7 天额度", "var(--v3-anthropic)", undefined],
    ["Anthropic · 个人 · Fable 7 天额度", "var(--v3-pool-scoped)", undefined],
  ]);
  const fable = overview.at(-1).points;
  assert.equal(fable.filter(p => !p.isGap).length, 130);
  assert.deepEqual([fable[0].remainingPercent, fable.at(-1).remainingPercent], [100, 80.2]);
  const legend = must(ov, ".chart-legend").textContent;
  assert.match(legend, /Anthropic · 个人 · Fable 7 天额度/);
  assert.doesNotMatch(legend, /无观测|机构|Opus|OAuth|Cowork|其他 7 天额度/);
  assert.ok(ov.querySelectorAll('path[data-provider="anthropic"]').every(path => path.style.strokeDasharray === undefined));
  assert.equal(must(ov, ".glance-caption").textContent, "近 7 天 · 3 条线 · 134 次读数 · 7 天额度重置 0 次");
  // The Anthropic page keeps Organization's 5-hour pool and every other Personal pool, the flat inactive one included,
  // each with its account colour and dash.
  const an = get("an-r2a");
  mount(t, renderQuotaHistoryChart, an, ctx);
  const page = drawn();
  assert.deepEqual(page.map(line => [line.label, line.color, line.dash]), [
    ["机构 · 5 小时额度", "var(--v3-acct-school)", undefined],
    ["个人 · 7 天额度", "var(--v3-acct-personal)", "6 4"],
    ["个人 · Opus 7 天额度", "var(--v3-acct-personal)", "1 4"],
    ["个人 · Fable 7 天额度", "var(--v3-acct-personal)", "1 4"],
  ]);
  assert.ok(page[2].points.every(p => p.isGap && p.isInactive && p.remainingPercent === null));
  assert.match(must(an, ".chart-legend").textContent, /Opus 7 天额度 · 未生效/);
  assert.equal(page[3].points.filter(p => !p.isGap).length, 130);
  assert.doesNotMatch(must(an, ".chart-legend").textContent, /无观测|OAuth|Cowork|机构 · 7 天|其他 7 天额度/);
  assert.equal(must(an, ".glance-caption").textContent, "近 7 天 · 4 条线 · 134 次读数 · 7 天额度重置 0 次 · 5 小时额度重置 0 次");
});

test("the caption counts only drawn pools and their resets, including after an account click", async t => {
  const { ctx, get } = await fixture(t);
  const point = (minutes, usedPercent, resets, more) => ({
    at: stamp(now - minutes * minute), usedPercent, resetAt: resets && stamp(now + resets * minute), gap: null, ...more });
  const reset = { gap: "reset", reset: true };
  ctx.rangeState.quotaDays = 1;
  ctx.rangeState.quotaData = [
    // The overview does not draw a 5-hour pool. A reset can fall into a break, and lift the balance only a little.
    { provider: "anthropic", scopeKey: "opaque-school", poolKey: "primary", reasons: [], pool: { slot: "school", scope: "five_hour" },
      points: [point(900, 2, -700), point(600, 0, null, reset), point(590, 3, -300), point(200, 1, 100, { gap: "gap", reset: true })] },
    // A reading without a reset time, or with a later one, is not judged again on the page.
    { provider: "anthropic", scopeKey: "opaque-personal", poolKey: "weekly", reasons: [], pool: { slot: "personal", scope: "weekly_all" },
      points: [point(900, 90, 60), point(800, 10, 900), point(700, 0, 5000, reset)] },
    { provider: "google", scopeKey: "opaque-google", poolKey: "hours", reasons: [], pool: { groupName: "Gemini Models", windowSeconds: 18000 },
      points: [point(900, 50, -600), point(500, 0, -200, { gap: "gap", reset: true })] },
    { provider: "openai", scopeKey: "official", poolKey: "primary", reasons: [], pool: { windowSeconds: 604800 },
      points: [point(900, 50, 600), point(500, 0, 9000, { gap: "gap", reset: true })] },
    // What this computer recorded without a verified account repeats the official resets.
    { provider: "openai", scopeKey: "legacy", poolKey: "primary", reasons: [], pool: { windowSeconds: 604800 },
      points: [point(950, 50, 600), point(500, 0, 9000, reset)] },
  ];
  const resets = (id, filter) => {
    ctx.filterState.quotaProvider = filter ?? "all";
    const slot = get(id);
    mount(t, renderQuotaHistoryChart, slot, ctx);
    return must(slot, ".glance-caption").textContent.match(/7 天额度重置.*次|5 小时额度重置.*次/)?.[0];
  };
  assert.equal(resets("an-r2a"), "7 天额度重置 1 次 · 5 小时额度重置 2 次");
  assert.equal(resets("gg-r2a"), "5 小时额度重置 1 次");
  assert.equal(resets("ov-r2a"), "7 天额度重置 2 次");
  assert.equal(resets("ov-r2a", "anthropic"), "7 天额度重置 1 次");
  assert.equal(resets("ov-r2a", "google"), undefined);
  assert.equal(resets("ov-r2a", "openai"), "7 天额度重置 1 次");
  const an = get("an-r2a");
  fire(must(an, '[data-filter="school"]'), "click");
  assert.equal(must(an, ".glance-caption").textContent, "近 24 小时 · 1 条线 · 4 次读数 · 5 小时额度重置 2 次");
  fire(must(an, '[data-filter="personal"]'), "click");
  assert.equal(must(an, ".glance-caption").textContent, "近 24 小时 · 1 条线 · 3 次读数 · 7 天额度重置 1 次");
});

test("an inactive model after reset does not invent full quota or erase the earlier real cycle", async t => {
  const { ctx, get } = await fixture(t);
  const at = i => stamp(now - i * minute);
  const pool = { slot: "personal", scope: "weekly_scoped", model: "fable" };
  const sample = (mins, usedPercent, resetAt, reset = false) =>
    ({ at: at(mins), usedPercent, resetAt, gap: "inactive", reset });
  ctx.rangeState.quotaData = [{
    provider: "anthropic", scopeKey: "p", poolKey: "f", pool,
    points: [sample(300, 0, at(200)), sample(250, 22, at(200)), sample(180, 0, at(-200), true), sample(12, 0, at(-200))],
  }];
  for (const id of ["ov-r2a", "an-r2a"]) {
    const slot = get(id);
    mount(t, renderQuotaHistoryChart, slot, ctx);
    const frame = plot(slot);
    fire(frame, "keydown", { key: "Home" });
    assert.match(frame.getAttribute("aria-valuetext"), /Fable 100%/);
    fire(frame, "keydown", { key: "ArrowRight" });
    assert.match(frame.getAttribute("aria-valuetext"), /Fable 78%/);
    fire(frame, "keydown", { key: "End" });
    assert.match(frame.getAttribute("aria-valuetext"), /Fable 未生效/);
    assert.doesNotMatch(must(slot, ".quota-history-line").getAttribute("d"), /H900/);
  }
});

test("Google's unchanged endpoints show the balance only within one cycle or an untimed full pool", async t => {
  const { ctx, get } = await fixture(t);
  const slot = get("gg-r2a");
  const future = stamp(now + day);
  const sample = (minutes, usedPercent, resetAt, more = {}) =>
    ({ at: stamp(now - minutes * minute), usedPercent, resetAt, ...more });
  const show = (...points) => {
    ctx.rangeState.quotaData = [{ provider: "google", poolKey: "weekly", scopeKey: "one",
      pool: { groupName: "Gemini Models", windowSeconds: 604800 }, points }];
    mount(t, renderQuotaHistoryChart, slot, ctx);
    fire(plot(slot), "pointermove", { clientX: 10 + plot(slot).clientWidth * .75, pointerType: "mouse" });
    return plot(slot).getAttribute("aria-valuetext");
  };
  const a = sample(600, 34.22, future), b = sample(120, 34.22, future, { gap: "gap" });
  assert.match(show(a, b), /65\.78% · 持平/);
  assert.match(show(a, { ...b, resetAt: stamp(now + day + 2000) }), /65\.78% · 持平/);
  assert.match(show(sample(600, 0, stamp(now - 600 * minute + 7 * day)),
    sample(120, 0, stamp(now - 120 * minute + 7 * day), { gap: "gap" })), /100% · 持平/);
  assert.equal(must(slot, ".history-singletons").children.length, 0);
  assert.match(show(sample(600, 0, null), sample(120, 0, null, { gap: "gap" })), /100% · 持平/);
  assert.match(show(a, { ...b, usedPercent: 37 }), /缺采/);
  assert.doesNotMatch(show(a, { ...b, reset: true }), /65\.78%|持平/);
  assert.doesNotMatch(show(a, { ...b, resetAt: stamp(now + day * 2) }), /65\.78%|持平/);
  const conflict = show(a, sample(400, null, null, { gap: "conflict" }), b);
  assert.match(conflict, /冲突/);
  assert.doesNotMatch(conflict, /65\.78%|持平/);
  assert.match(show(a, sample(400, null, null, { gap: "missing" }), { ...b, usedPercent: 42.22 }),
    /没有读数，前后从 65\.78% 降到 57\.78%/);
});

test("idle Google pools are not retired by another instance or joined across a whole short window", async t => {
  const { ctx, get } = await fixture(t);
  const at = mins => stamp(now - mins * minute);
  ctx.rangeState.quotaData = ["a", "b"].map((scopeKey, i) => ({
    provider: "google", scopeKey, poolKey: "short", reasons: ["unavailable"],
    pool: { windowSeconds: 18000, groupName: "Gemini Models" },
    points: [610, i ? 15 : 225].map(m => ({ at: at(m), usedPercent: 0, resetAt: null, gap: "gap" })),
  }));
  const slot = get("gg-r2a");
  mount(t, renderQuotaHistoryChart, slot, ctx);
  assert.doesNotMatch(must(slot, ".chart-legend").textContent, /历史/);
  fire(plot(slot), "pointermove", { clientX: 10 + plot(slot).clientWidth * .75, pointerType: "mouse" });
  assert.doesNotMatch(plot(slot).getAttribute("aria-valuetext"), /100%|持平/);
  ctx.rangeState.quotaData = [{ ...ctx.rangeState.quotaData[0], points: [
    { at: at(600), resetAt: stamp(now - 300 * minute - 2000), usedPercent: 0 },
    { at: stamp(now - 300 * minute - 1000), resetAt: stamp(now - 1000), usedPercent: 0, gap: "gap" },
  ] }];
  mount(t, renderQuotaHistoryChart, slot, ctx);
  fire(plot(slot), "pointermove", { clientX: 10 + plot(slot).clientWidth * .75, pointerType: "mouse" });
  assert.doesNotMatch(plot(slot).getAttribute("aria-valuetext"), /持平/, "the first deadline already elapsed");
});

test("a model that became inactive after an active zero no longer promises a full pool", async t => {
  const { ctx, get } = await fixture(t);
  ctx.rangeState.quotaData = [{ provider: "anthropic", scopeKey: "p", poolKey: "model",
    pool: { slot: "personal", scope: "weekly_scoped", model: "fable" },
    points: [15, 8, 1].map((mins, i) => ({
      at: stamp(now - mins * minute), gap: i ? "inactive" : null, resetAt: stamp(now + day), usedPercent: 0,
    })) }];
  for (const id of ["ov-r2a", "an-r2a"]) {
    const slot = get(id);
    mount(t, renderQuotaHistoryChart, slot, ctx);
    const frame = plot(slot);
    fire(frame, "keydown", { key: "Home" });
    assert.match(frame.getAttribute("aria-valuetext"), /Fable 100%/);
    fire(frame, "keydown", { key: "End" });
    assert.match(frame.getAttribute("aria-valuetext"), /Fable 未生效/);
    assert.match(must(slot, ".glance-caption").textContent, /1 次读数/);
  }
});

test("an inactive model can return to zero below the early refill threshold", async t => {
  const { ctx, get } = await fixture(t);
  const slot = get("an-r2a");
  ctx.rangeState.quotaData = [{ provider: "anthropic", scopeKey: "p", poolKey: "model",
    pool: { slot: "personal", scope: "weekly_scoped", model: "fable" },
    points: [3, 0, 0].map((usedPercent, i) => ({
      at: stamp(now - (600 - i * 200) * minute), gap: "inactive", resetAt: stamp(now + day), usedPercent,
    })) }];
  mount(t, renderQuotaHistoryChart, slot, ctx);
  const frame = plot(slot);
  fire(frame, "keydown", { key: "Home" });
  assert.match(frame.getAttribute("aria-valuetext"), /Fable 97%/);
  fire(frame, "keydown", { key: "End" });
  assert.match(frame.getAttribute("aria-valuetext"), /Fable 未生效/);
});

for (const [start, stop, next, last] of [[600, 480, 360, 5], [22, 15, 8, 1]])
test("a retired Google pool keeps its real zero through its last observation, " + (stop - last) + " minutes ago", async t => {
  const { ctx, get } = await fixture(t);
  const row = (poolKey, reasons, usedPercent, from, to) => ({
    provider: "google", poolKey, scopeKey: "g", reasons, pool: { groupName: "Gemini Models", windowSeconds: 604800 },
    points: [from, to].map(n => ({ at: stamp(now - n * minute), usedPercent, resetAt: stamp(now + day) })),
  });
  // The service can report 'unavailable' on the whole instance when a
  // single pool disappears. Both the old and the current row carry it.
  ctx.rangeState.quotaData = [row("retired", ["unavailable"], 100, start, stop), row("active", ["unavailable"], 34.33, next, last)];
  for (const id of ["ov-r2a", "gg-r2a"]) {
    const slot = get(id);
    mount(t, renderQuotaHistoryChart, slot, ctx);
    const frame = plot(slot), labels = slot.querySelectorAll(".ts-chart-key").map(el => el.textContent);
    assert.equal(new Set(labels).size, labels.length);
    assert.match(labels.join(" "), /以前的记录 \d\d\/\d\d/);
    fire(frame, "keydown", { key: "Home" });
    assert.match(frame.getAttribute("aria-valuetext"), / 0%/);
    fire(frame, "keydown", { key: "End" });
    assert.match(frame.getAttribute("aria-valuetext"), /65\.67%/);
    assert.doesNotMatch(frame.getAttribute("aria-valuetext"), / 0%/);
    assert.equal(slot.querySelectorAll(".quota-history-line").filter(path => /H900/.test(path.getAttribute("d"))).length, 1);
  }
});

const googleWindow = (poolKey, readings, windowSeconds = 604800) => ({
  provider: "google", scopeKey: "g", poolKey, reasons: ["unavailable"],
  pool: { groupName: "Gemini Models", windowSeconds },
  points: readings.map(([minutes, usedPercent, gap = usedPercent == null ? "missing" : null]) =>
    ({ at: stamp(now - minutes * minute), usedPercent, resetAt: stamp(now + day), gap })),
});

test("a Google window that returns after another one stops at its last zero and resumes under the same key", async t => {
  const { ctx, get } = await fixture(t);
  ctx.rangeState.quotaData = [googleWindow("b", [[8, 34.33]]), googleWindow("a", [[1, 100], [22, 100], [15, 100]])];
  for (const id of ["ov-r2a", "gg-r2a"]) {
    const slot = get(id);
    mount(t, renderQuotaHistoryChart, slot, ctx);
    const frame = plot(slot);
    fire(frame, "keydown", { key: "End" });
    assert.match(frame.getAttribute("aria-valuetext"), /18:59.* 0%/);
    fire(frame, "keydown", { key: "ArrowLeft" });
    const middle = frame.getAttribute("aria-valuetext");
    assert.match(middle, /18:52.*65\.67%/);
    assert.deepEqual(middle.match(/[\d.]+%/g), ["65.67%"], "no other balance, including gap comparisons");
    assert.equal(must(slot, ".ts-quota-gap-detail").hidden, true);
    fire(frame, "keydown", { key: "ArrowLeft" });
    assert.match(frame.getAttribute("aria-valuetext"), /18:45.* 0%/);
    assert.match(must(slot, ".glance-caption").textContent, /2 条线 · 4 次读数 · 7 天额度重置 0 次/);
    assert.match(must(slot, ".quota-history-line").getAttribute("d"), / H890\.63$/);
    assert.equal(must(slot, ".history-singletons").children.length, 2);
  }
});

test("a Google check with only a missing percentage still ends the absent window, without adding samples", async t => {
  const { ctx, get } = await fixture(t);
  ctx.rangeState.quotaData = [googleWindow("a", [[22, 100], [15, 100]]), googleWindow("b", [[8, null], [1, null]])];
  for (const id of ["ov-r2a", "gg-r2a"]) {
    const slot = get(id);
    mount(t, renderQuotaHistoryChart, slot, ctx);
    const frame = plot(slot);
    fire(frame, "pointermove", { clientX: 10 + frame.clientWidth, pointerType: "mouse" });
    assert.doesNotMatch(frame.getAttribute("aria-valuetext"), /%/);
    assert.match(must(slot, ".chart-legend").textContent, /以前的记录/);
    assert.match(must(slot, ".glance-caption").textContent, /1 条线 · 2 次读数/);
    assert.match(must(slot, ".quota-history-line").getAttribute("d"), / H890\.63$/);
    fire(frame, "keydown", { key: "End" });
    assert.match(frame.getAttribute("aria-valuetext"), /18:45.* 0%/);
  }
});

test("a Google window present without a value stays distinct from an absent window and a silent instance", async t => {
  const { ctx, get } = await fixture(t);
  const drawn = quotaSpy(ctx);
  ctx.rangeState.quotaData = [
    googleWindow("a", [[45, 100], [30, null], [15, 90, "gap"], [8, null]]),
    googleWindow("b", [[30, 30], [15, 32], [8, 34]]),
    { ...googleWindow("a", [[20, 85], [1, 86]]), scopeKey: "another" },
    { ...googleWindow("c", [[40, 5], [2, 6]]), provider: "openai" },
  ];
  for (const id of ["ov-r2a", "gg-r2a"]) {
    const slot = get(id);
    mount(t, renderQuotaHistoryChart, slot, ctx);
    assert.doesNotMatch(must(slot, ".chart-legend").textContent, /历史/);
    assert.match(must(slot, ".ts-quota-gap-detail").textContent, /没有读数，前后从 0% 升到 10%/);
    const b = drawn().find(line => line.id === JSON.stringify(["google", "g", "b"]));
    assert.deepEqual(b.points.map(p => p.breakBefore), [false, false, false]);
    fire(plot(slot), "keydown", { key: "End" });
    assert.match(plot(slot).getAttribute("aria-valuetext"), / 66%/);
    assert.doesNotMatch(plot(slot).getAttribute("aria-valuetext"), / 10%/);
  }
});

test("hidden Google checks split equal endpoints even across a long gap or a valueless return", async t => {
  const { ctx, get } = await fixture(t);
  ctx.rangeState.quotaData = [
    googleWindow("a", [[600, 100], [480, 100], [360, 100, "gap"], [240, null], [120, 100, "gap"], [5, 100]]),
    googleWindow("short", [[400, 12], [300, 13]], 18000),
  ];
  for (const id of ["ov-r2a", "gg-r2a"]) {
    const slot = get(id);
    mount(t, renderQuotaHistoryChart, slot, ctx);
    const paths = slot.querySelectorAll(".quota-history-line");
    assert.equal(paths.length, id === "ov-r2a" ? 1 : 2);
    assert.equal(paths[0].getAttribute("d").match(/M/g).length, 2);
    assert.match(paths[0].getAttribute("d"), / H900\.00$/);
    assert.equal(must(slot, ".ts-quota-gap-detail").hidden, true);
    for (const minutes of [400, 300]) {
      const frame = plot(slot);
      fire(frame, "pointermove", { clientX: 10 + frame.clientWidth * (1 - minutes / 1440), pointerType: "mouse" });
      assert.doesNotMatch(frame.getAttribute("aria-valuetext"), / 0%|持平|缺采/);
    }
  }
});

test("T33: Overview charts take full-width rows of their own, with a compact caption and legend", async () => {
  const css = (await readFile(new URL("variant.css", v3), "utf8")).replace(/\/\*[\s\S]*?\*\//g, "");
  assert.match(css, /--v3-plot-h:\s*clamp\(220px,\s*23vh,\s*255px\);/);
  assert.match(css, /#overview-dashboard\s*>\s*#ov-r2a\s*\{\s*grid-area:\s*3 \/ 1 \/ 4 \/ -1;\s*\}/);
  assert.match(css, /#overview-dashboard\s*>\s*#ov-r2b\s*\{\s*grid-area:\s*4 \/ 1 \/ 5 \/ -1;\s*\}/);
  assert.match(css, /\.chart-context\s*\{[^}]*min-block-size:\s*calc\(1\.35em \+ 6px\);\s*margin:\s*4px 0 0;/);
  assert.match(css, /\.chart-legend\s*\{[^}]*margin-block-start:\s*4px;/);
  // The scoped-pool colour exists in the base tokens and in the themes that retune the account colours.
  const blocks = [...css.matchAll(/([^{};]+)\{([^{}]*)\}/g)].filter(([, , rules]) => /--v3-pool-scoped:/.test(rules));
  for (const theme of [null, "light", "colorblind"]) {
    assert.ok(blocks.some(([selector]) => theme ? selector.includes('data-theme="' + theme + '"') : !selector.includes("data-theme")),
      "--v3-pool-scoped for " + (theme ?? "base"));
  }
});

test("Google snapshot badge names the snapshot clock, while each live pool keeps reset beside its own checkedAt", async t => {
  const { ctx, get, doc } = await fixture(t);
  const { createGoogleVariantView } = await import(new URL("provider-views.js", v3));
  const instance = ctx.agObs.instances[0];
  ctx.agObs.header = { ...ctx.agObs.header, asOf: stamp(now), refreshState: "ready", coverage: "complete" };
  instance.pools = [
    { poolKey: "a", poolName: "Gemini Models", groupName: "Gemini Models", windowSeconds: 18000,
      current: { checkedAt: "2026-12-13T18:04:00Z", resetAt: "2026-12-13T20:15:00Z",
        remainingPercent: 68, usedPercent: 32, state: "observed" },
      history: [], transitions: [], reasons: [] },
    { poolKey: "b", poolName: "另一时刻池", groupName: "另一时刻池", windowSeconds: 18000,
      current: { checkedAt: "2026-12-13T17:22:00Z", resetAt: "2026-12-13T21:40:00Z",
        remainingPercent: 45, usedPercent: 55, state: "observed" },
      history: [], transitions: [], reasons: [] },
  ];
  ctx.agObs.pools = instance.pools;
  const view = mount(t, createGoogleVariantView, get("google-view"), ctx);
  view.render("mount");
  const root = get("gg-r1b");
  const badge = () => plain(must(root, ".card-head .source-badge").textContent);
  const cellOf = name => {
    const cell = root.querySelectorAll(".v3-cell").find(node => must(node, ".v3-window-label b").textContent === name);
    assert.ok(cell, "Missing Google pool cell: " + name);
    return cell;
  };
  const timeOf = name => plain(must(cellOf(name), ".v3-window-time").textContent);
  const labelOf = name => plain(must(cellOf(name), "a.v3-pool-link").getAttribute("aria-label"));

  // header.asOf is the fresh snapshot time (19:00), not either pool's earlier checkedAt. That one is old: the head says so.
  assert.equal(badge(), "缺新的 5 小时额度读数 · 快照 19:00");
  assert.ok(must(root, ".card-head .source-badge").classList.contains("partial"));
  assert.doesNotMatch(root.textContent, /观测于/);
  assert.equal(timeOf("Gemini · 5 小时"), "重置 今天 20:15");
  assert.equal(timeOf("另一时刻池"), "重置 今天 21:40");
  assert.doesNotMatch(timeOf("Gemini · 5 小时"), /19:00|17:22/);
  assert.doesNotMatch(timeOf("另一时刻池"), /19:00|18:04/);
  assert.match(labelOf("Gemini · 5 小时"), /剩余 上次 68%.*下次重置 今天 20:15 · .*查看额度明细/);
  assert.match(labelOf("另一时刻池"), /剩余 上次 45%.*下次重置 今天 21:40 · .*查看额度明细/);

  // Re-stamping the snapshot moves only the badge; the pool keeps its own reading time.
  ctx.agObs.header = { ...ctx.agObs.header, asOf: "2026-12-13T18:47:00Z" };
  view.render("store");
  assert.equal(badge(), "缺新的 5 小时额度读数 · 快照 18:47");
  assert.equal(timeOf("Gemini · 5 小时"), "重置 今天 20:15");
  ctx.agObs.header = { ...ctx.agObs.header, refreshState: "failed" };
  view.render("store");
  assert.equal(badge(), "更新失败 · 缺新的 5 小时额度读数 · 快照 18:47");
  assert.ok(must(root, ".card-head .source-badge").classList.contains("warning"));
  assert.equal(timeOf("Gemini · 5 小时"), "重置 今天 20:15");
  ctx.agObs.header = { ...ctx.agObs.header, refreshState: "ready", coverage: "partial" };
  view.render("store");
  assert.equal(badge(), "缺新的 5 小时额度读数 · 部分读数 · 快照 18:47");

  // The refresh control and its pending accessibility state survive the header wording change.
  const legacy = doc.createElement("button");
  legacy.id = "t3-limit-refresh";
  get("t3-dashboard").append(legacy);
  ctx.agObs.header = { ...ctx.agObs.header, coverage: "complete" };
  view.render("store");
  const refresh = must(root, ".v3-refresh");
  assert.equal(refresh.textContent, "刷新观测");
  refresh.click();
  const pending = must(root, ".v3-refresh");
  assert.equal(pending.textContent, "刷新中…");
  assert.equal(pending.getAttribute("aria-busy"), "true");
  assert.equal(pending.getAttribute("aria-disabled"), "true");
  await turn();
  assert.equal(must(root, ".v3-refresh").textContent, "刷新观测");
  assert.equal(must(root, ".v3-refresh").hasAttribute("aria-busy"), false);
});

test("Google pool times keep cross-day dates, 0% is a reading like any other, and none borrows sibling, other-instance or header stamps", async t => {
  const { ctx, get } = await fixture(t);
  const { createGoogleVariantView } = await import(new URL("provider-views.js", v3));
  const instance = ctx.agObs.instances[0];
  ctx.agObs.header = { ...ctx.agObs.header, asOf: stamp(now), refreshState: "ready", coverage: "complete" };
  const expiredPoint = { checkedAt: stamp(now - 30 * minute), resetAt: stamp(now + hour),
    remainingPercent: 40, usedPercent: 60, state: "observed" };
  const pools = [
    { poolKey: "zero", poolName: "Zero pool", groupName: "Zero pool", windowSeconds: 18000,
      current: { checkedAt: stamp(now - 2 * minute), resetAt: "2026-12-14T01:30:00Z", remainingPercent: 0, usedPercent: 100, state: "observed" },
      history: [], transitions: [], reasons: [] },
    { poolKey: "cross", poolName: "Cross pool", groupName: "Cross pool", windowSeconds: 18000,
      current: { checkedAt: "2026-12-12T23:55:00Z", resetAt: "2026-12-14T01:30:00Z",
        remainingPercent: 0, usedPercent: 100, state: "observed" },
      history: [], transitions: [], reasons: [] },
    { poolKey: "missing", poolName: "Untimed pool", groupName: "Untimed pool", windowSeconds: 18000,
      current: { resetAt: stamp(now + 2 * hour), remainingPercent: 55, usedPercent: 45, state: "observed" },
      history: [], transitions: [], reasons: [] },
    { poolKey: "expired", poolName: "Old pool", groupName: "Old pool", windowSeconds: 604800,
      withdrawalReason: "expired",
      current: { ...expiredPoint, remainingPercent: null, usedPercent: null, state: "withdrawn" },
      historicalReading: { asOf: stamp(now - 5 * minute), value: { current: expiredPoint } },
      history: [expiredPoint], transitions: [], reasons: [] },
    { poolKey: "conflict", poolName: "Disputed pool", groupName: "Disputed pool", windowSeconds: 18000,
      current: { checkedAt: stamp(now - 3 * minute), resetAt: stamp(now + hour),
        remainingPercent: null, usedPercent: null, state: "conflict", reasons: [] },
      history: [{ ...expiredPoint, checkedAt: stamp(now - 20 * minute), remainingPercent: 44, usedPercent: 56 }], transitions: [], reasons: [] },
  ];
  const other = { instanceKey: "opaque-google-2", state: "ready", reasons: [], pools: [
    { poolKey: "other", poolName: "Zero pool", groupName: "Neighbour pool", windowSeconds: 18000,
      current: { checkedAt: "2026-12-13T16:15:00Z", resetAt: "2026-12-13T22:00:00Z",
        remainingPercent: 33, usedPercent: 67, state: "observed" },
      history: [], transitions: [], reasons: [] },
  ] };
  ctx.agObs.instances = [instance, other];
  instance.pools = pools;
  ctx.agObs.pools = [...pools, ...other.pools];
  const view = mount(t, createGoogleVariantView, get("google-view"), ctx);
  view.render("mount");
  const root = get("gg-r1b");
  const badge = () => plain(must(root, ".card-head .source-badge").textContent);
  const cellOf = name => {
    const cell = root.querySelectorAll(".v3-cell").find(node => must(node, ".v3-window-label b").textContent === name);
    assert.ok(cell, "Missing Google pool cell: " + name);
    return cell;
  };
  const timeOf = name => plain(must(cellOf(name), ".v3-window-time").textContent);
  const labelOf = name => plain(must(cellOf(name), "a.v3-pool-link").getAttribute("aria-label"));

  assert.equal(badge(), "缺 Gemini 额度读数 · 快照 19:00");
  assert.equal(root.querySelectorAll(".v3-cell").length, 6);
  assert.equal(must(root, ".v3-gg-grid").getAttribute("data-count"), "6");
  const valueOf = name => plain(must(cellOf(name), ".v3-window-value strong").textContent);
  const past = must(root, ".v3-past-pools");

  // Nothing left is a current reading, with its reset and its own time on one line.
  assert.equal(valueOf("Zero pool"), "0%");
  assert.equal(timeOf("Zero pool"), "重置 明天 01:30 · 读数 18:58");
  assert.match(must(cellOf("Zero pool"), '[data-state="live"]').getAttribute("aria-label"), /剩余 0%，余量低/);
  assert.match(labelOf("Zero pool"), /剩余 0%.*下次重置 明天 01:30 · 读数 18:58 · 查看额度明细/);

  // A reading of yesterday is the last one, by its date. The same for one that has just grown old, and for another instance.
  for (const [name, value, reset] of [["Cross pool", "上次 0% · 12/12 23:55", "明天 01:30"], ["Old pool", "上次 40% · 18:30", "今天 20:00"],
    ["Neighbour pool", "上次 33% · 16:15", "今天 22:00"]]) {
    assert.equal(cellOf(name).closest(".v3-past-pools"), null, name);
    assert.equal(cellOf(name).querySelector('[data-state="live"]'), null, name);
    assert.ok(cellOf(name).querySelector('[data-state="aged"]'), name);
    assert.equal(valueOf(name), value);
    assert.equal(timeOf(name), "重置 " + reset);
    assert.ok(labelOf(name).includes(value) && labelOf(name).includes("下次重置 " + reset), labelOf(name));
  }

  // A number without a time is none, and gets no time from the header, a sibling pool or the other instance.
  assert.equal(past.querySelectorAll(".v3-cell").length, 1);
  assert.ok(past.contains(cellOf("Untimed pool")));
  assert.equal(timeOf("Untimed pool"), "暂无读数");
  assert.doesNotMatch(labelOf("Untimed pool"), /55%|\d\d:\d\d/);

  // Two sources that disagree are named, with the last reading behind them.
  const disputed = must(cellOf("Disputed pool"), '.v3-window-time[data-state="gap"]');
  assert.equal(plain(disputed.textContent), "来源不一致 · 上次 44% · 18:40");
  assert.match(plain(disputed.getAttribute("aria-label")), /来源不一致.*下次重置 今天 20:00/);

  // A snapshot generated on another day carries its date too; pool lines still use their own checkedAt.
  ctx.agObs.header = { ...ctx.agObs.header, asOf: "2026-12-12T18:30:00Z" };
  view.render("store");
  assert.equal(badge(), "缺 Gemini 额度读数 · 快照 12/12 18:30");
  assert.equal(valueOf("Cross pool"), "上次 0% · 12/12 23:55");
  assert.equal(timeOf("Zero pool"), "重置 明天 01:30 · 读数 18:58");
  assert.equal(timeOf("Untimed pool"), "暂无读数");
});

test("v3 overview empty leading supplier reclaims grid and pointer snapping once staggered buckets arrive", async t => {
  const { ctx, get } = await fixture(t, { googleBucket: 60 }), slot = get("ov-r2b");
  const amounts = { openai: 100, anthropic: 300, google: 500, deepseek: 700 };
  const row = (provider, asOf, count = 60) => ({
    provider, bucketSeconds: 60, reasons: [],
    buckets: Array.from({ length: count }, (_, i) => {
      const from = asOf - (count - i) * minute;
      return { from: stamp(from), to: stamp(from + minute), exact: amounts[provider] + i, gap: null };
    }),
  });
  let data = [...["openai", "anthropic", "google"].map(p => row(p, now)), { provider: "deepseek", bucketSeconds: 60, reasons: [], buckets: [] }];
  const paint = () => { ctx.rangeState.flowHeader = { asOf: stamp(now) }; ctx.rangeState.flowData = data; mount(t, renderTokenFlowChart, slot, ctx); };
  paint();
  const f = plot(slot);
  const key = k => fire(f, "keydown", { key: k });
  const snap = () => ({
    text: f.getAttribute("aria-valuetext"),
    now: f.getAttribute("aria-valuenow"),
    max: f.getAttribute("aria-valuemax"),
    x: f.querySelector(".hover-crosshair.visible")?.getAttribute("x1") ?? null,
  });
  f.focus();
  key("ArrowDown"); // DeepSeek empty leads, OpenAI owns
  data = [...data.slice(0, 3), row("deepseek", now - 20007)];
  paint();

  key("End");
  const afterEnd = snap();
  assert.match(afterEnd.text, /18:59；DeepSeek 759；OpenAI 159/);
  assert.deepEqual([afterEnd.now, afterEnd.max, afterEnd.x], ["118", "118", "885.00"]);

  key("Home");
  const afterHome = snap();
  assert.match(afterHome.text, /18:00；DeepSeek 暂无；OpenAI 100/);
  assert.deepEqual([afterHome.now, afterHome.max, afterHome.x], ["0", "118", "0.00"]);

  fire(f, "click", { clientX: 10 + f.clientWidth * 24.66 / 60 });
  const afterClick = snap();
  assert.match(afterClick.text, /18:24；DeepSeek 725；OpenAI 124/);
  assert.deepEqual([afterClick.now, afterClick.max, afterClick.x], ["49", "118", "370.00"]);
});

test("v3 overview lagging supplier keeps ownership and reads clicked bucket accurately after staggered catch-up", async t => {
  const { ctx, get } = await fixture(t, { googleBucket: 60 }), slot = get("ov-r2b");
  const amounts = { openai: 100, anthropic: 300, google: 500 };
  let end = now;
  const row = (provider, asOf, count = 60) => ({
    provider, bucketSeconds: 60, reasons: [],
    buckets: Array.from({ length: count }, (_, i) => {
      const from = asOf - (count - i) * minute;
      return { from: stamp(from), to: stamp(from + minute), exact: amounts[provider] + i, gap: null };
    }),
  });
  let data = [row("openai", end, 60), row("anthropic", end - minute, 59), row("google", end, 60)];
  const paint = () => { ctx.rangeState.flowHeader = { asOf: stamp(end) }; ctx.rangeState.flowData = data; mount(t, renderTokenFlowChart, slot, ctx); };
  paint();
  const f = plot(slot);
  const key = k => fire(f, "keydown", { key: k });
  const snap = () => ({
    text: f.getAttribute("aria-valuetext"),
    now: f.getAttribute("aria-valuenow"),
    max: f.getAttribute("aria-valuemax"),
    x: f.querySelector(".hover-crosshair.visible")?.getAttribute("x1") ?? null,
  });

  key("ArrowUp"); // Closed -> Anthropic leads with 59 buckets
  end += 14000;
  data = [data[0], row("anthropic", end, 60), data[2]];
  paint();
  const rolled = snap();
  assert.match(rolled.text, /18:59；Anthropic 359；Google 559；OpenAI 159/);

  key("Home");
  const afterHome = snap();
  assert.match(afterHome.text, /18:00；Anthropic 300；Google 暂无；OpenAI 暂无/);
  assert.deepEqual([afterHome.now, afterHome.max, afterHome.x], ["0", "118", "0.00"]);

  fire(f, "click", { clientX: 10 + f.clientWidth * 24 / 60 });
  const afterClick = snap();
  assert.match(afterClick.text, /18:24；Anthropic 324；Google 524；OpenAI 124/);
  assert.deepEqual([afterClick.now, afterClick.max, afterClick.x], ["48", "118", "360.00"]);
});

test("v3 overview aligned leading supplier missing first or last bucket leaves sibling buckets clickable without 60s dead zones", async t => {
  const { ctx, get } = await fixture(t, { googleBucket: 60 }), slot = get("ov-r2b");
  const amounts = { openai: 100, anthropic: 300, google: 500 };
  const mk = (provider, fromIdx, toIdx) => ({
    provider, bucketSeconds: 60, reasons: [],
    buckets: Array.from({ length: toIdx - fromIdx }, (_, k) => {
      const i = fromIdx + k;
      const from = now - (60 - i) * minute;
      return { from: stamp(from), to: stamp(from + minute), exact: amounts[provider] + i, gap: null };
    }),
  });

  // Case 1: OpenAI starts 1 minute later (18:01..18:59); clicking 18:00:00 or 18:00:15 must read 18:00, not 18:01.
  ctx.rangeState.flowHeader = { asOf: stamp(now) };
  ctx.rangeState.flowData = [mk("openai", 1, 60), mk("anthropic", 0, 60), mk("google", 0, 60)];
  mount(t, renderTokenFlowChart, slot, ctx);
  let f = plot(slot);
  fire(f, "click", { clientX: 10 });
  assert.equal(f.querySelector(".hover-crosshair.visible")?.getAttribute("x1"), "0.00");
  assert.match(f.getAttribute("aria-valuetext"), /18:00；OpenAI 暂无；Anthropic 300；Google 500/);
  fire(f, "click", { clientX: 10 + f.clientWidth * (15 / 3600) });
  assert.match(f.getAttribute("aria-valuetext"), /18:00；OpenAI 暂无；Anthropic 300；Google 500/);

  // Case 2: OpenAI starts at 18:25..18:59; clicking exact 18:24:00 must read 18:24, not jump forward to 18:25.
  ctx.rangeState.flowHeader = { asOf: stamp(now) };
  ctx.rangeState.flowData = [mk("openai", 25, 60), mk("anthropic", 0, 60), mk("google", 0, 60)];
  mount(t, renderTokenFlowChart, slot, ctx);
  f = plot(slot);
  fire(f, "click", { clientX: 10 + f.clientWidth * (24 / 60) });
  assert.equal(f.querySelector(".hover-crosshair.visible")?.getAttribute("x1"), "360.00");
  assert.match(f.getAttribute("aria-valuetext"), /18:24；OpenAI 暂无；Anthropic 324；Google 524/);

  // Case 3: OpenAI ends 1 minute early (18:00..18:58); clicking 18:59:00 must match End and not jump back 60s to 18:58.
  ctx.rangeState.flowHeader = { asOf: stamp(now) };
  ctx.rangeState.flowData = [mk("openai", 0, 59), mk("anthropic", 0, 60), mk("google", 0, 60)];
  mount(t, renderTokenFlowChart, slot, ctx);
  f = plot(slot);
  fire(f, "click", { clientX: 10 + f.clientWidth * (59 / 60) });
  const click59Text = f.getAttribute("aria-valuetext");
  const click59X = f.querySelector(".hover-crosshair.visible")?.getAttribute("x1");
  assert.equal(click59X, "885.00");
  assert.match(click59Text, /18:59；OpenAI 暂无；Anthropic 359；Google 559/);
  fire(f, "keydown", { key: "End" });
  assert.equal(f.getAttribute("aria-valuetext"), click59Text);
  assert.equal(f.querySelector(".hover-crosshair.visible")?.getAttribute("x1"), "885.00");
});

test("cold-start loadingCoverage does not blank ready Anthropic/Google/OpenAI curves and updates OpenAI breaks in place", async t => {
  const { ctx, get } = await fixture(t);
  const quota = get("ov-r2a");
  const at = mins => stamp(now + mins * minute);
  let resolveCoverage;
  const coverage = new Promise(resolve => { resolveCoverage = resolve; });
  ctx.api = async path => {
    assert.match(path, /quota\/sampling-coverage/);
    return coverage;
  };
  ctx.rangeState.quotaData = [
    {
      provider: "openai", scopeKey: "verified-main", poolKey: "primary", reasons: [],
      points: [-62, -61, -20, -10].map(m => ({ at: at(m), usedPercent: m < -25 ? 73 : 74, resetAt: at(125) })),
    },
    {
      provider: "anthropic", scopeKey: "opaque-personal", poolKey: "weekly", reasons: [],
      pool: { slot: "personal", scope: "weekly_all" },
      points: [{ at: at(-50), usedPercent: 20, resetAt: at(1200) }, { at: at(-10), usedPercent: 22, resetAt: at(1200) }],
    },
    {
      provider: "google", scopeKey: "opaque-google", poolKey: "weekly", reasons: [],
      pool: { groupName: "Gemini Models", windowSeconds: 604800 },
      points: [{ at: at(-50), usedPercent: 30, resetAt: at(1200) }, { at: at(-10), usedPercent: 31, resetAt: at(1200) }],
    },
  ];
  mount(t, renderQuotaHistoryChart, quota, ctx);
  // While sampling-coverage is still pending, all three ready curves must already be drawn (no blank preparing screen).
  assert.doesNotMatch(quota.textContent, /正在核对额度历史/);
  assert.ok(quota.querySelector('path[data-provider="anthropic"]'), "Anthropic curve must not be blocked by OpenAI coverage");
  assert.ok(quota.querySelector('path[data-provider="google"]'), "Google curve must not be blocked by OpenAI coverage");
  const beforeOpenAi = quota.querySelector('path[data-provider="openai"]');
  assert.ok(beforeOpenAi);
  assert.equal((beforeOpenAi.getAttribute("d").match(/M/g) || []).length, 1);
  assert.match(must(quota, ".glance-caption").textContent, /正在核对停机记录/);

  // Once sampling-coverage resolves, OpenAI updates in place with the service break and clears the note.
  resolveCoverage({ gaps: [{ start: at(-60), end: at(-21), state: "service_not_running" }] });
  await new Promise(resolve => setImmediate(resolve));
  const afterOpenAi = quota.querySelector('path[data-provider="openai"]');
  assert.equal((afterOpenAi.getAttribute("d").match(/M/g) || []).length, 2);
  assert.doesNotMatch(must(quota, ".glance-caption").textContent, /正在核对停机记录/);
});

test("A4: shared Claude pools stay active at 0% after reset and inactive 0% recovers when active 0% follows in the same round", async t => {
  const { ctx, get } = await fixture(t);
  const at = mins => stamp(now - mins * minute);
  // Case 1: weekly_all shared pool has active usage, resets, then reports idle 0% with gap:"inactive" -> must show 100%, not 未生效.
  ctx.rangeState.quotaData = [{
    provider: "anthropic", scopeKey: "p", poolKey: "weekly",
    pool: { slot: "personal", scope: "weekly_all" },
    points: [
      { at: at(180), usedPercent: 40, resetAt: at(120), gap: null },
      { at: at(110), usedPercent: 0, resetAt: at(-5000), gap: "inactive", reset: true },
      { at: at(10), usedPercent: 0, resetAt: at(-5000), gap: "inactive" },
    ],
  }];
  for (const id of ["ov-r2a", "an-r2a"]) {
    const slot = get(id);
    mount(t, renderQuotaHistoryChart, slot, ctx);
    const frame = plot(slot);
    fire(frame, "keydown", { key: "End" });
    assert.match(frame.getAttribute("aria-valuetext"), /100%/);
    assert.doesNotMatch(frame.getAttribute("aria-valuetext"), /未生效/);
  }

  // Case 2: non-shared scoped pool starts with inactive 0%, then reports active 0% (gap: null) in the same round -> earlier 0% recovers.
  ctx.rangeState.quotaData = [{
    provider: "anthropic", scopeKey: "p", poolKey: "fable",
    pool: { slot: "personal", scope: "weekly_scoped", model: "fable" },
    points: [
      { at: at(60), usedPercent: 0, resetAt: at(-5000), gap: "inactive" },
      { at: at(30), usedPercent: 0, resetAt: at(-5000), gap: null },
    ],
  }];
  const an = get("an-r2a");
  mount(t, renderQuotaHistoryChart, an, ctx);
  const frame = plot(an);
  fire(frame, "keydown", { key: "Home" });
  assert.match(frame.getAttribute("aria-valuetext"), /Fable 100%/);
  assert.doesNotMatch(frame.getAttribute("aria-valuetext"), /未生效/);
  assert.match(must(an, ".glance-caption").textContent, /2 次读数/);
});

test("B6b: Claude long pause over 1 hour with changed usage breaks and reports 缺采 while flat same-cycle stays solid", async t => {
  const { ctx, get } = await fixture(t);
  const slot = get("an-r2a");
  const at = mins => stamp(now - mins * minute);
  const future = stamp(now + day);
  const showMid = points => {
    ctx.rangeState.quotaData = [{
      provider: "anthropic", scopeKey: "p", poolKey: "weekly",
      pool: { slot: "personal", scope: "weekly_all" },
      // Give both ends a short run. The renderer draws lone samples as dots.
      points: [{ ...points[0], at: at(601) }, ...points, { ...points[1], at: at(119) }],
    }];
    mount(t, renderQuotaHistoryChart, slot, ctx);
    const frame = plot(slot);
    // Midpoint between now-600m and now-120m is now-360m (75% of 24h window).
    fire(frame, "pointermove", { clientX: 10 + frame.clientWidth * 0.75, pointerType: "mouse" });
    return {
      text: frame.getAttribute("aria-valuetext"),
      segments: (must(slot, 'path[data-provider="personal"]').getAttribute("d").match(/M/g) || []).length,
    };
  };
  // Changed usage (20% -> 45%) across an 8h pause (with 120s reset rounding): breaks line and reports 缺采 with endpoints.
  const changed = showMid([
    { at: at(600), usedPercent: 20, resetAt: future, gap: null },
    { at: at(120), usedPercent: 45, resetAt: stamp(now + day + 120000), gap: null },
  ]);
  assert.equal(changed.segments, 2);
  assert.match(changed.text, /缺采/);
  assert.match(changed.text, /前后从 80% 降到 55%/);

  // Flat unchanged usage (20% -> 20%) across the same 8h pause within the same cycle: stays solid and reports 80%.
  const flat = showMid([
    { at: at(600), usedPercent: 20, resetAt: future, gap: null },
    { at: at(120), usedPercent: 20, resetAt: stamp(now + day + 120000), gap: null },
  ]);
  assert.equal(flat.segments, 1);
  assert.match(flat.text, /80%/);
  assert.doesNotMatch(flat.text, /缺采/);
});

// The context of the pages works these out itself; here they are given.
const given = (ctx, values) => { for (const [key, value] of Object.entries(values)) Object.defineProperty(ctx, key, { value, configurable: true }); };

test("a limit whose other limit leaves less says so, and the cards of Google have the colour of what is left", async t => {
  const { ctx, get } = await fixture(t);
  const { createGoogleVariantView } = await import(new URL("provider-views.js", v3));
  const figure = (kind, minutes, left) => ({ id: "google.gemini." + kind, provider: "google", slot: "gemini", account: "a", minutes, left, state: "current",
    readAt: stamp(now - minute), resetsAt: stamp(now + hour) });
  const rows = [figure("7d", 10080, 3.6), figure("5h", 300, 95.8)], worth = { "7d": [204e6, 57e8], "5h": [1317e6, 1375e6] };
  let same = true;
  given(ctx, { figures: { all: () => rows, get: id => rows.find(row => row.id === id) ?? null }, conversions: { awaited: () => false,
    of: row => { const [leftTokens, roundTokens] = worth[row?.id.split(".").at(-1)] ?? []; return leftTokens && { leftTokens, roundTokens, remainingPercent: row.left, same, models: [] }; } } });
  const view = mount(t, createGoogleVariantView, get("google-view"), ctx);
  view.render("mount");
  const cards = () => get("gg-r1a").querySelectorAll(".v3-estimate article");
  const [week, session] = cards();
  assert.match(session.textContent, /约 13\.17 亿[\s\S]*眼下受 7 天额度限制，最多约 2\.04 亿/);
  assert.doesNotMatch(week.textContent, /眼下受/);
  assert.match(week.getAttribute("style"), /--warning/);
  assert.match(session.getAttribute("style"), /--accent/);
  same = false;
  view.render("store");
  assert.doesNotMatch(get("gg-r1a").textContent, /眼下受/, "an older conversion does not say what counts now");
  same = true;
  rows[0].state = "last";
  view.render("store");
  assert.doesNotMatch(get("gg-r1a").textContent, /眼下受/, "nor does an old reading");
});

test("the heads of the cards warn of what these cards lack, by name, and of nothing else", async t => {
  const { ctx, get } = await fixture(t);
  const { createAnthropicVariantView } = await import(new URL("provider-views.js", v3));
  const figure = (id, minutes, state = "current") => ({ id, provider: "anthropic", slot: id.split(".")[1], account: "a", minutes, left: 40, state,
    readAt: stamp(now - minute), resetsAt: stamp(now + hour) });
  const rows = [figure("claude.school.5h", 300), figure("claude.personal.7d", 10080)];
  given(ctx, { figures: { all: () => rows, get: id => rows.find(row => row.id === id) ?? null } });
  for (const account of ctx.schemeB.accounts) Object.assign(account, { state: "partial", reasons: ["history_truncated", "pool_unavailable"] });
  const view = mount(t, createAnthropicVariantView, get("anthropic-view"), ctx);
  const head = id => { const badge = must(get(id), ".card-head .source-badge"); return [plain(badge.textContent), badge.classList.contains("partial")]; };
  view.render("mount");
  assert.deepEqual(head("an-r1a"), ["更新于 19:00", false]);
  assert.deepEqual(head("an-r1b"), ["更新于 19:00 · 没有 5 小时读数", false]);
  rows[1].state = "last";
  for (const account of ctx.schemeB.accounts) account.reasons = ["collector_lag"];
  view.render("store");
  assert.deepEqual(head("an-r1a"), ["还有记录没读完 · 19:00", true]);
  assert.deepEqual(head("an-r1b"), ["缺新的 7 天额度读数、还有记录没读完 · 19:00", true]);

  // Legacy dedicated pool aged/conflicted/reset and personal 5h reset must turn the card badge orange,
  // while personal 5h none remains green without a warning.
  rows[1].state = "current";
  for (const account of ctx.schemeB.accounts) account.reasons = ["pool_unavailable"];
  rows.push(figure("claude.personal.5h", 300, "none"));
  view.render("store");
  assert.deepEqual(head("an-r1b"), ["更新于 19:00 · 没有 5 小时读数", false]);

  rows[2].state = "reset";
  view.render("store");
  assert.deepEqual(head("an-r1b"), ["缺新的 5 小时额度读数 · 19:00", true]);

  rows[2].state = "current";
  rows.push(figure("claude.personal.7d.opus", 10080, "last"));
  view.render("store");
  assert.deepEqual(head("an-r1b"), ["缺新的专用额度读数 · 19:00", true]);

  rows[3].state = "reset";
  view.render("store");
  assert.deepEqual(head("an-r1b"), ["缺新的专用额度读数 · 19:00", true]);
});

test("a number of an account that is clicked brings the tables of that account", async t => {
  const { ctx, get } = await fixture(t);
  const { createAnthropicVariantView } = await import(new URL("provider-views.js", v3));
  const root = get("anthropic-view"), told = [], pass = root.dispatchEvent.bind(root);
  root.dispatchEvent = event => event.type === "tokenscope:claude-account" ? (told.push(event.detail), event.detail.settled(true), true) : pass(event);
  mount(t, createAnthropicVariantView, root, ctx).render("mount");
  for (const slot of ["school", "personal"]) {
    const link = must(root, `[data-v3-card="anthropic:${slot}:opus"] .v3-basis`);
    assert.equal(fire(link, "click").defaultPrevented, false);
    assert.deepEqual([told.at(-1)?.slot, told.at(-1)?.target], [slot, "#claude-pools"]);
  }
});
