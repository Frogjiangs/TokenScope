import { glanceReason } from "../../t3-dashboard.js";
import { poolName } from "./overview-panels.js";

const day = 86400000;
const quotaVendors = { openai: "OpenAI", anthropic: "Anthropic", google: "Google" };
const vendors = { ...quotaVendors, deepseek: "DeepSeek" };
const pageByPrefix = { ov: "overview", an: "anthropic", gg: "google" };
const quotaRanges = [1, 7, 14, 30].map(days => ({ key: days + "d", label: days + "d", days, span: days * day }));
const flowRanges = [["1h", 1, 60], ["6h", 6, 300], ["24h", 24, 900], ["7d", 168, 3600]]
  .map(([key, hours, bucketSeconds]) => ({ key, label: key, range: key, span: hours * 3600000, bucketSeconds }));
const filterOptions = list => [{ key: "all", label: "全部" }, ...Object.entries(list).map(([key, label]) => ({ key, label }))];
const filters = filterOptions(vendors);
const quotaFilters = filterOptions(quotaVendors);
const labels = new Map(Object.entries({
  schema: "响应格式或时间窗不符", stale: "响应已过时", refresh_failed: "服务端刷新失败",
  same_seq_mismatch: "同序号读数不一致", request_failed: "请求失败", timeout: "请求超时",
  disconnected: "来源连接已断开", inflight_limit: "并行请求已满", account_unbound: "选中账户未绑定",
  superseded: "请求已被更新的请求取代", stale_boot: "服务已重启，旧读数失效", epoch: "账户范围已变更",
  reorder: "响应顺序已过时", revision_regress: "数据版本早于当前读数", signal: "请求已取消",
  unknown_route: "本机服务未提供此接口", entry_size: "读数过大，无法缓存",
  no_history: "暂无历史观测", missing_account: "账户未绑定", ambiguous_account: "账户绑定有歧义",
  history_truncated: "历史记录已截断", no_cache: "未取得原生池缓存",
  coverage_unknown: "覆盖尚未核实", no_coverage: "无已核覆盖", collector_lag: "采集尚未追平",
  expired: "观测已过期", balance_unavailable: "当前额度不可用", mapping_unavailable: "模型与额度池映射未证实",
  pending_usage: "来源重叠用量待核实", native_coverage_unknown: "原生来源覆盖待核实",
  t3_overlap_excluded: "T3 重叠用量已排除", estimate_unavailable: "OpenAI 估算未取得",
  model_unknown: "未报告模型名称", undated_turn: "缺少时间戳的记录未计入分桶",
  t3_hourly_buckets: "T3 仅提供小时桶", refresh_pending: "正在刷新快照",
}));

export function reasonLabel(code) {
  if (labels.has(code)) return labels.get(code);
  if (code?.startsWith("endpoint_missing:")) return "本机服务未提供此接口";
  const label = glanceReason(code);
  return code && label.includes(code) ? "服务返回了未识别的原因，请检查接口版本" : label;
}

const revisions = ["codex", "claude", "t3", "ag", "backfill"];
const pendingRanges = new WeakMap();
const localRanges = new WeakMap();
const continuity = new WeakMap();

const ms = at => typeof at === "number" ? at : Date.parse(at);
const percent = value => Number.isFinite(value) && value >= 0 && value <= 100;
const count = value => Number.isSafeInteger(value) && value >= 0;
const sameEpoch = (a, b) => a?.bootId === b?.bootId && a?.scopeEpoch === b?.scopeEpoch;
const samePacket = (a, b) => sameEpoch(a, b) && a.snapshotSeq === b.snapshotSeq
  && revisions.every(key => a.inputRevisions?.[key] === b.inputRevisions?.[key]);
const accountName = (ctx, slot) => ctx.accountLabels?.[slot] ?? ({ school: "学校", personal: "个人" })[slot];
const selectedAccount = ctx => ctx.schemeB?.accounts.find(a => a.slot === ctx.schemeB.activeAccount);
const reasonsText = codes => [...new Set(codes)].map(reasonLabel).join("、");
const color = provider => provider === "deepseek" ? "var(--series-deepseek, #5186f8)" : "var(--series-" + provider + ")";
const seriesKey = (...parts) => JSON.stringify(parts);
const resetShiftMs = 10 * 60000; // Same threshold as QuotaResets.Mark.

// Google reports all pools of one instance at the same instant. A missing
// percentage still places a pool at that check.
function googleCheckOrder(rows) {
  const instances = new Map();
  for (const { provider, scopeKey, poolKey, points } of rows) {
    if (provider !== "google" || !scopeKey || !poolKey) continue;
    if (!instances.has(scopeKey)) instances.set(scopeKey, new Map());
    const checks = instances.get(scopeKey);
    for (const point of points) {
      const at = ms(point.at);
      if (Number.isFinite(at)) checks.set(at, 0);
    }
  }
  for (const checks of instances.values()) {
    let order = 0;
    for (const at of [...checks.keys()].sort((a, b) => a - b)) checks.set(at, ++order);
  }
  return instances;
}

function quotaPoints({ points, provider }, windowSeconds, localObservations, checks) {
  const span = windowSeconds * 1000;
  let priorAt, priorResetAt, full;
  let lastCheck = 0, absent = false;
  const readings = points.toSorted((a, b) => ms(a.at) - ms(b.at)).flatMap(point => {
    const { at, remaining, cut, reset: reported } = point;
    const observedAt = ms(at);
    if (!Number.isFinite(observedAt)) return [];
    if (checks) {
      const check = checks.get(observedAt);
      if (lastCheck && check > lastCheck + 1) absent = true;
      lastCheck = check;
    }
    const resetAt = point.resetAt == null ? null : ms(point.resetAt);
    const comparable = Number.isFinite(priorResetAt) && Number.isFinite(resetAt);
    const moved = comparable && Math.abs(priorResetAt - resetAt) >= resetShiftMs;
    const crossed = priorAt < priorResetAt && priorResetAt <= observedAt
      && (!comparable || moved || resetAt <= observedAt);
    // Unused Google and OpenAI pools can keep reporting one full window from each check.
    const rolling = moved && provider !== "anthropic" && full && remaining === 100
      && observedAt < priorResetAt && observedAt - priorAt < span
      && Math.abs(priorResetAt - priorAt - span) <= 120000 && Math.abs(resetAt - observedAt - span) <= 120000;
    // Old Claude tagged every deadline change, even seconds of drift. Google's tag only signaled a cut.
    const tagged = reported == null && cut === "reset";
    const claudeTag = tagged && provider === "anthropic";
    const reset = reported === true || tagged && provider === "openai"
      || claudeTag && (!Number.isFinite(priorResetAt) || crossed || moved && resetAt > priorResetAt);
    const measured = percent(remaining);
    const edgeOnly = !comparable && (cut === "reset_changed" || cut === "reset" && !claudeTag);
    // OpenAI marks a change of account on the first point of the new run.
    const boundary = reset || edgeOnly || provider === "openai" && cut === "gap"
      || measured && (absent || crossed || moved && !rolling);
    const reading = { at };
    // A local reset can split the trace, but only an account reset owns a chart marker.
    if (reset && !localObservations) reading.isReset = true;
    else if (boundary) reading.breakBefore = true;
    if (boundary) priorResetAt = undefined;
    if (Number.isFinite(resetAt)) reading.resetAt = resetAt;
    if (!measured) {
      // Unlike a missed sample, these states forbid bridging even equal balances.
      if (point.state === "conflict") reading.conflict = true;
      if (point.state === "inactive") reading.isInactive = true;
      return [{ ...reading, isGap: true }];
    }
    if (absent) {
      reading.absentBefore = true;
      absent = false;
    }
    // Only a real balance with a deadline replaces the pair. Untimed usage can still disprove idleness.
    if (Number.isFinite(resetAt)) {
      priorAt = observedAt;
      priorResetAt = resetAt;
      full = remaining === 100;
    } else if (remaining !== 100) full = false;
    reading.remainingPercent = remaining;
    // Only ordinary gaps may be bridged by the shared renderer, including on hover.
    return cut === "gap" && !boundary ? [{ at, isGap: true }, reading] : [reading];
  });
  return { points: readings, historyOnly: lastCheck > 0 && lastCheck < checks.size };
}

function quotaSeries(ctx, row, googleChecks) {
  const { provider, scopeKey, poolKey, source, pool: historyPool } = row;
  const account = provider === "anthropic" && ctx.schemeB?.accounts.find(a => a.scopeKey && a.scopeKey === scopeKey
    && (!historyPool?.slot || historyPool.slot === a.slot));
  const matches = p => p.poolKey === poolKey && (source == null || source === p.source);
  const native = account && (account.pools?.find(matches) ?? account.history?.find(matches));
  const meta = provider === "google" ? historyPool ?? row.native ?? ctx.panel.googleMeta?.get(seriesKey(scopeKey, poolKey)) : null;
  let scope = provider === "google" ? null : historyPool?.scope ?? row.scope ?? native?.scope
    ?? (poolKey === "primary" ? "five_hour" : poolKey === "secondary" ? "weekly_all" : poolKey);
  if (provider === "openai" && historyPool?.windowSeconds != null) {
    scope = historyPool.windowSeconds === 604800 ? "weekly_all" : historyPool.windowSeconds === 18000 ? "five_hour" : null;
  }
  const dedicated = provider === "anthropic" && scope !== "weekly_all" && scope?.startsWith("weekly_");
  const dash = dedicated ? "1 4" : scope === "weekly_all" || meta?.windowSeconds === 604800 ? "6 4" : null;
  const pool = provider === "google" ? meta?.groupName ?? meta?.poolName ?? "池名未对齐"
    : scope ? poolName({ scope, model: historyPool?.model ?? native?.model }) : "额度池";
  const slot = provider === "anthropic" && (historyPool?.slot ?? account?.slot ?? (scopeKey
    && ctx.panel.balances.find(b => b.provider === provider && b.scopeKey === scopeKey)?.slot));
  const localObservations = provider === "openai" && scopeKey === "legacy";
  const owner = localObservations ? "本机记录（账户未核实）" : slot && accountName(ctx, slot);
  const checks = provider === "google" && poolKey ? googleChecks.get(scopeKey) : null;
  return {
    id: seriesKey(provider, scopeKey, poolKey, source), provider, localObservations,
    color: slot === "personal" ? "var(--v2-series-anthropic-personal)" : color(provider),
    label: [vendors[provider], owner, pool].filter(Boolean).join(" · "),
    ...(dash ? { dash } : {}),
    ...quotaPoints(row, meta?.windowSeconds ?? historyPool?.windowSeconds, localObservations, checks),
    reasons: row.reasons ?? [],
  };
}

function quotaRemaining(usedPercent, observed, state) {
  // Claude can report real usage on an inactive pool. Zero alone does not mean it is full.
  const measured = observed || state === "inactive" && usedPercent > 0;
  return measured && percent(usedPercent) ? 100 - usedPercent : null;
}

function wireQuota(row) {
  return { ...row, points: row.points.map(({ at, usedPercent, gap, resetAt, reset }) => {
    const cut = gap === "gap" || gap === "reset" || gap === "reset_changed" ? gap : null;
    const state = row.provider === "anthropic" || gap === "conflict" ? gap : null;
    const remaining = quotaRemaining(usedPercent, !gap || cut, state);
    return { at, remaining, state, cut, reset, resetAt };
  }) };
}

function accountQuota(account) {
  const rows = new Map();
  for (const point of account.history ?? []) {
    const { poolKey, source, scope, observedAt, usedPercent, state, resetAt } = point;
    const id = seriesKey(poolKey, source);
    if (!rows.has(id)) rows.set(id, { provider: "anthropic", scopeKey: account.scopeKey, poolKey, scope, source, points: [] });
    rows.get(id).points.push({
      at: observedAt, state, remaining: quotaRemaining(usedPercent, state === "observed", state),
      resetAt, reset: point.reset === true,
    });
  }
  for (const pool of account.pools ?? []) {
    if ([...rows.values()].some(row => row.poolKey === pool.poolKey)) continue;
    rows.set(seriesKey(pool.poolKey, pool.source), {
      provider: "anthropic", scopeKey: account.scopeKey, poolKey: pool.poolKey, scope: pool.scope,
      source: pool.source, points: [], reasons: ["no_history"],
    });
  }
  return [...rows.values()];
}

function nativeQuota(pools) {
  return pools.map(pool => {
    const cuts = new Map((pool.transitions ?? []).filter(edge => ["reset_changed", "gap"].includes(edge.kind))
      .map(edge => [ms(edge.to), edge.kind]));
    return { provider: "google", scopeKey: pool.instanceKey, poolKey: pool.poolKey, native: pool, reasons: pool.reasons,
      points: (pool.history ?? []).map(point => ({
        at: point.checkedAt, state: point.state, remaining: ["missing", "conflict"].includes(point.state) ? null : point.remainingPercent,
        cut: cuts.get(ms(point.checkedAt)), resetAt: point.resetAt, reset: point.reset === true,
      })) };
  });
}

function flowSeries(row, requestedSeconds) {
  const { provider, bucketSeconds } = row;
  const supported = bucketSeconds === 3600 || bucketSeconds === requestedSeconds;
  const points = row.buckets.map(({ from, to, exact, gap }) => ({
    at: from, to, totalTokens: count(exact) && (!gap || gap === "partial") ? exact : null,
    isGap: !count(exact) || Boolean(gap && gap !== "partial"), partial: gap === "partial",
  }));
  return {
    id: provider, provider, label: vendors[provider], color: color(provider),
    ...(supported ? { bucketSeconds, granularity: bucketSeconds === 3600 ? "hour" : "line" } : {}),
    points: supported ? points : [], mismatch: supported ? null : { bucketSeconds, points }, reasons: row.reasons ?? [],
  };
}

// Use the same packet for the Google chart, its clock and the remount key.
export function googleQuotaSource({ panel, agObs }) {
  const lines = panel.history?.filter(row => row.provider === "google") ?? [];
  if (lines.length && (lines.some(row => row.points.length) || !agObs?.pools?.some(pool => pool.history?.length))) {
    return { lines, header: panel.historyHeader ?? panel.header };
  }
  return { lines: [], header: agObs?.header };
}

function seed(ctx, view, quota, account) {
  const { panel, rangeState, agObs, schemeB } = ctx;
  const kind = quota ? "quota" : "flow";
  const field = quota ? "history" : "flow";
  if (view === "overview") return {
    rows: rangeState[kind + "Data"] ?? panel[field],
    header: rangeState[kind + "Header"] ?? panel.header,
    key: quota ? (rangeState.quotaDays ?? 1) + "d" : rangeState.flowKey ?? "1h",
  };
  if (view === "anthropic") {
    const rows = !account?.scopeKey ? [] : quota ? accountQuota(account)
      : [{ provider: view, bucketSeconds: 60, buckets: account.flow ?? [], reasons: account.reasons }];
    return { rows, native: quota, header: schemeB.header, key: quota ? "1d" : "1h",
      reasons: [...(account?.reasons ?? []), ...(!account?.scopeKey ? ["account_unbound"] : []),
        ...(quota && account?.historyTruncated ? ["history_truncated"] : [])] };
  }
  if (quota) {
    const { lines, header } = googleQuotaSource(ctx);
    return lines.length ? { rows: lines, header, key: "1d" }
      : { rows: nativeQuota(agObs?.pools ?? []), native: true, header, key: "1d" };
  }
  const projected = panel.flow?.filter(item => item.provider === view) ?? [];
  const key = "1h";
  if (projected.length) return { rows: projected, header: panel.header, key };
  return { rows: agObs?.flow ?? [], header: agObs?.overviewHeader ?? agObs?.header, key };
}

function chartSeries(ctx, decoded, view, quota, opt) {
  const allowed = view === "overview" ? Object.keys(quota ? quotaVendors : vendors) : [view];
  const rows = (decoded.rows ?? []).filter(row => allowed.includes(row.provider));
  const checks = quota ? googleCheckOrder(rows) : null;
  const series = rows.map(row => quota
    ? quotaSeries(ctx, decoded.native ? row : wireQuota(row), checks) : flowSeries(row, opt.bucketSeconds));
  for (const provider of allowed) {
    if (!series.some(line => line.provider === provider)) series.push({
      id: provider, provider, label: vendors[provider], color: color(provider), points: [], reasons: decoded.reasons ?? [],
    });
  }
  const duplicates = new Map();
  for (const line of series) duplicates.set(line.label, (duplicates.get(line.label) ?? 0) + 1);
  const seen = new Map();
  for (const line of series) if (duplicates.get(line.label) > 1) {
    seen.set(line.label, (seen.get(line.label) ?? 0) + 1);
    line.label += " " + seen.get(line.label);
  }
  return series;
}

function element(parent, tag, text) {
  const node = parent.ownerDocument.createElement(tag);
  node.textContent = text;
  parent.append(node);
  return node;
}

function button(parent, text, handler) {
  const node = element(parent, "button", text);
  node.type = "button";
  node.addEventListener("click", handler);
  return node;
}

function sourceIdentity(ctx, account) {
  const fence = ctx.store?.fence?.();
  return seriesKey(fence?.bootId, fence?.scopeEpoch, ctx.tz, account?.slot, account?.scopeKey);
}

function providerPath(view, quota, option, tz) {
  const route = "/api/v1/overview/" + (quota ? "quota-history" : "token-flow");
  const params = new URLSearchParams({ view, tz, ...(quota ? { days: option.days }
    : { range: option.range, bucketSeconds: option.bucketSeconds }) });
  return { path: route + "?" + params, route };
}

function selectProviderRows(store, path, route, view, quota, opt, tz, account, issued, previousHeader) {
  const header = store.header(path);
  // Store headers are shared by a view across ranges. An accepted packet that
  // did not publish its own header cannot lend the previous range's clock.
  if (!header || header === previousHeader || !sameEpoch(header, issued)
      || !sameEpoch(header, store.fence()) || !Number.isFinite(ms(header.asOf))) {
    return { error: "stale" };
  }
  if (header.refreshState === "failed") return { error: "refresh_failed" };
  const rows = store.query({ ns: { route, canonicalTz: store.canonicalTz?.(tz) ?? tz }, provider: view, timeRange: opt.key })
    .filter(row => row.view === view && samePacket(row.fence, header))
    .filter(({ value }) => !quota || view !== "anthropic" || value.scopeKey === account.scopeKey)
    .map(({ value }) => value);
  return { rows, header, key: opt.key };
}

function focusKey(node, host, status) {
  if (!node) return null;
  if (host.contains(node)) {
    if (node.dataset.range) return { range: node.dataset.range };
    if (node.dataset.filter) return { filter: node.dataset.filter };
    if (node.dataset.chartAction) return { action: node.dataset.chartAction };
    if (node.classList.contains("ts-chart-frame")) return { frame: true };
  }
  return status.contains(node) && node.dataset.chartAction ? { action: node.dataset.chartAction } : null;
}

function restoreFocus(key, host, status) {
  if (!key) return;
  const find = (parent, attr, value) => [...parent.querySelectorAll("button[data-" + attr + "]")]
    .find(el => el.getAttribute("data-" + attr) === value);
  const target = key.range ? find(host, "range", key.range) : key.filter ? find(host, "filter", key.filter)
    : key.action ? find(host, "chart-action", key.action) ?? find(status, "chart-action", key.action) : null;
  (target ?? host.querySelector(".ts-chart-frame[tabindex]"))?.focus({ preventScroll: true });
}

function mount(slotEl, ctx, quota) {
  const prefix = slotEl.id.split("-")[0];
  const view = pageByPrefix[prefix];
  const overview = view === "overview";
  const kind = quota ? "quota" : "flow";
  const ranges = quota ? quotaRanges : flowRanges;
  const scopedFlow = view === "anthropic" && !quota;
  const account = () => view === "anthropic" ? selectedAccount(ctx) : null;
  const accountLabel = () => accountName(ctx, ctx.schemeB?.activeAccount) ?? "本户";
  const identity = () => sourceIdentity(ctx, account());
  const host = slotEl.querySelector(".v2-chart-host, .glance-plot");
  host.classList.replace("glance-plot", "v2-chart-host");
  const readoutEl = slotEl.querySelector(".plot-readout");
  const legendEl = slotEl.querySelector(".chart-legend");
  const caption = slotEl.querySelector(".glance-caption");
  caption?.setAttribute("aria-live", "polite");
  const heading = slotEl.querySelector("h2");
  const draw = quota ? ctx.charts.renderMultiQuotaChart : ctx.charts.renderMultiTokenFlowChart;
  const integer = new Intl.NumberFormat("zh-CN");
  const clock = new Intl.DateTimeFormat("zh-CN", { timeZone: ctx.tz, month: "2-digit", day: "2-digit",
    hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
  const who = identity();
  let local = localRanges.get(slotEl);
  if (local?.who !== who) {
    local?.request?.controller.abort();
    local = { who, committed: null, request: null, failed: null, refresh: null };
    localRanges.set(slotEl, local);
    pendingRanges.delete(slotEl);
    continuity.delete(slotEl);
  }
  const remembered = continuity.get(slotEl) ?? { focused: null, cursorT: null };
  continuity.set(slotEl, remembered);
  const listeners = new AbortController();
  const options = { signal: listeners.signal };
  const holder = slotEl.ownerDocument.createElement("div");
  holder.className = "v2-chart-status";
  holder.setAttribute("aria-live", "polite");

  let chart, unsubscribe, series, endMs, startMs, activeFilterKey;
  let disposed = false;

  function cancelRequest() {
    local.request?.controller.abort();
    local.request = null;
    pendingRanges.delete(slotEl);
  }

  function backToAccount() {
    if (!scopedFlow || !(local.request || local.committed || local.failed)) return;
    cancelRequest();
    local.committed = local.failed = null;
    remembered.cursorT = null;
    redraw();
  }

  async function changeRange(option) {
    if (overview) {
      pendingRanges.set(slotEl, option.key);
      return quota ? ctx.setQuotaRange(option.days) : ctx.setFlowRange(option.key, option.range, option.bucketSeconds);
    }
    if (!overview && !scopedFlow && option.key === (quota ? "1d" : "1h")) {
      cancelRequest();
      local.committed = local.failed = null;
      redraw();
      return;
    }
    cancelRequest();
    const controller = new AbortController();
    const { store, tz } = ctx;
    const issued = store.fence();
    const chosen = account();
    if (quota && view === "anthropic" && !chosen?.scopeKey) {
      local.failed = { reason: "account_unbound", option };
      redraw();
      return;
    }
    const selection = view === "anthropic" ? store.selection?.("anthropic.slot") : null;
    const request = { controller, option };
    local.request = request;
    local.failed = null;
    pendingRanges.set(slotEl, option.key);
    redraw();
    const { path, route } = providerPath(view, quota, option, tz);
    const previousHeader = store.header(path);
    let result;
    try {
      const response = await store.request(path, { force: true, signal: controller.signal });
      result = response.status === "accepted" ? selectProviderRows(store, path, route, view, quota, option, tz, chosen, issued, previousHeader)
        : { error: response.reason ?? "request_failed" };
    } catch {
      result = { error: "request_failed" };
    }
    if (local.request !== request || controller.signal.aborted) return;
    local.request = null;
    pendingRanges.delete(slotEl);
    if (identity() !== who) return;
    if (view === "anthropic" && selection !== store.selection?.("anthropic.slot")) {
      local.refresh?.();
      return;
    }
    if (result.error) local.failed = { reason: result.error, option };
    else local.committed = result;
    local.refresh?.();
  }

  function readingNotes(t) {
    if (t == null || t < startMs || t > endMs || quota) return;
    let annotated = false;
    for (const reading of readoutEl.querySelectorAll(".ts-chart-reading")) {
      const label = reading.firstElementChild?.textContent.trim();
      if (!reading.querySelector("b") || reading.querySelector("b").classList.contains("gap")) continue;
      const line = series.find(item => item.label === label && (activeFilterKey === "all" || activeFilterKey === item.provider));
      if (line?.points.some(point => point.partial && ms(point.at) <= t
          && t < (Number.isFinite(ms(point.to)) ? ms(point.to) : ms(point.at) + line.bucketSeconds * 1000))) {
        element(reading, "small", " · 部分覆盖");
        annotated = true;
      }
    }
    if (!annotated) return;
    const frame = host.querySelector(".ts-chart-frame[tabindex]");
    if (frame) frame.setAttribute("aria-valuetext", [...readoutEl.querySelector(".ts-chart-readout").children]
      .map(node => node.textContent).join("；"));
  }

  function clearHover() {
    remembered.cursorT = null;
    chart?.setExternalHover(null);
  }
  function frameOwns(node) { return Boolean(node && host.querySelector(".ts-chart-frame")?.contains(node)); }
  slotEl.addEventListener("pointerover", event => {
    if (event.pointerType !== "touch" && frameOwns(event.target) && !frameOwns(event.relatedTarget)) {
      // The shared frame selects the exact instant on its pointermove.
      remembered.focused = focusKey(slotEl.ownerDocument.activeElement, host, holder);
    }
  }, options);
  slotEl.addEventListener("pointerout", event => {
    if (event.pointerType !== "touch" && frameOwns(event.target) && !frameOwns(event.relatedTarget)) clearHover();
  }, options);
  slotEl.addEventListener("focusin", event => {
    remembered.focused = focusKey(event.target, host, holder);
  }, options);
  slotEl.addEventListener("focusout", event => {
    if (frameOwns(event.target)) clearHover();
    remembered.focused = focusKey(event.relatedTarget, host, holder);
  }, options);
  slotEl.addEventListener("click", () => {
    remembered.focused = focusKey(slotEl.ownerDocument.activeElement, host, holder);
  }, options);
  slotEl.addEventListener("keydown", event => {
    if (frameOwns(event.target) && event.key === "Escape") clearHover();
  }, options);
  host.addEventListener("pointerleave", event => { if (event.pointerType !== "touch") clearHover(); }, options);

  // Scheme B has a live 1h stream per account. The longer windows come only
  // from W4's all-account endpoint, so expose the change of scope up front.
  function renderScope(aggregate) {
    const periods = host.querySelector(".ts-chart-pills");
    const group = slotEl.ownerDocument.createElement("div");
    group.className = "history-range-switcher ts-chart-pills v2-scope";
    group.setAttribute("role", "group");
    group.setAttribute("aria-label", "Anthropic 账户范围");
    const selected = accountLabel();
    function choice(label, key, pressed, handler) {
      const pill = button(group, label, handler);
      pill.dataset.chartAction = key;
      pill.classList.toggle("active", pressed);
      pill.setAttribute("aria-pressed", String(pressed));
    }
    choice(selected, "account", !aggregate, backToAccount);
    choice("Anthropic 全账户", "aggregate", aggregate, () => {
      if (!aggregate && !local.request) changeRange(flowRanges[0]);
    });
    periods.setAttribute("aria-label", aggregate ? "Anthropic 全账户时间范围" : selected + " 1h，较长时段为全账户");
    for (const pill of periods.querySelectorAll("button[data-range]")) {
      const scope = !aggregate && pill.dataset.range === "1h" ? selected : "全账户";
      pill.setAttribute("aria-label", scope + " · " + pill.textContent);
    }
    periods.before(group);
  }

  function renderStatus(error, option) {
    const next = slotEl.ownerDocument.createElement("div");
    const action = (label, key, handler) => { button(next, label, handler).dataset.chartAction = key; };
    if (error) {
      element(next, "p", "更新失败 · " + reasonLabel(error.reason));
      action("重试", "retry", () => changeRange(error.option ?? option));
    }
    for (const line of series.filter(line => line.mismatch && (activeFilterKey === "all" || activeFilterKey === line.provider))) {
      element(next, "p", line.label + " · " + line.mismatch.bucketSeconds + " 秒桶与请求粒度不符，保留原桶，不绘制");
      const values = element(next, "ul", "");
      for (const p of line.mismatch.points.filter(p => Number.isFinite(ms(p.at)) && Number.isFinite(ms(p.to)))) {
        element(values, "li", clock.format(ms(p.at)) + "–" + clock.format(ms(p.to))
          + " · " + (p.isGap ? "未观测" : integer.format(p.totalTokens) + " Token" + (p.partial ? " · 部分覆盖" : "")));
      }
    }
    if (next.children.length) {
      holder.replaceChildren(...next.children);
      if (!holder.parentElement) slotEl.append(holder);
    } else if (holder.parentElement) {
      holder.replaceChildren();
      holder.remove();
    }
  }

  function destroyChart() {
    unsubscribe?.(); // Destroy emits a final clear; preserve the slot reading.
    chart?.destroy();
  }

  function redraw() {
    const decoded = local.committed ?? seed(ctx, view, quota, account());
    const option = ranges.find(opt => opt.key === decoded.key) ?? ranges[0];
    const loading = overview ? ctx.rangeState[kind + "Loading"] : Boolean(local.request);
    const overviewError = overview && ctx.rangeState[kind + "Error"];
    const pending = pendingRanges.get(slotEl);
    const retry = overviewError && ((pending && ranges.find(opt => opt.key === pending)) ?? local.failed?.option);
    if (overview && !loading) {
      local.failed = overviewError ? { reason: overviewError, option: retry } : null;
      pendingRanges.delete(slotEl);
    }
    const activeRangeKey = loading && pending ? pending : option.key;
    const aggregate = Boolean(scopedFlow && local.committed);
    activeFilterKey = overview ? ctx.filterState[kind + "Provider"] ?? "all" : "all";

    endMs = ms(decoded.header?.asOf);
    startMs = endMs - option.span;
    series = chartSeries(ctx, decoded, view, quota, option);
    const missingAnchor = !Number.isFinite(endMs);
    const visible = series.filter(line => activeFilterKey === "all" || line.provider === activeFilterKey);
    const reasons = [...(decoded.reasons ?? []), ...(decoded.header?.reasons ?? []),
      ...visible.flatMap(line => line.reasons)];
    const summary = visible.filter(line => !line.points.some(point => !point.isGap)).map(line => {
      const reason = line.mismatch ? "实际粒度不符" : reasonsText(line.reasons) || "无观测";
      return line.label + "：" + reason;
    });
    const coverage = decoded.header?.coverage === "partial" || visible.some(line => line.points.some(point => point.partial))
      ? "部分覆盖" : decoded.header?.coverage === "unavailable" ? "无已核覆盖" : null;
    const isDay = quota || option.key.endsWith("d");
    const windowLabel = (option.span / (isDay ? day : 3600000)) + (isDay ? " 天" : " 小时");
    const subject = view === "anthropic" ? "Anthropic " + (aggregate ? "全账户" : accountLabel()) + " · " : "";
    if (heading) {
      heading.textContent = subject + (quota ? "额度消耗与重置历史" : "近 " + windowLabel + " Token 流");
      if (scopedFlow) host.setAttribute("aria-label", heading.textContent);
    }
    if (caption) caption.textContent = [loading && "更新中 · 仍显示已提交窗口", "近 " + windowLabel,
      quota ? "逐池剩余 %" : "逐桶已核 Token", "本地时间",
      missingAnchor ? "未取得时间锚点" : "截至 " + clock.format(endMs), coverage,
      scopedFlow && !aggregate && "6h 及以上为全账户",
      reasons.includes("history_truncated") && reasonLabel("history_truncated"), ...summary].filter(Boolean).join(" · ");

    const focused = focusKey(slotEl.ownerDocument.activeElement, host, holder) ?? remembered.focused;
    const cursorT = remembered.cursorT;
    destroyChart();
    const bus = ctx.charts.createSyncCrosshairBus();
    const chartId = "v2-" + prefix + "-" + kind;
    unsubscribe = bus.subscribe(({ sourceId, atMs }) => {
      if (sourceId !== chartId) return;
      remembered.cursorT = atMs;
      readingNotes(atMs);
    });
    chart = draw(host, {
      chartId, series: missingAnchor ? series.map(line => ({ ...line, points: [] })) : series,
      startMs, endMs, timezone: ctx.tz, adaptiveY: true,
      rangeOptions: ranges, activeRangeKey,
      onRangeChange: opt => scopedFlow && !aggregate && opt.key === "1h" ? backToAccount() : changeRange(opt),
      filterOptions: overview ? (quota ? quotaFilters : filters) : [], activeFilterKey,
      onFilterChange: overview ? opt => ctx.setFilter(kind, opt.key) : null,
      readoutEl, legendEl, syncBus: bus, syncSourceId: chartId,
      emptyText: missingAnchor ? "未取得本窗口的时间锚点" : reasonsText(reasons) || summary.join("；") || "本窗口无观测",
    });
    if (scopedFlow) renderScope(aggregate);
    renderStatus(loading ? null : local.failed, option);
    restoreFocus(focused, host, holder);
    remembered.focused = focusKey(slotEl.ownerDocument.activeElement, host, holder);
    remembered.cursorT = cursorT >= startMs && cursorT <= endMs ? cursorT : null;
    if (remembered.cursorT !== null || focused?.frame) chart.setExternalHover(remembered.cursorT);
    readingNotes(remembered.cursorT);
  }

  local.refresh = redraw;
  redraw();
  return {
    get extended() { return Boolean(local.committed); },
    ...(scopedFlow ? { selectAccount: backToAccount } : {}),
    deactivate() { remembered.focused = null; },
    dispose() {
      if (disposed) return;
      disposed = true;
      remembered.focused = focusKey(slotEl.ownerDocument.activeElement, host, holder);
      listeners.abort();
      destroyChart();
      holder.remove();
      if (local.refresh === redraw) local.refresh = null;
      // Dispose + same-slot replacement is synchronous, including store updates
      // produced by this request. A genuinely detached slot releases its request.
      if (!overview && local.request) queueMicrotask(() => {
        if (!local.refresh && localRanges.get(slotEl) === local) cancelRequest();
      });
    },
  };
}

export function renderQuotaHistoryChart(slotEl, ctx) {
  return mount(slotEl, ctx, true);
}

export function renderTokenFlowChart(slotEl, ctx) {
  return mount(slotEl, ctx, false);
}
