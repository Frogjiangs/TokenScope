// V3 · 三厂独立纵柱矩阵版 — Anthropic and Google provider pages (Stage 3 Worker 2).
// Plan of record: panel/integration/providers/a55/designs/v3-design-spec.md §4,
// bound by v3-binding-notes.md BN-2, BN-3, BN-5 and BN-6.
//
// - ctx is the loader's prototype-chain context. Every paint re-reads
//   ctx.schemeB, ctx.agObs and ctx.panel; nothing is copied out of it.
// - Native percentages and window-specific model estimates are separate.
//   An estimate needs a fresh observation of the same window in the selected account.
//   The only sum here is the already-incurred subagent usage of one account.
// - Accounts are resolved by slot with Array#find, never by array position.
// - Google rows without a pool key are model gaps: they are never counted or
//   drawn as pools.
// - A region is rewritten only when its markup changes, and focus returns to
//   the same control. deactivate() leaves content and scroll position alone.
import {
  glanceReason, nearDay, formatTokens as baseTokens, number as baseNumber,
  windowLabel as baseWindow, modelSeries as baseSeries, googleFamily,
} from "../../t3-dashboard.js";
import {
  percentText, poolName, poolNames, renderQuotaHistoryChart, renderTokenFlowChart,
} from "./charts-wiring.js";
import { countOf } from "../../usage-hold.js";
import { unread } from "../../last-parts.js";
import { basisText, claudeFigureId, claudeGaps, claudeLimit, googleGaps, leftText, listedClaudeScope, partialWhy, quotaWords, googleFigureId, tighterLimit, tighterText, usedSince } from "../../quota-figures.js";
import {
  UNIFIED_FORECAST_COPY as copy, basisLabel, formatDualWindowNotice, formatExclusiveNotice,
  formatForecastUsd, formatRoundUsdInterval, priceTierLabel, tierLabel,
} from "../../unified-forecast.js";

const SCHEME_ROUTE = "/api/v1/claude/scheme-b";
const OBSERVATION_ROUTE = "/api/v1/t3/antigravity/observations";
const BOOTSTRAP_ROUTE = "/api/v1/overview/bootstrap";
const NEON = "gemini-4-neon";

// Appendix A: W4 C1 codes that glanceReason lacks (wording of overview-dashboard.js).
const V3_REASONS = new Map(Object.entries({
  loading: "正在读取…", balance_unavailable: "当前额度余额不可用", mapping_unavailable: "模型与额度池映射尚未证实",
  model_unknown: "未上报模型名称", refresh_pending: "后台正在刷新最新快照", refresh_failed: "刷新失败，保留同代上次有效数据",
  openai_coverage_unknown: "OpenAI 覆盖状态待确认", anthropic_coverage_unknown: "Anthropic 覆盖状态待确认",
  google_coverage_unknown: "Google 覆盖状态待确认", native_coverage_unknown: "原生来源覆盖状态待确认",
  pending_usage: "存在待核实的来源重叠用量", undated_turn: "存在缺少时间戳的记录，未计入分桶",
  t3_hourly_buckets: "T3 仅提供 60 分钟小时桶，不拆分钟", estimate_unavailable: "OpenAI 估算层不可用",
  t3_overlap_excluded: "T3 重叠未计入", pool_unavailable: "模型限额未确认",
}));
// Instance codes of the local Antigravity cache, worded as t3-dashboard.js limitReasons.
const AG_REASONS = new Map(Object.entries({
  settings_missing: "未找到 T3 配置", settings_invalid: "T3 配置格式有误", settings_unreadable: "无法读取 T3 配置",
  path_blocked: "来源路径不可用", invalid_instance: "实例标识无效", disabled: "实例已停用", not_ready: "实例尚未就绪",
  cache_missing: "未找到额度缓存", cache_invalid: "缓存格式有误", cache_unreadable: "无法读取缓存",
  instance_mismatch: "缓存与实例不匹配", not_probed: "T3 尚未探测额度", needs_usage_access: "T3 尚未获得用量读取权限",
  unsupported: "此实例不支持额度读取", probe_failed: "T3 探测失败", invalid_limits: "额度格式有误",
  no_windows: "来源未提供额度窗口", read_failed: "本机观测库读取失败",
}));

const ACCOUNTS = Object.freeze([["school", "an-r1a"], ["personal", "an-r1b"]]);
const ACCOUNT_NAMES = new Map([["school", "机构"], ["personal", "个人"]]);
const AN_SLOTS = ["#an-r1a", "#an-r1b", "#an-r2a", "#an-r2b"];
const GG_SLOTS = ["#gg-r1a", "#gg-r1b", "#gg-r2a", "#gg-r2b"];
// Spec §4.2 order for the pools below the 7-day all-model ring; anything else follows.
const SCOPE_ORDER = ["five_hour", "weekly_opus", "weekly_sonnet", "weekly_scoped", "weekly_oauth_apps", "weekly_cowork"];
// Appendix B: plain names, never letter codes. One rule for cards, pool rows and legends (charts-wiring.js).
const WEEKLY_ALL = poolName("weekly_all");
const FIVE_HOUR = poolName("five_hour");
const DEDICATED = new Set(["weekly_opus", "weekly_sonnet", "weekly_scoped", "weekly_oauth_apps", "weekly_cowork"]);
// Source names of providers.js claudeSources.
const SOURCES = new Map([
  ["t3_provider_log", "T3 事件"], ["t3_seed_csv", "T3 存档"], ["claude_config_cache", "本地快照"],
  ["desktop_plan_history", "Desktop"], ["transcript_limit_event", "触顶记录"], ["side_call", "原生记录"],
]);
const FAMILIES = new Map([
  ["opus", { modelId: "claude-opus-5-6", label: "Opus 5.6" }],
  ["fable", { modelId: "claude-fable-5-2", label: "Fable 5.2" }],
]);
// Effort labels describe usage only. They confer no model-to-quota binding.
const MODEL_NAMES = new Map([[NEON, "Gemini 4 Neon"],
  ...["low", "medium", "high", "xhigh"].map((level, i) =>
    [NEON + "-" + level, "Gemini 4 Neon · " + ["Low", "Medium", "High", "xHigh"][i]])]);
// "Opus 5.6" for claude-opus-5-6; an id of another form stays as it is.
const modelName = id => MODEL_NAMES.get(id) ?? id.replace(/^claude-([a-z])([a-z]+)-(\d+)(?:-(\d{1,2}))?$/,
  (_, first, rest, major, minor) => `${first.toUpperCase()}${rest} ${major}${minor ? "." + minor : ""}`);
const PERIODS = [["today", "今日"], ["yesterday", "昨日"], ["7d", "近 7 天"]];

const finite = Number.isFinite;
const at = value => typeof value === "number" ? value : Date.parse(value);
const safe = n => Number.isSafeInteger(n) && n >= 0;
const clampPct = n => n < 0 ? 0 : n > 100 ? 100 : n;
const compare = (a, b) => String(a ?? "") < String(b ?? "") ? -1 : String(a ?? "") > String(b ?? "") ? 1 : 0;
const sourceName = code => SOURCES.get(code) ?? "原生";
const accountName = (ctx, account) => ctx.accountLabels?.[account] ?? ACCOUNT_NAMES.get(account) ?? account;

// One percentage rule with the overview: a sliver never reads as a false 0% or 100%.
const pct0 = percentText;

const formatters = new Map();
function timeFormat(tz, options) {
  const key = String(tz ?? "") + JSON.stringify(options);
  let format = formatters.get(key);
  if (!format) {
    try { format = new Intl.DateTimeFormat("zh-CN", { timeZone: tz, hourCycle: "h23", ...options }); }
    catch { format = new Intl.DateTimeFormat("zh-CN", { hourCycle: "h23", ...options }); }
    formatters.set(key, format);
  }
  return format;
}
// Absolute instants only: without a timer a relative countdown would go stale.
const clock = (tz, value) => finite(at(value))
  ? timeFormat(tz, { hour: "2-digit", minute: "2-digit" }).format(at(value)) : "未记录";
// A date and its clock stay on one line ("12/14 01:17"); lists of stamps still wrap between items.
const dateClock = (tz, value) => finite(at(value))
  ? timeFormat(tz, { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit" }).format(at(value))
    .replace(/\s+/g, "\u00a0") : null;
function nextReset(tz, value, now) {
  const time = at(value);
  if (!finite(time)) return "未报告";
  // An hour from now and next week must not look alike.
  const near = nearDay(time, tz, now);
  return near ? `${near}\u00a0${clock(tz, time)}` : time > now ? dateClock(tz, value) : `${dateClock(tz, value)} 已过`;
}
// Same-day stamps stay short ("快照 18:04"); a stamp from another day keeps its date on one line.
const dayKey = (tz, value) => timeFormat(tz, { year: "numeric", month: "2-digit", day: "2-digit" }).format(at(value));
function stampFor(tz, value, now) {
  const time = at(value);
  if (!finite(time)) return null;
  return dayKey(tz, time) === dayKey(tz, now) ? clock(tz, time) : dateClock(tz, time);
}
// A pool's own source time ("读数 18:04"); a missing stamp stays null rather than borrowing one.
const readStamp = (tz, value, now) => {
  const stamp = stampFor(tz, value, now);
  return stamp ? `读数\u00a0${stamp}` : null;
};

const reason = code => V3_REASONS.get(code) ?? AG_REASONS.get(code) ?? glanceReason(code);
const reasons = (codes, fallback) => [...new Set(codes?.length ? codes : [fallback])].map(reason).join("；");

function routeGap(ctx, route) {
  const header = ctx.store?.header?.(route);
  const outcome = ctx.store?.outcome?.(route);
  const code = header?.reasons?.[0]
    ?? (outcome?.status === "failed" || outcome?.status === "unavailable" ? outcome.reason : null);
  return code ? reason(code) : null;
}

function coverageSuffix(coverage) {
  return coverage === "partial" ? " · 部分覆盖" : coverage === "unavailable" ? " · 来源不可用" : "";
}

function paintContext(ctx) {
  const format = ctx.format ?? {};
  return {
    now: Date.now(), tz: ctx.tz, e: ctx.cards.escHtml,
    tokens: n => (format.formatTokens ?? baseTokens)(n),
    exact: n => (format.number ?? baseNumber)(n),
    window: seconds => (format.windowLabel ?? baseWindow)(seconds),
    series: id => (format.modelSeries ?? baseSeries)(id),
  };
}

// Region cache (spec §3.2): skip identical markup, keep keyboard focus on rewrite.
function regionWriter() {
  const written = new WeakMap();
  function write(el, html) {
    if (!el || written.get(el) === html) return false;
    const doc = el.ownerDocument;
    const active = doc?.activeElement;
    const key = active && active !== el && el.contains?.(active)
      ? active.closest?.("[data-v3-focus]")?.getAttribute("data-v3-focus") : null;
    el.innerHTML = html;
    written.set(el, html);
    if (key && !el.contains?.(doc.activeElement)) {
      for (const node of el.querySelectorAll?.("[data-v3-focus]") ?? []) {
        if (node.getAttribute("data-v3-focus") !== key) continue;
        node.focus?.({ preventScroll: true });
        break;
      }
    }
    return true;
  }
  write.seed = (el, html) => { if (el) written.set(el, html); };
  return write;
}

// The divider sits once at the end of the view and re-labels the legacy ledger below.
function ledger(rootEl, write, html) {
  const find = () => rootEl.querySelector(".v3-ledger[data-v3-ledger]");
  const el = find();
  if (el) {
    write(el, html);
    return;
  }
  rootEl.insertAdjacentHTML("beforeend", `<div class="v3-ledger" data-v3-ledger>${html}</div>`);
  write.seed(find(), html);
}

// The detailed tables below a view are drawn by another part of the page.
function tell(rootEl, name, detail) {
  const EventCtor = rootEl.ownerDocument?.defaultView?.CustomEvent ?? globalThis.CustomEvent;
  if (typeof rootEl.dispatchEvent === "function" && EventCtor) rootEl.dispatchEvent(new EventCtor(name, { bubbles: true, detail }));
}

// Initial readiness only (BN-5): later range loading belongs to the chart wiring.
function settle(rootEl, selectors) {
  for (const selector of selectors) rootEl.querySelector(selector)?.removeAttribute("aria-busy");
}

// Keep the card and its model list on the same selected reading, including a retained quote.
function forecastWindow(ctx, figure, name) {
  const selected = figure && ctx.conversions.unified(figure);
  let gap = "";
  if (!figure) gap = copy.no_verified_readings;
  else if (!selected) gap = ctx.conversions.unifiedFailed?.(figure.provider) ? copy.error : copy.unmatched;
  else if (selected.state === "t4") gap = selected.reasonText;
  else if (selected.state === "pool_only") gap = "这个额度没有按模型换算";
  return { figure, name, selected, gap };
}

function forecastReading(selected, v) {
  const { pool } = selected;
  const stamp = stampFor(v.tz, pool.observedAt, v.now);
  const left = leftText(pool.remainingPercent);
  return [selected.previous && copy.previous, left && "余 " + left, stamp && "读数 " + stamp].filter(Boolean).join(" · ");
}

function forecastValues({ figure, name, selected, gap }, modelId, v) {
  const t = told(figure, v);
  const model = selected?.state === "ready" ? selected.modelsById.get(modelId) : null;
  if (!model || model.confidenceTier === "T4") return {
    badgeText: selected?.state === "t4" || model?.confidenceTier === "T4" ? tierLabel("T4") : "官方额度",
    primaryLabel: "官方剩余额度", primaryValue: t.text, primarySub: name,
    secondaryLabel: t.shown ? "下次重置" : t.note ? "重置前" : "", secondaryValue: t.shown ? t.resets : t.note,
    statusNote: gap || "这个模型暂无换算",
  };
  return {
    badgeText: tierLabel(model.confidenceTier), primaryLabel: "预计剩余 Token",
    primaryValue: "约 " + v.tokens(model.leftTokens), primaryExact: `预计剩余 ${v.exact(model.leftTokens)} Token`,
    primarySub: [name, forecastReading(selected, v)].filter(Boolean).join(" · "),
    secondaryLabel: "整轮", secondaryValue: "约 " + v.tokens(model.roundTokens),
    // The badge already says "measured in this round" and "worked out from the shared limit".
    statusNote: [!["calibrated", "pool_extrapolated"].includes(model.basisCode) && basisLabel(model.basisCode), selected.previous && t.ring === "live" && "当前余 " + t.text,
      "重置 " + t.resets].filter(Boolean).join(" · "),
  };
}

// Text rows sit outside the full-card links. All values come from the selected model itself.
function forecastRows(windows, v) {
  const { e } = v;
  const head = `<table><thead><tr><th scope="col">只用这个模型</th><th scope="col">剩余 Token</th><th scope="col">整轮 Token</th>`
    + `<th scope="col">折合 API 价<small>剩余 / 整轮（90% 可能的范围）</small></th></tr></thead><tbody>`;
  const sections = windows.map(({ name, selected, gap }) => {
    if (!selected) return `<p>${e(name)} · ${e(gap)}</p>`;
    const { pool } = selected;
    const caption = [name, tierLabel(pool.poolConfidenceTier), forecastReading(selected, v),
      "预估截至 " + stampFor(v.tz, selected.asOf, v.now), gap].filter(Boolean).join(" · ");
    const models = pool.models.map(model => {
      if (model.confidenceTier === "T4") return `<tr><th scope="row">${e(modelName(model.modelId))}</th><td colspan="3">${e(tierLabel("T4"))}</td></tr>`;
      const basis = basisLabel(model.basisCode)
        + (model.basisCode === "calibrated_ratio" ? ` ${model.multiplierBeta}×` : "");
      const price = model.priceTier === "exact_official" || model.basisCode === model.priceTier ? "" : ` · ${priceTierLabel(model.priceTier)}`;
      const tokens = n => `<td><span aria-label="${e(`精确 ${v.exact(n)} Token`)}">${e(v.tokens(n))}</span></td>`;
      return `<tr><th scope="row">${e(modelName(model.modelId))}<small>${e(basis + price)}</small></th>${tokens(model.leftTokens)}${tokens(model.roundTokens)}`
        + `<td>${e(formatForecastUsd(model.leftUsd))} / ${e(formatForecastUsd(model.roundUsd.value))}`
        + `<small>${e(formatForecastUsd(model.roundUsd.low90))}–${e(formatForecastUsd(model.roundUsd.high90))}</small></td></tr>`;
    }).join("");
    const interval = selected.state === "pool_only" && formatRoundUsdInterval(pool.poolRoundUsd);
    return `<section data-figure-id="${e(pool.figureId)}"><h4>${e(caption)}</h4>`
      + (interval ? `<p>${e(copy.interval)} ${e(interval)}</p>` : "")
      + (models && head + models + "</tbody></table>") + "</section>";
  }).join("");
  if (!sections) return "";
  const notices = [windows.length > 1 && formatDualWindowNotice(),
    windows.some(row => row.selected?.pool.models.length > 1) && formatExclusiveNotice()].filter(Boolean).join("");
  return `<div class="v3-forecasts"><h3>换成各个模型</h3>`
    + (notices ? `<p>${e(notices)}</p>` : "") + sections + "</div>";
}

// ---------------------------------------------------------------- Anthropic

// The limit that holds one family beside the one of its account.
const dedicatedName = family => family + " 专用";
const rowName = (scope, model) => {
  const name = poolName(scope, model);
  return scope === "weekly_scoped" ? name.replace(/^([A-Z][a-z]+) 7 天额度$/, (_, family) => dedicatedName(family)) : name;
};

const rank = scope => SCOPE_ORDER.includes(scope) ? SCOPE_ORDER.indexOf(scope) : SCOPE_ORDER.length;

function dashOf(scope) {
  return scope === "weekly_all" ? "weekly" : DEDICATED.has(scope) ? "dedicated" : "solid";
}

// The six words of a figure and when it resets. The figure has all of it; the packets of this page only name the pools.
function told(figure, v) {
  const words = quotaWords(figure, value => stampFor(v.tz, value, v.now) ?? "");
  const resets = !figure || figure.state === "none" ? "未报告" : words.note && words.shown ? words.note : nextReset(v.tz, figure.resetsAt, v.now);
  return { ...words, resets, seen: words.ring === "live" ? `观测\u00a0${stampFor(v.tz, figure.readAt, v.now)}` : "" };
}

function anthropicBadge(ctx, account, data, loaded, usable, v) {
  if (!loaded) {
    const gap = routeGap(ctx, SCHEME_ROUTE);
    return { tone: gap ? "warning" : "partial", text: gap ?? "读取中" };
  }
  const header = ctx.schemeB?.header;
  if (data.unconfirmed) return { tone: "partial", text: `正在确认账户 · ${stampFor(v.tz, header?.asOf, v.now)} 的读数` };
  if (header?.refreshState === "failed") return { tone: "warning", text: "刷新失败，保留同代上次有效数据" };
  if (usable) {
    if (data.reasons?.includes("collector_lag") && data.pools?.some(p => p.withdrawalReason === "no_valid_until"))
      return { tone: "partial", text: "正在补采" };
    const gaps = claudeGaps(ctx.figures, account, partialWhy(data.state, data.reasons), reason), time = clock(v.tz, header?.asOf);
    if (gaps.length) return { tone: "partial", text: `${gaps.join("、")} · ${time}` };
    // Some plans report no session limit. The card has no row for it, so the head names it, without a warning.
    const session = ctx.figures.get(claudeFigureId(account, "five_hour"));
    return { tone: "official", text: `更新于 ${time}${!session || session.state === "none" ? " · 没有 5 小时读数" : ""}` };
  }
  return { tone: "warning", text: reasons(data.reasons, data.state) };
}

// Confirmed that nothing is left, as on the overview. An old zero stays "上次 0%".
const spent = figure => figure?.state === "current" && figure.left === 0;

// The account's lead ring: the 7-day all-model pool, or Organization's 5-hour pool.
function weeklyMeter(ctx, figure, source, why, v, label) {
  const t = told(figure, v);
  return ctx.cards.renderBalanceOverview({ remainingPercent: t.shown ? figure.left : null, state: t.ring, label: `${label} ${spent(figure) ? "已用完" : t.text}`,
    meta: [t.shown ? "" : t.note, ...(figure ? [source, t.seen] : [why])].filter(Boolean).join(" · "),
    resetsAtLabel: figure ? t.resets : "" });
}

function poolRow(figure, scope, name, source, i, account, pressed, v, shared = null) {
  const { e } = v, t = told(figure, v);
  const value = spent(figure) ? "已用完" : t.shown ? `${t.ring === "live" ? "余 " : ""}${t.text} · 已用 ${leftText(100 - figure.left)}` : t.text;
  const reset = figure.resetsAt == null ? t.resets : at(figure.resetsAt) > v.now ? t.resets + " 重置" : `${dateClock(v.tz, figure.resetsAt)} 已到重置时刻`;
  const held = shared && t.ring === "live" && quotaWords(shared, String).ring === "live" && shared.left < figure.left ? `还受共用的 ${leftText(shared.left)} 限制` : "";
  const meta = [t.shown ? "" : t.note, held, reset, source, t.seen].filter(Boolean).join(" · ");
  // A missing reading keeps an empty track: no fill is drawn for it.
  const fill = t.shown ? `<i style="--v3-fill:${Math.round(clampPct(figure.left) * 10) / 10}%"></i>` : "";
  return `<button type="button" class="v3-pool-row" data-v3-pool-index="${i}" data-v3-focus="${account}:pool:${i}" data-state="${t.ring}"${t.ring === "live" && figure.left <= 10 ? " data-low" : ""}${spent(figure) ? " data-spent" : ""} aria-pressed="${pressed}" aria-controls="an-r2a">`
    + `<i class="v3-pool-swatch" data-dash="${dashOf(scope)}" aria-hidden="true"></i>`
    + `<span class="v3-pool-name">${e(name)}</span>`
    + `<span class="v3-pool-bar" aria-hidden="true">${fill}</span>`
    + `<span class="v3-pool-val">${e(value)}</span>`
    + `<span class="v3-pool-meta">${e(meta)}</span></button>`;
}

// The other limit of the account, if that one leaves less for this model now.
function tighterNote(ctx, figure, modelId, v) {
  const unified = ctx.conversions.unifiedEnabled?.(figure?.provider);
  const least = tighterLimit(ctx.figures, figure, row => {
    if (unified) {
      const made = ctx.conversions.unified(row);
      return made && !made.previous ? made.modelsById?.get(modelId)?.leftTokens : null;
    }
    const made = ctx.conversions.of(row);
    return !made?.same ? null : row.provider === "google" ? made.leftTokens : made.models.find(item => item.modelId === modelId)?.leftTokens;
  });
  return tighterText(least, v.tokens);
}

const withNote = (values, note) => ({ ...values, statusNote: [values.statusNote, note].filter(Boolean).join(" · ") });

// What was used after an old reading has been taken off: the line above the Tokens says so, and no line is added for it.
function leftLabel(made, v) {
  const since = usedSince(made, v.tokens);
  return !since ? "预计剩余 Token" : made.usedUp ? since : `已扣${since}，剩余 Token`;
}

// The card of a model shows the limit that counts now, by the rule of the overview (claudeLimit).
function familyCell(ctx, account, family, v, windows) {
  const { e } = v, { modelId, label } = FAMILIES.get(family);
  const figure = claudeLimit(ctx.figures, account, family), t = told(figure, v);
  const made = windows ? null : ctx.conversions.of(figure);
  const shared = claudeLimit(ctx.figures, account), own = figure !== shared, fable = family === "fable";
  // Fable has a limit of its own beside the one of the account. The card names the one that counts now, as the row above does.
  const name = fable ? own ? dedicatedName("Fable") : figure ? accountName(ctx, account) + "共用" + (figure.minutes === 300 ? " 5 小时" : "") : ""
    : own ? `${label.split(" ")[0]} 7 天额度` : figure ? figure.minutes === 300 ? "5 小时额度" : "7 天额度" : "";
  const other = !fable ? null : own ? shared
    : ctx.figures.all().find(row => row.id.startsWith(`claude.${account}.7d.scoped-`) && row.id.includes(family));
  const lower = ["current", "idle", "last"].includes(other?.state) && figure?.left < other.left;
  const counts = fable && figure ? `按${lower ? "较低的" : ""}${own ? "专用" : "共用"}额度算` : "";
  const model = made?.models.find(item => item.modelId === modelId);
  const reading = windows?.get(figure?.id) ?? forecastWindow(ctx, null, "");
  const limited = `受${/^[A-Z\d]/.test(name) ? " " : ""}${name}${fable ? "额度" : ""}限制`;
  const estimate = windows && forecastValues(fable ? { ...reading, name } : reading, modelId, v), tighter = tighterNote(ctx, figure, modelId, v);
  const values = windows ? estimate.primaryExact ? withNote(withNote(estimate, counts), tighter) : estimate
    : safe(model?.leftTokens) && safe(model.roundTokens) && model.leftTokens <= model.roundTokens ? {
    badgeText: `${name}${fable ? "余" : ""} ${basisText(figure, made, value => stampFor(v.tz, value, v.now))}`,
    primaryLabel: leftLabel(made, v), primaryValue: "约 " + v.tokens(model.leftTokens), primaryExact: `预计剩余 ${v.exact(model.leftTokens)} Token`,
    secondaryLabel: "整轮", secondaryValue: "约 " + v.tokens(model.roundTokens), statusNote: [`重置 ${t.resets}`, counts || "按这份额度估算", tighter].filter(Boolean).join(" · "),
  } : t.shown ? {
    badgeText: "官方额度", primaryLabel: "剩余额度", primaryValue: t.text, primarySub: limited,
    secondaryLabel: "下次重置", secondaryValue: t.resets,
    statusNote: !own && ctx.heroStatus !== "failed" && ctx.conversions.awaited(figure) ? "Token 换算中" : "",
  } : { primaryLabel: "剩余额度", primaryValue: t.text, primarySub: name && limited,
    secondaryLabel: t.note ? "重置前" : "", secondaryValue: t.note };
  const card = ctx.cards.renderHeroModelCard({
    provider: "anthropic", modelId, label, seriesClass: v.series(modelId), ...values,
  });
  const basis = [`${label} · ${accountName(ctx, account)}`, values.badgeText,
    values.primaryExact || `${values.primaryLabel} ${values.primaryValue}`, values.primarySub,
    `${values.secondaryLabel} ${values.secondaryValue}`.trim(), values.statusNote, "查看各账户额度"]
    .filter(Boolean).join(" · ");
  return `<div class="v3-cell" data-v3-card="anthropic:${account}:${family}">${card}`
    + `<a class="v3-basis" href="#claude-pools" data-v3-account="${account}" data-v3-focus="${account}:${family}" aria-label="${e(basis)}"></a></div>`;
}

function subagentNote(models, v) {
  if (!Array.isArray(models) || !models.length) return "子代理未报告";
  let incurred = 0, counted = 0;
  for (const item of models) {
    if (!safe(item?.subagent)) continue;
    incurred += item.subagent;
    counted += 1;
  }
  if (!counted || !Number.isSafeInteger(incurred)) return "子代理未报告";
  const text = v.tokens(incurred);
  return counted === models.length ? `其中子代理 ${text}`
    : `其中子代理至少 ${text}（${models.length - counted} 个模型未报告）`;
}

// What Claude Code used on its own, which the 48 hours have too. The link beside it leads to what it was for.
function sideNote(models, v) {
  const own = (models ?? []).filter(item => safe(item?.side));
  return own.length ? `后台调用 ${v.tokens(own.reduce((sum, item) => sum + item.side, 0))}（${formatForecastUsd(own.reduce((sum, item) => sum + item.sideUsd, 0))}）` : "";
}

// What the account used since midnight, from the same reading as its 48 hours. A reading of yesterday says nothing about today.
function usedToday(data, asOf, v) {
  const readAt = at(data.flow?.at?.(-1)?.to ?? asOf), models = data.models48h ?? [];
  if (!finite(readAt) || dayKey(v.tz, readAt) !== dayKey(v.tz, v.now)) return null;
  return models.every(item => safe(item?.today)) ? models.reduce((sum, item) => sum + item.today, 0) : null;
}

function anthropicFoot(ctx, account, data, state, v) {
  const { e } = v;
  const known = state.usable && safe(data.exact48h);
  const period = (label, tokens, missing) => `<span class="v3-foot-period">`
    + `<span class="v3-foot-label">${label}${known && data.partial48h ? coverageSuffix("partial") : ""}</span>`
    + `<strong class="v3-foot-value"${safe(tokens) ? ` aria-label="${e(`精确 ${v.exact(tokens)} Token`)}"` : ""}>${e(safe(tokens) ? v.tokens(tokens) : missing)}</strong></span>`;
  const none = !state.loaded ? "读取中" : "未核";
  // One entry for each part of the 48 hours that is named on its own.
  const note = [
    state.loaded && !state.usable ? state.why : "",
    state.usable ? "近 48 小时" + subagentNote(data.models48h, v) : "",
    state.usable ? sideNote(data.models48h, v) : "",
  ].filter(Boolean).join(" · ");
  // Without an account there is no table to go to. The note in its place says why.
  const link = state.absent ? "" : `<a class="v3-link" href="#claude-recent-title" data-v3-usage="${account}"${state.waits ? ' aria-busy="true"' : ""}>${state.waits ? "正在核对账户" : "各模型用量 ↓"}</a>`;
  return `<footer class="v3-foot" data-v3-foot="${account}">`
    + period("今日", known ? usedToday(data, ctx.schemeB?.header?.asOf, v) : null, known ? "等新读数" : none)
    + period("近 48 小时", known ? data.exact48h : null, none)
    + `<div class="v3-share"><span>${e(note)}</span>${link}</div>`
    + "</footer>";
}

// A published offer that counts for this account now. The estimates on the page already include it.
function offerNote(ctx, account, v) {
  const offer = ctx.heroEstimates?.anthropic?.accounts?.find(item => item.slot === account)?.offer;
  if (!(at(offer?.until) > v.now) || !(offer.factor > 0)) return "";
  const counts = offer.factor === 2 ? "一半" : ` ${Math.round(100 / offer.factor)}%`;
  return `<p class="v3-pool-note" data-v3-offer>${v.e(`官方活动：到 ${dateClock(v.tz, offer.until)} 前，用量只算${counts}`)}</p>`;
}

function anthropicPillar(ctx, account, id, filter, v, asked) {
  const { e } = v;
  const data = ctx.schemeB?.accounts?.find(item => item?.slot === account);
  const loaded = data?.state != null;
  const usable = loaded && Boolean(data.scopeKey) && (data.state === "ready" || data.state === "partial");
  const why = !loaded ? (routeGap(ctx, SCHEME_ROUTE) ?? "正在读取本机原生额度快照") : usable ? "" : reasons(data.reasons, data.state);
  const state = { loaded, usable, why, waits: asked === account,
    absent: data?.state === "missing" && !unread(ctx.store?.header?.(SCHEME_ROUTE)) };
  const name = accountName(ctx, account);
  const badge = anthropicBadge(ctx, account, data, loaded, usable, v);
  const head = `<h2 id="${id}-h">${e(name)} · Anthropic</h2><span class="source-badge ${badge.tone}">${e(badge.text)}</span>`;

  // The figures say which pools there are. The packet of this page adds where each was read.
  const school = account === "school", leadScope = school ? "five_hour" : "weekly_all", leadId = claudeFigureId(account, leadScope);
  const scopeOf = figure => figure.minutes === 300 ? "five_hour" : figure.id === claudeFigureId(account, "weekly_all") ? "weekly_all"
    : "weekly_" + figure.id.split(".").at(-1).split("-")[0];
  const pools = ctx.figures.all().filter(figure => figure.provider === "anthropic" && figure.slot === account)
    .map(figure => ({ figure, scope: scopeOf(figure) })).filter(pool => listedClaudeScope(account, pool.scope));
  const facts = figure => data?.pools?.find(pool => claudeFigureId(account, pool.scope, pool.model) === figure?.id);
  const source = figure => sourceName(facts(figure)?.source);
  // Organization leads with its one valid pool, the 5-hour one, and still lists it below: that row is its account filter.
  const rest = pools.filter(pool => school || pool.figure.id !== leadId).sort((a, b) => rank(a.scope) - rank(b.scope) || compare(a.scope, b.scope));
  const leadName = poolName(leadScope);
  const meters = `<div class="v3-meters" data-v3-meters="1">${weeklyMeter(ctx, ctx.figures.get(leadId), source(ctx.figures.get(leadId)),
    why || `本户快照没有${school ? " " : ""}${leadName}读数`, v, leadName)}</div>`;

  const pressed = filter === account;
  const rows = rest.map(({ figure, scope }, i) => poolRow(figure, scope, rowName(scope, facts(figure)?.model ?? figure.id), source(figure), i, account, pressed, v,
    scope === "weekly_scoped" ? claudeLimit(ctx.figures, account) : null)).join("");
  const empty = !usable ? why : school ? `本户快照没有 ${FIVE_HOUR}读数` : `除${WEEKLY_ALL}外没有其他额度读数`;
  // The two cards share four rows. A fifth part would push the foot under the models.
  const list = `<div class="v3-pools" role="group" aria-label="${e(`${name}各份额度 · 点按一条在额度图中只看${name}，再点恢复全部`)}">`
    + offerNote(ctx, account, v) + (rows || `<p class="v3-pool-note">${e(empty)}</p>`) + "</div>";

  // Organization shows Fable only when its snapshot carries a Fable bottleneck row.
  const families = account === "school" && !(usable && data.bottlenecks?.some?.(item => item?.family === "fable"))
    ? ["opus"] : ["opus", "fable"];
  const windows = ctx.conversions.unifiedEnabled?.("anthropic") ? new Map(pools.map(({ figure, scope }) =>
    [figure.id, forecastWindow(ctx, figure, poolName(scope, facts(figure)?.model ?? figure.id))])) : null;
  const cells = families.map(family => familyCell(ctx, account, family, v, windows)).join("");
  const cards = `<div class="v3-cards balance-spotlight" data-v3-cards="an-${account}" data-count="${families.length}">${cells}</div>`;
  const estimates = windows ? `<div class="v3-forecast-group">${cards}${forecastRows([...windows.values()], v)}</div>` : cards;

  return { head, body: meters + list + estimates + anthropicFoot(ctx, account, data, state, v) };
}

function anthropicLedger(ctx, v) {
  // With the two cards above this is what the overview counts for Claude.
  const rest = [["未归属", ctx.schemeB?.unassigned48h], ["其他账户", ctx.schemeB?.otherAssigned48h]]
    .filter(([, tokens]) => safe(tokens) && tokens > 0).map(([name, tokens]) => `${name} ${v.tokens(tokens)} Token`).join("、");
  const extra = rest && `近 48 小时全机${rest} 另列。`;
  // The count of all accounts is the one of the overview. An older one is shown with its time.
  const all = countOf(ctx.panel, "anthropic", "today", value => stampFor(v.tz, value, v.now));
  const together = all ? `<span class="v3-all-today" aria-label="${v.e([`所有账号今日共 精确 ${v.exact(all.exact)} Token`, all.note].filter(Boolean).join("，"))}">所有账号今日共 <b>${v.e(v.tokens(all.exact))}</b> Token${all.note ? v.e(" · " + all.note) : ""}</span>` : "";
  return `<h2>Claude 用量明细</h2><p>${[together, v.e(extra)].filter(Boolean).join(" · ")}</p>`;
}

export function createAnthropicVariantView(rootEl, ctx) {
  const write = regionWriter();
  const charts = new Map();
  let disposed = false, ready = false;
  const find = selector => rootEl.querySelector(selector);
  const filter = () => find("#an-r2a")?.dataset?.v3Filter ?? "all";
  let asked = null;
  const accountKey = slot => ctx.store?.header?.(SCHEME_ROUTE)?.logins?.find(login => login.slot === slot)?.accountKey;

  // The tables below belong to one account at a time, and the link brings those of its own card. The ledger may not know
  // that account yet. Then the page stays where it is until it does. `settled` answers whether it should go there now:
  // not if the link does that itself, nor after the page was scrolled.
  function openTables(slot, target, event) {
    const page = rootEl.ownerDocument?.defaultView, from = page?.scrollY;
    let found = false;
    const card = { slot, target, account: accountKey(slot),
      settled(there) {
        found = there;
        if (asked !== card) return false;
        asked = null;
        if (disposed) return false;
        paint();
        return there && page?.scrollY === from;
      } };
    tell(rootEl, "tokenscope:claude-account", card);
    if (found) return;
    event.preventDefault?.();
    asked = card;
    paint();
  }

  function paint() {
    const v = paintContext(ctx);
    const current = filter();
    // The card itself may learn which account it is while it waits. The next answer of the ledger is matched with that.
    if (asked) asked.account ??= accountKey(asked.slot);
    for (const [account, id] of ACCOUNTS) {
      const slotEl = find("#" + id);
      if (!slotEl) continue;
      const pillar = anthropicPillar(ctx, account, id, current, v, asked?.slot);
      write(slotEl.querySelector(".card-head"), pillar.head);
      write(slotEl.querySelector(".glance-body"), pillar.body);
    }
    ledger(rootEl, write, anthropicLedger(ctx, v));
  }

  function mountCharts() {
    for (const [selector, mount] of [["#an-r2a", renderQuotaHistoryChart], ["#an-r2b", renderTokenFlowChart]]) {
      const slotEl = find(selector);
      if (!slotEl) continue;
      charts.get(slotEl)?.dispose?.();
      charts.set(slotEl, mount(slotEl, ctx));
    }
  }

  function render() {
    if (disposed) return;
    paint();
    if (!ready) {
      // W2 writes the account-filter hand-off once; the chart wiring owns it afterwards.
      for (const selector of ["#an-r2a", "#an-r2b"]) {
        const slotEl = find(selector);
        if (slotEl?.dataset && slotEl.dataset.v3Filter == null) slotEl.dataset.v3Filter = "all";
      }
      settle(rootEl, AN_SLOTS);
      rootEl.setAttribute("data-v3-ready", "");
      ready = true;
    }
    mountCharts();
  }

  function onClick(event) {
    if (disposed) return;
    const target = event.target;
    for (const name of ["data-v3-usage", "data-v3-account"]) {
      const link = target?.closest?.(`[${name}]`);
      if (link) return openTables(link.getAttribute(name), link.getAttribute("href"), event);
    }
    const row = target?.closest?.(".v3-pool-row");
    if (row && rootEl.contains(row)) {
      const account = find("#an-r1a")?.contains(row) ? "school" : find("#an-r1b")?.contains(row) ? "personal" : null;
      if (!account) return;
      const next = filter() === account ? "all" : account;
      for (const selector of ["#an-r2a", "#an-r2b"]) {
        const slotEl = find(selector);
        if (slotEl?.dataset) slotEl.dataset.v3Filter = next;
      }
      mountCharts();
      paint();
      return;
    }
    // BN-5: a filter pill changed the hand-off; bring every pool row's aria-pressed along.
    if (target?.closest?.("[data-filter]")) paint();
  }
  rootEl.addEventListener("click", onClick);

  return {
    render,
    refreshEstimates() { if (!disposed) paint(); },
    activate() {},
    deactivate() {},
    dispose() {
      if (disposed) return;
      disposed = true;
      rootEl.removeEventListener("click", onClick);
      for (const handle of charts.values()) handle?.dispose?.();
      charts.clear();
      rootEl.removeAttribute("data-v3-ready");
    },
  };
}

// ---------------------------------------------------------------- Google

// Which account of the figures an instance is. The figures count the accounts in the order in which they came, the keys of
// the instances are new in every generation: only the readings tell. One of the two packets can be a reading ahead, so
// the end of the round counts as well. An instance that nothing matches has no figure rather than one of another account.
function googleAccount(ctx, instances, instance) {
  if (instances.length < 2) return 0;
  const match = n => instance.pools.reduce((sum, pool) => {
    const figure = ctx.figures.get(googleFigureId(n, pool)), points = [pool.current, ...(Array.isArray(pool.history) ? pool.history : [])];
    if (figure?.left == null) return sum;
    return sum + (points.some(point => at(point?.checkedAt) === at(figure.readAt) && Math.abs(point.remainingPercent - figure.left) < 1e-6) ? 2 : 0)
      + (Math.abs(at(lastPoint(pool)?.resetAt) - at(figure.resetsAt)) <= 5000 ? 1 : 0);
  }, 0);
  const own = instances.indexOf(instance), [best] = instances.map((_, n) => ({ n, score: match(n) }))
    .sort((a, b) => b.score - a.score || Number(b.n === own) - Number(a.n === own));
  return best.score ? best.n : -1;
}

const lastPoint = pool => finite(pool.current?.remainingPercent) ? pool.current
  : (Array.isArray(pool.history) ? pool.history : []).findLast(point => finite(point?.remainingPercent)) ?? null;

function latestEdge(transitions) {
  let latest = null;
  for (const edge of Array.isArray(transitions) ? transitions : []) {
    if (finite(at(edge?.to)) && (!latest || at(edge.to) > at(latest.to))) latest = edge;
  }
  return latest;
}

function edgeText(edge, tz) {
  if (!edge) return "组内共享";
  const delta = finite(edge.deltaPoints) && edge.deltaPoints !== 0
    ? ` ${edge.deltaPoints > 0 ? "+" : "-"}${Math.round(Math.abs(edge.deltaPoints) * 10) / 10} 点` : "";
  return `最近：${reason(edge.kind)}${delta} · ${clock(tz, edge.to)}`;
}

function pickPeriod(rows, key) {
  let best = null;
  for (const row of Array.isArray(rows) ? rows : []) {
    if (row?.period !== key) continue;
    if (!best || at(row.to) > at(best.to) || (at(row.to) === at(best.to) && at(row.from) > at(best.from))) best = row;
  }
  return best;
}

function modelCell(ctx, item, v) {
  const { e } = v;
  const model = item.model ?? "";
  // Antigravity writes a call that compacts the context without a model. Its Tokens count; whose they are is not guessed.
  const label = MODEL_NAMES.get(model) ?? (model || "未记录模型名");
  const known = safe(item.exact);
  const why = reasons(item.reasons, model ? "no_coverage" : "model_unknown");
  const card = ctx.cards.renderHeroModelCard({
    provider: "google", modelId: model, label, seriesClass: v.series(model),
    primaryLabel: "已用 Token", primaryValue: known ? v.tokens(item.exact) : "未核",
    primarySub: known ? "" : why,
    secondaryLabel: "精确", secondaryValue: known ? `${v.exact(item.exact)} Token` : "未核",
    statusNote: model ? "" : "来源没写模型名，多为自动压缩上下文",
  });
  const basis = `${label} · 近 48 小时已核 ${known ? `${v.exact(item.exact)} Token` : `未核 · ${why}`}${model ? "" : " · 来源没写模型名，多为自动压缩上下文"} · Antigravity 调用记录，没有的会话用 T3 轮次 · 查看模型明细`;
  return `<div class="v3-cell" data-v3-card="google:-:${e(model || "unknown")}">${card}`
    + `<a class="v3-basis" href="#t3-model-title" data-v3-model="${e(model)}" data-v3-focus="google:model:${e(model || "unknown")}" aria-label="${e(basis)}"></a></div>`;
}

// Public forecast slots and observation instance keys are different namespaces.
// Group by the figure's own slot, without assigning a price to a local instance.
function googleForecasts(ctx, v) {
  const slots = new Map();
  for (const figure of ctx.figures.all()) {
    if (figure.provider !== "google" || figure.slot !== "gemini") continue;
    const match = /^(google(?:-\d+)?)\.gemini\.(7d|5h)$/.exec(figure.id);
    if (!match) continue;
    const [, slot, kind] = match;
    if (!slots.has(slot)) slots.set(slot, new Map());
    slots.get(slot).set(kind, forecastWindow(ctx, figure, kind === "7d" ? "7 天" : "5 小时"));
  }
  if (!slots.size) return '<p class="v3-gg-inst">尚无可核对的 Gemini 窗口读数</p>';
  return [...slots].sort(([a], [b]) => a.localeCompare(b, "en", { numeric: true })).map(([slot, byKind]) => {
    const windows = [byKind.get("7d"), byKind.get("5h")].filter(Boolean);
    const cards = windows.map(row => `<div class="v3-estimate">${ctx.cards.renderHeroModelCard({
      provider: "google", modelId: NEON, label: `Gemini 4 Neon · ${row.name}`, seriesClass: v.series(NEON),
      ...withNote(forecastValues({ ...row, name: "" }, NEON, v), tighterNote(ctx, row.figure, NEON, v)),
    })}</div>`).join("");
    return `<section class="v3-forecast-group"><h3 class="v3-gg-inst">额度预估${slots.size > 1 ? ` · 实例 ${v.e(slot.split("-")[1] ?? "1")}` : ""}</h3>`
      + `<div class="v3-cards balance-spotlight v3-window-cards">${cards}</div>${forecastRows(windows, v)}</section>`;
  }).join("");
}

// Both limits of the Gemini group, with the words and the Tokens of the overview.
function geminiEstimates(ctx, v) {
  if (ctx.conversions.unifiedEnabled?.("google")) return googleForecasts(ctx, v);
  let converted = false;
  const cards = [["7d", "7 天"], ["5h", "5 小时"]].map(([kind, label]) => {
    const figure = ctx.figures.get("google.gemini." + kind), t = told(figure, v), made = ctx.conversions.of(figure);
    if (!figure || figure.state === "none") return "";
    const ready = safe(made?.leftTokens) && safe(made.roundTokens) && made.leftTokens <= made.roundTokens;
    converted ||= ready;
    return `<div class="v3-estimate">${ctx.cards.renderHeroModelCard({
      provider: "google", label: "Gemini · " + label, seriesClass: v.series(NEON), limit: { state: t.ring, remainingPercent: figure.left },
      ...(ready ? {
        badgeText: basisText(figure, made, value => stampFor(v.tz, value, v.now)), primaryLabel: leftLabel(made, v),
        primaryValue: "约 " + v.tokens(made.leftTokens), primaryExact: `预计剩余 ${v.exact(made.leftTokens)} Token`,
        secondaryLabel: "整轮", secondaryValue: "约 " + v.tokens(made.roundTokens), statusNote: tighterNote(ctx, figure, NEON, v),
      } : t.shown ? {
        badgeText: "官方", primaryLabel: "额度剩余", primaryValue: t.text, secondaryLabel: "重置", secondaryValue: t.resets,
        statusNote: ctx.heroStatus !== "failed" && ctx.conversions.awaited(figure) ? "Token 换算中" : "",
      } : { badgeText: "官方", primaryLabel: "额度剩余", primaryValue: t.text, secondaryLabel: t.note ? "重置前" : "", secondaryValue: t.note }),
    })}</div>`;
  }).join("");
  return cards && `<div class="v3-cards balance-spotlight v3-window-cards${converted ? " v3-gg-estimates" : ""}">${cards}</div>`
    + (cards.split('class="v3-estimate"').length > 2 ? '<p class="v3-pool-note">7 天和 5 小时两项限制同时适用</p>' : "");
}

function googleModels(ctx, v) {
  const { e } = v;
  const panelHeader = ctx.panel?.header;
  const loadingText = routeGap(ctx, BOOTSTRAP_ROUTE) ?? "正在读取 Google 用量";
  const models = (ctx.panel?.models ?? []).filter(row => row?.provider === "google");
  const roster = [...models].sort((a, b) => Number(MODEL_NAMES.has(b.model)) - Number(MODEL_NAMES.has(a.model)));
  // The total of the main card on the overview, not the sum of the models below.
  const used = countOf(ctx.panel, "google", "48h", value => stampFor(v.tz, value, v.now));
  const total = ["近 48 小时 " + (used ? `${v.tokens(used.exact)} Token` : "未核"), used?.note].filter(Boolean).join(" · ");
  const badge = !panelHeader ? { tone: "partial", text: "读取中" }
    : panelHeader.refreshState === "failed" ? { tone: "warning", text: "更新失败 · " + (used ? total : "上次记录") }
    : { tone: used?.note ? "partial" : "exact", text: total };
  const head = `<h2 id="gg-r1a-h">Google 模型用量</h2><span class="source-badge ${badge.tone}">${e(badge.text)}</span>`;
  const cells = roster.map(item => modelCell(ctx, item, v)).join("");
  const rest = used ? used.exact - models.reduce((sum, row) => sum + (safe(row.exact) ? row.exact : 0), 0) : 0;
  const gap = !rest ? "" : used.held ? `合计是 ${used.note}，各模型等新读数`
    : rest > 0 ? `另有 ${v.tokens(rest)} Token 没有按模型分开的记录` : "";
  const note = gap || (cells ? "" : panelHeader ? "近 48 小时暂无模型记录" : loadingText);
  const cards = (cells ? `<div class="v3-cards balance-spotlight" data-v3-cards="gg-models" data-count="${roster.length}">${cells}</div>` : "")
    + (note ? `<p class="v3-pool-note">${e(note)}</p>` : "");

  const periodsLoaded = Boolean(ctx.agObs?.overviewHeader);
  const periods = PERIODS.map(([key, label]) => {
    const row = pickPeriod(ctx.agObs?.usage, key);
    if (row && safe(row.exact)) {
      const seen = row.readAt ? ` · ${stampFor(v.tz, row.readAt, v.now)}` : coverageSuffix(row.coverage);
      return `<span class="v3-foot-period"><span class="v3-foot-label">${e(label + seen)}</span>`
        + `<strong class="v3-foot-value" aria-label="${e(`精确 ${v.exact(row.exact)} Token`)}">${e(v.tokens(row.exact))}</strong></span>`;
    }
    const why = row ? reasons(row.reasons, row.coverage === "unavailable" ? "unavailable" : "no_coverage")
      : periodsLoaded ? "等新读数" : loadingText;
    return `<span class="v3-foot-period"><span class="v3-foot-label">${e(`${label} · ${why}`)}</span><strong class="v3-foot-value">${row ? "未核" : "读取中"}</strong></span>`;
  }).join("");
  const foot = `<footer class="v3-foot" data-v3-foot="google-periods">${periods}</footer>`;

  return { head, body: cards + geminiEstimates(ctx, v) + foot };
}

// `source` is what T3 calls the pool, for one that shares its name with another.
function poolCell(ctx, { pool, index: i, figure, family, source, rank }, v) {
  const { e, tz, now } = v;
  const windowText = v.window(pool.windowSeconds);
  const name = family ? `${family} · ${windowText}` : pool.groupName ?? pool.poolName ?? "Gemini 额度";
  const beside = family ? "" : windowText, origin = family && source ? "来源写作 " + (pool.poolName ?? pool.groupName) : "";
  const t = told(figure, v), point = lastPoint(pool), edge = edgeText(latestEdge(pool.transitions), tz);
  // A pool that is read no more has no figure, only its last point.
  const historical = figure ? [t.text, t.note].filter(Boolean).join(" · ")
    : point ? `${dateClock(tz, point.checkedAt)} · 余 ${leftText(point.remainingPercent)}` : "暂无读数";
  const reset = figure ? t.resets : nextReset(tz, point?.resetAt, now);
  const read = t.ring === "live" ? readStamp(tz, figure.readAt, now) : "";
  const detail = [pool.poolName !== name ? pool.poolName : "", figure ? edge : "", figure && t.shown ? "" : historical,
    "下次重置 " + reset, read].filter(Boolean).join(" · ");
  const basis = [name, family ? "" : windowText, origin, t.shown ? `剩余 ${t.text}` : "", detail, "查看额度明细"].filter(Boolean).join(" · ");
  const resetText = reset === "未报告" ? "重置时间未知" : t.note && t.shown ? reset : "重置 " + reset;
  // Reset and the pool's own reading share one line; a missing reading leaves only the reset.
  const timeText = read ? e(resetText) + '<span class="v3-time-split"> · </span><span>' + e(read) + '</span>' : e(resetText);
  // Among the former readings one line says all of it: the percentage, its time and the reset.
  const line = figure && t.shown ? [t.text, resetText].join(" · ") : historical;
  return `<div class="v3-cell" data-v3-card="google:-:pool:${i}">
    <a class="v3-pool-link" href="#t3-limits" data-v3-focus="google:pool:${i}"${origin ? ` data-origin="${e(origin)}"` : ""} aria-label="${e(basis)}">
      <span class="v3-window-label"><b>${e(name)}</b>${beside ? `<small>${e(beside)}</small>` : ""}</span>
      ${t.shown && rank < 2 ? `<span class="v3-window-value">${ctx.cards.renderBalanceRing({ state: t.ring, remainingPercent: figure.left, size: 38 })}<strong>${e(t.text)}</strong><span>${t.ring === "live" ? "剩余" : ""}</span></span>
        <span class="v3-window-time">${timeText}</span>`
        : `<span class="v3-window-time" data-state="${t.ring}" aria-label="${e(detail)}">${e(line)}</span>`}
    </a></div>`;
}

function instanceText(instance) {
  if (instance.state === "ready") return "就绪";
  if (instance.state === "partial") return `部分可读 · ${reasons(instance.reasons, "partial")}`;
  return `不可用 · ${reasons(instance.reasons, "unavailable")}`;
}

function googlePools(ctx, v, refresh) {
  const { e, tz, now } = v;
  const header = ctx.agObs?.header;
  const poolOrder = (a, b) => compare(a.groupName ?? a.poolName, b.groupName ?? b.poolName)
    || (finite(a.windowSeconds) ? a.windowSeconds : Infinity) - (finite(b.windowSeconds) ? b.windowSeconds : Infinity)
    || compare(a.poolName, b.poolName) || compare(a.poolKey, b.poolKey);
  // BN-3: only rows with a pool key are pools.
  const instances = (Array.isArray(ctx.agObs?.instances) ? ctx.agObs.instances : [])
    .filter(Boolean)
    .map(instance => ({ ...instance, pools: (instance.pools ?? []).filter(pool => pool?.poolKey != null).sort(poolOrder) }))
    .sort((a, b) => compare(a.instanceKey, b.instanceKey));
  let poolCount = 0;
  for (const instance of instances) poolCount += instance.pools.length;

  let tone, text;
  if (!header) {
    const gap = routeGap(ctx, OBSERVATION_ROUTE);
    tone = gap ? "warning" : "partial";
    text = gap ?? "读取中";
  } else {
    // header.asOf is when this snapshot was generated, not when any pool balance was last checked.
    const gaps = googleGaps(ctx.figures, partialWhy(header.coverage, header.reasons), reason);
    text = [...gaps, (gaps.length ? "快照 " : "更新于 ") + (stampFor(tz, header.asOf, now) ?? clock(tz, header.asOf))].join(" · ");
    if (header.refreshState === "failed") {
      tone = "warning";
      text = `更新失败 · ${text}`;
    } else {
      tone = !gaps.length && !ctx.agObs.unconfirmed ? "official" : "partial";
      text = (ctx.agObs.unconfirmed ? "正在确认账户 · " : "") + text;
    }
  }
  if (refresh.note) {
    tone = "warning";
    text = `${refresh.note} · ${text}`;
  }
  const button = refresh.available
    ? `<button type="button" class="v3-refresh" data-v3-focus="google:refresh"${refresh.pending ? ' aria-busy="true" aria-disabled="true"' : ""}>${refresh.pending ? "刷新中…" : "刷新观测"}</button>`
    : "";
  const head = `<h2 id="gg-r1b-h">Antigravity 额度池</h2>${button}<span class="source-badge ${tone}">${e(text)}</span>`;

  const unbound = ctx.conversions.unifiedEnabled?.("google") && (instances.length > 1
    || ctx.figures.all().some(figure => figure.provider === "google" && figure.id.startsWith("google-")));
  let cells = unbound ? '<p class="v3-gg-inst">不能确认哪个实例对应哪份预估，下面只列各实例的官方读数。</p>' : "";
  let n = 0;
  for (const [i, instance] of instances.entries()) {
    if (instances.length > 1) cells += `<p class="v3-gg-inst">${e(`实例 ${i + 1} · ${instanceText(instance)}`)}</p>`;
    else if (!instance.pools.length) cells += `<p class="v3-gg-inst">${e(instanceText(instance))}</p>`;
    // Assign focus keys before reordering. A renewal must not move
    // keyboard focus from one pool to a different one.
    // The former name of a pool has the same figure. The one that was read last carries it.
    const read = pool => at(lastPoint(pool)?.checkedAt) || 0;
    const account = unbound ? -1 : googleAccount(ctx, instances, instance);
    const rows = instance.pools.map(pool => {
      let figure = account < 0 ? null : ctx.figures.get(googleFigureId(account, pool));
      if (unbound) {
        const point = lastPoint(pool);
        if (leftText(point?.remainingPercent) && finite(at(point.checkedAt))) {
          figure = { left: point.remainingPercent, readAt: point.checkedAt, resetsAt: point.resetAt,
            state: at(point.resetAt) <= now ? "reset" : "last" };
        }
      }
      return { pool, figure, index: n++ };
    });
    for (const row of rows) {
      if (row.figure && rows.some(other => other !== row && other.figure === row.figure && read(other.pool) > read(row.pool))) row.past = true;
    }
    for (const row of rows) {
      if (row.past) row.figure = null;
      row.family = googleFamily(row.pool, instance.pools);
      row.name = JSON.stringify([row.family ?? row.pool.groupName ?? row.pool.poolName, row.pool.windowSeconds]);
    }
    for (const row of rows) {
      // An old reading leaves its place to a later one of the same limit. That one may be old itself, or its round over:
      // the places must not change each time T3 is silent for a while.
      row.source = rows.some(other => other.name === row.name && ["current", "idle", "last", "reset"].includes(other.figure?.state)
        && at(other.figure.readAt) > (at(row.figure?.readAt) || read(row.pool)));
      row.rank = !row.figure || row.figure.state === "none" || row.source && ["last", "reset"].includes(row.figure.state) ? 2
        : row.family === "Gemini" ? 0 : 1;
    }
    rows.sort((a, b) => a.rank - b.rank);
    const render = row => poolCell(ctx, row, v);
    cells += rows.filter(row => row.rank < 2).map(render).join("");
    // One that has no reading says nothing.
    const past = rows.filter(row => row.rank === 2 && (row.figure && row.figure.state !== "none" || finite(lastPoint(row.pool)?.remainingPercent)));
    if (past.length) {
      cells += `<section class="v3-past-pools"><h3>以前的读数 · ${past.length}</h3>${past.map(render).join("")}</section>`;
    }
  }
  if (!instances.length) {
    const why = !header ? (routeGap(ctx, OBSERVATION_ROUTE) ?? "正在读取本机 Antigravity 观测")
      : reasons(header.reasons?.filter?.(code => code !== "no_proven_binding" && code !== "no_scale"), "no_cache");
    cells = `<p class="v3-gg-inst">${e(why)}</p>`;
  }
  const body = `<div class="v3-gg-grid" data-v3-cols="2" data-count="${poolCount}">${cells}</div>`;
  return { head, body };
}

function refreshProblem(results) {
  const failed = Array.isArray(results)
    ? results.find(item => item?.status === "failed" || item?.status === "unavailable") : null;
  return failed ? `刷新失败 · ${reason(failed.reason ?? "request_failed")}` : "";
}

function googleLedger() {
  return "<h2>Google 用量明细 · T3 记录到的</h2><p>只有 T3 主代理的轮次，不是总数；近 48 小时的合计在上方</p>";
}

export function createGoogleVariantView(rootEl, ctx) {
  const write = regionWriter();
  const charts = new Map();
  const refresh = { pending: false, note: "", available: false };
  let disposed = false, ready = false;
  const find = selector => rootEl.querySelector(selector);

  function paint() {
    const v = paintContext(ctx);
    // Spec §4.3 keeps the button where the legacy /limits control exists; BN-6 makes it
    // revalidate the observations that feed this view instead of clicking that control.
    refresh.available = Boolean(rootEl.ownerDocument?.getElementById?.("t3-limit-refresh"))
      && typeof ctx.store?.revalidate === "function";
    const models = googleModels(ctx, v);
    const r1a = find("#gg-r1a");
    write(r1a?.querySelector(".card-head"), models.head);
    write(r1a?.querySelector(".glance-body"), models.body);
    // The table of T3 further down names the same totals beside its own part.
    tell(rootEl, "tokenscope:google-models", { asOf: ctx.panel?.header?.asOf ?? null, models: (ctx.panel?.models ?? [])
      .filter(row => row?.provider === "google" && safe(row.exact)).map(row => [row.model ?? "", row.exact]) });
    const pools = googlePools(ctx, v, refresh);
    const r1b = find("#gg-r1b");
    write(r1b?.querySelector(".card-head"), pools.head);
    write(r1b?.querySelector(".glance-body"), pools.body);
    ledger(rootEl, write, googleLedger());
  }

  function mountCharts() {
    for (const [selector, mount] of [["#gg-r2a", renderQuotaHistoryChart], ["#gg-r2b", renderTokenFlowChart]]) {
      const slotEl = find(selector);
      if (!slotEl) continue;
      charts.get(slotEl)?.dispose?.();
      charts.set(slotEl, mount(slotEl, ctx));
    }
  }

  function render() {
    if (disposed) return;
    paint();
    if (!ready) {
      settle(rootEl, GG_SLOTS);
      rootEl.setAttribute("data-v3-ready", "");
      ready = true;
    }
    mountCharts();
  }

  function onClick(event) {
    if (disposed) return;
    const model = event.target?.closest?.("[data-v3-model]");
    if (model) return tell(rootEl, "tokenscope:google-model", { model: model.getAttribute("data-v3-model") });
    if (refresh.pending) return;
    const button = event.target?.closest?.("button.v3-refresh");
    if (!button || !rootEl.contains(button) || typeof ctx.store?.revalidate !== "function") return;
    refresh.pending = true;
    refresh.note = "";
    paint();
    let request;
    try { request = Promise.resolve(ctx.store.revalidate("google")); }
    catch (error) { request = Promise.reject(error); }
    request.then(results => { refresh.note = refreshProblem(results); },
      () => { refresh.note = `刷新失败 · ${reason("request_failed")}`; })
      .finally(() => {
        refresh.pending = false;
        if (!disposed) paint();
      });
  }
  rootEl.addEventListener("click", onClick);

  return {
    render,
    refreshEstimates() { if (!disposed) paint(); },
    activate() {},
    deactivate() {},
    dispose() {
      if (disposed) return;
      disposed = true;
      rootEl.removeEventListener("click", onClick);
      for (const handle of charts.values()) handle?.dispose?.();
      charts.clear();
      rootEl.removeAttribute("data-v3-ready");
    },
  };
}
