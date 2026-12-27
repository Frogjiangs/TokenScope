// The service begins a new generation when it is started and when a supplier's account changes. Its first answers are
// empty, and each source is read at its own pace. The pages run against the stand-in service of ../review-r39/sim.mjs.
// overview-identity.spec.mjs has the main cards; these are the other places and the ways a page is opened and closed.
import assert from "node:assert/strict";
import { test } from "node:test";
import { pathToFileURL } from "node:url";
import { METERS, Page, Service, minute, readClaude, readGoogle, readOverview, readPools, readStrip, readUsageTable, rewind, seen, wait, words, www } from "../review-r39/sim.mjs";

// SIM_WWW=<another wwwroot> runs the same on other page files.
const { createSupplierStore } = await import(pathToFileURL(www + "/supplier-store.js").href);

const number = claim => claim.tokens ?? claim.percent;
const cache = "tokenscope-glance-v1";
const parts = {
  anthropic: page => [...readClaude(page.detail("anthropic", "an-r1a"), "school"), ...readClaude(page.detail("anthropic", "an-r1b"), "personal")],
  google: page => readGoogle(page.detail("google", "gg-r1a"), page.detail("google", "gg-r1b")),
  overview: page => readOverview(page.overview()),
};
const numbers = claims => claims.map(claim => claim.place + " " + number(claim));
const restart = service => Object.assign(service, { boot: "B" + (Number(service.boot.slice(1)) + 1), epoch: 1, seq: 0, snap: null });

async function opened(service = new Service(), meters = Object.keys(METERS)) {
  rewind();
  for (const meter of meters) service.observe(meter, "use", 20);
  service.rebuild();
  const memory = new Map(), page = new Page(service, memory);
  await page.open();
  for (const step of ["boot", "live", "hero", "scheme", "observations", "boot"]) await page[step]();
  return { service, memory, page };
}

// The first answer after a start: the readings of the accounts have not been looked at yet.
const nobody = service => {
  const answer = service.scheme(), { packet } = answer;
  return { ...answer, facts: [], packet: { ...packet, refreshState: "refreshing", refreshPending: true, accounts: packet.accounts.map(account =>
    ({ ...account, scopeKey: null, accountKey: null, state: "missing", reasons: ["missing_account"], pools: [], bottlenecks: [], history: [], flow: [], models48h: [] })) } };
};

for (const [view, answer] of [["anthropic", "scheme"], ["google", "observations"]]) {
  test(`the ${view} page keeps its numbers until its source has been read anew`, async () => {
    const { service, page } = await opened();
    await page.look(view);
    const before = parts[view](page);
    assert.ok(before.length >= 4 && before.every(claim => number(claim) != null), numbers(before).join("\n"));
    assert.ok(before.every(claim => !claim.aged));
    await wait(minute);
    restart(service);
    await page.boot();
    const waiting = parts[view](page);
    assert.deepEqual(numbers(waiting), numbers(before), "the first packet is empty");
    for (const claim of waiting) if (claim.percent != null && !claim.cardFallback) assert.ok((claim.aged || claim.tokens) && claim.time, "not named as the last one: " + claim.text);
    assert.match(page.document.getElementById(view + "-view").querySelector(view === "google" ? "#gg-r1b" : "#an-r1a").querySelector(".card-head").innerHTML, /正在确认账户/);
    await page[answer]();
    service.rebuild();
    await page.boot();
    const after = parts[view](page);
    assert.deepEqual(numbers(after), numbers(before), "its own answer arrived");
    assert.ok(after.every(claim => !claim.aged), after.map(claim => claim.text).join("\n"));
    page.close();
  });
}

test("the lower table keeps a reading that came while another page was open", async () => {
  const { service, page } = await opened();
  const left = () => readPools(page.table("ov-compare")).find(row => row.meter === "school/five_hour").percent, before = left();
  await page.look("google");
  await wait(minute);
  service.observe("school/five_hour", "use", 5);
  service.rebuild();
  await page.boot();
  await wait(minute);
  restart(service);
  await page.look("overview");
  const now = left();
  assert.notEqual(now, before);
  await page.look("google");
  service.observe("school/five_hour", "use", 5);
  service.rebuild();
  await page.boot();
  restart(service);
  await page.boot();
  await page.look("overview");
  const row = readPools(page.table("ov-compare")).find(row => row.meter === "school/five_hour"), top = readOverview(page.overview()).find(claim => claim.meter === "school/five_hour" && claim.percent != null);
  assert.ok(row.aged, row.text);
  assert.equal(row.percent, top.percent, "the card above says " + top.text);
  assert.notEqual(row.percent, now);
  page.close();
});

test("the Claude page keeps an account that the first answer after a start does not know yet", async () => {
  const { service, page } = await opened();
  await page.look("anthropic");
  const before = numbers(parts.anthropic(page)), scheme = service.scheme;
  await wait(minute);
  restart(service);
  await page.boot();
  service.scheme = () => nobody(Object.assign(Object.create(service), { scheme }));
  await page.scheme();
  assert.deepEqual(numbers(parts.anthropic(page)), before);
  // Nobody is signed in any more: the same answer once the service has finished reading, and its packet has no pool of theirs.
  for (const slot of ["school", "personal"]) service.signedOut.add(slot);
  service.rebuild();
  await page.boot();
  service.scheme = () => { const answer = nobody(Object.assign(Object.create(service), { scheme })); return { ...answer, packet: { ...answer.packet, refreshPending: false, refreshState: "ready" } }; };
  await page.scheme();
  assert.ok(parts.anthropic(page).every(claim => number(claim) == null), numbers(parts.anthropic(page)).join("\n"));
  page.close();
});

test("the Claude page keeps its numbers when its ledger cannot be opened just after the service began anew", async () => {
  const { service, page } = await opened();
  await page.look("anthropic");
  const before = numbers(parts.anthropic(page)), scheme = service.scheme;
  await wait(minute);
  restart(service);
  await page.boot();
  // ClaudeSchemeBService.cs Empty: no account, and nothing more will come by itself.
  service.scheme = () => { const answer = nobody(Object.assign(Object.create(service), { scheme })); return { ...answer, packet: { ...answer.packet, coverage: "unavailable",
    refreshPending: false, refreshState: "failed", reasons: ["source_unavailable", "refresh_failed"] } }; };
  for (let i = 0; i < 2; i++) { await page.scheme(); await wait(8000); await page.boot(); }
  assert.deepEqual(numbers(parts.anthropic(page)), before);
  assert.ok(parts.anthropic(page).every(claim => claim.percent == null || claim.cardFallback || claim.aged && claim.time), parts.anthropic(page).map(claim => claim.text).join("\n"));
  service.scheme = scheme;
  service.rebuild();
  await page.boot();
  await page.scheme();
  assert.ok(parts.anthropic(page).every(claim => !claim.aged), parts.anthropic(page).map(claim => claim.text).join("\n"));
  page.close();
});

test("another account on the Claude page: the numbers of the one before leave with the packet that has its own", async () => {
  const { service, page } = await opened();
  await page.look("anthropic");
  const own = claims => claims.filter(claim => claim.slot === "personal"), before = parts.anthropic(page);
  service.switchTo("personal", "b");
  for (const meter of ["personal/five_hour", "personal/weekly_all"]) service.observe(meter, "use", 41);
  await page.boot();
  assert.ok(own(parts.anthropic(page)).every(claim => claim.aged || claim.tokens || claim.cardFallback), "the account before stands as the current one");
  service.rebuild();
  await page.boot();
  const now = own(parts.anthropic(page)), old = new Set(own(before).map(number));
  assert.ok(now.length && now.every(claim => !old.has(number(claim))), now.map(claim => claim.text).join("\n"));
  assert.deepEqual(numbers(parts.anthropic(page).filter(claim => claim.slot === "school")), numbers(before.filter(claim => claim.slot === "school")));
  page.close();
});

test("Google's count of the last 48 hours stays in the head of its column until the new run has read its own", async () => {
  const { service, page } = await opened();
  const count = () => page.overview().match(/近 48 小时已用 [^<]*/)?.[0], before = count(), at = seen(Date.now());
  assert.ok(before);
  await wait(minute);
  restart(service);
  await page.boot();
  assert.equal(count(), before);
  // Nothing has been read for longer than a count is of now.
  await wait(minute);
  assert.equal(count(), `${before} · ${at} 的读数`);
  service.epoch++;
  await page.boot();
  assert.equal(count(), `${before} · ${at} 的读数`, "another change before anything was read");
  // Nothing was used in the last 48 hours. No older count comes back with the next change.
  for (const row of service.days.values()) row.google = 0;
  service.rebuild();
  await page.boot();
  assert.equal(count(), "近 48 小时已用 0");
  service.epoch++;
  await page.boot();
  assert.equal(count(), "近 48 小时已用 0");
  page.close();
});

test("the model card of the Claude page follows the newest reading of its limit while the conversions of the new run are missing", async () => {
  const { service, page } = await opened();
  await page.look("anthropic");
  const school = () => parts.anthropic(page).filter(claim => claim.slot === "school"), card = () => school().find(claim => claim.place.startsWith("学校页卡"));
  assert.ok(card().tokens);
  for (const kind of ["use", "reset"]) {
    await wait(minute);
    restart(service);
    const { percent } = service.observe("school/five_hour", kind, 7);
    await page.boot();
    service.rebuild();
    await page.boot();
    await page.scheme();
    const now = school();
    assert.ok(now.some(claim => claim.percent === percent + "%" && !claim.aged), kind + ": " + now.map(claim => claim.text).join("\n"));
    // Within one run the Tokens stay, with the percentage and time they were made from. A new run has none yet.
    if (kind === "use") assert.ok(card().tokens && card().basis.time && card().basis.percent !== percent + "%", card().text);
    else assert.ok(card().percent === percent + "%" && !card().aged, card().text);
    while (await page.hero() !== "none");
    assert.ok(card().tokens && card().basis.percent === percent + "%", card().text);
  }
  page.close();
});

test("a Codex reading that is told only later whose it is keeps its Tokens", async () => {
  const { service, page } = await opened();
  const codex = () => parts.overview(page).filter(claim => /GPT|OpenAI/.test(claim.place));
  await wait(minute);
  service.switchTo("openai", "b", true);
  service.observe("openai/primary", "use", 45);
  service.rebuild();
  await page.boot();
  while (await page.hero() !== "none");
  const before = codex();
  assert.ok(before[0].percent === "55%" && before.slice(1).every(claim => claim.tokens && claim.basis.percent === "55%"), before.map(claim => claim.text).join("\n"));
  service.epoch++;
  service.rebuild();
  await page.boot();
  assert.deepEqual(numbers(codex()), numbers(before), "the service began anew");
  await page.live();
  assert.deepEqual(numbers(codex()), numbers(before), "/live named the account");
  assert.ok(!codex()[0].aged);
  // The next reading of that account goes on from there, and one of the account before does not.
  await wait(minute);
  service.observe("openai/primary", "use", 2);
  await page.live();
  assert.equal(codex()[0].percent, "53%");
  assert.ok(codex().slice(1).every(claim => claim.tokens == null || claim.basis.percent === "55%"), codex().map(claim => claim.text).join("\n"));
  service.switchTo("openai", "a", true);
  await page.live();
  assert.ok(codex().every(claim => claim.percent !== "53%" && (claim.tokens == null || claim.basis.percent === codex()[0].percent)), codex().map(claim => claim.text).join("\n"));
  page.close();
});

test("a page that is closed while the service is still reading leaves the last whole page for the next time", async () => {
  const { service, memory, page } = await opened();
  const before = numbers(parts.overview(page));
  await wait(minute);
  await page.show(true);
  const kept = memory.get(cache);
  await page.show(false);
  await wait(11 * minute);
  restart(service);
  await page.boot();
  page.close();
  assert.equal(memory.get(cache), kept);
  const next = new Page(service, memory);
  await next.open();
  assert.deepEqual(numbers(parts.overview(next)), before);
  await next.boot();
  assert.deepEqual(numbers(parts.overview(next)), before);
  next.close();
});

test("the first packet is not taken before the stored page has been drawn, and no page waits without a stored one", async () => {
  const { service, memory, page } = await opened();
  page.close();
  restart(service);
  service.rebuild();
  for (const stored of [true, false]) {
    let drawn;
    const store = createSupplierStore({ navigationId: "drawn", drawn: new Promise(done => { drawn = done; }),
      storage: { getItem: key => stored ? memory.get(key) ?? null : null, setItem() {} }, fetchJson: async () => service.bootstrap().packet });
    const boot = store.fence()?.bootId;
    const answer = store.request("/api/v1/overview/bootstrap?tz=UTC");
    for (let i = 0; i < 5; i++) await new Promise(done => setImmediate(done));
    assert.equal(store.fence()?.bootId, stored ? boot : service.boot);
    assert.equal(Boolean(boot), stored);
    drawn();
    assert.equal((await answer).status, "accepted");
    assert.equal(store.fence().bootId, service.boot);
    store.dispose();
  }
});

test("a Codex week that nobody has used yet keeps its Tokens while its end moves along with every reading", async () => {
  rewind();
  const service = new Service(), meter = "openai/primary", codex = page => parts.overview(page).filter(claim => /GPT|OpenAI/.test(claim.place));
  service.observe(meter, "unused");
  service.rebuild();
  const page = new Page(service);
  await page.open();
  for (const step of ["boot", "live", "hero"]) await page[step]();
  const before = numbers(codex(page));
  assert.ok(codex(page).slice(1).every(claim => claim.tokens), before.join("\n"));
  for (let i = 0; i < 4; i++) {
    await wait(20000);
    service.observe(meter, "same");
    await page.live();
    assert.deepEqual(numbers(codex(page)), before);
    assert.ok(codex(page).slice(1).every(claim => claim.basis.percent === "100%"), "the same percentage of an unused week is worth the same");
  }
  // The first use fixes its end. What was left is shown at once, the Tokens stay beside it with the percentage they are from.
  await wait(20000);
  service.observe(meter, "use", 2);
  await page.live();
  const [head, ...models] = codex(page);
  assert.equal(head.percent, "98%");
  assert.ok(models.every(claim => claim.tokens && claim.basis.percent === "100%" && claim.basis.time), models.map(claim => claim.text).join("\n"));
  page.close();
});

test("Codex signs in to another account and the service never begins anew: after half a minute its answers count for that account", async () => {
  const { service, page } = await opened();
  const models = () => parts.overview(page).filter(claim => /GPT/.test(claim.place));
  service.switchTo("openai", "b", true);
  service.observe("openai/primary", "use", 45);
  await page.live();
  assert.ok(models().every(claim => claim.tokens == null), "the Tokens of the account before");
  service.rebuild();
  for (let i = 0; i < 4; i++) {
    await wait(10000);
    await page.boot();
    await page.live();
    while (await page.hero() !== "none");
  }
  assert.ok(models().every(claim => claim.tokens && claim.basis.percent === "55%"), models().map(claim => claim.text).join("\n"));
  page.close();
});

test("a supplier whose ledger cannot be read right now keeps its count, and the totals above and below go on with it", async () => {
  const { service, page } = await opened();
  const strip = () => Object.fromEntries(readStrip(page.strip()).map(claim => [claim.period, claim])), today = () => readUsageTable(page.table("ov-breakdown")).find(row => row.place.endsWith("今日"));
  const before = strip();
  await wait(minute);
  service.ledgerless.add("anthropic");
  service.observe("openai/primary", "use", 3);
  service.rebuild();
  await page.boot();
  const now = strip();
  for (const period of ["today", "7d", "30d", "all"]) {
    assert.equal(now[period].parts.anthropic, before[period].parts.anthropic, period);
    assert.equal(now[period].total, Object.values(now[period].parts).reduce((sum, n) => sum + n, 0), period);
    assert.ok(now[period].total > before[period].total, period);
  }
  assert.match(now.today.head, /^Anthropic 12:00 的用量 · 更新中$/);
  assert.match(today().total, new RegExp(`^${now.today.total}（含 Anthropic 12:00）$`));
  service.ledgerless.clear();
  service.rebuild();
  await page.boot();
  assert.equal(strip().today.head, "");
  assert.equal(words(today().total), String(strip().today.total));
  page.close();
});
