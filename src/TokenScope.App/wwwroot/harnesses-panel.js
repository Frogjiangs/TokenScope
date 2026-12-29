// r48 PR-3 — pure, dependency-free projections and renderers for the
// multi-harness surfaces. No DOM access, no network calls, no side effects:
// every value that comes from a payload passes through escapeHtml before it is
// placed into markup, and every CSS colour token comes from a fixed allowlist.

import {
  formatHarnessDedupRole,
  formatHarnessEnv,
  formatHarnessTier,
  normalizeHarnessDedupRole,
  normalizeHarnessTier,
  resolveHarnessLocale,
  tHarness,
} from "./i18n-harnesses.js";

// ---------------------------------------------------------------------------
// Tiny value helpers
// ---------------------------------------------------------------------------

const HTML_ESCAPES = Object.freeze({
  "&": "&amp;",
  "<": "&lt;",
  ">": "&gt;",
  '"': "&quot;",
  "'": "&#39;",
  "`": "&#96;",
});

const hasOwn = (object, key) => Object.prototype.hasOwnProperty.call(object, key);
const isObject = value => value !== null && typeof value === "object" && !Array.isArray(value);
const isThenable = value => value !== null && (typeof value === "object" || typeof value === "function") && typeof value.then === "function";
const isPlainRecord = value => isObject(value) && !isThenable(value);

/** Escape text for HTML text nodes and quoted attribute values. */
export function escapeHtml(value) {
  if (value === null || value === undefined) return "";
  return String(value).replace(/[&<>"'`]/g, ch => HTML_ESCAPES[ch]);
}

function firstDefined(...values) {
  for (const value of values) {
    if (value !== undefined && value !== null) return value;
  }
  return undefined;
}

function pick(object, keys) {
  if (!isObject(object)) return undefined;
  for (const key of keys) {
    if (hasOwn(object, key) && object[key] !== undefined && object[key] !== null) return object[key];
  }
  return undefined;
}

function pickString(object, keys) {
  const value = pick(object, keys);
  return typeof value === "string" ? value.trim() : "";
}

function normalizeKey(value) {
  return String(value ?? "").trim().toLowerCase();
}

function compareStrings(a, b) {
  return a < b ? -1 : a > b ? 1 : 0;
}

function toDomToken(value, fallback = "item") {
  const text = String(value ?? "").trim().toLowerCase().replace(/[^a-z0-9_-]+/g, "-").replace(/^-+|-+$/g, "");
  return text || fallback;
}

function singleLine(value, maxLength = 40) {
  const text = String(value ?? "").replace(/\s+/g, " ").trim();
  if (text.length <= maxLength) return text;
  return text.slice(0, maxLength - 1).trimEnd() + "\u2026";
}

// ---------------------------------------------------------------------------
// Token and number helpers (BigInt keeps conservation exact)
// ---------------------------------------------------------------------------

function bigToExactString(big) {
  return big === null || big === undefined ? null : big.toString();
}

function parseTokenString(raw) {
  const text = raw.trim();
  if (!/^\d+$/.test(text)) return null;
  try {
    return BigInt(text);
  } catch {
    return null;
  }
}

const BREAKDOWN_TOTAL_KEYS = [
  "totalTokens", "total_tokens", "tokensTotal", "tokens_total", "tokenTotal", "token_total",
  "total", "tokens",
];

const BREAKDOWN_PART_KEYS = [
  ["freshInputTokens", "fresh_input_tokens"],
  ["cachedInputTokens", "cached_input_tokens"],
  ["cacheWrite5mTokens", "cache_write_5m_tokens"],
  ["cacheWrite1hTokens", "cache_write_1h_tokens"],
  ["outputTokens", "output_tokens"],
];

function isUnsafeLargeIntegerNumber(value) {
  return typeof value === "number"
    && Number.isFinite(value)
    && Number.isInteger(value)
    && value > Number.MAX_SAFE_INTEGER;
}

/**
 * Parse a single lossless token scalar: a non-negative safe integer Number,
 * non-negative BigInt, or unsigned decimal integer string. Breakdown parts
 * must never recurse into the full breakdown-object parser, so nested objects
 * such as `{ totalTokens: 2 }` or `{ tokens: 2 }` are rejected here.
 */
function parseTokenScalarBigInt(value) {
  if (typeof value === "bigint") return value >= 0n ? value : null;
  if (typeof value === "number") {
    return Number.isSafeInteger(value) && value >= 0 ? BigInt(value) : null;
  }
  if (typeof value === "string") return parseTokenString(value);
  return null;
}

/**
 * Rebuild an exact count from the five standard breakdown parts. Every part
 * must be present as a lossless non-negative integer scalar: a missing field
 * is never treated as zero, and an unsafe/invalid/nested-object part vetoes
 * the whole breakdown.
 */
function sumCompleteBreakdownParts(value) {
  let sum = 0n;
  for (const aliases of BREAKDOWN_PART_KEYS) {
    const raw = pick(value, aliases);
    if (raw === undefined) return null;
    const parsed = parseTokenScalarBigInt(raw);
    if (parsed === null) return null;
    sum += parsed;
  }
  return sum;
}

/**
 * Parse a token count (integer, numeric string, breakdown object, or BigInt)
 * into a non-negative BigInt. Returns null when the value cannot be trusted:
 * lossy Numbers beyond Number.MAX_SAFE_INTEGER are rejected as exact evidence
 * unless a breakdown object carries all five lossless scalar parts that
 * rebuild it. Reasoning output is intentionally not added: output already
 * includes it.
 */
function parseTokenBigInt(value) {
  if (typeof value === "bigint" || typeof value === "number" || typeof value === "string") {
    return parseTokenScalarBigInt(value);
  }
  if (!isObject(value)) return null;

  // A missing field is different from a field that is present but cannot be
  // parsed losslessly. Never skip an unsafe/invalid total or part and sign the
  // remaining values as if the breakdown were complete.
  for (const key of BREAKDOWN_TOTAL_KEYS) {
    if (hasOwn(value, key) && value[key] !== undefined && value[key] !== null) {
      const rawTotal = value[key];
      const parsedTotal = parseTokenScalarBigInt(rawTotal);
      if (parsedTotal !== null) return parsedTotal;
      // JSON.parse turns integers beyond MAX_SAFE_INTEGER into a lossy Number
      // (e.g. 9007199254740993 -> 9007199254740992). Rebuild from the five
      // standard parts only when this total is such an unsafe Number and every
      // part is present and losslessly parseable; otherwise reject strictly.
      if (isUnsafeLargeIntegerNumber(rawTotal)) {
        return sumCompleteBreakdownParts(value);
      }
      return null;
    }
  }

  return sumCompleteBreakdownParts(value);
}

const numberFormatters = new Map();

function formatTokenNumber(value, locale) {
  const resolved = resolveHarnessLocale(locale);
  let formatter = numberFormatters.get(resolved);
  if (!formatter) {
    try {
      formatter = new Intl.NumberFormat(resolved);
    } catch {
      formatter = new Intl.NumberFormat("en-US");
    }
    numberFormatters.set(resolved, formatter);
  }
  let numeric;
  if (typeof value === "bigint") {
    numeric = value;
  } else if (typeof value === "string") {
    const parsed = parseTokenString(value);
    if (parsed === null) return value === "" ? "\u2014" : value;
    numeric = parsed;
  } else if (typeof value === "number") {
    if (!Number.isFinite(value)) return "\u2014";
    if (!Number.isSafeInteger(value) || value < 0) return "\u2014";
    numeric = BigInt(value);
  } else {
    return "\u2014";
  }
  try {
    return formatter.format(numeric);
  } catch {
    return String(numeric);
  }
}

function formatSharePercent(percent) {
  if (!Number.isFinite(percent) || percent <= 0) return "0%";
  if (percent < 0.1) return "<0.1%";
  if (percent >= 99.95) return "100%";
  return percent.toFixed(1) + "%";
}

function formatCompactPercent(percent) {
  if (!Number.isFinite(percent) || percent <= 0) return "0%";
  if (percent < 0.1) return "<0.1%";
  if (percent >= 99.95) return "100%";
  const rounded = Math.round(percent * 10) / 10;
  return (Number.isInteger(rounded) ? String(rounded) : rounded.toFixed(1)) + "%";
}

function percentOf(partBig, totalBig) {
  if (totalBig <= 0n || partBig <= 0n) return 0;
  // Four decimal places of a percentage is far below any display precision
  // while staying pure integer arithmetic.
  return Number((partBig * 1_000_000n) / totalBig) / 10_000;
}

// ---------------------------------------------------------------------------
// Harness identity, names, and colours
// ---------------------------------------------------------------------------

export const HARNESS_COLOR_VARS = Object.freeze({
  t3: "--harness-t3",
  codex: "--harness-codex",
  claude: "--harness-claude",
  opencode: "--harness-opencode",
  cursor: "--harness-cursor",
  cline: "--harness-cline",
  gemini: "--harness-gemini",
  aider: "--harness-aider",
  otlp: "--harness-otlp",
});

const HARNESS_COLOR_FAMILIES = Object.freeze({
  t3_code: "t3",
  codex_cli: "codex",
  codex_desktop: "codex",
  codex_ide: "codex",
  claude_code: "claude",
  claude_desktop: "claude",
  opencode: "opencode",
  cursor: "cursor",
  zed: "cursor",
  cline: "cline",
  roo_code: "cline",
  goose: "cline",
  gemini_cli: "gemini",
  antigravity: "gemini",
  aider: "aider",
  continue_dev: "opencode",
  windsurf: "opencode",
  copilot_cli: "otlp",
});

/** Resolve a harness id to one of the nine semantic `--harness-*` variables. */
export function harnessColorVar(harnessId) {
  const key = normalizeKey(harnessId);
  if (key.startsWith("otlp")) return HARNESS_COLOR_VARS.otlp;
  if (HARNESS_COLOR_FAMILIES[key]) return HARNESS_COLOR_VARS[HARNESS_COLOR_FAMILIES[key]];
  if (key.startsWith("codex")) return HARNESS_COLOR_VARS.codex;
  if (key.startsWith("claude")) return HARNESS_COLOR_VARS.claude;
  if (key.startsWith("gemini")) return HARNESS_COLOR_VARS.gemini;
  if (key.startsWith("cursor")) return HARNESS_COLOR_VARS.cursor;
  if (key.startsWith("cline") || key.startsWith("roo")) return HARNESS_COLOR_VARS.cline;
  if (key.startsWith("aider")) return HARNESS_COLOR_VARS.aider;
  if (key.startsWith("opencode")) return HARNESS_COLOR_VARS.opencode;
  if (key.startsWith("t3")) return HARNESS_COLOR_VARS.t3;
  return HARNESS_COLOR_VARS.otlp;
}

const HARNESS_DISPLAY_NAMES = Object.freeze({
  t3_code: "T3 Code",
  codex_cli: "Codex CLI",
  codex_desktop: "Codex Desktop",
  codex_ide: "Codex IDE",
  claude_code: "Claude Code",
  claude_desktop: "Claude Desktop",
  antigravity: "Antigravity",
  opencode: "OpenCode",
  gemini_cli: "Gemini CLI",
  cursor: "Cursor",
  cline: "Cline",
  roo_code: "Roo Code",
  aider: "Aider",
  continue_dev: "Continue",
  goose: "Goose",
  windsurf: "Windsurf",
  copilot_cli: "Copilot CLI",
  zed: "Zed",
  unknown: "Unknown Harness",
});

function prettyHarnessId(harnessId) {
  const raw = String(harnessId ?? "").trim();
  const key = normalizeKey(raw);
  if (!key) return "Unknown Harness";
  if (key.startsWith("otlp:")) {
    const suffix = raw.slice(raw.indexOf(":") + 1).trim() || key.slice(5);
    return `OTLP (${suffix})`;
  }
  if (HARNESS_DISPLAY_NAMES[key]) return HARNESS_DISPLAY_NAMES[key];
  return raw;
}

function displayNameField(object) {
  const value = pick(object, ["displayName", "display_name", "name", "label"]);
  return typeof value === "string" && value.trim() ? value.trim() : "";
}

function harnessDisplayName(row, harnessId) {
  const fromRow = displayNameField(row);
  return fromRow || prettyHarnessId(harnessId);
}

// ---------------------------------------------------------------------------
// Payload field extraction
// ---------------------------------------------------------------------------

const EXACT_KEYS = [
  "exactTokens", "exact_tokens", "exact", "exactTotalTokens", "exact_total_tokens",
  "exactTotal", "totalExactTokens", "total_exact_tokens",
];
const TODAY_KEYS = [
  "todayExactTokens", "today_exact_tokens", "todayExact", "today_exact",
  "exactToday", "exact_today", "todayTokens", "today_tokens",
];
const WEEK_KEYS = [
  "last7dExactTokens", "last_7d_exact_tokens", "last7dExact", "last7d",
  "last7DaysExactTokens", "last7_days_exact_tokens", "last7Days",
  "sevenDayExactTokens", "seven_day_exact_tokens", "sevenDaysExactTokens",
  "weekExactTokens", "week_exact_tokens", "weekExact",
];
const ESTIMATED_KEYS = [
  "estimatedTokens", "estimated_tokens", "estimatedTotalTokens", "estimated_total_tokens",
  "estimated", "estimate",
];
const LOOSE_TOKEN_KEYS = ["totalTokens", "total_tokens", "total", "tokens"];
const GLOBAL_EXACT_KEYS = [
  "globalExactTokens", "global_exact_tokens", "globalExact", "totalExactTokens", "total_exact_tokens",
];
const GLOBAL_ESTIMATED_KEYS = [
  "globalEstimatedTokens", "global_estimated_tokens", "globalEstimated",
];

const ROW_LIST_KEYS = ["byHarness", "by_harness", "harnesses", "rows", "breakdown", "items"];
const SOURCE_LIST_KEYS = ["sources", "harnesses", "items", "statuses", "rows", "data"];

function harnessIdOf(object) {
  if (!isObject(object)) return "";
  const value = pick(object, ["harnessId", "harness_id", "id", "key", "harness"]);
  return typeof value === "string" || typeof value === "number" ? String(value).trim() : "";
}

function unwrapOverviewPayload(payload) {
  if (!isPlainRecord(payload)) return payload;
  const direct = ROW_LIST_KEYS.some(key => Array.isArray(payload[key]))
    || [...GLOBAL_EXACT_KEYS, ...TODAY_KEYS, ...WEEK_KEYS].some(key => payload[key] !== undefined);
  if (direct) return payload;
  if (isPlainRecord(payload.overview)) return payload.overview;
  if (isPlainRecord(payload.harnessSummary)) return unwrapOverviewPayload(payload.harnessSummary);
  return payload;
}

function findExplicitRowArray(payload, depth = 0) {
  if (depth > 4 || payload === null || payload === undefined) return null;
  if (Array.isArray(payload)) return payload.filter(isPlainRecord);
  if (!isPlainRecord(payload)) return null;
  for (const key of ROW_LIST_KEYS) {
    if (Array.isArray(payload[key])) return payload[key].filter(isPlainRecord);
  }
  if (isPlainRecord(payload.overview)) {
    const inner = findExplicitRowArray(payload.overview, depth + 1);
    if (inner !== null) return inner;
  }
  if (isPlainRecord(payload.harnessSummary)) {
    const inner = findExplicitRowArray(payload.harnessSummary, depth + 1);
    if (inner !== null) return inner;
  }
  return null;
}

function extractRowArray(payload, depth = 0) {
  return findExplicitRowArray(payload, depth) ?? [];
}

function extractSourceEntries(payload) {
  if (Array.isArray(payload)) return payload.filter(isPlainRecord);
  if (!isPlainRecord(payload)) return [];
  for (const key of SOURCE_LIST_KEYS) {
    const value = payload[key];
    if (Array.isArray(value)) return value.filter(isPlainRecord);
    if (isPlainRecord(value)) {
      for (const nestedKey of SOURCE_LIST_KEYS) {
        if (Array.isArray(value[nestedKey])) return value[nestedKey].filter(isPlainRecord);
      }
    }
  }
  return [];
}

function extractSourceEntriesDeep(payload, depth = 0) {
  if (depth > 5 || payload === null || payload === undefined) return [];
  const direct = extractSourceEntries(payload);
  if (direct.length > 0) return direct;
  if (!isPlainRecord(payload)) return [];
  for (const wrapperKey of ["overview", "harnessSummary"]) {
    if (!isPlainRecord(payload[wrapperKey])) continue;
    const nested = extractSourceEntriesDeep(payload[wrapperKey], depth + 1);
    if (nested.length > 0) return nested;
  }
  return [];
}

function extractGlobalBig(payload, keys) {
  if (!isPlainRecord(payload)) return null;
  for (const key of keys) {
    if (hasOwn(payload, key) && payload[key] !== undefined && payload[key] !== null) {
      return parseTokenBigInt(payload[key]);
    }
  }
  return null;
}

function extractGlobalRaw(payload, keys) {
  if (!isPlainRecord(payload)) return undefined;
  for (const key of keys) {
    if (hasOwn(payload, key) && payload[key] !== undefined && payload[key] !== null) return payload[key];
  }
  return undefined;
}

/**
 * Exact usage of one row. Explicit exact fields always win. The generic
 * `totalTokens` fallback is only a compatibility path for non-T4 rows; a T4
 * estimate row must never turn its undifferentiated total into exact usage.
 */
function exactValueFromRow(row, fallbackTier = null) {
  const explicit = pick(row, EXACT_KEYS);
  if (explicit !== undefined) return explicit;
  const tier = tierFrom(row) ?? fallbackTier ?? defaultTierForHarness(harnessIdOf(row));
  if (tier === 40) return undefined;
  if (pick(row, ESTIMATED_KEYS) !== undefined) return undefined;
  const loose = pick(row, LOOSE_TOKEN_KEYS);
  if (loose === undefined) return undefined;
  // An unsafe Number (or nested object) loose total cannot be read on its own;
  // keep the whole breakdown object so parseTokenBigInt() can rebuild the
  // exact count from its five lossless parts when they are complete.
  if (isUnsafeLargeIntegerNumber(loose) || isObject(loose)) return row;
  return loose;
}

function overviewRangeText(root) {
  if (!isPlainRecord(root)) return "";
  return String(firstDefined(root.range, root.rangeKey, root.period) ?? "").trim().toLowerCase();
}

function isExplicitTodayRange(root) {
  const text = overviewRangeText(root);
  if (!text) return false;
  if (text === "today" || text === "今日" || text === "1d" || text === "current_day" || text === "currentday") return true;
  return /(^|[^a-z])today([^a-z]|$)/.test(text);
}

function isRange7dText(text) {
  return /(^|[^0-9])7\s*d|7[-_ ]?day|last7|last_7|week|seven|近\s*7\s*天/.test(String(text ?? ""));
}

// ---------------------------------------------------------------------------
// 1. Dimension toggle visibility
// ---------------------------------------------------------------------------

const NOT_INSTALLED_STATES = new Set(["not_installed", "disabled"]);

function normalizeInstallState(value) {
  if (typeof value === "number") {
    switch (value) {
      case 0: return "not_installed";
      case 1: return "installed_idle";
      case 2: return "active";
      case 3: return "unavailable";
      case 4: return "disabled";
      default: return "unknown";
    }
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
      return "unknown";
  }
}

function installStateOf(object) {
  return normalizeInstallState(firstDefined(
    pick(object, ["installState", "install_state", "installStatus", "install_status", "state", "status"]),
  ));
}

function isExplicitlyNotInstalled(object) {
  if (!isPlainRecord(object)) return false;
  if (object.installed === false || object.isInstalled === false || object.is_installed === false || object.present === false) {
    return true;
  }
  return NOT_INSTALLED_STATES.has(installStateOf(object));
}

const COUNTED_USAGE_KEYS = [
  ...TODAY_KEYS,
  ...EXACT_KEYS,
  ...ESTIMATED_KEYS,
  ...WEEK_KEYS,
  "partialTokens", "partial_tokens", "totalTokens", "total_tokens", "total", "tokens",
];

function entryHasUsage(object) {
  if (object.hasUsage === false || object.has_usage === false) return false;
  if (object.hasUsage === true || object.has_usage === true) return true;
  for (const key of COUNTED_USAGE_KEYS) {
    if (!hasOwn(object, key)) continue;
    const parsed = parseTokenBigInt(object[key]);
    if (parsed !== null && parsed > 0n) return true;
  }
  for (const key of ["eventCount", "event_count", "sessionCount", "session_count"]) {
    const value = Number(object[key]);
    if (Number.isFinite(value) && value > 0) return true;
  }
  return false;
}

function entriesFromSummary(harnessSummary) {
  if (Array.isArray(harnessSummary)) {
    return harnessSummary.map((entry, index) => ({
      entry, index, key: isPlainRecord(entry) ? (normalizeKey(harnessIdOf(entry)) || `__anon_${index}`) : `__anon_${index}`,
    }));
  }
  if (!isPlainRecord(harnessSummary)) return [];
  for (const key of ["byHarness", "by_harness", "harnesses", "sources", "items", "rows", "list"]) {
    const value = harnessSummary[key];
    if (Array.isArray(value)) {
      return value.map((entry, index) => ({
        entry, index, key: isPlainRecord(entry) ? (normalizeKey(harnessIdOf(entry)) || `__anon_${index}`) : `__anon_${index}`,
      }));
    }
    if (isPlainRecord(value)) {
      return Object.entries(value).map(([id, entry], index) => {
        if (isPlainRecord(entry)) {
          return { entry, index, key: normalizeKey(harnessIdOf(entry) || id) };
        }
        return { entry: { harnessId: id, totalTokens: entry }, index, key: normalizeKey(id) };
      });
    }
  }
  return null;
}

const ACTIVE_COUNT_KEYS = [
  "activeHarnessCount", "active_harness_count", "activeCount", "active_count",
  "harnessesWithUsage", "withUsageCount", "count",
];

function readExplicitActiveCount(harnessSummary) {
  if (!isPlainRecord(harnessSummary)) return null;
  for (const key of ACTIVE_COUNT_KEYS) {
    if (!hasOwn(harnessSummary, key)) continue;
    const value = harnessSummary[key];
    if (value === undefined || value === null) continue;
    const numeric = Number(value);
    if (Number.isFinite(numeric)) return Math.max(0, Math.floor(numeric));
  }
  return null;
}

function unwrapToggleSummary(summary) {
  if (!isPlainRecord(summary)) return summary;
  const hasDirectList = ["byHarness", "by_harness", "harnesses", "items", "rows", "list"]
    .some(key => Array.isArray(summary[key]) || isPlainRecord(summary[key]));
  const hasDirectSnapshot = SNAPSHOT_FIELD_KEYS
    .some(key => hasOwn(summary, key) && summary[key] !== undefined && summary[key] !== null);
  if (hasDirectList || hasDirectSnapshot || readExplicitActiveCount(summary) !== null) {
    return summary;
  }
  if (isPlainRecord(summary.overview)) return unwrapToggleSummary(summary.overview);
  if (isPlainRecord(summary.harnessSummary)) return unwrapToggleSummary(summary.harnessSummary);
  return summary;
}

function collectUsageKeysFromContainer(container, target, { includeHidden = false } = {}) {
  if (container === null || container === undefined) return;
  if (Array.isArray(container)) {
    for (let i = 0; i < container.length; i++) {
      const entry = container[i];
      if (!isPlainRecord(entry)) {
        const parsed = parseTokenBigInt(entry);
        if (parsed !== null && parsed > 0n) target.add(`__anon_${i}`);
        continue;
      }
      if (entry.hidden === true) continue;
      if (!includeHidden && (isExplicitlyNotInstalled(entry) || installStateOf(entry) === "disabled")) continue;
      const key = normalizeKey(harnessIdOf(entry)) || `__anon_${i}`;
      if (entryHasUsage(entry)) target.add(key);
    }
    return;
  }
  if (!isPlainRecord(container)) return;

  const explicitRows = findExplicitRowArray(container);
  if (explicitRows !== null) {
    collectUsageKeysFromContainer(explicitRows, target, { includeHidden });
    return;
  }
  for (const key of ROW_LIST_KEYS) {
    if (isPlainRecord(container[key])) {
      collectUsageKeysFromContainer(container[key], target, { includeHidden });
      return;
    }
  }

  for (const [rawKey, value] of Object.entries(container)) {
    if (SNAPSHOT_META_KEYS.has(rawKey.toLowerCase())) continue;
    const key = normalizeKey(rawKey);
    if (!key) continue;
    if (isPlainRecord(value)) {
      if (value.hidden === true) continue;
      if (!includeHidden && (isExplicitlyNotInstalled(value) || installStateOf(value) === "disabled")) continue;
      const idKey = normalizeKey(harnessIdOf(value)) || key;
      if (entryHasUsage(value)) target.add(idKey);
    } else {
      const parsed = parseTokenBigInt(value);
      if (parsed !== null && parsed > 0n) target.add(key);
    }
  }
}

function collectEligibilityUsageKeys(summary, target, { includeHidden = false } = {}) {
  if (summary === null || summary === undefined) return;
  const primaryEntries = entriesFromSummary(summary);
  if (primaryEntries !== null) {
    for (const { entry, key } of primaryEntries) {
      if (!isPlainRecord(entry)) {
        const parsed = parseTokenBigInt(entry);
        if (parsed !== null && parsed > 0n) target.add(key);
        continue;
      }
      if (entry.hidden === true) continue;
      if (!includeHidden && (isExplicitlyNotInstalled(entry) || installStateOf(entry) === "disabled")) continue;
      if (entryHasUsage(entry)) target.add(key);
    }
  }
  if (!isPlainRecord(summary)) return;

  const todaySource = hasOwn(summary, "today") && summary.today !== undefined && summary.today !== null
    ? summary.today
    : hasOwn(summary, "todayByHarness") && summary.todayByHarness !== undefined && summary.todayByHarness !== null
      ? summary.todayByHarness
      : hasOwn(summary, "today_by_harness") && summary.today_by_harness !== undefined && summary.today_by_harness !== null
        ? summary.today_by_harness
        : null;
  if (todaySource !== null) {
    collectUsageKeysFromContainer(todaySource, target, { includeHidden });
  }

  const weekSource = firstDefined(
    summary.last7d, summary.last7Days, summary.last7DaysExact, summary.sevenDays, summary.week,
    summary.last7dByHarness, summary.last7DaysByHarness, summary.weekByHarness,
  );
  if (weekSource !== undefined && weekSource !== null) {
    collectUsageKeysFromContainer(weekSource, target, { includeHidden });
  }
}

// ---------------------------------------------------------------------------
// Unified installed-harness filtering
// ---------------------------------------------------------------------------
// Every consumer (toggle, compact strip, share bars, panel table) normalizes
// its input through the same pipeline: a harness is hidden when any usage row
// is explicitly not installed, or when the source registry marks it
// not_installed without an installed source slot for the same harness. A
// merged payload `{ ...overview, sources: sources.sources }` therefore behaves
// identically to passing the two payloads separately.

const SNAPSHOT_FIELD_KEYS = [
  "today", "todayByHarness", "today_by_harness",
  "last7d", "last7dByHarness", "last7dExact", "last7Days", "last7DaysByHarness",
  "last7DaysExact", "last7_days", "last_7d_exact_tokens", "last_7_days_exact_tokens",
  "sevenDays", "sevenDaysExactTokens", "week", "weekByHarness", "week_by_harness",
];

function recordRowInstallEvidence(record, fallbackId, installedKeys, notInstalledKeys) {
  if (!isPlainRecord(record)) return;
  const id = harnessIdOf(record) || (fallbackId === undefined || fallbackId === null ? "" : String(fallbackId).trim());
  if (!id) return;
  const rawState = pick(record, ["installState", "install_state", "installStatus", "install_status"]);
  const state = rawState === undefined ? "unknown" : normalizeInstallState(rawState);
  const explicitInstalled = record.installed === true
    || record.isInstalled === true
    || record.is_installed === true
    || record.present === true;
  if (isExplicitlyNotInstalled(record)) {
    notInstalledKeys.add(normalizeKey(id));
  } else if (state !== "unknown" || explicitInstalled) {
    installedKeys.add(normalizeKey(id));
  }
}

// Collect explicit install-state evidence from usage rows and snapshot rows
// anywhere in the payload (including nested overview/harnessSummary wrappers).
// Source registry entries are handled separately so their existing semantics do
// not change; this pass only turns explicit row/snapshot markers into key-level
// sync evidence.
function collectRowInstallEvidence(node, installedKeys, notInstalledKeys, depth = 0, fallbackId = "") {
  if (depth > 8 || node === null || node === undefined) return;
  if (Array.isArray(node)) {
    for (const item of node) {
      collectRowInstallEvidence(item, installedKeys, notInstalledKeys, depth + 1);
    }
    return;
  }
  if (!isPlainRecord(node)) return;
  recordRowInstallEvidence(node, fallbackId, installedKeys, notInstalledKeys);
  for (const [key, value] of Object.entries(node)) {
    if (key === "sources" || key === "sourceRegistry") continue;
    if (isPlainRecord(value)) {
      collectRowInstallEvidence(value, installedKeys, notInstalledKeys, depth + 1, key);
    } else if (Array.isArray(value)) {
      collectRowInstallEvidence(value, installedKeys, notInstalledKeys, depth + 1);
    }
  }
}

function buildInstallFilter(payload, sourcesPayload) {
  const sourceEntries = sourcesPayload !== undefined && sourcesPayload !== null
    ? extractSourceEntriesDeep(sourcesPayload)
    : extractSourceEntriesDeep(payload);
  const installedKeys = new Set();
  const notInstalledKeys = new Set();
  for (const entry of sourceEntries) {
    const id = harnessIdOf(entry);
    if (!id) continue;
    const key = normalizeKey(id);
    if (isExplicitlyNotInstalled(entry)) notInstalledKeys.add(key);
    else installedKeys.add(key);
  }
  collectRowInstallEvidence(payload, installedKeys, notInstalledKeys);
  const isHiddenKey = key => {
    const normalized = normalizeKey(key);
    return Boolean(normalized) && notInstalledKeys.has(normalized) && !installedKeys.has(normalized);
  };
  const isHiddenRow = row => {
    if (!isPlainRecord(row)) return false;
    if (isExplicitlyNotInstalled(row)) return true;
    const id = harnessIdOf(row);
    return id ? isHiddenKey(id) : false;
  };
  return { isHiddenKey, isHiddenRow };
}

function filterRowArray(rows, filter) {
  let changed = false;
  const next = [];
  for (const row of rows) {
    if (isPlainRecord(row) && filter.isHiddenRow(row)) {
      changed = true;
      continue;
    }
    next.push(row);
  }
  return changed ? next : rows;
}

function filterSnapshotMap(map, filter) {
  let changed = false;
  const next = {};
  for (const [key, value] of Object.entries(map)) {
    if (SNAPSHOT_META_KEYS.has(key.toLowerCase())) {
      next[key] = value;
      continue;
    }
    if (filter.isHiddenKey(key) || (isPlainRecord(value) && filter.isHiddenRow(value))) {
      changed = true;
      continue;
    }
    next[key] = value;
  }
  return changed ? next : map;
}

function filterUsageContainer(value, filter) {
  if (Array.isArray(value)) return filterRowArray(value, filter);
  if (!isPlainRecord(value)) return value;
  let next = value;
  let changed = false;
  const ensureCopy = () => {
    if (next === value) next = { ...value };
  };
  for (const key of ROW_LIST_KEYS) {
    if (!hasOwn(value, key)) continue;
    const field = value[key];
    let filtered = field;
    if (Array.isArray(field)) filtered = filterRowArray(field, filter);
    else if (isPlainRecord(field)) filtered = filterSnapshotMap(field, filter);
    if (filtered !== field) {
      ensureCopy();
      next[key] = filtered;
      changed = true;
    }
  }
  const hasRowContainer = ROW_LIST_KEYS.some(key => hasOwn(value, key)
    && (Array.isArray(value[key]) || isPlainRecord(value[key])));
  if (!hasRowContainer) {
    const filteredMap = filterSnapshotMap(value, filter);
    if (filteredMap !== value) {
      next = filteredMap;
      changed = true;
    }
  }
  return changed ? next : value;
}

function filterUsageRecord(record, filter) {
  let next = record;
  const ensureCopy = () => {
    if (next === record) next = { ...record };
  };
  for (const key of ROW_LIST_KEYS) {
    if (!hasOwn(record, key)) continue;
    const field = record[key];
    let filtered = field;
    if (Array.isArray(field)) filtered = filterRowArray(field, filter);
    else if (isPlainRecord(field)) filtered = filterSnapshotMap(field, filter);
    if (filtered !== field) {
      ensureCopy();
      next[key] = filtered;
    }
  }
  for (const key of SNAPSHOT_FIELD_KEYS) {
    if (!hasOwn(record, key)) continue;
    const field = record[key];
    const filtered = filterUsageContainer(field, filter);
    if (filtered !== field) {
      ensureCopy();
      next[key] = filtered;
    }
  }
  return next;
}

function normalizeOverviewNode(node, filter, depth = 0) {
  if (depth > 5 || node === null || node === undefined) return node;
  if (Array.isArray(node)) return filterRowArray(node, filter);
  if (!isPlainRecord(node)) return node;
  let next = filterUsageRecord(node, filter);
  for (const wrapperKey of ["overview", "harnessSummary"]) {
    if (!isPlainRecord(node[wrapperKey])) continue;
    const inner = normalizeOverviewNode(node[wrapperKey], filter, depth + 1);
    if (inner !== node[wrapperKey]) {
      if (next === node) next = { ...node };
      next[wrapperKey] = inner;
    }
  }
  return next;
}

function normalizeOverviewForInstalled(payload, sourcesPayload) {
  if (payload === null || payload === undefined) return payload;
  const filter = buildInstallFilter(payload, sourcesPayload);
  return normalizeOverviewNode(payload, filter);
}

/**
 * §5.1 / §7.2: show the 按供应商 | 按工具 toggle only when at least two
 * distinct harnesses are active and have historical/today/7d usage. Shared
 * eligibility rule between standalone panel callers and harnesses-controller.js:
 * respects authoritative all-history `activeHarnessCount`, includes valid
 * `today` / `last7d` harnesses even when the selected range's `byHarness` is
 * empty (e.g. `yesterday`), preserves valid WSL slots when Windows is disabled
 * or absent, and excludes pure disabled/not_installed harnesses and probe-only
 * timestamps without observed usage.
 */
export function shouldShowHarnessDimensionToggle(harnessSummary, sourcesOrOptions) {
  let explicitSources;
  let bootstrapSummary = null;
  if (Array.isArray(sourcesOrOptions)) {
    explicitSources = sourcesOrOptions;
  } else if (isPlainRecord(sourcesOrOptions)) {
    if (isPlainRecord(sourcesOrOptions.bootstrapSummary)) {
      bootstrapSummary = sourcesOrOptions.bootstrapSummary;
    }
    if (hasOwn(sourcesOrOptions, "sourcesPayload")) {
      explicitSources = sourcesOrOptions.sourcesPayload;
    } else if (hasOwn(sourcesOrOptions, "sources")) {
      explicitSources = sourcesOrOptions.sources;
    } else if (!hasOwn(sourcesOrOptions, "bootstrapSummary")) {
      explicitSources = sourcesOrOptions;
    }
  }

  if ((harnessSummary === null || harnessSummary === undefined)
      && (explicitSources === null || explicitSources === undefined)
      && bootstrapSummary === null) {
    return false;
  }

  const filter = buildInstallFilter(harnessSummary, explicitSources);
  const rawRoot = unwrapToggleSummary(harnessSummary);
  const normalized = normalizeOverviewForInstalled(harnessSummary, explicitSources);
  const root = unwrapToggleSummary(normalized);

  const rawUsageKeys = new Set();
  const visibleUsageKeys = new Set();
  collectEligibilityUsageKeys(rawRoot, rawUsageKeys, { includeHidden: true });
  collectEligibilityUsageKeys(root, visibleUsageKeys, { includeHidden: false });

  if (explicitSources !== undefined && explicitSources !== null) {
    for (const entry of extractSourceEntriesDeep(explicitSources)) {
      if (entry.hidden === true || filter.isHiddenRow(entry)) continue;
      const key = normalizeKey(harnessIdOf(entry));
      if (!key || filter.isHiddenKey(key)) continue;
      if (entryHasUsage(entry)) visibleUsageKeys.add(key);
    }
  }

  const explicitActiveCount = readExplicitActiveCount(root);
  const isFullHistory = isPlainRecord(root) && overviewRangeText(root) === "all";

  if (explicitActiveCount !== null) {
    if (explicitActiveCount < 2) {
      return false;
    }
    if (visibleUsageKeys.size >= 2) {
      return true;
    }
    let newlyHiddenOverlap = 0;
    for (const key of rawUsageKeys) {
      if (filter.isHiddenKey(key)) newlyHiddenOverlap++;
    }
    return explicitActiveCount - newlyHiddenOverlap >= 2;
  }

  if (visibleUsageKeys.size >= 2) {
    return true;
  }

  if (bootstrapSummary !== null && !isFullHistory) {
    return shouldShowHarnessDimensionToggle(bootstrapSummary, { sources: explicitSources });
  }

  return false;
}

// ---------------------------------------------------------------------------
// 2. By Harness share bars
// ---------------------------------------------------------------------------

function resolveOverviewRoot(overviewPayload) {
  if (Array.isArray(overviewPayload)) return overviewPayload;
  if (!isPlainRecord(overviewPayload)) return overviewPayload;
  const direct = ROW_LIST_KEYS.some(key => Array.isArray(overviewPayload[key]))
    || [...GLOBAL_EXACT_KEYS, ...TODAY_KEYS, ...WEEK_KEYS].some(key => overviewPayload[key] !== undefined);
  if (direct) return overviewPayload;
  if (isPlainRecord(overviewPayload.overview)) return resolveOverviewRoot(overviewPayload.overview);
  if (isPlainRecord(overviewPayload.harnessSummary)) return resolveOverviewRoot(overviewPayload.harnessSummary);
  return overviewPayload;
}

const DEFAULT_MAX_NAMED_BARS = 5;
const MAX_NAMED_BARS = 10;

function resolveMaxNamed(value) {
  if (!Number.isInteger(value) || value <= 0) return DEFAULT_MAX_NAMED_BARS;
  return Math.min(value, MAX_NAMED_BARS);
}

/**
 * Project the exact usage distribution for the 按工具 share bar.
 * Multi-instance rows are aggregated by normalized harnessId before ranking.
 * Sorts descending, keeps at most `maxNamed` (default 5, capped at 10) named
 * harnesses and folds the rest into one localized "other" bucket. All exact
 * counts stay lossless decimal strings; only percentages are converted to
 * floating point. `isExactConserved` is a strict BigInt check of
 * Σ(ByHarness.exactTokens) === globalExactTokens plus the server flag.
 */
export function projectHarnessShareBars(overviewPayload, options = {}) {
  const opts = isPlainRecord(options) ? options : {};
  const locale = resolveHarnessLocale(opts.locale);
  const maxNamed = resolveMaxNamed(opts.maxNamed);
  const normalized = normalizeOverviewForInstalled(
    overviewPayload,
    firstDefined(opts.sources, opts.sourcesPayload),
  );
  const root = resolveOverviewRoot(normalized);
  const rows = extractRowArray(root);

  const aggregated = new Map();
  let sumAllBig = 0n;
  let hasInvalidExact = false;
  let hasCorruptBreakdown = false;
  for (const row of rows) {
    if (isExplicitlyNotInstalled(row)) continue;
    const rawId = harnessIdOf(row) || "unknown";
    const key = normalizeKey(rawId) || "unknown";
    const rawExact = pick(row, EXACT_KEYS);
    let exactBig = rawExact === undefined ? 0n : parseTokenBigInt(rawExact);
    if (exactBig === null) {
      // The field was provided but cannot be parsed losslessly; keep it out
      // of the sum, and carry the invalid flag into conservation below.
      hasInvalidExact = true;
      // A malformed breakdown object is incomplete evidence, not a numeric
      // disagreement; it must never be compared against the global as 0.
      if (isObject(rawExact)) hasCorruptBreakdown = true;
      exactBig = 0n;
    }
    sumAllBig += exactBig;

    const explicitName = displayNameField(row);
    const existing = aggregated.get(key);
    if (existing) {
      existing.exactBig += exactBig;
      if (!existing.explicitName && explicitName) {
        existing.name = explicitName;
        existing.explicitName = true;
      }
    } else {
      aggregated.set(key, {
        harnessId: rawId,
        name: explicitName || prettyHarnessId(rawId),
        explicitName: Boolean(explicitName),
        exactBig,
      });
    }
  }

  const globalRaw = extractGlobalRaw(root, GLOBAL_EXACT_KEYS);
  let globalBig = null;
  if (globalRaw !== undefined) globalBig = parseTokenBigInt(globalRaw);
  const globalExplicit = globalBig !== null;
  const serverFlag = isPlainRecord(root)
    ? pick(root, ["isExactConserved", "is_exact_conserved"])
    : undefined;
  const serverVetoed = serverFlag === false;
  let conservationState;
  if (!globalExplicit) conservationState = "unavailable";
  else if (hasCorruptBreakdown) conservationState = "unavailable";
  else if (sumAllBig !== globalBig) conservationState = "mismatch";
  else if (hasInvalidExact) conservationState = "unavailable";
  else if (serverVetoed) conservationState = "vetoed";
  else conservationState = "verified";
  const isExactConserved = conservationState === "verified";
  const totalBig = globalExplicit ? globalBig : sumAllBig;

  const makeBar = entry => {
    const percent = percentOf(entry.exactBig, totalBig);
    const colorVar = harnessColorVar(entry.harnessId);
    return {
      harnessId: entry.harnessId,
      key: entry.harnessId,
      name: entry.name,
      label: entry.name,
      exactTokens: bigToExactString(entry.exactBig),
      share: percent / 100,
      percent,
      shareText: formatSharePercent(percent),
      colorVar,
      cssColor: `var(${colorVar})`,
      isOther: false,
    };
  };

  const positive = [...aggregated.values()]
    .filter(entry => entry.exactBig > 0n)
    .sort((a, b) => {
      if (a.exactBig !== b.exactBig) return a.exactBig > b.exactBig ? -1 : 1;
      return compareStrings(normalizeKey(a.harnessId), normalizeKey(b.harnessId));
    });

  const namedEntries = positive.slice(0, maxNamed);
  const restEntries = positive.slice(maxNamed);
  const namedBars = namedEntries.map(makeBar);
  const namedBig = namedEntries.reduce((sum, entry) => sum + entry.exactBig, 0n);
  const otherBig = restEntries.reduce((sum, entry) => sum + entry.exactBig, 0n);

  let otherBucket = null;
  if (restEntries.length > 0) {
    const label = tHarness("harness.other_bucket", { count: restEntries.length }, locale);
    const percent = percentOf(otherBig, totalBig);
    otherBucket = {
      harnessId: "__other__",
      key: "__other__",
      name: label,
      label,
      exactTokens: bigToExactString(otherBig),
      count: restEntries.length,
      share: percent / 100,
      percent,
      shareText: formatSharePercent(percent),
      colorVar: "--muted",
      cssColor: "var(--muted)",
      isOther: true,
      members: restEntries.map(entry => ({
        harnessId: entry.harnessId,
        name: entry.name,
        exactTokens: bigToExactString(entry.exactBig),
        colorVar: harnessColorVar(entry.harnessId),
      })),
    };
  }

  return {
    locale,
    maxNamed,
    bars: otherBucket ? [...namedBars, otherBucket] : namedBars,
    namedBars,
    otherBucket,
    namedCount: namedBars.length,
    hiddenCount: restEntries.length,
    namedExact: bigToExactString(namedBig),
    otherExact: bigToExactString(otherBig),
    sumExact: bigToExactString(sumAllBig),
    visibleExact: bigToExactString(sumAllBig),
    globalExact: globalExplicit ? bigToExactString(globalBig) : null,
    totalExact: bigToExactString(totalBig),
    isExactConserved,
    conservationState,
  };
}

// ---------------------------------------------------------------------------
// 3. Compact strip (NativeCompactWindow one-liner)
// ---------------------------------------------------------------------------

const SNAPSHOT_META_KEYS = new Set([
  "generatedat", "generated_at", "fromutc", "from_utc", "toutc", "to_utc",
  "range", "rangekey", "range_key", "period", "tz",
  "isexactconserved", "is_exact_conserved",
  "globalexacttokens", "global_exact_tokens",
  "globalpartialtokens", "global_partial_tokens",
  "globalestimatedtokens", "global_estimated_tokens",
  "visibleexacttokens", "visible_exact_tokens",
  "globalexactcostusd", "global_exact_cost_usd",
  "globalestimatedcostusd", "global_estimated_cost_usd",
  "activeeventcount", "active_event_count",
  "activesessioncount", "active_session_count",
  "activeharnesscount", "active_harness_count",
  "bybillingprovider", "by_billing_provider", "byprovider", "by_provider",
  "totals", "totalexact", "total_exact",
]);

// Order-independent tier merge: a T4 (estimate-only) installed slot always
// wins so generic totals never become exact depending on source order; for
// other tiers the first installed slot wins as before.
function combineTier(current, incoming) {
  if (incoming === null) return current;
  if (current === null) return incoming;
  if (current === 40 || incoming === 40) return 40;
  return current;
}

function buildTierMap(...entryLists) {
  const map = new Map();
  entryLists.forEach((entries, listIndex) => {
    if (!Array.isArray(entries)) return;
    const fromInstalledSources = listIndex === 0;
    for (const entry of entries) {
      if (!isPlainRecord(entry)) continue;
      // Uninstalled source slots (e.g. a Windows probe for a harness only
      // installed under WSL) must never contribute or overwrite a tier.
      if (isExplicitlyNotInstalled(entry)) continue;
      const id = harnessIdOf(entry);
      if (!id) continue;
      const tier = tierFrom(entry);
      if (tier === null) continue;
      const key = normalizeKey(id);
      const previous = map.has(key) ? map.get(key) : null;
      map.set(key, {
        tier: combineTier(previous ? previous.tier : null, tier),
        // A dual-source harness with both an installed exact source (T1/T2/T3)
        // and T4 stays conservatively T4 for generic totals, but scalar
        // snapshot maps produced by the API from exact rows remain trustworthy.
        hasInstalledExact: (previous ? previous.hasInstalledExact : false)
          || (fromInstalledSources && tier !== 40),
      });
    }
  });
  return map;
}

function tierForSnapshot(tierByKey, ...ids) {
  if (!(tierByKey instanceof Map)) return null;
  for (const id of ids) {
    const key = normalizeKey(id);
    if (key && tierByKey.has(key)) return tierByKey.get(key).tier;
  }
  return null;
}

function hasInstalledExactTier(tierByKey, ...ids) {
  if (!(tierByKey instanceof Map)) return false;
  for (const id of ids) {
    const key = normalizeKey(id);
    if (key && tierByKey.has(key)) return tierByKey.get(key).hasInstalledExact;
  }
  return false;
}

function resolveSnapshotTier(row, key, tierByKey) {
  return tierFrom(row)
    ?? tierForSnapshot(tierByKey, harnessIdOf(row), key)
    ?? defaultTierForHarness(harnessIdOf(row) || key);
}

function snapshotRowRaw(row, tierByKey) {
  const explicitToday = pick(row, TODAY_KEYS);
  if (explicitToday !== undefined) return explicitToday;
  return exactValueFromRow(row, resolveSnapshotTier(row, harnessIdOf(row), tierByKey));
}

function snapshotMapValueRaw(value, key, tierByKey) {
  const resolvedTier = resolveSnapshotTier(value, key, tierByKey);
  const raw = pick(value, TODAY_KEYS) ?? exactValueFromRow(value, resolvedTier);
  if (raw !== undefined) return raw;
  // Breakdown objects without explicit total/exact keys are still readable by
  // parseTokenBigInt(), but estimate-only or T4 rows must never fall back to
  // an undifferentiated totalTokens value.
  if (resolvedTier === 40) return undefined;
  if (pick(value, ESTIMATED_KEYS) !== undefined) return undefined;
  return value;
}

function snapshotEntries(snapshot, tierByKey) {
  if (snapshot === null || snapshot === undefined) return [];
  const explicitRows = findExplicitRowArray(snapshot);
  if (explicitRows !== null) {
    return explicitRows.map(row => ({
      row,
      harnessId: harnessIdOf(row),
      raw: snapshotRowRaw(row, tierByKey),
    }));
  }
  if (!isPlainRecord(snapshot)) return [];
  for (const key of ROW_LIST_KEYS) {
    if (isPlainRecord(snapshot[key])) {
      return snapshotEntries(snapshot[key], tierByKey);
    }
  }

  // A plain map keyed by harness id: { t3_code: 620000, cursor: {...} }.
  const result = [];
  for (const [key, value] of Object.entries(snapshot)) {
    if (SNAPSHOT_META_KEYS.has(key.toLowerCase())) continue;
    if (typeof value === "number" || typeof value === "string" || typeof value === "bigint") {
      const resolvedTier = tierForSnapshot(tierByKey, key) ?? defaultTierForHarness(key);
      // A pure T4 harness never takes a scalar snapshot as exact usage. A
      // dual-source harness (installed exact source + installed T4) may: the
      // API's scalar maps sum exact rows only, while generic `{ totalTokens }`
      // objects below remain blocked by the T4 tier check.
      if (resolvedTier === 40 && !hasInstalledExactTier(tierByKey, key)) continue;
      result.push({ row: { harnessId: key }, harnessId: key, raw: value });
    } else if (isPlainRecord(value)) {
      const raw = snapshotMapValueRaw(value, key, tierByKey);
      result.push({
        row: value,
        harnessId: harnessIdOf(value) || key,
        raw,
      });
    }
  }
  return result;
}

function compactEntriesFromOverview(overviewPayload, tierByKey) {
  const root = resolveOverviewRoot(overviewPayload);
  if (root === null || root === undefined) return [];
  if (Array.isArray(root)) {
    return snapshotEntries(root, tierByKey);
  }
  if (!isPlainRecord(root)) return [];

  // An explicit today snapshot is authoritative even when it is empty: an
  // empty snapshot means "no today data", never a cue to fall back to history.
  if (hasOwn(root, "today") && root.today !== undefined && root.today !== null) {
    if (Array.isArray(root.today) || isPlainRecord(root.today)) {
      return snapshotEntries(root.today, tierByKey);
    }
  }
  if (hasOwn(root, "todayByHarness") && root.todayByHarness !== undefined && root.todayByHarness !== null) {
    return snapshotEntries(root.todayByHarness, tierByKey);
  }
  if (hasOwn(root, "today_by_harness") && root.today_by_harness !== undefined && root.today_by_harness !== null) {
    return snapshotEntries(root.today_by_harness, tierByKey);
  }

  const list = extractRowArray(root);
  if (list.length > 0) {
    const hasTodayField = list.some(row => pick(row, TODAY_KEYS) !== undefined);
    if (hasTodayField) {
      return list.map(row => ({
        row,
        harnessId: harnessIdOf(row),
        raw: pick(row, TODAY_KEYS),
      }));
    }
    if (!isExplicitTodayRange(root)) return [];
    return list.map(row => ({
      row,
      harnessId: harnessIdOf(row),
      raw: snapshotRowRaw(row, tierByKey),
    }));
  }

  if (isPlainRecord(root.byHarness)) {
    if (!isExplicitTodayRange(root)) return [];
    return snapshotEntries(root.byHarness, tierByKey);
  }
  return [];
}

/**
 * Single-line share summary for NativeCompactWindow. Returns null (render
 * nothing) unless at least two distinct harnesses have positive today usage.
 */
export function formatCompactHarnessStrip(overviewPayload, options = {}) {
  const opts = isPlainRecord(options) ? options : {};
  const locale = resolveHarnessLocale(opts.locale);
  const explicitSources = firstDefined(opts.sources, opts.sourcesPayload);
  const normalized = normalizeOverviewForInstalled(overviewPayload, explicitSources);
  const sourceEntries = explicitSources !== undefined && explicitSources !== null
    ? extractSourceEntriesDeep(explicitSources)
    : extractSourceEntriesDeep(normalized);
  const tierRoot = resolveOverviewRoot(normalized);
  const rootRows = Array.isArray(tierRoot)
    ? tierRoot.filter(isPlainRecord)
    : isPlainRecord(tierRoot) ? extractRowArray(tierRoot) : [];
  const tierByKey = buildTierMap(sourceEntries, rootRows);
  const entries = compactEntriesFromOverview(normalized, tierByKey);

  const byHarness = new Map();
  for (const item of entries) {
    const row = isPlainRecord(item.row) ? item.row : {};
    const rawId = String(item.harnessId || harnessIdOf(row) || "unknown").trim() || "unknown";
    const key = normalizeKey(rawId);
    if (isExplicitlyNotInstalled(row)) continue;
    const tokens = parseTokenBigInt(item.raw);
    if (tokens === null || tokens <= 0n) continue;
    const existing = byHarness.get(key);
    if (existing) {
      existing.tokens += tokens;
    } else {
      byHarness.set(key, {
        harnessId: rawId,
        name: harnessDisplayName(row, rawId),
        tokens,
      });
    }
  }

  if (byHarness.size < 2) return null;

  const positive = [...byHarness.values()].sort((a, b) => {
    if (a.tokens !== b.tokens) return a.tokens > b.tokens ? -1 : 1;
    return compareStrings(normalizeKey(a.harnessId), normalizeKey(b.harnessId));
  });
  const totalBig = positive.reduce((sum, item) => sum + item.tokens, 0n);

  const named = positive.slice(0, 5);
  const rest = positive.slice(5);
  const segments = named.map(item => `${singleLine(item.name)} ${formatCompactPercent(percentOf(item.tokens, totalBig))}`);
  if (rest.length > 0) {
    const otherBig = rest.reduce((sum, item) => sum + item.tokens, 0n);
    const label = tHarness("harness.other_bucket", { count: rest.length }, locale);
    segments.push(`${label} ${formatCompactPercent(percentOf(otherBig, totalBig))}`);
  }

  const summary = segments.join(" \u00b7 ");
  return tHarness("harness.compact.active_strip", { summary }, locale);
}

// ---------------------------------------------------------------------------
// 4. Localized panel copy (outside the §5.3 dictionary on purpose)
// ---------------------------------------------------------------------------

const PANEL_TEXT = Object.freeze({
  "zh-CN": Object.freeze({
    actionsLabel: "本机工具操作",
    countLabel: count => `${count} 个工具`,
    columns: Object.freeze({
      tool: "工具",
      env: "环境",
      tier: "权威层级",
      todayExact: "今日精确",
      week: "近 7 天",
      estimated: "估算",
      status: "去重与健康状态",
    }),
    exactTotal: "精确合计",
    estimatedTotal: "估算合计（不计入精确合计）",
    estimatedNote: "不计入精确合计",
    conserved: "守恒已校验",
    mismatchBadge: "守恒校验未通过",
    mismatchDetail: (sum, global) => `按工具合计 ${sum} 与全局精确总量 ${global} 不一致，请重新发现本机工具并刷新。`,
    unavailableBadge: "守恒无法核验",
    unavailableDetail: "未收到有效的全局精确总量，无法核验按工具合计与全局是否一致。",
    vetoedBadge: "守恒校验未通过",
    vetoedDetail: (sum, global) => `服务端判定精确总量未守恒（按工具合计 ${sum}，全局精确总量 ${global}），请重新发现本机工具并刷新。`,
    caption: "本机已发现工具拆解（按工具精确用量）",
    tableLabel: "本机已发现工具用量表（可横向滚动）",
    legendLabel: "按工具精确用量占比",
    empty: "尚未发现本机工具。安装受支持的工具，或通过 OTLP 接入。",
    none: "\u2014",
    health: Object.freeze({
      healthy: "正常",
      active: "活跃",
      idle: "空闲",
      degraded: "降级",
      error: "异常",
      disabled: "已停用",
      unavailable: "不可用",
      unknown: "未知",
    }),
  }),
  "en-US": Object.freeze({
    actionsLabel: "Harness actions",
    countLabel: count => `${count} ${count === 1 ? "harness" : "harnesses"}`,
    columns: Object.freeze({
      tool: "Harness",
      env: "Environment",
      tier: "Authority Tier",
      todayExact: "Today Exact",
      week: "Last 7 Days",
      estimated: "Estimated",
      status: "Dedup & Health",
    }),
    exactTotal: "Exact total",
    estimatedTotal: "Estimated total (excluded from exact total)",
    estimatedNote: "excluded from exact total",
    conserved: "Conservation verified",
    mismatchBadge: "Conservation check failed",
    mismatchDetail: (sum, global) => `By-harness sum ${sum} does not match the global exact total ${global}. Rescan local harnesses and refresh.`,
    unavailableBadge: "Conservation unverifiable",
    unavailableDetail: "No valid global exact total was provided, so conservation cannot be verified.",
    vetoedBadge: "Conservation check failed",
    vetoedDetail: (sum, global) => `The server marked the exact totals as not conserved (by-harness sum ${sum}; global exact total ${global}). Rescan local harnesses and refresh.`,
    caption: "Detected local harness breakdown (exact tokens by harness)",
    tableLabel: "Detected local harness usage table (scrollable)",
    legendLabel: "Exact usage share by harness",
    empty: "No local harnesses detected yet. Install a supported harness or connect one through OTLP.",
    none: "\u2014",
    health: Object.freeze({
      healthy: "Healthy",
      active: "Active",
      idle: "Idle",
      degraded: "Degraded",
      error: "Error",
      disabled: "Disabled",
      unavailable: "Unavailable",
      unknown: "Unknown",
    }),
  }),
});

function panelText(locale) {
  return PANEL_TEXT[resolveHarnessLocale(locale)] || PANEL_TEXT["zh-CN"];
}

// ---------------------------------------------------------------------------
// 5. Panel row projection (sources + usage)
// ---------------------------------------------------------------------------

const WRAPPER_HARNESS_IDS = new Set([
  "t3_code", "cursor", "cline", "roo_code", "continue_dev", "goose", "windsurf", "copilot_cli", "zed",
]);

const TIER1_DEFAULT_IDS = new Set([
  "codex_cli", "codex_desktop", "codex_ide", "claude_code", "claude_desktop", "antigravity", "opencode", "gemini_cli",
]);

function defaultTierForHarness(harnessId) {
  const key = normalizeKey(harnessId);
  if (!key) return null;
  if (key.startsWith("otlp")) return 20;
  if (key === "aider") return 40;
  if (TIER1_DEFAULT_IDS.has(key)) return 10;
  if (WRAPPER_HARNESS_IDS.has(key)) return 30;
  return null;
}

function tierFrom(object) {
  if (!isPlainRecord(object)) return null;
  return normalizeHarnessTier(firstDefined(
    pick(object, ["sourceTier", "source_tier", "harnessSourceTier", "harness_source_tier", "authorityTier", "authority_tier", "tier"]),
  ));
}

function classifyEnv(platformEnv, wslDistro, harnessId) {
  const raw = platformEnv === undefined || platformEnv === null ? "" : String(platformEnv).trim().toLowerCase().replace(/[\s-]+/g, "_");
  if (raw.startsWith("wsl:") || raw === "wsl" || raw === "wsl2" || raw === "linux") return "wsl";
  if (raw === "otlp" || raw === "otlp_loopback" || raw === "loopback" || raw.startsWith("otlp:")) return "otlp";
  if (raw === "container" || raw === "docker") return "container";
  if (raw === "remote" || raw === "ssh") return "remote";
  if (raw === "windows" || raw === "win" || raw === "win32" || raw === "win64") return "windows";
  if (!raw && typeof wslDistro === "string" && wslDistro.trim()) return "wsl";
  if (!raw && normalizeKey(harnessId).startsWith("otlp")) return "otlp";
  return raw ? "other" : "windows";
}

function envSpecFromObject(object, harnessId) {
  if (!isPlainRecord(object)) {
    return { envInput: normalizeKey(harnessId).startsWith("otlp") ? "otlp_loopback" : "windows", distro: "" };
  }
  const wslDistro = pick(object, ["wslDistro", "wsl_distro", "distro"]);
  const rawEnv = pick(object, ["platformEnv", "platform_env", "env", "platform"]);
  const distro = typeof wslDistro === "string" ? wslDistro.trim() : "";
  let envInput = typeof rawEnv === "string" || typeof rawEnv === "number" ? rawEnv : undefined;
  if (envInput === undefined && distro) envInput = "wsl";
  if (envInput === undefined) envInput = normalizeKey(harnessId).startsWith("otlp") ? "otlp_loopback" : "windows";
  return { envInput, distro };
}

function canonicalDedupKey(role) {
  const normalized = normalizeHarnessDedupRole(role);
  return normalized === "unknown" ? null : normalized;
}

function rawDedupRole(object) {
  if (!isPlainRecord(object)) return "";
  return pickString(object, ["dedupRole", "dedup_role", "dedupState", "dedup_state", "role"]);
}

function normalizeHealth(raw) {
  if (typeof raw !== "string") return "";
  const lowered = raw.trim().toLowerCase().replace(/[\s-]+/g, "_");
  if (!lowered) return "";
  if (["ok", "healthy", "ready", "good", "normal"].includes(lowered)) return "healthy";
  if (["active", "running"].includes(lowered)) return "active";
  if (["idle", "installed_idle"].includes(lowered)) return "idle";
  if (["degraded", "warn", "warning", "partial"].includes(lowered)) return "degraded";
  if (["error", "failed", "failure"].includes(lowered)) return "error";
  if (["unavailable", "offline"].includes(lowered)) return "unavailable";
  if (lowered === "disabled" || lowered === "off") return "disabled";
  return lowered.replace(/[^a-z0-9_-]/g, "_");
}

const KNOWN_REASON_KEYS = new Set([
  "harness.reason.protobuf_json",
  "harness.reason.wsl_stopped",
  "harness.reason.schema_unsupported",
]);

/** Map a Source Doctor / harness reason code to its localized sentence. */
export function formatHarnessReason(code, locale) {
  if (code === null || code === undefined) return null;
  const raw = typeof code === "string" ? code.trim() : typeof code === "number" ? String(code) : "";
  if (!raw) return null;
  const lowered = raw.toLowerCase();
  if (KNOWN_REASON_KEYS.has(lowered)) return tHarness(lowered, {}, locale);
  const compact = lowered.replace(/[\s-]+/g, "_");
  if (["protobuf_json", "otlp_protobuf_json", "otlp_proto_json", "protobuf"].includes(compact)
    || (compact.includes("protobuf") && compact.includes("json"))) {
    return tHarness("harness.reason.protobuf_json", {}, locale);
  }
  if (["wsl_stopped", "wsl_distro_stopped", "wsl_not_running"].includes(compact)
    || (compact.startsWith("wsl") && compact.includes("stop"))) {
    return tHarness("harness.reason.wsl_stopped", {}, locale);
  }
  if (["schema_unsupported", "unsupported_schema", "schema_changed", "cursor_schema_unsupported"].includes(compact)
    || (compact.includes("schema") && compact.includes("unsupported"))) {
    return tHarness("harness.reason.schema_unsupported", {}, locale);
  }
  return raw;
}

function rawReasonCode(object) {
  if (!isPlainRecord(object)) return "";
  const value = pick(object, ["lastErrorCode", "last_error_code", "errorCode", "error_code", "reasonCode", "reason_code", "lastError", "last_error"]);
  if (typeof value === "string") return value.trim();
  if (typeof value === "number") return String(value);
  return "";
}

function buildSnapshotMap(snapshot, tierByKey, rawIds = null) {
  if (snapshot === null || snapshot === undefined) return null;
  const entries = snapshotEntries(snapshot, tierByKey);
  const map = new Map();
  for (const item of entries) {
    const row = isPlainRecord(item.row) ? item.row : {};
    if (isExplicitlyNotInstalled(row)) continue;
    const rawId = item.harnessId || harnessIdOf(row);
    if (!rawId) continue;
    const parsed = parseTokenBigInt(item.raw);
    if (parsed === null) continue;
    const key = normalizeKey(rawId);
    if (rawIds && !rawIds.has(key)) rawIds.set(key, rawId);
    map.set(key, (map.get(key) ?? 0n) + parsed);
  }
  return map;
}

/**
 * Merge installed source entries with usage rows (plus valid today/last7d
 * snapshot harness IDs after pure-disabled/not_installed filtering) into table
 * rows. Not-installed/disabled-only entries are dropped and never appear in the
 * output; range totals/shares remain strictly scoped to the selected range.
 */
export function projectHarnessPanelRows(overviewPayload, sourcesPayload, options = {}) {
  const opts = isPlainRecord(options) ? options : {};
  const locale = resolveHarnessLocale(opts.locale);
  const text = panelText(locale);
  const normalizedOverview = normalizeOverviewForInstalled(overviewPayload, sourcesPayload);
  const root = resolveOverviewRoot(normalizedOverview);
  const overviewRows = extractRowArray(root);
  const sourceEntries = sourcesPayload !== undefined && sourcesPayload !== null
    ? extractSourceEntriesDeep(sourcesPayload)
    : extractSourceEntriesDeep(normalizedOverview);

  const installedByKey = new Map();
  for (const entry of sourceEntries) {
    const fault = harnessIdOf(entry);
    if (!fault) continue;
    const key = normalizeKey(fault);
    if (isExplicitlyNotInstalled(entry)) continue;
    if (!installedByKey.has(key)) installedByKey.set(key, { harnessId: fault, entries: [] });
    installedByKey.get(key).entries.push(entry);
  }

  const rangeText = overviewRangeText(root);
  const rangeExplicitToday = isExplicitTodayRange(root);
  const rangeIs7d = isRange7dText(rangeText);

  const todaySource = isPlainRecord(root)
    ? (hasOwn(root, "today") && root.today !== undefined && root.today !== null
        && (Array.isArray(root.today) || isPlainRecord(root.today))
      ? root.today
      : hasOwn(root, "todayByHarness") && root.todayByHarness !== undefined && root.todayByHarness !== null
        ? root.todayByHarness
        : hasOwn(root, "today_by_harness") && root.today_by_harness !== undefined && root.today_by_harness !== null
          ? root.today_by_harness
          : null)
    : null;
  const weekSource = isPlainRecord(root)
    ? firstDefined(
        root.last7d, root.last7Days, root.last7DaysExact, root.sevenDays, root.week,
        root.last7dByHarness, root.last7DaysByHarness, root.weekByHarness,
      )
    : undefined;

  const todaySnapshotRows = todaySource !== null ? extractRowArray(todaySource) : [];
  const snapshotTierMap = buildTierMap(sourceEntries, overviewRows, todaySnapshotRows);
  const snapshotRawIds = new Map();

  const todayRowsByKey = new Map();
  for (const row of todaySnapshotRows) {
    if (isExplicitlyNotInstalled(row)) continue;
    const rawId = harnessIdOf(row);
    if (!rawId) continue;
    const key = normalizeKey(rawId);
    if (!todayRowsByKey.has(key)) todayRowsByKey.set(key, { harnessId: rawId, rows: [] });
    todayRowsByKey.get(key).rows.push(row);
  }

  const todayMap = todaySource !== null ? buildSnapshotMap(todaySource, snapshotTierMap, snapshotRawIds) : null;
  const weekMap = weekSource !== undefined && weekSource !== null
    ? buildSnapshotMap(weekSource, snapshotTierMap, snapshotRawIds)
    : null;

  const usageByKey = new Map();
  for (const row of overviewRows) {
    // overviewRows already passed through the shared installed-harness filter,
    // which merges source and usage-row install evidence. Do not re-hide an
    // installed WSL usage row because another slot (e.g. Windows) is absent.
    const rawId = harnessIdOf(row) || "unknown";
    const key = normalizeKey(rawId);
    if (isExplicitlyNotInstalled(row)) continue;
    if (!usageByKey.has(key)) usageByKey.set(key, { harnessId: rawId, rows: [] });
    usageByKey.get(key).rows.push(row);
  }

  const snapshotUsageKeys = new Set();
  if (todayMap !== null) {
    for (const [key, value] of todayMap.entries()) {
      if (value > 0n) snapshotUsageKeys.add(key);
    }
  }
  if (weekMap !== null) {
    for (const [key, value] of weekMap.entries()) {
      if (value > 0n) snapshotUsageKeys.add(key);
    }
  }
  for (const [key, group] of todayRowsByKey.entries()) {
    if (group.rows.some(entryHasUsage)) snapshotUsageKeys.add(key);
  }

  const unionKeys = new Set([...installedByKey.keys(), ...usageByKey.keys(), ...snapshotUsageKeys]);
  const rawRows = [];

  for (const key of unionKeys) {
    const sourceGroup = installedByKey.get(key);
    const usageGroup = usageByKey.get(key);
    const todayGroup = todayRowsByKey.get(key);
    const sourceList = sourceGroup ? sourceGroup.entries : [];
    const usageList = usageGroup ? usageGroup.rows : [];
    const todayList = todayGroup ? todayGroup.rows : [];
    const harnessId = (sourceGroup && sourceGroup.harnessId)
      || (usageGroup && usageGroup.harnessId)
      || (todayGroup && todayGroup.harnessId)
      || snapshotRawIds.get(key)
      || key;

    // ---- token aggregates -------------------------------------------------
    let groupTier = null;
    for (const entry of sourceList) {
      groupTier = combineTier(groupTier, tierFrom(entry));
    }
    if (groupTier === null) {
      for (const row of usageList) {
        groupTier = combineTier(groupTier, tierFrom(row));
      }
    }
    if (groupTier === null) {
      for (const row of todayList) {
        groupTier = combineTier(groupTier, tierFrom(row));
      }
    }
    if (groupTier === null) groupTier = defaultTierForHarness(harnessId);

    let todayBig = null;
    let weekBig = null;
    let estimatedBig = 0n;
    let exactSumBig = 0n;
    let sawExactValue = false;
    let todayExplicitSum = null;
    let hasExplicitTodayField = false;
    let weekExplicitSum = null;
    let hasExplicitWeekField = false;
    const sawUsageRow = usageList.length > 0;
    let anyUsagePositive = false;
    let rowName = "";

    for (const row of usageList) {
      const rowTier = tierFrom(row) ?? groupTier;
      const exactRaw = exactValueFromRow(row, rowTier);
      const exactVal = exactRaw !== undefined ? parseTokenBigInt(exactRaw) : null;
      if (exactVal !== null) {
        exactSumBig += exactVal;
        sawExactValue = true;
      }

      const explicitToday = pick(row, TODAY_KEYS);
      if (explicitToday !== undefined) {
        hasExplicitTodayField = true;
        const parsed = parseTokenBigInt(explicitToday);
        if (parsed !== null) todayExplicitSum = (todayExplicitSum ?? 0n) + parsed;
      }

      const explicitWeek = pick(row, WEEK_KEYS);
      if (explicitWeek !== undefined) {
        hasExplicitWeekField = true;
        const parsed = parseTokenBigInt(explicitWeek);
        if (parsed !== null) weekExplicitSum = (weekExplicitSum ?? 0n) + parsed;
      }

      const estimatedRaw = pick(row, ESTIMATED_KEYS);
      const estimatedVal = estimatedRaw !== undefined ? parseTokenBigInt(estimatedRaw) : null;
      if (estimatedVal !== null) estimatedBig += estimatedVal;

      if (!rowName) rowName = displayNameField(row);
    }

    if (hasExplicitTodayField) {
      todayBig = todayExplicitSum;
    } else if (todayMap !== null) {
      todayBig = todayMap.has(key) ? todayMap.get(key) : null;
    } else if (rangeExplicitToday) {
      todayBig = sawExactValue ? exactSumBig : null;
    } else {
      todayBig = null;
    }

    if (hasExplicitWeekField) {
      weekBig = weekExplicitSum;
    } else if (weekMap !== null && weekMap.has(key)) {
      weekBig = weekMap.get(key);
    } else if (rangeIs7d) {
      weekBig = sawExactValue ? exactSumBig : null;
    } else {
      weekBig = null;
    }

    if (!sawUsageRow) {
      // Installed or snapshot-only row with no selected-range usage row:
      // show today / 7d columns strictly from their own snapshots without
      // injecting today tokens into another selected range's total.
      if (todayMap !== null) todayBig = todayMap.has(key) ? todayMap.get(key) : null;
      else todayBig = rangeExplicitToday ? 0n : null;
      if (weekMap !== null) weekBig = weekMap.has(key) ? weekMap.get(key) : null;
      else weekBig = rangeIs7d && rangeExplicitToday ? 0n : null;
    }

    anyUsagePositive = exactSumBig > 0n
      || estimatedBig > 0n
      || (todayExplicitSum ?? 0n) > 0n
      || (weekExplicitSum ?? 0n) > 0n
      || (todayBig !== null && todayBig > 0n)
      || (weekBig !== null && weekBig > 0n)
      || todayList.some(entryHasUsage);

    // ---- identity, env, tier, dedup, health -------------------------------
    const displayName = (sourceList.map(displayNameField).find(Boolean))
      || rowName
      || (todayList.map(displayNameField).find(Boolean))
      || prettyHarnessId(harnessId);

    const envMap = new Map();
    const addEnv = object => {
      const spec = envSpecFromObject(object, harnessId);
      const kind = classifyEnv(spec.envInput, spec.distro, harnessId);
      const label = formatHarnessEnv(spec.envInput, spec.distro, locale);
      const envKey = `${kind}|${label}`;
      if (!envMap.has(envKey)) envMap.set(envKey, { kind, label });
    };
    if (sourceList.length > 0) {
      for (const entry of sourceList) addEnv(entry);
    } else if (usageList.length > 0) {
      for (const row of usageList) addEnv(row);
      if (envMap.size === 0) addEnv({});
    } else if (todayList.length > 0) {
      for (const row of todayList) addEnv(row);
      if (envMap.size === 0) addEnv({});
    } else {
      addEnv({});
    }

    const tier = groupTier;
    const tierLabel = tier !== null ? formatHarnessTier(tier, locale) : text.none;

    let rawRole = "";
    for (const entry of sourceList) {
      rawRole = rawDedupRole(entry);
      if (rawRole) break;
    }
    if (!rawRole) {
      for (const row of usageList) {
        rawRole = rawDedupRole(row);
        if (rawRole) break;
      }
    }
    if (!rawRole) {
      for (const row of todayList) {
        rawRole = rawDedupRole(row);
        if (rawRole) break;
      }
    }
    let dedupRole = canonicalDedupKey(rawRole);
    if (!dedupRole) {
      if (tier === 40) dedupRole = "estimated_fallback";
      else if (WRAPPER_HARNESS_IDS.has(normalizeKey(harnessId))) dedupRole = "outer_attributed";
      else if (tier !== null) dedupRole = "primary";
      else dedupRole = "unknown";
    }
    const dedupLabel = formatHarnessDedupRole(dedupRole, locale);

    let reasonCode = "";
    for (const entry of sourceList) {
      reasonCode = rawReasonCode(entry);
      if (reasonCode) break;
    }
    if (!reasonCode) {
      for (const row of usageList) {
        reasonCode = rawReasonCode(row);
        if (reasonCode) break;
      }
    }
    if (!reasonCode) {
      for (const row of todayList) {
        reasonCode = rawReasonCode(row);
        if (reasonCode) break;
      }
    }
    const reasonText = reasonCode ? formatHarnessReason(reasonCode, locale) : null;

    let explicitHealth = "";
    for (const entry of sourceList) {
      explicitHealth = normalizeHealth(pick(entry, ["health", "healthState", "health_state"]));
      if (explicitHealth) break;
    }
    if (!explicitHealth) {
      for (const row of usageList) {
        explicitHealth = normalizeHealth(pick(row, ["health", "healthState", "health_state"]));
        if (explicitHealth) break;
      }
    }
    if (!explicitHealth) {
      for (const row of todayList) {
        explicitHealth = normalizeHealth(pick(row, ["health", "healthState", "health_state"]));
        if (explicitHealth) break;
      }
    }

    let health = explicitHealth;
    if (!health) {
      if (reasonCode) {
        health = "degraded";
      } else {
        const states = sourceList.map(installStateOf).filter(state => state !== "unknown");
        if (states.includes("active")) health = "active";
        else if (states.includes("unavailable")) health = "unavailable";
        else if (states.includes("disabled")) health = "disabled";
        else if (states.includes("installed_idle")) health = "idle";
        else if (states.includes("not_installed")) health = "unknown";
        else health = anyUsagePositive ? "active" : sourceList.length > 0 ? "healthy" : "unknown";
        if (health === "idle" && anyUsagePositive) health = "active";
      }
    }
    const healthLabel = (text.health && text.health[health]) || health || text.none;

    const hasReason = Boolean(reasonCode);
    rawRows.push({
      todayBig,
      weekBig,
      estimatedBig,
      row: {
        harnessId,
        name: displayName,
        envs: [...envMap.values()],
        tier,
        tierLabel,
        dedupRole,
        dedupLabel,
        health,
        healthLabel,
        reasonCode: hasReason ? reasonCode : null,
        reasonText,
        todayExact: todayBig === null ? null : bigToExactString(todayBig),
        weekExact: weekBig === null ? null : bigToExactString(weekBig),
        estimated: bigToExactString(estimatedBig),
        hasEstimated: estimatedBig > 0n,
        colorVar: harnessColorVar(harnessId),
      },
    });
  }

  const compareNullableBigDesc = (a, b) => {
    if (a === null && b === null) return 0;
    if (a === null) return 1;
    if (b === null) return -1;
    if (a === b) return 0;
    return a > b ? -1 : 1;
  };

  rawRows.sort((a, b) => {
    const todayCmp = compareNullableBigDesc(a.todayBig, b.todayBig);
    if (todayCmp !== 0) return todayCmp;
    const weekCmp = compareNullableBigDesc(a.weekBig, b.weekBig);
    if (weekCmp !== 0) return weekCmp;
    const estCmp = compareNullableBigDesc(a.estimatedBig, b.estimatedBig);
    if (estCmp !== 0) return estCmp;
    return compareStrings(normalizeKey(a.row.harnessId), normalizeKey(b.row.harnessId));
  });

  return rawRows.map(item => item.row);
}

// ---------------------------------------------------------------------------
// 6. Breakdown panel renderer (ov-harnesses)
// ---------------------------------------------------------------------------

function renderStat(label, valueText, extraClass = "", extraAttrs = "") {
  return `<div class="ov-harnesses-stat${extraClass ? ` ${extraClass}` : ""}"${extraAttrs}>
      <span class="ov-harnesses-stat-label">${escapeHtml(label)}</span>
      <strong class="ov-harnesses-stat-value">${escapeHtml(valueText)}</strong>
    </div>`;
}

/**
 * Render the collapsible "本机工具拆解（By Harness）" card that sits below the
 * first fold. Uninstalled tools are never rendered. All dynamic text and
 * attributes are HTML-escaped; colour tokens come from harnessColorVar().
 */
export function renderHarnessBreakdownPanelHtml(overviewPayload, sourcesPayload, options = {}) {
  const opts = typeof options === "string" ? { locale: options } : isPlainRecord(options) ? options : {};
  const locale = resolveHarnessLocale(opts.locale);
  const text = panelText(locale);
  const collapsed = opts.collapsed !== false;
  const normalizedOverview = normalizeOverviewForInstalled(overviewPayload, sourcesPayload);
  const root = resolveOverviewRoot(normalizedOverview);

  const share = projectHarnessShareBars(normalizedOverview, {
    locale,
    maxNamed: opts.maxNamed,
    sources: sourcesPayload,
  });
  const rows = projectHarnessPanelRows(normalizedOverview, sourcesPayload, { locale });

  let rowEstimatedSumBig = 0n;
  for (const row of rows) {
    const parsed = parseTokenBigInt(row.estimated);
    if (parsed !== null) rowEstimatedSumBig += parsed;
  }
  const globalEstimatedBig = extractGlobalBig(root, GLOBAL_ESTIMATED_KEYS);
  const estimatedTotalBig = globalEstimatedBig !== null && globalEstimatedBig > rowEstimatedSumBig
    ? globalEstimatedBig
    : rowEstimatedSumBig;

  const title = tHarness("harness.section.title", {}, locale);
  const conservationNote = tHarness("harness.conservation.note", {}, locale);
  const addOtlpLabel = tHarness("harness.action.add_otlp", {}, locale);
  const rescanLabel = tHarness("harness.action.rescan", {}, locale);

  const exactTotalText = formatTokenNumber(share.totalExact, locale);
  const countLabel = text.countLabel(rows.length);

  // ---- header -------------------------------------------------------------
  const header = `<header class="ov-harnesses-head">
    <h2 class="ov-harnesses-heading">
      <button type="button" class="ov-harnesses-toggle" id="ov-harnesses-toggle" data-action="toggle-harnesses" aria-expanded="${collapsed ? "false" : "true"}" aria-controls="ov-harnesses-body">
        <span class="ov-harnesses-chevron" aria-hidden="true"></span>
        <span class="ov-harnesses-title" id="ov-harnesses-title">${escapeHtml(title)}</span>
        <span class="ov-harnesses-count" data-harness-count="${rows.length}">${escapeHtml(countLabel)}</span>
      </button>
    </h2>
    <div class="ov-harnesses-actions" role="group" aria-label="${escapeHtml(text.actionsLabel)}">
      <button type="button" class="ov-harnesses-action ov-harnesses-action-primary" data-action="open-otlp-drawer" aria-haspopup="dialog" aria-controls="ov-otlp-drawer" aria-expanded="false" aria-label="${escapeHtml(addOtlpLabel)}">+ ${escapeHtml(addOtlpLabel)}</button>
      <button type="button" class="ov-harnesses-action" data-action="rescan-harnesses" data-rescan-button aria-label="${escapeHtml(rescanLabel)}" aria-busy="false">${escapeHtml(rescanLabel)}</button>
    </div>
  </header>`;

  // ---- body summary -------------------------------------------------------
  let conservationBadge = "";
  let warning = "";
  let conservationFootnote = "";
  const globalExactText = share.globalExact === null ? text.none : formatTokenNumber(share.globalExact, locale);
  const byHarnessSumText = formatTokenNumber(share.sumExact, locale);
  if (share.conservationState === "verified") {
    conservationBadge = `<span class="ov-harnesses-conserved" data-conserved="true">${escapeHtml(text.conserved)}</span>`;
    conservationFootnote = `<p class="ov-harnesses-note" id="ov-harnesses-conservation">${escapeHtml(conservationNote)}</p>`;
  } else if (share.conservationState === "mismatch") {
    conservationBadge = `<span class="ov-harnesses-conserved" data-conserved="false">${escapeHtml(text.mismatchBadge)}</span>`;
    warning = `<p class="ov-harnesses-warning" role="status">${escapeHtml(text.mismatchDetail(byHarnessSumText, globalExactText))}</p>`;
  } else if (share.conservationState === "vetoed") {
    conservationBadge = `<span class="ov-harnesses-conserved" data-conserved="false">${escapeHtml(text.vetoedBadge)}</span>`;
    warning = `<p class="ov-harnesses-warning" role="status">${escapeHtml(text.vetoedDetail(byHarnessSumText, globalExactText))}</p>`;
  } else {
    conservationBadge = `<span class="ov-harnesses-conserved" data-conserved="unavailable">${escapeHtml(text.unavailableBadge)}</span>`;
    warning = `<p class="ov-harnesses-warning" role="status">${escapeHtml(text.unavailableDetail)}</p>`;
  }

  const summary = `<div class="ov-harnesses-summary">
    ${renderStat(text.exactTotal, exactTotalText, "", ` data-exact-total="${escapeHtml(String(share.totalExact))}" data-visible-exact-total="${escapeHtml(String(share.sumExact))}"`)}
    ${estimatedTotalBig > 0n ? renderStat(text.estimatedTotal, formatTokenNumber(estimatedTotalBig, locale), "ov-harnesses-stat-est", ` data-estimated-total="${escapeHtml(estimatedTotalBig.toString())}"`) : ""}
    ${conservationBadge}
  </div>`;

  // ---- share bar + legend -------------------------------------------------
  let distribution = "";
  if (share.bars.length > 0) {
    const segments = share.bars.map(bar => {
      const pct = Number.isFinite(bar.percent) ? Math.max(0, Math.min(100, bar.percent)) : 0;
      const flex = pct > 0 ? pct.toFixed(4) : "0";
      return `<i data-harness-id="${escapeHtml(bar.harnessId)}"${bar.isOther ? ' data-other="true"' : ""} style="--harness-color:var(${escapeHtml(bar.colorVar)});flex-grow:${flex};flex-basis:0"></i>`;
    }).join("");
    const legend = share.bars.map(bar => `<li class="ov-harnesses-legend-item" data-harness-id="${escapeHtml(bar.harnessId)}"${bar.isOther ? ' data-other="true"' : ""}>
        <i class="ov-harness-swatch" style="--harness-color:var(${escapeHtml(bar.colorVar)})" aria-hidden="true"></i>
        <span class="ov-harnesses-legend-name">${escapeHtml(bar.name)}</span>
        <b class="ov-harnesses-legend-val">${escapeHtml(formatTokenNumber(bar.exactTokens, locale))}</b>
        <span class="ov-harnesses-legend-share">${escapeHtml(bar.shareText)}</span>
      </li>`).join("");
    distribution = `<div class="ov-harnesses-distribution">
      <div class="ov-harnesses-bar" aria-hidden="true">${segments}</div>
      <ul class="ov-harnesses-legend" role="list" aria-label="${escapeHtml(text.legendLabel)}">${legend}</ul>
    </div>`;
  }

  // ---- table --------------------------------------------------------------
  let table = "";
  if (rows.length > 0) {
    const bodyRows = rows.map(row => {
      const envHtml = row.envs.length > 0
        ? row.envs.map(env => `<span class="ov-env-badge" data-env="${escapeHtml(env.kind)}">${escapeHtml(env.label)}</span>`).join("")
        : escapeHtml(text.none);
      const tierHtml = row.tier !== null
        ? `<span class="ov-tier ov-tier-t${row.tier / 10}" data-tier="${row.tier}">${escapeHtml(row.tierLabel)}</span>`
        : escapeHtml(text.none);
      const todayHtml = row.todayExact === null ? escapeHtml(text.none) : escapeHtml(formatTokenNumber(row.todayExact, locale));
      const weekHtml = row.weekExact === null ? escapeHtml(text.none) : escapeHtml(formatTokenNumber(row.weekExact, locale));
      const estimatedHtml = row.hasEstimated
        ? `<span class="ov-est-value">${escapeHtml(formatTokenNumber(row.estimated, locale))}</span><small class="ov-est-note">${escapeHtml(text.estimatedNote)}</small>`
        : escapeHtml(text.none);
      const reasonHtml = row.reasonText
        ? `<small class="ov-harness-reason"${row.reasonCode ? ` data-reason-code="${escapeHtml(row.reasonCode)}"` : ""}>${escapeHtml(row.reasonText)}</small>`
        : "";
      return `<tr class="ov-harness-row" data-harness-id="${escapeHtml(row.harnessId)}" data-tier="${row.tier === null ? "" : row.tier}" data-dedup-role="${escapeHtml(row.dedupRole)}" data-health="${escapeHtml(row.health)}">
        <th scope="row" data-label="${escapeHtml(text.columns.tool)}">
          <span class="ov-harness-name"><i class="ov-harness-swatch" style="--harness-color:var(${escapeHtml(row.colorVar)})" aria-hidden="true"></i><span class="ov-harness-label">${escapeHtml(row.name)}</span></span>
          <code class="ov-harness-id">${escapeHtml(row.harnessId)}</code>
        </th>
        <td data-label="${escapeHtml(text.columns.env)}"><span class="ov-env-badges">${envHtml}</span></td>
        <td data-label="${escapeHtml(text.columns.tier)}">${tierHtml}</td>
        <td class="ov-num" data-label="${escapeHtml(text.columns.todayExact)}">${todayHtml}</td>
        <td class="ov-num" data-label="${escapeHtml(text.columns.week)}">${weekHtml}</td>
        <td class="ov-num ov-harnesses-est" data-label="${escapeHtml(text.columns.estimated)}">${estimatedHtml}</td>
        <td data-label="${escapeHtml(text.columns.status)}">
          <div class="ov-status-stack">
            <span class="ov-dedup-badge" data-role="${escapeHtml(row.dedupRole)}">${escapeHtml(row.dedupLabel)}</span>
            <span class="ov-health-badge" data-health="${escapeHtml(row.health)}">${escapeHtml(row.healthLabel)}</span>
            ${reasonHtml}
          </div>
        </td>
      </tr>`;
    }).join("");

    table = `<div class="ov-harnesses-table-wrap" role="region" aria-label="${escapeHtml(text.tableLabel)}" tabindex="0">
      <table class="ov-harnesses-table" id="ov-harnesses-table">
        <caption class="sr-only">${escapeHtml(text.caption)}</caption>
        <thead>
          <tr>
            <th scope="col">${escapeHtml(text.columns.tool)}</th>
            <th scope="col">${escapeHtml(text.columns.env)}</th>
            <th scope="col">${escapeHtml(text.columns.tier)}</th>
            <th scope="col" class="ov-num">${escapeHtml(text.columns.todayExact)}</th>
            <th scope="col" class="ov-num">${escapeHtml(text.columns.week)}</th>
            <th scope="col" class="ov-num">${escapeHtml(text.columns.estimated)}</th>
            <th scope="col">${escapeHtml(text.columns.status)}</th>
          </tr>
        </thead>
        <tbody>${bodyRows}</tbody>
      </table>
    </div>`;
  } else {
    table = `<p class="ov-harnesses-empty">${escapeHtml(text.empty)}</p>`;
  }

  const body = `<div class="ov-harnesses-body" id="ov-harnesses-body"${collapsed ? " hidden" : ""}>
    ${summary}
    ${distribution}
    ${table}
    <div class="ov-harnesses-foot">
      ${conservationFootnote}
      ${warning}
    </div>
  </div>`;

  return `<section class="ov-harnesses" id="ov-harnesses" data-ov-harnesses data-collapsed="${collapsed ? "true" : "false"}" data-conserved="${escapeHtml(share.conservationState)}" aria-labelledby="ov-harnesses-title">
  ${header}
  ${body}
</section>`;
}

// ---------------------------------------------------------------------------
// 7. OTLP setup drawer
// ---------------------------------------------------------------------------

const OTLP_TEXT = Object.freeze({
  "zh-CN": Object.freeze({
    description: "复制下面的环境变量或 JSON 片段，手动粘贴到对应工具的配置中。TokenScope 只提供脱敏预览，绝不会自动改写任何第三方配置。",
    noticeStrong: "只读脱敏预览",
    noticeBody: "所有改动均由你显式复制并手动确认；TokenScope 不写入第三方配置文件或环境变量。",
    endpointLabel: "本机 OTLP 端点",
    copy: "复制",
    copyAria: title => `复制 ${title} 配置片段`,
    close: "关闭",
    empty: "未收到可用的 OTLP 配置片段。",
  }),
  "en-US": Object.freeze({
    description: "Copy the environment variables or JSON snippet below and paste them into the matching tool yourself. TokenScope only shows redacted previews and never modifies any third-party configuration.",
    noticeStrong: "Read-only redacted preview",
    noticeBody: "Every change is copied explicitly by you; TokenScope never writes third-party config files or environment variables.",
    endpointLabel: "Local OTLP endpoint",
    copy: "Copy",
    copyAria: title => `Copy ${title} snippet`,
    close: "Close",
    empty: "No OTLP snippets are available.",
  }),
});

const SNIPPET_TITLES = Object.freeze({
  genai: ["通用 GenAI (OTLP)", "Generic GenAI (OTLP)"],
  generic: ["通用 GenAI (OTLP)", "Generic GenAI (OTLP)"],
  otlp: ["通用 GenAI (OTLP)", "Generic GenAI (OTLP)"],
  otlp_generic: ["通用 GenAI (OTLP)", "Generic GenAI (OTLP)"],
  claude_code: ["Claude Code", "Claude Code"],
  codex_cli: ["Codex CLI", "Codex CLI"],
  codex: ["Codex CLI", "Codex CLI"],
  gemini_cli: ["Gemini CLI", "Gemini CLI"],
  gemini: ["Gemini CLI", "Gemini CLI"],
  gemini_env: ["Gemini CLI 环境变量", "Gemini CLI Environment"],
  gemini_environment: ["Gemini CLI 环境变量", "Gemini CLI Environment"],
});

function redactSnippetPreview(text) {
  let output = String(text ?? "");
  output = output.replace(/\b(Bearer\s+)([^\s"'<>]+)/gi, (match, prefix, token) => {
    if (/^(redacted|<.*>|\*+|•+|…+|x{3,}|\$\{?[A-Za-z0-9_]+\}?|\{[A-Za-z0-9_]+\})$/i.test(token)) return match;
    return prefix + "<local-secret>";
  });
  output = output.replace(/\b(?:sk|pk|rk)-(?:proj-)?[A-Za-z0-9_-]{16,}\b/g, "<redacted-api-key>");
  output = output.replace(/\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b/g, "<redacted-token>");
  output = output.replace(/\bxox[baprs]-[A-Za-z0-9-]{10,}\b/g, "<redacted-token>");
  return output;
}

const SNIPPET_PREVIEW_KEYS = Object.freeze([
  "redactedPreview", "redacted_preview",
  "preview",
  "snippet", "template", "content", "command", "json",
]);

const SNIPPET_META_KEYS = Object.freeze([
  "title", "displayName", "display_name", "label", "name",
  "harnessId", "harness_id", "harness",
  "format", "language", "lang", "kind", "type",
]);

// Explicit allowlist of display-only properties. Copy-only fields (copyText,
// copy_text, ...) are intentionally absent so preview rendering never invokes
// their getters, reads only what it will display.
const SNIPPET_DISPLAY_KEYS = Object.freeze([
  "id", "key",
  ...SNIPPET_META_KEYS,
  ...SNIPPET_PREVIEW_KEYS,
]);

function copySnippetDisplayFields(value) {
  const copy = {};
  for (const key of SNIPPET_DISPLAY_KEYS) {
    if (!hasOwn(value, key)) continue;
    const field = value[key];
    if (field !== undefined) copy[key] = field;
  }
  return copy;
}

/**
 * Pick displayable preview text only. `redactedPreview` wins over `preview`;
 * boolean flags (`redacted: true`), `copyText`/`copy_text` and other
 * copy-only values are never treated as preview content.
 */
function snippetPreviewContent(snippet) {
  for (const key of SNIPPET_PREVIEW_KEYS) {
    if (!hasOwn(snippet, key)) continue;
    const value = snippet[key];
    if (value === undefined || value === null) continue;
    if (typeof value === "string") return value;
    if (typeof value === "object") {
      try {
        const serialized = JSON.stringify(value, null, 2);
        if (typeof serialized === "string") return serialized;
      } catch {
        continue;
      }
    }
    // Booleans/numbers are flags, not preview text; never stringify `true`.
  }
  return null;
}

function normalizeSnippetsPayload(payload) {
  let rawList = [];
  let endpoint = null;

  if (Array.isArray(payload)) {
    rawList = payload;
  } else if (isPlainRecord(payload)) {
    const endpointValue = pickString(payload, ["endpoint", "otlpEndpoint", "otlp_endpoint", "baseUrl", "base_url"]);
    if (endpointValue) endpoint = endpointValue;
    const portValue = Number(pick(payload, ["port", "otlpPort", "otlp_port"]));
    if (!endpoint && Number.isInteger(portValue) && portValue >= 1 && portValue <= 65535) {
      endpoint = `http://127.0.0.1:${portValue}`;
    }
    const source = pick(payload, ["snippets", "items", "gallery", "configs", "previews", "templates"]);
    if (Array.isArray(source)) {
      rawList = source;
    } else if (isPlainRecord(source)) {
      rawList = Object.entries(source).map(([key, value]) => {
        if (isPlainRecord(value)) {
          const copy = copySnippetDisplayFields(value);
          copy.id = firstDefined(copy.id, copy.key, key);
          return copy;
        }
        return { id: key, content: value };
      });
    } else if (pick(payload, ["preview", "redactedPreview", "redacted_preview", "content", "snippet", "template", "json"]) !== undefined) {
      rawList = [payload];
    }
  }

  const snippets = [];
  rawList.forEach((snippet, index) => {
    if (!isPlainRecord(snippet)) return;
    const preview = snippetPreviewContent(snippet);
    if (preview === null) return;
    const normalized = {
      id: firstDefined(snippet.id, snippet.key, snippet.harnessId, snippet.harness_id, snippet.name, `snippet-${index + 1}`),
      content: redactSnippetPreview(preview),
    };
    for (const key of SNIPPET_META_KEYS) {
      if (hasOwn(snippet, key) && snippet[key] !== undefined && snippet[key] !== null) {
        normalized[key] = snippet[key];
      }
    }
    snippets.push(normalized);
  });

  return { snippets, endpoint };
}

function snippetTitle(snippet, rawId, locale) {
  const explicit = pickString(snippet, ["title", "displayName", "display_name", "label", "name"]);
  if (explicit) return explicit;
  const harnessRaw = pickString(snippet, ["harnessId", "harness_id", "harness"]);
  const candidates = [harnessRaw, String(rawId ?? "")].filter(Boolean);
  for (const candidate of candidates) {
    const key = normalizeKey(candidate).replace(/^otlp:/, "").replace(/[\s-]+/g, "_");
    if (SNIPPET_TITLES[key]) {
      const pair = SNIPPET_TITLES[key];
      return resolveHarnessLocale(locale) === "en-US" ? pair[1] : pair[0];
    }
    if (key && !/^snippet_?\d*$/.test(key) && !/^\d+$/.test(key)) return prettyHarnessId(candidate.replace(/^otlp:/i, ""));
  }
  return "OTLP";
}

function snippetFormat(snippet, content) {
  const raw = pickString(snippet, ["format", "language", "lang", "kind", "type"]).toLowerCase();
  if (raw.includes("json")) return "json";
  if (raw) return "bash";
  return /^\s*\{/.test(content) ? "json" : "bash";
}

/**
 * Render the multi-harness OTLP setup drawer: redacted env/JSON snippets,
 * an explicit copy button with `data-copy-snippet` per snippet, and a clear
 * statement that TokenScope never rewrites third-party configuration.
 */
export function renderOtlpSetupDrawerHtml(snippetsPayload, options = {}) {
  const opts = typeof options === "string" ? { locale: options } : isPlainRecord(options) ? options : {};
  const locale = resolveHarnessLocale(opts.locale);
  const copy = OTLP_TEXT[locale] || OTLP_TEXT["zh-CN"];
  const { snippets, endpoint } = normalizeSnippetsPayload(snippetsPayload);

  const usedTokens = new Set();
  const cards = snippets.map((snippet, index) => {
    const rawId = firstDefined(snippet.id, snippet.key, snippet.harnessId, snippet.harness_id, snippet.name, `snippet-${index + 1}`);
    const baseToken = toDomToken(rawId, `snippet-${index + 1}`);
    let token = baseToken;
    let suffix = 2;
    while (usedTokens.has(token)) token = `${baseToken}-${suffix++}`;
    usedTokens.add(token);

    const title = snippetTitle(snippet, rawId, locale);
    const format = snippetFormat(snippet, snippet.content);
    const codeId = `ov-snippet-code-${token}`;
    const titleId = `ov-snippet-title-${token}`;
    const formatLabel = format === "json" ? "JSON" : "ENV";
    const content = escapeHtml(snippet.content);

    return `<article class="ov-snippet" data-snippet-id="${escapeHtml(token)}" data-snippet-format="${escapeHtml(format)}">
      <header class="ov-snippet-head">
        <h3 class="ov-snippet-title" id="${titleId}">${escapeHtml(title)}</h3>
        <span class="ov-snippet-format" aria-hidden="true">${formatLabel}</span>
        <button type="button" class="ov-snippet-copy" data-copy-snippet="${escapeHtml(token)}" data-copy-format="${escapeHtml(format)}" aria-controls="${codeId}" aria-label="${escapeHtml(copy.copyAria(title))}">${escapeHtml(copy.copy)}</button>
      </header>
      <pre class="ov-snippet-code" tabindex="0" role="region" aria-labelledby="${titleId}"><code id="${codeId}" data-redacted="true">${content}</code></pre>
    </article>`;
  }).join("");

  const endpointHtml = endpoint
    ? `<p class="ov-otlp-endpoint"><span>${escapeHtml(copy.endpointLabel)}</span> <code>${escapeHtml(endpoint)}</code></p>`
    : "";

  const title = tHarness("harness.action.add_otlp", {}, locale);

  return `<aside class="ov-otlp-drawer" id="ov-otlp-drawer" role="dialog" aria-modal="false" aria-labelledby="ov-otlp-drawer-title" aria-describedby="ov-otlp-drawer-desc" data-otlp-drawer hidden tabindex="-1">
  <header class="ov-otlp-head">
    <div class="ov-otlp-head-text">
      <h2 id="ov-otlp-drawer-title">${escapeHtml(title)}</h2>
      <p class="ov-otlp-sub" id="ov-otlp-drawer-desc">${escapeHtml(copy.description)}</p>
    </div>
    <button type="button" class="ov-otlp-close" data-action="close-otlp-drawer" aria-label="${escapeHtml(copy.close)}"><span aria-hidden="true">\u00d7</span></button>
  </header>
  <div class="ov-otlp-body">
    <p class="ov-otlp-notice"><strong>${escapeHtml(copy.noticeStrong)}</strong> <span>${escapeHtml(copy.noticeBody)}</span></p>
    ${endpointHtml}
    ${cards || `<p class="ov-otlp-empty">${escapeHtml(copy.empty)}</p>`}
  </div>
</aside>`;
}
