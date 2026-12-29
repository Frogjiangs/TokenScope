import assert from "node:assert/strict";
import test from "node:test";
import { resolveForecast } from "../../src/TokenScope.App/wwwroot/claude-forecast.js";

const now = Date.parse("2026-12-22T12:00:00Z");
const at = ms => new Date(now + ms).toISOString();
function forecast(change) {
  const account = { status: "verified", accountKey: "a".repeat(10), orgKey: "b".repeat(10), plan: "max", tier: "sample" };
  const pool = { limitScope: "weekly_all", windowKey: "limit:weekly_all", source: "claude_config_cache",
    isActive: true, capacityState: "active", observedAt: at(0), resetsAt: at(86400000),
    percent: 15.5, usedPercent: 15.5, fullPercent: 100, remainingPercent: 84.5, ...change };
  const row = { accountKey: "a".repeat(64), identityMap: account, quota: { pools: [pool] } };
  const doc = { provider: "claude", schemaVersion: 3, methodVersion: "claude.capacity.v1", mode: "as_of",
    generatedAt: at(0), recordedThrough: at(0), account, pools: [{ ...pool }] };
  return resolveForecast({ accountScope: row.accountKey, capacityMethod: doc.methodVersion, accountModels: [row] }, doc, now)[0];
}

test("a used weekly pool may be current even when it is not the limiting pool", () => {
  assert.equal(forecast({ isActive: false }).doc?.pools[0].remainingPercent, 84.5);
  for (const percent of [0, null]) {
    assert.ok(forecast({ isActive: false, percent, usedPercent: percent, remainingPercent: 100 }).error);
  }
});

test("the Claude reading may lead the server by 60 seconds, with no grace at reset", () => {
  for (const ms of [1, 60000]) {
    assert.equal(forecast({ observedAt: at(ms) }).doc?.pools[0].remainingPercent, 84.5);
  }
  assert.ok(forecast({ observedAt: at(60001) }).error);
  assert.ok(forecast({ resetsAt: at(0) }).error);
  assert.ok(forecast({ observedAt: at(60000), resetsAt: at(60000) }).error);
});
