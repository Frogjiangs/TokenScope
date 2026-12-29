import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { runInNewContext } from "node:vm";
import { createClaudeForecast, forecastKey, renderForecastAccounts, resolveForecast }
  from "../../src/TokenScope.App/wwwroot/claude-forecast.js";
import * as t3 from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import * as quota from "../../src/TokenScope.App/wwwroot/quota-figures.js";

const now = Date.parse("2026-12-10T15:00:00Z");
const at = (ms = 0) => new Date(now + ms).toISOString();
const minute = 60000;
const header = { provider:"claude", schemaVersion:3, methodVersion:"claude.capacity.v1",
  mode:"as_of", generatedAt:at(), recordedThrough:at() };

function pool(limitScope, used, changes = {}) {
  return { limitScope, windowKey:"limit:" + limitScope, source:"claude_config_cache", state:"observed",
    isActive:true, observedAt:at(-minute), resetsAt:at((limitScope === "five_hour" ? 60 : 1440) * minute),
    capacityState:"active", fullPercent:100, percent:used, usedPercent:used, remainingPercent:100 - used, ...changes };
}

function account(slot, pools, identity = {}) {
  const key = slot === "school" ? "a" : "b";
  return { slot, label:slot === "school" ? "机构" : "个人", accountKey:key.repeat(64),
    identityMap:{status:"verified", accountKey:key.repeat(10), orgKey:(key === "a" ? "1" : "2").repeat(10),
      plan:"pro", tier:"standard", ...identity}, quota:{status:"observed", pools} };
}
const school = () => account("school", [pool("five_hour",12),pool("weekly_all",45)]);
const both = () => account("personal", [pool("five_hour",12),pool("weekly_all",45)]);
const personal = () => account("personal", [pool("five_hour",21),pool("weekly_all",34),
  pool("weekly_scoped",93,{scopeModel:"Fable",windowKey:"limit:weekly_scoped:fable"})]);

// The ledger and response must not share mutable objects. The service uses the verified short handle.
function overview(...rows) {
  return {accountScope:rows.length === 1 ? rows[0].accountKey : "all", accountModels:rows,
    generatedAt:at(), capacityMethod:header.methodVersion, canCalibrateAccount:rows.length === 1,
    quotaSummary:{collectorState:"watching",replayPending:false}};
}
function card(row, time = at()) {
  return {...header, generatedAt:time, recordedThrough:time, account:{...row.identityMap},
    pools:structuredClone(row.quota.pools), basisText:"按各池原生读数列示。"};
}
const resolve = (data, payload, time = now) => resolveForecast(data, payload, time);
const show = (data, payload, time) => renderForecastAccounts(data, resolve(data, payload, time));
const articles = html => [...html.matchAll(/<article class="cf-account">([\s\S]*?)<\/article>/gu)].map(m => m[1]);

function screen(t) {
  let clock = now;
  t.mock.method(Date, "now", () => clock);
  const nodes = new Map();
  function node(id) {
    if (!nodes.has(id)) nodes.set(id, {innerHTML:"", textContent:"", setAttribute(k,v){this[k]=v;}});
    return nodes.get(id);
  }
  const root = {dataset:{}, querySelector:node};
  const requests = [];
  const ui = createClaudeForecast(root, path => new Promise((resolve,reject) => {
    requests.push({path,resolve,reject});
  }), () => true);
  t.after(() => ui.clear("done"));
  const body = node("#claude-forecast-body");
  return {ui, requests, body, status:node("#claude-forecast-status"), state:root.dataset,
    advance(ms) { clock += ms; ui.paint(); },
    async load(data,payload,force = false) {
      const count = requests.length;
      const pending = ui.update(data,force);
      assert.equal(requests.length,count + 1);
      requests[count].resolve(payload);
      await pending;
    }};
}

// Exercise the native account panes as well as the separately loaded forecast component.
const providers = await readFile(new URL("../../src/TokenScope.App/wwwroot/providers.js", import.meta.url), "utf8");
const nativeSource = providers.slice(0, providers.indexOf('document.addEventListener("visibilitychange"'))
  .replace(/^import .+;\r?\n/gm,"");
function nativeView(t) {
  const nodes = new Map(), timers = new Set();
  function node(id) {
    if (!nodes.has(id)) nodes.set(id,{children:[], classList:{toggle(){}}, nextElementSibling:{}});
    return nodes.get(id);
  }
  const draw = runInNewContext(nativeSource + '\nproviderState.provider = "claude"; renderClaudePools', {
    ...t3, ...quota, watchBuild:()=>()=>{}, document:{body:{dataset:{view:"full"}},activeElement:null,querySelector:node},
    Date:class extends Date { static now(){return now;} },
    setTimeout(fn,delay){const timer={fn,delay};timers.add(timer);return timer;},
    clearTimeout(timer){timers.delete(timer);},
  });
  t.after(() => timers.clear());
  return data => {
    draw(data);
    return [...node("#claude-pools").innerHTML.matchAll(/<section class="claude-pool"[\s\S]*?<\/section>/gu)].map(m=>m[0]);
  };
}

test("all accounts match by verified handle in ledger order, with separate shared and Fable pools", t => {
  const a = school(), b = personal(), data = overview(a,b);
  const envelope = {...header, accounts:[card(b),card(a)]};
  const results = resolve(data,envelope);
  assert.deepEqual(results.map(r=>r.doc.account.accountKey),[a.identityMap.accountKey,b.identityMap.accountKey]);
  const html = renderForecastAccounts(data,results);
  const [left,right] = articles(html);
  assert.match(left,/机构[\s\S]*5 小时额度[\s\S]*剩余 88%/u);
  // The week of the school account is no limit of it (the user, 2026-12-16).
  assert.doesNotMatch(left,/个人|Fable|7 天额度|剩余 (79|66|55|7)%/u);
  assert.match(right,/个人[\s\S]*剩余 79%[\s\S]*剩余 66%[\s\S]*Fable 7 天额度[\s\S]*剩余 7%/u);
  assert.doesNotMatch(right,/机构|剩余 (88|55)%/u);
  assert.match(html,/各池分开生效，百分比不可相加/u);
  for (const row of [a,b]) {
    for (const id of [row.accountKey,row.identityMap.accountKey,row.identityMap.orgKey]) assert.ok(!html.includes(id));
  }
  assert.doesNotMatch(html,/0 Token|NaN|undefined|Infinity/u);
  const panes = nativeView(t)({...data,accountScope:b.accountKey});
  assert.equal(panes.length,2);
  assert.match(panes[0],/data-selected="false"[\s\S]*机构[\s\S]*余 88%/u);
  assert.doesNotMatch(panes[0],/Fable|7 天额度|余 (?:7|55)%/u);
  assert.match(panes[1],/data-selected="true"[\s\S]*个人[\s\S]*余 79%[\s\S]*余 66%[\s\S]*Fable 7 天额度[\s\S]*余 7%/u);
});

test("v036, invalid envelopes and foreign handles cannot supply a current reading or model estimate", async t => {
  const a = school(), data = overview(a), h = screen(t);
  const legacy = {...card(a),schemaVersion:2,methodVersion:"claude-joint-c1-v036",models:[{remainingTokens:777777}]};
  for (const invalid of [legacy, {...card(a),schemaVersion:2}, {...card(a),methodVersion:legacy.methodVersion},
    {...card(a),provider:"codex"}, {...card(a),mode:"retrospective"}, {...card(a),recordedThrough:at(-1)},
    card(a,at(1)), card(personal()), null]) {
    const [result] = resolve(data,invalid);
    assert.ok(result.error);
    assert.equal(result.doc,undefined);
    assert.doesNotMatch(show(data,invalid),/cf-pool"|剩余 88%|777777/u);
  }
  assert.ok(resolve({...data,capacityMethod:undefined},card(a))[0].error);
  await h.load(data,legacy);
  assert.equal(h.state.state,"error");
  assert.doesNotMatch(h.body.innerHTML,/777777|剩余 88%/u);
  await h.load(data,card(a));
  assert.equal(h.state.state,"ready");
  assert.match(h.body.innerHTML,/剩余 88%/u);
});

test("duplicate, missing or inconsistent members reject only the affected account", () => {
  const a = school(), b = personal(), data = overview(a,b), good = card(a);
  for (const change of [
    d => d.account.orgKey = a.identityMap.orgKey, d => d.account.plan = "max", d => d.account.tier = "other",
    d => d.account.status = "unlinked", d => d.generatedAt = d.recordedThrough = at(-1),
    d => d.pools.pop(), d => d.pools[1] = d.pools[0], d => d.pools[0].windowKey = "other",
    d => d.pools[0].observedAt = at(-minute + 1), d => d.pools[1].resetsAt = at(123456),
    d => d.pools[2].scopeModel = "Opus", d => d.pools[2].remainingPercent = 66,
    d => d.pools[2].source = "desktop_plan_history",
  ]) {
    const bad = card(b);
    change(bad);
    const result = resolve(data,{...header,accounts:[bad,good]});
    assert.deepEqual(result[0].doc,good);
    assert.ok(result[1].error,String(change));
    assert.equal(result[1].doc,undefined);
  }
  for (const accounts of [[good],[good,card(b),card(b)]]) {
    const [first,second] = resolve(data,{...header,accounts});
    assert.ok(first.doc);
    assert.match(second.error,/唯一额度记录/u);
  }
  b.identityMap.accountKey = a.identityMap.accountKey;
  assert.ok(resolve(data,{...header,accounts:[good]}).every(r=>r.error && !r.doc));
});

test("a positive reading stays visible when another pool is limiting or the clock is slightly ahead", () => {
  for (const change of [{isActive:false}, {observedAt:at(1)}, {observedAt:at(60000)}]) {
    const a = school();
    Object.assign(a.quota.pools[0],change);
    const [result] = resolve(overview(a),card(a));
    assert.ok(result.doc,JSON.stringify(change));
    assert.match(show(overview(a),card(a)),/5 小时额度[\s\S]*剩余 88%[\s\S]*已用 12%/u);
  }
});

test("matching packets cannot validate impossible percentages, clocks or inactive unused balances", () => {
  for (const change of [
    {percent:110,usedPercent:110,remainingPercent:-10}, {percent:-1,usedPercent:-1,remainingPercent:101},
    {usedPercent:null}, {remainingPercent:60}, {fullPercent:99},
    {isActive:false,percent:0,usedPercent:0,remainingPercent:100},
    {observedAt:at(60001)}, {resetsAt:at()}, {resetsAt:"invalid"}, {capacityState:"inactive"},
  ]) {
    const a = school();
    Object.assign(a.quota.pools[0],change);
    const [result] = resolve(overview(a),card(a));
    assert.ok(result.error,JSON.stringify(change));
    assert.equal(result.doc,undefined);
  }
});

test("the key tracks native evidence, not rolling usage or retired model forecasts", () => {
  const a = school(), data = overview(a), old = card(a);
  const other = structuredClone(data);
  Object.assign(other,{generatedAt:at(1),rolling24HoursExact:{totals:{totalTokens:888888}},
    fiveHour:{remainingTokens:11111,minutesToLimit:0.5}});
  other.accountModels[0].models = [{model:"outside",totalTokens:555555}];
  assert.equal(forecastKey(other),forecastKey(data));
  assert.equal(show(other,old),show(data,old));
  other.accountModels[0].quota.pools[0].observedAt = at(-1);
  assert.notEqual(forecastKey(other),forecastKey(data));
  assert.ok(resolve(other,old)[0].error);
});

test("exhausted 0% and idle 100% remain distinct, with no inferred token balance", t => {
  const idle = {state:"no_reset",resetsAt:null};
  const a = account("personal",[pool("five_hour",100),pool("weekly_all",0,idle)]);
  const data = overview(a), html = show(data,card(a));
  assert.match(html,/5 小时额度[\s\S]*<b>剩余 0%<\/b>[\s\S]*已用 100%[\s\S]*7 天额度[\s\S]*<b>剩余 100%<\/b>[\s\S]*已用 0%[\s\S]*重置未报告/u);
  const [pane] = nativeView(t)(data);
  assert.match(pane,/余 0%<\/b> · 已用 100%[\s\S]*余 100%<\/b> · 已用 0%/u);
  assert.doesNotMatch(html+pane,/0 Token|Invalid Date/u);
  for (const patch of [{source:"t3_provider_log"}, {scopeModel:"Fable",limitScope:"weekly_scoped"},
    {usedPercent:1,percent:1,remainingPercent:99}, {isActive:false}]) {
    const b = account("personal",[pool("five_hour",0,{...idle,...patch})]);
    assert.ok(resolve(overview(b),card(b))[0].error);
  }
});

test("missing, pending and inactive pools never become active balances or zero-token usage", t => {
  const draw = nativeView(t);
  const a = account("personal",[]);
  const empty = show(overview(a),card(a));
  assert.match(empty,/缺少同账户与组织的完整计量证据/u);
  assert.doesNotMatch(empty,/cf-pool"|剩余|0 Token/u);
  const missing = pool("weekly_all",0,{state:"missing_percent",capacityState:"missing",percent:null,
    usedPercent:null,remainingPercent:null,fullPercent:null});
  const pending = pool("five_hour",12,{capacityState:"unverified",remainingPercent:null});
  const inactive = pool("weekly_scoped",0,{scopeModel:"Fable",isActive:false,capacityState:"inactive",
    fullPercent:null,remainingPercent:null,capacityDetail:"此池未生效"});
  a.quota.pools = [pending,missing,inactive];
  const data = overview(a), html = show(data,card(a)), [pane] = draw(data);
  assert.match(html,/额度待核对[\s\S]*已用未报告[\s\S]*Fable 7 天额度[\s\S]*此池未生效/u);
  assert.match(pane,/上次余 88%[\s\S]*待核对[\s\S]*已用未报告[\s\S]*Fable 7 天额度[\s\S]*未生效/u);
  assert.doesNotMatch(html+pane,/<b>(?:剩余|余) |0 Token|NaN|undefined/u);
  a.recorded24h = {from:at(-86400000),to:at(),verifiedCreditsTokens:0,keepWarmCalls:0};
  assert.match(show(data,card(a)),/Credits 已核用量：0 Token/u);
  a.recorded24h.from = at(-86400000+1);
  assert.doesNotMatch(show(data,card(a)),/0 Token/u);
});

test("15 minutes ages a single pool, while 60 seconds expires the whole response", t => {
  const a = both();
  a.quota.pools[0].observedAt = at(-15*minute + 1);
  const data = overview(a), doc = card(a), draw = nativeView(t);
  assert.match(show(data,doc),/<b>剩余 88%<\/b>/u);
  assert.match(draw(data)[0],/<b>余 88%<\/b>/u);
  const aged = show(data,doc,now+1);
  assert.match(aged,/上次剩余 88%[\s\S]*读数 · 等新读数[\s\S]*<b>剩余 55%<\/b>/u);
  assert.doesNotMatch(aged,/<b>剩余 88%/u);
  a.quota.pools[0].observedAt = at(-15*minute);
  assert.match(draw(data)[0],/上次余 88%[\s\S]*<b>余 55%/u);
  const fresh = card(a);
  assert.ok(resolve(data,fresh,now+minute-1)[0].doc);
  const [expired] = resolve(data,fresh,now+minute);
  assert.match(expired.error,/快照已过期/u);
  assert.equal(expired.doc,undefined);
  assert.doesNotMatch(show(data,fresh,now+minute),/<b>剩余|上次剩余/u);
});

test("a reset retires only its own pool, with the previous value clearly dated", async t => {
  const a = both();
  a.quota.pools[0].resetsAt = at(5000);
  const data = overview(a), doc = card(a);
  assert.match(show(data,doc,now+4999),/<b>剩余 88%/u);
  const h = screen(t);
  await h.load(data,doc);
  assert.match(h.body.innerHTML,/<b>剩余 88%/u);
  h.advance(5000);
  const html = h.body.innerHTML;
  assert.equal(html,show(data,doc,now+5000));
  assert.match(html,/已重置，等新读数[\s\S]*重置前余 88%[\s\S]*原定重置[\s\S]*<b>剩余 55%/u);
  assert.doesNotMatch(html,/<b>剩余 88%/u);
});

test("A → B → A rejects both late replies, even with identical account handles on the two A requests", async t => {
  const h = screen(t), a = school(), b = personal();
  const first = h.ui.update(overview(a));
  const next = h.ui.update(overview(b));
  const current = school();
  current.quota.pools[0] = pool("five_hour",64,{observedAt:at(-1000)});
  const last = h.ui.update(overview(current));
  assert.deepEqual(h.requests.map(r=>r.path),[a,b,a].map(r=>"/api/v1/analytics/quota-forecast?provider=claude&account="+r.accountKey));
  h.requests[2].resolve(card(current));
  await last;
  assert.equal(h.state.state,"ready");
  assert.match(h.body.innerHTML,/机构[\s\S]*剩余 36%/u);
  const expected = h.body.innerHTML;
  h.requests[1].resolve(card(b));
  h.requests[0].resolve(card(a));
  await Promise.all([first,next]);
  assert.equal(h.body.innerHTML,expected);
  assert.doesNotMatch(h.body.innerHTML,/个人|Fable|88%/u);
  h.ui.clear("换号");
  await h.ui.update({...overview(a),accountScope:"unassigned"});
  assert.equal(h.requests.length,3);
  assert.equal(h.state.state,"identity");
  assert.doesNotMatch(h.body.innerHTML,/剩余|机构/u);
});

for (const [key,value] of [["orgKey","3333333333"],["plan","max"],["tier","premium"]]) {
  test("changing " + key + " clears both native and forecast memory before the next reply", async t => {
    const h = screen(t), draw = nativeView(t), a = personal();
    a.recorded24h = {from:at(-86400000),to:at(),verifiedCreditsTokens:12345,keepWarmCalls:1};
    const old = overview(a);
    await h.load(old,card(a));
    assert.match(h.body.innerHTML,/Fable 7 天额度[\s\S]*剩余 7%[\s\S]*12,345 Token/u);
    assert.match(draw(old)[0],/Fable 7 天额度[\s\S]*余 7%/u);
    const changed = account("personal",[pool("five_hour",70)],{[key]:value});
    const data = overview(changed);
    assert.notEqual(forecastKey(data),forecastKey(old));
    assert.match(resolve(data,card(a))[0].error,/账户、组织或套餐/u);
    const [pane] = draw(data);
    assert.match(pane,/余 30%/u);
    assert.doesNotMatch(pane,/Fable|余 (79|66|7)%/u);
    const pending = h.ui.update(data);
    assert.equal(h.body["aria-busy"],"true");
    assert.doesNotMatch(h.body.innerHTML,/Fable|剩余|12,345 Token/u);
    h.requests[1].resolve(card(changed));
    await pending;
    assert.equal(h.state.state,"ready");
    assert.match(h.body.innerHTML,/剩余 30%/u);
    assert.doesNotMatch(h.body.innerHTML,/Fable|剩余 (79|66|7)%|12,345 Token/u);
  });
}

test("an in-flight response cannot restore the previous organization on the same native handle", async t => {
  const h = screen(t), a = personal();
  await h.load(overview(a),card(a));
  const old = h.ui.update(overview(a),true);
  const b = account("personal",[pool("weekly_all",60)],{orgKey:"3333333333"});
  await h.ui.update(overview(b));
  assert.doesNotMatch(h.body.innerHTML,/Fable|剩余 79%/u);
  h.requests[1].resolve(card(a));
  await old;
  assert.equal(h.state.state,"error");
  assert.doesNotMatch(h.body.innerHTML,/Fable|剩余|0 Token/u);
  await h.load(overview(b),card(b));
  assert.match(h.body.innerHTML,/剩余 40%/u);
});

test("a missing shared pool stays historical, a delisted Fable pool leaves after its reset", async t => {
  const h = screen(t), a = personal();
  a.quota.pools[2].resetsAt = at(5000);
  await h.load(overview(a),card(a));
  const b = account("personal",[pool("weekly_all",51)]);
  await h.load(overview(b),card(b));
  assert.match(h.body.innerHTML,/剩余 49%[\s\S]*上次剩余 79%[\s\S]*Fable 7 天额度[\s\S]*上次剩余 7%/u);
  assert.equal(h.state.stale,"true");
  h.advance(5000);
  assert.match(h.body.innerHTML,/Fable 7 天额度[\s\S]*重置前余 7%/u);
  await h.load(overview(b),card(b,at(5000)),true);
  assert.match(h.body.innerHTML,/<b>剩余 49%[\s\S]*上次剩余 79%/u);
  assert.doesNotMatch(h.body.innerHTML,/Fable|余 7%/u);
});

test("a timeout keeps the original reading, disconnect ages it, successful retry clears the warning", async t => {
  const a = school(), data = overview(a), h = screen(t);
  await h.load(data,card(a));
  await h.ui.update(data);
  assert.equal(h.requests.length,1);
  const timeout = h.ui.update(data,true);
  h.requests[1].reject(Object.assign(new Error("timeout"),{name:"AbortError"}));
  await timeout;
  assert.equal(h.state.state,"error");
  assert.match(h.status.textContent,/额度读取超时[\s\S]*上次核实于/u);
  assert.match(h.body.innerHTML,/剩余 88%/u);
  const disconnected = h.ui.update(data);
  h.requests[2].reject(Object.assign(new Error("gone"),{status:401}));
  await disconnected;
  assert.equal(h.state.stale,"true");
  assert.match(h.body.innerHTML,/上次剩余 88%[\s\S]*连接中断/u);
  assert.doesNotMatch(h.body.innerHTML,/<b>剩余 /u);
  await h.load(data,card(a));
  assert.equal(h.state.state,"ready");
  assert.equal(h.state.stale,undefined);
  assert.match(h.body.innerHTML,/<b>剩余 88%/u);
  assert.doesNotMatch(h.status.textContent,/超时|连接中断|失败/u);
});

test("neither table under the Claude page lists a limit that the user has struck off", t => {
  const never = ["weekly_cowork","weekly_oauth_apps"], all = [pool("five_hour",12),pool("weekly_all",0),pool("weekly_scoped",0),...never.map(scope => pool(scope,0))];
  const a = account("school",structuredClone(all)), b = account("personal",structuredClone(all)), data = overview(a,b);
  const [left,right] = articles(renderForecastAccounts(data,resolve(data,{...header,accounts:[card(a),card(b)]})));
  const [school,own] = nativeView(t)({...data,accountScope:b.accountKey});
  for (const html of [left,school]) {
    assert.match(html,/5 小时额度/u);
    assert.doesNotMatch(html,/7 天额度|(?:剩余|余) 100%/u);
  }
  for (const html of [right,own]) {
    assert.match(html,/7 天额度/u);
    assert.doesNotMatch(html,/Cowork|应用/u);
  }
});
