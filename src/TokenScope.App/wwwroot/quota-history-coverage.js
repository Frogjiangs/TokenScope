// Quota history uses the same one-hour continuity bound in both views.
export const quotaHistoryContinuityMs = 60 * 60 * 1000;

function coverageStart(value) {
  return typeof value === "number" ? value : value == null ? NaN : Date.parse(value);
}

// A series identifies an ingestion stream. It may contain several logins.
// The service proves ownership of individual runs, not of the whole stream.
// Even before /live names a login, keep the known runs separate.
export function quotaHistoryForAccount(snapshot, account, range = {}) {
  if (!Array.isArray(snapshot?.accountRuns)) return snapshot;
  const key = row => JSON.stringify([row.windowName, row.seriesKey ?? null]);
  const groups = new Map(), own = [], resets = new Map();
  const additional = [];
  for (const run of snapshot.accountRuns) {
    if (run?.accountKeySource !== "codex_account_id" || !run.accountKey) continue;
    const from = Date.parse(run.from), through = Date.parse(run.through);
    if (!(from <= through)) continue;
    const id = key(run);
    if (!groups.has(id)) groups.set(id, []);
    groups.get(id).push({ run, from, through });
    if (account && run.accountKey !== account) continue;
    if (run.additionalResets?.length) {
      const { additionalResets, ...identity } = run;
      additional.push(...additionalResets);
      own.push(identity);
    } else own.push(run);
    if (run.resetTimes?.length) {
      if (!resets.has(id)) resets.set(id, new Set());
      for (const time of run.resetTimes) resets.get(id).add(time);
    }
  }
  for (const group of groups.values()) {
    group.sort((a, b) => a.from - b.from);
    let maxThrough = -Infinity, foreignThrough = -Infinity;
    for (const item of group) {
      maxThrough = Math.max(maxThrough, item.through);
      if (account && item.run.accountKey !== account) foreignThrough = Math.max(foreignThrough, item.through);
      item.maxThrough = maxThrough;
      item.foreignThrough = foreignThrough;
    }
  }
  const previous = new Map(), sectionStarts = new Map(), points = [], sampled = new Set();
  const inRange = time => (range.start == null || time >= range.start)
    && (range.end == null || time < range.end || (range.includeEnd && time === range.end));
  for (const point of snapshot.points) {
    if (point.source !== "codex_app_server_v2") {
      points.push(point);
      continue;
    }
    const id = key(point), group = groups.get(id) ?? [];
    const time = Date.parse(point.observedAt);
    let lo = 0, hi = group.length;
    while (lo < hi) {
      const mid = (lo + hi) >> 1;
      if (group[mid].from <= time) lo = mid + 1;
      else hi = mid;
    }
    const match = group[lo - 1];
    const owner = match && time <= match.through && !(group[lo - 2]?.maxThrough >= time) ? match.run : null;
    // Exclude only runs proven to belong to another login. Unclaimed official
    // polls stay visible on the same series, separated from verified runs and
    // never counted toward verified resets.
    // A shorter overlapping run cannot erase an earlier foreign claim.
    if (match && time <= match.foreignThrough) continue;
    if (owner && resets.has(id) && inRange(time)) sampled.add(id);
    const section = owner ?? lo;
    // A sampled-out run can regain its reset below, before the first retained point.
    const separated = previous.has(id) ? previous.get(id) !== section : !owner && lo > 0;
    if (previous.get(id) !== section || point.breakBefore) sectionStarts.set(id, point.observedAt);
    previous.set(id, section);
    const prevThrough = lo > 0 ? group[lo - 1].maxThrough : -Infinity;
    const clipOwner = owner && coverageStart(point.continuousSince) < match.from;
    const clipUnclaimed = !owner && lo > 0 && coverageStart(point.continuousSince) <= prevThrough;
    const clipStart = clipOwner ? owner.from : clipUnclaimed ? sectionStarts.get(id) : null;
    points.push(separated || clipStart != null
      ? { ...point, ...(separated ? { breakBefore: true } : {}),
          ...(clipStart != null ? { continuousSince: clipStart } : {}) }
      : point);
  }
  const events = snapshot.resetEvents ?? [];
  const ordered = additional.length ? events.concat(additional).sort((a, b) => Date.parse(a.observedAt) - Date.parse(b.observedAt)) : events;
  const resetEvents = ordered.filter(event => resets.get(key(event))?.has(event.observedAt));
  // A long query can skip every point of a short login in the selected
  // dates. Its verified reset still contains an actual reading. Restore
  // only series without a sample there, without inferring a new deadline.
  if (sampled.size < resets.size) {
    const before = points.length;
    for (const event of resetEvents) {
      const { windowName, seriesKey, observedAt, afterUsedPercent: usedPercent } = event;
      if (sampled.has(key(event)) || !inRange(Date.parse(observedAt)) || !Number.isFinite(usedPercent)) continue;
      points.push({ windowName, seriesKey, observedAt, usedPercent, remainingPercent: 100 - usedPercent,
        source: "codex_app_server_v2", breakBefore: true });
    }
    if (points.length > before) points.sort((a, b) => Date.parse(a.observedAt) - Date.parse(b.observedAt));
  }
  return { ...snapshot, points, accountRuns: own, resetEvents };
}

// Each subsequent response can reassign part of a saved series. Build a
// single index for the displayed snapshot and any distinct storage copy.
// Intervals are inclusive. The gaps between them identify the parts that
// can remain connected after removing another login's observations.
export function quotaHistoryReviser(snapshot, account) {
  const key = row => JSON.stringify([row.windowName, row.seriesKey ?? null]);
  const cuts = new Map(), confirmed = new Map();
  // A login outside the selected dates may supply no replacement point.
  // Compare its confirmed times per series, but do not infer withdrawals
  // from a response with incomplete ownership or reset lists.
  const skipResetCheck = new Set();
  for (const run of snapshot.accountRuns) {
    if (run?.accountKeySource !== "codex_account_id" || !run.accountKey) {
      skipResetCheck.add(run?.windowName);
      continue;
    }
    const from = Date.parse(run.from), through = Date.parse(run.through);
    if (!(from <= through)) {
      skipResetCheck.add(run.windowName);
      continue;
    }
    if (!Array.isArray(run.resetTimes) || (run.resetTimes.length && !run.seriesKey))
      skipResetCheck.add(run.windowName);
    if (run.accountKey === account) {
      if (!run.seriesKey || skipResetCheck.has(run.windowName)) continue;
      const id = key(run);
      if (!confirmed.has(id)) confirmed.set(id, new Set());
      const times = confirmed.get(id);
      for (const stamp of run.resetTimes) {
        const time = Date.parse(stamp);
        if (!(from <= time && time <= through)) skipResetCheck.add(run.windowName);
        else times.add(time);
      }
      continue;
    }
    const id = key(run);
    if (!cuts.has(id)) cuts.set(id, []);
    cuts.get(id).push({ from, through, fromStamp: run.from, throughStamp: run.through });
  }
  // Only a different login can cut readings. A complete list from the
  // current login alone can still withdraw a reset in a retained window.
  const generated = Date.parse(snapshot.generatedAt);
  const windowStart = Date.parse(snapshot.windowStart), windowEnd = Date.parse(snapshot.windowEnd);
  const canCheck = windowStart < windowEnd && Number.isFinite(generated)
    && snapshot.points?.length && Array.isArray(snapshot.resetEvents);
  if (!cuts.size && !(canCheck && confirmed.size)) return null;
  for (const spans of cuts.values()) {
    spans.sort((a, b) => a.from - b.from);
    for (let i = 1; i < spans.length; i++) {
      if (spans[i - 1].through > spans[i].through) {
        spans[i].through = spans[i - 1].through;
        spans[i].throughStamp = spans[i - 1].throughStamp;
      }
    }
  }
  function section(spans, time) {
    let lo = 0, hi = spans.length;
    while (lo < hi) {
      const mid = (lo + hi) >> 1;
      if (spans[mid].from <= time) lo = mid + 1;
      else hi = mid;
    }
    return lo && time <= spans[lo - 1].through ? -1 : lo;
  }
  function lowerBound(rows, time) {
    let lo = 0, hi = rows.length;
    while (lo < hi) {
      const mid = (lo + hi) >> 1;
      if (rows[mid].time < time) lo = mid + 1;
      else hi = mid;
    }
    return lo;
  }
  // Points are ordered. Stop at the first match from each end, remembering
  // other series on the way so neither cache copy has to scan them again.
  function edgeTime(step) {
    const times = new Map(), points = snapshot.points;
    let i = step > 0 ? 0 : points.length - 1;
    return id => {
      while (!times.has(id) && i >= 0 && i < points.length) {
        const point = points[i];
        i += step;
        if (point.source !== "codex_app_server_v2" || skipResetCheck.has(point.windowName)) continue;
        const stream = key(point);
        if (!times.has(stream)) times.set(stream, Date.parse(point.observedAt));
      }
      return times.get(id);
    };
  }
  // The service returns every login with a confirmed reset, even if it
  // sampled out all its readings. Require the raw series and the request
  // to bracket the entire old run before acting on a missing reset.
  let first, last;
  function covered(run, from, through) {
    if (!run.seriesKey || run.accountKey !== account
        || run.accountKeySource !== "codex_account_id") return false;
    if (!first) {
      first = edgeTime(1);
      last = edgeTime(-1);
    }
    const id = key(run);
    return windowStart <= from && through < windowEnd && first(id) <= from && through <= last(id);
  }
  return history => {
    if (!history?.points?.length) return history;
    const previous = Date.parse(history.generatedAt);
    if (previous > generated) return history;
    const checkResets = canCheck && previous < generated;
    if (!cuts.size && (!checkResets || !(history.resetEvents?.length || history.unverifiedResets?.length))) return history;
    let changed = false;
    const series = new Map();
    const groupFor = row => {
      const id = key(row), spans = cuts.get(id);
      if (!spans && !(checkResets && confirmed.has(id))) return null;
      if (!series.has(id)) series.set(id, { spans: spans ?? [], confirmed: confirmed.get(id),
        samples: [], resets: [], last: null, start: null });
      return series.get(id);
    };
    const points = cuts.size ? [] : history.points;
    // The service and both cache codecs preserve time order within a series.
    if (cuts.size) for (let point of history.points) {
      const group = point.source === "codex_app_server_v2" && groupFor(point);
      if (group && group.spans.length) {
        const time = Date.parse(point.observedAt), part = section(group.spans, time);
        group.samples.push({ time, part, point });
        if (part < 0) { changed = true; continue; }
        const split = group.last != null && group.last !== part;
        if (group.last !== part || point.breakBefore) group.start = point.observedAt;
        const clip = part && coverageStart(point.continuousSince) <= group.spans[part - 1].through;
        if ((split && !point.breakBefore) || clip) {
          changed = true;
          point = { ...point, ...(split ? { breakBefore: true } : {}),
            ...(clip ? { continuousSince: group.start } : {}) };
        }
        group.last = part;
      }
      points.push(point);
    }
    if (!points.length) return null;
    const unverifiedResets = [];
    function pending(group, time, event, saved = false) {
      const times = group.pending ??= new Set();
      if (times.has(time)) { changed = true; return; }
      times.add(time);
      const { windowName, seriesKey, observedAt } = event;
      unverifiedResets.push(saved ? event : { windowName, seriesKey, observedAt });
    }
    for (const event of history.unverifiedResets ?? []) {
      const group = groupFor(event);
      if (!group) { unverifiedResets.push(event); continue; }
      const time = Date.parse(event.observedAt);
      if (section(group.spans, time) < 0) changed = true;
      else pending(group, time, event, true);
    }
    function runCoverage(run, from, through, fromStamp, throughStamp) {
      const rawFrom = coverageStart(run.coverageFrom), rawThrough = coverageStart(run.coverageThrough);
      const hasFrom = rawFrom < from, hasThrough = rawThrough > through;
      return {
        coverFrom: hasFrom ? rawFrom : from,
        coverThrough: hasThrough ? rawThrough : through,
        coverFromStamp: hasFrom ? run.coverageFrom : fromStamp,
        coverThroughStamp: hasThrough ? run.coverageThrough : throughStamp,
      };
    }
    // Foreign spans immediately bracketing a surviving part bound its
    // maximum continuous extent so coverage bounds never leak across a cut.
    function tightenBounds(group, part, coverFrom, coverThrough, coverFromStamp, coverThroughStamp) {
      const leftSpan = part > 0 ? group.spans[part - 1] : null;
      const rightSpan = part < group.spans.length ? group.spans[part] : null;
      const tightLeft = Boolean(leftSpan && leftSpan.through > coverFrom);
      const tightRight = Boolean(rightSpan && rightSpan.from < coverThrough);
      return {
        coverFrom: tightLeft ? leftSpan.through : coverFrom,
        coverThrough: tightRight ? rightSpan.from : coverThrough,
        coverFromStamp: tightLeft ? leftSpan.throughStamp : coverFromStamp,
        coverThroughStamp: tightRight ? rightSpan.fromStamp : coverThroughStamp,
        tightened: tightLeft || tightRight,
      };
    }
    // Old events identified only the low reading. If a correction lies
    // between the last surviving observation and that reading, we cannot
    // infer which of several identical high readings triggered the reset.
    let indexedRuns = false;
    function uncertainBefore(group, time, part) {
      if (!part) return false;
      const prior = group.samples[lowerBound(group.samples, time) - 1];
      if (prior?.part === part) return false;
      if (!indexedRuns) {
        for (const run of history.accountRuns ?? []) {
          const target = groupFor(run);
          if (!target) continue;
          const from = Date.parse(run.from), through = Date.parse(run.through);
          if (!(from <= through)) continue;
          (target.runs ??= []).push({ time: from, through });
        }
        for (const { runs } of series.values()) runs?.sort((a, b) => a.time - b.time);
        indexedRuns = true;
      }
      if (!group.runs) return Boolean(prior);
      const run = group.runs[lowerBound(group.runs, time) - 1];
      return run && time <= run.through && run.time <= group.spans[part - 1].through;
    }
    const resetEvents = history.resetEvents?.filter(event => {
      const group = groupFor(event);
      if (!group) return true;
      const time = Date.parse(event.observedAt), part = section(group.spans, time);
      const before = coverageStart(event.beforeObservedAt);
      if (part < 0 || (Number.isFinite(before) && section(group.spans, before) !== part)) {
        changed = true;
        return false;
      }
      if (!Number.isFinite(before) && uncertainBefore(group, time, part)) {
        changed = true;
        pending(group, time, event);
        return false;
      }
      if (Number.isFinite(time)) group.resets.push({ time, before, part, event });
      return true;
    });
    // Retained windows put fresh evidence first, even when it is later.
    // Sort only the search index. Equal times can have different evidence.
    for (const { resets } of series.values())
      if (resets.length > 1) resets.sort((a, b) => a.time - b.time);
    // Lazily track normal ownership of legacy resets lacking beforeObservedAt
    // so an orphaned collapsed columnar run (from === time) can still withdraw
    // without letting shorter overlapping runs steal a normally owned reset.
    let indexedLegacyOwners = false;
    function hasNormalLegacyOwner(group, row) {
      if (!indexedLegacyOwners) {
        for (const run of history.accountRuns ?? []) {
          const target = groupFor(run);
          if (!target?.resets.length || !account || run.accountKey !== account
              || run.accountKeySource !== "codex_account_id") continue;
          const from = Date.parse(run.from), through = Date.parse(run.through);
          if (!(from <= through)) continue;
          const owned = target.legacyOwned ??= new Set();
          if (Array.isArray(run.resetTimes)) {
            for (const stamp of run.resetTimes) {
              const time = Date.parse(stamp);
              if (!(from < time && time <= through)) continue;
              for (let i = lowerBound(target.resets, time); target.resets[i]?.time === time; i++) {
                const candidate = target.resets[i];
                if (!Number.isFinite(candidate.before)) owned.add(candidate);
              }
            }
          } else {
            for (let i = lowerBound(target.resets, from); target.resets[i]?.time <= through; i++) {
              const candidate = target.resets[i];
              if (!Number.isFinite(candidate.before) && candidate.time > from) owned.add(candidate);
            }
          }
        }
        indexedLegacyOwners = true;
      }
      return Boolean(group.legacyOwned?.has(row));
    }
    // Retained versions of a login can overlap. Look up only this run's
    // claims, including every matching event at the same instant. Columnar
    // saves omit the list, so require the preceding observation to fit the
    // run, allowing fallback only for signed pre-fix collapsed runs whose
    // start collapsed exactly onto the reset timestamp (from === row.time).
    function claimedResets(group, run, from, through) {
      if (!(from <= through)) return [];
      const rows = group.resets, claimed = [];
      if (Array.isArray(run.resetTimes)) {
        for (const stamp of run.resetTimes) {
          const time = Date.parse(stamp);
          if (!(from <= time && time <= through)) continue;
          for (let i = lowerBound(rows, time); rows[i]?.time === time; i++) claimed.push(rows[i]);
        }
      } else {
        const canFallback = Boolean(account) && run.accountKey === account
          && run.accountKeySource === "codex_account_id" && run.coverageFrom == null;
        for (let i = lowerBound(rows, from); rows[i]?.time <= through; i++) {
          const row = rows[i];
          if (Number.isFinite(row.before)
              ? row.before >= from || (canFallback && from === row.time)
              : row.time > from || (canFallback && from === row.time && !hasNormalLegacyOwner(group, row))) {
            claimed.push(row);
          }
        }
      }
      return claimed;
    }
    // Two retained versions may both claim an instant. Check the other
    // claims once, only on a potential withdrawal, before changing either.
    let checkedPartial = false;
    function partiallyCovered(group, time) {
      if (!checkedPartial) {
        for (const run of history.accountRuns) {
          const target = groupFor(run);
          if (!target?.resets.length || run.resetTimes?.length === 0 || skipResetCheck.has(run.windowName)
              || run.accountKey !== account || run.accountKeySource !== "codex_account_id") continue;
          const fromStamp = run.from, throughStamp = run.through;
          const from = Date.parse(fromStamp), through = Date.parse(throughStamp);
          if (!(from <= through)) continue;
          const start = section(target.spans, from), end = section(target.spans, through);
          const intact = start >= 0 && start === end;
          const raw = runCoverage(run, from, through, fromStamp, throughStamp);
          const { coverFrom, coverThrough } = intact
            ? tightenBounds(target, start, raw.coverFrom, raw.coverThrough, raw.coverFromStamp, raw.coverThroughStamp)
            : raw;
          const allCovered = covered(run, coverFrom, coverThrough);
          for (const row of claimedResets(target, run, from, through)) {
            if (!allCovered || (Number.isFinite(row.before) && row.before < coverFrom
                && !covered(run, row.before, coverThrough))) {
              (target.partial ??= new Set()).add(row.time);
            }
          }
        }
        checkedPartial = true;
      }
      return group.partial?.has(time);
    }
    let withdrawn;
    let accountRuns = history.accountRuns?.flatMap(run => {
      const group = groupFor(run);
      if (!group) return [run];
      const fromStamp = run.from, throughStamp = run.through;
      const from = Date.parse(fromStamp), through = Date.parse(throughStamp);
      if (!(from <= through)) return [run];
      const raw = runCoverage(run, from, through, fromStamp, throughStamp);
      const start = section(group.spans, from), end = section(group.spans, through);
      const intact = start >= 0 && start === end;
      const { coverFrom, coverThrough, coverFromStamp, coverThroughStamp, tightened } = intact
        ? tightenBounds(group, start, raw.coverFrom, raw.coverThrough, raw.coverFromStamp, raw.coverThroughStamp)
        : { ...raw, tightened: false };
      const check = group.resets.length && checkResets && !skipResetCheck.has(run.windowName)
        && run.resetTimes?.length !== 0 && covered(run, coverFrom, coverThrough);
      if (intact && !check && !tightened) return [run];
      const claims = check || !intact ? claimedResets(group, run, from, through) : [];
      let lost;
      if (check) {
        // A reassigned peak or later confirming poll need not be the
        // immediate predecessor. Without a positive cut, flag a conflict.
        for (const { event, time, before } of claims) {
          if (group.confirmed?.has(time)
              || (Number.isFinite(before) && before < coverFrom && !covered(run, before, coverThrough))
              || partiallyCovered(group, time)) continue;
          changed = true;
          (withdrawn ??= new Set()).add(event);
          if (intact) {
            (lost ??= new Set()).add(time);
            pending(group, time, event);
          }
        }
      }
      if (intact) {
        if (!tightened && !(lost && run.resetTimes?.length)) return [run];
        if (tightened) changed = true;
        const nextRun = { ...run };
        if (lost && run.resetTimes?.length)
          nextRun.resetTimes = run.resetTimes.filter(t => !lost.has(Date.parse(t)));
        if (tightened) {
          const nextCoverageFrom = coverFrom < from ? coverFromStamp : null;
          const nextCoverageThrough = coverThrough > through ? coverThroughStamp : null;
          if (nextCoverageFrom != null || nextCoverageThrough != null) {
            nextRun.coverageFrom = nextCoverageFrom;
            nextRun.coverageThrough = nextCoverageThrough;
          } else {
            delete nextRun.coverageFrom;
            delete nextRun.coverageThrough;
          }
        }
        return [nextRun];
      }
      changed = true;
      // Use observed endpoints, not made-up timestamps immediately next
      // to a cut. Preserve each surviving piece's cut-bounded coverage
      // separately so sampled-out peaks or confirmations cannot trigger a
      // partial withdrawal and coverage never leaks across a cut edge.
      const parts = new Map();
      function include(time, part, stamp) {
        if (part < 0) return;
        if (!parts.has(part)) parts.set(part, {
          part, start: time, end: time, from: stamp, through: stamp, resetTimes: [], seenResets: new Set(),
        });
        const piece = parts.get(part);
        if (time < piece.start) { piece.from = stamp; piece.start = time; }
        if (time > piece.end) { piece.through = stamp; piece.end = time; }
        return piece;
      }
      include(from, start, fromStamp);
      for (let i = lowerBound(group.samples, from); i < group.samples.length && group.samples[i].time <= through; i++) {
        const { time, part, point } = group.samples[i];
        include(time, part, point.observedAt);
      }
      include(through, end, throughStamp);
      const canExpandFallback = Boolean(account) && run.accountKey === account
        && run.accountKeySource === "codex_account_id" && run.coverageFrom == null;
      for (const row of claims) {
        const { time, before, part, event } = row;
        if (withdrawn?.has(event)) continue;
        if (Number.isFinite(before) && before <= time
            && (before >= coverFrom || (canExpandFallback && from === time))) {
          include(before, part, typeof event.beforeObservedAt === "string"
            ? event.beforeObservedAt : new Date(before).toISOString());
        }
        const piece = include(time, part, event.observedAt);
        if (!piece.seenResets.has(time)) {
          piece.seenResets.add(time);
          piece.resetTimes.push(event.observedAt);
        }
      }
      return [...parts.values()].sort((a, b) => a.start - b.start).map(piece => {
        const bounds = tightenBounds(group, piece.part, coverFrom, coverThrough, coverFromStamp, coverThroughStamp);
        const coverageFrom = bounds.coverFrom < piece.start ? bounds.coverFromStamp : null;
        const coverageThrough = bounds.coverThrough > piece.end ? bounds.coverThroughStamp : null;
        const nextRun = { ...run, from: piece.from, through: piece.through, resetTimes: piece.resetTimes };
        if (coverageFrom != null || coverageThrough != null) {
          nextRun.coverageFrom = coverageFrom;
          nextRun.coverageThrough = coverageThrough;
        } else {
          delete nextRun.coverageFrom;
          delete nextRun.coverageThrough;
        }
        return nextRun;
      });
    });
    if (!changed) return history;
    // Keep intact runs free of null coverage bound keys so cross-window
    // JSON deduplication (joinQuotaWindows) stays intact; app.js aligns
    // keys before quotaColumnsV1 packing. Strip stale null bound fields
    // from unpacked columnar saves once no split bounds remain.
    if (accountRuns?.length
        && !accountRuns.some(run => run.coverageFrom != null || run.coverageThrough != null)
        && accountRuns.some(run => Object.hasOwn(run, "coverageFrom") || Object.hasOwn(run, "coverageThrough"))) {
      accountRuns = accountRuns.map(run => {
        if (!Object.hasOwn(run, "coverageFrom") && !Object.hasOwn(run, "coverageThrough")) return run;
        const { coverageFrom, coverageThrough, ...clean } = run;
        return clean;
      });
    }
    const next = { ...history, points, accountRuns, resetEvents };
    if (withdrawn) next.resetEvents = resetEvents.filter(e => !withdrawn.has(e));
    if (unverifiedResets.length) next.unverifiedResets = unverifiedResets;
    else delete next.unverifiedResets;
    if (next.legacyWindows?.length) {
      const windows = new Set(points.filter(p => p.source === "codex_app_server_v2").map(p => p.windowName));
      next.legacyWindows = next.legacyWindows.filter(name => windows.has(name));
      if (!next.legacyWindows.length) delete next.legacyWindows;
    }
    return next;
  };
}

// One time-ordered series in one window. The last retained reading of a
// sampled run proves its original start, even if that start was clipped.
export function expandQuotaCoverage(points) {
  let expanded = points;
  let since, start = NaN;
  for (let i = points.length - 1; i >= 0; i--) {
    const point = points[i];
    if (point.continuousSince != null) {
      since = point.continuousSince;
      start = coverageStart(since);
    } else if (point.time >= start) {
      if (expanded === points) expanded = points.slice();
      expanded[i] = { ...point, continuousSince: since };
    }
    if (point.breakBefore) start = NaN;
  }
  return expanded;
}

// The repository may omit interior points from a long window. Its segment
// start describes the original observations, including across a second
// thinning for the page cache. Old packets still use the hourly bound.
export function quotaHistoryHasGap(previousTime, time, continuousSince) {
  const since = coverageStart(continuousSince);
  return Number.isFinite(since) && since <= time
    ? since > previousTime : time - previousTime > quotaHistoryContinuityMs;
}

// Short outages cannot be inferred from the spacing of intentionally idle
// polls. The runtime journal is machine-wide and independent of account data.
const interruptions = new WeakMap();
// The main dashboard and supplier views wrap fetch separately, but both
// read the same local journal. Share the request only inside this document.
export function loadQuotaInterruptions(api, owner = api) {
  if (!interruptions.has(owner)) {
    const read = Promise.resolve().then(() => api("/api/v1/quota/sampling-coverage?hours=168"))
      .then(report => (report.gaps ?? [])
        .filter(gap => gap.state === "service_not_running")
        .map(gap => ({ start: Date.parse(gap.start), end: Date.parse(gap.end) }))
        .filter(gap => Number.isFinite(gap.start) && Number.isFinite(gap.end) && gap.start < gap.end)
        .sort((a, b) => a.start - b.start))
      .catch(() => { interruptions.delete(owner); return []; });
    interruptions.set(owner, read);
  }
  return interruptions.get(owner);
}

// Operates only on sorted service polls. The native JSONL stream can keep
// recording throughout an outage and must never be split by this marker.
export function markServiceBreaks(points, gaps) {
  if (!gaps?.length) return points;
  let index = 0;
  return points.map((point, i) => {
    // An outage that ended before this run began cannot cut its coverage.
    const since = coverageStart(point.continuousSince);
    const previous = points[i - 1]?.time;
    const from = since <= point.time && (i === 0 || since > previous) ? since : previous;
    if (!(from < point.time)) return point;
    while (index < gaps.length && gaps[index].end <= from) index++;
    return index < gaps.length && gaps[index].start < point.time
      ? { ...point, breakBefore: true } : point;
  });
}

// Select real local observations in bounded gaps in verified coverage. Runs
// from different verified series may overlap; an observation in any run is
// already covered. Never lend a verified account or reset to a local reading.
export function localQuotaGapReadings(verified, local, { includeEarlier = false } = {}) {
  const spans = [];
  for (const readings of verified) {
    let run;
    for (const point of readings) {
      if (!run || point.breakBefore || quotaHistoryHasGap(run[1], point.time, point.continuousSince)) {
        // An overscanned query may clip the beginning of a sampled run.
        // Never extend it backwards through an explicit service break.
        const from = !point.breakBefore ? coverageStart(point.continuousSince) : NaN;
        spans.push(run = [from <= point.time ? from : point.time, point.time]);
      } else {
        run[1] = point.time;
      }
    }
  }
  const coverage = [];
  for (const span of spans.sort((a, b) => a[0] - b[0])) {
    const last = coverage.at(-1);
    if (last && span[0] <= last[1]) last[1] = Math.max(last[1], span[1]);
    else coverage.push(span);
  }
  const readings = [];
  let index = 0, lastIndex = -1;
  for (const point of local) {
    while (index < coverage.length && point.time > coverage[index][1]) index++;
    const next = coverage[index];
    if (!next || point.time >= next[0] || (!includeEarlier && index === 0)) continue;
    const previous = readings.at(-1);
    const breakBefore = !previous || lastIndex !== index || point.breakBefore
      || quotaHistoryHasGap(previous.time, point.time, point.continuousSince);
    readings.push({ ...point, breakBefore });
    lastIndex = index;
  }
  return readings;
}
