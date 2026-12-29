import assert from "node:assert/strict";
import { pathToFileURL } from "node:url";
import { createSupplierStore, storeKey } from "../../src/TokenScope.App/wwwroot/supplier-store.js";
import { createGlanceShell } from "../../src/TokenScope.App/wwwroot/glance-shell.js";

export const bootstrap = "/api/v1/overview/bootstrap";
export const snapshot = "/api/v1/overview/snapshot";
export const history = "/api/v1/overview/quota-history";
export const flow = "/api/v1/overview/token-flow";
export const scheme = "/api/v1/claude/scheme-b";
export const observations = "/api/v1/t3/antigravity/observations";
export const sentinel = { openai: 111111, school: 222222, personal: 233333, google: 333333 };
const providers = ["openai", "anthropic", "google"];
const anchor = Date.parse("2026-12-13T19:00:00Z");
const stamp = time => new Date(time).toISOString();
const hour = 3600000;
const day = 24 * hour;

export function wirePacket(path, { at = anchor, validUntil = stamp(at + 5 * 60000), bootId = "B1",
  scopeEpoch = 1, snapshotSeq = 1, codex = snapshotSeq, googleBucket = 3600, dropPool = false,
  remainingPercent = 68, ...headerOverrides } = {}) {
  const { pathname: route, searchParams: query } = new URL(path, "http://localhost");
  const checked = stamp(at - 2000), reset = stamp(at + hour);
  const common = { schemaVersion: 1, bootId, scopeEpoch, snapshotSeq,
    inputRevisions: { codex, claude: snapshotSeq, t3: snapshotSeq, ag: snapshotSeq, backfill: snapshotSeq },
    asOf: stamp(at), validUntil, coverage: "complete", refreshState: "ready", refreshPending: false, reasons: [],
    ...headerOverrides };
  const names = { openai: "gpt-6.3-astra", anthropic: "claude-opus-5-6", google: "gemini-4-neon" };
  const exact = { openai: sentinel.openai, anthropic: 455555, google: sentinel.google };
  function buckets(provider, seconds) {
    const step = seconds * 1000;
    return Array.from({ length: Math.min(60, Math.ceil(hour / step)) }, (_, i) => i)
      .map((_, i, array) => ({ from: stamp(at - (array.length - i) * step), to: stamp(at - (array.length - i - 1) * step),
        exact: i % 2 ? 0 : exact[provider], openaiEstimatedDelta: provider === "openai" ? 5 : null, gap: null }));
  }
  function series(provider, seconds) {
    const bucketSeconds = provider === "google" && seconds < 3600 ? googleBucket : seconds;
    return { provider, bucketSeconds, buckets: buckets(provider, bucketSeconds), reasons: [] };
  }
  function balance(provider, slot, model = names[provider]) {
    const scopeKey = provider === "google" ? "opaque-google" : provider === "openai" ? "opaque-openai" : slot ? "opaque-" + slot : null;
    return { provider, scopeKey, slot, poolKey: "primary", model, observedAt: checked, resetAt: reset,
      usedPercent: 100 - remainingPercent, remainingPercent, fullTokens: provider === "openai" ? 999999 : null,
      remainingTokens: provider === "openai" ? (model === names.openai ? exact.openai : 111112) : null,
      limitingFamilies: provider === "anthropic" ? (slot === "personal" ? ["opus", "fable"] : ["opus"]) : [],
      state: "active", basis: provider === "openai" ? "full" : "native", validUntil, reasons: [] };
  }
  function panel(view, seconds = 60) {
    const included = view === "overview" ? providers : [view];
    const balances = included.flatMap(provider => provider === "anthropic"
      ? [balance(provider, "school"), balance(provider, "personal")]
      : provider === "openai" ? [balance(provider, null), balance(provider, null, "gpt-6.2-sol")]
      : [balance(provider, null)]);
    const usage = ["today", "yesterday", "7d", "30d", "all", "48h"].map((period, index) => {
      const parts = included.map(provider => ({
        provider, exact: exact[provider], nativeExact: exact[provider], t3Unique: 0, pendingKnown: 0,
        mismatchCount: 0, coverage: "complete", reasons: [],
      }));
      const midnight = at - at % day;
      return { period, from: stamp(index > 1 ? at - (index + 1) * day : midnight - index * day), to: stamp(index === 1 ? midnight : at),
        exact: view === "overview" ? 900000 : exact[view], openaiEstimatedDelta: included.includes("openai") ? 5 : null,
        parts, coverage: "complete", reasons: [] };
    });
    return { balances, usage, quotaHistory: included.map(provider => {
      const row = balances.find(b => b.provider === provider);
      return { provider, scopeKey: row.scopeKey, poolKey: row.poolKey, reasons: [],
        points: [{ at: stamp(at - hour), usedPercent: 51, resetAt: reset, gap: null },
          { at: checked, usedPercent: 100 - remainingPercent, resetAt: reset, gap: null }] };
    }), tokenFlow: included.map(p => series(p, seconds)),
    models48h: included.map(provider => ({ provider, model: names[provider], exact: exact[provider], reasons: [] })), reasons: [] };
  }
  if (route === scheme) {
    const accounts = ["school", "personal"].map(slot => {
      const pool = (poolKey, scope) => ({ poolKey, scope, model: null, source: "native", observedAt: checked,
        resetAt: reset, usedPercent: 100 - remainingPercent, fullPercent: 100, remainingPercent,
        state: "active", fullTokens: null, remainingTokens: null, conversionReasons: ["no_scale"] });
      const pools = [pool("primary", "five_hour"), ...dropPool ? [] : [pool("weekly", "weekly_all")]];
      const bottlenecks = (slot === "school" ? ["opus"] : ["opus", "fable"]).map(family => ({
        family, applicablePoolKeys: ["primary", "weekly"], limitingPoolKeys: dropPool ? [] : ["primary", "weekly"],
        remainingPercent: dropPool ? null : remainingPercent, gap: dropPool ? "pool_unavailable" : null,
      }));
      return { slot, scopeKey: "opaque-" + slot, state: dropPool ? "partial" : "ready",
        reasons: [], pools, bottlenecks, history: pools.map(p => ({ poolKey: p.poolKey, scope: p.scope,
          source: "native", observedAt: checked, resetAt: reset, usedPercent: p.usedPercent, state: "observed" })),
        historyTruncated: false,
        flow: buckets("anthropic", 60).map(({ from, to, gap }, i) => ({ from, to, gap, exact: i ? 0 : sentinel[slot] })),
        models48h: [{ model: names.anthropic, exact: sentinel[slot], subagent: 0, components: {}, reasons: [] }],
        exact48h: sentinel[slot], partial48h: false };
    });
    return { ...common, stage: "A", accounts, unassigned48h: 0, otherAssigned48h: 0 };
  }
  if (route === observations) {
    const point = { checkedAt: checked, resetAt: reset, usedPercent: 100 - remainingPercent,
      remainingPercent, state: "observed", reasons: [] };
    return { ...common, instances: [{ instanceKey: "opaque-google", state: "ready", reasons: [], pools: [
      { poolKey: "primary", poolName: "Fixture pool", groupName: "Fixture group", windowSeconds: 18000,
        current: point, history: [{ ...point, checkedAt: stamp(at - hour), usedPercent: 50, remainingPercent: 50 }, point],
        transitions: [], reasons: [], historyTruncated: false },
    ] }] };
  }
  const base = { ...common, tz: "Etc/UTC", scope: "all",
    recordedThroughBySource: { codex: checked, claude: checked, t3: checked, ag: checked } };
  const view = query.get("view") ?? "overview";
  if (route === bootstrap) return { ...base, defaultView: "overview",
    views: Object.fromEntries(["overview", ...providers].map(view => [view, panel(view)])) };
  if (route === snapshot) return { ...base, view, panel: panel(view) };
  if (route === history) return { ...base, validUntil: null, view,
    days: Number(query.get("days") ?? 1), quotaHistory: panel(view).quotaHistory };
  if (route === flow) {
    const range = query.get("range") ?? "1h";
    const bucketSeconds = Number(query.get("bucketSeconds") ?? 60);
    return { ...base, validUntil: null, view, range, bucketSeconds, tokenFlow: panel(view, bucketSeconds).tokenFlow };
  }
  throw new Error("Missing fixture for " + route);
}

const ns = (route, canonicalTz = route.startsWith("/api/v1/overview/") ? "Etc/UTC" : "-") => ({route, canonicalTz});
const snapshotOpenai = snapshot + "?view=openai&scope=all";
const snapshotOverview = snapshot + "?view=overview&scope=all";
const item = (store, route, provider, poolScope, timeRange) =>
  store.query({ ns: ns(route), provider, poolScope, timeRange })[0];
const reqBoot = bootstrap + "?tz=UTC";
const cases = [];
const test = (description, check) => cases.push([description, check]);

function scenario(options = {}) {
  let at = anchor;
  const pending = [];
  const ticks = new Map();
  let timer = 0;
  const store = createSupplierStore({
    fetchJson: (path, { signal, headers }) => new Promise((resolve, reject) => {
      pending.push({ path, signal, headers, resolve, reject });
      signal.addEventListener("abort", () => reject(new Error("test transport aborted")), { once: true });
    }),
    now: () => at,
    navigationId: "fixture-nav",
    schedule: { frame: fn => fn(), idle: fn => fn(),
      timeout: (fn, ms) => { ticks.set(++timer, { fn, until: at + ms }); return timer; },
      cancel: id => ticks.delete(id) },
    ...options,
  });
  const step = async (request, payload = {}) => {
    await Promise.resolve();
    const rec = pending.shift();
    assert.ok(rec, "expected pending wire response");
    rec.resolve(wirePacket(rec.path, payload));
    return request;
  };
  const send = (path, payload) => step(store.request(path), payload);
  const advance = ms => {
    at += ms;
    for (const [id, { fn, until }] of [...ticks]) {
      if (until <= at && ticks.delete(id)) fn();
    }
  };
  return { store, pending, step, send, advance };
}

test("only a scheduled repeat of a pending overview waits for the exact publication", async () => {
  const { store, pending } = scenario();
  for (const [reason, waiting, nextPending] of [
    ["scheduled",false,true], ["visible",false,true], ["scheduled",true,true],
    ["refresh",false,true], ["scheduled",true,false], ["scheduled",false,false],
  ]) {
    const previous = store.header(bootstrap);
    const req = store.revalidate("overview", { reason });
    await Promise.resolve();
    const entry = pending.shift();
    const expected = waiting ? [previous.bootId,previous.scopeEpoch,previous.snapshotSeq].join("/") : undefined;
    assert.equal(entry.headers?.["X-TokenScope-After"], expected, reason);
    const packet = wirePacket(entry.path, { snapshotSeq:(previous?.snapshotSeq || 0)+1 });
    if (nextPending) Object.assign(packet, { refreshPending:true, refreshState:"refreshing" });
    entry.resolve(packet);
    assert.equal((await req)[0].status,"accepted");
  }
  store.dispose();
});

const historyMembers = {
  anthropic: [{ scopeKey: "opaque-school", slot: "school", historyRef: "ref-school" },
    { scopeKey: "opaque-personal", slot: "personal", historyRef: "ref-personal" }],
  google: [{ scopeKey: "opaque-google", slot: null, historyRef: "ref-one" },
    { scopeKey: "opaque-other", slot: null, historyRef: "ref-two" }],
};

test("bootstrap and native accounts opt into references, only bootstrap accepts the full member list", async () => {
  for (const includeQuickLook of [false, true]) {
    const { store, pending, send } = scenario({ includeQuickLook });
    for (const path of [reqBoot, snapshotOverview, history, flow, scheme, observations]) {
      const requested = includeQuickLook && path === reqBoot;
      const answer = store.request(path);
      await Promise.resolve();
      const { headers, resolve } = pending.shift();
      assert.equal(headers?.["X-TokenScope-History-Refs"], requested || includeQuickLook && path === scheme ? "1" : undefined, path);
      resolve(wirePacket(path, { historyMembers }));
      assert.equal((await answer).reason, requested ? null : "schema", path);
    }
    assert.equal((await send(reqBoot, { historyMembers, extra: true })).reason, "schema");
    assert.equal((await send(reqBoot, { snapshotSeq: 2 })).status, "accepted");
    assert.equal(store.header(bootstrap).historyMembers, undefined);
    store.dispose();
  }
});

test("history membership distinguishes an unknown supplier, a withdrawal and a malformed list", async () => {
  const { store, send } = scenario({ includeQuickLook: true });
  let snapshotSeq = 0;
  const read = async members => {
    assert.equal((await send(reqBoot, { snapshotSeq: ++snapshotSeq, historyMembers: members })).status, "accepted");
    return store.header(bootstrap).historyMembers;
  };
  assert.deepEqual(await read({ anthropic: null, google: [] }), { anthropic: null, google: [] });
  assert.deepEqual(await read({ anthropic: [], google: null }), { anthropic: [], google: null });
  const [first] = historyMembers.google;
  for (const broken of [false, [{}], [{ ...first, historyRef: "" }], [{ ...first, scopeKey: 1 }],
    [{ ...first, slot: "personal" }], [first, null], [first, { ...first, historyRef: "different" }],
    [first, { ...first, scopeKey: "another" }]]) {
    assert.deepEqual(await read({ ...historyMembers, google: broken }), { anthropic: historyMembers.anthropic, google: null });
    assert.equal(item(store, bootstrap, "google", "hist:primary", "1d").value.historyRef, undefined);
  }
  assert.deepEqual(await read({ ...historyMembers, anthropic: [first] }), { anthropic: null, google: historyMembers.google });
  store.dispose();
});

test("an older, regressed or partly rejected bootstrap cannot publish a withdrawal", async () => {
  const { store, send } = scenario({ includeQuickLook: true });
  const empty = { anthropic: [], google: [] };
  assert.equal((await send(reqBoot, { snapshotSeq: 5, historyMembers })).status, "accepted");
  for (const [bad, reason] of [[{ snapshotSeq: 4 }, "reorder"], [{ snapshotSeq: 6, codex: 4 }, "revision_regress"],
    [{ scopeEpoch: 0, snapshotSeq: 7 }, "epoch"]]) {
    assert.equal((await send(reqBoot, { ...bad, historyMembers: empty })).reason, reason);
    assert.deepEqual(store.header(bootstrap).historyMembers, historyMembers);
  }
  // Some keys are still accepted, even though a balance and a history changed at the very same sequence.
  assert.equal((await send(reqBoot, { snapshotSeq: 5, remainingPercent: 17, historyMembers: empty })).status, "accepted");
  assert.ok(store.stats().rejected.same_seq_mismatch > 0);
  assert.equal(store.header(bootstrap).historyMembers, undefined);
  store.dispose();
});

test("only matching history lines carry a reference, without changing the packet or a repeated value", async () => {
  const { store, pending } = scenario({ includeQuickLook: true });
  const packet = wirePacket(reqBoot, { historyMembers });
  const lines = packet.views.overview.quotaHistory;
  const google = lines.find(row => row.provider === "google"), claude = lines.find(row => row.provider === "anthropic");
  lines.push({ ...google, scopeKey: "opaque-other" }, { ...google, scopeKey: "opaque-school" },
    { ...claude, scopeKey: "opaque-personal", pool: { slot: "personal" } },
    { ...claude, poolKey: "other", pool: { slot: "personal" } });
  const original = structuredClone(packet);
  let before;
  for (let i = 0; i < 2; ++i) {
    const request = store.request(reqBoot);
    await Promise.resolve();
    pending.shift().resolve(packet);
    assert.equal((await request).status, "accepted");
    assert.deepEqual(packet, original);
    assert.deepEqual(store.header(bootstrap).historyMembers, historyMembers);
    const refs = store.query().filter(row => row.value.historyRef).map(row => row.value);
    assert.deepEqual(refs.map(line => [line.provider, line.scopeKey, line.poolKey, line.historyRef]).sort(), [
      ["anthropic", "opaque-personal", "primary", "ref-personal"], ["anthropic", "opaque-school", "primary", "ref-school"],
      ["google", "opaque-google", "primary", "ref-one"], ["google", "opaque-other", "primary", "ref-two"],
    ]);
    if (before) refs.forEach((line, i) => assert.equal(line, before[i]));
    before = refs;
  }
  assert.equal(store.stats().rejected.same_seq_mismatch, 0);
  store.dispose();
});

test("a last look keeps references beside the wire values, including a same-sequence upgrade from an older cache", async () => {
  const writes = [];
  const storage = { getItem: () => writes.at(-1), setItem: (key, value) => writes.push(value) };
  const first = scenario({ storage, includeQuickLook: true });
  await first.send(reqBoot);
  first.store.save();
  const read = store => item(store, bootstrap, "google", "hist:primary", "1d").value;
  assert.equal(read(first.store).historyRef, undefined);
  assert.equal((await first.send(reqBoot, { historyMembers })).status, "accepted");
  assert.equal(read(first.store).historyRef, "ref-one");
  assert.equal(writes.length, 1);
  first.store.save();
  assert.equal(writes.length, 2);
  await first.send(reqBoot, { historyMembers });
  first.store.dispose();
  assert.equal(writes.length, 2);
  assert.doesNotMatch(writes[1], /historyMembers|ref-personal|ref-two/);
  const cached = JSON.parse(writes[1]).packets.flatMap(packet => packet.rows);
  assert.ok(cached.every(row => !Object.hasOwn(row.value, "historyRef")), "older readers compare the original wire value");
  const next = scenario({ storage, includeQuickLook: true });
  assert.equal(read(next.store).historyRef, "ref-one");
  assert.equal(next.store.header(bootstrap), null);
  await next.send(reqBoot, { historyMembers });
  await next.send(reqBoot);
  assert.equal(next.store.stats().rejected.same_seq_mismatch, 0);
  assert.equal(first.store.stats().rejected.same_seq_mismatch, 0);
  await next.send(reqBoot, { bootId: "B2" });
  assert.equal(read(next.store).historyRef, undefined);
  next.store.dispose();
});

test("a misplaced reference in the last look cannot turn an expired balance into a live one", async () => {
  let saved;
  const first = scenario({ storage: { getItem: () => null, setItem: (_, text) => { saved = JSON.parse(text); } } });
  await first.send(reqBoot, { validUntil: stamp(anchor - 1) });
  first.store.dispose();
  const rows = saved.packets.flatMap(packet => packet.rows);
  for (const row of rows) row.historyRef = "unexpected";
  const next = reopened(JSON.stringify(saved));
  const balance = item(next, bootstrap, "google", "pool:primary", "now");
  assert.equal(balance.value.remainingPercent, null);
  assert.equal(balance.withdrawalReason, "expired");
  next.dispose();
});

test("a delayed flow failure does not mark another period as failed", async () => {
  const { store, pending, send } = scenario();
  const hour6 = flow + "?view=deepseek&range=6h&bucketSeconds=300";
  const hour24 = flow + "?view=deepseek&range=24h&bucketSeconds=900";
  await send(reqBoot);
  const slow = store.request(hour6);
  await Promise.resolve();
  const late = pending.shift();
  assert.equal((await send(hour24, { snapshotSeq: 2 })).status, "accepted");
  late.reject(Object.assign(new Error("unavailable"), { status: 503 }));
  await slow;
  assert.equal(store.outcome(hour6).status, "failed");
  assert.equal(store.outcome(hour24).status, "accepted");
  assert.equal(store.header(hour6), null);
  assert.equal(store.header(hour24).snapshotSeq, 2);
  store.dispose();
});

test("fourth supplier shares the bootstrap without creating a quota pool", async () => {
  const { store, pending } = scenario();
  const request = store.request(reqBoot);
  await Promise.resolve();
  const wire = wirePacket(reqBoot);
  const ds = structuredClone(wire.views.google);
  ds.balances = [];
  ds.quotaHistory = [];
  ds.models48h = [{ provider: "deepseek", model: "DeepSeek V4.1 Flash 1214", exact: 333333 }];
  ds.tokenFlow[0].provider = "deepseek";
  ds.usage.forEach((p, i) => {
    p.parts[0].provider = "deepseek";
    p.parts[0].details = [{ channel: "G3", exact: p.exact }];
    wire.views.overview.usage[i].parts.push(p.parts[0]);
    wire.views.overview.usage[i].exact += p.exact;
  });
  wire.views.overview.models48h.push(...ds.models48h);
  wire.views.overview.tokenFlow.push(...ds.tokenFlow);
  wire.views.deepseek = ds;
  pending.shift().resolve(wire);
  assert.equal((await request).status, "accepted");
  assert.equal(item(store, bootstrap, "all", "usage", "today").value.parts.length, 4);
  assert.equal(item(store, bootstrap, "deepseek", "usage", "today").value.parts[0].details[0].channel, "G3");
  assert.equal(item(store, bootstrap, "deepseek", "flow", "1h").value.provider, "deepseek");
  assert.equal(store.query({ provider: "deepseek" }).some(r => r.key.poolScope.startsWith("pool:")), false);
  store.dispose();
});

test("seven named, escaped key parts; account identifier and route constrained", () => {
  const key = storeKey(ns(bootstrap, "America/New_York"), "openai", "ac:1", "pool:a|b", "now", "r:none");
  assert.equal(key.id.split("|").length, 7);
  assert.ok(key.id.includes("a%7Cb"));
  assert.equal(Object.isFrozen(key), true);
  for (const value of ["a@b", "a/b", "a b", "a\\b", ""]) {
    assert.throws(() => storeKey(ns(bootstrap), "openai", value, "pool:a", "now", "r:none"), TypeError);
  }
  assert.throws(() => storeKey(ns(reqBoot), "openai", "local", "usage", "48h", "d:none"));
});

test("reject missing, extra, and mistyped Header fields without replacing cached data", async () => {
  const { store, pending, send } = scenario();
  assert.equal((await send(reqBoot)).status, "accepted");
  for (const defect of [p => delete p.refreshPending, p => delete p.reasons,
    p => p.extra = true, p => p.inputRevisions.extra = 1, p => p.asOf = "2026-12-13T19:00:00-05:00",
    p => p.snapshotSeq = -1, p => p.refreshPending = 0]) {
    const request = store.request(reqBoot);
    await Promise.resolve();
    const rec = pending.shift();
    const wire = wirePacket(rec.path, { snapshotSeq: 2 });
    defect(wire);
    rec.resolve(wire);
    assert.equal((await request).reason, "schema");
  }
  assert.equal(store.stats().rejected.schema, 7);
  assert.equal(store.fence().snapshotSeq, 1);
  assert.equal(store.canonicalTz("UTC"), "Etc/UTC");
  store.dispose();
});

test("cache writes a microtask batch after complete bootstrap; coalesces matching requests", async () => {
  const { store, step } = scenario();
  let notified = [];
  store.subscribe("overview", () => true, entries => notified.push(entries));
  const first = store.request(reqBoot), second = store.request(reqBoot);
  assert.equal(second, first);
  assert.equal((await step(first)).status, "accepted");
  assert.equal(notified.length, 1);
  assert.ok(notified[0].some(item => item.key.provider === "google"));
  assert.ok(notified[0].some(item => item.key.provider === "all"));
  const a = item(store, bootstrap, "openai", "pool:primary", "now");
  assert.equal(a.value.models.length, 2);
  assert.equal(a.navigationId, "fixture-nav");
  assert.equal(item(store, bootstrap, "all", "usage", "today").value.exact, 900000);
  store.dispose();
});

test("a complete Anthropic envelope can contain partial accounts, then recover with a real zero", async () => {
  const { store, send } = scenario();
  await send(reqBoot);
  await send(scheme, { snapshotSeq: 2, dropPool: true });
  assert.equal(store.header(scheme).coverage, "complete");
  assert.equal(store.header(scheme).incompleteAccounts, true);
  await send(scheme, { snapshotSeq: 3, remainingPercent: 0 });
  assert.equal(store.header(scheme).incompleteAccounts, false);
  await send(scheme, { snapshotSeq: 2, dropPool: true });
  assert.equal(store.header(scheme).incompleteAccounts, false);
  assert.equal(store.header(bootstrap).incompleteAccounts, undefined);
  store.dispose();
});

test("a delayed other tab response lands in its own bucket despite A→B→A selection", async () => {
  const { store, pending, send } = scenario();
  await send(reqBoot);
  const old = store.request(scheme);
  await Promise.resolve();
  const claude = pending.shift();
  for (let i = 0; i < 3; ++i) store.bumpSelection("anthropic.slot");
  await send(observations, { snapshotSeq: 3 });
  assert.equal(claude.signal.aborted, false);
  claude.resolve(wirePacket(claude.path, { snapshotSeq: 2 }));
  assert.equal((await old).status, "accepted");
  assert.equal(store.selection("anthropic.slot"), 3);
  assert.deepEqual(store.query({ns: ns(scheme), poolScope: "usage"}).map(e => [e.key.accountKey, e.value.exact48h]),
    [["school", 222222], ["personal", 233333]]);
  assert.equal(item(store, observations, "google", "pool:primary", "now").value.groupName, "Fixture group");
  store.dispose();
});

test("forced request supersedes old response and scope/boot reject without clearing accepted generation", async () => {
  const { store, pending, send, step } = scenario();
  await send(reqBoot);
  const old = store.request(scheme);
  await Promise.resolve();
  const first = pending.shift();
  const fresh = store.request(scheme, { force: true });
  assert.equal(first.signal.aborted, true);
  await step(fresh, { snapshotSeq: 2 });
  assert.equal((await old).reason, "superseded");
  const delayed = store.request(observations);
  await Promise.resolve();
  const late = pending.shift();
  await send(scheme, { scopeEpoch: 2, snapshotSeq: 4 });
  late.resolve(wirePacket(late.path, { scopeEpoch: 1, snapshotSeq: 3 }));
  assert.equal((await delayed).reason, "epoch");
  const olderBoot = store.request(scheme);
  await Promise.resolve();
  const older = pending.shift();
  await send(reqBoot, { bootId: "B2", scopeEpoch: 0 });
  older.resolve(wirePacket(older.path, { scopeEpoch: 2, snapshotSeq: 5 }));
  assert.equal((await olderBoot).reason, "stale_boot");
  assert.equal(store.fence().bootId, "B2");
  assert.equal(store.query({ ns: ns(scheme) }).length, 0);
  assert.ok(item(store, bootstrap, "openai", "pool:primary", "now"));
  store.dispose();
});

test("stale bootstrap already in flight before newest accepted response cannot change boot", async () => {
  const { store, pending, send } = scenario();
  await send(reqBoot);
  const old = store.request(reqBoot);
  await Promise.resolve();
  const late = pending.shift();
  await send(observations, { snapshotSeq: 3 });
  late.resolve(wirePacket(late.path, { bootId: "B2" }));
  assert.equal((await old).reason, "stale_boot");
  assert.equal(store.fence().bootId, "B1");
  store.dispose();
});

test("T6: monotonic comparison is per seven-part key; partial packet, cross-route dominance, expanded flow", async () => {
  const { store, send } = scenario();
  await send(reqBoot);
  await send(snapshotOpenai, { snapshotSeq: 8, codex: 8 });
  await send(snapshotOverview, { snapshotSeq: 9, codex: 7 });
  assert.equal(item(store, snapshot, "openai", "pool:primary", "now").fence.snapshotSeq, 8);
  assert.equal(item(store, snapshot, "google", "pool:primary", "now").fence.snapshotSeq, 9);
  assert.ok(store.stats().rejected.revision_regress > 0);
  assert.equal((await send(snapshotOpenai, { snapshotSeq: 7 })).reason, "reorder");
  assert.equal((await send(snapshotOpenai, { snapshotSeq: 8, remainingPercent: 71 })).status, "accepted");
  assert.ok(store.stats().rejected.same_seq_mismatch > 0);
  const openai = item(store, bootstrap, "openai", "pool:primary", "now");
  assert.equal(store.latest(openai.key, [ns(bootstrap), ns(snapshot)]).fence.snapshotSeq, 8);
  await send(flow + "?range=6h&bucketSeconds=300", { snapshotSeq: 10, googleBucket: 60 });
  assert.equal(item(store, flow, "google", "flow", "6h").key.resetAtOrBucket, "b:300");
  assert.equal(item(store, flow, "google", "flow", "6h").value.bucketSeconds, 60);
  assert.equal(item(store, bootstrap, "google", "flow", "1h").value.bucketSeconds, 3600);
  assert.equal(item(store, bootstrap, "google", "flow", "1h").fence.snapshotSeq, 1);
  store.dispose();
});

test("T12: mandatory pool gap survives projection; epoch changes prevent a cross-generation Google join", async () => {
  const { store, send } = scenario();
  await send(reqBoot);
  await send(scheme, { dropPool: true, snapshotSeq: 2 });
  const account = item(store, scheme, "anthropic", "usage", "48h").value;
  assert.deepEqual(account.bottlenecks[0].applicablePoolKeys, ["primary", "weekly"]);
  assert.equal(account.bottlenecks[0].remainingPercent, null);
  assert.equal(account.bottlenecks[0].gap, "pool_unavailable");
  await send(observations, { scopeEpoch: 2, snapshotSeq: 3 });
  assert.equal(item(store, bootstrap, "google", "pool:primary", "now"), undefined);
  await send(reqBoot, { scopeEpoch: 2, snapshotSeq: 4 });
  const b = item(store, bootstrap, "google", "pool:primary", "now");
  const g = item(store, observations, "google", "pool:primary", "now");
  assert.equal(b.value.scopeKey, g.key.accountKey);
  assert.equal(b.value.poolKey, g.value.poolKey);
  assert.equal(b.fence.scopeEpoch, g.fence.scopeEpoch);
  assert.equal(g.value.windowSeconds, 18000);
  store.dispose();
});

test("the last reading belongs to the limit, whatever end the next packet names, and to its account", async () => {
  const { store, pending } = scenario();
  let snapshotSeq = 0;
  const deliver = async (path, change = () => {}) => {
    const request = store.request(path);
    await Promise.resolve();
    const { path: asked, resolve } = pending.shift(), packet = wirePacket(asked, { snapshotSeq: ++snapshotSeq });
    change(packet);
    resolve(packet);
    assert.equal((await request).status, "accepted");
  };
  const pool = () => item(store, bootstrap, "openai", "pool:primary", "now");
  await deliver(reqBoot);
  for (const resetAt of [null, stamp(anchor + 9 * hour)]) {
    await deliver(reqBoot, ({ views }) => {
      for (const row of Object.values(views).flatMap(view => view.balances)) if (row.provider === "openai") Object.assign(row,
        { resetAt, remainingPercent: null, usedPercent: null, remainingTokens: null, fullTokens: null, state: "conflict", reasons: ["conflict"] });
    });
    assert.equal(pool().value.models[0].remainingPercent, null);
    assert.equal(pool().historicalReading.value.models[0].remainingPercent, 68);
    assert.equal(pool().historicalReading.asOf, stamp(anchor - 2000));
  }
  // One failed look at the accounts. The service then names neither a balance nor the limit of a model family.
  const nothing = scopeKey => packet => {
    for (const account of packet.accounts) {
      if (scopeKey) account.scopeKey = scopeKey;
      for (const pool of account.pools) Object.assign(pool, { remainingPercent: null, state: "unverified" });
      for (const family of account.bottlenecks) Object.assign(family, { remainingPercent: null, limitingPoolKeys: [], gap: "pool_unavailable" });
    }
  };
  const account = () => item(store, scheme, "anthropic", "usage", "48h");
  await deliver(scheme);
  assert.equal(account().historicalReading, undefined);
  for (let i = 0; i < 2; i++) {
    await deliver(scheme, nothing());
    assert.equal(account().value.bottlenecks[0].remainingPercent, null);
    assert.equal(account().historicalReading.value.bottlenecks[0].remainingPercent, 68);
  }
  await deliver(scheme, nothing("someone-else"));
  assert.equal(account().historicalReading, undefined);
  store.dispose();
});

test("T12: expiry and three failures withdraw current balances, a fresh reading with null expiry restores them", async () => {
  const { store, advance, pending, send } = scenario();
  await send(reqBoot, { validUntil: stamp(anchor + 1000) });
  const entry = () => item(store, bootstrap, "openai", "pool:primary", "now");
  let expiryBatches = 0;
  store.subscribe("overview", [entry().key], () => expiryBatches++);
  advance(999);
  assert.equal(entry().value.remainingPercent, 68);
  advance(1);
  await Promise.resolve();
  assert.equal(expiryBatches, 1);
  assert.equal(entry().withdrawalReason, "expired");
  assert.equal(entry().value.remainingTokens, null);
  assert.equal(entry().historicalReading.value.models[0].remainingTokens, 111111);
  assert.equal(entry().historicalReading.asOf, stamp(anchor - 2000));
  assert.equal(item(store, bootstrap, "all", "usage", "today").value.exact, 900000);
  await send(reqBoot, { snapshotSeq: 2 });
  for (let i = 1; i <= 3; i++) {
    const failed = store.request(scheme);
    await Promise.resolve();
    pending.shift().reject(new Error("offline"));
    assert.equal((await failed).status, "failed");
    assert.equal(entry().withdrawalReason, i === 3 ? "disconnected" : undefined);
  }
  assert.equal(item(store, bootstrap, "openai", "hist:primary", "1d").value.points.length, 2);
  await send(reqBoot, { snapshotSeq: 3, validUntil: null });
  assert.equal(entry().withdrawalReason, undefined);
  assert.equal(entry().value.remainingPercent, 68);
  assert.equal((createGlanceShell(null).ring({ state: "withdrawn", remainingPercent: 68 })).includes("stroke-dasharray"), false);
  store.dispose();
});

test("headers and failures are isolated by route and view, including query-string lookups", async () => {
  const { store, pending, send } = scenario();
  const google = snapshot + "?scope=all&view=google";
  await send(reqBoot);
  await send(snapshotOverview, { snapshotSeq: 2 });
  await send(google, { snapshotSeq: 3, refreshPending: true });
  assert.equal(store.header(bootstrap).snapshotSeq, 1);
  assert.equal(store.header(snapshot).snapshotSeq, 2);
  assert.equal(store.header(snapshot, { view: "google" }).snapshotSeq, 3);
  assert.equal(store.header(google).refreshPending, true);
  assert.equal(store.header(snapshotOpenai), null);
  const failed = store.request(google);
  await Promise.resolve();
  pending.shift().reject(Object.assign(new Error("unavailable"), { status: 503 }));
  await failed;
  assert.equal(store.outcome(snapshot, { view: "google" }).status, "failed");
  assert.equal(store.outcome(google).status, "failed");
  assert.equal(store.outcome(snapshotOverview).status, "accepted");
  assert.equal(store.outcome(bootstrap).status, "accepted");
  store.dispose();
});

test("a missing endpoint interrupts the outage streak without withdrawing live balances", async () => {
  const { store, pending, send } = scenario();
  await send(reqBoot);
  for (const status of [503, 503, 404, 404, 404, 503, 503, 401]) {
    const response = store.request(scheme);
    await Promise.resolve();
    pending.shift().reject(Object.assign(new Error("HTTP"), { status }));
    assert.equal((await response).status, status === 404 ? "unavailable" : "failed");
    assert.equal(item(store, bootstrap, "openai", "pool:primary", "now").withdrawalReason,
      status === 401 ? "disconnected" : undefined);
  }
  store.dispose();
});

test("first same-generation live packet prunes restored old reset and day keys only in its scope", async () => {
  const values = new Map();
  const storage = { getItem: k => values.get(k), setItem: (k, v) => values.set(k, v) };
  const first = scenario({ storage });
  await first.send(reqBoot);
  await first.send(observations, { snapshotSeq: 2 });
  first.store.dispose();
  const { store, send } = scenario({ storage, navigationId: "reloaded" });
  const oldPool = item(store, bootstrap, "openai", "pool:primary", "now");
  const oldDay = item(store, bootstrap, "all", "usage", "today");
  const google = item(store, observations, "google", "pool:primary", "now");
  assert.equal(oldPool.key.resetAtOrBucket, "r:" + stamp(anchor + hour));
  assert.equal(oldPool.provenance, "persisted");
  await send(reqBoot, { at: anchor + day, snapshotSeq: 3 });
  assert.equal(store.peek(oldPool.key), null);
  assert.equal(store.peek(oldDay.key), null);
  assert.equal(store.peek(google.key).provenance, "persisted");
  assert.equal(item(store, bootstrap, "openai", "pool:primary", "now").key.resetAtOrBucket, "r:" + stamp(anchor + day + hour));
  await send(observations + "?from=later", { at: anchor + day, snapshotSeq: 4 });
  assert.equal(store.peek(google.key), null);
  assert.equal(item(store, observations, "google", "pool:primary", "now").provenance, "live");
  store.dispose();
});

test("initial prewarm performs bootstrap, then two dependent requests, before app bridge", async () => {
  const { store, pending } = scenario();
  let complete;
  const finish = new Promise(resolve => { complete = resolve; });
  let legacy = 0;
  const initial = store.request(bootstrap);
  store.schedulePrewarm({ legacy: () => legacy++, done: complete });
  await Promise.resolve();
  assert.deepEqual(pending.map(p => p.path.split("?")[0]), [bootstrap]);
  const startup = pending.shift();
  startup.resolve(wirePacket(startup.path));
  assert.equal((await initial).status, "accepted");
  await new Promise(resolve => setImmediate(resolve));
  assert.deepEqual(pending.map(p => p.path.split("?")[0]), [scheme, observations]);
  assert.equal(store.stats().inflight, 2);
  for (const target of pending.splice(0)) target.resolve(wirePacket(target.path));
  await finish;
  assert.equal(legacy, 1);
  assert.equal(store.stats().inflight, 0);
  store.dispose();
});

test("foreground Google can update while the unrelated legacy warmup is blocked", async () => {
  const { store, pending } = scenario();
  let release;
  const blocker = new Promise(resolve => { release = resolve; });
  store.schedulePrewarm({ legacy: () => blocker });
  await Promise.resolve();
  const boot = pending.shift();
  boot.resolve(wirePacket(boot.path));
  await new Promise(resolve => setImmediate(resolve));
  for (const d of pending.splice(0)) d.resolve(wirePacket(d.path));
  await new Promise(resolve => setImmediate(resolve));
  const refresh = store.revalidate("google", { reason: "switch" });
  await new Promise(resolve => setImmediate(resolve));
  assert.deepEqual(pending.map(item => item.path.split("?")[0]).sort(), [observations, snapshot].sort());
  for (const d of pending.splice(0)) d.resolve(wirePacket(d.path, { snapshotSeq: 2 }));
  await refresh;
  assert.equal(store.header(observations).snapshotSeq, 2);
  assert.equal(store.header(snapshot, { view: "google" }).snapshotSeq, 2);
  release();
  store.dispose();
});

test("a visible overview can catch up while detail prewarm is still in flight", async () => {
  const { store, pending } = scenario();
  let done;
  const complete = new Promise(resolve => { done = resolve; });
  let ready = 0, legacy = 0;
  store.schedulePrewarm({ overviewReady: () => ready++, legacy: () => legacy++, done });
  await Promise.resolve();
  const first = pending.shift();
  assert.equal(first.path.split("?")[0], bootstrap);
  assert.deepEqual(await store.revalidate("overview", { reason: "visible" }), []);
  first.resolve(wirePacket(first.path));
  await new Promise(resolve => setImmediate(resolve));
  const details = pending.splice(0);
  assert.deepEqual(details.map(p => p.path.split("?")[0]), [scheme, observations]);
  const wake = store.revalidate("overview", { reason: "visible" });
  const again = store.revalidate("overview", { reason: "visible" });
  await Promise.resolve();
  assert.deepEqual(pending.map(p => p.path.split("?")[0]), [bootstrap]);
  assert.equal(ready, 1);
  assert.equal(legacy, 0);
  assert.deepEqual(await store.revalidate("google", { reason: "background" }), []);
  const changed = pending.shift();
  changed.resolve(wirePacket(changed.path, { snapshotSeq: 2, remainingPercent: 55 }));
  for (const r of await Promise.all([wake, again])) assert.equal(r[0].status, "accepted");
  assert.equal(store.header(bootstrap).snapshotSeq, 2);
  for (const task of details) task.resolve(wirePacket(task.path));
  await complete;
  assert.equal(legacy, 1);
  assert.equal(store.header(bootstrap).snapshotSeq, 2);
  assert.equal(item(store, bootstrap, "openai", "pool:primary", "now").value.remainingPercent, 55);
  assert.equal(store.stats().inflight, 0);
  store.dispose();
});

test("the last look is written when the page is left, not while it is in use, and not again unless something changed", async () => {
  const writes = [];
  const { store, send, advance } = scenario({storage:{getItem:()=>null, setItem:(k,v)=>writes.push(JSON.parse(v))}});
  await send(reqBoot);
  const first = item(store, bootstrap, "openai", "usage", "today");
  advance(60000);
  await send(reqBoot);
  advance(60000);
  const second = item(store, bootstrap, "openai", "usage", "today");
  assert.ok(second.requestSeq > first.requestSeq && second.receivedAt > first.receivedAt);
  assert.equal(writes.length, 0, "an open page keeps its packets in memory");
  store.save();
  assert.equal(writes.length, 1);
  await send(reqBoot);
  store.query();
  store.save();
  assert.equal(writes.length, 1, "neither the same packet again nor reading it is a change");
  await send(reqBoot, { refreshPending:true, refreshState:"refreshing" });
  store.save();
  assert.equal(writes.length, 2);
  assert.ok(writes[1].packets.every(packet => packet.refreshPending));
  await send(reqBoot, { scopeEpoch:2 });
  store.save();
  assert.equal(writes.length, 3);
  assert.ok(writes[2].packets.every(packet => packet.fence.scopeEpoch === 2));
  store.dispose();
  assert.equal(writes.length, 3);
});

// What a page gets back from one text that an earlier page left behind.
const reopened = text => scenario({ storage: { getItem: () => text, setItem() {} }, navigationId: "reopened" }).store;
const contents = store => new Map(store.query().map(entry => [entry.key.id, entry]));

test("a reopened page has every row of every packet exactly as it was", async () => {
  let text;
  const { store, send } = scenario({ storage: { getItem: () => null, setItem: (k, v) => { text = v; } } });
  await send(reqBoot, { googleBucket: 60 });
  await send(scheme, { snapshotSeq: 2 });
  await send(observations, { snapshotSeq: 3 });
  store.save();
  const before = contents(store), next = reopened(text), after = contents(next);
  assert.deepEqual([...after.keys()].sort(), [...before.keys()].sort());
  for (const [id, was] of before) {
    const { receivedAt, requestSeq, provenance, ...entry } = after.get(id);
    assert.equal(provenance, "persisted");
    for (const [field, value] of Object.entries(entry)) assert.deepEqual(value, was[field], id + " " + field);
  }
  assert.deepEqual(next.fence(), store.fence());
  next.dispose();
  store.dispose();
});

test("a storage that is too small keeps the numbers and leaves out charts", async () => {
  const texts = [];
  const { store, pending, send } = scenario({ storage: { getItem: () => null, setItem(k, v) {
    texts.push(v);
    if (v.length > 200 * 1024) throw new Error("QuotaExceededError");
  } } });
  await send(scheme);
  const request = store.request(reqBoot);
  await Promise.resolve();
  const packet = wirePacket(reqBoot, { snapshotSeq: 2 });
  const history = packet.views.overview.quotaHistory;
  // Readings that no packing makes smaller, and one series that is larger than the whole storage.
  let random = 7;
  const digits = n => Array.from({ length: n }, () => (random = random * 48271 % 2147483647) % 10).join("");
  history[0].points = Array.from({ length: 4000 }, () => ({ at: digits(24), usedPercent: 1, resetAt: digits(24), gap: null }));
  history[1].points = Array.from({ length: 10500 }, () => ({ at: digits(24), usedPercent: 1, resetAt: digits(24), gap: null }));
  pending.shift().resolve(packet);
  assert.equal((await request).status, "accepted");
  store.save();
  assert.equal(texts.length, 2);
  assert.ok(texts[0].length <= 512 * 1024, "never more than the limit");
  const [full, numbers] = texts.map(reopened), all = contents(store);
  const chart = entry => entry.key.poolScope.startsWith("hist:");
  const lost = store => [...all.values()].filter(entry => !store.peek(entry.key));
  assert.deepEqual(lost(full).map(entry => entry.key.provider), [history[1].provider], "one chart had no room");
  assert.deepEqual(lost(numbers).map(entry => entry.key.id).sort(),
    [...all.values()].filter(chart).map(entry => entry.key.id).sort(), "numbers of every source, no chart");
  for (const other of [full, numbers, store]) other.dispose();
});

test("a tab that saw less does not write over what a later one left", async () => {
  let text = null;
  const storage = { getItem: () => text, setItem: (k, v) => { text = v; } };
  const seen = () => { const { fence } = JSON.parse(text); return [fence.scopeEpoch, fence.snapshotSeq]; };
  const old = scenario({ storage }), current = scenario({ storage });
  await old.send(reqBoot, { snapshotSeq: 4 });
  await current.send(reqBoot, { snapshotSeq: 5 });
  current.store.save();
  old.store.dispose();
  assert.deepEqual(seen(), [1, 5]);
  await current.send(reqBoot, { snapshotSeq: 9, scopeEpoch: 2 });
  current.store.dispose();
  assert.deepEqual(seen(), [2, 9]);
  const later = scenario({ storage });
  await later.send(reqBoot, { bootId: "B2" });
  later.store.dispose();
  assert.equal(JSON.parse(text).fence.bootId, "B2", "another run of the service has its own count");
});

// The service can restart while a page is open. Its empty first overview
// still has a grid, but no measured counts to replace the previous ones.
async function blankOverview(tab, seq = 1) {
  const packet = wirePacket(reqBoot, { bootId: "B2", snapshotSeq: seq, at: anchor + (seq + 7) * 60000,
    coverage: "unavailable", refreshPending: true, refreshState: "refreshing" });
  for (const panel of Object.values(packet.views)) {
    panel.balances = panel.models48h = panel.quotaHistory = panel.tokenFlow = [];
    for (const p of panel.usage) {
      p.exact = p.openaiEstimatedDelta = null;
      for (const part of p.parts) part.exact = part.nativeExact = part.t3Unique = null;
    }
  }
  const answer = tab.store.request(reqBoot);
  await Promise.resolve();
  tab.pending.shift().resolve(packet);
  assert.equal((await answer).status, "accepted");
}

test("an empty first reply after a restart leaves the complete copy as it was", async () => {
  let text = null, writes = 0;
  const storage = { getItem: () => text, setItem(_, value) { ++writes; text = value; } };
  const first = scenario({ storage });
  await first.send(reqBoot);
  await first.send(scheme, { snapshotSeq: 2 });
  await first.send(observations, { snapshotSeq: 3 });
  first.store.dispose();
  const whole = text, tab = scenario({ storage });
  await tab.send(reqBoot, { snapshotSeq: 4, at: anchor + 60000 });
  await blankOverview(tab);
  tab.store.save();
  tab.store.dispose();
  assert.equal(writes, 1);
  assert.equal(text, whole);
});

test("selecting the 1-day chart before a blank restart leaves the complete copy as it was", async () => {
  let text = null, writes = 0;
  const storage = { getItem: () => text, setItem(_, value) { ++writes; text = value; } };
  const first = scenario({ storage });
  await first.send(reqBoot);
  await first.send(scheme, { snapshotSeq: 2 });
  await first.send(observations, { snapshotSeq: 3 });
  first.store.dispose();
  const whole = text, tab = scenario({ storage });
  await tab.send(reqBoot, { snapshotSeq: 4, at: anchor + 60000 });
  const dayPacket = wirePacket(history + "?days=1&view=overview&tz=UTC", { snapshotSeq: 5, at: anchor + 60000 });
  tab.store.retainDay("Etc/UTC", dayPacket.quotaHistory, new Map(), () => false, () => undefined, dayPacket, false);
  await blankOverview(tab);
  tab.store.save();
  tab.store.dispose();
  assert.equal(writes, 1);
  assert.equal(text, whole);
});

for (const complete of [false, true]) test("a day read before the first overview" + (complete ? ", then a complete one," : "")
    + " leaves the complete copy as it was through a blank restart", async () => {
  let text = null, writes = 0;
  const storage = { getItem: () => text, setItem(_, value) { ++writes; text = value; } };
  const first = scenario({ storage });
  await first.send(reqBoot);
  await first.send(scheme, { snapshotSeq: 2 });
  await first.send(observations, { snapshotSeq: 3 });
  first.store.dispose();
  const whole = text, tab = scenario({ storage });
  const day = wirePacket(history + "?days=1&view=overview&tz=UTC", { snapshotSeq: 4, at: anchor + 60000 });
  tab.store.retainDay("Etc/UTC", day.quotaHistory, new Map(), () => false, () => undefined, day, false);
  if (complete) await tab.send(reqBoot, { snapshotSeq: 5, at: anchor + 60000 });
  await blankOverview(tab);
  tab.store.save();
  tab.store.dispose();
  assert.equal(writes, 1);
  assert.equal(text, whole);
});

test("B9: null validUntil keeps live pool and bottleneck balances instead of withdrawing with no_valid_until", async () => {
  const { store, send } = scenario();
  await send(reqBoot, { snapshotSeq: 1, validUntil: null });
  await send(scheme, { snapshotSeq: 2, validUntil: null });
  const pool = item(store, bootstrap, "openai", "pool:primary", "now");
  assert.equal(pool.withdrawalReason, undefined);
  assert.equal(pool.value.remainingPercent, 68);
  const claudeUsage = item(store, scheme, "anthropic", "usage", "48h");
  assert.equal(claudeUsage.withdrawalReason, undefined);
  assert.equal(claudeUsage.value.bottlenecks[0].remainingPercent, 68);
  store.dispose();
});

test("a blank new boot cannot give an old tab priority over the last reading of the previous boot", async () => {
  let text = null, writes = 0;
  const storage = { getItem: () => text, setItem(_, value) { ++writes; text = value; } };
  const old = scenario({ storage }), fresh = scenario({ storage });
  await old.send(reqBoot, { snapshotSeq: 4 });
  await fresh.send(reqBoot, { snapshotSeq: 5, at: anchor + 60000 });
  fresh.store.dispose();
  await blankOverview(old);
  old.store.dispose();
  assert.equal(writes, 1);
  assert.equal(JSON.parse(text).fence.snapshotSeq, 5);
});

// Whichever tab closes first, and whatever run of the service it has seen: the later overview stays, whole.
for (const [name, first, second] of [
  ["one run of the service", { snapshotSeq: 9 }, { snapshotSeq: 10, at: anchor + 60000 }],
  ["two runs", { bootId: "B7", snapshotSeq: 90 }, { bootId: "B8", snapshotSeq: 1, at: anchor + 60000 }],
]) for (const olderFirst of [true, false]) test(`the later of two overviews of ${name} stays when the ${olderFirst ? "older" : "later"} tab closes first`, async () => {
  let text = null;
  const storage = { getItem: () => text, setItem(_, value) { text = value; } };
  const older = scenario({ storage }), later = scenario({ storage });
  await older.send(reqBoot, first);
  await later.send(reqBoot, second);
  // What a tab reads of one supplier afterwards makes its overview no later.
  await older.send(observations, { ...first, snapshotSeq: first.snapshotSeq + 5, at: anchor + 2 * 60000 });
  for (const tab of olderFirst ? [older, later] : [later, older]) {
    tab.advance(2 * 60000);
    tab.store.dispose();
  }
  const { overviewAt, fence } = JSON.parse(text);
  assert.deepEqual([overviewAt, fence.bootId, fence.snapshotSeq], [anchor + 60000, second.bootId ?? "B1", second.snapshotSeq]);
});

test("a tab that saw only an empty restart does not hold back what the next start has read", async () => {
  let text = null;
  const storage = { getItem: () => text, setItem(_, value) { text = value; } };
  const old = scenario({ storage }), fresh = scenario({ storage });
  await old.send(reqBoot, { snapshotSeq: 4 });
  await blankOverview(old);
  old.store.dispose();
  assert.equal(text, null);
  await fresh.send(reqBoot, { bootId: "B3", at: anchor + 10 * 60000 });
  fresh.store.dispose();
  assert.equal(JSON.parse(text).fence.bootId, "B3");
});

test("a copy of the version before is dated by its saving, and one from a clock since set back does not stay", async () => {
  let text = null;
  const storage = { getItem: () => text, setItem(_, value) { text = value; } };
  const make = async at => { const tab = scenario({ storage }); await tab.send(reqBoot, { bootId: "B" + at, at }); return tab; };
  (await make(anchor)).store.dispose();
  const older = await make(anchor - 60000), later = await make(anchor + 60000);
  text = text.replace(/"overviewAt":\d+,/, "");
  const before = text;
  older.store.dispose();
  assert.equal(text, before);
  later.store.dispose();
  assert.equal(JSON.parse(text).overviewAt, anchor + 60000);
  text = text.replace(/"overviewAt":\d+/, '"overviewAt":' + (anchor + 5 * hour));
  (await make(anchor + 120000)).store.dispose();
  assert.equal(JSON.parse(text).overviewAt, anchor + 120000);
});

test("a newer reading after the clock is set back by less than an hour replaces the saved copy", async () => {
  let text = null, clock = Date.parse("2026-12-21T12:00:00Z");
  const storage = { getItem: () => text, setItem(_, value) { text = value; } };
  const receive = async (snapshotSeq, exact) => {
    const tab = scenario({ storage, now: () => clock });
    const packet = wirePacket(reqBoot, { snapshotSeq, at: clock });
    for (const row of packet.views.overview.usage) row.exact = exact;
    const answer = tab.store.request(reqBoot);
    await Promise.resolve();
    tab.pending.shift().resolve(packet);
    assert.equal((await answer).status, "accepted");
    tab.store.dispose();
  };
  await receive(1, 400);
  clock -= 30 * 60000;
  await receive(2, 800);
  const restored = scenario({ storage, now: () => clock, navigationId: "reopened" }).store;
  assert.equal(JSON.parse(text).overviewAt, clock);
  assert.equal(item(restored, bootstrap, "all", "usage", "today").value.exact, 800);
  restored.dispose();
});

test("a text that was cut off, is of an older format or belongs to nobody starts an empty page", async () => {
  let text;
  const { store, send } = scenario({ storage: { getItem: () => null, setItem: (k, v) => { text = v; } } });
  await send(reqBoot);
  store.save();
  const saved = JSON.parse(text);
  for (const broken of [text.slice(0, -40), JSON.stringify({ ...saved, v: 1 }), JSON.stringify({ ...saved, fence: null }),
    JSON.stringify({ ...saved, fence: { ...saved.fence, bootId: "B0" } }), text.padEnd(512 * 1024 + 1)]) {
    const next = reopened(broken);
    assert.equal(next.stats().entries, 0);
    assert.equal(next.fence(), null);
    next.dispose();
  }
  store.dispose();
});

test("legacy per-range keys, LRU cap, persisted provenance and restart clearing", async () => {
  const values = new Map();
  const storage = { getItem: k => values.get(k), setItem: (k, v) => values.set(k, v) };
  const { store, send } = scenario({ storage });
  const key = i => storeKey(ns("/legacy", "-"), "openai", "local", "legacy:historySeries", "1h", "req:" + i);
  store.put(key(0), { version: 1 }, { receivedAt: anchor });
  assert.equal(store.put(key(0), { version: 0 }, { receivedAt: anchor - 100 }).reason, "superseded");
  for (let i = 1; i < 270; i++) store.put(key(i), { version: i });
  assert.equal(store.stats().entries, 256);
  assert.equal(store.peek(key(0)), null);
  await send(reqBoot);
  assert.equal(store.peek(key(269)).value.version, 269);
  await send(scheme, { snapshotSeq: 2, scopeEpoch: 2 });
  assert.equal(store.peek(key(269)).value.version, 269);
  await send(reqBoot, { snapshotSeq: 3, scopeEpoch: 2 });
  store.dispose();
  const next = scenario({ storage, navigationId: "other-nav" });
  assert.equal(item(next.store, bootstrap, "openai", "pool:primary", "now").provenance, "persisted");
  assert.equal(next.store.fence().bootId, "B1");
  // Only the bootstrap handshake takes over a persisted generation.
  assert.equal((await next.send(scheme, { bootId: "B2" })).reason, "stale_boot");
  assert.equal((await next.send(reqBoot, { bootId: "B2" })).status, "accepted");
  assert.equal(item(next.store, bootstrap, "openai", "pool:primary", "now").navigationId, "other-nav");
  assert.ok(next.store.stats().bytes <= 4 * 1024 * 1024);
  next.store.dispose();
});

test("a carried overview restores only dated ledger aggregates and day lines from another generation", async () => {
  let text;
  const { store, send } = scenario({ storage: { getItem: () => null, setItem: (k, v) => { text = v; } } });
  await send(reqBoot);
  await send(scheme, { snapshotSeq: 2 });
  await send(observations, { snapshotSeq: 3 });
  store.dispose();
  const saved = JSON.parse(text);
  saved.fence.scopeEpoch++;
  for (const packet of saved.packets) packet.carriedDay = true;
  const next = reopened(JSON.stringify(saved));
  const restored = next.query();
  assert.ok(restored.every(({ key }) => key.route === bootstrap && !key.poolScope.startsWith("pool:")));
  for (const scope of ["usage", "models", "flow", "hist:primary"]) {
    const entry = restored.find(({ key }) => key.poolScope === scope);
    assert.equal(entry?.asOf, stamp(anchor), scope);
    assert.equal(entry.fence.scopeEpoch, 1);
    assert.equal(entry.fence.inputRevisions.codex, 1);
  }
  assert.equal(next.fence().scopeEpoch, 2);
  assert.equal(next.header(bootstrap), null);
  next.dispose();
});

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  let failed = 0;
  for (const [name, check] of cases) {
    try { await check(); console.log("PASS " + name); }
    catch (error) { failed++; console.error("FAIL " + name, error); }
  }
  console.log("RESULT total=" + cases.length + " passed=" + (cases.length - failed) + " failed=" + failed);
  process.exitCode = failed ? 1 : 0;
}
