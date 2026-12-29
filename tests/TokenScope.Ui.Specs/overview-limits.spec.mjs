// Which limit counts, and which numbers belong together, when readings grow old, when nobody has used a week yet and when a
// ledger cannot be read once. The page runs against the stand-in service of ../review-r39/sim.mjs.
//   SIM_WWW=<another wwwroot> SIM_LEGACY=1   runs the same on the page files of 4359b0d
import assert from "node:assert/strict";
import { test } from "node:test";
import { METERS, Page, Service, minute, readOverview, readStrip, readUsageTable, rewind, wait } from "../review-r39/sim.mjs";

const at = (page, place) => readOverview(page.overview()).find(claim => claim.place === "总览 " + place);
async function opened(service) {
  service.rebuild();
  const page = new Page(service);
  await page.open(); await page.boot(); await page.live(); await page.hero();
  return page;
}

for (const [name, apart] of [["read five minutes before", 5 * minute], ["read in the same second", 0]]) {
  test(`a used-up week still counts when the page is brought back twenty minutes later; the session was ${name}`, async () => {
    rewind();
    const service = new Service();
    service.observe("personal/five_hour", "use", 260);
    service.observe("personal/weekly_all", "use", 900);
    await wait(apart);
    service.observe("personal/weekly_all", "zero");
    const page = await opened(service);
    assert.equal(at(page, "Claude 个人").text, "个人 已用完 7 天额度 | 12/25 03:00 重置");
    await page.show(true);
    await wait(20 * minute);
    await page.show(false);
    for (const step of ["first frame", "conversions", "packet"]) {
      if (step === "conversions") await page.hero();
      if (step === "packet") { service.rebuild(); await page.boot(); }
      const claim = at(page, "Claude 个人");
      assert.deepEqual([claim.percent, claim.aged, claim.meter, claim.time], ["0%", true, "personal/weekly_all", apart ? "12:05" : "12:00"], `${step}: ${claim.text}`);
      const card = at(page, "Fable");
      assert.ok(card.tokens === 0 || card.percent === "0%", `${step}: ${card.text}`);
    }
    page.close();
  });
}
test("control: a session that still runs counts, also when both readings are old and the week is not used up", async () => {
  rewind();
  const service = new Service();
  service.observe("personal/five_hour", "use", 260);
  service.observe("personal/weekly_all", "use", 100);
  const page = await opened(service);
  await page.show(true);
  await wait(20 * minute);
  await page.show(false);
  assert.deepEqual([at(page, "Claude 个人").percent, at(page, "Claude 个人").meter], ["74%", "personal/five_hour"], at(page, "Claude 个人").text);
  page.close();
});

test("a Codex week that nobody has used moves with the clock: its Tokens stay through every reading and through the first debit", async () => {
  rewind();
  const service = new Service();
  service.observe("openai/primary", "unused");
  const page = await opened(service), tokens = at(page, "GPT-6.3 Astra").tokens;
  assert.ok(tokens > 0, at(page, "GPT-6.3 Astra").text);
  for (let i = 0; i < 12; i++) {
    await wait(i % 3 ? 20000 : 4 * minute);
    service.observe("openai/primary", "same");
    await page.live();
    assert.equal(at(page, "GPT-6.3 Astra").tokens, tokens, `reading ${i + 2}, still unused: ${at(page, "GPT-6.3 Astra").text}`);
    if (i % 4 === 3) { service.rebuild(); await page.boot(); }
  }
  await wait(20000);
  service.observe("openai/primary", "use", 1);
  await page.live();
  const card = at(page, "GPT-6.3 Astra");
  assert.deepEqual([at(page, "OpenAI 表头").percent, card.tokens, card.basis.percent], ["99%", tokens, "100%"], card.text);
  assert.ok(card.basis.time, "the conversion of the reading before says from when it is: " + card.text);
  await page.hero();
  assert.equal(at(page, "GPT-6.3 Astra").basis.percent, "99%");
  page.close();
});
test("control: the Codex week that begins after a used one does not inherit its Tokens", async () => {
  rewind();
  const service = new Service();
  service.observe("openai/primary", "use", 40);
  const page = await opened(service);
  await wait(service.state("openai/primary").reset - Date.now() - minute);
  service.observe("openai/primary", "use", 3);
  await page.live(); await page.hero();
  const tokens = at(page, "GPT-6.3 Astra").tokens;
  assert.ok(tokens > 0);
  await wait(2 * minute);
  service.observe("openai/primary", "unused");
  await page.live();
  assert.notEqual(at(page, "GPT-6.3 Astra").tokens, tokens, at(page, "GPT-6.3 Astra").text);
  page.close();
});

// kept-overview.spec.mjs asks for the other choice (the total without the supplier that could not be read).
test("a ledger that cannot be read once: the total of the table is that of the numbers in its row", async () => {
  rewind();
  const service = new Service();
  for (const meter of Object.keys(METERS)) service.observe(meter, "use", 20);
  const page = await opened(service), number = text => Number(/^\d+/.exec(text)?.[0]);
  await wait(15000);
  service.ledgerless.add("anthropic");
  service.observe("openai/primary", "use", 3);
  service.rebuild();
  await page.boot();
  for (const row of readUsageTable(page.table("ov-breakdown"))) if (/^\d/.test(row.total) && row.parts.every(part => /^\d/.test(part)))
    assert.equal(number(row.total), row.parts.reduce((sum, part) => sum + number(part), 0), row.text);
  page.close();
});
test("a ledger that cannot be read once: the usage strip keeps the last count of that supplier and its total does not fall", async () => {
  rewind();
  const service = new Service();
  for (const meter of Object.keys(METERS)) service.observe(meter, "use", 20);
  const page = await opened(service), before = new Map(readStrip(page.strip()).map(card => [card.period, card]));
  assert.ok(before.get("today").parts.anthropic > 0);
  await wait(15000);
  service.ledgerless.add("anthropic");
  service.rebuild();
  await page.boot();
  for (const card of readStrip(page.strip())) {
    assert.equal(card.parts.anthropic, before.get(card.period).parts.anthropic, card.text);
    assert.ok(card.total >= before.get(card.period).total, card.text);
  }
  page.close();
});
