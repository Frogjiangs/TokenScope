import { createUsageHold } from "./usage-hold.js";
import { basisText, claudeLimit, codexLimit, leftText, quotaWords, usedSince } from "./quota-figures.js";
import { formatDualWindowNotice, formatExclusiveNotice, renderUnifiedModelSummaryHtml,
  UNIFIED_FORECAST_COPY as copy } from "./unified-forecast.js";

const providers = ["openai", "anthropic", "google"];
const usageProviders = [...providers, "deepseek"];
const names = { openai: "OpenAI", anthropic: "Anthropic", google: "Google", deepseek: "DeepSeek" };
const periods = new Map([
  ["today", "今日"], ["yesterday", "昨日"], ["7d", "近 7 天"],
  ["30d", "近 30 天"], ["all", "全部历史"], ["90d", "近 90 天"], ["48h", "近 48 小时"],
]);
const roster = [
  { provider: "openai", model: "gpt-6.3-astra", label: "GPT-6.3 Astra" },
  { provider: "openai", model: "gpt-6.2-sol", label: "GPT-6.2 Sol" },
  { provider: "anthropic", slot: "school", family: "opus", label: "Opus 5.6" },
  { provider: "anthropic", slot: "personal", family: "opus", label: "Opus 5.6" },
  { provider: "anthropic", slot: "personal", family: "fable", label: "Fable 5.2" },
  { provider: "google", model: "gemini-4-neon", label: "Neon" },
];
const base = "/api/v1/overview";
const bootstrap = `${base}/bootstrap`;
const snapshot = `${base}/snapshot`;
const observations = "/api/v1/t3/antigravity/observations";
const schemeB = "/api/v1/claude/scheme-b";

const reasonLabels = new Map(Object.entries({
  unavailable: "来源不可用",
  loading: "正在读取…",
  balance_unavailable: "当前额度余额不可用",
  mapping_unavailable: "模型与额度池映射尚未证实",
  model_unknown: "未上报模型名称",
  refresh_pending: "后台正在刷新最新快照",
  refresh_failed: "刷新失败，保留同代上次有效数据",
  coverage_unknown: "覆盖状态待确认",
  openai_coverage_unknown: "OpenAI 覆盖状态待确认",
  anthropic_coverage_unknown: "Anthropic 覆盖状态待确认",
  google_coverage_unknown: "Google 覆盖状态待确认",
  deepseek_coverage_unknown: "DeepSeek 覆盖状态待确认",
  native_coverage_unknown: "原生来源覆盖状态待确认",
  t3_coverage_unknown: "T3 覆盖状态待确认",
  no_coverage: "本时段暂无已核来源覆盖",
  pending_usage: "存在待核实的来源重叠用量",
  undated_turn: "存在缺少时间戳的记录，未计入分桶",
  t3_hourly_buckets: "T3 仅提供 60 分钟小时桶，不拆分钟",
  partial: "部分覆盖",
  schema: "接口版本不一致，已保留上一包",
  same_seq_mismatch: "同序内容不一致，已保留上一包",
  stale: "读数已过有效期",
  expired: "已过重置时刻",
  disconnected: "本机服务连续 3 次未响应或鉴权失败",
  conflict: "同刻读数冲突，不取任一值",
  no_valid_until: "余量缺少有效期",
  pool_unavailable: "必要池缺失、适用性不明或已失效",
  ag_names_unjoined: "Google 组名与池名尚未与观测包对齐",
  no_history: "该池尚无历史观测",
  gap: "观测断档",
  reset: "记录到重置",
  request_failed: "本机读取失败 · 等待重试",
  no_cache: "本机未找到 T3 额度缓存",
  no_reset: "来源未给重置时刻",
  unproven_transition: "同池闭合跳变未证实",
  missing_subscription_weights: "缺订阅扣量权重",
  unsplit_write: "存在未分 TTL 的缓存写入",
  no_proven_binding: "额度组与模型无已证对应",
  no_scale: "无绝对容量刻度",
  estimate_unavailable: "OpenAI 估算层不可用",
  collector_lag: "采集未追平，已显示部分为已核值",
  missing: "账户未绑定",
  ambiguous: "账户绑定有歧义",
  unconfirmed: "正在确认账户",
  missing_account: "账户别名缺失",
  ambiguous_account: "账户别名有歧义",
  key_collision: "账户短键碰撞",
  t3_overlap_excluded: "T3 重叠未计入",
  overflow: "数值超出安全整数范围",
}));
const reasonText = code => reasonLabels.get(code)
  ?? (code.startsWith("endpoint_missing:") ? `本机服务未提供 ${code.slice(17)}`
    : `服务返回了未约定的原因（${code}），请检查接口版本`);
const reasonsText = (codes, fallback = "unavailable") =>
  [...new Set(codes?.length ? codes : [fallback])].map(reasonText).join("；");
const esc = value => String(value ?? "").replace(/[&<>"']/g, c =>
  ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const integer = n => Number.isSafeInteger(n) && n >= 0;
const wireTime = t => typeof t === "number" ? t : Date.parse(t);
const coverage = value => ({ complete: "完整覆盖", partial: "部分覆盖", unavailable: "来源不可用" }[value] ?? "来源不可用");
const list = entry => !entry ? [] : Array.isArray(entry.value) ? entry.value : [entry.value];
const sameEpoch = (a, b) => Boolean(a && b && a.bootId === b.bootId && a.scopeEpoch === b.scopeEpoch);
const revisionKeys = ["codex", "claude", "t3", "ag", "backfill"];
const dominates = (a, b) => revisionKeys.every(key => a.inputRevisions[key] >= b.inputRevisions[key]);
// Header validation and rejection belong to the supplier store. Only its accepted
// entries from the current boot and scope can contribute to the view.
function currentPanel(store, tz) {
  const nsList = [bootstrap, snapshot].map(route => ({ route, canonicalTz: tz }));
  const candidates = nsList.flatMap(ns => store.query({ ns }).filter(entry =>
    entry.view === "overview" || (!entry.view && ns.route === bootstrap)));
  const fence = store.fence() ?? candidates.find(entry => entry.provenance === "persisted")?.fence;
  const eligible = candidates.filter(entry => sameEpoch(entry.fence, fence)
    || entry.carriedDay && ["usage", "models"].includes(entry.key.poolScope));
  const newer = (a, b) => !b || (dominates(a.fence, b.fence) && (!dominates(b.fence, a.fence)
    || a.fence.snapshotSeq > b.fence.snapshotSeq));
  const header = eligible.filter(({ key }) => key.provider === "all" && key.poolScope === "usage")
    .reduce((best, entry) => newer(entry, best) ? entry : best, null);

  // The leading route owns membership, not the sequence of every accepted key.
  // A rejected key retains its last good value; superseded reset/day keys stay out.
  const members = new Map();
  const route = header?.key.route ?? eligible[0]?.key.route;
  for (const entry of eligible) {
    const { key } = entry;
    if (key.route !== route) continue;
    const id = JSON.stringify([key.provider, key.accountKey, key.poolScope, key.timeRange]);
    if (newer(entry, members.get(id))) members.set(id, entry);
  }
  const panel = [...members.values()].map(entry => {
    const winner = store.latest?.(entry.key, nsList);
    return winner && sameEpoch(winner.fence, fence) && winner.view === "overview" ? winner : entry;
  });
  const select = (scope, range) => panel.filter(({ key }) => key.poolScope.startsWith(scope)
    && (!range || key.timeRange === range) && (scope === "usage" ? key.provider === "all" : key.provider !== "all"));
  return {
    balances: select("pool:", "now"),
    usage: select("usage"),
    history: select("hist:", "1d"),
    flow: select("flow", "1h"),
    models: select("models", "48h"),
    header: header ?? panel[0],
  };
}

function flowKind(series, requestedSeconds) {
  if (series.bucketSeconds === requestedSeconds) return "line";
  if (series.bucketSeconds === 3600 && requestedSeconds < 3600) return "hour";
  return "granularity_mismatch";
}

function table(headings, rows) {
  return `<table><thead><tr>${headings.map(h => `<th scope="col">${esc(h)}</th>`).join("")}</tr></thead><tbody>${
    rows.map(([label, ...cells]) => `<tr><th scope="row">${esc(label)}</th>${
      cells.map(value => `<td>${esc(value)}</td>`).join("")}</tr>`).join("")}</tbody></table>`;
}

// charts: false is for a caller that shows only the tables. It then never computes lines that nobody sees.
export function createOverviewView(root, { store, shell, format, accountLabels = shell.ACCOUNT_LABELS, charts = true, conversions = null }) {
  const { formatTokens, formatPercent, resetLabel, number, localZone } = format;
  const tz = localZone();
  const localClock = new Intl.DateTimeFormat("zh-CN", { timeZone: tz, hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
  const clock = value => Number.isFinite(wireTime(value)) ? localClock.format(wireTime(value)) : "未记录";
  const exact = (value, absence = "未核") => integer(value) ? number(value) : absence;
  const compact = (value, absence = "未核") => integer(value) ? formatTokens(value) : absence;
  const exactLabel = (label, value, absence) => `${label}：${exact(value, absence)}${integer(value) ? " Token" : ""}`;
  const delta = (p, short = false) => integer(p?.openaiEstimatedDelta)
    ? `${short ? "+ OpenAI 估 " : "+ OpenAI 估算差额 "}${short ? compact(p.openaiEstimatedDelta) : exact(p.openaiEstimatedDelta) + "（不计入）"}`
    : short ? "OpenAI 估算未得" : `${reasonText("estimate_unavailable")}（未计入）`;
  const part = (p, provider) => p?.parts?.find(item => item.provider === provider);
  const account = slot => accountLabels?.[slot] ?? (slot === "school" ? "机构" : slot === "personal" ? "个人" : "账户未绑定");
  const el = selector => root.querySelector(selector);
  const r1a = el("#ov-r1a");
  const r1b = el("#ov-r1b");
  const r2a = el("#ov-r2a");
  const r2b = el("#ov-r2b");
  const band = el("#ov-r1b-band");
  const periodGrid = r1b.querySelector(".glance-periods");
  const breakdown = el("#ov-breakdown [data-live]");
  const comparison = el("#ov-compare [data-live]");
  const modelsTable = el("#ov-models48h [data-live]");
  const settledMarkup = new WeakMap();
  const listeners = new AbortController();
  let usage = new Map();
  let restoringFocus = false;
  let preview = null;
  let pinned = null;
  let unavailableReason = "loading";
  // What was on the page stays there until something newer takes its place: the last numbers of each period and the
  // last models of each supplier. Each keeps the time it was read.
  const shownModels = new Map(), shownLines = {};
  let models = [], taken;
  const day = new Intl.DateTimeFormat("en-CA", { timeZone: tz });
  const standingPeriod = createUsageHold(usageProviders, (a, b) => day.format(wireTime(a)) === day.format(wireTime(b)));
  // A reading of another day carries its date.
  const monthDay = new Intl.DateTimeFormat("en-US", { timeZone: tz, month: "2-digit", day: "2-digit" });
  const seen = value => Number.isFinite(wireTime(value)) && day.format(wireTime(value)) !== day.format(Date.now())
    ? monthDay.format(wireTime(value)) + " " + clock(value) : clock(value);
  const dated = value => `${seen(value)} 的读数`;

  function put(el, html) {
    if (settledMarkup.get(el) === html) return;
    el.innerHTML = html;
    settledMarkup.set(el, html);
  }

  function mark(slot, entries) {
    slot.dataset.renderKey = JSON.stringify(entries.map(entry => entry.key.id));
    slot.removeAttribute("aria-busy");
  }

  function usageBand() {
    const selected = pinned ?? preview;
    const p = usage.get(selected);
    const lines = selected
      ? [...usageProviders.map(provider => `${names[provider]}：${exact(part(p, provider)?.exact)}`), delta(p)]
      : ["指向、聚焦或点按周期查看四家拆解", "完整表见下方“四家用量拆解”", "", "", ""];
    put(band, lines.map(line => `<div>${esc(line)}</div>`).join(""));
    for (const button of periodGrid.querySelectorAll("button[data-period]")) {
      const open = selected === button.dataset.period;
      button.setAttribute("aria-expanded", String(open));
      button.toggleAttribute("data-open", pinned === button.dataset.period);
    }
  }

  const trigger = event => event.target.closest?.("button[data-period]");
  function showPeriod(event) {
    if (restoringFocus || event.pointerType === "touch") return;
    const button = trigger(event);
    if (!button || button.contains(event.relatedTarget)) return;
    preview = button.dataset.period;
    usageBand();
  }
  function hidePeriod(event) {
    if (event.pointerType === "touch") return;
    const button = trigger(event);
    if (!button || button.contains(event.relatedTarget) || preview !== button.dataset.period) return;
    preview = null;
    usageBand();
  }
  function togglePeriod(button) {
    pinned = pinned === button.dataset.period ? null : button.dataset.period;
    preview = null;
    usageBand();
  }
  const signal = { signal: listeners.signal };
  const capture = { ...signal, capture: true };
  r1b.addEventListener("pointerover", showPeriod, signal);
  r1b.addEventListener("pointerout", hidePeriod, signal);
  r1b.addEventListener("mouseenter", showPeriod, capture);
  r1b.addEventListener("mouseleave", hidePeriod, capture);
  r1b.addEventListener("focusin", showPeriod, signal);
  r1b.addEventListener("focusout", hidePeriod, signal);
  r1b.addEventListener("focus", showPeriod, capture);
  r1b.addEventListener("blur", hidePeriod, capture);
  r1b.addEventListener("click", event => { const button = trigger(event); if (button) togglePeriod(button); }, signal);
  r1b.addEventListener("keydown", event => {
    const button = trigger(event);
    if (!button) return;
    if (event.key === "Escape") { preview = pinned = null; usageBand(); }
    else if (event.key === "Enter" || event.key === " ") { if (!event.repeat) togglePeriod(button); }
    else return;
    event.preventDefault();
  }, signal);

  function takeUsage(entries) {
    // After midnight a packet of the day before says nothing about today or yesterday.
    const packet = new Map(entries.flatMap(entry => list(entry).filter(({ period }) => !["today", "yesterday"].includes(period)
      || day.format(wireTime(entry.asOf)) >= day.format(Date.now())).map(p => [p.period, { entry, p }])));
    usage = new Map([...periods.keys()].flatMap(id => {
      const held = packet.get(id), p = standingPeriod(id, held?.entry.asOf, held?.p);
      return p ? [[id, held ? p : { ...p, reasons: [unavailableReason] }]] : [];
    }));
  }

  function renderUsage(entries) {
    const focused = root.ownerDocument.activeElement;
    const focusedPeriod = periodGrid.contains(focused) ? focused.dataset.period : null;
    put(periodGrid, [...periods].slice(0, 5).map(([id, label], i) => {
      const p = usage.get(id);
      const body = `<span class="ov-period-name">${label}</span><strong aria-label="${esc(exactLabel("精确用量", p?.exact))}">${
        esc(compact(p?.exact))}</strong><span class="ov-coverage">${esc(p?.readAt ? dated(p.readAt) : p ? coverage(p.coverage) : reasonText(unavailableReason))}</span>
        <span class="ov-estimate" aria-label="${esc(delta(p))}">${esc(delta(p, true))}</span>`;
      if (i > 1) return `<button type="button" class="glance-period" aria-expanded="false" aria-controls="ov-r1b-band" data-period="${id}">${body}</button>`;
      return `<div class="glance-period ov-period-daily">${body}<div class="ov-daily-parts">${
        usageProviders.map(provider => {
          const value = part(p, provider)?.exact;
          return `<div><span>${names[provider]}</span><b aria-label="${esc(exactLabel(names[provider], value))}">${esc(compact(value))}</b></div>`;
        }).join("")}</div></div>`;
    }).join(""));
    if (focusedPeriod && root.ownerDocument.activeElement !== focused) {
      restoringFocus = true;
      periodGrid.querySelector(`[data-period="${focusedPeriod}"]`)?.focus({ preventScroll: true });
      restoringFocus = false;
    }
    usageBand();
    put(breakdown, table(["周期", "合计（精确）", ...usageProviders.map(provider => names[provider]), "OpenAI 估算差额（不计入）", "覆盖与原因"],
      [...periods].map(([id, label]) => {
        const p = usage.get(id);
        const read = item => exact(item?.exact) + (item?.readAt ? `（${seen(item.readAt)}）` : "");
        const including = p?.including?.map(({ provider, readAt }) => `${names[provider]} ${seen(readAt)}`).join("、");
        return [label, read(p) + (including ? `（含 ${including}）` : ""), ...usageProviders.map(provider => read(part(p, provider))), delta(p),
          [p ? coverage(p.coverage) : reasonText(unavailableReason), ...(p?.readAt ? [`合计为 ${dated(p.readAt)}`] : []),
            ...(p?.reasons ?? []).map(reasonText), ...usageProviders.flatMap(provider => {
              const item = part(p, provider);
              return item && (item.readAt || item.coverage !== "complete" || item.reasons?.length)
                ? [`${names[provider]}：${[item.readAt && dated(item.readAt), coverage(item.coverage), item.reasons?.length && reasonsText(item.reasons)]
                  .filter(Boolean).join("，")}`] : [];
            })].join("；")];
      })));
    const badge = r1b.querySelector(".source-badge");
    const known = [...usage.values()].filter(p => integer(p.exact));
    badge.textContent = !known.length ? !entries.length && unavailableReason === "loading" ? "读取中" : "无已核用量"
      : known.every(p => p.readAt) ? "上次已核用量"
      : [...usage.values()].every(p => p.coverage === "complete") ? "已核用量" : "已核用量 · 部分覆盖";
    mark(r1b, entries);
  }

  // Every row is a figure of quota-figures.js, with the words of the cards above. The conversions are those of the cards too.
  const claudeParts = new Map([["opus", "Opus 7 天额度"], ["sonnet", "Sonnet 7 天额度"], ["oauth_apps", "OAuth 应用 7 天额度"], ["cowork", "Cowork 7 天额度"]]);
  const holds = { conflict: "来源不一致", unconfirmed: "账户待确认", waiting: "新读数待核对", lost: "来源暂时读不到" };
  const short = { "gpt-6.3-astra": "Astra", "gpt-6.2-sol": "Sol", "claude-opus-5-6": "Opus", "claude-fable-5-2": "Fable" };
  const partOf = figure => figure.id.split(".").slice(3).join(".");
  // The week of one model is named by it.
  function ownModel(figure) {
    const model = partOf(figure).match(/^scoped-(.+)$/)?.[1], name = model?.match(/opus|fable|sonnet|haiku/)?.[0] ?? model;
    return name && name[0].toUpperCase() + name.slice(1);
  }
  const windowName = minutes => minutes % 1440 ? minutes / 60 + " 小时" : minutes / 1440 + " 天";
  function poolLabel(figure) {
    const window = windowName(figure.minutes) + "额度";
    if (figure.provider === "openai") return window;
    if (figure.provider === "google") return `${figure.slot === "gemini" ? "Gemini" : "其他模型"} · ${window}`;
    return `${account(figure.slot)} · ${partOf(figure) ? ownModel(figure) ? ownModel(figure) + " 7 天额度" : claudeParts.get(partOf(figure)) ?? "专属 7 天额度" : window}`;
  }
  const figuresOf = provider => store.figures.all().filter(figure => figure.provider === provider)
    .sort((a, b) => a.slot.localeCompare(b.slot) || a.minutes - b.minutes || a.id.localeCompare(b.id));
  // Of Claude the limit that counts now is converted, of Google the pools of Gemini. For the others nothing is on its way.
  const converted = figure => figure.provider === "openai" || (figure.provider === "google" ? figure.id.startsWith("google.gemini.")
    : figure.id === claudeLimit(store.figures, figure.slot)?.id);
  function tokens(figure, field) {
    const made = conversions?.of(figure);
    const rows = figure.provider === "google" ? made ? [made] : [] : made?.models.filter(row => short[row.modelId]) ?? [];
    const known = rows.filter(row => integer(row[field]));
    if (!known.length) return converted(figure) && conversions?.awaited(figure) ? "换算中" : "未换算";
    const since = field === "leftTokens" ? usedSince(made, formatTokens) : "";
    return known.map(row => `${short[row.modelId] ? short[row.modelId] + " " : ""}${exact(row[field])}`).join("；")
      + (since ? `（${made.usedUp ? since : `${seen(made.observedAt)} 的 ${leftText(made.remainingPercent)} − ${since}`}）` :
        !made.same ? `（按 ${seen(made.observedAt)} 的 ${leftText(made.remainingPercent)} 估算）` : figure.state !== "last" ? "" : `（按 ${basisText(figure, made, seen)}）`);
  }
  function figureRow(figure) {
    const { shown, text, note } = quotaWords(figure, seen);
    return [text + (note && !shown ? " · " + note : ""), tokens(figure, "leftTokens"), tokens(figure, "roundTokens"),
      shown && note ? note : figure.resetsAt ? resetLabel(figure.resetsAt) : reasonText("no_reset"), figure.readAt ? seen(figure.readAt) : "未记录",
      ["原生百分比", holds[figure.hold]].filter(Boolean).join("；")];
  }

  function renderBalances(entries, statusLabel) {
    const badge = r1a.querySelector(".source-badge"), known = store.figures.all();
    badge.textContent = statusLabel || (known.length ? "逐池查看" : reasonText(unavailableReason));
    if (!known.length && unavailableReason === "loading") {
      put(r1a.querySelector(".glance-body"), "正在读取三家主力模型…");
      put(comparison, "正在读取模型容量对照…");
      r1a.setAttribute("aria-busy", "true");
      return;
    }
    put(r1a.querySelector(".glance-body"), providers.map(provider => `<div class="ov-model-row" data-series="${provider}"><div class="ov-model-brand"><strong>${
      names[provider]}</strong></div><div class="ov-chips">${figuresOf(provider).map(figure => {
        const { shown, ring, text } = quotaWords(figure, seen);
        return `<a class="ov-chip" href="#ov-compare-${provider}">${shell.ring({ remainingPercent: shown ? figure.left : null, state: ring, size: "compact" })}<span><strong>${
          esc(poolLabel(figure))}</strong><small class="ov-value">${esc(text)}</small></span></a>`;
      }).join("") || `<a class="ov-chip" href="#ov-compare-${provider}"><span>暂无读数</span></a>`}</div></div>`).join(""));
    mark(r1a, entries);
    renderComparison();
  }

  // A store update may redraw the table without changing any of the forecast rows.
  // Keep the formatted rows for the lifetime of that response only.
  const forecastRows = new WeakMap();
  function forecastModels(pool) {
    if (!pool) return "";
    if (!forecastRows.has(pool)) forecastRows.set(pool, pool.models.length
      ? pool.models.map(model => renderUnifiedModelSummaryHtml(model, pool)).join("")
      : renderUnifiedModelSummaryHtml(null, pool));
    return forecastRows.get(pool);
  }

  function forecastComparison(provider, figures) {
    const anchors = roster.filter(item => item.provider === provider).map(item => {
      const figure = provider === "openai" ? codexLimit(store.figures)
        : provider === "anthropic" ? claudeLimit(store.figures, item.slot, item.family)
        : store.figures.get("google.gemini.7d") ?? store.figures.get("google.gemini.5h");
      return { id: figure?.id, anchor: `ov-compare-${provider}-${item.slot ?? "primary"}-${item.family ?? item.model}` };
    });
    const multiple = provider === "google" && figures.some(f => f.id.startsWith("google-"));
    const gap = conversions.unifiedFailed(provider) ? copy.error : copy.unmatched;
    const windows = figures.map(figure => {
      const { shown, text, note } = quotaWords(figure, seen);
      const pool = conversions.unified(figure);
      const instance = multiple ? "实例 " + (figure.id.split(".")[0].split("-")[1] ?? "1") + " · " : "";
      const reading = [shown && figure.state !== "last" ? "官方剩余 " + text : text, note, holds[figure.hold],
        figure.readAt && figure.state !== "last" && "观测 " + seen(figure.readAt),
        figure.resetsAt && "重置 " + resetLabel(figure.resetsAt)].filter(Boolean).join(" · ");
      const previous = pool?.previous && pool.observedAt
        ? `${copy.previous} · 按 ${leftText(pool.remainingPercent)} · ${seen(pool.observedAt)}` : "";
      const cutoff = pool && "估算截止 " + seen(pool.asOf);
      const caption = [reading, previous, cutoff].filter(Boolean).join(" · ");
      const body = forecastModels(pool?.pool);
      return `<div class="uf-window">
        ${anchors.filter(a => a.id === figure.id).map(a => `<span id="${esc(a.anchor)}" tabindex="-1"></span>`).join("")}
        <h4>${esc(instance + poolLabel(figure))}</h4>
        <p class="uf-caption">${esc(caption)}</p>
        ${body ? `<div class="uf-models">${body}</div>` : `<p class="uf-reason">${esc(gap)}</p>`}
      </div>`;
    });
    const notices = [formatExclusiveNotice(), new Set(figures.map(f => f.minutes)).size > 1 && formatDualWindowNotice()];
    return `<section id="ov-compare-${provider}" class="ov-forecasts"><h3>${names[provider]} · ${copy.lens}</h3>
      <p class="uf-caption">${esc(notices.filter(Boolean).join(" "))}</p>
      ${windows.join("") || `<p class="uf-reason">${esc(copy.no_verified_readings)}</p>`}</section>`;
  }

  function renderComparison() {
    put(comparison, providers.map(provider => {
      const figures = figuresOf(provider), modelColumn = provider === "anthropic" ? ["限制模型族"] : [];
      if (conversions?.unifiedEnabled?.(provider)) return forecastComparison(provider, figures);
      const families = figure => ownModel(figure) ?? (partOf(figure) && partOf(figure) !== "scoped" ? { opus: "Opus", sonnet: "Sonnet" }[partOf(figure)] ?? partOf(figure)
        : [...new Set(roster.filter(item => item.slot === figure.slot).map(item => item.label.split(" ")[0]))].join(" / "));
      const rows = figures.map(figure => [poolLabel(figure), ...modelColumn.map(() => families(figure)), ...figureRow(figure)]);
      return `<section id="ov-compare-${provider}"><h3>${names[provider]}</h3>${
        table(["额度池", ...modelColumn, "剩余比例", "剩余可用 Token", "整轮 Token", "重置", "观测", "依据与缺口"],
          rows.length ? rows : [["未报告", ...modelColumn.map(() => "未报告"), "暂无读数", "未换算", "未换算", "未报告", "未报告", reasonText(unavailableReason)]])}
        ${roster.filter(item => item.provider === provider).map(item => {
          const figure = provider === "openai" ? codexLimit(store.figures) : provider === "anthropic" ? claudeLimit(store.figures, item.slot, item.family) : store.figures.get("google.gemini.7d");
          const description = (figure ? `${poolLabel(figure)}：${figureRow(figure).join(" · ")}` : "暂无读数")
            + (provider === "openai" ? "。整池按此模型折算 · 二选一，不可相加" : provider === "anthropic" ? "。同池替代，不可相加" : "。整组共用一个池");
          return `<div class="ov-basis" id="ov-compare-${provider}-${item.slot ?? "primary"}-${item.family ?? item.model}" tabindex="-1"><strong>${item.slot ? `${esc(account(item.slot))} · ` : ""}${
            item.label}</strong><span>${esc(description)}</span></div>`;
        }).join("")}</section>`;
    }).join(""));
  }

  function chart(slot, kind) {
    const plot = slot.querySelector(".glance-plot");
    const dock = slot.querySelector(".plot-readout");
    const caption = slot.querySelector(".glance-caption");
    const legend = slot.querySelector(".chart-legend");
    const quota = kind === "quota";
    let lines = [], cursor = -1, activeLine = 0, fixed = false;
    let start = 0, end = 1;
    let W = 0, H = 0, left = 0, right = 0;

    function measure(force = false) {
      const rect = plot.getBoundingClientRect();
      const width = Math.round(rect.width), height = Math.round(rect.height);
      if (width > 0 && height > 0) {
        if (!force && W === width && H === height) return;
        W = width;
        H = height;
      } else if (!force) return;
      else if (!W) { W = 560; H = 170; }
      draw();
    }
    const observer = typeof ResizeObserver === "function" ? new ResizeObserver(() => measure()) : null;
    observer?.observe(plot);

    function read() {
      const model = lines[activeLine];
      const point = model?.points[cursor];
      const date = point && clock(point.at);
      caption.hidden = !!point;
      dock.hidden = !point;
      if (!point) return;
      const label = [names[model.provider], model.label].filter(Boolean).join(" · ");
      const bucket = quota ? date : `${date}–${clock(point.to)} · ${model.seconds === 3600 ? "60 分钟桶" : `${model.seconds} 秒桶`}`;
      const value = point.gap ? reasonText(point.gap)
        : quota ? `剩余 ${formatPercent(point.value)} · ${point.reset ? "记录到重置" : point.resetAt ? `${clock(point.resetAt)} 重置` : "重置未报告"}`
          : `${exactLabel("精确用量", point.value)}${model.provider === "openai" ? ` · ${delta(point)}` : ""}`;
      dock.textContent = `${label} · ${bucket} · ${value}`;
    }

    const bound = (index, max) => Math.min(max - 1, Math.max(0, index));
    function locate(event) {
      if (!lines.length) return;
      const rect = plot.getBoundingClientRect();
      if (!rect.width || !rect.height) return;
      const px = (event.clientX - rect.left) * W / rect.width;
      const at = start + (end - start) * Math.max(0, Math.min(1, (px - left) / (right - left)));
      const nearest = lines.map(line => {
        let index = 0;
        let distance = Infinity;
        for (const [i, point] of line.points.entries()) {
          const from = wireTime(point.at);
          const to = quota ? from : wireTime(point.to);
          const next = at < from ? from - at : at > to ? at - to : 0;
          if (next < distance) { index = i; distance = next; }
        }
        return { index, distance };
      });
      const preferred = nearest[activeLine];
      const candidate = nearest.reduce((best, item, index) => item.distance < nearest[best].distance ? index : best, activeLine);
      if (nearest[candidate].distance < preferred.distance) activeLine = candidate;
      cursor = nearest[activeLine].index;
      read();
    }

    plot.addEventListener("pointermove", event => { if (!fixed && event.pointerType !== "touch") locate(event); }, signal);
    plot.addEventListener("pointerleave", () => { if (!fixed) { cursor = -1; read(); } }, signal);
    plot.addEventListener("blur", () => { if (!fixed) { cursor = -1; read(); } }, signal);
    plot.addEventListener("click", event => {
      if (fixed) { fixed = false; cursor = -1; read(); }
      else { locate(event); fixed = cursor >= 0; }
    }, signal);
    plot.addEventListener("keydown", event => {
      if (!lines.length) return;
      const length = lines[activeLine].points.length;
      switch (event.key) {
        case "ArrowRight": cursor = bound(cursor + 1, length); break;
        case "ArrowLeft": cursor = cursor < 0 ? length - 1 : bound(cursor - 1, length); break;
        case "PageUp": cursor = bound(cursor + 10, length); break;
        case "PageDown": cursor = bound(cursor - 10, length); break;
        case "Home": cursor = 0; break;
        case "End": cursor = length - 1; break;
        case "ArrowUp":
        case "ArrowDown":
          activeLine = (activeLine + (event.key === "ArrowUp" ? 1 : lines.length - 1)) % lines.length;
          cursor = bound(cursor, lines[activeLine].points.length);
          break;
        case "Escape": fixed = false; cursor = -1; break;
        default: return;
      }
      event.preventDefault();
      read();
    }, signal);
    legend.addEventListener("click", event => {
      const button = event.target.closest?.("button[data-line]");
      if (!button) return;
      const index = lines.findIndex(line => line.provider === button.dataset.line);
      if (index < 0) return;
      activeLine = index;
      cursor = bound(cursor, lines[activeLine].points.length);
      fixed = true;
      read();
    }, signal);

    function update(entries, asOf) {
      const previous = lines[activeLine];
      const previousTime = previous?.points[cursor]?.at;
      const all = entries.flatMap(entry => list(entry).filter(item => item.provider === entry.key.provider).map(item => {
        const { provider, bucketSeconds, poolKey, scopeKey } = item;
        const key = JSON.stringify([provider, scopeKey, poolKey]);
        const pool = item.pool, scope = pool?.scope, seconds = pool?.windowSeconds;
        const label = !quota ? "" : scope ? `${account(pool.slot)} · ${claudeParts.get(scope.replace("weekly_", "")) ?? (scope === "five_hour" ? "5 小时额度" : "7 天额度")}`
          : pool?.groupName ?? pool?.poolName ?? poolKey ?? "池未报告";
        let style = "solid";
        if (quota && (scope === "weekly_all" || seconds === 604800 || (provider === "openai" && poolKey === "secondary"))) style = "weekly";
        else if (quota && scope?.startsWith("weekly_")) style = "dedicated";
        return { key, provider, label, style, seconds: bucketSeconds, reasons: item.reasons,
          kind: quota ? "line" : flowKind(item, 60),
          points: quota ? item.points.map(point => ({ ...point,
            gap: point.gap === "reset" && Number.isFinite(point.usedPercent) ? null : point.gap,
            reset: point.gap === "reset",
            value: Number.isFinite(point.usedPercent) ? 100 - point.usedPercent : null }))
            : item.buckets.map(bucket => ({ ...bucket, at: bucket.from, value: bucket.exact })) };
      }));
      lines = all.filter(line => line.points.length);
      activeLine = Math.max(0, lines.findIndex(line => line.key === previous?.key));
      cursor = lines[activeLine]?.points.findIndex(point => point.at === previousTime) ?? -1;
      if (cursor < 0) fixed = false;

      const times = lines.flatMap(line => line.points.flatMap(point => [wireTime(point.at), wireTime(point.to)])).filter(Number.isFinite);
      end = Number.isFinite(wireTime(asOf)) ? wireTime(asOf) : times.length ? Math.max(...times) : Date.now();
      start = end - (quota ? 86400000 : 3600000);
      measure(true);
      const loading = !entries.length && unavailableReason === "loading";
      caption.textContent = loading ? "正在读取…" : quota ? "近 1 天 · 逐池剩余比例；缺测与重置处断线。"
        : "各家逐桶精确用量；小时桶只标时间区段。";
      if (!lines.length && !loading) caption.textContent += " 无时序。";
      put(legend, (quota ? providers : usageProviders).map(provider => {
        const series = all.filter(line => line.provider === provider);
        const hourly = series.find(line => line.kind === "hour");
        const mismatch = series.find(line => line.kind === "granularity_mismatch");
        const status = loading ? "读取中" : mismatch ? `粒度 ${mismatch.seconds} 秒与请求 60 秒不符，未绘制，数值见图外读数`
          : hourly && hourly.points.length ? `60 分钟桶：${exact(hourly.points.filter(p => !p.gap).at(-1)?.value)} Token`
            : series.some(line => line.points.some(p => !p.gap && Number.isFinite(p.value))) ? "" :
              `无时序 · ${reasonsText(series.flatMap(line => line.reasons), entries.length ? "no_history" : unavailableReason)}`;
        if (mismatch) caption.textContent += ` ${names[provider]}：${status}。`;
        const summary = mismatch ? "粒度不符 · 未绘制" : status;
        return `<div data-series="${provider}"><button type="button" data-line="${provider}" aria-label="${esc([names[provider], status].filter(Boolean).join(" · "))}"${
          series.some(line => line.points.length) ? "" : " disabled"}>${names[provider]}</button>${summary ? `<small>${esc(summary)}</small>` : ""}</div>`;
      }).join(""));
      read();
      mark(slot, entries);
    }

    function draw() {
      const maxY = quota ? 100 : lines.filter(line => line.kind === "line").flatMap(line => line.points)
        .reduce((max, point) => !point.gap && Number.isFinite(point.value) ? Math.max(max, point.value) : max, 1);
      const ticks = [1, 0.5, 0].map(ratio => ({ value: maxY * ratio,
        label: quota ? `${maxY * ratio}%` : compact(Math.round(maxY * ratio)) }));
      const maxLabelChars = Math.max(...ticks.map(tick => tick.label.length));
      left = Math.max(48, Math.ceil(maxLabelChars * 7.2) + 14);
      right = W - 12;
      const top = 12, bottom = H - 24;
      const x = at => (left + (wireTime(at) - start) / (end - start) * (right - left)).toFixed(2);
      const y = value => (bottom - value / maxY * (bottom - top)).toFixed(2);
      const axes = ticks.map(({ value, label }) => {
        const position = y(value);
        return `<line class="ov-gridline" x1="${left}" x2="${right}" y1="${position}" y2="${position}"/><text x="${left - 6}" y="${position}" text-anchor="end" dy=".35em">${esc(label)}</text>`;
      }).join("") + [0, .5, 1].map(ratio => `<text x="${x(start + ratio * (end - start))}" y="${H - 6}" text-anchor="${
        ratio === 0 ? "start" : ratio === 1 ? "end" : "middle"}">${clock(start + ratio * (end - start))}</text>`).join("");
      function paths(line) {
        const meta = `data-series="${line.provider}" data-line-style="${line.style}" data-granularity="${line.kind}"`;
        if (line.kind === "granularity_mismatch") return "";
        if (line.kind === "hour") {
          return line.points.filter(point => !point.gap && integer(point.value)).map(point => {
            const from = Math.max(start, wireTime(point.at));
            const to = Math.min(end, wireTime(point.to));
            return to > from ? `<path ${meta} d="M${x(from)},${top} H${x(to)}"/>` : "";
          }).join("");
        }
        let last = null;
        const segments = [];
        for (const point of line.points) {
          if (point.gap || !Number.isFinite(point.value)) { last = null; continue; }
          const from = x(point.at);
          const height = y(point.value);
          const connected = last && (quota ? !point.reset && point.resetAt === last.resetAt : last.to === point.at);
          if (connected) segments.at(-1).push(`${from},${height}`);
          else segments.push([`${from},${height}`]);
          last = point;
        }
        return segments.map(segment => segment.length === 1
          ? `<circle ${meta} cx="${segment[0].split(",")[0]}" cy="${segment[0].split(",")[1]}" r="2.2"/>`
          : `<path ${meta} d="M${segment.join(" L")}"/>`).join("");
      }
      put(plot, `<svg viewBox="0 0 ${W} ${H}" preserveAspectRatio="xMidYMid meet" aria-hidden="true"><defs><clipPath id="ov-${kind}-clip"><rect x="${left - 4}" y="${top - 4}" width="${right - left + 8}" height="${bottom - top + 8}"/></clipPath></defs>${
        axes}<g clip-path="url(#ov-${kind}-clip)">${lines.map(paths).join("")}</g></svg>`);
    }

    return { update, dispose: () => observer?.disconnect() };
  }

  const quotaChart = chart(r2a, "quota");
  const tokenChart = chart(r2b, "token");

  function takeModels(panel) {
    const recent = panel.usage.flatMap(list).find(p => p.period === "48h");
    models = usageProviders.flatMap(provider => {
      const from = panel.models.find(({ key }) => key.provider === provider);
      const rows = from ? list(from).filter(m => m.provider === provider) : [];
      // No model at all is an answer only from a ledger that could be read.
      if (rows.some(m => integer(m.exact)) || integer(part(recent, provider)?.exact)) {
        shownModels.set(provider, { rows, readAt: rows[0]?.readAt ?? from?.asOf });
        return rows;
      }
      const last = shownModels.get(provider);
      return last?.rows.length ? last.rows.map(m => ({ ...m, readAt: last.readAt })) : rows;
    });
  }

  // Takes over what the store has now. Nothing is drawn.
  function take() {
    const panel = currentPanel(store, store.canonicalTz?.(tz) ?? tz);
    const entry = panel.header;
    const routeHeader = entry && store.header?.(entry.route ?? entry.key.route);
    const header = routeHeader?.snapshotSeq === entry?.fence.snapshotSeq ? routeHeader : entry;
    const failed = store.outcome?.(bootstrap);
    const failure = failed?.reason;
    unavailableReason = typeof failure === "string" ? failure : header?.reasons?.[0] ?? (entry ? "unavailable" : "loading");
    takeUsage(panel.usage);
    takeModels(panel);
    return { panel, entry, header, failed, failure };
  }

  // While another page is open. The packet that comes then may be the last one with a number.
  function note() {
    const version = store.version?.();
    if (version != null && version === taken) return;
    taken = version;
    take();
  }

  function render() {
    const { panel, entry, header, failed, failure } = take();
    const persisted = entry?.provenance === "persisted";
    const status = failed?.status === "failed" || failed?.status === "unavailable" ? "failed"
      : persisted ? "refreshing" : header?.refreshState ?? (entry ? "ready" : failure ? "failed" : "refreshing");
    root.dataset.ovState = status;
    root.dataset.coverage = header?.coverage ?? (entry ? "partial" : "unavailable");
    root.dataset.refreshPending = String(status === "refreshing" || !!header?.refreshPending);
    root.dataset.asOf = entry ? (header?.asOf ?? entry.asOf) : "";
    const statusLabel = failure === "disconnected" && entry ? "连接中断 · 保留上次读数"
      : persisted && status === "refreshing" ? `上次打开 ${seen(root.dataset.asOf)} 的快照 · 正在刷新`
      : status === "failed" && entry ? reasonText("refresh_failed") : "";
    root.dataset.reason = statusLabel || (entry && !header?.reasons?.length ? "" : reasonText(unavailableReason));
    renderBalances(panel.balances, statusLabel);
    renderUsage(panel.usage);
    const asOf = root.dataset.asOf;
    if (charts) {
      const lines = (name, entries, points) => entries.some(entry => list(entry).some(item => item[points]?.length))
        ? shownLines[name] = entries : shownLines[name] ?? entries;
      quotaChart.update(lines("history", panel.history, "points"), asOf);
      tokenChart.update(lines("flow", panel.flow, "buckets"), asOf);
    }
    put(modelsTable, table(["供应商 · 模型", "精确 Token", "原因"], models.length ?
      models.map(m => [`${names[m.provider]} · ${m.model ?? "未知模型"}`, exact(m.exact),
        [m.readAt && dated(m.readAt), m.reasons?.length ? reasonsText(m.reasons) : m.readAt ? "" : integer(m.exact) ? "已核" : "无已核值"].filter(Boolean).join("；")])
      : usageProviders.map(provider => [names[provider], "未核", reasonText(unavailableReason)])));
  }

  const keys = ({ key }) => [bootstrap, snapshot, observations, schemeB].includes(key.route)
    && (key.provider === "all" || usageProviders.includes(key.provider));
  return {
    id: "overview",
    routes: () => [bootstrap],
    keys: () => keys,
    render,
    note,
    activate() {},
    deactivate() {},
    dispose() { quotaChart.dispose(); tokenChart.dispose(); listeners.abort(); },
  };
}
