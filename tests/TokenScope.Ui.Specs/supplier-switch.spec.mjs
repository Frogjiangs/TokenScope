// Run only in the Wave 3 L3 slot, against the assembled front end.
import assert from "node:assert/strict";
import { execFileSync, spawn } from "node:child_process";
import { randomBytes } from "node:crypto";
import { existsSync } from "node:fs";
import { mkdir, mkdtemp, readFile, readdir, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import path from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";
import { bootstrap, snapshot, history, flow, scheme, observations, wirePacket } from "./supplier-store.spec.mjs";

const repo = fileURLToPath(new URL("../../", import.meta.url));
const web = path.join(repo, "src/TokenScope.App/wwwroot");
const views = ["overview", "openai", "anthropic", "google"];
const roots = ["#overview-dashboard", "#dashboard-grid", "#anthropic-view", "#google-view"];
const slots = ["#forecast-models", "#usage-summary-strip", "#quota-trend", "#realtime"];
const screens = [[3016, 1728], [1920, 1080], [1440, 900], [1280, 720], [1024, 768], [790, 1000], [390, 844], [360, 800]];
const themes = ["graphite", "midnight", "light", "colorblind", "high-contrast"];
const limits = { "1280x720": 712, "1440x900": 860, "1920x1080": 1000, "1024x768": 768 };
const routes = new Set([bootstrap, snapshot, history, flow, scheme, observations]);
const mime = { ".js": "text/javascript", ".html": "text/html", ".css": "text/css", ".svg": "image/svg+xml" };
const disable = ["OptimizationGuideModelDownloading", "OptimizationHintsFetching", "OptimizationTargetPrediction",
  "OptimizationHints", "NetworkTimeServiceQuerying", "MediaRouter", "DialMediaRouteProvider",
  "AutofillServerCommunication", "CertificateTransparencyComponentUpdater", "Translate",
  "InterestFeedContentSuggestions", "BrowsingTopics", "PrivacySandboxSettings4"];
const flags = ["--headless=new", "--incognito", "--remote-debugging-port=0", "--no-first-run", "--no-default-browser-check",
  "--disable-background-networking", "--disable-component-update", "--disable-default-apps", "--disable-extensions",
  "--disable-sync", "--no-pings", "--disable-domain-reliability", "--disable-breakpad", "--disable-crash-reporter",
  "--metrics-recording-only", "--disable-field-trial-config", "--no-service-autorun", "--disable-quic",
  "--proxy-server=http://127.0.0.1:1", "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1",
  "--disable-features=" + disable.join(","), "--disable-backgrounding-occluded-windows",
  "--disable-renderer-backgrounding", "--window-size=1500,1000", "--lang=zh-CN"];
const config = new Map(), observed = new Map(), external = new Set(), results = new Map();
const token = randomBytes(24).toString("hex");
let generation = {}, schemeMode = {}, settings = {}, origin, server, profile, chrome, chromeVersion, browser, tab, graceful;
let seq = 0, rectShift = 0, whiteFrames = 0, bleed = 0, cold = null;
const measurements = {}, tokens = {}, screenshots = [];
let rejected = {};
const sha = (() => {
  try {
    return execFileSync("git", ["rev-parse", "HEAD"], { cwd: repo, encoding: "utf8", windowsHide: true, stdio: "pipe" }).trim();
  } catch {
    return "cluster";
  }
})();
const arg = process.argv.indexOf("--out");
const output = path.resolve(arg < 0 ? path.join(repo, "../../evidence/v2/switch-perf", sha) : process.argv[arg + 1]);

function capacity(at) {
  const time = ms => new Date(at + ms).toISOString();
  const window = { windowKey: "primary", accountKey: "opaque-openai", accountKeySource: "codex_account_id",
    plan: "pro", limitId: "codex", windowName: "primary", windowMinutes: 300, observedAt: time(-30000),
    resetsAt: time(3600000), remainingPercent: 68, usedPercent: 32, phase: "active",
    freshness: { state: "fresh", sources: [{ source: "codex_app_server_v2", lastAt: time(-30000) }] } };
  return { schemaVersion: 2, provider: "codex", generatedAt: time(0), quality: { methodVersion: "codex-capacity-v1" },
    account: { plan: "pro" }, window, windows: [window], binding: { windowKey: window.windowKey },
    diagnostics: { rawResetSeconds: [] }, credits: null, models: [], pace: {},
    capacity: { version: 1, basisText: "本窗口官读与标准费率", models: ["gpt-6.3-astra", "gpt-6.2-sol"].map((modelId, i) => ({
      modelId, basisText: "本窗口官读", fullTokens: { low: 161111 + i, high: 161111 + i },
      remainingTokens: { low: 111111 + i, high: 111111 + i },
    })) } };
}

async function fixture(req, res, assets) {
  const u = new URL(req.url, "http://localhost"), route = u.pathname;
  if (!route.startsWith("/api/")) {
    const file = route === "/" ? "index.html" : route.slice(1);
    if (!assets.has(file)) return res.writeHead(404).end();
    return res.writeHead(200, { "Content-Type": mime[path.extname(file)] + "; charset=utf-8", "Cache-Control": "no-store" })
      .end(await readFile(path.join(web, file)));
  }
  if (req.headers["x-tokenscope-token"] !== token) return res.writeHead(401).end();
  if (routes.has(route)) observed.set(route, (observed.get(route) ?? 0) + 1);
  const { waitMs = 30, status = 200, omit, staleLabel, ...params } = config.get(route)?.shift() ?? {};
  const at = Date.now(), timestamp = new Date(at).toISOString();
  let data;
  if (routes.has(route)) data = wirePacket(route + u.search, { at, snapshotSeq: ++seq, ...generation, ...schemeMode, ...params });
  else if (route === "/api/v1/settings") data = settings;
  else if (route === "/api/v1/analytics/quota-forecast") data = capacity(at);
  else if (route === "/api/v1/quota/history") data = { generatedAt: timestamp, observations: [], series: [] };
  else if (route === "/api/v1/history/series") data = { generatedAt: timestamp, buckets: [], series: [] };
  else if (route === "/api/v1/t3/antigravity/limits") data = { generatedAt: timestamp, state: "ready", instances: [], issues: [] };
  else if (route === "/api/v1/t3/overview") data = { generatedAt: timestamp, state: "ready", range: u.searchParams.get("range"),
    supplier: u.searchParams.get("supplier"), startsAt: new Date(at - 86400000).toISOString(), endsAt: timestamp,
    totals: { turns: 0, tokenStatus: "unavailable" }, coverage: { readableSources: 0 }, bucketMinutes: 60,
    models: [], timeline: [], sources: [], overlapsNativeLedgers: true };
  if (omit && data) delete data[omit];
  if (staleLabel) data.instances[0].pools[0].groupName = staleLabel;
  if (waitMs) await delay(waitMs);
  if (!res.destroyed) res.writeHead(data ? status : 503, { "Content-Type": "application/json", "Cache-Control": "no-store" })
    .end(JSON.stringify(data ?? { error: "fixture_unavailable" }));
}

async function until(check, name) {
  const deadline = Date.now() + 12000;
  do {
    const value = await check();
    if (value) return value;
    await delay(20);
  } while (Date.now() < deadline);
  throw new Error("Timed out: " + name);
}

async function socket(url) {
  const conn = new WebSocket(url);
  let i = 0;
  const pending = new Map();
  await new Promise((resolve, reject) => {
    conn.addEventListener("error", reject, { once: true });
    conn.addEventListener("open", resolve, { once: true });
  });
  conn.addEventListener("message", event => {
    const response = JSON.parse(event.data);
    if (response.id) {
      const waiter = pending.get(response.id);
      pending.delete(response.id);
      waiter?.(response);
    }
    if (response.method === "Network.requestWillBeSent") {
      const u = new URL(response.params.request.url);
      if (["http:", "https:", "ws:", "wss:"].includes(u.protocol) && u.origin !== origin) external.add(u.origin);
    }
  });
  return {
    conn, call(method, params = {}) {
      const id = ++i;
      return new Promise((resolve, reject) => {
        const timer = setTimeout(() => { pending.delete(id); reject(new Error("CDP timeout: " + method)); }, 12000);
        pending.set(id, response => {
          clearTimeout(timer);
          if (response.error) reject(new Error(response.error.message));
          else resolve(response.result);
        });
        conn.send(JSON.stringify({ id, method, params }));
      });
    },
  };
}

async function start() {
  const exe = [process.env.CHROME_PATH, path.join(process.env.ProgramFiles || "", "Google/Chrome/Application/chrome.exe")]
    .find(candidate => candidate && existsSync(candidate));
  assert.ok(exe, "Set CHROME_PATH to the L3 Chrome executable");
  const assets = new Set((await readdir(web)).filter(file => Object.hasOwn(mime, path.extname(file))));
  server = createServer((req, res) => void fixture(req, res, assets).catch(() => {
    if (!res.headersSent) res.writeHead(500);
    res.end();
  }));
  await new Promise((resolve, reject) => { server.once("error", reject); server.listen(0, "127.0.0.1", resolve); });
  origin = "http://127.0.0.1:" + server.address().port;
  profile = await mkdtemp(path.join(tmpdir(), "tokenscope-l3-"));
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) =>
    !["CLAUDE_CONFIG_DIR", "T3CODE_HOME"].includes(key.toUpperCase())));
  chrome = spawn(exe, [...flags, "--user-data-dir=" + profile, "about:blank"], { windowsHide: true, env, stdio: "ignore" });
  const port = await until(async () => {
    try { return (await readFile(path.join(profile, "DevToolsActivePort"), "utf8")).split("\n")[0]; }
    catch { return null; }
  }, "Chrome ready");
  const base = "http://127.0.0.1:" + port;
  const meta = await (await fetch(base + "/json/version")).json();
  chromeVersion = meta.Browser;
  browser = await socket(meta.webSocketDebuggerUrl);
  const pages = await (await fetch(base + "/json/list")).json();
  tab = await socket(pages.find(page => page.type === "page").webSocketDebuggerUrl);
  await tab.call("Page.enable");
  await tab.call("Network.enable");
}

async function evaluate(fn, ...args) {
  const expression = "(" + fn.toString() + ")(" + args.map(arg => JSON.stringify(arg)).join(",") + ")";
  const { result, exceptionDetails } = await tab.call("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
  if (exceptionDetails) throw new Error(exceptionDetails.exception?.description ?? "Browser evaluation failed");
  return result.value;
}
const doubleFrame = () => evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
const stats = () => evaluate(async () => {
  const url = [...document.scripts].find(s => new URL(s.src, location.href).pathname === "/providers.js").src;
  return (await import(url)).glanceStats();
});
const warm = () => until(async () => {
  const result = await stats();
  return result?.prewarmed && result.inflight === 0 && result.accepted >= 3;
}, "prewarm settled");

async function viewport(width, height) {
  await tab.call("Emulation.setDeviceMetricsOverride", { width, height, screenWidth: width, screenHeight: height, deviceScaleFactor: 1, mobile: false });
  await doubleFrame();
}

async function navigate(supplier) {
  const url = new URL(origin);
  // Both the token fragment and ?supplier are stripped by the app. A new
  // fragment alone would be a same-document navigation after the DIY case.
  url.searchParams.set("fixtureNavigation", randomBytes(8).toString("hex"));
  if (supplier) url.searchParams.set("supplier", supplier);
  url.hash = new URLSearchParams({ token });
  const previous = await evaluate(() => performance.timeOrigin);
  await tab.call("Page.navigate", { url: url.href });
  await until(() => evaluate(previous => performance.timeOrigin !== previous && document.body?.dataset.providerView
    && document.querySelector("#app-shell")?.hidden === false, previous), "supplier mounted");
  await instrument();
}

async function instrument() {
  await evaluate((views, roots, ids) => {
    function probe(view) {
      const root = document.querySelector(roots[views.indexOf(view)]);
      if (!root) return null;
      const slots = view === "openai" ? ids.map(id => root.querySelector(id)) : [...root.querySelectorAll(":scope > [data-slot]")];
      return { view, visible: roots.filter(id => document.querySelector(id)?.checkVisibility()), scroll: scrollY,
        overflow: document.documentElement.scrollWidth - document.documentElement.clientWidth,
        slots: slots.map(el => {
          const rect = el.getBoundingClientRect();
          return { rect: [rect.top, rect.left, rect.width, rect.height], bottom: rect.bottom, key: el.dataset.renderKey,
            visible: el.checkVisibility(), text: el.innerText.trim(), overflow: el.scrollHeight - el.clientHeight };
        }) };
    }
    const perf = [];
    const switcher = document.querySelector("#provider-switch");
    let pressed;
    switcher.addEventListener("pointerdown", event => {
      const view = event.target.closest("[data-provider]")?.dataset.provider;
      pressed = view ? { view, time: event.timeStamp } : null;
    });
    switcher.addEventListener("click", event => {
      const target = pressed;
      pressed = null;
      if (!target || event.target.closest("[data-provider]")?.dataset.provider !== target.view) return;
      const sample = { frames: [] };
      perf.push(sample);
      requestAnimationFrame(function measure() {
        sample.frames.push(probe(target.view));
        if (sample.frames.length === 2) sample.ms = performance.now() - target.time;
        if (sample.frames.length < 3) requestAnimationFrame(measure);
      });
    });
    window.switchFixture = { probe, perf };
  }, views, roots, slots);
}

const coords = selector => evaluate(value => {
  const r = document.querySelector(value).getBoundingClientRect();
  return { x: r.left + r.width / 2, y: r.top + r.height / 2 };
}, selector);
const mouse = async point => {
  await tab.call("Input.dispatchMouseEvent", { type: "mousePressed", button: "left", clickCount: 1, ...point });
  await tab.call("Input.dispatchMouseEvent", { type: "mouseReleased", button: "left", clickCount: 1, ...point });
};
const select = async (name, real = false) => {
  const selector = '#provider-switch button[data-provider="' + name + '"]';
  if (real) await mouse(await coords(selector));
  else await evaluate(selector => document.querySelector(selector).click(), selector);
};
const probe = name => evaluate(view => window.switchFixture.probe(view), name);
const percentile = (values, p) => [...values].sort((a, b) => a - b)[Math.max(0, Math.ceil(p * values.length) - 1)] ?? null;
function foreign(view, text, account) {
  if (/STALE_BOOT|STALE_EPOCH/.test(text)) return true;
  if (view === "openai") return /222,222|233,333|333,333/.test(text);
  if (view === "google") return /111,111|222,222|233,333/.test(text);
  if (view !== "anthropic") return false;
  return /111,111|333,333/.test(text) || (account === "school" && text.includes("233,333"))
    || (account === "personal" && text.includes("222,222"));
}
const check = async (name, operation) => {
  try { await operation(); results.set(name, null); console.log("PASS " + name); }
  catch (error) { results.set(name, error.message); console.error("FAIL " + name + ": " + error.message); }
};

async function geometry() {
  const missing = [];
  for (const [width, height] of screens) {
    const screen = width + "x" + height;
    await viewport(width, height);
    for (const theme of themes) {
      await evaluate(t => { document.documentElement.dataset.theme = t; }, theme);
      let ref;
      for (const name of views) {
        await select(name);
        await doubleFrame();
        const sample = await probe(name);
        ref ??= sample;
        if (sample.slots.length !== 4 || sample.visible.length !== 1 || sample.overflow > 1) missing.push(screen + ":" + name + ":layout");
        if (name === "overview") {
          const density = await evaluate(() => {
            const rows = [...document.querySelectorAll("#ov-r1a .ov-model-row")];
            const limit = parseFloat(getComputedStyle(document.querySelector("#ov-r1a")).getPropertyValue("--glance-r1a-row"));
            return { rows: rows.length, max: Math.max(0, ...rows.map(row => row.getBoundingClientRect().height)), limit,
              lineCount: document.querySelector("#ov-r1b-band").children.length,
              wraps: [...document.querySelector("#ov-r1b-band").children].some(el => {
                const range = document.createRange();
                range.selectNodeContents(el);
                return new Set([...range.getClientRects()].map(rect => rect.top)).size > 1;
              }) };
          });
          if (density.rows !== 3 || (width > 900 && density.max > density.limit) || density.lineCount > 4 || density.wraps) {
            missing.push(screen + ":" + theme + ":overview:density");
          }
        }
        for (const [index, slot] of sample.slots.entries()) {
          const target = ref.slots[index];
          const delta = target ? Math.max(...slot.rect.map((n, i) => Math.abs(n - target.rect[i]))) : Infinity;
          rectShift = Math.max(rectShift, delta);
          if (delta !== 0 || slot.overflow > 1 || slot.bottom > (limits[screen] ?? Infinity)) {
            missing.push(screen + ":" + theme + ":" + name + ":r" + index + ":shift=" + delta);
          }
        }
        if (theme === "graphite" && name === "openai") tokens[screen] = sample.slots.map(slot => slot.rect);
        const shot = screen + "-" + theme + "-" + name + ".png";
        await delay(150);
        const { data } = await tab.call("Page.captureScreenshot", { format: "png", fromSurface: true });
        await writeFile(path.join(output, shot), Buffer.from(data, "base64"));
        screenshots.push(shot);
      }
    }
  }
  await evaluate(() => { document.documentElement.dataset.theme = "graphite"; });
  assert.equal(missing.length, 0, missing.slice(0, 12).join("; "));
}

async function perf() {
  for (const [width, height] of [[1440, 900], [1280, 720], [390, 844]]) {
    await viewport(width, height);
    await select("overview");
    await evaluate(() => { window.switchFixture.perf.length = 0; });
    for (let i = 0; i < 60; i++) {
      for (const name of ["openai", "anthropic", "google", "overview"]) {
        await select(name, true);
        await doubleFrame();
      }
    }
    await doubleFrame();
    const samples = await evaluate(() => window.switchFixture.perf);
    assert.equal(samples.length, 240);
    for (const sample of samples) {
      assert.equal(sample.frames.length, 3);
      for (const frame of sample.frames) {
        if (!frame || frame.visible.length !== 1 || frame.slots.length !== 4 || frame.slots.some(s => !s.visible || !s.text)) whiteFrames++;
        if (frame?.slots.some(s => foreign(frame.view, s.text))) bleed++;
      }
    }
    measurements[width + "x" + height] = samples.map(s => s.ms);
  }
  for (const [size, samples] of Object.entries(measurements)) assert.ok(percentile(samples, .95) <= 100, size);
}

async function repeatableFences() {
  // Capture the live store from the existing app.js prewarm bridge. The
  // supplier views, HTTP transport, subscriptions and stats all share it.
  const { identifier } = await tab.call("Page.addScriptToEvaluateOnNewDocument", {
    source: 'window.addEventListener("tokenscope:glance-prewarm", e => { window.fixtureStore = e.detail.store; }, { once: true });',
  });
  try {
    await navigate();
    await warm();
  } finally { await tab.call("Page.removeScriptToEvaluateOnNewDocument", { identifier }); }

  await evaluate(() => {
    const store = window.fixtureStore;
    if (!store) throw new Error("App prewarm bridge missing");
    const samples = [];
    let frame;
    function observe(kind) {
      const view = document.body.dataset.providerView;
      const sample = window.switchFixture.probe(view);
      const account = document.querySelector('#an-r1a [aria-pressed="true"]')?.dataset.slotAccount;
      const tiles = view === "anthropic" ? [...document.querySelectorAll("#an-r1a [data-slot-account]")]
        .map(button => [button.dataset.slotAccount, button.innerText]) : [];
      const { bootId, scopeEpoch } = store.fence();
      const errors = [];
      if (view === "anthropic") {
        const expected = { school: "222,222", personal: "233,333" };
        if (!expected[account] || !sample.slots[1]?.text.includes(expected[account])) errors.push("wrong selected total");
        if (tiles.length !== 2 || tiles.some(([slot, text]) => !text.includes(expected[slot]))) errors.push("wrong account tile");
      }
      if (sample.visible.length !== 1 || sample.slots.length !== 4) errors.push("visible roots/slots");
      for (const [index, slot] of sample.slots.entries()) {
        let ids;
        try { ids = JSON.parse(slot.key); } catch { /* reported below with the slot index */ }
        if (!slot.visible || !Array.isArray(ids) || !ids.length) {
          errors.push("missing render keys: " + index);
          continue;
        }
        for (const id of ids) {
          const entry = store.peek({ id });
          if (!entry || entry.fence?.bootId !== bootId || entry.fence.scopeEpoch !== scopeEpoch) {
            errors.push("stale generation: " + id);
            continue;
          }
          const { provider, accountKey, poolScope, timeRange } = entry.key;
          if (view === "overview") {
            if (entry.view !== "overview" || !["openai", "anthropic", "google", "all"].includes(provider))
              errors.push("overview: " + id);
          } else if (provider !== view) errors.push("provider: " + id);
          if (view === "anthropic" && (index === 0 ? !["school", "personal"].includes(accountKey) : accountKey !== account))
            errors.push("account: " + id);
          if (view === "google" && !["opaque-google", "all"].includes(accountKey)) errors.push("instance: " + id);
          if (poolScope === "flow" && timeRange !== "1h") errors.push("range: " + id);
        }
      }
      samples.push({ kind, view, account, tiles, bootId, scopeEpoch, errors, texts: sample.slots.map(s => s.text) });
    }
    const observer = new MutationObserver(() => observe("mutation"));
    observer.observe(document.body, { subtree: true, childList: true, characterData: true,
      attributes: true, attributeFilter: ["data-render-key", "aria-pressed", "data-provider-view"] });
    function tick() { observe("frame"); frame = requestAnimationFrame(tick); }
    tick();
    window.fenceProbe = { pending: {}, observe, stop() { observer.disconnect(); cancelAnimationFrame(frame); return samples; } };
  });
  const inject = (route, ...values) => config.set(route, values);
  const send = (route, force = false) => evaluate((path, force) => window.fixtureStore.request(path, { force }), route, force);
  const finish = id => evaluate(id => window.fenceProbe.pending[id], id);
  const begin = async (path, id) => {
    const route = path.split("?")[0];
    const count = observed.get(route) ?? 0;
    await evaluate((path, id) => { window.fenceProbe.pending[id] = window.fixtureStore.request(path); }, path, id);
    await until(() => (observed.get(route) ?? 0) > count, id + ": sent");
  };
  let samples;
  const switchAccount = async slot => {
    await evaluate(slot => document.querySelector('#an-r1a [data-slot-account="' + slot + '"]').click(), slot);
    await doubleFrame();
  };
  try {
    inject(scheme, { waitMs: 600 });
    await begin(scheme, "cross");
    const elapsed = await evaluate(() => {
      const start = performance.now();
      for (const view of ["anthropic", "google"]) {
        document.querySelector('#provider-switch [data-provider="' + view + '"]').click();
        window.fenceProbe.observe("switch");
      }
      return performance.now() - start;
    });
    assert.ok(elapsed < 50, "cross-provider switch took " + elapsed + " ms");
    await doubleFrame();
    await select("anthropic");
    await switchAccount("school");
    await switchAccount("personal");
    assert.equal((await finish("cross")).status, "accepted");
    await doubleFrame();

    inject(scheme, { waitMs: 600 }, {});
    await begin(scheme, "select-slots");
    const fast = await evaluate(() => {
      const start = performance.now();
      for (const slot of ["school", "personal", "school"]) {
        // Each click can replace both buttons. Never click a detached node.
        document.querySelector('#an-r1a [data-slot-account="' + slot + '"]').click();
        if (document.querySelector('#an-r1a [aria-pressed="true"]').dataset.slotAccount !== slot) return false;
        window.fenceProbe.observe("switch");
      }
      return performance.now() - start < 50;
    });
    assert.ok(fast, "school/personal/school selection");
    await doubleFrame();
    assert.equal((await send(scheme, true)).status, "accepted");
    assert.equal((await finish("select-slots")).reason, "superseded");

    // Hold reset/day identities fixed. Different request URLs race for
    // identical projected keys, so the older response must hit reorder.
    const at = Date.now();
    const n = seq + 1;
    inject(snapshot, { at, waitMs: 600, snapshotSeq: n }, { at, snapshotSeq: n + 1 },
      { at, snapshotSeq: n + 2, codex: n });
    await begin(snapshot + "?view=openai", "reorder");
    assert.equal((await send(snapshot + "?view=openai&scope=all")).status, "accepted");
    assert.equal((await finish("reorder")).reason, "reorder");
    assert.equal((await send(snapshot + "?view=overview")).status, "accepted");
    const pools = await evaluate(route => window.fixtureStore.query({ route, poolScope: "pool:primary" })
      .map(e => [e.key.provider, e.fence.snapshotSeq]), snapshot);
    assert.ok(pools.some(([provider, seq]) => provider === "openai" && seq === n + 1));
    assert.ok(pools.some(([provider, seq]) => provider === "google" && seq === n + 2));

    await select("overview");
    inject(observations, { waitMs: 600, staleLabel: "STALE_BOOT" });
    await begin(observations + "?instanceKey=opaque-google", "reboot");
    generation = { bootId: "B2", scopeEpoch: 1 };
    seq = 0;
    assert.equal((await send(bootstrap)).status, "accepted");
    assert.equal((await send(observations)).status, "accepted");
    await select("google");
    assert.equal((await finish("reboot")).reason, "stale_boot");
    await warm();
    await select("overview");
    await send(scheme);
    await select("anthropic");
    await warm();
    inject(observations, { waitMs: 600, staleLabel: "STALE_EPOCH" });
    await begin(observations + "?instanceKey=opaque-google", "epoch");
    generation.scopeEpoch++;
    const before = observed.get(scheme);
    assert.equal((await send(scheme)).status, "accepted");
    await until(() => observed.get(scheme) >= before + 2, "active generation revalidation");
    await send(bootstrap);
    await send(observations);
    await select("google");
    assert.equal((await finish("epoch")).reason, "epoch");
    await warm();

    await select("overview");
    await warm();
    const oneHour = () => evaluate(() => document.querySelector("#ov-r2b").dataset.renderKey);
    const original = await oneHour();
    inject(flow, { waitMs: 600 });
    assert.equal((await send(flow + "?range=6h&bucketSeconds=300")).status, "accepted");
    assert.equal(await oneHour(), original);
    const windows = await evaluate(() => window.fixtureStore.query({ poolScope: "flow" }).map(e => e.key.timeRange));
    assert.ok(windows.includes("1h") && windows.includes("6h"));
    inject(scheme, { omit: "reasons" });
    assert.equal((await send(scheme)).reason, "schema");
    inject(observations, { validUntil: new Date(Date.now() + 30000).toISOString() });
    assert.equal((await send(observations)).status, "accepted");
    inject(observations, { status: 503 }, { status: 503 }, { status: 503 });
    for (let i = 0; i < 3; i++) assert.equal((await send(observations)).status, "failed");
    const withdrawn = await evaluate(route => window.fixtureStore.query({ route, poolScope: "pool:primary" })[0], observations);
    assert.equal(withdrawn.withdrawalReason, "disconnected");
    assert.equal(withdrawn.value.current.remainingPercent, null);
    assert.ok(Number.isFinite(withdrawn.historicalReading.value.current.remainingPercent));
    await send(bootstrap);
    await doubleFrame();
  } finally {
    config.clear();
    rejected = (await stats()).rejected;
    samples = await evaluate(() => window.fenceProbe.stop());
    for (const { view, account, tiles, texts } of samples) {
      // Only the selector intentionally shows both accounts side by side.
      if (texts.some((text, i) => foreign(view, text, i ? account : null))
          || tiles.some(([slot, text]) => foreign(view, text, slot))) bleed++;
    }
    const invalid = samples.find(s => s.errors.length);
    assert.ok(!invalid, invalid && invalid.view + ": " + invalid.errors.join("; "));
    assert.equal(bleed, 0);
  }
  for (const account of ["school", "personal"]) {
    assert.ok(samples.some(s => s.kind === "frame" && s.view === "anthropic" && s.account === account),
      account + " never rendered");
  }
  for (const [boot, epoch] of [["B1", 1], ["B2", 1], ["B2", 2]]) {
    assert.ok(samples.some(s => s.kind === "frame" && s.view === "google" && s.bootId === boot && s.scopeEpoch === epoch),
      "missing Google frame in " + boot + "/" + epoch);
  }
  for (const key of ["schema", "superseded", "stale_boot", "epoch", "reorder", "revision_regress"]) {
    assert.ok(rejected[key] >= 1, key);
  }
}

const listeners = async () => {
  const { root } = await tab.call("DOM.getDocument");
  const counts = [];
  for (const selector of roots) {
    const { nodeId } = await tab.call("DOM.querySelector", { nodeId: root.nodeId, selector });
    const { object } = await tab.call("DOM.resolveNode", { nodeId });
    const response = await tab.call("DOMDebugger.getEventListeners", { objectId: object.objectId, depth: -1 });
    await tab.call("Runtime.releaseObject", { objectId: object.objectId });
    counts.push(response.listeners.length);
  }
  return counts;
};

async function keys(key) {
  const options = { key, code: key, windowsVirtualKeyCode: { Tab: 9, Escape: 27 }[key] };
  await tab.call("Input.dispatchKeyEvent", { type: "keyDown", ...options });
  await tab.call("Input.dispatchKeyEvent", { type: "keyUp", ...options });
}

async function verifyScroll() {
  await viewport(1440, 900);
  await select("openai");
  const cycle = ["overview", "anthropic", "google", "openai"];
  let sharedMaxScroll = Infinity, sharedFold = Infinity;
  for (const name of cycle) {
    await select(name);
    await doubleFrame();
    const metrics = await evaluate(view => {
      const root = document.querySelector(view === "overview" ? "#overview-dashboard"
        : view === "openai" ? "#dashboard-grid" : "#" + view + "-view");
      const lower = root?.querySelector(view === "openai" ? "#realtime" : '[data-slot="r2b"]');
      return {
        maxScroll: document.scrollingElement.scrollHeight - document.scrollingElement.clientHeight,
        fold: lower ? lower.getBoundingClientRect().bottom + scrollY : Infinity,
      };
    }, name);
    sharedMaxScroll = Math.min(sharedMaxScroll, metrics.maxScroll);
    sharedFold = Math.min(sharedFold, metrics.fold);
  }
  const sharedAboveFold = Math.min(Math.floor(sharedFold) - 1, sharedMaxScroll);
  assert.ok(sharedAboveFold >= 120, "all four views must support the 120px probe");
  // At top (y = 0), switching stays at top with 0px slot shift across all four views.
  await evaluate(() => scrollTo({ top: 0, behavior: "instant" }));
  const topReference = (await probe("openai")).slots.map(slot => slot.rect);
  assert.equal(topReference.length, 4);
  for (const name of cycle) {
    await select(name);
    const sample = await probe(name);
    assert.equal(sample.scroll, 0, name + " scroll at 0");
    assert.deepEqual(sample.slots.map(slot => slot.rect), topReference, name + " rectShift at 0");
  }
  // Above the fold (mid-card), switching resets scroll to top (0) so cards never open half-scrolled.
  for (const y of [120, sharedAboveFold]) {
    for (const name of cycle) {
      await evaluate(y => scrollTo({ top: y, behavior: "instant" }), y);
      assert.equal(await evaluate(() => Math.round(scrollY)), y, "pre-switch scroll at " + y + " before " + name);
      await select(name);
      const sample = await probe(name);
      assert.equal(sample.scroll, 0, name + " mid-card switch resets scroll from " + y);
      assert.deepEqual(sample.slots.map(slot => slot.rect), topReference, name + " rectShift after reset from " + y);
    }
  }
  // Below the fold (deep scroll), switching remembers and restores per-view scroll depth.
  await evaluate(() => scrollTo({ top: 2000, behavior: "instant" }));
  assert.equal((await probe("openai")).scroll, 2000);
  await select("overview");
  await select("openai");
  assert.equal((await probe("openai")).scroll, 2000);
  const changeRange = await evaluate(() => {
    const button = [...document.querySelectorAll(".history-range-switcher button")].find(el =>
      el.offsetWidth && el.getAttribute("aria-pressed") === "false");
    button?.click();
    return !!button;
  });
  assert.equal(changeRange, true, "exercise an actual OpenAI time range control");
  const range = () => evaluate(() => document.querySelector('.history-range-switcher button[aria-pressed="true"]')?.textContent.trim());
  const chosen = await range();
  assert.ok(chosen);
  await select("anthropic");
  await select("openai");
  assert.equal(await range(), chosen);
  const previous = await evaluate(() => performance.timeOrigin);
  await tab.call("Page.reload");
  await until(() => evaluate(previous => performance.timeOrigin !== previous && document.body?.dataset.providerView === "openai"
    && document.querySelector("#app-shell")?.hidden === false, previous),
    "same-tab reload");
  await warm();
  await instrument();
  assert.equal(await range(), chosen);
}

async function motion() {
  await select("overview");
  const transition = () => evaluate(() => {
    const style = getComputedStyle(document.querySelector("#ov-r1a [data-live]"));
    return [style.transitionProperty, style.transitionDuration.split(",").map(value =>
      parseFloat(value) * (value.trim().endsWith("ms") ? 1 : 1000))];
  });
  assert.deepEqual(await transition(), ["opacity, color", [120, 120]]);
  await tab.call("Emulation.setEmulatedMedia", { features: [{ name: "prefers-reduced-motion", value: "reduce" }] });
  try { assert.ok((await transition())[1].every(value => value <= .001)); }
  finally { await tab.call("Emulation.setEmulatedMedia", { features: [] }); }
  await evaluate(() => { document.documentElement.dataset.reduceMotion = "true"; });
  try { assert.ok((await transition())[1].every(value => value <= .001)); }
  finally { await evaluate(() => { delete document.documentElement.dataset.reduceMotion; }); }
}

async function readouts() {
  await select("overview");
  const button = "#ov-r1b button.glance-period";
  const band = "#ov-r1b-band";
  const required = ["111,111", "455,555", "333,333"];
  await evaluate(selector => {
    const el = document.createElement("button");
    document.querySelector(selector).before(el);
    el.focus();
    window.focusBefore = el;
  }, button);
  try { await keys("Tab"); }
  finally { await evaluate(() => window.focusBefore.remove()); }
  assert.ok(await evaluate((btn, band, required) => {
    const read = document.querySelector(band).innerText;
    const table = document.querySelector("#ov-breakdown").innerText;
    return document.activeElement.matches(btn) && required.every(number => read.includes(number) && table.includes(number));
  }, button, band, required));
  await keys("Escape");
  assert.equal(await evaluate(band => document.querySelector(band).innerText.includes("111,111"), band), false);
  await evaluate(selector => document.querySelector(selector).scrollIntoView({ block: "center" }), button);
  const location = await coords(button);
  const open = () => evaluate(selector => document.querySelector(selector).getAttribute("aria-expanded") === "true", button);
  await mouse(location);
  assert.equal(await open(), true);
  await keys("Escape");
  await tab.call("Emulation.setTouchEmulationEnabled", { enabled: true });
  try {
    await tab.call("Input.dispatchTouchEvent", { type: "touchStart", touchPoints: [location] });
    await tab.call("Input.dispatchTouchEvent", { type: "touchEnd", touchPoints: [] });
    await until(open, "touch pin");
  } finally { await tab.call("Emulation.setTouchEmulationEnabled", { enabled: false }); }
  const ax = JSON.stringify((await tab.call("Accessibility.getFullAXTree")).nodes);
  for (const number of required) assert.ok(ax.includes(number), number + " missing from AX tree");
}

async function diy() {
  const original = settings;
  const id = await evaluate(() => document.querySelector("#forecast-models").dataset.cardId);
  settings = { cardSpans: { [id]: 7, history: 8 }, cardOrder: ["history", id], hiddenCards: [] };
  try {
    await navigate("openai");
    await until(() => evaluate(() => document.body.dataset.glanceAligned === "false"), "nonbalanced layout from fixture");
    await warm();
    await delay(200);
    await doubleFrame();
    const rows = () => evaluate(() => [...document.querySelector("#dashboard-grid").children].map(el => [el.id, el.style.gridRowEnd]));
    const reference = await rows();
    assert.ok(reference.some(([, rule]) => rule.startsWith("span ")));
    let shell;
    for (const view of ["overview", "anthropic", "google"]) {
      await select(view);
      await doubleFrame();
      const rectangle = (await probe(view)).slots.map(slot => slot.rect);
      shell ??= rectangle;
      assert.deepEqual(rectangle, shell);
      assert.deepEqual(await rows(), reference);
    }
    await select("openai");
    await doubleFrame();
    assert.deepEqual(await rows(), reference);
    assert.equal(await evaluate(() => document.querySelector("#dashboard-grid").classList.contains("glance-layout")), false);
  } finally { settings = original; }
}

async function t12() {
  schemeMode = { validUntil: null, dropPool: true, googleBucket: 60 };
  try {
    await navigate();
    await warm();
    await select("anthropic");
    const claude = await evaluate(() => document.querySelector("#an-r1a").innerText);
    assert.match(claude, /必要池|适用性/);
    assert.equal(await evaluate(() => document.querySelectorAll('#an-r1a .glance-ring[data-state="live"]').length), 0);
    await select("google");
    const google = await evaluate(() => ({
      balance: document.querySelector("#gg-r1a").innerText, flow: document.querySelector("#gg-r2b").innerText,
      live: document.querySelectorAll('#gg-r1a .glance-ring[data-state="live"]').length,
    }));
    assert.match(google.balance, /Fixture group/);
    assert.match(google.balance, /读数.*当时余/);
    assert.equal(google.live, 0);
    assert.doesNotMatch(google.flow, /落在.*小时桶/);
  } finally { schemeMode = {}; }
}

async function offlineAudit() {
  assert.equal(graceful, true, "Chrome must close normally and flush Local State");
  const local = JSON.parse(await readFile(path.join(profile, "Local State"), "utf8"));
  const listFiles = async directory => {
    try { return (await readdir(path.join(profile, directory), { recursive: true, withFileTypes: true }))
      .filter(item => item.isFile()).map(item => path.join(item.parentPath || path.join(profile, directory), item.name)); }
    catch (error) { if (error.code === "ENOENT") return []; throw error; }
  };
  const crxFiles = await listFiles("component_crx_cache");
  let crxCachedHashes = 0;
  let crxPayloadFiles = 0;
  for (const file of crxFiles) {
    if (path.basename(file) === "metadata.json") {
      try {
        const meta = JSON.parse(await readFile(file, "utf8"));
        crxCachedHashes += Object.keys(meta?.hashes || {}).length;
      } catch { crxPayloadFiles++; }
    } else {
      crxPayloadFiles++;
    }
  }
  const updateApps = local.updateclientdata?.apps && typeof local.updateclientdata.apps === "object"
    ? Object.values(local.updateclientdata.apps).filter(app => app && (app.dlrc || app.cohort || app.pf || app.pv))
    : [];
  const evidence = { localState: true, network_time: Boolean(local.network_time?.network_time_mapping),
    optimization_guide_fetch: Boolean(local.optimization_guide?.predictionmodelfetcher?.last_fetch_success),
    updateclientdata_active_apps: updateApps.length,
    component_crx_cache_payload_files: crxPayloadFiles,
    component_crx_cache_hashes: crxCachedHashes,
    optimization_guide_model_store_entries: (await listFiles("optimization_guide_model_store")).length,
    external_origins: [...external] };
  await writeFile(path.join(output, "outbound-probe.json"), JSON.stringify(evidence, null, 2) + "\n");
  assert.ok(!evidence.network_time && !evidence.optimization_guide_fetch && !evidence.updateclientdata_active_apps
    && !evidence.component_crx_cache_payload_files && !evidence.component_crx_cache_hashes
    && !evidence.optimization_guide_model_store_entries && !external.size, JSON.stringify(evidence));
}

async function stop() {
  if (chrome) {
    const finished = new Promise(resolve => {
      if (chrome.exitCode !== null || chrome.signalCode !== null) resolve(true);
      else chrome.once("exit", () => resolve(true));
    });
    if (browser?.conn.readyState === WebSocket.OPEN) {
      browser.conn.send(JSON.stringify({ id: 999999, method: "Browser.close" }));
      graceful = await Promise.race([finished, delay(6000).then(() => false)]);
    }
    if (!graceful && chrome.exitCode === null && chrome.signalCode === null) {
      chrome.kill();
      await Promise.race([finished, delay(3000)]);
    }
  }
  tab?.conn.close();
  browser?.conn.close();
  if (server) { server.closeAllConnections(); await new Promise(resolve => server.close(resolve)); }
}

await check("T1 Node-safe modules, VM anchors, and synchronous switching", async () => {
  for (const name of ["supplier-store", "glance-shell", "overview-dashboard"]) await import(
    new URL("../../src/TokenScope.App/wwwroot/" + name + ".js", import.meta.url).href);
  const code = await readFile(path.join(web, "providers.js"), "utf8");
  let at = -1;
  for (const marker of [" switch --", " Codex capacity --", "async function refreshForecast(",
    " Claude Code --", 'document.addEventListener("visibilitychange"']) {
    const next = code.indexOf(marker);
    assert.ok(next > at, marker);
    at = next;
  }
  assert.ok(code.split("\n").filter(line => line.startsWith("import ")).every(line => line.endsWith(";")));
  const css = await readFile(path.join(web, "glance-shell.css"), "utf8");
  for (const [, props] of css.matchAll(/transition:\s*([^;]+)/g)) assert.ok(props.split(",").every(p =>
    /^(opacity|color|stroke|fill|border-color|background-color)\s/.test(p.trim())));
  const js = await Promise.all((await readdir(web)).filter(f => f.endsWith(".js")).map(f => readFile(path.join(web, f), "utf8")));
  assert.doesNotMatch(js.join("\n"), /(?:from\s+|import\(\s*)["']\.\/(?:supplier-store|glance-shell|overview-dashboard)\.js\?/);
  const nativeTitle = /(?:<[^>]*\s|\.)title\s*=(?!>)|\.setAttribute\(\s*["']title["']/i;
  for (const [file, marker] of [["supplier-store.js"], ["glance-shell.js"], ["overview-dashboard.js"],
    ["claude-forecast.js", "const schemePath ="], ["t3-dashboard.js", "const glanceReasons ="],
    ["providers.js", "const overviewRoute ="]]) {
    const source = await readFile(path.join(web, file), "utf8");
    const offset = marker ? source.indexOf(marker) : 0;
    assert.ok(offset >= 0, file + " glance anchor");
    assert.doesNotMatch(source.slice(offset), nativeTitle, file + " H07 native title");
  }
  const switching = code.slice(code.indexOf("function applyProvider("), code.indexOf("function initializeProviderSwitch("));
  assert.doesNotMatch(switching, /scrollTop\s*=\s*0|replaceChildren\(\s*\)|forgetForecast\(|clearClaudeAccount\(|scrollTo\(\s*0/);
  assert.match(code, /glanceRouteTimes\.set\(id,\s*\{[\s\S]*?backoff:/, "R2-A: prewarm done() must initialize integer backoff");
  for (const reason of ["balance_unavailable", "mapping_unavailable", "pool_unavailable", "expired", "no_history",
    "native_coverage_unknown", "t3_coverage_unknown", "coverage_unknown", "no_coverage", "pending_usage",
    "t3_overlap_excluded", "estimate_unavailable", "model_unknown", "undated_turn", "t3_hourly_buckets",
    "refresh_pending", "refresh_failed"]) {
    assert.ok(code.includes(reason + ":"), "R2-B: syncOverviewStatus must map C1 reason " + reason);
  }
});

await mkdir(output, { recursive: true });
try {
  await start();
  await viewport(1280, 720);
  await navigate();
  await check("T2 fresh opens Overview at the baseline top bar height", async () => {
    assert.equal(await evaluate(() => document.body.dataset.providerView), "overview");
    assert.deepEqual((await probe("overview")).visible, ["#overview-dashboard"]);
    assert.equal(await evaluate(() => parseFloat(getComputedStyle(document.documentElement).getPropertyValue("--topbar-height"))), 114);
  });
  await select("openai", true);
  await doubleFrame();
  cold = await evaluate(() => window.switchFixture.perf[0]?.ms ?? null);
  assert.ok(Number.isFinite(cold), "cold OpenAI switch must produce a timing");
  await select("overview");
  await warm();
  await check("T3 eight viewports × five themes × four matching slots", geometry);
  const initialListeners = await listeners();
  await check("T4 real pointer switches, 60 rounds per viewport", perf);
  await check("T5 no white frames in first three frames", () => assert.equal(whiteFrames, 0));
  await check("T9 bounded store and no new listeners after 60 rounds", async () => {
    const report = await stats();
    assert.ok(report.entries <= 256 && report.bytes <= 4 * 1024 * 1024 && report.inflight <= 6);
    assert.deepEqual(await listeners(), initialListeners);
  });
  await check("T6 slow switch, account, revision, restart and range fences", repeatableFences);
  await check("T7 per-view scroll, range and same-tab reload", verifyScroll);
  await check("T8 accent/opacity transitions and reduced motion", motion);
  await check("T10 focus, keyboard, click, touch and exact accessible readout", readouts);
  await check("T11 custom layout keeps row spans and other shells aligned", diy);
  await check("T12 pool gap, fine bucket, withdrawn balance", t12);
} catch (error) {
  await check("L3 fixture readiness", () => { throw error; });
} finally {
  await stop();
  if (profile) {
    try { await check("Chrome outbound isolation", offlineAudit); }
    finally {
      const cleanup = path.resolve(profile);
      assert.equal(path.dirname(cleanup), path.resolve(tmpdir()));
      assert.ok(path.basename(cleanup).startsWith("tokenscope-l3-"));
      await rm(cleanup, { recursive: true, force: true });
    }
  }
  const all = Object.values(measurements).flat();
  await writeFile(path.join(output, "tokens.json"), JSON.stringify(tokens, null, 2) + "\n");
  await writeFile(path.join(output, "switch-perf.json"), JSON.stringify({
    git_sha: sha, p95_switch_ms: all.length ? Math.max(...Object.values(measurements).map(ts => percentile(ts, .95))) : null,
    rect_shift_px: rectShift, white_frames: whiteFrames, bleed_count: bleed,
    viewports: screens.map(([w, h]) => w + "x" + h), p50_switch_ms: percentile(all, .5),
    max_switch_ms: all.length ? Math.max(...all) : null, cold_first_switch_ms: cold, rejected,
    tokens: "tokens.json", chrome: { version: chromeVersion, flags },
    outbound_check: results.get("Chrome outbound isolation") === null ? "clean" : "failed",
    screenshots, checks: Object.fromEntries(results),
  }, null, 2) + "\n");
  const failed = [...results.values()].filter(value => value !== null).length;
  console.log("RESULT total=" + results.size + " passed=" + (results.size - failed) + " failed=" + failed);
  process.exitCode = failed ? 1 : 0;
}
