// Google's last 48 hours are one count, the one of the overview packet. The main card, the usage table and the head of the
// Google page show it. The pages run against the stand-in service of ../review-r39/sim.mjs.
import assert from "node:assert/strict";
import { test } from "node:test";
import { METERS, Page, Service, minute, readStrip, readUsageTable, rewind, seen, wait, words } from "../review-r39/sim.mjs";

const flash = "gemini-4-neon";
const split = count => count ? [[flash, count - 7], ["gemini-4-neon-high", 7]] : [];
// `change` edits the count before it is sent; `models` are the rows the packet has beside it.
async function opened({ change = () => {}, models = split } = {}) {
  rewind();
  const service = Object.assign(new Service(), { change, models }), { bootstrap } = service;
  service.bootstrap = () => {
    const answer = bootstrap.call(service), { overview } = answer.packet.views;
    const count = overview.usage.find(row => row.period === "48h").parts.find(row => row.provider === "google");
    service.change(count);
    overview.models48h = service.models(count.exact).map(([model, exact]) => ({ provider: "google", model, exact, reasons: [] }));
    service.sent = count.exact;
    return answer;
  };
  for (const meter of Object.keys(METERS)) service.observe(meter, "use", 20);
  service.rebuild();
  const page = new Page(service);
  await page.open();
  for (const step of ["boot", "live", "hero", "scheme", "observations", "boot"]) await page[step]();
  return { service, page };
}
const card = page => words(page.overview().match(/近 48 小时已用[^<]*/)?.[0] ?? "");
const table = page => readUsageTable(page.table("ov-breakdown")).find(row => /近 48 小时/.test(row.place)).parts[2];
const googleSlot = page => page.document.getElementById("google-view").querySelector("#gg-r1a");
async function google(page) {
  await page.look("google");
  const slot = googleSlot(page);
  const [head, body] = [".card-head", ".glance-body"].map(part => slot.querySelector(part).innerHTML);
  await page.look("overview");
  return { head: words(head), body: words(body), html: body };
}
// The count itself, without the 48 of its label.
const digits = text => text.replaceAll(",", "").match(/(?<!近 )\b\d+\b/)?.[0];
async function same(page, count) {
  const { head } = await google(page), read = [table(page), card(page), head];
  assert.deepEqual(read.map(digits), Array(3).fill(String(count)), read.join(" | "));
  return read;
}

test("one count of 48 hours on the main card, in the usage table and at the head of the Google page", async () => {
  const { service, page } = await opened();
  await same(page, service.sent);
  // More was used, and the conversions cannot be had. The count does not wait for them.
  const before = service.sent;
  await wait(minute);
  service.count("google", 4000);
  service.rebuild();
  await page.boot();
  while (await page.heroFail() !== "none");
  assert.equal(service.sent, before + 4000);
  await same(page, service.sent);
  page.close();
});

test("nothing used in 48 hours is written as 0", async () => {
  const { page } = await opened({ change: count => { count.exact = 0; } });
  await same(page, 0);
  page.close();
});

test("a partial count says so, and one that cannot be read now is the last one with its time", async () => {
  const { service, page } = await opened({ change: count => { count.coverage = "partial"; count.reasons = ["pending_usage"]; } });
  for (const text of (await same(page, service.sent)).slice(1)) assert.match(text, /部分覆盖/);
  service.change = () => {};
  await page.boot();
  for (const text of await same(page, service.sent)) assert.doesNotMatch(text, /部分覆盖|读数|:/);
  const before = service.sent, at = seen(Date.now());
  await wait(minute);
  service.ledgerless.add("google");
  service.rebuild();
  await page.boot();
  assert.equal(service.sent, null);
  for (const text of await same(page, before)) assert.match(text, new RegExp(at));
  // Its models are of the same reading: they add up to that count and wait for nothing.
  const { body } = await google(page);
  assert.equal([...body.matchAll(/精确 (\d+) Token/g)].slice(0, 2).reduce((sum, m) => sum + Number(m[1]), 0), before);
  assert.doesNotMatch(body, /未核|各模型等新读数/);
  page.close();
});

test("a packet that nothing has renewed names its time on an open page, as the usage cards do", async () => {
  const { service, page } = await opened(), at = seen(Date.now());
  assert.doesNotMatch(card(page), /读数/);
  await wait(2 * minute);
  assert.match(readStrip(page.strip())[0].head, new RegExp(at));
  assert.match(card(page), new RegExp(at + " 的读数"));
  service.rebuild();
  await page.boot();
  await page.look("google");
  const head = () => words(googleSlot(page).querySelector(".card-head").innerHTML), again = seen(Date.now());
  assert.doesNotMatch(head(), /读数/);
  await wait(2 * minute);
  assert.match(head(), new RegExp(again + " 的读数"));
  page.close();
});

test("the Google page names where its counts come from, and what its models leave out of the total", async () => {
  const { service, page } = await opened();
  const whole = await google(page);
  assert.doesNotMatch(whole.body, /没有按模型分开/);
  assert.match(whole.html, /Antigravity 调用记录/);
  assert.doesNotMatch(whole.html, /T3 本机记录/);
  service.models = count => split(count - 5000);
  await page.boot();
  assert.match((await google(page)).body, /另有 5000 Token 没有按模型分开的记录/);
  page.close();
});
