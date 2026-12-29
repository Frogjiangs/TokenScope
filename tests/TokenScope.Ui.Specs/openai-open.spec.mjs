// The OpenAI page as it is opened, in a real browser with a stand-in service: every panel has something to read within
// 0.3 s, from the last look and with its time, also when the service answers late, not at all, or for another account.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import { mkdtemp, readFile } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import path from "node:path";
import { after, before, test } from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";
import { wirePacket } from "./supplier-store.spec.mjs";

const web = fileURLToPath(new URL("../../src/TokenScope.App/wwwroot/", import.meta.url));
const mime = { ".js": "text/javascript", ".html": "text/html", ".css": "text/css", ".svg": "image/svg+xml" };
const minute = 60000, hour = 60 * minute, token = "fixture";
// What the service says: how long it takes, which account is signed in, how much was used, and what fails.
const service = { wait: 20, account: "acct-a", used: 40, tokens: 1000, fails: null, asked: [], packets: 0, shift: 0, scale: 1 };
const at = (ms = 0) => new Date(Date.now() + service.shift + ms).toISOString();
// What Codex used, by period: counted exactly, and what could only be estimated.
const spent = { today: [12345678, 1234567], yesterday: [23456789, 0], "7d": [345678901, 2345678], "30d": [1234567890, 34567890],
  all: [4567890123, 456789012], "48h": [34567891, 1234567] };
const counts = () => Object.entries(spent).map(([period, pair]) => [period, ...pair.map(n => n * service.scale)]);
function withCounts(packet) {
  for (const view of ["overview", "openai"]) for (const row of packet.views?.[view].usage ?? []) {
    const [, exact, estimated] = counts().find(([period]) => period === row.period), part = row.parts.find(one => one.provider === "openai");
    row.exact += exact - part.exact;
    Object.assign(part, { exact, nativeExact: exact });
    row.openaiEstimatedDelta = estimated;
  }
  return packet;
}
const rows = (count, step, row) => Array.from({ length: count }, (_, i) => row(at((i + 1 - count) * step), i));

function answer(route, query) {
  const { account, used, tokens } = service;
  const window = { windowName: "primary", windowMinutes: 10080, usedPercent: used, observedAt: at(-2000), fetchedAt: at(-2000), resetsAt: at(50 * hour),
    source: "codex_app_server_v2", accountKey: account, accountKeySource: account ? "codex_account_id" : "none", planType: "pro", limitId: "codex" };
  const session = { sessionId: "11111111-2222-3333-4444-555555555555", displayTitle: "整理账目", titleProvenance: "codex_session_index", sourceScope: "active",
    sessionKind: "root", taskVisibility: "user_task", lastEventAt: at(-minute), exactDeltaTokens: tokens };
  if (route.startsWith("overview/") || ["claude/scheme-b", "t3/antigravity/observations"].includes(route)) {
    // As the service does: the packets of one start go on counting, and each names the zone it was asked for.
    const tz = new URLSearchParams(query).get("tz");
    try {
      const packet = withCounts(wirePacket("/api/v1/" + route + query, { at: Date.now() + service.shift, snapshotSeq: ++service.packets }));
      return packet.tz && tz && tz !== "UTC" ? { ...packet, tz } : packet;
    } catch { return null; }
  }
  switch (route) {
    case "settings": return { theme: "graphite", sessionTitleDisplayMode: "official", hiddenCards: [], cardOrder: [], layoutProfiles: service.layoutProfiles };
    case "live": case "live/foreground-refresh": return { generatedAt: at(), activeSessions: [session], diagnostics: [], codex: { activeSessionCount: 1, indexedSessions: 5, childSessionCount: 2,
      activeChildSessionCount: 0, quotaSeverity: "normal", quotaAssessment: { windows: [window], primary: window, lead: window, sources: [window.source], hasFresh: true } } };
    case "processes": return { observedAt: at(), samplingComplete: true, totalWorkingSetBytes: 2 ** 30, totalPrivateMemoryBytes: 2 ** 29, totalCpuPercent: 1, rootProcessCount: 1, descendantProcessCount: 0, processes: [] };
    case "usage/summary": return { generatedAt: at(), timeZone: "UTC", rolling48HoursExact: { reportedTotalTokens: spent["48h"][0] * service.scale },
      periods: counts().map(([period, exact, estimated]) => ({ key: period === "all" ? "lifetime" : period, exact: { reportedTotalTokens: exact },
        estimated: { reportedTotalTokens: estimated }, inclusive: { reportedTotalTokens: exact + estimated } })),
      recentLedger: { scope: "local_all_accounts", from: at(-24 * hour), to: at(), todayFrom: at().slice(0, 11) + "00:00:00.000Z", todaySubagentTokens: 2345678, models: [] } };
    case "usage/capacity": return { generatedAt: at(), rolling48HoursExact: { reportedTotalTokens: tokens } };
    case "sessions/page": return { items: [session], offset: 0, limit: 50, total: 1, generatedAt: at() };
    case "history/series": return { windowStart: at(-hour), windowEnd: at(), bucketMinutes: 1, points: rows(30, minute, bucketStart => ({ bucketStart, totalTokens: tokens, hasSamples: true, coverageState: "exact" })) };
    case "quota/history": return { windowStart: at(-24 * hour), windowEnd: at(), resetEvents: [], localBoundaries: [], points: rows(1400, minute, (observedAt, i) => ["primary", "secondary"].map(windowName =>
      ({ observedAt, windowName, usedPercent: used, remainingPercent: 100 - used, resetsAt: at(50 * hour).slice(0, 14) + "00:00Z", source: "codex_app_server_v2", provenance: "official", seriesKey: "series-" + account, breakBefore: false }))).flat() };
    case "speed": return { generatedAt: at(), bucketSeconds: 300, indexing: false, latest: { observedAt: at(-minute), model: "gpt-6.3-astra", outputTokens: tokens, activeSeconds: 10, tokensPerSecond: tokens / 10 },
      points: rows(200, 5 * minute, bucketStart => ({ bucketStart, outputTokens: tokens, activeSeconds: 10, tokensPerSecond: tokens / 10, samples: 3 })) };
    case "analytics/token-flow": return { windowStart: at(-5 * minute), windowEnd: at(), bucketSeconds: 5, requestedBucketSeconds: 5, coverage: { coveragePercent: 100, observedSampleCount: 60 },
      series: [{ key: "all", label: "全部", totalTokens: tokens * 60, points: rows(60, 5000, bucketStart => ({ bucketStart, bucketSeconds: 5, totalTokens: tokens, hasSamples: true, timeCoverageState: "exact" })) }] };
    case "analytics/runway": return { generatedAt: at(), tokenBurn: [1, 5, 15, 30, 60].map(windowMinutes => ({ windowMinutes, state: "known", totalTokens: tokens * windowMinutes, tokensPerMinute: tokens, provenance: "exact" })),
      quota: { observedAt: at(-2000), resetsAt: at(50 * hour), sampleCount: 40, modes: [{ mode: "recent", sourceMetric: "officialTrend60m", horizonMinutes: 60, burnPercentPerHour: used / 10, sampleCount: 9 }] },
      context: { sessionId: new URLSearchParams(query).get("sessionId"), sampleCount: 4, pairCount: 6, coverageMinutes: 9, interval: { method: "observed_range" }, contextWindow: 272000, currentContextTokens: tokens,
        latest: { observedAt: at(-minute), contextTokens: tokens, contextWindow: 272000, remainingTokens: 272000 - tokens }, detail: "按最近读数", reasonCode: "" } };
  }
  return null;
}

const story = (name, work) => test(name, { timeout: 90000 }, work);
let server, chrome, tab, origin;
before(async () => {
  const step = (name, work) => Promise.race([work, delay(60000, null, { ref: false }).then(() => { throw new Error("Starting the browser took too long: " + name); })]);
  server = createServer(async (request, response) => {
    const url = new URL(request.url, "http://localhost");
    if (!url.pathname.startsWith("/api/")) {
      const file = path.join(web, url.pathname === "/" ? "index.html" : url.pathname);
      const body = await readFile(file).catch(() => null);
      return response.writeHead(body ? 200 : 404, { "Content-Type": (mime[path.extname(file)] ?? "text/plain") + "; charset=utf-8" }).end(body ?? "");
    }
    const route = url.pathname.slice("/api/v1/".length);
    if (route === "events") return response.writeHead(200, { "Content-Type": "text/event-stream" }).write(":\n\n");
    service.asked.push(route + (url.searchParams.has("sessionId") ? "?session" : ""));
    const body = service.fails?.(route) ? null : answer(route, url.search);
    // The overview and the settings are quick. The complaint is about what comes after them.
    await delay(route.startsWith("overview/") || route === "settings" ? 5 : service.wait);
    response.writeHead(body ? 200 : 503, { "Content-Type": "application/json", "Cache-Control": "no-store" }).end(JSON.stringify(body ?? {}));
  });
  await new Promise(done => server.listen(0, "127.0.0.1", done));
  origin = "http://127.0.0.1:" + server.address().port;
  const exe = [process.env.CHROME_PATH, path.join(process.env.ProgramFiles || "", "Google/Chrome/Application/chrome.exe")].find(one => one && existsSync(one));
  assert.ok(exe, "Set CHROME_PATH");
  const profile = await mkdtemp(path.join(tmpdir(), "tokenscope-openai-open-"));
  chrome = spawn(exe, ["--headless=new", "--remote-debugging-port=0", "--no-first-run", "--disable-extensions", "--disable-sync", "--disable-background-networking", "--disable-component-update",
    "--proxy-server=http://127.0.0.1:1", "--window-size=1440,970", "--lang=zh-CN", "--user-data-dir=" + profile, "about:blank"], { windowsHide: true, stdio: "ignore" });
  let port;
  for (let i = 0; !port && i < 600; i++) { await delay(50); port = (await readFile(path.join(profile, "DevToolsActivePort"), "utf8").catch(() => "")).split("\n")[0]; }
  assert.ok(port, "The browser did not start");
  const page = await step("list", fetch(`http://127.0.0.1:${port}/json/list`).then(reply => reply.json()).then(list => list.find(one => one.type === "page")));
  const socket = new WebSocket(page.webSocketDebuggerUrl), waiting = new Map();
  await new Promise((done, fail) => { socket.addEventListener("open", done, { once: true }); socket.addEventListener("error", () => fail(new Error("no connection to the browser")), { once: true }); });
  socket.addEventListener("message", ({ data }) => { const reply = JSON.parse(data); waiting.get(reply.id)?.(reply); waiting.delete(reply.id); });
  let id = 0;
  tab = (method, params = {}) => new Promise((done, fail) => {
    const late = setTimeout(() => fail(new Error("The browser does not answer " + method + " " + (params.expression ?? "").slice(0, 120))), 30000);
    waiting.set(++id, reply => { clearTimeout(late); if (reply.error) fail(new Error(reply.error.message)); else done(reply.result); });
    socket.send(JSON.stringify({ id, method, params }));
  });
  await tab("Page.enable");
  await tab("Emulation.setTimezoneOverride", { timezoneId: "UTC" });
  await turn(0);
});
after(() => { chrome?.kill(); server?.close(); server?.closeAllConnections(); });

const run = async (work, ...values) => {
  const { result, exceptionDetails } = await tab("Runtime.evaluate", { expression: `(${work})(${values.map(value => JSON.stringify(value)).join(",")})`, awaitPromise: true, returnByValue: true });
  assert.ok(!exceptionDetails, exceptionDetails?.exception?.description);
  return result.value;
};
// The clock of the page and of the service goes ahead of the real one by so much.
let clockScript = null;
async function turn(shift) {
  service.shift = shift;
  if (clockScript) await tab("Page.removeScriptToEvaluateOnNewDocument", { identifier: clockScript });
  ({ identifier: clockScript } = await tab("Page.addScriptToEvaluateOnNewDocument", { source: `{ const Real = Date; let shift = ${shift};
    window.turnClock = ms => { shift = ms; };
    window.Date = class extends Real { constructor(...at) { super(...(at.length ? at : [Real.now() + shift])); } static now() { return Real.now() + shift; } }; }` }));
  await run(shift => window.turnClock?.(shift), shift);
}
// By the clock, not by a number of rounds: 50 ms last 62 on Windows and 50 on Linux, and the slow service below needs 24 s.
const until = async (check, name) => {
  const end = performance.now() + 35_000;
  do { if (await check()) return; await delay(50); } while (performance.now() < end);
  assert.fail("Not reached: " + name);
};
async function visit() {
  service.asked.length = 0;
  const last = await run(() => performance.timeOrigin);
  await tab("Page.navigate", { url: `${origin}/?look=${Date.now()}#token=${token}` });
  await until(() => run(last => performance.timeOrigin !== last && document.querySelector("#app-shell")?.hidden === false && document.body.dataset.providerView === "overview", last), "the overview");
}
// The page as it reads some time after the click, without a scroll.
const click = wait => run(async wait => {
  document.querySelector("#provider-switch [data-provider=openai]").click();
  await new Promise(done => setTimeout(done, wait));
  return window.panels();
}, wait);
const look = () => run(() => window.panels());
const install = () => run(() => {
  const text = selector => document.querySelector(selector)?.innerText.replace(/\s+/g, " ").trim() ?? "";
  window.panels = () => ({
    quota: text("#quota-history-badge"), quotaCurve: document.querySelector(".quota-history-line").getAttribute("d") ?? "",
    processes: text("#process-source-badge"), memory: text("#process-memory"), sessions: text("#session-page-summary"), rows: text("#sessions tbody"),
    speed: text("#speed-badge"), tokensPerSecond: text("#speed-value"), flow: text("#advanced-flow-badge"), flowCurve: document.querySelector("#advanced-flow-paths").innerHTML.trim(),
    context: text("#runway-context-reading"), burn: text("#runway-badge"), windows: text("#advanced-burn-windows"), rates: text("#quota-rate-evidence"),
    scrolled: scrollY, moving: document.getAnimations().filter(one => one.effect?.getTiming().iterations === Infinity && one.effect.pseudoElement).length,
  });
});
const blank = /正在读取|等待读取|读取中|等待精确|正在索引|^未知$|^$/;
function filled(page) {
  for (const [name, text] of Object.entries(page)) if (!["scrolled", "moving", "quota", "processes", "speed", "flow", "burn"].includes(name)) assert.doesNotMatch(String(text), blank, name + ": " + text);
}
const badges = page => ["quota", "speed", "flow", "burn"].map(name => page[name]);

story("the first opening asks for every panel without a scroll, the ones on top first", async () => {
  await visit(); await install();
  await click(0);
  await until(async () => { try { filled(await look()); return true; } catch { return false; } }, "all panels");
  const page = await look(), first = name => service.asked.indexOf(name);
  assert.equal(page.scrolled, 0);
  for (const text of badges(page)) assert.doesNotMatch(text, /上次/);
  for (const top of ["usage/summary", "quota/history", "history/series"]) for (const below of ["sessions/page", "analytics/token-flow", "analytics/runway"])
    assert.ok(first(top) >= 0 && first(top) < first(below), top + " before " + below + ": " + service.asked);
});

story("opened again while the service takes four seconds, every panel has its last numbers within 0.3 s and says so", async () => {
  Object.assign(service, { wait: 4000, used: 41, tokens: 2000 });
  await visit(); await install();
  const page = await click(300);
  filled(page);
  assert.equal(page.scrolled, 0);
  assert.equal(page.tokensPerSecond, "100");
  assert.match(page.rows, /整理账目/);
  for (const text of [...badges(page), page.processes, page.sessions, page.context]) assert.match(text, /^上次 \d{1,2}:\d\d:\d\d/, JSON.stringify(page, null, 1));
  assert.equal(page.moving, 0, "Nothing sweeps while the page waits.");
  await until(async () => { const now = await look(); return now.tokensPerSecond === "200" && ![...badges(now), now.sessions, now.context].some(text => /上次/.test(text)); }, "the new answers");
});

story("a service that fails leaves the numbers, with the reason", async () => {
  Object.assign(service, { wait: 20, fails: route => !route.startsWith("overview/") && route !== "settings" });
  await visit(); await install();
  await click(300);
  await until(async () => badges(await look()).every(text => /失败/.test(text)), "the failures");
  const page = await look();
  filled(page);
  assert.equal(page.tokensPerSecond, "200");
  assert.match(page.context, /失败.*保留该会话上次读数/);
  assert.match(await run(() => document.querySelector("#advanced-flow-meta").textContent + document.querySelector("#speed-meta").textContent), /503[\s\S]*503/);
  service.fails = null;
});

story("the quota curve of the account before goes as soon as another one is read; an unnamed one is being confirmed", async () => {
  const slow = route => ["quota/history", "analytics/runway"].includes(route);
  await visit(); await install(); await click(0);
  await until(async () => !badges(await look()).some(text => /上次/.test(text)), "account A");
  Object.assign(service, { account: null, wait: 20, fails: slow });
  await visit(); await install(); await click(300);
  await until(async () => /正在确认账户/.test((await look()).quota), "no name");
  assert.ok((await look()).quotaCurve);
  Object.assign(service, { account: "acct-b", used: 90 });
  await visit(); await install(); await click(300);
  await until(async () => !(await look()).quotaCurve, "the curve of A has gone");
  const page = await look();
  assert.doesNotMatch(page.rates, /4\.10/, "nor its rate");
  assert.match(page.windows, /60 分钟/, "What this computer used stays.");
  service.fails = null;
});

story("the overview reads the slow panels ahead, so that the page is complete when it is opened", async () => {
  Object.assign(service, { wait: 20, account: "acct-b", tokens: 3000 });
  await visit(); await install();
  await until(() => ["usage/capacity", "sessions/page", "speed", "analytics/token-flow", "analytics/runway?session"].every(name => service.asked.includes(name)), "read ahead");
  await delay(300);
  service.wait = 4000;
  const page = await click(300);
  filled(page);
  assert.equal(page.tokensPerSecond, "300");
});

// The same counts as both pages write them.
const both = () => run(() => {
  const text = element => element?.textContent.replace(/\s+/g, " ").trim() ?? "";
  const days = ["today", "yesterday", "7d", "30d", "all"], breakdown = [...document.querySelectorAll("#ov-breakdown tbody tr")];
  const card = id => document.querySelector(`#ov-r1b [data-period="${id}"]`);
  const tile = id => document.querySelector(`[data-usage-period="${id}"]`) ?? document.querySelector('[data-usage-period="lifetime"]');
  const rolling = document.querySelector('[data-capacity-metric="rolling48"]');
  return {
    overview: Object.fromEntries(days.map(id => [id, text(card(id)?.querySelector('[data-provider="openai"] b'))])),
    openai: Object.fromEntries(days.map(id => [id, text(tile(id).querySelector("strong"))])),
    estimated: Object.fromEntries(days.map(id => [id, [text(card(id)?.querySelector(".ts-usage-delta")).replace(" (OpenAI)", ""), text(tile(id).querySelector("small"))]])),
    notes: Object.fromEntries(days.map(id => [id, [text(card(id)?.querySelector(".ts-usage-coverage")), text(tile(id).querySelector("small"))]])),
    rolling: [text(breakdown.find(row => row.cells[0].textContent === "近 48 小时")?.cells[2]), text(rolling.querySelector("strong")), text(rolling.querySelector("small"))],
    age: [text(document.querySelector("#ov-r1b .v2-context")), text(document.querySelector("#usage-summary-status"))],
  };
});
const shownCounts = { today: "1,234.6 万", yesterday: "2,345.7 万", "7d": "3.46 亿", "30d": "12.35 亿", all: "45.68 亿" };
const day = 24 * hour, toMidnight = () => day - Date.now() % day;

story("today, yesterday, 7 days, 30 days, all and 48 hours are the same counts on the overview and on the OpenAI page", async () => {
  Object.assign(service, { wait: 20, fails: null });
  await visit(); await install();
  await until(async () => (await both()).overview.today === shownCounts.today, "the overview");
  await click(0);
  await until(async () => !Object.values((await both()).openai).some(text => blank.test(text)), "the OpenAI page");
  const page = await both();
  assert.deepEqual(page.overview, shownCounts);
  assert.deepEqual(page.openai, page.overview);
  for (const [id, [overview, openai]] of Object.entries(page.estimated)) {
    if (overview) assert.ok(openai.includes(overview), id + ": " + openai + " / " + overview);
    else assert.doesNotMatch(openai, /估/, id);
  }
  assert.deepEqual(page.rolling.slice(0, 2), ["34,567,891", "3,456.8 万"]);
  assert.match(page.rolling[2], /截至 .*\+估 123\.5 万/);
  assert.match(page.estimated.today[1], /子代理 234\.6 万/);
});

story("a page that stays open past midnight does not call the day before today, and takes the new day as it comes", async () => {
  // First the failures: a packet between the two would already be the one of the new day.
  service.fails = route => route.startsWith("overview/") || route.startsWith("usage/");
  await turn(toMidnight() + 2000);
  await until(async () => (await both()).openai.today === "未核", "the end of the day");
  await until(async () => (await both()).age[1].endsWith("的用量 · 更新失败"), "the failed request");
  const page = await both();
  for (const id of ["today", "yesterday"]) assert.deepEqual([page.openai[id], page.notes[id][1]], ["未核", "新的一天，等新读数"]);
  assert.deepEqual([page.openai["7d"], page.openai["30d"], page.openai.all], [shownCounts["7d"], shownCounts["30d"], shownCounts.all]);
  Object.assign(service, { fails: null, scale: 2 });
  await until(async () => (await both()).openai.today === "2,469.1 万", "the new day");
  await run(() => document.querySelector("#provider-switch [data-provider=overview]").click());
  await until(async () => (await both()).overview.today === "2,469.1 万", "the overview of the new day");
  const next = await both();
  assert.deepEqual(next.openai, next.overview);
});

story("opened with what the browser kept of the day before, both pages say the same", async () => {
  await turn(service.shift + day);
  service.fails = route => route.startsWith("overview/") || route.startsWith("usage/");
  await visit(); await install();
  await until(async () => (await both()).overview["7d"], "the overview of the last look");
  await click(300);
  const page = await both();
  for (const id of ["today", "yesterday"]) assert.deepEqual([page.openai[id], page.notes[id][1]], ["未核", "新的一天，等新读数"]);
  assert.deepEqual([page.openai["7d"], page.openai["30d"], page.openai.all], ["6.91 亿", "24.69 亿", "91.36 亿"]);
  assert.deepEqual(page.openai, page.overview);
  assert.match(page.age[1], /^\d\d\/\d\d \d\d:\d\d 的用量 · 更新/);
  assert.equal(page.age[1].slice(0, 11), page.age[0].slice(0, 11));
  Object.assign(service, { fails: null, scale: 1 });
  await turn(0);
});

story("the compact page has the same counts", async () => {
  await tab("Page.navigate", { url: `${origin}/?view=compact&look=${Date.now()}#token=${token}` });
  const tiles = () => run(() => location.search.includes("compact") ? Object.fromEntries([...document.querySelectorAll("[data-usage-period]")]
    .map(tile => [tile.dataset.usagePeriod, tile.querySelector("strong").textContent.trim()])) : {});
  await until(async () => (await tiles()).today === shownCounts.today, "the counts");
  assert.deepEqual(await tiles(), shownCounts);
});

story("the compact page opens with the counts of the last look while there is no answer", async () => {
  Object.assign(service, { wait: 20, fails: null, scale: 1 });
  await visit();
  await until(async () => (await both()).overview.today === shownCounts.today, "the full page");
  await turn(10 * minute);
  service.fails = route => route.startsWith("overview/");
  await tab("Page.navigate", { url: `${origin}/?view=compact&look=${Date.now()}#token=${token}` });
  const seen = () => run(() => ({ compact: location.search.includes("compact"), today: document.querySelector('[data-usage-period="today"] strong')?.textContent.trim(),
    status: document.querySelector("#usage-summary-status")?.textContent }));
  await until(async () => { const now = await seen(); return now.compact && /失败/.test(now.status); }, "the failed request");
  const page = await seen();
  service.fails = null;
  await turn(0);
  assert.equal(page.today, shownCounts.today);
  assert.match(page.status, /的用量 · 更新失败$/);
});

story("a page that is open while the computer changes its time zone goes on with the counts of the new zone", async () => {
  Object.assign(service, { wait: 20, fails: null, scale: 1 });
  await visit(); await install(); await click(0);
  await until(async () => (await both()).openai.today === shownCounts.today, "the counts of the first zone");
  await tab("Emulation.setTimezoneOverride", { timezoneId: "Africa/Abidjan" }); // the same days, under another name
  service.scale = 2;
  const packets = () => service.asked.filter(route => route === "overview/bootstrap").length, before = packets();
  await run(() => window.dispatchEvent(new Event("tokenscope:ledger-committed")));
  await until(() => packets() > before, "another packet");
  await delay(500);
  const page = await both();
  await tab("Emulation.setTimezoneOverride", { timezoneId: "UTC" });
  service.scale = 1;
  assert.equal(page.openai.today, "2,469.1 万", JSON.stringify(page.age));
});

story("reading a quota reset keeps the chart, legend and open details in place", async t => {
  // The longer reset label comes from history saved before account evidence was available.
  const stamp = minutes => at((minutes - 8) * minute);
  const series = { windowName: "primary", seriesKey: "1".repeat(64) };
  const points = [77, 90, 13, 27].map((usedPercent, i) => ({ ...series, source: "codex_app_server_v2",
    observedAt: stamp((i - 3) * 25), resetsAt: stamp(i < 2 ? -25 : 200), usedPercent, remainingPercent: 100 - usedPercent }));
  const saved = { account: service.account, savedAt: stamp(0), requestKey: "range:1:1", value: {
    generatedAt: stamp(0), windowStart: stamp(-1440), windowEnd: stamp(0), points: { rows: points.map(point => [point]) },
    resetEvents: [{ ...series, observedAt: points[2].observedAt, beforeUsedPercent: 90, afterUsedPercent: 13 }], localBoundaries: [] } };
  const script = await tab("Page.addScriptToEvaluateOnNewDocument", {
    source: `localStorage.setItem("tokenscope-dashboard-last-good-v2:quotaHistory", ${JSON.stringify(JSON.stringify(saved))})` });
  service.fails = route => route === "quota/history";
  t.after(async () => {
    service.fails = null;
    await tab("Page.removeScriptToEvaluateOnNewDocument", script);
    await tab("Emulation.clearDeviceMetricsOverride");
  });
  await visit(); await install(); await click(300);

  const move = (x, y) => tab("Input.dispatchMouseEvent", { type: "mouseMoved", x, y });
  const measure = () => run(async () => {
    await new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)));
    const card = document.querySelector("#quota-trend"), box = card.getBoundingClientRect();
    const rect = selector => card.querySelector(selector).getBoundingClientRect();
    const chart = rect("#quota-history-chart"), marker = rect(".quota-reset-point"), legend = rect(".chart-legend");
    const details = card.querySelector("details[open]"), tip = card.querySelector("#quota-history-tooltip"), text = document.createRange();
    const above = details?.getBoundingClientRect().bottom || chart.bottom;
    text.selectNodeContents(tip);
    return { x: marker.x + marker.width / 2, y: marker.y + marker.height / 2,
      top: box.top, height: box.height, chart: chart.top, legend: legend.top,
      reset: !!tip.offsetHeight && /账户未核实/.test(tip.innerText) && /90% → 13%/.test(tip.innerText),
      details: !!details?.querySelector("#quota-history-meta").offsetHeight,
      fits: document.documentElement.scrollWidth <= innerWidth && legend.height > 0 && legend.bottom <= box.bottom + 1
        && [...text.getClientRects()].every(r => r.left >= box.left - 1 && r.right <= box.right + 1
          && r.top >= above - 1 && r.bottom <= legend.top + 1) };
  });
  const failures = [];
  for (const width of [480, 430, 1440]) {
    await tab("Emulation.setDeviceMetricsOverride", { width, height: 1250, deviceScaleFactor: 1, mobile: false });
    await delay(300); // The page reapplies the saved card layout 250 ms after resize.
    for (const mode of ["pointer", "keyboard", "open"]) {
      await move(5, 5);
      await run(open => {
        const card = document.querySelector("#quota-trend"), chart = card.querySelector("#quota-history-chart");
        chart.focus({ preventScroll: true });
        chart.blur(); // Clear the previous selection even if the chart was remounted under the pointer.
        card.querySelector("details").open = open;
        card.scrollIntoView({ block: "center", behavior: "instant" });
      }, mode === "open");
      const idle = await measure();
      if (mode === "keyboard") {
        await run(() => document.querySelector("#quota-history-chart").focus({ preventScroll: true }));
        for (const type of ["keyDown", "keyUp"]) await tab("Input.dispatchKeyEvent", { type, key: "ArrowLeft", code: "ArrowLeft", windowsVirtualKeyCode: 37 });
      } else await move(idle.x, idle.y);
      const reading = await measure();
      for (const key of ["top", "height", "chart", "legend"]) if (Math.abs(reading[key] - idle[key]) > 1)
        failures.push(`${width} ${mode} ${key} moved from ${idle[key]} to ${reading[key]}`);
      if (idle.reset || !reading.reset) failures.push(`${width} ${mode} reset selection ${idle.reset} -> ${reading.reset}`);
      if (!reading.fits) failures.push(`${width} ${mode} reset text out of bounds`);
      if (mode === "open" && !(idle.details && reading.details)) failures.push(`${width} open details hidden`);
    }
  }
  assert.deepEqual(failures, []);
});

story("mixed quota resets keep the plot height and show the earliest later record in a fixed-height card",
  t => checkMixedQuotaResets(t, { width: 1472, height: 970, legacy: true }));
story("mixed quota resets keep the plot height with two pending records, a confirmed reset and a local boundary",
  t => checkMixedQuotaResets(t, { width: 990, height: 1100, pendingHere: true }));
story("mixed quota resets keep a full row steady with a legacy reset and a later pending record",
  t => checkMixedQuotaResets(t, { width: 1472, height: 970, span: 12, legacy: true }));
story("mixed quota resets keep a full row steady with a confirmed reset and a local boundary",
  t => checkMixedQuotaResets(t, { width: 1920, height: 1100, span: 12, before: 100, laterPending: false }));
story("mixed quota resets keep the plot height at 740px and on both sides of the readout wrap",
  t => checkMixedQuotaResets(t, { width: 990, height: 1100, pendingHere: true, resizeTo: [740, 770, 771, 1438, 1439] }));

for (const [before, after, laterPending, resizeTo] of [
  [99.5, 13, true, [549, 550]],
  [100, 13, false, [657, 658, 659, 882]],
  [100, 0, true, [338, 740]],
  // Seventeen significant digits at the lower end of fixed notation in both slots.
  [0.0000010000000000000004, 0.0000010000000000000002, true, [338, 549, 594, 595, 771, 1439]],
]) {
  story(`mixed quota resets keep all digits and the plot height for ${before}% to ${after}%`,
    t => checkMixedQuotaResets(t, { width: 990, height: 1100, before, after, laterPending, resizeTo }));
}

async function checkMixedQuotaResets(t, { width, height, span = 6, legacy = false, pendingHere = false,
  before = 90, after = 13, laterPending = true, resizeTo }) {
  const now = Date.parse("2026-12-24T12:00:00Z"), stamp = minutes => new Date(now + minutes * minute).toISOString();
  const series = { windowName: "primary", seriesKey: "1".repeat(64) };
  const points = [], resetEvents = [], unverifiedResets = [];
  for (const reset of laterPending ? [-602, -302, -2] : [-602, -2]) {
    const pending = reset === -302 || (pendingHere && reset === -602);
    for (const [offset, usedPercent] of [[-6, Math.min(80, before)], [-1, before], [0, after], [1, Math.max(14, after)]]) {
      if (pending && offset === -1) continue;
      points.push({ ...series, source: "codex_app_server_v2", observedAt: stamp(reset + offset),
        resetsAt: stamp(offset < 0 ? reset : reset + 300), usedPercent, remainingPercent: 100 - usedPercent,
        breakBefore: pending && offset === 0 });
    }
    const event = { ...series, observedAt: stamp(reset) };
    if (pending) unverifiedResets.push(event);
    else resetEvents.push({ ...event, beforeUsedPercent: before, afterUsedPercent: after });
  }
  const saved = { account: service.account, savedAt: stamp(0), requestKey: "range:1:1", value: {
    generatedAt: stamp(0), windowStart: stamp(-1440), windowEnd: stamp(0), points: { rows: points.map(point => [point]) },
    resetEvents, unverifiedResets, localBoundaries: [] } };
  if (!legacy) {
    const run = { ...series, accountKey: service.account, accountKeySource: "codex_account_id" };
    saved.value.accountRuns = pendingHere ? [
      { ...run, from: stamp(-608), through: stamp(-608), resetTimes: [] },
      { ...run, from: stamp(-602), through: stamp(-308), resetTimes: [] },
      { ...run, from: stamp(-302), through: stamp(-1), resetTimes: [stamp(-2)] },
    ] : laterPending ? [
      { ...run, from: stamp(-608), through: stamp(-308), resetTimes: [stamp(-602)] },
      { ...run, from: stamp(-302), through: stamp(-1), resetTimes: [stamp(-2)] },
    ] : [{ ...run, from: stamp(-608), through: stamp(-1), resetTimes: [stamp(-602), stamp(-2)] }];
    saved.value.localBoundaries.push({ windowName: "primary", source: "codex_jsonl",
      previousObservedAt: stamp(-307), observedAt: stamp(-302), beforeUsedPercent: 90, afterUsedPercent: 13 });
  }
  // Switch the two-reset chart to a plain window and one with no points in range.
  if (!laterPending) {
    for (const [windowName, time] of [["secondary", -300], ["older", -1500]]) {
      const point = { ...points[0], windowName, observedAt: stamp(time) };
      saved.value.points.rows.unshift([point]);
      saved.value.accountRuns.push({ ...saved.value.accountRuns[0], windowName, from: stamp(time), through: stamp(time), resetTimes: [] });
    }
  }
  const shift = service.shift;
  const script = await tab("Page.addScriptToEvaluateOnNewDocument", {
    source: `localStorage.setItem("tokenscope-dashboard-last-good-v2:quotaHistory", ${JSON.stringify(JSON.stringify(saved))})` });
  t.after(async () => {
    service.fails = null;
    delete service.layoutProfiles;
    await tab("Page.removeScriptToEvaluateOnNewDocument", script);
    await tab("Emulation.clearDeviceMetricsOverride");
    await turn(shift);
  });
  await turn(now + 8 * minute - Date.now());
  await tab("Emulation.setDeviceMetricsOverride", { width, height, deviceScaleFactor: 1, mobile: false });
  const monitor = await run(() => ["full", screen.availLeft || 0, screen.availTop || 0,
    screen.availWidth || innerWidth, screen.availHeight || innerHeight].join(":"));
  service.layoutProfiles = { [monitor]: { cardOrder: ["quota-history", "history"], hiddenCards: [],
    cardSpans: { "quota-history": span, history: 6 }, cardHeights: { "quota-history": 600, history: 600 } } };
  service.fails = route => route === "quota/history";
  await visit(); await install(); await click(350);
  const markers = resetEvents.length;
  await until(() => run(count => document.querySelectorAll("#quota-trend .quota-reset-point").length === count, markers), `${markers} reset markers`);
  assert.ok(await run(span => {
    const quota = document.querySelector("#quota-trend").getBoundingClientRect(), flow = document.querySelector("#realtime").getBoundingClientRect();
    if (quota.height !== 600 || flow.height !== 600) return false;
    if (span === 12) return quota.bottom <= flow.top && Math.abs(quota.width - document.querySelector("#dashboard-grid").getBoundingClientRect().width) <= 1;
    return quota.top === flow.top && quota.right <= flow.left && Math.abs(quota.width - flow.width) <= 1;
  }, span), `fixed 600px cards with a ${span}-column quota chart`);

  const move = (x, y) => tab("Input.dispatchMouseEvent", { type: "mouseMoved", x, y });
  const press = async (key, windowsVirtualKeyCode) => {
    for (const type of ["keyDown", "keyUp"]) await tab("Input.dispatchKeyEvent", { type, key, code: key, windowsVirtualKeyCode });
  };
  const measure = (selector = ".quota-reset-point") => run(async selector => {
    await new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)));
    const card = document.querySelector("#quota-trend"), marker = card.querySelector(selector).getBoundingClientRect();
    const meta = card.querySelector("#quota-history-meta"), tip = card.querySelector("#quota-history-tooltip");
    const legend = card.querySelector(".chart-legend").getBoundingClientRect(), band = tip.parentElement.getBoundingClientRect();
    const summary = card.querySelector("#quota-history-summary"), readout = tip.getBoundingClientRect();
    const above = card.querySelector("details[open]")?.getBoundingClientRect().bottom ?? band.top;
    const visible = node => node.offsetHeight > 0 && node.checkVisibility({ opacityProperty: true, visibilityProperty: true });
    const text = document.createRange();
    text.selectNodeContents(tip);
    return { x: marker.x + marker.width / 2, y: marker.y + marker.height / 2,
      height: card.querySelector("#quota-history-chart").getBoundingClientRect().height,
      legend: legend.top, spare: band.bottom - readout.bottom, readoutHeight: readout.height,
      summary: visible(summary), summaryHeight: summary.getBoundingClientRect().height,
      fits: tip.scrollWidth <= tip.clientWidth + 1 && tip.scrollHeight <= tip.clientHeight + 1
        && [...text.getClientRects()].every(r => r.left >= band.left - 1 && r.right <= band.right + 1
        && r.top >= above - 1 && r.bottom <= legend.top + 1),
      open: card.querySelector("details").open,
      body: visible(meta) && !!meta.innerText.trim(),
      facts: [...tip.children].filter(visible).map(node => node.innerText) };
  }, selector);
  const failures = [];
  for (const viewport of resizeTo ?? [width]) {
    if (resizeTo) {
      await tab("Emulation.setDeviceMetricsOverride", { width: viewport, height, deviceScaleFactor: 1, mobile: false });
      await delay(300); // Saved layout is reapplied 250 ms after a resize.
      assert.ok(await run(w => innerWidth === w && document.querySelector("#quota-trend").getBoundingClientRect().height === 600, viewport));
    }
    for (const theme of viewport === 740 ? ["graphite", "light"] : ["graphite"]) {
      await run(theme => { document.documentElement.dataset.theme = theme; }, theme);
      for (const open of [false, true]) await checkSelection(viewport, theme, open);
    }
  }
  assert.deepEqual(failures, []);
  if (!laterPending) {
    const windows = await run(() => {
      const card = document.querySelector("#quota-trend"), select = card.querySelector("#quota-history-window");
      return ["primary", "secondary", "primary", "older", "primary"].map(name => {
        select.value = name;
        select.dispatchEvent(new Event("change"));
        const sample = card.querySelector(".quota-readout-size");
        return [select.value, card.querySelector("#quota-history-chart").classList.contains("empty"),
          card.querySelectorAll(".chart-context [role=status]").length,
          sample ? sample.inert && sample.getAttribute("aria-hidden") === "true" : null];
      });
    });
    assert.deepEqual(windows, [
      ["primary", false, 1, true], ["secondary", false, 1, null], ["primary", false, 1, true],
      ["older", true, 1, null], ["primary", false, 1, true],
    ]);
  }

  async function checkSelection(viewport, theme, open) {
    await move(5, 5);
    await run(open => {
      const card = document.querySelector("#quota-trend");
      document.activeElement.blur();
      card.querySelector("details").open = open;
      card.scrollIntoView({ block: "center", behavior: "instant" });
    }, open);
    const idle = await measure();
    assert.ok(idle.height > 0 && !idle.facts.length && idle.summary && idle.open === open && idle.body === open, JSON.stringify(idle));
    const check = (mode, reading) => {
      const label = `${viewport} ${theme} ${mode} details ${open ? "open" : "closed"}`;
      if (Math.abs(reading.height - idle.height) > 1) failures.push(`${label} plot height ${idle.height} -> ${reading.height}`);
      if (Math.abs(reading.legend - idle.legend) > 1 || !reading.fits) failures.push(`${label} legend moved or text out of bounds`);
      const reserve = open ? 0 : Math.max(0, idle.summaryHeight - reading.readoutHeight);
      if (Math.abs(reading.spare - reserve) > 1) failures.push(`${label} unused readout height ${reading.spare} expected ${reserve}`);
      if (reading.open !== open || reading.body !== open || reading.summary !== open) failures.push(`${label} wrong details visibility`);
      if (legacy) {
        assert.deepEqual(reading.facts, [
          "2026/12/24 01:58 观测 · 本地时间",
          "剩余 87.0% · 已用 13.0%",
          "重置记录（账户未核实） · 已用 90% → 13%",
          "新窗报告的重置目标：2026/12/24 06:58",
          "下一条重置记录 · 2026/12/24 06:58（归属待核实）",
          "来源：Codex 官方应用服务（账户未核实）",
        ], label);
      } else {
        assert.deepEqual(reading.facts, [
          "2026/12/24 01:58 观测 · 本地时间",
          `剩余 ${(100 - after).toFixed(1)}% · 已用 ${after.toFixed(1)}%`,
          pendingHere ? "此处的重置记录归属待核实" : `本读数检出账户确认重置 · 已用 ${before}% → ${after}%`,
          `${pendingHere ? "当时" : "新窗"}报告的重置目标：2026/12/24 06:58`,
          ...(laterPending ? ["其后有重置记录归属待核实 · 2026/12/24 06:58"] : []),
          "下次确认重置：2026/12/24 11:58 检出",
          "其后本机换窗：2026/12/24 06:53 至 2026/12/24 06:58 之间（账户未核实）",
          "来源：Codex 官方应用服务",
        ], label);
      }
    };
    const checkCleared = async mode => {
      const cleared = await measure();
      if (Math.abs(cleared.height - idle.height) > 1 || Math.abs(cleared.legend - idle.legend) > 1)
        failures.push(`${viewport} ${mode} moved the plot or legend`);
      if (cleared.facts.length || !cleared.summary || cleared.open !== open || cleared.body !== open)
        failures.push(`${viewport} ${mode} after details open=${open}: ${JSON.stringify(cleared)}`);
    };
    const hover = async (x, y) => {
      await move(x, y);
      check("pointer", await measure());
      await move(5, 5);
      await checkCleared("pointer leave");
    };
    if (!pendingHere) await hover(idle.x, idle.y);
    await run(() => document.querySelector("#quota-history-chart").focus({ preventScroll: true }));
    await press("Home", 36); await press("ArrowRight", 39);
    if (!pendingHere) await press("ArrowRight", 39);
    const selected = await measure(".quota-history-point");
    check("keyboard", selected);
    await press("Escape", 27);
    await checkCleared("Escape");
    if (pendingHere) {
      // No reset marker at a pending reading. Aim just left of the selected dot to avoid rounding to 01:59.
      await run(() => document.activeElement.blur());
      await hover(Math.floor(selected.x) - 1, selected.y);
    }
  }
}

story("r46 fixes: OpenAI summary stays tabbable and focused on hover, narrow overview preserves order, light contrast meets AA, and mid-card switch resets scroll", async t => {
  const prevService = { wait: service.wait, account: service.account, used: service.used, tokens: service.tokens, fails: service.fails, scale: service.scale };
  Object.assign(service, { wait: 20, account: "acct-a", used: 40, tokens: 1000, fails: null, scale: 1 });
  t.after(async () => {
    Object.assign(service, prevService);
    await run(() => { document.documentElement.dataset.theme = "graphite"; });
    await tab("Emulation.clearDeviceMetricsOverride");
  });
  await tab("Emulation.setDeviceMetricsOverride", { width: 1440, height: 970, deviceScaleFactor: 1, mobile: false });
  await visit(); await install(); await click(300);
  await until(() => run(() => ["#quota-history-chart", "#history-chart"].every(sel =>
    document.querySelector(sel)?.matches(":not(.empty)"))), "OpenAI chart readings");

  // 1. Collapsed summaries in #quota-trend and #realtime stay in Tab order and keep focus when mouse hovers the chart.
  for (const [chartSel, summaryId] of [["#quota-history-chart", "quota-history-summary"], ["#history-chart", "history-summary"]]) {
    await run(id => {
      const summary = document.getElementById(id);
      summary.closest("details").open = false;
    }, summaryId);
    await run(sel => document.querySelector(sel).focus({ preventScroll: true }), chartSel);
    // Select a point explicitly. Focusing the chart alone can leave its readout dismissed.
    for (const type of ["keyDown", "keyUp"]) {
      await tab("Input.dispatchKeyEvent", { type, key: "End", code: "End", windowsVirtualKeyCode: 35 });
    }
    await until(() => run(sel => {
      const chart = document.querySelector(sel);
      return chart === document.activeElement && !document.getElementById(chart.getAttribute("aria-describedby")).hidden;
    }, chartSel), "keyboard readout for " + chartSel);
    for (const type of ["keyDown", "keyUp"]) {
      await tab("Input.dispatchKeyEvent", { type, key: "Tab", code: "Tab", windowsVirtualKeyCode: 9 });
    }
    await delay(50);
    const landed = await run(id => {
      const el = document.getElementById(id);
      return {
        activeId: document.activeElement?.id ?? "",
        visible: el.offsetHeight > 0 && el.checkVisibility({ opacityProperty: true, visibilityProperty: true }),
      };
    }, summaryId);
    assert.equal(landed.activeId, summaryId, `Tab from ${chartSel} skipped ${summaryId}, landed on ${landed.activeId}`);
    assert.equal(landed.visible, true, `${summaryId} must be visible when focused`);

    // Hovering the chart while focus is on the collapsed summary must not drop focus to document.body.
    const box = await run(sel => {
      const el = document.querySelector(sel);
      el.scrollIntoView({ block: "center", behavior: "instant" });
      const r = el.getBoundingClientRect();
      return { x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2) };
    }, chartSel);
    await tab("Input.dispatchMouseEvent", { type: "mouseMoved", x: box.x, y: box.y });
    await delay(50);
    const activeAfterHover = await run(() => document.activeElement?.id ?? "");
    assert.equal(activeAfterHover, summaryId, `Hovering ${chartSel} dropped focus from ${summaryId} to "${activeAfterHover}"`);
    await tab("Input.dispatchMouseEvent", { type: "mouseMoved", x: 5, y: 5 });
  }

  // 2. Mid-card scroll reset on supplier switch, without flashing 读取中 on cached overview.
  const switchCheck = await run(() => {
    window.scrollTo({ top: 200, behavior: "instant" });
    const scrolledBefore = Math.round(window.scrollY);
    const freshness = document.querySelector("#provider-freshness");
    const desc = Object.getOwnPropertyDescriptor(Node.prototype, "textContent");
    const seen = [];
    Object.defineProperty(freshness, "textContent", {
      configurable: true,
      get() { return desc.get.call(this); },
      set(v) { seen.push(String(v)); desc.set.call(this, v); },
    });
    try {
      document.querySelector("#provider-switch [data-provider=overview]").click();
    } finally {
      delete freshness.textContent;
    }
    const scrolledAfter = Math.round(window.scrollY);
    const afterText = freshness.textContent;
    return { scrolledBefore, scrolledAfter, seen, afterText };
  });
  assert.ok(switchCheck.scrolledBefore >= 150, `expected scroll before switch, got ${switchCheck.scrolledBefore}`);
  assert.equal(switchCheck.scrolledAfter, 0, "mid-card switch must reset scroll to top");
  assert.ok(!switchCheck.seen.includes("读取中") && switchCheck.afterText !== "读取中", `overview switch flashed 读取中: ${JSON.stringify(switchCheck)}`);

  // 3. v2 hidden overview regions have visibility: hidden fallback.
  const v2Hidden = await run(() => ["#dashboard-nav", "#nav-toggle", "#overview-dashboard > .glance-below"]
    .map(sel => [sel, getComputedStyle(document.querySelector(sel)).visibility]));
  for (const [sel, vis] of v2Hidden) assert.equal(vis, "hidden", `${sel} must have visibility: hidden in overview`);

  // 4. Narrow overview (760px): DeepSeek stays after OpenAI/Anthropic/Google (no order: -1) and gemini-4-neon status does not ellipsis-clip.
  await tab("Emulation.setDeviceMetricsOverride", { width: 760, height: 1000, deviceScaleFactor: 1, mobile: false });
  await delay(150);
  const narrow = await run(() => {
    const cols = ["openai", "anthropic", "google", "deepseek"].map(brand => {
      const el = document.querySelector(`#ov-r1a .v4-col[data-brand="${brand}"]`);
      return el ? { brand, order: getComputedStyle(el).order, top: Math.round(el.getBoundingClientRect().top) } : null;
    });
    const neon = document.querySelector('#ov-r1a [data-model-id="gemini-4-neon"]');
    // The fixture may omit the reset and price. Exercise the same status element in that case too.
    const status = neon.querySelector(".ts-hero-status") ?? document.createElement("p");
    if (!status.isConnected) {
      status.className = "balance-history-note ts-hero-status";
      status.textContent = "下次重置 12/24 12:00 · 参考价 $123.45";
      neon.append(status);
    }
    const style = getComputedStyle(status);
    return { cols, neon: { whiteSpace: style.whiteSpace, textOverflow: style.textOverflow } };
  });
  const ds = narrow.cols.find(c => c?.brand === "deepseek");
  const oa = narrow.cols.find(c => c?.brand === "openai");
  assert.ok(ds && oa, `missing overview columns: ${JSON.stringify(narrow.cols)}`);
  assert.equal(ds.order, "0", "DeepSeek must not use order: -1 in narrow overview");
  assert.ok(ds.top > oa.top, `DeepSeek (${ds.top}) must appear below OpenAI (${oa.top})`);
  assert.ok(narrow.cols.every((col, i) => col && (!i || col.top > narrow.cols[i - 1].top)), JSON.stringify(narrow.cols));
  assert.notEqual(narrow.neon.textOverflow, "ellipsis", "gemini-4-neon status must not ellipsis-clip");
  assert.notEqual(narrow.neon.whiteSpace, "nowrap", "gemini-4-neon status must allow wrapping");

  // 5. Light theme computed contrast >= 4.5:1 for .subagent-reason and series-2 plot color.
  const light = await run(() => {
    document.documentElement.dataset.theme = "light";
    const sub = document.createElement("div");
    sub.className = "subagent-entry";
    const reason = document.createElement("span");
    reason.className = "subagent-reason";
    sub.append(reason);
    document.body.append(sub);
    const warnColor = getComputedStyle(reason).color;
    sub.remove();

    const gView = document.querySelector("#google-view");
    const probe = document.createElement("span");
    probe.className = "supplier-plot-series";
    probe.dataset.series = "2";
    gView.append(probe);
    const series2Color = getComputedStyle(probe).color;
    probe.remove();

    const elevated = getComputedStyle(document.documentElement).getPropertyValue("--bg-elevated").trim();
    const cardSolid = getComputedStyle(document.documentElement).getPropertyValue("--card-solid").trim();
    return { warnColor, series2Color, elevated, cardSolid };
  });
  const parseRgb = str => {
    const nums = str.match(/[\d.]+/g).slice(0, 3).map(Number);
    return str.startsWith("color(") ? nums.map(v => v * 255) : nums;
  };
  const lum = ([r, g, b]) => [r, g, b].map(v => { const c = v / 255; return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4; })
    .reduce((acc, v, i) => acc + v * [0.2126, 0.7152, 0.0722][i], 0);
  const ratio = (a, b) => { const l1 = Math.max(lum(a), lum(b)), l2 = Math.min(lum(a), lum(b)); return (l1 + 0.05) / (l2 + 0.05); };
  const hex = h => { const s = h.replace("#", ""); const f = s.length === 3 ? [...s].map(c => c + c).join("") : s; return [0, 2, 4].map(i => parseInt(f.slice(i, i + 2), 16)); };
  const warnRgb = parseRgb(light.warnColor), s2Rgb = parseRgb(light.series2Color);
  const bgElev = hex(light.elevated), bgCard = hex(light.cardSolid);
  assert.ok(ratio(warnRgb, bgCard) >= 4.5, `light subagent-reason contrast ${ratio(warnRgb, bgCard).toFixed(2)} < 4.5 (${light.warnColor})`);
  assert.ok(ratio(s2Rgb, bgElev) >= 4.5, `light series-2 contrast ${ratio(s2Rgb, bgElev).toFixed(2)} < 4.5 (${light.series2Color})`);
});
