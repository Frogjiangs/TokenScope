import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { runInNewContext } from "node:vm";
const app = await readFile(new URL("../../src/TokenScope.App/wwwroot/app.js", import.meta.url), "utf8");
const start = app.indexOf("function speedSampleHasTiming(");
const end = app.indexOf("function renderLiveOverview()", start);
assert.ok(start >= 0 && end > start, "The integrated speed card helpers must exist.");
const helpersStart = app.indexOf("function chartNiceScale(");
const chartHelpers = app.slice(helpersStart, app.indexOf("function formatHistoryTime(", helpersStart));
const source = chartHelpers + app.slice(start, end);
const snapshot = {
  generatedAt: "2026-11-17T12:00:00Z", bucketSeconds: 60,
  latest: { observedAt: "2026-11-17T11:59:00Z", model: "test-model", outputTokens: 120, activeSeconds: 2, tokensPerSecond: 60 },
  points: [
    { bucketStart: "2026-11-17T11:56:00Z", outputTokens: 120, activeSeconds: 2, tokensPerSecond: 60, samples: 1 },
    { bucketStart: "2026-11-17T11:57:00Z", outputTokens: 0, activeSeconds: 0, tokensPerSecond: null, samples: 0 },
    { bucketStart: "2026-11-17T11:58:00Z", outputTokens: 160, activeSeconds: 2, tokensPerSecond: 80, samples: 2 },
    { bucketStart: "2026-11-17T11:59:00Z", outputTokens: 120, activeSeconds: 2, tokensPerSecond: 60, samples: 1 },
  ],
};
const tests = [
  ["speed history preserves missing timing as a gap", () => {
    const context = { result: null, snapshot };
    runInNewContext(`${source}\nresult = speedHistoryGeometry(snapshot, 1);`, context);
    assert.equal(context.result.points.length, 3);
    assert.equal(context.result.segments.length, 2);
    assert.equal(context.result.segments[0].length, 1);
    assert.equal(context.result.segments[1].length, 2);
    assert.equal(context.result.samples, 4);
    assert.equal(context.result.outputTokens, 400);
    assert.equal(context.result.activeSeconds, 6);
    assert.equal(context.result.average, 400 / 6);
  }],
  ["empty or invalid speed timing cannot become a zero line", () => {
    const context = { result: null };
    runInNewContext(`${source}\nresult = { empty: speedHistoryGeometry({points:[]}, 24), validZero: speedSampleHasTiming({outputTokens:0, activeSeconds:2, tokensPerSecond:0}), invalidNull: speedSampleHasTiming({outputTokens:120, activeSeconds:0, tokensPerSecond:null}) };`, context);
    assert.equal(context.result.empty.points.length, 0);
    assert.equal(context.result.empty.average, null);
    assert.equal(context.result.validZero, true);
    assert.equal(context.result.invalidNull, false);
  }],
  ["speed card renders recorded data and unknown timing without a false zero", () => {
    const nodes = new Map();
    const node = selector => {
      if (!nodes.has(selector)) nodes.set(selector, {
        textContent: "", innerHTML: "", value: "", attributes: {}, flags: {},
        classList: { toggle(name, value) { nodes.get(selector).flags[name] = value; } },
        setAttribute(name, value) { this.attributes[name] = value; },
        querySelector: child => node(child),
      });
      return nodes.get(selector);
    };
    const context = {
      state: { speed: snapshot, speedRangeHours: 1 }, $: node,
      formatTokens: value => String(value), formatInteger: value => value == null ? "未知" : String(value),
      escapeHtml: value => String(value),
    };
    runInNewContext(`${source}\nrenderSpeed();`, context);
    assert.equal(node("#speed-value").textContent, "60");
    assert.equal(node("#speed-model").textContent, "test-model");
    assert.equal(node("#speed-chart").flags.empty, false);
    assert.equal((node(".speed-line-path").attributes.d.match(/M/g) || []).length, 2);
    assert.ok(node(".speed-single-points").innerHTML.includes("<circle"));
    assert.equal(node('[data-card-id="speed"] .speed-reading').flags["is-unknown"], false);
    context.state.speed = { generatedAt: snapshot.generatedAt, latest: null, points: [] };
    runInNewContext("renderSpeed();", context);
    assert.equal(node("#speed-value").textContent, "未知");
    assert.equal(node('[data-card-id="speed"] .speed-reading').flags["is-unknown"], true,
      "Without a timed sample the headline is styled as a status, not a value.");
    assert.equal(node("#speed-chart").flags.empty, true);
    assert.equal(node(".speed-line-path").attributes.d, "");
    assert.equal(node(".speed-single-points").innerHTML, "");
    assert.ok(node("#speed-meta").textContent.includes("未知 tok/s"));
  }],
  ["speed axis is round with a unit, the reading keeps its bucket and the badge stays steady", () => {
    const nodes = new Map();
    const node = selector => {
      if (!nodes.has(selector)) nodes.set(selector, {
        textContent: "", innerHTML: "", value: "", attributes: {}, flags: {}, style: {},
        classList: { toggle(name, value) { nodes.get(selector).flags[name] = value; } },
        setAttribute(name, value) { this.attributes[name] = value; },
        removeAttribute(name) { delete this.attributes[name]; },
        querySelector: child => node(child),
      });
      return nodes.get(selector);
    };
    const peakSnapshot = { ...snapshot, points: snapshot.points.map(point =>
      point.tokensPerSecond === 80 ? { ...point, outputTokens: 174, tokensPerSecond: 87 } : point) };
    const context = {
      state: { speed: peakSnapshot, speedRangeHours: 1, speedSnapshotHours: 1 }, $: node,
      formatTokens: value => String(value), formatInteger: value => value == null ? "未知" : String(value),
      escapeHtml: value => String(value),
    };
    runInNewContext(`${source}\nrenderSpeed();`, context);
    const ticks = [...node("#speed-y-axis").innerHTML.matchAll(/>([^<]+)<\/span>/g)].map(match => match[1]);
    assert.deepEqual(ticks, ["0", "25", "50", "75", "100"]);
    assert.match(node(".speed-grid").innerHTML, /class="baseline"/);
    const selected = context.state.speedPlot[1];
    runInNewContext("showSpeedPoint(state.speedPlot[1], 1); state.speedLoading = true; renderSpeed();", context);
    assert.equal(context.state.speedSelectedTime, selected.time, "A re-render keeps the selected sample.");
    assert.match(node("#speed-detail").textContent, /\d{2}:\d{2}–\d{2}:\d{2} · 87 tok\/s/);
    assert.equal(node("#speed-badge").textContent, "按日志估算", "A background refresh of the same range does not flash.");
    context.state.speedSnapshotHours = 24;
    runInNewContext("renderSpeed();", context);
    assert.equal(node("#speed-badge").textContent, "正在更新 · 显示上一范围");
  }],
  ["speed range switching is latest-wins and a failed refresh retains known data", async () => {
    const resolvers = new Map();
    const context = {
      token: "test", document: { hidden: false },
      state: { speedRangeHours: 1, speedRequestRevision: 0, speedLoading: false, cacheProvenance: {} },
      dashboardCardIsVisible: () => true, saveLastGoodDashboardSlice() {},
      api: route => new Promise((resolve, reject) => resolvers.set(route, {resolve, reject})),
      apiRequestWasAborted: () => false,
      queueMicrotask,
    };
    runInNewContext(`${source}\nrenderSpeed = () => {}; firstRequest = refreshSpeed();`, context);
    context.state.speedRangeHours = 24;
    runInNewContext("secondRequest = refreshSpeed({force:true});", context);
    resolvers.get("/api/v1/speed?hours=24").resolve({ marker: "new" });
    await context.secondRequest;
    resolvers.get("/api/v1/speed?hours=1").resolve({ marker: "old" });
    await context.firstRequest;
    assert.equal(context.state.speed.marker, "new");
    runInNewContext("failedRequest = refreshSpeed();", context);
    resolvers.get("/api/v1/speed?hours=24").reject(new Error("unavailable"));
    await context.failedRequest;
    assert.equal(context.state.speed.marker, "new");
    assert.equal(context.state.speedError, "unavailable");
    assert.equal(context.state.speedLoading, false);
  }],

];
for (const [name, run] of tests) { await run(); process.stdout.write(`PASS ${name}\n`); }
process.stdout.write(`RESULT total=${tests.length} passed=${tests.length} failed=0\n`);
