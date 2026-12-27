import { usageLifetime } from "./quote-hold.js";

// The counts of the usage strip and of the table below it. What a supplier's ledger cannot tell right now is the last
// count of the same days, with the time it was read, and the total goes on including it.
const integer = n => Number.isSafeInteger(n) && n >= 0;
// These reach back without a civil day of their own.
const undated = new Set(["48h", "all"]);

const dayFormats = new Map();
export function days(tz) {
  if (!dayFormats.has(tz)) dayFormats.set(tz, new Intl.DateTimeFormat("en-CA", { timeZone: tz }).format);
  return dayFormats.get(tz);
}
// "Today" and "yesterday" name civil days. After midnight a packet of the day before says nothing about either.
export function sameDays(tz, now = Date.now()) {
  const day = days(tz), today = day(now);
  return ({ period, from, to }) => {
    const midnight = period === "today" ? from : period === "yesterday" ? to : null;
    return !Number.isFinite(Date.parse(midnight)) || day(Date.parse(midnight)) >= today;
  };
}
// What stands for each period: its newest row, or what `settle` keeps of the one before.
export const standingUsage = (settle, ids, usage, asOf) => ids.flatMap(id => {
  const period = usage.filter(row => row.period === id).sort((a, b) => Date.parse(b.to) - Date.parse(a.to))[0];
  return settle(id, period && asOf, period) ?? [];
});

// One supplier's count of a period, for every place that writes it. `note` is what has to stand beside the number: its time
// if it is not of right now, or that a part is missing. `held` is a count that the packet itself does not have.
export function countOf(panel, provider, id, seen) {
  const part = panel?.usage?.find(row => row.period === id)?.parts?.find(row => row.provider === provider);
  if (!integer(part?.exact)) return null;
  const asOf = panel.header?.asOf, readAt = part.readAt ?? (Date.now() - Date.parse(asOf) < usageLifetime ? null : asOf);
  return { exact: part.exact, held: Boolean(part.readAt),
    note: readAt ? seen(readAt) + " 的读数" : part.coverage === "partial" ? "部分覆盖" : "" };
}

const newer = (a, b) => Date.parse(a) > Date.parse(b);
// A page that was away has not drawn every packet that the store took. Of the readings that both still have, each supplier
// that `missing` names keeps its later one. The total is the later one too, made of these same readings.
function latest(page, stored, missing) {
  if (!page || !stored) return page ?? stored;
  const [recent, other] = newer(stored.at, page.at) ? [stored, page] : [page, stored];
  const whole = integer(stored.exact) && (!integer(page.exact) || newer(stored.readAt, page.readAt)) ? stored : page;
  const parts = new Map(page.parts);
  let { exact } = whole;
  for (const provider of missing) {
    const drawn = page.parts.get(provider), kept = stored.parts.get(provider);
    const part = kept && (!drawn || newer(kept.readAt, drawn.readAt)) ? kept : drawn;
    if (!part) continue;
    parts.set(provider, part);
    if (integer(exact)) exact += part.exact - (whole.parts.get(provider)?.exact ?? 0);
  }
  return { at: recent.at, from: page.from, delta: recent.delta ?? other.delta, exact, readAt: whole.readAt, parts };
}

export function createUsageHold(suppliers, sameDay) {
  const shown = new Map();
  // `period` is what the packet of `asOf` says about `id`, undefined if it says nothing.
  return function settle(id, asOf, period) {
    const from = Date.parse(period?.from);
    // The same days begin at the same midnight, if both name it. In another time zone they are other days.
    const comparable = last => last && (undated.has(id) || sameDay(last.at, asOf ?? Date.now())
      && !(Math.abs(last.from - from) > 0)) ? last : null;
    let before = comparable(shown.get(id));
    // What the store kept of the missing readings, from the packets before this one.
    if (period?.heldUsage) {
      const { heldUsage, ...wire } = period;
      before = latest(before, comparable({ ...heldUsage, parts: new Map(heldUsage.parts.map(part => [part.provider, part])) }),
        suppliers.filter(provider => !integer(wire.parts?.find(part => part.provider === provider)?.exact)));
      period = wire;
    }
    if (!period && !before) return undefined;
    const parts = suppliers.flatMap(provider => {
      const now = period?.parts?.find(part => part.provider === provider), held = before?.parts.get(provider);
      if (integer(now?.exact) || !held) return now ? [now] : [];
      return [{ ...held, coverage: now?.coverage ?? "unavailable", reasons: now?.reasons ?? [] }];
    });
    const held = parts.filter(part => part.readAt);
    const own = integer(period?.exact);
    // The service adds up what it could read.
    const total = own ? { exact: period.exact + held.reduce((sum, part) => sum + part.exact, 0) }
      : integer(before?.exact) ? { exact: before.exact, readAt: before.readAt } : { exact: period?.exact };
    const delta = integer(period?.openaiEstimatedDelta) || !before ? period?.openaiEstimatedDelta : before.delta;
    const at = asOf ?? before?.at;
    shown.set(id, { at, from: from || before?.from, delta, exact: total.exact, readAt: total.readAt ?? at,
      parts: new Map(parts.filter(part => integer(part.exact)).map(part => [part.provider, { ...part, readAt: part.readAt ?? at }])) });
    return { coverage: "unavailable", reasons: [], ...period, period: id, parts, openaiEstimatedDelta: delta, ...total,
      ...(own && held.length && { including: held.map(({ provider, readAt }) => ({ provider, readAt })) }) };
  };
}

// A moving window has a new `from` on every packet. Use the same period and
// civil-day rule as the live strip, including when the previous row was partial.
export function heldUsage(suppliers, previous, row) {
  const { value, asOf, key: { canonicalTz, timeRange } } = row;
  if (integer(value.exact) && suppliers.every(provider => integer(value.parts?.find(p => p.provider === provider)?.exact))
      && (integer(value.openaiEstimatedDelta)
        || !integer(previous.value.openaiEstimatedDelta) && !integer(previous.heldUsage?.delta))) return undefined;
  const day = days(canonicalTz);
  const settle = createUsageHold(suppliers, (a, b) => day(new Date(a)) === day(new Date(b)));
  settle(timeRange, previous.asOf, previous.value);
  const next = settle(timeRange, asOf, value);
  // DeepSeek's per-route numbers are part of its count. No account data or
  // model list from another reading belongs to a supplier's contribution.
  // Only a reading that had everything tells that a route which it does not
  // name was not used, so its own coverage stays with it, however often the
  // count is missing after it.
  const read = [previous.value, previous.value.heldUsage].flatMap(from => from?.parts ?? [])
    .find(part => part.provider === "deepseek" && integer(part.exact));
  const parts = next.parts.filter(part => part.readAt).map(({ provider, exact, readAt, details }) =>
    ({ provider, exact, readAt, ...(provider === "deepseek" && details && { details }),
      ...(provider === "deepseek" && read?.coverage && { coverage: read.coverage }) }));
  const delta = !integer(value.openaiEstimatedDelta) ? next.openaiEstimatedDelta : undefined;
  if (!parts.length && !next.readAt && !integer(delta)) return undefined;
  return { at: previous.asOf, parts, ...(next.readAt && { exact: next.exact, readAt: next.readAt }), delta };
}
