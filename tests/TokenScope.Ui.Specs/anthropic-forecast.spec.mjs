import assert from "node:assert/strict";
import {readFile} from "node:fs/promises";
import {forecastKey, metricText, resolveForecast, renderForecastAccounts, createClaudeForecast} from "../../src/TokenScope.App/wwwroot/claude-forecast.js";

const now = Date.now(), at = seconds=>new Date(now+seconds*1000).toISOString();
const meta = {schemaVersion:2,provider:"claude",methodVersion:"claude-joint-c1-v036",mode:"as_of",generatedAt:at(-1),recordedThrough:at(-1)};
const id = (key,org)=>({accountKey:key,orgKey:org,plan:"Plan",regime:"r",revision:"a"});
const one=id("short-one","org-a"), two=id("short-two","org-b");
const native = (identity, label, full) => ({label,accountKey:full,identityMap:{status:"verified",...identity},
  quota:{status:"observed",pools:[{limitScope:"five_hour",observedAt:at(-12),resetsAt:at(500),percent:0,isActive:true}]}});
const school=native(one,"学校","long-native-A"), personal=native(two,"个人","long-native-B");
const data={generatedAt:at(0),accountScope:school.accountKey,accountModels:[school,personal]};
const live={value:2,low:1,high:4};
const zero={status:"zero",pointStatus:"bound_only",low:0,high:0};
const unpriced={unavailable:true,reasonCode:"unpriced",detail:"未计价模型"};
function forecast(identity, label) {
  const window={...identity,windowKey:"key",limitId:"five_hour",limitKind:"five_hour",usedPercent:0,
    remainingPercent:100,remainingPoints:{value:100,low:99.95,high:100},phase:"active",isActive:true,
    observedAt:at(-12),resetsAt:at(500),pointsPerNativePercent:1,pointUnit:"five_hour_point"};
  const metric = hours=>({balanceAt:window.observedAt,rateFrom:at(-3600*hours-1),rateTo:at(-1),projectedFrom:at(-1),
    calls:1,tokensPerHour:240/hours,pointsPerHour:live,hoursToExhaustion:live,resetOrder:"reset_first"});
  const targets={tokensPerPoint:{...live,status:"combined_only"},remainingTokens:{status:"unbounded",low:2000,high:null},hoursAtCurrentThroughput:zero};
  const counts={hits:0,tests:0,partial:0,censored:0};
  return {...meta,account:{...identity,limitId:window.limitId},windows:[{...window,pace:{wall60m:metric(1),wall24h:metric(24)},
      rulerState:{targets,card:targets,cardStatus:"incompatible"}}],window,binding:{windowKey:"key",state:"undetermined",
        candidateWindowKeys:["key"],resolvedWindowKey:null,byModel:{[label]:null}},ruler:{windowKey:"key",
        joint:{status:"optimal",method:"joint_c1",cardStatus:"incompatible"}},diagnostics:{windowKey:"key"},
    models:[{modelId:label,pointWindowKey:"key",throughputWindowKey:"key",bindingLimit:null,metric:"wall60m",tokensPerHour:240,
      recent:{tokens:0,calls:1,subagentTokens:0},tokensPerPoint:unpriced,remainingTokens:live,hoursAtCurrentThroughput:zero,
      joint:{targets,card:{tokensPerPoint:{status:"infeasible"}},cardStatus:"incompatible"},projectedFrom:meta.generatedAt}],
    quality:{methodVersion:meta.methodVersion,regimeId:"r",source:"quantization",closedWindows:1,next10:counts,toWindowEnd:counts,
      trend:[{resetsAt:at(-500),signedError:-2.1,pointsMape:2.1,tokenMape:unpriced,hoursMape:unpriced,next10:counts,toWindowEnd:counts}]}};
}
const a=forecast(one,"Alpha"),b=forecast(two,"Beta");
const ok=(o,d)=>resolveForecast(o,d,now);
assert.equal(ok(data,a)[0].doc,a);
assert.ok(ok(data,b)[0].error);
const precise=structuredClone(a);
precise.windows[0].resetsAt=precise.window.resetsAt=at(500).replace("Z","9830Z");
assert.equal(ok(data,precise)[0].doc,precise);
precise.windows[0].resetsAt=precise.window.resetsAt=at(500.001);
assert.ok(ok(data,precise)[0].error);
precise.windows[0].resetsAt=precise.window.resetsAt=at(500);
precise.windows[0].observedAt=precise.window.observedAt=at(-12).replace("Z","0001Z");
assert.ok(ok(data,precise)[0].error);
assert.ok(ok({...data,accountModels:[school,{...school,accountKey:"duplicate"}]},a)[0].error);
assert.ok(ok({...data,accountModels:[{...school,identityMap:{status:"unlinked"}}]},a)[0].error);
const all={...data,accountScope:"all"};
const envelope={...meta,accounts:[b,a]};
assert.deepEqual(ok(all,envelope).map(r=>r.doc),[a,b]);
assert.ok(ok(all,{...envelope,accounts:[a,b,b]})[1].error);
for(const change of [
  doc=>doc.account.orgKey="other",doc=>doc.account.plan="other",doc=>doc.account.regime="changed",
  doc=>doc.account.revision="b",doc=>doc.window.observedAt=at(-120),doc=>doc.windows[0].usedPercent=10,
  doc=>doc.windows[0].resetsAt=at(-1),doc=>doc.windows[0].pace.wall60m.balanceAt=at(-20),
  doc=>doc.windows[0].pace.wall24h.rateFrom=at(-60),doc=>doc.models[0].pointWindowKey="other",
  doc=>doc.diagnostics.windowKey="other",doc=>doc.quality.regimeId="other",doc=>doc.ruler.joint.method="old",
  doc=>doc.methodVersion="old",doc=>doc.mode="retrospective",doc=>doc.provider="codex",doc=>doc.schemaVersion=1]) {
  const old=structuredClone(a);change(old);
  const result=ok(all,{...envelope,accounts:[old,b]});
  assert.ok(result[0].error,String(change));assert.equal(result[1].doc,b);
}
assert.ok(resolveForecast(data,a,now+61000)[0].error);
const ending=structuredClone(a), beforeReset=structuredClone(all);
ending.window.resetsAt=ending.windows[0].resetsAt=beforeReset.accountModels[0].quota.pools[0].resetsAt=at(5);
const cut={...meta,accounts:[ending,b]};
assert.ok(resolveForecast(beforeReset,cut,now+4999).every(r=>r.doc));
const crossed=resolveForecast(beforeReset,cut,now+5000);
assert.ok(crossed[0].error);assert.equal(crossed[1].doc,b);
const inactive=structuredClone(a);
inactive.window={windowKey:null,phase:"no_window",isActive:false};
inactive.ruler.windowKey=inactive.diagnostics.windowKey=inactive.binding.windowKey=null;
Object.assign(inactive.windows[0],{phase:"stale",isActive:false});
const noReading={unavailable:true,reasonCode:"no_official_readings",detail:"缺本池读数"};
inactive.models[0]={modelId:"Alpha",recent:{tokens:12,calls:1},bindingLimit:null,
  tokensPerPoint:noReading,tokensPerHour:noReading,metric:"wall60m"};
const history=renderForecastAccounts(data,ok(data,inactive));
assert.match(history,/data-pool-active="false"/);
assert.match(history,/读数过期/);assert.match(history,/原报 0%/);
assert.match(history,/12 Token/);assert.doesNotMatch(history,/余 100%/);
assert.match(history,/近 60m · <span[^>]+>无有效读数<\/span><\/small>/);
for (const [rate,display] of [[0,"0"],[{...noReading,bounds:{low:0,high:12}},"0–12"]]) {
  const windowed=structuredClone(a);
  windowed.models[0].tokensPerHour=rate;
  assert.ok(renderForecastAccounts(data,ok(data,windowed)).includes(">"+display+"</span> Token/h"));
}
const moved=structuredClone(data);moved.accountModels[0].quota.pools[0].observedAt=at(-5);
assert.notEqual(forecastKey(data),forecastKey(moved));
assert.ok(ok(moved,a)[0].error);
assert.equal(forecastKey(data),forecastKey({...data,generatedAt:at(4)}));
assert.equal(metricText(zero),"0（已证）");
assert.equal(metricText({status:"infeasible"}),"证据冲突");
assert.equal(metricText({status:"unresolved",low:null,high:null}),"待核实");
assert.equal(metricText({status:"not_applicable"}),"不适用");
assert.equal(metricText({status:"unbounded",low:1,high:null}),"≥ 1");
assert.equal(metricText({...unpriced,bounds:{low:0,high:123}}),"0–123");
assert.match(metricText({value:2,low:1,high:null,oneSided:"lower",reason:"开放"}),/2 .*≥ 1/);
const html=renderForecastAccounts(all,ok(all,envelope));
assert.equal(html.match(/data-pool-active="true"/g).length,2);
for (const account of [0,1]) {
  assert.ok(html.includes(`href="#cf-account-${account}-quality"`));
  assert.ok(html.includes(`id="cf-account-${account}-quality" tabindex="-1">预测质量`));
}
for(const word of ["Alpha","Beta","0 Token","每 1% 额度约","仅此模型时长","仅组合","不可行","不相容的卡价对照","0/0","尚未检验","-2.1%","缺价","0 h（已证）"]) assert.ok(html.includes(word),word);
assert.doesNotMatch(html,/undefined|NaN|Infinity|\[object Object\]|long-native-|org-[ab]/);
for (const row of html.matchAll(/<table class="cf-table cf-models"[\s\S]*?<tbody>([\s\S]*?)<\/tbody>/g)) {
  assert.equal(row[1].match(/class="cf-method"/g).length,3);
  assert.equal(row[1].match(/class="cf-value"/g).length,9);
  for (const label of ["按读数估算","联合范围","等系数试算"]) assert.equal(row[1].split(label).length,2);
}
assert.match(html,/按读数估算[\s\S]+联合范围[\s\S]+等系数试算/);
assert.equal(metricText({bounds:{low:0,high:null},unavailable:true,reasonCode:"observations_missing"},"hours"),"0–∞ h");
assert.equal(metricText({status:"zero_lower",low:0,high:23.441},"hours"),"0–23.45 h");
const nodes=new Map(),node=()=>({textContent:"",innerHTML:"",replaceChildren(){this.innerHTML="";},setAttribute(){}});
const root={dataset:{},querySelector(s){if(!nodes.has(s))nodes.set(s,node());return nodes.get(s);}};
const requests=[];
const panel=createClaudeForecast(root,path=>new Promise((resolve,reject)=>requests.push({resolve,reject,path})),()=>true);
const old=panel.update(data);
assert.match(requests[0].path,/provider=claude&account=long-native-A$/);
const changed={...data,accountScope:personal.accountKey};
const next=panel.update(changed);
requests[1].resolve(b);await next;
const body=root.querySelector("#claude-forecast-body");
assert.match(body.innerHTML,/Beta/);
requests[0].resolve(a);await old;
assert.doesNotMatch(body.innerHTML,/Alpha/);
const failure=panel.update(changed,true);
requests[2].reject(new Error("offline"));await failure;
assert.equal(root.dataset.state,"error");
assert.doesNotMatch(body.innerHTML,/Beta/);
const retry=panel.update(changed,true);
requests[3].resolve(b);await retry;
assert.equal(root.dataset.state,"ready");
panel.clear("switch");
await panel.update({...data,accountScope:"unassigned"});
assert.equal(requests.length,4);
assert.equal(root.dataset.state,"identity");
panel.clear("");
// Same native handle, a different organization. The resolved response from
// the earlier bridge cannot win even when it arrives last.
const prior=panel.update(data);
const switched={...data,accountModels:[{...school,identityMap:personal.identityMap}]};
const newer=panel.update(switched);
requests[5].resolve(b);await newer;
requests[4].resolve(a);await prior;
assert.match(body.innerHTML,/Beta/);assert.doesNotMatch(body.innerHTML,/Alpha/);
panel.clear("done");
console.log("PASS Claude: native identity, pools, independent rejection, mixed states, request order, retry and unassigned");
for (const path of process.argv.slice(2)) {
  const file=JSON.parse(await readFile(path,"utf8"));
  const doc=file.full?.dto || file;
  const input={accountScope:"all",generatedAt:doc.generatedAt,accountModels:doc.accounts.map((d,i)=>({
    accountKey:"native-"+i,label:"账户 "+(i+1),identityMap:{status:"verified",accountKey:d.account.accountKey,orgKey:d.account.orgKey},
  }))};
  const results=resolveForecast(input,doc,Date.parse(doc.generatedAt));
  for (const r of results) assert.ok(r.doc,r.error);
  const output=renderForecastAccounts(input,results);
  // Some clock controls use one-letter identities that also occur in "API".
  // Renaming every identity field must leave the entire presentation identical.
  const renamed=JSON.parse(JSON.stringify(results,(k,v)=>k==="accountKey"||k==="orgKey"?"private-"+k:v));
  assert.equal(renderForecastAccounts(input,renamed),output);
  for (const item of doc.accounts) {
    for (const key of [item.account.accountKey,item.account.orgKey]) if (key.length>1) assert.ok(!output.includes(key));
    for (const m of item.models) assert.ok(output.includes(m.label || m.modelId));
  }
  if (doc.mode==="retrospective") {
    for(const str of ["追溯","若专属适用","若待证专属不适用","仅假设专属和共享周同尺","恢复此前活跃","0/0"])assert.ok(output.includes(str),str);
  }
  assert.doesNotMatch(output,/undefined|NaN|Infinity|\[object Object\]/);
  console.log("PASS offline response",doc.mode,doc.accounts.length,doc.accounts.reduce((n,d)=>n+d.models.length,0),"model rows");
}
