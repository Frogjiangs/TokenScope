// A reading that has become old promises too much when the limit was used after it. The cards take that off, say so, and
// go back to the next reading in the moment in which it comes.
import assert from "node:assert/strict";
import { test } from "node:test";
import { renderHeroModels } from "../../src/TokenScope.App/wwwroot/variants/v4/overview-panels.js";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import { modelSeries } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import { createConversions, usedSince } from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import { drawnFrom } from "./quota-list.mjs";

const minute = 60000, start = Date.parse("2026-12-28T10:00:00Z"), iso = m => new Date(start + m * minute).toISOString();
const opus = "claude-opus-5-6", fable = "claude-fable-5-2";
const since = (tokens, leftTokens, apiRefLeftUsd, more) => ({ readAt: iso(0), tokens, usedUp: leftTokens === 0, leftTokens, apiRefLeftUsd, ...more });
const google = more => ({ windowKind: "weekly", windowLabel: "7 天周窗", poolLabel: "Gemini Models", remainingPercent: 40, observedAt: iso(0),
  resetsAt: iso(600), leftTokens: 40000, roundTokens: 100000, apiRefLeftUsd: 400, apiRefRoundUsd: 1000, ...more });
const claude = more => ({ slot: "personal", windowScope: "weekly_all", windowLabel: "7 天周窗", remainingPercent: 40, observedAt: iso(0), resetsAt: iso(600),
  apiRefLeftUsd: 200, apiRefRoundUsd: 500, models: [{ modelId: opus, leftTokens: 4000, roundTokens: 10000, apiRefLeftUsd: 200, apiRefRoundUsd: 500 },
    { modelId: fable, leftTokens: 2000, roundTokens: 5000, apiRefLeftUsd: 160, apiRefRoundUsd: 400 }], ...more });
const reply = (g, c) => ({ openai: { models: [] }, anthropic: { accounts: c ? [c] : [] }, google: { windows: g ? [g] : [] } });
const row = (provider, m, left, more) => ({ provider, scopeKey: "s", state: "active", remainingPercent: left, observedAt: iso(m), resetAt: iso(600),
  pool: provider === "google" ? { groupName: "Gemini Models", windowSeconds: 604800 } : { slot: "personal", scope: "weekly_all" }, ...more });
const text = html => html.replace(/<[^>]+>/g, " ").replaceAll("\u2060", "").replace(/\s+/g, " ");

function page(t, m, rows, estimates) {
  t.mock.method(Date, "now", () => start + m * minute);
  const slot = {}, drawn = drawnFrom(rows, estimates);
  renderHeroModels(slot, { tz: "UTC", cards, format: { modelSeries, formatTokens: String }, ...drawn, panel: { usage: [] }, heroEstimates: estimates, liveQuota: null });
  t.mock.restoreAll();
  const column = brand => text(slot.innerHTML.split(`id="v4-col-${brand}"`)[1].split("</section>")[0]);
  return { ...drawn, google: column("google"), claude: column("anthropic") };
}

test("Google: what was used after an old reading is taken off, with the reading and the amount named", t => {
  const used = reply(google({ since: since(15000, 25000, 250) }));
  const old = page(t, 40, [row("google", 0, 40)], used).google;
  assert.match(old, /约 25000 10:00 的 40%\s*− 此后用的 15000/);
  assert.match(old, /扣后余 \$250 \/ 整轮 \$1,000/);
  assert.match(old, /上次 40% · 10:00/, "the official percentage stays the one that was read");
  assert.doesNotMatch(old, /25%|40000|估算/);
  // The reading is not old yet: it is what it was, although something has been used since.
  const fresh = page(t, 5, [row("google", 0, 40)], used).google;
  assert.match(fresh, /约 40000/);
  assert.doesNotMatch(fresh, /此后|扣后|25000/);
  // Nothing was used, or nobody knows whose it was: the service says nothing, and the card shows the reading as before.
  assert.match(page(t, 40, [row("google", 0, 40)], reply(google())).google, /约 40000 上次估算\s*10:00 按 40%/);
});

test("Claude: every model of the limit takes the same part off, by its own worth", t => {
  const models = { [opus]: { leftTokens: 2500, apiRefLeftUsd: 125 }, [fable]: { leftTokens: 1250, apiRefLeftUsd: 100 } };
  const shown = page(t, 40, [row("anthropic", 0, 40)], reply(null, claude({ since: since(1500, null, 125, { models }) }))).claude;
  assert.match(shown, /约 2500 10:00 的 40%\s*− 此后用的 1500/);
  assert.match(shown, /约 1250 10:00 的 40%\s*− 此后用的 1500/);
  assert.match(shown, /个人 上次 40% · 10:00.*扣后余 \$125 \/ \$500/s);
  assert.doesNotMatch(shown, /约 4000|约 2000/);
});

test("nothing left by the count of this computer is not an official word", t => {
  const shown = page(t, 40, [row("google", 0, 40)], reply(google({ since: since(45000, 0, 0) }))).google;
  assert.match(shown, /约 0 按本机用量算已用完\s*等新读数/);
  assert.match(shown, /上次 40% · 10:00/);
  assert.doesNotMatch(shown, /-\d|−\d|> ?已用完|官方剩余/);
  assert.equal(usedSince({ used: 45000, usedUp: true }, String), "按本机用量算已用完，等新读数");
});

test("after the reset nothing is taken off a round that is over", t => {
  const shown = page(t, 601, [row("google", 0, 40)], reply(google({ since: since(15000, 25000, 250) }))).google;
  assert.match(shown, /已重置，等新读数/);
  assert.doesNotMatch(shown, /此后|扣后|25000|40000/);
});

test("the next reading takes the place of percentage, Tokens and words at once, before the service has answered", t => {
  const before = reply(google({ since: since(15000, 25000, 250) }), claude({ since: since(1500, null, 125, { models: {} }) }));
  const shown = page(t, 40, [row("google", 40, 24), row("anthropic", 40, 24)], before);
  assert.match(shown.google, /官方剩余 24%.*约 24000/s);
  assert.match(shown.google, /余 \$240 \/ 整轮 \$1,000/);
  assert.match(shown.claude, /约 2400 .*约 1200 /s);
  assert.doesNotMatch(shown.google + shown.claude, /此后|扣后|上次|换算中|未换算/);
  // Its own answer says the same, so nothing moves when it comes.
  const after = reply(google({ remainingPercent: 24, observedAt: iso(40), leftTokens: 24000, apiRefLeftUsd: 240 }));
  assert.equal(page(t, 40, [row("google", 40, 24)], after).google, page(t, 40, [row("google", 40, 24)], reply(before.google.windows[0])).google);
  // Between two readings of a meter that is read all the time the older conversion still names itself.
  assert.match(page(t, 5, [row("google", 5, 39)], before).google, /约 40000 上次估算\s*10:00 按 40%/);
});

test("a reading whose source is lost is the last one at once, and one that is still being confirmed only when it is old", t => {
  const used = reply(google({ since: since(15000, 25000, 250) })), lost = [row("google", 0, 40, { state: "disconnected" })];
  // Nothing on the page would draw it again when the quarter of an hour is over.
  assert.match(page(t, 5, lost, used).google, /约 25000 10:00 的 40%\s*− 此后用的 15000/);
  assert.match(page(t, 40, lost, used).google, /约 25000/);
  const conversions = createConversions(), held = (m, hold) => {
    t.mock.method(Date, "now", () => start + m * minute);
    const made = conversions.of({ id: "google.gemini.7d", provider: "google", minutes: 10080, left: 40, readAt: iso(0), staleAt: iso(17), resetsAt: iso(600), state: "last", hold });
    t.mock.restoreAll();
    return made.leftTokens;
  };
  conversions.take(used);
  // A page that has just been opened confirms its reading in a moment. The number does not go down and up again.
  for (const hold of ["unconfirmed", "waiting"]) assert.deepEqual([held(5, hold), held(40, hold)], [40000, 25000]);
});

test("the same percentage read again is not charged with the use before it", t => {
  const saved = more => reply(null, claude({ saved: true, ...more }));
  // The service had not seen the second reading when it answered.
  const behind = page(t, 60, [row("anthropic", 20, 40)], saved({ since: since(1500, null, 125, { models: { [opus]: { leftTokens: 2500 } } }) })).claude;
  assert.match(behind, /个人 上次 40% · 10:20/);
  assert.match(behind, /约 4000 /);
  assert.doesNotMatch(behind, /此后|扣后|2500/);
  // It had, and its round was saved with the first one: what was used after the second is taken off, and that one is named.
  const models = { [opus]: { leftTokens: 3500, apiRefLeftUsd: 175 }, [fable]: { leftTokens: 1750, apiRefLeftUsd: 140 } };
  const again = page(t, 60, [row("anthropic", 20, 40)], saved({ since: since(500, null, 175, { readAt: iso(20), models }) })).claude;
  assert.match(again, /约 3500 10:20 的 40%\s*− 此后用的 500/);
  assert.match(again, /扣后余 \$175 \/ \$500/);
  // The same with a lower percentage than the one that was saved.
  const lower = page(t, 60, [row("anthropic", 20, 36)], saved({ since: since(500, null, 155, { readAt: iso(20), models: { [opus]: { leftTokens: 3100, apiRefLeftUsd: 155 } } }) })).claude;
  assert.match(lower, /约 3100 10:20 的 36%\s*− 此后用的 500/);
  assert.doesNotMatch(again + lower, /10:00/);
});

test("an answer without these figures is drawn as it always was", () => {
  const conversions = createConversions();
  conversions.take(reply(google()));
  const made = conversions.of({ id: "google.gemini.7d", provider: "google", minutes: 10080, left: 40, readAt: iso(0), resetsAt: iso(600), state: "current" });
  assert.deepEqual(made, { ...google(), models: [], same: true });
});
