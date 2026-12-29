const hour = 3600000, day = 24 * hour;
const resetShiftMs = 10 * 60000; // Same threshold as QuotaResets.Mark.
const resetJitterMs = 120000; // AntigravityObservationStore.ResetJitter.
const names = { openai: "OpenAI", anthropic: "Anthropic", google: "Google", deepseek: "DeepSeek" };
const quotaProviders = ["openai", "anthropic", "google"];
const prefixes = { ov: "overview", an: "anthropic", gg: "google" };
const quotaRanges = [1, 7, 14, 30].map(days => ({ key: days + "d", label: days + "d", days, span: days * day }));
const flowRanges = [["1h", 1, 60], ["6h", 6, 300], ["24h", 24, 900], ["7d", 168, 3600]]
  .map(([key, hours, bucketSeconds]) => ({ key, label: key, range: key, bucketSeconds, span: hours * hour }));
const filterOptions = [{ key: "all", label: "全部" }, ...Object.entries(names).map(([key, label]) => ({ key, label }))];
const quotaFilterOptions = filterOptions.filter(option => option.key === "all" || quotaProviders.includes(option.key));
const flowDashes = { anthropic: "6 4", google: "1 4", deepseek: "10 3 2 3" };
const seriesColor = provider => provider === "deepseek" ? "var(--series-deepseek, #5186f8)" : "var(--series-" + provider + ")";
const accountNames = { school: "机构", personal: "个人" };
const poolNames = {
  primary: "5 小时额度", secondary: "7 天额度", five_hour: "5 小时额度",
  weekly_all: "7 天额度", weekly_opus: "Opus 7 天额度", weekly_fable: "Fable 7 天额度",
  weekly_oauth_apps: "OAuth 应用 7 天额度", weekly_cowork: "Cowork 7 天额度", weekly_sonnet: "Sonnet 7 天额度",
};
const shortWindow = 18000, weekWindow = 604800;
const openaiWindows = { primary: shortWindow, secondary: weekWindow };
const errors = {
  schema: "响应格式或时间窗不符", stale: "响应已过时", refresh_failed: "来源刷新失败",
  same_seq_mismatch: "同序号读数不一致", request_failed: "请求失败",
};
const reasons = {
  no_history: "暂无历史观测", no_coverage: "无已核覆盖", coverage_unknown: "覆盖尚未核实",
  missing_account: "账户未绑定", ambiguous_account: "账户对应未确认", no_cache: "未取得原生池缓存",
  disconnected: "来源已断开", collector_lag: "采集尚未追平", unavailable: "来源不可用",
};
const integer = new Intl.NumberFormat("zh-CN");
const time = value => typeof value === "number" ? value : Date.parse(value);
const validPercent = value => Number.isFinite(value) && value >= 0 && value <= 100;
const present = point => !point.isGap;
const identity = (...parts) => JSON.stringify(parts);
const accountName = (ctx, slot) => ctx.accountLabels?.[slot] ?? accountNames[slot] ?? "账户未绑定";
const dedicatedPool = scope => scope?.startsWith("weekly_") && scope !== "weekly_all";
function anthroPool(scope, model) {
  if (!scope) return "池名待方案 B 读数";
  if (scope === "weekly_scoped" && model === "claude-fable-5-2") return poolNames.weekly_fable;
  return poolNames[scope] ?? "专属 7 天额度";
}

function openaiPool(poolKey, seconds) {
  if (seconds === weekWindow) return poolNames.secondary;
  if (seconds === shortWindow) return poolNames.primary;
  return { primary: "主额度池", secondary: "副额度池" }[poolKey] ?? (poolKey ? "额度池未标明" : null);
}

function currentAccount(ctx) {
  return ctx.schemeB.accounts.find(account => account.slot === ctx.schemeB.activeAccount);
}

function instanceName(ctx, key) {
  const instances = ctx.agObs?.instances ?? [];
  const index = instances.findIndex(instance => instance.instanceKey === key);
  return index >= 0 && instances.length > 1 ? "实例 " + (index + 1) : "";
}

function seriesOf(provider, id, label, points, extra = {}) {
  return { id, provider, label, points, color: seriesColor(provider), ...extra };
}

function quotaLine(ctx, row, endMs, checks) {
  const { provider, scopeKey, poolKey, source } = row;
  const localObservations = provider === "openai" && scopeKey === "legacy";
  const account = provider === "anthropic"
    ? row.account ?? ctx.schemeB?.accounts.find(a => scopeKey && a.scopeKey === scopeKey) : null;
  // The pool published with the points comes first. The live page may not know it any more, or not yet.
  const meta = provider === "google"
    ? row.native ?? row.pool ?? ctx.panel.googleMeta?.get(identity(scopeKey, poolKey)) : null;
  const live = account?.pools?.find(p => p.poolKey === poolKey);
  const slot = provider === "anthropic" ? row.pool?.slot ?? account?.slot : null;
  const scope = row.scope ?? row.pool?.scope ?? live?.scope;
  // The main pool of OpenAI can be a weekly one. A null says that its length is not known. Only packets from before
  // the field leave it to the key.
  const reported = provider === "openai" ? row.pool?.windowSeconds : meta?.windowSeconds;
  const seconds = provider === "openai" && reported === undefined ? openaiWindows[poolKey] : reported;
  const dash = dedicatedPool(scope) ? "2 4" : scope === "weekly_all" || seconds === weekWindow ? "10 3 2 3" : null;
  const accountLabel = localObservations ? "本机记录（账户未核实）"
    : slot ? accountName(ctx, slot) : provider === "google" ? instanceName(ctx, scopeKey) : null;
  const poolLabel = provider === "anthropic" ? anthroPool(scope, row.pool?.model ?? live?.model)
    : provider === "google" ? meta?.groupName ?? meta?.poolName ?? (poolKey ? "原生池名称未对齐" : null)
      : openaiPool(poolKey, seconds);
  const label = [names[provider], accountLabel, poolLabel].filter(Boolean).join(" · ");
  const { points, historyOnly } = quotaPoints(row, seconds, localObservations, endMs, checks);
  const owner = row.account ? [row.account.slot, row.account.scopeKey] : scopeKey;
  return seriesOf(provider, identity(provider, owner, poolKey, source), label, points, {
    ...(historyOnly ? { historyOnly } : {}),
    ...(localObservations ? { localObservations } : {}),
    ...(slot === "personal" ? { color: "var(--v4-anthropic-personal)" } : {}),
    ...(dash ? { dash } : {}), reasons: row.reasons,
  });
}

// All windows of a Google instance are published at the same check. Even a
// missing percentage witnesses the presence of that pool at this instant.
function googleCheckOrder(rows, endMs) {
  const instances = new Map();
  for (const { provider, scopeKey, poolKey, points } of rows) {
    if (provider !== "google" || !scopeKey || !poolKey) continue;
    if (!instances.has(scopeKey)) instances.set(scopeKey, new Map());
    const checks = instances.get(scopeKey);
    for (const p of points) {
      const at = time(p.at);
      if (Number.isFinite(at) && at < endMs) checks.set(at, 0);
    }
  }
  for (const checks of instances.values()) {
    let n = 0;
    for (const at of [...checks.keys()].sort((a, b) => a - b)) checks.set(at, ++n);
  }
  return instances;
}

function quotaPoints(row, seconds, local, endMs, checks) {
  const { provider } = row;
  const points = [];
  const span = seconds * 1000;
  let lastCheck = 0, lastAt, deadline, datedAt, full, counted = false;
  for (const p of row.points) {
    const at = time(p.at), resetAt = time(p.resetAt);
    if (!Number.isFinite(at) || at >= endMs) continue;
    const check = checks?.get(at);
    const absent = lastCheck > 0 && check > lastCheck + 1;
    lastCheck = check;

    // Claude may report usage despite an inactive flag. Neither an unused
    // inactive pool nor a reset flag alone establishes a full balance.
    const conflict = p.gap === "conflict";
    const inactive = p.gap === "inactive" && !(p.usedPercent > 0);
    const remaining = row.native ? p.remainingPercent : validPercent(p.usedPercent) ? 100 - p.usedPercent : null;
    const measured = validPercent(remaining) && !conflict && !inactive && p.gap !== "missing" && p.gap !== "missing_percent";

    // The last measured deadline survives a missing sample or an untimed
    // reading. A small clock adjustment can straddle this observation.
    const moved = Math.abs(resetAt - deadline) >= resetShiftMs;
    const over = at >= deadline && (moved || !Number.isFinite(resetAt) || at >= resetAt);
    // Unused windows can move one full span ahead of each check.
    const rolling = provider !== "anthropic" && full && remaining === 100 && at < deadline && at - datedAt < span
      && Math.abs(deadline - datedAt - span) <= resetJitterMs && Math.abs(resetAt - at - span) <= resetJitterMs;
    // Older packets used the reset tag for clock changes too. Count an
    // elapsed round only once, even if its old end is reported again.
    const tagged = p.gap === "reset" && measured && (provider === "openai" || !counted && (over
      || provider === "anthropic" && (deadline === undefined || resetAt - deadline >= resetShiftMs)));
    const reset = p.reset ?? tagged;
    const gap = p.gap === "gap" || p.gap === "reset" && !reset && provider !== "anthropic";
    // OpenAI uses "gap" for a new login. An untimed Google pool may be
    // idle, but matching endpoints a full window apart cannot prove it.
    const switched = provider === "openai" && p.gap === "gap";
    const untimed = provider === "google" && gap && deadline === undefined && span > 0 && at - lastAt >= span;
    const boundary = absent || switched || untimed || p.breakBefore || p.gap === "window_changed"
      || p.gap === "reset_changed" && !(Number.isFinite(deadline) && Number.isFinite(resetAt))
      || measured && (over || moved && !rolling);

    const point = { at: p.at, remainingPercent: measured ? remaining : null };
    if (Number.isFinite(resetAt)) point.resetAt = resetAt;
    if (reset && !local) point.isReset = true;
    else if (boundary || local && (reset || p.gap === "reset")) point.breakBefore = true;
    if (!measured) {
      point.isGap = true;
      if (conflict) point.conflict = true;
      if (inactive) point.isInactive = true;
    } else if (gap && !point.breakBefore) {
      // Only ordinary missing samples may be bridged by the shared chart.
      points.push({ at: p.at, remainingPercent: null, isGap: true });
    }
    points.push(point);

    if (boundary || reset) deadline = undefined;
    if (reset) counted = true;
    if (measured) lastAt = at;
    if (measured && Number.isFinite(resetAt)) {
      deadline = resetAt;
      datedAt = at;
      full = remaining === 100;
      if (resetAt > at) counted = false;
    } else if (measured && remaining !== 100) full = false;
  }
  // The renderer extends only the tail. A final percentage-only report
  // cannot extend that step past the last known end of this round.
  const tail = points.at(-1);
  if (tail && !tail.isGap && Number.isFinite(deadline)) tail.resetAt = deadline;
  return { points, historyOnly: lastCheck > 0 && lastCheck < checks.size };
}

function projectedQuota(ctx, rows, endMs) {
  // A check at or beyond this packet's cutoff can neither retire a pool
  // nor replace the visible tail that inherits the last known deadline.
  const instances = googleCheckOrder(rows, endMs);
  return rows.map(row => quotaLine(ctx, row, endMs, row.provider === "google" && row.poolKey ? instances.get(row.scopeKey) : null));
}

function accountQuota(ctx, account, endMs) {
  const rows = new Map();
  for (const p of account.history ?? []) {
    const id = identity(account.slot, p.poolKey, p.source);
    if (!rows.has(id)) rows.set(id, { ...p, points: [] });
    rows.get(id).points.push({ at: p.observedAt, usedPercent: p.usedPercent, gap: p.state === "observed" ? null : p.state,
      resetAt: p.resetAt, reset: p.reset === true });
  }
  for (const pool of account.pools ?? []) {
    const id = identity(account.slot, pool.poolKey, pool.source);
    if (!rows.has(id)) rows.set(id, { ...pool, points: [], reasons: ["no_history"] });
  }
  return [...rows.values()].map(row => {
    row.points.sort((a, b) => time(a.at) - time(b.at));
    return quotaLine(ctx, { ...row, provider: "anthropic", account }, endMs);
  });
}

function googleQuota(ctx, pools, endMs) {
  return projectedQuota(ctx, pools.map(pool => {
    const edges = new Map((pool.transitions ?? []).map(edge => [time(edge.to), edge.kind]));
    const points = (pool.history ?? []).map((p, index) => {
      const edge = edges.get(time(p.checkedAt));
      const gap = p.state === "missing" || p.state === "conflict" ? p.state
        : index && !edge ? "gap" : edge;
      return { at: p.checkedAt, remainingPercent: p.remainingPercent, gap, reset: p.reset === true, resetAt: p.resetAt };
    });
    return { ...pool, provider: "google", scopeKey: pool.instanceKey, native: pool, points };
  }), endMs);
}

function flowLine(row, requestedSeconds, label = names[row.provider], id = row.provider) {
  const { provider, bucketSeconds } = row;
  const supported = bucketSeconds === requestedSeconds || bucketSeconds === 3600;
  const buckets = row.buckets.map(bucket => {
    const exact = Number.isSafeInteger(bucket.exact) && bucket.exact >= 0 && (!bucket.gap || bucket.gap === "partial");
    return {
      at: bucket.from, to: bucket.to, totalTokens: exact ? bucket.exact : null, isGap: !exact,
      partial: bucket.gap === "partial", estimate: provider === "openai" ? bucket.openaiEstimatedDelta : null,
      ...Object.fromEntries(["inputTokens", "cachedTokens", "outputTokens"]
        .filter(key => Number.isSafeInteger(bucket[key]) && bucket[key] >= 0).map(key => [key, bucket[key]])),
    };
  });
  return seriesOf(provider, id, label, supported ? buckets : [], {
    bucketSeconds, granularity: bucketSeconds === 3600 ? "hour" : "line",
    reasons: row.reasons, mismatched: supported ? null : buckets,
  });
}

function chartData(ctx, view, quota, range) {
  const { panel, rangeState, schemeB, agObs } = ctx;
  if (view === "overview") {
    if (quota) {
      const endMs = Date.parse(rangeState.quotaHeader?.asOf ?? panel.header?.asOf);
      return { endMs, series: projectedQuota(ctx, rangeState.quotaData, endMs) };
    }
    return {
      endMs: Date.parse(rangeState.flowHeader?.asOf ?? panel.header?.asOf),
      series: rangeState.flowData.map(row => flowLine(row, range.bucketSeconds)),
    };
  }
  if (view === "anthropic") {
    const account = currentAccount(ctx);
    const endMs = Date.parse(schemeB.header?.asOf);
    return {
      endMs,
      series: !account ? [] : quota ? accountQuota(ctx, account, endMs) : [
        flowLine({ provider: view, bucketSeconds: 60, buckets: account.flow ?? [], reasons: account.reasons },
          60, "Anthropic · " + accountName(ctx, account.slot), identity(view, account.slot, account.scopeKey)),
      ],
      notes: [...(account?.reasons ?? []).map(code => reasons[code]).filter(Boolean),
        ...(quota && account?.historyTruncated ? ["历史截断 · 最新 2,000 条"] : [])],
    };
  }
  if (!quota) return {
    endMs: Date.parse(agObs.overviewHeader?.asOf),
    series: agObs.flow.filter(row => row.provider === "google").map(row => flowLine(row, range.bucketSeconds)),
  };
  const projectedEnd = Date.parse((panel.historyHeader ?? panel.header)?.asOf);
  const projected = projectedQuota(ctx, (panel.history ?? []).filter(row => row.provider === "google"), projectedEnd);
  if (projected.some(line => line.points.some(point => (present(point) || point.isReset)
      && time(point.at) >= projectedEnd - day && time(point.at) < projectedEnd))) {
    return { endMs: projectedEnd, series: projected };
  }
  const endMs = Date.parse(agObs.header?.asOf);
  return { endMs, series: googleQuota(ctx, agObs.pools, endMs) };
}

function describeSeries(series, startMs, endMs, clock) {
  const notes = [];
  for (const line of series) {
    if (line.mismatched) {
      const buckets = line.mismatched.filter(p => Number.isFinite(time(p.at)) && Number.isFinite(time(p.to)))
        .map(p => clock.format(time(p.at)) + "至" + clock.format(time(p.to))
          + "：" + (p.isGap ? "未观测" : integer.format(p.totalTokens) + " Token"));
      notes.push(line.label + " · " + line.bucketSeconds + " 秒桶与请求粒度不符，未绘制"
        + (buckets.length ? " · " + buckets.join("；") : ""));
      continue;
    }
    if (!line.points.some(present)) {
      notes.push(line.label + "：" + ((line.reasons ?? []).map(code => reasons[code]).filter(Boolean).join("、") || "无观测"));
    }
    if (line.points.some(p => p.partial)) notes.push(line.label + " · 部分覆盖");
    const latest = line.points.findLast(p => time(p.at) >= startMs && time(p.at) < endMs && Number.isFinite(p.estimate));
    if (latest) {
      notes.push("OpenAI 估算差额 " + clock.format(time(latest.at)) + " · "
        + (latest.estimate >= 0 ? "+" : "") + integer.format(latest.estimate) + " Token（未计入）");
    }
  }
  return notes;
}

function el(parent, tag, classes, text) {
  const node = parent.ownerDocument.createElement(tag);
  node.className = classes;
  if (text) node.textContent = text;
  return node;
}

function slotShell(slot, linked, quota) {
  const header = el(slot, "div", "card-head");
  const heading = el(slot, "h2", "");
  heading.id = slot.id + "-h";
  header.append(heading);
  const badge = linked ? el(slot, "span", "v4-sync") : null;
  if (badge) header.append(badge);
  const plot = el(slot, "div", "v4-plot");
  const context = el(slot, "div", "chart-context v4-readout");
  const caption = el(slot, "p", "glance-caption");
  const readout = el(slot, "div", "plot-readout" + (quota ? " quota-reading-dock" : ""));
  readout.id = slot.id + "-readout";
  readout.setAttribute("hidden", "");
  readout.setAttribute("role", "status");
  readout.setAttribute("aria-atomic", "true");
  context.append(caption, readout);
  const legend = el(slot, "div", "chart-legend v4-legend");
  slot.classList.add("v4-chart");
  slot.replaceChildren(header, plot, context, legend);
  return { heading, badge, plot, caption, readout, legend };
}

// A slot keeps its live chart or just its selection between mounts.
const frames = new WeakMap();

function rememberFocus(slot, plot, handle) {
  if (slot.closest("[hidden]") !== null) return frames.delete(slot);
  frames.set(slot, { saved: handle.focusState });
  const focused = slot.ownerDocument.activeElement;
  if (!plot.contains(focused)) return;
  if (focused.dataset.range) slot.dataset.v4Focus = "range:" + focused.dataset.range;
  else if (focused.dataset.filter) slot.dataset.v4Focus = "filter:" + focused.dataset.filter;
  else if (focused.matches(".ts-chart-frame[tabindex]")) slot.dataset.v4Focus = "frame";
}

function restoreFocus(slot, plot, handle, selection) {
  const key = slot.dataset.v4Focus;
  delete slot.dataset.v4Focus;
  const { activeElement, body } = slot.ownerDocument;
  const canFocus = !activeElement || activeElement === body || slot.contains(activeElement);
  if (key === "frame" && !canFocus) return;
  if (selection) handle.restoreFocus(selection, { focus: key === "frame" });
  if (!key || key === "frame" || !canFocus) return;
  const control = [...plot.querySelectorAll("button")].find(button =>
    (button.dataset.range && key === "range:" + button.dataset.range)
    || (button.dataset.filter && key === "filter:" + button.dataset.filter));
  (control ?? plot.querySelector(".ts-chart-frame[tabindex]"))?.focus({ preventScroll: true });
}

function rangeButtons(plot, selected, pending) {
  for (const button of plot.querySelectorAll("button[data-range]")) {
    const active = button.dataset.range === selected;
    if (pending === button.dataset.range) button.setAttribute("aria-busy", "true");
    else button.removeAttribute("aria-busy");
    button.classList.toggle("active", active);
    button.setAttribute("aria-pressed", String(active));
  }
}

function mount(slot, ctx, quota) {
  const prefix = slot.id.slice(0, 2);
  const view = prefixes[prefix];
  const overview = view === "overview";
  const kind = quota ? "quota" : "flow";
  const sourceId = prefix + "-" + kind;
  const peer = prefix + (quota ? "-flow" : "-quota");
  const { rangeState, slotVariants } = ctx;
  const linked = !overview || slotVariants.quota === "v4" && slotVariants.flow === "v4";
  const { heading, badge, plot, caption, readout, legend } = slotShell(slot, linked, quota);
  let handle, unsubscribe, owner, disposed = false;

  function badgeState(state) {
    if (!badge) return;
    badge.dataset.state = state;
    badge.textContent = { idle: "时间轴联动", active: "时间轴联动中", outside: "联动范围外" }[state];
  }
  badgeState("idle");

  function activate() {
    if (disposed || handle || slot.closest("[hidden]") !== null) return;
    const ranges = quota ? quotaRanges : flowRanges;
    const activeKey = !overview ? ranges[0].key : quota ? rangeState.quotaDays + "d" : rangeState.flowKey;
    const range = ranges.find(option => option.key === activeKey) ?? ranges[0];
    const { endMs, series, notes = [] } = chartData(ctx, view, quota, range);
    const startMs = endMs - range.span;
    const validWindow = Number.isFinite(endMs);
    const loading = overview && rangeState[kind + "Loading"];
    if (!loading) delete slot.dataset.v4PendingRange;

    for (const provider of overview ? (quota ? quotaProviders : Object.keys(names)) : [view]) {
      if (!series.some(line => line.provider === provider)) series.push(seriesOf(provider, provider, names[provider], []));
    }
    const seen = new Map();
    const cutoffs = new Map();
    for (const line of series) {
      const label = line.label;
      const count = seen.has(label) ? seen.get(label) + 1 : 1;
      seen.set(label, count);
      if (count > 1) line.label += " " + count;
      if (!quota) {
        const tail = validWindow ? line.points.findLast(p => time(p.at) < endMs) : null;
        cutoffs.set(line, time(tail?.to));
      }
      line.points = validWindow ? line.points.filter(p => {
        const at = time(p.at);
        return at < endMs && (at >= startMs || !quota && line.granularity === "hour" && at + hour > startMs);
      }) : [];
    }

    const activeFilterKey = overview ? ctx.filterState[kind + "Provider"] : "all";
    const visible = series.filter(line => activeFilterKey === "all" || line.provider === activeFilterKey);
    if (!quota && visible.filter(line => line.points.some(present)).length > 1) {
      for (const line of visible) {
        const dash = flowDashes[line.provider];
        if (dash) line.dash = dash;
      }
    }
    const clock = new Intl.DateTimeFormat("zh-CN", { timeZone: ctx.tz, month: "2-digit", day: "2-digit",
      hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
    const duration = quota && !overview ? "24 小时" : range.span % day === 0
      ? range.span / day + " 天" : range.span / hour + " 小时";
    heading.textContent = quota ? (view === "anthropic" ? "近 24 小时额度历史" : "额度消耗与重置历史")
      : "近 " + duration + " Token 流";
    // A single-source flow chart shows that curve's own last bucket end on the
    // shared axis; combined overview mode keeps the range header cutoff.
    const flowCutoff = shown => shown.reduce((latest, line) => {
      const at = cutoffs.get(line);
      return Number.isFinite(at) && !(at <= latest) ? at : latest;
    }, NaN);
    const writeCaption = filterKey => {
      const shown = series.filter(line => filterKey === "all" || line.provider === filterKey);
      const cutoffMs = quota || (overview && filterKey === "all") ? endMs : flowCutoff(shown);
      const currentLoading = overview && rangeState[kind + "Loading"];
      const currentError = overview && rangeState[kind + "Error"];
      caption.textContent = ["近 " + duration, quota ? "逐池剩余 %" : "逐桶已核 Token",
        validWindow && Number.isFinite(cutoffMs) ? "截至 " + clock.format(cutoffMs) : null,
        currentLoading ? "更新中 · 仍显示已接受范围" : currentError ? "更新失败 · " + (errors[currentError] ?? "未取得新范围") : null,
        ...new Set([...notes, ...describeSeries(shown, startMs, endMs, clock)])].filter(Boolean).join(" · ");
    };
    writeCaption(activeFilterKey);
    const changeRange = option => {
      slot.dataset.v4PendingRange = option.key;
      // Shared pills select optimistically; only a loader-accepted range replaces the pressed button.
      rangeButtons(plot, activeKey, option.key);
      return quota ? ctx.setQuotaRange(option.days) : ctx.setFlowRange(option.key, option.range, option.bucketSeconds);
    };
    const options = {
      chartId: "v4-" + slot.id, series, startMs, endMs, timezone: ctx.tz,
      readoutEl: readout, legendEl: legend, syncBus: ctx.syncBus, syncSourceId: sourceId,
      activeFilterKey,
      emptyText: validWindow ? quota ? "当前时间范围暂无额度历史观测" : "当前时间范围暂无已核 Token 流记录"
        : "未取得本窗口的时间锚点",
      ...(overview ? {
        filterOptions: quota ? quotaFilterOptions : filterOptions,
        onFilterChange: option => {
          ctx.setFilter(kind, option.key);
          writeCaption(option.key);
        },
        rangeOptions: ranges, activeRangeKey: activeKey, onRangeChange: changeRange,
      } : {}),
    };
    handle = quota ? ctx.charts.renderMultiQuotaChart(plot, { ...options, adaptiveY: true })
      : ctx.charts.renderMultiTokenFlowChart(plot, options);
    if (badge) unsubscribe = ctx.syncBus.subscribe(({ sourceId: source, atMs }) => {
      if (slot.closest("[hidden]") !== null || source !== sourceId && source !== peer) return;
      if (atMs === null) {
        if (source === owner) {
          owner = null;
          badgeState("idle");
        }
      } else if (Number.isFinite(atMs)) {
        owner = source;
        badgeState(validWindow && atMs >= startMs && atMs < endMs ? "active" : "outside");
      }
    });
    if (loading) rangeButtons(plot, activeKey, slot.dataset.v4PendingRange);
    if (!overview) slot.removeAttribute("aria-busy");
    const saved = frames.get(slot)?.saved;
    frames.set(slot, { handle });
    restoreFocus(slot, plot, handle, saved);
    if (badge) {
      const other = frames.get(slot.ownerDocument.getElementById(prefix + (quota ? "-r2b" : "-r2a")));
      const current = other?.handle?.focusState ?? other?.saved;
      if (current?.sourceId !== peer) return;
      // If the selected pool disappeared, dismiss its source even when
      // both charts were torn down and the source has yet to remount.
      if (saved?.sourceId === peer && saved.atMs === current.atMs && !visible.some(line => line.id === saved.id)) {
        if (other.handle) ctx.syncBus.clear(peer);
        else current.atMs = null;
      } else if (other.handle) ctx.syncBus.emit(peer, current.atMs);
    }
  }

  function deactivate() {
    if (!handle) return;
    rememberFocus(slot, plot, handle);
    unsubscribe?.();
    unsubscribe = null;
    handle.destroy();
    handle = null;
    owner = null;
    badgeState("idle");
  }

  function dispose() {
    if (disposed) return;
    disposed = true;
    deactivate();
  }

  activate();
  return { activate, deactivate, dispose };
}

export function renderQuotaHistoryChart(slotEl, ctx) {
  return mount(slotEl, ctx, true);
}

export function renderTokenFlowChart(slotEl, ctx) {
  return mount(slotEl, ctx, false);
}
