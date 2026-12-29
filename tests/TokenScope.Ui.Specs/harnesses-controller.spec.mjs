// r48 PR-3 — pure Node specs for the live By Harness controller, 4-endpoint
// state machine, 429 Retry-After cooldown preservation, sequence-token race
// protection, zero-secret OTLP snippet rendering/copying, and end-to-end
// desktop/frontend wiring invariants.

import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { test } from "node:test";
import { Document, Event, problems } from "../review-rv2/dom.mjs";
import {
  HARNESS_ENDPOINTS,
  HARNESS_RANGES,
  HARNESSES_STYLESHEET_HREF,
  buildHarnessOverviewUrl,
  buildHarnessSourcesUrl,
  createHarnessesController,
  extractBootstrapHarnessSummary,
  mountHarnessesController,
  normalizeHarnessRange,
  parseRetryAfterSeconds,
  prepareOverviewForProjection,
  wrapKnownExactHarnessMap,
} from "../../src/TokenScope.App/wwwroot/harnesses-controller.js";
import {
  formatCompactHarnessStrip,
  projectHarnessPanelRows,
  projectHarnessShareBars,
  shouldShowHarnessDimensionToggle,
} from "../../src/TokenScope.App/wwwroot/harnesses-panel.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { bootstrap as bootstrapRoute, wirePacket } from "./supplier-store.spec.mjs";

const indexHtml = readFileSync(
  new URL("../../src/TokenScope.App/wwwroot/index.html", import.meta.url),
  "utf8",
);
const providersJs = readFileSync(
  new URL("../../src/TokenScope.App/wwwroot/providers.js", import.meta.url),
  "utf8",
);
const firstReadsJs = readFileSync(
  new URL("../../src/TokenScope.App/wwwroot/first-reads.js", import.meta.url),
  "utf8",
);
const appXamlCs = readFileSync(
  new URL("../../src/TokenScope.App/App.xaml.cs", import.meta.url),
  "utf8",
);
const hostCs = readFileSync(
  new URL("../../src/TokenScope.Core/Hosting/LocalDashboardHost.cs", import.meta.url),
  "utf8",
);
const hostHarnessesCs = readFileSync(
  new URL("../../src/TokenScope.Core/Hosting/LocalDashboardHost.Harnesses.cs", import.meta.url),
  "utf8",
);
const discoveryCs = readFileSync(
  new URL("../../src/TokenScope.Core/Harnesses/HarnessDiscoveryService.cs", import.meta.url),
  "utf8",
);
const storeCs = readFileSync(
  new URL("../../src/TokenScope.Core/Harnesses/HarnessUsageStore.cs", import.meta.url),
  "utf8",
);
const agObsCs = readFileSync(
  new URL("../../src/TokenScope.Core/Hosting/LocalDashboardHost.AntigravityObservations.cs", import.meta.url),
  "utf8",
);
const docsDirUrl = new URL("../../docs/", import.meta.url);
const architectureMdUrl = new URL("../../docs/architecture.md", import.meta.url);
const sourceCollectorsMdUrl = new URL("../../docs/source-collectors.md", import.meta.url);
const panelCss = readFileSync(
  new URL("../../src/TokenScope.App/wwwroot/harnesses-panel.css", import.meta.url),
  "utf8",
);

const bd = totalTokens => ({
  freshInputTokens: totalTokens,
  cachedInputTokens: 0,
  cacheWrite5mTokens: 0,
  cacheWrite1hTokens: 0,
  outputTokens: 0,
  reasoningOutputTokens: 0,
  totalTokens,
});

function jsonResponse(body, { status = 200, headers = {} } = {}) {
  const headerMap = new Map(
    Object.entries(headers).map(([k, v]) => [k.toLowerCase(), String(v)]),
  );
  return {
    ok: status >= 200 && status < 300,
    status,
    headers: {
      get: name => headerMap.get(String(name).toLowerCase()) ?? null,
    },
    async json() {
      return structuredClone(body);
    },
  };
}

function makeFakeSchedule(initialNow = Date.parse("2026-12-27T13:30:00Z")) {
  let now = initialNow;
  let nextId = 0;
  const timers = new Map();

  const schedule = {
    setTimeout(fn, ms = 0) {
      const id = ++nextId;
      timers.set(id, { id, fn, at: now + Math.max(0, ms), interval: null });
      return id;
    },
    clearTimeout(id) {
      timers.delete(id);
    },
    setInterval(fn, ms = 1000) {
      const id = ++nextId;
      const step = Math.max(1, ms);
      timers.set(id, { id, fn, at: now + step, interval: step });
      return id;
    },
    clearInterval(id) {
      timers.delete(id);
    },
  };

  function tick(ms) {
    const target = now + ms;
    while (true) {
      let earliest = null;
      for (const timer of timers.values()) {
        if (timer.at <= target && (!earliest || timer.at < earliest.at || (timer.at === earliest.at && timer.id < earliest.id))) {
          earliest = timer;
        }
      }
      if (!earliest) break;
      now = earliest.at;
      if (earliest.interval !== null) {
        earliest.at = now + earliest.interval;
      } else {
        timers.delete(earliest.id);
      }
      earliest.fn();
    }
    now = target;
  }

  return { schedule, now: () => now, tick, pendingCount: () => timers.size };
}

function createDomMount() {
  const doc = new Document(indexHtml);
  const shell = doc.getElementById("app-shell");
  if (shell) shell.hidden = false;
  const overviewRoot = doc.getElementById("overview-dashboard");
  const root = doc.getElementById("ov-harnesses-root");
  assert.ok(overviewRoot, "index.html must include #overview-dashboard");
  assert.ok(root, "index.html must include #ov-harnesses-root");
  overviewRoot.hidden = false;
  return { doc, overviewRoot, root };
}

function dispatchClick(el) {
  const event = new Event("click", { bubbles: true, cancelable: true });
  el.dispatchEvent(event);
  return event;
}

function dispatchKey(el, key) {
  const event = new Event("keydown", { bubbles: true, cancelable: true });
  event.key = key;
  el.dispatchEvent(event);
  return event;
}

function twoHarnessOverview({ range = "today", tz = "Asia/Shanghai", t3 = 600000, cursor = 400000, aiderExact = 100, aiderEst = 400 } = {}) {
  const globalExact = t3 + cursor + aiderExact;
  return {
    range,
    tz,
    generatedAt: "2026-12-27T13:30:00Z",
    fromUtc: "2026-12-26T16:00:00Z",
    toUtc: "2026-12-27T13:30:00Z",
    activeEventCount: 12,
    activeSessionCount: 4,
    globalExactTokens: bd(globalExact),
    globalPartialTokens: bd(0),
    globalEstimatedTokens: bd(aiderEst),
    globalExactCostUsd: 1.25,
    globalEstimatedCostUsd: 0.01,
    isExactConserved: true,
    byHarness: [
      { harnessId: "t3_code", displayName: "T3 Code", sourceTier: 30, catalogSourceTier: 30, innerHarnessIds: ["codex_cli"], eventCount: 6, sessionCount: 2, exactTokens: bd(t3), partialTokens: bd(0), estimatedTokens: bd(0) },
      { harnessId: "cursor", displayName: "Cursor", sourceTier: 30, catalogSourceTier: 30, innerHarnessIds: [], eventCount: 4, sessionCount: 1, exactTokens: bd(cursor), partialTokens: bd(0), estimatedTokens: bd(0) },
      ...(aiderExact > 0 || aiderEst > 0 ? [{
        harnessId: "aider", displayName: "Aider", sourceTier: 20, catalogSourceTier: 40, innerHarnessIds: [], eventCount: 2, sessionCount: 1,
        exactTokens: bd(aiderExact), partialTokens: bd(0), estimatedTokens: bd(aiderEst),
      }] : []),
    ],
    byBillingProvider: [
      { billingProviderId: "openai", eventCount: 8, sessionCount: 3, exactTokens: bd(t3 + aiderExact), partialTokens: bd(0), estimatedTokens: bd(aiderEst) },
      { billingProviderId: "anthropic", eventCount: 4, sessionCount: 1, exactTokens: bd(cursor), partialTokens: bd(0), estimatedTokens: bd(0) },
    ],
    today: {
      fromUtc: "2026-12-26T16:00:00Z",
      toUtc: "2026-12-27T13:30:00Z",
      globalExactTokens: bd(globalExact),
      globalEstimatedTokens: bd(aiderEst),
      isExactConserved: true,
      byHarness: [
        { harnessId: "t3_code", displayName: "T3 Code", sourceTier: 30, catalogSourceTier: 30, eventCount: 6, exactTokens: bd(t3), estimatedTokens: bd(0) },
        { harnessId: "cursor", displayName: "Cursor", sourceTier: 30, catalogSourceTier: 30, eventCount: 4, exactTokens: bd(cursor), estimatedTokens: bd(0) },
        ...(aiderExact > 0 || aiderEst > 0 ? [{
          harnessId: "aider", displayName: "Aider", sourceTier: 20, catalogSourceTier: 40, eventCount: 2, exactTokens: bd(aiderExact), estimatedTokens: bd(aiderEst),
        }] : []),
      ],
    },
    last7dByHarness: {
      t3_code: t3 + 200000,
      cursor: cursor + 50000,
      ...(aiderExact > 0 ? { aider: aiderExact } : {}),
    },
  };
}

function twoHarnessSources() {
  return {
    generatedAt: "2026-12-27T13:30:00Z",
    sources: [
      { harnessId: "t3_code", displayName: "T3 Code", platformEnv: "windows", wslDistro: null, sourceTier: 30, installState: "active", dedupRole: "outer_attributed", lastActivityAt: "2026-12-27T13:25:00Z", errorCode: null },
      { harnessId: "cursor", displayName: "Cursor", platformEnv: "wsl", wslDistro: "Ubuntu-24.04", sourceTier: 30, installState: "active", dedupRole: "primary", lastActivityAt: "2026-12-27T13:20:00Z", errorCode: null },
      { harnessId: "aider", displayName: "Aider", platformEnv: "windows", wslDistro: null, sourceTier: 40, installState: "installed_idle", dedupRole: "estimated_fallback", lastActivityAt: "2026-12-27T13:10:00Z", errorCode: null },
    ],
  };
}

// ---------------------------------------------------------------------------
// 1. Pure helpers, exact-map wrapping (PREAUDIT #9), and opt-in bootstrap peeling
// ---------------------------------------------------------------------------

test("an unattached registry allows a failed cold history read to recover once, then stops", async t => {
  for (const mode of ["503", "network", "empty", "switch"]) {
    for (const first of ["sources", "overview"]) {
      let now = 0, healthy = false, gets = 0;
      const { root } = createDomMount();
      const c = createHarnessesController(root, {
        getToken: () => "synthetic", tz: "UTC", now: () => now,
        fetch: async url => {
          ++gets;
          const source = url.includes("/sources");
          if (source !== (first === "sources")) await new Promise(resolve => setImmediate(resolve));
          if (source) return jsonResponse({ attached:false, discoveryPending:false, sources:[] });
          if (mode === "empty") return jsonResponse({ activeHarnessCount:0, byHarness:[] });
          if (healthy) return jsonResponse(twoHarnessOverview({ aiderExact:0, aiderEst:0 }));
          if (mode === "network") throw new TypeError("offline");
          return jsonResponse({}, {status:503});
        }
      });
      t.after(() => c.dispose());
      await c.refresh();
      if (mode === "switch") {
        c.notifyOverviewUpdated({force:true});
        await c.refresh();
      }
      const before = gets;
      healthy = true;
      now = 14999;
      assert.equal(c.notifyOverviewUpdated(), false);
      now = 15000;
      assert.equal(c.notifyOverviewUpdated(), mode !== "empty");
      await new Promise(resolve => setImmediate(resolve));
      await new Promise(resolve => setImmediate(resolve));
      assert.equal(root.hidden, mode === "empty", first + "/" + mode);
      assert.equal(gets, before + (mode === "empty" ? 0 : 2));
      now = 61000;
      assert.equal(c.notifyOverviewUpdated(), false);
    }
  }
});

test("a disabled third tool cannot reappear in cached rows when the registry later omits it", async t => {
  const ids = ["cursor", "opencode", "cline"];
  const sources = n => ({ attached:true, discoveryPending:false, sources:ids.slice(0,n)
    .map(harnessId => ({harnessId, sourceTier:30, installState:"active"})) });
  const disabled = sources(3);
  disabled.sources[2].installState = "disabled";
  const data = n => ({
    range:"today", tz:"UTC", activeHarnessCount:n, generatedAt:"2026-12-27T13:30:00Z",
    globalExactTokens:bd(17*n), visibleExactTokens:bd(17*n), isExactConserved:true,
    byHarness:ids.slice(0,n).map(harnessId => ({harnessId, sourceTier:30, eventCount:1, exactTokens:bd(17)})),
    byBillingProvider:[{billingProviderId:"openai", exactTokens:bd(17*n)}],
    last7dByHarness:Object.fromEntries(ids.slice(0,n).map(id=>[id,17])),
  });
  for (const range of ["today","yesterday"]) for (const first of ["sources","overview"]) {
    let now = 0, post = false;
    const { root } = createDomMount();
    const c = createHarnessesController(root, {
      getToken: () => "synthetic", tz:"UTC", now: () => now,
      fetch:async url => {
        if (url.includes("/rescan")) { post = true; return jsonResponse(disabled); }
        const src = url.includes("/sources");
        if (src !== (first === "sources")) await new Promise(resolve=>setImmediate(resolve));
        if (src) return jsonResponse(sources(post && now < 121000 ? 2 : 3));
        if (post && now < 121000) return jsonResponse({}, {status:503});
        return jsonResponse({ ...(url.includes("yesterday") ? {...data(0),range,activeHarnessCount:3,
          last7dByHarness:data(3).last7dByHarness} : data(3)), today:data(3) });
      },
    });
    t.after(() => c.dispose());
    await c.refresh();
    c.setDimension("harness");
    if (range === "yesterday") await c.setRange(range);
    const rows = () => Array.from(root.querySelectorAll("tr[data-harness-id]"), tr=>tr.dataset.harnessId).sort();
    assert.deepEqual(rows(), [...ids].sort());
    await c.rescan();
    for (now of [15000, 61000, 121000]) {
      assert.equal(c.notifyOverviewUpdated(), true, first + "/" + range + "/" + now);
      await new Promise(resolve=>setImmediate(resolve));
      await new Promise(resolve=>setImmediate(resolve));
      assert.deepEqual(rows(), ids.slice(0, now < 121000 ? 2 : 3).sort());
      const expected = range === "yesterday" ? "0" : now < 121000 ? "34" : "51";
      assert.equal(root.querySelector("[data-visible-exact-total]")?.dataset.visibleExactTotal, expected);
    }
    now = 180000;
    assert.equal(c.notifyOverviewUpdated(), false);
  }
});

test("URL builders, Retry-After parser, and known-exact map normalization preserve T4 protection", () => {
  assert.deepEqual([...HARNESS_RANGES], ["today", "yesterday", "7d", "30d", "90d", "all"]);
  assert.equal(normalizeHarnessRange("7D"), "7d");
  assert.equal(normalizeHarnessRange("bogus"), "today");
  assert.equal(
    buildHarnessOverviewUrl("7d", "Asia/Shanghai"),
    "/api/v1/harnesses/overview?range=7d&tz=Asia%2FShanghai",
  );
  assert.equal(buildHarnessSourcesUrl(false), "/api/v1/harnesses/sources");
  assert.equal(buildHarnessSourcesUrl(true), "/api/v1/harnesses/sources?includeNotInstalled=true");

  const anchor = Date.parse("2026-12-27T13:30:00Z");
  assert.equal(parseRetryAfterSeconds("5", null, anchor), 5);
  assert.equal(parseRetryAfterSeconds("2.2", null, anchor), 3);
  assert.equal(parseRetryAfterSeconds("Sun, 27 Dec 2026 13:30:07 GMT", null, anchor), 7);
  assert.equal(parseRetryAfterSeconds(null, { retryAfterSeconds: 4 }, anchor), 4);
  assert.equal(parseRetryAfterSeconds("invalid", {}, anchor), 2);

  // PREAUDIT #9: known-exact scalar maps become { exactTokens: value } while generic T4 objects stay untouched.
  const wrapped = wrapKnownExactHarnessMap({
    t3_code: 800000,
    aider: 100,
    big: "9007199254740993",
    untrustedObj: { totalTokens: 400 },
  });
  assert.deepEqual(wrapped, {
    t3_code: { exactTokens: 800000 },
    aider: { exactTokens: 100 },
    big: { exactTokens: "9007199254740993" },
    untrustedObj: { totalTokens: 400 },
  });

  // Verify mixed-tier Aider (400 T4 estimated + 100 T2 exact in last7dByHarness) projects exact 100 in 7d column
  // while a generic `{ totalTokens: 400 }` object on a T4 harness remains blocked by harnesses-panel.js.
  const rawOverview = twoHarnessOverview({ aiderExact: 100, aiderEst: 400 });
  const beforeJson = JSON.stringify(rawOverview);
  const prepared = prepareOverviewForProjection(rawOverview);
  assert.equal(JSON.stringify(rawOverview), beforeJson, "prepareOverviewForProjection must not mutate input");
  const rows = projectHarnessPanelRows(prepared, twoHarnessSources(), { locale: "zh-CN" });
  const aiderRow = rows.find(row => row.harnessId === "aider");
  assert.equal(aiderRow.todayExact, "100");
  assert.equal(aiderRow.weekExact, "100", "wrapped known-exact scalar last7dByHarness.aider must survive T4 scalar guard");
  assert.equal(aiderRow.estimated, "400");

  const t4Blocked = prepareOverviewForProjection({
    range: "today",
    globalExactTokens: bd(600),
    isExactConserved: true,
    byHarness: [
      { harnessId: "t3_code", exactTokens: bd(600) },
      { harnessId: "aider", sourceTier: 40, estimatedTokens: bd(400), totalTokens: bd(400) },
    ],
    last7dByHarness: { t3_code: 600, aider: { totalTokens: 400 } },
  });
  const blockedRows = projectHarnessPanelRows(t4Blocked, { sources: [] });
  assert.equal(blockedRows.find(row => row.harnessId === "aider").weekExact, null, "generic totalTokens object must stay blocked");
});

test("extractBootstrapHarnessSummary peels opt-in summary without breaking supplier-store 16-key validation", async t => {
  const defaultPacket = wirePacket(bootstrapRoute + "?tz=UTC");
  assert.equal(Object.keys(defaultPacket).length, 16, "default bootstrap contract remains 16 top-level keys");

  const optInPacket = {
    ...defaultPacket,
    harnessSummary: {
      activeHarnessCount: 2,
      todayByHarness: { t3_code: 600000, aider: 100 },
      todayExactTokens: 600100,
      isExactConserved: true,
    },
  };

  // Without peeling, supplier-store rejects unknown extra key (strict 16-key check untouched).
  const storeStrict = createSupplierStore({
    fetchJson: async () => structuredClone(optInPacket),
    navigationId: "strict-check",
    schedule: { timeout: () => 1, cancel() {} },
  });
  t.after(() => storeStrict.dispose());
  assert.equal((await storeStrict.request(bootstrapRoute + "?tz=UTC")).reason, "schema");

  // After opt-in peeling, basePacket passes strict supplier-store validation and harnessSummary wraps exact maps.
  const { basePacket, harnessSummary } = extractBootstrapHarnessSummary(optInPacket);
  assert.equal(Object.keys(basePacket).length, 16);
  assert.equal(Object.hasOwn(basePacket, "harnessSummary"), false);
  assert.deepEqual(harnessSummary, {
    activeHarnessCount: 2,
    todayByHarness: { t3_code: { exactTokens: 600000 }, aider: { exactTokens: 100 } },
    todayExactTokens: 600100,
    isExactConserved: true,
  });

  const storeClean = createSupplierStore({
    fetchJson: async () => structuredClone(basePacket),
    navigationId: "clean-check",
    schedule: { timeout: () => 1, cancel() {} },
  });
  t.after(() => storeClean.dispose());
  assert.equal((await storeClean.request(bootstrapRoute + "?tz=UTC")).status, "accepted");
});

// ---------------------------------------------------------------------------
// 2. Single-harness (< 2) auto-hide
// ---------------------------------------------------------------------------

test("single harness (< 2) automatically hides the toggle bar and keeps zero hidden DOM or CSS overhead", async t => {
  const { doc, root, overviewRoot } = createDomMount();
  const fake = makeFakeSchedule();
  const calls = [];
  const controller = createHarnessesController(root, {
    overviewRoot,
    getToken: () => "tok-single",
    tz: "UTC",
    schedule: fake.schedule,
    now: fake.now,
    fetch: async (url, init) => {
      calls.push({ url, method: init.method, token: init.headers["X-TokenScope-Token"] });
      if (url.startsWith(HARNESS_ENDPOINTS.overview)) {
        return jsonResponse({
          range: "today",
          tz: "UTC",
          globalExactTokens: bd(500000),
          isExactConserved: true,
          byHarness: [
            { harnessId: "codex_cli", displayName: "Codex CLI", sourceTier: 10, exactTokens: bd(500000), estimatedTokens: bd(0) },
          ],
          today: {
            globalExactTokens: bd(500000),
            globalEstimatedTokens: bd(0),
            isExactConserved: true,
            byHarness: [{ harnessId: "codex_cli", exactTokens: bd(500000), estimatedTokens: bd(0) }],
          },
          last7dByHarness: { codex_cli: 500000 },
        });
      }
      if (url.startsWith(HARNESS_ENDPOINTS.sources)) {
        return jsonResponse({
          generatedAt: "2026-12-27T13:30:00Z",
          sources: [
            { harnessId: "codex_cli", displayName: "Codex CLI", platformEnv: "windows", sourceTier: 10, installState: "active", dedupRole: "primary" },
            { harnessId: "codex_cli", displayName: "Codex CLI", platformEnv: "wsl", wslDistro: "Ubuntu-24.04", sourceTier: 10, installState: "active", dedupRole: "primary" },
            { harnessId: "cursor", displayName: "Cursor", platformEnv: "windows", sourceTier: 30, installState: "not_installed", dedupRole: "outer_attributed" },
          ],
        });
      }
      throw new Error("Unexpected URL: " + url);
    },
  });
  t.after(() => controller.dispose());

  await controller.refresh();

  assert.equal(calls.length, 2);
  assert.ok(calls.every(c => c.token === "tok-single"));
  const st = controller.getState();
  assert.equal(st.showDimensionToggle, false, "one harness across Windows+WSL plus one not_installed must not show toggle");
  assert.equal(st.dimension, "provider");
  assert.equal(root.hidden, true, "single-harness user sees zero extra chrome");
  assert.equal(root.children.length, 0, "hidden single-harness mount must keep zero child containers");
  assert.equal(root.querySelector("table"), null, "hidden single-harness mount must not build hidden table");
  assert.equal(root.dataset.harnessDimension, undefined, "hidden mount must not write data-harness-dimension");
  assert.equal(overviewRoot.dataset.harnessDimension, undefined, "hidden mount must not touch overviewRoot dataset");
  assert.equal(
    doc.head.querySelector(`link[href="${HARNESSES_STYLESHEET_HREF}"]`),
    null,
    "hidden single-harness mount must not inject harnesses-panel.css",
  );

  // Attempting to force harness dimension when < 2 stays on provider with zero DOM side effects.
  assert.equal(controller.setDimension("harness"), "provider");
  assert.equal(root.hidden, true);
  assert.equal(root.children.length, 0);
});

// ---------------------------------------------------------------------------
// 3. Multi-harness (>= 2) toggle, 4 endpoints, range switching, keyboard nav
// ---------------------------------------------------------------------------

test("multi-harness (>= 2) displays toggle, switches By Provider | By Harness with keyboard nav, and fetches all 4 endpoints", async t => {
  const { doc, root, overviewRoot } = createDomMount();
  const fake = makeFakeSchedule();
  const requests = [];
  const clipboardWrites = [];
  const dimHistory = [];

  const controller = createHarnessesController(root, {
    overviewRoot,
    getToken: () => "tok-multi",
    tz: "Asia/Shanghai",
    locale: "zh-CN",
    schedule: fake.schedule,
    now: fake.now,
    clipboard: { writeText: async text => { clipboardWrites.push(text); } },
    onDimensionChange: dim => dimHistory.push(dim),
    fetch: async (url, init) => {
      requests.push({ url, method: init.method, cache: init.cache, token: init.headers["X-TokenScope-Token"] });
      if (url.startsWith(HARNESS_ENDPOINTS.overview)) {
        const range = new URL(url, "http://127.0.0.1").searchParams.get("range");
        return jsonResponse(twoHarnessOverview({ range, t3: range === "7d" ? 800000 : 600000 }));
      }
      if (url.startsWith(HARNESS_ENDPOINTS.sources)) {
        return jsonResponse(twoHarnessSources());
      }
      if (url === HARNESS_ENDPOINTS.rescan && init.method === "POST") {
        return jsonResponse({
          generatedAt: "2026-12-27T13:31:00Z",
          attached: true,
          throttled: false,
          inProgress: false,
          probedCount: 3,
          collectedCount: 1,
          installedSlotCount: 3,
          activeSlotCount: 2,
          eventsRead: 4,
          eventsInserted: 2,
          checkpointsFlushed: 1,
          registryWrites: 1,
          sources: twoHarnessSources().sources,
        });
      }
      if (url === HARNESS_ENDPOINTS.snippets) {
        return jsonResponse({
          generatedAt: "2026-12-27T13:31:00Z",
          port: 4319,
          endpoint: "http://127.0.0.1:4319",
          otlpEnabled: true,
          redacted: true,
          readOnly: true,
          notice: "Read-only redacted preview.",
          snippets: [
            {
              id: "claude_code",
              harnessId: "claude_code",
              title: "Claude Code",
              format: "bash",
              redacted: true,
              redactedPreview: 'export OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer <local-secret>"',
            },
          ],
        });
      }
      throw new Error("Unexpected request: " + init.method + " " + url);
    },
  });
  t.after(() => controller.dispose());

  await controller.refresh();

  assert.equal(root.hidden, false);
  assert.equal(controller.getState().showDimensionToggle, true);
  assert.equal(root.querySelector("[data-harness-dim-switch]").hidden, false);
  assert.equal(root.querySelector('[data-harness-dim="provider"]').getAttribute("aria-selected"), "true");
  assert.equal(root.querySelector('[data-harness-dim="harness"]').getAttribute("aria-selected"), "false");
  assert.equal(root.querySelector("#ov-harnesses-body").hidden, true, "panel starts collapsed in provider view");

  // Click "按工具" tab -> expands panel and updates attributes.
  dispatchClick(root.querySelector('[data-harness-dim="harness"]'));
  assert.equal(controller.getState().dimension, "harness");
  assert.equal(overviewRoot.dataset.harnessDimension, "harness");
  assert.equal(root.querySelector('[data-harness-dim="harness"]').getAttribute("aria-selected"), "true");
  assert.equal(root.querySelector("#ov-harnesses-body").hidden, false);
  assert.equal(root.querySelector("[data-harness-ranges]").hidden, false);
  assert.match(root.innerHTML, /T3 Code/);
  assert.match(root.innerHTML, /Cursor/);
  assert.match(root.innerHTML, /WSL · Ubuntu-24\.04/);
  assert.doesNotMatch(root.innerHTML, /\btitle\s*=/, "must never emit native title tooltips");

  // Keyboard navigation on dimension tabs: ArrowLeft switches back to provider and moves focus.
  const harnessTab = root.querySelector('[data-harness-dim="harness"]');
  const keyEvent = dispatchKey(harnessTab, "ArrowLeft");
  assert.equal(keyEvent.defaultPrevented, true);
  assert.equal(controller.getState().dimension, "provider");
  assert.equal(doc.activeElement.getAttribute("data-harness-dim"), "provider");

  // End key moves to harness tab.
  dispatchKey(doc.activeElement, "End");
  assert.equal(controller.getState().dimension, "harness");
  assert.equal(doc.activeElement.getAttribute("data-harness-dim"), "harness");
  assert.deepEqual(dimHistory, ["harness", "provider", "harness"]);

  // Click range button 7d -> requests GET /api/v1/harnesses/overview?range=7d&tz=Asia%2FShanghai.
  dispatchClick(root.querySelector('[data-harness-range="7d"]'));
  await new Promise(resolve => setImmediate(resolve));
  assert.ok(
    requests.some(r => r.method === "GET" && r.url === "/api/v1/harnesses/overview?range=7d&tz=Asia%2FShanghai"),
    "range switch must query overview with range=7d",
  );
  assert.equal(root.querySelector('[data-harness-range="7d"]').getAttribute("aria-pressed"), "true");

  // Click rescan button -> triggers POST /api/v1/harnesses/rescan + follow-up overview refresh.
  dispatchClick(root.querySelector("[data-rescan-button]"));
  await new Promise(resolve => setImmediate(resolve));
  await new Promise(resolve => setImmediate(resolve));
  assert.ok(requests.some(r => r.method === "POST" && r.url === HARNESS_ENDPOINTS.rescan));
  assert.match(root.querySelector("[data-harnesses-status]").textContent, /探测 3 项，活跃 2 项/);

  // Click "+ 接入更多工具 (OTLP)" -> fetches GET /api/v1/otel/snippets, opens drawer, copies redacted command.
  dispatchClick(root.querySelector('[data-action="open-otlp-drawer"]'));
  await new Promise(resolve => setImmediate(resolve));
  assert.ok(requests.some(r => r.method === "GET" && r.url === HARNESS_ENDPOINTS.snippets));
  assert.equal(root.querySelector("[data-otlp-drawer]").hidden, false);

  dispatchClick(root.querySelector('[data-copy-snippet="claude_code"]'));
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(clipboardWrites.length, 1);
  assert.match(clipboardWrites[0], /Bearer <local-secret>/);
  assert.ok(requests.every(r => r.cache === "no-store" && r.token === "tok-multi"));
});

// ---------------------------------------------------------------------------
// 4. POST /rescan attached=false gentle notice preserves existing list
// ---------------------------------------------------------------------------

test("POST /rescan attached=false shows gentle notice and keeps existing sources and overview", async t => {
  const { root } = createDomMount();
  const fake = makeFakeSchedule();
  const controller = createHarnessesController(root, {
    getToken: () => "tok-unattached",
    tz: "UTC",
    locale: "zh-CN",
    schedule: fake.schedule,
    now: fake.now,
    fetch: async (url, init) => {
      if (url.startsWith(HARNESS_ENDPOINTS.overview)) return jsonResponse(twoHarnessOverview({ tz: "UTC" }));
      if (url.startsWith(HARNESS_ENDPOINTS.sources)) return jsonResponse(twoHarnessSources());
      if (url === HARNESS_ENDPOINTS.rescan && init.method === "POST") {
        return jsonResponse({
          generatedAt: "2026-12-27T13:32:00Z",
          attached: false,
          throttled: false,
          inProgress: false,
          probedCount: 0,
          collectedCount: 0,
          installedSlotCount: 0,
          activeSlotCount: 0,
          eventsRead: 0,
          eventsInserted: 0,
          checkpointsFlushed: 0,
          registryWrites: 0,
          sources: [],
        });
      }
      throw new Error("Unexpected URL: " + url);
    },
  });
  t.after(() => controller.dispose());

  await controller.refresh();
  controller.setDimension("harness");
  const rowsBefore = root.querySelectorAll(".ov-harness-row").length;
  assert.equal(rowsBefore, 3);

  const outcome = await controller.rescan();
  assert.equal(outcome.ok, true);
  assert.equal(outcome.attached, false);
  assert.equal(controller.getState().attached, false);
  assert.equal(controller.getState().sources.sources.length, 3, "existing sources must never be cleared on attached=false");
  assert.equal(root.querySelectorAll(".ov-harness-row").length, 3, "rendered rows must remain intact");
  const statusEl = root.querySelector("[data-harnesses-status]");
  assert.equal(statusEl.hidden, false);
  assert.equal(statusEl.getAttribute("data-tone"), "info");
  assert.match(statusEl.textContent, /未挂接/);
});

// ---------------------------------------------------------------------------
// 5. 429 Too Many Requests + Retry-After cooldown countdown keeps existing data
// ---------------------------------------------------------------------------

test("429 + Retry-After starts cooldown countdown and never clears existing sources or totals", async t => {
  const { root } = createDomMount();
  const fake = makeFakeSchedule();
  let rescanMode = "rate_limited";

  const controller = createHarnessesController(root, {
    getToken: () => "tok-429",
    tz: "UTC",
    locale: "zh-CN",
    schedule: fake.schedule,
    now: fake.now,
    fetch: async (url, init) => {
      if (url.startsWith(HARNESS_ENDPOINTS.overview)) return jsonResponse(twoHarnessOverview({ tz: "UTC" }));
      if (url.startsWith(HARNESS_ENDPOINTS.sources)) return jsonResponse(twoHarnessSources());
      if (url === HARNESS_ENDPOINTS.rescan && init.method === "POST") {
        if (rescanMode === "rate_limited") {
          return jsonResponse(
            {
              error: "Harness rescan is rate-limited.",
              errorCode: "rescan_rate_limited",
              throttled: true,
              inProgress: false,
              retryAfterSeconds: 3,
            },
            { status: 429, headers: { "Retry-After": "3" } },
          );
        }
        return jsonResponse(
          {
            error: "A harness rescan is already in progress.",
            errorCode: "rescan_in_progress",
            throttled: true,
            inProgress: true,
            retryAfterSeconds: 2,
          },
          { status: 429 },
        );
      }
      throw new Error("Unexpected URL: " + url);
    },
  });
  t.after(() => controller.dispose());

  await controller.refresh();
  controller.setDimension("harness");
  const panelSnapshotBefore = root.querySelector("[data-harnesses-panel-host]").innerHTML;
  assert.match(panelSnapshotBefore, /T3 Code/);
  assert.match(panelSnapshotBefore, /Cursor/);
  assert.match(panelSnapshotBefore, /data-exact-total="1000100"/);

  const outcome = await controller.rescan();
  assert.equal(outcome.ok, false);
  assert.equal(outcome.status, 429);
  assert.equal(outcome.throttled, true);
  assert.equal(outcome.retryAfterSeconds, 3);
  assert.equal(controller.getState().cooldownRemainingSeconds, 3);

  // Existing rows and totals MUST remain intact!
  assert.equal(controller.getState().sources.sources.length, 3);
  assert.equal(root.querySelectorAll(".ov-harness-row").length, 3);
  assert.match(root.querySelector("[data-harnesses-panel-host]").innerHTML, /data-exact-total="1000100"/);

  const statusEl = root.querySelector("[data-harnesses-status]");
  const rescanBtn = root.querySelector("[data-rescan-button]");
  assert.equal(statusEl.hidden, false);
  assert.equal(statusEl.getAttribute("data-tone"), "cooldown");
  assert.match(statusEl.textContent, /3 秒/);
  assert.equal(rescanBtn.disabled, true);
  assert.equal(rescanBtn.textContent, "冷却中 (3s)");

  // Calling rescan again during active cooldown is client-guarded without clearing data.
  const skipped = await controller.rescan();
  assert.equal(skipped.skipped, true);
  assert.equal(skipped.retryAfterSeconds, 3);

  // Tick 1s -> 2s -> 3s and verify countdown ticks down cleanly to ready.
  fake.tick(1000);
  assert.equal(controller.getState().cooldownRemainingSeconds, 2);
  assert.equal(root.querySelector("[data-rescan-button]").textContent, "冷却中 (2s)");
  fake.tick(1000);
  assert.equal(controller.getState().cooldownRemainingSeconds, 1);
  assert.match(root.querySelector("[data-harnesses-status]").textContent, /1 秒/);
  fake.tick(1000);
  assert.equal(controller.getState().cooldownRemainingSeconds, 0);
  assert.equal(root.querySelector("[data-rescan-button]").disabled, false);
  assert.equal(root.querySelector("[data-rescan-button]").textContent, "重新发现本机工具");
  assert.equal(root.querySelector("[data-harnesses-status]").hidden, true);
  assert.equal(root.querySelectorAll(".ov-harness-row").length, 3);

  // Also verify 429 with inProgress=true and Retry-After fallback to JSON body.
  rescanMode = "in_progress";
  const inProgressOutcome = await controller.rescan();
  assert.equal(inProgressOutcome.status, 429);
  assert.equal(inProgressOutcome.inProgress, true);
  assert.equal(inProgressOutcome.retryAfterSeconds, 2);
  assert.match(root.querySelector("[data-harnesses-status]").textContent, /正在重新发现中.*2 秒/);
  assert.equal(root.querySelectorAll(".ov-harness-row").length, 3);
});

// ---------------------------------------------------------------------------
// 6. Out-of-order concurrent response discarding (sequence tokens) & error resilience
// ---------------------------------------------------------------------------

test("out-of-order concurrent responses and stale errors are strictly discarded by sequence token", async t => {
  const { root } = createDomMount();
  const fake = makeFakeSchedule();
  const pending = [];

  // Intentionally ignore AbortSignal in this test double so stale promises actually resolve/reject late.
  const controller = createHarnessesController(root, {
    getToken: () => "tok-race",
    tz: "UTC",
    locale: "zh-CN",
    schedule: fake.schedule,
    now: fake.now,
    fetch: (url, init) => new Promise((resolve, reject) => {
      pending.push({ url, method: init.method, resolve, reject });
    }),
  });
  t.after(() => controller.dispose());

  // 1) Overview race: Req #1 (today, 100k) starts before Req #2 (7d, 900k); Req #2 resolves first.
  const req1 = controller.loadOverview({ range: "today" });
  const req2 = controller.loadOverview({ range: "7d" });
  assert.equal(pending.length, 2);

  pending[1].resolve(jsonResponse(twoHarnessOverview({ range: "7d", tz: "UTC", t3: 500000, cursor: 400000, aiderExact: 0, aiderEst: 0 })));
  assert.equal((await req2).status, "ok");
  assert.equal(controller.getState().overview.range, "7d");
  assert.equal(controller.getState().overview.globalExactTokens.totalTokens, 900000);

  // Late Req #1 resolves with stale smaller numbers -> MUST be discarded!
  pending[0].resolve(jsonResponse(twoHarnessOverview({ range: "today", tz: "UTC", t3: 60000, cursor: 40000, aiderExact: 0, aiderEst: 0 })));
  assert.equal((await req1).status, "stale");
  assert.equal(controller.getState().overview.range, "7d");
  assert.equal(controller.getState().overview.globalExactTokens.totalTokens, 900000);

  // 2) Stale rejection from Req #3 after Req #4 succeeds -> must NOT surface an error or wipe data.
  pending.length = 0;
  const req3 = controller.loadOverview({ range: "30d" });
  const req4 = controller.loadOverview({ range: "90d" });
  pending[1].resolve(jsonResponse(twoHarnessOverview({ range: "90d", tz: "UTC", t3: 700000, cursor: 300000, aiderExact: 0, aiderEst: 0 })));
  assert.equal((await req4).status, "ok");
  pending[0].reject(new Error("late network failure"));
  assert.equal((await req3).status, "stale");
  assert.equal(controller.getState().overview.range, "90d");
  assert.equal(controller.getState().lastError, null);
  assert.equal(controller.getState().notice, null);

  // 3) Slow GET /sources started before POST /rescan must NOT overwrite newer rescan sources!
  pending.length = 0;
  const slowSources = controller.loadSources();
  const rescanPromise = controller.rescan();
  assert.equal(pending.length, 2);
  assert.equal(pending[0].method, "GET");
  assert.equal(pending[1].method, "POST");

  const freshSources = [
    { harnessId: "t3_code", displayName: "T3 Code", platformEnv: "windows", sourceTier: 30, installState: "active", dedupRole: "outer_attributed" },
    { harnessId: "opencode", displayName: "OpenCode", platformEnv: "windows", sourceTier: 10, installState: "active", dedupRole: "primary" },
  ];
  pending[1].resolve(jsonResponse({
    generatedAt: "2026-12-27T13:35:00Z",
    attached: true,
    throttled: false,
    inProgress: false,
    probedCount: 2,
    collectedCount: 0,
    installedSlotCount: 2,
    activeSlotCount: 2,
    eventsRead: 0,
    eventsInserted: 0,
    checkpointsFlushed: 0,
    registryWrites: 0,
    sources: freshSources,
  }));
  // Resolve follow-up overview triggered by attached rescan.
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(pending.length, 3);
  pending[2].resolve(jsonResponse(twoHarnessOverview({ range: "90d", tz: "UTC" })));
  await rescanPromise;
  assert.deepEqual(controller.getState().sources.sources.map(s => s.harnessId), ["t3_code", "opencode"]);

  // Now resolve the earlier slow GET /sources with stale list -> MUST be discarded!
  pending[0].resolve(jsonResponse({
    generatedAt: "2026-12-27T13:30:00Z",
    sources: [{ harnessId: "cursor", displayName: "StaleCursor", platformEnv: "windows", sourceTier: 30, installState: "active", dedupRole: "primary" }],
  }));
  assert.equal((await slowSources).status, "stale");
  assert.deepEqual(controller.getState().sources.sources.map(s => s.harnessId), ["t3_code", "opencode"]);

  // 4) Non-stale network failure preserves existing overview and sources without clearing them.
  pending.length = 0;
  const failedOverview = controller.loadOverview({ range: "all" });
  pending[0].reject(new Error("connection reset"));
  const failRes = await failedOverview;
  assert.equal(failRes.status, "error");
  assert.equal(controller.getState().overview.range, "90d", "last good overview must survive network error");
  assert.deepEqual(controller.getState().sources.sources.map(s => s.harnessId), ["t3_code", "opencode"]);
});

// ---------------------------------------------------------------------------
// 7. /api/v1/otel/snippets zero plaintext secret leak + Escape focus return
// ---------------------------------------------------------------------------

test("/api/v1/otel/snippets renders strictly redacted previews with zero plaintext secret leak", async t => {
  const { doc, root } = createDomMount();
  const fake = makeFakeSchedule();
  const clipboardWrites = [];
  const rawSecret = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
  const rawApiKey = "sk-proj-secretApiKeyShouldNeverLeak123456";
  let copyTextReads = 0;

  const controller = createHarnessesController(root, {
    getToken: () => "tok-otel",
    tz: "UTC",
    locale: "zh-CN",
    schedule: fake.schedule,
    now: fake.now,
    clipboard: { writeText: async text => { clipboardWrites.push(text); } },
    fetch: async url => {
      if (url.startsWith(HARNESS_ENDPOINTS.overview)) return jsonResponse(twoHarnessOverview({ tz: "UTC" }));
      if (url.startsWith(HARNESS_ENDPOINTS.sources)) return jsonResponse(twoHarnessSources());
      if (url === HARNESS_ENDPOINTS.snippets) {
        const snippetWithTrap = {
          id: "genai",
          harnessId: "otlp",
          title: "Generic GenAI (OTLP)",
          format: "bash",
          redacted: true,
          redactedPreview: `export OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer ${rawSecret}"\nexport OPENAI_API_KEY="${rawApiKey}"`,
          get copyText() {
            copyTextReads++;
            return `LEAKED=${rawSecret}`;
          },
        };
        // Return object directly without structuredClone so getter trap stays live.
        return {
          ok: true,
          status: 200,
          headers: { get: () => null },
          async json() {
            return {
              generatedAt: "2026-12-27T13:30:00Z",
              port: 4319,
              endpoint: "http://127.0.0.1:4319",
              otlpEnabled: true,
              redacted: true,
              readOnly: true,
              notice: "Read-only redacted preview.",
              snippets: [snippetWithTrap],
            };
          },
        };
      }
      throw new Error("Unexpected URL: " + url);
    },
  });
  t.after(() => controller.dispose());

  await controller.refresh();
  await controller.openOtlpDrawer();

  const drawer = root.querySelector("[data-otlp-drawer]");
  assert.equal(drawer.hidden, false);
  assert.equal(copyTextReads, 0, "copyText getter must never be accessed");
  assert.equal(root.innerHTML.includes(rawSecret), false, "raw Bearer secret must never render in DOM");
  assert.equal(root.innerHTML.includes(rawApiKey), false, "raw API key must never render in DOM");
  assert.match(root.innerHTML, /Bearer &lt;local-secret&gt;/);
  assert.match(root.innerHTML, /&lt;redacted-api-key&gt;/);

  // Explicit copy only puts the redacted preview onto clipboard.
  const copied = await controller.copySnippet("genai");
  assert.equal(copied, true);
  assert.equal(clipboardWrites.length, 1);
  assert.equal(clipboardWrites[0].includes(rawSecret), false);
  assert.equal(clipboardWrites[0].includes(rawApiKey), false);
  assert.match(clipboardWrites[0], /Bearer <local-secret>/);
  assert.match(clipboardWrites[0], /<redacted-api-key>/);

  // Escape closes drawer and restores focus to the open button.
  dispatchKey(doc, "Escape");
  assert.equal(root.querySelector("[data-otlp-drawer]").hidden, true);
  assert.equal(root.querySelector('[data-action="open-otlp-drawer"]').getAttribute("aria-expanded"), "false");
  assert.equal(doc.activeElement.getAttribute("data-action"), "open-otlp-drawer");
});

// ---------------------------------------------------------------------------
// 8. Static end-to-end wiring checks (Audit items #2 and #10)
// ---------------------------------------------------------------------------

test("mountHarnessesController auto-loads safely and handles 404 endpoints with zero DOM errors", async t => {
  const problemsBefore = problems.length;
  const { root } = createDomMount();
  const fake = makeFakeSchedule();
  const controller = mountHarnessesController(root, {
    getToken: () => "tok-404",
    tz: "UTC",
    schedule: fake.schedule,
    now: fake.now,
    fetch: async () => jsonResponse({ error: "not_found" }, { status: 404 }),
  });
  t.after(() => controller.dispose());

  await new Promise(resolve => setImmediate(resolve));
  await new Promise(resolve => setImmediate(resolve));

  assert.equal(root.hidden, true, "missing backend endpoints must leave container silently hidden");
  assert.equal(root.children.length, 0, "404 fallback must keep zero child containers");
  assert.equal(controller.getState().showDimensionToggle, false);
  assert.equal(fake.pendingCount(), 0, "404 fallback must not schedule discovery retries");
  assert.equal(problems.length, problemsBefore, "404 fallback must record zero listener errors");
});

// ---------------------------------------------------------------------------
// 9. P1-1 / P1-2 / P1-3 / P1-4 + Review Round-2 Regression Coverage
// ---------------------------------------------------------------------------

test("P1-1: stylesheet injects lazily only when visible and never duplicates", async t => {
  const { doc, root, overviewRoot } = createDomMount();
  const fake = makeFakeSchedule();
  let mode = "empty";
  const controller = createHarnessesController(root, {
    overviewRoot,
    getToken: () => "tok-lazy",
    tz: "UTC",
    schedule: fake.schedule,
    now: fake.now,
    fetch: async url => {
      if (mode === "empty") {
        return jsonResponse(url.endsWith("sources")
          ? { generatedAt: "2026-12-27T13:30:00Z", attached: false, discoveryPending: false, sources: [] }
          : { range: "today", tz: "UTC", globalExactTokens: bd(0), isExactConserved: true, byHarness: [], activeHarnessCount: 0 });
      }
      return jsonResponse(url.endsWith("sources") ? twoHarnessSources() : twoHarnessOverview({ tz: "UTC" }));
    },
  });
  t.after(() => controller.dispose());

  const countCssLinks = () => doc.head.querySelectorAll('link[rel="stylesheet"]')
    .filter(el => (el.getAttribute("href") ?? "").includes("harnesses-panel.css")).length;

  assert.equal(countCssLinks(), 0, "index.html head must not eagerly load harnesses-panel.css");
  await controller.refresh();
  assert.equal(root.hidden, true);
  assert.equal(root.children.length, 0);
  assert.equal(countCssLinks(), 0, "0-harness load must not inject harnesses-panel.css");
  assert.equal(fake.pendingCount(), 0, "attached=false must not schedule discovery retry");

  mode = "two";
  await controller.refresh();
  assert.equal(root.hidden, false);
  assert.equal(countCssLinks(), 1, "showing >= 2 harnesses must inject harnesses-panel.css once");
  controller.setDimension("harness");
  assert.equal(countCssLinks(), 1, "re-renders must never duplicate harnesses-panel.css");
});

test("P1-1: providers.js scheduleHarnessesMount skips without token, non-overview view, or before bootstrap ready", () => {
  const startIdx = providersJs.indexOf("let harnessesController = null;");
  const endIdx = providersJs.indexOf("// The compact page has one card", startIdx);
  assert.ok(startIdx >= 0 && endIdx > startIdx, "expected deferred harnesses mount helpers in providers.js");
  const helperSrc = providersJs.slice(startIdx, endIdx);

  // Verify structural guard conditions and asynchronous scheduling (never synchronous during initializeGlance).
  assert.match(helperSrc, /if \(viewMode !== "full" \|\| activeGlanceView !== "overview" \|\| !harnessesOverviewBootstrapped\) return;/);
  assert.match(helperSrc, /if \(!readToken\(\)\) return;/);
  assert.match(helperSrc, /harnessesMountTimer = setTimeout\(\(\) => \{/);
  assert.match(helperSrc, /if \(harnessesDisposed \|\| activeGlanceView !== "overview" \|\| !readToken\(\)\)/);
  assert.match(helperSrc, /clearTimeout\(harnessesMountTimer\)/);
});

test("P1-2: delayed 3s discovery auto-reveals without reload, stops once settled, and respects bounded retries", async t => {
  const { root } = createDomMount();
  const fake = makeFakeSchedule();
  let discovered = false;
  let calls = 0;

  const controller = mountHarnessesController(root, {
    getToken: () => "tok-delayed",
    tz: "UTC",
    schedule: fake.schedule,
    now: fake.now,
    fetch: async url => {
      calls++;
      if (url.endsWith("sources")) {
        return jsonResponse(discovered
          ? { ...twoHarnessSources(), attached: true, discoveryPending: false }
          : { generatedAt: "2026-12-27T13:30:00Z", attached: true, discoveryPending: true, sources: [] });
      }
      return jsonResponse(discovered
        ? twoHarnessOverview({ tz: "UTC" })
        : { range: "today", tz: "UTC", globalExactTokens: bd(0), isExactConserved: true, byHarness: [], activeHarnessCount: 0 });
    },
  });
  t.after(() => controller.dispose());

  await new Promise(resolve => setImmediate(resolve));
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(calls, 2);
  assert.equal(root.hidden, true);
  assert.equal(root.children.length, 0);
  assert.equal(fake.pendingCount(), 1, "discoveryPending=true must schedule bounded follow-up check");

  // At 1500ms first retry fires while discovery is still in initial 3s delay -> still empty, schedules 2nd retry.
  fake.tick(1500);
  await new Promise(resolve => setImmediate(resolve));
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(calls, 4);
  assert.equal(root.hidden, true);
  assert.equal(fake.pendingCount(), 1, "still pending -> schedules second bounded retry");

  // At 3000ms backend discovery completes -> at 3500ms (+2000ms) second retry fires,
  // observes discoveryPending: true -> false, and guarantees 1 post-discovery overview (total 7 GETs).
  discovered = true;
  fake.tick(2000);
  await new Promise(resolve => setImmediate(resolve));
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(calls, 7);
  assert.equal(root.hidden, false, "panel must auto-reveal after delayed discovery without user reload");
  assert.equal(controller.getState().showDimensionToggle, true);
  assert.equal(fake.pendingCount(), 0, "once visible, discovery retry timer must stop completely");

  // Advancing another 60s produces zero extra polls.
  fake.tick(60000);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(calls, 7);
});

test("P1-2: unified visibility covers historical/partial/estimated usage, short-window preservation, uninstalls, multi-slot and honest conservation", async t => {
  // Case A: Cursor today exact + Aider yesterday estimated (authoritative backend activeHarnessCount=2 on range=today)
  {
    const { root } = createDomMount();
    const controller = createHarnessesController(root, {
      getToken: () => "tok-hist",
      tz: "UTC",
      fetch: async url => {
        if (url.endsWith("sources")) {
          return jsonResponse({
            generatedAt: "2026-12-27T13:30:00Z",
            sources: [
              { harnessId: "cursor", displayName: "Cursor", platformEnv: "windows", sourceTier: 30, installState: "active", lastActivityAt: "2026-12-27T13:00:00Z" },
              { harnessId: "aider", displayName: "Aider", platformEnv: "windows", sourceTier: 40, installState: "installed_idle", lastActivityAt: "2026-12-26T18:00:00Z" },
            ],
          });
        }
        return jsonResponse({
          range: "today",
          tz: "UTC",
          activeHarnessCount: 2,
          globalExactTokens: bd(200),
          isExactConserved: true,
          byHarness: [{ harnessId: "cursor", exactTokens: bd(200), estimatedTokens: bd(0) }],
          last7dByHarness: { cursor: 200 },
        });
      },
    });
    t.after(() => controller.dispose());
    await controller.refresh();
    assert.equal(controller.getState().showDimensionToggle, true, "Cursor today exact + Aider yesterday usage (activeHarnessCount=2) must show toggle on initial today load");
    assert.equal(root.hidden, false);
  }

  // Case B: bootstrapSummary activeHarnessCount=2 is NOT overwritten by empty short-window today/7d overview,
  // but IS superseded by explicit activeHarnessCount=1 or empty range="all".
  {
    const { root } = createDomMount();
    let reply = { range: "today", tz: "UTC", globalExactTokens: bd(0), isExactConserved: true, byHarness: [], last7dByHarness: {} };
    const controller = createHarnessesController(root, {
      getToken: () => "tok-shortwin",
      tz: "UTC",
      fetch: async url => jsonResponse(url.endsWith("sources") ? { generatedAt: "2026-12-27T13:30:00Z", attached: true, discoveryPending: false, sources: [] } : reply),
    });
    t.after(() => controller.dispose());

    controller.applyBootstrapSummary({ activeHarnessCount: 2, todayByHarness: {}, todayExactTokens: 0, isExactConserved: true });
    assert.equal(controller.getState().showDimensionToggle, true);

    await controller.loadOverview({ range: "today" });
    assert.equal(controller.getState().showDimensionToggle, true, "empty today short window must preserve historical activeHarnessCount=2");

    reply = { range: "all", tz: "UTC", globalExactTokens: bd(0), isExactConserved: true, byHarness: [], last7dByHarness: {} };
    await controller.loadOverview({ range: "all" });
    assert.equal(controller.getState().showDimensionToggle, false, "empty all-history window clears stale bootstrap count");
  }

  // Case C: Overview arrives FIRST with 2 historical rows + default sources omits not_installed,
  // while backend activeHarnessCount=1 hides entry WITHOUT deleting rows or faking conservation.
  {
    const { root } = createDomMount();
    const controller = createHarnessesController(root, {
      getToken: () => "tok-retired",
      tz: "UTC",
      fetch: async url => {
        if (url.endsWith("sources")) {
          return jsonResponse({
            generatedAt: "2026-12-27T13:30:00Z",
            attached: true,
            discoveryPending: false,
            sources: [{ harnessId: "t3_code", displayName: "T3 Code", platformEnv: "windows", sourceTier: 30, installState: "active" }],
          });
        }
        return jsonResponse({
          range: "all",
          tz: "UTC",
          activeHarnessCount: 1,
          globalExactTokens: bd(1000),
          isExactConserved: true,
          byHarness: [
            { harnessId: "t3_code", exactTokens: bd(600), partialTokens: bd(0), estimatedTokens: bd(0) },
            { harnessId: "cursor", exactTokens: bd(400), partialTokens: bd(0), estimatedTokens: bd(0) },
          ],
        });
      },
    });
    t.after(() => controller.dispose());
    await controller.loadOverview({ range: "all" });
    await controller.loadSources();
    assert.equal(controller.getState().showDimensionToggle, false, "backend activeHarnessCount=1 must hide entry even when default sources omits retired cursor");
    assert.equal(controller.getState().overview.byHarness.length, 2, "must not delete historical rows from overview payload");
    assert.equal(root.hidden, true);
  }

  // Case D: Filtered not_installed rows in harnesses-panel NEVER falsely mark conservation verified.
  {
    const share = projectHarnessShareBars(
      {
        range: "all",
        globalExactTokens: bd(1000),
        isExactConserved: true,
        byHarness: [
          { harnessId: "t3_code", exactTokens: bd(600) },
          { harnessId: "cursor", exactTokens: bd(400) },
        ],
      },
      {
        sources: [
          { harnessId: "t3_code", installState: "active" },
          { harnessId: "cursor", installState: "not_installed" },
        ],
      },
    );
    assert.notEqual(share.conservationState, "verified", "filtered subset must never be marked verified against full-set globalExactTokens");
    assert.equal(share.conservationState, "mismatch");
  }

  // Case E: Partial-only usage + multi-slot (Windows not_installed, WSL active) stays visible.
  {
    const { root } = createDomMount();
    const controller = createHarnessesController(root, {
      getToken: () => "tok-partial",
      tz: "UTC",
      fetch: async url => {
        if (url.endsWith("sources")) {
          return jsonResponse({
            generatedAt: "2026-12-27T13:30:00Z",
            sources: [
              { harnessId: "t3_code", platformEnv: "windows", installState: "active" },
              { harnessId: "cursor", platformEnv: "windows", installState: "not_installed" },
              { harnessId: "cursor", platformEnv: "wsl", wslDistro: "Ubuntu", installState: "installed_idle" },
            ],
          });
        }
        return jsonResponse({
          range: "today",
          tz: "UTC",
          globalExactTokens: bd(600),
          isExactConserved: true,
          byHarness: [
            { harnessId: "t3_code", exactTokens: bd(600), partialTokens: bd(0), estimatedTokens: bd(0) },
            { harnessId: "cursor", exactTokens: bd(0), partialTokens: bd(120), estimatedTokens: bd(0) },
          ],
        });
      },
    });
    t.after(() => controller.dispose());
    await controller.refresh();
    assert.equal(controller.getState().showDimensionToggle, true, "partial usage with WSL active slot surviving Windows not_installed must stay visible");
  }
});

test("P1-3: pendingRange separates in-flight requests from committed range; errors keep old selection and clear only overview notices on success", async t => {
  const { root } = createDomMount();
  const fake = makeFakeSchedule();
  let nextMode = "ok";
  let pendingResolve = null;

  const controller = createHarnessesController(root, {
    getToken: () => "tok-range",
    tz: "UTC",
    locale: "zh-CN",
    requestTimeoutMs: 500,
    schedule: fake.schedule,
    now: fake.now,
    fetch: (url, init) => {
      if (url.endsWith("sources")) return Promise.resolve(jsonResponse(twoHarnessSources()));
      if (url === HARNESS_ENDPOINTS.rescan && init.method === "POST") {
        return Promise.resolve(jsonResponse({ errorCode: "rescan_rate_limited", retryAfterSeconds: 4 }, { status: 429, headers: { "Retry-After": "4" } }));
      }
      if (nextMode === "defer") {
        return new Promise(resolve => { pendingResolve = resolve; });
      }
      if (nextMode === "404") return Promise.resolve(jsonResponse({ error: "not_found" }, { status: 404 }));
      if (nextMode === "503") return Promise.resolve(jsonResponse({ error: "unavailable" }, { status: 503 }));
      if (nextMode === "timeout") {
        return new Promise((_, reject) => {
          init.signal.addEventListener("abort", () => reject(new DOMException("aborted", "AbortError")));
        });
      }
      const range = new URL(url, "http://127.0.0.1").searchParams.get("range");
      const total = range === "90d" ? 900000 : 1000100;
      return Promise.resolve(jsonResponse(twoHarnessOverview({ range, tz: "UTC", t3: total - 400000, cursor: 400000, aiderExact: 0, aiderEst: 0 })));
    },
  });
  t.after(() => controller.dispose());

  await controller.refresh();
  controller.setDimension("harness");
  assert.equal(controller.getState().range, "today");
  assert.equal(root.querySelector('[data-harness-range="today"]').getAttribute("aria-pressed"), "true");

  // 1) Pending state: while 30d is in-flight, aria-pressed stays on today and pendingRange is 30d.
  nextMode = "defer";
  const inFlight30d = controller.setRange("30d");
  assert.equal(controller.getState().range, "today");
  assert.equal(controller.getState().pendingRange, "30d");
  assert.equal(root.querySelector('[data-harness-range="today"]').getAttribute("aria-pressed"), "true");
  assert.equal(root.querySelector('[data-harness-range="30d"]').getAttribute("aria-pressed"), "false");
  assert.equal(root.querySelector('[data-harness-range="30d"]').getAttribute("data-pending"), "true");
  pendingResolve(jsonResponse({ error: "not_found" }, { status: 404 }));
  const res404 = await inFlight30d;
  assert.equal(res404.status, "error");
  assert.equal(controller.getState().range, "today", "404 range switch must keep committed range=today");
  assert.equal(controller.getState().pendingRange, null);
  assert.equal(root.querySelector('[data-harness-range="today"]').getAttribute("aria-pressed"), "true");
  assert.equal(root.querySelector('[data-harness-range="30d"]').getAttribute("aria-pressed"), "false");
  assert.ok(controller.getState().notice?.text.includes("近 30 天"), "404 range switch must surface explicit notice");

  // 2) 503 failure -> keeps today + notice; subsequent 90d success clears overview notice & commits 90d!
  nextMode = "503";
  await controller.setRange("30d");
  assert.equal(controller.getState().range, "today");
  assert.ok(controller.getState().notice);

  nextMode = "ok";
  const res90d = await controller.setRange("90d");
  assert.equal(res90d.status, "ok");
  assert.equal(controller.getState().range, "90d");
  assert.equal(controller.getState().overview.range, "90d");
  assert.equal(controller.getState().notice, null, "successful overview must clear prior overview error notice");
  assert.equal(root.querySelector('[data-harness-range="90d"]').getAttribute("aria-pressed"), "true");
  assert.equal(root.querySelector('[data-harness-range="today"]').getAttribute("aria-pressed"), "false");

  // 3) Timeout failure preserves 90d and shows notice.
  nextMode = "timeout";
  const timedOutPromise = controller.setRange("all");
  fake.tick(500);
  const resTimeout = await timedOutPromise;
  assert.equal(resTimeout.reason, "timeout");
  assert.equal(controller.getState().range, "90d");
  assert.equal(root.querySelector('[data-harness-range="90d"]').getAttribute("aria-pressed"), "true");
  assert.ok(controller.getState().notice);

  // 4) Unrelated cooldown notice is preserved when a subsequent overview load succeeds!
  await controller.rescan();
  assert.equal(controller.getState().notice?.tone, "cooldown");
  nextMode = "ok";
  await controller.setRange("7d");
  assert.equal(controller.getState().range, "7d");
  assert.equal(controller.getState().notice?.tone, "cooldown", "successful overview must not clear unrelated cooldown notice");
});

test("P1-4: stale, aborted, and disposed 401 responses never call onUnauthorized or abort supplier-store", async t => {
  const { root } = createDomMount();
  const store = createSupplierStore({
    navigationId: "p1-4-check",
    fetchJson: (_, opts) => new Promise((_, reject) => {
      opts.signal.addEventListener("abort", () => reject(new Error("cancelled")));
    }),
  });
  t.after(() => store.dispose());

  const bootstrapPromise = store.request("/api/v1/overview/bootstrap?tz=UTC");
  let unauthorizedCount = 0;
  let responseCount = 0;
  let callIndex = 0;
  let resolveIgnoredBody = null;

  const controller = createHarnessesController(root, {
    getToken: () => "tok-401",
    tz: "UTC",
    onResponse: () => { responseCount++; },
    onUnauthorized: () => {
      unauthorizedCount++;
      store.abortAll("unauthorized");
    },
    fetch: async (_, init) => {
      const idx = ++callIndex;
      if (idx === 1) {
        // Headers return 401; body rejects with AbortError when superseded.
        return {
          status: 401,
          ok: false,
          headers: { get: () => null },
          json: () => new Promise((_, reject) => {
            init.signal.addEventListener("abort", () => reject(new DOMException("cancelled", "AbortError")));
          }),
        };
      }
      if (idx === 2) {
        return jsonResponse(twoHarnessOverview({ range: "7d", tz: "UTC" }));
      }
      if (idx === 3) {
        // Headers return 401; body ignores AbortSignal and resolves AFTER dispose().
        return {
          status: 401,
          ok: false,
          headers: { get: () => null },
          json: () => new Promise(resolve => { resolveIgnoredBody = resolve; }),
        };
      }
      return jsonResponse({ error: "expired" }, { status: 401 });
    },
  });

  // Case 1: Old 401 aborted between headers and body by newer 7d request.
  const oldReq = controller.loadOverview({ range: "today" });
  await new Promise(resolve => setImmediate(resolve));
  const freshReq = controller.loadOverview({ range: "7d" });
  assert.equal((await oldReq).status, "stale");
  assert.equal((await freshReq).status, "ok");
  assert.equal(unauthorizedCount, 0, "stale aborted 401 must never trigger onUnauthorized");
  assert.equal(responseCount, 1, "only fresh response may trigger onResponse");
  assert.equal(store.stats().inflight, 1, "supplier-store bootstrap must remain in-flight");

  // Case 2: 401 whose body resolves AFTER controller.dispose().
  const lateDisposedReq = controller.loadOverview({ range: "30d" });
  await new Promise(resolve => setImmediate(resolve));
  controller.dispose();
  resolveIgnoredBody({ error: "expired" });
  assert.equal((await lateDisposedReq).status, "stale");
  assert.equal(unauthorizedCount, 0, "disposed 401 must never trigger onUnauthorized");
  assert.equal(store.stats().inflight, 1);

  // Case 3: Latest active valid 401 MUST still trigger onUnauthorized normally.
  let liveUnauthorized = 0;
  const controller2 = createHarnessesController(createDomMount().root, {
    getToken: () => "tok-live-401",
    tz: "UTC",
    onUnauthorized: () => { liveUnauthorized++; },
    fetch: async () => jsonResponse({ error: "expired" }, { status: 401 }),
  });
  t.after(() => controller2.dispose());
  const liveRes = await controller2.loadOverview({ range: "today" });
  assert.equal(liveRes.reason, "unauthorized");
  assert.equal(liveUnauthorized, 1, "active latest 401 must still invoke onUnauthorized");

  store.abortAll("cleanup");
  await bootstrapPromise;
});

test("Review details: narrow T4 guard, rescan loadingSources & 2->1 atomic downgrade, OTLP redacted:false rejection, post-writeText dispose, focus preservation & CSS reduced-motion order", async t => {
  // 1) Narrow T4 guard: harnesses-overview.spec.mjs:2079 pure T4 Cursor scalar sample stays blocked through prepareOverviewForProjection.
  {
    const t4Only = { harnessId: "cursor", displayName: "Cursor", platformEnv: "wsl", installState: 2, sourceTier: 40 };
    const genericInput = {
      range: "today",
      globalExactTokens: 600,
      isExactConserved: true,
      sources: [t4Only],
      byHarness: [
        { harnessId: "t3_code", exactTokens: 600 },
        { harnessId: "cursor", totalTokens: 400 },
      ],
      todayByHarness: { t3_code: 600, cursor: 400 },
      last7dByHarness: { cursor: 800 },
    };
    const prepared = prepareOverviewForProjection(genericInput);
    assert.equal(prepared, genericInput, "non-official generic compatibility input must not be rewritten");
    assert.equal(formatCompactHarnessStrip({ overview: prepared }), null);
    const rows = projectHarnessPanelRows({ overview: prepared }, null);
    const cursorRow = rows.find(r => r.harnessId === "cursor");
    assert.equal(cursorRow.todayExact, null, "pure T4 Cursor scalar todayByHarness must remain null");
    assert.equal(cursorRow.weekExact, null, "pure T4 Cursor scalar last7dByHarness must remain null");
  }

  // 2) BigInt precision through official response wrapping (> MAX_SAFE_INTEGER).
  {
    const bigOverview = twoHarnessOverview({ tz: "UTC" });
    bigOverview.globalExactTokens = bd("9007199254741116");
    bigOverview.byHarness = [
      { harnessId: "t3_code", displayName: "T3 Code", sourceTier: 30, catalogSourceTier: 30, innerHarnessIds: [], eventCount: 1, sessionCount: 1, exactTokens: bd("9007199254740993"), partialTokens: bd(0), estimatedTokens: bd(0) },
      { harnessId: "cursor", displayName: "Cursor", sourceTier: 30, catalogSourceTier: 30, innerHarnessIds: [], eventCount: 1, sessionCount: 1, exactTokens: bd(123), partialTokens: bd(0), estimatedTokens: bd(0) },
    ];
    const share = projectHarnessShareBars(prepareOverviewForProjection(bigOverview));
    assert.equal(share.conservationState, "verified");
    assert.equal(share.totalExact, "9007199254741116");
  }

  // 3) POST /rescan takeover aborts in-flight GET /sources and clears loadingSources (both attached=true and non-empty attached=false),
  //    and 2->1 downgrade (1 active + 1 disabled) atomically collapses, closes drawer, hides root, and clears notice.
  {
    const { root, overviewRoot } = createDomMount();
    const fake = makeFakeSchedule();
    let sourcesSignalAborted = false;
    let rescanAttached = false;
    let rescanSources = [
      { harnessId: "t3_code", displayName: "T3 Code", platformEnv: "windows", sourceTier: 30, installState: "active" },
      { harnessId: "cursor", displayName: "Cursor", platformEnv: "windows", sourceTier: 30, installState: "active" },
    ];
    let allowSourcesResolve = false;

    const controller = createHarnessesController(root, {
      overviewRoot,
      getToken: () => "tok-takeover",
      tz: "UTC",
      schedule: fake.schedule,
      now: fake.now,
      fetch: (url, init) => {
        if (url.endsWith("sources")) {
          if (allowSourcesResolve) return Promise.resolve(jsonResponse(twoHarnessSources()));
          return new Promise((_, reject) => {
            init.signal.addEventListener("abort", () => {
              sourcesSignalAborted = true;
              reject(new DOMException("superseded", "AbortError"));
            });
          });
        }
        if (url === HARNESS_ENDPOINTS.rescan && init.method === "POST") {
          return Promise.resolve(jsonResponse({
            generatedAt: "2026-12-27T13:35:00Z",
            attached: rescanAttached,
            probedCount: 2,
            activeSlotCount: 1,
            sources: rescanSources,
          }));
        }
        return Promise.resolve(jsonResponse(twoHarnessOverview({ tz: "UTC", aiderExact: 0, aiderEst: 0 })));
      },
    });
    t.after(() => controller.dispose());

    await controller.loadOverview();
    const hangingGet = controller.loadSources();
    assert.equal(controller.getState().loadingSources, true);

    // Non-empty attached=false takeover must abort old GET and clear loadingSources.
    const unattachedRes = await controller.rescan();
    assert.equal(unattachedRes.attached, false);
    assert.equal(sourcesSignalAborted, true, "attached=false with non-empty sources must abort stale GET /sources");
    assert.equal(controller.getState().loadingSources, false, "loadingSources must be cleared on rescan takeover");
    assert.equal((await hangingGet).status, "stale");

    // Expand panel & open drawer, then downgrade 2 -> 1 (1 active + 1 disabled) via attached=true rescan.
    controller.setDimension("harness");
    await controller.openOtlpDrawer();
    assert.equal(controller.getState().dimension, "harness");
    assert.equal(controller.getState().collapsed, false);
    assert.equal(controller.getState().drawerOpen, true);

    rescanAttached = true;
    rescanSources = [
      { harnessId: "t3_code", displayName: "T3 Code", platformEnv: "windows", sourceTier: 30, installState: "active" },
      { harnessId: "cursor", displayName: "Cursor", platformEnv: "windows", sourceTier: 30, installState: "disabled" },
    ];
    await controller.rescan();
    const downgraded = controller.getState();
    assert.equal(downgraded.showDimensionToggle, false);
    assert.equal(downgraded.dimension, "provider");
    assert.equal(downgraded.collapsed, true, "2->1 downgrade must collapse table");
    assert.equal(downgraded.drawerOpen, false, "2->1 downgrade must close drawer");
    assert.equal(downgraded.notice, null, "2->1 downgrade must clear stale notice");
    assert.equal(root.hidden, true, "2->1 downgrade must hide root container");
    assert.equal(root.children.length, 0, "2->1 downgrade must remove hidden DOM");
    assert.equal(overviewRoot.dataset.harnessDimension, undefined);
  }

  // 4) OTLP drawer rejects explicit redacted:false payloads (no render, no copy) and copySnippet guards dispose() after await writeText.
  {
    const { doc, root } = createDomMount();
    const fake = makeFakeSchedule();
    let snippetMode = "unredacted";
    let resolveCopy = null;

    const controller = createHarnessesController(root, {
      getToken: () => "tok-drawer",
      tz: "UTC",
      schedule: fake.schedule,
      now: fake.now,
      clipboard: {
        writeText: () => new Promise(resolve => { resolveCopy = resolve; }),
      },
      fetch: async url => {
        if (url.endsWith("sources")) return jsonResponse(twoHarnessSources());
        if (url === HARNESS_ENDPOINTS.snippets) {
          if (snippetMode === "unredacted") {
            return jsonResponse({
              redacted: true,
              snippets: [{ id: "bad", redacted: false, redactedPreview: "DEMO_SETTING=DEMO_VALUE" }],
            });
          }
          return jsonResponse({
            redacted: true,
            snippets: [{ id: "genai", redacted: true, redactedPreview: 'export OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer <local-secret>"' }],
          });
        }
        return jsonResponse(twoHarnessOverview({ tz: "UTC" }));
      },
    });

    await controller.refresh();
    controller.setDimension("harness");

    // Focus preservation on range switch: focus 7d button, click it -> focus stays on 7d button (never body).
    const btn7d = root.querySelector('[data-harness-range="7d"]');
    btn7d.focus();
    assert.equal(doc.activeElement, btn7d);
    await controller.setRange("7d");
    assert.equal(doc.activeElement.getAttribute("data-harness-range"), "7d", "range switch must preserve focus on 7d button");

    // Rejected redacted:false payload must NEVER appear in DOM or be copyable.
    const rejected = await controller.openOtlpDrawer();
    assert.equal(rejected.status, "error");
    assert.equal(rejected.reason, "snippets_unredacted");
    assert.equal(root.innerHTML.includes("DEMO_SETTING=DEMO_VALUE"), false, "redacted:false preview must never render");
    assert.equal(await controller.copySnippet("bad"), false);

    // First-open drawer focus preservation when valid snippets arrive asynchronously.
    controller.closeOtlpDrawer({ restoreFocus: false });
    snippetMode = "valid";
    await controller.openOtlpDrawer({ forceRefresh: true });
    assert.equal(doc.activeElement?.hasAttribute("data-otlp-drawer"), true, "drawer must keep focus after async snippets render");
    assert.equal(doc.activeElement?.isConnected, true, "focused drawer node must be connected to DOM");

    // Post-writeText dispose guard: dispose while writeText is pending -> 0 timers and no notice mutation after resolution.
    const copyPromise = controller.copySnippet("genai");
    const noticeBeforeDispose = controller.getState().notice;
    controller.dispose();
    assert.equal(fake.pendingCount(), 0);
    resolveCopy();
    assert.equal(await copyPromise, false);
    assert.equal(fake.pendingCount(), 0, "post-dispose writeText resolution must not schedule 2000ms timer");
    assert.deepEqual(controller.getState().notice, noticeBeforeDispose);
  }

  // 5) CSS prefers-reduced-motion appears AFTER all transition declarations so it is never overridden.
  {
    const reducedIdx = panelCss.lastIndexOf("@media (prefers-reduced-motion: reduce)");
    const lastTransitionIdx = panelCss.lastIndexOf("transition:");
    const lastTransitionPropIdx = panelCss.lastIndexOf("transition: none");
    assert.ok(reducedIdx >= 0, "harnesses-panel.css must define @media (prefers-reduced-motion: reduce)");
    assert.ok(lastTransitionPropIdx > reducedIdx, "prefers-reduced-motion block must set transition: none");
    const beforeReduced = panelCss.slice(0, reducedIdx);
    const afterReduced = panelCss.slice(reducedIdx);
    assert.ok(beforeReduced.includes("transition:"), "expected transition rules before reduced-motion media query");
    assert.doesNotMatch(
      afterReduced.replace(/transition:\s*none;/g, ""),
      /transition\s*:/,
      "no animated transition declaration may appear after @media (prefers-reduced-motion: reduce)",
    );
    assert.ok(lastTransitionIdx > reducedIdx);
  }
});

test("end-to-end wiring invariants hold across App.xaml.cs, LocalDashboardHost, HarnessDiscoveryService, HarnessUsageStore, index.html and providers.js", () => {
  // Audit item #2: App.xaml.cs attaches harness services before EnsureDashboardStartedAsync,
  // preserves fixture/disabled unattached behavior, and stops dashboard host BEFORE disposing discovery.
  const startupStart = appXamlCs.indexOf("protected override async void OnStartup");
  const startupEnd = appXamlCs.indexOf("public void ShowMainWindow");
  assert.ok(startupStart >= 0 && startupEnd > startupStart, "expected OnStartup bounds in App.xaml.cs");
  const onStartup = appXamlCs.slice(startupStart, startupEnd);
  const attachIdx = onStartup.indexOf("_dashboardHost.AttachHarnessServices(harnessStore, _harnessDiscovery);");
  const startHostIdx = onStartup.indexOf("await EnsureDashboardStartedAsync();");
  const startDiscoveryTaskIdx = onStartup.indexOf("_harnessDiscoveryTask = Task.Run(RunHarnessDiscoveryAsync");
  assert.ok(attachIdx >= 0 && startHostIdx >= 0 && startDiscoveryTaskIdx >= 0, "expected startup harness wiring");
  assert.ok(attachIdx < startHostIdx, "AttachHarnessServices must run BEFORE LocalDashboardHost can start");
  assert.ok(startHostIdx < startDiscoveryTaskIdx, "background delayed discovery task remains after host start");
  assert.match(onStartup, /var discoverHarnesses = _fixtureSources is null && !smokeTest && currentSettings\.HarnessDiscoveryEnabled;/);
  assert.match(onStartup, /if \(discoverHarnesses\)[\s\S]*?_dashboardHost\.AttachHarnessServices\(harnessStore, _harnessDiscovery\);/);

  const exitStart = appXamlCs.indexOf("public async Task ExitApplicationAsync");
  const exitEnd = appXamlCs.indexOf("public void HideWindowInsteadOfClosing");
  assert.ok(exitStart >= 0 && exitEnd > exitStart, "expected ExitApplicationAsync bounds");
  const exitBody = appXamlCs.slice(exitStart, exitEnd);
  const hostStopIdx = exitBody.indexOf('"Dashboard host cleanup failed"');
  const harnessStopIdx = exitBody.indexOf('"Harness discovery cleanup failed"');
  assert.ok(hostStopIdx >= 0 && harnessStopIdx >= 0, "expected exit cleanup steps");
  assert.ok(hostStopIdx < harnessStopIdx, "ExitApplicationAsync must stop LocalDashboardHost BEFORE disposing HarnessDiscoveryService");

  const onExitStart = appXamlCs.indexOf("protected override void OnExit");
  const onExitEnd = appXamlCs.indexOf("private async Task RunCollectorAsync");
  assert.ok(onExitStart >= 0 && onExitEnd > onExitStart, "expected OnExit bounds");
  const onExitBody = appXamlCs.slice(onExitStart, onExitEnd);
  const onExitHostIdx = onExitBody.indexOf("dashboardHost.StopAsync");
  const onExitHarnessIdx = onExitBody.indexOf("StopHarnessDiscoveryAsync()");
  assert.ok(onExitHostIdx >= 0 && onExitHarnessIdx >= 0, "expected OnExit host and harness stop calls");
  assert.ok(onExitHostIdx < onExitHarnessIdx, "OnExit must also stop LocalDashboardHost before disposing HarnessDiscoveryService");

  // P1-5 & Fix-4: LocalDashboardHost isolates rescan shutdown and idle-release teardown per host generation,
  // snapshotting/detaching before clearing BaseUri and passing stoppedGeneration into finally.
  const stopAsyncStart = hostCs.indexOf("public async Task StopAsync(");
  const stopAsyncEnd = hostCs.indexOf("public async ValueTask DisposeAsync()", stopAsyncStart);
  assert.ok(stopAsyncStart >= 0 && stopAsyncEnd > stopAsyncStart, "expected StopAsync bounds in LocalDashboardHost.cs");
  const stopAsyncBody = hostCs.slice(stopAsyncStart, stopAsyncEnd);
  const detachIdx = stopAsyncBody.indexOf("DetachHarnessRescanLifecycleForShutdown()");
  const detachIdleIdx = stopAsyncBody.indexOf("DetachIdleResourceRelease(stoppedGeneration)");
  const clearBaseUriIdx = stopAsyncBody.indexOf("BaseUri = null;");
  const cancelDetachedIdleIdx = stopAsyncBody.indexOf("await CancelDetachedIdleResourceReleaseAsync(");
  const finallyCancelIdleIdx = stopAsyncBody.indexOf("await CancelIdleResourceReleaseAsync(stoppedGeneration);");
  const drainIdx = stopAsyncBody.indexOf("DrainHarnessRescanLifecycleAsync(harnessRescanLifecycle, cancellationToken)");
  assert.ok(
    detachIdx >= 0 && detachIdleIdx >= 0 && clearBaseUriIdx >= 0 && cancelDetachedIdleIdx >= 0 && finallyCancelIdleIdx >= 0 && drainIdx >= 0,
    "expected per-generation rescan and idle-release shutdown in StopAsync",
  );
  assert.ok(detachIdx < detachIdleIdx && detachIdleIdx < clearBaseUriIdx, "StopAsync must detach per-generation idle release BEFORE clearing BaseUri");
  assert.ok(detachIdx < cancelDetachedIdleIdx, "StopAsync must close harness rescan gate BEFORE awaiting idle release or retention loop");
  assert.ok(finallyCancelIdleIdx > clearBaseUriIdx, "StopAsync finally must cancel only stoppedGeneration's idle release");
  assert.match(hostCs, /var harnessRescanLifecycle = BeginHarnessRescanGeneration\(dashboardLifetimeCancellation\.Token\);/);
  assert.match(hostCs, /MapHarnessEndpoints\(app, harnessRescanLifecycle\);/);
  assert.match(hostHarnessesCs, /private sealed class HarnessRescanLifecycle\(/);
  assert.match(discoveryCs, /await _gate\.WaitAsync\(timeout\)\.ConfigureAwait\(false\)/);
  assert.match(discoveryCs, /Interlocked\.Exchange\(ref slot\.Disposed, 1\)/);

  // Fix-4 backend ordering: HandleGetHarnessSourcesAsync snapshots LastProbeAtUtc BEFORE ReadHarnessSourcesAsync.
  const sourcesHandlerStart = hostHarnessesCs.indexOf("private async Task<IResult> HandleGetHarnessSourcesAsync(");
  const sourcesHandlerEnd = hostHarnessesCs.indexOf("private async Task<IResult> HandlePostHarnessRescanAsync(", sourcesHandlerStart);
  assert.ok(sourcesHandlerStart >= 0 && sourcesHandlerEnd > sourcesHandlerStart, "expected HandleGetHarnessSourcesAsync bounds");
  const sourcesHandlerBody = hostHarnessesCs.slice(sourcesHandlerStart, sourcesHandlerEnd);
  const probeSnapIdx = sourcesHandlerBody.indexOf("var lastProbeAtUtc = discovery?.LastProbeAtUtc;");
  const readSourcesIdx = sourcesHandlerBody.indexOf("ReadHarnessSourcesAsync(");
  assert.ok(probeSnapIdx >= 0 && readSourcesIdx >= 0 && probeSnapIdx < readSourcesIdx,
    "HandleGetHarnessSourcesAsync must snapshot discovery completion BEFORE reading sources");

  // cluster.py omits docs/ when uploading to the cluster; only guard the doc content assertions
  // when docs/ is absent as a whole. If docs/ or either doc exists, both docs must exist and match.
  const hasDocsDir = existsSync(docsDirUrl);
  const hasArchitectureMd = existsSync(architectureMdUrl);
  const hasSourceCollectorsMd = existsSync(sourceCollectorsMdUrl);
  if (hasDocsDir || hasArchitectureMd || hasSourceCollectorsMd) {
    assert.equal(hasArchitectureMd, true, "docs/architecture.md must exist when docs/ is present");
    assert.equal(hasSourceCollectorsMd, true, "docs/source-collectors.md must exist when docs/ is present");
    const architectureMd = readFileSync(architectureMdUrl, "utf8");
    const sourceCollectorsMd = readFileSync(sourceCollectorsMdUrl, "utf8");

    // Fix-4 doc sync: source-collectors.md reflects strict read-only zero-DDL cold DB reads.
    assert.match(sourceCollectorsMd, /`GET \/api\/v1\/harnesses\/sources`[\s\S]*?`Mode=ReadOnly`[\s\S]*?`PRAGMA query_only=ON`/);
    assert.doesNotMatch(sourceCollectorsMd, /首次读取 `\/api\/v1\/harnesses\/sources`[\s\S]*?会幂等初始化侧表/);

    // Fix-3 doc sync: architecture.md reflects strict read-only zero-DDL cold DB reads.
    assert.match(architectureMd, /open `ReadOnly` with `PRAGMA query_only=ON`, create zero tables/);
    assert.doesNotMatch(architectureMd, /initializes them idempotently on first store read/);
  }

  // P1-1: Cold DB fallback is strictly ReadOnly + query_only with zero ReadWriteCreate DDL.
  assert.match(storeCs, /SqliteOpenMode\.ReadOnly/);
  assert.match(storeCs, /PRAGMA busy_timeout=5000; PRAGMA query_only=ON;/);
  assert.match(hostHarnessesCs, /HarnessUsageStore\.TryGetUsageOverviewReadOnlyAsync/);
  assert.match(hostHarnessesCs, /HarnessUsageStore\.TryGetRegistryEntriesReadOnlyAsync/);

  // P1-1: index.html does NOT eagerly load harnesses-panel.css; providers.js defers mount until after overviewReady() and valid token.
  assert.doesNotMatch(indexHtml, /<link rel="stylesheet" href="\/harnesses-panel\.css/, "index.html head must not eagerly fetch harnesses-panel.css");
  assert.match(indexHtml, /<div id="ov-harnesses-root" class="ov-harnesses-mount" data-harnesses-mount hidden><\/div>/);
  const initGlanceStart = providersJs.indexOf("function initializeGlance()");
  const initGlanceEnd = providersJs.indexOf("let harnessesController = null;", initGlanceStart);
  assert.ok(initGlanceStart >= 0 && initGlanceEnd > initGlanceStart, "expected initializeGlance bounds in providers.js");
  assert.doesNotMatch(
    providersJs.slice(initGlanceStart, initGlanceEnd),
    /import\("\.\/harnesses-controller\.js"\)/,
    "initializeGlance must not eagerly import harnesses-controller.js during first paint",
  );
  assert.match(providersJs, /function scheduleHarnessesMount\(\)[\s\S]*?if \(!readToken\(\)\) return;[\s\S]*?import\("\.\/harnesses-controller\.js"\)/);
  assert.match(providersJs, /overviewReady\(\)\s*\{[\s\S]*?harnessesOverviewBootstrapped = true;[\s\S]*?scheduleHarnessesMount\(\);/);
  assert.doesNotMatch(firstReadsJs, /X-TokenScope-Harnesses/, "first-reads.js must not contaminate default bootstrap");

  // Fix-3 static closure guards: P0 symbol removed, per-generation rate-limit & task snapshots, CTS ownership, doc sync.
  assert.doesNotMatch(hostCs, /ReleaseFallbackHarnessStorePool/, "P0: no residual ReleaseFallbackHarnessStorePool call may remain in LocalDashboardHost.cs");
  assert.doesNotMatch(hostHarnessesCs, /ReleaseFallbackHarnessStorePool/, "P0: no residual ReleaseFallbackHarnessStorePool may remain in LocalDashboardHost.Harnesses.cs");
  assert.match(hostHarnessesCs, /private long _lastRescanTimestamp;/);
  assert.doesNotMatch(hostHarnessesCs, /_lastHarnessRescanTimestamp/, "rescan rate-limit timestamp must be per-generation on HarnessRescanLifecycle");
  assert.match(hostCs, /lock \(_lifecycleGate\)/);
  assert.match(agObsCs, /DetachAntigravityObservationsLocked/);
  assert.doesNotMatch(discoveryCs, /DisposeCollectorsAndCtsUnderGateAsync/, "RefreshAsync finally must never dispose _disposeCts");
  assert.match(providersJs, /if \(!harnessesOverviewBootstrapped && glanceStore\?\.header\?\.\(overviewRoute\)\)/);
  assert.match(providersJs, /if \(viewMode !== "full" \|\| activeGlanceView !== "overview" \|\| !readToken\(\)\) \{\s*harnessesMountRequested = false;\s*return;\s*\}/);
});

// ---------------------------------------------------------------------------
// 10. Fix-3 (REVIEW-2) Closure Regressions
// ---------------------------------------------------------------------------

test("Fix-3 P1-2(a)/(b): order-independent visibility, disabled consistency, probe-only rejection, pure history, WSL survival & yesterday range", async t => {
  const ids = ["cursor", "opencode", "cline"];
  const ov = (n, count) => ({
    range: "today",
    activeHarnessCount: count,
    isExactConserved: true,
    globalExactTokens: 17 * n,
    byHarness: ids.slice(0, n).map(harnessId => ({ harnessId, exactTokens: 17 })),
  });
  const active = ids.slice(0, 2).map(harnessId => ({ harnessId, installState: "active" }));
  const off = { harnessId: "cline", installState: "disabled" };
  const probe = ["windsurf", "copilot_cli"].map(harnessId => ({
    harnessId,
    installState: "installed_idle",
    lastActivityAt: "2026-12-26T12:00:00Z",
  }));

  const matrix = [
    ["retired", ov(3, 2), active, { hidden: false, rows: ["cursor", "opencode"], conserved: "mismatch" }],
    ["disabled", ov(3, 2), [...active, off], { hidden: false, rows: ["cursor", "opencode"], conserved: "mismatch" }],
    ["probe-zero", ov(0, 0), probe, { hidden: true, rows: [], conserved: undefined }],
    ["probe-single", ov(1, 1), [active[0], probe[0]], { hidden: true, rows: [], conserved: undefined }],
    ["probe-no-count", { range: "today", isExactConserved: true, globalExactTokens: 0, byHarness: [] }, probe, { hidden: true, rows: [], conserved: undefined }],
    ["history-with-unrelated-disabled", ov(1, 2), [active[0], off], { hidden: false, rows: ["cursor"], conserved: "verified" }],
    ["pure-history-no-registry", ov(2, 2), [active[0]], { hidden: false, rows: ["cursor", "opencode"], conserved: "verified" }],
    [
      "wsl-survives-win-disabled",
      ov(2, 2),
      [
        active[0],
        { harnessId: "opencode", platformEnv: "windows", installState: "disabled" },
        { harnessId: "opencode", platformEnv: "wsl", wslDistro: "Ubuntu-24.04", installState: "active" },
      ],
      { hidden: false, rows: ["cursor", "opencode"], conserved: "verified" },
    ],
  ];

  for (const [label, o, s, expected] of matrix) {
    const snapshots = {};
    for (const first of ["overview", "sources"]) {
      const { root } = createDomMount();
      const c = createHarnessesController(root, {
        getToken: () => "tok-matrix",
        tz: "UTC",
        fetch: async u => jsonResponse(u.includes("/sources") ? { sources: s } : o),
      });
      t.after(() => c.dispose());
      if (first === "overview") {
        await c.loadOverview();
        await c.loadSources();
      } else {
        await c.loadSources();
        await c.loadOverview();
      }
      snapshots[first] = {
        hidden: root.hidden,
        rows: Array.from(root.querySelectorAll("tr[data-harness-id]"), el => el.dataset.harnessId),
        conserved: root.querySelector("[data-conserved]")?.dataset.conserved,
      };
      assert.deepEqual(snapshots[first], expected, `${label} (${first} first)`);
    }
    assert.deepEqual(snapshots.overview, snapshots.sources, `${label} must be 100% order-independent`);
  }

  // Direct harnesses-panel.js check: disabled-only harness excluded consistently across share bars & rows,
  // preserving raw globalExact (51) vs visible subtotal (34) without marking verified.
  const disabledShare = projectHarnessShareBars(
    {
      range: "today",
      globalExactTokens: bd(51),
      isExactConserved: true,
      byHarness: [
        { harnessId: "cursor", exactTokens: bd(17) },
        { harnessId: "opencode", exactTokens: bd(17) },
        { harnessId: "cline", exactTokens: bd(17) },
      ],
    },
    { sources: [...active, off] },
  );
  assert.deepEqual(disabledShare.bars.map(b => b.harnessId), ["cursor", "opencode"]);
  assert.equal(disabledShare.sumExact, "34");
  assert.equal(disabledShare.visibleExact, "34");
  assert.equal(disabledShare.globalExact, "51");
  assert.equal(disabledShare.conservationState, "mismatch");
  assert.equal(disabledShare.isExactConserved, false);

  // P1-2(b): switching to yesterday keeps entry visible when backend preserves all-history activeHarnessCount=2.
  {
    const { root } = createDomMount();
    const c = createHarnessesController(root, {
      getToken: () => "tok-yest",
      tz: "UTC",
      fetch: async u => {
        if (u.includes("/sources")) {
          return jsonResponse({ sources: [{ harnessId: "cursor", installState: "active" }] });
        }
        const range = new URL(u, "http://127.0.0.1").searchParams.get("range");
        if (range === "yesterday") {
          return jsonResponse({
            range: "yesterday",
            tz: "UTC",
            activeHarnessCount: 2,
            globalExactTokens: bd(0),
            globalEstimatedTokens: bd(200),
            isExactConserved: true,
            byHarness: [{ harnessId: "aider", sourceTier: 40, exactTokens: bd(0), estimatedTokens: bd(200) }],
          });
        }
        return jsonResponse({
          range: "today",
          tz: "UTC",
          activeHarnessCount: 2,
          globalExactTokens: bd(17),
          isExactConserved: true,
          byHarness: [{ harnessId: "cursor", sourceTier: 30, exactTokens: bd(17), estimatedTokens: bd(0) }],
        });
      },
    });
    t.after(() => c.dispose());
    await c.refresh();
    c.setDimension("harness");
    assert.equal(root.hidden, false);
    const yestRes = await c.setRange("yesterday");
    assert.equal(yestRes.status, "ok");
    assert.equal(c.getState().range, "yesterday");
    assert.equal(c.getState().showDimensionToggle, true);
    assert.equal(root.hidden, false, "switching to yesterday must keep toggle and table visible when activeHarnessCount=2");
    assert.deepEqual(
      Array.from(root.querySelectorAll("tr[data-harness-id]"), el => el.dataset.harnessId).sort(),
      ["aider", "cursor"],
    );
  }
});

test("Fix-3 P1-1 / P1-2(c): discoveryPending continues when initially visible (2->1 retire), hidden state blocks background 503 & late clipboard, and rescan preserves pendingRange", async t => {
  // 1) Stale DB initially returns 2 tools + discoveryPending=true; after 3.1s discovery completes and retires 1 -> auto-hides!
  {
    const { root, overviewRoot } = createDomMount();
    const fake = makeFakeSchedule();
    let settled = false;
    let gets = 0;

    const controller = mountHarnessesController(root, {
      overviewRoot,
      getToken: () => "tok-retire-pending",
      tz: "UTC",
      schedule: fake.schedule,
      now: fake.now,
      fetch: async url => {
        gets++;
        if (url.includes("/sources")) {
          return jsonResponse(settled
            ? { generatedAt: "2026-12-27T13:30:04Z", attached: true, discoveryPending: false, sources: [{ harnessId: "cursor", installState: "active" }] }
            : { generatedAt: "2026-12-27T13:30:00Z", attached: true, discoveryPending: true, sources: [{ harnessId: "cursor", installState: "active" }, { harnessId: "opencode", installState: "active" }] });
        }
        return jsonResponse(settled
          ? { range: "today", tz: "UTC", activeHarnessCount: 1, globalExactTokens: bd(17), isExactConserved: true, byHarness: [{ harnessId: "cursor", exactTokens: bd(17) }] }
          : { range: "today", tz: "UTC", activeHarnessCount: 2, globalExactTokens: bd(34), isExactConserved: true, byHarness: [{ harnessId: "cursor", exactTokens: bd(17) }, { harnessId: "opencode", exactTokens: bd(17) }] });
      },
    });
    t.after(() => controller.dispose());

    await new Promise(r => setImmediate(r));
    await new Promise(r => setImmediate(r));
    assert.equal(gets, 2);
    assert.equal(root.hidden, false, "stale persisted 2 tools initially reveals toggle");
    assert.equal(controller.getState().discoveryPending, true);
    assert.equal(fake.pendingCount(), 1, "discoveryPending=true MUST keep bounded follow-up even when already visible");

    // 1500ms first follow-up still pending
    fake.tick(1500);
    await new Promise(r => setImmediate(r));
    await new Promise(r => setImmediate(r));
    assert.equal(gets, 4);
    assert.equal(root.hidden, false);
    assert.equal(fake.pendingCount(), 1);

    // 3100ms backend completes discovery & retires 1 tool -> 3500ms (+2000ms) follow-up picks it up,
    // confirms with 1 post-discovery overview (total 7 GETs), and auto-hides!
    settled = true;
    fake.tick(2000);
    await new Promise(r => setImmediate(r));
    await new Promise(r => setImmediate(r));
    assert.equal(gets, 7);
    assert.equal(controller.getState().discoveryPending, false);
    assert.equal(controller.getState().showDimensionToggle, false);
    assert.equal(root.hidden, true, "retiring 2->1 after discovery completes must auto-hide panel");
    assert.equal(root.children.length, 0);
    assert.equal(overviewRoot.dataset.harnessDimension, undefined);
    assert.equal(fake.pendingCount(), 0, "once discoveryPending=false, follow-up stops completely");
  }

  // 2) Hidden-state protection: single-tool auto-recheck 503, 2->1 downgrade + 503, and late clipboard resolve/reject
  //    MUST NEVER reopen #ov-harnesses-root, inject CSS, create children, render tables, or set data-harness-dimension.
  {
    const { doc, root, overviewRoot } = createDomMount();
    const fake = makeFakeSchedule();
    let overviewStatus = 200;
    const controller = createHarnessesController(root, {
      overviewRoot,
      getToken: () => "tok-hidden-503",
      tz: "UTC",
      schedule: fake.schedule,
      now: fake.now,
      fetch: async url => {
        if (url.includes("/sources")) {
          return jsonResponse({ attached: true, discoveryPending: false, sources: [{ harnessId: "cursor", installState: "active" }] });
        }
        if (overviewStatus !== 200) {
          return jsonResponse({ error: "unavailable" }, { status: overviewStatus });
        }
        return jsonResponse({ range: "today", tz: "UTC", activeHarnessCount: 1, globalExactTokens: bd(17), isExactConserved: true, byHarness: [{ harnessId: "cursor", exactTokens: bd(17) }] });
      },
    });
    t.after(() => controller.dispose());

    await controller.refresh();
    assert.equal(root.hidden, true);
    assert.equal(root.children.length, 0);

    overviewStatus = 503;
    await controller.loadOverview();
    assert.equal(controller.getState().showDimensionToggle, false);
    assert.equal(root.hidden, true, "single-tool 503 must never unhide root");
    assert.equal(root.children.length, 0, "single-tool 503 must create zero child containers");
    assert.equal(root.querySelector("table"), null, "single-tool 503 must build zero tables");
    assert.equal(root.dataset.harnessDimension, undefined, "single-tool 503 must not write data-harness-dimension");
    assert.equal(doc.head.querySelector(`link[href="${HARNESSES_STYLESHEET_HREF}"]`), null);
  }

  // 2b) 2->1 rescan downgrade followed by overview 503 AND pre-downgrade clipboard settling (resolve + reject)
  for (const clipOutcome of ["resolve", "reject"]) {
    const { root, overviewRoot } = createDomMount();
    const fake = makeFakeSchedule();
    let phase = "two";
    let settleClipboard = null;
    const controller = createHarnessesController(root, {
      overviewRoot,
      getToken: () => "tok-downgrade-late",
      tz: "UTC",
      schedule: fake.schedule,
      now: fake.now,
      clipboard: {
        writeText: () => new Promise((resolve, reject) => {
          settleClipboard = clipOutcome === "resolve" ? resolve : () => reject(new Error("denied"));
        }),
      },
      fetch: async (url, init) => {
        if (url === HARNESS_ENDPOINTS.snippets) {
          return jsonResponse({ redacted: true, snippets: [{ id: "genai", redacted: true, redactedPreview: "Bearer <local-secret>" }] });
        }
        if (url === HARNESS_ENDPOINTS.rescan && init.method === "POST") {
          phase = "one_503";
          return jsonResponse({
            generatedAt: "2026-12-27T13:35:00Z",
            attached: true,
            probedCount: 2,
            activeSlotCount: 1,
            sources: [
              { harnessId: "t3_code", installState: "active" },
              { harnessId: "cursor", installState: "disabled" },
            ],
          });
        }
        if (url.includes("/sources")) return jsonResponse(twoHarnessSources());
        if (phase === "one_503") return jsonResponse({ error: "unavailable" }, { status: 503 });
        return jsonResponse(twoHarnessOverview({ tz: "UTC", aiderExact: 0, aiderEst: 0 }));
      },
    });
    t.after(() => controller.dispose());

    await controller.refresh();
    controller.setDimension("harness");
    await controller.openOtlpDrawer();
    const copyInFlight = controller.copySnippet("genai");

    await controller.rescan();
    assert.equal(controller.getState().showDimensionToggle, false);
    assert.equal(root.hidden, true, `2->1 downgrade + 503 must stay hidden (${clipOutcome})`);
    assert.equal(root.children.length, 0);
    assert.equal(root.querySelector("table"), null);
    assert.equal(root.dataset.harnessDimension, undefined);

    settleClipboard();
    assert.equal(await copyInFlight, false, `late clipboard ${clipOutcome} after downgrade must be ignored`);
    assert.equal(root.hidden, true, `late clipboard ${clipOutcome} must never reopen downgraded panel`);
    assert.equal(root.children.length, 0);
    assert.equal(root.dataset.harnessDimension, undefined);
    assert.equal(fake.pendingCount(), 0, "late clipboard after downgrade must schedule zero timers");
  }

  // 3) P1-3 interleaving: POST /rescan in-flight when user clicks 30d -> rescan follow-up refreshes 30d, not today!
  {
    const { root } = createDomMount();
    const rescanDeferred = Promise.withResolvers();
    const overviewUrls = [];
    const controller = createHarnessesController(root, {
      getToken: () => "tok-rescan-30d",
      tz: "UTC",
      fetch: async (url, init) => {
        if (url.includes("/sources")) return jsonResponse(twoHarnessSources());
        if (url === HARNESS_ENDPOINTS.rescan && init.method === "POST") {
          return await rescanDeferred.promise;
        }
        overviewUrls.push(url);
        const range = new URL(url, "http://127.0.0.1").searchParams.get("range");
        return jsonResponse(twoHarnessOverview({ range, tz: "UTC" }));
      },
    });
    t.after(() => controller.dispose());

    await controller.refresh();
    controller.setDimension("harness");
    assert.equal(controller.getState().range, "today");

    const rescanPromise = controller.rescan();
    const range30dPromise = controller.setRange("30d");
    assert.equal(controller.getState().pendingRange, "30d");

    rescanDeferred.resolve(jsonResponse({
      generatedAt: "2026-12-27T13:35:00Z",
      attached: true,
      probedCount: 3,
      activeSlotCount: 2,
      sources: twoHarnessSources().sources,
    }));
    const rescanResult = await rescanPromise;
    await range30dPromise;

    assert.equal(rescanResult.ok, true);
    assert.equal(controller.getState().range, "30d", "rescan completion must refresh pendingRange=30d rather than reverting to today");
    assert.equal(root.querySelector('[data-harness-range="30d"]').getAttribute("aria-pressed"), "true");
    assert.ok(overviewUrls.at(-1).includes("range=30d"), `expected final post-rescan overview URL to request range=30d, got ${overviewUrls.at(-1)}`);
  }
});

test("Fix-3 P1-4: generation switch (bootId & scopeEpoch) invalidates all 4 in-flight endpoints and protects new bootstrap", async t => {
  const tick = () => new Promise(r => setImmediate(r));

  for (const mode of ["bootId", "scopeEpoch"]) {
    const bodyResolvers = [];
    let seq = 0;
    let onResponseCalls = 0;
    let onUnauthorizedCalls = 0;

    const st = createSupplierStore({
      navigationId: `p1-4-gen-${mode}`,
      fetchJson: async (path, init) => {
        const idx = ++seq;
        if (idx === 1) return wirePacket(path, { bootId: "B1", scopeEpoch: 1, at: Date.now() });
        if (idx === 2) {
          return wirePacket(path, mode === "bootId"
            ? { bootId: "B2", scopeEpoch: 1, at: Date.now() }
            : { bootId: "B1", scopeEpoch: 2, at: Date.now() });
        }
        return new Promise((_, reject) => init.signal.addEventListener("abort", () => reject(new Error("cancelled"))));
      },
    });
    t.after(() => st.dispose());

    const { root } = createDomMount();
    let returnLive401 = false;
    const c = createHarnessesController(root, {
      getToken: () => "demo",
      tz: "UTC",
      onResponse: () => { onResponseCalls++; },
      onUnauthorized: () => {
        onUnauthorizedCalls++;
        st.abortAll("unauthorized");
      },
      fetch: async () => {
        if (returnLive401) return jsonResponse({ error: "expired" }, { status: 401 });
        const deferred = Promise.withResolvers();
        bodyResolvers.push(deferred);
        return { status: 401, ok: false, headers: { get: () => null }, json: () => deferred.promise };
      },
    });
    t.after(() => c.dispose());

    await st.request(bootstrapRoute);
    // Start ALL 4 endpoints on generation 0 (overview, sources, rescan, snippets) and pause at 401 body!
    const oldOverview = c.loadOverview();
    const oldSources = c.loadSources();
    const oldRescan = c.rescan();
    const oldSnippets = c.loadOtlpSnippets({ force: true });
    await tick();
    assert.equal(bodyResolvers.length, 4, `${mode}: all 4 endpoints should be paused on body`);

    // Switch generation in supplier-store and start new-generation revalidate
    await st.request(bootstrapRoute, { force: true });
    const latest = st.revalidate("overview", { reason: "generation" });
    const invalidated = c.notifyOverviewUpdated({ force: true });
    await tick();

    assert.equal(invalidated, true, `${mode}: force notification must succeed even while loading`);
    assert.equal(st.stats().inflight, 1, `${mode}: new-generation bootstrap must be in-flight`);

    // Resolve all 4 old-generation 401 bodies -> NONE may fire onResponse/onUnauthorized or abort st!
    for (const d of bodyResolvers) d.resolve({});
    const settled = await Promise.all([oldOverview, oldSources, oldRescan, oldSnippets]);
    await tick();
    for (const res of settled) {
      assert.equal(res.status, "stale", `${mode}: old-generation endpoint must settle as stale`);
    }
    assert.equal(onResponseCalls, 0, `${mode}: old-generation 401s must trigger 0 onResponse calls`);
    assert.equal(onUnauthorizedCalls, 0, `${mode}: old-generation 401s must trigger 0 onUnauthorized calls`);
    assert.equal(st.stats().inflight, 1, `${mode}: new-generation bootstrap must stay in-flight`);

    // Latest-generation valid 401 MUST still trigger onResponse & onUnauthorized normally!
    returnLive401 = true;
    const liveRes = await c.loadOverview();
    assert.equal(liveRes.reason, "unauthorized");
    assert.equal(onResponseCalls, 1, `${mode}: latest valid 401 must trigger onResponse`);
    assert.equal(onUnauthorizedCalls, 1, `${mode}: latest valid 401 must trigger onUnauthorized`);

    st.abortAll("cleanup");
    await latest;
  }
});

test("Fix-3 P1-1: providers.js mount recovers after initial bootstrap failure and re-checks token/view after async import", async t => {
  // Execute the real mount/notify helper functions extracted from providers.js against a real supplier-store.
  const startIdx = providersJs.indexOf("let harnessesController = null;");
  const endIdx = providersJs.indexOf("// The compact page has one card", startIdx);
  assert.ok(startIdx >= 0 && endIdx > startIdx);
  const helperSrc = providersJs.slice(startIdx, endIdx);

  const importGate = Promise.withResolvers();
  let importCount = 0;
  let mountCount = 0;
  let token = "tok-init";
  let activeGlanceView = "overview";
  const viewMode = "full";
  const overviewRoute = bootstrapRoute;
  const { doc, root } = createDomMount();

  let bootAttempt = 0;
  const glanceStore = createSupplierStore({
    navigationId: "providers-recovery",
    fetchJson: async path => {
      if (++bootAttempt === 1) throw Object.assign(new Error("temp_503"), { status: 503 });
      return wirePacket(path, { bootId: "B1", at: Date.now() });
    },
  });
  t.after(() => glanceStore.dispose());

  // Rewrite dynamic import("./harnesses-controller.js") to controlled importGate in isolated sandbox harness.
  const adapted = helperSrc.replace(
    'import("./harnesses-controller.js")',
    "mockImport()",
  );
  const runHarness = new Function(
    "deps",
    `
    let { document, viewMode, activeGlanceView, glanceStore, overviewRoute, readToken, localZone, noteBuild, onLegacyUnauthorized, mockImport } = deps;
    const setView = v => { activeGlanceView = v; };
    const getBootFlag = () => harnessesOverviewBootstrapped;
    const getRequestedFlag = () => harnessesMountRequested;
    const getController = () => harnessesController;
    ${adapted}
    return { scheduleHarnessesMount, notifyHarnessesOverviewUpdated, disposeHarnessesMount, setView, getBootFlag, getRequestedFlag, getController };
    `,
  );

  const mounted = [];
  const harness = runHarness({
    document: doc,
    viewMode,
    activeGlanceView,
    glanceStore,
    overviewRoute,
    readToken: () => token,
    localZone: () => "UTC",
    noteBuild: () => {},
    onLegacyUnauthorized: () => {},
    mockImport: async () => {
      importCount++;
      await importGate.promise;
      return {
        mountHarnessesController: (el, opts) => {
          mountCount++;
          const inst = { el, opts, disposed: false, notifyOverviewUpdated() { return true; }, dispose() { this.disposed = true; } };
          mounted.push(inst);
          return inst;
        },
      };
    },
  });

  // 1) Initial bootstrap fails -> 0 imports, 0 mounts, flag stays false.
  await glanceStore.request(bootstrapRoute);
  assert.equal(glanceStore.header(bootstrapRoute), null);
  harness.scheduleHarnessesMount();
  await new Promise(r => setTimeout(r, 15));
  assert.equal(importCount, 0);
  assert.equal(mountCount, 0);
  assert.equal(harness.getBootFlag(), false);

  // 2) Subsequent revalidate("overview") succeeds -> notifyHarnessesOverviewUpdated() recovers & starts import!
  const reval = await glanceStore.revalidate("overview");
  assert.equal(reval[0].status, "accepted");
  assert.ok(glanceStore.header(bootstrapRoute));
  harness.notifyHarnessesOverviewUpdated();
  await new Promise(r => setTimeout(r, 15));
  assert.equal(harness.getBootFlag(), true, "subsequent valid bootstrap must set harnessesOverviewBootstrapped=true");
  assert.equal(importCount, 1, "should start dynamic import after bootstrap recovery");
  assert.equal(mountCount, 0, "still awaiting async import");

  // 3) Remove token BEFORE dynamic import finishes -> MUST abort mount (0 tokenless requests) & allow reschedule!
  token = "";
  importGate.resolve();
  await new Promise(r => setImmediate(r));
  await new Promise(r => setImmediate(r));
  assert.equal(mountCount, 0, "token removed during import must not mount or send tokenless requests");
  assert.equal(harness.getRequestedFlag(), false, "aborted post-import mount must reset harnessesMountRequested for future retry");

  // 4) Switch away during mount -> skipped; switch back with valid token -> mounts cleanly!
  token = "tok-restored";
  harness.setView("openai");
  harness.scheduleHarnessesMount();
  await new Promise(r => setTimeout(r, 15));
  assert.equal(mountCount, 0, "non-overview view must not mount");

  harness.setView("overview");
  harness.scheduleHarnessesMount();
  await new Promise(r => setTimeout(r, 15));
  await new Promise(r => setImmediate(r));
  assert.equal(mountCount, 1, "returning to overview with valid token must mount cleanly");
  assert.equal(mounted[0].el, root);

  harness.disposeHarnessesMount();
  assert.equal(mounted[0].disposed, true);
});

// ---------------------------------------------------------------------------
// 11. Fix-4 (REVIEW-3) Closure Regressions
// ---------------------------------------------------------------------------

test("Fix-4 P1-2(c): fresh/split/503 cross-point reads on discovery completion recover cleanly in both arrival orders without deleting pure history", async t => {
  const tick = () => new Promise(r => setImmediate(r));
  const ids = ["cursor", "opencode"];
  const makeOv = (n, raw = n) => ({
    range: "today",
    tz: "UTC",
    activeHarnessCount: n,
    generatedAt: "2026-12-27T13:30:00Z",
    globalExactTokens: bd(17 * raw),
    visibleExactTokens: bd(17 * n),
    isExactConserved: n === raw,
    byHarness: ids.slice(0, n).map(harnessId => ({ harnessId, sourceTier: 30, eventCount: 1, exactTokens: bd(17) })),
    byBillingProvider: raw ? [{ billingProviderId: "openai", exactTokens: bd(17 * raw) }] : [],
    last7dByHarness: Object.fromEntries(ids.slice(0, n).map(id => [id, 17])),
  });
  const makeData = (n, raw = n) => ({ ...makeOv(n, raw), today: makeOv(n, raw) });
  const makeSources = (n, pending = false) => ({
    attached: true,
    discoveryPending: pending,
    sources: ids.slice(0, n).map(harnessId => ({ harnessId, sourceTier: 30, installState: "active" })),
  });
  const rowIds = el => Array.from(el.querySelectorAll("tr[data-harness-id]"), tr => tr.dataset.harnessId);

  // 1) REVIEW-3 Scenario 1: fresh, split, and 503 during discoveryPending true -> false
  for (const mode of ["fresh", "split", "503"]) {
    let phase = 0;
    let now = 0;
    let gets = 0;
    let retry = null;
    const { root } = createDomMount();
    const c = createHarnessesController(root, {
      tz: "UTC",
      getToken: () => "demo",
      now: () => now,
      schedule: {
        setTimeout: (fn, ms) => { if (ms < 10000) retry = fn; return fn; },
        clearTimeout: fn => { if (fn === retry) retry = null; },
      },
      fetch: async url => {
        gets++;
        if (url.includes("/sources")) return jsonResponse(phase ? makeSources(1, false) : makeSources(2, true));
        if (!phase) return jsonResponse(makeData(2));
        if (phase === 1 && mode === "split") return jsonResponse(makeData(2));
        if (phase === 1 && mode === "503") return jsonResponse({}, { status: 503 });
        return jsonResponse(makeData(1, 2));
      },
    });
    t.after(() => c.dispose());

    await c.refresh();
    assert.equal(c.getState().discoveryPending, true, mode);
    assert.ok(retry, `${mode}: initial discoveryPending=true must schedule retry`);

    phase = 1;
    now = 1500;
    const run = retry;
    retry = null;
    run();
    await tick();

    phase = 2;
    const notifications = [];
    for (now of [21000, 61000, 121000]) {
      notifications.push(c.notifyOverviewUpdated());
      await tick();
    }

    assert.equal(c.getState().discoveryPending, false, mode);
    assert.equal(Boolean(retry), false, mode);
    assert.deepEqual(notifications, [true, true, true], `${mode}: ordinary notifications must take over`);
    assert.equal(root.hidden, true, `${mode}: retired 2->1 panel must collapse`);
    assert.deepEqual(rowIds(root), [], `${mode}: collapsed panel must render 0 rows`);
    assert.equal(root.querySelector("[data-conserved]")?.dataset.conserved, undefined, mode);
    assert.ok(gets >= 10, `${mode}: expected post-discovery sync + notification refreshes, got ${gets}`);
  }

  // 2) Both arrival orders (overview-first & sources-first) when concurrent overview gets stale 2-item
  //    data and the immediate sequential post-discovery follow-up gets fresh 1-item data.
  for (const arrivalOrder of ["overview-first", "sources-first"]) {
    let phase = 0;
    let overviewRound1Count = 0;
    let retry = null;
    let ovDeferred = null;
    let srcDeferred = null;
    const { root, overviewRoot } = createDomMount();
    const c = createHarnessesController(root, {
      tz: "UTC",
      overviewRoot,
      getToken: () => "demo-order",
      schedule: {
        setTimeout: (fn, ms) => { if (ms < 10000) retry = fn; return fn; },
        clearTimeout: fn => { if (fn === retry) retry = null; },
      },
      fetch: async url => {
        if (phase === 0) {
          return jsonResponse(url.includes("/sources") ? makeSources(2, true) : makeData(2));
        }
        if (url.includes("/sources")) {
          srcDeferred = Promise.withResolvers();
          return await srcDeferred.promise;
        }
        overviewRound1Count++;
        if (overviewRound1Count === 1) {
          ovDeferred = Promise.withResolvers();
          return await ovDeferred.promise;
        }
        // Sequential post-discovery follow-up overview initiated AFTER discoveryPending=false:
        return jsonResponse(makeData(1, 2));
      },
    });
    t.after(() => c.dispose());

    await c.refresh();
    assert.equal(root.hidden, false);

    phase = 1;
    const run = retry;
    retry = null;
    run();
    await tick();
    assert.ok(ovDeferred && srcDeferred, `${arrivalOrder}: both concurrent requests must start`);

    if (arrivalOrder === "overview-first") {
      ovDeferred.resolve(jsonResponse(makeData(2)));
      await tick();
      srcDeferred.resolve(jsonResponse(makeSources(1, false)));
    } else {
      srcDeferred.resolve(jsonResponse(makeSources(1, false)));
      await tick();
      ovDeferred.resolve(jsonResponse(makeData(2)));
    }
    await tick();
    await tick();

    assert.equal(overviewRound1Count, 2, `${arrivalOrder}: must dispatch exactly 1 sequential post-discovery overview`);
    assert.equal(c.getState().discoveryPending, false, arrivalOrder);
    assert.equal(c.getState().showDimensionToggle, false, arrivalOrder);
    assert.equal(root.hidden, true, `${arrivalOrder}: sequential post-discovery overview must hide retired panel immediately`);
    assert.equal(root.children.length, 0, arrivalOrder);
    assert.equal(overviewRoot.dataset.harnessDimension, undefined, arrivalOrder);
  }

  // 3) Pure-history unregistered tool (never in /sources before or after discovery) must NOT be deleted.
  {
    let phase = 0;
    let now = 0;
    let retry = null;
    const { root } = createDomMount();
    const c = createHarnessesController(root, {
      tz: "UTC",
      getToken: () => "demo-pure-hist",
      now: () => now,
      schedule: {
        setTimeout: (fn, ms) => { if (ms < 10000) retry = fn; return fn; },
        clearTimeout: fn => { if (fn === retry) retry = null; },
      },
      fetch: async url => {
        if (url.includes("/sources")) return jsonResponse(makeSources(1, phase === 0));
        return jsonResponse(makeData(2));
      },
    });
    t.after(() => c.dispose());

    await c.refresh();
    phase = 1;
    now = 1500;
    const run = retry;
    retry = null;
    run();
    await tick();

    assert.equal(c.getState().discoveryPending, false);
    assert.equal(root.hidden, false, "pure-history unregistered tool must remain visible after discovery");
    assert.deepEqual(rowIds(root).sort(), ["cursor", "opencode"]);
    now = 30000;
    assert.equal(c.notifyOverviewUpdated(), false, "settled pure-history view should not poll needlessly");
  }
});

test("Fix-4 P1-2(a): switching to yesterday keeps unregistered today/7d rows without leaking today tokens into yesterday", async t => {
  const ids = ["cursor", "opencode"];
  const makeOv = n => ({
    range: "today",
    tz: "UTC",
    activeHarnessCount: n,
    generatedAt: "2026-12-27T13:30:00Z",
    globalExactTokens: bd(17 * n),
    visibleExactTokens: bd(17 * n),
    isExactConserved: true,
    byHarness: ids.slice(0, n).map(harnessId => ({ harnessId, sourceTier: 30, eventCount: 1, exactTokens: bd(17) })),
    byBillingProvider: n ? [{ billingProviderId: "openai", exactTokens: bd(17 * n) }] : [],
    last7dByHarness: Object.fromEntries(ids.slice(0, n).map(id => [id, 17])),
  });
  const todayData = { ...makeOv(2), today: makeOv(2) };
  const yesterdayData = {
    ...todayData,
    range: "yesterday",
    byHarness: [],
    byBillingProvider: [],
    globalExactTokens: bd(0),
    visibleExactTokens: bd(0),
  };
  const disabledOnlySources = {
    attached: true,
    discoveryPending: false,
    sources: [{ harnessId: "cline", installState: "disabled" }],
  };

  // Both arrival orders produce identical 2-row yesterday tables and 0 yesterday range exact total.
  for (const order of ["overview-first", "sources-first"]) {
    const { root } = createDomMount();
    const c = createHarnessesController(root, {
      getToken: () => "demo-yest-unreg",
      tz: "UTC",
      fetch: async url => jsonResponse(
        url.includes("/sources")
          ? disabledOnlySources
          : url.includes("yesterday")
            ? yesterdayData
            : todayData,
      ),
    });
    t.after(() => c.dispose());

    if (order === "overview-first") {
      await c.loadOverview();
      await c.loadSources();
    } else {
      await c.loadSources();
      await c.loadOverview();
    }
    c.setDimension("harness");
    assert.deepEqual(
      Array.from(root.querySelectorAll("tr[data-harness-id]"), tr => tr.dataset.harnessId),
      ["cursor", "opencode"],
      `${order} today`,
    );

    const res = await c.setRange("yesterday");
    assert.equal(res.status, "ok", order);
    assert.equal(root.hidden, false, `${order}: yesterday must keep panel visible`);
    assert.deepEqual(
      Array.from(root.querySelectorAll("tr[data-harness-id]"), tr => tr.dataset.harnessId),
      ["cursor", "opencode"],
      `${order}: yesterday must retain unregistered today/7d rows`,
    );
    assert.equal(root.querySelector(".ov-harnesses-empty"), null, `${order}: must not show empty state`);
    assert.equal(root.querySelector("[data-exact-total]")?.getAttribute("data-exact-total"), "0",
      `${order}: yesterday range exact total must remain 0`);
    assert.equal(root.querySelector("[data-visible-exact-total]")?.getAttribute("data-visible-exact-total"), "0",
      `${order}: yesterday visible exact total must remain 0`);
    assert.equal(root.querySelectorAll(".ov-harnesses-bar i").length, 0,
      `${order}: yesterday empty byHarness must render 0 share bar segments`);
    for (const id of ids) {
      const tr = root.querySelector(`tr[data-harness-id="${id}"]`);
      const cells = Array.from(tr.querySelectorAll("td.ov-num"), td => td.textContent);
      assert.deepEqual(cells, ["17", "17", "—"], `${order}: ${id} columns must show today=17, 7d=17, est=—`);
    }
    assert.equal(shouldShowHarnessDimensionToggle(yesterdayData, disabledOnlySources), true,
      `${order}: standalone toggle rule must match controller`);
  }

  // Today has only cursor, 7d also has unregistered opencode -> yesterday retains both with accurate columns.
  {
    const { root } = createDomMount();
    const todayOne = {
      ...makeOv(1),
      activeHarnessCount: 2,
      last7dByHarness: { cursor: 17, opencode: 17 },
      today: makeOv(1),
    };
    const yesterdayWeekSplit = {
      ...todayOne,
      range: "yesterday",
      byHarness: [],
      byBillingProvider: [],
      globalExactTokens: bd(0),
      visibleExactTokens: bd(0),
    };
    const c = createHarnessesController(root, {
      getToken: () => "demo-7d-unreg",
      tz: "UTC",
      fetch: async url => jsonResponse(
        url.includes("/sources")
          ? disabledOnlySources
          : url.includes("yesterday")
            ? yesterdayWeekSplit
            : todayOne,
      ),
    });
    t.after(() => c.dispose());

    await c.refresh();
    c.setDimension("harness");
    await c.setRange("yesterday");
    assert.deepEqual(
      Array.from(root.querySelectorAll("tr[data-harness-id]"), tr => tr.dataset.harnessId),
      ["cursor", "opencode"],
    );
    const openCodeCells = Array.from(
      root.querySelector('tr[data-harness-id="opencode"]').querySelectorAll("td.ov-num"),
      td => td.textContent,
    );
    assert.deepEqual(openCodeCells, ["—", "17", "—"], "7d-only unregistered opencode must show today=—, 7d=17");
  }
});

test("Fix-4 P1-2(c): POST rescan disabled+503 never resurrects when /sources later omits it, and POST rescan not_installed+503 lets ordinary notifications recover", async t => {
  const tick = () => new Promise(r => setImmediate(r));
  const ids = ["cursor", "opencode"];
  const makeOv = (n, raw = n) => ({
    range: "today",
    tz: "UTC",
    activeHarnessCount: n,
    generatedAt: "2026-12-27T13:30:00Z",
    globalExactTokens: bd(17 * raw),
    visibleExactTokens: bd(17 * n),
    isExactConserved: n === raw,
    byHarness: ids.slice(0, n).map(harnessId => ({ harnessId, sourceTier: 30, eventCount: 1, exactTokens: bd(17) })),
    byBillingProvider: raw ? [{ billingProviderId: "openai", exactTokens: bd(17 * raw) }] : [],
    last7dByHarness: Object.fromEntries(ids.slice(0, n).map(id => [id, 17])),
  });
  const makeData = (n, raw = n) => ({ ...makeOv(n, raw), today: makeOv(n, raw) });
  const makeSources = n => ({
    attached: true,
    discoveryPending: false,
    sources: ids.slice(0, n).map(harnessId => ({ harnessId, sourceTier: 30, installState: "active" })),
  });

  // 1) POST rescan disabled + 503 -> later /sources omits opencode + 503 -> MUST stay hidden (no resurrection);
  //    then a genuine post-downgrade 200 OK overview with >= 2 visible tools reopens cleanly.
  {
    const { root, overviewRoot } = createDomMount();
    let stage = "init";
    let now = 0;
    const c = createHarnessesController(root, {
      getToken: () => "demo-disabled-lock",
      tz: "UTC",
      overviewRoot,
      now: () => now,
      fetch: async url => {
        if (url.includes("/rescan")) {
          stage = "post503";
          const s = makeSources(1);
          s.sources.push({ harnessId: "opencode", installState: "disabled" });
          return jsonResponse(s);
        }
        if (url.includes("/sources")) {
          if (stage === "init") return jsonResponse(makeSources(2));
          if (stage === "recovered2") {
            return jsonResponse({
              attached: true,
              discoveryPending: false,
              sources: [
                { harnessId: "cursor", sourceTier: 30, installState: "active" },
                { harnessId: "claude_code", sourceTier: 10, installState: "active" },
              ],
            });
          }
          return jsonResponse(makeSources(1));
        }
        if (stage === "init") return jsonResponse(makeData(2));
        if (stage === "post503") return jsonResponse({}, { status: 503 });
        return jsonResponse({
          range: "today",
          tz: "UTC",
          activeHarnessCount: 2,
          generatedAt: "2026-12-27T13:35:00Z",
          globalExactTokens: bd(34),
          visibleExactTokens: bd(34),
          isExactConserved: true,
          byHarness: [
            { harnessId: "cursor", sourceTier: 30, eventCount: 1, exactTokens: bd(17) },
            { harnessId: "claude_code", sourceTier: 10, eventCount: 1, exactTokens: bd(17) },
          ],
          byBillingProvider: [{ billingProviderId: "openai", exactTokens: bd(34) }],
          today: {
            byHarness: [
              { harnessId: "cursor", sourceTier: 30, eventCount: 1, exactTokens: bd(17) },
              { harnessId: "claude_code", sourceTier: 10, eventCount: 1, exactTokens: bd(17) },
            ],
          },
          last7dByHarness: { cursor: 17, claude_code: 17 },
        });
      },
    });
    t.after(() => c.dispose());

    await c.refresh();
    assert.equal(root.hidden, false);
    assert.equal(root.children.length, 4);
    assert.equal(overviewRoot.dataset.harnessDimension, "provider");

    await c.rescan();
    assert.equal(root.hidden, true, "disabled + 503 must hide root");
    assert.equal(root.children.length, 0, "disabled + 503 must remove child hosts");
    assert.equal(overviewRoot.dataset.harnessDimension, undefined, "disabled + 503 must clear data-harness-dimension");

    // Next notification fetches sources WITHOUT disabled opencode while overview is still 503: MUST NOT resurrect!
    now = 60000;
    const sent = c.notifyOverviewUpdated();
    await tick();
    assert.equal(sent, true);
    assert.equal(root.hidden, true, "omitting old disabled source while overview 503 must NOT resurrect panel");
    assert.equal(root.children.length, 0, "must create 0 child containers while hide-locked");
    assert.equal(overviewRoot.dataset.harnessDimension, undefined, "must not re-add data-harness-dimension");

    // Stale bootstrap summary cannot resurrect while hide-locked either.
    c.applyBootstrapSummary({
      activeHarnessCount: 2,
      todayByHarness: { cursor: 17, opencode: 17 },
      todayExactTokens: 34,
      isExactConserved: true,
    });
    assert.equal(root.hidden, true);
    assert.equal(root.children.length, 0);

    // Genuine post-downgrade 200 OK overview with 2 visible tools lifts hide-lock and reopens cleanly.
    stage = "recovered2";
    now = 120000;
    assert.equal(c.notifyOverviewUpdated(), true);
    await tick();
    assert.equal(root.hidden, false, "fresh post-downgrade 200 OK overview with >= 2 tools must reopen");
    assert.equal(root.children.length, 4);
    assert.equal(overviewRoot.dataset.harnessDimension, "provider");
    assert.deepEqual(
      Array.from(root.querySelectorAll("tr[data-harness-id]"), tr => tr.dataset.harnessId).sort(),
      ["claude_code", "cursor"],
    );
  }

  // 2) POST rescan omits retired (not_installed) opencode + overview 503 -> ordinary notifications MUST
  //    return true (never permanently wedged), keep retrying across 503, and collapse once overview recovers.
  {
    const { root, overviewRoot } = createDomMount();
    let stage = "init";
    let now = 0;
    const c = createHarnessesController(root, {
      getToken: () => "demo-not-installed-503",
      tz: "UTC",
      overviewRoot,
      now: () => now,
      fetch: async url => {
        if (url.includes("/rescan")) {
          stage = "post503";
          return jsonResponse(makeSources(1));
        }
        if (url.includes("/sources")) {
          return jsonResponse(makeSources(stage === "init" ? 2 : 1));
        }
        if (stage === "init") return jsonResponse(makeData(2));
        if (stage === "post503") return jsonResponse({}, { status: 503 });
        return jsonResponse(makeData(1, 2));
      },
    });
    t.after(() => c.dispose());

    await c.refresh();
    await c.rescan();
    assert.equal(root.hidden, false);
    assert.equal(root.children.length, 4);
    assert.equal(overviewRoot.dataset.harnessDimension, "provider");

    // Still 503 on next ordinary notification -> notification MUST be accepted (true) rather than swallowed!
    now = 60000;
    assert.equal(c.notifyOverviewUpdated(), true, "not_installed POST+503 must keep ordinary notification enabled");
    await tick();
    assert.equal(root.hidden, false);

    // Once overview recovers to post-retirement 1-item data, the next ordinary notification collapses the panel!
    stage = "recovered1";
    now = 120000;
    assert.equal(c.notifyOverviewUpdated(), true, "subsequent ordinary notification must retry until fresh overview commits");
    await tick();
    assert.equal(root.hidden, true, "recovered post-rescan overview must collapse retired panel");
    assert.equal(root.children.length, 0);
    assert.equal(overviewRoot.dataset.harnessDimension, undefined);
  }
});

// ---------------------------------------------------------------------------
// 12. Fix-5 (REVIEW-4) Closure Regressions
// ---------------------------------------------------------------------------

test("Fix-5 P1-2(c): initial concurrent cross-discovery, initial sources 503, and post-generation-switch 503 recover via ordinary notifications while preserving throttle and pure history", async t => {
  const tick = () => new Promise(r => setImmediate(r));
  const ids = ["cursor", "opencode"];
  const makeOv = (n, raw = n) => ({
    range: "today",
    tz: "UTC",
    activeHarnessCount: n,
    generatedAt: "2026-12-27T13:30:00Z",
    globalExactTokens: bd(17 * raw),
    visibleExactTokens: bd(17 * n),
    isExactConserved: n === raw,
    byHarness: ids.slice(0, n).map(harnessId => ({ harnessId, sourceTier: 30, eventCount: 1, exactTokens: bd(17) })),
    byBillingProvider: raw ? [{ billingProviderId: "openai", exactTokens: bd(17 * raw) }] : [],
    last7dByHarness: Object.fromEntries(ids.slice(0, n).map(id => [id, 17])),
  });
  const makeData = (n, raw = n) => ({ ...makeOv(n, raw), today: makeOv(n, raw) });
  const makeSources = (n, pending = false) => ({
    attached: true,
    discoveryPending: pending,
    sources: ids.slice(0, n).map(harnessId => ({ harnessId, sourceTier: 30, installState: "active" })),
  });
  // Intentional earlier lastProbeAtUtc (< overview.generatedAt) mirrors cycle start time in HarnessDiscoveryService.
  const completed = {
    ...makeSources(1, false),
    lastProbeAtUtc: "2026-12-27T13:29:59Z",
    generatedAt: "2026-12-27T13:30:01Z",
  };
  const rowIds = el => Array.from(el.querySelectorAll("tr[data-harness-id]"), tr => tr.dataset.harnessId);

  // 1) Initial concurrent load straddling discovery completion (http=200) and initial sources failure (http=503),
  //    in BOTH arrival orders.
  for (const first of ["overview", "sources"]) {
    for (const http of [200, 503]) {
      let now = 0;
      let gets = 0;
      const { root, overviewRoot } = createDomMount();
      const s = Promise.withResolvers();
      const o = Promise.withResolvers();
      const c = createHarnessesController(root, {
        getToken: () => "demo-fix5-init",
        tz: "UTC",
        overviewRoot,
        autoLoad: true,
        now: () => now,
        fetch: async u => {
          const src = u.includes("/sources");
          if (++gets <= 2) return src ? s.promise : o.promise;
          return jsonResponse(src ? completed : makeData(1, 2));
        },
      });
      t.after(() => c.dispose());

      const release = k => (k === "overview"
        ? o.resolve(jsonResponse(makeData(2)))
        : s.resolve(jsonResponse(http === 200 ? completed : {}, { status: http })));
      release(first);
      await tick();
      release(first === "overview" ? "sources" : "overview");
      await tick();

      if (http === 503) {
        // Still within 15s throttle window -> ordinary notification stays throttled.
        now = 5000;
        assert.equal(c.notifyOverviewUpdated(), false, `${first}/${http}: must respect 15s throttle`);
      }

      const sent = [];
      for (now of [21000, 61000, 121000]) {
        sent.push(c.notifyOverviewUpdated());
        await tick();
      }
      assert.deepEqual(sent, [true, true, true], `${first}/${http}: ordinary notifications must sync`);
      assert.equal(c.getState().discoveryPending, false, `${first}/${http}: discoveryPending must settle false`);
      assert.equal(root.hidden, true, `${first}/${http}: retired 2->1 panel must collapse`);
      assert.equal(root.children.length, 0, `${first}/${http}: collapsed root must have 0 children`);
      assert.deepEqual(rowIds(root), [], `${first}/${http}`);
      assert.equal(overviewRoot.dataset.harnessDimension, undefined, `${first}/${http}`);
      assert.equal(root.querySelector("[data-conserved]")?.dataset.conserved, undefined, `${first}/${http}`);
    }
  }

  // 2) Initial concurrent load where the immediate confirmation overview hits 503 -> throttled at 5s,
  //    then ordinary notification at 21s recovers and collapses.
  for (const first of ["overview", "sources"]) {
    let now = 0;
    let gets = 0;
    const { root } = createDomMount();
    const s = Promise.withResolvers();
    const o = Promise.withResolvers();
    const c = createHarnessesController(root, {
      getToken: () => "demo-fix5-init-confirm503",
      tz: "UTC",
      autoLoad: true,
      now: () => now,
      fetch: async u => {
        const src = u.includes("/sources");
        const idx = ++gets;
        if (idx <= 2) return src ? s.promise : o.promise;
        if (idx === 3) return jsonResponse({}, { status: 503 });
        return jsonResponse(src ? completed : makeData(1, 2));
      },
    });
    t.after(() => c.dispose());

    const release = k => (k === "overview" ? o.resolve(jsonResponse(makeData(2))) : s.resolve(jsonResponse(completed)));
    release(first);
    await tick();
    release(first === "overview" ? "sources" : "overview");
    await tick();

    assert.equal(gets, 3, `${first}: must perform exactly 1 bounded confirmation overview`);
    assert.equal(root.hidden, false, `${first}: stale overview remains temporarily while confirmation returned 503`);

    now = 5000;
    assert.equal(c.notifyOverviewUpdated(), false, `${first}: must maintain 15s throttle after confirmation 503`);

    now = 21000;
    assert.equal(c.notifyOverviewUpdated(), true, `${first}: ordinary notification after throttle must recover`);
    await tick();
    assert.equal(root.hidden, true, `${first}: recovered overview must collapse`);
    assert.equal(root.children.length, 0, `${first}`);
  }

  // 3) Pure-history unregistered tool survives initial concurrent load (both http=200 and http=503, both orders)
  //    and stops polling once confirmed.
  for (const first of ["overview", "sources"]) {
    for (const http of [200, 503]) {
      let now = 0;
      let gets = 0;
      const { root } = createDomMount();
      const s = Promise.withResolvers();
      const o = Promise.withResolvers();
      const c = createHarnessesController(root, {
        getToken: () => "demo-fix5-pure-history",
        tz: "UTC",
        autoLoad: true,
        now: () => now,
        fetch: async u => {
          const src = u.includes("/sources");
          if (++gets <= 2) return src ? s.promise : o.promise;
          return jsonResponse(src ? completed : makeData(2));
        },
      });
      t.after(() => c.dispose());

      const release = k => (k === "overview"
        ? o.resolve(jsonResponse(makeData(2)))
        : s.resolve(jsonResponse(http === 200 ? completed : {}, { status: http })));
      release(first);
      await tick();
      release(first === "overview" ? "sources" : "overview");
      await tick();

      const sent = [];
      for (now of [21000, 61000, 121000]) {
        sent.push(c.notifyOverviewUpdated());
        await tick();
      }
      assert.deepEqual(
        sent,
        http === 200 ? [false, false, false] : [true, false, false],
        `${first}/${http}: pure-history steady state must not introduce continuous polling`,
      );
      assert.equal(gets, http === 200 ? 3 : 5, `${first}/${http}: bounded confirmation gets only`);
      assert.equal(root.hidden, false, `${first}/${http}: pure-history unregistered tool must stay visible`);
      assert.deepEqual(rowIds(root), ["cursor", "opencode"], `${first}/${http}`);
      assert.equal(root.querySelector("[data-exact-total]")?.dataset.exactTotal, "34", `${first}/${http}`);
      assert.equal(root.querySelector("[data-conserved]")?.dataset.conserved, "verified", `${first}/${http}`);
    }
  }

  // 4) Post-generation-switch 503 (both discovery and rescan modes vs same-generation control)
  //    continues syncing on throttled ordinary notifications until the new generation commits a valid overview.
  for (const mode of ["rescan", "discovery", "control"]) {
    let now = 0;
    let phase = 0;
    const { root, overviewRoot } = createDomMount();
    const c = createHarnessesController(root, {
      getToken: () => "demo-fix5-gen",
      tz: "UTC",
      overviewRoot,
      now: () => now,
      discoveryRetryDelaysMs: [],
      fetch: async u => {
        if (u.includes("/rescan")) return jsonResponse({ attached: true, sources: completed.sources });
        if (u.includes("/sources")) return jsonResponse(phase ? completed : makeSources(2, mode === "discovery"));
        return phase === 0
          ? jsonResponse(makeData(2))
          : phase === 1
            ? jsonResponse({}, { status: 503 })
            : jsonResponse(makeData(1, 2));
      },
    });
    t.after(() => c.dispose());

    await c.refresh();
    phase = 1;
    if (mode === "discovery") await c.refresh();
    else await c.rescan();

    if (mode !== "control") {
      assert.equal(c.notifyOverviewUpdated({ force: true }), true, `${mode}: force notification`);
      assert.equal(c.notifyOverviewUpdated(), true, `${mode}: new-generation first notification`);
      await tick();
      now = 5000;
      assert.equal(c.notifyOverviewUpdated(), false, `${mode}: new generation must still obey 15s throttle`);
    }

    phase = 2;
    const sent = [];
    for (now of [21000, 61000, 121000]) {
      sent.push(c.notifyOverviewUpdated());
      await tick();
    }
    assert.deepEqual(sent, [true, true, true], `${mode}: ordinary notifications must recover after 503`);
    assert.equal(root.hidden, true, `${mode}: panel must collapse after new-generation valid overview`);
    assert.equal(root.children.length, 0, `${mode}`);
    assert.deepEqual(rowIds(root), [], `${mode}`);
    assert.equal(overviewRoot.dataset.harnessDimension, undefined, `${mode}`);
  }

  // 5) Generation switch steady-state control: once new generation commits valid 2-item overview & sources,
  //    ordinary notifications stop polling.
  {
    let now = 0;
    const { root } = createDomMount();
    const c = createHarnessesController(root, {
      getToken: () => "demo-fix5-gen-settled",
      tz: "UTC",
      now: () => now,
      fetch: async u => jsonResponse(u.includes("/sources") ? completed : makeData(2)),
    });
    t.after(() => c.dispose());

    await c.refresh();
    c.notifyOverviewUpdated({ force: true });
    assert.equal(c.notifyOverviewUpdated(), true);
    await tick();

    const sent = [];
    for (now of [21000, 61000, 121000]) {
      sent.push(c.notifyOverviewUpdated());
      await tick();
    }
    assert.deepEqual(sent, [false, false, false], "settled new generation with 2 tools must not keep polling");
    assert.deepEqual(rowIds(root), ["cursor", "opencode"]);
  }
});

test("Fix-5 P1-2(c): disabled source arriving first while hidden never resurrects on omit+503, and fresh 200 OK allows recovery", async t => {
  const tick = () => new Promise(r => setImmediate(r));
  const ids = ["cursor", "opencode"];
  const makeOv = (n, raw = n) => ({
    range: "today",
    tz: "UTC",
    activeHarnessCount: n,
    generatedAt: "2026-12-27T13:30:00Z",
    globalExactTokens: bd(17 * raw),
    visibleExactTokens: bd(17 * n),
    isExactConserved: n === raw,
    byHarness: ids.slice(0, n).map(harnessId => ({ harnessId, sourceTier: 30, eventCount: 1, exactTokens: bd(17) })),
    byBillingProvider: raw ? [{ billingProviderId: "openai", exactTokens: bd(17 * raw) }] : [],
    last7dByHarness: Object.fromEntries(ids.slice(0, n).map(id => [id, 17])),
  });
  const makeData = (n, raw = n) => ({ ...makeOv(n, raw), today: makeOv(n, raw) });
  const makeSources = (n, pending = false) => ({
    attached: true,
    discoveryPending: pending,
    sources: ids.slice(0, n).map(harnessId => ({ harnessId, sourceTier: 30, installState: "active" })),
  });
  const rowIds = el => Array.from(el.querySelectorAll("tr[data-harness-id]"), tr => tr.dataset.harnessId);

  const twoFreshOverview = {
    range: "today",
    tz: "UTC",
    activeHarnessCount: 2,
    generatedAt: "2026-12-27T13:35:00Z",
    globalExactTokens: bd(34),
    visibleExactTokens: bd(34),
    isExactConserved: true,
    byHarness: [
      { harnessId: "cursor", sourceTier: 30, eventCount: 1, exactTokens: bd(17) },
      { harnessId: "claude_code", sourceTier: 10, eventCount: 1, exactTokens: bd(17) },
    ],
    byBillingProvider: [{ billingProviderId: "openai", exactTokens: bd(34) }],
    today: {
      byHarness: [
        { harnessId: "cursor", sourceTier: 30, eventCount: 1, exactTokens: bd(17) },
        { harnessId: "claude_code", sourceTier: 10, eventCount: 1, exactTokens: bd(17) },
      ],
    },
    last7dByHarness: { cursor: 17, claude_code: 17 },
  };
  const twoFreshSources = {
    attached: true,
    discoveryPending: false,
    sources: [
      { harnessId: "cursor", sourceTier: 30, installState: "active" },
      { harnessId: "claude_code", sourceTier: 10, installState: "active" },
    ],
  };

  for (const first of ["sources", "overview"]) {
    for (const recovery of ["one", "two-new", "two-reenable-ov-first"]) {
      let now = 0;
      let phase = 0;
      let retry = null;
      let reads = 0;
      const { root, overviewRoot } = createDomMount();
      const disabled = makeSources(1, false);
      disabled.sources.push({ harnessId: "opencode", installState: "disabled" });

      const c = createHarnessesController(root, {
        getToken: () => "demo-fix5-disabled-first",
        tz: "UTC",
        overviewRoot,
        now: () => now,
        schedule: {
          setTimeout: (fn, ms) => { if (ms < 10000) retry = fn; return fn; },
          clearTimeout: fn => { if (fn === retry) retry = null; },
        },
        fetch: async u => {
          const src = u.includes("/sources");
          if (phase === 0) return src ? jsonResponse(makeSources(2, true)) : jsonResponse({}, { status: 503 });
          if (phase === 1) {
            if (src !== (first === "sources")) await tick();
            return src ? jsonResponse(disabled) : (++reads === 1 ? jsonResponse(makeData(2)) : jsonResponse({}, { status: 503 }));
          }
          if (phase === 2) {
            return src ? jsonResponse(makeSources(1, false)) : jsonResponse({}, { status: 503 });
          }
          if (recovery === "one") {
            return src ? jsonResponse(makeSources(1, false)) : jsonResponse(makeData(1, 2));
          }
          if (recovery === "two-new") {
            return src ? jsonResponse(twoFreshSources) : jsonResponse(twoFreshOverview);
          }
          // two-reenable-ov-first: overview arrives before sources when opencode is re-enabled.
          if (src) await tick();
          return src ? jsonResponse(makeSources(2, false)) : jsonResponse(makeData(2));
        },
      });
      t.after(() => c.dispose());

      await c.refresh();
      assert.equal(root.hidden, true);
      assert.ok(retry);

      phase = 1;
      now = 1500;
      const run = retry;
      retry = null;
      run();
      await tick();
      await tick();
      await tick();

      const tag = `${first}/${recovery}`;
      assert.equal(reads, 2, `${tag}: followup overview must have run`);
      assert.equal(c.getState().discoveryPending, false, tag);
      assert.equal(root.hidden, true, `${tag}: post-followup must stay hidden`);
      assert.equal(root.children.length, 0, `${tag}: post-followup must have 0 children`);
      assert.equal(overviewRoot.dataset.harnessDimension, undefined, `${tag}`);

      // Phase 2: /sources omits opencode while /overview returns 503 -> MUST NOT resurrect!
      phase = 2;
      now = 61000;
      assert.equal(c.notifyOverviewUpdated(), true, `${tag}: omit+503 notify`);
      await tick();
      assert.equal(root.hidden, true, `${tag}: omit+503 must never resurrect hidden panel`);
      assert.equal(root.children.length, 0, `${tag}: omit+503 must create 0 child containers`);
      assert.equal(overviewRoot.dataset.harnessDimension, undefined, `${tag}: omit+503 must not write data-harness-dimension`);
      assert.deepEqual(rowIds(root), [], `${tag}`);

      // Phase 3: Fresh 200 OK overview settles honestly (stays hidden for 1 item, reopens for 2 items).
      phase = 3;
      now = 121000;
      assert.equal(c.notifyOverviewUpdated(), true, `${tag}: recovery notify`);
      await tick();
      await tick();
      if (recovery === "one") {
        assert.equal(root.hidden, true, `${tag}: 1-item recovery stays hidden`);
        assert.equal(root.children.length, 0, `${tag}`);
        assert.equal(overviewRoot.dataset.harnessDimension, undefined, `${tag}`);
      } else {
        assert.equal(root.hidden, false, `${tag}: fresh 2-item 200 OK overview must reopen panel`);
        assert.equal(root.children.length, 4, `${tag}`);
        assert.equal(overviewRoot.dataset.harnessDimension, "provider", `${tag}`);
        assert.deepEqual(
          rowIds(root).sort(),
          recovery === "two-new" ? ["claude_code", "cursor"] : ["cursor", "opencode"],
          `${tag}: reopened panel must render fresh 2-item rows`,
        );
      }
    }
  }
});

test("Fix-5 P1-2(a): yesterday table with official today.visibleExactTokens never renders visibleExactTokens as a harness row when today.byHarness empties", async t => {
  const cline = {
    harnessId: "cline",
    sourceTier: 30,
    displayName: "Cline",
    eventCount: 1,
    catalogSourceTier: 30,
    exactTokens: bd(31),
    estimatedTokens: bd(0),
  };
  const todaySnapshot = {
    fromUtc: "2026-12-27T00:00:00Z",
    toUtc: "2026-12-27T13:30:00Z",
    globalExactTokens: bd(31),
    globalEstimatedTokens: bd(0),
    isExactConserved: true,
    byHarness: [cline],
    visibleExactTokens: bd(31),
  };
  const yesterdayPayload = {
    range: "yesterday",
    tz: "UTC",
    activeHarnessCount: 3,
    generatedAt: "2026-12-27T13:30:00Z",
    globalExactTokens: bd(0),
    visibleExactTokens: bd(0),
    isExactConserved: true,
    byHarness: [],
    byBillingProvider: [],
    today: todaySnapshot,
    last7dByHarness: { cursor: 17, opencode: 23, cline: 31 },
  };
  const todayPayload = {
    ...yesterdayPayload,
    range: "today",
    byHarness: [cline],
    globalExactTokens: bd(31),
    visibleExactTokens: bd(31),
    byBillingProvider: [{ billingProviderId: "openai", exactTokens: bd(31) }],
  };
  const srcFor = installState => ({
    attached: true,
    discoveryPending: false,
    sources: [{ harnessId: "cline", sourceTier: 30, installState }],
  });
  const tableRows = el => Array.from(
    el.querySelectorAll("tr[data-harness-id]"),
    tr => [tr.dataset.harnessId, ...Array.from(tr.querySelectorAll("td.ov-num"), td => td.textContent)],
  );

  // Direct panel projection for both disabled and not_installed must never emit visibleExactTokens.
  for (const mode of ["disabled", "not_installed"]) {
    const s = srcFor(mode);
    assert.equal(shouldShowHarnessDimensionToggle(yesterdayPayload, s), true, mode);
    assert.deepEqual(projectHarnessPanelRows(yesterdayPayload, s).map(x => x.harnessId), ["opencode", "cursor"], mode);
    const share = projectHarnessShareBars(yesterdayPayload, { sources: s });
    assert.deepEqual(share.bars, [], mode);
    assert.equal(share.totalExact, "0", mode);
    assert.equal(share.conservationState, "verified", mode);
  }

  // Live controller flow: today -> yesterday -> POST /rescan disables Cline + overview 503.
  let post = false;
  const { root } = createDomMount();
  const c = createHarnessesController(root, {
    getToken: () => "demo-fix5-yesterday-visible-exact",
    tz: "UTC",
    fetch: async u => {
      if (u.includes("/rescan")) {
        post = true;
        return jsonResponse(srcFor("disabled"));
      }
      if (u.includes("/sources")) return jsonResponse(srcFor(post ? "disabled" : "active"));
      return post
        ? jsonResponse({}, { status: 503 })
        : jsonResponse(u.includes("yesterday") ? yesterdayPayload : todayPayload);
    },
  });
  t.after(() => c.dispose());

  await c.refresh();
  c.setDimension("harness");
  await c.setRange("yesterday");
  assert.deepEqual(tableRows(root), [
    ["cline", "31", "31", "—"],
    ["opencode", "—", "23", "—"],
    ["cursor", "—", "17", "—"],
  ]);

  const result = await c.rescan();
  assert.equal(result.overview.status, "error");
  assert.equal(result.overview.httpStatus, 503);
  assert.equal(root.hidden, false, "two historical tools remain eligible");
  assert.deepEqual(tableRows(root), [
    ["opencode", "—", "23", "—"],
    ["cursor", "—", "17", "—"],
  ], "emptied today.byHarness must never render today.visibleExactTokens as a harness row");
  assert.equal(root.querySelector("[data-exact-total]")?.dataset.exactTotal, "0");
  assert.equal(root.querySelector("[data-visible-exact-total]")?.dataset.visibleExactTotal, "0");
  assert.equal(root.querySelector("[data-conserved]")?.dataset.conserved, "verified");
  assert.equal(root.querySelectorAll(".ov-harnesses-bar i").length, 0);
});
