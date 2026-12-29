import assert from "node:assert/strict";
import test from "node:test";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import { createConversions, createQuotaFigures } from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import { slots } from "../../src/TokenScope.App/wwwroot/variants/v3/index.js";
import { MockElement } from "./helpers/capacity-harness.mjs";

const scope = { bootId: "provider-spec", scopeEpoch: 1 };
const asOf = "2026-12-27T10:00:00Z", observedAt = "2026-12-27T09:59:00Z", resetsAt = "2026-12-27T12:34:00Z";
const opus = "claude-opus-5-6", fable = "claude-fable-5-2", neon = "gemini-4-neon";
const interval = { value: 100, low90: 80, high90: 125 };
const model = (modelId, leftTokens) => ({
  modelId, leftTokens, roundTokens: 10000, confidenceTier: "T2", basisCode: "pool_extrapolated",
  priceTier: "exact_official", multiplierBeta: 1, roundUsd: interval, leftUsd: 40,
  usdPerMillion: 2, relativeHalfWidth90: 0.225,
});
const pool = (figureId, models, overrides) => ({
  figureId, slot: figureId.split(".")[figureId.startsWith("claude.") ? 1 : 0],
  observedAt, resetsAt, remainingPercent: 40, windowMinutes: figureId.endsWith(".5h") ? 300 : 10080,
  poolConfidenceTier: "T1", poolRoundUsd: interval, sharing: "exclusive_scenarios", models, ...overrides,
});
const figure = p => ({
  id: p.figureId, provider: p.slot.startsWith("google") ? "google" : "anthropic",
  slot: p.slot.startsWith("google") ? "gemini" : p.slot, account: "private-" + p.slot, minutes: p.windowMinutes,
  left: p.remainingPercent, readAt: p.observedAt, resetsAt: p.resetsAt, staleAt: "2026-12-27T10:14:00Z",
});

// Mount the registered provider slots with real figure, conversion and card code. No charts or network.
function page(t, provider, pools, instances = []) {
  t.mock.method(Date, "now", () => Date.parse(asOf));
  const figures = createQuotaFigures({ setTimer: () => 0, clearTimer() {} });
  figures.take(pools.map(figure));
  const conversions = createConversions({ figures, fence: () => scope });
  const legacy = {
    openai: {}, anthropic: { accounts: [{ slot: "personal", windowScope: "weekly_all", remainingPercent: 40,
      observedAt, resetsAt, models: [model(opus, 9876)] }] },
    google: { windows: [{ windowKind: "7d", remainingPercent: 40, observedAt, resetsAt, leftTokens: 9876, roundTokens: 10000 }] },
  };
  const take = next => conversions.take({ ...legacy, forecastProviders: [provider],
    forecasts: next && [{ ...scope, asOf, provider, schemaVersion: 4, methodVersion: "unified-bayesian-v1", pools: next }] });
  take(pools);
  const root = new MockElement(), bodies = [];
  const put = (parent, selector, el = new MockElement()) => {
    parent.selectors.set(selector, [el]);
    return el;
  };
  put(root, ".v3-ledger[data-v3-ledger]");
  for (const suffix of ["a", "b"]) {
    const part = put(root, (provider === "claude" ? "#an-r1" : "#gg-r1") + suffix);
    put(part, ".card-head");
    bodies.push(put(part, ".glance-body"));
  }
  const ctx = {
    cards, figures, conversions, tz: "UTC", api: () => assert.fail("unexpected request"),
    schemeB: { header: { asOf }, accounts: ["personal", "school"].map(slot =>
      ({ slot, state: "ready", scopeKey: "private-" + slot, exact48h: 741, pools: [] })) },
    agObs: { instances, header: { asOf, coverage: "complete" } },
    panel: { header: { asOf }, models: [{ provider: "google", model: "usage-only", exact: 742 }] },
  };
  const view = (provider === "claude" ? slots.anthropicView : slots.googleView)(root, ctx);
  t.after(() => { view.dispose(); figures.dispose(); });
  view.render();
  return { figures, take, legacy: () => conversions.take(legacy), html(i = 0) {
    view.refreshEstimates();
    return bodies[i].innerHTML;
  } };
}

const visible = html => html.replace(/<[^>]+>/g, " ").replace(/\s+/g, " ").trim();
const modelCards = (html, modelId) => [...html.matchAll(/<article\b[^>]*>[^]*?<\/article>/g)]
  .filter(([item]) => item.includes(`data-model-id="${modelId}"`)).map(([item]) => visible(item));
const card = (html, modelId) => modelCards(html, modelId)[0] ?? "";

test("Claude cards keep school, personal, and the limiting scoped model separate", t => {
  const week = pool("claude.personal.7d", [model(opus, 1111), model(fable, 1112), model("model-3", 1113)]);
  const own = pool("claude.personal.7d.scoped-fable", [model(fable, 2222)], { remainingPercent: 20 });
  const school = pool("claude.school.5h", [model(opus, 3333)]);
  const { html, take, legacy } = page(t, "claude", [week, own, school]);
  assert.match(card(html(), opus), /3,333/);
  assert.doesNotMatch(html(), /1,111|2,222|private-/);
  assert.match(card(html(1), opus), /1,111/);
  assert.match(card(html(1), fable), /2,222/);
  assert.match(visible(html(1)), /model-3.*1,113.*\$40 \/ \$100 \$80–\$125/);
  assert.match(visible(html(1)), /按共享额度推算.*按共享额度和 API 标价推算/);
  assert.match(visible(html(1)), /折合 API 价.*90%/);
  assert.match(visible(html(1)), /只用这个模型.*Opus 5\.6 按.*Fable 5\.2 按.*model-3 按/);
  assert.match(visible(html(1)), /今日.*近 48 小时.*741/);
  assert.doesNotMatch(html(1), /9,876|3,333|private-/);
  take([week, { ...own, models: [model("model-2", 678)] }]);
  assert.doesNotMatch(card(html(1), fable), /预计剩余 Token|1,112|2,222/);
  assert.match(card(html(1), fable), /20%.*模型暂无/);
  assert.doesNotMatch(card(html(1), fable), /额度算/, "what is not converted has no basis");
  legacy();
  assert.match(card(html(1), opus), /9,876/);
});

test("Claude uses the active short window or tighter scoped limit and keeps the week in the list", t => {
  const week = pool("claude.personal.7d", [model(opus, 1234)]);
  const session = pool("claude.personal.5h", [model(opus, 2345), model(fable, 2346)]);
  const own = pool("claude.personal.7d.scoped-opus", [model(opus, 3456)], { remainingPercent: 18 });
  const { html, take } = page(t, "claude", [session, week, own]);
  assert.match(card(html(1), opus), /3,456.*Opus 7 天额度/);
  assert.match(card(html(1), fable), /2,346.*个人共用 5 小时.*按共用额度算/);
  assert.match(visible(html(1)), /7 天额度.*1,234/);
  assert.match(visible(html(1)), /各行不能相加/);
  take([week, { ...session, remainingPercent: 25 }, own]);
  assert.doesNotMatch(html(1), /2,345|2,346/);
  assert.match(card(html(1), fable), /40%.*暂无换算/);
});

test("Google uses each public Gemini slot and window without binding a guessed instance", t => {
  const instances = [71, 26].map((remainingPercent, i) => ({
    instanceKey: "private-" + i, state: "ready", pools: [{ poolKey: "secret", groupName: "Gemini Models",
      windowSeconds: 18000, current: { remainingPercent, checkedAt: observedAt, resetAt: resetsAt } }],
  }));
  const { html } = page(t, "google", [
    pool("google-2.gemini.5h", [model(neon, 4444)]),
    pool("google.gemini.7d", [model("gemini-4-neon-high", 5555)]),
    pool("google.gemini.5h", [model(neon, 6666), model("model-1", 6777)]),
  ], instances);
  const main = visible(html()), native = visible(html(1));
  assert.match(main, /usage-only.*已用 Token.*742/);
  const [week, session, other] = modelCards(html(), neon);
  assert.match(week, /Gemini 4 Neon.*7 天.*40%.*模型暂无/);
  assert.doesNotMatch(week, /5,555|预计剩余 Token/);
  assert.match(session, /Gemini 4 Neon.*5 小时.*6,666/);
  assert.match(other, /Gemini 4 Neon.*5 小时.*4,444/);
  assert.match(main, /实例 2.*5 小时.*4,444/);
  assert.match(main, /Gemini 4 Neon · High.*5,555/);
  assert.match(main, /model-1.*6,777/);
  assert.match(main, /额度不能相加/);
  assert.doesNotMatch(main, /9,876/);
  assert.match(native, /不能确认哪个实例/);
  assert.match(native, /实例 1.*71%.*12:34.*实例 2.*26%.*12:34/);
  assert.doesNotMatch(html(1), /40%|4,444|5,555|6,666|secret|private-/);
});

test("official-only and pool-only replace quotes, preserve true zero, and never reuse legacy prices", t => {
  const week = pool("google.gemini.7d", [model(neon, 0)]);
  const { html, take, legacy } = page(t, "google", [week]);
  assert.match(card(html(), neon), /预计剩余 Token.*0.*整轮/);
  take([{ ...week, models: [] }]);
  assert.doesNotMatch(card(html(), neon), /预计剩余 Token/);
  assert.match(visible(html()), /40%.*90%.*\$100/);
  take([{ ...week, models: [], poolRoundUsd: null, poolConfidenceTier: "T4", unavailableReason: "insufficient_initial_evidence" }]);
  assert.match(visible(html()), /40%.*数据还不够，稍后换算/);
  assert.doesNotMatch(html(), /9,876|\$100|预计剩余 Token|换算中/);
  take([]);
  assert.match(visible(html()), /40%.*暂无换算/);
  assert.doesNotMatch(html(), /9,876|预计剩余 Token/);
  legacy();
  assert.match(visible(html()), /预计剩余 Token.*9,876/);
  assert.doesNotMatch(visible(html()), /额度预估/);
});

test("a failed refresh identifies the old basis, then an account switch clears it", t => {
  const week = pool("claude.personal.7d", [model(opus, 4321)]);
  const { html, take, figures } = page(t, "claude", [week]);
  assert.match(card(html(1), opus), /4,321/);
  const next = { ...figure(week), left: 36, readAt: asOf };
  figures.take([next]);
  take(null);
  const previous = card(html(1), opus);
  assert.match(previous, /上次预估/);
  assert.match(previous, /40%/);
  assert.match(previous, /09:59/);
  assert.match(previous, /4,321/);
  assert.match(visible(html(1)), /36%/);
  // Only the account changes. The new figure must be accepted with the same timestamp and percentage.
  figures.take([{ ...next, account: "changed" }]);
  assert.equal(figures.get(next.id).account, "changed");
  assert.match(card(html(1), opus), /36%/);
  assert.doesNotMatch(html(1), /上次预估|4,321|9,876/);
  take([{ ...week, remainingPercent: next.left, observedAt: next.readAt, models: [model(opus, 2468)] }]);
  assert.match(card(html(1), opus), /2,468/);
  assert.doesNotMatch(html(1), /上次预估|4,321|9,876/);
});
