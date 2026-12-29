import { mountPreviewBar } from "./preview-bar.js";
import { liveQuota, sameMarkup } from "./t3-dashboard.js";
import { awaitingRolloutReceipt, confirmedRolloutPreview, samePendingRollout, verifiedAccount } from "./openai-capacity.js?v=point4";
import { loadQuotaInterruptions } from "./quota-history-coverage.js";
import { createConversions } from "./quota-figures.js";
import { usageLifetime } from "./quote-hold.js";
import { createOwners, lastParts, standIn, standInLines, unread } from "./last-parts.js";
import { historyMembers } from "./supplier-store.js";
import { createUsageHold, days, sameDays, standingUsage } from "./usage-hold.js";

export const VARIANT_IDS = Object.freeze(["v1", "v2", "v3", "v4"]);
export const SLOT_IDS = Object.freeze(["hero", "usage", "quota", "flow", "anthropic", "google"]);

const slots = {
  hero: ["ov-r1a", "heroModels"],
  usage: ["ov-r1b", "usageSummary"],
  quota: ["ov-r2a", "quotaHistoryChart"],
  flow: ["ov-r2b", "tokenFlowChart"],
  anthropic: ["anthropic-view", "anthropicView"],
  google: ["google-view", "googleView"],
};
const overviewSlots = SLOT_IDS.slice(0, 4);
const belowFold = ["ov-breakdown", "ov-compare", "ov-models48h"]
  .map(id => "#" + id + " [data-live]");
const bootstrap = "/api/v1/overview/bootstrap";
const snapshot = "/api/v1/overview/snapshot";
const historyRoute = "/api/v1/overview/quota-history";
const observations = "/api/v1/t3/antigravity/observations";
const scheme = "/api/v1/claude/scheme-b";
const revisionKeys = ["codex", "claude", "t3", "ag", "backfill"];
const usageIds = ["today", "yesterday", "7d", "30d", "90d", "48h", "all"];
const providers = ["openai", "anthropic", "google"];
// Quota history stays with the three balance providers; token flow adds DeepSeek.
const flowProviders = [...providers, "deepseek"];
const flowOrder = new Map(flowProviders.map((provider, index) => [provider, index]));
function orderFlow(lines) {
  if (!Array.isArray(lines) || lines.length < 2) return lines;
  let ordered = true;
  for (let i = 1; i < lines.length; i++) {
    const prev = flowOrder.get(lines[i - 1]?.provider) ?? flowProviders.length;
    const next = flowOrder.get(lines[i]?.provider) ?? flowProviders.length;
    if (prev > next) { ordered = false; break; }
  }
  if (ordered) return lines;
  return [...lines].sort((a, b) =>
    (flowOrder.get(a?.provider) ?? flowProviders.length) - (flowOrder.get(b?.provider) ?? flowProviders.length));
}
const accounts = ["school", "personal"];
const flowSeconds = new Map([["1h", 60], ["6h", 300], ["24h", 900], ["7d", 3600], ["30d", 14400], ["90d", 43200]]);
// The page names its files below an address made from their content. Style sheets that it already
// links have to be found there. A second copy at the end would change the cascade.
export const pageBase = url => /^https?:/.test(url) ? new URL(".", url).pathname : "/";
const styleBase = pageBase(import.meta.url);
const slotPreference = "tokenscope-anthropic-slot-v1";
// Stored and live packets share the same renderer and collection contract.
function validQuotes(data) {
  const rows = list => Array.isArray(list) && list.every(x => x && typeof x === "object" && !Array.isArray(x));
  return rows(data?.openai?.models) && rows(data?.anthropic?.accounts) && rows(data?.google?.windows)
    && (!Object.hasOwn(data, "forecastProviders") || Array.isArray(data.forecastProviders))
    && data.anthropic.accounts.every(a => a.models == null || rows(a.models));
}

export const DEFAULT_PRODUCTION_CONFIG = Object.freeze({
  baseVariant: "v2",
  slotVariants: Object.freeze({
    hero: "v4", usage: "v2", quota: "v3", flow: "v3", anthropic: "v3", google: "v3",
  }),
  preview: "0",
});

export function parseVariantConfig(search, defaultVariant) {
  const params = new URLSearchParams(search);
  const variant = params.get("variant");
  if (variant === "off") return { enabled: false };
  const explicit = VARIANT_IDS.includes(variant);
  const mixed = params.has("mix");
  const isPreset = !params.has("variant") && defaultVariant && typeof defaultVariant === "object"
    && VARIANT_IDS.includes(defaultVariant.baseVariant);
  const configured = !params.has("variant") && VARIANT_IDS.includes(defaultVariant);
  if (!explicit && !mixed && !configured && !isPreset) return { enabled: false };
  const baseVariant = explicit ? variant : isPreset ? defaultVariant.baseVariant : configured ? defaultVariant : "v1";
  const slotVariants = Object.fromEntries(SLOT_IDS.map(slot => [
    slot,
    !explicit && isPreset && VARIANT_IDS.includes(defaultVariant.slotVariants?.[slot])
      ? defaultVariant.slotVariants[slot] : baseVariant,
  ]));
  for (const pair of (params.get("mix") ?? "").split(",")) {
    const [slot, id, extra] = pair.split(":");
    if (extra === undefined && Object.hasOwn(slotVariants, slot) && VARIANT_IDS.includes(id)) slotVariants[slot] = id;
  }
  const defaultPreview = !explicit && !mixed && isPreset && defaultVariant.preview === "0" ? "0" : "1";
  const preview = params.has("preview") ? (params.get("preview") === "0" ? "0" : "1") : defaultPreview;
  return { enabled: true, baseVariant, slotVariants, preview };
}

function decodeHashId(hash) {
  if (typeof hash !== "string" || !hash.startsWith("#")) return "";
  try { return decodeURIComponent(hash.slice(1)); } catch { return hash.slice(1); }
}

export function isCompareHash(hash) {
  const id = decodeHashId(hash);
  return id === "ov-compare" || id.startsWith("ov-compare-");
}

export function applyVariantConfig(document, config) {
  const html = document.documentElement;
  const compare = document.getElementById("ov-compare");
  if (!config.enabled) {
    html.removeAttribute("data-ui-variant");
    compare?.removeAttribute("data-v2-revealed");
    for (const slot of SLOT_IDS) {
      const attr = "data-slot-variant-" + slot;
      html.removeAttribute(attr);
      document.getElementById(slots[slot][0])?.removeAttribute(attr);
    }
    for (const id of ["anthropic-view", "google-view", "claude-dashboard", "t3-dashboard"]) {
      document.getElementById(id)?.removeAttribute("data-variant-unified");
    }
    return;
  }
  html.dataset.uiVariant = config.baseVariant;
  const hash = (document.defaultView?.location ?? document.location)?.hash;
  if (config.baseVariant === "v2" && isCompareHash(hash)) {
    compare?.setAttribute("data-v2-revealed", "true");
  } else {
    compare?.removeAttribute("data-v2-revealed");
  }
  for (const [slot, id] of Object.entries(config.slotVariants)) {
    const attr = "data-slot-variant-" + slot;
    html.setAttribute(attr, id);
    document.getElementById(slots[slot][0])?.setAttribute(attr, id);
  }
  for (const id of ["anthropic-view", "google-view", "claude-dashboard", "t3-dashboard"]) {
    document.getElementById(id)?.setAttribute("data-variant-unified", "true");
  }
  // The base stylesheet also owns overview layout, even when all six slots are overridden.
  for (const id of new Set([config.baseVariant, ...Object.values(config.slotVariants)])) {
    ensureStylesheet(document, styleBase + "variants/" + id + "/variant.css?v=a55");
  }
}

function ensureStylesheet(document, href) {
  if (document.head.querySelector('link[rel="stylesheet"][href="' + href + '"]')) return;
  const link = document.createElement("link");
  link.rel = "stylesheet";
  link.setAttribute("href", href);
  document.head.append(link);
}

const sameEpoch = (a, b) => Boolean(a && b && a.bootId === b.bootId && a.scopeEpoch === b.scopeEpoch);
const dominates = (a, b) => revisionKeys.every(key => a.inputRevisions?.[key] >= b.inputRevisions?.[key]);
const samePacket = (a, b) => sameEpoch(a, b) && a.snapshotSeq === b.snapshotSeq && dominates(a, b) && dominates(b, a);
const newer = (a, b) => !b || (sameEpoch(a.fence, b.fence) && dominates(a.fence, b.fence)
  && (!dominates(b.fence, a.fence) || a.fence.snapshotSeq > b.fence.snapshotSeq));
// A range endpoint has its own asOf. All ranges share input revisions, but
// only two copies of the same range can be compared by their capture times.
const covers = (header, floor) => !floor || sameEpoch(header, floor) && dominates(header, floor);
const coversRange = (header, floor) => covers(header, floor)
  && (!floor || Date.parse(header.asOf) >= Date.parse(floor.asOf));
// Sequence numbers order publication. The day and overview can finish in the opposite order to their captures.
function replacesReading(header, prior) {
  const elapsed = Date.parse(header.asOf) - Date.parse(prior.asOf);
  return dominates(header, prior) && (elapsed > 0 || elapsed === 0 && header.snapshotSeq >= prior.snapshotSeq);
}
const headerFor = (store, entry) => {
  if (!entry) return null;
  const header = store.header(entry.key.route, { view: entry.view });
  if (samePacket(header, entry.fence)) return header;
  const { fence, asOf, validUntil, coverage, refreshState, refreshPending, reasons } = entry;
  return { ...fence, asOf, validUntil, coverage, refreshState, refreshPending, reasons,
    persisted: entry.provenance === "persisted" };
};

function overviewEntries(store, tz, view, fence) {
  const namespaces = [bootstrap, snapshot].map(route => ({ route, canonicalTz: tz }));
  const candidates = namespaces.flatMap(ns => store.query({ ns }).filter(entry =>
    (entry.view === view || (!entry.view && ns.route === bootstrap && view === "overview"))
    && (sameEpoch(entry.fence, fence) || entry.carriedDay)));
  const head = candidates.filter(({ key }) => key.provider === (view === "overview" ? "all" : view)
    && key.poolScope === "usage").reduce((best, entry) => newer(entry, best) ? entry : best, null);

  // The leading route owns membership. The store may hold a newer value for
  // an identical member, not a different reset, day, or provider's projection.
  const members = new Map();
  const route = head?.key.route ?? candidates[0]?.key.route;
  for (const entry of candidates) {
    const { key } = entry;
    if (key.route !== route) continue;
    const id = JSON.stringify([key.provider, key.accountKey, key.poolScope, key.timeRange]);
    if (newer(entry, members.get(id))) members.set(id, entry);
  }
  const rows = [...members.values()].map(entry => {
    const winner = store.latest(entry.key, namespaces);
    return winner?.view === view && newer(winner, entry) ? winner : entry;
  });
  // An independent day has its own capture time and input revisions. Its
  // points cannot advance the ledger, or borrow the ledger's older cutoff.
  const header = headerFor(store, head ?? rows.find(row => !isHistory(row)));
  if (view === "overview" && !store.header(bootstrap)) {
    const ns = { route: historyRoute, canonicalTz: tz };
    rows.push(...store.query({ ns, timeRange: "1d" }).filter(row => row.provenance === "persisted" && row.view === view));
  }
  const day = rows.filter(row => isHistory(row) && row.key.timeRange === "1d");
  for (const row of [...day, ...rows.filter(isFlow)]) readWith.set(row.value, { ...row.fence, asOf: row.asOf });
  const readings = day.filter(row => measured(row.value));
  const current = readings.filter(row => sameEpoch(row.fence, fence));
  const reading = (current.length ? current : readings).reduce((best, row) =>
    !best || replacesReading(readWith.get(row.value), readWith.get(best.value)) ? row : best, null) ?? newest(day);
  return { rows, header, historyHeader: headerFor(store, reading) ?? header };
}

const isPool = ({ key }) => key.poolScope.startsWith("pool:") && key.timeRange === "now";
const isHistory = ({ key }) => key.poolScope.startsWith("hist:");
const isNativeHistory = row => isHistory(row) && row.key.timeRange === "24h";
const isFlow = ({ key }) => key.poolScope === "flow" && key.timeRange === "1h" && key.resetAtOrBucket === "b:60";
const poolKey = (instance, pool) => JSON.stringify([instance, pool]);
const values = (rows, test) => rows.filter(test).map(row => row.value);
const measured = line => (line.points ?? line.buckets ?? []).some(point => (point.usedPercent ?? point.exact) != null);
// A pending list from a different reply cannot stand in for a finished account check.
const awaitingHistory = (header, provider) => header?.refreshPending || header?.refreshState === "failed"
  || provider !== "openai" && !header?.historyMembers?.[provider];
// A failed rebuild can reissue the same incomplete grid with refreshPending cleared.
const awaitingFlow = header => !header || header.refreshPending || header.refreshState === "failed";
// Without a point the lines of a quota only name somebody, also in a finished packet: one source can have failed. A flow
// without a count is an empty grid until the service has finished. Then it is a quiet time in a ledger with gaps.
const isRead = (kind, lines, header) => lines.some(measured)
  || kind === "flow" && lines.length > 0 && !awaitingFlow(header);
// The packet that each line was read with. One that lacks the line, or is given out once more, makes it no younger.
const readWith = new WeakMap();
const newest = rows => rows.reduce((best, entry) => newer(entry, best) ? entry : best, null);

function nativeHeader(store, rows) {
  const head = newest(rows);
  const header = headerFor(store, head);
  if (!header?.persisted || !isPool(head)) return header;
  // A cached balance is dated by its own check. Only history from the same packet can supply the chart cutoff.
  const history = rows.find(row => isNativeHistory(row) && samePacket(row.fence, head.fence));
  return history ? { ...header, asOf: history.asOf } : header;
}

function googleProjection(store, tz, fence) {
  // The bootstrap shares identical Google series keys across views. Its
  // overview-owned rows remain valid Google rows (but never aggregate usage).
  const namespaces = [bootstrap, snapshot].map(route => ({ route, canonicalTz: tz }));
  const tuples = new Map();
  for (const ns of namespaces) for (const entry of store.query({ ns, provider: "google" })) {
    const { key } = entry;
    if (sameEpoch(entry.fence, fence) && (key.poolScope === "usage" && key.accountKey === "all" || isFlow(entry))) {
      const tuple = [key.provider, key.accountKey, key.poolScope, key.timeRange, key.resetAtOrBucket];
      tuples.set(JSON.stringify(tuple), entry);
    }
  }
  return [...tuples.values()].map(entry => store.latest(entry.key, namespaces) ?? entry)
    .filter(row => sameEpoch(row.fence, fence));
}

export function readVariantData(store, tz, selectedSlot) {
  const fence = store.fence();
  const read = (route, provider) => store.query({ ns: { route, canonicalTz: "-" }, provider })
    .filter(entry => sameEpoch(entry.fence, fence));
  const canonicalTz = store.canonicalTz(tz);
  const overview = overviewEntries(store, canonicalTz, "overview", fence);
  const googleOverview = googleProjection(store, canonicalTz, overview.header ?? fence);
  const observed = read(observations, "google");
  const nativePools = observed.filter(isPool);
  const googleMeta = new Map();
  // A pool label can classify a balance only from the very same packet, live or kept from the last look.
  const nativeQuota = [];
  const binding = b => JSON.stringify([b.provider, b.scopeKey, b.poolKey]);
  const historyByPool = new Map(overview.rows.filter(row =>
    isHistory(row) && row.key.timeRange === "1d" && row.value.pool)
    .map(row => [binding(row.value), row]));
  const balances = overview.rows.filter(isPool).flatMap(entry => {
    const { value, withdrawalReason, historicalReading } = entry;
    const line = historyByPool.get(binding(value));
    if (value.provider === "openai" && value.scopeKey === "current") {
      const consistent = !value.models || value.models.every(m => m.observedAt === value.observedAt
        && m.remainingPercent === value.remainingPercent && m.resetAt === value.resetAt && m.state === value.state);
      if (consistent) nativeQuota.push({ ...value, withdrawalReason, historicalReading });
    } else if (line && samePacket(line.fence, entry.fence)) {
      nativeQuota.push({ ...value, withdrawalReason, historicalReading, pool: line.value.pool });
    }
    if (entry.key.provider === "google" && value.scopeKey != null && value.poolKey != null) {
      const match = nativePools.find(other => other.key.accountKey === value.scopeKey
        && other.key.poolScope === "pool:" + value.poolKey && other.value.poolKey === value.poolKey
        && (dominates(other.fence, entry.fence) || dominates(entry.fence, other.fence)));
      if (match) {
        const { groupName, poolName, windowSeconds } = match.value;
        googleMeta.set(poolKey(value.scopeKey, value.poolKey), { groupName, poolName, windowSeconds });
      }
    }
    return (value.models ?? [value]).map(balance => ({
      ...balance, withdrawalReason,
      historicalReading: historicalReading && { asOf: historicalReading.asOf, value:
        historicalReading.value.models?.find(model => model.model === balance.model) ?? historicalReading.value },
    }));
  });
  const periods = values(overview.rows, ({ key }) => key.provider === "all" && key.poolScope === "usage");
  const googlePeriods = values(googleOverview, ({ key }) => key.poolScope === "usage");
  const panel = {
    // Asked at every drawing: midnight can pass while the page is hidden.
    get usage() { return periods.filter(sameDays(tz)); },
    balances, googleMeta, nativeQuota, header: overview.header, reasons: overview.header?.reasons ?? [],
    pendingQuotaSources: [
      ...(store.awaitingInitial?.(scheme) ? ["anthropic"] : []),
      ...(store.awaitingInitial?.(observations) ? ["google"] : []),
    ],
    historyHeader: overview.historyHeader,
    history: values(overview.rows, row => isHistory(row) && row.key.timeRange === "1d"),
    flow: orderFlow(values(overview.rows, isFlow)),
    models: overview.rows.filter(({ key }) => key.poolScope === "models" && key.timeRange === "48h")
      .flatMap(({ key, value }) => value.filter(model => model.provider === key.provider)),
  };

  const schemeRows = read(scheme, "anthropic");
  const schemeAccounts = accounts.map(slot => {
    const usage = schemeRows.find(({ key, value }) => key.accountKey === slot && key.poolScope === "usage"
      && key.timeRange === "48h" && value.slot === slot);
    const account = usage?.value;
    const members = account?.scopeKey && ["ready", "partial"].includes(account.state)
      ? schemeRows.filter(row => row.key.accountKey === slot && samePacket(row.fence, usage.fence)
        && (!Object.hasOwn(row.value, "scopeKey") || row.value.scopeKey === account.scopeKey))
      : [];
    return {
      ...account, slot, historicalReading: usage?.historicalReading, pools: members.filter(isPool).map(({ value, withdrawalReason, historicalReading }) =>
        ({ ...value, withdrawalReason, historicalReading })),
      history: values(members, isNativeHistory).flatMap(row => row.points),
      flow: members.find(isFlow)?.value.buckets ?? [],
      models48h: members.find(({ key }) => key.poolScope === "models" && key.timeRange === "48h")?.value ?? [],
    };
  });
  const schemeB = {
    ...schemeRows.find(({ key }) => key.poolScope === "unassigned")?.value,
    stage: "A", accounts: schemeAccounts, header: nativeHeader(store, schemeRows),
    activeAccount: selectedSlot ?? schemeAccounts.find(row => row.scopeKey && row.state === "ready")?.slot
      ?? schemeAccounts.find(row => row.scopeKey && row.state === "partial")?.slot ?? "school",
  };

  const histories = observed.filter(isNativeHistory);
  const instances = new Map();
  const pools = nativePools.map(entry => {
    const { value, withdrawalReason, historicalReading } = entry;
    const { instanceKey, instanceState, instanceReasons, poolKey } = value;
    const history = histories.find(row => samePacket(row.fence, entry.fence)
      && row.value.instanceKey === instanceKey && row.value.poolKey === poolKey)?.value;
    const pool = { ...value, withdrawalReason, historicalReading,
      history: history?.history ?? [], transitions: history?.transitions ?? [] };
    if (!instances.has(instanceKey)) instances.set(instanceKey, {
      instanceKey, state: instanceState, reasons: instanceReasons, pools: [],
    });
    instances.get(instanceKey).pools.push(pool);
    return pool;
  });
  const agObs = {
    instances: [...instances.values()], pools, history: histories.map(row => row.value),
    flow: values(googleOverview, isFlow),
    get usage() { return googlePeriods.filter(sameDays(tz)); },
    header: nativeHeader(store, observed), overviewHeader: headerFor(store, newest(googleOverview)),
  };
  return { panel, schemeB, agObs };
}

function createRanges({ api, store, owners, getTz, getPanel, requestRender }) {
  const state = {
    quotaDays: 1, quotaData: [], quotaLoading: false, quotaError: null,
    flowKey: "1h", flowData: [], flowLoading: false, flowError: null,
  };
  const epochs = {
    quota: { id: 0, answers: new Map(), cache: new Map(), silentFor: null },
    flow: { id: 0, answers: new Map(), cache: new Map(), silentFor: null },
  };
  const isBrowser = typeof window !== "undefined" && /^https?:$/.test(window.location?.protocol ?? "");
  const FRESH_TTL_MS = 90000;
  let pendingClaude = false;
  // A new hour can contain a supplier from an earlier capture, even one less than 90 seconds old.
  const fresh = (kind, hit) => hit.display.every(line => {
    const source = readWith.get(line);
    return (kind !== "flow" || coversRange(source, hit.header)) && Date.now() - Date.parse(source?.asOf) < FRESH_TTL_MS;
  });
  // Only readings on screen set a floor for the next ones.
  const floor = kind => isRead(kind, state[kind + "Data"], state[kind + "Header"]) ? state[kind + "Header"] : null;
  const canonicalZone = zone => new Intl.DateTimeFormat("en", { timeZone: zone }).resolvedOptions().timeZone;

  // A finished reply can settle membership even when it has an earlier cutoff. Only the lines carried
  // from a previous generation need this second check.
  function confirmedLines(remaining, header) {
    if (unread(header) || header.refreshPending) return remaining;
    const older = remaining.filter(line => !sameEpoch(readWith.get(line), header) && measured(line));
    if (!older.length) return remaining;
    const confirmed = owners.mergeHistory(older, [], provider => awaitingHistory(header, provider)
      || provider === "anthropic" && pendingClaude);
    return confirmed.length === older.length ? remaining
      : remaining.filter(line => !older.includes(line) || confirmed.includes(line));
  }

  // Compare clocks only within a boot. Reissuing a capture after a scope change does not refresh it.
  function replaces(header, prior) {
    if (!prior) return true;
    if (!sameEpoch(header, prior)) {
      if (!sameEpoch(header, store.fence())) return false;
      if (header.bootId !== prior.bootId) return true;
    }
    return replacesReading(header, prior);
  }

  // The overview and the day can each miss a different member. Only the packet's own measurements can fill a gap.
  // OpenAI has no membership list, so an older revision cannot disprove a withdrawal.
  function supplement(last, prior, lines, header) {
    if (!sameEpoch(header, prior)) return last;
    const since = lines.filter(line => measured(line) && samePacket(readWith.get(line), header)
      && (line.provider !== "openai" || dominates(header, prior)));
    if (!since.length) return last;
    const standing = last.filter(line => !measured(line) || !replaces(header, readWith.get(line)));
    const merged = owners.mergeHistory(last, owners.mergeHistory(since, standing, () => true), () => true);
    return merged.some(line => !last.includes(line)) ? merged : last;
  }

  function validatePacket(kind, expected, matches, tz, packet) {
    if (packet?.schemaVersion !== 1 || packet.view !== "overview" || packet.scope !== "all"
        || !matches(packet) || !Array.isArray(packet[expected]) || typeof packet.tz !== "string"
        || canonicalZone(packet.tz) !== canonicalZone(tz) || !Number.isFinite(Date.parse(packet.asOf))
        || packet[expected].some(series => !(kind === "quota" ? providers : flowProviders).includes(series?.provider)
          || !Array.isArray(series[kind === "quota" ? "points" : "buckets"]))) {
      return "schema";
    }
    if (packet.refreshState === "failed") return "refresh_failed";
    return null;
  }

  // The selected chart can outlive its cache.
  function previousRange(kind, field, value) {
    return epochs[kind].cache.get(value) ?? (state[field] === value
      ? { display: state[kind + "Data"], header: state[kind + "Header"] } : null);
  }

  // Cache only the two live defaults and the ranges the user actually opens.
  async function select(kind, path, expected, field, value, matches, silent = false) {
    const entry = epochs[kind];
    if (!silent) {
      entry.controller?.abort();
      entry.controller = null;
      entry.silentFor = null;
    } else if (entry.controller) return false;
    const id = ++entry.id;
    const loading = kind + "Loading", error = kind + "Error";
    const requestFence = store.fence();
    const requestHeader = sameEpoch(floor(kind), requestFence) ? floor(kind) : null;
    const cached = isBrowser && !silent && state[field] !== value ? entry.cache.get(value) : null;
    const hit = cached && requestFence && isRead(kind, cached.display, cached.header)
      && covers(cached.header, requestFence)
      && covers(cached.header, requestHeader) && covers(cached.header, entry.fence)
      && coversRange(cached.header, entry.answers.get(value)) ? cached : null;
    if (hit) {
      entry.fence = hit.header;
      state[field] = value;
      state[kind + "Data"] = hit.display;
      state[kind + "Header"] = hit.header;
      state[error] = null;
      state[loading] = false;
      requestRender(kind);
      if (fresh(kind, hit)) return true;
    } else if (!silent) {
      state[loading] = true;
      state[error] = null;
      requestRender(kind);
    }
    const controller = entry.controller = new AbortController();
    const tz = getTz();
    try {
      const fetchRange = () => api(path + "&view=overview&tz=" + encodeURIComponent(tz),
        { signal: controller.signal, cache: "no-store",
          ...(kind === "quota" ? { headers: { "X-TokenScope-History-Refs": "1" } } : {}) });
      // GetRangeAsync can return a previous snapshot at its four-second cap,
      // even twice on large ledgers. Keep the original revision floor while
      // the same rebuild finishes. Never spin on a fast stale response.
      let packet;
      for (let attempt = 0; ; attempt++) {
        const started = Date.now();
        packet = await fetchRange();
        if (attempt >= 3 || id !== entry.id || controller.signal.aborted
            || !sameEpoch(requestFence, store.fence()) || !sameEpoch(packet, requestFence)
            || validatePacket(kind, expected, matches, tz, packet)
            || !revisionKeys.every(key => Number.isSafeInteger(packet.inputRevisions?.[key])
              && packet.inputRevisions[key] >= 0)
            || dominates(packet, requestFence)
            || (attempt > 0 && Date.now() - started < 3900)) break;
      }
      if (id !== entry.id || controller.signal.aborted) return false;
      const shapeErr = validatePacket(kind, expected, matches, tz, packet);
      if (shapeErr === "schema") {
        state[error] = "schema";
        return false;
      }
      const liveFence = store.fence();
      const sameRangePrior = entry.answers.get(value);
      const cachedHeader = entry.cache.get(value)?.header;
      // Validate boot/epoch against the live fence, non-regressing inputRevisions against
      // the request-start header/prior range responses, and snapshotSeq strictly within the same
      // range so switching between independently cached ranges (e.g. 90d -> 7d) or concurrent
      // background polls on other routes never trigger false "stale" rejections.
      if (!liveFence || !Number.isSafeInteger(packet.snapshotSeq) || packet.snapshotSeq < 0
          || !revisionKeys.every(key => Number.isSafeInteger(packet.inputRevisions?.[key])
            && packet.inputRevisions[key] >= 0)
          || !sameEpoch(packet, liveFence)
          || (requestFence && sameEpoch(requestFence, liveFence) && !dominates(packet, requestFence))
          || !covers(packet, requestHeader) || !covers(packet, entry.fence)
          || (sameRangePrior && (packet.snapshotSeq < sameRangePrior.snapshotSeq || !coversRange(packet, sameRangePrior)))) {
        state[error] = "stale";
        return false;
      }
      if (shapeErr === "refresh_failed") {
        state[error] = "refresh_failed";
        return false;
      }
      // Compare with the last wire answer, even after an overview has updated the cache.
      if (samePacket(packet, sameRangePrior) && JSON.stringify(sameRangePrior[expected]) !== JSON.stringify(packet[expected])) {
        state[error] = "same_seq_mismatch";
        return false;
      }
      const { [expected]: data, ...header } = packet;
      const day = kind === "quota" && value === 1, measuredRange = isRead(kind, data, header);
      const read = measuredRange && (!sameEpoch(header, cachedHeader)
        || (day ? replacesReading(header, cachedHeader) : coversRange(header, cachedHeader)));
      if (measuredRange) for (const line of data) readWith.set(line, header);
      // A stale reply cannot serve as a cache hit. Its last readings still
      // belong to this range, even if the user has since selected another.
      const previous = previousRange(kind, field, value) ?? { display: [] };
      let last = previous.display, display = data, filled = false, withdrawn = false;
      if (kind === "quota") {
        if (header.historyMembers) header.historyMembers = historyMembers(header.historyMembers);
        const pending = provider => awaitingHistory(header, provider) || provider === "anthropic" && pendingClaude;
        display = owners.range(last, data, header, pending);
        if (!read) {
          const kept = confirmedLines(owners.remaining(last), header);
          withdrawn = kept !== last;
          last = measuredRange && day ? supplement(kept, previous.header, data, header) : kept;
          filled = last !== kept;
          previous.display = last;
          if (day && previous.header) Object.assign(getPanel(), { history: last, historyHeader: previous.header });
        }
      } else if (read && awaitingFlow(header)) {
        display = orderFlow(standInLines(last, data, () => true));
      } else if (kind === "flow") {
        display = orderFlow(display);
      }
      // Without one it only tells who is there. The range goes on with what it had, and with the time of that. If it had
      // nothing, the range on screen stays until the service has read this one.
      const held = !read && isRead(kind, last, previous.header);
      if (!read && !held && header.refreshPending && state[field] !== value && floor(kind)) {
        state[error] = "refresh_pending";
        return false;
      }
      // A withdrawal alone must survive close, but the empty packet is no new reading or revision floor.
      if (day && (read || filled || withdrawn))
        owners.keepDay(tz, held ? last : display, read || filled ? packet : null, withdrawn);
      if (read || filled) entry.answers.set(value, packet);
      if (read) {
        entry.fence = header;
        entry.cache.set(value, { display, header });
      }
      state[field] = value;
      state[kind + "Data"] = held ? last : display;
      // Consumers use the fetched endpoint's window anchor, not the bootstrap's.
      state[kind + "Header"] = held ? previous.header : header;
      state[error] = null;
      return true;
    } catch {
      if (id === entry.id && !controller.signal.aborted) state[error] = "request_failed";
      return false;
    } finally {
      if (id === entry.id) {
        entry.controller = null;
        state[loading] = false;
        requestRender(kind);
      }
    }
  }
  // Answers of another generation of the service are not compared with those of this one. What a chart shows stays, except
  // the lines of whoever has gone (`seed`).
  function renew(keepReadings = false) {
    for (const [kind, entry] of Object.entries(epochs)) {
      ++entry.id;
      entry.controller?.abort();
      entry.controller = entry.fence = entry.silentFor = null;
      entry.answers.clear();
      // Keep the capture time with the points. A different generation can
      // never qualify for a cache hit or set a floor on a new range request.
      if (!keepReadings) entry.cache.clear();
      else if (kind === "flow") {
        // The independent hour can supersede the overview even while another range is on screen.
        for (const range of entry.cache.keys()) if (range !== "1h") entry.cache.delete(range);
      }
      state[kind + "Loading"] = false;
      state[kind + "Error"] = null;
    }
  }
  function cancel() {
    renew();
    state.quotaHeader = state.flowHeader = null;
    state.quotaDays = 1;
    state.flowKey = "1h";
    state.quotaData = [];
    state.flowData = [];
  }
  return {
    state, cancel, renew,
    hour: () => previousRange("flow", "flowKey", "1h"),
    *quotaLines() {
      yield state.quotaData;
      for (const saved of epochs.quota.cache.values()) yield saved.display;
    },
    seed(panel, schemeB, emptyDay) {
      pendingClaude = schemeB.accounts.some(account => account.unconfirmed);
      const { header, historyHeader } = panel;
      function seedDefault(kind, field, key, data, header) {
        const entry = epochs[kind], cached = entry.cache.get(key);
        if (!replaces(header, cached?.header)) return cached;
        if (!covers(header, entry.fence)) return;
        const selected = state[field] === key, held = floor(kind), read = isRead(kind, data, header);
        if (selected && !replaces(header, held)) return;
        if (isBrowser && header && read && (data !== cached?.display || header !== cached?.header)) {
          entry.cache.set(key, { display: data, header });
        }
        if (selected && (read || !held) && (!entry.fence || isBrowser)) {
          state[kind + "Data"] = data;
          state[kind + "Header"] = header;
        }
      }
      // Withdraw from the reusable readings of every period. Keep the original
      // replies intact for same-sequence comparisons.
      const day = epochs.quota.cache.get(1), before = day?.display;
      for (const saved of epochs.quota.cache.values()) saved.display = owners.remaining(saved.display);
      if (day && emptyDay) day.display = confirmedLines(day.display, emptyDay);
      // The panel and the selected range often share the cached array. Check that array once per render.
      const heldDay = lines => lines === before ? day.display : confirmedLines(owners.remaining(lines), emptyDay);
      // The chosen range of the last generation stands until its next answer, which can take seconds or fail.
      state.quotaData = state.quotaDays === 1 ? heldDay(state.quotaData) : owners.remaining(state.quotaData);
      panel.history = heldDay(panel.history);
      const kept = seedDefault("quota", "quotaDays", 1, panel.history, historyHeader);
      if (kept) {
        const checked = !emptyDay && sameEpoch(historyHeader, kept.header)
          ? confirmedLines(kept.display, historyHeader) : kept.display;
        kept.display = supplement(checked, kept.header, panel.history, historyHeader);
        if (state.quotaDays === 1) state.quotaData = kept.display;
        panel.history = kept.display;
        panel.historyHeader = kept.header;
      }
      owners.keepDay(getTz(), panel.history);
      seedDefault("flow", "flowKey", "1h", panel.flow, panel.flowHeader ?? header);
      // A finished empty range also waits 45s. A startup placeholder still
      // needs its first reading as soon as the overview becomes available.
      if (isBrowser && panel.header?.asOf && sameEpoch(panel.header, store.fence())) {
        const liveAt = Date.parse(panel.header.asOf);
        if (state.quotaDays > 1 && Number.isFinite(liveAt) && !epochs.quota.controller
            && epochs.quota.silentFor !== liveAt) {
          const curAt = unread(state.quotaHeader) && !floor("quota") ? NaN : Date.parse(state.quotaHeader.asOf);
          if (!Number.isFinite(curAt) || liveAt - curAt >= 45000 || !sameEpoch(state.quotaHeader, panel.header)) {
            const d = state.quotaDays;
            epochs.quota.silentFor = liveAt;
            void select("quota", historyRoute + "?days=" + d, "quotaHistory",
              "quotaDays", d, packet => packet.days === d, true);
          }
        }
        if (state.flowKey !== "1h" && flowSeconds.has(state.flowKey) && Number.isFinite(liveAt)
            && !epochs.flow.controller && epochs.flow.silentFor !== liveAt) {
          const curAt = unread(state.flowHeader) && !floor("flow") ? NaN : Date.parse(state.flowHeader.asOf);
          if (!Number.isFinite(curAt) || liveAt - curAt >= 45000 || !sameEpoch(state.flowHeader, panel.header)) {
            const k = state.flowKey, sec = flowSeconds.get(k);
            epochs.flow.silentFor = liveAt;
            void select("flow", "/api/v1/overview/token-flow?range=" + k + "&bucketSeconds=" + sec, "tokenFlow",
              "flowKey", k, packet => packet.range === k && packet.bucketSeconds === sec, true);
          }
        }
      }
    },
    setQuotaRange(days) {
      if (!Number.isInteger(days) || days < 1 || days > 90) return Promise.resolve(false);
      return select("quota", historyRoute + "?days=" + days, "quotaHistory",
        "quotaDays", days, packet => packet.days === days);
    },
    setFlowRange(key, range, bucketSeconds) {
      if (!flowSeconds.has(range) || flowSeconds.get(range) !== bucketSeconds) return Promise.resolve(false);
      return select("flow", "/api/v1/overview/token-flow?range=" + range + "&bucketSeconds=" + bucketSeconds,
        "tokenFlow", "flowKey", key, packet => packet.range === range && packet.bucketSeconds === bucketSeconds);
    },
  };
}

function retainOverviewDetails(root, factory, deps) {
  // Reuse the existing exact tables and provenance/status logic. Only these
  // outputs are copied to the live tree; legacy cards/charts stay detached.
  const detached = root.cloneNode(true);
  const legacy = factory(detached, { ...deps, charts: false });
  const tables = belowFold.map(selector => [root.querySelector(selector), detached.querySelector(selector)]);
  const copied = new Map();
  const status = ["ovState", "coverage", "refreshPending", "asOf", "reason"];
  let previousScope;
  function updateComparison(target, html) {
    const scope = deps.store.fence();
    const details = () => target.querySelectorAll?.(".uf-model-summary[data-model-id]") ?? [];
    const key = row => row.dataset.figureId + "/" + row.dataset.modelId;
    const opened = new Set();
    let focused;
    if (sameEpoch(scope, previousScope)) {
      for (const row of details()) {
        if (row.querySelector("details")?.open) opened.add(key(row));
        if (row.contains(target.ownerDocument.activeElement)) focused = key(row);
      }
    }
    previousScope = scope;
    target.innerHTML = html;
    if (opened.size || focused) for (const row of details()) {
      if (opened.has(key(row))) row.querySelector("details").open = true;
      if (focused === key(row)) row.querySelector("summary").focus({ preventScroll: true });
    }
  }
  return {
    render() {
      legacy.render();
      for (const name of status) root.dataset[name] = detached.dataset[name];
      for (const [target, source] of tables) {
        // The view replaces a table's nodes only when its text changed.
        const table = source.firstChild;
        if (table && copied.get(source) === table) continue;
        copied.set(source, table);
        const sanitized = source.innerHTML
          .replace(/未换算（阶段 A）/g, "未换算（原生比例）")
          .replace(/未换算 · 阶段 A/g, "未换算 · 原生比例");
        if (sameMarkup(target, sanitized)) continue;
        if (source === tables[1][1]) updateComparison(target, sanitized);
        else target.innerHTML = sanitized;
      }
    },
    note: () => legacy.note?.(),
    dispose: () => legacy.dispose(),
  };
}

function createCompareReveal({ document, root, baseVariant, isHeroPending }) {
  const window = document.defaultView;
  const compareEl = () => document.getElementById("ov-compare") ?? root.querySelector?.("#ov-compare") ?? null;
  const isV2 = () => (document.documentElement?.dataset?.uiVariant ?? baseVariant) === "v2";
  const currentHash = () => (window?.location ?? document.location)?.hash ?? "";
  const listeners = new AbortController();
  let pendingHash = isCompareHash(currentHash()) ? currentHash() : null;
  let focusPending = Boolean(pendingHash);
  let triggerLink = null;
  let shellObserver = null;
  let rafId = 0;

  function setRevealed(show) {
    const el = compareEl();
    if (!el) return null;
    if (show && isV2()) el.setAttribute?.("data-v2-revealed", "true");
    else el.removeAttribute?.("data-v2-revealed");
    return el;
  }

  function resolveTargets(hash) {
    const compare = compareEl();
    if (!compare) return null;
    const id = decodeHashId(hash);
    if (!id) return null;
    if (id === "ov-compare") {
      const heading = document.getElementById("ov-compare-h") ?? compare.querySelector?.("#ov-compare-h, h2");
      return { exact: true, scroll: compare, focus: heading || compare };
    }
    const escaped = id.replaceAll("\\", "\\\\").replaceAll('"', '\\"');
    const target = document.getElementById(id) ?? compare.querySelector?.(`[id="${escaped}"]`);
    if (target && (target === compare || compare.contains?.(target))) {
      const windowEl = target.closest?.(".uf-window");
      const section = windowEl || target.closest?.(".ov-basis, section") || target;
      const focus = windowEl?.querySelector?.("h4")
        || (target.matches?.("section") ? target.querySelector?.("h3") : null)
        || target;
      return { exact: true, scroll: section, focus };
    }
    const heading = document.getElementById("ov-compare-h") ?? compare.querySelector?.("#ov-compare-h, h2");
    return { exact: false, scroll: compare, focus: heading || compare };
  }

  function isVisible(el) {
    if (!el || el.closest?.("[hidden]")) return false;
    if (typeof el.getClientRects === "function") return el.getClientRects().length > 0;
    return true;
  }

  function focusTarget(el) {
    if (!el || typeof el.focus !== "function") return;
    const active = document.activeElement;
    const compare = compareEl();
    if (active && compare?.contains?.(active) && active !== el) return;
    const canMove = !active
      || active === document.body
      || active === document.documentElement
      || active === triggerLink
      || Boolean(active.matches?.('a[href="#ov-compare"], a[href^="#ov-compare-"]'));
    if (!canMove) return;
    if (!el.hasAttribute?.("tabindex")) el.tabIndex = -1;
    el.focus({ preventScroll: true });
  }

  function alignIfNeeded(scrollTarget, force = false) {
    if (!scrollTarget || typeof scrollTarget.scrollIntoView !== "function") return;
    if (!force && typeof scrollTarget.getBoundingClientRect === "function" && window?.innerHeight) {
      const box = scrollTarget.getBoundingClientRect();
      const topbar = document.querySelector?.(".topbar")?.getBoundingClientRect?.().bottom ?? 0;
      const ceiling = Math.min(window.innerHeight - 100, topbar + 64);
      if (box.height > 0 && box.top >= topbar - 2 && box.top <= ceiling && box.bottom > topbar) return;
    }
    scrollTarget.scrollIntoView({ block: "start", behavior: "instant" });
  }

  function cancelPending() {
    pendingHash = null;
    focusPending = false;
    triggerLink = null;
  }

  function settle(forceScroll = false) {
    const hash = pendingHash ?? currentHash();
    if (!isCompareHash(hash)) {
      setRevealed(false);
      cancelPending();
      return;
    }
    const compare = setRevealed(true);
    if (!pendingHash || !compare || !isVisible(compare)) return;
    const resolved = resolveTargets(pendingHash);
    if (!resolved) return;
    alignIfNeeded(resolved.scroll, forceScroll);
    if (focusPending) focusTarget(resolved.focus);
    const heroBusy = document.getElementById("ov-r1a")?.getAttribute?.("aria-busy") === "true";
    const populated = Boolean(compare.querySelector?.('section[id^="ov-compare-"]'));
    if (!heroBusy && !isHeroPending() && (resolved.exact || populated)) cancelPending();
  }

  function scheduleSettle(forceScroll = false) {
    if (typeof window?.requestAnimationFrame !== "function") {
      settle(forceScroll);
      return;
    }
    window.cancelAnimationFrame?.(rafId);
    rafId = window.requestAnimationFrame(() => {
      rafId = 0;
      settle(forceScroll);
    });
  }

  function watchShellIfHidden() {
    if (shellObserver) return;
    const shell = document.getElementById("app-shell");
    if (!shell?.hidden || typeof MutationObserver !== "function") return;
    shellObserver = new MutationObserver(() => {
      if (!shell.hidden) {
        shellObserver?.disconnect();
        shellObserver = null;
        if (pendingHash) scheduleSettle(true);
      }
    });
    shellObserver.observe(shell, { attributes: true, attributeFilter: ["hidden"] });
  }

  setRevealed(isCompareHash(currentHash()));
  if (pendingHash) {
    watchShellIfHidden();
    scheduleSettle(true);
  }

  const signal = { signal: listeners.signal };
  window?.addEventListener?.("wheel", cancelPending, { ...signal, passive: true });
  window?.addEventListener?.("touchstart", cancelPending, { ...signal, passive: true });
  const cancelOnInteract = event => {
    const compare = compareEl();
    if (compare?.contains?.(event.target)) cancelPending();
  };
  root.addEventListener?.("pointerdown", cancelOnInteract, signal);
  root.addEventListener?.("keydown", cancelOnInteract, signal);

  root.addEventListener?.("click", event => {
    if (event.defaultPrevented || (event.button ?? 0) !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    const link = event.target?.closest?.('a[href^="#"]');
    const href = link?.getAttribute?.("href");
    if (!isCompareHash(href)) return;
    // Reveal synchronously before native anchor navigation so #ov-compare has layout height.
    setRevealed(true);
    pendingHash = href;
    focusPending = true;
    triggerLink = link;
    scheduleSettle(currentHash() === href);
  }, signal);

  window?.addEventListener?.("hashchange", () => {
    const hash = currentHash();
    if (!isCompareHash(hash)) {
      setRevealed(false);
      cancelPending();
      return;
    }
    setRevealed(true);
    pendingHash = hash;
    focusPending = true;
    watchShellIfHidden();
    scheduleSettle(true);
  }, signal);

  return {
    sync() {
      setRevealed(isCompareHash(currentHash()));
      if (pendingHash) scheduleSettle(false);
    },
    cancelPending,
    dispose() {
      listeners.abort();
      shellObserver?.disconnect();
      shellObserver = null;
      if (rafId) window?.cancelAnimationFrame?.(rafId);
      rafId = 0;
      cancelPending();
      setRevealed(false);
    },
  };
}

export function createVariantOrchestrator({
  document, config, store, shell, api, heroApi = null, lastReplies = null, format, accountLabels, onForecastUpdate,
  importModule = path => import(path),
}) {
  const views = new Map();
  if (!config.enabled) {
    applyVariantConfig(document, config);
    return { loadView: async () => null };
  }
  applyVariantConfig(document, config);
  if (config.preview !== "0") {
    ensureStylesheet(document, styleBase + "preview-bar.css?v=a55");
    mountPreviewBar(document, config);
  }
  const window = document.defaultView;
  const zone = format.localZone();
  const modules = new Map();
  const load = path => {
    if (!modules.has(path)) modules.set(path, importModule(path));
    return modules.get(path);
  };
  let shared;
  // Opening a page draws it from the data of that moment. A page that nobody sees only keeps its data current.
  const onScreen = id => (document.body?.dataset?.providerView ?? id) === id;
  const pending = new Set();
  function requestRender(target = "all") {
    const queued = pending.size > 0;
    pending.add(target);
    if (queued) return;
    queueMicrotask(() => {
      const targets = [...pending];
      pending.clear();
      for (const [id, view] of views) {
        if (targets.includes("all") || targets.includes(id)
            || id === "overview" && targets.some(slot => overviewSlots.includes(slot))
            || (id === "anthropic" || id === "google") && (targets.includes("quota") || targets.includes("flow"))) {
          view.render("interaction", targets);
        } else if (targets.includes("hero") && (id === "anthropic" || id === "google")) {
          view.refreshEstimates();
        }
      }
    });
  }
  const owners = createOwners(store);
  const ranges = createRanges({ api, store, owners, getTz: () => ctx.tz, getPanel: () => ctx.panel, requestRender });
  const filterState = { quotaProvider: "all", flowProvider: "all" };
  const heroIsBrowser = typeof window !== "undefined" && /^https?:$/.test(window.location?.protocol ?? "");
  let recalled = false;
  let receipt;
  const ctx = {
    slotVariants: config.slotVariants, store, shell, api, format, accountLabels, figures: store.figures, codexAccounts,
    tz: store.canonicalTz(zone), requestRender: () => requestRender(),
    heroEstimates: null, conversions: createConversions({ fence: () => store.fence(), figures: store.figures }), heroStatus: "loading",
    get liveQuota() {
      return receipt && samePendingRollout(receipt.current, liveQuota.current) && sameEpoch(receipt.scope, store.fence())
        ? receipt.value : liveQuota.current;
    },
    rangeState: ranges.state, filterState,
    // The chart that starts a range request writes over its own status, so it is drawn anew afterwards.
    setQuotaRange(...choice) { drawnFrom.delete("quota"); return ranges.setQuotaRange(...choice); },
    setFlowRange(...choice) { drawnFrom.delete("flow"); return ranges.setFlowRange(...choice); },
    setFilter(kind, value) {
      if (!["quota", "flow"].includes(kind) || !["all", ...(kind === "quota" ? providers : flowProviders)].includes(value)) return;
      const field = kind + "Provider";
      if (filterState[field] === value) return;
      filterState[field] = value;
      ranges.state[kind + "Error"] = null;
      requestRender(kind);
    },
  };
  let selectedSlot, fence = store.fence(), last = null;
  try { selectedSlot = window.sessionStorage.getItem(slotPreference); } catch { /* tab-local only */ }
  if (!accounts.includes(selectedSlot)) selectedSlot = null;
  function selectAccount(slot) {
    if (!accounts.includes(slot) || slot === (selectedSlot ?? ctx.schemeB.activeAccount)) return;
    selectedSlot = slot;
    store.bumpSelection("anthropic.slot");
    try { window.sessionStorage.setItem(slotPreference, slot); } catch { /* tab-local only */ }
    requestRender("anthropic");
  }

  // Every drawing asks for its counts, so that midnight takes "today" away from a page that is open.
  const sameDay = (a, b) => days(ctx.tz)(new Date(a)) === days(ctx.tz)(new Date(b));
  const counts = createUsageHold(flowProviders, sameDay), googleCounts = createUsageHold(["google"], sameDay);
  function keepCounts(part, settle, header) {
    const { get } = Object.getOwnPropertyDescriptor(part, "usage");
    Object.defineProperty(part, "usage", { configurable: true, enumerable: true,
      get: () => standingUsage(settle, usageIds, get.call(part), header?.asOf) });
  }

  // /live names the account of its reading, the packets and the conversions do not. They are of the account that the
  // service had when it began this generation, the first one that /live named since. It looks for another login every few
  // seconds. Until it has found one, its answers are still those of the account before.
  // Before the first packet: the login that the stored figures are of.
  const stored = lastReplies?.last("codex-account")?.data ?? null;
  const codex = { scope: null, owner: stored, panel: stored, named: null, lead: null, windows: [], since: 0, before: undefined, barred: false };
  function codexAccounts() {
    const scope = store.fence(), live = liveQuota.current, account = verifiedAccount(live?.lead);
    const named = account && account + "|" + live.lead.planType;
    if (scope && !sameEpoch(codex.scope, scope)) {
      const kept = lastReplies?.take("codex-account");
      Object.assign(codex, { scope, owner: typeof kept === "string" ? kept : null, before: live,
        panel: ctx.panel?.unconfirmed ? codex.panel : codex.owner });
    }
    if (named && named !== codex.named) Object.assign(codex, { named, since: Date.now() });
    // A change of the scope takes the live reading away. Its windows still tell which figures are of that login.
    if (named) Object.assign(codex, { lead: live.lead, windows: live.windows?.length ? live.windows : [live.lead] });
    // An answer from before the change was seen names the wrong one. So does an owner that lasts longer than any look for it.
    if (named && scope && named !== codex.owner && live !== codex.before && (!codex.owner || Date.now() - codex.since > 30000)) {
      codex.owner = named;
      lastReplies?.put("codex-account", named);
    }
    // Until the service has noticed another login its figures are of the one before, except a window that ends when one of /live does.
    const owner = ctx.panel?.unconfirmed ? codex.panel : codex.owner;
    const other = codex.named && owner && codex.named.split("|")[0] !== owner.split("|")[0];
    if (Boolean(other) !== codex.barred) {
      codex.barred = Boolean(other);
      if (other) {
        ctx.conversions.anew("openai");
        onForecastUpdate?.(ctx.conversions);
      }
      store.figures.only("openai", other ? figure => codex.windows.some(w =>
        Math.abs(Date.parse(w?.resetsAt) - Date.parse(figure.resetsAt)) < 1000) : null);
    }
    // /live can be a reading ahead of the packets.
    const windows = live?.windows?.length ? live.windows : live?.lead ? [live.lead] : [];
    store.figures.stream(windows.filter(w => w?.windowMinutes > 0 && ["primary", "secondary"].includes(w.windowName)).map(w => ({
      minutes: w.windowMinutes, source: w.source, state: w.hasConflict ? "conflict" : w.waiting ? "expired" : verifiedAccount(w) && !w.isStale && !w.isLastGood ? "current" : "local", remainingPercent: 100 - w.usedPercent,
      observedAt: w.observedAt, resetAt: w.resetsAt })), scope && scope.bootId + "/" + scope.scopeEpoch);
    return codex.named;
  }

  // Until the service notices the other login its replies are still of the one before.
  function takeConversions(reply, accounts) {
    const result = ctx.conversions.take(reply, store.fence(), accounts);
    if (codex.barred) ctx.conversions.anew("openai");
    if (store.fence()) onForecastUpdate?.(ctx.conversions);
    return result;
  }

  let shownRead = null, usageTimer;
  // One packet causes several notices. A chart finds out that nothing changed only after it has gone
  // through every point. Its reading, range and filter tell the same beforehand.
  const drawnFrom = new Map();
  const chartInputs = slot => (slot === "quota" || slot === "flow") && shownRead ? [shownRead, ctx.panel,
    ...["Data", "Header", "Loading", "Error"].map(field => ranges.state[slot + field]),
    ranges.state[slot === "quota" ? "quotaDays" : "flowKey"], filterState[slot + "Provider"]] : null;
  let heroEstAt = -Infinity, heroEstInflight = false, heroRetryTimer = null, heroGeneration = 0;
  let heroRetryDue = 0, failures = 0, retryDelay = 0, followUps = 0;
  let offerTimer = null;
  const offerEnds = new Set(), offerEndsAsked = new Set();
  // Each reading asks for its conversion once. A meter that changes quickly shares requests, and a failing service keeps
  // its own retry pace.
  const spacingMilliseconds = 2000;
  const readings = () => new Set(store.figures.all().map(f => JSON.stringify([f.id, f.account, f.minutes, f.left, f.readAt, f.resetsAt])));
  let priced = new Set();
  function askForReadings() {
    if (heroEstInflight || pendingHero || failures || ![...readings()].some(reading => !priced.has(reading))) return;
    askAgain(Math.max(0, heroEstAt + spacingMilliseconds - Date.now()));
  }
  // The figures are the only thing that says when a percentage, its age or its round has changed.
  const figuresUnsub = store.figures.subscribe(() => {
    askForReadings();
    requestRender("hero");
    requestRender("tables");
  });
  // The service answers with its last conversion while it reads the next one, and a newer official
  // percentage withdraws the price made for the one before. Neither may wait for the cooldown, which is
  // there for renders that bring nothing new: the page is often looked at for a few seconds only.
  function askAgain(delay) {
    if (!heroIsBrowser || document.hidden || !views.size) return;
    const due = Date.now() + delay;
    if (heroRetryTimer !== null && heroRetryDue <= due) return;
    clearTimeout(heroRetryTimer);
    heroRetryDue = due;
    heroRetryTimer = window.setTimeout(() => {
      heroRetryTimer = null;
      if (!views.size) return;
      heroEstAt = -Infinity;
      refreshHeroEstimates();
    }, delay);
  }
  let pendingHero = null;
  function retryHero() {
    ctx.heroStatus = "failed";
    retryDelay = [2500, 8000, 15000][Math.min(failures++, 2)];
    if (views.size) askAgain(retryDelay);
  }
  function publishHero(data, accounts) {
    const { failed, save } = takeConversions(data, accounts);
    ctx.heroEstimates = data;
    heroEstAt = Date.now();
    // The prefetched response may win the race with bootstrap. Keep it until
    // the store, independently of the estimate, names the actual boot and scope.
    if (data.forecastProviders?.length && !store.fence()) {
      pendingHero = data;
      return;
    }
    lastReplies?.put("hero-estimates", save);
    if (failed) retryHero();
    else {
      ctx.heroStatus = "ready";
      failures = 0;
      if (data.refreshing !== true) followUps = 0;
      else if (followUps < 6) askAgain([500, 1000, 1500, 2000, 4000, 8000][followUps++]);
      awaitOfferEnd(data);
    }
  }
  // When an offer ends, the same percentage is worth something else, and no reading tells it. An answer from before the end
  // may also arrive after it. So each end is asked for once, on a clock of its own that no other request puts off.
  function awaitOfferEnd(data) {
    for (const { offer } of data.anthropic.accounts)
      if (Date.parse(data.asOf) < Date.parse(offer?.until)) offerEnds.add(Date.parse(offer.until));
    askAtOfferEnd();
  }
  function askAtOfferEnd() {
    clearTimeout(offerTimer);
    const next = Math.min(...[...offerEnds].filter(end => !offerEndsAsked.has(end)));
    if (!Number.isFinite(next) || !views.size || document.hidden) return;
    const left = next + 1000 - Date.now();
    if (left > 0) offerTimer = window.setTimeout(askAtOfferEnd, Math.min(left, 2 ** 31 - 1));
    else if (!heroEstInflight) {
      heroEstAt = -Infinity;
      refreshHeroEstimates();
    }
  }
  function refreshHeroEstimates() {
    if (typeof heroApi !== "function" || heroEstInflight || pendingHero || document.hidden) return;
    const now = Date.now();
    if (now - heroEstAt < (failures ? retryDelay : 8000)) return;
    clearTimeout(heroRetryTimer);
    heroRetryTimer = null;
    heroEstInflight = true;
    for (const end of offerEnds) if (end + 1000 <= now) offerEndsAsked.add(end);
    priced = readings();
    const started = store.fence();
    const accounts = new Map(store.figures.all().map(f => [f.id, f.account]));
    const generation = heroGeneration;
    const obsolete = () => generation !== heroGeneration || (started && !sameEpoch(started, store.fence()));
    Promise.resolve(heroApi("/api/v1/overview/hero-estimates", { cache: "no-store" }))
      .then(data => {
        if (obsolete()) return;
        if (!validQuotes(data)) throw new Error("Incomplete estimate response");
        // The render below decides whether this answer prices what is on screen.
        heroEstInflight = false;
        if (!started && store.fence() && data.forecastProviders?.length) priced = readings();
        publishHero(data, accounts);
        requestRender("hero");
        requestRender("tables");
      })
      .catch(error => {
        if (obsolete()) return;
        heroEstAt = Date.now();
        if (error?.status === 409) {
          ctx.conversions.anew();
          lastReplies?.put("hero-estimates", null);
        }
        ctx.conversions.failed();
        onForecastUpdate?.(ctx.conversions);
        retryHero();
        requestRender("hero");
        requestRender("tables");
      })
      .finally(() => {
        heroEstInflight = false;
        if (!views.size) return;
        if (obsolete()) { refreshHeroEstimates(); return; }
        askForReadings();
      });
  }

  // The estimates are otherwise fetched only when the overview re-renders. A glance must not wait
  // for that, nor for the cooldown: bringing the window to the front fetches them at once.
  if (heroIsBrowser) {
    let foregroundCheck;
    function cancelCheck() {
      window.clearTimeout(foregroundCheck?.timer);
      foregroundCheck?.controller.abort();
      foregroundCheck = null;
      receipt = null;
    }
    window.addEventListener("tokenscope:quota-scope-changed", cancelCheck);
    window.addEventListener("tokenscope:local-quota", () => {
      if (receipt && !samePendingRollout(receipt.current, liveQuota.current)) {
        cancelCheck();
        if (!document.hidden) views.get("overview")?.render("reading", ["hero"]);
      }
    });
    document.addEventListener("visibilitychange", () => {
      if (!document.hidden) return;
      cancelCheck();
    });
    window.addEventListener("tokenscope:foreground-quota", () => {
      cancelCheck();
      const initial = liveQuota.current, scope = store.fence();
      if (config.slotVariants.hero !== "v4" || !scope || !awaitingRolloutReceipt(initial)) return;
      const generation = store.selection("provider.view");
      const check = foregroundCheck = { controller:new AbortController() };
      const active = () => foregroundCheck === check && !document.hidden && views.has("overview") &&
        document.body.dataset.providerView === "overview" && store.selection("provider.view") === generation &&
        sameEpoch(scope, store.fence()) && samePendingRollout(initial, liveQuota.current);
      // One small read after the collector's 400 ms coalescing window.
      // Neither poll /live nor launch another full forecast.
      check.timer = window.setTimeout(async () => {
        if (!active()) return;
        try {
          const data = await api("/api/v1/analytics/quota-preview", {
            cache:"no-store", signal:check.controller.signal, timeoutMilliseconds:2000,
          });
          if (!active()) return;
          const current = liveQuota.current;
          const value = confirmedRolloutPreview(initial, data);
          if (!value) return;
          receipt = { current, scope, value };
          views.get("overview").render("reading", ["hero"]);
        } catch { /* The local percentage remains usable. */ }
      }, 750);
    });
    const refreshOnForeground = () => {
      if (document.hidden || !views.has("overview")) return;
      heroEstAt = -Infinity;
      followUps = 0;
      // A reset or midnight can pass while hidden. Check dates before the network round trip.
      views.get("overview").render("reading", [...config.slotVariants.hero === "v4" ? ["hero"] : [], "usage", "tables"]);
      refreshHeroEstimates();
    };
    document.addEventListener("visibilitychange", refreshOnForeground);
    window.addEventListener("focus", refreshOnForeground);
    window.addEventListener("tokenscope:quota-reading", () => {
      cancelCheck();
      if (!document.hidden && config.slotVariants.hero === "v4") views.get("overview")?.render("reading", ["hero"]);
    });
  }

  function refreshData() {
    const next = store.fence();
    if (fence && !sameEpoch(fence, next)) {
      // What is on screen stays until each part of it has been read anew. The numbers of an account that is no longer
      // there leave when something names the present one. A stored page that was given up leaves nothing.
      if (!next) {
        last = null;
        ctx.conversions.clear();
      } else if (ctx.panel) {
        codexAccounts();
        last = lastParts(ctx);
      }
      ranges.renew(Boolean(next));
      ++heroGeneration;
      if (next?.bootId === fence.bootId) ctx.conversions.anew();
      ctx.heroEstimates = null;
      ctx.heroStatus = "loading";
      onForecastUpdate?.(ctx.conversions);
      failures = followUps = 0;
      heroEstAt = -Infinity;
    }
    fence = next;
    if (pendingHero && next) {
      const data = pendingHero;
      pendingHero = null;
      priced = readings();
      publishHero(data);
    }
    // The conversions of the last look belong to the packet that the store kept of it. They stand until this
    // look has its own.
    if (!recalled && next) {
      recalled = true;
      const last = ctx.heroEstimates ? null : lastReplies?.take("hero-estimates");
      if (validQuotes(last)) takeConversions(ctx.heroEstimates = last);
    }
    // Several views and several notices follow one packet. They share one reading of it, and a chart
    // whose reading is the one it was drawn from has nothing to do.
    const reading = store.version && [store.version(), selectedSlot,
      ...[scheme, observations].map(route => Boolean(store.awaitingInitial?.(route)))].join();
    let emptyDay;
    if (!reading || reading !== shownRead) {
      ctx.tz = store.canonicalTz(zone);
      const parts = readVariantData(store, ctx.tz, selectedSlot);
      const { header, history, historyHeader } = parts.panel;
      keepCounts(parts.panel, counts, parts.panel.header);
      keepCounts(parts.agObs, googleCounts, parts.agObs.overviewHeader);
      if (next && !unread(ctx.panel?.header) && unread(parts.panel.header) && ctx.panel.header !== last?.panel.header)
        last = lastParts(ctx);
      owners.read(parts, last, ranges.quotaLines(), store.header(bootstrap), ctx.panel?.history);
      if (last) last = standIn(last, parts, selectedSlot, owners);
      // Other parts of the page may still be standing in from before a restart. Only the displayed day can supply history.
      if (next && ctx.panel) {
        // Each partial overview continues the last accepted hour, including an independent reply.
        // A finished gap replaces older counts. An entirely borrowed grid keeps its cutoff too.
        if (awaitingFlow(header)) {
          const hour = ranges.hour();
          if (hour && isRead("flow", hour.display, hour.header)) {
            if (unread(header) || !parts.panel.flow.some(measured))
              Object.assign(parts.panel, { flow: hour.display, flowHeader: hour.header });
            else parts.panel.flow = orderFlow(standInLines(hour.display, parts.panel.flow, () => true));
          }
        }
        const pending = provider => awaitingHistory(historyHeader, provider) || provider === "anthropic"
          && parts.schemeB.accounts.some(account => account.unconfirmed);
        if (history.some(measured)) parts.panel.history = owners.mergeHistory(ctx.panel.history, history, pending);
        else {
          emptyDay = historyHeader;
          if (ctx.panel.history.some(measured))
            Object.assign(parts.panel, { history: ctx.panel.history, historyHeader: ctx.panel.historyHeader });
          else parts.panel.history = history;
        }
      }
      Object.assign(ctx, parts);
      ctx.schemeB.setActiveAccount = selectAccount;
      shownRead = reading;
    }
    ranges.seed(ctx.panel, ctx.schemeB, emptyDay);
    refreshHeroEstimates();
    // Counts that no packet has renewed for a while are named by their time.
    if (heroIsBrowser) {
      clearTimeout(usageTimer);
      const left = Date.parse(ctx.panel.header?.asOf) + usageLifetime - Date.now();
      if (left > 0) usageTimer = window.setTimeout(() => {
        if (document.hidden) return;
        views.get("overview")?.render("reading", [...config.slotVariants.hero === "v4" ? ["hero"] : [], "usage"]);
        views.get("google")?.refreshEstimates();
      }, left + 20);
    }
  }

  let metaUnsub = null;
  if (typeof store.subscribe === "function") {
    metaUnsub = store.subscribe("variant-meta", entry =>
      entry?.key?.route === scheme || entry?.key?.route === observations,
      () => {
        if (!views.has("overview")) return;
        requestRender("hero");
        requestRender("quota");
      });
  }
  async function loadView(id) {
    const chosen = id === "overview" ? overviewSlots : [id];
    // Begin the existing, shared coverage read alongside module loading.
    if (id === "overview" && config.slotVariants.quota === "v3" && heroIsBrowser && typeof api === "function") {
      void loadQuotaInterruptions(api, document);
    }
    shared ??= Promise.all([load("./shared-charts-ui.js"), load("./shared-cards-ui.js")])
      .then(([charts, cards]) => Object.assign(ctx, { charts, cards, syncBus: charts.createSyncCrosshairBus() }));
    const [renderers, legacy] = await Promise.all([
      Promise.all(chosen.map(async slot => {
        const variantId = config.slotVariants[slot];
        const { slots: exports } = await load("./variants/" + variantId + "/index.js");
        const render = exports?.[slots[slot][1]];
        if (typeof render !== "function") throw new TypeError("Missing variant renderer: " + variantId + "/" + slot);
        return { slot, render, context: Object.assign(Object.create(ctx), { variantId }) };
      })),
      id === "overview" ? load("./overview-dashboard.js") : null,
      shared,
    ]);
    return root => {
      refreshData();
      // The tables read the ledger directly. Use the same generation as the
      // displayed ledger, even when a native check has already advanced it.
      const details = legacy && retainOverviewDetails(root, legacy.createOverviewView, {
        store: { ...store, fence: () => ctx.panel.header ?? store.fence() }, shell, format, accountLabels, conversions: ctx.conversions,
      });
      const compareReveal = id === "overview"
        ? createCompareReveal({
          document, root, baseVariant: config.baseVariant,
          isHeroPending: () => typeof heroApi === "function" && ctx.heroStatus === "loading",
        })
        : null;
      let mounted = [], login = null;
      const mount = ({ slot, render, context }) => render(
        id === "overview" ? document.getElementById(slots[slot][0]) : root, context);
      if (id !== "overview") mounted = renderers.map(mount);
      const view = {
        // The default charts and 48h model rows are projected from bootstrap.
        // Reuse that same packet rather than building another Google snapshot.
        routes: () => id === "overview" ? [bootstrap] : [id === "anthropic" ? scheme : observations, bootstrap],
        render(reason, targets = ["all"]) {
          if (reason !== "reading") refreshData();
          if (reason !== "switch" && !onScreen(id)) {
            // The OpenAI page may be showing these counts. The overview goes on from the same packet.
            if (id === "overview") void ctx.panel.usage;
            details?.note();
            return;
          }
          if (id !== "overview") {
            mounted[0]?.render?.(reason);
            return;
          }
          // Another Codex login takes the numbers of the one before away everywhere at once.
          const named = codexAccounts();
          if (reason !== "interaction" && reason !== "reading" || named !== login || targets.includes("tables")) {
            login = named;
            details.render();
          }
          for (const [i, renderer] of renderers.entries()) {
            const { slot } = renderer;
            if (!targets.includes("all") && !targets.includes(slot)) continue;
            const inputs = chartInputs(slot);
            if (inputs && mounted[i] && drawnFrom.get(slot)?.every((value, n) => value === inputs[n])) continue;
            mounted[i]?.dispose?.();
            mounted[i] = mount(renderer);
            drawnFrom.set(slot, inputs);
            document.getElementById(slots[slot][0])?.removeAttribute("aria-busy");
          }
          compareReveal?.sync();
        },
        refreshEstimates() { if (onScreen(id)) for (const renderer of mounted) renderer?.refreshEstimates?.(); },
        activate() {
          for (const renderer of mounted) renderer?.activate?.();
          compareReveal?.sync();
        },
        deactivate() {
          compareReveal?.cancelPending();
          for (const renderer of mounted) renderer?.deactivate?.();
        },
        dispose() {
          views.delete(id);
          if (id === "overview") {
            clearTimeout(heroRetryTimer);
            clearTimeout(offerTimer);
            clearTimeout(usageTimer);
            heroRetryTimer = null;
            ranges.cancel();
            figuresUnsub();
            metaUnsub?.();
            metaUnsub = null;
          }
          compareReveal?.dispose();
          details?.dispose();
          for (const renderer of mounted) renderer?.dispose?.();
        },
      };
      views.set(id, view);
      return view;
    };
  }
  return { loadView, get conversions() { return ctx.conversions; } };
}
