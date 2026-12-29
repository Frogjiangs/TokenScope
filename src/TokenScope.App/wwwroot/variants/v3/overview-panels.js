// V3 · 三厂独立纵柱矩阵版: Band 1 (#ov-r1a, three provider pillars) and Band 2 (#ov-r1b, period strip).
// Plan of record: panel/integration/providers/a55/designs/v3-design-spec.md §3 with v3-binding-notes.md.
// Presentation only. Rings, cards and the breakdown panel come from ctx.cards; the period breakdown
// reuses ctx.shell.readout. Capacities are never added: OpenAI shows its own per-model Token
// conversion, Anthropic and Google show native percentages only (no Token conversion), and the only
// totals on this page are exact usage that already happened.
import { formatTokens, glanceReason, modelSeries, number, windowLabel } from "../../t3-dashboard.js";
import { percentText, poolName, poolNames } from "./charts-wiring.js";

const PROVIDERS = ["openai", "anthropic", "google"];
const USAGE_PROVIDERS = [...PROVIDERS, "deepseek"];
const NAMES = Object.freeze({ openai: "OpenAI", anthropic: "Anthropic", google: "Google", deepseek: "DeepSeek" });
const MASTS = Object.freeze({
  openai: "两款二选一 · 不可相加", anthropic: "原生额度 · 未换算 Token",
});
// The Google mast states the Neon binding as it is: proven by the backend, or not (never guessed).
const GOOGLE_MAST = Object.freeze({ loading: "本机观测", proven: "已证映射", unproven: "本机观测 · 未证映射" });
// Generic caveats the observation store attaches to every Antigravity pool; they never explain a gap.
const CAVEATS = new Set(["no_proven_binding", "no_scale"]);
// Keeps a clock with its verb ("观测 22:22") on one line when a narrow meter wraps.
const NBSP = "\u00a0";
const ACCOUNTS = ["school", "personal"];
const OPENAI_MODELS = [
  { id: "gpt-6.3-astra", label: "GPT-6.3 Astra", short: "Astra" },
  { id: "gpt-6.2-sol", label: "GPT-6.2 Sol", short: "Sol" },
];
const FAMILIES = new Map([
  ["opus", { id: "claude-opus-5-6", label: "Opus 5.6" }],
  ["fable", { id: "claude-fable-5-2", label: "Fable 5.2" }],
]);
const NEON = "gemini-4-neon";
const PERIODS = [["today", "今日"], ["yesterday", "昨日"], ["7d", "近 7 天"], ["30d", "近 30 天"], ["all", "全部历史"]];
const COVERAGE = new Map([["complete", "完整覆盖"], ["partial", "部分覆盖"], ["unavailable", "来源不可用"]]);
const WINDOWS = new Map([["primary", "主窗口"], ["secondary", "次窗口"]]);
const TONES = ["official", "exact", "partial"];

// Appendix A: W4 C1 codes glanceReason does not know yet (wording from overview-dashboard.js).
const V3_REASONS = new Map(Object.entries({
  loading: "正在读取…", balance_unavailable: "当前额度余额不可用", mapping_unavailable: "模型与额度池映射尚未证实",
  model_unknown: "未上报模型名称", refresh_pending: "后台正在刷新最新快照", refresh_failed: "刷新失败，保留同代上次有效数据",
  openai_coverage_unknown: "OpenAI 覆盖状态待确认", anthropic_coverage_unknown: "Anthropic 覆盖状态待确认",
  google_coverage_unknown: "Google 覆盖状态待确认", native_coverage_unknown: "原生来源覆盖状态待确认",
  pending_usage: "存在待核实的来源重叠用量", undated_turn: "存在缺少时间戳的记录，未计入分桶",
  t3_hourly_buckets: "T3 仅提供 60 分钟小时桶，不拆分钟", estimate_unavailable: "OpenAI 估算层不可用",
  t3_overlap_excluded: "T3 重叠未计入", pool_unavailable: "必要池缺失、适用性不明或已失效",
}));
// Appendix B: Anthropic pool names come from the one shared rule in charts-wiring.js (poolNames).
const WEEKLY_ALL = poolName("weekly_all");

const STRIP_META = '<div class="v3-strip-meta"><span>精确合计 · OpenAI 估算差额另列，不计入</span>'
  + '<a class="v3-link" href="#ov-breakdown">四家拆解表 ↓</a></div>';
const BAND_HTML = '<div id="ov-r1b-band" class="glance-band" role="status" aria-live="polite" aria-atomic="true"></div>';
const CLOCK = Object.freeze({ hour: "2-digit", minute: "2-digit" });
const STAMP = Object.freeze({ month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit" });

const at = value => typeof value === "number" ? value : Date.parse(value);
const safe = n => Number.isSafeInteger(n) && n >= 0;
const pct0 = percentText;
const finite = n => Number.isFinite(n) ? n : 0; // geometry only, never a reading
const compare = (a, b) => a < b ? -1 : a > b ? 1 : 0;
const unique = list => [...new Set(list)];
const list = value => Array.isArray(value) ? value : [];
const words = parts => parts.filter(Boolean).join(" · ");
const reason = code => typeof code === "string" && V3_REASONS.has(code)
  ? V3_REASONS.get(code) : glanceReason(typeof code === "string" ? code : "");
const reasons = (codes, fallback) => unique(list(codes).length ? list(codes) : [fallback]).map(reason).join("；");
const escape = value => String(value ?? "").replaceAll("&", "&amp;").replaceAll("<", "&lt;")
  .replaceAll(">", "&gt;").replaceAll('"', "&quot;").replaceAll("'", "&#39;");
const narrow = doc => doc?.defaultView?.matchMedia?.("(max-width: 900px)")?.matches === true;

function dedupe(rows, keyOf) {
  const seen = new Set();
  return rows.filter(row => {
    const key = keyOf(row);
    if (seen.has(key)) return false;
    seen.add(key);
    return true;
  });
}

const formats = new Map();
function formatter(tz, options) {
  const key = `${tz ?? ""}|${options === CLOCK ? "clock" : "stamp"}`;
  if (!formats.has(key)) {
    let made;
    try { made = new Intl.DateTimeFormat("zh-CN", { timeZone: tz, hourCycle: "h23", ...options }); }
    catch { made = new Intl.DateTimeFormat("zh-CN", { hourCycle: "h23", ...options }); }
    formats.set(key, made);
  }
  return formats.get(key);
}

// One render's view of ctx. ctx is Object.create(liveCtx): read it afresh on every call, never spread it.
function kit(ctx) {
  const format = ctx.format ?? {};
  const tz = typeof ctx.tz === "string" && ctx.tz ? ctx.tz : undefined;
  const labels = ctx.accountLabels ?? format.accountLabels ?? {};
  return {
    cards: ctx.cards,
    esc: typeof ctx.cards.escHtml === "function" ? ctx.cards.escHtml : escape,
    now: Date.now(),
    tokens: typeof format.formatTokens === "function" ? format.formatTokens : formatTokens,
    exact: typeof format.number === "function" ? format.number : number,
    series: typeof format.modelSeries === "function" ? format.modelSeries : modelSeries,
    window: typeof format.windowLabel === "function" ? format.windowLabel : windowLabel,
    account: slot => labels[slot] ?? (slot === "school" ? "机构" : "个人"),
    clock: value => Number.isFinite(at(value)) ? formatter(tz, CLOCK).format(at(value)) : "未记录",
    // A date and its clock stay on one line ("12/14 01:17"); lists of stamps still wrap between items.
    stamp: value => Number.isFinite(at(value)) ? formatter(tz, STAMP).format(at(value)).replace(/\s+/g, NBSP) : null,
  };
}

const usageRows = ctx => list(ctx.panel?.usage).flat().filter(item => item && typeof item.period === "string");

// --- readings -------------------------------------------------------------------------------

function historical(k, row) {
  const reading = row?.historicalReading;
  if (!reading) return "";
  const value = reading.value ?? {};
  const when = k.clock(value.observedAt ?? reading.asOf);
  return Number.isFinite(value.remainingPercent)
    ? `${when} 读数 · 当时余 ${pct0(value.remainingPercent)}` : `${when} 最近读数未含比例`;
}

function withdrawal(k, row) {
  const code = row.withdrawalReason
    ?? (row.state === "withdrawn" ? "stale" : row.state === "expired" ? "expired" : null);
  if (code) {
    return { state: "withdrawn", text: "已撤", historical: historical(k, row),
      detail: `当前余量已撤 · ${code === "expired" ? "已过有效期" : reason(code)}` };
  }
  if (Number.isFinite(at(row.resetAt)) && at(row.resetAt) <= k.now) {
    return { state: "withdrawn", text: "已撤", historical: historical(k, row), detail: "当前余量已撤 · 已过重置时刻" };
  }
  return null;
}

// Anthropic and Google: a native percentage and nothing else (BN-3).
function nativeReading(k, row) {
  if (!row) return { state: "gap", text: "缺测", detail: reason("pool_unavailable"), historical: "" };
  const gone = withdrawal(k, row);
  if (gone) return gone;
  if (!Number.isFinite(row.remainingPercent)) {
    const codes = list(row.reasons).filter(code => !CAVEATS.has(code));
    return { state: "gap", text: "缺测", detail: reasons(codes, "pool_unavailable"), historical: "" };
  }
  return { state: "live", text: pct0(row.remainingPercent), percent: row.remainingPercent, detail: "", historical: "" };
}

// OpenAI only: the shared pool percentage plus this model's own Token conversion.
function openaiReading(k, oa) {
  if (!oa) return { state: "gap", text: "缺测", detail: reason("balance_unavailable"), historical: "" };
  const gone = withdrawal(k, oa);
  if (gone) return gone;
  if (!Number.isFinite(oa.remainingPercent) && !safe(oa.remainingTokens)) {
    return { state: "gap", text: "缺测", detail: reasons(oa.reasons, "balance_unavailable"), historical: "" };
  }
  return { state: "live", text: pct0(oa.remainingPercent), percent: oa.remainingPercent, detail: "", historical: "" };
}

// --- shared pieces ----------------------------------------------------------------------------

function cell(k, key, card, href, label) {
  const id = k.esc(key);
  return `<div class="v3-cell" data-v3-card="${id}">${card}<a class="v3-basis" href="${k.esc(href)}"`
    + ` data-v3-focus="card:${id}" aria-label="${k.esc(label)}"></a></div>`;
}

function pillar(k, provider, { meters, meterCount, cells, foot, badge = MASTS[provider] }) {
  return `<header class="v3-mast"><h3 id="v3-p-${provider}-h">${NAMES[provider]}</h3>`
    + `<span class="source-badge">${k.esc(badge)}</span></header>`
    + `<div class="v3-meters" data-v3-meters="${meterCount}">${meters}</div>`
    + `<div class="v3-cards balance-spotlight" data-v3-cards="${provider}" data-count="${cells.length}">${cells.join("")}</div>`
    + foot;
}

function gapMeter(k, label, meta, resetsAtLabel) {
  return k.cards.renderBalanceOverview({ remainingPercent: null, state: "gap", label, meta, resetsAtLabel });
}

// R3: exact 48h usage per provider. The OpenAI estimate stays beside it and never joins it.
function foot(k, provider, p48, loading) {
  const parts = USAGE_PROVIDERS.map(name => list(p48?.parts).find(part => part?.provider === name) ?? null);
  const part = parts[USAGE_PROVIDERS.indexOf(provider)];
  const exact = part?.exact;
  const value = safe(exact) ? k.tokens(exact) : loading ? "读取中"
    : part ? reason(list(part.reasons)[0] ?? "no_coverage") : "未核";
  const label = safe(exact) ? `精确 ${k.exact(exact)} Token` : `近 48 小时已核：${value}`;
  let estimate = "";
  if (provider === "openai") {
    const delta = p48?.openaiEstimatedDelta;
    const text = loading ? "估算读取中" : safe(delta) ? `+估 ${k.tokens(delta)}` : reason("estimate_unavailable");
    estimate = `<span class="v3-est">${k.esc(text)}</span>`;
  }
  let share;
  if (!loading && p48 && parts.every(item => safe(item?.exact)) && safe(p48.exact) && p48.exact > 0) {
    const ratio = (exact / p48.exact * 100).toFixed(1);
    share = `<span class="v3-share-bar" aria-hidden="true"><i style="--v3-share:${ratio}%"></i></span>`
      + `<span>占四家 ${ratio}%</span>`;
  } else {
    const missing = parts.filter(item => !safe(item?.exact)).flatMap(item => list(item?.reasons));
    const text = loading ? "占比读取中"
      : p48 && safe(p48.exact) && p48.exact === 0 && parts.every(item => safe(item?.exact)) ? "四家近 48 小时均为 0 · 不计占比"
      : `部分覆盖 · ${reasons(missing, "no_coverage")}`;
    share = `<span class="v3-share-text">${k.esc(text)}</span>`;
  }
  const note = provider === "anthropic"
    ? '<span class="v3-foot-label v3-foot-note">同户 Opus 与 Fable 同池替代，不可相加</span>' : "";
  return `<footer class="v3-foot" data-v3-foot="${provider}"><span class="v3-foot-label">近 48 小时已核</span>`
    + `<span class="v3-foot-figure"><strong class="v3-foot-value" aria-label="${k.esc(label)}">${k.esc(value)}</strong>`
    + `${estimate}</span><div class="v3-share">${share}`
    + `<a class="v3-link" href="#ov-models48h" data-v3-focus="foot:${provider}">明细 ↓</a></div>${note}</footer>`;
}

// --- OpenAI pillar ------------------------------------------------------------------------------

function openaiMeter(k, model, shared) {
  const { oa, read } = model;
  const live = read.state === "live" && Number.isFinite(read.percent);
  const name = shared ? "官方剩余" : `${model.short} 池`;
  const where = oa?.poolKey != null ? WINDOWS.get(oa.poolKey) ?? "额度池" : "额度池未报告";
  const meta = read.state === "live"
    ? `${where}${shared ? " · 两款共用" : ""} · ${k.clock(oa.observedAt)}${NBSP}读数`
    : words([where, read.detail, read.historical]);
  return k.cards.renderBalanceOverview({
    remainingPercent: live ? read.percent : null, state: read.state,
    label: live ? `${name} ${read.text}` : shared ? "官方额度" : name,
    meta, resetsAtLabel: k.stamp(oa?.resetAt) ?? "未报告",
  });
}

function openaiCard(k, model, loading) {
  const { oa, read } = model;
  const live = !loading && read.state === "live";
  const left = live && safe(oa.remainingTokens) ? oa.remainingTokens : null;
  const whole = live && safe(oa.fullTokens) ? oa.fullTokens : null;
  let value = read.text;
  let sub = read.detail;
  if (loading) {
    value = "读取中";
    sub = "";
  } else if (left !== null) {
    value = left === 0 ? "0" : `约 ${k.tokens(left)}`;
    sub = "";
  } else if (live) {
    value = "未换算";
    sub = list(oa.reasons).length ? reasons(oa.reasons, "balance_unavailable") : "Token 换算未发布";
  }
  const note = loading ? "" : oa?.basis === "preview" ? "预览换算 · 完整换算读取中"
    : read.state === "withdrawn" ? read.historical : "";
  return k.cards.renderHeroModelCard({
    provider: "openai", modelId: model.id, label: model.label, seriesClass: k.series(model.id),
    primaryLabel: "预计剩余 Token", primaryValue: value, primarySub: sub,
    secondaryLabel: "整轮",
    secondaryValue: loading ? "读取中" : whole !== null ? `约 ${k.tokens(whole)}` : read.state === "withdrawn" ? "已撤" : "未换算",
    statusNote: note,
  });
}

function openaiBasis(k, model, loading) {
  const { oa, read } = model;
  const parts = [model.label];
  if (loading) parts.push("读取中");
  else if (read.state === "live") {
    const left = safe(oa.remainingTokens) ? `${k.exact(oa.remainingTokens)} Token` : "未换算";
    const whole = safe(oa.fullTokens) ? `${k.exact(oa.fullTokens)} Token` : "未换算";
    parts.push(`剩余可用 ${left}`, `整轮 ${whole}`, `${k.stamp(oa.resetAt) ?? "重置时刻未报告"} 重置`,
      `${k.clock(oa.observedAt)} 观测`);
  } else parts.push(read.detail, read.historical);
  parts.push("与另一款二选一，不可相加", "查看依据");
  return words(parts);
}

function openaiPillar(k, balances, p48, loading) {
  const rows = balances.filter(row => row?.provider === "openai");
  const models = OPENAI_MODELS.map(model => {
    const oa = rows.find(row => typeof row.model === "string" && k.series(row.model) === k.series(model.id));
    return { ...model, oa, read: openaiReading(k, oa) };
  });
  const [astra, sol] = models;
  const pooled = models.filter(model => model.oa?.poolKey != null);
  // One ring only when both quotes read the very same pool reading; otherwise each keeps its own.
  const shared = pooled.length === 2 && astra.oa.poolKey === sol.oa.poolKey && astra.oa.scopeKey === sol.oa.scopeKey
    && astra.oa.resetAt === sol.oa.resetAt && astra.read.state === sol.read.state
    && Object.is(astra.oa.remainingPercent, sol.oa.remainingPercent);
  let meters;
  let meterCount = 1;
  if (loading) meters = gapMeter(k, "官方额度", "读取中", "读取中");
  else if (shared) meters = openaiMeter(k, astra, true);
  else if (!pooled.length) {
    meters = gapMeter(k, "官方额度",
      `额度池未报告 · ${reasons(models.flatMap(model => list(model.oa?.reasons)), "balance_unavailable")}`, "未报告");
  } else {
    meterCount = 2;
    meters = models.map(model => openaiMeter(k, model, false)).join("");
  }
  return pillar(k, "openai", {
    meters, meterCount,
    cells: models.map(model => cell(k, `openai:-:${model.id}`, openaiCard(k, model, loading),
      `#ov-compare-openai-primary-${model.id}`, openaiBasis(k, model, loading))),
    foot: foot(k, "openai", p48, loading),
  });
}

// --- Anthropic pillar (native percentages, the backend's bottleneck) -----------------------------

function anthropicMeter(k, slot, account, rows, loading) {
  const who = k.account(slot);
  if (loading) return gapMeter(k, who, `${WEEKLY_ALL} · 读取中`, "读取中");
  const weekly = list(account?.pools).find(item => item?.scope === "weekly_all");
  const row = weekly
    ? rows.find(item => item.slot === slot && item.poolKey === weekly.poolKey && item.scopeKey === account.scopeKey) ?? weekly
    : null;
  if (!row) {
    const codes = list(account?.reasons).length ? account.reasons
      : account?.state && account.state !== "ready" ? [account.state] : [];
    return gapMeter(k, who, `${WEEKLY_ALL}未报告 · ${reasons(codes, account ? "pool_unavailable" : "missing")}`, "未报告");
  }
  const read = nativeReading(k, row);
  const live = read.state === "live";
  return k.cards.renderBalanceOverview({
    remainingPercent: live ? read.percent : null, state: read.state,
    label: live ? `${who} ${read.text}` : who,
    meta: live ? `${WEEKLY_ALL} · 观测${NBSP}${k.clock(row.observedAt)}` : words([WEEKLY_ALL, read.detail, read.historical]),
    resetsAtLabel: k.stamp(row.resetAt) ?? "未报告",
  });
}

function anthropicCell(k, slot, family, account, rows, loading) {
  const spec = FAMILIES.get(family);
  const named = poolNames(account?.pools);
  // W4 names every family a pool limits; one pool can repeat per family, so keep each pool once.
  const limits = dedupe(rows.filter(row => row.slot === slot && row.poolKey != null
    && list(row.limitingFamilies).includes(family)), row => row.poolKey);
  const names = limits.map(row => account?.scopeKey != null && row.scopeKey === account.scopeKey && named.has(row.poolKey)
    ? named.get(row.poolKey) : "池名未核对");
  const reads = limits.map(row => nativeReading(k, row));
  const read = reads.find(item => item.state !== "live") ?? reads[0] ?? null;
  const gaps = rows.filter(row => row.slot === slot && row.basis === "gap").flatMap(row => list(row.reasons));
  let value;
  let sub;
  let note = "";
  if (loading) {
    value = "读取中";
    sub = "";
  } else if (!read) {
    value = "未报告";
    sub = reasons(gaps, "pool_unavailable");
  } else {
    value = read.text;
    sub = `${limits.length > 1 ? "并列瓶颈" : "瓶颈"} · ${names.join(" / ")}`;
    note = read.state === "live" ? "" : words([read.detail, read.historical]);
  }
  const card = k.cards.renderHeroModelCard({
    provider: "anthropic", modelId: spec.id, label: spec.label, seriesClass: k.series(spec.id),
    badgeText: k.account(slot), primaryLabel: "原生剩余额度", primaryValue: value, primarySub: sub,
    secondaryLabel: "下次重置",
    secondaryValue: loading ? "读取中" : limits.length ? unique(limits.map(row => k.stamp(row.resetAt) ?? "未报告")).join(" · ") : "未报告",
    statusNote: note,
  });
  const basis = words([`${k.account(slot)} · ${spec.label}`,
    loading ? "读取中" : !read ? `未报告 · ${sub}` : read.state === "live" ? `原生剩余 ${read.text}` : read.detail,
    "原生额度 · 未换算 Token",
    ...limits.map((row, i) => `${names[i]} ${k.stamp(row.resetAt) ?? "重置时刻未报告"} 重置`),
    read?.historical, "同户 Opus 与 Fable 同池替代，不可相加", "查看依据"]);
  return cell(k, `anthropic:${slot}:${family}`, card, `#ov-compare-anthropic-${slot}-${family}`, basis);
}

function anthropicPillar(k, ctx, balances, p48, loading) {
  // BN-3: accounts is an array; every lookup joins on its slot field.
  const accounts = list(ctx.schemeB?.accounts);
  const account = slot => accounts.find(item => item?.slot === slot) ?? null;
  const rows = balances.filter(row => row?.provider === "anthropic");
  const schoolFable = rows.some(row => row.slot === "school" && row.poolKey != null
    && list(row.limitingFamilies).includes("fable"));
  const order = [["school", "opus"], ["personal", "opus"], ...(schoolFable ? [["school", "fable"]] : []), ["personal", "fable"]];
  return pillar(k, "anthropic", {
    meterCount: 2,
    meters: ACCOUNTS.map(slot => anthropicMeter(k, slot, account(slot), rows, loading)).join(""),
    cells: order.map(([slot, family]) => anthropicCell(k, slot, family, account(slot), rows, loading)),
    foot: foot(k, "anthropic", p48, loading),
  });
}

// --- Google pillar (local observations; no model-to-pool guess, no absolute Token) --------------

function latestRise(ctx, row) {
  const observed = list(ctx.agObs?.pools).find(item => item?.instanceKey === row.scopeKey && item?.poolKey === row.poolKey);
  let latest = null;
  for (const edge of list(observed?.transitions)) {
    const when = at(edge?.to);
    if (edge?.kind === "rise" && Number.isFinite(when) && (latest === null || when > latest)) latest = when;
  }
  return latest;
}

function poolCell(k, entry, index) {
  const { row, meta, read } = entry;
  const live = read.state === "live";
  const group = meta?.groupName ?? null;
  const named = meta?.poolName ?? null;
  const label = group ?? named ?? "名称未对齐";
  const span = meta ? k.window(meta.windowSeconds) : "";
  const card = k.cards.renderHeroModelCard({
    provider: "google", modelId: "", label, seriesClass: "series-ag-pool", badgeText: span,
    primaryLabel: "原生剩余", primaryValue: read.text,
    primarySub: group && named && group !== named ? `池 · ${named}` : meta ? "组内共享" : reason("ag_names_unjoined"),
    secondaryLabel: "下次重置", secondaryValue: k.stamp(row.resetAt) ?? "未报告",
    ringPercent: live ? read.percent : null, ringState: read.state,
    statusNote: live ? "" : words([read.detail, read.historical]),
  });
  const basis = words([label, span || "窗口未对齐", live ? `原生剩余 ${read.text}` : read.detail,
    `${k.stamp(row.resetAt) ?? "重置时刻未报告"} 重置`, `观测 ${k.clock(row.observedAt)}`, read.historical,
    "不证明模型对应", "查看池依据"]);
  return cell(k, `google:-:pool:${index}`, card, "#ov-compare-google", basis);
}

// A pool of the native observation cache that the overview snapshot does not carry (yet), in the shape
// of a W4 balance row. Same Antigravity store: its own reading, reset, observation time and withdrawal.
function observedRow(pool) {
  const current = pool.current ?? null;
  const prior = pool.historicalReading;
  const old = prior?.value?.current;
  return {
    provider: "google", scopeKey: pool.instanceKey, poolKey: pool.poolKey, model: null,
    remainingPercent: current?.remainingPercent, resetAt: current?.resetAt, observedAt: current?.checkedAt,
    state: current ? current.state : "unavailable", withdrawalReason: pool.withdrawalReason,
    historicalReading: prior ? { asOf: prior.asOf, value: { remainingPercent: old?.remainingPercent, observedAt: old?.checkedAt } } : null,
    reasons: [...list(pool.reasons), ...list(pool.instanceReasons)],
  };
}

function googleEntries(k, ctx, rows, metaOf) {
  const id = (scope, pool) => JSON.stringify([scope, pool]);
  // BN-3: a model gap row (poolKey == null) is not a pool, so four real pools stay four cards.
  const entries = dedupe(rows.filter(row => row.poolKey != null), row => id(row.scopeKey, row.poolKey))
    .map(row => ({ row, meta: metaOf(row) }));
  const seen = new Set(entries.map(({ row }) => id(row.scopeKey, row.poolKey)));
  // Every real Antigravity pool appears once: a pool the overview snapshot has not listed yet is read
  // from the observation cache itself (for example the 7-day pool beside the 5-hour pool).
  for (const pool of list(ctx.agObs?.pools)) {
    if (pool?.poolKey == null || seen.has(id(pool.instanceKey, pool.poolKey))) continue;
    seen.add(id(pool.instanceKey, pool.poolKey));
    entries.push({ row: observedRow(pool),
      meta: { groupName: pool.groupName ?? null, poolName: pool.poolName ?? null, windowSeconds: pool.windowSeconds } });
  }
  return entries.map(entry => ({ ...entry, read: nativeReading(k, entry.row), rise: latestRise(ctx, entry.row) }));
}

const placeOf = (k, meta) => `${meta?.groupName ?? meta?.poolName ?? "名称未对齐"} · ${meta ? k.window(meta.windowSeconds) : "窗口未对齐"}`;

function neonCell(k, neon, bound, used, loading) {
  const exact = safe(used?.exact);
  const usedText = exact ? `${k.tokens(used.exact)} Token` : reasons(used?.reasons, "no_coverage");
  const usedLabel = exact ? `近 48 小时已核 ${k.exact(used.exact)} Token` : `近 48 小时已核：${usedText}`;
  let card;
  let basis;
  if (bound) {
    // A proven binding only: the backend itself named this pool for Neon. Its reading is the ring
    // above (each pool appears once), so the card carries the binding and Neon's own exact usage.
    const where = placeOf(k, bound.meta);
    card = k.cards.renderHeroModelCard({
      provider: "google", modelId: NEON, label: "Gemini 4 Neon", seriesClass: k.series(NEON),
      primaryLabel: "近 48 小时已核 Token", primaryValue: loading ? "读取中" : exact ? k.tokens(used.exact) : usedText,
      primarySub: loading ? "" : `已证对应 · ${where} · 剩余见上方环`,
      secondaryLabel: "精确", secondaryValue: loading ? "读取中" : exact ? `${k.exact(used.exact)} Token` : "未核",
    });
    basis = words(["Gemini 4 Neon", `已证对应 ${where}`,
      bound.read.state === "live" ? `原生剩余 ${bound.read.text}` : bound.read.detail,
      `${k.stamp(bound.row.resetAt) ?? "重置时刻未报告"} 重置`, usedLabel, "查看依据"]);
  } else {
    const why = `${reasons(neon?.reasons, "no_proven_binding")} · 不按名称猜池`;
    card = k.cards.renderHeroModelCard({
      provider: "google", modelId: NEON, label: "Gemini 4 Neon", seriesClass: k.series(NEON),
      primaryLabel: "额度池对应", primaryValue: loading ? "读取中" : "未证实", primarySub: loading ? "" : why,
      secondaryLabel: "近 48 小时已核", secondaryValue: loading ? "读取中" : usedText,
    });
    basis = words(["Gemini 4 Neon", loading ? "读取中" : `额度池对应未证实 · ${why}`, usedLabel, "查看依据"]);
  }
  return cell(k, `google:-:${NEON}`, card, `#ov-compare-google-primary-${NEON}`, basis);
}

function googlePillar(k, ctx, balances, p48, loading) {
  const rows = balances.filter(row => row?.provider === "google");
  const metaOf = row => {
    const meta = ctx.panel?.googleMeta;
    return typeof meta?.get === "function" ? meta.get(JSON.stringify([row.scopeKey, row.poolKey])) ?? null : null;
  };
  const entries = googleEntries(k, ctx, rows, metaOf);
  const nameKey = entry => entry.meta?.groupName ?? entry.meta?.poolName ?? "";
  entries.sort((a, b) => compare(nameKey(a), nameKey(b)) || compare(String(a.row.poolKey), String(b.row.poolKey))
    || compare(String(a.row.scopeKey), String(b.row.scopeKey)));
  const neon = rows.find(row => row.model === NEON && row.poolKey != null) ?? rows.find(row => row.model === NEON) ?? null;
  const bound = neon?.poolKey != null
    ? entries.find(({ row }) => row.scopeKey === neon.scopeKey && row.poolKey === neon.poolKey) ?? null : null;
  // The headline pool is chosen, never computed as a minimum: Neon's proven pool (a backend fact),
  // otherwise the pool with the latest observed rise edge, otherwise the stable first pool.
  let focus = bound;
  if (!focus) for (const entry of entries) if (entry.rise !== null && (focus === null || entry.rise > focus.rise)) focus = entry;
  focus ??= entries[0] ?? null;

  let meters;
  if (loading) meters = gapMeter(k, "Antigravity", "读取中", "读取中");
  else if (!focus) {
    const observed = list(ctx.agObs?.header?.reasons);
    const why = observed.length ? reasons(observed, "no_cache")
      : list(ctx.agObs?.instances).length ? "总览快照尚未包含本机观测池" : reason("no_cache");
    meters = gapMeter(k, "Antigravity", `额度池未报告 · ${why}`, "未报告");
  } else {
    const live = focus.read.state === "live";
    const chosen = focus === bound ? "Neon 已证池" : focus.rise !== null ? "最近消耗" : "";
    meters = k.cards.renderBalanceOverview({
      remainingPercent: live ? focus.read.percent : null, state: focus.read.state,
      label: live ? `Antigravity ${focus.read.text}` : "Antigravity",
      meta: words([chosen, placeOf(k, focus.meta),
        live ? `观测${NBSP}${k.clock(focus.row.observedAt)}` : focus.read.detail, live ? "" : focus.read.historical]),
      resetsAtLabel: k.stamp(focus.row.resetAt) ?? "未报告",
    });
  }
  const used = list(ctx.panel?.models).find(item => item?.provider === "google" && item?.model === NEON) ?? null;
  const cells = [neonCell(k, neon, bound, used, loading)];
  entries.forEach((entry, index) => {
    if (entry !== focus) cells.push(poolCell(k, entry, index));
  });
  const badge = loading ? GOOGLE_MAST.loading : bound ? GOOGLE_MAST.proven : GOOGLE_MAST.unproven;
  return pillar(k, "google", { meters, meterCount: 1, cells, badge, foot: foot(k, "google", p48, loading) });
}

// --- region cache + focus keeping (U01: write only what changed, never jump) --------------------

const regionMemos = new WeakMap();
function memoFor(el) {
  if (!regionMemos.has(el)) regionMemos.set(el, new Map());
  return regionMemos.get(el);
}

function focusKey(slotEl) {
  const active = slotEl.ownerDocument?.activeElement;
  if (!active || active === slotEl || !slotEl.contains?.(active)) return null;
  return active.closest?.("[data-v3-focus]")?.getAttribute("data-v3-focus") ?? null;
}

function restoreFocus(slotEl, key, selector, attribute) {
  if (!key) return;
  const doc = slotEl.ownerDocument;
  const active = doc?.activeElement;
  if (active && active !== doc.body && slotEl.contains?.(active)) return;
  const target = [...(slotEl.querySelectorAll?.(selector) ?? [])].find(el => el.getAttribute(attribute) === key);
  target?.focus?.({ preventScroll: true });
}

function paintBadge(badge, [text, tone]) {
  if (!badge) return;
  for (const name of TONES) badge.classList?.toggle(name, name === tone);
  if (badge.textContent !== text) badge.textContent = text;
}

function paintMatrix(slotEl, body, inner) {
  if (!body) return;
  const memo = memoFor(body);
  const whole = PROVIDERS.map(provider => inner[provider]).join("\n");
  if (memo.get("matrix") === whole) return;
  const key = focusKey(slotEl);
  const sections = PROVIDERS.map(provider => body.querySelector?.(`.v3-pillar[data-v3-pillar="${provider}"]`) ?? null);
  if (memo.has("matrix") && sections.every(Boolean)) {
    PROVIDERS.forEach((provider, i) => {
      if (memo.get(provider) === inner[provider]) return;
      sections[i].innerHTML = inner[provider];
      memo.set(provider, inner[provider]);
    });
  } else {
    body.innerHTML = `<div class="v3-matrix" data-v3-matrix>${PROVIDERS.map(provider =>
      `<section class="v3-pillar" data-v3-pillar="${provider}" aria-labelledby="v3-p-${provider}-h">${inner[provider]}</section>`).join("")}</div>`;
    for (const provider of PROVIDERS) memo.set(provider, inner[provider]);
  }
  memo.set("matrix", whole);
  restoreFocus(slotEl, key, "[data-v3-focus]", "data-v3-focus");
}

function heroStatus(k, header) {
  if (!header) return ["读取中", "partial"];
  if (header.refreshState === "failed") return [reason("refresh_failed"), "partial"];
  if (header.refreshState === "refreshing" || header.refreshPending) return [`${k.clock(header.asOf)} 快照 · 正在刷新`, "partial"];
  return [`原生读数 · ${k.clock(header.asOf)}`, header.coverage === "complete" ? "official" : "partial"];
}

// Band 1. No listeners: dispose is empty, the region cache survives the loader's dispose → mount.
export function renderHeroModels(slotEl, ctx) {
  const handle = { dispose() {}, activate() {}, deactivate() {} };
  if (!slotEl) return handle;
  const badge = slotEl.querySelector(".card-head .source-badge");
  if (!ctx?.cards) {
    paintBadge(badge, ["共享卡片模块未加载", "partial"]);
    return handle;
  }
  const k = kit(ctx);
  const loading = !ctx.panel?.header;
  const balances = list(ctx.panel?.balances);
  const p48 = usageRows(ctx).find(item => item.period === "48h") ?? null;
  paintBadge(badge, heroStatus(k, ctx.panel?.header));
  paintMatrix(slotEl, slotEl.querySelector(".glance-body"), {
    openai: openaiPillar(k, balances, p48, loading),
    anthropic: anthropicPillar(k, ctx, balances, p48, loading),
    google: googlePillar(k, ctx, balances, p48, loading),
  });
  return handle;
}

// --- Band 2 · period strip -----------------------------------------------------------------------

function providerRow(k, provider, period, loading) {
  const part = list(period?.parts).find(item => item?.provider === provider) ?? null;
  const exact = part?.exact;
  return {
    provider, label: NAMES[provider],
    value: safe(exact) ? k.tokens(exact) : loading ? "读取中" : !part ? "未核" : reason(list(part.reasons)[0] ?? "no_coverage"),
    exact: safe(exact) ? `${k.exact(exact)} Token` : "",
    color: `var(--v3-${provider})`,
  };
}

function periodCard(k, key, label, period, loading) {
  const daily = key === "today" || key === "yesterday";
  const cover = period && period.coverage !== "complete"
    ? ` · ${period.coverage === "partial" ? "部分覆盖" : "来源不可用"}` : "";
  const delta = period?.openaiEstimatedDelta;
  return k.cards.renderUsagePeriodCard({
    periodKey: key, label: `${label}${cover}`,
    primaryValue: period && safe(period.exact) ? k.tokens(period.exact) : loading ? "读取中" : "未核",
    exactDetail: period && safe(period.exact) ? k.exact(period.exact) : "",
    deltaNote: loading ? "OpenAI 估算读取中" : !period ? "" : safe(delta) ? `+估 ${k.tokens(delta)} · OpenAI` : reason("estimate_unavailable"),
    rows: daily ? USAGE_PROVIDERS.map(provider => providerRow(k, provider, period, loading)) : [],
    interactive: !daily,
  });
}

function coverageNote(period, loading) {
  if (!period) return loading ? reason("loading") : `来源不可用；${reason("no_coverage")}`;
  return [COVERAGE.get(period.coverage) ?? "来源不可用", ...list(period.reasons).map(reason),
    ...USAGE_PROVIDERS.flatMap(provider => {
      const part = list(period.parts).find(item => item?.provider === provider);
      if (!part || (part.coverage === "complete" && !list(part.reasons).length)) return [];
      const why = list(part.reasons).length ? `，${reasons(part.reasons, "no_coverage")}` : "";
      return [`${NAMES[provider]}：${COVERAGE.get(part.coverage) ?? "来源不可用"}${why}`];
    })].join("；");
}

function popoverHtml(rec, key) {
  const k = kit(rec.ctx);
  const label = PERIODS.find(([id]) => id === key)?.[1] ?? key;
  const period = rec.usage.get(key) ?? null;
  const rows = USAGE_PROVIDERS.map(provider => providerRow(k, provider, period, rec.loading));
  const parts = USAGE_PROVIDERS.map(provider => list(period?.parts).find(item => item?.provider === provider)?.exact);
  if (period && safe(period.exact) && period.exact > 0 && parts.every(safe)) {
    rows.forEach((row, i) => { row.shareText = `占 ${(parts[i] / period.exact * 100).toFixed(1)}%`; });
  }
  const delta = period?.openaiEstimatedDelta;
  return k.cards.renderUsageBreakdownPanel({
    periodLabel: label,
    totalExact: period && safe(period.exact) ? `${k.tokens(period.exact)}（${k.exact(period.exact)} Token）`
      : rec.loading ? "读取中" : "未核",
    deltaNote: rec.loading ? "" : safe(delta) ? `+估 ${k.tokens(delta)}（OpenAI 估算差额，不计入合计）` : reason("estimate_unavailable"),
    rows,
    coverageNote: coverageNote(period, rec.loading),
  });
}

function fragment(doc, html) {
  const host = doc.createElement("template");
  host.innerHTML = html;
  return host.content ?? host;
}

const periodButton = (slotEl, key) => [...(slotEl.querySelectorAll?.("button[data-period]") ?? [])]
  .find(el => el.getAttribute("data-period") === key) ?? null;

const POP_GAP = 8;
const POP_MARGIN = 8;
function setVars(band, vars) {
  for (const [name, value] of Object.entries(vars)) band.style.setProperty(name, `${Math.round(value)}px`);
}

// Desktop: the band floats ABOVE its card (spec §3.5, Stage 5), so Band 3's range/filter pills and
// curves are never covered. Below 900px the CSS makes it static (inline, pushes content).
function place(rec, trigger) {
  const { slot, band } = rec;
  const doc = slot.ownerDocument;
  rec.anchor = null;
  if (typeof band?.style?.setProperty !== "function" || narrow(doc)) return;
  const box = slot.getBoundingClientRect?.();
  const hit = trigger.getBoundingClientRect?.();
  if (!box || !hit) return;
  const style = doc?.defaultView?.getComputedStyle?.(slot);
  const pad = Number.parseFloat(style?.paddingInlineStart || style?.paddingLeft);
  const inset = Number.isFinite(pad) ? pad : 24;
  const inner = finite(slot.clientWidth) > 0 ? slot.clientWidth : finite(box.width);
  const left = finite(hit.left) - finite(box.left) - finite(slot.clientLeft);
  const top = finite(hit.top) - finite(box.top) - finite(slot.clientTop);
  const width = Math.min(Math.max(finite(hit.width) * 1.35, 300), inner - 2 * inset);
  const x = Math.max(inset, Math.min(left, inner - inset - width));
  const notch = Math.max(12, Math.min(left - x + finite(hit.width) / 2 - 4, width - 20));
  // --v3-pop-y is the band's bottom edge; the CSS lifts the band by its own height from there.
  setVars(band, { "--v3-pop-x": x, "--v3-pop-y": top - POP_GAP, "--v3-pop-w": width, "--v3-notch-x": notch });
  band.setAttribute("data-v3-dir", "up");
  rec.anchor = { hit, box, inner, inset, left, top, width };
}

// Viewport-safe: when the space above the card cannot hold the band, it opens beside the card instead,
// bottom-aligned with it and clamped to the viewport top, so it still never drops over Band 3.
function settlePlacement(rec) {
  const { band, anchor } = rec;
  if (!anchor || !band?.childElementCount || typeof band.getBoundingClientRect !== "function") return;
  const height = finite(band.getBoundingClientRect().height);
  const { hit, box, inner, inset, left, width } = anchor;
  if (finite(hit.top) - POP_GAP - height >= POP_MARGIN) return;
  const before = left - POP_GAP - width;
  const after = left + finite(hit.width) + POP_GAP;
  const side = before >= inset || after + width > inner - inset ? "left" : "right";
  const x = side === "left" ? Math.max(inset, before) : after;
  const viewTop = Math.max(POP_MARGIN, finite(hit.bottom) - height);
  const y = viewTop - finite(box.top) - finite(rec.slot.clientTop);
  const notch = Math.max(12, Math.min(finite(hit.top) + finite(hit.height) / 2 - viewTop - 4, height - 20));
  setVars(band, { "--v3-pop-x": x, "--v3-pop-y": y, "--v3-notch-y": notch });
  band.setAttribute("data-v3-dir", side);
}

// ctx.shell.readout render callback. Returns the fragment, or null to leave the band as it is.
function popover(rec, trigger, event) {
  const doc = rec.slot.ownerDocument;
  // BN-2: below 900px the band is static and pushes content, so hover and focus only open it
  // on an explicit click / Enter / Space (a pin), never on a passing pointer or Tab.
  if (event && event.type !== "click" && narrow(doc)) return null;
  const key = trigger?.getAttribute?.("data-period");
  if (!key || !rec.ctx?.cards) return null;
  const html = popoverHtml(rec, key);
  rec.shown = key;
  rec.popoverHtml = html;
  place(rec, trigger);
  // The shell inserts the returned fragment synchronously; measure it before the next paint.
  queueMicrotask(() => settlePlacement(rec));
  return fragment(doc, html);
}

// Data changed while a breakdown is open: refresh it in place, keeping its pin and position.
function refreshOpen(rec) {
  const { band, slot } = rec;
  if (!rec.readout || !band?.firstChild || !rec.shown || !rec.ctx?.cards) return;
  const html = popoverHtml(rec, rec.shown);
  if (html === rec.popoverHtml) return;
  rec.popoverHtml = html;
  const trigger = periodButton(slot, rec.shown);
  if (trigger) place(rec, trigger);
  band.replaceChildren(fragment(slot.ownerDocument, html));
  settlePlacement(rec);
}

function repaintGrid(rec, periodsEl, html) {
  const slot = rec.slot;
  const doc = slot.ownerDocument;
  const active = doc?.activeElement;
  const focused = active && periodsEl.contains?.(active) ? active.closest?.("[data-period]")?.getAttribute("data-period") ?? null : null;
  const pinned = periodsEl.querySelector?.("[data-open]")?.getAttribute("data-period") ?? null;
  periodsEl.innerHTML = html;
  if (pinned) {
    const button = periodButton(slot, pinned);
    if (button) rec.readout?.pin(button);
    else rec.readout?.restore();
  }
  restoreFocus(slot, focused, "button[data-period]", "data-period");
}

function usageStatus(rec) {
  const periods = [...rec.usage.values()];
  if (rec.loading) return ["读取中", "partial"];
  if (!periods.some(item => safe(item.exact))) return ["无已核用量", "partial"];
  return periods.every(item => item.coverage === "complete") ? ["已核用量", "exact"] : ["已核用量 · 部分覆盖", "partial"];
}

function updateUsage(rec, ctx) {
  const k = kit(ctx);
  const slot = rec.slot;
  const rows = usageRows(ctx);
  rec.usage = new Map(rows.map(item => [item.period, item]));
  rec.loading = !ctx.panel?.header && rows.length === 0;
  paintBadge(slot.querySelector(".card-head .source-badge"), usageStatus(rec));
  const periodsEl = slot.querySelector(".glance-periods");
  if (periodsEl) {
    const html = `<div class="ts-usage-grid">${PERIODS.map(([key, label]) =>
      periodCard(k, key, label, rec.usage.get(key), rec.loading)).join("")}</div>`;
    const memo = memoFor(periodsEl);
    if (memo.get("grid") !== html) {
      repaintGrid(rec, periodsEl, html);
      memo.set("grid", html);
    }
  }
  refreshOpen(rec);
}

const usageRecords = new WeakMap();

function initUsage(slotEl, ctx) {
  const head = slotEl.querySelector(".card-head");
  if (head && !head.querySelector(".v3-strip-meta")) {
    const badge = head.querySelector(".source-badge");
    if (badge) badge.insertAdjacentHTML("beforebegin", STRIP_META);
    else head.insertAdjacentHTML("beforeend", STRIP_META);
  }
  let band = slotEl.querySelector("#ov-r1b-band");
  if (!band) {
    slotEl.insertAdjacentHTML("beforeend", BAND_HTML);
    band = slotEl.querySelector("#ov-r1b-band");
  }
  // One-time setup, not a switch path: drop the A-54 four-line placeholder so the idle band is 0 × 0.
  if (band) band.textContent = "";
  const rec = {
    slot: slotEl, band, ctx, gen: 0, disposing: false, usage: new Map(), loading: true,
    shown: null, popoverHtml: "", readout: null, abort: new AbortController(),
  };
  if (band && typeof ctx.shell?.readout === "function") {
    // The shell registers hover, focus, click and keydown on this one slot node (H07 parity).
    rec.readout = ctx.shell.readout(slotEl, {
      captionEl: null, bandEl: band, triggers: "button[data-period]",
      render: (trigger, event) => popover(rec, trigger, event),
    });
    slotEl.ownerDocument?.addEventListener?.("pointerdown", event => {
      if (!slotEl.contains(event.target)) rec.readout?.restore();
    }, { signal: rec.abort.signal });
  }
  usageRecords.set(slotEl, rec);
  return rec;
}

function teardownUsage(rec) {
  rec.readout?.destroy();
  rec.readout = null;
  rec.abort.abort();
  usageRecords.delete(rec.slot);
}

// Band 2. The loader disposes and remounts on every render, so state lives per slot element and a
// dispose only tears down when no remount follows within the same task (spec §3.2).
export function renderUsageSummary(slotEl, ctx) {
  if (!slotEl) return { dispose() {}, activate() {}, deactivate() {} };
  const rec = usageRecords.get(slotEl) ?? initUsage(slotEl, ctx);
  rec.gen += 1;
  rec.disposing = false;
  rec.ctx = ctx;
  if (ctx?.cards) updateUsage(rec, ctx);
  else paintBadge(slotEl.querySelector(".card-head .source-badge"), ["共享卡片模块未加载", "partial"]);
  const gen = rec.gen;
  return {
    dispose() {
      rec.disposing = true;
      queueMicrotask(() => {
        if (rec.disposing && rec.gen === gen) teardownUsage(rec);
      });
    },
    deactivate() { rec.readout?.restore(); },
    activate() {},
  };
}
