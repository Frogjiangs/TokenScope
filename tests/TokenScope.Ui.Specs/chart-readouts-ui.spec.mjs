// G19 UX25/UX26/UX35: the live Token flow's axis, legend and bucket readings.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { runInNewContext } from "node:vm";

const app = await readFile(new URL("../../src/TokenScope.App/wwwroot/app.js", import.meta.url), "utf8");
const css = await readFile(new URL("../../src/TokenScope.App/wwwroot/styles.css", import.meta.url), "utf8");
const html = await readFile(new URL("../../src/TokenScope.App/wwwroot/index.html", import.meta.url), "utf8");
const slice = (from, to) => {
  const start = app.indexOf(from);
  const end = app.indexOf(to, start);
  assert.ok(start >= 0 && end > start, `${from} could not be isolated.`);
  return app.slice(start, end);
};
const source = [
  slice("function chartNiceScale(", "function formatHistoryTime("),
  slice("function tokenFlowTimeCoverageState(", "function historyGapPresentation("),
  slice("function advancedAnalyticsPathData(", "\nfunction advancedAnalyticsProvenanceLabel"),
  slice("function advancedFlowHidePoint(", "function advancedAnalyticsReason("),
].join("\n");

function harness() {
  const nodes = new Map();
  const node = selector => {
    if (!nodes.has(selector)) {
      const item = {
        selector, textContent: "", innerHTML: "", title: "", hidden: false, attributes: {}, style: {}, dataset: {},
        className: "", flags: {},
        classList: {
          toggle(name, value) { item.flags[name] = value; },
          add(name) { item.flags[name] = true; },
          remove(name) { item.flags[name] = false; },
        },
        setAttribute(name, value) { item.attributes[name] = value; },
        removeAttribute(name) { delete item.attributes[name]; },
        querySelector: child => node(`${selector} ${child}`),
        closest: () => node(".advanced-flow-card"),
        replaceChildren() { item.innerHTML = ""; },
        getBoundingClientRect: () => ({ left: 0, top: 0, width: 900, height: 260 }),
      };
      nodes.set(selector, item);
    }
    return nodes.get(selector);
  };
  const state = { advancedFlowGroupBy: "model", advancedFlowRequestKey: "flow", advancedFlowPlot: [], advancedFlowPointIndex: -1 };
  const context = {
    state, $: node, document: { activeElement: null }, integer: new Intl.NumberFormat("zh-CN"),
    formatInteger: value => Number.isFinite(value) ? new Intl.NumberFormat("zh-CN").format(value) : "未知",
    formatTokens: value => String(value), escapeHtml: value => String(value), lastSuccessLabel: () => "test",
    advancedAnalyticsFlowPath: () => "flow", advancedAnalyticsSeriesColors: 6,
    modelSeries: id => ({ "model-a": "model-8", "model-b": "model-3" }[id] || "model-other"),
  };
  runInNewContext(source, context);
  return { node, state, context };
}

const at = second => new Date(Date.UTC(2026, 11, 12, 8, 0, second)).toISOString();
const point = (second, totalTokens, timeCoverageState = totalTokens > 0 ? "exact" : "no_event") => ({
  bucketStart: at(second), totalTokens, hasSamples: totalTokens > 0, timeCoverageState,
});
const snapshotOf = (series, shift = 0) => ({
  windowStart: at(shift), windowEnd: at(shift + 30), bucketSeconds: 5, requestedBucketSeconds: 5,
  coverage: { coveragePercent: 80, filledGapPointCount: 1, observedSampleCount: 4, noEventPointCount: 2 },
  series: series.map(item => ({ ...item, points: item.points.map(entry => ({ ...entry, bucketStart: at(Date.parse(entry.bucketStart) / 1000 - Date.UTC(2026, 11, 12, 8, 0, 0) / 1000 + shift) })) })),
});
const multiSeries = [
  { key: "model-a", label: "model-a", totalTokens: 2960312, points: [point(0, 1200000), point(5, 0), point(10, 2960312), point(15, 0, "unavailable"), point(20, 300000), point(25, 0)] },
  { key: "model-b", label: "model-b", totalTokens: 700000, points: [point(0, 0), point(5, 700000), point(10, 0), point(15, 0, "unavailable"), point(20, 0), point(25, 100)] },
  { key: "unlisted", label: "unlisted", totalTokens: 50, points: [point(0, 0), point(5, 0), point(10, 50), point(15, 0, "source_gap"), point(20, 0), point(25, 0)] },
];

const tests = [
  ["axis ticks are round, live outside the plot and the legend key is the line's own colour", () => {
    const { node, state, context } = harness();
    state.advancedFlow = snapshotOf(multiSeries);
    runInNewContext("renderAdvancedTokenFlow();", context);
    const ticks = [...node("#advanced-flow-y-axis").innerHTML.matchAll(/>([^<]+)<\/span>/g)].map(match => match[1]);
    assert.deepEqual(ticks, ["0", "80 万", "160 万", "240 万", "320 万"]);
    assert.equal(node("#advanced-flow-y-unit").textContent, "Token/5 秒");
    const lineClasses = [...node("#advanced-flow-paths").innerHTML.matchAll(/advanced-flow-line ([^"\s]+)/g)].map(match => match[1]);
    const legendClasses = [...node("#advanced-flow-legend").innerHTML.matchAll(/<i class="([^" ]+) (shape-\d)"/g)];
    assert.deepEqual(legendClasses.map(match => match[1]), ["model-8", "model-3", "model-other"]);
    assert.ok(legendClasses.every(match => lineClasses.includes(match[1])), "Every legend key names a drawn line.");
    assert.deepEqual(legendClasses.map(match => match[2]), ["shape-0", "shape-1", "shape-2"]);
    assert.equal((node("#advanced-flow-peaks").innerHTML.match(/advanced-flow-peak /g) || []).length, 3);
    assert.match(css, /\.advanced-flow-y-axis \{[^}]*right: calc\(100% \+ 8px\)/s);
    assert.doesNotMatch(css, /\.advanced-flow-y-axis span \{[^}]*text-overflow: ellipsis/s);
    assert.match(css, /\.advanced-flow-line \{[^}]*stroke: var\(--flow-series/s);
    assert.match(css, /\.advanced-flow-legend i \{[^}]*background: var\(--flow-series/s);
    assert.doesNotMatch(html, /<strong>Token \/ 桶<\/strong>/, "The X axis carries time only.");
  }],
  ["a single series uses the accent on both line and legend and needs no shape", () => {
    const { node, state, context } = harness();
    state.advancedFlowGroupBy = "none";
    state.advancedFlow = snapshotOf([{ ...multiSeries[0], key: "all", label: "全部精确 Token 样本" }]);
    runInNewContext("renderAdvancedTokenFlow();", context);
    assert.match(node("#advanced-flow-paths").innerHTML, /advanced-flow-line series-all/);
    assert.match(node("#advanced-flow-legend").innerHTML, /<i class="series-all">/);
    assert.equal(node("#advanced-flow-peaks").innerHTML, "");
    assert.match(css, /\.advanced-flow-card \.series-all \{ --flow-series: var\(--accent\); \}/);
  }],
  ["one reading per bucket names every series and keeps gaps, zeros and source gaps apart", () => {
    const { node, state, context } = harness();
    state.advancedFlow = snapshotOf(multiSeries);
    runInNewContext("renderAdvancedTokenFlow();", context);
    assert.equal(state.advancedFlowPlot.length, 6, "Gap buckets stay readable stops.");
    runInNewContext("advancedFlowShowPoint(state.advancedFlowPlot[3], 3);", context);
    const reading = node("#advanced-flow-tooltip").innerHTML;
    assert.equal((reading.match(/advanced-flow-reading/g) || []).length, 3);
    assert.match(reading, /未观测 · 不补 0/);
    assert.match(reading, /来源缺口 · 不补 0/);
    assert.doesNotMatch(reading, /<b>0 Token<\/b>/, "An unobserved bucket is never read as zero.");
    runInNewContext("advancedFlowShowPoint(state.advancedFlowPlot[1], 1);", context);
    assert.match(node("#advanced-flow-tooltip").innerHTML, /0 Token · 已确认无事件/);
    assert.match(node("#advanced-flow-tooltip").innerHTML, /700,000 Token/);
    assert.match(node("#advanced-flow-tooltip").innerHTML, /\d{4}\/\d{2}\/\d{2} \d{2}:\d{2}:\d{2}–\d{2}:\d{2}:\d{2}/);
  }],
  ["a refresh keeps the bucket being read and colours follow the series, not the rank", () => {
    const { node, state, context } = harness();
    state.advancedFlow = snapshotOf(multiSeries);
    runInNewContext("renderAdvancedTokenFlow(); advancedFlowShowPoint(state.advancedFlowPlot[2], 2);", context);
    const selected = state.advancedFlowSelectedTime;
    const reordered = [{ ...multiSeries[1], totalTokens: 9e6 }, multiSeries[0], multiSeries[2]];
    state.advancedFlow = snapshotOf(reordered, 5);
    runInNewContext("renderAdvancedTokenFlow();", context);
    assert.equal(state.advancedFlowSelectedTime, selected, "The same bucket start stays selected.");
    assert.equal(node("#advanced-flow-tooltip").hidden, false);
    const slots = [...node("#advanced-flow-legend").innerHTML.matchAll(/<span>([^<]+)<\/span>/g)].map(match => match[1]);
    assert.deepEqual(slots, ["model-b", "model-a", "unlisted"]);
    assert.match(node("#advanced-flow-legend").innerHTML, /model-3 shape-1[\s\S]*model-8 shape-0/, "Survivors keep their shape when the ranking changes.");
    assert.equal(state.advancedFlowScale.max, 3200000, "The axis is kept while the peak still fits.");
  }],
  ["focus rings keep clear of units, legends and the speed time axis; statuses are not values (r3)", () => {
    const value = (pattern, label) => {
      const match = css.match(pattern);
      assert.ok(match, `${label} rule is missing`);
      return Number(match[1]);
    };
    const ring = [...css.matchAll(/\.(?:history-chart|quota-history-chart|speed-chart|advanced-flow-chart)[^{]*:focus-visible[^{]*\{[^}]*outline:\s*(\d+)px[^}]*outline-offset:\s*(\d+)px/g)]
      .map(match => Number(match[1]) + Number(match[2]));
    assert.ok(ring.length >= 2, "chart focus rings are styled");
    const reach = Math.max(...ring);
    assert.ok(value(/\.chart-y-unit \{[^}]*bottom: calc\(100% \+ (\d+)px\)/s, "unit caption") > reach, "unit caption sits beyond the ring");
    assert.ok(value(/\[data-card-id="quota-history"\] \.chart-legend \{ margin-top: (\d+)px; \}/, "legend gap") > reach, "legend sits below the ring");
    assert.ok(value(/\.speed-axis \{[^}]*margin-top: (\d+)px/s, "speed axis gap") > reach, "speed time axis sits below the ring");
    assert.match(css, /\.speed-reading\.is-unknown strong \{[^}]*font-size: var\(--fs-num-md\)[^}]*color: var\(--muted\)/s);
    assert.doesNotMatch(css.match(/\.speed-reading\.is-unknown strong \{[^}]*\}/s)[0], /--accent/);
    assert.match(html, /<div class="speed-reading is-unknown"><strong id="speed-value">读取中<\/strong>/);
    assert.match(css, /\.history-range-switcher \{ display: inline-flex; flex-wrap: wrap; \}/);
    assert.equal((html.match(/data-history-range="/g) || []).length, 8, "every range choice stays in the switcher");
  }],
  ["the unobserved-tail label flips left of the boundary when its text would not fit on the right", () => {
    const tail = slice("function clearTokenFlowUnknownTail(", "function historyGapPresentation(");
    const run = (labelWidth, plotWidth) => {
      const attributes = {};
      const context = {
        result: null,
        group: { hidden: true, querySelector: () => ({ setAttribute(name, val) { attributes[name] = val; } }) },
        label: { hidden: true, style: {}, dataset: {}, offsetWidth: labelWidth, parentElement: { clientWidth: plotWidth },
          removeAttribute(name) { delete this.dataset[name]; } },
      };
      runInNewContext(`${tail}
        renderTokenFlowUnknownTail({ group, label, tail: { cutoff: 600, bucketMilliseconds: 10 },
          start: 0, end: 1000, left: 0, right: 900, top: 20, bottom: 225, labelText: "可用数据截至 12/12 04:45" });`, context);
      return context.label.dataset.align || "start";
    };
    assert.equal(run(150, 1600), "start", "a wide plot keeps the label right of the line");
    assert.equal(run(150, 271), "end", "a narrow plot moves it left instead of past the frame");
    assert.match(css, /\.token-flow-unknown-tail-label \{[^}]*width: max-content;[^}]*max-width: min\(240px, calc\(100% - 12px\)\)/s);
  }],
];
for (const [name, run] of tests) { await run(); process.stdout.write(`PASS ${name}\n`); }
process.stdout.write(`RESULT total=${tests.length} passed=${tests.length} failed=0\n`);
