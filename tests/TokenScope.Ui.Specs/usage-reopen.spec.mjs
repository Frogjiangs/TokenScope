import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { Page, Service, hour, minute, readStrip, readUsageTable, rewind, start, suppliers, wait, words, www } from "../review-r39/sim.mjs";
import { CustomEvent, Document, Target } from "../review-rv2/dom.mjs";
import { createDeepSeekView } from "../../src/TokenScope.App/wwwroot/deepseek.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";

process.env.TZ = "UTC";
globalThis.window = { location: { protocol: "http:" } }; // Enable the page's range cache.
const html = readFileSync(www + "/index.html", "utf8");
const full = { openai: 101, anthropic: 13, google: 28, deepseek: 4200 };
const zero = { openai: 0, anthropic: 0, google: 0, deepseek: 0 };
const model = { openai: "m", anthropic: "claude", google: "gemini-4-neon", deepseek: "DeepSeek V4.1 Flash 1214" };
const member = { google: [{ scopeKey: "g", historyRef: "a".repeat(32), slot: null }] };
const withdrawn = { google: [], epoch: 2 };

// Add the per-supplier panels, moving 48h window and O1 breakdown of OverviewUsageProjector.
class Ledger extends Service {
  // Tabs can receive the very same publication, even after reopening.
  bootstrap() { return structuredClone(this.answer); }
  publish(members) {
    const answer = super.bootstrap(), { packet, empty } = answer, { views } = packet;
    const { overview } = views;
    if (!empty) packet.coverage = "partial";
    packet.historyMembers = { anthropic: null, google: members };
    overview.quotaHistory = this.empty().lines;
    const line = overview.quotaHistory.find(r => r.provider === "google");
    if (members?.length) Object.assign(line, { scopeKey: members[0].scopeKey, poolKey: "week",
      pool: { groupName: "Gemini Models", windowSeconds: 604800 }, reasons: [],
      points: [{ at: new Date(start - hour).toISOString(), usedPercent: 30,
        resetAt: new Date(start + 48 * hour).toISOString(), gap: null }] });
    views.google.quotaHistory = [line];
    for (const row of overview.usage) {
      if (row.period === "48h") row.from = new Date(Date.now() - 48 * hour).toISOString();
      const [openai, , google, ds] = row.parts;
      row.openaiEstimatedDelta = openai.exact === null ? null : openai.exact ? 5 : 0;
      // In this ledger Google has only T3 turns. A missing T3 read leaves the other native counts partial.
      if (google.exact === null) for (const part of row.parts) {
        if (part.exact !== null) part.coverage = "partial";
      }
      ds.details = ds.exact ? [{ channel: "O1", model: model.deepseek, exact: ds.exact,
        input: 1000, cached: 3000, output: 200, missing: 0, fallbackTurns: 0 }] : [];
    }
    overview.models48h = overview.usage.find(r => r.period === "48h").parts.filter(p => p.exact > 0)
      .map(({ provider, exact }) => ({ provider, model: this.models[provider], exact, reasons: [] }));
    views.deepseek = { balances: [], quotaHistory: [], tokenFlow: [], reasons: [] };
    for (const provider of suppliers) {
      views[provider].models48h = overview.models48h.filter(m => m.provider === provider);
      views[provider].usage = overview.usage.map(row => {
        const part = row.parts.find(p => p.provider === provider);
        return { ...row, parts: [part], exact: part.exact, coverage: part.coverage, reasons: part.reasons,
          openaiEstimatedDelta: provider === "openai" ? row.openaiEstimatedDelta : null };
      });
    }
    this.answer = answer;
  }
  scheme() {
    const answer = super.scheme();
    for (const [i, account] of answer.packet.accounts.entries()) {
      account.historyRef = (i ? "c" : "b").repeat(32);
      account.accountKey = account.historyRef.slice(0, 16);
    }
    return answer;
  }
}

async function opened(t, other) {
  if (!other) rewind();
  const { service = new Ledger(), memory = new Map() } = other ?? {};
  let page, doc;
  function close() { page?.close(); page = null; }
  async function repeat() { assert.equal(await page.boot(), "accepted"); }
  async function reopen() {
    close();
    page = new Page(service, memory);
    await page.open();
    assert.ok(!page.givenUp);
    doc = new Document(html);
    doc.defaultView = Object.assign(new Target(), { CustomEvent });
    const view = page.views.deepseek = createDeepSeekView(doc.getElementById("deepseek-view"),
      { store: page.store, format: { formatTokens: String, number: String } });
    page.store.subscribe("deepseek", ({ key }) => key.provider === "deepseek", () => view.render("store"));
  }
  t.after(close);
  await reopen();
  return {
    reopen, close, repeat,
    get page() { return page; },
    // Omit a supplier for a missing read. With no counts, let Service send its empty first reply.
    async send(at, counts, { restart = false, models = model, google = null, epoch = 1 } = {}) {
      await wait(start + at * minute - Date.now());
      if (restart || !counts) Object.assign(service, { boot: service.boot + "x", seq: 0, snap: null });
      service.epoch = epoch;
      service.rev++;
      if (counts) {
        service.days.clear();
        service.ledgerless = new Set(suppliers.filter(p => !Object.hasOwn(counts, p)));
        for (const [provider, exact] of Object.entries(counts)) service.count(provider, exact);
        service.models = models;
        service.rebuild();
      }
      service.publish(google);
      await repeat();
    },
    google(expected) {
      const points = rows => rows.filter(r => r.provider === "google").flatMap(r => r.points.map(p => p.usedPercent));
      assert.deepEqual([points(page.ctx.panel.history), points(page.ctx.rangeState.quotaData)], [expected, expected]);
    },
    async deepSeek() {
      page.views.deepseek.activate();
      await page.look("deepseek");
      return doc;
    },
    totals(total = 4342, parts = full, estimate = 5) {
      const today = readStrip(page.strip()).find(row => row.period === "today");
      assert.deepEqual([today.total, today.parts], [total, parts]);
      const recent = page.ctx.panel.usage.find(row => row.period === "48h");
      assert.deepEqual([recent.exact, recent.parts.map(p => p.exact), recent.openaiEstimatedDelta],
        [total, suppliers.map(p => parts[p]), estimate]);
      const todayRow = page.table("ov-breakdown").split("<tbody>")[1].split("</tr>")[0];
      assert.ok(words(todayRow).includes(`估算差额 ${estimate}（不计入）`));
    },
    models(expected) {
      const rows = new Document(page.table("ov-models48h")).querySelectorAll("tbody tr");
      assert.deepEqual(rows.map(row => words(row.innerHTML)).sort(), expected.toSorted());
    },
  };
}

function checkO1(doc) {
  const today = doc.querySelector("#ds-periods strong").textContent;
  const time = doc.getElementById("ds-status").textContent.match(/\d\d:\d\d/)?.[0];
  const lanes = doc.querySelectorAll("#ds-routes strong").slice(0, 5).map(el => el.textContent);
  assert.deepEqual({ today, time, lanes }, { today: "4200", time: "12:01", lanes: ["4200", "0", "0", "0", "0"] });
  assert.equal(words(doc.querySelector("#ds-detail tbody").innerHTML), "O1 DeepSeek V4.1 Flash 1214 1000 3000 200 4200");
}

async function restarted(t, options) {
  const h = await opened(t);
  await h.send(0, zero, options);
  assert.equal((await h.deepSeek()).querySelector("#ds-periods strong").textContent, "0");
  h.page.views.deepseek.deactivate();
  await h.page.look("overview");
  await h.page.show(true);
  await h.page.show(false);
  assert.ok(h.page.memory.has("tokenscope-glance-v1"));
  await h.send(1, full, options);
  h.totals();
  await h.send(2, null);
  h.totals();
  return h;
}

test("switching to DeepSeek during the empty first reply shows the later O1 count and its time", async t => {
  const h = await restarted(t);
  checkO1(await h.deepSeek());
});

test("an empty first reply alone cannot overwrite the readings restored on open", async t => {
  const h = await opened(t);
  await h.send(1, full);
  await h.reopen();
  h.totals();
  await h.send(2, null);
  await checkSaved(h);
});

async function checkSaved(h, points = []) {
  await h.reopen();
  h.google(points);
  h.totals();
  checkO1(await h.deepSeek());
}

async function tabs(t, { prior = zero, before, after = before } = {}) {
  const old = await opened(t), fresh = await opened(t, old.page);
  await old.send(0, prior, before);
  if (before) {
    await fresh.repeat();
    old.google([30]);
    fresh.google([30]);
  }
  await fresh.send(1, full, after);
  fresh.totals();
  return { old, fresh };
}

test("new Claude slot checks after a restart cannot replace another tab's saved usage", async t => {
  const { old, fresh } = await tabs(t);
  fresh.close();
  await old.send(2, null);
  assert.equal(await old.page.scheme(), "accepted");
  await checkSaved(old);
});

test("a blank restart in the older tab cannot block the other tab's Google withdrawal", async t => {
  const { old, fresh } = await tabs(t, { before: member, after: withdrawn });
  fresh.google([]);
  await old.send(2, null);
  old.close();
  await checkSaved(fresh);
});

test("a later native observation in the older tab cannot replace newer overview usage", async t => {
  const { old, fresh } = await tabs(t);
  assert.equal(await old.page.observations(), "accepted");
  fresh.close();
  await checkSaved(old);
});

// Nothing of the two copies is put together. The later overview stays whole, and the first answer takes the departed line away.
for (const first of ["old", "fresh"]) {
  test(`two tabs leave the copy with the later overview when the ${first} one closes first`, async t => {
    const h = await tabs(t, { prior: { ...zero, google: 7 }, before: member });
    await h.old.send(2, null, withdrawn);
    h.old.google([]);
    h[first].close();
    const last = h[first === "old" ? "fresh" : "old"];
    await checkSaved(last, [30]);
    await last.repeat();
    last.google([]);
    last.totals();
  });
}

test("replaying the same overview after reopening does not write the glance twice", async t => {
  const h = await opened(t), writes = t.mock.method(h.page.memory, "set");
  await h.send(1, full, member);
  await h.repeat();
  await h.page.show(true);
  await h.page.show(false);
  await h.repeat();
  await h.reopen();
  h.totals();
  await h.repeat();
  await checkSaved(h, [30]);
  assert.equal(writes.mock.calls.filter(call => call.arguments[0] === "tokenscope-glance-v1").length, 1);
});

const seven = { ...zero, google: 7 };

async function prewarmed(t) {
  const h = await opened(t);
  h.page.service.publish(null); // The first empty grid was published before either tab asked.
  return h;
}

for (const closing of ["native", "overview"]) {
  test(`a later empty Google observation cannot supersede this boot's measurements, closing ${closing} first`, async t => {
    const old = await prewarmed(t), fresh = await opened(t, old.page);
    const { service } = old.page;
    service.claudeBroken = true;
    await old.send(0, seven);
    await fresh.repeat();
    await old.send(0.99, null);
    const pending = old.page.store.request("/api/v1/t3/antigravity/observations");
    await old.page.flush();
    await fresh.send(1, full);
    fresh.totals();
    old.page.transport.pop().resolve({ ...service.observations().packet, instances: [], coverage: "unavailable", reasons: ["no_cache"] });
    assert.equal((await pending).status, "accepted");
    await old.page.flush();
    old.totals(7, seven, 0);
    const [a, b] = closing === "native" ? [old, fresh] : [fresh, old];
    a.close();
    await checkSaved(b);
  });
}

const first = ["OpenAI · m 101", "Anthropic · claude 13", "Google · gemini-4-neon 28", "DeepSeek · DeepSeek V4.1 Flash 1214 4200"];
for (const [source, missing] of [["Codex", ["openai"]], ["Claude", ["anthropic", "deepseek"]], ["T3", ["google"]]]) {
  test(`48h models and original times survive reopening without ${source}`, async t => {
    const h = await opened(t);
    await h.send(1, full);
    h.models(first.map(row => row + " 已核"));
    const available = Object.fromEntries(Object.entries(full).filter(([p]) => !missing.includes(p)));
    const restart = source === "T3";
    await h.send(restart ? 4 : 2, available, { restart });
    const expected = first.map((row, i) => row + (missing.includes(suppliers[i]) ? " 12:01 的读数" : " 已核"));
    const check = () => {
      h.totals();
      const recent = readUsageTable(h.page.table("ov-breakdown")).find(row => row.place.includes("近 48 小时"));
      assert.deepEqual(recent.parts, suppliers.map(p => full[p] + (missing.includes(p) ? "（12:01）" : "")));
      h.models(expected);
    };
    check();
    await h.reopen();
    check();
  });
}

test("a partial recovery replaces only its own models and zero, once, through another missing read", async t => {
  const h = await restarted(t);
  await h.send(4, { openai: 101 });
  h.totals();
  await h.send(5, { openai: 0, google: 31 }, { models: { ...model, google: "gemini-4-neon-high" } });
  const check = google => {
    h.totals(4244, { ...full, openai: 0, google: 31 }, 0);
    h.models([first[1] + " 12:01 的读数", "Google · gemini-4-neon-high 31 " + google, first[3] + " 12:01 的读数"]);
  };
  check("已核");
  await h.send(6, { openai: 0 }, { restart: true });
  check("12:05 的读数");
  await h.reopen();
  check("12:05 的读数");
  checkO1(await h.deepSeek());
});

const { createShelf } = await import("../../src/TokenScope.App/wwwroot/last-replies.js");
const { createVariantOrchestrator, parseVariantConfig } = await import("../../src/TokenScope.App/wwwroot/variant-loader.js");
const { bootstrap: bootstrapRoute, observations: observationsRoute, scheme: schemeRoute, wirePacket } = await import("./supplier-store.spec.mjs");

const overviewRoute = bootstrapRoute + "?tz=UTC";
const isoAt = at => new Date(at).toISOString();
const settleTicks = async () => { for (let i = 0; i < 3; i++) await new Promise(done => setImmediate(done)); };
const isClaude = place => place === "school" || place === "personal";
const isGoogle = place => place.startsWith("google");
const providerOf = place => isClaude(place) ? "anthropic" : isGoogle(place) ? "google" : place;
const stubElement = () => ({ dataset: {}, innerHTML: "", setAttribute() {}, removeAttribute() {}, append() {}, querySelector: stubElement, cloneNode: stubElement });
const usedByProvider = (rows, provider) => rows.filter(r => r.provider === provider).flatMap(r => r.points.at(-1)?.usedPercent ?? []).sort((a, b) => a - b);
const seenProvider = (page, provider) => [usedByProvider(page.context().panel.history, provider), usedByProvider(page.rows(), provider)];

class QuotaService {
  boot = 1; epoch = 1; seq = 0; rev = 1; at = Date.parse("2026-12-13T19:00:00Z"); figures = [];
  people = { openai: { who: "o", used: 30 }, school: { who: "s", used: 5 }, personal: { who: "a", used: 80 }, google: { who: "g", used: 10 } };
  constructor(people = {}) { this.sign(people); this.read(); }
  name(place, { who, where = "home" }) {
    return place === "openai" ? "series" : isGoogle(place) ? [who, this.boot, this.epoch].join(".") : who + "." + where;
  }
  sign(people) { for (const [place, person] of Object.entries(people)) person ? this.people[place] = person : delete this.people[place]; }
  read() {
    this.at += 5000;
    ++this.rev;
    const entries = Object.entries(this.people);
    this.members = { anthropic: [], google: [] };
    for (const [place, person] of entries) {
      if (!isClaude(place) && !isGoogle(place)) continue;
      this.members[providerOf(place)].push({ scopeKey: this.name(place, person), slot: isClaude(place) ? place : null,
        historyRef: "member-" + this.boot + "-" + person.who });
    }
    this.lines = entries.map(([place, person]) => ({ place, name: this.name(place, person), used: person.used }));
    this.figures = entries.filter(([, person]) => !person.silent).map(([place, { who, used }]) => ({
      place, id: isClaude(place) ? `claude.${place}.7d` : isGoogle(place) ? place + ".gemini.7d" : "openai.7d",
      provider: providerOf(place), slot: isClaude(place) ? place : isGoogle(place) ? "gemini" : "current", ...(isClaude(place) && { account: who }),
      minutes: 10080, source: "official", left: 100 - (used ?? 1), readAt: isoAt(this.at), staleAt: isoAt(this.at + hour / 4),
      resetsAt: isoAt(this.at + 48 * hour), hold: null,
    }));
    this.state = { coverage: "partial", refreshState: "ready", refreshPending: false };
  }
  restart({ forgets = false } = {}) {
    this.at += 5000;
    ++this.boot;
    this.epoch = this.rev = 1;
    this.seq = 0;
    this.lines = [];
    this.members = { anthropic: null, google: null };
    this.figures = forgets ? [] : this.figures.map(figure => ({ ...figure, hold: "unconfirmed" }));
    this.state = { coverage: "unavailable", refreshState: "refreshing", refreshPending: true };
  }
  history(days) {
    return ["openai", "anthropic", "google"].flatMap(provider => {
      const rows = this.lines.filter(({ place, used }) => used != null && providerOf(place) === provider);
      return rows.length ? rows.map(({ place, name, used }) => ({ provider, scopeKey: name, poolKey: "week", reasons: [],
        points: [days * 20, 1].map(ago => ({ at: isoAt(this.at - ago * hour), usedPercent: used, resetAt: isoAt(this.at + 48 * hour), gap: null })),
        pool: isClaude(place) ? { slot: place, scope: "weekly_all" } : { groupName: "Gemini Models", windowSeconds: 604800 } }))
        : [{ provider, scopeKey: null, poolKey: null, points: [], reasons: ["no_history"] }];
    });
  }
  packet(path) {
    const { boot, epoch, rev } = this;
    const packet = wirePacket(path, { at: this.at, bootId: "B" + boot, scopeEpoch: epoch, snapshotSeq: ++this.seq, validUntil: null,
      inputRevisions: { codex: rev, claude: rev, t3: rev, ag: rev, backfill: 0 }, ...this.state });
    if (packet.quotaHistory) packet.quotaHistory = this.history(packet.days);
    if (packet.views || packet.quotaHistory) packet.historyMembers = structuredClone(this.members);
    for (const [view, panel] of Object.entries(packet.views ?? {}))
      Object.assign(panel, { balances: [], quotaHistory: this.history(1).filter(line => view === "overview" || line.provider === view) });
    const firstGoogle = this.figures.find(({ place }) => isGoogle(place))?.place;
    if (packet.views && this.figures.length)
      packet.quota = this.figures.map(({ place, ...figure }) => place === firstGoogle ? { ...figure, id: "google.gemini.7d" } : figure);
    if (packet.accounts) packet.accounts = ["school", "personal"].map(slot => {
      const person = this.people[slot];
      return { slot, scopeKey: person ? this.name(slot, person) : null, state: person ? "ready" : "missing", reasons: [],
        exact48h: person?.used ?? null, partial48h: false, historyTruncated: false, bottlenecks: [], pools: [], history: [], flow: [], models48h: [] };
    });
    if (packet.instances) packet.instances = this.lines.filter(({ place }) => isGoogle(place))
      .map(({ name }) => ({ ...packet.instances[0], instanceKey: name }));
    return packet;
  }
  blank() {
    const emit = this.packet.bind(this);
    this.packet = path => {
      const w = emit(path);
      if (!w.views) return w;
      Object.assign(w, { coverage: "unavailable", refreshPending: true, refreshState: "refreshing",
        historyMembers: { anthropic: null, google: null } });
      for (const key in w.recordedThroughBySource) w.recordedThroughBySource[key] = null;
      for (const panel of Object.values(w.views)) {
        panel.models48h = [];
        panel.quotaHistory = [];
        for (const series of panel.tokenFlow) for (const bucket of series.buckets)
          Object.assign(bucket, { exact: null, openaiEstimatedDelta: null, gap: "no_coverage" });
        for (const row of panel.usage) {
          Object.assign(row, { exact: null, openaiEstimatedDelta: null, coverage: "unavailable" });
          for (const part of row.parts)
            Object.assign(part, { exact: null, nativeExact: null, t3Unique: null, coverage: "unavailable" });
        }
      }
      return w;
    };
    return () => { this.packet = emit; };
  }
}

async function openQuotaPage(t, service, memory) {
  const storage = { getItem: key => memory.get(key) ?? null, setItem: (key, value) => memory.set(key, value) }, asked = [];
  const store = createSupplierStore({ now: () => service.at, navigationId: "owner", storage, includeQuickLook: true,
    schedule: { timeout: () => 0, cancel() {} }, fetchJson: async path => service.packet(path) });
  const lastReplies = createShelf({ storage, owner: () => store.fence() }), kept = lastReplies.last("quota")?.data;
  if (kept) store.figures.recall(kept);
  store.figures.subscribe(() => lastReplies.put("quota", store.figures.all()));
  let ctx, closed = false;
  const slot = (root, context) => { ctx = context; return { dispose() {} }; };
  const document = { head: stubElement(), documentElement: stubElement(), getElementById: stubElement, defaultView: {} };
  const view = (await createVariantOrchestrator({ document, store, lastReplies, shell: {}, accountLabels: {}, format: { localZone: () => "Etc/UTC" },
    config: parseVariantConfig("?variant=v3&preview=0"),
    api: path => new Promise((resolve, reject) => asked.push({ answer: () => resolve(service.packet(path)), fail: () => reject(new Error("offline")) })),
    importModule: async path => path === "./shared-charts-ui.js" ? { createSyncCrosshairBus: () => ({}) }
      : path === "./overview-dashboard.js" ? { createOverviewView: () => ({ render() {}, dispose() {} }) }
      : { slots: { heroModels: slot, usageSummary: slot, quotaHistoryChart: slot, tokenFlowChart: slot } },
  }).loadView("overview"))(stubElement());
  view.render("mount");
  store.subscribe("overview", () => true, () => view.render("store"));
  const page = {
    ask: async path => { assert.equal((await store.request(path, { force: true })).status, "accepted"); await settleTicks(); },
    boot: () => page.ask(overviewRoute),
    async start() { for (const read of [page.boot, () => page.ask(schemeRoute), () => page.ask(observationsRoute)]) await read(); },
    range: async how => { asked.pop()[how](); await settleTicks(); },
    rows: () => ctx.rangeState.quotaData, chooseDays: days => ctx.setQuotaRange(days), context: () => ctx,
    instances: () => ctx.agObs.header && ctx.agObs.instances.map(({ instanceKey }) => instanceKey),
    save: store.save,
    close() { if (closed) return; closed = true; store.save(); lastReplies.save(); view.dispose(); store.dispose(); },
  };
  t.after(() => page.close());
  return page;
}

function quotaSession(t, people) {
  const s = new QuotaService(people), memory = new Map();
  t.mock.method(Date, "now", () => s.at);
  return {
    s, memory,
    open: () => openQuotaPage(t, s, memory),
    given: async (packet, take) => {
      const emit = s.packet;
      s.packet = () => structuredClone(packet);
      try { await take(); } finally { s.packet = emit; }
    },
    again: packet => ({ ...packet, historyMembers: structuredClone(s.members), snapshotSeq: ++s.seq,
      coverage: "partial", refreshState: "refreshing", refreshPending: true }),
  };
}

for (const closing of ["older", "newer"]) {
  test(`reopening keeps a new boot's finished empty Google pool over the previous boot, closing ${closing} first`, async t => {
    const { s, open, given, again } = quotaSession(t, { school: null, google: { who: "g", used: 30 } });
    const a = await open(), b = await open();
    const initial = s.packet(overviewRoute);
    for (const p of [a, b]) await given(initial, p.boot);
    s.restart({ forgets: true });
    const ready = s.blank();
    await b.boot();
    ready();
    s.sign({ google: { who: "h", used: null, silent: true } });
    s.read();
    const capture = () => {
      const x = s.packet(overviewRoute);
      for (const view of [x.views.overview, x.views.google]) {
        Object.assign(view.quotaHistory.find(line => line.provider === "google"),
          { scopeKey: s.members.google[0].scopeKey, poolKey: "week", pool: { groupName: "Gemini Models", windowSeconds: 604800 } });
      }
      return x;
    };
    await given(again(capture()), b.boot);
    assert.deepEqual(seenProvider(b, "google"), [[30], [30]]);
    s.at += 95000;
    s.read();
    await given(capture(), b.boot);
    assert.deepEqual(seenProvider(b, "google"), [[], []]);
    (closing === "newer" ? b : a).close();
    (closing === "newer" ? a : b).close();
    const back = await open();
    assert.deepEqual(seenProvider(back, "google"), [[], []]);
  });
}

for (const closing of ["older", "newer"]) {
  test(`reopening keeps a same-boot finished OpenAI withdrawal, closing ${closing} first`, async t => {
    const { s, open, given } = quotaSession(t);
    const a = await open(), b = await open();
    const initial = s.packet(overviewRoute);
    for (const p of [a, b]) await given(initial, p.boot);
    assert.deepEqual(seenProvider(a, "openai"), [[30], [30]]);
    assert.deepEqual(seenProvider(b, "openai"), [[30], [30]]);
    s.at += 1000;
    s.sign({ openai: null });
    s.read();
    await b.boot();
    assert.deepEqual(seenProvider(b, "openai"), [[], []]);
    (closing === "newer" ? b : a).close();
    (closing === "newer" ? a : b).close();
    const back = await open();
    assert.deepEqual(seenProvider(back, "openai"), [[], []]);
  });
}

test("a single tab's same-boot OpenAI withdrawal does not resurrect itself after a prior merged hide", async t => {
  const { s, open } = quotaSession(t);
  const a = await open(), b = await open();
  await a.boot();
  a.close();
  s.read();
  await b.boot();
  b.save();
  s.at += 1000;
  s.sign({ openai: null });
  s.read();
  await b.boot();
  assert.deepEqual(seenProvider(b, "openai"), [[], []]);
  b.close();
  const back = await open();
  assert.deepEqual(seenProvider(back, "openai"), [[], []]);
});

for (const closing of ["older", "newer"]) {
  test(`reopening drops a Google instance withdrawn from same-boot native observations, closing ${closing} first`, async t => {
    const { s, open } = quotaSession(t, { "google-2": { who: "h", used: 20 } });
    const a = await open(), b = await open();
    await a.start();
    await b.start();
    assert.deepEqual(a.instances(), ["g.1.1", "h.1.1"]);
    assert.deepEqual(b.instances(), ["g.1.1", "h.1.1"]);
    s.sign({ google: null });
    s.read();
    await b.boot();
    await b.ask(observationsRoute);
    assert.deepEqual(b.instances(), ["h.1.1"]);
    assert.deepEqual(seenProvider(b, "google"), [[20], [20]]);
    (closing === "newer" ? b : a).close();
    (closing === "newer" ? a : b).close();
    const back = await open();
    assert.deepEqual({ instances: back.instances(), day: seenProvider(back, "google") }, { instances: ["h.1.1"], day: [[20], [20]] });
  });
}
