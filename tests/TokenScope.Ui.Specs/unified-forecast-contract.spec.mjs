// Contract regression suite for r47 PR-3 unified forecast module & capacity harness.
// Uses Section 1 synthetic sanitized fixtures, Section 4.2 minimum verification set,
// and verbatim assertions for all 33 Section 5 Chinese copy keys.
import assert from "node:assert/strict";
import test from "node:test";
import {
  FORBIDDEN_FORECAST_FIELDS,
  UNIFIED_FORECAST_BASIS_CODES,
  UNIFIED_FORECAST_COPY,
  UNIFIED_FORECAST_METHOD_VERSION,
  UNIFIED_FORECAST_PRICE_TIERS,
  UNIFIED_FORECAST_SCHEMA_VERSION,
  UNIFIED_FORECAST_SHARING,
  basisLabel,
  extractHeroForecasts,
  formatDualWindowNotice,
  formatExclusiveNotice,
  formatRoundUsdInterval,
  indexPoolsByFigureId,
  priceTierLabel,
  renderUnifiedModelSummaryHtml,
  selectUnifiedModelQuote,
  selectUnifiedPool,
  tierLabel,
  unavailableReasonLabel,
  validateUnifiedForecast,
} from "../../src/TokenScope.App/wwwroot/unified-forecast.js";
import {
  DEFAULT_FIXED_NOW,
  announcement,
  createCapacityHarness,
  createCodexFixture,
  headline,
  panel,
  settleMicrotasks,
} from "./helpers/capacity-harness.mjs";

const SCOPE = Object.freeze({ bootId: "test-boot", scopeEpoch: 8 });

// Section 1 synthetic sanitized v4 fixture (exact field values from REPORT.md §1.2).
function section1OpenAiFixture() {
  return {
    schemaVersion: 4,
    methodVersion: "unified-bayesian-v1",
    provider: "openai",
    asOf: "2026-12-27T10:00:00Z",
    bootId: "test-boot",
    scopeEpoch: 8,
    pools: [
      {
        figureId: "openai.5h",
        slot: "current",
        windowMinutes: 300,
        observedAt: "2026-12-27T09:59:00Z",
        resetsAt: "2026-12-27T13:00:00Z",
        remainingPercent: 40,
        poolConfidenceTier: "T1",
        poolRoundUsd: { value: 100, low90: 80, high90: 125 },
        sharing: "exclusive_scenarios",
        unavailableReason: null,
        models: [
          {
            modelId: "gpt-6.3-astra",
            confidenceTier: "T1",
            priceTier: "exact_official",
            multiplierBeta: 1,
            roundUsd: { value: 100, low90: 80, high90: 125 },
            leftUsd: 40,
            usdPerMillion: 2,
            roundTokens: 50000000,
            leftTokens: 20000000,
            relativeHalfWidth90: 0.225,
            basisCode: "calibrated",
          },
        ],
      },
    ],
  };
}

function figureOf(pool, overrides = {}) {
  return {
    id: pool.figureId,
    minutes: pool.windowMinutes,
    readAt: pool.observedAt,
    resetsAt: pool.resetsAt,
    left: pool.remainingPercent,
    state: pool.resetsAt === null && pool.remainingPercent === 100 ? "idle" : "current",
    ...overrides,
  };
}

function legacyR45Hero() {
  return {
    asOf: "2026-12-27T10:00:00Z",
    openai: {
      windowLabel: "5 小时主窗",
      remainingPercent: 40,
      observedAt: "2026-12-27T09:59:00Z",
      resetsAt: "2026-12-27T13:00:00Z",
      models: [{ modelId: "gpt-6.3-astra", leftTokens: 20000000, roundTokens: 50000000 }],
    },
    anthropic: { accounts: [] },
    google: { windows: [] },
  };
}

// ------------------------------------------------------------ 1. Constants & Happy Path

test("constants and Section 1 sanitized v4 fixture validate and render exact tokens and 90% USD interval", () => {
  assert.equal(UNIFIED_FORECAST_SCHEMA_VERSION, 4);
  assert.equal(UNIFIED_FORECAST_METHOD_VERSION, "unified-bayesian-v1");
  assert.equal(UNIFIED_FORECAST_SHARING, "exclusive_scenarios");

  const payload = section1OpenAiFixture();
  const res = validateUnifiedForecast(payload);
  assert.equal(res.ok, true, res.errors.join(", "));
  assert.deepEqual(res.errors, []);

  const poolIndex = indexPoolsByFigureId(payload, SCOPE);
  assert.equal(poolIndex.size, 1);

  const pool = payload.pools[0];
  const quote = selectUnifiedModelQuote(poolIndex, figureOf(pool), "gpt-6.3-astra", SCOPE);
  assert.ok(quote);
  assert.equal(quote.state, "quoted");
  assert.equal(quote.officialOnly, false);
  assert.equal(quote.confidenceTier, "T1");
  assert.equal(quote.tierText, "本轮实测");
  assert.equal(quote.priceTierText, "官方标价");
  assert.equal(quote.basisText, "按本轮实测");
  assert.equal(quote.leftTokens, 20000000);
  assert.equal(quote.roundTokens, 50000000);
  assert.equal(formatRoundUsdInterval(quote.roundUsd), "$100（$80–$125）");

  const html = renderUnifiedModelSummaryHtml(quote.model, quote.pool);
  assert.match(html, /gpt-6\.3-astra/u);
  assert.match(html, /本轮实测/u);
  assert.match(html, /约 2,000 万/u);
  assert.match(html, /20,000,000 Token/u);
  assert.match(html, /约 5,000 万/u);
  assert.match(html, /50,000,000 Token/u);
  assert.match(html, /整轮折合 API 价（90% 可能的范围）/u);
  assert.match(html, /\$100（\$80–\$125）/u);
  assert.match(html, /每行都按只用这一个模型计算，各行不能相加。/u);
  assert.doesNotMatch(html, /Token\s*90%|90%\s*Token/u);
});

// ------------------------------------------------------------ 2. T1/T2/T3 Multi-Model, Unlisted Prior, Pool-Only, Dual-Window

test("same pool supports independent T1/T2/T3 model tiers, non-additive round estimates, and unlisted prior models", () => {
  const payload = section1OpenAiFixture();
  payload.pools[0].models.push(
    {
      modelId: "gpt-6.2-sol",
      confidenceTier: "T2",
      priceTier: "family_prior",
      multiplierBeta: 1.25,
      roundUsd: { value: 125, low90: 95, high90: 165 },
      leftUsd: 50,
      usdPerMillion: 5,
      roundTokens: 25000000,
      leftTokens: 10000000,
      relativeHalfWidth90: 0.28,
      basisCode: "pool_extrapolated",
    },
    {
      modelId: "gpt-6.4-preview",
      confidenceTier: "T3",
      priceTier: "unlisted_prior",
      multiplierBeta: 1.5,
      roundUsd: { value: 90, low90: 50, high90: 180 },
      leftUsd: 36,
      usdPerMillion: 3,
      roundTokens: 30000000,
      leftTokens: 12000000,
      relativeHalfWidth90: 0.72,
      basisCode: "unlisted_prior",
    },
  );

  assert.equal(validateUnifiedForecast(payload).ok, true);
  const poolIndex = indexPoolsByFigureId(payload, SCOPE);
  const fig = figureOf(payload.pools[0]);

  const astra = selectUnifiedModelQuote(poolIndex, fig, "gpt-6.3-astra", SCOPE);
  const sol = selectUnifiedModelQuote(poolIndex, fig, "gpt-6.2-sol", SCOPE);
  const unlisted = selectUnifiedModelQuote(poolIndex, fig, "gpt-6.4-preview", SCOPE);
  const missing = selectUnifiedModelQuote(poolIndex, fig, "non-existent-model", SCOPE);

  assert.equal(astra.confidenceTier, "T1");
  assert.equal(sol.confidenceTier, "T2");
  assert.equal(unlisted.confidenceTier, "T3");
  assert.equal(sol.poolConfidenceTier, "T1", "pool tier stays separate from model tier");
  assert.equal(unlisted.priceTierText, "没有标价，按常见价");
  assert.equal(unlisted.basisText, "没有标价，先按常见价估算");
  assert.notEqual(astra.roundTokens, sol.roundTokens);
  assert.notEqual(sol.roundTokens, unlisted.roundTokens);
  assert.equal(missing, null, "missing model returns null");

  const solHtml = renderUnifiedModelSummaryHtml(sol.model, sol.pool);
  assert.match(solHtml, /按共享额度推算/u);
  assert.match(solHtml, /同系列标价/u);
  assert.match(solHtml, /按共享额度和 API 标价推算/u);
  assert.match(solHtml, /\$125（\$95–\$165）/u);
  assert.match(solHtml, /每行都按只用这一个模型计算，各行不能相加。/u);

  const unlistedHtml = renderUnifiedModelSummaryHtml(unlisted.model, unlisted.pool);
  assert.match(unlistedHtml, /正在校准/u);
  assert.match(unlistedHtml, /没有标价，按常见价/u);
  assert.match(unlistedHtml, /没有标价，先按常见价估算/u);
});

test("pool-only estimate without models validates, preserves pool interval, and never fabricates model tokens", () => {
  const payload = section1OpenAiFixture();
  payload.pools[0].poolConfidenceTier = "T2";
  payload.pools[0].poolRoundUsd = { value: 120, low90: 90, high90: 160 };
  payload.pools[0].models = [];

  assert.equal(validateUnifiedForecast(payload).ok, true);
  const poolIndex = indexPoolsByFigureId(payload, SCOPE);
  const fig = figureOf(payload.pools[0]);

  assert.equal(selectUnifiedModelQuote(poolIndex, fig, "gpt-6.3-astra", SCOPE), null);
  const poolView = selectUnifiedPool(poolIndex, fig, SCOPE);
  assert.ok(poolView);
  assert.equal(poolView.state, "pool_only");
  assert.equal(poolView.poolConfidenceTier, "T2");
  assert.equal(formatRoundUsdInterval(poolView.poolRoundUsd), "$120（$90–$160）");

  const html = renderUnifiedModelSummaryHtml(null, payload.pools[0]);
  assert.match(html, /按共享额度推算/u);
  assert.match(html, /整轮折合 API 价（90% 可能的范围）/u);
  assert.match(html, /\$120（\$90–\$160）/u);
  assert.match(html, /每行都按只用这一个模型计算，各行不能相加。/u);
  assert.doesNotMatch(html, /0 Token|约 0/u);
});

test("Claude scoped pools and Google multi-instance dual windows stay isolated by figureId and never cross-apply", () => {
  const claude = {
    schemaVersion: 4,
    methodVersion: "unified-bayesian-v1",
    provider: "claude",
    asOf: "2026-12-27T10:00:00Z",
    bootId: "test-boot",
    scopeEpoch: 8,
    pools: [
      {
        figureId: "claude.personal.7d",
        slot: "personal",
        windowMinutes: 10080,
        observedAt: "2026-12-27T09:58:00Z",
        resetsAt: "2027-01-01T00:00:00Z",
        remainingPercent: 60,
        poolConfidenceTier: "T1",
        poolRoundUsd: { value: 200, low90: 170, high90: 240 },
        sharing: "exclusive_scenarios",
        unavailableReason: null,
        models: [
          {
            modelId: "claude-opus-5-6",
            confidenceTier: "T1",
            priceTier: "exact_official",
            multiplierBeta: 1,
            roundUsd: { value: 200, low90: 170, high90: 240 },
            leftUsd: 120,
            usdPerMillion: 15,
            roundTokens: 13333333,
            leftTokens: 8000000,
            relativeHalfWidth90: 0.175,
            basisCode: "calibrated",
          },
        ],
      },
      {
        figureId: "claude.personal.7d.scoped-fable-5",
        slot: "personal",
        windowMinutes: 10080,
        observedAt: "2026-12-27T09:58:00Z",
        resetsAt: "2027-01-01T00:00:00Z",
        remainingPercent: 25,
        poolConfidenceTier: "T2",
        poolRoundUsd: { value: 80, low90: 60, high90: 110 },
        sharing: "exclusive_scenarios",
        unavailableReason: null,
        models: [
          {
            modelId: "claude-fable-5-2",
            confidenceTier: "T2",
            priceTier: "exact_official",
            multiplierBeta: 1.4,
            roundUsd: { value: 80, low90: 60, high90: 110 },
            leftUsd: 20,
            usdPerMillion: 4,
            roundTokens: 20000000,
            leftTokens: 5000000,
            relativeHalfWidth90: 0.31,
            basisCode: "calibrated_ratio",
          },
        ],
      },
      {
        figureId: "claude.school.5h",
        slot: "school",
        windowMinutes: 300,
        observedAt: "2026-12-27T09:58:00Z",
        resetsAt: "2026-12-27T14:00:00Z",
        remainingPercent: 80,
        poolConfidenceTier: "T3",
        poolRoundUsd: { value: 40, low90: 25, high90: 65 },
        sharing: "exclusive_scenarios",
        unavailableReason: null,
        models: [
          {
            modelId: "claude-opus-5-6",
            confidenceTier: "T3",
            priceTier: "exact_official",
            multiplierBeta: 1,
            roundUsd: { value: 40, low90: 25, high90: 65 },
            leftUsd: 32,
            usdPerMillion: 15,
            roundTokens: 2666666,
            leftTokens: 2133333,
            relativeHalfWidth90: 0.5,
            basisCode: "first_span",
          },
        ],
      },
    ],
  };

  const google = {
    schemaVersion: 4,
    methodVersion: "unified-bayesian-v1",
    provider: "google",
    asOf: "2026-12-27T10:00:00Z",
    bootId: "test-boot",
    scopeEpoch: 8,
    pools: [
      {
        figureId: "google.gemini.7d",
        slot: "google",
        windowMinutes: 10080,
        observedAt: "2026-12-27T09:55:00Z",
        resetsAt: "2027-01-02T00:00:00Z",
        remainingPercent: 70,
        poolConfidenceTier: "T1",
        poolRoundUsd: { value: 150, low90: 120, high90: 190 },
        sharing: "exclusive_scenarios",
        unavailableReason: null,
        models: [
          {
            modelId: "gemini-4-neon",
            confidenceTier: "T1",
            priceTier: "exact_official",
            multiplierBeta: 1,
            roundUsd: { value: 150, low90: 120, high90: 190 },
            leftUsd: 105,
            usdPerMillion: 2.5,
            roundTokens: 60000000,
            leftTokens: 42000000,
            relativeHalfWidth90: 0.23,
            basisCode: "calibrated",
          },
        ],
      },
      {
        figureId: "google.gemini.5h",
        slot: "google",
        windowMinutes: 300,
        observedAt: "2026-12-27T09:55:00Z",
        resetsAt: "2026-12-27T13:30:00Z",
        remainingPercent: 50,
        poolConfidenceTier: "T2",
        poolRoundUsd: { value: 30, low90: 20, high90: 45 },
        sharing: "exclusive_scenarios",
        unavailableReason: null,
        models: [
          {
            modelId: "gemini-4-neon",
            confidenceTier: "T2",
            priceTier: "exact_official",
            multiplierBeta: 1,
            roundUsd: { value: 30, low90: 20, high90: 45 },
            leftUsd: 15,
            usdPerMillion: 2.5,
            roundTokens: 12000000,
            leftTokens: 6000000,
            relativeHalfWidth90: 0.41,
            basisCode: "prior_carried",
          },
        ],
      },
      {
        figureId: "google-2.gemini.7d",
        slot: "google-2",
        windowMinutes: 10080,
        observedAt: "2026-12-27T09:55:00Z",
        resetsAt: "2027-01-03T00:00:00Z",
        remainingPercent: 90,
        poolConfidenceTier: "T3",
        poolRoundUsd: { value: 180, low90: 110, high90: 260 },
        sharing: "exclusive_scenarios",
        unavailableReason: null,
        models: [
          {
            modelId: "gemini-4-neon",
            confidenceTier: "T3",
            priceTier: "exact_official",
            multiplierBeta: 1,
            roundUsd: { value: 180, low90: 110, high90: 260 },
            leftUsd: 162,
            usdPerMillion: 2.5,
            roundTokens: 72000000,
            leftTokens: 64800000,
            relativeHalfWidth90: 0.42,
            basisCode: "regime_change",
          },
        ],
      },
    ],
  };

  assert.equal(validateUnifiedForecast(claude).ok, true);
  assert.equal(validateUnifiedForecast(google).ok, true);

  const index = indexPoolsByFigureId([claude, google], SCOPE);
  assert.equal(index.size, 6);

  // Personal Fable scoped pool must not leak into personal weekly pool and vice versa.
  const personalOpus = selectUnifiedModelQuote(index, figureOf(claude.pools[0]), "claude-opus-5-6", SCOPE);
  const personalFableOnWeekly = selectUnifiedModelQuote(index, figureOf(claude.pools[0]), "claude-fable-5-2", SCOPE);
  const personalFableOnOwn = selectUnifiedModelQuote(index, figureOf(claude.pools[1]), "claude-fable-5-2", SCOPE);
  const schoolOpus = selectUnifiedModelQuote(index, figureOf(claude.pools[2]), "claude-opus-5-6", SCOPE);
  assert.equal(personalOpus.leftTokens, 8000000);
  assert.equal(personalFableOnWeekly, null);
  assert.equal(personalFableOnOwn.leftTokens, 5000000);
  assert.equal(schoolOpus.leftTokens, 2133333);

  // calibrated_ratio displays multiplier beta alongside 扣量倍率.
  const fableHtml = renderUnifiedModelSummaryHtml(personalFableOnOwn.model, personalFableOnOwn.pool);
  assert.match(fableHtml, /扣量倍率[\s\S]*1\.4×/u);

  // Google 7d vs 5h vs second instance remain distinct.
  const g7d = selectUnifiedModelQuote(index, figureOf(google.pools[0]), "gemini-4-neon", SCOPE);
  const g5h = selectUnifiedModelQuote(index, figureOf(google.pools[1]), "gemini-4-neon", SCOPE);
  const g2 = selectUnifiedModelQuote(index, figureOf(google.pools[2]), "gemini-4-neon", SCOPE);
  assert.equal(g7d.leftTokens, 42000000);
  assert.equal(g5h.leftTokens, 6000000);
  assert.equal(g2.leftTokens, 64800000);
  assert.equal(formatDualWindowNotice(), "不同窗口同时生效，额度不能相加。");
});

// ------------------------------------------------------------ 3. T4 Two Reasons, Empty Pool, True 0%, 100% Idle

test("T4 no_verified_readings returns officialOnly without fabricating 0 tokens or 0%", () => {
  const payload = {
    schemaVersion: 4,
    methodVersion: "unified-bayesian-v1",
    provider: "openai",
    asOf: "2026-12-27T10:00:00Z",
    bootId: "test-boot",
    scopeEpoch: 8,
    pools: [
      {
        figureId: "openai.5h",
        slot: "current",
        windowMinutes: 300,
        observedAt: null,
        resetsAt: null,
        remainingPercent: null,
        poolConfidenceTier: "T4",
        poolRoundUsd: null,
        sharing: "exclusive_scenarios",
        unavailableReason: "no_verified_readings",
        models: [],
      },
    ],
  };

  assert.equal(validateUnifiedForecast(payload).ok, true);
  const index = indexPoolsByFigureId(payload, SCOPE);
  const fig = { id: "openai.5h", minutes: 300, readAt: null, resetsAt: null, left: null, state: "none" };
  const quote = selectUnifiedModelQuote(index, fig, "gpt-6.3-astra", SCOPE);
  assert.ok(quote);
  assert.equal(quote.state, "t4");
  assert.equal(quote.officialOnly, true);
  assert.equal(quote.reasonText, "还没有官方读数");
  assert.equal(quote.remainingPercent, null);
  assert.equal(quote.model, null);
  assert.equal("leftTokens" in quote, false);
  assert.equal("roundTokens" in quote, false);

  const html = renderUnifiedModelSummaryHtml(null, payload.pools[0]);
  assert.match(html, /data-official-only="true"/u);
  assert.match(html, /只有官方读数/u);
  assert.match(html, /还没有官方读数/u);
  assert.doesNotMatch(html, /0 Token|约 0|0%/u);
});

test("T4 insufficient_initial_evidence preserves real 0%/40%/100% reading without fabricating tokens and rejects misaligned figures", () => {
  for (const [percent, resetsAt, state] of [
    [0, "2026-12-27T13:00:00Z", "current"],
    [40, "2026-12-27T13:00:00Z", "current"],
    [100, null, "idle"],
  ]) {
    const payload = {
      schemaVersion: 4,
      methodVersion: "unified-bayesian-v1",
      provider: "claude",
      asOf: "2026-12-27T10:00:00Z",
      bootId: "test-boot",
      scopeEpoch: 8,
      pools: [
        {
          figureId: "claude.personal.7d",
          slot: "personal",
          windowMinutes: 10080,
          observedAt: "2026-12-27T09:59:00Z",
          resetsAt,
          remainingPercent: percent,
          poolConfidenceTier: "T4",
          poolRoundUsd: null,
          sharing: "exclusive_scenarios",
          unavailableReason: "insufficient_initial_evidence",
          models: [],
        },
      ],
    };
    assert.equal(validateUnifiedForecast(payload).ok, true);
    const index = indexPoolsByFigureId(payload, SCOPE);
    const alignedFig = figureOf(payload.pools[0], { state });
    const quote = selectUnifiedModelQuote(index, alignedFig, "claude-opus-5-6", SCOPE);
    assert.ok(quote);
    assert.equal(quote.state, "t4");
    assert.equal(quote.officialOnly, true);
    assert.equal(quote.reasonText, "数据还不够，稍后换算");
    assert.equal(quote.remainingPercent, percent);
    assert.equal(quote.model, null);

    // Misaligned percentage must return null.
    const wrongPct = selectUnifiedModelQuote(index, { ...alignedFig, left: percent === 0 ? 1 : 0 }, "claude-opus-5-6", SCOPE);
    assert.equal(wrongPct, null);

    const html = renderUnifiedModelSummaryHtml(null, payload.pools[0]);
    assert.match(html, /只有官方读数/u);
    assert.match(html, /数据还不够，稍后换算/u);
    assert.match(html, new RegExp(`>${percent}%<`, "u"));
    assert.doesNotMatch(html, /0 Token|约 0/u);
  }
});

test("unknown T4 unavailableReason maps to fixed safe copy and never echoes raw code", () => {
  assert.equal(unavailableReasonLabel("future_internal_code_99"), "暂无换算");
  assert.equal(unavailableReasonLabel("<script>x</script>"), "暂无换算");
  assert.equal(unavailableReasonLabel(null), "暂无换算");

  const payload = {
    schemaVersion: 4,
    methodVersion: "unified-bayesian-v1",
    provider: "google",
    asOf: "2026-12-27T10:00:00Z",
    bootId: "test-boot",
    scopeEpoch: 8,
    pools: [
      {
        figureId: "google.gemini.7d",
        slot: "google",
        windowMinutes: 10080,
        observedAt: "2026-12-27T09:59:00Z",
        resetsAt: "2027-01-01T00:00:00Z",
        remainingPercent: 55,
        poolConfidenceTier: "T4",
        poolRoundUsd: null,
        sharing: "exclusive_scenarios",
        unavailableReason: "unexpected_engine_reason",
        models: [],
      },
    ],
  };
  assert.equal(validateUnifiedForecast(payload).ok, true);
  const html = renderUnifiedModelSummaryHtml(null, payload.pools[0]);
  assert.match(html, /暂无换算/u);
  assert.doesNotMatch(html, /unexpected_engine_reason/u);

  // Unknown reason with null reading also maps safely to T4 without fabricating 0.
  const nullReadingUnknown = structuredClone(payload);
  nullReadingUnknown.pools[0].observedAt = null;
  nullReadingUnknown.pools[0].resetsAt = null;
  nullReadingUnknown.pools[0].remainingPercent = null;
  assert.equal(validateUnifiedForecast(nullReadingUnknown).ok, true);
  const idx = indexPoolsByFigureId(nullReadingUnknown, SCOPE);
  const q = selectUnifiedModelQuote(idx, { id: "google.gemini.7d", state: "none" }, "gemini-4-neon", SCOPE);
  assert.ok(q);
  assert.equal(q.state, "t4");
  assert.equal(q.officialOnly, true);
  assert.equal(q.reasonText, "暂无换算");
  assert.equal(q.remainingPercent, null);
});

test("empty pools[], true 0% exhausted pool, and 100% idle pool behave distinctly and accurately", () => {
  // 1. Empty pools array is valid and returns null on lookup (no fabricated 0% pool).
  const emptyPayload = { ...section1OpenAiFixture(), pools: [] };
  assert.equal(validateUnifiedForecast(emptyPayload).ok, true);
  const emptyIndex = indexPoolsByFigureId(emptyPayload, SCOPE);
  assert.equal(emptyIndex.size, 0);
  assert.equal(
    selectUnifiedModelQuote(
      emptyIndex,
      { id: "openai.5h", readAt: "2026-12-27T09:59:00Z", resetsAt: "2026-12-27T13:00:00Z", left: 0 },
      "gpt-6.3-astra",
      SCOPE,
    ),
    null,
  );

  // 2. True 0% exhausted calibrated pool returns exact 0 tokens (not null, not T4).
  const zeroPayload = section1OpenAiFixture();
  zeroPayload.pools[0].remainingPercent = 0;
  zeroPayload.pools[0].models[0].leftUsd = 0;
  zeroPayload.pools[0].models[0].leftTokens = 0;
  assert.equal(validateUnifiedForecast(zeroPayload).ok, true);
  const zeroIndex = indexPoolsByFigureId(zeroPayload, SCOPE);
  const zeroQuote = selectUnifiedModelQuote(zeroIndex, figureOf(zeroPayload.pools[0]), "gpt-6.3-astra", SCOPE);
  assert.ok(zeroQuote);
  assert.equal(zeroQuote.state, "quoted");
  assert.equal(zeroQuote.officialOnly, false);
  assert.equal(zeroQuote.remainingPercent, 0);
  assert.equal(zeroQuote.leftTokens, 0);
  assert.equal(zeroQuote.leftUsd, 0);
  assert.equal(zeroQuote.roundTokens, 50000000);
  const zeroHtml = renderUnifiedModelSummaryHtml(zeroQuote.model, zeroQuote.pool);
  assert.match(zeroHtml, /data-value="0"/u);
  assert.match(zeroHtml, />0<\/strong>/u);
  assert.match(zeroHtml, /0 Token/u);
  assert.match(zeroHtml, /50,000,000 Token/u);

  // 3. 100% idle pool (resetsAt: null) aligns with idle figure, rejects non-null resetsAt.
  const idlePayload = section1OpenAiFixture();
  idlePayload.pools[0].remainingPercent = 100;
  idlePayload.pools[0].resetsAt = null;
  idlePayload.pools[0].models[0].leftUsd = 100;
  idlePayload.pools[0].models[0].leftTokens = 50000000;
  assert.equal(validateUnifiedForecast(idlePayload).ok, true);
  const idleIndex = indexPoolsByFigureId(idlePayload, SCOPE);
  const idleFig = figureOf(idlePayload.pools[0], { state: "idle" });
  const idleQuote = selectUnifiedModelQuote(idleIndex, idleFig, "gpt-6.3-astra", SCOPE);
  assert.ok(idleQuote);
  assert.equal(idleQuote.state, "quoted");
  assert.equal(idleQuote.resetsAt, null);
  assert.equal(idleQuote.leftTokens, 50000000);
  assert.equal(
    selectUnifiedModelQuote(idleIndex, { ...idleFig, resetsAt: "2026-12-27T13:00:00Z", state: "current" }, "gpt-6.3-astra", SCOPE),
    null,
    "idle pool without reset must not align with active figure carrying a reset",
  );
});

// ------------------------------------------------------------ 4. Scope Fence, 409/Switch, BootId & Alignment Guards

test("bootId/scopeEpoch fence, account switch/409, reading drift, window swap, and reset/conflict states invalidate quotes", () => {
  const payload = section1OpenAiFixture();
  const pool = payload.pools[0];
  const fig = figureOf(pool);

  // Missing or mismatched scope at index time refuses to index.
  assert.equal(indexPoolsByFigureId(payload, null).size, 0);
  assert.equal(indexPoolsByFigureId(payload, undefined).size, 0);
  assert.equal(indexPoolsByFigureId(payload, { bootId: "other-boot", scopeEpoch: 8 }).size, 0);
  assert.equal(indexPoolsByFigureId(payload, { bootId: "test-boot", scopeEpoch: 9 }).size, 0);

  const index = indexPoolsByFigureId(payload, SCOPE);
  assert.equal(index.size, 1);

  // Scope changes after indexing (account switch / 409 scope_changed / service restart).
  assert.equal(selectUnifiedModelQuote(index, fig, "gpt-6.3-astra", { bootId: "test-boot", scopeEpoch: 9 }), null);
  assert.equal(selectUnifiedModelQuote(index, fig, "gpt-6.3-astra", { bootId: "restarted-boot", scopeEpoch: 8 }), null);
  assert.equal(selectUnifiedModelQuote(index, fig, "gpt-6.3-astra", null), null);

  // Reading drift / swap / ended states must all return null.
  assert.equal(selectUnifiedModelQuote(index, { ...fig, id: "openai.7d" }, "gpt-6.3-astra", SCOPE), null);
  assert.equal(selectUnifiedModelQuote(index, { ...fig, minutes: 10080 }, "gpt-6.3-astra", SCOPE), null);
  assert.equal(selectUnifiedModelQuote(index, { ...fig, readAt: "2026-12-27T09:58:00Z" }, "gpt-6.3-astra", SCOPE), null);
  assert.equal(selectUnifiedModelQuote(index, { ...fig, left: 39 }, "gpt-6.3-astra", SCOPE), null);
  assert.equal(selectUnifiedModelQuote(index, { ...fig, resetsAt: "2026-12-27T14:00:00Z" }, "gpt-6.3-astra", SCOPE), null);
  assert.equal(selectUnifiedModelQuote(index, { ...fig, resetsAt: null }, "gpt-6.3-astra", SCOPE), null);
  for (const state of ["reset", "conflict", "off", "none"]) {
    assert.equal(selectUnifiedModelQuote(index, { ...fig, state }, "gpt-6.3-astra", SCOPE), null, `state=${state}`);
  }

  // Exact timestamp equivalence with .000Z and <=5s reset jitter stay aligned.
  const equivalentFig = { ...fig, readAt: "2026-12-27T09:59:00.000Z", resetsAt: "2026-12-27T13:00:03Z" };
  assert.equal(selectUnifiedModelQuote(index, equivalentFig, "gpt-6.3-astra", SCOPE)?.leftTokens, 20000000);
});

// ------------------------------------------------------------ 5. Strict Validation Rejections & Privacy Leaks

test("rejects wrong versions, bad timestamps, invalid slots, reversed intervals, negatives, NaN/Infinity, unsafe ints, and duplicates", () => {
  const reject = (label, mutate) => {
    const copy = structuredClone(section1OpenAiFixture());
    mutate(copy);
    const res = validateUnifiedForecast(copy);
    assert.equal(res.ok, false, `Expected rejection for: ${label}`);
    assert.equal(res.value, null);
    assert.ok(res.errors.length > 0, `Expected error reasons for: ${label}`);
  };

  // Non-object top-level
  for (const bad of [null, undefined, [], "v4", 4]) {
    assert.equal(validateUnifiedForecast(bad).ok, false);
  }

  // Versions & provider
  reject("schemaVersion=2", d => { d.schemaVersion = 2; });
  reject("schemaVersion=3", d => { d.schemaVersion = 3; });
  reject("schemaVersion='4'", d => { d.schemaVersion = "4"; });
  reject("methodVersion legacy", d => { d.methodVersion = "codex-capacity-v1"; });
  reject("provider alias codex", d => { d.provider = "codex"; });
  reject("provider alias anthropic", d => { d.provider = "anthropic"; });
  reject("unknown provider", d => { d.provider = "deepseek"; });

  // Timestamps & fence
  reject("bad asOf", d => { d.asOf = "not-a-date"; });
  reject("date-only asOf", d => { d.asOf = "2026-12-27"; });
  reject("calendar overflow asOf", d => { d.asOf = "2026-02-30T10:00:00Z"; });
  reject("observedAt after asOf", d => { d.pools[0].observedAt = "2026-12-27T10:00:01Z"; });
  reject("bad resetsAt", d => { d.pools[0].resetsAt = "2026-13-01T00:00:00Z"; });
  reject("empty bootId", d => { d.bootId = "   "; });
  reject("negative scopeEpoch", d => { d.scopeEpoch = -1; });
  reject("float scopeEpoch", d => { d.scopeEpoch = 8.5; });
  reject("unsafe scopeEpoch", d => { d.scopeEpoch = Number.MAX_SAFE_INTEGER + 1; });

  // Pool fields
  reject("invalid slot", d => { d.pools[0].slot = "user-private-slot"; });
  reject("invalid google-1 slot", d => { d.pools[0].slot = "google-1"; });
  reject("invalid google-0 slot", d => { d.pools[0].slot = "google-0"; });
  reject("zero windowMinutes", d => { d.pools[0].windowMinutes = 0; });
  reject("negative windowMinutes", d => { d.pools[0].windowMinutes = -300; });
  reject("NaN windowMinutes", d => { d.pools[0].windowMinutes = Number.NaN; });
  reject("Infinity windowMinutes", d => { d.pools[0].windowMinutes = Number.POSITIVE_INFINITY; });
  reject("remainingPercent < 0", d => { d.pools[0].remainingPercent = -0.1; });
  reject("remainingPercent > 100", d => { d.pools[0].remainingPercent = 100.1; });
  reject("remainingPercent NaN", d => { d.pools[0].remainingPercent = Number.NaN; });
  reject("bad poolConfidenceTier", d => { d.pools[0].poolConfidenceTier = "T0"; });
  reject("bad sharing", d => { d.pools[0].sharing = "additive"; });
  reject("T4 with non-empty models", d => {
    d.pools[0].poolConfidenceTier = "T4";
    d.pools[0].poolRoundUsd = null;
  });
  reject("T4 with non-null poolRoundUsd", d => {
    d.pools[0].poolConfidenceTier = "T4";
    d.pools[0].models = [];
  });
  reject("T4 no_verified_readings leaking default 0% without observedAt", d => {
    d.pools[0].poolConfidenceTier = "T4";
    d.pools[0].poolRoundUsd = null;
    d.pools[0].models = [];
    d.pools[0].unavailableReason = "no_verified_readings";
    d.pools[0].observedAt = null;
    d.pools[0].remainingPercent = 0;
  });
  reject("T4 with observedAt present but remainingPercent null", d => {
    d.pools[0].poolConfidenceTier = "T4";
    d.pools[0].poolRoundUsd = null;
    d.pools[0].models = [];
    d.pools[0].remainingPercent = null;
  });

  // Intervals (pool & model): reversed, negative, NaN, Infinity
  reject("poolRoundUsd low90 > value", d => { d.pools[0].poolRoundUsd = { value: 80, low90: 100, high90: 125 }; });
  reject("poolRoundUsd value > high90", d => { d.pools[0].poolRoundUsd = { value: 130, low90: 80, high90: 125 }; });
  reject("poolRoundUsd negative low90", d => { d.pools[0].poolRoundUsd = { value: 100, low90: -1, high90: 125 }; });
  reject("poolRoundUsd Infinity high90", d => { d.pools[0].poolRoundUsd = { value: 100, low90: 80, high90: Infinity }; });
  reject("model roundUsd reversed", d => { d.pools[0].models[0].roundUsd = { value: 100, low90: 125, high90: 80 }; });
  reject("model roundUsd NaN", d => { d.pools[0].models[0].roundUsd = { value: NaN, low90: 80, high90: 125 }; });

  // Model numeric & enum checks
  reject("bad model confidenceTier", d => { d.pools[0].models[0].confidenceTier = "T5"; });
  reject("bad priceTier", d => { d.pools[0].models[0].priceTier = "guessed"; });
  reject("bad basisCode", d => { d.pools[0].models[0].basisCode = "arbitrary_note"; });
  reject("multiplierBeta <= 0", d => { d.pools[0].models[0].multiplierBeta = 0; });
  reject("multiplierBeta Infinity", d => { d.pools[0].models[0].multiplierBeta = Infinity; });
  reject("negative leftUsd", d => { d.pools[0].models[0].leftUsd = -0.01; });
  reject("negative usdPerMillion", d => { d.pools[0].models[0].usdPerMillion = -1; });
  reject("negative relativeHalfWidth90", d => { d.pools[0].models[0].relativeHalfWidth90 = -0.1; });
  reject("NaN relativeHalfWidth90", d => { d.pools[0].models[0].relativeHalfWidth90 = NaN; });
  reject("leftTokens > roundTokens", d => { d.pools[0].models[0].leftTokens = 50000001; });
  reject("negative leftTokens", d => { d.pools[0].models[0].leftTokens = -1; });
  reject("float roundTokens", d => { d.pools[0].models[0].roundTokens = 50000000.5; });
  reject("roundTokens > MAX_SAFE_INTEGER", d => {
    d.pools[0].models[0].roundTokens = Number.MAX_SAFE_INTEGER + 1;
  });
  reject("leftTokens > MAX_SAFE_INTEGER", d => {
    d.pools[0].models[0].roundTokens = 1e20;
    d.pools[0].models[0].leftTokens = 1e20;
  });

  // Duplicate figureId & duplicate modelId within same pool
  reject("duplicate figureId", d => {
    d.pools.push(structuredClone(d.pools[0]));
  });
  reject("duplicate modelId in same pool", d => {
    d.pools[0].models.push(structuredClone(d.pools[0].models[0]));
  });

  // Same modelId in two different pools IS allowed
  const twoPools = section1OpenAiFixture();
  twoPools.pools.push({ ...structuredClone(twoPools.pools[0]), figureId: "openai.7d", windowMinutes: 10080 });
  assert.equal(validateUnifiedForecast(twoPools).ok, true);

  // formatRoundUsdInterval rejects malformed intervals safely
  assert.equal(formatRoundUsdInterval({ value: 100, low90: 120, high90: 140 }), "");
  assert.equal(formatRoundUsdInterval({ value: 100, low90: -5, high90: 140 }), "");
  assert.equal(formatRoundUsdInterval({ value: NaN, low90: 80, high90: 125 }), "");
  assert.equal(formatRoundUsdInterval(null), "");
});

test("explicitly rejects sensitive leaked fields at top-level, pool, and model scopes", () => {
  const requiredSensitive = [
    "accountId",
    "accountKey",
    "orgKey",
    "planId",
    "scopeKey",
    "poolKey",
    "windowKey",
    "basisNote",
    "AccountId",
    "PoolKey",
    "WindowKey",
    "BasisNote",
  ];
  for (const field of requiredSensitive) {
    assert.ok(
      FORBIDDEN_FORECAST_FIELDS.some(k => k.toLowerCase() === field.toLowerCase()),
      `FORBIDDEN_FORECAST_FIELDS should include ${field}`,
    );

    const top = section1OpenAiFixture();
    top[field] = "sentinel-top";
    const rTop = validateUnifiedForecast(top);
    assert.equal(rTop.ok, false, `top-level ${field} must be rejected`);
    assert.ok(rTop.errors.some(e => e.startsWith("forbidden_field:")), `expected forbidden_field error for top.${field}`);

    const inPool = section1OpenAiFixture();
    inPool.pools[0][field] = "sentinel-pool";
    const rPool = validateUnifiedForecast(inPool);
    assert.equal(rPool.ok, false, `pool.${field} must be rejected`);
    assert.ok(rPool.errors.some(e => e.startsWith("forbidden_field:")), `expected forbidden_field error for pool.${field}`);

    const inModel = section1OpenAiFixture();
    inModel.pools[0].models[0][field] = "sentinel-model";
    const rModel = validateUnifiedForecast(inModel);
    assert.equal(rModel.ok, false, `model.${field} must be rejected`);
    assert.ok(rModel.errors.some(e => e.startsWith("forbidden_field:")), `expected forbidden_field error for model.${field}`);
  }
});

test("renderUnifiedModelSummaryHtml strictly escapes HTML special characters to prevent XSS", () => {
  const payload = section1OpenAiFixture();
  payload.pools[0].figureId = 'openai.5h" onclick="alert(1)';
  payload.pools[0].models[0].modelId = `<img src=x onerror="alert('xss')">&<b>evil</b>`;

  assert.equal(validateUnifiedForecast(payload).ok, true);
  const html = renderUnifiedModelSummaryHtml(payload.pools[0].models[0], payload.pools[0]);
  assert.doesNotMatch(html, /<img\b/u);
  assert.doesNotMatch(html, /<b>evil<\/b>/u);
  assert.doesNotMatch(html, /onclick="alert/u);
  assert.match(html, /&lt;img src=x onerror=&quot;alert\(&#39;xss&#39;\)&quot;&gt;&amp;&lt;b&gt;evil&lt;\/b&gt;/u);
  assert.match(html, /data-figure-id="openai\.5h&quot; onclick=&quot;alert\(1\)"/u);

  // Malformed model returns empty string safely instead of throwing or injecting NaN.
  assert.equal(renderUnifiedModelSummaryHtml({ modelId: "<script>", confidenceTier: "T1" }, null), "");
});

// ------------------------------------------------------------ 6. Hero Compatibility (r45 Legacy & v4 Forecasts)

test("extractHeroForecasts handles r45 legacy payload, valid v4 array, and isolates invalid/duplicate items without overwriting", () => {
  // Legacy r45 without forecasts field
  const legacyRes = extractHeroForecasts(legacyR45Hero());
  assert.deepEqual(legacyRes, { mode: "legacy", byProvider: new Map() });

  // Valid unified Hero payload
  const openAi = section1OpenAiFixture();
  const claude = {
    ...section1OpenAiFixture(),
    provider: "claude",
    pools: [{ ...structuredClone(openAi.pools[0]), figureId: "claude.personal.7d", slot: "personal" }],
  };
  const unifiedRes = extractHeroForecasts({ ...legacyR45Hero(), forecasts: [openAi, claude] });
  assert.equal(unifiedRes.mode, "unified");
  assert.equal(unifiedRes.byProvider.size, 2);
  assert.equal(unifiedRes.byProvider.get("openai"), openAi);
  assert.equal(unifiedRes.byProvider.get("claude"), claude);
  assert.deepEqual(unifiedRes.rejected, []);

  // Invalid subsequent item for same provider must NOT overwrite or pollute valid provider
  const poisonedOpenAi = section1OpenAiFixture();
  poisonedOpenAi.accountId = "secret-leak";
  const badClaude = section1OpenAiFixture();
  badClaude.provider = "claude";
  badClaude.pools[0].models[0].roundUsd = { value: 50, low90: 100, high90: 40 };
  const duplicateValidOpenAi = section1OpenAiFixture();
  duplicateValidOpenAi.pools[0].models[0].leftTokens = 123456;

  const partial = extractHeroForecasts({
    ...legacyR45Hero(),
    forecasts: [openAi, poisonedOpenAi, duplicateValidOpenAi, badClaude],
  });
  assert.equal(partial.mode, "unified");
  assert.equal(partial.byProvider.size, 1);
  assert.equal(partial.byProvider.get("openai"), openAi, "first valid openai must never be overwritten");
  assert.equal(partial.byProvider.has("claude"), false, "invalid claude must not enter map");
  assert.equal(partial.rejected.length, 3);

  // All-invalid forecasts or non-array forecasts -> mode: "invalid"
  const allBad = extractHeroForecasts({ ...legacyR45Hero(), forecasts: [poisonedOpenAi] });
  assert.equal(allBad.mode, "invalid");
  assert.equal(allBad.byProvider.size, 0);
  assert.equal(allBad.rejected.length, 1);

  const badType = extractHeroForecasts({ ...legacyR45Hero(), forecasts: "not-an-array" });
  assert.equal(badType.mode, "invalid");
  assert.equal(badType.byProvider.size, 0);

  const nullForecasts = extractHeroForecasts({ ...legacyR45Hero(), forecasts: null });
  assert.equal(nullForecasts.mode, "invalid");

  // Empty array is valid unified mode with 0 providers
  const emptyForecasts = extractHeroForecasts({ ...legacyR45Hero(), forecasts: [] });
  assert.equal(emptyForecasts.mode, "unified");
  assert.equal(emptyForecasts.byProvider.size, 0);
  assert.deepEqual(emptyForecasts.rejected, []);
});

// ------------------------------------------------------------ 7. Section 5 Verbatim 33 Chinese Copy Keys

test("all 33 Section 5 Chinese copy dictionary keys match verbatim and map cleanly through label helpers", () => {
  const expected33 = [
    ["T1", "本轮实测"],
    ["T2", "按共享额度推算"],
    ["T3", "正在校准"],
    ["T4", "只有官方读数"],
    ["tier", "可靠程度"],
    ["lens", "额度预估"],
    ["basis", "估算依据"],
    ["interval", "整轮折合 API 价（90% 可能的范围）"],
    ["intervalShort", "90% 可能的范围"],
    ["exclusive_scenarios", "每行都按只用这一个模型计算，各行不能相加。"],
    ["limits", "不同窗口同时生效，额度不能相加。"],
    ["no_verified_readings", "还没有官方读数"],
    ["insufficient_initial_evidence", "数据还不够，稍后换算"],
    ["unmatched", "暂无换算"],
    ["previous", "上次预估"],
    ["error", "本次换算失败"],
    ["fallback", "已切回旧版估算"],
    ["exact_official", "官方标价"],
    ["price_family_prior", "同系列标价"],
    ["price_unlisted_prior", "没有标价，按常见价"],
    ["regime_change", "额度标准可能变了，正在重新校准"],
    ["basis_family_prior", "按同系列模型的标价估算"],
    ["basis_unlisted_prior", "没有标价，先按常见价估算"],
    ["prior_carried", "沿用上一轮的结果"],
    ["first_span", "按本轮第一段用量"],
    ["calibrated", "按本轮实测"],
    ["calibrated_ratio", "按实测扣量倍率"],
    ["pool_extrapolated", "按共享额度和 API 标价推算"],
    ["legacy_back1", "这一轮的数据还不够，用的是上一轮的"],
    ["legacy_back2", "这一轮的数据还不够，用的是更早一轮的"],
    ["legacy_unpriced", "最近用得太少，暂不换算"],
    ["legacy_usd", "整轮折合 API 价"],
    ["legacy_usd_per_million", "每百万 Token 折合 API 价"],
  ];

  assert.equal(expected33.length, 33);
  assert.equal(Object.keys(UNIFIED_FORECAST_COPY).length, expected33.length + 1);
  assert.equal(UNIFIED_FORECAST_COPY.pending_change, "这次扣得和预计不同，等下一次读数确认");
  for (const [key, exactZh] of expected33) {
    assert.equal(UNIFIED_FORECAST_COPY[key], exactZh, `Copy key mismatch for ${key}`);
  }

  // Verify every label helper returns exact Section 5 strings.
  assert.equal(tierLabel("T1"), "本轮实测");
  assert.equal(tierLabel("T2"), "按共享额度推算");
  assert.equal(tierLabel("T3"), "正在校准");
  assert.equal(tierLabel("T4"), "只有官方读数");
  assert.equal(tierLabel("unknown"), "");

  assert.deepEqual(
    UNIFIED_FORECAST_PRICE_TIERS.map(priceTierLabel),
    ["官方标价", "同系列标价", "没有标价，按常见价"],
  );
  assert.equal(priceTierLabel("unknown"), "");

  assert.deepEqual(
    UNIFIED_FORECAST_BASIS_CODES.map(basisLabel),
    [
      "额度标准可能变了，正在重新校准",
      "这次扣得和预计不同，等下一次读数确认",
      "按同系列模型的标价估算",
      "没有标价，先按常见价估算",
      "沿用上一轮的结果",
      "按本轮第一段用量",
      "按实测扣量倍率",
      "按本轮实测",
      "按共享额度和 API 标价推算",
    ],
  );
  assert.equal(basisLabel("unknown"), "");

  assert.equal(unavailableReasonLabel("no_verified_readings"), "还没有官方读数");
  assert.equal(unavailableReasonLabel("insufficient_initial_evidence"), "数据还不够，稍后换算");
  assert.equal(unavailableReasonLabel("unmatched"), "暂无换算");
  assert.equal(formatExclusiveNotice(), "每行都按只用这一个模型计算，各行不能相加。");
  assert.equal(formatDualWindowNotice(), "不同窗口同时生效，额度不能相加。");
});

// ------------------------------------------------------------ 8. Reusable Capacity Harness Smoke Check

test("capacity-harness runs isolated deterministic Codex capacity flow, scope reset, and clean timer disposal", async () => {
  const h = createCapacityHarness({ view: "full", now: DEFAULT_FIXED_NOW });
  try {
    assert.equal(h.now(), DEFAULT_FIXED_NOW);
    const data = createCodexFixture();
    await h.request(data);
    assert.deepEqual(h.requested, [["/api/v1/analytics/quota-forecast?provider=codex", "no-store"]]);
    assert.match(headline(h), /官方剩余 46%/u);
    assert.match(panel(h), /共享额度，各行不可相加/u);
    assert.match(announcement(h), /OpenAI/u);

    // Scope change invalidates active state cleanly without unhandled rejections.
    const deferred = h.defer();
    const pending = h.refreshForecast({ manual: true });
    h.resetForecastScope();
    deferred.fail(409, { error: "scope_changed" });
    await pending;
    await settleMicrotasks();
    assert.equal(h.providerState.forecastLoading, false);

    // Timeout abort via virtual timer settles cleanly without unhandled rejection.
    const timedOut = h.defer();
    const pendingTimeout = h.refreshForecast({ manual: true });
    await h.runTimers(30000);
    await pendingTimeout;
    timedOut.finish(data);
    assert.equal(h.providerState.forecastError, "容量请求超时");
  } finally {
    h.dispose();
  }
  assert.equal(h.timers.size, 0);
});
