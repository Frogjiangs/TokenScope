// What the browser has to fetch before the overview can show its first balances.
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import path from "node:path";
import { test } from "node:test";
import { createContext, runInContext } from "node:vm";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { wirePacket } from "./supplier-store.spec.mjs";

// Older versions lack some of what is read here. Each case then fails by itself.
const { DEFAULT_PRODUCTION_CONFIG, pageBase } = await import("../../src/TokenScope.App/wwwroot/variant-loader.js");
const web = new URL("../../src/TokenScope.App/wwwroot/", import.meta.url);
const read = name => readFile(new URL(name, web), "utf8");
const [html, app, providers, loader, firstReads] = await Promise.all(
  ["index.html", "app.js", "providers.js", "variant-loader.js", "first-reads.js"].map(name => read(name).catch(() => "")));

test("the page head names exactly the modules that the opening overview imports", async () => {
  async function imports(url) {
    const file = url.split("?")[0];
    const code = (await read(file)).replace(/\/\*[\s\S]*?\*\//g, "").replace(/^\s*\/\/.*$/gm, "");
    return [...code.matchAll(/^\s*(?:import|export)\s+(?:[\w*{][^"';]*?\s+from\s+)?["'](\.{1,2}\/[^"']+)["']/gm)].map(([, target]) => {
      const [name, query] = target.split("?");
      return path.posix.join(path.posix.dirname(file), name) + (query ? "?" + query : "");
    });
  }
  // The places that import by name at run time. If one changes, so must the walk below.
  const later = ["variant-loader.js", "deepseek.js"];
  for (const name of later) assert.ok(providers.includes(`import("./${name}")`), name);
  assert.ok(loader.includes('load("./variants/" + variantId + "/index.js")'));
  const shared = ["shared-charts-ui.js", "shared-cards-ui.js", "overview-dashboard.js"];
  for (const name of shared) assert.ok(loader.includes(`load("./${name}")`), name);

  const { hero, usage, quota, flow } = DEFAULT_PRODUCTION_CONFIG.slotVariants;
  const waiting = [...html.matchAll(/<script src="\/([^"]+)" type="module">/g)].map(match => match[1]);
  assert.equal(waiting.length, 2);
  waiting.push(...later, ...shared, ...[hero, usage, quota, flow].map(id => `variants/${id}/index.js`));
  const needed = new Set();
  while (waiting.length) {
    const url = waiting.pop();
    if (needed.has(url)) continue;
    needed.add(url);
    waiting.push(...await imports(url));
  }
  const named = [...html.matchAll(/<link rel="modulepreload" href="\/([^"]+)">/g)].map(match => match[1]);
  assert.equal(new Set(named).size, named.length, "A module is named twice.");
  assert.deepEqual([...named].sort(), [...needed].sort());
});

test("style sheets are looked up where the page's own files live", () => {
  assert.equal(pageBase("http://127.0.0.1:48271/build-0123456789abcdef/variant-loader.js?v=1"), "/build-0123456789abcdef/");
  assert.equal(pageBase("http://127.0.0.1:48271/variant-loader.js"), "/");
  assert.equal(pageBase("file:///D:/wwwroot/variant-loader.js"), "/");
});

// The early script and the page's own request function, in one window with a network that answers on demand.
function opening({ hash = "#token=abc", search = "?view=full", hidden = false, stored = {}, type = "navigate" } = {}) {
  const sent = [];
  let now = Date.parse("2026-12-21T15:00:00Z");
  class Clock extends Date { static now() { return now; } }
  const context = createContext({
    location: { hash, search }, document: { hidden }, sessionStorage: { getItem: key => stored[key] ?? null },
    performance: { getEntriesByType: () => [{ type }] }, URLSearchParams, Intl, AbortController, AbortSignal, Date: Clock,
    setTimeout: () => 1, clearTimeout() {}, requestTimeoutMilliseconds: 30000, readToken: () => "abc", onLegacyUnauthorized() {}, noteBuild() {},
    fetch(path, options) {
      const request = { path, headers: { ...options.headers }, signal: options.signal };
      sent.push(request);
      return new Promise((resolve, reject) => {
        Object.assign(request, { reject, answer: (body, status = 200) => resolve({ ok: status < 300, status, statusText: "", json: async () => body }) });
        const abort = () => reject(new Error("aborted"));
        if (options.signal?.aborted) abort();
        else options.signal?.addEventListener("abort", abort);
      });
    },
  });
  context.window = context;
  runInContext(firstReads, context);
  const early = sent.length;
  const source = providers.slice(providers.indexOf("async function api("), providers.indexOf("function escapeHtml("));
  runInContext(source, context);
  return { sent, early, api: context.api, later(ms) { now += ms; } };
}
const zone = encodeURIComponent(Intl.DateTimeFormat().resolvedOptions().timeZone);
const overview = "/api/v1/overview/bootstrap?tz=" + zone, conversions = "/api/v1/overview/hero-estimates";
const asked = { cache: "no-store", headers: {
  "X-TokenScope-QuickLook": "1", "X-TokenScope-Quota": "1", "X-TokenScope-History-Refs": "1",
} };

test("the overview's first two answers are asked for before the page's scripts, and once", async () => {
  const page = opening();
  assert.deepEqual(page.sent.map(r => r.path), [overview, conversions]);
  const base = { "X-TokenScope-Token": "abc", "Content-Type": "application/json" };
  assert.deepEqual(page.sent[0].headers, { ...base, ...asked.headers });
  assert.deepEqual(page.sent[1].headers, base);
  const balances = page.api(overview, asked), quotes = page.api(conversions, { cache: "no-store" });
  page.sent[1].answer({ quotes: 1 });
  page.sent[0].answer({ balances: 1 });
  assert.deepEqual(await quotes, { quotes: 1 });
  assert.deepEqual(await balances, { balances: 1 });
  assert.equal(page.sent.length, 2, "An answer that was already on its way was asked for again.");
  void page.api(overview, asked);
  void page.api(conversions, { cache: "no-store" });
  assert.equal(page.sent.length, 4, "A later request was given the first answer.");
});

test("the store takes over the one early bootstrap with history references", async t => {
  const page = opening();
  const store = createSupplierStore({ includeQuickLook: true, fetchJson: page.api });
  t.after(() => store.dispose());
  const request = store.request("/api/v1/overview/bootstrap");
  await Promise.resolve();
  assert.equal(page.sent.length, 2, "the store repeated the early request");
  const historyMembers = { anthropic: null, google: [] };
  page.sent[0].answer(wirePacket(overview, { historyMembers }));
  assert.equal((await request).status, "accepted");
  assert.deepEqual(store.header(overview).historyMembers, historyMembers);
});

test("an early answer is used only for the same request, while it is fresh, and never hides a failure", async () => {
  let page = opening();
  void page.api(overview, { cache: "no-store", headers: { "X-TokenScope-After": "boot/1/2" } }).catch(() => {});
  assert.equal(page.sent.length, 3, "Another request took the first answer.");
  assert.equal(page.sent[0].signal.aborted, true);
  page = opening();
  page.later(10000);
  void page.api(overview, asked).catch(() => {});
  assert.equal(page.sent.length, 3, "An old answer was shown as the first reading.");
  page = opening();
  const retried = page.api(overview, asked);
  assert.equal(page.sent.length, 2, "The first request was retried before it failed.");
  page.sent[0].reject(new Error("offline"));
  await new Promise(done => setImmediate(done));
  assert.equal(page.sent.length, 3, "A lost early request was not asked again.");
  page.sent[2].answer({ balances: 2 });
  assert.deepEqual(await retried, { balances: 2 });
  page = opening();
  const refused = page.api(overview, asked);
  page.sent[0].answer({}, 401);
  await assert.rejects(refused, error => error.status === 401);
  assert.equal(page.sent.length, 2);
  page = opening();
  const stopped = new AbortController(), dropped = page.api(overview, { ...asked, signal: stopped.signal });
  stopped.abort();
  assert.equal(page.sent[0].signal.aborted, true, "A dropped request went on.");
  await assert.rejects(dropped);
});

test("a page that does not open on the overview asks for nothing early", () => {
  const session = view => ({ type: "reload", stored: { "tokenscope-view-session-v1": view } });
  for (const [name, options, count] of [
    ["compact window", { search: "?view=compact" }, 0], ["drill-through", { search: "?view=full&supplier=google" }, 0],
    ["no token", { hash: "" }, 0], ["reload on Google", session("google"), 0], ["reload on the overview", session("overview"), 2],
    ["opened behind another window", { hidden: true }, 1], ["reload without the address", { hash: "", stored: { "tokenscope-token": "abc" } }, 2],
  ]) assert.equal(opening(options).early, count, name);
});

test("the hidden OpenAI page is not laid out before a fresh open shows the overview", () => {
  const source = app.slice(app.indexOf("document.body.dataset.view = view;"), app.indexOf("const overlayStrip"));
  const named = ({ view = "full", search = "", type = "navigate" } = {}) => {
    const document = { body: { dataset: {} } };
    runInContext(source, createContext({ document, view, query: new URLSearchParams(search), performance: { getEntriesByType: () => [{ type }] } }));
    return document.body.dataset;
  };
  assert.deepEqual({ ...named() }, { view: "full", provider: "overview" });
  // The small windows show the OpenAI cards, a drill-through names its supplier, and a reload returns to the last one.
  for (const other of [{ view: "compact" }, { view: "overlay" }, { search: "supplier=openai" }, { type: "reload" }])
    assert.equal(named(other).provider, undefined, JSON.stringify(other));
  // A hidden card has no size. The page therefore measures its cards in the moment it is shown, before the scroll
  // position is restored and before the browser draws.
  assert.match(app, /if \(style\.display === "none"\) return;/);
  let measured = 0;
  const listener = app.match(/window\.addEventListener\("tokenscope:codex-shown",.*;/)?.[0] ?? "";
  const window = new EventTarget();
  runInContext(listener, createContext({ window, showKeptPanels() {}, refreshLayoutMasonry: () => measured++ }));
  window.dispatchEvent(new Event("tokenscope:codex-shown"));
  assert.equal(measured, 1, "The cards of the OpenAI page have no places in its first frame.");
  const order = ['$("#dashboard-grid").hidden = renderer !== "codex";', 'new Event("tokenscope:codex-shown")',
    "window.scrollTo({ top: Math.min(desired, maxScrollTop)", 'new Event("tokenscope:codex-selected")'].map(step => providers.indexOf(step));
  assert.ok(order.every((at, i) => at > (order[i - 1] ?? 0)), "The switch to OpenAI happens in another order: " + order);
});
