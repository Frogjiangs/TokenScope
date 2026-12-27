// The usage card, the list of quota windows and the badges of the process and history cards keep what they have
// shown. Their numbers come with several answers; one that is late, fails or lacks a part takes none of them away.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { runInNewContext } from "node:vm";
import { previewResetMatches } from "../../src/TokenScope.App/wwwroot/openai-capacity.js";
import { resetLabel } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import * as quota from "../../src/TokenScope.App/wwwroot/quota-figures.js";

const app = await readFile(new URL("../../src/TokenScope.App/wwwroot/app.js", import.meta.url), "utf8");
function cut(from, to) {
  const a = app.indexOf(from), b = app.indexOf(to, a);
  assert.ok(a >= 0 && b > a, from);
  return app.slice(a, b);
}
const source = [
  cut("const quotaSourceLabels = Object.freeze({", "function speedSampleHasTiming("),
  cut("function renderProcesses()", "function renderSessionCatalogControls("),
  cut('window.addEventListener("tokenscope:quota-scope-changed"', "function renderUsageAnalytics()"),
  cut("function chartNiceScale(", "function formatHistoryTime("),
  cut("function tokenFlowTimeCoverageState(", "function renderDimension("),
  cut("function historyBackfillStatusFacts(", "\n}") + "\n}",
].join("\n");

const minute = 60000, hour = 60 * minute, noon = Date.parse("2026-12-21T17:00:00Z");
const finished = { cycles: 6, medianTokens: 3078000000 };

function page() {
  let now = noon, scopeChanged;
  const iso = (delta = 0) => new Date(now + delta).toISOString();
  class Clock extends Date {
    constructor(...at) { super(...(at.length ? at : [now])); }
    static now() { return now; }
  }
  const nodes = new Map(), timers = [];
  const node = name => nodes.get(name) ?? nodes.set(name, { textContent: "", innerHTML: "", title: "", className: "", style: {}, dataset: {},
    offsetWidth: 100, flags: {}, classList: { toggle(flag, on) { nodes.get(name).flags[flag] = on; }, add() {}, remove() {}, contains: () => true },
    setAttribute() {}, removeAttribute() {}, querySelector: child => node(name + " " + child),
    getBoundingClientRect: () => ({ left: 0, top: 0, width: 900, height: 260 }) }).get(name);
  const state = { cacheProvenance: {}, accountingMode: "exact", quotaScopeRevision: 0, historyPlot: null };
  const run = runInNewContext(source + "\n({ renderQuota, renderUsageCapacityEstimate, renderProcesses, renderHistory })", { ...quota,
    state, $: node, $$: () => [], Date: Clock, Event, view: "full", liveQuota: { current: null },
    document: { hidden: true, getElementById: () => null },
    window: { dispatchEvent() {}, addEventListener(name, listener) { scopeChanged = listener; } },
    setTimeout: (work, ms) => timers.push({ at: now + ms, work }), refresh() {}, renderLiveReadStatus() {},
    previewResetMatches: (lead, preview) => previewResetMatches(lead, preview, now), resetLabel, escapeHtml: String,
    nonBlank: value => value?.trim?.() || null, formatInteger: String, integer: { format: String }, formatBytes: String,
    formatCapacityTokens: value => (value / 1e8).toFixed(2) + " 亿",
    formatProgressPercent: value => value.toFixed(1) + "%", formatHistoryTime: String, formatRelative: () => "刚刚",
    usageAnalyticsSnapshotDate: snapshot => Number.isFinite(Date.parse(snapshot?.generatedAt)) ? new Date(snapshot.generatedAt) : null,
    lastSuccessLabel: value => value ? value.toLocaleTimeString("zh-CN") : "未知",
    historyGeometry: { width: 900, height: 260, left: 0, right: 900, top: 12, bottom: 218 }, renderHistoryAxis() {},
    selectedHistoryRange: () => ({ key: "24", label: "24 小时", hours: 24, bucketMinutes: 5 }), historyRangeRequestKey: () => "24",
  });
  const draw = () => { run.renderQuota(state.overview?.codex); run.renderUsageCapacityEstimate(); };
  const tile = key => ["span", "strong", "small"].map(part => node(`[data-capacity-metric="${key}"] ${part}`).textContent);
  const end = noon + 3 * 24 * hour;
  const reading = (used, change = {}) => ({ windowName: "primary", windowMinutes: 10080, limitId: "codex", planType: "pro", usedPercent: used,
    source: "codex_app_server_v2", observedAt: iso(-1000), fetchedAt: iso(), resetsAt: new Date(end).toISOString(),
    accountKey: "a", accountKeySource: "codex_account_id", isStale: false, isLastGood: false, hasConflict: false, ...change });
  return {
    state, node, iso, reading, end, draw,
    pass(ms) {
      now += ms;
      for (const timer of timers.splice(0)) if (timer.at <= now) timer.work(); else timers.push(timer);
    },
    // The live answer comes every few seconds, the bill of the cycle once a minute.
    live(lead, windows = lead ? [lead] : [], preview) {
      const named = name => windows.find(one => one.windowName === name) ?? null;
      state.overview = { generatedAt: iso(), codex: { quotaAssessment: { lead, windows, primary: named("primary"), secondary: named("secondary") } } };
      state.overviewError = null;
      state.capacityPreview = preview;
      draw();
    },
    liveFails() { state.overviewError = "timeout"; draw(); },
    bill(used, change = {}) {
      const { reading: seen, completed = finished, ...rest } = change;
      state.usageCapacity = { generatedAt: iso(), state: "reported", reason: "reported", quotaWindowName: "primary", quotaWindowMinutes: 10080,
        quotaSampleCount: 42, currentCycleUsedPercent: used,
        currentCycleReading: { observedAt: iso(-1000), resetsAt: new Date(end).toISOString(), freshUntil: iso(15 * minute), state: "fresh",
          accountKey: "a", accountKeySource: "codex_account_id", ...seen },
        capacity: { version: 1, models: [], completedUsage: completed }, ...rest };
      state.usageCapacityError = null;
      draw();
    },
    billFails() { state.usageCapacityError = "HTTP 503"; draw(); },
    scopeChanges() { scopeChanged(); },
    get used() { return tile("quota-delta"); },
    get cycles() { return tile("capacity"); },
    get windows() { return node("#quota-windows").innerHTML; },
    get source() { return node("#quota-source-badge").textContent; },
    processes(data, error = null) { state.processes = data; state.processesError = error; run.renderProcesses(); return node("#process-source-badge").textContent; },
    history(series, change = {}) { Object.assign(state, change); run.renderHistory(series); return node("#history-badge").textContent; },
  };
}
const stamp = at => new Date(at).toLocaleString("zh-CN", { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit" });
const kept = ["近期满额用量", "30.78 亿", "近 6 个触顶周期 · 入账中位数"];
function opened(used = 54) {
  const h = page();
  h.live(h.reading(used));
  h.bill(used);
  assert.deepEqual(h.used, ["本周期已用", used.toFixed(1) + "%", "7 天周期 · 42 个读数"]);
  assert.deepEqual(h.cycles, kept);
  return h;
}


// Review of rel/r39, OpenAI usage card and window list: sequences around a change of account that the specs above lack.
const row = (h, name) => new RegExp('data-quota-window="' + name + '">([\\s\\S]*?)</div>\\s*(?=<div class="quota-window-row|$)').exec(h.windows)?.[1].replace(/<[^>]+>/g, " ").replace(/\s+/g, " ").trim() ?? null;
const weekly = (h, used, change = {}) => h.reading(used, { windowName: "secondary", windowMinutes: 43200, ...change });
const unverified = { source: "codex_jsonl", accountKey: null, accountKeySource: null };

test("R2 completed cycles of the last account do not stand beside an unverified reading after a change of scope", () => {
  const h = opened();
  h.pass(4000);
  h.scopeChanges();
  h.pass(1000);
  h.live(h.reading(12, unverified));
  assert.notEqual(h.cycles[1], "30.78 亿", "30.78 is what account A used: " + h.cycles.join(" | "));
});

test("R2b without a change of scope an unverified reading keeps the completed cycles of this computer's account", () => {
  const h = opened();
  h.pass(5000);
  h.live(h.reading(55, unverified));
  assert.equal(h.cycles[1], "30.78 亿", h.cycles.join(" | "));
  const a = h.reading(55), second = weekly(h, 31);
  h.live(a, [a, second]);
  h.live(h.reading(56, unverified));
  assert.match(row(h, "secondary") ?? "", /69\.0%/, "the other window of the same account left the list");
});

test("R3 going from A to B and back to A shows each account only its own numbers", () => {
  const h = opened();
  h.live(h.reading(12, { accountKey: "b" }));
  assert.notEqual(h.cycles[1], "30.78 亿", h.cycles.join(" | "));
  h.bill(12, { reading: { accountKey: "b" }, completed: { cycles: 2, medianTokens: 100000000 } });
  assert.equal(h.cycles[1], "1.00 亿");
  h.pass(1000);
  h.live(h.reading(55));
  assert.notEqual(h.cycles[1], "1.00 亿", "B's cycles under A: " + h.cycles.join(" | "));
});

test("R4 the bill of account A that comes late after B was read changes nothing for B", () => {
  const h = opened();
  h.live(h.reading(12, { accountKey: "b" }));
  h.pass(1000);
  h.bill(54);
  assert.equal(h.used[1], "12.0%");
  assert.notEqual(h.cycles[1], "30.78 亿", h.cycles.join(" | "));
});

test("R5 a real zero after a reset replaces the kept number at once, also when the bill is behind", () => {
  const h = opened(97);
  const end = new Date(h.end + 7 * 24 * hour).toISOString();
  h.pass(1000);
  h.live(h.reading(0, { resetsAt: end }));
  assert.equal(h.used[1], "0.0%");
  h.pass(1000);
  h.bill(97, { reading: { observedAt: h.iso(-60000) } });
  assert.equal(h.used[1], "0.0%", "the late bill put the old cycle back: " + h.used.join(" | "));
});

test("R6 a window past its reset is never drawn as current, however the answers arrive", () => {
  const h = opened(90);
  h.pass(3 * 24 * hour + 1000);
  h.draw();
  assert.match(h.used.join(" "), /已重置/);
  assert.match(row(h, "primary"), /已重置/);
  h.bill(90, { reading: { observedAt: h.iso(-3 * 24 * hour) } });
  assert.match(h.used.join(" "), /已重置|上次/, h.used.join(" | "));
});

test("R8 numbers of an hour ago carry their time everywhere on the usage card and in the list", () => {
  const h = opened(), at = h.reading(54).observedAt;
  h.pass(hour);
  h.live(null);
  assert.ok(h.used.join(" ").includes(stamp(at)), h.used.join(" | "));
  assert.match(row(h, "primary"), /观测 /);
  assert.doesNotMatch(row(h, "primary") + h.source, /实时/);
});

// A page that is opened draws what it kept, by its time. The first answer of a service that was started again since
// names another run than the kept ones, and the page takes that for a change of scope.
function reopened() {
  const h = page();
  h.state.cacheProvenance = { overview: true, usageCapacity: true };
  h.live(h.reading(54));
  h.bill(54);
  assert.deepEqual([h.used[1], h.cycles[1]], ["54.0%", "30.78 亿"], "drawn from what the page kept");
  h.pass(1500);
  h.scopeChanges();
  return h;
}

test("R9 numbers drawn from what the page kept stay until the first reading of a service that was started again", () => {
  const h = reopened();
  assert.equal(h.used[1], "54.0%", "gone at the first answer: " + h.used.join(" | "));
  assert.equal(h.cycles[1], "30.78 亿", "gone at the first answer: " + h.cycles.join(" | "));
  h.pass(2000);
  h.state.cacheProvenance = {};
  h.live(h.reading(55));
  assert.deepEqual([h.used[1], h.cycles[1]], ["55.0%", "30.78 亿"]);
});

test("R9b they end with the first reading of another account", () => {
  const h = reopened();
  h.pass(2000);
  h.state.cacheProvenance = {};
  h.live(h.reading(12, { accountKey: "b" }));
  assert.equal(h.used[1], "12.0%", h.used.join(" | "));
  assert.notEqual(h.cycles[1], "30.78 亿", h.cycles.join(" | "));
});

// Random sequences over the usage card and the list of windows. The percentage names its account (a below 50, b above)
// and, in its decimal, the period; the completed cycles name the account. SEEDS, FROM and STEPS choose the run.
const seeds = Number(process.env.SEEDS ?? 80), from = Number(process.env.FROM ?? 1), steps = Number(process.env.STEPS ?? 60);
function random(seed) {
  let a = seed >>> 0;
  return () => { a = (a + 0x6D2B79F5) >>> 0; let t = a; t = Math.imul(t ^ (t >>> 15), t | 1); t ^= t + Math.imul(t ^ (t >>> 7), t | 61); return ((t ^ (t >>> 14)) >>> 0) / 4294967296; };
}
const decodeUsed = used => ({ account: used < 50 ? "a" : "b", period: Math.round(used * 10) % 10 });
const decodeCycles = text => text === "30.78 亿" ? "a" : text === "1.00 亿" ? "b" : null;

test("review: the usage card and the windows never show another account or a period that is over, and lose nothing", () => {
  const problems = new Map();
  let shown = 0;
  for (let seed = from; seed < from + seeds; seed++) {
    const r = random(seed), h = page(), trail = [];
    const world = { a: { account: "a", period: 1, used: 12, end: noon + 55 * minute }, b: { account: "b", period: 1, used: 61, end: noon + 95 * minute } };
    let account = "a", told = null, listed = null, scoped = false, last = null, time = noon, waiting = [];
    const note = (kind, text) => { if (!problems.has(kind)) problems.set(kind, []); problems.get(kind).push({ seed, trail: trail.slice(-8).join(", "), text }); };
    const does = (kind, text = "") => trail.push(kind + text);
    const now = () => time;
    const fact = () => { const w = world[account]; return { account, used: w.used + w.period / 10, period: w.period, end: w.end, at: now() - 1000 }; };
    const lead = (f, change = {}) => h.reading(f.used, { accountKey: f.account, resetsAt: new Date(f.end).toISOString(), observedAt: new Date(f.at).toISOString(), ...change });
    const bill = f => h.bill(f.used, { reading: { accountKey: f.account, resetsAt: new Date(f.end).toISOString(), observedAt: new Date(f.at).toISOString(),
      freshUntil: new Date(f.at + 15 * minute).toISOString() }, completed: f.account === "a" ? finished : { cycles: 2, medianTokens: 100000000 } });
    // The page is told an account by a reading that names it. Everything of the other one has to go then.
    const tell = (f, live) => { if (told && told.account !== f.account) last = null; if (!told || told.account !== f.account || f.at >= told.at) told = f; if (live) listed = f; scoped = false; };
    const pass = ms => { time += ms; h.pass(ms); for (const w of Object.values(world)) while (w.end <= time) { w.period = w.period % 8 + 1; w.used = w.account === "a" ? 0 : 50; w.end += 5 * hour; } };
    const look = () => {
      const used = h.used, cycles = h.cycles, list = row(h, "primary") ?? "", where = used.join(" / ") + " | " + cycles.join(" / ") + " | " + list.slice(0, 90) + " | " + h.source;
      const number = /^([\d.]+)%$/.exec(used[1])?.[1], before = /重置前已用 ([\d.]+)%/.exec(used[2])?.[1];
      const left = /([\d.]+)% 剩余/.exec(list)?.[1], total = decodeCycles(cycles[1]);
      for (const [name, value] of [["used", number ?? before], ["list", left === undefined ? undefined : (100 - Number(left)).toFixed(1)]]) {
        if (value === undefined) continue;
        shown++;
        const of = decodeUsed(Number(value));
        const by = name === "list" ? listed : told;
        if (by && !scoped && of.account !== by.account && !(name === "list" ? /未核对|确认/.test(h.source) || by !== told : /未核对/.test(used[2]))) note(name + " of another account", where);
        if (name === "used" && number !== undefined && told && !scoped && told.account === of.account && told.period === of.period && told.end <= now()) note("used of a period that is over", where);
      }
      if (total && told && total !== told.account && !scoped) note("completed cycles of another account", where);
      if (total && scoped && /未核对/.test(cycles[2])) note("completed cycles of the last account beside an unverified reading (R2)", where);
      if (last?.number !== undefined && (number ?? before) === undefined && !/已重置/.test(used[1])) note("used gone", where);
      if (last?.total && !total && !/未核对/.test(used[2] + cycles[2])) note("completed cycles gone", where);
      if (number !== undefined && told && !/观测|未核对/.test(used[2]) && now() - told.at >= 15 * minute + 1000) note("an old reading without its time", where);
      // Not covered: a page that has had no answer with an account loses the unverified percentage with the next failure.
      last = { total: total ?? last?.total, number: told ? number ?? before : undefined };
    };
    if (seed % 2) {                                              // every second page starts from what it kept
      h.state.cacheProvenance = { overview: true, usageCapacity: true };
      const f = fact(); h.live(lead(f)); bill(f); does("opened from its store"); told = listed = f; look();
      pass(1500);
    }
    for (let step = 0; step < steps; step++) {
      const p = r();
      pass(1000 + Math.floor(r() * 4000));                        // no two answers are of the same moment
      if (p < .16) { world[account].used = Math.min(world[account].used + 1 + Math.floor(r() * 3), account === "a" ? 48 : 98); does("use"); continue; }
      if (p < .36) { const f = fact(); h.state.cacheProvenance = { ...h.state.cacheProvenance, overview: false }; does("live ", f.account + f.used); tell(f, true); h.live(lead(f)); }
      else if (p < .44) { const f = fact(); h.state.cacheProvenance = { ...h.state.cacheProvenance, overview: false }; does("unverified ", f.account + f.used); h.live(lead(f, { source: "codex_jsonl", accountKey: null, accountKeySource: null })); }
      else if (p < .48) { const f = fact(); does("conflict"); h.live(lead(f, { accountKey: null, accountKeySource: null, hasConflict: true })); }
      else if (p < .52) { does("no reading"); h.live(null); }
      else if (p < .56) { does("live fails"); h.liveFails(); }
      else if (p < .62) { waiting.push(fact()); does("bill asked"); continue; }
      else if (p < .74) { const f = waiting.length && r() < .7 ? waiting.shift() : fact(); h.state.cacheProvenance = { ...h.state.cacheProvenance, usageCapacity: false }; does("bill ", f.account + f.used);
        if (!told || told.account === f.account || f.at >= told.at) tell(f); bill(f); }
      else if (p < .78) { does("bill fails"); h.billFails(); }
      else if (p < .82) { does("service started again"); waiting = []; scoped = true; if (h.used[0] === "本机窗口已用" && last) last.number = undefined; h.scopeChanges(); }
      else if (p < .85) { account = account === "a" ? "b" : "a"; does("login ", account); waiting = []; scoped = true; if (h.used[0] === "本机窗口已用" && last) last.number = undefined; h.scopeChanges(); }
      else { const ms = Math.floor(r() ** 3 * 25 * minute); does("+" + Math.round(ms / 1000) + "s"); pass(ms); h.draw(); }
      look();
    }
  }
  console.log("card | numbers looked at", shown);
  for (const [kind, list] of problems) console.log("card |", kind, "|", list.length, "| first", JSON.stringify(list[0]).slice(0, 700));
  assert.ok(shown > 1000, "the run hardly drew any number");
  assert.equal(problems.size, 0, [...problems].map(([kind, list]) => `${kind}: ${list.length}`).join("; "));
});
