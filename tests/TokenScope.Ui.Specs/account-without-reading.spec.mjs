// The service begins anew because a supplier has another account, and that account has no reading yet, or nobody is
// signed in any more. The packets then say nothing that could take the place of the numbers on screen: they have to
// leave by the name of the account alone. The real store, loader, main cards and lower tables run against the stand-in
// service of ../review-r39/sim.mjs. What is checked is what a person reads.
import assert from "node:assert/strict";
import { test } from "node:test";
import { METERS, Page, Service, day, minute, readOverview, readPools, rewind, wait } from "../review-r39/sim.mjs";

const read = page => [...readOverview(page.overview()), ...readPools(page.table("ov-compare"))];
const value = claim => claim.tokens ?? claim.percent;
const list = claims => claims.map(claim => `\n      ${claim.place} => ${claim.text}`).join("");
const owned = { personal: /Claude 个人|Fable|总览 Opus$|anthropic personal/, google: /Google|Gemini|下表 google/ };
// The Opus card speaks for the school account while the personal one has no Tokens, and says so.
const of = (claims, owner) => claims.filter(c => owned[owner].test(c.place) && !(owner === "personal" && c.text.includes("学校 · ")));
const others = (claims, owner) => claims.filter(c => !owned[owner].test(c.place) && c.place !== "总览 Opus 学校行");
const numbers = claims => claims.filter(c => value(c) != null);

function none(claims, when) {
  assert.equal(numbers(claims).length, 0, `${when}: numbers of the account before:${list(claims)}`);
}
// As the last reading, with its time. Never as the current one.
function last(claims, before, when) {
  assert.deepEqual(numbers(claims).map(value), numbers(before).map(value), `${when}:${list(claims)}`);
  for (const c of claims.filter(c => c.percent != null)) assert.ok(c.aged && (c.time ?? c.googleTime), `${when}: stands as current, or without its time: ${c.place} => ${c.text}`);
  for (const c of claims.filter(c => c.tokens != null)) assert.ok(c.basis?.time, `${when}: Tokens without the time of their reading: ${c.place} => ${c.text}`);
}
const same = (claims, before, when) => assert.deepEqual(claims.map(c => c.place + " " + value(c)), before.map(c => c.place + " " + value(c)), when + list(claims));

async function looked(meters = Object.keys(METERS)) {
  rewind();
  const service = new Service();
  for (const meter of meters) service.observe(meter, "use", 20);
  service.rebuild();
  const memory = new Map(), page = new Page(service, memory);
  await page.open();
  for (const step of ["boot", "live", "hero", "scheme", "observations", "boot"]) await page[step]();
  const claims = read(page);
  assert.ok(numbers(of(claims, "personal")).length >= 4 && numbers(of(claims, "google")).length >= 5, "numbers to begin with:" + list(claims));
  await wait(minute);
  return { service, memory, page, claims };
}
const restart = service => Object.assign(service, { boot: "B" + (Number(service.boot.slice(1)) + 1), epoch: 1, seq: 0, snap: null });
const converted = async page => { while (await page.hero() !== "none"); };

for (const empty of [true, false]) {
  const first = empty ? "the first packet is empty" : "the first packet that is seen is the full one";
  test(`Claude signs in to an account without any reading, ${first}: the numbers of the one before leave`, async () => {
    const { service, page, claims } = await looked();
    service.switchTo("personal", "b");
    if (empty) {
      await page.boot();
      last(of(read(page), "personal"), of(claims, "personal"), "the packet is empty");
      same(others(read(page), "personal"), others(claims, "personal"), "the packet is empty");
    }
    service.rebuild();
    await page.boot();
    none(of(read(page), "personal"), "the packet names the account");
    same(others(read(page), "personal"), others(claims, "personal"), "the packet names the account");
    await converted(page);
    none(of(read(page), "personal"), "the conversions arrived");
    // Its own first reading shows at once.
    await wait(minute);
    service.observe("personal/weekly_all", "use", 7);
    service.rebuild();
    await page.boot();
    await converted(page);
    const now = of(read(page), "personal");
    assert.ok(numbers(now).length >= 4 && now.every(c => !c.aged), "the account has its first reading:" + list(now));
    page.close();
  });

  test(`Claude is signed out, ${first}: its numbers are the last ones until a packet says so, then they leave`, async () => {
    const { service, page, claims } = await looked();
    service.signedOut.add("personal"); service.epoch++; service.rev++;
    if (empty) {
      await page.boot();
      last(of(read(page), "personal"), of(claims, "personal"), "the packet is empty");
    }
    service.rebuild();
    await page.boot();
    none(of(read(page), "personal"), "the packet says that nobody is signed in");
    await converted(page);
    none(of(read(page), "personal"), "the conversions arrived");
    same(others(read(page), "personal"), others(claims, "personal"), "the others stay");
    page.close();
  });

  test(`Antigravity has no row after a start, ${first}: its numbers are only the last ones`, async () => {
    const { service, page, claims } = await looked();
    restart(service);
    service.googlePools = () => [];
    if (empty) await page.boot();
    service.rebuild();
    await page.boot();
    await converted(page);
    last(of(read(page), "google"), of(claims, "google"), "no row for Antigravity");
    await page.observations();
    await wait(6000);
    service.rebuild();
    await page.boot();
    const now = of(read(page), "google");
    last(now, of(claims, "google"), "its page has no row either");
    same(others(read(page), "google").filter(c => /Claude|anthropic/.test(c.place)), others(claims, "google").filter(c => /Claude|anthropic/.test(c.place)), "the others stay");
    page.close();
  });
}

// Nothing is stored in this browser. The conversions answer first, and they do not say whose readings they were made from.
for (const older of [null, "personal/five_hour", "personal/weekly_all"]) {
  test(`the page is opened for the first time and Claude signs in to another account before the first full packet, ${older ? "with an older reading of " + older : "without any reading"}: only the packet gives it a number`, async () => {
    rewind();
    const service = new Service();
    let own = null;
    if (older) {
      service.switchTo("personal", "b");
      own = service.observe(older, "use", 40).percent + "%";
      await wait(minute);
      service.switchTo("personal", "a");
    }
    for (const meter of Object.keys(METERS)) service.observe(meter, "use", 20);
    const page = new Page(service);
    await page.open();
    await page.boot();
    await converted(page);
    none(of(readOverview(page.overview()), "personal"), "the conversions alone");
    service.switchTo("personal", "b");
    await page.boot();
    service.rebuild();
    await page.boot();
    for (const when of ["the packet names the account", "the conversions arrived"]) {
      const now = of(readOverview(page.overview()), "personal");
      if (!older) none(now, when);
      else assert.ok(now[0].percent === own && now.every(c => [own, undefined, null].includes(c.percent ?? c.basis?.percent)), `${when}: its own reading is ${own}:${list(now)}`);
      await converted(page);
    }
    page.close();
  });
}

for (const slot of ["personal", "school"]) {
  test(`Claude ${slot} signs in to another account and back: only its own numbers are left`, async () => {
    rewind();
    const service = new Service(), limit = slot + "/five_hour";
    service.switchTo(slot, "b");
    for (const meter of Object.keys(METERS)) if (!meter.startsWith(slot + "/w")) service.observe(meter, "use", 60);
    service.rebuild();
    const own = service.reading(limit).percent + "%", page = new Page(service);
    await page.open();
    await page.boot();
    await converted(page);
    const card = () => readOverview(page.overview()).filter(c => c.slot === slot && c.meter?.startsWith(slot));
    assert.ok(card()[0].percent === own && !card()[0].aged, "to begin with:" + list(card()));
    await wait(minute);
    service.switchTo(slot, "a");
    const foreign = service.observe(limit, "use", 20).percent + "%";
    service.rebuild();
    await page.boot();
    await converted(page);
    assert.equal(card()[0].percent, foreign, "the other account:" + list(card()));
    service.switchTo(slot, "b");
    service.rebuild();
    await page.boot();
    for (const when of ["the packet names the account", "the conversions arrived"]) {
      assert.ok(card()[0].percent === own && card().every(c => (c.percent ?? c.basis?.percent ?? own) === own), `${when}: its own reading is ${own}, not ${foreign}:${list(card())}`);
      await converted(page);
    }
    assert.ok(card().some(c => c.tokens != null) && !card()[0].aged, "with its Tokens:" + list(card()));
    page.close();
  });
}

for (const empty of [true, false]) {
  test(`the page is opened a day after its last look, the service has just been started and Antigravity was not read since, ${empty ? "the first packet is empty" : "the first packet that is seen is the full one"}: the last number of its week stays`, async () => {
    const { service, memory, page: earlier } = await looked();
    earlier.close();
    await wait(26 * 60 * minute);
    restart(service);
    const page = new Page(service, memory);
    await page.open();
    const week = () => readOverview(page.overview()).filter(c => c.place === "总览 Google 表头" || c.place === "总览 Gemini 周");
    const before = week();
    assert.ok(before.every(c => value(c) != null), "the first frame has the week:" + list(before));
    if (empty) await page.boot();
    service.rebuild();
    await page.boot();
    last(week(), before, "the packet has no reading of the last day");
    await converted(page);
    await page.observations();
    last(week(), before, "everything is read");
    // It is read again: the same week goes on under the new name.
    service.observe("google/weekly", "use", 3);
    service.rebuild();
    await page.boot();
    await converted(page);
    assert.ok(week().every(c => value(c) != null && !c.aged), "it is read again:" + list(week()));
    page.close();
  });
}

test("right after a start the packet names nobody because the logins are still unread: the numbers stay", async () => {
  const { service, page, claims } = await looked();
  restart(service);
  await page.boot();
  for (const slot of ["school", "personal"]) service.signedOut.add(slot);
  service.unread = true;
  const scheme = service.scheme.bind(service);
  service.scheme = () => { const answer = scheme(); Object.assign(answer.packet, { refreshPending: true, refreshState: "refreshing" }); return answer; };
  service.rebuild();
  await page.boot();
  await page.scheme();
  await converted(page);
  last(of(read(page), "personal"), of(claims, "personal"), "the logins are unread");
  // The first pass over the logins begins another generation.
  service.signedOut.clear();
  service.unread = false;
  service.scheme = scheme;
  service.epoch++;
  service.rebuild();
  await page.boot();
  await converted(page);
  same(of(read(page), "personal"), of(claims, "personal"), "the logins are read");
  assert.ok(of(read(page), "personal").every(c => !c.aged), "the logins are read:" + list(of(read(page), "personal")));
  page.close();
});

for (const empty of [true, false]) {
  test(`a Claude account gets another name because it signs in at one more place, and its last reading is older than a day, ${empty ? "the first packet is empty" : "the first packet that is seen is the full one"}: its numbers stay`, async () => {
    const { service, page } = await looked(Object.keys(METERS).filter(meter => meter !== "personal/five_hour"));
    await wait(26 * 60 * minute);
    service.rebuild();
    await page.boot();
    await converted(page);
    const claims = of(readOverview(page.overview()), "personal");
    assert.ok(numbers(claims).length >= 3 && claims.some(c => c.tokens != null), "the week goes on:" + list(claims));
    service.relogin();
    if (empty) await page.boot();
    service.rebuild();
    await page.boot();
    last(of(readOverview(page.overview()), "personal"), claims, "the packet has its last reading under another name");
    await converted(page);
    last(of(readOverview(page.overview()), "personal"), claims, "the conversions arrived");
    page.close();
  });
}

test("the first packet of a new run is a little older than what is on screen: its own reading is the current one", async () => {
  const { service, page } = await looked();
  service.rebuild();
  const older = service.snap;
  await wait(5000);
  service.observe("personal/five_hour", "use", 3);
  service.rebuild();
  await page.boot();
  await converted(page);
  restart(service);
  service.snap = { ...older, boot: service.boot, epoch: 1 };
  await page.boot();
  const now = of(readOverview(page.overview()), "personal");
  assert.equal(now[0].percent, older.quota.find(figure => figure.id === "claude.personal.5h").left + "%", list(now));
  assert.equal(now[0].aged, false, list(now));
  page.close();
});

