import assert from "node:assert/strict";
import { createTodaySubagents } from "../../src/TokenScope.App/wwwroot/today-subagents.js";

const start = new Date();
start.setHours(0, 0, 0, 0);
const todayFrom = start.toISOString();
const stamp = ms => new Date(+start + ms).toISOString();
const scope = "local_all_accounts";
const ledger = { scope, todayFrom, to: stamp(1000), todaySubagentTokens: 25 };
const calls = [];
const panel = {
  querySelector: () => null,
  parentElement: { scrollTop: 200 },
  addEventListener(type, listener) { this[type] = listener; },
};
const controller = createTodaySubagents({
  api: path => new Promise((resolve, reject) => calls.push({ path, resolve, reject })),
  context: () => ({ ledger }),
  escapeHtml: s => String(s).replaceAll("<", "&lt;"), formatInteger: String,
});
function detail(n, to = ledger.to) {
  return { scope, todayFrom, to, todaySubagentTokens: n, attributedTokens: n,
    unsplitTokens: 0, unverifiedTokens: 8,
    rows: [
      ...Array.from({ length: 5 }, (_, i) => ({
        status: "attributed", taskKey: "task", taskTitle: "<test>", sessionKey: "c" + i,
        modelId: "served-" + i, modelSource: "record", tokens: n / 5, calls: 1,
        firstAt: stamp(500), lastAt: stamp(500), reasons: [],
      })),
      { status: "unverified", taskKey: null, sessionKey: "u", tokens: 8, records: 1, calls: null,
        firstAt: stamp(510), lastAt: stamp(510), reasons: ["role_unverified", "unpaired"] },
    ] };
}
const stale = controller.sync(panel);
assert.ok(calls[0].path.endsWith(encodeURIComponent(ledger.to)));
ledger.to = stamp(2000);
const fresh = controller.sync(panel);
calls[1].resolve(detail(25));
await fresh;
calls[0].resolve(detail(90, stamp(1000)));
await stale;
assert.match(panel.innerHTML, /与总览小计相符/);
assert.doesNotMatch(panel.innerHTML, /90 Token|<test>/);
assert.match(panel.innerHTML, /&lt;test>/);
await controller.sync(panel);
panel.click({ target: { closest: () => ({dataset: { tracePage: "1" }}) } });
assert.equal(calls.length, 2, "Repaint and pagination should not rescan the ledger.");
assert.match(panel.innerHTML, /身份未核 · 不计入小计/);
assert.match(panel.innerHTML, /1 笔增量 · 调用未核实/);
assert.match(panel.innerHTML, /缺少可核的会话角色/);
assert.equal(panel.parentElement.scrollTop, 0);
console.log("PASS newest cutoff wins; isolated pagination and role evidence");

const late = controller.sync(panel, true);
calls.at(-1).resolve(detail(35));
await late;
assert.match(panel.innerHTML, /35 Token/);
assert.match(panel.innerHTML, /总览为 25 Token，同一时段的账本已变化/);
assert.doesNotMatch(panel.innerHTML, /小计相符/);
const wrongClock = controller.sync(panel, true);
calls.at(-1).resolve(detail(25, stamp(2001)));
await wrongClock;
assert.match(panel.innerHTML, /统计时段不同/);
const failed = controller.sync(panel, true);
calls.at(-1).reject(new Error("network"));
await failed;
assert.match(panel.innerHTML, /读取失败，请刷新归属，显示上次明细/);
const recovered = controller.sync(panel, true);
calls.at(-1).resolve(detail(25));
await recovered;
assert.match(panel.innerHTML, /与总览小计相符/);
ledger.scope = "some_other_scope";
const independent = controller.sync(panel);
assert.ok(!calls.at(-1).path.includes("asOf"));
calls.at(-1).resolve(detail(25));
await independent;
assert.match(panel.innerHTML, /总览统计范围未对齐/);
console.log("PASS late arrivals, independent scope, timestamp mismatch and error recovery");
