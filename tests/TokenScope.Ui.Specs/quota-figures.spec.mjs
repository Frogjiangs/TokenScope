import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { claudeFigureId, claudeLimit, createQuotaFigures, figureFor, googleFigureId, pageFigures, quotaState, quotaUntil } from "../../src/TokenScope.App/wwwroot/quota-figures.js";

const table = JSON.parse(readFileSync(new URL("../quota-states.json", import.meta.url), "utf8")).cases;
const start = Date.parse("2026-12-22T12:00:00Z");
const iso = minutes => new Date(start + minutes * 60000).toISOString();
const figure = (id, change = {}) => ({ id, provider: "anthropic", slot: "personal", minutes: 10080, left: 40,
  readAt: iso(0), staleAt: iso(15), resetsAt: iso(60), hold: null, ...change });

// QuotaFigureSpecs.cs holds the server to the same table.
test("the page gives a figure the state the server gives it", () => {
  for (const { name, state, until, now, ...facts } of table) {
    assert.equal(quotaState(facts, Date.parse(now)), state, name);
    assert.equal(quotaUntil(facts, Date.parse(now)), until, name);
  }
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
