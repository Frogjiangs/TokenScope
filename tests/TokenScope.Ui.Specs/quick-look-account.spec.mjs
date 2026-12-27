// The quick look when Codex signs in to an account whose last reading is older than what the packet has of the account before.
import assert from "node:assert/strict";
import test, { afterEach, beforeEach, mock } from "node:test";
import { mountQuickLook } from "../../src/TokenScope.App/wwwroot/quick-look.js";
import { createSupplierStore } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { bootstrap, wirePacket } from "./supplier-store.spec.mjs";
import { quotaOfWindows } from "./quota-list.mjs";

globalThis.MutationObserver ??= class { observe() {} disconnect() {} };
const minute = 60000, hour = 60 * minute, noon = Date.parse("2026-12-21T17:00:00Z");
const iso = (delta = 0) => new Date(Date.now() + delta).toISOString();
const plain = html => html.replace(/<[^>]*>/g, " ").replace(/\s+/g, " ").trim();
const settle = async () => { for (let i = 0; i < 30; i++) await Promise.resolve(); };
beforeEach(() => mock.timers.enable({ apis: ["Date", "setTimeout"], now: noon }));
afterEach(() => mock.timers.reset());
const row = (minutes, windowName, remainingPercent, ago) => ({ provider: "openai", slot: "current", minutes, windowName, source: "codex_app_server_v2", remainingPercent, state: "current",
  observedAt: iso(-ago), resetAt: iso(minutes === 300 ? 2 * hour : 50 * hour), validUntil: iso(15 * minute - ago) });

async function opened(t) {
  const doc = new EventTarget(), view = Object.assign(new EventTarget(), { scrollTo() {}, requestAnimationFrame() {} });
  const el = extra => Object.assign(new EventTarget(), { hidden: false, setAttribute() {}, removeAttribute() {}, toggleAttribute() {}, before() {}, ...extra });
  const deck = { innerHTML: "", contains: () => false, querySelectorAll: () => [] };
  const ids = { "quick-look-toggle": el(), "overview-dashboard": el(), "quick-look": el({ querySelector: () => deck, querySelectorAll: () => [] }) };
  Object.assign(doc, { hidden: false, defaultView: view, body: { dataset: { providerView: "overview", view: "full" }, prepend() {} }, getElementById: id => ids[id] });
  let answer, seq = 0;
  const store = createSupplierStore({ now: () => Date.now(), navigationId: "test", includeQuickLook: true, fetchJson: async () => answer });
  const leave = mountQuickLook(doc, store, { getItem: () => '{"enabled":true}', setItem() {} }, () => {});
  t.after(() => { leave(); store.dispose(); });
  return {
    async packet(rows, scopeEpoch = 1) {
      answer = wirePacket(bootstrap, { at: Date.now(), snapshotSeq: ++seq, scopeEpoch, quota: quotaOfWindows(rows), quickLook: { asOf: iso(), dayEndsAt: new Date(noon + 12 * hour).toISOString(),
        deepSeekToday: 1, deepSeekCoverage: "complete", rows: [] } });
      await store.request(bootstrap, { force: true });
      await settle();
    },
    async frame(rows, scopeEpoch = 1) { store.receiveQuota({ bootId: store.fence().bootId, scopeEpoch, quota: quotaOfWindows(rows) }); await settle(); },
    async live(rows, scopeEpoch = 1) { store.figures.stream(rows, store.fence().bootId + "/" + scopeEpoch); await settle(); },
    // What variant-loader.js does when /live names another login than the packets: only windows that end with one of its own stay.
    async only(rows) { store.figures.only("openai", rows && (figure => rows.some(row => row.resetAt === figure.resetsAt))); await settle(); },
    get codex() { return plain("<i " + deck.innerHTML.split('data-ql-row="openai-current"')[1].split('<span class="ql-caret"')[0]); },
  };
}

test("quick look: another login of Codex leaves nothing of the one before, also while the service has not noticed it", async t => {
  const h = await opened(t), before = [row(300, "secondary", 70, 5000), row(10080, "primary", 46, 5000)];
  await h.packet(before);
  assert.match(h.codex, /剩余 70% .*剩余 46% /);
  const own = [row(300, "secondary", 91, 60000), row(10080, "primary", 83, 60000)].map((row, i) => ({ ...row, resetAt: iso((i ? 60 : 1) * hour) }));
  await h.only(own);
  assert.doesNotMatch(h.codex, /70%|46%/, h.codex);
  await h.live(own);
  assert.match(h.codex, /剩余 91% .*剩余 83% /, "older than what was there, but its own");
  await h.packet(before);
  await h.frame(before);
  assert.doesNotMatch(h.codex, /70%|46%/, "a packet and a frame from before the service noticed: " + h.codex);
  await h.packet(own.map(row => ({ ...row, remainingPercent: row.remainingPercent - 1, observedAt: iso(-1000) })), 2);
  await h.only(null);
  assert.match(h.codex, /剩余 90% .*剩余 82% /, "the service noticed: " + h.codex);
});
