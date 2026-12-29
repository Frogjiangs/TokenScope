// Figures of an earlier round say so on the overview card, whichever reply they come from. The ratio of the two models
// is the one that the server took from a single round, not the quotient of two cards.
import assert from "node:assert/strict";
import { test } from "node:test";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import { renderHeroModels } from "../../src/TokenScope.App/wwwroot/variants/v4/overview-panels.js";
import { drawnFrom } from "./quota-list.mjs";

const now = Date.parse("2026-12-21T15:00:00Z"), minute = 60000;
const iso = time => new Date(time).toISOString();
const words = "沿用上一轮数据";
const observedAt = iso(now - minute), resetsAt = iso(now + 48 * 60 * minute);
const meter = { observedAt, resetsAt, windowName: "primary", windowMinutes: 10080, limitId: "codex",
  accountKeySource: "codex_account_id", accountKey: "account-a", usedPercent: 40 };
// The reading on the card, as the server's list of figures has it.
const reading = (remainingPercent = 60, at = observedAt) => [{ provider: "openai", scopeKey: "account-a", remainingPercent, observedAt: at, resetAt: resetsAt }];

function statuses(live, noted, shown = reading(), offLedger = false) {
  const slot = { dataset: {}, innerHTML: "", firstElementChild: null, querySelector: () => null, contains: () => false,
    ownerDocument: { activeElement: null } };
  const extra = noted ? { note: words, weightRatio: 1.25 } : { weightRatio: 1.25 };
  const row = (modelId, fullTokens, rest) => ({ modelId, basisText: "fixture", fullTokens: null, remainingTokens: null,
    metered: { fullTokens, remainingTokens: fullTokens * .6, remainingPercent: 60, apiRefRoundUsd: 1600, usdPerMillion: 1.6e9 / fullTokens, ...rest } });
  const quote = (modelId, roundTokens, rest) => ({ modelId, leftTokens: roundTokens * .6, roundTokens, apiRefLeftUsd: 960, apiRefRoundUsd: 1600, ...rest });
  const lead = { ...meter, source: "codex_app_server_v2", planType: "pro", fetchedAt: observedAt, isStale: false, isLastGood: false, hasConflict: false };
  const window = { ...meter, windowKey: "week", plan: "pro", remainingPercent: 60, phase: "active", freshness: { state: "fresh", sources: [] } };
  const preview = { generatedAt: iso(now - minute / 2), window,
    capacity: { version: 1, basisText: "fixture", models: [row("gpt-6.3-astra", 5000), row("gpt-6.2-sol", 3000, extra)] } };
  const heroEstimates = { asOf: observedAt, anthropic: { accounts: [] }, google: { windows: [] },
    openai: live ? { models: [] } : { windowLabel: "7 天主窗", observedAt, resetsAt, remainingPercent: 60,
      models: [quote("gpt-6.3-astra", 5000, { weightRatio: 1 }), quote("gpt-6.2-sol", 3000, extra)] } };
  if (offLedger) preview.possibleOffLedger = true;
  renderHeroModels(slot, { tz: "Etc/UTC", cards, heroStatus: "ready", heroEstimates, ...drawnFrom(shown, heroEstimates),
    liveQuota: live ? { remainingPercent: 60, windows: [], lead, preview } : null,
    panel: { nativeQuota: [], balances: [], usage: [] },
    format: { formatTokens: String, number: String, modelSeries: () => "model-1" } });
  if (offLedger) return slot.innerHTML;
  assert.match(slot.innerHTML, /约 3000/u, "the card of the second model has its figures");
  return [...slot.innerHTML.matchAll(/ts-hero-status[^>]*>(.*?)<\//gsu)].map(match => match[1].replaceAll("\u00a0", " ").replaceAll("\u2060", ""));
}

test("the off-ledger note belongs to the OpenAI meter alone and never follows an old conversion", t => {
  t.mock.timers.enable({ apis: ["Date"], now });
  const text = "这段时间的额度消耗高于本机记录，差额可能来自网页版 ChatGPT 或其他设备。";
  const html = statuses(true, true, reading(), true);
  assert.equal(html.split(text).length, 2);
  assert.ok(html.split('data-brand="anthropic"')[0].includes(text));
  assert.match(html, /官方剩余 60%/u);
  assert.ok(!statuses(true, true, reading(59, iso(now)), true).includes(text));
  assert.ok(!statuses(false, true, reading(), true).includes(text));
});

for (const [source, live] of [["the overview reply", false], ["the live quota reply", true]])
  test("an earlier round is named on the card: " + source, t => {
    t.mock.timers.enable({ apis: ["Date"], now });
    const [astra, sol] = statuses(live, true);
    assert.doesNotMatch(astra, new RegExp(words, "u"));
    assert.match(sol, new RegExp("^下次重置 [^\n]+\n余 \\$960 / 整轮 \\$1,600 · " + words + "\n同等 API 金额，扣额度约为 Astra 的 1\\.25 倍$", "u"));
    assert.doesNotMatch(statuses(live, false).join(), new RegExp(words, "u"));
    // A newer reading comes before its conversions. Those of the last one stay until then, and so does what they say.
    assert.match(statuses(live, true, reading(59, iso(now)))[1], new RegExp("^下次重置 [^\n]+\n余 \\$960 / 整轮 \\$1,600 · " + words + "\n同等 API 金额，扣额度约为 Astra 的 1\\.25 倍$", "u"));
  });

// No round has enough of this model. Its card says why there is no figure, and the other one keeps its own.
test("a model that no round can measure says why on its card", t => {
  t.mock.timers.enable({ apis: ["Date"], now });
  const reason = "最近用得太少，暂不换算";
  const draw = (models, unpriced, live = null, shown = reading()) => {
    const slot = { dataset: {}, innerHTML: "", firstElementChild: null, querySelector: () => null, contains: () => false,
      ownerDocument: { activeElement: null } };
    const heroEstimates = { asOf: observedAt, anthropic: { accounts: [] }, google: { windows: [] },
      openai: { windowLabel: "7 天主窗", observedAt, resetsAt, remainingPercent: 60, models, ...(unpriced && { unpriced }) } };
    renderHeroModels(slot, { tz: "Etc/UTC", cards, heroStatus: "ready", liveQuota: live, heroEstimates, ...drawnFrom(shown, heroEstimates),
      panel: { nativeQuota: [], balances: [], usage: [] },
      format: { formatTokens: String, number: String, modelSeries: () => "model-1" } });
    return [...slot.innerHTML.matchAll(/ts-hero-status[^>]*>(.*?)<\//gsu)].map(match => match[1]);
  };
  const quote = { modelId: "gpt-6.3-astra", leftTokens: 3000, roundTokens: 5000, apiRefLeftUsd: 960, apiRefRoundUsd: 1600 };
  const [astra, sol] = draw([quote], { "gpt-6.2-sol": reason });
  assert.doesNotMatch(astra, new RegExp(reason, "u"));
  assert.match(sol, new RegExp("^下次重置 [^·\n]+\n" + reason + "$", "u"));
  assert.equal(draw([], { "gpt-6.3-astra": reason, "gpt-6.2-sol": reason }).filter(text => text.endsWith(reason)).length, 2);
  // Before the first calculation nobody knows.
  assert.doesNotMatch(draw([]).join(), new RegExp(reason, "u"));
  // A newer reading comes before its conversions. The reason stays where it was.
  const later = iso(now), lead = { ...meter, observedAt: later, usedPercent: 41, source: "codex_app_server_v2", planType: "pro", fetchedAt: later,
    isStale: false, isLastGood: false, hasConflict: false };
  assert.match(draw([quote], { "gpt-6.2-sol": reason }, { remainingPercent: 59, windows: [], lead, preview: null }, reading(59, later))[1], new RegExp(reason, "u"));
});
