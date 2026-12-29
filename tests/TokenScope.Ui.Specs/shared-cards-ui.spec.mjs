import assert from "node:assert/strict";
import { nearDay } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import * as cards from "../../src/TokenScope.App/wwwroot/shared-cards-ui.js";

const { escHtml, renderBalanceRing, renderBalanceOverview, renderHeroModelCard,
  renderUsagePeriodCard, renderUsageBreakdownPanel } = cards;
const source = extension => readFileSync(new URL(
  `../../src/TokenScope.App/wwwroot/shared-cards-ui.${extension}`, import.meta.url), "utf8");

const openai = {
  provider: "openai", modelId: "gpt-6.3-astra", label: "GPT-6.3 Astra",
  primaryLabel: "预计剩余 Token", primaryValue: "约 39.39 亿",
  secondaryLabel: "整轮", secondaryValue: "约 43.29 亿",
};
const pools = [
  { provider: "anthropic", label: "Opus 5.5", seriesClass: "series-claude", badgeText: "机构",
    primarySub: "5 小时会话池", primaryValue: "68%", ringPercent: 68 },
  { provider: "anthropic", label: "Fable 5.2", badgeText: "个人",
    primarySub: "7 天 Fable 池", primaryValue: "49%", ringPercent: 49 },
  { provider: "google", label: "Gemini 4 Neon", seriesClass: "series-gemini", badgeText: "共享池",
    primarySub: "Gemini Pro 共享池", primaryValue: null, ringPercent: 37 },
].map(pool => ({ ...pool, primaryLabel: "原生剩余额度", secondaryLabel: "下次重置", secondaryValue: "12/13 21:11" }));
const rows = [
  { provider: "openai", label: "OpenAI", value: "1.00 亿", exact: "100,000,000", shareText: "70.42%", color: "var(--series-openai)" },
  { provider: "anthropic", label: "Anthropic", value: "4,200 万", exact: "42,000,000", shareText: "29.58%", color: "#e76624" },
  { provider: "google", label: "Google", value: 0, exact: 0, shareText: "0%" },
];
const usage = { primaryValue: "1.42 亿", exactDetail: "142,000,000", deltaNote: "+估 1,240 万 (OpenAI)", rows };
const breakdown = { periodLabel: "近 7 天", totalExact: usage.exactDetail, deltaNote: usage.deltaNote, rows,
  coverageNote: "仅含已核用量，未读区间不计为零" };

test("the frozen module exports only the six presentation functions", () => {
  assert.deepEqual(Object.keys(cards).sort(), ["escHtml", "renderBalanceOverview", "renderBalanceRing",
    "renderHeroModelCard", "renderUsageBreakdownPanel", "renderUsagePeriodCard"]);
});

test("escHtml escapes text and quoted attributes without losing zero", () => {
  assert.equal(escHtml('A & <B> "C" \'D\''), "A &amp; &lt;B&gt; &quot;C&quot; &#39;D&#39;");
  assert.equal(escHtml(0), "0");
  assert.equal(escHtml(null), "");
  assert.equal(escHtml(undefined), "");
});

test("the live dial uses the original geometry, rounded arc and a numeric accessible name", () => {
  const html = renderBalanceRing({ remainingPercent: 91.5 });
  assert.match(html, /class="balance-dial [^"]+" data-state="live"/);
  assert.match(html, /viewBox="0 0 44 44" width="45" height="45"/);
  assert.match(html, /stroke-width="4\.5" stroke-linecap="round"/);
  assert.match(html, /cx="22" cy="22" r="18" pathLength="100" stroke-dasharray="91\.5 100" transform="rotate\(-90 22 22\)"/);
  assert.match(html, /role="img" aria-label="剩余 91\.5%"/);
  assert.doesNotMatch(html, /\blow\b/);
  assert.match(renderBalanceRing({ remainingPercent: 100, size: 44 }), /width="44" height="44"[\s\S]*stroke-dasharray="100 100"/);
});

test("usage share rings label the denominator and never signal a low quota", () => {
  const share = renderBalanceRing({ usageSharePercent: 5 });
  assert.match(share, /占今日四家已核用量 5%/);
  assert.match(share, /stroke-dasharray="5 100"/);
  assert.doesNotMatch(share, /剩余|余量低|\blow\b/);
  assert.match(renderBalanceRing({ usageSharePercent: 0 }), /已核用量 0%/);
  assert.doesNotMatch(renderBalanceRing({ usageSharePercent: null }), /0%|ts-ring-value|剩余/);
});

test("route breakdowns preserve zero and escape both text and accessible values", () => {
  const card = renderHeroModelCard({ ...openai, primaryExact: '1"<>',
    statusItems: [{ label: "O1", value: 0, exact: '0"<' }, { label: "<b>", value: "<i>", exact: "" }] });
  assert.match(card, /aria-label="1&quot;&lt;&gt;"/);
  assert.match(card, /O1 <b aria-label="0&quot;&lt;">0<\/b>/);
  assert.match(card, /&lt;b&gt;.*&lt;i&gt;/);
});

test("low is inclusive and configurable; measured zero stays live without a cap dot", () => {
  assert.match(renderBalanceRing({ remainingPercent: 10 }), /\blow\b/);
  assert.doesNotMatch(renderBalanceRing({ remainingPercent: 10, lowThreshold: 5 }), /\blow\b/);
  const zero = renderBalanceRing({ remainingPercent: 0 });
  assert.match(zero, /data-state="live"/);
  assert.match(zero, /剩余 0%，余量低/);
  assert.doesNotMatch(zero, /ts-ring-value/);
});

test("withdrawn and gap never draw a previous reading or convert absence to zero", () => {
  for (const state of ["withdrawn", "gap"]) {
    const html = renderBalanceRing({ state, remainingPercent: 74 });
    assert.ok(html.includes(`data-state="${state}"`));
    assert.match(html, state === "withdrawn" ? /当前余量已撤/ : /缺少当前读数/);
    assert.doesNotMatch(html, /ts-ring-value|stroke-dasharray|%|\blow\b/);
  }
  for (const remainingPercent of [null, undefined, -1, 101, NaN, Infinity, "0"]) {
    assert.match(renderBalanceRing({ remainingPercent }), /data-state="gap"/);
  }
});

test("the balance overview preserves its meter, reset clock, metadata and inline badge", () => {
  const html = renderBalanceOverview({ remainingPercent: 12, lowThreshold: 12, label: "机构 · 最紧池 12%",
    meta: "5 小时窗口 · 20:55 读数", resetsAtLabel: "12/13 21:11", extraHtml: '<span class="ts-provider-pill">机构</span>' });
  assert.match(html, /balance-overview[\s\S]+balance-meter low[\s\S]+balance-dial [^"]*low/);
  assert.match(html, /<strong>机构 · 最紧池 12%<\/strong><span>5 小时窗口 · 20:55 读数<\/span>/);
  assert.match(html, /class="balance-reset"><span>下次重置<\/span><b>12\/13 21:11<\/b>/);
  assert.match(html, /<span class="ts-provider-pill">机构<\/span>/);
  assert.doesNotMatch(renderBalanceOverview({ state: "gap", label: "缺少观测" }), /balance-reset|0%/);
  assert.match(renderBalanceOverview({ remainingPercent: 0, resetHeading: "重置", resetsAtLabel: "未记录" }),
    /<span>重置<\/span><b>未记录<\/b>/);
});

test("OpenAI keeps two separate model quotes, the native series colors and the full-round line", () => {
  const astra = renderHeroModelCard(openai);
  const sol = renderHeroModelCard({ ...openai, modelId: "gpt-6.2-sol", label: "GPT-6.2 Sol",
    primaryValue: "约 106.91 亿", secondaryValue: "约 117.48 亿" });
  assert.match(astra, /balance-feature ts-hero-card model-8[\s\S]*model-dot[\s\S]*GPT-6\.3 Astra/);
  assert.match(astra, /预计剩余 Token[\s\S]*class="balance-primary">约 39\.39 亿<\/strong>/);
  assert.match(astra, /balance-total"><span>整轮<\/span>\s*<strong class="balance-full">约 43\.29 亿/);
  assert.match(sol, /model-3[\s\S]*约 106\.91 亿[\s\S]*约 117\.48 亿/);
  assert.doesNotMatch(astra + sol, /balance-dial|146\.30|160\.77/);
});

test("Anthropic and Google share the same full-size hero with a named pool, percentage and clock", () => {
  for (const pool of pools) {
    const html = renderHeroModelCard({ ...pool, accentVar: "var(--accent)" });
    assert.match(html, /<article class="balance-feature ts-hero-card/);
    assert.ok(html.includes(`data-provider="${pool.provider}"`));
    assert.ok(html.includes(`class="ts-provider-pill">${pool.badgeText}</span>`));
    assert.ok(html.includes(`class="balance-primary">${pool.ringPercent}%</strong>`));
    assert.ok(html.includes(`class="ts-hero-sub">${pool.primarySub}</span>`));
    assert.match(html, /下次重置<\/span>\s*<strong class="balance-full">12\/13 21:11/);
    assert.match(html, /style="--series:var\(--accent\)"/);
    assert.match(html, /balance-dial/);
    assert.doesNotMatch(html, /Token|整轮|USD|\$|ov-chip|限制池 [AB]|null/);
  }
});

test("a missing native reading retains the reason and never invents a token or percentage", () => {
  const html = renderHeroModelCard({ ...pools[2], ringState: "withdrawn", statusNote: "已到重置时间，等待新读数" });
  assert.match(html, /当前余量已撤/);
  assert.match(html, /已到重置时间，等待新读数/);
  assert.doesNotMatch(html, /%|Token|ts-ring-value/);
});

test("an expired balance is withdrawn from the headline and primary quote, not just the arc", () => {
  const overview = renderBalanceOverview({ remainingPercent: 68, state: "withdrawn", label: "机构 · 最紧池 68%" });
  const expired = renderHeroModelCard({ ...pools[0], ringState: "withdrawn", statusNote: "到期 21:11" });
  assert.match(overview, /<strong>当前余量已撤<\/strong>/);
  assert.match(expired, /class="balance-primary">当前余量已撤<\/strong>/);
  assert.match(expired, /到期 21:11/);
  assert.doesNotMatch(overview + expired, /68%|stroke-dasharray/);
});

test("today and yesterday are static: all three rows and the separate estimate are present", () => {
  for (const [periodKey, label] of [["today", "今日"], ["yesterday", "昨日"]]) {
    const html = renderUsagePeriodCard({ ...usage, periodKey, label });
    assert.match(html, /^<article class="ts-usage-card"/);
    assert.doesNotMatch(html, /<button|aria-expanded|ts-usage-action/);
    assert.match(html, /class="ts-usage-value">1\.42 亿<\/strong>/);
    assert.match(html, /class="sr-only">精确 142,000,000/);
    assert.ok(html.includes(`class="ts-usage-delta">${usage.deltaNote}</small>`));
    assert.equal(html.match(/class="ts-provider-row"/g).length, 3);
    for (const row of rows) {
      assert.ok(html.includes(`${row.label}</th>`));
      assert.ok(html.includes(`<b>${row.value}</b>`));
    }
  }
});

test("long periods provide native focusable disclosure targets without repeating the rows", () => {
  for (const [periodKey, label] of [["7d", "近 7 天"], ["30d", "近 30 天"], ["all", "全部历史"]]) {
    const options = { ...usage, periodKey, label, interactive: true };
    const html = renderUsagePeriodCard(options);
    assert.match(html, /^<button [^>]*type="button" aria-expanded="false"/);
    assert.ok(html.includes(`data-period="${periodKey}"`));
    assert.ok(html.includes(label));
    assert.match(html, /精确 142,000,000[\s\S]*供应商明细/);
    assert.doesNotMatch(html, /<table|ts-provider-row|tabindex="-1"/);
    assert.match(renderUsagePeriodCard({ ...options, active: true, ariaExpanded: true }),
      /class="ts-usage-card ts-usage-trigger active"[^>]+aria-expanded="true"/);
  }
});

test("the breakdown exposes each provider, exact amount, share and coverage without adding the estimate", () => {
  const html = renderUsageBreakdownPanel(breakdown);
  assert.match(html, /<section class="ts-usage-popover" aria-label="近 7 天用量明细"/);
  assert.match(html, /精确合计 <strong>142,000,000<\/strong>/);
  assert.ok(html.includes(breakdown.deltaNote));
  assert.ok(html.includes(breakdown.coverageNote));
  assert.doesNotMatch(html, /154,400,000/);
  const rendered = html.match(/<tr [\s\S]*?<\/tr>/g);
  assert.equal(rendered.length, 3);
  rows.forEach((row, i) => {
    for (const value of [row.label, row.value, row.exact, row.shareText]) assert.ok(rendered[i].includes(value));
  });
  assert.match(rendered[1], /style="--series:#e76624"/);
  assert.match(renderUsageBreakdownPanel({ periodLabel: "昨日", totalExact: 0 }), /<strong>0<\/strong>/);
  assert.match(renderUsageBreakdownPanel({ periodLabel: "昨日", totalExact: null }), /<strong>未核<\/strong>/);
});

test("untrusted fields cannot add markup, event handlers or CSS declarations", () => {
  const attack = '"><img src=x onerror="bad()"> & <script>bad()</script>';
  const color = 'var(--accent);background:url(bad)';
  const unsafeRows = [{ provider: attack, label: attack, value: attack, exact: attack, shareText: attack, color }];
  const samples = [
    renderBalanceOverview({ remainingPercent: 10, label: attack, meta: attack, resetHeading: attack, resetsAtLabel: attack, extraHtml: attack }),
    renderHeroModelCard({ provider: attack, modelId: attack, seriesClass: attack, label: attack, badgeText: attack, primaryLabel: attack,
      primaryValue: attack, primarySub: attack, secondaryLabel: attack, secondaryValue: attack, statusNote: attack, accentVar: color }),
    renderUsagePeriodCard({ periodKey: attack, label: attack, primaryValue: attack, exactDetail: attack, deltaNote: attack, interactive: true }),
    renderUsageBreakdownPanel({ periodLabel: attack, totalExact: attack, deltaNote: attack, rows: unsafeRows, coverageNote: attack }),
  ];
  for (const sample of samples) {
    assert.ok(sample.includes(escHtml(attack)));
    assert.doesNotMatch(sample, /<(?:script|img)|\sonerror="|background:|url\(/i);
  }
  assert.doesNotMatch(renderBalanceRing({ remainingPercent: attack, state: attack, size: attack }), /bad|onerror|NaN/);
  assert.doesNotMatch(renderBalanceOverview({ remainingPercent: 12, extraHtml: '<span class="badge" onmouseover="bad()">来源</span>' }),
    /<span[^>]*\sonmouseover=/);
});

test("DRIFT-H07: zero native tooltip attributes in the source or rendered cards and details", () => {
  const output = [source("js"), renderBalanceRing({ remainingPercent: 8 }),
    renderBalanceOverview({ remainingPercent: 8, resetsAtLabel: "12/13 21:11" }),
    ...[openai, ...pools].map(renderHeroModelCard),
    renderUsagePeriodCard({ ...usage, periodKey: "today", label: "今日" }),
    renderUsagePeriodCard({ ...usage, periodKey: "7d", label: "近 7 天", interactive: true }),
    renderUsageBreakdownPanel(breakdown)].join("\n");
  assert.doesNotMatch(output, /\btitle\s*=/i);
});

test("the shared stylesheet scopes original-scale cards, keyboard cues and narrow layouts to the new components", () => {
  const css = source("css");
  for (const name of ["ts-hero-card", "ts-usage-grid", "ts-usage-card", "ts-usage-popover", "ts-provider-row", "ts-provider-pill"]) {
    assert.ok(css.includes("." + name));
  }
  assert.match(css, /\.balance-spotlight:has\(> \.ts-hero-card\)/);
  assert.match(css, /clamp\(24px,[^,]+, 29px\)/);
  assert.match(css, /clamp\(22px,[^,]+, 28px\)/);
  assert.match(css, /:focus-visible/);
  assert.match(css, /\[aria-expanded="true"\]/);
  assert.match(css, /@container \(width < 420px\)/);
  assert.doesNotMatch(css, /#dashboard-grid|\.ov-chip|\.glance-band/);
});

test("a reset of today or tomorrow is named by its day in the zone of the page, and any other keeps its date", () => {
  const now = Date.parse("2026-12-28T04:30:00Z"); // 23:30 on 12/27 in New York
  const day = (iso, zone) => nearDay(Date.parse(iso), zone, now);
  assert.equal(day("2026-12-28T04:59:00Z", "America/New_York"), "今天");
  assert.equal(day("2026-12-28T04:59:00Z", "UTC"), "今天");
  assert.equal(day("2026-12-28T05:01:00Z", "America/New_York"), "明天");
  assert.equal(day("2026-12-29T04:59:00Z", "America/New_York"), "明天");
  assert.equal(day("2026-12-29T05:01:00Z", "America/New_York"), null);
  assert.equal(day("2026-12-28T04:29:59Z", "UTC"), null, "a reset that has passed keeps its date");
  assert.equal(day("not a time", "UTC"), null);
  // The night the clocks change: the day after 11/01 is 11/02 although it has 25 hours.
  assert.equal(nearDay(Date.parse("2026-11-02T06:00:00Z"), "America/New_York", Date.parse("2026-11-01T04:30:00Z")), "明天");
});
