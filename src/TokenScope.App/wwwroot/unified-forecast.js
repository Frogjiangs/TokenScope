// Pure client-side validator, pool/model selector, copy dictionary, and safe HTML
// renderer for r47 unified quota forecasts (schemaVersion = 4).
// Zero external dependencies; all Chinese copy keys strictly match PR-3 Section 5.

export const UNIFIED_FORECAST_SCHEMA_VERSION = 4;
export const UNIFIED_FORECAST_METHOD_VERSION = "unified-bayesian-v1";
export const UNIFIED_FORECAST_SHARING = "exclusive_scenarios";

export const UNIFIED_FORECAST_PROVIDERS = Object.freeze(["openai", "claude", "google"]);
export const UNIFIED_FORECAST_TIERS = Object.freeze(["T1", "T2", "T3", "T4"]);
export const UNIFIED_FORECAST_PRICE_TIERS = Object.freeze([
  "exact_official",
  "family_prior",
  "unlisted_prior",
]);
export const UNIFIED_FORECAST_BASIS_CODES = Object.freeze([
  "regime_change",
  "pending_change",
  "family_prior",
  "unlisted_prior",
  "prior_carried",
  "first_span",
  "calibrated_ratio",
  "calibrated",
  "pool_extrapolated",
]);
export const UNIFIED_FORECAST_UNAVAILABLE_REASONS = Object.freeze([
  "no_verified_readings",
  "insufficient_initial_evidence",
]);

// Sensitive internal fields that must never appear anywhere on the v4 wire payload.
export const FORBIDDEN_FORECAST_FIELDS = Object.freeze([
  "accountId",
  "accountKey",
  "orgKey",
  "orgId",
  "planId",
  "scopeKey",
  "poolKey",
  "poolLabel",
  "windowKey",
  "basisNote",
  "regime",
  "instanceKey",
  "accountEmail",
  "userLabel",
  "rawInput",
]);

const FORBIDDEN_FIELD_LOOKUP = new Set(FORBIDDEN_FORECAST_FIELDS.map(name => name.toLowerCase()));
const PROVIDER_SET = new Set(UNIFIED_FORECAST_PROVIDERS);
const TIER_SET = new Set(UNIFIED_FORECAST_TIERS);
const PRICE_TIER_SET = new Set(UNIFIED_FORECAST_PRICE_TIERS);
const BASIS_CODE_SET = new Set(UNIFIED_FORECAST_BASIS_CODES);
const FIXED_SLOTS = new Set(["current", "personal", "school", "selected"]);
const GOOGLE_SLOT_PATTERN = /^google(?:-(?:[2-9]|[1-9]\d+))?$/;
const ISO_TIMESTAMP_PATTERN = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.\d{1,9})?(?:Z|([+-])(\d{2}):(\d{2}))$/;
// The native quota figures and their conversions allow the same two-minute reset drift.
export const resetToleranceMs = 120000;
const PERCENT_TOLERANCE = 1e-6;
const DISALLOWED_FIGURE_STATES = new Set(["reset", "conflict", "off"]);

// Shared labels for forecast cards and details.
export const UNIFIED_FORECAST_COPY = Object.freeze({
  T1: "本轮实测",
  T2: "按共享额度推算",
  T3: "正在校准",
  T4: "只有官方读数",
  tier: "可靠程度",
  lens: "额度预估",
  basis: "估算依据",
  interval: "整轮折合 API 价（90% 可能的范围）",
  intervalShort: "90% 可能的范围",
  exclusive_scenarios: "每行都按只用这一个模型计算，各行不能相加。",
  limits: "不同窗口同时生效，额度不能相加。",
  no_verified_readings: "还没有官方读数",
  insufficient_initial_evidence: "数据还不够，稍后换算",
  unmatched: "暂无换算",
  previous: "上次预估",
  error: "本次换算失败",
  fallback: "已切回旧版估算",
  exact_official: "官方标价",
  price_family_prior: "同系列标价",
  price_unlisted_prior: "没有标价，按常见价",
  regime_change: "额度标准可能变了，正在重新校准",
  pending_change: "这次扣得和预计不同，等下一次读数确认",
  basis_family_prior: "按同系列模型的标价估算",
  basis_unlisted_prior: "没有标价，先按常见价估算",
  prior_carried: "沿用上一轮的结果",
  first_span: "按本轮第一段用量",
  calibrated: "按本轮实测",
  calibrated_ratio: "按实测扣量倍率",
  pool_extrapolated: "按共享额度和 API 标价推算",
  legacy_back1: "这一轮的数据还不够，用的是上一轮的",
  legacy_back2: "这一轮的数据还不够，用的是更早一轮的",
  legacy_unpriced: "最近用得太少，暂不换算",
  legacy_usd: "整轮折合 API 价",
  legacy_usd_per_million: "每百万 Token 折合 API 价",
});

const TIER_LABELS = Object.freeze({
  T1: UNIFIED_FORECAST_COPY.T1,
  T2: UNIFIED_FORECAST_COPY.T2,
  T3: UNIFIED_FORECAST_COPY.T3,
  T4: UNIFIED_FORECAST_COPY.T4,
});

const PRICE_TIER_LABELS = Object.freeze({
  exact_official: UNIFIED_FORECAST_COPY.exact_official,
  family_prior: UNIFIED_FORECAST_COPY.price_family_prior,
  unlisted_prior: UNIFIED_FORECAST_COPY.price_unlisted_prior,
});

const BASIS_LABELS = Object.freeze({
  regime_change: UNIFIED_FORECAST_COPY.regime_change,
  pending_change: UNIFIED_FORECAST_COPY.pending_change,
  family_prior: UNIFIED_FORECAST_COPY.basis_family_prior,
  unlisted_prior: UNIFIED_FORECAST_COPY.basis_unlisted_prior,
  prior_carried: UNIFIED_FORECAST_COPY.prior_carried,
  first_span: UNIFIED_FORECAST_COPY.first_span,
  calibrated: UNIFIED_FORECAST_COPY.calibrated,
  calibrated_ratio: UNIFIED_FORECAST_COPY.calibrated_ratio,
  pool_extrapolated: UNIFIED_FORECAST_COPY.pool_extrapolated,
});

const UNAVAILABLE_REASON_LABELS = Object.freeze({
  no_verified_readings: UNIFIED_FORECAST_COPY.no_verified_readings,
  insufficient_initial_evidence: UNIFIED_FORECAST_COPY.insufficient_initial_evidence,
  unmatched: UNIFIED_FORECAST_COPY.unmatched,
});

const zhCount = new Intl.NumberFormat("zh-CN");

function isPlainObject(value) {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

function isNonEmptyString(value) {
  return typeof value === "string" && value.trim().length > 0;
}

function isSafeNonNegativeInt(value) {
  return Number.isSafeInteger(value) && value >= 0;
}

function isValidPercent(value) {
  return typeof value === "number" && Number.isFinite(value) && value >= 0 && value <= 100;
}

function isValidSlot(slot) {
  return typeof slot === "string" && (FIXED_SLOTS.has(slot) || GOOGLE_SLOT_PATTERN.test(slot));
}

function daysInMonth(year, month) {
  return new Date(Date.UTC(year, month, 0)).getUTCDate();
}

function parseIsoMs(value) {
  if (typeof value !== "string") return NaN;
  const match = ISO_TIMESTAMP_PATTERN.exec(value);
  if (!match) return NaN;
  const year = Number(match[1]);
  const month = Number(match[2]);
  const day = Number(match[3]);
  const hour = Number(match[4]);
  const minute = Number(match[5]);
  const second = Number(match[6]);
  if (month < 1 || month > 12 || day < 1 || day > daysInMonth(year, month)) return NaN;
  if (hour > 23 || minute > 59 || second > 59) return NaN;
  if (match[7] !== undefined) {
    const tzHour = Number(match[8]);
    const tzMinute = Number(match[9]);
    if (tzHour > 23 || tzMinute > 59) return NaN;
  }
  return Date.parse(value);
}

function isValidIsoTimestamp(value) {
  return Number.isFinite(parseIsoMs(value));
}

function isValidInterval(interval) {
  if (!isPlainObject(interval)) return false;
  const { value, low90, high90 } = interval;
  return Number.isFinite(value)
    && Number.isFinite(low90)
    && Number.isFinite(high90)
    && low90 >= 0
    && low90 <= value
    && value <= high90;
}

function isValidScope(scope) {
  return isPlainObject(scope)
    && isNonEmptyString(scope.bootId)
    && isSafeNonNegativeInt(scope.scopeEpoch);
}

function scanForbiddenFields(value, path, errors, seen) {
  if (value === null || typeof value !== "object") return;
  if (seen.has(value)) return;
  seen.add(value);
  if (Array.isArray(value)) {
    for (let i = 0; i < value.length; i++) {
      scanForbiddenFields(value[i], `${path}[${i}]`, errors, seen);
    }
    return;
  }
  for (const key of Object.keys(value)) {
    const childPath = path ? `${path}.${key}` : key;
    if (FORBIDDEN_FIELD_LOOKUP.has(key.toLowerCase())) {
      errors.push(`forbidden_field:${childPath}`);
    }
    scanForbiddenFields(value[key], childPath, errors, seen);
  }
}

function validateModel(model, path, seenModelIds, errors) {
  if (!isPlainObject(model)) {
    errors.push(`${path}:invalid_model_object`);
    return;
  }
  if (!isNonEmptyString(model.modelId)) {
    errors.push(`${path}.modelId:invalid`);
  } else if (seenModelIds.has(model.modelId)) {
    errors.push(`${path}.modelId:duplicate:${model.modelId}`);
  } else {
    seenModelIds.add(model.modelId);
  }
  if (!TIER_SET.has(model.confidenceTier)) {
    errors.push(`${path}.confidenceTier:invalid`);
  }
  if (!PRICE_TIER_SET.has(model.priceTier)) {
    errors.push(`${path}.priceTier:invalid`);
  }
  if (!Number.isFinite(model.multiplierBeta) || model.multiplierBeta <= 0) {
    errors.push(`${path}.multiplierBeta:invalid`);
  }
  if (!isValidInterval(model.roundUsd)) {
    errors.push(`${path}.roundUsd:invalid`);
  }
  if (!Number.isFinite(model.leftUsd) || model.leftUsd < 0) {
    errors.push(`${path}.leftUsd:invalid`);
  }
  if (!Number.isFinite(model.usdPerMillion) || model.usdPerMillion < 0) {
    errors.push(`${path}.usdPerMillion:invalid`);
  }
  if (!isSafeNonNegativeInt(model.roundTokens)) {
    errors.push(`${path}.roundTokens:invalid`);
  }
  if (!isSafeNonNegativeInt(model.leftTokens)) {
    errors.push(`${path}.leftTokens:invalid`);
  } else if (isSafeNonNegativeInt(model.roundTokens) && model.leftTokens > model.roundTokens) {
    errors.push(`${path}.leftTokens:exceeds_roundTokens`);
  }
  if (!Number.isFinite(model.relativeHalfWidth90) || model.relativeHalfWidth90 < 0) {
    errors.push(`${path}.relativeHalfWidth90:invalid`);
  }
  if (!BASIS_CODE_SET.has(model.basisCode)) {
    errors.push(`${path}.basisCode:invalid`);
  }
}

function validatePool(pool, index, asOfMs, seenFigureIds, errors) {
  const path = `pools[${index}]`;
  if (!isPlainObject(pool)) {
    errors.push(`${path}:invalid_pool_object`);
    return;
  }
  if (!isNonEmptyString(pool.figureId)) {
    errors.push(`${path}.figureId:invalid`);
  } else if (seenFigureIds.has(pool.figureId)) {
    errors.push(`${path}.figureId:duplicate:${pool.figureId}`);
  } else {
    seenFigureIds.add(pool.figureId);
  }
  if (!isValidSlot(pool.slot)) {
    errors.push(`${path}.slot:invalid`);
  }
  if (!Number.isFinite(pool.windowMinutes) || pool.windowMinutes <= 0) {
    errors.push(`${path}.windowMinutes:invalid`);
  }

  const tierValid = TIER_SET.has(pool.poolConfidenceTier);
  if (!tierValid) {
    errors.push(`${path}.poolConfidenceTier:invalid`);
  }
  const isT4 = pool.poolConfidenceTier === "T4";

  if (pool.calculatedAt != null && (!isValidIsoTimestamp(pool.calculatedAt) || parseIsoMs(pool.calculatedAt) > asOfMs)) {
    errors.push(`${path}.calculatedAt:invalid`);
  }

  const hasObserved = pool.observedAt !== null && pool.observedAt !== undefined;
  const hasRemaining = pool.remainingPercent !== null && pool.remainingPercent !== undefined;

  if (hasObserved) {
    const observedMs = parseIsoMs(pool.observedAt);
    if (!Number.isFinite(observedMs)) {
      errors.push(`${path}.observedAt:invalid`);
    } else if (Number.isFinite(asOfMs) && observedMs > asOfMs) {
      errors.push(`${path}.observedAt:after_asOf`);
    }
  } else if (tierValid && !isT4) {
    errors.push(`${path}.observedAt:required`);
  }

  if (pool.resetsAt !== null && pool.resetsAt !== undefined && !isValidIsoTimestamp(pool.resetsAt)) {
    errors.push(`${path}.resetsAt:invalid`);
  }

  if (hasRemaining) {
    if (!isValidPercent(pool.remainingPercent)) {
      errors.push(`${path}.remainingPercent:invalid`);
    }
  } else if (tierValid && !isT4) {
    errors.push(`${path}.remainingPercent:required`);
  }

  if (hasObserved !== hasRemaining) {
    errors.push(`${path}.reading:incomplete_pair`);
  }

  if (pool.poolRoundUsd !== null && pool.poolRoundUsd !== undefined) {
    if (isT4) {
      errors.push(`${path}.poolRoundUsd:must_be_null_for_t4`);
    } else if (!isValidInterval(pool.poolRoundUsd)) {
      errors.push(`${path}.poolRoundUsd:invalid`);
    }
  }

  if (pool.sharing !== UNIFIED_FORECAST_SHARING) {
    errors.push(`${path}.sharing:invalid`);
  }

  if (pool.unavailableReason !== null && pool.unavailableReason !== undefined && !isNonEmptyString(pool.unavailableReason)) {
    errors.push(`${path}.unavailableReason:invalid`);
  }

  if (!Array.isArray(pool.models)) {
    errors.push(`${path}.models:invalid`);
    return;
  }
  if (isT4 && pool.models.length > 0) {
    errors.push(`${path}.models:must_be_empty_for_t4`);
    return;
  }

  const seenModelIds = new Set();
  for (let i = 0; i < pool.models.length; i++) {
    validateModel(pool.models[i], `${path}.models[${i}]`, seenModelIds, errors);
  }
}

export function validateUnifiedForecast(payload) {
  if (!isPlainObject(payload)) {
    return { ok: false, value: null, errors: ["payload:not_object"] };
  }
  const errors = [];
  scanForbiddenFields(payload, "", errors, new WeakSet());

  if (payload.schemaVersion !== UNIFIED_FORECAST_SCHEMA_VERSION) {
    errors.push("schemaVersion:invalid");
  }
  if (payload.methodVersion !== UNIFIED_FORECAST_METHOD_VERSION) {
    errors.push("methodVersion:invalid");
  }
  if (!PROVIDER_SET.has(payload.provider)) {
    errors.push("provider:invalid");
  }
  const asOfMs = parseIsoMs(payload.asOf);
  if (!Number.isFinite(asOfMs)) {
    errors.push("asOf:invalid");
  }
  if (!isNonEmptyString(payload.bootId)) {
    errors.push("bootId:invalid");
  }
  if (!isSafeNonNegativeInt(payload.scopeEpoch)) {
    errors.push("scopeEpoch:invalid");
  }
  if (!Array.isArray(payload.pools)) {
    errors.push("pools:invalid");
  } else {
    const seenFigureIds = new Set();
    for (let i = 0; i < payload.pools.length; i++) {
      validatePool(payload.pools[i], i, asOfMs, seenFigureIds, errors);
    }
  }

  return errors.length === 0
    ? { ok: true, value: payload, errors: [] }
    : { ok: false, value: null, errors };
}

export function extractHeroForecasts(heroPayload) {
  if (!isPlainObject(heroPayload)) {
    return {
      mode: "invalid",
      byProvider: new Map(),
      rejected: [{ index: -1, provider: null, errors: ["heroPayload:not_object"] }],
    };
  }
  if (!Object.hasOwn(heroPayload, "forecasts") || heroPayload.forecasts === undefined) {
    return { mode: "legacy", byProvider: new Map() };
  }
  if (!Array.isArray(heroPayload.forecasts)) {
    return {
      mode: "invalid",
      byProvider: new Map(),
      rejected: [{ index: -1, provider: null, errors: ["forecasts:not_array"] }],
    };
  }

  const byProvider = new Map();
  const rejected = [];
  for (let i = 0; i < heroPayload.forecasts.length; i++) {
    const item = heroPayload.forecasts[i];
    const check = validateUnifiedForecast(item);
    if (!check.ok) {
      rejected.push({
        index: i,
        provider: isPlainObject(item) && typeof item.provider === "string" ? item.provider : null,
        errors: check.errors,
      });
      continue;
    }
    const provider = check.value.provider;
    if (byProvider.has(provider)) {
      rejected.push({
        index: i,
        provider,
        errors: [`provider:duplicate:${provider}`],
      });
      continue;
    }
    byProvider.set(provider, check.value);
  }

  const mode = heroPayload.forecasts.length > 0 && byProvider.size === 0 ? "invalid" : "unified";
  return { mode, byProvider, rejected };
}

function indexSingleForecast(valid, scope, index) {
  if (valid.bootId !== scope.bootId || valid.scopeEpoch !== scope.scopeEpoch) return;
  for (const pool of valid.pools) {
    if (index.has(pool.figureId)) continue;
    const modelsById = new Map();
    for (const model of pool.models) {
      modelsById.set(model.modelId, model);
    }
    index.set(pool.figureId, Object.freeze({
      figureId: pool.figureId,
      provider: valid.provider,
      asOf: pool.calculatedAt ?? valid.asOf,
      bootId: valid.bootId,
      scopeEpoch: valid.scopeEpoch,
      pool,
      modelsById,
    }));
  }
}

export function indexPoolsByFigureId(forecast, scope) {
  const index = new Map();
  if (!isValidScope(scope) || forecast == null) return index;
  const items = forecast instanceof Map ? forecast.values() : Array.isArray(forecast) ? forecast : [forecast];
  for (const item of items) {
    const check = validateUnifiedForecast(item);
    if (check.ok) indexSingleForecast(check.value, scope, index);
  }
  return index;
}

// Check the public window name against the wire fields at the point of binding.
// The native "gemini" slot alone does not distinguish Google instances.
function matchesWindow(provider, { figureId, slot, windowMinutes }) {
  const tag = windowMinutes % 1440 === 0 ? windowMinutes / 1440 + "d"
    : windowMinutes % 60 === 0 ? windowMinutes / 60 + "h" : windowMinutes + "m";
  if (provider === "openai") return slot === "current" && figureId === "openai." + tag;
  if (provider === "google") return GOOGLE_SLOT_PATTERN.test(slot) && figureId === `${slot}.gemini.${tag}`;
  if (provider !== "claude" || !["personal", "school", "selected"].includes(slot)) return false;
  const name = `claude.${slot}.${tag}`;
  return figureId === name || figureId.startsWith(name + ".") && /^[a-z0-9-]+$/.test(figureId.slice(name.length + 1));
}

// Each enabled provider answers for all its windows, including withdrawals. A missing
// or rejected answer is a failure of that provider only. Never infer enablement from prices.
export function heroForecasts(reply, scope) {
  const enabled = new Map();
  if (!Array.isArray(reply.forecastProviders)) return enabled;
  const { byProvider, rejected } = extractHeroForecasts(reply);
  for (const provider of reply.forecastProviders) {
    if (!PROVIDER_SET.has(provider)) continue;
    const forecast = byProvider.get(provider);
    const foreign = forecast && (forecast.bootId !== scope?.bootId || forecast.scopeEpoch !== scope?.scopeEpoch);
    const valid = forecast && isValidScope(scope) && !foreign && !rejected?.some(row => row.provider === provider)
      && forecast.pools.every(pool => matchesWindow(provider, pool));
    const index = new Map();
    if (valid) indexSingleForecast(forecast, scope, index);
    enabled.set(provider, { index, failed: !valid, foreign, forecast: valid ? forecast : null });
  }
  return enabled;
}

function resetsAligned(poolResetsAt, figureResetsAt) {
  const poolHas = poolResetsAt !== null && poolResetsAt !== undefined;
  const figureHas = figureResetsAt !== null && figureResetsAt !== undefined;
  if (!poolHas && !figureHas) return true;
  if (poolHas !== figureHas) return false;
  const poolMs = parseIsoMs(poolResetsAt);
  const figureMs = parseIsoMs(figureResetsAt);
  return Number.isFinite(poolMs) && Number.isFinite(figureMs)
    && Math.abs(poolMs - figureMs) <= resetToleranceMs;
}

function buildT4Result(entry, pool, reasonCode = pool.unavailableReason) {
  return {
    state: "t4",
    officialOnly: true,
    tier: "T4",
    tierText: tierLabel("T4"),
    unavailableReason: reasonCode ?? null,
    reasonText: unavailableReasonLabel(reasonCode),
    figureId: pool.figureId,
    provider: entry.provider,
    asOf: entry.asOf,
    slot: pool.slot,
    windowMinutes: pool.windowMinutes,
    observedAt: pool.observedAt ?? null,
    resetsAt: pool.resetsAt ?? null,
    remainingPercent: pool.remainingPercent ?? null,
    pool,
    model: null,
  };
}

function readingAligned(pool, figure) {
  const figureObservedAt = figure.readAt !== undefined ? figure.readAt : figure.observedAt;
  const figureRemaining = figure.left !== undefined ? figure.left : figure.remainingPercent;
  const poolObservedMs = parseIsoMs(pool.observedAt);
  const figureObservedMs = parseIsoMs(figureObservedAt);
  if (!Number.isFinite(poolObservedMs) || !Number.isFinite(figureObservedMs)) return false;
  if (poolObservedMs !== figureObservedMs) return false;
  if (!isValidPercent(pool.remainingPercent) || !isValidPercent(figureRemaining)) return false;
  if (Math.abs(pool.remainingPercent - figureRemaining) > PERCENT_TOLERANCE) return false;
  return resetsAligned(pool.resetsAt, figure.resetsAt);
}

export function selectUnifiedPool(poolIndex, figure, scope, live = false) {
  if (!(poolIndex instanceof Map) || !isPlainObject(figure) || !isValidScope(scope)) return null;
  const figureId = isNonEmptyString(figure.id) ? figure.id
    : isNonEmptyString(figure.figureId) ? figure.figureId : null;
  if (!figureId) return null;

  const entry = poolIndex.get(figureId);
  if (!entry || !isPlainObject(entry.pool)) return null;
  if (entry.bootId !== scope.bootId || entry.scopeEpoch !== scope.scopeEpoch) return null;

  let { pool, modelsById } = entry;
  if (!matchesWindow(entry.provider, pool)) return null;
  if (figure.provider && (figure.provider === "anthropic" ? "claude" : figure.provider) !== entry.provider) return null;
  // A Google figure's native slot is "gemini". Its instance is the first part of the id.
  const slot = entry.provider === "google" && figure.slot === "gemini" ? figureId.split(".")[0] : figure.slot;
  if (slot && slot !== pool.slot) return null;
  const figureMinutes = figure.minutes !== undefined ? figure.minutes : figure.windowMinutes;
  if (figureMinutes !== undefined && figureMinutes !== null && figureMinutes !== pool.windowMinutes) {
    return null;
  }

  const figureState = figure.state;
  if (figureState !== undefined && DISALLOWED_FIGURE_STATES.has(figureState)) {
    return null;
  }

  if (pool.poolConfidenceTier === "T4") {
    const hasReading = (pool.observedAt !== null && pool.observedAt !== undefined)
      || (pool.remainingPercent !== null && pool.remainingPercent !== undefined);
    if (!hasReading) {
      if (pool.resetsAt != null && figure.resetsAt != null && !resetsAligned(pool.resetsAt, figure.resetsAt)) {
        return null;
      }
      return buildT4Result(entry, pool);
    }
    if (figureState === "none") return null;
    if (!readingAligned(pool, figure)) return null;
    return buildT4Result(entry, pool);
  }

  if (figureState === "none") return null;
  if (!readingAligned(pool, figure)) {
    // A newer verified quota packet can precede the next hero response. Only the
    // store can confirm the live account and scope. Never move the fit clock.
    if (!live || !pool.calculatedAt || figureState !== "current" || figure.hold || !isValidPercent(figure.left)
        || !(parseIsoMs(figure.readAt) > parseIsoMs(pool.observedAt))
        || !(parseIsoMs(figure.resetsAt) > parseIsoMs(figure.readAt))) return null;
    const fraction = figure.left / 100;
    const models = pool.models.map(m => ({ ...m,
      leftTokens: Math.round(m.roundTokens * fraction),
      leftUsd: Math.round(m.roundUsd.value * fraction * 100) / 100 }));
    pool = { ...pool, observedAt: figure.readAt, resetsAt: figure.resetsAt, remainingPercent: figure.left, models };
    modelsById = new Map(models.map(m => [m.modelId, m]));
  }

  if (pool.models.length === 0) {
    return {
      state: "pool_only",
      officialOnly: false,
      figureId: pool.figureId,
      provider: entry.provider,
      asOf: entry.asOf,
      slot: pool.slot,
      windowMinutes: pool.windowMinutes,
      observedAt: pool.observedAt,
      resetsAt: pool.resetsAt,
      remainingPercent: pool.remainingPercent,
      poolConfidenceTier: pool.poolConfidenceTier,
      tier: pool.poolConfidenceTier,
      tierText: tierLabel(pool.poolConfidenceTier),
      poolRoundUsd: pool.poolRoundUsd ?? null,
      sharing: pool.sharing,
      pool,
      models: [],
    };
  }

  return {
    state: "ready",
    officialOnly: false,
    figureId: pool.figureId,
    provider: entry.provider,
    asOf: entry.asOf,
    slot: pool.slot,
    windowMinutes: pool.windowMinutes,
    observedAt: pool.observedAt,
    resetsAt: pool.resetsAt,
    remainingPercent: pool.remainingPercent,
    poolConfidenceTier: pool.poolConfidenceTier,
    tier: pool.poolConfidenceTier,
    tierText: tierLabel(pool.poolConfidenceTier),
    poolRoundUsd: pool.poolRoundUsd ?? null,
    sharing: pool.sharing,
    pool,
    models: pool.models,
    modelsById,
  };
}

export function selectUnifiedModelQuote(poolIndex, figure, modelId, scope) {
  const selectedPool = selectUnifiedPool(poolIndex, figure, scope);
  if (!selectedPool) return null;
  if (selectedPool.state === "t4") return selectedPool;
  if (selectedPool.state !== "ready" || !isNonEmptyString(modelId)) return null;

  const model = selectedPool.modelsById?.get(modelId)
    ?? selectedPool.pool.models.find(item => item.modelId === modelId)
    ?? null;
  if (!model) return null;

  if (model.confidenceTier === "T4") {
    return buildT4Result(
      { provider: selectedPool.provider, asOf: selectedPool.asOf },
      selectedPool.pool,
      selectedPool.pool.unavailableReason ?? "unmatched",
    );
  }

  return {
    state: "quoted",
    officialOnly: false,
    figureId: selectedPool.figureId,
    provider: selectedPool.provider,
    asOf: selectedPool.asOf,
    slot: selectedPool.slot,
    windowMinutes: selectedPool.windowMinutes,
    observedAt: selectedPool.observedAt,
    resetsAt: selectedPool.resetsAt,
    remainingPercent: selectedPool.remainingPercent,
    poolConfidenceTier: selectedPool.poolConfidenceTier,
    poolConfidenceTierText: tierLabel(selectedPool.poolConfidenceTier),
    poolRoundUsd: selectedPool.poolRoundUsd,
    sharing: selectedPool.sharing,
    modelId: model.modelId,
    confidenceTier: model.confidenceTier,
    tier: model.confidenceTier,
    tierText: tierLabel(model.confidenceTier),
    priceTier: model.priceTier,
    priceTierText: priceTierLabel(model.priceTier),
    basisCode: model.basisCode,
    basisText: basisLabel(model.basisCode),
    multiplierBeta: model.multiplierBeta,
    roundUsd: model.roundUsd,
    leftUsd: model.leftUsd,
    usdPerMillion: model.usdPerMillion,
    roundTokens: model.roundTokens,
    leftTokens: model.leftTokens,
    relativeHalfWidth90: model.relativeHalfWidth90,
    pool: selectedPool.pool,
    model,
  };
}

export function escapeHtml(value) {
  return String(value ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
}

export function tierLabel(tier) {
  return Object.hasOwn(TIER_LABELS, tier) ? TIER_LABELS[tier] : "";
}

export function priceTierLabel(priceTier) {
  return Object.hasOwn(PRICE_TIER_LABELS, priceTier) ? PRICE_TIER_LABELS[priceTier] : "";
}

export function basisLabel(basisCode) {
  return Object.hasOwn(BASIS_LABELS, basisCode) ? BASIS_LABELS[basisCode] : "";
}

export function unavailableReasonLabel(code) {
  return typeof code === "string" && Object.hasOwn(UNAVAILABLE_REASON_LABELS, code)
    ? UNAVAILABLE_REASON_LABELS[code]
    : UNIFIED_FORECAST_COPY.unmatched;
}

export function formatExactTokens(value) {
  if (!isSafeNonNegativeInt(value)) return "";
  return zhCount.format(value);
}

export function formatForecastTokens(value) {
  if (!isSafeNonNegativeInt(value)) return "";
  if (value === 0) return "0";
  if (value >= 1e8) {
    const [whole, fraction] = (value / 1e8).toFixed(2).split(".");
    const trimmed = fraction.replace(/0+$/, "");
    return trimmed
      ? `${zhCount.format(Number(whole))}.${trimmed} 亿`
      : `${zhCount.format(Number(whole))} 亿`;
  }
  if (value >= 1e4) {
    const [whole, fraction] = (value / 1e4).toFixed(1).split(".");
    return fraction === "0"
      ? `${zhCount.format(Number(whole))} 万`
      : `${zhCount.format(Number(whole))}.${fraction} 万`;
  }
  return zhCount.format(value);
}

export function formatForecastUsd(value) {
  if (!Number.isFinite(value) || value < 0) return "";
  if (value === 0) return "$0";
  if (value < 0.001) return "<$0.001";
  if (value >= 1000) return "$" + Math.round(value).toLocaleString("en-US");
  if (value >= 1) {
    if (Math.abs(value - Math.round(value)) < 1e-9) return "$" + Math.round(value);
    return "$" + value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  }
  if (value < 0.01) return "$" + Number(value.toFixed(4));
  return "$" + value.toFixed(2);
}

export function formatRoundUsdInterval(interval) {
  if (!isValidInterval(interval)) return "";
  return `${formatForecastUsd(interval.value)}（${formatForecastUsd(interval.low90)}–${formatForecastUsd(interval.high90)}）`;
}

export function formatExclusiveNotice() {
  return UNIFIED_FORECAST_COPY.exclusive_scenarios;
}

export function formatDualWindowNotice() {
  return UNIFIED_FORECAST_COPY.limits;
}

function formatOfficialPercent(value) {
  if (!isValidPercent(value)) return "";
  if (value > 0 && value < 0.1) return "<0.1%";
  if (value > 99.9 && value < 100) return ">99.9%";
  return `${Math.round(value * 10) / 10}%`;
}

function formatBeta(beta) {
  if (!Number.isFinite(beta) || beta <= 0) return "";
  const rounded = Number(beta.toFixed(2));
  return `${rounded}×`;
}

function renderT4SummaryHtml(pool, reasonCode, modelId) {
  const figureAttr = isNonEmptyString(pool?.figureId) ? ` data-figure-id="${escapeHtml(pool.figureId)}"` : "";
  const reasonText = unavailableReasonLabel(reasonCode);
  const officialPercent = isValidPercent(pool?.remainingPercent) ? formatOfficialPercent(pool.remainingPercent) : "";
  const readingMarkup = officialPercent
    ? `<div class="uf-official-reading"><span>官方剩余</span><strong>${escapeHtml(officialPercent)}</strong></div>`
    : "";
  return `<section class="uf-model-summary uf-official-only" data-tier="T4" data-official-only="true"${figureAttr}>`
    + `<header class="uf-header">`
    + (modelId ? `<span class="uf-model-id">${escapeHtml(modelId)}</span>` : "")
    + `<span class="uf-tier" data-tier="T4">${escapeHtml(tierLabel("T4"))}</span>`
    + `</header>`
    + readingMarkup
    + `<p class="uf-reason">${escapeHtml(reasonText)}</p>`
    + `</section>`;
}

function renderPoolOnlySummaryHtml(pool) {
  const tier = tierLabel(pool.poolConfidenceTier);
  const intervalText = formatRoundUsdInterval(pool.poolRoundUsd);
  if (!tier || !intervalText) return "";
  const figureAttr = isNonEmptyString(pool.figureId) ? ` data-figure-id="${escapeHtml(pool.figureId)}"` : "";
  return `<section class="uf-model-summary uf-pool-only" data-tier="${escapeHtml(pool.poolConfidenceTier)}"${figureAttr}>`
    + `<header class="uf-header">`
    + `<span class="uf-lens">${escapeHtml(UNIFIED_FORECAST_COPY.lens)}</span>`
    + `<span class="uf-tier" data-tier="${escapeHtml(pool.poolConfidenceTier)}">${escapeHtml(tier)}</span>`
    + `</header>`
    + `<div class="uf-interval">`
    + `<span>${escapeHtml(UNIFIED_FORECAST_COPY.interval)}</span>`
    + `<strong>${escapeHtml(intervalText)}</strong>`
    + `</div>`
    + `<p class="uf-notice">${escapeHtml(formatExclusiveNotice())}</p>`
    + `</section>`;
}

export function renderUnifiedModelSummaryHtml(model, pool = null) {
  if (!model) {
    if (!isPlainObject(pool)) return "";
    if (pool.poolConfidenceTier === "T4") return renderT4SummaryHtml(pool, pool.unavailableReason);
    if (TIER_SET.has(pool.poolConfidenceTier) && isValidInterval(pool.poolRoundUsd)) {
      return renderPoolOnlySummaryHtml(pool);
    }
    return "";
  }

  if (isPlainObject(model) && (model.state === "t4" || model.confidenceTier === "T4")) {
    return renderT4SummaryHtml(
      isPlainObject(pool) ? pool : model.pool,
      model.unavailableReason ?? pool?.unavailableReason,
      model.modelId,
    );
  }

  const targetModel = isPlainObject(model.model) ? model.model : model;
  const targetPool = isPlainObject(pool) ? pool : (isPlainObject(model.pool) ? model.pool : null);

  if (!isPlainObject(targetModel)
    || !isNonEmptyString(targetModel.modelId)
    || !TIER_SET.has(targetModel.confidenceTier)
    || !PRICE_TIER_SET.has(targetModel.priceTier)
    || !BASIS_CODE_SET.has(targetModel.basisCode)
    || !isValidInterval(targetModel.roundUsd)
    || !isSafeNonNegativeInt(targetModel.roundTokens)
    || !isSafeNonNegativeInt(targetModel.leftTokens)
    || targetModel.leftTokens > targetModel.roundTokens) {
    return "";
  }

  const tier = targetModel.confidenceTier;
  const tierText = tierLabel(tier);
  const priceText = priceTierLabel(targetModel.priceTier);
  const basisText = basisLabel(targetModel.basisCode);
  const intervalText = formatRoundUsdInterval(targetModel.roundUsd);

  const leftShort = targetModel.leftTokens === 0 ? "0" : `约 ${formatForecastTokens(targetModel.leftTokens)}`;
  const leftExact = formatExactTokens(targetModel.leftTokens);
  const roundShort = targetModel.roundTokens === 0 ? "0" : `约 ${formatForecastTokens(targetModel.roundTokens)}`;
  const roundExact = formatExactTokens(targetModel.roundTokens);

  const figureAttr = isNonEmptyString(targetPool?.figureId)
    ? ` data-figure-id="${escapeHtml(targetPool.figureId)}"`
    : "";
  const betaMarkup = targetModel.basisCode === "calibrated_ratio" && Number.isFinite(targetModel.multiplierBeta) && targetModel.multiplierBeta > 0
    ? ` <span class="uf-beta">相当于标价的 ${escapeHtml(formatBeta(targetModel.multiplierBeta))}</span>`
    : "";
  const usdPerMillionMarkup = Number.isFinite(targetModel.usdPerMillion) && targetModel.usdPerMillion >= 0
    ? `<div class="uf-detail-row"><span>${escapeHtml(UNIFIED_FORECAST_COPY.legacy_usd_per_million)}</span><span>${escapeHtml(formatForecastUsd(targetModel.usdPerMillion))}</span></div>`
    : "";

  return `<article class="uf-model-summary" data-model-id="${escapeHtml(targetModel.modelId)}" data-tier="${escapeHtml(tier)}"${figureAttr}>`
    + `<header class="uf-header">`
    + `<span class="uf-model-id">${escapeHtml(targetModel.modelId)}</span>`
    + `<span class="uf-tier" data-tier="${escapeHtml(tier)}">${escapeHtml(tierText)}</span>`
    + `</header>`
    + `<div class="uf-metric uf-remaining">`
    + `<span>预计剩余 Token</span>`
    + `<strong class="uf-remaining-value" data-value="${targetModel.leftTokens}" title="${escapeHtml(leftExact)} Token">${escapeHtml(leftShort)}</strong>`
    + `<span class="uf-exact">${escapeHtml(leftExact)} Token</span>`
    + `</div>`
    + `<div class="uf-metric uf-round">`
    + `<span>整轮</span>`
    + `<strong class="uf-round-value" data-value="${targetModel.roundTokens}" title="${escapeHtml(roundExact)} Token">${escapeHtml(roundShort)}</strong>`
    + `<span class="uf-exact">${escapeHtml(roundExact)} Token</span>`
    + `</div>`
    + `<details class="uf-details">`
    + `<summary class="uf-interval">`
    + `<span>${escapeHtml(UNIFIED_FORECAST_COPY.interval)}</span>`
    + `<strong>${escapeHtml(intervalText)}</strong>`
    + `<span class="uf-more">标价与依据</span>`
    + `</summary>`
    + `<div class="uf-detail-body">`
    + `<div class="uf-detail-row"><span>${escapeHtml(UNIFIED_FORECAST_COPY.tier)}</span><span>${escapeHtml(tierText)}</span></div>`
    + `<div class="uf-detail-row"><span>${escapeHtml(UNIFIED_FORECAST_COPY.basis)}</span><span>${escapeHtml(basisText)}</span>${betaMarkup}</div>`
    + `<div class="uf-detail-row"><span>${escapeHtml(priceText)}</span></div>`
    + `<div class="uf-detail-row"><span>剩余折合 API 价</span><span>${escapeHtml(formatForecastUsd(targetModel.leftUsd))}</span></div>`
    + usdPerMillionMarkup
    + `<p class="uf-notice">${escapeHtml(formatExclusiveNotice())}</p>`
    + `</div>`
    + `</details>`
    + `</article>`;
}
