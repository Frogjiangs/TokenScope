// Whose the lines of the quota history are while an account changes. The packets come in the order of the service and say
// what it says. OverviewSnapshotService.cs (InScope, WithoutAccountsOf) first gives its last answer again, without the lines
// of whoever has gone and with everybody else under the name of before, then one that it has read anew. QuotaFigureBook.cs
// leaves out the figures of whoever has gone and keeps those that are only not confirmed. OverviewAccountSpecs.cs and
// OverviewHostSpecs.cs hold the service to both. The real store and the real loader run here.
import assert from "node:assert/strict";
import { test } from "node:test";
import { createShelf } from "../../src/TokenScope.App/wwwroot/last-replies.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { createVariantOrchestrator, parseVariantConfig } from "../../src/TokenScope.App/wwwroot/variant-loader.js";
import { bootstrap, observations, scheme, wirePacket } from "./supplier-store.spec.mjs";

const hour = 3600000, iso = at => new Date(at).toISOString();
const settle = async () => { for (let i = 0; i < 3; i++) await new Promise(done => setImmediate(done)); };
const claude = place => place === "school" || place === "personal", google = place => place.startsWith("google");
const supplier = place => claude(place) ? "anthropic" : google(place) ? "google" : place;

// Everybody has used another share, so that a number tells whose line it is. `used` null: no history yet. `silent`: no
// figure either.
class Service {
  boot = 1; epoch = 1; seq = 0; rev = 1; at = Date.parse("2026-12-13T19:00:00Z"); figures = [];
  people = { openai: { who: "o", used: 30 }, school: { who: "s", used: 5 }, personal: { who: "a", used: 80 }, google: { who: "g", used: 10 } };
  constructor(people = {}) { this.sign(people); this.read(); }
  // OpenAI names a series. The name of a Claude account also counts the places where it is signed in, that of an
  // instance of Antigravity every generation.
  name(place, { who, where = "home" }) {
    return place === "openai" ? "series" : google(place) ? [who, this.boot, this.epoch].join(".") : who + "." + where;
  }
  sign(people) { for (const [place, person] of Object.entries(people)) person ? this.people[place] = person : delete this.people[place]; }
  // `unread`: the logins of Claude have not been looked at since the start.
  read({ unread = false } = {}) {
    this.at += 5000;
    ++this.rev;
    const read = Object.entries(this.people).filter(([place]) => !unread || !claude(place));
    this.members = {
      anthropic: unread ? this.members?.anthropic ?? null : [],
      google: [],
    };
    for (const [place, person] of read) {
      if (!claude(place) && !google(place)) continue;
      this.members[supplier(place)].push({ scopeKey: this.name(place, person), slot: claude(place) ? place : null,
        historyRef: "member-" + this.boot + "-" + person.who });
    }
    this.lines = read.map(([place, person]) => ({ place, name: this.name(place, person), used: person.used }));
    this.figures = [...this.figures.filter(({ place }) => unread && claude(place)), ...read.filter(([, person]) => !person.silent)
      .map(([place, { who, used }]) => ({ place, id: claude(place) ? `claude.${place}.7d` : google(place) ? place + ".gemini.7d" : "openai.7d",
        provider: supplier(place), slot: claude(place) ? place : google(place) ? "gemini" : "current", ...(claude(place) && { account: who }),
        minutes: 10080, source: "official", left: 100 - (used ?? 1), readAt: iso(this.at), staleAt: iso(this.at + hour / 4),
        resetsAt: iso(this.at + 48 * hour), hold: null }))];
    this.state = { coverage: "partial", refreshState: "ready", refreshPending: false };
  }
  // Somebody signs in or out (null). The last answer goes on without them.
  change(people) {
    const before = { ...this.people };
    this.sign(people);
    const stays = ({ place }) => this.people[place]?.who === before[place]?.who;
    ++this.epoch;
    this.lines = this.lines.filter(line => line.place === "openai" || stays(line));
    this.figures = this.figures.filter(stays);
    for (const group of ["google", "anthropic"]) {
      if (this.members[group]) this.members[group] = this.members[group].filter(member =>
        this.lines.some(line => line.name === member.scopeKey));
    }
    this.state = { coverage: "partial", refreshState: "refreshing", refreshPending: true };
  }
  // It knows the figures of its last run, unless they were lost, and nothing else.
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
      const rows = this.lines.filter(({ place, used }) => used != null && supplier(place) === provider);
      return rows.length ? rows.map(({ place, name, used }) => ({ provider, scopeKey: name, poolKey: "week", reasons: [],
        points: [days * 20, 1].map(ago => ({ at: iso(this.at - ago * hour), usedPercent: used, resetAt: iso(this.at + 48 * hour), gap: null })),
        pool: claude(place) ? { slot: place, scope: "weekly_all" } : { groupName: "Gemini Models", windowSeconds: 604800 } }))
        : [{ provider, scopeKey: null, poolKey: null, points: [], reasons: ["no_history"] }];
    });
  }
  packet(path) {
    const { boot, epoch, rev } = this, packet = wirePacket(path, { at: this.at, bootId: "B" + boot, scopeEpoch: epoch, snapshotSeq: ++this.seq, validUntil: null,
      inputRevisions: { codex: rev, claude: rev, t3: rev, ag: rev, backfill: 0 }, ...this.state });
    if (packet.quotaHistory) packet.quotaHistory = this.history(packet.days);
    if (packet.views || packet.quotaHistory) packet.historyMembers = structuredClone(this.members);
    for (const [view, panel] of Object.entries(packet.views ?? {}))
      Object.assign(panel, { balances: [], quotaHistory: this.history(1).filter(line => view === "overview" || line.provider === view) });
    // The figures of an instance do not say whose they are: when the first one has gone, the next one gets its name.
    const first = this.figures.find(({ place }) => google(place))?.place;
    if (packet.views && this.figures.length) packet.quota = this.figures.map(({ place, ...figure }) => place === first ? { ...figure, id: "google.gemini.7d" } : figure);
    if (packet.accounts) packet.accounts = ["school", "personal"].map(slot => {
      const person = this.people[slot];
      return { slot, scopeKey: person ? this.name(slot, person) : null, state: person ? "ready" : "missing", reasons: [], exact48h: person?.used ?? null,
        partial48h: false, historyTruncated: false, bottlenecks: [], pools: [], history: [], flow: [], models48h: [] };
    });
    if (packet.instances) packet.instances = this.lines.filter(({ place }) => google(place)).map(({ name }) => ({ ...packet.instances[0], instanceKey: name }));
    return packet;
  }
}

const element = () => ({ dataset: {}, innerHTML: "", setAttribute() {}, removeAttribute() {}, append() {}, querySelector: element, cloneNode: element });
const used = rows => rows.flatMap(row => row.points.at(-1)?.usedPercent ?? []).sort((a, b) => a - b);

async function open(t, service, memory = new Map()) {
  const before = globalThis.window;
  globalThis.window = { location: { protocol: "http:" } };
  t.after(() => { globalThis.window = before; });
  const storage = { getItem: key => memory.get(key) ?? null, setItem: (key, value) => memory.set(key, value) }, asked = [];
  const store = createSupplierStore({ now: () => service.at, navigationId: "owner", storage, includeQuickLook: true,
    schedule: { timeout: () => 0, cancel() {} }, fetchJson: async path => service.packet(path) });
  const lastReplies = createShelf({ storage, owner: () => store.fence() }), kept = lastReplies.last("quota")?.data;
  if (kept) store.figures.recall(kept);
  store.figures.subscribe(() => lastReplies.put("quota", store.figures.all()));
  let ctx;
  const slot = (root, context) => { ctx = context; return { dispose() {} }; };
  const document = { head: element(), documentElement: element(), getElementById: element, defaultView: {} };
  const view = (await createVariantOrchestrator({ document, store, lastReplies, shell: {}, accountLabels: {}, format: { localZone: () => "Etc/UTC" },
    config: parseVariantConfig("?variant=v3&preview=0"),
    api: path => new Promise((resolve, reject) => asked.push({ answer: () => resolve(service.packet(path)), fail: () => reject(new Error("offline")) })),
    importModule: async path => path === "./shared-charts-ui.js" ? { createSyncCrosshairBus: () => ({}) }
      : path === "./overview-dashboard.js" ? { createOverviewView: () => ({ render() {}, dispose() {} }) }
      : { slots: { heroModels: slot, usageSummary: slot, quotaHistoryChart: slot, tokenFlowChart: slot } },
  }).loadView("overview"))(element());
  view.render("mount");
  store.subscribe("overview", () => true, () => view.render("store"));
  const page = {
    ask: async path => { assert.equal((await store.request(path, { force: true })).status, "accepted"); await settle(); },
    boot: () => page.ask(bootstrap + "?tz=UTC"),
    // What a page reads right after it was opened. Then somebody chooses 7 days.
    async start() { for (const read of [page.boot, () => page.ask(scheme), () => page.ask(observations)]) await read(); },
    async week() { void ctx.setQuotaRange(7); await page.range("answer"); },
    range: async how => { asked.pop()[how](); await settle(); },
    rows: () => ctx.rangeState.quotaData, chooseDays: days => ctx.setQuotaRange(days), context: () => ctx,
    account: slot => ctx.schemeB.accounts.find(account => account.slot === slot),
    instances: () => ctx.agObs.header && ctx.agObs.instances.map(({ instanceKey }) => instanceKey),
    // Every packet has the line of a day. The chart draws the range that was chosen. Each step is judged by itself.
    shows: (day, when, chosen = day) => t.test(when, () =>
      assert.deepEqual({ day: used(ctx.panel.history), chosen: used(page.rows()) }, { day, chosen })),
    save: store.save, close() { store.save(); lastReplies.save(); view.dispose(); store.dispose(); },
  };
  t.after(() => page.close());
  return page;
}

// ---------------------------------------------------------------- What leaves: somebody else is there, or nobody.
for (const [who, next] of [["another account without a history", { who: "b", used: null }],
  ["an account that was never read", { who: "b", used: null, silent: true }], ["nobody", null]]) for (const school of [true, false])
  test(`Claude personal is ${who} now${school ? "" : ", and there is no other account"}: the line of the one before leaves at once`, async t => {
    const service = new Service(school ? {} : { school: null }), page = await open(t, service), others = school ? [5, 10, 30] : [10, 30];
    await page.start();
    await page.week();
    await page.shows([...others, 80], "to begin with");
    service.change({ personal: next });
    await page.boot();
    await page.shows(others, "the service has taken the line back and reads the others anew");
    await page.range("fail");
    await page.shows(others, "the chosen range could not be read");
    service.read();
    await page.boot();
    await page.shows(others, "everything has been read");
    await page.range("answer");
    await page.shows(others, "the chosen range has been read");
    if (!next) return;
    service.sign({ personal: { who: "b", used: 55 } });
    service.at += 60000;
    service.read();
    await page.boot();
    await page.range("answer");
    await page.shows([...others, 55].sort((a, b) => a - b), "the account has a line of its own");
  });

test("Claude personal had history but no figure: the next account's day cannot inherit the old week", async t => {
  const service = new Service({ personal: { who: "a", used: 80, silent: true } }), page = await open(t, service);
  await page.start();
  await page.week();
  assert.ok(!service.figures.some(({ place }) => place === "personal"));
  await page.shows([5, 10, 30, 80], "the account without a figure has both lines");
  service.change({ personal: { who: "b", used: 55 } });
  service.read();
  await page.boot();
  await page.shows([5, 10, 30, 55], "only the day has been read for the next account", [5, 10, 30]);
  await page.range("answer");
  await page.shows([5, 10, 30, 55], "the week now belongs to the next account");
});

test("the first packet that the page sees after the change already has the line of the next account", async t => {
  const service = new Service(), page = await open(t, service);
  await page.start();
  await page.week();
  service.change({ personal: { who: "b", used: 55 } });
  service.read();
  await page.boot();
  await page.shows([5, 10, 30, 55], "the chosen range is still to come, and the line of the account before is not its line", [5, 10, 30]);
  await page.range("answer");
  await page.shows([5, 10, 30, 55], "the chosen range has been read");
});

for (const [place, others] of [["personal", [5, 10, 30]], ["google", [5, 30, 80]]])
  test(`the first packet that the page sees after the change of ${place} already has been read anew, and has nobody there`, async t => {
    const service = new Service(), page = await open(t, service);
    await page.start();
    await page.week();
    service.change({ [place]: { who: "b", used: null, silent: true } });
    service.read();
    await page.boot();
    await page.shows(others, "the chosen range is still to come");
    // Without a header it says that it is reading.
    await t.test("the page of the instances", () => assert.deepEqual(page.instances(), place === "google" ? null : ["g.1.1"]));
  });

test("one of two instances of Antigravity has gone: its line leaves at once, and that of the other one stays", async t => {
  const service = new Service({ "google-2": { who: "h", used: 20 } }), page = await open(t, service);
  await page.start();
  await page.week();
  assert.deepEqual(page.instances(), ["g.1.1", "h.1.1"]);
  service.change({ google: null });
  await page.boot();
  await page.shows([5, 20, 30, 80], "the service has taken the line back");
  await t.test("the page of the instances goes on without it", () => assert.deepEqual(page.instances(), ["h.1.1"]));
  await page.range("fail");
  service.read();
  await page.boot();
  await page.shows([5, 20, 30, 80], "everything has been read, the chosen range could not be");
});

test("Antigravity has already been read again when the page first sees the second instance alone", async t => {
  const service = new Service({ "google-2": { who: "h", used: 20 } }), page = await open(t, service);
  await page.start();
  await page.week();
  await page.shows([5, 10, 20, 30, 80], "both instances have a week");
  service.change({ google: null });
  // The page misses the packet that still named the surviving instance by its old key.
  service.read();
  await page.boot();
  await page.shows([5, 20, 30, 80], "only the second instance keeps its week while the new week is pending");
  await page.range("answer");
  await page.shows([5, 20, 30, 80], "the week has been read under the new key");
});

test("a second generation withdraws a Google line still held from two generations ago", async t => {
  const service = new Service({ "google-2": { who: "h", used: 20 } }), page = await open(t, service);
  await page.start();
  await page.week();
  service.change({ school: { who: "s2", used: 5 } });
  service.read();
  await page.boot();
  await page.range("fail");
  await page.shows([5, 10, 20, 30, 80], "the original week still belongs to both instances", [10, 20, 30, 80]);
  service.change({ google: null });
  service.read();
  await page.boot();
  await page.shows([5, 20, 30, 80], "the original week no longer includes the retired instance", [20, 30, 80]);
});

test("a cached day without the separate figures loses the signed-out account on the first packet", async t => {
  const service = new Service({ school: null }), memory = new Map(), first = await open(t, service, memory);
  await first.start();
  first.close();
  assert.ok(memory.delete("tokenscope-last-reply-v1:quota"));
  const page = await open(t, service, memory);
  await page.shows([10, 30, 80], "the browser still has the day");
  service.change({ personal: null });
  await page.boot();
  await page.shows([10, 30], "the service withdrew the line at the same asOf");
});

test("the account changed while the page was closed: what the browser kept of it leaves with the first packet", async t => {
  const service = new Service({ school: null }), memory = new Map(), first = await open(t, service, memory);
  await first.start();
  first.close();
  const page = await open(t, service, memory);
  await page.shows([10, 30, 80], "the last look");
  service.read();
  service.change({ personal: { who: "b", used: null } });
  await page.boot();
  await page.shows([10, 30], "the service has taken the line back");
  service.read();
  await page.boot();
  await page.shows([10, 30], "everything has been read");
});

test("the page of the accounts does not go on with the one that has gone", async t => {
  const service = new Service(), page = await open(t, service);
  await page.start();
  service.change({ personal: { who: "b", used: null } });
  await page.boot();
  await t.test("the next account is still to be read", () => assert.equal(page.account("personal").exact48h, undefined));
  await t.test("nobody has changed at the other place", () =>
    assert.deepEqual([page.account("school").exact48h, page.account("school").unconfirmed], [5, true]));
  service.read();
  await page.ask(scheme);
  await t.test("the next account has been read", () => assert.equal(page.account("personal").scopeKey, "b.home"));
});

// ---------------------------------------------------------------- What stays: nothing says that anybody has gone.
test("the same accounts at another place have other names: every line stays until it has been read anew", async t => {
  const service = new Service(), page = await open(t, service), everybody = [5, 10, 30, 80];
  await page.start();
  await page.week();
  const rows = page.rows(), { personal, school } = service.people;
  service.change({ personal: { ...personal, where: "office" }, school: { ...school, where: "office" } });
  await page.boot();
  await page.shows(everybody, "under the names of before");
  await page.range("fail");
  service.read();
  await page.boot();
  await page.shows(everybody, "the packet has the new names, the chosen range could not be read");
  await t.test("nothing is drawn anew for it", () => assert.equal(page.rows(), rows));
  await page.range("answer");
  await page.shows(everybody, "under the new names");
});

for (const [meanwhile, next] of [["", undefined], [", and meanwhile somebody else has signed in", { who: "b", used: null }],
  [", and meanwhile somebody has signed in who was never read", { who: "b", used: null, silent: true }]])
  test(`the service starts anew${meanwhile}: every line stays until the logins have been read`, async t => {
    const service = new Service({ school: null }), page = await open(t, service), everybody = [10, 30, 80];
    await page.start();
    await page.week();
    const rows = page.rows();
    service.restart();
    if (next) service.sign({ personal: next });
    await page.boot();
    await page.shows(everybody, "the first packet is empty");
    service.read({ unread: true });
    await page.boot();
    await page.shows(everybody, "the packet says that it is up to date, the logins are unread");
    // The first look at the logins begins another generation. The answer until then never had a line of Claude.
    service.change({});
    await page.boot();
    await page.shows(everybody, "the logins are being read");
    await t.test("nothing is drawn anew for it", () => assert.equal(page.rows(), rows));
    service.read();
    await page.boot();
    await page.shows(next ? [10, 30] : everybody, "the logins have been read");
  });

test("the first week after a restart keeps the unconfirmed Claude line until the logins have been read", async t => {
  const service = new Service({ school: null }), page = await open(t, service);
  await page.start();
  await page.week();
  await page.shows([10, 30, 80], "the week before the restart");
  service.restart();
  await page.boot();
  // A new OpenAI reading distinguishes an accepted week from a discarded answer.
  service.sign({ openai: { who: "o", used: 35 } });
  service.read({ unread: true });
  await page.boot();
  await page.shows([10, 35, 80], "the day has advanced while the old week is still shown", [10, 30, 80]);
  await page.range("answer");
  await page.shows([10, 35, 80], "the new week has no Claude reading yet");
});

test("a service that has lost the figures of its last run does not say that anybody has gone", async t => {
  const service = new Service({ school: null }), page = await open(t, service), everybody = [10, 30, 80];
  await page.start();
  await page.week();
  service.restart({ forgets: true });
  await page.boot();
  await page.shows(everybody, "the first packet is empty");
  service.read({ unread: true });
  assert.ok(service.figures.length && !service.figures.some(({ place }) => claude(place)));
  await page.boot();
  await page.shows(everybody, "its list has nobody of Claude because the logins are unread");
});

test("a partial refresh can update one instance while keeping the other instance's day and week", async t => {
  const service = new Service({ "google-2": { who: "h", used: 20 } }), page = await open(t, service);
  await page.start();
  await page.week();
  service.change({});
  service.sign({ google: { who: "g", used: null }, "google-2": { who: "h", used: 25 } });
  service.read();
  service.state.refreshPending = true;
  await page.boot();
  await page.shows([5, 10, 25, 30, 80], "same instances, one is still being read", [5, 10, 20, 30, 80]);
  await page.range("answer");
  await page.shows([5, 10, 25, 30, 80], "the first week's partial answer updates the other instance");
  service.change({ google: null });
  await page.boot();
  await page.shows([5, 25, 30, 80], "withdrawal also removes the line kept from before the partial read");
});

test("unknown membership and missing cards cannot confirm a Claude withdrawal", async t => {
  const service = new Service(), page = await open(t, service);
  await page.start();
  await page.week();
  service.change({});
  service.read({ unread: true });
  service.members.anthropic = null;
  service.figures = service.figures.filter(({place}) => !claude(place));
  await page.boot();
  await page.shows([5, 10, 30, 80], "no usable member list");
  await page.range("answer");
  await page.shows([5, 10, 30, 80], "the range also lacks a member list");
});

test("a changed Claude login is reported by the account page before the new day or week arrives", async t => {
  const service = new Service(), memory = new Map(), packet = service.packet.bind(service);
  service.packet = path => {
    const p = packet(path);
    for (const entry of p.accounts ?? []) entry.accountKey = "native-" + service.people[entry.slot].who;
    return p;
  };
  const page = await open(t, service, memory);
  await page.start();
  await page.week();
  service.change({ personal: { who: "b", used: 55 } });
  service.read();
  await page.ask(scheme);
  assert.equal(page.account("personal").exact48h, 55);
  await page.shows([5, 10, 30], "the account before no longer owns either line");
  page.close();
  for (const text of memory.values()) assert.doesNotMatch(text, /native-[abs]\b/);
});

test("a rebuilt week arrives while the day still carries the answer from before a switch", async t => {
  const service = new Service(), page = await open(t, service);
  await page.start();
  await page.week();
  service.change({ personal: { who: "b", used: 55 } });
  await page.boot();
  service.read();
  await page.range("answer");
  await page.shows([5, 10, 30], "the week has confirmed the new account", [5, 10, 30, 55]);
  await page.boot();
  await page.shows([5, 10, 30, 55], "the day catches up");
});

test("a pending same-generation update keeps the Google day when one instance has not answered yet", async t => {
  const service = new Service({ "google-2": { who: "h", used: 20 } }), page = await open(t, service);
  await page.start();
  service.sign({ google: { who: "g", used: null }, "google-2": { who: "h", used: 25 } });
  service.read();
  service.state.refreshPending = true;
  await page.boot();
  await page.shows([5, 10, 25, 30, 80], "the latest successful reading of each instance is visible");
  service.change({ google: null });
  await page.boot();
  await page.shows([5, 25, 30, 80], "a confirmed withdrawal removes only its own line");
});

// An unreadable profile and its subsequent removal can both have zero active logins for this slot.
// The service withdraws it from the carried day without another change of epoch or asOf.
for (const week of [false, true]) test("a later list withdraws a previously matched Claude login in the same epoch, viewing "
    + (week ? "the week" : "the day"), async t => {
  const service = new Service(), page = await open(t, service);
  await page.start();
  if (week) await page.week();
  service.change({});
  await page.boot();
  await page.shows([5, 10, 30, 80], "the profile cannot be read yet");
  service.sign({ personal: null });
  service.lines = service.lines.filter(line => line.place !== "personal");
  service.members.anthropic = service.members.anthropic.filter(member => member.slot !== "personal");
  service.figures = service.figures.filter(figure => figure.place !== "personal");
  await page.boot();
  await page.shows([5, 10, 30], "the second pending day confirms the withdrawal");
  service.read();
  await page.boot();
  await page.shows([5, 10, 30], "the rebuilt day still has only one login");
});

test("a ready week without a listed Claude member's points keeps its own readings after a missing native answer", async t => {
  const service = new Service(), page = await open(t, service);
  await page.start();
  await page.week();
  const personal = () => page.rows().find(row => row.pool?.slot === "personal");
  const before = personal(), members = service.members.anthropic;
  service.change({});
  await page.boot();
  service.sign({ personal: null, school: { who: "s", used: 9 } });
  service.read();
  service.members.anthropic = members;
  await page.ask(scheme);
  assert.equal(page.account("personal").state, "missing");
  await page.range("answer");
  await page.shows([5, 10, 30, 80], "only the school week advanced", [9, 10, 30, 80]);
  assert.equal(personal(), before, "keep the original week and its sample times");
  await page.boot();
  await page.shows([9, 10, 30, 80], "the rebuilt day also lacks the personal reading");
  service.sign({ personal: { who: "a", used: 0 } });
  service.read();
  await page.boot();
  await page.week();
  await page.shows([0, 9, 10, 30], "a real zero replaces both old lines");
});

for (const unknown of [false, true]) test("a ready day and week with one failed Google read and "
    + (unknown ? "unknown membership" : "both members listed"), async t => {
  const service = new Service({ "google-2": { who: "h", used: 20 } }), page = await open(t, service);
  await page.start();
  const first = () => page.rows().find(row => row.scopeKey === "g.1.1");
  const day = first();
  await page.week();
  const week = first();
  service.sign({ google: { who: "g", used: null }, "google-2": { who: "h", used: 25 } });
  service.read();
  if (unknown) service.members.google = null;
  await page.boot();
  await page.shows([5, 10, 25, 30, 80], "only the second day advances", [5, 10, 20, 30, 80]);
  await page.week();
  await page.ask(observations);
  await page.shows([5, 10, 25, 30, 80], "each range keeps just the missing instance");
  assert.equal(first(), week);
  assert.notDeepEqual(first().points, day.points);
  service.sign({ google: null });
  service.read();
  await page.boot();
  await page.shows([5, 25, 30, 80], "the missing instance is now withdrawn");
});

test("a late week cannot restore a member withdrawn by a newer day with the same input revisions", async t => {
  const service = new Service(), page = await open(t, service);
  await page.start();
  await page.week();
  service.sign({ school: { who: "s", used: 9 } });
  service.read();
  const late = service.packet("/api/v1/overview/quota-history?days=7&tz=UTC&view=overview");
  service.lines = service.lines.filter(line => line.place !== "personal");
  service.members.anthropic = service.members.anthropic.filter(member => member.slot !== "personal");
  await page.boot();
  service.packet = () => late;
  await page.week();
  await page.shows([9, 10, 30], "take the school update without bringing back the old personal week");
});

test("a week can confirm a withdrawal before the day, even when the old day is read again", async t => {
  const service = new Service(), page = await open(t, service);
  await page.start();
  await page.week();
  const late = service.packet(bootstrap + "?tz=UTC");
  service.sign({ personal: null });
  service.read();
  await page.week();
  await page.shows([5, 10, 30], "the week is the first answer with one login");
  service.packet = () => late;
  await page.boot();
  await page.shows([5, 10, 30], "an older day arrives later");
});

test("a malformed week list cannot withdraw the last login, a checked empty list can", async t => {
  const service = new Service({ school: null }), page = await open(t, service);
  await page.start();
  await page.week();
  service.sign({ personal: null, google: { who: "g", used: 20 } });
  service.read();
  service.members.anthropic = [{ slot: "personal" }];
  await page.week();
  await page.shows([10, 30, 80], "take the Google week, keep the unreadable login", [20, 30, 80]);
  service.members.anthropic = [];
  await page.week();
  await page.shows([10, 30], "the next week confirms nobody is signed in", [20, 30]);
});

test("a list first confirms the same scope while that day's points are missing", async t => {
  const service = new Service(), page = await open(t, service);
  service.members.anthropic = null;
  await page.boot();
  const personal = () => page.rows().find(row => row.pool?.slot === "personal");
  const before = personal();
  service.sign({ personal: { who: "a", used: null }, school: { who: "s", used: 9 } });
  service.read();
  await page.boot();
  await page.shows([9, 10, 30, 80], "the first valid list names the personal login");
  assert.equal(personal(), before, "the day keeps its original sample times");
});

test("the same Claude login at another place after a restart replaces its old readings only once", async t => {
  const service = new Service(), page = await open(t, service);
  await page.start();
  await page.week();
  service.restart();
  await page.boot();
  service.sign({ personal: { who: "a", where: "office", used: 55 } });
  service.read();
  await page.boot();
  await page.shows([5, 10, 30, 55], "the new day has one personal line", [5, 10, 30, 80]);
  await page.range("answer");
  await page.shows([5, 10, 30, 55], "one line per range under the new scope");
});

const personalLine = page => page.rows().find(row => row.pool?.slot === "personal");
const partialRead = service => {
  service.sign({ school: { who: "s", used: 9 }, personal: { who: "a", used: null } });
  service.read();
};

test("a ready day keeps a missing member's original points through close, reload and another partial day", async t => {
  const service = new Service(), memory = new Map(), first = await open(t, service, memory);
  await first.boot();
  const original = personalLine(first);
  partialRead(service);
  await first.boot();
  assert.equal(personalLine(first), original);
  first.close();
  const next = await open(t, service, memory);
  assert.deepEqual(used(next.rows()), [9, 10, 30, 80]);
  assert.deepEqual(personalLine(next), original);
  await next.boot();
  assert.deepEqual(personalLine(next), original);
  service.sign({ personal: { who: "a", used: 0 } });
  service.read();
  await next.boot();
  assert.deepEqual(used(next.rows()), [0, 9, 10, 30]);
});

for (const renewed of [false, true]) test("a week keeps a missing member after switching away"
    + (renewed ? " and changing generation" : ""), async t => {
  const before = globalThis.window, service = new Service();
  globalThis.window = { location: { protocol: "http:" } };
  const store = createSupplierStore({ now: () => service.at, includeQuickLook: true, fetchJson: async path => service.packet(path) });
  const document = { head: element(), documentElement: element(), getElementById: element, defaultView: {} };
  let ctx;
  const slot = (_, context) => { ctx = context; return { dispose() {} }; };
  const view = (await createVariantOrchestrator({ document, store, shell: {}, accountLabels: {}, format: { localZone: () => "Etc/UTC" },
    config: parseVariantConfig("?variant=v3&preview=0"), api: async path => service.packet(path),
    importModule: async path => path === "./shared-charts-ui.js" ? { createSyncCrosshairBus: () => ({}) }
      : path === "./overview-dashboard.js" ? { createOverviewView: () => ({ render() {}, dispose() {} }) }
      : { slots: { heroModels: slot, usageSummary: slot, quotaHistoryChart: slot, tokenFlowChart: slot } },
  }).loadView("overview"))(element());
  t.after(() => { view.dispose(); store.dispose(); globalThis.window = before; });
  const boot = async () => { await store.request(bootstrap + "?tz=UTC"); view.render("store"); };
  await boot();
  const personal = () => ctx.rangeState.quotaData.find(row => row.pool?.slot === "personal");
  assert.ok(await ctx.setQuotaRange(7));
  const original = personal();
  assert.ok(await ctx.setQuotaRange(1));
  assert.notDeepEqual(personal().points, original.points);
  if (renewed) service.change({});
  partialRead(service);
  await boot();
  assert.ok(await ctx.setQuotaRange(7));
  assert.deepEqual(used(ctx.rangeState.quotaData), [9, 10, 30, 80]);
  assert.equal(personal(), original);
});

test("a week withdraws a member before a carried day is rebuilt, including after reopen and a late day", async t => {
  const service = new Service(), memory = new Map(), first = await open(t, service, memory);
  await first.boot();
  await first.week();
  service.change({});
  await first.boot();
  const late = service.packet(bootstrap + "?tz=UTC");
  service.sign({ personal: null });
  service.read();
  await first.range("answer");
  assert.deepEqual(used(first.rows()), [5, 10, 30]);
  first.close();
  const next = await open(t, service, memory);
  assert.deepEqual(used(next.rows()), [5, 10, 30]);
  service.packet = () => late;
  await next.boot();
  assert.deepEqual(used(next.rows()), [5, 10, 30]);
});

test("a tab without the week's withdrawal cannot publish the older day on close", async t => {
  const service = new Service(), memory = new Map(), first = await open(t, service, memory);
  await first.boot();
  const second = await open(t, service, memory);
  await second.boot();
  service.sign({ google: null });
  service.read();
  await first.week();
  first.close();
  // Newer delivery on a different route says nothing about Google.
  await second.ask(scheme);
  second.close();
  const next = await open(t, service, memory);
  assert.deepEqual(used(next.rows()), [5, 30, 80]);
});

// Native accounts and the overview name a verified owner by the same boot-local reference.
// On older servers the second answer has only a 16-digit key, the card the first ten digits of it.
for (const legacy of [false, true]) for (const same of [false, true]) test("native first on reopen, "
    + (legacy ? "legacy card" : "no card") + (same ? ", same login moved" : ", replacement"), async t => {
  const service = new Service({ personal: { who: "a", used: 80, silent: !legacy } });
  const packet = service.packet.bind(service), memory = new Map();
  service.packet = path => {
    const data = packet(path);
    const member = data.historyMembers?.anthropic.find(m => m.slot === "personal");
    const who = service.people.personal.who, ref = who.repeat(32);
    if (member) member.historyRef = ref;
    const card = data.quota?.find(f => f.slot === "personal");
    if (card) card.account = who.repeat(10);
    const account = data.accounts?.find(a => a.slot === "personal");
    if (account) {
      account.accountKey = who.repeat(10) + "012345";
      if (!legacy) account.historyRef = ref;
    }
    return data;
  };
  const first = await open(t, service, memory);
  await first.boot();
  first.close();
  service.change({ personal: { who: same ? "a" : "b", where: "office", used: 55 } });
  service.read();
  const second = await open(t, service, memory);
  assert.equal(personalLine(second).points.at(-1).usedPercent, 80);
  await second.ask(scheme);
  assert.equal(second.account("personal").exact48h, 55);
  assert.deepEqual(used(second.rows()), same ? [5, 10, 30, 80] : [5, 10, 30]);
  second.close();
  const third = await open(t, service, memory);
  assert.deepEqual(used(third.rows()), same ? [5, 10, 30, 80] : [5, 10, 30]);
  await third.boot();
  assert.deepEqual(used(third.rows()), [5, 10, 30, 55]);
  third.close();
  for (const text of memory.values()) assert.doesNotMatch(text, /[ab]{10}012345/);
});

test("a new generation reads one Google instance, then reopens with the other's original samples", async t => {
  const service = new Service({ "google-2": { who: "h", used: 20 } }), memory = new Map();
  const first = await open(t, service, memory);
  await first.boot();
  const original = first.rows().find(row => row.scopeKey === "g.1.1");
  service.change({});
  service.sign({ google: { who: "g", used: null }, "google-2": { who: "h", used: 25 } });
  service.read();
  await first.boot();
  assert.ok(first.rows().includes(original));
  first.close();
  const next = await open(t, service, memory);
  assert.deepEqual(next.rows().find(row => row.scopeKey === original.scopeKey), original);
  service.sign({ google: null });
  service.read();
  await next.boot();
  assert.deepEqual(used(next.rows()), [5, 25, 30, 80]);
});

test("a previous service's tab cannot undo the next service's confirmed withdrawal", async t => {
  const service = new Service(), memory = new Map(), old = await open(t, service, memory);
  await old.boot();
  const next = await open(t, service, memory);
  await next.boot();
  service.restart();
  service.sign({ personal: null });
  service.read();
  await next.boot();
  next.close();
  old.close();
  const reopened = await open(t, service, memory);
  assert.deepEqual(used(reopened.rows()), [5, 10, 30]);
});

test("a missing native answer and an earlier day cannot undo a verified slot replacement", async t => {
  const service = new Service(), memory = new Map(), packet = service.packet.bind(service);
  service.packet = path => {
    const data = packet(path);
    const account = data.accounts?.find(a => a.slot === "personal");
    if (account?.scopeKey) account.historyRef = "b".repeat(32);
    return data;
  };
  const first = await open(t, service, memory);
  await first.boot();
  const late = packet(bootstrap + "?tz=UTC");
  service.sign({ personal: { who: "b", used: 55 } });
  await first.ask(scheme);
  assert.equal(personalLine(first), undefined);
  service.sign({ personal: null });
  await first.ask(scheme);
  assert.equal(personalLine(first), undefined);
  first.close();
  const next = await open(t, service, memory);
  service.packet = () => late;
  await next.boot();
  assert.deepEqual(used(next.rows()), [5, 10, 30]);
});

// The older native endpoint returned Account16 without a history reference.
// Its ten-digit handle is also used on quota cards, when the account has one.
function nativeService({ legacy = false, card = true } = {}) {
  const service = new Service({ personal: { who: "a", used: 80, silent: !card } });
  const packet = service.packet.bind(service);
  service.packet = path => {
    const data = packet(path), ref = who => service.boot + who.repeat(31);
    const member = data.historyMembers?.anthropic?.find(m => m.slot === "personal");
    if (member) member.historyRef = ref(member.scopeKey[0]);
    const figure = data.quota?.find(f => f.slot === "personal");
    if (figure) figure.account = figure.account.repeat(10);
    const personal = data.accounts?.find(a => a.slot === "personal");
    if (personal?.scopeKey) {
      const { who, used } = service.people.personal;
      personal.accountKey = who.repeat(10) + "012345";
      if (!legacy) personal.historyRef = ref(who);
      personal.history = [{ poolKey: "week", scope: "weekly_all", source: "native", observedAt: iso(service.at),
        resetAt: iso(service.at + 48 * hour), usedPercent: used, state: "observed" }];
    }
    return data;
  };
  return service;
}
const replacement = { personal: { who: "b", where: "office", used: 55 } };
const others = [5, 10, 30];
async function readPersonal(page) {
  await page.ask(scheme);
  assert.deepEqual(page.account("personal").history.map(point => point.usedPercent), [55]);
}

test("a verified native replacement survives closing while the restarted overview is still unread", async t => {
  const service = nativeService(), memory = new Map(), first = await open(t, service, memory);
  await first.boot();
  const kept = first.rows().filter(row => row.pool?.slot !== "personal").map(row => row.points);
  first.close();
  service.restart();
  service.sign(replacement);
  const second = await open(t, service, memory);
  await second.boot();
  assert.deepEqual(used(second.rows()), [...others, 80]);
  service.read();
  await readPersonal(second);
  assert.deepEqual(used(second.rows()), others);
  second.close();
  const next = await open(t, service, memory);
  assert.deepEqual(used(next.rows()), others);
  assert.deepEqual(next.rows().map(row => row.points), kept);
  await next.boot();
  assert.deepEqual(used(next.rows()), [...others, 55]);
});

for (const same of [false, true]) test("legacy native, no card, reopen after " + (same ? "a move" : "a replacement"), async t => {
  const service = nativeService({ legacy: true, card: false }), memory = new Map(), first = await open(t, service, memory);
  await first.boot();
  await first.ask(scheme);
  const before = personalLine(first);
  first.close();
  service.change({ personal: { who: same ? "a" : "b", where: "office", used: 55, silent: true } });
  service.read();
  const next = await open(t, service, memory);
  assert.deepEqual(personalLine(next), before);
  await readPersonal(next);
  assert.deepEqual(used(next.rows()), same ? [...others, 80] : others);
  if (same) assert.deepEqual(personalLine(next), before);
  await next.boot();
  assert.deepEqual(used(next.rows()), [...others, 55]);
  next.close();
  for (const text of memory.values()) assert.doesNotMatch(text, /[ab]{10}012345/);
});

test("a legacy native mismatch outlasts a missing read, reopening and an earlier day", async t => {
  const service = nativeService({ legacy: true }), memory = new Map(), first = await open(t, service, memory);
  await first.boot();
  const late = service.packet(bootstrap + "?tz=UTC");
  service.sign(replacement);
  await readPersonal(first);
  assert.deepEqual(used(first.rows()), others);
  service.sign({ personal: null });
  await first.ask(scheme);
  assert.deepEqual(used(first.rows()), others);
  first.close();
  const next = await open(t, service, memory);
  assert.deepEqual(used(next.rows()), others);
  const packet = service.packet;
  service.packet = () => late;
  await next.boot();
  assert.deepEqual(used(next.rows()), others);
  service.packet = packet;
  service.sign(replacement);
  service.read();
  await next.boot();
  assert.deepEqual(used(next.rows()), [...others, 55]);
});

test("an independently accepted day keeps its own points through close and the next incomplete overview", async t => {
  const service = nativeService(), memory = new Map(), first = await open(t, service, memory);
  await first.boot();
  await first.week();
  service.change(replacement);
  service.read();
  await readPersonal(first);
  assert.deepEqual(used(first.rows()), others);
  const chosen = first.chooseDays(1);
  await first.range("answer");
  assert.ok(await chosen);
  assert.deepEqual(used(first.rows()), [...others, 55]);
  const day = personalLine(first);
  assert.deepEqual(day.points, service.history(1).find(row => row.pool?.slot === "personal").points);
  first.close();
  const next = await open(t, service, memory);
  assert.deepEqual(used(next.rows()), [...others, 55]);
  assert.deepEqual(personalLine(next).points, day.points);
  service.sign({ personal: { ...replacement.personal, used: null }, school: { who: "s", used: 9 } });
  service.read();
  await next.boot();
  assert.deepEqual(used(next.rows()), [9, 10, 30, 55]);
  assert.deepEqual(personalLine(next).points, day.points);
  service.sign({ personal: { ...replacement.personal, used: 0 } });
  service.read();
  await next.boot();
  assert.deepEqual(used(next.rows()), [0, 9, 10, 30]);
});

// A restart makes the old reference incomparable, even for a verified login.
for (const same of [false, true]) test("no card, the native page after a restart reports " + (same ? "a move" : "a change"), async t => {
  const service = nativeService({ card: false }), memory = new Map(), first = await open(t, service, memory);
  await first.boot();
  await first.ask(scheme);
  const before = personalLine(first).points;
  first.close();
  service.restart({ forgets: true });
  const next = await open(t, service, memory);
  await next.boot();
  service.sign({ personal: { who: same ? "a" : "b", where: "office", used: 55, silent: true } });
  service.read();
  await readPersonal(next);
  assert.deepEqual(used(next.rows()), same ? [...others, 80] : others);
  next.close();
  const reopened = await open(t, service, memory);
  assert.deepEqual(used(reopened.rows()), same ? [...others, 80] : others);
  if (same) assert.deepEqual(personalLine(reopened).points, before);
  await reopened.boot();
  assert.deepEqual(used(reopened.rows()), [...others, 55]);
});

test("an accepted day at the overview's timestamp survives another render and identical saves", async t => {
  const service = nativeService(), memory = new Map(), writes = [];
  memory.set = (key, value) => {
    if (key === "tokenscope-glance-v1") writes.push(value.length);
    return Map.prototype.set.call(memory, key, value);
  };
  const first = await open(t, service, memory);
  await first.boot();
  // Rebuilding the day can complete in the same tick with unchanged input revisions.
  service.lines.find(line => line.place === "personal").used = 55;
  const response = service.packet("/api/v1/overview/quota-history?days=1&tz=UTC&view=overview");
  const packet = service.packet;
  service.packet = path => path.includes("quota-history") ? structuredClone(response) : packet(path);
  async function day() {
    const chosen = first.chooseDays(1);
    await first.range("answer");
    assert.ok(await chosen);
    assert.deepEqual(used(first.rows()), [...others, 55]);
  }
  await day();
  await first.ask(observations);
  assert.deepEqual(writes, []);
  first.save();
  await day();
  first.close();
  assert.equal(writes.length, 1);
  assert.ok(writes[0] <= 512 * 1024);
  const next = await open(t, service, memory);
  assert.deepEqual(used(next.rows()), [...others, 55]);
});

// OverviewRead.Empty has no ledger readings, even though its usage periods and bucket grid exist.
function blankUntilReady(service) {
  const emit = service.packet;
  service.packet = path => {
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
  return () => { service.packet = emit; };
}

const glance = "tokenscope-glance-v1";
for (const same of [false, true]) test("a blank generation refresh after the native check of "
    + (same ? "a moved login" : "a replacement") + " preserves the verified day on close", async t => {
  const service = nativeService({ card: false }), memory = new Map(), first = await open(t, service, memory);
  await first.start();
  first.close();
  service.restart({ forgets: true });
  const ready = blankUntilReady(service), next = await open(t, service, memory);
  await next.boot();
  assert.deepEqual(used(next.rows()), [...others, 80]);
  service.change({ personal: { who: same ? "a" : "b", where: "office", used: 55, silent: true } });
  ++service.rev;
  service.at += 1000;
  await readPersonal(next);
  const expected = same ? [...others, 80] : others;
  assert.deepEqual(used(next.rows()), expected);
  await next.boot();
  assert.deepEqual(used(next.rows()), expected);
  let writes = 0;
  memory.set = (key, value) => {
    if (key === glance) ++writes;
    return Map.prototype.set.call(memory, key, value);
  };
  next.save();
  await next.boot();
  next.close();
  const reopened = await open(t, service, memory);
  assert.deepEqual(used(reopened.rows()), expected);
  assert.equal(writes, same ? 0 : 1);
  ready();
  service.read();
  await reopened.boot();
  assert.deepEqual(used(reopened.rows()), [...others, 55]);
});

const clockOf = ({ asOf, bootId, scopeEpoch, inputRevisions, snapshotSeq }) =>
  ({ asOf, bootId, scopeEpoch, inputRevisions, snapshotSeq });
function ledgerReadings(page) {
  const { panel, rangeState, agObs } = page.context();
  const models = panel.models.map(({ provider, model, exact }) => ({ provider, model, exact }));
  return { models, flow: rangeState.flowData, through: clockOf(rangeState.flowHeader),
    google: agObs.flow, googleAsOf: agObs.overviewHeader?.asOf,
    usage: panel.usage.find(row => row.period === "48h")?.exact, asOf: panel.header?.asOf };
}

test("saving a withdrawal through a blank overview keeps unrelated ledger readings at their original time", async t => {
  const service = nativeService(), memory = new Map(), first = await open(t, service, memory);
  t.mock.method(Date, "now", () => service.at);
  await first.start();
  const expected = ledgerReadings(first), day = clockOf(first.context().rangeState.quotaHeader);
  assert.ok(first.context().panel.usage.some(row => row.period === "today"));
  assert.ok(expected.models.some(m => m.provider === "openai" && m.exact === 111111));
  assert.ok(expected.flow.some(s => s.provider === "google" && s.buckets.some(b => b.exact != null)));
  first.close();
  service.restart({ forgets: true });
  service.sign(replacement);
  const ready = blankUntilReady(service), next = await open(t, service, memory);
  await next.boot();
  service.at += 6 * hour;
  await readPersonal(next);
  assert.deepEqual(ledgerReadings(next), expected);
  next.close();
  const reopened = await open(t, service, memory);
  for (const step of ["reopen", "blank again"]) {
    if (step === "blank again") await reopened.boot();
    assert.deepEqual(used(reopened.rows()), others);
    assert.deepEqual(ledgerReadings(reopened), expected, step);
    assert.ok(reopened.context().panel.models.every(m => m.readAt === expected.asOf));
    assert.ok(!reopened.context().panel.usage.some(row => row.period === "today" || row.period === "yesterday"));
    assert.deepEqual(clockOf(reopened.context().rangeState.quotaHeader), day);
  }
  ready();
  service.read();
  await reopened.boot();
  assert.equal(ledgerReadings(reopened).through.asOf, iso(service.at));
  assert.deepEqual(used(reopened.rows()), [...others, 55]);
});

for (const older of ["inputs", "cutoff", "inputs and cutoff"]) test("an independent day keeps its clock across reopen and a reissued overview with older " + older, async t => {
  const service = nativeService(), memory = new Map(), first = await open(t, service, memory);
  const history = service.history.bind(service), start = service.at, resetAt = iso(start + 48 * hour);
  service.history = days => history(days).map(row => {
    if (row.pool?.slot !== "personal") return row;
    const initial = [start - days * 20 * hour, start - 1000].map(at => ({ at: iso(at), usedPercent: 80, resetAt, gap: null }));
    if (service.at > start) initial.push({ ...row.points.at(-1), at: iso(service.at - 1000), resetAt });
    return { ...row, points: initial };
  });
  const early = service.packet(bootstrap + "?tz=UTC");
  await first.start();
  service.at += 60000;
  service.sign({ personal: { who: "a", used: 90 } });
  service.read();
  await first.week();
  const week = personalLine(first).points, chosen = first.chooseDays(1);
  await first.range("answer");
  assert.ok(await chosen);
  const day = personalLine(first).points, stamp = clockOf(first.context().rangeState.quotaHeader);
  assert.notDeepEqual(week, day);
  assert.equal(stamp.asOf, iso(service.at));
  first.close();
  const next = await open(t, service, memory);
  const check = () => {
    assert.deepEqual(personalLine(next).points, day);
    const header = next.context().rangeState.quotaHeader;
    assert.deepEqual(clockOf(header), stamp);
    assert.ok(Date.parse(day.at(-1).at) <= Date.parse(header.asOf));
  };
  check();
  assert.equal(next.context().rangeState.flowHeader.asOf, early.asOf);
  const emit = service.packet;
  service.packet = () => ({ ...early, snapshotSeq: ++service.seq, refreshPending: true, refreshState: "refreshing",
    asOf: older === "inputs" ? stamp.asOf : early.asOf,
    inputRevisions: older === "cutoff" ? stamp.inputRevisions : early.inputRevisions });
  await next.boot();
  check();
  service.packet = emit;
  partialRead(service);
  await next.boot();
  assert.deepEqual(personalLine(next).points, day);
  assert.deepEqual(used(next.rows()), [9, 10, 30, 90]);
  service.sign({ personal: { who: "a", used: 0 } });
  service.read();
  await next.boot();
  assert.deepEqual(used(next.rows()), [0, 9, 10, 30]);
  service.change({ personal: null });
  await next.boot();
  assert.deepEqual(used(next.rows()), [9, 10, 30]);
});

test("a day read before the overview is ready neither redates the ledger nor loses its own cutoff", async t => {
  const service = nativeService(), memory = new Map(), first = await open(t, service, memory);
  await first.start();
  const ledger = ledgerReadings(first);
  await first.week();
  service.change(replacement);
  service.read();
  await readPersonal(first);
  const choose = first.chooseDays(1);
  await first.range("answer");
  assert.ok(await choose);
  const accepted = clockOf(first.context().rangeState.quotaHeader);
  assert.deepEqual(used(first.rows()), [...others, 55]);
  first.close();
  const next = await open(t, service, memory);
  assert.deepEqual(ledgerReadings(next), ledger);
  assert.deepEqual(clockOf(next.context().rangeState.quotaHeader), accepted);
  assert.deepEqual(used(next.rows()), [...others, 55]);
  service.at += 2 * hour;
  const ready = blankUntilReady(service);
  await next.boot();
  assert.deepEqual(ledgerReadings(next), ledger);
  assert.deepEqual(clockOf(next.context().rangeState.quotaHeader), accepted);
  assert.deepEqual(used(next.rows()), [...others, 55]);
  ready();
  service.read();
  await next.boot();
  assert.equal(next.context().rangeState.quotaHeader.asOf, iso(service.at));
});

test("a withdrawal remains unsaved after full storage and retries once when the page closes", async t => {
  const service = nativeService({ card: false }), memory = new Map(), first = await open(t, service, memory);
  await first.start();
  first.close();
  service.restart({ forgets: true });
  blankUntilReady(service);
  const next = await open(t, service, memory);
  await next.boot();
  service.change(replacement);
  service.read();
  await readPersonal(next);
  await next.boot();
  let attempts = 0;
  memory.set = (key, value) => {
    if (key === glance && ++attempts <= 2) throw new Error("full");
    return Map.prototype.set.call(memory, key, value);
  };
  next.save();
  assert.equal(attempts, 2, "neither charts nor numbers alone could be saved");
  await next.boot();
  next.close();
  assert.equal(attempts, 3);
  const reopened = await open(t, service, memory);
  assert.deepEqual(used(reopened.rows()), others);
});

test("a scope change can withdraw a different member without rewinding the independent day", async t => {
  const service = nativeService(), memory = new Map(), page = await open(t, service, memory);
  await page.start();
  const old = service.packet(bootstrap + "?tz=UTC");
  service.sign({ personal: { who: "a", used: 90 } });
  service.read();
  const chosen = page.chooseDays(1);
  await page.range("answer");
  assert.ok(await chosen);
  const accepted = clockOf(page.context().rangeState.quotaHeader);
  service.change({ school: null });
  // InScope republishes the old overview at the new epoch, minus the withdrawn login.
  const emit = service.packet;
  service.packet = path => {
    const packet = emit(path);
    const views = structuredClone(old.views);
    for (const panel of Object.values(views)) panel.quotaHistory = panel.quotaHistory.filter(row => row.pool?.slot !== "school");
    return { ...old, views, quota: packet.quota, historyMembers: packet.historyMembers,
      snapshotSeq: packet.snapshotSeq, scopeEpoch: packet.scopeEpoch, refreshPending: true, refreshState: "refreshing" };
  };
  await page.boot();
  assert.deepEqual(used(page.rows()), [10, 30, 90]);
  assert.deepEqual(clockOf(page.context().rangeState.quotaHeader), accepted);
  page.close();
  const next = await open(t, service, memory);
  await next.boot();
  assert.deepEqual(used(next.rows()), [10, 30, 90]);
  service.packet = emit;
  service.sign({ personal: { who: "a", used: 0 } });
  service.read();
  await next.boot();
  assert.deepEqual(used(next.rows()), [0, 10, 30]);
});

test("restoring an old day does not give it another fresh cache interval", async t => {
  const service = nativeService(), memory = new Map(), page = await open(t, service, memory);
  t.mock.method(Date, "now", () => service.at);
  await page.boot();
  page.close();
  service.at += hour;
  const next = await open(t, service, memory);
  await next.week();
  const chosen = next.chooseDays(1);
  assert.deepEqual(used(next.rows()), [...others, 80], "show the old day while checking it");
  service.sign({ personal: { who: "a", used: 0 } });
  service.read();
  await next.range("answer");
  assert.ok(await chosen);
  assert.deepEqual(used(next.rows()), [0, ...others]);
  const day = clockOf(next.context().rangeState.quotaHeader), ledger = ledgerReadings(next);
  assert.equal(next.context().store.header(bootstrap), null);
  next.close();
  const latest = await open(t, service, memory);
  assert.deepEqual(used(latest.rows()), [0, ...others]);
  assert.deepEqual(clockOf(latest.context().rangeState.quotaHeader), day);
  assert.deepEqual(ledgerReadings(latest), ledger);
});

test("replaying the saved independent day before bootstrap does not write the same page again", async t => {
  const service = nativeService(), memory = new Map(), first = await open(t, service, memory);
  await first.boot();
  service.sign({ personal: { who: "a", used: 90 } });
  service.read();
  const day = service.packet("/api/v1/overview/quota-history?days=1&tz=UTC&view=overview");
  service.packet = () => structuredClone(day);
  async function take(page) {
    const chosen = page.chooseDays(1);
    await page.range("answer");
    assert.ok(await chosen);
    assert.deepEqual(used(page.rows()), [...others, 90]);
    page.close();
  }
  await take(first);
  let writes = 0;
  memory.set = (key, value) => {
    if (key === glance) ++writes;
    return Map.prototype.set.call(memory, key, value);
  };
  await take(await open(t, service, memory));
  assert.equal(writes, 0);
});

// ---------------------------------------------------------------- A packet without a reading, and one that is given out again.
// Until a history has been read every supplier has a line that names nobody (OverviewRead.Empty), and so has a supplier whose
// reading failed. The members are known all the same.
const dayRoute = "/api/v1/overview/quota-history?view=overview&days=1&tz=UTC", weekRoute = dayRoute.replace("days=1", "days=7");
const overviewRoute = bootstrap + "?tz=UTC", everybody = [...others, 80];
const reading = { coverage: "unavailable", refreshState: "refreshing", refreshPending: true };
const finished = { coverage: "unavailable", refreshState: "ready", refreshPending: false };
function withoutPoints(service, path, state = reading) {
  const { history } = service;
  service.history = () => ["openai", "anthropic", "google"].map(provider =>
    ({ provider, scopeKey: null, poolKey: null, points: [], reasons: ["no_history"] }));
  const packet = { ...service.packet(path), ...state };
  service.history = history;
  return packet;
}
// The service has not read anything since, and gives its last packet a new number, and the members of today.
const again = (service, packet) => ({ ...packet, historyMembers: structuredClone(service.members), snapshotSeq: ++service.seq,
  coverage: "partial", refreshState: "refreshing", refreshPending: true });
async function given(service, packet, take) {
  const emit = service.packet;
  service.packet = () => structuredClone(packet);
  await take();
  service.packet = emit;
}
const dayClock = page => clockOf(page.context().rangeState.quotaHeader);
const personalAt = page => personalLine(page)?.points.at(-1).usedPercent;
// Whether the choice asks the service, and what comes of it.
async function choose(page, days, packet, service) {
  const chosen = page.chooseDays(days), answer = () => page.range("answer");
  const asked = await (packet ? given(service, packet, answer) : answer()).then(() => true, () => false);
  return { asked, ok: await chosen };
}
async function started(t, people) {
  const service = new Service(people), memory = new Map();
  t.mock.method(Date, "now", () => service.at);
  return { service, memory, page: await open(t, service, memory) };
}

test("a first overview without a point is no day to go back to", async t => {
  const { service, page } = await started(t);
  await given(service, withoutPoints(service, overviewRoute), page.boot);
  assert.deepEqual([page.rows().length, used(page.rows())], [3, []]);
  await page.week();
  const week = page.rows(), chosen = page.chooseDays(1);
  assert.deepEqual(used(week), everybody);
  assert.equal(page.rows(), week, "the week stays while the day is being read");
  await page.range("answer");
  assert.ok(await chosen);
  assert.deepEqual([used(page.rows()), dayClock(page).asOf], [everybody, iso(service.at)]);
});

for (const reopened of [true, false]) test("a capture of 95 seconds ago is given out again to "
    + (reopened ? "a reopened page" : "a page that has nothing") + ": it is as old as before", async t => {
  const { service, memory, page: first } = await started(t);
  const early = service.packet(overviewRoute);
  if (reopened) await given(service, early, first.boot);
  first.close();
  service.at += 95000;
  const page = await open(t, service, memory);
  await given(service, again(service, early), page.boot);
  await page.week();
  const chosen = page.chooseDays(1);
  assert.deepEqual([used(page.rows()), dayClock(page).asOf], [everybody, early.asOf], "the old day is shown meanwhile");
  await page.range("answer");
  assert.ok(await chosen);
  assert.equal(dayClock(page).asOf, iso(service.at));
  for (const days of [7, 1]) assert.deepEqual(await choose(page, days), { asked: false, ok: true }, days + " d have just been read");
});

test("a range that is given out again gets no other 90 seconds either", async t => {
  const { service, page } = await started(t);
  await page.boot();
  const week = service.packet(weekRoute);
  assert.ok((await choose(page, 7, week, service)).ok);
  service.at += 95000;
  await page.boot();
  await choose(page, 1);
  for (const time of ["first", "second"]) {
    assert.deepEqual(await choose(page, 7, again(service, week), service), { asked: true, ok: true }, time);
    assert.equal(dayClock(page).asOf, week.asOf);
    await choose(page, 1);
  }
});

for (const [name, state] of [["is still being read", reading], ["could not be read", finished]])
for (const inputs of ["the same", "newer"]) test("the day " + name + " with " + inputs + " inputs: the last one keeps its time and gives way to the overview", async t => {
  const { service, memory, page } = await started(t);
  await page.boot();
  const day = page.rows(), stamp = dayClock(page);
  service.at += 95000;
  service.sign({ personal: { who: "a", used: 90 } });
  service.read();
  await page.week();
  assert.equal(personalAt(page), 90);
  const overview = service.packet(overviewRoute);
  service.at += 1000;
  if (inputs === "newer") ++service.rev;
  const empty = withoutPoints(service, dayRoute, state);
  assert.deepEqual(await choose(page, 1, empty, service), { asked: true, ok: true });
  assert.equal(page.rows(), day, "nothing is drawn anew");
  assert.deepEqual([dayClock(page), page.context().rangeState.quotaDays], [stamp, 1]);
  assert.deepEqual(await choose(page, 7), { asked: false, ok: true }, "the week has a reading of its own");
  assert.deepEqual(await choose(page, 1, empty, service), { asked: true, ok: true }, "the day is no younger than before");
  assert.equal(personalAt(page), 80);
  await given(service, overview, page.boot);
  assert.deepEqual([personalAt(page), dayClock(page).asOf], [90, overview.asOf]);
  page.close();
  const next = await open(t, service, memory);
  assert.deepEqual([personalAt(next), dayClock(next).asOf], [90, overview.asOf]);
});

for (const closing of ["at once", "after another overview"]) test("a day without a point still says who has gone, also after closing " + closing, async t => {
  const { service, memory, page } = await started(t);
  const early = service.packet(overviewRoute);
  await given(service, early, page.boot);
  const stamp = dayClock(page);
  service.at += 95000;
  await page.week();
  service.sign({ school: null });
  service.read();
  assert.deepEqual(await choose(page, 1, withoutPoints(service, dayRoute), service), { asked: true, ok: true });
  assert.deepEqual([used(page.rows()), dayClock(page)], [[10, 30, 80], stamp]);
  if (closing !== "at once") {
    await given(service, again(service, early), page.boot);
    await page.shows([10, 30, 80], "an earlier one is given out again");
  }
  page.close();
  const next = await open(t, service, memory);
  assert.deepEqual([used(next.rows()), dayClock(next).asOf], [[10, 30, 80], stamp.asOf]);
});

for (const school of [true, false]) test("the day misses the reading of one login" + (school ? "" : ", the only one of its supplier")
    + ": the one of the overview takes its place, and no earlier one", async t => {
  const { service, memory, page } = await started(t, school ? {} : { school: null }), rest = school ? [5, 10] : [10];
  const early = service.packet(overviewRoute);
  await given(service, early, page.boot);
  service.at += 95000;
  service.sign({ personal: { who: "a", used: 90 } });
  service.read();
  const overview = service.packet(overviewRoute);
  service.at += 1000;
  const { lines } = service;
  service.lines = lines.filter(line => line.place !== "personal").map(line => line.place === "openai" ? { ...line, used: 35 } : line);
  const day = service.packet(dayRoute);
  service.lines = lines;
  assert.ok((await choose(page, 1, day, service)).ok);
  assert.deepEqual(used(page.rows()), [...rest, 35, 80]);
  await choose(page, 7);
  assert.deepEqual(await choose(page, 1, day, service), { asked: true, ok: true }, "the line of before is older than 90 seconds");
  await given(service, overview, page.boot);
  await page.shows([...rest, 35, 90], "the overview is a second older than the day");
  assert.equal(dayClock(page).asOf, day.asOf);
  const rows = page.rows();
  await given(service, again(service, early), page.boot);
  assert.equal(page.rows(), rows, "an earlier reading does not come back");
  page.close();
  const next = await open(t, service, memory);
  assert.deepEqual([used(next.rows()), dayClock(next).asOf], [[...rest, 35, 90], day.asOf]);
});

for (const same of [true, false]) test("a finished day has no line of OpenAI, read from " + (same ? "the inputs of the overview" : "newer inputs"), async t => {
  const { service, page } = await started(t);
  await page.boot();
  service.at += 1000;
  if (!same) ++service.rev;
  service.lines = service.lines.filter(line => line.place !== "openai");
  assert.ok((await choose(page, 1)).ok);
  // Nobody lists its accounts. With other inputs the history itself can have been taken back.
  await page.shows(same ? everybody : [5, 10, 80], "the day has been read");
});

for (const [name, state] of [["still", { ...reading, coverage: "partial" }], ["no longer", { ...finished, coverage: "partial" }]])
  test("an overview has read the counts and is " + name + " reading, without a point of the day: the day keeps its time", async t => {
    const { service, memory, page } = await started(t);
    await page.boot();
    const rows = page.rows(), stamp = dayClock(page);
    service.at += 30000;
    ++service.rev;
    const next = withoutPoints(service, overviewRoute, state);
    await given(service, next, page.boot);
    assert.equal(page.rows(), rows);
    assert.deepEqual([dayClock(page), page.context().panel.header.asOf], [stamp, next.asOf]);
    page.close();
    const reopened = await open(t, service, memory);
    assert.deepEqual([used(reopened.rows()), dayClock(reopened).asOf, reopened.context().panel.header.asOf], [everybody, stamp.asOf, next.asOf]);
  });

test("a week that is still being read does not take the day off the screen", async t => {
  const { service, page } = await started(t);
  await page.boot();
  const rows = page.rows(), stamp = dayClock(page), state = page.context().rangeState;
  assert.deepEqual(await choose(page, 7, withoutPoints(service, weekRoute), service), { asked: true, ok: false });
  assert.deepEqual([state.quotaDays, state.quotaLoading, state.quotaError], [1, false, "refresh_pending"]);
  assert.equal(page.rows(), rows);
  assert.deepEqual(dayClock(page), stamp);
  assert.deepEqual(await choose(page, 7), { asked: true, ok: true });
  assert.deepEqual([state.quotaDays, state.quotaError, used(page.rows())], [7, null, everybody]);
});

test("before anything has been read an empty answer holds nothing up", async t => {
  const { service, page } = await started(t), state = page.context().rangeState;
  const overview = service.packet(overviewRoute), day = service.packet(dayRoute);
  await given(service, withoutPoints(service, overviewRoute), page.boot);
  service.at += 10000;
  ++service.rev;
  assert.deepEqual(await choose(page, 7, withoutPoints(service, weekRoute), service), { asked: true, ok: true });
  assert.deepEqual([state.quotaDays, used(page.rows())], [7, []]);
  assert.deepEqual(await choose(page, 1, { ...day, snapshotSeq: ++service.seq }, service), { asked: true, ok: true }, "a reading of older inputs than the empty week");
  assert.deepEqual(used(page.rows()), everybody);
  const second = await started(t);
  await given(second.service, withoutPoints(second.service, overviewRoute), second.page.boot);
  ++second.service.rev;
  second.service.at += 10000;
  await choose(second.page, 1, withoutPoints(second.service, dayRoute), second.service);
  await given(second.service, { ...overview, snapshotSeq: ++second.service.seq }, second.page.boot);
  assert.deepEqual([used(second.page.rows()), dayClock(second.page).asOf], [everybody, overview.asOf]);
});

test("a week that was chosen before anything had been read is read with the next overview", async t => {
  const { service, page } = await started(t);
  await given(service, withoutPoints(service, overviewRoute), page.boot);
  await choose(page, 7, withoutPoints(service, weekRoute), service);
  service.at += 5000;
  service.read();
  await page.boot();
  await page.range("answer");
  assert.deepEqual([page.context().rangeState.quotaDays, used(page.rows())], [7, everybody]);
});

for (const answer of ["empty", "older", "known"]) test("the overview has read the day while its answer was on the way: " + answer, async t => {
  const { service, page } = await started(t);
  await page.boot();
  const known = service.packet(dayRoute);
  if (answer === "known") await choose(page, 1, known, service);
  service.at += 95000;
  await page.week();
  const late = answer === "empty" ? withoutPoints(service, dayRoute) : answer === "older" ? service.packet(dayRoute) : known;
  const chosen = page.chooseDays(1);
  service.sign({ personal: { who: "a", used: 90 } });
  service.read();
  await page.boot();
  const rows = page.rows(), stamp = dayClock(page);
  await given(service, late, () => page.range("answer"));
  assert.ok(await chosen);
  assert.equal(page.rows(), rows);
  assert.deepEqual([personalAt(page), dayClock(page), page.context().rangeState.quotaError], [90, stamp, null]);
});

test("a range is asked for again when everybody in it has gone", async t => {
  const { service, page } = await started(t, { openai: null, school: null, google: null });
  const early = service.packet(overviewRoute);
  await given(service, early, page.boot);
  await page.week();
  await choose(page, 1);
  service.members = { anthropic: [], google: [] };
  await given(service, again(service, early), page.boot);
  await page.shows([], "signed out");
  assert.deepEqual(await choose(page, 7, withoutPoints(service, weekRoute, finished), service), { asked: true, ok: true });
  assert.deepEqual([page.context().rangeState.quotaDays, used(page.rows())], [7, []]);
});

// The next generation gives an instance of Antigravity another name, and nobody lists the accounts of OpenAI. Whoever cannot be
// told from a replacement leaves as soon as the service has finished.
for (const what of ["overview", "day"]) test("the first finished " + what + " of another generation has no point: who has been replaced leaves, the others keep their time", async t => {
  const { service, page } = await started(t);
  await page.boot();
  const stamp = dayClock(page);
  service.restart();
  await given(service, withoutPoints(service, overviewRoute), page.boot);
  await page.shows(everybody, "nothing has been read yet");
  assert.deepEqual(dayClock(page), stamp);
  service.sign({ google: { who: "h", used: null } });
  service.read();
  if (what === "overview") {
    await given(service, withoutPoints(service, overviewRoute, { ...finished, coverage: "partial" }), page.boot);
  } else {
    await page.week();
    await choose(page, 1, withoutPoints(service, dayRoute, { ...finished, coverage: "partial" }), service);
  }
  assert.deepEqual([used(page.rows()), dayClock(page)], [[5, 80], stamp]);
});

for (const first of ["nothing", "everybody else"]) test("the day of another generation has nothing of a replacement: an overview that had read "
    + first + " does not bring its predecessor back", async t => {
  const { service, page } = await started(t);
  await page.boot();
  service.restart();
  if (first === "nothing") await given(service, withoutPoints(service, overviewRoute), page.boot);
  service.sign({ google: { who: "h", used: null } });
  service.read();
  const overview = service.packet(overviewRoute);
  if (first !== "nothing") await given(service, again(service, overview), page.boot);
  assert.deepEqual(used(page.rows()), everybody, "the instance can still be the one of before");
  service.at += 1000;
  assert.deepEqual(await choose(page, 1), { asked: true, ok: true });
  assert.deepEqual(used(page.rows()), [5, 30, 80]);
  await given(service, again(service, overview), page.boot);
  assert.deepEqual(used(page.rows()), [5, 30, 80]);
});

// Both paths read the same inputs. The overview started a second later but missed one login.
for (const [first, value] of [["overview", 90], ["overview", 0], ["day", 90]])
  test(`the ${first} arrives first: keep the day's ${value}% and the overview's later Google sample through reopen`, async t => {
    const { service, page, memory } = await started(t, { school: null, openai: null });
    await page.boot();
    const original = personalLine(page).points;
    service.at += 95000;
    service.sign({ personal: { who: "a", used: value, silent: true } });
    service.read();
    await page.week();
    assert.equal(personalAt(page), value);
    const chosen = page.chooseDays(1), day = service.packet(dayRoute);
    const points = [...original, { ...original.at(-1), at: iso(service.at - 1000), usedPercent: value }];
    day.quotaHistory.find(row => row.provider === "anthropic").points = points;
    const sample = iso(service.at + 500);
    service.at += 1000;
    service.lines = service.lines.filter(line => line.place !== "personal");
    const overview = service.packet(overviewRoute);
    for (const panel of Object.values(overview.views)) {
      const line = panel.quotaHistory.find(row => row.provider === "google");
      if (line) line.points.push({ ...line.points.at(-1), at: sample, usedPercent: 65 });
    }
    overview.recordedThroughBySource.ag = sample;
    if (first === "day") [day.snapshotSeq, overview.snapshotSeq] = [overview.snapshotSeq, day.snapshotSeq];
    else await given(service, overview, page.boot);
    await given(service, day, () => page.range("answer"));
    assert.ok(await chosen);
    if (first === "day") await given(service, overview, page.boot);
    function check(p) {
      assert.deepEqual(personalLine(p).points, points);
      assert.deepEqual(dayClock(p), clockOf(overview));
      const visible = p.rows().find(row => row.provider === "google").points.filter(q => q.at <= dayClock(p).asOf);
      assert.equal(visible.at(-1).usedPercent, 65);
      assert.deepEqual(used(p.context().panel.history), used(p.rows()));
    }
    check(page);
    page.close();
    check(await open(t, service, memory));
  });

for (const route of ["day", "overview"]) for (const signOut of [false, true])
test(`a finished empty ${route} retires the previous boot's Google line${signOut ? " after the other login leaves" : ""}`, async t => {
  const { service, page, memory } = await started(t, { school: null, openai: null });
  await page.boot();
  service.restart({ forgets: true });
  service.sign({ google: { who: "h", used: null, silent: true } });
  service.read();
  const partial = again(service, service.packet(overviewRoute));
  await given(service, partial, page.boot);
  assert.deepEqual(used(page.rows()), [10, 80], "the new instance is still being read");
  const stamp = dayClock(page);
  service.at += 95000;
  if (route === "day") {
    service.sign({ google: { who: "h", used: 45, silent: true } });
    service.read();
    const week = service.packet(weekRoute), google = week.quotaHistory.find(row => row.provider === "google");
    google.points = [{ ...google.points[0], at: iso(service.at - 48 * hour) }];
    assert.ok((await choose(page, 7, week, service)).ok);
    assert.deepEqual(used(page.rows()), [45, 80]);
    if (signOut) service.members.anthropic = [];
    const empty = withoutPoints(service, dayRoute, finished);
    empty.quotaHistory[2] = { ...google, points: [] };
    assert.ok((await choose(page, 1, empty, service)).ok);
  } else {
    if (signOut) service.members.anthropic = [];
    await given(service, withoutPoints(service, overviewRoute, finished), page.boot);
  }
  const expected = signOut ? [] : [80];
  assert.deepEqual([used(page.rows()), used(page.context().panel.history)], [expected, expected]);
  if (expected.length) assert.deepEqual(dayClock(page), stamp);
  await given(service, again(service, partial), page.boot);
  assert.deepEqual(used(page.rows()), expected, "a repeated partial answer cannot bring the old instance back");
  page.close();
  assert.deepEqual(used((await open(t, service, memory)).rows()), expected);
});

for (const known of [true, false]) test("a finished day during a blank restart saves only a confirmed withdrawal, membership "
    + (known ? "checked" : "unknown"), async t => {
  const { service, page, memory } = await started(t, { school: null, openai: null });
  await page.boot();
  const stamp = dayClock(page), ledger = ledgerReadings(page);
  page.save();
  const writes = t.mock.method(memory, "set");
  service.restart({ forgets: true });
  await page.boot();
  assert.deepEqual(used(page.rows()), [10, 80]);
  service.sign({ google: { who: "h", used: 45, silent: true } });
  service.read();
  if (!known) service.members.google = null;
  const week = service.packet(weekRoute), google = week.quotaHistory.find(row => row.provider === "google");
  google.points = [{ ...google.points[0], at: iso(service.at - 48 * hour) }];
  assert.ok((await choose(page, 7, week, service)).ok);
  assert.deepEqual(used(page.rows()), [45, 80]);
  page.save();
  assert.equal(writes.mock.callCount(), 0);
  const empty = withoutPoints(service, dayRoute, finished);
  empty.quotaHistory[2] = { ...google, points: [] };
  const expected = known ? [80] : [10, 80];
  for (let i = 0; i < 2; ++i) {
    assert.deepEqual(await choose(page, 1, empty, service), { asked: true, ok: true });
    assert.deepEqual([used(page.rows()), used(page.context().panel.history), dayClock(page)], [expected, expected, stamp]);
    for (let hide = 0; hide < 10; ++hide) page.save();
  }
  page.close();
  const next = await open(t, service, memory);
  assert.deepEqual([used(next.rows()), dayClock(next)], [expected, stamp]);
  assert.deepEqual(ledgerReadings(next), ledger);
  assert.equal(writes.mock.calls.filter(call => call.arguments[0] === glance).length, known ? 1 : 0);
});

for (const membership of ["replacement", "unknown", "unknown after pending list", "same"]) test("a finished overview with points checks the newer pending day, "
    + membership, async t => {
  const original = membership === "same" ? 0 : 10;
  const { service, page, memory } = await started(t, { school: null, openai: null, google: { who: "g", used: original } });
  await page.boot();
  const first = service.members.google[0].scopeKey;
  service.restart({ forgets: true });
  await page.boot();
  service.sign({ google: { who: "h", used: null, silent: true } });
  service.read();
  if (membership === "same") service.members.google[0].scopeKey = first;
  const pool = { provider: "google", scopeKey: service.members.google[0].scopeKey, poolKey: "week",
    pool: { groupName: "Gemini Models", windowSeconds: 604800 }, points: [], reasons: ["no_history"] };
  if (membership === "unknown") service.members.google = null;
  const overview = service.packet(overviewRoute);
  if (membership === "unknown after pending list") overview.historyMembers.google = null;
  for (const panel of Object.values(overview.views))
    panel.quotaHistory = panel.quotaHistory.map(line => line.provider === "google" ? pool : line);
  service.at += 1000;
  const day = { ...service.packet(dayRoute), refreshState: "refreshing", refreshPending: true };
  day.quotaHistory[2] = pool;
  [overview.snapshotSeq, day.snapshotSeq] = [day.snapshotSeq, overview.snapshotSeq];
  assert.ok((await choose(page, 1, day, service)).ok);
  assert.deepEqual(used(page.rows()), [original, 80]);
  await given(service, overview, page.boot);
  const expected = membership === "replacement" ? [80] : [original, 80];
  const check = p => assert.deepEqual([used(p.rows()), used(p.context().panel.history), dayClock(p)],
    [expected, expected, clockOf(day)]);
  check(page);
  page.close();
  check(await open(t, service, memory));
});
