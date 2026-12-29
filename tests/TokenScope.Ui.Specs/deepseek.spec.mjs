import test from "node:test";
import assert from "node:assert/strict";
import * as deep from "../../src/TokenScope.App/wwwroot/deepseek.js";

const one = { channel: "O1", model: "Flash", exact: 40, input: 10, cached: 22, output: 8 };
const two = { channel: "G2", model: "Flash", exact: 60, input: 20, cached: 31, output: 9 };
const usage = (details, exact = 100, coverage = "complete") => ({ exact, parts: [
  { provider: "anthropic", exact: 700, details: [{...one, exact: 700}] },
  { provider: "deepseek", exact, coverage, details },
] });
const totals = (period, filter = null) => deep.routeUsage(period, filter);

test("each lane selects the same facts for its headline, split and detail table", () => {
  const period = usage([one, two]);
  const selected = totals(period, "G2");
  assert.deepEqual(selected.rows, [two]);
  assert.equal(selected.amount, 60);
  assert.deepEqual(selected.split, [20,31,9]);
  assert.equal(totals(period).amount, 100);
  assert.deepEqual(totals(period).split, [30,53,17]);
  assert.deepEqual(totals(usage([one, {...two, channel: "O1"}]), "O1").split, [30,53,17]);
});
test("a rolled up count cannot invent a zero for missing rows or partial fields", () => {
  assert.deepEqual(totals(usage([])).split, [null,null,null]);
  assert.equal(totals(usage([]), "G3").amount, null);
  assert.equal(totals(usage([one, two], 100, "partial"), "G3").amount, null);
  assert.deepEqual(totals(usage([one, {...two, cached: null}])).split, [30,null,17]);
  assert.equal(totals(usage([one, two]), "G3").amount, 0);
  assert.deepEqual(totals(usage([], 0)).split, [0,0,0]);
  assert.equal(totals(null).amount, null);
  assert.deepEqual(totals(usage([{...one,exact:null}], null)).split, [null,null,null]);
});
test("unrecognized channels remain visible without being merged into an identified route", () => {
  const period = usage([one, {...two, channel: "unknown"}], 100, "partial");
  assert.equal(totals(period, "unknown").amount, 60);
  assert.equal(totals(period, "O1").amount, 40);
  assert.equal(totals(period, "G1").amount, null);
});
test("a filtered lane with missing counts is marked partial and keeps its verified counts", () => {
  const period = usage([{...one, missing: 1}, {...two, missing: 3}], 100, "partial");
  const o1 = totals(period, "O1");
  assert.equal(o1.amount, 40);
  assert.deepEqual(o1.split, [10,22,8]);
  assert.equal(o1.missing, 1);
  assert.equal(o1.partial, true);
  assert.equal(deep.partialLabel(o1), "部分 · 缺 1 条计数");
  const g2 = totals(period, "G2");
  assert.equal(g2.missing, 3);
  const all = totals(period);
  assert.equal(all.missing, 4);
  assert.equal(all.partial, true);
  const clean = totals(usage([one, two]), "G2");
  assert.equal(clean.partial, false);
  assert.equal(clean.missing, 0);
  assert.equal(deep.partialLabel(clean), "");
});
test("missing exact stays partial and unknown is not reported as zero", () => {
  const mixed = usage([one, {...two, exact: null, missing: 2}], 100, "partial");
  const g2 = totals(mixed, "G2");
  assert.equal(g2.amount, null);
  assert.deepEqual(g2.split, [null, null, null]);
  assert.equal(g2.partial, true);
  assert.equal(g2.missing, 2);
  assert.equal(deep.partialLabel(g2), "部分 · 缺 2 条计数");
  const partialLane = totals(usage([{...one, exact: 40}, {...one, model: "Pro", exact: null, missing: 2}], 100, "partial"), "O1");
  assert.equal(partialLane.amount, 40);
  assert.deepEqual(partialLane.split, [10,22,8]);
  assert.equal(partialLane.partial, true);
  assert.equal(partialLane.missing, 2);
  const unknown = totals(usage([{...one, exact: null}], null, "partial"), "O1");
  assert.equal(unknown.amount, null);
  assert.equal(unknown.missing, null);
  assert.doesNotMatch(deep.partialLabel(unknown), /0/);
  assert.match(deep.partialLabel(unknown), /部分/);
  const zero = totals(usage([{...one, exact: 0, input: 0, cached: 0, output: 0, missing: 1}], 0, "partial"), "O1");
  assert.equal(zero.amount, 0);
  assert.deepEqual(zero.split, [0,0,0]);
  assert.equal(zero.partial, true);
  assert.equal(zero.missing, 1);
  const absent = totals(usage([{...one, missing: 1}], 40, "partial"), "G3");
  assert.equal(absent.amount, null);
  assert.equal(absent.partial, false);
  assert.equal(totals(usage([{...one, missing: 1}], 40, "complete"), "G3").amount, null);
});
test("a successful response without a provider bucket shows no records and manual retry", () => {
  const none = deep.chartStatus({ hasHeader: true, outcome: "success", loading: false, refreshPending: false, retried: 0, hasBuckets: false });
  assert.equal(none.emptyText, "暂无记录");
  assert.equal(none.retry, true);
  assert.equal(none.pending, false);
  const ready = deep.chartStatus({ hasHeader: true, outcome: "success", loading: false, refreshPending: false, retried: 0, hasBuckets: true });
  assert.equal(ready.retry, false);
  assert.equal(ready.pending, false);
  assert.notEqual(ready.emptyText, "暂无记录");
  const waiting = deep.chartStatus({ hasHeader: true, outcome: "accepted", loading: false, refreshPending: true, retried: 0, hasBuckets: false });
  assert.equal(waiting.pending, true);
  assert.equal(waiting.retry, false);
  const capped = deep.chartStatus({ hasHeader: true, outcome: "accepted", loading: false, refreshPending: true, retried: 4, hasBuckets: false });
  assert.equal(capped.delay, true);
  assert.equal(capped.retry, true);
  const failed = deep.chartStatus({ hasHeader: false, outcome: "failed", loading: false, refreshPending: false, retried: 0, hasBuckets: false });
  assert.equal(failed.failed, true);
  assert.equal(failed.retry, true);
});
test("lane buttons name the id, provider, verified count and gap and point to detail filtering", () => {
  const exact = n => String(n);
  const clean = deep.laneLabel("G2", "Go 2", totals(usage([one, two]), "G2"), exact);
  assert.match(clean, /^G2 Go 2 · 用了 60 Token · 点击筛选下方构成和模型明细/);
  assert.match(clean, /Token 流图始终为全部线路/);
  assert.doesNotMatch(clean, /缺 \d+ 条|缺计数/);
  const gap = deep.laneLabel("O1", "Ollama 1",
    totals(usage([{ ...one, missing: 1 }, two], 100, "partial"), "O1"), exact);
  assert.match(gap, /^O1 Ollama 1 · 用了 40 Token · 部分 · 缺 1 条计数/);
  const absent = deep.laneLabel("G3", "Go 3", totals(usage([one], 40, "partial"), "G3"), exact);
  assert.match(absent, /^G3 Go 3 · 未报告用量 · 点击筛选/);
  assert.doesNotMatch(absent, /0 Token/);
  assert.equal(deep.laneLabel("unknown", "未分线路", { amount: 60 }, exact).split(" · ")[0], "未分线路");
});
test("the source note is short and keeps the real missing and fallback counts", () => {
  const plain = deep.sourceNote({ missing: 0, fallback: 0 });
  assert.equal(plain, "O1/O2 来自 Claude Code，G1–G3 来自 OpenCode。");
  assert.doesNotMatch(plain, /1214|标准 Flash|缺完整计数|T3/);
  assert.equal(deep.sourceNote({ missing: 0, fallback: 4 }),
    "O1/O2 来自 Claude Code，G1–G3 来自 OpenCode。4 轮采用 T3 完整计数。");
  assert.equal(deep.sourceNote({ missing: 3, fallback: 0 }),
    "O1/O2 来自 Claude Code，G1–G3 来自 OpenCode。3 条缺少完整计数，未计入合计。");
  assert.equal(deep.sourceNote({ missing: 2, fallback: 4 }),
    "O1/O2 来自 Claude Code，G1–G3 来自 OpenCode。4 轮采用 T3 完整计数。2 条缺少完整计数，未计入合计。");
  assert.equal(deep.sourceNote(), plain);
});
test("count state separates ready, true zero, partial, missing, previous, loading and failure", () => {
  const read = (selected, options = {}) => {
    const info = totals(selected?.value);
    return deep.countState({
      hasEntry: !!selected, hasHeader: options.hasHeader ?? !!selected, failed: !!options.failed,
      persisted: selected?.provenance === "persisted", amount: info.amount,
      missing: info.missing, partial: info.partial,
    });
  };
  const entry = (details, exact, coverage, provenance = "live") =>
    ({ value: usage(details, exact, coverage), provenance });
  assert.equal(deep.countState(), "loading");
  assert.equal(read(undefined), "loading");
  assert.equal(read(undefined, { hasHeader: true }), "missing");
  assert.equal(read(undefined, { failed: true }), "failed");
  assert.equal(read(entry([one, two], 100, "complete")), "ready");
  assert.equal(read(entry([], 0, "complete")), "ready");
  assert.equal(read(entry([{ ...one, exact: 0, input: 0, cached: 0, output: 0 }], 0, "complete")), "ready");
  assert.equal(read(entry([one, two], 100, "partial")), "partial");
  assert.equal(read(entry([one], 40, "partial")), "partial");
  assert.equal(read(entry([], 0, "partial")), "partial");
  assert.equal(read(entry([{ ...one, missing: 1 }, two], 100, "partial")), "partial");
  assert.equal(read(entry([{ ...one, exact: 0, input: 0, cached: 0, output: 0, missing: 1 }], 0, "partial")), "missing");
  assert.equal(read(entry([{ ...one, exact: null, missing: 2 }, two], null, "partial")), "missing");
  assert.equal(read(entry([one, two], 100, "complete", "persisted")), "previous");
  assert.equal(read(entry([one, two], 100, "complete", "persisted"), { failed: true }), "failed");
  assert.equal(read(entry([one, two], 100, "complete"), { failed: true }), "failed");
});
test("state changes update the root dataset and dispatch a bubbling data-free event", () => {
  const events = [];
  const root = { dataset: {}, dispatchEvent(event) { events.push(event); return true; } };
  assert.equal(deep.publishCountState(root, "loading", undefined), true);
  assert.equal(root.dataset.countState, "loading");
  assert.equal(events.length, 1);
  assert.equal(events[0].type, "tokenscope:deepseek-state");
  assert.equal(events[0].bubbles, true);
  assert.deepEqual(events[0].detail, { state: "loading" });
  assert.equal(deep.publishCountState(root, "loading", "loading"), false);
  assert.equal(events.length, 1);
  assert.equal(deep.publishCountState(root, "ready", "loading"), true);
  assert.equal(root.dataset.countState, "ready");
  assert.equal(events.length, 2);
  assert.deepEqual(events[1].detail, { state: "ready" });
  // The header names the days, so another period is told even if it is as complete.
  assert.equal(deep.publishCountState(root, "ready", "ready", "今日"), true);
  assert.equal(deep.publishCountState(root, "ready", "ready", "今日"), false);
  assert.equal(deep.publishCountState(root, "ready", "ready", "昨日"), true);
  assert.equal(root.dataset.countPeriod, "昨日");
  const silent = { dataset: {} };
  assert.equal(deep.publishCountState(silent, "missing", undefined), true);
  assert.equal(silent.dataset.countState, "missing");
});
