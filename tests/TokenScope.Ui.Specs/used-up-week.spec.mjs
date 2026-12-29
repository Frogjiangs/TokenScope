// The week of a Claude account is used up, and its session window still runs with something left: which of the two does
// the page name when both readings have grown old? The page runs against the stand-in service of ../review-r39/sim.mjs.
//   SIM_WWW=<another wwwroot> SIM_LEGACY=1   runs the same on the page files of 4359b0d
import assert from "node:assert/strict";
import { test } from "node:test";
import { Page, Service, minute, readClaude, readOverview, rewind, wait } from "../review-r39/sim.mjs";

const at = (page, place) => readOverview(page.overview()).find(claim => claim.place === "总览 " + place);
async function opened(service) {
  service.rebuild();
  const page = new Page(service);
  await page.open(); await page.boot(); await page.live(); await page.hero();
  return page;
}
// What was read last, and how long the window was away.
for (const [name, apart, away] of [
  ["the session read five minutes before the week", 5 * minute, 20],
  ["both read in the same second", 0, 20],
  ["both read in the same second, away for fifty minutes", 0, 50],
]) test(`a used-up week still counts when the page is brought back: ${name}`, async () => {
  rewind();
  const service = new Service();
  service.observe("personal/five_hour", "use", 260);
  service.observe("personal/weekly_all", "use", 900);
  await wait(apart);
  service.observe("personal/weekly_all", "zero");
  const page = await opened(service);
  assert.match(at(page, "Claude 个人").text, /已用完 7 天额度/);
  await page.show(true);
  await wait(away * minute);
  await page.show(false);
  for (const step of ["first frame", "conversions", "packet", "conversions of the packet"]) {
    if (step.startsWith("conversions")) await page.hero();
    if (step === "packet") { service.rebuild(); await page.boot(); }
    const claim = at(page, "Claude 个人");
    assert.deepEqual([claim.percent, claim.aged, claim.meter, claim.time],
      ["0%", true, "personal/weekly_all", apart ? "12:05" : "12:00"], `${step}: ${claim.text}`);
  }
  page.close();
});

test("a used-up week counts until it ends and not longer: then the session that was read after it does", async () => {
  rewind();
  const service = new Service();
  service.observe("personal/weekly_all", "zero");
  service.observe("personal/five_hour", "use", 100);
  const page = await opened(service);
  await page.show(true);
  await wait(service.state("personal/weekly_all").reset - Date.now() + minute);
  service.observe("personal/weekly_all", "use", 10);
  service.observe("personal/five_hour", "use", 210);
  service.rebuild();
  await page.show(false);
  await page.boot(); await page.hero();
  assert.deepEqual([at(page, "Claude 个人").percent, at(page, "Claude 个人").meter], ["79%", "personal/five_hour"], at(page, "Claude 个人").text);
  page.close();
});

test("control: a session that still runs counts while the week has something left, also when both readings are old", async () => {
  rewind();
  const service = new Service();
  service.observe("personal/five_hour", "use", 260);
  service.observe("personal/weekly_all", "use", 100);
  const page = await opened(service);
  await page.show(true);
  await wait(20 * minute);
  await page.show(false);
  for (const step of ["first frame", "conversions"]) {
    if (step === "conversions") await page.hero();
    const claim = at(page, "Claude 个人");
    assert.deepEqual([claim.percent, claim.meter], ["74%", "personal/five_hour"], `${step}: ${claim.text}`);
  }
  page.close();
});

test("a week that runs out counts with the packet that says so", async () => {
  rewind();
  const service = new Service();
  service.observe("personal/five_hour", "use", 100);
  await wait(minute);
  service.observe("personal/weekly_all", "use", 3);
  const page = await opened(service);
  await wait(20 * minute);
  service.rebuild();
  await page.boot();
  while (await page.hero() !== "none");
  assert.equal(at(page, "Claude 个人").meter, "personal/five_hour", at(page, "Claude 个人").text);
  service.observe("personal/weekly_all", "zero");
  await wait(10000);
  service.rebuild();
  await page.boot();
  await page.hero();
  assert.deepEqual([at(page, "Claude 个人").percent, at(page, "Claude 个人").meter], ["0%", "personal/weekly_all"], at(page, "Claude 个人").text);
  page.close();
});

// The week is reset early. The packet has its new reading while the conversions still say that it is used up.
for (const old of [true, false]) test(`a used-up week that is full again no longer counts when the packet says so: the reading of the session is ${old ? "old" : "of now"}`, async () => {
  rewind();
  const service = new Service();
  service.observe("personal/five_hour", "use", 100);
  await wait(minute);
  service.observe("personal/weekly_all", "use", 3);
  const page = await opened(service), claims = () => ["Claude 个人", "Opus", "Fable"].map(place => at(page, place));
  await wait(20 * minute);
  if (!old) service.observe("personal/five_hour", "use", 1);
  await wait(1000);
  service.observe("personal/weekly_all", "zero");
  service.rebuild();
  await page.boot();
  await wait(10000);
  await page.boot();
  while (await page.hero() !== "none");
  assert.deepEqual([at(page, "Claude 个人").percent, at(page, "Claude 个人").meter], ["0%", "personal/weekly_all"], at(page, "Claude 个人").text);
  service.observe("personal/weekly_all", "reset");
  service.rebuild();
  await page.boot();
  for (const step of ["the packet", "the conversions"]) {
    if (step === "the conversions") {
      await wait(10000);
      await page.boot();
      while (await page.hero() !== "none");
    }
    assert.deepEqual([at(page, "Claude 个人").percent, at(page, "Claude 个人").meter, Boolean(at(page, "Claude 个人").aged)],
      [old ? "90%" : "89.9%", "personal/five_hour", old], `${step}: ${at(page, "Claude 个人").text}`);
    assert.ok(claims().every(claim => claim.percent !== "0%" && claim.tokens !== 0), `${step}: ${claims().map(claim => claim.text).join("\n")}`);
  }
  page.close();
});

// The page keeps the last bottleneck of a model while a packet has none, because its limit could not be matched to the account.
test("the card of a model goes on with the reading of the new run, not with the percentage from before the reset", async () => {
  rewind();
  const service = new Service(), cards = () => readClaude(page.detail("anthropic", "an-r1a"), "school").filter(claim => claim.place.startsWith("机构页卡"));
  service.observe("school/five_hour", "use", 60);
  const page = await opened(service);
  await page.scheme();
  await page.look("anthropic");
  assert.ok(cards().length && cards().every(card => card.percent === "94%" || card.tokens), cards().map(card => card.text).join("\n"));
  await wait(service.state("school/five_hour").reset - Date.now() + minute);
  await page.boot();
  service.observe("school/five_hour", "use", 300);
  service.rebuild();
  await page.boot();
  const row = readClaude(page.detail("anthropic", "an-r1a"), "school").find(claim => claim.place.startsWith("机构页 ") && claim.meter === "school/five_hour");
  assert.equal(row.percent, "70%", row.text);
  for (const card of cards()) assert.equal(card.percent, row.percent, card.text);
  page.close();
});

// The events of T3 carry one limit each, so the week can be read a minute after the session. When both have grown old, the
// conversions name the one that was read last.
test("a session that still runs keeps its place and its Tokens when the week was read after it and both are old", async () => {
  rewind();
  const service = new Service();
  for (const [meter, used] of [["school/five_hour", 100], ["personal/five_hour", 100], ["personal/weekly_all", 20]]) service.observe(meter, "use", used);
  await wait(minute);
  service.observe("personal/weekly_all", "use", 3);
  const page = await opened(service);
  await page.scheme();
  const texts = [], shown = async () => {
    await page.look("overview");
    const claims = ["Claude 个人", "Opus", "Opus 机构行", "Fable"].map(place => at(page, place));
    await page.look("anthropic");
    claims.push(...readClaude(page.detail("anthropic", "an-r1b"), "personal").filter(claim => claim.place.startsWith("个人页卡")));
    texts.splice(0, Infinity, ...claims.map(claim => claim?.text));
    return claims;
  };
  const facts = claims => claims.map(claim => [claim?.place, claim?.meter, claim?.tokens ?? claim?.percent]);
  const first = await shown(), before = facts(first);
  assert.ok(first.slice(1).every(claim => claim?.tokens), texts.join("\n"));
  await wait(20 * minute);
  for (const step of ["packet", "answer of the page", "conversions", "their packet"]) {
    if (step === "answer of the page") await page.scheme();
    else if (step === "conversions") while (await page.hero() !== "none");
    else { service.rebuild(); await page.boot(); }
    const now = await shown();
    assert.deepEqual(facts(now), before, step + ": " + texts.join("\n"));
    assert.ok(now[0].aged && now.slice(1).every(claim => claim.basis?.time === "12:00"), step + ": " + texts.join("\n"));
  }
  page.close();
});
