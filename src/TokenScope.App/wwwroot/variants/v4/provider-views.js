import { glanceReason, idleClaudeWindow } from "../../t3-dashboard.js";
import { renderQuotaHistoryChart, renderTokenFlowChart } from "./charts-wiring.js";

const slots = ["school", "personal"];
const families = { "claude-opus-5-6": "opus", "claude-fable-5-2": "fable" };
const periods = { today: "今日", yesterday: "昨日", "7d": "近 7 天", "30d": "近 30 天", all: "全部历史" };
const components = [
  ["input", "非缓存输入"], ["cache_read", "缓存读", "cacheRead"],
  ["cache_write_5m", "缓存写入 5m", "cacheWrite5m"], ["cache_write_1h", "缓存写入 1h", "cacheWrite1h"],
  ["cache_write_unsplit", "缓存写入 · 未分 TTL", "cacheWriteUnsplit"], ["output", "输出"],
];
const reasonNames = new Map(Object.entries({
  inactive: "已停用", withdrawn: "来源已撤回读数", legacy_ttl: "旧记录未分 TTL",
  ttl_not_provided: "未报告缓存写入 TTL", ttl_conflict: "缓存写入 TTL 冲突", missing_evidence: "写入拆分证据缺失",
  invalid_usage: "部分用量记录无效", read_failed: "本机缓存读取失败",
  ambiguous_pool: "无法区分同名额度池", mapping_unavailable: "未取得模型绑定依据",
  balance_unavailable: "未取得当前额度", model_unknown: "未报告模型名称", undated_turn: "无时间记录未计入",
  pending_usage: "部分用量待核", t3_hourly_buckets: "T3 仅有小时桶",
  refresh_pending: "正在刷新快照", refresh_failed: "刷新失败，沿用上次有效快照",
}));
const reason = code => reasonNames.get(code) ?? glanceReason(code);
const join = values => [...new Set(values.filter(Boolean))].join("；");
const reasons = codes => join((codes ?? []).map(reason));
const count = value => Number.isSafeInteger(value) && value >= 0;
const percent = value => Number.isFinite(value) && value >= 0 && value <= 100;
const amount = (ctx, value) => count(value) ? ctx.format.number(value) : "未核";

function clock(timeZone) {
  const local = new Intl.DateTimeFormat("zh-CN", { timeZone, month: "2-digit", day: "2-digit",
    hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
  return at => Number.isFinite(Date.parse(at)) ? local.format(Date.parse(at)) : "";
}

function heading(id, text, status, esc) {
  return `<div class="card-head v4-head"><h2 id="${id}-h">${esc(text)}</h2>
    <span class="v4-status">${esc(status)}</span></div>`;
}

function poolName(pool) {
  if (!pool?.scope) return "池名待方案 B 读数";
  if (pool.scope === "five_hour") return "5 小时会话池";
  if (pool.scope === "weekly_all") return "7 天全模型池";
  if (pool.scope === "weekly_opus") return "7 天 Opus 池";
  if (pool.scope === "weekly_oauth_apps") return "7 天 OAuth 应用池";
  if (pool.scope === "weekly_cowork") return "7 天 Cowork 池";
  if (pool.scope === "weekly_sonnet") return "7 天 Sonnet 池";
  if (pool.scope === "weekly_fable" || (pool.scope === "weekly_scoped" && families[pool.model] === "fable")) return "7 天 Fable 池";
  return "模型专属周池";
}

const poolPercent = value => percent(value) ? `<strong class="v4-pool-percent">剩 ${value}%</strong>` : "";

// The store withdraws live values on expiry or disconnect. Historical points
// can explain a withdrawal, but can never supply a live ring.
function reading(pool, header, now) {
  const google = Object.hasOwn(pool, "current");
  const point = google ? pool.current : pool;
  const unavailable = google && pool.reasons?.find(code => ["conflict", "stale", "expired", "unavailable"].includes(code));
  const state = point?.state;
  let gap = pool.withdrawalReason || unavailable;
  if (!gap) {
    const valid = google ? state === "observed" || state === "no_reset" : state === "active";
    if (!valid) gap = state || "unavailable";
    else if (now >= Date.parse(point.validUntil ?? header?.validUntil)) gap = "expired";
    else if (now >= Date.parse(point.resetAt)) gap = "reset_pending";
    else if (!google && !Number.isFinite(Date.parse(point.resetAt)) &&
        !(idleClaudeWindow(point, now) && Date.parse(point.validUntil ?? header?.validUntil) > now)) gap = "no_reset";
    else if (!percent(point.remainingPercent)) gap = "missing_percent";
  }
  if (!gap) return { state: "live", value: point.remainingPercent, issue: "" };
  const withdrawn = pool.withdrawalReason || ["withdrawn", "expired", "stale", "reset_pending", "disconnected"].includes(gap);
  return { state: withdrawn ? "withdrawn" : "gap", value: null, issue: reason(state === "inactive" ? state : gap) };
}

function nativePool(ctx, row, stamp) {
  const { pool, state, value, name, issue } = row;
  const live = state === "live";
  const old = pool.historicalReading?.value;
  const observed = stamp(pool.observedAt);
  const previous = stamp(old?.observedAt);
  const historical = !live && previous && percent(old.remainingPercent) && pool.state !== "conflict"
    ? `${previous} 观测，当时余 ${old.remainingPercent}%` : "";
  const meta = join([issue, historical || (observed && "观测 " + observed)]);
  return `<div class="v4-meter">${ctx.cards.renderBalanceOverview({
    label: name, remainingPercent: value, state, meta, extraHtml: poolPercent(value),
    resetHeading: live ? "下次重置" : "当次重置", resetsAtLabel: pool.resetAt ? stamp(pool.resetAt) : "",
  })}</div>`;
}

function familyCard(ctx, account, modelId, byKey, shown, stamp) {
  const family = families[modelId];
  const limit = account?.bottlenecks?.find(item => item.family === family);
  const required = (limit?.applicablePoolKeys ?? []).map(key => byKey.get(key));
  const tight = (limit?.limitingPoolKeys ?? []).map(key => byKey.get(key));
  const live = !limit?.gap && percent(limit?.remainingPercent) && required.length && tight.length
    && required.every(row => row?.state === "live")
    && tight.every(row => required.includes(row) && row.value === limit.remainingPercent);
  const tied = live && tight.length > 1;
  if (live) for (const row of tight) shown.add(row);
  const withdrawn = required.some(row => row?.state === "withdrawn");
  return ctx.cards.renderHeroModelCard({
    provider: "anthropic", modelId, seriesClass: ctx.format.modelSeries(modelId),
    label: family === "opus" ? "Opus 5.6" : "Fable 5.2",
    primaryLabel: !live ? "瓶颈池 · 剩余" : tied ? "并列瓶颈池 · 剩余" : tight[0].name + " · 剩余",
    ringState: live ? "live" : withdrawn ? "withdrawn" : "gap",
    ringPercent: live ? limit.remainingPercent : null,
    primarySub: tied ? tight.map(row => `${row.name} · ${row.pool.resetAt ? "下次重置 " + stamp(row.pool.resetAt) : "读数 " + stamp(row.pool.observedAt)}`).join("\n") : "",
    secondaryLabel: live && !tied ? (tight[0].pool.resetAt ? "下次重置" : "读数") : "",
    secondaryValue: live && !tied ? stamp(tight[0].pool.resetAt ?? tight[0].pool.observedAt) : "",
    statusNote: live || !account ? "" : reason(limit?.gap || "pool_unavailable"),
  });
}

function accountColumn(ctx, slot, account, note, stamp, now) {
  const { schemeB, cards: { escHtml: esc } } = ctx;
  const selected = slot === schemeB.activeAccount;
  const name = ctx.accountLabels[slot];
  const rows = (account?.pools ?? []).filter(pool => (!Object.hasOwn(pool, "slot") || pool.slot === slot)
    && (!Object.hasOwn(pool, "scopeKey") || pool.scopeKey === account.scopeKey)).map(pool => ({
    pool, name: poolName(pool), ...reading(pool, schemeB.header, now),
  }));
  const byKey = new Map(rows.map(row => [row.pool.poolKey, row]));
  const shown = new Set();
  const cards = Object.keys(families).map(id => familyCard(ctx, account, id, byKey, shown, stamp)).join("");
  const extras = rows.filter(row => !shown.has(row)).map(row => nativePool(ctx, row, stamp)).join("");
  const conversion = reasons(rows.flatMap(row => row.pool.conversionReasons ?? []));
  const status = join([note, account && "原生比例 · 未换算 Token", conversion]);
  return `<section class="v4-account" aria-label="${esc(name)}">
    <button class="v4-account-pick" type="button" data-slot-account="${slot}"
      aria-pressed="${selected}" aria-controls="an-r1b an-r2a an-r2b">
      <b>${esc(name)}</b><span>48h · ${esc(amount(ctx, account?.exact48h))}</span>
      <small>${selected ? "已选" : "查看"}</small>
    </button>
    <div class="v4-native balance-spotlight">${cards}</div>
    <div class="v4-pools">${extras}</div>
    <p class="ts-hero-status">${esc(status)}</p>
  </section>`;
}

// Each component is a subtotal of disjoint model rows, never of TTL classes.
// Preserve an explicit null even when an older camel-case field is present.
function componentAmount(ctx, models, key, alias) {
  const values = models.map(({ components: parts }) =>
    alias && parts && !Object.hasOwn(parts, key) ? parts[alias] : parts?.[key]).filter(count);
  if (!values.length) return models.length ? "来源未报告" : "无模型分量记录";
  const subtotal = values.reduce((a, b) => a + b);
  if (!count(subtotal)) return reason("overflow");
  return amount(ctx, subtotal) + (values.length < models.length ? "（部分模型未报告）" : "");
}

function ledger(ctx, selected, stamp) {
  const { account, slot, note } = selected;
  const esc = ctx.cards.escHtml;
  const models = account?.models48h ?? [];
  const rows = models.map(model => `<tr><th scope="row">${esc(model.model ?? "未标模型")}</th>
    <td>${esc(amount(ctx, model.exact))}</td><td>${esc(amount(ctx, model.subagent))}</td></tr>`).join("")
    || '<tr><td colspan="3">本时段无模型分项</td></tr>';
  const parts = components.map(([key, label, alias]) =>
    `<tr data-component="${key}"><th scope="row">${label}</th><td>${esc(componentAmount(ctx, models, key, alias))}</td><td></td></tr>`
  ).join("");
  const when = stamp(ctx.schemeB.header?.asOf);
  const modelNotes = models.flatMap(model => model.reasons ?? []).filter(code => !account.reasons?.includes(code));
  const coverage = join([note, reasons(modelNotes)]);
  return heading("an-r1b", ctx.accountLabels[slot] + " · 近 48 小时已核用量", when && "截至 " + when, esc)
    + `<div class="v4-ledger" data-live>
      <strong class="v4-total">${esc(amount(ctx, account?.exact48h))}</strong> Token
      ${coverage ? `<p class="ts-hero-status">${esc(coverage)}</p>` : ""}
      <table class="v4-models"><thead><tr><th scope="col">模型 / 分量</th><th scope="col">已核</th>
        <th scope="col">其中子代理</th></tr></thead><tbody>${rows}</tbody>
        <tbody class="v4-components" aria-label="近 48 小时 Token 分量">${parts}</tbody></table>
      <p class="v4-foot">其他账户及未归属用量请在<a href="#claude-account-scope">下方选择全部本机记录</a>核对。</p>
    </div>`;
}

function anthropicSummary(ctx, stamp, now) {
  const { schemeB, cards: { escHtml: esc } } = ctx;
  const accounts = slots.map(slot => {
    const source = schemeB.accounts.find(row => row.slot === slot);
    const account = source?.scopeKey && ["ready", "partial"].includes(source.state) ? source : null;
    let note = reasons(source?.reasons);
    if (account?.state === "partial") note = join(["部分覆盖", note]);
    if (!account && !note) {
      const code = source?.state || ctx.store?.outcome?.("/api/v1/claude/scheme-b")?.reason;
      note = code ? reason(code) : "正在读取本机账户";
    }
    return { slot, account, note };
  });
  const selected = accounts.find(row => row.slot === schemeB.activeAccount);
  const columns = accounts.map(({ slot, account, note }) => accountColumn(ctx, slot, account, note, stamp, now)).join("");
  return [
    heading("an-r1a", "学校与个人额度", "用量与图表：" + ctx.accountLabels[selected.slot], esc)
      + `<div class="v4-accounts" data-live>${columns}</div>`,
    ledger(ctx, selected, stamp),
  ];
}

function googlePool(ctx, { pool, badge, state, value, issue }, single, stamp) {
  const point = pool.current;
  const name = pool.groupName ?? pool.poolName;
  const window = ctx.format.windowLabel(pool.windowSeconds);
  const live = state === "live";
  const reset = live && point.state !== "no_reset" ? stamp(point.resetAt) : "";
  const old = pool.historicalReading?.value?.current ?? pool.history?.at(-1);
  const at = stamp(live ? point.checkedAt : old?.checkedAt ?? point?.checkedAt);
  const observed = at && (!live && percent(old?.remainingPercent) && old.state !== "conflict"
    ? `${at} 观测，当时余 ${old.remainingPercent}%` : "观测 " + at);
  const status = issue || (reset ? "" : reason("no_reset"));
  if (single) {
    const meta = [badge, window, status || "独立观测", observed].filter(Boolean).join(" · ");
    return `<div class="v4-meter">${ctx.cards.renderBalanceOverview({
      state, remainingPercent: value, label: name, meta, resetsAtLabel: reset,
      extraHtml: poolPercent(value),
    })}</div>`;
  }
  return ctx.cards.renderHeroModelCard({
    provider: "google", label: name, badgeText: badge, accentVar: "var(--series-google)",
    primaryLabel: `独立观测 · ${window}`, ringState: state, ringPercent: value,
    primarySub: observed, secondaryLabel: reset ? "下次重置" : "", secondaryValue: reset, statusNote: status,
  });
}

function googleBalances(ctx, stamp, now) {
  const { agObs, cards, panel, format } = ctx;
  const neon = row => row.provider === "google" && row.model === "gemini-4-neon";
  const model = panel.models.find(neon);
  const measured = count(model?.exact);
  const instances = agObs.instances;
  const pools = instances.flatMap((instance, index) => instance.pools.map(pool => ({
    pool, badge: instances.length > 1 ? "实例 " + (index + 1) : "",
    ...reading(pool, agObs.header, now),
  })));
  // Keep the published instance numbers and every historical card. Show
  // usable readings first even when earlier labels were retired.
  pools.sort((a, b) => Number(b.state === "live") - Number(a.state === "live"));
  const scenario = cards.renderHeroModelCard({
    provider: "google", modelId: "gemini-4-neon", label: "Gemini 4 Neon", seriesClass: format.modelSeries("gemini-4-neon"),
    primaryLabel: "额度池对应未确认", ringState: "gap",
    secondaryLabel: measured ? "近 48 小时已用" : "", secondaryValue: measured ? format.number(model.exact) : "",
    statusNote: reasons(panel.balances.find(neon)?.reasons) || reason("no_proven_binding"),
  });
  let observed;
  if (pools.length) {
    const rows = pools.map(row => googlePool(ctx, row, pools.length === 1, stamp));
    observed = `<div class="v4-observed">${rows.join("")}</div>`;
  } else {
    // A packet with no pools has no store rows for the loader to normalize.
    const path = "/api/v1/t3/antigravity/observations";
    const header = agObs.header ?? ctx.store?.header?.(path);
    const error = ctx.store?.outcome?.(path)?.reason;
    const note = reasons(header?.reasons) || reasons(instances.flatMap(item => item.reasons ?? []))
      || (error ? reason(error) : header ? reason("no_cache") : "正在读取本机 Antigravity 额度");
    observed = `<p class="ts-hero-status">${cards.escHtml(note)}</p>`;
  }
  return heading("gg-r1a", "Gemini 4 Neon 与 Antigravity 额度", "本机观测", cards.escHtml)
    + `<div class="v4-meter">${scenario}</div>${observed}`;
}

function googleUsage(ctx, now) {
  const { agObs, cards, format } = ctx;
  const calendar = new Intl.DateTimeFormat("en-CA", { timeZone: ctx.tz, dateStyle: "short" });
  const today = calendar.format(now);
  const gaps = new Map();
  let available = false;
  const tiles = Object.entries(periods).map(([periodKey, label], index) => {
    const daily = index < 2;
    const row = agObs.usage.find(p => p.period === periodKey);
    const boundary = Date.parse(periodKey === "today" ? row?.from : row?.to);
    const outdated = daily && Number.isFinite(boundary)
      && (calendar.format(boundary) !== today || calendar.format(boundary - 1) === today);
    const p = outdated ? null : row;
    const known = count(p?.exact);
    if (known) available = true;
    const part = p?.parts?.find(item => item.provider === "google");
    if (!known || p.coverage !== "complete" || part && part.coverage !== "complete") {
      const why = outdated ? "等待本地日界更新" : reasons([...(p?.reasons ?? []), ...(part?.reasons ?? [])])
        || (known ? "部分覆盖" : "未取得已核记录");
      if (!gaps.has(why)) gaps.set(why, []);
      gaps.get(why).push(label);
    }
    return cards.renderUsagePeriodCard({
      periodKey, label, primaryValue: known ? format.number(p.exact) : "未核", interactive: false,
    });
  });
  const coverage = !gaps.size ? "完整覆盖" : available ? "部分覆盖" : "无已核用量";
  const notes = [...gaps].map(([why, labels]) => labels.length === tiles.length ? why : labels.join("、") + "：" + why);
  return heading("gg-r1b", "Google · 已核 Token 用量", coverage, cards.escHtml)
    + `<div class="v4-strip usage-summary-strip" data-live>
      <div class="v4-daily usage-summary-periods">${tiles.slice(0, 2).join("")}</div>
      <div class="v4-long usage-summary-periods">${tiles.slice(2).join("")}</div>
      <p class="v4-foot">仅计 T3 同时记录完整输入和输出的轮次。${cards.escHtml(join(notes))}</p>
    </div>`;
}

function bindAccountPicker(slotEl, ctx, signal) {
  const button = target => target?.closest?.("button[data-slot-account]");
  // Preview what a choice changes without switching the ledger on hover.
  function hint(target) {
    const slot = button(target)?.dataset.slotAccount;
    const current = ctx.schemeB.activeAccount;
    const label = slot && slot !== current ? "切换用量与图表至" + ctx.accountLabels[slot] : "用量与图表：" + ctx.accountLabels[current];
    slotEl.querySelector(".v4-status").textContent = label;
  }
  slotEl.addEventListener("pointerover", event => hint(event.target), { signal });
  slotEl.addEventListener("pointerout", event => hint(event.relatedTarget), { signal });
  slotEl.addEventListener("focusin", event => hint(event.target), { signal });
  slotEl.addEventListener("focusout", event => hint(event.relatedTarget), { signal });
  slotEl.addEventListener("click", event => {
    const slot = button(event.target)?.dataset.slotAccount;
    if (slots.includes(slot) && slot !== ctx.schemeB.activeAccount) ctx.schemeB.setActiveAccount(slot);
  }, { signal });
}

function providerView(rootEl, ctx, prefix) {
  const [left, right, quota, flow] = ["r1a", "r1b", "r2a", "r2b"].map(id => rootEl.querySelector(`#${prefix}-${id}`));
  const anthropic = prefix === "an";
  const listeners = new AbortController();
  if (anthropic) bindAccountPicker(left, ctx, listeners.signal);
  const charts = [];
  let previous = [], chartKey;
  function release() {
    rootEl.removeAttribute("data-v4-ready");
    for (const chart of charts) chart.dispose();
    charts.length = 0;
  }
  function activate() {
    try {
      for (const chart of charts) chart.activate();
    } catch (error) {
      release();
      throw error;
    }
  }
  function deactivate() {
    for (const chart of charts) chart.deactivate();
  }
  function render(reason) {
    if (listeners.signal.aborted) return;
    try {
      const stamp = clock(ctx.tz), now = Date.now();
      const next = anthropic ? anthropicSummary(ctx, stamp, now) : [googleBalances(ctx, stamp, now), googleUsage(ctx, now)];
      if (previous[0] !== next[0]) {
        const focus = anthropic && rootEl.ownerDocument.activeElement?.dataset.slotAccount;
        left.innerHTML = next[0];
        if (slots.includes(focus)) left.querySelector(`[data-slot-account="${focus}"]`)?.focus({ preventScroll: true });
      }
      if (previous[1] !== next[1]) right.innerHTML = next[1];
      previous = next;

      // A published packet is immutable. Reuse the two chart shells; their
      // activate() reads the original prototype-backed context after a switch.
      const headers = anthropic ? [ctx.schemeB.header]
        : [ctx.agObs.header, ctx.agObs.overviewHeader, ctx.panel.historyHeader ?? ctx.panel.header];
      const key = JSON.stringify([ctx.tz, anthropic && ctx.schemeB.activeAccount,
        ...headers.map(h => [h?.bootId, h?.scopeEpoch, h?.snapshotSeq, h?.asOf])]);
      if (!charts.length) {
        charts.push(renderQuotaHistoryChart(quota, ctx));
        charts.push(renderTokenFlowChart(flow, ctx));
      } else {
        if (chartKey !== key || quota.closest("[hidden]") !== null) deactivate();
        if (quota.closest("[hidden]") === null) activate();
      }
      chartKey = key;
      for (const slot of [left, right, quota, flow]) slot.removeAttribute("aria-busy");
      rootEl.setAttribute("data-v4-ready", "");
    } catch (error) {
      release();
      throw error;
    }
  }
  function dispose() {
    if (listeners.signal.aborted) return;
    listeners.abort();
    release();
  }
  return { render, activate, deactivate, dispose };
}

export function createAnthropicVariantView(rootEl, ctx) {
  return providerView(rootEl, ctx, "an");
}

export function createGoogleVariantView(rootEl, ctx) {
  return providerView(rootEl, ctx, "gg");
}
