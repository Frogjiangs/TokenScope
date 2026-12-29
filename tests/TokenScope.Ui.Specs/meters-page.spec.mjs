// One pool of quota has one percentage, one time and one state, wherever the page shows it. The real store, loader, cards
// and tables run against the stand-in service of ../review-r39/sim.mjs. What is checked is what a person reads.
import assert from "node:assert/strict";
import { test } from "node:test";
import { Page, Service, day, hour, minute, rewind, seen, wait, words } from "../review-r39/sim.mjs";

const meters = ["openai/primary", "personal/weekly_all", "school/five_hour", "google/weekly", "google/5h"];
const share = "[<>]?\\d+(?:\\.\\d+)?%", stamp = "(?:\\d\\d/\\d\\d )?\\d\\d:\\d\\d";
const phrase = new RegExp(`(已重置，等新读数|来源不一致)(?:[^%]*?(上次 ${share} · ${stamp}))?|暂无读数|上次 ${share} · ${stamp}|${share}`);
const pick = (html, pattern) => words(html.match(pattern)?.[1] ?? "");
const said = text => { const hit = text.match(phrase); return hit ? hit[1] ? [hit[1], hit[2]].filter(Boolean).join(" ") : hit[0] : text; };

// What each place says of a pool: [place, words].
function places(page, meter) {
  const [owner, limit] = meter.split("/"), hero = page.overview(), out = [];
  const column = brand => hero.split('<section class="v4-col"').find(part => part.startsWith(` data-brand="${brand}"`)) ?? "";
  const head = html => pick(html, /<div><strong>([^<]*)<\/strong>/) + " " + pick(html, /<\/strong><span>([^<]*)<\/span>/);
  const row = (id, name) => words(page.table("ov-compare").split(`id="ov-compare-${id}"`)[1]?.split("</section>")[0].split("<tr>").find(part => name.test(words(part))) ?? "");
  if (owner === "openai") out.push(["总览", head(column("openai"))], ["对照", row("openai", /7 天/)]);
  if (owner === "personal" || owner === "school") {
    const name = owner === "school" ? "机构" : "个人", part = column("anthropic").split('<div class="v4-acct-row">')[owner === "school" ? 2 : 1] ?? "";
    out.push(["总览", words(part.split('<div class="v4-col-models')[0])], ["对照", row("anthropic", owner === "school" ? /^机构 · 5 小时额度/ : /^个人 · 7 天额度/)]);
    const html = page.detail("anthropic", owner === "school" ? "an-r1a" : "an-r1b");
    out.push([`Claude 页大圈（${name}）`, head(html.split('<div class="v3-pools"')[0])]);
    for (const line of html.split('<button type="button" class="v3-pool-row"').slice(1)) if (owner === "school" && /5 小时/.test(line)) out.push(["Claude 页池", words("<" + line)]);
    const card = html.split('data-v3-card="').find(part => part.startsWith("anthropic:" + owner + ":opus")) ?? "";
    if (/剩余额度/.test(card)) out.push(["Claude 页 Opus 卡", words(card.split("balance-forecast")[1].split("</article>")[0])]);
  }
  if (owner === "google") {
    const both = head(column("google")), name = limit === "5h" ? "5 小时额度" : "7 天额度";
    out.push(["总览", both.slice(both.indexOf(name) + name.length)], ["对照", row("google", limit === "5h" ? /^Gemini · 5 小时额度/ : /^Gemini · 7 天额度/)]);
    for (const cell of page.detail("google", "gg-r1b").split('<div class="v3-cell"').slice(1)) if (words(cell).includes(limit === "5h" ? "5 小时" : "7 天")) out.push(["Google 页池", words("<" + cell)]);
  }
  return out;
}
// A page that nobody sees is drawn when it is opened: all are looked at, as in a glance through the tabs.
async function one(page, meter, expected, when) {
  for (const view of ["anthropic", "google", "overview"]) await page.look(view);
  // The table has no row for a pool that is not there.
  const all = places(page, meter).filter(([place, text]) => text || place !== "对照");
  assert.ok(all.length >= 2, when);
  for (const [place, text] of all) assert.equal(said(text), expected, `${when}: ${meter} ${place} => ${text}`);
}
const now = service => meter => `${service.reading(meter).percent}%`;
const last = reading => `上次 ${reading.percent}% · ${seen(reading.at)}`;
const packets = ["boot", "live", "hero", "scheme", "observations", "boot"];

async function opened(memory = new Map(), service = new Service()) {
  if (!service.snap) {
    rewind();
    for (const meter of meters) service.observe(meter, "use", 20);
  }
  service.rebuild();
  const page = new Page(service, memory);
  await page.open();
  for (const step of packets) await page[step]();
  return { page, service, memory };
}

test("every place says the same of a pool: read now, and when it has grown old without a packet, and when its round is over", async () => {
  const { page, service } = await opened();
  for (const meter of meters) await one(page, meter, now(service)(meter), "read now");
  await wait(18 * minute);
  for (const meter of meters) await one(page, meter, last(service.reading(meter)), "nothing new for eighteen minutes");
  const session = service.reading("school/five_hour");
  await wait(session.reset - Date.now() + 1000);
  await one(page, "school/five_hour", "已重置，等新读数 " + last(session), "after the round");
});

test("the service starts anew and its answers come one by one: no place is ahead of the other, and no number leaves", async () => {
  const { page, service } = await opened();
  const before = Object.fromEntries(meters.map(meter => [meter, service.reading(meter)]));
  await wait(60 * minute);
  Object.assign(service, { boot: "B2", epoch: 1, seq: 0, snap: null });
  service.observe("personal/weekly_all", "use", 3);
  for (const step of ["boot", "scheme", "observations", "hero"]) {
    await page[step]();
    for (const meter of ["personal/weekly_all", "school/five_hour"]) await one(page, meter, last(before[meter]), "after " + step);
  }
  service.rebuild();
  await page.boot();
  await one(page, "personal/weekly_all", now(service)("personal/weekly_all"), "the packet has the new reading");
  await one(page, "school/five_hour", last(before["school/five_hour"]), "nobody has read this one since");
});

test("opened again, the page begins with the last numbers and their time", async () => {
  const { page, service, memory } = await opened();
  page.close();
  await wait(5 * minute);
  const again = new Page(service, memory);
  await again.open();
  for (const meter of meters) await one(again, meter, last(service.reading(meter)), "before any answer");
  await again.boot();
  for (const meter of meters) await one(again, meter, now(service)(meter), "the same readings are current");
});

test("another account: not one frame with a number of the account before", async () => {
  const { page, service } = await opened();
  const old = service.reading("personal/weekly_all"), hero = page.document.getElementById("ov-r1a"), drawn = [];
  const { set } = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(hero), "innerHTML");
  Object.defineProperty(hero, "innerHTML", { configurable: true, get() { return this.html; }, set(html) { drawn.push(html); set.call(this, html); } });
  service.switchTo("personal", "b");
  service.quotaFirst = true;
  await page.boot();
  for (const meter of ["school/five_hour", "google/weekly", "openai/primary"]) await one(page, meter, now(service)(meter), "the other suppliers go on");
  await one(page, "personal/weekly_all", "暂无读数", "the new account has not been read");
  for (const html of drawn) assert.ok(!words(html.split('data-brand="anthropic"')[1]).includes(old.percent + "%"), "a frame with " + old.percent + "%");
  service.observe("personal/weekly_all", "use", 5);
  service.rebuild();
  await page.boot();
  await one(page, "personal/weekly_all", now(service)("personal/weekly_all"), "its first reading");
});

test("the Tokens stand beside the reading they were made from; late ones say so, and the ones before carry their time", async () => {
  const { page, service } = await opened();
  const fable = () => words(page.overview().split('data-model-id="claude-fable-5-2"')[1].split("</article>")[0]);
  const first = service.reading("personal/weekly_all"), worth = service.tokens(first).left + 1;
  assert.ok(fable().includes("约 " + worth) && !fable().includes("上次") && !fable().includes(`${first.percent}% ·`), fable());
  await wait(3 * minute);
  service.observe("personal/weekly_all", "use", 3);
  service.rebuild();
  await page.boot();
  assert.ok(fable().includes("约 " + worth) && fable().includes(`上次估算 ${seen(first.at)} 按 ${first.percent}%`), "the ones before: " + fable());
  await one(page, "personal/weekly_all", now(service)("personal/weekly_all"), "the percentage does not wait");
  service.observe("personal/weekly_all", "reset");
  await wait(2 * day);
  service.observe("personal/weekly_all", "reset");
  service.rebuild();
  await page.boot();
  assert.ok(fable().includes("换算中") && !/约 \d/.test(fable()), "none of another round: " + fable());
});

test("two sources disagree: every place says so, with the last number behind it", async () => {
  const { page, service } = await opened(), reading = service.reading("school/five_hour");
  await wait(hour / 10);
  service.conflicts.add("school/five_hour");
  service.rev++;
  service.rebuild();
  for (const step of ["boot", "scheme"]) await page[step]();
  await one(page, "school/five_hour", "来源不一致 " + last(reading), "in dispute");
});

// The labels that a page shows one after the other while `run` goes on.
async function labels(page, id, run) {
  const label = () => page.store.figures.get(id)?.state ?? "gone", seen = [], first = label();
  const leave = page.store.figures.subscribe(() => { if (label() !== (seen.at(-1) ?? first)) seen.push(label()); });
  await run();
  leave();
  return seen;
}

test("a reading of Codex that names no account: the packets and the stream say the same of it, and the label stands still", async () => {
  const { page, service } = await opened(), quota = service.quota.bind(service);
  // QuotaFigures.cs: a reading without an owner is not confirmed. /live calls the same one "local".
  service.quota = () => quota().map(figure => figure.provider === "openai" ? { ...figure, hold: "unconfirmed" } : figure);
  service.lead = "local";
  await wait(minute);
  const reading = service.observe("openai/primary", "use", 2);
  const stream = async () => { page.store.receiveQuota({ bootId: service.boot, scopeEpoch: service.epoch, quota: service.quota() }); await page.flush(); };
  service.rebuild();
  await page.boot();
  const told = await labels(page, "openai.7d", async () => {
    for (let i = 0; i < 4; i++) { await stream(); await page.live(); await wait(20000); service.rebuild(); await page.boot(); }
  });
  assert.deepEqual(told, [], "the same reading keeps its label");
  await one(page, "openai/primary", last(reading), "every place");
});

test("the same percentage read again: the Tokens beside it stay as they are, also before their own conversion", async () => {
  const { page, service } = await opened();
  const cards = () => page.overview().split("<article").slice(1, 7).map(part => words("<" + part.split("</article>")[0]));
  const before = cards();
  await wait(4 * minute);
  for (const meter of meters) service.observe(meter, "same");
  service.rebuild();
  await page.boot();
  await page.live();
  assert.deepEqual(cards(), before);
});

test("the service starts anew and at first knows only one supplier: the last numbers of the others stay", async () => {
  const { page, service } = await opened(), quota = service.quota.bind(service);
  const before = Object.fromEntries(meters.map(meter => [meter, service.reading(meter)]));
  await wait(20 * minute);
  Object.assign(service, { boot: "B2", epoch: 1, seq: 0, snap: null, quotaFirst: true });
  service.quota = () => quota().filter(figure => figure.provider === "openai");
  for (let i = 0; i < 2; i++) {
    await page.boot();
    for (const meter of meters) await one(page, meter, last(before[meter]), "packet " + (i + 1) + " after the start");
    service.snap = null;
  }
  // The first real packet has read them all. What it does not name is gone, as with its account.
  service.quota = () => quota().filter(figure => figure.id !== "claude.school.5h");
  service.rebuild();
  await page.boot();
  await one(page, "personal/weekly_all", last(before["personal/weekly_all"]), "read by now");
  await one(page, "school/five_hour", "暂无读数", "nobody is signed in there any more");
});

test("two accounts of Google: each card has the percentages of its own account, whichever the packets name first", async () => {
  const { page, service } = await opened(), quota = service.quota.bind(service), observations = service.observations.bind(service);
  const iso = time => new Date(time).toISOString(), other = { left: 41, at: Date.now() - minute, reset: Date.now() + 3 * day };
  service.quota = () => quota().concat({ id: "google-2.gemini.7d", provider: "google", slot: "gemini", minutes: 10080, source: "antigravity", left: other.left, readAt: iso(other.at),
    staleAt: iso(other.at + 17 * minute), resetsAt: iso(other.reset), hold: null, state: "current", until: null });
  // The keys of the instances are new in every generation, and here the second account sorts first.
  service.observations = () => {
    const answer = observations(), [first] = answer.packet.instances, point = { checkedAt: iso(other.at), resetAt: iso(other.reset), usedPercent: 100 - other.left, remainingPercent: other.left, state: "observed" };
    answer.packet.instances.unshift({ ...first, instanceKey: "a-second", pools: [{ ...first.pools.find(pool => pool.windowSeconds === 604800), poolKey: "a-second:weekly", current: point, history: [point] }] });
    return answer;
  };
  const cards = async () => {
    await page.look("google");
    return page.detail("google", "gg-r1b").split('<p class="v3-gg-inst">').slice(1).map(part => said(words(part.split('<div class="v3-cell"').slice(1).map(cell => "<" + cell).find(cell => words(cell).includes("7 天")) ?? "")));
  };
  const own = () => `${service.reading("google/weekly").percent}%`;
  service.rebuild();
  await page.boot();
  await page.observations();
  assert.deepEqual(await cards(), ["41%", own()]);
  // The list is a reading ahead of the packet of the page, then the packet is ahead of the list.
  await wait(3 * minute);
  service.observe("google/weekly", "use", 4);
  service.rebuild();
  await page.boot();
  assert.deepEqual(await cards(), ["41%", own()]);
  const shown = own();
  service.observe("google/weekly", "use", 4);
  await page.observations();
  assert.deepEqual(await cards(), ["41%", shown]);
});

test("a model with a week of its own: its cards show that week once less of it is left, and every place calls it the same", async () => {
  const { page, service } = await opened(), quota = service.quota.bind(service), week = service.reading("personal/weekly_all").percent;
  const card = (html, mark) => words("<i " + html.split(mark)[1].split("</article>")[0]);
  for (const [left, hold, counts] of [[100, "inactive", false], [(week + 100) / 2, null, false], [7, null, true]]) {
    service.quota = () => [...quota(), { ...quota().find(figure => figure.id === "claude.personal.7d"), id: "claude.personal.7d.scoped-fable", left, hold }];
    await wait(minute);
    service.rebuild();
    await page.boot();
    for (const view of ["anthropic", "overview"]) await page.look(view);
    const overview = page.overview(), claude = page.detail("anthropic", "an-r1b");
    for (const text of [card(overview, 'data-model-id="claude-fable-5-2"'), card(claude, 'data-v3-card="anthropic:personal:fable"')]) {
      assert.equal(/Fable (7 天额度|专用)/.test(text), counts, text);
      if (counts) assert.match(text, /(^|\s)7%/);
      assert.ok(!counts || !text.includes("换算中"), text);
    }
    assert.ok(!card(claude, 'data-v3-card="anthropic:personal:opus"').includes("Fable"), "the other model");
    const row = words(page.table("ov-compare")).match(/个人 · Fable 7 天额度 Fable (.*?)未换算/)?.[1] ?? "";
    assert.match(row, hold ? /该池未生效/ : new RegExp(`(^|\\s)${left}%`), words(page.table("ov-compare")));
  }
});
