// Reusable DOM / VM / fetch / timer test harness for Codex capacity and forecast specs.
// Does not register any top-level tests; safe to import from multiple spec files.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { runInNewContext } from "node:vm";
import * as capacity from "../../../src/TokenScope.App/wwwroot/openai-capacity.js";
import * as t3 from "../../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import * as quota from "../../../src/TokenScope.App/wwwroot/quota-figures.js";
import * as unified from "../../../src/TokenScope.App/wwwroot/unified-forecast.js";
import { ACCOUNT_LABELS } from "../../../src/TokenScope.App/wwwroot/glance-shell.js";

export const DEFAULT_FIXED_NOW = Date.parse("2026-12-27T10:00:00Z");
export const HOUR_MS = 3600000;

const PROVIDERS_MARKER = "// ------------------------------------------------------------ Claude Code";
const providersFile = await readFile(new URL("../../../src/TokenScope.App/wwwroot/providers.js", import.meta.url), "utf8");
const markerIndex = providersFile.indexOf(PROVIDERS_MARKER);
if (markerIndex < 0) {
  throw new Error("Could not locate Claude Code section marker in providers.js");
}
const providersPrefixSource = providersFile
  .slice(0, markerIndex)
  .replace(/^import .+;\r?\n/gm, "");

export const sharedModules = Object.freeze({
  ...t3,
  ...quota,
  ...capacity,
  ...unified,
  ACCOUNT_LABELS,
});

export function bounds(low, high = low) {
  return { low, high };
}

export function stampFrom(baseNow = DEFAULT_FIXED_NOW, delta = 0) {
  return new Date(baseNow + delta).toISOString();
}

export function createCodexFixture(overrides = {}, baseNow = DEFAULT_FIXED_NOW) {
  const stamp = (delta = 0) => stampFrom(baseNow, delta);
  const window = {
    windowKey: "pool-a-primary",
    accountKey: "scope-a",
    accountKeySource: "codex_account_id",
    plan: "pro",
    limitId: "codex",
    windowName: "primary",
    windowMinutes: 300,
    observedAt: stamp(-30000),
    resetsAt: stamp(HOUR_MS),
    remainingPercent: 46,
    usedPercent: 54,
    phase: "active",
    freshness: {
      state: "fresh",
      sources: [{ source: "codex_app_server_v2", lastAt: stamp(-30000) }],
    },
    ...overrides,
  };
  return {
    schemaVersion: 2,
    provider: "codex",
    generatedAt: stamp(),
    quality: { methodVersion: "codex-capacity-v1" },
    account: { plan: window.plan ?? "pro" },
    window,
    windows: window.windowKey ? [{ ...window }] : [],
    binding: { windowKey: window.windowKey },
    diagnostics: { rawResetSeconds: [] },
    capacity: {
      version: 1,
      basisText: "按本窗口官读及适用价卡计费分量。",
      models: [
        {
          modelId: "gpt-6.2-sol",
          basisText: "本窗价格条件界。",
          fullTokens: bounds(8800000, 20000000),
          remainingTokens: bounds(4000000, null),
        },
        {
          modelId: "unknown-rate",
          basisText: "未收录该模型标准档费率。",
          fullTokens: null,
          remainingTokens: null,
        },
      ],
    },
    credits: { balance: "27233.7413390000" },
    models: [
      {
        modelId: "gpt-6.2-sol",
        label: "GPT-6.2 Sol",
        price: {
          source: "official",
          version: "current-card",
          freshPerM: 3,
          cachedPerM: 0.3,
          outputPerM: 17,
          url: "https://example.com/card",
        },
      },
    ],
    pace: {
      wall60m: { tokensPerHour: 0, unitsPerHour: 0 },
      wall24h: { tokensPerHour: 12000, unitsPerHour: 7 },
    },
  };
}

export function createHistoryMix(overrides = {}, baseNow = DEFAULT_FIXED_NOW) {
  const stamp = (delta = 0) => stampFrom(baseNow, delta);
  return {
    uncachedInputTokens: 20,
    cachedInputTokens: 75,
    outputTokens: 5,
    totalTokens: 100,
    calls: 9,
    from: stamp(-32 * HOUR_MS),
    through: stamp(-27 * HOUR_MS),
    unitsPerMillion: 3.125,
    fullTokens: { value: 712345678, low: 690000000, high: 740000000 },
    remainingTokens: { value: 312345678, low: 290000000, high: null },
    ...overrides,
  };
}

export function createMeteredQuote(overrides = {}) {
  return {
    fullTokens: 1393000000,
    remainingTokens: 612920000,
    remainingPercent: 44,
    apiRefRoundUsd: 1741.25,
    usdPerMillion: 1.25,
    ...overrides,
  };
}

export function createRing(window, remainingPercent = window.remainingPercent) {
  return {
    key: JSON.stringify([window.accountKey, window.resetsAt, remainingPercent]),
    remainingPercent,
    lead: { ...window, planType: window.plan },
    windows: [window],
  };
}

export function rowMarkup(html, modelId) {
  const start = html.indexOf(`data-model-reading="${modelId}"`);
  return start < 0 ? "" : html.slice(start, html.indexOf("</tr>", start));
}

export function disclosureMarkup(html, key) {
  const start = html.indexOf('<details class="balance-reading" data-quote="' + key + '"');
  return start < 0 ? "" : html.slice(start, html.indexOf("</details>", start));
}

export async function settleMicrotasks(rounds = 3) {
  for (let i = 0; i < rounds; i++) {
    await new Promise(resolve => setImmediate(resolve));
  }
}

export class MockElement {
  attributes = new Map();
  selectors = new Map();
  listeners = new Map();
  innerHTML = "";
  textContent = "";
  dataset = {};
  focused = undefined;

  getAttribute(name) {
    return this.attributes.get(name);
  }

  setAttribute(name, value) {
    this.attributes.set(name, String(value));
  }

  removeAttribute(name) {
    this.attributes.delete(name);
  }

  querySelector(selector) {
    return this.selectors.get(selector)?.[0] || null;
  }

  querySelectorAll(selector) {
    return this.selectors.get(selector) || [];
  }

  addEventListener(type, listener) {
    if (!this.listeners.has(type)) this.listeners.set(type, new Set());
    this.listeners.get(type).add(listener);
  }

  removeEventListener(type, listener) {
    this.listeners.get(type)?.delete(listener);
  }

  getBoundingClientRect() {
    return { top: 0, left: 0, right: 0, bottom: 0, width: 0, height: 0 };
  }

  focus(opts) {
    this.focused = opts;
  }
}

export const headline = h => h.node("#model-forecast-panel").innerHTML;
export const comparison = h => h.node("#model-comparison").innerHTML;
export const panel = h => headline(h) + comparison(h);
export const support = h => h.node("#capacity-support").innerHTML;
export const table = h => comparison(h).match(/<table class="oa-cap-table"[\s\S]*?<\/table>/u)?.[0] ?? null;
export const overlay = h => h.node("#overlay-pace").textContent;
export const announcement = h => h.node("#forecast-announcement").textContent;

export function createCapacityHarness(viewOrOptions = "full") {
  const options = typeof viewOrOptions === "string"
    ? { view: viewOrOptions }
    : (viewOrOptions ?? {});
  const {
    view = "full",
    now: initialNow = DEFAULT_FIXED_NOW,
    token: initialToken = "fixture-token",
    extraContext = {},
  } = options;

  const nodes = new Map();
  const node = selector => {
    if (!nodes.has(selector)) nodes.set(selector, new MockElement());
    return nodes.get(selector);
  };

  const document = {
    body: { dataset: { view } },
    querySelector: node,
    querySelectorAll: selector => (nodes.has(selector) ? [nodes.get(selector)] : []),
    activeElement: null,
    hidden: false,
  };

  const windowObj = {
    innerHeight: 720,
    scrollBy: () => {},
    dispatchEvent: () => true,
  };

  const liveQuota = { current: null };
  const pageFigures = { current: null };
  const requested = [];
  const requests = [];
  const timers = new Set();
  let token = initialToken;
  let clock = initialNow;
  let load = () => {
    throw new Error("unexpected fetch");
  };

  class VirtualDate extends Date {
    constructor(...args) {
      super(...(args.length ? args : [clock]));
    }
    static now() {
      return clock;
    }
  }

  const wrapperTail = `
({
  providerState,
  refreshForecast,
  renderForecast,
  openForecast,
  stopOpeningCheck,
  formatClock,
  resetForecastScope: () => resetForecastScope(),
  acceptUsageLedger,
  syncLiveForecast,
  announceForecast,
  useFence: value => { glanceStore = { fence: () => value }; },
  reopen: shelf => { lastReplies = shelf; recallForecast(); openForecast(); },
  warm: () => typeof readCodexForecast === "function"
    ? readCodexForecast()
    : api("/api/v1/analytics/quota-forecast?provider=codex"),
})`;

  const ctx = runInNewContext(providersPrefixSource + "\n" + wrapperTail, {
    ...sharedModules,
    watchBuild: () => () => {},
    liveQuota,
    pageFigures,
    document,
    Date: VirtualDate,
    AbortController,
    AbortSignal,
    Event,
    URLSearchParams,
    window: windowObj,
    matchMedia: () => ({ matches: true }),
    sessionStorage: { getItem: () => token },
    setTimeout: (fn, delay = 0) => {
      const timer = { fn, delay, dueAt: clock + delay };
      timers.add(timer);
      return timer;
    },
    clearTimeout: timer => {
      timers.delete(timer);
    },
    fetch: (route, fetchOptions = {}) => {
      requested.push([route, fetchOptions.cache]);
      requests.push({ route, options: fetchOptions });
      return load(route, fetchOptions);
    },
    ...extraContext,
  });

  return {
    ...ctx,
    node,
    nodes,
    liveQuota,
    pageFigures,
    requested,
    requests,
    timers,
    document,
    window: windowObj,
    now: () => clock,
    stamp: (delta = 0) => stampFrom(clock, delta),
    setToken: value => {
      token = value;
    },
    clock: value => {
      clock = value;
      return clock;
    },
    setFetch: handler => {
      load = handler;
    },
    advanceReset(at) {
      const timer = [...timers].find(t => t.delay === at - clock);
      assert.ok(timer, "No display check scheduled for the earlier reset.");
      clock = at;
      timers.delete(timer);
      timer.fn();
    },
    async runTimers(ms) {
      const target = clock + ms;
      for (;;) {
        const due = [...timers]
          .filter(t => t.dueAt <= target)
          .sort((a, b) => a.dueAt - b.dueAt)[0];
        if (!due) {
          clock = target;
          break;
        }
        timers.delete(due);
        clock = Math.max(clock, due.dueAt);
        due.fn();
        await settleMicrotasks(2);
      }
      await settleMicrotasks(2);
    },
    beginOpening(getPreview) {
      let resolve;
      const respond = data => ({ ok: true, status: 200, json: async () => data });
      load = (route, fetchOptions) => route.endsWith("quota-preview")
        ? Promise.resolve(getPreview(fetchOptions.signal)).then(respond)
        : new Promise(done => {
            resolve = data => done(respond(data));
          });
      ctx.openForecast();
      return data => resolve(data);
    },
    retry() {
      const next = [...timers].find(t => t.delay === 2000);
      if (!next) return false;
      timers.delete(next);
      next.fn();
      return true;
    },
    request(data, refreshOptions) {
      load = () => Promise.resolve({ ok: true, status: 200, json: async () => data });
      return ctx.refreshForecast(refreshOptions);
    },
    defer() {
      let resolve;
      let reject;
      let settled = false;
      const done = (fn, arg) => {
        if (settled) return;
        settled = true;
        fn?.(arg);
      };
      load = (_route, fetchOptions = {}) => new Promise((res, rej) => {
        resolve = res;
        reject = rej;
        const onAbort = () => done(reject, Object.assign(new Error("aborted"), { name: "AbortError" }));
        if (fetchOptions.signal?.aborted) onAbort();
        else fetchOptions.signal?.addEventListener("abort", onAbort, { once: true });
      });
      return {
        finish: data => done(resolve, { ok: true, status: 200, json: async () => data }),
        fail: (status = 500, body = {}) => done(resolve, { ok: false, status, json: async () => body }),
        reject: err => done(reject, err),
      };
    },
    fail(status, body = {}) {
      load = async () => ({ ok: false, status, json: async () => body });
      return ctx.refreshForecast();
    },
    clearTimers() {
      timers.clear();
    },
    dispose() {
      ctx.stopOpeningCheck();
      timers.clear();
    },
  };
}
