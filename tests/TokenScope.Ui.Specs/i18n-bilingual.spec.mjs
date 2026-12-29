import assert from "node:assert/strict";
import { readdir, readFile } from "node:fs/promises";
import { test } from "node:test";
import { createContext, runInContext } from "node:vm";
import { formatTokens } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";

const webRoot = new URL("../../src/TokenScope.App/wwwroot/", import.meta.url);
const [i18nSource, translateSource, dictCore, dictProviders, dictDev, sentences, i18nCss, indexHtml] = await Promise.all([
  readFile(new URL("i18n.js", webRoot), "utf8"),
  readFile(new URL("i18n-translate.js", webRoot), "utf8"),
  ...["core", "providers", "dev", "sentences"].map(name => readFile(new URL(`i18n-dict-${name}.js`, webRoot), "utf8")),
  readFile(new URL("i18n.css", webRoot), "utf8"),
  readFile(new URL("index.html", webRoot), "utf8"),
]);

// Minimal faithful DOM + MutationObserver harness for pure Node testing.
function createMockEnv({
  search = "",
  storedLang = null,
  dicts = null,
  title = "TokenScope · 本机模型用量",
  dictionaries = false,
  english = true, // the English files are there; without them a page has to ask for them
  defaultLang = null,
  languages = ["en-US"],
} = {}) {
  const storage = new Map();
  if (storedLang !== null) storage.set("tokenscope.lang", storedLang);

  const observers = [];
  let totalObserverInvocations = 0;

  function emitMutation(record) {
    for (const obs of observers) {
      if (!obs.active) continue;
      if (record.type === "attributes" && obs.options?.attributeFilter) {
        if (!obs.options.attributeFilter.includes(record.attributeName)) continue;
      }
      obs.queue.push(record);
      if (!obs.scheduled) {
        obs.scheduled = true;
        // Deliver synchronously when requested (tests re-entrancy guard) or via microtask.
        const deliver = () => {
          obs.scheduled = false;
          if (!obs.active || obs.queue.length === 0) return;
          const batch = obs.queue.splice(0, obs.queue.length);
          totalObserverInvocations++;
          obs.callback(batch, obs);
        };
        if (obs.syncDelivery) deliver();
        else queueMicrotask(deliver);
      }
    }
  }

  class MockClassList {
    constructor(el) {
      this._el = el;
      this._set = new Set();
    }
    add(...names) {
      for (const n of names) if (n) this._set.add(n);
    }
    remove(...names) {
      for (const n of names) this._set.delete(n);
    }
    toggle(name, force) {
      if (force === undefined) {
        if (this._set.has(name)) { this._set.delete(name); return false; }
        this._set.add(name); return true;
      }
      if (force) { this._set.add(name); return true; }
      this._set.delete(name); return false;
    }
    contains(name) {
      return this._set.has(name);
    }
    setFromString(str) {
      this._set = new Set(String(str || "").split(/\s+/).filter(Boolean));
    }
  }

  class MockNode {
    constructor(nodeType, ownerDocument) {
      this.nodeType = nodeType;
      this.ownerDocument = ownerDocument;
      this.parentNode = null;
      this.childNodes = [];
    }
    get firstChild() { return this.childNodes[0] ?? null; }
    get lastChild() { return this.childNodes.at(-1) ?? null; }
    get previousSibling() { return this.parentNode?.childNodes[this.parentNode.childNodes.indexOf(this) - 1] ?? null; }
    get isConnected() {
      let cur = this;
      while (cur) {
        if (cur === this.ownerDocument?.documentElement) return true;
        cur = cur.parentNode;
      }
      return false;
    }
    appendChild(child) {
      if (child.parentNode) child.parentNode.removeChild(child);
      child.parentNode = this;
      this.childNodes.push(child);
      emitMutation({ type: "childList", target: this, addedNodes: [child], removedNodes: [] });
      return child;
    }
    insertBefore(child, ref) {
      if (!ref) return this.appendChild(child);
      if (child.parentNode) child.parentNode.removeChild(child);
      const idx = this.childNodes.indexOf(ref);
      child.parentNode = this;
      if (idx >= 0) this.childNodes.splice(idx, 0, child);
      else this.childNodes.push(child);
      emitMutation({ type: "childList", target: this, addedNodes: [child], removedNodes: [] });
      return child;
    }
    removeChild(child) {
      const idx = this.childNodes.indexOf(child);
      if (idx >= 0) {
        this.childNodes.splice(idx, 1);
        child.parentNode = null;
        emitMutation({ type: "childList", target: this, addedNodes: [], removedNodes: [child] });
      }
      return child;
    }
  }

  class MockText extends MockNode {
    constructor(value, ownerDocument) {
      super(3, ownerDocument);
      this._value = String(value);
    }
    get nodeValue() { return this._value; }
    set nodeValue(next) {
      const val = String(next);
      if (val === this._value) return;
      this._value = val;
      emitMutation({ type: "characterData", target: this });
    }
  }

  class MockElement extends MockNode {
    constructor(tagName, ownerDocument) {
      super(1, ownerDocument);
      this.tagName = tagName;
      this.nodeName = tagName;
      this.attrs = new Map();
      this.dataset = {};
      this.classList = new MockClassList(this);
      this.style = {
        _props: new Map(),
        display: "",
        visibility: "",
        setProperty(k, v) { this._props.set(k, v); },
        removeProperty(k) { this._props.delete(k); },
      };
      this.listeners = new Map();
      this._hidden = false;
      this._rect = { width: 100, height: 24 };
    }
    get id() { return this.attrs.get("id") || ""; }
    set id(v) { this.setAttribute("id", v); }
    get className() { return [...this.classList._set].join(" "); }
    set className(v) { this.classList.setFromString(v); }
    get hidden() { return this._hidden; }
    set hidden(v) {
      this._hidden = Boolean(v);
      if (this._hidden) this.attrs.set("hidden", "");
      else this.attrs.delete("hidden");
      emitMutation({ type: "attributes", target: this, attributeName: "hidden" });
    }
    get lang() { return this.attrs.get("lang") || ""; }
    set lang(v) { this.setAttribute("lang", v); }
    get textContent() {
      let out = "";
      for (const c of this.childNodes) {
        out += c.nodeType === 3 ? c.nodeValue : c.textContent;
      }
      return out;
    }
    set textContent(v) {
      const removed = this.childNodes.splice(0);
      for (const r of removed) r.parentNode = null;
      const text = new MockText(String(v), this.ownerDocument);
      text.parentNode = this;
      this.childNodes.push(text);
      emitMutation({ type: "childList", target: this, addedNodes: [text], removedNodes: removed });
    }
    setAttribute(name, value) {
      const val = String(value);
      this.attrs.set(name, val);
      if (name === "hidden") this._hidden = true;
      if (name.startsWith("data-")) {
        const camel = name.slice(5).replace(/-([a-z])/g, (_, c) => c.toUpperCase());
        this.dataset[camel] = val;
      }
      emitMutation({ type: "attributes", target: this, attributeName: name });
    }
    getAttribute(name) {
      return this.attrs.has(name) ? this.attrs.get(name) : null;
    }
    hasAttribute(name) {
      return this.attrs.has(name);
    }
    addEventListener(type, fn) {
      if (!this.listeners.has(type)) this.listeners.set(type, []);
      this.listeners.get(type).push(fn);
    }
    click() {
      for (const fn of this.listeners.get("click") || []) fn({ target: this });
    }
    getBoundingClientRect() {
      return this._hidden || this.style.display === "none" ? { width: 0, height: 0 } : this._rect;
    }
    querySelector(selector) {
      return this._queryAll(selector)[0] || null;
    }
    _matches(selector) {
      if (selector.startsWith("#")) return this.id === selector.slice(1);
      if (selector.startsWith(".")) return this.classList.contains(selector.slice(1));
      const attrEq = selector.match(/^\[([^=\]]+)="([^"]+)"\]$/);
      if (attrEq) return this.getAttribute(attrEq[1]) === attrEq[2];
      const attrHas = selector.match(/^\[([^\]]+)\]$/);
      if (attrHas) return this.hasAttribute(attrHas[1]);
      return this.tagName.toUpperCase() === selector.toUpperCase();
    }
    _queryAll(selector) {
      const res = [];
      const walk = node => {
        for (const c of node.childNodes) {
          if (c.nodeType === 1) {
            if (c._matches(selector)) res.push(c);
            walk(c);
          }
        }
      };
      walk(this);
      return res;
    }
  }

  const doc = {
    readyState: "complete",
    _title: title,
    get title() { return this._title; },
    set title(v) {
      this._title = String(v);
      this.titleEl.textContent = this._title;
    },
    createElement(tag) { return new MockElement(tag.toUpperCase(), doc); },
    createTextNode(text) { return new MockText(text, doc); },
    getElementById(id) { return this.documentElement.querySelector("#" + id); },
    querySelector(sel) { return this.documentElement.querySelector(sel); },
    addEventListener() {},
  };

  doc.documentElement = new MockElement("HTML", doc);
  doc.documentElement.lang = "zh-CN";
  if (defaultLang) doc.documentElement.setAttribute("data-default-lang", defaultLang);
  doc.head = new MockElement("HEAD", doc);
  doc.titleEl = new MockElement("TITLE", doc);
  doc.titleEl.appendChild(new MockText(title, doc));
  doc.head.appendChild(doc.titleEl);
  doc.body = new MockElement("BODY", doc);
  doc.documentElement.appendChild(doc.head);
  doc.documentElement.appendChild(doc.body);

  // Build representative TokenScope shell: topbar, provider tabs, SVG chart, select/options, code/pre
  const appShell = doc.createElement("div");
  appShell.id = "app-shell";
  const topbar = doc.createElement("header");
  topbar.className = "topbar";
  const actions = doc.createElement("div");
  actions.className = "topbar-actions";
  const themeBtn = doc.createElement("button");
  themeBtn.id = "theme-toggle";
  themeBtn.setAttribute("title", "切换主题");
  themeBtn.setAttribute("aria-label", "切换主题");
  themeBtn.textContent = "◐";
  actions.appendChild(themeBtn);
  topbar.appendChild(actions);
  appShell.appendChild(topbar);

  const main = doc.createElement("main");
  const heading = doc.createElement("h2");
  heading.id = "sample-heading";
  heading.textContent = "主力模型";
  heading.setAttribute("data-label", "额度历史");
  heading.setAttribute("data-tooltip", "近 7 天 · 余 82.5%");

  const searchInput = doc.createElement("input");
  searchInput.id = "sample-input";
  searchInput.setAttribute("placeholder", "任务名称");
  searchInput.setAttribute("title", "筛选");

  const select = doc.createElement("select");
  select.id = "sample-select";
  const opt1 = doc.createElement("option");
  opt1.textContent = "主窗口";
  const opt2 = doc.createElement("option");
  opt2.textContent = "最近 7 天";
  select.appendChild(opt1);
  select.appendChild(opt2);

  const svg = new MockElement("svg", doc);
  const svgTitle = new MockElement("title", doc);
  svgTitle.textContent = "额度消耗与重置历史";
  const svgText = new MockElement("text", doc);
  svgText.textContent = "1.25 亿";
  const svgTspan = new MockElement("tspan", doc);
  svgTspan.textContent = "2.34 万";
  svg.appendChild(svgTitle);
  svg.appendChild(svgText);
  svg.appendChild(svgTspan);

  const codeEl = doc.createElement("code");
  codeEl.id = "sample-code";
  codeEl.textContent = "C:/用户/配置/config.toml";

  const hiddenSection = doc.createElement("section");
  hiddenSection.id = "hidden-section";
  hiddenSection.hidden = true;
  const hiddenP = doc.createElement("p");
  hiddenP.textContent = "未翻译的隐藏段落测试";
  hiddenSection.appendChild(hiddenP);

  main.appendChild(heading);
  main.appendChild(searchInput);
  main.appendChild(select);
  main.appendChild(svg);
  main.appendChild(codeEl);
  main.appendChild(hiddenSection);
  appShell.appendChild(main);
  doc.body.appendChild(appShell);

  const dispatchedEvents = [];
  const winListeners = new Map();
  let replacedUrl = null;

  class MockMutationObserver {
    constructor(callback) {
      this.callback = callback;
      this.active = false;
      this.queue = [];
      this.scheduled = false;
      this.syncDelivery = false;
      this.options = null;
      observers.push(this);
    }
    observe(_target, options) {
      this.active = true;
      this.options = options;
    }
    disconnect() {
      this.active = false;
    }
    takeRecords() {
      return this.queue.splice(0, this.queue.length);
    }
  }

  class MockCustomEvent {
    constructor(type, init = {}) {
      this.type = type;
      this.detail = init.detail;
    }
  }

  const sandbox = {
    document: doc,
    console,
    navigator: { language: languages[0], languages },
    location: { pathname: "/", search, hash: "" },
    history: {
      state: null,
      replaceState(_s, _t, url) {
        replacedUrl = url;
        const parsed = new URL(url, "http://127.0.0.1");
        sandbox.location.search = parsed.search;
      },
    },
    localStorage: {
      getItem: k => (storage.has(k) ? storage.get(k) : null),
      setItem: (k, v) => storage.set(k, String(v)),
      removeItem: k => storage.delete(k),
    },
    URLSearchParams,
    MutationObserver: MockMutationObserver,
    CustomEvent: MockCustomEvent,
    queueMicrotask,
    Promise,
    getComputedStyle: el => ({
      display: el.style.display || (el.hidden ? "none" : "block"),
      visibility: el.style.visibility || "visible",
      opacity: "1",
    }),
    addEventListener(type, fn) {
      if (!winListeners.has(type)) winListeners.set(type, []);
      winListeners.get(type).push(fn);
    },
    dispatchEvent(event) {
      dispatchedEvents.push(event);
      for (const fn of winListeners.get(event.type) || []) fn(event);
      return true;
    },
  };
  sandbox.window = sandbox;
  sandbox.globalThis = sandbox;
  doc.defaultView = sandbox;

  if (dicts) {
    sandbox.__TS_I18N_DICTS = dicts;
  }

  const context = createContext(sandbox);
  if (dictionaries) for (const file of [dictCore, dictProviders, dictDev, sentences]) runInContext(file, context);
  if (english) runInContext(translateSource, context);
  runInContext(i18nSource, context);

  return {
    window: sandbox,
    document: doc,
    i18n: sandbox.__tsI18n,
    storage,
    observers,
    dispatchedEvents,
    getReplacedUrl: () => replacedUrl,
    getObserverInvocations: () => totalObserverInvocations,
    elements: {
      topbar,
      actions,
      themeBtn,
      heading,
      searchInput,
      opt1,
      opt2,
      svgTitle,
      svgText,
      svgTspan,
      codeEl,
      hiddenP,
    },
  };
}

test("language selection priority: ?lang > localStorage > default zh, with html attributes synced", () => {
  const def = createMockEnv();
  assert.equal(def.i18n.getLang(), "zh");
  assert.equal(def.document.documentElement.lang, "zh-CN");
  assert.equal(def.document.documentElement.dataset.lang, "zh");
  // Default zh never mutates original Chinese text
  assert.equal(def.elements.heading.textContent, "主力模型");

  const stored = createMockEnv({ storedLang: "en" });
  assert.equal(stored.i18n.getLang(), "en");
  assert.equal(stored.document.documentElement.lang, "en");
  assert.equal(stored.document.documentElement.dataset.lang, "en");
  assert.equal(stored.elements.heading.textContent, "Primary Models");

  // ?lang=en overrides stored zh without overwriting storage on initial load
  const queryEn = createMockEnv({ search: "?lang=en", storedLang: "zh" });
  assert.equal(queryEn.i18n.getLang(), "en");
  assert.equal(queryEn.storage.get("tokenscope.lang"), "zh");

  // ?lang=zh overrides stored en
  const queryZh = createMockEnv({ search: "?lang=zh", storedLang: "en" });
  assert.equal(queryZh.i18n.getLang(), "zh");
  assert.equal(queryZh.elements.heading.textContent, "主力模型");
});

test("shard dictionary contract: core/providers/dev exact & patterns merge and override fallbacks", () => {
  const env = createMockEnv({
    dicts: {
      core: {
        exact: { "主力模型": "Hero Models (Core)" },
        patterns: [[/^核心配额 (\d+)%$/, "Core Quota $1%"]],
      },
      providers: {
        exact: { "线路用量": "Channel Usage (Providers)" },
        patterns: [[/^供应商：(.+)$/, (_, name) => `Vendor: ${name}`]],
      },
      dev: {
        exact: { "官方实时遥测": "Live OTel Stream (Dev)" },
        patterns: [[/^调试批次 #(\d+)$/, "Debug Batch #$1"]],
      },
    },
  });

  assert.equal(env.i18n.translateText("主力模型"), "Hero Models (Core)");
  assert.equal(env.i18n.translateText("线路用量"), "Channel Usage (Providers)");
  assert.equal(env.i18n.translateText("官方实时遥测"), "Live OTel Stream (Dev)");
  assert.equal(env.i18n.translateText("核心配额 88%"), "Core Quota 88%");
  assert.equal(env.i18n.translateText("供应商：Anthropic"), "Vendor: Anthropic");
  assert.equal(env.i18n.translateText("调试批次 #42"), "Debug Batch #42");
  // Preserves leading & trailing whitespace
  assert.equal(env.i18n.translateText("  主力模型 \n"), "  Hero Models (Core) \n");

  // Late-registered shard is picked up dynamically
  env.window.__TS_I18N_DICTS.extra = { exact: { "动态词条": "Dynamic Entry" } };
  assert.equal(env.i18n.translateText("动态词条"), "Dynamic Entry");
});

test("built-in unit conversions, countdown/time templates, quota prefixes, dates and compound splitting", () => {
  const { i18n } = createMockEnv({ dictionaries: true });

  // Compact Chinese number units
  assert.equal(i18n.translateText("1.25 亿"), "125M");
  assert.equal(i18n.translateText("0.5 亿"), "50M");
  assert.equal(i18n.translateText("12.5 亿"), "1.25B");
  assert.equal(i18n.translateText("2.34 万"), "23.4K");
  assert.equal(i18n.translateText("25 万"), "250K");
  assert.equal(i18n.translateText("1,234.5 万"), "12.35M");
  assert.equal(i18n.translateText("最多 25 万行"), "up to 250K rows");

  // Time & countdown
  assert.equal(i18n.translateText("2 天 5 小时"), "2d 5h");
  assert.equal(i18n.translateText("3 小时 15 分钟"), "3h 15m");
  assert.equal(i18n.translateText("3 小时 15 分"), "3h 15m");
  assert.equal(i18n.translateText("5 分钟前"), "5m ago");
  assert.equal(i18n.translateText("2 小时前"), "2h ago");
  assert.equal(i18n.translateText("10 秒前"), "10s ago");
  assert.equal(i18n.translateText("刚刚"), "Just now");
  assert.equal(i18n.translateText("12月25日"), "Dec 25");
  assert.equal(i18n.translateText("2026年1月5日"), "Jan 5, 2026");
  assert.equal(i18n.translateText("周一"), "Mon");
  assert.equal(i18n.translateText("周日"), "Sun");
  assert.equal(i18n.translateText("周天"), "Sun");

  // Quota & status prefixes
  assert.equal(i18n.translateText("余 82.5%"), "82.5% left");
  assert.equal(i18n.translateText("余 <0.1%"), "<0.1% left");
  assert.equal(i18n.translateText("已用 21%"), "21% used");
  assert.equal(i18n.translateText("上次 97.3%"), "Last 97.3%");
  assert.equal(i18n.translateText("近 7 天"), "Last 7d");
  assert.equal(i18n.translateText("近 48 小时"), "Last 48h");
  assert.equal(i18n.translateText("5 小时"), "5h");
  assert.equal(i18n.translateText("7 天"), "7d");
  assert.equal(i18n.translateText("重置于 14:30"), "Resets 14:30");
  assert.equal(i18n.translateText("3 小时 15 分钟后重置"), "Resets in 3h 15m");

  // Compound separator recursive decomposition
  assert.equal(i18n.translateText("总览 · 近 7 天 · 余 82.5%"), "Overview · Last 7d · 82.5% left");
  assert.equal(i18n.translateText("主力模型｜额度历史 | 模型明细"), "Main Models | Quota History | Model Details");
  assert.equal(i18n.translateText("模型：GPT-5.4；状态：正常"), "Model: GPT-5.4; Status: Normal");
  assert.equal(i18n.translateText("模型用量（近 30 天）"), "Model Usage (Last 30d)");
  assert.equal(i18n.translateText("12月25日（周五）"), "Dec 25 (Fri)");
  assert.equal(i18n.translateText("1 分钟/点 · 等待读取"), "1m per point · Waiting to load");

  // Pure ASCII passes through untouched
  assert.equal(i18n.translateText("GPT-5.4 · 125.0M tok/s"), "GPT-5.4 · 125.0M tok/s");
});

test("lossless bilingual round-trip across HTML, SVG, <option>, attributes, title and skipped nodes", () => {
  const env = createMockEnv();
  const { i18n, document, elements, dispatchedEvents, storage } = env;

  // Verify initial Chinese state
  assert.equal(document.title, "TokenScope · 本机模型用量");
  assert.equal(elements.heading.textContent, "主力模型");
  assert.equal(elements.svgTitle.textContent, "额度消耗与重置历史");
  assert.equal(elements.svgText.textContent, "1.25 亿");
  assert.equal(elements.svgTspan.textContent, "2.34 万");
  assert.equal(elements.opt1.textContent, "主窗口");
  assert.equal(elements.opt2.textContent, "最近 7 天");
  assert.equal(elements.heading.getAttribute("data-label"), "额度历史");
  assert.equal(elements.heading.getAttribute("data-tooltip"), "近 7 天 · 余 82.5%");
  assert.equal(elements.searchInput.getAttribute("placeholder"), "任务名称");
  assert.equal(elements.themeBtn.getAttribute("title"), "切换主题");

  // Switch to English
  i18n.toggle();
  assert.equal(i18n.getLang(), "en");
  assert.equal(storage.get("tokenscope.lang"), "en");
  assert.equal(dispatchedEvents.length, 1);
  assert.equal(dispatchedEvents[0].type, "tokenscope:langchange");
  assert.equal(dispatchedEvents[0].detail.lang, "en");

  assert.equal(document.title, "TokenScope · Local Model Usage");
  assert.equal(elements.heading.textContent, "Primary Models");
  assert.equal(elements.svgTitle.textContent, "Quota & Resets");
  assert.equal(elements.svgText.textContent, "125M");
  assert.equal(elements.svgTspan.textContent, "23.4K");
  assert.equal(elements.opt1.textContent, "Main Window");
  assert.equal(elements.opt2.textContent, "Last 7d");
  assert.equal(elements.heading.getAttribute("data-label"), "Quota History");
  assert.equal(elements.heading.getAttribute("data-tooltip"), "Last 7d · 82.5% left");
  assert.equal(elements.searchInput.getAttribute("placeholder"), "Task Name");
  assert.equal(elements.themeBtn.getAttribute("title"), "Toggle theme");
  // <code> is intentionally skipped
  assert.equal(elements.codeEl.textContent, "C:/用户/配置/config.toml");

  // Visible untranslated CJK audit reports zero residue (toggle button & hidden section excluded)
  assert.deepEqual([...i18n.findUntranslatedCjk()], []);

  // Switch back to Chinese -> 100% lossless restoration
  i18n.toggle();
  assert.equal(i18n.getLang(), "zh");
  assert.equal(storage.get("tokenscope.lang"), "zh");
  assert.equal(dispatchedEvents.length, 2);
  assert.equal(dispatchedEvents[1].detail.lang, "zh");

  assert.equal(document.title, "TokenScope · 本机模型用量");
  assert.equal(elements.heading.textContent, "主力模型");
  assert.equal(elements.svgTitle.textContent, "额度消耗与重置历史");
  assert.equal(elements.svgText.textContent, "1.25 亿");
  assert.equal(elements.svgTspan.textContent, "2.34 万");
  assert.equal(elements.opt1.textContent, "主窗口");
  assert.equal(elements.opt2.textContent, "最近 7 天");
  assert.equal(elements.heading.getAttribute("data-label"), "额度历史");
  assert.equal(elements.heading.getAttribute("data-tooltip"), "近 7 天 · 余 82.5%");
  assert.equal(elements.searchInput.getAttribute("placeholder"), "任务名称");
  assert.equal(elements.themeBtn.getAttribute("title"), "切换主题");
});

test("in-place dynamic update during English mode tracks fresh original for lossless restore", async () => {
  const env = createMockEnv({ storedLang: "en" });
  const { i18n, elements } = env;

  assert.equal(elements.heading.textContent, "Primary Models");

  // App mutates the existing Text node in place to a new Chinese string
  elements.heading.childNodes[0].nodeValue = "余额预测";
  await Promise.resolve();
  await Promise.resolve();

  assert.equal(elements.heading.textContent, "Runway Forecast");

  // Switching back to zh restores the NEW Chinese string, not stale "主力模型"
  i18n.setLang("zh");
  assert.equal(elements.heading.textContent, "余额预测");
});

test("OpenAI off-ledger note stays Chinese without an observer and translates in both directions", async () => {
  const env = createMockEnv({ dictionaries: true, storedLang: "zh" });
  const text = "这段时间的额度消耗高于本机记录，差额可能来自网页版 ChatGPT 或其他设备。";
  const note = env.document.createElement("p");
  note.textContent = text;
  env.document.body.appendChild(note);
  await Promise.resolve();
  assert.equal(note.textContent, text);
  assert.equal(env.getObserverInvocations(), 0);
  env.i18n.setLang("en");
  assert.equal(note.textContent, "Quota usage was higher than local records show. The difference may come from ChatGPT on the web or another device.");
  assert.doesNotMatch(note.textContent, /\p{Script=Han}/u);
  env.i18n.setLang("zh");
  assert.equal(note.textContent, text);
});

test("MutationObserver re-entrancy guard prevents infinite loops even under synchronous delivery", async () => {
  const env = createMockEnv({ storedLang: "zh" });
  // Force synchronous MutationObserver delivery to stress-test loop resistance
  for (const obs of env.observers) obs.syncDelivery = true;

  env.i18n.setLang("en");
  assert.equal(env.elements.heading.textContent, "Primary Models");
  const callsAfterSetLang = env.getObserverInvocations();
  assert.equal(callsAfterSetLang, 0, "observer records produced during apply() must be suppressed/discarded");

  // Dynamic append in English mode should translate once without looping
  const dyn = env.document.createElement("span");
  dyn.textContent = "余 64.0% · 2 小时前";
  env.document.body.appendChild(dyn);
  await Promise.resolve();
  await Promise.resolve();

  assert.equal(dyn.textContent, "64.0% left · 2h ago");
  assert.ok(env.getObserverInvocations() <= 3, "must not enter a mutation feedback loop");
});

test("the button stands first in the heading, and not where the heading is not shown to anybody", () => {
  const env = createMockEnv();
  const btn = env.document.querySelector("[data-i18n-toggle]");
  assert.equal(btn.parentNode, env.elements.actions);
  assert.deepEqual(env.elements.actions.childNodes.slice(0, 2), [btn, env.elements.themeBtn]);
  assert.ok(btn.getAttribute("aria-label") && btn.getAttribute("title"));
  btn.click();
  assert.equal(env.i18n.getLang(), "en");
  btn.click();
  assert.equal(env.i18n.getLang(), "zh");
});

test("Chinese stays as it is: nothing is loaded, nothing watches the page, no text is written", async () => {
  const env = createMockEnv({ english: false });
  const texts = () => {
    const out = [];
    const walk = node => {
      if (node.hasAttribute?.("data-i18n-toggle")) return;
      if (node.nodeType === 3) out.push(node.nodeValue);
      else for (const name of ["title", "aria-label", "placeholder", "data-label", "data-tooltip"]) out.push(node.getAttribute(name));
      node.childNodes.forEach(walk);
    };
    walk(env.document.documentElement);
    return out;
  };
  const before = texts();
  assert.equal(env.i18n.getLang(), "zh");
  assert.ok(before.includes("主力模型") && before.includes("切换主题") && before.includes("1.25 亿"));
  assert.equal(env.observers.length, 0, "no observer in Chinese");
  assert.equal(env.document.querySelector("script"), null, "no dictionary is asked for in Chinese");

  // What the program writes, and what it asks about what it wrote, passes through.
  env.elements.heading.childNodes[0].nodeValue = "05:19 的 6.6% − 此后用的 1.81 亿";
  await Promise.resolve();
  await Promise.resolve();
  assert.equal(env.elements.heading.textContent, "05:19 的 6.6% − 此后用的 1.81 亿");
  assert.equal(env.i18n.sourceText(env.elements.heading), "05:19 的 6.6% − 此后用的 1.81 亿");
  assert.equal(env.i18n.sameMarkup(env.elements.heading, "x"), false);
  env.i18n.setLang("zh");
  env.i18n.apply();
  env.elements.heading.childNodes[0].nodeValue = "主力模型";
  assert.deepEqual(texts(), before);
  assert.equal(env.observers.length, 0);
});

test("a click on EN asks for the English files in their order", () => {
  const env = createMockEnv({ english: false });
  env.document.querySelector("[data-i18n-toggle]").click();
  const asked = env.document.head.childNodes.filter(node => node.tagName === "SCRIPT").map(node => node.src);
  assert.deepEqual(asked, ["/i18n-dict-core.js", "/i18n-dict-providers.js", "/i18n-dict-dev.js",
    "/i18n-dict-sentences.js", "/i18n-translate.js"]);
  assert.equal(env.elements.heading.textContent, "主力模型", "Chinese until they are there");
});

test("a new installation follows the browser; every other one is Chinese until somebody chooses", () => {
  const lang = options => createMockEnv(options).i18n.getLang();
  assert.equal(lang({ languages: ["en-US"] }), "zh", "TokenScope was used here before");
  assert.equal(lang({ defaultLang: "auto", languages: ["en-US", "zh-CN"] }), "en");
  assert.equal(lang({ defaultLang: "auto", languages: ["zh-TW"] }), "zh");
  assert.equal(lang({ defaultLang: "auto", languages: ["de-DE"] }), "en");
  assert.equal(lang({ defaultLang: "en", languages: ["zh-CN"] }), "en", "chosen in the tray");
  assert.equal(lang({ defaultLang: "auto", languages: ["en-US"], storedLang: "zh" }), "zh");
});

test("a sentence is translated as a whole or not at all", () => {
  const t = createMockEnv({ dictionaries: true }).i18n.translateText;
  for (const [zh, en] of [
    ["05:19 的 6.6% − 此后用的 1.81 亿", "6.6% at 05:19 − 181M used since"],
    ["05:19 的 6.6%\n− 此后用的 1.81 亿", "6.6% at 05:19\n− 181M used since"],
    ["上次估算\n12:57 按 27.5%", "Last estimate\n27.5% at 12:57"],
    ["上次估算 · 12:57 按 27.5%", "Last estimate · 27.5% at 12:57"],
    ["截至 12/27 02:32", "As of 12/27 02:32"],
    ["截至\u00a002:32", "As of 02:32"],
    ["余\u00a0$12.50 / 整\u2060轮\u00a0$29.10", "$12.50 left of $29.10"],
    ["近 24 小时 · 6 条线 · 412 次读数 · 5 小时额度重置 3 次", "Last 24h · 6 lines · 412 readings · 5h quota resets: 3"],
    ["只用 Astra 时剩余 Token", "Tokens left, Astra only"],
    ["约 2.40 亿", "~240M"],
    ["Google · Weekly · 7 天额度 · 历史：12:09–12:51 没有读数，前后从 74.5% 降到 73.6%",
      "Google · Weekly · 7d quota · past: no reading 12:09–12:51; fell from 74.5% to 73.6%"],
    ["今天 16:27（2 小时 57 分钟后）", "today 16:27 (in 2h 57m)"],
    ["7 天额度 · 25 个读数", "7d quota · 25 readings"],
    ["1 分钟/点 · 1 个有记录桶 · 7 个无观测桶", "1m per point · 1 with records · 7 unobserved"],
    ["用了 826,900 Token · 1 次调用", "826,900 tokens used · 1 call"],
    ["按本轮实测换算：12 个百分点用掉 340 个套餐单位。读数取整的误差已算进范围；还没结算的用量和付费余额另外列出。",
      "Measured in this period: 12 pts took 340 plan units. The range includes rounding of the readings. Unsettled use and the paid balance are listed apart."],
    ["最近一次启动尝试：12-28 13:05 冷启动就绪（4.2 秒）。", "Last start: 12-28 13:05 ready after a cold start (4.2s)."],
    // The title of a task is the user's own and stays.
    ["给账本加索引 · 二 · 技术标识 9cce24dc", "给账本加索引 · 二 · ID 9cce24dc"],
  ]) assert.equal(t(zh), en, zh);
  // Half of it has a rule. All of it stays as it was written.
  assert.equal(t("截至 02:32 尚无此种情形的说法"), "截至 02:32 尚无此种情形的说法");
});

test("every text of the desktop windows has its English", async () => {
  const desktop = new URL("../../src/TokenScope.App/Desktop/", import.meta.url);
  const names = ["NativeStrings", "NativeCompactWindow", "NativeOverlayWindow", "NativeQuickLookPanel", "TrayIconController",
    "DashboardWindow", "NativeTelemetryWindowBase"];
  const [table, ...windows] = await Promise.all([...names.map(name => new URL(name + ".cs", desktop)),
    new URL("../App.xaml.cs", desktop)].map(file => readFile(file, "utf8")));
  const bare = text => text.replace(/^[ ·]+| +$/g, "");
  const known = new Set([...table.matchAll(/^\s+"((?:[^"\\]|\\.)*)" => "/gm)].map(match => bare(match[1])));
  const asked = windows.flatMap(source => source.split("\n").filter(line => !/^\s*\/\//.test(line) && !/夹具模式/.test(line))
    .flatMap(line => [...line.matchAll(/(\$?)"((?:[^"\\]|\\.)*[\u4e00-\u9fff](?:[^"\\]|\\.)*)"/g)])
    .flatMap(([, built, text]) => built ? text.replace(/\{[^{}]*\}/g, " ").match(/[\u4e00-\u9fff]+/g) : [text]));
  assert.ok(asked.length > 100);
  const own = new Set(["Language / 语言", "中文", "亿", "万"]); // numbers have a format of their own
  assert.deepEqual(asked.filter(text => !known.has(bare(text)) && !own.has(text)), []);
});

test("every Chinese label written by a style sheet has its English", async () => {
  const web = new URL("../../src/TokenScope.App/wwwroot/", import.meta.url);
  const last = text => text.replace(/\/\*[\s\S]*?\*\//g, "").split(/[{};]/).at(-1).trim().replace(/^& (?:> )?/, "");
  const labels = css => [...css.matchAll(/content:\s*"([^"]*[\u4e00-\u9fff（）][^"]*)"/g)]
    .map(match => last(css.slice(0, css.lastIndexOf("{", match.index))));
  const files = (await readdir(web)).filter(name => name.endsWith(".css") && name !== "i18n.css");
  const english = await readFile(new URL("i18n.css", web), "utf8");
  const asked = (await Promise.all(files.map(async name => labels(await readFile(new URL(name, web), "utf8"))))).flat();
  assert.ok(asked.length >= 24, String(asked.length));
  assert.deepEqual(asked.filter(selector => !english.includes(selector)), []);
  assert.deepEqual(labels(english), []);
});

test("the page names only what Chinese needs, ahead of the style sheets it would wait for", () => {
  assert.match(indexHtml, /<link rel="stylesheet" href="\/i18n\.css">/);
  assert.doesNotMatch(indexHtml, /<script(?![^>]*\bsrc=)[^>]*>/i, "CSP forbids inline <script>");
  assert.doesNotMatch(indexHtml, /i18n-(?:dict|translate)/);
  const at = tag => indexHtml.indexOf(tag);
  assert.ok(at('<script src="/i18n.js"></script>') > 0);
  assert.ok(at('<script src="/i18n.js"></script>') < at('<link rel="stylesheet"'));
  assert.match(indexHtml, /<title>TokenScope · 本机模型用量<\/title>/);
  assert.match(indexHtml, />主力模型<\/h2>/);
  assert.match(i18nCss, /\.ts-lang-toggle/);
});

test("audited overrides take highest precedence over all 3 shards and preserve whitespace-padded keys", async () => {
  const { i18n } = createMockEnv({ dictionaries: true });

  // Canonical terminology overrides beat core/providers/dev conflicts
  assert.equal(i18n.translateText("次窗口"), "Secondary Window");
  assert.equal(i18n.translateText("近期满额用量"), "Recent Full-Quota Usage");
  assert.equal(i18n.translateText("读取中"), "Loading");
  assert.equal(i18n.translateText("Token 流"), "Token Flow");
  assert.equal(i18n.translateText("模型容量对照"), "Model Comparison");

  // All 9 intentional whitespace-padded keys match verbatim without .trim()
  const paddedCases = [
    [" 周池", " Weekly Pool"],
    ["本户快照没有 ", "Account snapshot has no "],
    [" 次 · API 等价估算 ", " calls · est. API value "],
    [" 笔 · 其中子代理 ", " items · incl. subagents "],
    [" · 已用共享周额 ", " · Weekly quota used "],
    [" · 占共享周额 ", " · Share of weekly quota "],
    [" Token 计费去向待核", " Token Billing Unverified"],
    ["当前余量已撤 · ", "Remaining Quota Withdrawn · "],
    [" Token 缺少适用费率", " No rate for these tokens"],
  ];
  for (const [zh, expected] of paddedCases) {
    assert.equal(i18n.translateText(zh), expected, `Padded key ${JSON.stringify(zh)}`);
  }
});

test("visual-audit and full-corpus dynamic strings produce zero residual CJK under all 3 shards", async () => {
  const { i18n } = createMockEnv({ dictionaries: true });

  const exactChecks = [
    ["今日占比", "Today's share"],
    ["预估 API 等值", "Est. API value"],
    ["下次重置", "Next reset"],
    ["仅个人", "Personal only"],
    ["2 条线路", "2 routes"],
    ["3 条线路", "3 routes"],
    ["对应调用缺少速度档，无法核对套餐扣费。", "Speed tier missing, so plan use cannot be checked."],
    ["2 次账户确认重置", "2 account-confirmed resets"],
    ["3 补充观测", "3 supplemental observations"],
    ["3 个补充观测", "3 extra readings"],
    ["本机缺口观测", "Local gap observation"],
    ["间断处不补 0", "No zero-fill across gaps"],
    ["悬停或按左右键看详情", "Hover or press Left/Right for details"],
    ["历史日志已扫描", "History logs scanned"],
    ["14 时间段有记录", "14 active buckets"],
    ["14 个时间段有记录", "14 with records"],
    ["校准方式", "Calibration method"],
    ["5 小时会话池", "5h Session Pool"],
    ["5 小时全模型池", "5h All-Model Pool"],
    ["7 天全模型池", "7d All-Model Pool"],
    ["4 条池线", "4 pool lines"],
    ["1m 桶", "1m buckets"],
    ["1 分钟桶", "1m buckets"],
    ["60 时间桶", "60 buckets"],
    ["60 个时间桶", "60 buckets"],
    ["已连 2 对话目录", "2 transcript folders connected"],
    ["已接入 2 个对话目录", "2 conversation folders connected"],
    ["已记吞吐", "Throughput"],
    ["按本池估算", "Estimated from this pool"],
    ["周窗", "Weekly"],
    ["Gemini 周窗", "Gemini Weekly"],
    ["降 10.00 点", "-10.00 pts"],
    ["最新断档", "Latest gap"],
    ["0 检查点文件完成", "0 checkpoint files done"],
    ["运行 / 刷新检查", "Run / Refresh Check"],
    ["检查完成：Normal；未执行任何修复。", "Check complete: Normal; no repair performed."],
    ["记录了 3 次有退避或恢复历史的路径操作", "3 path operations with backoff or recovery history"],
    ["数据库修复（始终先演练）", "Database Repair (Dry Run First)"],
    ["动作", "Action"],
    ["仅创建验证备份", "Create Verified Backup Only"],
    ["先执行演练", "Run Dry Run First"],
  ];

  const cjkRe = /[\u4e00-\u9fff]/;
  for (const [zh, expected] of exactChecks) {
    const actual = i18n.translateText(zh);
    assert.equal(actual, expected, `Visual-audit mismatch for ${JSON.stringify(zh)}`);
    assert.doesNotMatch(actual, cjkRe);
  }

  const zeroCjkProbes = [
    "只显示本地采集后端上报；界面不会探测或执行 Codex CLI。路径、权限错误与 OTel 状态仅在 API 实际提供时显示。",
    "只显示本机采集后端上报；界面不会探测或执行 Codex CLI。路径、权限错误与 OTel 状态仅在 API 实际提供时显示。",
    "只包含版本、布尔设置、来源状态与语义契约；不包含标题、路径、正文或访问令牌。",
    "按需运行完整数据库完整性检查；展开前不会读取该接口。",
    "重置前余 82.5%",
    "精确观测截至 14:30",
    "数据库精确数据覆盖：14:30 至 15:30",
    "其中子代理至少 12（2 个模型未报告）",
    "+估 125K（OpenAI 估算差额，不计入合计）",
    "125K（12 个时间桶）：未补零、未跨越拟合",
    "已记吞吐 · 近 60 分钟 125K Token/时",
  ];
  for (const zh of zeroCjkProbes) {
    const actual = i18n.translateText(zh);
    assert.doesNotMatch(actual, cjkRe, `Residual CJK in ${JSON.stringify(zh)} => ${JSON.stringify(actual)}`);
    assert.doesNotMatch(actual, /\$\d+|\bundefined\b|\bNaN\b/);
  }
});

test("r58-pages wording changes translate cleanly with zero residual CJK and cover data-why", async () => {
  const { i18n, document } = createMockEnv({ dictionaries: true });
  const cjkRe = /[\u4e00-\u9fff]/;

  const cases = [
    ["眼下受 7 天额度限制，最多约 2.04 亿", "Capped by 7d quota at ~204M"],
    ["眼下受 5 小时额度限制，最多约 12.69 亿", "Capped by 5h quota at ~1.27B"],
    ["7 天额度已用完，眼下用不了", "7d quota used up; unavailable now"],
    ["5 小时额度已用完，眼下用不了", "5h quota used up; unavailable now"],
    ["更新于 13:53 · 没有 5 小时读数", "Updated 13:53 · no 5h reading"],
    ["缺新的 5 小时额度读数、缺新的专用额度读数 · 13:53", "5h quota reading old, dedicated quota reading old · 13:53"],
    ["缺 Gemini 额度读数 · 快照 13:53", "Gemini quota reading missing · Snapshot 13:53"],
    ["机构缺新的 5 小时额度读数", "Organization: 5h quota reading old"],
    ["个人缺 7 天额度读数", "Personal: 7d quota reading missing"],
    ["机构部分读数", "Organization: partial readings"],
    ["今天没用", "Not used today"],
    ["占今天用量 12.3%", "12.3% of today"],
    ["占今天用量 —", "— of today"],
    ["还受共用的 26.4% 限制", "also capped by shared 26.4%"],
    ["所有账号今日共 ", "All accounts today: "],
    ["所有账号今日共 精确 1,234,567 Token", "All accounts today: exactly 1,234,567 tokens"],
    ["其中 T3 主对话", "T3 main chat"],
    ["本机 5 小时用量与预算", "Local 5h Usage & Budget"],
    ["本机按首个请求自己划的 5 小时，不是官方重置。官方重置见各账户额度。", "Local 5h window from the first request, not an official reset. Official resets are in Quotas by account."],
    ["最近的本机 5 小时", "Latest local 5h windows"],
    ["最近的本机 5 小时 · 已读部分", "Latest local 5h windows · Read portion"],
    ["近 6 小时 Token 流", "Token Flow · Last 6h"],
    ["近 7 天 Token 流", "Token Flow · Last 7d"],
    ["只有近 1 小时分账号", "By account in last 1h only"],
    ["机构，只有近 1 小时分账号", "Organization, by account in last 1h only"],
    ["官方活动：到 01/03 19:00 前，用量只算一半", "Official offer: use counts half until 01/03 19:00"],
    ["官方活动：到 01/03 19:00 前，用量只算 40%", "Official offer: use counts 40% until 01/03 19:00"],
    ["排查用", "Diagnostics"],
    ["个人 7 天 · 以前的记录 12/27–12/28", "Personal 7d · past 12/27–12/28"],
    ["Gemini 7 天·以前 12/27", "Gemini 7d · past 12/27"],
    ["这一轮用得还少，先按上一轮取样：额度每降 1 个百分点，约用 12.5 个套餐单位。", "Little used in this period, so the last one counts: ~12.5 plan units per 1% used."],
    ["按两轮取样（本轮 10 个百分点，上一轮 20 个百分点）：额度每降 1 个百分点，约用 12.5 个套餐单位。", "From two periods (10 pts now, 20 pts before): ~12.5 plan units per 1% used."],
    ["按本轮取样：额度每降 1 个百分点，约用 12.5 个套餐单位。", "From this period: ~12.5 plan units per 1% used."],
  ];
  for (const [zh, expected] of cases) {
    const actual = i18n.translateText(zh);
    assert.equal(actual, expected, `r58-pages wording mismatch for ${JSON.stringify(zh)}`);
    assert.doesNotMatch(actual, cjkRe);
  }

  // Verify data-why attribute translates in English and restores in Chinese.
  const btn = document.createElement("button");
  btn.setAttribute("data-why", "只有近 1 小时分账号");
  btn.setAttribute("aria-label", "机构，只有近 1 小时分账号");
  document.body.appendChild(btn);
  await i18n.setLang("en", { persist: false, silent: true });
  assert.equal(btn.getAttribute("data-why"), "By account in last 1h only");
  assert.equal(btn.getAttribute("aria-label"), "Organization, by account in last 1h only");
  await i18n.setLang("zh", { persist: false, silent: true });
  assert.equal(btn.getAttribute("data-why"), "只有近 1 小时分账号");
  assert.equal(btn.getAttribute("aria-label"), "机构，只有近 1 小时分账号");
});

test("r59-polish i18n fixes unassigned/other 48h clauses, natural all-accounts reading order, and claudeGaps combinations", () => {
  const { i18n } = createMockEnv({ dictionaries: true });
  const cjkRe = /[\u4e00-\u9fff]/;
  const cases = [
    ["近 48 小时全机未归属 41.3 万 Token 另列。", "Last 48h on this PC: unassigned 413K tokens, listed apart."],
    ["近 48 小时全机未归属 41.3 万 Token、其他账户 12.1 万 Token 另列。", "Last 48h on this PC: unassigned 413K tokens, other accounts 121K tokens, listed apart."],
    ["近 48 小时全机其他账户 12.1 万 Token 另列。", "Last 48h on this PC: other accounts 121K tokens, listed apart."],
    ["近 48 小时全机未归属 1,234 Token 另列。", "Last 48h on this PC: unassigned 1,234 tokens, listed apart."],
    ["所有账号今日共 精确 1,234,567 Token，13:53 的读数", "All accounts today: exactly 1,234,567 tokens, read 13:53"],
    ["所有账号今日共 精确 1,234,567 Token，12/27 13:53 的读数", "All accounts today: exactly 1,234,567 tokens, read 12/27 13:53"],
    ["个人缺新的 5 小时额度读数", "Personal: 5h quota reading old"],
    ["缺新的 7 天额度读数、缺新的 5 小时额度读数、缺新的专用额度读数 · 13:53", "7d quota reading old, 5h quota reading old, dedicated quota reading old · 13:53"],
  ];
  for (const [zh, expected] of cases) {
    const actual = i18n.translateText(zh);
    assert.equal(actual, expected, `r59-polish mismatch for ${JSON.stringify(zh)}`);
    assert.doesNotMatch(actual, cjkRe);
    assert.equal(i18n.translateText(zh, "zh"), zh, "Chinese mode must remain untouched");
  }
});

test("English formatTokens + i18n-translate matches NativeQuickLookPanel.Tokens at every rounding midpoint", () => {
  const { i18n } = createMockEnv({ dictionaries: true });
  // Shared cross-end parity vector with NativeWindowSpecs.WindowMatchesFrontendTokenPrecisionAsync.
  const parity = [
    [0, "0"],
    [999, "999"],
    [1_000, "1,000"],
    [9_999, "9,999"],
    [10_000, "10K"],
    [11_500, "12K"],
    [413_200, "413K"],
    [999_499, "999K"],
    [999_500, "1M"],
    [999_995, "1M"],
    [999_999, "1M"],
    [1_000_000, "1M"],
    [1_004_501, "1.01M"],
    [1_005_000, "1.01M"],
    [1_005_499, "1.01M"],
    [1_015_001, "1.02M"],
    [31_200_000, "31.2M"],
    [31_240_000, "31.24M"],
    [31_244_000, "31.24M"],
    [31_245_000, "31.25M"],
    [99_999_500, "100M"],
    [100_500_000, "101M"],
    [123_456_789, "123M"],
    [999_499_999, "999M"],
    [999_500_000, "1B"],
    [999_999_999, "1B"],
    [1_000_000_000, "1B"],
    [1_234_567_890, "1.24B"],
    [2_200_000_000, "2.2B"],
    [-999, "-999"],
    [-10_000, "-10K"],
    [-11_500, "-12K"],
    [-1_005_000, "-1.01M"],
    [-31_240_000, "-31.24M"],
    [-100_500_000, "-101M"],
  ];
  for (const [value, expected] of parity) {
    const zh = formatTokens(value);
    assert.equal(i18n.translateText(zh), expected, `formatTokens(${value}) => ${zh}`);
    assert.equal(i18n.translateText(`${zh} Token`), `${expected} tokens`, `formatTokens(${value}) + Token`);
  }
});

test("sourceAttr exposes the untranslated attribute in English and detects later program writes", async () => {
  const env = createMockEnv({ dictionaries: true, storedLang: "en" });
  const btn = env.elements.themeBtn;
  assert.equal(btn.getAttribute("title"), "Toggle theme");
  assert.equal(env.i18n.sourceAttr(btn, "title"), "切换主题");
  assert.equal(env.i18n.sourceAttr(btn, "aria-label"), "切换主题");
  // A direct write before MutationObserver flushes is returned as the current program value.
  btn.setAttribute("title", "快照已更新");
  assert.equal(env.i18n.sourceAttr(btn, "title"), "快照已更新");
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(btn.getAttribute("title"), "Snapshot updated");
  assert.equal(env.i18n.sourceAttr(btn, "title"), "快照已更新");
  env.i18n.setLang("zh", { persist: false, silent: true });
  assert.equal(env.i18n.sourceAttr(btn, "title"), "快照已更新");
});
