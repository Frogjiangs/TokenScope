// What a supplier page already has when it is opened from the overview.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { runInNewContext } from "node:vm";
import { createSupplierStore, storeKey } from "../../src/TokenScope.App/wwwroot/supplier-store.js";

const app = await readFile(new URL("../../src/TokenScope.App/wwwroot/app.js", import.meta.url), "utf8");
const source = app.slice(app.indexOf("function acceptQuotaHistory("), app.indexOf("function quotaHistoryReadIsCurrent("))
  + app.slice(app.indexOf("function codexGlanceKey("), app.indexOf('window.addEventListener("tokenscope:glance-prewarm"'));

function openAiPage(store) {
  const asked = [], kept = [], drawn = [];
  const state = { quotaHistory: null, quotaHistoryLoading: false, quotaHistoryLastSuccess: 0,
    cacheProvenance: {}, auxiliarySliceLastSuccess: {} };
  const [prewarm, adopt] = runInNewContext(source + "\n[prewarmCodexGlance, adoptCodexGlancePrewarm]", {
    view: "full", token: "abc", state, document: { hidden: false, body: { dataset: { provider: "overview" } } }, Date,
    api: path => new Promise((resolve, reject) => asked.push({ path, resolve, reject })),
    quotaHistoryGeneration: 0, lastGoodDashboardCache: { slices: {} },
    codexGlanceReads: () => [{ kind: "quotaHistory", generation: 0, range: "7", requestKey: "days=1", path: "/api/v1/quota/history?days=1" }],
    codexGlanceBridge: { storeKey, store: store ?? { put: (key, value) => kept.push([key.route, value]) } },
    renderQuotaHistory: () => drawn.push(state.quotaHistory), saveLastGoodDashboardSlice() {}, cycleAccount: () => null, liveQuota: {},
  });
  return { asked, kept, drawn, state, prewarm, adopt, paths: () => asked.map(request => request.path) };
}
const settled = () => new Promise(done => setImmediate(done));
test("a panel that could not be read ahead is left to the opened page", async () => {
  const page = openAiPage(), done = page.prewarm();
  assert.deepEqual(page.paths(), ["/api/v1/quota/history?days=1"], "The counts of the usage card are in the packet the overview has.");
  page.asked[0].reject(new Error("offline"));
  await done;
  assert.deepEqual([page.kept, page.drawn], [[], []]);
});

test("a quota history as large as in daily use is still there when the OpenAI page opens", async () => {
  // 563 KB on 2026-12-21. Refused by the store it was read ahead, thrown away and read again on opening.
  const page = openAiPage(createSupplierStore({ fetchJson() {}, navigationId: "page", storage: null }));
  const history = { points: Array.from({ length: 5930 }, (_, i) => ({ observedAt: new Date(1797800000000 + i * 60000).toISOString(), usedPercent: 12.5, resetsAt: "2026-12-24T03:00:00Z" })) };
  assert.ok(JSON.stringify(history).length > 562000);
  const done = page.prewarm(), request = path => page.asked.filter(sent => sent.path.startsWith(path));
  request("/api/v1/quota/history")[0].resolve(history);
  await done;
  page.adopt();
  assert.deepEqual(page.drawn, [history]);
  assert.equal(request("/api/v1/quota/history").length, 1);
});
