// A stand-in service. Every number it ever sends is used once and is written down with whose it is, so that a number
// on the page can be traced to one answer. The packets follow the C# code; `legacy` sends what 4359b0d sent.
import { now, at, minute, hour, day } from "./page.mjs";

export const KEY = { school: "a".repeat(64), personal: "b".repeat(64) }, NAME = { school: "学校", personal: "个人" };
export const slotOf = key => Object.keys(KEY).find(slot => KEY[slot] === key) ?? key;
const TZ = "America/New_York";
const localMidnight = (time, back = 0) => { const d = new Date(time); d.setHours(0, 0, 0, 0); d.setDate(d.getDate() - back); return d.getTime(); };
const known = value => typeof value === "number";
const grouped = value => value.toLocaleString("en-US");
// The ways a page writes a count or a share.
export function tokenForms(value) {
  const forms = [grouped(value)];
  if (value >= 1e8) forms.push((value / 1e8).toFixed(2) + " 亿", (value / 1e8).toLocaleString("zh-CN", { maximumFractionDigits: 2 }) + " 亿");
  else if (value >= 1e4) forms.push(grouped(Number((value / 1e4).toFixed(1))) + " 万", grouped(Math.trunc(Number((value / 1e4).toFixed(1)))) + "." + (value / 1e4).toFixed(1).split(".")[1] + " 万");
  return forms;
}
export const percentForms = value => [...new Set([grouped(value) + "%", value.toFixed(1) + "%", value.toFixed(2) + "%"])];

export const METERS = {
  "school/five_hour": { slot: "school", scope: "five_hour", length: 5 * hour }, "school/weekly_all": { slot: "school", scope: "weekly_all", length: 7 * day },
  "personal/five_hour": { slot: "personal", scope: "five_hour", length: 5 * hour }, "personal/weekly_all": { slot: "personal", scope: "weekly_all", length: 7 * day },
  "personal/weekly_opus": { slot: "personal", scope: "weekly_opus", length: 7 * day },
  "google/weekly": { kind: "weekly", seconds: 604800, length: 7 * day }, "google/5h": { kind: "5h", seconds: 18000, length: 5 * hour },
};
export const RANGES = { "7d": 7 * day, "48h": 2 * day, "24h": day, "30d": 30 * day, all: 60 * day };
const FLOW = { "1h": 60, "6h": 300, "24h": 900, "7d": 3600, "30d": 14400, "90d": 43200 };

export class Service {
  constructor({ legacy = false } = {}) {
    Object.assign(this, { legacy, boot: "B1", epoch: 1, seq: 0, rev: 1, answers: 0, desktop: "school", plan: { school: "max", personal: "max" }, org: { school: "s", personal: "p" },
      book: new Map(), counts: new Map(), next: 1000, shares: new Set(), readings: {}, conflict: new Set(), missing: new Set(), inactive: new Set(["school/weekly_all"]),
      replay: false, collector: "watching", quotaState: { school: "observed", personal: "observed" }, live: true, touch: new Map(), moved: [now(), now()], googleError: null, limitsState: "ready", zero: new Set(), gone: new Set(), t3State: "ready", epochGoogle: 1 });
    for (const meter of Object.keys(METERS)) this.observe(meter);
  }
  // ---- numbers
  write(text, entry) { const list = this.book.get(text) ?? this.book.set(text, []).get(text); if (!list.some(one => one.key === entry.key && one.value === entry.value)) list.push(entry); }
  // The count of one thing ("ledger/school/48h"). It stays until the world moves on.
  count(key, options) { const value = this.countOf(key, options); this.touch.set(key, value); return value; }
  countOf(key, { of = null } = {}) {
    if (this.zero.has(key) || this.zero.has(key.replace(/\/[^/]*$/, "/*"))) { this.write("0", { key, value: 0, rev: this.rev }); return 0; }
    const kept = this.counts.get(key), today = /\/(today|yesterday)$/.test(key) ? new Date(now()).toDateString() : null;
    if (kept && kept.rev === this.rev && kept.day === today) return kept.value;
    const value = this.next++ * 1000;
    this.counts.set(key, { value, rev: this.rev, day: today });
    for (const form of tokenForms(value)) this.write(form, { key, value, rev: this.rev, of, civil: today });
    return value;
  }
  share(meter, wish) {
    let left = wish;
    if (left === undefined) for (left = 97.3; this.shares.has(left) || this.shares.has(Math.round((100 - left) * 10) / 10); left = Math.round((left - 0.1) * 10) / 10) if (left <= 1) throw new Error("no share is left");
    this.shares.add(left);
    return left;
  }
  // A new reading of a limit. It keeps its period unless that is over or a new one is asked for.
  observe(meter, { left, reset, renew = false, time = now(), single = false } = {}) {
    const rule = METERS[meter], last = this.readings[meter];
    if (!last || renew || last.reset <= now()) reset ??= Math.ceil((now() + rule.length * (rule.length > day ? 0.6 : 0.5)) / hour) * hour;
    const reading = this.readings[meter] = { meter, left: this.share(meter, left), at: time, reset: reset ?? last.reset, rev: ++this.rev };
    this.conflict.delete(meter);
    const entry = { key: "quota/" + meter, value: reading.left, at: reading.at, reset: reading.reset, rev: this.rev };
    for (const form of percentForms(reading.left)) this.write(form, entry);
    const used = Math.round((100 - reading.left) * 10) / 10;
    for (const form of percentForms(used)) this.write(form, { ...entry, key: "used/" + meter, value: used });
    if (meter.startsWith("google/") && !single) for (const other of ["google/weekly", "google/5h"]) if (other !== meter) this.observe(other, { time, single: true });
    return reading;
  }
  use() { this.rev++; }
  // ---- packets
  header(more = {}) {
    const rev = this.rev;
    return { schemaVersion: 1, bootId: this.boot, scopeEpoch: this.epoch, snapshotSeq: ++this.seq, inputRevisions: { codex: rev, claude: rev, t3: rev, ag: rev, backfill: rev },
      asOf: at(now()), validUntil: null, coverage: "complete", refreshState: "ready", refreshPending: false, reasons: [], ...more };
  }
  scopeKey(slot) { return this.org[slot] + "-" + this.plan[slot] + "-" + slot; }
  instanceKey() { return "ag-" + this.epochGoogle; }
  // ClaudeCapacity.cs Measure, in its order.
  state(meter) {
    const r = this.readings[meter];
    if (!r || this.missing.has(meter)) return null;
    return !this.live ? "unverified" : this.conflict.has(meter) ? "conflict" : this.inactive.has(meter) ? "inactive"
      : r.reset <= now() ? "reset_pending" : now() - r.at >= 15 * minute ? "stale" : "active";
  }
  schemePools(slot) {
    return Object.entries(METERS).filter(([, rule]) => rule.slot === slot).map(([meter, rule]) => {
      const r = this.readings[meter], state = this.state(meter);
      if (!state) return null;
      this.touch.set("quota/" + meter, r);
      const active = state === "active", until = active ? at(Math.min(r.reset, r.at + 15 * minute)) : null;
      return { poolKey: this.scopeKey(slot) + ":" + rule.scope, scope: rule.scope, model: null, source: "claude_config_cache", observedAt: at(r.at), resetAt: at(r.reset),
        usedPercent: state === "conflict" ? null : Math.round((100 - r.left) * 10) / 10, fullPercent: active ? 100 : null, remainingPercent: active ? r.left : null, state,
        fullTokens: null, remainingTokens: null, conversionReasons: ["unproven_transition"], ...(this.legacy ? {} : { validUntil: until }) };
    }).filter(Boolean);
  }
  scheme() {
    const ends = [];
    const accounts = ["school", "personal"].map(slot => {
      const pools = this.schemePools(slot), applies = pools.filter(p => p.state !== "inactive");
      for (const p of pools) if (p.state === "active") ends.push(Math.min(Date.parse(p.resetAt), Date.parse(p.observedAt) + 15 * minute));
      const left = p => p.remainingPercent ?? (!this.legacy && ["stale", "reset_pending"].includes(p.state) && p.usedPercent != null ? Math.round((100 - p.usedPercent) * 10) / 10 : null);
      const bottlenecks = (slot === "school" ? ["opus"] : ["opus", "fable"]).map(family => {
        const mine = applies.filter(p => p.scope !== "weekly_opus" || family === "opus"), keys = mine.map(p => p.poolKey);
        const whole = mine.some(p => p.scope === "five_hour") && (slot === "school" || mine.some(p => p.scope === "weekly_all")) && mine.every(p => left(p) != null);
        if (!whole) return { family, applicablePoolKeys: keys, limitingPoolKeys: [], remainingPercent: null, gap: "pool_unavailable" };
        const least = Math.min(...mine.map(left)), limiting = mine.filter(p => left(p) === least).map(p => p.poolKey);
        return mine.every(p => p.remainingPercent != null) ? { family, applicablePoolKeys: keys, limitingPoolKeys: limiting, remainingPercent: least, gap: null }
          : { family, applicablePoolKeys: keys, limitingPoolKeys: limiting, remainingPercent: null, gap: "stale", ...(this.legacy ? {} : { lastRemainingPercent: least }) };
      });
      const total = this.gone.has("scheme48") ? null : this.count(`scheme/${slot}/48h`);
      return { slot, scopeKey: this.scopeKey(slot), state: bottlenecks.some(b => b.gap) || total === null ? "partial" : "ready", reasons: this.live ? [] : ["collector_lag"], pools, bottlenecks,
        history: pools.filter(p => p.usedPercent != null).map(p => ({ poolKey: p.poolKey, scope: p.scope, source: p.source, observedAt: p.observedAt, resetAt: p.resetAt, usedPercent: p.usedPercent, state: "observed" })), historyTruncated: false,
        flow: this.buckets(`flow/${slot}`, 60, 60), models48h: total === null ? [] : [{ model: "claude-opus-5-6", exact: total, subagent: 0, components: {}, reasons: [] }], exact48h: total };
    });
    return { ...this.header({ validUntil: ends.length ? at(Math.min(...ends)) : null }), stage: "A", accounts, unassigned48h: 0, otherAssigned48h: 0 };
  }
  buckets(key, seconds, count) {
    const step = seconds * 1000, end = Math.floor(now() / step) * step, value = this.gone.has(key) ? null : this.count(key);
    return Array.from({ length: count }, (_, i) => ({ from: at(end - (count - i) * step), to: at(end - (count - i - 1) * step), exact: value === null ? null : i === count - 3 ? value : 0, gap: value === null ? "no_coverage" : null }));
  }
  googlePool(meter) {
    const r = this.readings[meter], rule = METERS[meter];
    if (!r || this.missing.has(meter)) return null;
    this.touch.set("quota/" + meter, r);
    const why = this.conflict.has(meter) ? "conflict" : this.googleError ? "unavailable" : now() - r.at > 17 * minute ? "stale" : r.reset <= now() ? "expired" : null;
    const point = { checkedAt: at(r.at), resetAt: at(r.reset), usedPercent: Math.round((100 - r.left) * 10) / 10, remainingPercent: r.left, state: "observed", reasons: [] };
    return { rule, r, why, point, poolKey: this.instanceKey() + ":" + rule.kind };
  }
  observations() {
    const pools = ["google/weekly", "google/5h"].map(meter => this.googlePool(meter)).filter(Boolean);
    const ends = pools.filter(p => !p.why).map(p => Math.min(p.r.reset, p.r.at + 17 * minute));
    return { ...this.header({ validUntil: ends.length ? at(Math.min(...ends)) : null }), instances: [{ instanceKey: this.instanceKey(), state: this.googleError ? "partial" : "ready", reasons: this.googleError ? [this.googleError] : [],
      pools: pools.map(p => ({ poolKey: p.poolKey, poolName: "Gemini Models", groupName: "Gemini Models", windowSeconds: p.rule.seconds, mappingSource: "t3_cache_window_id", current: p.why ? null : p.point,
        history: now() - p.r.at < day ? [p.point] : [], transitions: [], reasons: ["no_proven_binding", "no_scale", ...(p.why ? [p.why] : [])], historyTruncated: false })) }] };
  }
  // ---- the overview packets
  usage(provider) {
    const times = { today: [localMidnight(now()), now()], yesterday: [localMidnight(now(), 1), localMidnight(now())], "48h": [now() - 2 * day, now()], "7d": [now() - 7 * day, now()], "30d": [now() - 30 * day, now()], "90d": [now() - 90 * day, now()], all: [now() - 200 * day, now()] };
    return Object.entries(times).map(([period, [from, to]]) => {
      const lack = this.gone.has(`usage/${provider}/${period}`), exact = lack ? null : this.count(`usage/${provider}/${period}`);
      const details = provider === "deepseek" && exact ? [{ channel: "O1", model: "Flash", exact, input: exact, cached: 0, output: 0 }] : [];
      return { period, from: at(from), to: at(to), exact, openaiEstimatedDelta: null, coverage: lack ? "unavailable" : "complete", reasons: lack ? ["no_coverage"] : [],
        parts: [{ provider, exact, nativeExact: exact, t3Unique: 0, pendingKnown: 0, mismatchCount: 0, coverage: lack ? "unavailable" : "complete", reasons: [], ...(provider === "deepseek" ? { details } : {}) }] };
    });
  }
  panel(view) {
    const gap = (provider, model, slot = null) => ({ provider, scopeKey: null, slot, poolKey: null, model, observedAt: null, resetAt: null, usedPercent: null, remainingPercent: null, fullTokens: null, remainingTokens: null,
      limitingFamilies: [], state: "unavailable", basis: "gap", validUntil: null, reasons: ["balance_unavailable"] });
    const balances = [], lines = [], flows = [], models = [];
    const includes = provider => view === "overview" || view === provider;
    if (includes("openai")) { balances.push(gap("openai", "gpt-6.3-astra"), gap("openai", "gpt-6.2-sol")); models.push({ provider: "openai", model: "gpt-6.3-astra", exact: this.count("models/openai"), reasons: [] }); }
    if (includes("anthropic")) {
      for (const slot of ["school", "personal"]) for (const p of this.schemePools(slot)) {
        balances.push({ ...gap("anthropic", null, slot), scopeKey: this.scopeKey(slot), poolKey: p.poolKey, observedAt: p.observedAt, resetAt: p.resetAt, usedPercent: p.usedPercent, remainingPercent: p.remainingPercent, state: p.state, basis: "native",
          validUntil: p.state === "active" ? at(Math.min(Date.parse(p.resetAt), Date.parse(p.observedAt) + 15 * minute)) : null, reasons: p.state === "active" ? ["unproven_transition"] : [p.state, "unproven_transition"] });
        lines.push({ provider: "anthropic", scopeKey: this.scopeKey(slot), poolKey: p.poolKey, points: p.usedPercent == null ? [] : [{ at: p.observedAt, usedPercent: p.usedPercent, resetAt: p.resetAt, gap: null }], reasons: [], pool: { slot, scope: p.scope, model: null, groupName: null, poolName: null, windowSeconds: null } });
      }
      models.push({ provider: "anthropic", model: "claude-opus-5-6", exact: this.count("models/anthropic"), reasons: [] });
    }
    if (includes("google")) {
      for (const p of ["google/weekly", "google/5h"].map(meter => this.googlePool(meter)).filter(Boolean)) {
        balances.push({ ...gap("google", null), scopeKey: this.instanceKey(), poolKey: p.poolKey, ...(p.why ? { reasons: ["no_scale", p.why] } : { observedAt: p.point.checkedAt, resetAt: p.point.resetAt, usedPercent: p.point.usedPercent, remainingPercent: p.point.remainingPercent,
          state: "observed", basis: "native", validUntil: at(Math.min(p.r.reset, p.r.at + 17 * minute)), reasons: ["no_scale"] }) });
        lines.push({ provider: "google", scopeKey: this.instanceKey(), poolKey: p.poolKey, points: [{ at: p.point.checkedAt, usedPercent: p.point.usedPercent, resetAt: p.point.resetAt, gap: null }], reasons: [], pool: { slot: null, scope: null, model: null, groupName: "Gemini Models", poolName: "Gemini Models", windowSeconds: p.rule.seconds } });
      }
      if (!this.gone.has("models/google")) models.push({ provider: "google", model: "gemini-4-neon", exact: this.count("models/google"), reasons: [] });
    }
    if (includes("deepseek")) models.push({ provider: "deepseek", model: "Flash", exact: this.count("models/deepseek"), reasons: [] });
    for (const provider of ["openai", "anthropic", "google", "deepseek"]) if (includes(provider)) flows.push(this.series(provider, "1h"));
    const usage = view === "overview" ? this.usage("all").map(row => ({ ...row, parts: ["openai", "anthropic", "google", "deepseek"].map(provider => { const lack = row.exact === null || this.gone.has(`usage/${provider}/${row.period}`); return { ...row.parts[0], provider, exact: lack ? null : this.count(`usage/${provider}/${row.period}`), nativeExact: null, ...(lack ? { coverage: "unavailable", reasons: ["no_coverage"] } : {}) }; }) })) : this.usage(view);
    return { balances, usage, quotaHistory: lines, tokenFlow: flows, models48h: models, reasons: [] };
  }
  series(provider, range) { const seconds = provider === "google" && FLOW[range] < 3600 ? 3600 : FLOW[range]; return { provider, bucketSeconds: seconds, buckets: this.buckets(`flow/${provider}/${range}`, seconds, provider === "google" ? 24 : 60), reasons: [] }; }
  overviewBase(more) { return { ...this.header(more), tz: TZ, scope: "all", recordedThroughBySource: { codex: null, claude: null, t3: null, ag: null } }; }
  // QuotaFigures.cs: every pool with its last reading, and why it is not the current one. The code of 4359b0d had no such list.
  quota() {
    return Object.entries(METERS).filter(([meter]) => this.readings[meter] && !this.missing.has(meter)).map(([meter, rule]) => {
      const r = this.readings[meter], google = !rule.slot, part = /^weekly_(?!all)/.test(rule.scope ?? "") ? "." + rule.scope.slice(7) : "";
      const hold = this.conflict.has(meter) ? "conflict" : google ? this.googleError ? "lost" : null
        : !this.live ? "unconfirmed" : this.inactive.has(meter) ? "inactive" : null;
      return { id: (google ? "google.gemini" : "claude." + rule.slot) + (rule.length > day ? ".7d" : ".5h") + part, provider: google ? "google" : "anthropic",
        slot: rule.slot ?? "gemini", minutes: rule.length / minute, source: google ? "antigravity" : "claude_native", left: r.left, readAt: at(r.at),
        staleAt: at(r.at + (google ? 17 : 15) * minute), resetsAt: at(r.reset), hold, state: "none", until: null };
    });
  }
  bootstrap() { return { ...this.overviewBase({ validUntil: at(now() + 5 * minute) }), ...(this.legacy ? {} : { quota: this.quota() }), defaultView: "overview", views: Object.fromEntries(["overview", "openai", "anthropic", "google", "deepseek"].map(view => [view, this.panel(view)])) }; }
  // After another scope the service first sends an empty shape.
  placeholder() { const none = { balances: [], usage: [], quotaHistory: [], tokenFlow: [], models48h: [], reasons: [] }; return { ...this.overviewBase({ coverage: "unavailable", refreshState: "refreshing", refreshPending: true, reasons: ["refresh_pending"] }), defaultView: "overview", views: Object.fromEntries(["overview", "openai", "anthropic", "google", "deepseek"].map(view => [view, structuredClone(none)])) }; }
  heroEstimates() {
    const token = (meter, r) => this.count(`convert/${meter}/${r.left}`);
    const accounts = ["school", "personal"].map(slot => {
      const scope = slot === "school" ? "five_hour" : this.state("personal/five_hour") === "active" ? "five_hour" : "weekly_all", meter = slot + "/" + scope, r = this.readings[meter];
      if (this.state(meter) !== "active") return { slot, windowScope: "", windowLabel: "", remainingPercent: null, observedAt: null, resetsAt: null, apiRefLeftUsd: null, apiRefRoundUsd: null, models: [],
        ...(this.legacy || !r ? {} : { lastObservation: { observedAt: at(r.at), remainingPercent: r.left, windowScope: scope, resetsAt: at(r.reset) } }) };
      return { slot, windowScope: scope, windowLabel: scope === "five_hour" ? "5 小时" : "7 天周窗", remainingPercent: r.left, observedAt: at(r.at), resetsAt: at(r.reset), apiRefLeftUsd: null, apiRefRoundUsd: null,
        models: (slot === "school" ? ["claude-opus-5-6"] : ["claude-opus-5-6", "claude-fable-5-2"]).map(modelId => ({ modelId, label: modelId, windowLabel: "", remainingPercent: r.left, resetsAt: at(r.reset), leftTokens: token(meter + "/" + modelId, r), roundTokens: 99000000, usdPerMillion: 1, apiRefLeftUsd: null, apiRefRoundUsd: null, weightRatio: null })) };
    });
    const windows = ["google/weekly", "google/5h"].map(meter => this.googlePool(meter)).filter(p => p && !p.why).map(p => ({ windowKind: p.rule.kind, windowLabel: p.rule.kind === "weekly" ? "7 天周窗" : "5 小时", poolLabel: "Gemini Models", remainingPercent: p.r.left,
      observedAt: at(p.r.at), resetsAt: at(p.r.reset), leftTokens: token(p.r.meter, p.r), roundTokens: 99000000, apiRefLeftUsd: null, apiRefRoundUsd: null }));
    return { asOf: at(now()), openai: { windowLabel: "主窗", remainingPercent: null, observedAt: null, resetsAt: null, status: "unavailable", apiRefLeftUsd: null, apiRefRoundUsd: null, models: [] }, anthropic: { accounts }, google: { windows } };
  }
  // ---- the native Claude ledger
  totals(key, extra = {}) { const n = this.count(key); return { messages: n ? 9 : 0, totalTokens: n, inputTokens: n, outputTokens: 0, cacheWrite5mTokens: 0, cacheWrite1hTokens: 0, cacheWriteTokens: 0, cacheReadTokens: 0, subagentTokens: 0, subagentMessages: 0, costUsd: n / 1e7, sessions: 2, ...extra }; }
  rolling(slot, hours, generated) {
    const key = `ledger/${slot}/${hours}h`, base = { accountScope: KEY[slot], scope: "main_and_subagents", from: at(generated - hours * hour), to: at(generated), generatedAt: at(generated) };
    if (this.replay) return { ...base, status: "partial", totals: null, models: [], detail: "原生转录还在扫描，只统计已入账的响应。" };
    if (this.gone.has(`ledger/${hours}h`)) return undefined;
    const totals = this.totals(key);
    return { ...base, status: totals.messages ? "observed" : "empty", totals: totals.messages ? totals : null, models: totals.messages ? [{ model: "claude-opus-5-6", label: "Claude Opus 5.6", totals }] : [] };
  }
  nativePools(slot) {
    return Object.entries(METERS).filter(([, rule]) => rule.slot === slot).map(([meter, rule]) => {
      const r = this.readings[meter], state = this.state(meter);
      if (!state) return null;
      const used = Math.round((100 - r.left) * 10) / 10;
      const detail = { unverified: "账户或组织待核对", conflict: "同刻读数不一致", inactive: "此池未生效", reset_pending: "已重置，等待新一轮读数", stale: "当前余量待更新" }[state] ?? null;
      return { limitScope: rule.scope, windowKey: "limit:" + rule.scope, scopeModel: null, source: "claude_config_cache", isActive: state !== "inactive", observedAt: at(r.at), resetsAt: at(r.reset), percent: used, usedPercent: used,
        state: r.reset <= now() ? "expired" : state === "inactive" ? "inactive" : "observed", capacityState: state, capacityDetail: detail, fullPercent: state === "active" ? 100 : null, remainingPercent: state === "active" ? r.left : null,
        ...(state === "stale" && !this.legacy ? { lastObservedRemainingPercent: r.left } : {}) };
    }).filter(Boolean);
  }
  link(slot) { return { status: "verified", accountKey: (slot === "school" ? "a" : "b").repeat(10), orgKey: this.org[slot].repeat(8), plan: this.plan[slot], tier: "x20" }; }
  scopeOf(account) { return account === "current" ? this.desktop ? KEY[this.desktop] : "unavailable" : account; }
  claudeOverview(params) {
    const scope = this.scopeOf(params.get("account")), generated = now(), slot = slotOf(scope), one = Boolean(NAME[slot]), G = `ledger/${slot}/`;
    const accountModels = ["school", "personal"].map(name => ({ accountKey: KEY[name], slot: name, label: NAME[name], isCurrent: name === this.desktop, totals: this.replay ? { messages: 0, totalTokens: 0, costUsd: 0, sessions: 0 } : this.totals(`ledger/${name}/account`), identityMap: this.link(name),
      quota: { status: this.quotaState[name], pools: this.quotaState[name] === "observed" ? this.nativePools(name) : [], ...(this.quotaState[name] === "observed" ? {} : { detail: "尚未完成额度读数的首次核对。" }) },
      recorded24h: this.gone.has("recorded") ? null : { from: at(generated - day), to: at(generated), keepWarmCalls: 7, keepWarmEstimatedUsd: 1.25, verifiedCreditsTokens: this.count(`recorded/${name}`), models: [], weeklyScopedShares: [], poolDeltas: [] } }));
    const none = { messages: 0, totalTokens: 0, costUsd: 0, sessions: 0 }, all = scope === "all";
    const base = { generatedAt: at(generated), capacityMethod: "claude.capacity.v1", accountScope: scope, canCalibrateAccount: one, budgets: {}, limits: {}, accountModels,
      collector: { state: this.replay ? "catching_up" : this.collector, projectRoots: ["D:/one/projects", "D:/two/projects"], filesTracked: 3, lastScanAt: this.replay ? null : at(generated), transcriptScanPending: this.replay },
      coverage: { unreadFiles: { claudeRootsMissing: 0 }, sources: [] }, quotaSummary: { collectorState: "watching", replayPending: false, lastPassAt: at(generated) } };
    if (scope === "unavailable") return { ...base, rolling48HoursExact: { ...this.unavailable(48, generated) }, rolling24HoursExact: this.unavailable(24, generated), rolling1HoursExact: this.unavailable(1, generated), periods: [], models: [], activeBlock: null, fiveHour: null, weekly: null, recentBlocks: [], observedRates7d: [], desktopQuota: null, overlap: null };
    const periods = this.gone.has("ledger/periods") ? [] : [["today", "今日"], ["yesterday", "昨日"], ["7d", "近 7 天"], ["30d", "近 30 天"]].map(([key, label]) => ({ key, label, totals: this.replay ? none : this.totals(G + key) }));
    const models = this.replay ? [] : this.gone.has("ledger/models") ? undefined : [{ model: "claude-opus-5-6", label: "Claude Opus 5.6", totals: this.totals(G + "models"), tokenShare: 1, priced: true, costPerMillionTokens: 1 }];
    const rows = {};
    for (const hours of [48, 24, 1]) { const row = this.rolling(slot, hours, generated); if (row) { row.accountScope = scope; if (all) row.accounts = ["school", "personal"].map(name => ({ accountKey: KEY[name], totals: this.totals(`ledger/${name}/${hours}h`) })); } rows[`rolling${hours}HoursExact`] = row; }
    const block = this.gone.has("ledger/block") || !one || this.replay ? null : { start: at(this.blockStart()), end: at(this.blockStart() + 5 * hour), officialBounds: true, isActive: true };
    return { ...base, ...rows, periods, models, activeBlock: block, fiveHour: block ? { usedTokens: this.count(G + "block"), usedUsd: 8 } : { usedTokens: 0, usedUsd: 0 }, weekly: this.gone.has("ledger/weekly") ? undefined : this.replay ? { usedTokens: 0, usedUsd: 0 } : { usedTokens: this.count(G + "weekly"), usedUsd: 99 },
      recentBlocks: [], observedRates7d: [], desktopQuota: null,
      overlap: this.gone.has("ledger/overlap") ? undefined : { range: params.get("range"), from: at(generated - 7 * day), to: at(generated), timeZone: TZ, claudeTokens: { confirmed: this.count("overlap/" + params.get("range")), unverified: {} } } };
  }
  unavailable(hours, generated) { return { accountScope: "unavailable", scope: "main_and_subagents", status: "unavailable", detail: "桌面账户未确认，请选择账户。", from: at(generated - hours * hour), to: at(generated), generatedAt: at(generated), totals: null, models: [] }; }
  blockStart() { return Math.floor((now() - 90 * minute) / (5 * hour)) * 5 * hour; }
  timeline(params) {
    const slot = slotOf(params.get("account")), hours = Number(params.get("hours")), bucket = Number(params.get("bucketMinutes")), current = params.get("window") === "current";
    const from = current ? this.blockStart() : now() - hours * hour, to = current ? from + 5 * hour : now(), value = this.count(`timeline/${slot}/${current ? "window" : hours}`);
    return { accountScope: params.get("account"), mode: current ? "window" : "range", generatedAt: at(now()), start: at(from), end: at(to), bucketMinutes: bucket, windows: [],
      series: value ? [{ model: "claude-opus-5-6", label: "Claude Opus 5.6", totalTokens: value, costUsd: 1, points: [{ bucketStart: at(from + hour / 2), totalTokens: value, messages: 3 }] }] : [] };
  }
  sessions(params) {
    const slot = slotOf(params.get("account")), empty = this.gone.has("sessions");
    return { accountScope: params.get("account"), generatedAt: at(now()), total: empty ? 0 : 3, sessions: empty ? [] : [{ sessionId: slot, title: (NAME[slot] ?? slot) + "的会话", project: "p", models: ["Claude Opus 5.6"], prompts: 1, messages: 2, totals: this.totals(`sessions/${slot}`), lastAt: at(now()) }] };
  }
  claudeForecast(params) {
    const scope = params.get("account"), stamp = at(now()), head = { provider: "claude", schemaVersion: 3, methodVersion: "claude.capacity.v1", mode: "as_of", generatedAt: stamp, recordedThrough: stamp };
    if (scope === "unavailable") return { ...head, unavailable: true, detail: "额度来源未就绪" };
    const card = slot => ({ ...head, account: this.link(slot), pools: this.nativePools(slot), basisText: "没有套餐与 Token 的兑换率。" });
    return scope === "all" ? { ...head, accounts: ["school", "personal"].map(card) } : card(slotOf(scope));
  }
  // ---- the T3 records
  t3Overview(params) {
    const supplier = params.get("supplier"), range = params.get("range"), key = `t3/${supplier}/${range}`, total = this.gone.has("t3/tokens") ? null : this.count(key), provider = { google: "antigravity", anthropic: "claudeAgent", openai: "codex" }[supplier] ?? "claudeAgent";
    const end = now(), start = end - RANGES[range], bucket = range === "24h" || range === "48h" ? 60 : 1440;
    return { supplier, range, state: this.t3State, generatedAt: at(end), startsAt: at(start), endsAt: at(end), timeZone: TZ, bucketMinutes: bucket, totals: { totalTokens: total, inputTokens: total, outputTokens: 0, turns: 2, tokenStatus: total === null ? "missing" : "complete" },
      timeline: total === null ? [] : [{ startsAt: at(end - 2 * hour), provider, model: "m", turns: 2, totalTokens: total, tokenStatus: "complete" }], coverage: { sourceStatus: "complete", completeTurns: 2, partialTurns: 0, unavailableTurns: 0 },
      sources: [{ name: "T3 A", state: this.t3State === "ready" ? "ready" : "unreadable", instances: [] }],
      models: total === 0 ? [] : [{ provider, instanceId: "i", model: "gemini-4-neon", modelStatus: "observed", observedModels: ["gemini-4-neon"], turns: 2, totalTokens: total, inputTokens: total, outputTokens: 0, tokenStatus: "complete", firstActivityAt: at(end - 3 * hour), lastActivityAt: at(end - 2 * hour) }],
      overlap: { range, scope: "main", from: at(start), to: at(end), timeZone: TZ, claudeTokens: { confirmed: this.count("overlap-t3/" + range), unverified: {} }, codexTokens: { confirmed: this.count("overlap-t3-codex/" + range), unverified: {} } } };
  }
  limits() {
    const windows = ["google/5h", "google/weekly"].filter(meter => !this.missing.has(meter)).map(meter => { const r = this.readings[meter], rule = METERS[meter]; return { id: rule.kind, label: rule.kind, group: "Gemini Models", windowDurationMins: rule.seconds / 60, usedPercent: Math.round((100 - r.left) * 10) / 10, resetsAt: at(r.reset), state: r.reset <= now() ? "expired" : "observed" }; });
    const seen = Math.max(...["google/5h", "google/weekly"].map(meter => this.readings[meter].at)), base = { source: "t3-provider-cache", generatedAt: at(now()), issues: [] };
    if (this.limitsState !== "ready") return { ...base, state: "unavailable", instances: [{ sourceName: "T3 A", instanceId: this.instanceKey(), state: "unavailable", reason: this.limitsState, checkedAt: null, stale: false, windows: [] }] };
    return { ...base, state: "ready", instances: [{ sourceName: "T3 A", instanceId: this.instanceKey(), state: "ready", reason: null, checkedAt: at(seen), stale: now() - seen > 17 * minute, windows }] };
  }
  // ---- by address
  answer(path) {
    const url = new URL(path, "http://x"), params = url.searchParams, route = url.pathname;
    this.touch = new Map();
    const made = this.make(route, params);
    if (made === undefined) return undefined;
    const copy = structuredClone(made);
    if (copy && typeof copy === "object") Object.defineProperty(copy, "carries", { value: this.touch, enumerable: false });
    return copy;
  }
  // When the numbers of one revision stopped being the latest.
  get rev() { return this._rev ?? 1; }
  set rev(value) { this._rev = value; (this.moved ??= [])[value] = now(); }
  replacedAt(rev) { return this.moved[rev + 1] ?? Infinity; }
  make(route, params) {
    switch (route) {
      case "/api/v1/overview/bootstrap": return this.cold ? this.placeholder() : this.bootstrap();
      case "/api/v1/overview/snapshot": return { ...this.overviewBase({ validUntil: at(now() + 5 * minute) }), view: params.get("view") ?? "overview", panel: this.panel(params.get("view") ?? "overview") };
      case "/api/v1/overview/quota-history": { const view = params.get("view") ?? "overview"; return { ...this.overviewBase(), view, days: Number(params.get("days") ?? 1), quotaHistory: this.panel(view).quotaHistory }; }
      case "/api/v1/overview/token-flow": { const view = params.get("view") ?? "overview", range = params.get("range") ?? "1h"; return { ...this.overviewBase(), view, range, bucketSeconds: FLOW[range], tokenFlow: (view === "overview" ? ["openai", "anthropic", "google", "deepseek"] : [view]).map(provider => this.series(provider, range)) }; }
      case "/api/v1/overview/hero-estimates": return this.heroEstimates();
      case "/api/v1/claude/scheme-b": return this.scheme();
      case "/api/v1/t3/antigravity/observations": return this.observations();
      case "/api/v1/claude/overview": return this.claudeOverview(params);
      case "/api/v1/claude/timeline": return this.timeline(params);
      case "/api/v1/claude/sessions": return this.sessions(params);
      case "/api/v1/analytics/quota-forecast": return params.get("provider") === "claude" ? this.claudeForecast(params) : undefined;
      case "/api/v1/t3/overview": return this.t3Overview(params);
      case "/api/v1/t3/antigravity/limits": return this.limits();
      default: return undefined;
    }
  }
}
void known;
