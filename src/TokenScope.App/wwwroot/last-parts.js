// The service begins a new generation when it starts and when the account of a supplier changes. Its first answers are
// empty, and each source is read at its own pace. What the page had stays in its place until the same part has been read
// anew. Its balances carry a mark, because one of them may be of an account that is no longer signed in.
// The empty shape of an answer, sent ahead of the first reading.
export const unread = header => !header || header.coverage === "unavailable"
  && (header.refreshPending === true || header.refreshState === "failed");

// The dates in a part are asked again at every drawing, so its getters are copied as such.
const change = (part, fields) => Object.defineProperties({}, { ...Object.getOwnPropertyDescriptors(part),
  ...Object.getOwnPropertyDescriptors(fields) });
const take = (part, names) => Object.defineProperties({}, Object.fromEntries(names.filter(name => Object.hasOwn(part, name))
  .map(name => [name, Object.getOwnPropertyDescriptor(part, name)])));
const mark = row => row.withdrawalReason ? row : { ...row, withdrawalReason: "unconfirmed" };

export function lastParts({ panel, schemeB, agObs }) {
  const pools = new Map(agObs.pools.map(pool => [pool, mark(pool)]));
  return {
    panel: panel.unconfirmed ? panel : change(panel, { unconfirmed: true, balances: panel.balances.map(mark) }),
    schemeB: change(schemeB, { accounts: schemeB.accounts.map(account => account.unconfirmed || !account.scopeKey ? account
      : { ...account, unconfirmed: true, pools: account.pools.map(mark), bottlenecks: account.bottlenecks?.map(row =>
        ({ ...row, remainingPercent: null, lastRemainingPercent: row.remainingPercent ?? row.lastRemainingPercent })) }) }),
    agObs: agObs.unconfirmed ? agObs : change(agObs, { unconfirmed: true, pools: [...pools.values()],
      instances: agObs.instances.map(instance => ({ ...instance, pools: instance.pools.map(pool => pools.get(pool)) })) }),
  };
}

// A scope key may change while the same account is still signed in. The
// server's history references last for one boot. Missing membership means
// "not checked yet", whereas a checked empty list is a withdrawal.
const providerOf = row => row.provider ?? (row.instanceKey ? "google" : "anthropic");
const slotOf = row => row.slot ?? row.pool?.slot;
const keyOf = row => row.scopeKey ?? row.instanceKey;
const binding = row => JSON.stringify([providerOf(row), keyOf(row), providerOf(row) === "anthropic" ? slotOf(row) : null]);
// ClaudeQuotaSignalKeys.NormalizeAccountHash: the already public card handle,
// even when the old native endpoint has no pool from which to make a card.
const handle = key => typeof key === "string" && /^[a-f0-9]{16}$/.test(key) ? key.slice(0, 10) : undefined;
function differs(previous, key) {
  if (previous?.login && key) return previous.login !== key;
  const before = previous?.handle ?? previous?.account, next = handle(key);
  return !!next && /^[a-f0-9]{10}$/.test(before) && before !== next;
}

export function createOwners(store) {
  const known = new Map(), members = new Map(store.historyChecks?.());
  let packet, scope = store.fence(), hasBootstrap, native;
  const accounts = new Map();
  // Older pages cached the account figures separately from history.
  const account = slot => accounts.get(slot);
  // The day and week have independent readings but report the same logins. A later
  // checked list can withdraw someone even while the same day is being rebuilt.
  function check(header) {
    if (!header?.historyMembers) return;
    for (const [provider, list] of Object.entries(header.historyMembers)) {
      const prior = members.get(provider);
      if (!prior || list && (!prior.list || header.snapshotSeq >= prior.seq)) {
        members.set(provider, { list, seq: header.snapshotSeq });
        if (provider === "anthropic" && list)
          for (const slot of ["school", "personal"])
            if (members.get(slot)?.seq <= header.snapshotSeq) members.delete(slot);
      }
    }
  }
  // Native answers confirm individual slots, never the absence of a slot.
  // Retain the last such decision until a newer check covers it.
  function checkSlots(header) {
    if (!header?.logins) return;
    const seq = header.snapshotSeq, whole = members.get("anthropic");
    for (const { slot, scopeKey, historyRef, accountKey } of header.logins) {
      if (whole?.list && whole.seq >= seq || members.get(slot)?.seq >= seq) continue;
      if (historyRef) {
        members.set(slot, { seq, list: [{ slot, scopeKey, historyRef }] });
      } else {
        // A short handle can disprove an old binding, never certify a new
        // one. Keep that exclusion even if the next native read is missing.
        for (const old of known.values()) if (old.slot === slot && old.key !== scopeKey && differs(old, accountKey)) {
          members.set(slot, { seq, excluded: { scopeKey: old.key,
            historyRef: old.bootId === scope?.bootId ? old.ref ?? null : null } });
          break;
        }
      }
    }
  }
  const checkedFor = (provider, slot) => provider === "anthropic" && members.has(slot)
    ? members.get(slot) : members.get(provider);
  // Across a restart only a matching scope or a separately identified Claude
  // login can tie the old reading to a member of this boot.
  function memberFor(row, previous) {
    const provider = providerOf(row), slot = slotOf(row), key = keyOf(row);
    const sameLogin = provider === "anthropic" && slot && previous?.account && previous.account === account(slot);
    return checkedFor(provider, slot)?.list?.find(m => (!slot || m.slot === slot) && (m.scopeKey === key || sameLogin));
  }
  function historyKey(row) {
    const old = known.get(binding(row));
    // During a partial refresh one instance can have new points while
    // another is not yet read. Only compare references from this boot.
    const ref = old?.ref && old.bootId === scope?.bootId ? old.ref : memberFor(row, old)?.historyRef;
    return ref ? row.provider + ":" + ref : row.provider;
  }
  function learn(rows, header) {
    if (!header) return;
    for (const row of rows) {
      const provider = providerOf(row), key = keyOf(row);
      if (!key || provider === "openai") continue;
      const slot = slotOf(row);
      const refs = header.historyMembers?.[provider] ?? checkedFor(provider, slot)?.list;
      const id = binding(row), before = known.get(id);
      const login = provider === "anthropic" && native?.logins?.find(m => m.slot === slot && m.scopeKey === key);
      const ref = row.historyRef ?? refs?.find(m => m.scopeKey === key && (!slot || m.slot === slot))?.historyRef
        ?? login?.historyRef;
      known.set(id, { key, slot, bootId: header.bootId, ref: ref ?? (before?.bootId === header.bootId ? before.ref : null),
        login: login?.accountKey ?? before?.login,
        handle: handle(login?.accountKey) ?? before?.handle ?? store.dayAccount?.(row),
        account: provider === "anthropic" ? account(slot) : null });
    }
  }

  // Without a membership signal the caller decides whether to wait for a
  // reading (legacy packets) or simply keep displaying the selected range.
  function stays(row, fallback) {
    const provider = providerOf(row), key = keyOf(row), slot = slotOf(row);
    if (!key || provider === "openai") return fallback;
    const previous = known.get(binding(row));
    const checked = checkedFor(provider, slot), list = checked?.list;
    const currentBoot = scope?.bootId;
    const excluded = checked?.excluded;
    if (excluded && (excluded.scopeKey === key || excluded.historyRef && previous?.bootId === currentBoot
        && previous.ref === excluded.historyRef)) return false;
    if (provider === "anthropic" && slot && (!list || native?.snapshotSeq > checked.seq
        || native?.snapshotSeq === checked.seq && (!previous?.ref || previous.bootId !== currentBoot))) {
      const next = native?.logins?.find(m => m.slot === slot);
      if (differs(previous, next?.accountKey)) return false;
    }
    if (list === null) return true;
    if (list) {
      if (previous?.ref && previous.bootId === currentBoot)
        return list.some(m => m.historyRef === previous.ref && (!slot || m.slot === slot));
      // A single native reference from a new boot cannot distinguish a
      // move from a switch. Keep the line unless the login ruled it out.
      if (provider === "anthropic" && checked === members.get(slot)) return true;
      if (memberFor(row, previous)) return true;
      if (!list.length || provider === "anthropic" && slot) return false;
    }
    if (previous?.left) return false;
    if (provider === "anthropic" && previous?.account) {
      const current = account(slot);
      if (current ? current !== previous.account : previous.bootId === currentBoot && hasBootstrap) return false;
    }
    return fallback;
  }

  const gone = row => !stays(row, true);
  const remaining = rows => rows.some(gone) ? rows.filter(row => !gone(row)) : rows;
  function mergeHistory(last, next, pending) {
    // A ready packet can still lack an entire member's readings. Reuse the
    // original points of that range only, and never compare refs across boots.
    const held = last.filter(row => stays(row, pending(row.provider)));
    return standInLines(held, remaining(next), () => true, historyKey);
  }

  return {
    gone, remaining, mergeHistory,
    range(last, rows, header, pending) {
      check(header);
      learn(rows, header);
      return mergeHistory(last, rows, pending);
    },
    keepDay(tz, rows, packet, withdrawn) {
      store.retainDay?.(tz, rows, members, gone, row => known.get(binding(row))?.handle, packet, withdrawn);
    },
    read({ panel, schemeB, agObs }, last, ranges, bootstrap, day) {
      const { historyHeader: header, history } = panel, before = packet?.header;
      const next = store.fence();
      if (next?.bootId !== scope?.bootId || next?.scopeEpoch !== scope?.scopeEpoch) members.clear();
      scope = next;
      check(bootstrap);
      native = schemeB.header;
      checkSlots(native);
      hasBootstrap = Boolean(bootstrap);
      accounts.clear();
      for (const f of store.figures?.all() ?? [])
        if (f.provider === "anthropic" && f.account) accounts.set(f.slot, f.account);
      // Retain bindings only for what is still on the screen or in reserve.
      const visible = [...(day ?? []), ...(last?.panel.history ?? []), ...(last?.schemeB.accounts ?? []),
        ...(last?.agObs.instances ?? []), ...history, ...schemeB.accounts, ...agObs.instances];
      const keep = new Set(visible.map(binding));
      for (const rows of ranges) for (const row of rows) keep.add(binding(row));
      for (const key of known.keys()) if (!keep.has(key)) known.delete(key);
      if (!unread(header)) {
        // On a change the server can send the very same snapshot, minus
        // withdrawn accounts. This signal also exists on older packets.
        if (before?.bootId === header.bootId && before.scopeEpoch !== header.scopeEpoch && before.asOf === header.asOf) {
          const kept = new Set(history.map(binding));
          for (const key of packet.keys) if (!kept.has(key) && known.has(key)) known.get(key).left = true;
        }
        packet = { header, keys: history.map(binding) };
        learn(history, header);
      }
      learn(schemeB.accounts, schemeB.header);
      learn(agObs.instances, agObs.header);
    },
  };
}

// What the page had, without whoever has gone. The same object as long as that is nobody.
function staying(last, gone) {
  const without = (part, ...names) => names.some(name => part[name]?.some(gone)) ? change(part,
    Object.fromEntries(names.filter(name => part[name]).map(name => [name, part[name].filter(row => !gone(row))]))) : part;
  const panel = without(last.panel, "history", "balances", "nativeQuota");
  const agObs = without(last.agObs, "instances", "pools", "history");
  if (panel === last.panel && agObs === last.agObs) return last;
  // With no instance left, the page of Antigravity says that it is reading, not that there is nothing.
  return { ...last, panel, agObs: agObs === last.agObs || agObs.instances.length ? agObs : change(agObs, { header: null }) };
}

// Lines of a chart, by supplier. One whose source is still being read keeps the last ones.
const measured = row => (row.points ?? row.buckets ?? [row]).some(point => (point.usedPercent ?? point.exact) != null);
export function standInLines(last, next, pending, key = row => row.provider) {
  const missing = new Set(last.filter(row => pending(row.provider) && measured(row)).map(key));
  if (!missing.size) return next;
  for (const row of next) if (measured(row)) missing.delete(key(row));
  if (!missing.size) return next;
  const kept = last.filter(row => missing.has(key(row)));
  return [...next.filter(row => !missing.has(key(row))
    && (row.scopeKey || !kept.some(old => old.provider === row.provider))), ...kept];
}

// Puts the last parts where `next` has not been read yet, but nothing of whoever has `gone`. Returns them as long as
// anything is waited for, then null.
export function standIn(last, next, selectedSlot = null, { gone = () => false, mergeHistory = standInLines } = {}) {
  last = staying(last, gone);
  let waiting = false;
  const { header } = next.schemeB;
  let unnamed = false;
  const accounts = next.schemeB.accounts.map((account, i) => {
    const before = last.schemeB.accounts[i];
    if (account.scopeKey || !before?.scopeKey || gone(before) || !unread(header) && !header.refreshPending) return account;
    waiting = unnamed = true;
    return before;
  });
  if (unread(next.panel.header)) {
    next.panel = last.panel;
    waiting = true;
  } else {
    // The lines of Claude hang on the names of its accounts. Until the logins are read the overview has none of them,
    // and says that it is up to date.
    const { panel } = next, pending = provider => panel.header.refreshPending || unnamed && provider === "anthropic";
    for (const name of ["history", "models"]) {
      const rows = name === "history"
        ? mergeHistory(last.panel.history, panel.history, pending)
        : standInLines(last.panel.models, panel.models, pending);
      if (rows === panel[name]) continue;
      next.panel = change(next.panel, { [name]: rows });
      waiting = true;
    }
  }
  next.schemeB = { ...next.schemeB, ...(unnamed || !header ? take(last.schemeB, ["unassigned48h", "otherAssigned48h"]) : {}),
    accounts, header: header ?? last.schemeB.header,
    activeAccount: selectedSlot ?? (header ? next : last).schemeB.activeAccount };
  const { agObs } = next;
  if (!agObs.header || agObs.header.refreshPending && !agObs.instances.length && last.agObs.instances.length) {
    next.agObs = change(next.agObs, take(last.agObs, ["instances", "pools", "history", "header", "unconfirmed"]));
    waiting = true;
  }
  if (unread(agObs.overviewHeader)) {
    next.agObs = change(next.agObs, take(last.agObs, ["flow", "usage", "overviewHeader"]));
    waiting = true;
  }
  return waiting ? last : null;
}
