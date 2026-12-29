import { compact, unpack } from "./last-replies.js";
import { unread } from "./last-parts.js";
import { createQuotaFigures } from "./quota-figures.js";
import { heldUsage } from "./usage-hold.js";

export const STORE_SCHEMA = 1;

const bootstrap = "/api/v1/overview/bootstrap";
const snapshot = "/api/v1/overview/snapshot";
const history = "/api/v1/overview/quota-history";
const flow = "/api/v1/overview/token-flow";
const scheme = "/api/v1/claude/scheme-b";
const observations = "/api/v1/t3/antigravity/observations";
const revisions = ["codex", "claude", "t3", "ag", "backfill"];
const headerFields = ["schemaVersion", "bootId", "scopeEpoch", "snapshotSeq", "inputRevisions",
  "asOf", "validUntil", "coverage", "refreshState", "refreshPending", "reasons"];
const overviewBase = ["tz", "scope", "recordedThroughBySource"];
const bodyFields = {
  [bootstrap]: [...overviewBase, "defaultView", "views"],
  [snapshot]: [...overviewBase, "view", "panel"],
  [history]: [...overviewBase, "view", "days", "quotaHistory"],
  [flow]: [...overviewBase, "view", "range", "bucketSeconds", "tokenFlow"],
  [scheme]: ["stage", "accounts", "unassigned48h", "otherAssigned48h"],
  [observations]: ["instances"],
};
const vendors = ["openai", "anthropic", "google", "deepseek"];
const views = ["overview", ...vendors];
const cacheName = "tokenscope-glance-v1";
const cacheVersion = 2, cacheLimit = 512 * 1024;
const packetFields = ["route", "fence", "requestSeq", "navigationId", "coverage", "refreshState", "refreshPending", "reasons"];
const balanceFields = ["remainingPercent", "usedPercent", "fullPercent", "remainingTokens", "fullTokens"];
const accountPattern = /^[A-Za-z0-9._:-]{1,128}$/;
const validHandle = value => typeof value === "string" && accountPattern.test(value);
const validInt = n => Number.isSafeInteger(n) && n >= 0;
const object = value => value !== null && typeof value === "object" && !Array.isArray(value);
const exact = (obj, keys) => object(obj) && Object.keys(obj).length === keys.length
  && keys.every(k => Object.hasOwn(obj, k));
const utc = value => typeof value === "string" &&
  /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?(?:Z|\+00:00)$/.test(value) && Number.isFinite(Date.parse(value));
const nullableUtc = value => value === null || utc(value);
const strings = value => Array.isArray(value) && value.every(x => typeof x === "string");
const validHeader = h => h.schemaVersion === STORE_SCHEMA && typeof h.bootId === "string" && !!h.bootId.trim()
  && validInt(h.scopeEpoch) && validInt(h.snapshotSeq)
  && exact(h.inputRevisions, revisions) && revisions.every(k => validInt(h.inputRevisions[k]))
  && utc(h.asOf) && nullableUtc(h.validUntil)
  && ["complete", "partial", "unavailable"].includes(h.coverage)
  && ["ready", "refreshing", "failed"].includes(h.refreshState)
  && typeof h.refreshPending === "boolean" && strings(h.reasons);
const sameGeneration = (a, b) => !!a && !!b && a.bootId === b.bootId && a.scopeEpoch === b.scopeEpoch;
const dominates = (a, b) => revisions.every(k => a.inputRevisions[k] >= b.inputRevisions[k]);
// Wire data is JSON. Compare arrays in order and object keys independent
// of order without building two sorted copies of every time series.
function samePayload(a, b) {
  if (a === b) return true;
  if (Array.isArray(a)) return Array.isArray(b) && a.length === b.length && a.every((v, i) => samePayload(v, b[i]));
  if (!object(a) || !object(b)) return false;
  const keys = Object.keys(a);
  return keys.length === Object.keys(b).length && keys.every(key => Object.hasOwn(b, key) && samePayload(a[key], b[key]));
}
const zone = () => Intl.DateTimeFormat().resolvedOptions().timeZone;
const normalizedZone = timeZone => new Intl.DateTimeFormat("en", { timeZone }).resolvedOptions().timeZone;
const hasBalance = value => balanceFields.some(k => Number.isFinite(value?.[k]));
// A limit with a balance, of its own or of one of its models, or an account that knows the limit of a model family.
const measured = value => hasBalance(value.current ?? value) || Boolean(value.models?.some(hasBalance)
  || value.bottlenecks?.some(item => Number.isFinite(item.remainingPercent)));
const fenceOf = ({ bootId, scopeEpoch, snapshotSeq, inputRevisions }) => ({ bootId, scopeEpoch, snapshotSeq, inputRevisions });
// A limit without a current balance may have been read since the page last saw it, or before the page was opened. The
// history in the same packet tells, and the reading takes the shape of the row.
function lastRecorded(rows, { key, value }) {
  if (!key.poolScope.startsWith("pool:")) return undefined;
  const line = [...rows.values()].find(row => row.key.poolScope === "hist:" + key.poolScope.slice(5)
    && row.key.provider === key.provider && row.key.accountKey === key.accountKey)?.value;
  const point = (line?.points ?? line?.history)?.findLast(point => Number.isFinite(point.usedPercent)
    && !["missing", "conflict"].includes(point.gap ?? point.state));
  const asOf = point?.at ?? point?.checkedAt ?? point?.observedAt;
  if (!utc(asOf)) return undefined;
  const { usedPercent, resetAt } = point, remainingPercent = Math.round((100 - usedPercent) * 1e6) / 1e6;
  return { asOf, value: Object.hasOwn(value, "current") ? { ...value, current: { ...point, remainingPercent } }
    : { ...value, observedAt: asOf, resetAt, usedPercent, remainingPercent, state: "observed" } };
}
const isView = value => views.includes(value);
const overviewDay = (key, view) => (key.route === bootstrap || key.route === snapshot || key.route === history)
  && view === "overview" && key.timeRange === "1d" && key.poolScope.startsWith("hist:");
// These describe the ledger, independent of the currently signed-in accounts.
// Never carry a balance, a native account projection or a reset into another generation.
const ledger = ({ route, accountKey, poolScope, timeRange }) => (route === bootstrap || route === snapshot)
  && accountKey === "all" && (poolScope === "usage" || poolScope === "models" && timeRange === "48h"
    || poolScope === "flow" && timeRange === "1h");

// An empty list confirms that everyone left. A malformed or ambiguous list cannot say that about anyone.
function historyGroup(group, provider) {
  if (!Array.isArray(group)) return null;
  const scopes = new Set(), refs = new Set(), slots = new Set();
  for (const member of group) {
    if (!exact(member, ["scopeKey", "slot", "historyRef"])) return null;
    const { scopeKey, slot, historyRef } = member;
    if (!validHandle(scopeKey) || scopes.has(scopeKey) || !validHandle(historyRef) || refs.has(historyRef)) return null;
    if (provider === "google" ? slot !== null : !["personal", "school"].includes(slot) || slots.has(slot)) return null;
    scopes.add(scopeKey);
    refs.add(historyRef);
    slots.add(slot);
  }
  return group;
}

function memberRef(line, groups) {
  const { provider, scopeKey, pool, slot = pool?.slot } = line;
  return groups?.[provider]?.find(m => m.scopeKey === scopeKey && (slot == null || m.slot === slot))?.historyRef;
}

export function historyMembers(groups) {
  if (!exact(groups, ["anthropic", "google"])) return undefined;
  return { anthropic: historyGroup(groups.anthropic, "anthropic"), google: historyGroup(groups.google, "google") };
}

export function storeKey(ns, provider, accountKey, poolScope, timeRange, resetAtOrBucket) {
  const { route, canonicalTz } = ns;
  const parts = [route, canonicalTz, provider, accountKey, poolScope, timeRange, resetAtOrBucket];
  if (!route?.startsWith("/") || /[?#]/.test(route) || !accountPattern.test(accountKey)
      || !parts.every(p => typeof p === "string" && p.length)) throw new TypeError("Invalid supplier cache key");
  return Object.freeze({ route, canonicalTz, provider, accountKey, poolScope, timeRange, resetAtOrBucket,
    id: parts.map(encodeURIComponent).join("|") });
}

// A bare overview data route means its default view, never the most recent caller.
function statusKey(path, { view } = {}) {
  if (path === bootstrap || path === scheme || path === observations) return path;
  const url = new URL(path, "http://localhost");
  const route = url.pathname;
  if (![snapshot, history, flow].includes(route)) return route;
  const scope = route + "?view=" + (url.searchParams.get("view") ?? view ?? "overview");
  const range = url.searchParams.get("range");
  return route === flow && range ? scope + "&range=" + encodeURIComponent(range) : scope;
}

// A chart asks about its own period. A caller without a period still gets
// the latest header for its view, as it did before per-period outcomes.
function statusScopes(scope) {
  const at = scope.indexOf("&range=");
  return at < 0 ? [scope] : [scope, scope.slice(0, at)];
}

function project(route, packet, params) {
  const rows = new Map();
  const ns = { route, canonicalTz: route.startsWith("/api/v1/overview/") ? packet.tz : "-" };
  let projectionView;
  function add(provider, accountKey, poolScope, timeRange, suffix, value, validUntil = null, asOf = packet.asOf) {
    const key = storeKey(ns, provider, accountKey, poolScope, timeRange, suffix);
    const old = rows.get(key.id);
    if (old?.view === "overview" && projectionView !== "overview") return;
    rows.set(key.id, { key, value, asOf, validUntil, view: projectionView });
  }
  function putBalance(provider, account, poolKey, resetAt, value, validity, asOf) {
    if (!nullableUtc(validity)) throw new TypeError("Invalid balance expiry");
    const poolScope = "pool:" + (poolKey ?? "none");
    const suffix = "r:" + (resetAt ?? "none");
    const key = storeKey(ns, provider, account, poolScope, "now", suffix);
    const prior = rows.get(key.id);
    // W4 may quote two model alternatives against one pool. Preserve both
    // without adding a model dimension to the canonical pool identity.
    if (prior && !samePayload(prior.value, value)) {
      const { models, ...first } = prior.value;
      const alternatives = models ?? [first];
      if (!alternatives.some(model => samePayload(model, value))) {
        prior.value = { ...first, models: [...alternatives, value] };
      }
      if (validity === null || (prior.validUntil !== null && Date.parse(validity) < Date.parse(prior.validUntil))) {
        prior.validUntil = validity;
      }
      return;
    }
    if (!prior) add(provider, account, poolScope, "now", suffix, value, validity, asOf ?? packet.asOf);
  }
  function checkProvider(provider, view) {
    if (!vendors.includes(provider) || (view !== "overview" && provider !== view)) throw new TypeError("Wrong provider");
  }
  function putHistory(lines, view, days) {
    for (const line of lines) {
      checkProvider(line.provider, view);
      const account = line.scopeKey ?? (line.provider === "anthropic" ? "none" : "all");
      add(line.provider, account, "hist:" + (line.poolKey ?? "none"), days + "d", "seg", line);
    }
  }
  function putFlow(series, view, range, bucketSeconds) {
    for (const item of series) {
      checkProvider(item.provider, view);
      add(item.provider, "all", "flow", range, "b:" + bucketSeconds, item);
    }
  }
  function putPanel(panel, view) {
    projectionView = view;
    for (const balance of panel.balances) {
      const { provider, scopeKey, slot, poolKey, resetAt, observedAt } = balance;
      checkProvider(provider, view);
      const account = scopeKey ?? (provider === "anthropic" ? (slot ? "slot:" + slot : "none") : "all");
      putBalance(provider, account, poolKey, resetAt, balance, balance.validUntil ?? null, observedAt);
    }
    for (const period of panel.usage) {
      add(view === "overview" ? "all" : view, "all", "usage", period.period, "d:" + (period.from ?? "none"), period);
    }
    putHistory(panel.quotaHistory, view, 1);
    putFlow(panel.tokenFlow, view, "1h", 60);
    for (const provider of view === "overview" ? vendors : [view]) {
      add(provider, "all", "models", "48h", "roll", panel.models48h.filter(item => item.provider === provider));
    }
  }

  if (route.startsWith("/api/v1/overview/")) {
    if (typeof packet.tz !== "string" || !packet.tz || packet.scope !== "all"
        || !exact(packet.recordedThroughBySource, revisions.slice(0, 4))) throw new TypeError("Invalid overview base");
    if (route === bootstrap) {
      const available = Object.hasOwn(packet.views, "deepseek") ? views : views.slice(0, -1);
      if (packet.defaultView !== "overview" || !exact(packet.views, available)) throw new TypeError("Invalid bootstrap");
      for (const view of available) putPanel(packet.views[view], view);
    } else {
      const view = params.get("view") ?? "overview";
      if (packet.view !== view || !isView(view)) throw new TypeError("Invalid response view");
      projectionView = view;
      if (route === snapshot) putPanel(packet.panel, view);
      if (route === history) {
        if (packet.days !== Number(params.get("days") ?? 1)) throw new TypeError("Wrong history window");
        putHistory(packet.quotaHistory, view, packet.days);
      }
      if (route === flow) {
        const range = params.get("range") ?? "1h";
        const seconds = { "1h": 60, "6h": 300, "24h": 900, "7d": 3600, "30d": 14400, "90d": 43200 }[range];
        if (packet.range !== range || packet.bucketSeconds !== seconds) throw new TypeError("Wrong flow window");
        putFlow(packet.tokenFlow, view, range, seconds);
      }
    }
  } else if (route === scheme) {
    if (packet.stage !== "A" || !Array.isArray(packet.accounts)
        || packet.accounts.map(a => a.slot).join("|") !== "school|personal") throw new TypeError("Invalid account slots");
    for (const { slot, scopeKey, state, reasons, exact48h, partial48h, historyTruncated, bottlenecks, pools, history, flow, models48h } of packet.accounts) {
      if (scopeKey !== null && !accountPattern.test(scopeKey)) throw new TypeError("Invalid account scope");
      // Every limit runs out by itself. The bottlenecks of an account hold until its first one does.
      const ends = pools.map(pool => pool.validUntil).filter(Boolean).sort((a, b) => Date.parse(a) - Date.parse(b));
      add("anthropic", slot, "usage", "48h", "d:none",
        { slot, scopeKey, state, reasons, exact48h, partial48h, historyTruncated, bottlenecks }, ends[0] ?? packet.validUntil);
      for (const { validUntil, ...pool } of pools) {
        putBalance("anthropic", slot, pool.poolKey, pool.resetAt, { ...pool, slot, scopeKey }, validUntil ?? packet.validUntil, pool.observedAt);
      }
      const readings = new Map();
      for (const point of history) {
        if (!readings.has(point.poolKey)) readings.set(point.poolKey, []);
        readings.get(point.poolKey).push(point);
      }
      for (const [poolKey, points] of readings) {
        add("anthropic", slot, "hist:" + poolKey, "24h", "seg", { poolKey, scopeKey, points, historyTruncated });
      }
      add("anthropic", slot, "flow", "1h", "b:60", { scopeKey, bucketSeconds: 60, buckets: flow });
      add("anthropic", slot, "models", "48h", "roll", models48h);
    }
    const { unassigned48h, otherAssigned48h } = packet;
    add("anthropic", "all", "unassigned", "48h", "d:none", { unassigned48h, otherAssigned48h });
  } else {
    for (const { instanceKey, state: instanceState, reasons: instanceReasons, pools } of packet.instances) {
      for (const { current, history, transitions, ...pool } of pools) {
        const metadata = { instanceKey, instanceState, instanceReasons, ...pool };
        putBalance("google", instanceKey, pool.poolKey, current?.resetAt, { ...metadata, current }, packet.validUntil, current?.checkedAt);
        add("google", instanceKey, "hist:" + pool.poolKey, "24h", "seg", { ...metadata, history, transitions });
      }
    }
  }
  return { ns, rows };
}

export function createSupplierStore({ fetchJson, now = () => Date.now(), storage = null, navigationId,
  schedule = {}, includeQuickLook = false, drawn = null }) {
  const timeout = schedule.timeout ?? ((fn, ms) => setTimeout(fn, ms));
  const cancel = schedule.cancel ?? (id => clearTimeout(id));
  const entries = new Map();
  const historyLines = new WeakMap();
  // A retained day can contain readings from several packets. Keep the original
  // record with each line, including its clock, independently of the live index.
  const dayRecords = new WeakMap();
  let retainedDay, restoredChecks, dayChanged = false, dayRead = false, lastLedger = [];
  const inflight = new Map();
  const latestRequest = new Map();
  const selections = new Map();
  const displayed = new Map();
  const headers = new Map();
  let quickLook = null;
  const outcomes = new Map();
  const owned = new Map(); // request membership; an authoritative response can remove obsolete reset/day keys
  const aliases = new Map();
  const retiredBoots = new Set();
  const subscribers = new Set();
  const changes = new Map();
  const rejected = { schema: 0, superseded: 0, stale_boot: 0, epoch: 0,
    reorder: 0, revision_regress: 0, same_seq_mismatch: 0 };
  let persistedFence = null;
  let server = null, accepted = 0, bytes = 0, seq = 0, lastAcceptance = 0, overviewAt = 0;
  let failures = 0, disconnected = false, disposed = false, notification = false;
  let expiryTimer, revision = 0, lastStored;
  let version = 0, expiresAt = Infinity;
  let warm, warmStarted = false, warmComplete = false, warmQueued = false;
  const figures = createQuotaFigures({ now, setTimer: timeout, clearTimer: cancel });
  const encoder = new TextEncoder();
  const sizeOf = text => /[^\x00-\x7f]/.test(text) ? encoder.encode(text).byteLength : text.length;

  function exposed(entry) {
    const value = entry.value;
    // The tables use readAt to date a previous reading. Keep these display
    // labels out of the original wire rows and subsequent saves.
    if (entry.key.poolScope === "models" && (entry.carriedDay || entry.historicalReading) && ledger(entry.key)) {
      const reading = entry.historicalReading ?? entry;
      return { ...entry, value: reading.value.map(row => ({ ...row, readAt: reading.asOf })) };
    }
    if ((entry.carriedDay || entry.heldUsage) && entry.key.poolScope === "usage" && ledger(entry.key))
      return { ...entry, value: { ...value, ...(entry.carriedDay && { readAt: entry.asOf }),
        ...(entry.heldUsage && { heldUsage: entry.heldUsage }) } };
    // Keep the wire value intact for comparisons and for older readers of the same cache.
    if (entry.historyRef && entry.key.poolScope.startsWith("hist:")) {
      const { historyRef, ...view } = entry;
      let line = historyLines.get(value);
      if (line?.historyRef !== historyRef) {
        line = { ...value, historyRef };
        historyLines.set(value, line);
      }
      view.value = line;
      return view;
    }
    const isPool = entry.key.poolScope.startsWith("pool:");
    const pool = value?.current ?? value;
    const models = isPool && value?.models;
    const bottlenecks = entry.key.route === scheme && entry.key.poolScope === "usage" && value.bottlenecks;
    const live = (isPool || bottlenecks) && measured(value);
    const reason = live && (disconnected ? "disconnected"
      : entry.validUntil !== null && now() >= Date.parse(entry.validUntil) ? "expired" : null);
    if (!reason) return entry.historicalReading && !live
      ? { ...entry, withdrawalReason: entry.historicalReason ?? "expired" } : entry;
    const withdraw = source => ({ ...source, ...Object.fromEntries(balanceFields.filter(k => k in source).map(k => [k, null])),
      state: "withdrawn", reasons: [...new Set([...(source.reasons ?? []), reason])] });
    const projected = bottlenecks ? { ...value, bottlenecks: bottlenecks.map(item =>
      item.remainingPercent == null ? item : { ...item, remainingPercent: null, gap: reason }) }
      : Object.hasOwn(value, "current") ? { ...value, current: withdraw(pool) }
      : { ...withdraw(value), ...(models ? { models: models.map(withdraw) } : {}) };
    return { ...entry, value: projected, withdrawalReason: reason,
      historicalReading: { asOf: entry.asOf, value } };
  }

  function changed(entry) {
    version++;
    if (entry) changes.set(entry.key.id, entry);
    if (notification) return;
    notification = true;
    queueMicrotask(() => {
      notification = false;
      const batch = [...changes.values()].map(exposed);
      changes.clear();
      for (const { filter, listener } of [...subscribers]) {
        const matches = batch.filter(filter);
        if (!batch.length || matches.length) listener(matches);
      }
    });
  }

  function armExpiry() {
    cancel(expiryTimer);
    if (disposed) return;
    const at = now();
    let next = Infinity;
    for (const { entry } of entries.values()) {
      if (entry.validUntil == null) continue;
      const until = Date.parse(entry.validUntil);
      if (until > at && until < next) next = until;
    }
    expiresAt = next;
    if (Number.isFinite(next)) expiryTimer = timeout(() => {
      for (const { entry } of entries.values()) {
        if (entry.validUntil == null) continue;
        const until = Date.parse(entry.validUntil);
        if (until > at && until <= now()) changed(entry);
      }
      armExpiry();
    }, Math.min(2147483647, next - at));
  }

  function remove(id) {
    const record = entries.get(id);
    if (!record) return;
    entries.delete(id);
    bytes -= record.bytes;
    changed(record.entry);
  }

  // A repeat keeps its data revision, but must advance delivery time and
  // requestSeq for consumers that group a complete response. The value is
  // nearly all of an entry, and most values of a packet are the ones of the
  // packet before it. Their size is known, so only the fields around them
  // are encoded again.
  function insert(entry, { repeat = null, valueBytes } = {}) {
    const { value, ...fields } = entry;
    valueBytes ??= sizeOf(JSON.stringify(value) ?? "");
    const size = valueBytes + sizeOf(JSON.stringify(fields)) + ',"value":'.length;
    // One entry may take a quarter of the store. OpenAI's quota history alone has 560 KB in daily use: refused,
    // it was read ahead for nothing and read once more when its page was opened.
    if (size > 1024 * 1024) return false;
    remove(entry.key.id);
    entries.set(entry.key.id, { entry, bytes: size, valueBytes, revision: repeat?.revision ?? ++revision });
    bytes += size;
    while (entries.size > 256 || bytes > 4 * 1024 * 1024) remove(entries.keys().next().value);
    changed(entry);
    return true;
  }

  // The page may be open in two tabs. Each writes its own copy whole, never parts of the other's. The one with the later
  // overview stays, whichever closes first and whatever run of the service it came from: all of them read this PC's clock.
  // On one and the same overview it is the one that has since heard more of the lists of the ranges.
  const lastList = checked => Math.max(-1, ...Object.values(checked ?? {}));
  function keptByAnother(stored, current, checked) {
    try {
      const saved = JSON.parse(stored.slice(0, 1000).split(',"packets":[')[0] + "}"), { bootId, scopeEpoch, snapshotSeq } = saved.fence;
      const theirs = saved.overviewAt ?? saved.savedAt;
      // A copy from a clock that has since been set back does not stay for ever.
      if (saved.v !== cacheVersion || theirs > now()) return false;
      if (theirs !== overviewAt) return theirs > overviewAt;
      return bootId === current.bootId && (scopeEpoch - current.scopeEpoch
        || lastList(saved.checked) - lastList(checked) || snapshotSeq - current.snapshotSeq) > 0;
    } catch { return false; }
  }

  // Leaves out when and by which page and request a copy was made.
  const contentOf = text => text?.slice(text.indexOf(',"overviewAt":')).replace(/"requestSeq":(?:\d+|null),"navigationId":"[^"]*"/g, "");

  // An explicit day is delivered by the range loader, outside the live store.
  // Index only that accepted day's own rows. A missing member reuses the
  // record of its earlier reading, including the original route and time.
  function indexDay(tz, packet) {
    if (packet.days !== 1 || !validHeader(packet)) return;
    let rows;
    try { ({ rows } = project(history, { ...packet, tz }, new URLSearchParams())); } catch { return; }
    const fence = fenceOf(packet), { coverage, refreshState, refreshPending, reasons } = packet;
    const members = historyMembers(packet.historyMembers);
    const previous = new Map();
    for (const line of retainedDay?.rows ?? []) {
      const record = dayRecords.get(line);
      if (record?.entry.route === history) previous.set(record.entry.key.id, record);
    }
    for (const row of rows.values()) {
      const old = previous.get(row.key.id);
      const entry = { ...row, historyRef: memberRef(row.value, members), fence, route: history, requestSeq: null, navigationId,
        coverage, refreshState, refreshPending, reasons };
      // A restored record also has receipt and provenance fields. Compare
      // the reading itself, independent of which page received it.
      const repeat = old && samePayload(old.entry.fence, fence) && Object.keys(entry).every(name =>
        name === "fence" || name === "navigationId" || samePayload(old.entry[name], entry[name]));
      dayRecords.set(row.value, repeat ? old : { revision: ++revision, entry });
    }
  }

  // A supplier snapshot can arrive between two empty overviews or just
  // before close. It replaces only its own view, never the four-way ledger.
  function measuredLedger() {
    const current = [...entries.values()].filter(({ entry }) => ledger(entry.key) && !unread(entry));
    if (!current.length) return lastLedger;
    if (!lastLedger.length) return current;
    const group = ({ entry }) => JSON.stringify([entry.route, entry.key.canonicalTz, entry.view]);
    const renewed = new Set(current.map(group));
    return current.concat(lastLedger.filter(record => !renewed.has(group(record))
      && unread(entries.get(record.entry.key.id)?.entry)));
  }

  // Written when the window is hidden or closed, for the next time it is opened. The numbers of every source come
  // first. The long series of the charts follow while there is room for them.
  function save() {
    // A range may already have answered against the restored generation
    // before the first store request completes. It updates only its day.
    const current = server ?? ((dayChanged || dayRead) && persistedFence);
    if (!storage || disposed || !current) return;
    const day = sameGeneration(retainedDay?.fence, current) && retainedDay;
    // An unread overview by itself must leave the old page intact. A checked
    // withdrawal has already changed that page.
    const waiting = unread(headers.get(bootstrap));
    if (waiting && headers.has(bootstrap) && !dayChanged) return;
    const held = waiting ? measuredLedger().filter(({ entry }) => !day || entry.key.canonicalTz === day.tz) : [];
    const checks = day ? [...day.members].filter(([, group]) => group.list || group.excluded) : [];
    const checked = Object.fromEntries(checks.map(([provider, group]) => [provider, group.seq]));
    const records = [...entries.values()].filter(({ entry: { fence, key, view } }) => fence
      && !(day && key.canonicalTz === day.tz && overviewDay(key, view))
      && !(held.length && (!day || key.canonicalTz === day.tz) && ledger(key)));
    records.push(...held);
    // Use exactly the last readings still owned by each member. The index
    // above contains the unmodified wire reply, which can lack a member or
    // predate the list from a different range.
    if (day) for (const line of day.rows) {
      const record = dayRecords.get(line);
      if (!record || day.gone(line)) continue;
      const account = line.provider === "anthropic" && day.account(line);
      records.push(account ? { ...record, entry: { ...record.entry, account } } : record);
    }
    const contents = records.map(({ revision }) => revision).sort((a, b) => a - b).join() + JSON.stringify(checked);
    if (sameGeneration(lastStored?.fence, current) && lastStored.contents === contents) return;
    let stored;
    try { stored = storage.getItem(cacheName); } catch { /* write anyway */ }
    if (keptByAnother(stored, current, checked)) return;
    // The entries of one packet share its fence and its other header fields.
    const packets = new Map();
    for (const { entry } of records) {
      if (!packets.has(entry.fence)) packets.set(entry.fence, []);
      packets.get(entry.fence).push(entry);
    }
    const opened = object => JSON.stringify(object).slice(0, -1);
    const head = opened({ v: cacheVersion, savedAt: now(), navigationId, overviewAt, fence: current,
      checked: checks.length ? checked : undefined });
    const tail = checks.length ? ',"members":' + JSON.stringify(Object.fromEntries(
      checks.map(([provider, group]) => [provider, group.list ?? { excluded: group.excluded }]))) + "}" : "}";
    const heads = new Map([...packets].map(([fence, [entry]]) => [fence, opened({ canonicalTz: entry.key.canonicalTz,
      carriedDay: sameGeneration(fence, current) ? undefined : true,
      ...Object.fromEntries(packetFields.map(name => [name, entry[name]])) })]));
    let room = cacheLimit - head.length - tail.length - [...heads.values()].reduce((sum, text) => sum + text.length + 12, 24);
    if (room < 0) return;
    const rows = new Map(), stages = [];
    for (const series of [false, true]) {
      for (const { entry } of records) {
        if (entry.key.poolScope.startsWith("hist:") !== series) continue;
        const { provider, accountKey, poolScope, timeRange, resetAtOrBucket } = entry.key;
        const { value, asOf, validUntil, view, historicalReading, historicalReason, historyRef, account, heldUsage } = entry;
        const text = compact({ key: [provider, accountKey, poolScope, timeRange, resetAtOrBucket],
          value, asOf, validUntil, view, historicalReading, historicalReason, historyRef, account, heldUsage });
        if (text.length >= room) continue;
        room -= text.length + 1;
        rows.set(entry, text);
      }
      stages.unshift(head + ',"packets":[' + [...packets].map(([fence, list]) => heads.get(fence) + ',"rows":['
        + list.flatMap(entry => rows.get(entry) ?? []).join() + "]}").join() + "]" + tail);
    }
    for (const text of stages) {
      try {
        // Reopened on the very same overview there is nothing to write but another time of saving.
        if (contentOf(text) !== contentOf(stored)) storage.setItem(cacheName, text);
        lastStored = { fence: current, contents };
        dayChanged = dayRead = false;
        return;
      } catch { /* private or full storage; the numbers alone may still fit */ }
    }
  }

  function restore() {
    if (!storage) return;
    try {
      const raw = storage.getItem(cacheName);
      if (!raw || raw.length > cacheLimit) return;
      const saved = JSON.parse(raw);
      if (saved.v !== cacheVersion || !validInt(saved.savedAt) || !Array.isArray(saved.packets)
          || typeof saved.fence?.bootId !== "string" || !saved.fence.bootId
          || !validInt(saved.fence.scopeEpoch) || !validInt(saved.fence.snapshotSeq)
          || !exact(saved.fence.inputRevisions, revisions)
          || !revisions.every(k => validInt(saved.fence.inputRevisions[k]))) return;
      for (const { rows, canonicalTz, ...shared } of saved.packets) {
        if (!Object.hasOwn(bodyFields, shared.route) || !shared.fence) continue;
        // Carried rows keep their own fence and cutoff. They cannot order live
        // packets in this generation. Older readers only use the day lines.
        if (!sameGeneration(shared.fence, saved.fence) && shared.carriedDay !== true) continue;
        for (const row of rows) {
          const { key: parts, historyRef, account, ...entry } = unpack(row);
          if (!utc(entry.asOf) || !nullableUtc(entry.validUntil)) continue;
          const key = storeKey({ route: shared.route, canonicalTz }, ...parts);
          if (shared.carriedDay && !overviewDay(key, entry.view) && !ledger(key)) continue;
          if (validHandle(historyRef) && overviewDay(key, entry.view)
              && shared.fence.bootId === saved.fence.bootId && ["google", "anthropic"].includes(key.provider)
              && entry.value?.scopeKey === key.accountKey)
            entry.historyRef = historyRef;
          if (key.provider === "anthropic" && overviewDay(key, entry.view) && entry.value?.scopeKey === key.accountKey
              && typeof account === "string" && /^[a-f0-9]{10}$/.test(account)) entry.account = account;
          insert({ ...entry, ...shared, key, receivedAt: saved.savedAt, provenance: "persisted" });
        }
        if (canonicalTz !== "-" && !aliases.has(zone())
            && normalizedZone(canonicalTz) === normalizedZone(zone())) aliases.set(zone(), canonicalTz);
      }
      if (entries.size) {
        persistedFence = saved.fence;
        overviewAt = validInt(saved.overviewAt) ? saved.overviewAt : saved.savedAt;
        restoredChecks = [];
        for (const name of ["anthropic", "google", "school", "personal"]) {
          const seq = saved.checked?.[name], group = saved.members?.[name];
          if (!validInt(seq)) continue;
          if (["school", "personal"].includes(name) && exact(group, ["excluded"])) {
            const { excluded } = group;
            if (exact(excluded, ["scopeKey", "historyRef"]) && validHandle(excluded.scopeKey)
                && (excluded.historyRef === null || validHandle(excluded.historyRef)))
              restoredChecks.push([name, { seq, excluded }]);
            continue;
          }
          const list = historyGroup(group, name);
          if (!list) continue;
          if (["school", "personal"].includes(name) && (list.length !== 1 || list[0].slot !== name)) continue;
          restoredChecks.push([name, { seq, list }]);
        }
      }
    } catch { /* ignore unreadable snapshots */ }
  }

  // The page of the last look could not be drawn, for example because another version of this page left it.
  function forget() {
    persistedFence = null;
    retainedDay = restoredChecks = null;
    dayChanged = dayRead = false;
    lastLedger = [];
    for (const [id, { entry }] of entries) if (entry.provenance === "persisted") remove(id);
  }

  function peek(key) {
    const record = entries.get(key.id);
    if (!record) return null;
    entries.delete(key.id);
    entries.set(key.id, record);
    const result = exposed(record.entry);
    if (storage && overviewDay(key, result.view) && object(result.value))
      dayRecords.set(result.value, record);
    return result;
  }

  function query({ ns, ...fields } = {}) {
    const tests = Object.entries(fields), keys = [];
    for (const { entry: { key } } of entries.values()) {
      if (ns && (key.route !== ns.route || key.canonicalTz !== ns.canonicalTz)) continue;
      if (tests.every(([field, value]) => value === undefined || key[field] === value)) keys.push(key);
    }
    return keys.map(peek);
  }

  function latest(tuple, namespaces) {
    const parts = Array.isArray(tuple) ? tuple
      : [tuple.provider, tuple.accountKey, tuple.poolScope, tuple.timeRange, tuple.resetAtOrBucket];
    const id = JSON.stringify([parts, namespaces]);
    const candidates = namespaces.map(ns => peek(storeKey(ns, ...parts)))
      .filter(entry => entry?.fence && (!server || sameGeneration(entry.fence, server)));
    let winner = candidates.find(entry => entry.key.id === displayed.get(id)) ?? candidates[0];
    for (const candidate of candidates) {
      if (candidate === winner || !sameGeneration(winner.fence, candidate.fence) || !dominates(candidate.fence, winner.fence)) continue;
      if (!dominates(winner.fence, candidate.fence) || candidate.fence.snapshotSeq > winner.fence.snapshotSeq) winner = candidate;
    }
    if (winner) {
      displayed.delete(id);
      displayed.set(id, winner.key.id);
      if (displayed.size > 256) displayed.delete(displayed.keys().next().value);
    }
    return winner ?? null;
  }

  function setDisconnected(next) {
    if (next === disconnected) return;
    disconnected = next;
    for (const { entry } of entries.values()) {
      if (entry.validUntil || entry.key.poolScope.startsWith("pool:")) changed(entry);
    }
    changed();
  }

  function report(status, reason, scope) {
    const result = { status, reason, route: scope.split("?")[0] };
    if (status !== "aborted") for (const key of statusScopes(scope)) outcomes.set(key, result);
    return result;
  }

  function reject(reason, scope) {
    rejected[reason]++;
    changed();
    return report("rejected", reason, scope);
  }

  function clearGeneration(fence) {
    quickLook = null;
    restoredChecks = null;
    for (const [id, { entry }] of entries) if (entry.fence && !sameGeneration(entry.fence, fence)) remove(id);
    headers.clear();
    outcomes.clear();
    owned.clear();
    displayed.clear();
  }

  function accept(packet, request, route, params, issued, requestKey, scope) {
    const optedIn = includeQuickLook && route === bootstrap && object(packet);
    const hasLook = optedIn && Object.hasOwn(packet, "quickLook");
    const hasQuota = optedIn && Array.isArray(packet.quota);
    const hasMembers = optedIn && Object.hasOwn(packet, "historyMembers");
    if (!exact(packet, [...headerFields, ...bodyFields[route], ...(hasLook ? ["quickLook"] : []),
          ...(hasQuota ? ["quota"] : []), ...(hasMembers ? ["historyMembers"] : [])])
        || !validHeader(packet)) return reject("schema", scope);
    let projection;
    try { projection = project(route, packet, params); } catch { return reject("schema", scope); }
    if ((latestRequest.get(requestKey) ?? 0) > request) return reject("superseded", scope);
    const fence = fenceOf(packet);
    const prior = server ?? persistedFence;
    if (prior && prior.bootId !== fence.bootId) {
      if (route !== bootstrap || issued !== lastAcceptance || retiredBoots.has(fence.bootId)) return reject("stale_boot", scope);
      retiredBoots.add(prior.bootId);
    }
    if (prior?.bootId === fence.bootId && fence.scopeEpoch < prior.scopeEpoch) return reject("epoch", scope);
    // Keep the original aggregate records before a generation change or a
    // blank bootstrap removes them. Repeated blanks have nothing to add.
    if (storage && prior && (!sameGeneration(prior, fence) || route === bootstrap && unread(packet)))
      lastLedger = measuredLedger();
    if (!sameGeneration(prior, fence)) {
      clearGeneration(fence);
      const restarted = Boolean(prior) && prior.bootId !== fence.bootId;
      if (!hasQuota || restarted && unread(packet)) figures.anew(restarted);
    }
    const { rows, ns } = projection;
    const previousHeader = hasMembers && headers.get(bootstrap);
    const members = hasMembers && (!previousHeader || fence.snapshotSeq >= previousHeader.snapshotSeq && dominates(fence, previousHeader))
      && historyMembers(packet.historyMembers);
    const { coverage, refreshState, refreshPending, reasons } = packet;
    const receivedAt = now();
    const membership = route === observations
      ? route + "?instance=" + (params.get("instanceKey") ?? "") : requestKey;
    // A restored namespace has no in-memory request membership yet. Match
    // the authoritative projection, not the moving reset, day or query dates.
    const previousSet = owned.get(membership) ?? new Map();
    for (const { entry } of entries.values()) {
      const { key } = entry;
      if (entry.provenance !== "persisted" || key.route !== route || key.canonicalTz !== ns.canonicalTz) continue;
      if ([snapshot, history, flow].includes(route) && entry.view !== packet.view) continue;
      if (route === history && key.timeRange !== packet.days + "d") continue;
      if (route === flow && key.timeRange !== packet.range) continue;
      if (route === observations && params.has("instanceKey") && key.accountKey !== params.get("instanceKey")) continue;
      previousSet.set(key.id, entry.fence.snapshotSeq);
    }
    const nextSet = new Map();
    // The end of its window is part of a balance's key. Its last reading belongs to the limit, also when the next
    // packet names another end or none.
    const limit = ({ key: { provider, accountKey, poolScope, timeRange }, value }) =>
      JSON.stringify([provider, accountKey, poolScope, timeRange, value.scopeKey]);
    const readings = new Map();
    // Usage belongs to the ledger, independent of the login. A blank bootstrap
    // may already have removed the last measured packet from the live index.
    const counts = storage && (route === bootstrap || route === snapshot) ? new Map() : null;
    function rememberUsage(entry) {
      const { key } = entry;
      if (key.poolScope === "usage" && ledger(key) && key.route === route && key.canonicalTz === ns.canonicalTz && !unread(entry))
        counts.set(key.provider + ":" + key.timeRange, entry);
    }
    if (counts) for (const { entry } of lastLedger) rememberUsage(entry);
    for (const { entry } of entries.values()) {
      if (counts) rememberUsage(entry);
      if (entry.key.route !== route || entry.key.canonicalTz !== ns.canonicalTz || !entry.key.poolScope.startsWith("pool:")) continue;
      const before = readings.get(limit(entry));
      if (!before || Date.parse(entry.asOf) >= Date.parse(before.asOf)) readings.set(limit(entry), entry);
    }
    let committed = 0;
    let reason = null;
    for (const row of rows.values()) {
      const record = entries.get(row.key.id);
      const old = record?.entry;
      const sameValue = Boolean(old) && samePayload(row.value, old.value);
      let unchanged = false;
      if (old?.fence && sameGeneration(old.fence, fence)) {
        const violation = fence.snapshotSeq < old.fence.snapshotSeq ? "reorder"
          : !dominates(fence, old.fence) ? "revision_regress"
          : fence.snapshotSeq === old.fence.snapshotSeq &&
            (row.asOf !== old.asOf || row.validUntil !== old.validUntil || !sameValue)
            ? "same_seq_mismatch" : null;
        if (violation) {
          rejected[violation]++;
          reason ??= violation;
          if (previousSet.has(row.key.id)) nextSet.set(row.key.id, previousSet.get(row.key.id));
          continue;
        }
        unchanged = fence.snapshotSeq === old.fence.snapshotSeq && old.provenance === "live"
          && row.view === old.view && coverage === old.coverage && refreshState === old.refreshState
          && refreshPending === old.refreshPending && samePayload(reasons, old.reasons)
          && samePayload(fence.inputRevisions, old.fence.inputRevisions);
      }
      if (members && row.key.poolScope.startsWith("hist:")) {
        const ref = memberRef(row.value, members);
        if (ref) row.historyRef = ref;
      }
      if (row.historyRef !== old?.historyRef) unchanged = false;
      if (counts && row.key.poolScope === "usage") {
        const previous = counts.get(row.key.provider + ":" + row.key.timeRange);
        if (previous) {
          const suppliers = row.key.provider === "all" ? vendors : [row.key.provider];
          const kept = unchanged ? old.heldUsage : heldUsage(suppliers, exposed(previous), row);
          if (kept) row.heldUsage = kept;
        }
      }
      // No models is conclusive only when this supplier's 48h count is
      // known (including zero). Never add their tokens to the total twice.
      if (counts && row.key.poolScope === "models" && !row.value.some(m => validInt(m.exact))) {
        const provider = row.key.provider;
        const panel = route === bootstrap ? packet.views.overview : packet.panel;
        const recent = panel.usage.find(p => p.period === "48h");
        if (!validInt(recent?.parts?.find(part => part.provider === provider)?.exact)) {
          const previous = old && !unread(old) ? old : lastLedger.find(record => record.entry.key.id === row.key.id)?.entry;
          if (previous?.historicalReading) row.historicalReading = previous.historicalReading;
          else if (previous?.value.some(m => validInt(m.exact)))
            row.historicalReading = { asOf: previous.asOf, value: previous.value };
        }
      }
      const last = old ?? (readings.size ? readings.get(limit(row)) : undefined);
      const dated = row.key.poolScope.startsWith("pool:") || row.value.bottlenecks && last?.value.scopeKey === row.value.scopeKey;
      const kept = dated && last && sameGeneration(last.fence, fence) && !measured(row.value)
        ? last.historicalReading ?? (measured(last.value) ? { asOf: last.asOf, value: last.value } : undefined) : undefined;
      const recorded = measured(row.value) ? undefined : lastRecorded(rows, row);
      const lastReading = !kept || Date.parse(recorded?.asOf) > Date.parse(kept.asOf) ? recorded ?? kept : kept;
      const historicalReason = lastReading && ((row.value.current ?? row.value).reasons?.find(
        code => ["expired", "stale", "disconnected", "withdrawn", "no_valid_until"].includes(code)) ?? "unavailable");
      // An equal value keeps its identity. Views can then tell without
      // comparing series point by point that they have nothing to redraw.
      if (insert({ ...row, value: sameValue ? old.value : row.value,
        fence, receivedAt, requestSeq: request, navigationId, route, coverage, refreshState,
        refreshPending, reasons, provenance: "live",
        ...(lastReading ? { historicalReading: lastReading, historicalReason } : {}) },
      { repeat: unchanged ? record : null, valueBytes: sameValue ? record.valueBytes : undefined })) {
        nextSet.set(row.key.id, fence.snapshotSeq);
        committed++;
      }
    }
    // A packet with rejected keys cannot authoritatively delete other entries.
    if (!reason) {
      for (const id of previousSet.keys()) {
        const old = entries.get(id)?.entry;
        if (!rows.has(id) && old?.fence && (old.carriedDay
            || fence.snapshotSeq >= old.fence.snapshotSeq && dominates(fence, old.fence))) remove(id);
      }
    }
    if (committed || !reason) {
      if (route === bootstrap && !unread(packet)) lastLedger = [];
      owned.delete(membership);
      owned.set(membership, nextSet);
      if (owned.size > 64) owned.delete(owned.keys().next().value);
      server = !sameGeneration(server, fence) || fence.snapshotSeq >= server.snapshotSeq ? fence : server;
      persistedFence = null;
      if (route === bootstrap && !unread(packet)) overviewAt = Date.parse(packet.asOf);
      lastAcceptance++;
      latestRequest.delete(requestKey);
      latestRequest.set(requestKey, request);
      if (latestRequest.size > 64) latestRequest.delete(latestRequest.keys().next().value);
      if (params.has("tz")) aliases.set(params.get("tz"), ns.canonicalTz);
      for (const key of statusScopes(scope)) {
        const prev = headers.get(key);
        if (!prev || fence.snapshotSeq >= prev.snapshotSeq) {
          const header = Object.fromEntries(headerFields.map(field => [field, packet[field]]));
          // Envelope coverage and the two account states are independent.
          // Keep this projection on the accepted header, never on a later fetch.
          if (key === scheme) header.incompleteAccounts = Boolean(reason)
            || packet.accounts.some(account => !account.scopeKey || account.state !== "ready");
          // The native account page can be the first answer after a switch.
          // Its verified reference has the same lifetime as the overview's.
          // The native key is only for comparing live packets on older servers.
          if (key === scheme && !reason && packet.refreshState !== "failed") header.logins = packet.accounts
            .filter(a => a.scopeKey && ["ready", "partial"].includes(a.state))
            .map(({ slot, scopeKey, accountKey, historyRef }) => ({ slot, scopeKey, accountKey,
              historyRef: typeof historyRef === "string" && /^[a-f0-9]{32}$/.test(historyRef) ? historyRef : undefined }));
          if (!reason && members) header.historyMembers = members;
          headers.set(key, header);
          // A packet without a list says nothing about the pools: what is known of them stays, and grows old by itself.
          if (key === bootstrap && !reason && hasQuota) figures.take(packet.quota, fence.bootId + "/" + fence.scopeEpoch, !unread(packet));
          // Keep the optional compact projection in memory only, and only
          // after the same scope and sequence checks as the original page.
          if (key === bootstrap && !reason) {
            const next = hasLook && packet.quickLook;
            quickLook = next && next.asOf === packet.asOf ? next : null;
          }
        }
      }
      accepted++;
      armExpiry();
      changed();
      return report("accepted", null, scope);
    }
    changed();
    return report("rejected", reason, scope);
  }

  function request(path, { force = false, signal, reason } = {}) {
    const url = new URL(path, "http://localhost");
    const route = url.pathname;
    if (url.origin !== "http://localhost" || !Object.hasOwn(bodyFields, route)) {
      return Promise.resolve({ status: "unavailable", reason: "unknown_route", route });
    }
    if (route.startsWith("/api/v1/overview/") && !url.searchParams.has("tz")) url.searchParams.set("tz", zone());
    url.searchParams.sort();
    const params = url.searchParams;
    const scope = statusKey(path);
    const keyParams = new URLSearchParams(params);
    if (params.has("tz")) keyParams.set("tz", canonicalTz(params.get("tz")));
    const key = route + "?" + keyParams;
    let existing = inflight.get(key);
    if (!existing && params.has("tz")) existing = inflight.get(route + "?" + params);
    if (disposed || signal?.aborted) return Promise.resolve(report("aborted", "signal", route));
    if (existing && !force) return existing.promise;
    if (existing) {
      existing.controller.abort("superseded");
      inflight.delete(existing.key);
    }
    if (inflight.size >= 6) return Promise.resolve(report("aborted", "inflight_limit", route));
    const controller = new AbortController();
    const requestSeq = ++seq;
    const issued = lastAcceptance;
    const relay = () => controller.abort(signal.reason);
    signal?.addEventListener("abort", relay, { once: true });
    const deadline = timeout(() => controller.abort("timeout"), 30000);
    const active = { key, controller, promise: null };
    inflight.set(key, active);
    active.promise = Promise.resolve().then(async () => {
      try {
        const prior = !force && reason === "scheduled" && route === bootstrap ? headers.get(scope) : null;
        const options = { signal: controller.signal, cache: "no-store" };
        if (prior?.refreshPending && prior.refreshState === "refreshing" && accountPattern.test(prior.bootId))
          options.headers = { "X-TokenScope-After": [prior.bootId, prior.scopeEpoch, prior.snapshotSeq].join("/") };
        if (includeQuickLook && route === bootstrap)
          options.headers = { ...options.headers, "X-TokenScope-QuickLook": "1", "X-TokenScope-Quota": "1",
            "X-TokenScope-History-Refs": "1" };
        if (includeQuickLook && route === scheme) options.headers = { "X-TokenScope-History-Refs": "1" };
        const packet = await fetchJson(route + url.search, options);
        // A packet of another generation takes the stored one away. Nothing can be drawn from either before the page is there.
        if (persistedFence && drawn) await drawn;
        if (controller.signal.aborted) throw new Error("Request aborted");
        failures = 0;
        setDisconnected(false);
        const canonical = new URLSearchParams(params);
        if (params.has("tz") && typeof packet?.tz === "string") canonical.set("tz", packet.tz);
        return accept(packet, requestSeq, route, params, issued, route + "?" + canonical, scope);
      } catch (error) {
        if (controller.signal.aborted && controller.signal.reason !== "timeout") {
          return controller.signal.reason === "superseded" ? reject("superseded", scope) : report("aborted", "signal", scope);
        }
        if (error.status === 401) {
          failures = 3;
          setDisconnected(true);
          abortAll("unauthorized");
          return report("failed", "disconnected", scope);
        }
        const outage = controller.signal.reason === "timeout" || error.status >= 500
          || (error.status == null && !(error instanceof SyntaxError));
        failures = outage ? failures + 1 : 0;
        if (failures >= 3) setDisconnected(true);
        if (error.status === 404) {
          changed();
          return report("unavailable", "endpoint_missing:" + route, scope);
        }
        changed();
        return report("failed", controller.signal.reason === "timeout" ? "timeout" : "request_failed", scope);
      } finally {
        cancel(deadline);
        signal?.removeEventListener("abort", relay);
        if (inflight.get(key) === active) inflight.delete(key);
      }
    });
    return active.promise;
  }

  function canonicalTz(tz = zone()) { return aliases.get(tz) ?? tz; }

  function abortAll(reason = "page") {
    if (reason === "unauthorized") {
      failures = 3;
      setDisconnected(true);
    }
    for (const { controller } of inflight.values()) controller.abort(reason);
    inflight.clear();
  }

  async function runPrewarm() {
    if (disposed || warmStarted || warm?.visible?.() === false) return;
    warmStarted = true;
    if (!headers.has(bootstrap)) await request(bootstrap, { reason: "prewarm" });
    if (!disposed && warm?.visible?.() !== false && !disconnected) {
      if (headers.has(bootstrap)) warm?.overviewReady?.();
      await Promise.all([request(scheme, { reason: "prewarm" }),
        request(observationRoute(), { reason: "prewarm" })]);
      if (!disposed && warm?.visible?.() !== false && !disconnected) await warm?.legacy?.();
    }
    warmStarted = false;
    warmComplete = !disposed && warm?.visible?.() !== false;
    if (warmComplete) warm?.done?.();
  }

  function observationRoute() {
    const end = now();
    return observations + "?" + new URLSearchParams({
      from: new Date(end - 86400000).toISOString(), to: new Date(end).toISOString(),
    });
  }

  function schedulePrewarm(plan = warm ?? {}) {
    warm = plan;
    if (disposed || warmComplete || warmStarted || warmQueued) return;
    warmQueued = true;
    const frame = schedule.frame ?? (fn => requestAnimationFrame(fn));
    const run = () => {
      warmQueued = false;
      void runPrewarm();
    };
    frame(() => frame(() => {
      if (schedule.idle) schedule.idle(run, { timeout: 1500 });
      else if (globalThis.requestIdleCallback) globalThis.requestIdleCallback(run, { timeout: 1500 });
      else timeout(run, 300);
    }));
  }

  async function revalidate(viewId, { reason = "refresh" } = {}) {
    if (disposed || warm?.visible?.() === false || !isView(viewId)) return [];
    // A user-initiated refresh can use the established epoch without
    // waiting for another supplier. Keep background speculation deferred.
    const ready = headers.has(bootstrap) && (viewId === "overview" || viewId === "deepseek"
      || ["visible", "switch", "refresh", "scheduled"].includes(reason));
    if (warmStarted && reason !== "generation" && !ready) return [];
    if (!server && viewId !== "overview") {
      const result = await request(bootstrap, { reason });
      if (!server) return [result];
    }
    const defaultRoutes = (viewId === "overview" || viewId === "deepseek") ? [bootstrap]
      : viewId === "anthropic" ? [scheme]
      : viewId === "google" ? [snapshot + "?view=google&scope=all", observationRoute()]
      : [];
    const requested = warm?.routes?.(viewId) ?? defaultRoutes;
    // Hidden suppliers already share the foreground bootstrap. Their own
    // metadata should not cause another copy of the entire four-way overview.
    const paths = reason === "background" && (viewId === "google" || viewId === "anthropic")
      ? requested.filter(path => path !== bootstrap) : requested;
    let results = await Promise.all([...new Set(paths)].map(path => request(path, { reason, force: reason === "generation" })));
    if (results.some(result => result.reason === "stale_boot")) {
      const handshake = await request(bootstrap, { reason: "handshake" });
      if (handshake.status === "accepted") {
        results = [handshake, ...await Promise.all(paths.filter(path => !path.startsWith(bootstrap))
          .map(path => request(path, { reason })))];
      }
    }
    return results;
  }

  restore();
  armExpiry();
  return {
    navigationId, figures, peek, latest, query, request, revalidate, schedulePrewarm, canonicalTz,
    // Only the initial metadata handshake is a dependency. A later poll must
    // not turn an already usable chart into a loading state.
    awaitingInitial: route => !warmComplete && (warmQueued || warmStarted)
      && !outcomes.has(route) && !headers.has(route),
    header: (path, options) => headers.get(statusKey(path, options)) ?? null,
    // The count of DeepSeek on the compact view. Its percentages are the figures.
    quickLook: () => disposed ? null : quickLook,
    receiveQuota(update) {
      if (Array.isArray(update?.quota)) figures.follow(update.quota, update.bootId + "/" + update.scopeEpoch);
    },
    outcome: (path, options) => outcomes.get(statusKey(path, options)) ?? null,
    put(key, value, { route = key.route, receivedAt = now() } = {}) {
      const previous = entries.get(key.id)?.entry;
      if (previous && previous.receivedAt >= receivedAt) return reject("superseded", route);
      const stored = insert({ key, value, fence: null, asOf: new Date(receivedAt).toISOString(), validUntil: null,
        receivedAt, requestSeq: null, navigationId, route, provenance: "live" });
      return { status: stored ? "accepted" : "rejected", reason: stored ? null : "entry_size", route };
    },
    subscribe(viewId, keysOrPredicate, listener) {
      const filter = typeof keysOrPredicate === "function" ? keysOrPredicate
        : ({ key }) => keysOrPredicate.some(item => (item.id ?? item) === key.id);
      const subscription = { viewId, filter, listener };
      subscribers.add(subscription);
      return () => subscribers.delete(subscription);
    },
    fence: () => server ?? persistedFence,
    // Equal versions read equal contents. An expiry counts from its own time, also when its timer is late.
    version: () => now() < expiresAt ? version : version + 0.5,
    selection: scope => selections.get(scope) ?? 0,
    bumpSelection(scope) {
      const epoch = (selections.get(scope) ?? 0) + 1;
      selections.set(scope, epoch);
      return epoch;
    },
    abortAll,
    historyChecks: () => restoredChecks,
    dayAccount: line => dayRecords.get(line)?.entry.account,
    retainDay(tz, rows, members, gone, account, packet, withdrawn) {
      if (!storage) return;
      if (packet) {
        const before = revision;
        indexDay(tz, packet);
        if (!headers.has(bootstrap) && rows.some(line => dayRecords.get(line)?.revision > before)) dayRead = true;
      }
      const fence = server ?? persistedFence;
      // The native check can advance the generation before a bootstrap exists.
      // A later blank must not forget that a displayed line was withdrawn.
      if (withdrawn || retainedDay && retainedDay.rows !== rows && retainedDay.rows.some(gone)) dayChanged = true;
      retainedDay = { fence, tz, rows, members, gone, account };
    },
    save,
    forget,
    stats: () => ({ entries: entries.size, bytes, inflight: inflight.size, accepted, rejected: { ...rejected } }),
    dispose() {
      save();
      disposed = true;
      abortAll();
      cancel(expiryTimer);
      subscribers.clear();
      figures.dispose();
    },
  };
}
