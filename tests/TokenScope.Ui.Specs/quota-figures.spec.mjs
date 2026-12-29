import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { basisText, claudeFigureId, claudeLimit, createConversions, createQuotaFigures, figureFor, googleFigureId, pageFigures, quotaState, quotaUntil } from "../../src/TokenScope.App/wwwroot/quota-figures.js";

const table = JSON.parse(readFileSync(new URL("../quota-states.json", import.meta.url), "utf8")).cases;
const start = Date.parse("2026-12-22T12:00:00Z");
const iso = minutes => new Date(start + minutes * 60000).toISOString();
const figure = (id, change = {}) => ({ id, provider: "anthropic", slot: "personal", minutes: 10080, left: 40,
  readAt: iso(0), staleAt: iso(15), resetsAt: iso(60), hold: null, ...change });

// QuotaFigureSpecs.cs holds the server to the same table.
test("the page follows the server's figure table with one minute of browser clock tolerance", () => {
  for (const { name, state, until, now, ...facts } of table) {
    if (name === "read after this moment" && Date.parse(facts.readAt) - Date.parse(now) <= 60000) {
      assert.equal(quotaState(facts, Date.parse(now)), "current", "within 60s forward clock tolerance");
      assert.equal(quotaUntil(facts, Date.parse(now)), facts.staleAt);
      continue;
    }
    assert.equal(quotaState(facts, Date.parse(now)), state, name);
    assert.equal(quotaUntil(facts, Date.parse(now)), until, name);
  }
});

// Domain/QuotaFigure.cs allows a reading up to 60 seconds ahead of our clock and rejects anything farther ahead.
test("a reading up to sixty seconds ahead is current, and anything farther ahead is rejected", () => {
  const ahead = (ms, change = {}) => figure("claude.personal.5h", {
    readAt: new Date(start + ms).toISOString(),
    staleAt: new Date(start + ms + 15 * 60000).toISOString(),
    resetsAt: iso(60),
    ...change,
  });

  for (const ms of [1_000, 30_000, 60_000]) {
    const f = ahead(ms);
    assert.equal(quotaState(f, start), "current", `${ms}ms ahead`);
    assert.equal(quotaUntil(f, start), f.staleAt, `${ms}ms ahead until`);
  }
  assert.equal(quotaState(ahead(60_000, { left: 100, resetsAt: null }), start), "idle", "60s ahead idle");
  assert.equal(quotaState(ahead(1_000, { resetsAt: iso(0) }), start), "reset", "reset time keeps zero tolerance");
  assert.equal(quotaUntil(ahead(1_000, { resetsAt: iso(0) }), start), null, "reset until");

  for (const ms of [60_001, 61_000, 300_000]) {
    const f = ahead(ms);
    assert.equal(quotaState(f, start), "none", `${ms}ms ahead must be rejected`);
    assert.equal(quotaUntil(f, start), null, `${ms}ms ahead until must be null`);
  }

  const time = clock(), figures = createQuotaFigures(time);
  figures.take([ahead(1_000), ahead(60_000, { id: "claude.personal.7d" }), ahead(60_001, { id: "claude.school.5h" })]);
  assert.equal(figures.get("claude.personal.5h").state, "current");
  assert.equal(figures.get("claude.personal.7d").state, "current");
  assert.equal(figures.get("claude.school.5h").state, "none");
  assert.equal(figures.get("claude.school.5h").until, null);
});

// The names that QuotaFigureSpecs.cs holds the server to. A pool that the page calls otherwise is one without a reading.
test("the page asks for a pool by the name the server gives it", () => {
  assert.deepEqual([["five_hour"], ["weekly_all"], ["weekly_opus"], ["weekly_scoped", "Fable 5"], ["weekly_scoped", "Opus"], ["weekly_scoped", null]]
    .map(([scope, model]) => claudeFigureId("personal", scope, model)), ["claude.personal.5h", "claude.personal.7d", "claude.personal.7d.opus",
    "claude.personal.7d.scoped-fable-5", "claude.personal.7d.scoped-opus", "claude.personal.7d.scoped"]);
  const name = (index, windowSeconds, groupName, poolName = null) => googleFigureId(index, { groupName, poolName, windowSeconds });
  assert.deepEqual([name(0, 604800, "Gemini Models"), name(1, 604800, "Gemini Models"), name(0, 18000, "Claude and GPT"), name(0, 604800, "Claude and GPT"),
    name(0, 18000, null, "Claude Sonnet"), name(0, 18000, null, "GPT-OSS"), name(0, 18000, null, "Gemini Pro")],
  ["google.gemini.7d", "google-2.gemini.7d", "google.other.5h.claude-and-gpt", "google.other.7d.claude-and-gpt", "google.other.5h.claude-sonnet",
    "google.other.5h.gpt-oss", "google.gemini.5h"]);
});

function clock() {
  let now = start, timer = null;
  return { now: () => now, setTimer: (run, ms) => { timer = { run, due: now + ms }; return timer; }, clearTimer: () => { timer = null; },
    due: () => timer && (timer.due - start) / 60000,
    go(minutes) {
      const until = start + minutes * 60000;
      while (timer && timer.due <= until) { const { run, due } = timer; now = due; timer = null; run(); }
      now = until;
    } };
}

test("a figure changes by itself at the moment it gets old and when its round ends, with one timer for all", () => {
  const time = clock(), figures = createQuotaFigures(time), told = [];
  figures.take([figure("claude.personal.7d"), figure("google.gemini.7d", { staleAt: iso(17), resetsAt: iso(600) })]);
  figures.subscribe(ids => told.push([ids.join(), figures.get(ids[0]).state]));
  assert.equal(time.due(), 15);
  time.go(14);
  assert.deepEqual(told, []);
  time.go(61);
  assert.deepEqual(told, [["claude.personal.7d", "last"], ["google.gemini.7d", "last"], ["claude.personal.7d", "reset"]]);
  assert.equal(figures.get("claude.personal.7d").left, 40, "the number stays");
});

test("a packet tells only of what it changed, and a pool that is not in it is gone", () => {
  const time = clock(), figures = createQuotaFigures(time), told = [];
  figures.take([figure("claude.personal.7d"), figure("claude.school.5h")]);
  figures.subscribe(ids => told.push(ids));
  figures.take([figure("claude.personal.7d"), figure("claude.school.5h")]);
  assert.deepEqual(told, []);
  time.go(1);
  figures.take([figure("claude.personal.7d", { left: 39, readAt: iso(0) })]);
  assert.deepEqual(told, [["claude.school.5h", "claude.personal.7d"]]);
  assert.equal(figures.get("claude.school.5h"), null);
});

test("the stream brings the list of the run and the accounts on the page; after a start the numbers not read yet stay", () => {
  const time = clock(), figures = createQuotaFigures(time), week = "claude.personal.7d", session = "claude.school.5h";
  const left = () => Object.fromEntries(figures.all().map(figure => [figure.id, figure.left]));
  figures.follow([figure(week)], "B1/1");
  assert.deepEqual(left(), {}, "a page begins with a packet");
  figures.take([figure(week), figure(session)], "B1/1");
  time.go(1);
  const read = (id, percent) => figure(id, { left: percent, readAt: iso(1), staleAt: iso(16) });
  for (const other of ["B1/2", "B2/1"]) figures.follow([read(week, 90)], other);
  figures.follow([figure(week, { left: 41, readAt: iso(-1) }), figure(session)], "B1/1");
  assert.deepEqual(left(), { [week]: 40, [session]: 40 });
  figures.follow([read(week, 39), figure(session)], "B1/1");
  assert.deepEqual(left(), { [week]: 39, [session]: 40 });
  figures.anew(true);
  figures.take([], "B2/1", false);
  figures.follow([read(week, 38)], "B2/1");
  assert.deepEqual(left(), { [week]: 38, [session]: 40 });
  figures.take([read(week, 38)], "B2/1");
  assert.deepEqual(left(), { [week]: 38 });
});

// The service may take a reading back: it was somebody else's. Its list then has the one before again.
test("a reading that the service has taken back does not stay, and an older one comes too late all the same", () => {
  const time = clock(), figures = createQuotaFigures(time), id = "claude.school.5h";
  const list = (left, minute, change) => figures.take([figure(id, { left, readAt: iso(minute), staleAt: iso(minute + 15), ...change })], "one/1");
  const shown = () => [figures.get(id).left, figures.get(id).state];
  time.go(14);
  list(98, 12);
  list(30, 1);
  assert.deepEqual(shown(), [98, "current"], "an older reading");
  list(30, 1, { hold: "unconfirmed", takenBack: iso(12) });
  assert.deepEqual(shown(), [30, "last"], "it was taken back");
  list(28, 13);
  assert.deepEqual(shown(), [28, "current"], "the next one");
});

// The stream and the packets tell of the same reading. While a newer one waits for its verdict neither calls it the current one.
test("a reading of OpenAI that a newer one puts in doubt is the last one in the stream too", () => {
  const time = clock(), figures = createQuotaFigures(time), states = [];
  const held = figure("openai.7d", { provider: "openai", slot: "current", hold: "waiting" });
  const row = { minutes: 10080, source: "codex_app_server_v2", state: "expired", remainingPercent: null, previousPercent: 40, observedAt: iso(0), resetAt: iso(60) };
  figures.take([held], "one/1");
  figures.subscribe(() => states.push(figures.get("openai.7d").state));
  figures.stream([row], "one/1");
  figures.take([held], "one/1");
  assert.equal(figures.get("openai.7d").state, "last");
  assert.deepEqual(states, [], "the label goes back and forth");
  time.go(1);
  figures.stream([{ ...row, state: "current", remainingPercent: 100, observedAt: iso(0.5), resetAt: iso(10080) }], "one/1");
  assert.equal(figures.get("openai.7d").state, "current");
});

test("a packet that was on its way when the stream brought a new pool does not take it away again", () => {
  const time = clock(), figures = createQuotaFigures(time), week = figure("claude.personal.7d"), session = figure("claude.school.5h");
  figures.take([week], "B1/1");
  time.go(1);
  figures.follow([week, session], "B1/1");
  figures.take([week], "B1/1");
  assert.equal(figures.get(session.id)?.left, 40);
  time.go(2);
  figures.take([week], "B1/1");
  assert.equal(figures.get(session.id), null, "the next list without it");
  figures.follow([week, session], "B1/1");
  figures.take([week], "B1/2");
  assert.equal(figures.get(session.id), null, "another set of accounts");
});

test("a row of the ledger shows a figure of its own account alone, whichever of the two came first", () => {
  const time = clock(), figures = pageFigures.current = createQuotaFigures(time), id = "claude.personal.7d", row = accountKey => ({ identityMap: { accountKey } });
  assert.equal(figureFor(row("a"), id), null);
  figures.recall([figure(id, { left: 30, account: "a" })]);
  assert.equal(figureFor(row("a"), id).left, 30);
  figures.take([figure(id, { left: 90, account: "b" })], "B1/2");
  assert.equal(figureFor(row("a"), id), null, "the place has changed hands");
  assert.equal(figureFor(row("b"), id).left, 90);
  assert.equal(figureFor({ identityMap: { status: "unlinked" } }, id).left, 90, "the row does not say whose it is yet");
  figures.take([figure(id, { left: 90, account: "c" })], "B1/3");
  assert.equal(figureFor(row("b"), id), null, "identical readings still belong to different logins");
  assert.equal(figureFor(row("c"), id).left, 90);
  figures.take([figure(id, { left: 90, account: "c", hold: "unconfirmed", reason: "plan_unverified" })], "B1/3");
  figures.take([figure(id, { left: 90, account: "c", hold: "unconfirmed" })], "B1/4");
  assert.equal(figureFor(row("c"), id).reason, undefined, "an unreadable login supersedes the plan warning");
  pageFigures.current = null;
});

test("the week of one model holds it when the round of the account is over, and never hides a conflict", () => {
  const time = clock(), figures = createQuotaFigures(time), own = figure("claude.personal.7d.scoped-fable", { left: 20, resetsAt: iso(600) });
  const holds = change => { figures.take([figure("claude.personal.7d", change), own], String(Math.random())); return claudeLimit(figures, "personal", "fable").id; };
  assert.equal(holds({ left: 10 }), "claude.personal.7d");
  assert.equal(holds({ left: 60 }), own.id);
  assert.equal(holds({ left: 10, resetsAt: iso(-1) }), own.id, "reset, and not read since");
  assert.equal(holds({ left: null, readAt: null, hold: "conflict" }), "claude.personal.7d");
  assert.equal(holds({ left: 100, hold: "inactive" }), own.id);
});

test("B4: readings up to 60 seconds ahead of local clock stay current and beyond 60 seconds become none", () => {
  const f = figure("claude.personal.7d", { readAt: iso(0), staleAt: iso(15), resetsAt: iso(60) });
  assert.equal(quotaState(f, start - 1000), "current");
  assert.equal(quotaState(f, start - 60000), "current");
  assert.equal(quotaUntil(f, start - 60000), iso(15));
  assert.equal(quotaState(f, start - 60001), "none");
  assert.equal(quotaUntil(f, start - 60001), null);
});

test("B5: sameRound, conversionOf and stream align with 120-second backend reset jitter tolerance", () => {
  const time = clock(), figures = createQuotaFigures(time), conversions = createConversions();
  const end = start + 24 * 60 * 60000;
  const isoMs = ms => new Date(ms).toISOString();
  conversions.take({
    openai: { remainingPercent: 60, observedAt: isoMs(start - 60000), resetsAt: isoMs(end), models: [{ modelId: "m", leftTokens: 5000 }] },
    anthropic: { accounts: [{ slot: "personal", windowScope: "weekly_all", remainingPercent: 60, observedAt: isoMs(start - 60000), resetsAt: isoMs(end), models: [{ modelId: "m", leftTokens: 4200 }] }] },
    google: { windows: [] },
  });
  for (const [driftMs, expected] of [[6000, 4200], [60000, 4200], [120000, 4200], [-120000, 4200], [120001, null]]) {
    figures.take([figure("claude.personal.7d", { left: 59, readAt: isoMs(start), staleAt: isoMs(start + 15 * 60000), resetsAt: isoMs(end + driftMs) })], "B1/1");
    const made = conversions.of(figures.get("claude.personal.7d"));
    assert.equal(made?.models?.[0]?.leftTokens ?? null, expected, `drift ${driftMs}ms`);
  }
  // Use the newly observed instant. The store rejects an older reading in the same generation.
  const quote = { remainingPercent: 60, observedAt: iso(0), resetsAt: isoMs(end) };
  figures.take([figure("claude.personal.7d", { left: 60, resetsAt: isoMs(end + 90000) })], "B1/1");
  assert.equal(conversions.of(figures.get("claude.personal.7d"), [quote])?.same, true);
  // Stream keeps existing hold across <=120s reset jitter in the same round.
  figures.take([figure("openai.7d", { provider: "openai", slot: "current", readAt: isoMs(start - 60000), staleAt: isoMs(start + 15 * 60000), resetsAt: isoMs(end), hold: null })], "B1/1");
  figures.stream([{ minutes: 10080, source: "codex_jsonl", state: "local", remainingPercent: 58, observedAt: isoMs(start), resetAt: isoMs(end + 90000) }], "B1/1");
  assert.equal(figures.get("openai.7d").hold, null);
});

test("a conversion saved before the last start is named by its own time until the ledger has been read again", () => {
  // Read twenty minutes before the card's reading, and from the very same reading.
  for (const saved of [-20, 0]) {
    const figures = createQuotaFigures(clock()), conversions = createConversions();
    const reply = more => ({ openai: { models: [] }, google: { windows: [] }, anthropic: { accounts: [{ slot: "personal", windowScope: "weekly_all",
      remainingPercent: 60, observedAt: iso(saved), resetsAt: iso(600), models: [{ modelId: "m", leftTokens: 600 }], ...more }] } });
    figures.take([figure("claude.personal.7d", { left: 60, readAt: iso(0), staleAt: iso(15), resetsAt: iso(600) })], "B1/1");
    const card = figures.get("claude.personal.7d");
    const shown = () => { const made = conversions.of(card); return [made?.models[0].leftTokens, made && basisText(card, made, at => at)]; };
    conversions.take(reply({ saved: true }));
    assert.deepEqual(shown(), [600, "60% · " + iso(saved)]);
    // A failed answer leaves it as it is: an old one, with its time.
    conversions.failed();
    assert.deepEqual(shown(), [600, "60% · " + iso(saved)]);
    conversions.take(reply({ observedAt: iso(0), models: [{ modelId: "m", leftTokens: 1200 }] }));
    assert.deepEqual(shown(), [1200, "60%"]);
  }
});

test("the other limit of the same account is named only if it leaves less, from two readings of now", async () => {
  const { tighterLimit, tighterText } = await import("../../src/TokenScope.App/wwwroot/quota-figures.js");
  const row = (id, minutes, tokens, more = {}) => ({ id, provider: id.split(".")[0] === "claude" ? "anthropic" : id.split(".")[0], slot: id.split(".")[1], account: "a", minutes, state: "current", tokens, ...more });
  const said = (...rows) => tighterText(tighterLimit({ all: () => rows }, rows[0], item => item.tokens), String);
  const session = row("google.gemini.5h", 300, 1317), week = row("google.gemini.7d", 10080, 204);
  assert.equal(said(session, week), "眼下受 7 天额度限制，最多约 204");
  assert.equal(said(week, session), "");
  assert.equal(said({ ...week, tokens: 2000 }, session), "眼下受 5 小时额度限制，最多约 1317");
  assert.equal(said(session, { ...week, tokens: 0 }), "7 天额度已用完，眼下用不了");
  for (const other of [{ state: "last" }, { state: "reset" }, { state: "conflict" }, { tokens: null }, { account: "b" }]) assert.equal(said(session, { ...week, ...other }), "");
  assert.equal(said({ ...session, state: "last" }, week), "");
  // The same rule for Claude and OpenAI. The week of the school account is no limit.
  assert.equal(said(row("claude.personal.5h", 300, 9), row("claude.personal.7d", 10080, 4)), "眼下受 7 天额度限制，最多约 4");
  assert.equal(said(row("claude.school.5h", 300, 9), row("claude.school.7d", 10080, 4)), "");
  assert.equal(said(row("openai.5h", 300, 9, { slot: "current" }), row("openai.7d", 10080, 4, { slot: "current" })), "眼下受 7 天额度限制，最多约 4");
});

test("a pool of T3 that has another name by now is no gap, an old reading of a Gemini limit is one", async () => {
  const { googleGaps, partialWhy } = await import("../../src/TokenScope.App/wwwroot/quota-figures.js");
  const row = (minutes, minute, state) => ({ provider: "google", slot: "gemini", minutes, readAt: iso(minute), state });
  const gaps = (rows, reasons = ["unavailable"]) => googleGaps({ all: () => rows }, reasons);
  assert.deepEqual(gaps([row(300, 0, "current"), row(10080, 0, "current"), row(10080, -900, "last"), row(300, -900, "reset")]), []);
  assert.deepEqual(gaps([row(300, 0, "current"), row(10080, -30, "last")]), ["缺新的 7 天额度读数"]);
  assert.deepEqual(gaps([row(300, 0, "current")], ["read_failed"]), ["read_failed"]);
  assert.deepEqual(gaps([]), ["缺 Gemini 额度读数"]);
  // A packet that is partial and does not say why is not called complete.
  assert.deepEqual(gaps([row(300, 0, "current")], partialWhy("partial", [])), ["部分读数"]);
  assert.deepEqual([partialWhy("complete", []), partialWhy("partial", ["unavailable"])], [[], ["unavailable"]]);
});

test("claudeGaps flags all listed dedicated pools and reset/aged/conflicted personal 5h, while personal 5h none stays silent", async () => {
  const { claudeGaps } = await import("../../src/TokenScope.App/wwwroot/quota-figures.js");
  const row = (id, state, minutes = id.endsWith(".5h") ? 300 : 10080) =>
    ({ id, provider: "anthropic", slot: id.split(".")[1], minutes, state });
  const gaps = (slot, rows, reasons = []) =>
    claudeGaps({ all: () => rows, get: id => rows.find(item => item.id === id) ?? null }, slot, reasons);
  const weekLive = row("claude.personal.7d", "current");

  // Legacy weekly_opus / weekly_sonnet and modern weekly_scoped in last / conflict / reset must all report a gap.
  for (const id of ["claude.personal.7d.opus", "claude.personal.7d.sonnet", "claude.personal.7d.scoped-fable-5"]) {
    for (const state of ["last", "conflict", "reset"]) {
      assert.deepEqual(gaps("personal", [weekLive, row(id, state)]), ["缺新的专用额度读数"], `${id} ${state}`);
    }
    assert.deepEqual(gaps("personal", [weekLive, row(id, "current")]), [], `${id} current`);
    assert.deepEqual(gaps("personal", [weekLive, row(id, "off")]), [], `${id} off`);
  }

  // Personal 5h in last / conflict / reset reports a gap; absent / none / off / current stay silent.
  for (const state of ["last", "conflict", "reset"]) {
    assert.deepEqual(gaps("personal", [weekLive, row("claude.personal.5h", state)]), ["缺新的 5 小时额度读数"], `personal 5h ${state}`);
  }
  for (const state of ["none", "off", "current", "idle"]) {
    assert.deepEqual(gaps("personal", [weekLive, row("claude.personal.5h", state)]), [], `personal 5h ${state}`);
  }

  // Lead pool reset reports a gap for both personal and school.
  assert.deepEqual(gaps("personal", [row("claude.personal.7d", "reset")]), ["缺新的 7 天额度读数"]);
  assert.deepEqual(gaps("school", [row("claude.school.5h", "reset")]), ["缺新的 5 小时额度读数"]);

  // Unlisted pools (cowork, oauth_apps, and school weekly pools) never produce warnings.
  assert.deepEqual(gaps("personal", [weekLive, row("claude.personal.7d.cowork", "last"), row("claude.personal.7d.oauth_apps", "reset")]), []);
  assert.deepEqual(gaps("school", [row("claude.school.5h", "current"), row("claude.school.7d", "reset"), row("claude.school.7d.opus", "last")]), []);
});
