import test from "node:test";
import assert from "node:assert/strict";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { bootstrap, wirePacket } from "./supplier-store.spec.mjs";
import { quickLookMarkup, loadLookPreferences } from "../../src/TokenScope.App/wwwroot/quick-look.js";
import { createQuotaFigures, leftText } from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import { quotaOfWindows } from "./quota-list.mjs";

const now = Date.parse("2026-12-20T16:00:00Z");
const iso = ms => new Date(now + ms).toISOString();
const row = (provider, slot, minutes, remainingPercent, change = {}) => ({
  provider, slot, minutes, source: "codex_jsonl", remainingPercent, state: "current",
  observedAt: iso(-5000), resetAt: iso(7200000), validUntil: iso(60000), ...change,
});
const markup = (rows, options) => {
  const figures = createQuotaFigures({ now: () => options.now, setTimer: () => 0, clearTimer() {} });
  figures.take(quotaOfWindows(rows.map(row => ({ ...row, remainingPercent: row.remainingPercent ?? row.previousPercent }))));
  return quickLookMarkup(figures.all(), quick, options);
};
const quick = { asOf: iso(0), dayEndsAt: iso(3600000), deepSeekToday: 1200450, deepSeekCoverage: "partial",
  rows: [row("openai","current",300,70),row("openai","current",10080,3),
    row("anthropic","personal",300,0,{source:"claude_native"}),
    row("anthropic","school",10080,null,{state:"expired",previousPercent:55,observedAt:iso(-3600000),source:"claude_native"}),
    row("google","gemini-1",10080,99.99,{source:"antigravity"})] };

test("a window that nobody has used says so and goes on until its reading is old", () => {
  const unused = [row("anthropic", "personal", 300, 100, { resetAt: null })];
  assert.match(markup(unused, { now }), /100%[\s\S]*未开始计时/);
  assert.match(markup(unused, { now: now + 15 * 60000 }), /上次 100% · [\s\S]*未报重置时间/);
});

test("an opted-in bootstrap shares the snapshot without a second request or a persistent copy", async () => {
  let count = 0, received;
  let packet = wirePacket(bootstrap,{ at: now, quickLook: quick });
  const store = createSupplierStore({ now: () => now, navigationId:"test", includeQuickLook:true,
    fetchJson: async (_, options) => { count++; received=options.headers; return packet; } });
  try {
    await store.request(bootstrap);
    assert.equal(received?.["X-TokenScope-QuickLook"],"1");
    assert.equal(count,1);
    assert.equal(store.quickLook().deepSeekToday,1200450);
    assert.equal(store.header(bootstrap).snapshotSeq,1);
    packet = wirePacket(bootstrap,{ at:now, snapshotSeq:2, scopeEpoch:2 });
    await store.request(bootstrap,{force:true});
    assert.equal(store.quickLook(),null,"A new account cannot inherit a prior compact snapshot.");
    packet = wirePacket(bootstrap,{ at:now, snapshotSeq:3, scopeEpoch:1, quickLook:quick });
    await store.request(bootstrap,{force:true});
    assert.equal(store.quickLook(),null,"Late response crossed the scope epoch.");
  } finally { store.dispose(); }
});

test("compare both windows, separate zero, stale and missing, and never label local tokens as balance", () => {
  const paint = (at, used = false) => markup(quick.rows, { now:at, used, open:"anthropic-school" });
  const left = paint(now);
  assert.match(left,/OpenAI[\s\S]*70%[\s\S]*3%[\s\S]*Anthropic[\s\S]*个人[\s\S]*0%[\s\S]*机构/);
  assert.match(left,/上次 55%/);
  assert.match(left,/data-alert="empty"/);
  assert.match(left,/data-alert="low"/);
  assert.match(left,/Google[\s\S]*&gt;99\.9%/);
  assert.match(left,/DeepSeek[\s\S]*今天用了[\s\S]*Token/);
  assert.match(left,/部分来源/);
  assert.doesNotMatch(left, /同步中|100%|口径更新说明/);
  assert.match(paint(now,true), /已用[\s\S]*30%[\s\S]*97%/);
  assert.match(paint(now,true), /上次 45%/);
  assert.match(paint(now+15*60000), /上次 70%/);
  assert.doesNotMatch(paint(now+15*60000), /value="70"/);
  assert.doesNotMatch(paint(now+3600000), /120\.0?5 万|1,200,450/);
  for (const [left, text] of [[0, "0%"], [100, "100%"], [0.001, "<0.1%"], [99.999, ">99.9%"]]) assert.equal(leftText(left), text);
  assert.match(markup([row("openai","current",300,91,{observedAt:iso(50000)})],{now}), /91%/);
  assert.doesNotMatch(markup([row("openai","current",300,91,{observedAt:iso(60001)})],{now}), /91%/);
});
test("no preference or unavailable storage keeps the user's classic layout", () => {
  assert.equal(loadLookPreferences(null).enabled,false);
  assert.equal(loadLookPreferences({getItem:()=>{throw Error("blocked")}}).enabled,false);
  assert.equal(loadLookPreferences({getItem:()=> '{"enabled":true,"used":true}'}).enabled,true);
  assert.equal(loadLookPreferences({getItem:()=> '{"enabled":"true"}'}).enabled,false);
});
