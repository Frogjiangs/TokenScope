// For the specs that write balance rows: the list of figures that the server makes of them (Analytics/QuotaFigures.cs).
import { createConversions, createQuotaFigures } from "../../src/TokenScope.App/wwwroot/quota-figures.js";

const iso = value => value == null || !Number.isFinite(new Date(value).getTime()) ? null : new Date(value).toISOString();
// The names are written out here as the server makes them: a page that asks for another one finds no reading.
const word = name => (name ?? "").toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-|-$/g, "");
const after = part => part ? "." + part : "";
function limitOf({ provider, slot, pool, minutes = 10080 }) {
  if (provider === "openai") return { id: "openai." + (minutes % 1440 ? minutes / 60 + "h" : minutes / 1440 + "d"), minutes };
  if (provider === "anthropic") {
    const session = pool?.scope === "five_hour", part = session || pool?.scope === "weekly_all" ? "" : pool?.scope?.replace("weekly_", "");
    const model = part === "scoped" && word(pool.model);
    return { id: `claude.${pool?.slot ?? slot}.${session ? "5h" : "7d"}${after(part)}${model ? "-" + model : ""}`, minutes: session ? 300 : 10080 };
  }
  const gemini = pool?.groupName?.toLowerCase() === "gemini models" || pool?.groupName == null && /^gemini /i.test(pool?.poolName ?? "");
  return { id: `google${slot > 1 ? "-" + slot : ""}.${gemini ? "gemini" : "other"}.${pool?.windowSeconds === 18000 ? "5h" : "7d"}`
    + after(gemini ? "" : word(pool?.groupName ?? pool?.poolName)), minutes: pool?.windowSeconds / 60, name: gemini ? "gemini" : "other" };
}

// A row without a number leaves the last one of the same account standing (its own `last`, or that of `before`), and says why.
export function quotaOf(rows, before = []) {
  const list = new Map();
  for (const row of rows) {
    if (row.state === "inactive" || row.reasons?.includes("inactive")) continue;
    const { id, minutes, name } = limitOf(row), last = row.last ?? before.find(figure => figure.id === id && figure.account === row.scopeKey);
    if (list.has(id) && row.remainingPercent == null) continue;
    const left = row.remainingPercent ?? null, read = left == null ? last : { left, readAt: iso(row.observedAt), resetsAt: iso(row.resetAt) };
    // Of two rows for one pool the newer one counts. Two of the same moment that differ disagree: neither is a reading to show.
    const other = list.get(id), twice = other?.left != null && left != null;
    if (twice && Date.parse(other.readAt) > Date.parse(read.readAt)) continue;
    const conflict = row.state === "conflict" || other?.hold === "conflict"
      || twice && other.readAt === read.readAt && (other.left !== left || other.resetsAt !== read.resetsAt);
    list.set(id, { id, provider: row.provider, slot: name ?? row.pool?.slot ?? row.slot ?? "current", minutes, source: "official", account: row.scopeKey,
      left: null, readAt: null, resetsAt: null, ...((conflict ? last : read) && { left: (conflict ? last : read).left, readAt: (conflict ? last : read).readAt, resetsAt: (conflict ? last : read).resetsAt }),
      hold: conflict ? "conflict" : row.state === "disconnected" || row.withdrawalReason === "disconnected" ? "lost" : null });
  }
  return [...list.values()].map(figure => ({ ...figure,
    staleAt: figure.readAt && iso(Date.parse(figure.readAt) + (figure.provider === "google" ? 17 : 15) * 60000) }));
}

// The same from rows that name a limit by its length only, as the compact view shows them.
export const quotaOfWindows = (rows, before) => quotaOf(rows.map(row => ({ ...row, scopeKey: "any",
  pool: row.provider === "anthropic" ? { slot: row.slot, scope: row.minutes === 300 ? "five_hour" : "weekly_all" }
    : row.provider === "google" ? { groupName: "Gemini Models", windowSeconds: row.minutes * 60 } : null })), before);

// For the specs that write the packets of the Claude and the Google page: figures and conversions that always go with what
// the page has got at the moment.
const lastPoint = ({ history }) => {
  const point = history?.findLast(row => row.remainingPercent != null);
  return point && { left: point.remainingPercent, readAt: iso(point.checkedAt), resetsAt: iso(point.resetAt) };
};
export const withFigures = ctx => Object.defineProperties(ctx, {
  figures: { configurable: true, get() {
    const figures = createQuotaFigures({ setTimer: () => 0, clearTimer() {} });
    figures.take(quotaOf([
      ...(ctx.schemeB?.accounts ?? []).flatMap(({ slot, scopeKey, pools = [] }) => pools.map(pool => ({ ...pool, provider: "anthropic", scopeKey,
        pool: { slot, scope: pool.scope, model: pool.model } }))),
      ...(ctx.agObs?.instances ?? []).flatMap(({ instanceKey, pools = [] }, i) => pools.map(pool => ({ ...pool.current, provider: "google", slot: i + 1,
        scopeKey: instanceKey, pool, last: lastPoint(pool), observedAt: pool.current?.checkedAt ?? pool.current?.observedAt }))),
    ]));
    return figures;
  } },
  conversions: { configurable: true, get() {
    const conversions = createConversions(), { openai = { models: [] }, anthropic, google } = ctx.heroEstimates ?? {};
    conversions.take({ openai, anthropic: { accounts: anthropic?.accounts ?? [] }, google: { windows: google?.windows ?? [] } });
    return conversions;
  } },
});

// What a card is drawn from. Without rows the readings are those of the conversions themselves.
export function drawnFrom(rows, estimates, before = []) {
  const { openai, anthropic, google } = estimates, quoted = [
    ...(openai?.remainingPercent == null ? [] : [{ ...openai, provider: "openai" }]),
    ...anthropic.accounts.map(row => ({ ...row, provider: "anthropic", pool: { slot: row.slot, scope: row.windowScope } })),
    ...google.windows.map(row => ({ ...row, provider: "google", pool: { groupName: "Gemini Models", windowSeconds: row.windowKind === "5h" ? 18000 : 604800 } })),
  ].filter(row => row.remainingPercent != null).map(row => ({ ...row, scopeKey: "any", resetAt: row.resetsAt }));
  const figures = createQuotaFigures({ setTimer: () => 0, clearTimer() {} }), conversions = createConversions();
  figures.take(quotaOf(rows ?? quoted, before));
  conversions.take(estimates);
  return { figures, conversions };
}
