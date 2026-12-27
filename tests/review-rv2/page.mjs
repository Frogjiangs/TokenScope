// Opens the real page: index.html, providers.js and every module they load, with a stand-in clock, storage and network.
import { readFileSync } from "node:fs";
import { dirname, posix } from "node:path";
import { fileURLToPath } from "node:url";
import { setImmediate as realImmediate } from "node:timers";
import { SourceTextModule } from "node:vm";
import * as dom from "./dom.mjs";

export const option = (name, fallback) => { const hit = process.argv.find(a => a.startsWith(`--${name}=`)); return hit ? hit.slice(name.length + 3) : fallback; };
const here = dirname(fileURLToPath(import.meta.url)).replaceAll("\\", "/");
export const versions = { new: here + "/../../src/TokenScope.App/wwwroot", old: here + "/www-old" };
export const minute = 60000, hour = 60 * minute, day = 24 * hour;
export const start = Date.parse("2026-12-21T17:00:00Z"); // noon in New York

// ------------------------------------------------------------------ clock
const RealDate = Date, real = { setTimeout, clearTimeout };
let clock = start, timerId = 0, timers = new Map(), frames = [];
export const now = () => clock;
export const iso = (delta = 0) => new RealDate(clock + delta).toISOString();
export const at = time => new RealDate(time).toISOString();
class FakeDate extends RealDate {
  constructor(...from) { super(...(from.length ? from : [clock])); }
  static now() { return clock; }
}
export const stats = { timers: 0, frames: 0, fired: 0 };
const fake = {
  setTimeout(work, ms = 0, ...args) { stats.timers++; timers.set(++timerId, { id: timerId, at: clock + Math.max(0, Number(ms) || 0), work, args }); return timerId; },
  clearTimeout(id) { timers.delete(id); },
  setInterval(work, ms = 0, ...args) { const id = ++timerId, again = () => { timers.set(id, { id, at: clock + Math.max(1, ms), work: () => { again(); work(...args); }, args: [] }); }; again(); return id; },
  clearInterval(id) { timers.delete(id); },
};
const formats = new Map(), RealFormat = Intl.DateTimeFormat;
const settled = () => new Promise(done => realImmediate(done));
export const settle = async (rounds = 4) => { for (let i = 0; i < rounds; i++) await settled(); };
export const problems = dom.problems;
async function run(work, where) { try { work(); } catch (error) { problems.push({ where, error }); } await settled(); await settled(); }
export async function pass(ms) {
  const end = clock + ms;
  for (;;) {
    let next = null;
    for (const t of timers.values()) if (t.at <= end && (!next || t.at < next.at || t.at === next.at && t.id < next.id)) next = t;
    if (!next) break;
    timers.delete(next.id);
    clock = Math.max(clock, next.at);
    stats.fired++;
    await run(() => next.work(...next.args), "timer");
  }
  clock = end;
  await settle();
}
export const jump = ms => { clock += ms; };
export const pendingTimers = () => [...timers.values()].map(t => ({ in: t.at - clock, work: String(t.work).slice(0, 80) }));

// ------------------------------------------------------------------ modules
const sources = new Map();
function source(www, path) {
  const key = www + path;
  if (!sources.has(key)) sources.set(key, { code: readFileSync(www + path, "utf8"), cache: null });
  return sources.get(key);
}
function loader(www, change) {
  const modules = new Map();
  const resolve = (specifier, from) => { const [path, query = ""] = specifier.split("?"); return (path.startsWith("/") ? path : posix.join(posix.dirname(from.split("?")[0]), path)) + (query && "?" + query); };
  const get = id => {
    if (!modules.has(id)) {
      const path = id.split("?")[0], file = source(www, path), code = change?.[path] ? change[path](file.code) : file.code;
      const cached = !change?.[path] && file.cache;
      const module = new SourceTextModule(code, { identifier: id, ...(cached ? { cachedData: cached } : {}),
        importModuleDynamically: async specifier => { const one = get(resolve(specifier, id)); await ready(one); return one; } });
      if (!change?.[path] && !file.cache) file.cache = module.createCachedData();
      modules.set(id, module);
    }
    return modules.get(id);
  };
  const ready = async module => {
    if (module.status === "unlinked") await module.link((specifier, from) => get(resolve(specifier, from.identifier)));
    if (module.status === "linked") await module.evaluate();
    else if (module.status === "evaluating") return;
    if (module.status === "errored") throw module.error;
  };
  return { get, ready, resolve };
}

// ------------------------------------------------------------------ page
const names = ["Date", "setTimeout", "clearTimeout", "setInterval", "clearInterval", "document", "window", "self", "location", "history", "sessionStorage", "localStorage", "fetch", "performance", "navigator", "crypto",
  "requestAnimationFrame", "cancelAnimationFrame", "requestIdleCallback", "cancelIdleCallback", "matchMedia", "getComputedStyle", "Event", "CustomEvent", "MutationObserver", "ResizeObserver", "IntersectionObserver", "Option", "Node", "Element", "HTMLElement", "innerWidth", "innerHeight", "Intl"];
const natives = Object.fromEntries(names.map(name => [name, Object.getOwnPropertyDescriptor(globalThis, name)]));
const put = (name, value) => Object.defineProperty(globalThis, name, { configurable: true, writable: true, enumerable: true, value });

export class Page {
  // `service.answer(path, options)` gives the data of a request; the page decides when and how it arrives.
  constructor({ version = "new", www = versions[version], storage = new Map(), change = null, from = start, query = "", keepClock = false, reload = false, tab = null } = {}) {
    Object.assign(this, { version, www, storage, change, waiting: [], asked: [], reload });
    problems.length = 0;
    timers = new Map();
    frames = [];
    if (!keepClock) clock = from;
    Object.assign(stats, { timers: 0, frames: 0, fired: 0 });
    const page = this;
    const document = this.document = new dom.Document(source(www, "/index.html").code);
    const window = this.window = new dom.Target();
    document.defaultView = window;
    const box = map => ({ getItem: key => map.get(key) ?? null, setItem: (key, value) => { map.set(key, String(value)); }, removeItem: key => { map.delete(key); }, clear: () => map.clear(), key: i => [...map.keys()][i] ?? null, get length() { return map.size; } });
    const local = box(storage), session = this.session = box(this.tabStorage = tab ?? new Map([["tokenscope-token", "token"]]));
    const place = new URL("http://127.0.0.1:47631/" + query);
    const later = work => fake.setTimeout(work, 0);
    const { MutationObserver, ResizeObserver, IntersectionObserver } = dom.observers(document, later);
    // A hidden page draws no frames.
    const requestAnimationFrame = work => { stats.frames++; const id = ++timerId; const frame = () => { if (document.hidden) frames.push(frame); else work(clock); }; timers.set(id, { id, at: clock + 16, work: frame, args: [] }); return id; };
    const cachedFormat = function (locale, options) { const key = JSON.stringify([locale, options]); if (!formats.has(key)) formats.set(key, new RealFormat(locale, options)); return formats.get(key); };
    cachedFormat.prototype = RealFormat.prototype;
    cachedFormat.supportedLocalesOf = RealFormat.supportedLocalesOf;
    const intl = Object.create(Intl, { DateTimeFormat: { value: cachedFormat } });
    const values = { Date: FakeDate, ...fake, document, window, self: window, location: place, history: { state: null, replaceState() {}, pushState() {} }, sessionStorage: session, localStorage: local,
      fetch: (path, options = {}) => page.fetch(path, options), performance: { now: () => clock - start, getEntriesByType: () => [{ type: reload ? "reload" : "navigate" }], mark() {}, measure() {} },
      navigator: { clipboard: { writeText: async () => {} }, language: "zh-CN", onLine: true }, crypto: natives.crypto.value ?? natives.crypto.get.call(globalThis),
      requestAnimationFrame, cancelAnimationFrame: id => timers.delete(id), requestIdleCallback: (work, { timeout = 1 } = {}) => { const id = ++timerId; timers.set(id, { id, at: clock + 1, work: () => work({ timeRemaining: () => 10, didTimeout: false }), args: [] }); void timeout; return id; }, cancelIdleCallback: id => timers.delete(id),
      matchMedia: media => Object.assign(new dom.Target(), { matches: false, media }), getComputedStyle: el => ({ fontSize: "12px", getPropertyValue: () => "", display: el?.hidden ? "none" : "block" }),
      Event: dom.Event, CustomEvent: dom.CustomEvent, MutationObserver, ResizeObserver, IntersectionObserver, Option: function (text = "", value) { const el = document.createElement("option"); el.textContent = text; if (value !== undefined) el.setAttribute("value", value); return el; },
      Node: dom.Node, Element: dom.Element, HTMLElement: dom.Element, innerWidth: 1280, innerHeight: 900, Intl: intl };
    for (const [name, value] of Object.entries(values)) put(name, value);
    Object.assign(window, { ...values, scrollX: 0, scrollY: 0, scrollTo() {}, scrollBy() {}, AbortController, AbortSignal, URL, URLSearchParams, getSelection: () => ({ toString: () => "", isCollapsed: true }), devicePixelRatio: 1 });
    this.loader = loader(www, change);
    this.modules = {};
  }
  async open() {
    const { document } = this;
    // app.js names the view before the other modules run.
    document.body.dataset.view = "full";
    document.body.dataset.provider = "overview";
    document.getElementById("app-shell").hidden = false;
    const providers = this.loader.get("/providers.js?v=ds1");
    this.providers = providers;
    await this.loader.ready(providers);
    await settle(8);
  }
  $(selector) { return this.document.querySelector(selector); }
  // ---- network
  fetch(path, { signal, method = "GET", body } = {}) {
    const url = new URL(path, "http://127.0.0.1:47631"), one = { path: url.pathname + url.search, route: url.pathname, params: url.searchParams, method, body, at: clock, done: false };
    this.asked.push(one);
    this.onask?.(one);
    return new Promise((resolve, reject) => {
      const end = work => value => { if (one.done) return; one.done = true; const i = this.waiting.indexOf(one); if (i >= 0) this.waiting.splice(i, 1); work(value); };
      one.respond = end(({ status = 200, data, text } = {}) => resolve({ ok: status >= 200 && status < 300, status, statusText: status === 200 ? "OK" : "Error", headers: { get: () => null },
        json: async () => text === undefined ? structuredClone(data) : JSON.parse(text), text: async () => text ?? JSON.stringify(data) }));
      one.fail = end(reject);
      this.waiting.push(one);
      const abort = () => { one.aborted = true; one.fail(Object.assign(new Error("This operation was aborted"), { name: "AbortError" })); };
      if (signal?.aborted) abort(); else signal?.addEventListener("abort", abort, { once: true });
    });
  }
  // ---- what a person does
  async click(target) { const el = typeof target === "string" ? this.$(target) : target; if (!el) throw new Error("no " + target); el.click(); await settle(); }
  tab(id) { return this.click(`#provider-switch [data-provider="${id}"]`); }
  async pick(selector, value) { const el = this.$(selector); el.value = value; el.dispatchEvent(new dom.Event("input", { bubbles: true })); el.dispatchEvent(new dom.Event("change", { bubbles: true })); await settle(); }
  async hide() { this.document._page.hidden = true; this.document.dispatchEvent(new dom.Event("visibilitychange", { bubbles: true })); await settle(); }
  async show() { this.document._page.hidden = false; for (const frame of frames.splice(0)) timers.set(++timerId, { id: timerId, at: clock + 16, work: frame, args: [] }); this.document.dispatchEvent(new dom.Event("visibilitychange", { bubbles: true })); this.window.dispatchEvent(new dom.Event("focus")); await settle(); }
  async close() { this.window.dispatchEvent(new dom.Event("beforeunload")); await settle(); timers = new Map(); }
  text(selector) { const el = typeof selector === "string" ? this.$(selector) : selector; return el ? words(el) : null; }
}
// The words of an element as they are read: parts that are not shown are left out.
export function words(el, { hidden = false } = {}) {
  let text = "";
  (function read(node) {
    if (node.nodeType === 3) { text += node.data; return; }
    if (node.nodeType !== 1 || !hidden && node.hidden || ["script", "style", "template", "defs"].includes(node.localName) || !hidden && node.classList.contains("sr-only")) return;
    if (!hidden && node.localName === "details" && !node.open) { for (const child of node.children) if (child.localName === "summary") read(child); return; }
    text += " ";
    for (const child of node.childNodes) read(child);
    text += " ";
  })(el);
  return text.replace(/\s+/g, " ").trim();
}
export function restore() { for (const [name, how] of Object.entries(natives)) if (how) Object.defineProperty(globalThis, name, how); else delete globalThis[name]; }
void real;
