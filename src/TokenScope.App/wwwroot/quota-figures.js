// What is left of each quota pool. The server makes one figure for each (Domain/QuotaFigure.cs) and every card shows it;
// no page works out a percentage, an age or a reset by itself. The rule below is the server's, for the time between two
// packets: tests/quota-states.json holds both to it.
const at = value => value == null ? NaN : Date.parse(value);

export function quotaState({ left, readAt, staleAt, resetsAt, hold }, now = Date.now()) {
  if (hold === "conflict") return "conflict";
  if (hold === "inactive") return "off";
  if (left == null || !(at(readAt) <= now)) return "none";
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

// Codex names the end of one round up to three seconds apart. A round that nobody has used yet has no end, or one that
// moves with every reading; the one that begins with the first use goes on with it.
function sameRound(quote, figure) {
  if (Math.abs(at(quote.resetsAt) - at(figure.resetsAt)) <= 5000) return true;
  const leeway = 120000, span = at(quote.resetsAt) - at(quote.observedAt);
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
      ? !(Math.abs(at(quote.resetsAt) - at(figure.resetsAt)) > 5000) : !foreign && sameRound(quote, figure));
    // Within a round a meter only falls. One point up can be rounding, more is a refill. Of nothing there is no worth.
    if (!same && (foreign || figure.left === 0 || made === read || !sameRound(quote, figure)
      || figure.left - quote.remainingPercent > 1)) continue;
    best = { ...quote, models: quote.models ?? [], same };
  }
  return best;
}

// The percentage a conversion was made from. Unless that is the current reading on the card, also its time.
export const basisText = (figure, made, seen) => leftText(made.remainingPercent)
  + (made.same && figure.state !== "last" ? "" : " · " + seen(made.observedAt));

const openaiId = "openai";
const priced = quote => [quote, ...(quote.models ?? [])].some(row => Number.isFinite(row.leftTokens) || Number.isFinite(row.apiRefRoundUsd));
const quotesIn = reply => [[openaiId, reply.openai],
  ...reply.anthropic.accounts.map(row => [row.windowScope && claudeFigureId(row.slot, row.windowScope), row]),
  ...reply.google.windows.map(row => ["google.gemini." + (row.windowKind === "5h" ? "5h" : "7d"), row])]
  .filter(([id, quote]) => id && Number.isFinite(quote?.remainingPercent) && Number.isFinite(at(quote.observedAt)));

// The conversions arrive on their own, later than the readings. The last two of each limit are kept: a reply may leave
// one out, or be a reading ahead of the card.
export function createConversions() {
  const held = new Map();
  let last = [];
  const nameOf = figure => figure.provider === "openai" ? openaiId : figure.id;
  return {
    take(reply) {
      last = quotesIn(reply);
      for (const [id, quote] of last) if (priced(quote))
        held.set(id, [{ quote }, ...(held.get(id) ?? []).filter(row => row.quote.observedAt !== quote.observedAt)].slice(0, 2));
    },
    // An account has changed, of one supplier or of any, and the replies do not say whose they are. What there is may only
    // stand beside its own reading.
    anew(provider = "") { for (const [id, rows] of held) if (id.startsWith(provider)) for (const row of rows) row.foreign = true; },
    of: (figure, more = []) => figure ? conversionOf(figure, [...more.map(quote => ({ quote })), ...held.get(nameOf(figure)) ?? []]) : null,
    // None is on its way for an old reading, nor when the last reply knew this one and left its worth open.
    awaited: figure => ["current", "idle"].includes(figure?.state)
      && !last.some(([id, quote]) => id === nameOf(figure) && at(quote.observedAt) >= at(figure.readAt)),
    clear() { held.clear(); last = []; },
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

  const facts = ["left", "readAt", "resetsAt", "hold", "state"];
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
          && Math.abs(at(before.resetsAt) - at(row.resetAt)) <= 5000 ? before.hold : "unconfirmed";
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
