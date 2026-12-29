import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import * as charts from "../../src/TokenScope.App/wwwroot/shared-charts-ui.js";

const { createSyncCrosshairBus, renderMultiQuotaChart, renderMultiTokenFlowChart } = charts;
const hour = 3600000, minute = 60000;
const start = Date.parse("2026-12-13T15:00:00Z");
const at = n => start + n * minute;
const quota = (provider, values, extra = {}) => ({
  id: provider, provider, label: provider,
  points: values.map((remainingPercent, i) => ({ at: at(i), remainingPercent })), ...extra,
});
const flow = (provider, values, bucketSeconds = 60) => ({
  id: provider, provider, label: provider, bucketSeconds,
  granularity: bucketSeconds === 3600 ? "hour" : "line",
  points: values.map((totalTokens, i) => ({ at: start + i * bucketSeconds * 1000, totalTokens })),
});

// Exercise the DOM produced by the real renderers and their EventTarget
// listeners. No HTML parser, fake chart implementation or browser required.
class Element extends EventTarget {
  constructor(doc, tag) {
    super();
    this.ownerDocument = doc;
    this.tagName = tag;
    this.children = [];
    this.attrs = new Map();
    this.dataset = {};
    this.style = { setProperty(name, value) { this[name] = String(value); } };
    this.hidden = false;
    this.clientWidth = 600;
    this.text = "";
  }
  classList = {
    contains: name => this.className.split(" ").includes(name),
    toggle: (name, enabled) => {
      const names = new Set(this.className.split(" ").filter(Boolean));
      enabled ? names.add(name) : names.delete(name);
      this.className = [...names].join(" ");
    },
    add: name => this.classList.toggle(name, true),
    remove: name => this.classList.toggle(name, false),
  };
  get className() { return this.getAttribute("class") ?? ""; }
  set className(name) { this.setAttribute("class", name); }
  get textContent() { return this.text + this.children.map(c => c.textContent).join(""); }
  set textContent(value) { this.replaceChildren(); this.text = String(value); }
  get previousElementSibling() {
    return this.parent?.children[this.parent.children.indexOf(this) - 1] ?? null;
  }
  getAttribute(name) { return this.attrs.get(name) ?? null; }
  setAttribute(name, value) { this.attrs.set(name, String(value)); }
  removeAttribute(name) { this.attrs.delete(name); }
  append(...nodes) {
    for (const node of nodes) {
      node.remove();
      this.children.push(node);
      node.parent = this;
    }
  }
  remove() {
    if (this.parent) this.parent.children.splice(this.parent.children.indexOf(this), 1);
    this.parent = null;
  }
  replaceChildren(...nodes) {
    this.text = "";
    for (const child of this.children) child.parent = null;
    this.children = [];
    this.append(...nodes);
  }
  getBoundingClientRect() { return { width: this.clientWidth, height: 260, left: 10, top: 0 }; }
  all(name) {
    const matches = name === "*" || (name.startsWith(".")
      ? this.classList.contains(name.slice(1)) : this.tagName === name);
    return [...(matches ? [this] : []), ...this.children.flatMap(node => node.all(name))];
  }
  one(name) {
    const match = this.all(name)[0];
    assert.ok(match, "missing " + name);
    return match;
  }
}

function fire(el, type, attrs = {}) {
  const event = new Event(type, { cancelable: true });
  for (const [key, value] of Object.entries(attrs)) Object.defineProperty(event, key, { value });
  el.dispatchEvent(event);
  return event;
}

function fixture(t, opts, renderer = renderMultiQuotaChart) {
  const doc = {
    createElement: tag => new Element(doc, tag),
    createElementNS(namespace, tag) {
      assert.equal(namespace, "http://www.w3.org/2000/svg");
      return new Element(doc, tag);
    },
  };
  const root = doc.createElement("section");
  const chart = doc.createElement("div");
  const dock = doc.createElement("div");
  const caption = doc.createElement("p");
  const legend = doc.createElement("div");
  caption.className = "glance-caption";
  chart.setAttribute("tabindex", "0");
  dock.hidden = true;
  root.append(chart, caption, dock, legend);
  const handle = renderer(chart, {
    chartId: "chart", startMs: start, endMs: at(6), readoutEl: dock, legendEl: legend, ...opts,
  });
  t.after(() => handle.destroy());
  const frame = chart.one(".history-chart");
  return {
    root, chart, frame, dock, caption, legend, handle,
    y: () => chart.one(".value-axis").children.map(el => el.textContent),
    markers: () => chart.all(".point-marker").filter(el => !el.hidden),
    cross: () => chart.one(".hover-crosshair"),
    key: key => fire(frame, "keydown", { key }),
  };
}

test("frozen exports and bus: dispatch the source and instant verbatim, including zero, then unsubscribe", () => {
  assert.deepEqual(Object.keys(charts), ["createSyncCrosshairBus", "renderMultiQuotaChart", "renderMultiTokenFlowChart"]);
  const bus = createSyncCrosshairBus();
  const received = [];
  const off = bus.subscribe(event => received.push(event));
  bus.emit("a", 0);
  bus.clear("a");
  off();
  bus.emit("b", 5);
  assert.deepEqual(received, [{ sourceId: "a", atMs: 0 }, { sourceId: "a", atMs: null }]);
});

test("theme rules keep multi-series fills light, strokes crisp, and reset decorations legible", () => {
  const css = readFileSync(new URL("../../src/TokenScope.App/wwwroot/shared-charts-ui.css", import.meta.url), "utf8");
  assert.match(css, /^\.ts-chart-frame\.multi-series \.area-path\s*\{\s*opacity:\s*0?\.06;/m);
  assert.match(css, /\[data-theme="light"\] \.ts-chart-frame\.multi-series \.area-path\s*\{\s*opacity:\s*0?\.05;/);
  assert.match(css, /\.ts-chart-frame \.line-path\s*\{[^}]*stroke-width:\s*2\.2px;[^}]*drop-shadow\(0 0 4px color-mix\(in srgb, currentColor 42%, transparent\)\)/);
  assert.match(css, /\[data-theme="light"\][^{]*\.line-path\s*\{\s*filter:\s*none;/);
  assert.match(css, /\.quota-reset-marker line\s*\{\s*opacity:\s*0?\.5;/);
  for (const target of ["marker line", "point", "legend"]) {
    assert.match(css, new RegExp('\\[data-theme="light"\\][^{]*\\.quota-reset-' + target + '\\s*\\{[^}]*#b7791f'));
  }
});

test("full-row plots keep a comfortable height, a flush-left value axis and a compact one-line footer", () => {
  const css = readFileSync(new URL("../../src/TokenScope.App/wwwroot/shared-charts-ui.css", import.meta.url), "utf8");
  assert.match(css, /\.ts-chart-frame\.history-chart\s*\{\s*min-height:\s*215px;\s*height:\s*clamp\(220px, 23vh, 255px\);\s*margin-left:\s*calc\(38px \* var\(--ui-scale\)\);\s*margin-right:\s*4px;/);
  assert.match(css, /\.ts-chart-frame\.history-chart \.value-axis\s*\{\s*right:\s*calc\(100% \+ 5px\);\s*width:\s*calc\(34px \* var\(--ui-scale\)\);/);
  assert.match(css, /\.ts-chart-frame \.chart-y-unit\s*\{\s*bottom:\s*calc\(100% \+ 4px\);\s*left:\s*calc\(-38px \* var\(--ui-scale\)\);/);
  assert.match(css, /\.ts-chart-legend\s*\{[^}]*gap:\s*4px 14px;\s*margin-block-start:\s*4px;/);
  assert.match(css, /\.ts-chart-readout\s*\{[^}]*min-block-size:\s*calc\(1\.35em \+ 6px\);\s*padding-block:\s*2px 1px;/);
});

test("desktop readout keeps fixed tracks on wide screens without 24px overflow clipping and wraps cleanly in narrow containers", () => {
  const css = readFileSync(new URL("../../src/TokenScope.App/wwwroot/shared-charts-ui.css", import.meta.url), "utf8");
  assert.match(css, /\.plot-readout:has\(> \.ts-chart-readout\)\s*\{[^}]*container-type:\s*inline-size;[^}]*container-name:\s*ts-readout;/s);
  const desktop = /@media \(min-width: 761px\) \{([\s\S]*?)\n\}\n\.ts-chart-legend/.exec(css)?.[1] ?? "";
  assert.match(desktop, /\.ts-chart-readout\s*\{\s*display:\s*grid;\s*grid-template-columns:\s*9em repeat\(var\(--ts-cols, 1\), minmax\(0, 1fr\)\);\s*align-items:\s*baseline;\s*gap:\s*2px 10px;\s*min-block-size:\s*24px;\s*block-size:\s*auto;\s*overflow:\s*visible;/);
  assert.doesNotMatch(desktop, /^\s*block-size:\s*24px;/m);
  assert.doesNotMatch(desktop, /overflow:\s*hidden;/);
  assert.match(desktop, /@container ts-readout \(inline-size < 720px\)/);
  assert.match(desktop, /> \.ts-readout-val\s*\{\s*flex:\s*0 0 auto;\s*white-space:\s*nowrap;/);
  assert.match(desktop, /> \.ts-readout-label\s*\{\s*flex:\s*0 0 auto;\s*white-space:\s*nowrap;/);
  assert.doesNotMatch(desktop, /text-overflow:\s*ellipsis/);
  assert.match(css, /\.ts-chart-frame\.history-chart \.point-marker\s*\{[^}]*pointer-events:\s*none;/);
  const v3 = readFileSync(new URL("../../src/TokenScope.App/wwwroot/variants/v3/variant.css", import.meta.url), "utf8");
  assert.match(v3, /\.chart-context > \.glance-caption\s*\{\s*transition:\s*none;\s*\}/);
  assert.match(v3, /@media \(min-width: 761px\) \{\s*:is\([^{]*\) \.chart-context\s*\{\s*min-block-size:\s*24px;\s*\}/);
});

test("adaptive quota uses the complete visible band; three independent strokes sit above all gradient fills", t => {
  const series = [
    quota("openai", [96, 93, 91], { color: "var(--accent)" }),
    quota("anthropic", [84, 82, 78], { dash: "5 3", color: "#ef8822" }),
    quota("google", [93, 90, 89]),
  ];
  const f = fixture(t, { series });
  assert.deepEqual(Object.keys(f.handle), ["destroy", "setExternalHover"]);
  assert.equal(typeof f.handle.update, "function");
  assert.deepEqual(f.y(), ["70%", "80%", "90%", "100%"]);
  assert.ok(f.frame.classList.contains("quota-history-chart"));
  assert.ok(f.frame.classList.contains("multi-series"));
  const grid = f.chart.one(".chart-grid").children;
  assert.equal(grid.length, 4);
  assert.equal(grid[0].getAttribute("y1"), "220.00");
  assert.equal(grid.at(-1).getAttribute("y1"), "14.00");
  const layers = f.chart.one("svg").children;
  assert.ok(layers.indexOf(f.chart.one(".ts-chart-areas")) < layers.indexOf(f.chart.one(".ts-chart-lines")));
  const strokes = f.chart.all(".line-path");
  assert.equal(strokes.length, 3);
  assert.equal(strokes[1].style.strokeDasharray, "5 3");
  assert.equal(strokes[1].style.color, "#ef8822");
  assert.match(strokes[0].getAttribute("d"), / H150\.00 V/);
  const fills = f.chart.all(".area-path");
  const defs = f.chart.all("linearGradient");
  assert.equal(defs.length, 3);
  assert.equal(new Set(defs.map(el => el.getAttribute("id"))).size, 3);
  assert.equal(fills.length, 3);
  for (const [i, fill] of fills.entries()) {
    assert.equal(fill.style.fill, "url(#" + defs[i].getAttribute("id") + ")");
    assert.match(fill.getAttribute("d"), / Z$/);
    assert.equal(defs[i].children.length, 2);
    assert.equal(defs[i].children[0].getAttribute("stop-opacity"), "1");
  }
  assert.equal(f.chart.all("polyline").length, 0);
  assert.equal(f.chart.all("text").length, 0);
  assert.equal(f.chart.all(".ts-chart-readout").length, 0);
  assert.match(f.legend.textContent, /openai.*anthropic.*google/);
  f.handle.setExternalHover(at(1));
  assert.equal(f.markers().length, 3);
  assert.deepEqual(f.dock.all("b").map(el => el.textContent), ["93%", "82%", "90%"]);
  assert.equal(f.dock.all("b")[1].style.color, "#ef8822");
  assert.equal(f.cross().getAttribute("x1"), "150.00");
});

test("narrow bands keep 20 points of context at both limits, full-scale opt-out and singleton", t => {
  const scale = (values, adaptiveY = true) => fixture(t, { series: [quota("openai", values)], adaptiveY });
  assert.deepEqual(scale([92, 100]).y(), ["80%", "85%", "90%", "95%", "100%"]);
  assert.deepEqual(scale([80, 100]).y(), ["80%", "85%", "90%", "95%", "100%"]);
  assert.deepEqual(scale([0, 5]).y(), ["0%", "5%", "10%", "15%", "20%"]);
  assert.deepEqual(scale([93, 95], false).y(), ["0%", "25%", "50%", "75%", "100%"]);
  const one = scale([91]);
  assert.equal(one.chart.one(".history-singletons").children.length, 1);
  one.key("Home");
  assert.equal(one.markers().length, 1);
  assert.match(one.dock.textContent, /91%/);
});

test("nulls and explicit gaps split the area and stroke, reset starts a new run, zero stays observed", t => {
  const line = quota("anthropic", [82, 78, 0, 73, 0, 99, 97]);
  line.points[2].isGap = true;
  line.points[5].isReset = true;
  const f = fixture(t, { series: [line] });
  assert.equal(f.chart.one(".gap-marker").one("rect").getAttribute("width"), "150");
  assert.equal(f.chart.one(".quota-reset-markers").one("line").getAttribute("x1"), "750.00");
  assert.equal(f.chart.one(".quota-reset-point").style.left, 750 / 900 * 100 + "%");
  assert.equal(f.chart.one(".line-path").getAttribute("d").match(/M/g).length, 3);
  assert.equal(f.chart.one(".area-path").getAttribute("d").match(/Z/g).length, 3);
  // 78 → 73 changed across the explicit gap: one dashed bridge. A reset is never bridged.
  assert.deepEqual(f.chart.all(".ts-bridge-path").map(el => el.getAttribute("d")), ["M150.00,59.32 L450.00,69.62"]);
  assert.equal(f.legend.textContent, "anthropic额度重置");
  f.handle.setExternalHover(at(2));
  assert.equal(f.markers().length, 0);
  assert.match(f.dock.textContent, /暂无/);
  assert.doesNotMatch(f.dock.textContent, /0%/);
  f.handle.setExternalHover(at(4));
  assert.equal(f.markers().length, 1);
  assert.match(f.dock.textContent, /0%/);
  f.handle.setExternalHover(at(5));
  assert.match(f.dock.textContent, /99%.*重置/);
});

test("quiet hours and idle days inside one reset cycle stay one solid step, never a gap or a bridge", t => {
  // 90 quiet minutes between two readings are no usage, not a missing observation.
  const points = [0, 10, 100, 110].map(i => ({ at: at(i), remainingPercent: 90 - i / 10 }));
  const f = fixture(t, { series: [{ provider: "google", points }], endMs: at(120) });
  const d = f.chart.one(".line-path").getAttribute("d");
  assert.equal(d.match(/M/g).length, 1);
  assert.match(d, /^M0\.00,[\d.]+ H75\.00 V[\d.]+ H750\.00 V/);
  assert.equal(f.chart.all(".gap-marker").length + f.chart.all(".ts-bridge-path").length, 0);
  f.handle.setExternalHover(at(45));
  assert.equal(f.markers().length, 1);
  assert.match(f.dock.textContent, /google 89%$/);

  // Day 1 reads 99%, day 2 is idle, day 3 still reads 99% and then 98%, extending cleanly to right edge.
  const day = 24 * hour;
  const idle = { provider: "openai", points: [[0, 99], [2 * day, 99], [2 * day + 3 * hour, 98]]
    .map(([offset, remainingPercent]) => ({ at: start + offset, remainingPercent })) };
  const g = fixture(t, { series: [idle], endMs: start + 3 * day });
  assert.equal(g.chart.one(".line-path").getAttribute("d"), "M0.00,24.30 H637.50 V34.60 H900.00");
  assert.equal(g.chart.all(".gap-marker").length + g.chart.all(".ts-bridge-path").length, 0);
  assert.equal(g.legend.textContent, "openai");
  g.handle.setExternalHover(start + day);
  assert.equal(g.markers().length, 1);
  // Leftmost stamp shows the cursor time consistently without toggling per-series clock suffixes.
  assert.equal(g.dock.textContent, "12/14 15:00openai 99%");
  // Moving the window recomputes run starts, so the idle day stays held afterwards.
  g.handle.update({ startMs: start + day + hour });
  g.handle.update({ startMs: start });
  g.handle.setExternalHover(start + day);
  assert.equal(g.dock.textContent, "12/14 15:00openai 99%");
  // Hovering on the right-edge held segment still reads the latest observed balance.
  g.handle.setExternalHover(start + 2 * day + 12 * hour);
  assert.equal(g.markers().length, 1);
  assert.equal(g.dock.textContent, "12/16 03:00openai 98%");
});

test("an explicit missing reading still ends a run: a flat balance stays solid, only a changed one is bridged", t => {
  const line = quota("openai", [99, 99, null, 99, 98, 97, 90]);
  line.points[5].isGap = true;
  const f = fixture(t, { series: [line] });
  // 99 | missing | 99 joins the solid step; 98 | missing | 90 gets the dashed bridge.
  assert.equal(f.chart.one(".line-path").getAttribute("d"), "M0.00,24.30 H600.00 V34.60 H600.00");
  assert.equal(f.chart.one(".area-path").getAttribute("d").match(/Z/g).length, 1);
  assert.deepEqual(f.chart.all(".ts-bridge-path").map(el => el.getAttribute("d")), ["M600.00,34.60 L900.00,117.00"]);
  assert.equal(f.chart.one(".history-singletons").children.length, 1);
  assert.equal(f.chart.all(".gap-marker").length, 2);
  assert.equal(f.legend.textContent, "openai");
  // Flat gap (99 | missing | 99) stays on the solid step; changed gap (98 | missing | 90) stays unobserved.
  f.handle.setExternalHover(at(2));
  assert.equal(f.markers().length, 1);
  assert.match(f.dock.textContent, /openai 99%$/);
  f.handle.setExternalHover(at(5));
  assert.equal(f.markers().length, 0);
  assert.match(f.dock.textContent, /openai 暂无$/);
  f.handle.setExternalHover(at(3));
  assert.match(f.dock.textContent, /openai 99%$/);
});

test("reset lines and dots cluster within 12 viewBox units, but every reset stays selectable", t => {
  const resets = (provider, minutes) => ({
    provider, points: minutes.map(i => ({ at: at(i), remainingPercent: 100, isReset: true })),
  });
  const f = fixture(t, { endMs: at(150), series: [resets("google", [11, 32]), resets("openai", [10, 30])] });
  // Six units per minute: 10/11 share a marker, 30/32 are exactly 12 apart.
  assert.deepEqual(f.chart.all(".quota-reset-marker").map(m => m.one("line").getAttribute("x1")),
    ["60.00", "180.00", "192.00"]);
  assert.equal(f.chart.all(".quota-reset-point").length, 3);
  // Equal balances on both sides of a reset never join or bridge: each reset starts its own run.
  assert.equal(f.chart.one(".history-singletons").children.length, 4);
  assert.equal(f.chart.all(".ts-bridge-path").length, 0);
  for (const [i, provider] of [[10, "openai"], [11, "google"], [30, "openai"], [32, "google"]]) {
    f.handle.setExternalHover(at(i));
    assert.ok(f.dock.textContent.includes("15:" + i));
    assert.ok(f.dock.textContent.includes(provider + " 100% · 重置"));
  }
  f.key("Home");
  f.key("ArrowRight");
  assert.match(f.dock.textContent, /15:11.*google 100% · 重置/);

  // Rounded coordinates can be 12 apart even when the event is 1 ms too early.
  const points = [at(3) + 20100, at(5) + 20100, at(20), at(22) - 1]
    .map(at => ({ at, remainingPercent: 90, isReset: true }));
  const exact = fixture(t, { endMs: at(150), series: [{ provider: "openai", points }] });
  assert.deepEqual(exact.chart.all(".quota-reset-marker").map(m => m.one("line").getAttribute("x1")),
    ["20.01", "32.01", "120.00"]);
});

test("hourly totals cover exactly one real hour, including clipped boundaries and a missing hour", t => {
  const line = flow("google", [1200, 1800, null, 0], 3600);
  const f = fixture(t, { series: [line], startMs: at(30), endMs: at(210) }, renderMultiTokenFlowChart);
  const path = f.chart.one(".line-path");
  assert.equal(path.getAttribute("data-granularity"), "hour");
  assert.equal(f.frame.one(".chart-y-unit").textContent, "Token/时");
  assert.ok(!f.frame.classList.contains("multi-series"));
  assert.equal(f.frame.all(".area-path").length, 1);
  assert.equal(path.style.strokeDasharray, undefined);
  const d = path.getAttribute("d");
  assert.doesNotMatch(d, /[CLQS]/);
  assert.match(d, /^M0\.00,[\d.]+ H150\.00 V[\d.]+ H450\.00 M750\.00,[\d.]+ H900\.00$/);
  // Token flow keeps its missing-bucket bridge and legend key; only quota changed.
  assert.deepEqual(f.chart.all(".ts-bridge-path").map(el => el.getAttribute("d")), ["M450.00,34.60 L750.00,220.00"]);
  assert.match(f.legend.textContent, /每点 60 分钟.*观测缺口/);
  f.handle.setExternalHover(at(31));
  assert.match(f.dock.textContent, /1\.2K.*15:00–16:00/);
  f.handle.setExternalHover(at(59));
  assert.match(f.dock.textContent, /1\.2K/);
  f.handle.setExternalHover(at(60));
  assert.match(f.dock.textContent, /1\.8K/);
  f.handle.setExternalHover(at(120));
  assert.equal(f.markers().length, 0);
  f.handle.setExternalHover(at(200));
  assert.match(f.dock.textContent, /google 0/);
  f.key("Home");
  f.key("ArrowRight");
  assert.equal(f.cross().getAttribute("x1"), "150.00");
});

test("mixed flow plots equal per-minute values at equal heights and discloses the exact hourly total", t => {
  const fine = flow("openai", [0, 310000, 15, 90, 20, 7]);
  fine.points[1].at = new Date(at(1)).toISOString();
  const coarse = flow("google", [18600000, 0], 3600);
  const f = fixture(t, { endMs: at(120), series: [fine, coarse] }, renderMultiTokenFlowChart);
  assert.equal(f.frame.one(".chart-y-unit").textContent, "Token/分");
  assert.ok(f.frame.classList.contains("multi-series"));
  assert.deepEqual(f.y(), ["0", "0.08M", "0.16M", "0.24M", "0.32M"]);
  const [curve, step] = f.chart.all(".line-path");
  assert.equal(curve.getAttribute("d").match(/ C/g).length, 5);
  assert.match(curve.getAttribute("d"), / 7\.50,20\.44 C/);
  assert.equal(step.getAttribute("d"), "M0.00,20.44 H450.00 V220.00 H900.00");
  assert.equal(step.style.strokeDasharray, "6 4");
  assert.equal(f.chart.all(".area-path").length, 1);
  assert.ok(f.chart.one(".area-path").getAttribute("d").startsWith(curve.getAttribute("d")));
  assert.equal(f.chart.all("linearGradient").length, 1);
  assert.match(f.legend.textContent, /每点 1 分钟.*google · 60 分钟均值/);
  assert.equal(f.legend.all(".legend-line")[1].style.borderTopStyle, "dashed");
  f.handle.setExternalHover(at(1));
  assert.equal(f.markers().length, 2);
  assert.equal(f.markers()[0].style.top, f.markers()[1].style.top);
  assert.deepEqual(f.dock.all("b").map(el => el.textContent),
    ["0.31M", "0.31M/分（整时 18.6M）"]);
  assert.match(f.frame.getAttribute("aria-valuetext"), /18\.6M）/);
  f.handle.setExternalHover(at(60));
  assert.match(f.dock.textContent, /暂无.*0\/分（整时 0）/);
});

test("filtering recalculates native units, fills and rates without mutating source totals or custom dashes", t => {
  const fine = flow("openai", [1550000, 0], 300);
  const coarse = { ...flow("google", [18600000], 3600), dash: "3 2" };
  const filterOptions = ["all", "openai", "google"].map(key => ({ key, label: key }));
  const f = fixture(t, { series: [fine, coarse], filterOptions }, renderMultiTokenFlowChart);
  const [all, openai, google] = f.chart.all("button");
  const unit = () => f.frame.one(".chart-y-unit").textContent;
  for (const choice of [openai, google]) {
    fire(choice, "click");
    assert.ok(!f.frame.classList.contains("multi-series"));
    assert.equal(unit(), choice === openai ? "Token/5分" : "Token/时");
    assert.equal(f.frame.all(".area-path").length, 1);
    assert.equal(f.frame.one("stop").getAttribute("stop-opacity"), "0.27");
    assert.doesNotMatch(f.legend.textContent, /折算/);
    f.key("Home");
    assert.equal(f.dock.one("b").textContent, choice === openai ? "1.55M" : "18.6M");
    fire(all, "click");
    assert.ok(f.frame.classList.contains("multi-series"));
    assert.equal(unit(), "Token/分");
    assert.equal(f.frame.all(".line-path")[1].style.strokeDasharray, "3 2");
    f.key("Home");
    assert.equal(f.markers()[0].style.top, f.markers()[1].style.top);
    assert.match(f.dock.textContent, /0\.31M\/分.*1\.55M.*0\.31M\/分.*18\.6M/);
  }
  assert.equal(coarse.points[0].totalTokens, 18600000);
});

test("provider token-flow axes use the Chinese 万/亿 ladder without losing tick precision; other charts keep M/K", t => {
  const axis = (chartId, peak) => fixture(t, {
    chartId, endMs: at(2),
    series: [flow(chartId === "deepseek" ? "deepseek" : chartId.includes("-an-") ? "anthropic" : "google",
      [0, peak])],
  }, renderMultiTokenFlowChart).y();
  for (const chartId of ["v3-an-flow", "v3-gg-flow", "deepseek"]) {
    assert.deepEqual(axis(chartId, 3_200_000), ["0", "80 万", "160 万", "240 万", "320 万"]);
    assert.deepEqual(axis(chartId, 58_000), ["0", "1.5 万", "3.0 万", "4.5 万", "6.0 万"]);
    assert.deepEqual(axis(chartId, 1_150_000_000), ["0", "3 亿", "6 亿", "9 亿", "12 亿"]);
    // 2,500-tick steps cannot be shown in 万 with one decimal; keep every tick exact.
    assert.deepEqual(axis(chartId, 10_000), ["0", "2,500", "5,000", "7,500", "10,000"]);
    // A quota chart on the same provider page keeps its percentage axis.
    const quotaChart = fixture(t, { chartId, series: [quota("google", [93, 90])] });
    assert.deepEqual(quotaChart.y(), ["80%", "85%", "90%", "95%", "100%"]);
  }
  assert.deepEqual(axis("v3-ov-flow", 3_200_000), ["0", "0.8M", "1.6M", "2.4M", "3.2M"]);
  assert.deepEqual(axis("chart", 3_200_000), ["0", "0.8M", "1.6M", "2.4M", "3.2M"]);
});

test("gap-only and out-of-window series do not dilute or rescale the only visible series", t => {
  const later = flow("anthropic", [800], 300);
  later.points[0].at = at(20);
  const f = fixture(t, { series: [flow("google", [null], 3600), later, flow("openai", [12, 34])] },
    renderMultiTokenFlowChart);
  assert.equal(f.frame.one(".chart-y-unit").textContent, "Token/分");
  assert.ok(!f.frame.classList.contains("multi-series"));
  assert.equal(f.frame.one("stop").getAttribute("stop-opacity"), "0.27");
  assert.match(f.legend.textContent, /google · 暂无数据.*anthropic · 暂无数据/);
});

test("pointer keeps the previous hour until the exact boundary; fine buckets snap to their real timestamp", t => {
  const hourly = fixture(t, { endMs: at(120), series: [flow("google", [900, 1800], 3600)] }, renderMultiTokenFlowChart);
  fire(hourly.frame, "pointermove", { clientX: 309 });
  assert.match(hourly.dock.textContent, /900.*15:00–16:00/);
  fire(hourly.frame, "pointermove", { clientX: 310 });
  assert.match(hourly.dock.textContent, /1\.8K.*16:00–17:00/);
  const fine = fixture(t, { series: [flow("openai", [2, 17, 23])] }, renderMultiTokenFlowChart);
  // 15:01 is at x=110 (clientX=110), 15:02 is at x=210 (clientX=210); midpoint is 160.
  fire(fine.frame, "pointermove", { clientX: 155 });
  assert.equal(fine.cross().getAttribute("x1"), "150.00");
  assert.match(fine.dock.textContent, /15:01–15:02.*17/);
  fire(fine.frame, "pointermove", { clientX: 165 });
  assert.equal(fine.cross().getAttribute("x1"), "300.00");
  assert.match(fine.dock.textContent, /15:02–15:03.*23/);
});

test("daily view aligns ticks to local hours; optional docks are siblings, never overlays", t => {
  const f = fixture(t, { timezone: "America/New_York", endMs: at(1440), series: [quota("openai", [80, 78])],
    readoutEl: null, legendEl: null });
  assert.equal(f.chart.one(".history-axis").children[0].textContent, "12:00");
  assert.equal(f.frame.all(".ts-chart-readout").length + f.frame.all(".ts-chart-legend").length, 0);
  f.key("Home");
  assert.match(f.chart.one(".ts-chart-readout").textContent, /10:00.*80%/);
  assert.equal(f.chart.one(".ts-chart-legend").textContent, "openai");
});

test("single fine flow readout preserves exact optional components including zero, not missing data", t => {
  const line = flow("openai", [1200000, 4258737, null, 0, 500]);
  Object.assign(line.points[1], { inputTokens: 4254830, cachedTokens: 0, outputTokens: 3907 });
  const f = fixture(t, { series: [line], timezone: "America/New_York" }, renderMultiTokenFlowChart);
  assert.equal(f.chart.one(".line-path").getAttribute("d").match(/M/g).length, 2);
  assert.ok(f.y().at(-1).endsWith("M"));
  f.handle.setExternalHover(at(1));
  assert.match(f.dock.textContent, /10:01.*4\.26M.*输入 4\.25M.*缓存读 0.*输出 3\.9K/);
  f.handle.setExternalHover(at(2));
  assert.match(f.dock.textContent, /暂无/);
  f.handle.setExternalHover(at(3));
  assert.match(f.dock.textContent, /openai 0/);
  assert.doesNotMatch(f.dock.textContent, /缓存读/);
});

test("a sweep rewrites the readout's fixed slots in place; only a change of series count rebuilds them", t => {
  const anthropic = quota("anthropic", [84, 82, 78, 77, 76, 99, 97], { color: "#ef8822" });
  anthropic.points[2].isGap = true;
  anthropic.points[5].isReset = true;
  const filterOptions = ["all", "openai"].map(key => ({ key, label: key }));
  const f = fixture(t, { filterOptions, series: [
    quota("openai", [96, 93, 91, 90, 88, 85, 80]), anthropic, quota("google", [93, 90, 89, 88, 87, 86, 85]),
  ] });
  const readout = f.dock.one(".ts-chart-readout");
  const time = readout.one(".ts-readout-time");
  const entries = readout.all(".ts-chart-reading");
  const cells = entries.map(entry => [...entry.children]);
  const same = (actual, expected) => actual.length === expected.length && actual.every((node, i) => node === expected[i]);
  const intact = () => same(readout.children, [time, ...entries]) && entries.every((entry, i) => same(entry.children, cells[i]));
  const text = () => f.frame.getAttribute("aria-valuetext");
  assert.equal(readout.style["--ts-cols"], "3");
  assert.deepEqual(cells.map(row => row.map(node => node.tagName + "." + node.className)),
    Array(3).fill(["span.ts-readout-label", "b.ts-readout-val", "small.ts-readout-meta"]));
  // Any node added to or swapped into the readout or a reading counts as a rebuild.
  let rebuilt = 0;
  for (const node of [readout, ...entries]) {
    for (const method of ["append", "replaceChildren"]) {
      const original = node[method];
      node[method] = (...nodes) => {
        rebuilt++;
        return original.apply(node, nodes);
      };
    }
  }

  // Sweep right and back across samples, held readings, the gap and the reset: every instant is read in place.
  const xs = Array.from({ length: 151 }, (_, i) => 10 + 4 * i);
  const readings = new Set();
  for (const clientX of [...xs, ...xs.toReversed()]) {
    fire(f.frame, "pointermove", { clientX });
    readings.add(text());
  }
  assert.ok(readings.size > 7, "the sweep read more than the seven samples");
  assert.ok(intact());
  assert.equal(rebuilt, 0);

  f.handle.setExternalHover(at(1));
  assert.equal(text(), "12/13 15:01；openai 93%；anthropic 82%；google 90%");
  assert.equal(cells[1][1].style.color, "#ef8822");
  assert.ok(!cells[1][1].classList.contains("gap"));
  // Held readings keep a clean consistent format without per-series clock suffixes; explicit gaps show "暂无".
  f.handle.setExternalHover(at(1) + 30000);
  assert.equal(text(), "12/13 15:01；openai 93%；anthropic 暂无；google 90%");
  assert.deepEqual(cells[1].map(node => node.textContent), ["anthropic ", "暂无", ""]);
  assert.ok(cells[1][1].classList.contains("gap"));
  assert.equal(cells[1][1].style.color, "");
  f.handle.setExternalHover(at(5));
  assert.deepEqual(cells[1].map(node => node.textContent), ["anthropic ", "99%", " · 重置"]);
  assert.ok(!cells[1][1].classList.contains("gap"));
  assert.equal(cells[1][1].style.color, "#ef8822");
  assert.deepEqual(cells[0].map(node => node.textContent), ["openai ", "85%", ""]);

  // A note a variant appended to a reading belongs to that instant and goes with it.
  const note = f.root.ownerDocument.createElement("small");
  note.textContent = " · 部分覆盖";
  Element.prototype.append.call(entries[0], note);
  f.handle.setExternalHover(at(3));
  assert.equal(note.parent, null);
  assert.doesNotMatch(f.dock.textContent, /部分覆盖/);

  // Up/Down rotates which series leads by rewriting the same slots, colours included.
  f.key("ArrowUp");
  assert.deepEqual(cells.map(row => row[0].textContent), ["anthropic ", "google ", "openai "]);
  assert.equal(cells[0][1].style.color, "#ef8822");
  assert.equal(text(), "12/13 15:03；anthropic 77%；google 88%；openai 90%");
  f.key("Escape");
  assert.equal(f.dock.textContent, "");
  assert.equal(f.dock.hidden, true);
  assert.equal(text(), null);

  // A data refresh with the same series keeps every slot.
  f.handle.update({ endMs: at(6) });
  f.handle.setExternalHover(at(4));
  assert.equal(text(), "12/13 15:04；openai 88%；anthropic 76%；google 87%");
  assert.ok(intact());
  assert.equal(rebuilt, 0);

  const [all, openai] = f.chart.all("button");
  fire(openai, "click");
  assert.equal(readout.style["--ts-cols"], "1");
  assert.equal(readout.all(".ts-chart-reading").length, 1);
  f.key("Home");
  assert.equal(text(), "12/13 15:00；openai 96%");
  fire(all, "click");
  assert.equal(readout.style["--ts-cols"], "3");
  assert.equal(readout.all(".ts-chart-reading").length, 3);
});

test("pointer and tap link two different windows by time, not fraction; no echoes or stale clears", t => {
  const bus = createSyncCrosshairBus(), events = [];
  bus.subscribe(event => events.push(event));
  const a = fixture(t, { syncBus: bus, syncSourceId: "quota", series: [quota("openai", [93, 92, 91, 90])] });
  const b = fixture(t, { syncBus: bus, syncSourceId: "flow", endMs: at(12),
    series: [flow("google", [100], 3600)] }, renderMultiTokenFlowChart);
  fire(a.frame, "pointermove", { clientX: 310 });
  assert.deepEqual(events, [{ sourceId: "quota", atMs: at(3) }]);
  assert.equal(a.cross().getAttribute("x1"), "450.00");
  assert.equal(b.cross().getAttribute("x1"), "225.00");
  assert.ok(b.cross().classList.contains("visible"));
  assert.equal(b.markers().length, 1);
  assert.ok(a.caption.classList.contains("ts-reading-active") && !a.dock.hidden);
  fire(a.frame, "pointerleave");
  assert.deepEqual(events.at(-1), { sourceId: "quota", atMs: null });
  assert.ok(!b.cross().classList.contains("visible"));
  assert.ok(!a.caption.classList.contains("ts-reading-active") && a.dock.hidden);
  fire(b.frame, "pointerup", { pointerType: "touch", clientX: 110 });
  fire(b.frame, "pointerleave", { pointerType: "touch" });
  assert.deepEqual(events.at(-1), { sourceId: "flow", atMs: at(2) });
  assert.match(a.dock.textContent, /91%/);
  bus.clear("older-source");
  assert.match(a.dock.textContent, /91%/);
  a.handle.setExternalHover(null);
  assert.equal(a.markers().length, 0);
  assert.equal(events.length, 4);
  b.key("Escape");
  assert.equal(events.length, 5);
  a.handle.setExternalHover(at(100));
  assert.ok(!a.cross().classList.contains("visible"));
});

test("bus and direct external hover use [start, end); the local last sample stays reachable", t => {
  const bus = createSyncCrosshairBus();
  const f = fixture(t, { syncBus: bus, series: [quota("openai", [99, 98, 97])], endMs: at(2) });
  for (const incoming of [t => bus.emit("other", t), f.handle.setExternalHover]) {
    incoming(start);
    assert.equal(f.cross().getAttribute("x1"), "0.00");
    assert.match(f.dock.textContent, /99%/);
    incoming(at(2) - 1);
    assert.ok(f.cross().classList.contains("visible"));
    assert.match(f.dock.textContent, /98%/);
    incoming(at(2));
    assert.ok(!f.cross().classList.contains("visible"));
    assert.equal(f.markers().length, 0);
    assert.equal(f.dock.textContent, "");
    assert.equal(f.frame.getAttribute("aria-valuetext"), null);
    f.key("End");
    assert.match(f.dock.textContent, /97%/);
    incoming(at(2) + 1);
    assert.ok(!f.cross().classList.contains("visible"));
  }
});

test("Escape dismisses only the current out-of-range source and only once", t => {
  const bus = createSyncCrosshairBus(), events = [];
  const f = fixture(t, { syncBus: bus, series: [quota("openai", [99, 98, 97])], endMs: at(2) });
  fire(f.frame, "focus");
  bus.emit("old", start);
  bus.emit("current", at(2));
  bus.clear("old");
  assert.ok(f.dock.hidden && !f.cross().classList.contains("visible"));
  bus.subscribe(event => events.push(event));
  f.key("Escape");
  f.key("Escape");
  assert.deepEqual(events, [{ sourceId: "current", atMs: null }]);
});

test("keyboard navigates real samples and changes the leading series; Escape and blur clear the dock", t => {
  const f = fixture(t, { series: [quota("openai", [95, 92, 91]), quota("google", [86, 84, 82])] });
  assert.equal(f.frame.getAttribute("tabindex"), "0");
  assert.equal(f.frame.getAttribute("role"), "slider");
  assert.equal(f.frame.getAttribute("aria-valuemax"), "2");
  fire(f.frame, "focus");
  assert.match(f.frame.getAttribute("aria-valuetext"), /91%.*82%/);
  for (const [key, x] of [["Home", "0.00"], ["ArrowRight", "150.00"], ["End", "300.00"], ["ArrowLeft", "150.00"]]) {
    assert.equal(f.key(key).defaultPrevented, true);
    assert.equal(f.cross().getAttribute("x1"), x);
  }
  f.key("ArrowUp");
  assert.match(f.dock.textContent, /google.*84%.*openai.*92%/);
  f.key("ArrowDown");
  assert.match(f.dock.textContent, /openai.*92%.*google.*84%/);
  assert.equal(f.key("Tab").defaultPrevented, false);
  f.key("Escape");
  assert.equal(f.markers().length, 0);
  assert.equal(f.dock.textContent, "");
  assert.equal(f.caption.hidden, false);
  f.key("Home");
  fire(f.frame, "blur");
  assert.equal(f.dock.hidden, true);
});

test("pills pass the actual option object, preserve pressed state and rescale only the chosen provider", t => {
  const rangeOptions = [{ key: "1d", days: 1, label: "1 天" }, { key: "7d", days: 7, label: "7 天" }];
  const filterOptions = [{ key: "all", label: "全部" }, { key: "openai", label: "OpenAI" }];
  const calls = [];
  const f = fixture(t, {
    series: [quota("openai", [93, 90]), quota("google", [1, 12])], rangeOptions, filterOptions,
    onRangeChange: opt => calls.push(opt), onFilterChange: opt => calls.push(opt),
  });
  const [all, openai, day, week] = f.chart.all("button");
  assert.equal(day.getAttribute("aria-pressed"), "true");
  fire(week, "click");
  assert.equal(calls[0], rangeOptions[1]);
  assert.equal(week.getAttribute("aria-pressed"), "true");
  assert.equal(day.getAttribute("aria-pressed"), "false");
  fire(openai, "click");
  assert.equal(calls[1], filterOptions[1]);
  assert.equal(all.getAttribute("aria-pressed"), "false");
  assert.equal(f.chart.all(".line-path").length, 1);
  assert.doesNotMatch(f.legend.textContent, /google/);
  assert.equal(f.y()[0], "80%");
  fire(all, "click");
  assert.equal(f.chart.all(".line-path").length, 2);
  assert.equal(f.y()[0], "0%");
});

test("empty, gap-only and invalid windows remain honest, with usable controls and no native tooltips", t => {
  const script = readFileSync(new URL("../../src/TokenScope.App/wwwroot/shared-charts-ui.js", import.meta.url), "utf8");
  assert.doesNotMatch(script, /<title\b|\btitle\s*=|setAttribute\(["']title["']/);
  const a = fixture(t, { series: [quota("google", [null, null])] });
  assert.equal(a.chart.one(".empty-state").textContent, "当前时间范围暂无额度历史观测");
  assert.equal(a.dock.all(".ts-chart-reading").length, 0);
  assert.match(a.legend.textContent, /google.*暂无数据/);
  assert.equal(a.frame.getAttribute("tabindex"), null);
  a.handle.setExternalHover(start);
  assert.equal(a.dock.hidden, true);
  const b = fixture(t, { series: [] }, renderMultiTokenFlowChart);
  assert.equal(b.chart.one(".empty-state").textContent, "当前时间范围暂无已核 Token 流记录");
  let requested;
  const f = fixture(t, { series: [quota("openai", [12])], endMs: start, emptyText: "没有记录 <img>",
    rangeOptions: [{ key: "6h", label: "6 小时", range: "6h", bucketSeconds: 300 }],
    onRangeChange: opt => { requested = opt; } }, renderMultiTokenFlowChart);
  assert.equal(f.chart.one(".empty-state").textContent, "没有记录 <img>");
  fire(f.chart.one("button"), "click");
  assert.equal(requested.bucketSeconds, 300);
  assert.equal(f.chart.all("img").length, 0);
  const c = fixture(t, { chartId: 'c" onclick="', series: [quota("google", [35, 34], { label: "G <img>" })] });
  c.key("Home");
  assert.match(c.dock.textContent, /G <img>/);
  assert.match(c.chart.one("linearGradient").getAttribute("id"), /^[a-zA-Z0-9_-]+$/);
  for (const node of c.root.all("*")) {
    assert.equal(node.getAttribute("title"), null);
    assert.notEqual(node.tagName, "title");
  }
});

test("resize redraws only the time labels; destroy disconnects observer, input handlers, bus and external mounts", t => {
  let observer;
  const prev = globalThis.ResizeObserver;
  globalThis.ResizeObserver = class {
    constructor(callback) { observer = this; this.notify = callback; }
    observe(el) { this.frame = el; }
    disconnect() { this.disconnected = true; }
  };
  t.after(() => {
    if (prev) globalThis.ResizeObserver = prev;
    else delete globalThis.ResizeObserver;
  });
  const bus = createSyncCrosshairBus(), received = [];
  bus.subscribe(event => received.push(event));
  let clicks = 0;
  const f = fixture(t, { syncBus: bus, series: [flow("openai", [0, 7, 12])], endMs: at(60),
    rangeOptions: [{ key: "1h", label: "近 1 小时" }], onRangeChange: () => clicks++ }, renderMultiTokenFlowChart);
  const axis = f.chart.one(".history-axis");
  const line = f.chart.one(".line-path");
  const button = f.chart.one("button");
  const count = axis.children.length;
  observer.frame.clientWidth = 240;
  observer.notify();
  assert.ok(axis.children.length < count);
  assert.equal(line, f.chart.one(".line-path"));
  f.key("Home");
  f.handle.destroy();
  f.handle.destroy();
  assert.ok(observer.disconnected);
  assert.equal(f.chart.children.length, 0);
  assert.equal(f.chart.getAttribute("tabindex"), "0");
  assert.equal(f.dock.children.length + f.legend.children.length, 0);
  assert.equal(f.caption.hidden, false);
  assert.equal(f.dock.hidden, true);
  assert.deepEqual(received.at(-1), { sourceId: "chart", atMs: null });
  assert.equal(f.key("Home").defaultPrevented, false);
  fire(button, "click");
  fire(f.frame, "pointermove", { clientX: 250 });
  f.handle.setExternalHover(start);
  assert.equal(received.length, 2);
  assert.equal(clicks, 0);
  bus.emit("other", start);
  assert.equal(f.dock.hidden, true);
});

function quotaRefreshFixture(t) {
  const pool = left => quota("openai", [96, 89, 78, left, 41, 35, 22, 18], { id: "weekly", label: "weekly" });
  const f = fixture(t, { series: [pool(67)], activeRangeKey: "1d" });
  const { left, width } = f.frame.getBoundingClientRect();
  const point = (pointerType = "mouse") => fire(f.frame, pointerType === "touch" ? "pointerup" : "pointermove",
    { pointerType, clientX: left + width / 2 });
  const update = (value, opts) => f.handle.update({ series: [pool(value)], ...opts });
  function reading(time, value, label = "weekly") {
    assert.equal(f.dock.one(".ts-readout-val").textContent, value);
    assert.equal(f.dock.one(".ts-readout-time").textContent, time);
    assert.equal(f.dock.one(".ts-readout-label").textContent.trim(), label);
    assert.equal(f.dock.hidden, false);
    assert.ok(f.caption.classList.contains("ts-reading-active"));
    assert.ok(f.frame.getAttribute("aria-valuetext").includes(label + " " + value));
    assert.ok(f.cross().classList.contains("visible"));
    assert.equal(f.markers().length, 1);
  }
  function cleared() {
    assert.equal(f.dock.hidden, true);
    assert.equal(f.dock.textContent, "");
    assert.equal(f.frame.getAttribute("aria-valuetext"), null);
    assert.ok(!f.caption.classList.contains("ts-reading-active"));
    assert.ok(!f.cross().classList.contains("visible"));
    assert.equal(f.markers().length, 0);
  }
  return { ...f, point, update, reading, cleared };
}

test("a stationary pointer reads the corrected quota on redraw without another move", t => {
  const f = quotaRefreshFixture(t);
  f.point();
  f.reading("12/13 15:03", "67%");
  f.update(56);
  f.reading("12/13 15:03", "56%");
});

for (const action of ["pointerleave", "blur"]) {
  test(action + " clears a refreshed quota reading through the next redraw", t => {
    const f = quotaRefreshFixture(t);
    if (action === "blur") fire(f.frame, "focus");
    f.point();
    f.update(56);
    f.reading("12/13 15:03", "56%");
    if (action === "pointerleave") fire(f.frame, action, { pointerType: "mouse" });
    else fire(f.frame, action);
    f.cleared();
    f.update(60);
    f.cleared();
  });
}

test("a sliding window keeps the instant while the point's index and position change", t => {
  const f = quotaRefreshFixture(t);
  f.point();
  f.reading("12/13 15:03", "67%");
  const x = Number(f.cross().getAttribute("x1"));
  // The old pixel and index now both refer to 15:04 (41%).
  f.update(52, { startMs: at(1), endMs: at(7) });
  f.reading("12/13 15:03", "52%");
  assert.ok(Number(f.cross().getAttribute("x1")) < x);
});

test("keyboard navigation continues from the refreshed quota sample", t => {
  const f = quotaRefreshFixture(t);
  fire(f.frame, "focus");
  f.key("Home");
  f.key("ArrowRight");
  f.reading("12/13 15:01", "89%");
  f.update(62);
  f.reading("12/13 15:01", "89%");
  f.key("ArrowRight");
  f.reading("12/13 15:02", "78%");
});

test("switching pools after a refresh keeps the instant between retained samples", t => {
  const series = kept => ["A", "B", "C", "D"].map((id, i) => ({
    provider: "google", id, label: id,
    points: (kept ? [0, 2, 3, 5] : [0, 2, 5]).map(m => ({
      at: at(m), remainingPercent: 90 - 10 * i - m, resetAt: at(30), breakBefore: !kept && m === 5,
    })),
  }));
  const f = fixture(t, { series: series(true), explainQuotaGaps: true });
  f.key("End");
  f.key("ArrowLeft");
  assert.match(f.dock.textContent, /15:03.*A 87%/);
  f.handle.update({ series: series(false) });
  function checkLead(lead) {
    assert.equal(f.dock.one(".ts-readout-label").textContent.trim(), lead);
    assert.match(f.frame.getAttribute("aria-valuetext"), new RegExp("15:03；" + lead + " 缺采"));
    assert.equal(f.cross().getAttribute("x1"), "450.00");
  }
  checkLead("A");
  f.key("ArrowUp");
  checkLead("B");
  f.key("ArrowDown");
  checkLead("A");
  f.key("ArrowLeft");
  assert.match(f.dock.textContent, /15:02.*A 88%/);
  f.key("ArrowLeft");
  assert.match(f.dock.textContent, /15:00.*A 90%/);
});

test("a tap stays selected through touch leave and refresh", t => {
  const f = quotaRefreshFixture(t);
  f.point("touch");
  fire(f.frame, "pointerleave", { pointerType: "touch" });
  f.reading("12/13 15:03", "67%");
  f.update(59);
  f.reading("12/13 15:03", "59%");
});

for (const action of ["pointerleave", "Escape"]) {
  test(action + " dismisses the reading and refresh does not bring it back", t => {
    const f = quotaRefreshFixture(t);
    f.point();
    f.reading("12/13 15:03", "67%");
    if (action === "Escape") f.key(action);
    else fire(f.frame, action, { pointerType: "mouse" });
    f.cleared();
    f.update(60);
    f.cleared();
  });
}

test("a different range or pool never inherits the old percentage", t => {
  const f = quotaRefreshFixture(t);
  f.point();
  f.reading("12/13 15:03", "67%");
  f.update(55, { activeRangeKey: "7d", startMs: at(-6) });
  f.cleared();
  f.key("End");
  f.reading("12/13 15:06", "22%");
  f.handle.update({ series: [quota("openai", [77, 71, 64, 55, 48, 34, 0], { id: "session", label: "session" })] });
  f.cleared();
});

test("flow navigation counts from the most overlapping bucket, including empty buckets", t => {
  const values = Array.from({ length: 32 }, (_, i) => i);
  for (const [key, expected] of [["ArrowLeft", 19], ["ArrowDown", 19], ["PageUp", 10], ["ArrowRight", 21], ["PageDown", 30]]) {
    const f = fixture(t, { endMs: at(32), series: [flow("openai", values)] }, renderMultiTokenFlowChart);
    f.key("Home"); f.key("PageDown"); f.key("PageDown");
    const line = flow("openai", values);
    for (const p of line.points) p.at += 15000;
    if (key === "ArrowDown") line.points[20].totalTokens = null;
    f.handle.update({ startMs: at(.25), endMs: at(32.25), series: [line] });
    assert.equal(f.handle.focusState.atMs, at(20.25));
    assert.equal(f.dock.one(".ts-readout-val").textContent, key === "ArrowDown" ? "暂无" : "20");
    f.key(key);
    assert.equal(f.handle.focusState.atMs, at(expected + .25), key);
  }
});

test("flow cursor follows the first dated account past an empty slot, taking the earlier bucket on a tie", t => {
  const empty = { ...flow("school", []), id: null };
  const options = shift => {
    const personal = flow("personal", [0, 0, 0, 0]);
    const burst = at(2) + 20000;
    for (const p of personal.points) {
      p.at += shift;
      if (p.at <= burst && burst < p.at + minute) p.totalTokens = 900;
    }
    return { startMs: start + shift, endMs: at(4) + shift, series: [empty, personal] };
  };
  const f = fixture(t, options(0), renderMultiTokenFlowChart);
  f.key("Home"); f.key("ArrowRight"); f.key("ArrowRight");
  for (const [shift, index] of [[15000, 2], [30000, 1]]) {
    f.handle.update(options(shift));
    assert.match(f.dock.textContent, /personal 900/);
    assert.match(f.dock.textContent, /school 暂无/);
    assert.equal(f.handle.focusState.atMs, at(index) + shift);
    assert.equal(f.frame.getAttribute("aria-valuenow"), String(index));
  }
  f.key("ArrowLeft");
  assert.equal(f.handle.focusState.atMs, at(.5));
});

for (const input of ["mouse", "touch"]) {
  test("flow cursor drops a " + input + " reading when the only dated account changes", t => {
    const options = id => ({ series: [flow("school", []), { ...flow("personal", [0, 900, 0]), id }] });
    let f = fixture(t, options("a"), renderMultiTokenFlowChart);
    fire(f.frame, input === "touch" ? "pointerup" : "pointermove", { pointerType: input, clientX: 110 });
    assert.match(f.dock.textContent, /personal 900/);
    if (input === "touch") f = remountFocusedChart(t, f, options("b"), renderMultiTokenFlowChart);
    else f.handle.update(options("b"));
    assert.ok(f.dock.hidden);
    assert.equal(f.frame.getAttribute("aria-valuetext"), null);
    assert.equal(f.cross().classList.contains("visible"), false);
  });
}

test("timestamped gaps in the first flow series keep their own keyboard steps", t => {
  const gaps = flow("school", [null, null, null]);
  const other = flow("personal", [7, 900, 8]);
  for (const p of other.points) p.at += 15000;
  const f = fixture(t, { series: [gaps, other] }, renderMultiTokenFlowChart);
  f.key("Home"); f.key("ArrowRight");
  assert.equal(f.handle.focusState.provider, "school");
  assert.equal(f.handle.focusState.atMs, at(0) + 15000);
  assert.match(f.dock.textContent, /school 暂无.*personal 7/);
  f.key("ArrowRight");
  assert.equal(f.handle.focusState.provider, "school");
  assert.equal(f.handle.focusState.atMs, at(1));
  assert.match(f.dock.textContent, /school 暂无.*personal 7/);
});

for (const mode of ["mouse", "touch", "keyboard", "direct", "zero-bucket placeholder"]) {
  test("empty slot readout order stays separate from dated bucket ownership: " + mode, t => {
    const empty = mode === "zero-bucket placeholder"
      ? { provider: "school", id: "empty", label: "school", points: [] }
      : { ...flow("school", []), id: null };
    const burst = at(0) + 44000;
    const options = (shift = 0, id = "a", last = 184) => {
      const personal = { ...flow("personal", [0, 0, last]), id };
      for (const p of personal.points) {
        p.at += shift;
        if (p.at <= burst && burst < p.at + minute) p.totalTokens = 613;
      }
      return { startMs: start + shift, endMs: at(3) + shift, series: [empty, personal] };
    };
    let f = fixture(t, options(), renderMultiTokenFlowChart);
    fire(f.frame, "focus");
    assert.match(f.frame.getAttribute("aria-valuetext"), /personal 184；school 暂无/);
    f.key("ArrowUp");
    assert.match(f.frame.getAttribute("aria-valuetext"), /school 暂无；personal 184/);
    if (mode === "direct") {
      f.key("ArrowLeft");
    } else {
      f.key("Escape");
      assert.equal(f.frame.getAttribute("aria-valuetext"), null);
      assert.ok(f.dock.hidden);
      if (mode === "mouse" || mode === "touch") {
        fire(f.frame, mode === "touch" ? "pointerup" : "pointermove", { pointerType: mode, clientX: 210 });
      } else {
        f.key("Home");
        f.key("ArrowRight");
      }
    }
    assert.match(f.frame.getAttribute("aria-valuetext"), /school 暂无；personal 0/);
    assert.equal(f.handle.focusState.provider, "personal");
    assert.equal(f.handle.focusState.atMs, at(1));
    assert.equal(f.frame.getAttribute("aria-valuenow"), "1");

    f.handle.update(options(14000));
    assert.match(f.frame.getAttribute("aria-valuetext"), /school 暂无；personal 0/);
    assert.equal(f.handle.focusState.atMs, at(1) + 14000);
    assert.equal(f.frame.getAttribute("aria-valuenow"), "1");
    assert.equal(f.cross().getAttribute("x1"), "300.00");

    f.handle.update(options(30000));
    assert.match(f.frame.getAttribute("aria-valuetext"), /school 暂无；personal 613/);
    assert.equal(f.handle.focusState.atMs, at(0) + 30000);
    assert.equal(f.frame.getAttribute("aria-valuenow"), "0");

    if (mode === "touch") f = remountFocusedChart(t, f, options(30000, "b", 75), renderMultiTokenFlowChart);
    else f.handle.update(options(30000, "b", 75));
    assert.ok(f.dock.hidden);
    assert.equal(f.frame.getAttribute("aria-valuetext"), null);
    assert.equal(f.cross().classList.contains("visible"), false);
  });
}

test("rotating onto an empty slot keeps its dated owner on refresh and clears instead of handing off to a waiting sibling", t => {
  const syncBus = createSyncCrosshairBus();
  const q = fixture(t, { syncBus, syncSourceId: "q", endMs: at(4), series: [quota("openai", [90, 80, 70, 60])] });
  const empty = { provider: "deepseek", id: "empty", label: "deepseek", points: [] };
  const make = (shift, anthId = "a") => {
    const anth = { ...flow("anthropic", [40, 41, 42, 43]), id: anthId };
    const open = { ...flow("openai", [3, 7, 9, 8]), id: "o" };
    for (const p of anth.points) p.at += shift;
    for (const p of open.points) p.at += 15001;
    return { syncBus, syncSourceId: "f", startMs: start + shift, endMs: at(4) + 15001, series: [anth, open, empty] };
  };
  const f = fixture(t, make(0), renderMultiTokenFlowChart);
  f.key("Home"); for (let i = 0; i < 4; i++) f.key("ArrowRight");
  f.key("ArrowDown");
  assert.match(f.frame.getAttribute("aria-valuetext"), /deepseek 暂无；anthropic 42/);
  f.handle.update(make(5000));
  assert.match(f.frame.getAttribute("aria-valuetext"), /deepseek 暂无；anthropic 42/);
  assert.equal(f.handle.focusState.atMs, at(2) + 5000);
  assert.equal(q.handle.focusState.atMs, at(2) + 5000);
  f.handle.update(make(5000, "a2"));
  assert.ok(f.dock.hidden && q.dock.hidden);
  assert.equal(f.frame.getAttribute("aria-valuetext"), null);
});

test("timestamped empty buckets remain their own series owner across Escape, roll and replacement", t => {
  const make = (shift = 0, schoolId = "s1", personalId = "p1") => {
    const gaps = { ...flow("school", [null, null, null]), id: schoolId };
    const other = { ...flow("personal", [7, 900, 8]), id: personalId };
    for (const p of gaps.points) p.at += shift;
    for (const p of other.points) p.at += 15000;
    return { startMs: start + shift, endMs: at(3) + 15000, series: [gaps, other] };
  };
  const f = fixture(t, make(), renderMultiTokenFlowChart);
  f.key("Home"); f.key("Escape"); f.key("Home"); f.key("ArrowRight"); f.key("ArrowRight");
  assert.equal(f.handle.focusState.provider, "school");
  assert.equal(f.handle.focusState.atMs, at(1));
  f.handle.update(make(10000, "s1", "p2"));
  assert.match(f.frame.getAttribute("aria-valuetext"), /school 暂无；personal 7/);
  assert.equal(f.handle.focusState.atMs, at(1) + 10000);
  f.handle.update(make(10000, "s2", "p2"));
  assert.ok(f.dock.hidden);
  assert.equal(f.frame.getAttribute("aria-valuetext"), null);
});

for (const mode of ["standalone", "linked", "via placeholder", "hourly"]) {
  test("flow cursor matches the target series on rotation and steps on its grid: " + mode, t => {
    const linked = mode !== "standalone", seconds = mode === "hourly" ? 3600 : 60;
    const width = seconds * 1000, endMs = start + 4 * width, chosen = start + 2 * width;
    const syncBus = linked ? createSyncCrosshairBus() : null;
    const q = linked && fixture(t, { syncBus, syncSourceId: "q", endMs, series: [quota("openai", [90, 80, 70, 60])] });
    const held = flow("anthropic", [40, 41, 42, 43], seconds);
    const fresh = flow("openai", [3, 7, null, 8], seconds);
    const opts = { syncBus, syncSourceId: "f", endMs, series: [held, fresh] };
    let f = fixture(t, opts, renderMultiTokenFlowChart);
    f.key("Home"); f.key("ArrowRight"); f.key("ArrowRight");
    for (const p of fresh.points) p.at += 15001;
    opts.startMs = start + 15001;
    opts.endMs += 15001;
    if (mode === "via placeholder") opts.series.push({ provider: "deepseek", id: "empty", points: [] });
    f.handle.update(opts);
    assert.match(f.dock.textContent, /anthropic 42.*openai 7/);
    if (mode === "via placeholder") {
      f.key("ArrowDown");
      assert.match(f.dock.textContent, /deepseek 暂无.*anthropic 42/);
      f = remountFocusedChart(t, f, opts, renderMultiTokenFlowChart);
    }
    f.key("ArrowDown");
    const picked = f.frame.getAttribute("aria-valuetext");
    assert.match(picked, /openai 暂无.*anthropic 42/);
    assert.equal(f.handle.focusState.atMs, chosen + 15001);
    if (linked) {
      assert.equal(q.handle.focusState.atMs, chosen + 15001);
      f = remountFocusedChart(t, f, opts, renderMultiTokenFlowChart);
      assert.equal(f.frame.getAttribute("aria-valuetext"), picked);
      assert.equal(q.handle.focusState.atMs, chosen + 15001);
    }
    f.key("ArrowDown");
    assert.equal(f.handle.focusState.atMs, chosen);
    if (mode === "hourly") {
      f.key("Home");
      assert.equal(f.handle.focusState.atMs, opts.startMs, "first hour is clipped to the window");
      for (let i = 0; i < 3; i++) f.key("ArrowRight");
      assert.equal(f.handle.focusState.atMs, chosen);
    }
    f.key("ArrowUp");
    f.key("ArrowLeft");
    assert.equal(f.handle.focusState.atMs, chosen);
    assert.match(f.dock.textContent, /openai 7.*anthropic 42/);
    f.key("ArrowLeft");
    assert.match(f.dock.textContent, /openai 7.*anthropic 41/);
    assert.equal(f.handle.focusState.atMs, chosen - width + 15001);
    f.key("ArrowLeft"); f.key("ArrowLeft");
    assert.equal(f.handle.focusState.atMs, opts.startMs);
    assert.match(f.dock.textContent, /openai 3/);
    f.key("Escape");
    assert.ok(f.dock.hidden && (!linked || q.dock.hidden));
  });
}

test("flow cursor on a clipped first hour ignores another series starting at the window edge", t => {
  const held = flow("anthropic", [42, 43], 3600);
  const fresh = flow("openai", [7, 8], 3600);
  for (const p of fresh.points) p.at += 40 * minute;
  const opts = { startMs: at(40), endMs: at(160), series: [held, fresh] };
  const f = fixture(t, opts, renderMultiTokenFlowChart);
  f.key("Home");
  assert.equal(f.handle.focusState.atMs, at(40));
  f.handle.update(opts);
  assert.equal(f.handle.focusState.atMs, at(40));
  assert.match(f.dock.textContent, /anthropic 42.*openai 7/);
});

for (const gap of ["none", "explicit", "missing"]) {
  test("staggered flow keeps the selected account with gap mode " + gap, t => {
    const held = { ...flow("anthropic", [41, 42, 43]), id: "b", label: "B" };
    const selected = { ...flow("anthropic", [7, 900, 8]), id: "a", label: "A" };
    const f = fixture(t, { series: [held, selected] }, renderMultiTokenFlowChart);
    f.key("Home"); f.key("ArrowRight"); f.key("ArrowUp");
    assert.match(f.dock.textContent, /A 900.*B 42/);

    for (const p of selected.points) p.at += 15001;
    if (gap === "explicit") selected.points[1].totalTokens = null;
    if (gap === "missing") selected.points.splice(1, 1);
    f.handle.update({ series: [selected, held] });
    assert.deepEqual(f.dock.all("b").map(el => el.textContent), [gap === "none" ? "900" : "暂无", "42"]);
    assert.equal(f.handle.focusState.atMs, at(1) + (gap === "missing" ? 30000 : 15001));
    assert.equal(f.markers().length, gap === "none" ? 2 : 1);
    assert.equal(f.chart.all(".line-path").length, 2);
    f.key("ArrowLeft");
    if (gap !== "missing") {
      assert.equal(f.handle.focusState.atMs, at(1));
      f.key("ArrowLeft");
    }
    assert.equal(f.handle.focusState.atMs, start + 15001);
    assert.match(f.dock.textContent, /A 7.*B 41/);
    f.key("ArrowRight");
    assert.equal(f.handle.focusState.atMs, at(1));
    f.key("ArrowRight");
    if (gap === "missing") {
      assert.equal(f.handle.focusState.atMs, at(2));
      f.key("ArrowRight");
    }
    assert.equal(f.handle.focusState.atMs, at(gap === "missing" ? 2 : 1) + 15001);
    fire(f.frame, "pointermove", { clientX: 110 + 15001 / minute * 100 });
    assert.deepEqual(f.dock.all("b").map(el => el.textContent), [gap === "none" ? "900" : "暂无", "42"]);
  });
}

test("a rolling flow never fills a missing bucket with a neighbour, even after another refresh", t => {
  const f = fixture(t, { series: [flow("openai", [7, 900, 8])] }, renderMultiTokenFlowChart);
  f.key("Home"); f.key("ArrowRight");
  const line = flow("openai", [7, null, 8]);
  for (const p of line.points) p.at += 15123;
  line.points.splice(1, 1);
  f.handle.update({ series: [line] });
  assert.match(f.dock.textContent, /openai 暂无$/);
  assert.equal(f.markers().length, 0);
  f.handle.update({ series: [flow("openai", [12, 0, 13])] });
  assert.match(f.dock.textContent, /15:01–15:02.*openai 0$/);
  f.handle.update({ series: [line] });
  f.key("ArrowLeft");
  assert.equal(f.handle.focusState.atMs, start + 15123);
  fire(f.frame, "pointermove", { clientX: 110 + 15123 / minute * 100 });
  assert.match(f.dock.textContent, /openai 暂无$/);
  f.handle.update({ series: [flow("openai", [])] });
  f.handle.update({ series: [line] });
  assert.equal(f.frame.getAttribute("aria-valuetext"), null);
});

test("an hourly flow tap keeps its instant on redraw and steps left to the preceding hour", t => {
  const f = fixture(t, { endMs: at(180), series: [flow("google", [11, 22, 33], 3600)] }, renderMultiTokenFlowChart);
  fire(f.frame, "pointerup", { pointerType: "touch", clientX: 310 });
  f.handle.update({ series: [flow("google", [11, 42, 33], 3600)] });
  assert.match(f.dock.textContent, /16:30.*google 42 · 16:00–17:00/);
  f.key("ArrowLeft");
  assert.match(f.dock.textContent, /15:00.*google 11 · 15:00–16:00/);
  f.handle.update({ endMs: at(70) });
  f.key("End");
  f.handle.update({ series: [flow("google", [11, 24, 33], 3600)] });
  assert.match(f.dock.textContent, /16:00.*google 24 · 16:00–17:00/, "the visible part of the last hour is still selected");
});

test("a rolling hour step distinguishes a pointer instant from a keyboard bucket at the same boundary", t => {
  for (const input of ["mouse", "keyboard"]) {
    const line = flow("google", [11, 22, 33], 3600);
    const f = fixture(t, { endMs: at(180), series: [line] }, renderMultiTokenFlowChart);
    f.key("Home"); f.key("ArrowRight");
    if (input === "mouse") fire(f.frame, "pointermove", { clientX: 210 });
    for (const p of line.points) p.at += 15001;
    f.handle.update({ series: [line], startMs: start + 15001, endMs: at(180) + 15001 });
    assert.equal(f.handle.focusState.atMs, input === "mouse" ? at(60) : at(60) + 15001);
    assert.equal(f.dock.one(".ts-readout-val").textContent, input === "mouse" ? "11" : "22");
  }
});

test("a retained flow reading keeps zeros distinct from holes and never borrows the preceding bucket", t => {
  const f = fixture(t, { series: [flow("openai", [4, 3, 2, 1])] }, renderMultiTokenFlowChart);
  f.key("End");
  const line = flow("openai", [4, 3, 2, 0, 5]);
  f.handle.update({ series: [line] });
  assert.match(f.dock.textContent, /15:03–15:04.*openai 0$/);
  line.points[3].partial = true;
  f.handle.update({ series: [line] });
  assert.match(f.dock.textContent, /openai 0 · 部分覆盖/);
  line.points.splice(3, 1);
  f.handle.update({ series: [line] });
  assert.match(f.dock.textContent, /15:03.*openai 暂无$/);
  assert.equal(f.markers().length, 0);
  f.key("ArrowLeft");
  assert.match(f.dock.textContent, /15:02–15:03.*openai 2$/);
});

test("a changed flow range, provider, series or expired instant cannot revive a selection", t => {
  const original = { series: [flow("openai", [4, 3, 2])], startMs: start, endMs: at(6), activeRangeKey: "1h" };
  for (const change of [
    { activeRangeKey: "6h" }, { series: [{ ...original.series[0], provider: "google" }] },
    { series: [{ ...original.series[0], id: "other" }] }, { series: [flow("openai", [4], 300)] },
    { startMs: at(1.5) }, { endMs: at(.5) },
    { endMs: at(1), series: [flow("openai", [4])] },
  ]) {
    const f = fixture(t, original, renderMultiTokenFlowChart);
    f.key("Home"); f.key("ArrowRight");
    f.handle.update(change);
    assert.equal(f.dock.hidden, true);
    f.handle.update(original);
    assert.equal(f.frame.getAttribute("aria-valuetext"), null);
    assert.equal(f.dock.textContent, "");
  }
});

test("a linked flow refresh keeps the selected instant in both directions without broadcasting a leave", t => {
  const bus = createSyncCrosshairBus(), events = [];
  bus.subscribe(e => events.push(e));
  const q = fixture(t, { syncBus: bus, syncSourceId: "q", series: [quota("openai", [91, 82, 74, 66])] });
  const f = fixture(t, { syncBus: bus, syncSourceId: "f", series: [flow("openai", [1, 2, 3, 4])] }, renderMultiTokenFlowChart);
  fire(q.frame, "pointermove", { clientX: 310 });
  f.handle.update({ series: [flow("openai", [2, 3, 4, 5])] });
  assert.match(f.dock.textContent, /openai 5/);
  assert.equal(events.length, 1);
  fire(f.frame, "pointermove", { clientX: 210 });
  f.handle.update({ series: [flow("openai", [1, 2, 6, 7])] });
  q.handle.update({ series: [quota("openai", [91, 82, 70, 66])] });
  assert.equal(events.length, 2);
  assert.match(q.dock.textContent, /openai 70%/);
  assert.match(f.dock.textContent, /openai 6/);
  f.key("Escape");
  assert.ok(f.dock.hidden && q.dock.hidden);
});

test("a rolling flow links its current bucket start, but follows an exact quota instant verbatim", t => {
  const bus = createSyncCrosshairBus(), events = [];
  bus.subscribe(e => events.push(e.atMs));
  const q = fixture(t, { syncBus: bus, syncSourceId: "q", series: [quota("openai", [90, 80, 70, 60])] });
  const opts = offset => {
    const line = flow("openai", [1, 2, 3, 4, 5]);
    for (const p of line.points) p.at += offset;
    return { syncBus: bus, syncSourceId: "f", series: [line] };
  };
  let f = fixture(t, opts(0), renderMultiTokenFlowChart);
  fire(f.frame, "pointermove", { clientX: 210 });
  f.handle.update(opts(15000));
  assert.deepEqual(events, [at(2), at(2.25)]);
  assert.equal(q.handle.focusState.atMs, at(2.25));
  assert.match(f.dock.textContent, /openai 3$/);
  f = remountFocusedChart(t, f, opts(31000), renderMultiTokenFlowChart);
  assert.equal(f.handle.focusState.atMs, at(1) + 31000);
  assert.equal(q.handle.focusState.atMs, at(1) + 31000);
  assert.match(q.dock.textContent, /openai 80%/);
  fire(q.frame, "pointermove", { clientX: 210 });
  f.handle.update(opts(15000));
  assert.equal(f.handle.focusState.atMs, at(2));
  assert.match(f.dock.textContent, /openai 2$/);
  assert.equal(events.at(-1), at(2));
});

test("a quota refresh follows the leading pool ID and drops a selection that left the window", t => {
  const a = quota("google", [61, 60, 58], { id: "a", label: "A" });
  const b = quota("google", [27, 26, 17], { id: "b", label: "B" });
  const f = fixture(t, { series: [a, b] });
  f.key("Home"); f.key("ArrowUp");
  f.handle.update({ series: [b, a] });
  assert.match(f.dock.textContent, /B 27%.*A 61%/);
  f.handle.update({ startMs: at(1) });
  assert.ok(f.dock.hidden);
  f.key("End");
  f.handle.update({ series: [] });
  assert.equal(f.frame.getAttribute("aria-valuetext"), null);
  assert.equal(f.dock.textContent, "");
});

test("a missing reading marked as a reset stops a bridge even between two equal values", t => {
  for (const after of [20, 91]) {
    const q = quota("anthropic", [21, 20, null, after, 18]);
    q.points[2].isReset = true;
    const f = fixture(t, { series: [q] });
    assert.equal(f.chart.all(".ts-bridge-path").length, 0);
    assert.equal(f.chart.one(".line-path").getAttribute("d").match(/M/g).length, 2);
    f.handle.setExternalHover(at(2));
    assert.equal(f.markers().length, 0);
    assert.match(f.dock.textContent, /暂无.*重置/);
  }
});

test("the final step and readout stop at the same reset deadline", t => {
  const q = quota("google", [67, 65]);
  q.points[1].resetAt = at(3);
  const f = fixture(t, { series: [q] });
  assert.match(f.chart.one(".line-path").getAttribute("d"), /H450\.00$/);
  f.handle.setExternalHover(at(3) - 1);
  assert.match(f.dock.textContent, /65%/);
  f.handle.setExternalHover(at(3));
  assert.match(f.dock.textContent, /已重置/);
  assert.equal(f.markers().length, 0);
});

test("reset markers use their series colour and keep simultaneous owners", t => {
  const a = quota("openai", [12, 90, 80, 68], { color: "#338ced" });
  const b = quota("google", [5, 0, 80, 65], { color: "#00a888" });
  a.points[1].isReset = a.points[2].isReset = b.points[2].isReset = true;
  const f = fixture(t, { series: [a,b] });
  const marks = f.chart.all(".quota-reset-marker");
  assert.equal(marks.length, 2);
  assert.equal(marks[0].one("line").style.stroke, "#338ced");
  assert.match(marks[1].getAttribute("aria-label"), /openai.*google/);
  f.handle.setExternalHover(at(2));
  assert.match(f.frame.getAttribute("aria-valuetext"), /openai 80% · 重置.*google 80% · 重置/);
});

function remountFocusedChart(t, f, options, renderer) {
  const saved = f.handle.focusState;
  f.handle.destroy();
  const next = fixture(t, options, renderer);
  next.frame.focus = () => fire(next.frame, "focus");
  next.handle.restoreFocus(saved);
  return next;
}

test("restored chart focus follows a series by identity and only broadcasts the retained instant", t => {
  const bus = createSyncCrosshairBus(), events = [];
  bus.subscribe(e => events.push(e.atMs));
  const a = quota("google", [61, 60, 58], { id: "a", label: "A" });
  const b = quota("google", [27, 26, 17], { id: "b", label: "B" });
  const opts = { syncBus: bus, series: [a, b] };
  const f = fixture(t, opts);
  fire(f.frame, "focus");
  f.key("Home");
  f.key("ArrowUp");
  events.length = 0;
  const next = remountFocusedChart(t, f, { ...opts, series: [{ ...b, points: [{ at: start, remainingPercent: 0 }] }, a] });
  assert.match(next.frame.getAttribute("aria-valuetext"), /15:00.*B 0%.*A 61%/);
  assert.ok(next.dock.one(".ts-chart-readout").classList.contains("ts-pool-selected"));
  assert.deepEqual(events.filter(time => time !== null), [start]);
  next.key("ArrowRight");
  assert.match(next.frame.getAttribute("aria-valuetext"), /15:01.*B 0%.*A 60%/);
  fire(next.frame, "blur");
  assert.equal(events.at(-1), null);
  assert.ok(next.dock.hidden);
});

test("a remounted hover keeps the leading pool and source without focusing or following another account", t => {
  const bus = createSyncCrosshairBus(), events = [];
  bus.subscribe(event => events.push(event));
  const a = quota("google", [61, 60], { id: "a", label: "A" });
  const b = quota("google", [27, 26], { id: "b", label: "B" });
  const opts = { syncBus: bus, syncSourceId: "q", series: [a, b] };
  const f = fixture(t, opts);
  fire(f.frame, "pointermove", { clientX: 110 });
  const saved = f.handle.focusState;
  f.handle.destroy();
  const next = fixture(t, { ...opts, series: [b, quota("google", [61, 0], { id: "a", label: "A" })] });
  next.frame.focus = () => assert.fail("hover took keyboard focus");
  next.handle.restoreFocus(saved, { focus: false });
  assert.match(next.frame.getAttribute("aria-valuetext"), /15:01.*A 0%.*B 26%/);
  assert.deepEqual(events.at(-1), { sourceId: "q", atMs: at(1) });
  next.handle.destroy();
  const changed = fixture(t, { ...opts, series: [b] });
  changed.handle.restoreFocus(saved, { focus: false });
  assert.ok(changed.dock.hidden);
  assert.deepEqual(events.at(-1), { sourceId: "q", atMs: null });
});

test("restoring a dismissed flow keeps it closed until the next interaction", t => {
  const bus = createSyncCrosshairBus(), events = [];
  bus.subscribe(e => events.push(e.atMs));
  const opts = { syncBus: bus, series: [flow("openai", [1, 2, 3])] };
  const f = fixture(t, opts, renderMultiTokenFlowChart);
  fire(f.frame, "focus");
  f.key("Escape");
  events.length = 0;
  const next = remountFocusedChart(t, f, opts, renderMultiTokenFlowChart);
  assert.deepEqual(events, []);
  assert.equal(next.frame.getAttribute("aria-valuetext"), null);
  assert.ok(next.dock.hidden);
  next.key("Home");
  assert.match(next.frame.getAttribute("aria-valuetext"), /15:00.*openai 1/);
  next.key("Escape");
  assert.deepEqual(events, [start, null]);
  fire(next.frame, "blur");
  fire(next.frame, "focus");
  assert.match(next.frame.getAttribute("aria-valuetext"), /15:02.*openai 3/);
});

test("focus restoration drops a selection outside its pool, filter, range or time window", t => {
  const series = [quota("google", [50, 40])];
  for (const change of [{ series: [quota("google", [91], { id: "different" })] },
    { activeFilterKey: "google" }, { activeRangeKey: "7d" }, { startMs: at(1) }]) {
    const f = fixture(t, { series });
    f.key("Home");
    const next = remountFocusedChart(t, f, { series, ...change });
    assert.equal(next.frame.getAttribute("aria-valuetext"), null);
    assert.ok(next.dock.hidden);
  }
});

test("staggered buckets arriving in a leading empty slot reclaim the grid, snapping and ownership", t => {
  const endMs = at(60);
  const mk = (provider, id, off, baseVal) => ({
    id, provider, label: provider, bucketSeconds: 60, granularity: "line",
    points: Array.from({ length: 60 }, (_, i) => ({ at: start + i * minute + off, totalTokens: baseVal + i })),
  });
  const emptyDs = { id: "ds#1", provider: "deepseek", label: "DeepSeek", bucketSeconds: 60, granularity: "line", points: [] };
  const f = fixture(t, { startMs: start, endMs, series: [mk("openai", "oa#1", 0, 100), emptyDs] }, renderMultiTokenFlowChart);
  fire(f.frame, "focus");
  f.key("ArrowDown"); // lead = DeepSeek (empty), owner = OpenAI
  assert.equal(f.handle.focusState.lead.id, "ds#1");
  assert.equal(f.handle.focusState.id, "oa#1");

  f.handle.update({ startMs: start, endMs, series: [mk("openai", "oa#1", 0, 100), mk("deepseek", "ds#1", -20007, 700)] });
  f.key("End");
  assert.equal(f.handle.focusState.id, "ds#1");
  assert.equal(f.handle.focusState.atMs, start + 59 * minute);
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:59；deepseek 759；openai 159/);

  f.key("Home");
  assert.equal(f.handle.focusState.id, "ds#1");
  assert.equal(f.handle.focusState.atMs, start);
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:00；deepseek 暂无；openai 100/);

  fire(f.frame, "click", { clientX: 10 + f.frame.clientWidth * 24.66 / 60 });
  assert.equal(f.handle.focusState.id, "ds#1");
  assert.equal(f.handle.focusState.atMs, start + 25 * minute - 20007);
  assert.equal(f.cross().getAttribute("x1"), "370.00");
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:24；deepseek 725；openai 124/);

  f.handle.update({ startMs: start, endMs, series: [mk("openai", "oa#1", 0, 100), mk("deepseek", "ds#2", -20007, 900)] });
  assert.equal(f.handle.focusState.atMs, null);
  assert.equal(f.frame.getAttribute("aria-valuetext"), null);
  assert.ok(f.dock.hidden);
});

test("dated leading series missing the last bucket keeps ownership across a staggered catch-up refresh", t => {
  const endMs = at(60);
  const mk = (provider, id, off, count, baseVal) => ({
    id, provider, label: provider, bucketSeconds: 60, granularity: "line",
    points: Array.from({ length: count }, (_, i) => ({ at: start + i * minute + off, totalTokens: baseVal + i })),
  });
  const f = fixture(t, { startMs: start, endMs, series: [mk("openai", "oa#1", 0, 60, 100), mk("anthropic", "an#1", 0, 59, 300)] },
    renderMultiTokenFlowChart);
  f.key("ArrowUp"); // closed -> lead = Anthropic (59 buckets); must stay owned by Anthropic
  assert.equal(f.handle.focusState.lead.id, "an#1");
  assert.equal(f.handle.focusState.id, "an#1");

  f.handle.update({
    startMs: start + 14000, endMs: endMs + 14000,
    series: [mk("openai", "oa#1", 0, 60, 100), mk("anthropic", "an#1", 14000, 60, 300)],
  });
  assert.equal(f.handle.focusState.id, "an#1");
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:59；anthropic 359；openai 159/);

  f.key("Home");
  assert.equal(f.handle.focusState.atMs, start + 14000);
  assert.equal(f.cross().getAttribute("x1"), "0.00");
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:00；anthropic 300；openai 暂无/);

  fire(f.frame, "click", { clientX: 10 + f.frame.clientWidth * 24 / 60 });
  assert.equal(f.handle.focusState.id, "an#1");
  assert.equal(f.handle.focusState.atMs, start + 24 * minute + 14000);
  assert.equal(f.cross().getAttribute("x1"), "360.00");
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:24；anthropic 324；openai 124/);

  f.handle.update({
    startMs: start + 14000, endMs: endMs + 14000,
    series: [mk("openai", "oa#1", 0, 60, 100), mk("anthropic", "an#2", 14000, 60, 800)],
  });
  assert.equal(f.handle.focusState.atMs, null);
  assert.equal(f.frame.getAttribute("aria-valuetext"), null);
  assert.ok(f.dock.hidden);
});

test("aligned dated leading series with a single missing bucket closes when its account switches", t => {
  const endMs = at(60);
  const mk = (provider, id, skip, val24) => ({
    id, provider, label: provider, bucketSeconds: 60, granularity: "line",
    points: Array.from({ length: 60 }, (_, i) => i === skip ? null : ({
      at: start + i * minute, totalTokens: i === 24 ? val24 : 10 + i,
    })).filter(Boolean),
  });
  const f = fixture(t, { startMs: start, endMs, series: [mk("school", "s#1", 24, 0), mk("personal", "p#1", -1, 500)] },
    renderMultiTokenFlowChart);
  fire(f.frame, "click", { clientX: 10 + f.frame.clientWidth * 24 / 60 });
  assert.equal(f.handle.focusState.lead.id, "s#1");
  assert.equal(f.handle.focusState.id, "s#1");
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:24；school 暂无；personal 500/);

  f.handle.update({ startMs: start, endMs, series: [mk("school", "s#2", -1, 75), mk("personal", "p#1", -1, 500)] });
  assert.equal(f.handle.focusState.atMs, null);
  assert.equal(f.frame.getAttribute("aria-valuetext"), null);
  assert.ok(f.dock.hidden);
});

test("steady-state pointer moves do not redundantly rewrite unchanged aria-valuemax", t => {
  const f = fixture(t, { startMs: start, endMs: at(6), series: [flow("school", [1, 2, 3, 4, 5, 6]), flow("personal", [6, 5, 4, 3, 2, 1])] },
    renderMultiTokenFlowChart);
  fire(f.frame, "pointermove", { pointerType: "mouse", clientX: 110 });
  let maxWrites = 0;
  const origSet = f.frame.setAttribute.bind(f.frame);
  f.frame.setAttribute = (name, value) => {
    if (name === "aria-valuemax") maxWrites++;
    return origSet(name, value);
  };
  for (let i = 1; i <= 5; i++) fire(f.frame, "pointermove", { pointerType: "mouse", clientX: 10 + i * 100 });
  assert.equal(maxWrites, 0);
});

test("aligned leading series missing first or last bucket does not pull sibling pointer clicks across minutes", t => {
  const endMs = at(60);
  const mk = (provider, id, fromIdx, toIdx, baseVal) => ({
    id, provider, label: provider, bucketSeconds: 60, granularity: "line",
    points: Array.from({ length: toIdx - fromIdx }, (_, k) => {
      const i = fromIdx + k;
      return { at: start + i * minute, totalTokens: baseVal + i };
    }),
  });

  // Missing first bucket (15:01..15:59 vs 15:00..15:59): clicking inside [15:00:00, 15:00:29] must read 15:00, not jump to 15:01.
  {
    const f = fixture(t, { startMs: start, endMs, series: [mk("anthropic", "an#1", 1, 60, 300), mk("openai", "oa#1", 0, 60, 100)] },
      renderMultiTokenFlowChart);
    fire(f.frame, "click", { clientX: 10 });
    assert.equal(f.handle.focusState.atMs, start);
    assert.equal(f.handle.focusState.id, "an#1");
    assert.equal(f.cross().getAttribute("x1"), "0.00");
    assert.match(f.frame.getAttribute("aria-valuetext"), /15:00；anthropic 暂无；openai 100/);

    fire(f.frame, "click", { clientX: 10 + f.frame.clientWidth * 15 / 3600 });
    assert.equal(f.handle.focusState.id, "an#1");
    assert.match(f.frame.getAttribute("aria-valuetext"), /15:00；anthropic 暂无；openai 100/);

    f.handle.update({ startMs: start, endMs, series: [mk("anthropic", "an#2", 0, 60, 800), mk("openai", "oa#1", 0, 60, 100)] });
    assert.equal(f.handle.focusState.atMs, null);
    assert.ok(f.dock.hidden);
  }

  // Missing last bucket (15:00..15:58 vs 15:00..15:59): clicking 15:59:00 must match End and not jump back 60s to 15:58.
  {
    const f = fixture(t, { startMs: start, endMs, series: [mk("anthropic", "an#1", 0, 59, 300), mk("openai", "oa#1", 0, 60, 100)] },
      renderMultiTokenFlowChart);
    fire(f.frame, "click", { clientX: 10 + f.frame.clientWidth * 59 / 60 });
    assert.equal(f.handle.focusState.atMs, start + 59 * minute);
    assert.equal(f.handle.focusState.id, "an#1");
    assert.equal(f.cross().getAttribute("x1"), "885.00");
    assert.match(f.frame.getAttribute("aria-valuetext"), /15:59；anthropic 暂无；openai 159/);
    const clickedText = f.frame.getAttribute("aria-valuetext");

    f.key("End");
    assert.equal(f.frame.getAttribute("aria-valuetext"), clickedText);
    assert.equal(f.cross().getAttribute("x1"), "885.00");
  }
});

test("zero-bucket single point and aligned all-null leading points do not pull sibling clicks across buckets", t => {
  const endMs = at(60);
  const fullSibling = {
    id: "oa#1", provider: "openai", label: "openai", bucketSeconds: 60, granularity: "line",
    points: Array.from({ length: 60 }, (_, i) => ({ at: start + i * minute, totalTokens: 100 + i })),
  };

  // Single 0-bucket point at 15:00:00 must not pull 15:30:00 click back 30 minutes (with or without a sibling).
  {
    const zeroBucket = {
      id: "an#1", provider: "anthropic", label: "anthropic", bucketSeconds: 0, granularity: "line",
      points: [{ at: start, totalTokens: 300 }],
    };
    const f = fixture(t, { startMs: start, endMs, series: [zeroBucket, fullSibling] }, renderMultiTokenFlowChart);
    fire(f.frame, "click", { clientX: 10 + f.frame.clientWidth * 30 / 60 });
    assert.equal(f.handle.focusState.atMs, start + 30 * minute);
    assert.equal(f.handle.focusState.id, "an#1");
    assert.match(f.frame.getAttribute("aria-valuetext"), /15:30；anthropic 暂无；openai 130/);

    const solo = fixture(t, { startMs: start, endMs, series: [zeroBucket] }, renderMultiTokenFlowChart);
    fire(solo.frame, "click", { clientX: 10 + solo.frame.clientWidth * 30 / 60 });
    assert.equal(solo.handle.focusState.atMs, start + 30 * minute);
    assert.match(solo.frame.getAttribute("aria-valuetext"), /15:30；anthropic 暂无/);
  }

  // Two aligned all-null points at 15:00 and 15:01 must not pull a 15:02:00 click back 60s to 15:01.
  {
    const twoNulls = {
      id: "ds#1", provider: "deepseek", label: "deepseek", bucketSeconds: 60, granularity: "line",
      points: [{ at: start, totalTokens: null }, { at: start + minute, totalTokens: null }],
    };
    const f = fixture(t, { startMs: start, endMs, series: [twoNulls, fullSibling] }, renderMultiTokenFlowChart);
    fire(f.frame, "click", { clientX: 10 + f.frame.clientWidth * 2 / 60 });
    assert.equal(f.handle.focusState.atMs, start + 2 * minute);
    assert.equal(f.handle.focusState.id, "ds#1");
    assert.match(f.frame.getAttribute("aria-valuetext"), /15:02；deepseek 暂无；openai 102/);
  }
});

test("leading flow series lagging 6 minutes behind a staggered sibling still reaches the latest bucket on Tab, End and ArrowRight", t => {
  const endMs = at(60);
  const mk = (provider, id, asOf, count, baseVal) => ({
    id, provider, label: provider, bucketSeconds: 60, granularity: "line",
    points: Array.from({ length: count }, (_, i) => ({ at: asOf - (count - i) * minute, totalTokens: baseVal + i })),
  });
  const series = [
    mk("openai", "oa#1", endMs - 6 * minute - 15000, 60, 100),
    mk("anthropic", "an#1", endMs, 60, 300),
    mk("google", "gg#1", endMs, 60, 500),
  ];
  const f = fixture(t, { startMs: start, endMs, series }, renderMultiTokenFlowChart);

  fire(f.frame, "focus");
  assert.equal(f.handle.focusState.atMs, at(59));
  assert.equal(f.cross().getAttribute("x1"), "885.00");
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:59；openai 暂无；anthropic 359；google 559/);

  f.key("Escape");
  fire(f.frame, "click", { clientX: 10 + f.frame.clientWidth * 0.99 });
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:59；openai 暂无；anthropic 359；google 559/);

  f.key("ArrowRight");
  assert.equal(f.handle.focusState.atMs, at(59));
  assert.equal(f.cross().getAttribute("x1"), "885.00");
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:59；openai 暂无；anthropic 359；google 559/);

  f.key("End");
  assert.equal(f.handle.focusState.atMs, at(59));
  assert.equal(f.cross().getAttribute("x1"), "885.00");
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:59；openai 暂无；anthropic 359；google 559/);

  f.key("ArrowLeft");
  assert.equal(f.handle.focusState.atMs, at(58));
  f.key("ArrowRight"); f.key("ArrowRight");
  assert.equal(f.handle.focusState.atMs, at(59));
  assert.equal(f.cross().getAttribute("x1"), "885.00");
});

test("staggered 1-minute flow keeps exact cursor and readout on sibling ticks across same-data updates without stepping left", t => {
  // 40s stagger: stepping right from Home onto Google's +40s tick must not jump +20s to OpenAI's next minute on same-data update.
  {
    const oa = flow("openai", [100, 101, 102]);
    const gg = flow("google", [300, 301, 302]);
    for (const p of gg.points) p.at += 40000;
    const opts = { startMs: start, endMs: at(3) + 40000, series: [oa, gg] };
    const f = fixture(t, opts, renderMultiTokenFlowChart);
    f.key("Home"); f.key("ArrowRight");
    assert.equal(f.handle.focusState.atMs, at(0) + 40000);
    const beforeX = f.cross().getAttribute("x1"), beforeText = f.frame.getAttribute("aria-valuetext");
    assert.match(beforeText, /15:00；openai 100；google 300/);
    f.handle.update(opts);
    assert.equal(f.handle.focusState.atMs, at(0) + 40000);
    assert.equal(f.cross().getAttribute("x1"), beforeX);
    assert.equal(f.frame.getAttribute("aria-valuetext"), beforeText);
    f.key("ArrowRight");
    assert.equal(f.handle.focusState.atMs, at(1));
  }

  // 15s and 6m15s lag: End on the newer sibling's last bucket must stay put across same-data update and not step left on ArrowRight.
  for (const [lagMs, expectedText] of [
    [15000, /15:02；openai 102；google 302/],
    [6 * minute + 15000, /15:08；openai 暂无；google 302/],
  ]) {
    const oa = flow("openai", [100, 101, 102]);
    const gg = flow("google", [300, 301, 302]);
    for (const p of gg.points) p.at += lagMs;
    const opts = { startMs: start, endMs: at(3) + lagMs, series: [oa, gg] };
    const f = fixture(t, opts, renderMultiTokenFlowChart);
    f.key("End");
    assert.equal(f.handle.focusState.atMs, at(2) + lagMs);
    const beforeX = f.cross().getAttribute("x1"), beforeText = f.frame.getAttribute("aria-valuetext");
    assert.match(beforeText, expectedText);
    f.handle.update(opts);
    assert.equal(f.handle.focusState.atMs, at(2) + lagMs);
    assert.equal(f.cross().getAttribute("x1"), beforeX);
    assert.equal(f.frame.getAttribute("aria-valuetext"), beforeText);
    f.key("ArrowRight");
    assert.equal(f.handle.focusState.atMs, at(2) + lagMs);
    assert.equal(f.cross().getAttribute("x1"), beforeX);
  }
});

test("staggered sibling ArrowRight tracks catch-up +1ms drift without flipping back or stalling", t => {
  const mk = (provider, id, asOf, base) => ({
    id, provider, label: provider, bucketSeconds: 60, granularity: "line",
    points: Array.from({ length: 60 }, (_, i) => {
      const time = asOf - (60 - i) * minute;
      return { at: time, totalTokens: base + Math.round((time - start) / minute) };
    }),
  });
  const endMs = at(60);
  const f = fixture(t, {
    startMs: start, endMs,
    series: [mk("openai", "oa#1", endMs - 70000, 100), mk("anthropic", "an#1", endMs, 300)],
  }, renderMultiTokenFlowChart);

  f.key("Home");
  f.key("ArrowRight");
  f.key("ArrowRight");
  assert.equal(f.handle.focusState.id, "oa#1");
  assert.equal(f.handle.focusState.atMs, at(1));
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:01；openai 101；anthropic 301/);

  // Catch-up +1ms: both lines align at +1ms; cursor must follow the bucket instead of flipping back to 15:00.
  f.handle.update({
    startMs: start + 1, endMs: endMs + 1,
    series: [mk("openai", "oa#1", endMs + 1, 100), mk("anthropic", "an#1", endMs + 1, 300)],
  });
  assert.equal(f.handle.focusState.id, "oa#1");
  assert.equal(f.handle.focusState.atMs, at(1) + 1);
  assert.equal(f.frame.getAttribute("aria-valuenow"), "1");
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:01–15:02；openai 101；anthropic 301/);

  // Next ArrowRight must advance one full bucket instead of stalling on the same x coordinate.
  f.key("ArrowRight");
  assert.equal(f.handle.focusState.atMs, at(2) + 1);
  assert.equal(f.cross().getAttribute("x1"), "30.00");
  assert.match(f.frame.getAttribute("aria-valuetext"), /15:02–15:03；openai 102；anthropic 302/);

  // Supplier login change alone must not close or pull onto a staggered owner; owner login change must close.
  const g = fixture(t, {
    startMs: start, endMs,
    series: [mk("openai", "oa#1", endMs - 70000, 100), mk("anthropic", "an#1", endMs, 300)],
  }, renderMultiTokenFlowChart);
  g.key("Home"); g.key("ArrowRight"); g.key("ArrowRight");
  assert.equal(g.handle.focusState.atMs, at(1));
  g.handle.update({
    startMs: start, endMs,
    series: [mk("openai", "oa#1", endMs - 70000, 100), mk("anthropic", "an#2", endMs, 800)],
  });
  assert.equal(g.handle.focusState.atMs, at(1));
  assert.match(g.frame.getAttribute("aria-valuetext"), /15:01；openai 101；anthropic 801/);
  // Once all series catch up and align (seed 23938 pattern), owner resumes tracking the bucket across polling drift.
  g.handle.update({
    startMs: start + 14000, endMs: endMs + 14000,
    series: [mk("openai", "oa#1", endMs + 14000, 100), mk("anthropic", "an#2", endMs + 14000, 800)],
  });
  assert.equal(g.handle.focusState.atMs, at(1) + 14000);
  assert.match(g.frame.getAttribute("aria-valuetext"), /15:01–15:02；openai 101；anthropic 801/);
  g.handle.update({
    startMs: start + 14000, endMs: endMs + 14000,
    series: [mk("openai", "oa#2", endMs + 14000, 200), mk("anthropic", "an#2", endMs + 14000, 800)],
  });
  assert.equal(g.handle.focusState.atMs, null);
  assert.ok(g.dock.hidden);
});

test("lagging End on sibling bucket follows catch-up polling drift across remount without flipping back or jumping two buckets", t => {
  const mk = (provider, id, asOf, base) => ({
    id, provider, label: provider, bucketSeconds: 60, granularity: "line",
    points: Array.from({ length: 60 }, (_, i) => {
      const time = asOf - (60 - i) * minute;
      return { at: time, totalTokens: base + Math.round((time - start) / minute) };
    }),
  });
  const endMs = at(60);

  // seed 21730 pattern: lagging 70s -> End -> remount -> catch-up +60s -> polling drift +61.5s -> ArrowLeft.
  {
    const initial = {
      startMs: start, endMs,
      series: [mk("openai", "oa#1", endMs - 70000, 100), mk("anthropic", "an#1", endMs, 300), mk("google", "gg#1", endMs, 500)],
    };
    let f = fixture(t, initial, renderMultiTokenFlowChart);
    f.key("End");
    assert.equal(f.handle.focusState.id, "oa#1");
    assert.equal(f.handle.focusState.atMs, at(59));
    assert.match(f.frame.getAttribute("aria-valuetext"), /15:59；openai 暂无；anthropic 359；google 559/);

    f = remountFocusedChart(t, f, initial, renderMultiTokenFlowChart);
    assert.equal(f.handle.focusState.id, "oa#1");
    assert.equal(f.handle.focusState.atMs, at(59));

    f.handle.update({
      startMs: at(1), endMs: at(61),
      series: [mk("openai", "oa#1", at(61), 100), mk("anthropic", "an#1", at(61), 300), mk("google", "gg#1", at(61), 500)],
    });
    assert.equal(f.handle.focusState.atMs, at(59));
    assert.match(f.frame.getAttribute("aria-valuetext"), /15:59–16:00；openai 159；anthropic 359；google 559/);

    f.handle.update({
      startMs: at(2) + 1500, endMs: at(62) + 1500,
      series: [
        mk("openai", "oa#1", at(62) + 1500, 100),
        mk("anthropic", "an#1", at(62) + 1500, 300),
        mk("google", "gg#1", at(62) + 1500, 500),
      ],
    });
    assert.equal(f.handle.focusState.atMs, at(59) + 1500);
    assert.match(f.frame.getAttribute("aria-valuetext"), /15:59–16:00；openai 159；anthropic 359；google 559/);

    f.key("ArrowLeft");
    assert.equal(f.handle.focusState.atMs, at(58) + 1500);
    assert.match(f.frame.getAttribute("aria-valuetext"), /15:58–15:59；openai 158；anthropic 358；google 558/);
  }

  // seed 14024 pattern: lagging 3s -> End -> direct catch-up +15001ms -> ArrowLeft steps back one bucket.
  {
    const f = fixture(t, {
      startMs: start, endMs,
      series: [mk("openai", "oa#1", endMs - 3000, 100), mk("anthropic", "an#1", endMs, 300)],
    }, renderMultiTokenFlowChart);
    f.key("End");
    assert.equal(f.handle.focusState.atMs, at(59));
    assert.match(f.frame.getAttribute("aria-valuetext"), /15:59；openai 159；anthropic 359/);

    f.handle.update({
      startMs: start + 15001, endMs: endMs + 15001,
      series: [mk("openai", "oa#1", endMs + 15001, 100), mk("anthropic", "an#1", endMs + 15001, 300)],
    });
    assert.equal(f.handle.focusState.atMs, at(59) + 15001);
    assert.match(f.frame.getAttribute("aria-valuetext"), /15:59–16:00；openai 159；anthropic 359/);

    f.key("ArrowLeft");
    assert.equal(f.handle.focusState.atMs, at(58) + 15001);
    assert.match(f.frame.getAttribute("aria-valuetext"), /15:58–15:59；openai 158；anthropic 358/);
  }
});

test("provider flow readouts and breakdown notes use Chinese 万/亿 matching their axis while overview keeps M/K", t => {
  for (const [chartId, provider] of [["v3-an-flow", "anthropic"], ["v3-gg-flow", "google"], ["deepseek", "deepseek"]]) {
    const f = fixture(t, {
      chartId, endMs: at(3),
      series: [{
        provider, label: provider, bucketSeconds: 60, granularity: "line",
        points: [
          { at: at(0), totalTokens: 320_000, inputTokens: 120_000, cachedTokens: 180_000, outputTokens: 20_000 },
          { at: at(1), totalTokens: 125_000_000, inputTokens: 100_000_000, cachedTokens: 20_000_000, outputTokens: 5_000_000 },
          { at: at(2), totalTokens: 5_432 },
        ],
      }],
    }, renderMultiTokenFlowChart);
    f.key("Home");
    assert.equal(f.dock.one("b").textContent, "32.0 万");
    assert.match(f.dock.textContent, /输入 12\.0 万 · 缓存读 18\.0 万 · 输出 2\.0 万/);
    assert.doesNotMatch(f.dock.textContent, /[0-9][MK]\b/);
    f.key("ArrowRight");
    assert.equal(f.dock.one("b").textContent, "1.25 亿");
    assert.match(f.dock.textContent, /输入 1\.00 亿 · 缓存读 2,000\.0 万 · 输出 500\.0 万/);
    f.key("ArrowRight");
    assert.equal(f.dock.one("b").textContent, "5,432");
  }
  // Mixed granularity on a provider chart uses 万/分 and 整时 万 as well.
  const mixed = fixture(t, {
    chartId: "v3-gg-flow", endMs: at(120),
    series: [flow("google", [0, 310_000]), flow("google", [18_600_000, 0], 3600)],
  }, renderMultiTokenFlowChart);
  mixed.handle.setExternalHover(at(1));
  assert.deepEqual(mixed.dock.all("b").map(el => el.textContent), ["31.0 万", "31.0 万/分（整时 1,860.0 万）"]);
  // Overview flow keeps its existing M/K axis and hover units untouched (Decision 6).
  const ov = fixture(t, {
    chartId: "v3-ov-flow", endMs: at(2),
    series: [{ provider: "openai", label: "OpenAI", bucketSeconds: 60, points: [{ at: at(0), totalTokens: 320_000, inputTokens: 120_000 }] }],
  }, renderMultiTokenFlowChart);
  ov.key("Home");
  assert.equal(ov.dock.one("b").textContent, "0.32M");
  assert.match(ov.dock.textContent, /输入 0\.12M/);
});

test("shared chart aria-label advertises PageUp/PageDown and PageUp/PageDown after Escape match OpenAI", t => {
  const pts = Array.from({ length: 25 }, (_, i) => i + 1);
  for (const [isQuota, fn, series] of [
    [true, renderMultiQuotaChart, [quota("openai", pts)]],
    [false, renderMultiTokenFlowChart, [flow("openai", pts)]],
  ]) {
    const f = fixture(t, { series, endMs: at(25) }, fn);
    const label = f.frame.getAttribute("aria-label");
    assert.match(label, /PageUp\/PageDown/);
    assert.match(label, /Esc/);
    // Escape clears cursor; subsequent PageUp steps back 10 from end, PageDown lands on end.
    f.key("End");
    f.key("Escape");
    assert.equal(f.handle.focusState.atMs, null);
    f.key("PageUp");
    assert.equal(f.handle.focusState.atMs, at(14), (isQuota ? "quota" : "flow") + " PageUp after Escape");
    f.key("Escape");
    f.key("PageDown");
    assert.equal(f.handle.focusState.atMs, at(24), (isQuota ? "quota" : "flow") + " PageDown after Escape");
  }
});

test("clippedFirst prevents a sibling starting at the window edge from pulling a clipped first-hour Home selection", t => {
  const held = { ...flow("anthropic", [42, 43], 3600), id: "an#1" };
  const fresh = { ...flow("openai", [7, 8], 3600), id: "oa#1" };
  for (const p of fresh.points) p.at += 40 * minute;
  const opts = { startMs: at(40), endMs: at(160), series: [held, fresh] };
  const f = fixture(t, opts, renderMultiTokenFlowChart);
  f.key("Home");
  assert.equal(f.handle.focusState.atMs, at(40));
  assert.equal(f.handle.focusState.flowAnchor, null, "clipped first hour must not attach a sibling flowAnchor");
  // Sibling shifts +10m inside the same window: Home on the clipped first hour must stay at at(40), never jump to at(50).
  const shifted = { ...flow("openai", [7, 8], 3600), id: "oa#1" };
  for (const p of shifted.points) p.at += 50 * minute;
  f.handle.update({ startMs: at(40), endMs: at(160), series: [held, shifted] });
  assert.equal(f.handle.focusState.atMs, at(40));
  assert.equal(f.handle.focusState.flowAnchor, null);
});

test("ArrowUp and ArrowDown drop a staggered sibling supplier anchor so subsequent updates track the new active series", t => {
  for (const key of ["ArrowUp", "ArrowDown"]) {
    const mk = (provider, id, shiftMs, base) => ({
      id, provider, label: provider, bucketSeconds: 60, granularity: "line",
      points: [0, 1, 2].map(i => ({ at: at(i) + shiftMs, totalTokens: base + i })),
    });
    const initial = {
      startMs: at(0) - 20000, endMs: at(3) + 20000,
      series: [mk("openai", "oa#1", -20000, 100), mk("anthropic", "an#1", 0, 200), mk("google", "gg#1", 10000, 300)],
    };
    const f = fixture(t, initial, renderMultiTokenFlowChart);
    // Step onto Anthropic's staggered tick at(1) while OpenAI leads -> flowAnchor points at supplier an#1.
    f.key("Home");
    f.key("ArrowRight");
    f.key("ArrowRight");
    f.key("ArrowRight");
    f.key("ArrowRight");
    assert.equal(f.handle.focusState.atMs, at(1));
    assert.equal(f.handle.focusState.flowAnchor?.provider, "anthropic");
    // Rotate to another series (ArrowUp -> an#1, ArrowDown -> gg#1), then rotate to gg#1 if needed.
    f.key(key);
    if (f.handle.focusState.provider !== "google") f.key(key);
    assert.equal(f.handle.focusState.provider, "google");
    assert.equal(f.handle.focusState.atMs, at(1) + 10000);
    assert.equal(f.handle.focusState.flowAnchor?.provider, undefined, `${key} must strip old supplier identity from flowAnchor`);
    // Now Anthropic shifts +15s while Google stays at +10s: cursor must stay anchored to Google (+10s), not jump to Anthropic (+15s).
    f.handle.update({
      startMs: at(0) - 20000, endMs: at(3) + 25000,
      series: [mk("openai", "oa#1", -20000, 100), mk("anthropic", "an#1", 15000, 200), mk("google", "gg#1", 10000, 300)],
    });
    assert.equal(f.handle.focusState.atMs, at(1) + 10000, `${key} must follow new active series Google, not stale supplier Anthropic`);
  }
});

test("the bucket that was still running when it was read is hollow, and no solid curve leads down to it", t => {
  const line = (values, last = {}) => {
    const item = flow("openai", values);
    item.points = item.points.map((p, i, all) => ({ ...p, to: p.at + minute, ...(p.totalTokens === null ? { isGap: true } : {}), ...(i === all.length - 1 ? last : {}) }));
    return item;
  };
  const now = at(4) + 20000;
  const f = fixture(t, { startMs: start, endMs: now, series: [line([100, 300, 200, 250, 10], { to: now })] }, renderMultiTokenFlowChart);
  const ends = () => Number(f.chart.one(".line-path").getAttribute("d").trim().split(/[ ,]/).at(-2));
  const x = n => 760 * (at(n) - start) / (now - start);
  const open = () => f.chart.all(".history-running");
  const width = Number(f.chart.one("svg").getAttribute("viewBox").split(" ")[2]);
  assert.ok(Math.abs(ends() - x(3) * width / 760) < .02, "the solid curve ends with the last whole bucket");
  assert.equal(open().length, 1);
  assert.equal(open()[0].all("path").length, 1);
  assert.equal(open()[0].one("path").style.strokeDasharray, "3 4", "dashed on the overview too");
  assert.equal(open()[0].all("circle").length, 2);
  f.key("End");
  assert.match(f.dock.textContent, /15:04–15:05/);
  assert.match(f.dock.textContent, /10 · 还没过完/);
  f.key("ArrowLeft");
  assert.doesNotMatch(f.dock.textContent, /还没过完/);
  // Kept while the axis goes on: its last point was read before its minute was over, and stays unfinished.
  f.handle.update({ endMs: at(6), series: [line([100, 300, 200, 250, 10], { to: now })] });
  assert.equal(open().length, 1);
  // A whole last bucket is drawn as before.
  f.handle.update({ endMs: at(5), series: [line([100, 300, 200, 250, 10])] });
  assert.equal(open().length, 0);
  // Nothing was observed before it: the open point stands alone, no line falls from the last use to it.
  f.handle.update({ endMs: now, series: [line([100, 300, null, null, 0], { to: now })] });
  assert.equal(open()[0].all("path").length, 0);
  assert.equal(f.chart.all(".ts-bridge-path").length, 0);
  assert.match(f.legend.textContent, /观测缺口/);
  f.key("End"); f.key("ArrowLeft");
  assert.match(f.dock.textContent, /openai 暂无/);
});

test("a button that cannot be chosen now keeps its place, says why and does nothing", t => {
  const chosen = [];
  const f = fixture(t, { series: [quota("openai", [12, 11])], filterOptions: [{ key: "all", label: "全部" }, { key: "openai", label: "机构", unavailable: "只有近 1 小时分账号" }],
    onFilterChange: opt => chosen.push(opt.key) }, renderMultiTokenFlowChart);
  const button = f.chart.all("button").find(item => item.textContent === "机构");
  assert.equal(button.getAttribute("aria-disabled"), "true");
  assert.equal(button.dataset.why, "只有近 1 小时分账号");
  fire(button, "click");
  assert.deepEqual(chosen, []);
  assert.equal(button.getAttribute("aria-pressed"), "false");
});
