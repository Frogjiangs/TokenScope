import assert from "node:assert/strict";
import {readFile} from "node:fs/promises";
import {runInNewContext} from "node:vm";
import {expandQuotaCoverage, localQuotaGapReadings, quotaHistoryHasGap, markServiceBreaks} from "../../src/TokenScope.App/wwwroot/quota-history-coverage.js";
const app=await readFile(new URL("../../src/TokenScope.App/wwwroot/app.js",import.meta.url),"utf8");
const start=app.indexOf("function tokenFlowTimeCoverageState(");
const end=app.indexOf("function renderDimension(",start);
// Shared chart axis/readout helpers (UX25/UX26) live beside the history axis.
const helpersStart=app.indexOf("function chartNiceScale(");
const chartHelpers=app.slice(helpersStart,app.indexOf("function formatHistoryTime(",helpersStart));
const source=chartHelpers+app.slice(start,end);
function render(mode,coverageState,coverageReason=null,totalTokens=0,extra={},pick=1,now=Date.now()){
 const nodes=new Map();
 const node=selector=>{if(!nodes.has(selector))nodes.set(selector,{textContent:"",innerHTML:"",attributes:{},style:{},hidden:false,offsetWidth:100,flags:{},classList:{toggle(name,value){nodes.get(selector).flags[name]=value;},add(){},remove(){}},setAttribute(name,value){this.attributes[name]=value;},removeAttribute(name){delete this.attributes[name];},querySelector:child=>node(child),getBoundingClientRect:()=>({left:0,top:0,width:900,height:260})});return nodes.get(selector);};
 const series={bucketMinutes:5,windowStart:"1970-01-01T00:00:00Z",windowEnd:"1970-01-01T00:15:00Z",exactCoverageStart:"1970-01-01T00:00:00Z",exactCoverageEnd:"1970-01-01T00:15:00Z",points:[
 {bucketStart:"1970-01-01T00:00:00Z",totalTokens:100,hasSamples:true,coverageState:"exact",estimatedTotalTokens:20,hasEstimatedSamples:true},
 {bucketStart:"1970-01-01T00:05:00Z",totalTokens,hasSamples:coverageState==="exact" || totalTokens > 0,coverageState,coverageReason},
 {bucketStart:"1970-01-01T00:10:00Z",totalTokens:300,hasSamples:true,coverageState:"exact",estimatedTotalTokens:30,hasEstimatedSamples:true}],...extra};
 const state={accountingMode:mode,cacheProvenance:{},historySeriesError:null,historyPlot:null};
 const context={state,series,$:node,$$:()=>[],historyGeometry:{width:900,height:260,left:0,right:900,top:12,bottom:218},selectedHistoryRange:()=>({key:"24",label:"24 小时",hours:24,bucketMinutes:5}),historyRangeRequestKey:()=>"24",renderHistoryAxis:()=>{},escapeHtml:String,integer:{format:String},formatInteger:value=>Number.isFinite(value)?String(value):"未知",formatHistoryTime:String,lastSuccessLabel:()=>"test",Date:class extends Date{static now(){return now;}}};
 runInNewContext(source+"\nrenderHistory(series);",context);
 const middle=state.historyPlot.points[pick];
 runInNewContext(`showHistoryHover({clientX:${middle.x}});`,context);
 return {nodes,state};
}
for(const mode of ["exact","inclusive"]){
 const gap=render(mode,"unavailable","continuity_not_observed");
 assert.equal((gap.nodes.get(".line-path").attributes.d.match(/M/g)||[]).length,2,`${mode} must break at unavailable coverage`);
 assert.equal(gap.nodes.get(".area-path").attributes.d,"");
 assert.match(gap.nodes.get("#history-meta").textContent,/有记录桶/);
 assert.doesNotMatch(gap.nodes.get("#history-meta").textContent,/连续覆盖|最长来源空缺/);
 assert.equal(gap.nodes.get(".gap-markers").innerHTML,"", "Unobserved intervals must not paint repeated heavy source-failure markers.");
 assert.ok(render(mode,"source_gap").nodes.get(".gap-markers").innerHTML.includes("来源缺口"), "Confirmed source failures keep their visual marker.");
 assert.ok(gap.nodes.get("#history-tooltip").innerHTML.includes("区间缺少连续观测"));
 assert.ok(render(mode,"unavailable").nodes.get("#history-tooltip").innerHTML.includes("超出精确覆盖"));
 assert.equal(gap.nodes.get(".point-marker").hidden,true);
 assert.equal(gap.state.historyPlot.points[0].totalTokens,mode === "inclusive"?120:100);
 const missing=render(mode,"exact",null,null);
 assert.equal(missing.state.historyPlot.points[1].coverageState,"unavailable");
 assert.equal(missing.state.historyPlot.points[1].totalTokens,null);
 assert.equal((missing.nodes.get(".line-path").attributes.d.match(/M/g)||[]).length,2);
 assert.doesNotMatch(missing.nodes.get("#history-tooltip").innerHTML,/0 Token/);
 const zero=render(mode,"no_event");
 assert.equal((zero.nodes.get(".line-path").attributes.d.match(/M/g)||[]).length,1,`${mode} retains a genuinely observed zero`);
 assert.ok(zero.nodes.get("#history-tooltip").innerHTML.includes("0 Token"));
 assert.equal(zero.nodes.get(".point-marker").hidden,false);
 console.log(`PASS ${mode}: unavailable is a rendered gap and no_event remains a real zero`);
}
const partial = render("exact", "source_gap", null, 450);
assert.equal((partial.nodes.get(".line-path").attributes.d.match(/M/g) || []).length, 3);
assert.match(partial.nodes.get("#history-tooltip").innerHTML, /450 Token.*部分覆盖/s);
assert.equal(partial.nodes.get(".point-marker").hidden, false);
assert.match(partial.nodes.get(".gap-markers").innerHTML, /来源缺口/);
console.log("PASS a proven Token count inside a gap is shown as an independent point");
// The server calls the last bucket "exact" as soon as it has a Token, though it is still running.
{
  const readAt = Date.parse("1970-01-01T00:12:00Z"), at = { generatedAt: new Date(readAt).toISOString() };
  const live = render("exact", "exact", null, 200, at, 2, readAt), layer = page => page.nodes.get(".history-running").innerHTML;
  assert.match(layer(live), /^<path d="M450\.0,[^"]+900\.0,[\d.]+"><\/path>(<circle cx="900\.0"[^>]*><\/circle>){2}$/);
  assert.doesNotMatch(live.nodes.get(".line-path").attributes.d, /900\.0/, "the solid curve ends with the last whole bucket");
  assert.doesNotMatch(live.nodes.get(".area-path").attributes.d, /900\.0/);
  assert.match(live.nodes.get("#history-tooltip").innerHTML, /这 5 分钟还没过完，目前 300 Token/);
  assert.match(live.nodes.get("#history-summary").textContent, /最后一点还没过完/);
  const later = render("exact", "exact", null, 200, at, 2, readAt + 3600000);
  assert.match(later.nodes.get("#history-tooltip").innerHTML, /读取时这 5 分钟还没过完，当时 300 Token/);
  const whole = render("exact", "exact", null, 200, { generatedAt: "1970-01-01T00:15:00Z" }, 2);
  assert.equal(layer(whole), "");
  assert.match(whole.nodes.get(".line-path").attributes.d, /900\.0/);
  assert.doesNotMatch(whole.nodes.get("#history-tooltip").innerHTML, /没过完/);
  const alone = render("exact", "unavailable", null, null, at, 2, readAt);
  assert.match(layer(alone), /^(<circle [^>]*><\/circle>){2}$/, "after a gap there is no line to it");
  console.log("PASS a bucket that is still running is a hollow point, and is said to be unfinished");
}
const mixed = { result: null };
runInNewContext(source + `
 const points = ["exact","unavailable","source_gap","source_gap","unavailable","source_gap","unavailable","exact"].map((coverageState,index) => ({x:100+index*100,y:100,coverageState,hasSamples:coverageState === "exact"}));
 const spans = historyGapPresentation(points).gapSpans;
 result = tokenFlowGapMarkers(points, spans);
`,mixed);
assert.equal(mixed.result.length,2,"Only the two actual source-failure subranges should be highlighted.");
assert.match(mixed.result[0],/x="250\.0".*?width="200\.0"/);
assert.match(mixed.result[1],/x="550\.0".*?width="100\.0"/);
assert.match(mixed.result[0],/2 个时间桶/);
assert.match(mixed.result[1],/1 个时间桶/);
console.log("PASS mixed neighboring unknown and confirmed-source intervals have separate marker boundaries");
const quotaStart=app.indexOf("function quotaHistoryLinearPathData(");
const quotaHelpers=app.slice(quotaStart,app.indexOf("function clearQuotaHistoryHover(",quotaStart));
const readings={ quotaHistoryHasGap };
runInNewContext(quotaHelpers+`
  const points=[0,3600000,3601000,86400000*3].map((time,i)=>({time,x:i,y:95-i,source:{seriesKey:"a"}}));
  segments=quotaHistorySplitSegments(quotaHistoryBreakAtResets(points,[{time:3600500}])).map(seg=>seg.length);
  const first = {time: 0, x: 0, y: 20, source: {breakBefore: true}};
  resumed = quotaHistoryDownsampleSegment([first, points[1]], 1)[0] === first;
`,readings);
assert.deepEqual([...readings.segments],[2,1,1]);
assert.equal(readings.resumed,true,"Keep the actual first observation after a break, even with a one-point display budget.");
console.log("PASS quota keeps a one-hour interval, breaks at a reset and never bridges three days");

const quotaDom = new Map();
function getNode(key) {
  if (!quotaDom.has(key)) quotaDom.set(key, {
    querySelector: getNode, classList: {toggle() {}}, nextSibling: {}, style: {},
    setAttribute(name, value) { this[name] = value; }, removeAttribute(name) { delete this[name]; },
    clientWidth: 900, offsetWidth: 155,
  });
  return quotaDom.get(key);
}
const at = minutes => new Date(minutes * 60000).toISOString();
const localPoint = (time, used) => ({
  windowName: "primary", source: "codex_jsonl", seriesKey: null, observedAt: at(time),
  usedPercent: used, remainingPercent: 100 - used, resetsAt: at(time < 3 ? 2 : 302),
});
const snapshot = {
  windowStart: at(0), windowEnd: at(10),
  points: [localPoint(1, 74), localPoint(3, 0), localPoint(4, 1)],
  resetEvents: [{windowName: "primary", seriesKey: "account", observedAt: at(3)}],
  localBoundaries: [{windowName: "primary", source: "codex_jsonl", observedAt: at(3),
    beforeUsedPercent: 74, afterUsedPercent: 0}],
};
const quotaContext = {
  $: getNode, escapeHtml: String, quotaSourceLabel: String, nonBlank: v => v || null,
  expandQuotaCoverage, localQuotaGapReadings, quotaHistoryHasGap, markServiceBreaks,
  integer: {format: String}, renderHistoryAxis() {}, quotaHistoryWindowLabel: String,
  quotaHistorySelectionRequestKey: () => "10", quotaHistoryRangeSelection: () => ({label: "test"}),
  state: {quotaHistory: snapshot, quotaHistoryWindow: "primary", quotaHistorySnapshotRequestKey: "10"},
};
const quotaRender = chartHelpers + app.slice(quotaStart, app.indexOf("async function refreshQuotaHistory()", quotaStart));
runInNewContext(quotaRender + "\nrenderQuotaHistory();showQuotaHistoryPoint(state.quotaHistoryPlot[1]);", quotaContext);
assert.equal((getNode(".quota-history-line").d.match(/M/g) || []).length, 2);
assert.match(getNode("#quota-history-badge").textContent, /账户未核实/);
assert.match(getNode("#quota-history-meta").textContent, /1 次本机换窗/);
assert.match(getNode("#quota-history-tooltip").innerHTML, /已用 74% → 0%/);
// A local boundary keeps one marker type in both modes (its own layer), so
// the confirmed-reset layer stays empty for a rollout-only series.
assert.match(getNode(".quota-local-markers").innerHTML, /本机换窗/);
assert.equal(getNode(".quota-reset-markers").innerHTML, "");
assert.doesNotMatch(getNode(".quota-reset-points").innerHTML, /确认重置/);
assert.equal(getNode(".quota-local-legend-item .quota-local-legend").nextSibling.textContent, "本机换窗 · 账户未核实");
snapshot.points.push(...snapshot.points.map(p => ({...p, source: "codex_app_server_v2", seriesKey: "account"})));
runInNewContext(quotaRender + "\nrenderQuotaHistory();", quotaContext);
assert.equal(quotaContext.state.quotaHistoryPlot.length, 3, "Do not mix rollout and official series.");
assert.match(getNode("#quota-history-meta").textContent, /1 次账户确认重置/);
assert.doesNotMatch(getNode(".quota-reset-markers").innerHTML, /本机换窗/);
assert.equal(getNode(".quota-reset-legend").nextSibling.textContent, "账户确认重置");
assert.match(getNode(".quota-reset-points").innerHTML, /data-boundary-time="\d+"[^>]*pointer-events:auto/,
  "A single confirmed reset can be pointed at or tapped to read the reading that detected it.");
assert.equal(getNode("#quota-local-readings-legend").hidden, true);
console.log("PASS local boundaries use the rollout-only series, then yield to account-confirmed markers");

const officialPoint = (time, used, breakBefore = false) => ({
  ...localPoint(time, used), source: "codex_app_server_v2", seriesKey: "account", breakBefore,
});
Object.assign(snapshot, {
  windowEnd: at(180), resetEvents: [], localBoundaries: [],
  points: [
    officialPoint(10, 65), officialPoint(11, 65), officialPoint(149, 70, true), officialPoint(150, 70),
    localPoint(5, 60), localPoint(11, 64), localPoint(50, 65), localPoint(54, 70), localPoint(150, 74), localPoint(155, 77),
  ],
});
runInNewContext(quotaRender + "\nrenderQuotaHistory();showQuotaHistoryPoint(state.quotaHistoryPlot[3]);", quotaContext);
const localPoints = quotaContext.state.quotaHistoryPlot.filter(p => p.source.source === "codex_jsonl");
assert.deepEqual(Array.from(localPoints, p => p.source.usedPercent), [65, 70]);
assert.equal(getNode("#quota-local-readings-legend").hidden, false);
assert.equal((getNode(".quota-history-line").d.match(/M/g) || []).length, 2, "Official stroke stops at the gap.");
assert.match(getNode(".quota-local-readings").innerHTML, /^<path d="M[^"]+ L[^"]+"/);
assert.equal(getNode(".quota-reset-markers").innerHTML, "", "A gap is not an inferred reset.");
assert.match(getNode("#quota-history-tooltip").innerHTML, /\d{2}:54:00.*已用 70\.0%.*codex_jsonl（账户未核实）/s);
console.log("PASS separate raw local samples are selectable inside, but not outside, the bounded poll gap");

// Identical retained timestamps, different underlying poll histories. A
// sampled-out official row must not invite a local account into the gap.
for (const [since, outage, expectGap] of [
  [at(10), false, false], [at(90), false, true], [undefined, false, true],
  ["invalid", false, true], [at(10), true, true],
]) {
  snapshot.points = [officialPoint(10, 25), officialPoint(11, 25), localPoint(60, 98),
    { ...officialPoint(91, 25), continuousSince: since }, officialPoint(92, 25)];
  quotaContext.state.quotaInterruptions = outage ? [{ start: 20 * 60000, end: 80 * 60000 }] : [];
  runInNewContext(quotaRender + "\nrenderQuotaHistory();", quotaContext);
  assert.equal(quotaContext.state.quotaHistoryPlot.some(p => p.source.source === "codex_jsonl"), expectGap);
  assert.equal((getNode(".quota-history-line").d.match(/M/g) || []).length, expectGap ? 2 : 1);
}
quotaContext.state.quotaInterruptions = [];
console.log("PASS original poll continuity survives thinning, never a recorded service outage");

// The last point of each run carries its start. Decode the series before
// clipping a custom date range, which can omit the point with the proof.
snapshot.points = [officialPoint(10, 20), localPoint(55, 88), officialPoint(92, 24),
  { ...officialPoint(190, 26), continuousSince: at(10) }];
runInNewContext(quotaRender + "\nrenderQuotaHistory();", quotaContext);
assert.deepEqual(Array.from(quotaContext.state.quotaHistoryPlot, p => p.source.usedPercent), [20, 24]);
assert.equal((getNode(".quota-history-line").d.match(/M/g) || []).length, 1);
assert.equal(snapshot.points[2].continuousSince, undefined, "do not edit a shared response");
snapshot.points[3] = { ...snapshot.points[3], seriesKey: "another" };
runInNewContext(quotaRender + "\nrenderQuotaHistory();", quotaContext);
assert.deepEqual(Array.from(quotaContext.state.quotaHistoryPlot, p => p.source.usedPercent), [20, 88, 24]);
assert.equal((getNode(".quota-history-line").d.match(/M/g) || []).length, 2);
console.log("PASS each retained history run proves only its own window and series before clipping");

// A custom range stops just before midnight on the next day. A following
// account reading should not replace the selected day's local history.
quotaContext.quotaHistoryRangeSelection = () => ({key: "custom", label: "one day", start: 0, end: 1440 * 60000});
snapshot.windowEnd = at(1500);
snapshot.points = [localPoint(2, 63), localPoint(3, 62), officialPoint(1440, 8)];
snapshot.resetEvents = [{ windowName: "primary", seriesKey: "account", observedAt: at(1440) }];
snapshot.localBoundaries = [{ windowName: "primary", source: "codex_jsonl", observedAt: at(1440) }];
runInNewContext(quotaRender + "\nrenderQuotaHistory();", quotaContext);
assert.deepEqual(Array.from(quotaContext.state.quotaHistoryPlot, p => p.source.usedPercent), [63, 62]);
assert.equal(quotaContext.state.quotaHistoryBoundaries.official.length, 0);
assert.equal(quotaContext.state.quotaHistoryBoundaries.local.length, 0);
quotaContext.quotaHistoryRangeSelection = () => ({label: "test"});
console.log("PASS the following midnight is outside the selected quota dates");

// UX25: one round, zero-based value axis for the native charts.
const axis = {};
runInNewContext(chartHelpers + `
  const scale = chartNiceScale(2960312, { integer: true, minimumStep: 1 });
  result = {
    scale,
    big: chartAxisLabels(scale, "tokens"),
    medium: chartAxisLabels(chartNiceScale(58000, { integer: true, minimumStep: 1 }), "tokens"),
    small: chartAxisLabels(chartNiceScale(9800, { integer: true, minimumStep: 1 }), "tokens"),
    huge: chartAxisLabels(chartNiceScale(1.15e9, { integer: true, minimumStep: 1 }), "tokens"),
    zero: chartAxisLabels(chartNiceScale(0, { integer: true, minimumStep: 1 }), "tokens"),
    speed: chartAxisLabels(chartNiceScale(87, { minimumStep: 0.01 }), "plain"),
    kept: chartNiceScale(2100000, { integer: true, minimumStep: 1, previous: scale }) === scale,
    grown: chartNiceScale(3300000, { integer: true, minimumStep: 1, previous: scale }).max,
    shrunk: chartNiceScale(900000, { integer: true, minimumStep: 1, previous: scale }).max,
  };`, axis);
assert.equal(axis.result.scale.max, 3200000);
assert.ok(axis.result.scale.max >= 2960312, "The peak must fit inside the axis.");
assert.deepEqual([...axis.result.big], ["0", "80 万", "160 万", "240 万", "320 万"]);
assert.deepEqual([...axis.result.medium], ["0", "1.5 万", "3.0 万", "4.5 万", "6.0 万"]);
assert.deepEqual([...axis.result.small], ["0", "2,500", "5,000", "7,500", "10,000"]);
assert.deepEqual([...axis.result.huge], ["0", "3 亿", "6 亿", "9 亿", "12 亿"]);
assert.deepEqual([...axis.result.zero], ["0", "1", "2", "3", "4"]);
assert.deepEqual([...axis.result.speed], ["0", "25", "50", "75", "100"]);
for (const label of [...axis.result.big, ...axis.result.medium, ...axis.result.huge]) {
  assert.doesNotMatch(label, /…|\.\.\./, "Axis labels are never ellipsised.");
}
assert.equal(axis.result.kept, true, "A live axis is kept while the moving peak still fits.");
assert.equal(axis.result.grown, 4000000);
assert.equal(axis.result.shrunk, 1000000);
const ticks = {};
runInNewContext(chartHelpers + `
  const start = Date.parse("2026-12-12T07:59:12Z");
  result = {
    wide: chartTimeTicks(start, start + 5 * 60000, 8).map(tick => tick.fraction),
    narrow: chartTimeTicks(start, start + 5 * 60000, 1).map(tick => tick.fraction),
  };`, ticks);
assert.ok(ticks.result.wide.length >= 4 && ticks.result.wide.every(value => value >= 0 && value <= 1));
assert.deepEqual([...ticks.result.narrow], [0, 1], "A narrow plot labels its two real ends.");
console.log("PASS chart axes use round zero-based ticks, never ellipsised, and a live axis stays still while the peak fits");

// UX25/UX35: unit, baseline and a kept reading across a refreshed series.
{
  const nodes = new Map();
  const node = selector => {
    if (!nodes.has(selector)) nodes.set(selector, {textContent: "", innerHTML: "", attributes: {}, style: {}, hidden: false, offsetWidth: 100, flags: {},
      classList: {toggle(name, value) { nodes.get(selector).flags[name] = value; }, add() {}, remove() {}},
      setAttribute(name, value) { this.attributes[name] = value; }, removeAttribute(name) { delete this.attributes[name]; },
      querySelector: child => node(child), getBoundingClientRect: () => ({left: 0, top: 0, width: 900, height: 260})});
    return nodes.get(selector);
  };
  const makeSeries = shift => ({bucketMinutes: 5, windowStart: new Date(shift).toISOString(), windowEnd: new Date(shift + 15 * 60000).toISOString(),
    points: [0, 1, 2].map(index => ({bucketStart: new Date(shift + index * 300000).toISOString(), totalTokens: 1000 * (index + 1), hasSamples: true, coverageState: "exact"}))});
  const state = {accountingMode: "exact", cacheProvenance: {}, historySeriesError: null, historyPlot: null};
  const context = {state, $: node, $$: () => [], historyGeometry: {width: 900, height: 260, left: 0, right: 900, top: 12, bottom: 218},
    selectedHistoryRange: () => ({key: "24", label: "24 小时", hours: 24, bucketMinutes: 5}), historyRangeRequestKey: () => "24",
    renderHistoryAxis: () => {}, escapeHtml: String, integer: {format: String}, formatInteger: value => String(value),
    formatHistoryTime: String, lastSuccessLabel: () => "test", first: makeSeries(0), second: makeSeries(300000), third: makeSeries(3600000)};
  runInNewContext(source + "\nrenderHistory(first); showHistoryHover({ point: state.historyPlot.points[1], pinned: true });", context);
  assert.equal(node("#history-y-unit").textContent, "Token/5 分钟");
  assert.equal((node(".chart-grid").innerHTML.match(/<line/g) || []).length, 5, "Horizontal lines only, one per value tick.");
  assert.match(node(".chart-grid").innerHTML, /class="baseline"/);
  const selected = state.historySelection.time;
  runInNewContext("renderHistory(second);", context);
  assert.equal(state.historySelection.time, selected, "The same bucket stays selected after the window slides.");
  assert.equal(node("#history-tooltip").hidden, false);
  runInNewContext("renderHistory(third);", context);
  assert.equal(state.historySelection, null, "A bucket that left the window is not replaced by another one.");
  console.log("PASS history shows its unit and baseline and keeps the selected bucket through a refresh");
}

// G18b seam: official polling and identical JSONL copies, no confirmed reset,
// three local window changes. The official curve is never broken by a local
// boundary, local boundaries are their own markers and never counted as resets.
{
  const dualDom = new Map();
  const dualNode = key => {
    if (!dualDom.has(key)) dualDom.set(key, {querySelector: dualNode, classList: {toggle() {}}, nextSibling: {}, style: {},
      setAttribute(name, value) { this[name] = value; }, removeAttribute(name) { delete this[name]; }, clientWidth: 900, offsetWidth: 155});
    return dualDom.get(key);
  };
  const minute = value => new Date(value * 60000).toISOString();
  const points = [];
  for (let time = 0; time <= 60; time += 5) {
    const window = time >= 45 ? 3 : time >= 30 ? 2 : time >= 15 ? 1 : 0;
    const used = (time - [0, 15, 30, 45][window]) * 2;
    for (const [source, seriesKey] of [["codex_app_server_v2", "account"], ["codex_jsonl", null]]) {
      points.push({windowName: "primary", source, seriesKey, observedAt: minute(time), usedPercent: used,
        remainingPercent: 100 - used, resetsAt: minute([15, 30, 45, 60][window])});
    }
  }
  const localBoundaries = [15, 30, 45].map(time => ({windowName: "primary", source: "codex_jsonl", observedAt: minute(time),
    previousObservedAt: minute(time - 5), beforeUsedPercent: 20, afterUsedPercent: 0}));
  const dualContext = {
    $: dualNode, escapeHtml: String, quotaSourceLabel: String, nonBlank: value => value || null,
    expandQuotaCoverage, localQuotaGapReadings, quotaHistoryHasGap, markServiceBreaks,
    integer: {format: String}, renderHistoryAxis() {}, quotaHistoryWindowLabel: String,
    quotaHistorySelectionRequestKey: () => "dual", quotaHistoryRangeSelection: () => ({label: "test"}),
    state: {quotaHistory: {windowStart: minute(0), windowEnd: minute(70), points, resetEvents: [], localBoundaries},
      quotaHistoryWindow: "primary", quotaHistorySnapshotRequestKey: "dual"},
  };
  runInNewContext(quotaRender + "\nrenderQuotaHistory();showQuotaHistoryPoint(state.quotaHistoryPlot[0]);", dualContext);
  assert.equal((dualNode(".quota-history-line").d.match(/M/g) || []).length, 1, "Local boundaries never break the official curve.");
  assert.equal(dualNode(".quota-reset-markers").innerHTML, "", "No account-confirmed reset is invented.");
  assert.equal((dualNode(".quota-local-markers").innerHTML.match(/<g /g) || []).length, 3);
  assert.equal((dualNode(".quota-local-points").innerHTML.match(/quota-local-point/g) || []).length, 3);
  assert.match(dualNode(".quota-local-points").innerHTML, /账户未核实/);
  assert.equal(dualNode(".quota-local-legend-item .quota-local-legend").nextSibling.textContent, "本机换窗 · 账户未核实");
  assert.equal(dualNode(".quota-reset-legend").nextSibling.textContent, "账户确认重置");
  assert.match(dualNode("#quota-history-badge").textContent, /当前官方连续系列/);
  assert.match(dualNode("#quota-history-meta").textContent, /0 次账户确认重置/);
  assert.match(dualNode("#quota-history-meta").textContent, /另有 3 次本机换窗（账户未核实，不计入重置）/);
  const reading = dualNode("#quota-history-tooltip").innerHTML;
  assert.match(reading, /当时报告的重置目标：/);
  assert.match(reading, /所选范围内其后未见账户确认重置/);
  assert.match(reading, /其后本机换窗：.* 至 .* 之间（账户未核实）/);
  assert.doesNotMatch(reading, /天前|天后|小时前|小时后/, "A historical reading never counts from now.");
  const realNow = Date.now;
  const before = reading;
  Date.now = () => realNow() + 86400000;
  runInNewContext("showQuotaHistoryPoint(state.quotaHistoryPlot[0]);", dualContext);
  Date.now = realNow;
  assert.equal(dualNode("#quota-history-tooltip").innerHTML, before, "Reading the same point a day later gives the same instants.");
  console.log("PASS dual-source quota keeps the official curve and resets, and shows local boundaries as their own unconfirmed markers");
}
// The three clocks in the r3 probe describe two successive resets, not two time zones.
{
  const observedBefore = "2026-12-11T10:44:00Z", detected = "2026-12-11T13:39:00Z",
    nextDetected = "2026-12-11T18:39:00Z", beforeTarget = "2026-12-11T13:37:00Z",
    nextTarget = "2026-12-11T18:37:00Z";
  const sample = (observedAt, resetsAt, usedPercent) => ({windowName: "primary",
    source: "codex_app_server_v2", seriesKey: "fixture", observedAt, resetsAt, usedPercent,
    remainingPercent: 100 - usedPercent});
  const resetEvent = observedAt => ({windowName: "primary", seriesKey: "fixture",
    observedAt, beforeUsedPercent: 15.6, afterUsedPercent: 0});
  const context = {...quotaContext, state: {...quotaContext.state, quotaHistory: {
    windowStart: observedBefore, windowEnd: "2026-12-11T19:00:00Z",
    points: [sample(observedBefore, beforeTarget, 4.8), sample(detected, nextTarget, 0), sample(nextDetected, null, 0)],
    resetEvents: [resetEvent(detected), resetEvent(nextDetected)],
  }}};
  const local = (value, withSeconds = false) => {
    const date = new Date(value);
    const two = number => String(number).padStart(2, "0");
    return `${date.getFullYear()}/${two(date.getMonth() + 1)}/${two(date.getDate())} ${two(date.getHours())}:${two(date.getMinutes())}`
      + (withSeconds ? `:${two(date.getSeconds())}` : "");
  };
  runInNewContext(quotaRender + "\nrenderQuotaHistory();showQuotaHistoryPoint(state.quotaHistoryPlot[0]);", context);
  const tooltip = getNode("#quota-history-tooltip");
  assert.ok(tooltip.innerHTML.includes(`当时报告的重置目标：${local(beforeTarget)}`));
  assert.ok(tooltip.innerHTML.includes(`下次确认重置：${local(detected)} 检出`));
  assert.ok(getNode(".quota-reset-markers").innerHTML.includes(`${local(detected, true)} 检出`));
  assert.ok(getNode(".quota-reset-points").innerHTML.includes(`${local(detected, true)} 检出`));
  runInNewContext("showQuotaHistoryPoint(state.quotaHistoryPlot[1]);", context);
  assert.ok(tooltip.innerHTML.startsWith(`<strong>${local(detected)} 观测 · 本地时间</strong>`));
  assert.match(tooltip.innerHTML, /本读数检出账户确认重置 · 已用 15\.6% → 0%/);
  assert.ok(tooltip.innerHTML.includes(`新窗报告的重置目标：${local(nextTarget)}`));
  assert.ok(tooltip.innerHTML.includes(`下次确认重置：${local(nextDetected)} 检出`));
  assert.doesNotMatch(tooltip.innerHTML, /分钟后|小时后|天后/);
  runInNewContext("showQuotaHistoryPoint(state.quotaHistoryPlot[2]);", context);
  assert.match(tooltip.innerHTML, /新窗未报告重置目标/);
  assert.match(tooltip.innerHTML, /所选范围内其后未见账户确认重置/);
  console.log("PASS history distinguishes this reset from the next target/detection in the same local time");
}
console.log("RESULT total=10 passed=10 failed=0");
