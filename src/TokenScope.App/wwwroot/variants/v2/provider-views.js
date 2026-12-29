import { poolName } from "./overview-panels.js";
import { googleQuotaSource, reasonLabel, renderQuotaHistoryChart, renderTokenFlowChart } from "./charts-wiring.js";

const opus = Object.freeze({ modelId: "claude-opus-5-6", label: "Opus 5.6", family: "opus" });
const fable = Object.freeze({ modelId: "claude-fable-5-2", label: "Fable 5.2", family: "fable" });
const neon = Object.freeze({ modelId: "gemini-4-neon", label: "Gemini 4 Neon" });
const slots = ["school", "personal"];
const periods = new Map([
  ["today", "今日"], ["yesterday", "昨日"], ["7d", "近 7 天"], ["30d", "近 30 天"], ["all", "全部历史"],
]);
const count = n => Number.isSafeInteger(n) && n >= 0;
const percent = n => Number.isFinite(n) && n >= 0 && n <= 100;
const join = (...parts) => parts.filter(Boolean).join(" · ");
const accountName = (ctx, slot) => ctx.accountLabels?.[slot] ?? (slot === "school" ? "机构" : "个人");
const markup = new WeakMap();

function put(node, html) {
  if (markup.get(node) === html) return;
  node.innerHTML = html;
  markup.set(node, html);
}

function calendar(timeZone) {
  const date = new Intl.DateTimeFormat("zh-CN", { timeZone, year: "numeric", month: "2-digit", day: "2-digit" }).format;
  const clock = new Intl.DateTimeFormat("zh-CN", { timeZone, hour: "2-digit", minute: "2-digit", hourCycle: "h23" }).format;
  function at(now) {
    const today = date(now);
    function stamp(value, short = false) {
      const t = Date.parse(value);
      if (!Number.isFinite(t)) return "";
      const day = date(t);
      if (short && day === today) return clock(t);
      return (day.slice(0, 4) === today.slice(0, 4) ? day.slice(5) : day) + " " + clock(t);
    }
    const beginsToday = t => Number.isFinite(t) && date(t) === today && date(t - 1) !== today;
    return { now, stamp, beginsToday, date };
  }
  return { timeZone, date, at };
}

// Each chart owns its extended windows and their requests. The resident view
// only remounts a changed seed, or a different account, timezone or generation.
function chartSlot(slot, ctx, mount) {
  let handle, identity, signature;
  return {
    update(who, header, inputs) {
      const key = JSON.stringify([header?.asOf, header?.coverage, header?.reasons, inputs]);
      if (handle && identity === who && (handle.extended || key === signature)) {
        signature = key;
        return;
      }
      handle?.dispose();
      handle = mount(slot, ctx);
      identity = who;
      signature = key;
    },
    selectAccount() { handle?.selectAccount?.(); },
    deactivate() { handle?.deactivate?.(); },
    dispose() { handle?.dispose(); },
  };
}

function linkDiagnostics(doc, anthropic) {
  const nav = anthropic ? "claude" : "t3";
  const original = anthropic ? "#claude-summary-title" : "#t3-title";
  const target = anthropic ? "#an-r1a" : "#gg-r1a";
  const link = doc.querySelector?.(`[data-nav="${nav}"] a[href="${original}"]`);
  link?.setAttribute("href", target);
  const scope = anthropic && doc.getElementById?.("claude-account-scope");
  let label, oldName;
  if (scope) {
    oldName = scope.getAttribute("aria-label");
    label = doc.createElement("label");
    label.htmlFor = scope.id;
    label.textContent = "账本范围";
    scope.before(label);
    scope.setAttribute("aria-label", label.textContent);
  }
  return () => {
    if (link?.getAttribute("href") === target) link.setAttribute("href", original);
    if (scope) {
      label.remove();
      if (oldName == null) scope.removeAttribute("aria-label");
      else scope.setAttribute("aria-label", oldName);
    }
  };
}

function providerView(root, ctx, prefix, createCards) {
  const panels = ["r1a", "r1b", "r2a", "r2b"].map(name => root.querySelector(`#${prefix}-${name}`));
  const [hero, usage, history, stream] = panels;
  const anthropic = prefix === "an";
  const quota = chartSlot(history, ctx, renderQuotaHistoryChart);
  const flow = chartSlot(stream, ctx, renderTokenFlowChart);
  const cards = createCards(hero, usage, ctx, flow);
  history.querySelector(".plot-readout").classList.add("quota-reading-dock");
  stream.querySelector(".plot-readout").classList.add("token-reading-dock");
  let dates, unlink, midnight, ready = false, needsRender = true;

  // The first instant of the next calendar day need not be 24 hours away.
  function watchDay() {
    if (anthropic || !unlink) return;
    clearTimeout(midnight);
    let lo = Date.now(), hi = lo + 36 * 3600000;
    const today = dates.date(lo);
    while (hi - lo > 1) {
      const mid = Math.floor((lo + hi) / 2);
      if (dates.date(mid) === today) lo = mid;
      else hi = mid;
    }
    midnight = setTimeout(() => {
      cards.usage(dates.at(Date.now()));
      watchDay();
    }, hi - Date.now());
  }

  function render(reason) {
    if (!dates || dates.timeZone !== ctx.tz) {
      dates = calendar(ctx.tz);
      watchDay();
    }
    const at = dates.at(Date.now());
    const selected = cards.render(at);
    const header = anthropic ? ctx.schemeB.header : ctx.agObs.header;
    const fence = ctx.store?.fence?.() ?? header ?? ctx.panel.header;
    const who = JSON.stringify([fence?.bootId, fence?.scopeEpoch, ctx.tz,
      anthropic && ctx.schemeB.activeAccount, selected?.scopeKey]);
    if (anthropic) {
      const meta = selected?.pools?.map(p => [p.poolKey, p.scope, p.model, p.source]);
      quota.update(who, header, [selected?.history, selected?.historyTruncated, selected?.reasons, meta]);
      flow.update(who, header, [selected?.flow, selected?.reasons]);
    } else {
      const { panel, agObs } = ctx;
      const { lines, header: quotaHeader } = googleQuotaSource(ctx);
      const series = panel.flow.filter(row => row.provider === "google");
      const pools = lines.length
        ? lines.map(row => panel.googleMeta?.get(JSON.stringify([row.scopeKey, row.poolKey])))
        : agObs.pools.map(p => [p.instanceKey, p.poolKey, p.groupName, p.poolName, p.windowSeconds,
          p.reasons, p.history, p.transitions]);
      quota.update(who, quotaHeader, [lines, pools]);
      flow.update(who, series.length ? panel.header : agObs.overviewHeader ?? header, series.length ? series : agObs.flow);
    }
    if (!ready) {
      for (const panel of panels) panel.removeAttribute("aria-busy");
      root.setAttribute("data-v2-ready", "true");
      ready = true;
    }
    needsRender = false;
  }

  function deactivate() {
    clearTimeout(midnight);
    unlink?.();
    unlink = null;
    needsRender = true;
    quota.deactivate();
    flow.deactivate();
  }

  return {
    render,
    activate() {
      if (unlink) return;
      if (needsRender) render("activate");
      unlink = linkDiagnostics(root.ownerDocument, anthropic);
      watchDay();
    },
    deactivate,
    dispose() {
      deactivate();
      cards.dispose?.();
      quota.dispose();
      flow.dispose();
      root.removeAttribute("data-v2-ready");
    },
  };
}

const rank = p => p.scope === "five_hour" ? 0 : p.scope === "weekly_all" ? 1 : 2;
const bound = account => account?.scopeKey && ["ready", "partial"].includes(account.state);

function accountGap(account) {
  if (account?.state === "ambiguous" || account?.reasons?.includes("ambiguous_account")) return "账户绑定有歧义";
  if (account?.state === "missing" || account?.reasons?.includes("missing_account")) return "账户未绑定";
  return account?.reasons?.length ? reasonLabel(account.reasons[0]) : "尚未收到该账户的读数";
}

function unavailable(row, until, now, requiresReset = false) {
  if (row.withdrawalReason === "disconnected") return "断联";
  if (row.state === "conflict") return "同刻读数冲突";
  if (Date.parse(row.resetAt) <= now) return "已过重置时间";
  if (row.withdrawalReason) return reasonLabel(row.withdrawalReason);
  if (row.state === "withdrawn") return "当前余量已撤";
  if (Date.parse(until) <= now || row.state === "stale" || row.state === "expired") return "读数已过期";
  // W3 can publish a dated cache reading without a reset. W2 cannot use
  // such a reading as a live constraint on a model.
  if (requiresReset && row.state === "no_reset") return "重置时间未报告";
  if (!["active", "observed", "no_reset", "ready", "live"].includes(row.state)) return reasonLabel(row.state);
  if (requiresReset && row.state !== "active") return "额度池未生效";
  if (requiresReset && !Number.isFinite(Date.parse(row.resetAt))) return "重置时间未报告";
  return percent(row.remainingPercent) ? "" : "剩余比例未报告";
}

function nativeMeter(ctx, dates, { name, value, reason, observed, reset, withdrawn }) {
  const time = dates.stamp(observed, true);
  const label = reason ? (withdrawn ? "余量已撤" : "未取得") : value + "%";
  return ctx.cards.renderBalanceOverview({
    state: reason ? (withdrawn ? "withdrawn" : "gap") : "live", remainingPercent: reason ? null : value, label,
    meta: join(name, reason, time && (reason || !reset ? "最近读数 " : "观测 ") + time),
    resetHeading: reset ? (Date.parse(reset) <= dates.now ? "已过重置" : "下次重置") : "",
    resetsAtLabel: reset || !reason ? dates.stamp(reset) || "重置时间未报告" : "",
  });
}

function accountCards(ctx, slot, account, dates) {
  const rows = bound(account) ? account.pools.filter(p => (!p.slot || p.slot === slot)
    && (!p.scopeKey || p.scopeKey === account.scopeKey)).sort((a, b) => rank(a) - rank(b)) : [];
  const pools = new Map();
  const meters = rows.map(pool => {
    const reason = unavailable(pool, pool.validUntil ?? ctx.schemeB.header?.validUntil, dates.now, true);
    const name = poolName(pool);
    pools.set(pool.poolKey, { name, reason, reset: dates.stamp(pool.resetAt) });
    return nativeMeter(ctx, dates, {
      name, value: pool.remainingPercent, reason, reset: pool.resetAt, withdrawn: pool.withdrawalReason,
      observed: pool.observedAt ?? pool.historicalReading?.value?.observedAt,
    });
  }).join("");

  function card(model) {
    const limit = account?.bottlenecks?.find(item => item.family === model.family);
    const required = limit?.applicablePoolKeys ?? [];
    const limiting = limit?.limitingPoolKeys ?? [];
    const failed = required.map(key => pools.get(key)).find(p => p?.reason);
    const complete = required.length && limiting.length && required.every(key => pools.has(key))
      && limiting.every(key => required.includes(key));
    const valid = complete && !failed && !limit.gap && percent(limit.remainingPercent);
    const value = valid ? limit.remainingPercent : null;
    const detail = valid ? limiting.map(key => {
      const pool = pools.get(key);
      return join(pool.name, "重置 " + pool.reset);
    }).join("；") : "尚未确定";
    const why = valid ? "" : !bound(account) ? accountGap(account) : failed ? join(failed.name, failed.reason)
      : reasonLabel(limit?.gap || "pool_unavailable");
    return ctx.cards.renderHeroModelCard({
      provider: "anthropic", ...model, seriesClass: ctx.format.modelSeries(model.modelId),
      primaryLabel: "原生剩余额度", primaryValue: valid ? value + "%" : "未取得",
      secondaryLabel: "限制池", secondaryValue: detail,
      statusNote: why,
    });
  }
  return { meters, models: (slot === "school" ? [opus] : [opus, fable]).map(card).join(""),
    reasons: new Set(rows.flatMap(pool => pool.conversionReasons ?? [])) };
}

function ledger(ctx, slot, account) {
  const { escHtml } = ctx.cards;
  const available = bound(account);
  const amount = n => count(n) ? ctx.format.number(n) : "未核";
  const total = available ? account.exact48h : null;
  const notes = [];
  if (!available) notes.push(accountGap(account));
  else {
    if (account.state === "partial") notes.push("部分覆盖");
    if (account.reasons?.includes("collector_lag")) notes.push("采集未追平");
    if (!count(total)) notes.push(account.reasons?.includes("ledger_unavailable") ? "本户账本不可读" : "本户用量未核");
  }
  const rows = available ? account.models48h.map(row =>
    `<div><b>${escHtml(row.model || "未知模型")}</b><strong>${escHtml(amount(row.exact))}${count(row.exact) ? " Token" : ""}</strong>
      <small>其中子代理 ${escHtml(amount(row.subagent))}</small></div>`).join("") : "";
  return `<div class="glance-body" data-live><div class="v2-ledger">
    <div><h2 id="an-r1b-h">${escHtml(accountName(ctx, slot))} · 近 48 小时已核用量</h2>
      <strong class="v2-ledger-value">${escHtml(amount(total))}${count(total) ? " <small>Token</small>" : ""}</strong>
      ${notes.length ? `<p>${escHtml(join(...notes))}</p>` : ""}</div>
    ${rows ? `<div class="v2-model-list">${rows}</div>` : ""}</div></div>`;
}

function anthropicCards(hero, usage, ctx, flow) {
  const body = hero.querySelector(".glance-body");
  body.innerHTML = `<div class="v2-twins">${slots.map(slot => `<section class="v2-account" data-account="${slot}">
    <button type="button" data-slot-account="${slot}" aria-controls="an-r1b an-r2a an-r2b"></button>
    <div class="balance-spotlight"></div>
  </section>`).join("")}</div><p class="v2-native-note"></p>`;
  const columns = slots.map(slot => {
    const section = body.querySelector(`[data-account="${slot}"]`);
    const button = section.querySelector("button");
    function select() {
      const same = ctx.schemeB.activeAccount === slot;
      ctx.schemeB.setActiveAccount(slot);
      if (same) flow.selectAccount();
    }
    button.addEventListener("click", select);
    return { slot, section, button, select };
  });
  return {
    render(dates) {
      const { accounts, activeAccount } = ctx.schemeB;
      const reasons = new Map();
      for (const { slot, section, button } of columns) {
        const selected = slot === activeAccount;
        const account = accounts.find(a => a.slot === slot);
        const content = accountCards(ctx, slot, account, dates);
        const label = accountName(ctx, slot);
        section.dataset.active = String(selected);
        button.setAttribute("aria-pressed", String(selected));
        put(button, `<b>${ctx.cards.escHtml(label)}</b><span>${selected ? "正在查看" : "查看明细"}</span>`);
        put(section.querySelector(".balance-spotlight"), content.models);
        let grid = section.querySelector(".v2-native-pools");
        if (content.meters) {
          if (!grid) {
            grid = section.ownerDocument.createElement("div");
            grid.className = "v2-native-pools";
            section.append(grid);
          }
          put(grid, content.meters);
        } else grid?.remove();
        for (const code of content.reasons) {
          if (!reasons.has(code)) reasons.set(code, []);
          reasons.get(code).push(label);
        }
        if (selected) put(usage, ledger(ctx, slot, account));
      }
      const notes = [...reasons].map(([code, labels]) =>
        (labels.length === 1 ? labels[0] + "：" : "") + reasonLabel(code));
      const note = body.querySelector(".v2-native-note");
      const text = join("原生比例 · 未换算 Token", notes.join("；"));
      if (note.textContent !== text) note.textContent = text;
      return accounts.find(a => a.slot === activeAccount);
    },
    dispose() {
      for (const { button, select } of columns) button.removeEventListener("click", select);
    },
  };
}

function modelCard(ctx, dates, poolCount) {
  const { panel, agObs } = ctx;
  const matches = panel.balances.filter(b => b.provider === "google" && b.model === neon.modelId
    && b.basis === "native" && b.scopeKey && b.poolKey
    && !b.reasons?.some(code => code === "mapping_unavailable" || code === "no_proven_binding"));
  const compatible = !panel.header || !agObs.header || (panel.header.bootId === agObs.header.bootId
    && panel.header.scopeEpoch === agObs.header.scopeEpoch);
  const row = compatible && matches.length === 1 ? matches[0] : null;
  const meta = row && panel.googleMeta?.get(JSON.stringify([row.scopeKey, row.poolKey]));
  const reason = row && (unavailable(row, row.validUntil, dates.now)
    || (!dates.stamp(row.validUntil) ? "未报告有效期" : ""));
  const value = row && !reason ? row.remainingPercent : null;
  const card = ctx.cards.renderHeroModelCard({
    ...neon, provider: "google", seriesClass: ctx.format.modelSeries(neon.modelId),
    primaryLabel: "原生剩余额度", primaryValue: !row ? "映射未证" : reason ? "未取得" : value + "%",
    ringPercent: value, ringState: "live",
    secondaryLabel: row ? "额度池" : "", secondaryValue: row ? meta?.groupName ?? meta?.poolName ?? "池名未对齐" : "",
    statusNote: row ? reason || join(dates.stamp(row.observedAt, true),
      row.resetAt ? "重置 " + dates.stamp(row.resetAt) : "重置时间未报告")
      : poolCount ? "查看下方 Antigravity 原生池" : "本机尚无 Antigravity 读数",
  });
  return row ? card : `<div class="v2-unmapped">${card}</div>`;
}

function instancePools(ctx, dates, instance) {
  return instance.pools.map(pool => {
    const point = pool.current;
    const name = join(pool.groupName ?? pool.poolName, ctx.format.windowLabel(pool.windowSeconds));
    const problem = pool.reasons?.find(code => ["stale", "expired", "conflict", "unavailable"].includes(code));
    const reason = pool.withdrawalReason ? reasonLabel(pool.withdrawalReason)
      : problem ? reasonLabel(problem) : instance.state === "unavailable" ? "实例不可用"
      : !point ? "未取得当前读数" : unavailable(point, ctx.agObs.header?.validUntil, dates.now);
    const last = point?.checkedAt ?? pool.historicalReading?.value?.current?.checkedAt
      ?? pool.history?.at(-1)?.checkedAt ?? pool.historicalReading?.asOf;
    return nativeMeter(ctx, dates, {
      name, value: point?.remainingPercent, reason, observed: last, reset: reason ? null : point.resetAt,
      withdrawn: pool.withdrawalReason || point?.state === "withdrawn",
    });
  }).join("");
}

function currentPeriod(rows, key, dates) {
  return rows.filter(row => {
    if (row.period !== key) return false;
    if (key === "today") return dates.beginsToday(Date.parse(row.from));
    if (key === "yesterday") return dates.beginsToday(Date.parse(row.to));
    return true;
  }).sort((a, b) => Date.parse(b.to) - Date.parse(a.to))[0];
}

function googleCards(hero, usage, ctx) {
  const band = hero.querySelector(".glance-body");
  const strip = usage.querySelector(".glance-body");
  usage.querySelector("h2").textContent = "Google · Token 用量总览";
  function renderUsage(dates) {
    const cards = [...periods].map(([key, label]) => {
      const single = currentPeriod(ctx.agObs.usage, key, dates);
      const combined = currentPeriod(ctx.panel.usage, key, dates);
      const sameWindow = !single || (combined?.from === single.from && combined?.to === single.to);
      const part = sameWindow && combined?.parts?.find(item => item.provider === "google");
      const entry = count(single?.exact) ? single : part || single;
      const known = count(entry?.exact);
      return ctx.cards.renderUsagePeriodCard({
        periodKey: key, label, rows: [], interactive: false,
        primaryValue: known ? ctx.format.formatTokens(entry.exact) : "未核",
        exactDetail: known ? ctx.format.number(entry.exact) : "",
        deltaNote: !known ? (entry?.coverage === "unavailable" ? "来源不可用" : "未取得本期用量")
          : entry.coverage === "partial" ? "部分覆盖" : "",
      });
    }).join("");
    put(strip, `<div class="usage-summary-periods ts-usage-grid">${cards}</div>`);
  }
  return {
    usage: renderUsage,
    render(dates) {
      const instances = ctx.agObs.instances.filter(instance => instance.pools.length);
      const poolCount = instances.reduce((n, instance) => n + instance.pools.length, 0);
      const groups = instances.map((instance, index) => {
        const suffix = instances.length > 1 ? ` · 实例 ${index + 1}` : "";
        return `<h3>Antigravity 原生池${suffix}</h3><div class="v2-native-pools">${instancePools(ctx, dates, instance)}</div>`;
      }).join("");
      put(band, `<div class="v2-google-band" data-pool-count="${poolCount}">${modelCard(ctx, dates, poolCount)}
        <section>${groups || '<h3>Antigravity 原生池</h3><p class="v2-empty">本机尚无 Antigravity 读数</p>'}</section></div>`);
      renderUsage(dates);
    },
  };
}

export function createAnthropicVariantView(rootEl, ctx) {
  return providerView(rootEl, ctx, "an", anthropicCards);
}

export function createGoogleVariantView(rootEl, ctx) {
  return providerView(rootEl, ctx, "gg", googleCards);
}
