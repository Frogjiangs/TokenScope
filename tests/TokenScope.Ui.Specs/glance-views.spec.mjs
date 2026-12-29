
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { createAnthropicView, createClaudeForecast } from "../../src/TokenScope.App/wwwroot/claude-forecast.js";
import { createGoogleView, createSupplierPlot, createT3Dashboard, windowLabel } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";

const tests = [];
const test = (name, fn) => tests.push([name,fn]);
const at = Date.parse("2026-12-13T20:00:00Z");
const stamp = seconds => new Date(at + seconds * 1000).toISOString();
const scheme = "/api/v1/claude/scheme-b";
const observations = "/api/v1/t3/antigravity/observations";
const overview = "/api/v1/overview/snapshot?view=google&scope=all&tz=UTC";

class Element {
  constructor(doc) { this.ownerDocument = doc; }
  dataset = {};
  nodes = new Map();
  classList = {add(){},remove(){},toggle(){}};
  style = {setProperty(){}};
  selectedOptions = [];
  listeners = {};
  attributes = {};
  innerHTML = "";
  textContent = "";
  querySelector(key) {
    if (key === "svg" || key === ".glance-guide") return null;
    if (!this.nodes.has(key)) this.nodes.set(key,new Element(this.ownerDocument));
    return this.nodes.get(key);
  }
  contains(node) { return node != null && [...this.nodes.values()].includes(node); }
  setAttribute(key,value) { this.attributes[key] = value; }
  removeAttribute(key) { delete this.attributes[key]; }
  querySelectorAll() { return []; }
  replaceChildren(...nodes) { this.selectedOptions = nodes; }
  addEventListener(type, fn) { this.listeners[type] = fn; }
  removeEventListener(type, fn) { if (this.listeners[type] === fn) delete this.listeners[type]; }
  focus() { this.ownerDocument.activeElement = this; }
  emit(type,event) { this.listeners[type]?.(event); }
}

function harness(factory) {
  let now = at, seq = 1;
  const payloads = new Map();
  const requests = [];
  const storage = new Map();
  const root = new Element({activeElement:null,defaultView:{sessionStorage:{
    getItem:key => storage.get(key) ?? null,
    setItem:(key,value) => storage.set(key,value),
  }}});
  const shell = {ring:({remainingPercent,state}) => `<i data-ring="${state}:${remainingPercent}"></i>`};
  const store = createSupplierStore({navigationId:"offline",now:()=>now,fetchJson(path) {
    requests.push(path);
    const result = payloads.get(path.split("?")[0]);
    if (result instanceof Error) throw result;
    return structuredClone(result);
  }});
  const view = factory(root,{store,shell,now:()=>now,format:{localZone:() => "UTC",windowLabel}});
  const header = (validUntil = null) => ({schemaVersion:1,bootId:"offline",scopeEpoch:1,snapshotSeq:seq++,
    inputRevisions:{codex:0,claude:0,t3:0,ag:0,backfill:0},asOf:stamp(0),validUntil,
    coverage:"complete",refreshState:"ready",refreshPending:false,reasons:[]});
  async function deliver(route, body, expiry = null) {
    payloads.set(route.split("?")[0],{...header(expiry),...body});
    const outcome = await store.request(route);
    assert.equal(outcome.status,"accepted",JSON.stringify(outcome));
    view.render("test");
  }
  const slot = key => root.querySelector("#" + key);
  const body = key => slot(key).querySelector(".glance-body").innerHTML;
  function choose(slot) { root.querySelector("#an-r1a").querySelector(".glance-body").emit("click",
    {target:{closest:() => ({dataset:{slotAccount:slot}})}}); }
  function read(key, button) {
    slot(key).querySelector(".glance-plot").emit("keydown",{key:button,preventDefault(){}});
    const band = slot(key).querySelector(".plot-readout");
    return band.hidden ? slot(key).querySelector(".glance-caption").textContent : band.textContent;
  }
  return {store,view,deliver,requests,payloads,choose,read,root,slot,body,clock:seconds=>now=at+seconds*1000,
    close(){view.dispose();store.dispose();}};
}

function account(slot, exact48h, percentage, {partial=false,missing=false,badMin=false} = {}) {
  const pool = {poolKey:slot+"-short",scope:"five_hour",model:null,state:"active",source:"claude_config_cache",
    observedAt:stamp(-20),resetAt:stamp(900),fullPercent:100,usedPercent:100-percentage,
    remainingPercent:percentage,fullTokens:null,remainingTokens:null,
    conversionReasons:["unproven_transition","missing_subscription_weights"]};
  const week = {...pool,poolKey:slot+"-week",scope:"weekly_all",resetAt:stamp(600),
    usedPercent:100-percentage,remainingPercent:percentage};
  return {
    slot,scopeKey:missing ? null : "scope-"+slot,
    state:missing ? "missing" : partial ? "partial" : "ready",
    reasons:missing ? ["missing_account"] : partial ? ["collector_lag"] : [],
    pools:missing ? [] : badMin ? [pool] : [pool,week],
    bottlenecks:missing ? [] : [{family:"opus",applicablePoolKeys:[pool.poolKey,week.poolKey],
      limitingPoolKeys:badMin ? [] : [pool.poolKey,week.poolKey], remainingPercent:badMin ? null : percentage,
      gap:badMin ? "pool_unavailable" : null}],
    history:missing ? [] : [
      {poolKey:pool.poolKey,scope:pool.scope,source:pool.source,observedAt:stamp(-900),
        resetAt:stamp(-400),usedPercent:pool.usedPercent,state:"observed"},
      {poolKey:pool.poolKey,scope:pool.scope,source:pool.source,observedAt:stamp(-400),
        resetAt:pool.resetAt,usedPercent:null,state:"conflict"},
      {poolKey:pool.poolKey,scope:pool.scope,source:pool.source,observedAt:stamp(-2),
        resetAt:pool.resetAt,usedPercent:pool.usedPercent,state:"observed"}],
    historyTruncated:partial,
    flow:missing ? [] : [{from:stamp(-180),to:stamp(-120),exact:exact48h,gap:null},
      {from:stamp(-120),to:stamp(-60),exact:null,gap:"no_coverage"},
      {from:stamp(-60),to:stamp(0),exact:0,gap:null}],
    models48h:missing ? [] : [{model:slot+"-model",exact:exact48h,subagent:123,components:{},reasons:[]}],
    exact48h:missing ? null : exact48h,
  };
}

const schemeBody = (school,personal) => ({stage:"A",accounts:[school,personal],unassigned48h:12,otherAssigned48h:5});
const school = account("school",222222,81);
const personal = account("personal",233333,24,{partial:true});

test("Scheme B paints two native cards and only the selected account's three lower slots",async () => {
  const h = harness(createAnthropicView);
  try {
    h.view.render("cold");
    assert.match(h.body("an-r1b"),/正在读取/);
    for (const key of ["an-r2a","an-r2b"])
      assert.equal(h.slot(key).querySelector(".glance-plot").textContent,"正在读取…");
    await h.deliver(scheme,schemeBody(school,personal),stamp(600));
    const cards = h.body("an-r1a");
    assert.match(cards,/data-slot-account="school" aria-pressed="true"[\s\S]+data-slot-account="personal" aria-pressed="false"/);
    assert.match(cards,/data-ring="live:81"/);
    assert.match(cards,/data-ring="live:24"/);
    assert.match(cards,/Opus 5\.6 81% · 限制池 A、B · A · 5 小时额度 · 重置 .*B · 7 天额度 · 重置/);
    assert.equal(cards.match(/未换算 · 阶段 A/g)?.length,1);
    assert.match(cards,/缺订阅扣量权重；同池闭合跳变未证实/);
    assert.doesNotMatch(cards,/· Min|未分 TTL/);
    assert.match(h.body("an-r1b").replace(/<[^>]+>/g,""),/48h 已核用量 222,222 Token/);
    assert.doesNotMatch(h.body("an-r1b"),/233,333|personal-model/);
    assert.match(h.read("an-r2a","Home"),/余 81\.0%/);
    assert.match(h.read("an-r2b","Home"),/222,222 Token/);
    h.choose("personal");
    assert.match(h.body("an-r1b"),/233,333/);
    assert.match(h.body("an-r1b"),/采集未追平/);
    assert.doesNotMatch(h.body("an-r1b"),/222,222|school-model/);
    assert.match(h.read("an-r2a","Home"),/余 24\.0%/);
    assert.match(h.read("an-r2b","Home"),/233,333 Token/);
    assert.match(h.read("an-r2b","ArrowRight"),/未获完整记录/);
    assert.match(h.read("an-r2b","End"),/0 Token/);
    assert.equal(h.requests.length,1, "Switching accounts never fetches a different-time response");
    assert.equal(h.store.selection("anthropic.slot"),1);
    await h.deliver(scheme,schemeBody(school,account("personal",0,0,{missing:true})),stamp(600));
    for (const key of ["an-r1b","an-r2a","an-r2b"]) assert.doesNotMatch(
      h.slot(key).dataset.renderKey,/school/);
    assert.match(h.body("an-r1b"),/未找到该账户/);
    assert.doesNotMatch(h.body("an-r1b"),/233,333|222,222/);
    assert.match(h.read("an-r2b","Home"),/未找到该账户/);
    h.choose("school");
    assert.match(h.body("an-r1b"),/222,222/);
  } finally {h.close();}
});

test("Stage A shows no invented Token scale and a null Min if even one required pool is unavailable",async () => {
  const h = harness(createAnthropicView);
  try {
    const broken = account("school",0,96,{badMin:true});
    broken.pools[0].fullTokens = 987654321;
    broken.pools[0].remainingTokens = 987654320;
    await h.deliver(scheme,schemeBody(broken,personal),stamp(600));
    const cards = h.body("an-r1a"), selected = cards.split('data-slot-account="personal"')[0];
    assert.match(selected,/data-ring="live:96"/);
    assert.match(selected,/data-ring="gap:null"[\s\S]*Opus 5\.6[\s\S]*必要池缺失/);
    assert.doesNotMatch(cards,/98765432/);
    assert.match(h.body("an-r1b"),/aria-label="0 Token">0/);
    assert.match(h.body("an-r1b"),/分账户未提供日历周期/);
    h.clock(600);
    h.view.render("expiry");
    assert.doesNotMatch(h.body("an-r1a"),/data-ring="live/);
    assert.match(h.body("an-r1a"),/当前余量已撤 · 读数已过有效期[\s\S]*当时余 96\.0%/);
    assert.match(h.body("an-r1b"),/aria-label="0 Token">0/);
  } finally {h.close();}
});

const agPoint = (seconds,remainingPercent,resetAt = stamp(900),state="observed") => ({
  checkedAt:stamp(seconds),resetAt,usedPercent:remainingPercent === null ? null : 100-remainingPercent,remainingPercent,state,
});
const agPool = (poolKey,windowSeconds,remaining) => ({
  poolKey,poolName:"Gemini 不用作窗口时长",groupName:"实际原生组",windowSeconds,
  mappingSource:"t3_cache_group_label",current:agPoint(-30,remaining),fullTokens:null,remainingTokens:null,
  reasons:["no_scale","no_proven_binding"],history:[agPoint(-900,45),agPoint(-600,null,null,"conflict"),agPoint(-35,remaining)],
  transitions:[{from:stamp(-900),to:stamp(-600),kind:"gap",deltaPoints:null},
    {from:stamp(-600),to:stamp(-35),kind:"reset_changed",deltaPoints:null}],
});
const observationBody = {instances:[{instanceKey:"opaque-id",state:"ready",reasons:[],
  pools:[agPool("five",18000,45),agPool("week",604800,0),agPool("unknown",null,88)]}]};
const bucket = (from,to,exact,gap=null) => ({from:stamp(from),to:stamp(to),exact,openaiEstimatedDelta:null,gap});
function googlePanel(seconds,buckets) {
  return {tz:"UTC",scope:"all",view:"google",recordedThroughBySource:{codex:null,claude:null,t3:null,ag:null},
    panel:{balances:[],models48h:[],reasons:[],quotaHistory:[],
      usage:[["today",0,"complete"],["yesterday",null,"partial"],["7d",null,"unavailable"]].map(([period,exact,coverage]) =>
        ({period,from:stamp(period === "today" ? -72000 : -158400),to:stamp(period === "yesterday" ? -72000 : 0),
          exact,coverage,parts:[],reasons:[],openaiEstimatedDelta:null})),
      tokenFlow:[{provider:"google",bucketSeconds:seconds,buckets,reasons:[]}]},
  };
}

test("Google reads W3 windowSeconds directly, preserves observations on refresh and withdraws current at expiry",async () => {
  const h = harness(createGoogleView);
  try {
    await h.deliver(observations,observationBody,stamp(900));
    const windows = h.body("gg-r1a");
    assert.match(windows,/实际原生组[\s\S]*5 小时[\s\S]*7 天[\s\S]*未给时长/);
    assert.match(windows,/data-ring="live:0"/);
    assert.doesNotMatch(windows,/opaque-id|Gemini 不用作窗口/);
    assert.match(h.read("gg-r2a","Home"),/余 45\.0%/);
    let reading = h.read("gg-r2a","ArrowRight");
    for (let i=0;i<4 && !reading.includes("冲突");i++) reading = h.read("gg-r2a","ArrowRight");
    assert.match(reading,/同刻读数冲突.*观测中断/);
    assert.match(h.read("gg-r2a","End"),/重置时刻变更/);
    h.payloads.set(observations,Object.assign(new Error("offline"),{status:503}));
    await h.store.request(observations);
    h.view.render("failed");
    assert.match(h.body("gg-r1a"),/data-ring="live:45"/);
    h.clock(900);
    h.view.render("expired");
    assert.doesNotMatch(h.body("gg-r1a"),/data-ring="live/);
    assert.match(h.body("gg-r1a"),/当前余量已撤[\s\S]*当时余 45\.0%/);
    assert.match(h.read("gg-r2a","Home"),/余 45\.0%/);
  } finally {h.close();}
});

test("Google draws hour segments only at 3600 seconds, minute lines at 60 and reports unknowns and exact zeros",async () => {
  const h = harness(createGoogleView);
  try {
    await h.deliver(overview,googlePanel(3600,[bucket(-3600,0,321123)]));
    const plot = h.slot("gg-r2b").querySelector(".glance-plot");
    assert.match(plot.innerHTML,/data-plot-mode="hours"[\s\S]*d="M[^"]*H/);
    assert.match(h.slot("gg-r2b").querySelector(".chart-legend").textContent,/粒度 60 分钟/);
    assert.match(h.read("gg-r2b","Home"),/321,123 Token/);
    assert.match(h.body("gg-r1b"),/今日[\s\S]*aria-label="0 Token">0[\s\S]*昨日[\s\S]*未记录[\s\S]*近 7 天[\s\S]*来源不可用/);
    await h.deliver(overview,googlePanel(60,[bucket(-120,-60,null,"no_coverage"),bucket(-60,0,0)]));
    assert.match(plot.innerHTML,/data-plot-mode="line"/);
    assert.match(h.read("gg-r2b","Home"),/未获完整记录/);
    assert.match(h.read("gg-r2b","End"),/0 Token/);
    await h.deliver(overview,googlePanel(300,[bucket(-300,0,291)]));
    assert.match(plot.innerHTML,/data-plot-mode="unplotted"/);
    assert.match(h.read("gg-r2b","Home"),/291 Token/);
  } finally {h.close();}
});

test("Unauthenticated Google response withdraws the live ring but leaves usage and timestamped history",async () => {
  const h = harness(createGoogleView);
  try {
    await h.deliver(overview,googlePanel(60,[bucket(-60,0,42)]));
    await h.deliver(observations,observationBody,stamp(900));
    const previousUsage = h.body("gg-r1b");
    h.payloads.set(observations,Object.assign(new Error("denied"),{status:401}));
    await h.store.request(observations);
    h.view.render("disconnected");
    assert.match(h.body("gg-r1a"),/data-ring="withdrawn:null"[\s\S]*本机服务未响应或鉴权失败/);
    assert.equal(h.body("gg-r1b"),previousUsage);
    assert.match(h.read("gg-r2b","End"),/42 Token/);
    assert.match(h.read("gg-r2a","Home"),/余 45\.0%/);
  } finally {h.close();}
});


test("Native meter references survive reordering; the footer lists only real limiting reasons and overflow stays outside buttons",async () => {
  const h = harness(createAnthropicView);
  try {
    const a = structuredClone(school);
    const [short,week] = a.pools;
    short.conversionReasons = ["unsplit_write"];
    week.conversionReasons = ["missing_subscription_weights"];
    a.bottlenecks[0].limitingPoolKeys = [short.poolKey];
    a.pools = [{...week,poolKey:"other",scope:"weekly_cowork"},week,
      {...week,poolKey:"opus",scope:"weekly_opus"},short];
    await h.deliver(scheme,schemeBody(a,personal),stamp(600));
    const cards = h.body("an-r1a"), left = cards.split("</button>")[0];
    assert.match(left,/A · 5 小时额度.*\n[\s\S]*B · 7 天额度[\s\S]*C · Opus 7 天额度/);
    assert.match(left,/未换算 · 阶段 A · 存在未分 TTL 的缓存写入/);
    assert.doesNotMatch(left,/缺订阅扣量权重|Cowork|<a /);
    assert.match(cards,/<\/button><\/div>\s*<a href="#claude-pools">另有 1 个池/);
  } finally {h.close();}
});

test("Without W2 remainingPercent the meter reports raw usage, never a reconstructed balance",async () => {
  const h = harness(createAnthropicView);
  try {
    const a = account("school",null,96,{badMin:true});
    Object.assign(a.pools[0],{remainingPercent:null,state:"reset_pending"});
    a.models48h[0].exact = null;
    await h.deliver(scheme,schemeBody(a,personal),stamp(600));
    const left = h.body("an-r1a").split("</button>")[0].replace(/<[^>]+>/g,"");
    assert.match(left,/已过重置时刻[\s\S]*原报已用 4\.0%/);
    assert.doesNotMatch(left,/当时余|96%|96\.0%/);
    assert.doesNotMatch(h.body("an-r1b").replace(/<[^>]+>/g,""),/未记录 Token/);
  } finally {h.close();}
});

test("W4 history wins over W3; only exact same-generation pool metadata can name its lines",async () => {
  const h = harness(createGoogleView);
  try {
    const packet = googlePanel(60,[]);
    packet.panel.quotaHistory = [{provider:"google",scopeKey:"opaque-id",poolKey:"five",reasons:[],
      points:[{at:stamp(-100),usedPercent:27,resetAt:stamp(900),gap:null}]}];
    await h.deliver(overview,packet);
    assert.match(h.read("gg-r2a","Home"),/尚未与观测包对齐.*余 73\.0%/);
    await h.deliver(observations,observationBody,stamp(600));
    assert.match(h.read("gg-r2a","Home"),/实际原生组 · 5 小时.*余 73\.0%/);
    assert.match(decodeURIComponent(h.slot("gg-r2a").dataset.renderKey),/overview\/snapshot/);
    const query = h.store.query;
    h.store.query = args => query(args).map(entry => entry.key.route === observations ?
      {...entry,fence:{...entry.fence,scopeEpoch:2}} : entry);
    h.view.render("epoch");
    assert.match(h.read("gg-r2a","Home"),/尚未与观测包对齐.*余 73\.0%/);
    h.store.query = query;
    const wrongInstance = structuredClone(observationBody);
    wrongInstance.instances[0].instanceKey = "different";
    await h.deliver(observations,wrongInstance,stamp(600));
    assert.match(h.read("gg-r2a","Home"),/尚未与观测包对齐.*余 73\.0%/);
    assert.doesNotMatch(h.read("gg-r2a","Home"),/Antigravity 池|实际原生组/);
  } finally {h.close();}
});

test("Offline day rollover rejects yesterday's cached today key without discarding rolling usage",async () => {
  const h = harness(createGoogleView);
  try {
    const packet = googlePanel(60,[]);
    packet.panel.usage[0].exact = 5678;
    packet.panel.usage[2].exact = 7890;
    packet.panel.usage[2].coverage = "complete";
    await h.deliver(overview,packet);
    assert.match(h.body("gg-r1b"),/今日[\s\S]*5,678/);
    h.clock(14400);
    h.view.render("midnight");
    assert.doesNotMatch(h.body("gg-r1b"),/5,678/);
    assert.match(h.body("gg-r1b"),/今日[\s\S]*未读取[\s\S]*近 7 天[\s\S]*7,890/);
  } finally {h.close();}
});

test("Persisted readings are marked until replaced by live entries",async () => {
  const h = harness(createAnthropicView);
  try {
    await h.deliver(scheme,schemeBody(school,personal),stamp(600));
    const live = h.store.query;
    h.store.query = args => live(args).map(entry => ({...entry,provenance:"persisted"}));
    h.store.fence = () => null;
    h.view.render("restore");
    assert.match(h.body("an-r1a"),/上次打开 \d\d:\d\d 的快照 · 正在刷新/);
    h.store.query = live;
    h.view.render("live");
    assert.doesNotMatch(h.body("an-r1a"),/上次打开/);
  } finally {h.close();}
});

test("Legacy Claude keeps verified same-scope data through failures and a lost connection, and withdraws it on identity change",async () => {
  const root = new Element({});
  const now = Date.now();
  const stampAt = seconds => new Date(now+seconds*1000).toISOString();
  const identity = {status:"verified",accountKey:"a".repeat(10),orgKey:"c".repeat(10),plan:"standard",tier:"standard"};
  const pool = {windowKey:"five-hour",limitScope:"five_hour",source:"claude_config_cache",
    observedAt:stampAt(-10),resetsAt:stampAt(900),isActive:true,percent:30,usedPercent:30,fullPercent:100,
    remainingPercent:70,capacityState:"active"};
  const response = {provider:"claude",schemaVersion:3,methodVersion:"claude.capacity.v1",mode:"as_of",
    generatedAt:stampAt(0),recordedThrough:stampAt(0),account:identity,pools:[pool]};
  const row = {label:"账户甲",accountKey:"a".repeat(64),identityMap:identity,quota:{pools:[pool]}};
  const overview = {accountScope:row.accountKey,accountModels:[row],capacityMethod:"claude.capacity.v1"};
  let reply = response;
  const controller = createClaudeForecast(root, async () => {
    if (reply instanceof Error) throw reply;
    return reply;
  }, () => true);
  const body = root.querySelector("#claude-forecast-body");
  try {
    await controller.update(overview);
    assert.match(body.innerHTML,/剩余 70%/);
    reply = new Error("offline");
    await controller.update(overview,true);
    assert.equal(root.dataset.state,"error");
    assert.match(body.innerHTML,/剩余 70%/);
    reply = Object.assign(new Error("denied"),{status:401});
    await controller.update(overview,true);
    assert.match(body.innerHTML,/上次剩余 70%[\s\S]*Claude 快照 · \d[^<]* 读数 · 连接中断/);
    const next = controller.update({...overview,accountScope:"unassigned"});
    assert.equal(body.innerHTML,'<p class="cf-note cf-skeleton">请选择已确认的账户查看额度。</p>');
    await next;
  } finally {
    controller.clear("选择账户");
  }
});


test("Plot uses measured CSS pixels, sparse dots, scaled hit-testing and one observer per mount",() => {
  const slot = new Element({activeElement:null});
  slot.id = "an-r2b";
  const plot = slot.querySelector(".glance-plot");
  const caption = slot.querySelector(".glance-caption");
  const band = slot.querySelector(".plot-readout");
  const rect = {width:0,height:0};
  plot.getBoundingClientRect = () => rect;
  let observer, connected = 0;
  const prior = globalThis.ResizeObserver;
  globalThis.ResizeObserver = class {
    constructor(fn) { observer = () => fn([{contentRect:rect}]); }
    observe(node) { assert.equal(node,plot); connected++; }
    disconnect() { connected--; }
  };
  const points = [0,1,2].map(at => ({at,series:"m",value:at * 111111,reading:String(at)}));
  const input = {series:[{points}],start:0,end:2,summary:"summary"};
  let chart;
  try {
    chart = createSupplierPlot(slot,{slotBox:()=>({width:350,height:180})});
    chart.draw(input);
    assert.match(plot.innerHTML,/viewBox="0 0 350 180" preserveAspectRatio="xMidYMid meet"/);
    assert.match(plot.innerHTML,/x="52".*22\.2 万/);
    assert.match(plot.innerHTML,/clipPath id="plot-clip-an-r2b"/);
    assert.equal(plot.innerHTML.match(/r="2.2"/g)?.length,3);
    Object.assign(rect,{width:760.3,height:170.2});
    observer();
    assert.match(plot.innerHTML,/viewBox="0 0 760 170"/);
    const query = plot.querySelector.bind(plot);
    plot.querySelector = key => key === "svg" ? {getBoundingClientRect:()=>({left:50,width:380})} : query(key);
    plot.emit("click",{clientX:252});
    assert.equal(band.textContent,"1");
    rect.width = 280; observer();
    assert.equal(band.textContent,"1");
    assert.match(plot.innerHTML,/viewBox="0 0 280 170"/);
    plot.emit("keydown",{key:"Escape"});
    plot.emit("click",{clientX:50 + (60 + 0.29 * 208) * 380 / 280});
    assert.equal(band.textContent,"1");
    const dense = Array.from({length:2000},(_,at) => ({at,value:at === 1 ? null : at,cut:at === 1999}));
    chart.draw({...input,series:[{points:dense}],end:1999});
    assert.equal(plot.innerHTML.match(/<circle /g)?.length,2);
    assert.equal(connected,1);
    chart.destroy();
    assert.equal(connected,0);
    assert.equal(caption.hidden,false);
    chart = createSupplierPlot(slot);
    chart.draw(input);
    assert.equal(connected,1);
    assert.equal(slot.querySelector(".glance-caption"),caption);
  } finally {
    chart?.destroy();
    if (prior) globalThis.ResizeObserver = prior; else delete globalThis.ResizeObserver;
  }
});

test("T3 switches restore the matching snapshot synchronously, keep the last range or occupy loading slots before a failed fetch",async () => {
  const root = new Element({});
  const ranges = ["7d","48h","24h"].map(t3Range => Object.assign(new Element({}),{dataset:{t3Range}}));
  root.querySelectorAll = key => key === "[data-t3-range]" ? ranges : [];
  const pressed = () => ranges.filter(b => b.attributes["aria-pressed"] === "true").map(b => b.dataset.t3Range);
  const node = id => root.querySelector("#t3-" + id);
  const pending = [];
  const api = path => path.endsWith("/limits") ? Promise.resolve({source:"t3-provider-cache",state:"not_found"}) :
    new Promise((resolve,reject) => pending.push({resolve,reject}));
  const deliver = async (supplier,range,totalTokens) => {
    pending.shift().resolve({supplier,range,state:"ready",generatedAt:stamp(0),totals:{totalTokens,turns:0},
      timeline:[],models:[],coverage:{sourceStatus:"complete"},sources:[]});
    await Promise.resolve();
    assert.equal(root.dataset.state,"ready");
  };
  const select = t3Range => root.querySelector(".t3-ranges").emit("click",{target:{closest:()=>({dataset:{t3Range}})}});
  const prior = {document:globalThis.document,Option:globalThis.Option,ResizeObserver:globalThis.ResizeObserver};
  globalThis.document = root;
  globalThis.Option = class { constructor(text,value) { this.textContent = text; this.value = value; } };
  globalThis.ResizeObserver = class { observe(){} };
  let dashboard;
  try {
    dashboard = createT3Dashboard(root,api);
    dashboard.setActive(true,"google");
    assert.deepEqual(pressed(),["48h"]);
    assert.equal(root.dataset.state,"loading");
    await deliver("google","48h",321);
    dashboard.setActive(true,"other");
    assert.deepEqual(pressed(),["7d"]);
    assert.equal(node("total").textContent,"正在读取 近 7 天…");
    await deliver("other","7d",987);
    dashboard.setActive(true,"google");
    assert.equal(node("total").textContent,"321");
    assert.deepEqual(pressed(),["48h"]);
    select("24h");
    assert.equal(root.dataset.state,"ready");
    assert.deepEqual(pressed(),["24h"]);
    assert.equal(node("total").textContent,"321");
    assert.match(node("interval").textContent,/^正在更新 · 显示上一范围 · /);
    pending.pop().reject({status:503});
    await Promise.resolve();
    assert.equal(root.dataset.state,"failed");
    assert.equal(node("total").textContent,"321");
    assert.match(node("interval").textContent,/^刷新失败 · 显示上一范围 · /);
    assert.match(node("notice").textContent,/503.*仍显示近 48 小时 · 上次成功/);
    pending.shift().resolve({supplier:"google",range:"48h",state:"ready",totals:{totalTokens:76543}});
    await Promise.resolve();
    assert.equal(node("total").textContent,"321");
    select("48h");
    assert.equal(node("total").textContent,"321");
    assert.deepEqual(pressed(),["48h"]);
  } finally {
    dashboard?.setActive(false);
    for (const [key,value] of Object.entries(prior)) {
      if (value === undefined) delete globalThis[key]; else globalThis[key] = value;
    }
  }
});

test("Switch path and compact renderers do not clear the screen, guess a pool, or compute absolute quota",async () => {
  const root = new URL("../../src/TokenScope.App/wwwroot/",import.meta.url);
  const t3 = await readFile(new URL("t3-dashboard.js",root),"utf8");
  const claude = await readFile(new URL("claude-forecast.js",root),"utf8");
  const switcher = t3.slice(t3.indexOf("function setActive("),t3.indexOf('root.querySelector(".t3-ranges")'));
  assert.doesNotMatch(switcher,/resetUsage\(|replaceChildren\(\)|innerHTML\s*=\s*["']["']/);
  assert.doesNotMatch(t3.slice(t3.indexOf("function googleWindows(")),/windowDurationMins|instanceId|auth\s*\.\s*label/);
  assert.doesNotMatch(claude.slice(claude.indexOf("function nativePool(")),/remainingTokens|fullTokens|equivalentUsd|Math\.min/);
});

let failed = 0;
for (const [name,fn] of tests) {
  try { await fn(); console.log("PASS " + name); }
  catch (error) { failed++; console.error("FAIL " + name + "\n" + error.stack); }
}
console.log(`RESULT total=${tests.length} passed=${tests.length-failed} failed=${failed}`);
process.exitCode = failed ? 1 : 0;
