import assert from "node:assert/strict";
import { test } from "node:test";
import { compact, unpack } from "../../src/TokenScope.App/wwwroot/last-replies.js";
import * as coverage from "../../src/TokenScope.App/wwwroot/quota-history-coverage.js";

const minute = 60000;
const point = (time, extra) => ({ time: time * minute, ...extra });

test("a reset proved only inside a login survives clipping, selection and a second account filter", () => {
  const stamp = m => new Date(m * minute).toISOString();
  const series = { seriesKey: "s", windowName: "primary" };
  const event = m => ({ ...series, observedAt: stamp(m), beforeUsedPercent: 80, afterUsedPercent: 0 });
  const run = (accountKey, from, through, resets) => ({ ...series, accountKeySource: "codex_account_id",
    accountKey, from: stamp(from), through: stamp(through), resetTimes: resets.map(stamp) });
  // The sample omits the moment of the reset. Its before/after values
  // come from the original observations, never from the nearest neighbours.
  const snapshot = { points: [0, 10, 20, 65, 70, 90].map(m => ({
    ...series, observedAt: stamp(m), source: "codex_app_server_v2", usedPercent: m < 60 ? 77 : 1 })),
    accountRuns: [run("A", 0, 0, []), { ...run("B", 10, 90, [60, 70]), additionalResets: [event(60)] }],
    resetEvents: [event(10), event(70)] };
  const original = structuredClone(snapshot);
  assert.deepEqual(coverage.quotaHistoryForAccount(snapshot, "A").resetEvents, []);
  for (const account of [null, "B"]) {
    const next = coverage.quotaHistoryForAccount(snapshot, account);
    assert.deepEqual(next.resetEvents, [event(60), event(70)]);
    assert.deepEqual(coverage.quotaHistoryForAccount(next, account).resetEvents, next.resetEvents);
  }
  assert.deepEqual(snapshot, original);
});

test("reassigning one login among frequent switches avoids rescanning points and resets for every run", () => {
  const series = { windowName: "primary", seriesKey: "s" };
  const stamp = i => new Date(i * 90 * minute).toISOString();
  const sample = (observedAt, usedPercent) => ({ ...series, source: "codex_app_server_v2", observedAt, usedPercent });
  function timestampReads(cycles) {
    // Each cycle has two A readings spanning a reset, then two B readings.
    const points = [], accountRuns = [], resetEvents = [];
    for (let i = 0; i < 2 * cycles; i++) {
      const a = i % 2 === 0, from = stamp(2 * i), through = stamp(2 * i + 1);
      points.push(sample(from, 78), sample(through, a ? 3 : 78));
      accountRuns.push({ ...series, accountKeySource: "codex_account_id", accountKey: a ? "A" : "B",
        from, through, resetTimes: a ? [through] : [] });
      if (a) resetEvents.push({ ...series, observedAt: through, beforeUsedPercent: 78, afterUsedPercent: 3 });
    }
    const snapshot = { generatedAt: stamp(4 * cycles), points, accountRuns, resetEvents };
    const history = coverage.quotaHistoryForAccount(snapshot, "A");
    assert.equal(coverage.quotaHistoryReviser(history, "A"), null);

    // The new evidence joins the middle A pair to the B runs on either side.
    const [left, moved, right] = accountRuns.slice(cycles - 1, cycles + 2);
    accountRuns.splice(cycles - 1, 3, { ...left, through: right.through, resetTimes: moved.resetTimes });
    snapshot.generatedAt = stamp(4 * cycles + 1);
    const kept = accountRuns.filter(run => run.accountKey === "A");
    let reads = 0;
    for (const row of [...history.points, ...history.resetEvents, ...accountRuns]) {
      const field = "observedAt" in row ? "observedAt" : "from";
      const value = row[field];
      Object.defineProperty(row, field, { get() { reads++; return value; } });
    }
    const revised = coverage.quotaHistoryReviser(snapshot, "A")(history);
    const cost = reads;
    assert.deepEqual(revised.accountRuns, kept);
    assert.deepEqual(revised.points.map(p => p.observedAt), kept.flatMap(r => [r.from, r.through]));
    assert.deepEqual(revised.resetEvents.map(e => e.observedAt), kept.flatMap(r => r.resetTimes));
    return cost;
  }
  // 10x more switches allows room for sorting and binary search, but a nested scan grows 100x.
  const small = timestampReads(30), large = timestampReads(300);
  assert.ok(large < 30 * small, `timestamp reads for 30 vs 300 cycles: ${small} vs ${large}`);
});

const stamp = i => new Date(i * minute).toISOString();
const primary = { windowName: "primary", seriesKey: "primary-stream" };
const sample = (m, usedPercent) => ({ ...primary, source: "codex_app_server_v2", observedAt: stamp(m), usedPercent });
const claim = (from, through, accountKey = "B") => ({ ...primary, accountKeySource: "codex_account_id",
  accountKey, from: stamp(from), through: stamp(through) });
const reviseAt = m => coverage.quotaHistoryReviser({ generatedAt: stamp(100), accountRuns: [claim(m, m, "A")] }, "B");

for (const visible of ["curve", "tail"]) {
  test(`a reset uses its original high reading when sampling omitted it (${visible})`, () => {
    const event = { ...primary, observedAt: stamp(60), beforeObservedAt: stamp(20), beforeUsedPercent: 80, afterUsedPercent: 0 };
    const old = { generatedAt: stamp(90), accountRuns: [{ ...claim(5, 65), resetTimes: [stamp(60)] }],
      points: [sample(5, 79), sample(10, 80), sample(60, 0), sample(65, 1)].slice(visible === "curve" ? 0 : -1),
      resetEvents: [event] };
    for (const m of [10, 20, 60]) {
      const next = reviseAt(m)(old);
      assert.deepEqual(next.resetEvents, m === 10 ? [event] : []);
      assert.deepEqual(next.accountRuns.flatMap(r => r.resetTimes), m === 10 ? [stamp(60)] : []);
      assert.ok(!next.accountRuns.some(r => r.from <= stamp(m) && r.through >= stamp(m)));
    }
    assert.deepEqual(old.resetEvents, [event]);
  });
}

test("clipping the start of a retained series keeps neighbouring readings connected", () => {
  for (const expanded of [false, true]) {
    const points = [sample(0, 10), sample(1, 11), sample(2, 12)];
    for (const p of expanded ? points : points.slice(-1)) p.continuousSince = stamp(0);
    const old = { points, generatedAt: stamp(10), accountRuns: [claim(0, 2)] };
    const next = reviseAt(0)(old);
    assert.deepEqual(next.points.map(p => p.usedPercent), [11, 12]);
    assert.equal(next.points.at(-1).continuousSince, stamp(1));
    assert.ok(!next.points.at(-1).breakBefore);
    assert.equal(reviseAt(0)(next), next, "a repeated correction should reuse the normalized history");
  }
});

test("a break already separating logins does not force a cache rewrite", () => {
  const old = { generatedAt: stamp(3), accountRuns: [claim(0, 0), claim(2, 2)],
    points: [sample(0, 80), { ...sample(2, 90), breakBefore: true }] };
  assert.equal(reviseAt(1)(old), old);
});

test("an old reset without a predecessor timestamp stays unverified only when its run was cut before the drop", () => {
  const event = { ...primary, observedAt: stamp(60), beforeUsedPercent: 80, afterUsedPercent: 0 };
  const old = { generatedAt: stamp(90), accountRuns: [{ ...claim(5, 65), resetTimes: [stamp(60)] }],
    points: [sample(65, 1)], resetEvents: [event] };
  for (const m of [0, 3]) assert.equal(reviseAt(m)(old), old);
  const pending = reviseAt(10)(old);
  assert.deepEqual(pending.resetEvents, []);
  assert.deepEqual(pending.unverifiedResets, [{ ...primary, observedAt: stamp(60) }]);
  assert.deepEqual(pending.accountRuns.flatMap(r => r.resetTimes), []);
  assert.equal(reviseAt(10)(pending), pending);
  assert.equal(reviseAt(60)(pending).unverifiedResets, undefined);
});

test("a legacy window label lasts exactly as long as its remaining official readings", () => {
  const old = { generatedAt: stamp(3), legacyWindows: ["primary"], accountRuns: [],
    points: [sample(0, 20), sample(1, 21), { ...sample(1, 41), source: "codex_jsonl", seriesKey: null }] };
  const partial = reviseAt(0)(old);
  assert.deepEqual(partial.legacyWindows, ["primary"]);
  const local = reviseAt(1)(partial);
  assert.deepEqual(local.points, old.points.slice(-1));
  assert.equal(local.legacyWindows, undefined);
});

test("segment tails restore only their own retained readings without rounding or mutating the packet", () => {
  const start = "1970-01-01T00:10:00.1234567+00:00";
  const rows = Object.freeze([
    point(20, { usedPercent: 0 }), point(110, { usedPercent: 23.456789123 }),
    point(200, { continuousSince: start }),
    point(290), point(380, { continuousSince: 290 * minute }),
    point(460), point(570),
  ].map(Object.freeze));
  const expanded = coverage.expandQuotaCoverage(rows);
  assert.deepEqual(expanded, [
    { ...rows[0], continuousSince: start }, { ...rows[1], continuousSince: start }, rows[2],
    { ...rows[3], continuousSince: 290 * minute }, rows[4], rows[5], rows[6],
  ]);
  assert.deepEqual(coverage.expandQuotaCoverage(expanded), expanded);
  assert.deepEqual(coverage.expandQuotaCoverage(rows.slice(-2)), rows.slice(-2));
});

test("a later proof stops at a recorded break even when its original start was earlier", () => {
  const rows = [point(0), point(90), point(180, { breakBefore: true }), point(270), point(360, { continuousSince: 0 })];
  const expanded = coverage.expandQuotaCoverage(rows);
  assert.deepEqual(expanded.slice(0, 2), rows.slice(0, 2));
  assert.equal(expanded[2].breakBefore, true);
  assert.equal(expanded[3].continuousSince, 0);
  assert.equal(coverage.quotaHistoryHasGap(expanded[0].time, expanded[1].time, expanded[1].continuousSince), true);
});

test("an outage before the next original run does not admit local readings inside that run", () => {
  const official = [point(0), point(130, { continuousSince: 90 * minute })];
  const local = [point(55), point(110)];
  for (const [start, end, expected] of [[25, 70, [55]], [25, 90, [55]], [95, 115, [55, 110]]]) {
    const marked = coverage.markServiceBreaks(official, [{ start: start * minute, end: end * minute }]);
    assert.equal(coverage.quotaHistoryHasGap(marked[0].time, marked[1].time, marked[1].continuousSince), true);
    assert.deepEqual(coverage.localQuotaGapReadings([marked], local).map(p => p.time / minute), expected,
      `service stopped from ${start} to ${end}`);
  }
});

test("splitting a run keeps beforeObservedAt inside the piece and preserves columnar packing across 12+ runs", () => {
  const start = Date.parse("2026-10-18T00:00:00-04:00");
  const at = m => new Date(start + m * minute).toISOString();
  const series = { windowName: "secondary", seriesKey: "s" };
  const reset = (m, b) => ({ ...series, observedAt: at(m), beforeObservedAt: at(b), beforeUsedPercent: 80, afterUsedPercent: 0 });
  const low = reset(0, -9), late = reset(1441, 1439);
  const run = (accountKey, from, through, events = []) => ({
    ...series, accountKeySource: "codex_account_id", accountKey, from: at(from), through: at(through),
    resetTimes: events.map(e => e.observedAt), ...(events.length ? { additionalResets: events } : {}),
  });
  const pt = m => ({ ...series, source: "codex_app_server_v2", observedAt: at(m), usedPercent: 0, remainingPercent: 100 });
  // 19 intact runs plus 1 split run (>= 12 triggers columnar packing in last-replies.js).
  const intactRuns = Array.from({ length: 19 }, (_, i) => run("B", 2000 + i * 10, 2005 + i * 10));
  const before = {
    windowStart: at(-660), windowEnd: at(97260), generatedAt: at(97260),
    points: [pt(-610), pt(20), pt(90), pt(1462), pt(2002), pt(97232)],
    resetEvents: [], accountRuns: [run("B", -20, 1461, [low, late]), ...intactRuns],
  };
  const previous = coverage.quotaHistoryForAccount(before, "B", { start, end: start + 86400000 });
  const cut = {
    windowStart: at(-659), windowEnd: at(97261), generatedAt: at(97261),
    points: [pt(-610), pt(1462), pt(97232)], resetEvents: [],
    accountRuns: [run("A", -610, -20), run("B", -9, 1461, [low, late]), ...intactRuns],
  };
  const reviseCut = coverage.quotaHistoryReviser(cut, "B");
  const split = reviseCut(previous);
  assert.equal(split.accountRuns.length, 20);
  assert.equal(split.accountRuns[0].from, at(-9));
  assert.equal(split.accountRuns[0].through, at(1461));
  assert.equal(split.accountRuns[0].coverageFrom, at(-20));
  assert.ok(!split.accountRuns.some(r => r.from <= at(-20) && r.through >= at(-20)));
  // Intact runs must stay clean without coverage bound keys so cross-window
  // JSON deduplication (joinQuotaWindows) is never bypassed.
  assert.ok(split.accountRuns.slice(1).every(r =>
    !Object.hasOwn(r, "coverageFrom") && !Object.hasOwn(r, "coverageThrough")));
  assert.equal(reviseCut(split), split, "repeating the cut must be idempotent");

  // Match app.js quotaColumnsV1 save: strip resetTimes and align coverage bounds
  // to null before columnar packing, matching the existing continuousSince pattern.
  const stripped = {
    ...split,
    accountRuns: split.accountRuns.map(({ resetTimes, ...r }) =>
      Object.hasOwn(r, "coverageFrom") && Object.hasOwn(r, "coverageThrough")
        ? r : { ...r, coverageFrom: r.coverageFrom ?? null, coverageThrough: r.coverageThrough ?? null }),
  };
  const encoded = compact({ quotaColumnsV1: stripped });
  const parsed = JSON.parse(encoded);
  assert.ok(Array.isArray(parsed.quotaColumnsV1.accountRuns["~"]),
    "accountRuns must remain columnar-packed after a split");
  assert.equal(parsed.quotaColumnsV1.accountRuns.rows, 20);
  const unpacked = unpack(parsed.quotaColumnsV1);
  assert.deepEqual(unpacked.accountRuns, stripped.accountRuns);

  // After columnar round-trip, a partial query starting at -15 (covers -9 but not cut -20) keeps 1/0,
  // while a full query covering -20..1461 withdraws 0/1.
  const partial = {
    windowStart: at(-15), windowEnd: at(97262), generatedAt: at(97262),
    points: [pt(-15), pt(1462), pt(97232)], resetEvents: [],
    accountRuns: [run("B", 0, 1461, [late]), ...intactRuns],
  };
  const afterPartial = coverage.quotaHistoryReviser(partial, "B")(unpacked);
  assert.equal(afterPartial, unpacked);

  const full = {
    windowStart: at(-658), windowEnd: at(97263), generatedAt: at(97263),
    points: [pt(-610), pt(1462), pt(97232)], resetEvents: [],
    accountRuns: [run("A", -610, -20), run("B", 0, 1461, [late]), ...intactRuns],
  };
  const afterFull = coverage.quotaHistoryReviser(full, "B")(unpacked);
  assert.deepEqual(afterFull.resetEvents.map(e => e.observedAt), [at(1441)]);
  assert.deepEqual(afterFull.unverifiedResets, [{ ...series, observedAt: at(0) }]);

  // Reassigning the entire split run removes the bound fields cleanly from surviving intact runs.
  const removeSplit = {
    windowStart: at(-657), windowEnd: at(97264), generatedAt: at(97264),
    points: [pt(-610), pt(1462), pt(97232)], resetEvents: [],
    accountRuns: [run("A", -610, 1461), ...intactRuns],
  };
  const cleaned = coverage.quotaHistoryReviser(removeSplit, "B")(unpacked);
  assert.equal(cleaned.accountRuns.length, 19);
  assert.ok(cleaned.accountRuns.every(r => !Object.hasOwn(r, "coverageFrom") && !Object.hasOwn(r, "coverageThrough")));
});

test("repeating an already-applied cut after tail thinning keeps an old reset without beforeObservedAt", () => {
  const start = Date.parse("2026-10-18T00:00:00-04:00");
  const at = m => new Date(start + m * minute).toISOString();
  const series = { windowName: "secondary", seriesKey: "s" };
  const pt = m => ({ ...series, source: "codex_app_server_v2", observedAt: at(m), usedPercent: 0, remainingPercent: 100 });
  const run = (accountKey, from, through, events = []) => ({
    ...series, accountKeySource: "codex_account_id", accountKey, from: at(from), through: at(through),
    resetTimes: events.map(e => e.observedAt), ...(events.length ? { additionalResets: events } : {}),
  });
  const pkt = (gen, ticks, accountRuns) => ({
    windowStart: at(-200), windowEnd: at(300), generatedAt: at(gen),
    points: ticks.map(pt), resetEvents: [], accountRuns,
  });
  const bounds = { start: start - 1000 * minute, end: start + 2000 * minute };

  // A7a: Left cut with surviving sample -9, then primary-switch tail save keeps only 100,
  // then the exact same cut repeats while still confirming the legacy reset at 0.
  const leg0 = { ...series, observedAt: at(0), beforeUsedPercent: 80, afterUsedPercent: 0 };
  const initA = coverage.quotaHistoryForAccount(
    pkt(1000, [-200, -9, 0, 100, 200], [run("B", -20, 100, [leg0])]), "B", bounds);
  const cutA = pkt(1001, [-200, 200], [run("A", -200, -20), run("B", -9, 100, [leg0])]);
  const splitA = coverage.quotaHistoryReviser(cutA, "B")(initA);
  assert.deepEqual(splitA.resetEvents, [leg0]);
  const tailA = { ...splitA, points: [pt(100)] };
  const repeatA = coverage.quotaHistoryReviser(pkt(1002, [-200, 200], [run("A", -200, -20), run("B", -9, 100, [leg0])]), "B")(tailA);
  assert.deepEqual(repeatA.resetEvents, [leg0]);
  assert.equal(repeatA.unverifiedResets, undefined);

  // A7b: Interior cut C[0,10], tail save keeps only 100, then disjoint cut A[-60,-50]
  // on the left piece must not retire the right piece's legacy reset at +60.
  const leg60 = { ...series, observedAt: at(60), beforeUsedPercent: 80, afterUsedPercent: 0 };
  const initB = coverage.quotaHistoryForAccount(
    pkt(1000, [-200, -50, 50, 60, 100, 200], [run("B", -100, 100, [leg60])]), "B", bounds);
  const cutC = pkt(1001, [-200, 0, 10, 200], [run("B", -100, -50), run("C", 0, 10), run("B", 50, 100, [leg60])]);
  const splitB = coverage.quotaHistoryReviser(cutC, "B")(initB);
  const tailB = { ...splitB, points: [pt(100)] };
  const disjointA = coverage.quotaHistoryReviser(
    pkt(1002, [-200, -60, -50, 200], [run("A", -60, -50), run("B", 50, 100, [leg60])]), "B")(tailB);
  assert.deepEqual(disjointA.resetEvents, [leg60]);
  assert.equal(disjointA.unverifiedResets, undefined);
});

test("anonymous history revision never triggers fallback claiming or cross-account predecessor expansion", () => {
  const start = Date.parse("2026-10-18T00:00:00-04:00");
  const at = m => new Date(start + m * minute).toISOString();
  const series = { windowName: "secondary", seriesKey: "s" };
  const pt = m => ({ ...series, source: "codex_app_server_v2", observedAt: at(m), usedPercent: 0, remainingPercent: 100 });
  const reset = (m, b, before = 80) => ({
    ...series, observedAt: at(m), beforeObservedAt: at(b), beforeUsedPercent: before, afterUsedPercent: 0,
  });
  const cutC = {
    windowStart: at(-660), windowEnd: at(97261), generatedAt: at(97261),
    points: [pt(-610), pt(1461), pt(2000)], resetEvents: [],
    accountRuns: [{ ...series, accountKeySource: "codex_account_id", accountKey: "C",
      from: at(1461), through: at(1461), resetTimes: [] }],
  };

  // Row-format anonymous cache: A must not absorb B's earlier same-instant beforeObservedAt (-50).
  const rowAnon = {
    windowStart: at(-660), windowEnd: at(97260), generatedAt: at(97260),
    points: [pt(0), pt(20)], resetEvents: [reset(0, -5, 80), reset(0, -50, 90)],
    accountRuns: [
      { ...series, accountKeySource: "codex_account_id", accountKey: "A", from: at(-10), through: at(1461), resetTimes: [at(0)] },
      { ...series, accountKeySource: "codex_account_id", accountKey: "B", from: at(-60), through: at(1461), resetTimes: [at(0)] },
    ],
  };
  const afterRow = coverage.quotaHistoryReviser(cutC, null)(rowAnon);
  const runARow = afterRow.accountRuns.find(r => r.accountKey === "A");
  assert.equal(runARow.from, at(-10));

  // Columnar-format anonymous cache: A[0,1461] must not steal B's reset(0, before=-9).
  const colAnon = {
    windowStart: at(-660), windowEnd: at(97260), generatedAt: at(97260),
    points: [pt(0), pt(20)], resetEvents: [reset(0, -9, 80)],
    accountRuns: [
      { ...series, accountKeySource: "codex_account_id", accountKey: "A", from: at(0), through: at(1461) },
      { ...series, accountKeySource: "codex_account_id", accountKey: "B", from: at(-20), through: at(1461) },
    ],
  };
  const afterCol = coverage.quotaHistoryReviser(cutC, null)(colAnon);
  const runACol = afterCol.accountRuns.find(r => r.accountKey === "A");
  assert.equal(runACol.from, at(0));
  assert.deepEqual(runACol.resetTimes, []);
});

test("a malformed run with an invalid start timestamp cannot claim resets or block withdrawal", () => {
  const start = Date.parse("2026-10-18T00:00:00-04:00");
  const at = m => new Date(start + m * minute).toISOString();
  const series = { windowName: "secondary", seriesKey: "s" };
  const pt = m => ({ ...series, source: "codex_app_server_v2", observedAt: at(m), usedPercent: 0, remainingPercent: 100 });
  const low = { ...series, observedAt: at(0), beforeObservedAt: at(-9), beforeUsedPercent: 80, afterUsedPercent: 0 };
  const malformed = {
    windowStart: at(-660), windowEnd: at(97260), generatedAt: at(97260),
    points: [pt(0), pt(20)], resetEvents: [low],
    accountRuns: [
      { ...series, accountKeySource: "codex_account_id", accountKey: "B", from: "bad", through: at(100) },
      { ...series, accountKeySource: "codex_account_id", accountKey: "B", from: at(0), through: at(1461) },
    ],
  };
  const full = {
    windowStart: at(-660), windowEnd: at(97261), generatedAt: at(97261),
    points: [pt(-610), pt(1462)], resetEvents: [],
    accountRuns: [{ ...series, accountKeySource: "codex_account_id", accountKey: "B",
      from: at(0), through: at(1461), resetTimes: [] }],
  };
  const revised = coverage.quotaHistoryReviser(full, "B")(malformed);
  assert.deepEqual(revised.resetEvents, []);
  assert.deepEqual(revised.unverifiedResets, [{ ...series, observedAt: at(0) }]);
});

test("keeps unclaimed official readings visible and separated when the same window also has verified runs for the active login", () => {
  const series = { windowName: "primary", seriesKey: "shared-stream" };
  const pt = (m, usedPercent, extra = {}) => ({
    ...series, source: "codex_app_server_v2", observedAt: stamp(m),
    usedPercent, remainingPercent: 100 - usedPercent, ...extra,
  });
  const run = (accountKey, from, through, resets = []) => ({
    ...series, accountKeySource: "codex_account_id", accountKey,
    from: stamp(from), through: stamp(through), resetTimes: resets.map(stamp),
  });
  const reset = (m, before, after) => ({
    ...series, observedAt: stamp(m), beforeUsedPercent: before, afterUsedPercent: after,
  });
  // U (unclaimed, m=10..40 with 85->10 drop at 30) -> B (50..60 with 80->5 reset at 60) -> A (70..90 with 70->0 reset at 80 and spanning continuousSince).
  const snapshot = {
    generatedAt: stamp(100), windowStart: stamp(0), windowEnd: stamp(100),
    points: [
      pt(10, 80), pt(20, 85), pt(30, 10), pt(40, 12),
      pt(50, 80), pt(60, 5),
      pt(70, 70), pt(80, 0), pt(90, 3, { continuousSince: stamp(10) }),
    ],
    accountRuns: [run("B", 50, 60, [60]), run("A", 70, 90, [80])],
    resetEvents: [reset(30, 85, 10), reset(60, 80, 5), reset(80, 70, 0)],
  };

  const filtered = coverage.quotaHistoryForAccount(snapshot, "A");
  // B (50, 60) excluded; U (10..40) and A (70..90) both kept and separated at 70.
  assert.deepEqual(filtered.points.map(p => [p.observedAt, p.usedPercent]), [
    [stamp(10), 80], [stamp(20), 85], [stamp(30), 10], [stamp(40), 12],
    [stamp(70), 70], [stamp(80), 0], [stamp(90), 3],
  ]);
  assert.equal(filtered.points[4].breakBefore, true, "A run must break from unclaimed segment");
  assert.equal(filtered.points[6].continuousSince, stamp(70), "A continuousSince must clip at A.from");
  assert.deepEqual(filtered.resetEvents, [reset(80, 70, 0)], "only A's verified reset counts");

  // Also ensure an unclaimed point after an excluded B run clips continuousSince so it cannot bridge across B.
  const uAfterB = {
    generatedAt: stamp(100), windowStart: stamp(0), windowEnd: stamp(100),
    points: [pt(10, 20), pt(20, 50), pt(30, 60, { continuousSince: stamp(10) })],
    accountRuns: [run("A", 10, 10), run("B", 20, 20)],
    resetEvents: [],
  };
  const afterB = coverage.quotaHistoryForAccount(uAfterB, "A");
  assert.deepEqual(afterB.points.map(p => p.observedAt), [stamp(10), stamp(30)]);
  assert.equal(afterB.points[1].breakBefore, true);
  assert.equal(afterB.points[1].continuousSince, stamp(30));

  // Later snapshot assigns the latter half of U (30..40) to B; reviser withdraws 30..40 while keeping 10..20 and A.
  const later = {
    generatedAt: stamp(105), windowStart: stamp(0), windowEnd: stamp(105),
    points: snapshot.points,
    accountRuns: [run("B", 30, 60, [60]), run("A", 70, 90, [80])],
    resetEvents: snapshot.resetEvents,
  };
  const revised = coverage.quotaHistoryReviser(later, "A")(filtered);
  assert.deepEqual(revised.points.map(p => [p.observedAt, p.usedPercent]), [
    [stamp(10), 80], [stamp(20), 85], [stamp(70), 70], [stamp(80), 0], [stamp(90), 3],
  ]);
  assert.deepEqual(revised.resetEvents, [reset(80, 70, 0)]);

  // When sampling removes every A point, its restored reset must not
  // connect to the first unclaimed reading that follows it.
  const thinned = coverage.quotaHistoryForAccount({
    ...snapshot, points: [pt(95, 5)],
  }, "A");
  assert.deepEqual(thinned.points.map(p => [p.observedAt, p.breakBefore]), [[stamp(80), true], [stamp(95), true]]);

  // A shorter second B run must not expose the tail of the first one as unclaimed.
  const nested = coverage.quotaHistoryForAccount({
    ...snapshot, points: [pt(20, 12), pt(40, 15), pt(70, 18)],
    accountRuns: [run("B", 10, 50), run("B", 15, 30), run("A", 70, 90)],
  }, "A");
  assert.deepEqual(nested.points.map(p => p.observedAt), [stamp(70)]);
});
