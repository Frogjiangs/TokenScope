// The usage card of the OpenAI page. Its counts are the rows of the overview packet, in the words of the overview: the
// number is what was counted exactly, and an estimate stands beside it without being added.
import { createUsageHold, days, sameDays, standingUsage } from "./usage-hold.js";
import { usageLifetime } from "./quote-hold.js";

const route = "/api/v1/overview/bootstrap";
const count = n => Number.isSafeInteger(n) && n >= 0;
const readAt = row => row?.readAt ?? row?.asOf;
const put = (element, text) => { if (element.textContent !== text) element.textContent = text; };

// app.js reads what this computer used in the last day, by model. The subagents of today are a part of today's count.
export const recentLedger = { current: null };

export function createOpenAiUsage(root, { store, format }) {
  const { formatTokens, number, localZone } = format;
  const doc = root.ownerDocument;
  const strip = root.querySelector("#usage-summary-strip"), tiles = [...strip.querySelectorAll("[data-usage-period]")];
  const rolling = strip.querySelector('[data-capacity-metric="rolling48"]');
  const status = strip.querySelector("#usage-summary-status"), note = root.querySelector("#usage-summary-note");
  const ids = [...tiles.map(tile => tile.dataset.usagePeriod), "48h"];
  let tz, clock, date, offsets, active = false, timer;
  const settle = createUsageHold(["openai"], (a, b) => days(tz)(new Date(a)) === days(tz)(new Date(b)));
  const keepRow = (id, _, row) => settle(id, readAt(row), row);

  function render() {
    // The computer may have changed its zone since. The packets follow it.
    const zone = store.canonicalTz(localZone());
    if (zone !== tz) clock = date = offsets = undefined;
    tz = zone;
    const rows = store.query({ ns: { route, canonicalTz: tz }, provider: "openai", poolScope: "usage" });
    // The route's last packet may be for another zone. Keep each row's own time, including for the next missing reply.
    const newest = [...rows].sort((a, b) => Date.parse(b.asOf) - Date.parse(a.asOf))[0];
    const header = newest ?? store.header(route), outcome = store.outcome(route)?.status;
    const periods = rows.map(({ value, asOf }) => ({ ...value, asOf })).filter(sameDays(tz));
    const usage = new Map(standingUsage(keepRow, ids, periods)
      .map(period => [period.period, period]));
    const known = [...usage.values()].filter(period => count(period.exact));
    const failed = header?.refreshState === "failed" || ["failed", "unavailable"].includes(outcome);
    const loading = !failed && !known.length && (!header || header.refreshPending);
    const separate = strip.querySelector('[data-accounting-mode="inclusive"]').getAttribute("aria-pressed") === "true";
    const estimate = period => separate && period?.openaiEstimatedDelta > 0 ? "+估 " + formatTokens(period.openaiEstimatedDelta) : "";
    const words = period => count(period?.exact) ? formatTokens(period.exact) : loading ? "读取中…" : "未核";

    for (const tile of tiles) {
      const id = tile.dataset.usagePeriod, period = usage.get(id), small = tile.querySelector("small");
      const missing = !count(period?.exact), daily = id === "today" || id === "yesterday";
      tile.dataset.reading = missing ? "unknown" : period.exact ? "observed" : "zero";
      put(tile.querySelector("strong"), words(period));
      const subagents = id === "today" && !missing && recentLedger.current;
      const own = subagents && days(tz)(new Date(subagents.to)) === days(tz)(Date.now()) ? subagents.todaySubagentTokens : null;
      put(small, loading ? "正在核对用量" : missing ? !period && daily && known.length ? "新的一天，等新读数" : "本期未收到已核用量"
        : [estimate(period) || (period.exact ? "" : "已记录 0"), count(own) ? "子代理 " + formatTokens(own).replace(" ", "\u00a0") : ""].filter(Boolean).join(" · "));
      if (count(own)) small.title = "本地今日精确用量中，子代理共 " + number(own) + " Token";
      else small.removeAttribute("title");
    }

    function stamp(value) {
      const at = new Date(value);
      clock ??= new Intl.DateTimeFormat("zh-CN", { timeZone: tz, hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
      if (days(tz)(at) === days(tz)(Date.now())) return clock.format(at);
      date ??= new Intl.DateTimeFormat("zh-CN", { timeZone: tz, month: "2-digit", day: "2-digit" });
      return date.format(at) + " " + clock.format(at);
    }
    function offset(value) {
      offsets ??= new Intl.DateTimeFormat("en", { timeZone: tz, timeZoneName: "shortOffset" });
      return offsets.formatToParts(value).find(part => part.type === "timeZoneName").value;
    }

    const times = known.map(period => Date.parse(readAt(period)));
    const first = Math.min(...times), last = Math.max(...times);
    const fresh = known.length && Date.now() - first < usageLifetime;
    let reading = "";
    if (known.length && (!fresh || first !== last || known.some(period => period.readAt))) {
      let from = stamp(first), to = from;
      if (first !== last) {
        to = stamp(last);
        const start = offset(first), end = offset(last);
        if (start !== end) {
          from += " " + start;
          to += " " + end;
        }
      }
      reading = from === to ? from + " 的用量" : `读取时间 ${from}–${to}`;
    }
    const day = usage.get("48h");
    put(rolling.querySelector("strong"), words(day));
    put(rolling.querySelector("small"), count(day?.exact)
      ? [(reading ? "上次读取 " : "截至 ") + stamp(readAt(day)), estimate(day)].filter(Boolean).join(" · ")
      : loading ? "正在核对精确账本" : "本期未收到已核用量");
    // Announced as it changes, so without the seconds.
    const age = reading && reading + " · " + (failed ? "更新失败" : "更新中");
    put(status, age || (known.length ? "本地精确" : loading ? "读取中" : failed ? "读取失败" : "无已核用量"));
    status.className = "source-badge " + (known.length && !age ? "exact" : "partial");
    put(note, (age ? age + "。" : "") + (!separate ? "仅显示当前精确账本；待回填来源不会冒充已完成统计"
      : known.some(estimate) ? "“+估”是独立估算，不计入精确数" : "当前没有非精确补量") + " · 时区 " + tz);

    clearTimeout(timer);
    // Every zone begins its day with a minute.
    const now = Date.now(), old = fresh ? first + usageLifetime - now : Infinity;
    if (active && !doc.hidden) timer = setTimeout(render, Math.min(60000 - now % 60000, old) + 20);
  }

  const view = doc.defaultView, listeners = new AbortController();
  doc.addEventListener("visibilitychange", () => { if (!doc.hidden) render(); }, { signal: listeners.signal });
  for (const event of ["tokenscope:usage-ledger", "tokenscope:accounting-mode"]) view.addEventListener(event, render, { signal: listeners.signal });
  return {
    render, routes: () => [route],
    activate() { active = true; render(); },
    deactivate() { active = false; clearTimeout(timer); },
    dispose() { listeners.abort(); clearTimeout(timer); },
  };
}
