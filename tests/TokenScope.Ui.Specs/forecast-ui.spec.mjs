import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { runInNewContext, Script } from "node:vm";
import * as capacity from "../../src/TokenScope.App/wwwroot/openai-capacity.js";
import { createCapacityHarness, createCodexFixture, createHistoryMix, createMeteredQuote,
  createRing, sharedModules as shared, MockElement as Element, DEFAULT_FIXED_NOW as now,
  HOUR_MS as hour, stampFrom, bounds, headline, comparison, panel, support, table, overlay,
  rowMarkup, disclosureMarkup } from "./helpers/capacity-harness.mjs";

const source = name => readFile(new URL("../../src/TokenScope.App/wwwroot/" + name, import.meta.url), "utf8");
const [providers, app, index] = await Promise.all(["providers.js","app.js","index.html"].map(source));
function section(file, start, end) {
  const from = file.indexOf(start), to = file.indexOf(end,from);
  assert.ok(from >= 0 && to > from, "Missing source section " + start + " … " + end);
  return file.slice(from,to);
}

const stamp = (delta = 0) => stampFrom(now,delta);
const unavailable = detail => ({unavailable:true,reasonCode:"observations_missing",detail});
const tick = () => new Promise(resolve => setImmediate(resolve));
const sol = "gpt-6.2-sol", astra = "gpt-6.3-astra";
const route = "/api/v1/analytics/quota-forecast?provider=codex";
const rates = h => h.node("#quota-rate-observations").innerHTML;
const badge = h => h.node("#model-forecast-badge").textContent;

function harness(t,view = "full") {
  const h = createCapacityHarness(view);
  t.after(()=>h.dispose());
  t.mock.method(Date,"now",h.now);
  assert.equal(h.providerState.provider,"codex");
  return h;
}

// These native views and clipboard handler are outside the shared harness's public test API.
const views = new Script(providers.slice(0,providers.indexOf('document.addEventListener("visibilitychange"'))
  .replace(/^import .+;\r?\n/gm,"") + "\n({ledgerTime,ledgerMarkup,renderClaudeWindow,copyBalance,liveDifference})",
  {filename:"providers.js"});
function providerViews(h,clipboard) {
  return views.runInNewContext({...shared,watchBuild:()=>()=>{},document:h.document,liveQuota:h.liveQuota,
    navigator:{clipboard},Date:class extends Date {constructor(...args){super(...(args.length ? args : [h.now()]));}}});
}

function fixture(changes = {}) {
  const data = createCodexFixture({source:"codex_app_server_v2",observedAt:stamp(-120000),
    remainingPercent:40,usedPercent:60,...changes});
  data.generatedAt = stamp(-1000);
  data.capacity.models = [
    {modelId:sol,basisText:"Sol 标准费率",fullTokens:bounds(20000000),remainingTokens:bounds(8000000)},
    {modelId:astra,basisText:"Astra 标准费率",fullTokens:bounds(50000000),remainingTokens:bounds(20000000)},
    {modelId:"unpriced",basisText:"未收录标准档费率",fullTokens:null,remainingTokens:null},
  ];
  return data;
}

function row(h,id) {
  const markup = rowMarkup(table(h),id);
  assert.ok(markup,"Expected a model row for " + id);
  return markup;
}

function headers(h) {
  const names = [...table(h).matchAll(/<th scope="col" role="columnheader">([^<]+)/gu)].map(m=>m[1]);
  assert.equal(names.length,4);
  return names;
}

test("the live endpoint separates the official reading, four-column comparison and billing evidence", async t => {
  const h = harness(t), d = fixture();
  await h.request(d);
  assert.deepEqual(h.requested,[[route,"no-store"]]);
  assert.equal(h.providerState.forecast,d);
  assert.match(headline(h),/官方剩余 40%[\s\S]*5 小时额度[\s\S]*下次重置/u);
  assert.doesNotMatch(headline(h),/<table|实账|data-copy-balance/u);
  assert.doesNotMatch(comparison(h),/官方剩余|下次重置|付费余额|本窗实账/u);
  assert.match(support(h),/付费余额[\s\S]*来源、费率与实账/u);
  assert.deepEqual(headers(h),["模型","整轮可用","剩余可用","余量区间"]);
  const rows = [...table(h).matchAll(/<tr role="row" class="[^"]+">([\s\S]*?)<\/tr>/gu)];
  assert.equal(rows.length,3);
  for (const [,html] of rows) {
    assert.match(html,/<th scope="row" role="rowheader"><strong tabindex="0" data-model-reading=/u);
    assert.equal(html.match(/<td role="cell"/gu).length,3);
    assert.deepEqual([...html.matchAll(/data-cap-label="([^"]+)"/gu)].map(m=>m[1]),headers(h).slice(1,3));
  }
});

test("mutually exclusive shared-pool quotes keep unused and unpriced models visible without adding balances", async t => {
  const h = harness(t);
  await h.request(fixture());
  assert.match(comparison(h),/共享额度，各行不可相加/u);
  assert.match(row(h,sol),/20,000,000 Token[\s\S]*8,000,000 Token/u);
  assert.match(row(h,astra),/50,000,000 Token[\s\S]*20,000,000 Token/u);
  assert.equal(row(h,"unpriced").match(/未换算 Token/gu).length,2);
  assert.match(row(h,"unpriced"),/未收录标准档费率/u);
  assert.equal(headline(h).match(/class="balance-feature /gu).length,2);
  assert.doesNotMatch(panel(h),/70,000,000|28,000,000|7,000\.00 万|2,800\.00 万|NaN|Infinity|undefined/u);
});

test("precise bounds remain readable by touch, keyboard and screen reader when compact units would round", async t => {
  const h = harness(t), d = fixture();
  d.capacity.models[0].fullTokens = bounds(20000001,20000002);
  d.capacity.models[0].remainingTokens = bounds(8000001,null);
  await h.request(d);
  const html = row(h,sol);
  assert.match(html,/title="20,000,001 – 20,000,002" data-low="20000001" data-high="20000002">20,000,001 – 20,000,002</u);
  assert.match(html,/<summary aria-label="剩余可用 ≥ 8,000,001 Token，查看精确值与计费依据">/u);
  assert.match(html,/title="≥ 8,000,001" data-low="8000001" data-high="">≥ 800\.00 万/u);
  assert.match(html,/balance-precision"><b>≥ 8,000,001 Token<\/b>/u);
  assert.match(comparison(h),/≥ 表示下界/u);
});

test("zero lower bounds are distinct from exhausted quotes and missing prices", async t => {
  const h = harness(t), d = fixture();
  d.capacity.models[0].remainingTokens = bounds(0,27890);
  d.capacity.models[1].remainingTokens = bounds(0,null);
  await h.request(d);
  assert.match(row(h,sol),/0 – 27,890 Token/u);
  assert.match(row(h,astra),/≥ 0 Token/u);
  assert.doesNotMatch(row(h,"unpriced"),/0 Token|data-low|data-high/u);
  assert.doesNotMatch(panel(h),/已用完|官方剩余 0%/u);
});

test("a confirmed exhaustion shows zero and leaves a model without evidence unconverted", async t => {
  const h = harness(t), d = fixture({phase:"exhausted",remainingPercent:0,usedPercent:100});
  for (const item of d.capacity.models.slice(0,2)) item.remainingTokens = bounds(0);
  await h.request(d);
  assert.match(headline(h),/官方剩余 0%/u);
  assert.match(row(h,sol),/data-low="0" data-high="0">0<\/strong>[\s\S]*已用完/u);
  assert.match(row(h,astra),/<b>0 Token<\/b>/u);
  assert.doesNotMatch(row(h,"unpriced"),/0 Token|已用完/u);
  assert.doesNotMatch(panel(h),/约 0|NaN|Infinity/u);
});

test("a real unused window with no conversion evidence reports only its official 100%", async t => {
  const h = harness(t), d = fixture({remainingPercent:100,usedPercent:0});
  d.capacity.models = [];
  await h.request(d);
  assert.match(headline(h),/官方剩余 100%/u);
  assert.equal(badge(h),"仅官方百分比");
  assert.match(table(h),/colspan="4">未返回按模型容量/u);
  assert.doesNotMatch(panel(h),/0 Token|data-low=|已用完/u);
});

test("an unanchored window retains its own observation and zero used without implying full availability", async t => {
  const h = harness(t), d = fixture({windowKey:null,resetsAt:null,phase:"no_window",remainingPercent:null,usedPercent:0});
  d.capacity.models = [];
  d.capacity.basisText = "未给出重置时间。";
  d.unanchoredWindows = [d.window];
  await h.request(d);
  assert.equal(badge(h),"官读缺重置时刻");
  assert.match(comparison(h),/未给出重置时间。[\s\S]*5 小时额度 · 缺重置时刻[\s\S]*已用 0%/u);
  assert.ok(comparison(h).includes(h.formatClock(d.window.observedAt)));
  assert.doesNotMatch(panel(h),/官方剩余|100%|data-low=/u);
});

test("a missing window and a failed initial read leave four accessible columns and distinct explanations", async t => {
  const h = harness(t), d = fixture({windowKey:null,resetsAt:null,phase:"no_window",remainingPercent:null,usedPercent:null});
  d.capacity.models = [];
  const stalled = h.defer(), pending = h.refreshForecast();
  assert.match(table(h),/colspan="4">正在读取容量/u);
  const names = headers(h);
  stalled.fail(500);
  await pending;
  assert.match(headline(h),/容量读取失败[\s\S]*data-retry-forecast/u);
  assert.match(table(h),/colspan="4">按模型容量未读取/u);
  assert.deepEqual(headers(h),names);
  await h.request(d);
  assert.equal(badge(h),"未读到官方窗口");
  assert.deepEqual(headers(h),names);
  assert.doesNotMatch(panel(h),/读取失败|剩余 0%|剩余 100%/u);
});

test("model labels, gap details, quote identifiers and price links are safe in their rendered contexts", async t => {
  const h = harness(t), d = fixture();
  d.models[0].label = '<Sol & "pro">';
  d.models[0].price.url = "javascript:alert(1)";
  d.capacity.models[2].modelId = 'missing"><script>';
  d.capacity.models[2].basisText = "<unknown>";
  d.diagnostics.sourceGaps = ["缺 <rollout> & server"];
  await h.request(d);
  assert.match(panel(h),/&lt;Sol &amp; &quot;pro&quot;&gt;/u);
  assert.match(table(h),/data-model-reading="missing&quot;&gt;&lt;script&gt;"[\s\S]*&lt;unknown&gt;/u);
  assert.match(support(h),/缺 &lt;rollout&gt; &amp; server/u);
  assert.doesNotMatch(panel(h)+support(h),/<Sol|<script>|<unknown>|<rollout>|javascript:/u);
});

test("a retired codex-joint-c1 reply cannot become a current reading, even when its scope matches", async t => {
  const h = harness(t), legacy = fixture();
  delete legacy.capacity;
  legacy.quality.methodVersion = "codex-joint-c1";
  legacy.models = [{modelId:"legacy-only",remainingTokens:{value:777777},joint:{targets:{}}}];
  legacy.credits.balance = "12345.987";
  assert.match(capacity.capacityPayloadProblem(legacy),/新版可用容量/u);
  await h.request(legacy);
  assert.equal(h.providerState.forecast,null);
  assert.equal(h.providerState.forecastSuccess,null);
  assert.equal(h.providerState.shownReading,null);
  assert.equal(h.providerState.shownModels,null);
  assert.match(headline(h),/接口未返回新版可用容量（v1）/u);
  assert.doesNotMatch(panel(h)+support(h),/官方剩余|legacy-only|777777|12345\.987|data-copy-balance/u);
  const good = fixture();
  await h.request(good,{manual:true});
  assert.equal(h.providerState.forecast,good);
  assert.match(headline(h),/官方剩余 40%/u);
  assert.equal(h.providerState.forecastError,null);
});

for (const [name,change] of [
  ["missing capacity version", d=>delete d.capacity.version],
  ["a string instead of version 1", d=>d.capacity.version="1"],
  ["a foreign provider", d=>d.provider="claude"],
  ["an unsupported envelope", d=>d.schemaVersion=3],
  ["an invalid generation time", d=>d.generatedAt="missing"],
  ["a duplicate model", d=>d.capacity.models.push({...d.capacity.models[0]})],
  ["an inverted interval", d=>d.capacity.models[0].fullTokens=bounds(500,499)],
  ["a negative bound", d=>d.capacity.models[0].remainingTokens=bounds(-1,30)],
  ["a missing model basis", d=>d.capacity.models[0].basisText=" "],
  ["a broken tariff matrix", d=>d.capacity.models[0].byPrice={input:{unitsPerMillion:0}}],
  ["a mismatched binding", d=>d.binding.windowKey="other"],
  ["a different account on the selected window", d=>d.windows[0].accountKey="scope-b"],
  ["an unverified account source on the selected window", d=>d.windows[0].accountKeySource=null],
  ["a different plan", d=>d.windows[0].plan="plus"],
  ["a different quota limit", d=>d.windows[0].limitId="different"],
  ["a weekly window substituted for five hours", d=>d.windows[0].windowMinutes=10080],
  ["a secondary window substituted for primary", d=>d.windows[0].windowName="secondary"],
  ["a different reset instant", d=>d.windows[0].resetsAt=stamp(hour+1)],
  ["a different remaining percentage", d=>d.windows[0].remainingPercent=39],
  ["a percentage outside the scale", d=>d.window.remainingPercent=d.windows[0].remainingPercent=101],
]) {
  test("rejects " + name + " without replacing the last accepted reply", async t => {
    const h = harness(t), good = fixture(), bad = fixture();
    await h.request(good);
    const before = table(h);
    bad.generatedAt = stamp();
    bad.credits.balance = "99999.123";
    bad.capacity.models[0].remainingTokens = bounds(3333333);
    assert.equal(capacity.capacityPayloadProblem(bad),null);
    change(bad);
    const error = capacity.capacityPayloadProblem(bad);
    assert.ok(error);
    await h.request(bad);
    assert.equal(h.providerState.forecastError,error);
    assert.equal(h.providerState.forecast,good);
    assert.equal(table(h),before);
    assert.match(support(h),/上次付费余额[\s\S]*data-copy-balance="27233\.7413390000"/u);
    assert.doesNotMatch(panel(h)+support(h),/99999\.123|3,333,333/u);
  });
}

test("a new official figure and candidate diagnostics cannot substitute for actual paired usage or charges", async t => {
  const h = harness(t), d = fixture();
  d.ruler = {pairedTokens:9000000,pairedPoints:3,pairedUnits:720,
    pairedTokensByModel:[{model:sol,tier:"standard",tokens:9000000}]};
  d.models[0].recent = {calls:5,tokens:654321,units:12,wall60m:{tokensPerHour:900,unitsPerHour:2},
    wall24h:{tokensPerHour:500,unitsPerHour:1}};
  d.diagnostics.modelCosts = [{modelId:sol,tokens:2345,calls:4,includedUnits:5,paidCredits:8,apiUsd:.25}];
  d.diagnostics.balanceCheck = {from:stamp(-hour),to:stamp(-1000),netDecrease:4,paidScenario:8,increases:0,decreases:2};
  await h.request(d);
  assert.match(support(h),/本窗已配对 · 9,000,000 Token \/ 3 个百分点 · 同段 720 套餐单位/u);
  assert.match(support(h),/24 小时 654,321 Token · 12 套餐单位[\s\S]*近 60 分钟 900 Token\/h[\s\S]*近 24 小时 500 Token\/h/u);
  assert.match(support(h),/付费余额对账[\s\S]*官读净扣减 4 credits[\s\S]*按付费价卡 8 credits/u);
  assert.match(support(h),/本窗实账[\s\S]*2,345 Token · 4 笔 · 套餐 5 单位 · 按付费价折合 8 credits · API 等价 \$0\.25/u);
  const before = [panel(h),support(h),rates(h)];
  const changed = structuredClone(d);
  changed.quality.candidates = [{modelId:sol,k:0.89,status:"candidate",candidateMape:27}];
  changed.quality.promoted = [{modelId:astra,k:0.53}];
  changed.ruler.changeCandidate = {text:"试算候选",unitsPerPoint:{value:99999}};
  changed.ruler.joint = {status:"optimal",targets:{remainingTokens:{value:111111}}};
  changed.window.localReserve = {calls:99999,units:88888};
  changed.models[0].remainingTokens = {value:777777};
  changed.models[0].scenarios = [{remainingTokens:{value:555555}}];
  await h.request(changed);
  assert.equal(h.providerState.forecast,changed);
  assert.deepEqual([panel(h),support(h),rates(h)],before);
  assert.doesNotMatch(panel(h),/654,321|2,345|9,000,000|试算候选/u);
});

test("sums of plan units are rounded on the page and keep their exact figure under the pointer", async t => {
  const h = harness(t), d = fixture();
  d.ruler = {pairedTokens:9000000,pairedPoints:3,pairedUnits:29693.87138};
  d.diagnostics.modelCosts = [{modelId:sol,tokens:2345,calls:4,includedUnits:247.7709675,paidCredits:3.14159,apiUsd:.25}];
  await h.request(d);
  assert.match(support(h),/同段 <span title="29,693\.87138">29,694<\/span> 套餐单位/u);
  assert.match(support(h),/套餐 <span title="247\.7709675">248<\/span> 单位 · 按付费价折合 <span title="3\.14159">3\.14<\/span> credits/u);
});

test("unsettled work is disclosed once without another deduction from reported balances", async t => {
  const h = harness(t), d = fixture();
  d.window.unsettled = {from:stamp(-120000),through:stamp(-2000),calls:3,tokens:321,units:null,unpricedTokens:123};
  d.diagnostics.unknownTierTokens = 0;
  d.diagnostics.unpricedTokens = 99;
  await h.request(d);
  assert.match(headline(h),/官方剩余 40%/u);
  assert.match(row(h,sol),/8,000,000 Token/u);
  assert.match(support(h),/另有 3 笔本机记录待核对，未再次扣减/u);
  assert.match(support(h),/本机未结算[\s\S]*321 Token · 套餐单位 未报告[\s\S]*未定价 123 Token/u);
  assert.match(support(h),/未知档 0 Token · 未定价 99 Token/u);
  assert.doesNotMatch(panel(h),/未结算|未定价 123|未知档/u);
});

for (const allowed of [true,false]) {
  test(allowed ? "copy writes the full unrounded credit string" : "clipboard denial leaves the exact amount for manual copy", async t => {
    const h = harness(t), d = fixture(), copied = [];
    await h.request(d);
    const button = new Element(), label = new Element();
    const raw = support(h).match(/data-copy-balance="([^"]+)"/u)[1];
    assert.equal(raw,d.credits.balance);
    assert.ok(support(h).includes('aria-label="复制余额原值 '+raw+' credits"'));
    assert.match(support(h),/27,233\.74 credits/u);
    button.dataset.copyBalance = raw;
    button.isConnected = true;
    button.selectors.set("span",[label]);
    const clipboard = {async writeText(value) { copied.push(value); if (!allowed) throw Error("denied"); }};
    await providerViews(h,clipboard).copyBalance(button);
    assert.deepEqual(copied,[d.credits.balance]);
    assert.equal(label.textContent,allowed ? "已复制" : "请手动复制："+raw);
    assert.equal(h.node("#forecast-announcement").textContent,allowed ? "OpenAI · 余额已复制" : "OpenAI · 余额需手动复制");
  });
}

test("zero credit is copyable, missing, unlimited and malformed balances are not", async t => {
  const h = harness(t), d = fixture();
  await h.request({...d,credits:{balance:"0.000000"}});
  assert.match(support(h),/data-copy-balance="0\.000000"[\s\S]*0\.00 credits/u);
  for (const [credits,expected] of [[{hasCredits:false},/无余额/u],[{unlimited:true},/余额不限量/u],
    [{balance:'9" onclick="bad'},/未返回余额读数/u],[{},/未返回余额读数/u]]) {
    await h.request({...d,credits});
    assert.match(support(h),expected);
    assert.doesNotMatch(support(h),/data-copy-balance|onclick=/u);
  }
});

function machineLedger() {
  return {scope:"local_all_accounts",from:stamp(-24*hour),to:stamp(),models:[
    {modelId:"machine <A>",tokens:800000,calls:63,subagentTokens:200000},
    {modelId:null,tokens:0,calls:1,subagentTokens:0},
  ]};
}

for (const first of ["ledger","forecast"]) {
  test("empty model results preserve independent usage when the " + first + " arrives first", async t => {
    const h = harness(t), d = fixture(), ledger = machineLedger();
    d.capacity.models = [];
    if (first === "ledger") h.acceptUsageLedger(ledger);
    await h.request(d);
    if (first === "forecast") h.acceptUsageLedger(ledger);
    assert.match(support(h),/整机精确账 · 全部账户[\s\S]*machine &lt;A&gt;[\s\S]*800,000 Token · 63 笔 · 其中子代理 200,000 Token/u);
    assert.match(support(h),/模型未归属[\s\S]*0 Token · 1 笔/u);
    assert.equal(support(h).match(/machine &lt;A&gt;/gu).length,1);
    assert.match(table(h),/未返回按模型容量/u);
    assert.doesNotMatch(panel(h)+rates(h),/machine|800,000|模型未归属/u);
    await h.request(fixture());
    assert.match(support(h),/machine &lt;A&gt;/u);
    assert.match(row(h,sol),/8,000,000 Token/u);
    assert.doesNotMatch(panel(h),/machine|800,000/u);
  });
}

test("ledger updates require all-account scope, an ordered interval and an advancing end time", t => {
  const h = harness(t), ledger = machineLedger();
  h.acceptUsageLedger(ledger);
  for (const changes of [{scope:"current",to:stamp(1)},{from:stamp(2),to:stamp(1)},{to:stamp(-1)},
    {to:stamp()},{to:stamp(1),models:null}]) {
    h.acceptUsageLedger({...ledger,models:[],...changes});
    assert.equal(h.providerState.usageLedger,ledger);
    assert.match(support(h),/800,000 Token/u);
  }
  h.acceptUsageLedger({...ledger,models:[],to:stamp(1)});
  assert.match(support(h),/本机未记录正增量/u);
  assert.doesNotMatch(support(h),/800,000 Token/u);
  assert.equal(h.providerState.forecast,null);
  assert.equal(h.requested.length,0);
});

test("a timeout retains the original evidence clock, rate, copy value and machine ledger through retry", async t => {
  const h = harness(t), d = fixture();
  await h.request(d);
  const original = [table(h),rates(h)];
  h.acceptUsageLedger(machineLedger());
  h.clock(now+200000);
  const read = h.defer(), pending = h.refreshForecast();
  read.reject(Object.assign(new Error("timeout"),{name:"AbortError"}));
  await pending;
  assert.match(headline(h),/容量请求超时[\s\S]*上次成功[\s\S]*data-retry-forecast/u);
  assert.ok(support(h).includes(h.formatClock(d.generatedAt)+" 的读数"));
  assert.match(support(h),/上次付费余额[\s\S]*data-copy-balance="27233\.7413390000"[\s\S]*整机精确账/u);
  assert.deepEqual([table(h),rates(h)],original);
  assert.doesNotMatch(panel(h),/800,000|machine/u);
  const next = fixture({observedAt:stamp(179000)});
  next.generatedAt = stamp(180000);
  next.credits.balance = "1111.2222";
  await h.request(next,{manual:true});
  assert.equal(h.providerState.forecastFailures,0);
  assert.match(support(h),/data-copy-balance="1111\.2222"[\s\S]*整机精确账/u);
  assert.doesNotMatch(panel(h)+support(h),/上次付费|27233|超时|data-retry-forecast/u);
});

test("an inaccessible service offers recovery without attributing local totals to a missing account", async t => {
  const h = harness(t);
  h.acceptUsageLedger(machineLedger());
  await h.fail(404);
  assert.match(headline(h),/本机服务未提供新版可用容量/u);
  await h.fail(401);
  assert.match(headline(h),/实例已结束，请从托盘重新打开/u);
  h.setToken("");
  await h.refreshForecast();
  assert.equal(h.requested.length,2);
  assert.match(headline(h),/请从系统托盘重新打开仪表盘/u);
  assert.match(support(h),/整机精确账[\s\S]*800,000 Token/u);
  assert.doesNotMatch(panel(h),/800,000|官方剩余|整机精确账/u);
  assert.doesNotMatch(support(h),/付费余额|本窗实账|data-copy-balance/u);
});

test("one persistent status region owns announcements, outside all three redrawn areas", () => {
  function tag(id) {
    const tags = [...index.matchAll(/<[^>]+\bid="([^"]+)"[^>]*>/gu)].filter(m=>m[1]===id);
    assert.equal(tags.length,1,id);
    return tags[0][0];
  }
  const live = tag("forecast-announcement");
  assert.match(live,/role="status"/u);
  assert.match(live,/aria-live="polite"/u);
  assert.match(live,/aria-atomic="true"/u);
  assert.equal(live.match(/aria-live=/gu).length,1);
  for (const id of ["model-forecast-panel","model-comparison","capacity-support"]) {
    assert.doesNotMatch(tag(id),/aria-live|role="status"/u);
  }
});

test("routine refreshes stay silent, with one announcement per error, manual retry, recovery or changed identity", async t => {
  const h = harness(t), d = fixture(), events = [];
  Object.defineProperty(h.node("#forecast-announcement"),"textContent",{set:value=>events.push(value)});
  await h.request(d);
  await h.request({...d,generatedAt:stamp()});
  h.renderForecast();
  assert.deepEqual(events,["OpenAI · 5 小时额度 · 容量已更新"]);
  await h.fail(500);
  await h.fail(500);
  assert.equal(events.length,2);
  assert.match(events[1],/容量读取失败/u);
  await h.request({...d,generatedAt:stamp()},{manual:true});
  assert.equal(events.length,4);
  assert.match(events[2],/正在重试容量/u);
  assert.equal(events[3],events[0]);
  h.renderForecast();
  h.announceForecast(d,null,"",false,true);
  assert.equal(events.length,4);
  const next = fixture({accountKey:"scope-b",windowKey:"pool-b"});
  h.announceForecast(next,null,"",false,true);
  h.announceForecast(next,null,"",false,true);
  assert.equal(events.length,5);
  assert.equal(events[4],events[0]);
  assert.doesNotMatch(panel(h)+support(h),/aria-live|role="status"/u);
});

test("keyboard retry keeps focus while busy and moves back to the card on recovery", async t => {
  const h = harness(t), root = h.node("#model-forecast-panel"), retry = new Element();
  await h.fail(500);
  retry.matches = selector => selector === "[data-retry-forecast]";
  retry.closest = selector => selector.includes("#model-forecast-panel") ? root : null;
  root.selectors.set("[data-retry-forecast]",[retry]);
  h.document.activeElement = retry;
  const read = h.defer(), pending = h.refreshForecast({manual:true});
  assert.match(headline(h),/data-retry-forecast aria-disabled="true">正在重试/u);
  assert.equal(retry.focused.preventScroll,true);
  for (const node of [root,h.node("#model-comparison")]) assert.equal(node.getAttribute("aria-busy"),"true");
  root.selectors.delete("[data-retry-forecast]");
  read.finish(fixture());
  await pending;
  assert.equal(root.focused.preventScroll,true);
  for (const node of [root,h.node("#model-comparison")]) assert.ok(!node.attributes.has("aria-busy"));
  assert.doesNotMatch(headline(h),/data-retry-forecast/u);
});

test("only the focused quote stays open when the same pool receives a new reading", async t => {
  const h = harness(t), root = h.node("#model-comparison"), detail = new Element(), summary = new Element();
  await h.request(fixture());
  const key = sol+":oa-cap-bound:剩余可用";
  detail.dataset.quote = key;
  detail.closest = ()=>null;
  detail.selectors.set("summary",[summary]);
  root.selectors.set(".balance-reading[open]",[detail]);
  root.selectors.set(".balance-reading",[detail]);
  summary.closest = sel=>sel===".balance-reading" ? detail : sel.includes("#model-comparison") ? root : null;
  summary.matches = ()=>false;
  h.document.activeElement = summary;
  const next = fixture({observedAt:stamp(-20000)});
  next.capacity.models[0].remainingTokens = bounds(7999999);
  await h.request(next);
  assert.equal(summary.focused.preventScroll,true);
  assert.match(disclosureMarkup(table(h),key),/ open>[\s\S]*7,999,999 Token/u);
  assert.equal(table(h).match(/data-quote="[^"]+" open>/gu).length,1);
});

test("changing tariff redraws exact model quotes without changing the official reading, paid balance or actual costs", async t => {
  const h = harness(t), d = fixture(), select = new Element();
  const unit = (unitsPerMillion,n)=>({unitsPerMillion,fullTokens:bounds(n),remainingTokens:bounds(n*0.4)});
  d.capacity.models[0].byPrice = {input:unit(5,1000),cached:unit(2.5,2000),output:unit(10,500)};
  d.diagnostics.modelCosts = [{modelId:sol,tokens:9050,calls:2,includedUnits:4,paidCredits:7,apiUsd:.055}];
  h.node("#model-forecast-panel").selectors.set("#capacity-tariff",[select]);
  await h.request(d);
  const evidence = support(h);
  assert.match(evidence,/本窗实账[\s\S]*9,050 Token/u);
  assert.match(row(h,sol),/1,000 Token[\s\S]*400 Token/u);
  for (const [value,expected] of [["cached",/2,000 Token[\s\S]*800 Token/u],["output",/500 Token[\s\S]*200 Token/u],
    ["all",/20,000,000 Token[\s\S]*8,000,000 Token/u]]) {
    const change = [...select.listeners.get("change")].at(-1);
    change({currentTarget:{value}});
    assert.equal(h.providerState.chosenTariff,value);
    assert.match(row(h,sol),expected);
    assert.match(headline(h),/官方剩余 40%/u);
    assert.equal(support(h),evidence);
  }
  assert.equal(h.requests.length,1);
});

test("weekly metered estimates and history-backed rows disclose independent evidence and mobile labels", async t => {
  const h = harness(t), d = fixture({windowMinutes:10080,remainingPercent:44,usedPercent:56});
  d.capacity.models[0].metered = createMeteredQuote();
  d.capacity.models[1].historyMix = createHistoryMix();
  await h.request(d);
  assert.deepEqual(headers(h),["模型","整轮可用","剩余可用","换算依据"]);
  assert.match(row(h,sol),/data-cap-label="整轮可用"[\s\S]*data-metered="true"[\s\S]*data-cap-label="剩余可用"[\s\S]*612,920,000 Token/u);
  assert.match(row(h,astra),/312,345,678 Token[\s\S]*取整条件范围：≥ 290,000,000 Token[\s\S]*按历史构成/u);
  assert.doesNotMatch(row(h,astra),/data-metered|612,920,000/u);
  assert.match(row(h,"unpriced"),/未换算 Token[\s\S]*暂无该模型历史构成/u);
  assert.doesNotMatch(row(h,"unpriced"),/data-value=|0 Token/u);
});

test("unsafe metered values and inconsistent history do not supply an inferred point estimate", async t => {
  const h = harness(t), d = fixture({windowMinutes:10080,remainingPercent:44,usedPercent:56});
  d.capacity.models[0].metered = createMeteredQuote({fullTokens:Number.MAX_SAFE_INTEGER+1});
  d.capacity.models[0].historyMix = createHistoryMix({totalTokens:101});
  await h.request(d);
  assert.match(headline(h),/value="mix" selected/u);
  assert.match(row(h,sol),/未换算 Token[\s\S]*历史构成数据不完整/u);
  assert.doesNotMatch(panel(h),/data-metered|data-value=|312,345,678|612,920,000/u);
});

test("only verified Codex handles identify a switch and a certified reset alias must be an exact second", t => {
  const h = harness(t), d = fixture(), {liveDifference} = providerViews(h);
  function compare(changes, data = d) {
    const live = createRing(d.window);
    Object.assign(live.lead,changes);
    live.windows = [live.lead];
    h.liveQuota.current = live;
    return liveDifference(data);
  }
  assert.equal(compare({}),null);
  assert.equal(compare({accountKey:"other"}),"account");
  for (const patch of [{accountKey:null},{accountKey:"local"},{accountKeySource:null},
    {accountKeySource:"email"},{hasConflict:true}]) {
    assert.notEqual(compare({accountKey:"other",...patch}),"account");
    assert.notEqual(compare({accountKey:"other"},{...d,window:{...d.window,...patch}}),"account");
  }
  assert.equal(compare({planType:"plus"}),"plan");
  for (const patch of [{windowMinutes:10080},{windowName:"secondary"},{limitId:"other"}]) {
    assert.equal(compare(patch),"window");
  }
  const resetsAt = stamp(hour+2000);
  assert.equal(compare({resetsAt}),"reset");
  d.diagnostics.rawResetSeconds = [Date.parse(resetsAt)/1000];
  assert.equal(compare({resetsAt}),null);
  assert.equal(compare({resetsAt:stamp(hour+2001)}),"reset");
  assert.equal(compare({resetsAt,accountKeySource:null}),"reset");
});

test("the weekly and five-hour rows stay bound to their own readings when the live lead changes", async t => {
  const h = harness(t), d = fixture();
  const week = {...d.window,windowKey:"week",windowName:"secondary",windowMinutes:10080,
    remainingPercent:78,usedPercent:22,resetsAt:stamp(24*hour),capacity:{version:1,basisText:"周池",
      models:[{modelId:sol,basisText:"周池价格",fullTokens:bounds(90000000),remainingTokens:bounds(70200000)}]}};
  d.windows.push(week,{...week,windowKey:"foreign",accountKey:"other",remainingPercent:99,usedPercent:1,
    capacity:{...week.capacity,basisText:"其他账户"}});
  h.liveQuota.current = createRing(week);
  h.liveQuota.current.windows.push(d.window);
  await h.request(d);
  assert.match(headline(h),/官方剩余 40%[\s\S]*5 小时额度/u);
  assert.match(comparison(h),/7 天额度 · 官方剩余 78%[\s\S]*70,200,000 Token/u);
  assert.doesNotMatch(table(h),/70,200,000|78%/u);
  assert.doesNotMatch(panel(h),/99%|其他账户/u);
  const primary = table(h);
  h.liveQuota.current = createRing({...week,observedAt:stamp(-10000),remainingPercent:70,usedPercent:30});
  h.liveQuota.current.windows.push(d.window);
  h.renderForecast();
  assert.match(comparison(h),/7 天额度 · 上次观测剩余 78%/u);
  assert.equal(table(h),primary);
  assert.match(headline(h),/官方剩余 40%/u);
});

test("a lone weekly reading cannot verify a five-hour preview with the same reset and percentage", t => {
  const h = harness(t), d = fixture();
  const weekly = createRing({...d.window,windowMinutes:10080});
  weekly.preview = d;
  assert.equal(capacity.previewCapacity(weekly,now),null);
  h.liveQuota.current = weekly;
  h.renderForecast();
  assert.match(headline(h),/官方剩余 40%[\s\S]*7 天额度/u);
  assert.doesNotMatch(panel(h),/data-quote=|8,000,000/u);
  h.liveQuota.current = {...createRing(d.window),preview:d};
  h.renderForecast();
  assert.match(row(h,sol),/8,000,000 Token/u);
});

test("a preview can lead the model display but cannot populate the full forecast, charges, rates or usage", async t => {
  const h = harness(t), preview = fixture({observedAt:stamp(-2000)}), earlier = fixture();
  earlier.generatedAt = stamp(-80000);
  earlier.capacity.models[0].remainingTokens = bounds(7000000);
  earlier.credits.balance = "310.25";
  const full = h.defer(), pending = h.refreshForecast();
  h.liveQuota.current = {...createRing(preview.window),preview};
  h.syncLiveForecast();
  assert.match(row(h,sol),/8,000,000 Token/u);
  assert.equal(h.providerState.forecast,null);
  assert.equal(h.providerState.forecastSuccess,null);
  assert.equal(h.providerState.usageLedger,undefined);
  assert.doesNotMatch(support(h)+rates(h),/付费余额|实账|data-copy-balance|Token\/h/u);
  full.finish(earlier);
  await pending;
  assert.equal(h.providerState.forecast,earlier);
  assert.match(row(h,sol),/8,000,000 Token/u);
  assert.doesNotMatch(table(h),/7,000,000/u);
  assert.match(support(h),/data-copy-balance="310\.25"/u);
  assert.doesNotMatch(support(h),/27233/u);
});

test("a preview needs a recent independent receipt when the original poll has no account", t => {
  const h = harness(t), d = fixture(), live = createRing(d.window);
  Object.assign(live.lead,{accountKey:null,accountKeySource:null,observedAt:stamp(-5000)});
  live.windows = [live.lead];
  h.liveQuota.current = {...live,preview:d};
  h.renderForecast();
  assert.doesNotMatch(panel(h),/data-quote=/u);
  h.liveQuota.current.preview = {...d,verifiedPeerAt:stamp(-15*60000)};
  h.renderForecast();
  assert.doesNotMatch(panel(h),/data-quote=/u);
  h.liveQuota.current.preview = {...d,verifiedPeerAt:d.window.observedAt};
  h.renderForecast();
  assert.match(row(h,sol),/8,000,000 Token/u);
  assert.equal(live.lead.accountKey,null);
  assert.equal(h.providerState.forecast,null);
});

test("a certified earlier reset retires preview prices locally at that second, without a background read", async t => {
  const h = harness(t), d = fixture({resetsAt:stamp(21000)});
  const live = createRing(d.window);
  live.lead.resetsAt = stamp(20000);
  live.windows = [live.lead];
  live.preview = d;
  assert.equal(capacity.previewCapacity(live,now),null);
  live.preview = {...d,matchedResetAt:live.lead.resetsAt};
  assert.equal(capacity.previewCapacity(live,now).matchedResetAt,stamp(20000));
  h.liveQuota.current = live;
  d.diagnostics.rawResetSeconds = [(now+20000)/1000];
  await h.request(d);
  assert.match(row(h,sol),/8,000,000 Token/u);
  h.advanceReset(now+20000);
  assert.equal(h.requested.length,1);
  assert.match(panel(h),/已重置，等新读数/u);
  assert.doesNotMatch(panel(h),/data-quote=|data-low=|8,000,000|官方剩余 40%/u);
});

for (const view of ["full","overlay"]) {
  test(view + " distinguishes an aged reply, a 15-minute reading and a period reset by the original observation time", async t => {
    const h = harness(t,view), d = fixture();
    await h.request(d);
    const display = ()=>view === "overlay" ? overlay(h) : headline(h);
    h.clock(now+61000);
    h.renderForecast();
    assert.match(display(),/官方剩余 40%/u);
    h.clock(Date.parse(d.window.observedAt)+15*60000);
    h.renderForecast();
    assert.match(display(),/上次剩余 40%/u);
    assert.ok(display().includes(h.formatClock(d.window.observedAt)+" 读数"));
    assert.doesNotMatch(display(),/官方剩余 40%/u);
    h.clock(now+hour);
    h.renderForecast();
    assert.match(display(),/重置前 5 小时额度[\s\S]*余 40%/u);
    assert.ok(display().includes(h.formatClock(d.window.observedAt)+" 读数"));
    assert.doesNotMatch(display()+comparison(h),/官方剩余 40%|data-quote=|用尽/u);
  });
}

test("a plan change removes old prices and marks the last paid evidence until the new plan answers", async t => {
  const h = harness(t), d = fixture();
  await h.request(d);
  const plus = fixture({plan:"plus",observedAt:stamp(-2000)});
  plus.capacity.models[0].remainingTokens = bounds(4500000);
  h.liveQuota.current = createRing(plus.window);
  h.renderForecast();
  assert.match(headline(h),/套餐已变[\s\S]*plus/u);
  assert.match(support(h),/上次付费余额/u);
  assert.doesNotMatch(panel(h),/8,000,000|data-quote=/u);
  await h.request(plus);
  assert.match(row(h,sol),/4,500,000 Token/u);
  assert.doesNotMatch(panel(h)+support(h),/套餐已变|上次付费余额/u);
});

test("a disputed observation blocks same-time fallback, while a newer official zero recovers", async t => {
  const h = harness(t), d = fixture();
  await h.request(d);
  const disputed = fixture({hasConflict:true,phase:"conflict",remainingPercent:null,usedPercent:null,observedAt:stamp(-5000)});
  disputed.capacity.models[0].remainingTokens = bounds(2222222);
  h.liveQuota.current = createRing({...d.window,observedAt:disputed.window.observedAt});
  await h.request(disputed);
  assert.match(headline(h),/来源不一致[\s\S]*上次剩余 40%/u);
  assert.doesNotMatch(panel(h),/官方剩余|2,222,222/u);
  assert.match(row(h,sol),/8,000,000 Token/u);
  h.liveQuota.current = createRing({...d.window,observedAt:stamp(-4000),remainingPercent:0,usedPercent:100});
  h.renderForecast();
  assert.match(headline(h),/官方剩余 0%/u);
  assert.doesNotMatch(headline(h),/来源不一致|上次剩余 40%/u);
});

test("an older generation or observation cannot displace a newer accepted account reading", async t => {
  const h = harness(t), d = fixture({observedAt:stamp(-10000)});
  await h.request(d);
  for (const older of [{...fixture({observedAt:stamp(-5000)}),generatedAt:stamp(-3000)},
    {...fixture({observedAt:stamp(-11000)}),generatedAt:stamp()}]) {
    older.credits.balance = "99999.88";
    older.capacity.models[0].remainingTokens = bounds(111111);
    await h.request(older);
    assert.equal(h.providerState.forecast,d);
    assert.match(headline(h),/早于上次读数/u);
    assert.match(row(h,sol),/8,000,000 Token/u);
    assert.doesNotMatch(panel(h)+support(h),/99999\.88|111,111/u);
  }
});

// Use the real app.js event key here. Two accounts can have identical percentages,
// observation instants and reset seconds. A fixture key alone would miss this regression.
function dashboardPoll(h) {
  const source = [
    section(app,"function escapeHtml(","function formatSessionTimestamp("),
    section(app,"const quotaSourceLabels","function renderAccountingMode("),
    section(app,"function cycleAccount(","function sameCycleSlot("),
    section(app,"function quotaScopeRemark(","function capacityReadingWarning("),
    "renderQuota",
  ].join("\n");
  h.node("#forecast-models").classList = {contains:()=>false};
  const render = runInNewContext(source,{
    ...shared,liveQuota:h.liveQuota,pageFigures:h.pageFigures,Event,Date,state:{cacheProvenance:{}},
    $:h.node,document:{getElementById:()=>null},
    window:{dispatchEvent(event){if (event.type === "tokenscope:quota-reading") h.syncLiveForecast();}},
  });
  return data => {
    const {lead} = createRing(data.window);
    render({quotaAssessment:{lead,primary:lead,windows:[lead]}});
  };
}

// Attach a rejection handler before any synchronous account-switch work.
// A rejected controller promise is a failure even for an obsolete request.
function observe(pending) {
  const result = Promise.allSettled([pending]);
  return async () => {
    const [outcome] = await result;
    if (outcome.status === "rejected") throw outcome.reason;
    return outcome.value;
  };
}

function otherAccount() {
  const b = fixture({accountKey:"scope-b",windowKey:"pool-b"});
  b.credits.balance = "4321.098";
  b.capacity.models[0].remainingTokens = bounds(6123456);
  b.models[0].label = "B only";
  return b;
}

for (const late of ["success","failure"]) {
  test("an identical live reading on B supersedes A before the first forecast, including late " + late, async t => {
    const h = harness(t), poll = dashboardPoll(h), a = fixture(), b = otherAccount();
    poll(a);
    const firstKey = h.liveQuota.current.key;
    const old = h.defer(), waitOld = observe(h.refreshForecast());
    const current = h.defer();
    poll(b);
    assert.notEqual(h.liveQuota.current.key,firstKey);
    assert.equal(h.requests.length,2);
    current.finish(b);
    await tick();
    assert.equal(h.providerState.forecast,b);
    assert.match(row(h,sol),/B only[\s\S]*6,123,456 Token/u);
    if (late === "success") old.finish(a);
    else old.reject(new Error("late A offline"));
    await waitOld();
    assert.equal(h.providerState.forecast,b);
    assert.equal(h.providerState.forecastError,null);
    assert.equal(h.providerState.forecastLoading,false);
    assert.match(support(h),/data-copy-balance="4321\.098"/u);
    assert.doesNotMatch(panel(h)+support(h),/27233|8,000,000|读取失败/u);
  });
}

test("A → B → A isolates generations, even when the first A reply has the newest wall clock", async t => {
  const h = harness(t), a = fixture(), b = otherAccount();
  a.generatedAt = stamp();
  h.liveQuota.current = createRing(a.window);
  const first = h.defer(), waitA = observe(h.refreshForecast());
  h.liveQuota.current = createRing(b.window);
  const second = h.defer(), waitB = observe(h.refreshForecast({recheck:true}));
  const current = fixture();
  current.credits.balance = "1234.50";
  current.capacity.models[0].remainingTokens = bounds(5123456);
  h.liveQuota.current = createRing(current.window);
  await h.request(current,{recheck:true});
  second.finish(b);
  first.finish(a);
  await Promise.all([waitA(),waitB()]);
  assert.equal(h.requests.length,3);
  assert.equal(h.providerState.forecast,current);
  assert.match(row(h,sol),/5,123,456 Token/u);
  assert.match(support(h),/data-copy-balance="1234\.50"/u);
  assert.doesNotMatch(panel(h)+support(h),/B only|4321\.098|27233\.74|8,000,000|6,123,456/u);
});

test("a failed switch clears the previous account, including copy and rate evidence, while the machine ledger stays", async t => {
  const h = harness(t), a = fixture(), b = otherAccount();
  h.liveQuota.current = createRing(a.window);
  await h.request(a);
  h.acceptUsageLedger(machineLedger());
  assert.match(support(h),/data-copy-balance/u);
  assert.match(rates(h),/Token\/h/u);
  h.liveQuota.current = createRing(b.window);
  const current = h.defer();
  h.syncLiveForecast();
  assert.equal(h.providerState.forecast,null);
  assert.doesNotMatch(panel(h)+support(h)+rates(h),/8,000,000|data-copy-balance|Token\/h/u);
  current.fail(500);
  await tick();
  assert.equal(h.providerState.forecast,null);
  assert.match(headline(h),/容量读取失败/u);
  assert.match(support(h),/整机精确账[\s\S]*800,000 Token/u);
  await h.request(a);
  assert.equal(h.providerState.forecast,null);
  assert.match(headline(h),/账户已切换/u);
  await h.request(b,{manual:true});
  assert.equal(h.providerState.forecast,b);
  assert.match(support(h),/4321\.098[\s\S]*整机精确账/u);
  assert.doesNotMatch(table(h),/machine|800,000/u);
});

test("a changed live reading causes one recomputation per distinct amount, and a delayed recomputation loses", async t => {
  const h = harness(t), a = fixture();
  h.liveQuota.current = createRing(a.window);
  await h.request(a);
  const middle = fixture({remainingPercent:35,usedPercent:65,observedAt:stamp(-30000)});
  const latest = fixture({remainingPercent:30,usedPercent:70,observedAt:stamp(-10000)});
  latest.capacity.models[0].remainingTokens = bounds(6000000);
  const old = h.defer();
  h.liveQuota.current = createRing(middle.window);
  h.syncLiveForecast();
  h.syncLiveForecast();
  assert.equal(h.requests.length,2);
  assert.match(headline(h),/官方剩余 35%/u);
  assert.match(row(h,sol),/按 40% · [^<]+ 换算/u);
  const newer = h.defer();
  h.liveQuota.current = createRing(latest.window);
  h.syncLiveForecast();
  h.syncLiveForecast();
  assert.equal(h.requests.length,3);
  newer.finish(latest);
  await tick();
  old.finish(middle);
  await tick();
  assert.equal(h.providerState.forecast,latest);
  assert.match(headline(h),/官方剩余 30%/u);
  assert.match(row(h,sol),/6,000,000 Token/u);
  assert.doesNotMatch(row(h,sol),/按 40%|8,000,000/u);
  assert.equal(h.requests.length,3);
});

test("only an in-flight read for the same service scope and verified account can be shared", async t => {
  const h = harness(t), a = fixture(), b = otherAccount();
  const fence = {bootId:"one",scopeEpoch:1,inputRevisions:{codex:10}};
  h.useFence(fence);
  h.liveQuota.current = createRing(a.window);
  const first = h.defer(), warm = observe(h.warm());
  fence.inputRevisions.codex++;
  const joined = observe(h.refreshForecast());
  assert.equal(h.requests.length,1);
  first.finish(a);
  assert.equal(await warm(),a);
  await joined();
  assert.equal(h.providerState.forecast,a);
  const before = h.defer(), earlier = observe(h.warm());
  fence.scopeEpoch++;
  h.liveQuota.current = createRing(b.window);
  await h.request(b);
  assert.equal(h.requests.length,3);
  before.finish(a);
  assert.equal(await earlier(),a);
  assert.equal(h.providerState.forecast,b);
  assert.match(support(h),/4321\.098/u);
});

test("a scope reset cancels the preview and invalidates its simultaneous full response", async t => {
  const h = harness(t), a = fixture();
  let release, signal;
  const finish = h.beginOpening(s=>{
    signal = s;
    return new Promise(resolve=>{release=resolve;});
  });
  assert.deepEqual(h.requests.map(r=>r.route),[route,"/api/v1/analytics/quota-preview"]);
  assert.equal(signal.aborted,false);
  h.resetForecastScope();
  assert.equal(signal.aborted,true);
  release({lead:createRing(a.window).lead,preview:a});
  finish(a);
  await tick();
  assert.equal(h.providerState.forecast,null);
  assert.equal(h.providerState.forecastLoading,false);
  assert.equal(h.liveQuota.current,null);
  assert.equal(h.liveQuota.measured,null);
  assert.doesNotMatch(panel(h)+support(h),/data-copy-balance|data-quote=|官方剩余/u);
  assert.equal(h.timers.size,0);
  await h.request(otherAccount());
  assert.match(row(h,sol),/B only/u);
});

test("an old last-good cache cannot bypass version checks or suppress the opening fetch", async t => {
  const h = harness(t), old = fixture(), good = otherAccount(), saved = [];
  old.quality.methodVersion = "codex-joint-c1";
  delete old.capacity;
  h.setFetch(async path=>({ok:true,json:async()=>path === route ? good : {lead:null,preview:null}}));
  h.reopen({take:()=>old,put:(key,value)=>saved.push([key,value])});
  assert.equal(h.providerState.forecast,null);
  assert.doesNotMatch(panel(h)+support(h),/官方剩余|27233/u);
  await tick();
  assert.equal(h.requests.filter(r=>r.route===route).length,1);
  assert.deepEqual(saved,[["codex-forecast",good]]);
  assert.equal(h.providerState.forecast,good);
  assert.match(row(h,sol),/B only/u);
});

test("shared formatter keeps missing, zero, negative and tiny costs distinct", () => {
  for(const f of [shared.formatTokens,shared.formatUsd,shared.formatPercent]) {
    for(const v of [null,undefined,NaN,Infinity,""])assert.equal(f(v),"未知");
  }
  assert.equal(shared.formatUsd(0),"$0.00");
  assert.equal(shared.formatTokens(-15),"-15");
  assert.equal(shared.formatTokens(0),"0");
  assert.equal(shared.formatTokens(100000000),"1.00 亿");
  assert.equal(shared.formatUsd(.0001),"<$0.001");
  assert.equal(shared.modelSeries("claude-opus-5-5"),shared.modelSeries("Opus 5.5"));
  assert.equal(shared.modelSeries("gemini-4-neon-xhigh"),shared.modelSeries("gemini-4-neon"));
  assert.notEqual(shared.modelSeries("gpt-6.2-astra"),shared.modelSeries("gpt-6.2-sol"));
});

test("both ledgers count only identical usage and disclose unequal and incomplete matches separately", () => {
  const counts={confirmed:2047296650,basis:"turn_id",matchedTurns:614,unmatchedTurns:5,t3Only:0,nativeOnly:1310387894,
    unverified:{t3MissingUsage:{spans:28,nativeTokens:285452603},
      mismatched:{spans:2,nativeTokens:30008408,t3Tokens:28428800,threshold:"1%",aboveThresholdSpans:2}}};
  const claude={...counts,basis:"message_id",matchedTurns:769,confirmed:4095688102,
    unverified:{t3MissingUsage:{spans:15,nativeTokens:170290953},mismatched:{spans:32,nativeTokens:412985028,t3Tokens:140309399}}};
  const data={overlap:{codexTokens:counts,claudeTokens:claude,scope:"main_agent"}};
  const native=shared.overlapMarkup(data,false),t3=shared.overlapMarkup(data,true);
  for (const html of [native,t3]) {
    for (const s of ["全机核对","不可相加","确证重叠 <strong>4,095,688,102 Token","722/769"]) assert.ok(html.includes(s),s);
    assert.match(html,/两侧不符<\/th>\s*<td>412,985,028<\/td><td>140,309,399<small>32 轮/);
    assert.match(html,/T3 缺量<\/th>\s*<td>170,290,953<\/td><td>未分列<small>15 轮/);
  }
  assert.doesNotMatch(native,/2,047,296,650/);
  for (const s of ["确证重叠 <strong>2,047,296,650 Token","584/614"]) assert.ok(t3.includes(s),s);
  assert.match(t3,/仅本侧<\/th>\s*<td>1,310,387,894<\/td><td>0<small>5 轮/);
  assert.match(t3,/两侧不符<\/th>\s*<td>30,008,408<\/td><td>28,428,800<small>2 轮/);
  assert.match(t3,/T3 缺量<\/th>\s*<td>285,452,603<\/td><td>未分列<small>28 轮/);
  counts.confirmed=0;counts.unverified.mismatched={spans:1,nativeTokens:1000,t3Tokens:999,threshold:"1%",aboveThresholdSpans:0};
  assert.match(shared.overlapMarkup(data,true),/确证重叠 <strong>0 Token[\s\S]*两侧不符<\/th>\s*<td>1,000<\/td><td>999<small>1 轮/);
  data.overlap.claudeTokens=unavailable("没有逐条用量");
  assert.match(shared.overlapMarkup(data,false),/没有逐条用量/);
});

test("selected Claude account never inherits machine overlap, recovered usage or another snapshot", () => {
  const claudeTokens = {confirmed:1000,basis:"message_id",matchedTurns:5,unmatchedTurns:2,unmatchedTurnsWithoutUsage:1,
    t3Only:9,nativeOnly:433,nativeOnlySubagentTokens:400,
    mainAgent:{nativeTokens:1143,t3Tokens:1079,nativeOnly:33,nativeMessages:13,nativeOnlyMessages:4,confirmedMessages:7},
    unverified:{mismatched:{spans:1,nativeMessages:1,nativeTokens:50,t3Tokens:60},
      t3MissingUsage:{spans:1,nativeMessages:1,nativeTokens:60,t3Tokens:10,spansWithoutUsage:0}}};
  const data = {supplier:"anthropic",accountScope:"school-key",accountModels:[{accountKey:"school-key",label:"机构"}],
    totals:{totalTokens:12000},coverage:{nativeKnownTokensAdded:8000},
    overlap:{windowKind:"local_days",from:"2026-12-06T05:00:00Z",to:"2026-12-12T05:01:00Z",timeZone:"America/New_York",
      accountScope:"all",claudeTokens,selectedAccount:{accountScope:"school-key",native:{totalTokens:134,messages:4,subagentTokens:13},
        intersection:unavailable("T3 无计费账户关联")}}};
  const html=shared.overlapMarkup(data,false);
  assert.match(html,/机构.*原生 134 Token.*子代理 13 Token.*账户交集：T3 无计费账户关联[\s\S]*全机核对/);
  for (const page of [html,shared.overlapMarkup(data,true)]) {
    for (const term of ["含今天","America/New_York","1,000 Token","1,143","1,079","13 条","7 轮","另有子代理 400","合计 1,543","其中 1 轮缺量"]) assert.ok(page.includes(term),term);
    assert.match(page,/T3 缺量<\/th>\s*<td>60<small>1 条<\/small><\/td><td>10<small>1 轮/);
    assert.doesNotMatch(page,/12,000|8,000|school-key|Codex/);
  }
  assert.doesNotMatch(shared.overlapMarkup({...data,accountScope:"other-key"},false),/134 Token|机构/);
  assert.doesNotMatch(shared.overlapMarkup({...data,endsAt:"2026-12-12T05:02:00Z"},true),/1,000 Token/);
  claudeTokens.mainAgent.t3Tokens=null;
  Object.assign(claudeTokens.unverified.t3MissingUsage,{t3Tokens:0,spansWithoutUsage:1});
  assert.match(shared.overlapMarkup(data,false),/T3 缺量[^]*?未记录[^]*?已记合计[^]*?未记录/);
});

test("Codex missing usage keeps the observed subtotal, not a fabricated empty total", () => {
  const codexTokens={matchedTurns:2,unmatchedTurns:1,unmatchedTurnsWithoutUsage:1,basis:"turn_id",confirmed:100,t3Only:0,
    nativeOnly:20,nativeOnlySubagentTokens:15,unverified:{mismatched:{spans:0,nativeTokens:0,t3Tokens:0},
      t3MissingUsage:{spans:1,nativeTokens:25,t3Tokens:null}}};
  const render=()=>shared.overlapMarkup({supplier:"openai",overlap:{codexTokens}},true);
  assert.match(render(),/T3 缺量[^]*?<td>25<\/td><td>未记录[^]*?已记合计[^]*?<td>145<\/td><td>100<small>3 轮/);
  Object.assign(codexTokens,{confirmed:0,matchedTurns:1});
  assert.match(render(),/已记合计[^]*?<td>45<\/td><td>未记录<small>2 轮/);
  codexTokens.unverified.t3MissingUsage.t3Tokens=0;
  assert.match(render(),/已记合计[^]*?<td>45<\/td><td>0<small>2 轮/);
});

test("confirmed overlap is not the T3 total and unread sources are visible", () => {
  const counter={confirmed:71000,t3Only:1500,nativeOnly:950,unmatchedTurns:3,basis:"message_id"};
  const data={overlap:{from:"2026-12-01T05:00:00Z",to:"2026-12-08T05:00:00Z",timeZone:"America/New_York",scope:"main_agent",claudeTokens:counter},totals:{totalTokens:500000},coverage:{nativeKnownTokensAdded:200000}};
  for (const t3 of [true,false]){
    const html=shared.overlapMarkup(data,t3);
    for (const text of ["71,000 Token","America/New_York","仅主代理","1,500","950","未匹配轮次 3"])assert.ok(html.includes(text),text);
    assert.doesNotMatch(html,/500,000|200,000|确证重叠/);
    assert.match(html,/未返回逐条差异，无法核实重叠/);
  }
  assert.doesNotMatch(shared.overlapMarkup({totals:data.totals},false),/重叠 0/);
  const coverage=shared.sourceCoverage({unreadFiles:{codexZst:44,codexOversizedLines:9,claudeRootsMissing:2}},"t3");
  assert.match(coverage,/44 个文件.*9 行.*2 个/);
});

test("local daily bins keep 23 and 25-hour days and repeated sub-day instants", () => {
  const old=process.env.TZ;
  try {
    process.env.TZ="America/New_York";
    for (const [from,to,expect] of [["2026-03-08T05:00:00Z","2026-03-09T04:00:00Z",23],["2026-11-01T04:00:00Z","2026-11-02T05:00:00Z",25]]){
      const points=[{startsAt:from,endsAt:to,turns:1,totalTokens:3}];
      const daily=shared.makeBins({timeZone:"America/New_York",from,to,bucketMinutes:1440,timeline:points},points);
      assert.equal(daily.length,1);assert.equal(daily[0].width,expect*3600000);
      assert.equal(daily[0].tokens,3);
    }
    const points=["05","06"].map((h,i)=>({startsAt:"2026-11-01T"+h+":00:00Z",totalTokens:i+1,turns:1}));
    const bins=shared.makeBins({timeZone:"America/New_York",from:points[0].startsAt,to:"2026-11-01T07:00:00Z",bucketMinutes:60},points);
    assert.deepEqual(bins.map(b=>b.tokens),[1,2]);assert.match(shared.bucketLabel(bins[0]),/GMT-4.*GMT-5/);
  }finally{if(old==null)delete process.env.TZ;else process.env.TZ=old;}
});

function contextHarness($) {
  const state = {runwaySessionId:"",runwayContext:{sessionId:""},overview:{activeSessions:[]}};
  const requests = [], node = new Element(), select = new Element();
  const scope = {state,token:"test",document:{hidden:false},URLSearchParams,AbortController,
    $:$ ?? (selector=>selector==="#runway-session" ? select : node),
    isRootSession:x=>!x.child,isUserTask:()=>true,sessionRowsForRender:()=>[],
    sessionDisplayTitle:x=>x.title,shortSessionId:String,advancedAnalyticsCardIsVisible:()=>true,
    formatInteger:shared.number,formatSessionTimestamp:v=>v,apiRequestWasAborted:e=>e.name==="AbortError",
    lastGoodDashboardCache:{slices:{}},unwrittenDashboardSlices:new Set(),
    api:(path,options)=>new Promise((resolve,reject)=>requests.push({path,options,resolve,reject}))};
  runInNewContext([
    section(app,"function escapeHtml(","function formatSessionTimestamp("),
    section(app,"function saveLastGoodDashboardSlice(","function foldRows("),
    section(app,"const advancedAnalyticsReasonLabels","function advancedAnalyticsApplyFilter("),
    section(app,"function advancedAnalyticsRunwayPath(","function nearDashboardPanel("),
    section(app,"function advancedAnalyticsReason(","function renderAdvancedRunway()"),
  ].join("\n"),scope);
  return {scope,state,node,requests};
}

const contextData = () => ({
  sessionId:"A",reasonCode:"context_pair_order_statistics",detail:"按本段有序斜率计算。",
  currentContextTokens:59100,contextWindow:100000,observationEndedAt:"2026-12-10T09:00:00Z",
  latest:{observedAt:"2026-12-10T09:00:00Z",contextTokens:59100,contextWindow:100000,remainingTokens:40900},
  isStale:false,sampleCount:6,coverageMinutes:10,growthTokensPerMinute:1150,estimatedMinutesRemaining:35.5652,pairCount:15,
  interval:{method:"order_statistics",rank:1,growthLow:750,growthHigh:1550,minutesLow:26.3871,minutesHigh:54.5333}
});


test("context fields show limits, observed use, signed growth and evidence without extrapolating a deadline", () => {
  const {scope} = contextHarness(), c = contextData();
  function show(changes) {
    const html = scope.contextReadingMarkup({...c,...changes});
    assert.doesNotMatch(html,/用尽|耗尽|剩余时间|35\.57|26\.39|54\.53|20\.45|NaN|Infinity/u);
    assert.doesNotMatch(html.replace(/覆盖 [\d,.]+ 分钟/gu,""),/分钟/u);
    return html;
  }
  const full = show({});
  for (const [label,value] of [["上下文上限（Token）","100,000"],["已占用 Token","59,100"],
    ["剩余 Token","40,900"],["增长速度（Token/分）","1,150"]]) {
    assert.ok(full.includes("<span>"+label+"</span><strong>"+value+"</strong>"),label);
  }
  assert.match(full,/6 个读数 · 覆盖 10 分钟 · 15 对斜率 · 次序统计 · 排序位 1/u);
  assert.match(full,/<small>750 至 1,550 Token\/分<\/small>/u);
  assert.ok(full.includes(c.detail));
  const past = show({isStale:true,growthTokensPerMinute:-5,interval:{method:"observed_range",rank:0,
    growthLow:-10,growthHigh:2000,minutesLow:20.45678,minutesHigh:null,oneSided:"lower"}});
  assert.match(past,/历史读数[\s\S]*实测极值[\s\S]*<strong>-5<\/strong><small>-10 至 2,000 Token\/分/u);
  const single = show({interval:{method:"point_only",rank:0},sampleCount:2,pairCount:1,coverageMinutes:1});
  assert.match(single,/2 个读数 · 覆盖 1 分钟 · 1 对斜率 · 单对点值/u);
  assert.doesNotMatch(single,/排序位| 至 /u);
  const missing = show({interval:{method:"no_elapsed_pair"},sampleCount:0,pairCount:0,coverageMinutes:0,
    latest:null,currentContextTokens:null,contextWindow:null,estimatedMinutesRemaining:null,growthTokensPerMinute:null,
    detail:"近 6 小时没有上下文读数。",reasonCode:"no_context_observations"});
  assert.match(missing,/0 个读数 · 覆盖 0 分钟 · 0 对斜率 · 无异时读数对/u);
  assert.equal(missing.match(/<strong>等待读数<\/strong>/gu).length,3);
  assert.match(missing,/等待异时读数[\s\S]*近 6 小时没有上下文读数/u);
  const zero = show({latest:{...c.latest,contextTokens:100000,remainingTokens:0},growthTokensPerMinute:0,
    estimatedMinutesRemaining:0,interval:{method:"point_only"}});
  assert.match(zero,/剩余 Token<\/span><strong>0<\/strong>[\s\S]*增长速度（Token\/分）<\/span><strong>0<\/strong>/u);
});

test("session changes isolate slow responses, error retention and the account burn scope", async () => {
  const {scope,state,node,requests}=contextHarness();
  state.overview.activeSessions=[{sessionId:"child",title:"agent",lastEventAt:"2026-12-10T11:00Z",child:true},
    {sessionId:"A",title:"first",lastEventAt:"2026-12-10T09:00Z"},{sessionId:"B 2",title:"recent",lastEventAt:"2026-12-10T10:00Z"}];
  assert.equal(scope.advancedAnalyticsRunwayPath(),"/api/v1/analytics/runway");
  scope.syncRunwaySession();scope.syncRunwaySession();
  assert.equal(requests.length,1);assert.match(requests[0].path,/sessionId=B\+2$/);
  state.runwaySessionId="A";scope.syncRunwaySession();assert.ok(requests[0].options.signal.aborted);
  requests[1].resolve({context:contextData()});await tick();
  requests[0].resolve({context:{...contextData(),sessionId:"B 2",detail:"old response"}});await tick();
  assert.match(node.innerHTML,/40,900/);
  assert.doesNotMatch(node.innerHTML,/old response|读取失败/);
  assert.equal(scope.lastGoodDashboardCache.slices.runwayContext.value.sessionId,"A");
  assert.equal(state.runwayReadings.has("B 2"),false);
  scope.syncRunwaySession(true);requests[2].reject(Error("offline"));await tick();
  assert.match(node.innerHTML,/保留该会话上次读数/);assert.match(node.innerHTML,/40,900/);
  state.runwaySessionId="";state.advancedFlowFilterKind="sessionId";state.advancedFlowFilterValue="X&1";
  scope.syncRunwaySession();assert.match(requests[3].path,/sessionId=X%261$/);
  assert.match(node.innerHTML,/正在读取该会话 · 以下为上一会话的读数：first · A<[\s\S]*40,900/);
  requests[3].resolve({context:contextData()});await tick();
  assert.match(node.innerHTML,/未返回所选会话的上下文读数 · 以下为上一会话的读数：first · A<[\s\S]*40,900/);
});

test("ledger disclosure keeps both generations, signed corrections, zero rows and real switch state", t => {
  const scope=providerViews(harness(t));
  const period={from:null,to:"2026-12-10T08:30Z",activeTokens:1000,generation1Tokens:1000,generation2Tokens:1020,deltaTokens:20,residualTokens:0,
    sources:[{label:"补记",events:2,deltaTokens:23},{label:"去重",events:1,deltaTokens:-3},{label:"<归档>",events:0,deltaTokens:0}]};
  const data={activeLedgerGeneration:1,switchState:"not_switched",switchedAt:null,generatedAt:period.to,timeZone:"America/New_York",
    explanation:"补回压缩记录",lifetime:period,last7Days:{...period,deltaTokens:-5,generation2Tokens:995,sources:[{label:"本周",events:3,deltaTokens:-5}]}};
  const full=scope.ledgerMarkup(data);
  for(const value of ["第 1 代","尚未切换","America/New_York","补回压缩记录","全期","近 7 天（含今天）","1,020","+20 Token","-5 Token",
    "补记","+23","去重","-3","&lt;归档&gt;","<td>0</td><td>0</td>","本周","未解释差额"])assert.ok(full.includes(value),value);
  assert.doesNotMatch(full,/1970|<归档>/);
  assert.equal(full.match(/<th scope="row">/g).length,4,"A row for each source, including zero events.");
  for(const [key,label] of [["switched","已切换"],["rolled_back","已回退"]]){
    assert.ok(scope.ledgerMarkup({...data,switchState:key,switchedAt:period.to}).includes(label+" · "+scope.ledgerTime(period.to)));
  }
});

test("Claude Desktop percentages and local budget usage have separate evidence", t => {
  const h = harness(t), panel = h.node("#claude-block");
  const draw = providerViews(h).renderClaudeWindow;
  const data = {generatedAt:stamp(),desktopQuota:{observedAt:stamp(-6*hour),fiveHourPercent:0,sevenDayPercent:22},
    budgets:{fiveHourUsd:82.22,weeklyUsd:500},activeBlock:null,
    fiveHour:{capacitySource:"budget",capacityUsd:82.22,remainingUsd:82.22,usedTokens:0,usedUsd:0,
      capacityTokens:null,remainingTokens:null,usedPercent:0,models:[{label:"unpriced",costPerActiveHour:null}]}};
  draw(data);
  const [desktop,local] = panel.innerHTML.split('<div class="claude-window-layout">');
  assert.match(desktop,/Claude 桌面版 6 小时前的读数（[^）]+）[\s\S]*unobserved">5 小时额度已用\s*<strong>0% · 过期<\/strong>[\s\S]*unobserved">7 天额度已用\s*<strong>22%<\/strong>[\s\S]*现在的数看上面的.*#claude-pools/u);
  assert.match(local,/等待本窗记录[\s\S]*本窗已记 Token<\/span><strong>暂无记录[\s\S]*5 小时本机预算<\/span><strong>\$82\.22/u);
  assert.doesNotMatch(panel.innerHTML,/0 Token|本窗已记 Token<\/span><strong>0|100%|unpriced|预计耗尽/u);
  draw({...data,collector:{transcriptScanPending:true}});
  assert.match(panel.innerHTML,/本窗已记 Token<\/span><strong>等待核对/u);
  draw({...data,activeBlock:{start:stamp(-hour),end:stamp(hour*4)},
    fiveHour:{...data.fiveHour,usedTokens:12345,usedUsd:8.22,usedPercent:10,remainingUsd:74}});
  assert.match(panel.innerHTML,/本机预算已用[\s\S]*10%[\s\S]*12,345[\s\S]*预算剩余 \$74\.00/u);
});

test("official 1h and 12h observations stay separate from 60m and 24h billed throughput", async t => {
  const h = harness(t), {scope} = contextHarness(h.node), evidence = h.node("#quota-rate-evidence");
  const data = {resetsAt:stamp(24*hour),modes:[
    {mode:"continuous_active",estimatedMinutesRemaining:999,burnPercentPerHour:1,sampleCount:5},
    {mode:"recent",reason:"no_positive_burn_observed",burnPercentPerHour:0,sampleCount:3},
    {mode:"intermittent",estimatedMinutesRemaining:120,burnPercentPerHour:2,sampleCount:10},
  ]};
  scope.renderQuotaRates(data);
  assert.match(evidence.innerHTML,/持续活跃时[\s\S]*5 个读数[\s\S]*近 1 小时[\s\S]*3 个读数[\s\S]*近 12 小时[\s\S]*10 个读数/u);
  assert.doesNotMatch(evidence.innerHTML,/用尽|999 分钟|120 分钟|点\/h/u);
  Object.assign(data.modes[1],{sourceMetric:"officialTrend60m",horizonMinutes:60});
  Object.assign(data.modes[2],{sourceMetric:"officialTrend12h",horizonMinutes:720});
  scope.renderQuotaRates(data);
  const verified = evidence.innerHTML;
  assert.match(verified,/近 1 小时<\/strong>0\.00 点\/h[\s\S]*近 12 小时<\/strong>2\.00 点\/h/u);
  const d = fixture();
  d.pace.wall60m = {tokensPerHour:0,unitsPerHour:0,hoursToExhaustion:unavailable("没有时长")};
  d.pace.wall24h = {tokensPerHour:3600,unitsPerHour:7.25,postLimitTokens:819,hoursToExhaustion:{value:93}};
  d.pace.officialTrend24h = {pointsPerHour:500};
  d.credits.burn = {wall24h:{creditsPerHour:1.125}};
  await h.request(d);
  assert.equal(evidence.innerHTML,verified);
  assert.equal(rates(h),capacity.capacityRates(d,h.formatClock));
  assert.match(rates(h),/近 60 分钟<\/strong><span>0 Token\/h · 0 套餐单位\/h<\/span>/u);
  assert.match(rates(h),/近 24 小时<\/strong><span>3,600 Token\/h · 7\.25 套餐单位\/h · 套餐计价剔除触顶后 819 Token · 触顶后按卡价 1\.13 credits\/h/u);
  assert.doesNotMatch(rates(h),/点\/h|没有时长|用尽|93 小时/u);
  const previousRates = rates(h);
  data.modes[1].horizonMinutes = 1440;
  data.modes[2].sourceMetric = "officialTrend24h";
  scope.renderQuotaRates(data);
  assert.doesNotMatch(evidence.innerHTML,/点\/h/u);
  assert.equal(rates(h),previousRates);
});
