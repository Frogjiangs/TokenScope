import { modelSeries } from "./t3-dashboard.js";

// Presentation only: every capacity belongs to one model/pool. Exact usage,
// estimates and provider shares arrive separately and stay separate.
export function escHtml(value) {
  return String(value ?? "").replaceAll("&", "&amp;").replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;").replaceAll('"', "&quot;").replaceAll("'", "&#39;");
}

const present = value => value != null && value !== "";
const percent = value => Number.isFinite(value) && value >= 0 && value <= 100;
const formatPct = value => value > 0 && value < 0.1 ? "<0.1%"
  : value > 99.9 && value < 100 ? ">99.9%"
  : Math.round(value * 10) / 10 + "%";
const missing = state => state === "withdrawn" ? "当前余量已撤" : "缺少当前读数";
// The last known percentage is drawn like a current one, in grey and by its own name.
const drawn = (state, value) => (state === "live" || state === "aged") && percent(value);

// The extra slot accepts inline annotations, not arbitrary markup or attributes.
function overviewExtra(value) {
  const html = String(value ?? "");
  return /^(?:[^<]|<(?:span|small|b|strong|em|i)(?: class="[\w -]+")?>|<\/(?:span|small|b|strong|em|i)>)*$/.test(html)
    ? html : escHtml(html);
}

// Never interpolate an arbitrary declaration list into a style attribute.
const cssColor = /^(?:var\(--[\w-]+\)|#[\da-f]{3,4}|#[\da-f]{6}(?:[\da-f]{2})?|[a-z]+|(?:rgb|hsl)a?\([\d.,%+ /\-]+\))$/i;
function seriesStyle(color) {
  return typeof color === "string" && cssColor.test(color) ? ` style="--series:${color}"` : "";
}

// The colour of what is left: the ring, and a card that shows the same limit.
const isLow = (state, value, threshold = 10) => state === "live" && percent(value) && value <= threshold;
const balanceColor = (state, value) => isLow(state, value) ? "var(--warning)" : state === "live" && percent(value) ? "var(--accent)" : "var(--subtle)";

export function renderBalanceRing({ remainingPercent, usageSharePercent, state = "live", lowThreshold = 10, size = 45 }) {
  const share = usageSharePercent !== undefined;
  const reading = share ? usageSharePercent : remainingPercent;
  const live = drawn(state, reading);
  const mode = live ? state : state === "withdrawn" ? "withdrawn" : "gap";
  const low = !share && isLow(state, reading, lowThreshold);
  const label = share ? (live ? "占今日四家已核用量 " + formatPct(reading) : "今日用量占比暂无读数")
    : live ? `${mode === "aged" ? "上次剩余" : "剩余"} ${reading}%${low ? "，余量低" : ""}` : missing(mode);
  const diameter = size === 44 ? 44 : 45;
  // A round cap on a zero-length dash would paint a misleading dot at 12 o'clock.
  const arc = live && reading > 0
    ? `<circle class="ts-ring-value" cx="22" cy="22" r="18" pathLength="100" stroke-dasharray="${reading} 100" transform="rotate(-90 22 22)"/>`
    : mode === "withdrawn" ? '<path d="M14 30 30 14" stroke-width="3"/>' : "";
  return `<svg class="balance-dial ts-balance-ring${low ? " low" : ""}" data-state="${mode}"
    viewBox="0 0 44 44" width="${diameter}" height="${diameter}" fill="none" stroke-width="4.5" stroke-linecap="round"
    role="img" aria-label="${escHtml(label)}"><circle class="ts-ring-track" cx="22" cy="22" r="18"/>${arc}</svg>`;
}

export function renderBalanceOverview({
  remainingPercent, state = "live", label, meta = "", resetsAtLabel = "",
  resetHeading = "下次重置", lowThreshold = 10, extraHtml = "",
}) {
  const live = drawn(state, remainingPercent);
  const low = live && remainingPercent <= lowThreshold;
  // A withdrawn percentage must not survive in a preformatted headline.
  const headline = live ? label || `${state === "aged" ? "上次剩余" : "剩余"} ${remainingPercent}%`
    : label && !/[%％]/.test(label) ? label : missing(state);
  return `<div class="balance-overview ts-balance-overview">
    <div class="balance-meter${low ? " low" : ""}">${renderBalanceRing({ remainingPercent, state, lowThreshold })}
      <div><strong>${escHtml(headline)}</strong>${meta ? `<span>${escHtml(meta)}</span>` : ""}</div>
    </div>
    ${resetsAtLabel ? `<div class="balance-reset"><span>${escHtml(resetHeading)}</span><b>${escHtml(resetsAtLabel)}</b></div>` : ""}
    ${overviewExtra(extraHtml)}
  </div>`;
}

// Place sibling articles in one .balance-spotlight, as on the OpenAI dashboard.
export function renderHeroModelCard({
  provider, modelId = "", label, seriesClass = "", badgeText = "", primaryLabel, primaryValue,
  primarySub = "", secondaryLabel = "", secondaryValue = "", ringPercent = null,
  ringState = "live", statusNote = "", statusItems = [], accentVar = "", primaryExact = "", limit = null,
}) {
  const series = /^(?:model|series)-[\w-]+$/.test(seriesClass) ? seriesClass : modelSeries(modelId || label);
  const dial = ringPercent != null || ringState !== "live"
    ? renderBalanceRing({ remainingPercent: ringPercent, state: ringState }) : "";
  const native = provider === "anthropic" || provider === "google";
  const value = ringState !== "live" ? missing(ringState)
    : present(primaryValue) ? primaryValue
    : native && percent(ringPercent) ? formatPct(ringPercent) : missing(ringState);
  const note = statusItems.length ? statusItems.map(item =>
    `<span class="ts-hero-item">${escHtml(item.label)} <b aria-label="${escHtml(item.exact)}">${escHtml(item.value)}</b></span>`
  ).join(" ") : escHtml(statusNote);
  return `<article class="balance-feature ts-hero-card ${escHtml(series)}" data-provider="${escHtml(provider)}" data-model-id="${escHtml(modelId)}"${seriesStyle(limit ? balanceColor(limit.state, limit.remainingPercent) : accentVar)}>
    <h3><i class="model-dot" aria-hidden="true"></i><span>${escHtml(label)}</span>${badgeText ? `<span class="ts-provider-pill">${escHtml(badgeText)}</span>` : ""}</h3>
    <div class="ts-hero-reading">
      <div class="balance-forecast"><span>${escHtml(primaryLabel)}</span>
        <strong class="balance-primary"${primaryExact ? ` aria-label="${escHtml(primaryExact)}"` : ""}>${escHtml(value)}</strong>
        ${present(primarySub) ? `<span class="ts-hero-sub">${escHtml(primarySub)}</span>` : ""}
      </div>${dial}
    </div>
    ${secondaryLabel || present(secondaryValue) ? `<div class="balance-total"><span>${escHtml(secondaryLabel)}</span>
      <strong class="balance-full">${escHtml(present(secondaryValue) ? secondaryValue : "未记录")}</strong></div>` : ""}
    ${note ? `<p class="balance-history-note ts-hero-status">${note}</p>` : ""}
  </article>`;
}

const delta = note => note ? `<small class="ts-usage-delta">${escHtml(note)}</small>` : "";

function providerTable(rows, period, detailed = false) {
  if (!rows.length) return "";
  return `<table class="ts-provider-list" aria-label="${escHtml(period)}各供应商精确用量">
    <tbody>${rows.map(({ provider, label, value, exact, shareText, color }) => {
      const amount = present(value) ? value : present(exact) ? exact : "未核";
      const share = present(shareText) ? `<span class="ts-usage-share">${escHtml(shareText)}</span>` : "";
      const detail = present(exact) && String(exact) !== String(amount)
        ? `<small class="${detailed ? "ts-usage-exact" : "sr-only"}">${escHtml(exact)}</small>` : "";
      return `<tr class="ts-provider-row" data-provider="${escHtml(provider)}"${seriesStyle(color)}>
        <th scope="row"><i class="model-dot" aria-hidden="true"></i>${escHtml(label)}</th>
        <td><b>${escHtml(amount)}</b>${share}${detail}</td>
      </tr>`;
    }).join("")}</tbody>
  </table>`;
}

// The slot owns the panel and its lifetime. button[data-period] is the native
// focus/click target for the shell's readout handler, including Escape.
export function renderUsagePeriodCard({
  periodKey, label, primaryValue, exactDetail = "", deltaNote = "", rows = [],
  interactive = false, active = false, ariaExpanded = false,
}) {
  const daily = periodKey === "today" || periodKey === "yesterday";
  const trigger = interactive && !daily;
  const tag = trigger ? "button" : "article";
  const attrs = trigger ? ` type="button" aria-expanded="${Boolean(ariaExpanded)}"` : "";
  const exact = present(exactDetail) && String(exactDetail) !== String(primaryValue)
    ? `<small class="${!trigger ? "sr-only" : "ts-usage-exact"}">精确 ${escHtml(exactDetail)}</small>` : "";
  return `<${tag} class="ts-usage-card${trigger ? " ts-usage-trigger" : ""}${active ? " active" : ""}" data-period="${escHtml(periodKey)}"${attrs}>
    <span class="ts-usage-label">${escHtml(label)}</span>
    <strong class="ts-usage-value">${escHtml(present(primaryValue) ? primaryValue : "未核")}</strong>
    ${exact}${delta(deltaNote)}
    ${!trigger ? providerTable(rows, label) : ""}
    ${trigger ? '<span class="ts-usage-action">供应商明细</span>' : ""}
  </${tag}>`;
}

export function renderUsageBreakdownPanel({
  periodLabel, totalExact, deltaNote = "", rows = [], coverageNote = "",
}) {
  return `<section class="ts-usage-popover" aria-label="${escHtml(periodLabel)}用量明细">
    <header><h3>${escHtml(periodLabel)}</h3><span>精确合计 <strong>${escHtml(present(totalExact) ? totalExact : "未核")}</strong></span>${delta(deltaNote)}</header>
    ${providerTable(rows, periodLabel, true)}
    ${coverageNote ? `<p class="ts-usage-coverage">${escHtml(coverageNote)}</p>` : ""}
  </section>`;
}
