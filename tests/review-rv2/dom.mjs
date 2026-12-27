// A small document for the real page files: a parser, selectors, events that bubble, the properties the modules read.
// Layout does not exist: every shown element has the same box.
const VOID = new Set(["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr"]);
const RAW = new Set(["script", "style", "textarea", "title"]);
const CLOSES = { li: ["li"], p: ["p"], dt: ["dt", "dd"], dd: ["dt", "dd"], tr: ["tr", "td", "th"], td: ["td", "th"], th: ["td", "th"],
  option: ["option"], thead: ["tr", "td", "th"], tbody: ["thead", "tbody", "tr", "td", "th"], tfoot: ["tbody", "tr", "td", "th"] };
const STOPS = { li: ["ul", "ol"], dt: ["dl"], dd: ["dl"], tr: ["table", "tbody", "thead", "tfoot"], td: ["tr"], th: ["tr"], option: ["select", "optgroup"], tbody: ["table"], thead: ["table"], tfoot: ["table"] };
const NAMED = { amp: "&", lt: "<", gt: ">", quot: '"', apos: "'", nbsp: "\u00a0", middot: "·", times: "×", hellip: "…", mdash: "—", ndash: "–", rarr: "→", larr: "←", asymp: "≈", le: "≤", ge: "≥", minus: "−", copy: "©" };
export const decode = text => text.includes("&") ? text.replace(/&(#x[0-9a-f]+|#\d+|[a-z]+\d*);/gi, (whole, name) =>
  name[0] === "#" ? String.fromCodePoint(name[1].toLowerCase() === "x" ? parseInt(name.slice(2), 16) : Number(name.slice(1))) : NAMED[name] ?? whole) : text;
const encode = text => text.replaceAll("&", "&amp;").replaceAll("\u00a0", "&nbsp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;");
const encodeAttribute = text => text.replaceAll("&", "&amp;").replaceAll("\u00a0", "&nbsp;").replaceAll('"', "&quot;");
const camel = name => name.replace(/-([a-z])/g, (_, c) => c.toUpperCase()), kebab = name => name.replace(/[A-Z]/g, c => "-" + c.toLowerCase());

// ------------------------------------------------------------------ events
export class Event {
  constructor(type, { bubbles = false, cancelable = false, composed = false } = {}) {
    Object.assign(this, { type, bubbles, cancelable, composed, target: null, currentTarget: null, defaultPrevented: false, stopped: false, halted: false, isTrusted: false });
  }
  preventDefault() { this.defaultPrevented = true; }
  stopPropagation() { this.stopped = true; }
  stopImmediatePropagation() { this.stopped = this.halted = true; }
  composedPath() { return this.path ?? []; }
}
export class CustomEvent extends Event { constructor(type, options = {}) { super(type, options); this.detail = options.detail ?? null; } }
export const problems = [];
export class Target {
  addEventListener(type, work, options) {
    if (!work) return;
    const { once = false, capture = options === true, signal } = typeof options === "object" && options ? options : {};
    if (signal?.aborted) return;
    const list = (this._on ??= new Map()).get(type) ?? this._on.set(type, []).get(type);
    if (list.some(one => one.work === work && one.capture === capture)) return;
    list.push({ work, once, capture });
    signal?.addEventListener("abort", () => this.removeEventListener(type, work, { capture }));
  }
  removeEventListener(type, work, options) {
    const capture = options === true || Boolean(options?.capture), list = this._on?.get(type);
    const at = list?.findIndex(one => one.work === work && one.capture === capture) ?? -1;
    if (at >= 0) list.splice(at, 1);
  }
  _run(event, capture) {
    const list = this._on?.get(event.type);
    event.currentTarget = this;
    for (const one of [...list ?? []]) {
      if (capture !== null && one.capture !== capture || !list.includes(one)) continue;
      if (one.once) list.splice(list.indexOf(one), 1);
      try { typeof one.work === "function" ? one.work.call(this, event) : one.work.handleEvent(event); }
      catch (error) { problems.push({ where: "listener " + event.type, error }); }
      if (event.halted) break;
    }
    const own = this["on" + event.type];
    if (typeof own === "function" && capture !== true) own.call(this, event);
  }
  dispatchEvent(event) {
    event.target = this;
    const path = [this];
    for (let up = this._up?.(); up; up = up._up?.()) path.push(up);
    event.path = path;
    for (const one of path.slice(1).reverse()) { if (event.stopped) break; one._run(event, true); }
    if (!event.stopped) this._run(event, null);
    if (event.bubbles) for (const one of path.slice(1)) { if (event.stopped) break; one._run(event, false); }
    event.currentTarget = null;
    return !event.defaultPrevented;
  }
}

// ------------------------------------------------------------------ nodes
class Node extends Target {
  constructor(document) { super(); this.ownerDocument = document; this.parentNode = null; }
  _up() { return this.parentNode; }
  get parentElement() { return this.parentNode instanceof Element ? this.parentNode : null; }
  get isConnected() { for (let n = this; n; n = n.parentNode) if (n === this.ownerDocument) return true; return false; }
  get nextSibling() { const all = this.parentNode?.childNodes; return all?.[all.indexOf(this) + 1] ?? null; }
  get previousSibling() { const all = this.parentNode?.childNodes; return all?.[all.indexOf(this) - 1] ?? null; }
  get nextElementSibling() { const all = this.parentNode?.children; return all?.[all.indexOf(this) + 1] ?? null; }
  get previousElementSibling() { const all = this.parentNode?.children; return all?.[all.indexOf(this) - 1] ?? null; }
  remove() { this.parentNode?._take(this); }
  before(...nodes) { this.parentNode._put(nodes, this.parentNode.childNodes.indexOf(this)); }
  after(...nodes) { this.parentNode._put(nodes, this.parentNode.childNodes.indexOf(this) + 1); }
  replaceWith(...nodes) { const up = this.parentNode, at = up.childNodes.indexOf(this); up._take(this); up._put(nodes, at); }
  contains(other) { for (let n = other; n; n = n.parentNode) if (n === this) return true; return false; }
  getRootNode() { let n = this; while (n.parentNode) n = n.parentNode; return n; }
  compareDocumentPosition(other) { const path = n => { const p = []; for (; n.parentNode; n = n.parentNode) p.unshift(n.parentNode.childNodes.indexOf(n)); return p; };
    const a = path(this), b = path(other); for (let i = 0; i < Math.max(a.length, b.length); i++) if ((a[i] ?? -1) !== (b[i] ?? -1)) return (a[i] ?? -1) < (b[i] ?? -1) ? 4 : 2; return 0; }
}
class Text extends Node {
  constructor(document, data) { super(document); this.data = String(data); }
  get nodeType() { return 3; } get nodeName() { return "#text"; }
  get textContent() { return this.data; } set textContent(value) { this.data = String(value); this.ownerDocument._changed(this.parentNode, "characterData"); }
  get nodeValue() { return this.data; } set nodeValue(value) { this.textContent = value; }
  cloneNode() { return new Text(this.ownerDocument, this.data); }
  _html() { return RAW.has(this.parentNode?.localName) ? this.data : encode(this.data); }
}
class Comment extends Node {
  constructor(document, data) { super(document); this.data = data; }
  get nodeType() { return 8; } get textContent() { return this.data; }
  cloneNode() { return new Comment(this.ownerDocument, this.data); } _html() { return `<!--${this.data}-->`; }
}
class Container extends Node {
  constructor(document) { super(document); this.childNodes = []; this._children = null; }
  get children() { return this._children ??= this.childNodes.filter(node => node instanceof Element); }
  get firstChild() { return this.childNodes[0] ?? null; } get lastChild() { return this.childNodes.at(-1) ?? null; }
  get firstElementChild() { return this.children[0] ?? null; } get lastElementChild() { return this.children.at(-1) ?? null; }
  get childElementCount() { return this.children.length; }
  hasChildNodes() { return this.childNodes.length > 0; }
  _take(node) {
    const at = this.childNodes.indexOf(node);
    if (at < 0) return;
    if (node instanceof Element && this.isConnected) this.ownerDocument._gone(node);
    this.childNodes.splice(at, 1);
    this._children = null;
    node.parentNode = null;
    this.ownerDocument._changed(this, "childList");
  }
  _put(nodes, at) {
    for (let node of nodes) {
      if (node === null || node === undefined || !(node instanceof Node)) node = new Text(this.ownerDocument, node);
      if (node instanceof Fragment) { const inner = [...node.childNodes]; node.childNodes = []; node._children = null; for (const one of inner) one.parentNode = null; this._put(inner, at); at += inner.length; continue; }
      if (node.contains(this)) throw new Error("HierarchyRequestError");
      if (node.parentNode) { const before = this.childNodes.indexOf(node); node.parentNode._take(node); if (before >= 0 && before < at) at--; }
      this.childNodes.splice(at++, 0, node);
      node.parentNode = this;
      this._children = null;
      if (node instanceof Element && this.isConnected) this.ownerDocument._came(node);
    }
    this.ownerDocument._changed(this, "childList");
  }
  append(...nodes) { this._put(nodes, this.childNodes.length); }
  prepend(...nodes) { this._put(nodes, 0); }
  appendChild(node) { this._put([node], this.childNodes.length); return node; }
  insertBefore(node, next) { this._put([node], next ? this.childNodes.indexOf(next) : this.childNodes.length); return node; }
  removeChild(node) { this._take(node); return node; }
  replaceChild(node, old) { old.replaceWith(node); return old; }
  replaceChildren(...nodes) { this._clear(); this._put(nodes, 0); }
  _clear() {
    if (this.isConnected) for (const node of this.children) this.ownerDocument._gone(node);
    for (const node of this.childNodes) node.parentNode = null;
    this.childNodes = [];
    this._children = null;
  }
  get textContent() { let text = ""; for (const node of this.childNodes) if (!(node instanceof Comment)) text += node.textContent; return text; }
  set textContent(value) { this._clear(); if (value !== null && value !== undefined && value !== "") { const node = new Text(this.ownerDocument, value); node.parentNode = this; this.childNodes.push(node); } this.ownerDocument._changed(this, "childList"); }
  *_all() { for (const child of this.children) { yield child; yield* child._all(); } }
  querySelectorAll(selector) {
    const wanted = compile(selector), found = [];
    for (const one of wanted.length === 1 && wanted[0].id ? this._byId(wanted[0].id) : this._all()) if (fits(one, wanted, this)) found.push(one);
    return Object.assign(found, { item: i => found[i] ?? null });
  }
  querySelector(selector) {
    const wanted = compile(selector);
    for (const one of wanted.length === 1 && wanted[0].id ? this._byId(wanted[0].id) : this._all()) if (fits(one, wanted, this)) return one;
    return null;
  }
  // The elements that may fit when the whole selector hangs from one id.
  *_byId({ id, last }) {
    if (!this.isConnected) { yield* this._all(); return; }
    for (const root of this.ownerDocument._ids.get(id) ?? []) if (last) { if (root !== this && this.contains(root)) yield root; } else yield* root._all();
  }
  getElementsByTagName(name) { return [...this._all()].filter(one => name === "*" || one.localName === name.toLowerCase()); }
  getElementsByClassName(name) { return [...this._all()].filter(one => one.classList.contains(name)); }
}
class Fragment extends Container {
  get nodeType() { return 11; }
  cloneNode(deep) { const copy = new Fragment(this.ownerDocument); if (deep) for (const node of this.childNodes) copy.append(node.cloneNode(true)); return copy; }
  getElementById(id) { return [...this._all()].find(one => one.id === id) ?? null; }
}

const reflected = { id: "id", title: "title", type: "type", name: "name", src: "src", rel: "rel", placeholder: "placeholder", min: "min", max: "max", step: "step", htmlFor: "for", lang: "lang", alt: "alt", role: "role", ariaLabel: "aria-label", ariaPressed: "aria-pressed", ariaExpanded: "aria-expanded", ariaBusy: "aria-busy", ariaHidden: "aria-hidden", download: "download", target: "target" };
const flags = { hidden: "hidden", disabled: "disabled", open: "open", multiple: "multiple", readOnly: "readonly", required: "required", autofocus: "autofocus" };
class Element extends Container {
  constructor(document, name, space) { super(document); this.localName = name; this.namespaceURI = space ?? "http://www.w3.org/1999/xhtml"; this._attributes = new Map(); }
  get nodeType() { return 1; }
  get tagName() { return this.namespaceURI.endsWith("xhtml") ? this.localName.toUpperCase() : this.localName; }
  get nodeName() { return this.tagName; }
  get attributes() { return [...this._attributes].map(([name, value]) => ({ name, value })); }
  getAttribute(name) { return this._attributes.get(name) ?? null; }
  getAttributeNames() { return [...this._attributes.keys()]; }
  hasAttribute(name) { return this._attributes.has(name); }
  setAttribute(name, value) {
    value = String(value);
    const old = this._attributes.get(name), live = name === "id" && this.isConnected;
    if (live && old) this.ownerDocument._forget(this, old);
    this._attributes.set(name, value);
    if (live) this.ownerDocument._note(this, value);
    this.ownerDocument._changed(this, "attributes", name);
  }
  setAttributeNS(space, name, value) { this.setAttribute(name, value); }
  removeAttribute(name) { if (!this._attributes.has(name)) return; if (name === "id" && this.isConnected) this.ownerDocument._forget(this, this.id); this._attributes.delete(name); this.ownerDocument._changed(this, "attributes", name); }
  toggleAttribute(name, on = !this.hasAttribute(name)) { if (on) { if (!this.hasAttribute(name)) this.setAttribute(name, ""); } else this.removeAttribute(name); return on; }
  get className() { return this.getAttribute("class") ?? ""; } set className(value) { this.setAttribute("class", value); }
  get classList() {
    const el = this;
    return this._classList ??= {
      get _names() { return el.className.split(/\s+/).filter(Boolean); }, get length() { return this._names.length; }, get value() { return el.className; },
      contains(name) { return this._names.includes(name); },
      add(...names) { const now = this._names, more = names.filter(name => !now.includes(name)); if (more.length) el.className = [...now, ...more].join(" "); },
      remove(...names) { const now = this._names; if (now.some(name => names.includes(name))) el.className = now.filter(name => !names.includes(name)).join(" "); },
      toggle(name, on = !this.contains(name)) { if (on) this.add(name); else this.remove(name); return on; },
      replace(from, to) { if (!this.contains(from)) return false; el.className = this._names.map(name => name === from ? to : name).join(" "); return true; },
      [Symbol.iterator]() { return this._names[Symbol.iterator](); } };
  }
  get dataset() {
    return this._dataset ??= new Proxy({}, {
      get: (_, key) => typeof key === "string" ? this._attributes.get("data-" + kebab(key)) : undefined,
      set: (_, key, value) => { this.setAttribute("data-" + kebab(key), value); return true; },
      has: (_, key) => this._attributes.has("data-" + kebab(key)),
      deleteProperty: (_, key) => { this.removeAttribute("data-" + kebab(key)); return true; },
      ownKeys: () => [...this._attributes.keys()].filter(name => name.startsWith("data-")).map(name => camel(name.slice(5))),
      getOwnPropertyDescriptor: (_, key) => this._attributes.has("data-" + kebab(key)) ? { enumerable: true, configurable: true, value: this._attributes.get("data-" + kebab(key)) } : undefined });
  }
  set dataset(_) { throw new Error("dataset is read only"); }
  get style() {
    if (this._style) return this._style;
    const rules = new Map();
    const read = text => { rules.clear(); for (const part of text.split(";")) { const at = part.indexOf(":"); if (at > 0) rules.set(part.slice(0, at).trim(), part.slice(at + 1).trim()); } };
    read(this.getAttribute("style") ?? "");
    const write = () => { const text = [...rules].map(([name, value]) => `${name}: ${value}`).join("; "); if (text) this.setAttribute("style", text); else this.removeAttribute("style"); };
    return this._style = new Proxy({
      setProperty(name, value) { if (value === "" || value === null) rules.delete(name); else rules.set(name, String(value)); write(); },
      removeProperty(name) { rules.delete(name); write(); }, getPropertyValue: name => rules.get(name) ?? "" }, {
      get: (own, key) => key in own ? own[key] : key === "cssText" ? [...rules].map(([n, v]) => `${n}: ${v}`).join("; ") : typeof key === "string" ? rules.get(key.startsWith("--") ? key : kebab(key)) ?? "" : undefined,
      set: (own, key, value) => { if (key === "cssText") read(String(value)); else if (value === "" || value === null || value === undefined) rules.delete(kebab(key)); else rules.set(kebab(key), String(value)); write(); return true; } });
  }
  set style(text) { this.style.cssText = text; }
  get innerHTML() { return this.childNodes.map(node => node._html()).join(""); }
  set innerHTML(html) { this._clear(); for (const node of parse(this.ownerDocument, String(html ?? ""), this)) { node.parentNode = this; this.childNodes.push(node); } this._children = null; if (this.isConnected) for (const node of this.children) this.ownerDocument._came(node); this.ownerDocument._changed(this, "childList"); }
  get outerHTML() { return this._html(); }
  set outerHTML(html) { this.replaceWith(...parse(this.ownerDocument, String(html), this.parentNode)); }
  _html() {
    let text = "<" + this.localName;
    for (const [name, value] of this._attributes) text += ` ${name}="${encodeAttribute(value)}"`;
    return text + ">" + (VOID.has(this.localName) ? "" : this.innerHTML + `</${this.localName}>`);
  }
  insertAdjacentHTML(where, html) { const nodes = parse(this.ownerDocument, String(html), this); this._adjacent(where, nodes); }
  insertAdjacentElement(where, node) { this._adjacent(where, [node]); return node; }
  insertAdjacentText(where, text) { this._adjacent(where, [new Text(this.ownerDocument, text)]); }
  _adjacent(where, nodes) { ({ beforebegin: () => this.before(...nodes), afterbegin: () => this.prepend(...nodes), beforeend: () => this.append(...nodes), afterend: () => this.after(...nodes) })[where](); }
  matches(selector) { return fits(this, compile(selector), this); }
  closest(selector) { const wanted = compile(selector); for (let n = this; n instanceof Element; n = n.parentNode) if (fits(n, wanted, this)) return n; return null; }
  cloneNode(deep) { const copy = new Element(this.ownerDocument, this.localName, this.namespaceURI); for (const [name, value] of this._attributes) copy._attributes.set(name, value); if (deep) for (const node of this.childNodes) { const one = node.cloneNode(true); one.parentNode = copy; copy.childNodes.push(one); } return copy; }
  // ---- the parts of a page that depend on being shown
  get _shown() { if (!this.isConnected) return false; for (let n = this; n instanceof Element; n = n.parentNode) if (n.hidden) return false; return true; }
  getBoundingClientRect() { const on = this._shown, w = on ? 640 : 0, h = on ? 260 : 0; return { x: 0, y: on ? 100 : 0, left: 0, top: on ? 100 : 0, right: w, bottom: (on ? 100 : 0) + h, width: w, height: h }; }
  getClientRects() { return this._shown ? [this.getBoundingClientRect()] : []; }
  get clientWidth() { return this._shown ? 640 : 0; } get clientHeight() { return this._shown ? 260 : 0; } get offsetWidth() { return this.clientWidth; } get offsetHeight() { return this.clientHeight; }
  get offsetLeft() { return 0; } get offsetTop() { return 0; } get clientLeft() { return 0; } get clientTop() { return 0; } get offsetParent() { return this._shown ? this.ownerDocument.body : null; }
  get scrollHeight() { return this.clientHeight; } get scrollWidth() { return this.clientWidth; }
  scrollIntoView() {} scrollTo() {} scrollBy() {} setPointerCapture() {} releasePointerCapture() {} animate() { return { finished: Promise.resolve(), cancel() {}, finish() {} }; }
  getBBox() { return { x: 0, y: 0, width: 40, height: 12 }; } getComputedTextLength() { return this.textContent.length * 7; } getTotalLength() { return 100; }
  focus() { if (!this._shown || this.disabled) return; const doc = this.ownerDocument, last = doc._active; if (last === this) return; doc._active = this; last?.dispatchEvent(new Event("blur")); last?.dispatchEvent(new Event("focusout", { bubbles: true })); this.dispatchEvent(new Event("focus")); this.dispatchEvent(new Event("focusin", { bubbles: true })); }
  blur() { if (this.ownerDocument._active === this) { this.ownerDocument._active = null; this.dispatchEvent(new Event("blur")); this.dispatchEvent(new Event("focusout", { bubbles: true })); } }
  click() {
    if (this.disabled) return;
    if (this.localName === "input" && this.type === "checkbox") this.checked = !this.checked;
    const event = Object.assign(new Event("click", { bubbles: true, cancelable: true }), { detail: 1, button: 0, clientX: 0, clientY: 0 });
    const on = this.dispatchEvent(event), box = this.localName === "summary" ? this.parentElement : null;
    if (on && box?.localName === "details") { box.open = !box.open; box.dispatchEvent(new Event("toggle")); }
    if (on && this.localName === "input" && this.type === "checkbox") { this.dispatchEvent(new Event("input", { bubbles: true })); this.dispatchEvent(new Event("change", { bubbles: true })); }
  }
  showPopover() { this._popover = true; } hidePopover() { this._popover = false; } togglePopover() { this._popover = !this._popover; } showModal() { this.open = true; } show() { this.open = true; } close() { this.open = false; this.dispatchEvent(new Event("close")); }
  // ---- fields
  get value() {
    if (this.localName === "select") return this.selectedOptions[0]?.value ?? "";
    if (this.localName === "option") return this.getAttribute("value") ?? this.textContent.trim();
    if (this.localName === "textarea") return this._value ?? this.textContent;
    return this._value ?? this.getAttribute("value") ?? "";
  }
  set value(value) {
    if (this.localName === "select") { const all = this.options, at = all.findIndex(one => one.value === String(value)); for (const [i, one] of all.entries()) one._selected = i === at; this._none = at < 0; }
    else if (this.localName === "option") this.setAttribute("value", value);
    else this._value = value === null || value === undefined ? "" : String(value);
  }
  get valueAsNumber() { return this.value === "" ? NaN : Number(this.value); }
  get defaultValue() { return this.getAttribute("value") ?? ""; }
  get options() { return [...this._all()].filter(one => one.localName === "option"); }
  get selected() { return this._selected ?? this.hasAttribute("selected"); } set selected(on) { const box = this.closest("select"); if (on && box) box.value = this.value; else this._selected = Boolean(on); }
  get selectedOptions() { const all = this.options, on = all.filter(one => one.selected); return on.length ? [on.at(-1)] : this._none ? [] : all.slice(0, 1); }
  get selectedIndex() { return this.options.indexOf(this.selectedOptions[0]); } set selectedIndex(i) { this.value = this.options[i]?.value; }
  add(node, next) { this.insertBefore(node, next ?? null); }
  get checked() { return this._checked ?? this.hasAttribute("checked"); } set checked(on) { this._checked = Boolean(on); }
  get text() { return this.textContent; } set text(value) { this.textContent = value; }
  get elements() { return [...this._all()].filter(one => ["input", "select", "textarea", "button"].includes(one.localName)); }
  reset() { for (const one of this.elements) { one._value = undefined; one._checked = undefined; } this.dispatchEvent(new Event("reset", { bubbles: true })); }
  requestSubmit() { this.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true })); }
  checkValidity() { return true; } reportValidity() { return true; } setCustomValidity() {}
  get href() { return this.getAttribute("href") ?? ""; } set href(value) { this.setAttribute("href", value); }
  get hash() { const at = this.href.indexOf("#"); return at < 0 ? "" : this.href.slice(at); }
  get tabIndex() { return Number(this.getAttribute("tabindex") ?? (["a", "button", "input", "select", "textarea", "summary"].includes(this.localName) ? 0 : -1)); } set tabIndex(n) { this.setAttribute("tabindex", n); }
  get content() { return this.localName === "template" ? this._content ??= Object.assign(new Fragment(this.ownerDocument), { childNodes: this.childNodes }) : this.getAttribute("content"); }
  get innerText() { return this.textContent; } set innerText(value) { this.textContent = value; }
  get viewBox() { return { baseVal: { width: 640, height: 260 } }; }
}
for (const [property, attribute] of Object.entries(reflected)) Object.defineProperty(Element.prototype, property, { configurable: true, get() { return this.getAttribute(attribute) ?? ""; }, set(value) { this.setAttribute(attribute, value); } });
for (const [property, attribute] of Object.entries(flags)) Object.defineProperty(Element.prototype, property, { configurable: true, get() { return this.hasAttribute(attribute); }, set(on) { this.toggleAttribute(attribute, Boolean(on)); } });

// ------------------------------------------------------------------ parser
function parse(document, html, context) {
  const top = new Fragment(document), open = [top];
  const add = node => { const up = open.at(-1); node.parentNode = up; up.childNodes.push(node); up._children = null; };
  const svg = () => { for (let i = open.length - 1; i > 0; i--) { if (open[i].localName === "foreignobject" || open[i].localName === "foreignObject") return false; if (open[i].localName === "svg") return true; } return Boolean(context?.namespaceURI?.endsWith("svg")); };
  let at = 0;
  while (at < html.length) {
    const next = html.indexOf("<", at);
    if (next < 0) { add(new Text(document, decode(html.slice(at)))); break; }
    if (next > at) add(new Text(document, decode(html.slice(at, next))));
    if (html.startsWith("<!--", next)) { const end = html.indexOf("-->", next); add(new Comment(document, html.slice(next + 4, end))); at = end < 0 ? html.length : end + 3; continue; }
    if (html[next + 1] === "!") { at = html.indexOf(">", next) + 1; continue; }
    if (html[next + 1] === "/") {
      const end = html.indexOf(">", next), name = html.slice(next + 2, end).trim().toLowerCase();
      for (let i = open.length - 1; i > 0; i--) if (open[i].localName.toLowerCase() === name) { open.length = i; break; }
      at = end + 1;
      continue;
    }
    const head = /^<([a-zA-Z][^\s/>]*)/.exec(html.slice(next, next + 60));
    if (!head) { add(new Text(document, "<")); at = next + 1; continue; }
    const inSvg = svg() || head[1].toLowerCase() === "svg", name = inSvg ? head[1] : head[1].toLowerCase();
    at = next + head[0].length;
    const attributes = new Map();
    let closed = false;
    for (;;) {
      while (/\s/.test(html[at] ?? "")) at++;
      if (at >= html.length) break;
      if (html[at] === ">") { at++; break; }
      if (html[at] === "/") { closed = html[at + 1] === ">"; at++; continue; }
      let end = at;
      while (end < html.length && !/[\s=>/]/.test(html[end])) end++;
      const key = html.slice(at, end);
      at = end;
      while (/\s/.test(html[at] ?? "")) at++;
      let value = "";
      if (html[at] === "=") {
        at++;
        while (/\s/.test(html[at] ?? "")) at++;
        const quote = html[at];
        if (quote === '"' || quote === "'") { const close = html.indexOf(quote, at + 1); value = html.slice(at + 1, close); at = close + 1; }
        else { end = at; while (end < html.length && !/[\s>]/.test(html[end])) end++; value = html.slice(at, end); at = end; }
      }
      const known = inSvg ? key : key.toLowerCase();
      if (!attributes.has(known)) attributes.set(known, decode(value));
    }
    for (const over of CLOSES[name] ?? []) {
      for (let i = open.length - 1; i > 0; i--) { if ((STOPS[name] ?? []).includes(open[i].localName)) break; if (open[i].localName === over) { open.length = i; break; } if (name === "p") break; }
    }
    const node = new Element(document, name, inSvg ? "http://www.w3.org/2000/svg" : undefined);
    node._attributes = attributes;
    add(node);
    if (VOID.has(name) || closed && inSvg) continue;
    if (RAW.has(name) && !inSvg) { const end = html.toLowerCase().indexOf("</" + name, at), text = html.slice(at, end < 0 ? undefined : end); if (text) { const one = new Text(document, name === "textarea" || name === "title" ? decode(text) : text); one.parentNode = node; node.childNodes.push(one); } at = end < 0 ? html.length : html.indexOf(">", end) + 1; continue; }
    open.push(node);
  }
  for (const node of top.childNodes) node.parentNode = null;
  return top.childNodes;
}

// ------------------------------------------------------------------ selectors
const compiled = new Map();
function compile(selector) {
  let list = compiled.get(selector);
  if (!list) compiled.set(selector, list = split(selector, ",").map(one => {
    const parts = [];
    let rest = one.trim(), join = null;
    while (rest) {
      const step = /^\s*([>+~])\s*|^\s+/.exec(rest);
      if (step) { join = step[1] ?? " "; rest = rest.slice(step[0].length); continue; }
      const { tests, id, length } = compound(rest);
      parts.push({ join: join ?? (parts.length ? " " : null), tests, id });
      join = null;
      rest = rest.slice(length);
    }
    const id = parts.findIndex(part => part.id);
    return { parts, id: id === 0 ? { id: parts[0].id, last: parts.length === 1 } : null };
  }));
  return list;
}
function split(text, by) { const out = []; let depth = 0, quote = null, from = 0; for (let i = 0; i < text.length; i++) { const c = text[i]; if (quote) { if (c === quote) quote = null; } else if (c === '"' || c === "'") quote = c; else if (c === "(" || c === "[") depth++; else if (c === ")" || c === "]") depth--; else if (c === by && !depth) { out.push(text.slice(from, i)); from = i + 1; } } out.push(text.slice(from)); return out; }
function compound(text) {
  const tests = [];
  let at = 0, id = null;
  const word = () => { const m = /^(?:\\.|[\w\u0080-\uffff-])+/.exec(text.slice(at)); at += m[0].length; return m[0].replace(/\\(.)/g, "$1"); };
  while (at < text.length) {
    const c = text[at];
    if (c === "#") { at++; const name = word(); id ??= name; tests.push(el => el._attributes.get("id") === name); }
    else if (c === ".") { at++; const name = word(); tests.push(el => el.classList.contains(name)); }
    else if (c === "*") { at++; tests.push(() => true); }
    else if (c === "[") {
      const m = /^\[\s*([\w:-]+)\s*(?:([~|^$*]?=)\s*(?:"([^"]*)"|'([^']*)'|([^\]\s]+))\s*)?\]/.exec(text.slice(at));
      if (!m) throw new Error("selector " + text);
      at += m[0].length;
      const [, name, how] = m, want = m[3] ?? m[4] ?? m[5];
      tests.push(el => { const value = el._attributes.get(name); if (value === undefined) return false; return !how || (how === "=" ? value === want : how === "^=" ? value.startsWith(want) : how === "$=" ? value.endsWith(want) : how === "*=" ? value.includes(want) : value.split(/\s+/).includes(want)); });
    } else if (c === ":") {
      const m = /^::?([\w-]+)/.exec(text.slice(at));
      at += m[0].length;
      let inner = null;
      if (text[at] === "(") { let depth = 0, end = at; do { if (text[end] === "(") depth++; if (text[end] === ")") depth--; end++; } while (depth); inner = text.slice(at + 1, end - 1); at = end; }
      const name = m[1];
      if (name === "not") { const no = compile(inner); tests.push((el, scope) => !fits(el, no, scope)); }
      else if (name === "is" || name === "where") { const any = compile(inner); tests.push((el, scope) => fits(el, any, scope)); }
      else if (name === "has") { const has = compile(inner); tests.push(el => [...el._all()].some(one => fits(one, has, el))); }
      else if (name === "scope") tests.push((el, scope) => el === scope);
      else if (name === "checked") tests.push(el => el.localName === "option" ? el.closest("select")?.selectedOptions[0] === el : el.checked);
      else if (name === "disabled") tests.push(el => el.disabled);
      else if (name === "enabled") tests.push(el => !el.disabled);
      else if (name === "first-child") tests.push(el => el.parentNode?.children[0] === el);
      else if (name === "last-child") tests.push(el => el.parentNode?.children.at(-1) === el);
      else if (name === "popover-open") tests.push(el => Boolean(el._popover));
      else if (name === "focus" || name === "focus-visible") tests.push(el => el.ownerDocument.activeElement === el);
      else if (name === "focus-within") tests.push(el => el.contains(el.ownerDocument._active));
      else if (name === "hover" || name === "active") tests.push(() => false);
      else if (name === "nth-child") { const n = Number(inner); tests.push(el => el.parentNode?.children[n - 1] === el); }
      else throw new Error("selector :" + name);
    } else if (/[\w\\\u0080-\uffff]/.test(c)) { const name = word(); tests.push(el => el.localName === name || el.localName.toLowerCase() === name.toLowerCase()); }
    else break;
  }
  if (!at) throw new Error("selector " + text);
  return { tests, id, length: at };
}
function fits(el, wanted, scope) { return wanted.some(({ parts }) => fitsFrom(el, parts, parts.length - 1, scope)); }
function fitsFrom(el, parts, i, scope) {
  if (!parts[i].tests.every(test => test(el, scope))) return false;
  if (i === 0) return true;
  const { join } = parts[i];
  if (join === ">") return el.parentNode instanceof Element && fitsFrom(el.parentNode, parts, i - 1, scope);
  if (join === "+") return Boolean(el.previousElementSibling) && fitsFrom(el.previousElementSibling, parts, i - 1, scope);
  if (join === "~") { for (let n = el.previousElementSibling; n; n = n.previousElementSibling) if (fitsFrom(n, parts, i - 1, scope)) return true; return false; }
  for (let n = el.parentNode; n instanceof Element; n = n.parentNode) if (fitsFrom(n, parts, i - 1, scope)) return true;
  return false;
}

// ------------------------------------------------------------------ document
export class Document extends Container {
  constructor(html) {
    super(null);
    this.ownerDocument = this;
    this._ids = new Map();
    this._active = null;
    this._watchers = [];
    this._page = { hidden: false };
    this.readyState = "complete";
    const inner = html.replace(/^[\s\S]*?<html([^>]*)>/i, "").replace(/<\/html>[\s\S]*$/i, "");
    const root = new Element(this, "html");
    root.parentNode = this;
    this.childNodes = [root];
    root.innerHTML = inner;
    this.documentElement = root;
  }
  get nodeType() { return 9; }
  get isConnected() { return true; }
  _up() { return this.defaultView; }
  get head() { return this.documentElement.children.find(one => one.localName === "head"); }
  get body() { return this.documentElement.children.find(one => one.localName === "body"); }
  get hidden() { return this._page.hidden; }
  get visibilityState() { return this.hidden ? "hidden" : "visible"; }
  get activeElement() { return this._active?.isConnected ? this._active : this.body; }
  hasFocus() { return !this.hidden; }
  getElementById(id) { return this._ids.get(id)?.[0] ?? null; }
  createElement(name) { return new Element(this, name.toLowerCase()); }
  createElementNS(space, name) { return new Element(this, name, space); }
  createTextNode(text) { return new Text(this, text); }
  createComment(text) { return new Comment(this, text); }
  createDocumentFragment() { return new Fragment(this); }
  _note(el, id) { const list = this._ids.get(id); if (list) { if (!list.includes(el)) list.push(el); } else this._ids.set(id, [el]); }
  _forget(el, id) { const list = this._ids.get(id); if (!list) return; const at = list.indexOf(el); if (at >= 0) list.splice(at, 1); if (!list.length) this._ids.delete(id); }
  _came(el) { const id = el._attributes.get("id"); if (id) this._note(el, id); for (const child of el.children) this._came(child); }
  _gone(el) { const id = el._attributes.get("id"); if (id) this._forget(el, id); for (const child of el.children) this._gone(child); }
  _changed(node, type, attributeName) {
    for (const watcher of this._watchers) for (const { target, options } of watcher.targets) {
      if (!options[type] && !(type === "attributes" && options.attributeFilter)) continue;
      if (options.attributeFilter && !options.attributeFilter.includes(attributeName)) continue;
      if (node === target || options.subtree && target.contains(node)) { watcher.tell({ type, target: node, attributeName, addedNodes: [], removedNodes: [] }); break; }
    }
  }
}
export function observers(document, later) {
  class MutationObserver {
    constructor(work) { Object.assign(this, { work, targets: [], records: [] }); }
    observe(target, options) { this.targets.push({ target, options }); if (!document._watchers.includes(this)) document._watchers.push(this); }
    disconnect() { this.targets = []; this.records = []; document._watchers = document._watchers.filter(one => one !== this); }
    takeRecords() { const all = this.records; this.records = []; return all; }
    tell(record) { this.records.push(record); if (this.records.length === 1) queueMicrotask(() => { const all = this.takeRecords(); if (all.length) try { this.work(all, this); } catch (error) { problems.push({ where: "MutationObserver", error }); } }); }
  }
  // Tells the size once, as a browser does after the first layout.
  class ResizeObserver {
    constructor(work) { Object.assign(this, { work, targets: new Set() }); }
    observe(target) { this.targets.add(target); later(() => { if (this.targets.has(target)) this.work([{ target, contentRect: target.getBoundingClientRect(), borderBoxSize: [{ inlineSize: target.offsetWidth, blockSize: target.offsetHeight }] }], this); }); }
    unobserve(target) { this.targets.delete(target); } disconnect() { this.targets.clear(); }
  }
  class IntersectionObserver {
    constructor(work) { Object.assign(this, { work, targets: new Set() }); }
    observe(target) { this.targets.add(target); later(() => { if (this.targets.has(target)) this.work([{ target, isIntersecting: target._shown, intersectionRatio: target._shown ? 1 : 0 }], this); }); }
    unobserve(target) { this.targets.delete(target); } disconnect() { this.targets.clear(); }
  }
  return { MutationObserver, ResizeObserver, IntersectionObserver };
}
export { Element, Node, Text, Fragment };
