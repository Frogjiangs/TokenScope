import { heroForecasts, resetToleranceMs, selectUnifiedPool } from "./unified-forecast.js";

// What is left of each quota pool. The server makes one figure for each (Domain/QuotaFigure.cs) and every card shows it;
// no page works out a percentage, an age or a reset by itself. The rule below is the server's, for the time between two
// packets: tests/quota-states.json holds both to it.
const at = value => value == null ? NaN : Date.parse(value);
// Match Domain/QuotaFigure.cs (ClockTolerance = 60s): a reading slightly ahead of our clock has just been made.
export const clockTolerance = 60000;

export function quotaState({ left, readAt, staleAt, resetsAt, hold }, now = Date.now()) {
  if (hold === "conflict") return "conflict";
  if (hold === "inactive") return "off";
  if (left == null || !(at(readAt) <= now + clockTolerance)) return "none";
  if (at(resetsAt) <= now) return "reset";
  if (hold != null || !(at(staleAt) > now)) return "last";
  return resetsAt == null && left === 100 ? "idle" : "current";
}

// When the state changes by itself if nothing new is read, or null.
export function quotaUntil(figure, now = Date.now()) {
  const state = quotaState(figure, now);
  if (state === "last") return figure.resetsAt ?? null;
  if (state !== "current" && state !== "idle") return null;
  return at(figure.resetsAt) < at(figure.staleAt) ? figure.resetsAt : figure.staleAt;
}

export const leftText = n => !Number.isFinite(n) || n < 0 || n > 100 ? null
  : n > 0 && n < 0.1 ? "<0.1%" : n > 99.9 && n < 100 ? ">99.9%" : Math.round(n * 10) / 10 + "%";

// The words for a figure, the same on every card. `seen` writes a moment the way the card does. `shown` tells whether
// the percentage stands for what is left now or was left last; else the old one only follows in `note`.
export function quotaWords(figure, seen, used = false) {
  const left = leftText(used && figure?.left != null ? 100 - figure.left : figure?.left);
  const last = left && `上次 ${left} · ${seen(figure.readAt)}`;
  switch (figure?.state) {
    case "current": return { shown: true, ring: "live", text: left, note: "" };
    case "idle": return { shown: true, ring: "live", text: left, note: "未开始计时" };
    case "last": return { shown: true, ring: "aged", text: last, note: "" };
    case "reset": return { shown: false, ring: "gap", text: "已重置，等新读数", note: last };
    case "conflict": return { shown: false, ring: "gap", text: "来源不一致", note: last ?? "" };
    case "off": return { shown: false, ring: "gap", text: "该池未生效", note: "" };
    default: return { shown: false, ring: "gap", text: "暂无读数", note: "" };
  }
}

// Both names are made as in QuotaFigures.cs: a pool that is asked for by another one has no reading.
const word = name => (name ?? "").toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-|-$/g, "");

// A pool of Claude by the name its own service gives it. An account may have several weekly_scoped, one for each model.
export const claudeFigureId = (slot, scope, model) => `claude.${slot}.` + (scope === "five_hour" ? "5h" : scope === "weekly_all" ? "7d"
  : "7d." + scope?.replace("weekly_", "") + (scope === "weekly_scoped" && word(model) ? "-" + word(model) : ""));

// The same for a pool of Antigravity. A second account counts from 2, and a group that is not Gemini's adds its name.
export function googleFigureId(index, { groupName, poolName, windowSeconds }) {
  const gemini = /^Gemini Models$/i.test(groupName ?? "") || groupName == null && /^Gemini /i.test(poolName ?? "");
  const name = gemini ? "" : word(groupName ?? poolName);
  return `google${index > 0 ? "-" + (index + 1) : ""}.${gemini ? "gemini" : "other"}.${{ 18000: "5h", 604800: "7d" }[windowSeconds]}${name && "." + name}`;
}

// User decision (2026-12-16): the pools of Cowork and of other apps are never used, and the school account has one valid
// limit, that of 5 hours. The rest stay at 100% and read as room that is not there, so no list names them.
export const listedClaudeScope = (slot, scope) => !["weekly_cowork", "weekly_oauth_apps"].includes(scope)
  && !(slot === "school" && scope?.startsWith("weekly_"));

// What is left can only be told for now from a reading of now.
const isLive = figure => figure?.state === "current" || figure?.state === "idle";
export const windowName = minutes => (minutes % 1440 ? minutes / 60 + " 小时" : minutes / 1440 + " 天") + "额度";

// Two limits of one account hold at the same time. This tells the other one if it leaves less than the one on the card:
// `tokensOf` gives what a limit leaves for the model of the card, or null. Without a reading of now of both it says nothing.
export function tighterLimit(figures, figure, tokensOf) {
  const amount = row => { const n = isLive(row) ? tokensOf(row) : null; return Number.isSafeInteger(n) && n >= 0 ? n : null; };
  const group = row => [row.provider, row.id.split(".")[0], row.slot, row.account ?? ""].join("|");
  const own = amount(figure);
  if (own === null) return null;
  let least = null;
  for (const other of figures.all()) {
    if (other.id === figure.id || other.minutes === figure.minutes || group(other) !== group(figure)) continue;
    if (other.provider === "anthropic" && other.minutes !== 300 && !listedClaudeScope(other.slot, "weekly_all")) continue;
    const tokens = amount(other);
    if (tokens !== null && tokens < own && !(least?.tokens <= tokens)) least = { figure: other, tokens };
  }
  return least;
}
export const tighterText = (least, tokens) => !least ? ""
  : least.tokens ? `眼下受 ${windowName(least.figure.minutes)}限制，最多约 ${tokens(least.tokens)}` : `${windowName(least.figure.minutes)}已用完，眼下用不了`;

// What the first cards of a page lack, in words; empty if every number there is of now. The packets of Claude and Google
// also call themselves partial for what these cards do not show: a day with more readings than one packet carries, no
// chart yet, a family of models without a limit of its own, a pool of T3 that has another name by now.
const besideTheCards = new Set(["history_truncated", "no_history", "unsplit_write", "pool_unavailable"]);
// A packet that is partial and does not say why still says that.
export const partialWhy = (coverage, reasons) => coverage === "partial" && !reasons?.length ? ["partial"] : reasons ?? [];
const claudeGapWords = { partial: "部分读数", collector_lag: "还有记录没读完", invalid_usage: "有用量记录读不出", ledger_unavailable: "没读到用量" };
const noReading = figure => isLive(figure) ? "" : `缺新的 ${windowName(figure.minutes)}读数`;
const told = words => [...new Set(words.filter(Boolean))];

// Without an account it only words the reasons.
export function claudeGaps(figures, slot, reasons = [], word = String) {
  const why = reasons.filter(code => !besideTheCards.has(code)).map(code => claudeGapWords[code] ?? word(code));
  if (!slot) return told(why);
  const lead = figures.get(claudeFigureId(slot, slot === "school" ? "five_hour" : "weekly_all"));
  const session = slot === "school" ? null : figures.get(claudeFigureId(slot, "five_hour"));
  const ownPrefix = `claude.${slot}.7d.`;
  const own = figures.all().filter(row => row.id.startsWith(ownPrefix)
    && listedClaudeScope(slot, "weekly_" + row.id.slice(ownPrefix.length).split("-")[0]));
  return told([lead ? noReading(lead) : `缺 ${windowName(slot === "school" ? 300 : 10080)}读数`,
    session && ["last", "conflict", "reset"].includes(session.state) && noReading(session),
    own.some(row => ["last", "conflict", "reset"].includes(row.state)) && "缺新的专用额度读数", ...why]);
}

// T3 may keep the pools of an account that has left. The cards show the one that was read last of each limit.
export function googleGaps(figures, reasons = [], word = String) {
  const newest = new Map();
  for (const row of figures.all())
    if (row.provider === "google" && row.slot === "gemini" && row.readAt && !(at(newest.get(row.minutes)?.readAt) >= at(row.readAt)))
      newest.set(row.minutes, row);
  const apart = ["unavailable", "no_proven_binding", "no_scale"];
  return told([!newest.size && "缺 Gemini 额度读数", ...[...newest.values()].map(noReading),
    ...reasons.filter(code => !apart.includes(code) && !besideTheCards.has(code)).map(code => code === "partial" ? claudeGapWords.partial : word(code))]);
}

// The limit of a Claude account that counts now: a week that is used up, else a session that runs, else the week. The
// week of the school account is no limit of it.
function accountLimit(figures, slot) {
  const session = figures.get(`claude.${slot}.5h`), week = figures.get(`claude.${slot}.7d`);
  if (slot === "school" || !week || ["none", "off"].includes(week.state)) return session ?? week;
  const over = week.state === "reset", spent = week.left === 0 && !over;
  return !spent && session?.resetsAt != null && ["current", "last", "conflict"].includes(session.state) ? session : week;
}

// The same for a card of one model. It can have a week of its own, which counts once less of it is left.
export function claudeLimit(figures, slot, model = null) {
  const limit = accountLimit(figures, slot);
  const own = model && figures.all().find(figure => figure.id.startsWith(`claude.${slot}.7d.scoped-`) && figure.id.includes(model));
  if (!own || !["current", "last"].includes(own.state)) return limit;
  // A round of the account that is over, or has not been read, holds nobody.
  return limit?.state === "conflict" || ["current", "idle", "last"].includes(limit?.state) && limit.left <= own.left ? limit : own;
}

// Codex has a short limit on some plans. It counts before the week, as in Codex itself.
export const codexLimit = figures => figures.all().filter(figure => figure.provider === "openai")
  .sort((a, b) => a.minutes - b.minutes)[0] ?? null;

// Reset deadlines can drift up to two minutes across backend projections and provider responses.
// A round that nobody has used yet has no end, or one that moves with every reading; the one
// that begins with the first use goes on with it.
function sameRound(quote, figure) {
  if (Math.abs(at(quote.resetsAt) - at(figure.resetsAt)) <= resetToleranceMs) return true;
  const leeway = resetToleranceMs, span = at(quote.resetsAt) - at(quote.observedAt);
  if (quote.remainingPercent !== 100 || quote.resetsAt != null && Math.abs(span - figure.minutes * 60000) > leeway) return false;
  return figure.resetsAt == null ? figure.left === 100 : quote.resetsAt == null || at(figure.resetsAt) >= at(quote.resetsAt) - leeway;
}

// What a figure is worth in Tokens. A conversion belongs to one reading: `same` tells that it is the one on the card.
// Otherwise the last one of this round, which the card names by its own percentage and time.
function conversionOf(figure, quotes) {
  if (!quotaWords(figure, String).shown) return null;
  let best = null;
  for (const { quote, foreign } of quotes) {
    const made = at(quote.observedAt), read = at(figure.readAt);
    if (!(made <= read) || best && !(made > at(best.observedAt))) continue;
    // The same percentage read again in this round is worth the same.
    const same = Math.abs(quote.remainingPercent - figure.left) < 1e-6 && (made === read
      ? !(Math.abs(at(quote.resetsAt) - at(figure.resetsAt)) > resetToleranceMs) : !foreign && sameRound(quote, figure));
    // Within a round a meter only falls. One point up can be rounding, more is a refill. Of nothing there is no worth.
    if (!same && (foreign || figure.left === 0 || made === read || !sameRound(quote, figure)
      || figure.left - quote.remainingPercent > 1)) continue;
    // What the program saved before its last start fits, but the ledger may have changed since: the card names its time.
    best = { ...quote, models: quote.models ?? [], same: same && !quote.saved, reads: same };
  }
  return best && sinceReading(figure, best);
}

// A reading that has become old does not know what was used after it. The service has counted that, and what it leaves
// (HeroSince). It takes the place of the figures of the reading in the moment in which the card calls that one the last,
// and of no other reading: a later one with the same percentage knows of that use. While only the account of a new one is
// still being confirmed, nothing changes. The next reading knows it all: the same round at its percentage is what the
// service will answer in a moment.
const staleAfter = 15 * 60000;
function sinceReading(figure, { since, reads, ...made }) {
  if (!since) return made;
  if (at(since.readAt) === at(figure.readAt) && figure.state === "last"
    && (figure.hold == null || figure.hold === "lost" || !(at(figure.staleAt) > Date.now())))
    return { ...made, remainingPercent: figure.left, observedAt: figure.readAt,
      used: since.tokens, usedUp: since.usedUp, leftTokens: since.leftTokens, apiRefLeftUsd: since.apiRefLeftUsd,
      models: made.models.map(row => ({ ...row, remainingPercent: figure.left, ...since.models?.[row.modelId] })) };
  if (reads || !(at(figure.readAt) - at(made.observedAt) >= staleAfter)) return made;
  const left = row => ({ ...row, remainingPercent: figure.left,
    leftTokens: Number.isFinite(row.roundTokens) ? Math.round(row.roundTokens * figure.left / 100) : row.leftTokens,
    apiRefLeftUsd: Number.isFinite(row.apiRefRoundUsd) ? Math.round(row.apiRefRoundUsd * figure.left) / 100 : row.apiRefLeftUsd });
  return { ...left(made), models: made.models.map(left), observedAt: figure.readAt, same: true };
}

// What was taken off the last reading, in the same words on every card. Empty if nothing was.
export const usedSince = (made, tokens) => made?.used == null ? ""
  : made.usedUp ? "按本机用量算已用完，等新读数" : "此后用的 " + tokens(made.used);

// The percentage a conversion was made from. Unless that is the current reading on the card, also its time.
export const basisText = (figure, made, seen) => leftText(made.remainingPercent)
  + (made.same && figure.state !== "last" ? "" : " · " + seen(made.observedAt))
  + (made.pool?.calculatedAt ? " · " + seen(made.pool.calculatedAt) + " 估算" : "");

const openaiId = "openai";
const priced = quote => [quote, ...(quote.models ?? [])].some(row => Number.isFinite(row.leftTokens) || Number.isFinite(row.apiRefRoundUsd));
const quotesIn = reply => [[openaiId, reply.openai],
  ...reply.anthropic.accounts.map(row => [row.windowScope && claudeFigureId(row.slot, row.windowScope), row]),
  ...reply.google.windows.map(row => ["google.gemini." + (row.windowKind === "5h" ? "5h" : "7d"), row])]
  .filter(([id, quote]) => id && Number.isFinite(quote?.remainingPercent) && Number.isFinite(at(quote.observedAt)));

// The conversions arrive on their own, later than the readings. The last two of each limit are kept: a reply may leave
// one out, or be a reading ahead of the card.
const wireProvider = provider => provider === "anthropic" ? "claude" : provider;
export function createConversions({ fence, figures } = {}) {
  const held = new Map();
  let last = [], providers = new Map(), scope;
  const nameOf = figure => figure.provider === "openai" ? openaiId : figure.id;
  const unifiedEnabled = provider => providers.has(wireProvider(provider));
  const unifiedFailed = provider => providers.get(wireProvider(provider))?.failed === true;

  function unified(figure) {
    const source = providers.get(wireProvider(figure?.provider));
    const current = fence ? fence() : scope;
    if (!source || !current || !figure.minutes || figure.hold) return null;
    const entry = source.index.get(figure.id);
    if (!entry || entry.bootId !== current.bootId || entry.scopeEpoch !== current.scopeEpoch
        || figure.slot !== (entry.provider === "google" ? "gemini" : entry.pool.slot)) return null;
    const account = source.accounts.get(figure.id);
    if (source.accounts.has(figure.id) && (account ?? null) !== (figure.account ?? null)) return null;
    const live = source.accounts.has(figure.id) && figures?.get(figure.id) === figure;
    const selected = selectUnifiedPool(source.index, figure, current, live);
    if (selected) {
      source.accounts.set(figure.id, figure.account);
      source.matched.set(figure.id, selected);
      return { ...selected, previous: source.failed || figure.state === "last" };
    }
    // While the next answer is in flight, or if it failed, the current card may
    // keep its own last verified basis. The next successful answer replaces the
    // entire map, so a withdrawal never falls through to this retained reading.
    const before = source.matched.get(figure.id);
    if ((!source.failed && figures?.get(figure.id) !== figure) || !before || before.officialOnly
        || !figure.left || !figure.resetsAt || !before.resetsAt
        || Math.abs(at(before.resetsAt) - at(figure.resetsAt)) > resetToleranceMs
        || before.windowMinutes !== figure.minutes || !(at(before.observedAt) < at(figure.readAt))
        || !conversionOf(figure, [{ quote: before }])) return null;
    return { ...before, previous: true };
  }

  return {
    unifiedEnabled, unifiedFailed, unified,
    take(reply, of = fence?.(), accounts = new Map(figures?.all().map(f => [f.id, f.account]))) {
      const next = heroForecasts(reply, of);
      const same = of && of.bootId === scope?.bootId && of.scopeEpoch === scope?.scopeEpoch;
      for (const [provider, source] of next) {
        const before = providers.get(provider);
        if (source.failed && !source.foreign && same && before) next.set(provider, { ...before, failed: true });
        else Object.assign(source, { accounts: new Map(accounts), matched: new Map() });
      }
      scope = of;
      providers = next;
      const legacy = id => !unifiedEnabled(id.split(".")[0]);
      for (const id of held.keys()) if (!legacy(id)) held.delete(id);
      last = quotesIn(reply).filter(([id]) => legacy(id));
      for (const [id, quote] of last) if (priced(quote))
        held.set(id, [{ quote }, ...(held.get(id) ?? []).filter(row => row.quote.observedAt !== quote.observedAt)].slice(0, 2));
      const failed = [...providers.values()].some(source => source.failed);
      // Do not persist a rejected payload or bring a withdrawn model back on reopen.
      return { failed, save: providers.size ? { ...reply, forecasts: [...providers.values()]
        .filter(source => !source.failed).map(source => source.forecast) } : reply };
    },
    failed() {
      for (const source of providers.values()) source.failed = true;
    },
    // An account has changed, of one supplier or of any, and the replies do not say whose they are. What there is may only
    // stand beside its own reading.
    anew(provider = "") {
      for (const [id, rows] of held) if (id.startsWith(provider)) for (const row of rows) row.foreign = true;
      for (const [name, source] of providers) if (!provider || name === wireProvider(provider)) {
        source.index.clear();
        source.matched.clear();
      }
    },
    of: (figure, more = []) => figure && !unifiedEnabled(figure.provider)
      ? conversionOf(figure, [...more.map(quote => ({ quote })), ...held.get(nameOf(figure)) ?? []]) : null,
    // None is on its way for an old reading, nor when the last reply knew this one and left its worth open.
    awaited: figure => ["current", "idle"].includes(figure?.state) && !unifiedEnabled(figure.provider)
      && !last.some(([id, quote]) => id === nameOf(figure) && at(quote.observedAt) >= at(figure.readAt)),
    clear() { held.clear(); last = []; providers.clear(); scope = null; },
  };
}

// The figures of this page, for the scripts that begin before there is a store.
export const pageFigures = { current: null };

// A row of another answer names its account by its place (personal, school). By now another account may have that place:
// then the figure is none of the row's, whichever of the two came first.
export function figureFor(account, id) {
  const figure = pageFigures.current?.get(id), key = account.identityMap?.accountKey;
  return figure?.account && key && figure.account !== key ? null : figure ?? null;
}

// The one place on the page that holds them, and the one timer. Whoever shows a figure is called when it has changed,
// by a packet or by the clock, with the ids that did.
export function createQuotaFigures({ now = Date.now, setTimer = setTimeout, clearTimer = clearTimeout } = {}) {
  const figures = new Map(), listeners = new Set(), tests = new Map();
  let timer = null, told = false, scope = null, carried = new Set();

  function judge(figure) {
    return { ...figure, state: quotaState(figure, now()), until: quotaUntil(figure, now()) };
  }

  function wake() {
    if (timer !== null) clearTimer(timer);
    timer = null;
    const next = Math.min(...[...figures.values()].map(f => at(f.until)).filter(Number.isFinite));
    // A browser's timer cannot run longer than 24.8 days.
    if (Number.isFinite(next)) timer = setTimer(tick, Math.min(Math.max(next - now(), 0), 2 ** 31 - 1));
  }

  function tell(changed) {
    if (changed.length) for (const listener of [...listeners]) listener(changed);
  }

  // Also after the page was hidden or the PC slept: timers stand still then.
  function tick() {
    const changed = [];
    for (const [id, figure] of figures) {
      const next = judge(figure);
      if (next.state === figure.state) continue;
      figures.set(id, next);
      changed.push(id);
    }
    wake();
    tell(changed);
  }

  const facts = ["provider", "slot", "minutes", "account", "left", "readAt", "resetsAt", "hold", "reason", "state"];
  function put(figure, changed) {
    const before = figures.get(figure.id), next = judge({ ...figure, came: before?.came ?? now() });
    if (before && facts.every(key => before[key] === next[key])) return;
    figures.set(figure.id, next);
    changed.push(figure.id);
  }
  function drop(gone, changed) {
    for (const [id, figure] of [...figures]) if (gone(figure)) {
      figures.delete(id);
      changed.push(id);
    }
  }
  const unsure = figure => figure.hold ? figure : { ...figure, hold: "unconfirmed" };
  const barred = figure => tests.has(figure.provider) && !tests.get(figure.provider)(figure);
  // Within one run of the service and one set of accounts (`scope`) a reading is never followed by an older one, unless
  // the service says that it has taken the later one back.
  const late = figure => figure.hold !== "conflict" && at(figures.get(figure.id)?.readAt) > at(figure.readAt)
    && !(at(figure.takenBack) >= at(figures.get(figure.id).readAt));

  const api = {
    // The server's list is whole: a pool that is not in it is gone, for example with its account. Only right after a start
    // it names no more than what has been read so far (`whole`).
    take(list, of = null, whole = true) {
      const changed = [], same = told && scope === of;
      if (whole) carried.clear();
      // A packet and the stream can pass each other: a pool that has just come is not gone because the other did not have it yet.
      drop(figure => !carried.has(figure.id) && !(same && now() - figure.came < 5000) && !list.some(next => next.id === figure.id), changed);
      for (const figure of list) if (!barred(figure) && !(same && late(figure))) put(figure, changed);
      told = true;
      scope = of;
      wake();
      tell(changed);
    },
    // The same list from the stream, as soon as one of its readings is new. A start of the service and a change of an
    // account begin with a packet.
    follow(list, of) {
      if (told && scope === of) api.take(list, of, false);
    },
    // /live can be a reading ahead, and has the windows of a login of Codex that the service has not noticed yet.
    stream(rows, of) {
      if (told && scope !== of) return;
      const changed = [];
      for (const row of rows) {
        const id = "openai." + (row.minutes % 1440 ? row.minutes / 60 + "h" : row.minutes / 1440 + "d"), before = figures.get(id);
        const left = row.remainingPercent ?? row.previousPercent;
        // A row that names no account cannot confirm a reading: what the list says of this round goes on. "expired": it is
        // too old, or a newer one waits that names another reset.
        const hold = row.state === "current" ? null : row.state === "expired" ? "waiting" : before && before.hold !== "conflict"
          && Math.abs(at(before.resetsAt) - at(row.resetAt)) <= resetToleranceMs ? before.hold : "unconfirmed";
        const next = row.state === "conflict" ? { ...before, hold: "conflict" } : Number.isFinite(left) && { left, readAt: row.observedAt,
          staleAt: new Date(at(row.observedAt) + 15 * 60000).toISOString(), resetsAt: row.resetAt, hold };
        const figure = next && { id, provider: "openai", slot: "current", minutes: row.minutes, source: row.source, left: null, readAt: null,
          staleAt: null, resetsAt: null, ...next };
        if (figure && !barred(figure) && !late(figure)) put(figure, changed);
      }
      wake();
      tell(changed);
    },
    // /live names another login of Codex some seconds before the service notices it. Until then only what passes `test` is
    // of the account that is signed in.
    only(provider, test) {
      const changed = [];
      test ? tests.set(provider, test) : tests.delete(provider);
      drop(barred, changed);
      wake();
      tell(changed);
    },
    // What the page showed when it was closed, until the server's first list. Whose it is has not been confirmed yet.
    recall(list) {
      if (told) return;
      api.take(list.map(unsure));
      told = false;
    },
    // The service began anew (`restarted`), or an account has changed. Until the next list tells, what is known are the
    // last readings.
    anew(restarted = false) {
      const changed = [];
      if (restarted) carried = new Set(figures.keys());
      for (const figure of figures.values()) put(unsure(figure), changed);
      wake();
      tell(changed);
    },
    get: id => figures.get(id) ?? null,
    all: () => [...figures.values()],
    subscribe(listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    tick,
    dispose() {
      if (timer !== null) clearTimer(timer);
      timer = null;
      listeners.clear();
    },
  };
  return api;
}
