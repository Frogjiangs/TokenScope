import assert from "node:assert/strict";
import { renderHeroModels } from "../../src/TokenScope.App/wwwroot/variants/v4/overview-panels.js";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import { modelSeries } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import { drawnFrom } from "./quota-list.mjs";

const now = Date.now(), iso = ms => new Date(now + ms).toISOString();
const response = { asOf: iso(-1000), openai: { models: [] }, anthropic: { accounts: [] }, google: { windows: [] } };
function paint(rows, estimates = null, live = null) {
  const slot = {};
  renderHeroModels(slot, { tz: "UTC", cards, format: { modelSeries, formatTokens: String }, ...drawnFrom(rows, estimates ?? response),
    panel: { usage: [] }, heroEstimates: estimates, liveQuota: live });
  return slot.innerHTML;
}
const row = (provider, remainingPercent, pool, extra = {}) => ({ provider, scopeKey: "same", state: "active", remainingPercent, pool,
  observedAt: iso(-5000), resetAt: iso(3600000), ...extra });
const gemini = (percent, windowSeconds, extra) => row("google", percent, { groupName: "Gemini Models", windowSeconds }, extra);
const week = gemini(77.2, 604800), session = gemini(0, 18000);

// Even cached markup on the first paint may not revive an expired quota.
const win = { windowKind: "weekly", windowLabel: "周窗", observedAt: iso(-60000), resetsAt: iso(60000), remainingPercent: 0, leftTokens: 0, roundTokens: 773411 };
const google = change => paint(null, { ...response, google: { windows: [{ ...win, ...change }] } }).split('id="v4-col-google"')[1].split('id="v4-col-deepseek"')[0];
assert.match(google({}), /已用完/);
assert.match(google({ remainingPercent: 99.79 }), /官方剩余 99.8%/);
assert.match(google({ observedAt: iso(-18 * 60000) }), /上次 0% · /);
assert.match(google({ resetsAt: iso(-1) }), /已重置，等新读数.*上次 0% · /s);
assert.match(google({ observedAt: iso(60000) }), /已用完/, "within the client clock tolerance");
const future = { observedAt: iso(120000) };
assert.match(google(future), /暂无读数/, "beyond the client clock tolerance");
for (const change of [{ observedAt: iso(-18 * 60000) }, { resetsAt: iso(-1) }, future]) assert.doesNotMatch(google(change), /官方剩余/);
assert.doesNotMatch(google({ resetsAt: iso(-1) }) + google(future), /773411/);
console.log("PASS live 0%, fresh percentage, reset, expiry, future clock");

// The first overview packet may arrive well before the conversions. Each model still has a useful, properly labelled
// reading instead of six placeholders. A zero is a real result.
const codex = row("openai", 84, null, { observedAt: iso(-1000) });
const quick = [row("google", 13, { groupName: "Claude and GPT models", windowSeconds: 604800 }), week, session, codex,
  row("anthropic", 9, { slot: "personal", scope: "weekly_all" }), row("anthropic", 41, { slot: "school", scope: "five_hour" })];
const early = paint(quick);
for (const text of [/官方剩余 77.2%/, /· 5 小时<\/span><span class="ts-provider-pill">0%/, /个人 9%/, /机构 41%/, /官方剩余 84%/]) assert.match(early, text);
const card = (page, id) => page.split('data-model-id="' + id + '"')[1].split("</article>")[0];
assert.match(card(early, "gpt-6.3-astra"), /额度剩余[\s\S]*?balance-primary[^>]*>84%/);
assert.match(card(early, "claude-opus-5-6"), /个人[\s\S]*?balance-primary[^>]*>9%/);
assert.match(card(early, "claude-opus-5-6"), /v4-peer-acct[\s\S]*?机构[\s\S]*?41%[\s\S]*?读数/);
assert.match(card(early, "claude-fable-5-2"), /7 天额度[\s\S]*?balance-primary[^>]*>9%/);
assert.match(early, /5 小时[\s\S]*?balance-primary[^>]*>0%/);
assert.doesNotMatch(early, /同步中|约 0 Token|13%/);
assert.doesNotMatch(paint([], response), /同步中|换算中|正在读取|约 0/);
assert.match(paint([]), /暂无读数/);
// Two installations of Antigravity on one pool: neither is chosen by its place in the list.
assert.doesNotMatch(paint([week, { ...week, remainingPercent: 60, scopeKey: "other" }]), /77.2%|60%/);
assert.match(paint(quick, response), /77.2%/, "An answer without conversions takes no live reading away.");
assert.doesNotMatch(paint(quick, { ...response, google: { windows: [win] } }), /773411/, "Never attach the Token estimate of one round to another.");
console.log("PASS official readings precede estimates");

// A one-second display rounding difference must not strip an unchanged estimate. A reset or a different window must.
const quote = { windowLabel: "7 天主窗", remainingPercent: 84, observedAt: iso(-4000), resetsAt: iso(3599000), models: [{ modelId: "gpt-6.3-astra", leftTokens: 482175 }] };
const rated = openai => ({ ...response, openai });
assert.match(paint([codex], rated(quote)), /482175/);
const between = paint([codex], rated({ ...quote, remainingPercent: 85 }));
assert.match(between, /官方剩余 84%/);
assert.match(between, new RegExp(`约 482175.*上次估算\\s+${quote.observedAt.slice(11, 16)} 按 85%`, "s"));
for (const diff of [{ remainingPercent: 60 }, { resetsAt: iso(-1) }, { resetsAt: iso(1000) }, { observedAt: iso(30000) }]) {
  const current = paint([codex], rated({ ...quote, ...diff }));
  assert.match(current, /官方剩余 84%/);
  assert.doesNotMatch(current, /482175/);
}
console.log("PASS current matched OpenAI window, expiry and unchanged same-cycle calibration");

const official = { remainingPercent: 84, lead: { observedAt: iso(-1000), resetsAt: iso(3600000),
  accountKeySource: "codex_account_id", accountKey: "opaque", windowName: "primary", windowMinutes: 10080 } };
// Switching back to the overview can beat the full ledger read. A matched
// preview is already sufficient to render the same point as the detail page.
const lead = { ...official.lead, planType: "pro", source: "codex_jsonl", usedPercent: 16 };
const previewWindow = { ...lead, observedAt: iso(-3000), remainingPercent: 84,
  limitId: "codex", plan: "pro", phase: "active", freshness: { state: "fresh" }, windowKey: "pool" };
const point = { fullTokens: 1393000000, remainingTokens: 1170120000, remainingPercent: 84,
  apiRefRoundUsd: 1741.25, usdPerMillion: 1.25 };
const fast = { ...official, lead, preview: { generatedAt: iso(-1800), window: previewWindow,
  capacity: { version: 1, basisText: "verified", models: [{ modelId: "gpt-6.2-sol", basisText: "model",
    fullTokens: null, remainingTokens: null, metered: point }] } } };
const sol = (live, hero = null) => card(paint([codex], hero, live), "gpt-6.2-sol");
assert.match(sol(fast), /1170120000[\s\S]*1393000000/);
const liveReset = new Date(Math.floor(Date.parse(lead.resetsAt) / 1000) * 1000 - 1000).toISOString();
const secondReset = { ...fast, lead: { ...lead, resetsAt: liveReset } };
assert.doesNotMatch(sol(secondReset), /1170120000/);
assert.match(sol({ ...secondReset, preview: { ...fast.preview, matchedResetAt: liveReset } }), /1170120000/);
assert.match(sol(fast, rated({ ...quote, remainingPercent: 87 })), /1170120000/);
assert.match(sol(fast, { ...response, asOf: iso(-10) }), /1170120000/);
for (const change of [{ accountKey: "someone-else" }, { hasConflict: true }, { isStale: true },
  { isLastGood: true }, { planType: "plus" }, { resetsAt: iso(3600001) }, { windowName: "secondary" },
  { observedAt: iso(60000) }, { observedAt: iso(-900001) }])
  assert.doesNotMatch(sol({ ...fast, lead: { ...lead, ...change } }), /1170120000/);
console.log("PASS the same verified point appears on return");
