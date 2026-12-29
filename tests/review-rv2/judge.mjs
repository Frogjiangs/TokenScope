// Reads the pages as a person would and says what is wrong. Every number on them is looked up in the book of the
// service: whose it is, which range, which reading.
import { words, now, minute, hour, day, at } from "./page.mjs";
import { KEY, METERS, slotOf } from "./service.mjs";

const NUMBER = /\d[\d,]*(?:\.\d+)?(?: ?[万亿]|%)?/g;
const stamp = time => new Date(time).toLocaleTimeString("zh-CN", { hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
const POOLS = { "5 小时额度": "five_hour", "7 天额度": "weekly_all", "Opus 7 天额度": "weekly_opus", "5 小时": "five_hour", "5 小时会话池": "five_hour", "5 小时池": "five_hour", "共享周": "weekly_all", "共享周池": "weekly_all", "7 天全模型池": "weekly_all", "Opus 周": "weekly_opus", "7 天 Opus 池": "weekly_opus", "Opus 周池": "weekly_opus", "专属 Opus 周池": "weekly_opus" };

export function read(page, service) {
  const $ = selector => page.document.querySelector(selector), all = selector => page.document.querySelectorAll(selector);
  const view = page.document.body.dataset.providerView ?? "t3-source", claims = [], gaps = [];
  // The numbers of one part. `want` names what may stand there; `only` is the element the numbers are read from.
  const part = (place, el, want, more = {}) => {
    if (!el || !el._shown) return;
    const text = words(el);
    let any = false;
    for (const [raw] of text.matchAll(NUMBER)) {
      const form = raw.replace(/(\d)([万亿])/, "$1 $2"), entries = service.book.get(form);
      if (!entries || form === "0") continue;
      const fit = entries.filter(one => one.key.startsWith("quota/") || one.key.startsWith("used/") ? more.share : !more.share || more.tokens);
      if (!fit.length) continue;
      any = true;
      claims.push({ place, form, entry: fit.find(one => want.test(one.key)) ?? fit[0], right: fit.some(one => want.test(one.key)), text, ...more });
    }
    // A real zero of a count that the page names.
    if (!any && more.zero) for (const m of [text.match(more.zero)]) if (m) { any = true; claims.push({ place, form: "0", entry: { key: more.zeroKey, value: 0 }, right: true, text, ...more }); }
    if (!any) gaps.push({ place, text });
  };
  const row = (place, el, meter, more = {}) => {
    if (!el || !el._shown) return;
    const text = words(el), aged = /上次|重置前|已重置|原报|未生效|无观测/.test(text);
    const slot = meter?.split("/")[0];
    part(place, el, meter ? new RegExp(`^(quota|used)/${meter}$`) : new RegExp(`^(quota|used)/${slot ?? ""}`), { share: true, meter, live: !aged, over: /重置前|已重置/.test(text), row: true, ...more });
  };
  const chosen = $("#claude-account-scope")?.value, scope = $("#claude-dashboard")?.dataset.accountScope ?? null, slot = scope && slotOf(scope);
  if (view === "anthropic") {
    // ---- the native ledger
    const L = key => new RegExp(`^ledger/${slot ?? "-"}/${key}$`), exact = $("#claude-exact");
    const group = { group: "ledger" };
    part("账本 48 小时", exact?.querySelector("strong"), L("48h"), { ...group, zeroKey: `ledger/${slot}/48h` });
    part("账本 24 小时", exact?.querySelector(".claude-day"), L("24h"), group);
    const hourLine = exact && exact.querySelectorAll(".claude-subtitle").find(el => /近 60 分钟/.test(words(el)));
    if (hourLine) { const text = words(hourLine), m = text.match(/近 60 分钟 (\S+(?: [万亿])?) Token/), entries = m && service.book.get(m[1]); if (entries) { const want = L("1h"); claims.push({ place: "账本 1 小时", form: m[1], entry: entries.find(one => want.test(one.key)) ?? entries[0], right: entries.some(one => want.test(one.key)), text, ...group }); } else gaps.push({ place: "账本 1 小时", text }); }
    for (const tr of all("#claude-exact-models tr[data-hours]")) part("模型分项 " + tr.dataset.hours + " 小时", tr.querySelector('td[data-label="Token"]'), L(tr.dataset.hours + "h"), group);
    for (const box of $("#claude-periods")?.children ?? []) { const label = words(box).split(" ").slice(0, /^近/.test(words(box)) ? 3 : 1).join(" "), key = { "今日": "today", "昨日": "yesterday", "近 7 天": "7d", "近 30 天": "30d" }[label]; if (key) part("周期 " + label, box.querySelector("strong"), L(key), { ...group, day: ["today", "yesterday"].includes(key) }); if (key && !box.querySelector("strong")) gaps.push({ place: "周期 " + label, text: words(box) }); }
    part("模型用量", $("#claude-models .claude-model-figures"), L("models"), group);
    part("账户小计", $("#claude-account-summary"), L("account"), group);
    part("本窗用量", $("#claude-block .claude-window-stats strong"), L("block"), group);
    part("来源核对", $("#claude-overlap"), /^overlap\//, group);
    const range = all("#claude-timeline-range [data-hours]").find(b => b.getAttribute("aria-pressed") === "true"), key = range ? range.dataset.window === "current" && ["school", "personal"].includes(slot) ? "window" : range.dataset.hours : "?";
    const caption = words($("#claude-timeline-caption") ?? page.document.body);
    part("走势", $("#claude-timeline-legend"), new RegExp(`^timeline/${slot ?? "-"}/${/显示上一范围/.test(caption) ? "\\w+" : key}$`), { note: caption, otherRange: /显示上一范围/.test(caption) });
    part("会话", $("#claude-sessions-body"), new RegExp(`^sessions/${slot ?? "-"}$`), { note: words($("#claude-sessions-badge")) });
    // ---- the pools of every account
    for (const box of all("#claude-pools .claude-pool")) {
      const name = words(box.querySelector(".claude-pick")), whose = name.startsWith("机构") ? "school" : name.startsWith("个人") ? "personal" : "?";
      for (const line of box.querySelectorAll(".claude-pool-row")) { const label = words(line.children[0]), pool = POOLS[label]; row(`额度池 ${name.slice(0, 2)} ${label}`, line, pool ? whose + "/" + pool : null); }
    }
    for (const box of all("#claude-forecast-body .cf-account")) {
      const name = words(box.querySelector("h3")), whose = name === "机构" ? "school" : name === "个人" ? "personal" : "?";
      for (const line of box.querySelectorAll(".cf-pool")) { const label = words(line.querySelector("h4")), pool = POOLS[label] ?? (/Opus/.test(label) ? "weekly_opus" : null); row(`额度卡 ${name} ${label}`, line, pool ? whose + "/" + pool : null); }
      part("额度卡 " + name + " 已核", box.querySelectorAll(".cf-note").find(el => /Credits/.test(words(el))), new RegExp(`^recorded/${whose}$`), {});
    }
    if (!$("#claude-forecast-body .cf-pool")) gaps.push({ place: "额度卡", text: words($("#claude-forecast")).slice(0, 80) });
    if (!$("#claude-pools .claude-pool-row")) gaps.push({ place: "额度池", text: words($("#claude-pools")).slice(0, 80) });
    // ---- the quick view
    for (const [id, whose, name] of [["an-r1a", "school", "机构"], ["an-r1b", "personal", "个人"]]) {
      const box = $("#" + id);
      row(`快览 ${name} 表头`, box.querySelector(".v3-meters"), whose + "/" + (whose === "school" ? "five_hour" : "weekly_all"), { quick: true });
      for (const line of box.querySelectorAll(".v3-pool-row")) { const label = words(line.querySelector(".v3-pool-name")); row(`快览 ${name} ${label}`, line, whose + "/" + POOLS[label], { quick: true }); }
      for (const cell of box.querySelectorAll(".v3-cell")) card(`快览 ${name} 卡 ${cell.dataset.v3Card.split(":").at(-1)}`, cell, whose);
      part(`快览 ${name} 48 小时`, box.querySelector(".v3-foot-value"), new RegExp(`^scheme/${whose}/48h$`), { group: "scheme" });
    }
  }
  function card(place, cell, whose, of = null) {
    const text = words(cell);
    let found = false;
    for (const [raw] of text.matchAll(NUMBER)) for (const entry of service.book.get(raw.replace(/(\d)([万亿])/, "$1 $2")) ?? []) {
      if (entry.key.startsWith("used/")) continue;
      const isShare = entry.key.startsWith("quota/"), right = entry.key.startsWith(isShare ? "quota/" + (of ?? whose + "/") : "convert/" + (of ?? whose + "/"));
      if (!isShare && !entry.key.startsWith("convert/")) continue;
      found = true;
      claims.push({ place, form: raw, entry, right, text, card: true, share: isShare, live: !/上次|重置前|已重置|读数|连接中断|来源不一致|待核对/.test(text) && !(isShare && new RegExp(raw.replace(".", "\\.") + " · (?:\\d\\d/\\d\\d\\s)?" + stamp(entry.at)).test(text)), over: /重置前|已重置/.test(text), quick: true });
    }
    if (!found) gaps.push({ place, text });
  }
  if (view === "google") {
    for (const cell of all("#gg-r1a .v3-cell")) part("Google 模型用量", cell, /^models\/google$/, { group: "google" });
    const labels = { "今日": "today", "昨日": "yesterday", "近 7 天": "7d" };
    for (const box of all("#gg-r1a .v3-foot-period")) { const label = words(box.querySelector(".v3-foot-label")).split(" · ")[0]; part("Google " + label, box.querySelector(".v3-foot-value"), new RegExp(`^usage/google/${labels[label]}$`), { group: "google", day: label !== "近 7 天" }); }
    for (const cell of all("#gg-r1a .v3-estimate")) { const text = words(cell); card("Google 卡 " + (/5 小时/.test(text) ? "5 小时" : "周"), cell, "google", /Gemini · 5 小时/.test(text) ? "google/5h" : "google/weekly"); }
    if (!all("#gg-r1a .v3-estimate").length) gaps.push({ place: "Google 卡", text: "" });
    for (const cell of all("#gg-r1b .v3-cell")) { const text = words(cell); row("Google 池 " + (/5 小时/.test(text) ? "5 小时" : "周"), cell, /5 小时/.test(text) ? "google/5h" : "google/weekly", { quick: true, google: true }); }
    if (!all("#gg-r1b .v3-cell").length) gaps.push({ place: "Google 池", text: words($("#gg-r1b")).slice(0, 80) });
  }
  const t3 = $("#t3-dashboard");
  if (t3 && t3._shown) {
    const supplier = t3.dataset.supplier, range = all("[data-t3-range]").find(b => b.getAttribute("aria-pressed") === "true")?.dataset.t3Range, interval = words($("#t3-interval"));
    const other = /显示上一范围/.test(interval), want = new RegExp(`^t3/${supplier}/${other ? "\\w+" : range}$`), more = { group: "t3", note: interval, otherRange: other };
    const total = $("#t3-total");
    part("T3 总量", total, want, { ...more, zero: /^0$/, zeroKey: `t3/${supplier}/${range}` });
    for (const el of all("#t3-model-list .t3-row-tokens")) part("T3 模型", el, want, more);
    part("T3 分项", $("#t3-breakdown"), want, more);
    if (supplier === "anthropic") part("T3 核对", $("#t3-overlap"), /^(overlap-t3|t3)\//, {});
    if (supplier === "google") for (const line of limitRows(all)) { const text = words(line); if (/剩|已重置/.test(text)) row("T3 额度 " + (/5 小时/.test(text) ? "5 小时" : "周"), line, /5 小时/.test(text) ? "google/5h" : "google/weekly", { google: true, limits: true }); }
  }
  if (view === "deepseek") {
    const keys = ["today", "yesterday", "48h", "7d", "30d", "90d", "all"], buttons = all("#ds-periods button");
    buttons.forEach((button, i) => part("DeepSeek " + keys[i], button.querySelector("strong"), new RegExp(`^usage/deepseek/${keys[i]}$`), { group: "deepseek", day: i < 2, zero: /^0$/, zeroKey: "usage/deepseek/" + keys[i] }));
    const on = keys[buttons.findIndex(button => button.getAttribute("aria-pressed") === "true")];
    part("DeepSeek 选中周期", $("#ds-period"), new RegExp(`^usage/deepseek/${on}$`), { group: "deepseek", day: ["today", "yesterday"].includes(on) });
    part("DeepSeek 明细", $("#ds-detail tbody td:last-child"), new RegExp(`^usage/deepseek/${on}$`), { group: "deepseek", day: ["today", "yesterday"].includes(on) });
  }
  return { view, claims, gaps, scope, slot, chosen, notes: { label: words($("#provider-reading-label")), read: hiddenWords($("#claude-read-status")), fresh: words($("#provider-freshness")), health: words($("#provider-health")), pools: words($("#claude-pools .claude-pool-head") ?? $("#claude-pools")), card: hiddenWords($("#claude-forecast-status")), google: words($("#gg-r1a .card-head")) + " " + words($("#gg-r1b .card-head")), exact: words($("#claude-exact")).slice(0, 60), t3: hiddenWords($("#t3-notice")), ds: words($("#ds-status") ?? $("#t3-notice")) } };
}
// The smallest parts of the list of limits that hold one window each.
const limitRows = all => all("#t3-limit-readings *").filter(el => /7 天|5 小时/.test(words(el)) && !(/7 天/.test(words(el)) && /5 小时/.test(words(el)))).filter((el, i, list) => !list.some(other => other !== el && other.contains(el)));
const hiddenWords = el => el && !el.classList.contains("sr-only") && !el.hidden ? el.textContent.trim() : "";

// What must hold at any moment, whatever happened before.
export function wrongs(seen, service, before, allowed, { told = new Map(), shownFor = 0 } = {}) {
  const out = [], add = (kind, place, detail) => out.push({ kind, place, detail });
  const fresh = claim => (claim.google || claim.entry.key.includes("/google/") ? 17 : 15) * minute;
  const values = new Map();
  for (const c of seen.claims) {
    const { key, value } = c.entry, quota = /^(quota|used)\//.test(key);
    if (!c.right) { add("别处的数", c.place, `${c.form} 是 ${key} | ${c.text.slice(0, 120)}`); continue; }
    if (quota && c.live) {
      if (now() - c.entry.at >= fresh(c) + 1000) add("旧读数当成当前", c.place, `${c.form} 读于 ${stamp(c.entry.at)}，现在 ${stamp(now())} | ${c.text.slice(0, 120)}`);
      if (c.entry.reset <= now() - 1000) add("过了重置仍当成当前", c.place, `${c.form} 应于 ${stamp(c.entry.reset)} 重置，现在 ${stamp(now())} | ${c.text.slice(0, 120)}`);
    }
    if (c.row && c.over && quota && c.entry.reset > now() && key.startsWith("quota/")) add("没到重置却说已重置", c.place, `${c.form} 重置在 ${stamp(c.entry.reset)}，现在 ${stamp(now())} | ${c.text.slice(0, 140)}`);
    if (c.row && !c.live && !c.over && key.startsWith("quota/") && /上次/.test(c.text) && !c.text.includes(stamp(c.entry.at))) add("上次的数没写对时间", c.place, `${c.form} 读于 ${stamp(c.entry.at)} | ${c.text.slice(0, 140)}`);
    if (c.group) { const id = c.group + " " + key, last = values.get(id); if (last && last.value !== value) add("同一个数两处不同", c.place + " / " + last.place, `${last.form} 与 ${c.form} | ${key}`); else values.set(id, { value, place: c.place, form: c.form }); }
  }
  // A count that was replaced more than a minute ago, on a page that has been open for a minute, says that it is not the latest.
  if (shownFor > minute && !allowed.has("epoch")) for (const c of seen.claims) {
    if (!c.right || !c.group || c.entry.rev === undefined || now() - service.replacedAt(c.entry.rev) < (c.group === "ledger" ? 1 : 2.5) * minute || service.counts.get(c.entry.key)?.value === c.entry.value && service.counts.get(c.entry.key).rev === service.rev) continue;
    const n = seen.notes, marks = { ledger: [n.read, n.pools, n.exact, n.fresh], scheme: [n.health, n.fresh], google: [n.health, n.fresh, n.google], t3: [n.t3, n.fresh, c.note], deepseek: [n.ds, n.health] }[c.group].join(" ");
    if (!/失败|中断|上次|读数|较慢|更新中|更新较慢|回放|确认|仍在|过期|暂缺|不可用|正在更新|后台|未核|等待|暂无/.test(marks)) add("旧数没有任何标记", c.place, `${c.form} 在 ${stamp(service.replacedAt(c.entry.rev))} 已被取代，现在 ${stamp(now())} | ${marks.slice(0, 140)}`);
  }
  // A count that was replaced more than five minutes ago says so at once, also on a page that has only just been opened.
  if (!allowed.has("epoch")) for (const c of seen.claims) {
    if (!c.right || c.group !== "ledger" || c.entry.rev === undefined || now() - service.replacedAt(c.entry.rev) < 5 * minute || service.counts.get(c.entry.key)?.value === c.entry.value && service.counts.get(c.entry.key).rev === service.rev) continue;
    if (!/失败|中断|上次|读数|较慢|更新中|回放|确认|仍在/.test(seen.notes.read + (/账本/.test(seen.notes.label) ? seen.notes.fresh : ""))) add("几分钟前的数没写时间", c.place, `${c.form} 在 ${stamp(service.replacedAt(c.entry.rev))} 已被取代，现在 ${stamp(now())} | 顶上 ${seen.notes.label} ${seen.notes.fresh} | 状态行 ${seen.notes.read}`);
  }
  for (const c of seen.claims) if (c.right && c.entry.civil && c.entry.civil !== new Date(now()).toDateString()) add("前一天的数写成今日或昨日", c.place, `${c.form} 是 ${c.entry.civil} 的，现在 ${new Date(now()).toLocaleString("zh-CN")} | ${c.text.slice(0, 100)}`);
  // What has arrived is drawn.
  for (const c of seen.claims) {
    if (!c.right) continue;
    const feed = c.quick && !c.card ? c.google ? "observations" : "scheme" : c.group === "scheme" ? "scheme" : ["google", "deepseek"].includes(c.group) ? "overview" : null;
    if (!feed) continue;
    const quota = c.entry.key.startsWith("quota/"), last = told.get(feed + " " + c.entry.key);
    if (!last || c.entry.key.startsWith("used/")) continue;
    if (quota ? last.value.at > c.entry.at : last.value > c.entry.value) add("收到了更新的却没画", c.place, `${c.form} | 已到 ${quota ? last.value.left + "%" : last.value} 于 ${stamp(last.at)} | ${c.text.slice(0, 100)}`);
  }
  // One row: the used and the left percentage must be of one reading, unless the other one is named as what the source reported.
  const rows = new Map();
  for (const c of seen.claims) if (c.row && c.right) rows.set(c.place, [...(rows.get(c.place) ?? []), c]);
  for (const [place, list] of rows) { const left = list.find(c => c.entry.key.startsWith("quota/")), used = list.find(c => c.entry.key.startsWith("used/")); if (left && used && left.entry.rev !== used.entry.rev && !/原报/.test(left.text)) add("剩余和已用不是同一次读数", place, left.text.slice(0, 160)); }
  // A card: the tokens must belong to the percentage beside them.
  const cards = new Map();
  for (const c of seen.claims) if (c.card && c.right) cards.set(c.place, [...(cards.get(c.place) ?? []), c]);
  for (const [place, list] of cards) { const tokens = list.find(c => !c.share), left = list.filter(c => c.share); if (tokens && left.length && !left.some(c => tokens.entry.key.endsWith("/" + c.entry.value))) add("Token 与比例不是一对", place, list[0].text.slice(0, 160)); }
  // The account named on the page is the chosen one.
  if (seen.view === "anthropic" && seen.scope && ![undefined, "current"].includes(seen.chosen) && seen.scope !== seen.chosen) add("账本不是所选账户", "账本", `选了 ${slotOf(seen.chosen)}，显示 ${seen.slot}`);
  if (before && before.view === seen.view) {
    const sameScope = before.scope === seen.scope, sameChoice = sameScope && before.chosen === seen.chosen, mine = new Map(seen.claims.map(c => [c.place + " " + c.entry.key, c]));
    for (const old of before.claims) {
      if (!old.right) continue;
      const { key, value } = old.entry, ledger = /^(ledger|timeline|sessions|overlap)\//.test(key), match = mine.get(old.place + " " + key);
      if (match) {
        if (/^(quota|used)\//.test(key) ? match.entry.at < old.entry.at : match.entry.value !== 0 && value !== 0 && match.entry.value < value && !allowed.has("boot"))
          add("更旧的数盖掉更新的", old.place, `${old.form} -> ${match.form} | ${key}`);
        continue;
      }
      // Gone. Is there a reason?
      if (allowed.has("epoch") || allowed.has("boot") || ledger && !sameScope || /^额度卡/.test(old.place) && !sameChoice) continue;
      if (service.zero.has(key)) continue;
      if (old.day && allowed.has("day")) continue;
      if (/^(quota|used|convert)\//.test(key)) {
        const meter = key.split("/").slice(1, 3).join("/"), r = service.readings[meter];
        if (key.startsWith("used/") || allowed.has("off " + meter) || allowed.has("who " + meter.split("/")[0]) || old.entry.reset <= now() || !r) continue;
        const now_ = seen.claims.some(c => c.place === old.place && c.right) ;
        if (now_) continue;
        if (key.startsWith("convert/")) { const share = seen.claims.some(c => c.place === old.place); if (share) continue; }
        // The meter has begun a new period and its page part names that.
        if (r.reset <= now()) continue;
        add("数字消失", old.place, `${old.form} | 现在：${(seen.gaps.find(g => g.place === old.place)?.text ?? "整块没有了").slice(0, 120)}`);
        continue;
      }
      if (old.otherRange || allowed.has("range " + key.split("/")[0]) ) { if (seen.claims.some(c => c.place === old.place && c.right)) continue; }
      if (allowed.has("empty " + key) || allowed.has("empty " + key.replace(/^(\w+)\/\w+\//, "$1/"))) continue;
      const other = seen.claims.find(c => c.place === old.place && c.right);
      if (other && (other.otherRange || old.otherRange || other.entry.key !== key)) continue;
      add("数字消失", old.place, `${old.form}（${key}） | 现在：${(seen.gaps.find(g => g.place === old.place)?.text ?? "整块没有了").slice(0, 140)}`);
    }
  }
  return out;
}

// After some minutes of a healthy service nothing may be missing, old or marked as failed.
export function unsettled(seen, service) {
  const out = [], add = (kind, place, detail) => out.push({ kind, place, detail });
  for (const gap of seen.gaps) {
    if (/包含全部本机用量|无响应记录|没有原生响应|未生效|近 30 天未记录响应|还没有 Claude Code|所选范围没有|无活跃|没有进行中|已重置/.test(gap.text)) continue;
    add("恢复后仍缺数", gap.place, gap.text.slice(0, 120));
  }
  for (const c of seen.claims) {
    if (!c.right) continue;
    const { key, value } = c.entry;
    if (/^(quota|used)\//.test(key)) { const meter = key.slice(key.indexOf("/") + 1), r = service.readings[meter]; if (r && c.entry.rev < r.rev && r.at < now() - 2 * minute && !service.conflict.has(meter)) add("恢复后仍是旧数", c.place, `${c.form} | ${c.text.slice(0, 120)}`); continue; }
    if (key.startsWith("convert/")) continue;
    const kept = service.counts.get(key);
    if (kept && kept.rev === service.rev && kept.value !== value && value !== 0) add("恢复后仍是旧数", c.place, `${c.form} 应为 ${kept.value} | ${key}`);
  }
  for (const [name, text] of Object.entries(seen.notes)) if (/失败|中断|较慢|仍在读取|未收到|正在确认|未确认|不匹配|不一致|正在读取/.test(text) && (seen.view === "anthropic" ? ["read", "fresh", "health", "pools", "card", "exact"] : seen.view === "deepseek" ? ["ds", "fresh", "health"] : ["t3", "fresh", "health"]).includes(name)) add("恢复后仍写着出错或等待", name, text.slice(0, 120));
  return out;
}
void KEY; void METERS; void hour; void day; void at;
