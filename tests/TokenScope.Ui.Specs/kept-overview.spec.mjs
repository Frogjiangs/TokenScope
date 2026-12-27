// The tables below the overview cards keep what they have shown. Every other packet of a busy service can lack a
// supplier's row, its numbers or its ledger; the last ones stay, by name and time, until something newer is there.
import assert from "node:assert/strict";
import test from "node:test";
import { createOverviewView } from "../../src/TokenScope.App/wwwroot/overview-dashboard.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { createShelf } from "../../src/TokenScope.App/wwwroot/last-replies.js";
import { ACCOUNT_LABELS, createGlanceShell } from "../../src/TokenScope.App/wwwroot/glance-shell.js";
import { formatTokens, formatPercent, modelSeries, number } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";

import { quotaOf } from "./quota-list.mjs";

const minute = 60000, hour = 3600000, noon = Date.parse("2026-12-21T12:00:00Z");
const vendors = ["openai", "anthropic", "google", "deepseek"];
const iso = at => new Date(at).toISOString();
const clock = at => iso(at).slice(11, 16);

class Node extends EventTarget {
  children = new Map(); dataset = {}; innerHTML = ""; textContent = ""; hidden = false;
  constructor(ownerDocument) { super(); this.ownerDocument = ownerDocument; }
  querySelector(selector) {
    if (!this.children.has(selector)) this.children.set(selector, new Node(this.ownerDocument));
    return this.children.get(selector);
  }
  querySelectorAll() { return []; }
  contains() { return false; }
  setAttribute() {} removeAttribute() {} toggleAttribute() {}
  getBoundingClientRect() { return { width: 600, height: 152, left: 0, top: 0 }; }
}

// The real store and the real view on one clock. next() is the answer of the service.
function page(t, { memory = null, seq = 0 } = {}) {
  if (!memory) t.mock.timers.enable({ apis: ["Date"], now: noon });
  memory ??= new Map();
  let next, list = [];
  const store = createSupplierStore({ now: () => Date.now(), navigationId: "spec", includeQuickLook: true, schedule: { timeout: () => 0, cancel() {} },
    fetchJson: async () => { const answer = next(); if (answer instanceof Error) throw answer; return structuredClone(answer); } });
  const doc = { activeElement: null }, root = new Node(doc);
  const lastReplies = createShelf({ storage: { getItem: key => memory.get(key) ?? null, setItem: (key, value) => memory.set(key, value) }, owner: () => store.fence() });
  const view = createOverviewView(root, { store, shell: createGlanceShell(doc), accountLabels: ACCOUNT_LABELS, charts: false, lastReplies,
    format: { formatTokens, formatPercent, modelSeries, number, localZone: () => "UTC", resetLabel: value => iso(value).slice(11, 16),
      windowLabel: seconds => seconds === 18000 ? "5 小时" : "每周" } });
  t.after(() => { view.dispose(); store.dispose(); });
  view.render();
  const html = id => root.querySelector(`#${id} [data-live]`).innerHTML;
  const cells = table => [...table.split("<tbody>")[1].split("</tbody>")[0].matchAll(/<tr>(.*?)<\/tr>/gs)]
    .map(([, row]) => [...row.matchAll(/<t[hd][^>]*>(.*?)<\/t[hd]>/gs)].map(([, cell]) => cell));
  const h = {
    store, root, html,
    pools: provider => cells(html("ov-compare").split(`id="ov-compare-${provider}"`)[1].split("</section>")[0]),
    period: name => cells(html("ov-breakdown")).find(([label]) => label === name),
    models: () => cells(html("ov-models48h")),
    lines: provider => html("ov-compare").split(`id="ov-compare-${provider}"`)[1].split("</section>")[0].split("</table>")[1],
    tick(ms) { t.mock.timers.tick(ms); store.figures.tick(); view.render(); },
    // `away`: another page is open.
    async answer(packet, { away = false } = {}) {
      next = () => packet;
      const outcome = await store.request("/api/v1/overview/bootstrap", { force: true });
      if (away) view.note(); else view.render();
      return outcome;
    },
    // The page is closed and opened again with what the browser kept of it.
    again() { lastReplies.save(); view.dispose(); return page(t, { memory, seq }); },
    async fail(status = 500) { return h.answer(Object.assign(new Error("failed"), { status })); },
    // One packet of the service. Rows and ledgers that a case leaves out are as in its last answer.
    packet({ rows = [...openai(), ...claude(), ...google()], tokens = {}, models, epoch = 0, boot = "host-a", coverage = "partial" } = {}) {
      seq++;
      const at = Date.now(), asOf = iso(at), midnight = Date.parse(asOf.slice(0, 10));
      const usage = Object.entries({ today: midnight, yesterday: midnight - 24 * hour, "7d": midnight - 6 * 24 * hour,
        "30d": midnight - 29 * 24 * hour, "90d": midnight - 89 * 24 * hour, "48h": at - 48 * hour, all: null }).map(([period, from]) => {
        const parts = vendors.map((provider, i) => {
          const exact = tokens[provider] === undefined ? (i + 1) * 1000 + seq : tokens[provider];
          return { provider, exact, nativeExact: null, t3Unique: null, pendingKnown: null, mismatchCount: 0,
            coverage: exact === null ? "unavailable" : "complete", reasons: exact === null ? ["native_coverage_unknown"] : [] };
        });
        const known = parts.filter(p => p.exact !== null);
        return { period, from: from && iso(from), to: asOf, exact: known.length ? known.reduce((sum, p) => sum + p.exact, 0) : null,
          openaiEstimatedDelta: null, parts, coverage: known.length === 4 ? "complete" : known.length ? "partial" : "unavailable", reasons: [] };
      });
      const models48h = models ?? (tokens.openai === null ? [] : [{ provider: "openai", model: "gpt-6.3-astra", exact: 7000 + seq, reasons: [] }]);
      const panel = provider => ({ balances: rows.filter(b => !provider || b.provider === provider), usage: provider ? [] : usage,
        quotaHistory: [], tokenFlow: [], models48h: models48h.filter(m => !provider || m.provider === provider), reasons: [] });
      return { schemaVersion: 1, bootId: boot, scopeEpoch: epoch, snapshotSeq: seq, inputRevisions: { codex: seq, claude: seq, t3: seq, ag: seq, backfill: 0 },
        asOf, validUntil: null, coverage, refreshState: "ready", refreshPending: false, reasons: [], tz: "UTC", scope: "all",
        quota: list = quotaOf(rows.filter((row, i) => row.poolKey && rows.findIndex(other => other.poolKey === row.poolKey) === i).map(row => ({ ...row,
          pool: { five: { slot: "school", scope: "five_hour" }, week: { slot: "personal", scope: "weekly_all" },
            "gemini-week": { groupName: "Gemini Models", windowSeconds: 604800 } }[row.poolKey] })), list),
        recordedThroughBySource: { codex: asOf, claude: asOf, t3: asOf, ag: asOf }, defaultView: "overview",
        views: { overview: panel(), ...Object.fromEntries(vendors.map(v => [v, panel(v)])) } };
    },
  };
  return h;
}

function row(provider, fields) {
  const read = Date.now() - minute;
  const b = { provider, scopeKey: null, slot: null, poolKey: null, model: null, observedAt: iso(read), resetAt: iso(noon + 3 * hour),
    usedPercent: null, remainingPercent: null, fullTokens: null, remainingTokens: null, limitingFamilies: [], state: "active",
    basis: "native", validUntil: iso(read + 15 * minute), reasons: [], ...fields };
  return { ...b, usedPercent: b.usedPercent ?? (b.remainingPercent === null ? null : 100 - b.remainingPercent) };
}
const nothing = { observedAt: null, resetAt: null, validUntil: null, state: "unavailable", basis: "gap" };
const gap = (provider, model, fields = {}) => row(provider, { ...nothing, model, reasons: ["balance_unavailable"], ...fields });
const openai = (left = 46, { tokens = true, ...fields } = {}) => ["gpt-6.3-astra", "gpt-6.2-sol"].map((model, i) => row("openai", {
  scopeKey: "current", poolKey: "primary", model, remainingPercent: left, basis: tokens ? "preview" : "native",
  ...(tokens ? { remainingTokens: left * 1000001 + i, fullTokens: 100000100 + i } : { reasons: ["estimate_unavailable"] }), ...fields }));
const missing = [gap("openai", "gpt-6.3-astra"), gap("openai", "gpt-6.2-sol")];
const session = (left = 93.4, fields = {}) => row("anthropic", { scopeKey: "school-a", slot: "school", poolKey: "five", model: "claude-opus-5-6",
  limitingFamilies: ["opus"], remainingPercent: left, ...fields });
const week = (left = 71, fields = {}) => row("anthropic", { scopeKey: "personal-a", slot: "personal", poolKey: "week", model: "claude-opus-5-6",
  limitingFamilies: ["opus", "fable"], remainingPercent: left, resetAt: iso(noon + 60 * hour), ...fields });
const claude = () => [session(), week()];
const google = (left = 96.5, fields = {}) => [row("google", { scopeKey: "instance-1", poolKey: "gemini-week", remainingPercent: left, resetAt: iso(noon + 90 * hour), ...fields })];

test("each pool has one row with its figure; one that is not read stays as the last one, by its time", async t => {
  const h = page(t), at = clock(noon - minute);
  await h.answer(h.packet());
  assert.deepEqual(["openai", "anthropic", "google"].map(provider => h.pools(provider).length), [1, 2, 1]);
  assert.equal(h.pools("openai")[0][1], "46%");
  h.tick(10000);
  await h.answer(h.packet({ rows: [...openai(null, { tokens: false, state: "disconnected" }), ...claude(), ...google()] }));
  assert.match(h.pools("openai")[0][1], new RegExp(`^上次 46% · (12/21 )?${at}$`));
  assert.ok(h.pools("anthropic").some(cells => cells.includes("93.4%")), "nobody else is affected");
  await h.fail();
  assert.match(h.pools("openai")[0][1], /^上次 46%/, "a failed request changes nothing");
  await h.answer(h.packet({ rows: [...openai(0), ...claude(), ...google()] }));
  assert.equal(h.pools("openai")[0][1], "0%", "a real zero is shown at once");
});

test("the clock alone makes a reading the last one and ends it with its period", async t => {
  const h = page(t);
  await h.answer(h.packet());
  h.tick(16 * minute);
  assert.match(h.pools("openai")[0][1], /^上次 46%/);
  h.tick(3 * hour);
  assert.match(h.pools("openai")[0].join(" "), /已重置，等新读数.*上次 46%/);
  assert.match(h.pools("google")[0][1], /^上次 96\.5%/, "its own period goes on");
});

test("another run of the service leaves the last ones, another account takes nothing over", async t => {
  const h = page(t);
  await h.answer(h.packet());
  await h.answer(h.packet({ boot: "host-b", rows: [...openai(45), session(80, { scopeKey: "school-b" }), week(null, { scopeKey: "personal-b" }), ...google()] }));
  assert.equal(h.pools("openai")[0][1], "45%");
  const text = h.pools("anthropic").flat().join(" ");
  assert.match(text, /80%/);
  assert.match(text, /暂无读数/);
  assert.doesNotMatch(text, /93\.4%|71%/);
});

test("a packet that comes while another page is open brings the numbers that stay when the service begins anew", async t => {
  const h = page(t), none = Object.fromEntries(vendors.map(v => [v, null]));
  await h.answer(h.packet());
  const drawn = ["ov-compare", "ov-breakdown", "ov-models48h"].map(h.html);
  await h.answer(h.packet({ rows: [...openai(40), session(80), week(), ...google()], tokens: { google: 99 }, models: [{ provider: "openai", model: "gpt-6.3-astra", exact: 12345, reasons: [] }] }), { away: true });
  assert.deepEqual(["ov-compare", "ov-breakdown", "ov-models48h"].map(h.html), drawn, "nothing is drawn meanwhile");
  await h.answer(h.packet({ boot: "host-b", rows: [...openai(null, { tokens: false, state: "disconnected" }), session(null, { state: "disconnected" })], tokens: none, coverage: "unavailable" }));
  assert.match(h.pools("openai")[0][1], /^上次 40%/);
  assert.match(h.pools("anthropic")[0][2], /^上次 80%/);
  assert.match(h.period("今日")[4], /^99（/);
  assert.match(h.html("ov-models48h"), /12,345/);
});

test("the usage of a ledger that cannot be read stays, by its time, while the others go on", async t => {
  const h = page(t);
  await h.answer(h.packet());
  h.tick(minute);
  await h.answer(h.packet({ tokens: { anthropic: null } }));
  assert.deepEqual(h.period("今日").slice(1, 6), [`10,007（含 Anthropic ${clock(noon)}）`, "1,002", `2,001（${clock(noon)}）`, "3,002", "4,002"]);
  assert.match(h.period("今日").at(-1), new RegExp(`Anthropic：${clock(noon)} 的读数，来源不可用`));
  await h.answer(h.packet({ tokens: Object.fromEntries(vendors.map(v => [v, null])), coverage: "unavailable" }));
  assert.equal(h.period("近 7 天")[1], `10,007（${clock(noon + minute)}）`);
  assert.equal(h.period("近 7 天")[3], `2,001（${clock(noon)}）`);
  assert.deepEqual(h.models().map(r => [r[0], r[1], r[2].includes(clock(noon + minute) + " 的读数")]), [["OpenAI · gpt-6.3-astra", "7,002", true]]);
  await h.answer(h.packet());
  assert.deepEqual(h.period("今日").slice(1, 6), ["10,016", "1,004", "2,004", "3,004", "4,004"]);
  assert.doesNotMatch(h.html("ov-breakdown") + h.html("ov-models48h"), /的读数/);
});

test("the numbers of yesterday are not shown as today's after midnight", async t => {
  const h = page(t);
  h.tick(12 * hour - minute);
  await h.answer(h.packet());
  h.tick(2 * minute);
  await h.answer(h.packet({ tokens: Object.fromEntries(vendors.map(v => [v, null])), coverage: "unavailable" }));
  assert.equal(h.period("今日")[1], "未核");
  assert.match(h.period("全部历史")[1], /^10,004（12\/\d\d 23:59）$/, "the total since the beginning goes on, by its day");
});

test("no model at all is an answer from a ledger that was read", async t => {
  const h = page(t);
  await h.answer(h.packet());
  await h.answer(h.packet({ models: [] }));
  assert.ok(h.models().every(r => r[1] === "未核"), "nothing was used in the last 48 hours");
});
