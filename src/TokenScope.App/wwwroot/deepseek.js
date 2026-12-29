import { renderMultiTokenFlowChart } from "./shared-charts-ui.js";
import { days } from "./usage-hold.js";

const bootstrap = "/api/v1/overview/bootstrap";
const flow = "/api/v1/overview/token-flow";
const periods = [["today", "今日"], ["yesterday", "昨日"], ["48h", "近 48 小时"], ["7d", "近 7 天"],
  ["30d", "近 30 天"], ["90d", "近 90 天"], ["all", "全部历史"]];
const ranges = [["1h", 60], ["6h", 300], ["24h", 900], ["7d", 3600], ["30d", 14400], ["90d", 43200]]
  .map(([key, bucketSeconds]) => ({ key, label: key.replace("h", " 小时").replace("d", " 天"), bucketSeconds }));
const lanes = [["O1", "Ollama 1"], ["O2", "Ollama 2"], ["G1", "Go 1"], ["G2", "Go 2"], ["G3", "Go 3"]];
const esc = s => String(s).replace(/[&<>"']/g, c => ({ "&":"&amp;", "<":"&lt;", ">":"&gt;", '"':"&quot;", "'":"&#39;" })[c]);
const valid = n => Number.isSafeInteger(n) && n >= 0;
const sum = (rows, key) => rows.reduce((n, row) => n + (valid(row[key]) ? row[key] : 0), 0);
const pct = (n, total) => valid(n) && total > 0 ? (n * 100 / total).toLocaleString("zh-CN", { maximumFractionDigits: 1 }) + "%" : "—";
const laneIds = new Set(lanes.map(([id]) => id));
const metricNames = ["新输入", "缓存读取", "输出"];
const laneKey = row => laneIds.has(row.channel) ? row.channel : "unknown";

// An aggregate may survive the loss of its breakdown. A missing lane is a
// confirmed zero only if the complete breakdown adds up to the reported total.
export function routeUsage(period, filter = null) {
  const part = period?.parts?.find(row => row.provider === "deepseek");
  const data = part?.details ?? [];
  const total = valid(part?.exact) ? part.exact : null;
  const complete = part?.coverage === "complete" && total !== null
    && data.every(row => valid(row.exact) && !(row.missing > 0)) && sum(data, "exact") === total;
  const rows = filter ? data.filter(row => laneKey(row) === filter) : data;
  const known = rows.filter(row => valid(row.exact));
  const amount = !filter ? total : known.length ? sum(known, "exact") : complete ? 0 : null;
  const covered = amount !== null && (known.length > 0 || complete) && sum(known, "exact") === amount;
  const split = ["input","cached","output"].map(key =>
    covered && known.every(row => valid(row[key])) ? sum(known, key) : null);
  const missingCount = sum(rows, "missing");
  const missing = missingCount > 0 ? missingCount
    : rows.some(row => !valid(row.exact)) ? null
    : !part || (filter && !rows.length && !complete) ? null : 0;
  const partial = filter
    ? rows.some(row => !valid(row.exact)) || missingCount > 0
    : !!part && (part.coverage !== "complete" || total === null
      || rows.some(row => !valid(row.exact)) || missingCount > 0);
  return { part, rows, amount, split, missing, partial };
}

export function partialLabel(info) {
  if (!info?.partial) return "";
  return valid(info.missing) && info.missing > 0
    ? "部分 · 缺 " + info.missing + " 条计数"
    : "部分 · 缺计数";
}

export function laneLabel(id, name, info, exact = String) {
  const title = id === "unknown" ? name : id + " " + name;
  const amount = valid(info?.amount) ? "用了 " + exact(info.amount) + " Token" : "未报告用量";
  const note = partialLabel(info);
  return `${title} · ${amount}${note ? " · " + note : ""} · 点击筛选下方构成和模型明细。Token 流图始终为全部线路`;
}

export function sourceNote({ fallback = 0, missing = 0 } = {}) {
  return "O1/O2 来自 Claude Code，G1–G3 来自 OpenCode。"
    + (valid(fallback) && fallback > 0 ? fallback + " 轮采用 T3 完整计数。" : "")
    + (valid(missing) && missing > 0 ? missing + " 条缺少完整计数，未计入合计。" : "");
}

// failed: refresh failed; loading: first read; previous: persisted snapshot;
// missing: no confirmed amount; partial: a count without complete coverage;
// ready: verified amount (a complete zero is ready). Events carry only this state.
export function countState({ hasEntry = false, hasHeader = false, failed = false,
  persisted = false, amount = null, missing = 0, partial = false } = {}) {
  if (failed) return "failed";
  if (!hasEntry) return hasHeader ? "missing" : "loading";
  if (persisted) return "previous";
  if (!valid(amount)) return "missing";
  if (valid(missing) && missing > 0) return amount > 0 ? "partial" : "missing";
  if (partial) return "partial";
  return "ready";
}

// `period` names the days that the state is about. The header of the page writes both.
export function publishCountState(root, state, previousState, period) {
  if (state === previousState && period === root?.dataset?.countPeriod) return false;
  if (root?.dataset) {
    root.dataset.countState = state;
    if (period) root.dataset.countPeriod = period;
  }
  const EventCtor = root?.ownerDocument?.defaultView?.CustomEvent ?? globalThis.CustomEvent;
  if (typeof root?.dispatchEvent === "function" && typeof EventCtor === "function") {
    root.dispatchEvent(new EventCtor("tokenscope:deepseek-state", { bubbles: true, detail: { state } }));
  }
  return true;
}

export function chartStatus({ hasHeader, outcome, loading, refreshPending, retried, hasBuckets }) {
  const failed = !loading && ["failed", "unavailable"].includes(outcome);
  const pending = !failed && (loading || !hasHeader || refreshPending);
  const delay = pending && retried >= 4 && !loading;
  const noRecord = !failed && !pending && !hasBuckets;
  const retry = failed || delay || noRecord;
  const emptyText = failed ? "未能读取此时段" : delay ? "此时段暂未就绪" :
    pending ? "正在读取 Token 流…" : noRecord ? "暂无记录" : "本时段没有可核实的响应";
  return { failed, pending, delay, noRecord, retry, emptyText };
}

export function createDeepSeekView(root, { store, format }) {
  const el = id => root.querySelector("#ds-" + id);
  const compact = n => valid(n) ? format.formatTokens(n, "—") : "—";
  const exact = n => valid(n) ? format.number(n) : "未上报";
  let period = "today", range = ranges[0], active = false, chart, lastChart, retry, retried = 0;
  let filter = null, loading = null, generation = 0, lastDetail, lastCountState;
  // The last count of every period and the last curve that had one. They stay, with their time, while an answer lacks
  // them or another range is read. Today and yesterday end with the day.
  const counted = new Map();
  let drawn = null;
  const day = at => days(store.canonicalTz())(new Date(at));
  // As in usage-hold, a new packet can move all five daily windows. A change
  // of time zone can also move their start within the same local day.
  const sameWindow = (key, last, entry) => key === "48h" || key === "all"
    || day(last.asOf) === day(entry?.asOf ?? Date.now())
      && !(Math.abs(Date.parse(last.value.from) - Date.parse(entry?.value.from)) > 0);
  // The store keeps the last count beside an answer that lacks it, with the lines and the time of that reading.
  function heldEntry(entry) {
    const part = entry?.value.heldUsage?.parts.find(row => row.provider === "deepseek");
    if (!valid(part?.exact)) return null;
    const { period, from } = entry.value;
    return { asOf: part.readAt, value: { period, from, exact: part.exact, parts: [part] } };
  }
  // The page may have been opened after that reading, or have been away when it came. The later one stands.
  function periodEntry(series, key) {
    const entry = series.find(e => e.value.period === key
      && (key !== "today" && key !== "yesterday" || day(e.asOf) === day(Date.now())));
    if (valid(entry?.value.exact)) {
      counted.set(key, entry);
      return entry;
    }
    const last = [counted.get(key), heldEntry(entry)].filter(Boolean)
      .sort((a, b) => Date.parse(b.asOf) - Date.parse(a.asOf)).find(e => sameWindow(key, e, entry));
    if (!last) {
      counted.delete(key);
      return entry;
    }
    counted.set(key, last);
    return { ...last, kept: true };
  }
  const clock = iso => Number.isFinite(Date.parse(iso))
    ? new Date(iso).toLocaleTimeString("zh-CN", { timeZone: store.canonicalTz(), hour: "2-digit", minute: "2-digit" }) : "";
  const path = () => range.key === "1h" ? bootstrap : flow + "?view=deepseek&range=" + range.key + "&bucketSeconds=" + range.bucketSeconds;
  const routes = () => range.key === "1h" ? [bootstrap] : [bootstrap, path()];
  const entries = (route, poolScope, timeRange) => store.query({
    ns: { route, canonicalTz: store.canonicalTz() }, provider: "deepseek", poolScope, timeRange,
  }).sort((a, b) => b.fence.snapshotSeq - a.fence.snapshotSeq);
  const buttons = periods.map(([key, label]) => {
    const button = root.ownerDocument.createElement("button");
    button.type = "button";
    button.innerHTML = "<span>" + label + "</span><strong>—</strong>";
    const lacking = root.ownerDocument.createElement("small");
    lacking.style.color = "var(--series-deepseek)";
    lacking.style.marginInlineStart = "6px";
    button.querySelector("span").append(lacking);
    button.addEventListener("click", () => { period = key; render(); button.focus?.(); });
    el("periods").append(button);
    return [button, key, label, lacking];
  });

  const routeButtons = [...lanes, ["unknown", "未分线路"]].map(([id, name]) => {
    const button = root.ownerDocument.createElement("button");
    button.type = "button";
    button.className = "ds-lane";
    button.dataset.route = id;
    button.setAttribute("aria-controls", "ds-distribution ds-detail");
    button.innerHTML = `<span><b>${id === "unknown" ? "?" : id}</b> ${name}</span>
      <span class="ds-track"><i></i></span><strong></strong><small></small><span class="ds-flag" hidden></span>`;
    button.addEventListener("click", () => { filter = filter === id ? null : id; render(); button.focus?.(); });
    el("routes").append(button);
    return { id, name, button, flag: button.querySelector(".ds-flag") };
  });
  el("all").addEventListener("click", () => {
    const previous = filter;
    filter = null;
    render();
    routeButtons.find(row => row.id === previous)?.button.focus?.();
  });
  el("retry").addEventListener("click", () => {
    clearTimeout(retry);
    retried = 0;
    void loadRange();
  });
  async function loadRange() {
    const url = path();
    const token = ++generation;
    loading = url;
    draw();
    const result = await store.request(url);
    if (!active || url !== path() || token !== generation) return;
    loading = null;
    draw();
    if (result?.status === "accepted" && store.header(url)?.refreshPending && retried < 4) {
      clearTimeout(retry);
      retry = setTimeout(loadRange, 500 * (2 ** retried++));
    }
  }

  function draw() {
    const answer = entries(range.key === "1h" ? bootstrap : flow, "flow", range.key)[0];
    const url = path(), header = store.header(url);
    const { failed, pending, delay, emptyText, retry: showRetry } = chartStatus({
      hasHeader: !!header, outcome: store.outcome(url)?.status, loading: loading === url,
      refreshPending: !!header?.refreshPending, retried, hasBuckets: answer?.value?.buckets?.length > 0,
    });
    const known = answer?.value?.buckets?.some(bucket => valid(bucket.exact));
    if (known) drawn = { range, entry: answer };
    const kept = !known && drawn && (drawn.range === range || failed || pending);
    const { range: shown, entry } = kept ? drawn : { range, entry: answer };
    const buckets = entry?.value?.buckets ?? [];
    const interval = (range.bucketSeconds < 3600 ? range.bucketSeconds / 60 + " 分钟" : range.bucketSeconds / 3600 + " 小时") + "一格";
    const cached = kept || entry?.provenance === "persisted" || (buckets.length && (failed || pending));
    const stamp = cached ? "上次 " + clock(entry.asOf) : "";
    el("retry").hidden = !showRetry;
    el("flow-title").textContent = "近 " + shown.label + " Token 流";
    el("range").textContent = [stamp, shown !== range
      ? (failed ? "刷新失败" : delay ? "尚未返回" : "正在更新") + " · 显示上一范围"
      : failed ? "刷新失败" : delay ? "尚未返回" : pending ? "更新中" : kept ? "等新读数" : interval].filter(Boolean).join(" · ");
    const signature = [range.key, shown.key, entry?.fence?.bootId, entry?.fence?.scopeEpoch,
      entry?.fence?.snapshotSeq, store.canonicalTz(), buckets.length || emptyText].join("/");
    if (signature === lastChart) return;
    lastChart = signature;
    const opts = {
      chartId: "deepseek", timezone: store.canonicalTz(), rangeOptions: ranges, activeRangeKey: range.key,
      onRangeChange(choice) {
        clearTimeout(retry);
        range = choice;
        retried = 0;
        void loadRange();
      },
      startMs: Date.parse(buckets[0]?.from), endMs: Date.parse(buckets.at(-1)?.to),
      emptyText,
      // The button follows the request, but a selection belongs to the curve still on screen.
      series: buckets.length ? [{ id: "deepseek:" + shown.key, provider: "deepseek", label: "DeepSeek",
        color: "var(--series-deepseek)", bucketSeconds: shown.bucketSeconds,
        points: buckets.map(b => ({ at: Date.parse(b.from), totalTokens: b.exact,
          isGap: !valid(b.exact), partial: !!b.gap })) }] : [],
    };
    if (chart) chart.update(opts);
    else chart = renderMultiTokenFlowChart(el("chart"), opts);
  }

  function render() {
    if (!active) return;
    const series = entries(bootstrap, "usage");
    let selected;
    for (const [button, key, label, lacking] of buttons) {
      const entry = periodEntry(series, key);
      const n = entry?.value.exact;
      button.lastElementChild.textContent = compact(n);
      const { missing } = routeUsage(entry?.value);
      const note = missing > 0 ? "缺 " + missing + " 条" : "";
      if (lacking.textContent !== note) lacking.textContent = note;
      button.title = label + " · " + exact(n) + " Token" + (note && " · " + missing + " 条缺少完整计数") + (entry?.kept ? " · " + clock(entry.asOf) + " 的读数" : "");
      button.setAttribute("aria-pressed", String(key === period));
      if (key === period) {
        selected = entry;
        el("period").textContent = label + " · " + exact(n) + " Token";
      }
    }
    const periodLabel = periods.find(([id]) => id === period)[1];
    const all = routeUsage(selected?.value);
    const { rows: data, amount: total } = all;
    const missing = sum(data, "missing"), fallback = sum(data, "fallbackTurns");
    const failed = ["failed","unavailable","rejected"].includes(store.outcome(bootstrap)?.status);
    const hasHeader = !!store.header(bootstrap);
    const status = !valid(total) ? "暂无完整计数" : missing ? missing + " 条缺少完整计数" :
      periodLabel + (all.partial ? "已核部分用量" : "已核用量");
    const previous = selected?.provenance === "persisted" || !!selected?.kept;
    el("status").textContent = [(previous || (selected && failed)) && "上次快照 " + clock(selected.asOf),
      failed ? "刷新失败" : selected?.kept && "等新读数", selected ? status : hasHeader ? "该周期暂无数据" : !failed && "等待读数"].filter(Boolean).join(" · ");
    const hasOther = data.some(row => laneKey(row) === "unknown");
    if (filter === "unknown" && !hasOther) filter = null;
    for (const { id, name, button, flag } of routeButtons) {
      button.hidden = id === "unknown" && !hasOther;
      const info = routeUsage(selected?.value, id);
      const { amount } = info;
      const note = partialLabel(info);
      const share = total > 0 && valid(amount) ? Math.min(100, amount * 100 / total) : 0;
      button.setAttribute("aria-pressed", String(filter === id));
      button.setAttribute("aria-label", laneLabel(id, name, info, exact));
      button.querySelector("i").style.width = share + "%";
      button.querySelector("strong").textContent = compact(amount);
      button.querySelector("small").textContent = pct(amount, total);
      flag.hidden = !note;
      flag.textContent = note;
    }
    const current = filter ? routeUsage(selected?.value, filter) : all;
    const lane = filter === "unknown" ? "未分线路" : filter;
    el("all").hidden = !filter;
    const selectedNote = filter ? partialLabel(current) : "";
    el("selection").textContent = filter
      ? [lane, exact(current.amount) + " Token", selectedNote].filter(Boolean).join(" · ")
      : "全部线路 · 用量构成";
    el("detail-label").textContent = [periodLabel, lane || "全部线路"].join(" · ");
    el("distribution").innerHTML = current.split.map((n, i) =>
      `<div aria-label="${metricNames[i]} ${exact(n)} Token"><span>${metricNames[i]}</span><b>${compact(n)}</b></div>`).join("");
    const detail = current.rows.length ?
      `<table><thead><tr><th>线路</th><th>模型</th>${metricNames.map(name => `<th>${name}</th>`).join("")}<th>合计</th></tr></thead>
      <tbody>${current.rows.map(row => `<tr><td>${esc(laneKey(row) === "unknown" ? "未分线路" : row.channel)}</td>
        <td>${esc(row.model)}</td>${["input","cached","output","exact"].map(k => "<td>" + exact(row[k]) + "</td>").join("")}</tr>`).join("")}</tbody></table>`
      : current.amount === 0 ? current.partial ? "记录还不全，目前记到 0 Token" : ({ today: "今天还", yesterday: "昨天" }[period] ?? "这段时间") + (filter ? "没用过这条线路" : "没用过 DeepSeek") : "该周期暂无线路明细";
    if (detail !== lastDetail) {
      el("detail").innerHTML = detail;
      lastDetail = detail;
    }
    el("note").textContent = sourceNote({ fallback, missing });
    const state = countState({
      hasEntry: !!selected, hasHeader, failed, persisted: previous,
      amount: total, missing: all.missing, partial: all.partial,
    });
    publishCountState(root, state, lastCountState, periodLabel);
    lastCountState = state;
    draw();
  }
  return { routes, render, activate() { active = true; render(); },
    deactivate() { active = false; ++generation; loading = null; clearTimeout(retry); },
    dispose() { active = false; clearTimeout(retry); chart?.destroy(); } };
}
