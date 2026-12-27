// Right after a start the logins of Claude are still unread. The overview then has no line of its quota and says that it is
// up to date, so the curve was gone for the first minute. (Seen on 2026-12-22, 12:33.)
import assert from "node:assert/strict";
import { test } from "node:test";
import { lastParts, standIn } from "../../src/TokenScope.App/wwwroot/last-parts.js";
import { glanceReason } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";

const ready = { coverage: "partial", refreshPending: false, refreshState: "ready" }, reading = { ...ready, refreshPending: true, refreshState: "refreshing" };
const line = (provider, usedPercent) => ({ provider, points: usedPercent == null ? [] : [{ at: 1, usedPercent }] });
const named = { slot: "personal", scopeKey: "p", pools: [], bottlenecks: [] }, unnamed = { slot: "personal", scopeKey: null, state: "missing", pools: [] };
const parts = (history, account, header, panel = ready) => ({ panel: { header: panel, balances: [], history, flow: [], models: [] },
  schemeB: { header, accounts: [account], activeAccount: "personal" }, agObs: { header: ready, overviewHeader: ready, pools: [], instances: [] } });
const used = context => context.panel.history.map(row => [row.provider, row.points[0]?.usedPercent ?? null]);

test("the curve of Claude stays until its accounts have been read, and the other suppliers go on", () => {
  const last = lastParts(parts([line("openai", 60), line("anthropic", 80), line("google", 5)], named, ready));
  const waiting = parts([line("openai", 61), line("anthropic", null), line("google", null)], unnamed, reading);
  assert.equal(standIn(last, waiting), last, "something is still waited for");
  assert.deepEqual(used(waiting).sort(), [["anthropic", 80], ["google", null], ["openai", 61]]);
  // The accounts have their names. What the overview says now is what there is.
  const read = parts([line("openai", 61), line("anthropic", 81)], named, ready);
  assert.equal(standIn(last, read), null);
  assert.deepEqual(used(read), [["openai", 61], ["anthropic", 81]]);
  const none = parts([line("openai", 61), line("anthropic", null)], named, ready);
  standIn(last, none);
  assert.deepEqual(used(none), [["openai", 61], ["anthropic", null]], "a known account without a history");
  const out = parts([line("openai", 61), line("anthropic", null)], unnamed, ready);
  standIn(last, out);
  assert.deepEqual(used(out), [["openai", 61], ["anthropic", null]], "nobody is signed in any more");
});

test("what belongs to no account stays beside the accounts that stand in, and goes on with their own answer", () => {
  const rest = (context, unassigned48h) => { context.schemeB.unassigned48h = unassigned48h; return context; };
  const last = lastParts(rest(parts([], named, ready), 1234));
  for (const waiting of [rest(parts([], unnamed, reading), null), parts([], unnamed, null)]) {
    standIn(last, waiting);
    assert.equal(waiting.schemeB.unassigned48h, 1234);
  }
  const read = rest(parts([], named, ready), 0);
  standIn(last, read);
  assert.equal(read.schemeB.unassigned48h, 0);
});

test("a reason of the pages themselves has a text", () => {
  assert.equal(glanceReason("unconfirmed"), "正在确认账户");
});
