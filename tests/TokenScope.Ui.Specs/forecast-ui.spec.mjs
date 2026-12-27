import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { runInNewContext } from "node:vm";
const providers = await readFile(new URL("../../src/TokenScope.App/wwwroot/providers.js", import.meta.url), "utf8");
const app = await readFile(new URL("../../src/TokenScope.App/wwwroot/app.js", import.meta.url), "utf8");
const shared = { ...await import("../../src/TokenScope.App/wwwroot/t3-dashboard.js"), ...await import("../../src/TokenScope.App/wwwroot/quota-figures.js"),
  ACCOUNT_LABELS: (await import("../../src/TokenScope.App/wwwroot/glance-shell.js")).ACCOUNT_LABELS };
const common = providers.slice(providers.indexOf("function escapeHtml("), providers.indexOf("// ---------------------------------------------------------------- switch"));
const forecast = providers.slice(providers.indexOf("async function refreshForecast("), providers.indexOf("// ------------------------------------------------------------ Claude Code"));
const est = (value, low, high) => ({value, low, high});
const unavailable = detail => ({unavailable:true, reasonCode:"observations_missing", detail});
const joint = (low, high, status = "bounded", models = ["model-a"]) => ({
  low, high, status, models, sourceKeys:["w1"],
  ...(low > 0 && high > 0 ? {pointStatus:"compromise", value:2*low*high/(low+high),
    relativeError:(high-low)/(high+low), detail:"区间内的相对误差折中。"}
    : {pointStatus:"bound_only", detail:"仅有边界。"}),
});
const modelTargets = () => ({tokensPerPoint:joint(1000000,3000000),
  remainingTokens:joint(0,48000000,"zero_lower"), hoursAtCurrentThroughput:joint(8,null,"unbounded")});
const mixTargets = () => ({coefficient:joint(.002,.006),unitsPerPoint:joint(100,300),
  tokensPerPoint:joint(2000000,6000000,"combined_only",["model-a","model-b"]),
  remainingTokens:joint(50000000,150000000),hours60m:joint(1,3),hours24h:joint(10,30)});
const model = (name, tokens) => ({
  modelId:name, label:name, recent:{tokens, hours:24, share:tokens ? 1 : 0, calls:3, subagentTokens:60000},
  kDiagnostic:joint(.5,1.5),unitsPerMillionTokens:est(40,40,40),
  joint:{identification:"bounded",coefficient:joint(.001,.003),ratio:joint(1,3),unitsPerPoint:joint(3,9),
    targets:modelTargets(),card:{...modelTargets(),tokensPerPoint:joint(2000000,2000000,"identified")},
    constraintCount:15,shareRange:.12,detail:"混合池只观测总点。"},
  tokensPerPoint:est(3000000,2200000,3400000), remainingTokens:est(198000000,140000000,220000000),
  hoursAtCurrentThroughput:est(17,11,24), basisText:"本窗标尺 × 本模型构成", price:{source:"official"},
  standardOnly:{tokensPerPoint:est(5000000,4000000,7000000)}, fastOnly:{remainingTokens:est(500000,400000,700000)},
});
const base = () => {
  const win={phase:"active",remainingPercent:66,remainingPoints:est(66,65.5,66.5),
    windowKey:"a",accountKey:"current",accountKeySource:"codex_account_id",windowName:"primary",windowMinutes:300,plan:"pro",limitId:"codex",
    observedAt:new Date().toISOString(),resetsAt:new Date(Date.now()+3*86400000).toISOString()};
  return {
  schemaVersion:2, provider:"codex", generatedAt:new Date().toISOString(),
  quality:{methodVersion:"codex-joint-c1",...unavailable("服务未返回本制度的前推检验结果")},
  window:win,windows:[win],binding:{windowKey:"a",basis:"先触顶窗口"},
  pace:{resetInHours:72,wall60m:{tokensPerHour:3000000,unitsPerHour:300,hoursToExhaustion:est(17,12,24)},
    wall24h:{tokensPerHour:1000000,unitsPerHour:100,hoursToExhaustion:est(93,73,98)}},
  ruler:{basis:"current_window",basisText:"实测定标",unitsPerPoint:est(240,210,307),rangeCoverage:{hits:5,tests:8},
    joint:{status:"optimal",method:"joint_c1",cardStatus:"compatible",reference:"model-b",referenceStatus:"positive",
      targets:mixTargets(),card:mixTargets(),composition:{"model-a":.55,"model-b":.45},
      sources:[{key:"w1",from:"2026-11-15T12:00Z",to:"2026-11-21T23:52Z",priceVersion:"price-v4",readings:21,responses:101,clock:"no_watermark"}],
      constraintCount:22,gapCount:2,clockConflicts:1,lagObservations:50,maxLagSeconds:12.5,conflict:[]},
    pairedTokens:9000000,pairedPoints:3,pairedUnits:720,pairedTokensByModel:[{model:"model-a",tier:"standard",tokens:9000000}]},
  rulerHistory:[{resetsAt:"2026-11-29T15:00:00Z",unitsPerPoint:250,points:93}],
  models:[model("model-a",100000)],
  };
};
const noScore = detail => ({unavailable:true,reasonCode:"no_closed_span",detail});
const noTests = {hits:0,tests:0};
const quality = () => ({
  regimeId:"weekly-a",methodVersion:"codex-joint-c1",source:"current_regime",closedWindows:3,
  trend:[3,4,5].map((day,i)=>({
    resetsAt:`2026-11-0${day}T18:00:00Z`, pointsMape:[0,6,25.4][i],
    tokenMape:i===1 ? noScore("该窗无可计分 Token <记录>") : 31+i,
    hoursMape:noScore("没有续航检验"),signedError:[-2.4,0,4.1][i],
    next10:{hits:i,tests:3},toWindowEnd:i===1 ? noTests : {hits:1,tests:2},
  })),
  next10:{hits:3,tests:9},toWindowEnd:{hits:2,tests:4},
  candidates:[],promoted:[],drift:{state:"none",windowsChecked:2,direction:"none",detail:"两窗无同向越界"},
});
const candidate = () => ({
  modelId:"gpt-6.2-astra",status:"candidate",statusText:"候选晋升（待复核）",
  k:0.9064775107745331,low:0.789931615210469,high:0.9904543927396728,blocks:26,windows:4,pairs:30,
  cardMape:11.707785392370072,candidateMape:10.505772383214946,gain:1.2020130091551255,
  quantizationFloor:10,practicalFloor:1,gainLow90:0.15480739156577475,gainHigh90:2.2713331663826795,
  pairWins:22,pairLosses:8,pairSignP:0.016124801710247987,windowWins:3,windowLosses:1,windowSignP:0.625,
});
function render(data, error = null, loading = false) {
  const nodes = new Map();
  const $ = id => {
    if(!nodes.has(id)){
      const details=new Map();
      nodes.set(id,{textContent:"",setAttribute(){},removeAttribute(){},
        querySelector(selector){return details.get(selector) || null;},
        set innerHTML(value){
          this.markup=value;details.clear();
          for(const item of value.matchAll(/class="(joint-sources|tier-compare|paired-reading)"([^>]*)>/g)){
            details.set("."+item[1],{open:/\bopen\b/.test(item[2])});
          }
        },
        get innerHTML(){return this.markup || "";}
      });
    }
    return nodes.get(id);
  };
  const providerState={forecast:data,forecastError:error,forecastLoading:loading,forecastSuccess:data?Date.now():null};
  const context={...shared,liveQuota:{current:null}, viewMode:"full",providerState, $, document:{hidden:false}, readToken:()=>"test",
    forecastRefreshMilliseconds:60000, clearTimeout(){}, setTimeout(){return 1;}};
  runInNewContext(common+"\n"+forecast+"\nrenderForecast();",context);
  return {html:$("#model-forecast-panel").innerHTML, runway:$("#quota-runway").innerHTML,
    badge:$("#model-forecast-badge").textContent, context};
}
function contextHarness() {
  const request = app.slice(app.indexOf("function advancedAnalyticsRunwayPath("),app.indexOf("function advancedAnalyticsCardIsVisible("));
  const context = app.slice(app.indexOf("function runwaySessionChoices("),app.indexOf("function renderAdvancedRunway()"));
  const node={innerHTML:"",value:""},select={innerHTML:"",value:""};
  const state={runwaySessionId:"",runwayContext:{sessionId:""},overview:{activeSessions:[]}};
  const requests=[];
  const scope={...shared,state,token:"test",document:{hidden:false},URLSearchParams,AbortController,
    $:selector=>selector==="#runway-session"?select:node,
    nonBlank:v=>v?.trim(),isRootSession:x=>!x.child,isUserTask:()=>true,sessionRowsForRender:()=>[],
    sessionDisplayTitle:x=>x.title,shortSessionId:String,advancedAnalyticsCardIsVisible:()=>true,
    formatInteger:shared.number,formatSessionTimestamp:v=>v,apiRequestWasAborted:e=>e.name==="AbortError",
    api:(path,options)=>new Promise((resolve,reject)=>requests.push({path,options,resolve,reject}))};
  runInNewContext(common+"\n"+request+"\n"+context,scope);
  return {scope,state,node,requests};
}

const contextData = () => ({
  sessionId:"A",reasonCode:"context_pair_order_statistics",detail:"按本段有序斜率计算。",
  currentContextTokens:59100,contextWindow:100000,observationEndedAt:"2026-12-10T09:00:00Z",
  latest:{observedAt:"2026-12-10T09:00:00Z",contextTokens:59100,contextWindow:100000,remainingTokens:40900},
  isStale:false,sampleCount:6,coverageMinutes:10,growthTokensPerMinute:1150,estimatedMinutesRemaining:35.5652,pairCount:15,
  interval:{method:"order_statistics",rank:1,growthLow:750,growthHigh:1550,minutesLow:26.3871,minutesHigh:54.5333}
});

function six(html) {
  assert.equal((html.match(/<th scope="col"/g)||[]).length,6);
  const headers = [...html.matchAll(/<th scope="col">([^<]+)/g)].map(m=>m[1]);
  const labels = ["每 1% 额度约","剩余可用约"];
  assert.deepEqual(headers.slice(2,4),labels,"C2: preserve the exact 3rd and 4th headings");
  for (const row of html.matchAll(/<tr class="model-[^"]*">([\s\S]*?)<\/tr>/g)) {
    assert.equal((row[1].match(/<td |<th /g)||[]).length,6);
    const mobile = [...row[1].matchAll(/<td data-label="([^"]+)"/g)].map(m=>m[1]);
    assert.deepEqual(mobile.slice(1,3),labels,"C2: compact labels must match those same columns");
  }
  assert.match(html,/每行假设剩余额度全部用于该模型，各行不能相加/);
  assert.doesNotMatch(html,/—|样本不足|暂不可估|NaN|Infinity|undefined/);
}
const tests = [
  ["shared formatter keeps missing, zero, negative and tiny costs distinct", () => {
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
  }],
  ["all six fields survive loading, no window, no models and HTTP errors", () => {
    const data=base(); data.window=null;
    for(const state of [render(null,null,true),render(data),render({...data,models:[]}),render(null,"读取失败")])six(state.html);
    assert.match(render(null,"读取失败").html,/重试/);
    assert.doesNotMatch(render(null,"读取失败").runway,/剩余 0%/);
  }],
  ["real endpoint only; refresh errors retain last-good values and show retry", async () => {
    const {context}=render(base()); let route;
    context.api=async path=>{route=path; throw Object.assign(new Error("not found"),{status:404});};
    await runInNewContext("refreshForecast()",context);
    assert.equal(route,"/api/v1/analytics/quota-forecast?provider=codex");
    const html=context.$("#model-forecast-panel").innerHTML;
    six(html);assert.match(html,/上次成功/);assert.match(html,/model-a/);assert.match(html,/未提供新版额度预测/);
    context.api=async()=>({...base(),models:[model("recovered",4)]});
    await runInNewContext("refreshForecast()",context);
    assert.match(context.$("#model-forecast-panel").innerHTML,/recovered/);
    assert.doesNotMatch(context.$("#model-forecast-panel").innerHTML,/上次成功/);
  }],
  ["wall horizons and reset comparisons come from the account forecast", () => {
    const d=base(), {context:c,runway:unverified,html}=render(d); six(html);
    assert.match(unverified,/先后待核/);
    assert.doesNotMatch(unverified,/先用尽|先重置|pace-row earlier/);
    c.liveQuota.current={lead:{...d.window,planType:d.window.plan},remainingPercent:d.window.remainingPercent};
    c.renderForecast();
    const runway=c.$("#quota-runway").innerHTML;
    assert.match(runway,/剩余 66%/);assert.match(runway,/17 小时/);assert.match(runway,/12–24/);
    assert.match(runway,/先用尽/);assert.match(runway,/先重置/);assert.match(runway,/距重置 72 小时/);
    assert.match(runway,/近 24h Token/);assert.doesNotMatch(runway,/66 小时/);
    d.pace.wall60m={...d.pace.wall60m,hoursToExhaustion:est(51,0,90),resetOrder:"exhaust_first"};
    c.renderForecast();
    assert.match(c.$("#quota-runway").innerHTML,/跨重置/);
    assert.doesNotMatch(c.$("#quota-runway").innerHTML,/先用尽|pace-row earlier/);
    const data=base();data.pace.wall60m.hoursToExhaustion=est(51,0,90);data.window.phase="stale";
    assert.match(render(data).runway,/跨重置/);assert.match(render(data).badge,/过期/);
  }],
  ["a real zero remains visible with unavailable-model reasons, no dropped rows", () => {
    const data=base();const old=model("old-unused",0);
    old.tokensPerPoint=unavailable("缺此模型的官方价格");old.remainingTokens=unavailable("需要本窗口的构成");
    old.hoursAtCurrentThroughput=unavailable("等待有吞吐的完整时段");
    data.models.unshift(old);
    const {html}=render(data);six(html);
    assert.ok(html.indexOf("old-unused")>html.indexOf("model-a"));
    for(const text of ["近 24 小时未使用","缺此模型的官方价格","需要本窗口的构成","等待有吞吐的完整时段"])assert.ok(html.includes(text));
  }],
  ["hover values and both bounds round-trip in native units, not ten-thousands", () => {
    const data = base(), m = data.models[0];
    m.tokensPerPoint = est(9654620.596147, 8505654.728817, 12338721.533035);
    m.remainingTokens = est(210227207.70703, 171980010.2031, 287864000.2511);
    m.hoursAtCurrentThroughput = est(3.464395, 2.8341, 4.743791);
    const {html} = render(data);
    const titles = [...html.matchAll(/class="range-reading[^"]*" title="([^"]+)"/g)].map(match=>match[1]);
    assert.equal(titles.length,3);
    [m.tokensPerPoint, m.remainingTokens, m.hoursAtCurrentThroughput].forEach((e,i) => {
      const units = i<2 ? " Token" : " 小时";
      const parts = titles[i].split(/ · | 至 /);
      assert.ok(parts.every(p => p.endsWith(units)),titles[i]);
      assert.deepEqual(parts.map(p=>Number(p.slice(0,-units.length).replaceAll(",",""))),[e.value,e.low,e.high]);
    });
    assert.match(titles[0], /^9,654,620\.596147 Token/);
    assert.match(html, /965\.5 万/);
  }],
  ["three numeric intervals, units, tiers, child usage and parallel scenarios are visible", () => {
    const data=base(); data.models[0].scenarios=[{label:"套餐 3× 情景",hours:est(5,4,6)}];
    const {html}=render(data);six(html);
    assert.equal((html.match(/class="range-track"/g)||[]).length,3);
    for (const label of ["其中子代理 6.0 万","300 万","220–340","1.98 亿","1.4–2.2 亿","11–24","标准","快速","套餐 3× 情景","5 小时","前推完整命中 5/8","额度标尺随窗口变化"]) assert.ok(html.includes(label),label);
  }],
  ["same-span observed Token ratio is separate from 24h usage and declared units", () => {
    const data=base();
    assert.match(render(data).html,/本窗实测平均每 1% ≈ 3,000,000 Token/);
    data.ruler.basis="previous_window";
    assert.match(render(data).html,/上窗实测平均每 1% ≈ 3,000,000 Token/);
    data.ruler.basis="rate_card_only";
    assert.doesNotMatch(render(data).html,/实测平均每 1%/);assert.match(render(data).html,/只有费率卡/);
    data.ruler.basis="current_window";data.ruler.pairedPoints=0;
    assert.doesNotMatch(render(data).html,/实测平均每 1%/);
    data.ruler.pairedPoints=3;data.ruler.pairedTokens=unavailable("精确事件缺口");
    assert.match(render(data).html,/精确事件缺口/);
  }],
  ["H2 conflicting readings: keep the adopted ruler separate from the conditional one and preserve every model",()=>{
    const d=base(), original=render(d);
    d.ruler.change={level:"L1",state:"conflict",basis:"H2",kind:"undetermined",at:d.generatedAt,point:19,
      from:d.ruler.unitsPerPoint,to:est(420,390,490),text:"同窗 39→19，未同源复核。 对照 60 分钟 2 点/小时，24 小时 1 点/小时。"};
    d.window.usedPercent=34;
    d.ruler.basisText+="。 同窗 39→19，未同源复核。";
    d.models[0].scenarios=["unchanged","recent_scale","resume"].map((id,i)=>({id,
      tokensPerPoint:est(4000000+i*1000000,3000000,7000000),remainingTokens:est(66000000,55000000,77000000),
      hours:est(12,10,14),resetOrder:"reset_first"}));
    const {html,runway,context:c}=render(d);
    six(html);
    const main=doc=>doc.match(/<table class="forecast-table forecast-models">[\s\S]*?<\/table>/)[0];
    const nativeReadings=doc=>[...main(doc).matchAll(/class="range-reading[^"]*" title="([^"]+)"/g)].map(hit=>hit[1]);
    assert.deepEqual(nativeReadings(html),nativeReadings(original.html));
    assert.match(main(html),/按末报试算/);
    assert.match(html,/主表和原标尺对照都按末报余量试算/);
    assert.match(runway,/末报余量 66%.*实际余量待核/);
    assert.match(c.$("#forecast-announcement").textContent,/主表按末报余量试算/);
    c.matchMedia=()=>({matches:true});c.renderForecast();
    assert.match(c.$("#quota-quick").innerHTML,/末报余量 66%.*试算/);
    c.viewMode="overlay";c.renderForecast();
    assert.match(c.$("#overlay-pace").textContent,/按末报余量试算/);
    for(const doc of [html,runway]){
      assert.match(doc,/回落待核/);assert.match(doc,/检出 .*回落读数 19%/);assert.match(doc,/最新已用 34%/);
      assert.match(doc,/主表.*原标尺.*240/);assert.match(doc,/若回落有效.*420/);
      assert.doesNotMatch(doc,/识别时|标尺已更新|每点多|每点少|总额调整/);
      assert.match(doc,/href="#forecast-change-comparison"/);
    }
    assert.match(c.$("#forecast-announcement").textContent,/回落待核/);
    assert.equal(html.split("同窗 39→19").length-1,1);
    assert.equal(html.split("对照 60 分钟 2 点/小时").length-1,1);
    assert.doesNotMatch(runway,/对照 60 分钟 2 点/);
    const block=html.slice(html.indexOf('id="forecast-change-comparison"'),html.indexOf('class="joint-summary"'));
    for (const value of ["model-a","主表","300 万","沿用原标尺","400 万","若回落有效","500 万","300–700","6,600 万","12 小时","10–14","先后待核"])assert.ok(block.includes(value),value);
    assert.doesNotMatch(block,/先重置|先用尽/);
    for(const id of ["recent_scale","unchanged","resume"])assert.equal(html.split('data-scenario="'+id+'"').length-1,1);
    assert.doesNotMatch(block,/恢复活跃/);
  }],
  ["H2: label the adopted original once, but retain both rows when an interval or reset differs",()=>{
    const d=base(),m=d.models[0];
    d.ruler.change={level:"L1",state:"conflict",basis:"H2",kind:"undetermined",from:d.ruler.unitsPerPoint,to:est(400,391,415)};
    const same={id:"unchanged",tokensPerPoint:m.tokensPerPoint,remainingTokens:{...m.remainingTokens},hours:m.hoursAtCurrentThroughput};
    m.scenarios=[same];
    const merged=render(d).html;
    assert.match(merged,/主表 · 沿用原标尺/);
    assert.match(merged,/data-scenario="unchanged"/);assert.doesNotMatch(merged,/data-scenario="primary"/);
    same.remainingTokens.high=355000000;
    const changed=render(d).html;
    assert.match(changed,/data-scenario="primary"/);assert.match(changed,/3.55 亿/);
    same.remainingTokens=m.remainingTokens;same.resetOrder="reset_first";
    assert.match(render(d).html,/data-scenario="primary"/);
  }],

  ["H2 corroborates a lower reading, not a new capacity; carry, provisional and missing rulers stay separate",()=>{
    const d=base();const before=est(100,90,120),gap=unavailable("跨界扣费未核实");
    d.ruler.change={state:"confirmed",level:"L1",basis:"H2",kind:"undetermined",at:d.generatedAt,
      from:before,to:gap,point:19,text:"两次读数一致。"};
    d.ruler.unitsPerPoint=unavailable("未取得回落后的配对");
    d.models[0].scenarios=[{id:"recent_scale",label:"按跨界可能扣费范围换算",tokensPerPoint:est(4900000,3000000,5000000),
      remainingTokens:est(56000000,42000000,60000000),hours:est(8,6,11),resetOrder:"cross_reset"}];
    const missing=render(d);
    assert.match(missing.html,/回落已复核.*原因未定/);
    assert.doesNotMatch(missing.html,/主表按末报余量试算/);
    for(const label of ["原标尺","跨界扣费未核实","未取得回落后的配对","若累计消耗保留","490 万","跨重置"])assert.ok(missing.html.includes(label),label);
    assert.doesNotMatch(missing.context.$("#forecast-announcement").textContent,/标尺已更新|额度已调整/);
    d.ruler.pairedPoints=1;d.ruler.unitsPerPoint=d.ruler.change.to={value:6.92,low:3.46,high:null,oneSided:"lower",reason:"首格未完整"};
    const provisional=render(d);
    assert.match(provisional.html,/首段暂估.*6\.92.*≥ 3\.46/);
    d.ruler.pairedPoints=4;d.ruler.unitsPerPoint=d.ruler.change.to=est(180,144,240);
    const full=render(d);
    for(const doc of [full.html,full.runway,full.context.$("#forecast-announcement").textContent]){
      assert.match(doc,/回落已复核/);
      assert.doesNotMatch(doc,/标尺已更新|识别时|每点多|总额调整|额度已调整/);
    }
    assert.match(full.html,/主表.*回落后.*180/);
  }],
  ["repeat a shared missing reason only once per comparison row without masking independent gaps",()=>{
    const d=base(),m=d.models[0],missing=unavailable("尚无回落后配对");
    d.ruler.change={state:"confirmed",level:"L1",basis:"H2",kind:"undetermined",to:missing};
    m.tokensPerPoint=m.remainingTokens=m.hoursAtCurrentThroughput=missing;
    m.scenarios=[{id:"unchanged",tokensPerPoint:est(3000000,2000000,5000000),remainingTokens:missing,hours:unavailable("缺时速")}];
    const block=render(d).html.split('id="forecast-change-comparison"')[1].split('class="joint-summary"')[0];
    assert.equal(block.split("尚无回落后配对").length-1,2);
    assert.match(block,/300 万/);assert.match(block,/缺时速/);
  }],

  ["A-24 applies only to conflicting same-window drops; absolute old bounds and the low case are independent",()=>{
    const d=base(),m=d.models[0],old=est(4000000,3100000,5000000),recent=est(8000000,6200000,12000000);
    d.ruler.change={level:"L1",state:"conflict",basis:"H2",kind:"undetermined",from:d.ruler.unitsPerPoint,
      to:est(435,390,530),at:d.generatedAt,point:19,boundary:{
        highPercent:39,highAt:"2026-12-11T01:37:40.087Z",usedLower:38.0009,
        lag:{greaterThanSeconds:218532.2138,highPercent:25,highAt:"2026-12-09T19:05:45.511Z",lowPercent:23,lowAt:"2026-12-12T07:47:57.724Z"},
        old:{remainingPointsUpper:62.0001,hours60mUpper:148.11001,hours24hUpper:191.6801},
        low:{remainingPoints:est(75,74,76),hours60m:est(365,300.267,400.251),hours24h:est(475,410,530)},
        detail:"独立核对 <界限>，两种解释分别计量。"}};
    m.scenarios=[{id:"recent_scale",tokensPerPoint:recent},{id:"unchanged",tokensPerPoint:old}];
    m.boundary={old:{remainingTokensUpper:124297673.32,hours60mUpper:84.301,hours24hUpper:313.401},
      low:{remainingTokens:est(600000000,440000000,620000000),hours60m:est(888,654,910),hours24h:est(999,890,1200)}};
    d.ruler.change.text="原有证据。 "+d.ruler.change.boundary.detail;
    const {html,runway,context}=render(d);six(html);
    assert.equal(html.split("独立核对 &lt;界限&gt;").length-1,1);
    assert.equal(context.$("#forecast-announcement").textContent.split("独立核对").length-1,1);
    assert.match(html,/原有证据。/);
    for(const s of ["独立核对 &lt;界限&gt;","全窗高位 39%","至少已用 38 点","至多 62.001 点","至多 148.12 小时","至多 191.69 小时",
      "若低位有效","75 点","300.26–400.26","超过 60 小时 42 分 12.213 秒","25%","23%","19:05:45.511","07:47:57.724",
      "至多 124,297,674 Token","至多 84.31 小时","至多 313.41 小时","888 小时","999 小时","600,000,000 Token","4,000,000 Token","8,000,000 Token"])assert.ok(html.includes(s),s);
    assert.doesNotMatch(html,/<界限>|12\.214 秒|至多 124,297,673 Token|至多 148\.11 小时/);
    assert.match(runway,/若旧制度稳定.*至多 62\.001 点.*若低位有效.*75 点（74–76）/);assert.ok(context.$("#forecast-announcement").textContent.includes(d.ruler.change.boundary.detail));
    d.ruler.change.text="原有证据。";
    const main=html.match(/<table class="forecast-table forecast-models">[\s\S]*?<\/table>/)[0];
    assert.match(main,/1\.98 亿/);assert.doesNotMatch(main,/至多/);
    assert.match(main,/href="#forecast-boundary-model-a"/);assert.match(html,/id="forecast-boundary-model-a"/);
    for(const phase of ["reset_pending","credits","exhausted","no_window"]){
      const inactive=structuredClone(d);inactive.window.phase=phase;
      assert.doesNotMatch(render(inactive).html,/独立核对|124,297,674|至多 62\.001/);
    }
    for(const patch of [{basis:"H3",state:"undetermined"},{basis:"H2",state:"confirmed"},{basis:"H2",state:"none"},{basis:"joint_review",state:"undetermined",level:"L2"}]){
      const invalid=structuredClone(d);Object.assign(invalid.ruler.change,patch);
      const other=render(invalid);
      for(const artifact of [other.html,other.runway,other.context.$("#forecast-announcement").textContent])assert.doesNotMatch(artifact,/独立核对|124,297,674|至多 62\.001/);
    }
    delete d.ruler.change.boundary;
    const legacy=render(d);
    assert.doesNotMatch(legacy.html,/124,297,674|至多 66/);assert.match(legacy.html,/按末报余量试算/);
  }],
  ["A-24 literal zero survives; U carries its own explanation without borrowing another horizon",()=>{
    const d=base(),m=d.models[0];
    d.ruler.change={basis:"H2",state:"conflict",kind:"undetermined",boundary:{highPercent:32,
      usedLower:unavailable("无法对应量化族"),lag:unavailable("没有可用的时点对"),detail:"较低读数待复核。",
      old:{remainingPointsUpper:0,hours60mUpper:0,hours24hUpper:unavailable("无 24 小时计价")},
      low:{remainingPoints:unavailable("低位没给余点"),hours60m:est(0,0,0),hours24h:unavailable("低位缺 24 小时")} }};
    m.boundary={old:{remainingTokensUpper:0,hours60mUpper:unavailable("该模型没速度"),hours24hUpper:0},
      low:{remainingTokens:unavailable("低位缺构成"),hours60m:est(0,0,0),hours24h:est(1,0,2)}};
    const {html}=render(d);six(html);
    for(const s of ["至多 0 点","至多 0 小时","至多 0 Token","无法对应量化族","没有可用的时点对","无 24 小时计价","低位没给余点",
      "低位缺 24 小时","该模型没速度","低位缺构成","较低读数待复核。"])assert.ok(html.includes(s),s);
  }],

  ["H3 separates the integrated estimate from delayed settlement, external use and capacity contrasts",()=>{
    const d=base();d.ruler.change={state:"undetermined",level:"L1",basis:"H3",kind:"undetermined",
      from:est(107,104,111),to:est(86,79,95),at:d.generatedAt,point:41,text:"缺少确定结算范围。"};
    d.ruler.unitsPerPoint=est(88,86,91);
    d.models[0].scenarios=["external","capacity_drop"].map(id=>({id,tokensPerPoint:est(5000000,4000000,6000000),
      remainingTokens:est(34000000,32000000,36000000),hours:est(11,8,15),resetOrder:"exhaust_first"}));
    const {html,runway,context}=render(d);
    for(const doc of [html,runway,context.$("#forecast-announcement").textContent]){
      for(const label of ["延后结算","外部用量","额度下调"])assert.ok(doc.includes(label),label);
      assert.doesNotMatch(doc,/标尺已更新|识别时|每点少/);
    }
    assert.match(html,/主表.*整窗.*88/);assert.match(html,/若延后结算或外用.*107/);assert.match(html,/若累计消耗保留且额度下调.*86/);
    assert.doesNotMatch(html,/按外部用量/);
    const before=html.indexOf('class="joint-summary"');
    for(const id of ["external","capacity_drop"])assert.ok(html.slice(0,before).includes('data-scenario="'+id+'"'));
  }],
  ["L2 unresolved evidence never borrows the H3 diagnosis; no-change rendering has no extra panel",()=>{
    const d=base();
    assert.doesNotMatch(render(d).html,/forecast-change-comparison/);
    d.ruler.change={level:"L2",basis:"joint_review",state:"undetermined",kind:"undetermined",
      from:est(220,206,270),to:est(320,281,341),text:"联合约束仍待核。",affectedModels:["a<b"]};
    const {html,runway,context}=render(d);
    for(const doc of [html,runway,context.$("#forecast-announcement").textContent]){
      assert.match(doc,/标尺变化待核/);assert.doesNotMatch(doc,/外部用量|额度下调|延后结算|标尺已更新/);
    }
    assert.match(html,/对照 · 近段标尺.*320/);assert.match(html,/a&lt;b/);
  }],

  ["UX23: one visible idle reason covers both plan durations, without replacing any usable result",()=>{
    const d=base(),m=d.models[0];
    const idle={unavailable:true,reasonCode:"idle",detail:"近 60 分钟没有本机调用；恢复后按账户 Token 速度换算。"};
    m.hoursAtCurrentThroughput=idle;
    d.pace.wall60m={tokensPerHour:0,unitsPerHour:0,hoursToExhaustion:idle};
    const alt={id:"included_3x",label:"套餐 3× 情景",tokensPerPoint:est(48338000,40360000,59930000),remainingTokens:est(3819000000,3430000000,5201000000),hours:{...idle}};
    m.scenarios=[{id:"card",hours:{...idle}},alt];
    d.models.push({...model("other",0),hoursAtCurrentThroughput:idle});
    const row=html=>html.match(/<table class="forecast-table forecast-models">[\s\S]*?<tbody>([\s\S]*?)<\/tr>/)[1];
    const first=render(d).html;six(first);
    assert.equal(first.split("恢复后按账户 Token 速度换算").length-1,1);
    const primary=row(first);
    for (const n of ["300 万","220–340","3× 4,833.8 万","4,036–5,993 万","1.98 亿","3× 38.19 亿","34.3–52.01 亿","两种情景","近 60 分钟无调用"])assert.ok(primary.includes(n),n);
    assert.equal(primary.split("近 60 分钟无调用").length-1,1);
    assert.doesNotMatch(primary,/恢复后|0 小时/);
    assert.ok(first.indexOf("恢复后按账户 Token 速度换算")<first.indexOf('<table class="forecast-table forecast-models">'));
    alt.hours=est(8,7,10);
    assert.match(row(render(d).html),/近 60 分钟无调用[\s\S]*3× 8 小时[\s\S]*7–10/);
    m.hoursAtCurrentThroughput=est(4,3,5);alt.hours=idle;
    assert.match(row(render(d).html),/4 小时[\s\S]*3× 近 60 分钟无调用/);
    alt.hours=unavailable("另一情景缺配对");
    assert.match(row(render(d).html),/4 小时[\s\S]*另一情景缺配对/);
  }],

  ["change hint, excluded spans, missing credit observations and escaped labels", () => {
    const data=base();data.models[0].label="<script>alert(1)</script>";
    data.ruler.excludedSpans=[{},{}];
    data.ruler.changeCandidate={status:"candidate",since:data.generatedAt,recentUnitsPerPoint:est(231,204,295),text:"保留整窗标尺"};
    data.credits=unavailable("没有同账户余额");
    data.pace.officialTrend24h={hoursToExhaustion:unavailable("无正向消耗")};
    const {html}=render(data);six(html);
    for(const label of ["可能的标尺变化","231 单位","204–295","保留整窗标尺","排除 2 段","没有同账户余额","无正向消耗"])assert.ok(html.includes(label),label);
    assert.doesNotMatch(html,/<script>/);
  }],
  ["Claude missing token mix does not turn 100 percent remaining into zero tokens", () => {
    const panel={};const source=providers.slice(providers.indexOf("function formatWindowRange("),providers.indexOf("function renderClaudeAccountModels("));
    const data={fiveHour:{capacityUsd:82.22,remainingUsd:82.22,capacityTokens:null,remainingTokens:null,usedPercent:0,models:[{label:"unpriced",costPerActiveHour:null}]},
      desktopQuota:{observedAt:"2026-01-01T00:00:00Z",fiveHourPercent:0},models:[]};
    runInNewContext(common+source+"\nrenderClaudeWindow(data);",{...shared,data,$:sel=>sel==="#claude-block"?panel:{},document:{querySelectorAll:()=>[]}});
    assert.match(panel.innerHTML,/100%/);assert.match(panel.innerHTML,/Token 未知（缺本窗构成）/);
    assert.doesNotMatch(panel.innerHTML,/约 0 Token|—/);assert.match(panel.innerHTML,/unpriced/);
    assert.match(panel.innerHTML,/过期/);
  }],
  ["v0.3: bounds stay one-sided and unavailable codes form a closed set", () => {
    const data=base();
    data.models[0].tokensPerPoint = {value:2000000,low:1000000,high:null,oneSided:"lower",reason:"只有一个百分点，未约束上界"};
    data.pace.wall60m.hoursToExhaustion={value:2,low:1,high:null,oneSided:"lower",reason:"上界开放"};
    const {html,runway}=render(data);
    six(html);
    assert.match(html,/200 万[\s\S]+≥ 100 万[\s\S]+未约束上界/);
    assert.match(html,/2,000,000 Token · 下界 1,000,000 Token/);
    assert.match(runway,/上界开放/);
    for(const code of ["no_official_readings","no_closed_span","observations_missing","unpriced","no_positive_trend","idle","unknown_tier"]){
      const reason={unavailable:true,reasonCode:code,detail:"具体观察 "+code};
      assert.equal(shared.reasonText(reason),reason.detail);
    }
    const unexpected={unavailable:true,reasonCode:"other",detail:"should not leak"};
    assert.match(shared.reasonText(unexpected),/未约定/);
    data.models[0].tokensPerPoint=unexpected;
    assert.doesNotMatch(render(data).html,/should not leak/);
  }],
  ["v0.3: account pace, idle recovery, unit share and credit scenarios are independent", async () => {
    const data=base();
    data.pace.idle={lastActiveRate:1250000, idleMinutes:135, from:data.generatedAt,to:data.generatedAt,hoursToExhaustion:est(5,3,6)};
    data.pace.wall60m.hoursToExhaustion=unavailable("无近期用量");
    data.models[0].recent.unitShare=.77;data.models[0].recent.share=.54;
    const wall={creditsPerHour:6.5,hoursToExhaustion:est(8,7,9),creditsToReset:est(87,75,98)};
    data.credits={balance:"27233.7413390000",state:"credits",burn:{wall60m:wall,wall24h:wall,scenarios:[
      {id:"sol61_fast_1x",label:"付费 Fast 1×",ratio:est(.7,.6,.8),segments:4,wall60m:wall,wall24h:wall}]}};
    const {html,runway,context}=render(data);
    assert.match(runway,/近 60 分钟无消耗；按最近活跃时速度 125\.0 万 Token\/小时，约 [\s\S]*5 小时/);
    assert.match(runway,/width:77%[\s\S]*width:54%/);
    assert.match(html,/27,233\.74 credits/);assert.match(html,/title="27233\.7413390000"/);
    assert.match(html,/付费 Fast 1×/);assert.match(html,/6\.5 credits\/小时/);
    let copied;context.navigator={clipboard:{writeText:async value=>{copied=value;}}};
    context.button={dataset:{copyBalance:data.credits.balance},querySelector:()=>({})};
    await runInNewContext("copyBalance(button)",context);
    assert.equal(copied,data.credits.balance);
  }],
  ["v0.4: window selection, prediction horizons, k, composition and changes are distinct", () => {
    const data=base();
    const m=data.models[0];m.compositionRange={low:1000000,high:5000000,hours:9};
    m.kDiagnostic=joint(.92,.92,"identified");
    m.scenarios=["card","included_3x","recent_scale","unchanged","external","capacity_drop"].map(id=>
      ({id,remainingTokens:est(800000,600000,1000000),hours:est(45,40,75),resetOrder:"cross_reset"}));
    data.window={...data.window,windowKey:"a",windowName:"primary",accountKey:"current",windowMinutes:300};
    data.windows=[data.window,{windowKey:"b",accountKey:"current",windowMinutes:10080,remainingPercent:88},
      {windowKey:"c",accountKey:"other",windowMinutes:300,remainingPercent:82}];
    data.binding={windowKey:"a",basis:"先触顶窗口"};
    data.validation={next10:{n:4,expectedCoverage:.6,hits:3,tests:5},toWindowEnd:{n:10,expectedCoverage:.818,hits:7,tests:11},rollingMape:13.06,tokenMape:48.73};
    data.ruler.change={level:"L2",state:"confirmed",basis:"fast_path",from:est(100,98,102),to:est(50,47,53),point:62,at:data.generatedAt,
      kind:"scale_compatible",alpha:{low:1.7,high:2.2},text:"共同缩放"};
    const {html}=render(data);six(html);
    for(const label of ["先触顶窗口","剩余 88%","标尺已更新","62%","共同缩放","1.7–2.2","按近期构成：100–500","k = 1/r","0.92","定标样本 仅 4 组","3/5","7/11","期望覆盖 60.0%","13.06%","48.73%","跨重置","按近段标尺","若未调整","套餐 3×","按外部用量","按额度下调"])assert.ok(html.includes(label),label);
    assert.doesNotMatch(html,/剩余 82%/);
    assert.match(html,/<summary><b>同一构成[\s\S]*500 万[\s\S]*缺档位费率[\s\S]*<\/summary>/);
  }],
  ["v0.4: only the supplied main targets enter the six columns; joint and conditional results stay distinct",()=>{
    const d=base(), m=d.models[0], q=quality();
    d.quality=q; q.next10={hits:3,tests:9,partial:4,censored:2};
    q.trend[0].next10={hits:1,tests:4,partial:2,censored:1};
    d.pace.officialTrend24h={pointsPerHour:1.23};
    const {html,runway}=render(d);six(html);
    const primary=html.match(/<table class="forecast-table forecast-models">[\s\S]*?<\/table>/)[0];
    assert.match(primary,/300 万/);assert.doesNotMatch(primary,/150 万|200 万/);
    for(const text of ["仅组合可辨","model-a 55.0%","model-b 45.0%","联合范围","卡价条件","区间内的相对误差折中",
      "150 万","100–300","≤ 4,800 万","≥ 8 小时","15 条约束","12.0%","price-v4","时钟歧义 1",
      "部分相交 4","相离 2","含删失 2","近 24 小时官方趋势 1.23 点/小时"])assert.ok(html.includes(text),text);
    for(const doc of [html,runway]){
      assert.match(doc,/近 60 分钟[\s\S]*300\.0 万 Token\/h[\s\S]*3\.88 点\/h/);
      assert.match(doc,/近 24 小时[\s\S]*100\.0 万 Token\/h[\s\S]*0\.71 点\/h/);
    }
    const sources=html.slice(html.indexOf('class="joint-sources"'));
    const evidence=sources.slice(0,sources.indexOf("</details>"));
    assert.ok(evidence.startsWith('class="joint-sources"'));
    assert.equal(evidence.slice(0,evidence.indexOf(">")).includes("open"),false);
    assert.match(evidence,/<summary>1 组计量证据 · 最近一组 .*21 个读数 · 101 次响应 · price-v4<\/summary>/);
    assert.doesNotMatch(evidence,/w1/);
    d.ruler.joint.cardStatus="incompatible";
    d.ruler.joint.conflict=[{at:d.generatedAt,models:["model-a","<model-b>"],sourceKeys:["w1"]}];
    m.joint.targets.tokensPerPoint=joint(0,null,"unbounded");
    const conflict=render(d);six(conflict.html);
    for(const doc of [conflict.html,conflict.runway])assert.match(doc,/不相容的卡价对照/);
    assert.match(conflict.html,/≥ 0 万 · 无上界/);assert.match(conflict.html,/&lt;model-b&gt;/);
    assert.doesNotMatch(conflict.html,/卡价条件|<model-b>/);
  }],
  ["joint targets: one-sided endpoints, genuine zero, unresolved evidence and unknown applicability",()=>{
    const {context}=render(base());
    const show=t=>context.jointReading(t,n=>String(n)," 小时");
    assert.match(show(joint(0,0,"zero")),/>0 小时</);
    assert.match(show(joint(0,.001,"zero_lower")),/≤ 0\.001 小时/);
    assert.match(show(joint(1,null,"unbounded")),/≥ 1 小时/);
    assert.match(show({...joint(2,null,"unbounded"),value:777}),/≥ 2 小时/);
    assert.doesNotMatch(show({...joint(2,null,"unbounded"),value:777}),/777|圆点/);
    assert.match(show({...joint(null,null,"unresolved"),detail:"时间边界未定"}),/时间边界未定/);
    for(const [status,text] of [["infeasible","约束冲突"],["not_applicable","不适用"],["applicability_unknown","适用性未明"]]){
      assert.ok(show(joint(null,null,status)).includes(text),text);
    }
    assert.match(show(unavailable("缺少该档位")),/缺少该档位/);
  }],
  ["v0.4: reject previous, unbound and older packets without exposing their values",async()=>{
    const valid=base(), {context}=render(valid);
    const request=async result=>{
      context.api=async(_,opts)=>{assert.equal(opts.cache,"no-store");return result;};
      await context.refreshForecast();return context.$("#model-forecast-panel").innerHTML;
    };
    for(const alter of [d=>delete d.ruler.joint,d=>delete d.models[0].joint,
      d=>d.models[0].kDiagnostic={median:10},d=>d.quality={methodVersion:"old"},d=>delete d.quality,
      d=>d.binding.windowKey=null,d=>d.windows=[],d=>d.windows=[{...d.window,accountKey:"wrong"}],
      d=>d.generatedAt=new Date(Date.now()-120000).toISOString()]){
      const old=base();old.models[0].label="wrong-method";alter(old);
      const html=await request(old);
      assert.match(html,/上次成功/);assert.doesNotMatch(html,/wrong-method/);
    }
    const recovered=await request(base());
    assert.doesNotMatch(recovered,/上次成功|读取失败/);
  }],
  ["v0.4: an account change clears all old readings even on a failed refresh",async()=>{
    const {context}=render(base());context.providerState.provider="codex";
    context.liveQuota.current={key:"next",lead:{accountKey:"next",accountKeySource:"codex_account_id"},remainingPercent:66};
    context.api=async()=>base();
    context.syncLiveForecast();
    await new Promise(resolve=>setImmediate(resolve));
    for(const id of ["#quota-runway","#model-forecast-panel","#quota-rate-observations"]){
      assert.doesNotMatch(context.$(id).innerHTML,/model-a|17 小时|3\.88 点/);
    }
    assert.match(context.$("#model-forecast-panel").innerHTML,/账户已切换/);
    const next=base();next.window.accountKey="next";next.models[0].label="next-model";
    context.api=async()=>next;await context.refreshForecast();
    assert.match(context.$("#model-forecast-panel").innerHTML,/next-model/);
  }],
  ["only verified Codex IDs in the same namespace compare, independently of percent and reset jitter",()=>{
    const d=base(), {context}=render(d), test=(lead,win=d.window)=>{
      context.liveQuota.current={lead,remainingPercent:66};
      return context.liveDifference({...d,window:win});
    };
    const {windowName,windowMinutes,resetsAt,plan,accountKeySource}=d.window;
    const live={windowName,windowMinutes,resetsAt,planType:plan,accountKey:"bbbbbbbbbb",accountKeySource};
    assert.equal(test(live),"account");
    for (const patch of [{accountKey:null},{accountKey:"local"},{accountKeySource:null},{accountKeySource:"email"},{hasConflict:true}]) {
      assert.notEqual(test({...live,...patch}),"account");
      assert.notEqual(test(live,{...d.window,...patch}),"account");
    }
    live.accountKey=d.window.accountKey;
    assert.equal(test(live),null);
    assert.equal(test({...live,planType:"plus"}),"plan");
    assert.equal(test({...live,windowMinutes:10080}),"window");
    assert.equal(test({...live,windowName:"secondary"}),"window");
    assert.equal(test(live,{...d.window,limitId:"different"}),"window");
    const offset=new Date(Date.parse(resetsAt)+2000).toISOString();
    assert.equal(test({...live,resetsAt:offset}),"reset");
    d.diagnostics={rawResetSeconds:[Math.floor(Date.parse(offset)/1000)]};
    assert.equal(test({...live,resetsAt:offset}),null);
    assert.match(app,/JSON\.stringify\(\[lead\.accountKeySource,lead\.accountKey,lead\.planType/);
  }],
  ["a same-reading account switch invalidates an in-flight request before the first forecast",async()=>{
    const {context}=render(null),requests=[];
    context.providerState.provider="codex";
    context.api=()=>new Promise(resolve=>requests.push(resolve));
    const change=key=>context.liveQuota.current={key,lead:{accountKeySource:"codex_account_id",accountKey:key},remainingPercent:66};
    change("one");const old=context.refreshForecast();
    change("two");context.syncLiveForecast();
    assert.equal(requests.length,2);
    const current=base();current.window.accountKey="two";requests[1](current);
    await new Promise(resolve=>setImmediate(resolve));
    const late=base();late.window.accountKey="one";requests[0](late);await old;
    assert.equal(context.providerState.forecast.window.accountKey,"two");
    assert.equal(context.providerState.forecastError,null);
  }],
  ["v0.4: expired estimates are historical on the full, compact and overlay paths",()=>{
    const data=base();data.window.resetsAt=new Date(Date.now()-1000).toISOString();
    const {context,html,runway}=render(data);
    for(const doc of [html,runway]){assert.match(doc,/上次估算/);assert.match(doc,/17 小时/);assert.match(doc,/重试预测/);}
    context.matchMedia=()=>({matches:true});
    context.liveQuota.current={lead:{resetsAt:new Date(Date.now()+3600000).toISOString()},remainingPercent:97};
    context.renderForecast();
    assert.match(context.$("#quota-quick").innerHTML,/97%[\s\S]*新窗待更新/);
    assert.doesNotMatch(context.$("#quota-quick").innerHTML,/先用尽/);
    context.viewMode="overlay";context.renderForecast();
    assert.match(context.$("#overlay-pace").textContent,/上次估算/);
  }],
  ["C3: disclosure state survives render, loading, error and new data, then clears for a new identity",async()=>{
    const d=base(),{context:c}=render(d),panel=c.$("#model-forecast-panel");
    const selectors=[".joint-sources",".paired-reading",".tier-compare"];
    const check=value=>selectors.forEach(s=>assert.equal(panel.querySelector(s)?.open,value,s));
    check(false);
    for(const s of selectors)panel.querySelector(s).open=true;
    c.renderForecast();check(true);
    let done;
    c.api=()=>new Promise(resolve=>done=resolve);
    const wait=c.refreshForecast();check(true);
    const next=base();next.ruler.joint.sources[0].responses=134;
    done(next);await wait;check(true);assert.match(panel.innerHTML,/134 次响应/);
    c.api=async()=>{throw new Error("offline");};
    await c.refreshForecast();check(true);assert.match(panel.innerHTML,/重试预测/);
    c.liveQuota.current={key:"next",lead:{accountKey:"next",accountKeySource:"codex_account_id"},remainingPercent:66};
    const switched=base();switched.window.accountKey="next";switched.models[0].label="new model";
    c.api=async()=>switched;
    await c.refreshForecast();check(false);assert.match(panel.innerHTML,/new model/);
  }],
  ["C3: latest evidence is by instant, not array order or an undated group",()=>{
    const d=base();
    const source=to=>({to,from:"2026-10-01T14:20:00Z",readings:7,responses:8,priceVersion:"old"});
    const summary=()=>render(d).html.split('class="joint-sources"')[1].split("</summary>")[0];
    d.ruler.joint.sources=[];
    assert.match(summary(),/0 组计量证据 · 未取得同窗官方读数与响应/);
    d.ruler.joint.sources=[source(null),source("not a date")];
    assert.match(summary(),/2 组计量证据 · .*结束时间/);assert.doesNotMatch(summary(),/最近一组/);
    d.ruler.joint.sources.push({...source("2026-12-01T11:00:00-05:00"),readings:17,responses:29,priceVersion:"v-new"},
       source("2026-12-01T15:59:00Z"),source(undefined));
    assert.match(summary(),/5 组计量证据 · 最近一组 .*17 个读数 · 29 次响应 · v-new/);
    assert.doesNotMatch(summary(),/old/);
  }],
  ["local 24h records survive a stopped forecast and never supply account usage or quota",async()=>{
    const {context:c}=render(null,null,true), panel=c.$("#model-forecast-panel");
    const detail={scope:"local_all_accounts",from:"2026-12-11T06:00Z",to:"2026-12-12T06:00Z",
      models:[{modelId:null,calls:1,tokens:0,subagentTokens:0},{modelId:"ledger <A>",calls:63,tokens:800000,subagentTokens:200000}]};
    c.acceptUsageLedger(detail);
    six(panel.innerHTML);
    for(const text of ["整机","全部账户","ledger &lt;A&gt;","63 条","其中子代理","20.0 万","80.0 万","模型未归属","读取中"])assert.ok(panel.innerHTML.includes(text),text);
    assert.doesNotMatch(panel.innerHTML,/63 次|<A>|range-track/);
    c.acceptUsageLedger({...detail,scope:"other",models:[]});
    c.acceptUsageLedger({...detail,to:"2026-12-11T05:00Z",models:[]});
    c.providerState.forecastLoading=false;
    c.api=async()=>{throw Object.assign(new Error("offline"),{name:"AbortError"});};
    await c.refreshForecast();
    assert.match(panel.innerHTML,/预测请求超时/);assert.match(panel.innerHTML,/ledger &lt;A&gt;/);
    c.api=async()=>base();await c.refreshForecast();
    assert.doesNotMatch(panel.innerHTML,/ledger &lt;A&gt;/);assert.match(panel.innerHTML,/model-a/);
    c.api=async()=>{throw new Error("offline");};await c.refreshForecast();
    assert.match(panel.innerHTML,/ledger &lt;A&gt;/);assert.match(panel.innerHTML,/上次估算/);
    assert.doesNotMatch(c.$("#quota-runway").innerHTML,/ledger &lt;A&gt;/);
  }],
  ["200 with no model rows keeps the independent ledger in both arrival orders, not after recovery",async()=>{
    for(const ledgerFirst of [true,false]){
      const {context:c}=render(null),panel=c.$("#model-forecast-panel");
      const now=Date.now(), clock=n=>new Date(now+n).toISOString();
      const ledger={from:clock(-86400000),to:clock(0),scope:"local_all_accounts",
        models:[{modelId:"everyone",tokens:1200000,calls:12,subagentTokens:80000},{modelId:null,tokens:0,calls:0,subagentTokens:0}]};
      const empty=base();empty.models=[];
      if(ledgerFirst)c.acceptUsageLedger(ledger);
      c.api=async()=>empty;await c.refreshForecast();
      if(!ledgerFirst)c.acceptUsageLedger(ledger);
      const doc=panel.innerHTML;six(doc);
      assert.equal(doc.split("everyone").length,2);
      for(const t of ["整机精确账 · 全部账户","未按账户拆分","模型未归属","12 条","120.0 万","8.0 万","暂无分模型预测"])assert.ok(doc.includes(t),t);
      assert.doesNotMatch(doc,/套餐单位第一|同池近|range-track/);
      assert.doesNotMatch(c.$("#quota-runway").innerHTML,/everyone|120\.0 万/);
      c.acceptUsageLedger({...ledger,to:clock(-1),models:[]});assert.match(panel.innerHTML,/everyone/);
      c.api=async()=>base();await c.refreshForecast();
      assert.doesNotMatch(panel.innerHTML,/everyone|整机精确账/);assert.match(panel.innerHTML,/model-a/);
      c.acceptUsageLedger({...ledger,to:clock(1)});assert.doesNotMatch(panel.innerHTML,/everyone/);
    }
  }],
  ["no window, one genuine zero reading, and an expired estimate have distinct labels",()=>{
    const d=base(),missing=noScore("尚无可配对的读数。");
    d.models=[];d.ruler.unitsPerPoint=missing;d.ruler.pairedPoints=0;
    for(const key of ["wall60m","wall24h"])d.pace[key]={tokensPerHour:0,unitsPerHour:0,hoursToExhaustion:missing};
    d.window.usedPercent=0;d.window.remainingPercent=100;d.window.remainingPoints=est(100,99.5,100);
    const first=render(d);
    assert.match(first.badge,/等待每点标尺/);
    for(const s of [first.html,first.runway])assert.match(s,/剩余 100%/);
    for(const s of [first.html,first.runway,first.badge,first.context.$("#forecast-announcement").textContent])
      assert.doesNotMatch(s,/上次估算|区间估算|预测已更新/);
    Object.assign(d.window,{phase:"no_window",windowKey:null,resetsAt:null,observedAt:null,remainingPercent:null,usedPercent:null,remainingPoints:missing});
    const absent=render(d);six(absent.html);
    assert.match(absent.badge,/未读到官方窗口/);
    for(const s of [absent.badge,absent.html,absent.runway,absent.context.$("#forecast-announcement").textContent])
      assert.doesNotMatch(s,/上次估算|区间估算|当时余|余未知|预测已更新/);
    d.window.usedPercent=0;d.window.remainingPercent=100;
    const unbound=render(d);
    assert.match(unbound.badge,/缺重置/);assert.match(unbound.html,/余100%/);
    const real=base();real.window.phase="stale";assert.match(render(real).badge,/上次估算/);
  }],

  ["S11 shows the conditional local reserve without overwriting official readings or rates",()=>{
    const d=base();
    d.window.localReserve={from:d.generatedAt,through:d.generatedAt,calls:5,units:375,
      points:est(1.5625,1.54,1.59),remainingPoints:est(64.4375,63.91,66.5),
      hours60m:est(15.75,11,24),hours24h:est(88,62,98)};
    d.models[0].scenarios=[{id:"reported_balance",label:"未预留 · 按官方末报",
      tokensPerPoint:est(100000,95000,105000),remainingTokens:est(6600000,6200000,7000000)}];
    const {html,runway,context:c}=render(d);
    six(html);
    for(const s of [html,runway]){
      assert.match(s,/官方剩余 66%/);
      assert.match(s,/本机预留后约余.*64\.44 点/);
    }
    assert.match(html,/5 笔共 375 套餐单位/);
    assert.match(html,/未预留 · 按官方末报/);
    assert.match(runway,/60 分钟同速.*24 小时同速/);
    assert.equal(c.pointRate(d,"wall60m"),66/17);
    assert.match(c.reserveNote(d,false,"quick"),/结算待核/);
    assert.match(c.reserveNote(d,true,"models"),/上次预留后/);
    delete d.window.localReserve;
    assert.doesNotMatch(render(d).runway,/预留后/);
  }],
  ["S11 a zero planned reserve keeps the standard comparison rate and hour range while the reading stays active",()=>{
    const d=base(),m=d.models[0];
    m.composition={profileWindow:"current_window",freshInput:400,cachedInput:500,output:100,reasoning:80};
    m.price={source:"official",freshPerM:100,cachedPerM:10,outputPerM:300};
    d.window.remainingPoints=est(12,11.5,12.5);d.window.remainingPercent=12;d.ruler.unitsPerPoint=est(20,18,22);
    d.window.localReserve={from:d.generatedAt,through:d.generatedAt,calls:5,units:375,
      points:est(18.75,17,20),remainingPoints:est(0,0,12.5)};
    const {html,context:c}=render(d);six(html);
    const cmp=c.standardComparison(d,"");
    assert.equal(d.window.phase,"active");
    assert.match(cmp,/^<section class="standard-comparison"><h3>同构成对照 · 全部改用标准档 · 本机预留后/);
    assert.match(cmp,/11\.25 点\/h（10\.227–12\.5）/);
    assert.match(cmp,/<span class="num">0 小时<\/span> <span class="num interval">（0–1\.22）<\/span>/);
    assert.ok(html.includes(cmp),"the panel shows the same comparison");
    assert.doesNotMatch(html,/缺当前池余量/);
    assert.match(html,/官方剩余 12%/);assert.match(html,/本机预留后约余.*0 点.*0–12\.5/);
    for(const left of [est(0,0,0),est(-1,-2,3)]){
      d.window.localReserve.remainingPoints=left;
      assert.match(c.standardComparison(d,""),/本机预留后.*：缺当前池余量或正的套餐标尺。/);
    }
  }],
  ["S11 an old reserved reading names the remaining-token column as the last reserved trial",()=>{
    const d=base();
    d.window.localReserve={from:d.generatedAt,through:d.generatedAt,calls:5,units:375,
      points:est(1.5625,1.54,1.59),remainingPoints:est(64.4375,63.91,66.5)};
    assert.match(render(d).html,/<th scope="col">剩余可用约<small>预留后试算 · Token<\/small>/);
    d.window.phase="stale";
    const old=render(d).html;six(old);
    assert.match(old,/<th scope="col">剩余可用约<small>上次预留后试算 · Token<\/small>/);
    assert.match(old,/<small>上次试算 · 60 分钟吞吐<\/small>/);
    assert.match(old,/上次预留后约余/);
    assert.doesNotMatch(old,/<small>预留后试算/);
  }],
  ["S11 an unlabeled reported-balance scenario keeps its official-balance title",()=>{
    const d=base();
    d.models[0].scenarios=[{id:"reported_balance",tokensPerPoint:est(100000,95000,105000),remainingTokens:est(6600000,6200000,7000000)}];
    const {html}=render(d);
    assert.match(html,/data-scenario="reported_balance"><strong>model-a<\/strong><div class="tier-pair"><b>未预留 · 按官方末报<\/b>/);
    assert.doesNotMatch(html,/<b>情景<\/b>/);
  }],
  ["budget uses the active pool and same-horizon consumption, never an old or exhausted window",()=>{
    const d=base(),{context:c}=render(d);
    assert.match(c.budgetLine(d,""),/假设共用本窗额度 · 仅试算.*预算.*0\.917 点\/h/);
    assert.doesNotMatch(c.budgetLine(d,""),/倍/);
    c.liveQuota.current={lead:{...d.window,planType:d.window.plan},remainingPercent:d.window.remainingPercent};
    assert.match(c.budgetLine(d,""),/预算.*0\.917 点\/h/);
    assert.match(c.budgetLine(d,""),/4\.24 倍/);assert.match(c.budgetLine(d,""),/0\.77 倍/);
    assert.equal(c.budgetLine(d,"上次"),"");
    d.window.remainingPoints=est(0,0,.5);d.window.remainingPercent=0;
    d.pace.resetInHours=30;c.liveQuota.current.remainingPercent=0;
    assert.match(c.budgetLine(d,""),/预算 0 点\/h.*0–0\.017/);
    assert.doesNotMatch(c.budgetLine(d,""),/倍|Infinity|NaN/);
    d.window.remainingPoints=est(0,0,0);
    assert.match(c.budgetLine(d,""),/预算 0 点\/h.*0–0/);
    d.window.phase="credits";
    assert.equal(c.budgetLine(d,""),"");
    d.window.resetsAt=new Date(Date.now()-1).toISOString();assert.equal(c.budgetLine(d,"新窗待更新"),"");
  }],
  ["unit and Token leaders have different denominators; incomplete prices never claim pool-wide rank",()=>{
    const d=base(),a=d.models[0],b=model("second",300000);d.models.push(b);
    Object.assign(a.recent,{units:210,unitShare:.7,share:.25});Object.assign(b.recent,{units:90,unitShare:.3,share:.75});
    const first=render(d).html;
    assert.match(first,/套餐单位第一.*model-a.*70\.0%.*300 套餐单位/);
    assert.match(first,/Token 第一.*second.*75\.0%.*400,000 Token/);
    b.recent.units=unavailable("缺价");b.recent.unitShare=b.recent.units;
    const second=render(d).html;assert.doesNotMatch(second,/套餐单位第一/);assert.match(second,/已计价 1\/2/);
    assert.match(second,/Token 第一.*second/);
  }],
  ["historical balances use the observation clock, not generation; native date and missing time stay explicit",()=>{
    const d=base();d.window.phase="stale";
    const clock=(day,h,m)=>{const t=new Date();t.setDate(t.getDate()+day);t.setHours(h,m,0,0);return t.toISOString();};
    d.generatedAt=clock(0,4,47);d.window.observedAt=clock(0,1,3);
    const row=html=>html.match(/class="past-label">([^<]*)/)[1];
    const {html,runway}=render(d);
    assert.match(row(html),/上次 01:03 余66%/);
    assert.match(html,/旧值试算 · 整窗卡价/);
    assert.match(html,/按旧余量试算/);
    for(const s of [html,runway])assert.match(s,/上次估算 04:47 · 01:03 观测余66%/);
    d.window.observedAt=clock(-1,1,3);assert.match(row(render(d).html),/上次 \d\d\/\d\d 01:03 余66%/);
    d.window.observedAt=null;assert.match(row(render(d).html),/观测时点未知 · 余66%/);
    assert.doesNotMatch(row(render(d).html),/04:47/);
  }],
  ["narrow quota ties each balance to its own clock, including expired, live, missing, and H2 estimates",()=>{
    const d=base(),at=(h,m)=>{const t=new Date();t.setHours(h,m,0,0);return t.toISOString();};
    d.generatedAt=at(4,47);d.window.observedAt=at(1,3);
    const {context:c}=render(d);c.matchMedia=()=>({matches:true});
    const quick=past=>{c.renderQuickQuota(d,"",past);return c.$("#quota-quick").innerHTML;};
    assert.match(quick("读数过期"),/01:03 观测余66% · 上次读数/);
    d.window.observedAt=null;assert.match(quick("旧窗"),/观测时点未知 · 余66%/);assert.doesNotMatch(quick("旧窗"),/04:47/);
    d.window.observedAt=at(1,3);
    c.liveQuota.current={lead:{...d.window,observedAt:at(5,12)},remainingPercent:42};
    assert.match(quick("读数已变"),/05:12 观测余42%/);
    d.ruler.change={basis:"H2",state:"conflict"};assert.match(quick(""),/01:03 末报余量 66% · 仅试算/);
    assert.doesNotMatch(quick(""),/05:12.*66%/);
  }],
  ["repeated unavailable calibration denominators move to a single always-visible diagnostic note",()=>{
    const d=base(),m=d.models[0],gap=noScore("参考点耗尚未证实为正。");
    m.joint.ratio=m.kDiagnostic=gap;
    const body=render(d).html.split('class="model-diagnostics"')[1];
    assert.equal(body.split(gap.detail).length-1,1);
    assert.match(body,/r · 相对参考点耗 折算缺项 1/);assert.match(body,/k = 1\/r 折算缺项 1/);
  }],

  ["legacy total remains a total, never an invented model or official speed",()=>{
    const d=base(),m=d.models[0];Object.assign(m.recent,{units:2400,unitShare:1});
    const {html}=render(d);
    assert.match(html,/24h 套餐单位.*合计 2,400/);assert.doesNotMatch(html,/100 单位\/h|class="model-speeds"/);
    assert.match(html,/未分报单模 60 分钟用量与官方点速/);
    assert.match(html,/卡价情景区间/);assert.match(html,/卡价条件界/);
    assert.match(html,/按窗内首末读数.*跨度未返回/);
    m.recent.units=unavailable("缺价");m.recent.unitShare=m.recent.units;
    assert.doesNotMatch(render(d).html,/100 单位\/h/);
  }],

  ["A-26a keeps each wall's observed rates separate from the official coverage and unpriced token counts",()=>{
    const d=base(),m=d.models[0],t=n=>new Date(Date.now()-n*3600000).toISOString();
    const gap=unavailable("同档缺一次价卡");
    m.recent={...m.recent,units:gap,unitShare:gap,
      wall60m:{from:t(1),to:t(0),tokensPerHour:90220,unitsPerHour:32.895,
        estimatedPointsPerHour:est(.123,.111,.149),postLimitTokens:200,unpricedTokens:0},
      wall24h:{from:t(24),to:t(0),tokensPerHour:4166.67,unitsPerHour:gap,
        estimatedPointsPerHour:gap,unpricedTokens:7,postLimitTokens:819}};
    d.pace.officialTrend24h={firstObservedAt:t(21),lastObservedAt:t(5),coverageHours:16,pointsPerHour:.125};
    const {html,runway}=render(d);six(html);
    for (const s of [html,runway]){
      assert.match(s,/近 24 小时：缺价 7 · 触顶后剔除 819 Token/);
      assert.doesNotMatch(s,/缺价量未拆分|缺价 100,000/);
    }
    const rates=html.split('class="model-speeds"')[1].split('</div>')[0];
    for(const v of ["60 分钟","90,220 Token/h","32.895 套餐单位/h","0.123 点/h","0.111–0.149","整段缺价 0 · 触顶后剔除 200 Token",
      "24 小时","4,166.67 Token/h","同档缺一次价卡","整段缺价 7 · 触顶后剔除 819 Token"])assert.ok(rates.includes(v),v);
    assert.equal(rates.split("同档缺一次价卡").length,2);
    assert.match(html,/官方趋势 0\.13 点\/小时.*覆盖 16 小时/);
    for (const detail of ["本时段的调用均在触顶后，不计入套餐。","尚未从同窗读数得到正的每点标尺。"]) {
      m.recent.wall60m.estimatedPointsPerHour={unavailable:true,reasonCode:"no_closed_span",detail};
      const result=render(d).html;
      assert.ok(result.includes(detail));assert.doesNotMatch(result,/未约定的原因/);
    }
    delete m.recent.wall60m;
    d.pace.officialTrend24h.firstObservedAt=null;
    assert.match(render(d).html,/60 分钟 · 未返回该档时速/);assert.doesNotMatch(render(d).html,/覆盖 16 小时|32\.895 套餐单位\/h/);
  }],
  ["scope: native keys and matching windows bind a reading, not every recorded call",()=>{
    const d=base(),a=d.models[0],b=model("second",300000); d.models.push(b);
    Object.assign(a.recent,{units:210,unitShare:.7,share:.25});Object.assign(b.recent,{units:90,unitShare:.3,share:.75});
    const {context:c}=render(d);
    const refresh=()=>{c.renderForecast();return [c.$("#model-forecast-panel").innerHTML,c.$("#quota-runway").innerHTML];};
    const lead={...d.window,planType:d.window.plan};
    const full={lead,remainingPercent:66};
    for (const patch of [{},{accountKeySource:null},{accountKey:"local"},{accountKeySource:"email"},
      {hasConflict:true},{windowMinutes:10080},{windowName:"secondary"},{planType:"other"},
      {limitId:"other"},{resetsAt:new Date(Date.now()+50000).toISOString()}]){
      c.liveQuota.current=Object.keys(patch).length ? {...full,lead:{...lead,...patch}} : null;
      for(const s of refresh()){
        assert.doesNotMatch(s,/同池/);
        assert.match(s,/本机覆盖/);assert.match(s,/400,000 Token/);assert.match(s,/300 套餐单位/);
        assert.match(s,/近 24 小时.*至/);
      }
    }
    c.liveQuota.current=full;
    for(const s of refresh())assert.match(s,/同池读数已核.*本机覆盖/);
    for (const [fields,expected] of [[{hasConflict:true},/读数冲突/],
      [{resetsAt:null},/缺少重置时间/],[{isStale:true},/旧读数/]]) {
      c.liveQuota.current={...full,lead:{...lead,...fields}};
      const panel=refresh()[0];
      assert.match(panel,expected);
      assert.doesNotMatch(panel,/过期、冲突或缺重置时间/);
    }
    c.liveQuota.current=full;
    d.window.accountKeySource=null;
    for(const s of refresh())assert.doesNotMatch(s,/同池/);
    d.diagnostics={unknownTierTokens:25,unpricedTokens:11};
    b.recent.units=unavailable("部分无法计价");b.recent.unitShare=a.recent.unitShare=b.recent.units;
    for(const s of refresh()){
      assert.match(s,/已计价 1\/2.*210 套餐单位/);
      assert.match(s,/计价不全.*300,000 Token.*缺价量未拆分/);
      assert.doesNotMatch(s,/套餐单位第一|未定价 300,000/);
      assert.match(s,/本窗.*未知档 25.*未定价 11 Token/);
    }
  }],
  ["standard-card benchmark holds the observed mix fixed, names the denominator and excludes stale budgets",()=>{
    const d=base();d.models.push(model("b",1));
    for(const m of d.models){
      m.composition={profileWindow:"current_window",freshInput:400,cachedInput:500,output:100,reasoning:80};
      m.tierMix={standard:.6,fast:.3,unknown:.1};
      m.price={source:"official",freshPerM:100,cachedPerM:10,outputPerM:300};
    }
    d.window.remainingPoints=est(60,59,61);d.window.remainingPercent=60;
    d.window.resetsAt=new Date(Date.now()+30*3600000).toISOString();d.pace.resetInHours=30;
    const {html,runway}=render(d);six(html);
    assert.match(html,/本窗.*2,000 Token/);assert.match(html,/本窗构成.*1,000 Token.*未知档 10.0%/s);
    assert.match(html,/0\.938 点\/h/);assert.match(html,/全部切换.*部分代理/);
    assert.ok(html.indexOf("同构成对照")<html.indexOf("多模型联合估计"));
    for(const s of [html,runway])assert.match(s,/预算 2 点\/h.*\s*.*60 点 ÷ 30 小时/);
    d.window.phase="stale";d.window.freshness={state:"stale"};
    const stale=render(d);assert.doesNotMatch(stale.html,/预算 2 点\/h|0\.938 点\/h/);
    assert.match(stale.html,/过期.*不作当前预算.*同构成对照/s);
  }],
  ["the identification beside a model names the point-cost coefficient, not its reciprocal projection",()=>{
    const d=base(), j=d.models[0].joint;
    j.identification="unbounded";j.coefficient=joint(.001,null,"unbounded");
    j.targets.tokensPerPoint=joint(0,4025000,"zero_lower");
    const body=render(d).html.split('class="joint-model ')[1];
    assert.match(body,/点耗系数（点\/套餐单位）：无有限上界/);
    assert.match(body,/data-target="tokensPerPoint"[\s\S]*?402\.5/);
  }],
  ["unavailable joint reasons share an explicit reference only when both detail and reason match",()=>{
    const d=base(),gap=noScore("没有本窗构成，保留历史记录。"),idle={...gap,reasonCode:"idle",detail:"缺本窗速度。"};
    for(const target of [d.models[0].joint.targets,d.models[0].joint.card])Object.assign(target,{tokensPerPoint:gap,remainingTokens:gap,hoursAtCurrentThroughput:idle});
    const jointSection=()=>render(d).html.split('aria-label="多模型联合估计"')[1].split("joint-evidence")[0];
    const text=jointSection();
    assert.equal(text.split(gap.detail).length-1,1);assert.equal(text.split(idle.detail).length-1,1);
    assert.equal(text.split("缺项 1").length-1,5);assert.equal(text.split("缺项 2").length-1,3);
    d.models[0].joint.card.remainingTokens={...gap,reasonCode:"unpriced"};
    d.models[0].joint.card.hoursAtCurrentThroughput=joint(10,null,"unbounded");
    const changed=jointSection();assert.equal(changed.split(gap.detail).length-1,2);assert.match(changed,/≥ 10 小时/);
    assert.match(changed,/缺本窗速度。/);
  }],
  ["3x and primary share the log axis, exact numbers and an accessible per-model lookup",()=>{
    const d=base(),m=d.models[0];
    m.scenarios=[{id:"included_3x",tokensPerPoint:est(12500000.125,3000000,20000000),remainingTokens:est(800000000,400000000,910000000),hours:est(95.25,92,99)}];
    const {html}=render(d);six(html);
    const body=html.split('<table class="forecast-table forecast-models">')[1].split('</table>')[0];
    assert.match(body,/data-model-reading="model-a".*tabindex="0"/);
    assert.equal((body.match(/class="range-track"/g)||[]).length,6);
    assert.match(body,/12,500,000\.125 Token · 3,000,000 Token 至 20,000,000 Token/);
    assert.match(body,/每点.*220 万.*2,000 万/);
  }],

  ["same-composition standard comparison uses all real current components and the same 60m speed",()=>{
    const d=base();d.models.push(model("second",300000));
    for(const [i,m] of d.models.entries()){
      m.price={source:"official",version:"live",freshPerM:100*(i+1),cachedPerM:10*(i+1),outputPerM:300*(i+1)};
      m.composition={freshInput:i?0:500,cachedInput:i?400:0,output:i?100:0,reasoning:10,profileWindow:"current_window"};
    }
    const {context:c,html}=render(d);const shared=c.standardComparison(d,"");
    assert.match(shared,/假设共用本窗额度 · 仅试算/);
    assert.doesNotMatch(shared,/先重置|先用尽/);
    c.liveQuota.current={lead:{...d.window,planType:d.window.plan},remainingPercent:d.window.remainingPercent};
    assert.match(c.standardComparison(d,""),/同池读数已核.*先(重置|用尽)/s);
    c.liveQuota.current.lead.windowMinutes=10080;
    assert.match(c.standardComparison(d,""),/窗口待核.*先后待核/s);
    assert.doesNotMatch(c.standardComparison(d,""),/先重置|先用尽/);
    assert.match(shared,/本窗.*1,000 Token/);assert.match(shared,/300\.0 万 Token\/h/);
    assert.match(shared,/1\.05 点\/h/);assert.match(shared,/2\.1 点\/h/);
    assert.match(shared,/部分代理/);assert.match(html,/同构成对照/);
    d.models[1].composition.profileWindow="own_history";
    assert.match(c.standardComparison(d,""),/1\.25 点\/h/);
    d.models[0].composition.profileWindow="own_history";
    assert.doesNotMatch(c.standardComparison(d,""),/点\/h/);
    assert.equal(c.standardComparison(d,"旧窗"),"");
  }],
  ["a refresh preserves the stale/error explanation and a focusable retry in all three forecast regions",async()=>{
    const d=base();d.window.phase="stale";
    for(const priorError of [null,"额度预测读取失败"]){
      const {context:c}=render(d,priorError);c.matchMedia=()=>({matches:true});
      c.renderForecast();
      const regions=["#quota-quick","#quota-runway","#model-forecast-panel"].map(id=>c.$(id));
      const content=()=>regions.map(node=>node.innerHTML.match(/<div class="read-status">([\s\S]*?)<\/div>/)[1]);
      const before=content();let complete,requests=0;
      c.api=()=>{requests++;return new Promise(resolve=>{complete=resolve})};
      c.providerState.provider="codex";const refresh=c.refreshForecast();
      for (const [i,current] of content().entries()){
        assert.equal(current.split("<button")[0],before[i].split("<button")[0]);
        assert.match(current,/data-retry-forecast aria-disabled="true">正在更新<\/button>/);
        assert.match(current,/读数过期/);
        if(priorError)assert.match(current,/额度预测读取失败 · 读数过期 · 上次估算不作当前预算或同构成对照\s+· 上次成功 \S+ · Codex pro 主窗 · 5 小时/);
      }
      await c.refreshForecast({manual:true});assert.equal(requests,1);
      complete(d);await refresh;
      for(const after of content()) {assert.match(after,/data-retry-forecast>重试预测/);assert.doesNotMatch(after,/aria-disabled|读取失败|正在更新/);}
      const manual=c.refreshForecast({manual:true});
      for(const during of content())assert.match(during,/aria-disabled="true">正在重试/);
      complete(base());await manual;
      for(const region of regions)assert.doesNotMatch(region.innerHTML,/data-retry-forecast|正在重试/);
    }
  }],

  ["readers get one stable notice, no table announcements and no repeated routine refresh",async()=>{
    const markup=await readFile(new URL("../../src/TokenScope.App/wwwroot/index.html",import.meta.url),"utf8");
    assert.match(markup,/id="forecast-announcement"[^>]*role="status"[^>]*aria-live="polite"[^>]*aria-atomic="true"/);
    for(const id of ["model-forecast-panel","quota-runway","quota-quick"]){
      const region=markup.match(new RegExp('id="'+id+'"[^>]+>'))[0];
      assert.doesNotMatch(region,/aria-live|role="status"/);
    }
    const d=base(),{context:c}=render(d);
    const events=[];
    Object.defineProperty(c.$("#forecast-announcement"),"textContent",{set:v=>events.push(v)});
    c.renderForecast();c.renderForecast();assert.equal(events.length,0);
    c.api=async()=>{throw new Error("offline")};await c.refreshForecast();await c.refreshForecast();
    assert.equal(events.length,1);assert.match(events[0],/OpenAI.*读取失败/);
    c.api=async()=>d;await c.refreshForecast({manual:true});
    assert.equal(events.length,3);assert.match(events[1],/重试/);assert.match(events[2],/预测已更新/);
    d.ruler.change={state:"confirmed",at:d.generatedAt};c.renderForecast();c.renderForecast();
    assert.equal(events.length,4);assert.match(events[3],/标尺已更新/);
    c.renderForecast();assert.equal(events.length,4);
    c.announceForecast(d,"读取失败","更新失败",false);
    c.announceForecast(d,null,"",false);
    assert.equal(events.length,6);assert.doesNotMatch(events[5],/标尺已更新/);
    c.liveQuota.current={lead:d.window,remainingPercent:66};
    c.announceForecast(null,"账户已切换，等待当前账户的预测","",false);
    assert.doesNotMatch(events.at(-1),/账户已核对/);
    assert.match(events.at(-1),/已识别实时账户.*账户已切换/);
  }],
  ["a separate plan alternative, actual tier and shared scales are readable beside the primary cells",()=>{
    const d=base(),m=d.models[0];
    m.composition={profileWindow:"own_history"};
    m.tierMix={standard:.4,fast:.5,unknown:.1};
    m.scenarios=[{id:"included_3x",label:"套餐 3× 情景",tokensPerPoint:est(5000000,2000000,6000000),
      remainingTokens:est(500000000,400000000,800000000),hours:est(48,30,60)}];
    const doc=render(d).html, primary=doc.match(/<table class="forecast-table forecast-models">[\s\S]*?<\/table>/)[0];
    for(const value of ["标准 40.0%","快速 50.0%","未知档 10.0%","全标准 500 万/点","近 7 日构成",
      "3× 500 万","200–600 万","3× 5 亿","4–8 亿","3× 2 天","1.25–2.5 天","若适用"])assert.ok(primary.includes(value),value);
    assert.match(doc,/列内对数刻度/);assert.equal((primary.match(/class="plan-value"/g)||[]).length,3);
    m.tokensPerPoint={value:6300,low:2000,high:null,oneSided:"lower",reason:"上界未闭合"};
    assert.match(render(d).html,/6,300 Token[\s\S]*data-bound="lower"[\s\S]*≥ 2,000 Token/);
  }],

  ["ring mismatch starts one refresh per distinct reading; late response cannot replace it",async()=>{
    const data=base();const {context}=render(data);
    const pending=[];
    context.providerState.provider="codex";context.forecastRefreshMilliseconds=60000;
    context.setTimeout=()=>1;
    context.liveQuota={current:{lead:{},key:"a",remainingPercent:64}};
    context.api=()=>new Promise(resolve=>pending.push(resolve));
    runInNewContext("syncLiveForecast();syncLiveForecast()",context);
    assert.equal(pending.length,1);
    assert.match(context.$("#quota-runway").innerHTML,/预测基于 .* 的 66%，正在按当前 64% 重算/);
    context.liveQuota.current={lead:{},key:"b",remainingPercent:62};
    runInNewContext("syncLiveForecast()",context);
    assert.equal(pending.length,2);
    const newer=base();newer.window.remainingPercent=62;
    pending[1](newer);
    await new Promise(resolve=>setImmediate(resolve));
    pending[0]({...data,window:{...data.window,remainingPercent:64}});
    await new Promise(resolve=>setImmediate(resolve));
    assert.equal(context.providerState.forecast.window.remainingPercent,62);
    assert.doesNotMatch(context.$("#quota-runway").innerHTML,/重算/);
  }],
  ["A-27: replace the whole scoring population, not the physical method or the last good ledger",async()=>{
    const legacy=base();legacy.quality=quality();legacy.quality.next10={hits:31,tests:37};
    const {html,context:c}=render(legacy);assert.match(html,/C1 · 旧版评分/);
    const panel=c.$("#model-forecast-panel");
    for(const [clock,label] of [["live","线上签发"],["event_replay","离线事件时回算"],[null,"计分时钟未报告"],["<foreign>","计分时钟未识别"]]){
      const d=base();d.quality={...quality(),methodVersion:"codex-joint-c2",scoringClock:clock,next10:{hits:4,tests:17}};
      d.ruler.rangeCoverage={hits:31,tests:37};
      assert.equal(c.forecastProblem(d),null);
      c.api=async()=>d;await c.refreshForecast();
      const doc=panel.innerHTML;six(doc);
      assert.ok(doc.includes("C2 · "+label));assert.match(doc,/4\/17/);
      assert.doesNotMatch(doc,/31\/37|C1 · 旧版评分|<foreign>|版本不匹配/);
      assert.match(doc,/300 万/);
      assert.equal(doc.includes("线上签发"),clock==="live");
      assert.equal(doc.includes("离线事件时回算"),clock==="event_replay");
      assert.ok(c.qualityPanel(d.quality,1).includes(label));
      d.ruler.joint.method="joint_c2";assert.match(c.forecastProblem(d),/版本不匹配/);
    }
    const d=base();d.quality.methodVersion="codex-joint-c2";d.models=[];
    c.acceptUsageLedger({scope:"local_all_accounts",from:"2026-12-11T02:00Z",to:"2026-12-12T02:00Z",
      models:[{modelId:"local-only",tokens:1200000,calls:8,subagentTokens:0}]});
    c.api=async()=>d;await c.refreshForecast();
    assert.match(panel.innerHTML,/C2 · 计分时钟未报告/);assert.match(panel.innerHTML,/整机精确账.*local-only/s);
    assert.doesNotMatch(panel.innerHTML,/4\/17|31\/37|版本不匹配/);
  }],
  ["A-28: distinguish corrected targets from extra votes and from older clocks",async()=>{
    const d=base();
    d.quality={...quality(),methodVersion:"codex-joint-c3",scoringClock:"live",revisedTargets:2,withdrawnTargets:1};
    d.ruler.rangeCoverage={hits:31,tests:37};
    const {html,context:c}=render(d);
    assert.equal(c.forecastProblem(d),null);
    six(html);
    assert.match(html,/C3 · 线上签发/);assert.match(html,/3\/9/);
    assert.equal(html.split("补账修正 2 项，每个目标只计一次").length-1,1);
    assert.match(html,/quality-pending">补账后待核 1 项，不计入命中率和训练/);
    assert.doesNotMatch(html,/31\/37/);
    const panel=c.$("#model-forecast-panel");
    c.api=async()=>d;
    for (const n of [0,null,-1,"<fake>"]){
      d.quality={...d.quality,scoringClock:"event_replay",revisedTargets:n,withdrawnTargets:n};
      await c.refreshForecast();
      assert.match(panel.innerHTML,/C3 · 离线事件时回算/);
      assert.match(panel.innerHTML,n===0 ? /补账修正 0 项/ : /补账修正数未报告/);
      assert.match(panel.innerHTML,n===0 ? /补账后待核 0 项/ : /补账待核数未报告/);
      assert.doesNotMatch(panel.innerHTML,/线上签发|补账修正 2 项|补账后待核 1 项|<fake>/);
    }
    d.quality={...d.quality,methodVersion:"codex-joint-c2",revisedTargets:2};
    await c.refreshForecast();
    assert.doesNotMatch(panel.innerHTML,/补账修正|补账待核|C3 ·/);
    d.quality.methodVersion="codex-joint-c4";assert.match(c.forecastProblem(d),/版本不匹配/);
  }],
  ["A-27a Q1: unanchored slots keep their own limit, time and used value outside the valid forecast",()=>{
    const d=base();
    Object.assign(d.window,{windowName:"secondary",windowMinutes:10080,usedPercent:11,remainingPercent:89,remainingPoints:est(89,88,90)});
    const own={windowName:"primary",windowMinutes:300,limitId:"codex",observedAt:"2026-12-11T09:59:00Z",usedPercent:31};
    d.unanchoredWindows=[own,{...own,windowName:"secondary",limitId:"<other>",windowMinutes:60,usedPercent:0}];
    const {context:c}=render(d);
    c.liveQuota.current={lead:{...own,accountKey:d.window.accountKey,accountKeySource:"codex_account_id"},remainingPercent:69};
    c.matchMedia=()=>({matches:true});c.renderForecast();
    assert.equal(c.forecastAge(d),"");assert.equal(c.forecastProblem(d),null);
    for(const id of ["#model-forecast-panel","#quota-runway","#quota-quick"]){
      const doc=c.$(id).innerHTML;
      assert.match(doc,/次窗 · 7 天/);assert.match(doc,/89%/);
      assert.match(doc,/缺重置.*主窗 · 5 小时.*codex.*已用 31%/s);
      assert.ok(doc.includes(c.formatClock(own.observedAt)));
      assert.match(doc,/次窗 · 1 小时.*&lt;other&gt;.*已用 0%/s);
      assert.doesNotMatch(doc,/余 ?69%|<other>|新窗待更新|上次估算/);
    }
    const led=c.liveQuota.current.lead;
    Object.assign(led,{resetsAt:d.window.resetsAt,observedAt:"2026-12-11T09:56:00Z"});
    c.liveQuota.current.remainingPercent=70;c.renderForecast();
    assert.doesNotMatch(c.$("#quota-quick").innerHTML,/余70%/);
    assert.match(c.$("#quota-quick").innerHTML,/余89%/);
    led.limitId="other-limit";c.renderForecast();assert.match(c.$("#quota-quick").innerHTML,/余70%/);
    led.limitId="codex";led.observedAt="2026-12-11T10:02:00Z";c.renderForecast();assert.match(c.$("#quota-quick").innerHTML,/余70%/);
    d.unanchoredWindows=[];c.renderForecast();
    assert.doesNotMatch(c.$("#quota-runway").innerHTML,/缺重置|已用 31%/);
  }],
  ["A-27a Q2: exclude post-limit usage from plan hours and alerts; quote all work separately",()=>{
    const d=base();Object.assign(d.window,{remainingPercent:98,remainingPoints:est(98,97.5,98.5)});
    d.pace.resetInHours=4.5;
    const wall=(scale)=>({tokensPerHour:10300000/scale,unitsPerHour:60/scale,postLimitTokens:10000000,
      hoursToExhaustion:est(98*scale/3,30*scale,35*scale),resetOrder:"reset_first",
      allAtPlanRate:{unitsPerHour:2060/scale,hoursToExhaustion:est(98*scale/103,.9*scale,1.1*scale),resetOrder:scale===1?"exhaust_first":"reset_first"}});
    d.pace.wall60m=wall(1);d.pace.wall24h=wall(24);
    const {html,runway,context:c}=render(d);
    assert.match(c.budgetLine(d,""),/假设共用本窗额度 · 仅试算.*21\.778 点\/h/);
    assert.doesNotMatch(c.budgetLine(d,""),/倍/);
    for(const doc of [html,runway,c.$("#quota-rate-observations").innerHTML]){
      assert.match(doc,/全量按套餐重价.*2,060 套餐单位\/h.*103 点\/h.*0.95.*先后待核/s);
      assert.doesNotMatch(doc,/先用尽|先重置|pace-row earlier/);
    }
    c.matchMedia=()=>({matches:true});c.renderForecast();
    assert.match(c.$("#quota-quick").innerHTML,/套餐.*先后待核/s);
    assert.doesNotMatch(c.$("#quota-quick").innerHTML,/先用尽|先重置/);
    c.liveQuota.current={lead:{...d.window,planType:d.window.plan},remainingPercent:98};
    c.renderForecast();
    for(const doc of ["#model-forecast-panel","#quota-runway","#quota-rate-observations"].map(id=>c.$(id).innerHTML)){
      assert.match(doc,/1,030.0 万 Token\/h/);
      assert.equal(doc.split("触顶后剔除 10,000,000 Token").length-1,2);
      assert.match(doc,/60 套餐单位\/h · 折算 3 点\/h/);
      assert.match(doc,/2.5 套餐单位\/h · 折算 0.125 点\/h/);
      assert.match(doc,/全量按套餐重价.*2,060 套餐单位\/h.*103 点\/h.*0.95.*先用尽/s);
      assert.match(doc,/85.833 套餐单位\/h.*4.292 点\/h.*22.83.*先重置/s);
      assert.doesNotMatch(doc,/class="pace-row earlier"/);
    }
    assert.match(html,/时长按套餐内用量/);assert.match(html,/单模时长按总吞吐/);
    assert.equal(c.pointRate(d,"wall60m"),3);
    assert.match(c.budgetLine(d,""),/60 分钟 0.14 倍/);
    c.matchMedia=()=>({matches:true});c.renderForecast();
    assert.match(c.$("#quota-quick").innerHTML,/套餐.*先重置/s);
    assert.doesNotMatch(c.$("#quota-quick").innerHTML,/先用尽/);
    const absent=noScore("整段均在触顶后。");
    d.pace.wall60m.hoursToExhaustion=absent;d.pace.wall60m.unitsPerHour=0;
    delete d.pace.wall24h.allAtPlanRate;
    const partial=render(d).runway;
    assert.match(partial,/整段均在触顶后。/);assert.doesNotMatch(partial,/4\.292 点\/h/);
    assert.match(partial,/全量重价未返回/);
    const ordinary=render(base());assert.doesNotMatch(ordinary.runway,/全量按套餐重价|触顶后剔除/);
  }],
  ["A-27a H: an older jump cannot displace the later drop, its fixed-balance trial or its bound",()=>{
    const d=base(),m=d.models[0];
    const earlier={basis:"H3",state:"undetermined",kind:"undetermined",point:20,at:"2026-12-10T00:12:00Z",
      from:est(5,4,6),to:est(4,3,5),text:"早先读数缺一笔 <核对>。",relatedChange:{text:"不得递归"}};
    d.ruler.change={basis:"H2",state:"conflict",kind:"undetermined",point:20,at:"2026-12-11T00:19:00Z",relatedChange:earlier,
      from:est(5,4,6),to:est(10,9,11),text:"高位 40%。 "+earlier.text,boundary:{highPercent:40,usedLower:39,old:{remainingPointsUpper:61},
        low:{remainingPoints:est(78,77,79)},detail:"旧制度至多余 61 点，末报余量只作试算。"}};
    d.ruler.unitsPerPoint=d.ruler.change.from;
    Object.assign(d.window,{usedPercent:22,remainingPercent:78,remainingPoints:est(78,77,79)});
    m.scenarios=[{id:"unchanged",tokensPerPoint:est(100000,90000,110000),remainingTokens:est(7800000,7000000,8200000),hours:est(7,6,8)}];
    m.boundary={old:{remainingTokensUpper:6100000},low:{remainingTokens:est(8000000,7000000,9000000)}};
    const {html,runway,context:c}=render(d);
    for(const doc of [html,runway,c.$("#forecast-announcement").textContent]){
      assert.match(doc,/同窗回落待核/);assert.match(doc,/此前跃升.*延后结算、外部用量或额度下调/s);
      assert.match(doc,/至多余? 61 点/);assert.doesNotMatch(doc,/不得递归|标尺已更新/);
    }
    assert.equal(html.split("早先读数缺一笔 &lt;核对&gt;。").length-1,1);
    assert.match(html,/先前对照.*5 单位\/点.*4 单位\/点/s);
    assert.match(html,/按末报试算.*780 万.*至多 6,100,000 Token/s);
    m.recent.wall60m={tokensPerHour:0};m.recent.wall24h={tokensPerHour:0};
    const switched=render(d).html.split('class="change-comparison"')[1].split('class="joint-summary"')[0];
    assert.match(switched,/全部改用此模型，固定全池吞吐：60 分钟 .*3,000,000 Token\/h.*本模型 0 Token\/h.*24 小时 .*1,000,000 Token\/h.*本模型 0 Token\/h/s);
    for (const horizon of ["60 分钟","24 小时"]) assert.equal(switched.split("按全池 "+horizon).length-1,2);
    const one={value:200000,low:100000,high:null,oneSided:"lower",reason:"量化带下界为零。"};
    m.scenarios.push({id:"recent_scale",tokensPerPoint:one,remainingTokens:{...one,value:15600000,low:7700000},
      hours:{...one,value:3.55,low:1.75}},...["external","capacity_drop"].map(id=>({...m.scenarios[0],id})));
    d.ruler.change.text="高位 40%。 此前的上涨仍未判定："+earlier.text;
    const comparison=render(d).html.split('class="change-comparison"')[1].split('class="joint-summary"')[0];
    assert.equal(comparison.split("早先读数缺一笔").length-1,1);
    const [fixed,independent]=comparison.split('class="drop-cases"');
    assert.equal(fixed.split(one.reason).length-1,1,"one reason for three unbounded trial columns");
    assert.equal(independent.split(one.reason).length-1,1,"the separate low scenario keeps its own per-point reason");
    for(const key of ["external","capacity_drop"])assert.match(comparison,new RegExp('data-scenario="'+key+'"[^>]*>\\s*<span[^>]*>先前跃升.*按末报试算'));
    assert.equal((fixed.match(/≥ \d/g) || []).length,3);
    assert.match(independent,/≥ 100,000/);
    d.ruler.change.relatedChange.state="confirmed";
    assert.doesNotMatch(render(d).runway,/此前跃升/);
  }],

  ["a statistical candidate cannot displace the pending fall, its measured bound or an earlier rise",()=>{
    const d=base(),m=d.models[0],at=d.generatedAt;
    const l2={level:"L2",state:"candidate",basis:"blocks",from:est(95,92,98),to:est(94,90,99),
      text:"两个块越界，需核实。",point:30,at,affectedModels:["<first>"]};
    d.ruler.changeCandidate={since:at,ratio:94/95,recentUnitsPerPoint:l2.to,text:l2.text,status:"candidate"};
    d.ruler.change={level:"L1",basis:"H2",state:"conflict",point:17,at,from:l2.from,to:est(190,160,230),
      text:"回落仍需复读。",boundary:{old:{remainingPointsUpper:67},low:{remainingPoints:est(77,76,78)},detail:"旧制度至多余 67 点。"},
      relatedChange:{basis:"H3",state:"undetermined",text:"另有跃升。"},l2Candidate:l2};
    m.scenarios=["recent_scale","l2_candidate_scale"].map((id,i)=>({id,tokensPerPoint:est((2-i)*1e6,1e6,2e6),remainingTokens:m.remainingTokens,hours:m.hoursAtCurrentThroughput}));
    const {html,runway,context:c}=render(d);
    for(const s of [html,runway]){
      assert.match(s,/回落读数 17%/);assert.match(s,/此前跃升/);
      assert.match(s,/至多余? 67 点/);assert.match(s,/L2 候选 · 未采用.*&lt;first&gt;/);
      assert.doesNotMatch(s,/标尺已更新|<first>/);
    }
    assert.match(html,/两个块越界，需核实/);
    assert.match(html,/data-scenario="recent_scale".*若回落有效/s);
    assert.match(html,/data-scenario="l2_candidate_scale".*若采用 L2 候选标尺/s);
    assert.match(c.$("#forecast-announcement").textContent,/L2 候选，尚未采用/);
    delete d.ruler.change.l2Candidate;
    assert.doesNotMatch(render(d).runway,/L2 候选/);
  }],

  ["quality preserves rising error, signed bias, real zero and gaps on the same window axis",()=>{
    const data={...base(),quality:quality()};
    const {html,context}=render(data);six(html);
    for (const s of ["本制度已闭合 <b>3</b> 窗","近 3 窗前推误差","本地重置","0%","25.4","-2.4","+4.1",
      "缺测[1]","[1] 该窗无可计分 Token &lt;记录&gt;","没有续航检验","0/0（尚无可检验窗口）","未见漂移","两窗无同向越界",
      "下 10 点命中 <b>3/9","至窗末命中 <b>2/4","前推完整命中 5/8","<td>0/3</td>","<td>2/3</td>","<td>0/0</td>"])assert.ok(html.includes(s),s);
    assert.match(html,/<td title="0%">0<\/td>/);
    assert.match(html,/<g class="q-tokenMape"><path d="M[^L"]+M[^L"]+"/);
    assert.match(html,/<g class="q-pointsMape"><path d="M[^"]+L[^"]+L/);
    assert.doesNotMatch(html,/<g class="q-hoursMape"|<记录>/);
    const limited=context.qualityPanel(data.quality,1);
    assert.match(limited,/25\.4%/);assert.match(limited,/\[1\] 没有续航检验/);
    assert.doesNotMatch(limited,/该窗无可计分 Token|title="-2.4%"/);
    const matrix=html.match(/class="quality-matrix"[\s\S]*?<tbody>([\s\S]*?)<\/tbody>/)[1];
    assert.equal(matrix.match(/<tr>/g).length,6);
    for(const row of matrix.matchAll(/<tr>(.*?)<\/tr>/g))assert.equal(row[1].match(/<td[ >]/g).length,3);
    assert.ok(runInNewContext("qualityLimit(330)<qualityLimit(1280)",context));
  }],
  ["quality is distinct from historical validation; cold starts never claim a percentage",()=>{
    const q={...quality(),closedWindows:0,source:"previous_regime",trend:[],next10:noTests,toWindowEnd:noTests};
    q.drift={state:"none",windowsChecked:0,direction:"none",detail:"尚无两窗可比较的误差。"};
    const result=render({...base(),quality:q});
    const panel=result.context.qualityPanel(q,3);
    assert.match(panel,/沿用上一制度/);assert.match(panel,/本制度已闭合 <b>0/);
    assert.equal(panel.split("0/0（尚无可检验窗口）").length-1,2);
    assert.doesNotMatch(panel,/0%|5\/8|<svg/);
    assert.match(panel,/尚无两窗可比较/);
    assert.match(render(base()).html,/服务未返回本制度的前推检验结果/);
    q.trend=[{...q,pointsMape:noScore("扣点未成熟"),tokenMape:noScore("构成未知"),hoursMape:noScore("续航未测"),signedError:noScore("偏差未测")}];
    const allMissing=result.context.qualityTrend(q.trend);
    for (const detail of ["扣点未成熟","构成未知","续航未测","偏差未测"])assert.ok(allMissing.includes(detail));
    assert.doesNotMatch(allMissing,/<svg|0%/);
  }],
  ["a pending k shows both sign tests but never changes a forecast cell or the runway",()=>{
    const m=candidate(), data={...base(),models:[model(m.modelId,100000)],quality:quality()};
    const initial=render(data);
    data.quality.candidates=[m];
    const pending=render(data);six(pending.html);
    const table=html=>html.match(/<table class="forecast-table forecast-models">[\s\S]*?<\/table>/)[0];
    assert.equal(table(pending.html),table(initial.html));
    assert.equal(pending.runway,initial.runway);
    assert.doesNotMatch(pending.html,/已晋升|实测 k|生效 k|class="quality-promotion"/);
    const row=pending.html.match(/<div class="quality-candidate">[\s\S]*?<\/div>/)[0];
    for(const text of [m.statusText,m.modelId,"30 对 / 4 窗","未应用","候选 k 0.906","改善量的 90% 区间 [+0.155, +2.271] 个百分点","误差减少 1.202 个百分点",
      "按对胜负 22:8","p=0.016125","按窗胜负 3:1","p=0.625","门槛 1 个百分点"])assert.ok(row.includes(text),text);
    assert.ok(row.includes("p="+m.pairSignP),"full sign-test value stays available");
    assert.match(row,/同组前推误差：卡价 11\.708% → 候选 10\.506%/);
    data.quality.candidates=[];
    data.quality.promoted=[{...m,status:"promoted",statusText:"已晋升"}];
    const active=render(data).html;
    assert.doesNotMatch(active,/实测 k/);assert.match(active,/生效 k 0\.906/);
    assert.equal(table(active),table(initial.html),"eligible coefficient is not evidence of a promoted display target");
    data.models[0].basis="joint_target_calibrated";
    assert.match(table(render(data).html),/联合校准/);
    assert.match(active,/单次分辨率 10 个百分点/);assert.match(active,/门槛 1 个百分点/);
    assert.doesNotMatch(active,/待复核|未应用/);
  }],
  ["candidate evidence retains negative bounds, ties, small probabilities and missing reasons",()=>{
    const q=quality();
    q.candidates=[{...candidate(),modelId:"<candidate>",gainLow90:-0.0043,gainHigh90:0,
      pairWins:0,pairLosses:27,pairSignP:1.49e-8,windowSignP:noScore("等待逐窗检验")}];
    const {html}=render({...base(),quality:q});
    assert.match(html,/&lt;candidate&gt;/);
    assert.match(html,/\[-0\.004, 0\] 个百分点/);
    assert.match(html,/按对胜负 0:27/);
    assert.match(html,/>p=1\.5e-8</);
    assert.match(html,/p=等待逐窗检验/);
  }],
  ["active k, pairing evidence and all drift states are reported, not re-fitted",()=>{
    const data={...base(),quality:quality()};
    data.quality.promoted=[{modelId:"model-a",k:1.1,low:.9,high:1.3,blocks:12,windows:4,pairs:21,cardMape:32.1,candidateMape:15.1,gain:17,quantizationFloor:10}];
    data.quality.drift={state:"alert",windowsChecked:2,direction:"higher",detail:"两窗偏高 <核对>"};
    const {html}=render(data);six(html);
    assert.doesNotMatch(html,/实测 k|12 块/);
    for (const s of ["生效 k 1.1","0.9–1.3","4 窗","21 对","卡价 32.1%","折算 15.1%",
      "改善 17 个百分点","单次分辨率 10 个百分点","可能的官方调整","偏高","两窗偏高 &lt;核对&gt;"])assert.ok(html.includes(s),s);
    data.quality.drift={state:"candidate",windowsChecked:1,direction:"lower",detail:"最近一窗越界"};
    data.quality.promoted=[];
    const reverted=render(data).html;
    assert.match(reverted,/漂移候选 · 偏低/);assert.doesNotMatch(reverted,/生效 k|实测 k 1.1|<核对>/);
  }],
  ["both ledgers count only identical usage and disclose unequal and incomplete matches separately",()=>{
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
  }],
  ["selected Claude account never inherits machine overlap, recovered usage or another snapshot",()=>{
    const claudeTokens = {confirmed:1000,basis:"message_id",matchedTurns:5,unmatchedTurns:2,unmatchedTurnsWithoutUsage:1,
      t3Only:9,nativeOnly:433,nativeOnlySubagentTokens:400,
      mainAgent:{nativeTokens:1143,t3Tokens:1079,nativeOnly:33,nativeMessages:13,nativeOnlyMessages:4,confirmedMessages:7},
      unverified:{mismatched:{spans:1,nativeMessages:1,nativeTokens:50,t3Tokens:60},
        t3MissingUsage:{spans:1,nativeMessages:1,nativeTokens:60,t3Tokens:10,spansWithoutUsage:0}}};
    const data = {supplier:"anthropic",accountScope:"school-key",accountModels:[{accountKey:"school-key",label:"学校"}],
      totals:{totalTokens:12000},coverage:{nativeKnownTokensAdded:8000},
      overlap:{windowKind:"local_days",from:"2026-12-06T05:00:00Z",to:"2026-12-12T05:01:00Z",timeZone:"America/New_York",
        accountScope:"all",claudeTokens,selectedAccount:{accountScope:"school-key",native:{totalTokens:134,messages:4,subagentTokens:13},
          intersection:unavailable("T3 无计费账户关联")}}};
    const html=shared.overlapMarkup(data,false);
    assert.match(html,/学校.*原生 134 Token.*子代理 13 Token.*账户交集：T3 无计费账户关联[\s\S]*全机核对/);
    for (const page of [html,shared.overlapMarkup(data,true)]) {
      for (const term of ["含今天","America/New_York","1,000 Token","1,143","1,079","13 条","7 轮","另有子代理 400","合计 1,543","其中 1 轮缺量"]) assert.ok(page.includes(term),term);
      assert.match(page,/T3 缺量<\/th>\s*<td>60<small>1 条<\/small><\/td><td>10<small>1 轮/);
      assert.doesNotMatch(page,/12,000|8,000|school-key|Codex/);
    }
    assert.doesNotMatch(shared.overlapMarkup({...data,accountScope:"other-key"},false),/134 Token|学校/);
    assert.doesNotMatch(shared.overlapMarkup({...data,endsAt:"2026-12-12T05:02:00Z"},true),/1,000 Token/);
    claudeTokens.mainAgent.t3Tokens=null;
    Object.assign(claudeTokens.unverified.t3MissingUsage,{t3Tokens:0,spansWithoutUsage:1});
    assert.match(shared.overlapMarkup(data,false),/T3 缺量[^]*?未记录[^]*?已记合计[^]*?未记录/);
  }],
  ["Codex missing usage keeps the observed subtotal, not a fabricated empty total",()=>{
    const codexTokens={matchedTurns:2,unmatchedTurns:1,unmatchedTurnsWithoutUsage:1,basis:"turn_id",confirmed:100,t3Only:0,
      nativeOnly:20,nativeOnlySubagentTokens:15,unverified:{mismatched:{spans:0,nativeTokens:0,t3Tokens:0},
        t3MissingUsage:{spans:1,nativeTokens:25,t3Tokens:null}}};
    const render=()=>shared.overlapMarkup({supplier:"openai",overlap:{codexTokens}},true);
    assert.match(render(),/T3 缺量[^]*?<td>25<\/td><td>未记录[^]*?已记合计[^]*?<td>145<\/td><td>100<small>3 轮/);
    Object.assign(codexTokens,{confirmed:0,matchedTurns:1});
    assert.match(render(),/已记合计[^]*?<td>45<\/td><td>未记录<small>2 轮/);
    codexTokens.unverified.t3MissingUsage.t3Tokens=0;
    assert.match(render(),/已记合计[^]*?<td>45<\/td><td>0<small>2 轮/);
  }],
  ["confirmed overlap is not the T3 total and unread sources are visible",()=>{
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
  }],
  ["local daily bins keep 23 and 25-hour days and repeated sub-day instants",()=>{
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
  }],
  ["context readings preserve observed limits, sparse slopes, zero and one-sided time",()=>{
    const {scope}=contextHarness();
    const c=contextData(),show=fields=>scope.contextReadingMarkup({...c,...fields});
    const full=show({});
    for(const label of ["59,100 / 100,000","40,900","6 个读数","覆盖 10 分钟","15 对斜率","次序统计 · 排序位 1",
      "1,150","750 至 1,550 Token/分","35.57 分钟","26.39 至 54.53 分钟",c.detail])assert.ok(full.includes(label),label);
    const lower=show({isStale:true,interval:{method:"observed_range",rank:0,growthLow:-10,growthHigh:2000,
      minutesLow:20.45678,minutesHigh:null,oneSided:"lower"}});
    assert.match(lower,/历史读数/);assert.match(lower,/实测极值/);assert.match(lower,/-10 至 2,000/);
    assert.match(lower,/至少 20\.456 分钟/);assert.doesNotMatch(lower,/35\.57|Infinity/);
    const point=show({interval:{method:"point_only",rank:0},sampleCount:2,pairCount:1,coverageMinutes:1});
    assert.match(point,/单对点值/);assert.match(point,/35\.57 分钟/);assert.doesNotMatch(point,/26\.39|54\.53/);
    const missing=show({interval:{method:"no_elapsed_pair"},sampleCount:0,pairCount:0,coverageMinutes:0,latest:null,
      currentContextTokens:null,contextWindow:null,estimatedMinutesRemaining:null,growthTokensPerMinute:null,
      detail:"近 6 小时没有上下文读数。",reasonCode:"no_context_observations"});
    assert.match(missing,/0 个读数 · 覆盖 0 分钟 · 0 对斜率 · 无异时读数对/);
    assert.match(missing,/近 6 小时没有上下文读数/);assert.doesNotMatch(missing,/0 \/ 0|<strong>0 分钟/);
    assert.match(show({estimatedMinutesRemaining:0,interval:{method:"no_elapsed_pair"},latest:{...c.latest,remainingTokens:0}}),/<strong>0 分钟/);
  }],
  ["session changes isolate slow responses, error retention and the account burn scope",async()=>{
    const {scope,state,node,requests}=contextHarness();
    const tick=()=>new Promise(resolve=>setImmediate(resolve));
    state.overview.activeSessions=[{sessionId:"child",title:"agent",lastEventAt:"2026-12-10T11:00Z",child:true},
      {sessionId:"A",title:"first",lastEventAt:"2026-12-10T09:00Z"},{sessionId:"B 2",title:"recent",lastEventAt:"2026-12-10T10:00Z"}];
    assert.equal(scope.advancedAnalyticsRunwayPath(),"/api/v1/analytics/runway");
    scope.syncRunwaySession();scope.syncRunwaySession();
    assert.equal(requests.length,1);assert.match(requests[0].path,/sessionId=B\+2$/);
    state.runwaySessionId="A";scope.syncRunwaySession();assert.ok(requests[0].options.signal.aborted);
    requests[1].resolve({context:contextData()});await tick();
    requests[0].resolve({context:{...contextData(),sessionId:"B 2",detail:"old response"}});await tick();
    assert.match(node.innerHTML,/40,900/);assert.doesNotMatch(node.innerHTML,/old response/);
    scope.syncRunwaySession(true);requests[2].reject(Error("offline"));await tick();
    assert.match(node.innerHTML,/保留该会话上次读数/);assert.match(node.innerHTML,/40,900/);
    state.runwaySessionId="";state.advancedFlowFilterKind="sessionId";state.advancedFlowFilterValue="X&1";
    scope.syncRunwaySession();assert.match(requests[3].path,/sessionId=X%261$/);
    assert.match(node.innerHTML,/正在读取该会话 · 以下为上一会话的读数：first · A<[\s\S]*40,900/);
    requests[3].resolve({context:contextData()});await tick();
    assert.match(node.innerHTML,/未返回所选会话的上下文读数 · 以下为上一会话的读数：first · A<[\s\S]*40,900/);
  }],
  ["ledger disclosure keeps both generations, signed corrections, zero rows and real switch state",()=>{
    const source=providers.slice(providers.indexOf("function ledgerTime("),providers.indexOf("async function refreshLedgerChange("));
    const scope={...shared};runInNewContext(common+source,scope);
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
  }],
  ["runway exposes only verified 1h/12h observation rates, never a second exhaustion clock", () => {
    const panel={innerHTML:"", classList:{add(){}}};
    const source=app.slice(app.indexOf("function renderQuotaRates("),app.indexOf("function renderAdvancedRunway()"));
    const quota={resetsAt:new Date(Date.now()+86400000).toISOString(),modes:[{mode:"continuous_active",state:"known",estimatedMinutesRemaining:999,burnPercentPerHour:1,sampleCount:5},{mode:"recent",state:"unknown",reason:"no_positive_burn_observed",burnPercentPerHour:0,sampleCount:3},{mode:"intermittent",state:"known",estimatedMinutesRemaining:120,burnPercentPerHour:2,lastsUntilReset:false,sampleCount:10}]};
    runInNewContext(source+"\nrenderQuotaRates(quota);",{quota,$:()=>panel,escapeHtml:String,formatSessionTimestamp:String,advancedAnalyticsDuration:value=>String(value)+" 分钟",advancedAnalyticsReason:()=>"未观测到可信下降",advancedAnalyticsPanelClass:value=>value,advancedAnalyticsStateLabel:value=>value,formatInteger:String,integer:{format:String}});
    assert.match(panel.innerHTML,/持续活跃时[\s\S]*5 个读数/);
    assert.match(panel.innerHTML,/近 1 小时[\s\S]*3 个读数/);
    assert.match(panel.innerHTML,/近 12 小时[\s\S]*10 个读数/);
    assert.doesNotMatch(panel.innerHTML,/用尽|999 分钟|120 分钟|当前无持续消耗|点\/h/);
    const show=()=>runInNewContext(source+"\nrenderQuotaRates(quota);",{quota,$:()=>panel,escapeHtml:String,
      advancedAnalyticsReason:()=>"无有效读数",formatSessionTimestamp:String,formatInteger:String});
    Object.assign(quota.modes[1],{sourceMetric:"officialTrend60m",horizonMinutes:60});
    Object.assign(quota.modes[2],{sourceMetric:"officialTrend12h",horizonMinutes:720});
    show();assert.match(panel.innerHTML,/近 1 小时<\/strong>0\.00 点\/h/);
    assert.match(panel.innerHTML,/近 12 小时<\/strong>2\.00 点\/h/);
    quota.modes[1].horizonMinutes=1440;quota.modes[2].sourceMetric="officialTrend24h";
    show();assert.doesNotMatch(panel.innerHTML,/点\/h/);
    const d=base();d.pace.wall60m.hoursToExhaustion=unavailable("未见 60 分钟计价");
    d.pace.officialTrend24h={pointsPerHour:500};
    const {context,runway}=render(d);
    const rates=context.$("#quota-rate-observations").innerHTML;
    assert.match(rates,/未见 60 分钟计价/);assert.match(rates,/0\.71 点\/h/);
    assert.doesNotMatch(rates+runway,/500 点\/h/);
  }],
];
let failed=0; for(const [name,run] of tests){try{await run(); console.log("PASS "+name);}catch(error){failed++;console.error("FAIL "+name+"\n"+error.message);}}
console.log(`RESULT total=${tests.length} passed=${tests.length-failed} failed=${failed}`); process.exitCode=failed?1:0;
