import { glanceReason } from "../../t3-dashboard.js";
import { liveMeteredQuote } from "../../openai-capacity.js?v=point4";
import { paintSlot } from "../../paint-slot.js";
import { basisText, claudeLimit, codexLimit, leftText, quotaWords } from "../../quota-figures.js";
import { countOf } from "../../usage-hold.js";

const providers = { openai: "OpenAI", anthropic: "Anthropic", google: "Google" };
const usageProviders = { ...providers, deepseek: "DeepSeek" };
const openaiModels = { "gpt-6.3-astra": "GPT-6.3 Astra", "gpt-6.2-sol": "GPT-6.2 Sol" };
const periods = { today: "今日", yesterday: "昨日", "7d": "近 7 天", "30d": "近 30 天", all: "全部历史" };
const count = n => Number.isSafeInteger(n) && n >= 0;
const join = values => [...new Set(values.filter(Boolean))].join("；");
const overviewReasons = new Map(Object.entries({
  balance_unavailable: "未取得当前额度", mapping_unavailable: "未取得模型绑定依据",
  native_coverage_unknown: "原生来源覆盖待确认", pending_usage: "部分用量待核",
  estimate_unavailable: "估算未取得", t3_overlap_excluded: "T3 重叠记录未计入",
  undated_turn: "无时间记录未计入", t3_hourly_buckets: "T3 仅有小时桶",
  refresh_pending: "正在刷新快照", refresh_failed: "刷新失败，沿用上次有效快照",
  inactive: "已停用", withdrawn: "来源已撤回读数", model_unknown: "未报告模型名称",
  read_failed: "本机缓存读取失败", ambiguous_pool: "无法区分同名额度池",
  no_proven_binding: "池与模型对应未证",
}));
const reason = code => overviewReasons.get(code) ?? glanceReason(code);
const reasons = (codes, fallback) => join((codes ?? []).map(reason)) || fallback;

function clocks(timeZone) {
  const day = new Intl.DateTimeFormat("en-US", { timeZone, month: "2-digit", day: "2-digit" });
  const time = new Intl.DateTimeFormat("zh-CN", { timeZone, hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
  const clock = at => Number.isFinite(Date.parse(at)) ? time.format(Date.parse(at)) : "";
  const stamp = at => {
    const t = Date.parse(at);
    return Number.isFinite(t) ? day.format(t) + " " + time.format(t) : "";
  };
  const today = at => day.format(Date.parse(at)) === day.format(Date.now());
  return { clock, stamp, reset: at => stamp(at) || reason("no_reset"),
    seen: at => clock(at) && (today(at) ? clock(at) : stamp(at)) };
}

const formatUsd = n => {
  if (!Number.isFinite(n) || n < 0) return "";
  if (n >= 1000) return "$" + Math.round(n).toLocaleString("en-US");
  if (n >= 10) return "$" + Math.round(n);
  return "$" + n.toFixed(1);
};

// DeepSeek has measured usage, not a subscription meter. Use the very same
// snapshot as the overview totals and never add the cached portion a second time.
export function deepSeekSummary(ctx) {
  const { format, cards } = ctx;
  const esc = cards.escHtml;
  const period = key => ctx.panel?.usage?.find(row => row.period === key);
  const part = row => row?.parts?.find(p => p.provider === "deepseek");
  const day = period("today"), today = part(day), recent = part(period("48h"));
  const share = count(today?.exact) && count(day?.exact) && day.exact > 0 && today.exact <= day.exact
    ? 100 * today.exact / day.exact : null;
  const value = n => count(n) ? format.formatTokens(n) : "—";
  const exact = n => count(n) ? n.toLocaleString("zh-CN") + " Token" : "未取得完整计数";
  function byLane(source, keys) {
    const rows = (source?.details ?? []).filter(d => keys.includes(d.channel));
    if (!rows.length) return source?.coverage === "complete" && count(source?.exact) ? 0 : null;
    return rows.some(d => count(d.exact)) ? rows.reduce((v, d) => v + (count(d.exact) ? d.exact : 0), 0) : null;
  }
  const header = `<div class="v4-col-meter" data-brand="deepseek">
    <div class="balance-overview ts-balance-overview">
      <div class="balance-meter">
        ${cards.renderBalanceRing({ usageSharePercent: share })}
        <div><strong>今日占比 ${esc(leftText(share) ?? "—")}</strong><span>V4.1 Flash 1214</span></div>
      </div>
      <div class="balance-reset v4-ds-reading"><span>今日已核</span><b aria-label="${esc(exact(today?.exact))}">${esc(value(today?.exact))} Token</b></div>
    </div>
    <div class="v4-usd-note v4-ds-note"><span>近 48 小时已核 ${esc(value(recent?.exact))} Token</span>
      <button type="button" class="v4-ds-open" aria-label="查看 DeepSeek 五路用量明细">明细</button></div>
  </div>`;
  const group = (name, keys, seriesClass) => {
    const total = byLane(today, keys);
    return cards.renderHeroModelCard({
      provider: "deepseek", label: name, seriesClass, badgeText: keys.length + " 条线路",
      primaryLabel: "今日已核 Token", primaryValue: value(total), primaryExact: exact(total),
      secondaryLabel: "近 48 小时", secondaryValue: value(byLane(recent, keys)),
      statusItems: keys.map(key => {
        const n = byLane(today, [key]);
        return { label: key, value: value(n), exact: exact(n) };
      }),
    });
  };
  return { header, body: group("Ollama", ["O1", "O2"], "model-7") + group("OpenCode", ["G1", "G2", "G3"], "model-9") };
}

// Every percentage here is a figure of quota-figures.js. The conversions tell what it is worth.
function meters(ctx, now) {
  const { figures, conversions } = ctx;
  const label = minutes => minutes % 1440 ? minutes / 60 + " 小时" : minutes === 10080 ? "7 天周窗" : minutes / 1440 + " 天";
  const meter = (figure, more) => {
    const made = conversions.of(figure, more);
    return { figure, made, models: made?.models ?? [], windowLabel: figure && label(figure.minutes),
      awaited: ctx.heroStatus !== "failed" && conversions.awaited(figure) };
  };
  // The confirmed reading of /live brings its own conversion, some seconds before the reply does.
  const live = ctx.liveQuota, point = liveMeteredQuote(live, now), lead = codexLimit(figures);
  const openai = meter(lead, point ? [{ ...point, remainingPercent: live.remainingPercent, observedAt: live.lead.observedAt, resetsAt: live.lead.resetsAt }] : []);
  openai.windowLabel = lead ? lead.minutes === 10080 ? "7 天主窗" : label(lead.minutes) + "主窗" : "主窗";
  // Of a week that is Fable's alone there is no conversion.
  const personal = meter(claudeLimit(figures, "personal")), own = claudeLimit(figures, "personal", "fable");
  const fable = own === personal.figure ? personal : { ...meter(own), windowLabel: "7 天 Fable 池", awaited: false };
  return { openai, personal, fable, school: meter(claudeLimit(figures, "school")),
    ggWk: meter(figures.get("google.gemini.7d")), gg5h: meter(figures.get("google.gemini.5h")) };
}

function renderProviderMatrix(slotEl, ctx, dates) {
  const { openai: oa, personal, fable, school, ggWk, gg5h } = meters(ctx, Date.now());
  const { cards, format } = ctx;
  const esc = cards.escHtml;
  const waiting = ctx.heroEstimates === null && ctx.heroStatus !== "failed";
  const approx = n => count(n) ? "约 " + format.formatTokens(n) : "未换算";
  const words = meter => quotaWords(meter.figure, dates.seen);
  const readAt = meter => ["current", "idle"].includes(meter.figure?.state) ? dates.seen(meter.figure.readAt) + " 读数" : "";
  const resetText = ({ figure }) => figure?.resetsAt && words({ figure }).shown ? dates.reset(figure.resetsAt) : "";
  // A conversion names the percentage it was made from. Unless that is the one on the card, also its time.
  const madeAt = ({ figure, made }) => basisText(figure, made, dates.seen);
  const usdNote = (meter, left, round) => (meter.made.same ? "" : `（按 ${madeAt(meter)}）`) + `余 ${formatUsd(left)} / 整轮 ${formatUsd(round)}`;
  const usdOf = meter => Number.isFinite(meter.made?.apiRefLeftUsd) && Number.isFinite(meter.made.apiRefRoundUsd)
    ? usdNote(meter, meter.made.apiRefLeftUsd, meter.made.apiRefRoundUsd) : "";
  const usdPair = meter => usdOf(meter) && "预估 API 等价 " + usdOf(meter);
  // Without a conversion of this reading the card says so and shows the percentage alone.
  const fallback = (meter, account = "") => {
    const { shown, text, note } = words(meter);
    return shown ? { primaryLabel: account + "额度剩余", primaryValue: text, secondaryLabel: "预计剩余 Token",
      secondaryValue: meter.awaited ? "换算中" : "未换算" }
      : { primaryLabel: account + "额度剩余", primaryValue: text, secondaryLabel: note ? "重置前" : "", secondaryValue: note };
  };
  // 1. OpenAI Column
  const oaWords = words(oa);
  // Models can consume the same pool at different rates. When round estimates
  // clearly differ, name both instead of one pool-wide figure.
  const oaModel = id => oa.models.find(x => x.modelId === id);
  const aUsd = oaModel("gpt-6.3-astra")?.apiRefRoundUsd, sUsd = oaModel("gpt-6.2-sol")?.apiRefRoundUsd;
  const oaSplit = Number.isFinite(aUsd) && aUsd > 0 && Number.isFinite(sUsd) && sUsd > 0
    && Math.abs(aUsd - sUsd) / Math.max(aUsd, sUsd) >= 0.08;
  const oaUsd = oaSplit
    ? `整轮 API 等值 · Astra ${formatUsd(aUsd)} / Sol ${formatUsd(sUsd)}`
    : usdPair(oa);
  const oaHeader = `<div class="v4-col-meter" data-brand="openai">
    ${cards.renderBalanceOverview({
      remainingPercent: oaWords.shown ? oa.figure.left : null, state: oaWords.ring,
      label: (oaWords.ring === "live" ? "官方剩余 " : "") + oaWords.text,
      meta: [oa.windowLabel, readAt(oa), oaWords.note].filter(Boolean).join(" · "),
      resetsAtLabel: resetText(oa),
    })}
    ${oaUsd ? `<p class="v4-usd-note">${esc(oaUsd)}</p>` : ""}
  </div>`;

  const oaCards = ["gpt-6.3-astra", "gpt-6.2-sol"].map(id => {
    const m = oaModel(id);
    const label = openaiModels[id];
    const hasLeft = count(m?.leftTokens);
    let usdNote = "";
    if (Number.isFinite(m?.apiRefRoundUsd)) {
      const usdDetail = Number.isFinite(m?.apiRefLeftUsd)
        ? `余 ${formatUsd(m.apiRefLeftUsd)} / 整轮 ${formatUsd(m.apiRefRoundUsd)}` : `整轮 ${formatUsd(m.apiRefRoundUsd)}`;
      usdNote = id === "gpt-6.2-sol" && Number.isFinite(m?.weightRatio) && m.weightRatio > 1.05
        ? `约 ${m.weightRatio.toFixed(2)}× 扣量（${usdDetail}）` : `估算（${usdDetail}）`;
    }
    return cards.renderHeroModelCard({
      provider: "openai", modelId: id, label, seriesClass: format.modelSeries(id),
      badgeText: oaWords.shown ? [oa.windowLabel, hasLeft && madeAt(oa)].filter(Boolean).join(" ") : "",
      ...(hasLeft ? { primaryLabel: "预计剩余 Token", primaryValue: approx(m.leftTokens),
        secondaryLabel: "整轮", secondaryValue: approx(m.roundTokens) } : fallback(oa)),
      ringState: "live", ringPercent: null,
      statusNote: [resetText(oa) && `下次重置 ${resetText(oa)}`, usdNote,
        m?.note ?? (oaWords.shown && !hasLeft && ctx.heroEstimates?.openai?.unpriced?.[id])].filter(Boolean).join(" · "),
    });
  }).join("");

  // 2. Anthropic Column (Row 1 = dual-account official meter + USD; Row 2 = Opus dual-account; Row 3 = Fable personal only!)
  const miniAccountRow = (meter, slotLabel) => {
    const { shown, ring, text, note } = words(meter);
    if (!shown) return `<div class="v4-acct-row"><span>${esc(slotLabel)}</span><span class="v4-muted">${esc([text, note].filter(Boolean).join(" · "))}</span></div>`;
    const reset = resetText(meter);
    const meta = [reset ? "重置 " + reset : readAt(meter), note, usdOf(meter)];
    return `<div class="v4-acct-row">
      ${cards.renderBalanceRing({ remainingPercent: meter.figure.left, state: ring, size: 44 })}
      <div class="v4-acct-info">
        <div class="v4-acct-top"><strong>${esc(slotLabel)} ${esc(text)}</strong>
          <span class="ts-provider-pill">${esc(meter.windowLabel)}</span></div>
        <span class="v4-acct-meta">${esc(meta.filter(Boolean).join(" · "))}</span>
      </div>
    </div>`;
  };
  const anHeader = `<div class="v4-col-meter v4-col-meter-an" data-brand="anthropic">
    ${miniAccountRow(personal, "个人")}
    ${miniAccountRow(school, "学校")}
  </div>`;

  const pOpus = personal.models.find(m => m.modelId === "claude-opus-5-6");
  const sOpus = school.models.find(m => m.modelId === "claude-opus-5-6");
  const pFable = fable.models.find(m => m.modelId === "claude-fable-5-2");

  const leadOpus = count(pOpus?.leftTokens) ? pOpus : count(sOpus?.leftTokens) ? sOpus : null;
  const known = meter => (meter.figure?.state ?? "none") !== "none";
  const usingPersonal = leadOpus ? leadOpus === pOpus : words(personal).shown || known(personal) && !words(school).shown;
  const opusAccount = usingPersonal ? personal : school;
  const opusSlot = usingPersonal ? "个人" : "学校";
  const opusFallback = fallback(opusAccount, known(opusAccount) ? opusSlot + " · " : "");
  const leadOpusTag = leadOpus ? `${opusSlot} · ${opusAccount.windowLabel} ${madeAt(opusAccount)}` : "";
  const schoolOpusLine = usingPersonal && words(school).shown
    ? `<div class="v4-peer-acct">
        <span class="v4-peer-label">学校 · ${esc(school.windowLabel)} ${esc(count(sOpus?.leftTokens) ? madeAt(school) : words(school).text)}</span>
        <span class="v4-peer-val">${count(sOpus?.leftTokens)
          ? `余 <strong>${esc(approx(sOpus.leftTokens))}</strong> · 整轮 ${esc(approx(sOpus.roundTokens))}`
          : esc(readAt(school) || words(school).note)}</span>
      </div>` : "";
  const opusMonthlyNote = leadOpus && usingPersonal && count(pOpus.roundTokens) && personal.figure.minutes === 10080
    ? ` <span class="v4-muted">（折合 30 天约 ${esc(format.formatTokens(Math.round(pOpus.roundTokens * 30 / 7)))}）</span>` : "";
  const opusCard = `<article class="balance-feature ts-hero-card ${esc(format.modelSeries("claude-opus-5-6"))}" data-provider="anthropic" data-model-id="claude-opus-5-6">
    <h3><i class="model-dot" aria-hidden="true"></i><span>Opus 5.6</span>${schoolOpusLine ? '<span class="ts-provider-pill">个人 + 学校</span>' : leadOpusTag ? `<span class="ts-provider-pill">${esc(leadOpusTag)}</span>` : ""}</h3>
    <div class="ts-hero-reading">
      <div class="balance-forecast">
        <span>${esc(leadOpus ? `预计剩余 Token（${leadOpusTag}）` : opusFallback.primaryLabel)}</span>
        <strong class="balance-primary">${esc(leadOpus ? approx(leadOpus.leftTokens) : opusFallback.primaryValue)}</strong>
      </div>
    </div>
    <div class="balance-total"><span>${leadOpus ? "整轮" : opusFallback.secondaryLabel}</span><strong class="balance-full">${esc(leadOpus ? approx(leadOpus.roundTokens) : opusFallback.secondaryValue)}</strong>${opusMonthlyNote}</div>
    ${schoolOpusLine}
  </article>`;

  const fableWeightNote = Number.isFinite(pFable?.weightRatio) && pFable.weightRatio > 1.05
    ? ` · 约 ${pFable.weightRatio.toFixed(2)}× 扣量（整轮 ${formatUsd(pFable.apiRefRoundUsd)}）` : "";
  const fableCard = cards.renderHeroModelCard({
    provider: "anthropic", modelId: "claude-fable-5-2", label: "Fable 5.2",
    seriesClass: format.modelSeries("claude-fable-5-2"),
    badgeText: words(fable).shown
      ? `仅个人 · ${fable.windowLabel} ${count(pFable?.leftTokens) ? madeAt(fable) : leftText(fable.figure.left)}` : "仅个人号",
    ...(count(pFable?.leftTokens) ? { primaryLabel: "预计剩余 Token", primaryValue: approx(pFable.leftTokens),
      secondaryLabel: "整轮", secondaryValue: approx(pFable.roundTokens) } : fallback(fable, "个人 · ")),
    ringState: "live", ringPercent: null,
    statusNote: resetText(fable) ? `下次重置 ${resetText(fable)} · 个人专属${fableWeightNote}` : "",
  });

  // 3. Google Column (Row 1 = Official Weekly primary + 5h secondary; Row 2 = Gemini 4 Neon Weekly; Row 3 = Gemini 4 Neon 5h)
  const ggLead = words(ggWk).shown || !words(gg5h).shown ? ggWk : gg5h, ggWords = words(ggLead);
  // Each window with its own state. Both are read together: one time stands for both unless one of them says its own.
  const ggMeta = [
    ...[["周窗", ggWk], ["5 小时", gg5h]].map(([name, meter]) => known(meter) && [name, words(meter).text, words(meter).note].filter(Boolean).join(" ")),
    readAt(ggLead),
  ].filter(Boolean).join(" · ");
  const ggUsd = usdPair(ggLead);
  const used = countOf(ctx.panel, "google", "48h", dates.seen);
  const ggNote = [ggUsd, used && `近 48 小时已用 ${format.formatTokens(used.exact)}`, used?.note].filter(Boolean).join(" · ");
  const ggHeader = `<div class="v4-col-meter" data-brand="google">
    ${cards.renderBalanceOverview({
      remainingPercent: ggWords.shown ? ggLead.figure.left : null, state: ggWords.ring,
      label: (ggWords.ring === "live" ? "官方剩余 " : "") + ggWords.text,
      meta: ggMeta, resetsAtLabel: resetText(ggLead),
    })}
    ${ggNote ? `<p class="v4-usd-note">${esc(ggNote)}</p>` : ""}
  </div>`;

  const ggWinCard = (win, modelLabel, seriesId, accent) => cards.renderHeroModelCard({
    provider: "google", modelId: seriesId, label: modelLabel,
    seriesClass: format.modelSeries(seriesId),
    accentVar: accent,
    badgeText: words(win).shown ? `${win.windowLabel} ${count(win.made?.leftTokens) ? madeAt(win) : leftText(win.figure.left)}` : "",
    ...(count(win.made?.leftTokens) ? { primaryLabel: `预计剩余 Token（${win.windowLabel}）`, primaryValue: approx(win.made.leftTokens),
      secondaryLabel: "整轮", secondaryValue: approx(win.made.roundTokens) } : fallback(win)),
    ringState: "live", ringPercent: null,
    statusNote: [resetText(win) && `下次重置 ${resetText(win)}`, usdOf(win)].filter(Boolean).join(" · "),
  });

  const ggCards = ggWinCard(ggWk, "Gemini 4 Neon", "gemini-4-neon", "var(--series-google)")
    + ggWinCard(gg5h, "Gemini 4 Neon · 5 小时", "gemini-4-neon", "");

  const ds = deepSeekSummary(ctx);
  const col = (brand, title, header, body) => `<section class="v4-col" data-brand="${brand}" aria-labelledby="v4-col-${brand}">
    <h3 id="v4-col-${brand}">${esc(title)}</h3>
    ${header}
    <div class="v4-col-models balance-spotlight">${body}</div>
  </section>`;

  const restoreFocus = slotEl.ownerDocument?.activeElement?.matches?.(".v4-ds-open")
    && slotEl.contains(slotEl.ownerDocument.activeElement);
  const changed = paintSlot(slotEl, `<div class="card-head v4-head">
      <h2 id="ov-r1a-h">主力模型</h2>
      ${waiting ? '<span class="v4-muted" role="status">正在换算 Token</span>' :
        ctx.heroStatus === "failed" ? '<span class="v4-muted" role="status">换算更新失败 · 稍后重试</span>' : ""}
    </div>
    <div class="v4-matrix"${waiting ? " data-awaiting-quotes" : ""}>
      ${col("openai", "OpenAI", oaHeader, oaCards)}
      ${col("anthropic", "Anthropic", anHeader, opusCard + fableCard)}
      ${col("google", "Google", ggHeader, ggCards)}
      ${col("deepseek", "DeepSeek", ds.header, ds.body)}
    </div>`);
  if (!changed) return { dispose() {} };
  const open = slotEl.querySelector?.(".v4-ds-open");
  if (restoreFocus) open?.focus({ preventScroll: true });
  open?.addEventListener("click", () => {
    const tab = slotEl.ownerDocument.querySelector('#provider-switch [data-provider="deepseek"]');
    tab?.click();
    tab?.focus({ preventScroll: true });
  });
  return { dispose() {} };
}

export function renderHeroModels(slotEl, ctx) {
  return renderProviderMatrix(slotEl, ctx, clocks(ctx.tz));
}

function usageData(ctx) {
  const { panel, format } = ctx;
  const calendar = new Intl.DateTimeFormat("en-CA", { timeZone: ctx.tz, dateStyle: "short" });
  const today = calendar.format(Date.now());
  // Check the published civil-day boundary, not a rolling 24-hour interval.
  function current(p) {
    if (p.period !== "today" && p.period !== "yesterday") return true;
    const midnight = Date.parse(p.period === "today" ? p.from : p.to);
    return Number.isFinite(midnight) && calendar.format(midnight) === today && calendar.format(midnight - 1) !== today;
  }
  const compact = n => count(n) ? format.formatTokens(n) : "未核";
  const exact = n => count(n) ? format.number(n) : "未核";
  return Object.entries(periods).map(([periodKey, label]) => {
    const row = panel.usage.find(item => item.period === periodKey);
    const outdated = row && !current(row);
    const p = outdated ? null : row;
    const daily = periodKey === "today" || periodKey === "yesterday";
    const delta = p?.openaiEstimatedDelta;
    const rows = Object.entries(usageProviders).map(([provider, name]) => {
      const part = p?.parts.find(item => item.provider === provider);
      return { provider, label: name, tokens: part?.exact, value: daily ? compact(part?.exact) : exact(part?.exact),
        exact: exact(part?.exact),
        color: provider === "deepseek" ? "var(--series-deepseek, #5186f8)" : `var(--series-${provider})` };
    });
    const complete = p?.coverage === "complete" && count(p.exact)
      && Object.keys(usageProviders).every(id => p.parts.some(part => part.provider === id
        && count(part.exact) && part.coverage !== "unavailable" && part.coverage !== "partial"));
    const coverage = complete ? "完整覆盖" : count(p?.exact) ? "部分覆盖" : "无已核用量";
    const notes = p ? [reasons(p.reasons), ...p.parts.map(part =>
      part.reasons?.length ? (usageProviders[part.provider] ?? part.provider) + "：" + reasons(part.reasons) : "")] :
      [outdated ? "等待本地日界更新" : reasons(panel.reasons, "本周期未取得读数")];
    return {
      periodKey, label, daily, complete, outdated, available: count(p?.exact), tokens: p?.exact,
      primaryValue: compact(p?.exact), totalExact: exact(p?.exact), rows,
      deltaNote: count(delta) ? "+估 " + compact(delta) : "估算未取得",
      deltaExact: count(delta) ? "OpenAI +估 " + exact(delta) + "（未计入）" : "OpenAI 估算未取得",
      coverageNote: join([coverage, ...notes]),
    };
  });
}

// Shares describe only the published exact total. Unknown parts and a zero
// denominator have no proportions; the table still shows each actual reading.
function addProportions(card, period) {
  const { rows, tokens } = period;
  if (!count(tokens) || !tokens || !rows.every(row => count(row.tokens))
      || rows.reduce((sum, row) => sum + row.tokens, 0) !== tokens) return;
  const bar = card.ownerDocument.createElement("div");
  bar.className = "v4-proportions";
  bar.setAttribute("aria-hidden", "true");
  for (const row of rows) {
    const part = card.ownerDocument.createElement("i");
    part.dataset.provider = row.provider;
    part.style.flexGrow = String(row.tokens);
    part.style.backgroundColor = row.color;
    bar.append(part);
  }
  card.append(bar, card.querySelector(".ts-provider-list"));
}

function positionPanel(pop, button, slot, view) {
  const bounds = slot.getBoundingClientRect();
  const left = Math.max(12, bounds.left + 8);
  const right = Math.min(view.innerWidth - 12, bounds.right - 8);
  pop.style.maxWidth = Math.max(0, right - left) + "px";
  const rect = button.getBoundingClientRect();
  const { width, height } = pop.getBoundingClientRect();
  const above = rect.top >= height + 18;
  const x = rect.left + (rect.width - width) / 2;
  const y = above ? rect.top - height - 6 : rect.bottom + 6;
  button.dataset.v4Side = above ? "above" : "below";
  pop.style.left = Math.max(left, Math.min(x, right - width)) + "px";
  pop.style.top = Math.max(12, Math.min(y, view.innerHeight - height - 12)) + "px";
}

export function renderUsageSummary(slotEl, ctx) {
  const { cards, panel } = ctx;
  const doc = slotEl.ownerDocument;
  const view = doc.defaultView;
  const data = usageData(ctx);
  const complete = data.every(p => p.complete);
  const available = data.some(p => p.available);
  const coverage = !available ? "无已核用量" : complete ? "完整覆盖" : "部分覆盖";
  const status = !available ? coverage : complete ? "已核用量" : "已核用量 · 部分覆盖";
  const dayNotice = data.some(p => p.outdated) ? " · 等待本地日界更新" : "";
  const renderPeriod = p => cards.renderUsagePeriodCard({
    periodKey: p.periodKey, label: p.label, primaryValue: p.primaryValue,
    exactDetail: p.daily ? p.totalExact : "", deltaNote: p.deltaNote,
    rows: p.daily ? p.rows : [], interactive: !p.daily,
  });
  slotEl.innerHTML = `<div class="card-head v4-head">
    <h2 id="ov-r1b-h">Token 用量总览</h2><span class="v4-status">${status}</span>
  </div>
  <div class="v4-strip usage-summary-strip${available ? "" : " v4-empty"}">
    <div class="v4-daily usage-summary-periods">${data.filter(p => p.daily).map(renderPeriod).join("")}</div>
    <div class="v4-long usage-summary-periods">${data.filter(p => !p.daily).map(renderPeriod).join("")}</div>
    <p class="v4-foot">${coverage}${dayNotice} · +估 仅指 OpenAI，未计入合计</p>
  </div>
  <div id="ov-r1b-band" class="v4-pop" popover="manual" tabindex="-1"></div>`;

  for (const p of data) {
    if (p.daily) addProportions(slotEl.querySelector(`[data-period="${p.periodKey}"]`), p);
  }
  const pop = slotEl.querySelector("#ov-r1b-band");
  const buttons = new Map();
  for (const button of slotEl.querySelectorAll("button[data-period]")) {
    const period = button.dataset.period;
    const p = data.find(row => row.periodKey === period);
    buttons.set(period, button);
    button.setAttribute("aria-controls", "ov-r1b-band");
    button.setAttribute("aria-label", `${p.label} · 精确 ${p.totalExact} · ${p.deltaExact} · 供应商明细`);
  }

  const controller = new AbortController();
  const { signal } = controller;
  let opened = null;
  let pinned = null;
  const trigger = target => target?.closest?.("button[data-period]");
  const inside = target => (slotEl.contains(target) && trigger(target)) || pop.contains(target);
  const position = () => { if (opened) positionPanel(pop, opened, slotEl, view); };
  function mark(button, active) {
    button.setAttribute("aria-expanded", String(active));
    button.toggleAttribute("data-open", active);
    if (!active) delete button.dataset.v4Side;
  }
  function close() {
    pinned = null;
    if (!opened) return;
    mark(opened, false);
    opened = null;
    if (pop.matches(":popover-open")) pop.hidePopover();
  }
  function show(button, pin = false) {
    if (!button || (pinned && !pin) || typeof pop.showPopover !== "function" || slotEl.closest("[hidden]")) return;
    if (button !== opened) {
      const p = data.find(item => item.periodKey === button.dataset.period);
      pop.innerHTML = cards.renderUsageBreakdownPanel({
        periodLabel: p.label, totalExact: p.totalExact, deltaNote: p.deltaExact,
        rows: p.rows, coverageNote: p.coverageNote,
      });
      if (opened) mark(opened, false);
      if (!pop.matches(":popover-open")) pop.showPopover();
      opened = button;
      mark(opened, true);
      position();
    }
    if (pin) pinned = button;
  }
  const outside = event => { if (opened && !inside(event.target)) close(); };
  function escape(event) {
    if (event.key !== "Escape" || !opened) return;
    event.preventDefault();
    if (pop.contains(doc.activeElement)) opened.focus({ preventScroll: true });
    close();
  }

  // Replacing the strip destroys its old buttons. Restore focus before
  // listening for previews, so an Escape-dismissed reading stays dismissed.
  const focus = buttons.get(slotEl.dataset.v4Focus);
  const restore = buttons.get(slotEl.dataset.v4Pinned);
  delete slotEl.dataset.v4Focus;
  delete slotEl.dataset.v4Pinned;
  focus?.focus({ preventScroll: true });
  if (restore) show(restore, true);

  slotEl.addEventListener("pointerover", event => {
    const button = trigger(event.target);
    if (event.pointerType !== "touch" && button && !button.contains(event.relatedTarget)) show(button);
  }, { signal });
  slotEl.addEventListener("pointerout", event => {
    if (event.pointerType === "touch" || pinned || inside(event.relatedTarget)) return;
    if (opened && opened !== doc.activeElement) close();
  }, { signal });
  slotEl.addEventListener("focusin", event => show(trigger(event.target)), { signal });
  slotEl.addEventListener("focusout", event => {
    if (!inside(event.relatedTarget)) close();
  }, { signal });
  // Native buttons dispatch one click for Enter, Space, mouse or touch.
  slotEl.addEventListener("click", event => {
    const button = trigger(event.target);
    if (button) button === pinned ? close() : show(button, true);
  }, { signal });
  slotEl.addEventListener("keydown", escape, { signal });
  doc.addEventListener("keydown", escape, { signal });
  doc.addEventListener("pointerdown", outside, { signal, capture: true });
  doc.addEventListener("click", outside, { signal, capture: true });
  view.addEventListener("resize", position, { signal });
  view.addEventListener("scroll", position, { signal, capture: true });

  return {
    deactivate: close,
    dispose() {
      if (signal.aborted) return;
      controller.abort();
      if (panel.header?.bootId === ctx.panel.header?.bootId && panel.header?.scopeEpoch === ctx.panel.header?.scopeEpoch
          && !slotEl.closest("[hidden]")) {
        const current = trigger(doc.activeElement);
        if (current && slotEl.contains(current)) slotEl.dataset.v4Focus = current.dataset.period;
        if (pinned) slotEl.dataset.v4Pinned = pinned.dataset.period;
      }
      close();
    },
  };
}
