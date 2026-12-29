// r48 PR-3 — dependency-free live controller and state machine for the
// multi-harness ("By Harness") overview surfaces.
// Connects the four read-only/rate-limited endpoints:
//   GET  /api/v1/harnesses/overview?range=...&tz=...
//   GET  /api/v1/harnesses/sources
//   POST /api/v1/harnesses/rescan
//   GET  /api/v1/otel/snippets
// Keeps last-known-good state intact across 429 cooldowns and transient errors,
// discards stale out-of-order responses via sequence tokens, loads CSS and DOM
// lazily only when visible, follows initial delayed discovery, and never weakens
// supplier-store.js's default 16-key bootstrap validation.

import {
  escapeHtml,
  renderHarnessBreakdownPanelHtml,
  renderOtlpSetupDrawerHtml,
  shouldShowHarnessDimensionToggle,
} from "./harnesses-panel.js";
import {
  resolveHarnessLocale,
  tHarness,
} from "./i18n-harnesses.js";

export const HARNESS_RANGES = Object.freeze(["today", "yesterday", "7d", "30d", "90d", "all"]);

export const HARNESS_ENDPOINTS = Object.freeze({
  overview: "/api/v1/harnesses/overview",
  sources: "/api/v1/harnesses/sources",
  rescan: "/api/v1/harnesses/rescan",
  snippets: "/api/v1/otel/snippets",
});

const RANGE_SET = new Set(HARNESS_RANGES);
const DEFAULT_REQUEST_TIMEOUT_MS = 30000;
const DEFAULT_RESCAN_TIMEOUT_MS = 60000;
const DEFAULT_RETRY_AFTER_SECONDS = 2;
const DEFAULT_DISCOVERY_RETRY_DELAYS_MS = Object.freeze([1500, 2000, 3500]);
const OVERVIEW_RECHECK_THROTTLE_MS = 15000;

const styleBase = /^https?:/.test(import.meta.url) ? new URL(".", import.meta.url).pathname : "/";
export const HARNESSES_STYLESHEET_HREF = `${styleBase}harnesses-panel.css?v=1`;

const hasOwn = (object, key) => Object.prototype.hasOwnProperty.call(object, key);
const isPlainRecord = value => value !== null
  && typeof value === "object"
  && !Array.isArray(value)
  && typeof value.then !== "function";

const CONTROLLER_TEXT = Object.freeze({
  "zh-CN": Object.freeze({
    dimensionLabel: "统计维度",
    rangeLabel: "工具统计时间范围",
    ranges: Object.freeze({
      today: "今日",
      yesterday: "昨日",
      "7d": "近 7 天",
      "30d": "近 30 天",
      "90d": "近 90 天",
      all: "全部",
    }),
    rescanning: "正在重新发现…",
    rescanCooldownButton: seconds => `冷却中 (${seconds}s)`,
    rescanUnattached: "本机发现服务当前未挂接（可能已禁用发现或处于夹具模式），已保留当前展示的来源列表。",
    rescanCompleted: (probed, active) => `已完成重新发现：探测 ${probed} 项，活跃 ${active} 项。`,
    rescanInProgress: seconds => `本机工具正在重新发现中，请等待 ${seconds} 秒后重试（已保留当前数据）。`,
    rescanRateLimited: seconds => `重新发现过于频繁，请等待 ${seconds} 秒后再试（已保留当前数据）。`,
    rescanFailed: "重新发现失败，已保留当前展示的工具列表与统计数据。",
    overviewFailed: "本机工具用量读取失败，已保留上次有效数据。",
    rangeSwitchFailed: (requested, active) => `切换到“${requested}”失败，当前仍显示“${active}”数据。`,
    sourcesFailed: "本机工具来源列表读取失败，已保留上次有效列表。",
    snippetsFailed: "OTLP 脱敏配置片段读取失败，请稍后重试。",
    snippetsUnredacted: "已拒绝未声明脱敏的 OTLP 配置响应，未显示或复制任何内容。",
    unauthorized: "本机访问令牌已失效，请从系统托盘重新打开仪表盘。",
    copied: "已复制脱敏配置片段（不含真实密钥，请手动粘贴配置）。",
    copyFailed: "自动复制失败，请手动选中上方脱敏片段复制。",
    copiedButton: "已复制",
    copyButton: "复制",
  }),
  "en-US": Object.freeze({
    dimensionLabel: "Breakdown dimension",
    rangeLabel: "Harness usage range",
    ranges: Object.freeze({
      today: "Today",
      yesterday: "Yesterday",
      "7d": "7d",
      "30d": "30d",
      "90d": "90d",
      all: "All",
    }),
    rescanning: "Rescanning...",
    rescanCooldownButton: seconds => `Cooldown (${seconds}s)`,
    rescanUnattached: "Local harness discovery is not attached (discovery may be disabled or in fixture mode). Existing sources were kept.",
    rescanCompleted: (probed, active) => `Rescan complete: ${probed} probed, ${active} active.`,
    rescanInProgress: seconds => `A harness rescan is already in progress. Retry in ${seconds}s (existing data kept).`,
    rescanRateLimited: seconds => `Harness rescan is rate-limited. Retry in ${seconds}s (existing data kept).`,
    rescanFailed: "Harness rescan failed. Existing sources and usage stats were kept.",
    overviewFailed: "Failed to load harness usage overview. Previous data was kept.",
    rangeSwitchFailed: (requested, active) => `Failed to switch to "${requested}". Still showing "${active}" data.`,
    sourcesFailed: "Failed to load harness sources. Previous list was kept.",
    snippetsFailed: "Failed to load redacted OTLP snippets. Please try again.",
    snippetsUnredacted: "Rejected an OTLP response without explicit redaction guarantees. Nothing was displayed or copied.",
    unauthorized: "Local access token expired. Reopen the dashboard from the system tray.",
    copied: "Copied redacted snippet (contains no real secrets; paste manually).",
    copyFailed: "Copy failed. Select and copy the redacted snippet manually.",
    copiedButton: "Copied",
    copyButton: "Copy",
  }),
});

function controllerText(locale) {
  return CONTROLLER_TEXT[resolveHarnessLocale(locale)] || CONTROLLER_TEXT["zh-CN"];
}

function resolveOptionValue(value, fallback) {
  if (typeof value === "function") {
    try {
      const resolved = value();
      return resolved !== undefined && resolved !== null && resolved !== "" ? resolved : fallback;
    } catch {
      return fallback;
    }
  }
  return value !== undefined && value !== null && value !== "" ? value : fallback;
}

function defaultTimeZone() {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || "UTC";
  } catch {
    return "UTC";
  }
}

function ensureHarnessesStylesheet(doc) {
  if (!doc?.head || typeof doc.createElement !== "function") return;
  const existing = typeof doc.head.querySelectorAll === "function"
    ? doc.head.querySelectorAll('link[rel="stylesheet"]')
    : [];
  for (const link of existing) {
    const href = link.getAttribute?.("href") ?? link.href ?? "";
    if (href === HARNESSES_STYLESHEET_HREF || /(?:^|\/)harnesses-panel\.css(?:\?|$)/.test(href)) {
      return;
    }
  }
  const link = doc.createElement("link");
  link.rel = "stylesheet";
  link.setAttribute("href", HARNESSES_STYLESHEET_HREF);
  if (typeof doc.head.append === "function") {
    doc.head.append(link);
  } else if (typeof doc.head.appendChild === "function") {
    doc.head.appendChild(link);
  }
}

/** Normalize an overview range token to one of the six API-supported ranges. */
export function normalizeHarnessRange(range) {
  const value = typeof range === "string" ? range.trim().toLowerCase() : "";
  return RANGE_SET.has(value) ? value : "today";
}

/** Build the query URL for GET /api/v1/harnesses/overview. */
export function buildHarnessOverviewUrl(range = "today", tz = defaultTimeZone()) {
  const safeRange = normalizeHarnessRange(range);
  const safeTz = typeof tz === "string" && tz.trim() ? tz.trim() : "UTC";
  const params = new URLSearchParams({ range: safeRange, tz: safeTz });
  return `${HARNESS_ENDPOINTS.overview}?${params.toString()}`;
}

/** Build the query URL for GET /api/v1/harnesses/sources. */
export function buildHarnessSourcesUrl(includeNotInstalled = false) {
  return includeNotInstalled
    ? `${HARNESS_ENDPOINTS.sources}?includeNotInstalled=true`
    : HARNESS_ENDPOINTS.sources;
}

/**
 * Parse a positive Retry-After duration in whole seconds from an HTTP header
 * (numeric delta-seconds or HTTP-date) with fallback to JSON body fields.
 */
export function parseRetryAfterSeconds(headerValue, body = null, nowMs = Date.now()) {
  const parseNumeric = raw => {
    if (typeof raw === "number" && Number.isFinite(raw) && raw > 0) {
      return Math.max(1, Math.ceil(raw));
    }
    if (typeof raw === "string") {
      const trimmed = raw.trim();
      if (/^\d+(?:\.\d+)?$/.test(trimmed)) {
        const numeric = Number(trimmed);
        if (Number.isFinite(numeric) && numeric > 0) return Math.max(1, Math.ceil(numeric));
      }
      const parsedDate = Date.parse(trimmed);
      if (Number.isFinite(parsedDate)) {
        const deltaSeconds = Math.ceil((parsedDate - nowMs) / 1000);
        if (deltaSeconds > 0) return deltaSeconds;
      }
    }
    return null;
  };

  const fromHeader = parseNumeric(headerValue);
  if (fromHeader !== null) return fromHeader;
  const fromBody = parseNumeric(body?.retryAfterSeconds ?? body?.retry_after_seconds);
  if (fromBody !== null) return fromBody;
  return DEFAULT_RETRY_AFTER_SECONDS;
}

function isExactScalarValue(value) {
  if (typeof value === "bigint") return value >= 0n;
  if (typeof value === "number") return Number.isSafeInteger(value) && value >= 0;
  if (typeof value === "string") return /^\d+$/.test(value.trim());
  return false;
}

function isStructuredBreakdownDto(value) {
  return isPlainRecord(value)
    && hasOwn(value, "totalTokens")
    && hasOwn(value, "freshInputTokens")
    && hasOwn(value, "outputTokens");
}

function isOfficialBootstrapHarnessSummary(value) {
  if (!isPlainRecord(value)) return false;
  if (hasOwn(value, "byHarness") || hasOwn(value, "by_harness") || hasOwn(value, "sources")) {
    return false;
  }
  const activeCount = value.activeHarnessCount;
  return Number.isSafeInteger(activeCount)
    && activeCount >= 0
    && isPlainRecord(value.todayByHarness)
    && isExactScalarValue(value.todayExactTokens)
    && typeof value.isExactConserved === "boolean";
}

function isOfficialHarnessOverviewResponse(value) {
  if (!isPlainRecord(value)) return false;
  if (typeof value.generatedAt !== "string" || !value.generatedAt.trim()) return false;
  if (typeof value.tz !== "string" || !value.tz.trim()) return false;
  if (typeof value.isExactConserved !== "boolean") return false;
  if (!isStructuredBreakdownDto(value.globalExactTokens)) return false;
  if (!Array.isArray(value.byHarness) || !Array.isArray(value.byBillingProvider)) return false;
  if (!isPlainRecord(value.today) || !Array.isArray(value.today.byHarness)) return false;
  if (!isPlainRecord(value.last7dByHarness)) return false;
  // Every official row uses explicit exactTokens breakdown objects rather than loose totalTokens.
  for (const row of value.byHarness) {
    if (!isPlainRecord(row) || !isStructuredBreakdownDto(row.exactTokens)) return false;
  }
  return true;
}

/**
 * Wrap scalar entries of API maps that are strictly guaranteed to contain only
 * exact token totals (`last7dByHarness` on official overview responses and
 * `todayByHarness` on official `bootstrap.harnessSummary`) into
 * `{ exactTokens: value }`. Object entries (such as generic `{ totalTokens }`)
 * are left untouched so harnesses-panel.js keeps blocking undifferentiated T4 totals.
 */
export function wrapKnownExactHarnessMap(map) {
  if (!isPlainRecord(map)) return null;
  const wrapped = {};
  for (const [harnessId, value] of Object.entries(map)) {
    if (isExactScalarValue(value)) {
      wrapped[harnessId] = { exactTokens: value };
    } else {
      wrapped[harnessId] = value;
    }
  }
  return wrapped;
}

/**
 * Return a non-mutating copy of an official TokenScope overview or bootstrap
 * harnessSummary payload whose known-exact scalar maps (`last7dByHarness` on
 * official `/api/v1/harnesses/overview` responses, `todayByHarness` on official
 * `bootstrap.harnessSummary`) are normalized to `{ exactTokens: value }`.
 * Generic compatibility inputs (such as pure T4 scalar fixtures) are returned
 * untouched so harnesses-panel.js preserves its T4 scalar guard.
 */
export function prepareOverviewForProjection(overviewPayload) {
  if (!isPlainRecord(overviewPayload)) return overviewPayload;
  let next = overviewPayload;
  const ensureCopy = () => {
    if (next === overviewPayload) next = { ...overviewPayload };
  };

  if (isOfficialHarnessOverviewResponse(overviewPayload)) {
    ensureCopy();
    next.last7dByHarness = wrapKnownExactHarnessMap(overviewPayload.last7dByHarness);
  } else if (isOfficialBootstrapHarnessSummary(overviewPayload)) {
    ensureCopy();
    next.todayByHarness = wrapKnownExactHarnessMap(overviewPayload.todayByHarness);
  }

  if (hasOwn(overviewPayload, "overview") && isPlainRecord(overviewPayload.overview)) {
    const inner = prepareOverviewForProjection(overviewPayload.overview);
    if (inner !== overviewPayload.overview) {
      ensureCopy();
      next.overview = inner;
    }
  }
  if (hasOwn(overviewPayload, "harnessSummary") && isPlainRecord(overviewPayload.harnessSummary)) {
    const inner = prepareOverviewForProjection(overviewPayload.harnessSummary);
    if (inner !== overviewPayload.harnessSummary) {
      ensureCopy();
      next.harnessSummary = inner;
    }
  }
  return next;
}

/**
 * Opt-in helper for callers that send `X-TokenScope-Harnesses: 1` on
 * `/api/v1/overview/bootstrap`: validates and peels off `harnessSummary` from
 * a shallow clone so the original 16-key bootstrap packet remains clean for
 * supplier-store.js's strict schema gate.
 */
export function extractBootstrapHarnessSummary(packet) {
  if (!isPlainRecord(packet) || !hasOwn(packet, "harnessSummary")) {
    return { basePacket: packet, harnessSummary: null };
  }
  const { harnessSummary: rawSummary, ...basePacket } = packet;
  if (!isOfficialBootstrapHarnessSummary(rawSummary)) {
    return { basePacket, harnessSummary: null };
  }
  return {
    basePacket,
    harnessSummary: {
      activeHarnessCount: rawSummary.activeHarnessCount,
      todayByHarness: wrapKnownExactHarnessMap(rawSummary.todayByHarness),
      todayExactTokens: rawSummary.todayExactTokens,
      isExactConserved: rawSummary.isExactConserved,
    },
  };
}

function sourceListFromPayload(sourcesPayload) {
  if (Array.isArray(sourcesPayload)) return sourcesPayload.filter(isPlainRecord);
  if (isPlainRecord(sourcesPayload) && Array.isArray(sourcesPayload.sources)) {
    return sourcesPayload.sources.filter(isPlainRecord);
  }
  return [];
}

function normalizeInstallStateKey(value) {
  if (typeof value === "number") {
    return ["not_installed", "installed_idle", "active", "unavailable", "disabled"][value] ?? "unknown";
  }
  if (typeof value !== "string") return "unknown";
  const lowered = value.trim().toLowerCase().replace(/[\s-]+/g, "_");
  switch (lowered) {
    case "not_installed":
    case "notinstalled":
    case "missing":
    case "absent":
      return "not_installed";
    case "installed_idle":
    case "installedidle":
    case "idle":
    case "installed":
      return "installed_idle";
    case "active":
    case "running":
      return "active";
    case "unavailable":
    case "error":
      return "unavailable";
    case "disabled":
    case "off":
      return "disabled";
    default:
      return lowered || "unknown";
  }
}

function readHarnessId(record) {
  if (!isPlainRecord(record)) return "";
  const raw = record.harnessId ?? record.harness_id ?? record.id ?? record.key ?? record.harness;
  return typeof raw === "string" || typeof raw === "number" ? String(raw).trim().toLowerCase() : "";
}

function classifySourceVisibility(sourcesList) {
  const visibleSourceIds = new Set();
  const hiddenCandidates = new Set();
  for (const entry of sourcesList) {
    const id = readHarnessId(entry);
    if (!id) continue;
    const state = normalizeInstallStateKey(entry.installState ?? entry.install_state ?? entry.state);
    if (entry.installed === false || entry.isInstalled === false || entry.is_installed === false
        || state === "disabled" || state === "not_installed") {
      hiddenCandidates.add(id);
    } else {
      visibleSourceIds.add(id);
    }
  }
  const hiddenOnlyKeys = new Set();
  for (const key of hiddenCandidates) {
    if (!visibleSourceIds.has(key)) hiddenOnlyKeys.add(key);
  }
  return { visibleSourceIds, hiddenOnlyKeys };
}

function positiveTokenValue(value) {
  if (typeof value === "bigint") return value > 0n;
  if (typeof value === "number") return Number.isSafeInteger(value) && value > 0;
  if (typeof value === "string") {
    const trimmed = value.trim();
    return /^\d+$/.test(trimmed) && BigInt(trimmed) > 0n;
  }
  if (isPlainRecord(value)) {
    for (const key of ["totalTokens", "total_tokens", "exactTokens", "exact_tokens", "total", "tokens"]) {
      if (hasOwn(value, key) && positiveTokenValue(value[key])) return true;
    }
    let partSum = 0n;
    for (const key of ["freshInputTokens", "cachedInputTokens", "cacheWrite5mTokens", "cacheWrite1hTokens", "outputTokens"]) {
      if (!hasOwn(value, key)) continue;
      const part = value[key];
      if (typeof part === "number" && Number.isSafeInteger(part) && part > 0) partSum += BigInt(part);
      else if (typeof part === "string" && /^\d+$/.test(part.trim())) partSum += BigInt(part.trim());
    }
    return partSum > 0n;
  }
  return false;
}

const USAGE_OBJECT_KEYS = Object.freeze([
  "exactTokens", "exact_tokens", "exact",
  "partialTokens", "partial_tokens",
  "estimatedTokens", "estimated_tokens", "estimated",
  "todayExactTokens", "today_exact_tokens", "todayTokens", "today_tokens",
  "last7dExactTokens", "last_7d_exact_tokens", "last7d",
  "totalTokens", "total_tokens", "total", "tokens",
]);

function recordHasObservedUsage(record) {
  if (!isPlainRecord(record)) return false;
  if (record.hasUsage === false || record.has_usage === false) return false;
  if (record.hasUsage === true || record.has_usage === true) return true;
  for (const key of USAGE_OBJECT_KEYS) {
    if (hasOwn(record, key) && positiveTokenValue(record[key])) return true;
  }
  for (const key of ["eventCount", "event_count", "sessionCount", "session_count"]) {
    const value = Number(record[key]);
    if (Number.isFinite(value) && value > 0) return true;
  }
  return false;
}

function isRecordHidden(record, hiddenOnlyKeys) {
  if (!isPlainRecord(record)) return false;
  if (record.hidden === true || record.installed === false || record.isInstalled === false || record.is_installed === false) {
    return true;
  }
  const state = normalizeInstallStateKey(record.installState ?? record.install_state ?? record.state);
  if (state === "not_installed" || state === "disabled") return true;
  const id = readHarnessId(record);
  return Boolean(id && hiddenOnlyKeys.has(id));
}

function collectUsageKeysFromList(list, hiddenOnlyKeys, target) {
  if (!Array.isArray(list)) return;
  for (const row of list) {
    if (!isPlainRecord(row) || isRecordHidden(row, hiddenOnlyKeys)) continue;
    const id = readHarnessId(row);
    if (!id) continue;
    if (recordHasObservedUsage(row)) target.add(id);
  }
}

function collectUsageKeysFromMap(map, hiddenOnlyKeys, target) {
  if (!isPlainRecord(map)) return;
  for (const [rawKey, value] of Object.entries(map)) {
    const id = rawKey.trim().toLowerCase();
    if (!id || hiddenOnlyKeys.has(id)) continue;
    if (isPlainRecord(value)) {
      if (!isRecordHidden(value, hiddenOnlyKeys) && recordHasObservedUsage(value)) target.add(id);
    } else if (positiveTokenValue(value)) {
      target.add(id);
    }
  }
}

function collectOverviewUsageKeys(preparedOverview, hiddenOnlyKeys, target) {
  if (!isPlainRecord(preparedOverview)) return;
  collectUsageKeysFromList(preparedOverview.byHarness, hiddenOnlyKeys, target);
  collectUsageKeysFromList(preparedOverview.by_harness, hiddenOnlyKeys, target);
  if (isPlainRecord(preparedOverview.today)) {
    collectUsageKeysFromList(preparedOverview.today.byHarness, hiddenOnlyKeys, target);
    collectUsageKeysFromList(preparedOverview.today.by_harness, hiddenOnlyKeys, target);
  }
  collectUsageKeysFromMap(preparedOverview.last7dByHarness, hiddenOnlyKeys, target);
  collectUsageKeysFromMap(preparedOverview.todayByHarness, hiddenOnlyKeys, target);
  collectUsageKeysFromMap(preparedOverview.today_by_harness, hiddenOnlyKeys, target);
}

/**
 * Keep panel rows, share bars, and conservation aligned to the exact same visible
 * harness set as activeHarnessCount without mutating state.overview or state.sources.
 * If an overview response still carries retired rows omitted from default /sources
 * (window usage keys > explicit activeHarnessCount), reconcile unambiguously when
 * unregistered rows match the excess, or veto conservation so raw totals are never
 * labeled verified for an inconsistent set.
 */
function reconcileProjectionInputs(preparedOverview, sourcesPayload) {
  if (!isPlainRecord(preparedOverview)) {
    return { overviewForPanel: preparedOverview, sourcesForPanel: sourcesPayload };
  }

  const explicitActiveCount = Number.isSafeInteger(preparedOverview.activeHarnessCount)
    && preparedOverview.activeHarnessCount >= 0
    ? preparedOverview.activeHarnessCount
    : null;
  if (explicitActiveCount === null) {
    return { overviewForPanel: preparedOverview, sourcesForPanel: sourcesPayload };
  }

  const sourcesList = sourceListFromPayload(sourcesPayload);
  const { visibleSourceIds, hiddenOnlyKeys } = classifySourceVisibility(sourcesList);
  const windowUsageKeys = new Set();
  collectOverviewUsageKeys(preparedOverview, hiddenOnlyKeys, windowUsageKeys);

  if (windowUsageKeys.size <= explicitActiveCount) {
    return { overviewForPanel: preparedOverview, sourcesForPanel: sourcesPayload };
  }

  const excess = windowUsageKeys.size - explicitActiveCount;
  if (sourcesPayload !== null) {
    const unregistered = [...windowUsageKeys].filter(id => !visibleSourceIds.has(id));
    if (unregistered.length > 0 && unregistered.length === excess) {
      const syntheticRetired = unregistered.map(harnessId => ({
        harnessId,
        installState: "not_installed",
      }));
      const mergedSources = isPlainRecord(sourcesPayload)
        ? { ...sourcesPayload, sources: [...sourcesList, ...syntheticRetired] }
        : [...sourcesList, ...syntheticRetired];
      return { overviewForPanel: preparedOverview, sourcesForPanel: mergedSources };
    }
  }

  return {
    overviewForPanel: { ...preparedOverview, isExactConserved: false },
    sourcesForPanel: sourcesPayload,
  };
}

function computeShowDimensionToggle(preparedOverview, sourcesPayload, bootstrapSummary) {
  return shouldShowHarnessDimensionToggle(preparedOverview, {
    sources: sourcesPayload,
    bootstrapSummary,
  });
}

const SNIPPET_COLLECTION_KEYS = Object.freeze(["snippets", "items", "gallery", "configs", "previews", "templates"]);

/**
 * Strictly enforce the read-only redacted OTLP snippets contract at the controller boundary:
 * reject any envelope marked `redacted: false`, filter out any item not explicitly marked
 * `redacted: true`, and never touch copy-only getters (`copyText`, etc.).
 */
function sanitizeOtlpSnippetsPayload(payload) {
  if (Array.isArray(payload)) {
    const valid = payload.filter(item => isPlainRecord(item) && item.redacted === true);
    if (payload.length > 0 && valid.length === 0) {
      return { valid: false, payload: null };
    }
    return { valid: true, payload: valid };
  }

  if (!isPlainRecord(payload)) {
    return { valid: false, payload: null };
  }

  if (payload.redacted === false) {
    return { valid: false, payload: null };
  }

  for (const key of SNIPPET_COLLECTION_KEYS) {
    if (!hasOwn(payload, key) || payload[key] === undefined || payload[key] === null) continue;
    const collection = payload[key];
    if (Array.isArray(collection)) {
      const validItems = collection.filter(item => isPlainRecord(item) && item.redacted === true);
      if (collection.length > 0 && validItems.length === 0) {
        return { valid: false, payload: null };
      }
      return { valid: true, payload: { ...payload, [key]: validItems } };
    }
    if (isPlainRecord(collection)) {
      const entries = Object.entries(collection);
      const validDict = {};
      let validCount = 0;
      for (const [entryKey, entryVal] of entries) {
        if (isPlainRecord(entryVal) && entryVal.redacted === true) {
          validDict[entryKey] = entryVal;
          validCount++;
        }
      }
      if (entries.length > 0 && validCount === 0) {
        return { valid: false, payload: null };
      }
      return { valid: true, payload: { ...payload, [key]: validDict } };
    }
  }

  // Single snippet object fallback: must explicitly declare redacted: true.
  if (payload.redacted === true) {
    return { valid: true, payload };
  }
  return { valid: false, payload: null };
}

function readHeader(headers, name) {
  if (!headers) return null;
  if (typeof headers.get === "function") return headers.get(name);
  const target = name.toLowerCase();
  for (const [key, value] of Object.entries(headers)) {
    if (key.toLowerCase() === target) return value;
  }
  return null;
}

function isAbortError(error, signal) {
  return Boolean(signal?.aborted) || error?.name === "AbortError";
}

function createAbortControllerSafe() {
  return typeof AbortController === "function"
    ? new AbortController()
    : { signal: { aborted: false, addEventListener() {}, removeEventListener() {} }, abort() { this.signal.aborted = true; } };
}

/**
 * Create a live multi-harness controller bound to `root`.
 * Works in browser DOMs, review-rv2 fake DOMs, and pure Node test doubles.
 */
export function createHarnessesController(root, options = {}) {
  const fetchFn = options.fetch ?? (typeof globalThis.fetch === "function" ? globalThis.fetch.bind(globalThis) : null);
  const getToken = options.getToken ?? (() => "");
  const getTz = () => String(resolveOptionValue(options.tz, defaultTimeZone()));
  const getLocale = () => resolveHarnessLocale(resolveOptionValue(options.locale, "zh-CN"));
  const overviewRoot = options.overviewRoot ?? null;
  const showPanelWhenSingle = options.showPanelWhenSingle === true;
  const includeNotInstalledDefault = options.includeNotInstalled === true;
  const nowFn = options.now ?? (() => Date.now());
  const setTimer = options.schedule?.setTimeout ?? ((fn, ms) => setTimeout(fn, ms));
  const clearTimer = options.schedule?.clearTimeout ?? (id => clearTimeout(id));
  const setIntervalFn = options.schedule?.setInterval ?? ((fn, ms) => setInterval(fn, ms));
  const clearIntervalFn = options.schedule?.clearInterval ?? (id => clearInterval(id));
  const clipboard = options.clipboard ?? (typeof globalThis.navigator !== "undefined" ? globalThis.navigator.clipboard : null);
  const onResponse = typeof options.onResponse === "function" ? options.onResponse : null;
  const onUnauthorized = typeof options.onUnauthorized === "function" ? options.onUnauthorized : null;
  const onDimensionChange = typeof options.onDimensionChange === "function" ? options.onDimensionChange : null;
  const onStateChange = typeof options.onStateChange === "function" ? options.onStateChange : null;
  const requestTimeoutMs = Number.isFinite(options.requestTimeoutMs) && options.requestTimeoutMs > 0
    ? options.requestTimeoutMs
    : DEFAULT_REQUEST_TIMEOUT_MS;
  const rescanTimeoutMs = Number.isFinite(options.rescanTimeoutMs) && options.rescanTimeoutMs > 0
    ? options.rescanTimeoutMs
    : DEFAULT_RESCAN_TIMEOUT_MS;
  const discoveryRetryDelaysMs = Array.isArray(options.discoveryRetryDelaysMs)
    ? options.discoveryRetryDelaysMs.filter(ms => Number.isFinite(ms) && ms >= 0)
    : DEFAULT_DISCOVERY_RETRY_DELAYS_MS;

  const state = {
    dimension: "provider",
    range: normalizeHarnessRange(options.range),
    pendingRange: null,
    tz: getTz(),
    locale: getLocale(),
    collapsed: options.initialCollapsed !== false,
    drawerOpen: false,
    showDimensionToggle: false,
    loadingOverview: false,
    loadingSources: false,
    loadingSnippets: false,
    rescanning: false,
    cooldownRemainingSeconds: 0,
    cooldownUntilMs: 0,
    cooldownInProgress: false,
    attached: null,
    discoveryPending: null,
    notice: null, // { tone: "info" | "warn" | "error" | "cooldown", text: string, source?: string }
    overview: null,
    preparedOverview: null,
    sources: null,
    snippets: null,
    bootstrapSummary: null,
    lastError: null,
    copiedToken: null,
    disposed: false,
  };

  let generation = 0;
  let copyEpoch = 0;
  let pendingGenerationRefresh = false;

  // Post-discovery / post-rescan / per-generation overview freshness & hide-lock state machine:
  // - Whenever discoveryPending transitions true -> false, initial discovery completion
  //   (null -> false with attached !== false) coincides with an overview started beforehand,
  //   or POST /rescan succeeds (attached), we advance overviewSyncEpoch, require a
  //   post-transition 200 OK overview commit, and track any previously visible source IDs
  //   dropped during that transition.
  // - Concurrent pre-transition overview reads or 503 failures NEVER clear this flag.
  // - overviewCommittedGeneration / sourcesCommittedGeneration track whether the current
  //   generation has successfully committed valid responses so initial /sources 503 or
  //   post-generation-switch retained old data keeps retrying on throttled ordinary
  //   notifications until synced, without introducing continuous steady-state polling.
  // - If explicit disabled/not_installed source evidence suppresses a stale snapshot below
  //   2 visible harnesses (even when the panel was already hidden because /sources arrived
  //   first), suppressReopenUntilFreshOverview blocks stale overview counts from resurrecting
  //   the panel when a later /sources response omits that entry, until a fresh 200 OK overview.
  let overviewSyncEpoch = 0;
  let requiredOverviewEpoch = 0;
  let overviewNeedsPostDiscoverySync = false;
  let postDiscoveryFollowUpEpoch = 0;
  let overviewCommittedGeneration = -1;
  let sourcesCommittedGeneration = -1;
  let lastCommittedOverviewSyncEpoch = -1;
  let lastDisabledSourceEpoch = 0;
  let refreshInFlight = 0;
  let inOverviewCommit = false;
  let suppressReopenUntilFreshOverview = false;
  let suppressReopenRequiredEpoch = 0;
  const pendingDroppedSourceIds = new Set();
  // A registry reply can omit retired slots. It must not make old usage current
  // again while the replacement overview is unavailable.
  const excludedFromSnapshot = new Set();

  let overviewSeq = 0;
  let sourcesSeq = 0;
  let snippetsSeq = 0;
  let rescanSeq = 0;

  let overviewAbort = null;
  let sourcesAbort = null;
  let snippetsAbort = null;
  let rescanAbort = null;
  let cooldownTimer = null;
  let copiedTimer = null;
  let discoveryRetryTimer = null;
  let discoveryRetryIndex = 0;
  let lastRefreshAtMs = -Infinity;

  const domListeners = createAbortControllerSafe();

  // Lazily created child regions: only materialized while visible so hidden
  // single-harness or unattached mounts keep #ov-harnesses-root completely empty.
  let toolbarEl = null;
  let statusEl = null;
  let panelHostEl = null;
  let drawerHostEl = null;
  let usesChildHosts = false;
  let lastToolbarLocale = null;
  let lastStatusHtml = null;
  let lastPanelHtml = null;
  let lastDrawerHtml = null;
  let lastRootHtml = null;

  function ensureHosts() {
    if (!root || usesChildHosts) return;
    const doc = root.ownerDocument;
    if (!doc || typeof doc.createElement !== "function" || typeof root.append !== "function") {
      return;
    }
    const existingToolbar = typeof root.querySelector === "function" ? root.querySelector("[data-harnesses-toolbar]") : null;
    if (existingToolbar) {
      toolbarEl = existingToolbar;
      statusEl = root.querySelector("[data-harnesses-status]");
      panelHostEl = root.querySelector("[data-harnesses-panel-host]");
      drawerHostEl = root.querySelector("[data-harnesses-drawer-host]");
      usesChildHosts = Boolean(toolbarEl && statusEl && panelHostEl && drawerHostEl);
      return;
    }
    toolbarEl = doc.createElement("div");
    toolbarEl.className = "ov-harnesses-toolbar";
    toolbarEl.setAttribute("data-harnesses-toolbar", "");
    toolbarEl.hidden = true;

    statusEl = doc.createElement("div");
    statusEl.className = "ov-harnesses-status";
    statusEl.setAttribute("data-harnesses-status", "");
    statusEl.setAttribute("role", "status");
    statusEl.setAttribute("aria-live", "polite");
    statusEl.setAttribute("aria-atomic", "true");
    statusEl.hidden = true;

    panelHostEl = doc.createElement("div");
    panelHostEl.className = "ov-harnesses-panel-host";
    panelHostEl.setAttribute("data-harnesses-panel-host", "");

    drawerHostEl = doc.createElement("div");
    drawerHostEl.className = "ov-harnesses-drawer-host";
    drawerHostEl.setAttribute("data-harnesses-drawer-host", "");

    root.append(toolbarEl, statusEl, panelHostEl, drawerHostEl);
    usesChildHosts = true;
  }

  function clearHiddenDom() {
    if (!root) return;
    if (usesChildHosts || lastRootHtml !== null || (root.children && root.children.length > 0)) {
      if (typeof root.replaceChildren === "function") {
        root.replaceChildren();
      } else {
        root.innerHTML = "";
      }
    }
    toolbarEl = null;
    statusEl = null;
    panelHostEl = null;
    drawerHostEl = null;
    usesChildHosts = false;
    lastToolbarLocale = null;
    lastStatusHtml = null;
    lastPanelHtml = null;
    lastDrawerHtml = null;
    lastRootHtml = null;
  }

  function snapshotState() {
    return {
      dimension: state.dimension,
      range: state.range,
      pendingRange: state.pendingRange,
      tz: state.tz,
      locale: state.locale,
      collapsed: state.collapsed,
      drawerOpen: state.drawerOpen,
      showDimensionToggle: state.showDimensionToggle,
      loadingOverview: state.loadingOverview,
      loadingSources: state.loadingSources,
      loadingSnippets: state.loadingSnippets,
      rescanning: state.rescanning,
      cooldownRemainingSeconds: state.cooldownRemainingSeconds,
      attached: state.attached,
      discoveryPending: state.discoveryPending,
      notice: state.notice ? { tone: state.notice.tone, text: state.notice.text } : null,
      overview: state.overview,
      sources: state.sources,
      snippets: state.snippets,
      lastError: state.lastError,
      disposed: state.disposed,
    };
  }

  function emitStateChange() {
    if (onStateChange && !state.disposed) {
      onStateChange(snapshotState());
    }
  }

  function syncDimensionAttributes(visible) {
    if (visible) {
      if (root?.dataset) {
        root.dataset.harnessDimension = state.dimension;
        root.dataset.harnessToggleVisible = String(state.showDimensionToggle);
      }
      if (overviewRoot?.dataset) {
        overviewRoot.dataset.harnessDimension = state.dimension;
      }
      return;
    }

    if (typeof root?.removeAttribute === "function") {
      root.removeAttribute("data-harness-dimension");
      root.removeAttribute("data-harness-toggle-visible");
    } else if (root?.dataset) {
      delete root.dataset.harnessDimension;
      delete root.dataset.harnessToggleVisible;
    }
    if (typeof overviewRoot?.removeAttribute === "function") {
      overviewRoot.removeAttribute("data-harness-dimension");
    } else if (overviewRoot?.dataset) {
      delete overviewRoot.dataset.harnessDimension;
    }
  }

  function canShowSurface() {
    return state.showDimensionToggle || state.drawerOpen || showPanelWhenSingle;
  }

  function syncDroppedSources(previousSourcesPayload, nextSourcesPayload, { trackDrops = false } = {}) {
    const nextVisible = classifySourceVisibility(sourceListFromPayload(nextSourcesPayload)).visibleSourceIds;
    for (const id of nextVisible) {
      pendingDroppedSourceIds.delete(id);
    }
    if (!trackDrops) return;
    const prevVisible = classifySourceVisibility(sourceListFromPayload(previousSourcesPayload)).visibleSourceIds;
    for (const id of prevVisible) {
      if (!nextVisible.has(id)) {
        pendingDroppedSourceIds.add(id);
      }
    }
  }

  function markOverviewPostDiscoverySyncRequired({ suppressAutoFollowUp = false } = {}) {
    ++overviewSyncEpoch;
    requiredOverviewEpoch = overviewSyncEpoch;
    overviewNeedsPostDiscoverySync = true;
    if (suppressAutoFollowUp) {
      postDiscoveryFollowUpEpoch = requiredOverviewEpoch;
    }
    return requiredOverviewEpoch;
  }

  function overviewContainsPendingDroppedSource(preparedOverview) {
    if (pendingDroppedSourceIds.size === 0 || !isPlainRecord(preparedOverview)) return false;
    const keys = new Set();
    collectOverviewUsageKeys(preparedOverview, new Set(), keys);
    for (const id of pendingDroppedSourceIds) {
      if (keys.has(id)) return true;
    }
    return false;
  }

  function shouldTriggerPostDiscoveryFollowUp() {
    return !state.disposed
      && overviewNeedsPostDiscoverySync
      && state.discoveryPending === false
      && state.attached !== false
      && !state.loadingOverview
      && !state.rescanning
      && state.lastError !== "unauthorized"
      && state.lastError !== "not_found"
      && postDiscoveryFollowUpEpoch < requiredOverviewEpoch;
  }

  function rememberExclusions(sources) {
    const { hiddenOnlyKeys } = classifySourceVisibility(sourceListFromPayload(sources));
    for (const id of hiddenOnlyKeys) excludedFromSnapshot.add(id);
    return hiddenOnlyKeys.size > 0;
  }

  function projectionSources() {
    if (!excludedFromSnapshot.size) return state.sources;
    const current = sourceListFromPayload(state.sources);
    const { hiddenOnlyKeys } = classifySourceVisibility(current);
    if ([...excludedFromSnapshot].every(id => hiddenOnlyKeys.has(id))) return state.sources;
    const rows = current.filter(s => !excludedFromSnapshot.has(readHarnessId(s)));
    for (const harnessId of excludedFromSnapshot) rows.push({ harnessId, installState: "disabled" });
    return { ...state.sources, sources: rows };
  }

  function recomputeVisibility() {
    const previousDimension = state.dimension;
    const wasToggleVisible = state.showDimensionToggle;
    const computedToggle = computeShowDimensionToggle(
      state.preparedOverview,
      projectionSources(),
      state.bootstrapSummary,
    );
    const suppressedByExplicitSourceState = !computedToggle
      && state.sources !== null
      && computeShowDimensionToggle(state.preparedOverview, null, state.bootstrapSummary);
    state.showDimensionToggle = suppressReopenUntilFreshOverview ? false : computedToggle;

    if (wasToggleVisible && !state.showDimensionToggle) {
      // Atomic downgrade when visible harness count drops below 2 (e.g. rescan disables/retires a tool).
      state.dimension = "provider";
      state.collapsed = true;
      state.drawerOpen = false;
      state.notice = null;
      state.copiedToken = null;
      if (copiedTimer !== null) {
        clearTimer(copiedTimer);
        copiedTimer = null;
      }
      ++copyEpoch;
      ++snippetsSeq;
      snippetsAbort?.abort("downgraded");
      snippetsAbort = null;
      state.loadingSnippets = false;

      if (!inOverviewCommit || overviewNeedsPostDiscoverySync) {
        const lockEpoch = overviewNeedsPostDiscoverySync
          ? requiredOverviewEpoch
          : markOverviewPostDiscoverySyncRequired({ suppressAutoFollowUp: true });
        suppressReopenUntilFreshOverview = true;
        suppressReopenRequiredEpoch = Math.max(suppressReopenRequiredEpoch, lockEpoch);
      }
    } else if (!state.showDimensionToggle && state.dimension !== "provider") {
      state.dimension = "provider";
    }

    if (suppressedByExplicitSourceState && (!inOverviewCommit || !state.loadingSources)) {
      const lockEpoch = lastCommittedOverviewSyncEpoch < lastDisabledSourceEpoch
        ? lastDisabledSourceEpoch
        : (overviewNeedsPostDiscoverySync && lastCommittedOverviewSyncEpoch < requiredOverviewEpoch
            ? requiredOverviewEpoch
            : markOverviewPostDiscoverySyncRequired({ suppressAutoFollowUp: true }));
      suppressReopenUntilFreshOverview = true;
      suppressReopenRequiredEpoch = Math.max(suppressReopenRequiredEpoch, lockEpoch);
    }

    // Keep bounded discovery follow-up running until initial discovery finishes (discoveryPending === false),
    // even if stale persisted data initially showed >= 2 harnesses.
    if (state.discoveryPending === false || (state.discoveryPending !== true && state.showDimensionToggle)) {
      clearDiscoveryRetryTimer();
    }

    if (previousDimension !== state.dimension && onDimensionChange) {
      onDimensionChange(state.dimension, snapshotState());
    }
  }

  function renderToolbarMarkup(locale) {
    const text = controllerText(locale);
    const providerLabel = tHarness("harness.dim.provider", {}, locale);
    const harnessLabel = tHarness("harness.dim.harness", {}, locale);
    const isHarness = state.dimension === "harness";
    const rangeButtons = HARNESS_RANGES.map(rangeKey => {
      const pressed = state.range === rangeKey;
      const pending = state.pendingRange === rangeKey;
      const label = text.ranges[rangeKey] ?? rangeKey;
      return `<button type="button" class="ov-harnesses-range-btn" data-harness-range="${escapeHtml(rangeKey)}" aria-pressed="${pressed ? "true" : "false"}"${pending ? ' aria-busy="true" data-pending="true"' : ""}>${escapeHtml(label)}</button>`;
    }).join("");

    return `<div class="ov-harnesses-dim-switch" data-harness-dim-switch role="tablist" aria-label="${escapeHtml(text.dimensionLabel)}"${state.showDimensionToggle ? "" : " hidden"}>
      <button type="button" role="tab" class="ov-harnesses-dim-btn" data-harness-dim="provider" aria-selected="${isHarness ? "false" : "true"}" tabindex="${isHarness ? "-1" : "0"}">${escapeHtml(providerLabel)}</button>
      <button type="button" role="tab" class="ov-harnesses-dim-btn" data-harness-dim="harness" aria-selected="${isHarness ? "true" : "false"}" aria-controls="ov-harnesses" tabindex="${isHarness ? "0" : "-1"}">${escapeHtml(harnessLabel)}</button>
    </div>
    <div class="ov-harnesses-ranges" data-harness-ranges role="group" aria-label="${escapeHtml(text.rangeLabel)}"${state.showDimensionToggle && isHarness ? "" : " hidden"}>${rangeButtons}</div>`;
  }

  function syncToolbarInPlace(container, locale) {
    if (!container || typeof container.querySelector !== "function") return false;
    const dimSwitch = container.querySelector("[data-harness-dim-switch]");
    const rangeGroup = container.querySelector("[data-harness-ranges]");
    if (!dimSwitch || !rangeGroup) return false;
    const isHarness = state.dimension === "harness";
    dimSwitch.hidden = !state.showDimensionToggle;
    const providerTab = container.querySelector('[data-harness-dim="provider"]');
    const harnessTab = container.querySelector('[data-harness-dim="harness"]');
    if (!providerTab || !harnessTab) return false;

    providerTab.setAttribute("aria-selected", isHarness ? "false" : "true");
    providerTab.setAttribute("tabindex", isHarness ? "-1" : "0");
    harnessTab.setAttribute("aria-selected", isHarness ? "true" : "false");
    harnessTab.setAttribute("tabindex", isHarness ? "0" : "-1");

    rangeGroup.hidden = !(state.showDimensionToggle && isHarness);
    if (typeof container.querySelectorAll === "function") {
      for (const btn of container.querySelectorAll("[data-harness-range]")) {
        const key = btn.getAttribute?.("data-harness-range") ?? btn.dataset?.harnessRange ?? "";
        const pressed = state.range === key;
        const pending = state.pendingRange === key;
        btn.setAttribute("aria-pressed", pressed ? "true" : "false");
        if (pending) {
          btn.setAttribute("aria-busy", "true");
          btn.setAttribute("data-pending", "true");
        } else {
          btn.removeAttribute?.("aria-busy");
          btn.removeAttribute?.("data-pending");
        }
      }
    }
    return true;
  }

  function syncRescanButtonElement(container, locale) {
    if (!container || typeof container.querySelector !== "function") return;
    const button = container.querySelector("[data-rescan-button]");
    if (!button) return;
    const text = controllerText(locale);
    const baseLabel = tHarness("harness.action.rescan", {}, locale);
    const inCooldown = state.cooldownRemainingSeconds > 0;
    const busy = state.rescanning;
    button.disabled = busy || inCooldown;
    button.setAttribute("aria-busy", busy ? "true" : "false");
    if (inCooldown) {
      button.setAttribute("data-cooldown-seconds", String(state.cooldownRemainingSeconds));
    } else if (typeof button.removeAttribute === "function") {
      button.removeAttribute("data-cooldown-seconds");
    }
    button.textContent = busy
      ? text.rescanning
      : inCooldown
        ? text.rescanCooldownButton(state.cooldownRemainingSeconds)
        : baseLabel;
  }

  function syncDrawerStateElement(container, locale) {
    if (!container || typeof container.querySelector !== "function") return;
    const drawer = container.querySelector("[data-otlp-drawer]");
    if (drawer) {
      drawer.hidden = !state.drawerOpen;
    }
    const openBtn = root && typeof root.querySelector === "function"
      ? root.querySelector('[data-action="open-otlp-drawer"]')
      : null;
    if (openBtn) {
      openBtn.setAttribute("aria-expanded", state.drawerOpen ? "true" : "false");
    }
    const text = controllerText(locale);
    if (typeof container.querySelectorAll === "function") {
      for (const copyBtn of container.querySelectorAll("[data-copy-snippet]")) {
        const token = copyBtn.getAttribute?.("data-copy-snippet") ?? copyBtn.dataset?.copySnippet ?? "";
        copyBtn.textContent = state.copiedToken && token === state.copiedToken
          ? text.copiedButton
          : text.copyButton;
      }
    }
  }

  function captureFocusSelector() {
    const doc = root?.ownerDocument;
    const active = doc?.activeElement;
    if (!active || !root || (typeof root.contains === "function" && !root.contains(active))) {
      return null;
    }
    const range = active.getAttribute?.("data-harness-range");
    if (range) return `[data-harness-range="${range}"]`;
    const dim = active.getAttribute?.("data-harness-dim");
    if (dim) return `[data-harness-dim="${dim}"]`;
    const copy = active.getAttribute?.("data-copy-snippet");
    if (copy) return `[data-copy-snippet="${copy}"]`;
    const action = active.getAttribute?.("data-action");
    if (action) return `[data-action="${action}"]`;
    if (active.hasAttribute?.("data-otlp-drawer") || active.getAttribute?.("id") === "ov-otlp-drawer") {
      return "[data-otlp-drawer]";
    }
    const id = active.getAttribute?.("id");
    if (id) return `#${id}`;
    return null;
  }

  function restoreFocusIfLost(focusSelector) {
    if (!focusSelector || !root || typeof root.querySelector !== "function") return;
    const doc = root.ownerDocument;
    const current = doc?.activeElement;
    const stillInside = Boolean(current && current.isConnected !== false && root.contains?.(current));
    if (stillInside) return;
    const target = root.querySelector(focusSelector);
    target?.focus?.({ preventScroll: true });
  }

  function render() {
    if (!root || state.disposed) return;
    state.locale = getLocale();
    const locale = state.locale;
    recomputeVisibility();

    const hasAnyData = state.preparedOverview !== null || state.sources !== null || state.bootstrapSummary !== null;
    const visible = state.showDimensionToggle
      || state.drawerOpen
      || (showPanelWhenSingle && hasAnyData);

    syncDimensionAttributes(visible);

    if (!visible) {
      state.notice = null;
      root.hidden = true;
      clearHiddenDom();
      emitStateChange();
      return;
    }

    const hasNotice = Boolean(state.notice && state.notice.text);
    const focusSelector = captureFocusSelector();
    ensureHarnessesStylesheet(root.ownerDocument);
    ensureHosts();
    root.hidden = false;

    const noticeMarkup = hasNotice ? escapeHtml(state.notice.text) : "";
    const basePanelPayload = state.preparedOverview
      ?? (state.bootstrapSummary ? { harnessSummary: state.bootstrapSummary } : null);
    const { overviewForPanel, sourcesForPanel } = reconcileProjectionInputs(basePanelPayload, projectionSources());
    const panelMarkup = renderHarnessBreakdownPanelHtml(overviewForPanel, sourcesForPanel, {
      locale,
      collapsed: state.collapsed,
    });
    const drawerMarkup = state.snippets !== null || state.drawerOpen
      ? renderOtlpSetupDrawerHtml(state.snippets ?? { snippets: [] }, { locale })
      : "";

    if (usesChildHosts) {
      toolbarEl.hidden = !state.showDimensionToggle;
      if (lastToolbarLocale !== locale || !syncToolbarInPlace(toolbarEl, locale)) {
        toolbarEl.innerHTML = renderToolbarMarkup(locale);
        lastToolbarLocale = locale;
      }

      statusEl.hidden = !hasNotice;
      statusEl.setAttribute("data-tone", state.notice?.tone ?? "info");
      if (lastStatusHtml !== noticeMarkup) {
        statusEl.innerHTML = noticeMarkup;
        lastStatusHtml = noticeMarkup;
      }

      if (lastPanelHtml !== panelMarkup) {
        panelHostEl.innerHTML = panelMarkup;
        lastPanelHtml = panelMarkup;
      }
      syncRescanButtonElement(panelHostEl, locale);

      if (lastDrawerHtml !== drawerMarkup) {
        drawerHostEl.innerHTML = drawerMarkup;
        lastDrawerHtml = drawerMarkup;
      }
      syncDrawerStateElement(drawerHostEl, locale);
    } else {
      const toolbarMarkup = renderToolbarMarkup(locale);
      const combined = `<div class="ov-harnesses-toolbar" data-harnesses-toolbar${state.showDimensionToggle ? "" : " hidden"}>${toolbarMarkup}</div>`
        + `<div class="ov-harnesses-status" data-harnesses-status role="status" aria-live="polite" aria-atomic="true" data-tone="${escapeHtml(state.notice?.tone ?? "info")}"${hasNotice ? "" : " hidden"}>${noticeMarkup}</div>`
        + `<div class="ov-harnesses-panel-host" data-harnesses-panel-host>${panelMarkup}</div>`
        + `<div class="ov-harnesses-drawer-host" data-harnesses-drawer-host>${drawerMarkup}</div>`;
      if (lastRootHtml !== combined) {
        root.innerHTML = combined;
        lastRootHtml = combined;
      }
      syncRescanButtonElement(root, locale);
      syncDrawerStateElement(root, locale);
    }

    restoreFocusIfLost(focusSelector);
    emitStateChange();
  }

  function clearCooldownTimer() {
    if (cooldownTimer !== null) {
      clearIntervalFn(cooldownTimer);
      cooldownTimer = null;
    }
  }

  function clearDiscoveryRetryTimer() {
    if (discoveryRetryTimer !== null) {
      clearTimer(discoveryRetryTimer);
      discoveryRetryTimer = null;
    }
  }

  function maybeScheduleDiscoveryRetry() {
    if (state.disposed
        || state.attached === false
        || state.discoveryPending === false
        || state.lastError === "not_found"
        || state.lastError === "unauthorized"
        || state.loadingOverview
        || state.loadingSources
        || state.rescanning
        || discoveryRetryTimer !== null) {
      return;
    }

    const explicitPending = state.discoveryPending === true;
    const implicitColdEmpty = state.discoveryPending === null
      && !state.showDimensionToggle
      && state.sources !== null
      && sourceListFromPayload(state.sources).length === 0;
    if (!explicitPending && !implicitColdEmpty) {
      return;
    }

    const maxAttempts = explicitPending
      ? discoveryRetryDelaysMs.length
      : Math.min(2, discoveryRetryDelaysMs.length);
    if (discoveryRetryIndex >= maxAttempts) {
      return;
    }

    const delayMs = discoveryRetryDelaysMs[discoveryRetryIndex];
    discoveryRetryIndex++;
    discoveryRetryTimer = setTimer(() => {
      discoveryRetryTimer = null;
      if (state.disposed || state.attached === false || state.discoveryPending === false) return;
      if (state.discoveryPending !== true && state.showDimensionToggle) return;
      void refresh({ _fromDiscoveryRetry: true });
    }, delayMs);
  }

  function updateCooldownNotice() {
    const text = controllerText(state.locale);
    if (state.cooldownRemainingSeconds > 0) {
      if (canShowSurface()) {
        state.notice = {
          tone: "cooldown",
          source: "rescan",
          text: state.cooldownInProgress
            ? text.rescanInProgress(state.cooldownRemainingSeconds)
            : text.rescanRateLimited(state.cooldownRemainingSeconds),
        };
      }
    } else if (state.notice?.tone === "cooldown") {
      state.notice = null;
    }
  }

  function startCooldown(seconds, inProgress) {
    clearCooldownTimer();
    const clamped = Math.max(1, Math.ceil(Number(seconds) || DEFAULT_RETRY_AFTER_SECONDS));
    state.cooldownRemainingSeconds = clamped;
    state.cooldownUntilMs = nowFn() + clamped * 1000;
    state.cooldownInProgress = Boolean(inProgress);
    updateCooldownNotice();
    render();

    cooldownTimer = setIntervalFn(() => {
      if (state.disposed) {
        clearCooldownTimer();
        return;
      }
      const remaining = Math.max(0, Math.ceil((state.cooldownUntilMs - nowFn()) / 1000));
      state.cooldownRemainingSeconds = remaining;
      if (remaining <= 0) {
        state.cooldownRemainingSeconds = 0;
        state.cooldownUntilMs = 0;
        state.cooldownInProgress = false;
        clearCooldownTimer();
      }
      updateCooldownNotice();
      render();
    }, 1000);
  }

  function adoptFreshSources(generatedAt, sourcesList, { discoveryPending = false } = {}) {
    ++sourcesSeq;
    sourcesAbort?.abort("superseded");
    sourcesAbort = null;
    state.loadingSources = false;
    state.sources = { generatedAt: generatedAt ?? null, sources: sourcesList };
    sourcesCommittedGeneration = generation;
    if (rememberExclusions(state.sources)) {
      ++overviewSyncEpoch;
      lastDisabledSourceEpoch = overviewSyncEpoch;
    }
    if (typeof discoveryPending === "boolean") {
      state.discoveryPending = discoveryPending;
      if (discoveryPending === false) {
        clearDiscoveryRetryTimer();
      }
    }
  }

  function invalidateGeneration(reason = "generation") {
    ++generation;
    ++overviewSeq;
    ++sourcesSeq;
    ++snippetsSeq;
    ++rescanSeq;
    ++copyEpoch;
    clearDiscoveryRetryTimer();
    clearCooldownTimer();
    if (copiedTimer !== null) {
      clearTimer(copiedTimer);
      copiedTimer = null;
    }
    overviewAbort?.abort(reason);
    sourcesAbort?.abort(reason);
    snippetsAbort?.abort(reason);
    rescanAbort?.abort(reason);
    overviewAbort = sourcesAbort = snippetsAbort = rescanAbort = null;
    state.loadingOverview = false;
    state.pendingRange = null;
    state.loadingSources = false;
    state.loadingSnippets = false;
    state.rescanning = false;
    state.cooldownRemainingSeconds = 0;
    state.cooldownUntilMs = 0;
    state.cooldownInProgress = false;
    state.copiedToken = null;
    state.lastError = null;
    state.attached = null;
    state.discoveryPending = null;
    discoveryRetryIndex = 0;
    lastRefreshAtMs = -Infinity;
    ++overviewSyncEpoch;
    requiredOverviewEpoch = overviewSyncEpoch;
    overviewNeedsPostDiscoverySync = false;
    postDiscoveryFollowUpEpoch = overviewSyncEpoch;
    pendingDroppedSourceIds.clear();
    if (suppressReopenUntilFreshOverview) {
      suppressReopenRequiredEpoch = overviewSyncEpoch;
    }
    if (lastDisabledSourceEpoch > 0) {
      lastDisabledSourceEpoch = overviewSyncEpoch;
    }
  }

  async function requestEndpoint(url, { method = "GET", timeoutMs = requestTimeoutMs, signal, isCurrent } = {}) {
    if (typeof fetchFn !== "function") {
      return { ok: false, status: 0, networkError: new Error("fetch is unavailable"), aborted: false, timedOut: false, body: null, headers: null };
    }

    const controller = createAbortControllerSafe();
    const relayAbort = () => controller.abort(signal?.reason ?? "aborted");
    if (signal?.aborted || state.disposed) {
      return { ok: false, status: 0, aborted: true, timedOut: false, body: null, headers: null };
    }
    signal?.addEventListener?.("abort", relayAbort, { once: true });

    let timedOut = false;
    const deadline = setTimer(() => {
      timedOut = true;
      controller.abort("timeout");
    }, timeoutMs);

    const isStaleOrCancelled = () =>
      state.disposed
      || Boolean(signal?.aborted)
      || (!timedOut && Boolean(controller.signal.aborted))
      || (typeof isCurrent === "function" && !isCurrent());

    try {
      const headers = { Accept: "application/json" };
      const token = String(resolveOptionValue(getToken, "") ?? "");
      if (token) headers["X-TokenScope-Token"] = token;
      if (method !== "GET" && method !== "HEAD") {
        headers["Content-Type"] = "application/json";
      }
      const init = {
        method,
        cache: "no-store",
        headers,
        signal: controller.signal,
      };
      if (method === "POST") init.body = "{}";

      const response = await fetchFn(url, init);
      if (timedOut) {
        return { ok: false, status: 0, body: null, headers: null, aborted: false, timedOut: true };
      }
      if (isStaleOrCancelled()) {
        return {
          ok: false,
          status: Number(response?.status ?? 0),
          body: null,
          headers: null,
          aborted: Boolean(signal?.aborted || controller.signal.aborted),
          timedOut: false,
          stale: true,
        };
      }

      let body = null;
      if (response && typeof response.json === "function") {
        try {
          body = await response.json();
        } catch (bodyError) {
          if (timedOut) {
            return { ok: false, status: 0, body: null, headers: null, aborted: false, timedOut: true, networkError: bodyError };
          }
          if (isAbortError(bodyError, controller.signal) || signal?.aborted) {
            return { ok: false, status: 0, body: null, headers: null, aborted: true, timedOut: false, networkError: bodyError };
          }
          body = null;
        }
      }

      if (timedOut) {
        return { ok: false, status: 0, body: null, headers: null, aborted: false, timedOut: true };
      }
      if (isStaleOrCancelled()) {
        return {
          ok: false,
          status: Number(response?.status ?? 0),
          body: null,
          headers: null,
          aborted: Boolean(signal?.aborted || controller.signal.aborted),
          timedOut: false,
          stale: true,
        };
      }

      // Only active, non-aborted, non-disposed, current-generation, latest-sequence responses may trigger external callbacks.
      onResponse?.(response);
      if (!isStaleOrCancelled() && response?.status === 401) {
        onUnauthorized?.();
      }

      return {
        ok: Boolean(response?.ok),
        status: Number(response?.status ?? 0),
        body,
        headers: response?.headers ?? null,
        aborted: false,
        timedOut: false,
      };
    } catch (error) {
      const aborted = !timedOut && (Boolean(signal?.aborted) || isAbortError(error, controller.signal));
      return {
        ok: false,
        status: 0,
        body: null,
        headers: null,
        aborted,
        timedOut,
        networkError: error,
      };
    } finally {
      clearTimer(deadline);
      signal?.removeEventListener?.("abort", relayAbort);
    }
  }

  async function loadOverview({ range = state.range, tz = getTz(), _isRangeSwitch = false } = {}) {
    if (state.disposed) return { status: "disposed" };
    const safeRange = normalizeHarnessRange(range);
    const safeTz = typeof tz === "string" && tz.trim() ? tz.trim() : "UTC";
    const isRangeSwitch = _isRangeSwitch || (state.overview !== null && safeRange !== state.range);

    const gen = generation;
    const seq = ++overviewSeq;
    const requestSyncEpoch = overviewSyncEpoch;
    overviewAbort?.abort("superseded");
    const controller = createAbortControllerSafe();
    overviewAbort = controller;
    state.loadingOverview = true;
    state.pendingRange = safeRange;
    if (isRangeSwitch) {
      render();
    }

    const url = buildHarnessOverviewUrl(safeRange, safeTz);
    const response = await requestEndpoint(url, {
      method: "GET",
      timeoutMs: requestTimeoutMs,
      signal: controller.signal,
      isCurrent: () => !state.disposed && gen === generation && !controller.signal.aborted && seq === overviewSeq,
    });

    if (state.disposed || gen !== generation || seq !== overviewSeq) {
      return { status: "stale", seq };
    }
    if (overviewAbort === controller) overviewAbort = null;
    state.loadingOverview = false;
    state.pendingRange = null;

    if (response.aborted) {
      if (isRangeSwitch) render();
      return { status: "aborted" };
    }

    if (response.ok && isPlainRecord(response.body)) {
      state.range = safeRange;
      state.tz = safeTz;
      state.overview = response.body;
      state.preparedOverview = prepareOverviewForProjection(response.body);
      overviewCommittedGeneration = gen;
      lastCommittedOverviewSyncEpoch = requestSyncEpoch;
      if (requestSyncEpoch >= lastDisabledSourceEpoch) excludedFromSnapshot.clear();
      state.lastError = null;
      if (state.notice?.source === "overview") {
        state.notice = null;
      }
      if (suppressReopenUntilFreshOverview && requestSyncEpoch >= suppressReopenRequiredEpoch) {
        suppressReopenUntilFreshOverview = false;
        suppressReopenRequiredEpoch = 0;
      }
      if (overviewNeedsPostDiscoverySync && requestSyncEpoch >= requiredOverviewEpoch) {
        if (!overviewContainsPendingDroppedSource(state.preparedOverview)) {
          pendingDroppedSourceIds.clear();
          overviewNeedsPostDiscoverySync = false;
        }
      }
      inOverviewCommit = true;
      try {
        render();
      } finally {
        inOverviewCommit = false;
      }
      maybeScheduleDiscoveryRetry();
      if (refreshInFlight === 0 && shouldTriggerPostDiscoveryFollowUp()) {
        postDiscoveryFollowUpEpoch = requiredOverviewEpoch;
        void loadOverview({ range: state.pendingRange ?? state.range, tz: getTz() });
      }
      return { status: "ok", data: response.body };
    }

    // Preserve previous committed range and overview data on error.
    // Never surface background notices or reopen the panel while hidden (showDimensionToggle === false).
    const text = controllerText(state.locale);
    state.lastError = response.status === 401
      ? "unauthorized"
      : response.status === 404
        ? "not_found"
        : response.timedOut
          ? "timeout"
          : "overview_failed";

    if (canShowSurface()) {
      if (response.status === 401 && (state.overview !== null || state.sources !== null || isRangeSwitch)) {
        state.notice = { tone: "error", source: "overview", text: text.unauthorized };
      } else if (isRangeSwitch) {
        const requestedLabel = text.ranges[safeRange] ?? safeRange;
        const activeLabel = text.ranges[state.range] ?? state.range;
        state.notice = { tone: "warn", source: "overview", text: text.rangeSwitchFailed(requestedLabel, activeLabel) };
      } else if (response.status !== 404 && (state.overview !== null || state.dimension === "harness")) {
        state.notice = { tone: "warn", source: "overview", text: text.overviewFailed };
      }
    }

    if (response.status === 404 || response.status === 401) {
      clearDiscoveryRetryTimer();
    }

    render();
    if (refreshInFlight === 0 && shouldTriggerPostDiscoveryFollowUp()) {
      postDiscoveryFollowUpEpoch = requiredOverviewEpoch;
      void loadOverview({ range: state.pendingRange ?? state.range, tz: getTz() });
    }
    return { status: "error", httpStatus: response.status, reason: state.lastError };
  }

  async function loadSources({ includeNotInstalled = includeNotInstalledDefault } = {}) {
    if (state.disposed) return { status: "disposed" };
    const gen = generation;
    const seq = ++sourcesSeq;
    sourcesAbort?.abort("superseded");
    const controller = createAbortControllerSafe();
    sourcesAbort = controller;
    state.loadingSources = true;

    const url = buildHarnessSourcesUrl(includeNotInstalled);
    const response = await requestEndpoint(url, {
      method: "GET",
      timeoutMs: requestTimeoutMs,
      signal: controller.signal,
      isCurrent: () => !state.disposed && gen === generation && !controller.signal.aborted && seq === sourcesSeq,
    });

    if (state.disposed || gen !== generation || seq !== sourcesSeq) {
      return { status: "stale", seq };
    }
    if (sourcesAbort === controller) sourcesAbort = null;
    state.loadingSources = false;

    if (response.aborted) {
      return { status: "aborted" };
    }

    if (response.ok && isPlainRecord(response.body) && Array.isArray(response.body.sources)) {
      const previousSources = state.sources;
      const previousDiscoveryPending = state.discoveryPending;
      const discoveryJustCompleted = previousDiscoveryPending === true
        && response.body.discoveryPending === false;
      const initialDiscoveryConfirmedWithConcurrentOverview = previousDiscoveryPending === null
        && response.body.attached !== false
        && response.body.discoveryPending === false
        && (state.loadingOverview || overviewCommittedGeneration === gen);
      const hasExplicitHiddenSource = rememberExclusions(response.body);

      state.sources = response.body;
      sourcesCommittedGeneration = gen;
      if (typeof response.body.attached === "boolean") {
        state.attached = response.body.attached;
      }
      if (typeof response.body.discoveryPending === "boolean") {
        state.discoveryPending = response.body.discoveryPending;
        if (response.body.discoveryPending === false) {
          clearDiscoveryRetryTimer();
        }
      }
      syncDroppedSources(previousSources, response.body, { trackDrops: discoveryJustCompleted });
      if (discoveryJustCompleted || initialDiscoveryConfirmedWithConcurrentOverview) {
        markOverviewPostDiscoverySyncRequired();
        if (hasExplicitHiddenSource) {
          lastDisabledSourceEpoch = requiredOverviewEpoch;
        }
      } else {
        if (hasExplicitHiddenSource) {
          ++overviewSyncEpoch;
          lastDisabledSourceEpoch = overviewSyncEpoch;
        }
        if (overviewNeedsPostDiscoverySync
            && lastCommittedOverviewSyncEpoch >= requiredOverviewEpoch
            && state.preparedOverview !== null
            && !overviewContainsPendingDroppedSource(state.preparedOverview)) {
          pendingDroppedSourceIds.clear();
          overviewNeedsPostDiscoverySync = false;
        }
      }
      state.lastError = null;
      if (state.notice?.source === "sources") {
        state.notice = null;
      }
      render();
      maybeScheduleDiscoveryRetry();
      if (refreshInFlight === 0 && shouldTriggerPostDiscoveryFollowUp()) {
        postDiscoveryFollowUpEpoch = requiredOverviewEpoch;
        void loadOverview({ range: state.pendingRange ?? state.range, tz: getTz() });
      }
      return { status: "ok", data: response.body };
    }

    // Never wipe previously known sources on error or reopen a hidden surface.
    const text = controllerText(state.locale);
    state.lastError = response.status === 401
      ? "unauthorized"
      : response.status === 404
        ? "not_found"
        : response.timedOut
          ? "timeout"
          : "sources_failed";

    if (canShowSurface()) {
      if (response.status === 401 && (state.overview !== null || state.sources !== null)) {
        state.notice = { tone: "error", source: "sources", text: text.unauthorized };
      } else if (response.status !== 404 && (state.sources !== null || state.dimension === "harness")) {
        state.notice = { tone: "warn", source: "sources", text: text.sourcesFailed };
      }
    }

    if (response.status === 404 || response.status === 401) {
      clearDiscoveryRetryTimer();
    }

    render();
    return { status: "error", httpStatus: response.status, reason: state.lastError };
  }

  async function refresh({
    range = state.range,
    tz = getTz(),
    includeNotInstalled = includeNotInstalledDefault,
    _fromDiscoveryRetry = false,
  } = {}) {
    if (state.disposed) return { status: "disposed" };
    clearDiscoveryRetryTimer();
    pendingGenerationRefresh = false;
    if (!_fromDiscoveryRetry) {
      discoveryRetryIndex = 0;
    }
    const gen = generation;
    lastRefreshAtMs = nowFn();
    refreshInFlight++;
    let overview;
    let sources;
    try {
      [overview, sources] = await Promise.all([
        loadOverview({ range, tz }),
        loadSources({ includeNotInstalled }),
      ]);
    } finally {
      refreshInFlight--;
    }
    if (!state.disposed && gen === generation && shouldTriggerPostDiscoveryFollowUp()) {
      postDiscoveryFollowUpEpoch = requiredOverviewEpoch;
      overview = await loadOverview({
        range: state.pendingRange ?? state.range,
        tz: getTz(),
      });
    }
    maybeScheduleDiscoveryRetry();
    return { overview, sources };
  }

  async function rescan({ bypassClientCooldown = false } = {}) {
    if (state.disposed) return { ok: false, status: "disposed" };
    if (state.rescanning) {
      return { ok: false, status: 429, throttled: true, inProgress: true, skipped: true };
    }
    if (!bypassClientCooldown && state.cooldownRemainingSeconds > 0) {
      return {
        ok: false,
        status: 429,
        throttled: true,
        inProgress: state.cooldownInProgress,
        retryAfterSeconds: state.cooldownRemainingSeconds,
        skipped: true,
      };
    }

    clearDiscoveryRetryTimer();
    discoveryRetryIndex = 0;

    const gen = generation;
    const seq = ++rescanSeq;
    rescanAbort?.abort("superseded");
    const controller = createAbortControllerSafe();
    rescanAbort = controller;
    state.rescanning = true;
    render();

    const response = await requestEndpoint(HARNESS_ENDPOINTS.rescan, {
      method: "POST",
      timeoutMs: rescanTimeoutMs,
      signal: controller.signal,
      isCurrent: () => !state.disposed && gen === generation && !controller.signal.aborted && seq === rescanSeq,
    });

    if (state.disposed || gen !== generation || seq !== rescanSeq) {
      return { ok: false, status: "stale", seq };
    }
    if (rescanAbort === controller) rescanAbort = null;
    state.rescanning = false;

    if (response.aborted) {
      render();
      return { ok: false, status: "aborted" };
    }

    const text = controllerText(state.locale);

    if (response.status === 429) {
      const body = isPlainRecord(response.body) ? response.body : {};
      const retryHeader = readHeader(response.headers, "Retry-After");
      const retryAfterSeconds = parseRetryAfterSeconds(retryHeader, body, nowFn());
      const inProgress = body.inProgress === true || body.errorCode === "rescan_in_progress";
      // Never clear state.sources or state.overview on 429!
      startCooldown(retryAfterSeconds, inProgress);
      return {
        ok: false,
        status: 429,
        throttled: true,
        inProgress,
        errorCode: typeof body.errorCode === "string" ? body.errorCode : (inProgress ? "rescan_in_progress" : "rescan_rate_limited"),
        retryAfterSeconds,
      };
    }

    if (response.ok && isPlainRecord(response.body)) {
      const body = response.body;
      const attached = body.attached !== false;
      state.attached = attached;
      state.lastError = null;

      if (!attached) {
        state.discoveryPending = false;
        clearDiscoveryRetryTimer();
        // Gentle non-destructive notice; adopt sources atomically (aborting stale GET & clearing loadingSources)
        // only when the server actually supplied non-empty fallback rows.
        if (Array.isArray(body.sources) && body.sources.length > 0) {
          adoptFreshSources(body.generatedAt, body.sources, { discoveryPending: false });
        }
        recomputeVisibility();
        if (canShowSurface()) {
          state.notice = { tone: "info", source: "rescan", text: text.rescanUnattached };
        }
        render();
        return { ok: true, status: 200, attached: false, body };
      }

      const previousSources = state.sources;
      if (Array.isArray(body.sources)) {
        // Atomically take over sources: advance seq, abort in-flight GET /sources, clear loadingSources.
        adoptFreshSources(body.generatedAt, body.sources, { discoveryPending: false });
        syncDroppedSources(previousSources, state.sources, { trackDrops: true });
      }
      const rescanSyncEpoch = markOverviewPostDiscoverySyncRequired({ suppressAutoFollowUp: true });
      if (classifySourceVisibility(sourceListFromPayload(state.sources)).hiddenOnlyKeys.size > 0) {
        lastDisabledSourceEpoch = rescanSyncEpoch;
      }

      const probed = Number.isFinite(Number(body.probedCount)) ? Number(body.probedCount) : 0;
      const active = Number.isFinite(Number(body.activeSlotCount)) ? Number(body.activeSlotCount) : 0;
      recomputeVisibility();
      if (canShowSurface()) {
        state.notice = { tone: "info", source: "rescan", text: text.rescanCompleted(probed, active) };
      }
      render();

      const targetRange = state.pendingRange ?? state.range;
      const overviewOutcome = await loadOverview({
        range: targetRange,
        tz: state.tz,
        _isRangeSwitch: targetRange !== state.range,
      });
      return { ok: true, status: 200, attached: true, body, overview: overviewOutcome };
    }

    // Transient failure / 5xx / 401 / network error: preserve existing sources and overview.
    state.lastError = response.status === 401 ? "unauthorized" : response.timedOut ? "timeout" : "rescan_failed";
    if (canShowSurface()) {
      state.notice = {
        tone: response.status === 401 ? "error" : "warn",
        source: "rescan",
        text: response.status === 401 ? text.unauthorized : text.rescanFailed,
      };
    }
    render();
    return { ok: false, status: response.status || 0, reason: state.lastError };
  }

  async function loadOtlpSnippets({ force = false } = {}) {
    if (state.disposed) return { status: "disposed" };
    if (!force && state.snippets !== null && !state.loadingSnippets) {
      return { status: "cached", data: state.snippets };
    }

    const gen = generation;
    const seq = ++snippetsSeq;
    snippetsAbort?.abort("superseded");
    const controller = createAbortControllerSafe();
    snippetsAbort = controller;
    state.loadingSnippets = true;

    const response = await requestEndpoint(HARNESS_ENDPOINTS.snippets, {
      method: "GET",
      timeoutMs: requestTimeoutMs,
      signal: controller.signal,
      isCurrent: () => !state.disposed && gen === generation && !controller.signal.aborted && seq === snippetsSeq,
    });

    if (state.disposed || gen !== generation || seq !== snippetsSeq) {
      return { status: "stale", seq };
    }
    if (snippetsAbort === controller) snippetsAbort = null;
    state.loadingSnippets = false;

    if (response.aborted) {
      return { status: "aborted" };
    }

    const text = controllerText(state.locale);
    if (response.ok && (isPlainRecord(response.body) || Array.isArray(response.body))) {
      const checked = sanitizeOtlpSnippetsPayload(response.body);
      if (!checked.valid) {
        state.lastError = "snippets_unredacted";
        if (canShowSurface()) {
          state.notice = { tone: "warn", source: "snippets", text: text.snippetsUnredacted };
        }
        render();
        return { status: "error", httpStatus: response.status, reason: "snippets_unredacted" };
      }
      state.snippets = checked.payload;
      if (state.notice?.source === "snippets") {
        state.notice = null;
      }
      render();
      return { status: "ok", data: checked.payload };
    }

    state.lastError = response.status === 401 ? "unauthorized" : "snippets_failed";
    if (canShowSurface()) {
      state.notice = {
        tone: response.status === 401 ? "error" : "warn",
        source: "snippets",
        text: response.status === 401 ? text.unauthorized : text.snippetsFailed,
      };
    }
    render();
    return { status: "error", httpStatus: response.status, reason: state.lastError };
  }

  async function openOtlpDrawer({ forceRefresh = false } = {}) {
    if (state.disposed) return { status: "disposed" };
    state.drawerOpen = true;
    render();
    const drawer = root?.querySelector?.("[data-otlp-drawer]");
    drawer?.focus?.({ preventScroll: true });
    return await loadOtlpSnippets({ force: forceRefresh || state.snippets === null });
  }

  function closeOtlpDrawer({ restoreFocus = true } = {}) {
    if (state.disposed || !state.drawerOpen) return;
    state.drawerOpen = false;
    render();
    if (restoreFocus) {
      root?.querySelector?.('[data-action="open-otlp-drawer"]')?.focus?.({ preventScroll: true });
    }
  }

  async function copySnippet(snippetToken) {
    if (state.disposed || !snippetToken) return false;
    const text = controllerText(state.locale);
    const codeEl = root?.querySelector?.(`#ov-snippet-code-${snippetToken}`);
    const redactedText = codeEl?.textContent ?? "";
    if (!redactedText) {
      if (canShowSurface()) {
        state.notice = { tone: "warn", source: "copy", text: text.copyFailed };
        render();
      }
      return false;
    }

    const gen = generation;
    const epoch = copyEpoch;
    try {
      if (!clipboard || typeof clipboard.writeText !== "function") {
        throw new Error("clipboard unavailable");
      }
      await clipboard.writeText(redactedText);
      if (state.disposed || gen !== generation || epoch !== copyEpoch || !canShowSurface()) {
        return false;
      }
      state.copiedToken = snippetToken;
      state.notice = { tone: "info", source: "copy", text: text.copied };
      if (copiedTimer !== null) clearTimer(copiedTimer);
      copiedTimer = setTimer(() => {
        copiedTimer = null;
        if (state.disposed || gen !== generation || epoch !== copyEpoch) return;
        state.copiedToken = null;
        render();
      }, 2000);
      render();
      return true;
    } catch {
      if (state.disposed || gen !== generation || epoch !== copyEpoch || !canShowSurface()) {
        return false;
      }
      state.notice = { tone: "warn", source: "copy", text: text.copyFailed };
      render();
      return false;
    }
  }

  function setDimension(nextDimension) {
    if (state.disposed) return state.dimension;
    const target = nextDimension === "harness" ? "harness" : "provider";
    if (target === "harness" && !state.showDimensionToggle) {
      return state.dimension;
    }
    const changed = state.dimension !== target;
    state.dimension = target;
    state.collapsed = target !== "harness";
    render();
    if (changed && onDimensionChange) {
      onDimensionChange(state.dimension, snapshotState());
    }
    if (target === "harness" && state.overview === null && !state.loadingOverview) {
      void refresh();
    }
    return state.dimension;
  }

  async function setRange(nextRange) {
    if (state.disposed) return { status: "disposed" };
    clearDiscoveryRetryTimer();
    const safeRange = normalizeHarnessRange(nextRange);
    return await loadOverview({ range: safeRange, tz: state.tz, _isRangeSwitch: true });
  }

  function toggleCollapsed(forceCollapsed) {
    if (state.disposed) return state.collapsed;
    state.collapsed = typeof forceCollapsed === "boolean" ? forceCollapsed : !state.collapsed;
    render();
    return state.collapsed;
  }

  function applyBootstrapSummary(summary) {
    if (state.disposed) return;
    if (isPlainRecord(summary)) {
      state.bootstrapSummary = prepareOverviewForProjection(summary);
    } else {
      state.bootstrapSummary = null;
    }
    render();
  }

  function notifyOverviewUpdated({ force = false, refresh: shouldRefresh } = {}) {
    if (state.disposed) {
      return false;
    }
    if (force) {
      invalidateGeneration("generation");
      if (shouldRefresh === true) {
        pendingGenerationRefresh = false;
        void refresh({ _fromDiscoveryRetry: true });
      } else {
        pendingGenerationRefresh = true;
      }
      return true;
    }
    if (pendingGenerationRefresh) {
      pendingGenerationRefresh = false;
      void refresh({ _fromDiscoveryRetry: true });
      return true;
    }
    const currentGenerationSynced = overviewCommittedGeneration === generation
      && sourcesCommittedGeneration === generation;
    // Discovery may be off while the historical ledger is readable. Stop after
    // a successful read (including an empty one), not after the first attempt.
    if ((state.attached === false && overviewCommittedGeneration === generation)
        || (state.showDimensionToggle
          && state.discoveryPending !== true
          && !overviewNeedsPostDiscoverySync
          && projectionSources() === state.sources
          && currentGenerationSynced)
        || state.loadingOverview
        || state.loadingSources
        || state.rescanning
        || state.lastError === "not_found"
        || state.lastError === "unauthorized") {
      return false;
    }
    if (nowFn() - lastRefreshAtMs < OVERVIEW_RECHECK_THROTTLE_MS) {
      return false;
    }
    void refresh({ _fromDiscoveryRetry: true });
    return true;
  }

  function handleClick(event) {
    if (state.disposed) return;
    const target = event?.target;
    if (!target || typeof target.closest !== "function") return;

    const dimButton = target.closest("[data-harness-dim]");
    if (dimButton) {
      const next = dimButton.getAttribute?.("data-harness-dim") ?? dimButton.dataset?.harnessDim;
      setDimension(next);
      return;
    }

    const rangeButton = target.closest("[data-harness-range]");
    if (rangeButton) {
      const next = rangeButton.getAttribute?.("data-harness-range") ?? rangeButton.dataset?.harnessRange;
      void setRange(next);
      return;
    }

    const actionEl = target.closest("[data-action]");
    if (actionEl) {
      const action = actionEl.getAttribute?.("data-action") ?? actionEl.dataset?.action;
      if (action === "toggle-harnesses") {
        toggleCollapsed();
        return;
      }
      if (action === "rescan-harnesses") {
        void rescan();
        return;
      }
      if (action === "open-otlp-drawer") {
        void openOtlpDrawer();
        return;
      }
      if (action === "close-otlp-drawer") {
        closeOtlpDrawer({ restoreFocus: true });
        return;
      }
    }

    const copyButton = target.closest("[data-copy-snippet]");
    if (copyButton) {
      const token = copyButton.getAttribute?.("data-copy-snippet") ?? copyButton.dataset?.copySnippet;
      void copySnippet(token);
    }
  }

  function handleKeyDown(event) {
    if (state.disposed || !event) return;
    if (event.key === "Escape" && state.drawerOpen) {
      event.preventDefault?.();
      closeOtlpDrawer({ restoreFocus: true });
      return;
    }

    const target = event.target;
    const dimButton = target?.closest?.("[data-harness-dim]");
    if (dimButton && state.showDimensionToggle) {
      if (!["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) return;
      const tabs = typeof root?.querySelectorAll === "function"
        ? [...root.querySelectorAll("[data-harness-dim]")]
        : [];
      if (tabs.length < 2) return;
      const currentIndex = Math.max(0, tabs.indexOf(dimButton));
      const nextIndex = event.key === "Home"
        ? 0
        : event.key === "End"
          ? tabs.length - 1
          : (currentIndex + (event.key === "ArrowRight" ? 1 : -1) + tabs.length) % tabs.length;
      const nextTab = tabs[nextIndex];
      const nextDim = nextTab.getAttribute?.("data-harness-dim") ?? nextTab.dataset?.harnessDim;
      event.preventDefault?.();
      setDimension(nextDim);
      const renderedTab = root?.querySelector?.(`[data-harness-dim="${nextDim}"]`) ?? nextTab;
      renderedTab?.focus?.({ preventScroll: true });
    }
  }

  if (root && typeof root.addEventListener === "function") {
    root.addEventListener("click", handleClick, { signal: domListeners.signal });
    root.addEventListener("keydown", handleKeyDown, { signal: domListeners.signal });
  }

  const doc = root?.ownerDocument;
  if (doc && typeof doc.addEventListener === "function") {
    doc.addEventListener("keydown", event => {
      if (event?.key === "Escape" && state.drawerOpen) {
        event.preventDefault?.();
        closeOtlpDrawer({ restoreFocus: true });
      }
    }, { signal: domListeners.signal });
  }

  function dispose() {
    if (state.disposed) return;
    state.disposed = true;
    ++generation;
    ++overviewSeq;
    ++sourcesSeq;
    ++snippetsSeq;
    ++rescanSeq;
    ++copyEpoch;
    clearCooldownTimer();
    clearDiscoveryRetryTimer();
    if (copiedTimer !== null) {
      clearTimer(copiedTimer);
      copiedTimer = null;
    }
    overviewAbort?.abort("disposed");
    sourcesAbort?.abort("disposed");
    snippetsAbort?.abort("disposed");
    rescanAbort?.abort("disposed");
    overviewAbort = sourcesAbort = snippetsAbort = rescanAbort = null;
    domListeners.abort("disposed");
  }

  render();

  const controller = {
    refresh,
    loadOverview,
    loadSources,
    rescan,
    loadOtlpSnippets,
    openOtlpDrawer,
    closeOtlpDrawer,
    copySnippet,
    setDimension,
    setRange,
    toggleCollapsed,
    applyBootstrapSummary,
    notifyOverviewUpdated,
    getState: snapshotState,
    render,
    dispose,
  };

  if (options.autoLoad === true) {
    void refresh();
  }

  return controller;
}

/** Convenience entry point used by providers.js to mount and auto-load the harness controller. */
export function mountHarnessesController(root, options = {}) {
  return createHarnessesController(root, { autoLoad: true, ...options });
}
