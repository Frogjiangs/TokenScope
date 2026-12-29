// T3 is a client of several providers. All amounts come from the T3 projection;
// cached/reasoning subtotals and the native dashboards are not additive.
import { googleFigureId, leftText, pageFigures, quotaWords } from "./quota-figures.js";

const counts = new Intl.NumberFormat("zh-CN");
// Shared presentation helpers for all three tabs. This module is side-effect free
// until createT3Dashboard runs, so the shell can use it before either data load.
export const known = Number.isFinite;
export const number = value => known(value) ? counts.format(value) : "未记录";
// What the program wrote, where i18n.js may have put English over it.
export const sourceText = element => globalThis.__tsI18n?.sourceText?.(element) ?? element.textContent;
export const sameMarkup = (element, markup) =>
  element.innerHTML === markup || globalThis.__tsI18n?.sameMarkup?.(element, markup) === true;

export function formatTokens(value, reason = "未知") {
  if (!known(value)) return reason;
  const abs = Math.abs(value), sign = value < 0 ? "-" : "";
  if (abs >= 1e8) {
    if (Number.isSafeInteger(abs)) {
      // Exact base-10 half-away-from-zero so binary64 drift never disagrees with NativeQuickLookPanel.Tokens.
      const q = Math.floor(abs / 1e6), scaled = q + (abs - q * 1e6 >= 5e5 ? 1 : 0);
      return `${sign}${Math.floor(scaled / 100)}.${String(scaled % 100).padStart(2, "0")} 亿`;
    }
    return `${(value / 1e8).toFixed(2)} 亿`;
  }
  if (abs >= 1e4) {
    if (Number.isSafeInteger(abs)) {
      const q = Math.floor(abs / 1e3), scaled = q + (abs - q * 1e3 >= 500 ? 1 : 0);
      return `${sign}${counts.format(Math.floor(scaled / 10))}.${scaled % 10} 万`;
    }
    // Group the integer part after rounding, including a carry to 10,000.0.
    const [whole,fraction] = (value / 1e4).toFixed(1).split(".");
    return `${counts.format(Number(whole))}.${fraction} 万`;
  }
  return number(value);
}
export function formatUsd(value, digits = 2) {
  if (!known(value)) return "未知";
  if (value && Math.abs(value) < 0.001) return value > 0 ? "<$0.001" : ">−$0.001";
  return "$" + value.toLocaleString("en-US", {
    minimumFractionDigits: value && Math.abs(value) < .1 ? 3 : digits,
    maximumFractionDigits: Math.max(digits, value && Math.abs(value) < .1 ? 3 : 0),
  });
}
export function formatPercent(value, digits = 1) {
  if (!known(value)) return "未知";
  if (value > 0 && value < 10 ** -digits) return "<" + 10 ** -digits + "%";
  return value.toFixed(digits) + "%";
}
// An account of Claude by one name on the whole page: its place and the code that the service gives it. A name of his own stays.
const accountPlaces = { school: "机构", personal: "个人" };
export function claudeAccountName(account) {
  const code = account?.accountKey?.slice(0, 6), place = accountPlaces[account?.slot];
  return place && ["桌面账户 ", "Claude 账户 "].some(given => account.label === given + code) ? `${place}（${code}）` : account?.label;
}
// Whose limit a pool of Antigravity is: "Gemini", "Claude/GPT", or null. T3 calls the ones of Gemini only "Session" and "Weekly",
// so it is told by the id of the window, by its group, or by `siblings`: a proven one of the same instance with the same label
// and length is the same window, read before its id was kept.
const geminiWindows = { "gemini-5h": 18000, "gemini-weekly": 604800 };
export function googleFamily({ id, groupName, poolName, windowSeconds }, siblings = []) {
  if (/^Claude and GPT( (models|session|weekly))?$/i.test(groupName ?? poolName ?? "")) return "Claude/GPT";
  const proven = pool => /^Gemini Models$/i.test(pool.groupName ?? "") || pool.groupName == null && /^Gemini /i.test(pool.poolName ?? "");
  return proven({ groupName, poolName }) || id && geminiWindows[id] === windowSeconds || groupName == null && poolName != null
    && siblings.some(pool => proven(pool) && pool.poolName === poolName && pool.windowSeconds === windowSeconds) ? "Gemini" : null;
}
// "今天" or "明天" when a coming moment falls on that calendar day of the zone, null for any other day.
const calendars = new Map();
export function nearDay(value, timeZone, now = Date.now()) {
  if (!known(value) || value < now) return null;
  if (!calendars.has(timeZone)) calendars.set(timeZone, new Intl.DateTimeFormat("en-CA", { timeZone, year: "numeric", month: "2-digit", day: "2-digit" }));
  const day = at => Date.parse(calendars.get(timeZone).format(at) + "T00:00:00Z") / 864e5;
  return ["今天", "明天"][day(value) - day(now)] ?? null;
}
export function resetLabel(value) {
  const time = Date.parse(value);
  if (!known(time)) return "重置时间未报告";
  const minutes = Math.ceil((time - Date.now()) / 60000);
  const relative = minutes <= 0 ? "已到重置时间" : minutes < 60 ? minutes + " 分钟后"
    : minutes < 1440 ? Math.floor(minutes/60) + " 小时 " + minutes%60 + " 分钟后"
    : Math.floor(minutes/1440) + " 天 " + Math.floor(minutes%1440/60) + " 小时后";
  const near = nearDay(time, localZone());
  return (near ? near + " " + clock(time).split(/\s+/).at(-1) : clock(time)) + "（" + relative + "）";
}

// Canonical names, not rank: "Claude Opus 5.6" and "claude-opus-5-6"
// are the same series even when the account, grouping or active tab changes.
const series = new Map(["gpt62astra", "opus55", "gpt62sol", "fable52", "gemini4neon",
  "gpt61sol", "sonnet55", "gpt63astra", "haiku55", "haiku45", "opus56"].map((id,i)=>[id, i+1]));
export function modelSeries(id) {
  const key = String(id || "").toLowerCase().replace(/[^a-z0-9]/g, "").replace(/^claude/, "").replace(/(xhigh|max|high|low|medium|ultra)$/, "");
  return "model-" + (series.get(key) || "other");
}

const localTime = new Intl.DateTimeFormat("zh-CN", { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
const fullTime = new Intl.DateTimeFormat("zh-CN", { year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
const day = 86400000;
const refreshInterval = 30000;
// A service that has just been started answers within seconds. One that keeps failing is asked at the usual pace.
const nextLook = failures => failures ? Math.min(refreshInterval, 2500 * 2 ** (failures - 1)) : refreshInterval;
const ranges = { "24h": "近 24 小时", "48h": "近 48 小时", "7d": "近 7 天", "30d": "近 30 天", all: "全部历史" };
const driverNames = new Map([["codex", "Codex"], ["claudeAgent", "Claude Code"], ["gemini", "Gemini"], ["antigravity", "Antigravity"], ["opencode", "OpenCode"], ["unknown", "提供方未记录"]]);
const sourceStates = { ready: "可读取", empty: "尚无轮次", missing: "未找到本机记录", unreadable: "读取失败", unsupported_schema: "格式暂不支持" };
const escape = value => String(value ?? "").replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;").replaceAll('"', "&quot;").replaceAll("'", "&#39;");
const providerName = id => driverNames.get(id) || id || "提供方未记录";
const channelName = id => ({codex:"OpenAI",claudeAgent:"Anthropic",gemini:"Google",antigravity:"Google"}[id] || "其他与未归属")
  + " · " + providerName(id);
const clock = (iso, full = false) => {
  const date = iso && new Date(iso);
  return date && Number.isFinite(date.getTime()) ? (full || date.getFullYear() !== new Date().getFullYear() ? fullTime : localTime).format(date) : "未记录";
};
const modelIdentity = row => JSON.stringify([row.provider, row.modelStatus, row.model, row.observedModels || []]);
const modelKey = row => row.instances ? modelIdentity(row) : JSON.stringify([row.provider, row.instanceId, row.modelStatus, row.model, row.observedModels || []]);
const chevron = '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" aria-hidden="true"><path d="m6 3.5 4.5 4.5L6 12.5"/></svg>';

// Shared wire vocabulary. Unknown reason codes are protocol errors, not
// evidence about the user's usage. Never turn one into an invented zero.
const unavailableReasons = new Map([
  ["no_official_readings", "等待官方额度读数"],
  ["no_closed_span", "等待同窗下一次百分点变化"],
  ["observations_missing", "缺可配对的本机记录"],
  ["unpriced", "未收录该模型的费率"],
  ["no_positive_trend", "读数未出现正向消耗"],
  ["idle", "近 60 分钟无消耗"],
  ["unknown_tier", "缺调用时的速度档"],
]);

export function reasonText(value, fallback) {
  if (!value?.unavailable) return fallback;
  const reason = unavailableReasons.get(value.reasonCode);
  if (!reason) return "服务返回了未约定的原因，请检查接口版本";
  return value.detail?.trim?.() || reason;
}

// Numbers stay in their place while a newer reading is fetched, comes late or fails. These words say how that
// is going. A time in them is the time of the numbers, never of the request.
export const waitSteps = Object.freeze([1000, 5000]);
export const waitNote = (waited, readAt) => waited < waitSteps[0] ? "" : waited < waitSteps[1] ? "更新中"
  : "更新较慢，上次核实于 " + readAt;
export const firstNote = (waited, what = "") => waited < waitSteps[0] ? "正在读取" + what
  : waited < waitSteps[1] ? "仍在读取" + what : "未收到本次读数，继续更新";
export const failNote = failures => failures >= 3 ? "连续 " + failures + " 次失败" : "更新失败";

export const liveQuota = { current:null };
export const localZone = () => Intl.DateTimeFormat().resolvedOptions().timeZone;

export function sourceCoverage(coverage, provider) {
  const files = coverage?.unreadFiles;
  const parts = [];
  if (provider !== "claude") {
    parts.push(["未读压缩记录",files?.codexZst,"个文件"],["超长记录",files?.codexOversizedLines,"行"]);
  }
  if (provider !== "codex") parts.push(["未接入 Claude 目录",files?.claudeRootsMissing,"个"]);
  const issues = parts.filter(([,v]) => known(v) && v > 0).map(([label,v,unit])=>label + " " + number(v) + " " + unit);
  const missing = parts.filter(([,v]) => !known(v));
  for (const entry of coverage?.sources || []) {
    if (entry.status === "ok") continue;
    const source = String(entry.source || "").split(":")[0];
    const name = {codex_jsonl:"Codex 会话",codex_zst:"Codex 压缩记录",claude_root:"Claude 目录",t3_state:"T3 记录"}[source] || "本机来源";
    issues.push(name + "：" + (entry.detail || ({partial:"部分未读",unreadable:"无法读取",disabled:"已停用"}[entry.status] || "状态未返回")));
  }
  if (issues.length) return "来源缺口 · " + [...new Set(issues)].join("；") + "。未读部分不计为零。";
  if (missing.length) return reasonText(files, "来源覆盖 · 服务未报告" + missing.map(([label])=>label).join("、") + "的数量。");
  return "来源覆盖 · " + parts.map(([label,n,unit])=>label + " " + number(n) + " " + unit).join(" · ");
}

const timestamp = new Intl.DateTimeFormat("zh-CN", {
  month:"2-digit", day:"2-digit", hour:"2-digit", minute:"2-digit", second:"2-digit", hourCycle:"h23"
});
function instant(value) {
  if (!value || !known(Date.parse(value))) return "未报告";
  const date = new Date(value);
  return (date.getFullYear() === new Date().getFullYear() ? "" : date.getFullYear() + "/") + timestamp.format(date);
}
// The moments of a quota figure as the cards above write them: the reading by the clock, on another day with its date.
const shortStamp = new Intl.DateTimeFormat("zh-CN", {month:"2-digit", day:"2-digit", hour:"2-digit", minute:"2-digit", hourCycle:"h23"});
export function figureReset(value) {
  const stamp = shortStamp.format(new Date(value)), near = nearDay(Date.parse(value), localZone());
  return near ? near + stamp.slice(-6) : stamp;
}
export const figureSeen = value => shortStamp.format(new Date(value)).slice(new Date(value).toDateString() === new Date().toDateString() ? -5 : 0);
function periodText(from, to, zone, range, kind) {
  if (!to) return "未报告核对时段";
  const hours = (Date.parse(to) - Date.parse(from)) / 3600000;
  const localDays = kind === "local_days" || (!kind && zone && ["7d","30d"].includes(range));
  const dayNumber = v => {
    const date = new Date(v);
    return Date.UTC(date.getFullYear(),date.getMonth(),date.getDate()) / day;
  };
  const days = range ? ranges[range] : zone === localZone() ? "近 " + (dayNumber(to)-dayNumber(from)+1) + " 天" : "本地日";
  const mode = !from ? "全部历史" : localDays ? days + "（含今天）"
    : hours === 168 ? "滚动 7×24 小时" : hours === 720 ? "滚动 30×24 小时"
    : hours === 24 || hours === 48 ? "滚动 " + hours + " 小时" : "核对时段";
  return mode + " · " + (from ? instant(from) + " 至 " : "截至 ") + instant(to)
    + " · " + (zone === localZone() ? zone : "本地时间，日界 " + (zone || "未报告"));
}

function accountCheck(snapshot) {
  const {accountScope:scope, overlap} = snapshot;
  if (!scope || scope === "all") return "";
  const selected = overlap?.selectedAccount;
  const name = claudeAccountName(snapshot.accountModels?.find(a => a.accountKey === scope)) || "选定账户";
  if (selected?.accountScope !== scope) {
    return `<div class="t3-selected-check">${escape(name)} · 未返回同一账户的核对记录</div>`;
  }
  const native = selected.native;
  const total = scope === "unavailable" ? "未确认当前账户" : overlap.claudeTokens?.unavailable && !native?.messages
    ? "本次核对未就绪" : known(native?.totalTokens)
    ? `原生 ${number(native.totalTokens)} Token（${number(native.messages)} 条，含子代理 ${number(native.subagentTokens)} Token）`
    : reasonText(native,"未返回该账户的原生量");
  // An instance is not a billing identity. Only the explicit selected-account
  // intersection could supply an account amount, never the machine-wide one.
  const intersection = selected.intersection;
  const proof = known(intersection?.confirmed) ? number(intersection.confirmed) + " Token"
    : reasonText(intersection,"缺 T3 发生时的账户关联");
  return `<div class="t3-selected-check"><strong>${escape(name)}</strong> · ${escape(total)} · 账户交集：${escape(proof)}</div>`;
}

function ledgerPair(provider, c, sourceRows) {
  const codex = provider === "codex";
  const title = codex ? "OpenAI · Codex" : "Anthropic · Claude";
  const pair = `<section class="t3-pair" aria-label="${title} 与 T3 全机核对"><header><strong>${title} ↔ T3</strong>`;
  const recorded = sourceRows?.filter(r=>known(r.totalTokens));
  const source = recorded?.length ? recorded.reduce((sum,r)=>sum+r.totalTokens,0) : null;
  const recovered = sourceRows?.length && sourceRows.every(r=>known(r.nativeKnownTokensAdded))
    ? sourceRows.reduce((sum,r)=>sum+r.nativeKnownTokensAdded,0) : null;
  const summary = known(source) ? `<p>T3 来源已记 ${number(source)} Token${recovered ? "，其中原生补读 " + number(recovered) : ""}</p>` : "";
  const unavailable = message => pair + `</header><p>${escape(message)}</p>${summary}</section>`;
  if (!known(c?.confirmed)) return unavailable(reasonText(c?.confirmed || c,"未返回同一时段的逐条核对结果"));
  const {mismatched:d, t3MissingUsage:p} = c.unverified || {};
  const value = n => known(n) ? number(n) : escape(reasonText(n,"未分列"));
  if (!d || !p) {
    // Pre-v0.2 counts included unverified spans. Preserve, but don't relabel.
    return unavailable(`原接口合计 ${number(c.confirmed)} Token · ${reasonText(c.unverified,"未返回逐条差异，无法核实重叠")} · 仅 T3 ${number(c.t3Only)} · 仅原生 ${number(c.nativeOnly)} · 未匹配轮次 ${number(c.unmatchedTurns)}`);
  }
  const basis = {response_id:"响应",turn_id:"轮次",message_id:"消息"}[c.basis];
  const agreed = [c.matchedTurns,d.spans,p.spans].every(known) ? c.matchedTurns-d.spans-p.spans : null;
  const compared = known(agreed) ? `${number(agreed)}/${number(c.matchedTurns)} 轮一致` : "未报告一致轮数";
  const m = c.mainAgent;
  const sum = (...parts) => parts.every(known) ? parts.reduce((a,b)=>a+b) : null;
  const native = m ? m.nativeTokens : sum(c.confirmed,c.nativeOnly,d.nativeTokens,p.nativeTokens);
  const t3Missing = p.spans === 0 ? 0 : p.spansWithoutUsage === p.spans ? null : p.t3Tokens;
  const noT3Readings = c.unmatchedTurnsWithoutUsage === c.unmatchedTurns && c.unmatchedTurns > 0;
  // A missing counter contributes no *known* tokens. Other measured
  // categories still have a subtotal, including observed zeroes.
  const observed = agreed > 0 || d.spans > 0 || c.unmatchedTurns > c.unmatchedTurnsWithoutUsage;
  const unmetered = !observed && ((noT3Readings && p.spans === 0) || t3Missing === null);
  const projection = m ? m.t3Tokens : unmetered ? null : t3Missing === null && observed
    ? sum(c.confirmed,c.t3Only,d.t3Tokens) : sum(c.confirmed,c.t3Only,d.t3Tokens,t3Missing);
  const residual = [source,recovered,projection].every(known) ? source - recovered - projection : null;
  const difference = residual ? `<p>来源扣除补读后与已记分项相差 ${number(residual)} Token，未计入重叠。</p>` : "";
  const count = (n, unit) => known(n) ? `<small>${number(n)} ${unit}</small>` : "";
  const row = (label, left, right, messages, turns) => `<tr><th scope="row">${label}</th>
    <td>${value(left)}${count(messages,codex ? "笔" : "条")}</td><td>${right}${count(turns,"轮")}</td></tr>`;
  const sub = m ? `原生另有子代理 ${value(c.nativeOnlySubagentTokens)} · 含子代理合计 ${value(sum(native,c.nativeOnlySubagentTokens))}`
    : `仅原生中，子代理 ${value(c.nativeOnlySubagentTokens)}`;
  const missingCounts = codex && ![c.confirmedResponses,c.nativeOnlyResponses,d.nativeResponses,p.nativeResponses,
    c.nativeResponses,c.nativeOnlySubagentResponses].every(known);
  const keyGaps = [c.nativeOnlyResponsesWithoutKey > 0 ? `仅原生 ${number(c.nativeOnlyResponsesWithoutKey)} 笔` : "",
    c.unmatchedTurnsWithoutKey > 0 ? `T3 未匹配 ${number(c.unmatchedTurnsWithoutKey)} 轮` : ""].filter(Boolean);
  const unmatched = `T3 未匹配 ${value(c.unmatchedTurns)} 轮，其中 ${value(c.unmatchedTurnsWithoutUsage)} 轮缺量`
    + (known(c.unmatchedTurnsWithPartialUsage) ? `、${value(c.unmatchedTurnsWithPartialUsage)} 轮部分记录` : "");
  return `${pair}<div>确证重叠 <strong>${number(c.confirmed)} Token</strong></div>
    <small>${codex && c.basis === "turn_id" ? "按会话与轮次核对" : basis ? "按" + basis + "核对" : "逐条核对"} · ${compared}</small></header>
    <table aria-label="${title} 与 T3 已记 Token"><thead><tr><th scope="col">${m ? "主代理" : "分项"} · Token</th>
      <th scope="col">${codex ? "原生响应<small>（含子代理）</small>" : m ? "原生" : "原生含子代理"}</th><th scope="col">T3 投影</th></tr></thead>
    <tbody>
      ${row("确证重叠",c.confirmed,number(c.confirmed),codex ? c.confirmedResponses : m?.confirmedMessages,agreed)}
      ${row("仅本侧",m ? m.nativeOnly : c.nativeOnly,noT3Readings ? "未记录" : value(c.t3Only),codex ? c.nativeOnlyResponses : m?.nativeOnlyMessages,c.unmatchedTurns)}
      ${row("两侧不符",d.nativeTokens,value(d.t3Tokens),codex ? d.nativeResponses : d.nativeMessages,d.spans)}
      ${row("T3 缺量",p.nativeTokens,known(t3Missing) ? number(t3Missing) : t3Missing === null ? "未记录" : "未分列",codex ? p.nativeResponses : p.nativeMessages,p.spans)}
    </tbody><tfoot>${row("已记合计",native,known(projection) ? number(projection) : m || unmetered || t3Missing === null ? "未记录" : "未分列",codex ? c.nativeResponses : m?.nativeMessages,sum(c.matchedTurns,c.unmatchedTurns))}</tfoot></table>
    <p>${sub} Token${known(c.nativeOnlySubagentResponses) ? "（" + number(c.nativeOnlySubagentResponses) + " 笔）" : ""}</p>
    ${missingCounts ? "<p>此接口未返回完整的原生响应笔数，不能用 T3 轮数代替。</p>" : ""}
    ${!codex && !known(m?.nativeOnlyMessages) ? "<p>此接口未返回仅原生的消息条数。</p>" : ""}
    ${keyGaps.length ? `<p>${keyGaps.join("、")}缺少原生会话或轮次标识，无法配对。</p>` : ""}
    <p>${unmatched}${p.spansWithoutUsage ? " · 匹配后仍有 " + number(p.spansWithoutUsage) + " 轮未记录" : ""}</p>
    ${recovered || residual || !known(projection) ? summary : ""}${difference}
    ${[d,p].filter(item=>item.unavailable).map(item=>`<p>${escape(reasonText(item))}</p>`).join("")}
  </section>`;
}

// Both dashboards pass the whole overview after checking the request scope.
// Only overlap carries comparable counters; T3 totals may include native reads.
export function overlapMarkup(snapshot, isT3) {
  const o = snapshot.overlap;
  const range = o?.range ?? (isT3 ? snapshot.range : null);
  const interval = periodText(o?.from ?? (isT3 ? snapshot.startsAt : null),
    o?.to ?? (isT3 ? snapshot.endsAt : null), o?.timeZone ?? snapshot.timeZone, range, o?.windowKind);
  if (isT3 && o && ((snapshot.startsAt && Date.parse(snapshot.startsAt) !== Date.parse(o.from))
      || (snapshot.endsAt && Date.parse(snapshot.endsAt) !== Date.parse(o.to))
      || (snapshot.timeZone && o.timeZone !== snapshot.timeZone))) {
    return `<div>核对时段与 T3 用量不一致，请刷新来源。核对返回：${escape(interval)}</div>`;
  }
  const pairs = [];
  if (isT3 && (!snapshot.supplier || ["openai","all"].includes(snapshot.supplier)))
    pairs.push(ledgerPair("codex",o?.codexTokens ?? o,snapshot.models?.filter(r=>r.provider==="codex")));
  if (!isT3 || !snapshot.supplier || ["anthropic","all"].includes(snapshot.supplier))
    pairs.push(ledgerPair("claudeAgent",o?.claudeTokens ?? o,isT3 ? snapshot.models?.filter(r=>r.provider==="claudeAgent") : null));
  const scope = isT3 && o?.scope === "main_and_subagents" ? "T3 含主代理与子代理" : "T3 仅主代理";
  return `${isT3 ? "" : accountCheck(snapshot)}
    <div class="t3-check-heading"><strong>全机核对 · ${scope}</strong> · 原生与 T3 不可相加</div>
    <div class="t3-check-time">${escape(interval)}</div><div class="t3-pairs">${pairs.join("")}</div>`;
}

const limitReasons = {
  settings_missing:"未找到 T3 配置", settings_invalid:"T3 配置格式有误", settings_unreadable:"无法读取 T3 配置",
  path_blocked:"来源路径不可用", invalid_instance:"实例标识无效", disabled:"实例已停用", not_ready:"实例尚未就绪",
  cache_missing:"未找到额度缓存", cache_invalid:"缓存格式有误", cache_unreadable:"无法读取缓存", instance_mismatch:"缓存与实例不匹配",
  not_probed:"T3 尚未探测额度", needs_usage_access:"T3 尚未获得用量读取权限", unsupported:"此实例不支持额度读取",
  probe_failed:"T3 探测失败", unavailable:"来源未返回额度", invalid_limits:"额度格式有误", no_windows:"来源未提供额度窗口"
};
const limitReason = code => limitReasons[code] || "未能取得额度读数";
const limitTime = minutes => {
  if (!known(minutes) || minutes <= 0) return "未给时长";
  return [minutes >= 1440 ? Math.floor(minutes/1440) + " 天" : "",
    minutes%1440 >= 60 ? Math.floor(minutes%1440/60) + " 小时" : "",
    minutes%60 ? minutes%60 + " 分钟" : ""].filter(Boolean).join(" ");
};
function quotaPercent(value) {
  if (value === 0 || value === 100) return value + "%";
  if (value > 99.99) return "&gt;99.99%";
  if (value < 0.01) return "&lt;0.01%";
  return value.toFixed(2) + "%";
}

const limitLabel = window => known(window.windowDurationMins) ? limitTime(window.windowDurationMins)
  : ({session:"5 小时",weekly:"7 天"}[window.kind] || escape(window.label || window.id)) + " · 未给时长";

// The pool as the cards above have it (quota-figures.js), in their words. The cache of T3 may be a reading ahead or behind.
function figureWindow(window, figure) {
  const {shown,ring,text,note} = quotaWords(figure,figureSeen), live = ring === "live";
  const values = shown
    ? `<div class="t3-percent"><strong>${live ? "剩 " : ""}${escape(text)}</strong><span>已用 ${escape(leftText(100-figure.left))}</span></div>
      <div class="t3-meter" aria-hidden="true"><i style="width:${figure.left}%"></i></div>`
    : `<div class="t3-no-limit">${escape([text,note].filter(Boolean).join(" · "))}</div>`;
  const reset = shown && note ? note : figure.resetsAt ? (figure.state === "reset" ? "原定重置 " : "重置 ") + figureReset(figure.resetsAt) : "重置时间未知";
  return `<div class="t3-window${live ? "" : " is-previous"}" data-state="${live ? "observed" : figure.state === "reset" ? "expired" : escape(figure.state)}">
    <div class="t3-window-name">${limitLabel(window)}</div>${values}<div>${escape(reset + (live ? " · 读数 " + figureSeen(figure.readAt) : ""))}</div></div>`;
}

function limitWindow(window, now, checkedAt, previousProbe) {
  const {state, usedPercent:used, resetsAt} = window;
  const expired = state === "expired" || (state === "observed" && Date.parse(resetsAt) <= now);
  const previous = previousProbe || expired;
  const valid = (state === "observed" || state === "expired") && known(used) && used >= 0 && used <= 100;
  const reset = resetsAt ? instant(resetsAt) + " 重置" : "未提供重置时间";
  const label = limitLabel(window);
  const observation = previous ? `<div class="t3-window-observation">上次探测 · ${checkedAt
    ? `<time datetime="${escape(checkedAt)}">${instant(checkedAt)}</time>` : "时间未报告"}</div>` : "";
  const values = valid
    ? `<div class="t3-percent"><strong title="剩余 ${100-used}%">${expired ? "重置前余" : "剩"} ${quotaPercent(100-used)}</strong><span title="已用 ${used}%">已用 ${quotaPercent(used)}</span></div>
      <div class="t3-meter" aria-hidden="true"><i style="width:${100-used}%"></i></div>`
    : `<div class="t3-no-limit">${state === "missing" ? "未报告百分比" : "额度读数无效"}</div>`;
  return `<div class="t3-window${previous ? " is-previous" : ""}" data-state="${expired ? "expired" : escape(state)}">
    <div class="t3-window-name">${label}${expired ? " · 已重置，等新读数" : ""}</div>${observation}${values}<div>${reset}</div></div>`;
}

function limitInstance(instance, now, retained, unconfirmed, figureOf) {
  const {state,sourceName,instanceId,reason,stale,checkedAt} = instance;
  // Every figure says itself from when it is and what is against it.
  const figured = instance.windows?.length > 0 && instance.windows.every(figureOf);
  const staleProbe = stale || state === "stale" || now-Date.parse(checkedAt) >= 17*60000;
  const previousProbe = retained || unconfirmed || state === "last_known" || staleProbe;
  const groups = new Map();
  for (const window of instance.windows || []) {
    // The cache's own id or group tells whose limit it is. No model-name joins.
    const name = googleFamily({id:window.id, groupName:window.group, poolName:window.label, windowSeconds:window.windowDurationMins*60})
      || window.group || window.label || window.id;
    if (!groups.has(name)) groups.set(name,[]);
    groups.get(name).push(window);
  }
  const flags = [
    ...(figured ? [] : [unconfirmed ? "正在确认账户" : "",
      state === "last_known" ? "上次已知" : "",
      staleProbe ? "探测已陈旧" : "",
      checkedAt ? "" : "未给探测时间"]),
    reason || !groups.size ? limitReason(reason) : ""
  ].filter(Boolean);
  const panels = [...groups].map(([name,windows]) => `<section class="t3-limit-group">
    <h3>${escape(name)}</h3><div class="t3-windows">${windows.map(w=>figureOf(w) ? figureWindow(w,figureOf(w)) : limitWindow(w,now,w.checkedAt ?? checkedAt,previousProbe || Boolean(w.checkedAt))).join("")}</div></section>`).join("");
  return `<div class="t3-limit-instance" data-state="${escape(state)}">
    <div class="t3-probe"><strong>${escape(sourceName)} · 实例 <span class="t3-limit-id">${escape(instanceId)}</span></strong>
      ${checkedAt && !figured ? `<time datetime="${escape(checkedAt)}">${instant(checkedAt)} 探测</time>` : ""}
      ${flags.length ? `<b>${escape(flags.join(" · "))}</b>` : ""}
    </div><div class="t3-limit-groups">${panels}</div>
  </div>`;
}

// One look at the cache that finds no reading takes none away. The last ones of an instance stay, with the time of
// their probe and the reason. An instance that was switched off, signed out or replaced is a change, not a gap.
const endedLimits = new Set(["disabled","instance_mismatch","needs_usage_access","unsupported"]);
const toldLimit = window => ["observed","expired"].includes(window.state) && known(window.usedPercent);
function keepLimits(result, before) {
  if (!before?.instances || result.state === "not_found") return result;
  const name = i => JSON.stringify([i.sourceName,i.instanceId]), order = before.instances.map(name);
  const last = new Map(before.instances.filter(i => i.windows?.some(toldLimit)).map(i => [name(i),i]));
  const instances = (result.instances || []).map(instance => {
    const old = last.get(name(instance));
    last.delete(name(instance));
    if (!old || endedLimits.has(instance.reason)) return instance;
    if (!instance.windows?.some(toldLimit)) return {...old, state:"last_known", reason:instance.reason};
    return {...instance, windows:instance.windows.map(window => {
      const same = !toldLimit(window) && old.windows.find(w => w.id === window.id && w.group === window.group && toldLimit(w));
      return same ? {...same, checkedAt:same.checkedAt ?? old.checkedAt} : window;
    })};
  });
  // The settings of that T3 could not be read this time. Nothing says that its instances are gone.
  for (const old of last.values()) {
    const issue = (result.issues || []).find(i => i.sourceName === old.sourceName && i.reason !== "invalid_instance");
    if (issue) instances.push({...old, state:"last_known", reason:issue.reason});
  }
  const place = i => order.indexOf(name(i)) >>> 0;
  return {...result, instances:instances.sort((a,b) => place(a) - place(b))};
}

export function limitsMarkup(result, now = Date.now(), { retained = false } = {}) {
  const issues = (result.issues || []).map(issue =>
    `<p class="t3-limit-issue">${escape(issue.sourceName)} · ${escape(limitReason(issue.reason))}</p>`);
  // The figures do not say which instance of T3 an account belongs to. With one instance and one account there is no doubt.
  const figures = pageFigures.current, one = result.instances?.length === 1
    && !figures?.all().some(figure => /^google-/.test(figure.id));
  // The cache may name a window by its id and length alone: "gemini-5h", "Session".
  const figureOf = window => {
    if (!one || !known(window.windowDurationMins)) return null;
    const pool = {groupName:window.group, poolName:window.label, windowSeconds:window.windowDurationMins*60};
    return figures?.get(googleFigureId(0, googleFamily({id:window.id, ...pool}) === "Gemini" ? {...pool, groupName:"Gemini Models"} : pool));
  };
  const instances = (result.instances || []).map(instance => limitInstance(instance,now,retained,result.unconfirmed,figureOf));
  if (result.state === "not_found") issues.unshift("<p>本机 T3 未配置 Antigravity。</p>");
  return [...instances,...issues].join("") || "<p>未读到 Antigravity 额度窗口。</p>";
}

// Combine only identical model/provider identities; mixed turns stay separate.
function byModel(rows) {
  const groups = new Map();
  for (const row of rows) {
    const key = modelIdentity(row);
    if (!groups.has(key)) groups.set(key, []);
    groups.get(key).push(row);
  }
  const counters = ["turns", "totalTokens", "inputTokens", "outputTokens", "cachedInputTokens", "cacheCreationTokens", "reasoningTokens"];
  return [...groups.values()].map(members => {
    const group = { ...members[0], instances: [...new Set(members.map(r => r.instanceId))],
      requestedModels: [...new Set(members.flatMap(r => r.requestedModels || []))] };
    for (const counter of counters) {
      const values = members.map(r => r[counter]).filter(known);
      group[counter] = values.length ? values.reduce((sum, n) => sum + n, 0) : null;
    }
    for (const key of ["partialTurns","unavailableTurns","nativeUsageRecoveredTurns","nativeKnownTokensAdded"]) {
      group[key] = members.every(row => known(row[key])) ? members.reduce((n,row)=>n+row[key],0) : null;
    }
    group.knownMissing = members.reduce((sum,row)=>sum + (row.unavailableTurns ?? (!known(row.totalTokens) ? row.turns : 0)),0);
    const statuses = new Set(members.map(r => r.tokenStatus));
    group.tokenStatus = statuses.size === 1 ? members[0].tokenStatus : "partial";
    const dates = field => members.map(r => r[field]).filter(Boolean).sort((a, b) => Date.parse(a) - Date.parse(b));
    group.firstActivityAt = dates("firstActivityAt")[0];
    group.lastActivityAt = dates("lastActivityAt").at(-1);
    return group;
  });
}

export function makeBins(data, points) {
  const step = data.bucketMinutes * 60000;
  if (!points.length || !(step > 0)) return [];
  const start = Date.parse(data.from ?? data.startsAt ?? data.timeline[0]?.startsAt);
  const end = Date.parse(data.to ?? data.endsAt);
  if (!(end > start)) return [];
  // Local daily buckets follow civil midnight rather than 86,400,000 ms.
  // The old host doesn't echo a zone and still uses UTC boundaries.
  const local = data.timeZone === localZone();
  const daily = step === day && local;
  const first = new Date(start);
  if (daily) first.setHours(0,0,0,0);
  else {
    const offset = local ? -first.getTimezoneOffset()*60000 : 0;
    first.setTime(Math.floor((start+offset)/step)*step-offset);
  }
  const boundaries = [first.getTime()];
  while (boundaries.at(-1) < end) {
    const next = new Date(boundaries.at(-1));
    if (daily) next.setDate(next.getDate()+1);
    else next.setTime(next.getTime()+step);
    boundaries.push(next.getTime());
  }
  const stride = step === 3600000 ? 1 : Math.max(1, Math.ceil((boundaries.length-1)/40));
  const bins = [];
  for (let i=0; i<boundaries.length-1; i+=stride) {
    const at = boundaries[i], until = boundaries[i+stride] ?? boundaries.at(-1);
    bins.push({at, from:Math.max(at,start), to:Math.min(until,end), width:until-at,
      days:step===day ? Math.min(stride,boundaries.length-1-i) : null, turns:null,tokens:null,status:null});
  }
  for (const point of points) {
    const time = Date.parse(point.startsAt);
    const bucket = bins.find(b => time >= b.at && time < b.to);
    if (!bucket || !known(point.turns)) continue;
    bucket.turns = (bucket.turns ?? 0) + point.turns;
    if (known(point.totalTokens)) bucket.tokens = (bucket.tokens ?? 0) + point.totalTokens;
    bucket.status = !bucket.status || bucket.status === point.tokenStatus ? point.tokenStatus : "partial";
  }
  return bins;
}

export function bucketLabel(bin) {
  const from = new Date(bin.from), to = new Date(bin.to);
  if (from.getTimezoneOffset() !== to.getTimezoneOffset()) {
    const fmt = new Intl.DateTimeFormat("zh-CN", {month:"2-digit",day:"2-digit",hour:"2-digit",minute:"2-digit",timeZoneName:"shortOffset"});
    return fmt.format(from) + " 至 " + fmt.format(to);
  }
  const end = from.toDateString() === to.toDateString()
    ? to.toLocaleTimeString("zh-CN", {hour:"2-digit", minute:"2-digit"}) : clock(bin.to);
  return clock(bin.from, true) + " 至 " + end;
}

// `beside` is what the cards above count for the model, `looked` marks the one whose card was clicked.
function modelHtml(row, beside = "", looked = false) {
  const mixed = row.modelStatus === "mixed";
  const label = mixed ? (row.observedModels || []).join(" / ") || "多个模型标识"
    : row.modelStatus === "observed" && row.model ? row.model : "未记录模型名";
  const provider = channelName(row.provider);
  const instance = row.instances
    ? row.instances.length > 1 ? (row.instances.includes(null) ? " · 含未归属实例" : " · " + number(row.instances.length) + " 个实例")
      : " · " + (row.instances[0] || "实例未记录")
    : " · " + (row.instanceId || "实例未记录");
  const totalKnown = known(row.totalTokens);
  const gaps = row.unavailableTurns ?? row.knownMissing ?? (totalKnown ? null : row.turns);
  const incomplete = [
    row.partialTurns > 0 ? "部分记录 " + number(row.partialTurns) + " 轮" : "",
    gaps > 0 ? (known(row.unavailableTurns) || !totalKnown ? "" : "至少 ") + number(gaps) + " 轮未计量" : "",
    row.tokenStatus === "partial" && !row.partialTurns && !gaps
      ? known(row.partialTurns) ? "来源未读全" : "部分记录 · 缺量轮数未分列" : ""
  ].filter(Boolean).join(" · ");
  const fields = [
    ["输入（含缓存）", row.inputTokens], ["缓存读取", row.cachedInputTokens], ["缓存写入", row.cacheCreationTokens],
    ["输出（含推理）", row.outputTokens], ["推理", row.reasoningTokens],
  ];
  const line = (term, value) => `<div><dt>${term}</dt><dd>${escape(value)}</dd></div>`;
  const models = [
    mixed ? line("记录的模型标识", (row.observedModels || []).join("、") || "未记录") : "",
    row.requestedModels?.length ? line("请求模型", row.requestedModels.join("、")) : "",
    row.nativeUsageRecoveredTurns ? line("其中原生补读",number(row.nativeUsageRecoveredTurns) + " 轮 · " + number(row.nativeKnownTokensAdded) + " Token") : "",
  ].join("");
  return `<details class="t3-model-row" data-model-key="${escape(modelKey(row))}"${looked ? " data-looked" : ""}>
    <summary><span class="t3-chevron">${chevron}</span>
      <span class="t3-model-name"><strong>${escape(label)}</strong><small>${mixed ? "多个模型标识 · " : ""}<b>${escape(provider)}</b><span class="${row.instances?.length > 1 ? "t3-instance-count" : "t3-instance"}">${escape(instance)}</span></small>${beside ? `<small class="t3-model-share">${escape(beside)}</small>` : ""}</span>
      <span class="t3-row-turns">${number(row.turns)} <small>轮</small></span>
      <span class="t3-row-tokens${totalKnown ? "" : " unknown"}"><strong title="${number(row.totalTokens)} Token">${formatTokens(row.totalTokens,"未记录")}</strong>${row.totalTokens >= 10000 ? `<small class="t3-exact">${number(row.totalTokens)}</small>` : ""}${incomplete ? `<small class="t3-partial-label">${incomplete}</small>` : ""}</span>
      <span class="t3-row-time">${escape(clock(row.lastActivityAt))}</span>
    </summary>
    <div class="t3-model-detail">${mixed ? "<p>同一轮记录了多个模型标识，该轮用量不拆分。</p>" : ""}
      <dl class="t3-parts">${fields.map(([name, count]) => line(name, number(count))).join("")}</dl>
      <dl class="t3-model-facts">${models}${row.instances ? line("T3 实例", row.instances.map(id => id ?? "未记录").join("、")) : ""}${line("首次活动", clock(row.firstActivityAt, true))}${line("最近活动", clock(row.lastActivityAt, true))}</dl>
    </div>
  </details>`;
}

// `shelf` gives the place where the browser keeps what a page showed last, for the next time it is opened.
export function createT3Dashboard(root, api, shelf = () => null) {
  const $ = id => root.querySelector("#t3-" + id);
  const summary = $("summary"), ledger = $("model-section"), sources = $("sources"), plot = $("plot");
  let active = false, range = "7d", supplier = null, provider = "all", grouping = "model", timer, generation = 0, data = null;
  let limitTimer, limitExpiryTimer, limitGeneration = 0, lastLimits = null, limitsFailure = "", limitsFailures = 0, usageFailures = 0;
  let handoff = null;
  let cards = null, looked = null;
  const selectedRanges = new Map(), usageSnapshots = new Map();
  const usageIdentity = () => JSON.stringify([supplier, range, localZone()]);
  const counted = result => ["ready","partial"].includes(result?.state);
  function keepUsage(identity, result) {
    const before = usageSnapshots.get(identity);
    if (before && !(Date.parse(result.generatedAt) >= Date.parse(before.generatedAt))) return;
    usageSnapshots.set(identity, result);
    shelf()?.put("t3-usage:" + (result.supplier ?? "all"), {identity, result});
  }
  function keptUsage(identity) {
    const last = shelf()?.last("t3-usage:" + supplier)?.data;
    return last?.identity === identity && counted(last.result) ? last.result : null;
  }
  const headings = {
    openai: ["OpenAI · T3 记录", "本机主代理 · 与 Codex 原生账本不可相加"],
    anthropic: ["Anthropic · T3 记录", "本机主代理 · 实例不代表计费账户"],
    google: ["Google 用量 · T3 记录到的", "按供给渠道统计，不按模型品牌归类"],
    all: ["跨供应商核对", "全机 T3 主代理 · 分别核对 OpenAI 与 Anthropic"],
    other: ["其他与未归属", "T3 主代理 · 其他渠道或缺少提供方标识"],
  };
  let bins = [], selected = -1, hourly = false, inspecting = false;
  let metric = "tokens", trendModel = "all", trendLabel = "全部模型", lastModelHtml = "";
  plot.setAttribute("aria-description", $("grain").title);

  function notice(message = "", tone = "") {
    const el = $("notice");
    el.textContent = message;
    el.hidden = !message;
    el.dataset.tone = tone;
  }

  function announce(id, message) {
    const region = $(id);
    if (region.textContent !== message) region.textContent = message;
  }

  function busy(value) {
    $("refresh").setAttribute("aria-disabled",String(value));
    $("refresh").setAttribute("aria-label", value ? "正在读取 T3 Code 记录" : "刷新 T3 Code 记录");
  }

  function showLegacyLimits() {
    clearTimeout(limitExpiryTimer);
    const now = Date.now();
    const history = limitsFailures >= 3;
    const text = limitsFailure ? `<p class="t3-limit-issue">${limitsFailure}${lastLimits ?
      " 保留上次读数（" + instant(lastLimits.generatedAt) + "）。" : ""}</p>` : "";
    const readings = $("limit-readings");
    const content = text + (lastLimits ? limitsMarkup(lastLimits,now,{retained:history}) : "");
    if (content && !sameMarkup(readings, content)) readings.innerHTML = content;
    if (!lastLimits || history) return;
    const deadline = Math.min(...(lastLimits.instances || []).flatMap(instance =>
      [Date.parse(instance.checkedAt) + 17*60000, ...(instance.windows || []).map(window => Date.parse(window.resetsAt))]
    ).filter(t => t > now));
    if (known(deadline)) limitExpiryTimer = setTimeout(showLegacyLimits,deadline - now);
  }

  async function refreshLimits() {
    clearTimeout(limitTimer);
    if (!active || document.hidden || supplier !== "google") return;
    const request = ++limitGeneration;
    const button = $("limit-refresh"), readings = $("limit-readings");
    // After hours in the background "明天" may be today. The answer can take a while.
    if (lastLimits) showLegacyLimits();
    button.setAttribute("aria-disabled","true");
    if (!lastLimits && !limitsFailure) readings.textContent = "正在读取 T3 额度缓存";
    try {
      const result = await api("/api/v1/t3/antigravity/limits");
      if (request !== limitGeneration) return;
      const status = {ready:"已读取",partial:"有旧窗或来源缺口",unavailable:"无可用读数",not_found:"未配置实例"}[result.state];
      if (!status || result.source !== "t3-provider-cache") throw Error("Unexpected limits response");
      lastLimits = keepLimits(result,lastLimits);
      shelf()?.put("t3-limits",lastLimits);
      limitsFailures = 0;
      limitsFailure = "";
      $("limits").dataset.state = result.state;
      showLegacyLimits();
      announce("limit-status","Antigravity 额度：" + status);
    } catch (error) {
      if (request !== limitGeneration) return;
      limitsFailures = error.status === 401 ? 3 : limitsFailures + 1;
      limitsFailure = error.status === 401 ? "请从系统托盘重新打开仪表盘。"
        : error.status === 503 ? "额度缓存读取失败（503），请刷新额度。" : "额度缓存读取失败，请刷新额度。";
      $("limits").dataset.state = "failed";
      showLegacyLimits();
      announce("limit-status","Antigravity：" + limitsFailure);
    } finally {
      if (request === limitGeneration) {
        button.setAttribute("aria-disabled","false");
        if (active && !document.hidden) limitTimer = setTimeout(refreshLimits,nextLook(limitsFailures));
      }
    }
  }

  // The service began anew, maybe for another account of Antigravity. The cache of T3 has the present one.
  function anew() {
    if (!lastLimits) return;
    lastLimits = {...lastLimits, unconfirmed:true};
    if (!active || supplier !== "google") return;
    showLegacyLimits();
    void refreshLimits();
  }

  // A figure has changed. What T3 answered stays as it is.
  function redrawLimits() {
    if (active && supplier === "google" && lastLimits) showLegacyLimits();
  }

  function selectBin(index, userAction = false) {
    if (!bins.length) return;
    plot.querySelector(".selected")?.classList.remove("selected");
    selected = Math.max(0, Math.min(bins.length - 1, index));
    const bin = bins[selected];
    plot.querySelectorAll(".t3-bar")[selected]?.classList.add("selected");
    const reading = bin.turns == null ? "无轮次记录" : metric === "turns" ? number(bin.turns) + " 轮"
      : bin.tokens == null ? "Token 未记录" : number(bin.tokens) + " Token";
    const note = metric === "tokens" && bin.turns != null ? `<span class="t3-reading-info"> · ${number(bin.turns)} 轮</span>` : "";
    const status = bin.turns == null ? "" : bin.tokens == null ? (metric === "turns" ? "Token 未记录" : "")
      : bin.status === "partial" ? "部分计量" : "完整计量";
    const interval = bucketLabel(bin);
    $("plot-detail").innerHTML = `<span class="t3-plot-date">${escape(interval)} 本地 · </span><strong class="t3-reading">${reading}</strong>${note}${status ? " · " + status : ""}`;
    $("previous").setAttribute("aria-disabled",String(selected === 0));
    $("next").setAttribute("aria-disabled",String(selected === bins.length-1));
    if (userAction) announce("plot-status",headings[supplier][0] + " · " + trendLabel + " · " + $("plot-detail").textContent);
    const tip = plot.querySelector(".t3-tooltip");
    tip.textContent = interval + " · " + reading;
    tip.style.setProperty("--at",100*(selected+.5)/bins.length + "%");
  }

  function updateTrendModels() {
    const options = new Map();
    for (const row of data.models || []) {
      const observed = row.modelStatus === "mixed" ? row.observedModels : row.modelStatus === "observed" && row.model ? [row.model] : [];
      for (const name of observed) options.set(JSON.stringify([row.provider, "observed", name, [name]]), name + " · " + channelName(row.provider));
    }
    if (trendModel !== "all" && !options.has(trendModel)) options.set(trendModel, trendLabel + "（此范围无记录）");
    const select = $("trend-model");
    const entries = [...options.entries()].sort((a, b) => a[1].localeCompare(b[1]));
    const markup = '<option value="all">全部模型</option>' + entries.map(([key, label]) => `<option value="${escape(key)}">${escape(label)}</option>`).join("");
    if (!sameMarkup(select, markup)) select.innerHTML = markup;
    select.value = trendModel; select.disabled = !options.size;
  }

  function renderActivity() {
    const previous = inspecting ? bins[selected]?.at : null;
    const rows = trendModel === "all" ? null : (data.models || []).filter(row => modelIdentity(row) === trendModel);
    const selectedModel = rows ? JSON.parse(trendModel) : null;
    const mixed = selectedModel ? data.models.filter(r => r.modelStatus === "mixed" && r.provider === selectedModel[0]
      && r.observedModels.includes(selectedModel[2])).reduce((sum, row) => sum + row.turns, 0) : 0;
    $("trend-scope").hidden = !mixed || !rows.length;
    $("trend-scope").textContent = mixed ? `另有 ${number(mixed)} 轮记录了多个模型标识，用量不拆分，未计入这条走势。` : "";
    $("trend-model").title = $("trend-model").selectedOptions[0]?.textContent || "";
    const missingTimeline = rows?.some(row => !Array.isArray(row.timeline));
    const points = rows ? rows.flatMap(row => row.timeline || []) : data.timeline;
    bins = missingTimeline ? [] : makeBins(data, points); hourly = data.bucketMinutes < 1440;
    $("grain").textContent = (hourly ? (bins[0]?.width > 3600000 ? "每 " + bins[0].width / 3600000 + " 小时" : "每小时") : bins[0]?.days > 1 ? "每 " + bins[0].days + " 天" : "每日") + " · 本地时间";
    plot.style.setProperty("--model-fill", selectedModel ? "var(--" + modelSeries(selectedModel[2]) + ")" : "var(--accent)");
    plot.setAttribute("aria-label", headings[supplier][0] + "，T3 主代理，" + trendLabel + "，" + (metric === "tokens" ? "已记录 Token" : "轮次") + "走势。左右方向键查看各时间段。");
    plot.dataset.metric = metric;
    $("previous").setAttribute("aria-disabled", "true");
    $("next").setAttribute("aria-disabled", "true");
    const key = $("plot-key"); key.hidden = !bins.length;
    plot.classList.toggle("empty", !bins.length);
    plot.tabIndex = bins.length ? 0 : -1;
    if (!bins.length) {
      plot.textContent = missingTimeline ? "此模型的轮次缺少时间分布。" : mixed ? `此标识只见于 ${number(mixed)} 轮含多个模型标识的记录，用量不拆分。`
        : rows ? "所选范围没有此模型的轮次记录。"
        : data.coverage.sourceStatus === "partial" ? "可读来源在此范围没有轮次记录" : "所选范围没有带日期的轮次记录";
      $("plot-axis").replaceChildren(); $("plot-detail").textContent = "";
      return;
    }
    const highest = Math.max(0, ...bins.map(b => b[metric] ?? 0)), base = 10 ** Math.floor(Math.log10(highest || 1));
    const tick = Math.max(1, base / 2), top = Math.ceil(highest / tick) * tick;
    const hasNumeric = bins.some(b => known(b[metric]));
    const scale = hasNumeric ? [top,top/2,0].filter((n,i,a)=>Number.isInteger(n) && a.indexOf(n) === i) : [];
    const unit = metric === "tokens" ? "Token" : "轮";
    plot.innerHTML = `<div class="t3-scale" aria-hidden="true">${scale.map(n=>`<span>${formatTokens(n)}${!n ? " " + unit : ""}</span>`).join("")}</div>
      <div class="t3-bars" aria-hidden="true">${bins.map(b => {
        const n = b[metric], quality = b.turns == null ? "gap" : n == null ? "missing" : metric === "tokens" && b.status === "partial" ? "partial" : "complete";
        const mark = n > 0 ? `<i class="t3-fill" style="height:${100 * n / top}%"></i>` : n === 0 ? '<b class="t3-zero"></b>' : quality === "missing" ? '<b class="t3-no-meter">×</b>' : "";
        return `<span class="t3-bar" data-start="${b.at}" data-quality="${quality}"${b.turns == null ? "" : " data-observed"}>${mark}</span>`;
      }).join("")}<div class="t3-tooltip" aria-hidden="true"></div></div>`;
    renderLabels();
    const marks = bins.some(b => b.turns == null) ? ["<span>空白：无轮次记录</span>"] : [];
    if (metric === "tokens") {
      if (bins.some(b => b.status === "partial" && known(b.tokens))) marks.push('<span><i class="t3-key-partial"></i>部分计量</span>');
      if (bins.some(b => b.tokens === 0)) marks.push('<span><i class="t3-key-zero"></i>已记录 0</span>');
      if (bins.some(b => b.turns != null && b.tokens == null)) marks.push('<span><i class="t3-key-missing">×</i>有轮次、Token 未记录</span>');
    }
    key.innerHTML = marks.join(""); key.hidden = !marks.length;
    const index = previous == null ? -1 : bins.findIndex(b => b.at === previous);
    const complete = bins.findLastIndex(b => b.turns != null && b.to - b.from === b.width);
    selectBin(index >= 0 ? index : complete >= 0 ? complete : bins.findLastIndex(b => b.turns != null));
  }

  function renderLabels() {
    if (!bins.length) return;
    const width = plot.querySelector(".t3-bars").clientWidth;
    const axis = $("plot-axis");
    const font = parseFloat(getComputedStyle(axis).fontSize);
    const daily = !hourly && width >= bins.length*font*3.4;
    axis.style.marginLeft = plot.querySelector(".t3-bars").offsetLeft + "px";
    axis.classList.toggle("daily",daily);
    const count = daily ? bins.length : Math.max(2,Math.min(bins.length+1,Math.floor(width/(font*10))));
    axis.innerHTML = Array.from({length:count},(_,i) => {
      const index = daily ? i : Math.round(i*bins.length/(count-1));
      const at = index === bins.length ? bins.at(-1).to : bins[index].from;
      const text = timestamp.format(new Date(at));
      return daily ? `<span>${text.split(" ")[0]}</span>`
        : `<span style="left:${index/bins.length*100}%">${text.slice(0,-3)}</span>`;
    }).join("");
  }
  new ResizeObserver(renderLabels).observe(plot);

  // The dates of the numbers. They say it when these are still the ones of the range before.
  function renderInterval(failed = false) {
    const other = data.range === range ? "" : (failed ? "刷新失败" : "正在更新") + " · 显示上一范围 · ";
    $("interval").textContent = other + periodText(data.startsAt, data.endsAt, data.timeZone, data.range);
  }

  function renderSummary() {
    const totals = data.totals, coverage = data.coverage;
    $("total").textContent = formatTokens(totals.totalTokens, "未记录");
    $("total").title = number(totals.totalTokens) + " Token";
    $("total").classList.toggle("unknown", !known(totals.totalTokens));
    $("total").classList.toggle("long", totals.totalTokens >= 1e10);
    const gap = totals.tokenStatus === "partial" ? "部分记录" : "";
    $("volume-status").textContent = totals.turns === 0
      ? (coverage.sourceStatus === "partial" ? "可读来源没有轮次，其他来源未读全" : "此时段无轮次记录")
      : !known(totals.totalTokens) ? "有轮次，计量未记录" : gap;
    $("volume-status").hidden = !$("volume-status").textContent;
    renderInterval();
    const hours = (Date.parse(data.endsAt) - Date.parse(data.startsAt)) / 3600000;
    const fields = [["输入", totals.inputTokens],["输出",totals.outputTokens]];
    if (hours > 0 && known(totals.totalTokens) && totals.turns > 0) {
      const rate = totals.totalTokens/hours;
      fields.push(["时段均速 · Token/时",rate]);
    }
    $("breakdown").innerHTML = fields.map(([name,n])=>
      `<div><dt>${name}</dt><dd title="${number(n)}">${n > 0 && n < .001 ? "&lt;0.001" : formatTokens(n,"未记录")}</dd></div>`).join("");
    $("turns").textContent = number(totals.turns) + " 轮";
    const groups = [["complete", "完整", coverage.completeTurns], ["partial", "部分", coverage.partialTurns], ["missing", "未记录", coverage.unavailableTurns]];
    $("coverage-bar").innerHTML = groups.filter(([, , n]) => n > 0)
      .map(([kind, , n]) => `<i class="${kind}" style="flex-grow:${n}"></i>`).join("");
    $("coverage").innerHTML = groups.map(([kind, label, n]) =>
      `<span><i class="${kind}" aria-hidden="true"></i>${label} <b>${number(n)}</b></span>`).join("");
    const proof = $("native-evidence"), modelProof = coverage.nativeModelRecoveredTurns, usageProof = coverage.nativeUsageRecoveredTurns;
    const proofLabels = [modelProof > 0 ? "模型 " + number(modelProof) + " 轮" : "", usageProof > 0 ? "用量 " + number(usageProof) + " 轮" : ""].filter(Boolean);
    proof.hidden = !proofLabels.length;
    proof.innerHTML = proofLabels.length ? "<strong>原生证据补全</strong><span>" + proofLabels.join(" · ") + "</span>"
      + (usageProof > 0 ? `<small>已含原生补读 ${number(coverage.nativeKnownTokensAdded)} Token，仅计单条响应等已核小计，不作独立重叠。</small>` : "") : "";
    updateTrendModels(); renderActivity();
  }

  function renderModels() {
    const selected = (data.models || []).filter(row => provider === "all" || row.provider === provider);
    const rows = grouping === "instance" ? selected : byModel(selected);
    const list = $("model-list");
    const opened = new Set([...list.querySelectorAll("details[open]")].map(d => d.dataset.modelKey));
    const focused = list.contains(document.activeElement) && document.activeElement.closest("details")?.dataset.modelKey;
    rows.sort((a, b) => (b.totalTokens ?? -1) - (a.totalTokens ?? -1) || b.turns - a.turns
      || String(a.model || "").localeCompare(String(b.model || "")));
    $("model-count").textContent = number(rows.length) + (grouping === "instance" ? " 组实例记录" : " 组模型记录");
    const metered = rows.filter(row=>known(row.totalTokens));
    const subtotal = metered.length ? number(metered.reduce((sum,row)=>sum+row.totalTokens,0)) + " Token" : "没有已计量记录";
    const google = supplier === "google";
    const scope = google ? "T3 主代理" : provider === "all" ? "全部渠道" : channelName(provider) + "（仅本表）";
    $("model-scope").textContent = `${ranges[data.range]} · ${scope} · 按已记录 Token 排序 · ${subtotal}。实例不代表计费账户。`;
    // The cards count 48 hours of every record. Only the same 48 hours of the same model stand beside that.
    const named = row => row.modelStatus === "mixed" ? null : row.modelStatus === "observed" && row.model || "";
    const same = google && cards && grouping === "model" && provider === "all" && data.range === "48h"
      && Math.abs(Date.parse(data.endsAt) - Date.parse(cards.asOf)) < 10 * 60000;
    const beside = row => {
      const id = named(row), all = same && id !== null && rows.filter(other => named(other) === id).length === 1
        ? cards.models.find(([model]) => model === id)?.[1] : null;
      if (!known(all) || !known(row.totalTokens)) return "";
      const [total, own] = [all, row.totalTokens].map(n => formatTokens(n));
      // Two counts, not a whole and its part: a turn counts here when it ends, and above with the time of each call.
      return total === own && id !== looked ? "" : `上方合计 ${total} · T3 主代理记录 ${own}`;
    };
    const html = rows.length ? rows.map(row => modelHtml(row, beside(row), google && looked !== null && named(row) === looked)).join("")
      : '<p class="t3-empty-models">所选范围没有模型活动记录。</p>';
    if (html === lastModelHtml) return;
    list.innerHTML = lastModelHtml = html;
    for (const row of list.querySelectorAll("details")) {
      row.open = opened.has(row.dataset.modelKey);
      if (focused && focused === row.dataset.modelKey) row.querySelector("summary").focus({ preventScroll: true });
    }
    if (focused && !list.contains(document.activeElement)) $("model-title").focus({preventScroll:true});
  }

  function group(next) {
    grouping = next;
    for (const b of root.querySelectorAll("[data-t3-group]")) b.setAttribute("aria-pressed", String(b.dataset.t3Group === next));
  }

  function updateFilter() {
    const ids = [...new Set((data.models || []).map(row => row.provider))].sort((a, b) => providerName(a).localeCompare(providerName(b)));
    const select = $("provider-filter");
    if (!ids.includes(provider)) provider = "all";
    const markup = '<option value="all">全部渠道</option>' + ids.map(id => `<option value="${escape(id)}">${escape(providerName(id))}</option>`).join("");
    if (!sameMarkup(select, markup)) select.innerHTML = markup;
    select.value = provider; select.disabled = !ids.length;
    renderModels();
  }

  function renderSources(snapshot) {
    const rows = snapshot.sources || [];
    sources.hidden = false;
    if (!rows.length) {
      $("source-summary").textContent = "暂无记录";
      $("source-list").textContent = "所选时段没有来源明细。";
      return;
    }
    const count = rows.filter(s => s.state === "ready" || s.state === "empty").length;
    $("source-summary").textContent = `${count} / ${rows.length} 个来源可读  ·  ${clock(snapshot.generatedAt)} 读取`;
    $("source-list").innerHTML = rows.map(s => {
      const instances = (s.instances || []).map(i => {
        const name = providerName(i.provider) + (i.instanceId && i.instanceId !== i.provider ? " · " + i.instanceId : "");
        return name + (i.enabled == null ? "（历史实例）" : i.enabled === false ? "（停用）" : "");
      });
      return `<div class="t3-source-row"><strong>${escape(s.name)}</strong><span>${escape(sourceStates[s.state] || "状态未知")}</span>
        ${s.version ? `<small>版本 ${escape(s.version)}</small>` : ""}
        ${s.error && (s.state === "ready" || s.state === "empty") ? "<small>实例配置未能读取</small>" : ""}
        ${instances.length ? `<small>实例：${escape(instances.join("、"))}</small>` : ""}</div>`;
    }).join("");
  }

  function unavailable(message) {
    const freshness = document.querySelector("#provider-freshness");
    if (!["unavailable","not_found"].includes(root.dataset.state)) root.dataset.state = "failed";
    announce("usage-status",headings[supplier][0] + " · " + ranges[range] + "：" + message);
    if (!data) {
      $("overlap").textContent = "本次未能读取来源，无法核对这一时段。";
      if (!$("source-list").childElementCount) {
        $("source-summary").textContent = "未能读取本机来源";
        $("source-list").textContent = message;
      }
    }
    if (data) {
      renderInterval(true);
      freshness.textContent = "上次 " + clock(data.generatedAt);
      notice(message + " 仍显示" + ranges[data.range] + " · 上次成功 " + instant(data.generatedAt) + "。可刷新用量重试。", "warning");
    } else {
      freshness.textContent = "读取失败";
      notice(message + " 请检查本机来源后重试。", "warning");
      $("total").textContent = "未读取";
      $("grain").textContent = ranges[range];
      $("grain-note").textContent = "请刷新 T3 用量重试。";
      $("plot").textContent = message;
      plot.setAttribute("aria-label",message);
      $("model-list").textContent = "未读取到模型与用量。";
      summary.hidden = ledger.hidden = false;
    }
  }

  function render(snapshot) {
    root.dataset.state = snapshot.state;
    renderSources(snapshot);
    if (!["ready", "partial"].includes(snapshot.state)) {
      unavailable(snapshot.state === "not_found" ? "未找到本机 T3 Code 记录。" : "T3 Code 来源读取失败。");
      return;
    }
    data = snapshot;
    const nativeSource = { openai: "codex", anthropic: "claude", all: "t3" }[supplier];
    if (nativeSource) {
      $("overlap").innerHTML = overlapMarkup(data,true);
      $("gaps").textContent = sourceCoverage(data.coverage,nativeSource);
    } else if (supplier === "other") {
      $("overlap").textContent = "未识别计费账户与额度池，不能核对原生重叠或换算可用 Token。";
    }
    $("grain-note").textContent = data.timeZone === localZone()
      ? "日界按 " + data.timeZone + " 当地零点，时刻按本地时间显示。"
      : "按本地时间显示；服务分桶日界：" + (data.timeZone || "UTC（旧版服务）") + "。";
    document.querySelector("#provider-freshness").textContent = "用量 " + clock(data.generatedAt).split(" ").at(-1);
    root.dataset.range = data.range;
    summary.hidden = ledger.hidden = false;
    const notes = [];
    const failed = (data.sources || []).filter(s => s.state === "unreadable" || s.state === "unsupported_schema");
    if (failed.length) notes.push(failed.map(s => s.name + "：" + sourceStates[s.state]).join("；") + "。下方只统计可读来源。");
    else if (data.coverage.sourceStatus === "partial") {
      const missing = (data.sources || []).filter(s => s.state === "missing").map(s => s.name);
      if (missing.length) notes.push("未找到 " + missing.join("、") + " 的本机记录，下方只统计可读来源。");
    }
    if (data.coverage.undatedTurns > 0) notes.push(`另有 ${number(data.coverage.undatedTurns)} 轮缺少日期，未计入统计。`);
    notice(notes.join(" "), failed.length || data.coverage.undatedTurns ? "warning" : "");
    renderSummary(); updateFilter();
    announce("usage-status",headings[supplier][0] + " · " + ranges[range] + "：" + (notes.length ? "部分来源缺失" : $("volume-status").textContent || "已读取"));
  }

  async function refreshUsage() {
    clearTimeout(timer);
    if (!active || document.hidden) return;
    const request = ++generation, identity = usageIdentity(), asked = {supplier,range};
    if (!data && !root.dataset.state) announce("usage-status",headings[supplier][0] + " · 正在读取" + ranges[range] + "的 T3 Code 记录");
    busy(true);
    try {
      const result = await api("/api/v1/t3/overview?" + new URLSearchParams({range, tz:localZone(), supplier}));
      // One that comes after the page was left is what the next look begins with.
      if (counted(result) && (result.supplier ?? "all") === asked.supplier && result.range === asked.range) keepUsage(identity,result);
      if (request !== generation) return;
      usageFailures = 0;
      if ((result.supplier ?? "all") !== supplier || result.range !== range) {
        unavailable("返回的供应商或时段与选择不一致。");
        return;
      }
      render(result);
    } catch (error) {
      if (request !== generation) return;
      usageFailures++;
      unavailable(error.status === 401 ? "请从系统托盘重新打开仪表盘。"
        : error.status === 503 ? "T3 用量读取失败（503）。" : "未能刷新 T3 Code 记录。");
    } finally {
      if (request === generation) {
        busy(false);
        if (active && !document.hidden) timer = setTimeout(refreshUsage, nextLook(usageFailures));
      }
    }
  }

  function adoptUsageSelection() {
    ++generation;
    for (const button of root.querySelectorAll("[data-t3-range]"))
      button.setAttribute("aria-pressed", String(button.dataset.t3Range === range));
    const snapshot = usageSnapshots.get(usageIdentity()) ?? keptUsage(usageIdentity());
    // The numbers of the last range stay, under its own name, until the chosen one has been read.
    if (!snapshot && data && (data.supplier ?? "all") === supplier) {
      renderInterval();
      document.querySelector("#provider-freshness").textContent = "读取中";
      announce("usage-status",headings[supplier][0] + " · 正在读取 " + ranges[range] + "…");
      return;
    }
    inspecting = false;
    selected = -1;
    bins = [];
    $("plot-status").textContent = $("gaps").textContent = $("overlap").textContent = "";
    if (snapshot) try {
      render(snapshot);
      document.querySelector("#provider-freshness").textContent = "上次 " + clock(snapshot.generatedAt);
      return;
    } catch { /* Another version of this page left it. The page starts without it. */ }

    data = null;
    lastModelHtml = "";
    root.dataset.state = "loading";
    delete root.dataset.range;
    const loading = "正在读取 " + ranges[range] + "…";
    for (const id of ["turns","coverage","coverage-bar","native-evidence","trend-scope","plot-axis",
      "plot-detail","model-count","model-scope","plot-key","volume-status","interval","breakdown",
      "grain-note"]) $(id).textContent = "";
    $("total").removeAttribute("title");
    $("total").classList.add("unknown");
    $("total").classList.remove("long");
    $("total").textContent = $("model-list").textContent = plot.textContent = loading;
    $("grain").textContent = ranges[range];
    plot.setAttribute("aria-label", loading);
    plot.classList.add("empty");
    plot.tabIndex = -1;
    for (const id of ["previous","next"]) $(id).setAttribute("aria-disabled","true");
    $("trend-model").title = trendLabel;
    $("trend-model").replaceChildren(new Option(trendLabel,trendModel));
    $("provider-filter").replaceChildren(new Option("全部渠道","all"));
    $("trend-model").disabled = $("provider-filter").disabled = true;
    $("source-summary").textContent = "正在读取本机来源";
    $("source-list").textContent = loading;
    summary.hidden = ledger.hidden = sources.hidden = false;
    document.querySelector("#provider-freshness").textContent = "读取中";
    notice();
    announce("usage-status",headings[supplier][0] + " · " + loading);
  }

  function refresh() {
    void refreshLimits();
    return refreshUsage();
  }

  function setActive(value, scope) {
    root.hidden = !value;
    handoff = !value && active && scope === "anthropic" && ["all","anthropic"].includes(supplier)
      && range !== "all" && data?.range === range && data.timeZone === localZone() && data.endsAt
      && ["ready","partial"].includes(root.dataset.state) ? {tz:data.timeZone,range,overlapTo:data.endsAt} : null;
    clearTimeout(limitTimer);
    clearTimeout(limitExpiryTimer);
    ++limitGeneration;
    if (!value) {
      active = false;
      clearTimeout(timer);
      ++generation;
      busy(false);
      return;
    }
    if (!active || supplier !== scope) {
      supplier = root.dataset.supplier = scope;
      range = selectedRanges.get(scope) ?? (scope === "google" ? "48h" : "7d");
      provider = trendModel = "all";
      trendLabel = "全部模型";
      looked = null;
      $("model-title").textContent = "模型明细" + (scope === "google" ? " · 仅 T3 主代理" : "");
      $("token-title").textContent = scope === "google" ? "其中 T3 主对话" : "已记录 Token";
      $("title").textContent = headings[scope][0];
      $("subtitle").textContent = headings[scope][1];
      $("accounting").hidden = scope === "google";
      $("check-link").hidden = scope === "google" || scope === "other";
      $("limits").hidden = scope !== "google";
      if (scope === "google" && !lastLimits) {
        const last = shelf()?.last("t3-limits");
        if (last?.data?.source === "t3-provider-cache") lastLimits = last.current ? last.data : {...last.data, unconfirmed:true};
      }
      if (scope === "google" && !lastLimits) {
        $("limit-readings").textContent = "正在读取 T3 额度缓存";
        announce("limit-status","Antigravity：正在读取本机缓存");
      }
      adoptUsageSelection();
    }
    active = true;
    if (supplier === "google" && lastLimits) try { showLegacyLimits(); }
    catch {
      // Another version of this page left them.
      lastLimits = null;
      $("limit-readings").textContent = "正在读取 T3 额度缓存";
    }
    void refresh();
  }

  // The cards of the Google page say what they count, and which of them was clicked.
  document.addEventListener?.("tokenscope:google-models", ({ detail }) => {
    // The same numbers of another time may no longer stand beside those of the table.
    cards = detail;
    if (active && supplier === "google" && data) renderModels();
  });
  document.addEventListener?.("tokenscope:google-model", ({ detail }) => {
    if (!active || supplier !== "google") return;
    looked = detail.model;
    provider = "all";
    group("model");
    // The cards count 48 hours. The range that was chosen here comes back with the next look at the page.
    if (range !== "48h") {
      range = "48h";
      adoptUsageSelection();
      void refreshUsage();
    }
    if (data) updateFilter();
  });
  root.querySelector(".t3-ranges").addEventListener("click", event => {
    const next = event.target.closest("[data-t3-range]")?.dataset.t3Range;
    if (!next || next === range) return;
    range = next;
    selectedRanges.set(supplier,range);
    adoptUsageSelection();
    void refreshUsage();
  });
  $("refresh").addEventListener("click", () => {
    if ($("refresh").getAttribute("aria-disabled") !== "true") void refreshUsage();
  });
  $("limit-refresh").addEventListener("click", () => {
    if ($("limit-refresh").getAttribute("aria-disabled") !== "true") void refreshLimits();
  });
  root.querySelector(".t3-links").addEventListener("click", event => {
    const link = event.target.closest("a");
    if (!link) return;
    event.preventDefault();
    const target = root.querySelector(link.hash);
    target.focus({preventScroll:true});
    target.scrollIntoView({block:"start"});
  });
  $("trend-model").addEventListener("change", event => {
    trendModel = event.target.value; trendLabel = sourceText(event.target.selectedOptions[0]).replace(/（此范围无记录）$/, "");
    inspecting = false; if (data) renderActivity();
  });
  root.querySelector(".t3-metric").addEventListener("click", event => {
    const next = event.target.closest("[data-t3-metric]")?.dataset.t3Metric;
    if (!next || next === metric) return;
    metric = next;
    for (const b of root.querySelectorAll("[data-t3-metric]")) b.setAttribute("aria-pressed", String(b.dataset.t3Metric === metric));
    if (data) renderActivity();
  });
  $("provider-filter").addEventListener("change", e => { provider = e.target.value; if (data) renderModels(); });
  ledger.querySelector(".t3-grouping").addEventListener("click", event => {
    const next = event.target.closest("[data-t3-group]")?.dataset.t3Group;
    if (!next || next === grouping) return;
    group(next);
    if (data) renderModels();
  });
  const inspectPoint = event => {
    // Touch scroll cancels the gesture. Only a completed tap selects a bin.
    if (event.pointerType === "touch" ? event.type !== "pointerup" : event.type === "pointerup") return;
    const bounds = plot.querySelector(".t3-bars")?.getBoundingClientRect();
    if (bounds && event.clientX >= bounds.left && event.clientX <= bounds.right
        && event.clientY >= bounds.top && event.clientY <= bounds.bottom) {
      inspecting = true;
      selectBin(Math.floor((event.clientX - bounds.left) / bounds.width * bins.length), event.type !== "pointermove");
    }
  };
  plot.addEventListener("pointerdown", inspectPoint);
  plot.addEventListener("pointermove", inspectPoint);
  plot.addEventListener("pointerup", inspectPoint);
  for (const [id,delta] of [["previous",-1],["next",1]]) {
    $(id).addEventListener("click", () => {
      if ($(id).getAttribute("aria-disabled") === "true") return;
      inspecting = true; selectBin(selected + delta,true);
    });
  }
  plot.addEventListener("keydown", event => {
    if (!bins.length || !["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) return;
    event.preventDefault(); inspecting = true;
    selectBin(event.key === "Home" ? 0 : event.key === "End" ? bins.length - 1 : selected + (event.key === "ArrowRight" ? 1 : -1), true);
  });
  // A hand-off to the native overview can pin its first comparison to this
  // exact right edge. Subsequent reads should carry the range, not freeze it.
  function claudeOverlapParams() {
    const params = handoff || {tz:localZone(),range:"7d"};
    handoff = null;
    return params;
  }
  return { setActive, refresh, anew, redrawLimits, claudeOverlapParams };
}


export const windowLabel = seconds => limitTime(known(seconds) ? seconds / 60 : null);

const glanceReasons = new Map(Object.entries({
  pool_unavailable:"必要池缺失或失效",
  ag_names_unjoined:"Google 组名与池名尚未与观测包对齐",
  collector_lag:"采集未追平，已显示部分为已核值",
  missing:"未找到该账户", ambiguous:"账户匹配有歧义",
  missing_account:"未找到该账户的别名", ambiguous_account:"账户别名有歧义", key_collision:"账户短键碰撞",
  stale:"读数已过有效期", expired:"读数已过有效期", reset_pending:"已过重置时刻",
  disconnected:"本机服务未响应或鉴权失败", no_valid_until:"来源未给当前余量有效期",
  conflict:"同刻读数冲突，不取任一值", unavailable:"来源不可用",
  no_cache:"本机未找到 T3 额度缓存", no_history:"尚无历史观测", no_reset:"来源未给重置时刻",
  no_proven_binding:"额度组与模型无已证对应", no_scale:"无绝对容量刻度",
  missing_subscription_weights:"缺订阅扣量权重", unproven_transition:"同池闭合跳变未证实",
  reset_unconfirmed:"重置时刻变了，等下一条读数核对", reset_unexplained:"重置时刻变了但不像刚重置，还在核对",
  conflicts_with_other_account:"重置时刻与另一账户相同，没有采用",
  plan_unverified:"套餐或档位未核实", unverified:"账户或组织未核实", unconfirmed:"正在确认账户",
  invalid_window:"读数不在本轮内", unknown_state:"未报告是否生效",
  unsplit_write:"存在未分 TTL 的缓存写入", ledger_unavailable:"该账户的原生账本不可读",
  no_coverage:"该时段未获完整记录", partial:"部分记录", coverage_unknown:"来源覆盖未核实",
  t3_coverage_unknown:"T3 来源覆盖未核实", unmetered:"有轮次未报告完整计量",
  history_truncated:"只显示最新 2,000 条观测", missing_percent:"未报告百分比",
  inactive:"该池未生效", gap:"观测中断", reset_changed:"重置时刻变更，分段",
  reset:"到达重置边界", rise:"已用上升", flat:"持平", fall_unverified:"回落未核实",
  request_failed:"本机服务刷新失败", timeout:"本机服务读取超时", overflow:"超出精确计数范围",
  schema:"接口版本不符，保留上次有效记录",
  same_seq_mismatch:"同序内容不一致，保留上次有效记录",
}));

// Only an explicit zero from a verified, active Claude snapshot can
// have a current percentage before the first charge sets the clock.
export function idleClaudeSnapshot(p) {
  return p.state === "no_reset" && p.capacityState === "active" && p.source === "claude_config_cache"
    && (p.limitScope === "five_hour" || p.limitScope === "weekly_all")
    && p.isActive === true && p.resetsAt === null && p.percent === 0 && p.usedPercent === 0 && p.remainingPercent === 100;
}

export function idleClaudeWindow(row, now) {
  const scope = row.pool?.scope ?? row.scope;
  const observed = Date.parse(row.observedAt);
  return row.state === "active" && (scope === "five_hour" || scope === "weekly_all")
    && row.resetAt === null && row.usedPercent === 0 && row.remainingPercent === 100
    && observed <= now && now - observed < 15 * 60000;
}

export function glanceReason(code) {
  if (!code) return "来源未给出读数";
  if (code.startsWith("endpoint_missing:")) return "本机服务未提供 " + code.slice("endpoint_missing:".length);
  return glanceReasons.get(code) || "服务返回了未约定的原因（" + code + "），请检查接口版本";
}

export const glanceAmount = (value, reason) => known(value) ?
  `<strong aria-label="${number(value)} Token">${formatTokens(value)}</strong>` :
  `<span class="glance-gap">${escape(reason)}</span>`;
export const glanceTime = instant;
export const glancePercent = value => known(value) ? formatPercent(value) : "未报告比例";

export function glanceEntries(store, route, canonicalTz, provider) {
  return store.query({ ns: { route, canonicalTz }, provider })
    .filter(entry => entry.key.provider === provider && entry.key.route === route && entry.key.canonicalTz === canonicalTz);
}

export function glanceRouteGap(store, path, pending) {
  const route = path.split("?")[0];
  const header = store.header?.(route), outcome = store.outcome?.(route);
  const code = header?.reasons?.[0] || outcome?.reason;
  return code ? glanceReason(code) : pending;
}

export function glanceBalance(shell, entry, point, lastPoint, reason) {
  const value = point?.remainingPercent;
  const withdrawn = entry?.withdrawalReason;
  const ring = shell.ring({remainingPercent: known(value) && !withdrawn ? value : null,
    state: withdrawn ? "withdrawn" : known(value) ? "live" : "gap", size: "compact"});
  const at = point?.checkedAt ?? point?.observedAt;
  const historyAt = lastPoint?.checkedAt ?? lastPoint?.observedAt;
  const history = historyAt && known(lastPoint.remainingPercent)
    ? `<small>${instant(historyAt)} 读数 · 当时余 ${glancePercent(lastPoint.remainingPercent)}</small>` : "";
  return `<span class="glance-meter">${ring}<span>${withdrawn ?
    `<span class="glance-gap">当前余量已撤 · ${escape(glanceReason(withdrawn))}</span>${history}` :
    known(value) ? `<strong>${glancePercent(value)}</strong>${point.resetAt ?
      `<small>重置 ${instant(point.resetAt)}</small>` : "<small>未给重置</small>"}<small>观测 ${instant(at)}</small>` :
      `<span class="glance-gap">${escape(glanceReason(reason))}</span>${history}`}
  </span></span>`;
}

const slotMarkup = new WeakMap();
function snapshotNotice(entries) {
  // The store may expose the saved fence itself until the first live handshake.
  const saved = entries.find(entry => entry.provenance === "persisted");
  return saved ? "上次打开 " + clock(saved.receivedAt).split(" ").at(-1) + " 的快照 · 正在刷新" : "";
}
export function writeGlanceSlot(slot, selector, html, entries = []) {
  const notice = snapshotNotice(entries);
  if (notice) html += `<small class="supplier-snapshot">${notice}</small>`;
  const target = slot.querySelector(selector);
  const changed = target && slotMarkup.get(target) !== html;
  if (changed) {
    target.innerHTML = html;
    slotMarkup.set(target, html);
  }
  slot.dataset.renderKey = JSON.stringify([...new Set(entries.map(entry => entry.key.id))]);
  slot.removeAttribute("aria-busy");
  return changed;
}

// Readings stay outside the SVG, including null readings, real zeros, and reset edges.
// A single set of listeners survives changes of model, account, and packet.
export function createSupplierPlot(slot, shell = {}) {
  const plot = slot.querySelector(".glance-plot");
  const band = slot.querySelector(".plot-readout"), legend = slot.querySelector(".chart-legend");
  const caption = slot.querySelector(".glance-caption");
  const clipId = "plot-clip-" + slot.id;
  let points = [], selection = -1, pinned = false, signature = "", from, to;
  let context = "", summaryText = sourceText(caption);
  let width, height, left, right, current;
  function updateBand() {
    const point = points[selection];
    caption.hidden = Boolean(point);
    band.hidden = !point;
    caption.textContent = summaryText;
    band.textContent = point?.reading ?? "";
  }
  updateBand();
  function restore() {
    selection = -1; pinned = false;
    plot.querySelector(".glance-guide")?.setAttribute("opacity", "0");
    updateBand();
  }
  function inspect(index) {
    if (!points.length) return;
    selection = Math.max(0, Math.min(index, points.length - 1));
    const point = points[selection];
    updateBand();

    const guide = plot.querySelector(".glance-guide");
    if (guide) {
      const x = xFor(point.at);
      guide.setAttribute("x1", x);
      guide.setAttribute("x2", x);
      guide.setAttribute("opacity", "1");
    }
  }
  const xFor = at => left + (Math.max(from, Math.min(to, at)) - from) * (right - left) / (to - from);
  function nearest(event) {
    const bounds = plot.querySelector("svg")?.getBoundingClientRect();
    if (!bounds?.width || !points.length) return -1;
    const px = (event.clientX - bounds.left) * width / bounds.width;
    const target = from + (px - left) / (right - left) * (to - from);
    let lo = 0, hi = points.length - 1;
    while (lo < hi) {
      const mid = Math.floor((lo + hi) / 2);
      if (points[mid].at < target) lo = mid + 1;
      else hi = mid;
    }
    return lo > 0 && target - points[lo - 1].at < points[lo].at - target ? lo - 1 : lo;
  }
  const handlers = {
    pointermove: event => { if (!pinned && event.pointerType !== "touch") inspect(nearest(event)); },
    pointerleave: () => { if (!pinned && plot.ownerDocument.activeElement !== plot) restore(); },
    click: event => { if (points.length) { inspect(nearest(event)); pinned = true; } },
    focus: () => { if (selection < 0) inspect(points.length - 1); },
    blur: () => { if (!pinned) restore(); },
    keydown: event => {
      if (event.key === "Escape") { restore(); return; }
      const step = {ArrowLeft:-1, ArrowRight:1, PageUp:-10, PageDown:10}[event.key];
      const index = event.key === "Home" ? 0 : event.key === "End" ? points.length - 1 :
        step == null ? null : Math.max(0, selection) + step;
      if (event.key === "Enter" || event.key === " ") {
        if (selection < 0) inspect(points.length - 1);
        pinned = !pinned;
        event.preventDefault(); return;
      }
      if (index === null) return;
      event.preventDefault(); inspect(index);
    },
  };
  for (const [type, fn] of Object.entries(handlers)) plot.addEventListener(type, fn);
  function draw(input) {
    current = input;
    const {series = [], start, end, summary = "", units, mode = "line", labels = "", entries = [], identity = ""} = input;
    const rect = plot.getBoundingClientRect?.();
    const box = rect?.width && rect.height ? rect : shell.slotBox?.(slot.dataset.slot);
    width = Math.round(box?.width || 560);
    height = Math.round(box?.height || 170);
    const notice = snapshotNotice(entries);
    const next = JSON.stringify([series, start, end, summary, units, mode, labels, identity, notice, `${width}x${height}`]);
    slot.dataset.renderKey = JSON.stringify(entries.map(entry => entry.key.id));
    slot.removeAttribute("aria-busy");
    if (signature === next) return;
    const previous = context === identity && points[selection];
    const wasPinned = previous && pinned;
    signature = next; context = identity;
    summaryText = summary;
    restore();
    legend.textContent = [labels, notice].filter(Boolean).join(" · ");
    points = series.flatMap(line => line.points).filter(point => known(point.at)).sort((a,b) => a.at - b.at);
    if (!points.length) {
      plot.textContent = summary.includes("正在读取") ? "正在读取…" : "没有可绘制的记录";
      return;
    }
    from = known(start) ? start : points[0].at;
    to = known(end) && end > from ? end : Math.max(from + 1, points.at(-1).at);
    const maximum = units === "%" ? 100 : points.reduce((max, point) => Math.max(max, point.value ?? 0), 1);
    const ticks = mode !== "line" ? [] : [0, maximum / 2, maximum].map(value =>
      ({value, label:units === "%" ? value + "%" : formatTokens(value)}));
    const maxLabelChars = Math.max(0, ...ticks.map(tick => tick.label.length));
    left = Math.max(48, Math.ceil(maxLabelChars * 7.6) + 14);
    right = width - 12;
    const top = mode === "hours" ? 26 : 12, bottom = height - 25;
    const yFor = value => bottom - value * (bottom - top) / maximum;
    const grid = ticks.map(({value,label}) => {
      const y = yFor(value);
      return `<path class="glance-gridline" d="M${left} ${y}H${right}"/><text x="${left - 8}" y="${y + 4}" text-anchor="end">${label}</text>`;
    }).join("");
    const axes = [0, .5, 1].map(f => `<text x="${xFor(from + (to - from) * f)}" y="${height - 6}"
      text-anchor="${f === 0 ? "start" : f === 1 ? "end" : "middle"}">${clock(new Date(from + (to - from) * f)).split(" ").at(-1)}</text>`).join("");
    const strokes = series.map(({points, dash}, i) => {
      let open = false, path = "";
      const dots = [];
      for (const [index,point] of points.entries()) {
        if (!known(point.at) || !known(point.value)) { open = false; continue; }
        const x = xFor(point.at);
        if (mode === "hours") {
          path += `M${x},${top + (bottom - top) * (i + 1) / (series.length + 1)}H${xFor(point.to)}`;
        } else if (mode === "line") {
          const y = yFor(point.value);
          const startSegment = !open || point.cut;
          path += `${startSegment ? "M" : "L"}${x},${y} `;
          const after = points[index + 1];
          if (points.length <= 80 || (startSegment && (!known(after?.at) || !known(after.value) || after.cut)))
            dots.push(`<circle cx="${x}" cy="${y}" r="2.2"/>`);
          open = true;
        }
      }
      return `<g class="supplier-plot-series" data-series="${i % 4}"><path class="glance-data-line" d="${path}"
        ${dash ? `stroke-dasharray="${dash}"` : ""}/>${dots.join("")}</g>`;
    }).join("");
    plot.innerHTML = `<svg viewBox="0 0 ${width} ${height}" preserveAspectRatio="xMidYMid meet" aria-hidden="true" data-plot-mode="${mode}">
      <defs><clipPath id="${clipId}"><rect x="${left - 3}" y="${top - 3}" width="${right - left + 6}" height="${bottom - top + 6}"/></clipPath></defs>
      ${grid}${axes}<g clip-path="url(#${clipId})">${strokes}</g>
      <line class="glance-guide" y1="${top}" y2="${bottom}" opacity="0"/></svg>`;
    if (previous && (wasPinned || plot.ownerDocument.activeElement === plot)) {
      const match = points.findIndex(point => point.at === previous.at && point.series === previous.series);
      if (match >= 0) { inspect(match); pinned = wasPinned; }
    }
  }
  const observer = typeof ResizeObserver === "undefined" ? null : new ResizeObserver(([entry]) => {
    const w = Math.round(entry.contentRect.width), h = Math.round(entry.contentRect.height);
    if (current && w && h && (w !== width || h !== height)) draw(current);
  });
  observer?.observe(plot);
  return { draw, destroy: () => {
    observer?.disconnect();
    current = null;
    restore();
    for (const [type, fn] of Object.entries(handlers)) plot.removeEventListener(type, fn);
  } };
}

const observationPath = "/api/v1/t3/antigravity/observations";
const overviewPaths = ["/api/v1/overview/bootstrap", "/api/v1/overview/snapshot"];
function projectedGoogleHistory(entries, pools, format) {
  return entries.map(({value:line, fence},i) => {
    const match = pools.find(entry => fence && entry.fence?.bootId === fence.bootId &&
      entry.fence.scopeEpoch === fence.scopeEpoch && entry.value.instanceKey === line.scopeKey &&
      entry.value.poolKey === line.poolKey);
    const label = match ? observationLabel(match.value) + " · " + (format.windowLabel || windowLabel)(match.value.windowSeconds)
      : glanceReason("ag_names_unjoined");
    const series = JSON.stringify([line.scopeKey,line.poolKey]);
    return {label, unjoined:!match, dash:plotDashes[i % plotDashes.length], points:line.points.map((point,j) => ({
      at:Date.parse(point.at), series, cut:Boolean(point.gap) || j > 0 && point.resetAt !== line.points[j-1].resetAt,
      value:known(point.usedPercent) ? 100 - point.usedPercent : null,
      reading:`${instant(point.at)} · ${label} · ${known(point.usedPercent) ?
        "余 " + glancePercent(100 - point.usedPercent) : glanceReason(point.gap || "no_history")}${point.resetAt ?
        " · 重置 " + instant(point.resetAt) : ""}${point.gap && known(point.usedPercent) ?
        " · " + glanceReason(point.gap) : ""}`,
    }))};
  });
}
const periodLabels = {today:"今日",yesterday:"昨日","7d":"近 7 天","30d":"近 30 天",all:"全部历史"};
const plotDashes = ["", "6 4", "2 4", "8 3 2 3"];

function observationLabel(pool) {
  return pool.groupName ?? pool.poolName;
}

function googleWindows(entries, histories, shell, format) {
  const observed = new Map(histories.map(({value}) =>
    [JSON.stringify([value.instanceKey,value.poolKey]), value.history.at(-1)]));
  const instances = new Map();
  return entries.map(entry => {
    const pool = entry.value;
    if (!instances.has(pool.instanceKey)) instances.set(pool.instanceKey, instances.size + 1);
    const label = `实例 ${instances.get(pool.instanceKey)} · ${observationLabel(pool)}`;
    const last = entry.historicalReading?.value?.current ?? observed.get(JSON.stringify([pool.instanceKey,pool.poolKey])) ?? null;
    const reason = pool.reasons.find(code => !["no_proven_binding","no_scale"].includes(code))
      || pool.instanceReasons?.[0] || "unavailable";
    return { label, entry,
      html: `<div class="gg-window"><b>${escape(label)}</b><span>${escape((format.windowLabel || windowLabel)(pool.windowSeconds))}</span>
        ${glanceBalance(shell, entry, pool.current, last, reason)}</div>` };
  });
}

function googleObservationSeries(history, format) {
  return history.map(({value:pool}, i) => {
    const label = `${observationLabel(pool)} · ${(format.windowLabel || windowLabel)(pool.windowSeconds)}`;
    const transitions = new Map(pool.transitions.map(edge => [edge.to, edge]));
    return { label, dash: plotDashes[i % plotDashes.length], points: pool.history.map(point => {
      const edge = transitions.get(point.checkedAt);
      const reason = edge ? glanceReason(edge.kind) + (known(edge.deltaPoints) ?
        " · 已用变化 " + number(edge.deltaPoints) + " 个百分点" : "") : "";
      const value = point.remainingPercent;
      return { at: Date.parse(point.checkedAt), series: JSON.stringify([pool.instanceKey,pool.poolKey]), value,
        cut: !edge || ["gap","reset_changed"].includes(edge.kind),
        reading: `${instant(point.checkedAt)} · ${label} · ${known(value) ? "余 " + glancePercent(value) : glanceReason(point.state)}
          ${point.resetAt ? " · 重置 " + instant(point.resetAt) : ""}${reason ? " · " + reason : ""}`.replace(/\s+/g," ") };
    }) };
  });
}

export function supplierFlow(series, label) {
  const seconds = series.bucketSeconds;
  const mode = seconds === 3600 ? "hours" : seconds === 60 ? "line" : "unplotted";
  return {
    mode,
    labels: mode === "hours" ? `本次粒度 60 分钟：近 1 小时落在 ${series.buckets.length} 个小时桶` :
      mode === "line" ? "本次粒度 1 分钟 · 实线连接相邻已核桶" :
        `粒度 ${number(seconds)} 秒与请求 60 秒不符，未绘制；数值见图外读数`,
    series: [{label, points: series.buckets.map(bucket => ({
      at: Date.parse(bucket.from), to: Date.parse(bucket.to), series: label, value: bucket.exact,
      reading: `${instant(bucket.from)} 至 ${instant(bucket.to)} · ${label} · ${known(bucket.exact) ?
        number(bucket.exact) + " Token" + (bucket.gap ? " · " + glanceReason(bucket.gap) : "") :
        glanceReason(bucket.gap || "no_coverage")}`,
    }))}],
  };
}

export function createGoogleView(root, {store, shell, format = {}, now = Date.now}) {
  const [r1a,r1b,r2a,r2b] = ["r1a","r1b","r2a","r2b"].map(slot => root.querySelector(`#gg-${slot}`));
  r2a.querySelector(".plot-readout").classList.add("quota-reading-dock");
  const historyPlot = createSupplierPlot(r2a,shell), flowPlot = createSupplierPlot(r2b,shell);
  const zone = (format.localZone || localZone)();
  const calendar = new Intl.DateTimeFormat("en-CA", {timeZone:zone,year:"numeric",month:"2-digit",day:"2-digit"});
  let midnightTimer;
  function armMidnight() {
    clearTimeout(midnightTimer);
    const time = now();
    const next = new Date(time).setHours(24,0,0,0);
    midnightTimer = setTimeout(() => { render(); armMidnight(); }, next - time);
  }
  const snapshotPath = overviewPaths[1] + "?" + new URLSearchParams({view:"google",tz:zone,scope:"all"});
  const overviewNs = () => overviewPaths.map(route => ({route,canonicalTz:store.canonicalTz?.(zone) || zone}));
  const routeList = [observationPath, snapshotPath];
  let renderKeys = [];
  function overviewEntries() {
    const namespaces = overviewNs(), tuples = new Map();
    for (const ns of namespaces) for (const entry of glanceEntries(store, ns.route, ns.canonicalTz, "google")) {
      const {provider, accountKey, poolScope, timeRange, resetAtOrBucket} = entry.key;
      const usageOrFlow = accountKey === "all" && ["usage","flow"].includes(poolScope);
      const history = poolScope.startsWith("hist:") && timeRange === "1d";
      if (!usageOrFlow && !history) continue;
      const tuple = {provider, accountKey, poolScope, timeRange, resetAtOrBucket};
      tuples.set(JSON.stringify(tuple),tuple);
    }
    return [...tuples.values()].map(tuple => store.latest(tuple,namespaces)).filter(entry =>
      entry?.key.provider === "google");
  }
  function render() {
    const observed = glanceEntries(store, observationPath, "-", "google");
    const pools = observed.filter(entry => entry.key.poolScope.startsWith("pool:"));
    const history = observed.filter(entry => entry.key.poolScope.startsWith("hist:") && entry.key.timeRange === "24h");
    const windows = googleWindows(pools,history,shell,format);
    const detail = windows.length > 3 ? `<a href="#t3-limits">另有 ${windows.length - 3} 个池 · 原生额度明细</a>` : "";
    const obsGap = glanceRouteGap(store,observationPath,"正在读取本机 Antigravity 额度");
    writeGlanceSlot(r1a,".glance-body",
      `<p class="supplier-glance-note"><b>Gemini 4 Neon</b> · 额度组与模型无已证对应</p>
        ${windows.length ? `<div class="gg-windows">${windows.slice(0,3).map(row => row.html).join("")}</div>${detail}` :
        `<p class="glance-gap">${escape(obsGap)}</p>`}`, pools.slice(0,3));
    const overview = overviewEntries();
    // The first instant of the local day can be other than 00:00 on a DST transition.
    const today = calendar.format(now());
    const startsToday = time => known(time) && calendar.format(time) === today && calendar.format(time - 1) !== today;
    const periods = Object.entries(periodLabels).map(([period,label]) => {
      const entry = overview.filter(e => e.key.poolScope === "usage" && e.key.timeRange === period)
        .filter(e => {
          if (period === "today") return e.key.resetAtOrBucket === "d:" + e.value.from && startsToday(Date.parse(e.value.from));
          if (period === "yesterday") return startsToday(Date.parse(e.value.to));
          return true;
        })
        .sort((a,b) => Date.parse(b.value.to) - Date.parse(a.value.to))[0];
      return { label, entry };
    });
    const usage = periods.map(({label,entry}) => {
      const period = entry?.value, unavailable = period?.coverage === "unavailable";
      return `<div class="gg-period"><span>${label}</span>
        ${glanceAmount(period?.exact, unavailable ? "来源不可用" : period ? "未记录" : "未读取")}
        ${period?.coverage === "partial" ? "<small>已核 · 部分覆盖</small>" : ""}</div>`;
    }).join("");
    writeGlanceSlot(r1b,".glance-body",`<div class="gg-periods">${usage}</div><p class="supplier-glance-note">
      ${periods.some(row => row.entry) ? "按 Antigravity 的调用记录计，它没有的会话用 T3 记全的轮次补。"
      : escape(glanceRouteGap(store,snapshotPath,"正在读取 Google 已记录用量"))}</p>`, periods.map(row => row.entry).filter(Boolean));
    const observationHeader = store.header?.(observationPath);
    const projectedHistory = overview.filter(entry => entry.key.poolScope.startsWith("hist:"));
    const useProjection = projectedHistory.some(entry => entry.value.points.length);
    const historyEntries = useProjection ? projectedHistory : history;
    const lines = (useProjection ? projectedGoogleHistory(projectedHistory,pools,format) : googleObservationSeries(history,format))
      .filter(line => line.points.length);
    const first = lines.flatMap(line => line.points).reduce((at,point) => Math.min(at,point.at),Infinity);
    const asOf = Date.parse(historyEntries[0]?.asOf || observationHeader?.asOf);
    historyPlot.draw({ series:lines, start:asOf - day, end:asOf, units:"%",
      labels: lines.length ? `${lines.length} 条池序列 · 断采及重置变更不连线${lines.some(line => line.unjoined) ?
        " · " + glanceReason("ag_names_unjoined") : ""}` : "",
      summary: known(first) ? `本机观测自 ${instant(first)} 起积累；此前 T3 仅保存最新快照` :
        `本机观测自落盘时刻起积累 · ${history.length || projectedHistory.length ? "没有落盘读数" : obsGap}`,
      entries:historyEntries, identity:"google:observations" });
    const flow = overview.find(e => e.key.poolScope === "flow" && e.key.timeRange === "1h" && e.key.resetAtOrBucket === "b:60");
    const flowEnd = Date.parse(flow?.value.buckets.at(-1)?.to ?? flow?.asOf);
    flowPlot.draw({...flow && supplierFlow(flow.value,"Google T3"), start:flowEnd - 3600000, end:flowEnd,
      summary: flow?.value.buckets.length ? "近 1 小时已核 Token · 指向或按左右键查看原桶" :
        glanceRouteGap(store,snapshotPath,"正在读取 Google 近 1 小时 Token 流"),
      entries:flow ? [flow] : [], identity:"google:flow"});
    renderKeys = [...observed,...overview].map(entry => entry.key);
  }
  const deactivate = () => clearTimeout(midnightTimer);
  return {id:"google", routes:() => routeList, keys:() => renderKeys, render, activate:armMidnight, deactivate,
    dispose(){deactivate(); historyPlot.destroy(); flowPlot.destroy();}};
}

export { createGoogleView as createGoogleGlanceView };
