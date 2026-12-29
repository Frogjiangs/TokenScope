// The whole page as it is delivered: index.html, providers.js and every module they load, with a stand-in service, clock
// and network (tests/review-rv2). Each number the service sends is used once, so that a text tells whose it is.
import assert from "node:assert/strict";
import test from "node:test";
import { Worker } from "node:worker_threads";

// The modules of the page are loaded anew for every story, which takes a flag of Node.
const tell = story => new Promise((resolve, reject) => {
  const worker = new Worker(new URL("../review-rv2/stories.mjs", import.meta.url),
    { workerData: { story }, execArgv: ["--experimental-vm-modules", "--no-warnings"], stdout: false });
  let told;
  worker.on("message", message => { told = message; });
  worker.on("error", reject);
  worker.on("exit", () => told ? resolve(told) : reject(new Error("the story " + story + " told nothing")));
});

test("Google shows the last reading of its source, not the last one the page saw before it was put away", async () => {
  const { before, read, pool, overview, errors } = await tell("googleAway");
  assert.match(before, /96\.6%/);
  // The answer has no current reading, and one of 55.5% in its history.
  assert.match(pool, /55\.5%/, pool);
  assert.ok(pool.includes(read), read + " | " + pool);
  assert.doesNotMatch(pool, /96\.6%/);
  assert.match(overview, /55\.5%/, overview);
  assert.deepEqual(errors, []);
});

test("Google names the reading of the new five hours, not what was left before the reset", async () => {
  const { read, pool } = await tell("googleAwayReset");
  assert.match(pool, /80\.5%/, pool);
  assert.ok(pool.includes(read), read + " | " + pool);
  assert.doesNotMatch(pool, /96\.6%|重置前/);
});

test("the ledger of a page that is opened again is named by its own time for as long as it stays", async () => {
  const { read, today, looks, later, errors } = await tell("claudeReopened");
  assert.ok(today, "the first look has a count for today");
  for (const look of looks) {
    // The count of nine o'clock may stand there, but not as the one of now: the top of the page has the time of the quota.
    if (look.periods.includes(today)) assert.ok(look.named || look.periods.includes(read), look.at + " says " + look.periods.slice(0, 40) + " | " + look.top + " | " + look.status);
  }
  // The answer has come: another count, and nothing is said about an earlier one.
  assert.ok(!later.periods.includes(today), later.periods);
  assert.equal(later.status, "");
  assert.deepEqual(errors, []);
});

test("the Claude quota card tells an old reading from a current one as soon as its page is opened", async () => {
  const { before, read, looks } = await tell("claudeAway");
  assert.match(before, /^5 小时额度 剩余 97\.3%/);
  for (const { card, pools } of looks) {
    assert.ok(pools.includes("上次 97.3% · " + read), pools);
    assert.ok(card.includes("上次 97.3% · " + read), card);
  }
});

const morning = tell("nextMorning");
for (const [tab, name] of [["anthropic", "Claude"], ["google", "Google"], ["deepseek", "DeepSeek"]]) test("the morning after, " + name + " does not give the counts of the day before as those of today", async () => {
  const { evening, looks, later } = (await morning)[tab], count = text => text.match(/(\d[\d,.]*) ?万/)?.[0];
  assert.ok(count(evening.today) && count(evening.yesterday), JSON.stringify(evening));
  for (const look of looks) for (const day of ["today", "yesterday"]) assert.notEqual(count(look[day]), count(evening[day]), JSON.stringify(look));
  assert.ok(count(later.today) && count(later.today) !== count(evening.today), JSON.stringify(later));
});

test("after midnight the last count of Claude's day before is not the one of today, also while the ledger fails", async () => {
  const { evening, before, after, status } = await tell("midnightWithoutLedger"), count = text => text.match(/(\d[\d,.]*) ?万/)?.[0];
  assert.ok(count(evening));
  assert.equal(count(before), count(evening), "until midnight the last count stays");
  assert.match(status, /失败/);
  assert.notEqual(count(after), count(evening), after);
});

test("the Claude quota card reports a failed ledger only until the ledger answers again", async () => {
  const { failed, back } = await tell("ledgerBack");
  assert.match(failed.card, /账户读取失败/);
  assert.match(failed.ledger, /失败/);
  assert.equal(back.ledger, "", "the ledger above has recovered");
  assert.doesNotMatch(back.card, /失败/, back.card);
});

test("the Claude quota card counts only its own failures", async () => {
  const { failures, card } = await tell("quotaFailsOnce");
  assert.equal(failures, 1);
  assert.match(card, /失败/);
  assert.doesNotMatch(card, /连续/, card);
});

test("the Claude quota card does not call its pools checked when the answer fitted no account", async () => {
  const { card, pool } = await tell("quotaOfNobody");
  assert.match(pool, /97\.3%/, "the last numbers stay");
  assert.doesNotMatch(card, /^已核对/, card);
});

test("the limits of the T3 records recover from a first answer that lacks its instances", async () => {
  const { later, asked } = await tell("limitsWithoutInstances");
  assert.ok(asked > 1, "the limits are asked for again");
  assert.doesNotMatch(later, /读取失败/, later);
  assert.match(later, /剩/);
});

test("the limits of the T3 records do not go on with the number of the account before", async () => {
  const { before, looks } = await tell("limitsOfAnotherAccount");
  assert.match(before, /剩 \d/);
  assert.doesNotMatch(before, /44\.4%/);
  // The figures know the new account before the cache of T3 has been asked.
  const old = before.match(/剩 (\d+(?:\.\d+)?%)/g).map(text => text.slice(2));
  for (const look of looks) {
    assert.match(look, /剩 44\.4%/, look);
    for (const share of old) assert.ok(!look.includes(share), share + " | " + look);
  }
});

test("while the collector catches up all parts of the Claude page name the same last reading of a limit", async () => {
  const { quick, pools, card } = await tell("lagWithNewerReading"), left = text => text.match(/上次(?:剩?余)? ([\d.]+)%/)?.[1];
  assert.ok(left(quick) && left(pools) && left(card), [quick, pools, card].join("\n"));
  assert.equal(left(quick), left(pools), quick + "\n" + pools);
  assert.equal(left(card), left(pools), card + "\n" + pools);
});

test("a pool has one number, one state and one reset, above and below on its page, also while the answer for the part below is late", async () => {
  const { told, errors } = await tell("sameBelow");
  const share = text => text.match(/(\d+(?:\.\d+)?)%/)?.[1], reset = text => text.match(/(?:\d\d\/\d\d|今天|明天) \d\d:\d\d/)?.[0];
  const state = text => /已重置，等新读数/.test(text) ? "reset" : text.match(/上次 [\d.]+% · (?:\d\d\/\d\d )?\d\d:\d\d/)?.[0] ?? "current";
  assert.equal(told.length, 8);
  for (const { tab, when, above, below } of told) {
    const why = [tab, when, above, below].join(" | ");
    assert.ok(share(above) && share(below), why);
    assert.equal(share(below), share(above), why);
    assert.equal(state(below), state(above), why);
    if (when !== "after its round") assert.ok(reset(above) && reset(below) === reset(above), why);
    if (when === "read again") assert.equal(share(below), "61.5", why);
    assert.equal(state(below) === "current", when.startsWith("read"), why);
    assert.equal(state(below) === "reset", when === "after its round", why);
  }
  assert.deepEqual(errors, []);
});

test("the Claude quota card stops reading when the records without an account are chosen", async () => {
  const { chosen, body } = await tell("unassigned");
  assert.equal(chosen, "unassigned");
  assert.doesNotMatch(body, /正在读取|仍在读取/, body);
});
