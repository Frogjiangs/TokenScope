// Found by the review of the display rule: every case here fails on 66b0ee6. The overview is drawn by its real code from
// the rows as the store hands them over and from replies as the service sends them; only the clock and the slot are stand-ins.
import assert from "node:assert/strict";
import { test } from "node:test";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import { createConversions, createQuotaFigures } from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import { renderHeroModels } from "../../src/TokenScope.App/wwwroot/variants/v4/overview-panels.js";
import { quotaOf } from "./quota-list.mjs";

const start = Date.parse("2026-12-21T12:58:00Z"), minute = 60000;
const iso = time => new Date(time).toISOString();
const windows = { five_hour: "5 小时", weekly_all: "7 天周窗" };

function open(t) {
  t.mock.timers.enable({ apis: ["Date"], now: start });
  const slot = { dataset: {}, innerHTML: "", firstElementChild: null, querySelector: () => null, contains: () => false,
    ownerDocument: { activeElement: null } };
  const figures = createQuotaFigures({ setTimer: () => 0, clearTimer() {} }), conversions = createConversions();
  let list = [];
  return {
    // A list of figures, a reply of the conversions, or neither: the clock alone. Returns the text of one column.
    draw(brand, { rows, reply } = {}) {
      if (rows) figures.take(list = quotaOf(rows, list), "B1/1");
      if (reply) conversions.take({ openai: { models: [] }, anthropic: { accounts: [] }, google: { windows: [] }, ...reply });
      figures.tick();
      renderHeroModels(slot, { tz: "Etc/UTC", cards, figures, conversions, heroStatus: "ready", panel: { usage: [] }, heroEstimates: {},
        format: { formatTokens: String, number: String, modelSeries: () => "model-1" } });
      return slot.innerHTML.split('<section class="v4-col"').find(part => part.startsWith(` data-brand="${brand}"`))
        .replace(/<[^>]*>/g, " ").replace(/\s+/g, " ");
    },
    wait: ms => t.mock.timers.tick(ms),
  };
}
const claudeRow = (slot, scope, remainingPercent, observedAt, resetAt, change = {}) => ({ provider: "anthropic", slot,
  scopeKey: slot + "-a", poolKey: slot + scope, pool: { slot, scope }, basis: "native", state: "active", reasons: [], observedAt: iso(observedAt),
  resetAt: iso(resetAt), validUntil: iso(Math.min(resetAt, observedAt + 15 * minute)), usedPercent: 100 - remainingPercent, remainingPercent, ...change });
const account = (slot, windowScope, remainingPercent, observedAt, resetsAt, leftTokens) => ({ slot, windowScope, windowLabel: windows[windowScope],
  remainingPercent, observedAt: iso(observedAt), resetsAt: iso(resetsAt), models: [{ modelId: "claude-opus-5-6", leftTokens, roundTokens: 9000 }] });

const codex = (remainingPercent, observedAt, resetAt) => ({ provider: "openai", scopeKey: "current", state: "active", remainingPercent,
  observedAt: iso(observedAt), resetAt: iso(resetAt) });
const priced = (remainingPercent, observedAt, resetsAt, leftTokens) => ({ windowLabel: "7 天主窗", remainingPercent, observedAt: iso(observedAt), resetsAt: iso(resetsAt),
  models: [{ modelId: "gpt-6.3-astra", leftTokens, roundTokens: 9000 }] });

// OverviewHeroEstimates.cs: no active window, only the last observation, which does not name its reset.
test("the reply that follows a reset does not bring the percentage before it back as a current one", t => {
  const page = open(t), reset = start + 2 * minute;
  const rows = [claudeRow("school", "five_hour", 23, start, reset), codex(23, start, reset)];
  const reply = { openai: priced(23, start, reset, 4905), anthropic: { accounts: [account("school", "five_hour", 23, start, reset, 4905)] } };
  assert.match(page.draw("anthropic", { rows, reply }), /机构 23%/);
  assert.match(page.draw("openai"), /官方剩余 23%/);
  page.wait(2 * minute);
  const none = { remainingPercent: null, observedAt: null, resetsAt: null, models: [] }, lastObservation = { observedAt: iso(start), remainingPercent: 23 };
  for (const news of [{}, { rows }, { reply: { openai: { ...none, lastObservation },
    anthropic: { accounts: [{ slot: "school", windowScope: "", windowLabel: "", ...none, lastObservation: { ...lastObservation, windowScope: "five_hour" } }] } } }]) {
    assert.match(page.draw("anthropic", news), /机构 已重置，等新读数 · 上次 23% · 12:58/);
    assert.match(page.draw("openai"), /已重置，等新读数.*上次 23% · 12:58/);
    assert.doesNotMatch(page.draw("anthropic") + page.draw("openai"), /机构 23%|官方剩余 23%|4905/);
  }
});

test("Claude: a session that ends together with the week is not given the name and the Tokens of the week", t => {
  const page = open(t), reset = start + 122 * minute, week = claudeRow("personal", "weekly_all", 88, start, reset);
  page.draw("anthropic", { rows: [week], reply: { anthropic: { accounts: [account("personal", "weekly_all", 88, start, reset, 4905)] } } });
  page.wait(minute);
  const text = page.draw("anthropic", { rows: [week, claudeRow("personal", "five_hour", 60, start + minute, reset)] });
  assert.match(text, /个人 60% 5 小时额度/);
  assert.doesNotMatch(text, /个人 60% 7 天额度|4905/);
});

test("Claude: a session in dispute without any number leaves the week on screen, also when its time runs out", t => {
  const page = open(t), reset = start + 48 * 60 * minute, week = claudeRow("personal", "weekly_all", 84, start, reset);
  const session = claudeRow("personal", "five_hour", null, start, start + 122 * minute, { state: "conflict" });
  assert.match(page.draw("anthropic", { rows: [week, session], reply: { anthropic: { accounts: [account("personal", "weekly_all", 84, start, reset, 4905)] } } }), /个人 84%/);
  page.wait(16 * minute);
  assert.match(page.draw("anthropic"), /个人 上次 84% · 12:58.*4905/);
});

test("Opus card: the second account's old reading says that it is one", t => {
  const page = open(t), reset = start + 122 * minute;
  const rows = [claudeRow("personal", "weekly_all", 88, start, reset + 48 * 60 * minute), claudeRow("school", "five_hour", 84, start, reset)];
  const accounts = [account("personal", "weekly_all", 88, start, reset + 48 * 60 * minute, 4905), account("school", "five_hour", 84, start, reset, 770)];
  assert.match(page.draw("anthropic", { rows, reply: { anthropic: { accounts } } }), /机构 · 按 84% 估算 余 约? ?770/);
  page.wait(16 * minute);
  const fresh = claudeRow("personal", "weekly_all", 87, start + 15 * minute, reset + 48 * 60 * minute);
  assert.match(page.draw("anthropic", { rows: [fresh, rows[1]] }), /机构 · 上次估算 · 12:58 按 84% 余 约? ?770/);
});
