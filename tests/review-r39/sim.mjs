// Independent check of the display rules (review of beb7a15, after the one of 58aeb8a / 66b0ee6).
// The real store, loader, overview and the two detail pages of one wwwroot run against a stand-in page, a stand-in
// clock and a stand-in service. The service builds its packets by the rules read from the C# code, so that every packet
// is one the real service can send. Nothing here is written by the author of the change.
import { existsSync } from "node:fs";
import { fileURLToPath, pathToFileURL } from "node:url";

// --www=<page files> chooses another version of the page. Under "node --test" the same goes by SIM_WWW, SIM_LEGACY ...
export const option = (name, fallback) => {
  const hit = process.argv.find(a => a.startsWith(`--${name}=`));
  return hit ? hit.slice(name.length + 3) : process.env["SIM_" + name.toUpperCase()] ?? fallback;
};
export const www = option("www", fileURLToPath(new URL("../../src/TokenScope.App/wwwroot", import.meta.url))).replaceAll("\\", "/");
// The service of 4359b0d: no expiry of its own for each Claude limit, no last bottleneck, an expired row without its used percentage.
export const legacy = option("legacy", "0") === "1";
const jitterSpan = Number(option("jitter", "5000"));
// Since 2de5d9e the last observation of a conversions reply also names its reset.
const lastWithReset = option("lastreset", legacy ? "0" : "1") === "1";

// What the page does without being asked: writes to the browser's storage, markup it hands over, timers it arms.
export const work = { writes: 0, written: 0, draws: 0, drawn: 0, timers: 0, fired: 0 };

// ------------------------------------------------------------------ clock
const RealDate = Date, realImmediate = setImmediate;
export const minute = 60000, hour = 60 * minute, day = 24 * hour;
export const start = RealDate.parse("2026-12-21T12:00:00Z");
let clock = start;
class FakeDate extends RealDate {
  constructor(...args) { if (args.length) super(...args); else super(clock); }
  static now() { return clock; }
}
globalThis.Date = FakeDate;
const timers = new Map();
let timerId = 0;
globalThis.setTimeout = (fn, ms = 0, ...args) => {
  work.timers++;
  timers.set(++timerId, { id: timerId, at: clock + Math.max(0, Number(ms) || 0), fn, args });
  return timerId;
};
globalThis.clearTimeout = id => { timers.delete(id); };
const settled = () => new Promise(done => realImmediate(done));
async function advance(ms) {
  const end = clock + ms;
  for (;;) {
    let next = null;
    for (const t of timers.values()) if (t.at <= end && (!next || t.at < next.at || t.at === next.at && t.id < next.id)) next = t;
    if (!next) break;
    timers.delete(next.id);
    work.fired++;
    clock = Math.max(clock, next.at);
    next.fn(...next.args);
    await settled();
  }
  clock = end;
  await settled();
}
export const now = () => clock;
// Building a formatter is the slowest thing the page does here. They have no state.
const RealFormat = Intl.DateTimeFormat, formats = new Map();
Intl.DateTimeFormat = function (locale, options) {
  const key = JSON.stringify([locale, options]);
  if (!formats.has(key)) formats.set(key, new RealFormat(locale, options));
  return formats.get(key);
};
Intl.DateTimeFormat.prototype = RealFormat.prototype;

const load = path => import(pathToFileURL(www + "/" + path).href);
const { createSupplierStore } = await load("supplier-store.js");
const { createVariantOrchestrator, parseVariantConfig } = await load("variant-loader.js");
const { liveQuota } = await load("t3-dashboard.js");
const cards = await load("shared-cards-ui.js");
const { renderHeroModels } = await load("variants/v4/overview-panels.js");
const { renderUsageSummary } = await load("variants/v2/overview-panels.js");
const { createOverviewView } = await load("overview-dashboard.js");
export const suppliers = ["openai", "anthropic", "google", "deepseek"];
const { createAnthropicVariantView, createGoogleVariantView } = await load("variants/v3/provider-views.js");
// What the page showed last, for the next time it is opened. 4359b0d has no such file: there the store and the loader write by themselves.
const { createShelf } = existsSync(www + "/last-replies.js") ? await load("last-replies.js") : {};

const iso = time => time == null ? null : new RealDate(time).toISOString();
const earliest = (...times) => { const known = times.filter(t => t != null); return known.length ? Math.min(...known) : null; };
export const pct = n => n > 0 && n < 0.1 ? "<0.1%" : n > 99.9 && n < 100 ? ">99.9%" : Math.round(n * 10) / 10 + "%";
// A time as the page writes it: the clock of today, else with its date.
export const seen = (at, today = clock) => {
  const text = iso(at), same = text.slice(0, 10) === iso(today).slice(0, 10);
  return (same ? "" : text.slice(5, 7) + "/" + text.slice(8, 10) + " ") + text.slice(11, 16);
};

// ------------------------------------------------------------------ service
// A meter is one limit as the user knows it. The same meter exists for every account.
export const METERS = {
  "openai/primary": { vendor: "openai", length: 7 * day, life: 15 * minute, label: "7 天主窗" },
  "personal/five_hour": { vendor: "anthropic", slot: "personal", scope: "five_hour", length: 5 * hour, life: 15 * minute, label: "5 小时" },
  "personal/weekly_all": { vendor: "anthropic", slot: "personal", scope: "weekly_all", length: 7 * day, life: 15 * minute, label: "7 天周窗" },
  "school/five_hour": { vendor: "anthropic", slot: "school", scope: "five_hour", length: 5 * hour, life: 15 * minute, label: "5 小时" },
  "google/weekly": { vendor: "google", seconds: 604800, kind: "weekly", length: 7 * day, life: 17 * minute, label: "7 天周窗" },
  "google/5h": { vendor: "google", seconds: 18000, kind: "5h", length: 5 * hour, life: 17 * minute, label: "5 小时" },
};
export const ownerOf = meter => meter.split("/")[0];
// The service has the percentage but cannot say that it is this account's current one.
const doubtful = state => ["unverified", "no_reset"].includes(state);

export class Service {
  constructor() {
    Object.assign(this, { boot: "B1", epoch: 1, seq: 0, rev: 1, readings: [], conversions: new Map(), byTokens: new Map(), snap: null });
    this.who = { openai: "a", personal: "a", school: "a", google: "a" };
    this.truth = {};      // meter|who -> { percent, reset, unused }
    this.latest = {};     // meter|who -> reading
    this.conflicts = new Set();
    this.claudeLive = true;
    this.claudeBroken = false;
    this.googleError = false;
    this.lead = "server"; // server, local (no account), none
    this.priced = true;
    this.kept = {};       // the last Claude reading that was given out as a current one, by slot|who
    this.usedPercents = new Map();
    this.jitter = false;
    this.ledgerless = new Set(); // suppliers whose ledger cannot be read right now
    this.signedOut = new Set(); // Claude slots without an account
    this.days = new Map([[Math.floor(start / day) - 1, { openai: 7000001, anthropic: 3000001, google: 200001, deepseek: 10001 }]]);
    this.count("openai", 500000); this.count("anthropic", 300000); this.count("google", 20000);
  }
  count(vendor, tokens) {
    const today = Math.floor(clock / day), row = this.days.get(today) ?? {};
    this.days.set(today, { ...row, [vendor]: (row[vendor] ?? 0) + tokens });
  }
  // OverviewUsageProjector.cs Period: a ledger that cannot be read has no total of its own, the others are added up.
  usage(none = false) {
    const midnight = Math.floor(clock / day) * day;
    const windows = { today: [midnight, clock], yesterday: [midnight - day, midnight], "7d": [midnight - 6 * day, clock], "30d": [midnight - 29 * day, clock],
      "90d": [midnight - 89 * day, clock], "48h": [midnight - day, clock], all: [null, clock] };
    return Object.entries(windows).map(([period, [from, to]]) => {
      const parts = suppliers.map(provider => {
        let exact = 0;
        for (const [d, row] of this.days) if ((from == null || d * day >= from) && d * day < to) exact += row[provider] ?? 0;
        const lost = none || this.ledgerless.has(provider);
        return { provider, exact: lost ? null : exact, nativeExact: lost ? null : exact, t3Unique: null, pendingKnown: null, mismatchCount: 0,
          coverage: lost ? "unavailable" : "complete", reasons: lost ? ["native_coverage_unknown"] : [] };
      });
      const known = parts.filter(p => p.exact != null);
      return { period, from: iso(from), to: iso(to), exact: known.length ? known.reduce((sum, p) => sum + p.exact, 0) : null, openaiEstimatedDelta: null, parts,
        coverage: !known.length ? "unavailable" : known.length === parts.length ? "complete" : "partial", reasons: known.length === parts.length ? [] : ["native_coverage_unknown"] };
    });
  }
  // An account key of the wire. Instances of Antigravity get a new one with every generation. That of a Claude account
  // also counts the places where it is signed in (ClaudeSchemeBService.cs AccountAsync, `instances`).
  key(owner) { return owner + "-" + this.who[owner] + (owner === "google" ? "-" + this.epoch : this.logins && owner !== "openai" ? "-" + this.logins : ""); }
  owners() { return Object.fromEntries(Object.entries(this.who).map(([owner, who]) => [owner, this.signedOut.has(owner) ? null : who])); }
  // The person signs in to their other Claude account in one place, or T3 gets another Claude instance.
  relogin() { this.logins = (this.logins ?? 0) + 1; this.epoch++; this.rev++; }
  state(meter) {
    const id = meter + "|" + this.who[ownerOf(meter)];
    return this.truth[id] ??= { percent: 100, reset: null };
  }
  reading(meter) { return this.latest[meter + "|" + this.who[ownerOf(meter)]] ?? null; }
  // A percentage that no other reading of the meter had, unless the same one is asked for.
  unused(meter, wish, step) {
    const taken = this.usedPercents.get(meter) ?? new Set();
    this.usedPercents.set(meter, taken);
    let value = wish;
    for (let i = 0; i < 1000 && (taken.has(value) || value < step); i++) value = value - step < step ? 97 : Math.round((value - step) * 10) / 10;
    taken.add(value);
    return value;
  }
  observe(meter, kind, by = 1) {
    const rule = METERS[meter], truth = this.state(meter), step = rule.vendor === "openai" ? 1 : 0.1;
    const less = n => Math.max(step, Math.round((truth.percent - n) * 10) / 10);
    if (kind === "unused" && meter === "google/5h") Object.assign(truth, { percent: 100, reset: clock + rule.length, unused: true });
    else if (kind === "unused" && meter === "openai/primary") Object.assign(truth, { percent: 100, reset: clock + rule.length, unused: true });
    else if (kind === "unused" && meter === "school/five_hour") Object.assign(truth, { percent: 100, reset: null, unused: true });
    else if (kind === "zero") {
      if (truth.unused) Object.assign(truth, { unused: false, reset: null });
      this.begin(truth, rule);
      truth.percent = 0;
    }
    else if (kind === "reset") {
      // The next run, seen after the old one ended.
      Object.assign(truth, { reset: null, unused: false });
      this.begin(truth, rule);
      truth.percent = this.unused(meter, 99, step);
    } else if (kind === "early" && !truth.unused) {
      // A full meter with the same end.
      this.begin(truth, rule);
      truth.percent = 100;
    } else if (kind === "ending") {
      // A week that is nearly over. It may end in the same hour as a session.
      Object.assign(truth, { percent: 100, unused: false, reset: Math.floor((clock + (2 + this.readings.length % 3) * hour) / hour) * hour });
      truth.percent = this.unused(meter, less(by * step), step);
    }
    else if (kind === "use") {
      if (truth.unused) Object.assign(truth, { unused: false, reset: ["google/5h", "openai/primary"].includes(meter)
        ? Math.floor(Math.max(this.latest[meter + "|" + this.who[ownerOf(meter)]]?.at ?? 0, clock - minute) / 1000) * 1000 + rule.length : null });
      this.begin(truth, rule);
      if (truth.percent !== 0) truth.percent = this.unused(meter, less(by * step), step);
    } else {
      if (truth.unused && ["google/5h", "openai/primary"].includes(meter)) truth.reset = clock + rule.length;
      this.begin(truth, rule);
    }
    const shift = this.jitter && truth.reset != null && !truth.unused ? { openai: jitterSpan > 5000 ? [0, 2000, -1000, 3000, 1000, -3000] : [0, 2000, -1000, 3000, 1000, -2000], google: [0, 1000, 0, -1000], anthropic: [0] }[rule.vendor] : [0];
    const reset = truth.reset == null ? null : truth.reset + shift[this.readings.length % shift.length];
    const reading = { id: this.readings.length + 1, meter, who: this.who[ownerOf(meter)], percent: truth.percent, at: clock, reset, unused: Boolean(truth.unused), run: truth.unused ? "unused" : truth.run ?? 0 };
    this.readings.push(reading);
    if (kind !== "same") this.count(rule.vendor, 1000 + reading.id);
    this.latest[meter + "|" + reading.who] = reading;
    this.conflicts.delete(meter);
    this.rev++;
    return reading;
  }
  // A run that ended without any use stays without an end until the next use.
  begin(truth, rule) {
    if (truth.unused || truth.reset > clock) return;
    if (truth.reset != null) truth.percent = 100;
    // Claude ends its windows on the hour, Codex and Antigravity on a second.
    const grid = rule.vendor === "anthropic" ? hour : 1000;
    truth.reset = Math.floor((clock + rule.length * (0.3 + 0.6 * ((this.readings.length * 37 % 100) / 100))) / grid) * grid;
    truth.run = this.runs = (this.runs ?? 0) + 1;
    if (truth.percent === 0) truth.percent = 100;
  }
  switchTo(owner, who, late = false) {
    if (this.who[owner] === who) return;
    this.who[owner] = who;
    if (!late) this.epoch++;
    this.rev++;
  }
  // One conversion for one percentage of one run.
  tokens(reading) {
    if (reading.percent === 0) return { left: 0, round: 9000000 };
    const id = [reading.meter, reading.who, reading.run, reading.percent].join("|");
    if (!this.conversions.has(id)) {
      const left = 1000000 + this.conversions.size * 10;
      this.conversions.set(id, { left, round: 9000000 });
      this.byTokens.set(left, reading);
      this.byTokens.set(left + 1, reading);
    }
    return this.conversions.get(id);
  }

  // ---- rows by the rules of the C# service
  openaiLead() {
    const r = this.reading("openai/primary");
    if (!r || this.lead === "none") return null;
    // TelemetryRepository.Quota.cs: a reading fetched more than 15 minutes ago, or whose reset has passed, is stale and the last good one.
    const stale = clock - r.at > 15 * minute || r.reset <= clock;
    const conflict = !stale && this.conflicts.has(r.meter), account = this.lead === "local" || conflict ? null : "openai-" + r.who;
    return { reading: r, lead: { source: this.lead === "local" ? "codex_jsonl" : "codex_app_server_v2", accountKeySource: account && "codex_account_id",
      accountKey: account, planType: "pro", limitId: "codex", windowName: "primary", windowMinutes: 10080, usedPercent: 100 - r.percent,
      observedAt: iso(r.at), fetchedAt: iso(r.at), resetsAt: iso(r.reset), isStale: stale, isLastGood: stale, hasConflict: conflict } };
  }
  claudePools(slot) {
    return Object.entries(METERS).filter(([, m]) => m.slot === slot).map(([meter, rule]) => {
      const r = this.reading(meter);
      if (!r) return null;
      // ClaudeCapacity.cs Measure, in its order.
      const state = !this.claudeLive ? "unverified" : this.conflicts.has(meter) ? "conflict"
        : r.reset == null && !(r.percent === 100) ? "no_reset" : r.reset != null && r.reset <= clock ? "reset_pending"
        : clock - r.at >= 15 * minute ? "stale" : "active";
      const used = state === "conflict" ? null : Math.round((100 - r.percent) * 10) / 10;
      return { reading: r, meter, scope: rule.scope, poolKey: this.key(slot) + ":" + rule.scope, state, used,
        left: state === "active" ? r.percent : null, until: state === "active" ? earliest(r.reset, r.at + 15 * minute) : null };
    }).filter(Boolean);
  }
  googlePools() {
    return ["google/weekly", "google/5h"].map(meter => {
      const r = this.reading(meter);
      if (!r) return null;
      const rule = METERS[meter];
      // AntigravityObservationStore.cs :401-410, in its order.
      const why = this.conflicts.has(meter) ? "conflict" : this.googleError ? "unavailable" : clock - r.at > 17 * minute ? "stale"
        : r.reset <= clock ? "expired" : null;
      return { reading: r, meter, seconds: rule.seconds, poolKey: this.key("google") + ":" + rule.kind, why,
        until: why ? null : earliest(r.reset, r.at + 17 * minute),
        history: this.readings.filter(x => x.meter === meter && x.who === r.who && x.at >= clock - day) };
    }).filter(Boolean);
  }
  overview() {
    const balances = [], lines = [], facts = [], doubts = [], unnamed = [];
    const gap = (provider, model, slot = null, reasons = ["balance_unavailable"]) => ({ provider, scopeKey: null, slot, poolKey: null, model, observedAt: null, resetAt: null,
      usedPercent: null, remainingPercent: null, fullTokens: null, remainingTokens: null, limitingFamilies: [], state: "unavailable", basis: "gap", validUntil: null, reasons });
    const { lead, reading: codex } = this.openaiLead() ?? {};
    for (const model of ["gpt-6.3-astra", "gpt-6.2-sol"]) {
      balances.push(!lead?.accountKey || lead.isStale || lead.hasConflict || clock - codex.at >= 15 * minute ? gap("openai", model)
        : { ...gap("openai", model), scopeKey: "current", poolKey: "primary", observedAt: iso(codex.at), resetAt: iso(codex.reset), usedPercent: 100 - codex.percent,
          remainingPercent: codex.percent, basis: "native", state: "active", validUntil: iso(earliest(codex.reset, codex.at + 15 * minute)), reasons: ["estimate_unavailable"] });
    }
    if (balances[0].poolKey) facts.push(codex);
    if (this.claudeBroken) balances.push(gap("anthropic", "claude-opus-5-6", "school"), gap("anthropic", "claude-opus-5-6", "personal"));
    else for (const slot of ["school", "personal"]) {
      if (this.signedOut.has(slot)) { balances.push(...["claude-opus-5-6", "claude-fable-5-2"].map(model => gap("anthropic", model, slot, ["missing_account"]))); continue; }
      const pools = this.claudePools(slot);
      if (!pools.length) balances.push({ ...gap("anthropic", "claude-opus-5-6", slot, []), scopeKey: this.key(slot) });
      for (const p of pools) {
        balances.push({ ...gap("anthropic", null, slot), scopeKey: this.key(slot), poolKey: p.poolKey, observedAt: iso(p.reading.at), resetAt: iso(p.reading.reset),
          usedPercent: p.used, remainingPercent: p.left, state: p.state, basis: "native", validUntil: iso(p.until),
          reasons: [...(p.state === "active" ? [] : [p.state]), "unproven_transition", "missing_subscription_weights"] });
        if (p.reading.at >= clock - day) lines.push({ provider: "anthropic", scopeKey: this.key(slot), poolKey: p.poolKey, points: [], reasons: [],
          pool: { slot, scope: p.scope, model: null, groupName: null, poolName: null, windowSeconds: null } });
        // Without its line of the last day the page cannot tell which limit a row is.
        if (p.used != null && p.reading.at >= clock - day) { facts.push(p.reading); if (doubtful(p.state)) doubts.push(p.reading.id); }
        else if (p.used != null) unnamed.push(p.reading);
      }
    }
    const google = this.googlePools();
    if (!google.length) balances.push(gap("google", null));
    for (const p of google) {
      const live = !p.why;
      balances.push({ ...gap("google", null), scopeKey: this.key("google"), poolKey: p.poolKey, observedAt: live ? iso(p.reading.at) : null, resetAt: live ? iso(p.reading.reset) : null,
        usedPercent: live ? 100 - p.reading.percent : null, remainingPercent: live ? p.reading.percent : null, state: live ? "observed" : "unavailable", basis: live ? "native" : "gap",
        validUntil: iso(p.until), reasons: ["no_proven_binding", "no_scale", ...(live ? [] : [p.why])] });
      lines.push({ provider: "google", scopeKey: this.key("google"), poolKey: p.poolKey, points: [], reasons: [],
        pool: { slot: null, scope: null, model: null, groupName: "Gemini Models", poolName: "Gemini Models", windowSeconds: p.seconds } });
      if (live) facts.push(p.reading);
    }
    return { epoch: this.epoch, boot: this.boot, at: clock, rev: this.rev, balances, lines, facts, doubts, unnamed, usage: this.usage(), owners: this.owners(), quota: this.quota() };
  }
  // OverviewRead.Empty: the shape of a packet without any source.
  empty() {
    const gap = (provider, model, slot = null) => ({ provider, scopeKey: null, slot, poolKey: null, model, observedAt: null, resetAt: null, usedPercent: null,
      remainingPercent: null, fullTokens: null, remainingTokens: null, limitingFamilies: [], state: "unavailable", basis: "gap", validUntil: null, reasons: ["balance_unavailable"] });
    const claude = ["school", "personal"].flatMap(slot => ["claude-opus-5-6", "claude-fable-5-2"].map(model => gap("anthropic", model, slot)));
    return { epoch: this.epoch, boot: this.boot, at: clock, rev: this.rev, facts: [], owners: this.owners(), empty: true, usage: this.usage(true),
      balances: [gap("openai", "gpt-6.3-astra"), gap("openai", "gpt-6.2-sol"), ...claude, gap("google", "gemini-4-neon")],
      lines: ["openai", "anthropic", "google"].map(provider => ({ provider, scopeKey: null, poolKey: null, points: [], reasons: ["no_history"] })) };
  }
  header(snapshot, more = {}) {
    const rev = snapshot.rev;
    return { schemaVersion: 1, bootId: this.boot, scopeEpoch: snapshot.epoch, snapshotSeq: ++this.seq, inputRevisions: { codex: rev, claude: rev, t3: rev, ag: rev, backfill: rev },
      asOf: iso(snapshot.at), validUntil: null, coverage: "complete", refreshState: "ready", refreshPending: false, reasons: [], ...more };
  }
  rebuild() { this.snap = this.overview(); }
  // OverviewSnapshotService.Get: an empty shape first after a change of the generation, else the last snapshot without what has expired.
  bootstrap() {
    let snap = this.snap, more = {};
    if (!snap || snap.epoch !== this.epoch || snap.boot !== this.boot) {
      snap = this.snap = this.empty();
      more = { refreshState: "refreshing", refreshPending: true, coverage: "unavailable" };
    } else if (snap.balances.some(b => b.validUntil && RealDate.parse(b.validUntil) <= clock)) {
      snap = this.snap = { ...snap, balances: snap.balances.map(b => b.validUntil && RealDate.parse(b.validUntil) <= clock ? { ...b, remainingPercent: null,
        ...(legacy ? { usedPercent: null } : {}), validUntil: null, state: "expired", basis: "gap", limitingFamilies: [], reasons: ["expired"] } : b) };
      more = { refreshState: "refreshing", refreshPending: true };
    }
    const panel = (balances, quotaHistory, usage = []) => ({ balances, usage, quotaHistory, tokenFlow: [], models48h: [], reasons: [] });
    const packet = { ...this.header(snap, more), validUntil: iso(earliest(...snap.balances.map(b => b.validUntil && RealDate.parse(b.validUntil)))),
      tz: "Etc/UTC", scope: "all", recordedThroughBySource: { codex: null, claude: null, t3: null, ag: null }, defaultView: "overview",
      views: { overview: panel(snap.balances, snap.lines, snap.usage), openai: panel([], []), anthropic: panel([], []), google: panel([], []) } };
    return { packet: structuredClone(packet), facts: snap.facts, doubts: snap.doubts, unnamed: snap.unnamed, owners: snap.owners, epoch: snap.epoch, empty: Boolean(snap.empty), usage: { at: snap.at, periods: snap.usage }, quota: snap.quota };
  }
  // QuotaFigures.cs: a row for each pool of the accounts that are there, with its last reading. While the logins have not
  // been read after a start (`unread`) and while a source gives nothing, the last published one stands and says so.
  quota() {
    const claude = ["school", "personal"].filter(slot => !this.signedOut.has(slot) || this.unread), google = this.googlePools().length > 0;
    return Object.entries(METERS).filter(([, m]) => !m.slot || claude.includes(m.slot)).flatMap(([meter, m]) => {
      const r = this.reading(meter);
      if (!r || m.vendor === "openai" && this.lead === "none") return [];
      const hold = this.conflicts.has(meter) ? "conflict" : m.vendor === "google" && (this.googleError || !google) ? "lost"
        : m.slot && (!this.claudeLive || this.unread) ? "unconfirmed" : null, name = m.length % day ? m.length / hour + "h" : m.length / day + "d";
      return [{ id: { openai: "openai", anthropic: "claude." + m.slot, google: "google.gemini" }[m.vendor] + "." + name, provider: m.vendor,
        slot: m.slot ?? (m.vendor === "google" ? "gemini" : "current"), minutes: m.length / minute, source: m.vendor, left: r.percent,
        readAt: iso(r.at), staleAt: iso(r.at + m.life), resetsAt: iso(r.reset), hold, state: "none", until: null }];
    });
  }
  scheme() {
    const facts = [], doubts = [], expires = [];
    const accounts = ["school", "personal"].map(slot => {
      if (this.signedOut.has(slot)) return { slot, scopeKey: null, state: "missing", reasons: ["missing_account"], pools: [], bottlenecks: [], history: [], historyTruncated: false, flow: [], models48h: [], exact48h: null };
      const pools = this.claudePools(slot);
      for (const p of pools) { if (p.used != null) { facts.push(p.reading); if (doubtful(p.state)) doubts.push(p.reading.id); } if (p.until) expires.push(p.until); }
      // ClaudeSchemeBService.cs Bottlenecks. The weekly limit of the school account is inactive and not listed here.
      const left = p => p.left ?? (!legacy && p.state === "stale" && p.used != null ? Math.round((100 - p.used) * 10) / 10 : null);
      const needed = slot === "school" ? 1 : 2, keys = pools.map(p => p.poolKey);
      const complete = pools.length === needed && pools.every(p => left(p) != null);
      const least = complete ? Math.min(...pools.map(left)) : null;
      const bottlenecks = (slot === "school" ? ["opus"] : ["opus", "fable"]).map(family => ({ family, applicablePoolKeys: keys,
        ...(!complete ? { limitingPoolKeys: [], remainingPercent: null, gap: "pool_unavailable" }
          : { limitingPoolKeys: pools.filter(p => left(p) === least).map(p => p.poolKey),
            ...(pools.every(p => p.left != null) ? { remainingPercent: least, gap: null } : { remainingPercent: null, gap: "stale", lastRemainingPercent: least }) }) }));
      return { slot, scopeKey: this.key(slot), state: this.claudeLive && complete ? "ready" : "partial", reasons: this.claudeLive ? [] : ["collector_lag"],
        pools: pools.map(p => ({ poolKey: p.poolKey, scope: p.scope, model: null, source: "t3_provider_log", observedAt: iso(p.reading.at), resetAt: iso(p.reading.reset),
          usedPercent: p.used, fullPercent: p.left == null ? null : 100, remainingPercent: p.left, state: p.state, conversionReasons: ["unproven_transition"],
          fullTokens: null, remainingTokens: null, ...(legacy ? {} : { validUntil: iso(p.until) }) })),
        bottlenecks, history: [], historyTruncated: false, flow: [], models48h: [], exact48h: 1 };
    });
    const packet = { ...this.header({ epoch: this.epoch, at: clock, rev: this.rev }), validUntil: iso(earliest(...expires)), stage: "A", accounts, unassigned48h: 0, otherAssigned48h: 0 };
    return { packet, facts, doubts, owners: this.owners(), epoch: this.epoch };
  }
  observations() {
    const facts = [], pools = this.googlePools();
    const point = r => ({ checkedAt: iso(r.at), resetAt: iso(r.reset), usedPercent: 100 - r.percent, remainingPercent: r.percent, state: "observed" });
    const packet = { ...this.header({ epoch: this.epoch, at: clock, rev: this.rev }), validUntil: iso(earliest(...pools.map(p => p.until))),
      instances: [{ instanceKey: this.key("google"), state: this.googleError ? "partial" : "ready", reasons: this.googleError ? ["cache_unreadable"] : [], pools: pools.map(p => {
        facts.push(...p.history);
        if (!p.why) facts.push(p.reading);
        return { poolKey: p.poolKey, poolName: "Gemini Models", groupName: "Gemini Models", windowSeconds: p.seconds, mappingSource: "t3_cache_window_id",
          current: p.why ? null : point(p.reading), history: p.history.map(point), transitions: [], reasons: ["no_proven_binding", "no_scale", ...(p.why ? [p.why] : [])], historyTruncated: false };
      }) }] };
    return { packet, facts, owners: this.owners(), epoch: this.epoch };
  }
  // OverviewHeroEstimates.cs
  hero() {
    const facts = [], told = [];
    const convert = (reading, ids) => {
      if (!this.priced) return [];
      const { left, round } = this.tokens(reading);
      return ids.map((modelId, i) => ({ modelId, label: modelId, windowLabel: METERS[reading.meter].label, remainingPercent: reading.percent, resetsAt: iso(reading.reset),
        leftTokens: left ? left + i : 0, roundTokens: round, usdPerMillion: 1, apiRefLeftUsd: null, apiRefRoundUsd: null, weightRatio: null }));
    };
    const { lead, reading: codex } = this.openaiLead() ?? {};
    let openai;
    if (!lead || lead.hasConflict) openai = { windowLabel: "主窗", remainingPercent: null, observedAt: null, resetsAt: null, status: "unavailable", apiRefLeftUsd: null, apiRefRoundUsd: null, models: [] };
    else if (lead.isStale || clock - codex.at >= 15 * minute || codex.reset <= clock) {
      openai = { windowLabel: "7 天主窗", remainingPercent: null, observedAt: null, resetsAt: null, status: "historical", apiRefLeftUsd: null, apiRefRoundUsd: null, models: [],
        ...(lead.accountKey ? { lastObservation: { observedAt: iso(codex.at), remainingPercent: codex.percent, ...(lastWithReset ? { resetsAt: iso(codex.reset) } : {}) } } : {}) };
      if (lead.accountKey) told.push(codex);
    } else {
      openai = { windowLabel: "7 天主窗", remainingPercent: codex.percent, observedAt: iso(codex.at), resetsAt: iso(codex.reset), status: "calibrated", apiRefLeftUsd: null, apiRefRoundUsd: null,
        models: lead.accountKey ? convert(codex, ["gpt-6.3-astra", "gpt-6.2-sol"]) : [] };
      facts.push(codex);
    }
    // OverviewHeroEstimates.cs leaves a slot without an account out.
    const accounts = ["school", "personal"].filter(slot => !this.signedOut.has(slot)).map(slot => {
      const pools = this.claudePools(slot), keep = slot + "|" + this.who[slot];
      const active = scope => pools.find(p => p.scope === scope && p.state === "active") ?? null;
      const week = active("weekly_all"), session = active("five_hour"), shared = pools.some(p => p.scope === "weekly_all");
      const chosen = session?.reading.reset == null && shared ? week : week?.left === 0 ? week : session?.reading.reset != null ? session : week ?? session;
      if (!chosen) {
        // LatestClaudeObservation: the newer one of the two windows. Of two readings of one moment, the week when it is used up, else the session.
        let last = this.kept[keep] ?? null;
        const old = scope => pools.find(p => p.scope === scope && ["stale", "reset_pending"].includes(p.state) && p.used != null && !(p.reading.at < last?.at)
          && !(scope === "five_hour" && p.reading.reset == null && shared))?.reading;
        const s = old("five_hour"), w = old("weekly_all");
        last = (s?.at > w?.at ? s : w?.at > s?.at ? w : w?.percent === 0 ? w : s?.reset != null ? s : w ?? s) ?? last;
        if (last) told.push(last);
        return { slot, windowScope: "", windowLabel: "", remainingPercent: null, observedAt: null, resetsAt: null, apiRefLeftUsd: null, apiRefRoundUsd: null, models: [],
          ...(last ? { lastObservation: { observedAt: iso(last.at), remainingPercent: last.percent, windowScope: METERS[last.meter].scope, ...(lastWithReset ? { resetsAt: iso(last.reset) } : {}) } } : {}) };
      }
      const r = chosen.reading;
      facts.push(r);
      const base = { slot, windowScope: chosen.scope, windowLabel: METERS[r.meter].label, remainingPercent: r.percent, observedAt: iso(r.at), resetsAt: iso(r.reset), apiRefLeftUsd: null, apiRefRoundUsd: null };
      if (r.reset == null) return { ...base, models: [] };
      this.kept[keep] = r;
      return { ...base, models: convert(r, slot === "school" ? ["claude-opus-5-6"] : ["claude-opus-5-6", "claude-fable-5-2"]) };
    });
    const windows = this.googlePools().filter(p => !p.why).map(p => {
      const r = p.reading, { left, round } = this.priced ? this.tokens(r) : { left: null, round: null };
      facts.push(r);
      return { windowKind: METERS[r.meter].kind, windowLabel: METERS[r.meter].label, poolLabel: "Gemini Models", remainingPercent: r.percent, observedAt: iso(r.at), resetsAt: iso(r.reset),
        leftTokens: left, roundTokens: round, apiRefLeftUsd: null, apiRefRoundUsd: null };
    });
    return { data: { asOf: iso(clock), openai, anthropic: { accounts }, google: { windows } }, facts, told, owners: this.owners(), epoch: this.epoch };
  }
}

// ------------------------------------------------------------------ page
let shownDocument = null;
class Slot extends EventTarget {
  dataset = {};
  parts = new Map();
  html = "";
  get innerHTML() { return this.html; }
  set innerHTML(html) { this.html = html; this.node = html ? {} : null; work.draws++; work.drawn += html.length; }
  node = null;
  hidden = false;
  textContent = "";
  parentElement = null;
  get firstChild() { return this.node; }
  get firstElementChild() { return this.node; }
  get ownerDocument() { return shownDocument; }
  querySelectorAll() { return []; }
  getBoundingClientRect() { return { width: 0, height: 0, left: 0, top: 0 }; }
  toggleAttribute() {}
  querySelector(selector) {
    // No charts and no ledger in the stand-in page.
    if (/^#(an|gg)-r2|v3-ledger|^\.v4-ds-open/.test(selector)) return null;
    if (!this.parts.has(selector)) this.parts.set(selector, new Slot());
    return this.parts.get(selector);
  }
  cloneNode() { return new Slot(); }
  contains() { return false; }
  closest() { return null; }
  insertAdjacentHTML() {}
  setAttribute() {}
  removeAttribute() {}
  append() {}
}
const bootstrapRoute = "/api/v1/overview/bootstrap", schemeRoute = "/api/v1/claude/scheme-b", observationRoute = "/api/v1/t3/antigravity/observations";

export class Page {
  constructor(service, memory = new Map()) {
    Object.assign(this, { service, memory, requests: [], transport: [], offline: false, facts: [], former: [], counts: [], owners: null, named: {}, told: [], paints: [], dead: false });
    timers.clear();
    liveQuota.current = null;
    const page = this, slots = new Map();
    const storage = { getItem: key => memory.get(key) ?? null, setItem: (key, value) => { work.writes++; work.written += value.length; memory.set(key, value); }, removeItem: key => { memory.delete(key); } };
    this.window = Object.assign(new EventTarget(), { location: { protocol: "http:" }, setTimeout: (...args) => setTimeout(...args), clearTimeout: id => clearTimeout(id),
      localStorage: storage, sessionStorage: { getItem: () => null, setItem() {} } });
    this.document = Object.assign(new EventTarget(), { hidden: false, body: { dataset: { providerView: "overview" } }, head: { querySelector: () => null, append() {} },
      documentElement: new Slot(), defaultView: this.window, createElement: () => new Slot(),
      getElementById(id) { if (!slots.has(id)) slots.set(id, new Slot()); return slots.get(id); } });
    shownDocument = this.document;
    for (const id of ["ov-r1a", "ov-r1b"]) this.document.getElementById(id).parentElement = this.document.getElementById("overview-dashboard");
    // providers.js: the first packet waits until the views have drawn the stored page.
    const drawn = new Promise(done => { this.drawn = done; });
    this.store = createSupplierStore({ navigationId: "review", storage, drawn, includeQuickLook: true, fetchJson: (path, options) => new Promise((resolve, reject) => {
      this.transport.push({ route: new URL(path, "http://x").pathname, resolve, reject, quota: options?.headers?.["X-TokenScope-Quota"] === "1" });
    }) });
    this.shelf = createShelf?.({ storage, owner: () => this.store.fence() }) ?? null;
    this.keptAt = -Infinity;
    // providers.js initializeGlance.
    const known = this.shelf?.last("quota")?.data;
    if (this.store.figures) {
      if (Array.isArray(known)) this.store.figures.recall(known);
      this.store.figures.subscribe(() => this.shelf.put("quota", this.store.figures.all()));
    }
    // providers.js: a new generation also takes the live reading of the old one away. It listens before any view does.
    let last = this.store.fence();
    this.generation = last ? last.bootId + "/" + last.scopeEpoch : null;
    if (memory.review && memory.review.id === this.generation) {
      this.facts = memory.review.facts.map(f => ({ ...f, kept: true }));
      this.former = memory.review.former.map(f => ({ ...f, kept: true }));
      this.counts = memory.review.counts.slice();
    }
    this.store.subscribe("status", () => true, () => {
      const fence = this.store.fence();
      if (last && fence && (last.bootId !== fence.bootId || last.scopeEpoch !== fence.scopeEpoch)) {
        liveQuota.current = null;
        this.window.dispatchEvent(new Event("tokenscope:quota-scope-changed"));
      }
      last = fence;
    });
    const still = () => ({ dispose() {} });
    this.orchestrator = createVariantOrchestrator({ document: this.document, store: this.store, shell: { ring: () => "" }, api: null, lastReplies: this.shelf,
      config: parseVariantConfig("?variant=v2&mix=hero:v4,quota:v3,flow:v3,anthropic:v3,google:v3&preview=0"), accountLabels: { school: "机构", personal: "个人" },
      heroApi: () => new Promise((resolve, reject) => this.requests.push({ resolve, reject, at: clock, sent: service.hero() })),
      format: { localZone: () => "Etc/UTC", number: String, formatTokens: String, modelSeries: model => model, formatPercent: pct, resetLabel: at => at ? "至 " + seen(at) : "未报", windowLabel: seconds => seconds === 604800 ? "7 天" : seconds === 18000 ? "5 小时" : "窗" },
      importModule: async path => path === "./shared-cards-ui.js" ? cards : path === "./shared-charts-ui.js" ? { createSyncCrosshairBus: () => ({}) }
        : path === "./overview-dashboard.js" ? { createOverviewView: (...args) => {
          const view = createOverviewView(...args);
          return { render() { page.tabled = clock; view.render(); }, note: () => view.note?.(), dispose: () => view.dispose() };
        } }
        : { slots: { heroModels(slot, ctx) { page.ctx = Object.getPrototypeOf(ctx); const view = renderHeroModels(slot, ctx); page.painted = clock; return view; },
          usageSummary(slot, ctx) { page.striped = clock; return renderUsageSummary(slot, ctx); }, quotaHistoryChart: still, tokenFlowChart: still, anthropicView: createAnthropicVariantView, googleView: createGoogleVariantView } } });
  }
  // providers.js attachGlanceView: a stored page that cannot be drawn is given up, once.
  async open() {
    this.views = {};
    const failed = [];
    for (const id of ["overview", "anthropic", "google"]) {
      const factory = await this.orchestrator.loadView(id), root = this.document.getElementById(id === "overview" ? "overview-dashboard" : id + "-view");
      const subscribe = view => this.store.subscribe(id, id === "overview" ? ({ key }) => !key.poolScope.startsWith("legacy:") : ({ key }) => key.provider === id, () => view.render("store"));
      let view = null;
      const attach = () => { view = this.views[id] = factory(root); view.render("mount"); };
      try { attach(); }
      catch (error) {
        this.givenUp = true;
        if (this.store.forget) {
          view?.dispose();
          this.store.forget();
          try { attach(); } catch (again) { delete this.views[id]; failed.push([id, again]); continue; }
        } else { delete this.views[id]; failed.push([id, error]); continue; }
      }
      subscribe(view);
    }
    this.drawn();
    await this.flush();
    if (failed.length) throw Object.assign(new Error(failed.map(([id, error]) => `${id} is never drawn: ${String(error.stack).split("\n").slice(0, 2).join(" ")}`).join("; ")), { views: failed.map(([id]) => id) });
  }
  async flush() { await settled(); await advance(0); await settled(); }
  // What the page has been told. Everything of another generation is forgotten with it.
  learn(kind, { facts, doubts = [], told = [], unnamed = [], owners, epoch, usage = null, empty = false }) {
    const id = this.service.boot + "/" + epoch;
    if (kind === "scheme" || kind === "boot" && !empty) this.named = { ...(this.generation === id && this.named), [kind]: { ...owners } };
    else if (this.generation !== id) this.named = {};
    if (this.generation && this.generation !== id) {
      // Until a packet names its account again, what was known of a supplier may stand as its last reading.
      this.former = [...this.former, ...this.facts];
      this.facts = [];
      this.owners = null;
      this.blanked = this.owned;
    }
    this.generation = id;
    this.owners = { ...owners };
    this.owned = { ...owners };
    for (const reading of facts) this.facts.push({ kind, reading, resetKnown: true, doubt: doubts.includes(reading.id) });
    for (const reading of told) this.facts.push({ kind, reading, resetKnown: false });
    // The lower table shows such a row under the key of its pool.
    for (const reading of unnamed) this.facts.push({ kind: "row", reading, resetKnown: true });
    if (usage) this.counts.push({ ...usage, id });
  }
  async ask(route) {
    const service = this.service;
    const path = route + (route === bootstrapRoute ? "?tz=UTC" : route === observationRoute ? "?from=x&to=y" : "");
    const pending = this.store.request(path, { force: true });
    await settled();
    const call = this.transport.pop();
    if (!call) return "none";
    if (this.offline) { call.reject(Object.assign(new Error("offline"), { status: 503 })); await pending; await this.flush(); return "failed"; }
    const answer = route === bootstrapRoute ? service.bootstrap() : route === schemeRoute ? service.scheme() : service.observations();
    if (call.quota && (answer.quota || service.quotaFirst)) answer.packet.quota = answer.quota ?? service.quota();
    call.resolve(answer.packet);
    const outcome = await pending;
    if (outcome.status === "accepted") this.learn({ [bootstrapRoute]: "boot", [schemeRoute]: "scheme", [observationRoute]: "obs" }[route], answer);
    await this.flush();
    return outcome.status + (outcome.reason ? ":" + outcome.reason : "");
  }
  boot() { return this.ask(bootstrapRoute); }
  scheme() { return this.ask(schemeRoute); }
  observations() { return this.ask(observationRoute); }
  async hero(fresh = true) {
    const call = this.requests.shift();
    if (!call) return "none";
    const answer = fresh ? this.service.hero() : call.sent;
    const before = this.store.fence();
    call.resolve(answer.data);
    await settled();
    const taken = this.ctx?.heroEstimates === answer.data;
    // The reply names no generation. The page takes it if its own has not changed meanwhile.
    if (taken) {
      for (const reading of answer.facts) this.facts.push({ kind: "hero", reading, resetKnown: true });
      for (const reading of answer.told) this.facts.push({ kind: "hero", reading, resetKnown: false });
      void before;
    }
    await this.flush();
    return taken ? "taken" : "dropped";
  }
  async heroFail() {
    const call = this.requests.shift();
    if (!call) return "none";
    call.reject(new Error("offline"));
    await this.flush();
    return "failed";
  }
  // app.js renderQuota
  async live() {
    if (this.offline) return "failed";
    const { lead, reading } = this.service.openaiLead() ?? {};
    const window = this.window;
    if (lead) {
      const remainingPercent = Math.max(0, Math.min(100, 100 - lead.usedPercent));
      const key = JSON.stringify([lead.accountKeySource, lead.accountKey, lead.planType, lead.limitId, lead.windowName, lead.windowMinutes, lead.resetsAt, remainingPercent, lead.isStale,
        lead.isLastGood, lead.hasConflict, lead.source]);
      const changed = liveQuota.current?.key !== key;
      liveQuota.current = { key, remainingPercent, lead, windows: [lead], preview: null, snapshotAt: iso(clock) };
      if (!lead.hasConflict) this.facts.push({ kind: "live", reading, resetKnown: true });
      if (lead.accountKey) this.login = reading.who;
      if (!changed && !lead.accountKey) window.dispatchEvent(new Event("tokenscope:local-quota"));
      if (changed) window.dispatchEvent(new Event("tokenscope:quota-reading"));
    } else if (liveQuota.current) {
      liveQuota.current = null;
      window.dispatchEvent(new Event("tokenscope:quota-reading"));
    }
    await this.flush();
    return "read";
  }
  async show(hidden) {
    if (this.document.hidden === hidden) return;
    this.document.hidden = hidden;
    if (hidden) this.keep();
    this.document.dispatchEvent(new Event("visibilitychange"));
    await this.flush();
  }
  // A tab switch as providers.js does it.
  async look(view) {
    this.document.body.dataset.providerView = view;
    this.views[view].render("switch");
    await this.flush();
  }
  overview() { return this.document.getElementById("ov-r1a").innerHTML; }
  strip() { return this.document.getElementById("ov-r1b").innerHTML; }
  table(id) { return this.document.getElementById("overview-dashboard").querySelector(`#${id} [data-live]`).innerHTML; }
  detail(view, slot) { return this.document.getElementById(view + "-view").querySelector("#" + slot).querySelector(".glance-body").innerHTML; }
  // providers.js keepLastLook: once when the page closes, and at most every ten minutes when it is hidden.
  keep(closing = false) {
    if (!closing && clock - this.keptAt < 10 * minute) return;
    this.keptAt = clock;
    const before = this.memory.get("tokenscope-glance-v1");
    this.store.save?.();
    this.shelf?.save();
    if (this.memory.get("tokenscope-glance-v1") !== before) this.memory.review = { id: this.generation, facts: this.facts.slice(), former: this.former.slice(), counts: this.counts.slice(-40) };
  }
  // A window that is ended from outside gets no chance to write.
  close(killed = false) {
    for (const view of Object.values(this.views)) view.dispose();
    if (!killed) this.keep(true);
    if (killed) { const held = new Map(this.memory); this.store.dispose(); this.memory.clear(); for (const [key, value] of held) this.memory.set(key, value); }
    else this.store.dispose();
    liveQuota.current = null;
    timers.clear();
  }
}
export const wait = advance;
export function rewind() { clock = start; timers.clear(); }

// ------------------------------------------------------------------ what a person reads
const plain = html => html.replace(/<[^>]*>/g, "\u0001").replaceAll("&nbsp;", " ").replaceAll("&amp;", "&").replaceAll("&gt;", ">").replaceAll("&lt;", "<")
  .replaceAll("\u00a0", " ");
export const words = html => plain(html).replace(/[\u0001\s]+/g, " ").trim();
const stamp = "(?:\\d\\d/\\d\\d )?\\d\\d:\\d\\d";
const share = "(?:[<>]?\\d+(?:\\.\\d+)?%)";
const between = (html, open, close) => { const from = html.indexOf(open); if (from < 0) return ""; const to = html.indexOf(close, from); return html.slice(from, to < 0 ? undefined : to); };
const articles = html => html.split("<article").slice(1).map(part => part.split("</article>")[0]);
function card(html) {
  const pick = pattern => words(html.match(pattern)?.[1] ?? "");
  return { title: pick(/<\/i><span>([^<]*)<\/span>/), pill: pick(/ts-provider-pill">([^<]*)</), label: pick(/balance-forecast"?>\s*<span>([^<]*)</),
    value: pick(/balance-primary"[^>]*>([^<]*)</), sub: pick(/ts-hero-sub">([^<]*)</), second: pick(/balance-total"><span>([^<]*)</), secondValue: pick(/balance-full">([^<]*)</),
    note: pick(/ts-hero-status">([\s\S]*?)<\/p>/) };
}
// "7 天额度 88%", "上次估算 14:54 按 88%", on the provider pages "周窗 88% · 14:54" -> the percentage and time a conversion was made from.
const basisOf = text => { const own = text.match(new RegExp(`(?:上次估算(?: ·)? (${stamp}) )?按 (${share})`)); if (own) return { percent: own[2], time: own[1] ?? null };
  const m = text.match(new RegExp(`(${share})(?: · (${stamp}))?\\s*$`)); return m ? { percent: m[1], time: m[2] ?? null } : { percent: null, time: null }; };
const tokensOf = text => { const m = text.match(/^约 (\d+)$/); return m ? Number(m[1]) : null; };

// The words of a figure: "35%", "上次 35% · 14:19", "已重置，等新读数 ... 上次 35% · 14:19". After a round and in a dispute
// the last percentage follows as `over`.
function say(...texts) {
  if (/已用完/.test(texts[0])) return { percent: "0%" };
  const text = texts.join(" · "), last = text.match(new RegExp(`上次 (${share}) · (${stamp})`));
  if (/已重置|来源不一致/.test(text)) return { over: last?.[1] ?? null, dispute: /来源不一致/.test(text) };
  if (last) return { percent: last[1], aged: true, time: last[2] };
  const now = texts[0].match(new RegExp(`^(?:余 )?(${share})`)) ?? texts[0].match(new RegExp(`(?:^| )(${share})$`));
  return now ? { percent: now[1] } : {};
}

// Every number of the overview: { place, meter, percent, time, aged, over, tokens, basis, text }
export function readOverview(html) {
  const list = [];
  const column = brand => html.split('<section class="v4-col"').find(part => part.startsWith(` data-brand="${brand}"`)) ?? "";
  const add = claim => list.push({ percent: null, time: null, aged: false, over: null, tokens: null, basis: null, ...claim });
  const fallbackCard = (place, meter, c) => {
    const tokens = tokensOf(c.value);
    if (tokens != null) return add({ place, meter, tokens, basis: basisOf(c.sub || c.pill), text: `${c.pill} | ${c.label} | ${c.value}` });
    add({ place, meter, ...say(c.value, c.second === "重置前" ? c.secondValue : ""), text: `${c.label} ${c.value} ${c.second} ${c.secondValue}` });
  };
  // OpenAI
  let part = column("openai"), head = part.split("v4-col-models")[0];
  let top = words(head.match(/<strong>([^<]*)<\/strong>/)?.[1] ?? ""), meta = words(head.match(/<\/strong><span>([^<]*)<\/span>/)?.[1] ?? "");
  const readTime = meta => meta.match(new RegExp(`(${stamp}) 读数`))?.[1] ?? null;
  add({ place: "总览 OpenAI 表头", meter: "openai/primary", time: readTime(meta), head: true, ...say(top, meta), text: `${top} | ${meta}` });
  for (const c of articles(part).map(card)) fallbackCard("总览 " + c.title, "openai/primary", c);
  // Anthropic
  part = column("anthropic");
  const slots = [["personal", "个人"], ["school", "机构"]], windowOf = text => /5 小时/.test(text) ? "five_hour" : /7 天额度/.test(text) ? "weekly_all" : null;
  const rows = part.split(/<div class="v4-acct-row"[^>]*>/).slice(1).map(row => row.split('<div class="v4-col-models')[0]);
  const shown = {};
  for (const [i, [slot, name]] of slots.entries()) {
    const row = rows[i] ?? "", strong = words(row.match(/<strong>([^<]*)<\/strong>/)?.[1] ?? ""), pill = words(row.match(/ts-provider-pill">([^<]*)</)?.[1] ?? "");
    const small = words(row.match(/v4-acct-meta">([^<]*)</)?.[1] ?? row.match(/v4-muted">([^<]*)</)?.[1] ?? "");
    const scope = windowOf(pill);
    shown[slot] = scope;
    add({ place: "总览 Claude " + name, meter: scope && slot + "/" + scope, slot, time: readTime(small), head: true, ...say(strong || small, small), text: `${strong || name} ${pill} | ${small}` });
  }
  const [opus = "", fable = ""] = articles(part);
  const o = card(opus), tag = o.label.match(/（(个人|机构) · (.*)）$/), line = words(opus.match(/v4-peer-label"[^>]*>([^<]*)</)?.[1] ?? "");
  if (tag) {
    const slot = tag[1] === "个人" ? "personal" : "school";
    add({ place: "总览 Opus", meter: slot + "/" + (windowOf(tag[2]) ?? shown[slot]), slot, tokens: tokensOf(o.value), basis: basisOf(o.sub || tag[2]), text: `${tag[0]} ${o.value} ${o.sub}` });
  } else {
    const slot = o.label.startsWith("个人") ? "personal" : "school";
    fallbackCard("总览 Opus", shown[slot] ? slot + "/" + shown[slot] : null, o);
    list.at(-1).slot = slot;
  }
  if (line) {
    const val = words(opus.split("v4-peer-val")[1] ?? "").replace(/^">\s*/, ""), left = val.match(/余 (\d+)/);
    const basis = basisOf(line), meter = "school/" + (windowOf(line) ?? shown.school);
    add(left ? { place: "总览 Opus 机构行", meter, slot: "school", tokens: Number(left[1]), basis, text: `${line} ${val}` }
      : { place: "总览 Opus 机构行", meter, slot: "school", time: readTime(val), ...say(line), text: `${line} ${val}`, unnamed: true });
  }
  const f = card(fable);
  fallbackCard("总览 Fable", shown.personal ? "personal/" + shown.personal : null, f);
  list.at(-1).slot = "personal";
  // Google
  part = column("google");
  head = part.split("v4-col-models")[0];
  top = words(head.match(/<strong>([^<]*)<\/strong>/)?.[1] ?? "");
  meta = words(head.match(/<\/strong><span>([^<]*)<\/span>/)?.[1] ?? "");
  const [week, five] = ["7 天额度", "5 小时额度"].map(name => say(meta.split(name + " ")[1]?.split(" · 5 小时")[0] ?? "").percent ?? null);
  add({ place: "总览 Google 表头", meter: week ? "google/weekly" : "google/5h", googleTime: readTime(meta), pair: { week, five }, head: true, ...say(top), text: `${top} | ${meta}` });
  for (const [i, c] of articles(part).map(card).entries()) fallbackCard("总览 Gemini " + (i ? "5 小时" : "周"), i ? "google/5h" : "google/weekly", c);
  return list;
}

// The pool rows, the meter and the model cards of one Claude account page.
export function readClaude(html, slot) {
  const list = [], name = slot === "school" ? "机构" : "个人";
  const add = claim => list.push({ percent: null, time: null, aged: false, over: null, tokens: null, basis: null, slot, page: "claude", ...claim });
  const meter = html.split('<div class="v3-pools"')[0];
  const top = words(meter.match(/<strong>([^<]*)<\/strong>/)?.[1] ?? ""), meta = words(meter.match(/<\/strong><span>([^<]*)<\/span>/)?.[1] ?? "");
  const watched = text => text.match(new RegExp(`观测 (${stamp})`))?.[1] ?? null;
  add({ place: name + "页表头", meter: slot === "school" ? "school/five_hour" : "personal/weekly_all", pool: true, time: watched(meta), ...say(top, meta), text: `${top} | ${meta}` });
  for (const row of html.split('<button type="button" class="v3-pool-row"').slice(1)) {
    const title = words(row.match(/v3-pool-name">([^<]*)</)?.[1] ?? ""), value = words(row.match(/v3-pool-val">([^<]*)</)?.[1] ?? ""), info = words(row.match(/v3-pool-meta">([^<]*)</)?.[1] ?? "");
    add({ place: name + "页 " + title, meter: slot + "/" + (/5 小时/.test(title) ? "five_hour" : "weekly_all"), pool: true, time: watched(info), ...say(value, info), text: `${title} ${value} | ${info}` });
  }
  for (const c of articles(html.split('class="v3-cards')[1] ?? "").map(card)) {
    const tokens = tokensOf(c.value), of = text => /5 小时/.test(text) ? "five_hour" : /周窗|7 天/.test(text) ? "weekly_all" : null;
    if (tokens != null) add({ place: name + "页卡 " + c.title, meter: slot + "/" + of(c.pill), tokens, basis: basisOf(c.pill), agedCard: /等新读数|连接中断|来源不一致|待核对/.test(c.note), text: `${c.pill} ${c.value} | ${c.note}` });
    else add({ place: name + "页卡 " + c.title, meter: of(c.sub) ? slot + "/" + of(c.sub) : null, cardFallback: true, ...say(c.value, c.second === "重置前" ? c.secondValue : ""),
      text: `${c.label} ${c.value} ${c.sub} ${c.second} ${c.secondValue} | ${c.note}` });
  }
  return list;
}

export function readGoogle(models, pools) {
  const list = [];
  const add = claim => list.push({ percent: null, time: null, aged: false, over: null, tokens: null, basis: null, page: "google", ...claim });
  for (const c of articles(models.split("v3-window-cards")[1] ?? "").map(card)) {
    const meter = /5 小时/.test(c.title) ? "google/5h" : "google/weekly", tokens = tokensOf(c.value);
    if (tokens != null) add({ place: "Google 页卡 " + c.title, meter, tokens, basis: basisOf(c.pill), text: `${c.title} ${c.pill} ${c.value}` });
    else add({ place: "Google 页卡 " + c.title, meter, bare: true, ...say(c.value, c.second === "重置前" ? c.secondValue : ""), text: `${c.title} ${c.label} ${c.value} ${c.second} ${c.secondValue}` });
  }
  for (const [i, cell] of pools.split('<div class="v3-cell"').slice(1).entries()) {
    const value = words(cell.match(/<strong>([^<]*)<\/strong><span>([^<]*)<\/span>/)?.[1] ?? "");
    const aria = words(cell.match(/aria-label="([^"]*)"/)?.[1] ?? ""), time = words(cell.split("v3-window-time")[1] ?? "").replace(/^[^>]*">?\s*/, "");
    const kind = aria.match(/ · (7 天|5 小时) · /)?.[1], past = value ? null : time.match(new RegExp(`^(${stamp}) · 余 (${share})`));
    add({ place: "Google 页池 " + (kind ?? i), pool: true, meter: kind === "7 天" ? "google/weekly" : kind ? "google/5h" : null, time: aria.match(new RegExp(`读数 (${stamp})`))?.[1] ?? null,
      ...(past ? { percent: past[2], aged: true, time: past[1] } : say(value || time, time)), text: `${value} | ${time} | ${aria}` });
  }
  return list;
}
// The strip "Token 用量总览": one entry per period with its total, the four suppliers and its note.
export function readStrip(html) {
  const head = words(html.match(/v2-context"><span>([^<]*)</)?.[1] ?? ""), number = text => /^\d+$/.test(text) ? Number(text) : null;
  return html.split('<article class="ts-usage-card"').slice(1).map(card => {
    const period = card.match(/data-period="([^"]*)"/)?.[1], total = words(card.match(/ts-usage-value">([^<]*)</)?.[1] ?? "");
    const parts = Object.fromEntries([...card.matchAll(/<li class="v2-usage-part" data-provider="([^"]*)">[\s\S]*?<b>([^<]*)<\/b>/g)].map(([, provider, text]) => [provider, number(words(text))]));
    const note = words(card.match(/ts-usage-coverage">([^<]*)</)?.[1] ?? "");
    return { place: "用量条 " + period, period, total: number(total), parts, note, head, text: `${total} = ${suppliers.map(s => parts[s] ?? "未核").join(" + ")}${note ? " | " + note : ""}${head ? " | " + head : ""}` };
  });
}
const cellsOf = html => [...(html.split("<tbody>")[1] ?? "").split("</tbody>")[0].matchAll(/<tr>(.*?)<\/tr>/gs)]
  .map(([, row]) => [...row.matchAll(/<t[hd][^>]*>(.*?)<\/t[hd]>/gs)].map(([, cell]) => words(cell)));
// The table "模型容量对照" below the cards: every row that names a limit.
export function readPools(html) {
  return ["openai", "anthropic", "google"].flatMap(provider => {
    const part = html.split(`id="ov-compare-${provider}"`)[1]?.split("</section>")[0] ?? "";
    return cellsOf(part).map(cells => {
      const [label, ...rest] = provider === "anthropic" ? [cells[0], ...cells.slice(2)] : cells;
      const [left = "", , , , read, basis = ""] = rest;
      const meter = provider === "openai" ? "openai/primary" : provider === "google" ? (/7 天/.test(label) ? "google/weekly" : /5 小时/.test(label) ? "google/5h" : null)
        : (/^机构/.test(label) ? "school/" : "personal/") + (/7 天额度/.test(label) ? "weekly_all" : "five_hour");
      return { place: `下表 ${provider} ${meter ?? label}`, meter: label === "未报告" ? null : meter, slot: provider === "anthropic" ? (/^机构/.test(label) ? "school" : "personal") : undefined,
        percent: null, aged: false, over: null, tokens: null, basis: null, table: true, ...say(left), time: read?.match(new RegExp(stamp))?.[0] ?? null, text: `${label} | ${left} | 观测 ${read} | ${basis}` };
    });
  });
}
export const readUsageTable = html => cellsOf(html).map(([label, total, ...rest]) => ({ place: "下表用量 " + label, text: `${total} = ${rest.slice(0, 4).join(" + ")} | ${rest.at(-1)}`, total, parts: rest.slice(0, 4) }));
void between;
