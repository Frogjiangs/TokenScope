import {
  expandQuotaCoverage, localQuotaGapReadings, quotaHistoryHasGap, loadQuotaInterruptions, markServiceBreaks,
} from "../../quota-history-coverage.js";
import { googleFamily } from "../../t3-dashboard.js";
import { listedClaudeScope } from "../../quota-figures.js";

const HOUR = 3600000;
// The Google observation store permits two minutes of clock drift.
const googleResetTolerance = 120000;
// Claude's backend pool matcher permits three minutes of reset-timestamp drift.
const claudeResetTolerance = 180000;
const SHARED_ANTHROPIC_SCOPES = new Set(["five_hour", "weekly_all"]);
const quotaVendors = { openai: "OpenAI", anthropic: "Anthropic", google: "Google" };
const vendors = { ...quotaVendors, deepseek: "DeepSeek" };
const accountLabels = { school: "机构", personal: "个人" };
const provider = { an: "anthropic", gg: "google" };
const options = labels => [{ key: "all", label: "全部" },
  ...Object.entries(labels).map(([key, label]) => ({ key, label }))];
const vendorOptions = options(vendors);
const quotaVendorOptions = options(quotaVendors);
const accountOptions = options(accountLabels);
// The longer ranges count Claude as a whole. The buttons stay where they are and say so.
const accountsForAnHour = "只有近 1 小时分账号";
const accountOptionsOff = accountOptions.map(option => option.key === "all" ? option : { ...option, unavailable: accountsForAnHour });
// A span has one name in every chart: hours up to a day, then days.
const spanName = hours => hours > 24 ? hours / 24 + " 天" : hours + " 小时";
const ranges = {
  quota: [1, 7, 14, 30, 90].map(days => ({ key: days + "d", label: spanName(days * 24), days })),
  flow: [["1h", 1, 60], ["6h", 6, 300], ["24h", 24, 900], ["7d", 168, 3600], ["30d", 720, 14400], ["90d", 2160, 43200]]
    .map(([key, hours, bucketSeconds]) => ({ key, label: spanName(hours), range: key, hours, bucketSeconds })),
};
// Appendix B: the one naming rule of V3 for Anthropic pools (cards, pool rows and legends share it).
// A model-scoped weekly pool takes its family's name ("Fable 7 天额度"); opaque keys never reach the page.
const SCOPE_NAMES = new Map([
  ["five_hour", "5 小时额度"], ["weekly_all", "7 天额度"], ["weekly_opus", "Opus 7 天额度"],
  ["weekly_sonnet", "Sonnet 7 天额度"], ["weekly_fable", "Fable 7 天额度"], ["weekly_oauth_apps", "OAuth 应用 7 天额度"],
  ["weekly_cowork", "Cowork 7 天额度"],
]);
const SCOPED_FAMILY = /(opus|fable|sonnet|haiku)/i;

export function poolName(scope, model) {
  if (scope === "weekly_scoped") {
    const family = SCOPED_FAMILY.exec(typeof model === "string" ? model : "")?.[1];
    return family ? family[0].toUpperCase() + family.slice(1).toLowerCase() + " 7 天额度" : "专属 7 天额度";
  }
  return SCOPE_NAMES.get(scope) ?? "其他 7 天额度";
}

// Same-name pools of one account are numbered in pool-key order (" · 2", " · 3"), so a card, a pool row
// and a legend entry always call the same pool by the same name. Returns poolKey → name.
export function poolNames(pools) {
  const groups = new Map();
  const keyed = (Array.isArray(pools) ? pools : []).filter(pool => typeof pool?.poolKey === "string")
    .sort((a, b) => a.poolKey < b.poolKey ? -1 : a.poolKey > b.poolKey ? 1 : 0);
  for (const pool of keyed) {
    const name = poolName(pool.scope, pool.model);
    if (!groups.has(name)) groups.set(name, []);
    groups.get(name).push(pool.poolKey);
  }
  const names = new Map();
  for (const [name, keys] of groups) keys.forEach((key, i) => names.set(key, i ? name + " · " + (i + 1) : name));
  return names;
}

// Native percentages keep one decimal, but a sliver never rounds to a false "0%" or "100%".
export function percentText(n) {
  if (!Number.isFinite(n)) return null;
  if (n > 0 && n < 0.1) return "<0.1%";
  if (n > 99.9 && n < 100) return ">99.9%";
  return Math.round(n * 10) / 10 + "%";
}

const errors = {
  schema: "接口版本不一致，已保留上一包",
  stale: "读数已过有效期",
  request_failed: "本机读取失败 · 等待重试",
  refresh_failed: "刷新失败，保留同代上次有效数据",
  same_seq_mismatch: "同序内容不一致，已保留上一包",
};
const mounted = new WeakMap();
// Every mounted chart on every page. The range is one shared lens: a request started on one page must
// settle all of its consumers, including those mounted after it began (Overview → Anthropic mid-flight).
const consumers = new Set();
const inflight = { quota: null, flow: null };
const toMs = value => typeof value === "number" ? value : Date.parse(value);
const slotName = (ctx, slot) => ctx.accountLabels?.[slot] ?? accountLabels[slot];
const colorFor = key => "var(--v3-" + key + ")";
const shade = (key, i) => i === 0 ? colorFor(key)
  : "color-mix(in srgb, " + colorFor(key) + " " + Math.max(34, 100 - 22 * i) + "%, var(--text))";
// A pool that left the current snapshot keeps its scope from history.
const findPool = (account, poolKey) => account?.pools?.find(row => row.poolKey === poolKey)
  ?? account?.history?.find(row => row.poolKey === poolKey);
const googlePool = (ctx, { pool, scopeKey, poolKey }) => pool
  ?? ctx.panel.googleMeta?.get(JSON.stringify([scopeKey, poolKey]))
  ?? ctx.agObs?.pools?.find(row => row.instanceKey === scopeKey && row.poolKey === poolKey);
// A model family's own weekly pool ("Fable 7 天额度"), as opposed to an account-wide or product pool.
const modelScoped = scope => typeof scope === "string"
  && (scope === "weekly_scoped" || (scope.startsWith("weekly_") && SCOPED_FAMILY.test(scope)));
// Overview keeps Google to its Gemini pools; Antigravity's pool for Claude and GPT models stays on the Google page.
const OTHER_VENDOR_POOL = /claude|gpt|openai/i;
// The limits that no list names (listedClaudeScope) are not drawn either. A pool without a known scope is matched by its key.
const IGNORED_ANTHROPIC_KEY = /cowork|oauth/i;
const READING_TAGS = new Set(["partial", "inactive"]);

function openAiCoveragePoints(points, interruptions) {
  const ordered = (points ?? []).map(p => ({ ...p, time: toMs(p.at) }))
    .filter(p => Number.isFinite(p.time)).sort((a, b) => a.time - b.time);
  const readings = [];
  let afterGap = false;
  for (const p of ordered) {
    if (!Number.isFinite(p.usedPercent)) {
      afterGap = true;
      continue;
    }
    p.breakBefore ||= afterGap || p.gap === "gap";
    readings.push(p);
    afterGap = false;
  }
  const samples = markServiceBreaks(expandQuotaCoverage(readings), interruptions);
  // Keep gap markers in the plot, but never count them as observations.
  let next = 0;
  const plot = samples.length === ordered.length ? samples
    : ordered.map(p => Number.isFinite(p.usedPercent) ? samples[next++] : p);
  return { samples, plot };
}

function inferAnthropicPoolLabel(poolKey) {
  if (typeof poolKey !== "string") return "其他 7 天额度";
  if (/five_hour|5h/i.test(poolKey)) return "5 小时额度";
  if (/oauth/i.test(poolKey)) return "OAuth 应用 7 天额度";
  if (/cowork/i.test(poolKey)) return "Cowork 7 天额度";
  if (/fable/i.test(poolKey)) return "Fable 7 天额度";
  if (/opus/i.test(poolKey)) return "Opus 7 天额度";
  if (/sonnet/i.test(poolKey)) return "Sonnet 7 天额度";
  if (/weekly|all/i.test(poolKey)) return "7 天额度";
  return "其他 7 天额度";
}

function poolStyle(line, ctx, account, names, page, fiveHour) {
  const { provider: key, scopeKey, poolKey } = line;
  const openAiName = poolKey === "primary" || poolKey === "secondary" ? fiveHour ? "5 小时额度" : "7 天额度" : "额度";
  if (key === "openai" && scopeKey === "legacy") return {
    label: "OpenAI · 本机记录（账户未核实） · " + openAiName,
    shortLabel: poolKey === "secondary" ? "本机 7 天·未核" : "本机·未核",
    dash: "2 3",
  };
  if (key === "openai") return {
    label: "OpenAI · " + openAiName,
    shortLabel: poolKey === "secondary" ? "OpenAI 7 天" : "OpenAI",
    dash: poolKey === "secondary" ? "6 4" : undefined,
  };
  // Overview draws every Anthropic and Google line solid and names the vendor first; the provider pages keep
  // the dashes that tell the pools of one account (or one instance) apart.
  const overview = page === "ov";
  if (key === "anthropic") {
    // A pool that left the current snapshot keeps its scope name from history, without a number.
    const pool = findPool(account, poolKey);
    const scope = pool?.scope;
    const poolLabel = names?.get(poolKey) ?? (pool ? poolName(scope, pool.model) : inferAnthropicPoolLabel(poolKey));
    const slot = slotName(ctx, account?.slot);
    const owner = overview ? (slot ? "Anthropic · " + slot : "Anthropic") : slot ?? "Anthropic";
    const shortPool = scope === "weekly_all" ? "7 天"
      : scope === "weekly_oauth_apps" ? "OAuth"
      : scope === "weekly_cowork" ? "Cowork"
      : scope === "five_hour" ? "5 小时"
      : poolLabel.replace(/( 应用)? 7 天额度$/, "").replace(/额度$/, "");
    return {
      label: owner + " · " + poolLabel,
      shortLabel: (slot ? slot + " " : "Anthropic ") + shortPool,
      dash: overview ? undefined
        : scope === "weekly_all" ? "6 4" : typeof scope === "string" && scope.startsWith("weekly_") ? "1 4" : undefined,
    };
  }
  const meta = googlePool(ctx, line);
  const seconds = meta?.windowSeconds;
  const windowLabel = seconds === 604800 ? " · 7 天额度" : seconds === 18000 ? " · 5 小时额度" : "";
  // The names of the cells beside the chart: what T3 only calls "Weekly" is the limit of Gemini where that is proven.
  const gName = googleFamily({ ...meta }, ctx.agObs?.pools?.filter(row => row.instanceKey === scopeKey))
    ?? (meta?.groupName || meta?.poolName || "Gemini 额度");
  const gShort = overview ? "Google"
    : gName.replace(/\s+(models?|session|weekly)$/i, "").replace(/^Claude and GPT$/i, "Claude/GPT").trim()
      + (seconds === 18000 ? " 5 小时" : seconds === 604800 ? " 7 天" : "");
  return {
    label: "Google · " + gName + windowLabel,
    shortLabel: gShort,
    dash: !overview && seconds === 604800 ? "6 4" : undefined,
  };
}

function isFiveHourCadence(points) {
  let prevReset = NaN;
  for (const p of points) {
    const r = toMs(p.resetAt);
    if (!Number.isFinite(r)) continue;
    if (Number.isFinite(prevReset)) {
      const diff = Math.abs(r - prevReset);
      if (diff >= 4 * HOUR && diff <= 6 * HOUR) return true;
    }
    prevReset = r;
  }
  return false;
}

// One test of a 5-hour session pool for every page: its scope, or the reset cadence of a pool whose scope is unknown.
const isFiveHourPool = (pool, points) => pool?.scope === "five_hour" || (!pool?.scope && isFiveHourCadence(points));

// Some Claude model limits are tagged inactive even as their usage rises.
// Shared account pools (5h / 7d all-models) stay active at 0% after a reset
// whenever any active reading exists in the series; scoped pools recover
// earlier inactive 0% readings once active usage or an active 0% follows in
// the same round. Never borrow activity across a reset.
function inactiveSamples(points, shared = false) {
  const off = new Set();
  if (shared && points.some(p => Number.isFinite(p.usedPercent) && (p.gap !== "inactive" || p.usedPercent > 0))) {
    return off;
  }
  const pending = [];
  for (const point of points) {
    if (point.reset) pending.length = 0;
    if (!Number.isFinite(point.usedPercent)) continue;
    if (point.gap === "inactive" && point.usedPercent === 0) {
      off.add(point);
      pending.push(point);
    } else if (point.usedPercent > 0 || point.gap !== "inactive") {
      for (const earlier of pending) off.delete(earlier);
      pending.length = 0;
    }
  }
  return off;
}

function flatGoogleInterval(previous, point, at, resetAt, seconds) {
  if (point.gap !== "gap" || point.reset || point.breakBefore || previous?.usedPercent !== point.usedPercent) return false;
  const from = toMs(previous.at), priorReset = toMs(previous.resetAt);
  if (!(from < at) || at >= priorReset || at >= resetAt) return false;
  if (at < Math.min(priorReset, resetAt) && Math.abs(priorReset - resetAt) <= googleResetTolerance) return true;
  // Before a window starts, Google may omit the deadline or move it
  // forward by exactly one window on every check.
  const span = seconds * 1000;
  return point.usedPercent === 0 && at - from < span
    && (previous.resetAt == null || Math.abs(priorReset - from - span) <= googleResetTolerance)
    && (point.resetAt == null || Math.abs(resetAt - at - span) <= googleResetTolerance);
}

// Google publishes every window of a check at the same instant, without
// thinning individual histories. Number those instants before filtering
// hidden pools. Even a missing percentage confirms the window was present.
function googleCheckOrder(lines) {
  const byInstance = new Map();
  for (const { provider, scopeKey, poolKey, points } of lines) {
    if (provider !== "google" || !scopeKey || !poolKey) continue;
    if (!byInstance.has(scopeKey)) byInstance.set(scopeKey, new Map());
    const checks = byInstance.get(scopeKey);
    for (const point of points ?? []) {
      const at = toMs(point.at);
      if (Number.isFinite(at)) checks.set(at, 0);
    }
  }
  for (const checks of byInstance.values()) {
    let order = 0;
    for (const at of [...checks.keys()].sort((a, b) => a - b)) checks.set(at, ++order);
  }
  return byInstance;
}

function quotaSeries(lines, ctx, page, interruptions) {
  const counts = new Map(), named = new Map(), notes = new Set();
  const rawLines = (Array.isArray(lines) ? lines : []).flat().filter(Boolean);
  const verifiedByPool = new Map();
  const openAiByLine = new Map();
  const googleChecks = page === "an" ? null : googleCheckOrder(rawLines);
  for (const line of rawLines) {
    if (line.provider !== "openai") continue;
    const official = line.poolKey && line.scopeKey && line.scopeKey !== "legacy";
    const history = openAiCoveragePoints(line.points, official ? interruptions : undefined);
    openAiByLine.set(line, history);
    if (!official || !history.samples.length) continue;
    if (!verifiedByPool.has(line.poolKey)) verifiedByPool.set(line.poolKey, []);
    verifiedByPool.get(line.poolKey).push(history.samples);
  }
  // Pool keys are opaque. Prefer the classification that was published
  // with these points, including retired pools absent from the live page.
  const accounts = new Map();
  for (const { provider, scopeKey, poolKey, pool } of rawLines) {
    if (provider !== "anthropic" || !scopeKey || !pool?.slot || !pool.scope) continue;
    if (!accounts.has(scopeKey)) accounts.set(scopeKey, { slot: pool.slot, pools: [] });
    accounts.get(scopeKey).pools.push({ poolKey, scope: pool.scope, model: pool.model });
  }
  if (page === "ov") {
    // Row arrival order is not a display order. Fix it before assigning
    // shades so a fresh packet cannot swap two legends or their colours.
    const order = Object.keys(quotaVendors);
    const sortKey = line => {
      // The OpenAI projection already orders official and local tracks.
      if (line.provider === "openai") return [order.indexOf(line.provider)];
      const account = accounts.get(line.scopeKey) ?? ctx.schemeB?.accounts?.find(a => a?.scopeKey === line.scopeKey);
      const pool = line.provider === "google" ? googlePool(ctx, line) : findPool(account, line.poolKey);
      return [order.indexOf(line.provider), line.scopeKey,
        pool?.scope === "weekly_all" ? 0 : 1, pool?.scope ?? pool?.poolName, line.poolKey];
    };
    const keys = new Map(rawLines.map(line => [line, sortKey(line)]));
    rawLines.sort((a, b) => {
      const x = keys.get(a), y = keys.get(b);
      for (let i = 0; i < x.length; i++) {
        const left = x[i] ?? "", right = y[i] ?? "";
        if (left !== right) return left < right ? -1 : 1;
      }
      return 0;
    });
  }
  const series = [];
  for (const line of rawLines) {
    if (page !== "ov" && line.provider !== provider[page]) continue;
    const { provider: key, scopeKey, poolKey } = line;
    const localOpenAi = key === "openai" && scopeKey === "legacy";
    const verified = localOpenAi && verifiedByPool.get(poolKey);
    const history = openAiByLine.get(line);
    const points = verified
      ? localQuotaGapReadings(verified, history.samples, { includeEarlier: true })
      : history?.plot ?? (Array.isArray(line.points) ? line.points.slice() : []).sort((a, b) => toMs(a.at) - toMs(b.at));
    // W4 sends one keyless, pointless line for a provider without any pool history. It is not a pool:
    // it gets no legend entry and no count, only a caption note.
    if (poolKey == null && !points.length) {
      notes.add((vendors[key] ?? "来源") + " 还没有额度历史");
      continue;
    }
    // Skip dead historical pools with zero observed readings so the legend stays clean.
    if (!points.some(p => Number.isFinite(p.usedPercent))) continue;
    const account = key === "anthropic" && scopeKey != null
      ? accounts.get(scopeKey) ?? ctx.schemeB?.accounts?.find(row => row?.scopeKey === scopeKey) ?? null : null;
    if (account && !named.has(account)) named.set(account, poolNames(account.pools));
    const pool = findPool(account, poolKey);
    if (key === "anthropic") {
      if (!listedClaudeScope(null, pool?.scope)
        || (!pool?.scope && typeof poolKey === "string" && IGNORED_ANTHROPIC_KEY.test(poolKey))) continue;
      // Organization's only real limit is its 5-hour pool: its weekly pools always read 100%, so they leave every page.
      // Overview drops 5-hour pools as well, so no Organization line reaches it.
      if (account?.slot === "school" && !isFiveHourPool(pool, points)) continue;
    }
    const inactive = key === "anthropic" ? inactiveSamples(points, SHARED_ANTHROPIC_SCOPES.has(pool?.scope)) : null;
    const seconds = (key === "google" ? googlePool(ctx, line) : line.pool)?.windowSeconds;
    const fiveHour = seconds != null ? seconds === 18000 : isFiveHourPool(pool, points);
    if (page === "ov") {
      // Exclude all 5-hour short-window pools from Overview quota history (user preference: keep weekly pools clean and legible).
      if (key === "anthropic") {
        if (isFiveHourPool(pool, points)) continue;
      } else if (key === "google") {
        const meta = googlePool(ctx, line);
        if (meta?.windowSeconds === 18000 || (meta?.windowSeconds == null && isFiveHourCadence(points))) continue;
        if ([meta?.groupName, meta?.poolName].some(name => typeof name === "string" && OTHER_VENDOR_POOL.test(name))) continue;
      }
      // An inactive pool that never left 0% in this range stays on its provider page only.
      if (inactive?.size && points.every(p => !Number.isFinite(p.usedPercent) || inactive.has(p))) continue;
    }
    // On Overview the main line matches the vendor button. On the account
    // page the buttons select accounts, and dashes distinguish their pools.
    const own = account?.slot === "school" || account?.slot === "personal";
    const hue = !own ? key : page === "ov" ? modelScoped(pool?.scope) ? "pool-scoped" : "anthropic" : "acct-" + account.slot;
    const i = own && page !== "ov" ? 0 : counts.get(hue) || 0;
    if (!localOpenAi) counts.set(hue, i + 1);
    const checks = key === "google" && poolKey ? googleChecks.get(scopeKey) : null;
    let lastCheck = 0, skippedCheck = false;
    let lastObserved = null, lastUsed = null, lastReset = NaN, afterGap = false;
    const mapped = points.map((p, index) => {
      const at = history ? p.time : toMs(p.at);
      const isInactive = inactive?.has(p);
      const observed = Number.isFinite(p.usedPercent) && !isInactive;
      const remaining = observed ? 100 - p.usedPercent : null;
      const isGap = !observed;
      // A skipped check means this pool was absent. Carry that break to
      // its first real reading even if it returns without a percentage.
      if (checks && Number.isFinite(at)) {
        const check = checks.get(at);
        if (lastCheck && check > lastCheck + 1) skippedCheck = true;
        lastCheck = check;
      }
      const absentBefore = skippedCheck && observed;
      if (absentBefore) skippedCheck = false;
      // Google labels even two identical idle readings a gap when the
      // window hasn't started. Show that the endpoints agree, without
      // crossing a reset, an explicit interruption or a conflicting point.
      const previous = points[index - 1];
      const resetAt = toMs(p.resetAt);
      const flat = key === "google" && observed && !absentBefore && flatGoogleInterval(previous, p, at, resetAt, seconds);
      const sameClaudeCycle = (!Number.isFinite(lastReset) && !Number.isFinite(resetAt))
        || (Number.isFinite(lastReset) && Number.isFinite(resetAt)
          && Math.abs(lastReset - resetAt) <= claudeResetTolerance
          && at < Math.min(lastReset, resetAt));
      const claudePauseGap = key === "anthropic" && observed && lastObserved != null
        && !p.reset && at - lastObserved > HOUR
        && (p.usedPercent !== lastUsed || !sameClaudeCycle);
      const breakBefore = Boolean(absentBefore || afterGap || p.breakBefore || claudePauseGap
        || (!flat && p.gap != null && p.gap !== "reset" && !READING_TAGS.has(p.gap))
        || (key === "openai" && lastObserved != null && quotaHistoryHasGap(lastObserved, at, p.continuousSince)));
      afterGap = isGap;
      if (!isGap) {
        lastObserved = at;
        lastUsed = p.usedPercent;
        lastReset = resetAt;
      }
      return { at, remainingPercent: remaining, resetAt, isGap, isReset: Boolean(p.reset && !localOpenAi),
        ...(absentBefore ? { absentBefore: true } : {}),
        ...(p.gap === "conflict" ? { conflict: true } : {}),
        ...(flat ? { flatBefore: true } : {}),
        ...(isInactive ? { isInactive: true } : {}), breakBefore: breakBefore || Boolean(p.reset && localOpenAi) };
    });
    const historyOnly = lastCheck > 0 && lastCheck < checks.size;
    const style = poolStyle(line, ctx, account, named.get(account), page, fiveHour);
    if (historyOnly) {
      style.label += " · 以前的记录";
      style.shortLabel += "·以前";
    }
    series.push({
      id: JSON.stringify([key, scopeKey, poolKey]),
      provider: page === "an" ? account?.slot ?? key : key,
      ...style,
      historyOnly,
      ...(key === "google" ? { resetToleranceMs: googleResetTolerance } : {}),
      ...(key === "anthropic" ? { resetToleranceMs: claudeResetTolerance } : {}),
      color: localOpenAi ? "var(--accent-2)" : shade(hue, i),
      localObservations: localOpenAi,
      fiveHour,
      points: mapped,
    });
  }
  // Disambiguate identities, never merge observations by display name.
  // Keep the provider's ordering but assign suffixes and colours by identity.
  const labels = new Map(), shorts = new Map(), colors = new Map();
  // Which record it is, by its days: a former one always, a local one if there are several.
  const day = new Intl.DateTimeFormat("en-US", { timeZone: ctx.tz, month: "2-digit", day: "2-digit" });
  const days = line => {
    const read = line.points.filter(p => !p.isGap && Number.isFinite(p.at));
    return read.length ? " " + [...new Set([day.format(read[0].at), day.format(read.at(-1).at)])].join("–") : "";
  };
  const names = series.map(line => line.label);
  const dated = new Map(series.map(line => [line, line.historyOnly
    || line.localObservations && names.indexOf(line.label) !== names.lastIndexOf(line.label) ? days(line) : ""]));
  const numbered = (map, name) => {
    const n = (map.get(name) || 0) + 1;
    map.set(name, n);
    return n === 1 ? name : name + " · " + n;
  };
  for (const line of [...series].sort((a, b) => a.id < b.id ? -1 : a.id > b.id ? 1 : 0)) {
    line.label = numbered(labels, line.label + dated.get(line));
    line.shortLabel = numbered(shorts, line.shortLabel);
    if (line.provider !== "google") continue;
    if (page === "gg") line.legendLabel = line.shortLabel.replace("·以前", " · 以前的记录" + dated.get(line));
    const other = OTHER_VENDOR_POOL.test(line.label);
    const base = other ? (line.fiveHour ? "var(--model-7)" : "var(--v3-pool-scoped)")
      : (line.fiveHour ? "var(--v3-acct-personal)" : "var(--v3-google)");
    const rank = colors.get(base + line.historyOnly) || 0;
    colors.set(base + line.historyOnly, rank + 1);
    const weight = (line.historyOnly ? 62 : 100) / (1 + .24 * rank);
    line.color = weight === 100 ? base : "color-mix(in srgb, " + base + " " + weight.toFixed(1) + "%, var(--text))";
  }
  // Put current, verified pools first. Historical and local-only readings
  // remain accessible on the same time axis and in the legend.
  const priority = line => line.localObservations ? 2 : line.historyOnly ? 1 : 0;
  series.sort((a, b) => priority(a) - priority(b));
  return { series, notes: [...notes] };
}

function flowSeries(data, ctx, page, opt, filter) {
  const accountFlow = page === "an" && opt.key === "1h";
  const source = page === "ov" || accountFlow ? filter : provider[page];
  const rows = accountFlow
    ? (ctx.schemeB?.accounts ?? []).map(({ slot, scopeKey, flow }) => ({ provider: slot, scopeKey, bucketSeconds: 60, buckets: flow }))
    : data.filter(row => page === "ov" || row.provider === provider[page]);
  const notes = [], series = [];
  let through;
  if (page === "an" && !accountFlow) notes.push(accountsForAnHour);
  for (const { provider: key, scopeKey, bucketSeconds, buckets } of rows) {
    const label = accountFlow ? slotName(ctx, key) : page === "an" ? "Anthropic 合计" : vendors[key];
    if (bucketSeconds !== opt.bucketSeconds && bucketSeconds !== 3600) {
      notes.push(label + " 粒度 " + bucketSeconds + " 秒与请求 " + opt.bucketSeconds + " 秒不符，未绘制");
      continue;
    }
    if (key === source) through = buckets.at(-1)?.to;
    series.push({
      id: accountFlow ? scopeKey : key, provider: key, label, color: colorFor(accountFlow ? "acct-" + key : key), bucketSeconds,
      granularity: bucketSeconds === 3600 && opt.bucketSeconds < 3600 ? "hour" : "line",
      points: buckets.map(({ from, to, exact, gap }) => {
        const isGap = !Number.isSafeInteger(exact) || exact < 0 || (exact === 0 && gap != null && gap !== "partial");
        return { at: toMs(from), to: toMs(to), totalTokens: isGap ? null : exact, isGap, partial: !isGap && gap != null };
      }),
    });
  }
  // A retained line can end before the shared axis. Only the combined view uses the range header.
  return { series, notes, cutoffMs: source === "all" ? undefined : toMs(through) };
}

function writeText(el, value) {
  if (el.textContent !== value) el.textContent = value;
}

function showRange(record, key) {
  for (const pill of record.host.querySelectorAll("button[data-range]")) {
    const selected = pill.dataset.range === key;
    pill.classList.toggle("active", selected);
    if (pill.getAttribute("aria-pressed") !== String(selected)) pill.setAttribute("aria-pressed", selected);
  }
}

function syncPoolRows(root, key) {
  for (const [slot, id] of [["school", "#an-r1a"], ["personal", "#an-r1b"]]) {
    const pillar = root.querySelector(id);
    for (const row of pillar?.querySelectorAll(".v3-pool-row") ?? []) row.setAttribute("aria-pressed", key === slot);
  }
}

function selectFilter(rec, { key }) {
  const { ctx, kind, page, slotEl } = rec;
  // The shared engine has already redrawn the current chart.
  rec.drawnFilter = key;
  if (page === "ov") {
    ctx.setFilter(kind, key);
    return;
  }
  slotEl.dataset.v3Filter = key;
  update(rec);
  const root = slotEl.closest("#anthropic-view");
  if (!root) return;
  syncPoolRows(root, key);
  const peer = root.querySelector(kind === "quota" ? "#an-r2b" : "#an-r2a");
  if (peer) {
    peer.dataset.v3Filter = key;
    const other = mounted.get(peer);
    if (other && !other.disposing) update(other);
  }
}

function rangeKey({ ctx, kind }) {
  return kind === "quota" ? ctx.rangeState.quotaDays + "d" : ctx.rangeState.flowKey;
}

function chooseRange(rec, opt) {
  const { ctx, kind } = rec;
  const pending = inflight[kind] = { key: opt.key };
  showRange(rec, opt.key);
  writeText(rec.status, "读取中…");
  const request = kind === "quota" ? ctx.setQuotaRange(opt.days)
    : ctx.setFlowRange(opt.key, opt.range, opt.bucketSeconds);
  return Promise.resolve(request).finally(() => {
    // A newer selection owns the controls now; this settlement changes nothing.
    if (inflight[kind] !== pending) return;
    inflight[kind] = null;
    // The loader repaints Overview only. Provider pages have no range subscription, so settle every
    // mounted consumer of this range there (whichever page started it), and restore its pressed state.
    for (const other of [...consumers]) {
      if (other.kind === kind && other.page !== "ov" && !other.disposing) update(other);
    }
  });
}

function update(rec) {
  const { ctx, slotEl, host, kind, page } = rec;
  const { rangeState: state } = ctx;
  const quota = kind === "quota";
  const opt = ranges[kind].find(option => option.key === rangeKey(rec)) ?? ranges[kind][0];
  const loading = state[kind + "Loading"];
  // While the shared range is loading, every consumer shows the requested range as pressed.
  const selected = (loading && inflight[kind]?.key) || opt.key;
  const error = state[kind + "Error"];

  const aggregate = page === "an" && !quota && opt.key !== "1h";
  const filterOptions = page === "ov" ? (quota ? quotaVendorOptions : vendorOptions)
    : page === "an" ? aggregate ? accountOptionsOff : accountOptions : [];
  const preferred = page === "ov" ? ctx.filterState[kind + "Provider"] : aggregate ? "all" : slotEl.dataset.v3Filter;
  const filter = filterOptions.find(option => option.key === preferred)?.key ?? "all";

  // A range request normally changes only controls/status. An account can
  // withdraw its lines while the replacement range is still loading.
  const data = state[kind + "Data"];
  const identity = quota ? data : page === "an" && !aggregate
    ? JSON.stringify((ctx.schemeB?.accounts ?? []).map(({ slot, scopeKey }) => [slot, scopeKey])) : null;
  if (loading && rec.chart && rec.drawnFilter === filter && rec.drawnData === identity) {
    host.removeAttribute("data-quiet");
    writeText(rec.status, "读取中…");
    showRange(rec, selected);
    return;
  }

  const header = page === "an" && !quota && !aggregate ? ctx.schemeB?.header
    : state[kind + "Header"];
  const endMs = toMs(header?.asOf ?? ctx.panel.header?.asOf);
  let startMs = endMs - (quota ? opt.days * 24 : opt.hours) * HOUR;
  // Only old cached packets lack pool identity. Never hold back already-ready
  // curves just because OpenAI's local sampling-coverage read is still in flight;
  // render immediately and apply OpenAI outage breaks in place once it resolves.
  const pending = ctx.panel.pendingQuotaSources ?? [];
  const awaitingCoverage = Boolean(quota && page === "ov" && rec.loadingCoverage
    && data?.some(line => line?.points?.length && line.provider === "openai"
      && (filter === "all" || filter === "openai")));
  const preparing = quota && page === "ov" && (
    (!header && !data?.length && pending.length > 0) ||
    (header?.refreshPending && !data?.some(line => line?.points?.length)) ||
    data?.some(line => line?.points?.length && (filter === "all" || filter === line.provider)
      && !line.pool && pending.includes(line.provider)));
  const { series, notes, cutoffMs = endMs } = preparing ? { series: [], notes: [] }
    : quota ? quotaSeries(data, ctx, page, rec.interruptions) : flowSeries(data, ctx, page, opt, filter);
  if (awaitingCoverage && !preparing) notes.push("正在核对停机记录");
  // Points stand on whole minutes, quarters and hours. The range begins with the one that holds its start.
  // Curves kept from an earlier version stand anywhere, and are cut where they always were.
  const width = opt.bucketSeconds * 1000;
  if (!quota && series.every(line => !(line.points[0]?.at % width))) startMs = Math.floor(startMs / width) * width;
  let status = "尚无观测快照";
  if (loading) status = "读取中…";
  else if (error) status = errors[error] ?? "读取失败 · 等待重试";
  else if (Number.isFinite(cutoffMs)) {
    const clock = new Intl.DateTimeFormat("zh-CN", { timeZone: ctx.tz, month: "2-digit", day: "2-digit",
      hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
    status = "截至\u00a0" + clock.format(cutoffMs).replace(/\s+/g, "\u00a0");
  }
  writeText(rec.status, status);
  const signature = preparing ? "preparing:" + selected : JSON.stringify([opt.key, ctx.tz, startMs, endMs, series]);
  if (!rec.chart || rec.signature !== signature || rec.drawnFilter !== filter) {
    const opts = {
      chartId: "v3-" + page + "-" + kind, series, startMs, endMs, adaptiveY: true,
      explainQuotaGaps: quota,
      ...(quota ? { emptyText: preparing ? "正在核对额度历史" : "当前时间范围暂无额度历史观测" } : {}),
      timezone: ctx.tz, syncBus: null, readoutEl: rec.readout, legendEl: rec.legend,
      rangeOptions: ranges[kind], activeRangeKey: selected, onRangeChange: choice => chooseRange(rec, choice),
      filterOptions, activeFilterKey: filter, onFilterChange: choice => selectFilter(rec, choice),
    };
    if (rec.chart && typeof rec.chart.update === "function") {
      // Update in-place so control <button> nodes stay alive during rapid switching (zero dropped clicks).
      rec.chart.update(opts);
    } else {
      const active = slotEl.ownerDocument.activeElement;
      const focused = host.contains(active) ? active : null;
      const focus = focused?.dataset.filter ? ["filter", focused.dataset.filter]
        : focused?.dataset.range ? ["range", focused.dataset.range] : null;
      rec.chart?.destroy();
      rec.chart = quota ? ctx.charts.renderMultiQuotaChart(host, opts) : ctx.charts.renderMultiTokenFlowChart(host, opts);
      if (focus) host.querySelector("button[data-" + focus[0] + '="' + focus[1] + '"]')?.focus({ preventScroll: true });
    }
    if (page === "an" && filterOptions.length) {
      host.querySelector("button[data-filter]")?.parentElement.setAttribute("aria-label", "账户");
    }
    rec.signature = signature;
    rec.drawnFilter = filter;
  } else {
    showRange(rec, selected);
  }
  rec.drawnData = identity;
  if (preparing) {
    writeText(rec.status, "读取中…");
    writeText(rec.caption, "正在匹配额度与重置记录");
    return;
  }
  const span = "近 " + spanName(quota ? opt.days * 24 : opt.hours);
  if (!quota) writeText(rec.heading, span + " Token 流");
  else if (page === "an") writeText(rec.heading, span + "额度历史");
  const fmtBucket = sec => sec > 3600 && sec % 3600 === 0 ? (sec / 3600) + " 小时" : (sec / 60) + " 分钟";
  const bucketLabels = [...new Set(series.map(line => line.bucketSeconds))].sort((a, b) => a - b).map(fmtBucket);
  const flowUnits = bucketLabels.length ? "每点 " + bucketLabels.join(" / ") : "按来源的时间间隔";
  let caption;
  if (quota) {
    // The plot and caption refer to the same selection. An unverified
    // local track can supplement samples, but never double-count a reset.
    const shown = series.filter(line => filter === "all" || line.provider === filter);
    let samples = 0;
    const resets = new Map();
    for (const line of shown) {
      let count = 0;
      for (const p of line.points) {
        if (!(p.at >= startMs && p.at <= endMs)) continue;
        if (!p.isGap) samples++;
        if (p.isReset) count++;
      }
      if (!line.localObservations) {
        const prior = resets.get(line.fiveHour);
        resets.set(line.fiveHour, prior === undefined ? count : prior + count);
      }
    }
    caption = [span, shown.length + " 条线", samples + " 次读数",
      ...[["7 天额度", false], ["5 小时额度", true]].filter(([, key]) => resets.has(key))
        .map(([name, key]) => name + "重置 " + resets.get(key) + " 次")].join(" · ");
  } else {
    const activeSeries = filter === "all" ? series : series.filter(line => line.provider === filter);
    const fine = activeSeries.filter(line => line.bucketSeconds === opt.bucketSeconds);
    const sampleBuckets = (fine[0] ?? activeSeries[0])?.points ?? [];
    // A minute with activity in either account counts once. Keep coarse
    // series separate from minute positions rather than subdividing them.
    const counted = fine.length ? fine : activeSeries;
    const observed = new Set(), active = new Set();
    for (const line of counted) for (const point of line.points) {
      observed.add(point.at);
      if (!point.isGap && point.totalTokens > 0) active.add(point.at);
    }
    const stats = sampleBuckets.length
      ? " · " + observed.size + " 个点（" + active.size + " 个有用量）"
      : "";
    caption = flowUnits + stats;
    const quiet = page !== "ov" && !loading && !error && !header?.refreshPending && header?.refreshState !== "failed"
      && !(page === "an" && !aggregate && filter === "all" && activeSeries.length < 2)
      && activeSeries.length > 0 && activeSeries.every(line => {
        const width = line.bucketSeconds * 1000;
        const last = line.points.at(-1)?.at;
        return last < endMs && last + width >= endMs
          && line.points.every((point, i) => !point.isGap && !point.partial && point.totalTokens === 0
            && Number.isFinite(point.at) && (i === 0
              ? Math.abs(point.at - startMs) < width : point.at - line.points[i-1].at === width));
      });
    if (quiet) {
      caption = "本时段用量 0 Token · " + flowUnits;
      host.setAttribute("data-quiet", "本时段用量 0 Token");
    } else host.removeAttribute("data-quiet");
    const partial = activeSeries.reduce((sum, line) => sum + line.points.filter(p => p.partial).length, 0);
    if (partial) notes.push(partial + " 个点只记到一部分，画的是已记到的量");
    // A curve kept from before still ends with the point that was running when it was read.
    if (activeSeries.some(line => {
      const last = line.points.at(-1);
      return last && !last.isGap && last.to < last.at + line.bucketSeconds * 1000;
    })) notes.push("最后一点还没过完");
  }
  writeText(rec.caption, [caption, ...notes].join(" · "));
}

function mount(slotEl, ctx, kind) {
  let rec = mounted.get(slotEl);
  if (!rec) {
    const head = slotEl.querySelector(".card-head");
    if (!head.querySelector("[data-v3-chart-status]")) {
      head.insertAdjacentHTML("beforeend", '<span class="source-badge" data-v3-chart-status role="status"></span>');
    }
    rec = {
      slotEl, kind, page: slotEl.id.slice(0, 2), generation: 0,
      host: slotEl.querySelector(".glance-plot"), status: head.querySelector("[data-v3-chart-status]"),
      heading: head.querySelector("h2"), caption: slotEl.querySelector(".glance-caption"),
      readout: slotEl.querySelector(".plot-readout"), legend: slotEl.querySelector(".chart-legend"),
    };
    mounted.set(slotEl, rec);
    if (kind === "quota" && rec.page === "ov" && typeof ctx.api === "function") {
      rec.loadingCoverage = true;
      void loadQuotaInterruptions(ctx.api, slotEl.ownerDocument).then(gaps => {
        rec.loadingCoverage = false;
        rec.interruptions = gaps;
        if (!rec.disposing && mounted.get(slotEl) === rec) update(rec);
      });
    }
  }
  consumers.add(rec);
  rec.ctx = ctx;
  rec.disposing = false;
  const generation = ++rec.generation;
  update(rec);
  return {
    dispose() {
      if (rec.generation !== generation || rec.disposing) return;
      rec.disposing = true;
      queueMicrotask(() => {
        if (!rec.disposing || rec.generation !== generation) return;
        rec.chart.destroy();
        rec.host.removeAttribute("data-quiet");
        writeText(rec.status, "");
        mounted.delete(slotEl);
        consumers.delete(rec);
      });
    },
  };
}

export function renderQuotaHistoryChart(slotEl, ctx) {
  return mount(slotEl, ctx, "quota");
}

export function renderTokenFlowChart(slotEl, ctx) {
  return mount(slotEl, ctx, "flow");
}
