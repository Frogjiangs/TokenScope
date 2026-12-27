// What stands between opening the page and the overview's first packet: requests for charts nobody
// sees. Offline: the functions run in a VM, nothing is fetched.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { test } from "node:test";
import { runInNewContext } from "node:vm";

const read = name => readFile(new URL("../../src/TokenScope.App/wwwroot/" + name, import.meta.url), "utf8");
const [app, providers] = await Promise.all(["app.js", "providers.js"].map(read));

function part(source, start, stop) {
  const i = source.indexOf(start), j = source.indexOf(stop, i + start.length);
  assert.ok(i >= 0 && j > i, "Not found: " + start);
  return source.slice(i, j);
}

test("a fresh open leaves the OpenAI charts alone until the page is known to show them", () => {
  const source = part(app, "function startGlanceChartFirstReads()", "function initializeAdvancedAnalyticsControls()");
  const open = provider => {
    const reads = [];
    const covered = runInNewContext(source + "\nstartGlanceChartFirstReads()", {
      token: "fixture", view: "full", Date,
      document: { hidden: false, body: { dataset: provider ? { provider } : {} } },
      state: { telemetrySliceDirty: {}, lastTelemetrySliceRefresh: {}, cacheProvenance: {}, auxiliaryHistoryRevision: 0 },
      // No provider is named yet, so the style sheet hides nothing and every card has a box.
      dashboardCardIsVisible: () => true, advancedAnalyticsCardIsVisible: () => true,
      historySeriesPath: () => "/api/v1/history/series", quotaHistoryReadIsCurrent: () => false,
      refreshHistorySeriesOnly: () => { reads.push("history"); }, refreshQuotaHistory: () => { reads.push("quota"); },
    });
    return { covered, reads };
  };
  for (const provider of [undefined, "overview", "claude", "t3", "deepseek"])
    assert.deepEqual(open(provider), { covered: false, reads: [] }, String(provider));
  assert.deepEqual(open("codex"), { covered: true, reads: ["history", "quota"] });
  assert.match(app, /addEventListener\("tokenscope:codex-opened", \(\) => \{ startGlanceChartFirstReads\(\); \}\)/);
});

test("only a page that opens on OpenAI says so", () => {
  const source = part(providers, "function initializeProviderSwitch()", "// The two time ranges are independent.");
  const open = ({ remembered = null, supplier = "" } = {}) => {
    const events = [], providerState = { provider: "codex" };
    const node = { hidden: true, addEventListener() {} };
    runInNewContext(source + "\ninitializeProviderSwitch()", {
      $: () => node, viewMode: "full", document: {}, activeGlanceView: null, URL,
      location: { href: "http://127.0.0.1/" + (supplier && "?supplier=" + supplier) },
      history: { state: null, replaceState() {} }, readViewSession: () => remembered,
      suppliers: { overview: {}, openai: {}, anthropic: {}, deepseek: {}, google: {} },
      MutationObserver: class { observe() {} }, syncSourceStatus() {}, prefetchGlance() {}, providerState,
      applyProvider(id) { providerState.provider = id === "openai" ? "codex" : id; },
      Event: class { constructor(type) { this.type = type; } },
      window: { dispatchEvent: event => events.push(event.type) },
    });
    return events;
  };
  assert.deepEqual(open(), []);
  assert.deepEqual(open({ remembered: "google" }), []);
  assert.deepEqual(open({ remembered: "openai" }), ["tokenscope:codex-opened"]);
  assert.deepEqual(open({ supplier: "openai" }), ["tokenscope:codex-opened"]);
});
