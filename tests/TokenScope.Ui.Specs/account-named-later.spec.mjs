// The conversions bring a number and do not say whose it is. Of Claude it waits for a packet that names its account. Codex
// is told by /live, and Antigravity by the end of its window: their numbers stay when the service begins anew meanwhile.
import assert from "node:assert/strict";
import { test } from "node:test";
import { Page, Service, day, hour, minute, readOverview, rewind, wait } from "../review-r39/sim.mjs";

test("Codex signs in to another account and the page is opened twice before a full packet is there: its number stays until /live answers", async () => {
  rewind();
  const service = new Service(), memory = new Map();
  let page = new Page(service, memory);
  const again = async () => { page.close(); page = new Page(service, memory); await page.open(); };
  const cards = () => readOverview(page.overview()).filter(c => /OpenAI|GPT/.test(c.place));
  const shows = (own, when) => assert.ok(cards().every(c => (c.percent ?? c.basis?.percent) === own), when + ":" + cards().map(c => `\n      ${c.place} => ${c.text}`).join(""));
  await page.open();
  service.rebuild();
  await page.boot();
  service.switchTo("openai", "b", false);
  await wait(1000);
  const own = service.observe("openai/primary", "use", 4).percent + "%";
  await again();
  await page.boot();
  await page.live();
  shows(own, "/live names the account");
  await again();
  await page.hero();
  shows(own, "opened again, the conversions answer first");
  await page.boot();
  shows(own, "the service has begun anew and /live has not answered yet");
  await page.live();
  shows(own, "/live has answered");
  page.close();
});

// The session is over, so the card has gone on to the week of the packet from before.
test("Claude signs in to an account without any reading after its session has ended: the week of the one before leaves", async () => {
  rewind();
  const service = new Service(), page = new Page(service, new Map());
  service.observe("personal/five_hour", "use", 162);
  service.observe("personal/weekly_all", "use", 89);
  await wait(1000);
  service.rebuild();
  await page.open();
  await page.boot();
  while (await page.hero() !== "none");
  const cards = () => readOverview(page.overview()).filter(c => /Claude 个人|Fable|总览 Opus$/.test(c.place));
  const list = () => cards().map(c => `\n      ${c.place} => ${c.text}`).join("");
  assert.match(cards()[0].text, /5 小时/, "to begin with:" + list());
  await wait(5 * hour);
  service.rebuild();
  await page.boot();
  assert.match(cards()[0].text, /7 天额度/, "the session has ended:" + list());
  service.switchTo("personal", "b");
  await page.boot();
  service.rebuild();
  await page.boot();
  for (const when of ["the packet names the account", "the conversions arrived"]) {
    assert.ok(cards().every(c => c.percent == null && c.tokens == null && c.over == null), `${when}, numbers of the account before:${list()}`);
    while (await page.hero() !== "none");
  }
  page.close();
});
