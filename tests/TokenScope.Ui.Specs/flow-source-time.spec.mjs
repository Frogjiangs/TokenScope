import assert from "node:assert/strict";
import { test } from "node:test";
import { renderTokenFlowChart } from "../../src/TokenScope.App/wwwroot/variants/v3/charts-wiring.js";
import { flow, wirePacket } from "./supplier-store.spec.mjs";

const before = Date.parse("2026-12-13T23:59:00Z"), current = before + 75000;
const header = { asOf: new Date(current).toISOString() };

function line(provider, at, exact, seconds = 60) {
  const range = seconds === 60 ? "1h" : "6h";
  const packet = wirePacket(flow + "?range=" + range + "&bucketSeconds=" + seconds, { at, googleBucket: seconds });
  const row = packet.tokenFlow.find(row => row.provider === provider);
  for (const bucket of row.buckets) bucket.exact = 0;
  row.buckets.at(-1).exact = exact;
  return row;
}

// Capture the status and the inputs to the shared chart independently.
function mount(t, page) {
  const status = {}, head = { querySelector: key => key === "[data-v3-chart-status]" ? status : {} };
  const host = { contains: () => false, querySelector: () => null, querySelectorAll: () => [],
    setAttribute() {}, removeAttribute() {} };
  const slot = { id: page + "-r2b", dataset: {}, ownerDocument: {}, closest: () => null,
    querySelector: key => key === ".card-head" ? head : key === ".glance-plot" ? host : {} };
  const state = { flowKey: "1h", flowHeader: header, flowData: [
    line("openai", current, 0), line("anthropic", before, 211), line("google", before - 60000, 0),
  ] };
  let options, handle;
  const ctx = { tz: "UTC", panel: { header }, rangeState: state, filterState: { flowProvider: "all" },
    setFilter(kind, key) { ctx.filterState[kind + "Provider"] = key; paint(); },
    charts: { renderMultiTokenFlowChart(host, opts) {
      options = opts;
      return { update(next) { options = next; }, destroy() {} };
    } } };
  function paint() { handle = renderTokenFlowChart(slot, ctx); }
  t.after(() => handle.dispose());
  return { ctx, state, paint, badge: () => status.textContent.replaceAll("\u00a0", " "),
    select: key => options.onFilterChange({ key }), options: () => options };
}

test("v3 overview shows the filtered supplier's own cutoff across midnight without moving the chart", t => {
  const chart = mount(t, "ov");
  chart.paint();
  assert.equal(chart.badge(), "截至 12/14 00:00");
  const drawn = chart.options();
  chart.select("anthropic");
  assert.equal(chart.badge(), "截至 12/13 23:59");
  assert.equal(drawn.series.find(s => s.provider === "anthropic").points.at(-1).totalTokens, 211);
  chart.select("google");
  assert.equal(chart.badge(), "截至 12/13 23:58");
  chart.select("all");
  assert.equal(chart.badge(), "截至 12/14 00:00");
  assert.equal(chart.options(), drawn);
});

test("v3 never dates a missing supplier by another supplier's snapshot", t => {
  const chart = mount(t, "ov");
  chart.paint();
  chart.select("deepseek");
  assert.equal(chart.badge(), "尚无观测快照");
});

test("v3 Google keeps a measured zero with its own cutoff and follows the selected range", t => {
  const chart = mount(t, "gg");
  chart.paint();
  const point = chart.options().series[0].points.at(-1);
  assert.equal(point.totalTokens, 0);
  assert.equal(point.isGap, false);
  assert.equal(chart.badge(), "截至 12/13 23:58");
  chart.state.flowKey = "6h";
  chart.state.flowData = [line("google", before - 180000, 0, 300), line("openai", current, 9, 300)];
  chart.paint();
  assert.equal(chart.badge(), "截至 12/13 23:56");
  chart.state.flowData[0] = line("google", current, 0, 300);
  chart.paint();
  assert.equal(chart.badge(), "截至 12/14 00:00");
});

test("v3 Anthropic uses the selected account for 1h and its provider total for 6h", t => {
  const chart = mount(t, "an");
  chart.ctx.schemeB = { header, accounts: [
    { slot: "school", scopeKey: "a", flow: line("anthropic", current, 7).buckets },
    { slot: "personal", scopeKey: "b", flow: line("anthropic", before - 120000, 0).buckets },
  ] };
  chart.paint();
  chart.select("personal");
  assert.equal(chart.badge(), "截至 12/13 23:57");
  chart.state.flowKey = "6h";
  chart.state.flowData = [line("anthropic", before - 240000, 42, 300)];
  chart.paint();
  assert.equal(chart.badge(), "截至 12/13 23:55");
  chart.state.flowKey = "1h";
  chart.paint();
  assert.equal(chart.badge(), "截至 12/13 23:57");
  assert.equal(chart.options().activeFilterKey, "personal");
});

test("v3 draws from the point that holds the start of the range, keeps gaps out of zero and names the running point", t => {
  const chart = mount(t, "ov");
  const now = Date.parse("2026-12-14T00:07:13Z"), step = 900000;
  const first = Math.floor((now - 24 * 3600000) / step) * step;
  const iso = ms => new Date(ms).toISOString();
  const buckets = [];
  for (let at = first; at < now; at += step) buckets.push({ from: iso(at), to: iso(Math.min(now, at + step)), exact: 50, openaiEstimatedDelta: null, gap: null });
  Object.assign(buckets[10], { exact: null, gap: "no_coverage" });
  Object.assign(buckets[11], { exact: 7, gap: "partial" });
  chart.state.flowKey = "24h";
  chart.state.flowHeader = { asOf: iso(now) };
  chart.state.flowData = [{ provider: "openai", bucketSeconds: 900, buckets, reasons: [] }];
  chart.paint();
  const { startMs, endMs, series: [line] } = chart.options();
  assert.equal(startMs, first);
  assert.equal(endMs, now);
  assert.equal(line.points.length, 97);
  assert.deepEqual([line.points[10].totalTokens, line.points[10].isGap], [null, true]);
  assert.deepEqual([line.points[11].totalTokens, line.points[11].partial], [7, true]);
  assert.equal(line.points.at(-1).to, now);
  assert.equal(chart.badge(), "截至 12/14 00:07");
});
