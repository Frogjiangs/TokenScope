import { paintSlot } from "../../paint-slot.js";
import { usageLifetime } from "../../quote-hold.js";

const brands = Object.freeze({ openai: "OpenAI", anthropic: "Anthropic", google: "Google", deepseek: "DeepSeek" });
const models = Object.freeze({
  astra: { provider: "openai", modelId: "gpt-6.3-astra", label: "GPT-6.3 Astra" },
  sol: { provider: "openai", modelId: "gpt-6.2-sol", label: "GPT-6.2 Sol" },
  opus: { provider: "anthropic", modelId: "claude-opus-5-6", label: "Opus 5.6", family: "opus" },
  fable: { provider: "anthropic", modelId: "claude-fable-5-2", label: "Fable 5.2", family: "fable" },
  neon: { provider: "google", modelId: "gemini-4-neon", label: "Gemini 4 Neon" },
});
const periods = new Map([
  ["today", "今日"], ["yesterday", "昨日"], ["7d", "近 7 天"],
  ["30d", "近 30 天"], ["90d", "近 90 天"], ["all", "全部历史"],
]);
const reasons = new Map(Object.entries({
  balance_unavailable: "尚无当前额度读数", no_cache: "本机尚无 Antigravity 读数",
  missing: "账户未绑定", missing_account: "账户未绑定", ambiguous: "账户绑定不明确",
  ambiguous_account: "账户绑定不明确", pool_unavailable: "必要额度池缺失或失效",
  no_reset: "重置时间未报告", missing_reset: "重置时间未报告", inactive: "额度池未启用",
  no_valid_until: "未报告有效期", conflict: "同刻读数冲突", missing_percent: "剩余比例未报告",
  stale: "读数已过期", expired: "已过有效期", disconnected: "断联", overflow: "数值超出安全整数范围",
  no_coverage: "本期无已核来源", unavailable: "来源不可用", collector_lag: "采集尚未追平",
  coverage_unknown: "覆盖范围待核", pending_usage: "来源重叠待核", request_failed: "本机读取失败",
}));
const integer = n => Number.isSafeInteger(n) && n >= 0;
const percent = n => Number.isFinite(n) && n >= 0 && n <= 100;
const time = value => typeof value === "number" ? value : Date.parse(value);
const reason = (row, otherwise) => (row?.reasons ?? []).map(code => reasons.get(code)).find(Boolean)
  ?? reasons.get(row?.state) ?? otherwise;
const poolId = row => JSON.stringify([row.scopeKey, row.poolKey]);

function localTime(timeZone) {
  const format = options => new Intl.DateTimeFormat("zh-CN", { timeZone, ...options }).format;
  const date = format({ year: "numeric", month: "2-digit", day: "2-digit" });
  const clock = format({ hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
  const now = Date.now(), today = date(now);
  function stamp(value, short = false) {
    const t = time(value);
    if (!Number.isFinite(t)) return "";
    const day = date(t);
    if (short && day === today) return clock(t);
    return (day.slice(0, 4) === today.slice(0, 4) ? day.slice(5) : day) + " " + clock(t);
  }
  return {
    now, stamp,
    observation(row) {
      const at = stamp(row?.observedAt, true);
      return at ? at + " 读数" : "观测时间未报告";
    },
    reset: row => stamp(row?.resetAt) || "重置时间未报告",
  };
}

// The store withdraws expired observations. Recheck both clocks at paint time;
// historical values belong only in the dated note, never in the live ring.
function reading(row, dates, fallback) {
  if (!row) return { state: "gap", note: fallback };
  const expired = time(row.resetAt) <= dates.now;
  const withdrawn = row.withdrawalReason || (expired ? "reset" : time(row.validUntil) <= dates.now ? "expired"
    : ["withdrawn", "disconnected", "expired", "stale"].includes(row.state) && row.state);
  if (withdrawn) {
    const history = row.historicalReading, prior = history?.value;
    const at = dates.stamp(prior?.observedAt ?? history?.asOf);
    const last = at && percent(prior?.remainingPercent) ? ` · ${at} 最近读数 ${prior.remainingPercent}%` : "";
    const why = expired && withdrawn !== "disconnected" ? "已过重置时间" : reasons.get(withdrawn) ?? "读数失效";
    return { state: "withdrawn", note: why + last };
  }
  if (row.basis === "gap" || !["active", "ready", "live", "observed", "no_reset"].includes(row.state)) {
    return { state: "gap", note: reason(row, fallback) };
  }
  if (!Number.isFinite(time(row.validUntil))) return { state: "withdrawn", note: "未报告有效期" };
  if (!percent(row.remainingPercent) && row.provider !== "openai") return { state: "gap", note: reason(row, fallback) };
  return { state: "live", remainingPercent: percent(row.remainingPercent) ? row.remainingPercent : null };
}

function modelUnit(ctx, model, meter, card, { slot, precise, pools = [], unmapped = false } = {}) {
  const { escHtml, renderHeroModelCard } = ctx.cards;
  const id = [model.provider, slot ?? "primary", model.family ?? model.modelId].join("-");
  const name = [brands[model.provider], meter?.label, model.label, card.primaryLabel,
    precise ?? card.primaryValue, card.secondaryLabel, card.secondaryValue, card.statusNote,
    meter?.meta, meter?.resetHeading, meter?.resetsAtLabel, "查看依据"].filter(Boolean).join("，");
  const html = `<a class="v2-unit${unmapped ? " v2-unmapped" : ""}" href="#ov-compare-${id}" aria-label="${escHtml(name)}">
    ${renderHeroModelCard({ ...model, seriesClass: ctx.format.modelSeries(model.modelId), ...card })}
  </a>`;
  return { html, meter, pools };
}

const sameWindow = (a, b) => a?.scopeKey && a.scopeKey === b?.scopeKey && a.poolKey && a.poolKey === b.poolKey
  && time(a.resetAt) === time(b.resetAt);

// Share the dial, never the model estimates. Equal percentages alone cannot
// identify a pool, and a tied limit must match every original reset window.
function modelGroup(ctx, first, second) {
  const { meter, pools } = first;
  if (second) {
    const identical = meter.state === "live" && second.meter.state === "live"
      && percent(meter.remainingPercent) && meter.remainingPercent === second.meter.remainingPercent
      && pools.length && pools.length === second.pools.length
      && pools.every(pool => second.pools.some(other => sameWindow(pool, other)));
    if (!identical) return modelGroup(ctx, first) + modelGroup(ctx, second);
  }
  const meta = [...new Set([meter.meta, second?.meter.meta].filter(Boolean))].join(" / ");
  return `<div class="v2-model-group${second ? " v2-pair" : ""}">
    ${ctx.cards.renderBalanceOverview({ ...meter, meta })}${first.html}${second?.html ?? ""}
  </div>`;
}

function meterFor(row, dates, status, label) {
  const reset = dates.stamp(row?.resetAt);
  return {
    label, state: status.state, remainingPercent: status.remainingPercent, meta: dates.observation(row),
    resetHeading: !reset ? "" : time(row.resetAt) <= dates.now ? "已过重置" : "下次重置",
    resetsAtLabel: reset || "重置时间未报告",
  };
}

function openAiUnit(ctx, model, row, dates) {
  const status = reading(row, dates, "未收到该模型的估算");
  const live = status.state === "live";
  const remaining = live && integer(row.remainingTokens) ? row.remainingTokens : null;
  const full = live && integer(row.fullTokens) ? row.fullTokens : null;
  const official = percent(status.remainingPercent) ? `官方剩余 ${status.remainingPercent}%`
    : status.state === "withdrawn" ? "当前余量已撤" : "官方比例未报";
  const estimate = n => "约 " + ctx.format.formatTokens(n);
  const note = live && row.basis === "preview" ? "上次估算 · 更新中" : status.note;
  return modelUnit(ctx, model, meterFor(row, dates, status, official), {
    primaryLabel: "预计剩余 Token",
    primaryValue: remaining != null ? estimate(remaining) : live ? "未换算" : "暂无估算",
    secondaryLabel: live ? "整轮" : "",
    secondaryValue: full != null ? estimate(full) : live ? "未报告" : "",
    statusNote: note || (remaining == null || full == null ? reason(row, "模型估算不完整") : ""),
  }, { pools: row ? [row] : [], precise: remaining != null ? "约 " + ctx.format.number(remaining) : null });
}

const poolNames = new Map([
  ["five_hour", "5 小时会话池"], ["weekly_all", "7 天全模型池"], ["weekly_opus", "7 天 Opus 池"],
  ["weekly_sonnet", "7 天 Sonnet 池"], ["weekly_fable", "7 天 Fable 池"],
  ["weekly_oauth_apps", "7 天 OAuth 应用池"], ["weekly_cowork", "7 天 Cowork 池"],
]);

// The overview, provider meters and chart legends use the same native names.
export function poolName(pool) {
  if (pool?.scope !== "weekly_scoped") return poolNames.get(pool?.scope) ?? "7 天额度池";
  const family = pool.model?.toLowerCase().match(/\b(opus|sonnet|fable|haiku)\b/)?.[1];
  if (family === "haiku") return "7 天 Haiku 池";
  return poolNames.get("weekly_" + family) ?? "7 天专属池";
}

const sameEpoch = (a, b) => !a || !b || (a.bootId === b.bootId && a.scopeEpoch === b.scopeEpoch);

function anthropicUnit(ctx, model, slot, dates) {
  const label = ctx.accountLabels[slot];
  const rows = ctx.panel.balances.filter(row => row.provider === "anthropic" && row.slot === slot);
  const gap = rows.find(row => row.model === model.modelId && row.basis === "gap");
  // W4 can repeat the same pool for two families. Filter by family first,
  // then deduplicate within this account, preserving every tied limit.
  const limits = new Map();
  for (const row of rows) {
    if (row.scopeKey && row.poolKey && row.limitingFamilies?.includes(model.family)) limits.set(poolId(row), row);
  }
  const pools = [...limits.values()];
  const first = pools[0];
  if (first && pools.some(row => row.scopeKey !== first.scopeKey)) {
    return modelUnit(ctx, model, { label, state: "gap", meta: "账户绑定不唯一" }, {
      primaryLabel: "原生剩余额度", primaryValue: "未取得", statusNote: "无法确定本户限制池",
    }, { slot });
  }
  const account = sameEpoch(ctx.panel.header, ctx.schemeB?.header)
    && ctx.schemeB?.accounts.find(a => a.slot === slot && a.scopeKey && a.scopeKey === first?.scopeKey);
  const name = row => poolName(account?.pools?.find(p => p.poolKey === row.poolKey
    && (!p.scopeKey || p.scopeKey === row.scopeKey)));
  const readings = pools.map(row => reading(row, dates, "限制池未报告比例"));
  let status = readings.find(r => r.state !== "live") ?? readings[0]
    ?? reading(gap, dates, "该账户未报告有效限制池");
  if (status.state === "live" && readings.some(r => r.remainingPercent !== status.remainingPercent)) {
    status = { state: "gap", note: "并列限制池读数不一致" };
  }
  // An applicable pool may expire before the last reported bottleneck.
  // Only W4 supplies the value; W2 identifies which same-scope pools matter.
  const applicable = account?.bottlenecks?.find(b => b.family === model.family)?.applicablePoolKeys;
  if (status.state === "live" && applicable?.length) {
    for (const row of rows) {
      if (row.scopeKey !== first.scopeKey || !applicable.includes(row.poolKey) || limits.has(poolId(row))) continue;
      const required = reading(row, dates, "必要池失效");
      if (required.state !== "live") {
        status = { state: required.state, note: name(row) + " · " + required.note };
        break;
      }
    }
  }
  const tied = pools.length > 1;
  const meter = meterFor(first ?? gap, dates, status, label);
  if (tied) {
    meter.resetHeading = "并列限制";
    meter.resetsAtLabel = "分池重置";
    meter.meta = [...new Set(pools.map(dates.observation))].join(" / ");
  }
  return modelUnit(ctx, model, meter, {
    primaryLabel: "原生剩余额度",
    primaryValue: status.state === "live" ? `${status.remainingPercent}%`
      : status.state === "withdrawn" ? "余量已撤" : "未取得",
    secondaryLabel: first ? "限制池" : "",
    secondaryValue: pools.map(row => tied ? `${name(row)} · ${dates.reset(row)}` : name(row)).join("；"),
    statusNote: status.note,
  }, { slot, pools });
}

function googleUnits(ctx, dates) {
  const rows = ctx.panel.balances.filter(row => row.provider === "google");
  const native = new Map(rows.filter(row => row.poolKey).map(row => [poolId(row), row]));
  const bound = rows.filter(row => row.model === models.neon.modelId && row.scopeKey && row.poolKey
    && row.basis === "native" && !row.reasons?.some(code => ["mapping_unavailable", "no_proven_binding"].includes(code)));
  const model = bound.length === 1 ? bound[0] : null;
  const status = reading(model, dates, "Gemini 额度池");
  const instances = [...new Set([...native.values()].map(row => row.scopeKey))];
  const metaFor = row => sameEpoch(ctx.panel.header, ctx.agObs?.header) && ctx.panel.googleMeta?.get(poolId(row));
  function name(row) {
    const meta = metaFor(row);
    const instance = instances.length > 1 ? "实例 " + (instances.indexOf(row.scopeKey) + 1) : "";
    return [instance, meta?.groupName ?? meta?.poolName ?? "Gemini 额度池"].filter(Boolean).join(" · ");
  }
  // A native window can lead the Google column without becoming a Neon
  // balance. Only an explicit, unique binding supplies the model card.
  const primary = model ?? [...native.values()].find(row => metaFor(row)?.windowSeconds === 18000)
    ?? native.values().next().value;
  const unit = modelUnit(ctx, models.neon, model ? meterFor(model, dates, status, "模型额度") : null, {
    primaryLabel: "原生剩余额度",
    primaryValue: !model ? "映射未证" : status.state === "live" ? `${status.remainingPercent}%`
      : status.state === "withdrawn" ? "余量已撤" : "未取得",
    secondaryLabel: model ? "额度池" : "",
    secondaryValue: model ? name(model) : "",
    statusNote: model ? status.note : primary ? "原生池比例不代表模型余量" : "本机尚无 Antigravity 读数",
  }, { unmapped: !model });
  if (!primary) return `<div class="v2-model-group v2-no-pool">${unit.html}</div>`;
  native.delete(poolId(primary));
  const { escHtml, renderBalanceOverview } = ctx.cards;
  function poolLink(row, lead) {
    const value = reading(row, dates, "未取得当前读数");
    const label = value.state === "live" ? `${value.remainingPercent}%`
      : value.state === "withdrawn" ? "余量已撤" : "未取得";
    const meter = meterFor(row, dates, value, label);
    const seconds = metaFor(row)?.windowSeconds;
    const pool = "Antigravity 原生池 · " + name(row).replace(/共享池$/, "共享");
    const detail = [seconds != null && ctx.format.windowLabel(seconds), meter.meta, value.note].filter(Boolean).join(" · ");
    const caption = [pool, label, detail, meter.resetHeading, meter.resetsAtLabel].filter(Boolean).join("，");
    meter.meta = pool + " · " + detail;
    return `<a href="#ov-compare-google" data-pool="${escHtml(poolId(row))}" aria-label="${escHtml(caption)}">
      ${lead ? renderBalanceOverview(meter) : `<span>${escHtml(name(row))}</span><b>${escHtml(label)}</b>
        <small>${escHtml([detail, meter.resetHeading, meter.resetsAtLabel].filter(Boolean).join(" · "))}</small>`}
    </a>`;
  }
  return `<div class="v2-model-group"><div class="v2-pool-links">${poolLink(primary, true)}
    ${[...native.values()].map(row => poolLink(row, false)).join("")}</div>${unit.html}</div>`;
}

export function renderHeroModels(slotEl, ctx) {
  const dates = localTime(ctx.tz);
  const { escHtml } = ctx.cards;
  const openai = [models.astra, models.sol].map(model => ctx.panel.balances.find(row =>
    row.provider === "openai" && row.model === model.modelId));
  const [a, b] = openai;
  const shared = sameWindow(a, b);
  const zone = (brand, note, body) => `<section class="v2-zone" data-brand="${brand}">
    <div class="v2-brand-head"><h3>${brands[brand]}</h3>${note ? `<span>${note}</span>` : ""}</div>
    <div class="balance-spotlight">${body}</div></section>`;
  const { header } = ctx.panel;
  const failed = header?.refreshState === "failed" || slotEl.parentElement?.dataset.ovState === "failed";
  const status = [dates.stamp(header?.asOf, true), failed ? "刷新失败"
    : !header || header.refreshPending || header.refreshState === "refreshing" ? "更新中" : "快照"].filter(Boolean).join(" · ");
  const focused = slotEl.ownerDocument.activeElement;
  const link = slotEl.contains(focused) ? focused.getAttribute("href") : null;
  const pool = link && focused.dataset.pool;
  slotEl.innerHTML = `<div class="card-head"><h2 id="ov-r1a-h">主力模型</h2>
      <div class="v2-context">${escHtml(status)}<a href="#ov-compare">逐池依据 ↓</a></div></div>
    <div class="v2-showcase">
      ${zone("openai", shared ? "共用额度 · 二选一，不可相加" : "按模型分别折算",
        modelGroup(ctx, openAiUnit(ctx, models.astra, a, dates), openAiUnit(ctx, models.sol, b, dates)))}
      ${zone("anthropic", "原生比例 · 未换算 Token", modelGroup(ctx, anthropicUnit(ctx, models.opus, "school", dates))
        + modelGroup(ctx, anthropicUnit(ctx, models.opus, "personal", dates), anthropicUnit(ctx, models.fable, "personal", dates)))}
      ${zone("google", "", googleUnits(ctx, dates))}
    </div>`;
  if (link) {
    const match = pool ? [...slotEl.querySelectorAll("a[data-pool]")].find(a => a.dataset.pool === pool) : null;
    (match ?? slotEl.querySelector(`a[href="${link}"]`))?.focus({ preventScroll: true });
  }
  return { dispose() {} };
}

function shareTextFor(partExact, totalExact) {
  if (!integer(partExact) || !integer(totalExact)) return "—";
  if (totalExact === 0) return partExact === 0 ? "0%" : "—";
  const pct = (partExact / totalExact) * 100;
  if (pct === 0) return "0%";
  if (pct < 0.1) return "<0.1%";
  return pct >= 99.95 ? "100%" : pct.toFixed(1) + "%";
}

// One compact card per period: the label and verified total share a line,
// then the share bar, then all four providers side by side. Each provider
// keeps its visible compact value and share; its name (shown once in the
// legend) and its exact count stay readable to assistive technology.
function usageCard(ctx, key, label, period, loading) {
  const { escHtml } = ctx.cards;
  const { formatTokens, number } = ctx.format;
  const exact = n => integer(n) ? number(n) : loading ? "读取中…" : "未核";
  const compact = n => integer(n) ? formatTokens(n) : loading ? "读取中…" : "未核";
  // The exact integer is never a second visible number, as in shared-cards-ui.
  const detail = n => exact(n) !== compact(n) ? `<small class="sr-only">精确 ${escHtml(exact(n))}</small>` : "";
  // Only a positive OpenAI estimate earns a note; a zero, missing or loading
  // one adds nothing. The header already says estimates are not in the total.
  const estimate = period?.openaiEstimatedDelta;
  const delta = integer(estimate) && estimate > 0 ? `+估 ${formatTokens(estimate)} (OpenAI)` : "";
  const missing = !integer(period?.exact);
  const complete = !missing && period.coverage === "complete";
  // The head states partial coverage once; a period without a verified
  // total still says why on its own card.
  const note = missing && !loading ? reason(period, period ? "本期未收到已核用量"
    : key === "today" || key === "yesterday" ? "新的一天，等新读数" : "尚未收到本期快照") : "";
  const parts = Object.entries(brands).map(([provider, name]) => {
    const value = period?.parts?.find(item => item.provider === provider)?.exact;
    const pct = integer(value) && integer(period?.exact) && period.exact > 0 ? (value / period.exact) * 100 : null;
    return { provider, name, value, pct };
  });
  const total = compact(period?.exact);
  const bar = parts.filter(part => part.pct > 0)
    .map(part => `<i data-provider="${part.provider}" style="flex-grow:${part.pct}"></i>`).join("");
  const strip = parts.map(({ provider, name, value }) => `<li class="v2-usage-part" data-provider="${provider}">
      <i class="model-dot" aria-hidden="true"></i><span class="sr-only">${name}</span><b>${escHtml(compact(value))}</b>
      <span class="v2-usage-pct">${escHtml(shareTextFor(value, period?.exact))}</span>${detail(value)}</li>`).join("");
  return {
    missing, complete,
    card: `<article class="ts-usage-card" data-period="${escHtml(key)}">
      <div class="v2-usage-top"><span class="ts-usage-label">${escHtml(label)}</span>
        <strong class="ts-usage-value">${escHtml(total)}</strong>${detail(period?.exact)}
        ${delta ? `<small class="ts-usage-delta">${escHtml(delta)}</small>` : ""}</div>
      ${note ? `<small class="ts-usage-coverage">${escHtml(note)}</small>` : ""}
      <div class="v2-share-bar" aria-hidden="true">${bar}</div>
      <ul class="v2-usage-parts" role="list" aria-label="${escHtml(label)}各供应商精确用量">${strip}</ul>
    </article>`,
  };
}

export function renderUsageSummary(slotEl, ctx) {
  const doc = slotEl.ownerDocument;
  const { header, usage } = ctx.panel;
  const loading = !header || usage.length === 0 || (header.refreshPending && usage.every(p => !integer(p?.exact)));
  const focused = slotEl.contains(doc.activeElement) ? doc.activeElement : null;
  const cards = [...periods].map(([key, label]) => usageCard(ctx, key, label, usage.find(p => p.period === key), loading));
  // Counts that a hidden or reopened page still has are those of their own time.
  const failed = header?.refreshState === "failed" || slotEl.parentElement?.dataset.ovState === "failed";
  const { stamp } = localTime(ctx.tz), counted = usage.filter(p => periods.has(p.period));
  const known = counted.filter(p => integer(p.exact)), fresh = Date.now() - Date.parse(header?.asOf) < usageLifetime;
  // An old packet dates only the totals that it had itself.
  const all = fresh || known.length && known.every(p => p.readAt) ? counted.find(p => p.readAt)?.readAt : header?.asOf;
  // Each supplier by its earliest reading in these cards, if that is not of the time above.
  const older = new Map();
  for (const { provider, exact, readAt } of counted.flatMap(p => p.parts ?? [])) {
    if (integer(exact) && readAt && !(time(readAt) >= time(older.get(provider)))) older.set(provider, readAt);
  }
  const apart = [...older].filter(([, at]) => !all || time(at) < time(all) && stamp(at) !== stamp(all))
    .map(([provider, at]) => brands[provider] + " " + stamp(at, true)).join("、");
  const age = all ? `${stamp(all, true)} 的用量${apart && `（含 ${apart}）`}` : apart && apart + " 的用量";
  const coverage = loading ? "正在同步…" : age && `${age} · ${failed ? "更新失败" : "更新中"}`;
  // The four series are named once, beside the title, instead of in every card.
  const legend = Object.entries(brands).map(([provider, name]) =>
    `<span data-provider="${provider}"><i class="model-dot" aria-hidden="true"></i>${name}</span>`).join("");
  paintSlot(slotEl, `<div class="card-head usage-summary-head"><h2 id="ov-r1b-h">Token 用量总览</h2>
      <div class="v2-usage-legend">${legend}</div>
      ${coverage ? `<div class="v2-context"><span>${coverage}</span></div>` : ""}</div>
    <div class="usage-summary-periods ts-usage-grid">${cards.map(item => item.card).join("")}</div>`);
  return { dispose() {} };
}
