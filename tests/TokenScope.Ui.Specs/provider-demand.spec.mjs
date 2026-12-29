import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { runInNewContext } from "node:vm";
const web = new URL("../../src/TokenScope.App/wwwroot/", import.meta.url);
const src = await readFile(new URL("providers.js", web), "utf8");
const main = await readFile(new URL("app.js", web), "utf8");

test("the short chart legends retain their complete interpretation in expandable detail", async () => {
  const html = await readFile(new URL("index.html", web), "utf8");
  assert.match(html, /<summary id="quota-history-summary">[^]*?本机换窗表示重置时间推后、已用比例回落，账户未核实[^]*?不会断开官方曲线，也不计入账户重置。<\/p>\s*<\/details>/);
  assert.match(html, /<summary id="history-summary">[^]*?已确认无事件记 0。未观测断线[^]*?<\/details>/);
});
function part(start, stop) {
  const i = src.indexOf(start), j = src.indexOf(stop, i);
  assert.ok(i >= 0 && j > i);
  return src.slice(i, j);
}

test("a visible quota source owns the header while the legacy detail fetch is pending", () => {
  for (const brand of ["google", "anthropic"]) {
    const nodes = new Map();
    const $ = key => {
      if (!nodes.has(key)) nodes.set(key,{hidden:false, textContent:"读取中", dataset:{},lastElementChild:{},setAttribute(){}});
      return nodes.get(key);
    };
    const header = { asOf:"2026-12-20T15:25:00Z", refreshState:"ready", coverage:"complete" };
    let failure=false;
    const sync = runInNewContext(part("function syncSourceStatus(", "function controlsFor(")+"\nsyncSourceStatus", {
      $,activeGlanceView:brand,providerState:{ provider:brand==="google"?"t3":"claude" },formatClock:()=> "10:25",pageFigures:{current:null},
      glanceStore: {header:route=>route.includes(brand==="google"?"antigravity":"scheme-b")?header:null,
        outcome:()=>({status:failure?"failed":"accepted"})},
    });
    const badge = () => $("#provider-health").lastElementChild.textContent;
    sync();
    assert.equal($("#provider-freshness").textContent,"10:25");
    assert.doesNotMatch(badge(),/待确认|读取中|采集在线/);
    header.coverage="partial";sync();
    assert.match(badge(),/部分/);
    failure=true;sync();
    assert.match(badge(),/失败/);
    assert.match($("#provider-freshness").textContent,/上次/);
  }
});

test("opening OpenAI does not run lifetime reconciliation until its disclosure is expanded", async () => {
  const state = { provider: "codex", ledgerAttempt: 0 }, nodes = new Map();
  const $ = key => {
    if (!nodes.has(key)) nodes.set(key, { open: false });
    return nodes.get(key);
  };
  const requests = [];
  const read = runInNewContext(part("function ledgerTime(", "// -------------------------------------------------------- Codex capacity")
    + "\nrefreshLedgerChange", { $, providerState: state, document: { hidden: false }, viewMode: "full",
      known: Number.isFinite, number: String, escapeHtml: String,
      api: async path => { requests.push(path); return { schemaVersion: 1, activeLedgerGeneration: 2, explanation: "updated" }; } });
  await read();
  assert.equal(requests.length, 0);
  $("#ledger-details").open = true;
  await Promise.all([read(), read()]);
  assert.deepEqual(requests, ["/api/v1/codex/response-ledger/change"]);
  assert.match($("#ledger-change-body").innerHTML, /updated/);
  await read();
  assert.equal(requests.length, 1);
  await read(true);
  assert.equal(requests.length, 2);
});

// Opens OpenAI while its warm-up is still being answered. `at` stamps the answer to that warm-up.
async function openDuringWarmUp(at) {
  const sent = [], replies = [];
  const providerState = { provider: "overview", forecastRequest: 0, forecast: null, forecastLoading: false };
  const { prewarm, read } = runInNewContext("let lastCodexPrewarm, lastCodexRevision = -1;\n"
    + part("let forecastRead;", "async function refreshForecast(")
    + part("function forgetShown()", "// The service reads other accounts than before")
    + part("async function prewarmLegacyCodex()", "function scheduleHiddenGlance()")
    + "\n({ prewarm: prewarmLegacyCodex, read: readCodexForecast })", {
    providerState, document: { hidden: false }, readToken: () => "fixture", liveQuota: { current: null }, Date,
    glanceStore: { fence: () => ({ bootId: "one", scopeEpoch: 1, inputRevisions: { codex: 1 } }) },
    currentBalanceAvailable: () => false, verifiedAccount: () => null, forecastProblem: () => null,
    storeKey() {}, renderForecast() {}, window: { dispatchEvent() {} }, CustomEvent: class {},
    api: (path, options) => { sent.push([path, options?.headers?.["X-TokenScope-Prewarm"] ?? null]);
      return new Promise(resolve => { replies.push(resolve); }); },
  });
  const warm = prewarm();
  await new Promise(resolve => setImmediate(resolve));
  const opened = read();
  assert.deepEqual(sent, [["/api/v1/analytics/quota-forecast?provider=codex", "1"]], "Opening started a second read.");
  const warmed = { generatedAt: at() };
  replies[0](warmed);
  await warm;
  assert.equal(providerState.forecast, warmed);
  await new Promise(resolve => setImmediate(resolve));
  return { sent, replies, opened, warmed, read };
}

test("the OpenAI warm-up says nobody is looking yet, and a page opening meanwhile shares a forecast made for it", async () => {
  const { sent, opened, warmed, read } = await openDuringWarmUp(() => new Date().toISOString());
  assert.equal(await opened, warmed);
  assert.equal(sent.length, 1, "The shared forecast was read twice.");
  void read();
  assert.equal(sent[1][1], null, "The page's own read must ask for the newest commit.");
});

test("a page being opened never settles for the forecast a warm-up took from before it was asked", async () => {
  const { sent, replies, opened } = await openDuringWarmUp(() => new Date(Date.now() - 45_000).toISOString());
  assert.deepEqual(sent.map(([, prewarm]) => prewarm), ["1", null], "The older forecast was accepted for the page.");
  const current = { generatedAt: new Date().toISOString() };
  replies[1](current);
  assert.equal(await opened, current);
});

test("the capacity tiles start before the slow catalog, even when sessions are visible", async () => {
  const calls = [];
  let finish, finishCapacity;
  const capacity = new Promise(resolve => { finishCapacity = resolve; });
  const catalog = new Promise(resolve => { finish = resolve; });
  const noop = () => {};
  const state = { auxiliarySliceLastAttempt:{}, auxiliarySliceLastSuccess:{}, cacheProvenance:{},
    sessionCatalogRevision:0, sessionTitleRefreshRevision:0, auxiliaryHistoryRevision:0 };
  const refresh = runInNewContext(main.slice(main.indexOf("async function refreshAuxiliary("),
    main.indexOf("function scheduleLowPriorityAuxiliary(")) + "\nrefreshAuxiliary", {
    state, document:{hidden:false}, token:"test", dashboardCardIsVisible:k=>["usage-summary","sessions"].includes(k),
    auxiliarySliceIsDue:()=>true, sessionCatalogPath:()=>"/sessions", sessionTitleRefreshPending:()=>false,
    renderUsageCapacityEstimate:noop, acceptUsageSummary:noop, renderSessionView:noop, saveLastGoodDashboardSlice:noop,
    usageAnalyticsSnapshotDate:()=>null, applySessionCatalogPage:noop, acknowledgeSessionTitleRefresh:noop,
    scheduleLowPriorityAuxiliary:noop, apiRequestWasAborted:()=>false, scheduleSessionTitleRefresh:noop,
    nearDashboardPanel:()=>true, $:()=>({}), api:async path=>{
      calls.push(path);
      if (path.endsWith("/capacity")) return capacity;
      return path==="/sessions"?catalog:{};
    }
  });
  const pending = refresh();
  await new Promise(resolve=>setImmediate(resolve));
  assert.ok(calls.includes("/api/v1/usage/capacity"), calls.join(","));
  assert.ok(!calls.includes("/sessions"), "the two heavy reads cannot overlap");
  finishCapacity({});
  finish({});
  await pending;
  assert.ok(calls.includes("/sessions"));
});

test("a scope change ends both current readings and rejects a previous live reply even when hidden", async () => {
  const state = { quotaScopeRevision:0, refreshRevision:0, cacheProvenance:{}, telemetrySliceDirty:{},
    overview:{codex:{quotaAssessment:{lead:{usedPercent:59}},totalIndexedTokens:17}},
    capacityPreview:{}, usageCapacity:{}, measuredCapacity:{} };
  const refresh = main.slice(main.indexOf("async function refresh({"),main.indexOf("async function refreshAuxiliary("));
  const handler = main.slice(main.indexOf('window.addEventListener("tokenscope:quota-scope-changed"'),
    main.indexOf("function renderUsageAnalytics()"));
  let changed, finish, visible = 0;
  const document = { hidden: false }, persisted = [];
  const run = runInNewContext(refresh + "\n" + handler + "\nrefresh", {
    state, token:"fixture", document, AbortController, clearTimeout, setTimeout(){},
    window:{ addEventListener(name,fn){assert.equal(name,"tokenscope:quota-scope-changed");changed=fn;} },
    api: route => route.endsWith("/processes") ? Promise.resolve({}) : new Promise(done=>{finish=done;}),
    renderLiveOverview(){visible++;},renderQuota(){},renderUsageCapacityEstimate(){},
    renderStaleDashboardBlocker(){},renderProcesses(){},dashboardCardIsVisible:()=>false,
    scheduleRefresh(){}, scheduleTelemetrySliceRefresh(){}, saveLastGoodDashboardSlice:(name)=>persisted.push(name)
  });
  const pending = run({foreground:true,deferAuxiliary:true});
  document.hidden=true;
  changed();
  finish({codex:{quotaAssessment:{lead:{usedPercent:99}}},capacityPreview:{window:{}}});
  await pending;
  assert.equal(state.overview.codex.quotaAssessment,null);
  assert.equal(state.overview.codex.totalIndexedTokens,17);
  assert.equal(state.measuredCapacity,null);
  assert.equal(state.capacityPreview,null);
  assert.equal(state.usageCapacity,null);
  assert.equal(visible,0);
  assert.ok(!persisted.includes("overview"));
  document.hidden=false;
  const next=run({foreground:true,deferAuxiliary:true});
  finish({codex:{quotaAssessment:{lead:{usedPercent:12}}}});
  await next;
  assert.equal(state.overview.codex.quotaAssessment.lead.usedPercent,12);
  assert.equal(visible,1);
});

test("offscreen analytics stay ready for scrolling without competing with the first screen", () => {
  let top = 3500;
  const state = {};
  const node = {getClientRects:()=>[{}], getBoundingClientRect:()=>({top, bottom:top+500})};
  const read = runInNewContext(main.slice(main.indexOf("function advancedAnalyticsRunwayPath("),
    main.indexOf("function scheduleVisibleAnalysisRefresh(")) + "\nadvancedAnalyticsVisibleCards", {
    dashboardCardIsVisible:()=>true, $:()=>node, view:"full", state, window:{innerHeight:900}, IntersectionObserver: class {},
  });
  assert.deepEqual({...read()},{flow:false,runway:false});
  top = 1050;
  assert.deepEqual({...read()},{flow:true,runway:true});
  state.nearPanels = new Set();
  top = 0;
  assert.deepEqual({...read()},{flow:false,runway:false}, "unpositioned panels do not start work");
  state.nearPanels.add("#capacity-details");
  assert.deepEqual({...read()},{flow:false,runway:true});
});

test("the focus report of a restored window does not abort the refresh its visibility report sent", () => {
  const start = main.indexOf("function resumeDashboardFromForeground()");
  const source = main.slice(start, main.indexOf("let codexGlanceBridge;", start));
  const state = { foregroundRefreshRunning: false, foregroundRefreshQueued: false, lastForegroundResumeAt: 0 };
  const log = [], on = {};
  const page = { hidden: false, addEventListener(type, run) { on[type] = run; } };
  let clock = 1000, timer;
  runInNewContext(source, {
    state, token: "fixture", document: page, window: page, Date: { now: () => clock },
    scheduleSlowAnalyticsAgeRefresh() {}, prepareSlowAnalyticsForVisibleResume() {}, stopPageActivity() {},
    clearTimeout() {}, setTimeout: fn => { timer = fn; return 1; }, writeLastGoodDashboardSlices() {},
    abortPageApiRequests() { log.push("abort"); },
    runForegroundRefresh() { state.foregroundRefreshRunning = true; log.push("refresh"); },
  });
  on.visibilitychange();
  timer();
  clock += 40;
  on.focus();
  assert.deepEqual(log, ["refresh"]);
  assert.equal(state.foregroundRefreshQueued, false);

  // Hidden in between, the page has closed its event stream, so this return needs a pass of its own.
  page.hidden = true;
  on.visibilitychange();
  page.hidden = false;
  clock += 40;
  on.visibilitychange();
  clock += 5;
  on.focus();
  assert.deepEqual(log, ["refresh", "abort"]);
  assert.equal(state.foregroundRefreshQueued, true);

  clock += 200;
  on.focus();
  assert.deepEqual(log, ["refresh", "abort", "abort"], "A later return still replaces a refresh that hangs.");
});

test("the first follow-up of a running overview rebuild is sent at once; other routes keep their pause", () => {
  const source = "let glanceRefreshTimer;\n" + part("const readsOverview =", "function viewRoutes(") + part("const glancePending =", "async function revalidateGlance(");
  const delay = (view, header, backoff = 0, routes = ["/api/v1/claude/scheme-b"], others = {}, outcome = null) => {
    let seen;
    runInNewContext(source + "\nscheduleGlanceRefresh()", {
      clearTimeout() {}, setTimeout(run, wait) { seen = wait; }, glanceReady: () => true, activeGlanceView: view, Date,
      document: { hidden: false }, overviewRoute: "/api/v1/overview/bootstrap", viewRoutes: () => routes,
      glanceStore: { header: route => others[route] ?? header, outcome: () => outcome && { status: outcome } }, glanceRouteTimes: new Map([[view, { backoff }]]),
    });
    return seen;
  };
  const running = { refreshPending: true, refreshState: "refreshing" };
  assert.deepEqual([0, 1, 2, 3, 4, 5].map(step => delay("overview", running, step)), [0, 1000, 2000, 4000, 8000, 15000]);
  assert.equal(delay("anthropic", running), 500);
  assert.equal(delay("overview", { refreshPending: true, refreshState: "failed" }), 500, "The service does not hold this one.");
  // A supplier's page also draws parts of the overview packet. After a start or a change of accounts its first one is empty.
  const both = ["/api/v1/claude/scheme-b", "/api/v1/overview/bootstrap"], ready = { refreshPending: false, refreshState: "ready", validUntil: null };
  assert.equal(delay("anthropic", ready, 0, both), 60000);
  assert.equal(delay("anthropic", ready, 0, both, { "/api/v1/overview/bootstrap": running }), 0);
  assert.equal(delay("anthropic", ready, 3, both, { "/api/v1/overview/bootstrap": running }), 4000);
  // The page was opened while the service was starting: its first request found nobody there.
  assert.deepEqual([0, 1, 2, 3, 4, 5].map(step => delay("overview", null, step, [], {}, "failed")), [500, 1000, 2000, 4000, 8000, 15000]);
  assert.equal(delay("overview", null, 0, [], {}, "unavailable"), 15000, "This service does not have it.");
  assert.equal(delay("overview", ready, 0, [], {}, "failed"), 15000, "What it had stays on screen, so there is no hurry.");
});

test("a request under way sets the next one itself, and nobody else keeps asking until then", async () => {
  let scheduled = 0, finish;
  const revalidate = runInNewContext(part("const glancePending =", "function scheduleGlanceRefresh()")
    + part("async function revalidateGlance(", "function prefetchGlance(") + "\nrevalidateGlance", {
      document: { hidden: false }, suppliers: { overview: {} }, activeGlanceView: "overview", glanceReady: () => true, glanceWarmDone: true,
      overviewRoute: "/api/v1/overview/bootstrap", viewRoutes: () => [], glanceRouteTimes: new Map(), scheduleGlanceRefresh() { scheduled++; },
      lastCodexRevision: 9, glanceStore: { header: () => null, outcome: () => null, fence: () => null, revalidate: () => new Promise(done => { finish = done; }) },
    });
  const first = revalidate("overview", "scheduled");
  for (let i = 0; i < 5; i++) await revalidate("overview", "scheduled");
  assert.equal(scheduled, 0);
  finish([]);
  await first;
  assert.equal(scheduled, 1);
});

test("a service that never answers is asked at longer and longer intervals", async () => {
  const times = new Map(), steps = [];
  const revalidate = runInNewContext(part("const glancePending =", "function scheduleGlanceRefresh()")
    + part("async function revalidateGlance(", "function prefetchGlance(") + "\nrevalidateGlance", {
      document: { hidden: false }, suppliers: { overview: {} }, activeGlanceView: "overview", glanceReady: () => true, glanceWarmDone: true,
      overviewRoute: "/api/v1/overview/bootstrap", viewRoutes: () => [], glanceRouteTimes: times, scheduleGlanceRefresh() { steps.push(times.get("overview").backoff); },
      lastCodexRevision: 9, glanceStore: { header: () => null, outcome: () => ({ status: "failed" }), fence: () => null, revalidate: async () => [] },
    });
  for (let i = 0; i < 8; i++) await revalidate("overview", "scheduled");
  assert.deepEqual(steps, [0, 1, 2, 3, 4, 5, 5, 5]);
});

test("a restored window reads ahead for the OpenAI page only once it has stayed open longer than a glance", async () => {
  const on = {}, listeners = { addEventListener(type, run) { on[type] = run; } };
  let clock = 1_000_000, ahead = 0, answered;
  const { restore, poll } = runInNewContext(
    part('document.addEventListener("visibilitychange", () => {', "export function glanceStats()")
    + part("const glancePending =", "function scheduleGlanceRefresh()") + part("async function revalidateGlance(", "function prefetchGlance(")
    + "\nglanceWarmDone = true;\n({ restore: hidden => { document.hidden = hidden; }, poll: () => revalidateGlance('overview', 'scheduled') })", {
      document: { hidden: false, ...listeners }, window: { addEventListener() {} }, Date: { now: () => clock },
      clearTimeout() {}, setTimeout() {}, stopOpeningCheck() {}, scheduleHiddenGlance() {}, scheduleGlanceRefresh() {},
      suppliers: { overview: {} }, activeGlanceView: "overview", glanceReady: () => true, viewRoutes: () => [],
      providerState: { provider: "overview" }, glancePrewarmPlan: {}, prewarmLegacyCodex() { ahead++; },
      keepLastLook() {},
      glanceStore: { header: () => ({ refreshPending: false }), fence: () => ({ inputRevisions: { codex: 5 } }), figures: { tick() {} }, schedulePrewarm() {},
        revalidate: () => { answered = Promise.resolve([]); return answered; } },
    });
  const settle = () => new Promise(resolve => setImmediate(resolve));
  // Open for a long time already: as before.
  clock += 60_000;
  await poll();
  assert.equal(ahead, 1);
  for (const away of [20_000, 6 * 60_000]) {
    restore(true); on.visibilitychange();
    clock += away;
    restore(false); on.visibilitychange();
    await settle();
    assert.ok(answered, "The overview itself is asked for at once.");
    for (const step of [2_500, 2_500, 2_900]) { clock += step; await poll(); }
    assert.equal(ahead, 1, "A glance of 7.9 seconds started a read for a page nobody opened.");
  }
  clock += 100;
  await poll();
  assert.equal(ahead, 2, "Someone who stays gets the page read ahead as before.");
});

test("the last look is kept when the page closes, and rarely when it is only hidden", () => {
  const on = {}, saved = [], timers = [];
  let clock = 1_000_000;
  const document = { hidden: false, addEventListener(type, run) { on[type] = run; } };
  const keep = runInNewContext(part('document.addEventListener("visibilitychange", () => {', "// A window that was visible but not focused")
    + part("let lookKeptAt = -Infinity;", "function initializeGlance()") + "\nkeepLastLook", {
      document, Date: { now: () => clock }, clearTimeout() {}, stopOpeningCheck() {}, glanceRefreshTimer: 0, glanceHiddenTimer: 0, timers,
      shownAt: 0, glanceWarmDone: true, activeGlanceView: "overview", glanceReady: () => false, providerState: {},
      glanceStore: { figures: { tick() {} }, save: () => saved.push("packets") }, lastReplies: { save: () => saved.push("replies") },
    });
  const glance = away => {
    document.hidden = true; on.visibilitychange();
    clock += away;
    document.hidden = false; on.visibilitychange();
  };
  glance(20_000);
  assert.deepEqual(saved.splice(0), ["packets", "replies"], "A page that is never closed properly still leaves something.");
  for (let i = 0; i < 20; i++) glance(20_000);
  assert.deepEqual(saved, [], "Everything is still in memory; short looks write nothing.");
  clock += 4 * 60_000;
  glance(0);
  assert.deepEqual(saved.splice(0), ["packets", "replies"]);
  keep(true);
  assert.deepEqual(saved.splice(0), ["packets", "replies"], "Closing always does.");
});

test("OpenAI chart data kept for a later tab switch does not repaint the overview", async () => {
  let wants;
  const attach = runInNewContext(part("async function attachGlanceView(", "function initializeGlance()") + "\nattachGlanceView", {
    switchRoot: () => ({}), glanceViews: new Map(), activeGlanceView: null, glanceShell: {},
    glanceStore: { subscribe(id, filter) { wants = poolScope => filter({ key: { provider: "openai", poolScope } }); } },
  });
  await attach("overview", async () => () => ({ render() {}, activate() {} }), {});
  assert.deepEqual(["legacy:historySeries", "legacy:quotaHistory", "pool:primary", "usage"].map(wants), [false, false, true, true]);
});

test("a partial DeepSeek reading and a cold first request are not reported as healthy totals or hard failures", () => {
  let state = "loading";
  const header = { asOf:"2026-12-20T12:00:00Z", refreshState:"refreshing", refreshPending:true, coverage:"unavailable", reasons:[] };
  const nodes=new Map();
  const $=key=>{
    if(!nodes.has(key))nodes.set(key,{dataset:{},lastElementChild:{},attrs:{},getAttribute(n){return this.attrs[n]},setAttribute(n,v){this.attrs[n]=v},
      get title(){return this.attrs.title},set title(v){this.attrs.title=v},removeAttribute(n){delete this.attrs[n]}});
    return nodes.get(key);
  };
  let days="";
  const root={dataset:{get countState(){return state},get countPeriod(){return days}}};
  const sync=runInNewContext(part("function syncOverviewStatus(", "function viewRoutes(")+"\nsyncOverviewStatus", {
    $,activeGlanceView:"deepseek",providerState:{provider:"deepseek"},overviewRoute:"/api/v1/overview/bootstrap",
    formatClock:()=>"12:00",glanceStore:{header:()=>header,outcome:()=>({status:"accepted"})},
    switchRoot:()=>root,overviewReasonLabels:{}
  });
  const mark=()=>{sync();return $("#provider-health").lastElementChild.textContent};
  $("#provider-reading").title = "额度快照";
  assert.doesNotMatch(mark(),/失败|不可用|实时监测/u);
  assert.equal($("#provider-reading").getAttribute("title"), undefined, "remove the previous provider's native tooltip");
  header.coverage="complete";header.refreshState="ready";header.refreshPending=false;
  state="partial";assert.match(mark(),/部分/u);
  days="昨日";assert.equal(mark(),"昨日部分用量");
  state="ready";days="今日";assert.equal(mark(),"今日已核");
  state="missing";assert.match(mark(),/缺|没有/u);
  state="previous";assert.match(mark(),/上次/u);
  state="ready";assert.match(mark(),/已核/u);
  header.refreshPending=true;
  assert.match(mark(),/已核/u);
  assert.match($("#provider-health").className,/healthy/u);
  assert.match($("#provider-reading").getAttribute("aria-label"),/后台核对/u);
  state="failed";assert.match(mark(),/失败/u);
  assert.match($("#provider-reading").getAttribute("aria-label"),/DeepSeek/u);
});

test("topbar source status turns orange immediately when pageFigures ticks a reading from current to last without redundant DOM writes", async () => {
  const { claudeGaps, createQuotaFigures, googleGaps, partialWhy } = await import("../../src/TokenScope.App/wwwroot/quota-figures.js");
  const start = Date.parse("2026-12-22T12:00:00Z");
  const iso = m => new Date(start + m * 60000).toISOString();
  let now = start, timer = null;
  const figures = createQuotaFigures({
    now: () => now,
    setTimer: (fn, ms) => { timer = { fn, due: now + ms }; return timer; },
    clearTimer: () => { timer = null; },
  });
  const subscribeSnippet = part("figures.subscribe(ids => {", "window.addEventListener(\"tokenscope:quota\"");

  for (const brand of ["anthropic", "google"]) {
    const writes = { title: 0, className: 0, aria: 0, text: 0, href: 0 };
    const nodes = new Map();
    const makeNode = () => {
      const attrs = {};
      let _title = "", _className = "", _text = "读取中", _href = "";
      return {
        hidden: false, dataset: {},
        lastElementChild: {
          get textContent() { return _text; },
          set textContent(v) { writes.text++; _text = v; },
        },
        get textContent() { return _text; },
        set textContent(v) { writes.text++; _text = v; },
        get title() { return _title; },
        set title(v) { writes.title++; _title = v; },
        get className() { return _className; },
        set className(v) { writes.className++; _className = v; },
        get href() { return _href; },
        set href(v) { writes.href++; _href = v; attrs.href = v; },
        getAttribute(name) { return attrs[name]; },
        setAttribute(name, value) { if (name === "aria-label") writes.aria++; attrs[name] = value; },
      };
    };
    const $ = key => { if (!nodes.has(key)) nodes.set(key, makeNode()); return nodes.get(key); };
    const header = { asOf: iso(0), refreshState: "ready", coverage: "complete", reasons: [] };
    const pageFigures = { current: figures };
    const ctx = {
      $, activeGlanceView: brand, providerState: { provider: brand === "google" ? "t3" : "claude" },
      formatClock: () => "12:00", pageFigures, claudeGaps, googleGaps, partialWhy,
      t3Glance: { glanceReason: c => c }, Date,
      glanceStore: {
        header: route => route.includes(brand === "google" ? "antigravity" : "scheme-b") ? header : null,
        outcome: () => ({ status: "accepted" }),
      },
      figures, lastReplies: { put() {} }, window: { dispatchEvent() {} }, Event,
      renderForecast() {}, claudePoolsDrawn: null, renderClaudePools() {}, claudeForecast: null, t3Dashboard: null,
    };
    const sync = runInNewContext(
      part("function syncSourceStatus(", "function controlsFor(") + "\n" + subscribeSnippet + "\nsyncSourceStatus",
      ctx,
    );
    const initial = brand === "google"
      ? [{ id: "google.gemini.7d", provider: "google", slot: "gemini", minutes: 10080, left: 66.8, readAt: iso(0), staleAt: iso(15), resetsAt: iso(120), hold: null }]
      : [{ id: "claude.personal.7d", provider: "anthropic", slot: "personal", minutes: 10080, left: 61.4, readAt: iso(0), staleAt: iso(15), resetsAt: iso(120), hold: null }];
    now = start;
    figures.take(initial, brand + "/1");
    sync();
    assert.equal($("#provider-health").className, "status-pill healthy");
    assert.equal($("#provider-health").lastElementChild.textContent, "快照已更新");

    // A no-op re-sync must not rewrite DOM properties.
    const snapshotWrites = { ...writes };
    sync();
    assert.deepEqual(writes, snapshotWrites, `${brand}: unchanged syncSourceStatus must not rewrite DOM`);

    // Advance 15 minutes so figures.tick() ages current -> last without any new server packet.
    now = start + 15 * 60000;
    figures.tick();
    assert.equal($("#provider-health").className, "status-pill degraded", `${brand}: topbar must turn orange on tick aging`);
    assert.match($("#provider-health").lastElementChild.textContent, /缺新的 7 天额度读数/);
    figures.dispose();
  }
});

test("English topbar syncSourceStatus skips redundant title, aria-label, and text writes after translation settles", async () => {
  const { claudeGaps, createQuotaFigures, googleGaps, partialWhy } = await import("../../src/TokenScope.App/wwwroot/quota-figures.js");
  const start = Date.parse("2026-12-22T12:00:00Z");
  const iso = m => new Date(start + m * 60000).toISOString();
  const figures = createQuotaFigures({ now: () => start, setTimer: () => 1, clearTimer() {} });
  const writes = { title: 0, className: 0, aria: 0, text: 0, href: 0 };
  const originals = new WeakMap();
  const attrOriginals = new WeakMap();
  const translate = text => `[EN] ${text}`;
  const makeNode = () => {
    const attrs = {};
    let _className = "", _text = "读取中", _childText = "读取中", _href = "";
    const node = {
      hidden: false, dataset: {},
      get textContent() { return _text; },
      set textContent(v) { writes.text++; _text = v; },
      get title() { return attrs.title ?? ""; },
      set title(v) { writes.title++; attrs.title = v; },
      get className() { return _className; },
      set className(v) { writes.className++; _className = v; },
      get href() { return _href; },
      set href(v) { writes.href++; _href = v; attrs.href = v; },
      getAttribute(name) { return attrs[name] ?? null; },
      setAttribute(name, value) { if (name === "aria-label") writes.aria++; attrs[name] = value; },
    };
    node.lastElementChild = {
      get textContent() { return _childText; },
      set textContent(v) { writes.text++; _childText = v; },
    };
    return node;
  };
  const nodes = new Map();
  const $ = key => { if (!nodes.has(key)) nodes.set(key, makeNode()); return nodes.get(key); };
  const flushEnglish = () => {
    for (const node of nodes.values()) {
      const link = node;
      for (const attr of ["title", "aria-label"]) {
        const cur = link.getAttribute(attr);
        if (cur && !cur.startsWith("[EN] ")) {
          const t = translate(cur);
          let map = attrOriginals.get(link);
          if (!map) attrOriginals.set(link, map = new Map());
          map.set(attr, { orig: cur, lastTranslated: t });
          if (attr === "title") link.title = t;
          else link.setAttribute(attr, t);
        }
      }
      for (const target of [node, node.lastElementChild]) {
        const cur = target.textContent;
        if (cur && !cur.startsWith("[EN] ")) {
          const t = translate(cur);
          originals.set(target, { orig: cur, lastTranslated: t });
          target.textContent = t;
        }
      }
    }
  };
  const i18n = {
    sourceText(el) {
      const rec = originals.get(el);
      return rec && el.textContent === rec.lastTranslated ? rec.orig : el.textContent;
    },
    sourceAttr(el, attr) {
      const cur = el?.getAttribute?.(attr);
      const rec = attrOriginals.get(el)?.get(attr);
      return rec && cur === rec.lastTranslated ? rec.orig : cur;
    },
  };
  const header = { asOf: iso(0), refreshState: "ready", coverage: "complete", reasons: [] };
  const sync = runInNewContext(part("function syncSourceStatus(", "function controlsFor(") + "\nsyncSourceStatus", {
    $, activeGlanceView: "anthropic", providerState: { provider: "claude" }, formatClock: () => "12:00",
    pageFigures: { current: figures }, claudeGaps, googleGaps, partialWhy, t3Glance: { glanceReason: c => c }, Date,
    glanceStore: { header: route => route.includes("scheme-b") ? header : null, outcome: () => ({ status: "accepted" }) },
    globalThis: { __tsI18n: i18n },
  });
  figures.take([{ id: "claude.personal.7d", provider: "anthropic", slot: "personal", minutes: 10080, left: 61.4, readAt: iso(0), staleAt: iso(15), resetsAt: iso(120), hold: null }], "anthropic/1");
  sync();
  flushEnglish();
  assert.match($("#provider-reading").title, /^\[EN\] /);
  assert.match($("#provider-reading").getAttribute("aria-label"), /^\[EN\] /);
  const settled = { ...writes };
  sync();
  assert.deepEqual(writes, settled, "Unchanged English topbar sync must not rewrite title, aria-label, or text");
  figures.dispose();
});
