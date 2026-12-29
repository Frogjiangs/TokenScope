import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { drawnFrom } from "./quota-list.mjs";

const root = new URL("../../src/TokenScope.App/wwwroot/", import.meta.url);
const load = path => import(new URL(path, root));
const [{ renderHeroModels }, { createAnthropicVariantView }, cards, t3] = await Promise.all([
  load("variants/v4/overview-panels.js"), load("variants/v3/provider-views.js"),
  load("shared-cards-ui.js"), load("t3-dashboard.js"),
]);

const OLD = "claude-opus-5-5", NEW = "claude-opus-5-6";
const now = Date.now(), iso = ms => new Date(now + ms).toISOString();
const observedAt = iso(-60000), resetsAt = iso(3600000);
const format = { modelSeries: t3.modelSeries, formatTokens: String, number: String, windowLabel: String };
// 用一眼能认出来的数：5.5 = 1111111 / 3333333，5.6 = 2222222 / 4444444
const quote = (modelId, percent) => ({ modelId, label: modelId === OLD ? "Opus 5.5" : "Opus 5.6",
  remainingPercent: percent, resetsAt, weightRatio: 1,
  ...(modelId === OLD ? { leftTokens: 1111111, roundTokens: 3333333 } : { leftTokens: 2222222, roundTokens: 4444444 }) });
const account = (slot, percent, ids) => ({ slot, windowScope: slot === "school" ? "five_hour" : "weekly_all",
  windowLabel: slot === "school" ? "5 小时" : "7 天周窗", remainingPercent: percent, observedAt, resetsAt,
  apiRefLeftUsd: null, apiRefRoundUsd: null, models: ids.map(id => quote(id, percent)) });
const article = (html, id) => html.split(`data-model-id="${id}"`)[1]?.split("</article>")[0];

// ---- 实际入口 1：默认总览首屏（hero 槽位 = v4）
function hero(personal, school) {
  const slot = {}, heroEstimates = { asOf: iso(0), openai: { models: [] }, google: { windows: [] },
    anthropic: { accounts: [account("personal", 37, personal), account("school", 41, school)] } };
  renderHeroModels(slot, { tz: "UTC", cards, format, panel: { usage: [] }, liveQuota: null, heroEstimates, ...drawnFrom(null, heroEstimates) });
  return slot.innerHTML;
}

test("总览：5.5、5.6 并存且旧型号排在前面时，5.6 卡只用 5.6 自己的数", () => {
  const card = article(hero([OLD, NEW], [OLD, NEW]), NEW);
  assert.ok(card, "首屏没有 5.6 卡");
  assert.match(card, /<span>Opus 5\.6<\/span>/);
  assert.match(card, /2222222/);
  assert.doesNotMatch(card, /1111111|3333333/);
});

test("总览：只有旧 5.5 估算时，5.6 卡退回官方百分比，不借 5.5 的 Token", () => {
  const card = article(hero([OLD], [OLD]), NEW);
  assert.ok(card, "首屏没有 5.6 卡");
  assert.doesNotMatch(card, /1111111|3333333/);
  assert.match(card, /balance-primary[^>]*>37(\.0)?%/, "个人官方百分比必须可见");
  assert.match(card, /v4-peer-acct[\s\S]*41(\.0)?%/, "机构官方百分比必须可见");
});

test("总览：两个账户进度不同（个人只有 5.5，机构已有 5.6）时不串号", () => {
  const html = hero([OLD], [NEW]), card = article(html, NEW);
  assert.ok(card, "首屏没有 5.6 卡");
  assert.match(card, /机构[\s\S]*2222222/);
  assert.doesNotMatch(card, /1111111|个人[^<]*2222222/);
  assert.match(html, /个人 37(\.0)?%/);
});

test("总览：等待换算时的占位样式跟着新型号走，布局不跳", () => {
  const css = readFileSync(new URL("variants/v4/variant.css", root), "utf8");
  const id = hero([], []).match(/data-model-id="(claude-opus-[^"]+)"/)[1];
  assert.equal(id, NEW);
  assert.ok(css.includes(`[data-model-id="${id}"]`), "variant.css 的占位规则仍只认旧型号");
});

// ---- 实际入口 2：Anthropic 详情页（anthropic 槽位 = v3）
function detail(ids) {
  const slots = Object.fromEntries(["#an-r1a", "#an-r1b"].map(id => {
    const parts = { ".card-head": {}, ".glance-body": {} };
    return [id, { parts, querySelector: s => parts[s] ?? null, removeAttribute() {} }];
  }));
  const extra = {};
  const el = { querySelector: s => slots[s] ?? (s.startsWith(".v3-ledger") ? extra : null),
    setAttribute() {}, removeAttribute() {}, addEventListener() {}, removeEventListener() {} };
  const pool = { poolKey: "w", scope: "weekly_all", state: "active", source: "claude_config_cache",
    observedAt, resetAt: resetsAt, usedPercent: 63, remainingPercent: 37, reasons: [] };
  const bottleneck = family => ({ family, applicablePoolKeys: ["w"], limitingPoolKeys: ["w"], remainingPercent: 37, gap: null });
  const view = createAnthropicVariantView(el, { tz: "UTC", cards, format,
    accountLabels: { school: "机构", personal: "个人" }, store: { outcome: () => null, header: () => null },
    ...drawnFrom(null, { openai: { models: [] }, google: { windows: [] }, anthropic: { accounts: [account("personal", 37, ids)] } }),
    schemeB: { header: { asOf: observedAt, refreshState: "ready" }, accounts: [{ slot: "personal", scopeKey: "p", state: "ready",
      reasons: [], pools: [pool], bottlenecks: ["opus", "fable"].map(bottleneck), exact48h: 5, models48h: [] }] } });
  view.render("mount");
  const html = slots["#an-r1b"].parts[".glance-body"].innerHTML;
  return html.split('data-v3-card="anthropic:personal:opus"')[1].split("</article>")[0];
}

test("详情：opus 族卡片标 5.6，并存时取 5.6 的数", () => {
  const card = detail([OLD, NEW]);
  assert.match(card, /Opus 5\.6/);
  assert.match(card, /2222222/);
  assert.doesNotMatch(card, /1111111|Opus 5\.5/);
});

test("详情：只有 5.5 估算时，5.6 卡显示原生百分比，不显示 Token", () => {
  const card = detail([OLD]);
  assert.match(card, /Opus 5\.6/);
  assert.match(card, /37(\.0)?%/);
  assert.doesNotMatch(card, /1111111|3333333|预计剩余 Token/);
});

// ---- T3 / 旧 Claude 页 / 图表共用的型号配色
test("T3 与图表：5.6 有自己的颜色，5.5 历史颜色不变", () => {
  assert.equal(t3.modelSeries(OLD), "model-2");
  assert.equal(t3.modelSeries(NEW), t3.modelSeries("Claude Opus 5.6"));
  assert.notEqual(t3.modelSeries(NEW), "model-other");
  assert.notEqual(t3.modelSeries(NEW), t3.modelSeries(OLD));
  const css = readFileSync(new URL("styles.css", root), "utf8");
  assert.ok(css.includes(`.${t3.modelSeries(NEW)} {`), "新序号没有对应的 CSS 颜色");
});
