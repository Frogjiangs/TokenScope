// Capacity and the selected history sample come only from the versioned
// quota payload. Ledger usage and actual charges stay separate.
import { known, formatTokens, formatUsd, modelSeries, number, reasonText } from "./t3-dashboard.js";
import { codexLimit, leftText, pageFigures, quotaWords } from "./quota-figures.js";
import { tierLabel, basisLabel, priceTierLabel, formatRoundUsdInterval, formatForecastUsd, unavailableReasonLabel,
  formatExclusiveNotice, formatDualWindowNotice } from "./unified-forecast.js";

const html = value => String(value ?? "").replaceAll("&", "&amp;").replaceAll("<", "&lt;")
  .replaceAll(">", "&gt;").replaceAll('"', "&quot;").replaceAll("'", "&#39;");
const text = value => typeof value === "string" && value.trim() !== "";
const nonnegative = value => known(value) && value >= 0;
export const capacityPercent = value => nonnegative(value) && value <= 100;
export const shownPercent = value => !capacityPercent(value) ? "未报告"
  : value > 0 && value < 1e-6 ? "<0.000001%" : value.toLocaleString("zh-CN", { maximumFractionDigits: 6 }) + "%";

const range = value => value === null || (nonnegative(value?.low)
  && (value.high === null || (nonnegative(value.high) && value.high >= value.low)));

const priceKinds = {input:"新输入",cached:"缓存输入",output:"输出"};
const comparisonTariffs = {input:"新输入等值",cached:"缓存输入等值",output:"输出等值",all:"全部费率范围"};
const historyParts = {uncachedInputTokens:"非缓存输入",cachedInputTokens:"缓存输入",outputTokens:"输出"};
const wholeTokens = value => Number.isSafeInteger(value) && value >= 0;
const mixRange = bounds => wholeTokens(bounds?.value) && wholeTokens(bounds.low) && bounds.low <= bounds.value
  && (bounds.high === null || (wholeTokens(bounds.high) && bounds.high >= bounds.value));

function validHistoryMix(mix) {
  if (!mix || !wholeTokens(mix.totalTokens) || !mix.totalTokens
    || !wholeTokens(mix.calls) || !mix.calls || !nonnegative(mix.unitsPerMillion) || !mix.unitsPerMillion
    || !text(mix.from) || !text(mix.through) || !(Date.parse(mix.from) <= Date.parse(mix.through))
    || !mixRange(mix.fullTokens) || !mixRange(mix.remainingTokens)) return false;
  const counts = Object.keys(historyParts).map(key => mix[key]);
  return counts.every(wholeTokens) && counts.reduce((sum,count)=>sum+count,0) === mix.totalTokens;
}

const meteredPhases = new Set(["active", "exhausted", "credits"]);
const meteredPayloadLifetime = 60000;
const meteredReadingLifetime = 15 * 60000;
const pointBounds = value => ({ value, low: value, high: value });
const tenths = value => Math.round(Number((value * 10).toPrecision(12)));

function meteredWindow(data, past, now = Date.now()) {
  if (past) return null;
  const win = data?.window;
  if (!win || win.windowName !== "primary" || win.limitId !== "codex" || win.windowMinutes !== 10080
    || !win.windowKey || win.accountKeySource !== "codex_account_id"
    || !text(win.accountKey) || win.accountKey === "local" || win.hasConflict
    || win.freshness?.state !== "fresh" || !meteredPhases.has(win.phase)
    || !capacityPercent(win.remainingPercent)) return null;
  const generatedAt = Date.parse(data.generatedAt);
  const observedAt = Date.parse(win.observedAt);
  const resetsAt = Date.parse(win.resetsAt);
  if (!known(generatedAt) || !known(observedAt) || !known(resetsAt)
    || observedAt > generatedAt || generatedAt > now
    || (!data.verifiedPreview && now - generatedAt >= meteredPayloadLifetime)
    || now - observedAt >= meteredReadingLifetime || resetsAt <= now) return null;
  return win;
}

function validMetered(metered, win) {
  if (!metered || typeof metered !== "object" || !win) return false;
  const { fullTokens, remainingTokens, remainingPercent, apiRefRoundUsd, usdPerMillion } = metered;
  return Number.isSafeInteger(fullTokens) && fullTokens > 0
    && Number.isSafeInteger(remainingTokens) && remainingTokens >= 0 && remainingTokens <= fullTokens
    && capacityPercent(remainingPercent) && capacityPercent(win.remainingPercent)
    && tenths(remainingPercent) === tenths(win.remainingPercent)
    && Math.abs(remainingTokens - fullTokens * remainingPercent / 100) <= 1
    && known(apiRefRoundUsd) && apiRefRoundUsd > 0
    && known(usdPerMillion) && usdPerMillion > 0;
}

// Only this explicit source identifies the same key space at both endpoints.
export function verifiedAccount(win) {
  return win?.accountKeySource === "codex_account_id" && win.accountKey && win.accountKey !== "local" && !win.hasConflict
    ? win.accountKey : null;
}

export function sameQuotaSlot(a, b) {
  return a.windowName === b.windowName
    && (!a.windowMinutes || !b.windowMinutes || a.windowMinutes === b.windowMinutes)
    && (a.limitId || "codex") === (b.limitId || "codex");
}

// The meter sometimes reports two different reset seconds for the same
// active window. Accept only the exact alternative certified in this reply.
export function previewResetMatches(lead, data, now = Date.now()) {
  const w = data?.window;
  const current = Date.parse(lead?.resetsAt), canonical = Date.parse(w?.resetsAt);
  if (!(current > now && canonical > now)) return false;
  if (current === canonical) return true;
  return current % 1000 === 0 && Date.parse(data.matchedResetAt) === current &&
    data.verifiedPeerAt == null && ["codex_jsonl","codex_app_server_v2"].includes(lead.source) &&
    !!verifiedAccount(lead) && verifiedAccount(lead) === verifiedAccount(w) &&
    sameQuotaSlot(w,lead) && w.windowMinutes > 0 && w.windowMinutes === lead.windowMinutes &&
    w.plan === lead.planType && !!w.plan && capacityPercent(lead.usedPercent) &&
    w.usedPercent === lead.usedPercent && w.freshness?.state === "fresh";
}

// The fast live response may carry the last verified capacity for its
// exact account and pool. It can supply a newer model display, never
// populate spend evidence or advance the time of a full forecast.
export function previewCapacity(live, now = Date.now()) {
  const data = live?.preview;
  const w = data?.window, lead = live?.lead;
  if (!w || !lead || !verifiedAccount(w) || !sameQuotaSlot(w, lead) || w.plan !== lead.planType ||
      w.hasConflict || lead.hasConflict || lead.isLastGood || lead.isStale || w.freshness?.state !== "fresh" ||
      !capacityPercent(live.remainingPercent) || w.remainingPercent !== live.remainingPercent ||
      (lead.usedPercent != null && (!capacityPercent(lead.usedPercent) ||
        Math.abs(100 - lead.usedPercent - live.remainingPercent) > 1e-9))) return null;
  const observed = Date.parse(lead.observedAt), generated = Date.parse(data.generatedAt);
  const measured = Date.parse(w.observedAt), reset = Date.parse(lead.resetsAt);
  if (!(previewResetMatches(lead,data,now) && measured <= generated && generated <= now &&
        observed <= now && now - observed < meteredReadingLifetime && now - measured < meteredReadingLifetime)) return null;
  const peerAt = Date.parse(data.verifiedPeerAt);
  const independent = ["codex_app_server_v2", "codex_jsonl"].includes(lead.source) &&
    !lead.accountKey && !lead.accountKeySource && peerAt > now - meteredReadingLifetime && peerAt <= observed;
  if (!independent && verifiedAccount(w) !== verifiedAccount(lead)) return null;
  const preview = { schemaVersion: 2, provider: "codex", verifiedPreview: true,
    generatedAt: data.generatedAt, capacity: data.capacity, window: w, windows: [w] };
  if (reset !== Date.parse(w.resetsAt)) {
    preview.matchedResetAt = data.matchedResetAt;
    preview.diagnostics = { rawResetSeconds:[reset / 1000] };
  }
  return capacityPayloadProblem(preview) ? null : preview;
}

// Only the live packet can speak for ledger coverage. A saved conversion cannot.
export function offLedgerNote(live, figure, now = Date.now()) {
  if (live?.preview?.possibleOffLedger !== true || !verifiedAccount(live.lead) || live.lead.waiting ||
      figure?.provider !== "openai" || figure.minutes !== 10080 || figure.state !== "current" || figure.hold ||
      figure.left !== live.remainingPercent || Date.parse(figure.resetsAt) !== Date.parse(live.lead.resetsAt)) return "";
  const win = meteredWindow(previewCapacity(live, now), false, now);
  return win?.phase === "active" ? "这段时间的额度消耗高于本机记录，差额可能来自网页版 ChatGPT 或其他设备。" : "";
}

// A foreground flush can publish a recent percentage before the independent
// collector has committed its account evidence. An event may be older than
// the flush that published it. Keep the normal lifetime, not an arrival guess.
export function awaitingRolloutReceipt(live, now = Date.now()) {
  const lead = live?.lead;
  const age = now - Date.parse(lead?.observedAt);
  return !live?.preview && lead?.source === "codex_jsonl" && !lead.accountKey && !lead.accountKeySource &&
    !lead.isStale && !lead.isLastGood && !lead.hasConflict && age >= 0 && age < meteredReadingLifetime &&
    ["primary", "secondary"].includes(lead.windowName) && (lead.limitId || "codex") === "codex" &&
    Number.isSafeInteger(lead.windowMinutes) && lead.windowMinutes > 0 && Date.parse(lead.resetsAt) > now &&
    capacityPercent(lead.usedPercent) && capacityPercent(live.remainingPercent) &&
    Math.abs(100 - lead.usedPercent - live.remainingPercent) <= 1e-9;
}

const sameRollout = (a, b) => ["source", "observedAt", "fetchedAt", "resetsAt", "usedPercent", "planType",
  "windowName", "windowMinutes", "limitId", "windowKey", "provenance"].every(field => a[field] === b[field]);

export function samePendingRollout(initial, current, now = Date.now()) {
  return awaitingRolloutReceipt(current, now) && awaitingRolloutReceipt(initial, now) &&
    (current === initial || (Number.isFinite(Date.parse(initial.snapshotAt)) &&
      initial.snapshotAt === current.snapshotAt && sameRollout(initial.lead, current.lead)));
}

export function confirmedRolloutPreview(initial, response, now = Date.now()) {
  const lead = response?.lead;
  if (!awaitingRolloutReceipt(initial, now) || !verifiedAccount(lead)) return null;
  // Compare original timestamps without rounding. The new reply must stand
  // on its own. Never graft an identity onto the old reading or its siblings.
  if (!sameRollout(initial.lead, lead)) return null;
  const fresh = { lead, preview:response.preview, remainingPercent:100 - lead.usedPercent };
  return previewCapacity(fresh, now) ? fresh : null;
}

// The dashboard and the detail view must display the same server-calculated
// token counts. Only the currency labels are derived here.
export function liveMeteredQuote(live, now = Date.now()) {
  const data = previewCapacity(live, now);
  const w = meteredWindow(data, false, now);
  if (!w || live.lead.windowMinutes !== w.windowMinutes) return null;
  const models = [];
  for (const { modelId, metered } of data.capacity.models) {
    if (!validMetered(metered, w)) continue;
    const { fullTokens: roundTokens, remainingTokens: leftTokens, apiRefRoundUsd, remainingPercent, note, weightRatio } = metered;
    models.push({ modelId, roundTokens, leftTokens, apiRefRoundUsd, apiRefLeftUsd: apiRefRoundUsd * remainingPercent / 100,
      ...(note && { note }), ...(known(weightRatio) && { weightRatio }) });
  }
  const astra = models.find(m => m.modelId === "gpt-6.3-astra");
  const sol = models.find(m => m.modelId === "gpt-6.2-sol");
  const main = astra ?? sol;
  if (!main) return null;
  return { models, apiRefRoundUsd: main.apiRefRoundUsd, apiRefLeftUsd: main.apiRefLeftUsd };
}

function validCapacity(capacity) {
  const ids = new Set();
  return capacity?.version === 1 && text(capacity.basisText) && Array.isArray(capacity.models)
    && capacity.models.every(row => {
      if (!text(row?.modelId) || ids.has(row.modelId) || !text(row.basisText)
        || !range(row.fullTokens) || !range(row.remainingTokens)) return false;
      if (row.byPrice != null && !Object.keys(priceKinds).every(key => {
        const unit = row.byPrice[key];
        return nonnegative(unit?.unitsPerMillion) && unit.unitsPerMillion > 0
          && unit.fullTokens && range(unit.fullTokens) && unit.remainingTokens && range(unit.remainingTokens);
      })) return false;
      ids.add(row.modelId);
      return true;
    });
}

export function capacityPayloadProblem(data) {
  if (data?.schemaVersion !== 2 || data.provider !== "codex" || data.capacity?.version !== 1) {
    return "接口未返回新版可用容量（v1）";
  }
  const { capacity, window: win, windows, binding } = data;
  if (!known(Date.parse(data.generatedAt)) || !validCapacity(capacity)) return "可用容量数据不完整";
  const key = win?.windowKey;
  if (!win || !Array.isArray(windows)
    || (binding && (binding.windowKey ?? null) !== (key ?? null))
    || (win.remainingPercent != null && !capacityPercent(win.remainingPercent))
    || (key ? !known(Date.parse(win.observedAt)) || !known(Date.parse(win.resetsAt))
      || !windows.some(w => w && ["windowKey","accountKey","accountKeySource","windowName","windowMinutes","limitId","plan","resetsAt","remainingPercent"]
        .every(field => w[field] === win[field]))
      : win.phase !== "no_window")) return "容量与所选账户或额度窗口不一致";
  return null;
}

const tokenBoundary = new Intl.NumberFormat("zh-CN", { maximumSignificantDigits: 17 });
export function capacityBounds(bounds) {
  if (!bounds) return "";
  const low = tokenBoundary.format(bounds.low);
  return bounds.high === null ? "≥ " + low : bounds.low === bounds.high ? low : low + " – " + tokenBoundary.format(bounds.high);
}

// A limit is called by its length, as on every other page. Its place in the reply names it only when no length is known.
export function capacityWindowLabel(win) {
  const minutes = win?.windowMinutes;
  if (nonnegative(minutes) && minutes > 0) return (minutes % 1440 === 0 ? minutes/1440 + " 天" :
    minutes % 60 === 0 ? minutes/60 + " 小时" : minutes + " 分钟") + "额度";
  return win?.windowName === "primary" ? "当前额度" : win?.windowName === "secondary" ? "另一份额度" : "其他额度";
}

const labels = data => new Map((Array.isArray(data?.models) ? data.models : []).filter(row => text(row?.modelId))
  .map(row => [row.modelId, row.label || row.modelId]));

// The display unit is shared by both ends. Keep the exact, inclusive
// integer bounds available on focus/touch as well as to assistive technology.
function shortRange(bounds) {
  const {low,high} = bounds;
  const top = high ?? low;
  const unit = top >= 1e8 ? 1e8 : top >= 1e4 ? 1e4 : 1;
  if (unit === 1 || (low > 0 && low < unit / 100)) return capacityBounds(bounds);
  const fmt = n => (n / unit).toFixed(2);
  if (high !== null && low !== high && fmt(low) === fmt(high)) return capacityBounds(bounds);
  const pair = high === null ? "≥ " + fmt(low) : low === high ? fmt(low) : fmt(low) + " – " + fmt(high);
  return pair + (unit === 1e8 ? " 亿" : " 万");
}

const sampleClock = new Intl.DateTimeFormat("zh-CN", {year:"numeric",month:"2-digit",day:"2-digit",
  hour:"2-digit",minute:"2-digit",second:"2-digit",timeZoneName:"short"});
const sampleTime = value => `<time datetime="${html(value)}" title="${html(value)}">${html(sampleClock.format(Date.parse(value)))}</time>`;

function historyEvidence(mix, bounds) {
  return `<div class="balance-mix-range">取整条件范围：${capacityBounds(bounds)} Token</div>
    <div class="balance-mix-sample">取自同一账户最近有该模型记录的已结束窗口，仅计触顶前已核对的分段。<br>取样时段：${sampleTime(mix.from)} 至 ${sampleTime(mix.through)}<br>${number(mix.calls)} 笔 · ${number(mix.totalTokens)} Token</div>
    <ul class="balance-mix-parts">${Object.entries(historyParts).map(([key,label]) =>
      `<li data-mix-part="${key}" data-tokens="${mix[key]}"><span>${label}</span><span>${number(mix[key])} · ${html(shownPercent(mix[key] / mix.totalTokens * 100))}</span></li>`).join("")}</ul>
    <div class="balance-mix-rate" data-units-per-million="${mix.unitsPerMillion}">按本期标准档，每百万 Token ${priceAmount(mix.unitsPerMillion)} 个套餐单位</div>`;
}

function meteredEvidence(metered) {
  return `<div class="balance-mix-rate" data-usd-per-million="${metered.usdPerMillion}" data-api-ref-round-usd="${metered.apiRefRoundUsd}">每百万 Token 的 API 等值 ${html(formatUsd(metered.usdPerMillion, Number.isInteger(metered.usdPerMillion * 100) ? 2 : 3))} · 整轮等值 ${html(formatUsd(metered.apiRefRoundUsd))}</div>`;
}

function quoteValue(bounds, cls, row, field, expanded) {
  const mix = row.selectedMix;
  const metered = row.selectedMetered;
  const forecast = row.selectedForecast;
  const estimated = mix || metered || forecast;
  const exact = estimated ? tokenBoundary.format(bounds.value) : capacityBounds(bounds);
  const zero = forecast ? bounds.value === 0 : bounds.high === 0;
  const display = estimated ? zero ? "0" : "约 " + formatTokens(bounds.value) : shortRange(bounds);
  const key = row.modelId + ":" + cls + ":" + field;
  const point = metered ? ' data-metered="true"' : "";
  const range = metered || forecast ? "" : ` data-low="${bounds.low}" data-high="${bounds.high ?? ""}"`;
  const precision = forecast ? `<div class="balance-mix-rate">${html(priceTierLabel(forecast.priceTier))} · ${html(basisLabel(forecast.basisCode))}
    <br>每百万 Token 的 API 等值 ${html(formatForecastUsd(forecast.usdPerMillion))}
    <br>剩余 API 等值 ${html(formatForecastUsd(forecast.leftUsd))}
    <br>整轮折合 API 价（90% 可能的范围） ${html(formatRoundUsdInterval(forecast.roundUsd))}</div>` : mix
    ? `${row.meteredFallback ? `<div class="balance-history-note"><b class="balance-no-history">${html(row.basisText)}</b></div>` : ""}${historyEvidence(mix,bounds)}`
    : metered ? meteredEvidence(metered) : "<br>" + html(row.basisText);
  return `<details class="balance-reading" data-quote="${html(key)}"${expanded?.has(key) ? " open" : ""}>
    <summary aria-label="${field} ${estimated && !zero ? "约 " : ""}${exact} Token，查看精确值与计费依据"><strong class="${cls}" title="${exact}"${estimated ? ` data-value="${bounds.value}"` : ""}${point}${range}>${display}</strong></summary>
    <div class="balance-precision"><b>${exact} Token</b>${precision}</div>
  </details>`;
}

function spotlight(rows, names, expanded, ended, basis) {
  const top = rows.filter(r=>["gpt-6.3-astra","gpt-6.2-sol"].includes(r.modelId));
  if (!top.length) return "";
  return `<div class="balance-spotlight">${top.map(r=>{
    const isAstra = r.modelId === "gpt-6.3-astra";
    const label = names.get(r.modelId) || (isAstra ? "GPT-6.3 Astra" : "GPT-6.2 Sol");
    if (ended) return `<article class="balance-feature ${modelSeries(r.modelId)}">
      <h3><i class="model-dot" aria-hidden="true"></i>${html(label)}</h3>
      <div class="balance-forecast"><span>预计剩余 Token</span><b class="balance-no-rate">${html(ended)}</b></div>
      <div class="balance-total"><span>整轮</span><span>待新换算</span></div>
    </article>`;
    const note = basis(r);
    const missing = r.mixMissing ? `<b class="balance-no-history">${html(r.basisText)}</b>` : "";
    const fallback = r.meteredFallback && !r.mixMissing
      ? `<p class="balance-history-note"><b class="balance-no-history">${html(r.basisText)}</b></p>` : "";
    return `<article class="balance-feature ${modelSeries(r.modelId)}">
      <h3><i class="model-dot" aria-hidden="true"></i>${html(label)}</h3>
      <div class="balance-forecast"><span>只用 ${isAstra ? "Astra" : "Sol"} 时剩余 Token${note ? "（" + html(note) + "）" : ""}</span>${r.remainingTokens
        ? quoteValue(r.remainingTokens,"balance-primary",r,"预计剩余",expanded) : missing || '<b class="balance-no-rate">暂缺换算依据</b>'}</div>
      <div class="balance-total"><span>整轮</span>${r.fullTokens
        ? quoteValue(r.fullTokens,"balance-full",r,"整轮可用",expanded) : '<span>未换算</span>'}</div>
      ${r.remainingTokens && missing ? `<p class="balance-history-note">${missing}</p>` : ""}
      ${fallback}
    </article>`;
  }).join("")}</div>`;
}

// Until the first conversion comes, the cards already stand in their places and say what is known: the percentage of the
// figure that every page shows. The rows are those of a finished card, so that nothing moves when the Tokens arrive.
function waitingSpotlight(pending) {
  const figure = pageFigures.current && codexLimit(pageFigures.current);
  const { shown, ring } = quotaWords(figure, String);
  if (!shown) return "";
  return `<div class="balance-spotlight">${[["gpt-6.3-astra","GPT-6.3 Astra"],["gpt-6.2-sol","GPT-6.2 Sol"]].map(([id,label]) =>
    `<article class="balance-feature ${modelSeries(id)}" data-waiting>
      <h3><i class="model-dot" aria-hidden="true"></i>${label}</h3>
      <div class="balance-forecast"><span>${ring === "live" ? "" : "上次"}额度剩余</span><strong class="balance-primary">${html(leftText(figure.left))}</strong></div>
      <div class="balance-total"><span>预计剩余 Token</span><span class="balance-full">${pending ? "换算中" : "未换算"}</span></div>
    </article>`).join("")}</div>`;
}

function spread(bounds, limit, floor) {
  if (!bounds || !limit) return "";
  const position = value => floor ? 100 * Math.log(value / floor) / Math.log(limit / floor) : 100 * value / limit;
  const left = position(bounds.low);
  const right = bounds.high === null ? 100 : position(bounds.high);
  return `<div class="balance-track${bounds.high===null ? " unbounded" : ""}" aria-hidden="true" style="--lo:${left}%;--hi:${right}%"><i></i></div>`;
}

export function capacityOverview(official, label, clock, reset = clock) {
  const w = official?.win;
  const remaining = official?.remaining;
  const plan = w?.plan || w?.planType;
  const ring = !capacityPercent(remaining) ? "" :
    `<svg class="balance-dial" viewBox="0 0 44 44" aria-hidden="true"><circle cx="22" cy="22" r="18"/>
      <circle cx="22" cy="22" r="18" pathLength="100" stroke-dasharray="${remaining} 100" transform="rotate(-90 22 22)"${
        official.last ? ' style="stroke:var(--muted)"' : ""}/></svg>`;
  return `<div class="balance-meter${remaining<=10 ? " low" : ""}">${ring}<div><strong>${html(label)}</strong>
    ${w ? `<span>共用一份${/^\d/.test(capacityWindowLabel(w)) ? " " : ""}${html(capacityWindowLabel(w))} · ${plan ? html(plan) + " · " : ""}${html(clock(w.observedAt))} 读数${official.last ? " · 等新读数" : ""}</span>` : ""}</div></div>
    ${w?.resetsAt ? `<div class="balance-reset" title="${html(reset(w.resetsAt))}"><span>下次重置</span><b>${html(clock(w.resetsAt))}</b></div>` : ""}`;
}

function capacityForTariff(row, kind, win) {
  if (kind === "all") return row;
  const exactZero = row.remainingTokens?.high === 0 ? row.remainingTokens : null;
  if (kind === "metered") {
    const metered = validMetered(row.metered, win) ? row.metered : null;
    if (metered) return { ...row, selectedMetered: metered,
      fullTokens: pointBounds(metered.fullTokens), remainingTokens: pointBounds(metered.remainingTokens),
      basisText: "按模型校准" };
    const mix = row.historyMix;
    if (validHistoryMix(mix)) return { ...row, selectedMix: mix, meteredFallback: true,
      basisText: "按历史构成", fullTokens: mix.fullTokens, remainingTokens: mix.remainingTokens };
    const reason = row.historyMixReason || (mix ? "历史构成数据不完整。" : "暂无该模型历史构成。");
    return { ...row, mixMissing: true, meteredFallback: true,
      basisText: reason, fullTokens: null, remainingTokens: exactZero };
  }
  if (kind === "mix") {
    const mix = row.historyMix;
    if (validHistoryMix(mix)) return { ...row, selectedMix:mix, fullTokens:mix.fullTokens, remainingTokens:mix.remainingTokens };
    const basisText = row.historyMixReason || (mix ? "历史构成数据不完整。" : "暂无该模型历史构成。");
    return { ...row, mixMissing:true, basisText, fullTokens:null, remainingTokens:exactZero };
  }
  const unit = row.byPrice?.[kind];
  return unit ? { ...row, ...unit,
    basisText: priceKinds[kind] + "每百万 Token 为 " + priceAmount(unit.unitsPerMillion) + " 个套餐单位。" }
    : { ...row, fullTokens:null, remainingTokens:exactZero };
}

export function capacityTable(...args) {
  const {headline, comparison} = capacitySections(...args);
  return headline + comparison;
}

export const ratedModel = row => Boolean(row?.fullTokens || row?.remainingTokens || row?.metered || row?.historyMix);

// Keep the two limits separate, even if the meter happens to show the same percentage.
// A Token point has no Token bounds. The forecast interval is denominated in API dollars.
function unifiedSections({ windows, failed, clock, opened }, title, names, expanded) {
  const rows = selected => (selected?.models ?? []).filter(m => m.confidenceTier !== "T4").map(m => ({
    modelId: m.modelId, selectedForecast: m,
    fullTokens: { value: m.roundTokens }, remainingTokens: { value: m.leftTokens },
  }));
  const leading = windows[0]?.selected;
  const top = rows(leading);
  const reason = pool => pool?.state === "pool_only" && pool.poolRoundUsd
    ? "整轮折合 API 价（90% 可能的范围） " + formatRoundUsdInterval(pool.poolRoundUsd)
    : pool?.state === "t4" ? unavailableReasonLabel(pool.unavailableReason)
    : failed ? "本次换算失败" : "等待本轮已核实的模型估算";
  const note = item => tierLabel(item.selectedForecast.confidenceTier);
  const headline = title + (spotlight(top,names,expanded,"",note) || (!leading && !failed && waitingSpotlight(true))
    || `<p class="oa-cap-note">${html(top.length ? "全部模型见下方容量对照" : reason(leading))}</p>`);
  const comparison = windows.map(({ figure, selected }) => {
    const window = figure.minutes === 300 ? "5 小时额度" : "7 天额度";
    const details = [selected?.previous && "上次预估", selected?.observedAt && "按 " + shownPercent(selected.remainingPercent)
      + " · " + clock(selected.observedAt) + " 读数", selected?.asOf && "估算截止 " + clock(selected.asOf),
      figure.resetsAt && "重置 " + clock(figure.resetsAt)].filter(Boolean);
    const items = rows(selected);
    const cell = (label, value, row) => `<td data-cap-label="${label}">${quoteValue(value,"oa-cap-bound",row,label,opened.get(figure.id))}</td>`;
    return `<section data-cap-window="${html(figure.id)}" class="oa-forecast-pool">
      <div class="balance-caption"><h3>${window}</h3><span>${html(details.join(" · "))}</span></div>
      ${items.length ? `<table class="oa-cap-table" aria-label="${window}逐模型容量">
        <thead><tr><th scope="col">模型</th><th scope="col">整轮 Token</th><th scope="col">预计剩余 Token</th><th scope="col">整轮折合 API 价（90% 可能的范围）</th></tr></thead>
        <tbody>${items.map(row => `<tr class="${modelSeries(row.modelId)}">
          <th scope="row"><strong tabindex="0" data-model-reading="${html(row.modelId)}">${html(names.get(row.modelId) || row.modelId)}</strong>
          <br>${html(note(row))}</th>${cell("整轮 Token",row.fullTokens,row)}${cell("预计剩余 Token",row.remainingTokens,row)}
          <td class="oa-cap-basis" data-cap-label="整轮折合 API 价（90% 可能的范围）">${html(formatRoundUsdInterval(row.selectedForecast.roundUsd))}
          <br>${html(basisLabel(row.selectedForecast.basisCode))}</td></tr>`).join("")}</tbody></table>`
        : `<p class="oa-cap-note">${html(reason(selected))}</p>`}</section>`;
  }).join("");
  return { headline, comparison: comparison + `<p class="oa-cap-note">${html(formatExclusiveNotice())}
    ${windows.length > 1 ? html(formatDualWindowNotice()) : ""}</p>`, available: top.length > 0, shown: new Map(),
    unified: true, status: leading?.previous ? "上次预估 · " + clock(leading.asOf)
      : top.length ? "额度预估 · " + clock(leading.asOf) : reason(leading) };
}

// "ended" is the reason why the numbers of this reply belong to another account, plan or period. Only then do
// they leave the page. With "standing" a reply keeps the lens it was first drawn with: its age alone must not
// exchange its numbers for others. "kept" has the last numbers of models that this reply says nothing about,
// and "basis" what a number was converted from when that is not the percentage shown.
export function capacitySections(data, ended, pending, main = true, requested, overview = "", expanded,
  { standing = false, kept = null, basis = () => "", waiting = "正在读取容量…", unified = null } = {}) {
  const given = data?.capacity?.models || [];
  const earlier = new Map();
  const old = (id, row) => {
    const last = !ratedModel(row) && kept?.get(id);
    if (!last) return row;
    earlier.set(last.row, last.data);
    return last.row;
  };
  const original = given.map(row => old(row.modelId, row));
  for (const id of kept?.keys() ?? []) if (!given.some(row => row.modelId === id)) original.push(old(id));
  const source = row => earlier.get(row) ?? data;
  // Presence of the optional evidence or its reason distinguishes an A-47
  // reply from an older v1 reply, whose default remains new-input equivalent.
  const hasHistory = main && !ended && original.some(row => row.historyMix != null || text(row.historyMixReason));
  const hasPrices = main && !ended && original.some(row => row.byPrice);
  const metered = reply => meteredWindow(reply, ended, standing ? Date.parse(reply?.generatedAt) : Date.now());
  const hasMetered = main && original.some(row => validMetered(row?.metered, metered(source(row))));
  const legacy = hasMetered
    ? { metered:"按模型估算", ...(hasHistory ? {mix:"历史构成"} : {}), ...comparisonTariffs }
    : hasHistory ? {mix:"历史构成",...comparisonTariffs} : hasPrices ? comparisonTariffs : null;
  const options = unified ? { unified:"额度预估", ...legacy, ...(hasMetered ? {metered:"旧版按模型估算"} : {}) } : legacy;
  const kind = options ? Object.hasOwn(options,requested) ? requested : unified ? "unified" : hasMetered ? "metered" : hasHistory ? "mix" : "input" : "all";
  const choose = options ? `<label class="oa-cap-tariff"><span class="sr-only">换算口径</span>
    <select id="capacity-tariff">${Object.entries(options).map(([k,v]) =>
      `<option value="${k}"${k===kind ? " selected" : ""}>${v}</option>`).join("")}</select></label>` : "";
  const title = main ? `<div class="balance-overview" id="forecast-table-title" tabindex="-1">${overview}${choose}</div>` : "";
  if (kind === "unified") return unifiedSections(unified, title, labels(data), expanded);
  const shown = new Map();
  const rows = original.map(row => {
    const reply = source(row), drawn = capacityForTariff(row,kind,reply?.window);
    if (!ended && (drawn.fullTokens || drawn.remainingTokens)) shown.set(row.modelId, { row, data:reply });
    return { ...drawn, reply };
  });
  const names = new Map([...earlier.values()].flatMap(reply => [...labels(reply)]).concat([...labels(data)]));
  const cell = (name, bounds, row) => {
    return `<td role="cell" data-cap-label="${name}">${!ended && bounds
      ? quoteValue(bounds,"oa-cap-bound",row,name,expanded)
      : `<span class="oa-cap-missing">${ended && ratedModel(row) ? html(ended) : "未换算 Token"}</span>`}</td>`;
  };
  const hasOpenBound = !ended && rows.some(row => row.fullTokens?.high === null || row.remainingTokens?.high === null);
  const explanatory = data && (!ended || data.window?.phase === "no_window");
  const limit = Math.max(0,...rows.map(r=>r.remainingTokens?.high ?? r.remainingTokens?.low ?? 0));
  const available = shown.size > 0;
  const minimum = Math.min(...rows.map(r=>r.remainingTokens?.low ?? 0));
  const floor = available && !hasOpenBound && minimum > 0 && limit / minimum >= 32 ? minimum : 0;
  const headline = `${title}
    ${main && (available || ended || kind === "mix") ? spotlight(rows,names,expanded,ended,basis)
      : main && !data ? waitingSpotlight(pending) : ""}`;
  const comparison = `<div class="balance-caption"><h3>${main ? "全部模型" : "按模型"}<small> · 标准档</small></h3>
      <span>共享额度，各行不可相加${hasOpenBound ? " · ≥ 表示下界" : ""}</span></div>
    <table class="oa-cap-table" aria-label="按模型换算整轮及剩余 Token" role="table">
      <thead role="rowgroup"><tr role="row"><th scope="col" role="columnheader">模型</th><th scope="col" role="columnheader">整轮可用<small>Token</small></th>
      <th scope="col" role="columnheader">剩余可用<small>Token</small></th><th scope="col" role="columnheader">${kind === "metered" ? "换算依据" : `余量区间<small>${floor ? "对数刻度" : "线性刻度"}</small>`}</th></tr></thead>
      <tbody role="rowgroup">${rows.map(row => `<tr role="row" class="${modelSeries(row.modelId)}"><th scope="row" role="rowheader"><strong tabindex="0" data-model-reading="${html(row.modelId)}"><i class="model-dot" aria-hidden="true"></i>${html(names.get(row.modelId) || row.modelId)}</strong></th>
        ${cell("整轮可用", row.fullTokens,row)}${cell("剩余可用", row.remainingTokens,row)}
        <td role="cell" class="oa-cap-basis" title="${html(explanatory ? row.basisText : ended)}">${!ended && basis(row)
          ? html(basis(row)) + " 换算" : row.mixMissing || row.meteredFallback
          ? `<span class="balance-no-history">${html(row.basisText)}</span>` : row.selectedMetered
          ? html(row.basisText) : !ended && row.remainingTokens && limit
          ? spread(row.remainingTokens,limit,floor) : html(ended || (row.remainingTokens?.high===0 ? "已用完" : row.basisText))}</td></tr>`).join("") ||
        `<tr role="row"><td role="cell" class="oa-cap-empty" colspan="4">${data ? "未返回按模型容量。" : pending ? waiting : "按模型容量未读取。"}</td></tr>`}
      </tbody></table>
    ${explanatory && (!available || !main) ? `<p class="oa-cap-note">${html(data.capacity.basisText)}</p>` : ""}`;
  return {headline, comparison, available, shown};
}

export const capacityWindowSlot = row => JSON.stringify([row.windowName, row.windowMinutes, row.limitId]);

function sourceName(value) {
  const names = new Map([
    ["codex_app_server", "Codex 官方应用服务"], ["codex_rollout", "Codex 本地额度记录"],
    ["codex_app_server_v2", "Codex 官方应用服务"], ["codex_jsonl", "Codex 本地会话记录"], ["legacy_flat", "旧版兼容来源"],
  ]);
  return names.get(value) || value || "来源未报告";
}

export function capacityWindows(data, clock, status, openSlots, expanded) {
  if (!data) return "";
  const { window: win } = data;
  const other = data.windows.filter(row => row && row.windowKey !== win.windowKey && row.accountKey === win.accountKey);
  const unanchored = Array.isArray(data.unanchoredWindows) ? data.unanchoredWindows : [];
  if (!other.length && !unanchored.length) return "";
  return `<ul class="oa-cap-windows">
    ${other.map(row => {
      const snapshot = { ...data, window: row, capacity: row.capacity, diagnostics: null };
      const { old, ended } = status(snapshot);
      const label = `${capacityWindowLabel(row)} · ${old ? "上次观测" : "官方"}剩余 ${html(shownPercent(row.remainingPercent))}
        · ${html(clock(row.observedAt))} 读数 · ${old ? "原定" : ""}重置 ${html(clock(row.resetsAt))}`;
      const slot = capacityWindowSlot(row);
      return validCapacity(row.capacity) && capacityPercent(row.remainingPercent) && known(Date.parse(row.observedAt))
        ? `<li><details class="oa-cap-window" data-cap-window="${html(slot)}"${openSlots.has(slot) ? " open" : ""}>
          <summary>${label}</summary>
          ${capacityTable(snapshot,ended,false,false,"all","",expanded?.get(slot))}</details></li>`
        : `<li>${label}</li>`;
    }).join("")}
    ${unanchored.filter(Boolean).map(row => `<li>${capacityWindowLabel(row)} · 缺重置时刻 · ${html(clock(row.observedAt))} 已用 ${html(shownPercent(row.usedPercent))}</li>`).join("")}</ul>`;
}

const priceAmount = value => nonnegative(value)
  ? value.toLocaleString("zh-CN", { maximumFractionDigits: 8 }) : "未报告";
// A pace or a span is a quotient, not a price: eight decimals of it only hide the number.
const paceAmount = value => nonnegative(value) ? value.toLocaleString("zh-CN", value >= 100 ? { maximumFractionDigits: 0 }
  : value >= 1 ? { maximumFractionDigits: 2 } : { maximumSignificantDigits: 2 }) : "未报告";

// The sum of many calls: rounded like a pace, with the exact figure under the pointer.
const summed = value => nonnegative(value) && paceAmount(value) !== priceAmount(value)
  ? `<span title="${priceAmount(value)}">${paceAmount(value)}</span>` : priceAmount(value);

function publicPriceUrl(url) {
  try {
    const parsed = new URL(url);
    return parsed.protocol === "https:" ? html(parsed.href) : "";
  } catch {
    return "";
  }
}

export function capacityEvidence(data, ledger, clock, open) {
  if (!data && !ledger) return "";
  const modelLabels = labels(data);
  const priced = (Array.isArray(data?.models) ? data.models : []).filter(row => text(row?.modelId) && row.price);
  const costs = Array.isArray(data?.diagnostics?.modelCosts) ? data.diagnostics.modelCosts.filter(Boolean) : [];
  const sources = Array.isArray(data?.window.freshness?.sources) ? data.window.freshness.sources.filter(Boolean) : [];
  const gaps = Array.isArray(data?.diagnostics?.sourceGaps) ? data.diagnostics.sourceGaps.filter(text) : [];
  const { unknownTierTokens, unpricedTokens, balanceCheck } = data?.diagnostics || {};
  const { unsettled } = data?.window || {};
  const meter = data?.ruler;
  const pairs = Array.isArray(meter?.pairedTokensByModel) ? meter.pairedTokensByModel : [];
  const reported = known(meter?.pairedPoints) && meter.pairedPoints > 0 && known(meter.pairedTokens);
  const billed = (data?.models || []).filter(row => row.recent?.calls > 0);
  const rate = v => known(v) ? summed(v) : "未核实";
  const pace = v => known(v) ? paceAmount(v) : "未核实";
  const observed = span => span ? pace(span.tokensPerHour) + " Token/h · " + pace(span.unitsPerHour) + " 套餐单位/h" : "未报告";
  const coverage = data?.quality?.methodVersion === "codex-capacity-v1" ? data.pace?.officialTrend24h : null;
  const rows = (title, values, markup) => values.length ? `<section class="oa-cap-evidence-section"><h4>${title}</h4>
    <ul>${values.map(markup).join("")}</ul></section>` : "";
  return `<details class="oa-cap-evidence"${open ? " open" : ""}>
    <summary>来源、费率与实账 · ${number(sources.length)} 个来源 · ${number(priced.length)} 项费率${unsettled ? " · 未结算 " + number(unsettled.tokens) + " Token" : ""}</summary>
    ${rows("官方读数来源", sources, row => `<li>${html(sourceName(row.source))} · ${html(clock(row.lastAt))}</li>`)}
    ${coverage?.firstObservedAt && coverage.lastObservedAt ? `<p class="oa-cap-note">本窗观测跨度 · ${html(clock(coverage.firstObservedAt))} 至 ${html(clock(coverage.lastObservedAt))}${known(coverage.coverageHours) ? " · " + paceAmount(coverage.coverageHours) + " 小时" : ""}${nonnegative(coverage.pointsPerHour) ? " · 实测 " + paceAmount(coverage.pointsPerHour) + " 个百分点/h" : ""}</p>` : ""}
    ${gaps.length ? `<p class="oa-cap-note">${html(gaps.map(line => line.replace(/\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?(?:Z|[+-]\d\d:\d\d)/g, value => clock(value))).join(" "))}</p>` : ""}
    ${unsettled ? `<p class="oa-cap-note">本机未结算 · ${html(clock(unsettled.from))} 至 ${html(clock(unsettled.through))}
      · ${number(unsettled.calls)} 笔 · ${number(unsettled.tokens)} Token · 套餐单位 ${summed(unsettled.units)}
      ${unsettled.unpricedTokens > 0 ? " · 未定价 " + number(unsettled.unpricedTokens) + " Token" : ""}</p>` : ""}
    ${balanceCheck ? `<p class="oa-cap-note">付费余额对账 · ${html(clock(balanceCheck.from))} 至 ${html(clock(balanceCheck.to))}
      · 官读净扣减 ${known(balanceCheck.netDecrease) ? number(balanceCheck.netDecrease) : "未报告"} credits
      · ${number(balanceCheck.increases)} 次升、${number(balanceCheck.decreases)} 次降 · 本机调用按付费价卡 ${summed(balanceCheck.paidScenario)} credits</p>` : ""}
    ${reported ? `<p class="oa-cap-note">本窗已配对 · ${number(meter.pairedTokens)} Token / ${number(meter.pairedPoints)} 个百分点 · 同段 ${rate(meter.pairedUnits)} 套餐单位。仅为已发生量。</p>` : ""}
    ${rows("配对段 · 模型与速度档", pairs, row => `<li><b>${html(modelLabels.get(row.model) || row.model)}</b> ${html(row.tier || "未知档")} · ${number(row.tokens)} Token</li>`)}
    ${rows("已发生吞吐与套餐计价", billed, row => `<li><b>${html(row.label || row.modelId)}</b><span>24 小时 ${number(row.recent.tokens)} Token · ${rate(row.recent.units)} 套餐单位<br>近 60 分钟 ${observed(row.recent.wall60m)} · 近 24 小时 ${observed(row.recent.wall24h)}</span></li>`)}
    ${rows("标准费率 · 每百万 Token（新输入 / 缓存 / 输出）", priced, row => {
      const rate = row.price, url = publicPriceUrl(rate.url);
      const amounts = [rate.freshPerM, rate.cachedPerM, rate.outputPerM];
      return `<li><b>${html(modelLabels.get(row.modelId))}</b>
        <span>${amounts.some(nonnegative) ? amounts.map(priceAmount).join(" / ") + " credits" : "费率未报告"}${rate.version && rate.version !== "unpriced" ? " · " + html(rate.version) : ""}${url ? ` · <a href="${url}" target="_blank" rel="noopener noreferrer">价卡</a>` : ""}</span></li>`;
    })}
    ${rows(`本窗实账 · 截至 ${html(clock(data?.generatedAt))}`, costs, row => {
      const url = publicPriceUrl(row.apiUrl);
      return `<li><b>${html(modelLabels.get(row.modelId) || row.modelId)}</b>
        <span>${number(row.tokens)} Token · ${number(row.calls)} 笔 · 套餐 ${summed(row.includedUnits)} 单位 · 按付费价折合 ${summed(row.paidCredits)} credits · API 等价 ${html(formatUsd(row.apiUsd))}${url ? ` · <a href="${url}" target="_blank" rel="noopener noreferrer">API 价卡</a>` : ""}${row.checkedOn ? " · " + html(row.checkedOn) : ""}</span></li>`;
    })}
    ${known(unknownTierTokens) || known(unpricedTokens) ? `<p class="oa-cap-note">本窗计价缺项 · 未知档 ${number(unknownTierTokens)} Token · 未定价 ${number(unpricedTokens)} Token</p>` : ""}
    ${ledger ? `<p class="oa-cap-note">整机精确账 · 全部账户 · ${html(clock(ledger.from))} 至 ${html(clock(ledger.to))}（不含结束时刻）</p>
      ${rows("近 24 小时已发生用量", [...ledger.models].sort((a,b) => (b.tokens ?? -1) - (a.tokens ?? -1)), row =>
        `<li><b>${html(row.modelId || "模型未归属")}</b><span>${number(row.tokens)} Token · ${number(row.calls)} 笔 · 其中子代理 ${number(row.subagentTokens)} Token</span></li>`) || '<p class="oa-cap-note">本机未记录正增量。</p>'}` : ""}
  </details>`;
}

export function capacityRates(data, clock) {
  const pace = data?.pace;
  if (!pace) return "未返回已发生吞吐";
  return `<div class="oa-cap-note">截至 ${html(clock(data.generatedAt))} · 已发生吞吐</div>`
    + [["wall60m","近 60 分钟"],["wall24h","近 24 小时"]].map(([key,label]) => {
      const row = pace[key];
      const token = nonnegative(row?.tokensPerHour) ? formatTokens(row.tokensPerHour) + " Token/h" : "吞吐未报告";
      const charged = nonnegative(row?.unitsPerHour) ? paceAmount(row.unitsPerHour) + " 套餐单位/h" : "已计价速率未报告";
      const excluded = row?.postLimitTokens > 0 ? " · 套餐计价剔除触顶后 " + number(row.postLimitTokens) + " Token" : "";
      const paid = data.quality?.methodVersion === "codex-capacity-v1" ? data.credits?.burn?.[key]?.creditsPerHour : null;
      const chargedAfter = nonnegative(paid) ? " · 触顶后按卡价 " + paceAmount(paid) + " credits/h"
        : paid?.unavailable ? " · " + html(reasonText(paid,"付费扣减未报告")) : "";
      return `<div><strong>${label}</strong><span>${token} · ${charged}${excluded}${chargedAfter}</span></div>`;
    }).join("");
}
