// The limits that T3 has in its cache, below on the Google page: each pool has the number, the state and the reset that it
// has above, by the names the server gives the pools. The whole page is looked at in whole-page.spec.mjs.
import assert from "node:assert/strict";
import { test } from "node:test";
import { limitsMarkup } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import { createQuotaFigures, pageFigures } from "../../src/TokenScope.App/wwwroot/quota-figures.js";
import { quotaOf } from "./quota-list.mjs";

const minute = 60000, hour = 60 * minute, day = 24 * hour, noon = new Date(2026, 11, 22, 12).getTime();
const iso = at => new Date(at).toISOString();
const groups = ["Gemini Models", "Claude and GPT"], lengths = [300, 10080];
const windows = shift => groups.flatMap((group, g) => lengths.map((minutes, m) => ({ id: group + minutes, group, label: group, kind: "x", windowDurationMins: minutes,
  usedPercent: 10 * g + m + shift, resetsAt: null, state: "observed" })));
const answer = (...instances) => ({ source: "t3-provider-cache", state: "ready", issues: [], generatedAt: iso(noon), instances: instances.map((shift, i) => ({ sourceName: "T3",
  instanceId: "one-" + i, state: "ready", reason: null, stale: false, checkedAt: iso(noon - 9 * minute), windows: windows(shift) })) });
const words = html => html.split(/<div class="t3-window(?: is-previous)?" data-state="\w+">/).slice(1)
  .map(part => part.split("</section>")[0].replace(/<[^>]*>/g, " ").replace(/\s+/g, " ").trim());

function page(t, change = () => ({}), accounts = ["a"]) {
  t.mock.timers.enable({ apis: ["Date"], now: noon });
  const figures = createQuotaFigures({ setTimer: () => 0, clearTimer() {} });
  figures.take(quotaOf(accounts.flatMap((scopeKey, i) => groups.flatMap((groupName, g) => lengths.map((minutes, m) => ({ provider: "google", slot: i + 1, scopeKey,
    pool: { groupName, windowSeconds: minutes * 60 }, observedAt: iso(noon - minute), resetAt: iso(noon + (m ? 3 * day : 2 * hour)), remainingPercent: 80 - 10 * g - m,
    ...change(groupName, minutes) }))))));
  pageFigures.current = figures;
  t.after(() => { pageFigures.current = null; });
  return { figures, now: ms => { t.mock.timers.tick(ms); figures.tick(); } };
}

test("each of the four pools has the reading of the figures, also when T3 is behind and names no reset", t => {
  const h = page(t), draw = () => limitsMarkup(answer(50), Date.now());
  assert.deepEqual(words(draw()), ["5 小时 剩 80% 已用 20% 重置 12/22 14:00 · 读数 11:59", "每周 剩 79% 已用 21% 重置 12/25 12:00 · 读数 11:59",
    "5 小时 剩 70% 已用 30% 重置 12/22 14:00 · 读数 11:59", "每周 剩 69% 已用 31% 重置 12/25 12:00 · 读数 11:59"]);
  assert.doesNotMatch(draw(), /探测|未提供/, "the time of the cache is not the one of these readings");
  h.now(20 * minute);
  assert.equal(words(draw())[2], "5 小时 上次 70% · 11:59 已用 30% 重置 12/22 14:00");
  h.now(2 * hour);
  assert.equal(words(draw())[2], "5 小时 已重置，等新读数 · 上次 70% · 11:59 原定重置 12/22 14:00");
  assert.equal(words(draw())[3], "每周 上次 69% · 11:59 已用 31% 重置 12/25 12:00");
});

test("two sources that disagree and a pool that nobody has begun are said as above", t => {
  page(t, (group, minutes) => group === "Claude and GPT" ? minutes === 300 ? { state: "conflict", last: { left: 55, readAt: iso(noon - hour), resetsAt: iso(noon + hour) } }
    : { remainingPercent: 100, resetAt: null } : {});
  const list = words(limitsMarkup(answer(50), noon));
  assert.equal(list[2], "5 小时 来源不一致 · 上次 55% · 11:00 重置 12/22 13:00");
  assert.equal(list[3], "每周 剩 100% 已用 0% 未开始计时 · 读数 11:59");
});

test("a pool without a figure keeps the answer of T3, and so do all when it is open whose they are", t => {
  const h = page(t), own = html => words(html).map(text => text.match(/剩 ([\d.]+)%/)[1]);
  h.figures.take(h.figures.all().filter(figure => figure.id !== "google.other.7d.claude-and-gpt"), "another/1");
  assert.deepEqual(own(limitsMarkup(answer(50), noon)), ["80", "79", "70", "39.00"]);
  assert.deepEqual(own(limitsMarkup(answer(50, 60), noon)).slice(0, 2), ["50.00", "49.00"], "two instances of T3");
});

test("with two accounts of Google the answer of T3 stands", t => {
  page(t, undefined, ["a", "b"]);
  assert.match(limitsMarkup(answer(50), noon), /剩 50\.00%.*探测|探测.*剩 50\.00%/s);
});
