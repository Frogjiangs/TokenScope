// Which conversion may stand beside which reading, and which limit of a Claude account counts (quota-figures.js).
import assert from "node:assert/strict";
import { test } from "node:test";
import { basisText, claudeLimit, createConversions, createQuotaFigures } from "../../src/TokenScope.App/wwwroot/quota-figures.js";

const start = Date.parse("2026-12-21T15:00:00Z"), minute = 60000, hour = 60 * minute;
const iso = time => time == null ? null : new Date(time).toISOString();
// Two accounts may end at the same moment, so the time of the reset alone does not tell them apart.
const end = start + 48 * hour;
const figure = (id, left, readAt, { resetsAt = end, minutes = 10080, hold = null } = {}) => ({ id, provider: id.split(".")[0].replace("claude", "anthropic"),
  minutes, left, readAt: iso(readAt), staleAt: iso(readAt + 15 * minute), resetsAt: iso(resetsAt), hold });
const priced = (remainingPercent, observedAt, leftTokens, resetsAt = end) => ({ remainingPercent, observedAt: iso(observedAt), resetsAt: iso(resetsAt),
  models: [{ modelId: "m", leftTokens, roundTokens: 9000 }] });
const reply = ({ openai = { models: [] }, personal = null, scope = "weekly_all" }) => ({ openai,
  anthropic: { accounts: personal ? [{ slot: "personal", windowScope: scope, ...personal }] : [] }, google: { windows: [] } });
const tokens = made => made && made.models[0].leftTokens;
function open(t) {
  t.mock.timers.enable({ apis: ["Date"], now: start });
  const figures = createQuotaFigures({ setTimer: () => 0, clearTimer() {} }), conversions = createConversions();
  return { figures, conversions, show(...list) { figures.take(list, "B1/1"); return conversions.of(figures.get(list[0].id)); } };
}
const week = "claude.personal.7d", session = "claude.personal.5h";

test("a conversion that was there before the account changed only stands beside its own reading", t => {
  for (const [id, of] of [[week, quote => ({ personal: quote })], ["openai.7d", quote => ({ openai: quote })]]) {
    const { conversions, show } = open(t), before = priced(88, start - 6 * minute, 4905);
    conversions.take(reply(of(before)));
    assert.equal(tokens(show(figure(id, 87.6, start - minute))), 4905, "the same account: named by its own percentage");
    conversions.anew(id === week ? "" : "openai");
    assert.equal(show(figure(id, 87.6, start - 30000)), null);
    conversions.take(reply(of(priced(87.6, start - 30000, 5107))));
    assert.equal(tokens(show(figure(id, 87.6, start - 30000))), 5107);
    t.mock.timers.reset();
  }
});

test("another login of Codex leaves the conversions of Claude alone", t => {
  const { conversions, show } = open(t);
  conversions.take(reply({ personal: priced(88, start - 6 * minute, 4905) }));
  conversions.anew("openai");
  assert.equal(tokens(show(figure(week, 87.6, start - minute))), 4905);
});

test("a conversion of a later reading waits until the card has that reading", t => {
  const { conversions, show } = open(t);
  conversions.take(reply({ personal: priced(88, start - 6 * minute, 4905) }));
  conversions.take(reply({ personal: priced(87.6, start - minute, 5107) }));
  const made = show(figure(week, 88, start - 6 * minute));
  assert.deepEqual([tokens(made), made.same], [4905, true]);
  assert.equal(tokens(show(figure(week, 87.6, start - minute))), 5107);
});

test("a round ends within some seconds, a refill or an empty pool ends the worth of what was there", t => {
  const { conversions, show } = open(t);
  conversions.take(reply({ personal: priced(60, start - 6 * minute, 4905) }));
  for (const [left, resetsAt, expected] of [[59, end + 3000, 4905], [59, end - 3000, 4905], [61, end, 4905], [59, end + hour, null], [62, end, null], [0, end, null]])
    assert.equal(tokens(show(figure(week, left, start - minute, { resetsAt }))), expected, `${left}% until ${iso(resetsAt)}`);
});

test("a round that nobody has used yet goes on with the first use", t => {
  const { conversions, show } = open(t), of = (left, readAt, resetsAt) => figure(session, left, readAt, { resetsAt, minutes: 300 });
  const read = start - 6 * minute;
  conversions.take(reply({ personal: priced(100, read, 990, read + 5 * hour - 6000), scope: "five_hour" }));
  assert.equal(tokens(show(of(100, start - minute, start + 5 * hour - 70000))), 990);
  assert.equal(tokens(show(of(99.5, start - 10000, start + 5 * hour - 2 * minute))), 990);
  assert.equal(show(of(60, start - 5000, start + 2 * hour)), null, "in use before the unused one was read");
});

test("a conversion says its time unless it was made from the current reading on the card", t => {
  const { figures, conversions, show } = open(t), seen = time => time.slice(11, 16);
  conversions.take(reply({ personal: priced(88, start - 6 * minute, 4905) }));
  const text = list => { const made = show(list); return basisText(figures.get(week), made, seen); };
  assert.equal(text(figure(week, 88, start - 6 * minute)), "88%");
  assert.equal(text(figure(week, 87, start - minute)), "88% · 14:54");
  t.mock.timers.tick(20 * minute);
  figures.tick();
  assert.equal(basisText(figures.get(week), conversions.of(figures.get(week)), seen), "88% · 14:54");
});

test("a reading that is older than the one on screen does not replace it", t => {
  const { figures, show } = open(t);
  show(figure(week, 60, start - minute));
  show(figure(week, 62, start - 6 * minute));
  assert.equal(figures.get(week).left, 60);
});

test("the session of a Claude account counts while it runs, its week when that is used up or no session runs", t => {
  const { figures, show } = open(t), five = (left, change) => figure(session, left, start - minute, { minutes: 300, resetsAt: start + hour, ...change });
  const counts = (...list) => { show(...list); return claudeLimit(figures, "personal").id; };
  assert.equal(counts(figure(week, 88, start - minute), five(40)), session);
  assert.equal(counts(figure(week, 0, start - minute), five(40)), week);
  assert.equal(counts(figure(week, 88, start - minute), five(100, { resetsAt: null })), week);
  assert.equal(counts(figure(week, 88, start - minute), five(40, { resetsAt: start - 1000 })), week);
  assert.equal(counts(figure(week, null, start - minute), five(40)), session);
});
