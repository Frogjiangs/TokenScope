import { glanceReason, nearDay } from "../../t3-dashboard.js";
import { liveMeteredQuote, offLedgerNote } from "../../openai-capacity.js?v=point4";
import { paintSlot } from "../../paint-slot.js";
import { claudeLimit, codexLimit, leftText, quotaWords, tighterLimit, tighterText, usedSince, windowName } from "../../quota-figures.js";
import { countOf } from "../../usage-hold.js";
import { formatExactTokens, tierLabel, UNIFIED_FORECAST_COPY as copy } from "../../unified-forecast.js";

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
  // An hour from now and next week must not look alike.
  const reset = at => {
    const near = nearDay(Date.parse(at), timeZone);
    return near ? near + " " + clock(at) : stamp(at) || reason("no_reset");
  };
  return { clock, stamp, reset,
    seen: at => clock(at) && (today(at) ? clock(at) : stamp(at)) };
}

const formatUsd = n => {
  if (!Number.isFinite(n) || n < 0) return "";
  if (n >= 1000) return "$" + Math.round(n).toLocaleString("en-US");
  if (n >= 10) return "$" + Math.round(n);
  return "$" + (n ? n.toFixed(1) : 0);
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
        <div><strong>${today?.exact === 0 ? "今天没用" : `占今天用量 ${esc(leftText(share) ?? "—")}`}</strong><span>V4.1 Flash 1214</span></div>
      </div>
      <div class="balance-reset v4-ds-reading"><span>今天用了</span><b aria-label="${esc(exact(today?.exact))}">${esc(value(today?.exact))} Token</b></div>
    </div>
    <div class="v4-usd-note v4-ds-note"><span>近 48 小时用了 ${esc(value(recent?.exact))} Token</span>
      <button type="button" class="v4-ds-open" aria-label="查看 DeepSeek 五路用量明细">明细</button></div>
  </div>`;
  const group = (name, keys, seriesClass) => {
    const total = byLane(today, keys);
    return cards.renderHeroModelCard({
      provider: "deepseek", label: name, seriesClass, badgeText: keys.length + " 条线路",
      primaryLabel: "今天用的 Token", primaryValue: value(total), primaryExact: exact(total),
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
  const meter = (figure, more) => {
    if (conversions.unifiedEnabled?.(figure?.provider)) {
      const pool = conversions.unified(figure);
      const model = id => {
        const row = pool?.modelsById?.get(id);
        if (!row || row.confidenceTier === "T4") return null;
        return { modelId: id, leftTokens: row.leftTokens, roundTokens: row.roundTokens, confidenceTier: row.confidenceTier,
          apiRefLeftUsd: row.leftUsd, apiRefRoundUsd: row.roundUsd.value };
      };
      // The two Google cards name Neon. A price of another model or the whole pool is not its price.
      const neon = figure.provider === "google" && model("gemini-4-neon");
      const made = pool && { ...pool, ...neon, same: !pool.previous };
      const gap = pool?.reasonText ?? (conversions.unifiedFailed(figure.provider) ? copy.error
        : pool?.state === "pool_only" ? "仅有整池估算" : pool ? "暂无该模型估算" : copy.unmatched);
      const windowLabel = figure.id.includes(".scoped-opus") ? "Opus 7 天额度" : windowName(figure.minutes);
      return { figure, made, model, windowLabel, unified: true, gap, awaited: false };
    }
    const made = conversions.of(figure, more);
    return { figure, made, model: id => made?.models?.find(m => m.modelId === id), windowLabel: figure && windowName(figure.minutes),
      awaited: ctx.heroStatus !== "failed" && conversions.awaited(figure) };
  };
  // The confirmed reading of /live brings its own conversion, some seconds before the reply does.
  const live = ctx.liveQuota, point = !conversions.unifiedEnabled?.("openai") && liveMeteredQuote(live, now), lead = codexLimit(figures);
  const openai = meter(lead, point ? [{ ...point, remainingPercent: live.remainingPercent, observedAt: live.lead.observedAt, resetsAt: live.lead.resetsAt }] : []);
  const opus = conversions.unifiedEnabled?.("claude") ? "opus" : null;
  const personal = meter(claudeLimit(figures, "personal", opus)), own = claudeLimit(figures, "personal", "fable");
  const fable = own === personal.figure ? personal : meter(own);
  if (own?.id.includes(".scoped-")) Object.assign(fable, { windowLabel: windowName(own.minutes), awaited: false });
  return { meter, openai, personal, fable, school: meter(claudeLimit(figures, "school", opus)),
    ggWk: meter(figures.get("google.gemini.7d")), gg5h: meter(figures.get("google.gemini.5h")) };
}

// A narrow line must not end between a word and its amount, nor inside the word.
const joined = text => text.replace(/余 (?=\$)/g, "余\u00a0").replace(/整轮 (?=\$)/g, "整\u2060轮\u00a0");

function renderProviderMatrix(slotEl, ctx, dates) {
  const { meter: meterOf, openai: oa, personal, fable, school, ggWk, gg5h } = meters(ctx, Date.now());
  const { cards, format, figures } = ctx;
  const esc = cards.escHtml;
  const waiting = ctx.heroEstimates === null && ctx.heroStatus !== "failed";
  const approx = n => count(n) ? "约 " + format.formatTokens(n) : "未换算";
  const words = meter => quotaWords(meter.figure, dates.seen);
  // Confirmed that nothing is left. An old zero stays "上次 0%".
  const spent = meter => meter.figure?.state === "current" && meter.figure.left === 0;
  const left = meter => spent(meter) ? "已用完" : words(meter).text;
  const readAt = meter => ["current", "idle"].includes(meter.figure?.state) ? dates.seen(meter.figure.readAt) + " 读数" : "";
  const resetText = ({ figure }) => figure?.resetsAt && words({ figure }).shown ? dates.reset(figure.resetsAt) : "";
  // A conversion names the percentage it was made from. Another one than that on the card says so in words, with its time,
  // right beside the Tokens. The two short lines are no higher than the number: they come and go without moving the page.
  const dated = ({ figure, made }) => !made.same || figure.state === "last";
  // Some also name when they were made. That is not the time of the reading.
  const calculated = ({ made }) => made.pool?.calculatedAt && dates.seen(made.pool.calculatedAt) + " 估算";
  const earlier = (meter, gap = " · ") => {
    const at = calculated(meter), { made } = meter, read = dates.seen(made.observedAt), left = leftText(made.remainingPercent);
    const since = usedSince(made, format.formatTokens);
    if (since) return made.usedUp ? since.replace("，", gap) : `${read} 的 ${left}${gap.trim() ? " " : gap}− ${since}`;
    return at ? `${at}${gap}按 ${read} 的 ${left}` : `上次估算${gap}${read} 按 ${left}`;
  };
  const madeAt = meter => dated(meter) ? earlier(meter)
    : [leftText(meter.made.remainingPercent), calculated(meter)].filter(Boolean).join(" · ");
  const beside = meter => dated(meter) ? earlier(meter, "\n") : "";
  const badge = meter => meter.windowLabel + (dated(meter) ? "" : " " + madeAt(meter));
  const confidence = row => row?.confidenceTier ? " · " + tierLabel(row.confidenceTier) : "";
  // Two cards that draw on one limit are two ways to spend it, never two amounts: each begins with what it leaves out.
  const quote = (row, meter, only) => ({
    primaryLabel: `${only}时剩余 Token` + confidence(row), primaryValue: approx(row.leftTokens), primarySub: beside(meter),
    primaryExact: row.confidenceTier ? formatExactTokens(row.leftTokens) + " Token" : "",
    secondaryLabel: "整轮", secondaryValue: approx(row.roundTokens),
  });
  const usdOf = meter => Number.isFinite(meter.made?.apiRefLeftUsd) && Number.isFinite(meter.made.apiRefRoundUsd)
    ? `${meter.made.used == null ? "" : "扣后"}余 ${formatUsd(meter.made.apiRefLeftUsd)} / 整轮 ${formatUsd(meter.made.apiRefRoundUsd)}` : "";
  // The ratio compares what the same API price takes from the limit. By Token the two models are further apart or closer.
  const weight = (row, other) => `同等 API 金额，扣额度约为 ${other} 的 ${row.weightRatio.toFixed(2)} 倍`;
  // One thing on each line of a foot: when the limit begins anew, the dollars, what they buy beside the other model.
  const foot = (...lines) => joined(lines.filter(Boolean).join("\n"));
  // The other limit of the account, if that one leaves less for this model now.
  const tighter = (meter, id) => tighterText(tighterLimit(figures, meter.figure, figure => {
    const other = figure === meter.figure ? meter : meterOf(figure);
    return other.made?.same ? id ? other.model(id)?.leftTokens : other.made.leftTokens : null;
  }), format.formatTokens);
  // Without a conversion of this reading the card says so and shows the percentage alone.
  const official = (meter, id) => meter.made?.officialOnly || meter.made?.modelsById?.get(id)?.confidenceTier === "T4";
  const fallback = (meter, id, account = "") => {
    const { shown, text, note } = words(meter);
    return shown || official(meter, id) ? { primaryLabel: account + "额度剩余", primaryValue: text,
      secondaryLabel: official(meter, id) ? tierLabel("T4") : "预计剩余 Token",
      secondaryValue: meter.gap ?? (meter.awaited ? "换算中" : "未换算") }
      : { primaryLabel: account + "额度剩余", primaryValue: text, secondaryLabel: note ? "重置前" : "", secondaryValue: note };
  };
  // 1. OpenAI Column
  const oaWords = words(oa);
  const oaModel = oa.model;
  // The dollars stand on the model cards. Only a figure of the whole pool that none of them has is written here.
  const poolUsd = oa.made?.previous ? "" : formatUsd(oa.made?.poolRoundUsd?.value);
  const oaUsd = poolUsd && !Object.keys(openaiModels).some(id => formatUsd(oaModel(id)?.apiRefRoundUsd) === poolUsd)
    ? "整份额度 API 等值 " + poolUsd : "";
  const oaNote = offLedgerNote(ctx.liveQuota, oa.figure);
  const oaHeader = `<div class="v4-col-meter" data-brand="openai">
    ${cards.renderBalanceOverview({
      remainingPercent: oaWords.shown ? oa.figure.left : null, state: oaWords.ring,
      label: (oaWords.ring === "live" && !spent(oa) ? "官方剩余 " : "") + left(oa),
      meta: [oa.windowLabel, readAt(oa), oaWords.note].filter(Boolean).join(" · "),
      resetsAtLabel: resetText(oa),
    })}
    ${oaUsd ? `<p class="v4-usd-note">${esc(oaUsd)}</p>` : ""}
    ${oaNote ? `<p class="v4-usd-note">${esc(oaNote)}</p>` : ""}
  </div>`;

  const oaCards = ["gpt-6.3-astra", "gpt-6.2-sol"].map(id => {
    const m = oaModel(id);
    const label = openaiModels[id];
    const hasLeft = count(m?.leftTokens);
    const usd = Number.isFinite(m?.apiRefRoundUsd) && (Number.isFinite(m.apiRefLeftUsd) ? `余 ${formatUsd(m.apiRefLeftUsd)} / ` : "")
      + `整轮 ${formatUsd(m.apiRefRoundUsd)}`;
    return cards.renderHeroModelCard({
      provider: "openai", modelId: id, label, seriesClass: format.modelSeries(id),
      badgeText: oaWords.shown ? hasLeft ? badge(oa) : oa.windowLabel : "",
      ...(hasLeft ? quote(m, oa, "只用 " + label.split(" ").at(-1) + " ") : fallback(oa, id)),
      ringState: "live", ringPercent: null,
      statusNote: foot(resetText(oa) && `下次重置 ${resetText(oa)}`,
        [usd, m?.note ?? (!oa.unified && oaWords.shown && !hasLeft && ctx.heroEstimates?.openai?.unpriced?.[id])].filter(Boolean).join(" · "),
        id === "gpt-6.2-sol" && m?.weightRatio > 1.05 && weight(m, "Astra"), tighter(oa, id)),
    });
  }).join("");

  // 2. Anthropic Column (Row 1 = dual-account official meter + USD; Row 2 = Opus dual-account; Row 3 = Fable personal only!)
  const miniAccountRow = (meter, slotLabel) => {
    const { shown, ring, text, note } = words(meter), out = spent(meter);
    if (!shown) return `<div class="v4-acct-row"><span>${esc(slotLabel)}</span><span class="v4-muted">${esc([text, note].filter(Boolean).join(" · "))}</span></div>`;
    const reset = resetText(meter);
    // The cards below name the reading that older dollars were made from. Here one word does, in the room of another one:
    // a second line would push the cards down until the new dollars come.
    const usd = usdOf(meter), meta = out ? [reset ? reset + " 重置" : readAt(meter), usd.replace(/^.* \/ /, "")]
      : [reset ? "重置 " + reset : readAt(meter), note, usd && meter.made.used != null ? usd.replace("整轮 ", "") : usd && !meter.made.same ? "上次" + usd.replace("整轮 ", "") : usd];
    return `<div class="v4-acct-row"${out ? " data-spent" : ""}>
      ${cards.renderBalanceRing({ remainingPercent: meter.figure.left, state: ring, size: 44 })}
      <div class="v4-acct-info">
        <div class="v4-acct-top"><strong>${esc(slotLabel)} ${esc(out ? left(meter) : text)}</strong>
          <span class="ts-provider-pill">${esc(meter.windowLabel)}</span></div>
        <span class="v4-acct-meta">${esc(joined(meta.filter(Boolean).join(" · ")))}</span>
      </div>
    </div>`;
  };
  const anHeader = `<div class="v4-col-meter v4-col-meter-an" data-brand="anthropic">
    ${miniAccountRow(personal, "个人")}
    ${miniAccountRow(school, "机构")}
  </div>`;

  const opusId = "claude-opus-5-6", fableId = "claude-fable-5-2";
  const pOpus = personal.model(opusId), sOpus = school.model(opusId), pFable = fable.model(fableId);

  const leadOpus = count(pOpus?.leftTokens) ? pOpus : count(sOpus?.leftTokens) ? sOpus : null;
  const known = meter => (meter.figure?.state ?? "none") !== "none";
  const usingPersonal = leadOpus ? leadOpus === pOpus : words(personal).shown || known(personal) && !words(school).shown;
  const opusAccount = usingPersonal ? personal : school;
  const opusSlot = usingPersonal ? "个人" : "机构";
  const opusFallback = fallback(opusAccount, opusId, known(opusAccount) ? opusSlot + " · " : "");
  const leadOpusTag = leadOpus ? `${opusSlot} · ${badge(opusAccount)}` : "";
  const peer = usingPersonal ? school : personal, peerModel = usingPersonal ? sOpus : pOpus;
  // "估算" stands at the head of this line. A second "约" would only break it in two.
  const bare = n => approx(n).replace("约 ", "");
  const peerLine = (usingPersonal || peer.unified) && (words(peer).shown || peer.made?.officialOnly)
    ? `<div class="v4-peer-acct">
        <span class="v4-peer-label"${spent(peer) ? " data-spent" : ""}>${usingPersonal ? "机构" : "个人"} · ${esc(spent(peer) ? [left(peer), resetText(peer) && resetText(peer) + " 重置"].filter(Boolean).join(" · ")
          : count(peerModel?.leftTokens)
          ? (dated(peer) || peer.made.pool?.calculatedAt ? madeAt(peer) : `按 ${madeAt(peer)} 估算`) + confidence(peerModel) : peer.windowLabel + " " + words(peer).text)}</span>
        <span class="v4-peer-val">${count(peerModel?.leftTokens)
          ? `${spent(peer) ? "" : `余 <strong>${esc(bare(peerModel.leftTokens))}</strong> · `}整轮 ${esc(bare(peerModel.roundTokens))}`
          : esc(peer.unified ? [official(peer, opusId) && tierLabel("T4"), peer.gap].filter(Boolean).join(" · ")
            : readAt(peer) || words(peer).note)}</span>
      </div>` : "";
  // The tag in the corner names the account and its limit, unless both accounts share the card. The limit and its
  // percentage stand at the head of the column; here they would break the line.
  const leadOpusBasis = leadOpus && peerLine ? `（${opusAccount.unified ? leadOpusTag : opusSlot}）` : "";
  const opusMonthlyNote = !personal.unified && leadOpus && usingPersonal && count(pOpus.roundTokens) && personal.figure.minutes === 10080
    ? ` <span class="v4-muted">（折合 30 天约 ${esc(format.formatTokens(Math.round(pOpus.roundTokens * 30 / 7)))}）</span>` : "";
  const opusTighter = leadOpus && tighter(opusAccount, opusId);
  const opusCard = `<article class="balance-feature ts-hero-card ${esc(format.modelSeries("claude-opus-5-6"))}" data-provider="anthropic" data-model-id="claude-opus-5-6">
    <h3><i class="model-dot" aria-hidden="true"></i><span>Opus 5.6</span>${peerLine ? '<span class="ts-provider-pill">个人 + 机构</span>' : leadOpusTag ? `<span class="ts-provider-pill">${esc(leadOpusTag)}</span>` : ""}</h3>
    <div class="ts-hero-reading">
      <div class="balance-forecast">
        <span>${esc(leadOpus ? "只用 Opus 时剩余 Token" + leadOpusBasis + confidence(leadOpus) : opusFallback.primaryLabel)}</span>
        <strong class="balance-primary">${esc(leadOpus ? approx(leadOpus.leftTokens) : opusFallback.primaryValue)}</strong>
        ${leadOpus && dated(opusAccount) ? `<span class="ts-hero-sub">${esc(beside(opusAccount))}</span>` : ""}
      </div>
    </div>
    <div class="balance-total"><span>${leadOpus ? "整轮" : opusFallback.secondaryLabel}</span><strong class="balance-full">${esc(leadOpus ? approx(leadOpus.roundTokens) : opusFallback.secondaryValue)}</strong>${opusTighter ? ` <span class="v4-muted">${esc(opusTighter)}</span>` : opusMonthlyNote}</div>
    ${peerLine}
  </article>`;

  const fableWeight = pFable?.weightRatio > 1.05 && weight(pFable, "Opus");
  // Fable has a limit of its own beside the one it shares with Opus. The corner names the one that counts now.
  const fableLimit = fable.figure?.id.includes(".scoped-") ? "Fable 专用" : "个人共用";
  const fableCard = cards.renderHeroModelCard({
    provider: "anthropic", modelId: "claude-fable-5-2", label: "Fable 5.2",
    seriesClass: format.modelSeries("claude-fable-5-2"),
    badgeText: words(fable).shown
      ? `${fableLimit} · ${count(pFable?.leftTokens) ? badge(fable) : fable.windowLabel + (readAt(fable) && " " + (spent(fable) ? left(fable) : leftText(fable.figure.left)))}` : "仅个人号",
    ...(count(pFable?.leftTokens) ? quote(pFable, fable, "只用 Fable ") : fallback(fable, fableId, "个人 · ")),
    ringState: "live", ringPercent: null,
    statusNote: resetText(fable) ? foot(`下次重置 ${resetText(fable)}`, fableWeight && `整轮 ${formatUsd(pFable.apiRefRoundUsd)}`, fableWeight, tighter(fable, fableId)) : "",
  });

  // 3. Google Column (Row 1 = Official Weekly primary + 5h secondary; Row 2 = Gemini 4 Neon Weekly; Row 3 = Gemini 4 Neon 5h)
  const ggLead = words(ggWk).shown || !words(gg5h).shown ? ggWk : gg5h, ggWords = words(ggLead);
  // Each window with its own state. Both are read together: one time stands for both unless one of them says its own.
  const ggMeta = [
    ...[["7 天额度", ggWk], ["5 小时额度", gg5h]].map(([name, meter]) => known(meter) && [name,
      // The headline has an old reading with its time already.
      meter === ggLead && ggWords.ring === "aged" ? "" : left(meter), words(meter).note].filter(Boolean).join(" ")),
    readAt(ggLead),
  ].filter(Boolean).join(" · ");
  const used = countOf(ctx.panel, "google", "48h", dates.seen);
  const ggNote = [used && `近 48 小时已用 ${format.formatTokens(used.exact)}`, used?.note].filter(Boolean).join(" · ");
  const ggHeader = `<div class="v4-col-meter" data-brand="google">
    ${cards.renderBalanceOverview({
      remainingPercent: ggWords.shown ? ggLead.figure.left : null, state: ggWords.ring,
      label: (ggWords.ring === "live" && !spent(ggLead) ? "官方剩余 " : "") + left(ggLead),
      meta: ggMeta, resetsAtLabel: resetText(ggLead),
    })}
    ${ggNote ? `<p class="v4-usd-note">${esc(ggNote)}</p>` : ""}
  </div>`;

  // The name of the second card already says which limit it is, and leaves little room in the corner.
  const short = text => text.replace("5 小时额度 ", "");
  const ggWinCard = (win, modelLabel, seriesId, accent) => cards.renderHeroModelCard({
    provider: "google", modelId: seriesId, label: modelLabel,
    seriesClass: format.modelSeries(seriesId),
    accentVar: accent,
    badgeText: words(win).shown ? count(win.made?.leftTokens) ? short(badge(win)) : short(`${win.windowLabel} ${leftText(win.figure.left)}`) : "",
    ...(count(win.made?.leftTokens) ? quote(win.made, win, "只看 " + win.windowLabel) : fallback(win, seriesId)),
    ringState: "live", ringPercent: null,
    statusNote: foot(resetText(win) && `下次重置 ${resetText(win)}`, usdOf(win), tighter(win)),
  });

  const ggCards = ggWinCard(ggWk, "Gemini 4 Neon", "gemini-4-neon", "var(--series-google)")
    + ggWinCard(gg5h, "Gemini 4 Neon · 5 小时", "gemini-4-neon", "");

  const ds = deepSeekSummary(ctx);
  const col = (brand, title, header, body, note = "") => `<section class="v4-col" data-brand="${brand}" aria-labelledby="v4-col-${brand}">
    <h3 id="v4-col-${brand}">${esc(title)}${note && ` <small class="v4-col-note">${esc(note)}</small>`}</h3>
    ${header}
    <div class="v4-col-models balance-spotlight">${body}</div>
  </section>`;

  // In a narrow window the usage strip is below the first screen. The same total of the same packet, with its time if it is older.
  const day = ctx.panel?.usage?.find(row => row.period === "today");
  const today = count(day?.exact) ? `<span class="v4-today">今日 <strong>${esc(format.formatTokens(day.exact))}</strong> Token${
    day.readAt ? " · " + esc(dates.seen(day.readAt)) + " 的读数" : ""}</span>` : "";

  const active = slotEl.ownerDocument?.activeElement;
  const restoreFocus = active?.matches?.(".v4-ds-open, .v4-more") && slotEl.contains(active);
  const changed = paintSlot(slotEl, `<div class="card-head v4-head">
      <h2 id="ov-r1a-h">主力模型</h2>
      <span class="v4-price-note">美元按 API 价折算</span>
      ${Object.keys(providers).some(provider => ctx.conversions.unifiedEnabled?.(provider))
        ? '<a class="v4-more" href="#ov-compare">模型容量对照</a>' : ""}
      ${waiting ? '<span class="v4-muted" role="status">正在换算 Token</span>' :
        ctx.heroStatus === "failed" ? '<span class="v4-muted" role="status">换算更新失败 · 稍后重试</span>' : ""}
      ${today}
    </div>
    <div class="v4-matrix"${waiting ? ` data-awaiting-quotes="${Object.keys(openaiModels).some(id => count(oaModel(id)?.leftTokens)) ? "" : "openai"}"` : ""}>
      ${col("openai", "OpenAI", oaHeader, oaCards, "两个模型共用一份额度")}
      ${col("anthropic", "Anthropic", anHeader, opusCard + fableCard, "Opus、Fable 共用个人额度")}
      ${col("google", "Google", ggHeader, ggCards, "两份额度同时生效")}
      ${col("deepseek", "DeepSeek", ds.header, ds.body)}
    </div>`);
  if (!changed) return { dispose() {} };
  const open = slotEl.querySelector?.(".v4-ds-open");
  if (restoreFocus) (active.matches(".v4-more") ? slotEl.querySelector(".v4-more") : open)?.focus({ preventScroll: true });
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
