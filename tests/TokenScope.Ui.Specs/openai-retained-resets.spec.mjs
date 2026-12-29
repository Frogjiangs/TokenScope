import assert from "node:assert/strict";
import { test } from "node:test";
import { quotaHistoryForAccount, quotaHistoryReviser } from "../../src/TokenScope.App/wwwroot/quota-history-coverage.js";

const noon = Date.parse("2026-12-24T12:00:00-05:00");
const at = m => new Date(noon + m * 60000).toISOString();
const series = { windowName: "secondary", seriesKey: "shared" };
const run = (accountKey, from, through) => ({ ...series, accountKeySource: "codex_account_id",
  accountKey, from: at(from), through: at(through), resetTimes: [] });
const sample = m => ({ ...series, source: "codex_app_server_v2", observedAt: at(m), usedPercent: 0 });

// Only A's polls either side of B survived sampling. B's low point came
// from the reset judged inside B's login before the service sampled it.
function replies(cause) {
  const peak = cause === "peak";
  const reset = { ...series, observedAt: at(-23), beforeObservedAt: at(peak ? -24 : -25),
    beforeUsedPercent: peak ? 78 : 80, afterUsedPercent: peak ? 74 : 0 };
  const left = run("A", -26, -26), right = run("A", -2, -2);
  const own = { ...run("B", -25, -3), resetTimes: [reset.observedAt], additionalResets: [reset] };
  const old = { generatedAt: at(0), windowStart: at(-90 * 1440), windowEnd: at(0),
    points: [sample(-26), sample(-2)], accountRuns: [left, own, right], resetEvents: [] };
  const saved = quotaHistoryForAccount(old, "B");
  saved.windowReceipts = { secondary: 123 };
  const fresh = { ...old, generatedAt: at(1), windowStart: at(1 - 90 * 1440), windowEnd: at(1),
    accountRuns: [peak ? run("A", -26, -25) : left, cause === "confirmation" ? run("A", -3, -2) : right] };
  return { saved, fresh, own, reset };
}

for (const cause of ["confirmation", "peak", "conflict"]) {
  test(`a sampled login loses its reset when the service withdraws the ${cause} evidence`, () => {
    const { fresh, saved, reset } = replies(cause);
    assert.deepEqual(quotaHistoryForAccount(fresh, "B").points, []);
    assert.deepEqual(saved.resetEvents, [reset]);
    const revise = quotaHistoryReviser(fresh, "B");
    for (const history of [saved, { ...saved, accountRuns: saved.accountRuns.map(({ resetTimes, ...r }) => r) }]) {
      const copy = structuredClone(history);
      const result = revise(history);
      assert.deepEqual(result.resetEvents, []);
      assert.deepEqual(result.accountRuns.flatMap(r => r.resetTimes ?? []), []);
      assert.deepEqual(result.unverifiedResets ?? [], cause === "conflict" ? [{ ...series, observedAt: at(-23) }] : []);
      assert.deepEqual(result.points, saved.points);
      assert.deepEqual(result.points.map(p => [p.observedAt, p.usedPercent]), [[at(-23), reset.afterUsedPercent]]);
      assert.deepEqual(result.windowReceipts, saved.windowReceipts);
      assert.equal(result.generatedAt, saved.generatedAt);
      assert.equal(revise(result), result);
      assert.deepEqual(history, copy);
    }
  });
}

test("only explicit, newer account evidence over the entire old login can retire its reset", () => {
  const { saved, fresh, own } = replies("conflict");
  const [left, right] = fresh.accountRuns;
  const { resetTimes, ...legacy } = left;
  for (const [name, change] of Object.entries({
    empty: { points: [] },
    earlier: { generatedAt: at(-1) },
    samePacket: { generatedAt: saved.generatedAt },
    undated: { generatedAt: undefined },
    clippedStart: { windowStart: at(-24) },
    clippedEnd: { windowEnd: at(-3) },
    noStart: { windowStart: undefined },
    noEnd: { windowEnd: undefined },
    beforeOnly: { points: [sample(-26)] },
    afterOnly: { points: [sample(-2)] },
    otherWindow: { points: fresh.points.map(p => ({ ...p, windowName: "primary" })) },
    otherSeries: { points: fresh.points.map(p => ({ ...p, seriesKey: "another" })) },
    local: { points: fresh.points.map(p => ({ ...p, source: "codex_jsonl" })) },
    missingTimes: { accountRuns: [legacy, right] },
    nullTimes: { accountRuns: [left, { ...right, resetTimes: null }] },
    noList: { resetEvents: undefined },
    stillConfirmed: { accountRuns: [left, own, right] },
  })) assert.equal(quotaHistoryReviser({ ...fresh, ...change }, "B")(saved), saved, name);

  for (const accountRuns of [undefined, [], [run("C", -25, -3)]]) {
    const history = { ...saved, accountRuns };
    assert.equal(quotaHistoryReviser(fresh, "B")(history), history);
  }
});

test("evidence for a short login does not retire an earlier reset or a new one", () => {
  const { saved, fresh, own, reset } = replies("conflict");
  const earlier = { ...reset, observedAt: at(-50), beforeObservedAt: at(-51) };
  const oldRun = { ...run("B", -52, -42), resetTimes: [earlier.observedAt] };
  const history = { ...saved, points: [sample(-50), ...saved.points], resetEvents: [earlier, reset],
    accountRuns: [oldRun, ...saved.accountRuns] };
  const revised = quotaHistoryReviser(fresh, "B")(history);
  assert.deepEqual(revised.resetEvents, [earlier]);
  assert.deepEqual(revised.accountRuns.flatMap(r => r.resetTimes), [at(-50)]);
  assert.deepEqual(revised.points.map(p => p.observedAt), [at(-50), at(-23)]);

  const next = { ...reset, observedAt: at(-22), beforeObservedAt: at(-23) };
  const confirmed = { ...fresh, accountRuns: [...fresh.accountRuns,
    { ...own, resetTimes: [next.observedAt], additionalResets: [next] }] };
  const retired = quotaHistoryReviser(confirmed, "B")(saved);
  assert.deepEqual(retired.resetEvents, []);
  assert.deepEqual(retired.accountRuns[0].resetTimes, []);
  assert.deepEqual(retired.points, saved.points);
  assert.deepEqual(retired.unverifiedResets, [{ ...series, observedAt: reset.observedAt }]);
  const replacement = quotaHistoryForAccount(confirmed, "B");
  assert.deepEqual(replacement.resetEvents, [next]);
  assert.deepEqual(replacement.points.map(p => p.observedAt), [at(-22)]);
});

// The request is rounded up to whole days and always extends to now.
// Both extra B logins are outside the selected Oct 18 to Dec 24 dates.
for (const [side, stamp, now] of [
  ["before the first day", "2026-10-17T22:01:00-04:00", 0],
  ["at the next midnight", "2026-12-25T00:00:00-05:00", 1440],
]) {
  test(`a custom range retains the low but not its withdrawn reset when B also reset ${side}`, () => {
    const { fresh, own, reset } = replies("conflict");
    const other = (Date.parse(stamp) - noon) / 60000;
    const range = { start: Date.parse("2026-10-18T00:00:00-04:00"),
      end: now ? Date.parse("2026-12-25T00:00:00-05:00") : noon, includeEnd: !now };
    const outside = { ...reset, beforeObservedAt: at(other - 2), observedAt: at(other) };
    const extra = { ...run("B", other - 2, other + 20), resetTimes: [outside.observedAt], additionalResets: [outside] };
    const packet = { ...fresh, generatedAt: at(now + 1), windowEnd: at(now + 1), windowStart: at(1 - 68 * 1440),
      points: [other - 3, other + 21, -26, -2].sort((a, b) => a - b).map(sample),
      accountRuns: [...fresh.accountRuns, run("A", other - 3, other - 3), extra, run("A", other + 21, other + 21)] };
    const old = { ...packet, windowStart: at(-68 * 1440), windowEnd: at(now), generatedAt: at(now),
      accountRuns: [...packet.accountRuns, own] };
    const saved = quotaHistoryForAccount(old, "B", range);
    assert.deepEqual(saved.points.map(p => p.observedAt), [reset.observedAt]);
    assert.deepEqual(quotaHistoryForAccount(packet, "B", range).points, []);
    assert.deepEqual(quotaHistoryForAccount(packet, "B").points.map(p => p.observedAt), [outside.observedAt]);
    assert.deepEqual(quotaHistoryForAccount(packet, "A", range).resetEvents, []);
    assert.equal(quotaHistoryReviser({ ...packet, accountRuns: old.accountRuns }, "B")(saved), saved);
    const revise = quotaHistoryReviser(packet, "B");
    for (const history of [saved, { ...saved, accountRuns: saved.accountRuns.map(({ resetTimes, ...r }) => r) }]) {
      const result = revise(history);
      assert.deepEqual(result.resetEvents, [outside]);
      assert.deepEqual(result.unverifiedResets, [{ ...series, observedAt: reset.observedAt }]);
      assert.deepEqual(result.points, saved.points);
      assert.equal(revise(result), result);
    }
  });
}

// New replies prepend the later, offscreen login. Older saves could
// contain several copies of it, in front of and behind the plotted low.
function retainedLow(order) {
  const { fresh, saved, own, reset } = replies("conflict");
  const low = { ...reset, beforeObservedAt: at(-52), observedAt: at(-50), afterUsedPercent: 74 };
  const earlier = { ...run("B", -59, -30), resetTimes: [low.observedAt] };
  const history = { ...saved, points: [{ ...sample(-50), usedPercent: 74 }],
    accountRuns: order.map(i => ({ ...(i ? saved.accountRuns[0] : earlier) })),
    resetEvents: order.map(i => ({ ...(i ? reset : low) })) };
  const packet = { ...fresh, points: [sample(-60), ...fresh.points], accountRuns: [own, ...fresh.accountRuns] };
  return { history, packet, low, reset };
}

test("partial coverage of an earlier low cannot borrow coverage from a later retained login", () => {
  const { history, packet } = retainedLow([1, 1, 1, 0, 1]);
  const copy = structuredClone(history);
  for (const change of [
    { windowStart: at(-55) },
    { points: [sample(-52), ...packet.points.slice(1)] },
  ]) assert.equal(quotaHistoryReviser({ ...packet, ...change }, "B")(history), history);
  assert.deepEqual(history, copy);
});

test("two different offscreen resets ahead of the selected day cannot retire its partially covered low", () => {
  const { history, packet, reset } = retainedLow([1, 0]);
  const later = { ...reset, observedAt: at(10), beforeObservedAt: at(8) };
  const login = { ...run("B", 8, 30), resetTimes: [later.observedAt] };
  history.accountRuns.splice(1, 0, login);
  history.resetEvents.splice(1, 0, later);
  const revise = quotaHistoryReviser({ ...packet, generatedAt: at(32), windowStart: at(-55), windowEnd: at(32),
    points: [sample(-52), ...packet.points.slice(1), sample(31)], accountRuns: [...packet.accountRuns, login] }, "B");
  assert.equal(revise(history), history);
});

// The first reread added a shorter version of B's run. It started at
// the plotted low and confirmed only the reset after the selected day.
function overlappingRuns() {
  const low = { ...series, beforeObservedAt: at(-9), observedAt: at(0), beforeUsedPercent: 80, afterUsedPercent: 0 };
  const later = { ...low, beforeObservedAt: at(1439), observedAt: at(1441) };
  const long = { ...run("B", -9, 1461), resetTimes: [low.observedAt, later.observedAt] };
  const short = { ...run("B", 0, 1461), resetTimes: [later.observedAt] };
  const history = { generatedAt: at(1470), points: [sample(0)], windowReceipts: { secondary: 123 },
    accountRuns: [short, long], resetEvents: [later, low] };
  const packet = { generatedAt: at(1471), windowStart: at(-7), windowEnd: at(1471),
    points: [sample(-6), sample(1462)], accountRuns: [short], resetEvents: [later] };
  return { history, packet, low, later };
}

for (const outsideA of [false, true]) {
  test(`an overlapping run cannot withdraw the earlier run's reset (${outsideA ? "A outside" : "only B"})`, () => {
    const { history, packet, low, later } = overlappingRuns();
    if (outsideA) packet.accountRuns.push(run("A", 1462, 1462));
    // The bounds govern reset recovery. Keep unclaimed edge samples, but
    // never connect across B's run or show a sample later claimed by A.
    assert.deepEqual(quotaHistoryForAccount(packet, "B", { start: noon, end: noon + 86400000 }).points,
      outsideA ? [sample(-6)] : [sample(-6), { ...sample(1462), breakBefore: true }]);
    const partial = quotaHistoryReviser(packet, "B");
    const full = quotaHistoryReviser({ ...packet, windowStart: at(-10), points: [sample(-10), sample(1462)] }, "B");
    for (const saved of [history, { ...history, accountRuns: history.accountRuns.map(({ resetTimes, ...r }) => r) }]) {
      const copy = structuredClone(saved);
      assert.equal(partial(saved), saved);
      const corrected = full(saved);
      assert.deepEqual(corrected.resetEvents, [later]);
      assert.deepEqual(corrected.unverifiedResets, [{ ...series, observedAt: low.observedAt }]);
      assert.ok(corrected.accountRuns.every(r => !r.resetTimes?.includes(low.observedAt)));
      assert.deepEqual(corrected.points, saved.points);
      assert.deepEqual(corrected.windowReceipts, saved.windowReceipts);
      assert.equal(full(corrected), corrected);
      assert.deepEqual(saved, copy);
    }
  });
}

test("a covered run must have claimed the reset even if both readings fall within its dates", () => {
  const { history, packet, low } = overlappingRuns();
  history.accountRuns[0] = { ...history.accountRuns[0], from: at(-5) };
  history.resetEvents.push({ ...low, beforeObservedAt: at(-2), beforeUsedPercent: 82 });
  const copy = structuredClone(history);
  assert.equal(quotaHistoryReviser(packet, "B")(history), history);
  assert.deepEqual(history, copy);
});

test("an uncovered tail that never claimed the low cannot block its withdrawal", () => {
  const { history, packet, low, later } = overlappingRuns();
  // The tail extends beyond the last sample. Without a list, its start
  // still excludes the actual high even though it precedes the low.
  history.accountRuns[0] = { ...run("B", -4, 1465), resetTimes: [later.observedAt] };
  const revise = quotaHistoryReviser({ ...packet, windowStart: at(-10), points: [sample(-10), sample(1462)] }, "B");
  for (const saved of [history, { ...history, accountRuns: history.accountRuns.map(({ resetTimes, ...r }) => r) }]) {
    const result = revise(saved);
    assert.deepEqual(result.resetEvents, [later]);
    assert.deepEqual(result.unverifiedResets, [{ ...series, observedAt: low.observedAt }]);
    assert.deepEqual(result.points, saved.points);
  }
});

test("an ambiguous overlap needs coverage of both possible claims, including after column storage", () => {
  const { history, packet, low, later } = overlappingRuns();
  history.accountRuns[0] = { ...run("B", -5, 1461), resetTimes: [low.observedAt.replace("Z", "+00:00"), later.observedAt] };
  history.resetEvents.push({ ...low, beforeObservedAt: at(-2), beforeUsedPercent: 82 });
  const partial = quotaHistoryReviser(packet, "B");
  const full = quotaHistoryReviser({ ...packet, windowStart: at(-10), points: [sample(-10), sample(1462)] }, "B");
  for (const saved of [history, { ...history, accountRuns: history.accountRuns.map(({ resetTimes, ...r }) => r) }]) {
    assert.equal(partial(saved), saved);
    const corrected = full(saved);
    assert.deepEqual(corrected.resetEvents, [later]);
    assert.deepEqual(corrected.unverifiedResets, [{ ...series, observedAt: low.observedAt }]);
    assert.ok(corrected.accountRuns.every(r => !r.resetTimes || r.resetTimes.length === 1));
  }
});

test("a split must not transfer a retained reset to a shorter overlapping run", () => {
  const { history, packet, low, later } = overlappingRuns();
  const revise = quotaHistoryReviser({ ...packet, accountRuns: [run("A", 20, 20),
    { ...run("B", 1439, 1461), resetTimes: [later.observedAt] }] }, "B");
  const split = revise(history);
  assert.deepEqual(split.resetEvents, history.resetEvents);
  assert.deepEqual(split.accountRuns.map(r => r.resetTimes), [[], [later.observedAt], [low.observedAt], [later.observedAt]]);
  assert.deepEqual(split.points, history.points);
  assert.equal(revise(split), split);
});

test("delayed ownership evidence finds a fully covered low after a later retained reset", () => {
  const { history, packet, low, reset } = retainedLow([1, 0]);
  const copy = structuredClone(history);
  const revise = quotaHistoryReviser(packet, "B");
  const result = revise(history);
  assert.deepEqual(result.resetEvents, [reset]);
  assert.deepEqual(result.accountRuns.map(r => r.resetTimes), [[reset.observedAt], []]);
  assert.deepEqual(result.unverifiedResets, [{ ...series, observedAt: low.observedAt }]);
  assert.deepEqual(result.points, history.points);
  assert.equal(revise(result), result);
  assert.deepEqual(history, copy);
});

test("duplicate retained runs, events and saved warnings yield one warning per window, series and instant", () => {
  const { history, packet, low } = retainedLow([1, 1, 1, 0, 1, 0]);
  history.resetEvents[1].beforeObservedAt = at(-24);
  history.resetEvents[2].beforeUsedPercent = 81;
  const pending = { ...series, observedAt: low.observedAt };
  const elsewhere = [{ ...pending, windowName: "primary" }, { ...pending, seriesKey: "other" }];
  const revise = quotaHistoryReviser(packet, "B");
  for (const warnings of [[], [pending, { ...pending, observedAt: pending.observedAt.replace("Z", "+00:00") }]]) {
    const result = revise({ ...history, unverifiedResets: [...elsewhere, ...warnings] });
    assert.deepEqual(result.unverifiedResets, [...elsewhere, pending]);
    assert.deepEqual(result.resetEvents, history.resetEvents.filter(e => e.observedAt !== low.observedAt));
    assert.ok(result.accountRuns.every(r => !r.resetTimes.includes(low.observedAt)));
    assert.deepEqual(result.points, history.points);
    assert.equal(revise(result), result);
    const old = { ...result, unverifiedResets: [...result.unverifiedResets, pending] };
    assert.deepEqual(revise(old), result);
  }
});

test("only B is named in the sampled series and its other login cannot keep a withdrawn reset", () => {
  const { history, packet, low, reset } = retainedLow([0, 1]);
  const [own, other] = packet.accountRuns;
  for (const accountRuns of [[own], [own, { ...other, seriesKey: "other" }]]) {
    const fresh = { ...packet, accountRuns };
    assert.deepEqual(quotaHistoryForAccount(fresh, "B", { end: noon - 30 * 60000 }).points,
      [sample(-60), sample(-26), { ...sample(-2), breakBefore: true }]);
    const revise = quotaHistoryReviser(fresh, "B");
    assert.ok(revise);
    const result = revise(history);
    assert.deepEqual(result.resetEvents, [reset]);
    assert.deepEqual(result.unverifiedResets, [{ ...series, observedAt: low.observedAt }]);
    assert.deepEqual(result.points, history.points);
    assert.equal(revise(result), result);
  }
});

test("a retained run loses only the unconfirmed reset, even when another account splits it", () => {
  const { fresh, saved, reset } = replies("conflict");
  const second = { ...reset, beforeObservedAt: at(-7), observedAt: at(-5) };
  const history = { ...saved, points: [...saved.points, sample(-5)], resetEvents: [reset, second],
    accountRuns: [{ ...run("B", -25, -3), resetTimes: [reset.observedAt, second.observedAt] }] };
  for (const split of [false, true]) {
    const kept = { ...run("B", split ? -13 : -25, -3), resetTimes: [second.observedAt.replace("Z", "+00:00")] };
    const accountRuns = [...fresh.accountRuns, kept, ...(split ? [run("A", -14, -14)] : [])];
    const result = quotaHistoryReviser({ ...fresh, accountRuns }, "B")(history);
    assert.deepEqual(result.resetEvents, [second]);
    assert.deepEqual(result.accountRuns.map(r => r.resetTimes), split ? [[], [at(-5)]] : [[at(-5)]]);
    assert.deepEqual(result.points.map(p => p.observedAt), [at(-23), at(-5)]);
    assert.deepEqual(result.unverifiedResets ?? [], split ? [] : [{ ...series, observedAt: at(-23) }]);
  }
});

test("confirmation at the same time must belong to the same window, series and account", () => {
  const { fresh, saved, own } = replies("conflict");
  for (const other of [{ windowName: "primary" }, { seriesKey: "another" }]) {
    const accountRuns = [...fresh.accountRuns, { ...own, ...other }];
    const result = quotaHistoryReviser({ ...fresh, accountRuns }, "B")(saved);
    assert.deepEqual(result.resetEvents, []);
    assert.deepEqual(result.points, saved.points);
  }
  const reassigned = [...fresh.accountRuns, { ...own, accountKey: "A" }];
  assert.equal(quotaHistoryReviser({ ...fresh, accountRuns: reassigned }, "B")(saved), null);
  assert.equal(quotaHistoryReviser(fresh, "C")(saved), saved);
});

test("a current login still requires a complete list and full request and sample coverage", () => {
  const { fresh, saved } = replies("conflict");
  const [left, right] = fresh.accountRuns;
  const current = run("B", -25, -3);
  const packet = { ...fresh, accountRuns: [left, current, right] };
  for (const change of [{ resetTimes: undefined }, { resetTimes: null }, { resetTimes: ["invalid"] },
    { resetTimes: [at(-30)] }, { seriesKey: null, resetTimes: [at(-23)] },
    { from: undefined }, { through: at(-26) }, { accountKeySource: undefined }]) {
    const accountRuns = [left, { ...current, ...change }, right];
    assert.equal(quotaHistoryReviser({ ...fresh, accountRuns }, "B")(saved), saved);
  }
  for (const change of [{ generatedAt: at(0) }, { generatedAt: at(-1) }, { windowStart: at(-24) },
    { windowEnd: at(-3) }, { points: [sample(-24), sample(-2)] }, { points: [sample(-26), sample(-4)] }])
    assert.equal(quotaHistoryReviser({ ...packet, ...change }, "B")(saved), saved);
  for (const change of [
    { windowStart: at(-25), points: [sample(-25), sample(-2)], accountRuns: [current, right] },
    { points: [sample(-26), sample(-3)], accountRuns: [left, current] },
  ]) assert.deepEqual(quotaHistoryReviser({ ...packet, ...change }, "B")(saved).resetEvents, []);
});

test("both saved copies share the same scan of interleaved series", () => {
  const { saved, fresh } = replies("conflict");
  const repeat = rows => rows.flatMap(row => Array.from({ length: 32 }, (_, i) => ({ ...row, seriesKey: String(i) })));
  const history = { ...saved, points: repeat(saved.points), accountRuns: repeat(saved.accountRuns),
    resetEvents: repeat(saved.resetEvents) };
  let reads = 0;
  const points = repeat(fresh.points).map(point => ({ ...point, get seriesKey() { reads++; return point.seriesKey; } }));
  const revise = quotaHistoryReviser({ ...fresh, points, accountRuns: repeat(fresh.accountRuns) }, "B");
  for (const copy of [history, structuredClone(history)]) {
    const result = revise(copy);
    assert.deepEqual(result.resetEvents, []);
    assert.deepEqual(result.points, copy.points);
    assert.equal(result.unverifiedResets.length, 32);
  }
  assert.ok(reads <= 2 * points.length, `${reads} series lookups across ${points.length} samples`);
});

// Split-run coverage bounds and columnar (omitted resetTimes) regressions from r45-reset-end-review.
function splitFixture() {
  const start = Date.parse("2026-10-18T00:00:00-04:00");
  const stamp = m => new Date(start + m * 60000).toISOString();
  const id = { windowName: "secondary", seriesKey: "s" };
  const pt = m => ({ ...id, observedAt: stamp(m), usedPercent: 0, remainingPercent: 100, source: "codex_app_server_v2" });
  const reset = (m, b, after = 0, before = 80) => ({
    ...id, observedAt: stamp(m), ...(b == null ? {} : { beforeObservedAt: stamp(b) }),
    beforeUsedPercent: before, afterUsedPercent: after,
  });
  const login = (accountKey, from, through, events = []) => ({
    ...id, from: stamp(from), through: stamp(through), accountKey, accountKeySource: "codex_account_id",
    resetTimes: events.map(e => e.observedAt), ...(events.length ? { additionalResets: events } : {}),
  });
  const packet = (offset, ticks, accountRuns) => ({
    windowStart: stamp(-660 + offset), windowEnd: stamp(97260 + offset),
    generatedAt: stamp(97260 + offset), points: ticks.map(pt), resetEvents: [], accountRuns,
  });
  const omitTimes = h => ({ ...h, accountRuns: h.accountRuns.map(({ resetTimes, ...r }) => r) });
  const countAt = (h, m = 0) => {
    const n = rows => (rows ?? []).filter(e => Date.parse(e.observedAt) === start + m * 60000).length;
    return `${n(h.resetEvents)}/${n(h.unverifiedResets)}`;
  };
  return { start, stamp, id, pt, reset, login, packet, omitTimes, countAt, bounds: { start, end: start + 86400000 } };
}

for (const layout of ["A", "AB", "B", "B-no-left"]) {
  for (const format of ["rows", "columns"]) {
    test(`a left-cut split run keeps partial refreshes and withdraws full coverage (${layout}, ${format})`, () => {
      const { stamp, reset, login, packet, omitTimes, countAt, bounds } = splitFixture();
      const solo = layout === "A", end = solo ? 20 : 1461;
      const low = reset(0, -9), late = reset(1441, 1439);
      const events = solo ? [low] : [low, late];
      const before = packet(0, [-610, end + 1, 97232], [login("B", -20, end, events)]);
      const cut = packet(1, [-610, end + 1, 97232], [login("A", -610, -20), login("B", -9, end, events)]);
      const previous = quotaHistoryForAccount(before, "B", bounds);
      const saved = quotaHistoryReviser(cut, "B")(previous);
      assert.equal(saved.accountRuns[0].from, stamp(-9));
      assert.equal(saved.resetEvents[0].beforeObservedAt, stamp(-9));
      const stored = format === "columns" ? omitTimes(saved) : saved;

      for (const full of [false, true]) {
        const fresh = packet(full ? 2 : 652, [full ? -610 : -6, end + 1, 97232], [
          ...(full && layout !== "B-no-left" ? [login("A", -610, -20)] : []),
          ...(solo ? [] : [login("B", 0, end, [late])]),
          ...(layout === "B" || layout === "B-no-left" ? [] : [login("A", end + 1, 97232)]),
        ]);
        const revise = quotaHistoryReviser(fresh, "B");
        const result = revise ? revise(stored) : stored;
        assert.equal(countAt(result, 0), full ? "0/1" : "1/0", `${layout} ${format} full=${full}`);
        const rightClaim = layout === "A" || layout === "AB";
        assert.deepEqual(result.points, rightClaim ? saved.points.filter(p => p.observedAt <= stamp(end)) : saved.points);
        if (revise) assert.equal(revise(result), result);
      }
    });
  }
}

for (const format of ["rows", "columns"]) {
  test(`an online interior cut keeps partial refreshes and withdraws only full coverage (${format})`, () => {
    const { stamp, reset, login, packet, omitTimes, countAt, bounds } = splitFixture();
    const low = reset(0, -9), late = reset(1441, 1439);
    const first = packet(0, [-610, 1462, 97232], [login("B", -20, 1461, [low, late])]);
    const oCut = packet(642, [-15, 1462, 97232], [login("A", -15, -15), login("B", 0, 1461, [late])]);
    const previous = quotaHistoryForAccount(first, "B", bounds);
    const reviseCut = quotaHistoryReviser(oCut, "B");
    const split = reviseCut(previous);
    assert.equal(countAt(split, 0), "1/0");
    assert.equal(split.accountRuns[0].coverageThrough, stamp(-15));
    assert.equal(split.accountRuns[1].coverageFrom, stamp(-15));

    const stored = format === "columns" ? omitTimes(split) : split;
    for (const [startTick, rightA] of [[-6, false], [-6, true], [0, false]]) {
      const partial = packet(652, [startTick, 1462, 97232], [
        login("B", 0, 1461, [late]), ...(rightA ? [login("A", 1462, 97232)] : []),
      ]);
      const kept = quotaHistoryReviser(partial, "B")(stored);
      assert.equal(countAt(kept, 0), "1/0");
      if (rightA) {
        assert.deepEqual(kept, { ...stored, points: stored.points.filter(p => p.observedAt < stamp(1462)) });
      } else assert.equal(kept, stored);
    }
    // Forward rolling window at T+643 (windowStart=-17, first=-15) still covers (-15, 1461]
    // without moving windowStart backwards to -658, so it must withdraw cleanly.
    const forward = packet(643, [-15, 1462, 97232], [login("A", -15, -15), login("B", 0, 1461, [late])]);
    const forwardWithdrawn = quotaHistoryReviser(forward, "B")(stored);
    assert.equal(countAt(forwardWithdrawn, 0), "0/1");
    assert.equal(quotaHistoryReviser(forward, "B")(forwardWithdrawn), forwardWithdrawn);

    const full = {
      ...packet(654, [-610, 1462, 97232], [login("A", -15, -15), login("B", 0, 1461, [late])]),
      windowStart: stamp(-658),
    };
    const withdrawn = quotaHistoryReviser(full, "B")(stored);
    assert.equal(countAt(withdrawn, 0), "0/1");
    assert.equal(quotaHistoryReviser(full, "B")(withdrawn), withdrawn);
  });

  test(`a left-cut peak reset does not withdraw when a query starts at beforeObservedAt (${format})`, () => {
    const { pt, reset, login, packet, omitTimes, countAt, bounds } = splitFixture();
    const peakEvt = reset(-23, -24, 74, 78), late = reset(1441, 1439);
    const base = quotaHistoryForAccount(packet(0, [-610, -24, 1462, 97232], [login("B", -30, 1461, [peakEvt, late])]), "B", bounds);
    const withLow = { ...base, points: [pt(-24), { ...pt(-23), usedPercent: 74, remainingPercent: 26 }] };
    const cut = packet(1, [-610, 1462, 97232], [login("A", -610, -30), login("B", -25, 1461, [peakEvt, late])]);
    const saved = quotaHistoryReviser(cut, "B")(withLow);
    const stored = format === "columns" ? omitTimes(saved) : saved;

    // Starts at -24 (=== beforeObservedAt), missing peak -25 inside cut margin [-30, -24).
    const partial = packet(636, [-24, 1462, 97232], [login("B", -24, 1461, [late]), login("A", 1462, 97232)]);
    assert.equal(countAt(quotaHistoryReviser(partial, "B")(stored), -23), "1/0");

    // Full query covering -30..1461 withdraws cleanly.
    const full = packet(2, [-610, 1462, 97232], [login("A", -610, -30), login("B", -24, 1461, [late]), login("A", 1462, 97232)]);
    assert.equal(countAt(quotaHistoryReviser(full, "B")(stored), -23), "0/1");
  });

  test(`a right-cut run keeps its reset when a partial query stops before the cut edge (${format})`, () => {
    const { stamp, pt, reset, login, packet, omitTimes, countAt, bounds } = splitFixture();
    const low = reset(0, -9);
    const before = quotaHistoryForAccount(packet(0, [-610, 1462, 97232], [login("B", -20, 1461, [low])]), "B", bounds);
    const cut = packet(1, [-610, 1461, 97232], [login("B", -20, 20, [low]), login("A", 1461, 97232)]);
    const saved = quotaHistoryReviser(cut, "B")(before);
    const stored = format === "columns" ? omitTimes(saved) : saved;

    // Ends at +10 (last sample +5), missing sampled-out confirming poll +20 inside (0, 1461].
    const partial = {
      windowStart: stamp(-658), windowEnd: stamp(10), generatedAt: stamp(97262),
      points: [pt(-610), pt(5)], resetEvents: [], accountRuns: [login("A", -610, -21)],
    };
    assert.equal(countAt(quotaHistoryReviser(partial, "B")(stored), 0), "1/0");

    // Full query covering -20..1461 withdraws cleanly.
    const full = packet(2, [-610, 1462, 97232], [login("A", -610, -21), login("A", 1461, 97232)]);
    assert.equal(countAt(quotaHistoryReviser(full, "B")(stored), 0), "0/1");
  });
}

test("resplitting a columnar split run keeps all surviving resetTimes without orphaning", () => {
  const { stamp, reset, login, packet, omitTimes, countAt, bounds } = splitFixture();
  const low = reset(0, -9), late = reset(1441, 1439);
  const first = quotaHistoryForAccount(packet(0, [-610, 1462, 97232], [login("B", -20, 1461, [low, late])]), "B", bounds);
  const split1 = quotaHistoryReviser(packet(1, [-610, 1462, 97232], [login("A", -610, -20), login("B", -9, 1461, [low, late])]), "B")(first);
  const resplit = quotaHistoryReviser(packet(2, [-610, 1461, 97232], [login("B", -9, 1460, [low, late]), login("A", 1461, 97232)]), "B")(omitTimes(split1));
  assert.deepEqual(resplit.accountRuns[0].resetTimes, [stamp(0), stamp(1441)]);
  assert.equal(resplit.accountRuns[0].from, stamp(-9));
  assert.equal(resplit.accountRuns[0].through, stamp(1441));

  // Partial on left (-15) or right (+1450) still keeps 1/0; full withdraws 0/1.
  const partialLeft = packet(645, [-15, 1462, 97232], [login("B", 0, 1460, [late]), login("A", 1461, 97232)]);
  assert.equal(countAt(quotaHistoryReviser(partialLeft, "B")(resplit), 0), "1/0");
  const full = packet(3, [-610, 1462, 97232], [login("A", -610, -20), login("B", 0, 1460, [late])]);
  const withdrawn = quotaHistoryReviser(full, "B")(resplit);
  assert.equal(countAt(withdrawn, 0), "0/1");
  assert.equal(quotaHistoryReviser(full, "B")(withdrawn), withdrawn);
});

for (const format of ["rows", "columns"]) {
  test(`a pre-fix collapsed split cache (from=0, before=-9) resists partial withdrawal and withdraws on full (${format})`, () => {
    const { stamp, reset, login, packet, omitTimes, countAt, bounds } = splitFixture();
    const low = reset(0, -9), late = reset(1441, 1439);
    const base = quotaHistoryForAccount(packet(0, [-610, 1462, 97232], [login("B", -20, 1461, [low, late])]), "B", bounds);
    // Simulate a pre-fix 946b91d saved cache where run.from collapsed to 0 with no coverageFrom.
    const collapsed = { ...base, accountRuns: [{ ...base.accountRuns[0], from: stamp(0) }] };
    const stored = format === "columns" ? omitTimes(collapsed) : collapsed;

    const partial = packet(652, [-6, 1462, 97232], [login("B", 0, 1461, [late])]);
    assert.equal(countAt(quotaHistoryReviser(partial, "B")(stored), 0), "1/0");

    const full = packet(2, [-610, 1462, 97232], [login("A", -610, -20), login("B", 0, 1461, [late])]);
    assert.equal(countAt(quotaHistoryReviser(full, "B")(stored), 0), "0/1");

    // Resplitting the collapsed cache repairs from to -9 and keeps both resets withdrawable.
    const resplit = quotaHistoryReviser(packet(2, [-610, 1461, 97232], [login("B", -9, 1460, [low, late]), login("A", 1461, 97232)]), "B")(stored);
    assert.equal(resplit.accountRuns[0].from, stamp(-9));
    assert.deepEqual(resplit.accountRuns[0].resetTimes, [stamp(0), stamp(1441)]);
    assert.equal(countAt(quotaHistoryReviser(packet(3, [-610, 1462, 97232], [login("A", -610, -20), login("B", 0, 1460, [late])]), "B")(resplit), 0), "0/1");
  });
}

for (const format of ["rows", "columns"]) {
  test(`an interior cut bounds each surviving piece at the cut edge without cross-cut pollution (${format})`, () => {
    const { start, stamp, pt, reset, login, omitTimes, countAt } = splitFixture();
    const bounds = { start: start - 1000 * 60000, end: start + 2000 * 60000 };
    const pkt = (wStart, wEnd, gen, ticks, accountRuns) => ({
      windowStart: stamp(wStart), windowEnd: stamp(wEnd), generatedAt: stamp(gen),
      points: ticks.map(pt), resetEvents: [], accountRuns,
    });
    const rL = reset(-40, -45), rR = reset(60, 55);
    const prev = quotaHistoryForAccount(pkt(-200, 300, 1000, [-200, -50, 50, 200], [login("B", -100, 100, [rL, rR])]), "B", bounds);
    const cutC = pkt(-200, 300, 1001, [-200, 0, 10, 200], [
      login("B", -100, -40, [rL]), login("C", 0, 10), login("B", 50, 100, [rR]),
    ]);
    const reviseCut = quotaHistoryReviser(cutC, "B");
    const split = reviseCut(prev);
    assert.equal(split.accountRuns.length, 2);
    assert.equal(split.accountRuns[0].coverageFrom ?? null, null);
    assert.equal(split.accountRuns[0].coverageThrough, stamp(0));
    assert.equal(split.accountRuns[1].coverageFrom, stamp(10));
    assert.equal(split.accountRuns[1].coverageThrough ?? null, null);
    assert.equal(reviseCut(split), split);

    const stored = format === "columns" ? omitTimes(split) : split;
    const qRight = pkt(0, 200, 1002, [0, 10, 150], [login("C", 0, 10), login("B", 50, 100, [])]);
    const rightRes = quotaHistoryReviser(qRight, "B")(stored);
    assert.equal(countAt(rightRes, 60), "0/1");
    assert.equal(countAt(rightRes, -40), "1/0");
    assert.equal(quotaHistoryReviser(qRight, "B")(rightRes), rightRes);

    const qLeft = pkt(-200, 15, 1002, [-150, 0, 10], [login("B", -100, -40, []), login("C", 0, 10)]);
    const leftRes = quotaHistoryReviser(qLeft, "B")(stored);
    assert.equal(countAt(leftRes, -40), "0/1");
    assert.equal(countAt(leftRes, 60), "1/0");
    assert.equal(quotaHistoryReviser(qLeft, "B")(leftRes), leftRes);

    // Partial queries that do not reach the cut edge still protect each half.
    const qRightPartial = pkt(20, 200, 1002, [20, 150], [login("B", 50, 100, [])]);
    assert.equal(countAt(quotaHistoryReviser(qRightPartial, "B")(stored), 60), "1/0");
    const qLeftPartial = pkt(-200, -5, 1002, [-150, -10], [login("B", -100, -40, [])]);
    assert.equal(countAt(quotaHistoryReviser(qLeftPartial, "B")(stored), -40), "1/0");
  });

  test(`a later cut inside the split coverage margin tightens the bound even when the run stays intact (${format})`, () => {
    const { start, stamp, pt, reset, login, omitTimes, countAt } = splitFixture();
    const bounds = { start: start - 1000 * 60000, end: start + 2000 * 60000 };
    const pkt = (wStart, wEnd, gen, ticks, accountRuns) => ({
      windowStart: stamp(wStart), windowEnd: stamp(wEnd), generatedAt: stamp(gen),
      points: ticks.map(pt), resetEvents: [], accountRuns,
    });
    const r0 = reset(0, -9);
    const init = quotaHistoryForAccount(pkt(-200, 300, 1000, [-200, 200], [login("B", -100, 100, [r0])]), "B", bounds);
    const cut1 = pkt(-200, 300, 1001, [-200, 200], [login("A", -200, -100), login("B", -9, 100, [r0])]);
    const s1 = quotaHistoryReviser(cut1, "B")(init);
    assert.equal(s1.accountRuns[0].coverageFrom, stamp(-100));

    const stored = format === "columns" ? omitTimes(s1) : s1;
    // Margin-tightening cut that still confirms r0 tightens coverageFrom to -15 and is idempotent.
    const tightenOnly = pkt(-25, 200, 1002, [-20, 150], [login("A", -20, -15), login("B", -9, 100, [r0])]);
    const tightened = quotaHistoryReviser(tightenOnly, "B")(stored);
    assert.equal(tightened.accountRuns[0].coverageFrom, stamp(-15));
    assert.equal(countAt(tightened, 0), "1/0");
    assert.equal(quotaHistoryReviser(tightenOnly, "B")(tightened), tightened);

    // Margin-tightening cut that also disproves r0 withdraws immediately in one pass.
    const cut2Disprove = pkt(-25, 200, 1002, [-20, 150], [login("A", -20, -15), login("B", 0, 100, [])]);
    const withdrawn = quotaHistoryReviser(cut2Disprove, "B")(stored);
    assert.equal(countAt(withdrawn, 0), "0/1");
    assert.equal(withdrawn.accountRuns[0].coverageFrom, stamp(-15));
    assert.equal(quotaHistoryReviser(cut2Disprove, "B")(withdrawn), withdrawn);
  });
}

test("collapsed columnar fallback resists short overlapping runs, same-instant stealing and legacy r44e resets", () => {
  const { stamp, id, pt, reset, login, countAt } = splitFixture();
  const pkt = (wStart, wEnd, gen, ticks, accountRuns) => ({
    windowStart: stamp(wStart), windowEnd: stamp(wEnd), generatedAt: stamp(gen),
    points: ticks.map(pt), resetEvents: [], accountRuns,
  });

  // B5a: Collapsed [0,1461] + short overlapping [-15,+10] (columnar) -> partial [-15,+20] keeps 1/0, full withdraws 0/1.
  const e0 = reset(0, -9), eLate = reset(1441, 1439);
  const collapsedOverlap = {
    windowStart: stamp(-660), windowEnd: stamp(97260), generatedAt: stamp(97260),
    points: [pt(0), pt(100)], resetEvents: [e0, eLate],
    accountRuns: [
      { ...id, accountKeySource: "codex_account_id", accountKey: "B", from: stamp(-15), through: stamp(10) },
      { ...id, accountKeySource: "codex_account_id", accountKey: "B", from: stamp(0), through: stamp(1461) },
    ],
  };
  const partialOverlap = pkt(-15, 25, 97261, [-15, 20], [login("B", -15, 10, [])]);
  assert.equal(countAt(quotaHistoryReviser(partialOverlap, "B")(collapsedOverlap), 0), "1/0");
  const fullOverlap = pkt(-20, 1500, 97262, [-20, 1470], [login("B", -15, 10, []), login("B", 0, 1461, [eLate])]);
  assert.equal(countAt(quotaHistoryReviser(fullOverlap, "B")(collapsedOverlap), 0), "0/1");

  // B5b: Same-instant two resets -> Run2[-10, 50] must not steal E1(before=-50) and expand Run2.from to -50.
  const e1 = reset(0, -50, 0, 90), e2 = reset(0, -5, 0, 80);
  const sameInstant = {
    windowStart: stamp(-660), windowEnd: stamp(97260), generatedAt: stamp(97260),
    points: [pt(0), pt(20)], resetEvents: [e1, e2],
    accountRuns: [
      { ...id, accountKeySource: "codex_account_id", accountKey: "B", from: stamp(-10), through: stamp(50) },
      { ...id, accountKeySource: "codex_account_id", accountKey: "B", from: stamp(0), through: stamp(100) },
    ],
  };
  const cut50 = pkt(-660, 97261, 97261, [-610, 50, 200], [login("B", -10, 40, [e2]), login("A", 50, 50)]);
  const afterSame = quotaHistoryReviser(cut50, "B")(sameInstant);
  assert.equal(afterSame.accountRuns[0].from, stamp(-10));

  // C2: Pre-fix collapsed columnar run with a legacy r44e reset missing beforeObservedAt withdraws on full coverage.
  const leg0 = reset(0, null);
  const collapsedLegacy = {
    windowStart: stamp(-660), windowEnd: stamp(97260), generatedAt: stamp(97260),
    points: [pt(0), pt(100)], resetEvents: [leg0],
    accountRuns: [{ ...id, accountKeySource: "codex_account_id", accountKey: "B", from: stamp(0), through: stamp(1461) }],
  };
  const fullLegacy = pkt(-660, 97261, 97261, [-610, 1462, 97232], [login("B", 0, 1461, [])]);
  assert.equal(countAt(quotaHistoryReviser(fullLegacy, "B")(collapsedLegacy), 0), "0/1");
});
