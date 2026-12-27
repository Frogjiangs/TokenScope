// Numbers on the overview when the service starts anew, when one supplier changes its account and when Codex signs in
// to another account. The real store, loader, main cards, usage strip and lower tables run against the stand-in service
// of ../review-r39/sim.mjs, which builds its packets by the rules of the C# code. What is checked is what a person reads.
//   SIM_WWW=<another wwwroot> SIM_LEGACY=1   runs the same on the page files of 4359b0d
import assert from "node:assert/strict";
import { test } from "node:test";
import { METERS, Page, Service, minute, readOverview, readPools, readStrip, readUsageTable, rewind, wait } from "../review-r39/sim.mjs";

const places = page => new Map(readOverview(page.overview()).map(claim => [claim.place, claim]));
const number = claim => claim.tokens ?? claim.percent;
const list = claims => [...claims.values()].map(claim => `\n      ${claim.place} => ${claim.text}`).join("");
const owned = { openai: /OpenAI|GPT/, personal: /Claude 个人|Fable|总览 Opus$/, school: /Claude 学校|Opus 学校行/, google: /Google|Gemini/ };
// The Opus card speaks for the school account while the personal one has no Tokens, and says so.
const ofOwner = (claims, owner) => new Map([...claims].filter(([place, claim]) => owned[owner].test(place)
  && !(owner === "personal" && claim.text.includes("学校 · "))));
const without = (claims, owner) => new Map([...claims].filter(([place]) => !owned[owner].test(place)));

// Every number stays the number it was. One that is named as the last one says from when it is.
function stays(before, after, when) {
  const lost = [...before.values()].filter(claim => number(claim) != null && (!after.has(claim.place) || number(after.get(claim.place)) == null));
  assert.equal(lost.length, 0, `${when}: ${lost.length} of ${before.size} numbers are gone:${list(new Map(lost.map(c => [c.place, after.get(c.place) ?? c])))}`);
  for (const claim of before.values()) assert.equal(number(after.get(claim.place)), number(claim), `${when}: another number at ${claim.place}: ${after.get(claim.place).text}`);
  dated(after, when);
}
function dated(claims, when) {
  for (const claim of claims.values()) if (claim.aged && claim.percent != null)
    assert.ok(claim.time ?? claim.googleTime, `${when}: a last reading without its time at ${claim.place}: ${claim.text}`);
}
// The numbers of an account that is no longer the one of its supplier. As the last one, with its time, a number may stand only
// for as long as nothing says whose account it is now.
const spent = (service, meter, who) => {
  const readings = service.readings.filter(r => r.meter === meter && r.who === who);
  return new Set(readings.flatMap(r => { const { left } = service.tokens(r); return [r.percent + "%", left, left + 1]; }));
};
function gone(service, claims, meter, who, when) {
  const old = spent(service, meter, who);
  const left = [...claims.values()].filter(c => old.has(number(c)) || old.has(c.basis?.percent) || old.has(c.over));
  assert.equal(left.length, 0, `${when}: still the numbers of the account before:${list(new Map(left.map(c => [c.place, c])))}`);
}
const never = (service, claims, meter, who, when) => {
  const old = spent(service, meter, who);
  const left = [...claims.values()].filter(c => c.percent != null && old.has(c.percent) && !c.aged);
  assert.equal(left.length, 0, `${when}: the percentage of the account before stands as the current one:${list(new Map(left.map(c => [c.place, c])))}`);
};
const totals = page => new Map(readStrip(page.strip()).filter(c => ["today", "yesterday", "7d", "30d", "all"].includes(c.period)).map(c => [c.period, c]));
function countsStay(before, after, when) {
  assert.ok(before.size >= 4 && [...before.values()].every(c => c.total > 0), "The usage strip had no numbers to begin with.");
  for (const [period, claim] of before) {
    const next = after.get(period);
    assert.equal(next?.total, claim.total, `${when}: usage of ${period} was ${claim.text} and is now ${next?.text}`);
    assert.deepEqual(next.parts, claim.parts, `${when}: usage of ${period} was ${claim.text} and is now ${next.text}`);
  }
}

// Every limit has a reading and a conversion, and the page shows them all.
async function looked(service = new Service()) {
  for (const meter of Object.keys(METERS)) service.observe(meter, "use", 20);
  service.rebuild();
  const memory = new Map(), page = new Page(service, memory);
  await page.open();
  await page.boot();
  await page.live();
  await page.hero();
  const claims = places(page);
  assert.equal([...claims.values()].filter(c => number(c) != null).length, 11, "The overview does not show its eleven numbers to begin with:" + list(claims));
  return { service, memory, page, claims, counts: totals(page) };
}
const restart = service => Object.assign(service, { boot: "B" + (Number(service.boot.slice(1)) + 1), epoch: 1, seq: 0, snap: null });

// ---------------------------------------------------------------- S30
for (const [name, pause] of [["two minutes", 2 * minute], ["forty minutes", 40 * minute]]) {
  test(`S30 opened ${name} later on a service that has just been started, the overview keeps the numbers of its first frame while the first packet is empty`, async () => {
    rewind();
    const { service, memory, page, claims } = await looked();
    page.close();
    await wait(pause);
    restart(service);
    const next = new Page(service, memory);
    await next.open();
    const first = places(next);
    assert.deepEqual([...first.values()].map(number), [...claims.values()].map(number), "first frame:" + list(first));
    await wait(300);
    await next.boot();
    stays(first, places(next), "the first packet of the new run arrived, empty");
    await next.live();
    stays(first, places(next), "/live answered");
    await wait(6000);
    service.rebuild();
    await next.boot();
    stays(first, places(next), "the packet has its readings again, the conversions are on their way");
    await next.hero();
    stays(first, places(next), "the conversions arrived");
    next.close();
  });
}
test("S30 the conversions of a new run answer before its first packet: they stay too", async () => {
  rewind();
  const { service, memory, page } = await looked();
  page.close();
  await wait(2 * minute);
  restart(service);
  const next = new Page(service, memory);
  await next.open();
  const first = places(next);
  await next.hero();
  stays(first, places(next), "the conversions arrived first");
  await next.boot();
  stays(first, places(next), "then the empty first packet");
  next.close();
});
test("S30 the usage strip keeps its counts while the first packet of a new run is empty", async () => {
  rewind();
  const { service, memory, page, counts } = await looked();
  page.close();
  await wait(2 * minute);
  restart(service);
  const next = new Page(service, memory);
  await next.open();
  countsStay(counts, totals(next), "first frame");
  await wait(300);
  await next.boot();
  countsStay(counts, totals(next), "the first packet of the new run arrived, empty");
  next.close();
});

// ---------------------------------------------------------------- S3
const meterOf = { openai: "openai/primary", personal: "personal/five_hour", school: "school/five_hour", google: "google/weekly" };
const metersOf = owner => Object.keys(METERS).filter(meter => meter.startsWith(owner + "/"));
for (const owner of Object.keys(meterOf)) {
  test(`S3 the ${owner} account changes: the other suppliers keep their numbers, and nothing of the old account stands as current`, async () => {
    rewind();
    const { service, page, claims } = await looked();
    const others = without(claims, owner);
    // The other Claude account takes the place of this one on the Opus card when its own line is gone.
    if (owner === "personal") others.delete("总览 Opus 学校行");
    service.switchTo(owner, "b");
    for (const meter of metersOf(owner)) service.observe(meter, "use", 37);
    await wait(3000);
    await page.boot();
    let now = places(page);
    stays(others, without(now, owner), "the service began again for the new account, its packet is empty");
    never(service, ofOwner(now, owner), meterOf[owner], "a", "the packet is empty");
    dated(now, "the packet is empty");
    if (owner === "openai") await page.live();
    await wait(5000);
    service.rebuild();
    await page.boot();
    now = places(page);
    stays(others, without(now, owner), "the packet has its readings again, the conversions are on their way");
    for (const meter of metersOf(owner)) gone(service, ofOwner(now, owner), meter, "a", "the packet names the new account");
    await page.hero();
    now = places(page);
    stays(others, without(now, owner), "the conversions arrived");
    for (const meter of metersOf(owner)) gone(service, ofOwner(now, owner), meter, "a", "the conversions arrived");
    assert.ok([...ofOwner(now, owner).values()].every(c => number(c) != null), "the new account has its numbers:" + list(now));
    page.close();
  });
}
test("S3 one supplier changes its account: the usage strip keeps its counts", async () => {
  rewind();
  const { service, page, counts } = await looked();
  service.switchTo("school", "b");
  await wait(3000);
  await page.boot();
  countsStay(counts, totals(page), "the service began again, its packet is empty");
  page.close();
});

// ---------------------------------------------------------------- S12
// The last reading of account B is 90% of 12:00. Account A was read at 12:01 with 60%, and that is what is on screen.
async function signedIn(steps = ["boot", "live", "hero"]) {
  const service = new Service();
  service.switchTo("openai", "b", true);
  service.observe("openai/primary", "use", 10);
  service.switchTo("openai", "a", true);
  await wait(minute);
  service.observe("openai/primary", "use", 40);
  service.rebuild();
  const memory = new Map(), page = new Page(service, memory);
  await page.open();
  for (const step of steps) await page[step]();
  const claims = ofOwner(places(page), "openai");
  assert.deepEqual([...claims.values()].map(c => c.percent ?? c.basis.percent), ["60%", "60%", "60%"], "account A is on screen:" + list(claims));
  return { service, memory, page };
}
const codex = page => ofOwner(places(page), "openai");
test("S12 Codex signs in to an account whose last reading is older: the numbers of the account before leave at once", async () => {
  rewind();
  const { service, page } = await signedIn();
  await wait(minute);
  service.switchTo("openai", "b", true);
  await page.live();
  gone(service, codex(page), "openai/primary", "a", "/live names account B");
  assert.equal(codex(page).get("总览 OpenAI 表头").percent, "90%", "/live names account B:" + list(codex(page)));
  page.close();
});
// /live can answer before the first packet. Its next answer, ten seconds later, tells whose the row of that packet is.
for (const steps of [["boot", "live", "hero"], ["live", "boot", "live", "hero"]]) test(`S12 the table below lets go of them with the card, and does not bring them back: ${steps[0]} first`, async () => {
  rewind();
  const { service, page } = await signedIn(steps), rows = () => readPools(page.table("ov-compare")).filter(row => row.meter === "openai/primary");
  assert.deepEqual(rows().map(row => row.percent), ["60%"]);
  const without = when => assert.doesNotMatch(page.table("ov-compare"), /60%/, when);
  await wait(minute);
  service.switchTo("openai", "b", true);
  await page.live();
  without("/live names account B");
  await page.boot();
  without("the packet still has the row of account A");
  service.epoch++;
  await page.boot();
  without("the service noticed, its packet is empty");
  service.rebuild();
  await page.boot();
  await page.live();
  assert.deepEqual(rows().map(row => row.percent), ["90%"], "account B has its own");
  page.close();
});
// The service takes the newest reading, whoever's it is, some seconds before it notices the other account.
for (const steps of [["boot", "live"], ["live", "boot"]]) test(`S12 the row of the new account stands in the table below as soon as a packet has it: ${steps[0]} first`, async () => {
  rewind();
  const { service, page } = await signedIn(), rows = () => readPools(page.table("ov-compare")).filter(row => row.meter === "openai/primary");
  await wait(minute);
  service.switchTo("openai", "b", true);
  service.observe("openai/primary", "use", 20);
  service.rebuild();
  for (const step of steps) await page[step]();
  assert.deepEqual(rows().map(row => row.percent), ["70%"], "the packet has the row of account B, and /live names it");
  // One more reading of the new account comes before the next packet.
  await wait(3000);
  const ahead = service.observe("openai/primary", "use", 1).percent + "%";
  await page.live();
  assert.deepEqual(rows().map(row => row.percent), [ahead], "/live is one reading ahead");
  service.epoch++;
  await page.boot();
  assert.deepEqual(rows().map(row => row.percent), [ahead], "the service noticed, its packet is empty");
  page.close();
});
test("S12 a packet and a conversion from before the service noticed do not bring them back", async () => {
  rewind();
  const { service, page } = await signedIn();
  await wait(minute);
  service.switchTo("openai", "b", true);
  await page.live();
  await page.boot();
  gone(service, codex(page), "openai/primary", "a", "the packet still has the row of account A");
  await wait(4000);
  await page.live();
  gone(service, codex(page), "openai/primary", "a", "/live again");
  service.epoch++;
  await page.boot();
  gone(service, codex(page), "openai/primary", "a", "the service noticed, its packet is empty");
  service.rebuild();
  await page.boot();
  await page.live();
  await page.hero();
  gone(service, codex(page), "openai/primary", "a", "everything is of account B");
  assert.deepEqual([...codex(page).values()].map(c => c.percent ?? c.basis.percent), ["90%", "90%", "90%"], "account B is on screen:" + list(codex(page)));
  page.close();
});

// ---------------------------------------------------------------- S31
test("S31 the login changed while the page was closed: the stored numbers leave as soon as /live names the other account", async () => {
  rewind();
  const { service, memory, page } = await signedIn();
  page.close();
  service.switchTo("openai", "b", true);
  await wait(minute);
  const next = new Page(service, memory);
  await next.open();
  await next.live();
  gone(service, codex(next), "openai/primary", "a", "/live names account B");
  assert.equal(codex(next).get("总览 OpenAI 表头").percent, "90%", "/live names account B:" + list(codex(next)));
  next.close();
});
test("S31 the same when the packet that arrives still has the row of the account before", async () => {
  // The service looks for another login every four seconds. This is the page that is opened in between.
  rewind();
  const { service, memory, page } = await signedIn();
  page.close();
  service.switchTo("openai", "b", true);
  await wait(minute);
  const next = new Page(service, memory);
  await next.open();
  await next.live();
  await next.boot();
  gone(service, codex(next), "openai/primary", "a", "the packet still has the row of account A");
  service.epoch++;
  await next.boot();
  await next.live();
  gone(service, codex(next), "openai/primary", "a", "the service noticed");
  next.close();
});
test("S31 the new account has the newer reading and both limits end within a second: no Tokens of the old one beside it", async () => {
  rewind();
  const service = new Service();
  service.observe("openai/primary", "use", 40);
  const end = service.state("openai/primary").reset;
  service.rebuild();
  const memory = new Map(), page = new Page(service, memory);
  await page.open();
  await page.boot();
  await page.live();
  await page.hero();
  page.close();
  await wait(minute);
  service.switchTo("openai", "b", true);
  service.state("openai/primary").reset = end + 1000;
  service.observe("openai/primary", "use", 45);
  const next = new Page(service, memory);
  await next.open();
  await next.live();
  gone(service, codex(next), "openai/primary", "a", "/live names account B");
  next.close();
});
test("S31 the school account changed while the page was closed: its old percentage never stands as current once a packet of the new generation is there", async () => {
  rewind();
  const { service, memory, page, claims } = await looked();
  page.close();
  service.switchTo("school", "b");
  await wait(minute);
  service.observe("school/five_hour", "use", 400);
  const next = new Page(service, memory);
  await next.open();
  await next.boot();
  let now = places(next);
  never(service, ofOwner(now, "school"), "school/five_hour", "a", "the first packet, empty");
  stays(without(claims, "school"), without(now, "school"), "the first packet, empty");
  service.rebuild();
  await next.boot();
  await next.hero();
  now = places(next);
  gone(service, ofOwner(now, "school"), "school/five_hour", "a", "the packet names account B");
  stays(without(claims, "school"), without(now, "school"), "the packet names account B");
  next.close();
});

// ---------------------------------------------------------------- What a repair must not break: green on beb7a15.
test("control: opened again with the same login, the stored numbers stay when /live, the packet and the conversions answer", async () => {
  for (const order of [["live", "boot", "hero"], ["boot", "live", "hero"], ["hero", "live", "boot"]]) {
    rewind();
    const { service, memory, page, claims } = await looked();
    page.close();
    await wait(3 * minute);
    const next = new Page(service, memory);
    await next.open();
    stays(claims, places(next), "first frame");
    for (const step of order) { await next[step](); stays(claims, places(next), order.join(", ") + ": " + step); }
    next.close();
  }
});
test("control: opened again with the same login and a newer reading, the Tokens stay beside it with the percentage they were made from", async () => {
  rewind();
  const { service, memory, page, claims } = await looked();
  page.close();
  await wait(3 * minute);
  service.observe("openai/primary", "use", 5);
  const next = new Page(service, memory);
  await next.open();
  await next.live();
  const now = codex(next), was = ofOwner(claims, "openai").get("总览 GPT-6.3 Astra");
  assert.notEqual(now.get("总览 OpenAI 表头").percent, claims.get("总览 OpenAI 表头").percent, "the newer percentage is shown at once");
  assert.deepEqual([now.get("总览 GPT-6.3 Astra").tokens, now.get("总览 GPT-6.3 Astra").basis.percent], [was.tokens, was.basis.percent], list(now));
  assert.ok(now.get("总览 GPT-6.3 Astra").basis.time, list(now));
  next.close();
});
test("back from the taskbar after a reset, the table below says so at once, as the cards do, and does not wait for a packet", async () => {
  rewind();
  const { page } = await looked(), rows = () => readPools(page.table("ov-compare")).filter(row => row.meter);
  assert.ok(rows().length >= 6 && rows().every(row => row.percent), page.table("ov-compare"));
  await page.show(true);
  await wait(8 * 24 * 60 * minute);
  await page.show(false);
  for (const row of rows()) assert.ok(row.percent == null && row.over, "its period ended long ago: " + row.place + " => " + row.text);
  page.close();
});
test("control: the lower tables keep their numbers over an empty packet", async () => {
  rewind();
  const { service, page } = await looked();
  const pools = () => readPools(page.table("ov-compare")).filter(c => c.percent != null).map(c => c.place + " " + c.percent);
  const before = pools(), usage = readUsageTable(page.table("ov-breakdown")).map(c => c.total);
  assert.ok(before.length >= 6 && usage.length >= 5, "the tables have numbers to begin with");
  service.switchTo("school", "b");
  await page.boot();
  assert.deepEqual(pools(), before);
  assert.ok(readUsageTable(page.table("ov-breakdown")).every((c, i) => c.total.startsWith(usage[i])));
  page.close();
});
