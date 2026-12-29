// Regression suite for r46 UI fixes pack C: complementary quota percentages,
// future relative timestamps, B2 non-zero inactive pool guard, narrow-window
// layout & crowding, OpenAI summary Tab/focus CSS, light-theme WCAG AA contrast,
// v2 hidden overview fallback, and flicker-free tab switching & scroll reset.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { runInNewContext } from "node:vm";
import * as t3 from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import * as quota from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import {
  resolveForecast,
  renderForecastAccounts,
} from "../../src/TokenScope.App/wwwroot/claude-forecast.js";

const web = new URL("../../src/TokenScope.App/wwwroot/", import.meta.url);
const readWeb = name => readFile(new URL(name, web), "utf8");

const [
  providersSrc,
  providersCss,
  stylesCss,
  t3Css,
  v4Css,
  v2Css,
] = await Promise.all([
  readWeb("providers.js"),
  readWeb("providers.css"),
  readWeb("styles.css"),
  readWeb("t3-dashboard.css"),
  readWeb("variants/v4/variant.css"),
  readWeb("variants/v2/variant.css"),
]);

const plain = html => html
  .replace(/<[^>]*>/g, " ")
  .replaceAll("&gt;", ">")
  .replaceAll("&lt;", "<")
  .replaceAll("&amp;", "&")
  .replace(/\s+/g, " ")
  .trim();

function loadProvidersClaudeHelpers(nowMs) {
  const common = providersSrc.slice(
    providersSrc.indexOf("function escapeHtml("),
    providersSrc.indexOf("// ---------------------------------------------------------------- switch"),
  );
  const claude = providersSrc.slice(
    providersSrc.indexOf("// ------------------------------------------------------------ Claude Code"),
    providersSrc.indexOf('document.addEventListener("visibilitychange"'),
  );
  class Clock extends Date {
    constructor(...args) { super(...(args.length ? args : [nowMs])); }
    static now() { return nowMs; }
  }
  const nodes = new Map();
  const $ = id => {
    if (!nodes.has(id)) nodes.set(id, { innerHTML: "", textContent: "", dataset: {} });
    return nodes.get(id);
  };
  const api = runInNewContext(
    `${common}\n${claude}\n({ formatRelative, claudePoolRow, settleClaudePools, renderClaudeModels })`,
    { ...t3, ...quota, Date: Clock, $ },
  );
  return { ...api, $ };
}

function srgbChannel(v) {
  const c = v / 255;
  return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
}

function hexToRgb(hex) {
  const raw = hex.replace("#", "").trim();
  const full = raw.length === 3 ? [...raw].map(ch => ch + ch).join("") : raw;
  return [0, 2, 4].map(i => parseInt(full.slice(i, i + 2), 16));
}

function luminance([r, g, b]) {
  return 0.2126 * srgbChannel(r) + 0.7152 * srgbChannel(g) + 0.0722 * srgbChannel(b);
}

function contrastRatio(rgbA, rgbB) {
  const l1 = Math.max(luminance(rgbA), luminance(rgbB));
  const l2 = Math.min(luminance(rgbA), luminance(rgbB));
  return (l1 + 0.05) / (l2 + 0.05);
}

// ---------------------------------------------------------------------------
// 1. Complementary quota percentage pairs & unified formatting
// ---------------------------------------------------------------------------

test("providers.js claudePoolRow keeps remaining + used complementary with no >99.9%/0% or 100.1% contradictions", () => {
  const now = Date.parse("2026-12-24T12:00:00Z");
  const iso = delta => new Date(now + delta).toISOString();
  const { claudePoolRow } = loadProvidersClaudeHelpers(now);
  const summary = { collectorState: "watching", replayPending: false };

  const fromFigure = left => plain(claudePoolRow({
    limitScope: "five_hour",
    source: "claude_config_cache",
    figure: {
      id: "claude.personal.5h",
      state: "current",
      left,
      readAt: iso(-5000),
      resetsAt: iso(3600000),
    },
  }, summary));

  assert.match(fromFigure(99.96), /余 >99\.9% · 已用 <0\.1%/);
  assert.doesNotMatch(fromFigure(99.96), /已用 0%/);
  assert.match(fromFigure(0.04), /余 <0\.1% · 已用 >99\.9%/);
  assert.doesNotMatch(fromFigure(0.04), /已用 100%/);
  assert.match(fromFigure(72.85), /余 72\.9% · 已用 27\.1%/);
  assert.match(fromFigure(27.15), /余 27\.2% · 已用 72\.8%/);
  assert.match(fromFigure(99.9), /余 99\.9% · 已用 0\.1%/);
  assert.match(fromFigure(0.1), /余 0\.1% · 已用 99\.9%/);

  // Exhaustive property check across .05 steps: never sums to 100.1% or 99.9%.
  assert.match(fromFigure(0), /已用完 \d\d:\d\d 重置/, "nothing left has words of its own");
  for (let i = 1; i <= 2000; i++) {
    const left = i / 20;
    const text = fromFigure(left);
    const match = text.match(/余 ([<>]?\d+(?:\.\d+)?%) · 已用 ([<>]?\d+(?:\.\d+)?%)/);
    assert.ok(match, `missing pair for ${left}: ${text}`);
    const [, lText, uText] = match;
    if (lText === "<0.1%") assert.equal(uText, ">99.9%", `left=${left}`);
    else if (lText === ">99.9%") assert.equal(uText, "<0.1%", `left=${left}`);
    else assert.equal(Math.round((Number(lText.slice(0, -1)) + Number(uText.slice(0, -1))) * 10), 1000, `left=${left}: ${lText} + ${uText}`);
  }

  // Non-figure pool row also formats complementary pairs without float noise or 100.1%.
  const direct = (percent, remainingPercent = 100 - percent) => plain(claudePoolRow({
    limitScope: "weekly_scoped",
    scopeModel: "Fable",
    source: "claude_config_cache",
    state: "observed",
    isActive: true,
    capacityState: "active",
    fullPercent: 100,
    percent,
    usedPercent: percent,
    remainingPercent,
    observedAt: iso(-5000),
    resetsAt: iso(3600000),
  }, summary));

  assert.match(direct(0.04, 99.96), /余 >99\.9% · 已用 <0\.1%/);
  assert.match(direct(1e-10), /余 >99\.9% · 已用 <0\.1%/);
  assert.match(direct(99.96, 0.04), /余 <0\.1% · 已用 >99\.9%/);
  assert.match(direct(27.15, 72.85), /余 72\.9% · 已用 27\.1%/);
  assert.match(direct(99.9), /余 0\.1% · 已用 99\.9%/);
});

test("providers.js renderClaudeModels uses <0.1% and >99.9% instead of 不足 0.1% or rounded 100.0%", () => {
  const now = Date.parse("2026-12-24T12:00:00Z");
  const { renderClaudeModels, $ } = loadProvidersClaudeHelpers(now);
  const totals = { totalTokens: 1000, inputTokens: 500, outputTokens: 500, cacheWriteTokens: 0, cacheReadTokens: 0, messages: 1, costUsd: 1 };
  renderClaudeModels([
    { model: "claude-opus-5-6", label: "Opus 5.6", priced: true, tokenShare: 0.9996, costPerMillionTokens: 1, totals },
    { model: "claude-haiku-5-5", label: "Haiku 5.5", priced: true, tokenShare: 0.0004, costPerMillionTokens: 1, totals },
  ]);
  const text = plain($("#claude-models").innerHTML);
  assert.match(text, /Token 占比 >99\.9%/);
  assert.match(text, /Token 占比 <0\.1%/);
  assert.doesNotMatch(text, /不足 0\.1%|100\.0%/);
});

test("claude-forecast.js figureCard and poolCard keep remaining + used complementary", () => {
  const now = Date.parse("2026-12-24T12:00:00Z");
  const iso = delta => new Date(now + delta).toISOString();
  const id = { status: "verified", accountKey: "a".repeat(10), orgKey: "b".repeat(10), plan: "max", tier: "x20" };
  const header = {
    provider: "claude", schemaVersion: 3, methodVersion: "claude.capacity.v1",
    mode: "as_of", generatedAt: iso(0), recordedThrough: iso(0),
  };

  for (const [left, used, expectLeft, expectUsed] of [
    [72.85, 27.15, "72.9%", "27.1%"],
    [27.15, 72.85, "27.2%", "72.8%"],
    [99.96, 0.04, ">99.9%", "<0.1%"],
    [0.04, 99.96, "<0.1%", ">99.9%"],
    [1e-10, 100 - 1e-10, "<0.1%", ">99.9%"],
    [99.9, 0.1, "99.9%", "0.1%"],
  ]) {
    const pool = {
      limitScope: "five_hour", windowKey: "limit:session", source: "claude_config_cache",
      isActive: true, state: "observed", observedAt: iso(-5000), resetsAt: iso(3600000),
      percent: used, usedPercent: used, fullPercent: 100, remainingPercent: left, capacityState: "active",
    };
    const row = { accountKey: "a".repeat(64), identityMap: id, label: "个人", quota: { status: "observed", pools: [pool] } };
    const overview = { accountScope: row.accountKey, capacityMethod: header.methodVersion, accountModels: [row] };
    const doc = { ...header, account: id, pools: [structuredClone(pool)], basisText: "说明" };

    // Direct poolCard path
    const directHtml = plain(renderForecastAccounts(overview, resolveForecast(overview, doc, now)));
    assert.ok(directHtml.includes(`剩余 ${expectLeft}`), `poolCard left=${left}: ${directHtml}`);
    assert.ok(directHtml.includes(`整轮 100% · 已用 ${expectUsed}`), `poolCard used=${used}: ${directHtml}`);

    // Figure path (figureCard)
    const withFigure = [{
      row,
      doc: {
        ...doc,
        pools: [{
          ...pool,
          figure: { id: "claude.personal.5h", state: "current", left, readAt: iso(-5000), resetsAt: iso(3600000) },
        }],
      },
    }];
    const figHtml = plain(renderForecastAccounts(overview, withFigure));
    assert.ok(figHtml.includes(`剩余 ${expectLeft}`), `figureCard left=${left}: ${figHtml}`);
    assert.ok(figHtml.includes(`整轮 100% · 已用 ${expectUsed}`), `figureCard used=${used}: ${figHtml}`);
  }
});

function assertNoBrokenQuotaHtml(html, label) {
  const text = plain(html);
  assert.doesNotMatch(html, /\b(?:null|undefined|NaN)\b/i, `${label} raw HTML leaked null/undefined/NaN: ${html}`);
  assert.doesNotMatch(text, /\b(?:null|undefined|NaN)\b/i, `${label} text leaked null/undefined/NaN: ${text}`);
  assert.doesNotMatch(html, /<b>\s*(?:余\s*)?<\/b>/, `${label} emitted empty bold reading: ${html}`);
  assert.doesNotMatch(text, /(?:^|\s)(?:上次)?(?:剩余|余)\s*(?:$|·|整轮)/, `${label} emitted blank remaining reading: ${text}`);
  assert.doesNotMatch(text, /(?:^|\s)(?:原报)?已用\s*(?:$|·)/, `${label} emitted blank used reading: ${text}`);
}

function makeBoundaryFixture(now) {
  const iso = delta => new Date(now + delta).toISOString();
  const id = { status: "verified", accountKey: "a".repeat(10), orgKey: "b".repeat(10), plan: "max", tier: "x20" };
  const header = {
    provider: "claude", schemaVersion: 3, methodVersion: "claude.capacity.v1",
    mode: "as_of", generatedAt: iso(0), recordedThrough: iso(0),
  };
  const renderPool = pool => {
    const row = { accountKey: "a".repeat(64), identityMap: id, label: "个人", quota: { status: "observed", pools: [pool] } };
    const overview = { accountScope: row.accountKey, capacityMethod: header.methodVersion, accountModels: [row] };
    return renderForecastAccounts(overview, [{ row, doc: { ...header, account: id, pools: [pool], basisText: "说明" } }]);
  };
  return { iso, renderPool };
}

test("boundary: active pool with remainingPercent: null never outputs literal null or empty reading", () => {
  const now = Date.parse("2026-12-24T12:00:00Z");
  const { iso, renderPool } = makeBoundaryFixture(now);
  const { claudePoolRow } = loadProvidersClaudeHelpers(now);
  const summary = { collectorState: "watching", replayPending: false };

  for (const remainingPercent of [null, 150, -5]) {
    const pool = {
      limitScope: "five_hour", windowKey: "limit:session", source: "claude_config_cache",
      isActive: true, state: "observed", observedAt: iso(-5000), resetsAt: iso(3600000),
      percent: 50, usedPercent: 50, fullPercent: 100, remainingPercent, capacityState: "active",
    };
    const forecastHtml = renderPool(pool);
    assertNoBrokenQuotaHtml(forecastHtml, `poolCard active remainingPercent=${remainingPercent}`);
    assert.match(forecastHtml, /data-phase="unavailable"/);
    assert.match(forecastHtml, /<b>未报告<\/b>/);
    assert.match(plain(forecastHtml), /原报已用 50%/);
    assert.doesNotMatch(plain(forecastHtml), /剩余 /);

    const rowHtml = claudePoolRow(pool, summary);
    assertNoBrokenQuotaHtml(rowHtml, `claudePoolRow active remainingPercent=${remainingPercent}`);
    assert.doesNotMatch(rowHtml, /<b>余 /);
    assert.match(plain(rowHtml), /暂无余量读数 · 原报 50%/);
  }
});

test("boundary: stale pool with lastObservedRemainingPercent: 150 never outputs literal null or empty reading", () => {
  const now = Date.parse("2026-12-24T12:00:00Z");
  const { iso, renderPool } = makeBoundaryFixture(now);
  const { claudePoolRow } = loadProvidersClaudeHelpers(now);
  const summary = { collectorState: "watching", replayPending: false };

  const stalePool = {
    limitScope: "five_hour", windowKey: "limit:session", source: "claude_config_cache",
    isActive: true, state: "observed", observedAt: iso(-5000), resetsAt: iso(3600000),
    percent: null, usedPercent: null, fullPercent: null,
    remainingPercent: null, lastObservedRemainingPercent: 150, capacityState: "stale",
  };
  const forecastHtml = renderPool(stalePool);
  assertNoBrokenQuotaHtml(forecastHtml, "poolCard stale lastObservedRemainingPercent=150");
  assert.match(forecastHtml, /data-phase="unavailable"/);
  assert.match(forecastHtml, /<b>未报告<\/b>/);
  assert.match(plain(forecastHtml), /已用未报告/);
  assert.doesNotMatch(plain(forecastHtml), /上次剩余/);

  const rowHtml = claudePoolRow(stalePool, summary);
  assertNoBrokenQuotaHtml(rowHtml, "claudePoolRow stale lastObservedRemainingPercent=150");
  assert.doesNotMatch(plain(rowHtml), /上次余/);
  assert.match(plain(rowHtml), /暂无余量读数 · 已用未报告/);

  const staleWithUsed = { ...stalePool, percent: 50, usedPercent: 50 };
  const rowWithUsedHtml = claudePoolRow(staleWithUsed, summary);
  assertNoBrokenQuotaHtml(rowWithUsedHtml, "claudePoolRow stale lastObservedRemainingPercent=150 with percent=50");
  assert.doesNotMatch(plain(rowWithUsedHtml), /上次余/);
  assert.match(plain(rowWithUsedHtml), /暂无余量读数 · 原报 50%/);
});

test("boundary: figure off with left: -5 stays off instead of converting to last with null", () => {
  const now = Date.parse("2026-12-24T12:00:00Z");
  const { iso, renderPool } = makeBoundaryFixture(now);
  const { claudePoolRow } = loadProvidersClaudeHelpers(now);
  const summary = { collectorState: "watching", replayPending: false };

  const offNegative = {
    limitScope: "five_hour", windowKey: "limit:session", source: "claude_config_cache",
    figure: { id: "claude.personal.5h", state: "off", left: -5, readAt: iso(-5000), resetsAt: iso(3600000) },
  };
  const forecastHtml = renderPool(offNegative);
  assertNoBrokenQuotaHtml(forecastHtml, "figureCard off left=-5");
  assert.match(forecastHtml, /data-phase="off"/);
  assert.match(plain(forecastHtml), /该池未生效/);
  assert.doesNotMatch(plain(forecastHtml), /上次|已用/);

  const rowHtml = claudePoolRow(offNegative, summary);
  assertNoBrokenQuotaHtml(rowHtml, "claudePoolRow figure off left=-5");
  assert.match(plain(rowHtml), /该池未生效/);
  assert.doesNotMatch(plain(rowHtml), /上次|已用/);

  // Real 0% remaining with state: "off" still preserves usage (distinguished from < 0 / null).
  const offZero = {
    ...offNegative,
    figure: { id: "claude.personal.5h", state: "off", left: 0, readAt: iso(-5000), resetsAt: iso(3600000) },
  };
  const forecastZero = renderPool(offZero);
  assertNoBrokenQuotaHtml(forecastZero, "figureCard off left=0");
  assert.match(forecastZero, /data-phase="stale"/);
  assert.match(plain(forecastZero), /上次 0% .* 已用 100%/);

  const rowZero = claudePoolRow(offZero, summary);
  assertNoBrokenQuotaHtml(rowZero, "claudePoolRow figure off left=0");
  assert.match(plain(rowZero), /上次 0% .* 已用 100%/);
});

test("boundary: figure current with left: null or out-of-range never outputs literal null or empty reading", () => {
  const now = Date.parse("2026-12-24T12:00:00Z");
  const { iso, renderPool } = makeBoundaryFixture(now);
  const { claudePoolRow } = loadProvidersClaudeHelpers(now);
  const summary = { collectorState: "watching", replayPending: false };

  for (const [state, left] of [["current", null], ["current", -5], ["current", 150], ["last", null], ["idle", null]]) {
    const pool = {
      limitScope: "five_hour", windowKey: "limit:session", source: "claude_config_cache",
      figure: { id: "claude.personal.5h", state, left, readAt: iso(-5000), resetsAt: iso(3600000) },
    };
    const forecastHtml = renderPool(pool);
    assertNoBrokenQuotaHtml(forecastHtml, `figureCard ${state} left=${left}`);
    assert.match(forecastHtml, /data-phase="none"/);
    assert.match(forecastHtml, /<b>暂无读数<\/b>/);
    assert.match(plain(forecastHtml), /已用未报告/);
    assert.doesNotMatch(plain(forecastHtml), /剩余/);

    const rowHtml = claudePoolRow(pool, summary);
    assertNoBrokenQuotaHtml(rowHtml, `claudePoolRow figure ${state} left=${left}`);
    assert.doesNotMatch(rowHtml, /<b>余 /);
    assert.match(plain(rowHtml), /暂无读数 · 已用未报告/);
  }
});

// ---------------------------------------------------------------------------
// 2. providers.js formatRelative future timestamps
// ---------------------------------------------------------------------------

test("providers.js formatRelative does not mislabel future timestamps as 刚刚", () => {
  const now = Date.parse("2026-12-24T12:00:00Z");
  const iso = delta => new Date(now + delta).toISOString();
  const { formatRelative } = loadProvidersClaudeHelpers(now);

  assert.equal(formatRelative(iso(10_000)), "10 秒后");
  assert.equal(formatRelative(iso(59_800)), "1 分钟后");
  assert.equal(formatRelative(iso(120_000)), "2 分钟后");
  assert.equal(formatRelative(iso(7_200_000)), "2 小时后");
  assert.equal(formatRelative(iso(172_800_000)), "2 天后");
  assert.notEqual(formatRelative(iso(500)), "刚刚");

  assert.equal(formatRelative(iso(0)), "刚刚");
  assert.equal(formatRelative(iso(-30_000)), "刚刚");
  assert.equal(formatRelative(iso(-120_000)), "2 分钟前");
  assert.equal(formatRelative(iso(-7_200_000)), "2 小时前");
  assert.equal(formatRelative(iso(-5_390_000)), "1 小时前");
  assert.equal(formatRelative(iso(-172_800_000)), "2 天前");
  assert.equal(formatRelative(""), "未知");
  assert.equal(formatRelative("not-a-date"), "未知");
});

// ---------------------------------------------------------------------------
// 3. B2 frontend hide-data guard (percent > 0 never labeled 未生效)
// ---------------------------------------------------------------------------

test("providers.js never hides or labels a Claude pool 未生效 when percent > 0", () => {
  const now = Date.parse("2026-12-24T12:00:00Z");
  const iso = delta => new Date(now + delta).toISOString();
  const { claudePoolRow, settleClaudePools } = loadProvidersClaudeHelpers(now);
  const summary = { collectorState: "watching", replayPending: false };

  // Backend active pool carrying upstream isActive: false with real usage 19.8%.
  const activeFalse = {
    limitScope: "weekly_scoped",
    scopeModel: "Fable",
    windowKey: "limit:weekly_scoped:fable",
    source: "claude_config_cache",
    state: "observed",
    isActive: false,
    capacityState: "active",
    fullPercent: 100,
    percent: 19.8,
    usedPercent: 19.8,
    remainingPercent: 80.2,
    observedAt: iso(-5000),
    resetsAt: iso(86_400_000),
  };
  const activeRow = plain(claudePoolRow(activeFalse, summary));
  assert.match(activeRow, /余 80\.2% · 已用 19\.8%/);
  assert.doesNotMatch(activeRow, /未生效/);

  // Legacy/cached inactive-state payload that still has percent > 0.
  const inactiveUsed = {
    ...activeFalse,
    state: "inactive",
    capacityState: "inactive",
    capacityDetail: "此池未生效",
    fullPercent: null,
    remainingPercent: null,
  };
  const fallbackRow = plain(claudePoolRow(inactiveUsed, summary));
  assert.match(fallbackRow, /80\.2%/);
  assert.match(fallbackRow, /19\.8%/);
  assert.doesNotMatch(fallbackRow, /未生效/);

  // settleClaudePools keeps a pool with percent > 0 instead of deleting it.
  const account = {
    accountKey: "acct-fable",
    identityMap: { status: "verified", orgKey: "o", plan: "max", tier: "x20" },
    quota: { status: "observed", pools: [activeFalse] },
  };
  settleClaudePools(account, iso(0));
  const settled = settleClaudePools(
    { ...account, quota: { status: "observed", pools: [inactiveUsed] } },
    iso(5000),
  );
  assert.equal(settled.length, 1);
  assert.doesNotMatch(plain(claudePoolRow(settled[0], summary)), /未生效/);

  // Truly unused inactive pool (percent === 0) still reports 未生效.
  const unusedInactive = {
    ...inactiveUsed,
    percent: 0,
    usedPercent: 0,
  };
  assert.match(plain(claudePoolRow(unusedInactive, summary)), /未生效/);
  assert.match(plain(claudePoolRow({ ...inactiveUsed, percent: 0 }, summary)), /未生效 · 原报 0%/);
  assert.match(plain(claudePoolRow({ ...inactiveUsed, percent: null }, summary)), /上次余 80\.2% · 已用 19\.8%/);
  const figure = { state: "off", left: 80.2, readAt: iso(-5000), resetsAt: iso(86_400_000) };
  assert.match(plain(claudePoolRow({ ...inactiveUsed, figure }, summary)), /上次 80\.2% .* 已用 19\.8%/);
});

test("claude-forecast.js accepts active pool with isActive: false when percent > 0 and never renders 未生效", () => {
  const now = Date.parse("2026-12-24T12:00:00Z");
  const iso = delta => new Date(now + delta).toISOString();
  const id = { status: "verified", accountKey: "a".repeat(10), orgKey: "b".repeat(10), plan: "max", tier: "x20" };
  const header = {
    provider: "claude", schemaVersion: 3, methodVersion: "claude.capacity.v1",
    mode: "as_of", generatedAt: iso(0), recordedThrough: iso(0),
  };

  const pool = {
    limitScope: "weekly_scoped",
    scopeModel: "Fable",
    windowKey: "limit:weekly_scoped:fable",
    source: "claude_config_cache",
    state: "observed",
    isActive: false,
    observedAt: iso(-5000),
    resetsAt: iso(86_400_000),
    percent: 19.8,
    usedPercent: 19.8,
    fullPercent: 100,
    remainingPercent: 80.2,
    capacityState: "active",
  };
  const row = { accountKey: "a".repeat(64), identityMap: id, label: "个人", quota: { status: "observed", pools: [pool] } };
  const overview = { accountScope: row.accountKey, capacityMethod: header.methodVersion, accountModels: [row] };
  const doc = { ...header, account: id, pools: [structuredClone(pool)], basisText: "说明" };

  const resolved = resolveForecast(overview, doc, now);
  assert.equal(resolved[0].error, undefined, resolved[0].error);
  assert.ok(resolved[0].doc);
  const rendered = plain(renderForecastAccounts(overview, resolved));
  assert.match(rendered, /剩余 80\.2%/);
  assert.match(rendered, /已用 19\.8%/);
  assert.doesNotMatch(rendered, /未生效|未核实本轮额度读数/);

  // Inactive-marked pool with percent > 0 also refuses to label 未生效.
  const inactiveUsed = {
    ...pool,
    capacityState: "inactive",
    capacityDetail: "此池未生效",
    fullPercent: null,
    remainingPercent: null,
  };
  const row2 = { ...row, quota: { status: "observed", pools: [inactiveUsed] } };
  const ov2 = { ...overview, accountModels: [row2] };
  const doc2 = { ...doc, pools: [structuredClone(inactiveUsed)] };
  const rendered2 = plain(renderForecastAccounts(ov2, resolveForecast(ov2, doc2, now)));
  assert.match(rendered2, /80\.2%/);
  assert.doesNotMatch(rendered2, /未生效/);
  const card = changes => plain(renderForecastAccounts(ov2, [{
    row: row2, doc: { ...doc2, pools: [{ ...inactiveUsed, ...changes }] },
  }]));
  assert.match(card({ percent: 0 }), /此池未生效 原报已用 0%/);
  assert.match(card({ usedPercent: 0 }), /上次剩余 80\.2% 已用 19\.8%/);
  assert.match(card({ figure: { state: "off", left: 80.2, readAt: iso(-5000) } }), /上次 80\.2% .* 已用 19\.8%/);
});

// ---------------------------------------------------------------------------
// 4. Narrow-window ordering, crowding, and OpenAI summary focus CSS
// ---------------------------------------------------------------------------

test("variants/v4/variant.css removes narrow DeepSeek order: -1 and gemini-4-neon ellipsis without altering desktop or 2x2 red line", () => {
  assert.doesNotMatch(v4Css, /\.v4-col\[data-brand="deepseek"\]\s*\{[^}]*order\s*:\s*-1/i);
  assert.doesNotMatch(v4Css, /\[data-model-id="gemini-4-neon"\]\s*\.ts-hero-status\s*\{[^}]*text-overflow\s*:\s*ellipsis/i);
  // Desktop >= 920px stays 4 columns; narrow < 920px stays single-column (no unauthorized 2x2).
  assert.match(v4Css, /@container\s+v4-hero\s*\(\s*width\s*<\s*920px\s*\)\s*\{\s*&\s*\.v4-matrix\s*\{\s*grid-template-columns:\s*minmax\(0,\s*1fr\)/);
});

test("narrow-window crowding fixes cover ov-r1b (860-1100px), Anthropic pools (<460px), Google cqi, and DeepSeek 4.4em", () => {
  // ov-r1b in variants/v2/variant.css
  assert.match(v2Css, /@container\s+v2-usage\s*\(\s*560px\s*<=\s*width\s*<\s*980px\s*\)/);
  assert.match(v2Css, /\.ts-usage-card\s+\.ts-usage-value\s*\{[^}]*clamp\(17px,\s*14\.5cqi,\s*26px\)/);
  assert.match(v2Css, /@container\s+v2-period\s*\(\s*width\s*<\s*164px\s*\)/);

  // Anthropic v3 pools, Google v3 cqi, and DeepSeek 4.4em overrides in providers.css (without touching v3 or deepseek.css)
  assert.match(providersCss, /@container\s+v3pools\s*\(\s*inline-size\s*<\s*460px\s*\)/);
  assert.match(providersCss, /#google-view\[data-slot-variant-google="v3"\]\s+#gg-r1a[^{]*\.balance-primary\s*\{[^}]*cqi/);
  assert.match(providersCss, /#deepseek-view\s+\.ds-lane\s*\{[^}]*4\.4em/);
});

test("OpenAI collapsed summary stays in Tab order and preserves focus in providers.css and providers.js", () => {
  // No visibility: hidden or display: none stripping focusability from collapsed summary during readout.
  const quotaHide = providersCss.match(/:is\(#quota-trend,\s*#realtime\)\s+\.chart-context:has\(>\s*\.plot-readout:not\(\[hidden\]\)\)\s*>\s*\.oa-disclosure:not\(\[open\]\)\s*\{[^}]*\}/)?.[0] ?? "";
  assert.ok(quotaHide, "shared collapsed disclosure rule missing");
  assert.match(quotaHide, /display:\s*block\s*!important/);
  assert.match(quotaHide, /opacity:\s*0/);
  assert.match(quotaHide, /pointer-events:\s*none/);
  assert.doesNotMatch(quotaHide, /visibility:\s*hidden|display:\s*none/);
  assert.doesNotMatch(providersCss, /#realtime\s+\.chart-context:has\(>\s*\.plot-readout:not\(\[hidden\]\)\)\s*>\s*\.oa-disclosure:not\(\[open\]\)\s*\{\s*display:\s*none/);
  assert.match(providersCss, /oa-disclosure:not\(\[open\]\):has\(>\s*summary:focus-visible\)\s*\{[^}]*opacity:\s*1/);
  // Focusing the summary dispatches Escape on its chart to clear any pinned reading.
  assert.match(providersSrc, /#quota-history-summary[\s\S]*#history-summary/);
});

// ---------------------------------------------------------------------------
// 5. Light-theme WCAG AA contrast & v2 hidden overview fallback
// ---------------------------------------------------------------------------

test("light theme raises subagent-reason and supplier-plot-series[data-series=2] to WCAG AA (>= 4.5:1)", () => {
  assert.match(stylesCss, /\.subagent-entry\s+\.subagent-reason\s*\{\s*color:\s*var\(--sem-warn-text\);/);
  const lightBlock = stylesCss.match(/:root\[data-theme="light"\]\s*\{[\s\S]*?\n\}/)?.[0] ?? "";
  const warnHex = lightBlock.match(/--sem-warn-text:\s*(#[0-9a-fA-F]{3,6})/)?.[1];
  const model4Hex = lightBlock.match(/--model-4:\s*(#[0-9a-fA-F]{3,6})/)?.[1];
  const elevatedHex = lightBlock.match(/--bg-elevated:\s*(#[0-9a-fA-F]{3,6})/)?.[1];
  assert.ok(warnHex && model4Hex && elevatedHex);

  // Verify subagent-reason contrast on white card and elevated bg.
  assert.ok(contrastRatio(hexToRgb(warnHex), [255, 255, 255]) >= 4.5);
  assert.ok(contrastRatio(hexToRgb(warnHex), hexToRgb(elevatedHex)) >= 4.5);

  // Verify light-theme override for series 2 in t3-dashboard.css and compute its exact mixed contrast.
  const mixMatch = t3Css.match(/:root\[data-theme="light"\]\s+:is\(#google-view,\s*#anthropic-view\)\s+\.supplier-plot-series\[data-series="2"\]\s*\{[^}]*color-mix\(in\s+srgb,\s*var\(--model-4\)\s+(\d+)%,\s*black\)/);
  assert.ok(mixMatch, "missing light-theme WCAG AA color-mix override for series 2");
  const pct = Number(mixMatch[1]) / 100;
  const mixedRgb = hexToRgb(model4Hex).map(c => c * pct);
  assert.ok(contrastRatio(mixedRgb, [255, 255, 255]) >= 4.5, `series 2 white contrast < 4.5 (${contrastRatio(mixedRgb, [255, 255, 255]).toFixed(2)})`);
  assert.ok(contrastRatio(mixedRgb, hexToRgb(elevatedHex)) >= 4.5, `series 2 plot bg contrast < 4.5 (${contrastRatio(mixedRgb, hexToRgb(elevatedHex)).toFixed(2)})`);
});

test("variants/v2/variant.css pairs interactivity: inert with visibility: hidden on hidden overview zones", () => {
  const clean = v2Css.replace(/\/\*[\s\S]*?\*\//g, "");
  for (const selector of [
    'html[data-ui-variant="v2"] body[data-provider="overview"] :is(#dashboard-nav, #nav-toggle)',
    'html[data-ui-variant="v2"] #overview-dashboard > .glance-below',
  ]) {
    const start = clean.indexOf(selector + " {");
    assert.ok(start >= 0, `missing rule ${selector}`);
    const block = clean.slice(start, clean.indexOf("\n}", start));
    assert.match(block, /interactivity:\s*inert;/);
    assert.match(block, /visibility:\s*hidden;/);
  }
});

// ---------------------------------------------------------------------------
// 6. Tab switch: no 读取中 flicker & mid-card scroll reset
// ---------------------------------------------------------------------------

test("providers.js applyProvider avoids flashing 读取中 on cached tab switches and resets mid-card scroll cleanly", () => {
  const switchSrc = providersSrc.slice(
    providersSrc.indexOf("function syncSourceStatus("),
    providersSrc.indexOf("function initializeProviderSwitch("),
  );
  const freshnessWrites = [];
  const scrolls = [];
  const nodes = new Map();
  const makeNode = id => {
    let text = "";
    return {
      id,
      hidden: false,
      dataset: {},
      attributes: {},
      options: [],
      className: "",
      classList: { toggle() {} },
      lastElementChild: { textContent: "" },
      get textContent() { return text; },
      set textContent(v) {
        text = String(v);
        if (id === "#provider-freshness") freshnessWrites.push(text);
      },
      get selectedOptions() {
        return [this.options.find(o => o.value === this.value) || { textContent: "四家总览" }];
      },
      replaceChildren(...items) { this.options = items; },
      setAttribute(k, v) { this.attributes[k] = String(v); },
      removeAttribute(k) { delete this.attributes[k]; },
      querySelector(sel) {
        if (sel === "#realtime" || sel === '[data-slot="r2b"]') {
          // Fold bottom at y = 900 in document coordinates (bottom + scrollY === 900).
          return { getBoundingClientRect: () => ({ bottom: 900 - win.scrollY }) };
        }
        return null;
      },
    };
  };
  const $ = sel => {
    if (!nodes.has(sel)) nodes.set(sel, makeNode(sel));
    return nodes.get(sel);
  };
  const win = {
    scrollY: 0,
    innerHeight: 900,
    scrollTo(opts) {
      scrolls.push({ ...opts }); // Compare the full options in this realm, across the VM boundary.
      win.scrollY = opts.top;
    },
    dispatchEvent() {},
  };
  const doc = {
    body: { dataset: {} },
    title: "",
    documentElement: { scrollHeight: 2400 },
    getElementById: id => $("#" + id),
    querySelectorAll: () => [],
  };
  const header = { asOf: "2026-12-24T12:00:00Z", refreshState: "ready", coverage: "complete" };
  const store = {
    header: () => header,
    outcome: () => ({ status: "accepted" }),
    bumpSelection: () => 1,
    selection: () => 1,
    request: () => {},
  };

  const sandbox = {
    $,
    document: doc,
    window: win,
    Event,
    Option: class { constructor(textContent, value) { this.textContent = textContent; this.value = value; } },
    performance: { now: () => 10 },
    clearTimeout() {},
    requestAnimationFrame() {},
    queueMicrotask() {},
    suppliers: {
      overview: { name: "总览", ledger: "overview", source: "四家总览" },
      openai: { name: "OpenAI", ledger: "codex", source: "Codex 账本" },
      anthropic: { name: "Anthropic", ledger: "claude", source: "Claude 账本" },
      deepseek: { name: "DeepSeek", ledger: "deepseek", source: "五路用量" },
      google: { name: "Google", ledger: "t3", source: "T3 记录" },
    },
    providerState: { provider: "codex", supplier: "openai", claudeOverview: null, claudeError: null, claudeRequest: 0 },
    activeGlanceView: null,
    pageFigures: { current: null },
    glanceScroll: new Map(),
    clampedGlanceScroll: null,
    glanceViews: new Map(),
    glanceStore: store,
    glanceShell: { markSwitching() {}, clearSwitching() {} },
    t3Dashboard: { setActive() {} },
    overviewRoute: "/api/v1/overview/bootstrap",
    formatClock: () => "12:00",
    claudeReplaying: () => false,
    renderForecast() {},
    writeProviderPreference() {},
    writeViewSession() {},
    syncGlanceAlignment() {},
    syncOverviewStatus() {
      const el = $("#provider-freshness");
      if (el.textContent !== "12:00") el.textContent = "12:00";
    },
    stopOpeningCheck() {},
    refreshClaude() {},
    openForecast() {},
    refreshLedgerChange() {},
    revalidateGlance() {},
    endClaudeLook() {},
    readsOverview: id => ["overview", "openai", "deepseek"].includes(id),
  };

  const applyProvider = runInNewContext(`${switchSrc}\napplyProvider`, sandbox);

  // Initial mount on overview (scrollY = 0): no 读取中, no scrollTo.
  applyProvider("overview", { persist: false });
  assert.ok(!freshnessWrites.includes("读取中"), `overview mount flashed 读取中: ${JSON.stringify(freshnessWrites)}`);
  assert.equal(scrolls.length, 0);

  // Switch to anthropic & deepseek & google with cached quota/overview headers: never flashes 读取中.
  freshnessWrites.length = 0;
  applyProvider("anthropic", { persist: false });
  applyProvider("deepseek", { persist: false });
  applyProvider("google", { persist: false });
  applyProvider("overview", { persist: false });
  assert.ok(!freshnessWrites.includes("读取中"), `cached tab switch flashed 读取中: ${JSON.stringify(freshnessWrites)}`);

  // Mid-card scroll (scrollY = 320 <= fold 900): switching tabs resets scroll to top 0.
  scrolls.length = 0;
  win.scrollY = 320;
  applyProvider("anthropic", { persist: false });
  assert.deepEqual(scrolls, [{ top: 0, behavior: "instant" }]);
  assert.equal(win.scrollY, 0);

  // Already at top (scrollY = 0): switching does not call scrollTo.
  scrolls.length = 0;
  applyProvider("overview", { persist: false });
  assert.equal(scrolls.length, 0);

  // Below-fold deep scroll (scrollY = 1200 > fold 900): preserves deep scroll memory.
  scrolls.length = 0;
  win.scrollY = 1200;
  applyProvider("anthropic", { persist: false });
  assert.deepEqual(scrolls, [{ top: 1200, behavior: "instant" }]);
  assert.equal(win.scrollY, 1200);

  // Cold switch to Google/T3 without cached quota header or ready T3 state resets freshness instead of keeping stale overview clock.
  win.scrollY = 0;
  applyProvider("overview", { persist: false });
  assert.equal($("#provider-freshness").textContent, "12:00");
  store.header = () => null;
  store.outcome = () => null;
  $("#t3-dashboard").dataset.state = "loading";
  applyProvider("google", { persist: false });
  assert.equal($("#provider-freshness").textContent, "读取中");

  // Ready T3 state keeps its own timestamp rather than overwriting with 读取中.
  $("#provider-freshness").textContent = "用量 11:55";
  $("#t3-dashboard").dataset.state = "ready";
  applyProvider("all", { persist: false });
  assert.equal($("#provider-freshness").textContent, "用量 11:55");
});
