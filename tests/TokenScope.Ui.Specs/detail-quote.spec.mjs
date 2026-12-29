// The Claude and Google pages show the same conversions as the overview, beside their own copy of the readings.
// Nothing that these pages have shown may vanish before something newer takes its place either.
import assert from "node:assert/strict";
import { test } from "node:test";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";
import { createAnthropicVariantView, createGoogleVariantView } from "../../src/TokenScope.App/wwwroot/variants/v3/provider-views.js";
import { createConversions, createQuotaFigures } from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import { quotaOf } from "./quota-list.mjs";

const start = Date.parse("2026-12-21T15:00:00Z"), minute = 60000, hour = 60 * minute;
const iso = time => time == null ? null : new Date(time).toISOString();

class Part extends EventTarget {
  dataset = {};
  parts = new Map();
  innerHTML = "";
  querySelector(selector) {
    if (selector.startsWith(".v3-ledger")) return null;
    if (!this.parts.has(selector)) this.parts.set(selector, new Part());
    return this.parts.get(selector);
  }
  insertAdjacentHTML() {}
  setAttribute() {}
  removeAttribute() {}
  contains() { return false; }
}

// One limit of each vendor: its row in the list of figures, the page's own packet, and the conversion reply for a reading.
const pages = {
  "Claude account": {
    view: createAnthropicVariantView, card: "#an-r1b", reset: start + 48 * hour, account: "account-a", life: 15,
    row: () => ({ provider: "anthropic", pool: { slot: "personal", scope: "weekly_all" } }),
    show(ctx, { percent, observedAt, resetAt, account, ...pool }) {
      ctx.schemeB = { header: { asOf: iso(start) }, accounts: [{ slot: "personal", scopeKey: account, state: "ready", reasons: [], models48h: [],
        pools: [{ poolKey: "week", scope: "weekly_all", state: "active", source: "t3_provider_log", remainingPercent: percent,
          usedPercent: 100 - percent, observedAt: iso(observedAt), resetAt: iso(resetAt), ...pool }],
        bottlenecks: [{ family: "opus", remainingPercent: percent, limitingPoolKeys: ["week"], applicablePoolKeys: ["week"] }] }] };
    },
    reply: (reading, tokens) => ({ anthropic: { accounts: [{ slot: "personal", windowScope: "weekly_all", ...reading, models: tokens == null ? []
      : [{ modelId: "claude-opus-5-6", remainingPercent: reading.remainingPercent, resetsAt: reading.resetsAt, leftTokens: tokens, roundTokens: 9000 }] }] } }),
  },
  "Google window": {
    view: createGoogleVariantView, card: "#gg-r1a", reset: start + 72 * hour, account: "instance-a", life: 17,
    row: kind => ({ provider: "google", pool: { groupName: "Gemini Models", windowSeconds: kind === "5h" ? 18000 : 604800 } }),
    show(ctx, { percent, observedAt, resetAt, account, kind = "weekly", ...pool }) {
      ctx.agObs = { header: { asOf: iso(start) }, usage: [], instances: [{ instanceKey: account, state: "ready", reasons: [],
        pools: [{ poolKey: "week", instanceKey: account, groupName: "Gemini Models", windowSeconds: kind === "5h" ? 18000 : 604800, history: [], transitions: [],
          current: { remainingPercent: percent, usedPercent: 100 - percent, checkedAt: iso(observedAt), resetAt: iso(resetAt) }, ...pool }] }] };
    },
    reply: (reading, tokens, kind = "weekly") => ({ google: { windows: [{ windowKind: kind, ...reading,
      ...(tokens == null ? {} : { leftTokens: tokens, roundTokens: 9000 }) }] } }),
  },
};

function open(t, name) {
  t.mock.timers.enable({ apis: ["setTimeout", "Date"], now: start });
  const page = pages[name], root = new Part(), figures = createQuotaFigures(), conversions = createConversions();
  let view, list = [], last = { percent: 88, observedAt: start - 6 * minute, resetAt: page.reset, account: page.account };
  const ctx = { cards, tz: "UTC", accountLabels: {}, format: { formatTokens: String, number: String }, figures, conversions,
    store: { header() {}, outcome() {} }, panel: { header: { asOf: iso(start) }, balances: [], models: [] } };
  view = page.view(root, ctx);
  t.after(() => { view.dispose(); figures.dispose(); });
  const run = async () => { view.refreshEstimates(); await Promise.resolve(); await Promise.resolve(); };
  return {
    ctx, take: reply => conversions.take({ openai: { models: [] }, anthropic: { accounts: [] }, google: { windows: [] }, ...reply }),
    // `state` and `none` are of this list only.
    async read({ state = "active", none = false, ...change } = {}) {
      page.show(ctx, last = { ...last, ...change });
      figures.take(list = quotaOf([{ ...page.row(last.kind), scopeKey: last.account, state, remainingPercent: none ? null : last.percent,
        observedAt: last.observedAt, resetAt: last.resetAt }], list));
      await run();
    },
    async answer(tokens, change = {}) {
      const { percent, observedAt, resetAt, kind } = { ...last, ...change };
      this.take(page.reply({ remainingPercent: percent, observedAt: iso(observedAt), resetsAt: iso(resetAt) }, tokens, kind));
      await run();
    },
    async tick(ms) { t.mock.timers.tick(ms); await Promise.resolve(); },
    root: () => [...root.parts.values()].map(part => part.querySelector(".glance-body").innerHTML).join(" "),
    // The converted card only: the lists beside it show the page's own readings at any time.
    text: () => (root.querySelector(page.card).querySelector(".glance-body").innerHTML.split(/class="v3-cards balance-spotlight/)[1] ?? "")
      .replace(/<footer[\s\S]*/, "").replace(/<[^>]*>/g, " ").replace(/\s+/g, " "),
  };
}

for (const name of Object.keys(pages)) {
  test(name + ": a newer reading leaves the Tokens on screen, named by the percentage and time they were made from", async t => {
    const page = open(t, name);
    await page.read();
    await page.answer(4905);
    assert.match(page.text(), /约 4905/);
    assert.match(page.text(), /88%/);
    await page.read({ percent: 87.6, observedAt: start - 1000 });
    assert.match(page.text(), /88% · 14:54.*约 4905/, "The Tokens left the screen before the next ones were there.");
    await page.tick(20000);
    await page.read();
    assert.match(page.text(), /88% · 14:54.*约 4905/);
    await page.answer(5107);
    assert.match(page.text(), /87\.6%.*约 5107/);
    assert.doesNotMatch(page.text(), /88%/);
  });

  test(name + ": the same percentage read again keeps its conversion", async t => {
    const page = open(t, name);
    await page.read();
    await page.answer(4905);
    await page.read({ observedAt: start - 1000 });
    await page.tick(5000);
    assert.match(page.text(), /约 4905/);
  });

  test(name + ": a conversion made from a newer reading than the one on the card waits for it", async t => {
    const page = open(t, name);
    await page.read();
    await page.answer(4905);
    await page.answer(5107, { percent: 87.6, observedAt: start - 1000 });
    assert.match(page.text(), /88%.*约 4905/);
    assert.doesNotMatch(page.text(), /5107|87\.6%/);
    await page.read({ percent: 87.6, observedAt: start - 1000 });
    assert.match(page.text(), /87\.6%.*约 5107/);
  });

  for (const [what, change] of [
    ["a true zero", { percent: 0 }], ["another run of the window", { resetAt: pages[name].reset + hour }],
  ]) test(name + ": " + what + " takes the old Tokens away at once", async t => {
    const page = open(t, name);
    await page.read();
    await page.answer(4905);
    await page.read({ percent: 87.6, observedAt: start - 1000, ...change });
    assert.doesNotMatch(page.text(), /4905/);
    assert.doesNotMatch(page.text(), /88% ·/);
  });

  for (const [what, change] of [["a reading without a number", { none: true }], ["a lost source", { none: true, state: "disconnected" }], ["a conflict", { none: true, state: "conflict" }]])
    test(name + ": " + what + " leaves the last reading on screen", async t => {
      const page = open(t, name);
      await page.read();
      await page.answer(4905);
      await page.read(change);
      await page.tick(20 * minute);
      await page.read(change);
      if (change.state === "conflict") {
        assert.match(page.text(), /来源不一致/);
        assert.doesNotMatch(page.text(), /4905/);
      } else assert.match(page.text(), /88% · 14:54.*约 4905/);
      assert.match(page.root(), /上次 88% · 14:54/);
      await page.read({ percent: 87.6, observedAt: start + 20 * minute });
      assert.match(page.text(), /约 4905/);
      assert.doesNotMatch(page.root(), /上次 88%/);
    });

  test(name + ": after its reset the old number only stands as the one before the reset", async t => {
    const page = open(t, name);
    await page.read({ resetAt: start + 5 * minute });
    await page.answer(4905);
    assert.match(page.text(), /约 4905/);
    await page.tick(6 * minute);
    await page.read();
    assert.doesNotMatch(page.text(), /4905/);
    assert.match(page.text(), /已重置，等新读数.*上次 88% · 14:54/);
  });

  test(name + ": a reply without a conversion leaves the earlier one", async t => {
    const page = open(t, name);
    await page.read();
    await page.answer(4905);
    await page.read({ percent: 87.6, observedAt: start - 1000 });
    await page.answer(null);
    assert.match(page.text(), /88% · 14:54.*约 4905/);
  });

  test(name + ": a group that has outlived its reading stays, marked as the last one", async t => {
    const page = open(t, name);
    await page.read({ observedAt: start - (pages[name].life - 1) * minute });
    await page.answer(4905);
    assert.match(page.text(), /88% (?!·).*约 4905/);
    await page.tick(2 * minute);
    await page.read();
    assert.match(page.text(), /88% · 14:4\d.*约 4905/);
    await page.read({ percent: 87.6, observedAt: start + 2 * minute - 1000 });
    assert.match(page.text(), /约 4905/);
  });
}

test("Google window: an unused five-hour window keeps its conversion while its end moves with each reading", async t => {
  const page = open(t, "Google window"), unused = at => ({ kind: "5h", percent: 100, observedAt: at, resetAt: at + 5 * hour + 20000 });
  await page.read(unused(start - 6 * minute));
  await page.answer(9000);
  await page.read(unused(start - 3 * minute));
  assert.match(page.text(), /约 9000/);
  await page.read({ ...unused(start - 500), percent: 99.8 });
  assert.match(page.text(), /5 小时 100% · 14:54.*约 9000/, "The first use of the window gives it its end. The run is the same one.");
  await page.read({ ...unused(start), percent: 60, resetAt: start + 2 * hour });
  assert.doesNotMatch(page.text(), /约 9000/, "This run was in use before the unused window was read.");
});

test("Claude account: a conversion for a session that this page does not list yet leaves the week on screen", async t => {
  const page = open(t, "Claude account");
  await page.read();
  await page.answer(4905);
  page.take({ anthropic: { accounts: [{ slot: "personal", windowScope: "five_hour", remainingPercent: 99, observedAt: iso(start - 1000),
    resetsAt: iso(start + 5 * hour), models: [{ modelId: "claude-opus-5-6", remainingPercent: 99, resetsAt: iso(start + 5 * hour), leftTokens: 990, roundTokens: 1000 }] }] } });
  await page.read();
  assert.match(page.text(), /7 天额度 88%.*约 4905/);
  assert.doesNotMatch(page.text().split("Fable")[0], /未报告|990/);
});
