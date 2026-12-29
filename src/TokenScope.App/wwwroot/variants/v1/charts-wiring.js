import { anthropicPoolName } from "./overview-panels.js";

const HOUR = 3600000;
const resetShiftMs = 10 * 60000; // Same threshold as QuotaResets.Mark.
const quotaRanges = [1, 7, 14, 30].map(days => ({ key: days + "d", label: days + "d", days }));
const flowRanges = [
  { key: "1h", label: "1h", range: "1h", bucketSeconds: 60, hours: 1 },
  { key: "6h", label: "6h", range: "6h", bucketSeconds: 300, hours: 6 },
  { key: "24h", label: "24h", range: "24h", bucketSeconds: 900, hours: 24 },
  { key: "7d", label: "7d", range: "7d", bucketSeconds: 3600, hours: 168 },
];
const providerFor = { an: "anthropic", gg: "google" };
const names = { openai: "OpenAI", anthropic: "Anthropic", google: "Google", deepseek: "DeepSeek" };
const quotaProviders = ["openai", "anthropic", "google"];
const flowProviders = [...quotaProviders, "deepseek"];
const accountName = { school: "机构", personal: "个人" };
const seriesColor = (provider, slot) => provider === "anthropic" && slot === "personal"
  ? "var(--v1-anthropic-personal)" : "var(--v1-" + provider + ")";
const windowDash = seconds => seconds === 18000 ? "" : seconds === 604800 ? "10 4" : "3 3";
const reasons = {
  missing_account: "账户未绑定", ambiguous_account: "账户绑定有歧义",
  history_truncated: "历史覆盖不完整", coverage_unknown: "来源未确认完整覆盖",
  no_cache: "本机没有 T3 观测缓存", disconnected: "本机来源未连接",
  conflict: "同刻观测冲突", overflow: "超出精确整数范围",
};
const mounted = new WeakMap();
const pendingOverview = new WeakMap();
const toMs = time => typeof time === "number" ? time : Date.parse(time);
const percent = value => Number.isFinite(value) && value >= 0 && value <= 100 ? value : null;
const tuple = (...parts) => JSON.stringify(parts);
const list = values => Array.isArray(values) ? values : [];
const generation = fence => tuple(fence?.bootId, fence?.scopeEpoch);
const isTokenCount = value => Number.isSafeInteger(value) && value >= 0;

function dated(points, position) {
  return list(points).map(point => ({ point, at: toMs(position(point)) }))
    .filter(row => Number.isFinite(row.at)).sort((a, b) => a.at - b.at);
}

function sameWindow(before, after, at) {
  return Math.abs(after - before) < resetShiftMs && at < Math.max(before, after);
}

function remainingFromUsage(used, gap) {
  // Claude can tag real usage inactive. An inactive zero alone is not a full pool.
  const measured = gap == null || gap === "gap" || gap === "reset" || gap === "inactive" && used > 0;
  return measured && percent(used) !== null ? 100 - used : null;
}

// Google reports all pools of an instance at the same instant. Even a check
// without a percentage is evidence that the pool was present.
function googleCheckOrder(lines) {
  const byInstance = new Map();
  for (const { provider, scopeKey, poolKey, points } of lines) {
    if (provider !== "google" || !scopeKey || !poolKey) continue;
    if (!byInstance.has(scopeKey)) byInstance.set(scopeKey, new Map());
    const checks = byInstance.get(scopeKey);
    for (const { at } of points) checks.set(at, 0);
  }
  for (const checks of byInstance.values()) {
    let order = 0;
    for (const at of [...checks.keys()].sort((a, b) => a - b)) checks.set(at, ++order);
  }
  return byInstance;
}

function quotaPoints({ points: rows, provider, inferWindow }, localObservations, checks) {
  const points = [];
  let lastReading, lastCheck;
  for (const row of rows) {
    const { at, value: remainingPercent, gap, reset, resetMs } = row;
    const isReset = !localObservations && (typeof reset === "boolean" ? reset : provider === "openai" && gap === "reset");
    const prev = points.at(-1);
    const point = { at, remainingPercent, isGap: remainingPercent === null, isReset };
    if (gap === "conflict") point.conflict = true;
    if (gap === "inactive" && point.isGap) point.isInactive = true;
    // Compare actual readings across missing samples. Older Claude projections
    // tagged even a few seconds of clock drift as a reset.
    const compare = inferWindow && lastReading && !point.isGap
      && (Number.isFinite(lastReading.resetAt) || Number.isFinite(resetMs));
    const cut = !isReset && (gap === "reset" || compare)
      && !(provider === "anthropic" && !point.isGap && sameWindow(lastReading?.resetAt, resetMs, at));
    // OpenAI marks a change of login as "gap" even within one series.
    // A skipped Google check is a pool absence, not a missing percentage.
    const check = checks?.get(at);
    const absent = lastCheck && check > lastCheck + 1;
    lastCheck = check;
    const boundary = cut || row.breakBefore || absent || provider === "openai" && gap === "gap";
    if (localObservations) {
      // A local window boundary splits the observations without confirming an account reset.
      point.breakBefore = Boolean(row.breakBefore || reset || gap === "reset" || gap === "gap");
    } else if (prev && !prev.isGap && (gap === "gap" || cut && !point.isGap)) {
      const hole = { at: prev.at + 1, remainingPercent: null, isGap: true };
      if (boundary) hole.breakBefore = true;
      points.push(hole);
    } else if (boundary) {
      point.breakBefore = true;
    }
    if (Number.isFinite(resetMs)) point.resetAt = resetMs;
    points.push(point);
    if (!point.isGap) lastReading = point;
  }
  return { points, historyOnly: lastCheck > 0 && lastCheck < checks.size };
}

function nativeAnthropic(account) {
  const grouped = new Map();
  for (const row of dated(account?.history, point => point.observedAt)) {
    const { point, at } = row;
    // Match W4: sources observe the same account pool, not separate quotas.
    const key = point.poolKey;
    if (!grouped.has(key)) grouped.set(key, {
      provider: "anthropic", scopeKey: account.scopeKey, poolKey: point.poolKey, scope: point.scope,
      slot: account.slot, points: [], inferWindow: true, reasons: account.historyTruncated ? ["history_truncated"] : [],
    });
    const { points } = grouped.get(key);
    const gap = point.state === "observed" ? null : point.state;
    points.push({
      at, resetMs: toMs(point.resetAt), reset: point.reset,
      value: remainingFromUsage(point.usedPercent, gap), gap,
    });
  }
  return [...grouped.values()];
}

function googleWindowChanged({ anchor, full }, reading, kind, seconds) {
  if (!anchor) return false;
  const { at, value, resetMs } = reading;
  const before = anchor.resetMs;
  // Old packets can have just the edge. A gap on its own says nothing about a reset.
  if (value === null || !Number.isFinite(before) || !Number.isFinite(resetMs)) {
    return kind === "reset_changed" || value !== null && anchor.at < before && at >= before;
  }
  if (sameWindow(before, resetMs, at)) return false;
  // An unused Google pool can keep moving its deadline one full window ahead of each check.
  const span = seconds * 1000;
  const jitter = 120000; // AntigravityObservationStore.ResetJitter, also used by v3.
  const idle = full && value === 100 && at < before && at - anchor.at < span
    && Math.abs(before - anchor.at - span) <= jitter && Math.abs(resetMs - at - span) <= jitter;
  return !idle;
}

function nativeGoogle(agObs) {
  return list(agObs?.pools).map(pool => {
    const cuts = new Map(list(pool.transitions)
      .filter(edge => edge.kind === "reset_changed" || edge.kind === "gap")
      .map(edge => [toMs(edge.to), edge.kind]));
    const cycle = { anchor: null, full: false };
    return {
      provider: "google", scopeKey: pool.instanceKey, poolKey: pool.poolKey, meta: pool,
      reasons: [...list(pool.reasons), ...list(pool.instanceReasons)],
      points: dated(pool.history, point => point.checkedAt).map(({ point, at }) => {
        const kind = cuts.get(at);
        const value = ["missing", "conflict"].includes(point.state) ? null : percent(point.remainingPercent);
        const row = { at, value, resetMs: toMs(point.resetAt), reset: point.reset };
        // "reset" cuts the line in quotaPoints. Only the reported flag adds a Google marker.
        if (point.state === "conflict") row.gap = "conflict";
        else if (googleWindowChanged(cycle, row, kind, pool.windowSeconds)) row.gap = "reset";
        else if (kind === "gap" && value !== null) row.gap = "gap";
        // A percentage alone can disprove idleness. Keep the deadline paired with
        // the observation that reported it, and retire it at the first boundary.
        if (row.reset === true || row.gap === "reset") cycle.anchor = null;
        if (value !== null) {
          if (!cycle.anchor || Number.isFinite(row.resetMs)) {
            cycle.anchor = row;
            cycle.full = value === 100;
          } else if (value !== 100) cycle.full = false;
        }
        return row;
      }),
    };
  });
}

function w4Quota(data) {
  return list(data).map(line => ({
    ...line, points: dated(line.points, point => point.at)
      .map(({ point, at }) => ({
        at, value: remainingFromUsage(point.usedPercent, point.gap), gap: point.gap,
        reset: point.reset, resetMs: toMs(point.resetAt),
        breakBefore: point.breakBefore,
      })),
  }));
}

function quotaSeries(lines, ctx, providers, account, notices) {
  const nativeAccounts = list(ctx.schemeB?.accounts);
  const instances = new Map(list(ctx.agObs?.instances).map(({ instanceKey }, i) => [instanceKey, i + 1]));
  const googleChecks = googleCheckOrder(lines);
  const series = lines.map(line => {
    const { provider, scopeKey, poolKey } = line;
    const localObservations = provider === "openai" && scopeKey === "legacy";
    const member = account ?? nativeAccounts.find(candidate => candidate.scopeKey && candidate.scopeKey === scopeKey);
    const pool = line.pool ?? member?.pools?.find(item => item.poolKey === poolKey);
    const balance = list(ctx.panel?.balances).find(item =>
      item.provider === provider && item.scopeKey === scopeKey && item.poolKey === poolKey);
    const meta = line.pool ?? line.meta ?? ctx.panel?.googleMeta?.get(tuple(scopeKey, poolKey))
      ?? ctx.agObs?.pools?.find(item => item.instanceKey === scopeKey && item.poolKey === poolKey);
    const scope = line.scope ?? pool?.scope;
    const slot = line.pool?.slot ?? line.slot ?? member?.slot ?? balance?.slot;
    let label, dash;
    if (provider === "openai") {
      const seconds = line.pool?.windowSeconds
        ?? (poolKey === "primary" ? 18000 : poolKey === "secondary" ? 604800 : null);
      const fiveHourLabel = poolKey === "primary" ? "5 小时主池" : "5 小时池";
      label = seconds === 18000 ? fiveHourLabel : seconds === 604800 ? "7 天池" : "池名未核对";
      dash = windowDash(seconds);
      label = names.openai + (localObservations ? " · 本机记录（账户未核实）" : "") + " · " + label;
    } else if (provider === "anthropic") {
      label = (accountName[slot] ?? names.anthropic) + " · " + anthropicPoolName({ scope, model: pool?.model });
      dash = scope === "five_hour" ? "" : scope === "weekly_all"
        ? slot === "personal" ? "10 3 2 3" : "10 4" : "3 3";
    } else {
      if (scopeKey != null && !instances.has(scopeKey)) instances.set(scopeKey, instances.size + 1);
      const window = meta?.windowSeconds;
      const windowLabel = window === 604800 ? " · 每周" : window === 18000 ? " · 5 小时" : "";
      label = (instances.has(scopeKey) ? "实例 " + instances.get(scopeKey) : names.google)
        + " · " + (meta?.groupName || meta?.poolName || "池名未核对") + windowLabel;
      dash = windowDash(window);
    }
    const checks = provider === "google" && poolKey ? googleChecks.get(scopeKey) : null;
    const { points, historyOnly } = quotaPoints(line, localObservations, checks);
    const note = list(line.reasons).map(code => reasons[code]).find(Boolean);
    if (note) notices.add(label + "：" + note);
    return { id: tuple(provider, scopeKey, poolKey), provider, label, color: seriesColor(provider, slot), dash, points, historyOnly,
      ...(localObservations ? { localObservations } : {}) };
  });
  return providers.flatMap(provider => {
    const entries = series.filter(line => line.provider === provider);
    return entries.length ? entries : [{
      id: provider, provider, label: account ? accountName[account.slot] : names[provider],
      color: seriesColor(provider, account?.slot), dash: "", points: [],
    }];
  });
}

function flowSeries(data, providers, expected, scopeLabel, slot, notices, unplotted) {
  return providers.flatMap(provider => {
    const candidates = list(data).filter(item => item.provider === provider);
    return (candidates.length ? candidates : [{ buckets: [] }]).map((item, i) => {
      const { bucketSeconds: seconds } = item;
      const buckets = list(item.buckets);
      const supported = seconds === expected || seconds === 3600;
      const partial = buckets.some(bucket => bucket.gap === "partial" && isTokenCount(bucket.exact));
      const name = scopeLabel || names[provider];
      if (!supported && buckets.length) {
        notices.add(name + "：来源桶长与所选范围不符，原桶数值见图例下方");
        unplotted.push({ name, buckets });
      } else if (partial) {
        notices.add(name + "：部分桶仅显示已核实用量");
      }
      return {
        id: provider + "-" + i, provider, label: name,
        color: seriesColor(provider, slot), dash: "",
        bucketSeconds: seconds, granularity: seconds === 3600 ? "hour" : "line",
        points: !supported ? [] : dated(buckets, point => point.from).map(({ point, at }) => {
          const isGap = !isTokenCount(point.exact) || point.gap != null && point.gap !== "partial";
          const { inputTokens, outputTokens, cachedTokens } = point;
          return { at, totalTokens: isGap ? null : point.exact, isGap, inputTokens, outputTokens, cachedTokens };
        }),
      };
    });
  });
}

function overviewSelection(slot, ctx, quota) {
  const r = ctx.rangeState;
  const key = quota ? (r.quotaDays ?? 1) + "d" : r.flowKey ?? "1h";
  const loading = quota ? r.quotaLoading : r.flowLoading;
  const pending = loading && pendingOverview.get(slot);
  if (!loading) pendingOverview.delete(slot);
  const header = quota ? r.quotaHeader : r.flowHeader;
  // An explicit null after seeding has no window anchor.
  const asOf = header === undefined ? ctx.panel.header?.asOf : header?.asOf;
  return { key, pending, asOf, loading, error: quota ? r.quotaError : r.flowError,
    data: quota ? r.quotaData : r.flowData,
    select(opt) {
      pendingOverview.set(slot, opt.key);
      return quota ? ctx.setQuotaRange(opt.days) : ctx.setFlowRange(opt.key, opt.range, opt.bucketSeconds);
    },
  };
}

function requestWindow(state, ctx, provider, account, mode, quota, opt, repaint) {
  if (state.pending === opt.key) return;
  state.controller?.abort();
  state.controller = null;
  state.pending = null;
  state.error = false;
  const native = quota ? opt.key === "1d" : mode === "google" && opt.key === "1h";
  if (native) {
    state.window = null;
    repaint();
    return;
  }

  const controller = state.controller = new AbortController();
  const route = "/api/v1/overview/" + (quota ? "quota-history" : "token-flow");
  const params = new URLSearchParams({ view: provider, tz: ctx.tz,
    ...(quota ? { days: opt.days } : { range: opt.range, bucketSeconds: opt.bucketSeconds }),
  });
  const issued = generation(ctx.store.fence());
  const ns = { route, canonicalTz: ctx.tz };
  state.pending = opt.key;
  repaint();
  return ctx.store.request(route + "?" + params, { signal: controller.signal }).then(result => {
    if (controller.signal.aborted || state.controller !== controller || generation(ctx.store.fence()) !== issued) return;
    state.controller = null;
    state.pending = null;
    if (result.status === "accepted") {
      const rows = ctx.store.query({ ns, provider, timeRange: opt.key }).filter(row =>
        row.view === provider && generation(row.fence) === issued && (quota
          ? row.key.poolScope.startsWith("hist:")
          : row.key.poolScope === "flow" && row.key.resetAtOrBucket === "b:" + opt.bucketSeconds));
      const latest = rows.reduce((newest, row) => !newest || row.requestSeq > newest.requestSeq ? row : newest, null);
      if (latest?.refreshState === "failed") {
        state.error = true;
      } else {
        const sameAccount = row => !(quota && provider === "anthropic")
          || Boolean(account?.scopeKey && row.value.scopeKey === account.scopeKey);
        const data = rows.filter(row => row.requestSeq === latest?.requestSeq && sameAccount(row)).map(row => row.value);
        state.window = { key: opt.key, asOf: latest?.asOf, data };
      }
    } else {
      state.error = true;
    }
    // Store notifications can run before request() resolves. Finish only this
    // slot once its accepted membership (or failure) is known.
    repaint();
  });
}

function providerSelection(memory, ctx, view, quota, account, mode, repaint) {
  const state = memory.selection;
  const key = quota ? "1d" : "1h";
  let data, asOf;
  if (view === "an" && mode !== "machine") {
    asOf = ctx.schemeB?.header?.asOf;
    data = !account?.scopeKey ? [] : quota ? nativeAnthropic(account)
      : [{ provider: "anthropic", bucketSeconds: 60, buckets: account.flow }];
  } else if (view === "gg") {
    asOf = quota ? ctx.agObs?.header?.asOf : ctx.agObs?.overviewHeader?.asOf;
    data = quota ? nativeGoogle(ctx.agObs) : ctx.agObs?.flow;
  } else {
    // The W4 bootstrap machine flow has no account dimension.
    asOf = ctx.panel.header?.asOf;
    data = ctx.panel.flow;
  }
  return {
    ...(state.window ?? { key, asOf, data, native: quota }),
    pending: state.pending, loading: Boolean(state.pending), error: state.error,
    select: opt => requestWindow(state, ctx, providerFor[view],
      quota && view === "an" ? account : null, mode, quota, opt, repaint),
  };
}

function append(parent, tag, className, text) {
  const node = parent.ownerDocument.createElement(tag);
  if (className) node.className = className;
  if (text != null) node.textContent = text;
  parent.append(node);
  return node;
}

function addOriginalBuckets(fragment, entries, tz) {
  const clock = Intl.DateTimeFormat("zh-CN", { timeZone: tz, month: "2-digit", day: "2-digit",
    hour: "2-digit", minute: "2-digit", second: "2-digit", hourCycle: "h23" });
  const numbers = Intl.NumberFormat("zh-CN");
  for (const { name, buckets } of entries) {
    append(fragment, "p", "glance-caption", name + " · 原始时间桶");
    const items = append(fragment, "ul");
    for (const { point, at } of dated(buckets, bucket => bucket.from)) {
      const to = toMs(point.to);
      const reading = isTokenCount(point.exact) ? numbers.format(point.exact) + " Token" : "未观测";
      append(items, "li", "", clock.format(at) + (Number.isFinite(to) ? "–" + clock.format(to) : "") + " · " + reading);
    }
  }
}

function snapshot(slot, chart) {
  const { frame, host, toggle, startMs, endMs, series } = chart;
  const active = slot.ownerDocument.activeElement;
  const range = host.contains(active) ? active?.dataset.range : null;
  const focus = active === frame ? "frame" : active === toggle ? "toggle" : range ? "range" : null;
  const cross = frame.querySelector(".hover-crosshair.visible");
  let at = null;
  if (cross) {
    const liveAt = chart.handle?.focusState?.atMs;
    if (Number.isFinite(liveAt)) {
      at = liveAt;
    } else {
      // The shared chart publishes the cursor at its plotted position. Match a
      // snapped point on the active timeline; otherwise restore the pointer's
      // position without pulling a true hole onto an adjacent bucket.
      const x = Number(cross.getAttribute("x1"));
      const width = frame.querySelector("svg")?.viewBox?.baseVal?.width || 900;
      const span = endMs - startMs;
      at = startMs + Math.round(x / width * span);
      const tolerance = span / (width * 200) + 1;
      if (focus === "frame" || chart.quota || series.every(line => line.granularity !== "hour")) {
        const index = Number(frame.getAttribute("aria-valuenow"));
        const merged = new Set();
        for (const line of series) {
          for (const point of line.points) {
            const visible = line.granularity === "hour"
              ? point.at < endMs && point.at + HOUR > startMs
              : point.at >= startMs && point.at <= endMs;
            if (visible) merged.add(Math.max(startMs, point.at));
          }
        }
        const all = [...merged].sort((a, b) => a - b);
        const t = all[index];
        if (Number.isFinite(t) && Math.abs(t - at) < tolerance) {
          at = t;
        } else {
          // aria-valuenow is the last timeline step <= cursor, so cursor < all[index + 1].
          const next = all[index + 1];
          if (Number.isFinite(next) && at >= next && at - next < tolerance) at = next - 1;
        }
      }
    }
  }
  return { focus, range, at };
}

function mount(slot, ctx, quota) {
  const view = slot.id.slice(0, 2);
  const account = view === "an" && ctx.schemeB?.accounts?.find(row => row.slot === ctx.schemeB.activeAccount);
  const machine = view === "an" && !quota && slot.dataset.v1Scope === "machine";
  const mode = view === "gg" ? "google" : machine ? "machine" : "account";
  const epoch = tuple(ctx.tz, generation(ctx.store?.fence?.()));
  const scope = machine ? mode : tuple(mode, account?.slot, account?.scopeKey);
  let memory = mounted.get(slot);
  if (!memory || memory.epoch !== epoch) {
    memory?.selection?.controller?.abort();
    mounted.set(slot, memory = { epoch, prior: memory?.prior, windows: new Map() });
  }
  if (memory.scope !== scope) {
    if (memory.selection?.controller) {
      memory.selection.controller.abort();
      memory.selection.controller = memory.selection.pending = null;
    }
    if (!memory.windows.has(scope)) memory.windows.set(scope, {});
    memory.selection = memory.windows.get(scope);
    memory.scope = scope;
    memory.prior = memory.prior && { ...memory.prior, at: null };
  }

  const repaint = () => memory.draw?.();
  function draw() {
    const prior = chart ? snapshot(slot, chart) : memory.prior;
    memory.prior = null;
    const selection = view === "ov" ? overviewSelection(slot, ctx, quota)
      : providerSelection(memory, ctx, view, quota, account, mode, repaint);
    const choices = quota ? quotaRanges : flowRanges;
    const opt = choices.find(item => item.key === selection.key) ?? choices[0];
    const rangeOptions = !quota && view === "an" && !machine ? [] : choices;
    const anchor = toMs(selection.asOf);
    const endMs = Number.isFinite(anchor) ? anchor : undefined;
    const startMs = endMs === undefined ? undefined : endMs - (quota ? opt.days * 24 : opt.hours) * HOUR;
    const providers = view === "ov" ? (quota ? quotaProviders : flowProviders) : [providerFor[view]];
    const accountLabel = accountName[account?.slot] ?? "本户";
    const scopeLabel = machine ? "Anthropic 全机 · 含未归属" : view === "an" ? accountLabel : "";
    const rangeLabel = opt.key === "7d" || quota ? "近 " + (opt.days ?? 7) + " 天" : "近 " + opt.hours + " 小时";
    let emptyText = endMs === undefined ? "来源尚未提供该时间窗的截至时刻"
      : quota ? "当前时间范围暂无额度历史观测" : "当前时间范围暂无已核 Token 流记录";
    if (view === "an" && !machine) {
      if (!account?.scopeKey) emptyText = accountLabel + "：" + (list(account?.reasons).map(code => reasons[code]).find(Boolean)
        ?? "该户尚未提供可核对范围");
      else emptyText = accountLabel + " · " + emptyText;
    }

    const fragment = slot.ownerDocument.createDocumentFragment();
    const head = append(fragment, "div", "card-head");
    const heading = append(head, "h2", "", quota
      ? view === "an" ? rangeLabel + "额度历史" : "额度消耗与重置历史"
      : (scopeLabel ? scopeLabel + " · " : "") + rangeLabel + " Token 流");
    heading.id = slot.getAttribute("aria-labelledby") || slot.id + "-h";
    let toggle;
    if (!quota && view === "an") {
      toggle = append(head, "button", "v1-machine-flow", machine ? "返回本户" : "查看全机流");
      toggle.type = "button";
      toggle.dataset.v1MachineFlow = "";
      toggle.setAttribute("aria-pressed", machine);
    }
    const stateEl = append(head, "span", "v1-chart-state");
    stateEl.setAttribute("role", "status");
    const pendingOpt = choices.find(item => item.key === selection.pending);
    stateEl.textContent = selection.loading ? "正在更新 " + (pendingOpt?.label ?? "范围")
      + (endMs === undefined ? "" : "，仍显示" + rangeLabel)
      : selection.error ? "更新失败" + (endMs === undefined ? "，可重试" : "，仍显示" + rangeLabel)
      : endMs === undefined ? emptyText : "";

    const host = append(fragment, "div", "v1-chart-host");
    host.dataset.live = "";
    const dock = append(fragment, "div", "v1-dock");
    dock.id = view + (quota ? "-quota-reading-dock" : "-token-reading-dock");
    append(dock, "p", "glance-caption", quota ? "各池剩余比例 · 重置与观测缺口处分段"
      : "仅含已核 Token · 图外明细显示原始桶用量");
    const readoutEl = append(dock, "div", "plot-readout " + (quota ? "quota-reading-dock" : "token-reading-dock"));
    readoutEl.id = slot.id + "-readout";
    readoutEl.setAttribute("role", "status");
    readoutEl.setAttribute("aria-live", "polite");
    readoutEl.setAttribute("aria-atomic", "true");
    readoutEl.setAttribute("hidden", "");
    const legendEl = append(fragment, "div", "v1-legend");
    legendEl.dataset.live = "";

    const notices = new Set(), unplotted = [];
    const data = endMs === undefined ? [] : list(selection.data);
    const scoped = view === "ov" || selection.native ? data : data.filter(item => item.provider === providerFor[view]);
    const series = quota ? quotaSeries(selection.native ? scoped : w4Quota(scoped),
      ctx, providers, view === "an" ? account : null, notices)
      : flowSeries(scoped, providers, opt.bucketSeconds, scopeLabel, machine ? null : account?.slot, notices, unplotted);
    const opts = {
      chartId: "v1-" + view + (quota ? "-quota" : "-flow"), series, startMs, endMs,
      timezone: ctx.tz, readoutEl, legendEl, rangeOptions, activeRangeKey: selection.pending || opt.key,
      onRangeChange: selection.select, emptyText, filterOptions: [], activeFilterKey: "all",
      onFilterChange: null, syncBus: null, syncSourceId: "", ...(quota ? { adaptiveY: true } : {}),
    };
    const handle = quota ? ctx.charts.renderMultiQuotaChart(host, opts) : ctx.charts.renderMultiTokenFlowChart(host, opts);
    for (const note of notices) append(fragment, "p", "glance-caption", note);
    addOriginalBuckets(fragment, unplotted, ctx.tz);
    const frame = host.querySelector(".ts-chart-frame");
    const previous = chart;
    const controller = new AbortController();
    chart = { handle, frame, host, toggle, series, startMs, endMs, quota, destroy() {
      controller.abort();
      handle.destroy();
    } };
    slot.replaceChildren(fragment);
    previous?.destroy();
    if (prior?.at != null && prior.at >= startMs && prior.at <= endMs) {
      handle.setExternalHover(prior.at);
      // A restored cursor is external to the engine; clear it on the same
      // exit gestures as a local cursor.
      const { signal } = controller;
      frame.addEventListener("pointerleave", event => {
        if (event.pointerType !== "touch") handle.setExternalHover(null);
      }, { signal });
      frame.addEventListener("blur", () => handle.setExternalHover(null), { signal });
    }
    const target = prior?.focus === "frame" && frame.getAttribute("tabindex") !== null ? frame
      : prior?.focus === "toggle" ? toggle
      : prior?.focus === "range" ? host.querySelector('[data-range="' + prior.range + '"]') : null;
    target?.focus({ preventScroll: true });
    if (target === frame && prior.at == null) handle.setExternalHover(null);
  }

  let chart;
  memory.draw = draw;
  draw();
  return {
    dispose() {
      if (!chart) return;
      if (memory.draw === draw) {
        memory.prior = snapshot(slot, chart);
        memory.draw = null;
        const state = memory.selection;
        queueMicrotask(() => {
          if (memory.draw) return;
          state.controller?.abort();
          state.controller = state.pending = null;
          memory.prior = null;
        });
      }
      chart.destroy();
      chart = null;
    },
  };
}

export function renderQuotaHistoryChart(slotEl, ctx) {
  return mount(slotEl, ctx, true);
}

export function renderTokenFlowChart(slotEl, ctx) {
  return mount(slotEl, ctx, false);
}
