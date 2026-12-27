import { formatTokens } from "./t3-dashboard.js";
import { quotaWords } from "./quota-figures.js";

const prefKey = "tokenscope-overview-quick-look-v1";
const route = "/api/v1/overview/bootstrap";
const brands = { openai: "OpenAI", anthropic: "Anthropic", google: "Google", deepseek: "DeepSeek" };
const sources = { codex_jsonl: "Codex 本机记录", codex_app_server_v2: "Codex 应用服务",
  claude_native: "Claude 原生额度记录", antigravity: "Antigravity · Gemini Models" };
const esc = x => String(x ?? "").replaceAll("&", "&amp;").replaceAll("<", "&lt;")
  .replaceAll(">", "&gt;").replaceAll('"', "&quot;");
const clock = d => String(d).padStart(2,"0");
function time(value, now, full = false) {
  const at = Date.parse(value);
  if (!Number.isFinite(at)) return "未报告";
  const t = new Date(at);
  const day = !full && t.toDateString() === new Date(now).toDateString()
    ? "" : `${clock(t.getMonth()+1)}/${clock(t.getDate())} `;
  return `${day}${clock(t.getHours())}:${clock(t.getMinutes())}`;
}
export function loadLookPreferences(storage) {
  let raw;
  try { raw = JSON.parse(storage?.getItem(prefKey) ?? "null"); } catch { /* blocked or unavailable */ }
  return { enabled: raw?.enabled === true, used: raw?.used === true };
}

const countsToday = (data, now) => Number.isSafeInteger(data?.deepSeekToday) && data.deepSeekToday >= 0
  && Date.parse(data.asOf) <= now && Date.parse(data.dayEndsAt) > now;

const windowName = minutes => minutes === 10080 ? "周窗" : minutes === 300 ? "5 小时"
  : minutes % 60 ? minutes + " 分钟" : minutes / 60 + " 小时";
function groupRows(figures) {
  const google = [...new Set(["google", ...figures.filter(f => f.provider === "google").map(f => f.id.split(".")[0])])];
  const accounts = [["openai", "openai", "current", "Codex"], ["anthropic", "claude.personal", "personal", "个人"],
    ["anthropic", "claude.school", "school", "学校"], ...google.map((name, i) =>
      ["google", name + ".gemini", "gemini-" + (i + 1), google.length > 1 ? "Gemini " + (i + 1) : "Gemini"])];
  return accounts.map(([provider, name, slot, label]) => {
    // Without the limits of single models: those have three dots in their names.
    const entries = figures.filter(f => f.id.startsWith(name + ".") && !f.id.slice(name.length + 1).includes("."));
    const one = minutes => entries.find(f => f.minutes === minutes);
    return { provider, label, key: provider + "-" + slot, cells: [one(300), one(10080)],
      extra: entries.filter(f => ![300, 10080].includes(f.minutes)) };
  });
}

function reading(figure, now, used) {
  const { shown, ring, text, note } = quotaWords(figure, value => time(value, now), used);
  const live = ring === "live", name = figure ? windowName(figure.minutes) : "窗口";
  const when = shown ? note || (figure.resetsAt ? time(figure.resetsAt, now) + " 重置" : "未报重置时间") : note;
  const source = Object.hasOwn(sources, figure?.source) ? sources[figure.source] : "本机记录";
  const detail = !figure ? "" : `<div><b>${name}</b> · ${source}
    <span>${esc(text)}${live ? " · 读于 " + time(figure.readAt, now, true) : ""}${when ? " · " + when : ""}</span></div>`;
  return { label: text, when, live, shown, detail, name, left: figure?.left,
    value: shown ? used ? 100 - figure.left : figure.left : null, stamp: live ? time(figure.readAt, now) : null };
}

export function quickLookMarkup(figures, data, { now = Date.now(), used = false, open = "" } = {}) {
  const title = used ? "已用" : "剩余";
  const headings = ["5 小时", "周窗"];
  const item = (slot, i) => {
    const r = reading(slot,now,used);
    const name = headings[i] || r.name;
    const kind = r.live ? "live" : slot?.left != null ? "previous" : "quiet";
    const observed = r.live ? `<span class="ql-stamp">${r.stamp} 读数</span>` : "";
    const alert = !r.live || r.left > 10 ? "" : r.left === 0 ? "empty" : "low";
    return `<span class="ql-cell" data-state="${kind}" data-alert="${alert}"><span class="ql-small-label">${name}${title}</span>
      <span class="ql-number">${esc(r.label)}</span>
      ${r.live ? `<meter min="0" max="100" value="${r.value}" aria-label="${name}${title} ${esc(r.label)}"></meter>` : ""}
      <span class="ql-clock">${r.when}${observed}</span></span>`;
  };
  function line({provider,label,key,cells,extra=[]}) {
    const expanded = open === key;
    const ds = provider === "deepseek";
    const today = data?.deepSeekToday;
    const dsInfo = countsToday(data, now) ? `<span class="ql-ds-usage"><span>今日已核</span><strong title="${today.toLocaleString("zh-CN")} Token">${esc(formatTokens(today))} <small>Token</small></strong>
      <span>${data.deepSeekCoverage === "partial" ? "部分来源 · " : ""}截至 ${time(data.asOf,now)}</span></span>`
      : '<span class="ql-ds-usage">今日用量待核</span>';
    const more = extra.length ? extra.map(r=>item(r,2)).join("") : "";
    const detail = ds ? "按本机已识别的模型和通道统计。没有渠道余额时，只列已核用量。"
      : [...cells,...extra].map(r=>reading(r,now,used).detail).filter(Boolean).join("") ||
        ({openai:"尚未取得 Codex 的额度窗口。", anthropic:"尚未取得这个账户的原生额度窗口。",
          google:"尚未取得 Antigravity 的 Gemini 额度组。"}[provider]);
    return `<div class="ql-row" data-brand="${provider}">
      <button type="button" class="ql-data" data-ql-row="${key}" aria-expanded="${expanded}" aria-controls="evidence-${key}">
        <span class="ql-provider"><i aria-hidden="true"></i><strong>${brands[provider]}</strong><span>${label}</span></span>
        ${ds ? dsInfo : cells.map(item).join("")+more}
        <span class="ql-caret">来源 <span aria-hidden="true">${expanded ? "−" : "+"}</span></span>
      </button>
      <button type="button" class="ql-page" data-ql-go="${provider}" data-ql-id="${key}" aria-label="打开 ${brands[provider]} ${label} 明细">明细 <span aria-hidden="true">›</span></button>
      <div class="ql-explain" id="evidence-${key}"${expanded ? "" : " hidden"}>${detail}</div>
    </div>`;
  }
  const accounts = groupRows(figures);
  return `<div class="ql-axes" aria-hidden="true"><span>供应商与账户</span><span>5 小时${title}</span><span>周窗${title}</span></div>
    ${accounts.map(line).join("")}${line({provider:"deepseek",label:"本机",key:"deepseek"})}`;
}

// Reuse authorized overview and stream responses. Timer events
// below only expire visible values, never fetch data or rewrite preferences.
export function mountQuickLook(doc, store, storage, go) {
  const toggle = doc.getElementById("quick-look-toggle");
  const panel = doc.getElementById("quick-look");
  const classic = doc.getElementById("overview-dashboard");
  if (!toggle || !panel || !classic || !store) return;
  const deck = panel.querySelector(".ql-deck");
  const prefs = loadLookPreferences(storage);
  let open = "", last = "", alarm, generation, visit, today = null;
  const save = () => {
    try { storage?.setItem(prefKey, JSON.stringify(prefs)); } catch { /* usable for this tab */ }
  };
  function show() {
    clearTimeout(alarm);
    const active = doc.body.dataset.providerView;
    const visible = active === "overview" && doc.body.dataset.view === "full";
    if (visit && (active !== visit.brand || doc.body.dataset.view !== "full")) visit = null;
    toggle.hidden = !visible && !visit;
    toggle.toggleAttribute("data-ql-back", Boolean(visit));
    panel.hidden = !visible || !prefs.enabled;
    if (prefs.enabled && panel.nextElementSibling !== classic) classic.before(panel);
    if (!prefs.enabled && panel.parentElement !== doc.body) doc.body.prepend(panel);
    if (visit) toggle.removeAttribute("aria-expanded");
    else toggle.setAttribute("aria-expanded",String(prefs.enabled));
    toggle.title = visit ? "返回速览" : prefs.enabled ? "收起速览，返回经典总览" : "在经典总览上方显示额度速览";
    toggle.setAttribute("aria-label", toggle.title);
    toggle.textContent = visit ? "返回速览" : prefs.enabled ? "收起速览" : "额度速览";
    for (const b of panel.querySelectorAll("[data-ql-mode]"))
      b.setAttribute("aria-pressed",String((b.dataset.qlMode === "used") === prefs.used));
    if (panel.hidden || doc.hidden) return;
    const next = store.fence();
    if (generation?.bootId !== next?.bootId || generation?.scopeEpoch !== next?.scopeEpoch) open = "";
    generation = next;
    const now = Date.now(), data = store.quickLook();
    // The last count of today stands until the day ends.
    if (countsToday(data, now)) today = data;
    const html = quickLookMarkup(store.figures.all(),today,{ now, used:prefs.used, open });
    if (last !== html) {
      const focus = deck.contains(doc.activeElement) ? doc.activeElement : null;
      const key = focus?.dataset.qlRow || focus?.dataset.qlId;
      last = html;
      deck.innerHTML = html;
      if (key) {
        const match = [...deck.querySelectorAll(focus.dataset.qlRow ? "[data-ql-row]" : "[data-ql-id]")]
          .find(el => (el.dataset.qlRow || el.dataset.qlId) === key);
        (match || toggle).focus({ preventScroll:true });
      }
    }
    // The figures call when they change. This is for the day of DeepSeek and for the dates of older readings.
    const ends = Date.parse(today?.dayEndsAt), nextAt = Math.min(ends > now ? ends : Infinity, now+60000);
    alarm = setTimeout(show,Math.max(10,nextAt-now+1));
  }
  toggle.addEventListener("click",()=>{
    if (visit) {
      const from = visit;
      visit = null;
      go("overview");
      show();
      doc.defaultView.requestAnimationFrame(() => {
        if (panel.hidden || doc.body.dataset.providerView !== "overview") return;
        const back = [...deck.querySelectorAll("[data-ql-id]")].find(el => el.dataset.qlId === from.key);
        doc.defaultView.scrollTo({top:from.top,behavior:"instant"});
        (back ?? toggle).focus({preventScroll:true});
        const box = back?.getBoundingClientRect();
        if (box && (box.bottom < 0 || box.top > doc.defaultView.innerHeight))
          back.scrollIntoView({block:"center",behavior:"instant"});
      });
      return;
    }
    prefs.enabled = !prefs.enabled; save(); show();
    doc.defaultView.scrollTo({top:0,behavior:"instant"});
  });
  panel.addEventListener("click",ev=>{
    const button = ev.target.closest("button");
    if (!button) return;
    const {qlMode,qlRow,qlGo,qlId} = button.dataset;
    if (qlMode) { prefs.used = qlMode === "used"; save(); }
    else if (qlRow) open = open === qlRow ? "" : qlRow;
    else if (qlGo) {
      visit = {brand:qlGo,key:qlId,top:doc.defaultView.scrollY};
      go(qlGo,qlId);
      show();
      return;
    }
    show();
  });
  panel.addEventListener("keydown",ev=>{
    if (ev.key === "Escape" && open) { open = ""; show(); ev.preventDefault(); }
  });
  const observer = new MutationObserver(show);
  observer.observe(doc.body,{ attributes:true, attributeFilter:["data-provider-view","data-view"] });
  const unsubscribe = store.subscribe("quick-look",entry=>entry.key.route === route,show), unfollow = store.figures.subscribe(show);
  doc.addEventListener("visibilitychange",show);
  doc.defaultView.addEventListener("focus",show);
  show();
  return () => {
    clearTimeout(alarm); observer.disconnect(); unsubscribe(); unfollow();
    doc.removeEventListener("visibilitychange",show); doc.defaultView.removeEventListener("focus",show);
  };
}
