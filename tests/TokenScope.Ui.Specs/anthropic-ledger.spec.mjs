import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { runInNewContext } from "node:vm";
import * as t3 from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import * as quota from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import { ACCOUNT_LABELS } from "../../src/TokenScope.App/wwwroot/glance-shell.js";

const shared = { ...t3, ...quota, ACCOUNT_LABELS };

const source = await readFile(new URL("../../src/TokenScope.App/wwwroot/providers.js", import.meta.url), "utf8");
const common = source.slice(source.indexOf("function escapeHtml("), source.indexOf("// ---------------------------------------------------------------- switch"));
const claude = source.slice(source.indexOf("// ------------------------------------------------------------ Claude Code"),
  source.indexOf('document.addEventListener("visibilitychange"'));
const { claudeExactWindow, claudePoolRow, claudeCount, claudeExactTable, claudeBins, claudeBucketUsage } = runInNewContext(
  common + claude + "\n({claudeExactWindow, claudePoolRow, claudeCount, claudeExactTable, claudeBins, claudeBucketUsage})", { ...shared });

const now = Date.now();
const time = hours => new Date(now + hours * 3600000).toISOString();
const accountScope = "class";
const totals = { messages: 1, totalTokens: 0, subagentTokens: 0, subagentMessages: 0,
  inputTokens: 0, outputTokens: 0, cacheWrite5mTokens: 0, cacheWrite1hTokens: 0, cacheReadTokens: 0 };
const window = hours => ({ accountScope, scope: "main_and_subagents", status: "observed",
  from: time(-hours), generatedAt: time(0), to: time(0), totals, models: [{ model: "<fixture>", totals }] });
const data = { generatedAt: time(0), accountScope, rolling48HoursExact: window(48), rolling24HoursExact: window(24) };
for (const hours of [24, 48]) {
  const row = claudeExactWindow(data, hours);
  assert.equal(row.totals.totalTokens, 0);
  const invalid = changes => claudeExactWindow({ ...data, [`rolling${hours}HoursExact`]: { ...row, ...changes } }, hours);
  for (const change of [{ accountScope: "personal" }, { scope: "all" }, { from: time(-7) },
    { generatedAt: time(-1) }, { totals: null }, { status: "malformed" }]) {
    assert.ok(invalid(change).error);
  }
  for (const status of ["empty", "partial", "unavailable"]) {
    assert.equal(invalid({ status, totals: null, models: [] }).totals, null);
  }
  assert.equal(invalid({ status: "partial" }).totals.totalTokens, 0);
  const table = claudeExactTable(row.models.map(m => ({ ...m, hours })));
  assert.ok(table.includes("&lt;fixture&gt;"));
  const text = table.replace(/<[^>]*>/g, "");
  assert.ok(text.includes("0 / 0") && text.includes(hours + " 小时"));
}
assert.ok(claudeExactWindow({ ...data, rolling48HoursExact: null }, 48).error);
assert.equal(claudeCount(1256789123), "12.57 亿");
assert.equal(claudeCount(1256789123, true), "1,256,789,123");
assert.equal(claudeCount(12345345), "1,234.5 万");
const base = { limitScope: "five_hour", observedAt: time(-.01), capacityState:"active", fullPercent:100, resetsAt: time(1), state: "observed",
  percent: 0, source: "t3_provider_log" };
const pool = (changes, replayPending = false) => claudePoolRow({
  ...base, remainingPercent:100-(changes.percent ?? 0), ...changes }, { collectorState:"watching", replayPending });
// Only a current reading is what is left now. Any other is named as the last one, or as the one before the reset.
const isCurrent = /<b>余 /;
assert.doesNotMatch(pool({observedAt:time(-1)}),isCurrent);
assert.match(pool({observedAt:time(-1)}),/上次余 100% · 已用 0%.*读数 · 等新读数/s);
assert.doesNotMatch(pool({capacityState:"unverified"}),isCurrent);
assert.match(pool({capacityState:"unverified",remainingPercent:null}),/上次余 100% · 已用 0%.*读数 · 待核对/s);
assert.doesNotMatch(pool({capacityState:undefined,fullPercent:undefined}),isCurrent);
assert.match(pool({}), /<b>余 100%.*已用 0%/);
const idle = { source: "claude_config_cache", state: "no_reset", resetsAt: null, isActive: true, usedPercent: 0 };
assert.match(pool(idle), /<b>余 100%.*已用 0%/);
for (const change of [{ isActive: false }, { usedPercent: null }, { source: "t3_provider_log" },
  { percent: 10, usedPercent: 10 }, { observedAt: time(1) }, { observedAt: time(-1) }]) {
  assert.doesNotMatch(pool({ ...idle, ...change }), isCurrent);
}
assert.match(pool({ percent: 75.2 }), /<b>余 24.8%/);
assert.match(pool({ percent: 100 }), /<b>余 0%/);
for (const changes of [{ isActive: false }, { resetsAt: time(-1) }, { resetsAt: null },
  { state: "inactive" }, { state: "expired" }, { state: "no_reset" }, { percent: null }]) {
  assert.doesNotMatch(pool(changes), isCurrent);
}
for (const changes of [{ isActive: false }, { state: "inactive" }, { percent: null }]) assert.doesNotMatch(pool(changes), /余 /);
assert.match(pool({ resetsAt: time(-1) }), /已重置，等新读数 · 重置前余 100%/);
assert.match(pool({}, true), /上次余 100%.*待核对/s);
assert.doesNotMatch(claudePoolRow(base, { collectorState:"degraded" }), /余 /);
assert.match(pool({ limitScope: "weekly_scoped", scopeModel: "Fable", percent: 50 }), /Fable 7 天额度.*余 50%/);
assert.match(pool({ state: "missing_percent", percent: null }), /已用未报告/);
// The server's buckets stand on the clock.
const whole = Math.floor(now / 3600000) * 3600000, mark = hours => new Date(whole + hours * 3600000).toISOString();
const bins = claudeBins({ start:mark(-3), end:mark(0), bucketMinutes:60, series:[
  { label:"first", points:[{bucketStart:mark(-3), totalTokens:0}, {bucketStart:mark(-1), totalTokens:11}] },
  { label:"second", points:[{bucketStart:mark(-1), totalTokens:9}] },
], windows:[{start:mark(-3),end:mark(0),officialBounds:true,limitHitAt:mark(-.5)}] });
assert.deepEqual(Array.from(bins, b => b.total), [0, null, 20]);
assert.equal(bins[1].rows.length,0);
assert.equal(bins[2].events.length,2);
assert.match(bins[2].events.join(" "), /触顶.*重置/);
const dense = claudeBins({start:mark(-1), end:mark(0), bucketMinutes:15, series:[
  {label:"one", points:[{bucketStart:mark(-1), totalTokens:400, messages:3}, {bucketStart:mark(-.75), totalTokens:0, messages:1},
    {bucketStart:mark(-.25), totalTokens:0, messages:2}]},
  {label:"two", points:[{bucketStart:mark(-1), totalTokens:200, messages:2}, {bucketStart:mark(-.25), totalTokens:null, messages:1}]},
],windows:[{start:mark(-5.4),end:mark(-.4),officialBounds:true}]});
assert.deepEqual(Array.from(dense,b=>claudeBucketUsage(b,now)),
  ["已记录 600 Token · 5 次调用","已记录 0 Token · 1 次调用","未记录响应","部分已记 0 Token · 3 次调用"]);
assert.match(dense[2].events[0],/记录的重置时间/);
assert.equal(claudeBucketUsage(dense[2],whole-3600000),"尚未到达");

// During replay, the backend can legitimately return no active block plus
// default zeros from local budgeting. These aren't evidence of an idle pool.
const panel = {querySelector:()=>null}, badge = {};
const draw = runInNewContext(common + claude + "\nrenderClaudeWindow", {
  ...shared, document: {querySelectorAll:()=>[]},
  $:selector=>selector==="#claude-block"?panel:selector==="#claude-block-badge"?badge:{},
});
const budget = {generatedAt:time(0),budgets:{fiveHourUsd:120,weeklyUsd:500},collector:{transcriptScanPending:true},canCalibrateAccount:true,
  activeBlock:null, desktopQuota:{observedAt:time(-1),sevenDayPercent:22}, models:[{model:"demo",label:"示例模型"}],
  fiveHour:{capacityUsd:120,capacitySource:"budget",usedPercent:0,remainingUsd:120,usedTokens:0,usedUsd:0},
  weekly:{capacityUsd:500,usedPercent:.02,usedTokens:456,usedUsd:.1}};
draw(budget);
assert.match(badge.textContent,/回放中/);
assert.match(panel.innerHTML,/5 小时窗口待核对/);
assert.match(panel.innerHTML,/近 7 天 · 本机周预算.*已读金额占上限 &lt;0\.1%/);
assert.match(panel.innerHTML,/7 天额度已用\s*<strong>22%/);
assert.doesNotMatch(panel.innerHTML,/预计耗尽|按本窗用量推算|预计可用时长/);
assert.doesNotMatch(panel.innerHTML,/无活跃窗口|未记录进行中的|已用 &lt;0\.1%|当前没有消耗|100%/);
draw({...budget,weekly:{...budget.weekly,usedTokens:0,usedUsd:0},collector:{state:"catching_up",lastScanAt:null}});
assert.match(panel.innerHTML,/本机周预算.*占比待核对/);
draw({...budget,activeBlock:{start:time(-2),end:time(3)},fiveHour:{...budget.fiveHour,usedTokens:12345,usedUsd:12,usedPercent:10,costPerHour:0}});
assert.match(panel.innerHTML,/已读金额占预算[\s\S]*10%[\s\S]*12,345/);
assert.doesNotMatch(panel.innerHTML,/当前没有消耗|API 等价消耗为零|无活跃窗口/);
draw({...budget,collector:{transcriptScanPending:false},quotaSummary:{replayPending:true}});
assert.doesNotMatch(badge.textContent,/回放中/);
assert.match(panel.innerHTML,/本机未记录进行中的 5 小时窗口/);

// Chrome can adjust a synthetic touch click to an adjacent SVG mark. The
// pointer release remains at the physical contact, and wins over that click.
const listeners = {}, selection = [];
const plot = { getBoundingClientRect:()=>({left:0,width:240}), addEventListener:(type,fn)=>{listeners[type]=fn;} };
runInNewContext(claude + `
  claudeChart = { start:0, end:96, bins:Array.from({length:96},(_,i)=>({end:i+1})) };
  selectClaudeBucket = index => selection.push(index);
  initializeClaudeTimeline();
`, { $:()=>plot, selection });
const event=(type,x)=>({pointerType:type,isPrimary:true,clientX:x,target:{closest:()=>plot}});
listeners.pointerup(event("touch",231.25));
listeners.click(event("touch",235));
assert.deepEqual(selection,[92]);
listeners.pointermove(event("mouse",236.25));
assert.deepEqual(selection,[92,94]);

// Stop at the network boundary. Only a direct T3 return may reuse its right edge;
// a regular read keeps that interval moving, and a new visit resets to local days.
const queries = [];
const state = { provider:"claude", claudeRequest:0, claudeAccount:"current" };
const refresh = runInNewContext(claude + "\nrefreshClaude", {
  ...shared, providerState:state, viewMode:"full", URLSearchParams, document:{hidden:false}, setTimeout(){}, clearTimeout(){}, readToken:()=>true,
  $:()=>({setAttribute(){}}), lastReplies:null, t3Dashboard:{claudeOverlapParams:()=>({tz:"America/New_York",range:"48h",overlapTo:time(-1)})},
  api:uri=>{ queries.push(new URL(uri,"http://localhost").searchParams); return new Promise(()=>{}); },
});
void refresh({force:true,fromT3:true});
void refresh();
state.claudeRequest++;
void refresh({force:true});
assert.deepEqual(queries.map(q=>q.get("range")),["48h","48h","7d"]);
assert.deepEqual(queries.map(q=>q.get("overlapTo")),[time(-1),null,null]);
assert.equal(queries[2].get("tz"),Intl.DateTimeFormat().resolvedOptions().timeZone);
console.log("PASS Anthropic: scoped usage, pools, independent replay, estimated budget, bucket coverage, shifted touch click and T3 handoff");
