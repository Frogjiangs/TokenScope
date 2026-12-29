// Accounts are selected by the native ledger. A capacity response contains
// only verified short handles, never a name-based or prefix-based fallback.
import { idleClaudeSnapshot, known, number, createSupplierPlot, glanceAmount, glanceEntries, glancePercent,
  glanceReason, glanceRouteGap, supplierFlow, writeGlanceSlot, waitSteps, waitNote, firstNote, failNote,
  figureReset, figureSeen, claudeAccountName } from "./t3-dashboard.js";
import { claudeFigureId, clockTolerance, figureFor, leftText, listedClaudeScope, quotaWords } from "./quota-figures.js";

const method = "claude.capacity.v1";
const ttl = 60000;
const freshFor = 15 * 60000;
const stamp = value => typeof value === "string" ? Date.parse(value) : NaN;
const fraction = value => (value.match(/\.(\d+)(?:Z|[+-]\d\d:\d\d)$/i)?.[1] || "").padEnd(7,"0").slice(3);
const sameTime = (a,b) => known(stamp(a)) && stamp(a) === stamp(b) && fraction(a) === fraction(b);
const text = v => String(v ?? "").replaceAll("&","&amp;").replaceAll("<","&lt;").replaceAll(">","&gt;")
  .replaceAll('"',"&quot;").replaceAll("'","&#39;");
const dateFormat = new Intl.DateTimeFormat("zh-CN", { month:"2-digit", day:"2-digit", hour:"2-digit", minute:"2-digit", second:"2-digit", hourCycle:"h23" });
const time = value => known(stamp(value)) ? dateFormat.format(stamp(value)) : "未报告时刻";
const percent = value => {
  if (!known(value)) return "未报告";
  return leftText(value) ?? Math.round(value * 10) / 10 + "%";
};
const formatQuotaPair = (left, { exact = false } = {}) => {
  if (!known(left) || left < 0 || left > 100) return { left: null, used: null };
  const n = exact ? left : Math.round(left * 1e9) / 1e9;
  if (left > 0 && n < 0.1) return { left: "<0.1%", used: ">99.9%" };
  if (left < 100 && n > 99.9) return { left: ">99.9%", used: "<0.1%" };
  const leftTenths = Math.round(n * 10);
  return { left: leftTenths / 10 + "%", used: (1000 - leftTenths) / 10 + "%" };
};
const validPercent = value => known(value) && value >= 0 && value <= 100;
const poolUsage = p => p.percent ?? p.usedPercent;
const poolHasUsage = p => {
  const used = poolUsage(p);
  return validPercent(used) && used > 0;
};
const sources = { t3_provider_log:"T3 事件", t3_seed_csv:"T3 存档", claude_config_cache:"Claude 快照",
  desktop_plan_history:"Desktop", transcript_limit_event:"触顶记录" };
const names = { five_hour:"5 小时额度", weekly_all:"7 天额度", weekly_opus:"Opus 7 天额度",
  weekly_sonnet:"Sonnet 7 天额度", weekly_oauth_apps:"应用 7 天额度", weekly_cowork:"Cowork 7 天额度" };

function accountsFor(overview) {
  if (["unavailable","unassigned"].includes(overview.accountScope)) return [];
  return (overview.accountModels || []).filter(row => row.accountKey && row.accountKey !== "unassigned"
    && (overview.accountScope === "all" || row.accountKey === overview.accountScope));
}

function linked(row, overview) {
  const id = row.identityMap;
  return /^[a-f\d]{64}$/i.test(row.accountKey) && id?.status === "verified" && id.accountKey && id.orgKey
    && !overview.accountModels.some(other => other !== row && other.identityMap?.status === "verified"
      && other.identityMap.accountKey === id.accountKey);
}

const fields = ["windowKey","limitScope","state","scopeModel","observedAt","resetsAt","source","isActive",
  "windowStatus","percent","usedPercent","fullPercent","remainingPercent","lastObservedRemainingPercent","capacityState"];
export function forecastKey(overview) {
  const rows = accountsFor(overview).map(row => [row.accountKey, row.identityMap, row.quota?.status,
    (row.quota?.pools || []).map(p => fields.map(k => p[k]))]);
  const keys = (overview.accountModels || []).map(a => [a.accountKey,a.identityMap]);
  return JSON.stringify([overview.capacityMethod, overview.accountScope, overview.quotaSummary?.collectorState,
    overview.quotaSummary?.replayPending, keys, rows]);
}

function validVersion(doc,now) {
  const t = stamp(doc?.generatedAt);
  return doc?.provider === "claude" && doc.schemaVersion === 3 && doc.methodVersion === method
    && doc.mode === "as_of" && sameTime(doc.generatedAt, doc.recordedThrough) && t <= now && now - t < ttl;
}

function checkAccount(doc,row,envelope,now) {
  if (!validVersion(doc,now) || !sameTime(doc.generatedAt,envelope.generatedAt)) return "额度版本或读取时刻已变化";
  if (doc.account?.status !== "verified" ||
      ["accountKey","orgKey","plan","tier"].some(k => doc.account[k] !== row.identityMap[k]))
    return "账户、组织或套餐已变化";
  const native = row.quota?.pools || [];
  if (!Array.isArray(doc.pools) || native.length !== doc.pools.length) return "额度池已变化，请刷新";
  const keys = new Set();
  for (const p of doc.pools) {
    if (!p?.windowKey || keys.has(p.windowKey)) return "额度池标识重复或缺失";
    keys.add(p.windowKey);
    const original = native.find(n => n.windowKey === p.windowKey);
    if (!original || !fields.every(k => original[k] === p[k])) return "本轮读数已变化，请刷新";
    if (p.capacityState !== "active") {
      if (p.remainingPercent != null) return "非当前读数带有余量";
      continue;
    }
    const at = stamp(p.observedAt), reset = stamp(p.resetsAt);
    if (!doc.account.plan || !doc.account.tier || (p.isActive === false && !poolHasUsage(p)) || p.fullPercent !== 100 ||
        !known(p.usedPercent) || p.percent !== p.usedPercent || p.usedPercent < 0 || p.usedPercent > 100 ||
        !known(p.remainingPercent) || Math.abs(100 - p.usedPercent - p.remainingPercent) > 1e-9 ||
        !known(at) || at > stamp(doc.generatedAt) + clockTolerance ||
        (!idleClaudeSnapshot(p) && (!known(reset) || reset <= at || reset <= stamp(doc.generatedAt))))
      return "未核实本轮额度读数";
  }
  return "";
}

const clockFormat = new Intl.DateTimeFormat("zh-CN", { hour:"2-digit", minute:"2-digit", hourCycle:"h23" });
const minute = value => known(stamp(value)) ? clockFormat.format(stamp(value)) : "未报告时刻";
const agedNotes = { disconnected:"连接中断", conflict:"来源不一致", unverified:"待核对" };
// A reading that is still to be matched with the login belongs to its account all the same.
function leftOf(p) {
  if (validPercent(p?.remainingPercent)) return p.remainingPercent;
  if (validPercent(p?.lastObservedRemainingPercent)) return p.lastObservedRemainingPercent;
  if (p?.capacityState !== "unverified" && !(p?.capacityState === "inactive" && poolHasUsage(p))) return null;
  const used = poolUsage(p);
  return validPercent(used) ? 100 - used : null;
}

// A percentage stays on its card until a newer one takes its place. What has changed is said beside it: the
// reading is the last one ("aged"), or its period has ended and it is only what was left before ("over").
function currentPool(p,now,lost="") {
  const left = leftOf(p);
  if (p.capacityState !== "active" && !(p.capacityState === "stale" && left !== null))
    return p.fullPercent != null && stamp(p.resetsAt) <= now
      ? {...p,fullPercent:null,remainingPercent:null,capacityState:"reset_pending"} : p;
  if (stamp(p.resetsAt) <= now) return {...p,fullPercent:null,remainingPercent:null,lastObservedRemainingPercent:null,
    capacityState:"reset_pending",over:{remainingPercent:left,observedAt:p.observedAt}};
  const cause = lost || (p.capacityState === "stale" || now - stamp(p.observedAt) >= freshFor ? "expired" : "");
  return cause ? {...p,remainingPercent:null,lastObservedRemainingPercent:left,capacityState:"stale",aged:cause} : p;
}

// What an account has shown. A later answer without a percentage for one of its pools is no reason to forget it.
const samePeriod = (a,b) => a == null && b == null || Math.abs(stamp(a) - stamp(b)) <= 120000;
function settlePools(memory,pools,answeredAt,now,lost="") {
  const listed = new Set();
  const current = pools.map(p => {
    listed.add(p.windowKey);
    const before = memory.get(p.windowKey);
    if (leftOf(p) !== null) {
      memory.set(p.windowKey,p);
      return p.capacityState === "unverified" || (p.capacityState === "inactive" && poolHasUsage(p))
        ? {...p,lastObservedRemainingPercent:leftOf(p),capacityState:"stale",aged:"unverified"} : p;
    }
    if ((p.capacityState === "inactive" && !poolHasUsage(p)) || !before) return p;
    if (p.capacityState !== "reset_pending" && samePeriod(p.resetsAt ?? before.resetsAt,before.resetsAt))
      return {...before,remainingPercent:null,lastObservedRemainingPercent:leftOf(before),capacityState:"stale",
        aged:p.capacityState === "conflict" ? "conflict" : "expired"};
    return {...p,capacityState:"reset_pending",over:{remainingPercent:leftOf(before),observedAt:before.observedAt}};
  });
  for (const [key,before] of memory) {
    if (listed.has(key)) continue;
    // The pool of one model that is no longer listed after its reset has been given up. The two shared ones go on:
    // an account that has not been used since the reset only has no reading of them yet.
    if (stamp(before.resetsAt) <= answeredAt && !["five_hour","weekly_all"].includes(before.limitScope)) memory.delete(key);
    else current.push({...before,remainingPercent:null,lastObservedRemainingPercent:leftOf(before),capacityState:"stale",aged:"expired"});
  }
  return current.map(p => p.over ? p : {...currentPool(p,now,lost),...(p.aged && !lost ? {aged:p.aged} : {})});
}

export function resolveForecast(overview,response,now=Date.now()) {
  const all = overview.accountScope === "all";
  const docs = all ? response?.accounts : [response];
  return accountsFor(overview).map(row => {
    if (!linked(row,overview)) return {row,error:"账户与组织尚未唯一关联"};
    if (response?.unavailable === true) return {row,error:response.detail || "额度来源未就绪"};
    if (overview.capacityMethod !== method || !validVersion(response,now) || !Array.isArray(docs))
      return {row,error:"额度版本不符或快照已过期，请刷新"};
    const matches = docs.filter(d => d?.account?.accountKey === row.identityMap.accountKey);
    if (matches.length !== 1) return {row,error:"未返回本账户的唯一额度记录"};
    const doc = matches[0];
    const error = checkAccount(doc,row,response,now);
    return error ? {row,error} : {row,doc:{...doc,pools:doc.pools.map(p => currentPool(p,now))}};
  });
}

// The pools of an account as the cards above have them (quota-figures.js). The answer adds only where each was read. A
// pool that has no figure, or shares its name with another one, stays as it was answered.
function withFigures(row,pools) {
  const id = p => row.slot ? claudeFigureId(row.slot,p.limitScope,p.scopeModel) : null;
  return pools.map(p => {
    const figure = id(p) && pools.filter(other => id(other)===id(p)).length===1 && figureFor(row,id(p));
    return figure ? {...p,figure} : p;
  });
}

function figureCard(p,name) {
  const raw = p.figure;
  const figure = raw.state === "off" && known(raw.left) && raw.left >= 0 && raw.left < 100
    ? { ...raw, state: "last", hold: "unconfirmed" } : raw;
  const {shown: rawShown, ring: rawRing, text: words, note} = quotaWords(figure,figureSeen);
  const pair = formatQuotaPair(figure.left, { exact: true });
  const shown = rawShown && pair.left !== null && pair.used !== null && Boolean(words);
  const live = shown && rawRing === "live";
  const phase = live ? "active" : shown && rawRing === "aged" ? "stale"
    : figure.state === "reset" ? "reset_pending" : rawShown ? "none" : (figure.state || "none");
  const headline = shown ? (live ? "剩余 " : "") + words : (!rawShown && words) || "暂无读数";
  const subline = shown ? "整轮 100% · 已用 " + pair.used : rawShown ? "已用未报告" : (note || "");
  const reset = shown && note ? note : figure.resetsAt ? (figure.state==="reset" ? "原定重置 " : "重置 ")+figureReset(figure.resetsAt) : "重置未报告";
  return `<section class="cf-pool" data-phase="${text(phase)}">
    <h4>${text(name)}</h4>
    <b>${text(headline)}</b>
    <span>${text(subline)}</span>
    <small>${text((sources[p.source] || "原生读数")+(live ? " · "+figureSeen(figure.readAt) : ""))}</small><small>${text(reset)}</small>
  </section>`;
}

function poolCard(p) {
  const suffix = p.windowKey.match(/#\d+$/)?.[0];
  const name = (names[p.limitScope] || (p.scopeModel || "专属") + " 7 天额度") + (suffix ? " " + suffix : "");
  if (p.figure) return figureCard(p,name);
  const hasUsage = poolHasUsage(p);
  const rawLive = p.capacityState === "active", reset = p.capacityState === "reset_pending", over = p.over;
  const rawLast = p.capacityState === "stale" || (p.capacityState === "inactive" && hasUsage) ? leftOf(p) : null;
  const livePair = rawLive ? formatQuotaPair(p.remainingPercent) : null;
  const lastPair = !rawLive && rawLast !== null ? formatQuotaPair(rawLast) : null;
  const live = Boolean(livePair?.left && livePair?.used);
  const last = lastPair?.left && lastPair?.used ? rawLast : null;
  const pair = live ? livePair : last !== null ? lastPair : null;
  const reported = poolUsage(p);
  const usedValue = pair && (!known(reported) || Math.abs(100 - (live ? p.remainingPercent : last) - reported) <= 1e-6)
    ? pair.used : validPercent(reported) ? percent(reported) : null;
  const overLeft = over && validPercent(over.remainingPercent) ? percent(over.remainingPercent) : null;
  const used = over ? (overLeft !== null ? "重置前余 " + overLeft : "重置前余量未报告")
    : usedValue !== null ? (live || last !== null ? "已用 " : "原报已用 ") + usedValue : "已用未报告";
  const seen = over ? over.observedAt : p.observedAt;
  const source = (sources[p.source] || "原生读数") + " · " + time(seen)
    + (last !== null ? " 读数 · " + (agedNotes[p.aged] || "等新读数") : "");
  const resets = p.resetsAt ? (reset && stamp(p.resetsAt) <= Date.now() ? "原定重置 " : "重置 ") + time(p.resetsAt) : "重置未报告";
  const full = known(p.fullPercent) ? "整轮 " + percent(p.fullPercent) : "";
  const fallbackDetail = rawLive || p.capacityState === "stale" ? "未报告" : "额度待核对";
  const detail = hasUsage && /未生效/.test(p.capacityDetail || "") ? fallbackDetail : (p.capacityDetail || fallbackDetail);
  const headline = live ? "剩余 " + pair.left : last !== null ? "上次剩余 " + pair.left
    : reset ? "已重置，等新读数" : detail;
  const phase = live ? "active" : last !== null ? "stale" : reset ? "reset_pending"
    : rawLive || p.capacityState === "stale" ? "unavailable" : (p.capacityState || "unavailable");
  return `<section class="cf-pool" data-phase="${text(phase)}">
    <h4>${text(name)}</h4>
    <b>${text(headline)}</b>
    <span>${text([full,used].filter(Boolean).join(" · "))}</span>
    <small>${source}</small><small>${resets}</small>
  </section>`;
}

const provenUsage = (row,overview) => row.recorded24h && sameTime(row.recorded24h.to,overview.generatedAt)
  && stamp(row.recorded24h.to)-stamp(row.recorded24h.from)===86400000 ? row.recorded24h : null;

// The facts of the last complete day stay, with the end of that day, when an answer comes without them.
function recordedUsage(row,overview,earlier) {
  const now = linked(row,overview) ? provenUsage(row,overview) : null;
  const facts = now || earlier;
  if (!facts)
    return '<p class="cf-note">近 24 小时保活、Credits 和分模型计价：缺少同账户与组织的完整计量证据。</p>';
  const usd = value => {
    if (!known(value)) return "缺少同会话用量或费率";
    const exact = "$" + value.toLocaleString("en-US",{maximumFractionDigits:8});
    const shown = "$" + value.toLocaleString("en-US",Math.abs(value) >= 1 ? {minimumFractionDigits:2,maximumFractionDigits:2} : {maximumSignificantDigits:2});
    return shown === exact ? exact : `<span title="${exact}">${shown}</span>`;
  };
  const paid = known(facts.verifiedCreditsTokens) ? number(facts.verifiedCreditsTokens)+" Token" : "缺少逐笔付费去向";
  const models = (facts.models || []).map(m => text(m.model)+" · "+number(m.tokens)+" Token · "+
    (known(m.equivalentUsd) ? usd(m.equivalentUsd) : number(m.unpricedTokens)+" Token 缺少适用费率")).join("；");
  const shares = (facts.weeklyScopedShares || []).map(s => text(s.scope.replace(/^model:/,""))+" #"+number(s.limitIndex)+
    " · 占 7 天额度 "+text(percent(s.allowancePercentOfWeekly))+" · 已用掉 7 天额度的 "+text(percent(s.usedPercentOfWeekly))+
    " · 观测 "+time(s.observedAt)).join("；");
  const deltas = (facts.poolDeltas || []).map(d => (names[d.limitScope] || text(d.limitScope))+" · "+
    text(d.source)+" · "+time(d.from)+" 至 "+time(d.to)+" · 官方变化 "+number(d.points)+" 个百分点 · "+
    (known(d.confirmedPlanTokens) ? "已核同池 "+number(d.confirmedPlanTokens)+" Token" : "缺逐笔归池和结算时刻")).join("<br>");
  return `<div class="cf-note"><b>近 24 小时 · 已核记录${now ? "" : " · 截至 " + minute(facts.to)}</b>　保活 ${number(facts.keepWarmCalls)} 次 · API 等价估算 ${usd(facts.keepWarmEstimatedUsd)}
    <br>Credits 已核用量：${paid}${facts.unverifiedRouteTokens ? " · 另有 "+number(facts.unverifiedRouteTokens)+" Token 计费去向待核" : ""}
    <br>分模型 API 等价费（不含后台调用）：${models || "未取得同账户与组织的响应"}
    <br>单个模型的额度占 7 天额度：${shares || "未取得带原生索引的份额"}
    <br>同池读数：${deltas || "缺同来源、同一轮的两次有效读数"}</div>`;
}

export function renderForecastAccounts(overview,results) {
  const links = results.length > 1 ? `<div class="cf-targets">分账户查看：${results.map(({row},i) =>
    `<a href="#cf-account-${i}">${text(claudeAccountName(row))}</a>`).join("")}</div>` : "";
  const basis = results.find(item => item.doc)?.doc.basisText;
  return links + (basis ? `<p class="cf-note">${text(basis)} 各池分开生效，百分比不可相加。</p>` : "")
    + results.map(({row,doc,error,facts},i) => {
      const detail = error || doc?.detail;
      const plan = [doc?.account.plan,doc?.account.tier].filter(Boolean).join(" · ");
      const pools = (doc?.pools ?? []).filter(p => listedClaudeScope(row.slot,p.limitScope));
      return `<article class="cf-account">
        <header class="cf-heading"><h3 id="cf-account-${i}" tabindex="-1">${text(claudeAccountName(row) || "本机账户")}</h3>
          <span>${text(plan)}</span></header>
        ${detail ? `<p class="cf-note">${text(detail)}</p>` : ""}
        ${pools.length ? `<div class="cf-pools">${pools.map(poolCard).join("")}</div>` : ""}
        <details class="cf-note" data-cf-trace="${i}"><summary>排查用</summary>${recordedUsage(row,overview,facts)}</details>
      </article>`;
    }).join("");
}

export function createClaudeForecast(root,request,active,lastReplies=null) {
  const get = id => root.querySelector("#claude-forecast-" + id);
  const status = get("status"), body = get("body"), refresh = get("refresh");

  // What each account has shown, for as long as the page is open, and what it showed at the last look before:
  // { identity, doc, pools, facts }.
  const memory = new Map((lastReplies?.last("claude-forecast")?.data ?? []).map(([key,entry]) => [key,{...entry,pools:new Map()}]));
  let generation=0, last=null, pending=null, answered=null, expires=0, timer;
  let errors=new Map(), failures=0, failure="", lost="", waiting="等待已核账户额度", manual=false, painted=null, ledgerFailed=false;

  function state(code,message) {
    root.dataset.state=code;
    if (status.textContent !== message) status.textContent=message;
    const reading = pending && (manual || code==="loading");
    const label = reading ? "正在读取" : code==="error" ? "重试额度" : "刷新额度";
    if (refresh.textContent !== label) refresh.textContent=label;
    refresh.setAttribute("aria-disabled",String(Boolean(reading)));
    body.setAttribute("aria-busy",String(Boolean(pending)));
  }
  function write(html) {
    if (painted===html) return;
    painted=html;
    const focused = body.ownerDocument?.activeElement;
    const jump = focused && body.contains(focused) ? focused.getAttribute("href") : null;
    const traces = () => [...body.querySelectorAll?.("[data-cf-trace]") ?? []];
    const open = traces().filter(row => row.open).map(row => row.dataset.cfTrace);
    body.innerHTML=html;
    for (const row of traces()) if (open.includes(row.dataset.cfTrace)) row.open=true;
    if (jump) body.querySelector(`a[href="${jump}"]`)?.focus({preventScroll:true});
  }
  const skeleton = message => write(`<p class="cf-note cf-skeleton">${text(message || "等待已核账户额度")}</p>`);

  const identityOf = row => ["accountKey","orgKey","plan","tier"].map(k => row.identityMap?.[k]);
  // Whose numbers may be shown: a verified link to another organization, account or plan ends the old ones.
  // A link that is missing for the moment does not say so; the numbers stay as the last ones of this account.
  function recall(row,overview) {
    let kept = memory.get(row.accountKey);
    if (!linked(row,overview)) return kept ?? null;
    if (!kept || identityOf(row).some((v,i) => v !== kept.identity[i]))
      memory.set(row.accountKey,kept={identity:identityOf(row),doc:null,pools:new Map(),facts:null});
    return kept;
  }
  function results(now) {
    return accountsFor(last).map(row => {
      const kept = recall(row,last), usage = linked(row,last) && provenUsage(row,last);
      if (usage) kept.facts=usage;
      if (!kept?.doc) return {row,facts:kept?.facts,error:errors.get(row.accountKey)
        || (pending ? firstNote(now-pending.since,"本账户额度") : failure || "本次未取得额度读数")};
      const cause = lost || (linked(row,last) ? "" : "unverified");
      return {row,facts:kept.facts,doc:{...kept.doc,pools:withFigures(row,settlePools(kept.pools,kept.doc.pools,stamp(kept.doc.generatedAt),now,cause))}};
    });
  }
  // Draws what is known right now and says how the next answer is coming along.
  function paint() {
    clearTimeout(timer);
    if (!last) return;
    const now = Date.now(), waited = pending ? now-pending.since : 0;
    const rows = accountsFor(last), list = results(now), shown = list.filter(item => item.doc);
    if (!rows.some(row => linked(row,last)) && !shown.length) {
      const choose = rows.length ? "缺少唯一的账户与组织关联，原生用量见上方。" : "请选择已确认的账户查看额度。";
      if (rows.some(row => row.recorded24h)) write(renderForecastAccounts(last,list)); else skeleton(rows.length ? waiting : choose);
      state("identity",choose);
      return;
    }
    if (shown.length || errors.size || list.some(item => item.facts || item.row.recorded24h)) write(renderForecastAccounts(last,list));
    else skeleton(failure || firstNote(waited,"本账户额度"));
    const checked = shown.length ? time(new Date(Math.max(...shown.map(item => stamp(item.doc.generatedAt)))).toISOString()) : "";
    const pools = shown.flatMap(item => item.doc.pools);
    if (failure || pools.some(p => p.figure ? p.figure.state==="last" : p.capacityState==="stale")) root.dataset.stale="true";
    else delete root.dataset.stale;
    const partial = shown.length && shown.length < list.length && !pending;
    if (failure) state("error",[shown.length ? lost==="disconnected" ? "连接中断" : failNote(failures) : "",failure,
      checked && "上次核实于 "+checked].filter(Boolean).join(" · "));
    else if (!rows.some(row => linked(row,last))) state("identity","账户与组织的关联待核对 · 上次核实于 "+checked);
    else if (!shown.length) state(pending ? "loading" : "error",pending ? firstNote(waited,"各池额度") : "本次未取得匹配的额度读数");
    else if (partial) state("error","部分账户尚未匹配，已分开列出。");
    else if (errors.size && !pending) state("error",[...errors.values()][0]+" · 上次核实于 "+checked);
    else state("ready",waited >= waitSteps[1] ? waitNote(waited,checked)
      : ["已核对账户与额度池 · "+checked,waitNote(waited,checked)].filter(Boolean).join(" · "));
    const next = Math.min(...[...(pending ? waitSteps.map(step => step-waited) : []),
      ...pools.flatMap(p => [stamp(p.resetsAt)-now,stamp(p.observedAt)+freshFor-now])].filter(ms => ms > 0));
    if (next < 2147483647) timer=setTimeout(() => { if (active()) paint(); },next);
  }
  // Another selection. Its own numbers are drawn from memory as soon as it is known; nothing of the old one stays.
  function clear(message) {
    ++generation;
    clearTimeout(timer);
    pending=null; answered=null; last=null; expires=0; manual=false;
    errors=new Map(); failure=""; failures=0; lost=""; ledgerFailed=false;
    waiting=message;
    delete root.dataset.stale;
    skeleton(message);
    get("calibrate").textContent="选择账户录入读数";
    state("waiting",message);
  }
  // An account that was chosen again: its last numbers are there before the ledger has answered.
  function show(overview) {
    if (!accountsFor(overview).some(row => memory.get(row.accountKey)?.doc)) return;
    last=overview;
    paint();
  }
  // The ledger could not be read. It names the accounts, so nothing is asked for them either. This is over with its
  // next answer, and is not counted together with the failures of the card's own requests.
  function fail(message,gone=false) {
    failures=ledgerFailed ? failures+1 : 1;
    ledgerFailed=true;
    failure=message;
    lost=gone ? "disconnected" : "";
    if (last) paint();
    else { skeleton(message); state("error",message); }
  }
  // Takes over the accounts that an answer fits. Its readings may have moved on while it was under way; it then
  // still fits the overview it was asked for, and says something about readings that are only a moment old.
  function accept(payload,asked) {
    const pick = overview => new Map(resolveForecast(overview,payload).map(item => [item.row.accountKey,item]));
    const now = pick(last), before = asked===last ? now : pick(asked);
    let any=false, all=true;
    errors=new Map();
    for (const row of accountsFor(last)) {
      const {accountKey} = row, current = now.get(accountKey);
      const item = current?.doc ? current : before.get(accountKey);
      if (!current?.doc) all=false;
      if (!item?.doc) { errors.set(accountKey,(current || item).error); continue; }
      const kept = recall(row,last), identity = identityOf(item.row);
      // The account was linked to another organization or plan in the meantime.
      if (kept && identity.some((v,i) => v!==kept.identity[i])) { errors.set(accountKey,"账户、组织或套餐已变化"); continue; }
      // Its pools as they were reported. Every drawing ages them again from there.
      const doc = (payload.accounts || [payload]).find(d => d?.account?.accountKey===item.row.identityMap.accountKey);
      const entry = kept ?? {identity,pools:new Map(),facts:null};
      if (!(stamp(doc.generatedAt) < stamp(entry.doc?.generatedAt))) entry.doc=doc;
      memory.set(accountKey,entry);
      any=true;
    }
    if (any) lastReplies?.put("claude-forecast",[...memory].map(([key,{identity,doc,facts}]) => [key,{identity,doc,facts}]));
    return {any,all};
  }
  const endOf = doc => Math.min(stamp(doc.generatedAt)+ttl,...(doc.pools || []).filter(p => p.capacityState==="active")
    .flatMap(p => [stamp(p.resetsAt),stamp(p.observedAt)+freshFor]).filter(at => at > Date.now()));
  async function update(overview,force=false) {
    const scope = overview.accountScope;
    if (ledgerFailed) { ledgerFailed=false; failure=""; lost=""; failures=0; }
    if (last && last.accountScope!==scope) { ++generation; pending=null; answered=null; errors=new Map(); }
    last=overview;
    get("calibrate").textContent=overview.canCalibrateAccount ? "录入 5 小时读数" : "选择账户录入读数";
    const key = forecastKey(overview);
    if (!accountsFor(overview).some(row => linked(row,overview))
      || (!force && (pending || (answered===key && Date.now()+10000<expires)))) {
      paint();
      return;
    }
    const epoch=++generation;
    const current = () => epoch===generation && active();
    pending={since:pending?.since ?? Date.now()};
    manual=force;
    paint();
    try {
      const payload=await request("/api/v1/analytics/quota-forecast?provider=claude&account="+encodeURIComponent(scope));
      if (!current()) return;
      const {any,all} = accept(payload,overview);
      failure=""; lost=""; failures=0;
      answered=any ? all ? forecastKey(last) : key : null;
      expires=any ? Math.min(...(payload.accounts || [payload]).map(endOf)) : 0;
    } catch(error) {
      if (!current()) return;
      failures++;
      lost=error?.status===401 ? "disconnected" : "";
      failure=error?.status===401 ? "请从系统托盘重新打开仪表盘。" :
        error?.name==="AbortError" ? "额度读取超时，请重试。" : "额度读取失败，请重试。";
      answered=null;
    } finally {
      if (epoch===generation) { pending=null; manual=false; }
    }
    if (epoch!==generation) return;
    paint();
    // The readings changed while the answer was under way: ask for theirs at once.
    if (answered && answered!==forecastKey(last) && active()) void update(last);
  }

  return {clear,show,update,fail,paint,get needsIdentity(){return ["identity","error"].includes(root.dataset.state);}};
}

const schemePath = "/api/v1/claude/scheme-b";
const slotPreference = "tokenscope-anthropic-slot-v1";
const accountSlots = ["school", "personal"];
const accountLabels = Object.freeze({school:"机构",personal:"个人"});
const accountFamilies = {school:[["opus","Opus 5.6"]],personal:[["opus","Opus 5.6"],["fable","Fable 5.2"]]};
const scopeLabels = new Map([
  ["five_hour","5 小时额度"], ["weekly_all","7 天额度"], ["weekly_opus","Opus 7 天额度"], ["weekly_sonnet","Sonnet 7 天额度"],
  ["weekly_scoped","专属 7 天额度"], ["weekly_oauth_apps","应用 7 天额度"], ["weekly_cowork","Cowork 7 天额度"],
]);
const scopeOrder = [...scopeLabels.keys()];
const poolTitle = pool => scopeLabels.get(pool.scope) || "未识别池";
const compactPercent = value => Number.isInteger(value) ? number(value) + "%" : glancePercent(value);
const accountReady = account => account?.scopeKey && ["ready","partial"].includes(account.state);
const poolReasons = reasons => [...new Set(reasons)].sort().map(glanceReason).join("；");

function sameAccountPacket(usage, candidate, slot) {
  return candidate.key.accountKey === slot && candidate.fence?.bootId === usage.fence?.bootId &&
    candidate.fence?.scopeEpoch === usage.fence?.scopeEpoch && candidate.fence?.snapshotSeq === usage.fence?.snapshotSeq &&
    (!("scopeKey" in candidate.value) || candidate.value.scopeKey === usage.value.scopeKey);
}


const minuteClock = new Intl.DateTimeFormat("zh-CN",{hour:"2-digit",minute:"2-digit",hourCycle:"h23"});
const resetClock = new Intl.DateTimeFormat("zh-CN",{month:"2-digit",day:"2-digit",hour:"2-digit",
  minute:"2-digit",hourCycle:"h23"});
const shortReset = value => known(stamp(value)) ? resetClock.format(stamp(value)) : "未报告";

function nativePool({entry,ref}, shell) {
  const pool = entry.value;
  const live = known(pool.remainingPercent) && !entry.withdrawalReason;
  const ring = shell.ring({size:"compact",state:live ? "live" : entry.withdrawalReason ? "withdrawn" : "gap",
    remainingPercent:live ? pool.remainingPercent : null});
  const label = poolTitle(pool);
  const observed = value => known(stamp(value)) ? minuteClock.format(stamp(value)) : "未报告";
  const header = `<span class="an-ref">${ring}<b>${ref}</b></span>`;
  if (live) {
    const value = compactPercent(pool.remainingPercent);
    const detail = `${ref} · ${label} · 剩余 ${value} · 观测 ${time(pool.observedAt)}`
      + (pool.resetAt ? " · 重置 " + time(pool.resetAt) : " · 未报重置时间");
    return `<span class="an-native-pool" role="group" aria-label="${text(detail)}">${header}
      <span><span class="an-pool-line"><b>${label}</b> <strong>${text(value)}</strong>
      <small>观${observed(pool.observedAt)}</small></span><small>${pool.resetAt ? "重置 " + shortReset(pool.resetAt) : "未报重置时间"}</small></span></span>`;
  }
  // Only a stored, previously published balance can be a historical remainder.
  const prior = entry.historicalReading?.value;
  const original = known(pool.usedPercent) ? pool : prior;
  const reading = known(original?.remainingPercent) ? "当时余 " + glancePercent(original.remainingPercent) :
    known(original?.usedPercent) ? "原报已用 " + glancePercent(original.usedPercent) : "";
  const state = original?.state ?? pool.state;
  const resetPassed = state === "expired" || state === "reset_pending";
  const reason = resetPassed ? "已过重置时刻" : glanceReason(entry.withdrawalReason || state);
  const detail = `${ref} · ${label} · ${entry.withdrawalReason ? "当前余量已撤 · " : ""}${reason} · ${time(original?.observedAt ?? pool.observedAt)} ${reading} · 重置 ${time(pool.resetAt)}`;
  return `<span class="an-native-pool" role="group" aria-label="${text(detail)}">${header}
    <span><b>${label}</b> <small>${text(reason)}</small>
    <small class="an-history">${reading ? observed(original.observedAt) + " " + text(reading) :
      "观" + observed(pool.observedAt) + " · 重置 " + shortReset(pool.resetAt)}</small></span></span>`;
}

function familyMin(family, label, account, byKey, shell) {
  const limit = account.bottlenecks.find(row => row.family === family);
  const required = limit?.applicablePoolKeys.map(key => byKey.get(key)) || [];
  const limiting = limit?.limitingPoolKeys.map(key => byKey.get(key)) || [];
  const available = !limit?.gap && known(limit?.remainingPercent) && required.length && limiting.length &&
    required.every(item => item && !item.entry.withdrawalReason && known(item.entry.value.remainingPercent)) &&
    limiting.every(item => item && required.includes(item));
  const ring = shell.ring({size:"compact", state:available ? "live" : "gap",
    remainingPercent:available ? limit.remainingPercent : null});
  const detail = available ? limiting.map(({entry:{value},ref}) =>
    `${ref} · ${poolTitle(value)} · 重置 ${time(value.resetAt)}`).join("；") : "";
  const reason = available ? "限制池 " + limiting.map(item => item.ref).join("、") :
    glanceReason(limit?.gap || "pool_unavailable");
  const value = available ? compactPercent(limit.remainingPercent) : "";
  const description = `${label} ${value} · ${reason}${detail ? " · " + detail : ""}`;
  return `<span class="an-family" role="group" aria-label="${text(description)}">${ring}
    <span><b>${label}</b> ${available ? `<strong>${text(value)}</strong>` : ""}</span>
    <small>${text(reason)}</small></span>`;
}

function accountLedger(account, pools, slot) {
  const order = entry => scopeOrder.indexOf(entry.value.scope) + 1 || Infinity;
  const sorted = [...pools].sort((a,b) => order(a) - order(b) || a.value.poolKey.localeCompare(b.value.poolKey));
  const byKey = new Map(sorted.map((entry,index) => [entry.value.poolKey, {entry,ref:String.fromCharCode(65 + index)}]));
  const families = accountFamilies[slot];
  const limiting = account?.bottlenecks.filter(row => families.some(([family]) => row.family === family))
    .flatMap(row => row.limitingPoolKeys) || [];
  const reasons = poolReasons(limiting.flatMap(key => byKey.get(key)?.entry.value.conversionReasons || []));
  const stage = accountReady(account) ? "未换算 · 阶段 A" + (reasons ? " · " + reasons : "") : "";
  return {byKey,stage};
}

function schemeSeries(history, pools) {
  const byKey = new Map(pools.map(entry => [entry.value.poolKey,entry.value]));
  return history.flatMap(({value}, i) => {
    // Different sources that witnessed the same native pool are independent lines.
    const bySource = new Map();
    for (const point of value.points) {
      if (!bySource.has(point.source)) bySource.set(point.source,[]);
      bySource.get(point.source).push(point);
    }
    return [...bySource].map(([source,points]) => {
      const scope = points[0].scope;
      const label = poolTitle(byKey.get(value.poolKey) || points[0]);
      const dash = scope === "five_hour" ? "" : scope === "weekly_all" ? "6 4" : "2 4";
      return {label, dash, points:points.map((point,j) => {
        const remaining = point.state === "observed" && known(point.usedPercent) ? 100 - point.usedPercent : null;
        const cut = j > 0 && (!point.resetAt || point.resetAt !== points[j-1].resetAt);
        return {at:Date.parse(point.observedAt), series:`${value.poolKey}:${source}:${i}`, value:remaining, cut,
          reading:`${time(point.observedAt)} · ${label} · ${sources[source] || "原生读数"} ·
            ${known(remaining) ? "余 " + glancePercent(remaining) :
              glanceReason(point.state === "expired" ? "reset_pending" : point.state)}${point.resetAt ?
            " · 重置 " + time(point.resetAt) : " · 未给重置"}${cut ? " · 分段" : ""}`.replace(/\s+/g," ")};
      })};
    });
  });
}

export function createAnthropicView(root, {store, shell, format = {}}) {
  const [r1a,r1b,r2a,r2b] = ["r1a","r1b","r2a","r2b"].map(slot => root.querySelector(`#an-${slot}`));
  r2a.querySelector(".plot-readout").classList.add("quota-reading-dock");
  const historyPlot = createSupplierPlot(r2a,shell), flowPlot = createSupplierPlot(r2b,shell);
  const labels = format.accountLabels || accountLabels;
  const body = r1a.querySelector(".glance-body");
  const storage = root.ownerDocument.defaultView;
  let renderKeys = [], selectedSlot;
  try { selectedSlot = storage?.sessionStorage.getItem(slotPreference); } catch { /* session storage may be unavailable */ }
  if (!accountSlots.includes(selectedSlot)) selectedSlot = null;

  function chooseAccount(event) {
    const button = event.target.closest("button[data-slot-account]");
    const slot = button?.dataset.slotAccount;
    if (!accountSlots.includes(slot) || slot === selectedSlot) return;
    selectedSlot = slot;
    store.bumpSelection("anthropic.slot");
    try { storage?.sessionStorage.setItem(slotPreference, slot); } catch { /* current tab selection is still set */ }
    render();
  }
  body.addEventListener("click",chooseAccount);

  function render() {
    const all = glanceEntries(store,schemePath,"-","anthropic");
    const accounts = accountSlots.map(slot => {
      const usage = all.find(entry => entry.key.accountKey === slot && entry.key.poolScope === "usage"
        && entry.key.timeRange === "48h" && entry.value.slot === slot);
      const account = usage?.value;
      const bucket = accountReady(account) ? all.filter(entry => sameAccountPacket(usage,entry,slot)) : [];
      const pools = bucket.filter(entry => entry.key.poolScope.startsWith("pool:") && entry.key.timeRange === "now");
      return {slot,usage,account,bucket,pools,...accountLedger(account,pools,slot)};
    });
    const preferred = accounts.find(row => accountReady(row.account) && row.account.state === "ready") ||
      accounts.find(row => accountReady(row.account));
    const selected = accounts.find(row => row.slot === (selectedSlot || preferred?.slot || "school"));
    const {account, bucket, pools, usage:usageEntry, slot} = selected;
    const routeGap = glanceRouteGap(store,schemePath,"正在读取本机 Scheme B 快照");
    const reason = row => row.account?.reasons?.length ? glanceReason(row.account.reasons[0]) :
      row.account ? glanceReason(row.account.state) : routeGap;
    const focusedSlot = body.contains(root.ownerDocument.activeElement)
      ? root.ownerDocument.activeElement.dataset.slotAccount : null;
    const sharedStage = accounts[0].stage === accounts[1].stage ? accounts[0].stage : "";
    const overflow = accounts.reduce((count,row) => count + (row.byKey.size > 3 ? row.byKey.size - 3 : 0),0);
    const cards = accounts.map(row => {
      const {byKey, account, slot, stage} = row;
      const state = account?.state;
      const reasonLine = state === "partial" && account.reasons.includes("collector_lag") ? "采集未追平" :
        state === "partial" ? "部分覆盖" : state === "ready" ? "原生读数" : "";
      return `<button type="button" data-slot-account="${slot}" aria-pressed="${slot === selected.slot}">
        <span class="an-account-title"><b>${text(labels[slot])}</b>
          ${accountReady(account) ? `<span>48h ${known(account.exact48h) ? number(account.exact48h) : "未核"}</span>` : ""}
          ${reasonLine ? `<small>${reasonLine}</small>` : ""}</span>
        ${accountReady(account) ?
          `<span class="an-pools">${[...byKey.values()].slice(0,3).map(item => nativePool(item,shell)).join("") || "<small>没有可用的原生池读数</small>"}</span>
          <span class="an-families">${accountFamilies[slot].map(([key,label]) => familyMin(key,label,account,byKey,shell)).join("")}</span>` :
          `<span class="glance-gap">${text(reason(row))}</span>`}
        ${!sharedStage && stage ? `<small class="an-stage">${text(stage)}</small>` : ""}</button>`;
    }).join("");
    const repainted = writeGlanceSlot(r1a,".glance-body",`<div class="an-accounts">${cards}</div>
      ${sharedStage ? `<small class="an-stage">${text(sharedStage)}</small>` : ""}
      ${overflow ? `<a href="#claude-pools">另有 ${overflow} 个池 · 查看全部</a>` : ""}`,
      accounts.flatMap(row => [row.usage,...row.pools]).filter(Boolean));
    if (repainted && accountSlots.includes(focusedSlot)) body.querySelector(`[data-slot-account="${focusedSlot}"]`)?.focus({preventScroll:true});

    const modelEntry = bucket.find(entry => entry.key.poolScope === "models" && entry.key.timeRange === "48h");
    const models = modelEntry?.value || [];
    const modelRows = models.slice(0,3).map(model => `<div class="an-model"><b>${text(model.model ?? "未标模型")}</b>
      <span>${glanceAmount(model.exact,"未记录")}${known(model.exact) ? " Token" : ""}</span><small>子代理子集 ${known(model.subagent) ?
        number(model.subagent) : "未记录"}</small></div>`).join("");
    writeGlanceSlot(r1b,".glance-body",`<div class="an-usage">
      <p><b>${text(labels[slot])}</b> · 48h 已核用量 ${accountReady(account) && known(account.exact48h) ?
        `<strong aria-label="${number(account.exact48h)} Token">${number(account.exact48h)}</strong> Token` :
        glanceAmount(null,accountReady(account) ? "未记录" : reason(selected))}</p>
      ${modelRows ? `<div class="an-models">${modelRows}</div>` : ""}
      ${models.length > 3 ? '<a href="#claude-exact-models">其他模型与完整 48h 实数见原生明细</a>' : ""}
      <p class="supplier-glance-note">分账户未提供日历周期；全机周期见 Anthropic 明细。</p>
      <small>两列、其余已归属和未归属共同构成全机原生用量。${account?.reasons?.includes("collector_lag") ?
        " · 采集未追平，已显示部分为已核值" : ""}</small></div>`, [usageEntry, modelEntry].filter(Boolean));

    const histories = bucket.filter(entry => entry.key.poolScope.startsWith("hist:") && entry.key.timeRange === "24h");
    const series = schemeSeries(histories,pools);
    const to = Date.parse(usageEntry?.asOf);
    const identity = slot + ":" + (account?.scopeKey ?? "missing");
    historyPlot.draw({series, start:to - 86400000, end:to, units:"%", entries:histories, identity,
      labels:series.length ? `${series.length} 条观测序列 · 5 小时额度实线、7 天额度虚线、单个模型的额度点线` : "",
      summary:`${labels[slot]} · ${series.length ? (account.historyTruncated ? "历史截断（取最新 2,000 条）" :
        "近 24 小时原生剩余比例 · 重置切段") : accountReady(account) ? glanceReason("no_history") : reason(selected)}`});
    const flow = bucket.find(entry => entry.key.poolScope === "flow" && entry.key.timeRange === "1h" &&
      entry.key.resetAtOrBucket === "b:60");
    flowPlot.draw({...flow && supplierFlow(flow.value, labels[slot]), start:to - 3600000, end:to, entries:flow ? [flow] : [],
      identity, summary:`${labels[slot]} · ${flow?.value.buckets.length ? "近 1 小时原生已核 Token" :
        accountReady(account) ? glanceReason("ledger_unavailable") : reason(selected)}`});
    renderKeys = all.map(entry => entry.key);
  }

  return {id:"anthropic", routes:() => [schemePath], keys:() => renderKeys, render, activate(){}, deactivate(){},
    dispose(){body.removeEventListener("click",chooseAccount); historyPlot.destroy(); flowPlot.destroy();}};
}

export { createAnthropicView as createAnthropicGlanceView };
