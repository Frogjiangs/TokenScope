const providers = new Map([["openai", "OpenAI"], ["anthropic", "Anthropic"], ["google", "Google"], ["deepseek", "DeepSeek"]]);
const periods = new Map([
  ["today", "今日"], ["yesterday", "昨日"], ["7d", "近 7 天"], ["30d", "近 30 天"], ["all", "全部历史"],
]);
const openaiModels = [
  { id: "gpt-6.3-astra", label: "GPT-6.3 Astra" },
  { id: "gpt-6.2-sol", label: "GPT-6.2 Sol" },
];
const families = [
  { id: "claude-opus-5-6", label: "Opus 5.6", family: "opus", name: "Opus" },
  { id: "claude-fable-5-2", label: "Fable 5.2", family: "fable", name: "Fable" },
];
const neon = Object.freeze({ id: "gemini-4-neon", label: "Gemini 4 Neon" });
const counts = n => Number.isSafeInteger(n) && n >= 0;
const percent = n => Number.isFinite(n) && n >= 0 && n <= 100;
const join = (...items) => items.filter(Boolean).join(" · ");
const reasons = new Map(Object.entries({
  balance_unavailable: "来源未发布当前余额", pool_unavailable: "必要池缺失、未核实或已失效",
  missing_account: "账户未绑定", ambiguous_account: "账户绑定有歧义", key_collision: "账户标识冲突",
  missing: "来源未报告读数", unavailable: "来源不可用", disconnected: "本机服务已断联",
  unverified: "账户待核对", inactive: "额度池未生效", unknown_state: "未报告额度池是否生效",
  missing_percent: "比例未报告", no_reset: "来源未给重置时刻", plan_unverified: "套餐或档位待核对",
  conflict: "读数冲突，未发布当前值", invalid_window: "读数不在本轮内", no_cache: "本机未找到额度缓存",
  stale: "读数已过有效期", expired: "读数已到期", reset_pending: "已过重置时刻，等待新读数",
  no_valid_until: "来源未给读数有效期", withdrawn: "当前余量已撤",
  overflow: "超出安全整数范围", pending_usage: "重叠用量待核实", undated_turn: "有记录缺少时间",
  native_coverage_unknown: "原生记录覆盖待核实", t3_coverage_unknown: "T3 覆盖待核实",
  no_coverage: "本期缺少已核记录", coverage_unknown: "覆盖待核实", collector_lag: "采集未追平",
  t3_overlap_excluded: "T3 重叠记录未计入", estimate_unavailable: "OpenAI 估算未取得",
  request_failed: "本机读取失败", refresh_failed: "更新失败，保留上次读数",
}));
const reason = (row, fallback) => row?.reasons?.map(code => reasons.get(code)).find(Boolean) ?? fallback;

function time(value) {
  const ms = typeof value === "number" ? value : Date.parse(value);
  return Number.isFinite(ms) ? ms : null;
}

function localTime(tz) {
  const fmt = options => new Intl.DateTimeFormat("zh-CN", { timeZone: tz, ...options }).format;
  const day = fmt({ month: "2-digit", day: "2-digit" });
  const full = fmt({ year: "numeric", month: "2-digit", day: "2-digit" });
  const clock = fmt({ hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
  const now = Date.now();
  const stamp = (ms, short = false) => {
    if (ms == null) return "";
    const sameYear = full(ms).slice(0, 4) === full(now).slice(0, 4);
    if (short && sameYear && day(ms) === day(now)) return clock(ms);
    return (sameYear ? day(ms) : full(ms)) + " " + clock(ms);
  };
  return { now, stamp };
}

// Shared cards return escaped HTML. A template keeps the whole mount detached,
// including the selected period, until its controls and content agree.
function fragmentFor(doc, html) {
  const template = doc.createElement("template");
  template.innerHTML = html;
  return template.content;
}

function commit(slotEl, fragment) {
  const current = slotEl.ownerDocument.activeElement;
  const focused = current && slotEl.contains(current) ? current : null;
  const period = focused?.dataset.period;
  const href = focused?.getAttribute("href");
  slotEl.replaceChildren(fragment);
  const next = period ? slotEl.querySelector(`button[data-period="${period}"]`)
    : href ? [...slotEl.querySelectorAll("a[href]")].find(link => link.getAttribute("href") === href) : null;
  next?.focus({ preventScroll: true });
}

function modelProps(format, model) {
  const seriesClass = format.modelSeries(model.id);
  return { modelId: model.id, label: model.label, seriesClass, accentVar: `var(--${seriesClass})` };
}

function reading(row, format, local) {
  const pct = n => format.formatPercent(n).replace(/\.0%$/, "%");
  const reset = time(row.resetAt);
  const until = time(row.validUntil);
  const observed = time(row.observedAt);
  const numeric = percent(row.remainingPercent);
  const hasValue = numeric || counts(row.remainingTokens) || counts(row.fullTokens);
  const issue = row.reasons?.find(code => ["conflict", "stale", "expired", "disconnected", "unavailable"].includes(code));
  const reported = issue ?? row.state;
  const active = ["active", "observed", "ready", "live"].includes(reported)
    || row.provider === "google" && reported === "no_reset";
  const withdrawn = row.withdrawalReason || (["withdrawn", "expired", "stale", "disconnected"].includes(reported) && reported)
    || (reset != null && reset <= local.now && "reset_pending")
    || (until != null && until <= local.now && "expired")
    || (active && hasValue && until == null && "no_valid_until");
  const live = !withdrawn && active && row.basis !== "gap" && hasValue;
  const state = withdrawn ? "withdrawn" : live && numeric ? "live" : "gap";
  const previous = row.historicalReading?.value;
  const priorTime = time(previous?.observedAt ?? row.historicalReading?.asOf);
  const past = withdrawn && priorTime != null && percent(previous?.remainingPercent)
    ? `${local.stamp(priorTime, true)} 当时剩余 ${pct(previous.remainingPercent)}` : "";
  const problem = withdrawn ? reasons.get(withdrawn) ?? "当前余量已撤"
    : reasons.get(issue) ?? reason(row, reasons.get(row.state) ?? (live ? "比例未报告" : "暂无当前读数"));
  return {
    row, live, state, observed, reset, remainingPercent: state === "live" ? row.remainingPercent : null,
    value: state === "live" ? pct(row.remainingPercent) : state === "withdrawn" ? "当前余量已撤" : "暂无读数",
    meta: state === "live" ? join(observed == null ? "观测时间未报告" : local.stamp(observed, true) + " 读数",
      row.remainingPercent <= 10 && "余量低") : join(problem, past),
    resetsAtLabel: reset == null ? "来源未给重置时刻" : reset <= local.now ? "已过重置时刻" : local.stamp(reset),
  };
}

function openaiSection(ctx, rows) {
  const { cards, format } = ctx;
  const models = openaiModels.map(model => ({
    model, item: rows.find(({ row }) => row.model === model.id)
      ?? rows.find(({ row }) => row.model && format.modelSeries(row.model) === format.modelSeries(model.id)),
  }));
  const [a, b] = models.map(m => m.item);
  const shared = a?.state === "live" && b?.state === "live" && a.row.scopeKey && a.row.poolKey
    && a.row.scopeKey === b.row.scopeKey && a.row.poolKey === b.row.poolKey
    && a.reset != null && a.reset === b.reset && a.observed != null && a.observed === b.observed
    && a.remainingPercent === b.remainingPercent;
  const meters = models.filter(({ item }, i) => item && (!shared || i === 0)).map(({ item, model }) =>
    cards.renderBalanceOverview({
      state: item.state, remainingPercent: item.remainingPercent,
      label: join(!shared && model.label, item.state === "live" ? "官方剩余 " + item.value : item.value),
      meta: join(item.row.poolKey === "primary" && "主窗口", item.meta),
      resetsAtLabel: item.resetsAtLabel, resetHeading: "下次重置",
    })).join("");
  const estimates = models.map(({ item, model }) => {
    const amount = n => item?.live && counts(n) ? `约 ${format.formatTokens(n)}` : null;
    const remaining = amount(item?.row.remainingTokens);
    const full = amount(item?.row.fullTokens);
    return cards.renderHeroModelCard({
      provider: "openai", ...modelProps(format, model),
      badgeText: item?.live && item.row.basis === "preview" ? "预览换算" : "",
      primaryLabel: "预计剩余 Token", primaryValue: remaining ?? (item?.live ? "剩余未报告" : "暂无换算"),
      secondaryLabel: "整轮", secondaryValue: full ?? "整轮未报告",
      statusNote: !item ? "未收到该模型的换算依据"
        : item.live && (!remaining || !full) ? reason(item.row, "来源未给相应换算值") : "",
    });
  }).join("");
  return `<section class="v1-provider" data-provider="openai" aria-label="OpenAI">
    <div class="v1-section-head"><strong>OpenAI</strong>${shared ? "<small>整池按单一模型折算 · 不可相加</small>" : ""}
      <a href="#ov-compare-openai">换算依据</a></div>
    ${meters}<div class="balance-spotlight">${estimates}</div>
  </section>`;
}

const windows = new Map([
  ["five_hour", "5 小时会话池"], ["weekly_all", "7 天全模型池"], ["weekly_opus", "7 天 Opus 池"],
  ["weekly_sonnet", "7 天 Sonnet 池"], ["weekly_oauth_apps", "7 天 OAuth 应用池"], ["weekly_cowork", "7 天 Cowork 池"],
]);

export function anthropicPoolName(pool) {
  if (pool?.scope !== "weekly_scoped") return windows.get(pool?.scope) ?? "池名未核对";
  const model = pool.model?.toLowerCase();
  const family = ["Opus", "Sonnet", "Fable", "Haiku"].find(name => model?.includes(name.toLowerCase()));
  return family ? `7 天 ${family} 池` : "7 天专属池";
}

function anthropicAccount(ctx, slot, rows) {
  const { cards, format } = ctx;
  const esc = cards.escHtml;
  const label = ctx.accountLabels[slot];
  const own = rows.filter(({ row }) => row.slot === slot);
  const scopes = new Set(own.map(item => item.row.scopeKey).filter(Boolean));
  const [scope] = scopes;
  const account = scope && ctx.schemeB?.accounts?.find(a => a.slot === slot && a.scopeKey === scope);
  const pools = new Map();
  // A repeated W4 observation can constrain both families. The native account
  // supplies names only; its own snapshot is not the overview's measurement.
  for (const item of own) {
    const { row } = item;
    if (scopes.size !== 1 || row.scopeKey !== scope || !row.poolKey) continue;
    const key = JSON.stringify([slot, scope, row.poolKey, item.reset]);
    const native = account?.pools?.find(p => p.poolKey === row.poolKey && (!p.scopeKey || p.scopeKey === scope));
    const pool = pools.get(key) ?? { ...item, name: anthropicPoolName(native), limits: new Set() };
    if (item.state !== "live") Object.assign(pool, item);
    else if (pool.state === "live" && pool.remainingPercent !== item.remainingPercent) {
      Object.assign(pool, { state: "gap", remainingPercent: null, value: "暂无读数", meta: reasons.get("conflict") });
    }
    for (const family of row.limitingFamilies ?? []) pool.limits.add(family);
    pools.set(key, pool);
  }
  const available = [...pools.values()];
  const models = families.map(model => {
    const limits = available.filter(pool => pool.limits.has(model.family));
    if (!limits.length) return null;
    const first = limits.find(pool => pool.state !== "live") ?? limits[0];
    return { model, limits, first };
  }).filter(Boolean);
  const head = models.find(item => item.first.state === "live") ?? models[0];
  const shared = models.length === 2 && models[0].limits.length === models[1].limits.length
    && models[0].limits.every(pool => models[1].limits.includes(pool));
  const meter = head?.first;
  const missing = scopes.size > 1 ? "账户绑定有歧义" : reason(own.find(({ row }) => row.basis === "gap")?.row,
    available.length ? "必要池未核实，无法确定最紧池" : "未收到该账户的额度池");
  const overview = cards.renderBalanceOverview({
    state: meter?.state ?? "gap", remainingPercent: meter?.remainingPercent,
    label: head ? `${label} · ${shared ? "" : head.model.name + " "}最紧池 ${meter.value}` : label,
    meta: meter ? join(head.limits.length > 1 && "多池并列", meter.meta, shared && "模型共用额度，不可相加") : missing,
  });
  const cardsHtml = models.map(({ model, limits, first }) => cards.renderHeroModelCard({
    provider: "anthropic", ...modelProps(format, model),
    primaryLabel: "原生剩余额度", primaryValue: first.value,
    primarySub: limits.length > 1 ? "并列限制池" : first.name,
    secondaryLabel: "下次重置", secondaryValue: limits.length > 1
      ? limits.map(pool => join(pool.name, pool.resetsAtLabel)).join("；") : first.resetsAtLabel,
    statusNote: first.state !== "live" || first !== meter ? first.meta : "",
  })).join("");
  const gaps = head ? families.filter(model => !models.some(m => m.model === model)).map(model => {
    const gap = own.find(({ row }) => row.model === model.id && row.basis === "gap");
    return gap ? `<small>${esc(join(model.label, gap.meta))}</small>` : "";
  }).join("") : "";
  const others = models.length < 2 ? available.filter(pool => !models.some(m => m.limits.includes(pool))) : [];
  const extras = others.map(pool => `<div><dt>${esc(pool.name)}</dt>
    <dd>${esc(join(pool.state === "live" ? pool.value : pool.meta, "重置：" + pool.resetsAtLabel))}</dd></div>`).join("");
  return `<section class="v1-account" data-account="${slot}" data-model-count="${models.length}" aria-label="${esc(label)}">
    ${overview}${cardsHtml ? `<div class="balance-spotlight">${cardsHtml}</div>` : ""}
    ${gaps || extras ? `<div class="v1-account-details">${gaps}${extras ? `<dl class="v1-pool-list">${extras}</dl>` : ""}</div>` : ""}
  </section>`;
}

export function googlePoolInfo(meta, instance, format) {
  const { groupName, poolName, windowSeconds } = meta ?? {};
  const name = groupName?.replace(/系列共享池$/, "共享池") || poolName || "池名未核对";
  const window = windowSeconds === 18000 ? "5h" : windowSeconds === 604800 ? "7d"
    : windowSeconds && format.windowLabel(windowSeconds);
  return {
    label: join(name, window),
    detail: join(instance && `实例 ${instance}`, groupName && !poolName?.includes(groupName) && groupName, poolName),
  };
}

function googleSection(ctx, rows) {
  const { cards, format, panel } = ctx;
  const pools = rows.filter(({ row }) => row.scopeKey && row.poolKey);
  const live = pools.filter(p => p.state === "live");
  const soon = live.filter(p => p.reset != null).sort((a, b) => a.reset - b.reset)[0];
  const chosen = soon ?? (live.length ? live : pools).sort((a, b) => b.observed - a.observed)[0];
  const meta = chosen && panel.googleMeta?.get(JSON.stringify([chosen.row.scopeKey, chosen.row.poolKey]));
  const instance = chosen && (ctx.agObs?.instances?.findIndex(item => item.instanceKey === chosen.row.scopeKey) ?? -1) + 1;
  const info = googlePoolInfo(meta, instance, format);
  const scenario = cards.renderHeroModelCard({
    provider: "google", ...modelProps(format, neon), primaryLabel: "额度池对应",
    primaryValue: "未证实", primarySub: "按 Antigravity 原生池查看",
  });
  const native = cards.renderHeroModelCard({
    provider: "google", modelId: "", label: chosen ? info.label : "原生额度池",
    badgeText: pools.length > 1 && live.length ? (soon ? "最早重置的池" : "最近观测") : "",
    primaryLabel: "原生剩余额度", primaryValue: chosen?.value,
    primarySub: join(info.detail, chosen?.meta ?? "未收到原生池读数"),
    secondaryLabel: "下次重置", secondaryValue: chosen?.resetsAtLabel ?? "来源未给重置时刻",
    ringPercent: chosen?.remainingPercent, ringState: chosen?.state ?? "gap", accentVar: "var(--v1-google)",
  });
  return `<section class="v1-provider" data-provider="google" aria-label="Google">
    <div class="v1-section-head"><strong>Google</strong><a href="#ov-compare-google">全部池（${pools.length}）</a></div>
    <div class="balance-spotlight v1-google-pair">${scenario}${native}</div>
  </section>`;
}

function refreshNotice(header) {
  if (header?.refreshState === "failed") return reasons.get("refresh_failed");
  return header?.refreshPending || header?.refreshState === "refreshing" ? "更新中" : "";
}

export function renderHeroModels(slotEl, ctx) {
  const { panel, format, cards } = ctx;
  const local = localTime(ctx.tz);
  const items = panel.balances.map(row => reading(row, format, local));
  const provider = id => items.filter(({ row }) => row.provider === id);
  const anthropic = provider("anthropic");
  const notice = refreshNotice(panel.header);
  const body = !items.length ? cards.escHtml(reason(panel, panel.header ? "三家均未报告当前额度" : "正在读取三家额度…"))
    : `${openaiSection(ctx, provider("openai"))}
      <section class="v1-provider" data-provider="anthropic" aria-label="Anthropic">
        <div class="v1-section-head"><strong>Anthropic</strong><small>原生比例 · 未换算 Token</small></div>
        <div class="v1-accounts">${anthropicAccount(ctx, "school", anthropic)}${anthropicAccount(ctx, "personal", anthropic)}</div>
      </section>
      ${googleSection(ctx, provider("google"))}`;
  const fragment = fragmentFor(slotEl.ownerDocument, `
    <div class="card-head"><h2 id="ov-r1a-h">主力模型</h2>${notice ? `<span>${notice}</span>` : ""}
      <a class="v1-link" href="#ov-compare">查看各池依据</a></div>
    <div class="v1-stack" data-live>${body}</div>`);
  slotEl.classList.add("v1-hero");
  commit(slotEl, fragment);
  return { dispose() { slotEl.classList.remove("v1-hero"); } };
}

const part = (p, provider) => p?.parts?.find(row => row.provider === provider);
const complete = p => p?.coverage === "complete" && counts(p.exact) && [...providers.keys()].every(id => {
  const row = part(p, id);
  return counts(row?.exact) && row.coverage === "complete";
});

function deltaNote(period, format, exact = false) {
  const delta = period?.openaiEstimatedDelta;
  return counts(delta) ? `OpenAI +估 ${exact ? format.number(delta) : format.formatTokens(delta)}` : "OpenAI 估算未取得";
}

function providerRows(p, format, detailed = false) {
  const shares = detailed && complete(p) && p.exact > 0;
  return [...providers].map(([provider, label]) => {
    const row = part(p, provider);
    return {
      provider, label, color: `var(--v1-${provider})`,
      value: counts(row?.exact) ? format.number(row.exact) : reason(row, "未取得已核记录"),
      shareText: shares ? format.formatPercent(row.exact / p.exact * 100) : "",
    };
  });
}

function coverageNote(p) {
  if (!p) return "本期尚无已核记录";
  if (complete(p)) return "";
  const gaps = [...providers].map(([id, label]) => {
    const row = part(p, id);
    if (counts(row?.exact) && row.coverage === "complete") return "";
    return label + "：" + reason(row, counts(row?.exact) ? "部分覆盖" : "缺少已核记录");
  });
  return gaps.filter(Boolean).join("；") || reason(p, "部分覆盖");
}

function recentSummary(ctx, rolling) {
  const { cards, format, panel } = ctx;
  const esc = cards.escHtml;
  const summaries = [...providers].map(([provider, label]) => {
    const row = part(rolling, provider);
    const models = panel.models.filter(m => m.provider === provider && counts(m.exact) && m.exact > 0);
    const top = models.filter(m => m.model).sort((a, b) => b.exact - a.exact || a.model.localeCompare(b.model)).slice(0, 2);
    const unknown = models.find(m => !m.model);
    if (unknown) top.push(unknown);
    const entries = top.map(m => `<div><dt>${esc(m.model || "型号未报告")}</dt><dd>${esc(format.number(m.exact))}</dd></div>`);
    const amount = counts(row?.exact) ? `<strong>${esc(format.number(row.exact))}</strong>` : "";
    const note = !amount ? reason(row, "缺少近 48 小时已核记录") : row.coverage !== "complete" ? "部分覆盖" : "";
    return `<article class="v1-recent-card" data-provider="${provider}"><h4>${label}</h4>${amount}
      ${note ? `<small>${esc(note)}</small>` : ""}${entries.length ? `<dl>${entries.join("")}</dl>` : ""}</article>`;
  });
  return `<section class="v1-recent" aria-labelledby="v1-recent-h">
    <div class="v1-section-head"><h3 id="v1-recent-h">近 48 小时活跃模型速览</h3>
      <a href="#ov-models48h">全部模型</a></div>
    <div class="v1-recent-grid">${summaries.join("")}</div>
  </section>`;
}

// Keep only interaction keys across store remounts, never a prior snapshot's counts.
const selections = new WeakMap();

export function renderUsageSummary(slotEl, ctx) {
  const { cards, format, panel } = ctx;
  const doc = slotEl.ownerDocument;
  const data = new Map(panel.usage.map(p => [p.period, p]));
  const loading = !panel.header && !data.size;
  const badge = loading ? "读取中" : !panel.usage.some(p => counts(p.exact)) ? "无已核用量"
    : [...periods.keys(), "48h"].every(key => complete(data.get(key))) ? "已核用量" : "已核用量 · 部分覆盖";
  const periodCards = [...periods].map(([periodKey, label]) => {
    const p = data.get(periodKey);
    const daily = periodKey === "today" || periodKey === "yesterday";
    return cards.renderUsagePeriodCard({
      periodKey, label, interactive: !daily && !loading, rows: daily && !loading ? providerRows(p, format) : [],
      primaryValue: loading ? "读取中" : counts(p?.exact) ? format.formatTokens(p.exact) : "未核",
      exactDetail: daily && counts(p?.exact) ? format.number(p.exact) : "",
      deltaNote: loading ? "" : deltaNote(p, format),
    });
  }).join("");
  const stamp = localTime(ctx.tz).stamp(time(panel.header?.asOf));
  const gaps = new Set(panel.usage.filter(p => !complete(p)).map(coverageNote));
  const foot = join("主数仅含已核用量", stamp && "截至 " + stamp, refreshNotice(panel.header),
    !data.size && reason(panel, "未收到用量记录"), ...gaps);
  const fragment = fragmentFor(doc, `
    <div class="card-head usage-summary-head"><h2 id="ov-r1b-h">Token 用量总览</h2>
      <span class="source-badge" data-live>${badge}</span></div>
    <div class="usage-summary-periods ts-usage-grid v1-periods" data-live>${periodCards}</div>
    <div id="v1-usage-band" class="v1-context" data-mode="idle">${loading ? "" : recentSummary(ctx, data.get("48h"))}</div>
    <div class="v1-foot"><span>${cards.escHtml(loading ? "正在读取四家用量…" : foot)}</span><a href="#ov-breakdown">完整拆解</a></div>
    <span class="sr-only" role="status" aria-live="polite" aria-atomic="true"></span>`);
  const buttons = [...fragment.querySelectorAll("button[data-period]")];
  for (const button of buttons) button.setAttribute("aria-controls", "v1-usage-band");
  const band = fragment.querySelector("#v1-usage-band");
  const summaryNode = band.firstElementChild;
  const status = fragment.querySelector('[role="status"]');
  const saved = selections.get(slotEl);
  const state = data.has(saved?.key) ? saved : {};
  selections.set(slotEl, state);
  let visible = null;

  function show(key, pinned = false, announce = true) {
    state.key = key;
    state.pinned = pinned;
    band.dataset.mode = pinned ? "pinned" : key ? "preview" : "idle";
    for (const button of buttons) {
      const open = button.dataset.period === key;
      button.setAttribute("aria-expanded", String(open));
      if (open && pinned) button.setAttribute("data-open", "true");
      else button.removeAttribute("data-open");
    }
    if (visible === key) return;
    visible = key;
    if (!key) {
      band.replaceChildren(summaryNode);
      status.textContent = "";
      return;
    }
    const p = data.get(key);
    const periodLabel = periods.get(key);
    const totalExact = counts(p?.exact) ? format.number(p.exact) : "未核";
    const breakdownNode = fragmentFor(doc, cards.renderUsageBreakdownPanel({
      periodLabel, totalExact, deltaNote: deltaNote(p, format, true),
      rows: providerRows(p, format, true), coverageNote: coverageNote(p),
    })).firstElementChild;
    band.replaceChildren(breakdownNode);
    if (announce) status.textContent = `${periodLabel}，精确合计 ${totalExact}`;
  }

  if (state.key) show(state.key, state.pinned, false);
  slotEl.classList.add("usage-summary-strip", "v1-usage");
  commit(slotEl, fragment);

  const trigger = node => {
    const button = node?.closest?.("button[data-period]");
    return buttons.includes(button) ? button : null;
  };
  function enter(event) {
    if (event.pointerType === "touch") return;
    const button = trigger(event.target);
    if (!button) {
      if (state.key && band.contains(event.target) && event.type !== "focusin") state.hover = state.key;
      return;
    }
    if (button.contains(event.relatedTarget)) return;
    const key = button.dataset.period;
    if (event.type === "focusin") state.focus = key;
    else state.hover = key;
    if (!state.pinned) show(key);
  }
  function leave(event) {
    if (event.pointerType === "touch") return;
    const from = trigger(event.target) ?? (band.contains(event.target) ? band : null);
    if (!from || from.contains(event.relatedTarget) || band.contains(event.relatedTarget)) return;
    if (event.type === "focusout") state.focus = null;
    else state.hover = null;
    if (!state.pinned && !trigger(event.relatedTarget)) show(state.focus ?? state.hover ?? null);
  }
  function close() {
    state.focus = state.hover = null;
    if (state.key) show(null);
  }
  function escape(event) {
    if (event.key !== "Escape" || !state.key) return;
    event.preventDefault();
    close();
  }

  const listeners = new AbortController();
  const options = { signal: listeners.signal };
  slotEl.addEventListener("pointerover", enter, options);
  slotEl.addEventListener("pointerout", leave, options);
  slotEl.addEventListener("focusin", enter, options);
  slotEl.addEventListener("focusout", leave, options);
  slotEl.addEventListener("keydown", escape, options);
  slotEl.addEventListener("click", event => {
    const button = trigger(event.target);
    if (!button) {
      if (!band.contains(event.target)) close();
    } else if (state.pinned && state.key === button.dataset.period) close();
    else show(button.dataset.period, true);
  }, options);
  doc.addEventListener("click", event => { if (!slotEl.contains(event.target)) close(); }, options);
  doc.addEventListener("keydown", event => { if (!slotEl.contains(event.target)) escape(event); }, options);
  return {
    dispose() {
      listeners.abort();
      slotEl.classList.remove("usage-summary-strip", "v1-usage");
    },
  };
}
