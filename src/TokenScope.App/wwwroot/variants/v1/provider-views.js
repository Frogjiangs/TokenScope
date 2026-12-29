import { renderQuotaHistoryChart, renderTokenFlowChart } from "./charts-wiring.js";
import { anthropicPoolName, googlePoolInfo } from "./overview-panels.js";

const slots = ["school", "personal"];
const families = [
  { family: "opus", modelId: "claude-opus-5-6", label: "Opus 5.6", name: "Opus" },
  { family: "fable", modelId: "claude-fable-5-2", label: "Fable 5.2", name: "Fable" },
];
const periods = [
  ["today", "今日"], ["yesterday", "昨日"], ["7d", "近 7 天"], ["30d", "近 30 天"], ["all", "全部历史"],
];
const sources = new Map(Object.entries({
  t3_provider_log: "T3 事件", t3_seed_csv: "T3 存档", claude_config_cache: "Claude 快照",
  desktop_plan_history: "Desktop", transcript_limit_event: "触顶记录",
}));
const reasons = new Map(Object.entries({
  missing_account: "账户未绑定", ambiguous_account: "账户绑定有歧义", key_collision: "账户标识有歧义",
  collector_lag: "采集未追平", ledger_unavailable: "原生账本不可读", no_history: "尚无额度历史",
  history_truncated: "仅保留最近 2,000 条", unsplit_write: "部分缓存写入未分 TTL",
  pool_unavailable: "必要池缺失或失效", inactive: "该池已停用", unverified: "账户或组织未核实",
  invalid_window: "读数不在本轮内", unknown_state: "未报告此池是否生效", plan_unverified: "套餐或档位未核实",
  missing_time: "来源未给观测时刻", loading: "正在读取额度快照",
  no_reset: "来源未给重置时刻", missing_percent: "未报告比例", conflict: "同刻读数冲突",
  reset_pending: "已过重置时刻", stale: "观测已过期", expired: "读数已过有效期",
  disconnected: "本机服务已断联", no_valid_until: "来源未给有效期", withdrawn: "当前余量已撤",
  no_cache: "本机未找到 T3 额度缓存", cache_missing: "实例缺少额度缓存", cache_unreadable: "额度缓存不可读",
  cache_invalid: "额度缓存格式无效", read_failed: "额度观测读取失败", ambiguous_pool: "同名窗口无法区分",
  unavailable: "来源不可用", t3_coverage_unknown: "T3 来源覆盖未核实", coverage_unknown: "来源覆盖未核实",
  pending_usage: "部分轮次计量待核", no_coverage: "该时段没有已核记录", undated_turn: "缺少时间的轮次未计入",
  model_unknown: "型号未报告", overflow: "超过精确计数范围", unmetered: "部分轮次计量不完整",
  request_failed: "本机读取失败", timeout: "本机读取超时", schema: "接口版本不符", refresh_failed: "刷新失败",
}));
const explain = codes => [...new Set((codes ?? []).map(code => reasons.get(code)).filter(Boolean))].join("；");
const join = (...parts) => parts.filter(Boolean).join(" · ");
const count = n => Number.isSafeInteger(n) && n >= 0;
const percent = n => Number.isFinite(n) && n >= 0 && n <= 100;
const stamp = value => typeof value === "number" ? value : Date.parse(value);
const refreshNote = header => header?.refreshState === "failed" ? "刷新失败" : header?.refreshPending ? "更新中" : "";

function clockFor(timeZone) {
  const local = new Intl.DateTimeFormat("zh-CN", {
    timeZone, year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hourCycle: "h23",
  });
  const date = time => Number.isFinite(time) ? local.format(time) : "";
  return {
    timeZone,
    day: time => date(time).slice(0, 10),
    label(time, now) {
      const result = date(time);
      return result.slice(0, 4) === date(now).slice(0, 4) ? result.slice(5) : result;
    },
  };
}

function modelStyle(ctx, modelId) {
  const seriesClass = ctx.format.modelSeries(modelId);
  return { modelId, seriesClass, accentVar: `var(--${seriesClass})` };
}

// The store retracts live values independently of the history. Only a dated,
// explicitly historical note may survive a withdrawal.
function reading(pool, header, ui, google) {
  const point = google ? pool.current : pool;
  const checked = stamp(google ? point?.checkedAt : point?.observedAt);
  const reset = stamp(point?.resetAt);
  const cutoff = stamp(header?.asOf);
  const expired = stamp(header?.validUntil) <= ui.now || stamp(pool.validUntil) <= ui.now;
  const validState = google ? ["observed", "no_reset"].includes(point?.state) : point?.state === "active";
  const poolIssue = google && pool.reasons?.find(code => ["stale", "expired", "conflict", "unavailable"].includes(code));
  const issue = pool.withdrawalReason || poolIssue
    || (!validState ? point?.state || "unavailable" : null)
    || (google && pool.instanceState === "unavailable" ? "unavailable" : null)
    || (reset <= ui.now ? "reset_pending" : expired ? "expired" : null)
    || (!Number.isFinite(cutoff) ? "loading" : !Number.isFinite(checked) ? "missing_time" : null)
    || (checked > cutoff ? "invalid_window" : null)
    || (!google && !Number.isFinite(reset) ? "no_reset" : null)
    || (!percent(point.remainingPercent) ? "missing_percent" : null);
  const withdrawn = pool.withdrawalReason || ["withdrawn", "expired", "reset_pending", "stale", "disconnected"].includes(issue);
  const state = !issue ? "live" : withdrawn ? "withdrawn" : "gap";
  const previous = pool.historicalReading?.value;
  const historic = google ? previous?.current ?? pool.history?.at(-1) : previous;
  const when = ui.time(stamp(google ? historic?.checkedAt : historic?.observedAt));
  let note = "";
  if (issue && when && percent(historic?.remainingPercent)) {
    note = `${when} 当时剩余 ${ui.pct(historic.remainingPercent)}`;
  } else if (issue && !google && Number.isFinite(checked) && percent(point.usedPercent) && point.state !== "conflict") {
    note = `原报已用 ${ui.pct(point.usedPercent)}`;
  }
  const reason = issue && (reasons.get(issue) || explain(pool.reasons) || explain(pool.instanceReasons) || "来源未给当前读数");
  return {
    state, value: issue ? null : point.remainingPercent, checked, reset, reason, note,
    observed: ui.time(checked) || "观测时刻未报告",
    resets: ui.time(reset) || reasons.get("no_reset"),
  };
}

function accountGap(account, scheme, ctx) {
  if (account?.state === "ambiguous") return "账户绑定有歧义";
  if (account?.state === "missing") return "账户未绑定";
  if (account?.scopeKey && ["ready", "partial"].includes(account.state)) return "";
  const failure = ctx.store?.outcome?.("/api/v1/claude/scheme-b")?.reason;
  return explain(account?.reasons) || reasons.get(failure) || (scheme?.header ? "未取得账户绑定" : "正在读取账户");
}

function familyReadings(account, pools) {
  const byKey = new Map(pools.filter(row => row.key).map(row => [row.key, row]));
  return families.flatMap(model => {
    const limit = account.bottlenecks?.find(item => item.family === model.family);
    if (!limit) return [];
    const required = (limit.applicablePoolKeys ?? []).map(key => byKey.get(key));
    const limiting = (limit.limitingPoolKeys ?? []).map(key => byKey.get(key));
    const live = !limit.gap && percent(limit.remainingPercent)
      && required.length > 0 && required.every(row => row?.state === "live")
      && limiting.length > 0 && limiting.every(row => required.includes(row));
    const invalid = required.find(row => row && row.state !== "live");
    if (!live) return [{
      ...model, state: invalid?.state ?? "gap", limiting: [],
      reason: invalid ? `${invalid.name}：${invalid.reason}` : reasons.get(limit.gap) ?? reasons.get("pool_unavailable"),
    }];
    const tied = limiting.length > 1;
    return [{
      ...model, state: "live", value: limit.remainingPercent, limiting,
      pool: tied ? "多池并列" : limiting[0].name,
      resets: tied ? limiting.map(row => join(row.name, row.resets)).join("；") : limiting[0].resets,
    }];
  });
}

function accountCard(ctx, scheme, slot, ui) {
  const { escHtml: esc, renderBalanceOverview, renderHeroModelCard } = ctx.cards;
  const account = scheme?.accounts?.find(item => item.slot === slot);
  const label = ctx.accountLabels[slot];
  const selected = scheme?.activeAccount === slot;
  const gap = accountGap(account, scheme, ctx);
  const pools = gap ? [] : (account.pools ?? []).filter(pool =>
    (!pool.slot || pool.slot === slot) && (!pool.scopeKey || pool.scopeKey === account.scopeKey))
    .map(pool => ({
      name: anthropicPoolName(pool), key: pool.poolKey, source: sources.get(pool.source) ?? "原生读数",
      ...reading(pool, scheme.header, ui, false),
    }));
  const models = gap ? [] : familyReadings(account, pools);
  const head = models.find(model => model.state === "live");
  const shared = head && models.length > 1 && models.every(model =>
    model.value === head.value && model.limiting.length === head.limiting.length
    && model.limiting.every(row => head.limiting.includes(row)));
  const overview = renderBalanceOverview(head ? {
    state: "live", remainingPercent: head.value,
    label: `${label} · ${shared ? "" : head.name + " "}最紧池 ${ui.pct(head.value)}`,
    meta: join(head.pool, [...new Set(head.limiting.map(row => row.observed))].join("、") + " 观测",
      shared && "模型共用额度，不可相加"),
  } : {
    state: models.some(model => model.state === "withdrawn") ? "withdrawn" : "gap",
    label: join(label, gap || "缺少当前瓶颈读数"),
    meta: gap ? "" : models[0]?.reason ?? "未报告主力模型适用池",
  });
  const cards = models.map(model => renderHeroModelCard({
    provider: "anthropic", ...modelStyle(ctx, model.modelId), label: model.label,
    primaryLabel: "原生剩余额度", primaryValue: model.reason ? "未发布" : ui.pct(model.value),
    primarySub: model.pool, secondaryLabel: model.resets ? "下次重置" : "", secondaryValue: model.resets,
    statusNote: model.reason,
  })).join("");
  const named = new Set(models.flatMap(model => model.limiting));
  const windows = pools.sort((a, b) => Number(named.has(a)) - Number(named.has(b))).map(row => {
    const detail = named.has(row) ? "" : join(row.reason || `剩余 ${ui.pct(row.value)}`,
      Number.isFinite(row.reset) ? `重置 ${row.resets}` : row.resets);
    return `<div><dt>${esc(row.name)}</dt><dd>${detail ? esc(detail) + " " : ""}<small>${
      esc(join(row.source, row.observed, row.note))}</small></dd></div>`;
  }).join("");
  const usage = !gap && count(account.exact48h) ? `已核 ${ctx.format.number(account.exact48h)} Token` : gap || "未取得已核用量";
  return `<article class="v1-account v1-switch-card" data-account="${slot}" data-model-count="${models.length}">
    <button type="button" class="v1-account-switch" data-slot-account="${slot}" aria-pressed="${selected}"
      aria-controls="an-r1b an-r2a an-r2b">${esc(label)}<span>${selected ? "当前查看" : "查看用量"}</span></button>
    ${overview}
    ${cards ? `<div class="balance-spotlight">${cards}</div>` : ""}
    <div class="v1-account-details">
      ${windows ? `<dl class="v1-pool-list">${windows}</dl>` : ""}
      <p class="v1-account-total">近 48 小时 · ${esc(join(usage, account?.state === "partial" && "部分覆盖"))}</p>
      ${account?.historyTruncated ? "<small>额度历史仅保留最近 2,000 条</small>" : ""}
    </div>
  </article>`;
}

const components = [
  ["输入", "input"], ["缓存读", "cache_read", "cacheRead"],
  ["5m 写", "cache_write_5m", "cacheWrite5m"], ["1h 写", "cache_write_1h", "cacheWrite1h"],
  ["未分 TTL 写", "cache_write_unsplit", "cacheWriteUnsplit"], ["输出", "output"],
];

function modelRow(ctx, model) {
  const { escHtml: esc } = ctx.cards;
  const amount = n => count(n) ? ctx.format.number(n) : "未记录";
  const fields = model.components ?? {};
  const details = components.flatMap(([label, key, alias]) => {
    const value = Object.hasOwn(fields, key) ? fields[key] : alias && fields[alias];
    return value === undefined ? [] : [`<div><dt>${label}</dt> <dd>${esc(amount(value))}</dd></div>`];
  });
  const name = families.find(item => item.modelId === model.model)?.label || model.model || "型号未报告";
  return `<div><strong>${esc(name)}</strong> <b>${esc(amount(model.exact))}</b>
    <small>其中子代理 ${esc(amount(model.subagent))}</small>
    ${details.length ? `<dl class="v1-components">${details.join("")}</dl>` : ""}
    ${model.reasons?.length ? esc(explain(model.reasons)) : ""}</div>`;
}

function anthropicPanels(ctx, ui) {
  const scheme = ctx.schemeB;
  const esc = ctx.cards.escHtml;
  const account = scheme?.accounts?.find(item => item.slot === scheme.activeAccount);
  const label = ctx.accountLabels[scheme?.activeAccount] ?? "账户";
  const gap = accountGap(account, scheme, ctx);
  const exact = !gap && count(account.exact48h);
  const coverage = gap || (account.state === "partial" ? "部分覆盖" : "原生账本");
  const notes = !gap && explain(account.reasons?.filter(code => !["history_truncated", "pool_unavailable"].includes(code)));
  const rows = gap ? "" : (account.models48h ?? []).map(model => modelRow(ctx, model)).join("");
  const at = ui.time(stamp(scheme?.header?.asOf));
  return [
    `<div class="card-head"><h2 id="an-r1a-h">机构与个人额度</h2><span>原生比例 · 未换算 Token</span></div>
    <div class="v1-accounts" role="group" aria-label="切换账户用量与图表" data-live>
      ${slots.map(slot => accountCard(ctx, scheme, slot, ui)).join("")}
    </div>`,
    `<div class="card-head"><h2 id="an-r1b-h">${esc(label)} · 近 48 小时用量</h2><span>${esc(coverage)}</span></div>
    <div class="v1-stack" data-live>
      <div class="v1-exact"><strong>${exact ? esc(ctx.format.number(account.exact48h)) : esc(gap || "未取得已核用量")}</strong>
        ${exact ? "<span>已核 Token</span>" : ""}</div>
      ${rows ? `<div class="v1-model-ledger">${rows}</div>` : ""}
      ${notes ? `<small>${esc(notes)}</small>` : ""}
      <p class="v1-foot"><span>${esc(join("分账户为滚动 48 小时", at && "截至 " + at, refreshNote(scheme?.header)))}</span>
        <a href="#claude-account-scope">选择原生账本范围</a></p>
    </div>`,
  ];
}

function googleBalances(ctx, obs, ui) {
  const { renderHeroModelCard, renderBalanceOverview } = ctx.cards;
  const neon = renderHeroModelCard({
    provider: "google", ...modelStyle(ctx, "gemini-4-neon"), label: "Gemini 4 Neon",
    primaryLabel: "额度池对应", primaryValue: "未证实", primarySub: "按 Antigravity 原生池查看",
  });
  const instances = new Map();
  const pools = (obs?.pools ?? []).map(pool => {
    if (!instances.has(pool.instanceKey)) instances.set(pool.instanceKey, instances.size + 1);
    const row = reading(pool, obs.header, ui, true);
    return {
      ...row,
      ...googlePoolInfo(pool, instances.get(pool.instanceKey), ctx.format),
      observation: Number.isFinite(row.checked) && row.observed + " 观测",
    };
  });
  const live = pools.filter(row => row.state === "live");
  const soon = live.filter(row => Number.isFinite(row.reset)).sort((a, b) => a.reset - b.reset)[0];
  const focus = soon ?? live.sort((a, b) => b.checked - a.checked)[0] ?? pools[0];
  const card = row => renderHeroModelCard({
    provider: "google", label: row.label, accentVar: "var(--v1-google)", primaryLabel: "原生剩余额度",
    primaryValue: row.state === "live" ? ui.pct(row.value) : "", primarySub: join(row.detail, row.observation),
    ringPercent: row.value, ringState: row.state,
    secondaryLabel: row.state === "live" ? "下次重置" : Number.isFinite(row.reset) ? "原报重置" : "",
    secondaryValue: row.state === "live" || Number.isFinite(row.reset) ? row.resets : "",
    statusNote: join(row.reason, row.note),
  });
  let summary;
  if (!focus) {
    const failure = ctx.store?.outcome?.("/api/v1/t3/antigravity/observations")?.reason;
    summary = renderBalanceOverview({
      state: "gap", label: "Antigravity 原生池",
      meta: explain(obs?.header?.reasons) || reasons.get(failure) || (obs?.header ? "缓存未报告额度池" : "正在读取额度缓存"),
    });
  } else {
    const selection = focus.reason || (pools.length > 1 && (soon ? "最早重置的池" : "最近观测"));
    summary = renderBalanceOverview({
      remainingPercent: focus.value, state: focus.state,
      label: join(focus.label, focus.state === "live" && "剩 " + ui.pct(focus.value)),
      meta: join(focus.detail, selection, focus.observation, focus.note),
      resetHeading: focus.state === "live" ? "下次重置" : "原报重置",
      resetsAtLabel: focus.state === "live" || Number.isFinite(focus.reset) ? focus.resets : "",
    });
  }
  const others = pools.filter(row => row !== focus).map(card).join("");
  const refresh = refreshNote(obs?.header);
  return `<div class="card-head"><h2 id="gg-r1a-h">Google · Antigravity 额度</h2>
    <a href="#t3-limits">缓存来源核对</a></div>
    <div class="v1-stack" data-live>
      <div class="v1-google-focus">${neon}${summary}</div>
      ${others ? `<div class="balance-spotlight v1-pool-grid">${others}</div>` : ""}
      ${refresh ? `<small>${refresh}</small>` : ""}
    </div>`;
}

function googleUsage(ctx, obs, ui) {
  const { escHtml: esc, renderUsagePeriodCard } = ctx.cards;
  const { formatTokens, number } = ctx.format;
  const today = ui.day(ui.now);
  // The first instant of a civil day need not be 00:00 on a DST boundary.
  const starts = (time, date) => Number.isFinite(time) && ui.day(time) === date && ui.day(time - 1) !== date;
  const current = new Map();
  for (const row of obs?.usage ?? []) {
    const start = stamp(row.from), end = stamp(row.to);
    if (!Number.isFinite(end)) continue;
    if (row.period === "today" && (!starts(start, today) || end < start)) continue;
    if (row.period === "yesterday" && (!starts(end, today) || !starts(start, ui.day(end - 1)))) continue;
    const prior = current.get(row.period);
    if (!prior || end > stamp(prior.to)) current.set(row.period, row);
  }
  const header = obs?.overviewHeader;
  const failure = ctx.store?.outcome?.("/api/v1/overview/snapshot", { view: "google" })?.reason;
  const missing = reasons.get(failure) || (header ? "未读取该时段" : "正在读取 T3 用量");
  const notes = new Set();
  const rolling = current.get("48h");
  let complete = count(rolling?.exact) && rolling.coverage === "complete", available = count(rolling?.exact);
  const cards = periods.map(([periodKey, label]) => {
    const row = current.get(periodKey);
    const known = count(row?.exact);
    const partial = row?.coverage === "partial";
    const reason = explain(row?.reasons);
    if (reason) notes.add(reason);
    if (!known || row.coverage !== "complete") complete = false;
    if (known) available = true;
    const exact = known ? number(row.exact) : "";
    const daily = periodKey === "today" || periodKey === "yesterday";
    return renderUsagePeriodCard({
      periodKey, label: join(label, partial && "部分覆盖"), interactive: false, rows: [], deltaNote: "",
      primaryValue: known ? daily ? exact : formatTokens(row.exact) : !row ? missing : reason || "来源未给已核数",
      exactDetail: exact,
    });
  }).join("");
  const recent = count(rolling?.exact) ? `近 48 小时已核 ${number(rolling.exact)} Token`
    : join("近 48 小时", rolling ? "未取得已核数" : missing);
  const coverage = explain(rolling?.reasons);
  if (coverage) notes.add(coverage);
  const badge = available ? complete ? "T3 已核" : "T3 已核 · 部分覆盖" : current.size ? "T3 已核用量缺失" : missing;
  const at = ui.time(stamp(header?.asOf));
  return `<div class="card-head usage-summary-head"><h2 id="gg-r1b-h">Google · Token 用量</h2>
      <span class="source-badge">${esc(badge)}</span></div>
    <div class="usage-summary-periods ts-usage-grid v1-periods" data-live>${cards}</div>
    <div class="v1-foot"><span>${esc(join(recent, rolling?.coverage === "partial" && "部分覆盖",
      ...notes, at && "截至 " + at, refreshNote(header)))}</span><a href="#t3-model-title">模型与实例</a></div>`;
}

function googlePanels(ctx, ui) {
  return [googleBalances(ctx, ctx.agObs, ui), googleUsage(ctx, ctx.agObs, ui)];
}

function createProviderView(rootEl, ctx, prefix, panels) {
  const anthropic = prefix === "an";
  const [left, right, quota, flow] = ["r1a", "r1b", "r2a", "r2b"].map(id => rootEl.querySelector(`#${prefix}-${id}`));
  const doc = rootEl.ownerDocument;
  let active = !rootEl.hidden, disposed = false;
  let quotaChart, flowChart, clock, selected;
  let previous = [];

  function mountFlow() {
    flowChart?.dispose();
    flowChart = renderTokenFlowChart(flow, ctx);
  }

  function mountCharts() {
    quotaChart?.dispose();
    quotaChart = renderQuotaHistoryChart(quota, ctx);
    mountFlow();
  }

  function onClick(event) {
    if (!active || disposed) return;
    const slot = event.target.closest("button[data-slot-account]")?.dataset.slotAccount;
    const machine = flow.dataset.v1Scope === "machine";
    if (slots.includes(slot)) {
      flow.dataset.v1Scope = "account";
      if (slot !== ctx.schemeB.activeAccount) ctx.schemeB.setActiveAccount(slot);
      else if (machine) mountFlow();
    } else if (event.target.closest("[data-v1-machine-flow]")) {
      flow.dataset.v1Scope = machine ? "account" : "machine";
      mountFlow();
    }
  }

  function render() {
    if (disposed) return;
    if (!clock || clock.timeZone !== ctx.tz) clock = clockFor(ctx.tz);
    const now = ctx.now?.() ?? Date.now();
    const markup = panels(ctx, {
      now, day: clock.day, time: time => clock.label(time, now),
      pct: value => ctx.format.formatPercent(value, Number.isInteger(value) ? 0 : 1).replace(/\.0%$/, "%"),
    });
    const fragments = markup.map((html, i) => {
      if (previous[i] === html) return null;
      const template = doc.createElement("template");
      template.innerHTML = html;
      return template.content;
    });
    if (anthropic) {
      if (selected !== ctx.schemeB?.activeAccount || !flow.dataset.v1Scope) flow.dataset.v1Scope = "account";
      selected = ctx.schemeB?.activeAccount;
    } else {
      right.classList.add("usage-summary-strip", "v1-usage");
    }
    [left, right].forEach((slot, i) => {
      if (!fragments[i]) return;
      const focus = slot.contains(doc.activeElement) ? doc.activeElement : null;
      const key = focus?.dataset.slotAccount;
      slot.replaceChildren(fragments[i]);
      if (focus) slot.querySelector(key ? `[data-slot-account="${key}"]` : "a")?.focus({ preventScroll: true });
    });
    previous = markup;
    // A hidden view can receive store ticks. Refresh its charts on activation.
    if (active || !quotaChart) mountCharts();
    for (const slot of [left, right, quota, flow]) slot.removeAttribute("aria-busy");
    rootEl.dataset.v1Ready = "true";
  }

  if (anthropic) rootEl.addEventListener("click", onClick);
  return {
    render,
    activate() {
      if (disposed) return;
      if (!quotaChart) render("activate");
      else if (!active) mountCharts();
      active = true;
    },
    deactivate() { active = false; },
    dispose() {
      if (disposed) return;
      disposed = true;
      if (anthropic) {
        rootEl.removeEventListener("click", onClick);
        delete flow.dataset.v1Scope;
      } else {
        right.classList.remove("usage-summary-strip", "v1-usage");
      }
      quotaChart?.dispose();
      flowChart?.dispose();
      delete rootEl.dataset.v1Ready;
    },
  };
}

export function createAnthropicVariantView(rootEl, ctx) {
  return createProviderView(rootEl, ctx, "an", anthropicPanels);
}

export function createGoogleVariantView(rootEl, ctx) {
  return createProviderView(rootEl, ctx, "gg", googlePanels);
}
