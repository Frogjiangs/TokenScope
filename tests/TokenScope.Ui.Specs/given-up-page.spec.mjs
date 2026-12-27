// The page that the browser kept of the last look cannot be drawn: another version of this page left it, or it is
// damaged. The overview then starts without it and is right as soon as the service has answered. The real store, loader
// and cards run against the stand-in service of ../review-r39/sim.mjs, whose open() attaches a view as providers.js does.
import assert from "node:assert/strict";
import { test } from "node:test";
import { METERS, Page, Service, minute, readOverview, readStrip, rewind, wait } from "../review-r39/sim.mjs";

const cache = "tokenscope-glance-v1", owner = "tokenscope-last-reply-v1:codex-account";
const text = page => [...readOverview(page.overview()), ...readStrip(page.strip())].map(c => c.place + " => " + c.text).join("\n");
async function kept() {
  rewind();
  const service = new Service(), memory = new Map();
  for (const meter of Object.keys(METERS)) service.observe(meter, "use", 20);
  service.rebuild();
  const page = new Page(service, memory);
  await page.open();
  for (const step of ["boot", "live", "hero", "scheme", "observations", "boot"]) await page[step]();
  page.close();
  await wait(2 * minute);
  return { service, memory };
}
async function answered(service, memory) {
  const page = new Page(service, memory);
  await page.open();
  const first = text(page);
  await page.boot();
  await page.live();
  for (let i = 0; i < 5 && await page.hero() !== "none"; i++);
  await page.boot();
  const last = text(page), givenUp = Boolean(page.givenUp);
  page.close();
  return { first, last, givenUp };
}
// Changes the first stored row that has this field.
function damage(memory, field, value) {
  const saved = JSON.parse(memory.get(cache));
  const row = saved.packets.flatMap(packet => packet.rows).find(row => Object.hasOwn(row.value ?? {}, field));
  assert.ok(row, "no stored row has " + field);
  row.value[field] = value;
  memory.set(cache, JSON.stringify(saved));
}

for (const [field, value] of [["parts", -1], ["points", 7], ["pool", "text"]]) {
  test(`a stored row whose ${field} has become ${JSON.stringify(value)}: the overview is drawn, and right after the first answers`, async () => {
    const right = await answered((await kept()).service, new Map());
    const { service, memory } = await kept();
    damage(memory, field, value);
    const page = await answered(service, memory);
    assert.equal(page.last, right.last);
    // What was given up is not shown again beside the new numbers or in their place. The last percentages are kept apart from
    // it: they are those of a page that was not damaged, each as the last one and by its time, and nothing else is there.
    if (!page.givenUp) return;
    const lines = (text, part) => text.split("\n").filter(line => line.startsWith(part)), last = /上次 \d+% · \d\d:\d\d/g;
    const whole = await answered(...Object.values(await kept()));
    assert.deepEqual(lines(page.first, "用量条"), lines(right.first, "用量条"), "no count of the page that was given up");
    const shown = lines(page.first, "总览"), phrases = list => Object.fromEntries(list.map(line => [line.split(" => ")[0], line.match(last)]));
    // The cards of a page that was not damaged have Tokens in some of these places. Where it has a percentage, it is the same.
    const own = phrases(shown), others = Object.entries(phrases(lines(whole.first, "总览"))).filter(([, found]) => found);
    assert.ok(others.length > 3, whole.first);
    for (const [place, found] of others) assert.deepEqual(own[place], found, place);
    for (const line of shown) assert.ok(line.match(last) && !/\d+%/.test(line.replace(last, "")), line);
  });
}

test("the stored name of the Codex account is not a text: /live is drawn", async () => {
  const right = await answered((await kept()).service, new Map());
  const { service, memory } = await kept();
  memory.set(owner, memory.get(owner).replace(/"[^"]*\|pro"/, "7"));
  assert.doesNotMatch(memory.get(owner), /pro/);
  assert.equal((await answered(service, memory)).last, right.last);
});
