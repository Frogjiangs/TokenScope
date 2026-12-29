// The language of the page: Chinese as written, or English put over it.
//
// In Chinese this file only adds the EN / 中文 button. No dictionary is loaded and nothing watches the page. In English
// it loads the dictionaries and i18n-translate.js, translates what is there, and then every text that changes, before
// it is painted. What the program wrote is kept beside each text, so going back to Chinese loses nothing.
(() => {
  "use strict";

  const globalObj = typeof window !== "undefined" ? window : globalThis;
  globalObj.__TS_I18N_DICTS = globalObj.__TS_I18N_DICTS || {};

  const STORAGE_KEY = "tokenscope.lang";
  const LANG_EVENT = "tokenscope:langchange";
  const CJK_RE = /[\u4e00-\u9fff]/;
  const CJK_OR_PUNCT_RE = /[\u4e00-\u9fff，。：；！？（）、｜【】《》]/;
  const TRANSLATABLE_ATTRS = Object.freeze([
    "title", "aria-label", "placeholder", "data-label", "data-tooltip", "aria-description", "aria-valuetext", "label",
    "data-cap-label", "data-quota-label", "data-quiet", "data-origin", "data-why",
  ]);
  const ATTR_SELECTOR = TRANSLATABLE_ATTRS.map(name => `[${name}]`).join(",");
  const SKIP_TAGS = new Set(["SCRIPT", "STYLE", "NOSCRIPT", "TEMPLATE", "TEXTAREA", "CODE", "PRE"]);
  const ENGLISH_FILES = Object.freeze([
    "i18n-dict-core.js", "i18n-dict-providers.js", "i18n-dict-dev.js", "i18n-dict-sentences.js", "i18n-translate.js",
  ]);

  const doc = globalObj.document;
  const ownSource = doc?.currentScript?.src || "/i18n.js";

  function normalizeLang(value) {
    const lower = typeof value === "string" ? value.trim().toLowerCase() : "";
    return /^en(?:$|[-_])/.test(lower) ? "en" : /^zh(?:$|[-_])/.test(lower) ? "zh" : null;
  }

  // ---- Which language ----

  function readQueryLang() {
    try {
      return normalizeLang(new URLSearchParams(globalObj.location?.search || "").get("lang"));
    } catch {
      return null;
    }
  }

  function readStoredLang() {
    try {
      return normalizeLang(globalObj.localStorage?.getItem(STORAGE_KEY));
    } catch {
      return null;
    }
  }

  // The service names a default only for a new installation, or when English was chosen in the tray. Without one
  // TokenScope was in use here before, in Chinese.
  function defaultLang() {
    const named = doc?.documentElement?.getAttribute?.("data-default-lang");
    if (named !== "auto") return normalizeLang(named) || "zh";
    const browser = globalObj.navigator?.languages?.[0] || globalObj.navigator?.language;
    return normalizeLang(browser) === "zh" ? "zh" : "en";
  }

  function writeStoredLang(lang) {
    try {
      globalObj.localStorage?.setItem(STORAGE_KEY, lang);
    } catch {
      // Storage unavailable or blocked.
    }
  }

  function syncUrlLangIfPresent(lang) {
    try {
      const loc = globalObj.location;
      if (!loc?.search || typeof globalObj.history?.replaceState !== "function") return;
      const params = new URLSearchParams(loc.search);
      if (!params.has("lang") || normalizeLang(params.get("lang")) === lang) return;
      params.set("lang", lang);
      globalObj.history.replaceState(globalObj.history.state, "", `${loc.pathname || ""}?${params}${loc.hash || ""}`);
    } catch {
      // Ignore history errors in restricted contexts.
    }
  }

  let currentLang = readQueryLang() || readStoredLang() || defaultLang();

  function syncHtmlLangAttributes() {
    const html = doc?.documentElement;
    if (!html) return;
    const htmlLang = currentLang === "en" ? "en" : "zh-CN";
    if (html.lang !== htmlLang) html.lang = htmlLang;
    if (html.dataset && html.dataset.lang !== currentLang) html.dataset.lang = currentLang;
  }

  // ---- The English files ----

  let loading = null;
  const engineReady = () => typeof globalObj.__TS_I18N_TRANSLATE === "function";
  const fileAddress = name => ownSource.replace(/i18n\.js(?=$|[?#])/, name);

  // While the page is still being read, the files are written into it: they then run before its body and its programs.
  function writeEnglishFiles() {
    for (const name of ENGLISH_FILES) doc.write(`<script src="${fileAddress(name)}"></script>`);
  }

  function loadEnglishFiles() {
    if (engineReady()) return null;
    loading ||= Promise.all(ENGLISH_FILES.map(name => new Promise((resolve, reject) => {
      const script = doc.createElement("script");
      script.async = false; // in this order
      script.src = fileAddress(name);
      script.onload = resolve;
      script.onerror = () => reject(new Error(`${name} could not be loaded`));
      doc.head.appendChild(script);
    }))).catch(error => {
      loading = null;
      throw error;
    });
    return loading;
  }

  function translateText(input, targetLang = "en") {
    return normalizeLang(targetLang) !== "zh" && engineReady() ? globalObj.__TS_I18N_TRANSLATE(input) : input;
  }

  // ---- One text, one attribute, the title ----

  const textOriginals = new WeakMap();
  const attrOriginals = new WeakMap();
  let titleOriginal = null, titleLastTranslated = null;

  function isSkippedElement(el) {
    return SKIP_TAGS.has(String(el.tagName || "").toUpperCase())
      || Boolean(el.hasAttribute?.("data-i18n-skip") || el.hasAttribute?.("data-i18n-toggle"));
  }

  function isInsideSkipped(node) {
    for (let cur = node?.nodeType === 1 ? node : node?.parentNode; cur?.nodeType === 1; cur = cur.parentNode) {
      if (isSkippedElement(cur)) return true;
    }
    return false;
  }

  function translateTextNode(node) {
    const value = node.nodeValue;
    if (!value) return;
    const existing = textOriginals.get(node);
    if (existing && value === existing.lastTranslated) return;
    if (!CJK_OR_PUNCT_RE.test(value) && !/\bToken(?: ?$|\/)/.test(value)) {
      if (existing) textOriginals.delete(node);
      return;
    }
    const translated = translateText(value);
    textOriginals.set(node, { orig: value, lastTranslated: translated });
    if (translated !== value) node.nodeValue = translated;
  }

  /** The text as the program wrote it. */
  function sourceText(element) {
    if (currentLang !== "en") return element.textContent;
    let text = "";
    const walker = doc.createTreeWalker(element, 4);
    for (let node; (node = walker.nextNode());) text += textOriginals.get(node)?.orig ?? node.nodeValue;
    return text;
  }

  /** An attribute as the program wrote it. */
  function sourceAttr(element, attr) {
    const current = element?.getAttribute?.(attr);
    if (currentLang !== "en") return current;
    const record = attrOriginals.get(element)?.get(attr);
    return record && current === record.lastTranslated ? record.orig : current;
  }

  // Programs leave a part of the page alone while its markup is the one they would write. Under English it never is:
  // so the last one that was asked about, and then written, is kept.
  const lastMarkup = new WeakMap();
  function sameMarkup(element, markup) {
    if (currentLang !== "en") return false;
    const same = lastMarkup.get(element) === markup && element.childNodes.length > 0;
    lastMarkup.set(element, markup);
    return same;
  }

  function restoreTextNode(node) {
    const existing = textOriginals.get(node);
    if (!existing) return;
    if (node.nodeValue === existing.lastTranslated && existing.orig !== node.nodeValue) node.nodeValue = existing.orig;
    textOriginals.delete(node);
  }

  function translateElementAttr(el, attr) {
    const value = el.getAttribute?.(attr);
    let map = attrOriginals.get(el);
    const existing = map?.get(attr);
    if (existing && value === existing.lastTranslated) return;
    if (!value || !CJK_RE.test(value)) {
      map?.delete(attr);
      return;
    }
    const translated = translateText(value);
    if (!map) attrOriginals.set(el, map = new Map());
    map.set(attr, { orig: value, lastTranslated: translated });
    if (translated !== value) el.setAttribute(attr, translated);
  }

  function restoreElementAttrs(el) {
    const map = attrOriginals.get(el);
    if (!map) return;
    for (const [attr, record] of map) {
      const current = el.getAttribute?.(attr);
      if (current === record.lastTranslated && record.orig !== current) el.setAttribute(attr, record.orig);
    }
    attrOriginals.delete(el);
  }

  function translateDocumentTitle() {
    const value = doc?.title;
    if (typeof value !== "string" || (titleOriginal !== null && value === titleLastTranslated)) return;
    titleOriginal = titleLastTranslated = null;
    if (!CJK_RE.test(value)) return;
    titleOriginal = value;
    titleLastTranslated = translateText(value);
    if (titleLastTranslated !== value) doc.title = titleLastTranslated;
  }

  function restoreDocumentTitle() {
    if (!doc || titleOriginal === null) return;
    if (doc.title === titleLastTranslated && titleOriginal !== doc.title) doc.title = titleOriginal;
    titleOriginal = titleLastTranslated = null;
  }

  // The root itself is not inside anything skipped. Its caller made sure.
  function walkSubtree(root, english) {
    if (!root) return;
    const stack = [root];
    while (stack.length) {
      const node = stack.pop();
      if (node.nodeType === 3) {
        if (english) translateTextNode(node);
        else restoreTextNode(node);
        continue;
      }
      if (node.nodeType !== 1 || isSkippedElement(node)) continue;
      if (!english) restoreElementAttrs(node);
      else if (typeof node.matches !== "function" || node.matches(ATTR_SELECTOR)) {
        for (const attr of TRANSLATABLE_ATTRS) translateElementAttr(node, attr);
      }
      for (let child = node.lastChild; child; child = child.previousSibling) stack.push(child);
    }
  }

  // ---- What changes while the page is in English ----

  let observer = null;
  let flushScheduled = false;
  const pendingNodes = new Set();
  const pendingAttrs = new Map();
  let pendingTitle = false;

  function collect(records) {
    for (const rec of records) {
      const target = rec.target;
      if (rec.type === "attributes") {
        let names = pendingAttrs.get(target);
        if (!names) pendingAttrs.set(target, names = new Set());
        names.add(rec.attributeName);
      } else if (rec.type === "characterData") {
        pendingNodes.add(target);
      } else if (String(target?.tagName || "").toUpperCase() === "TITLE"
        && String(target.parentNode?.tagName || "").toUpperCase() === "HEAD") {
        pendingTitle = true;
      } else {
        for (const added of rec.addedNodes || []) pendingNodes.add(added);
      }
    }
  }

  function flush() {
    flushScheduled = false;
    if (!observer) return;
    collect(observer.takeRecords());
    const nodes = [...pendingNodes], attrs = [...pendingAttrs], title = pendingTitle;
    pendingNodes.clear();
    pendingAttrs.clear();
    pendingTitle = false;
    if (title) translateDocumentTitle();
    for (const node of nodes) {
      if (node.isConnected !== false && !isInsideSkipped(node)) walkSubtree(node, true);
    }
    for (const [el, names] of attrs) {
      if (el.isConnected === false || isInsideSkipped(el)) continue;
      for (const name of names) translateElementAttr(el, name);
    }
    observer.takeRecords(); // what was just written
  }

  function startObserver() {
    const ObserverCtor = globalObj.MutationObserver;
    if (observer || typeof ObserverCtor !== "function" || !doc?.documentElement) return;
    observer = new ObserverCtor(records => {
      collect(records);
      if (flushScheduled) return;
      flushScheduled = true;
      queueMicrotask(flush); // still before the next frame
    });
    observer.observe(doc.documentElement, {
      childList: true, characterData: true, subtree: true, attributes: true, attributeFilter: [...TRANSLATABLE_ATTRS],
    });
  }

  function stopObserver() {
    observer?.disconnect();
    observer = null;
    pendingNodes.clear();
    pendingAttrs.clear();
    pendingTitle = false;
  }

  // ---- The button ----

  let toggleButton = null;

  function updateToggleButtonState() {
    if (!toggleButton) return;
    const isEn = currentLang === "en";
    toggleButton.setAttribute("aria-pressed", String(isEn));
    toggleButton.setAttribute("title", isEn ? "切换为中文" : "Switch to English");
    toggleButton.setAttribute("aria-label", isEn ? "Language: English. Switch to Chinese" : "语言：中文。切换为 English");
    for (const option of toggleButton.childNodes) {
      const lang = option.getAttribute?.("data-lang-opt");
      if (lang) option.classList.toggle("is-active", lang === currentLang);
    }
  }

  // The strip and the page of a replaced service have no heading, and no button.
  function mountToggle() {
    const actions = doc.querySelector(".topbar-actions");
    if (!actions || toggleButton) return;
    const part = (className, text, attr, value) => {
      const span = doc.createElement("span");
      span.className = className;
      span.setAttribute(attr, value);
      span.textContent = text;
      return span;
    };
    toggleButton = doc.createElement("button");
    toggleButton.id = "lang-toggle";
    toggleButton.type = "button";
    toggleButton.className = "ts-lang-toggle";
    toggleButton.setAttribute("data-i18n-toggle", "true");
    toggleButton.appendChild(part("ts-lang-opt", "EN", "data-lang-opt", "en"));
    toggleButton.appendChild(part("ts-lang-sep", "/", "aria-hidden", "true"));
    toggleButton.appendChild(part("ts-lang-opt", "中文", "data-lang-opt", "zh"));
    toggleButton.addEventListener("click", toggle);
    actions.insertBefore(toggleButton, actions.firstChild);
    updateToggleButtonState();
  }

  // ---- What is still Chinese ----

  function isVisibleForAudit(el, root) {
    for (let cur = el; cur?.nodeType === 1; cur = cur.parentNode) {
      if (isSkippedElement(cur) || cur.hidden || cur.classList?.contains("sr-only")) return false;
      const tag = String(cur.tagName || "").toUpperCase();
      if (tag === "DIALOG" && !cur.open && !cur.hasAttribute?.("open")) return false;
      const parent = cur.parentNode;
      if (String(parent?.tagName || "").toUpperCase() === "DETAILS" && tag !== "SUMMARY"
        && !parent.open && !parent.hasAttribute?.("open")) return false;
      const style = globalObj.getComputedStyle?.(cur);
      if (style && (style.display === "none" || style.visibility === "hidden" || style.opacity === "0")) return false;
      if (cur === root) break;
    }
    const box = /^(option|title)$/i.test(el?.tagName || "") ? null : el?.getBoundingClientRect?.();
    return !box || box.width > 0 || box.height > 0;
  }

  /** Every visible text and placeholder that still has Chinese in it. */
  function findUntranslatedCjk(root) {
    const target = root || doc?.body;
    const found = new Set();
    if (!root && CJK_RE.test(doc?.title || "")) found.add(doc.title.trim());
    const stack = target ? [target] : [];
    while (stack.length) {
      const node = stack.pop();
      if (node.nodeType === 3) {
        const text = (node.nodeValue || "").trim();
        if (CJK_RE.test(text) && (!node.parentNode || isVisibleForAudit(node.parentNode, target))) found.add(text);
      } else if (node.nodeType === 1 && !isSkippedElement(node) && !node.hidden) {
        const hint = node.getAttribute?.("placeholder")?.trim() || "";
        if (CJK_RE.test(hint) && isVisibleForAudit(node, target)) found.add(hint);
        for (let child = node.lastChild; child; child = child.previousSibling) stack.push(child);
      }
    }
    return [...found];
  }

  // ---- Switching ----

  function apply(root) {
    const target = root || doc?.body;
    syncHtmlLangAttributes();
    updateToggleButtonState();
    if (currentLang === "en") {
      if (!engineReady()) return;
      if (!root) translateDocumentTitle();
      walkSubtree(target, true);
      startObserver();
      observer?.takeRecords();
    } else {
      stopObserver();
      if (!root) restoreDocumentTitle();
      walkSubtree(target, false);
    }
  }

  function setLang(lang, { persist = true, silent = false } = {}) {
    const next = normalizeLang(lang);
    if (!next) return currentLang;
    const changed = next !== currentLang;
    currentLang = next;
    if (persist) {
      writeStoredLang(next);
      syncUrlLangIfPresent(next);
    }
    const files = next === "en" ? loadEnglishFiles() : null;
    if (files) {
      updateToggleButtonState();
      files.then(() => { if (currentLang === "en") apply(); }, error => {
        console.error(error);
        if (currentLang === "en") setLang("zh", { persist, silent });
      });
    } else {
      apply();
    }
    if (changed && !silent && typeof globalObj.CustomEvent === "function") {
      globalObj.dispatchEvent?.(new globalObj.CustomEvent(LANG_EVENT, { detail: { lang: next } }));
    }
    return currentLang;
  }

  function toggle() {
    return setLang(currentLang === "en" ? "zh" : "en");
  }

  globalObj.__tsI18n = { getLang: () => currentLang, setLang, toggle, translateText, apply, findUntranslatedCjk,
    sourceText, sourceAttr, sameMarkup };

  // ---- Start ----

  if (!doc) return;
  syncHtmlLangAttributes();
  function start() {
    mountToggle();
    if (currentLang === "en") setLang("en", { persist: false, silent: true });
  }
  if (doc.readyState === "loading") {
    if (currentLang === "en" && !engineReady()) writeEnglishFiles();
    doc.addEventListener("DOMContentLoaded", start, { once: true });
  } else {
    start();
  }
})();
