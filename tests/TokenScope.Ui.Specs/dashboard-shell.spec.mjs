import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { runInNewContext } from "node:vm";
import * as quota from "../../src/TokenScope.App/wwwroot/quota-figures.js";

const source = await readFile(new URL("../../src/TokenScope.App/wwwroot/app.js", import.meta.url), "utf8");
function section(start, stop) {
  const a = source.indexOf(start), b = source.indexOf(stop, a);
  assert.ok(a >= 0 && b > a, start);
  return source.slice(a, b);
}
const helpers = section("const quotaSourceLabels =", "function renderQuota(");
const { quotaObservedLabel, quotaWindowStatus, quotaRemainingPercent, quotaWindowRow } =
  runInNewContext(helpers + "\n({quotaObservedLabel,quotaWindowStatus,quotaRemainingPercent,quotaWindowRow})",
    { ...quota, escapeHtml: String, resetLabel: String });

test("a grid resize keeps the visible forecast retry in place without pulling the reader back", () => {
  let top = 124, inForecast = true;
  const active = {
    closest: () => inForecast,
    getBoundingClientRect: () => ({ top, bottom: top + 40 }),
  };
  const document = { activeElement: active };
  const scrolls = [];
  const anchor = runInNewContext(
    section("function forecastLayoutAnchor(", "function refreshLayoutMasonry(") + "\nforecastLayoutAnchor",
    { document, window: { innerHeight: 900, scrollBy: command => scrolls.push(command.top) },
      $: () => ({ getBoundingClientRect: () => ({ bottom: 114 }) }) });
  const retain = anchor();
  top = 1804;
  retain();
  assert.deepEqual(scrolls, [1680]);
  assert.equal(anchor(), undefined);
  top = 62;
  assert.equal(anchor(), undefined);
  top = 124;
  anchor()(); // The browser already kept the button in place.
  const moved = anchor();
  document.activeElement = null;
  top = 312;
  moved();
  document.activeElement = active;
  inForecast = false;
  assert.equal(anchor(), undefined);
  assert.deepEqual(scrolls, [1680]);
});

test("quota time is the selected window's observation, not the transport time", () => {
  const window = {
    windowName: "primary", windowMinutes: 300, usedPercent: 21,
    observedAt: "2026-10-12T10:05:11Z", fetchedAt: "2026-10-12T10:17:22Z",
    resetsAt: "2099-10-12T12:00:00Z", source: "codex_app_server_v2",
  };
  const row = quotaWindowRow(window.windowName, window);
  assert.match(row, /79\.0% 剩余/);
  assert.match(row, /观测 [^·]*:11 · 抓取 [^<]*:22/);
  assert.match(quotaObservedLabel({ ...window, observedAt: null }), /未报告/);
  assert.equal(quotaWindowStatus({ ...window, resetsAt: null }).label, "缺重置时刻");
  assert.equal(quotaWindowStatus({ ...window, resetsAt: "2000-01-01T00:00:00Z" }).label, "已过重置点");
  assert.equal(quotaWindowStatus({ ...window, hasConflict: true }, true).className, "conflict");
  assert.equal(quotaWindowStatus(window, true).className, "stale");
  assert.equal(quotaRemainingPercent(null), null);
  assert.equal(quotaRemainingPercent({ usedPercent: 100 }), 0);
  assert.equal(quotaRemainingPercent({ usedPercent: 0 }), 100);
});

test("a recovered quota probe keeps historical failures without making them current", () => {
  const link = { dataset: {}, textContent: "" };
  const { quotaCollectionStatus, diagnosticPriority } = runInNewContext(
    section("function diagnosticPriority(", "function renderLiveReadStatus(")
      + section("function quotaCollectionStatus(", "let lastDiagnosticsMarkup")
      + "\n({quotaCollectionStatus, diagnosticPriority})",
    { state: { cacheProvenance: {} }, $: () => link, formatSessionTimestamp: x => x });
  const probe = { sourceId: "codex-app-server-quota", normalizedState: "degraded", stateLabel: "降级",
    item: { state: "degraded", parseErrors: 2, lastSuccessAt: "01:03" } };
  const local = { sourceId: "codex-local-jsonl", normalizedState: "healthy", stateLabel: "正常", item: {} };
  assert.equal(quotaCollectionStatus([local, probe]), probe);
  assert.match(link.textContent, /官方额度采集降级 · 上次成功 01:03/);
  assert.equal(diagnosticPriority(probe), 1);
  const recovered = { ...probe, normalizedState: "healthy", stateLabel: "正常", item: { ...probe.item, state: "healthy" } };
  assert.equal(diagnosticPriority(recovered), 3);
  assert.equal(diagnosticPriority({ ...local, item: { parseErrors: 2 } }), 1);
  quotaCollectionStatus([local]);
  assert.match(link.textContent, /状态未报告/);
  assert.doesNotMatch(link.textContent, /01:03/);
});
