// r48 PR-3 — pure Node specs for the multi-harness i18n dictionary, By Harness
// projections, collapsible breakdown panel, OTLP drawer and theme tokens.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import {
  HARNESS_I18N,
  HARNESS_I18N_KEYS,
  HARNESS_LOCALES,
  formatHarnessDedupRole,
  formatHarnessEnv,
  formatHarnessTier,
  resolveHarnessLocale,
  tHarness,
} from "../../src/TokenScope.App/wwwroot/i18n-harnesses.js";
import {
  HARNESS_COLOR_VARS,
  escapeHtml,
  formatCompactHarnessStrip,
  formatHarnessReason,
  harnessColorVar,
  projectHarnessPanelRows,
  projectHarnessShareBars,
  renderHarnessBreakdownPanelHtml,
  renderOtlpSetupDrawerHtml,
  shouldShowHarnessDimensionToggle,
} from "../../src/TokenScope.App/wwwroot/harnesses-panel.js";

const panelCss = readFileSync(
  new URL("../../src/TokenScope.App/wwwroot/harnesses-panel.css", import.meta.url),
  "utf8",
);
const themeCss = readFileSync(
  new URL("../../src/TokenScope.App/wwwroot/styles.css", import.meta.url),
  "utf8",
);

const bd = (totalTokens, extra = {}) => ({ totalTokens, ...extra });
const parts = (freshInputTokens, cachedInputTokens, outputTokens) => ({
  freshInputTokens, cachedInputTokens, cacheWrite5mTokens: 0, cacheWrite1hTokens: 0, outputTokens,
});

// REPORT.md §5.3 verbatim. The table contains 21 rows even though the brief
// calls it "20 keys"; every row is asserted key-by-key in both locales.
const EXPECTED_I18N = {
  "harness.dim.provider": ["按供应商", "By Provider"],
  "harness.dim.harness": ["按工具", "By Harness"],
  "harness.section.title": ["本机工具拆解", "Detected Harnesses"],
  "harness.conservation.note": [
    "与全局精确总量严格一致；套壳调用已归至外层工具，绝不双计",
    "Matches verified global total; nested runs are attributed to the outer harness without double-counting",
  ],
  "harness.tier.10": ["T1 原生账本", "T1 Native Ledger"],
  "harness.tier.20": ["T2 OTLP 遥测", "T2 Verified OTLP"],
  "harness.tier.30": ["T3 外壳投影", "T3 Harness Turn"],
  "harness.tier.40": ["T4 估算回退", "T4 Fallback Est."],
  "harness.dedup.active": ["主计源", "Primary"],
  "harness.dedup.corroborating": ["与原生核对（不叠加）", "Corroborating Native"],
  "harness.dedup.attributed_via_t1": ["原生计账 · 外壳归因", "Native Metered · Outer Attributed"],
  "harness.env.windows": ["Windows", "Windows"],
  "harness.env.wsl": ["WSL · {distro}", "WSL · {distro}"],
  "harness.env.otlp": ["OTLP · 4319", "OTLP · 4319"],
  "harness.action.add_otlp": ["接入更多工具 (OTLP)", "Connect More Harnesses (OTLP)"],
  "harness.action.rescan": ["重新发现本机工具", "Rescan Local Harnesses"],
  "harness.other_bucket": ["其他 {count} 个工具", "{count} other harnesses"],
  "harness.reason.protobuf_json": [
    "请设置 OTEL_EXPORTER_OTLP_PROTOCOL=http/json",
    "Set OTEL_EXPORTER_OTLP_PROTOCOL=http/json",
  ],
  "harness.reason.wsl_stopped": [
    "WSL 发行版未运行（未自动唤醒）",
    "WSL distro stopped (not auto-started)",
  ],
  "harness.reason.schema_unsupported": [
    "该工具本地数据库结构已变更，暂不猜测用量",
    "Local database schema changed; usage not guessed",
  ],
  "harness.compact.active_strip": ["今日工具：{summary}", "Today by harness: {summary}"],
};

const SEVEN = [
  { harnessId: "gemini_cli", displayName: "Gemini CLI", exact: 10000, week: 40000, colorVar: "--harness-gemini" },
  { harnessId: "t3_code", displayName: "T3 Code", exact: 500000, week: 800000, colorVar: "--harness-t3" },
  { harnessId: "cline", displayName: "Cline", exact: 20000, week: 90000, colorVar: "--harness-cline" },
  { harnessId: "cursor", displayName: "Cursor", exact: 200000, week: 300000, colorVar: "--harness-cursor" },
  { harnessId: "opencode", displayName: "OpenCode", exact: 40000, week: 120000, colorVar: "--harness-opencode" },
  { harnessId: "codex_cli", displayName: "Codex CLI", exact: 150000, week: 200000, colorVar: "--harness-codex" },
  { harnessId: "claude_code", displayName: "Claude Code", exact: 80000, week: 150000, colorVar: "--harness-claude" },
];
const SEVEN_TOTAL = 1000000;

function sevenOverview(overrides = {}) {
  return {
    range: "today",
    globalExactTokens: bd(SEVEN_TOTAL),
    isExactConserved: true,
    byHarness: SEVEN.map(row => ({
      harnessId: row.harnessId,
      displayName: row.displayName,
      exactTokens: parts(row.exact, 0, 0),
      last7dExactTokens: parts(row.week, 0, 0),
      eventCount: 4,
    })),
    ...overrides,
  };
}

// ---------------------------------------------------------------------------
// i18n
// ---------------------------------------------------------------------------

test("§5.3 dictionary contains every bilingual row verbatim in both locales", () => {
  assert.deepEqual([...HARNESS_LOCALES], ["zh-CN", "en-US"]);
  const expectedKeys = Object.keys(EXPECTED_I18N);
  assert.equal(expectedKeys.length, 21);
  assert.deepEqual([...HARNESS_I18N_KEYS], expectedKeys);
  assert.deepEqual(Object.keys(HARNESS_I18N["zh-CN"]).sort(), [...expectedKeys].sort());
  assert.deepEqual(Object.keys(HARNESS_I18N["en-US"]).sort(), [...expectedKeys].sort());
  assert.ok(Object.isFrozen(HARNESS_I18N));
  assert.ok(Object.isFrozen(HARNESS_I18N["zh-CN"]));
  assert.ok(Object.isFrozen(HARNESS_I18N["en-US"]));
  for (const [key, [zh, en]] of Object.entries(EXPECTED_I18N)) {
    assert.equal(HARNESS_I18N["zh-CN"][key], zh, `zh-CN ${key}`);
    assert.equal(HARNESS_I18N["en-US"][key], en, `en-US ${key}`);
  }
});

test("resolveHarnessLocale normalizes locale tags and defaults to zh-CN", () => {
  for (const value of [undefined, null, "", "zh", "zh-CN", "zh_CN", "zh-Hans", "zh-TW", "fr-FR", 42, {}]) {
    assert.equal(resolveHarnessLocale(value), "zh-CN", `default for ${String(value)}`);
  }
  for (const value of ["en", "en-US", "en_GB", "EN-us", "en-AU"]) {
    assert.equal(resolveHarnessLocale(value), "en-US", `English for ${value}`);
  }
  assert.equal(resolveHarnessLocale({ uiLanguage: "en-US" }), "en-US");
  assert.equal(resolveHarnessLocale({ locale: "en_GB" }), "en-US");
  assert.equal(resolveHarnessLocale({ language: "zh-CN" }), "zh-CN");
  assert.equal(resolveHarnessLocale(["en-US", "zh-CN"]), "en-US");
  assert.equal(resolveHarnessLocale({ languages: ["en-GB", "zh-CN"] }), "en-US");
});

test("tHarness interpolates placeholders, keeps missing ones visible and falls back safely", () => {
  for (const locale of ["zh-CN", "en-US"]) {
    for (const key of Object.keys(EXPECTED_I18N)) {
      const rendered = tHarness(key, { distro: "Ubuntu-24.04", count: 2, summary: "T3 Code 62%" }, locale);
      assert.ok(rendered.length > 0, `${locale} ${key}`);
      assert.doesNotMatch(rendered, /\{[a-z]+\}/, `${locale} ${key}`);
    }
  }
  assert.equal(tHarness("harness.env.wsl", { distro: "Ubuntu-24.04" }), "WSL · Ubuntu-24.04");
  assert.equal(tHarness("harness.other_bucket", { count: 2 }), "其他 2 个工具");
  assert.equal(tHarness("harness.other_bucket", { count: 2 }, "en-US"), "2 other harnesses");
  assert.equal(tHarness("harness.other_bucket", { count: 0 }, "en-US"), "0 other harnesses");
  assert.equal(tHarness("harness.other_bucket", { count: 2 }, "en_GB"), "2 other harnesses");
  assert.equal(tHarness("harness.other_bucket", { count: 7 }), "其他 7 个工具");
  assert.equal(tHarness("harness.compact.active_strip", { summary: "T3 Code 62%" }), "今日工具：T3 Code 62%");
  assert.equal(tHarness("harness.compact.active_strip", { summary: "T3 Code 62%" }, "en-US"), "Today by harness: T3 Code 62%");
  assert.equal(tHarness("harness.env.wsl", "en-US"), "WSL · {distro}");
  assert.equal(tHarness("harness.other_bucket", {}, "en-US"), "{count} other harnesses");
  assert.equal(tHarness("harness.other_bucket", Object.create({ count: 9 })), "其他 {count} 个工具");
  assert.equal(tHarness("harness.env.wsl", { distro: 0 }), "WSL · 0");
  assert.equal(tHarness("harness.missing.key", {}, "en-US"), "harness.missing.key");
  assert.equal(tHarness("harness.action.add_otlp", null, "zh-CN"), "接入更多工具 (OTLP)");
});

test("formatHarnessEnv renders Windows, WSL distros, OTLP and neutral environments", () => {
  assert.equal(formatHarnessEnv(), "Windows");
  assert.equal(formatHarnessEnv("windows"), "Windows");
  assert.equal(formatHarnessEnv("win32"), "Windows");
  assert.equal(formatHarnessEnv("wsl", "Ubuntu-24.04"), "WSL · Ubuntu-24.04");
  assert.equal(formatHarnessEnv("WSL", "Ubuntu-24.04", "en-US"), "WSL · Ubuntu-24.04");
  assert.equal(formatHarnessEnv("wsl:Debian"), "WSL · Debian");
  assert.equal(formatHarnessEnv("wsl", ""), "WSL · —");
  assert.equal(formatHarnessEnv("otlp_loopback"), "OTLP · 4319");
  assert.equal(formatHarnessEnv("otlp:my_agent"), "OTLP · 4319");
  assert.equal(formatHarnessEnv({ platformEnv: "wsl", wslDistro: "Arch" }), "WSL · Arch");
  assert.equal(formatHarnessEnv({ platformEnv: "windows" }, "en-US"), "Windows");
  assert.equal(formatHarnessEnv("container"), "容器");
  assert.equal(formatHarnessEnv("container", undefined, "en-US"), "Container");
  assert.equal(formatHarnessEnv("remote"), "远程");
  assert.equal(formatHarnessEnv("custom-env"), "custom-env");
});

test("formatHarnessTier and formatHarnessDedupRole accept numbers, enum names and aliases", () => {
  const tiers = [
    [10, "T1 原生账本", "T1 Native Ledger"],
    [20, "T2 OTLP 遥测", "T2 Verified OTLP"],
    [30, "T3 外壳投影", "T3 Harness Turn"],
    [40, "T4 估算回退", "T4 Fallback Est."],
  ];
  for (const [value, zh, en] of tiers) {
    for (const form of [value, String(value), `harness.tier.${value}`]) {
      assert.equal(formatHarnessTier(form), zh, `zh ${String(form)}`);
      assert.equal(formatHarnessTier(form, "en-US"), en, `en ${String(form)}`);
    }
  }
  assert.equal(formatHarnessTier("NativeResponseLedger"), "T1 原生账本");
  assert.equal(formatHarnessTier("verified_otlp_genai", "en-US"), "T2 Verified OTLP");
  assert.equal(formatHarnessTier("WrapperHarnessTurn"), "T3 外壳投影");
  assert.equal(formatHarnessTier("fallback_estimate", "en-US"), "T4 Fallback Est.");
  assert.equal(formatHarnessTier({ sourceTier: 20 }), "T2 OTLP 遥测");
  for (const unknown of [null, undefined, "", "T9", 99, "no-tier"]) {
    assert.equal(formatHarnessTier(unknown), "—");
  }

  const roles = [
    ["primary", "主计源", "Primary"],
    ["corroborating_native", "与原生核对（不叠加）", "Corroborating Native"],
    ["corroboration_only", "与原生核对（不叠加）", "Corroborating Native"],
    ["attributed_via_t1", "原生计账 · 外壳归因", "Native Metered · Outer Attributed"],
    ["outer_attributed", "原生计账 · 外壳归因", "Native Metered · Outer Attributed"],
    ["estimated_fallback", "T4 估算回退", "T4 Fallback Est."],
  ];
  for (const [role, zh, en] of roles) {
    assert.equal(formatHarnessDedupRole(role), zh, `role ${role}`);
    assert.equal(formatHarnessDedupRole(role, "en-US"), en, `role en ${role}`);
  }
  assert.equal(formatHarnessDedupRole({ dedupRole: "primary" }), "主计源");
  assert.equal(formatHarnessDedupRole("something_else"), "—");
});

// ---------------------------------------------------------------------------
// Toggle visibility and compact strip (zero noise for single-harness users)
// ---------------------------------------------------------------------------

test("single-harness users get zero toggle noise and no compact strip", () => {
  for (const summary of [
    null, undefined, {}, [], { harnesses: [] }, { activeHarnessCount: 1 }, { count: 1 },
    { harnesses: [{ harnessId: "t3_code", installState: "active", exactTokens: bd(500) }] },
    { byHarness: [{ harnessId: "t3_code", exactTokens: bd(10) }] },
    { harnesses: [
      { harnessId: "codex_cli", instanceSlot: "windows", installState: "active", exactTokens: bd(100) },
      { harnessId: "codex_cli", instanceSlot: "wsl:Ubuntu-24.04", installState: "active", exactTokens: bd(50) },
    ] },
    { harnesses: [
      { harnessId: "t3_code", installState: "active", exactTokens: bd(100) },
      { harnessId: "cursor", installState: 0, exactTokens: bd(999) },
    ] },
    { harnesses: [
      { harnessId: "t3_code", installState: "active", todayExactTokens: bd(100) },
      { harnessId: "cursor", installState: "installed_idle" },
    ] },
    { harnesses: [
      { harnessId: "cursor", installState: "disabled", exactTokens: bd(500) },
      { harnessId: "cline", installState: "active", exactTokens: bd(100) },
    ] },
  ]) {
    assert.equal(shouldShowHarnessDimensionToggle(summary), false, JSON.stringify(summary));
  }

  assert.equal(formatCompactHarnessStrip(null), null);
  assert.equal(formatCompactHarnessStrip({ byHarness: [] }), null);
  assert.equal(formatCompactHarnessStrip({
    byHarness: [{ harnessId: "t3_code", exactTokens: bd(500) }],
  }), null);
  assert.equal(formatCompactHarnessStrip({
    byHarness: [
      { harnessId: "t3_code", todayExactTokens: bd(500) },
      { harnessId: "cursor", todayExactTokens: bd(0) },
    ],
  }), null);
  assert.equal(formatCompactHarnessStrip({
    range: "today",
    byHarness: [
      { harnessId: "t3_code", exactTokens: bd(500) },
      { harnessId: "aider", exactTokens: bd(0), estimatedTokens: bd(1545) },
    ],
  }), null);
  assert.equal(formatCompactHarnessStrip({
    range: "last7d",
    byHarness: [
      { harnessId: "t3_code", exactTokens: bd(500) },
      { harnessId: "cursor", exactTokens: bd(200) },
    ],
  }), null);
  assert.equal(formatCompactHarnessStrip({
    today: { byHarness: [
      { harnessId: "codex_cli", platformEnv: "windows", exactTokens: bd(500) },
      { harnessId: "codex_cli", platformEnv: "wsl", exactTokens: bd(200) },
    ] },
  }), null);
});

test("two or more active harnesses with usage enable the toggle", () => {
  assert.equal(shouldShowHarnessDimensionToggle({ activeHarnessCount: 2 }), true);
  assert.equal(shouldShowHarnessDimensionToggle({ count: 7 }), true);
  assert.equal(shouldShowHarnessDimensionToggle({ harnessSummary: { activeHarnessCount: 2 } }), true);
  assert.equal(shouldShowHarnessDimensionToggle({
    harnesses: [
      { harnessId: "t3_code", installState: "active", exactTokens: bd(500) },
      { harnessId: "cursor", installState: 2, totalTokens: bd(200) },
    ],
  }), true);
  assert.equal(shouldShowHarnessDimensionToggle({
    byHarness: [
      { harnessId: "t3_code", exactTokens: bd(500) },
      { harnessId: "aider", exactTokens: bd(0), estimatedTokens: bd(1545) },
    ],
  }), true);
  assert.equal(shouldShowHarnessDimensionToggle({
    byHarness: { t3_code: 100, cursor: 50 },
  }), true);
  assert.equal(shouldShowHarnessDimensionToggle({
    byHarness: { t3_code: 100 },
  }), false);
  assert.equal(shouldShowHarnessDimensionToggle({
    harnesses: [
      { harnessId: "t3_code", installState: "active", hasUsage: true },
      { harnessId: "cursor", installState: "installed_idle", hasUsage: true },
      { harnessId: "cline", installState: "active", hasUsage: false },
    ],
  }), true);
  assert.equal(shouldShowHarnessDimensionToggle({
    harnesses: [
      { harnessId: "t3_code", installState: "active", exactTokens: bd(100) },
      { harnessId: "cursor", installState: 0, exactTokens: bd(50) },
      { harnessId: "cline", installState: "disabled", exactTokens: bd(50) },
    ],
  }), false);
});

// ---------------------------------------------------------------------------
// Share bars and strict conservation
// ---------------------------------------------------------------------------

test("seven harnesses keep five named bars, fold the rest and conserve exactly", () => {
  const overview = sevenOverview();
  const before = JSON.stringify(overview);
  const result = projectHarnessShareBars(overview, { locale: "zh-CN" });

  assert.equal(JSON.stringify(overview), before, "input must not be mutated");
  assert.deepEqual(result.bars.map(bar => bar.harnessId), [
    "t3_code", "cursor", "codex_cli", "claude_code", "opencode", "__other__",
  ]);
  assert.deepEqual(result.namedBars.map(bar => bar.exactTokens), ["500000", "200000", "150000", "80000", "40000"]);
  assert.deepEqual(result.namedBars.map(bar => bar.colorVar), [
    "--harness-t3", "--harness-cursor", "--harness-codex", "--harness-claude", "--harness-opencode",
  ]);
  assert.ok(result.namedBars.every(bar => bar.isOther === false && bar.cssColor === `var(${bar.colorVar})`));
  assert.equal(result.namedBars[0].percent, 50);
  assert.equal(result.namedBars[0].share, 0.5);
  assert.equal(result.namedBars[0].shareText, "50.0%");

  assert.equal(result.namedCount, 5);
  assert.equal(result.hiddenCount, 2);
  assert.equal(result.otherBucket.harnessId, "__other__");
  assert.equal(result.otherBucket.label, "其他 2 个工具");
  assert.equal(result.otherBucket.count, 2);
  assert.equal(result.otherBucket.exactTokens, "30000");
  assert.equal(result.otherBucket.percent, 3);
  assert.equal(result.otherBucket.share, 0.03);
  assert.equal(result.otherBucket.shareText, "3.0%");
  assert.equal(result.otherBucket.colorVar, "--muted");
  assert.equal(result.otherBucket.isOther, true);
  assert.deepEqual(result.otherBucket.members.map(member => member.harnessId), ["cline", "gemini_cli"]);
  assert.equal(result.bars.at(-1), result.otherBucket);

  assert.equal(result.globalExact, "1000000");
  assert.equal(result.sumExact, "1000000");
  assert.equal(result.totalExact, "1000000");
  assert.equal(result.namedExact, "970000");
  assert.equal(result.otherExact, "30000");
  assert.equal(result.isExactConserved, true);
  assert.equal(result.conservationState, "verified");
  assert.equal(result.bars.reduce((sum, bar) => sum + BigInt(bar.exactTokens), 0n), BigInt(result.globalExact));

  const english = projectHarnessShareBars(sevenOverview(), { locale: "en-US" });
  assert.equal(english.otherBucket.label, "2 other harnesses");
  assert.equal(english.namedBars[0].name, "T3 Code");

  const three = projectHarnessShareBars(sevenOverview(), { maxNamed: 3 });
  assert.equal(three.namedCount, 3);
  assert.equal(three.hiddenCount, 4);
  assert.equal(three.otherBucket.label, "其他 4 个工具");
  assert.equal(three.otherBucket.exactTokens, "150000");
  assert.equal(three.bars.length, 4);
  assert.equal(three.isExactConserved, true);

  const all = projectHarnessShareBars(sevenOverview(), { maxNamed: 10 });
  assert.equal(all.namedCount, 7);
  assert.equal(all.hiddenCount, 0);
  assert.equal(all.otherBucket, null);
  assert.equal(all.bars.length, 7);
});

test("share bar ordering, tie-breaks, zero rows and all nine colour tokens", () => {
  const overview = {
    globalExactTokens: 300,
    byHarness: [
      { harnessId: "gemini_cli", exactTokens: bd(100) },
      { harnessId: "codex_cli", exactTokens: bd(100) },
      { harnessId: "t3_code", exactTokens: bd(100) },
      { harnessId: "aider", exactTokens: bd(0), estimatedTokens: bd(1545) },
    ],
  };
  const result = projectHarnessShareBars(overview);
  // Equal exact counts break ties by harnessId (code-point order).
  assert.deepEqual(result.bars.map(bar => bar.harnessId), ["codex_cli", "gemini_cli", "t3_code"]);
  assert.equal(result.isExactConserved, true);
  assert.equal(result.sumExact, "300");

  const colors = {
    t3_code: "--harness-t3",
    codex_cli: "--harness-codex",
    claude_code: "--harness-claude",
    opencode: "--harness-opencode",
    cursor: "--harness-cursor",
    cline: "--harness-cline",
    gemini_cli: "--harness-gemini",
    aider: "--harness-aider",
    "otlp:my_agent": "--harness-otlp",
  };
  for (const [id, colorVar] of Object.entries(colors)) {
    assert.equal(harnessColorVar(id), colorVar, id);
    assert.equal(Object.values(HARNESS_COLOR_VARS).includes(colorVar), true);
  }
  assert.equal(new Set(Object.values(HARNESS_COLOR_VARS)).size, 9);
  assert.equal(harnessColorVar("roo_code"), "--harness-cline");
  assert.equal(harnessColorVar("some_custom_tool"), "--harness-otlp");
});

test("conservation flag is strict about mismatches, missing globals and server vetoes", () => {
  const rows = [
    { harnessId: "t3_code", exactTokens: bd(600) },
    { harnessId: "cursor", exactTokens: bd(400) },
  ];

  const mismatch = projectHarnessShareBars({ globalExactTokens: bd(1001), byHarness: rows });
  assert.equal(mismatch.isExactConserved, false);
  assert.equal(mismatch.conservationState, "mismatch");
  assert.equal(mismatch.globalExact, "1001");
  assert.equal(mismatch.sumExact, "1000");
  assert.equal(mismatch.totalExact, "1001");

  const vetoed = projectHarnessShareBars({ globalExactTokens: bd(1000), isExactConserved: false, byHarness: rows });
  assert.equal(vetoed.isExactConserved, false);
  assert.equal(vetoed.conservationState, "vetoed");

  const missing = projectHarnessShareBars({ byHarness: rows });
  assert.equal(missing.globalExact, null);
  assert.equal(missing.totalExact, "1000");
  assert.equal(missing.isExactConserved, false);
  assert.equal(missing.conservationState, "unavailable");

  const empty = projectHarnessShareBars({ globalExactTokens: 0, byHarness: [] });
  assert.equal(empty.isExactConserved, true);
  assert.equal(empty.conservationState, "verified");
  assert.deepEqual(empty.bars, []);

  const invalid = projectHarnessShareBars({
    globalExactTokens: bd(100),
    byHarness: [
      { harnessId: "t3_code", exactTokens: bd(60) },
      { harnessId: "cursor", exactTokens: -40 },
      { harnessId: "cline", exactTokens: 40.5 },
    ],
  });
  assert.equal(invalid.sumExact, "60");
  assert.equal(invalid.isExactConserved, false);

  // Wrapped overview payloads resolve the same way.
  const wrapped = projectHarnessShareBars({ overview: { globalExactTokens: bd(1000), byHarness: rows } });
  assert.equal(wrapped.isExactConserved, true);
});

// ---------------------------------------------------------------------------
// Breakdown panel
// ---------------------------------------------------------------------------

test("Tier 4 Aider estimates stay out of exact totals, share bars and legend", () => {
  const overview = {
    range: "today",
    globalExactTokens: bd(900000),
    globalEstimatedTokens: bd(1545),
    isExactConserved: true,
    byHarness: [
      { harnessId: "t3_code", displayName: "T3 Code", exactTokens: bd(900000), eventCount: 3 },
      { harnessId: "aider", displayName: "Aider", exactTokens: bd(0), estimatedTokens: bd(1545), eventCount: 2 },
    ],
  };
  const sources = {
    sources: [
      { harnessId: "t3_code", displayName: "T3 Code", sourceTier: 30, installState: 2, platformEnv: "windows", dedupRole: "outer_attributed" },
      { harnessId: "aider", displayName: "Aider", sourceTier: 40, installState: 1, platformEnv: "windows", dedupRole: "estimated_fallback" },
    ],
  };

  const share = projectHarnessShareBars(overview);
  assert.equal(share.isExactConserved, true);
  assert.equal(share.totalExact, "900000");
  assert.deepEqual(share.bars.map(bar => bar.harnessId), ["t3_code"]);
  assert.equal(share.bars[0].percent, 100);

  const rows = projectHarnessPanelRows(overview, sources);
  assert.equal(rows.length, 2);
  const aider = rows.find(row => row.harnessId === "aider");
  assert.equal(aider.tier, 40);
  assert.equal(aider.todayExact, "0");
  assert.equal(aider.estimated, "1545");
  assert.equal(aider.hasEstimated, true);
  assert.equal(aider.dedupRole, "estimated_fallback");
  assert.equal(aider.dedupLabel, "T4 估算回退");
  assert.equal(aider.colorVar, "--harness-aider");

  const html = renderHarnessBreakdownPanelHtml(overview, sources, { locale: "zh-CN", collapsed: false });
  assert.match(html, /data-exact-total="900000"/);
  assert.match(html, /data-estimated-total="1545"/);
  assert.match(html, /data-conserved="true"/);
  assert.match(html, /<strong class="ov-harnesses-stat-value">900,000<\/strong>/);
  assert.match(html, /估算合计（不计入精确合计）/);
  assert.match(html, /data-harness-id="aider" data-tier="40"/);
  assert.match(html, /<span class="ov-tier ov-tier-t4" data-tier="40">T4 估算回退<\/span>/);
  assert.match(html, /<span class="ov-est-value">1,545<\/span><small class="ov-est-note">不计入精确合计<\/small>/);
  assert.doesNotMatch(html, /901,545/, "estimate must never be added to the exact total");
  // The exact share bar / legend only carries T3 Code.
  assert.match(html, /<div class="ov-harnesses-bar" aria-hidden="true"><i data-harness-id="t3_code"[^>]*><\/i><\/div>/);
  assert.doesNotMatch(html, /ov-harnesses-legend-item" data-harness-id="aider"/);

  // The same isolation holds when only the usage payload is supplied.
  const usageOnly = projectHarnessPanelRows(overview, null);
  const usageAider = usageOnly.find(row => row.harnessId === "aider");
  assert.equal(usageAider.tier, 40);
  assert.equal(usageAider.estimated, "1545");
  assert.equal(usageAider.todayExact, "0");
});

test("uninstalled harnesses are never rendered; empty state keeps both actions", () => {
  const overview = {
    range: "today",
    globalExactTokens: bd(300),
    isExactConserved: true,
    byHarness: [
      { harnessId: "codex_cli", exactTokens: bd(300) },
      // Contradictory stale usage row for a harness the source registry says is not installed.
      { harnessId: "cursor", exactTokens: bd(999) },
    ],
  };
  const sources = {
    sources: [
      { harnessId: "codex_cli", displayName: "Codex CLI", sourceTier: 10, installState: 2, platformEnv: "windows", dedupRole: "primary" },
      { harnessId: "cursor", displayName: "HiddenCursorBrand<img src=x>", sourceTier: 30, installState: 0, platformEnv: "windows" },
      { harnessId: "goose", displayName: "HiddenGooseBrand", sourceTier: 30, installState: "not_installed", platformEnv: "windows" },
      { harnessId: "windSurf", displayName: "HiddenWindsurfBrand", sourceTier: 30, installState: "NotInstalled", platformEnv: "windows" },
    ],
  };

  const rows = projectHarnessPanelRows(overview, sources);
  assert.deepEqual(rows.map(row => row.harnessId), ["codex_cli"]);
  const html = renderHarnessBreakdownPanelHtml(overview, sources, { locale: "zh-CN" });
  assert.match(html, /data-harness-id="codex_cli"/);
  assert.match(html, /data-harness-count="1">1 个工具</);
  for (const hidden of ["HiddenCursorBrand", "HiddenGooseBrand", "HiddenWindsurfBrand", "data-harness-id=\"cursor\"", "data-harness-id=\"goose\"", "data-harness-id=\"windSurf\""]) {
    assert.equal(html.includes(hidden), false, `must not leak ${hidden}`);
  }

  const emptySources = { sources: [
    { harnessId: "cursor", displayName: "HiddenCursorBrand", sourceTier: 30, installState: 0 },
    { harnessId: "goose", displayName: "HiddenGooseBrand", sourceTier: 30, installState: "not_installed" },
  ] };
  const emptyHtml = renderHarnessBreakdownPanelHtml({ byHarness: [] }, emptySources, { locale: "zh-CN" });
  assert.match(emptyHtml, /尚未发现本机工具/);
  assert.doesNotMatch(emptyHtml, /class="ov-harness-row"/);
  assert.doesNotMatch(emptyHtml, /ov-harnesses-table"/);
  assert.equal(emptyHtml.includes("HiddenCursorBrand"), false);
  assert.equal(emptyHtml.includes("HiddenGooseBrand"), false);
  assert.match(emptyHtml, /data-harness-count="0">0 个工具</);
  // A single-tool or empty machine can still open OTLP onboarding from the folded card.
  assert.match(emptyHtml, /data-action="open-otlp-drawer"[^>]*>\+ 接入更多工具 \(OTLP\)<\/button>/);
  assert.match(emptyHtml, /data-action="rescan-harnesses"/);
  assert.match(emptyHtml, /aria-expanded="false"/);
  assert.match(emptyHtml, /<div class="ov-harnesses-body" id="ov-harnesses-body" hidden>/);
});

test("panel renders seven columns, accessible controls, statuses and localized copy", () => {
  const overview = sevenOverview();
  const sources = { sources: [
    { harnessId: "t3_code", displayName: "T3 Code", sourceTier: 30, installState: 2, platformEnv: "windows", dedupRole: "outer_attributed" },
    { harnessId: "cursor", displayName: "Cursor", sourceTier: 30, installState: 2, platformEnv: "wsl", wslDistro: "Ubuntu-24.04", dedupRole: "outer_attributed" },
    { harnessId: "codex_cli", displayName: "Codex CLI", sourceTier: 10, installState: 2, platformEnv: "windows", dedupRole: "primary" },
    { harnessId: "claude_code", displayName: "Claude Code", sourceTier: 10, installState: 2, platformEnv: "windows", dedupRole: "primary" },
    { harnessId: "opencode", displayName: "OpenCode", sourceTier: 10, installState: 2, platformEnv: "windows", dedupRole: "primary" },
    { harnessId: "cline", displayName: "Cline", sourceTier: 30, installState: 3, platformEnv: "wsl", wslDistro: "Debian", dedupRole: "outer_attributed", lastErrorCode: "wsl_stopped" },
    { harnessId: "gemini_cli", displayName: "Gemini CLI", sourceTier: 10, installState: 2, platformEnv: "windows", dedupRole: "primary" },
    // An OTLP-only harness with no usage yet still appears in the table (T2, corroborating) but not in the exact share bar.
    { harnessId: "otlp:my_agent", displayName: "OTLP (my_agent)", sourceTier: 20, installState: 2, platformEnv: "otlp_loopback", dedupRole: "corroborating_native", lastErrorCode: "protobuf_json" },
    // Installed T4 tool with no usage is idle; an installed degraded tool surfaces the schema hint.
    { harnessId: "aider", displayName: "Aider", sourceTier: 40, installState: 1, platformEnv: "windows", dedupRole: "estimated_fallback" },
    { harnessId: "goose", displayName: "Goose", sourceTier: 30, installState: 1, platformEnv: "windows", dedupRole: "outer_attributed", lastErrorCode: "schema_unsupported" },
  ] };
  const html = renderHarnessBreakdownPanelHtml(overview, sources, { locale: "zh-CN" });

  // Structure, ARIA and keyboard reachability.
  assert.match(html, /<section class="ov-harnesses" id="ov-harnesses" data-ov-harnesses data-collapsed="true" data-conserved="verified" aria-labelledby="ov-harnesses-title">/);
  assert.match(html, /<button type="button" class="ov-harnesses-toggle" id="ov-harnesses-toggle" data-action="toggle-harnesses" aria-expanded="false" aria-controls="ov-harnesses-body">/);
  assert.match(html, /<span class="ov-harnesses-title" id="ov-harnesses-title">本机工具拆解<\/span>/);
  assert.match(html, /data-harness-count="10">10 个工具</);
  assert.match(html, /<div class="ov-harnesses-actions" role="group" aria-label="本机工具操作">/);
  assert.match(html, /<button type="button" class="ov-harnesses-action ov-harnesses-action-primary" data-action="open-otlp-drawer" aria-haspopup="dialog" aria-controls="ov-otlp-drawer" aria-expanded="false" aria-label="接入更多工具 \(OTLP\)">\+ 接入更多工具 \(OTLP\)<\/button>/);
  assert.match(html, /<button type="button" class="ov-harnesses-action" data-action="rescan-harnesses" data-rescan-button aria-label="重新发现本机工具" aria-busy="false">重新发现本机工具<\/button>/);
  assert.match(html, /<div class="ov-harnesses-body" id="ov-harnesses-body" hidden>/);
  assert.match(html, /<div class="ov-harnesses-table-wrap" role="region" aria-label="本机已发现工具用量表（可横向滚动）" tabindex="0">/);
  assert.match(html, /<table class="ov-harnesses-table" id="ov-harnesses-table">/);
  assert.match(html, /<caption class="sr-only">本机已发现工具拆解（按工具精确用量）<\/caption>/);
  for (const header of ["工具", "环境", "权威层级", "今日精确", "近 7 天", "估算", "去重与健康状态"]) {
    assert.match(html, new RegExp(`<th scope="col"[^>]*>${header}</th>`), `column ${header}`);
  }
  assert.match(html, /<th scope="row" data-label="工具">/);
  assert.match(html, /与全局精确总量严格一致；套壳调用已归至外层工具，绝不双计/);

  // Rows, env labels, numeric columns, tiers and dedup/health state.
  assert.equal((html.match(/<tr class="ov-harness-row"/g) || []).length, 10);
  assert.match(html, /<span class="ov-env-badge" data-env="windows">Windows<\/span>/);
  assert.match(html, /<span class="ov-env-badge" data-env="wsl">WSL · Ubuntu-24.04<\/span>/);
  assert.match(html, /<span class="ov-env-badge" data-env="otlp">OTLP · 4319<\/span>/);
  assert.match(html, /<span class="ov-env-badge" data-env="wsl">WSL · Debian<\/span>/);
  assert.match(html, /data-harness-id="t3_code" data-tier="30" data-dedup-role="outer_attributed" data-health="active"/);
  assert.match(html, /<span class="ov-tier ov-tier-t1" data-tier="10">T1 原生账本<\/span>/);
  assert.match(html, /<span class="ov-tier ov-tier-t2" data-tier="20">T2 OTLP 遥测<\/span>/);
  assert.match(html, /<span class="ov-tier ov-tier-t3" data-tier="30">T3 外壳投影<\/span>/);
  assert.match(html, /<span class="ov-tier ov-tier-t4" data-tier="40">T4 估算回退<\/span>/);
  assert.match(html, /<span class="ov-dedup-badge" data-role="primary">主计源<\/span>/);
  assert.match(html, /<span class="ov-dedup-badge" data-role="corroborating_native">与原生核对（不叠加）<\/span>/);
  assert.match(html, /<span class="ov-dedup-badge" data-role="outer_attributed">原生计账 · 外壳归因<\/span>/);

  // Exact columns read the inputs, not a mix of exact/estimated.
  const t3Row = html.match(/<tr class="ov-harness-row" data-harness-id="t3_code"[\s\S]*?<\/tr>/)?.[0] || "";
  assert.match(t3Row, /<td class="ov-num" data-label="今日精确">500,000<\/td>/);
  assert.match(t3Row, /<td class="ov-num" data-label="近 7 天">800,000<\/td>/);
  assert.match(t3Row, /<td class="ov-num ov-harnesses-est" data-label="估算">—<\/td>/);

  // Reason codes map to the three §5.3 sentences; unknown codes stay visible as plain text.
  assert.match(html, /<small class="ov-harness-reason" data-reason-code="protobuf_json">请设置 OTEL_EXPORTER_OTLP_PROTOCOL=http\/json<\/small>/);
  assert.match(html, /<small class="ov-harness-reason" data-reason-code="wsl_stopped">WSL 发行版未运行（未自动唤醒）<\/small>/);
  assert.match(html, /<small class="ov-harness-reason" data-reason-code="schema_unsupported">该工具本地数据库结构已变更，暂不猜测用量<\/small>/);
  assert.equal(formatHarnessReason("schema_unsupported"), "该工具本地数据库结构已变更，暂不猜测用量");
  assert.equal(formatHarnessReason("unsupported_schema", "en-US"), "Local database schema changed; usage not guessed");
  assert.equal(formatHarnessReason("custom_error_42"), "custom_error_42");
  assert.equal(formatHarnessReason(null), null);

  // Other bucket legend for 7 harnesses (5 named + 2 folded).
  assert.match(html, /<span class="ov-harnesses-legend-name">其他 2 个工具<\/span>/);
  assert.match(html, /<span class="ov-harnesses-legend-share">3\.0%<\/span>/);
  assert.equal((html.match(/ov-harnesses-legend-item/g) || []).length, 6);

  // Expanding flips both data attributes and removes the body's hidden attribute.
  const expanded = renderHarnessBreakdownPanelHtml(overview, sources, { locale: "zh-CN", collapsed: false });
  assert.match(expanded, /data-collapsed="false"/);
  assert.match(expanded, /aria-expanded="true"/);
  assert.match(expanded, /<div class="ov-harnesses-body" id="ov-harnesses-body">/);
  assert.match(expanded, /<span class="ov-tier ov-tier-t1" data-tier="10">T1 原生账本<\/span>/);

  // English locale.
  const en = renderHarnessBreakdownPanelHtml(overview, sources, { locale: "en-US" });
  assert.match(en, /<span class="ov-harnesses-title" id="ov-harnesses-title">Detected Harnesses<\/span>/);
  assert.match(en, /data-harness-count="10">10 harnesses</);
  assert.match(en, />\+ Connect More Harnesses \(OTLP\)<\/button>/);
  assert.match(en, />Rescan Local Harnesses<\/button>/);
  assert.match(en, /<th scope="col">Harness<\/th>/);
  assert.match(en, /<th scope="col">Authority Tier<\/th>/);
  assert.match(en, /<th scope="col" class="ov-num">Today Exact<\/th>/);
  assert.match(en, /<th scope="col" class="ov-num">Last 7 Days<\/th>/);
  assert.match(en, /<th scope="col">Dedup &amp; Health<\/th>/);
  assert.match(en, /<span class="ov-harnesses-legend-name">2 other harnesses<\/span>/);
  assert.match(en, /<small class="ov-harness-reason" data-reason-code="protobuf_json">Set OTEL_EXPORTER_OTLP_PROTOCOL=http\/json<\/small>/);
  assert.match(en, /<span class="ov-tier ov-tier-t3" data-tier="30">T3 Harness Turn<\/span>/);
  assert.match(en, /<span class="ov-health-badge" data-health="idle">Idle<\/span>/);
  assert.match(en, /Matched|Matches verified global total; nested runs are attributed to the outer harness without double-counting/);

  const single = renderHarnessBreakdownPanelHtml(
    { byHarness: [{ harnessId: "codex_cli", exactTokens: bd(100) }] },
    { sources: [{ harnessId: "codex_cli", sourceTier: 10, installState: 2, platformEnv: "windows" }] },
    { locale: "en-US" },
  );
  assert.match(single, /data-harness-count="1">1 harness</);
});

test("panel surfaces a mismatch warning instead of silently claiming conservation", () => {
  const overview = {
    range: "today",
    globalExactTokens: bd(1001),
    byHarness: [
      { harnessId: "t3_code", exactTokens: bd(600) },
      { harnessId: "cursor", exactTokens: bd(400) },
    ],
  };
  const html = renderHarnessBreakdownPanelHtml(overview, { sources: [] }, { locale: "zh-CN" });
  assert.match(html, /data-conserved="mismatch"/);
  assert.match(html, /<span class="ov-harnesses-conserved" data-conserved="false">守恒校验未通过<\/span>/);
  assert.match(html, /<p class="ov-harnesses-warning" role="status">按工具合计 1,000 与全局精确总量 1,001 不一致，请重新发现本机工具并刷新。<\/p>/);
  assert.doesNotMatch(html, /守恒已校验/);
  assert.doesNotMatch(html, /与全局精确总量严格一致/);

  const en = renderHarnessBreakdownPanelHtml(overview, { sources: [] }, { locale: "en-US" });
  assert.match(en, /Conservation check failed/);
  assert.match(en, /By-harness sum 1,000 does not match the global exact total 1,001\. Rescan local harnesses and refresh\./);
  assert.doesNotMatch(en, /Conservation verified/);
  assert.doesNotMatch(en, /Matches verified global total/);
});

test("every dynamic value is HTML-escaped against XSS injection", () => {
  assert.equal(escapeHtml('A & <B> "C" \'D\' `E`'), "A &amp; &lt;B&gt; &quot;C&quot; &#39;D&#39; &#96;E&#96;");
  assert.equal(escapeHtml(0), "0");
  assert.equal(escapeHtml(null), "");
  assert.equal(escapeHtml(undefined), "");

  const evilHarnessId = 'x"><script>alert(1)</script>';
  const evilName = '<img src=x onerror=alert(2)>';
  const overview = {
    range: "today",
    globalExactTokens: bd(100),
    byHarness: [{ harnessId: evilHarnessId, displayName: evilName, exactTokens: bd(100), last7dExactTokens: bd(100) }],
  };
  const sources = { sources: [{
    harnessId: evilHarnessId,
    displayName: evilName,
    sourceTier: 30,
    installState: 2,
    platformEnv: 'windows"><script>alert(3)</script>',
    wslDistro: 'Ubuntu"><iframe src=javascript:alert(4)>',
    dedupRole: '"><svg onload=alert(5)>',
    lastErrorCode: '"><script>alert(6)</script>',
  }] };
  const html = renderHarnessBreakdownPanelHtml(overview, sources, { locale: "zh-CN", collapsed: false });

  for (const tag of ["<script", "<img", "<svg", "<iframe", "</script>"]) {
    assert.equal(html.toLowerCase().includes(tag), false, `raw ${tag} must never appear`);
  }
  assert.equal(html.includes(evilHarnessId), false);
  assert.equal(html.includes('"><script'), false);
  assert.equal((html.match(/<script\b/gi) || []).length, 0);
  assert.match(html, /&lt;img src=x onerror=alert\(2\)&gt;/);
  assert.match(html, /&lt;script&gt;alert\(1\)&lt;\/script&gt;/);
  assert.match(html, /data-harness-id="x&quot;&gt;&lt;script&gt;alert\(1\)&lt;\/script&gt;"/);
  // Hostile dedup role and health-like values collapse to safe canonical keys.
  assert.match(html, /data-dedup-role="primary"/);
  assert.equal(html.includes("onload="), false);
  assert.match(html, /data-reason-code="&quot;&gt;&lt;script&gt;alert\(6\)&lt;\/script&gt;"/);
  // Legend still shows the same text safely escaped.
  assert.match(html, /<span class="ov-harnesses-legend-name">&lt;img src=x onerror=alert\(2\)&gt;<\/span>/);
});

// ---------------------------------------------------------------------------
// OTLP setup drawer
// ---------------------------------------------------------------------------

test("OTLP drawer renders redacted env/JSON snippets with explicit copy markers", () => {
  const snippets = {
    generatedAt: "2026-12-27T00:00:00Z",
    port: 4319,
    redacted: true,
    snippets: {
      genai: {
        title: "Generic GenAI",
        format: "bash",
        preview: 'export OTEL_EXPORTER_OTLP_ENDPOINT="http://127.0.0.1:4319"\nexport OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer abcdef0123456789abcdef0123456789"',
      },
      claude_code: {
        format: "bash",
        content: 'export OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer <local-secret>"\nexport CLAUDE_CODE_ENABLE_TELEMETRY=1',
      },
      gemini_cli: {
        format: "json",
        snippet: { telemetry: { enabled: true, otlpEndpoint: "http://127.0.0.1:4319", otlpProtocol: "http" } },
      },
      aider_notes: {
        content: "OPENAI_API_KEY=sk-proj-abcdefghijklmnopqrstuvwx123456",
      },
    },
  };
  const html = renderOtlpSetupDrawerHtml(snippets, { locale: "zh-CN" });

  assert.match(html, /<aside class="ov-otlp-drawer" id="ov-otlp-drawer" role="dialog" aria-modal="false" aria-labelledby="ov-otlp-drawer-title" aria-describedby="ov-otlp-drawer-desc" data-otlp-drawer hidden tabindex="-1">/);
  assert.match(html, /<h2 id="ov-otlp-drawer-title">接入更多工具 \(OTLP\)<\/h2>/);
  assert.match(html, /<button type="button" class="ov-otlp-close" data-action="close-otlp-drawer" aria-label="关闭">/);
  assert.match(html, /只读脱敏预览/);
  assert.match(html, /绝不会自动改写任何第三方配置/);
  assert.match(html, /<code>http:\/\/127\.0\.0\.1:4319<\/code>/);
  assert.equal((html.match(/<article class="ov-snippet"/g) || []).length, 4);
  assert.match(html, /data-snippet-id="genai" data-snippet-format="bash"/);
  assert.match(html, /data-snippet-id="claude_code" data-snippet-format="bash"/);
  assert.match(html, /data-snippet-id="gemini_cli" data-snippet-format="json"/);

  for (const copyTarget of ["genai", "claude_code", "gemini_cli", "aider_notes"]) {
    assert.match(html, new RegExp(`<button type="button" class="ov-snippet-copy" data-copy-snippet="${copyTarget}" data-copy-format="[^"]+" aria-controls="ov-snippet-code-${copyTarget}" aria-label="[^"]+">复制</button>`), copyTarget);
    assert.match(html, new RegExp(`<code id="ov-snippet-code-${copyTarget}" data-redacted="true">`), copyTarget);
  }
  assert.match(html, /<span class="ov-snippet-format" aria-hidden="true">JSON<\/span>/);
  assert.match(html, /<span class="ov-snippet-format" aria-hidden="true">ENV<\/span>/);
  assert.match(html, /<h3 class="ov-snippet-title" id="ov-snippet-title-gemini_cli">Gemini CLI<\/h3>/);

  // Redaction: raw secrets never reach the markup, placeholders survive.
  assert.equal(html.includes("abcdef0123456789"), false);
  assert.equal(html.includes("sk-proj-abcdefghijklmnopqrstuvwx123456"), false);
  assert.match(html, /&lt;local-secret&gt;/);
  assert.match(html, /&lt;redacted-api-key&gt;/);
  assert.match(html, /&quot;telemetry&quot;: \{/);
  assert.match(html, /&quot;otlpEndpoint&quot;: &quot;http:\/\/127\.0\.0\.1:4319&quot;/);
  // No auto-apply controls: the drawer only offers copy buttons and a close button.
  for (const tag of ["<form", "<input", "<textarea", "<select"]) {
    assert.equal(html.toLowerCase().includes(tag), false, `drawer must not include ${tag}`);
  }
});

test("OTLP drawer handles empty payloads, arrays, English copy and hostile strings", () => {
  const empty = renderOtlpSetupDrawerHtml({ snippets: [] }, { locale: "zh-CN" });
  assert.match(empty, /id="ov-otlp-drawer"/);
  assert.match(empty, /未收到可用的 OTLP 配置片段。/);
  assert.equal(empty.includes("data-copy-snippet"), false);

  assert.match(renderOtlpSetupDrawerHtml(null, { locale: "en-US" }), /No OTLP snippets are available\./);

  const hostile = [{
    id: '"><script>alert(1)</script>',
    title: "<img src=x onerror=alert(2)>",
    language: "json",
    preview: "</code><script>alert(3)</script>",
  }];
  const html = renderOtlpSetupDrawerHtml(hostile, { locale: "en-US" });
  assert.match(html, /role="dialog" aria-modal="false" aria-labelledby="ov-otlp-drawer-title"/);
  assert.match(html, /<h2 id="ov-otlp-drawer-title">Connect More Harnesses \(OTLP\)<\/h2>/);
  assert.match(html, /Read-only redacted preview/);
  assert.match(html, /data-action="close-otlp-drawer" aria-label="Close"/);
  assert.match(html, /data-copy-snippet="script-alert-1-script"/);
  assert.match(html, /aria-label="Copy &lt;img src=x onerror=alert\(2\)&gt; snippet">Copy<\/button>/);
  assert.match(html, /<h3 class="ov-snippet-title" id="ov-snippet-title-script-alert-1-script">&lt;img src=x onerror=alert\(2\)&gt;<\/h3>/);
  for (const tag of ["<script", "<img", "</code><script>", "<svg", "<iframe"]) {
    assert.equal(html.toLowerCase().includes(tag), false, `raw ${tag} must never appear`);
  }
  assert.match(html, /&lt;\/code&gt;&lt;script&gt;alert\(3\)&lt;\/script&gt;/);

  const listPayload = [
    { id: "claude_code", preview: "export CLAUDE_CODE_ENABLE_TELEMETRY=1" },
    { id: "claude_code", preview: "export OTEL_LOGS_EXPORTER=otlp" },
  ];
  const listHtml = renderOtlpSetupDrawerHtml(listPayload);
  assert.match(listHtml, /data-copy-snippet="claude_code"/);
  assert.match(listHtml, /data-copy-snippet="claude_code-2"/);
  assert.match(listHtml, /id="ov-snippet-code-claude_code-2"/);
});

// ---------------------------------------------------------------------------
// Compact strip
// ---------------------------------------------------------------------------

test("compact strip summarizes today's shares and folds beyond five tools", () => {
  const overview = {
    range: "today",
    globalExactTokens: bd(1000000),
    byHarness: [
      { harnessId: "t3_code", exactTokens: bd(620000), last7dExactTokens: bd(9000000) },
      { harnessId: "cursor", exactTokens: bd(240000), last7dExactTokens: bd(9000000) },
      { harnessId: "codex_cli", exactTokens: bd(140000), last7dExactTokens: bd(9000000) },
    ],
  };
  assert.equal(
    formatCompactHarnessStrip(overview),
    "今日工具：T3 Code 62% · Cursor 24% · Codex CLI 14%",
  );
  assert.equal(
    formatCompactHarnessStrip(overview, { locale: "en-US" }),
    "Today by harness: T3 Code 62% · Cursor 24% · Codex CLI 14%",
  );
  assert.equal(formatCompactHarnessStrip(overview).includes("\n"), false);

  const perRowToday = {
    byHarness: [
      { harnessId: "t3_code", displayName: "T3 Code", exactTokens: bd(9999999), todayExactTokens: bd(700000) },
      { harnessId: "cursor", displayName: "Cursor", exactTokens: bd(8888888), todayExactTokens: bd(150000) },
      { harnessId: "opencode", displayName: "OpenCode", exactTokens: bd(7777777), todayExactTokens: bd(150000) },
    ],
  };
  assert.equal(
    formatCompactHarnessStrip(perRowToday),
    "今日工具：T3 Code 70% · Cursor 15% · OpenCode 15%",
  );

  const sevenToday = {
    today: {
      globalExactTokens: bd(1000000),
      byHarness: [
        ["t3_code", 610000], ["cursor", 200000], ["codex_cli", 100000], ["claude_code", 50000],
        ["opencode", 20000], ["cline", 10000], ["gemini_cli", 10000],
      ].map(([harnessId, n]) => ({ harnessId, exactTokens: bd(n) })),
    },
  };
  assert.equal(
    formatCompactHarnessStrip(sevenToday, { locale: "zh-CN" }),
    "今日工具：T3 Code 61% · Cursor 20% · Codex CLI 10% · Claude Code 5% · OpenCode 2% · 其他 2 个工具 2%",
  );
  assert.equal(
    formatCompactHarnessStrip({ range: "last7d", ...sevenToday }, { locale: "en-US" }),
    "Today by harness: T3 Code 61% · Cursor 20% · Codex CLI 10% · Claude Code 5% · OpenCode 2% · 2 other harnesses 2%",
  );

  const mapToday = { todayByHarness: { t3_code: 300, cursor: 100 } };
  assert.equal(formatCompactHarnessStrip(mapToday), "今日工具：T3 Code 75% · Cursor 25%");

  const namedFromPayload = {
    today: { byHarness: [
      { harnessId: "t3_code", displayName: 'T3   "Code"\nX', exactTokens: bd(600) },
      { harnessId: "cursor", displayName: "Cursor", exactTokens: bd(400) },
    ] },
  };
  assert.equal(
    formatCompactHarnessStrip(namedFromPayload),
    '今日工具：T3 "Code" X 60% · Cursor 40%',
  );
});

// ---------------------------------------------------------------------------
// Review regressions: precision, conservation, today windows, T4 isolation,
// installed filtering, multi-instance aggregation and OTLP preview isolation
// ---------------------------------------------------------------------------

test("BigInt precision survives projection, rows, data attributes and formatted text", () => {
  assert.equal(9007199254740991n + 2n === 9007199254740993n, true);
  const overview = {
    range: "today",
    globalExactTokens: "9007199254740993",
    isExactConserved: true,
    byHarness: [
      { harnessId: "t3_code", displayName: "T3 Code", exactTokens: "9007199254740991" },
      { harnessId: "cursor", displayName: "Cursor", exactTokens: "2" },
    ],
  };
  const share = projectHarnessShareBars(overview);
  assert.equal(share.isExactConserved, true);
  assert.equal(share.conservationState, "verified");
  assert.equal(share.globalExact, "9007199254740993");
  assert.equal(share.sumExact, "9007199254740993");
  assert.equal(share.totalExact, "9007199254740993");
  assert.equal(share.namedExact, "9007199254740993");
  assert.equal(share.otherExact, "0");
  assert.equal(share.bars[0].exactTokens, "9007199254740991");
  assert.equal(share.bars[1].exactTokens, "2");

  const rows = projectHarnessPanelRows(overview, { sources: [] });
  assert.equal(rows.find(row => row.harnessId === "t3_code").todayExact, "9007199254740991");
  assert.equal(rows.find(row => row.harnessId === "cursor").todayExact, "2");

  const html = renderHarnessBreakdownPanelHtml(overview, { sources: [] }, { locale: "zh-CN" });
  assert.match(html, /data-exact-total="9007199254740993"/);
  assert.match(html, /<strong class="ov-harnesses-stat-value">9,007,199,254,740,993<\/strong>/);
  assert.match(html, /<b class="ov-harnesses-legend-val">9,007,199,254,740,991<\/b>/);
  assert.match(html, /<td class="ov-num" data-label="今日精确">9,007,199,254,740,991<\/td>/);
  assert.equal(html.includes("9007199254740992"), false);

  // The folded "other" bucket keeps exact precision as well.
  const foldedOverview = {
    range: "today",
    globalExactTokens: "9007199254740993",
    isExactConserved: true,
    byHarness: [
      { harnessId: "t3_code", displayName: "T3 Code", exactTokens: "9007199254740991" },
      { harnessId: "cursor", displayName: "Cursor", exactTokens: "1" },
      { harnessId: "cline", displayName: "Cline", exactTokens: "1" },
    ],
  };
  const folded = projectHarnessShareBars(foldedOverview, { maxNamed: 1 });
  assert.equal(folded.otherBucket.exactTokens, "2");
  assert.equal(folded.otherBucket.members.map(member => member.exactTokens).join(","), "1,1");
  assert.equal(folded.otherExact, "2");
  assert.equal(folded.isExactConserved, true);
  const foldedHtml = renderHarnessBreakdownPanelHtml(foldedOverview, { sources: [] }, { locale: "zh-CN", maxNamed: 1 });
  assert.match(foldedHtml, /data-other="true"[\s\S]*?<b class="ov-harnesses-legend-val">2<\/b>/);
  assert.match(foldedHtml, /<span class="ov-harnesses-legend-name">其他 2 个工具<\/span>/);

  // A Number beyond MAX_SAFE_INTEGER is never accepted as exact evidence.
  const unsafeGlobal = projectHarnessShareBars({
    range: "today",
    globalExactTokens: 9007199254740992,
    byHarness: [{ harnessId: "t3_code", exactTokens: "9007199254740992" }],
  });
  assert.equal(unsafeGlobal.globalExact, null);
  assert.equal(unsafeGlobal.conservationState, "unavailable");
  assert.equal(unsafeGlobal.isExactConserved, false);
  const unsafeRow = projectHarnessShareBars({
    range: "today",
    globalExactTokens: "9007199254740992",
    byHarness: [{ harnessId: "t3_code", exactTokens: 9007199254740992 }],
  });
  assert.equal(unsafeRow.sumExact, "0");
  assert.equal(unsafeRow.conservationState, "mismatch");
  const safeMax = projectHarnessShareBars({
    range: "today",
    globalExactTokens: 9007199254740991,
    byHarness: [{ harnessId: "t3_code", exactTokens: 9007199254740991 }],
  });
  assert.equal(safeMax.isExactConserved, true);
});

test("conservation success footnote appears only when verified and states stay distinct in both locales", () => {
  const rows = [
    { harnessId: "t3_code", exactTokens: bd(600) },
    { harnessId: "cursor", exactTokens: bd(400) },
  ];
  const successZh = "与全局精确总量严格一致";
  const successEn = "Matches verified global total";

  const unavailableZh = renderHarnessBreakdownPanelHtml({ range: "today", byHarness: rows }, { sources: [] }, { locale: "zh-CN" });
  assert.match(unavailableZh, /data-conserved="unavailable"/);
  assert.match(unavailableZh, /守恒无法核验/);
  assert.match(unavailableZh, /未收到有效的全局精确总量/);
  assert.doesNotMatch(unavailableZh, new RegExp(successZh));
  assert.doesNotMatch(unavailableZh, /守恒已校验/);
  const unavailableEn = renderHarnessBreakdownPanelHtml({ range: "today", byHarness: rows }, { sources: [] }, { locale: "en-US" });
  assert.match(unavailableEn, /Conservation unverifiable/);
  assert.match(unavailableEn, /No valid global exact total was provided/);
  assert.doesNotMatch(unavailableEn, new RegExp(successEn));
  assert.doesNotMatch(unavailableEn, /Conservation verified/);

  const vetoedOverview = { range: "today", globalExactTokens: bd(1000), isExactConserved: false, byHarness: rows };
  const vetoedZh = renderHarnessBreakdownPanelHtml(vetoedOverview, { sources: [] }, { locale: "zh-CN" });
  assert.match(vetoedZh, /data-conserved="vetoed"/);
  assert.match(vetoedZh, /服务端判定精确总量未守恒/);
  assert.doesNotMatch(vetoedZh, /不一致/);
  assert.doesNotMatch(vetoedZh, new RegExp(successZh));
  assert.doesNotMatch(vetoedZh, /守恒已校验/);
  const vetoedEn = renderHarnessBreakdownPanelHtml(vetoedOverview, { sources: [] }, { locale: "en-US" });
  assert.match(vetoedEn, /The server marked the exact totals as not conserved/);
  assert.doesNotMatch(vetoedEn, /does not match the global exact total/);
  assert.doesNotMatch(vetoedEn, new RegExp(successEn));
  assert.doesNotMatch(vetoedEn, /Conservation verified/);

  const verifiedZh = renderHarnessBreakdownPanelHtml({ range: "today", globalExactTokens: bd(1000), byHarness: rows }, { sources: [] }, { locale: "zh-CN" });
  assert.match(verifiedZh, /data-conserved="verified"/);
  assert.match(verifiedZh, /守恒已校验/);
  assert.match(verifiedZh, new RegExp(successZh));
  assert.doesNotMatch(verifiedZh, /ov-harnesses-warning/);
  const verifiedEn = renderHarnessBreakdownPanelHtml({ range: "today", globalExactTokens: bd(1000), byHarness: rows }, { sources: [] }, { locale: "en-US" });
  assert.match(verifiedEn, /Conservation verified/);
  assert.match(verifiedEn, new RegExp(successEn));
});

test("non-today windows and empty today snapshots never pretend historical usage is today", () => {
  const baseRows = [
    { harnessId: "t3_code", displayName: "T3 Code", exactTokens: bd(600) },
    { harnessId: "cursor", displayName: "Cursor", exactTokens: bd(400) },
  ];
  for (const range of ["yesterday", "7d", "30d", "90d", "all"]) {
    const overview = { range, byHarness: baseRows };
    assert.equal(formatCompactHarnessStrip(overview), null, `compact ${range}`);
    assert.equal(formatCompactHarnessStrip(overview, { locale: "en-US" }), null, `compact en ${range}`);
    const rows = projectHarnessPanelRows(overview, { sources: [] });
    assert.equal(rows.length, 2, `rows ${range}`);
    assert.ok(rows.every(row => row.todayExact === null), `today unknown for ${range}`);
    const html = renderHarnessBreakdownPanelHtml(overview, { sources: [] }, { locale: "zh-CN" });
    const t3Row = html.match(/<tr class="ov-harness-row" data-harness-id="t3_code"[\s\S]*?<\/tr>/)?.[0] || "";
    assert.match(t3Row, /<td class="ov-num" data-label="今日精确">—<\/td>/, `today placeholder for ${range}`);
  }

  // Explicitly empty today snapshots are authoritative and block fallback.
  for (const emptyToday of [
    { range: "yesterday", today: { byHarness: [] } },
    { range: "today", today: { byHarness: [] } },
    { range: "yesterday", today: [] },
    { range: "yesterday", todayByHarness: {} },
    { range: "30d", todayByHarness: {} },
  ]) {
    const overview = { ...emptyToday, byHarness: baseRows };
    assert.equal(formatCompactHarnessStrip(overview), null, JSON.stringify(emptyToday));
    const rows = projectHarnessPanelRows(overview, { sources: [] });
    assert.ok(rows.every(row => row.todayExact === null), `empty today unknown ${JSON.stringify(emptyToday)}`);
    const html = renderHarnessBreakdownPanelHtml(overview, { sources: [] }, { locale: "zh-CN" });
    const t3Row = html.match(/<tr class="ov-harness-row" data-harness-id="t3_code"[\s\S]*?<\/tr>/)?.[0] || "";
    assert.match(t3Row, /<td class="ov-num" data-label="今日精确">—<\/td>/);
  }

  // Independent today data fills both the strip and table even on non-today windows.
  const withToday = {
    range: "yesterday",
    today: { byHarness: [
      { harnessId: "t3_code", exactTokens: bd(60) },
      { harnessId: "cursor", exactTokens: bd(40) },
    ] },
    byHarness: baseRows,
  };
  assert.equal(formatCompactHarnessStrip(withToday), "今日工具：T3 Code 60% · Cursor 40%");
  const todayRows = projectHarnessPanelRows(withToday, { sources: [] });
  assert.equal(todayRows.find(row => row.harnessId === "t3_code").todayExact, "60");
  assert.equal(todayRows.find(row => row.harnessId === "cursor").todayExact, "40");

  const rowToday = {
    range: "yesterday",
    byHarness: [
      { harnessId: "t3_code", todayExactTokens: bd(60), exactTokens: bd(600) },
      { harnessId: "cursor", todayExactTokens: bd(40), exactTokens: bd(400) },
    ],
  };
  assert.equal(formatCompactHarnessStrip(rowToday), "今日工具：T3 Code 60% · Cursor 40%");
  const rowTodayRows = projectHarnessPanelRows(rowToday, { sources: [] });
  assert.equal(rowTodayRows.find(row => row.harnessId === "t3_code").todayExact, "60");
});

test("T4 estimate rows without exactTokens never leak totalTokens into exact columns or compact shares", () => {
  const overview = {
    range: "today",
    globalExactTokens: bd(600),
    isExactConserved: true,
    byHarness: [
      { harnessId: "t3_code", displayName: "T3 Code", exactTokens: bd(600) },
      { harnessId: "aider", displayName: "Aider", sourceTier: 40, estimatedTokens: bd(400), totalTokens: bd(400) },
    ],
  };
  assert.equal(formatCompactHarnessStrip(overview), null);
  const share = projectHarnessShareBars(overview);
  assert.equal(share.totalExact, "600");
  assert.equal(share.isExactConserved, true);
  assert.deepEqual(share.bars.map(bar => bar.harnessId), ["t3_code"]);

  const sources = { sources: [
    { harnessId: "t3_code", displayName: "T3 Code", sourceTier: 30, installState: 2, platformEnv: "windows" },
    { harnessId: "aider", displayName: "Aider", sourceTier: 40, installState: 1, platformEnv: "windows" },
  ] };
  const rows = projectHarnessPanelRows(overview, sources);
  const aider = rows.find(row => row.harnessId === "aider");
  assert.equal(aider.tier, 40);
  assert.equal(aider.todayExact, null);
  assert.equal(aider.estimated, "400");
  assert.equal(aider.hasEstimated, true);

  const html = renderHarnessBreakdownPanelHtml(overview, sources, { locale: "zh-CN", collapsed: false });
  const aiderRow = html.match(/<tr class="ov-harness-row" data-harness-id="aider"[\s\S]*?<\/tr>/)?.[0] || "";
  assert.match(aiderRow, /<td class="ov-num" data-label="今日精确">—<\/td>/);
  assert.match(aiderRow, /data-label="估算"><span class="ov-est-value">400<\/span>/);

  // A higher-authority row for the same harness keeps its real exact usage.
  const mixed = {
    range: "today",
    globalExactTokens: bd(1500),
    isExactConserved: true,
    byHarness: [
      { harnessId: "aider", sourceTier: 40, estimatedTokens: bd(400), totalTokens: bd(400) },
      { harnessId: "aider", sourceTier: 10, exactTokens: bd(1000) },
      { harnessId: "cursor", sourceTier: 30, exactTokens: bd(500) },
    ],
  };
  assert.equal(formatCompactHarnessStrip(mixed), "今日工具：Aider 66.7% · Cursor 33.3%");
  const mixedShare = projectHarnessShareBars(mixed);
  assert.equal(mixedShare.isExactConserved, true);
  assert.equal(mixedShare.totalExact, "1500");
  assert.deepEqual(mixedShare.bars.map(bar => bar.harnessId), ["aider", "cursor"]);
  const mixedRows = projectHarnessPanelRows(mixed, { sources: [
    { harnessId: "aider", sourceTier: 10, installState: 2 },
    { harnessId: "cursor", sourceTier: 30, installState: 2 },
  ] });
  const mixedAider = mixedRows.find(row => row.harnessId === "aider");
  assert.equal(mixedAider.tier, 10);
  assert.equal(mixedAider.todayExact, "1000");
  assert.equal(mixedAider.estimated, "400");

  // T4 rows inside an explicit today snapshot are also excluded.
  const snapshot = {
    today: { byHarness: [
      { harnessId: "t3_code", exactTokens: bd(600) },
      { harnessId: "aider", sourceTier: 40, estimatedTokens: bd(400), totalTokens: bd(400) },
      { harnessId: "cursor", exactTokens: bd(400) },
    ] },
  };
  assert.equal(formatCompactHarnessStrip(snapshot), "今日工具：T3 Code 60% · Cursor 40%");
});

test("uninstalled harnesses stay hidden across toggle, compact strip, share bars and table", () => {
  const overview = {
    range: "today",
    globalExactTokens: bd(300),
    isExactConserved: true,
    byHarness: [
      { harnessId: "codex_cli", displayName: "Codex CLI", exactTokens: bd(300) },
      { harnessId: "cursor", displayName: "Cursor", exactTokens: bd(999) },
    ],
  };
  const sources = { sources: [
    { harnessId: "codex_cli", displayName: "Codex CLI", sourceTier: 10, installState: 2, platformEnv: "windows" },
    { harnessId: "cursor", displayName: "HiddenCursorBrand", sourceTier: 30, installState: 0, platformEnv: "windows" },
  ] };
  const merged = { ...overview, sources: sources.sources };
  assert.equal(shouldShowHarnessDimensionToggle(merged), false);
  assert.equal(formatCompactHarnessStrip(merged), null);
  const share = projectHarnessShareBars(merged);
  assert.deepEqual(share.bars.map(bar => bar.harnessId), ["codex_cli"]);
  assert.equal(share.sumExact, "300");
  assert.equal(share.isExactConserved, true);
  const rows = projectHarnessPanelRows(merged);
  assert.deepEqual(rows.map(row => row.harnessId), ["codex_cli"]);
  const html = renderHarnessBreakdownPanelHtml(merged, null, { locale: "zh-CN" });
  assert.match(html, /<tr class="ov-harness-row" data-harness-id="codex_cli"/);
  assert.equal(html.includes("HiddenCursorBrand"), false);
  assert.equal(html.includes('data-harness-id="cursor"'), false);

  const mergedTwo = {
    ...overview,
    globalExactTokens: bd(1300),
    byHarness: [
      ...overview.byHarness,
      { harnessId: "t3_code", displayName: "T3 Code", exactTokens: bd(1000) },
    ],
    sources: sources.sources,
  };
  assert.equal(shouldShowHarnessDimensionToggle(mergedTwo), true);
  assert.equal(formatCompactHarnessStrip(mergedTwo), "今日工具：T3 Code 76.9% · Codex CLI 23.1%");
  const shareTwo = projectHarnessShareBars(mergedTwo);
  assert.deepEqual(shareTwo.bars.map(bar => bar.harnessId), ["t3_code", "codex_cli"]);
  assert.equal(shareTwo.sumExact, "1300");
  assert.equal(shareTwo.isExactConserved, true);
  const rowsTwo = projectHarnessPanelRows(mergedTwo);
  assert.deepEqual(rowsTwo.map(row => row.harnessId).sort(), ["codex_cli", "t3_code"]);
  const htmlTwo = renderHarnessBreakdownPanelHtml(mergedTwo, null, { locale: "zh-CN" });
  assert.equal(htmlTwo.includes("HiddenCursorBrand"), false);
  assert.equal(htmlTwo.includes('data-harness-id="cursor"'), false);

  // Row-level installState alone is honored by the same pipeline.
  const rowMarked = {
    range: "today",
    globalExactTokens: bd(300),
    isExactConserved: true,
    byHarness: [
      { harnessId: "codex_cli", exactTokens: bd(300) },
      { harnessId: "cursor", installState: 0, exactTokens: bd(999) },
    ],
  };
  assert.equal(shouldShowHarnessDimensionToggle(rowMarked), false);
  assert.equal(formatCompactHarnessStrip(rowMarked), null);
  assert.deepEqual(projectHarnessShareBars(rowMarked).bars.map(bar => bar.harnessId), ["codex_cli"]);
  assert.deepEqual(projectHarnessPanelRows(rowMarked).map(row => row.harnessId), ["codex_cli"]);
});

test("multi-instance rows aggregate per harness before ranking and weekly snapshots count once", () => {
  const overview = {
    range: "today",
    globalExactTokens: bd(1000),
    isExactConserved: true,
    last7dByHarness: { codex_cli: 800 },
    byHarness: [
      { harnessId: "codex_cli", platformEnv: "windows", exactTokens: bd(320), installState: 2 },
      { harnessId: "codex_cli", platformEnv: "wsl", exactTokens: bd(280), installState: 2 },
      { harnessId: "t3_code", exactTokens: bd(100) },
      { harnessId: "cursor", exactTokens: bd(100) },
      { harnessId: "cline", exactTokens: bd(100) },
      { harnessId: "opencode", exactTokens: bd(100) },
    ],
  };
  const share = projectHarnessShareBars(overview);
  assert.equal(share.namedCount, 5);
  assert.equal(share.hiddenCount, 0);
  assert.equal(share.otherBucket, null);
  assert.deepEqual(share.bars.map(bar => bar.harnessId), ["codex_cli", "cline", "cursor", "opencode", "t3_code"]);
  assert.equal(share.bars[0].exactTokens, "600");
  assert.equal(share.bars[0].percent, 60);
  assert.equal(share.isExactConserved, true);
  assert.equal(
    formatCompactHarnessStrip(overview),
    "今日工具：Codex CLI 60% · Cline 10% · Cursor 10% · OpenCode 10% · T3 Code 10%",
  );

  const rows = projectHarnessPanelRows(overview, null);
  assert.equal(rows.length, 5);
  const codex = rows.find(row => row.harnessId === "codex_cli");
  assert.equal(codex.todayExact, "600");
  assert.equal(codex.weekExact, "800");
  assert.equal(codex.envs.length, 2);

  const html = renderHarnessBreakdownPanelHtml(overview, null, { locale: "zh-CN" });
  const codexRow = html.match(/<tr class="ov-harness-row" data-harness-id="codex_cli"[\s\S]*?<\/tr>/)?.[0] || "";
  assert.match(codexRow, /<td class="ov-num" data-label="今日精确">600<\/td>/);
  assert.match(codexRow, /<td class="ov-num" data-label="近 7 天">800<\/td>/);
  assert.doesNotMatch(codexRow, /1,600/);
  assert.match(html, /<b class="ov-harnesses-legend-val">600<\/b>/);
  assert.doesNotMatch(html, /ov-harnesses-legend-item" data-harness-id="codex_cli"[\s\S]*?ov-harnesses-legend-item" data-harness-id="codex_cli"/);

  // maxNamed is bounded and forwarded from the panel options.
  const capped = projectHarnessShareBars(overview, { maxNamed: 999 });
  assert.equal(capped.maxNamed, 10);
  assert.equal(capped.namedCount, 5);
  const twelve = {
    range: "today",
    globalExactTokens: bd(1200),
    byHarness: Array.from({ length: 12 }, (_, index) => ({
      harnessId: `tool_${String(index).padStart(2, "0")}`,
      exactTokens: bd(100),
    })),
  };
  const cappedTwelve = projectHarnessShareBars(twelve, { maxNamed: 999 });
  assert.equal(cappedTwelve.maxNamed, 10);
  assert.equal(cappedTwelve.namedCount, 10);
  assert.equal(cappedTwelve.hiddenCount, 2);
  assert.equal(cappedTwelve.otherBucket.count, 2);
  assert.equal(cappedTwelve.otherBucket.exactTokens, "200");
  const panelSeven = renderHarnessBreakdownPanelHtml(sevenOverview(), { sources: [] }, { locale: "zh-CN", maxNamed: 10 });
  assert.equal((panelSeven.match(/ov-harnesses-legend-item/g) || []).length, 7);
});

test("OTLP drawer renders only displayable redacted previews and isolates copyText and flags", () => {
  const copyOnly = renderOtlpSetupDrawerHtml({ snippets: [
    { id: "copy_only", title: "Copy Only", copyText: "COPY_ONLY", redacted: true },
  ] }, { locale: "zh-CN" });
  assert.equal(copyOnly.includes("COPY_ONLY"), false);
  assert.match(copyOnly, /未收到可用的 OTLP 配置片段/);
  assert.equal(copyOnly.includes("data-copy-snippet"), false);
  assert.doesNotMatch(copyOnly, /<code[^>]*>true<\/code>/);

  const coexist = renderOtlpSetupDrawerHtml({ snippets: [
    {
      id: "coexist",
      title: "Coexist",
      redactedPreview: "REDACTED_PREVIEW_SAFE",
      preview: "RAW_PREVIEW_SHOULD_NOT_RENDER",
      content: "CONTENT_FALLBACK",
      copyText: "COPY_ONLY_SECRET",
      redacted: true,
    },
  ] }, { locale: "zh-CN" });
  assert.match(coexist, /<code id="ov-snippet-code-coexist" data-redacted="true">REDACTED_PREVIEW_SAFE<\/code>/);
  for (const forbidden of ["RAW_PREVIEW_SHOULD_NOT_RENDER", "CONTENT_FALLBACK", "COPY_ONLY_SECRET"]) {
    assert.equal(coexist.includes(forbidden), false, `must not render ${forbidden}`);
  }
  assert.doesNotMatch(coexist, /<code[^>]*>true<\/code>/);

  const flagWithContent = renderOtlpSetupDrawerHtml({ snippets: [
    { id: "flag", title: "Flag", content: "NORMAL_CONTENT_LINE", redacted: true },
  ] }, { locale: "en-US" });
  assert.match(flagWithContent, /<code id="ov-snippet-code-flag" data-redacted="true">NORMAL_CONTENT_LINE<\/code>/);
  assert.doesNotMatch(flagWithContent, /<code[^>]*>true<\/code>/);

  const flagOnly = renderOtlpSetupDrawerHtml({ snippets: [
    { id: "flag_only", title: "Flag Only", redacted: true },
  ] }, { locale: "zh-CN" });
  assert.match(flagOnly, /未收到可用的 OTLP 配置片段/);
  assert.equal(flagOnly.includes("data-snippet-id"), false);
  assert.doesNotMatch(flagOnly, /<code[^>]*>true<\/code>/);

  // Secrets in whichever preview field wins are still redacted.
  const secret = renderOtlpSetupDrawerHtml({ snippets: [
    { id: "secret", redactedPreview: "OPENAI_API_KEY=sk-proj-abcdefghijklmnopqrstuvwx123456" },
  ] }, { locale: "zh-CN" });
  assert.equal(secret.includes("sk-proj-abcdefghijklmnopqrstuvwx123456"), false);
  assert.match(secret, /&lt;redacted-api-key&gt;/);
});

test("unsafe or invalid breakdown parts never produce verified conservation or success footnotes", () => {
  const n = Number.MAX_SAFE_INTEGER + 1;
  const broken = {
    totalTokens: n + 2,
    freshInputTokens: n,
    cachedInputTokens: 0,
    cacheWrite5mTokens: 0,
    cacheWrite1hTokens: 0,
    outputTokens: 2,
  };
  const sameBreakdown = {
    range: "today",
    globalExactTokens: broken,
    isExactConserved: true,
    byHarness: [{ harnessId: "codex_cli", displayName: "Codex CLI", exactTokens: broken }],
  };
  const share = projectHarnessShareBars(sameBreakdown);
  assert.equal(share.isExactConserved, false);
  assert.equal(share.conservationState, "unavailable");
  assert.equal(share.globalExact, null);
  assert.notEqual(share.totalExact, "2");
  const rows = projectHarnessPanelRows(sameBreakdown, { sources: [] });
  assert.equal(rows.length, 1);
  assert.equal(rows[0].todayExact, null);
  for (const locale of ["zh-CN", "en-US"]) {
    const html = renderHarnessBreakdownPanelHtml(sameBreakdown, { sources: [] }, { locale });
    assert.equal(html.includes('data-conserved="verified"'), false, locale);
    assert.doesNotMatch(html, /守恒已校验|Conservation verified/, locale);
    assert.doesNotMatch(html, /与全局精确总量严格一致|Matches verified global total/, locale);
    assert.doesNotMatch(html, /data-exact-total="2"/, locale);
  }

  const partial = {
    range: "today",
    globalExactTokens: bd(600),
    isExactConserved: true,
    byHarness: [
      { harnessId: "t3_code", exactTokens: bd(600) },
      { harnessId: "cursor", exactTokens: n },
    ],
  };
  const partialShare = projectHarnessShareBars(partial);
  assert.equal(partialShare.isExactConserved, false);
  assert.equal(partialShare.conservationState, "unavailable");
  assert.equal(partialShare.sumExact, "600");
  for (const locale of ["zh-CN", "en-US"]) {
    const html = renderHarnessBreakdownPanelHtml(partial, { sources: [] }, { locale });
    assert.match(html, /data-conserved="unavailable"/, locale);
    assert.equal(html.includes('data-conserved="verified"'), false, locale);
    assert.doesNotMatch(html, /守恒已校验|Conservation verified/, locale);
    assert.doesNotMatch(html, /与全局精确总量严格一致|Matches verified global total/, locale);
    const cursorRow = html.match(/<tr class="ov-harness-row" data-harness-id="cursor"[\s\S]*?<\/tr>/)?.[0] || "";
    assert.match(cursorRow, /<td class="ov-num" data-label="(?:今日精确|Today Exact)">—<\/td>/, locale);
  }

  // Complete lossless splits and legitimate zeros still verify.
  assert.equal(projectHarnessShareBars({
    range: "today",
    globalExactTokens: parts(0, 0, 0),
    byHarness: [{ harnessId: "codex_cli", exactTokens: parts(0, 0, 0) }],
  }).isExactConserved, true);
  assert.equal(projectHarnessShareBars({
    range: "today",
    globalExactTokens: parts(120, 30, 50),
    byHarness: [{ harnessId: "codex_cli", exactTokens: parts(120, 30, 50) }],
  }).isExactConserved, true);
  const invalidPart = projectHarnessShareBars({
    range: "today",
    globalExactTokens: { freshInputTokens: 600, cachedInputTokens: "oops" },
    byHarness: [{ harnessId: "codex_cli", exactTokens: 600 }],
  });
  assert.equal(invalidPart.isExactConserved, false);
  assert.notEqual(invalidPart.conservationState, "verified");
});

test("T4 harnesses resolved from snapshot keys, rows and source tiers never leak generic totals", () => {
  const overview = {
    range: "today",
    globalExactTokens: bd(600),
    isExactConserved: true,
    byHarness: [
      { harnessId: "t3_code", displayName: "T3 Code", exactTokens: bd(600) },
      { harnessId: "aider", displayName: "Aider", sourceTier: 40, estimatedTokens: bd(400), totalTokens: bd(400) },
    ],
    todayByHarness: { t3_code: 600, aider: { totalTokens: 400 } },
    last7dByHarness: { aider: { totalTokens: 800 } },
  };
  assert.equal(formatCompactHarnessStrip(overview), null);
  const rows = projectHarnessPanelRows(overview, { sources: [] });
  const aider = rows.find(row => row.harnessId === "aider");
  assert.equal(aider.todayExact, null);
  assert.equal(aider.weekExact, null);
  assert.equal(aider.estimated, "400");
  assert.equal(rows.find(row => row.harnessId === "t3_code").todayExact, "600");
  const share = projectHarnessShareBars(overview);
  assert.equal(share.isExactConserved, true);
  assert.equal(share.sumExact, "600");
  assert.deepEqual(share.bars.map(bar => bar.harnessId), ["t3_code"]);
  const html = renderHarnessBreakdownPanelHtml(overview, { sources: [] }, { locale: "zh-CN" });
  const aiderRow = html.match(/<tr class="ov-harness-row" data-harness-id="aider"[\s\S]*?<\/tr>/)?.[0] || "";
  assert.match(aiderRow, /<td class="ov-num" data-label="今日精确">—<\/td>/);
  assert.match(aiderRow, /<td class="ov-num" data-label="近 7 天">—<\/td>/);
  assert.match(aiderRow, /<span class="ov-est-value">400<\/span>/);

  const sources = { sources: [
    { harnessId: "t3_code", sourceTier: 30, installState: 2 },
    { harnessId: "cursor", installState: 2, sourceTier: 40 },
  ] };
  const overview2 = {
    range: "today",
    globalExactTokens: bd(600),
    isExactConserved: true,
    byHarness: [
      { harnessId: "t3_code", displayName: "T3 Code", exactTokens: bd(600) },
      { harnessId: "cursor", displayName: "Cursor", totalTokens: 400 },
    ],
  };
  assert.equal(formatCompactHarnessStrip(overview2, { sources: sources.sources }), null);
  assert.equal(formatCompactHarnessStrip({ ...overview2, sources: sources.sources }), null);
  const rows2 = projectHarnessPanelRows(overview2, sources);
  const cursor = rows2.find(row => row.harnessId === "cursor");
  assert.equal(cursor.tier, 40);
  assert.equal(cursor.todayExact, null);
  assert.equal(cursor.weekExact, null);
  const share2 = projectHarnessShareBars(overview2, { sources: sources.sources });
  assert.equal(share2.isExactConserved, true);
  assert.deepEqual(share2.bars.map(bar => bar.harnessId), ["t3_code"]);
  const html2 = renderHarnessBreakdownPanelHtml(overview2, sources, { locale: "zh-CN" });
  const cursorRow = html2.match(/<tr class="ov-harness-row" data-harness-id="cursor"[\s\S]*?<\/tr>/)?.[0] || "";
  assert.match(cursorRow, /<td class="ov-num" data-label="今日精确">—<\/td>/);

  // Generic totals keyed by a T4 id (default or source tier) never count.
  assert.equal(formatCompactHarnessStrip({ todayByHarness: { t3_code: 600, aider: 400 } }), null);
  assert.equal(formatCompactHarnessStrip(
    { todayByHarness: { t3_code: 600, cursor: 400 } },
    { sources: [{ harnessId: "cursor", sourceTier: 40, installState: 2 }] },
  ), null);

  // Explicit exact values on a T4 harness remain usable.
  assert.equal(
    formatCompactHarnessStrip({ todayByHarness: { t3_code: 600, aider: { exactTokens: 400, totalTokens: 999 } } }),
    "今日工具：T3 Code 60% · Aider 40%",
  );
});

test("row-level and nested overview install state stays synced across toggle, strip, shares and table", () => {
  const assertAllSurfaces = (payload, sources, label) => {
    const options = sources ? { sources } : undefined;
    assert.equal(shouldShowHarnessDimensionToggle(payload), false, `toggle ${label}`);
    assert.equal(formatCompactHarnessStrip(payload, options), null, `strip ${label}`);
    const share = projectHarnessShareBars(payload, options);
    assert.deepEqual(share.bars.map(bar => bar.harnessId), ["codex_cli"], `bars ${label}`);
    assert.equal(share.sumExact, "300", `sum ${label}`);
    assert.equal(share.isExactConserved, true, `conserved ${label}`);
    const rows = projectHarnessPanelRows(payload, sources ?? null);
    assert.deepEqual(rows.map(row => row.harnessId), ["codex_cli"], `rows ${label}`);
    assert.equal(rows[0].todayExact, "300", `today ${label}`);
    const html = renderHarnessBreakdownPanelHtml(payload, sources ?? null, { locale: "zh-CN" });
    assert.equal((html.match(/<tr class="ov-harness-row"/g) || []).length, 1, `html rows ${label}`);
    assert.match(html, /data-harness-id="codex_cli"/, label);
    assert.equal(html.includes('data-harness-id="cursor"'), false, `html cursor ${label}`);
  };

  const usageRows = [
    { harnessId: "codex_cli", displayName: "Codex CLI", exactTokens: bd(300) },
    { harnessId: "cursor", displayName: "Cursor", installState: 0, exactTokens: bd(999) },
  ];
  const rowAndMap = {
    range: "today",
    globalExactTokens: bd(300),
    isExactConserved: true,
    byHarness: usageRows,
    todayByHarness: { codex_cli: 300, cursor: 999 },
  };
  assertAllSurfaces(rowAndMap, null, "row marker + todayByHarness map");
  const withWeekSnapshot = {
    ...rowAndMap,
    last7dByHarness: { codex_cli: 700, cursor: 888 },
  };
  assertAllSurfaces(withWeekSnapshot, null, "row marker + last7dByHarness map");
  assert.equal(projectHarnessPanelRows(withWeekSnapshot, null)[0].weekExact, "700");

  const rowAndTodayArray = {
    range: "today",
    globalExactTokens: bd(300),
    isExactConserved: true,
    byHarness: usageRows,
    today: { byHarness: [
      { harnessId: "codex_cli", exactTokens: bd(300) },
      { harnessId: "cursor", exactTokens: bd(999) },
    ] },
  };
  assertAllSurfaces(rowAndTodayArray, null, "row marker + today.byHarness array");

  const nestedOverview = {
    overview: {
      range: "today",
      globalExactTokens: bd(300),
      isExactConserved: true,
      byHarness: [
        { harnessId: "codex_cli", displayName: "Codex CLI", exactTokens: bd(300) },
        { harnessId: "cursor", displayName: "Cursor", exactTokens: bd(999) },
      ],
      todayByHarness: { codex_cli: 300, cursor: 999 },
      sources: [{ harnessId: "cursor", displayName: "Cursor", installState: 0 }],
    },
  };
  assertAllSurfaces(nestedOverview, null, "nested overview sources");
  assertAllSurfaces(nestedOverview, { sources: nestedOverview.overview.sources }, "nested overview + explicit sources");

  // Another genuinely installed instance of the same harness is preserved.
  const multiInstance = {
    range: "today",
    globalExactTokens: bd(420),
    isExactConserved: true,
    todayByHarness: { codex_cli: 300, cursor: 120 },
    byHarness: [
      { harnessId: "codex_cli", exactTokens: bd(300) },
      { harnessId: "cursor", platformEnv: "windows", installState: 0, exactTokens: bd(0) },
      { harnessId: "cursor", platformEnv: "wsl", installState: 2, exactTokens: bd(120) },
    ],
  };
  assert.equal(shouldShowHarnessDimensionToggle(multiInstance), true);
  assert.equal(formatCompactHarnessStrip(multiInstance), "今日工具：Codex CLI 71.4% · Cursor 28.6%");
  const multiShare = projectHarnessShareBars(multiInstance);
  assert.deepEqual(multiShare.bars.map(bar => bar.harnessId), ["codex_cli", "cursor"]);
  assert.equal(multiShare.sumExact, "420");
  assert.equal(multiShare.isExactConserved, true);
  const multiRows = projectHarnessPanelRows(multiInstance, null);
  assert.deepEqual(multiRows.map(row => row.harnessId).sort(), ["codex_cli", "cursor"]);
  assert.equal(multiRows.find(row => row.harnessId === "cursor").todayExact, "120");
});

test("uninstalled source order never pollutes an installed T4 tier across strip, table and HTML", () => {
  const win = { harnessId: "cursor", platformEnv: "windows", installState: 0, sourceTier: 30 };
  const wsl = { harnessId: "cursor", platformEnv: "wsl", installState: 2, sourceTier: 40 };
  const payloadFor = sources => ({ overview: {
    range: "today",
    globalExactTokens: 600,
    sources,
    byHarness: [
      { harnessId: "t3_code", exactTokens: 600 },
      { harnessId: "cursor", totalTokens: 400 },
    ],
    todayByHarness: { t3_code: 600, cursor: { totalTokens: 400 } },
    last7dByHarness: { cursor: { totalTokens: 800 } },
  } });

  const snapshots = [];
  for (const [label, sources] of [["[win,wsl]", [win, wsl]], ["[wsl,win]", [wsl, win]], ["[wsl]", [wsl]]]) {
    const payload = payloadFor(sources);
    const toggle = shouldShowHarnessDimensionToggle(payload);
    assert.equal(toggle, true, label);
    const strip = formatCompactHarnessStrip(payload);
    assert.equal(strip, null, label);
    const share = projectHarnessShareBars(payload);
    assert.equal(share.sumExact, "600", label);
    assert.equal(share.totalExact, "600", label);
    assert.equal(share.conservationState, "verified", label);
    assert.deepEqual(share.bars.map(bar => bar.harnessId), ["t3_code"], label);
    const rows = projectHarnessPanelRows(payload, null);
    const cursor = rows.find(row => row.harnessId === "cursor");
    assert.equal(cursor.tier, 40, label);
    assert.equal(cursor.todayExact, null, label);
    assert.equal(cursor.weekExact, null, label);
    const html = renderHarnessBreakdownPanelHtml(payload, null, { locale: "zh-CN" });
    assert.match(html, /data-exact-total="600"/, label);
    assert.match(html, /data-conserved="verified"/, label);
    const cursorRow = html.match(/<tr class="ov-harness-row" data-harness-id="cursor"[\s\S]*?<\/tr>/)?.[0] || "";
    assert.match(cursorRow, /<td class="ov-num" data-label="今日精确">—<\/td>/, label);
    assert.match(cursorRow, /<td class="ov-num" data-label="近 7 天">—<\/td>/, label);
    assert.doesNotMatch(cursorRow, /400|800/, label);
    snapshots.push({
      toggle,
      strip,
      share: {
        sumExact: share.sumExact,
        totalExact: share.totalExact,
        conservationState: share.conservationState,
        bars: share.bars.map(bar => [bar.harnessId, bar.exactTokens, bar.percent]),
      },
      rows: rows.map(row => ({
        harnessId: row.harnessId, tier: row.tier, todayExact: row.todayExact, weekExact: row.weekExact,
      })),
      exactTotal: html.match(/data-exact-total="([^"]+)"/)?.[1],
      conserved: html.match(/data-conserved="([^"]+)"/)?.[1],
    });
  }
  assert.deepEqual(snapshots[0], snapshots[2]);
  assert.deepEqual(snapshots[1], snapshots[2]);

  // Two installed slots where one is T4 are also order-independent.
  for (const sources of [[win, wsl], [wsl, win]]) {
    const bothInstalled = payloadFor(sources.map(source => ({ ...source, installState: 2 })));
    assert.equal(formatCompactHarnessStrip(bothInstalled), null);
    const row = projectHarnessPanelRows(bothInstalled, null).find(item => item.harnessId === "cursor");
    assert.equal(row.tier, 40);
    assert.equal(row.todayExact, null);
    assert.equal(row.weekExact, null);
  }

  // Explicit exact values on a T4 harness remain usable.
  const explicit = payloadFor([win, wsl]);
  explicit.overview.globalExactTokens = 750;
  explicit.overview.byHarness[1] = { harnessId: "cursor", exactTokens: 150 };
  explicit.overview.todayByHarness = { t3_code: 600, cursor: { exactTokens: 150, totalTokens: 999 } };
  assert.equal(formatCompactHarnessStrip(explicit), "今日工具：T3 Code 80% · Cursor 20%");
  const explicitShare = projectHarnessShareBars(explicit);
  assert.equal(explicitShare.sumExact, "750");
  assert.equal(explicitShare.conservationState, "verified");
  const explicitRows = projectHarnessPanelRows(explicit, null);
  assert.equal(explicitRows.find(row => row.harnessId === "cursor").todayExact, "150");
  const explicitHtml = renderHarnessBreakdownPanelHtml(explicit, null, { locale: "zh-CN" });
  const explicitCursorRow = explicitHtml.match(/<tr class="ov-harness-row" data-harness-id="cursor"[\s\S]*?<\/tr>/)?.[0] || "";
  assert.match(explicitCursorRow, /<td class="ov-num" data-label="今日精确">150<\/td>/);
  assert.doesNotMatch(explicitCursorRow, /999/);
});

test("installed WSL usage row survives an uninstalled Windows source across all four surfaces", () => {
  const win = { harnessId: "cursor", platformEnv: "windows", installState: 0, sourceTier: 30 };
  const payload = { overview: {
    range: "today",
    globalExactTokens: 420,
    sources: [win],
    byHarness: [
      { harnessId: "codex_cli", exactTokens: 300 },
      { harnessId: "cursor", platformEnv: "wsl", installState: 2, exactTokens: 120 },
    ],
    todayByHarness: { codex_cli: 300, cursor: 120 },
  } };

  assert.equal(shouldShowHarnessDimensionToggle(payload), true);
  assert.equal(formatCompactHarnessStrip(payload), "今日工具：Codex CLI 71.4% · Cursor 28.6%");
  const share = projectHarnessShareBars(payload);
  assert.deepEqual(
    share.bars.map(bar => [bar.harnessId, bar.exactTokens]),
    [["codex_cli", "300"], ["cursor", "120"]],
  );
  assert.equal(share.sumExact, "420");
  assert.equal(share.conservationState, "verified");
  const rows = projectHarnessPanelRows(payload, null);
  assert.deepEqual(
    rows.map(row => [row.harnessId, row.todayExact]).sort(),
    [["codex_cli", "300"], ["cursor", "120"]],
  );
  const cursor = rows.find(row => row.harnessId === "cursor");
  assert.ok(cursor.envs.some(env => env.kind === "wsl"));
  assert.equal(cursor.health, "active");
  const html = renderHarnessBreakdownPanelHtml(payload, null, { locale: "zh-CN" });
  assert.match(html, /data-exact-total="420"/);
  assert.match(html, /data-conserved="verified"/);
  assert.match(html, /data-harness-count="2">2 个工具/);
  const cursorRow = html.match(/<tr class="ov-harness-row" data-harness-id="cursor"[\s\S]*?<\/tr>/)?.[0] || "";
  assert.match(cursorRow, /<td class="ov-num" data-label="今日精确">120<\/td>/);
  assert.match(cursorRow, /data-env="wsl"/);
  assert.match(html, /<b class="ov-harnesses-legend-val">120<\/b>/);

  // Merged payload shape (`{ ...overview, sources }`) behaves identically.
  const merged = { ...payload.overview };
  assert.equal(shouldShowHarnessDimensionToggle(merged), true);
  assert.equal(formatCompactHarnessStrip(merged), "今日工具：Codex CLI 71.4% · Cursor 28.6%");
  const mergedShare = projectHarnessShareBars(merged);
  assert.deepEqual(
    mergedShare.bars.map(bar => [bar.harnessId, bar.exactTokens]),
    [["codex_cli", "300"], ["cursor", "120"]],
  );
  assert.equal(mergedShare.sumExact, "420");
  assert.equal(mergedShare.conservationState, "verified");
  const mergedRows = projectHarnessPanelRows(merged, null);
  assert.deepEqual(
    mergedRows.map(row => [row.harnessId, row.todayExact]).sort(),
    [["codex_cli", "300"], ["cursor", "120"]],
  );
  const mergedHtml = renderHarnessBreakdownPanelHtml(merged, null, { locale: "zh-CN" });
  assert.match(mergedHtml, /data-exact-total="420"/);
  const mergedCursorRow = mergedHtml.match(/<tr class="ov-harness-row" data-harness-id="cursor"[\s\S]*?<\/tr>/)?.[0] || "";
  assert.match(mergedCursorRow, /<td class="ov-num" data-label="今日精确">120<\/td>/);

  // Separate sources argument behaves identically as well.
  const sourceOnly = { sources: [win] };
  assert.equal(formatCompactHarnessStrip(payload, sourceOnly), "今日工具：Codex CLI 71.4% · Cursor 28.6%");
  assert.deepEqual(
    projectHarnessShareBars(payload, sourceOnly).bars.map(bar => [bar.harnessId, bar.exactTokens]),
    [["codex_cli", "300"], ["cursor", "120"]],
  );
  assert.deepEqual(
    projectHarnessPanelRows(payload, sourceOnly).map(row => [row.harnessId, row.todayExact]).sort(),
    [["codex_cli", "300"], ["cursor", "120"]],
  );
  const sourceOnlyHtml = renderHarnessBreakdownPanelHtml(payload, sourceOnly, { locale: "zh-CN" });
  const sourceOnlyCursorRow = sourceOnlyHtml.match(/<tr class="ov-harness-row" data-harness-id="cursor"[\s\S]*?<\/tr>/)?.[0] || "";
  assert.match(sourceOnlyCursorRow, /<td class="ov-num" data-label="今日精确">120<\/td>/);
});

test("unsafe totalTokens rebuilds from complete lossless parts and rejects incomplete or unsafe splits", () => {
  const parsed = JSON.parse('{"totalTokens":9007199254740993,"freshInputTokens":9007199254740991,"cachedInputTokens":0,"cacheWrite5mTokens":0,"cacheWrite1hTokens":0,"outputTokens":2}');
  assert.equal(parsed.totalTokens, 9007199254740992);
  const overview = {
    range: "today",
    globalExactTokens: parsed,
    isExactConserved: true,
    byHarness: [{ harnessId: "codex_cli", displayName: "Codex CLI", exactTokens: parsed }],
  };
  const share = projectHarnessShareBars(overview);
  assert.equal(share.globalExact, "9007199254740993");
  assert.equal(share.sumExact, "9007199254740993");
  assert.equal(share.totalExact, "9007199254740993");
  assert.equal(share.conservationState, "verified");
  assert.equal(share.isExactConserved, true);
  assert.equal(share.bars[0].exactTokens, "9007199254740993");
  const rows = projectHarnessPanelRows(overview, { sources: [] });
  assert.equal(rows.length, 1);
  assert.equal(rows[0].todayExact, "9007199254740993");
  for (const locale of ["zh-CN", "en-US"]) {
    const html = renderHarnessBreakdownPanelHtml(overview, { sources: [] }, { locale });
    assert.match(html, /data-exact-total="9007199254740993"/, locale);
    assert.match(html, /data-conserved="verified"/, locale);
    assert.match(html, /9,007,199,254,740,993/, locale);
    assert.doesNotMatch(html, /9,007,199,254,740,992/, locale);
    assert.match(html, /守恒已校验|Conservation verified/, locale);
  }

  // The compact strip also benefits from the full-parts reconstruction.
  const paired = {
    range: "today",
    globalExactTokens: "18014398509481986",
    byHarness: [
      { harnessId: "codex_cli", exactTokens: parsed },
      { harnessId: "cursor", exactTokens: parsed },
    ],
  };
  assert.equal(formatCompactHarnessStrip(paired), "今日工具：Codex CLI 50% · Cursor 50%");
  const pairedShare = projectHarnessShareBars(paired);
  assert.equal(pairedShare.sumExact, "18014398509481986");
  assert.equal(pairedShare.conservationState, "verified");

  // Removing only the unsafe total still yields the exact five-part sum.
  const { totalTokens: _omitted, ...withoutTotal } = parsed;
  assert.equal(projectHarnessShareBars({
    range: "today",
    globalExactTokens: withoutTotal,
    byHarness: [{ harnessId: "codex_cli", exactTokens: withoutTotal }],
  }).isExactConserved, true);

  const fullUnsafeTotal = {
    totalTokens: 9007199254740992,
    freshInputTokens: 9007199254740991,
    cachedInputTokens: 0,
    cacheWrite5mTokens: 0,
    cacheWrite1hTokens: 0,
    outputTokens: 2,
  };
  const rejected = [];
  for (const key of ["freshInputTokens", "cachedInputTokens", "cacheWrite5mTokens", "cacheWrite1hTokens", "outputTokens"]) {
    const missing = { ...fullUnsafeTotal };
    delete missing[key];
    rejected.push([`missing ${key}`, missing]);
  }
  rejected.push(
    ["unsafe fresh part", { ...fullUnsafeTotal, freshInputTokens: 9007199254740992 }],
    ["unsafe output part", { ...fullUnsafeTotal, totalTokens: 9007199254740994, outputTokens: 9007199254740993 }],
    ["invalid string part", { ...fullUnsafeTotal, outputTokens: "2x" }],
    ["negative part", { ...fullUnsafeTotal, outputTokens: -2 }],
    ["null part", { ...fullUnsafeTotal, outputTokens: null }],
  );
  for (const [label, breakdown] of rejected) {
    const badOverview = {
      range: "today",
      globalExactTokens: breakdown,
      isExactConserved: true,
      byHarness: [{ harnessId: "codex_cli", displayName: "Codex CLI", exactTokens: breakdown }],
    };
    const badShare = projectHarnessShareBars(badOverview);
    assert.equal(badShare.globalExact, null, label);
    assert.equal(badShare.conservationState, "unavailable", label);
    assert.equal(badShare.isExactConserved, false, label);
    assert.equal(badShare.bars.length, 0, label);
    const badRows = projectHarnessPanelRows(badOverview, { sources: [] });
    assert.equal(badRows[0].todayExact, null, label);
    for (const locale of ["zh-CN", "en-US"]) {
      const html = renderHarnessBreakdownPanelHtml(badOverview, { sources: [] }, { locale });
      assert.equal(html.includes('data-conserved="verified"'), false, label);
      assert.doesNotMatch(html, /守恒已校验|Conservation verified/, label);
      assert.doesNotMatch(html, /与全局精确总量严格一致|Matches verified global total/, label);
    }
  }
});

test("nested object breakdown parts are rejected while top-level breakdowns stay supported", () => {
  const parsed = JSON.parse('{"totalTokens":9007199254740993,"freshInputTokens":9007199254740991,"cachedInputTokens":0,"cacheWrite5mTokens":0,"cacheWrite1hTokens":0,"outputTokens":2}');
  const partKeys = ["freshInputTokens", "cachedInputTokens", "cacheWrite5mTokens", "cacheWrite1hTokens", "outputTokens"];

  // Top-level breakdown objects still rebuild the exact count from five parts.
  const valid = projectHarnessShareBars({
    range: "today",
    globalExactTokens: parsed,
    isExactConserved: true,
    byHarness: [{ harnessId: "codex_cli", displayName: "Codex CLI", exactTokens: parsed }],
  });
  assert.equal(valid.conservationState, "verified");
  assert.equal(valid.globalExact, "9007199254740993");
  assert.equal(valid.sumExact, "9007199254740993");

  for (const partKey of partKeys) {
    for (const nested of [{ totalTokens: parsed[partKey] }, { tokens: parsed[partKey] }]) {
      const broken = { ...parsed, [partKey]: nested };
      const payload = {
        range: "today",
        globalExactTokens: broken,
        isExactConserved: true,
        byHarness: [{ harnessId: "codex_cli", displayName: "Codex CLI", exactTokens: broken }],
      };
      const share = projectHarnessShareBars(payload);
      assert.equal(share.conservationState, "unavailable", `${partKey} ${JSON.stringify(nested)}`);
      assert.equal(share.isExactConserved, false);
      assert.equal(share.globalExact, null);
      assert.equal(share.sumExact, "0");
      assert.equal(share.bars.length, 0);
      const rows = projectHarnessPanelRows(payload, { sources: [] });
      assert.equal(rows[0].todayExact, null);
      for (const locale of ["zh-CN", "en-US"]) {
        const html = renderHarnessBreakdownPanelHtml(payload, { sources: [] }, { locale });
        assert.equal(html.includes('data-conserved="verified"'), false);
        assert.doesNotMatch(html, /守恒已校验|Conservation verified/);
        assert.doesNotMatch(html, /与全局精确总量严格一致|Matches verified global total/);
      }
    }
  }

  // A single nested object part (global stays a valid lossless string) must
  // veto conservation instead of matching the global.
  for (const partKey of partKeys) {
    const broken = { ...parsed, [partKey]: { totalTokens: parsed[partKey] } };
    const share = projectHarnessShareBars({
      range: "today",
      globalExactTokens: "9007199254740993",
      byHarness: [{ harnessId: "codex_cli", exactTokens: broken }],
    });
    assert.equal(share.conservationState, "unavailable", partKey);
    assert.equal(share.isExactConserved, false);
  }
});

test("corrupted breakdown rows report unavailable instead of mismatch and bare unsafe Numbers stay mismatches", () => {
  const parsed = JSON.parse('{"totalTokens":9007199254740993,"freshInputTokens":9007199254740991,"cachedInputTokens":0,"cacheWrite5mTokens":0,"cacheWrite1hTokens":0,"outputTokens":2}');
  const base = outputTokens => ({
    range: "today",
    globalExactTokens: "9007199254740993",
    byHarness: [{ harnessId: "codex_cli", displayName: "Codex CLI", exactTokens: { ...parsed, outputTokens } }],
  });
  const valid = projectHarnessShareBars(base(2));
  assert.equal(valid.conservationState, "verified");
  assert.equal(valid.sumExact, "9007199254740993");

  const missingOutput = { ...parsed };
  delete missingOutput.outputTokens;
  const corruptCases = [
    ["missing output part", missingOutput],
    ["null output part", { ...parsed, outputTokens: null }],
    ["negative output part", { ...parsed, outputTokens: -2 }],
    ["unsafe output part", { ...parsed, outputTokens: 9007199254740992 }],
    ["invalid string output part", { ...parsed, outputTokens: "2x" }],
    ["nested object output part", { ...parsed, outputTokens: { totalTokens: 2 } }],
  ];
  for (const partKey of ["freshInputTokens", "cachedInputTokens", "cacheWrite5mTokens", "cacheWrite1hTokens", "outputTokens"]) {
    const omitted = { ...parsed };
    delete omitted[partKey];
    corruptCases.push(
      [`delete ${partKey}`, omitted],
      [`null ${partKey}`, { ...parsed, [partKey]: null }],
      [`negative ${partKey}`, { ...parsed, [partKey]: -1 }],
      [`unsafe ${partKey}`, { ...parsed, [partKey]: 9007199254740992 }],
      [`invalid ${partKey}`, { ...parsed, [partKey]: "oops" }],
    );
  }

  for (const [label, breakdown] of corruptCases) {
    const payload = {
      range: "today",
      globalExactTokens: "9007199254740993",
      byHarness: [{ harnessId: "codex_cli", displayName: "Codex CLI", exactTokens: breakdown }],
    };
    const share = projectHarnessShareBars(payload);
    assert.equal(share.conservationState, "unavailable", label);
    assert.notEqual(share.conservationState, "mismatch", label);
    assert.equal(share.isExactConserved, false, label);
    assert.equal(share.sumExact, "0", label);
    for (const locale of ["zh-CN", "en-US"]) {
      const html = renderHarnessBreakdownPanelHtml(payload, { sources: [] }, { locale });
      assert.match(html, /data-conserved="unavailable"/, `${label} ${locale}`);
      assert.doesNotMatch(html, /data-conserved="mismatch"/, `${label} ${locale}`);
      assert.doesNotMatch(html, /不一致|does not match the global exact total/, `${label} ${locale}`);
    }
  }

  // Existing contract: a bare unsafe Number exactTokens row (not a breakdown
  // object) is excluded from the sum and still reports a numeric mismatch.
  const bareOverview = {
    range: "today",
    globalExactTokens: "9007199254740992",
    byHarness: [{ harnessId: "t3_code", exactTokens: 9007199254740992 }],
  };
  const bareUnsafeRow = projectHarnessShareBars(bareOverview);
  assert.equal(bareUnsafeRow.sumExact, "0");
  assert.equal(bareUnsafeRow.conservationState, "mismatch");
  assert.equal(bareUnsafeRow.isExactConserved, false);
  const bareHtml = renderHarnessBreakdownPanelHtml(bareOverview, { sources: [] }, { locale: "en-US" });
  assert.match(bareHtml, /data-conserved="mismatch"/);
  assert.match(bareHtml, /does not match the global exact total/);
});

test("dictionary snapshots keep complete breakdown objects and rebuild unsafe totals", () => {
  const parsed = JSON.parse('{"totalTokens":9007199254740993,"freshInputTokens":9007199254740991,"cachedInputTokens":0,"cacheWrite5mTokens":0,"cacheWrite1hTokens":0,"outputTokens":2}');
  const payload = {
    range: "today",
    globalExactTokens: "9007199254740993",
    byHarness: [{ harnessId: "codex_cli", displayName: "Codex CLI", exactTokens: { ...parsed, outputTokens: 2 } }],
    todayByHarness: { codex_cli: parsed },
    last7dByHarness: { codex_cli: parsed },
  };
  const share = projectHarnessShareBars(payload);
  assert.equal(share.conservationState, "verified");
  assert.equal(share.sumExact, "9007199254740993");

  const rows = projectHarnessPanelRows(payload, { sources: [] });
  assert.equal(rows.length, 1);
  assert.equal(rows[0].harnessId, "codex_cli");
  assert.equal(rows[0].todayExact, "9007199254740993");
  assert.equal(rows[0].weekExact, "9007199254740993");

  for (const locale of ["zh-CN", "en-US"]) {
    const html = renderHarnessBreakdownPanelHtml(payload, { sources: [] }, { locale });
    const row = html.match(/<tr class="ov-harness-row" data-harness-id="codex_cli"[\s\S]*?<\/tr>/)?.[0] || "";
    assert.match(row, /<td class="ov-num" data-label="(?:今日精确|Today Exact)">9,007,199,254,740,993<\/td>/, locale);
    assert.match(row, /<td class="ov-num" data-label="(?:近 7 天|Last 7 Days)">9,007,199,254,740,993<\/td>/, locale);
    assert.equal(row.includes("9,007,199,254,740,992"), false, locale);
  }

  // Removing only the unsafe total still rebuilds the snapshot from its parts.
  const { totalTokens: _omitted, ...withoutTotal } = parsed;
  const noTotalRows = projectHarnessPanelRows({
    ...payload,
    todayByHarness: { codex_cli: withoutTotal },
    last7dByHarness: { codex_cli: withoutTotal },
  }, { sources: [] });
  assert.equal(noTotalRows[0].todayExact, "9007199254740993");
  assert.equal(noTotalRows[0].weekExact, "9007199254740993");

  // The compact strip reads the same breakdown objects.
  assert.equal(formatCompactHarnessStrip(payload), null);
  const balancedPayload = {
    ...payload,
    todayByHarness: { codex_cli: parsed, cursor: parsed },
  };
  assert.equal(formatCompactHarnessStrip(balancedPayload), "今日工具：Codex CLI 50% · Cursor 50%");
  assert.equal(
    formatCompactHarnessStrip(balancedPayload, { locale: "en-US" }),
    "Today by harness: Codex CLI 50% · Cursor 50%",
  );
});

test("installed dual-source T3+T4 accepts exact scalar week snapshots but blocks T4 totals", () => {
  const win = { harnessId: "cursor", displayName: "Cursor", platformEnv: "windows", installState: 2, sourceTier: 30 };
  const wsl = { harnessId: "cursor", displayName: "Cursor", platformEnv: "wsl", wslDistro: "Ubuntu-24.04", installState: 2, sourceTier: 40 };
  const cursorRow = () => ({ harnessId: "cursor", displayName: "Cursor", sourceTier: 30, exactTokens: 150, estimatedTokens: 400 });
  const payloadFor = (sources, last7d) => ({ overview: {
    range: "today",
    globalExactTokens: 750,
    isExactConserved: true,
    sources,
    byHarness: [
      { harnessId: "t3_code", displayName: "T3 Code", exactTokens: 600 },
      cursorRow(),
    ],
    today: { byHarness: [
      { harnessId: "t3_code", displayName: "T3 Code", exactTokens: 600 },
      cursorRow(),
    ] },
    last7dByHarness: last7d,
  } });

  const snapshots = [];
  for (const sources of [[win, wsl], [wsl, win]]) {
    for (const [label, last7d, expectedWeek] of [
      ["scalar number", { cursor: 350 }, "350"],
      ["scalar string", { cursor: "350" }, "350"],
      ["explicit exact", { cursor: { exactTokens: 350 } }, "350"],
      ["generic total", { cursor: { totalTokens: 800 } }, null],
      ["explicit estimated", { cursor: { estimatedTokens: 800 } }, null],
    ]) {
      const payload = payloadFor(sources, last7d);
      assert.equal(formatCompactHarnessStrip(payload), "今日工具：T3 Code 80% · Cursor 20%", label);
      assert.equal(formatCompactHarnessStrip(payload.overview, { sources }), "今日工具：T3 Code 80% · Cursor 20%", label);
      const share = projectHarnessShareBars(payload);
      assert.equal(share.sumExact, "750", label);
      assert.equal(share.conservationState, "verified", label);
      const rows = projectHarnessPanelRows(payload, null);
      const t3 = rows.find(row => row.harnessId === "t3_code");
      const cursor = rows.find(row => row.harnessId === "cursor");
      assert.equal(t3.todayExact, "600", label);
      assert.equal(cursor.todayExact, "150", label);
      assert.equal(cursor.estimated, "400", label);
      assert.equal(cursor.weekExact, expectedWeek, label);
      for (const locale of ["zh-CN", "en-US"]) {
        const html = renderHarnessBreakdownPanelHtml(payload, null, { locale });
        assert.match(html, /data-exact-total="750"/, `${label} ${locale}`);
        assert.match(html, /data-conserved="verified"/, `${label} ${locale}`);
        const htmlCursorRow = html.match(/<tr class="ov-harness-row" data-harness-id="cursor"[\s\S]*?<\/tr>/)?.[0] || "";
        assert.match(htmlCursorRow, /<td class="ov-num" data-label="(?:今日精确|Today Exact)">150<\/td>/, `${label} ${locale}`);
        assert.match(htmlCursorRow, /<span class="ov-est-value">400<\/span>/, `${label} ${locale}`);
        if (expectedWeek === null) {
          assert.match(htmlCursorRow, /<td class="ov-num" data-label="(?:近 7 天|Last 7 Days)">—<\/td>/, `${label} ${locale}`);
          assert.equal(htmlCursorRow.includes("800"), false, `${label} ${locale}`);
        } else {
          assert.match(htmlCursorRow, /<td class="ov-num" data-label="(?:近 7 天|Last 7 Days)">350<\/td>/, `${label} ${locale}`);
        }
      }
      snapshots.push({
        label,
        strip: formatCompactHarnessStrip(payload),
        share: [share.sumExact, share.totalExact, share.conservationState, share.bars.map(bar => [bar.harnessId, bar.exactTokens, bar.percent])],
        rows: rows.map(row => [row.harnessId, row.tier, row.todayExact, row.weekExact, row.estimated]),
      });
    }
  }
  const half = snapshots.length / 2;
  for (let i = 0; i < half; i++) {
    assert.deepEqual(snapshots[i], snapshots[i + half], snapshots[i].label);
  }

  // Dual-source scalar todayByHarness also survives when no row-derived today exists.
  const scalarTodayPayload = payloadFor([win, wsl], { cursor: 350 });
  delete scalarTodayPayload.overview.today;
  scalarTodayPayload.overview.todayByHarness = { t3_code: 600, cursor: 150 };
  assert.equal(formatCompactHarnessStrip(scalarTodayPayload), "今日工具：T3 Code 80% · Cursor 20%");
  const scalarTodayRows = projectHarnessPanelRows(scalarTodayPayload, null);
  assert.equal(scalarTodayRows.find(row => row.harnessId === "cursor").todayExact, "150");
  assert.equal(scalarTodayRows.find(row => row.harnessId === "cursor").weekExact, "350");

  // Only T4 installed, or uninstalled T3 + installed T4: no installed exact
  // source exists, so scalar snapshots and generic totals never become exact.
  const t4Only = { harnessId: "cursor", displayName: "Cursor", platformEnv: "wsl", installState: 2, sourceTier: 40 };
  const winOff = { harnessId: "cursor", displayName: "Cursor", platformEnv: "windows", installState: 0, sourceTier: 30 };
  for (const sources of [[t4Only], [winOff, t4Only], [t4Only, winOff]]) {
    for (const snapshot of [{ t3_code: 600, cursor: 400 }, { t3_code: 600, cursor: { totalTokens: 400 } }]) {
      const overview = {
        range: "today",
        globalExactTokens: 600,
        isExactConserved: true,
        sources,
        byHarness: [
          { harnessId: "t3_code", exactTokens: 600 },
          { harnessId: "cursor", totalTokens: 400 },
        ],
        todayByHarness: snapshot,
        last7dByHarness: { cursor: 800 },
      };
      assert.equal(formatCompactHarnessStrip({ overview }), null, JSON.stringify(sources));
      const rows = projectHarnessPanelRows({ overview }, null);
      const cursor = rows.find(row => row.harnessId === "cursor");
      assert.equal(cursor.todayExact, null, JSON.stringify(sources));
      assert.equal(cursor.weekExact, null, JSON.stringify(sources));
      const html = renderHarnessBreakdownPanelHtml({ overview }, null, { locale: "zh-CN" });
      const htmlCursorRow = html.match(/<tr class="ov-harness-row" data-harness-id="cursor"[\s\S]*?<\/tr>/)?.[0] || "";
      assert.match(htmlCursorRow, /<td class="ov-num" data-label="今日精确">—<\/td>/, JSON.stringify(sources));
      assert.match(htmlCursorRow, /<td class="ov-num" data-label="近 7 天">—<\/td>/, JSON.stringify(sources));
    }
  }
});

test("OTLP preview never reads copyText getters for lists, single objects or dictionaries", () => {
  const makeSnippet = () => {
    let reads = 0;
    const snippet = {
      id: "codex_cli",
      redacted: true,
      get copyText() { reads++; return "COPY_ONLY"; },
    };
    return { snippet, reads: () => reads };
  };

  let probe = makeSnippet();
  let html = renderOtlpSetupDrawerHtml([probe.snippet], { locale: "zh-CN" });
  assert.equal(probe.reads(), 0, "array form");
  assert.equal(html.includes("COPY_ONLY"), false);

  probe = makeSnippet();
  html = renderOtlpSetupDrawerHtml(probe.snippet, { locale: "zh-CN" });
  assert.equal(probe.reads(), 0, "single object form");
  assert.equal(html.includes("COPY_ONLY"), false);

  probe = makeSnippet();
  html = renderOtlpSetupDrawerHtml({ snippets: { codex_cli: probe.snippet } }, { locale: "zh-CN" });
  assert.equal(probe.reads(), 0, "dictionary form");
  assert.equal(html.includes("COPY_ONLY"), false);

  let previewReads = 0;
  const withPreview = {
    id: "codex_cli",
    redactedPreview: "SAFE_PREVIEW",
    get copyText() { previewReads++; return "COPY_ONLY"; },
    get copy_text() { previewReads++; return "COPY_ONLY_UNDERSCORE"; },
  };
  html = renderOtlpSetupDrawerHtml({ snippets: { codex_cli: withPreview } }, { locale: "zh-CN" });
  assert.equal(previewReads, 0, "dictionary with redactedPreview");
  assert.match(html, /SAFE_PREVIEW/);
  assert.equal(html.includes("COPY_ONLY"), false);

  let singleReads = 0;
  const singleWithPreview = {
    redactedPreview: "SINGLE_SAFE",
    get copyText() { singleReads++; return "COPY_ONLY"; },
  };
  html = renderOtlpSetupDrawerHtml(singleWithPreview, { locale: "zh-CN" });
  assert.equal(singleReads, 0, "single object with redactedPreview");
  assert.match(html, /SINGLE_SAFE/);
  assert.equal(html.includes("COPY_ONLY"), false);
});

// ---------------------------------------------------------------------------
// CSS theme tokens and structure
// ---------------------------------------------------------------------------

function stripCssComments(text) {
  return text.replace(/\/\*[\s\S]*?\*\//g, "");
}

function checkBalanced(text) {
  const clean = stripCssComments(text);
  const stack = [];
  const pairs = { "{": "}", "(": ")", "[": "]" };
  const closers = new Set(["}", ")", "]"]);
  let quote = null;
  for (let i = 0; i < clean.length; i++) {
    const ch = clean[i];
    if (quote) {
      if (ch === "\\") { i++; continue; }
      if (ch === quote) quote = null;
      continue;
    }
    if (ch === '"' || ch === "'") { quote = ch; continue; }
    if (pairs[ch]) stack.push(pairs[ch]);
    else if (closers.has(ch)) {
      if (stack.pop() !== ch) return false;
    }
  }
  return quote === null && stack.length === 0;
}

function parseCssRules(text) {
  const clean = stripCssComments(text);
  const rules = [];
  const stack = [];
  let buffer = "";
  for (let i = 0; i < clean.length; i++) {
    const ch = clean[i];
    if (ch === "{") {
      stack.push(buffer.trim());
      buffer = "";
    } else if (ch === "}") {
      const body = buffer;
      const selector = stack.pop();
      if (selector !== undefined && !selector.startsWith("@")) rules.push({ selector, body });
      buffer = "";
    } else {
      buffer += ch;
    }
  }
  return rules;
}

function parseDeclarations(body) {
  const declarations = new Map();
  for (const part of body.split(";")) {
    const colon = part.indexOf(":");
    if (colon < 0) continue;
    const name = part.slice(0, colon).trim();
    const value = part.slice(colon + 1).trim();
    if (name) declarations.set(name, value);
  }
  return declarations;
}

function collectVars(rules, selectorMatcher) {
  const vars = new Map();
  for (const rule of rules) {
    const selectors = rule.selector.split(",").map(item => item.trim());
    if (!selectors.some(selectorMatcher)) continue;
    for (const [name, value] of parseDeclarations(rule.body)) {
      if (name.startsWith("--")) vars.set(name, value);
    }
  }
  return vars;
}

function parseHexColor(value) {
  let hex = String(value ?? "").trim().replace(/^#/, "");
  if (hex.length === 3) hex = [...hex].map(ch => ch + ch).join("");
  if (!/^[0-9a-f]{6}$/i.test(hex)) return null;
  return [0, 2, 4].map(index => parseInt(hex.slice(index, index + 2), 16));
}

function relativeLuminance(rgb) {
  const [r, g, b] = rgb.map(channel => {
    const value = channel / 255;
    return value <= 0.03928 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrastRatio(foreground, background) {
  const a = relativeLuminance(foreground);
  const b = relativeLuminance(background);
  const lighter = Math.max(a, b);
  const darker = Math.min(a, b);
  return (lighter + 0.05) / (darker + 0.05);
}

test("CSS defines nine --harness-* tokens for five themes with balanced syntax and AA contrast", () => {
  assert.equal(checkBalanced(panelCss), true, "harnesses-panel.css braces/parens/brackets must balance");
  assert.equal(checkBalanced(themeCss), true, "styles.css sanity check");
  assert.equal(panelCss.includes("!important"), false, "no !important pollution");
  assert.equal(panelCss.includes("@import"), false, "no remote @import");

  const harnessVars = [
    "--harness-t3", "--harness-codex", "--harness-claude", "--harness-opencode",
    "--harness-cursor", "--harness-cline", "--harness-gemini", "--harness-aider", "--harness-otlp",
  ];
  const panelRules = parseCssRules(panelCss);
  const themeRules = parseCssRules(themeCss);
  const themeSurfaces = {
    graphite: ":root",
    midnight: ':root[data-theme="midnight"]',
    light: ':root[data-theme="light"]',
    colorblind: ':root[data-theme="colorblind"]',
    "high-contrast": ':root[data-theme="high-contrast"]',
  };

  for (const [theme, surfaceSelector] of Object.entries(themeSurfaces)) {
    const themeMatcher = theme === "graphite"
      ? selector => selector === ":root" || selector === ':root[data-theme="graphite"]'
      : selector => selector === surfaceSelector;
    const harnessPalette = collectVars(panelRules, themeMatcher);

    const surfaceVars = collectVars(themeRules, selector => selector === surfaceSelector);
    const bg = parseHexColor(surfaceVars.get("--bg"));
    const card = parseHexColor(surfaceVars.get("--card-solid"));
    assert.ok(bg, `${theme} --bg must be readable from styles.css`);
    assert.ok(card, `${theme} --card-solid must be readable from styles.css`);

    for (const token of harnessVars) {
      const value = harnessPalette.get(token);
      assert.ok(value, `${theme} must define ${token}`);
      const rgb = parseHexColor(value);
      assert.ok(rgb, `${theme} ${token} must be a hex colour, got ${value}`);
      const againstBg = contrastRatio(rgb, bg);
      const againstCard = contrastRatio(rgb, card);
      assert.ok(againstBg >= 4.5, `${theme} ${token} contrast vs --bg is ${againstBg.toFixed(2)}`);
      assert.ok(againstCard >= 4.5, `${theme} ${token} contrast vs --card-solid is ${againstCard.toFixed(2)}`);
    }
  }
  // The explicit graphite selector exists in addition to the base :root block.
  const graphiteOnly = collectVars(panelRules, selector => selector === ':root[data-theme="graphite"]');
  for (const token of harnessVars) {
    assert.ok(graphiteOnly.get(token), `graphite override block must define ${token}`);
  }

  // Required component and responsive selectors.
  for (const needle of [
    ".ov-harnesses",
    ".ov-harnesses-bar",
    ".ov-tier-t1",
    ".ov-tier-t4",
    ".ov-harnesses-table",
    ".ov-otlp-drawer",
    ".ov-snippet",
    ".ov-snippet-copy",
    "@media (max-width: 780px)",
    "@media (max-width: 560px)",
    ":focus-visible",
  ]) {
    assert.ok(panelCss.includes(needle), `harnesses-panel.css must contain ${needle}`);
  }
  assert.match(panelCss, /--harness-t3:/);
  assert.match(panelCss, /\.ov-harnesses-table-wrap\s*\{[^}]*overflow-x:\s*auto/);
});

// ---------------------------------------------------------------------------
// Fix-4 (REVIEW-3) P1-2(a): unregistered today/7d rows & shared toggle rule
// ---------------------------------------------------------------------------

test("Fix-4 P1-2(a): yesterday retains unregistered today/7d rows, keeps range total 0, preserves WSL and shares toggle eligibility", () => {
  const yesterdayUnregistered = {
    range: "yesterday",
    tz: "UTC",
    activeHarnessCount: 2,
    globalExactTokens: bd(0),
    visibleExactTokens: bd(0),
    isExactConserved: true,
    byHarness: [],
    byBillingProvider: [],
    today: {
      byHarness: [
        { harnessId: "cursor", displayName: "Cursor", sourceTier: 30, eventCount: 1, exactTokens: bd(17) },
        { harnessId: "opencode", displayName: "OpenCode", sourceTier: 10, eventCount: 1, exactTokens: bd(17) },
      ],
    },
    last7dByHarness: { cursor: 17, opencode: 17 },
  };
  const unrelatedDisabled = {
    sources: [{ harnessId: "cline", installState: "disabled", sourceTier: 30, platformEnv: "windows" }],
  };

  // Shared toggle eligibility agrees with controller on empty byHarness + activeHarnessCount/today/7d.
  assert.equal(shouldShowHarnessDimensionToggle(yesterdayUnregistered), true);
  assert.equal(shouldShowHarnessDimensionToggle(yesterdayUnregistered, unrelatedDisabled), true);
  assert.equal(shouldShowHarnessDimensionToggle({ ...yesterdayUnregistered, sources: unrelatedDisabled.sources }), true);

  // Even without activeHarnessCount, today + last7d snapshots qualify.
  const { activeHarnessCount: _omitCount, ...withoutActiveCount } = yesterdayUnregistered;
  assert.equal(shouldShowHarnessDimensionToggle(withoutActiveCount, unrelatedDisabled), true);

  // Selected-range share bars and exact total stay strictly 0 (today tokens never leak into yesterday).
  const share = projectHarnessShareBars(yesterdayUnregistered, { sources: unrelatedDisabled });
  assert.deepEqual(share.bars, []);
  assert.equal(share.sumExact, "0");
  assert.equal(share.globalExact, "0");
  assert.equal(share.totalExact, "0");
  assert.equal(share.conservationState, "verified");

  // Table rows retain both unregistered harnesses with their today & 7d exact counts.
  const rows = projectHarnessPanelRows(yesterdayUnregistered, unrelatedDisabled);
  assert.deepEqual(
    rows.map(r => [r.harnessId, r.todayExact, r.weekExact, r.estimated, r.tier]),
    [
      ["cursor", "17", "17", "0", 30],
      ["opencode", "17", "17", "0", 10],
    ],
  );
  const html = renderHarnessBreakdownPanelHtml(yesterdayUnregistered, unrelatedDisabled, { locale: "zh-CN" });
  assert.match(html, /data-exact-total="0"/);
  assert.match(html, /data-harness-count="2">2 个工具/);
  assert.equal(html.includes("ov-harnesses-empty"), false);
  assert.match(html, /data-harness-id="cursor"/);
  assert.match(html, /data-harness-id="opencode"/);
  assert.equal(html.includes('data-harness-id="cline"'), false);

  // Today has only cursor while last7dByHarness also has unregistered opencode -> both rows kept with accurate columns.
  const weekOnlyOpenCode = {
    ...yesterdayUnregistered,
    today: {
      byHarness: [
        { harnessId: "cursor", displayName: "Cursor", sourceTier: 30, eventCount: 1, exactTokens: bd(17) },
      ],
    },
    last7dByHarness: { cursor: 17, opencode: 17 },
  };
  const { activeHarnessCount: _omit2, ...weekOnlyNoCount } = weekOnlyOpenCode;
  assert.equal(shouldShowHarnessDimensionToggle(weekOnlyNoCount, unrelatedDisabled), true);
  const splitRows = projectHarnessPanelRows(weekOnlyOpenCode, unrelatedDisabled);
  assert.deepEqual(
    splitRows.map(r => [r.harnessId, r.todayExact, r.weekExact]),
    [
      ["cursor", "17", "17"],
      ["opencode", null, "17"],
    ],
  );

  // Pure disabled/uninstalled harness is still excluded from today/7d rows & toggle,
  // while a valid WSL slot survives a disabled Windows slot on the same harness.
  const wslSurvivesSources = {
    sources: [
      { harnessId: "opencode", platformEnv: "windows", installState: "disabled", sourceTier: 10 },
      { harnessId: "opencode", platformEnv: "wsl", wslDistro: "Ubuntu-24.04", installState: "active", sourceTier: 10 },
      { harnessId: "cline", platformEnv: "windows", installState: "disabled", sourceTier: 30 },
    ],
  };
  const withDisabledInSnapshots = {
    ...yesterdayUnregistered,
    today: {
      byHarness: [
        ...yesterdayUnregistered.today.byHarness,
        { harnessId: "cline", displayName: "Cline", sourceTier: 30, eventCount: 1, exactTokens: bd(99) },
      ],
    },
    last7dByHarness: { cursor: 17, opencode: 17, cline: 99 },
  };
  assert.equal(shouldShowHarnessDimensionToggle(withDisabledInSnapshots, wslSurvivesSources), true);
  const wslRows = projectHarnessPanelRows(withDisabledInSnapshots, wslSurvivesSources);
  assert.deepEqual(wslRows.map(r => r.harnessId).sort(), ["cursor", "opencode"]);
  assert.ok(wslRows.find(r => r.harnessId === "opencode").envs.some(e => e.kind === "wsl"));

  // Disabling opencode without a surviving WSL slot drops visible count below 2 across both surfaces.
  const openCodeDisabledOnly = {
    sources: [
      { harnessId: "opencode", platformEnv: "windows", installState: "disabled", sourceTier: 10 },
      { harnessId: "cline", platformEnv: "windows", installState: "disabled", sourceTier: 30 },
    ],
  };
  assert.equal(shouldShowHarnessDimensionToggle(withDisabledInSnapshots, openCodeDisabledOnly), false);
  assert.deepEqual(
    projectHarnessPanelRows(withDisabledInSnapshots, openCodeDisabledOnly).map(r => r.harnessId),
    ["cursor"],
  );
});

// ---------------------------------------------------------------------------
// Fix-5 (REVIEW-4) P1-2(a): explicit empty row arrays never leak visibleExactTokens
// ---------------------------------------------------------------------------

test("Fix-5 P1-2(a): snapshotEntries respects explicit empty row arrays and never turns today.visibleExactTokens into a harness", () => {
  const cline = {
    harnessId: "cline",
    sourceTier: 30,
    displayName: "Cline",
    eventCount: 1,
    catalogSourceTier: 30,
    exactTokens: parts(31, 0, 0),
    estimatedTokens: parts(0, 0, 0),
  };
  const officialYesterday = {
    range: "yesterday",
    tz: "UTC",
    activeHarnessCount: 3,
    generatedAt: "2026-12-27T13:30:00Z",
    globalExactTokens: parts(0, 0, 0),
    visibleExactTokens: parts(0, 0, 0),
    isExactConserved: true,
    byHarness: [],
    byBillingProvider: [],
    today: {
      fromUtc: "2026-12-27T00:00:00Z",
      toUtc: "2026-12-27T13:30:00Z",
      globalExactTokens: parts(31, 0, 0),
      globalEstimatedTokens: parts(0, 0, 0),
      isExactConserved: true,
      byHarness: [cline],
      visibleExactTokens: parts(31, 0, 0),
    },
    last7dByHarness: { cursor: 17, opencode: 23, cline: 31 },
  };

  for (const installState of ["disabled", "not_installed"]) {
    const sources = { sources: [{ harnessId: "cline", sourceTier: 30, installState }] };
    assert.equal(shouldShowHarnessDimensionToggle(officialYesterday, sources), true, installState);
    assert.equal(formatCompactHarnessStrip(officialYesterday, { sources }), null, installState);

    const share = projectHarnessShareBars(officialYesterday, { sources });
    assert.deepEqual(share.bars, [], installState);
    assert.equal(share.sumExact, "0", installState);
    assert.equal(share.totalExact, "0", installState);
    assert.equal(share.conservationState, "verified", installState);

    const rows = projectHarnessPanelRows(officialYesterday, sources);
    assert.deepEqual(
      rows.map(r => [r.harnessId, r.todayExact, r.weekExact]),
      [
        ["opencode", null, "23"],
        ["cursor", null, "17"],
      ],
      `${installState}: must retain only opencode and cursor with no visibleExactTokens row`,
    );

    const html = renderHarnessBreakdownPanelHtml(officialYesterday, sources, { locale: "zh-CN" });
    assert.equal(html.includes("visibleExactTokens"), false, installState);
    assert.match(html, /data-exact-total="0"/, installState);
    assert.match(html, /data-conserved="verified"/, installState);
    assert.match(html, /data-harness-count="2">2 个工具/, installState);
  }

  // Explicit empty byHarness array with arbitrary extra subtotal metadata still yields zero today entries.
  const emptyExplicitToday = {
    ...officialYesterday,
    activeHarnessCount: 2,
    today: {
      fromUtc: "2026-12-27T00:00:00Z",
      toUtc: "2026-12-27T13:30:00Z",
      globalExactTokens: parts(0, 0, 0),
      globalEstimatedTokens: parts(0, 0, 0),
      visibleExactTokens: parts(31, 0, 0),
      extraMetadataSubtotal: parts(99, 0, 0),
      isExactConserved: true,
      byHarness: [],
    },
    last7dByHarness: { cursor: 17, opencode: 23 },
  };
  assert.equal(formatCompactHarnessStrip(emptyExplicitToday), null);
  assert.deepEqual(
    projectHarnessPanelRows(emptyExplicitToday, null).map(r => [r.harnessId, r.todayExact, r.weekExact]),
    [
      ["opencode", null, "23"],
      ["cursor", null, "17"],
    ],
  );
});
