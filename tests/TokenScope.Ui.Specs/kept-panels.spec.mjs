// The quick look, the DeepSeek page and the page of the T3 records keep what they have shown. A window, a count or a
// curve that an answer lacks is the last one with its time, until something newer or a real change takes its place.
import assert from "node:assert/strict";
import test, { afterEach, beforeEach, mock } from "node:test";
import { mountQuickLook } from "../../src/TokenScope.App/wwwroot/quick-look.js";
import { createDeepSeekView } from "../../src/TokenScope.App/wwwroot/deepseek.js";
import { createT3Dashboard, formatTokens, liveQuota, number } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { bootstrap, wirePacket } from "./supplier-store.spec.mjs";
import { quotaOfWindows } from "./quota-list.mjs";

const minute = 60000, hour = 60 * minute, noon = Date.parse("2026-12-21T17:00:00Z");
const iso = (delta = 0) => new Date(Date.now() + delta).toISOString();
const pad = n => String(n).padStart(2, "0"), hhmm = at => pad(new Date(at).getHours()) + ":" + pad(new Date(at).getMinutes());
const plain = html => html.replace(/<[^>]*>/g, " ").replaceAll("&gt;", ">").replaceAll("&lt;", "<").replace(/\s+/g, " ").trim();
const settle = async () => { for (let i = 0; i < 30; i++) await Promise.resolve(); };
const globals = { MutationObserver: globalThis.MutationObserver, ResizeObserver: globalThis.ResizeObserver, Option: globalThis.Option, document: globalThis.document };

beforeEach(() => {
  mock.timers.enable({ apis: ["Date", "setTimeout"], now: noon });
  globalThis.MutationObserver = globalThis.ResizeObserver = class { observe() {} disconnect() {} };
});
afterEach(() => {
  mock.timers.reset();
  liveQuota.current = null;
  for (const [name, value] of Object.entries(globals)) if (value === undefined) delete globalThis[name]; else globalThis[name] = value;
});

// ------------------------------------------------------------ the quick look
const row = (provider, slot, minutes, remainingPercent, change = {}) => ({ provider, slot, minutes, source: "codex_jsonl", remainingPercent, state: "current",
  observedAt: iso(-5000), resetAt: iso(minutes === 300 ? 2 * hour : 50 * hour), validUntil: iso(15 * minute), ...change });
const rows = (change = {}) => Object.values({ short: row("openai", "current", 300, 70), week: row("openai", "current", 10080, 46),
  school: row("anthropic", "school", 300, 94), schoolWeek: row("anthropic", "school", 10080, 71), google: row("google", "gemini-1", 10080, 80), ...change }).filter(Boolean);

function look() {
  const doc = new EventTarget(), view = Object.assign(new EventTarget(), { scrollTo() {}, requestAnimationFrame() {} });
  const el = extra => Object.assign(new EventTarget(), { hidden: false, setAttribute() {}, removeAttribute() {}, toggleAttribute() {}, before() {}, ...extra });
  const deck = { innerHTML: "", contains: () => false, querySelectorAll: () => [] };
  const ids = { "quick-look-toggle": el(), "overview-dashboard": el(), "quick-look": el({ querySelector: () => deck, querySelectorAll: () => [] }) };
  Object.assign(doc, { hidden: false, defaultView: view, body: { dataset: { providerView: "overview", view: "full" }, prepend() {} }, getElementById: id => ids[id] });
  let answer, seq = 0, list = [];
  const store = createSupplierStore({ now: () => Date.now(), navigationId: "test", includeQuickLook: true,
    fetchJson: async () => { if (answer instanceof Error) throw answer; return answer; } });
  const leave = mountQuickLook(doc, store, { getItem: () => '{"enabled":true}', setItem() {} }, () => {});
  const ask = async next => { answer = next; await store.request(bootstrap, { force: true }); await settle(); };
  return {
    packet: (windows, { scopeEpoch = 1, ...change } = {}) => ask(wirePacket(bootstrap, { at: Date.now(), snapshotSeq: ++seq, scopeEpoch,
      quota: list = quotaOfWindows(windows, scopeEpoch === 1 ? list : []), quickLook: { asOf: iso(), dayEndsAt: new Date(noon + 12 * hour).toISOString(), deepSeekToday: 1200450, deepSeekCoverage: "complete", rows: [], ...change } })),
    placeholder: scopeEpoch => ask(wirePacket(bootstrap, { at: Date.now(), snapshotSeq: ++seq, scopeEpoch, refreshPending: true, refreshState: "refreshing",
      coverage: "unavailable", reasons: ["refresh_pending"] })),
    fails: (status = 503) => ask(Object.assign(new Error("failed"), { status })),
    stream: (scopeEpoch, windows) => store.receiveQuota({ bootId: "B1", scopeEpoch, quota: quotaOfWindows(windows, list) }),
    pass(ms) { mock.timers.tick(ms); return settle(); },
    cells: key => deck.innerHTML.split(`data-ql-row="${key}"`)[1].split('<span class="ql-caret"')[0].split('<span class="ql-cell"').slice(1).map(part => plain("<i " + part)),
    get today() { return plain(deck.innerHTML.split('data-ql-row="deepseek"')[1].split("</button>")[0].replace(/^[^>]*>/, "")); },
    close() { leave(); store.dispose(); },
  };
}
const seenAt = hhmm(noon - 5000), ends = hhmm(noon + 2 * hour);
async function opened(t) {
  const h = look();
  t.after(() => h.close());
  await h.packet(rows());
  assert.deepEqual(h.cells("openai-current"), [`5 小时额度剩余 70% ${hhmm(noon + 2 * hour)} 重置 ${seenAt} 读数`, h.cells("openai-current")[1]]);
  assert.match(h.cells("openai-current")[1], /^7 天额度剩余 46% /);
  return h;
}

test("quick look: a window without a number stays as the last reading, the others go on", async t => {
  const h = await opened(t);
  await h.pass(minute);
  await h.packet(rows({ short: row("openai", "current", 300, null, { state: "disconnected" }), week: row("openai", "current", 10080, 45),
    school: row("anthropic", "school", 300, null, { state: "disconnected" }) }));
  assert.equal(h.cells("openai-current")[0], `5 小时额度剩余 上次 70% · ${seenAt} ${ends} 重置`);
  assert.match(h.cells("openai-current")[1], /^7 天额度剩余 45% /);
  assert.equal(h.cells("anthropic-school")[0], `5 小时额度剩余 上次 94% · ${seenAt} ${ends} 重置`);
  await h.packet(rows({ short: row("openai", "current", 300, 0) }));
  assert.match(h.cells("openai-current")[0], /^5 小时额度剩余 0% /, "a real zero is shown at once");
  assert.equal(h.cells("anthropic-personal")[0], "5 小时额度剩余 暂无读数", "a window that never had a number gets none");
});

test("quick look: failures leave the numbers, which grow old by themselves", async t => {
  const h = await opened(t);
  for (let i = 0; i < 4; i++) { await h.pass(10000); await h.fails(); }
  assert.match(h.cells("openai-current")[0], /^5 小时额度剩余 70% /);
  await h.pass(15 * minute);
  assert.equal(h.cells("openai-current")[0], `5 小时额度剩余 上次 70% · ${seenAt} ${ends} 重置`);
  assert.match(h.today, /120\.05 万|120\.0 万|120 万/, "the count of today has a time of its own");
  await h.packet(rows({ short: row("openai", "current", 300, 64) }));
  assert.match(h.cells("openai-current")[0], /^5 小时额度剩余 64% /);
});

test("quick look: after its reset a window says so by itself, until it is read again", async t => {
  const h = await opened(t);
  await h.packet(rows({ short: row("openai", "current", 300, 88, { observedAt: new Date(noon - hour).toISOString() }) }));
  assert.match(h.cells("openai-current")[0], /70% /, "an older reading does not take its place");
  await h.pass(2 * hour + 1000);
  assert.equal(h.cells("openai-current")[0], `5 小时额度剩余 已重置，等新读数 上次 70% · ${seenAt}`);
  await h.packet(rows({ short: row("openai", "current", 300, 100) }));
  assert.match(h.cells("openai-current")[0], /^5 小时额度剩余 100% /);
});

test("quick look: a conflict names itself, a limit that is switched off drops its number", async t => {
  const h = await opened(t);
  await h.pass(minute);
  await h.packet(rows({ week: row("openai", "current", 10080, null, { state: "conflict" }), schoolWeek: row("anthropic", "school", 10080, null, { state: "inactive" }) }));
  assert.equal(h.cells("openai-current")[1], `7 天额度剩余 来源不一致 上次 46% · ${seenAt}`);
  assert.equal(h.cells("anthropic-school")[1], "7 天额度剩余 暂无读数");
});

test("quick look: another scope waits under the old numbers and never mixes them with its own", async t => {
  const h = await opened(t);
  await h.placeholder(2);
  assert.equal(h.cells("openai-current")[0], `5 小时额度剩余 上次 70% · ${seenAt} ${ends} 重置`);
  await h.packet([row("openai", "current", 10080, 12)], { scopeEpoch: 2 });
  assert.match(h.cells("openai-current")[1], /^7 天额度剩余 12% /);
  assert.equal(h.cells("openai-current")[0], "5 小时额度剩余 暂无读数");
  assert.equal(h.cells("anthropic-school")[1], "7 天额度剩余 暂无读数");
});

test("quick look: the stream brings the list of its own scope and never an older reading", async t => {
  const h = await opened(t), short = (percent, change) => rows({ short: row("openai", "current", 300, percent, change) });
  await h.pass(minute);
  h.stream(2, short(11));
  h.stream(1, short(12, { observedAt: iso(-2 * minute) }));
  await settle();
  assert.match(h.cells("openai-current")[0], /^5 小时额度剩余 70% /);
  h.stream(1, short(66));
  await settle();
  assert.match(h.cells("openai-current")[0], /^5 小时额度剩余 66% /);
  await h.packet(rows({ short: row("openai", "current", 300, 70, { observedAt: iso(-minute) }) }));
  assert.match(h.cells("openai-current")[0], /^5 小时额度剩余 66% /, "the packet was read before that");
  assert.match(h.cells("anthropic-school")[1], /^7 天额度剩余 71% /, "the other sources are not touched");
});

test("quick look: before the first answer it has no reading; today's count stays for the day", async t => {
  const h = look();
  t.after(() => h.close());
  assert.equal(h.cells("openai-current")[0], "5 小时额度剩余 暂无读数");
  await h.packet([]);
  const counted = h.today;
  assert.match(counted, /今天用了 120/);
  await h.pass(minute);
  await h.packet([], { deepSeekToday: null });
  assert.equal(h.today, counted, "with the time it was counted at");
  await h.pass(12 * hour);
  assert.match(h.today, /今日用量待核/, "a new day has no count yet");
});

// ------------------------------------------------------------ DeepSeek
class Node extends EventTarget {
  constructor(doc, tag = "div") {
    super();
    Object.assign(this, { ownerDocument: doc, tagName: tag, children: [], named: new Map(), attrs: new Map(), dataset: {}, hidden: false, clientWidth: 600,
      text: "", html: "", value: "", selectedOptions: [], style: { setProperty(name, value) { this[name] = String(value); } } });
  }
  classList = {
    contains: name => this.className.split(" ").includes(name),
    toggle: (name, on) => { this.className = [...new Set(this.className.split(" ").filter(one => one && one !== name)), ...(on ? [name] : [])].join(" "); },
    add: name => this.classList.toggle(name, true), remove: name => this.classList.toggle(name, false),
  };
  get className() { return this.getAttribute("class") ?? ""; }
  set className(name) { this.setAttribute("class", name); }
  get innerHTML() { return this.html; }
  set innerHTML(value) { this.replaceChildren(); this.html = String(value); }
  get textContent() { return this.text + plain(this.html) + this.children.map(child => child.textContent).join(""); }
  set textContent(value) { this.replaceChildren(); this.text = String(value); }
  get childElementCount() { return this.children.length + (this.html ? 1 : 0); }
  get lastElementChild() { return this.querySelector(":last-child"); }
  get previousElementSibling() { return this.parent?.children[this.parent.children.indexOf(this) - 1] ?? null; }
  getAttribute(name) { return this.attrs.get(name) ?? null; }
  setAttribute(name, value) { this.attrs.set(name, String(value)); }
  removeAttribute(name) { this.attrs.delete(name); }
  append(...nodes) { for (const node of nodes) { node.remove(); this.children.push(node); node.parent = this; } }
  remove() { if (this.parent) this.parent.children.splice(this.parent.children.indexOf(this), 1); this.parent = null; }
  replaceChildren(...nodes) { this.text = this.html = ""; for (const child of this.children) child.parent = null; this.children = []; this.append(...nodes); }
  querySelector(key) { return this.named.get(key) ?? this.named.set(key, new Node(this.ownerDocument, key)).get(key); }
  querySelectorAll(key) { return this.lists?.[key] ?? []; }
  contains() { return false; }
  getBoundingClientRect() { return { width: 600, height: 260, left: 0, top: 0 }; }
  all(name) { return [...((name.startsWith(".") ? this.classList.contains(name.slice(1)) : this.tagName === name) ? [this] : []), ...this.children.flatMap(node => node.all(name))]; }
  click(target) { this.dispatchEvent(Object.assign(new Event("click"), target && { detail: target })); }
  focus() {}
}

function deepSeek(tz = Intl.DateTimeFormat().resolvedOptions().timeZone) {
  const doc = { createElement: tag => new Node(doc, tag), createElementNS: (space, tag) => new Node(doc, tag) }, root = new Node(doc);
  const flow = (range, seconds) => `/api/v1/overview/token-flow?view=deepseek&range=${range}&bucketSeconds=${seconds}`;
  const entries = new Map(), headers = new Map(), outcomes = new Map(), asked = [];
  let seq = 0;
  const put = (route, poolScope, timeRange, value) => entries.set([route, poolScope, timeRange].join(), { key: { route, poolScope, timeRange }, value, asOf: iso(),
    provenance: "live", fence: { bootId: "B1", scopeEpoch: 1, snapshotSeq: ++seq } });
  const store = { canonicalTz: () => tz, header: path => headers.get(path) ?? null, outcome: path => outcomes.get(path) ?? null,
    query: ({ ns, poolScope, timeRange }) => [...entries.values()].filter(({ key }) => key.route === ns.route && key.poolScope === poolScope && (!timeRange || key.timeRange === timeRange)),
    request: path => new Promise(resolve => asked.push({ path, resolve })) };
  const view = createDeepSeekView(root, { store, format: { formatTokens, number } });
  const el = id => root.querySelector("#ds-" + id), period = i => el("periods").children[i];
  const words = key => key.replace("h", " 小时").replace("d", " 天");
  const curve = (count, size) => ({ buckets: [3, 2, 1].map(ago => ({ from: iso(-ago * size * 1000), to: iso((1 - ago) * size * 1000), exact: count === null ? null : count * ago, gap: null })) });
  return {
    view, el, asked, flow,
    // Everything the overview sends about DeepSeek: seven periods and the curve of the last hour.
    packet(count, change = {}) {
      for (const key of ["today", "yesterday", "48h", "7d", "30d", "90d", "all"]) {
        const exact = Object.hasOwn(change, key) ? change[key] : count;
        if (exact === undefined) entries.delete([bootstrap, "usage", key].join());
        else put(bootstrap, "usage", key, { period: key, exact, parts: [{ provider: "deepseek", exact, coverage: "complete",
          details: exact ? [{ channel: "O1", model: "Flash", exact, input: exact, cached: 0, output: 0, missing: change.missing?.[key] ?? 0 }] : [] }], from: change.from, heldUsage: change.held });
      }
      if (change.curve === undefined) put(bootstrap, "flow", "1h", curve(count, 60));
      else if (change.curve === false) put(bootstrap, "flow", "1h", curve(null, 60));
      headers.set(bootstrap, { refreshPending: false });
      outcomes.set(bootstrap, { status: "accepted" });
      view.render("store");
    },
    async answer(count, size, path = asked.at(-1).path) {
      put(path.split("?")[0], "flow", new URLSearchParams(path.split("?")[1]).get("range"), curve(count, size));
      headers.set(path, { refreshPending: false });
      outcomes.set(path, { status: "accepted" });
      asked.at(-1).resolve({ status: "accepted" });
      await settle();
    },
    async fails(path = asked.at(-1).path) { outcomes.set(path, { status: "failed" }); asked.at(-1).resolve({ status: "failed" }); await settle(); },
    fail() { outcomes.set(bootstrap, { status: "failed" }); view.render("store"); },
    // Another scope of the service: the store lets go of everything it was sent for the last one.
    scope() { entries.clear(); headers.clear(); outcomes.clear(); view.render("store"); },
    range(key) { el("chart").all("button").find(button => button.textContent === words(key)).click(); },
    counts: (indices = [0, 1, 2]) => indices.map(i => period(i).lastElementChild.textContent),
    title: i => period(i).title,
    get status() { return el("status").textContent; },
    get caption() { return el("range").textContent; },
    get line() { return el("chart").all("path").map(path => path.getAttribute("d")).filter(Boolean).join(); },
  };
}

test("DeepSeek: a period that an answer lacks keeps its last count with its time", () => {
  const h = deepSeek(), kept = `上次快照 ${hhmm(noon)} · 等新读数 · 今日已核用量`;
  h.view.activate();
  assert.deepEqual([h.counts(), h.status], [["—", "—", "—"], "等待读数"]);
  h.packet(4200);
  const [count] = h.counts();
  assert.match(count, /4,200/);
  assert.equal(h.status, "今日已核用量");
  mock.timers.tick(20000);
  for (const lack of [null, undefined]) {
    h.packet(4300, { today: lack });
    assert.equal(h.counts()[0], count);
    assert.match(h.counts()[1], /4,300/, "the others go on");
    assert.equal(h.status, kept);
    assert.match(h.title(0), new RegExp(hhmm(noon) + " 的读数$"));
    assert.match(h.el("detail").textContent, /Flash/, "so do the lines and models of that period");
  }
  h.fail();
  assert.equal(h.status, `上次快照 ${hhmm(noon)} · 刷新失败 · 今日已核用量`);
  assert.equal(h.counts()[0], count);
  h.packet(0);
  assert.deepEqual([h.counts()[0], h.status], ["0", "今日已核用量"], "a real zero is shown at once");
});

test("DeepSeek: every period says by itself how many of its calls lack a count", () => {
  const h = deepSeek(), lacking = i => h.el("periods").children[i].querySelector("span").textContent.trim();
  h.view.activate();
  h.packet(4200);
  assert.deepEqual([0, 1, 2].map(lacking), ["", "", ""]);
  h.packet(4200, { missing: { yesterday: 16, "48h": 16 } });
  assert.deepEqual([0, 1, 2].map(lacking), ["", "缺 16 条", "缺 16 条"], "also while today is chosen");
  assert.match(h.title(1), /16 条缺少完整计数/);
  assert.equal(h.status, "今日已核用量", "today itself lacks nothing");
  h.packet(4200);
  assert.equal(lacking(1), "");
});

test("DeepSeek: the next local day's packet moves the daily windows but keeps 48h and all", () => {
  const h = deepSeek("America/New_York"), daily = [0, 1, 3, 4, 5];
  h.view.activate();
  mock.timers.tick(12 * hour - 2 * minute); // 23:58 in New York
  h.packet(4200, { yesterday: 0, "7d": 4300, "30d": 4500, "90d": 4800, all: 4800 });
  mock.timers.tick(3 * minute);
  h.view.render("store");
  assert.deepEqual(h.counts(daily), ["—", "—", "4,300", "4,500", "4,800"], "still the previous packet");
  h.packet(null);
  assert.deepEqual(h.counts(daily), Array(5).fill("—"));
  assert.deepEqual(h.counts([2, 6]), ["4,200", "4,800"]);
  for (const i of [2, 6]) assert.match(h.title(i), /23:58 的读数$/);
  assert.doesNotMatch(h.status, /已核用量/);
});

test("DeepSeek: a reading follows a refresh but stays off the new range when the old curve was hovered while waiting", async () => {
  const h = deepSeek();
  h.view.activate();
  h.packet(100);
  const frame = h.el("chart").all(".ts-chart-frame")[0];
  const hover = () => frame.dispatchEvent(Object.assign(new Event("pointermove"), { pointerType: "mouse", clientX: 200 }));
  const reading = () => frame.getAttribute("aria-valuetext");
  hover();
  assert.match(reading(), /DeepSeek 200$/);
  h.packet(110);
  assert.match(reading(), /DeepSeek 220$/);
  h.range("6h");
  assert.equal(reading(), null);
  assert.match(h.caption, /显示上一范围/);
  assert.equal(h.el("chart").all("button").find(b => b.textContent === "6 小时").getAttribute("aria-pressed"), "true");
  hover();
  assert.match(reading(), /DeepSeek 220$/);
  await h.answer(7, 300);
  assert.equal(h.caption, "5 分钟一格");
  assert.equal(reading(), null);
  assert.equal(frame.all(".hover-crosshair")[0].classList.contains("visible"), false);
  assert.equal(h.el("chart").all(".ts-chart-readout")[0].textContent, "");
  hover();
  assert.match(reading(), /DeepSeek 14$/);
});

test("DeepSeek: the curve of the last range stays while another one is slow or fails", async () => {
  const h = deepSeek();
  h.view.activate();
  h.packet(100);
  const drawn = h.line;
  assert.ok(drawn);
  assert.equal(h.caption, "1 分钟一格");
  h.range("24h");
  for (const wait of [0, 20000]) {
    mock.timers.tick(wait);
    h.view.render("store");
    assert.equal(h.caption, `上次 ${hhmm(noon)} · 正在更新 · 显示上一范围`);
    assert.equal(h.line, drawn);
  }
  for (let i = 0; i < 3; i++) {
    await h.fails();
    assert.equal(h.caption, `上次 ${hhmm(noon)} · 刷新失败 · 显示上一范围`);
    assert.equal(h.line, drawn);
    assert.equal(h.el("retry").hidden, false);
    h.el("retry").click();
  }
  await h.answer(7, 900);
  assert.equal(h.caption, "15 分钟一格");
  assert.notEqual(h.line, drawn);
});

test("DeepSeek: neither an answer without counts nor another scope takes the curve away", async () => {
  const h = deepSeek();
  h.view.activate();
  h.packet(100);
  const drawn = h.line;
  mock.timers.tick(minute);
  h.packet(100, { curve: false });
  assert.equal(h.line, drawn);
  assert.equal(h.caption, `上次 ${hhmm(noon)} · 等新读数`);
  h.scope();
  assert.equal(h.line, drawn);
  assert.equal(h.caption, `上次 ${hhmm(noon)} · 更新中`);
  assert.match(h.counts()[0], /100/, "the counts of this computer have no account");
  h.packet(0);
  assert.notEqual(h.line, drawn, "a real zero is drawn at once");
  assert.equal(h.caption, "1 分钟一格");
});

test("DeepSeek: a curve that was never read says so", async () => {
  const h = deepSeek();
  h.view.activate();
  assert.match(h.el("chart").textContent, /正在读取 Token 流/);
  assert.equal(h.line, "");
  h.fail();
  assert.match(h.el("chart").textContent, /未能读取此时段/);
});

// The page on the store of providers.js. Every look begins with what the browser kept of the one before.
function deepSeekLooks(memory = new Map()) {
  const tz = Intl.DateTimeFormat().resolvedOptions().timeZone;
  let seq = 0;
  return () => {
    const doc = { createElement: tag => new Node(doc, tag), createElementNS: (space, tag) => new Node(doc, tag) }, root = new Node(doc), el = id => root.querySelector("#ds-" + id);
    let wire;
    const store = createSupplierStore({ navigationId: "test", fetchJson: async () => wire,
      storage: { getItem: key => memory.get(key) ?? null, setItem: (key, text) => { memory.set(key, text); } } });
    const view = createDeepSeekView(root, { store, format: { formatTokens, number } });
    store.subscribe("deepseek", ({ key }) => key.provider === "deepseek", () => view.render("store"));
    view.activate();
    return {
      view, store,
      async answers(part, change) {
        const midnight = new Date(Date.now()).setHours(0, 0, 0, 0), at = time => new Date(time).toISOString(), own = () => ({ provider: "deepseek", reasons: [], ...part });
        wire = { ...wirePacket(bootstrap, { at: Date.now(), snapshotSeq: ++seq, ...change }), tz };
        for (const row of wire.views.overview.usage) { row.exact += part.exact ?? 0; row.parts.push(own()); }
        wire.views.deepseek = { balances: [], quotaHistory: [], tokenFlow: [], models48h: [], reasons: [],
          usage: Object.entries({ today: 0, yesterday: 1, "7d": 6, "30d": 29, "90d": 89, "48h": null, all: null }).map(([period, days]) => ({ period,
            from: period === "all" ? null : at(period === "48h" ? Date.now() - 48 * hour : midnight - days * 24 * hour), to: at(period === "yesterday" ? midnight : Date.now()),
            exact: part.exact, openaiEstimatedDelta: null, coverage: part.coverage, reasons: [], parts: [own()] })) };
        assert.equal((await store.request(bootstrap, { force: true })).status, "accepted");
        await settle();
      },
      pick(i) { el("periods").children[i].click(); },
      // Everything a person reads there, without the curve.
      get page() {
        return { counts: el("periods").children.map(button => [button.lastElementChild.textContent, button.title]),
          lanes: el("routes").children.map(button => [button.querySelector("strong").textContent, button.querySelector("small").textContent, button.querySelector(".ds-flag").textContent, button.hidden, button.getAttribute("aria-label")]),
          ...Object.fromEntries(["status", "period", "selection", "distribution", "detail-label", "detail", "note"].map(id => [id, el(id).textContent])) };
      },
      close() { view.dispose(); store.dispose(); },
    };
  };
}
const flash = { channel: "O1", model: "Flash", missing: 0, fallbackTurns: 0 };
const counted = (exact, coverage = "complete") => ({ exact, coverage, details: exact ? [{ ...flash, exact, input: exact - 3200, cached: 3000, output: 200 }] : [] });
// The records of Claude cannot be read: the line is still known from T3, its count is not.
const uncounted = { exact: null, coverage: "unavailable", details: [{ ...flash, exact: null, input: null, cached: null, output: null, missing: 1 }] };

for (const [coverage, known, others] of [["complete", "今日已核用量", "0"], ["partial", "今日已核部分用量", "—"]]) test(`DeepSeek: a page that is opened again has the last count, its lines and its time, of a ${coverage} reading`, async () => {
  const { createUsageHold } = await import("../../src/TokenScope.App/wwwroot/usage-hold.js"), open = deepSeekLooks();
  let h = open();
  await h.answers(counted(4200, coverage));
  mock.timers.tick(2 * minute);
  await h.answers(uncounted);
  const left = h.page;
  assert.ok(left.counts.every(([count, title]) => count.includes("4,200") && title.endsWith(hhmm(noon) + " 的读数")), JSON.stringify(left));
  assert.equal(left.status, `上次快照 ${hhmm(noon)} · 等新读数 · ${known}`);
  assert.match(left.detail, /Flash 1,000 3,000 200 4,200$/);
  assert.match(left.lanes[0][0], /4,200/);
  assert.deepEqual(left.lanes.slice(1).map(([count]) => count), Array(5).fill(others), "a line that was not read is no zero");
  for (let i = 0; i < 2; i++) {
    h.close();
    mock.timers.tick(minute);
    h = open();
    assert.deepEqual(h.page, left, "before any answer");
  }
  // The service was started again. It says nothing yet, and then twice that it still cannot count.
  await h.answers({ exact: null, coverage: "unavailable", details: [] }, { bootId: "B2", coverage: "unavailable", refreshPending: true, refreshState: "refreshing" });
  assert.deepEqual(h.page, left);
  for (let i = 0; i < 2; i++) {
    mock.timers.tick(minute);
    await h.answers(uncounted, { bootId: "B2" });
    assert.deepEqual(h.page, left);
    const [row] = h.store.query({ provider: "all", poolScope: "usage", timeRange: "48h" }), [part] = createUsageHold(["deepseek"], () => true)("48h", row.asOf, row.value).parts;
    assert.deepEqual([part.exact, part.readAt, part.coverage], [4200, new Date(noon).toISOString(), "unavailable"], "the overview says what can be read now");
    h.close();
    h = open();
    assert.deepEqual(h.page, left);
  }
  await h.answers(counted(0), { bootId: "B2" });
  assert.ok(h.page.counts.every(([count, title]) => count === "0" && !/的读数/.test(title)), "a real zero is shown at once");
  assert.deepEqual([h.page.status, h.page.detail], ["今日已核用量", "今天还没用过 DeepSeek"]);
  h.close();
});

test("DeepSeek: a page that was away or is opened again has the latest reading, until its day ends", async () => {
  // What the page has drawn, what came while it was away, and how that one looks: its lines, and a line that it does not name.
  for (const [drawn, later, lines, other] of [[counted(0), counted(4500, "partial"), /Flash 1,300 3,000 200 4,500$/, "—"], [counted(4200, "partial"), counted(0), /^(?:今天还|这段时间)没用过 DeepSeek$/, "0"]]) {
    const open = deepSeekLooks(), read = hhmm(Date.now() + minute), shown = ([count, title]) => count.includes(number(later.exact)) && title.endsWith(read + " 的读数");
    let h = open();
    await h.answers(drawn);
    h.view.deactivate();
    for (const answer of [later, uncounted, uncounted]) { mock.timers.tick(minute); await h.answers(answer); }
    for (const again of [() => h.view.activate(), () => { h.close(); h = open(); }]) {
      again();
      assert.ok(h.page.counts.every(shown), JSON.stringify(h.page));
      assert.match(h.page.status, new RegExp("^上次快照 " + read + " · 等新读数"));
      assert.match(h.page.detail, lines);
      assert.equal(h.page.lanes[2][0], other);
    }
    // The next day: before any answer, after one that still has no count, and opened once more.
    h.close();
    mock.timers.tick(24 * hour);
    h = open();
    for (const [step, next] of [() => {}, () => h.answers(uncounted), () => { h.close(); h = open(); }].entries()) {
      await next();
      assert.deepEqual(h.page.counts.slice(0, 2).map(([count]) => count), ["—", "—"]);
      const windows = h.page.counts.slice(3, 6);
      if (!step) assert.ok(windows.every(shown), "no new packet yet");
      else {
        assert.deepEqual(windows.map(([count]) => count), ["—", "—", "—"]);
        h.pick(3);
        assert.equal(h.page.lanes[0][0], "—");
        assert.doesNotMatch(h.page.detail, /4,500|没用过 DeepSeek/);
      }
      h.pick(2);
      assert.ok(shown(h.page.counts[2]) && shown(h.page.counts[6]), JSON.stringify(h.page));
      assert.match(h.page.detail, lines);
      assert.equal(h.page.lanes[2][0], other);
    }
    h.close();
  }
});

test("DeepSeek: the count beside an answer is only used for its own days, supplier and lines", () => {
  const held = (ago, part) => ({ at: iso(-ago), exact: 4200, readAt: iso(-ago), delta: 900, parts: [{ provider: "deepseek", readAt: iso(-ago), ...counted(4200), ...part }] });
  const page = tz => { const h = deepSeek(tz); h.view.activate(); return h; };
  // In Shanghai it is one o'clock at night, and two hours ago was the day before.
  let h = page("Asia/Shanghai");
  h.packet(null, { held: held(2 * hour) });
  assert.deepEqual(h.counts().slice(0, 2), ["—", "—"]);
  assert.match(h.counts()[2], /4,200/);
  h.packet(null, { held: held(hour / 2) });
  assert.ok(h.counts().every(count => count.includes("4,200")));
  h.packet(4300);
  mock.timers.tick(minute);
  h.packet(null, { held: held(hour) });
  assert.ok(h.counts().every(count => count.includes("4,300")), "an older reading does not take its place");
  // The computer came from a zone whose day began earlier. What the page counted there is later, but of other hours.
  h = page();
  h.packet(4300, { from: iso(-17 * hour) });
  mock.timers.tick(minute);
  for (const beside of [undefined, held(hour)]) {
    h.packet(null, { from: iso(-12 * hour), held: beside });
    for (const count of h.counts([0, 1, 3, 4, 5])) assert.match(count, beside ? /4,200/ : /^—$/);
    for (const count of h.counts([2, 6])) assert.match(count, /4,300/);
  }
  h = page();
  h.packet(null, { held: held(hour, { provider: "openai" }) });
  assert.deepEqual(h.counts(), ["—", "—", "—"], "neither another supplier's count nor an estimate");
});

test("DeepSeek: a kept count of which nobody wrote down whether it was everything makes no other line a zero", async () => {
  const memory = new Map(), open = deepSeekLooks(memory);
  let h = open();
  await h.answers(counted(4200));
  mock.timers.tick(minute);
  await h.answers(uncounted);
  h.close();
  // As the version before this one left it.
  const [[name, text]] = memory, saved = JSON.parse(text), kept = saved.packets.flatMap(packet => packet.rows).flatMap(row => row.heldUsage?.parts ?? []);
  assert.ok(kept.length >= 7 && kept.every(part => part.coverage === "complete"));
  for (const part of kept) delete part.coverage;
  memory.set(name, JSON.stringify(saved));
  h = open();
  for (const next of [() => {}, () => h.answers(uncounted), () => { h.close(); h = open(); }]) {
    await next();
    assert.match(h.page.lanes[0][0], /4,200/);
    assert.deepEqual(h.page.lanes.slice(1).map(([count]) => count), Array(5).fill("—"));
    assert.equal(h.page.status, `上次快照 ${hhmm(noon)} · 等新读数 · 今日已核部分用量`);
  }
  await h.answers(counted(4300));
  assert.deepEqual([h.page.lanes[2][0], h.page.status], ["0", "今日已核用量"]);
  h.close();
});

// ------------------------------------------------------------ the T3 records
function t3(shelf) {
  const root = new Node({}), asked = { limits: [], usage: [] };
  const ranges = ["7d", "48h", "24h"].map(t3Range => Object.assign(new Node({}), { dataset: { t3Range } }));
  root.lists = { "[data-t3-range]": ranges };
  root.activeElement = null;
  globalThis.document = root;
  globalThis.Option = class { constructor(text, value) { Object.assign(this, { textContent: text, value, remove() {} }); } };
  const page = createT3Dashboard(root, path => new Promise((resolve, reject) => asked[path.endsWith("/limits") ? "limits" : "usage"].push({ path, resolve, reject })), shelf);
  const node = id => root.querySelector("#t3-" + id);
  return {
    page, root, node, asked,
    pick(t3Range) { root.querySelector(".t3-ranges").dispatchEvent(Object.defineProperty(new Event("click"), "target", { value: { closest: () => ({ dataset: { t3Range } }) } })); },
    pressed: () => ranges.filter(button => button.getAttribute("aria-pressed") === "true").map(button => button.dataset.t3Range).join(),
    async usage(range, totalTokens, request = asked.usage.at(-1)) {
      request.resolve({ supplier: "google", range, state: "ready", generatedAt: iso(), startsAt: iso(-48 * hour), endsAt: iso(), timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
        bucketMinutes: 60, totals: { totalTokens, turns: 2 }, timeline: [], coverage: { sourceStatus: "complete" }, sources: [],
        models: [{ provider: "antigravity", model: "gemini-4-neon", modelStatus: "observed", observedModels: ["gemini-4-neon"], turns: 2, totalTokens }] });
      await settle();
    },
    async fails(kind, status = 503) { asked[kind].at(-1).reject({ status }); await settle(); },
    async limits(instances, change = {}) {
      asked.limits.at(-1).resolve({ source: "t3-provider-cache", state: "ready", generatedAt: iso(), issues: [], instances, ...change });
      await settle();
      return plain(node("limit-readings").innerHTML);
    },
    again() { node("limit-refresh").click(); },
    get readings() { return plain(node("limit-readings").innerHTML); },
    get total() { return [node("total").textContent, node("interval").textContent.split(" · 显示上一范围")[0], node("notice").hidden ? "" : node("notice").textContent]; },
  };
}
const probe = (windows, change = {}) => ({ sourceName: "T3 A", instanceId: "ag", state: "ready", reason: null, checkedAt: iso(-minute), stale: false, windows, ...change });
const limit = (id, usedPercent, change = {}) => ({ id, label: id, group: "Gemini Models", windowDurationMins: id === "5h" ? 300 : 10080, usedPercent,
  resetsAt: iso(id === "5h" ? 2 * hour : 90 * hour), state: "observed", ...change });

// What the browser kept of the last look. `current` is false after a restart or a login change.
const browserShelf = (kept = {}, current = true) => ({ kept, last: name => name in kept ? structuredClone({ data: kept[name], at: 0, current }) : null,
  put(name, value) { kept[name] = JSON.parse(JSON.stringify(value)); } });

test("T3 records: on the Google page the table names its part, and beside it the total of the card above", async t => {
  const h = t3(() => null), row = () => h.node("model-list").innerHTML;
  t.after(() => h.page.setActive(false));
  const tell = (name, detail) => h.root.dispatchEvent(Object.assign(new Event(name), { detail }));
  const cards = (total, asOf = iso()) => tell("tokenscope:google-models", { asOf, models: [["gemini-4-neon", total], ["", 5]] });
  h.page.setActive(true, "google");
  assert.equal(h.node("model-title").textContent, "模型明细 · 仅 T3 主代理");
  await h.usage("48h", 4574);
  assert.doesNotMatch(row(), /上方合计/, "nothing is said before the cards are known");
  cards(8616);
  // A turn that began earlier counts here as a whole and above by its calls, so neither number is a part of the other.
  assert.match(plain(row()), /gemini-4-neon.*上方合计 8,616 · T3 主代理记录 4,574/);
  assert.doesNotMatch(row(), /其中/);
  assert.doesNotMatch(row(), /data-looked/);
  tell("tokenscope:google-model", { model: "gemini-4-neon" });
  assert.match(row(), /data-looked/);
  // Two readings of other times or of other ranges are not set beside each other.
  cards(8616, iso(-hour));
  assert.doesNotMatch(row(), /上方合计/, "the same number of another time");
  cards(8618);
  h.pick("7d");
  await h.usage("7d", 9999);
  assert.doesNotMatch(row(), /上方合计/);
  // The card counts 48 hours, so its link brings those. The range that was chosen is there again the next time.
  tell("tokenscope:google-model", { model: "gemini-4-neon" });
  assert.equal(h.pressed(), "48h");
  await h.usage("48h", 4574);
  assert.match(plain(row()), /上方合计 8,618 · T3 主代理记录 4,574/);
  h.page.setActive(false);
  h.page.setActive(true, "google");
  assert.equal(h.pressed(), "7d");
  assert.doesNotMatch(row(), /data-looked/);
  h.page.setActive(true, "openai");
  assert.equal(h.node("model-title").textContent, "模型明细");
});

test("T3 records: a page that is opened again begins with its last look, by its time, also after a restart", async t => {
  const first = browserShelf(), a = t3(() => first);
  a.page.setActive(true, "google");
  await a.usage("48h", 321);
  await a.limits([probe([limit("5h", 30), limit("7d", 60)])]);
  a.page.setActive(false);
  mock.timers.tick(2 * minute);
  for (const current of [true, false]) {
    const kept = browserShelf({ ...first.kept }, current), h = t3(() => kept);
    t.after(() => h.page.setActive(false));
    h.page.setActive(true, "google");
    assert.equal(h.total[0], "321", "before any answer");
    assert.match(h.readings, /剩 70\.00%[\s\S]*剩 40\.00%/);
    assert[current ? "doesNotMatch" : "match"](h.readings, /正在确认账户/);
    await h.usage("48h", 654);
    await h.limits([probe([limit("5h", 31), limit("7d", 61)])]);
    assert.equal(h.total[0], "654");
    assert.match(h.readings, /剩 69\.00%[\s\S]*剩 39\.00%/);
    assert.doesNotMatch(h.readings, /正在确认账户/);
  }
  // Another range or supplier is not given these numbers.
  const other = t3(() => browserShelf(first.kept));
  other.page.setActive(true, "openai");
  assert.match(other.total[0], /正在读取/);
  other.page.setActive(false);
});

test("T3 records: an answer that comes after the page was left is what the next look begins with, and replaces no newer one", async t => {
  const kept = browserShelf(), h = t3(() => kept);
  t.after(() => h.page.setActive(false));
  h.page.setActive(true, "google");
  const late = h.asked.usage.at(-1);
  h.page.setActive(false);
  await h.usage("48h", 321, late);
  assert.match(h.total[0], /正在读取/, "the hidden page is not drawn");
  h.page.setActive(true, "google");
  assert.equal(h.total[0], "321");
  const older = h.asked.usage.at(-1), at = Date.now();
  mock.timers.tick(minute);
  h.page.setActive(false);
  h.page.setActive(true, "google");
  await h.usage("48h", 654);
  mock.timers.setTime(at);
  await h.usage("48h", 555, older);
  assert.equal(h.total[0], "654");
  assert.equal(kept.kept["t3-usage:google"].result.totals.totalTokens, 654);
});

test("T3 records: what another version left and cannot be drawn gives way to new answers", async t => {
  const first = browserShelf(), a = t3(() => first);
  a.page.setActive(true, "google");
  await a.usage("48h", 321);
  await a.limits([probe([limit("5h", 30)])]);
  a.page.setActive(false);
  delete first.kept["t3-usage:google"].result.coverage;
  first.kept["t3-limits"].instances = [null];
  const h = t3(() => first);
  t.after(() => h.page.setActive(false));
  h.page.setActive(true, "google");
  assert.match(h.total[0], /正在读取/);
  assert.match(h.node("limit-readings").textContent, /正在读取/);
  await h.usage("48h", 654);
  await h.limits([probe([limit("5h", 31)])]);
  assert.equal(h.total[0], "654");
  assert.match(h.readings, /剩 69\.00%/);
});

test("T3 records: another range keeps the numbers of the last one, by its name", async t => {
  const h = t3();
  t.after(() => h.page.setActive(false));
  h.page.setActive(true, "google");
  assert.match(h.total[0], /正在读取/);
  await h.usage("48h", 321);
  assert.equal(h.total[0], "321");
  assert.doesNotMatch(h.node("interval").textContent, /显示上一范围/);
  const models = h.node("model-list").innerHTML;
  assert.match(models, /321/);
  h.pick("24h");
  assert.equal(h.pressed(), "24h", "the chosen range is marked at once");
  for (const wait of [0, 20000]) {
    mock.timers.tick(wait);
    assert.deepEqual(h.total.slice(0, 2), ["321", "正在更新"]);
    assert.equal(h.node("model-list").innerHTML, models);
    assert.match(h.node("model-scope").textContent, /^近 48 小时 · /);
  }
  for (let i = 0; i < 3; i++) {
    await h.fails("usage");
    assert.deepEqual(h.total.slice(0, 2), ["321", "刷新失败"]);
    assert.match(h.total[2], /503.*仍显示近 48 小时 · 上次成功/);
    assert.equal(h.node("model-list").innerHTML, models);
    h.node("refresh").click();
  }
  const slow = h.asked.usage.at(-1);
  h.pick("7d");
  await h.usage("24h", 5, slow);
  assert.deepEqual(h.total.slice(0, 1), ["321"], "a late answer for a range that is no longer chosen is not drawn");
  await h.usage("7d", 0);
  assert.equal(h.total[0], "0", "a real zero is shown at once");
  assert.doesNotMatch(h.node("interval").textContent, /显示上一范围/);
  assert.match(h.node("model-scope").textContent, /^近 7 天 · /);
  h.pick("48h");
  assert.equal(h.total[0], "321", "a range that was read before is back at once");
});

test("T3 records: a service that is still starting is asked again within seconds, one that keeps failing less and less often", async t => {
  const h = t3(), asks = () => [h.asked.usage.length, h.asked.limits.length], fail = async () => { await h.fails("usage"); await h.fails("limits"); };
  t.after(() => h.page.setActive(false));
  h.page.setActive(true, "google");
  await fail();
  assert.deepEqual(asks(), [1, 1]);
  mock.timers.tick(3000);
  assert.deepEqual(asks(), [2, 2], "three seconds after the first failure");
  await h.usage("48h", 321);
  await h.limits([probe([limit("5h", 29), limit("week", 10)])]);
  assert.equal(h.total[0], "321");
  mock.timers.tick(29000);
  assert.deepEqual(asks(), [2, 2], "an answer is good for half a minute");
  mock.timers.tick(1000);
  assert.deepEqual(asks(), [3, 3]);
  let failures = 0;
  for (const start = Date.now(); Date.now() - start < 10 * minute;) { await fail(); failures++; const before = asks()[0]; while (asks()[0] === before) mock.timers.tick(500); }
  assert.ok(failures <= 25, failures + " requests in ten minutes");
});

test("T3 limits: one look without readings keeps the last ones with their time and the reason", async t => {
  const h = t3();
  t.after(() => h.page.setActive(false));
  h.page.setActive(true, "google");
  assert.match(h.readings, /^$|正在读取/);
  let text = await h.limits([probe([], { state: "unavailable", reason: "not_probed", checkedAt: null })], { state: "unavailable" });
  assert.match(text, /T3 尚未探测额度/);
  assert.doesNotMatch(text, /%/, "nothing is invented");
  h.again();
  text = await h.limits([probe([limit("5h", 29), limit("week", 0)])]);
  assert.match(text, /5 小时 剩 71\.00% 已用 29\.00%.*7 天 剩 100% 已用 0%/);
  const checked = noon - minute;
  for (const reason of ["probe_failed", "no_windows", "not_ready", "cache_missing"]) {
    mock.timers.tick(minute);
    h.again();
    text = await h.limits([probe([], { state: "unavailable", reason, checkedAt: null })], { state: "unavailable" });
    assert.match(text, /上次已知 · .*5 小时 上次探测 · .*剩 71\.00%.*7 天 上次探测 · .*剩 100%/, reason);
    assert.ok(text.includes(hhmm(checked)), text);
  }
  h.again();
  text = await h.limits([], { state: "unavailable", issues: [{ sourceName: "T3 A", reason: "settings_unreadable" }] });
  assert.match(text, /上次已知 · 无法读取 T3 配置.*剩 71\.00%/);
  for (let i = 0; i < 3; i++) { h.again(); await h.fails("limits"); assert.match(h.readings, /503.*保留上次读数.*剩 71\.00%/); }
  h.again();
  text = await h.limits([probe([limit("5h", 40), limit("week", null, { state: "missing" })], { state: "partial" })], { state: "partial" });
  assert.match(text, /5 小时 剩 60\.00%.*7 天 上次探测 · .*剩 100%/, "one window without a percentage keeps its last one");
  h.again();
  text = await h.limits([probe([], { state: "unavailable", reason: "disabled", checkedAt: null })], { state: "unavailable" });
  assert.match(text, /实例已停用/);
  assert.doesNotMatch(text, /%/, "an instance that was switched off is a change");
});

test("T3 limits: when the service begins anew they are the last ones until the cache has been read again, at once", async t => {
  const h = t3();
  t.after(() => h.page.setActive(false));
  h.page.setActive(true, "google");
  h.page.anew();
  assert.equal(h.asked.limits.length, 1, "nothing is on screen yet, and the first request is under way");
  await h.limits([probe([limit("5h", 29), limit("week", 10)])]);
  h.page.anew();
  assert.equal(h.asked.limits.length, 2);
  const old = /正在确认账户.*5 小时 上次探测 · .*剩 71\.00%.*7 天 上次探测 · .*剩 90\.00%/;
  assert.match(h.readings, old);
  let text = await h.limits([probe([limit("5h", 3), limit("week", 4)])]);
  assert.match(text, /5 小时 剩 97\.00% .*7 天 剩 96\.00%/);
  assert.doesNotMatch(text, /确认账户|上次探测|71|90\.00/);
  h.page.setActive(false);
  h.page.anew();
  assert.equal(h.asked.limits.length, 2, "another page is open");
  h.page.setActive(true, "google");
  assert.match(h.readings, /正在确认账户.*剩 97\.00%/);
  text = await h.limits([probe([limit("5h", 50), limit("week", 60)])]);
  assert.doesNotMatch(text, /确认账户|上次探测|97/);
});

test("T3 limits: after a reset the old percentage is only the one before it", async t => {
  const h = t3();
  t.after(() => h.page.setActive(false));
  h.page.setActive(true, "google");
  await h.limits([probe([limit("5h", 29), limit("week", 10)])]);
  mock.timers.tick(2 * hour + 1000);
  await settle();
  assert.match(h.readings, /5 小时 · 已重置，等新读数 .*重置前余 71\.00%.*7 天 上次探测 · .*剩 90\.00%/);
  h.again();
  const text = await h.limits([probe([limit("5h", 0), limit("week", 10)])]);
  assert.match(text, /5 小时 剩 100% 已用 0%/);
  assert.doesNotMatch(text, /重置前/);
});

test("T3 limits: Session and Weekly are Gemini's by the id of their window, never by the word alone", async t => {
  const h = t3();
  t.after(() => h.page.setActive(false));
  h.page.setActive(true, "google");
  const bare = (id, label, used) => limit(id, used, { label, group: null, windowDurationMins: /5h$/.test(id) ? 300 : 10080 });
  await h.limits([probe([bare("gemini-5h", "Session", 1), bare("gemini-weekly", "Weekly", 93), bare("3p-5h", "Claude and GPT session", 0), bare("3p-weekly", "Claude and GPT weekly", 2)])]);
  assert.match(h.readings, /Gemini 5 小时 剩 99\.00%.* 7 天 剩 7\.00%.*Claude\/GPT 5 小时 剩 100%.* 7 天 剩 98\.00%/);
  h.again();
  await h.limits([probe([bare("other-5h", "Session", 1)])]);
  assert.match(h.readings, /Session 5 小时 剩 99\.00%/);
  assert.doesNotMatch(h.readings, /Gemini/);
});
