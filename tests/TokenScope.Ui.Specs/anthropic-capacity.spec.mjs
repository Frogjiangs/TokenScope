import assert from "node:assert/strict";
import { createClaudeForecast, forecastKey, resolveForecast, renderForecastAccounts }
  from "../../src/TokenScope.App/wwwroot/claude-forecast.js";

const now = Date.now();
const at = delta => new Date(now + delta).toISOString();
const header = { provider:"claude", schemaVersion:3, methodVersion:"claude.capacity.v1",
  mode:"as_of", generatedAt:at(0), recordedThrough:at(0) };
function sample(letter,used) {
  const id = {status:"verified",accountKey:letter.repeat(10),orgKey:"7".repeat(10),plan:"sample",tier:"standard"};
  const pool = {limitScope:"five_hour",windowKey:"limit:session",source:"claude_config_cache",
    isActive:true,observedAt:at(-60000),resetsAt:at(5000),percent:used,usedPercent:used,fullPercent:100,
    remainingPercent:100-used,capacityState:"active"};
  const week = {...pool,limitScope:"weekly_all",windowKey:"limit:weekly_all",resetsAt:at(86400000),
    percent:0,usedPercent:0,remainingPercent:100};
  const special = {...week,limitScope:"weekly_scoped",windowKey:"limit:weekly_scoped:example",scopeModel:"Example",
    isActive:false,fullPercent:null,remainingPercent:null,capacityState:"inactive",capacityDetail:"此池未生效"};
  const pools = [pool,week,special];
  const row = {accountKey:letter.repeat(64),identityMap:id,label:"<"+letter+">",quota:{status:"observed",pools}};
  const card = {...header,account:id,pools:structuredClone(pools),basisText:"没有套餐与 Token 的兑换率。"};
  const overview = {accountScope:row.accountKey,capacityMethod:header.methodVersion,accountModels:[row],
    quotaSummary:{collectorState:"watching",replayPending:false},canCalibrateAccount:true};
  return {row,card,overview};
}
const a=sample("a",5.1), b=sample("b",100);
const all={...a.overview,accountScope:"all",canCalibrateAccount:false,accountModels:[a.row,b.row]};
const envelope={...header,accounts:[b.card,a.card]};
const show=(data,payload,when=now)=>renderForecastAccounts(data,resolveForecast(data,payload,when));
const baseline=show(all,envelope);
assert.match(baseline,/剩余 94.9%/);
assert.match(baseline,/整轮 100% · 已用 5.1%/);
assert.match(baseline,/剩余 0%/);
assert.match(baseline,/剩余 100%/);
assert.match(baseline,/Example 7 天额度/);
assert.match(baseline,/此池未生效/);
assert.ok(baseline.indexOf("&lt;a&gt;") < baseline.indexOf("&lt;b&gt;"));
assert.doesNotMatch(baseline,/本窗构成|质量|吞吐|时长|预测|晋升|消耗速度|小时后/);

const history=structuredClone(all);
history.rolling24HoursExact={totals:{totalTokens:987654321}};
history.accountModels[0].models=[{label:"other",totalTokens:999999}];
history.fiveHour={remainingTokens:1111,minutesToLimit:0.01};
assert.equal(forecastKey(history),forecastKey(all));
assert.equal(show(history,envelope),baseline);
for (const transform of [
  d => { d.methodVersion="claude-joint-c1-v036"; d.models=[{remainingTokens:555}]; },
  d => { d.mode="retrospective"; },
  d => { d.account.orgKey="8".repeat(10); },
  d => { d.account.tier="other"; },
  d => { d.pools[0].resetsAt=at(5001); },
  d => { d.pools[0].usedPercent=21; },
  d => { d.pools[0].remainingPercent=2; },
  d => { d.pools.push(d.pools[0]); }
]) {
  const invalid=structuredClone(a.card);
  transform(invalid);
  assert.ok(resolveForecast(a.overview,invalid,now)[0].error);
  assert.doesNotMatch(show(a.overview,invalid),/剩余 94.9|555/);
}
assert.ok(resolveForecast({...a.overview,capacityMethod:undefined},a.card,now)[0].error);
assert.ok(resolveForecast(a.overview,a.card,now+60000)[0].error);
const reset=show(all,envelope,now+5000);
assert.doesNotMatch(reset,/剩余 94.9/);
assert.match(reset,/已重置，等新读数[\s\S]*重置前余 94.9%/);
assert.match(reset,/剩余 100%/);
const aging=structuredClone(a);
aging.overview.accountModels[0].quota.pools[0].observedAt=aging.card.pools[0].observedAt=at(-899999);
const staleView=show(aging.overview,aging.card,now+2);
assert.match(staleView,/上次剩余 94.9%[\s\S]*读数 · 等新读数/);
assert.doesNotMatch(staleView,/<b>剩余 94.9%/);
assert.match(staleView,/剩余 100%/);
const changed=structuredClone(all);
changed.accountModels[0].identityMap.status="unlinked";
assert.notEqual(forecastKey(changed),forecastKey(all));
assert.doesNotMatch(show(changed,envelope),/剩余 94.9/);
assert.match(show(changed,envelope),/剩余 0%/);

const idle=sample("c",0);
for (const p of [idle.card.pools[0],idle.row.quota.pools[0]])
  Object.assign(p,{state:"no_reset",resetsAt:null});
const idleView=resolveForecast(idle.overview,idle.card,now)[0];
assert.equal(idleView.doc?.pools[0].remainingPercent,100);
assert.equal(idleView.doc.pools[0].resetsAt,null);
for(const patch of [{isActive:false},{scopeModel:"Fable",limitScope:"weekly_scoped"},
  {percent:5,usedPercent:5,remainingPercent:95},{source:"t3_provider_log"},{resetsAt:"invalid"}]) {
  const changed=structuredClone(idle);
  for(const p of [changed.card.pools[0],changed.row.quota.pools[0]]) Object.assign(p,patch);
  assert.ok(resolveForecast(changed.overview,changed.card,now)[0].error);
}
const elements=new Map();
const root={dataset:{},querySelector(key) {
  if (!elements.has(key)) elements.set(key,{setAttribute(){},replaceChildren(){this.innerHTML="";}});
  return elements.get(key);
}};
const requests=[];
const ui=createClaudeForecast(root,path=>new Promise((resolve,reject)=>requests.push({path,resolve,reject})),()=>true);
const body=root.querySelector("#claude-forecast-body");
const old=ui.update(a.overview);
assert.equal(requests[0].path,"/api/v1/analytics/quota-forecast?provider=claude&account="+a.row.accountKey);
const next=ui.update(b.overview);
requests[1].resolve(b.card);
await next;
requests[0].resolve(a.card);
await old;
assert.equal(root.dataset.state,"ready");
assert.match(body.innerHTML,/剩余 0%/);
assert.doesNotMatch(body.innerHTML,/剩余 94.9/);
const failed=ui.update(b.overview,true);
requests[2].reject(new Error("synthetic"));
await failed;
assert.equal(root.dataset.state,"error");
assert.equal(root.dataset.stale,"true");
assert.match(body.innerHTML,/剩余 0%/);
const recover=ui.update(b.overview);
requests[3].resolve(b.card);
await recover;
assert.equal(root.dataset.state,"ready");
const stale=ui.update(a.overview);
assert.match(body.innerHTML,/cf-skeleton[^>]*>正在读取本账户额度</);
requests[4].resolve({...a.card,methodVersion:"claude-joint-c1-v036"});
await stale;
assert.equal(root.dataset.state,"error");
assert.doesNotMatch(body.innerHTML,/剩余 94.9/);
const idleLoad=ui.update(idle.overview);
requests[5].resolve(idle.card);
await idleLoad;
assert.equal(root.dataset.state,"ready");
assert.match(body.innerHTML,/剩余 100%/);
assert.doesNotMatch(body.innerHTML,/Invalid Date|未核实本轮额度读数/);
ui.clear("换号");
assert.match(body.innerHTML,/cf-skeleton[^>]*>换号</);
console.log("PASS Anthropic capacity: same evidence, accounts, pools, zero, reset, old cache, retry and late replies");
