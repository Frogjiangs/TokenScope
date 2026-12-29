// Dashboard selection, Codex capacity and the Claude Code view. T3 uses
// its own client-level projection rather than adding to either native ledger.
import * as t3Glance from "./t3-dashboard.js";
import { createT3Dashboard, localZone, idleClaudeSnapshot, claudeAccountName, known, number, formatTokens, formatUsd, formatPercent, modelSeries, resetLabel, reasonText, liveQuota, sourceCoverage, overlapMarkup, waitSteps, waitNote, firstNote, failNote } from "./t3-dashboard.js";
import { verifiedAccount, sameQuotaSlot, previewCapacity, offLedgerNote, capacityPayloadProblem, capacityPercent, shownPercent, capacitySections, ratedModel, capacityOverview, capacityWindowLabel, capacityWindows, capacityEvidence, capacityRates } from "./openai-capacity.js?v=point4";

import { createSupplierStore, storeKey } from "./supplier-store.js";
import { createShelf } from "./last-replies.js";
import { claudeFigureId, claudeGaps, codexLimit, googleGaps, listedClaudeScope, pageFigures, partialWhy, quotaWords, figureFor, leftText } from "./quota-figures.js";
import { watchBuild } from "./page-build.js";
import { createOpenAiUsage } from "./openai-usage.js";
import { mountQuickLook } from "./quick-look.js";
import { ACCOUNT_LABELS, createGlanceShell } from "./glance-shell.js";

const viewMode = document.body.dataset.view || new URLSearchParams(location.search).get("view") || "full";
const providerPreferenceKey = "tokenscope-supplier-v2";
const suppliers = {
  overview: { name: "总览", ledger: "overview", source: "四家总览" },
  openai: { name: "OpenAI", ledger: "codex", source: "Codex 账本" },
  anthropic: { name: "Anthropic", ledger: "claude", source: "Claude 账本" },
  deepseek: { name: "DeepSeek", ledger: "deepseek", source: "五路用量" },
  google: { name: "Google", ledger: "t3", source: "T3 记录" },
};
let t3Dashboard;
let glanceStore = null;
let lastReplies = null;
let glanceShell = null;
let glanceViews = null;
let activeGlanceView = null;
let glanceScroll = null;
let clampedGlanceScroll = null;
let onLegacyUnauthorized = null;
const requestTimeoutMilliseconds = 30000;
// A manual rescan re-reads every transcript from its first byte.
const rescanTimeoutMilliseconds = 180000;
const forecastRefreshMilliseconds = 60000;
const claudeRefreshMilliseconds = Object.freeze({ visible: 10000, slow: 30000 });


const providerState = {
  provider: "codex",
  ledgerAttempt: 0,
  ledgerLoading: false,
  ledgerSuccess: false,
  forecast: null,
  forecastConversions: null,
  forecastError: null,
  forecastTimer: null,
  forecastLoading: false,
  forecastRequest: 0,
  forecastIdentity: null,
  recomputedFor: null,
  forecastSuccess: null,
  forecastFailures: 0,
  forecastLost: false,
  forecastWaitSince: null,
  // The last official reading and the last numbers of each model that stood on the page.
  shownReading: null,
  shownModels: null,
  // Set while the service has reported another scope and no reading has named the account yet.
  scopeCheck: null,
  claudeOverview: null,
  claudeAccount: "current",
  claudeRequest: 0,
  claudeTimeline: null,
  claudeSessions: null,
  claudeError: null,
  claudeTimer: null,
  claudeSlowLoadedAt: 0,
  claudeSnapshotKey: null,
  claudeSelection: 0,
  claudeRange: { hours: 24, bucket: 15, window: false },
  budgetFormDirty: false,
};

const $ = selector => document.querySelector(selector);

function readToken() {
  try {
    return sessionStorage.getItem("tokenscope-token") || "";
  } catch {
    return "";
  }
}

function readViewSession() {
  if (performance.getEntriesByType("navigation")[0]?.type !== "reload") return null;
  try { return sessionStorage.getItem("tokenscope-view-session-v1"); }
  catch { return null; }
}

function writeViewSession(value) {
  try { sessionStorage.setItem("tokenscope-view-session-v1", value); }
  catch { /* blocked session storage only loses reload continuity */ }
}

function writeProviderPreference(value) {
  try {
    localStorage.setItem(providerPreferenceKey, value);
  } catch {
    // A blocked storage area only loses the remembered tab.
  }
}

const noteBuild = watchBuild({ document, reload: () => location.reload() });

async function api(path, { timeoutMilliseconds = requestTimeoutMilliseconds, signal, ...options } = {}) {
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), timeoutMilliseconds);
  const ended = signal ? AbortSignal.any([signal, controller.signal]) : controller.signal;
  const send = () => fetch(path, {
    ...options,
    signal: ended,
    headers: {
      "X-TokenScope-Token": readToken(),
      "Content-Type": "application/json",
      ...(options.headers || {}),
    },
  });
  // The overview's first two answers were asked for before this file had arrived (first-reads.js).
  const first = window.takeFirstRead?.(path, options.headers);
  if (first) ended.addEventListener("abort", first.abort, { once: true });
  try {
    const response = await (first ? first.response.catch(send) : send());
    noteBuild(response);
    if (!response.ok) {
      let detail = "";
      try {
        const body = await response.json();
        detail = body?.error ? `：${body.error}` : "";
      } catch {
        detail = "";
      }
      const error = new Error(
        response.status === 401
          ? "此页面属于已结束的 TokenScope 实例，请从系统托盘重新打开仪表盘。"
          : `${response.status} ${response.statusText}${detail}`,
      );
      error.status = response.status;
      if (response.status === 401 && !signal) onLegacyUnauthorized?.();
      throw error;
    }
    return await response.json();
  } finally {
    clearTimeout(timeout);
  }
}

function escapeHtml(value) {
  return String(value ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
}

function formatDuration(minutes) {
  const value = minutes;
  if (!known(value) || value < 0) return "时长未知";
  if (value === 0) return "0 分钟";
  if (value < 1) return "不到 1 分钟";
  if (value < 60) return `约 ${Math.round(value)} 分钟`;
  if (value < 48 * 60) {
    const hours = value / 60;
    return `约 ${hours.toFixed(hours < 10 ? 1 : 0)} 小时`;
  }
  return `约 ${(value / 1440).toFixed(1)} 天`;
}

function formatClock(value) {
  if (value == null || value === "") return "未知";
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return "未知";
  const today = new Date();
  const sameDay = date.toDateString() === today.toDateString();
  return date.toLocaleString("zh-CN", sameDay
    ? { hour: "2-digit", minute: "2-digit" }
    : { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit" });
}

function formatRelative(value) {
  if (!value) return "未知";
  const date = new Date(value);
  const seconds = (Date.now() - date.getTime()) / 1000;
  if (!Number.isFinite(seconds)) return "未知";
  if (seconds < 0) {
    const ahead = Math.round(-seconds);
    if (ahead < 60) return `${Math.max(1, ahead)} 秒后`;
    const mins = Math.round(-seconds / 60);
    if (mins < 60) return `${mins} 分钟后`;
    const hrs = Math.round(-seconds / 3600);
    if (hrs < 24) return `${hrs} 小时后`;
    return `${Math.round(-seconds / 86400)} 天后`;
  }
  if (seconds < 60) return "刚刚";
  if (seconds < 3600) return `${Math.round(seconds / 60)} 分钟前`;
  if (seconds < 86400) return `${Math.round(seconds / 3600)} 小时前`;
  return `${Math.round(seconds / 86400)} 天前`;
}

function formatQuotaPercent(value) {
  if (!known(value)) return "未报告";
  return leftText(value) ?? Math.round(value * 10) / 10 + "%";
}

function formatQuotaPair(left, { exact = false } = {}) {
  if (!known(left) || left < 0 || left > 100) return { left: null, used: null };
  // A figure already uses leftText. Clean subtraction noise only for calculated balances.
  const n = exact ? left : Math.round(left * 1e9) / 1e9;
  if (left > 0 && n < 0.1) return { left: "<0.1%", used: ">99.9%" };
  if (left < 100 && n > 99.9) return { left: ">99.9%", used: "<0.1%" };
  const leftTenths = Math.round(n * 10);
  return { left: leftTenths / 10 + "%", used: (1000 - leftTenths) / 10 + "%" };
}

// ---------------------------------------------------------------- switch --

// The native collector and a T3 read do not share a health signal. Use the
// active renderer's state next to its own ledger time; never infer collection
// health from a successful HTTP request or from the Codex background poll.
function syncSourceStatus(options) {
  const link = $("#provider-reading");
  if (link.hidden) return;
  if (["overview", "deepseek"].includes(providerState.provider)) return syncOverviewStatus();
  const claude = providerState.provider === "claude";
  const badge = $("#provider-health");
  const overview = providerState.claudeOverview;
  const dataState = claude
    ? providerState.claudeError ? "failed" : overview && claudeReplaying(overview) ? "catching_up" : overview?.collector?.state
    : $("#t3-dashboard").dataset.state;
  const [label, severity] = ({
    watching: ["采集在线", "healthy"],
    catching_up: ["采集回放中", "stale"],
    degraded: ["采集受阻", "error"],
    not_started: ["未启动采集", "stale"],
    stopped: ["采集已停止", "stale"],
    ready: ["来源可读", "healthy"],
    partial: ["部分可读", "degraded"],
    not_found: ["未找到来源", "degraded"],
    failed: ["读取失败", "error"],
    unavailable: ["来源不可用", "error"],
  })[dataState] || [claude ? "采集待确认" : "来源待确认", "stale"];
  const time = $("#provider-freshness");
  // These pages have a native quota feed and a separate, sometimes much
  // slower detail feed. Label the time we can actually vouch for, and
  // never infer overall collector health from just one successful read.
  const route = activeGlanceView === "google" ? "/api/v1/t3/antigravity/observations"
    : activeGlanceView === "anthropic" ? "/api/v1/claude/scheme-b" : null;
  const quota = route && glanceStore?.header(route);
  const outcome = route && glanceStore?.outcome(route);
  if (quota || outcome?.status === "failed" || outcome?.status === "unavailable") {
    const failed = quota?.refreshState === "failed" || outcome?.status === "failed";
    const missing = quota?.coverage === "unavailable" || outcome?.status === "unavailable";
    const expired = quota?.validUntil && Date.parse(quota.validUntil) <= Date.now();
    const impaired = ["failed", "degraded", "stopped", "not_found", "unavailable"].includes(dataState);
    const busy = quota?.refreshPending || quota?.refreshState === "refreshing";
    const warming = busy && missing && !failed && outcome?.status !== "unavailable";
    const gaps = missing ? [] : quotaGaps(activeGlanceView, quota);
    const mark = failed ? "额度刷新失败" : warming ? "首次读取" : missing ? "额度暂缺" : expired ? "读数已过期"
      : impaired ? label : gaps[0] || "快照已更新";
    const level = failed ? "error" : missing || expired ? "stale"
      : impaired ? severity : gaps.length ? "degraded" : "healthy";
    const checking = busy && !failed && !expired && !missing;
    const title = checking ? "正在后台核对新读数" : mark;
    const reading = warming ? "等待读数" : quota ? (failed || expired || missing ? "上次 " : "") + formatClock(quota.asOf) : "暂无读数";
    const purpose = $("#provider-reading-label");
    const className = "status-pill " + level;
    const href = claude ? "#claude-account-scope" : "#t3-sources";
    const aria = [mark, "额度快照", reading, checking && "后台核对", claude ? "查看账户和采集范围" : "查看本机来源"].filter(Boolean).join(" · ");
    if ((globalThis.__tsI18n?.sourceAttr?.(link, "title") ?? link.title) !== title) link.title = title;
    if ((globalThis.__tsI18n?.sourceText(purpose) ?? purpose.textContent) !== "额度快照") purpose.textContent = "额度快照";
    if ((globalThis.__tsI18n?.sourceText(time) ?? time.textContent) !== reading) time.textContent = reading;
    if ((globalThis.__tsI18n?.sourceText(badge.lastElementChild) ?? badge.lastElementChild.textContent) !== mark) badge.lastElementChild.textContent = mark;
    if (badge.className !== className) badge.className = className;
    if (link.getAttribute?.("href") !== href && link.href !== href) link.href = href;
    if ((globalThis.__tsI18n?.sourceAttr?.(link, "aria-label") ?? link.getAttribute?.("aria-label")) !== aria) link.setAttribute("aria-label", aria);
    return;
  }
  if (options?.switched) {
    if (claude) {
      const fallback = providerState.claudeOverview
        ? formatClock(providerState.claudeOverview.generatedAt)
        : providerState.claudeError ? "读取失败" : "读取中";
      if (time.textContent !== fallback) time.textContent = fallback;
    } else if (!["ready", "partial"].includes(dataState)) {
      const fallback = ["failed", "unavailable", "not_found"].includes(dataState) ? "读取失败" : "读取中";
      if (time.textContent !== fallback) time.textContent = fallback;
    }
  }
  link.title = label;
  const display = (globalThis.__tsI18n?.sourceText(time) ?? time.textContent) === label ? (claude ? "采集待确认" : "来源不可用") : label;
  if (badge.lastElementChild.textContent !== display) badge.lastElementChild.textContent = display;
  badge.className = "status-pill " + severity;
  link.href = claude ? "#claude-account-scope" : "#t3-sources";
  link.setAttribute("aria-label", claude ? "查看当前账户和采集范围" : "查看本机来源明细");
}

// What the first cards of the open page lack, in the words of the cards.
function quotaGaps(view, header) {
  const figures = pageFigures.current;
  if (!figures) return header?.coverage === "partial" ? ["部分读数"] : [];
  const reasons = partialWhy(header?.coverage, header?.reasons), word = code => t3Glance.glanceReason?.(code) ?? code;
  if (view === "google") return googleGaps(figures, reasons, word);
  if (view !== "anthropic") return [];
  // The reasons are those of both accounts. An account that is not signed in here has no figure and lacks nothing.
  const named = [["school", "机构"], ["personal", "个人"]].filter(([slot]) => figures.all().some(row => row.provider === "anthropic" && row.slot === slot))
    .flatMap(([slot, name]) => claudeGaps(figures, slot).map(gap => name + gap));
  return [...named, ...claudeGaps(null, null, reasons, word)];
}

function controlsFor(renderer, supplier) {
  if (renderer === "deepseek") return "deepseek-view";
  if (renderer === "overview") return "overview-dashboard";
  if (renderer === "codex") return "dashboard-grid";
  if (renderer === "claude") return $("#anthropic-view") ? "anthropic-view claude-dashboard" : "claude-dashboard";
  return supplier === "google" && $("#google-view") ? "google-view t3-dashboard" : "t3-dashboard";
}

function switchRoot(id) {
  return document.getElementById(id === "overview" ? "overview-dashboard"
    : id === "openai" ? "dashboard-grid" : id === "t3-source" ? "t3-dashboard" : id + "-view");
}

function rememberGlanceScroll(previous, position) {
  if (!previous) return false;
  const lower = switchRoot(previous)?.querySelector(previous === "openai" ? "#realtime" : '[data-slot="r2b"]');
  if (!lower || position <= lower.getBoundingClientRect().bottom + position) {
    glanceScroll.delete(previous);
    return false;
  }
  glanceScroll.set(previous, position);
  return true;
}

function applyProvider(selection, { persist = true } = {}) {
  // The selected supplier determines whose activity we count. The renderer
  // only identifies the underlying ledger, never the supplier or quota pool.
  const previous = providerState.provider;
  const previousView = activeGlanceView;
  const t0 = performance.now();
  const position = window.scrollY;
  let belowFold = rememberGlanceScroll(previousView, position);
  const [key, source] = selection.split(":");
  const crossSource = key === "all" || key === "other";
  const valid = Object.hasOwn(suppliers, key) && (key !== "overview" || $("#overview-dashboard"));
  const supplier = crossSource || valid ? key : $("#overview-dashboard") ? "overview" : "openai";
  const channel = suppliers[supplier];
  const t3Source = crossSource || (source === "t3" && ["openai", "anthropic"].includes(supplier));
  const renderer = t3Source ? "t3" : channel.ledger;
  const viewId = renderer === "t3" && supplier !== "google" ? "t3-source" : supplier;
  // A short view can clamp a deep landing above its fold. A direct return
  // still belongs to the original deep switch, unless the user scrolled.
  belowFold ||= clampedGlanceScroll?.view === previousView && clampedGlanceScroll.from === viewId
    && clampedGlanceScroll.position === position;
  const picker = $("#usage-source");
  // Retain the active option (and the native popup's keyboard position)
  // while moving between two entries that share the same set of sources.
  const optionGroup = channel ? supplier : "reconciliation";
  if (picker.dataset.group !== optionGroup) {
    const options = channel ? [new Option(channel.source, supplier)] : [];
    if (channel && ["codex", "claude"].includes(channel.ledger)) options.push(new Option("T3 记录", supplier + ":t3"));
    options.push(new Option("跨供应商核对", "all"), new Option("其他与未归属", "other"));
    picker.replaceChildren(...options);
    picker.dataset.group = optionGroup;
  }
  picker.value = t3Source && !crossSource ? supplier + ":t3" : supplier;
  $("#source-picker").hidden = false;
  $("#t3-quota-link").hidden = supplier !== "google";
  $("#t3-home-link")?.setAttribute("href", supplier === "google" ? "#gg-r1a" : "#t3-title");
  for (const link of document.querySelectorAll("[data-google-nav]")) link.hidden = supplier !== "google";
  const sourceName = picker.selectedOptions[0].textContent;
  const scope = supplier === "overview" ? "总览 · 四家" : channel ? channel.name + " · " + sourceName : sourceName + " · T3 记录";
  picker.setAttribute("aria-controls", controlsFor(renderer, supplier));
  if (crossSource) picker.setAttribute("aria-current", "page");
  else picker.removeAttribute("aria-current");
  const current = $("#current-scope");
  if (current.textContent !== scope) current.textContent = scope;
  for (const group of document.querySelectorAll("[data-nav]")) group.hidden = group.dataset.nav !== renderer;

  if (previous === "claude" && renderer !== "claude") endClaudeLook();
  providerState.supplier = supplier;
  providerState.provider = renderer;
  glanceViews?.get(viewId)?.render("switch");
  if (renderer === "codex") renderForecast();

  activeGlanceView = viewId;
  const body = document.body;
  body.dataset.supplier = supplier;
  body.dataset.provider = renderer;
  if (viewId === "t3-source") delete body.dataset.providerView;
  else body.dataset.providerView = viewId;
  for (const id of ["overview", "anthropic", "google", "deepseek"]) {
    const root = switchRoot(id);
    if (root) root.hidden = viewId !== id;
  }
  $("#dashboard-grid").hidden = renderer !== "codex";
  $("#provider-reading").hidden = renderer === "codex";
  $("#provider-reading-label").textContent = renderer === "deepseek" ? "DeepSeek" : renderer === "overview" ? "总览" : renderer === "t3" ? "T3" : "Claude 账本";
  $(".collector-link").hidden = renderer !== "codex";
  $("#claude-dashboard").hidden = renderer !== "claude";
  t3Dashboard?.setActive(renderer === "t3", supplier);
  for (const button of document.querySelectorAll("#provider-switch [data-provider]")) {
    const selected = button.dataset.provider === supplier;
    button.setAttribute("aria-selected", String(selected));
    if (selected) button.setAttribute("aria-current", "page");
    else button.removeAttribute("aria-current");
    button.classList.toggle("active", selected);
    button.tabIndex = selected || (crossSource && button === ($("#provider-switch [data-provider=overview]") || $("#provider-switch [data-provider=openai]"))) ? 0 : -1;
    const view = selected ? renderer : suppliers[button.dataset.provider].ledger;
    button.setAttribute("aria-controls", controlsFor(view, button.dataset.provider));
  }
  document.title = scope + " · TokenScope";
  if (persist) writeProviderPreference(picker.value);
  writeViewSession(picker.value);
  const root = switchRoot(viewId);
  // The scroll position below and the first frame need the OpenAI cards in their places.
  if (renderer === "codex" && previous !== "codex") window.dispatchEvent(new Event("tokenscope:codex-shown"));
  if (viewId !== previousView) {
    const generation = glanceStore?.bumpSelection("provider.view");
    glanceShell?.markSwitching(root);
    clampedGlanceScroll = null;
    if (belowFold) {
      const maxScrollTop = Math.max(0, document.documentElement.scrollHeight - window.innerHeight);
      const desired = glanceScroll.get(viewId) ?? position;
      window.scrollTo({ top: Math.min(desired, maxScrollTop), behavior: "instant" });
      if (desired > maxScrollTop) clampedGlanceScroll = { view: viewId, from: previousView, position: window.scrollY };
    } else if (previousView && position > 0) {
      window.scrollTo({ top: 0, behavior: "instant" });
    }
    glanceViews?.get(previousView)?.deactivate();
    glanceViews?.get(viewId)?.activate();
    const stillSelected = () => activeGlanceView === viewId
      && glanceStore?.selection("provider.view") === generation;
    requestAnimationFrame(() => {
      if (stillSelected()) glanceShell?.clearSwitching(root);
      requestAnimationFrame(() => {
        if (root && stillSelected()) root.dataset.switchMs = String(performance.now() - t0);
      });
    });
  }
  syncGlanceAlignment();
  if (renderer !== "codex") syncSourceStatus({ switched: true });
  clearTimeout(providerState.forecastTimer);
  clearTimeout(providerState.claudeTimer);
  clearTimeout(providerState.resetTimer);
  if (renderer !== "codex") stopOpeningCheck();
  if (previous === "claude" && previous !== providerState.provider) ++providerState.claudeRequest;
  if (providerState.provider === "claude") {
    void refreshClaude({ force: true, fromT3: previous === "t3" });
  } else if (providerState.provider === "codex") {
    if (previous !== "codex") window.dispatchEvent(new Event("tokenscope:codex-selected"));
    openForecast();
    void refreshLedgerChange();
  }
  if (previousView) queueMicrotask(() => void revalidateGlance(viewId, "switch"));
  else if (readsOverview(viewId)) void glanceStore?.request(overviewRoute);
  if (viewId === "overview" && typeof scheduleHarnessesMount === "function") scheduleHarnessesMount();
}

function initializeProviderSwitch() {
  const switcher = $("#provider-switch");
  if (!switcher) return;
  if (viewMode !== "full") {
    switcher.hidden = true;
    $("#compact-providers").hidden = viewMode !== "compact";
    document.title = "OpenAI · Codex " + (viewMode === "compact" ? "紧凑视图" : "悬浮视图") + " · TokenScope";
    return;
  }
  switcher.hidden = false;
  const statusChanges = new MutationObserver(syncSourceStatus);
  statusChanges.observe($("#provider-freshness"), { childList: true });
  statusChanges.observe($("#t3-dashboard"), { attributes: true, attributeFilter: ["data-state"] });
  const overview = $("#overview-dashboard");
  if (overview) statusChanges.observe(overview, { attributes: true, attributeFilter: ["data-state"] });
  $("#usage-source").addEventListener("change", event => applyProvider(event.target.value));
  for (const [summaryId, chartId] of [["#quota-history-summary", "#quota-history-chart"], ["#history-summary", "#history-chart"]]) {
    $(summaryId)?.addEventListener("focus", () => {
      $(chartId)?.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }));
    });
  }
  switcher.addEventListener("click", event => {
    const button = event.target.closest("[data-provider]");
    if (button) applyProvider(button.dataset.provider);
  });
  const prefetch = event => {
    const id = event.target.closest("#provider-switch [data-provider]")?.dataset.provider;
    if (id && id !== activeGlanceView) void prefetchGlance(id);
  };
  switcher.addEventListener("pointerover", prefetch);
  switcher.addEventListener("focusin", prefetch);
  switcher.addEventListener("keydown", event => {
    if (!["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) return;
    const tabs = [...switcher.querySelectorAll("[data-provider]")];
    const index = tabs.indexOf(event.target);
    const next = event.key === "Home" ? 0 : event.key === "End" ? tabs.length - 1
      : (index + (event.key === "ArrowRight" ? 1 : -1) + tabs.length) % tabs.length;
    applyProvider(tabs[next].dataset.provider);
    tabs[next].focus({ preventScroll: true });
    event.preventDefault();
  });
  // A compact/overlay drill-through opens this supplier only. It must not
  // overwrite the user's preferred source in the regular dashboard.
  const address = new URL(location.href);
  const requested = address.searchParams.get("supplier");
  const fromCompact = Object.hasOwn(suppliers, requested);
  const remembered = readViewSession();
  const [key, source] = remembered?.split(":") ?? [];
  const restorable = ["all", "other"].includes(key) || (Object.hasOwn(suppliers, key)
    && (source === undefined || (source === "t3" && ["openai", "anthropic"].includes(key))));
  applyProvider(fromCompact ? requested : restorable ? remembered : "overview", { persist: false });
  // The OpenAI charts read at once only on a page that opens on them.
  if (providerState.provider === "codex") window.dispatchEvent(new Event("tokenscope:codex-opened"));
  if (fromCompact) {
    address.searchParams.delete("supplier");
    history.replaceState(history.state, "", address);
  }
}

// The two time ranges are independent. Use the server's signed differences,
// including negative corrections; neither the active total nor a missing source is a delta.
function ledgerTime(value) {
  const time = Date.parse(value);
  return known(time) ? new Date(time).toLocaleString("zh-CN",{
    year:"numeric",month:"2-digit",day:"2-digit",hour:"2-digit",minute:"2-digit",hourCycle:"h23",
  }) : "时间未报告";
}

function ledgerDelta(value) {
  return known(value) ? (value>0 ? "+" : "") + number(value) : "差额未报告";
}

function ledgerPeriod(label,period) {
  if (!period) return `<section><h3>${label}</h3>服务未返回该时段的对账结果</section>`;
  const from = period.from == null ? "首条记录" : ledgerTime(period.from);
  const rows = (period.sources || []).map(row=>
    `<tr><th scope="row">${escapeHtml(row.label || row.key || "来源未标记")}</th><td>${number(row.events)}</td><td>${ledgerDelta(row.deltaTokens)}</td></tr>`);
  return `<section class="ledger-period">
    <div class="ledger-period-head"><h3>${label}</h3><b>${ledgerDelta(period.deltaTokens)} Token</b></div>
    <div class="ledger-range">${from} 至 ${ledgerTime(period.to)}</div>
    <dl>${[["第 1 代",period.generation1Tokens],["第 2 代",period.generation2Tokens],["当前生效",period.activeTokens]]
      .map(([title,v])=>`<div><dt>${title}</dt><dd>${number(v)}</dd></div>`).join("")}</dl>
    <table aria-label="${label}来源分解"><thead><tr><th>来源</th><th>事件数</th><th>差额（Token）</th></tr></thead>
    <tbody>${rows.join("") || '<tr><td colspan="3">服务未列出来源明细</td></tr>'}</tbody>
    <tfoot><tr><th scope="row" colspan="2">未解释差额</th><td>${ledgerDelta(period.residualTokens)}</td></tr></tfoot></table>
  </section>`;
}

function ledgerMarkup(data) {
  const state = {not_switched:"尚未切换",switched:"已切换",rolled_back:"已回退"}[data.switchState] || "切换状态未报告";
  const at = data.switchState === "not_switched" ? "" : " · "+ledgerTime(data.switchedAt);
  const generation = [1,2].includes(data.activeLedgerGeneration) ? "第 "+data.activeLedgerGeneration+" 代" : "代际未报告";
  return `<div class="ledger-headline"><b>当前生效：${generation}</b><span>${state}${at}</span>
    <span>生成于 ${ledgerTime(data.generatedAt)} · 日界 ${escapeHtml(data.timeZone || "未报告")}</span></div>
    <p>${escapeHtml(data.explanation || "服务未返回历史总量变化原因。")}</p>
    <p class="ledger-formula">差额 = 第 2 代 − 第 1 代，单位为 Token。正数是补计，负数是扣减。</p>
    <div class="ledger-periods">${ledgerPeriod("全期",data.lifetime)}${ledgerPeriod("近 7 天（含今天）",data.last7Days)}</div>`;
}

async function refreshLedgerChange(force = false) {
  if (viewMode === "overlay" || document.hidden || providerState.provider !== "codex"
      || !$("#ledger-details")?.open || providerState.ledgerLoading) return;
  if (!force && Date.now() - providerState.ledgerAttempt < 15*60*1000) return;
  const body = $("#ledger-change-body"), badge = $("#ledger-change-status"), button = $("#ledger-change-refresh");
  providerState.ledgerAttempt = Date.now();
  providerState.ledgerLoading = button.disabled = true;
  badge.textContent = providerState.ledgerSuccess ? "刷新中 · 保留上次对账" : "正在对账";
  badge.className = "source-badge partial";
  try {
    const result = await api("/api/v1/codex/response-ledger/change",{timeoutMilliseconds:120000});
    if (result?.schemaVersion !== 1) throw new Error("版本不匹配");
    body.innerHTML = ledgerMarkup(result);
    providerState.ledgerSuccess = true;
    badge.textContent = "已读取两代账本";
    badge.className = "source-badge exact";
  } catch (error) {
    const issue = error.status === 404 ? "当前版本不支持对账" : "对账失败";
    badge.textContent = providerState.ledgerSuccess ? issue + " · 保留上次结果" : issue;
    if (!providerState.ledgerSuccess) body.textContent = "尚未取得两代用量及来源差额，可重新刷新对账。";
  } finally {
    providerState.ledgerLoading = button.disabled = false;
  }
}

// -------------------------------------------------------- Codex capacity --

let openingCheck;
function stopOpeningCheck() {
  clearTimeout(openingCheck?.timer);
  openingCheck?.controller.abort();
  openingCheck = null;
}

function openForecast() {
  void refreshForecast();
  if (openingCheck || !providerState.forecastLoading || document.hidden || openingQuote() ||
      (providerState.forecast && !forecastIssue(providerState.forecast))) return;
  // The independent account receipt can follow the percentage by one
  // collector pass. Recheck a missing preview once during this opening.
  const check = { controller: new AbortController(), request: providerState.forecastRequest };
  openingCheck = check;
  const current = () => openingCheck === check && providerState.forecastRequest === check.request &&
    providerState.provider === "codex" && providerState.forecastLoading && !document.hidden && !openingQuote();
  const read = async retry => {
    if (!current()) return;
    try {
      const {lead, preview} = await api("/api/v1/analytics/quota-preview",
        {cache:"no-store", priority:"high", signal:check.controller.signal});
      if (!current() || !lead || lead.isStale || lead.isLastGood || lead.hasConflict ||
          !capacityPercent(lead.usedPercent) || !(Date.parse(lead.resetsAt) > Date.now())) return;
      if (!preview && retry && ["codex_jsonl","codex_app_server_v2"].includes(lead.source) &&
          Date.parse(lead.observedAt) <= Date.now() && Date.now() - Date.parse(lead.observedAt) < 15*60000) {
        check.timer = setTimeout(() => void read(false), 2000);
        return;
      }
      const opening = {lead,preview,windows:[lead],remainingPercent:100-lead.usedPercent};
      if (!previewCapacity(opening)) return;
      confirmAccount(lead);
      providerState.openingQuote = opening;
      renderForecast();
    } catch {
      // The full request owns errors and retry controls.
    }
  };
  void read(true);
}

// Opening the panel during a warm-up should join that read. An explicit
// retry or a change of service, account or window always reads anew.
let forecastRead;
function readCodexForecast(force = false, prewarm = false) {
  const fence = glanceStore?.fence();
  const current = liveQuota.current;
  // New usage rows arrive much faster than a full forecast. With the same
  // verified live quota, join just the in-flight read, never a settled result.
  // Unbound meters still need the exact same ledger generation.
  const owner = currentBalanceAvailable() && verifiedAccount(current?.lead);
  const key = JSON.stringify([fence?.bootId, fence?.scopeEpoch, owner, current?.key,
    owner && current?.key ? null : fence?.inputRevisions?.codex]);
  if (!force && forecastRead?.key === key) {
    const shared = forecastRead;
    if (!shared.prewarm || prewarm) return shared.promise;
    // A warm-up may answer with a forecast from before it was asked. A page being opened may not.
    return shared.promise.then(data =>
      Date.parse(data?.generatedAt) >= shared.startedAt ? data : readCodexForecast(true));
  }
  const read = { key, prewarm, startedAt: Date.now(), promise: api("/api/v1/analytics/quota-forecast?provider=codex",
    prewarm ? {cache:"no-store", headers:{"X-TokenScope-Prewarm":"1"}} : {cache:"no-store"}) };
  forecastRead = read;
  const clear = () => { if (forecastRead === read) forecastRead = null; };
  read.promise.then(clear, clear);
  return read.promise;
}

async function refreshForecast({ recheck = false, manual = false } = {}) {
  const panel = $("#model-forecast-panel");
  if (!panel || providerState.provider !== "codex" || document.hidden || (providerState.forecastLoading && !recheck)) return;
  clearTimeout(providerState.forecastTimer);
  const comparison = $("#model-comparison");
  if (accountChanged() || liveDifference(providerState.forecast) === "account") forgetForecast();
  if (!readToken()) {
    ++providerState.forecastRequest;
    providerState.forecastLoading = false;
    panel.removeAttribute("aria-busy");
    comparison?.removeAttribute("aria-busy");
    providerState.forecastError = "请从系统托盘重新打开仪表盘";
    renderForecast();
    return;
  }
  const request = providerState.forecastRequest = (providerState.forecastRequest || 0) + 1;
  stopOpeningCheck();
  const current = () => request === providerState.forecastRequest;
  if (!providerState.forecastLoading) providerState.forecastWaitSince = Date.now();
  providerState.forecastLoading = true;
  providerState.manualForecast = manual;
  panel.setAttribute("aria-busy", "true");
  comparison?.setAttribute("aria-busy", "true");
  renderForecast();
  try {
    const result = await readCodexForecast(recheck || manual);
    if (!current()) return;
    const problem = forecastProblem(result);
    if (!problem) acceptForecast(result);
    else {
      providerState.forecastError = problem;
      providerState.forecastFailures++;
    }
  } catch (error) {
    if (!current()) return;
    providerState.forecastFailures++;
    providerState.forecastLost = error.status === 401;
    providerState.forecastError = error.status === 404 ? "本机服务未提供新版可用容量"
      : error.status === 401 ? "实例已结束，请从托盘重新打开"
      : error.name === "AbortError" ? "容量请求超时" : "容量读取失败";
  }
  providerState.forecastLoading = false;
  providerState.forecastWaitSince = null;
  stopOpeningCheck();
  if (!newerModelReading(previewCapacity(providerState.openingQuote), providerState.forecast))
    providerState.openingQuote = null;
  panel.removeAttribute("aria-busy");
  comparison?.removeAttribute("aria-busy");
  if (providerState.provider === "codex") {
    const data = providerState.forecast;
    const remaining = [Date.parse(data?.generatedAt) + forecastRefreshMilliseconds, Date.parse(data?.window?.resetsAt)]
      .map(t=>t-Date.now()).filter(ms=>ms>0);
    providerState.forecastTimer = setTimeout(refreshForecast, Math.min(forecastRefreshMilliseconds,...remaining));
  }
  if (!recheck && !providerState.forecastError && liveDifference(providerState.forecast)) syncLiveForecast();
  else renderForecast();
}

function forgetShown() {
  providerState.shownReading = null;
  providerState.shownModels = null;
}

function acceptForecast(result) {
  const before=verifiedAccount(providerState.forecast?.window), after=verifiedAccount(result.window);
  if (before && after && before!==after) forgetForecast();
  // An answer of the new scope speaks for itself, also when it cannot name the account.
  else if (providerState.scopeCheck && !after) forgetShown();
  providerState.scopeCheck = null;
  providerState.forecast = result;
  lastReplies?.put("codex-forecast", result);
  providerState.forecastSuccess = Date.now();
  providerState.forecastError = null;
  providerState.forecastFailures = 0;
  providerState.forecastLost = false;
}

// A complete conversion can take many seconds. Until this look has its own, the page shows the last one by its time.
function recallForecast() {
  const last = lastReplies.take("codex-forecast");
  if (!last || forecastProblem(last)) return;
  providerState.forecast = last;
  providerState.forecastSuccess = Date.parse(last.generatedAt);
}

// The first reading that names its account decides whose numbers may stay.
function confirmAccount(reading) {
  const account = verifiedAccount(reading);
  if (!account) return;
  const owner = verifiedAccount(providerState.forecast?.window) ?? verifiedAccount(providerState.shownReading?.win);
  if (owner ? owner !== account : providerState.scopeCheck) forgetForecast();
  providerState.scopeCheck = null;
}

// Only another account takes the numbers off the page like this.
function forgetForecast() {
  stopOpeningCheck();
  forgetShown();
  providerState.openingQuote = null;
  providerState.forecast = null;
  providerState.forecastSuccess = null;
  providerState.forecastFailures = 0;
  providerState.recomputedFor = null;
  providerState.scopeCheck = null;
}

// The service reads other accounts than before, which may concern any supplier. Until a reading names the
// OpenAI account its numbers stay with that remark; a reading of another account replaces them.
function resetForecastScope() {
  ++providerState.forecastRequest;
  clearTimeout(providerState.forecastTimer);
  stopOpeningCheck();
  providerState.forecastLoading = false;
  providerState.forecastWaitSince = null;
  providerState.forecastIdentity = null;
  providerState.forecastError = null;
  providerState.openingQuote = null;
  providerState.recomputedFor = null;
  if (providerState.forecast || providerState.shownReading) providerState.scopeCheck = { since: Date.now() };
  // Also invalidate the lightweight reading held by the legacy dashboard.
  // A reply started before this switch cannot restore its previous owner.
  liveQuota.current = null;
  liveQuota.measured = null;
  window.dispatchEvent?.(new Event("tokenscope:quota-scope-changed"));
  if (providerState.provider === "codex") renderForecast();
}

// The schema number stayed at 2. Only capacity v1 is eligible as last-good.
function forecastProblem(data) {
  const problem = capacityPayloadProblem(data);
  if (problem) return problem;
  const win = data.window;
  if (liveDifference(data) === "account") return "账户已切换，等待当前账户读数";
  const previous = providerState.forecast;
  const old = previous?.window;
  if (Date.parse(data.generatedAt) < Date.parse(previous?.generatedAt)
    || (win.windowKey && old?.windowKey && sameQuotaSlot(win, old)
      && win.accountKey === old.accountKey && win.plan === old.plan
      && Date.parse(win.observedAt) < Date.parse(old.observedAt))) {
    return "返回的容量早于上次读数，等待更新";
  }
  return null;
}

function accountChanged() {
  const next = verifiedAccount(liveQuota.current?.lead);
  if (!next) return false;
  const previous = providerState.forecastIdentity;
  providerState.forecastIdentity = next;
  return !!previous && previous !== next;
}

function accountScope(win) {
  const identity = verifiedAccount(win);
  const lead = verifiedAccount(liveQuota.current?.lead);
  if (identity && lead && identity === lead) return "账户已核对";
  return identity && !lead ? "按已核账户读数 · 最新轮询未核户" : "按本机窗口 · 账户未核对";
}

function liveLead(win) {
  const live = liveQuota.current;
  if (!live?.lead) return null;
  return sameQuotaSlot(live.lead, win) ? live.lead : live.windows?.find(row => sameQuotaSlot(row, win)
    && (!verifiedAccount(row) || verifiedAccount(row) === (verifiedAccount(win) || verifiedAccount(live.lead))));
}

const liveRemaining = lead => lead === liveQuota.current?.lead ? liveQuota.current.remainingPercent
  : capacityPercent(lead?.usedPercent) ? 100 - lead.usedPercent : null;

function liveDifference(data) {
  const win = data?.window, live = liveQuota.current;
  if (!win?.windowKey || !live?.lead) return null;
  const fromRing = verifiedAccount(live.lead), fromForecast = verifiedAccount(win);
  if (fromRing && fromForecast && fromRing !== fromForecast) return "account";
  const lead = liveLead(win);
  if (!lead) return "window";
  if (lead.planType && lead.planType !== "unknown" && win.plan && win.plan !== "unknown" && lead.planType !== win.plan) return "plan";
  if (Date.parse(lead.observedAt) < Date.parse(win.observedAt)) return null;
  // Polling can report several reset seconds in one server-certified cluster.
  const reset = Date.parse(lead.resetsAt);
  if (known(reset) && win.resetsAt && reset !== Date.parse(win.resetsAt) &&
      (reset <= Date.now() || reset % 1000 !== 0 || !fromForecast || verifiedAccount(lead) !== fromForecast ||
       !Array.isArray(data.diagnostics?.rawResetSeconds) || !data.diagnostics.rawResetSeconds.includes(reset/1000))) return "reset";
  if (lead.isStale || lead.isLastGood || lead.hasConflict || (lead.windowName && !known(reset))) return "unverified";
  return otherRemaining(win, lead) ? "remaining" : null;
}

function otherRemaining(win, lead) {
  const remaining = liveRemaining(lead);
  return capacityPercent(remaining) && (!capacityPercent(win.remainingPercent) || Math.abs(remaining - win.remainingPercent) > 1e-9);
}

// At most one immediate recomputation per observed reading. Cached responses
// that still lag the ring do not trigger a tight loop.
function syncLiveForecast() {
  if (providerState.provider !== "codex" || document.hidden) return;
  const live = liveQuota.current, diff = accountChanged() ? "account" : liveDifference(providerState.forecast);
  if (diff === "account") forgetForecast();
  else confirmAccount(live?.lead);
  if (live && ["account","reset","plan","remaining"].includes(diff) && providerState.recomputedFor !== live.key) {
    providerState.recomputedFor = live.key;
    void refreshForecast({recheck:true});
  } else renderForecast();
}

function forecastGap(data, available) {
  if (!data) return "等待容量";
  const win = data.window;
  if (!win?.windowKey || !win.resetsAt || win.phase === "no_window") {
    return capacityPercent(win?.usedPercent) ? "官读缺重置时刻" : "未读到官方窗口";
  }
  return (available ?? data.capacity?.models?.some(row => row.fullTokens || row.remainingTokens)) ? "" : "仅官方百分比";
}

// Another account, plan or period: the numbers of the reply are not the present ones any more and leave
// their place. For every other reason they stay, with their own time, until newer ones arrive.
const endedText = Object.freeze({ account:"正在读取新账户", plan:"套餐已变，等新读数", reset:"已重置，等新读数" });
const issueText = Object.freeze({ ...endedText, conflict:"来源不一致", updated:"等新读数",
  expired:"等新读数", unverified:"待核对" });
const readingLifetimeMilliseconds = 15 * 60000;
// Two sources can report the end of one period with some seconds between them.
const samePeriod = (a, b) => Math.abs(Date.parse(a) - Date.parse(b)) <= 120000;

function forecastIssue(data, error) {
  if (!data) return "";
  const win = data.window, lead = liveLead(win ?? {});
  let diff = liveDifference(data);
  if (diff === "account" || diff === "plan") return diff;
  if (win?.phase === "reset_pending" || Date.parse(win?.resetsAt) <= Date.now()) return "reset";
  if (diff === "reset") {
    // Of two ends of one period the earlier one counts. An old period that ended says nothing about this one.
    const same = samePeriod(lead.resetsAt, win.resetsAt), over = Date.parse(lead.resetsAt) <= Date.now();
    if (same === over) return "reset";
    if (over) diff = "unverified";
    else diff = otherRemaining(win, lead) ? "remaining" : null;
  }
  if (!win?.windowKey || !win?.resetsAt || win.phase === "no_window") return "gap";
  if (win.hasConflict || win.phase === "conflict") {
    return currentBalanceAvailable(data) && sameQuotaSlot(win, liveQuota.current.lead) ? "updated" : "conflict";
  }
  if (diff === "remaining") return "changed";
  if (win.freshness?.state === "stale" || win.phase === "stale"
    || Date.now() - Date.parse(win.observedAt) >= readingLifetimeMilliseconds) return "expired";
  if (diff === "unverified") return "unverified";
  if (error) return "failed";
  return Date.now() - Date.parse(data.generatedAt) >= forecastRefreshMilliseconds ? "aged" : "";
}

// An earlier reply can lend its numbers to the page while they are of the account, plan and period of the
// present one.
function stillStands(reply, present) {
  const old = reply?.window, win = present?.window;
  if (!old || Object.hasOwn(endedText, forecastIssue(reply))) return false;
  if (!win?.windowKey || reply === present) return true;
  const a = verifiedAccount(old), b = verifiedAccount(win) ?? (win.hasConflict && win.accountKeySource === "codex_account_id" ? win.accountKey : null);
  return sameQuotaSlot(old, win) && (!a || !b || a === b) && (!old.plan || !win.plan || old.plan === win.plan)
    && (!win.resetsAt || !old.resetsAt || samePeriod(old.resetsAt, win.resetsAt));
}

// The reply is of a period that is over. A reading that was shown for the one after it is still the last there is.
function ofNextPeriod(reply, over) {
  const now = reply?.window, win = over?.window, account = verifiedAccount(now ?? {});
  return Boolean(now && win && account) && account === verifiedAccount(win) && sameQuotaSlot(now, win) && (!now.plan || !win.plan || now.plan === win.plan)
    && Date.parse(now.resetsAt) > Date.now() && Date.parse(now.resetsAt) - Date.parse(win.resetsAt) > 120000;
}

function amount(value, digits = 1) {
  if (!known(value)) return "未报告";
  if (value !== 0 && Math.abs(value) < 10 ** -digits) return value.toPrecision(2);
  return value.toLocaleString("zh-CN", { maximumFractionDigits: digits });
}

function currentBalanceAvailable(data) {
  const live=liveQuota.current, lead=live?.lead;
  if (!lead || lead.isStale || lead.isLastGood || lead.hasConflict || !capacityPercent(live.remainingPercent) ||
      !(Date.parse(lead.resetsAt)>Date.now()) || !(Date.parse(lead.observedAt) <= Date.now()) ||
      Date.now()-Date.parse(lead.observedAt) >= 15*60000) return false;
  if (blocksQuotaFallback(data?.window, lead)) return false;
  return !(Array.isArray(data?.unanchoredWindows) && data.unanchoredWindows.some(w=>w && w.windowName===lead.windowName && w.windowMinutes===lead.windowMinutes
    && w.limitId===(lead.limitId || "codex") && !(Date.parse(lead.observedAt)>Date.parse(w.observedAt))));
}

function blocksQuotaFallback(win, reading) {
  if (!(win?.hasConflict || win?.phase === "conflict") || !reading || !sameQuotaSlot(win, reading)) return false;
  const owner = verifiedAccount(reading);
  if (owner && win.accountKeySource === "codex_account_id" && win.accountKey && win.accountKey !== owner) return false;
  return !(Date.parse(reading.observedAt) > Date.parse(win.observedAt));
}

// The newest official percentage that can be trusted. One that is late, disputed or missing leaves the last
// trusted one of the same account, plan and period in its place, marked as the last.
function officialCapacityRead(data, issue, full) {
  const win = data?.window;
  const own = win?.windowKey && capacityPercent(win.remainingPercent) && !Object.hasOwn(endedText, issue)
    && !["conflict", "updated"].includes(issue) ? { win, remaining: win.remainingPercent, reply: data } : null;
  if (own && ["", "aged"].includes(issue)) return own;
  const live = currentBalanceAvailable(data) ? { win: liveQuota.current.lead, remaining: liveQuota.current.remainingPercent,
    reply: { window: { ...liveQuota.current.lead, plan: liveQuota.current.lead.planType, windowKey: "live", remainingPercent: liveQuota.current.remainingPercent } } } : null;
  if (live && (!own || issue === "changed" || Date.parse(live.win.observedAt) > Date.parse(own.win.observedAt))) return live;
  if (own && issue === "failed") return own;
  const last = [own, providerState.shownReading].filter(row => row && (stillStands(row.reply, full) || (issue === "reset" && ofNextPeriod(row.reply, full))))
    .sort((a, b) => Date.parse(b.win.observedAt) - Date.parse(a.win.observedAt))[0];
  if (last) return { ...last, last: true };
  return win?.windowKey && !issue ? { win, remaining: win.remainingPercent } : null;
}

// Every page shows the same figure (quota-figures.js). Before the first packet there is only what /live has.
const figureReading = figure => !quotaWords(figure, formatClock).shown ? null : { remaining: figure.left, last: figure.state === "last",
  win: { windowName: "primary", windowMinutes: figure.minutes, observedAt: figure.readAt, resetsAt: figure.resetsAt } };
function figureSummary(figure) {
  const { ring, text, note } = quotaWords(figure, formatClock);
  return { label: (ring === "live" ? "官方剩余 " : "") + text, detail: [capacityWindowLabel({ windowName: "primary", windowMinutes: figure.minutes }),
    note, "整轮 100%", ring === "live" && formatClock(figure.readAt) + " 读数", figure.resetsAt && note === "" && "重置 " + resetLabel(figure.resetsAt)].filter(Boolean).join(" · ") };
}

function capacitySummary(issue, official) {
  if (official) {
    const { win, remaining, last } = official;
    return {
      label: capacityPercent(remaining) ? (last ? "上次剩余 " : "官方剩余 ") + shownPercent(remaining) : "官方剩余未报告",
      detail: [capacityWindowLabel(win), "整轮 100%", formatClock(win.observedAt) + " 读数", "重置 " + resetLabel(win.resetsAt)].join(" · "),
    };
  }
  return { label: endedText[issue] ?? (issue ? "当前额度待核" : "等待官方读数"), detail: "" };
}

function lastCapacityReading(data, issue) {
  const win = data?.window;
  if (win?.hasConflict || !known(Date.parse(win?.observedAt))) return "";
  const when = issue === "reset" ? "重置前" : "上次";
  return `${when} ${capacityWindowLabel(win)} · ${formatClock(win.observedAt)} 读数 · ${capacityPercent(win.remainingPercent)
    ? "余 " + shownPercent(win.remainingPercent) : capacityPercent(win.usedPercent) ? "已用 " + shownPercent(win.usedPercent) : "余量未报告"}${win.resetsAt ? " · 原定重置 " + formatClock(win.resetsAt) : ""}`;
}

function creditBalance(credits) {
  if (credits?.unlimited) return "余额不限量";
  const raw = credits?.balance;
  if (typeof raw !== "string" || !/^\d+(\.\d+)?$/.test(raw)) {
    return `<span>${escapeHtml(reasonText(credits,credits?.hasCredits===false ? "无余额" : "未返回余额读数"))}</span>`;
  }
  const text = Number(raw).toLocaleString("en-US", {minimumFractionDigits:2,maximumFractionDigits:2});
  return `<button type="button" class="credit-copy" data-copy-balance="${raw}"
    aria-label="复制余额原值 ${raw} credits">${text} credits <span>复制</span></button>`;
}

// This is a separate clock and a wider scope than the quota pool. Never
// attach its model counts to a forecast row, even if the model names match.
function acceptUsageLedger(detail) {
  if (detail?.scope !== "local_all_accounts" || !Array.isArray(detail.models)
    || !(Date.parse(detail.to) > Date.parse(detail.from))
    || Date.parse(detail.to) <= Date.parse(providerState.usageLedger?.to)) return;
  providerState.usageLedger = detail;
  if (viewMode !== "overlay" && providerState.provider === "codex") renderForecast();
}

function forecastFocus() {
  const active=document.activeElement;
  const root=active?.closest?.("#model-comparison,#model-forecast-panel,#capacity-support");
  if (!root || active===root) return;
  const selector=["#capacity-tariff","[data-retry-forecast]",".credit-copy",'a[href="#forecast-models"]',"#forecast-table-title",
    ".oa-cap-evidence > summary",".oa-cap-window > summary"].find(s=>active.matches(s));
  const reading=active.dataset?.modelReading;
  const quote=active.closest(".balance-reading")?.dataset?.quote;
  const evidenceLink = active.matches(".oa-cap-evidence a") ? active.getAttribute("href") : null;
  const slot = active.closest("[data-cap-window]")?.dataset.capWindow;
  const sameLinks = () => [...root.querySelectorAll(".oa-cap-evidence a")].filter(el=>el.getAttribute("href")===evidenceLink);
  const linkIndex = evidenceLink ? sameLinks().indexOf(active) : -1;
  const origin=(reading || quote || selector==="#forecast-table-title") && active.getBoundingClientRect();
  return ()=>{
    const scope = slot ? [...root.querySelectorAll("[data-cap-window]")].find(el=>el.dataset.capWindow===slot) : root;
    const target=reading && scope ? [...scope.querySelectorAll("[data-model-reading]")].find(el=>el.dataset.modelReading===reading)
      : quote && scope ? [...scope.querySelectorAll(".balance-reading")].find(el=>el.dataset.quote===quote)?.querySelector("summary")
      : evidenceLink ? sameLinks()[linkIndex] : selector ? scope?.querySelector(slot ? ":scope > summary" : selector) : null;
    (target || root).focus({preventScroll:true});
    if (target && origin && origin.bottom>0 && origin.top<window.innerHeight) {
      const delta=target.getBoundingClientRect().top-origin.top;
      if (Math.abs(delta)>=1) window.scrollBy({top:delta,behavior:"instant"});
    }
  };
}

function announceForecast(data,error,past,pending,available) {
  if (pending && !providerState.manualForecast) return;
  const node=$("#forecast-announcement");
  if (!node) return;
  const win=data?.window || liveQuota.current?.lead;
  const state = pending ? "正在重试容量" : error || past || forecastGap(data,available) || "容量已更新";
  const message = ["OpenAI", win && capacityWindowLabel(win), state].filter(Boolean).join(" · ");
  const identity = [verifiedAccount(win),win?.windowName,win?.windowMinutes,win?.windowKey || win?.resetsAt];
  const marker = JSON.stringify([message,...identity]);
  if (marker === providerState.forecastNotice) return;
  providerState.forecastNotice = marker;
  node.textContent = message;
}

function openingQuote() {
  const latest = liveQuota.current;
  const early = providerState.openingQuote;
  const now = Date.now(), fromLive = previewCapacity(latest, now);
  if (!early) return fromLive;
  const data = previewCapacity(early, now);
  if (!data || liveDifference(data)) return fromLive;
  if (fromLive && !newerModelReading(data, fromLive)) return fromLive;
  if (latest?.lead && !verifiedAccount(latest.lead) &&
      Date.parse(latest.lead.observedAt) > Date.parse(early.lead.observedAt)) return fromLive;
  return data;
}

// A full reply can have started before the lightweight projection. Only
// replace its model display when both clocks and the entire scope agree.
function newerModelReading(preview, full) {
  const a = preview?.window, b = full?.window;
  return Boolean(a?.windowKey && a.windowKey === b?.windowKey && verifiedAccount(a) &&
    verifiedAccount(a) === verifiedAccount(b) && a.plan && a.plan === b.plan &&
    sameQuotaSlot(a,b) && a.windowMinutes === b.windowMinutes &&
    Date.parse(a.resetsAt) === Date.parse(b.resetsAt) && a.remainingPercent === b.remainingPercent &&
    !b.hasConflict && b.freshness?.state === "fresh" &&
    Date.parse(preview.generatedAt) > Date.parse(full.generatedAt) &&
    Date.parse(a.observedAt) > Date.parse(b.observedAt) &&
    Date.now() - Date.parse(preview.generatedAt) < forecastRefreshMilliseconds);
}

const laterReply = (a, b) => {
  const at = Date.parse(a?.window?.observedAt) - Date.parse(b?.window?.observedAt);
  return at > 0 || (at === 0 && Date.parse(a.generatedAt) > Date.parse(b.generatedAt));
};

// The page is written only where it differs, so that a reader keeps what is selected, opened or focused.
const drawn = new WeakMap();
function draw(node, markup) {
  if (drawn.get(node) === markup) return false;
  drawn.set(node, markup);
  node.innerHTML = markup;
  return true;
}

function renderForecast() {
  if (providerState.provider !== "codex") return;
  const panel = $("#model-forecast-panel");
  const badge = $("#model-forecast-badge");
  const {forecast, forecastError:error, forecastLoading:pending, forecastSuccess, manualForecast} = providerState;
  const full = forecast?.capacity?.version === 1 ? forecast : null;
  const issue = forecastIssue(full,error);
  const waited = pending && providerState.forecastWaitSince ? Date.now() - providerState.forecastWaitSince : 0;
  // The live preview was checked against the live reading: it never is of another account, plan or period.
  const opening = openingQuote();
  const preview = blocksQuotaFallback(full?.window, opening?.window) ? null : opening;
  const usable = full && !["account","plan","reset","conflict","updated","gap"].includes(issue) && full.capacity.models.some(ratedModel);
  const glance = preview && (!usable || (issue ? laterReply(preview,full) : newerModelReading(preview,full))) ? preview : null;
  const models = glance ?? full;
  const ended = glance ? "" : endedText[issue] ?? "";
  // After a reset or a change of plan the last models still name their cards. Their numbers are not shown.
  const kept = new Map([...providerState.shownModels ?? []].filter(([,row]) => ended || stillStands(row.data, models)));
  // A reply with a disputed or outdated reading does not replace numbers that were converted from a good one.
  const doubted = !glance && kept.size && ["conflict","updated","gap","expired"].includes(issue);
  const figure = pageFigures.current && codexLimit(pageFigures.current);
  const official = figure ? figureReading(figure) : officialCapacityRead(glance ?? full, glance ? "" : issue, full);
  if (!figure && official && !official.last && capacityPercent(official.remaining)) providerState.shownReading = official;

  // A reset can arrive before the next live tick or the full reply. Retire
  // the model rows locally at the first boundary, without another request.
  clearTimeout(providerState.resetTimer);
  if (models?.window && !ended && !document.hidden) {
    const live = liveQuota.current?.lead;
    const pulse = sameQuotaSlot(models.window,live ?? {}) ? live : null;
    const first = Math.min(...[models.window.resetsAt,pulse?.resetsAt,models.matchedResetAt]
      .map(value=>Date.parse(value)).filter(known));
    const delay = first - Date.now();
    if (delay > 0 && delay <= forecastRefreshMilliseconds)
      providerState.resetTimer = setTimeout(renderForecast,delay);
  }
  clearTimeout(providerState.waitTimer);
  const scopeWaited = providerState.scopeCheck ? Date.now() - providerState.scopeCheck.since : 0;
  const next = Math.min(...[...(pending ? waitSteps.map(step => step - waited) : []),
    ...(providerState.scopeCheck ? [waitSteps[1] - scopeWaited] : [])].filter(ms => ms > 0));
  if (known(next) && !document.hidden) providerState.waitTimer = setTimeout(renderForecast,next);

  const emptyFailure = Boolean(error && !models && !official);
  const summary = figure ? figureSummary(figure) : emptyFailure ? null : capacitySummary(glance ? "" : issue, official);
  const earlier = full && !figure && !glance && (ended || !official) && issue && issue !== "account"
    ? lastCapacityReading(capacityPercent(full.window?.remainingPercent) ? full : providerState.shownReading?.reply ?? full, issue) : "";
  const standing = Boolean(official || kept.size || (models && !ended));
  const scope = providerState.scopeCheck ? scopeWaited < waitSteps[1] ? "正在确认账户" : "账户范围未确认" : "";
  const reason = glance ? "" : issue === "gap" ? forecastGap(full) : !ended ? issueText[issue]
    : official ? ended.replace("读数","换算") : issue === "reset" ? "新周期待读取" : ended;
  const failure = providerState.forecastLost ? "连接中断" : failNote(providerState.forecastFailures);
  const feedback = [scope, error && standing ? failure : "",
    error || (!models && pending && !official ? firstNote(waited, "容量") : ""), reason].filter(Boolean).join(" · ");
  if (viewMode === "overlay") {
    $("#overlay-pace").textContent = [summary?.label, official?.last && formatClock(official.win.observedAt) + " 读数",
      official && capacityWindowLabel(official.win),
      official && "重置 " + formatClock(official.win.resetsAt), feedback, earlier].filter(Boolean).join(" · ");
    return;
  }
  if (!panel || !badge) return;
  const measured = full?.capacity && !Object.hasOwn(endedText, issue) && (full.window?.hasConflict || verifiedAccount(full.window)) ? full : null;
  // The usage card shows the same reading. It is told of a new one, and at once when this one is no longer current.
  if (liveQuota.measured?.generatedAt !== measured?.generatedAt || (measured && liveQuota.measured.issue !== issue)) {
    liveQuota.measured = measured && { generatedAt:measured.generatedAt, issue, window:measured.window, completed:measured.capacity.completedUsage };
    window.dispatchEvent?.(new Event("tokenscope:meter-observed"));
  }
  const restore = forecastFocus();
  const support = $("#capacity-support");
  const priceView = providerState.chosenTariff;
  const open = support?.querySelector(".oa-cap-evidence")?.open ?? true;
  const comparison = $("#model-comparison");
  const roots = [panel, comparison].filter(Boolean);
  const all = selector => roots.flatMap(root => [...root.querySelectorAll(selector)]);
  const openSlots = new Set(all(".oa-cap-window[open]").map(el => el.dataset.capWindow));
  const expanded = new Map();
  for (const el of all(".balance-reading[open]")) {
    const slot = el.closest("[data-cap-window]")?.dataset.capWindow ?? "main";
    if (!expanded.has(slot)) expanded.set(slot, new Set());
    expanded.get(slot).add(el.dataset.quote);
  }
  const retry = error || reason ? `<button type="button" data-retry-forecast${pending ? ' aria-disabled="true"' : ""}>${pending
    ? manualForecast ? "正在重试" : "正在更新" : "重试容量"}</button>` : "";
  const message = (feedback ? `<div class="read-status">${escapeHtml(feedback)}
      ${error && forecastSuccess ? " · 上次成功 " + formatClock(forecastSuccess) : ""} ${retry}</div>` : "");
  // A number names the percentage and time it was converted from unless that is the reading shown above it.
  const basis = row => {
    const from = row.reply?.window;
    if (!from || !(row.fullTokens || row.remainingTokens)
      || (row.reply === models && !doubted && (!official || official.remaining === from.remainingPercent))) return "";
    return "按 " + shownPercent(from.remainingPercent) + " · " + formatClock(from.observedAt);
  };
  const overview = summary ? capacityOverview(official, summary.label, formatClock, resetLabel) : "";
  const shown = doubted ? { ...models, capacity:{ ...models.capacity, models:models.capacity.models.map(row =>
    kept.has(row.modelId) ? { modelId:row.modelId, basisText:row.basisText } : row) } } : models;
  const conversions = providerState.forecastConversions;
  const unified = conversions?.unifiedEnabled("openai") ? {
    windows: (pageFigures.current?.all() ?? []).filter(f => f.provider === "openai")
      .sort((a,b) => a.minutes - b.minutes)
      .map(f => ({ figure: f, selected: conversions.unified(f) })),
    failed: conversions.unifiedFailed("openai"), clock: formatClock, opened: expanded,
  } : null;
  const sections = capacitySections(shown, ended && official ? ended.replace("读数","换算") : ended, pending, true, priceView, overview,
    expanded.get("main"), { standing:true, kept, basis, waiting:firstNote(waited, "容量") + "…", unified });
  if (sections.shown.size) providerState.shownModels = sections.shown;
  // Stay on the selected tariff. A full forecast can still be running when
  // the current window already has a validated model estimate.
  const gap = sections.unified ? "" : forecastGap(models,sections.available);
  const checking = Boolean(pending && !error && !reason && models && !manualForecast);
  const stamp = models && Number.isFinite(Date.parse(models.generatedAt)) ? " " + formatClock(models.generatedAt) : "";
  const wait = pending && standing ? waitNote(waited, formatClock((official?.win ?? models?.window)?.observedAt)) : "";
  badge.textContent = sections.unified ? sections.status : pending && manualForecast ? "正在重试"
    : error ? standing ? failure : "读取失败"
    : scope || (waited >= waitSteps[1] && wait) || (glance || issue === "gap" ? "" : issueText[issue]) || [models
      ? gap || (glance || issue === "changed" ? "上次估算" : "估算") + stamp : pending ? official ? "正在换算 Token" : firstNote(waited) : gap, wait].filter(Boolean).join(" · ");
  badge.dataset.checking = String(checking);
  badge.title = badge.textContent + (checking ? " · 正在后台核对完整账本" : "");
  badge.setAttribute("aria-label",badge.title);
  // The header's recovery link follows the partial marker, including errors.
  badge.className = "source-badge " + (error ? "partial warning" : sections.unified ? sections.available ? "derived" : "partial"
    : reason || gap || scope ? "partial" : "derived");
  panel.dataset.emptyFailure = String(emptyFailure && !sections.unified);
  const feedbackHtml = sections.unified && !error && !scope ? "" : message;
  const note = !error && !scope && !issue && offLedgerNote(liveQuota.current, figure);
  const explanation = note ? `<p class="oa-cap-note">${escapeHtml(note)}</p>` : "";
  if (draw(panel, `${feedbackHtml}${earlier ? `<p class="oa-cap-last">${escapeHtml(earlier)}</p>` : ""}${emptyFailure && !sections.unified ? "" : sections.headline}${explanation}`)) {
    panel.querySelector("#capacity-tariff")?.addEventListener("change", event => {
      providerState.chosenTariff = event.currentTarget.value;
      renderForecast();
    });
  }
  // Everything below belongs to the full reply and stays with it. A light preview says nothing about it.
  const detail = issue === "account" ? null : full;
  const dated = detail && (error || reason || scope) ? formatClock(detail.generatedAt) + " 的读数" : "";
  if (comparison) draw(comparison, sections.unified ? sections.comparison : sections.comparison + capacityWindows(detail,formatClock, snapshot => {
    const state = forecastIssue(snapshot,error);
    return { old:!["","aged","failed"].includes(state), ended:endedText[state] ?? "" };
  },openSlots,expanded));
  if (support) {
    const win = detail?.window;
    const status = official ? accountScope(official.win) : "";
    const credit = detail ? `<div class="oa-cap-credit"><span>${dated ? "上次" : ""}付费余额</span>${creditBalance(detail.credits)}
    ${detail.credits?.lastChangedAt ? `<span>最后变动 ${formatClock(detail.credits.lastChangedAt)}</span>` : ""}</div>` : "";
    draw(support, `${status ? `<p class="oa-cap-note">${status}</p>` : ""}
    ${dated ? `<p class="oa-cap-note">以下为 ${escapeHtml(dated)}</p>` : ""}
    ${!sections.unified && !ended && models ? `<p class="oa-cap-note">${escapeHtml(models.capacity.basisText)}</p>` : ""}${credit}
    ${!Object.hasOwn(endedText,issue) && win?.unsettled?.calls > 0 ? `<p class="oa-cap-note oa-cap-pending">余量按官方最近读数。另有 ${number(win.unsettled.calls)} 笔本机记录待核对，未再次扣减。</p>` : ""}
    ${capacityEvidence(detail,providerState.usageLedger,formatClock,open)}`);
  }
  const rates = $("#quota-rate-observations");
  if (rates) draw(rates, detail ? capacityRates(detail,formatClock) : pending ? firstNote(waited, "已发生吞吐") : "未读取到已发生吞吐");
  restore?.();
  announceForecast(models,error,sections.unified ? sections.status : reason,pending,sections.available);
}

async function copyBalance(button) {
  const text = button.dataset.copyBalance;
  const label = button.querySelector("span");
  try {
    await navigator.clipboard.writeText(text);
    label.textContent = "已复制";
  } catch {
    label.textContent = "请手动复制：" + text;
  }
  if (button.isConnected) $("#forecast-announcement").textContent = "OpenAI · 余额" + (label.textContent==="已复制" ? "已复制" : "需手动复制");
}

// ------------------------------------------------------------ Claude Code --

// Read the ledger on its own clock. Slower panels are bound to the resolved
// account and their own query, not to whichever overview poll finished last.
const claudeDetails = { timeline: {}, sessions: {} };
let claudeVisit;
let claudeOverlapWindow;
let claudePrecise = false;
let claudePoolMarkup;
let claudeForecast;
const claudeAccountSnapshots = new Map();
// The charts and lists that have been read, by what was asked for. An account or a range that has been on the page
// is drawn from here at once, with its own time, while it is read again.
const claudeDetailResults = new Map();
const claudeDetailText = { timeline: "", sessions: "" };
const claudeDetailNote = { timeline: "", sessions: "" };
// Since when the desktop login names no single account. That names nobody else either.
let claudeScopeLostAt = null;
let claudeLost = false;
let claudeFailures = 0;
let claudeSlow = "";
let claudeWaitTimer;
let claudeScopeTimer;
let claudeWaitingFor = "近 48 小时原生用量";
let claudePoolsDrawn = null;
const slowNote = waited => waitNote(waited, "").split("，")[0];

function keepRecent(map, key, value, most) {
  map.delete(key);
  map.set(key, value);
  if (map.size > most) map.delete(map.keys().next().value);
}

const claudePartNames = { h48: "近 48 小时", h24: "近 24 小时", h1: "近 60 分钟", periods: "各周期用量", models: "近 30 天模型",
  accounts: "账户小计", block: "本窗用量", weekly: "本机周预算", blocks: "最近的窗口", rates: "每活跃小时费用", overlap: "来源核对" };

// An answer can lack a part, or have it without a number while the ledger is read again. What the last answer about
// the same account said stands in, named by its own time. A part that is reported as empty is an answer.
function completeClaude(data, before) {
  if (!before) return data;
  const held = {}, heldWindows = {}, next = { ...data, held, heldWindows };
  const replay = claudeReplaying(data), today = new Date(data.generatedAt).toDateString();
  const sameDay = new Date(before.generatedAt).toDateString() === today;
  const since = part => before.held?.[part] ?? before.generatedAt;
  const hold = (part, field, value = before[field]) => { next[field] = value; held[part] = since(part); };
  // An account can have the calls that Claude Code made on its own and no other.
  const lacks = (row, last) => ["messages", "totalTokens"].some(name => last?.totals?.[name] > 0 && !(row.totals?.[name] > 0));
  for (const hours of [48, 24, 1]) {
    const row = claudeExactWindow(data, hours), last = before.heldWindows?.[hours] ?? claudeExactWindow(before, hours);
    if (last.totals && (row.error || (replay && row.status === "partial" && lacks(row, last)))) {
      heldWindows[hours] = { ...last, heldAt: last.to };
      held["h" + hours] = last.to;
    }
  }
  if (sameDay && before.periods?.length) {
    const earlier = row => before.periods.find(item => item.key === row.key && lacks(row, item));
    if (!data.periods?.length) hold("periods", "periods");
    else if (replay && data.periods.some(earlier)) hold("periods", "periods", data.periods.map(row => earlier(row) ?? row));
  }
  if (!data.models?.length && before.models?.length && (replay || !data.models)) hold("models", "models");
  if (!data.accountModels?.length && before.accountModels?.length) hold("accounts", "accountModels");
  else if (replay) {
    const earlier = row => before.accountModels?.find(item => item.accountKey === row.accountKey && lacks(row, item));
    if (data.accountModels?.some(earlier)) hold("accounts", "accountModels",
      data.accountModels.map(row => earlier(row) ? { ...row, totals: earlier(row).totals } : row));
  }
  if (!data.activeBlock && (replay || data.activeBlock === undefined) && Date.parse(before.activeBlock?.end) > Date.now()) {
    next.activeBlock = before.activeBlock;
    hold("block", "fiveHour");
  }
  if (before.budgets?.weeklyUsd > 0 && !(data.weekly?.usedTokens > 0) && before.weekly?.usedTokens > 0 && (replay || !data.weekly)) hold("weekly", "weekly");
  if (!data.recentBlocks?.length && before.recentBlocks?.length && (replay || !data.recentBlocks)) hold("blocks", "recentBlocks");
  if (!data.observedRates7d?.length && before.observedRates7d?.length && (replay || !data.observedRates7d)) hold("rates", "observedRates7d");
  // These two say on their own which time they are from.
  const percents = quota => known(quota?.fiveHourPercent) || known(quota?.sevenDayPercent);
  if (!percents(data.desktopQuota) && percents(before.desktopQuota)) next.desktopQuota = before.desktopQuota;
  const matched = item => (item.overlap?.claudeTokens ?? item.overlap)?.confirmed;
  if (!known(matched(data)) && known(matched(before)) && (!data.overlap?.range || data.overlap.range === before.overlap.range))
    hold("overlap", "overlap");
  next.budgets ??= before.budgets;
  return next;
}

function claudeHeldNote(data) {
  const times = new Map();
  for (const [part, at] of Object.entries(data.held ?? {})) {
    const time = formatClock(at);
    times.set(time, [...(times.get(time) ?? []), claudePartNames[part]]);
  }
  return times.size ? [...times].map(([time, parts]) => parts.join("、") + "为 " + time + " 的读数").join("；") + "，等新读数" : "";
}

function clearClaudeForecast(message) {
  if (claudeForecast) claudeForecast.clear(message);
  else $("#claude-forecast-status").textContent = message;
}

async function updateClaudeForecast(data, force) {
  const active = () => providerState.provider === "claude";
  if (!claudeForecast) {
    try {
      const { createClaudeForecast } = await import("./claude-forecast.js?v=capacity-v1");
      if (data !== providerState.claudeOverview || !active()) return;
      claudeForecast ??= createClaudeForecast($("#claude-forecast"), api, active, lastReplies);
    } catch {
      if (data === providerState.claudeOverview && active()) {
        $("#claude-forecast-status").textContent = "额度组件读取失败，请重试。";
        $("#claude-forecast-refresh").textContent = "重试额度";
      }
      return;
    }
  }
  void claudeForecast.update(data, force);
}

function claudeNotice(panel, message, retry = false) {
  const status = $("#claude-" + panel + "-status");
  const ready = ({ read: "原生账本已更新", quota: "额度已核对", timeline: "走势已更新", sessions: "会话已更新" })[panel];
  const text = message === null ? "" : message || ready;
  status.classList.toggle("sr-only", !message);
  if (text !== status.textContent) status.textContent = text;
  const button = status.nextElementSibling;
  if (!retry && document.activeElement === button) {
    const target = panel === "read" ? $("#claude-exact") : status.closest("section").querySelector("h2");
    target.tabIndex = -1;
    target.focus({ preventScroll: true });
  }
  button.hidden = !retry;
}

function clearClaudeDetail(panel, message) {
  clearTimeout(claudeDetails[panel].timer);
  claudeDetails[panel] = {};
  claudeDetailText[panel] = "";
  if (panel === "timeline") {
    providerState.claudeTimeline = null;
    claudeChart = null;
    const input = $("#claude-bucket-index");
    input.disabled = true;
    input.max = 0;
    input.removeAttribute("aria-valuetext");
    for (const button of $("#claude-buckets").querySelectorAll("button")) button.setAttribute("aria-disabled", "true");
    $("#claude-timeline-caption").textContent = "";
    $("#claude-bucket-reading").textContent = "";
    $("#claude-bucket-announcement").textContent = "";
    $("#claude-timeline").textContent = "";
    $("#claude-timeline-legend").textContent = "";
  } else {
    providerState.claudeSessions = null;
    claudeSessionPage = 0;
    for (const button of $("#claude-pages").querySelectorAll("button")) button.setAttribute("aria-disabled", "true");
    $("#claude-page-range").textContent = "";
    $("#claude-sessions-badge").textContent = "本地记录";
    $("#claude-sessions-body").textContent = "";
  }
  claudeNotice(panel, message);
}

function resetClaudeForms() {
  setClaudeCalibration(false);
  providerState.budgetFormDirty = false;
  $("#claude-budget-form").reset();
  $("#claude-calibration-form").reset();
  $("#claude-calibration-status").textContent = "请填入桌面用量圈的 5 小时已用百分比。";
  $("#claude-budget-status").textContent = "清空输入框可取消本机预算。";
  $("#claude-calibration-scope").textContent = "";
  $("#claude-rescan-status").textContent = "";
}

// Another account. Nothing of the last one stays, except the pools: they are listed for all accounts at once.
function resetClaudeAccountDisplay(reason = "等待所选账户") {
  clearClaudeForecast(reason);
  providerState.claudeSelection++;
  providerState.claudeOverview = null;
  providerState.displayedAccount = null;
  providerState.claudeError = null;
  claudeScopeLostAt = null;
  claudeFailures = 0;
  claudeWaitingFor = "所选账户";
  $("#claude-dashboard").removeAttribute("data-account-scope");
  $("#claude-exact").removeAttribute("data-stale");
  resetClaudeForms();
  for (const id of ["coverage","gaps","periods","exact","exact-models","account-summary","models","block","overlap",
    ...(claudePoolsDrawn ? [] : ["pools"])]) {
    $("#claude-" + id).textContent = reason;
  }
  $("#provider-freshness").textContent = "读取中";
  $("#claude-collector-badge").textContent = "连接中";
  $("#claude-collector-badge").className = "source-badge partial";
  $("#claude-block-badge").textContent = "读取中";
  $("#claude-precision").disabled = true;
  claudeNotice("read", "正在读取所选账户");
  for (const panel of Object.keys(claudeDetails)) clearClaudeDetail(panel, "等待账户确认");
}

async function refreshClaude({ force = false, fromT3 = false } = {}) {
  clearTimeout(providerState.claudeTimer);
  if (providerState.provider !== "claude" || viewMode !== "full") return;
  if (document.hidden || !readToken()) {
    scheduleClaude();
    return;
  }
  // Leaving the native dashboard increments claudeRequest. Only the first
  // read on return may reuse a successful T3 projection's exact right edge.
  const entering = claudeVisit !== providerState.claudeRequest;
  const request = ++providerState.claudeRequest;
  claudeVisit = request;
  const account = providerState.claudeAccount;
  if (entering) {
    const previous = fromT3 && t3Dashboard?.claudeOverlapParams?.();
    claudeOverlapWindow = { tz: Intl.DateTimeFormat().resolvedOptions().timeZone, range: "7d", ...previous };
  }
  const path = claudeLedgerPath(account, claudeOverlapWindow);
  const { tz, range } = claudeOverlapWindow;
  claudeOverlapWindow = { tz, range };
  const latest = () => request === providerState.claudeRequest && providerState.provider === "claude"
    && account === providerState.claudeAccount;
  const recalled = (!providerState.claudeOverview || entering && newerClaudeKept(account)) && recallClaude(account);
  // The chart and the sessions of an account that is on the page need not wait for its ledger.
  // Which window is the current one says only the ledger, once the one that is known has ended.
  const early = (recalled || entering && Boolean(providerState.claudeOverview))
    && (!providerState.claudeRange.window || Date.parse(providerState.claudeOverview.activeBlock?.end) > Date.now());
  if (early) for (const panel of Object.keys(claudeDetails)) void loadClaudeDetail(panel);
  $("#claude-exact").setAttribute("aria-busy", "true");
  waitForClaude(latest);
  let data;
  try {
    data = await (claudeAhead?.path === path ? claudeAhead.read.catch(() => api(path)) : api(path));
  } catch (error) {
    if (!latest()) return;
    failClaude(error.status === 401 ? "请从系统托盘重新打开仪表盘" : "账户用量读取失败", error.status === 401);
    return;
  }
  if (!latest()) return keepLateClaude(account, data);
  const scope = data?.accountScope;
  const current = data?.accountModels?.filter(item => item.isCurrent) || [];
  const matches = account === "current" ? scope === "unavailable"
    || (current.length === 1 && current[0].accountKey === scope) : scope === account;
  if (data?.capacityMethod !== "claude.capacity.v1") {
    failClaude("账本版本已变，请重新加载仪表盘");
    return;
  }
  if (!scope || !matches) {
    failClaude("账户读数不匹配");
    return;
  }
  const previous = providerState.claudeOverview;
  // No single desktop login for the moment. The account that is shown keeps its page, under its own name; the pools
  // of all accounts are in every answer and go on being read.
  const lost = scope === "unavailable" && previous && previous.accountScope !== scope;
  if (lost) {
    claudeScopeLostAt ??= Date.now();
    data = { ...previous, collector: data.collector, quotaSummary: data.quotaSummary ?? previous.quotaSummary, quotaAt: data.generatedAt,
      accountModels: data.accountModels?.length ? data.accountModels : previous.accountModels };
  } else {
    if (previous && previous.accountScope !== scope) resetClaudeAccountDisplay();
    claudeScopeLostAt = null;
    // An answer that came after an earlier look is newer than what was drawn last from an answer of its own.
    const own = claudeAccountSnapshots.get(scope), shown = previous?.accountScope === scope ? previous : null;
    data = completeClaude(data, Date.parse(shown?.generatedAt) > Date.parse(own?.generatedAt) ? shown : own ?? shown);
    if (previous?.accountScope === scope && previous.activeBlock?.end !== data.activeBlock?.end) {
      $("#claude-calibration-form").reset();
      $("#claude-calibration-status").textContent = "窗口已切换，请使用新窗口读数。";
    }
    if (scope !== "unavailable") keepRecent(claudeAccountSnapshots, scope, data, 8);
  }
  clearTimeout(claudeWaitTimer);
  claudeSlow = "";
  claudeLost = false;
  claudeFailures = 0;
  providerState.claudeOverview = data;
  lastReplies?.put(claudeShelf(account), data);
  providerState.displayedAccount = account;
  providerState.claudeError = null;
  $("#claude-exact").removeAttribute("aria-busy");
  // An answer that cannot be drawn is followed by the next one like any other.
  scheduleClaude();
  renderClaude(data);
  if (lost) {
    // Nothing is entered for an account that is not confirmed.
    providerState.displayedAccount = null;
    setClaudeCalibration(false);
  }
  void updateClaudeForecast(data, force);
  claudeNamed = true;
  if (claudeCard && lookAtClaude(claudeCard)) {
    if (providerState.claudeAccount !== account) return;
    claudeCard = null;
  }
  if (data.accountScope === "unavailable") {
    for (const panel of Object.keys(claudeDetails)) clearClaudeDetail(panel, "请先选择账户");
    return;
  }
  // Those of an account that was on the page are already on their way.
  for (const panel of Object.keys(claudeDetails)) void loadClaudeDetail(panel, force && !early);
}

const claudeLedgerPath = (account, window) => "/api/v1/claude/overview?" + new URLSearchParams({ account, ...window });

// The first opening of all has no ledger to begin with. It is asked for as soon as the overview is there, so that it
// is on its way or done when the Claude page is chosen. Every later opening begins with the one that was kept.
let claudeAhead = null;
function readClaudeAhead() {
  const account = providerState.claudeAccount;
  if (document.hidden || providerState.provider === "claude" || claudeAhead || !readToken() || keptClaude(account)) return;
  const path = claudeLedgerPath(account, { tz: Intl.DateTimeFormat().resolvedOptions().timeZone, range: "7d" });
  const ahead = claudeAhead = { path, read: api(path) };
  void ahead.read.then(data => keepLateClaude(account, data), () => { /* the page asks for it itself */ })
    .finally(() => { if (claudeAhead === ahead) claudeAhead = null; });
}

const claudeShelf = account => "claude-overview:" + account;
function keptClaude(account) {
  const kept = lastReplies?.last(claudeShelf(account));
  if (kept) return kept;
  // The version before kept one account, together with its name. The first look after the update begins with that.
  const before = lastReplies?.last("claude-overview");
  return before?.data?.account === account ? { ...before, data: before.data.data } : null;
}
const newerClaudeKept = account =>
  Date.parse(keptClaude(account)?.data?.generatedAt) > Date.parse(providerState.claudeOverview.generatedAt);

// Reading the ledger can take longer than a look at the page. An answer that comes after the page was left, or after
// another account was chosen, is what the next look begins with.
function keepLateClaude(account, data) {
  const scope = data?.accountScope, current = data?.accountModels?.filter(item => item.isCurrent) ?? [];
  if (data?.capacityMethod !== "claude.capacity.v1" || !scope || scope === "unavailable"
      || scope !== (account === "current" ? current.length === 1 && current[0].accountKey : account)) return;
  const kept = keptClaude(account)?.data;
  if (Date.parse(kept?.generatedAt) > Date.parse(data.generatedAt)) return;
  lastReplies?.put(claudeShelf(account), completeClaude(data, kept?.accountScope === scope ? kept : null));
}

// The ledger of an account can take many seconds to read. Until it has been, the page shows the last one by its time,
// also when the service was started anew or a login changed since then.
function recallClaude(account) {
  const last = keptClaude(account), data = last?.data;
  if (data?.capacityMethod !== "claude.capacity.v1") return false;
  const shown = providerState.claudeOverview;
  if (shown && shown.accountScope !== data.accountScope) resetClaudeAccountDisplay();
  providerState.claudeOverview = data;
  providerState.displayedAccount = account;
  claudeNamed = last.current;
  try { renderClaude(data); }
  catch {
    // Another version of this page left it.
    resetClaudeAccountDisplay();
    return false;
  }
  $("#claude-exact").setAttribute("data-stale", "");
  $("#provider-freshness").textContent = "上次 " + formatClock(data.generatedAt);
  claudeNotice("read", claudeLastLedger(data) + (last.current ? " · 正在更新" : " · 正在确认账户"));
  if (!last.current) {
    // Nothing is entered for an account that is not confirmed.
    providerState.displayedAccount = null;
    setClaudeCalibration(false);
  }
  void updateClaudeForecast(data);
  return true;
}

// Says how the answer is coming along. Numbers that are on the page stay; the time beside them is their own.
function waitForClaude(latest) {
  const asked = Date.now();
  clearTimeout(claudeWaitTimer);
  claudeSlow = "";
  // The page may have been put away since it was drawn: a reading has grown old or ended, or the day has changed.
  if (claudePoolsDrawn) renderClaudePools(claudePoolsDrawn);
  if (providerState.claudeOverview) renderClaudePeriods(providerState.claudeOverview);
  claudeForecast?.paint();
  claudeWaitTimer = setTimeout(function note() {
    if (!latest()) return;
    const waited = Date.now() - asked;
    claudeSlow = slowNote(waited);
    if (claudePoolsDrawn) renderClaudePools(claudePoolsDrawn);
    if (!providerState.claudeOverview && !providerState.claudeError) {
      $("#claude-exact").textContent = firstNote(waited, claudeWaitingFor);
      if (!claudePoolsDrawn) $("#claude-pools").textContent = firstNote(waited, "额度池");
    }
    const next = waitSteps.find(step => step > waited);
    if (next) claudeWaitTimer = setTimeout(note, next - waited);
  }, waitSteps[0]);
}

function scheduleClaude() {
  clearTimeout(providerState.claudeTimer);
  if (providerState.provider === "claude") {
    providerState.claudeTimer = setTimeout(refreshClaude, claudeRefreshMilliseconds.visible);
  }
}

function claudeLastLedger(data) {
  return "上次账本：" + displayedClaudeLabel() + " · " + formatClock(data.generatedAt);
}

// Only the way to a newer answer is interrupted. What the last one said stays on the page, with its time.
function failClaude(reason, gone = false) {
  clearTimeout(claudeWaitTimer);
  claudeSlow = "";
  claudeLost = gone;
  claudeFailures++;
  if (claudeForecast) claudeForecast.fail("账户读取失败，请重试原生账本。", gone);
  else $("#claude-forecast-status").textContent = "账户读取失败，请重试原生账本。";
  providerState.claudeError = reason;
  const data = providerState.claudeOverview;
  $("#claude-exact").removeAttribute("aria-busy");
  $("#provider-freshness").textContent = data ? "上次 " + formatClock(data.generatedAt) : "读取失败";
  $("#claude-collector-badge").textContent = "读取失败";
  $("#claude-collector-badge").className = "source-badge failed";
  $("#claude-exact").toggleAttribute("data-stale", !!data);
  if (claudePoolsDrawn) renderClaudePools(claudePoolsDrawn);
  else {
    $("#claude-pools").textContent = "未能核对当前账户的额度";
    $("#claude-jump").textContent = "选择账户";
    $("#claude-quota-coverage").textContent = "";
    claudeNotice("quota", null);
  }
  if (data) renderClaudeWindow(data);
  else {
    $("#claude-exact").textContent = "未取得本次 48 小时用量";
    $("#claude-exact-models").textContent = "请重试账本以读取模型分项。";
    $("#claude-precision").disabled = true;
    for (const panel of Object.keys(claudeDetails)) clearClaudeDetail(panel, "未取得账户，等待重试");
    $("#claude-block-badge").textContent = "读取失败";
    $("#claude-block").textContent = "请重试账本后再核对当前窗口。";
    $("#claude-overlap").textContent = "来源核对读取失败";
    $("#claude-coverage").textContent = "";
  }
  setClaudeCalibration(false);
  claudeNotice("read", [gone ? "连接中断" : data || claudeFailures >= 3 ? failNote(claudeFailures) : "", reason,
    data ? claudeLastLedger(data) : ""].filter(Boolean).join(" · "), true);
  scheduleClaude();
}

async function loadClaudeDetail(panel, force = false, recall = false) {
  const data = providerState.claudeOverview;
  if (!data || data.accountScope === "unavailable" || providerState.provider !== "claude") return;
  const timeline = panel === "timeline";
  const { hours, bucket, window } = providerState.claudeRange;
  const currentWindow = window && data.canCalibrateAccount;
  const expected = currentWindow && (data.activeBlock || data.recentBlocks?.[0]);
  const key = timeline ? JSON.stringify([data.accountScope, hours, bucket, window, expected?.start, expected?.end]) : data.accountScope;
  const previous = claudeDetails[panel];
  if (previous.key === key && !force && (previous.loading || Date.now() - previous.at < claudeRefreshMilliseconds.slow)) return;
  const name = timeline ? (currentWindow ? "当前窗口" : " " + hours + " 小时") + "走势" : "会话";
  const request = { key, name, loading: !recall, since: Date.now(), at: -Infinity, shown: previous.shown };
  clearTimeout(previous.timer);
  claudeDetails[panel] = request;
  // What was read for this account and range before is drawn at once. Until something newer is there the page keeps
  // what it shows of this account, and says that it is another range. The numbers of another account never stay.
  const before = request.shown !== key && (claudeDetailResults.get(panel + key) ?? keptClaudeDetail(panel, key));
  if (before) {
    try { showClaudeDetail(panel, before); }
    catch {
      // Another version of this page left it. The answer that is asked for below takes its place.
      clearClaudeDetail(panel, "");
      request.shown = undefined;
      claudeDetails[panel] = request;
    }
  }
  waitForClaudeDetail(panel);
  // The answer about the account that was just chosen asks for the rest.
  if (recall) return;
  const scope = encodeURIComponent(data.accountScope);
  const latest = () => claudeDetails[panel] === request && providerState.provider === "claude"
    && providerState.claudeOverview?.accountScope === data.accountScope;
  let result;
  try {
    result = await api(timeline
      ? `/api/v1/claude/timeline?account=${scope}&hours=${hours}&bucketMinutes=${bucket}${currentWindow ? "&window=current" : ""}`
      : `/api/v1/claude/sessions?account=${scope}&limit=100`);
    const wrong = !result || (result.accountScope && result.accountScope !== data.accountScope)
        || (timeline && (!Array.isArray(result.series) || !known(Date.parse(result.start)) || !(Date.parse(result.end) > Date.parse(result.start))
          || result.bucketMinutes !== bucket || (result.mode === "window") !== !!expected
          || (expected && (Date.parse(result.start) !== Date.parse(expected.start) || Date.parse(result.end) !== Date.parse(expected.end)))))
        || (!timeline && !Array.isArray(result.sessions));
    // One that comes after the page was left is what the next look begins with.
    if (!wrong && !(Date.parse(claudeDetailResults.get(panel + key)?.generatedAt) > Date.parse(result.generatedAt))) {
      keepRecent(claudeDetailResults, panel + key, result, 12);
      lastReplies?.put("claude-" + panel, { key, result });
    }
    // The next look asks again and begins with this one.
    if (!latest()) { request.loading = false; return; }
    if (wrong) throw new Error("响应来自不同账户或时间窗");
  } catch (error) {
    // The next ledger asks for it again. The service may only just be starting.
    request.loading = false;
    if (!latest()) return;
    request.failures = (previous.key === key ? previous.failures ?? 0 : 0) + 1;
    waitForClaudeDetail(panel);
    if (timeline && !request.shown) $("#claude-timeline").textContent = firstNote(waitSteps[1]);
    const at = timeline ? providerState.claudeTimeline?.generatedAt : providerState.claudeSessions?.generatedAt;
    const why = error.message === "响应来自不同账户或时间窗" ? "：" + error.message : "";
    claudeNotice(panel, (request.failures >= 3 ? failNote(request.failures) + " · " : "") + (timeline ? "走势" : "会话") + "读取失败" + why
      + (at ? " · 上次 " + formatClock(at) : ""), true);
    return;
  }
  request.loading = false;
  request.at = Date.now();
  showClaudeDetail(panel, result);
  waitForClaudeDetail(panel);
}

// Of the charts and of the lists, the browser keeps the last one each.
function keptClaudeDetail(panel, key) {
  const last = lastReplies?.last("claude-" + panel)?.data;
  return last?.key === key ? last.result : null;
}

function showClaudeDetail(panel, result) {
  claudeDetails[panel].shown = claudeDetails[panel].key;
  claudeNotice(panel, "");
  if (panel === "timeline") {
    providerState.claudeTimeline = result;
    renderClaudeTimeline(result);
  } else {
    providerState.claudeSessions = result;
    renderClaudeSessions(result);
  }
}

// Says beside the chart or the list whether it is the one asked for, and how that one is coming along.
function waitForClaudeDetail(panel) {
  const request = claudeDetails[panel], timeline = panel === "timeline";
  clearTimeout(request.timer);
  const waited = request.loading ? Date.now() - request.since : 0;
  const other = request.shown && request.shown !== request.key;
  if (!request.shown && request.loading) {
    const text = firstNote(waited, request.name);
    if (timeline) $("#claude-timeline").textContent = text;
    claudeNotice(panel, text);
  }
  claudeDetailNote[panel] = other ? request.loading ? "正在更新 · 显示上一范围" : "刷新失败 · 显示上一范围" : slowNote(waited);
  writeClaudeDetailNote(panel);
  const next = request.loading && waitSteps.find(step => step > waited);
  if (next) request.timer = setTimeout(() => { if (claudeDetails[panel] === request) waitForClaudeDetail(panel); }, next - waited);
}

function writeClaudeDetailNote(panel) {
  const text = claudeDetailText[panel], note = claudeDetailNote[panel];
  if (!text) return;
  if (panel === "timeline") $("#claude-timeline-caption").textContent = [note, text].filter(Boolean).join(" · ");
  else $("#claude-sessions-badge").textContent = [text, note].filter(Boolean).join(" · ");
}

const onlyDefaultRoot = roots => roots.length === 1 && /[\\/]\.claude[\\/]projects[\\/]?$/i.test(roots[0]);
function claudePartial(data) {
  const roots = data.collector?.projectRoots || [];
  return !roots.length || onlyDefaultRoot(roots) || data.collector?.state !== "watching"
    || claudeReplaying(data) || data.coverage?.unreadFiles?.claudeRootsMissing > 0;
}

function renderClaude(data) {
  $("#claude-dashboard").dataset.accountScope = data.accountScope;
  $("#provider-freshness").textContent = (claudeScopeLostAt ? "上次 " : "") + formatClock(data.generatedAt);
  $("#claude-exact").toggleAttribute("data-stale", Boolean(data.held?.h48 || claudeScopeLostAt));
  renderClaudeStatus(data);
  renderClaudeAccountModels(data);
  renderClaudeExact(data);
  renderClaudePools(data);
  const roots = data.collector?.projectRoots || [], localOnly = onlyDefaultRoot(roots), partial = claudePartial(data);
  $("#claude-coverage").textContent = localOnly
    ? "仅计入默认 Claude 目录，未含 T3 独立实例。"
    : (roots.length ? "已接入 " + roots.length + " 个对话目录" : "目录覆盖范围未报告")
      + (partial ? " · 仅含已记录用量" : " · 本机原生响应");
  $("#claude-gaps").textContent = sourceCoverage(data.coverage, "claude");
  renderClaudePeriods(data);
  renderClaudeWindow(data);
  syncBudgetForm(data.canCalibrateAccount ? data.budgets || {} : {});
  $("#claude-overlap").innerHTML = overlapMarkup(data, false);
}

function renderClaudeStatus(data) {
  const badge = $("#claude-collector-badge");
  if (!badge) return;
  const collector = data.collector || {};
  const states = {
    watching: "实时监测中",
    catching_up: "正在补齐历史",
    degraded: "读取受阻",
    not_started: "尚未启动",
    stopped: "已停止",
  };
  const replay = claudeReplaying(data);
  badge.textContent = replay ? "原生记录回放中" : states[collector.state] || "采集状态未报告";
  badge.className = `source-badge ${collector.state === "watching" && !replay ? "exact" : "partial"}`;
  badge.title = [
    `目录：${(collector.projectRoots || []).join("；")}`,
    `跟踪 ${number(collector.filesTracked)} 个记录文件`,
    collector.lastScanAt ? `上次扫描 ${formatClock(collector.lastScanAt)}` : "",
    collector.lastError ? `错误：${collector.lastError}` : "",
  ].filter(Boolean).join(" · ");
}

function displayedClaudeLabel() {
  const data = providerState.claudeOverview;
  return claudeAccountName(data?.accountModels?.find(a => a.accountKey === data.accountScope))
    || ({ all: "全部本机记录", unassigned: "账户未归属", unavailable: "桌面账户未确认" })[data?.accountScope] || "所选账户";
}

// The table below the cards names whose it is, also while it is being read.
function nameClaudeModels(account = providerState.claudeOverview?.accountScope) {
  const models = providerState.claudeOverview ?? claudePoolsDrawn, row = models?.accountModels?.find(a => a.accountKey === account);
  const name = ACCOUNT_LABELS[row?.slot] ?? claudeAccountName(row) ?? ({ all: "全部本机记录", unassigned: "账户未归属" })[account];
  $("#claude-recent-title").textContent = [name, "各模型用量"].filter(Boolean).join(" · ");
}

function claudeNumber(value) {
  return known(value) ? `<span title="${number(value)}">${claudeCount(value, claudePrecise)}</span>` : "未报告";
}

function claudeExactWindow(data, hours) {
  const row = data[`rolling${hours}HoursExact`];
  if (!row) return { error: `服务未返回近 ${hours} 小时原生分项` };
  const to = Date.parse(row.to);
  if (row.accountScope !== data.accountScope || row.scope !== "main_and_subagents"
      || to !== Date.parse(data.generatedAt) || to !== Date.parse(row.generatedAt)
      || to - Date.parse(row.from) !== hours * 3600000) {
    return { error: `近 ${hours} 小时的账户或时间不匹配` };
  }
  if (row.status === "unavailable" || row.status === "empty") return { ...row, totals: null, models: [] };
  if ((row.status !== "partial" && row.status !== "observed") || (row.status === "observed" && !row.totals)
      || (row.totals && (!known(row.totals.totalTokens) || !(row.totals.messages || row.side) || !row.models?.length))) {
    return { error: `近 ${hours} 小时缺少原生响应分项` };
  }
  return row;
}

const claudeSideNames = { search: "搜索", page: "抓网页", compact: "压缩", keep_warm: "保温", other: "其他" };
const claudeSideParts = (side, count) => side.parts.map(part => `${claudeSideNames[part.kind] || claudeSideNames.other} ${count(part.tokens)} · ${formatUsd(part.costUsd)}`);
// The count has them too. Until some time Claude Code did not report what all of them used.
const claudeSideText = (side, count) => `其中后台调用 <span>${count(side.tokens)} Token</span> · <span>${formatUsd(side.costUsd)}</span>`;
const claudeSideSince = since => since ? `${claudeStamp(since)} 起记全` : "";

function claudeExactTable(rows) {
  if (!rows.length) return "";
  const fields = ["Token", "调用", "其中子代理 Token / 调用", "输入", "输出", "缓存写入 5 分 / 1 小时", "缓存读取"];
  return `<table class="claude-exact-table">
    <thead><tr><th>执行模型 · 按 Token 降序</th><th>时段</th>${fields.map(title => `<th>${title}</th>`).join("")}</tr></thead>
    <tbody>${rows.map(({ model, label, totals: t, hours }) => {
      const cells = [claudeNumber(t.totalTokens), number(t.messages), `${claudeNumber(t.subagentTokens)} / ${number(t.subagentMessages)}`,
        claudeNumber(t.inputTokens), claudeNumber(t.outputTokens), `${claudeNumber(t.cacheWrite5mTokens)} / ${claudeNumber(t.cacheWrite1hTokens)}`,
        claudeNumber(t.cacheReadTokens)];
      return `<tr data-hours="${hours}">
        <th scope="row"><span class="claude-model-name"><i class="${modelSeries(model || label)}"></i>${escapeHtml(label || model || "未记录模型名")}</span>
          ${model && label && model !== label ? `<small>${escapeHtml(model)}</small>` : ""}</th>
        <td class="claude-hours">${hours} 小时</td>
        ${cells.map((v, i) => `<td data-label="${fields[i]}">${v}</td>`).join("")}</tr>`;
    }).join("")}</tbody></table>`;
}

function renderClaudeExact(data) {
  const [full, day, hour] = [48, 24, 1].map(hours => data.heldWindows?.[hours] ?? claudeExactWindow(data, hours));
  const label = data.accountScope === "unavailable" ? "跟随桌面" : escapeHtml(displayedClaudeLabel());
  nameClaudeModels(data.accountScope);
  const errors = [48, 24, 1].map(hours => claudeExactWindow(data, hours).error).filter(Boolean);
  const seen = row => row.heldAt ? " · " + formatClock(row.heldAt) + " 读数" : "";
  const replay = claudeReplaying(data);
  const missing = row => row.error || (row.status === "empty" ? "没有原生响应"
    : row.status === "unavailable" ? "账户未确认" : replay ? "回放中，暂缺分项" : "本次尚无已入账响应");
  const t = full.totals;
  const summary = t ? `<strong>${claudeNumber(t.totalTokens)} <small>Token</small></strong>
    <div>${number(t.messages)} 次调用 · 其中子代理 ${claudeNumber(t.subagentTokens)} Token / ${number(t.subagentMessages)} 次</div>${full.side ? `
    <div title="Claude Code 自己另发的请求，不算在调用次数里">${claudeSideText(full.side, claudeNumber)}${full.side.since ? `（${claudeSideSince(full.side.since)}）` : ""}</div>
    <div class="claude-breakdown">${claudeSideParts(full.side, claudeNumber).map(part => `<span>${part}</span>`).join("")}</div>` : ""}`
    : `<span class="claude-placeholder">${escapeHtml(missing(full))}</span>`;
  const breakdown = full.accountScope === "all" ? (full.accounts || []).map(group => {
    const name = claudeAccountName(data.accountModels.find(a => a.accountKey === group.accountKey)) || "未标名账户";
    return `<span>${escapeHtml(name)} ${claudeNumber(group.totals.totalTokens)}</span>`;
  }).join("") : "";
  const notes = [...new Set([full, day, hour].filter(row => row.detail && row.status === "partial").map(row => row.detail))];
  const unassigned = full.unassignedTotals;
  if (unassigned && data.canCalibrateAccount) notes.push(`全机未归属 ${number(unassigned.totalTokens)} Token，另列不计入。`);
  $("#claude-exact").innerHTML = `<h3>${label} · 滚动 48 小时${full.status === "partial" ? " · 已记录部分" : ""}${seen(full)}</h3>
    ${summary}
    ${full.to ? `<div class="claude-subtitle">${claudeStamp(full.from)} 至 ${claudeStamp(full.to)} · 本地时间</div>` : ""}
    ${breakdown ? `<div class="claude-breakdown">${breakdown}</div>` : ""}
    <div class="claude-day">近 24 小时 · ${day.totals && day.status === "partial" ? "已记 " : ""}${day.totals
      ? `${claudeNumber(day.totals.totalTokens)} Token · ${number(day.totals.messages)} 次调用` : escapeHtml(missing(day))}${seen(day)}</div>
    <div class="claude-subtitle">已记吞吐 · 近 60 分钟 ${hour.totals ? claudeNumber(hour.totals.totalTokens) + " Token/时" : escapeHtml(missing(hour))}${seen(hour)}
      · 近 24 小时 ${day.totals ? claudeNumber(day.totals.totalTokens / 24) + " Token/时" : escapeHtml(missing(day))}</div>
    ${notes.length ? `<div class="claude-subtitle">${escapeHtml(notes.join(" "))}</div>` : ""}`;
  const rows = [];
  for (const [hours, row] of [[48, full], [24, day], [1, hour]]) {
    if (row.totals) for (const model of row.models) rows.push({ ...model, hours });
  }
  $("#claude-precision").disabled = !rows.length;
  $("#claude-exact-models").innerHTML = claudeExactTable(rows) || escapeHtml(full.status === "unavailable" ?
    "可切换到全部本机记录或未归属，查看对应的模型分项。" : missing(full));
  if (!providerState.claudeError) {
    clearTimeout(claudeScopeTimer);
    const lost = claudeScopeLostAt && Date.now() - claudeScopeLostAt;
    if (claudeScopeLostAt && lost < waitSteps[1]) claudeScopeTimer = setTimeout(() => {
      if (claudeScopeLostAt && providerState.claudeOverview === data) renderClaudeExact(data);
    }, waitSteps[1] - lost);
    const state = claudeScopeLostAt ? (lost < waitSteps[1] ? "正在确认账户" : "账户范围未确认") + " · " + claudeLastLedger(data)
      : errors.join("；") || (data.accountScope === "unavailable" ? full.detail || "桌面账户未确认，请选择账户。"
      : replay ? "正在回放原生响应" : full.status === "partial" && !full.heldAt ? "原生账本仅含已记录部分" : "");
    claudeNotice("read", [state, claudeHeldNote(data)].filter(Boolean).join(" · "), !claudeScopeLostAt && !!errors.length);
  }
}

const claudePoolLabels = {
  five_hour: "5 小时额度", weekly_all: "7 天额度", weekly_opus: "Opus 7 天额度", weekly_sonnet: "Sonnet 7 天额度",
  weekly_oauth_apps: "应用 7 天额度", weekly_cowork: "Cowork 7 天额度",
};
const claudeSources = {
  t3_provider_log: "T3 事件", t3_seed_csv: "T3 存档", claude_config_cache: "本地快照",
  desktop_plan_history: "Desktop", transcript_limit_event: "触顶记录", side_call: "原生记录",
};

const validQuotaPercent = value => known(value) && value >= 0 && value <= 100;
// The native reading wins even when it is zero and a cached usedPercent is still positive.
const claudeUsage = pool => pool.percent ?? pool.usedPercent;
const claudePoolUsed = pool => {
  const used = claudeUsage(pool);
  return validQuotaPercent(used) && used > 0;
};
// What was left at a reading of the account and its period, also while its login is still to be confirmed, or null.
function claudeLeft(pool) {
  if (validQuotaPercent(pool.remainingPercent)) return pool.remainingPercent;
  if (validQuotaPercent(pool.lastObservedRemainingPercent)) return pool.lastObservedRemainingPercent;
  const used = claudeUsage(pool);
  const inactive = pool.capacityState === "inactive" || pool.state === "inactive";
  if (!["reset_pending", "unverified"].includes(pool.capacityState) && !(inactive && validQuotaPercent(used) && used > 0)) return null;
  return validQuotaPercent(used) ? 100 - used : null;
}
const claudeAgedNotes = { disconnected: "连接中断", conflict: "来源不一致", unverified: "待核对" };
const claudeSharedPools = ["five_hour", "weekly_all"];

// The pools each account has shown. An answer without a percentage for one of them, or without the pool, takes no
// number away: the last one stays, named by its own time, until a newer one comes or its period has ended.
const claudeShownPools = new Map();
function settleClaudePools(account, answeredAt) {
  const link = account.identityMap, quota = account.quota;
  const identity = link?.status === "verified" ? JSON.stringify([link.orgKey, link.plan, link.tier]) : null;
  let kept = claudeShownPools.get(account.accountKey);
  // Another organization or plan has pools of its own. A link that is only missing for the moment does not say so.
  if (!kept || (identity && kept.identity && identity !== kept.identity))
    claudeShownPools.set(account.accountKey, kept = { identity, pools: new Map() });
  kept.identity ??= identity;
  const listed = new Set();
  const rows = (quota?.status === "observed" ? quota.pools || [] : []).map(pool => {
    let key = [pool.limitScope, pool.scopeModel?.toLowerCase(), pool.windowKey?.match(/#\d+$/)?.[0]].join(" ");
    if (listed.has(key)) key += " " + pool.windowKey;
    listed.add(key);
    if (claudeLeft(pool) !== null) kept.pools.set(key, pool);
    else if (!claudePoolUsed(pool) && (pool.state === "inactive" || pool.isActive === false)) kept.pools.delete(key);
    const last = kept.pools.get(key);
    if (!last || last === pool) return pool;
    const raw = known(pool.percent) && pool.observedAt !== last.observedAt ? pool : null;
    if (pool.resetsAt && !(Math.abs(Date.parse(pool.resetsAt) - Date.parse(last.resetsAt)) <= 120000))
      return { ...pool, over: last, raw };
    return { ...last, raw, aged: pool.capacityState === "conflict" ? "conflict"
      : ["unverified", "plan_unverified", "unknown_state"].includes(pool.capacityState) ? "unverified" : "expired" };
  });
  for (const [key, last] of kept.pools) {
    if (listed.has(key)) continue;
    // The pool of one model that is no longer listed after its reset has been given up. The shared ones go on.
    if (quota?.status === "observed" && !claudeSharedPools.includes(last.limitScope) && Date.parse(last.resetsAt) <= Date.parse(answeredAt))
      kept.pools.delete(key);
    else rows.push({ ...last, aged: quota?.status === "unlinked" ? "unverified" : "expired" });
  }
  const order = pool => pool.limitScope + " " + (pool.windowKey ?? "");
  return rows.sort((a, b) => order(a) < order(b) ? -1 : order(a) > order(b) ? 1 : 0);
}

// The two limits that every page shows have one figure. The answer of the ledger adds only where it was read.
function withFigure(account, pool) {
  const figure = claudeSharedPools.includes(pool.limitScope) && account.slot && figureFor(account, claudeFigureId(account.slot, pool.limitScope));
  return figure ? { ...pool, figure } : pool;
}

function claudePoolRow(pool, summary, lost = false) {
  const { limitScope, scopeModel, state, resetsAt } = pool;
  const suffix = pool.windowKey?.match(/#\d+$/)?.[0];
  const name = (limitScope === "weekly_scoped" ? (scopeModel || "专属") + " 7 天额度" : claudePoolLabels[limitScope] || scopeModel || limitScope)
    + (suffix ? " " + suffix : "");
  if (pool.figure) {
    const { figure } = pool;
    const effective = figure.state === "off" && known(figure.left) && figure.left >= 0 && figure.left < 100
      ? { ...figure, state: "last", hold: "unconfirmed" } : figure;
    const { shown: rawShown, ring: rawRing, text, note } = quotaWords(effective, formatClock);
    const pair = formatQuotaPair(effective.left, { exact: true });
    const shown = rawShown && pair.left !== null && pair.used !== null && Boolean(text);
    const live = shown && rawRing === "live", spent = effective.state === "current" && effective.left === 0;
    const reading = spent ? '<b class="ts-spent">已用完</b>' : shown ? `<b>${live ? "余 " : ""}${escapeHtml(text)}</b> · 已用 ${escapeHtml(pair.used)}`
      : rawShown ? "暂无读数 · 已用未报告"
      : escapeHtml([text || "暂无读数", note].filter(Boolean).join(" · "));
    const reset = spent && effective.resetsAt ? formatClock(effective.resetsAt) + " 重置" : shown && note ? note : effective.resetsAt ? `${Date.parse(effective.resetsAt) <= Date.now() ? "原定" : "重置"} ${formatClock(effective.resetsAt)}` : "重置未报告";
    const from = claudeSources[pool.source] || pool.source || "原生";
    return `<div class="claude-pool-row"><span>${escapeHtml(claudePoolLabels[limitScope] || name)}</span><span>${reading}</span>
      <span>${escapeHtml(reset)}</span><small>${escapeHtml(from + (live ? " · " + formatClock(effective.readAt) : ""))}</small></div>`;
  }
  const percent = claudeUsage(pool);
  const expired = state === "expired" || Date.parse(resetsAt) <= Date.now();
  const hasUsage = claudePoolUsed(pool);
  const inactive = !hasUsage && (state === "inactive" || pool.isActive === false);
  const stale = Date.now() - Date.parse(pool.observedAt) >= 15 * 60000;
  const valid = validQuotaPercent(percent);
  const halted = summary?.collectorState !== "watching";
  const detail = hasUsage && /未生效/.test(pool.capacityDetail || "") ? "" : (pool.capacityDetail || "");
  const status = inactive ? "未生效" : expired ? "已重置" : summary?.replayPending ? "回放快照"
    : halted || stale ? "上次快照" : detail;
  const current = valid && !status && !pool.aged && !lost && pool.capacityState === "active"
    && validQuotaPercent(pool.remainingPercent) && pool.fullPercent === 100 && Date.parse(pool.observedAt) <= Date.now()
    && (((state === "observed" || (hasUsage && state === "inactive")) && known(Date.parse(resetsAt))) || idleClaudeSnapshot(pool));
  const currentPair = current ? formatQuotaPair(pool.remainingPercent) : null;
  const isCurrent = Boolean(currentPair?.left && currentPair?.used);
  // The last reading of this period, or what was left before the reset. Neither is what is left now.
  const over = inactive ? null : pool.over ?? (expired && claudeLeft(pool) !== null ? pool : null);
  const rawLast = !isCurrent && !over && !inactive && valid ? claudeLeft(pool) : null;
  const lastPair = rawLast !== null ? formatQuotaPair(rawLast) : null;
  const last = lastPair?.left && lastPair?.used ? rawLast : null;
  const pair = isCurrent ? currentPair : last !== null ? lastPair : null;
  const usedValue = pair && (!known(percent) || Math.abs(100 - (isCurrent ? pool.remainingPercent : last) - percent) <= 1e-6)
    ? pair.used : valid ? formatQuotaPercent(percent) : null;
  const used = usedValue !== null ? `${isCurrent || last !== null ? "已用" : "原报"} ${usedValue}` : "已用未报告";
  // A newer percentage that the service could not match is named as what the source reported.
  const raw = pool.raw && validQuotaPercent(pool.raw.percent) ? `原报 ${formatQuotaPercent(pool.raw.percent)}（${formatClock(pool.raw.observedAt)}）` : "";
  const overLeft = over ? claudeLeft(over) : null;
  const reading = isCurrent ? `<b>余 ${escapeHtml(pair.left)}</b> · ${escapeHtml(used)}`
    : escapeHtml((over ? ["已重置，等新读数", overLeft !== null ? `重置前余 ${formatQuotaPercent(overLeft)}` : "重置前余量未报告", raw]
      : last !== null ? [`上次余 ${pair.left}`, raw || used]
      : [expired && !inactive ? "已重置，等新读数" : status || "暂无余量读数", used]).filter(Boolean).join(" · "));
  const reset = resetsAt ? `${expired || inactive ? "原定" : "重置"} ${formatClock(resetsAt)}` : "重置未报告";
  const { observedAt, source: from } = over ?? pool;
  const note = last === null ? "" : lost ? claudeAgedNotes.disconnected
    : claudeAgedNotes[pool.aged ?? (pool.capacityState === "unverified" || summary?.replayPending || halted ? "unverified" : "")] || "等新读数";
  const source = observedAt ? `${claudeSources[from] || from || "原生"} · ${formatClock(observedAt)}${over || note ? " 读数" : ""}${note && " · " + note}` : "无观测";
  return `<div class="claude-pool-row"><span>${escapeHtml(name)}</span><span>${reading}</span>
      <span>${escapeHtml(reset)}</span><small>${escapeHtml(source)}</small></div>`;
}

let claudePoolExpiry;
function renderClaudePools(data) {
  // Every answer lists the pools of all accounts. One that is drawn again brings no older readings back.
  const readAt = answer => answer.quotaAt ?? answer.generatedAt;
  if (claudePoolsDrawn && Date.parse(readAt(claudePoolsDrawn)) > Date.parse(readAt(data)))
    data = { ...data, accountModels: claudePoolsDrawn.accountModels, quotaSummary: claudePoolsDrawn.quotaSummary, quotaAt: readAt(claudePoolsDrawn) };
  const container = $("#claude-pools");
  const summary = data.quotaSummary;
  const accounts = (data.accountModels || []).filter(a => a.accountKey !== "unassigned");
  const settled = accounts.map(account => settleClaudePools(account, readAt(data))
    .filter(pool => listedClaudeScope(account.slot, pool.limitScope)).map(pool => withFigure(account, pool)));
  claudePoolsDrawn = data;
  clearTimeout(claudePoolExpiry);
  const now = Date.now();
  const deadlines = settled.flat().flatMap(p =>
    [Date.parse(p.resetsAt), Date.parse(p.observedAt) + 15 * 60000 + 1]).filter(t => t > now);
  if (deadlines.length) claudePoolExpiry = setTimeout(() => {
    if (providerState.provider === "claude" && claudePoolsDrawn === data) renderClaudePools(data);
  }, Math.min(...deadlines) - now);
  const issue = ({ degraded: "额度读取受阻", stopped: "额度采集已停止", unavailable: "额度采集未接入" })[summary?.collectorState];
  const state = [!issue && summary?.replayPending ? "回放中 · 仅列快照" : "",
    summary?.lastPassAt ? "核对于 " + formatClock(summary.lastPassAt) : "尚无采集时点", claudeSlow].filter(Boolean).join(" · ");
  const panes = accounts.map((account, index) => {
    const selected = account.accountKey === data.accountScope;
    const quota = account.quota;
    const rows = settled[index];
    const find = name => rows.filter(row => row.limitScope === name);
    const group = name => find(name).length ? find(name) : [{ limitScope: name }];
    const special = rows.filter(row => !claudeSharedPools.includes(row.limitScope));
    const detail = quota?.status === "observed" ? "" : quota?.detail || "服务未返回分池读数";
    return `<section class="claude-pool" data-selected="${selected}">
      <button class="claude-pick" type="button" data-claude-account="${index}" aria-pressed="${selected}">
        ${escapeHtml(claudeAccountName(account))}<span>${selected ? "正在查看" : "查看账本"}</span></button>
      ${group("five_hour").map(row => claudePoolRow(row, summary, claudeLost)).join("")}
      ${listedClaudeScope(account.slot, "weekly_all") ? group("weekly_all").map(row => claudePoolRow(row, summary, claudeLost)).join("")
        + (special.map(row => claudePoolRow(row, summary, claudeLost)).join("") || '<div class="claude-subtitle">单个模型的 7 天额度未报告</div>') : ""}
      ${detail ? `<div class="claude-subtitle">${escapeHtml(detail)}</div>` : ""}</section>`;
  });
  const html = `<div class="claude-pool-head"><h3>各账户额度</h3><span>${escapeHtml(state)}</span></div>
    <div class="claude-panes">${panes.join("") || "未确认可核对额度的账户"}</div>`;
  if (claudePoolMarkup !== html || !container.children.length) {
    const index = document.activeElement?.dataset.claudeAccount;
    container.innerHTML = html;
    claudePoolMarkup = html;
    if (index !== undefined) container.querySelector(`[data-claude-account="${index}"]`)?.focus({ preventScroll: true });
  }
  const issues = [summary?.quarantinedObservations ? `已隔离 ${number(summary.quarantinedObservations)} 条` : "",
    summary?.unlinkedObservations ? `未关联到账户 ${number(summary.unlinkedObservations)} 条` : ""].filter(Boolean);
  $("#claude-quota-coverage").textContent = issues.length ? "额度观测 · " + issues.join(" · ") : "";
  claudeNotice("quota", issue || "", !!issue);
  $("#claude-jump").textContent = data.canCalibrateAccount ? "填写本账户 5 小时读数" :
    accounts.length ? "选择账户查看重置或录入读数" : "选择本机记录范围";
}

function renderClaudePeriods(data) {
  const container = $("#claude-periods"), periods = data.periods || [], partial = claudePartial(data);
  if (!container) return;
  const since = periods.find(period => period.side?.since)?.side.since;
  $("#claude-periods-account").textContent = displayedClaudeLabel() + " · 各周期用量" + (since ? " · 后台调用 " + claudeSideSince(since) : "");
  // The overview counts all accounts. What the chosen one leaves of that is named with it.
  const rest = ({ allTokens, unassignedTokens }) => {
    const parts = [data.accountScope !== "all" && ["全部账户", allTokens],
      data.accountScope !== "unassigned" && [data.accountScope === "all" ? "其中未归属" : "未归属", unassignedTokens]];
    const text = parts.filter(part => part && known(part[1])).map(([name, tokens]) =>
      `<span title="${number(tokens)}">${name} ${claudeCount(tokens)}</span>`).join(" · ");
    return text && `<small>${text}</small>`;
  };
  // Yesterday's "today" says nothing about the new day.
  const newDay = new Date(data.generatedAt).toDateString() !== new Date().toDateString();
  if (!periods.length) {
    container.textContent = "未返回各周期用量，请检查采集目录与账户归属。";
    return;
  }
  container.innerHTML = periods.map(period => {
    if (newDay && ["today", "yesterday"].includes(period.key))
      return `<div><span>${escapeHtml(period.label)}</span><span class="claude-placeholder">新的一天，等新读数</span></div>`;
    const totals = period.totals || {};
    if (!totals.messages && !totals.totalTokens) {
      const unresolved = providerState.claudeOverview.accountScope === "unavailable";
      const text = unresolved ? "待选账户" : claudeReplaying(providerState.claudeOverview) ? "回放中" : "无响应记录";
      return `<div><span>${escapeHtml(period.label)}</span><span class="claude-placeholder">${text}</span>${rest(period)}</div>`;
    }
    const cost = totals.totalTokens > 0 && !totals.costUsd ? "费率未收录" : formatUsd(totals.costUsd);
    return `<div>
      <span>${escapeHtml(period.label)}</span>
      <strong title="${escapeHtml(`共 ${number(totals.totalTokens)} · 输入 ${number(totals.inputTokens)} · 输出 ${number(totals.outputTokens)} · 缓存写入 ${number(totals.cacheWriteTokens)} · 缓存读取 ${number(totals.cacheReadTokens)}`)}">${partial && known(totals.totalTokens) ? "已记 " : ""}${claudeCount(totals.totalTokens)}</strong>
      <small>${escapeHtml(cost)} · <span>${number(totals.messages)} 次调用</span> · <span>${number(totals.sessions)} 个会话</span></small>
      ${period.side ? `<small title="${escapeHtml(claudeSideParts(period.side, claudeCount).join("\n"))}">${claudeSideText(period.side, claudeCount)}</small>` : ""}
      ${rest(period)}
    </div>`;
  }).join("");
}

function formatWindowRange(start, end) {
  const endDate = new Date(end);
  const endText = !end || Number.isNaN(endDate.getTime()) ? "未知"
    : new Date(start).toDateString() === endDate.toDateString()
      ? endDate.toLocaleTimeString("zh-CN", { hour: "2-digit", minute: "2-digit" }) : claudeStamp(end);
  return `${formatClock(start)}–${endText}`;
}

function claudeStamp(time) {
  return new Date(time).toLocaleString("zh-CN", { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
}

function claudeCount(value, precise = false) {
  if (!known(value)) return "未报告";
  if (precise || value < 10000) return number(value);
  const large = value >= 1e8;
  return (value / (large ? 1e8 : 1e4)).toLocaleString("zh-CN", { maximumFractionDigits: large ? 2 : 1 })
    + (large ? " 亿" : " 万");
}

function percentText(value) {
  return known(value) ? formatQuotaPercent(value) : "未知";
}

function setClaudeCalibration(enabled) {
  for (const control of document.querySelectorAll("#claude-calibration-form :is(button,input), #claude-budget-form :is(button,input)")) {
    control.disabled = !enabled;
  }
}


function claudeReplaying(data) {
  // The native transcript scan and the quota snapshot collector finish independently.
  const c = data.collector;
  if (["stopped", "degraded", "not_started"].includes(c?.state)) return false;
  return !!c?.transcriptScanPending || c?.state === "catching_up"
    || (c?.lastScanAt === null && data.rolling48HoursExact?.status === "partial");
}


function renderClaudeWindow(data) {
  const container = $("#claude-block");
  const badge = $("#claude-block-badge");
  if (!container) return;
  const scoped = data.canCalibrateAccount !== false;
  setClaudeCalibration(scoped);
  const account = data.accountModels?.find(a => a.accountKey === data.accountScope);
  $("#claude-calibration-scope").textContent = scoped ? `${claudeAccountName(account) || "所选账户"} · 5 小时手录供本机核对，原生读数不变。`
    : "请先选择具体账户，再录入读数或编辑预算。";
  if (!scoped) {
    badge.textContent = "各账户额度独立";
    badge.className = "source-badge partial";
    container.innerHTML = '<p class="unobserved">5 小时额度和 7 天额度按账户独立计算。请在总览选择账户查看本机窗口和手录读数。</p>';
    return;
  }
  const desktop = data.desktopQuota;
  const age = (Date.now() - Date.parse(desktop?.observedAt)) / 3600000;
  // After one round of 5 hours it no longer tells what is used now. The number stays, dimmed and with its age.
  const old = age >= 5;
  const desktopReads = [["5 小时额度已用", desktop?.fiveHourPercent, 5, "five_hour"], ["7 天额度已用", desktop?.sevenDayPercent, 168, "weekly_all"]];
  const observed = desktopReads.some(([,v])=>known(v));
  // What it once said was used stands too close to what is left now. It goes as soon as each limit it names was read later.
  const later = scope => Date.parse(account?.slot && figureFor(account, claudeFigureId(account.slot, scope))?.readAt) > Date.parse(desktop.observedAt);
  const replaced = observed && desktopReads.every(([,v,,scope]) => !known(v) || later(scope));
  const desktopReadout = replaced ? "" : `<div class="claude-desktop-quota"><small>Claude 桌面版${observed
    ? ` ${formatRelative(desktop.observedAt)}的读数（${formatClock(desktop.observedAt)}）` : " · 未读取到百分比"}</small>
    ${desktopReads.map(([label,p,hours]) => `<span class="${!known(p) || old ? "unobserved" : ""}">${label}
      <strong>${known(p) ? escapeHtml(percentText(p)) + (age >= hours ? " · 过期" : "") : "未报告"}</strong></span>`).join("")}
    ${observed && old ? '<small>现在的数看上面的<a class="cf-link" href="#claude-pools">各账户额度</a></small>' : ""}</div>`;
  const five = data.fiveHour || {};
  const weekly = data.weekly || {};
  const block = data.activeBlock;
  const replay = claudeReplaying(data);
  const incomplete = replay || data.rolling48HoursExact?.status === "partial";
  const progress = replay ? "原生记录回放中" : incomplete ? "原生记录不完整" : "";
  const recent = data.recentBlocks || [];
  const budget = data.budgets?.fiveHourUsd;
  const weekBudget = data.budgets?.weeklyUsd;
  const unpriced = five.usedTokens > 0 && !five.usedUsd;
  const usedPercent = block && !unpriced && budget > 0 && five.capacitySource === "budget" ? five.usedPercent : null;
  const hitAt = block?.limitHitAt;
  const closed = block && Date.parse(block.end) <= Date.now();
  badge.textContent = [claudeAccountName(account), progress, budget > 0 ? "手动预算" : "本机记录"].filter(Boolean).join(" · ");
  badge.className = incomplete ? "source-badge partial" : "source-badge exact";
  const head = block ? `<div class="claude-block-time">
      <strong>${escapeHtml(formatWindowRange(block.start, block.end))}</strong>
      <span>${closed ? "窗口已结束" : hitAt ? formatClock(hitAt)+" 记录到触顶" : "进行中"}</span>
    </div>
    <small class="claude-bounds">${block.officialBounds
      ? "起止时间取自 Claude 记录的重置时间。"
      : "本机按首个请求自己划的 5 小时，不是官方重置。官方重置见各账户额度。"}</small>`
    : `<div class="empty-state compact">${incomplete ? "5 小时窗口待核对" : "本机未记录进行中的 5 小时窗口。"}</div>`;

  const meters = budget > 0 ? `<div class="claude-meter-row">
    <span>${incomplete ? "已读金额占预算" : "本机预算已用"}</span>
    <div class="claude-progress ${known(usedPercent) ? usedPercent >= 80 ? "warn" : "" : "unobserved"}">
      ${known(usedPercent) ? `<i style="width:${Math.min(100, Math.max(0, usedPercent)).toFixed(1)}%"></i>` : ""}
    </div><strong>${known(usedPercent) ? escapeHtml(percentText(usedPercent)) : unpriced ? "费率未收录" : "等待本窗记录"}</strong>
  </div>` : "";
  const stats = `<div class="claude-window-stats">
      <div><span>本窗已记 Token</span><strong>${block ? number(five.usedTokens) : incomplete ? "等待核对" : "暂无记录"}</strong>
        <small>${block ? unpriced ? "费率未收录" : "API 等价 " + formatUsd(five.usedUsd) : "等待本窗用量"}</small></div>
      <div><span>5 小时本机预算</span><strong>${budget > 0 ? formatUsd(budget) : "未设置"}</strong>
        <small>${known(usedPercent) ? "预算剩余 " + formatUsd(five.remainingUsd) : "可在下方设置"}</small></div>
      <div><span>本窗手录已用</span><strong>${known(five.readingPercent) ? escapeHtml(percentText(five.readingPercent)) : block ? "未录入" : incomplete ? "等待核对" : "无活跃窗口"}</strong>
        <small>${five.readingAt ? formatClock(five.readingAt) : "桌面用量圈"}</small></div>
      <div><span>近 15 分钟计价</span><strong>${known(five.costPerHour) && !unpriced ? formatUsd(five.costPerHour)+"/时" : "暂无计价"}</strong>
        <small>${known(five.windowCostPerHour) && !unpriced ? "本窗均值 " + formatUsd(five.windowCostPerHour) + "/时" : "按本机记录"}</small></div>
    </div>`;

  const historyInTokens = recent.some(item => item.totalTokens > 0 && !item.costUsd);
  const share = item => historyInTokens ? item.totalTokens : item.costUsd;
  const scale = Math.max(...recent.map(share).filter(known), 0.0001) * 1.08;
  const history = recent.length ? `<div class="claude-history">
      <header><span>最近的本机 5 小时${incomplete ? " · 已读部分" : ""}</span><small>${historyInTokens ? "按 Token" : "按 API 等价成本"}</small></header>
      ${recent.map(item => {
        const tag = item.limitHitAt ? "触顶" : item.isActive && Date.parse(item.end) > Date.now() ? "进行中" : "";
        const cost = item.totalTokens > 0 && !item.costUsd ? "费率未收录" : formatUsd(item.costUsd);
        return `<div class="claude-history-row ${item.limitHitAt ? "hit" : ""} ${item.isActive ? "active" : ""}">
          <span>${escapeHtml(formatWindowRange(item.start, item.end))}</span>
          <div class="claude-history-track ${known(share(item)) ? "" : "unobserved"}">${known(share(item)) ? '<i style="width:'+Math.min(100, share(item) / scale * 100).toFixed(1)+'%"></i>' : ""}</div>
          <strong title="${number(item.totalTokens)} Token">${historyInTokens ? claudeCount(item.totalTokens) : cost}</strong>
          <small>${[historyInTokens ? cost : claudeCount(item.totalTokens), tag].filter(Boolean).join(" · ")}</small>
        </div>`;
      }).join("")}
    </div>` : "";
  const weekObserved = !incomplete || weekly.usedTokens > 0 || data.periods?.some(p => p.key === "7d" && p.totals?.messages > 0);
  const weekUnpriced = weekly.usedTokens > 0 && !weekly.usedUsd;
  const weeklyNote = weekBudget > 0 ? `近 7 天 · 本机周预算 ${formatUsd(weekBudget)}，`
    + (weekObserved && !weekUnpriced && known(weekly.usedPercent)
      ? `${incomplete ? "已读金额占上限" : "已用"} ${percentText(weekly.usedPercent)}` : "占比待核对") : "未设本机周预算";
  const readings = data.limits?.manualReadings || [];
  const expanded = container.querySelector(".claude-readings")?.open;
  const focusReadings = document.activeElement?.matches(".claude-readings summary");
  const manual = readings.length ? `<details class="claude-readings"${expanded ? " open" : ""}><summary>手录记录 · ${readings.length} 次</summary>
    ${readings.map(point => `<div>${claudeStamp(point.at)} · 已用 ${escapeHtml(percentText(point.percent))}</div>`).join("")}</details>` : "";
  const progressNote = incomplete ? `<p class="forecast-note">${progress} · 截至 ${formatClock(data.generatedAt)}，仅计已入账部分。</p>` : "";
  container.innerHTML = `${desktopReadout}${progressNote}<div class="claude-window-layout">
      <div class="claude-window-main">${head}${meters}${stats}
        <p class="forecast-note">${escapeHtml(weeklyNote)}</p>${manual}</div>
      <div class="claude-window-side">${history}
      ${data.observedRates7d?.length ? `<section class="oa-cap-evidence-section"><h4>近 7 天实账 · 每活跃小时费用</h4>
        <small>每个有调用的 5 分钟段计一次，按 API 等价美元列示。</small>
        <ul>${data.observedRates7d.map(row => `<li><b>${escapeHtml(row.label)}</b> ${number(row.tokens)} Token · ${known(row.costPerActiveHour) ? formatUsd(row.costPerActiveHour) + "/时" : "计价未覆盖"}</li>`).join("")}</ul></section>` : ""}</div>
    </div>`;
  if (focusReadings) container.querySelector(".claude-readings summary")?.focus({preventScroll:true});
}

function renderClaudeAccountModels(data) {
  const select = $("#claude-account-scope");
  const status = $("#claude-account-summary");
  const accounts = data.accountModels || [];
  const current = accounts.filter(account => account.isCurrent);
  const active = current.length === 1 ? current[0] : null;
  const selected = accounts.find(account => account.accountKey === data.accountScope);
  if (select) {
    const follows = active ? `${claudeAccountName(active)} · 跟随桌面` : "跟随桌面 · 账户未确认";
    const options = `<option value="current">${escapeHtml(follows)}</option><option value="all">全部本机记录</option>` + accounts.map(account =>
      `<option value="${escapeHtml(account.accountKey)}">${escapeHtml(claudeAccountName(account))}</option>`
    ).join("") + (accounts.some(a => a.accountKey === "unassigned") ? "" : '<option value="unassigned">账户未归属</option>');
    if (select.dataset.options !== options) {
      select.innerHTML = options;
      select.dataset.options = options;
    }
    select.value = providerState.claudeAccount;
    providerState.displayedAccount = providerState.claudeAccount;
  }
  if (status) {
    const hasSubtotal = selected?.totals?.messages > 0;
    status.hidden = false;
    status.textContent = data.accountScope === "unavailable" ? "Desktop 账户尚未确认。"
      : data.accountScope === "all" ? "包含全部本机用量与账户未归属的记录。"
      : hasSubtotal ? `${claudeAccountName(selected)} · ${claudeCount(selected.totals.totalTokens)} Token · ${number(selected.totals.messages)} 次调用`
        : displayedClaudeLabel() + " · 近 30 天未记录响应";
  }
  renderClaudeModels(data.models ?? [], data.accountScope !== "all");
}

function renderClaudeModels(models, accountFiltered = false) {
  const container = $("#claude-models");
  if (!container) return;
  if (!models.length) {
    container.innerHTML = accountFiltered
      ? '<div class="empty-state compact">近 30 天暂无可确认归属到此账户的记录。</div>'
      : '<div class="empty-state compact">近 30 天没有 Claude Code 调用记录。</div>';
    return;
  }
  container.innerHTML = models.map((model, index) => {
    const totals = model.totals || {};
    const priceKnown = model.priced || totals.costUsd > 0;
    const share = known(model.tokenShare) ? Math.max(0, Math.min(1, model.tokenShare)) : null;
    const color = modelSeries(model.model || model.label);
    const shareText = share == null ? "未报告" : formatQuotaPercent(share * 100);
    return `<div class="claude-model-row">
      <div class="claude-model-name"><i class="${color}"></i><strong>${escapeHtml(model.label)}</strong>${priceKnown ? "" : '<small class="unpriced">未收录价格</small>'}</div>
      <div class="claude-model-share"><div class="rank-track${share == null ? " unobserved" : ""}">${share == null ? "" : '<i class="'+color+'" style="width:'+share * 100+'%"></i>'}</div><small>Token 占比 ${escapeHtml(shareText)}</small></div>
      <div class="claude-model-figures">
        <span title="${number(totals.totalTokens)}">${claudeCount(totals.totalTokens)} Token</span>
        <span>${priceKnown ? `API 等价 ${escapeHtml(formatUsd(totals.costUsd))}` : "费率未收录"}</span>
        <span>${escapeHtml(number(totals.messages))} 次调用</span>
        <span title="每百万 Token 的 API 等价成本，反映该模型的消耗强度">${!priceKnown || model.costPerMillionTokens == null ? "缺单位价格" : `${escapeHtml(formatUsd(model.costPerMillionTokens))}/百万`}</span>
      </div>
      <small class="claude-token-mix">输入 ${claudeNumber(totals.inputTokens)} · 输出 ${claudeNumber(totals.outputTokens)} · 缓存写入 ${claudeNumber(totals.cacheWriteTokens)} · 缓存读取 ${claudeNumber(totals.cacheReadTokens)}</small>
    </div>`;
  }).join("");
}

let claudeChart = null;

function claudeBins(timeline) {
  const start = Date.parse(timeline.start);
  const end = Date.parse(timeline.end);
  const step = timeline.bucketMinutes * 60000;
  // Buckets stand on the clock. The first one only covers what the range has of it.
  const first = Math.floor(start / step) * step;
  const count = Math.ceil((end - first) / step);
  const bins = Array.from({ length: count }, (_, i) => ({
    slot: first + i * step, start: Math.max(start, first + i * step), end: Math.min(end, first + (i + 1) * step),
    total: null, partial: false, rows: [], events: [],
  }));
  const indexAt = at => Math.floor((at - first) / step);
  timeline.series.forEach((model, index) => {
    for (const point of model.points || []) {
      const bin = bins[indexAt(Date.parse(point.bucketStart))];
      if (!bin) continue;
      if (known(point.totalTokens)) bin.total = (bin.total ?? 0) + point.totalTokens;
      else bin.partial = true;
      bin.rows.push({ index, label: model.label || model.model, tokens: point.totalTokens, calls: point.messages });
    }
  });
  for (const frame of timeline.windows || []) {
    for (const [date, label] of [[frame.start, frame.officialBounds ? "记录窗起点" : "本机推算起点"],
      [frame.limitHitAt, "触顶"], [frame.end, frame.officialBounds ? "记录的重置时间" : "本机预计结束"]]) {
      const at = Date.parse(date);
      if (at >= start && at <= end) {
        const bin = bins[at === end ? count - 1 : indexAt(at)];
        bin.events.push(label + " " + formatClock(at));
      }
    }
  }
  return bins;
}

function claudeBucketTime(bin) {
  const from = new Date(bin.start), to = new Date(bin.end);
  if (from.getTimezoneOffset() !== to.getTimezoneOffset()) {
    const fmt = new Intl.DateTimeFormat("zh-CN", { hour:"2-digit", minute:"2-digit", timeZoneName:"shortOffset" });
    return fmt.format(from) + " 至 " + fmt.format(to);
  }
  const right = from.toDateString() === to.toDateString() ?
    to.toLocaleTimeString("zh-CN", { hour:"2-digit", minute:"2-digit", hourCycle:"h23" }) : claudeStamp(to);
  return claudeStamp(from) + " 至 " + right;
}

function claudeBucketUsage(bin, generated) {
  if (!bin.rows.length) return bin.start >= generated ? "尚未到达" : "未记录响应";
  const calls = bin.rows.every(row => known(row.calls))
    ? number(bin.rows.reduce((sum, row) => sum + row.calls, 0)) + " 次调用" : "调用数未报告";
  const amount = bin.total === null ? "调用缺少计量"
    : (bin.partial ? "部分已记 " : "已记录 ") + number(bin.total) + " Token";
  return amount + " · " + calls;
}

function selectClaudeBucket(index, { manual = true, announce = false, tooltip = false } = {}) {
  if (!claudeChart) return;
  const { bins, generated, start, end } = claudeChart;
  index = Math.max(0, Math.min(bins.length - 1, index));
  const bin = bins[index];
  const at = (bin.start + bin.end) / 2;
  const left = 100 * (at - start) / (end - start);
  const total = claudeBucketUsage(bin, generated);
  const parts = bin.rows.map(row => `${row.label} · ${known(row.tokens) ? number(row.tokens) + " Token" : "未报告 Token"} · ${number(row.calls)} 次`);
  const label = claudeBucketTime(bin);
  const events = bin.events.slice();
  if (bin.start < generated && generated < bin.end) events.push("已读至 " + formatClock(generated));
  if (manual) claudeChart.selectedAt = bin.slot;
  const reading = [label, total, ...parts, ...events].join("；");
  const input = $("#claude-bucket-index");
  if (input.valueAsNumber !== index) input.value = index;
  if (input.getAttribute("aria-valuetext") !== reading) input.setAttribute("aria-valuetext", reading);
  const buttons = $("#claude-buckets").querySelectorAll("button");
  buttons[0].setAttribute("aria-disabled", String(index === 0));
  buttons[1].setAttribute("aria-disabled", String(index === bins.length - 1));
  const readout = $("#claude-bucket-reading");
  readout.innerHTML = `<strong>${escapeHtml(label)} · ${escapeHtml(total)}</strong>
    ${parts.map((part,i) => `<span>${bin.rows[i].index+1}. ${escapeHtml(part)}</span>`).join("")}
    ${events.map(event => `<span>${escapeHtml(event)}</span>`).join("")}`;
  if (announce) $("#claude-bucket-announcement").textContent = reading;
  $("#claude-cursor").style.left = left + "%";
  const tip = $("#claude-bucket-tip");
  if (tooltip) {
    tip.innerHTML = readout.innerHTML;
    tip.style.left = left > 50 ? "0" : "auto";
    tip.style.right = left > 50 ? "auto" : "0";
  } else tip.textContent = "";
}

function renderClaudeTimeline(timeline) {
  const container = $("#claude-timeline");
  const legend = $("#claude-timeline-legend");
  const previous = claudeChart?.selectedAt;
  const series = timeline.series;
  const start = Date.parse(timeline.start);
  const end = Date.parse(timeline.end);
  const generated = Date.parse(timeline.generatedAt);
  const windowMode = timeline.mode === "window";
  const bins = claudeBins(timeline);
  const measured = bins.filter(bin => bin.total !== null);
  const peak = measured.length ? Math.max(...measured.map(bin => bin.total)) : null;
  const maximum = Math.max(peak, 1);
  const width = 900;
  const height = 220;
  const x = time => width * Math.min(1, Math.max(0, (time - start) / (end - start)));
  const colors = series.map(item => modelSeries(item.model || item.label));
  const measuredZero = bin => bin.total === 0 && !bin.partial;
  const bars = bins.map(bin => {
    const w = x(bin.end) - x(bin.start);
    const mid = x(bin.start) + w/2;
    if (measuredZero(bin)) return `<circle class="claude-zero" cx="${mid}" cy="${height-4}" r="2"/>`;
    let offset = height;
    return bin.rows.map(row => {
      if (!(row.tokens > 0)) return "";
      const barHeight = row.tokens / maximum * height;
      offset -= barHeight;
      const attrs = `x="${x(bin.start) + w*.07}" y="${offset}" width="${w*.86}" height="${barHeight}"`;
      const pattern = row.index % 3;
      return `<rect class="${colors[row.index]}" ${attrs}/>${pattern ? `<rect fill="url(#claude-pattern-${pattern})" ${attrs}/>` : ""}`;
    }).join("");
  }).join("");
  const shading = [];
  const marks = [];
  const resets = [];
  const markWindows = end - start <= 8 * 24 * 3600000;
  if (windowMode) {
    if (generated < end) {
      shading.push(`<rect class="claude-future" x="${x(generated)}" y="0" width="${width-x(generated)}" height="${height}"/>`);
      marks.push(`<line class="claude-now" x1="${x(generated)}" x2="${x(generated)}" y1="0" y2="${height}" vector-effect="non-scaling-stroke"/>`);
    }
  } else if (markWindows) {
    for (const frame of timeline.windows || []) {
      const a = Date.parse(frame.start), b = Date.parse(frame.end);
      if (frame.isActive) shading.push(`<rect class="claude-window-active" x="${x(a)}" y="0" width="${x(b)-x(a)}" height="${height}"/>`);
      if (frame.officialBounds && b > start && b <= end) {
        resets.push(`<i class="claude-reset" style="left:${x(b)/width*100}%" aria-hidden="true"></i>`);
      }
      if (a > start && a < end) {
        marks.push(`<line class="claude-window-edge${frame.officialBounds ? " official" : ""}" x1="${x(a)}" x2="${x(a)}" y1="0" y2="${height}" vector-effect="non-scaling-stroke"/>`);
      }
    }
  }
  for (const frame of timeline.windows || []) {
    const hit = Date.parse(frame.limitHitAt);
    if (hit >= start && hit <= end && (markWindows || windowMode)) {
      marks.push(`<line class="claude-limit-mark" x1="${x(hit)}" x2="${x(hit)}" y1="0" y2="${height}" vector-effect="non-scaling-stroke"/>`);
    }
  }
  const bucketText = timeline.bucketMinutes >= 60 ? `${timeline.bucketMinutes/60} 小时` : `${timeline.bucketMinutes} 分钟`;
  const windowTitle = windowMode ? generated >= end ? "上一个窗口" : "本机 5 小时窗"
    : providerState.claudeRange.window ? "无单一窗口 · 近 5 小时" : "本机记录";
  const peakText = peak === null ? "没有计量点" : `峰值 ${claudeCount(peak)} Token`;
  const marksNote = windowMode ? (generated < end ? "竖线为采集时点" : "") : markWindows && timeline.windows?.length ?
    "实线为记录起点，虚线为推算起点" : "";
  const last = bins.findLastIndex(bin => bin.start < generated);
  const missing = bins.slice(0, last+1).filter(bin => bin.total === null).length;
  claudeDetailText.timeline = [displayedClaudeLabel(), windowTitle, `每 ${bucketText} · ${peakText}`,
    marksNote, resets.length ? "▼ 重置时间" : "", missing ? `${missing} 段无计量` : "", bins.some(measuredZero) ? "● 已记零值" : "",
    "更新于 " + formatClock(generated)].filter(Boolean).join(" · ");
  writeClaudeDetailNote("timeline");
  const ticks = peak > 0 ? [claudeCount(peak), claudeCount(peak/2), "0"] : ["","","0"];
  const axis = [start, (start+end)/2, end].map(time => `<span>${claudeStamp(time)}</span>`).join("");
  container.innerHTML = `<div class="claude-y-axis">${ticks.map(t => `<span>${t && t + " Token"}</span>`).join("")}</div>
    <div id="claude-plot">
      <svg viewBox="0 0 ${width} ${height}" preserveAspectRatio="none" role="img" aria-label="每 ${bucketText} 的原生 Token 用量，${peakText}">
        <defs>
          <pattern id="claude-pattern-1" width="6" height="6" patternUnits="userSpaceOnUse"><path d="M0 0L6 6" stroke="var(--bg)" opacity=".55" stroke-width="2"/></pattern>
          <pattern id="claude-pattern-2" width="6" height="6" patternUnits="userSpaceOnUse"><circle cx="3" cy="3" r="1.5" fill="var(--bg)" opacity=".55"/></pattern>
        </defs>
        ${shading.join("")}
        <path class="claude-grid" d="M0 0H900 M0 110H900"/>
        ${bars}${marks.join("")}
      </svg>
      ${resets.join("")}
      <i id="claude-cursor"></i><div id="claude-bucket-tip" aria-hidden="true"></div>
    </div>
    <div class="claude-axis">${axis}</div>`;
  legend.innerHTML = series.map((item, i) => `<span><i class="${colors[i]}" data-pattern="${i%3}"></i>${i+1}. ${escapeHtml(item.label || item.model)}
    · ${claudeNumber(item.totalTokens)} Token · API 等价 ${escapeHtml(item.totalTokens > 0 && item.costUsd === 0 ? "费率未收录" : formatUsd(item.costUsd))}</span>`).join("");
  $("#claude-bucket-index").disabled = false;
  $("#claude-bucket-index").max = bins.length-1;
  claudeChart = { bins, generated, start, end };
  const kept = bins.findIndex(bin => bin.slot === previous);
  const recent = bins.findLastIndex(bin => bin.total !== null);
  selectClaudeBucket(kept >= 0 ? kept : recent >= 0 ? recent : last, { manual: kept >= 0 });
}

function initializeClaudeTimeline() {
  const input = $("#claude-bucket-index");
  input.addEventListener("input", () => selectClaudeBucket(Number(input.value)));
  $("#claude-buckets").addEventListener("click", event => {
    const button = event.target.closest("[data-step]");
    if (button && button.getAttribute("aria-disabled") !== "true") {
      selectClaudeBucket(Number(input.value) + Number(button.dataset.step), { announce: true });
    }
  });
  const plot = $("#claude-timeline");
  function point(event) {
    if (!claudeChart || !event.target.closest("#claude-plot")) return;
    const bounds = $("#claude-plot").getBoundingClientRect();
    const { start, end, bins } = claudeChart;
    const at = start + (event.clientX - bounds.left) / bounds.width * (end - start);
    const i = bins.findIndex(bin => at < bin.end);
    selectClaudeBucket(i < 0 ? bins.length - 1 : i, { tooltip: event.type === "pointermove" });
  }
  plot.addEventListener("pointermove", event => { if (event.pointerType === "mouse") point(event); });
  // A synthesized tap click can snap to a nearby SVG line. Use the physical
  // release position for touch/pen; vertical swipes cancel the pointer.
  plot.addEventListener("pointerup", event => {
    if (event.isPrimary && event.pointerType !== "mouse") point(event);
  });
  plot.addEventListener("click", event => {
    if (!event.pointerType || event.pointerType === "mouse") point(event);
  });
  plot.addEventListener("pointerout", event => {
    if (!event.relatedTarget?.closest?.("#claude-plot") && claudeChart) $("#claude-bucket-tip").textContent = "";
  });
}

const claudePageSize = 10;
let claudeSessionPage = 0;

function renderClaudeSessions(list) {
  const body = $("#claude-sessions-body");
  const badge = $("#claude-sessions-badge");
  if (!body) return;
  const rows = list?.sessions || [];
  const pages = $("#claude-pages");
  const max = Math.max(0, Math.ceil(rows.length / claudePageSize) - 1);
  claudeSessionPage = Math.min(max, Math.max(0, claudeSessionPage));
  const start = claudeSessionPage * claudePageSize;
  const sessions = rows.slice(start, start + claudePageSize);
  for (const button of pages.querySelectorAll("button")) {
    const prev = Number(button.dataset.page) < 0;
    button.setAttribute("aria-disabled", String(claudeSessionPage === (prev ? 0 : max)));
  }
  const span = sessions.length === 1 ? String(start + 1) : `${start+1}–${start+sessions.length}`;
  const range = rows.length ? `第 ${span} 条 · 最近 ${rows.length} 条` : "";
  if ($("#claude-page-range").textContent !== range) $("#claude-page-range").textContent = range;
  if (badge && list) {
    claudeDetailText.sessions = `${number(list.total)} 个会话 · ${formatClock(list.generatedAt)}`;
    writeClaudeDetailNote("sessions");
  }
  if (!sessions.length) {
    body.innerHTML = '<tr><td colspan="7"><div class="empty-state compact">还没有 Claude Code 会话记录。</div></td></tr>';
    return;
  }
  const html = sessions.map(session => {
    const totals = session.totals || {};
    return `<tr>
      <td data-label="会话" class="claude-session-title"><strong title="${escapeHtml(session.sessionId)}">${escapeHtml(session.title)}</strong><small>${escapeHtml([session.entrypoint === "claude-desktop" ? "桌面版" : session.entrypoint, session.gitBranch && session.gitBranch !== "HEAD" ? session.gitBranch : ""].filter(Boolean).join(" · "))}${session.subagentMessages ? ` · 子代理 ${escapeHtml(String(session.subagentMessages))} 次` : ""}</small></td>
      <td data-label="项目" title="${escapeHtml(session.cwd || "")}">${escapeHtml(session.project)}</td>
      <td data-label="模型">${escapeHtml((session.models || []).join("、") || "未知")}</td>
      <td data-label="提问 / 调用">${escapeHtml(`${number(session.prompts)} / ${number(session.messages)}`)}</td>
      <td data-label="Token" title="${escapeHtml(`共 ${number(totals.totalTokens)} · 输入 ${number(totals.inputTokens)} · 输出 ${number(totals.outputTokens)} · 缓存写入 ${number(totals.cacheWriteTokens)} · 缓存读取 ${number(totals.cacheReadTokens)}`)}">${claudeCount(totals.totalTokens)}</td>
      <td data-label="API 等价成本">${escapeHtml(totals.totalTokens > 0 && !totals.costUsd ? "费率未收录" : formatUsd(totals.costUsd))}</td>
      <td data-label="最近活动" title="${escapeHtml(formatClock(session.lastAt))}">${escapeHtml(formatRelative(session.lastAt))}</td>
    </tr>`;
  }).join("");
  if (body.innerHTML !== html && !globalThis.__tsI18n?.sameMarkup(body, html)) body.innerHTML = html;
}

function syncBudgetForm(budgets) {
  if (providerState.budgetFormDirty) return;
  const five = $("#claude-budget-five");
  const week = $("#claude-budget-week");
  if (five && document.activeElement !== five) five.value = budgets.fiveHourUsd ?? "";
  if (week && document.activeElement !== week) week.value = budgets.weeklyUsd ?? "";
}

function claudeScopeOf(account) {
  // "current" is a selection alias, never an account cache key.
  const current = (providerState.claudeOverview ?? claudePoolsDrawn)?.accountModels?.filter(item => item.isCurrent) ?? [];
  return account === "current" ? (current.length === 1 ? current[0].accountKey : null) : account;
}

function showClaudeAccount(next) {
  const previous = providerState.claudeOverview, scope = claudeScopeOf(next);
  const select = $("#claude-account-scope"), listed = select.value;
  providerState.claudeAccount = next;
  select.value = next;
  // An account that the list does not have yet comes into it with its first answer.
  if (select.value !== next) select.value = listed;
  // The same account under its other name: nothing on the page changes.
  if (previous && previous.accountScope === scope && !claudeScopeLostAt) {
    providerState.displayedAccount = next;
    return;
  }
  const cached = claudeAccountSnapshots.get(scope);
  resetClaudeAccountDisplay(cached ? "正在更新所选账户" : "正在读取所选账户");
  if (cached) {
    providerState.claudeOverview = cached;
    renderClaude(cached);
    claudeForecast?.show(cached);
    for (const panel of Object.keys(claudeDetails)) void loadClaudeDetail(panel, true, true);
  } else {
    if (claudePoolsDrawn) renderClaudePools({ ...claudePoolsDrawn, accountScope: scope });
    nameClaudeModels(scope);
  }
}

// The link of a card opens the tables of that account. It is for this look only: `claudeChosen` is the account that the
// page follows otherwise, and is back as soon as the page is left or another one is picked. `claudeCard` is the card that
// was clicked last, until an answer of its account is there. As long as the ledger cannot name that account, the page
// keeps the tables that it has. `claudeNamed` says that its accounts are those who are signed in now.
let claudeChosen = null, claudeCard = null, claudeNamed = false;
function lookAtClaude(card) {
  if (claudeCard !== card) dropClaudeCard();
  claudeCard = card;
  // The card says which account it is with the beginning of the key that the ledger has. The name of the card alone may
  // stand for someone else in a ledger that was read before another login.
  const account = claudePoolsDrawn?.accountModels?.find(row => card.account ? row.accountKey.startsWith(card.account)
    : claudeNamed && row.slot === card.slot)?.accountKey;
  if (!account) return false;
  card.account = account;
  if (account !== providerState.claudeOverview?.accountScope || claudeScopeLostAt) {
    const own = claudeChosen ?? providerState.claudeAccount, back = claudeScopeOf(own) === account;
    claudeChosen = back ? null : own;
    showClaudeAccount(back ? own : account);
    void refreshClaude({ force: true });
  }
  if (card.settled?.(true)) $(card.target ?? "#claude-recent-title").scrollIntoView();
  return true;
}
function dropClaudeCard() {
  const card = claudeCard;
  claudeCard = null;
  card?.settled?.(false);
}
function endClaudeLook() {
  dropClaudeCard();
  if (claudeChosen === null) return;
  const own = claudeChosen;
  claudeChosen = null;
  showClaudeAccount(own);
}

function initializeClaudeControls() {
  initializeClaudeTimeline();
  $("#claude-forecast-calibrate").addEventListener("click", () => $("#claude-jump").click());
  $("#claude-forecast-refresh").addEventListener("click", () => {
    if (providerState.claudeError || !providerState.claudeOverview || claudeForecast?.needsIdentity) {
      void refreshClaude({ force: true });
    } else void updateClaudeForecast(providerState.claudeOverview, true);
  });
  $("#claude-pages").addEventListener("click", event => {
    const button = event.target.closest("[data-page]");
    if (!button || button.getAttribute("aria-disabled") === "true") return;
    claudeSessionPage += Number(button.dataset.page);
    renderClaudeSessions(providerState.claudeSessions);
  });
  const select = $("#claude-account-scope");
  select.addEventListener("change", () => {
    claudeChosen = null;
    dropClaudeCard();
    showClaudeAccount(select.value);
    void refreshClaude({ force: true });
  });
  $("#claude-pools").addEventListener("click", event => {
    const button = event.target.closest("[data-claude-account]");
    if (!button) return;
    const accounts = claudePoolsDrawn.accountModels.filter(a => a.accountKey !== "unassigned");
    const account = accounts[Number(button.dataset.claudeAccount)];
    if (account.accountKey !== claudePoolsDrawn.accountScope) {
      select.value = account.accountKey;
      select.dispatchEvent(new Event("change"));
      select.focus({ preventScroll: true });
      select.scrollIntoView({ block: "center", behavior: "instant" });
    } else {
      const exact = $("#claude-exact");
      exact.focus({ preventScroll: true });
      exact.scrollIntoView({ block: "start", behavior: "instant" });
    }
  });
  $("#claude-jump").addEventListener("click", () => {
    const input = $("#claude-calibration-percent");
    const target = input.disabled ? select : input;
    target.focus({ preventScroll: true });
    target.scrollIntoView({ block: "center" });
  });
  $("#claude-precision").addEventListener("click", event => {
    claudePrecise = !claudePrecise;
    event.currentTarget.setAttribute("aria-pressed", String(claudePrecise));
    if (providerState.claudeOverview) renderClaudeExact(providerState.claudeOverview);
  });
  for (const button of document.querySelectorAll("[data-claude-retry]")) {
    button.addEventListener("click", () => void loadClaudeDetail(button.dataset.claudeRetry, true));
  }
  setClaudeCalibration(false);
  $("#claude-rescan")?.addEventListener("click", async event => {
    const button = event.currentTarget;
    const status = $("#claude-rescan-status");
    const selection = providerState.claudeSelection;
    const label = (globalThis.__tsI18n?.sourceText(button) ?? button.textContent);
    const focused = document.activeElement === button;
    button.disabled = true;
    button.textContent = "正在扫描…";
    if (status) {
      status.hidden = false;
      status.textContent = "正在从头重新读取全部对话记录，核对是否有遗漏…";
    }
    try {
      const result = await api(`/api/v1/claude/rescan?account=${encodeURIComponent(providerState.claudeAccount)}`, {
        method: "POST",
        body: "{}",
        timeoutMilliseconds: rescanTimeoutMilliseconds,
      });
      if (selection !== providerState.claudeSelection) return;
      const scan = result.scan || {};
      const seconds = known(scan.elapsedMilliseconds) ? scan.elapsedMilliseconds / 1000 : null;
      const megabytes = known(scan.bytesRead) ? scan.bytesRead / 1048576 : null;
      const found = !known(scan.newMessages) || !known(scan.addedTokens) ? "未返回新增调用和 Token 计数。"
        : scan.newMessages > 0 || scan.addedTokens > 0
        ? `补入 ${number(scan.newMessages)} 次调用、${formatTokens(scan.addedTokens)} Token（${formatUsd(scan.addedCostUsd)}）。`
        : "没有发现遗漏，数据已是最新（平时新记录写入后 1–2 秒内就会自动读入）。";
      if (status) {
        status.textContent = `${formatClock(scan.finishedAt)} 扫描完成：从头核对 ${number(scan.files)} 个记录文件、${amount(megabytes, megabytes < 10 ? 1 : 0)} MB，用时 ${amount(seconds)} 秒；${found}`;
      }
    } catch (error) {
      if (selection !== providerState.claudeSelection) return;
      if (status) status.textContent = `扫描失败：${error.message || error}`;
    } finally {
      button.disabled = false;
      button.textContent = label;
      if (focused && document.activeElement === document.body && providerState.provider === "claude" &&
          selection === providerState.claudeSelection) button.focus({ preventScroll: true });
    }
    void refreshClaude({ force: true });
  });
  $("#claude-timeline-range")?.addEventListener("click", event => {
    const button = event.target.closest("[data-hours]");
    if (!button) return;
    providerState.claudeRange = {
      hours: Number(button.dataset.hours),
      bucket: Number(button.dataset.bucket),
      window: button.dataset.window === "current",
    };
    for (const item of event.currentTarget.querySelectorAll("[data-hours]")) {
      item.setAttribute("aria-pressed", String(item === button));
    }
    void loadClaudeDetail("timeline", true);
  });
  const form = $("#claude-budget-form");
  form?.addEventListener("input", () => { providerState.budgetFormDirty = true; });
  form?.addEventListener("submit", async event => {
    event.preventDefault();
    const status = $("#claude-budget-status");
    const scope = providerState.claudeOverview?.accountScope;
    const selection = providerState.claudeSelection;
    if (providerState.claudeError || providerState.claudeAccount !== providerState.displayedAccount || !providerState.claudeOverview?.canCalibrateAccount) return;
    const parse = value => {
      const number = Number(value);
      return value === "" || !Number.isFinite(number) || number <= 0 ? null : number;
    };
    try {
      await api(`/api/v1/claude/budgets?account=${encodeURIComponent(scope)}`, {
        method: "POST",
        body: JSON.stringify({
          fiveHourUsd: parse($("#claude-budget-five").value),
          weeklyUsd: parse($("#claude-budget-week").value),
        }),
      });
      if (selection !== providerState.claudeSelection || providerState.claudeOverview?.accountScope !== scope) return;
      providerState.budgetFormDirty = false;
      if (status) status.textContent = displayedClaudeLabel() + " · 已保存本机预算，清空即可取消。";
      void refreshClaude();
    } catch (error) {
      if (selection !== providerState.claudeSelection || providerState.claudeOverview?.accountScope !== scope) return;
      if (status) status.textContent = `保存失败：${error.message || error}`;
    }
  });
  const sendCalibration = async (percent, successText) => {
    const status = $("#claude-calibration-status");
    const scope = providerState.claudeOverview?.accountScope;
    const selection = providerState.claudeSelection;
    if (providerState.claudeError || providerState.claudeAccount !== providerState.displayedAccount || !providerState.claudeOverview?.canCalibrateAccount) return;
    const block = providerState.claudeOverview.activeBlock;
    if (percent !== null && block && Date.parse(block.end) <= Date.now()) {
      status.textContent = "5 小时窗口已结束，请核对新读数。";
      void refreshClaude();
      return;
    }
    try {
      await api(`/api/v1/claude/calibration?account=${encodeURIComponent(scope)}`, {
        method: "POST",
        body: JSON.stringify({ fiveHourPercent: percent }),
      });
      if (selection !== providerState.claudeSelection || providerState.claudeOverview?.accountScope !== scope) return;
      const input = $("#claude-calibration-percent");
      if (Number(input.value) === percent || percent === null) input.value = "";
      if (status) status.textContent = displayedClaudeLabel() + " · 5 小时 · " + successText;
      void refreshClaude();
    } catch (error) {
      if (selection !== providerState.claudeSelection || providerState.claudeOverview?.accountScope !== scope) return;
      if (status) status.textContent = `记录读数失败：${error.message || error}`;
    }
  };
  $("#claude-calibration-form")?.addEventListener("submit", event => {
    event.preventDefault();
    const input = $("#claude-calibration-percent");
    const value = Number(input?.value);
    if (!input?.value || !Number.isFinite(value) || value < 0 || value > 100) {
      const status = $("#claude-calibration-status");
      if (status) status.textContent = "请输入 0 到 100 之间的百分比（Claude 桌面版用量圈里“5 小时”的数字）。";
      return;
    }
    void sendCalibration(value, `已记录 ${value}%，可与原生读数核对。`);
  });
  $("#claude-calibration-clear")?.addEventListener("click", () => {
    void sendCalibration(null, "已清除本账户全部手录，保留原生读数。");
  });
}

document.addEventListener("visibilitychange", () => {
  if (document.hidden) {
    stopOpeningCheck();
    clearTimeout(glanceRefreshTimer);
    clearTimeout(glanceHiddenTimer);
    keepLastLook();
    return;
  }
  shownAt = Date.now();
  // Before the first picture: the timer of the figures stood still.
  glanceStore?.figures.tick();
  if (glanceStore) {
    // A reading may have grown old or ended since, and the day may have changed. The overview sees to its cards itself.
    if (activeGlanceView !== "overview") glanceViews.get(activeGlanceView)?.render("store");
    if (!glanceWarmDone) glanceStore.schedulePrewarm(glancePrewarmPlan);
    if (glanceReady(activeGlanceView)) {
      lastGlanceFocusAt = Date.now();
      void revalidateGlance(activeGlanceView, "visible");
      scheduleHiddenGlance();
    }
  }
  if (providerState.provider === "t3") t3Dashboard?.refresh();
  else if (providerState.provider === "claude") void refreshClaude();
  else if (providerState.provider === "codex") { openForecast(); void refreshLedgerChange(); }
});

// A window that was visible but not focused keeps polling slowly; when it is clicked, show current
// data at once instead of waiting for the next slow poll.
let lastGlanceFocusAt = -Infinity;
window.addEventListener("focus", () => {
  if (document.hidden || !glanceStore || !glanceReady(activeGlanceView)) return;
  if (Date.now() - lastGlanceFocusAt < 3000) return;
  lastGlanceFocusAt = Date.now();
  void revalidateGlance(activeGlanceView, "visible");
});

const overviewRoute = "/api/v1/overview/bootstrap";
const glanceRouteTimes = new Map();
let glanceRefreshTimer;
let glanceHiddenTimer;
let glanceWarmDone = false;
let lastCodexRevision = -1;
let lastCodexPrewarm = -Infinity;
let shownAt = Date.now();
// Reading ahead for the OpenAI page keeps the service busy for several seconds. A window that is only looked at for
// a moment would pay for it with a slower overview, and be put away before the answer.
const lookMilliseconds = 8000;
let lastGlanceFence;

export function glanceStats() { return glanceStore && { ...glanceStore.stats(), prewarmed: glanceWarmDone }; }

function syncGlanceAlignment() {
  document.body.dataset.glanceAligned = String($("#dashboard-grid").classList.contains("glance-layout"));
}

const overviewReasonLabels = Object.freeze({
  balance_unavailable: "当前额度余额不可用",
  mapping_unavailable: "模型与额度池映射尚未证实",
  pool_unavailable: "必要池缺失、适用性不明或已失效",
  expired: "已过重置时刻",
  no_history: "该池尚无历史观测",
  native_coverage_unknown: "原生账本覆盖状态待确认",
  t3_coverage_unknown: "T3 覆盖状态待确认",
  coverage_unknown: "覆盖状态待确认",
  no_coverage: "本时段暂无已核来源覆盖",
  pending_usage: "存在待核实的来源重叠用量",
  t3_overlap_excluded: "T3 重叠未计入",
  estimate_unavailable: "OpenAI 估算层不可用",
  model_unknown: "模型名称缺失或未通过安全校验",
  undated_turn: "存在缺少时间戳的记录，未计入统计",
  t3_hourly_buckets: "T3 仅提供 60 分钟小时桶，不拆分钟",
  refresh_pending: "后台正在刷新最新快照",
  refresh_failed: "刷新失败，保留同代上次有效数据",
  timeout: "本机读取超时 · 等待重试",
});

function syncOverviewStatus() {
  const path = glanceStore?.header(overviewRoute);
  const outcome = glanceStore?.outcome(overviewRoute);
  const badge = $("#provider-health");
  const freshness = $("#provider-freshness");
  const link = $("#provider-reading");
  link.href = activeGlanceView === "deepseek" ? "#ds-models" : "#ov-breakdown";
  const persisted = path ? null : glanceStore?.query({ provider: "all", poolScope: "usage", timeRange: "today" })
    .find(entry => entry.key.route === overviewRoute && entry.provenance === "persisted");
  const time = path ? formatClock(path.asOf) : persisted ? formatClock(persisted.asOf) : "等待读数";
  if (freshness.textContent !== time) freshness.textContent = time;
  const failed = path?.refreshState === "failed" || outcome?.status === "failed";
  const unavailable = path?.coverage === "unavailable" || outcome?.status === "unavailable";
  const refreshing = path?.refreshPending || path?.refreshState === "refreshing" || !path;
  const state = failed ? "failed" : unavailable ? "unavailable" : refreshing ? "refreshing" : path.coverage;
  const explain = code => overviewReasonLabels[code] ?? t3Glance.glanceReason?.(code) ?? ("服务返回了未约定的原因（" + code + "），请检查接口版本");
  const reasons = (path?.reasons ?? []).map(explain);
  if (outcome?.reason && !path?.reasons.includes(outcome.reason)) reasons.push(explain(outcome.reason));
  const ds = activeGlanceView === "deepseek";
  const { countState: count, countPeriod = "" } = ds && switchRoot("deepseek")?.dataset || {};
  const counts = {ready:countPeriod ? countPeriod + "已核" : "已核用量",partial:countPeriod + "部分用量",previous:"上次快照",loading:"首次读取",
    missing:"计数暂缺",failed:"刷新失败"};
  const warming = refreshing && !persisted && (!path || unavailable) && outcome?.status !== "unavailable";
  const label = failed ? (path ? "刷新失败，保留上次数据" : "本机读取失败")
    : warming ? (path ? "等待读数" : "首次读取") : unavailable ? "来源不可用" : persisted ? "上次快照"
    : ds && Object.hasOwn(counts,count) ? counts[count] : refreshing ? "后台更新中" : "实时监测";
  const savedAt = persisted ? "上次打开 " + formatClock(persisted.receivedAt) + " 的快照" : "";
  const accessible = [ds ? "DeepSeek 用量" : "四家总览状态", label, savedAt,
    refreshing && !failed && !warming && "后台核对", ...reasons].filter(Boolean).join(" · ");
  link.removeAttribute("title");
  if (link.getAttribute("aria-label") !== accessible) link.setAttribute("aria-label", accessible);
  if (badge.lastElementChild.textContent !== label) badge.lastElementChild.textContent = label;
  badge.className = "status-pill " + (failed || count === "failed" || unavailable && !warming ? "error"
    : warming || persisted ? "stale" : count === "partial" ? "degraded" : count === "ready" ? "healthy"
      : refreshing || count === "missing" || count === "previous" || count === "loading" ? "stale" : "healthy");
  const root = switchRoot("overview");
  if (root && root.dataset.state !== state) root.dataset.state = state;
}

// Pages that are drawn from the packet of the overview. The other cards of the OpenAI page ask for themselves.
const readsOverview = id => id === "overview" || id === "openai" || id === "deepseek";

function viewRoutes(id) {
  const declared = glanceViews.get(id)?.routes();
  if (readsOverview(id)) return declared ?? [overviewRoute];
  if (id === "google" && declared) {
    const to = Date.now();
    return declared.map(path => path === "/api/v1/t3/antigravity/observations"
      ? path + "?" + new URLSearchParams({
        from: new Date(to - 86400000).toISOString(), to: new Date(to).toISOString(),
      }) : path);
  }
  return declared;
}

// After the handshake each visible page can catch up on its own. The
// legacy chart prewarm can take seconds, and is not a dependency.
function glanceReady(id) {
  return glanceWarmDone || (Object.hasOwn(suppliers, id) && Boolean(glanceStore?.header(overviewRoute)));
}

// The service is still reading it, or was not there yet when the page asked for it the first time.
const glancePending = route => {
  const header = glanceStore.header(route);
  return header ? Boolean(header.refreshPending || header.refreshState === "refreshing") : glanceStore.outcome(route)?.status === "failed";
};

function scheduleGlanceRefresh() {
  clearTimeout(glanceRefreshTimer);
  if (!glanceReady(activeGlanceView) || document.hidden) return;
  const id = activeGlanceView;
  const routes = id === "overview" ? [overviewRoute] : viewRoutes(id) ?? [];
  if (!routes.length) return;
  const record = glanceRouteTimes.get(id);
  const backoff = Number.isInteger(record?.backoff) && record.backoff >= 0 ? Math.min(5, record.backoff) : 0;
  const maxPoll = readsOverview(id) ? 15000 : 60000;
  const delay = Math.min(...routes.map((route, i) => {
    const header = glanceStore.header(route);
    // The window is often looked at for a few seconds only: while the server is still rebuilding,
    // ask again soon, and fall back to the slow pace only if it stays pending. The overview route
    // holds that request until the running rebuild is published, so nothing is gained by waiting.
    const held = route === overviewRoute && header?.refreshPending && header.refreshState === "refreshing";
    if (glancePending(route)) return [held ? 0 : 500, 1000, 2000, 4000, 8000, 15000][backoff] ?? 15000;
    // The first route sets the pace of a page. The others only matter while they are being read.
    return i ? Infinity : header?.validUntil ? Math.max(1000, Math.min(maxPoll, Date.parse(header.validUntil) - Date.now() - 2000)) : maxPoll;
  }));
  glanceRefreshTimer = setTimeout(() => void revalidateGlance(id, "scheduled"), delay);
}

async function revalidateGlance(id, reason) {
  if (!glanceStore || document.hidden || !Object.hasOwn(suppliers, id)) return;
  if (!glanceWarmDone && reason !== "generation" && (!glanceReady(id) || id !== activeGlanceView)) return;
  if (id === "openai" && reason === "generation") openForecast();
  const record = glanceRouteTimes.get(id) ?? { at: -Infinity, pending: false, backoff: 0 };
  if (reason === "visible" || reason === "switch") record.backoff = 0;
  if (record.pending) return; // The request under way sets the next one when it is done.
  if (["prefetch", "switch"].includes(reason) && Date.now() - record.at < 10000) {
    if (id === activeGlanceView) scheduleGlanceRefresh();
    return;
  }
  record.pending = true;
  record.at = Date.now();
  glanceRouteTimes.set(id, record);
  try {
    await glanceStore.revalidate(id, { reason });
    const waiting = (id === "overview" ? [overviewRoute] : viewRoutes(id) ?? []).filter(glancePending);
    const currentBackoff = Number.isInteger(record.backoff) && record.backoff >= 0 ? record.backoff : 0;
    const pending = waiting.length > 0, snapshot = waiting.map(route => glanceStore.header(route)?.asOf).join();
    const progress = record.lastSnapshot !== snapshot;
    record.lastSnapshot = snapshot;
    record.backoff = pending && !progress && reason === "scheduled" ? Math.min(5, currentBackoff + 1) : 0;
  } finally {
    record.pending = false;
    if (id === activeGlanceView) scheduleGlanceRefresh();
  }
  const revision = glanceStore.fence()?.inputRevisions.codex;
  if (glanceWarmDone && revision > lastCodexRevision && Date.now() - lastCodexPrewarm >= 60000 && id === activeGlanceView
      && Date.now() - shownAt >= lookMilliseconds) {
    await prewarmLegacyCodex();
  }
  if (id === "overview" && typeof notifyHarnessesOverviewUpdated === "function") {
    notifyHarnessesOverviewUpdated();
  }
}

function prefetchGlance(id) {
  return revalidateGlance(id, "prefetch");
}

async function prewarmLegacyCodex() {
  if (document.hidden || providerState.provider === "codex" || !readToken()) return;
  lastCodexPrewarm = Date.now();
  lastCodexRevision = glanceStore.fence()?.inputRevisions.codex ?? lastCodexRevision;
  const pending = [];
  window.dispatchEvent(new CustomEvent("tokenscope:glance-prewarm", {
    detail: { store: glanceStore, storeKey, waitUntil: promise => pending.push(promise) },
  }));
  await Promise.all(pending);
  if (document.hidden || providerState.provider === "codex" || providerState.forecastLoading) return;
  const request = providerState.forecastRequest;
  try {
    // Nobody is looking at this forecast yet: take what the service has or is already computing.
    const data = await readCodexForecast(false, true);
    if (request !== providerState.forecastRequest || forecastProblem(data)) return;
    acceptForecast(data);
    if (providerState.provider === "codex") renderForecast();
  } catch { /* the foreground capacity request supplies its own error state */ }
}

function scheduleHiddenGlance() {
  clearTimeout(glanceHiddenTimer);
  if (!glanceWarmDone || document.hidden) return;
  glanceHiddenTimer = setTimeout(async () => {
    for (const id of Object.keys(suppliers)) {
      if (document.hidden) break;
      if (id !== activeGlanceView && !(readsOverview(id) && (id !== "overview" || readsOverview(activeGlanceView)))) await revalidateGlance(id, "background");
    }
    scheduleHiddenGlance();
  }, 120000);
}

async function attachGlanceView(id, load, deps) {
  const root = switchRoot(id);
  if (!root) return;
  let factory;
  try { factory = await load(); }
  catch {
    for (const slot of root.querySelectorAll("[data-slot]")) glanceShell.skeleton(slot, "request_failed");
    return;
  }
  if (!factory) return;
  let view;
  const open = () => {
    view = factory(root, deps);
    glanceViews.set(id, view);
    view.render("mount");
  };
  try { open(); }
  catch {
    // What the browser kept of the last look can come from another version of this page. Without it the page starts empty.
    view?.dispose();
    glanceStore.forget();
    open();
  }
  // OpenAI chart data kept for a later tab switch is not part of the overview.
  const relevant = id === "overview" ? ({ key }) => !key.poolScope.startsWith("legacy:")
    : ({ key }) => key.provider === id;
  glanceStore.subscribe(id, relevant, () => view.render("store"));
  if (id === activeGlanceView) view.activate();
}

// A hidden page still has everything in memory. The copy in the browser's storage is for the next time it is opened:
// it is written when the page closes and, for a page that never gets to that, at most every ten minutes when hidden.
let lookKeptAt = -Infinity;
function keepLastLook(closing = false) {
  if (!glanceStore || (!closing && Date.now() - lookKeptAt < 10 * 60000)) return;
  lookKeptAt = Date.now();
  glanceStore.save();
  lastReplies.save();
}

function initializeGlance() {
  glanceViews = new Map();
  glanceScroll = new Map();
  if (!$("#overview-dashboard") && !$("#anthropic-view") && !$("#google-view")) return;
  let storage;
  try { storage = localStorage; } catch { storage = null; }
  let pageDrawn;
  const drawn = Promise.race([new Promise(done => { pageDrawn = done; }), new Promise(done => setTimeout(done, 3000))]);
  glanceStore = createSupplierStore({ fetchJson: api, navigationId: crypto.randomUUID(), storage, includeQuickLook: true, drawn });
  lastGlanceFence = glanceStore.fence();
  lastReplies = createShelf({ storage, owner: () => glanceStore.fence() });
  const { figures } = glanceStore, known = lastReplies.last("quota")?.data;
  pageFigures.current = figures;
  if (Array.isArray(known)) figures.recall(known);
  figures.subscribe(ids => {
    lastReplies.put("quota", figures.all());
    if (ids.some(id => id.startsWith("openai."))) {
      window.dispatchEvent(new Event("tokenscope:quota-figures"));
      renderForecast();
    }
    if (ids.some(id => id.startsWith("claude.")) && providerState.provider === "claude" && claudePoolsDrawn) renderClaudePools(claudePoolsDrawn);
    if (ids.some(id => id.startsWith("claude.")) && providerState.provider === "claude") claudeForecast?.paint();
    if (ids.some(id => id.startsWith("google"))) t3Dashboard?.redrawLimits();
    if (activeGlanceView === "anthropic" && ids.some(id => id.startsWith("claude."))
      || activeGlanceView === "google" && ids.some(id => id.startsWith("google"))) syncSourceStatus();
  });
  window.addEventListener("tokenscope:quota", ({ detail }) => glanceStore.receiveQuota(detail));
  recallForecast();
  document.getElementById("deepseek-view")?.addEventListener("tokenscope:deepseek-state", () => {
    if (activeGlanceView === "deepseek") syncOverviewStatus();
  });
  $("#anthropic-view")?.addEventListener("tokenscope:claude-account", ({ detail }) => lookAtClaude(detail));
  const unmountQuickLook = mountQuickLook(document, glanceStore, storage, (id, key) => {
    // A drill-through should not replace the normal startup preference.
    applyProvider(id, { persist: false });
    if (id === "overview") return;
    const button = document.querySelector('#provider-switch [data-provider="' + id + '"]');
    const root = switchRoot(id);
    const section = id === "openai" ? "forecast-models" : id === "deepseek" ? "ds-channels"
      : id === "google" ? (root?.dataset.slotVariantGoogle === "v3" ? "gg-r1b" : "gg-r1a")
      : key === "anthropic-personal" && root?.dataset.slotVariantAnthropic === "v3" ? "an-r1b" : "an-r1a";
    button?.focus({preventScroll:true});
    requestAnimationFrame(() => {
      if (activeGlanceView !== id || document.activeElement !== button) return;
      const target = document.getElementById(section);
      if (!target?.getClientRects().length) return;
      if (!target.hasAttribute("tabindex")) target.tabIndex = -1;
      target.focus({preventScroll:true});
      // The detail header can gain a navigation row. ResizeObserver runs
      // after this frame, so use the measured edge rather than stale padding.
      const box = target.getBoundingClientRect();
      const edge = (document.querySelector(".topbar")?.getBoundingClientRect().bottom ?? 0) + 10;
      // Keep the period and coverage in sight if they fit with the routes.
      // A stacked account card must show its readings, not just its title.
      const usage = id === "deepseek" && document.getElementById("ds-usage")?.getBoundingClientRect();
      const top = usage && box.bottom - usage.top <= window.innerHeight - edge ? usage.top : box.top;
      if (top < edge || box.bottom > window.innerHeight || top > window.innerHeight - 100)
        window.scrollBy({top:top-edge,behavior:"instant"});
    });
  });
  glanceShell = createGlanceShell(document);
  onLegacyUnauthorized = () => glanceStore.abortAll("unauthorized");
  const deps = { store: glanceStore, shell: glanceShell, accountLabels: ACCOUNT_LABELS, lastReplies,
    format: { formatTokens, formatPercent, resetLabel, modelSeries, known, number, localZone,
      windowLabel: t3Glance.windowLabel, accountLabels: ACCOUNT_LABELS } };
  void attachGlanceView("openai", async () => createOpenAiUsage, deps);
  void attachGlanceView("deepseek", async () => (await import("./deepseek.js")).createDeepSeekView, deps);
  const attachViews = loaders => Promise.allSettled(Object.entries(loaders)
    .map(([id, load]) => attachGlanceView(id, load, deps))).then(pageDrawn);
  const attachDefaultViews = () => attachViews({
    overview: async () => (await import("./overview-dashboard.js")).createOverviewView,
    anthropic: async () => (await import("./claude-forecast.js?v=capacity-v1")).createAnthropicView,
    google: () => t3Glance.createGoogleView,
  });
  const search = location.search;
  const params = new URLSearchParams(search);
  const defaultVariant = window.__TOKENSCOPE_DEFAULT_VARIANT__ ?? {
    baseVariant: "v2",
    slotVariants: { hero: "v4", usage: "v2", quota: "v3", flow: "v3", anthropic: "v3", google: "v3" },
    preview: "0",
  };
  if (params.has("variant") || params.has("mix") || defaultVariant) {
    void import("./variant-loader.js").then(({ parseVariantConfig, applyVariantConfig, createVariantOrchestrator }) => {
      const config = parseVariantConfig(search, defaultVariant);
      if (!config.enabled) {
        applyVariantConfig(document, config);
        void attachDefaultViews().then(() => scrollClassicCompare(location.hash));
        return;
      }
      const orchestrator = createVariantOrchestrator({ document, config, api, heroApi: api, ...deps,
        onForecastUpdate(conversions) {
          const enabled = conversions.unifiedEnabled("openai");
          const wasEnabled = Boolean(providerState.forecastConversions);
          providerState.forecastConversions = enabled ? conversions : null;
          if (enabled || wasEnabled) renderForecast();
        },
      });
      void attachViews(Object.fromEntries(["overview", "anthropic", "google"].map(id => [id, () => orchestrator.loadView(id)])));
    });
  } else attachDefaultViews();
  glanceStore.subscribe("status", () => true, () => {
    const fence = glanceStore.fence();
    if (lastGlanceFence && fence && (lastGlanceFence.bootId !== fence.bootId
        || lastGlanceFence.scopeEpoch !== fence.scopeEpoch)) {
      claudeAccountSnapshots.clear();
      claudeDetailResults.clear();
      // It was asked for before the login changed.
      claudeAhead = null;
      resetForecastScope();
      ++providerState.claudeRequest;
      if (providerState.provider === "claude") void refreshClaude();
      t3Dashboard?.anew();
      glanceRouteTimes.clear();
      clearTimeout(glanceRefreshTimer);
      void revalidateGlance(activeGlanceView, "generation");
      notifyHarnessesOverviewUpdated({ force: true });
    }
    lastGlanceFence = fence;
    if (!harnessesOverviewBootstrapped && glanceStore.header(overviewRoute)) {
      harnessesOverviewBootstrapped = true;
      scheduleHarnessesMount();
    }
    if (["overview", "deepseek", "google", "anthropic"].includes(activeGlanceView)) syncSourceStatus();
  });
  new MutationObserver(syncGlanceAlignment).observe($("#dashboard-grid"), { attributes: true, attributeFilter: ["class"] });
  window.addEventListener("beforeunload", () => {
    disposeHarnessesMount();
    unmountQuickLook?.();
    clearTimeout(glanceRefreshTimer);
    clearTimeout(glanceHiddenTimer);
    for (const view of glanceViews.values()) view.dispose();
    keepLastLook(true);
    glanceStore.dispose();
  });
}

let harnessesController = null;
let harnessesMountRequested = false;
let harnessesMountTimer = null;
let harnessesDisposed = false;
let harnessesOverviewBootstrapped = false;

function scheduleHarnessesMount() {
  if (harnessesDisposed || harnessesMountRequested || harnessesController) return;
  if (!harnessesOverviewBootstrapped && glanceStore?.header?.(overviewRoute)) {
    harnessesOverviewBootstrapped = true;
  }
  if (viewMode !== "full" || activeGlanceView !== "overview" || !harnessesOverviewBootstrapped) return;
  if (!readToken()) return;
  const harnessesMount = document.getElementById("ov-harnesses-root");
  if (!harnessesMount) return;
  harnessesMountRequested = true;
  harnessesMountTimer = setTimeout(() => {
    harnessesMountTimer = null;
    if (harnessesDisposed || activeGlanceView !== "overview" || !readToken()) {
      harnessesMountRequested = false;
      return;
    }
    void import("./harnesses-controller.js").then(({ mountHarnessesController }) => {
      if (harnessesDisposed || harnessesController) return;
      if (viewMode !== "full" || activeGlanceView !== "overview" || !readToken()) {
        harnessesMountRequested = false;
        return;
      }
      harnessesController = mountHarnessesController(harnessesMount, {
        overviewRoot: document.getElementById("overview-dashboard"),
        getToken: readToken,
        tz: localZone,
        locale: () => document.documentElement?.lang || "zh-CN",
        onResponse: noteBuild,
        onUnauthorized: () => onLegacyUnauthorized?.(),
        autoLoad: true,
      });
    }).catch(() => {
      harnessesMountRequested = false;
    });
  }, 0);
}

function notifyHarnessesOverviewUpdated(options = {}) {
  if (harnessesDisposed) return;
  if (!harnessesOverviewBootstrapped && glanceStore?.header?.(overviewRoute)) {
    harnessesOverviewBootstrapped = true;
  }
  if (!harnessesController) {
    scheduleHarnessesMount();
    return;
  }
  harnessesController.notifyOverviewUpdated?.(options);
}
globalThis.addEventListener?.("tokenscope:langchange", () => harnessesController?.render());

function disposeHarnessesMount() {
  harnessesDisposed = true;
  harnessesMountRequested = false;
  clearTimeout(harnessesMountTimer);
  harnessesMountTimer = null;
  harnessesController?.dispose();
  harnessesController = null;
}

// The compact page has one card of the overview packet and nothing else of it.
function followOpenAiUsage() {
  // It begins with the counts that the full page kept, and keeps none itself.
  let storage;
  try { storage = localStorage; } catch { storage = null; }
  const store = createSupplierStore({ fetchJson: api, navigationId: crypto.randomUUID(), storage });
  const card = createOpenAiUsage(switchRoot("openai"), { store, format: { formatTokens, number, localZone } });
  let timer;
  const read = async () => {
    clearTimeout(timer);
    if (document.hidden) return;
    await store.request(overviewRoute);
    clearTimeout(timer);
    timer = setTimeout(read, store.header(overviewRoute)?.refreshPending ?? true ? 2000 : 60000);
  };
  store.subscribe("openai", () => true, card.render);
  document.addEventListener("visibilitychange", read);
  card.activate();
  void read();
}

const glancePrewarmPlan = {
  visible: () => !document.hidden,
  routes: viewRoutes,
  overviewReady() {
    scheduleGlanceRefresh();
    readClaudeAhead();
    harnessesOverviewBootstrapped = true;
    scheduleHarnessesMount();
  },
  legacy: prewarmLegacyCodex,
  done() {
    glanceWarmDone = true;
    for (const id of ["overview", "anthropic", "google"]) {
      const existing = glanceRouteTimes.get(id);
      // The foreground request must clear the same pending record it set.
      if (existing?.pending) continue;
      glanceRouteTimes.set(id, {
        at: existing?.at ?? -Infinity,
        pending: Boolean(existing?.pending),
        backoff: Number.isInteger(existing?.backoff) && existing.backoff >= 0 ? existing.backoff : 0,
      });
    }
    scheduleGlanceRefresh();
    scheduleHiddenGlance();
  },
};

function decodeOverviewHashId(hash) {
  if (typeof hash !== "string" || !hash.startsWith("#")) return "";
  try { return decodeURIComponent(hash.slice(1)); } catch { return hash.slice(1); }
}

function isOverviewCompareHash(hash) {
  const id = decodeOverviewHashId(hash);
  return id === "ov-compare" || id.startsWith("ov-compare-");
}

function scrollClassicCompare(hash) {
  if (viewMode !== "full" || document.documentElement.dataset.uiVariant || !isOverviewCompareHash(hash)) return;
  const id = decodeOverviewHashId(hash);
  const align = () => {
    const compare = document.getElementById("ov-compare");
    if (!compare || compare.closest("[hidden]") || !compare.getClientRects().length) return false;
    const raw = document.getElementById(id);
    const target = raw && (raw === compare || compare.contains(raw)) ? raw : compare;
    const scrollTarget = target.closest(".uf-window, .ov-basis, section") || compare;
    const focusTarget = target === compare
      ? document.getElementById("ov-compare-h") || compare
      : target.closest(".uf-window")?.querySelector("h4")
        || (target.matches("section") ? target.querySelector("h3") : null)
        || target;
    scrollTarget.scrollIntoView({ block: "start", behavior: "instant" });
    const active = document.activeElement;
    if (!active || active === document.body || active === document.documentElement || !compare.contains(active)) {
      if (!focusTarget.hasAttribute("tabindex")) focusTarget.tabIndex = -1;
      focusTarget.focus({ preventScroll: true });
    }
    return true;
  };
  const shell = document.getElementById("app-shell");
  if (shell?.hidden) {
    const observer = new MutationObserver(() => {
      if (!shell.hidden) {
        observer.disconnect();
        requestAnimationFrame(align);
      }
    });
    observer.observe(shell, { attributes: true, attributeFilter: ["hidden"] });
    return;
  }
  requestAnimationFrame(align);
}

if (viewMode === "full") {
  t3Dashboard = createT3Dashboard($("#t3-dashboard"), api, () => lastReplies);
  initializeClaudeControls();
  initializeGlance();
  window.addEventListener("hashchange", () => {
    if (!isOverviewCompareHash(location.hash)) return;
    if (activeGlanceView !== "overview") applyProvider("overview", { persist: false });
    scrollClassicCompare(location.hash);
  });
}
if (viewMode === "compact") followOpenAiUsage();
initializeProviderSwitch();
glanceStore?.schedulePrewarm(glancePrewarmPlan);
if (viewMode !== "full") {
  void refreshForecast();
  void refreshLedgerChange();
}
window.addEventListener("tokenscope:quota-reading",syncLiveForecast);
// The service has just read what was written while the window was away. An answer from before that would stand for 15 seconds.
window.addEventListener("tokenscope:ledger-committed", () => {
  if (activeGlanceView === "openai") void glanceStore?.request(overviewRoute, { force: true }).then(scheduleGlanceRefresh);
});
window.addEventListener("tokenscope:usage-ledger",event=>acceptUsageLedger(event.detail));
if (viewMode !== "overlay") {
  matchMedia("(max-width: 719px)").addEventListener("change",renderForecast);
  $("#ledger-details")?.addEventListener("toggle", () => void refreshLedgerChange());
  $("#ledger-change-refresh").addEventListener("click",()=>void refreshLedgerChange(true));
  document.addEventListener("click", event => {
    if (event.target.closest('a[href="#forecast-models"]')) {
      event.preventDefault();
      const target = $("#forecast-table-title") || $("#forecast-models");
      target.focus({preventScroll:true});
      target.scrollIntoView({block:"start",behavior:"instant"});
    }
    const copy = event.target.closest("[data-copy-balance]");
    if (copy) void copyBalance(copy);
    if (event.target.closest('[data-retry-forecast]:not([aria-disabled="true"])')) void refreshForecast({manual:true});
    if (event.target.closest("[data-retry-claude]")) void refreshClaude({force:true});
  });
}
