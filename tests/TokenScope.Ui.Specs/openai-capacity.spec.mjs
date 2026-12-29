import { pageFigures } from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { runInNewContext } from "node:vm";
import * as capacity from "../../src/TokenScope.App/wwwroot/openai-capacity.js";
import * as t3 from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import * as quota from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import { ACCOUNT_LABELS } from "../../src/TokenScope.App/wwwroot/glance-shell.js";

const shared = { ...t3, ...quota, ACCOUNT_LABELS };

const file = await readFile(new URL("../../src/TokenScope.App/wwwroot/providers.js", import.meta.url), "utf8");
const source = file.slice(0, file.indexOf("// ------------------------------------------------------------ Claude Code"))
  .replace(/^import .+;\r?\n/gm, "");
const now = Date.now();
const stamp = (delta = 0) => new Date(now + delta).toISOString();
const hour = 3600000;
const bounds = (low, high = low) => ({ low, high });

function fixture(overrides = {}) {
  const window = {
    windowKey:"pool-a-primary", accountKey:"scope-a", accountKeySource:"codex_account_id",
    plan:"pro", limitId:"codex", windowName:"primary", windowMinutes:300,
    observedAt:stamp(-30000), resetsAt:stamp(hour), remainingPercent:46, usedPercent:54,
    phase:"active", freshness:{state:"fresh",sources:[{source:"codex_app_server_v2",lastAt:stamp(-30000)}]},
    ...overrides,
  };
  return {
    schemaVersion:2, provider:"codex", generatedAt:stamp(), quality:{methodVersion:"codex-capacity-v1"},
    account:{plan:"pro"}, window, windows:window.windowKey ? [{...window}] : [],
    binding:{windowKey:window.windowKey}, diagnostics:{rawResetSeconds:[]},
    capacity:{version:1,basisText:"按本窗口官读及适用价卡计费分量。",models:[
      {modelId:"gpt-6.2-sol",basisText:"本窗价格条件界。",fullTokens:bounds(8800000,20000000),remainingTokens:bounds(4000000,null)},
      {modelId:"unknown-rate",basisText:"未收录该模型标准档费率。",fullTokens:null,remainingTokens:null},
    ]},
    credits:{balance:"27233.7413390000"},
    models:[{modelId:"gpt-6.2-sol",label:"GPT-6.2 Sol",price:{source:"official",version:"current-card",
      freshPerM:3,cachedPerM:.3,outputPerM:17,url:"https://example.com/card"}}],
    pace:{wall60m:{tokensPerHour:0,unitsPerHour:0},wall24h:{tokensPerHour:12000,unitsPerHour:7}},
  };
}

function historyMix(overrides = {}) {
  return {
    uncachedInputTokens:20, cachedInputTokens:75, outputTokens:5, totalTokens:100, calls:9,
    from:stamp(-32*hour), through:stamp(-27*hour), unitsPerMillion:3.125,
    fullTokens:{value:712345678,low:690000000,high:740000000},
    remainingTokens:{value:312345678,low:290000000,high:null},
    ...overrides,
  };
}

function metered(overrides = {}) {
  return {
    fullTokens:1393000000, remainingTokens:612920000, remainingPercent:44,
    apiRefRoundUsd:1741.25, usdPerMillion:1.25,
    ...overrides,
  };
}

function rowMarkup(html, modelId) {
  const start = html.indexOf(`data-model-reading="${modelId}"`);
  return start < 0 ? "" : html.slice(start, html.indexOf("</tr>", start));
}

function disclosureMarkup(html, key) {
  const start = html.indexOf('<details class="balance-reading" data-quote="' + key + '"');
  return start < 0 ? "" : html.slice(start, html.indexOf("</details>", start));
}

class Element {
  attributes = new Map();
  selectors = new Map();
  innerHTML = "";
  textContent = "";
  dataset = {};
  getAttribute(name) { return this.attributes.get(name); }
  setAttribute(name, value) { this.attributes.set(name, value); }
  removeAttribute(name) { this.attributes.delete(name); }
  querySelector(selector) { return this.selectors.get(selector)?.[0] || null; }
  querySelectorAll(selector) { return this.selectors.get(selector) || []; }
  focus(opts) { this.focused = opts; }
}

function harness(view = "full") {
  const nodes = new Map();
  const node = selector => {
    if (!nodes.has(selector)) nodes.set(selector, new Element());
    return nodes.get(selector);
  };
  const document = { body:{dataset:{view}}, querySelector:node, activeElement:null, hidden:false };
  const liveQuota = { current:null };
  const requested = [], timers = new Set();
  let token = "fixture-token", clock = now;
  let load = () => { throw new Error("unexpected fetch"); };
  class Time extends Date {
    constructor(...args) { super(...(args.length ? args : [clock])); }
    static now() { return clock; }
  }
  const ctx = runInNewContext(source + "\n({providerState, refreshForecast, renderForecast, openForecast, stopOpeningCheck, formatClock, resetForecastScope:()=>resetForecastScope(), acceptUsageLedger, syncLiveForecast, useFence: value=>{glanceStore={fence:()=>value}}, warm: () => typeof readCodexForecast === 'function' ? readCodexForecast() : api('/api/v1/analytics/quota-forecast?provider=codex')})",{
    ...shared,...capacity,watchBuild:()=>()=>{},liveQuota,document,Date:Time,AbortController,AbortSignal,
    window:{innerHeight:720,scrollBy:() => {}}, matchMedia:() => ({matches:true}),
    sessionStorage:{getItem:()=>token}, setTimeout:(fn,delay)=>{ const t={fn,delay};timers.add(t);return t; }, clearTimeout:t=>{timers.delete(t);},
    fetch:(route, options) => { requested.push([route, options.cache]); return load(route, options); },
  });
  return {
    ...ctx, node, liveQuota, requested, document, setToken:value=>{token=value;}, clock:value=>{clock=value;},
    advanceReset(at) {
      const timer = [...timers].find(t=>t.delay === at-clock);
      assert.ok(timer,"No display check scheduled for the earlier reset.");
      clock=at; timers.delete(timer); timer.fn();
    },
    beginOpening(getPreview) {
      let resolve;
      const respond = data => ({ok:true,json:async()=>data});
      load = (route, options) => route.endsWith("quota-preview")
        ? Promise.resolve(getPreview(options.signal)).then(respond)
        : new Promise(done=>{resolve = data=>done(respond(data));});
      ctx.openForecast();
      return data => resolve(data);
    },
    retry() {
      const next = [...timers].find(t=>t.delay===2000);
      if (!next) return false;
      timers.delete(next); next.fn(); return true;
    },
    request(data, options) { load = () => Promise.resolve({ok:true,json:async()=>data}); return ctx.refreshForecast(options); },
    defer() {
      let resolve;
      load = () => new Promise(done => { resolve = data => done({ok:true,json:async()=>data}); });
      return { finish:data=>resolve(data) };
    },
    fail(status) { load = async () => ({ok:false,status,json:async()=>({})}); return ctx.refreshForecast(); },
  };
}

const headline = h => h.node("#model-forecast-panel").innerHTML;
const comparison = h => h.node("#model-comparison").innerHTML;
const panel = h => headline(h) + comparison(h);
const support = h => h.node("#capacity-support").innerHTML;
const table = h => comparison(h).match(/<table class="oa-cap-table"[\s\S]*?<\/table>/u)?.[0];
const overlay = h => h.node("#overlay-pace").textContent;
function ring(window, remainingPercent = window.remainingPercent) {
  return { key:JSON.stringify([window.accountKey,window.resetsAt,remainingPercent]), remainingPercent,
    lead:{...window,planType:window.plan}, windows:[window] };
}

test("normal entry reads only v1, keeps actual spend separate, and shows one official reading above the model comparison", async () => {
  const h = harness();
  const d = fixture();
  d.window.unsettled = {from:stamp(-31000),through:stamp(-500),calls:3,tokens:321,units:null,unpricedTokens:123};
  d.window.localReserve = {calls:99999,units:99999};
  d.diagnostics.modelCosts = [{modelId:"gpt-6.2-sol",tokens:2345,calls:4,includedUnits:5,paidCredits:8,apiUsd:.025}];
  d.diagnostics.balanceCheck = {from:stamp(-9000),to:stamp(-500),netDecrease:4,paidScenario:8,increases:0,decreases:2};
  d.pace.officialTrend24h = {firstObservedAt:stamp(-hour),lastObservedAt:stamp(-30000),coverageHours:.99,pointsPerHour:1};
  d.pace.wall60m.hoursToExhaustion = {value:54321};
  await h.request(d);
  assert.deepEqual(h.requested,[["/api/v1/analytics/quota-forecast?provider=codex","no-store"]]);
  assert.match(table(h),/8,800,000 – 20,000,000/u);
  assert.match(table(h),/≥ 4,000,000/u);
  assert.match(table(h),/未换算 Token[\s\S]*未换算 Token[\s\S]*未收录该模型标准档费率/u);
  assert.match(panel(h),/共享额度，各行不可相加/u);
  assert.doesNotMatch(panel(h),/本机未结算|付费余额|实账|吞吐|data-copy-balance|oa-cap-evidence/u);
  assert.match(support(h),/本机未结算[\s\S]*321 Token[\s\S]*未定价 123 Token/u);
  assert.match(support(h),/付费余额对账[\s\S]*官读净扣减 4 credits/u);
  assert.match(support(h),/观测跨度[\s\S]*0.99 小时/u);
  assert.match(support(h),/结算[\s\S]*本窗实账[\s\S]*2,345 Token/u);
  assert.match(support(h),/3 \/ 0.3 \/ 17 credits/u);
  assert.match(support(h),/data-copy-balance="27233.7413390000"/u);
  assert.doesNotMatch(panel(h)+support(h),/99999|54321|用尽时点|续航|个人构成/u);
  assert.equal((panel(h).match(/46%/gu) || []).length, 1);
  assert.match(headline(h),/官方剩余 46%[\s\S]*pro[\s\S]*下次重置/u);
  assert.match(headline(h),/官方剩余 46%[\s\S]*?共用一份 \d+ (小时|天)额度/u);
  assert.doesNotMatch(headline(h),/<table/u);
  assert.doesNotMatch(comparison(h),/balance-dial|官方剩余|下次重置/u);
  assert.match(h.node("#quota-rate-observations").innerHTML,/0 Token\/h/u);
  assert.doesNotMatch(h.node("#quota-rate-observations").innerHTML,/54321|折算/u);
});

test("until the first conversion both cards stand with the percentage of the shared figure", async t => {
  const h = harness();
  const figure = left => ({ id:"openai.7d", provider:"openai", minutes:10080, left, readAt:stamp(-1000), resetsAt:stamp(hour),
    state:"current", plan:"pro" });
  let shown = figure(39);
  pageFigures.current = { all:() => [shown], get:() => shown };
  t.after(() => { pageFigures.current = null; });
  const deferred = h.defer(), complete = h.refreshForecast();
  h.renderForecast();
  const card = /<article class="balance-feature [^>]*data-waiting>[\s\S]*?额度剩余<[\s\S]*?39%[\s\S]*?预计剩余 Token<[\s\S]*?换算中/gu;
  assert.equal(headline(h).match(card)?.length, 2);
  assert.match(headline(h), /GPT-6\.3 Astra[\s\S]*GPT-6\.2 Sol/u);
  shown = { ...shown, state:"last" };
  h.renderForecast();
  assert.match(headline(h), /上次额度剩余<[\s\S]*39%/u);
  shown = { ...shown, state:"reset" };
  h.renderForecast();
  assert.doesNotMatch(headline(h), /data-waiting/u, "a round that is over has no percentage to show");
  shown = figure(46);
  deferred.finish(fixture());
  await complete;
  assert.doesNotMatch(headline(h), /data-waiting|换算中/u);
});

test("only a current matching weekly preview can explain unaccounted usage on the OpenAI page", async t => {
  const h = harness(), d = fixture({windowMinutes:10080});
  d.capacity.models[0].historyMix = historyMix();
  const live = h.liveQuota.current = {...ring(d.window), preview:{window:d.window, capacity:d.capacity,
    generatedAt:stamp(-9000), possibleOffLedger:true}};
  const figure = {provider:"openai", minutes:10080, state:"current", left:46, resetsAt:d.window.resetsAt, readAt:d.window.observedAt};
  pageFigures.current = { all:() => [figure] };
  t.after(() => { pageFigures.current = null; });
  await h.request(d);
  const text = "这段时间的额度消耗高于本机记录，差额可能来自网页版 ChatGPT 或其他设备。";
  assert.ok(headline(h).includes(text));
  assert.match(headline(h), /46%/);
  const before = headline(h).replace(/<p [^>]*>这段时间的额度消耗[^<]*<\/p>/u, "");
  delete live.preview.possibleOffLedger;
  h.renderForecast();
  assert.equal(headline(h), before);
  live.preview.possibleOffLedger = true;
  for (const change of [{hasConflict:true}, {accountKey:"elsewhere"}, {isLastGood:true}, {waiting:{}}, {resetsAt:stamp(-1)}]) {
    h.liveQuota.current = {...live, lead:{...live.lead, ...change}};
    h.renderForecast();
    assert.ok(!headline(h).includes(text));
  }
  h.liveQuota.current = live;
  figure.state = "last";
  h.renderForecast();
  assert.ok(!headline(h).includes(text));
});

test("live first paint uses matching capacity without populating forecast, billing or usage state", async () => {
  const h = harness();
  const d = fixture();
  d.capacity.models[0].historyMix=historyMix();
  const early={window:d.window, capacity:d.capacity, generatedAt:stamp(-9000)};
  const deferred=h.defer(), complete=h.refreshForecast();
  assert.doesNotMatch(panel(h),/balance-spotlight/u);
  h.liveQuota.current={...ring(d.window),preview:early};
  h.syncLiveForecast();
  assert.match(panel(h),/balance-spotlight[\s\S]*3\.12 亿/u);
  const quoteBadge=h.node("#model-forecast-badge");
  assert.match(quoteBadge.textContent,/上次估算.*\d{2}:\d{2}/u);
  assert.doesNotMatch(quoteBadge.textContent,/刷新中|更新中|同步中/u);
  assert.match(quoteBadge.getAttribute("aria-label"),/后台核对/u);
  assert.equal(quoteBadge.dataset.checking,"true");
  assert.equal(h.providerState.forecast,null);
  assert.doesNotMatch(support(h),/付费余额|data-copy-balance|已结算/u);
  assert.equal(h.requested.length,1);
  const live=structuredClone(d);
  live.capacity.models[0].historyMix.remainingTokens.value=333333333;
  deferred.finish(live);
  await complete;
  assert.match(panel(h),/3\.33 亿/u);
  assert.doesNotMatch(panel(h),/3\.12 亿/u);
  assert.match(support(h),/data-copy-balance/u);
  assert.equal(h.providerState.forecast,live);
});

test("an anonymous poll can accompany a distinct verified receipt without becoming its owner", async () => {
  const d=fixture(), h=harness(), deferred=h.defer(), complete=h.refreshForecast();
  d.capacity.models[0].historyMix=historyMix();
  const lead={...ring(d.window).lead,accountKey:null,accountKeySource:null,source:"codex_app_server_v2",observedAt:stamp(-5000)};
  h.liveQuota.current={lead,remainingPercent:46,windows:[lead],preview:d};
  h.syncLiveForecast();
  assert.doesNotMatch(headline(h),/data-value=/u);
  h.liveQuota.current.preview={...d,verifiedPeerAt:d.window.observedAt};
  h.syncLiveForecast();
  assert.match(headline(h),/3\.12 亿/u);
  assert.equal(lead.accountKey,null);
  lead.source="codex_jsonl";
  h.liveQuota.current.preview.verifiedPeerAt=stamp(-60000);
  h.syncLiveForecast();
  assert.match(headline(h),/3\.12 亿/u);
  // Without a recent receipt nothing new is drawn from the preview. What it has shown stays, by its own reading.
  h.liveQuota.current.preview={...d,verifiedPeerAt:stamp(-16*60000),capacity:{...d.capacity,models:[
    {...d.capacity.models[0],historyMix:historyMix({remainingTokens:{value:222222222,low:200000000,high:null}})}]}};
  h.syncLiveForecast();
  assert.match(headline(h),/（按 46% · [^）]+）[\s\S]*3\.12 亿/u);
  assert.doesNotMatch(headline(h),/2\.22 亿/u);
  deferred.finish(d);await complete;
});

test("switching to the same reading reuses the pending forecast, a newer account cannot join it", async () => {
  for (const same of [true,false]) {
    const h = harness(), a = fixture(), b = same ? a : fixture({accountKey:"scope-b",windowKey:"pool-b-primary"});
    h.liveQuota.current = ring(a.window);
    const old = h.defer(), prewarm = h.warm();
    h.liveQuota.current = ring(b.window);
    const switchTo = h.request(b);
    assert.equal(h.requested.length, same ? 1 : 2);
    old.finish(a);
    await Promise.all([prewarm,switchTo]);
    assert.equal(h.providerState.forecast,b);
  }
});

test("usage-only revisions during one verified opening cannot start duplicate expensive reads", async () => {
  for (const change of ["usage", "scope", "boot", "amount", "unknown"]) {
    const h = harness(), a = fixture(), b = fixture();
    const fence = { bootId:"one", scopeEpoch:1, inputRevisions:{ codex:100 } };
    h.useFence(fence);
    if (change === "unknown") a.window.accountKeySource = null;
    h.liveQuota.current = ring(a.window);
    const queued = h.defer(), warm = h.warm();
    fence.inputRevisions.codex++;
    if (change === "scope") fence.scopeEpoch++;
    if (change === "boot") fence.bootId = "two";
    if (change === "amount") h.liveQuota.current = ring(b.window, 28);
    const enter = h.request(b);
    assert.equal(h.requested.length, change === "usage" ? 1 : 2, change);
    queued.finish(a);
    await Promise.all([warm,enter]);
  }
});

test("the verified live preview survives a late stale full reply but never another account or an old reading", async () => {
  const h = harness(), current = fixture();
  current.capacity.models[0].historyMix = historyMix();
  h.liveQuota.current = { ...ring(current.window), preview: current };
  const stale = fixture({observedAt:stamp(-17*60000), freshness:{state:"stale"}, phase:"stale"});
  await h.request(stale);
  assert.match(headline(h),/3\.12 亿/u);
  assert.doesNotMatch(h.node("#model-forecast-badge").textContent,/更新中|刷新中/u);
  h.liveQuota.current.lead.accountKey = "other";
  h.renderForecast();
  assert.doesNotMatch(headline(h),/3\.12 亿/u);
  for (const change of [{ isLastGood:true },{ observedAt:stamp(-16*60000) },{ observedAt:stamp(1000) }]) {
    h.liveQuota.current = ring({ ...current.window, ...change });
    h.renderForecast();
    assert.doesNotMatch(headline(h),/官方剩余 46%/u);
  }
});

test("a newer verified preview outranks an older in-window full reply, a newer empty full takes no number away, and an account switch ends them", async () => {
  const previewNow = () => {
    const preview = fixture({ observedAt: stamp(-6000) });
    preview.generatedAt = stamp(-3000);
    preview.capacity.models[0].historyMix = historyMix();
    return preview;
  };
  const oldFull = shape => {
    const old = fixture({ observedAt: stamp(-28000) });
    old.generatedAt = stamp(-18000);
    if (shape === "no-rows") old.capacity.models = [];
    if (shape === "empty-row") old.capacity.models[0] = {
      ...old.capacity.models[0], fullTokens: null, remainingTokens: null,
    };
    if (shape === "earlier-estimate") old.capacity.models[0].historyMix = historyMix({
      fullTokens: { value: 222333444, low: 200000000, high: 250000000 },
      remainingTokens: { value: 111222333, low: 100000000, high: 130000000 },
    });
    return old;
  };
  const showsPreview = (h, shape) => {
    assert.match(panel(h), /3\.12 亿/u, shape);
    assert.match(panel(h), /7\.12 亿/u, shape);
    assert.match(table(h), /data-value="312345678"/u, shape);
    assert.match(table(h), /data-value="712345678"/u, shape);
    assert.doesNotMatch(panel(h), /1\.11 亿|2\.22 亿|111,222,333|222,333,444|未返回按模型容量/u, shape);
  };
  // Every old full stays within 60s and shares the verified account, plan,
  // reset second, window and remaining percent; only the preview is newer.
  for (const shape of ["no-rows", "empty-row", "earlier-estimate"]) {
    const h = harness(), preview = previewNow();
    h.liveQuota.current = { ...ring(preview.window), preview };
    await h.request(oldFull(shape));
    showsPreview(h, shape);
  }
  for (const shape of ["no-rows", "empty-row"]) {
    const h = harness(), preview = previewNow();
    h.liveQuota.current = { ...ring(preview.window), preview };
    const current = fixture({ observedAt: stamp(-2000) });
    current.generatedAt = stamp(-1000);
    if (shape === "no-rows") current.capacity.models = [];
    else current.capacity.models[0] = {
      ...current.capacity.models[0], fullTokens: null, remainingTokens: null,
    };
    await h.request(current);
    showsPreview(h, shape);
    assert.match(headline(h), /官方剩余 46%/u, shape);
    // Also when the preview is gone. The numbers are then named by the reading they were converted from.
    h.liveQuota.current = { ...h.liveQuota.current, preview: null };
    h.renderForecast();
    showsPreview(h, shape + " without preview");
    assert.match(rowMarkup(table(h), "gpt-6.2-sol"), /按 46% · [^<]+ 换算/u, shape);
  }
  {
    const h = harness(), preview = previewNow();
    h.liveQuota.current = { ...ring(preview.window), preview };
    await h.request(oldFull("no-rows"));
    showsPreview(h, "before account switch");
    const other = { ...preview.window, accountKey: "scope-b", windowKey: "pool-b-primary", usedPercent: 19, remainingPercent: 81 };
    h.liveQuota.current = { ...ring(other), preview };
    h.renderForecast();
    assert.match(headline(h), /官方剩余 81%/u, "its own reading is there at once");
    assert.doesNotMatch(panel(h), /46%|3\.12 亿|7\.12 亿|312345678|712345678|data-value=/u, "account switch");
    assert.match(headline(h), /正在读取新账户/u, "the cards say whose numbers they wait for");
  }
});

const settleOpening = () => new Promise(resolve => setImmediate(resolve));

test("a second reset time is usable only with explicit same-account evidence in this preview", async () => {
  const canonical = Math.floor((now + 30000) / 1000) * 1000;
  const reset = new Date(canonical - 1000).toISOString();
  const d=fixture({windowMinutes:10080, resetsAt:new Date(canonical).toISOString(),
    remainingPercent:18, usedPercent:82, observedAt:stamp(-13000)});
  d.capacity.models[0].metered=metered({remainingPercent:18,remainingTokens:250740000});
  const lead={...ring(d.window).lead, source:"codex_app_server_v2",observedAt:stamp(-2000),resetsAt:reset};
  const live={lead,remainingPercent:18,windows:[lead],preview:{...d,matchedResetAt:reset}};
  const shown=sample=>capacity.liveMeteredQuote(sample,now)?.models?.[0]?.leftTokens;
  assert.equal(shown({...live,preview:d}),undefined,"proximity is not proof");
  assert.equal(shown(live),250740000,"the live response certified this second for this account");
  assert.equal(capacity.previewCapacity(live,now).window.resetsAt,d.window.resetsAt);
  for (const candidate of [new Date(canonical - 500).toISOString(),new Date(canonical + 1).toISOString()]) {
    assert.equal(shown({...live,lead:{...lead,resetsAt:candidate},preview:{...d,matchedResetAt:candidate}}),undefined);
  }
  for (const change of [{accountKey:"other"},{planType:"other"},{windowMinutes:300},{hasConflict:true},
      {source:"legacy_flat"},{observedAt:stamp(-900000)},{usedPercent:79},{resetsAt:new Date(canonical+1000).toISOString()}])
    assert.equal(shown({...live,lead:{...lead,...change}}),undefined);
  const anonymous={...lead,accountKey:null,accountKeySource:null};
  assert.equal(shown({...live,lead:anonymous,preview:{...live.preview,verifiedPeerAt:stamp(-5000)}}),undefined);
  for (const [first,second] of [[now-1000,now+1000],[now+1000,now-1000]]) {
    const changed=new Date(first).toISOString();
    assert.equal(shown({...live,lead:{...lead,resetsAt:changed},
      preview:{...d,matchedResetAt:changed,window:{...d.window,resetsAt:new Date(second).toISOString()}}}),undefined);
  }
  const h=harness(), waiting=h.defer(), done=h.refreshForecast();
  h.liveQuota.current=live;h.syncLiveForecast();
  assert.match(comparison(h),/data-value="250740000" data-metered="true"/u);
  d.diagnostics.rawResetSeconds = [canonical / 1000 - 1, canonical / 1000];
  waiting.finish(d); await done;
  assert.match(comparison(h),/data-value="250740000" data-metered="true"/u);
  const requests=h.requested.length;
  h.advanceReset(canonical-1000);
  assert.equal(h.requested.length,requests,"Expiring a local quote should not request a forecast.");
  assert.doesNotMatch(comparison(h),/data-value="250740000" data-metered="true"/u,
    "The complete forecast must not extend the preview beyond the earlier live reset.");
});

function openingFixture() {
  const data = fixture({observedAt:stamp(-4500)});
  data.generatedAt=stamp(-1000);
  data.capacity.models[0].historyMix=historyMix();
  return {lead:{...ring(data.window).lead,source:"codex_jsonl"},preview:data};
}

test("a late receipt gets one short recheck, with the full account detail and newer display kept separate", async () => {
  const h=harness(), ready=openingFixture();
  let checks=0;
  const finish=h.beginOpening(()=>++checks===1?{lead:ready.lead,preview:null}:ready);
  await settleOpening();
  assert.equal(h.retry(),true);
  await settleOpening();
  assert.equal(h.retry(),false);
  assert.equal(checks,2);
  assert.match(headline(h),/3\.12 亿/u);
  assert.doesNotMatch(support(h),/data-copy-balance/u);
  const old=fixture({observedAt:stamp(-91000)});
  old.generatedAt=stamp(-19000);
  old.capacity.models=[];
  finish(old);
  await settleOpening();
  assert.equal(h.requested.filter(([url])=>url.includes("quota-forecast")).length,1);
  assert.match(headline(h),/3\.12 亿/u);
  assert.ok(headline(h).includes(h.formatClock(ready.lead.observedAt)+" 读数"));
  assert.match(support(h),/data-copy-balance="27233\.7413390000"/u);
  assert.equal(h.providerState.forecast,old);
  h.clock(now+hour+1);h.renderForecast();
  assert.doesNotMatch(headline(h),/3\.12 亿/u);
});

test("a missing or revoked preview cannot schedule an unbounded read or outlive its request", async () => {
  for (const mode of ["hidden","left","settled","conflict","unavailable","live"]) {
    const h=harness(), ready=openingFixture();
    const lead={...ready.lead,hasConflict:mode==="conflict"};
    const finish=h.beginOpening(()=>({lead, preview:null}));
    await settleOpening();
    if (mode==="hidden") h.document.hidden=true;
    if (mode==="left") h.stopOpeningCheck();
    if (mode==="settled") {finish(fixture());await settleOpening();}
    if (mode==="live") h.liveQuota.current={...ring(ready.preview.window),preview:ready.preview};
    h.retry();await settleOpening();
    assert.equal(h.requested.filter(([url])=>url.endsWith("quota-preview")).length,mode==="unavailable"?2:1,mode);
    assert.equal(h.retry(),false,mode);
    if (mode!=="settled") finish(fixture());
    await settleOpening();
  }
});

test("a new service or account scope invalidates both in-flight replies, and what was shown waits for its account", async () => {
  const h=harness(), ready=openingFixture();
  let release,signal;
  const finish=h.beginOpening(s=>{signal=s;return new Promise(done=>{release=done;});});
  h.liveQuota.current={...ring(ready.preview.window),preview:ready.preview};
  h.renderForecast();
  assert.match(headline(h),/3\.12 亿/u);
  h.resetForecastScope();
  assert.equal(signal.aborted,true);
  release(ready);finish(ready.preview);await settleOpening();
  h.renderForecast();
  assert.equal(h.providerState.forecast,null);
  assert.equal(h.liveQuota.current,null);
  assert.equal(h.liveQuota.measured,null);
  assert.match(panel(h),/正在确认账户[\s\S]*上次剩余 46%[\s\S]*3\.12 亿/u);
  h.liveQuota.current=ring(fixture({accountKey:"scope-b",remainingPercent:81,usedPercent:19}).window);
  h.syncLiveForecast();
  assert.doesNotMatch(panel(h),/3\.12 亿|7\.12 亿|剩余 46%|正在确认账户/u);
});

test("foreign, invalid or stale snapshots never become a quick balance", async () => {
  const d=fixture();
  d.capacity.models[0].historyMix=historyMix();
  for(const update of [{accountKey:"other"},{accountKeySource:null},{isStale:true},{isLastGood:true},
    {hasConflict:true},{planType:"plus"},{windowName:"secondary"},{windowMinutes:10080},
    {resetsAt:stamp(-1000)},{usedPercent:55}]) {
    const h=harness(), deferred=h.defer(), complete=h.refreshForecast();
    const lead={...ring(d.window).lead,...update};
    h.liveQuota.current={lead,remainingPercent:100-lead.usedPercent,windows:[lead],preview:d};
    h.syncLiveForecast();
    assert.doesNotMatch(panel(h),/balance-spotlight|data-value=/u);
    h.liveQuota.current=null;
    deferred.finish(d); await complete;
  }
});

test("out-of-band history, composition and old estimates cannot alter quota capacity or compact reading", async () => {
  const h = harness();
  const d = fixture();
  await h.request(d);
  const before = [table(h),headline(h)];
  d.models[0].recent = {tokens:999999999,units:10000};
  d.models[0].composition = {profileWindow:"own_history"};
  d.models[0].remainingTokens = {value:998899};
  d.models[0].tierMix = {fast:1};
  d.ruler = {unitsPerPoint:{value:123456}};
  await h.request(d);
  assert.deepEqual([table(h),headline(h)],before);
});

test("an old cache and invalid v1 ranges never become current; a newer valid reply recovers", async () => {
  const h = harness();
  const d = fixture();
  h.liveQuota.current = ring(d.window);
  const old = {...d,capacity:undefined,models:[{modelId:"old",remainingTokens:{value:777777}}]};
  await h.request(old);
  assert.equal(h.providerState.forecast,null);
  assert.match(panel(h),/未返回新版可用容量/u);
  assert.match(panel(h),/官方剩余 46%/u);
  assert.doesNotMatch(panel(h),/777777|old/u);
  await h.request(d);
  const malformed = structuredClone(d);
  malformed.capacity.models[0].remainingTokens = bounds(100,1);
  await h.request(malformed);
  assert.equal(h.providerState.forecast,d);
  assert.match(panel(h),/数据不完整[\s\S]*上次/u);
  assert.match(table(h),/4,000,000/u);
  assert.equal(h.node("#model-forecast-badge").textContent,"更新失败");
  await h.request({...d,generatedAt:stamp(1)},{manual:true});
  assert.match(table(h),/4,000,000/u);
  assert.match(h.node("#model-forecast-badge").textContent,/^估算.*\d{2}:\d{2}/u);
  assert.equal(h.node("#model-forecast-badge").dataset.checking,"false");
});

test("no window keeps the actual cause; official zero and an exact zero bound are distinct from unknown", async () => {
  const h = harness();
  const d = fixture({windowKey:null,remainingPercent:null,usedPercent:81,phase:"no_window",resetsAt:null});
  d.capacity.models = [];
  d.capacity.basisText = "官方读数缺少重置时刻。";
  d.unanchoredWindows = [{...d.window}];
  await h.request(d);
  assert.match(panel(h),/官方读数缺少重置时刻/u);
  assert.match(panel(h),/已用 81%/u);
  assert.doesNotMatch(panel(h),/整轮 100%|官方剩余 0%/u);
  const zero = fixture({remainingPercent:0,usedPercent:100,phase:"exhausted"});
  zero.capacity.models[0].remainingTokens = bounds(0);
  await h.request(zero);
  assert.match(panel(h),/官方剩余 0%/u);
  assert.match(table(h),/oa-cap-bound"[^>]*data-low="0" data-high="0">0<\/strong>/u);
  assert.match(headline(h),/官方剩余 0%/u);
  assert.match(table(h),/未换算 Token/u);
});

test("a reset retains the old observation time as the one before it; the age of a reply alone takes nothing away", async () => {
  const h = harness("overlay");
  const d = fixture({resetsAt:stamp(1000)});
  await h.request(d);
  assert.match(overlay(h),/官方剩余 46%/u);
  h.clock(now + 1001);
  h.renderForecast();
  assert.match(overlay(h),/已重置，等新读数.*新周期待读取.*重置前 .*读数 · 余 46%/u);
  assert.doesNotMatch(overlay(h),/官方剩余 46%|用尽/u);
  const full = harness();
  await full.request(fixture());
  full.clock(now + 61000);
  full.renderForecast();
  assert.match(headline(full),/官方剩余 46%/u);
  assert.match(table(full),/8,800,000[\s\S]*4,000,000/u);
});

test("other windows stay scoped; an updated secondary observation marks only that window's capacity as the last", async () => {
  const h = harness();
  const d = fixture();
  const secondary = {...d.window,windowKey:"pool-a-other",windowName:"secondary",windowMinutes:10080,
    remainingPercent:78,usedPercent:22,capacity:{version:1,basisText:"次窗计量。",models:[
      {modelId:"gpt-6.2-sol",basisText:"次窗价格界。",fullTokens:bounds(70000000),remainingTokens:bounds(40000000)},
    ]}};
  d.windows.push(secondary);
  h.liveQuota.current = ring(d.window);
  h.liveQuota.current.windows.push(secondary);
  await h.request(d);
  assert.match(table(h),/8,800,000/u);
  assert.match(panel(h),/7 天额度 · 官方剩余 78%[\s\S]*40,000,000/u);
  h.liveQuota.current.windows[1] = {...secondary,usedPercent:23,observedAt:stamp(-15000)};
  h.renderForecast();
  assert.match(table(h),/4,000,000/u);
  assert.match(panel(h),/7 天额度 · 上次观测剩余 78%[\s\S]*40,000,000/u);
});

test("account switch invalidates an in-flight reply; ledger remains independent on a capacity failure", async () => {
  const h = harness();
  const a = fixture();
  h.liveQuota.current = ring(a.window);
  const late = h.defer();
  const pending = h.refreshForecast();
  const b = fixture({accountKey:"scope-b",windowKey:"pool-b-primary",remainingPercent:39,usedPercent:61});
  h.liveQuota.current = ring(b.window);
  await h.request(b,{recheck:true});
  late.finish(a);
  await pending;
  assert.equal(h.providerState.forecast,b);
  assert.match(panel(h),/官方剩余 39%/u);
  await h.fail(500);
  h.acceptUsageLedger({scope:"local_all_accounts",from:stamp(-24*hour),to:stamp(),models:[
    {modelId:"local-only",tokens:12345678,calls:4,subagentTokens:21},
  ]});
  assert.match(panel(h),/容量读取失败[\s\S]*data-retry-forecast/u);
  assert.match(support(h),/整机精确账 · 全部账户[\s\S]*12,345,678 Token/u);
  assert.doesNotMatch(table(h),/local-only|12,345,678/u);
  assert.match(table(h),/4,000,000/u);
});

test("keyboard retry retains focus across redraw and moves to the card on success", async () => {
  const h = harness();
  await h.fail(500);
  const root = h.node("#model-forecast-panel");
  const retry = new Element();
  retry.closest = () => root;
  retry.matches = selector => selector === "[data-retry-forecast]";
  h.document.activeElement = retry;
  root.selectors.set("[data-retry-forecast]",[retry]);
  const deferred = h.defer();
  const pending = h.refreshForecast({manual:true});
  assert.match(panel(h),/data-retry-forecast aria-disabled="true">正在重试/u);
  assert.equal(retry.focused.preventScroll,true);
  root.selectors.delete("[data-retry-forecast]");
  deferred.finish(fixture());
  await pending;
  assert.equal(root.focused.preventScroll,true);
  assert.doesNotMatch(panel(h),/data-retry-forecast/u);
  assert.match(h.node("#forecast-announcement").textContent,/容量已更新/u);
});

test("malformed binding and older generated or same-slot observed values are refused", async () => {
  const h = harness();
  const d = fixture();
  await h.request(d);
  let refused = 0;
  for (const invalid of [
    {...d,capacity:{...d.capacity,version:"1"}},
    {...d,binding:{windowKey:"another-window"}},
    {...d,generatedAt:stamp(-1)},
    fixture({observedAt:stamp(-70000)}),
  ]) {
    await h.request(invalid);
    assert.equal(h.providerState.forecast,d);
    assert.equal(h.node("#model-forecast-badge").textContent,++refused < 3 ? "更新失败" : `连续 ${refused} 次失败`);
    assert.match(table(h),/4,000,000/u);
  }
});

test("tariff choice re-denominates the same official interval without using a personal mix", () => {
  const d = fixture();
  const unit = (rate, n) => ({unitsPerMillion:rate, fullTokens:bounds(n,n+1), remainingTokens:bounds(n/2)});
  d.capacity.models[0].byPrice = {input:unit(50,100),cached:unit(2.5,2000),output:unit(250,20)};
  const view = key => capacity.capacityTable(d,"",false,true,key);
  assert.match(view("cached"), /2,000 – 2,001[\s\S]*1,000[\s\S]*2\.5 个套餐单位/);
  assert.match(view("input"), /100 – 101/);
  assert.match(view("output"), /20 – 21/);
  assert.match(view("all"), /8,800,000 – 20,000,000/);
  const before = view("input");
  d.models[0].composition = {cachedInput: 900000000};
  d.models[0].recent = {share: .99, tokens: 712347654};
  assert.equal(view("input"),before);
  d.capacity.models[0].byPrice.input.fullTokens = bounds(60,30);
  assert.ok(capacity.capacityPayloadProblem(d));
});

test("no response keeps capacity columns and an explicit empty state at both breakpoints", () => {
  const waiting = capacity.capacityTable(null, "", true);
  assert.match(waiting, /整轮可用[\s\S]*剩余可用[\s\S]*colspan="4">正在读取容量/);
  const active = capacity.capacityTable(fixture(), "", false);
  assert.match(active, /data-cap-label="整轮可用"/);
  assert.match(active, /data-cap-label="剩余可用"/);
  assert.doesNotMatch(active, /oa-cap-empty/);
});

test("headline models use the selected component and retain exact bounds until the reset", async () => {
  const h = harness(), d = fixture();
  const one = n => ({unitsPerMillion: n, fullTokens: bounds(2*n*1e6,4*n*1e6),
    remainingTokens: bounds(1e6*n,2*n*1e6)});
  const quote = {input:one(200), cached:one(10), output:one(1000)};
  d.capacity.models = ["gpt-6.3-astra","gpt-6.2-sol"].map((id,i) => ({
    modelId:id, basisText:"费率条件", fullTokens:bounds(1,10000), remainingTokens:bounds(0,4500),
    byPrice:i ? {input:one(50),cached:one(2.5),output:one(250)} : quote
  }));
  await h.request(d);
  assert.match(panel(h),/value="input" selected/);
  assert.equal((panel(h).match(/class="balance-feature /g) || []).length, 2);
  assert.doesNotMatch(panel(h), /balance-emblem|<ellipse/);
  assert.doesNotMatch(panel(h),/value="mix"|历史构成/);
  assert.match(panel(h),/balance-spotlight[\s\S]*GPT-6.3 Astra[\s\S]*2.00 – 4.00 亿[\s\S]*GPT-6.2 Sol/);
  assert.match(table(h),/data-low="200000000" data-high="400000000">2.00 – 4.00 亿/);
  const cached = capacity.capacityTable(d,"",false,true,"cached");
  assert.match(cached,/balance-primary"[^>]*title="10,000,000 – 20,000,000"/);
  assert.doesNotMatch(cached,/data-high="400000000"/);
  h.clock(now + 61000);
  h.renderForecast();
  assert.match(table(h),/data-low="200000000" data-high="400000000">2.00 – 4.00 亿/);
  h.clock(now + hour);
  h.renderForecast();
  assert.match(headline(h),/balance-spotlight[\s\S]*GPT-6.3 Astra[\s\S]*已重置，等新读数/);
  assert.doesNotMatch(panel(h),/balance-primary|balance-full|balance-track|data-low=/);
});

test("exact balance and tariff disclosures retain their own focus and open state on refresh", async () => {
  const h=harness();
  await h.request(fixture());
  const root=h.node("#model-forecast-panel");
  const disclosure=new Element(), summary=new Element();
  disclosure.dataset.quote="gpt-6.2-sol:balance-primary:预计剩余";
  disclosure.closest=()=>null;
  disclosure.selectors.set("summary",[summary]);
  summary.closest=sel=>sel===".balance-reading"?disclosure:sel==="[data-cap-window]"?null:root;
  summary.getBoundingClientRect=()=>({top:100,bottom:121});
  summary.matches=()=>false;
  h.document.activeElement=summary;
  root.selectors.set(".balance-reading[open]",[disclosure]);
  root.selectors.set(".balance-reading",[disclosure]);
  h.renderForecast();
  assert.match(panel(h),/data-quote="gpt-6.2-sol:balance-primary:预计剩余" open>[\s\S]*?balance-precision"><b>≥ 4,000,000 Token<\/b><br>本窗价格条件界。/u);
  assert.doesNotMatch(panel(h),/data-quote="gpt-6.2-sol:balance-full:整轮可用" open>/u);
  assert.equal(summary.focused.preventScroll,true);
});


test("history composition is the first and default lens, with server point values and auditable disclosures", async () => {
  const h=harness(), d=fixture();
  const sol=d.capacity.models[0];
  sol.historyMix=historyMix();
  const astra={...sol,modelId:"gpt-6.3-astra",historyMix:historyMix({
    fullTokens:{value:512345678,low:490000000,high:540000000},
    remainingTokens:{value:212345678,low:190000000,high:240000000},
  })};
  d.capacity.models.unshift(astra);
  d.capacity.models[2].historyMixReason="上个已结束窗口没有该模型的可核对 Token。";
  const unit=(rate,n)=>({unitsPerMillion:rate,fullTokens:bounds(n,n+1),remainingTokens:bounds(n/2)});
  sol.byPrice={input:unit(50,100),cached:unit(2.5,2000),output:unit(250,20)};
  await h.request(d);

  assert.match(panel(h),/<select id="capacity-tariff"><option value="mix" selected>历史构成<\/option><option value="input">新输入等值<\/option><option value="cached">缓存输入等值<\/option><option value="output">输出等值<\/option><option value="all">全部费率范围<\/option>/u);
  assert.match(panel(h),/balance-primary" title="212,345,678" data-value="212345678" data-low="190000000" data-high="240000000">约 2\.12 亿/u);
  assert.match(panel(h),/balance-full" title="512,345,678" data-value="512345678" data-low="490000000" data-high="540000000">约 5\.12 亿/u);
  assert.match(panel(h),/balance-primary" title="312,345,678" data-value="312345678" data-low="290000000" data-high="">约 3\.12 亿/u);
  assert.match(table(h),/oa-cap-bound" title="712,345,678" data-value="712345678" data-low="690000000" data-high="740000000">约 7\.12 亿/u);
  assert.match(table(h),/balance-no-history">上个已结束窗口没有该模型的可核对 Token。/u);

  const key="gpt-6.2-sol:balance-primary:预计剩余";
  const open=capacity.capacityTable(d,"",false,true,"mix","",new Set([key]));
  const start=open.indexOf('<details class="balance-reading" data-quote="'+key+'"');
  assert.ok(start>=0);
  const disclosure=open.slice(start,open.indexOf("</details>",start));
  assert.match(disclosure,/ open>\s*<summary[\s\S]*balance-precision"><b>312,345,678 Token<\/b>/u);
  assert.match(disclosure,/balance-mix-range">取整条件范围：≥ 290,000,000 Token/u);
  assert.match(disclosure,/balance-mix-sample">取自同一账户最近有该模型记录的已结束窗口，仅计触顶前已核对的分段。<br>取样时段：<time datetime="[^"]+" title="[^"]+">[^<]+<\/time> 至 <time datetime="[^"]+" title="[^"]+">[^<]+<\/time><br>9 笔 · 100 Token/u);
  for (const time of [sol.historyMix.from,sol.historyMix.through]) assert.ok(disclosure.includes('datetime="'+time+'"'));
  assert.match(disclosure,/data-mix-part="uncachedInputTokens" data-tokens="20"><span>非缓存输入<\/span><span>20 · 20%/u);
  assert.match(disclosure,/data-mix-part="cachedInputTokens" data-tokens="75"><span>缓存输入<\/span><span>75 · 75%/u);
  assert.match(disclosure,/data-mix-part="outputTokens" data-tokens="5"><span>输出<\/span><span>5 · 5%/u);
  assert.match(disclosure,/data-units-per-million="3\.125">按本期标准档，每百万 Token 3\.125 个套餐单位/u);
  assert.doesNotMatch(open,/置信区间/u);

  const selected=capacity.capacityTable(d,"",false,true,"cached");
  assert.match(selected,/value="cached" selected[\s\S]*?2,000 – 2,001/u);
  assert.doesNotMatch(selected,/data-value=|balance-mix-parts/u);
  assert.match(capacity.capacityTable(d,"",false,true,"all"),/value="all" selected[\s\S]*?8,800,000 – 20,000,000/u);

  h.clock(now + 61000);
  h.renderForecast();
  assert.match(panel(h),/data-value="312345678"[\s\S]*balance-mix-parts/u,"the age of a reply takes nothing away");
  h.clock(now + hour);
  h.renderForecast();
  assert.doesNotMatch(panel(h),/data-value=|balance-mix-parts|capacity-tariff/u);
  assert.match(panel(h),/已重置，等新读数/u);
});

test("missing or mismatched history explains the gap without promoting fixed-rate readings", () => {
  const d=fixture();
  const sol=d.capacity.models[0];
  sol.historyMixReason="暂无该模型历史构成：没有同账户、同额度池的已结束窗口。";
  sol.byPrice=Object.fromEntries([["input",50],["cached",2.5],["output",250]].map(([key,unitsPerMillion],i)=>
    [key,{unitsPerMillion,fullTokens:bounds(1000*(i+1)),remainingTokens:bounds(100*(i+1))}]));
  const render=key=>capacity.capacityTable(d,"",false,true,key);
  assert.match(render(),/value="mix" selected/u);
  assert.match(render(),/balance-spotlight[\s\S]*balance-no-history">暂无该模型历史构成：没有同账户、同额度池的已结束窗口。/u);
  assert.doesNotMatch(render(),/title="100"|data-value=/u);
  assert.match(render("input"),/value="input" selected[\s\S]*title="100"/u);
  assert.match(render("cached"),/value="cached" selected[\s\S]*title="200"/u);
  assert.match(render("output"),/value="output" selected[\s\S]*title="300"/u);

  delete sol.historyMixReason;
  sol.historyMix=historyMix({totalTokens:120});
  assert.equal(capacity.capacityPayloadProblem(d),null);
  assert.match(render(),/历史构成数据不完整/u);
  assert.doesNotMatch(render(),/data-value=/u);
  assert.match(render("input"),/value="input" selected[\s\S]*title="100"/u);
});

test("a tiny nonzero share never displays as zero; exhausted quota stays exact", () => {
  const d=fixture({remainingPercent:0,usedPercent:100,phase:"exhausted"});
  const sol=d.capacity.models[0];
  sol.historyMix=historyMix({uncachedInputTokens:1,cachedInputTokens:999999999,outputTokens:0,totalTokens:1e9,
    remainingTokens:{value:0,low:0,high:0}});
  const unknown=d.capacity.models[1];
  unknown.historyMixReason="暂无该模型历史构成。";
  unknown.remainingTokens=bounds(0);
  const render=capacity.capacityTable(d,"",false);
  assert.match(render,/balance-primary" title="0" data-value="0" data-low="0" data-high="0">0<\/strong>/u);
  assert.match(render,/data-mix-part="uncachedInputTokens" data-tokens="1"><span>非缓存输入<\/span><span>1 · &lt;0\.000001%/u);
  assert.match(render,/data-mix-part="outputTokens" data-tokens="0"><span>输出<\/span><span>0 · 0%/u);
  assert.match(render,/oa-cap-bound" title="0" data-low="0" data-high="0">0<\/strong>[\s\S]*balance-no-history">暂无该模型历史构成。/u);
  assert.doesNotMatch(render,/约 0/u);
});

test("trusted metered on a fresh verified primary window is the default point lens for cards and table", async () => {
  const h = harness(), d = fixture({windowMinutes:10080,remainingPercent:44,usedPercent:56});
  const sol = d.capacity.models[0];
  sol.metered = metered();
  sol.historyMix = historyMix();
  await h.request(d);
  assert.match(panel(h), /<select id="capacity-tariff"><option value="metered" selected>按模型估算<\/option><option value="mix">历史构成<\/option><option value="input">新输入等值<\/option><option value="cached">缓存输入等值<\/option><option value="output">输出等值<\/option><option value="all">全部费率范围<\/option><\/select>/u);
  assert.match(headline(h), /共用一份 7 天额度[\s\S]*只用 Sol 时剩余 Token/u);
  assert.match(headline(h), /GPT-6\.2 Sol[\s\S]*title="612,920,000" data-value="612920000" data-metered="true">约 6\.13 亿[\s\S]*title="1,393,000,000" data-value="1393000000" data-metered="true">约 13\.93 亿/u);
  assert.doesNotMatch(panel(h), /7\.12 亿|3\.12 亿|balance-mix-parts|取整条件范围|data-low=|data-high=/u);
  const solRow = rowMarkup(table(h), "gpt-6.2-sol");
  assert.match(solRow, /title="1,393,000,000" data-value="1393000000" data-metered="true">约 13\.93 亿/u);
  assert.match(solRow, /title="612,920,000" data-value="612920000" data-metered="true">约 6\.13 亿/u);
  assert.match(solRow, /oa-cap-basis"[^>]*>按模型校准<\/td>/u);
  assert.doesNotMatch(solRow, /balance-track|oa-cap-missing|data-low=|data-high=/u);
  const unknownRow = rowMarkup(table(h), "unknown-rate");
  assert.match(unknownRow, /未换算 Token[\s\S]*balance-no-history">暂无该模型历史构成。<\/span><\/td>/u);

  const key = "gpt-6.2-sol:balance-primary:预计剩余";
  const open = capacity.capacityTable(d,"",false,true,"metered","",new Set([key]));
  const disclosure = disclosureMarkup(open, key);
  assert.match(disclosure, / open>\s*<summary[\s\S]*balance-precision"><b>612,920,000 Token<\/b>/u);
  assert.match(disclosure, /每百万 Token 的 API 等值 \$1\.25 · 整轮等值 \$1,741\.25/u);
  assert.match(disclosure, /data-usd-per-million="1\.25" data-api-ref-round-usd="1741\.25"/u);
  assert.doesNotMatch(disclosure, /balance-mix-parts|取整条件范围|历史构成/u);
});

test("stale, conflicted, unverified or malformed metered rows fall back to the old history mix default", () => {
  const build = () => {
    const d = fixture({windowMinutes:10080,remainingPercent:44,usedPercent:56});
    d.capacity.models[0].historyMix = historyMix();
    d.capacity.models[0].metered = metered();
    return d;
  };
  assert.match(capacity.capacityTable(build(),"",false,true), /<option value="metered" selected>按模型估算<\/option>/u);
  const cases = [
    d => { d.window.freshness.state = "stale"; },
    d => { d.window.phase = "stale"; },
    d => { d.generatedAt = stamp(5000); },
    d => { d.window.windowMinutes = 300; },
    d => { d.window.limitId = "other"; },
    d => { d.capacity.models[0].metered.remainingTokens = 0; },
    d => { d.window.phase = "reset_pending"; },
    d => { d.window.phase = "no_window"; },
    d => { d.window.hasConflict = true; },
    d => { d.window.resetsAt = stamp(-1000); },
    d => { d.window.observedAt = stamp(-16*60000); },
    d => { d.generatedAt = stamp(-61000); },
    d => { d.window.windowName = "secondary"; },
    d => { d.window.accountKeySource = null; },
    d => { d.window.accountKey = "local"; },
    d => { d.window.remainingPercent = 43.5; },
    d => { d.capacity.models[0].metered.fullTokens = 0; },
    d => { d.capacity.models[0].metered.fullTokens = 1393000000.5; },
    d => { d.capacity.models[0].metered.fullTokens = Number.MAX_SAFE_INTEGER + 1; },
    d => { d.capacity.models[0].metered.fullTokens = "1393000000"; },
    d => { d.capacity.models[0].metered.remainingTokens = -1; },
    d => { d.capacity.models[0].metered.remainingTokens = 1393000001; },
    d => { d.capacity.models[0].metered.remainingTokens = 1.5; },
    d => { d.capacity.models[0].metered.remainingPercent = 44.6; },
    d => { d.capacity.models[0].metered.remainingPercent = NaN; },
    d => { d.capacity.models[0].metered.apiRefRoundUsd = 0; },
    d => { d.capacity.models[0].metered.apiRefRoundUsd = Infinity; },
    d => { d.capacity.models[0].metered.usdPerMillion = -1; },
    d => { d.capacity.models[0].metered.usdPerMillion = NaN; },
    d => { delete d.capacity.models[0].metered; },
  ];
  for (const mutate of cases) {
    const d = build();
    mutate(d);
    const render = capacity.capacityTable(d,"",false,true);
    assert.match(render, /<option value="mix" selected>历史构成<\/option>/u);
    assert.doesNotMatch(render, /按模型估算|value="metered"|data-metered="true"|612,920,000|1,393,000,000/u);
    assert.match(render, /data-value="312345678"/u);
  }
  const decimal = build();
  decimal.window.remainingPercent = 43.64;
  decimal.window.usedPercent = 56.36;
  decimal.capacity.models[0].metered.remainingPercent = 43.6;
  decimal.capacity.models[0].metered.remainingTokens = 607348000;
  assert.match(capacity.capacityTable(decimal,"",false,true), /<option value="metered" selected>按模型估算<\/option>/u);
  decimal.capacity.models[0].metered.remainingPercent = 43.7;
  assert.match(capacity.capacityTable(decimal,"",false,true), /<option value="mix" selected>历史构成<\/option>/u);
  const expired = capacity.capacityTable(build(),"容量读数过期",false,true);
  assert.doesNotMatch(expired, /按模型估算|value="metered"|data-metered="true"|612,920,000|data-value=/u);
});

test("metered keeps history mix and every tariff lens available for switching back", () => {
  const d = fixture({windowMinutes:10080,remainingPercent:44,usedPercent:56});
  const sol = d.capacity.models[0];
  sol.metered = metered();
  sol.historyMix = historyMix();
  const unit = (rate,n) => ({unitsPerMillion:rate, fullTokens:bounds(n,n+1), remainingTokens:bounds(n/2)});
  sol.byPrice = {input:unit(50,100),cached:unit(2.5,2000),output:unit(250,20)};
  const view = key => capacity.capacityTable(d,"",false,true,key);
  const initial = view();
  assert.match(initial, /value="metered" selected[\s\S]*?data-metered="true">约 6\.13 亿/u);
  assert.match(initial, /按模型校准/u);
  const mix = view("mix");
  assert.match(mix, /value="mix" selected/u);
  assert.match(mix, /title="712,345,678" data-value="712345678" data-low="690000000" data-high="740000000">约 7\.12 亿/u);
  assert.match(mix, /title="312,345,678" data-value="312345678" data-low="290000000" data-high="">约 3\.12 亿/u);
  assert.doesNotMatch(mix, /data-metered="true"|6\.13 亿|13\.93 亿/u);
  for (const [key, expected] of [["input",/100 – 101/u],["cached",/2,000 – 2,001/u],["output",/20 – 21/u]]) {
    const html = view(key);
    assert.match(html, new RegExp(`value="${key}" selected`,"u"));
    assert.match(html, expected);
    assert.doesNotMatch(html, /data-metered="true"|13\.93 亿/u);
  }
  assert.match(view("input"), /50 个套餐单位/u);
  assert.match(view("cached"), /2\.5 个套餐单位/u);
  assert.match(view("output"), /250 个套餐单位/u);
  const all = view("all");
  assert.match(all, /value="all" selected[\s\S]*?8,800,000 – 20,000,000/u);
  assert.doesNotMatch(all, /data-metered="true"|data-value=/u);
  assert.match(view("metered"), /value="metered" selected/u);
  assert.match(view("unknown"), /value="metered" selected/u);
});

test("zero metered remaining stays an exact zero point instead of missing or a range", async () => {
  const h = harness(), d = fixture({windowMinutes:10080,remainingPercent:0,usedPercent:100,phase:"exhausted"});
  const sol = d.capacity.models[0];
  sol.metered = metered({remainingTokens:0,remainingPercent:0});
  sol.historyMix = historyMix({remainingTokens:{value:5,low:0,high:5}});
  await h.request(d);
  assert.match(panel(h), /<option value="metered" selected>按模型估算<\/option>/u);
  assert.match(headline(h), /title="0" data-value="0" data-metered="true">0<\/strong>/u);
  assert.match(table(h), /data-quote="gpt-6\.2-sol:oa-cap-bound:剩余可用"[\s\S]*?title="0" data-value="0" data-metered="true">0<\/strong>/u);
  assert.match(table(h), /title="1,393,000,000" data-value="1393000000" data-metered="true">约 13\.93 亿/u);
  const solRow = rowMarkup(table(h), "gpt-6.2-sol");
  assert.doesNotMatch(solRow, /未换算 Token|约 0/u);
  assert.doesNotMatch(panel(h), /约 0(?:[^0-9]|$)/u);
  const key = "gpt-6.2-sol:balance-primary:预计剩余";
  const open = capacity.capacityTable(d,"",false,true,"metered","",new Set([key]));
  const disclosure = disclosureMarkup(open, key);
  assert.match(disclosure, / open>\s*<summary[^>]*><strong[^>]*title="0" data-value="0" data-metered="true">0<\/strong><\/summary>/u);
  assert.match(disclosure, /balance-precision"><b>0 Token<\/b>/u);
  assert.match(disclosure, /每百万 Token 的 API 等值 \$1\.25 · 整轮等值 \$1,741\.25/u);
  assert.doesNotMatch(disclosure, /balance-mix-parts|取整条件范围|data-value="5"/u);
});

test("metered rows without trusted evidence keep history composition or an explicit missing mark while others stay calibrated", async () => {
  const h = harness(), d = fixture({windowMinutes:10080,remainingPercent:44,usedPercent:56});
  const sol = d.capacity.models[0];
  sol.metered = metered();
  const astra = {modelId:"gpt-6.3-astra",basisText:"本窗价格条件界。",fullTokens:bounds(8800000,20000000),remainingTokens:bounds(4000000,null),
    historyMix:historyMix({fullTokens:{value:512345678,low:490000000,high:540000000},remainingTokens:{value:212345678,low:190000000,high:240000000}})};
  d.capacity.models.unshift(astra);
  const unknown = d.capacity.models.find(row => row.modelId === "unknown-rate");
  unknown.metered = metered({remainingPercent:45});
  d.models.unshift({modelId:"gpt-6.3-astra",label:"GPT-6.3 Astra"});
  await h.request(d);
  assert.match(panel(h), /<option value="metered" selected>按模型估算<\/option>/u);
  const rows = table(h);
  const astraRow = rowMarkup(rows,"gpt-6.3-astra");
  assert.match(astraRow, /title="512,345,678" data-value="512345678" data-low="490000000" data-high="540000000">约 5\.12 亿/u);
  assert.match(astraRow, /title="212,345,678" data-value="212345678" data-low="190000000" data-high="240000000">约 2\.12 亿/u);
  assert.match(astraRow, /balance-no-history">按历史构成<\/span>/u);
  assert.doesNotMatch(astraRow, /data-metered|balance-track|按模型校准/u);
  const solRow = rowMarkup(rows,"gpt-6.2-sol");
  assert.match(solRow, /title="1,393,000,000" data-value="1393000000" data-metered="true">约 13\.93 亿/u);
  assert.match(solRow, /按模型校准<\/td>/u);
  assert.doesNotMatch(solRow, /无分模型估算|balance-no-history|balance-track/u);
  const unknownRow = rowMarkup(rows,"unknown-rate");
  assert.match(unknownRow, /未换算 Token[\s\S]*balance-no-history">暂无该模型历史构成。<\/span>/u);
  assert.doesNotMatch(unknownRow, /data-metered|balance-track|按模型校准/u);
  const spot = headline(h);
  assert.match(spot, /GPT-6\.3 Astra[\s\S]*约 2\.12 亿[\s\S]*约 5\.12 亿[\s\S]*balance-history-note"><b class="balance-no-history">按历史构成<\/b>[\s\S]*GPT-6\.2 Sol[\s\S]*约 6\.13 亿[\s\S]*约 13\.93 亿/u);
  assert.match(spot, /只用 Astra 时剩余 Token[\s\S]*只用 Sol 时剩余 Token/u, "one limit, two ways to use it");
  const astraCard = spot.slice(spot.indexOf("GPT-6.3 Astra"), spot.indexOf("GPT-6.2 Sol"));
  assert.match(astraCard, /按历史构成/u);
  assert.doesNotMatch(astraCard, /data-metered="true"|6\.13 亿|13\.93 亿/u);
  const key = "gpt-6.3-astra:balance-primary:预计剩余";
  const open = capacity.capacityTable(d,"",false,true,"metered","",new Set([key]));
  const disclosure = disclosureMarkup(open, key);
  assert.match(disclosure, / open>\s*<summary[\s\S]*balance-precision"><b>212,345,678 Token<\/b>[\s\S]*balance-history-note"><b class="balance-no-history">按历史构成<\/b><\/div>[\s\S]*balance-mix-parts/u);
});

test("two top model cards use their own metered amounts and API equivalents", async () => {
  const h = harness(), d = fixture({windowMinutes:10080,remainingPercent:44,usedPercent:56});
  const sol = d.capacity.models[0];
  sol.metered = metered();
  sol.historyMix = historyMix();
  const astra = {modelId:"gpt-6.3-astra",basisText:"本窗价格条件界。",fullTokens:bounds(8800000,20000000),remainingTokens:bounds(4000000,null),
    historyMix:historyMix({fullTokens:{value:512345678,low:490000000,high:540000000},remainingTokens:{value:212345678,low:190000000,high:240000000}}),
    metered:metered({fullTokens:2250000000,remainingTokens:990000000,apiRefRoundUsd:4500,usdPerMillion:2})};
  d.capacity.models.unshift(astra);
  d.models.unshift({modelId:"gpt-6.3-astra",label:"GPT-6.3 Astra"});
  await h.request(d);
  const spot = headline(h);
  assert.match(spot, /GPT-6\.3 Astra[\s\S]*title="990,000,000" data-value="990000000" data-metered="true">约 9\.90 亿[\s\S]*title="2,250,000,000" data-value="2250000000" data-metered="true">约 22\.50 亿[\s\S]*GPT-6\.2 Sol[\s\S]*title="612,920,000" data-value="612920000" data-metered="true">约 6\.13 亿[\s\S]*title="1,393,000,000" data-value="1393000000" data-metered="true">约 13\.93 亿/u);
  assert.doesNotMatch(spot, /5\.12 亿|2\.12 亿|7\.12 亿|3\.12 亿/u);
  const rows = table(h);
  const astraRow = rowMarkup(rows,"gpt-6.3-astra"), solRow = rowMarkup(rows,"gpt-6.2-sol");
  assert.match(astraRow, /title="2,250,000,000" data-value="2250000000" data-metered="true">约 22\.50 亿[\s\S]*title="990,000,000" data-value="990000000" data-metered="true">约 9\.90 亿/u);
  assert.match(solRow, /title="1,393,000,000" data-value="1393000000" data-metered="true">约 13\.93 亿[\s\S]*title="612,920,000" data-value="612920000" data-metered="true">约 6\.13 亿/u);
  const open = capacity.capacityTable(d,"",false,true,"metered","",new Set([
    "gpt-6.3-astra:balance-primary:预计剩余","gpt-6.2-sol:balance-primary:预计剩余"]));
  const astraDetail = disclosureMarkup(open,"gpt-6.3-astra:balance-primary:预计剩余");
  const solDetail = disclosureMarkup(open,"gpt-6.2-sol:balance-primary:预计剩余");
  assert.match(astraDetail, /<b>990,000,000 Token<\/b>[\s\S]*每百万 Token 的 API 等值 \$2\.00 · 整轮等值 \$4,500\.00/u);
  assert.doesNotMatch(astraDetail, /\$1\.25|\$1,741\.25/u);
  assert.match(solDetail, /<b>612,920,000 Token<\/b>[\s\S]*每百万 Token 的 API 等值 \$1\.25 · 整轮等值 \$1,741\.25/u);
  assert.doesNotMatch(solDetail, /\$2\.00|\$4,500\.00/u);
});

test("a failed first capacity read without a snapshot reports failure and retry instead of waiting, then recovers to a real reading", async () => {
  // Fresh harness: no live official reading and no forecast snapshot yet.
  const h = harness();
  await h.fail(500);
  const failed = panel(h);
  assert.match(failed, /容量读取失败/u, "the failed first read must be reported");
  assert.match(h.node("#model-forecast-badge").className, /\bpartial\b/u, "keep the recovery link in the header");
  const retry = failed.match(/<button[^>]*data-retry-forecast[^>]*>/u);
  assert.ok(retry, "the failed first read must offer a retry control");
  assert.doesNotMatch(retry[0], /aria-disabled="true"/u, "retry must stay usable after the request settled");
  assert.doesNotMatch(failed, /等待官方读数|正在读取容量/u, "a failed read must not also claim to be waiting for or reading capacity");

  await h.request(fixture());
  assert.match(headline(h), /官方剩余 46%/u);
  assert.match(table(h), /8,800,000 – 20,000,000/u);
  assert.match(table(h), /≥ 4,000,000/u);
  assert.match(support(h), /data-copy-balance="27233\.7413390000"/u);
  assert.doesNotMatch(panel(h), /data-retry-forecast|容量读取失败|等待官方读数|正在读取容量/u, "a valid reading clears the failure, retry and waiting labels");
});

const rolloutFixture = () => fixture({
  windowKey:"pool-a-primary",accountKey:"scope-a",accountKeySource:"codex_account_id",
  plan:"pro",limitId:"codex",windowName:"primary",windowMinutes:300,
  observedAt:stamp(-2000),resetsAt:stamp(hour),remainingPercent:46,usedPercent:54,source:"codex_jsonl",
});
const anonymousRollout = lead => ({...lead,accountKey:null,accountKeySource:null});

test("confirmed rollout preview adopts only an identical self-verified response without rewriting the anonymous initial reading", () => {
  const d = rolloutFixture(), verified = ring(d.window);
  const response = {...verified, preview:d};
  const initial = {lead:anonymousRollout(verified.lead), remainingPercent:46};
  assert.deepEqual(
    [verified.lead.windowMinutes,verified.lead.limitId,verified.lead.planType,verified.lead.observedAt,
      verified.lead.resetsAt,verified.lead.usedPercent,verified.lead.source],
    [300,"codex","pro",stamp(-2000),stamp(hour),54,"codex_jsonl"]);
  assert.ok(capacity.previewCapacity(response, now), "the response is fresh, self-credentialed and usable");
  assert.equal(capacity.previewCapacity(initial, now), null, "the initial live object carries no preview");
  const snapshot = structuredClone(initial);
  const confirmed = capacity.confirmedRolloutPreview(initial, response, now);
  assert.ok(confirmed);
  assert.equal(confirmed.lead.accountKey, "scope-a");
  assert.equal(confirmed.lead.accountKeySource, "codex_account_id");
  assert.deepEqual(confirmed.lead, response.lead);
  assert.deepEqual(confirmed.preview, response.preview);
  assert.equal(confirmed.remainingPercent, response.remainingPercent);
  assert.deepEqual(initial, snapshot);
  assert.equal(initial.lead.accountKey, null);
  assert.equal(initial.lead.accountKeySource, null);
  assert.equal("preview" in initial, false);
});

test("confirmed rollout preview refuses mismatched, conflicting, expired, unowned or already-owned readings", () => {
  const baseline = () => {
    const d = rolloutFixture(), verified = ring(d.window);
    return {response:{...verified,preview:d}, initial:{lead:anonymousRollout(verified.lead), remainingPercent:46}};
  };
  const withPreview = (response, change) => {
    Object.assign(response.preview.window, change);
    Object.assign(response.preview.windows[0], change);
  };
  const rejects = (label, mutate) => {
    const {response, initial} = baseline();
    mutate(initial, response);
    const before = structuredClone(initial);
    assert.equal(capacity.confirmedRolloutPreview(initial, response, now), null, label);
    assert.deepEqual(initial, before, label + ": initial must stay untouched");
  };
  rejects("same percent and reset, different sampledAt", initial => { initial.lead.observedAt = stamp(-7000); });
  rejects("different fetch instant", initial => { initial.lead.fetchedAt = stamp(-3000); });
  rejects("only account source", initial => { initial.lead.accountKeySource = "codex_account_id"; });
  rejects("only account key", initial => { initial.lead.accountKey = "scope-b"; });
  rejects("existing preview", initial => { initial.preview = rolloutFixture(); });
  rejects("initial source differs", initial => { initial.lead.source = "codex_app_server_v2"; });
  rejects("response source differs", (initial, response) => { response.lead.source = "codex_app_server_v2"; });
  rejects("planType differs", initial => { initial.lead.planType = "plus"; });
  rejects("self-consistent response on another plan", (initial, response) => {
    response.lead.planType = "plus";
    withPreview(response, {plan:"plus"});
  });
  rejects("windowName differs", initial => { initial.lead.windowName = "secondary"; });
  rejects("windowMinutes differs", initial => { initial.lead.windowMinutes = 10080; });
  rejects("limitId differs", initial => { initial.lead.limitId = "other"; });
  rejects("self-consistent response on another window span", (initial, response) => {
    response.lead.windowMinutes = 10080;
    withPreview(response, {windowMinutes:10080});
  });
  rejects("remainingPercent differs", initial => {
    initial.remainingPercent = 45; initial.lead.remainingPercent = 45;
  });
  rejects("initial conflict", initial => { initial.lead.hasConflict = true; });
  rejects("response conflict", (initial, response) => { response.lead.hasConflict = true; });
  rejects("preview conflict", (initial, response) => { withPreview(response, {hasConflict:true}); });
  rejects("initial stale mark", initial => { initial.lead.isStale = true; });
  rejects("response last-good mark", (initial, response) => { response.lead.isLastGood = true; });
  rejects("preview not fresh", (initial, response) => { withPreview(response, {freshness:{state:"stale"}}); });
  rejects("identical but too old", (initial, response) => {
    initial.lead.observedAt = response.lead.observedAt = stamp(-16*60000);
    withPreview(response, {observedAt:stamp(-16*60000)});
  });
  rejects("reset already passed", (initial, response) => {
    initial.lead.resetsAt = response.lead.resetsAt = stamp(-1000);
    withPreview(response, {resetsAt:stamp(-1000)});
  });
  rejects("preview without account", (initial, response) => {
    withPreview(response, {accountKey:null, accountKeySource:null});
  });
  rejects("preview for another account", (initial, response) => {
    withPreview(response, {accountKey:"scope-b"});
  });
  rejects("initial already account-verified", initial => {
    initial.lead.accountKey = "scope-a"; initial.lead.accountKeySource = "codex_account_id";
  });
  rejects("initial already tied to another account", initial => {
    initial.lead.accountKey = "scope-b"; initial.lead.accountKeySource = "codex_account_id";
  });
});

test("a late account receipt follows one dashboard snapshot, including cached redraws only", () => {
  const observedAt = stamp(-20000);
  const d = fixture({observedAt});
  // QuotaWindowStatus does not expose a forecast window key or limit ID.
  const lead = {windowName:"primary",windowMinutes:300,planType:"pro",usedPercent:54,source:"codex_jsonl",
    observedAt,fetchedAt:observedAt,resetsAt:d.window.resetsAt,accountKey:"scope-a",accountKeySource:"codex_account_id"};
  const original = {lead:anonymousRollout(lead),remainingPercent:46,snapshotAt:stamp(-100)};
  const response = {lead,preview:d};
  assert.ok(capacity.confirmedRolloutPreview(original, response, now));
  const redraw = structuredClone(original);
  assert.equal(capacity.samePendingRollout(original, redraw, now), true);
  assert.equal(capacity.samePendingRollout(original, {...redraw,snapshotAt:stamp()}, now), false);
  for (const change of [{hasConflict:true},{observedAt:stamp(-19999)},{accountKey:"scope-b"},{usedPercent:52}])
    assert.equal(capacity.samePendingRollout(original, {...redraw,lead:{...redraw.lead,...change}}, now), false);
  assert.equal(capacity.samePendingRollout(original, redraw, now + 15 * 60000), false);
});

test("a conflicting forecast leaves the reading before it as the last one, never as current, and a newer reading recovers including zero", async () => {
  const weekly = (observedAt, overrides = {}) => fixture({
    windowKey: "pool-a-primary", accountKey: "scope-a", accountKeySource: "codex_account_id",
    plan: "pro", limitId: "codex", windowName: "primary", windowMinutes: 10080,
    observedAt, resetsAt: stamp(hour), ...overrides,
  });
  const sources = observedAt => ({ state: "fresh", sources: [{ source: "codex_app_server_v2", lastAt: observedAt }] });
  const live = (observedAt, remainingPercent, usedPercent) => {
    const window = weekly(observedAt, {
      remainingPercent, usedPercent, phase: remainingPercent === 0 ? "exhausted" : "active",
      freshness: sources(observedAt),
    }).window;
    return ring(window, remainingPercent);
  };
  const normalAt = (observedAt, remainingPercent, usedPercent, phase = "active") => {
    const data = weekly(observedAt, { remainingPercent, usedPercent, phase, freshness: sources(observedAt) });
    data.generatedAt = new Date(Date.parse(observedAt) + 1000).toISOString();
    return data;
  };
  const conflictAt = observedAt => {
    const data = weekly(observedAt, {
      hasConflict: true, phase: "conflict", remainingPercent: null, usedPercent: null,
      freshness: sources(observedAt),
    });
    data.generatedAt = new Date(Date.parse(observedAt) + 2000).toISOString();
    return data;
  };
  const T1 = stamp(-20000), T2 = stamp(-12000), T3 = stamp(-5000), T4 = stamp(-3000), T5 = stamp(-1500);
  const h = harness();

  // Control: this live lead is a usable current reading when there is no conflict.
  h.liveQuota.current = live(T1, 55, 45);
  await h.request(normalAt(T1, 55, 45));
  assert.match(headline(h), /官方剩余\s*55\s*%/u, "the fixture must render the live reading before conflict");

  const conflict = conflictAt(T2);
  await h.request(conflict);
  assert.equal(h.providerState.forecast, conflict);
  for (const oldAt of [T1, T2]) {
    h.liveQuota.current = live(oldAt, 55, 45);
    h.renderForecast();
    assert.doesNotMatch(headline(h), /官方剩余\s*[\d<]/u,
      "a live lead at or before the conflicting observation must not appear as current official remaining");
    assert.match(headline(h), /stroke:var\(--muted\)[\s\S]*上次剩余\s*55\s*%[\s\S]*等新读数/u,
      "the last undisputed reading stays, in grey and by its own name");
    assert.match(headline(h), /来源不一致/u, "the conflict must be visible");
    assert.doesNotMatch(panel(h), /等待官方读数/u, "a conflict is not a missing reading");
  }

  // A strictly newer same-account live reading (> T2) restores the display, including exact zero.
  for (const [observedAt, remainingPercent, usedPercent, expected] of [
    [T3, 46, 54, /官方剩余\s*46\s*%/u],
    [T4, 0, 100, /官方剩余\s*0\s*%/u],
  ]) {
    h.liveQuota.current = live(observedAt, remainingPercent, usedPercent);
    h.renderForecast();
    assert.match(headline(h), expected, "a newer same-account reading must recover");
    assert.doesNotMatch(headline(h), /剩余\s*55\s*%|官方剩余未报告|来源不一致|待核|等待官方读数/u,
      "the recovered reading replaces the stale ring and conflict state");
  }

  // A newer full reply (> T2) also recovers cleanly and keeps an observed zero exact.
  h.liveQuota.current = live(T5, 0, 100);
  await h.request(normalAt(T5, 0, 100, "exhausted"));
  assert.match(headline(h), /官方剩余\s*0\s*%/u);
  assert.doesNotMatch(panel(h), /官方剩余未报告|余量未报告|来源不一致|待核|等待官方读数/u);
});
