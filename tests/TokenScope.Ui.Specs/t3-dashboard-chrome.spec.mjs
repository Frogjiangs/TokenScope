// Windows Chrome, the actual dashboard assets, and either a synthetic T3 response
// or a running staged dashboard. Real screenshots require --local-real-shots;
// private field values are masked without removing columns or source rows.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { randomBytes } from "node:crypto";
import { existsSync } from "node:fs";
import { mkdir, mkdtemp, readFile, readdir, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { setTimeout as delay } from "node:timers/promises";

const arg = name => process.argv.includes(name) ? process.argv[process.argv.indexOf(name) + 1] : null;
const endpoint = arg("--endpoint"), shots = arg("--shots"), privateShots = arg("--local-real-shots");
const quotaErrors = process.argv.includes("--quota-errors") && !endpoint;
const quotaWidth = Number(arg("--quota-width") || 1440), quotaTheme = arg("--quota-theme") || "graphite";
const root = fileURLToPath(new URL("../../src/TokenScope.App/wwwroot/", import.meta.url));
const exe = [process.env.CHROME_PATH, path.join(process.env.ProgramFiles || "", "Google/Chrome/Application/chrome.exe")]
  .find(name => name && existsSync(name));
assert.ok(exe, "Google Chrome not found; set CHROME_PATH.");
const profileRoot = arg("--profile-root");
const profile = await mkdtemp(path.join(profileRoot || tmpdir(), "tokenscope-t3-review-"));
const now = Date.now(), hour = 3600000, day = 24 * hour;
const stamp = time => new Date(time).toISOString();
const source = (name, active) => ({ name, state: active ? "ready" : "empty", version: "1.0",
  turns: active ? 20 : 0, lastActivityAt: active ? stamp(now - hour) : null, error: null, instances: [] });
const model = (provider, instanceId, name, turns, totalTokens, tokenStatus, rest = {}) => ({
  provider, instanceId, model: name, modelStatus: name ? "observed" : "unknown", observedModels: name ? [name] : [],
  requestedModels: [], turns, totalTokens, tokenStatus,
  inputTokens: totalTokens == null ? null : Math.round(totalTokens * .8),
  cachedInputTokens: totalTokens == null ? null : 0, cacheCreationTokens: null,
  outputTokens: totalTokens == null ? null : totalTokens - Math.round(totalTokens * .8),
  reasoningTokens: null, firstActivityAt: stamp(now - 2 * hour), lastActivityAt: stamp(now - hour), ...rest });
function fixture(range) {
  const times = [5, 4, 2, 1, 0].map(offset => Math.floor(now / day) * day - offset * day);
  const models = range === "24h" ? [model("codex", "codex", "gpt-6.2-astra", 1, 0, "complete")] : [
    model("codex", "codex", "gpt-6.2-astra", 12, 685960, "complete"),
    model("codex", "second-instance", "gpt-6.2-astra", 2, 59300, "partial"),
    model("gateway", "gateway", "gpt-6.2-astra", 1, 0, "complete"),
    model("claudeAgent", "claude-work", "claude-opus-4-8", 5, 256130, "partial"),
    model("gemini", "gemini", "gemini-pro", 2, null, "unavailable"),
    model("codex", "codex", null, 1, 0, "complete", { modelStatus: "mixed", observedModels: ["gpt-6.2-sol", "gpt-6.2-astra"] }),
    model("local", "local", null, 1, null, "unavailable", { requestedModels: ["custom-requested-model"] }),
  ];
  const turns = models.reduce((sum, m) => sum + m.turns, 0);
  const sole = range === "24h", start = range === "all" ? null : now - (sole ? day : range === "7d" ? 7 * day : 30 * day);
  const interval = sole ? hour : day, row = models[0];
  const point = (slot, turns, totalTokens, tokenStatus) => ({
    startsAt: stamp(sole ? Math.floor((now - hour) / hour) * hour : times[slot]), turns, totalTokens, tokenStatus });
  const series = sole ? [[point(0, 1, 0, "complete")]] : [
    [point(0, 4, 300000, "complete"), point(2, 3, 0, "complete"), point(3, 5, 385960, "complete")],
    [point(0, 1, 59300, "partial"), point(4, 1, null, "unavailable")],
    [point(0, 1, 0, "complete")],
    [point(1, 2, 185000, "complete"), point(3, 3, 71130, "partial")],
    [point(1, 2, null, "unavailable")], [point(2, 1, 0, "complete")], [point(4, 1, null, "unavailable")],
  ];
  models.forEach((m, i) => { m.timeline = series[i]; });
  return { generatedAt: stamp(now), range, startsAt: start == null ? null : stamp(start), endsAt: stamp(now),
    state: "ready", usageScope: "main_agent", overlapsNativeLedgers: true, bucketMinutes: interval / 60000,
    sources: [source("T3 Code", true), source("T3 School", false)],
    totals: { turns, totalTokens: sole ? 0 : 1001390, inputTokens: sole ? 0 : 801112, outputTokens: sole ? 0 : 200278,
      tokenStatus: sole ? "complete" : "partial", cachedInputTokens: 0, cacheCreationTokens: null, reasoningTokens: null, lastActivityAt: row.lastActivityAt },
    coverage: { completeTurns: sole ? 1 : 16, partialTurns: sole ? 0 : 4, unavailableTurns: sole ? 0 : 4,
      observedModelTurns: sole ? 1 : 22, mixedModelTurns: sole ? 0 : 1, unknownModelTurns: sole ? 0 : 1, undatedTurns: 0,
      readableSources: 2, unavailableSources: 0, sourceStatus: "complete",
      ...(range === "7d" ? { nativeModelRecoveredTurns: 3, nativeUsageRecoveredTurns: 2 }
        : range === "all" ? { nativeModelRecoveredTurns: 1, nativeUsageRecoveredTurns: 0 }
        : range === "30d" ? { nativeModelRecoveredTurns: 0, nativeUsageRecoveredTurns: 0 } : {}) },
    models, timeline: sole ? series[0] : [point(0, 6, 359300, "partial"), point(1, 4, 185000, "partial"),
      point(2, 4, 0, "complete"), point(3, 8, 457090, "partial"), point(4, 2, null, "unavailable")] };
}
let server, chrome, socket, fixtureState = "ready", slowRange = null, publishNewTurn = false;
let limitsState = "ready", releaseLimits, releaseUsage, limitReads = 0;
function limitsFixture(state) {
  const group = "Gemini Models";
  const window = (id,usedPercent,groupName=group) => ({
    id, group:groupName,label:groupName+" · "+id,kind:id.endsWith("5h")?"session":"weekly",
    windowDurationMins:id.endsWith("5h")?300:10080, usedPercent,
    resetsAt:usedPercent ? stamp(now+hour) : null,state:"observed",
  });
  const first = {sourceName:"T3 A",instanceId:"ag",state:"ready",checkedAt:stamp(now-30000),stale:false,
    windows:[window("a-5h",0.329405),window("a-week",92.4265),window("b-5h",0,"Other Models"),window("b-week",100,"Other Models")]};
  const result = {source:"t3-provider-cache",generatedAt:stamp(now),state:"ready",issues:[],instances:[first]};
  if (state === "stale") {
    result.state = "partial";
    Object.assign(first,{state:"stale",stale:true,checkedAt:stamp(now-hour)});
    Object.assign(first.windows[0],{state:"expired",resetsAt:stamp(now-hour/2)});
  }
  if (state === "partial") {
    result.state = "partial";
    result.issues.push({sourceName:"T3 C",reason:"settings_invalid"});
    // A cache read failure taints even a recently probed window.
    Object.assign(first,{state:"last_known",reason:"cache_unreadable",checkedAt:stamp(now-180000)});
    Object.assign(first.windows[0],{state:"expired",resetsAt:stamp(now-60000)});
    Object.assign(first.windows[1],{state:"missing",usedPercent:null});
    Object.assign(first.windows[2],{state:"invalid",usedPercent:null});
    result.instances.push({sourceName:"T3 B",instanceId:"ag",state:"ready",checkedAt:stamp(now-60000),
      windows:[{...window("fresh-5h",0.00015),group:null,label:"Shared <quota>"}]});
  }
  if (state === "not_found") Object.assign(result,{state:"not_found",instances:[]});
  return result;
}
try {
  let url;
  if (endpoint) {
    const raw = (await readFile(endpoint, "utf8")).replace(/^\uFEFF/, "").trim();
    url = raw.startsWith("{") ? JSON.parse(raw).url : raw;
    assert.ok(["127.0.0.1", "localhost", "[::1]"].includes(new URL(url).hostname), "Expected a local dashboard.");
  } else {
    const fixtureToken = randomBytes(24).toString("hex");
    const assets = new Set(["/", "/favicon.svg", "/app.js", "/providers.js", "/t3-dashboard.js", "/providers.css", "/styles.css",
      "/t3-dashboard.css", "/today-subagents.js", "/claude-forecast.js", "/openai-capacity.js", "/supplier-store.js",
      "/glance-shell.js", "/glance-shell.css", "/overview-dashboard.js", "/overview-dashboard.css"]);
    server = createServer(async (req, res) => {
      const u = new URL(req.url, "http://localhost"), p = u.pathname;
      if (quotaErrors && p === "/api/v1/settings") {
        res.writeHead(200,{"Content-Type":"application/json"}).end(JSON.stringify({theme:quotaTheme})); return;
      }
      if (p === "/api/v1/t3/antigravity/limits") {
        assert.equal(u.search,"");
        assert.ok(req.headers["x-tokenscope-token"] === fixtureToken);
        limitReads++;
        const state = limitsState;
        if (state === "hold") await new Promise(resolve=>{releaseLimits=resolve;});
        if (state === "failed") { res.writeHead(503).end(); return; }
        res.writeHead(200,{"Content-Type":"application/json"}).end(JSON.stringify(limitsFixture(state))); return;
      }
      if (p === "/api/v1/t3/overview") {
        assert.ok(req.headers["x-tokenscope-token"] === fixtureToken,
          "The synthetic dashboard did not send its fixture credential.");
        const range = u.searchParams.get("range");
        const responseState = fixtureState;
        if (responseState === "hold") await new Promise(resolve=>{releaseUsage=resolve;});
        if (slowRange === range) await delay(500);
        if (responseState === "failed") { res.writeHead(503).end(); return; }
        const supplier = u.searchParams.get("supplier") ?? "all";
        const data = fixture(range);
        data.supplier = supplier;
        if (supplier === "google") {
          data.startsAt = stamp(now - (range==="48h"?48:24)*hour);
          data.bucketMinutes = 60;
          const point = {startsAt:stamp(Math.floor((now-hour)/hour)*hour),turns:1,totalTokens:321,tokenStatus:"complete"};
          data.timeline = [point];
          data.models = [model("antigravity","ag","claude-via-google",1,321,"complete",{timeline:[point]})];
          data.totals = { turns:1, totalTokens:321, inputTokens:257, outputTokens:64, tokenStatus:"complete" };
          data.coverage = { completeTurns:1, partialTurns:0, unavailableTurns:0, sourceStatus:"complete" };
        }
        if (publishNewTurn && range === "7d") {
          const newTurn = model("codex", "codex", "scheduled-model-observation", 1, 100, "complete");
          const end = data.timeline.at(-1);
          newTurn.timeline = [{ startsAt: end.startsAt, turns: 1, totalTokens: 100, tokenStatus: "complete" }];
          data.models.push(newTurn); data.totals.turns++; data.totals.totalTokens += 100;
          data.totals.inputTokens += newTurn.inputTokens; data.totals.outputTokens += newTurn.outputTokens;
          data.coverage.completeTurns++; data.coverage.observedModelTurns++; end.turns++; end.totalTokens = 100; end.tokenStatus = "partial";
        }
        if (responseState === "hold") data.totals.totalTokens=76543;
        else if (responseState === "partial" || responseState === "sourceGap") {
          data.state = "partial";
          data.sources[1].state = "unsupported_schema";
          Object.assign(data.coverage, { readableSources: 1, unavailableSources: 1, sourceStatus: "partial" });
          for (const row of [data.totals, ...data.models]) if (row.tokenStatus === "complete") row.tokenStatus = "partial";
          if (responseState === "sourceGap") {
            data.sources[0].state = "empty"; data.models = []; data.timeline = [];
            data.totals = { turns: 0, totalTokens: null, tokenStatus: "unavailable" };
            for (const key of Object.keys(data.coverage)) if (key.endsWith("Turns")) data.coverage[key] = 0;
          }
        } else if (responseState !== "ready") {
          data.state = responseState === "empty" ? "ready" : responseState;
          for (const key of Object.keys(data.coverage)) if (key.endsWith("Turns")) data.coverage[key] = 0;
          Object.assign(data.coverage, { readableSources: responseState === "empty" ? 1 : 0,
            unavailableSources: responseState === "empty" ? 0 : 1, sourceStatus: responseState === "empty" ? "complete" : "unavailable" });
          data.models = []; data.timeline = [];
          data.totals = { turns: 0, totalTokens: null, tokenStatus: "unavailable" };
          data.sources = responseState === "not_found" ? [] : [{ ...source("T3 Code", false), state: "unreadable", error: "read_failed" }];
          if (responseState === "empty") {
            data.sources = [source("T3 Code", false)];
            data.totals = { turns: 0, totalTokens: 0, tokenStatus: "complete" };
          }
        }
        res.writeHead(200, { "Content-Type": "application/json" }).end(JSON.stringify(data)); return;
      }
      if (assets.has(p)) {
        try {
          const name = p === "/" ? "index.html" : p.slice(1);
          const bytes = await readFile(path.join(root, name));
          const type = { ".css": "text/css", ".html": "text/html", ".svg": "image/svg+xml", ".js": "text/javascript" }[path.extname(name)];
          res.writeHead(200, { "Content-Type": type + "; charset=utf-8" }).end(bytes);
        } catch { res.writeHead(404).end(); }
      } else { res.writeHead(503, { "Content-Type": "application/json" }).end('{"error":"unavailable"}'); }
    });
    await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
    const fixtureUrl = new URL("http://127.0.0.1:" + server.address().port);
    fixtureUrl.hash = new URLSearchParams({ token: fixtureToken }).toString();
    url = fixtureUrl.href;
  }
  const disabledFeatures = [
    "OptimizationGuideModelDownloading", "OptimizationHintsFetching", "OptimizationTargetPrediction",
    "OptimizationHints", "NetworkTimeServiceQuerying", "MediaRouter", "DialMediaRouteProvider",
    "AutofillServerCommunication", "CertificateTransparencyComponentUpdater", "Translate",
    "InterestFeedContentSuggestions", "BrowsingTopics", "PrivacySandboxSettings4",
  ];
  const env = Object.fromEntries(Object.entries(process.env).filter(([name]) =>
    !["CLAUDE_CONFIG_DIR","T3CODE_HOME"].includes(name.toUpperCase())));
  chrome = spawn(exe, ["--headless=new", "--incognito", "--no-first-run", "--no-default-browser-check", "--disable-gpu",
    "--disable-background-networking", "--disable-component-update", "--disable-default-apps", "--disable-extensions",
    "--disable-sync", "--no-pings", "--disable-domain-reliability", "--disable-breakpad", "--disable-crash-reporter",
    "--metrics-recording-only", "--disable-field-trial-config", "--no-service-autorun", "--disable-quic",
    "--proxy-server=http://127.0.0.1:1", "--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1",
    "--disable-features=" + disabledFeatures.join(","), "--disable-backgrounding-occluded-windows",
    "--disable-renderer-backgrounding", "--lang=zh-CN", "--remote-debugging-port=0",
    "--user-data-dir=" + profile, "about:blank"], { windowsHide: true, stdio: "ignore", env });
  const until = async (fn, label, timeout = 12000) => {
    const deadline = Date.now() + timeout;
    let value;
    do { value = await fn(); if (value) return value; await delay(80); } while (Date.now() < deadline);
    throw new Error("Timed out: " + label);
  };
  const port = await until(async () => { try { return (await readFile(path.join(profile, "DevToolsActivePort"), "utf8")).split(/\r?\n/)[0]; } catch { return null; } }, "starting Chrome");
  const list = await (await fetch("http://127.0.0.1:" + port + "/json/list")).json();
  socket = new WebSocket(list.find(t => t.type === "page").webSocketDebuggerUrl);
  await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = reject; });
  const jobs = new Map(); let seq = 0;
  const send = (method, params = {}) => new Promise((resolve, reject) => {
    const id = ++seq, timer = setTimeout(() => { jobs.delete(id); reject(Error("CDP timeout: " + method)); }, 10000);
    jobs.set(id, message => { clearTimeout(timer); message.error ? reject(Error("CDP failed: " + method)) : resolve(message.result); });
    socket.send(JSON.stringify({ id, method, params }));
  });
  socket.onmessage = ({ data }) => { const msg = JSON.parse(data); if (jobs.has(msg.id)) { jobs.get(msg.id)(msg); jobs.delete(msg.id); } };
  const evaluate = async expression => {
    const r = await send("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true });
    assert.ok(!r.exceptionDetails, "An expected dashboard control or value was missing.");
    return r.result.value;
  };
  const wait = (exp, label) => until(() => evaluate(exp), label, endpoint ? 40000 : 12000);
  const click = selector => evaluate(`document.querySelector(${JSON.stringify(selector)}).click()`);
  const pointerClick = async (selector) => {
    const at = await evaluate(`(() => {const e=document.querySelector(${JSON.stringify(selector)}); e.scrollIntoView({block:'nearest'}); const r=e.getBoundingClientRect(); return {x:r.x+r.width/2,y:r.y+r.height/2}; })()`);
    for (const type of ["mousePressed", "mouseReleased"]) await send("Input.dispatchMouseEvent", { type, ...at, button: "left", clickCount: 1 });
  };
  const key = async value => { await send("Input.dispatchKeyEvent", { type: "keyDown", key: value }); await send("Input.dispatchKeyEvent", { type: "keyUp", key: value }); };
  const size = (width, height = width < 500 ? 844 : 960) => send("Emulation.setDeviceMetricsOverride",
    { width, height, deviceScaleFactor: 1, mobile: false });
  await send("Page.enable");
  // A working T3 session can append turns between two HTTP requests. Compare
  // the DOM with the exact response it rendered, inside this disposable tab.
  if (endpoint) await send("Page.addScriptToEvaluateOnNewDocument", { source: `
    window.__t3ReviewResponses = new Map();
    const originalFetch = window.fetch.bind(window);
    window.fetch = async (input, ...rest) => {
      const response = await originalFetch(input, ...rest);
      const address = new URL(typeof input === 'string' ? input : input.url, location.href);
      if (address.origin === location.origin && address.pathname === '/api/v1/t3/overview' && response.ok) {
        const snapshot = await response.clone().json();
        window.__t3ReviewResponses.set(snapshot.range, snapshot);
      }
      return response;
    };` });
  await size(quotaErrors ? quotaWidth : 1440, quotaErrors && quotaWidth >= 500 ? 900 : undefined);
  if (quotaErrors) await send("Emulation.setTimezoneOverride", {timezoneId:"America/New_York"});
  await send("Page.navigate", { url });
  await wait("document.readyState === 'complete' && !!document.body.dataset.provider", "dashboard provider switch");
  assert.deepEqual(await evaluate("[...document.querySelectorAll('#provider-switch [role=tab]')].map(b=>b.textContent)"),
    ["总览", "OpenAI", "Anthropic", "Google"], "Select a supplier, not a harness.");
  const chooseSource = async value => evaluate(`(() => {
    const picker = document.querySelector('#usage-source');
    picker.value = ${JSON.stringify(value)};
    picker.dispatchEvent(new Event('change', {bubbles:true}));
    return picker.value;
  })()`);
  const waitSelected = range => wait(`document.querySelector('#t3-dashboard')?.dataset.range === ${JSON.stringify(range)} && document.querySelector('#t3-refresh').ariaDisabled === "false"`, "selected T3 range");
  const capture = async (directory, name, params = {}) => {
    const result = await send("Page.captureScreenshot", { format: "png", ...params });
    await mkdir(directory, { recursive: true });
    await writeFile(path.join(directory, name + ".png"), Buffer.from(result.data, "base64"));
  };
  const ledgerClip = () => evaluate("(() => {const b=document.querySelector('#t3-model-section').getBoundingClientRect(); return {x:b.x+scrollX,y:b.y+scrollY,width:b.width,height:b.height,scale:1}})()");
  const chartClip = () => evaluate("(() => {const b=document.querySelector('.t3-activity').getBoundingClientRect(); return {x:b.x+scrollX,y:b.y+scrollY,width:b.width,height:b.height,scale:1}})()");
  const pickTrend = async (provider, name) => evaluate(`(() => {
    const s = document.querySelector('#t3-trend-model'), p=${JSON.stringify(provider)}, name=${JSON.stringify(name)};
    const option = !p ? s.options[0] : [...s.options].find(o => { if(o.value==='all') return false; const [driver,,model]=JSON.parse(o.value); return driver===p && model===name; });
    if (!option) return false; s.value=option.value; s.dispatchEvent(new Event('change')); return true;
  })()`);
  const inspectBars = () => evaluate(`(() => {
    const plot=document.querySelector('#t3-plot'), btn=key=>plot.dispatchEvent(new KeyboardEvent('keydown',{key,bubbles:true})); btn('Home');
    return [...plot.querySelectorAll('.t3-bar')].map((bar,i) => {
      if (i) btn('ArrowRight');
      return {at:Number(bar.dataset.start),kind:bar.dataset.quality,shown:document.querySelector('.t3-reading').textContent,
        turns:document.querySelector('.t3-reading-info')?.textContent || '',zero:!!bar.querySelector('.t3-zero'),
        missing:!!bar.querySelector('.t3-no-meter'),filled:!!bar.querySelector('.t3-fill')};
    });
  })()`);
  const withScreenshotMask = async (takeShots) => {
    await evaluate(`(() => {
      const root = document.querySelector('#t3-dashboard');
      const fields = [
        ['.t3-instance', ' · 实例已隐去'],
        ['.t3-row-time', '时间已隐去'],
        ['.t3-plot-axis span:first-child', '范围起点'],
        ['.t3-plot-axis span:last-child', '范围终点'],
        ['.t3-plot-date', '所选时段 · '],
        ['.t3-model-facts dt', null],
        ['.t3-source-row > strong', '来源名称已隐去'],
        ['.t3-source-row > small', text => text.startsWith('实例：') ? '实例：已隐去' : text],
        ['#t3-source-summary', text => text.split('  ·  ')[0] + '  ·  时间已隐去'],
      ];
      const originals = new Map();
      const replaceText = (node, text) => {
        if (node.textContent === text) return;
        originals.set(node, node.textContent);
        node.textContent = text;
      };
      const redact = () => {
        for (const [selector, label] of fields) {
          for (const node of root.querySelectorAll(selector)) {
            if (label == null) {
              if (['T3 实例', '首次活动', '最近活动'].includes(node.textContent)) {
                replaceText(node.nextElementSibling, '已隐去');
              }
            } else {
              replaceText(node, typeof label === 'function' ? label(node.textContent) : label);
            }
          }
        }
      };
      // Chart switches and the 30s refresh can re-render during the captures.
      redact();
      const observer = new MutationObserver(redact);
      observer.observe(root, { childList: true, characterData: true, subtree: true });
      window.__restoreT3ScreenshotFields = () => {
        observer.disconnect();
        for (const [node, text] of originals) node.textContent = text;
        delete window.__restoreT3ScreenshotFields;
      };
    })()`);
    try {
      await takeShots();
    } finally {
      await evaluate("window.__restoreT3ScreenshotFields()");
    }
  };
  const saveRealImages = async () => withScreenshotMask(async () => {
    for (const width of [1440, 390]) {
      await size(width); await evaluate("document.activeElement.blur(); window.scrollTo(0,0)");
      await capture(privateShots, "dashboard-all-" + width);
      await capture(privateShots, "models-all-" + width, { clip: await ledgerClip(), captureBeyondViewport: true });
      await evaluate(`(() => {const s=document.querySelector('#t3-trend-model'), data=window.__t3ReviewResponses.get('all');
        const top=data.models.find(r=>r.modelStatus==='observed' && r.totalTokens>0);
        s.value=JSON.stringify([top.provider,top.modelStatus,top.model,top.observedModels||[]]);s.dispatchEvent(new Event('change'));})()`);
      await capture(privateShots, "trend-model-" + width, { clip: await chartClip(), captureBeyondViewport: true });
      await pickTrend(null, null);
    }
  });
  assert.equal(await chooseSource("all"), "all");
  await waitSelected("7d");
  assert.equal(await evaluate("document.querySelector('[data-t3-metric=tokens]')?.getAttribute('aria-pressed')"), "true", "Token trend must be the default.");
  if (quotaErrors) {
    const limits = () => evaluate("document.querySelector('#t3-limits').innerText");
    const waitLimit = state => wait(`document.querySelector('#t3-limits').dataset.state==="${state}" && document.querySelector('#t3-limit-refresh').ariaDisabled==="false"`,state);
    const total = () => evaluate("document.querySelector('#t3-total').textContent");
    const focusClick = selector => evaluate(`(() => { const b=document.querySelector('${selector}'); b.focus(); b.click(); })()`);
    await wait(`document.documentElement.dataset.theme === ${JSON.stringify(quotaTheme)}`, "test theme");
    const pressLimitRefresh = async () => {
      const before = limitReads;
      await evaluate("document.querySelector('#t3-limit-refresh').focus()");
      const enter = {key:"Enter", code:"Enter", windowsVirtualKeyCode:13, nativeVirtualKeyCode:13};
      await send("Input.dispatchKeyEvent",{...enter,type:"keyDown",text:"\r",unmodifiedText:"\r"});
      await send("Input.dispatchKeyEvent",{...enter,type:"keyUp"});
      await until(()=>limitReads > before, "quota request from Enter");
    };
    const windowEvidence = {};
    const cardEvidence = {};
    const checkWindows = async (label, payloadState, previousRows) => {
      const card = await evaluate(`(() => {
        const card = document.querySelector("#t3-limits"), style = getComputedStyle(card);
        const contentRight = card.getBoundingClientRect().right - parseFloat(style.borderRightWidth) - parseFloat(style.paddingRight);
        const maxRight = Math.max(...[...card.querySelectorAll(".t3-section-heading, .t3-window, .t3-limit-note")]
          .map(el=>el.getBoundingClientRect().right));
        return {contentRight,maxRight,tracks:style.gridTemplateColumns};
      })()`);
      assert.ok(card.maxRight <= card.contentRight + 1, label + " card clips its contents: " + JSON.stringify(card));
      cardEvidence[label] = card;
      const rows = await evaluate(`(() => [...document.querySelectorAll("#t3-limits .t3-window")].map(row => {
        const note = row.querySelector(".t3-window-observation"), bar = row.querySelector(".t3-meter i");
        const palette = getComputedStyle(row);
        const color = token => { const sample = document.createElement("i");
          sample.style.color = palette.getPropertyValue(token).trim(); return sample.style.color; };
        return {state:row.dataset.state, text:row.innerText, note:note?.innerText,
          checkedAt:note?.querySelector("time")?.dateTime,
          besideValue:note?.nextElementSibling.matches(".t3-percent, .t3-no-limit"),
          raw:[...row.querySelectorAll(".t3-percent [title]")].map(n=>n.title),
          bar:bar && getComputedStyle(bar).backgroundColor, accent:color("--accent"), muted:color("--muted"),
          overflow:row.scrollWidth - row.clientWidth};
      }))()`);
      const expected = limitsFixture(payloadState).instances.flatMap(instance =>
        instance.windows.map(window => ({...window, checkedAt:instance.checkedAt})));
      assert.equal(rows.length, expected.length);
      rows.forEach((row, i) => {
        const window = expected[i];
        assert.equal(row.state, window.state, label);
        if (previousRows.includes(i)) {
          assert.equal(row.checkedAt, window.checkedAt, label + " probe time, not response time");
          assert.match(row.note, /^上次探测 · \S/);
          assert.ok(row.besideValue, label + " observation must accompany this number");
        } else {
          assert.equal(row.note, undefined, label + " current observations stay current");
        }
        assert.equal(row.text.includes("已重置，等新读数"), window.state === "expired", label);
        assert.ok(row.overflow <= 1, label + " window text must fit");
        if (window.usedPercent === null) {
          assert.deepEqual(row.raw, []); assert.equal(row.bar, null);
        } else {
          assert.deepEqual(row.raw, [`剩余 ${100-window.usedPercent}%`, `已用 ${window.usedPercent}%`]);
          assert.notEqual(row.accent, row.muted);
          assert.equal(row.bar, previousRows.includes(i) ? row.muted : row.accent, label);
        }
      });
      windowEvidence[label] = rows;
    };
    const captureQuota = async name => {
      if (!shots) return;
      const clip = await evaluate(`(() => {
        const card = document.querySelector("#t3-limits");
        card.scrollIntoView({block:"start"});
        const sticky = document.querySelector(".topbar").getBoundingClientRect().bottom;
        window.scrollBy(0, card.getBoundingClientRect().top - sticky - 8);
        const box = card.getBoundingClientRect();
        return {x:box.left+scrollX,y:box.top+scrollY,width:box.width,height:box.height,scale:1};
      })()`);
      await capture(shots,name,{clip,captureBeyondViewport:false});
    };
    limitsState="hold";
    await click('[data-provider=google]'); await waitSelected("48h");
    await until(()=>releaseLimits,"independent quota request");
    assert.equal(await total(),"321");
    assert.match(await limits(),/正在读取/);
    await chooseSource("all"); await waitSelected("7d");
    releaseLimits(); releaseLimits=null;
    assert.ok(await evaluate("document.querySelector('#t3-limits').hidden && document.querySelector('#t3-limit-readings').textContent.includes('正在读取')"));
    limitsState="partial"; fixtureState="hold";
    await click('[data-provider=google]'); await waitLimit("partial");
    await until(()=>releaseUsage,"independent usage request");
    assert.equal(await total(),"321", "Returning from all/7d must restore Google/48h before its refresh resolves.");
    assert.equal(await evaluate("document.querySelector('[data-t3-range][aria-pressed=true]').dataset.t3Range"),"48h");
    for (const s of ["上次已知","无法读取缓存","已重置，等新读数","重置前余 99.67%","已用 0.33%","未报告百分比","额度读数无效","T3 B","Shared <quota>","已用 <0.01%","剩 >99.99%","T3 配置格式有误"])
      assert.ok((await limits()).includes(s),s);
    assert.equal(await evaluate("document.querySelectorAll('#t3-limits .t3-meter').length"),3);
    const instances = await evaluate("[...document.querySelectorAll('.t3-limit-instance')].map(i=>i.innerText)");
    assert.equal(instances.length,2);
    assert.match(instances[0],/T3 A · 实例 ag[\s\S]*未报告百分比[\s\S]*额度读数无效/);
    assert.match(instances[1],/T3 B · 实例 ag[\s\S]*Shared <quota>/);
    assert.doesNotMatch(instances[1],/陈旧|上次|0\.33%/);
    assert.doesNotMatch(instances[0], /探测已陈旧/);
    await checkWindows("lastKnown", "partial", [0,1,2,3]);
    await captureQuota("quota-partial-usage-loading");
    fixtureState="failed";
    assert.deepEqual(await evaluate(`(() => {
      document.querySelector('[data-t3-range="24h"]').click();
      return [document.querySelector("#t3-dashboard").dataset.state, document.querySelector("#t3-total").textContent,
        document.querySelector("[data-t3-range][aria-pressed=true]").dataset.t3Range];
    })()`), ["ready","321","24h"]);
    await wait("document.querySelector('#t3-dashboard').dataset.state==='failed'","failed selected range");
    releaseUsage(); releaseUsage=null;
    assert.equal(await total(),"321");
    assert.match(await evaluate("document.querySelector('#t3-notice').innerText"),/T3 用量读取失败（503）。 仍显示近 48 小时/);
    assert.match(await evaluate("document.querySelector('#t3-interval').innerText"),/^刷新失败 · 显示上一范围 · /);
    assert.doesNotMatch(await evaluate("document.querySelector('.t3-activity').innerText"),/正在核对|待获取/);
    assert.doesNotMatch(await limits(),/503/);
    assert.doesNotMatch(await evaluate("document.querySelector('#t3-dashboard').innerText"),/76,543/);
    assert.match(await limits(),/已用 0.33%/);
    limitsState="stale"; await pressLimitRefresh(); await waitLimit("partial");
    await wait("document.querySelector('#t3-limit-readings').textContent.includes('探测已陈旧')", "stale probe replacing last-known response");
    await checkWindows("staleProbe", "stale", [0,1,2,3]);
    await captureQuota("quota-stale-probe");
    limitsState="ready"; await pressLimitRefresh(); await waitLimit("ready");
    assert.equal(await evaluate("document.activeElement.id"),"t3-limit-refresh");
    for (const s of ["剩 99.67%","剩 7.57%","已用 92.43%","剩 100%","已用 0%","未提供重置时间","剩 0%","已用 100%"]) assert.ok((await limits()).includes(s),s);
    assert.doesNotMatch(await limits(),/上次|陈旧|已重置|未报告百分比|T3 B/);
    await checkWindows("fresh", "ready", []);
    await captureQuota("quota-ok-usage-failed");
    fixtureState="ready"; await focusClick("#t3-refresh"); await waitSelected("24h");
    assert.equal(await evaluate("document.activeElement.id"),"t3-refresh");
    assert.doesNotMatch(await evaluate("document.querySelector('.t3-activity').innerText"),/503|重试/);
    assert.equal(await total(),"321");
    limitsState="failed"; await pressLimitRefresh(); await waitLimit("failed");
    assert.match(await limits(),/额度缓存读取失败（503）.*上次/);
    assert.ok(await evaluate("document.querySelector('#t3-notice').hidden"));
    await checkWindows("http503Retained", "ready", []);
    await click('[data-t3-range="48h"]'); await waitSelected("48h");
    assert.equal(await total(),"321");
    await captureQuota("quota-failed-usage-ok");
    limitsState="ready"; await pressLimitRefresh(); await waitLimit("ready");
    await checkWindows("recovered", "ready", []);
    assert.equal(await evaluate("document.activeElement.id"),"t3-limit-refresh");
    limitsState="failed";
    await chooseSource("all"); await waitSelected("7d");
    await click('[data-provider=google]'); await waitLimit("failed"); await waitSelected("48h");
    assert.match(await limits(),/保留上次读数[\s\S]*92\.43%/);
    assert.match(await evaluate("document.querySelector('#t3-model-list').innerText"),/claude-via-google[\s\S]*Google · Antigravity/);
    limitsState="not_found"; await click("#t3-limit-refresh"); await waitLimit("not_found");
    assert.match(await limits(),/未配置 Antigravity/);
    limitsState="ready"; await click("#t3-limit-refresh"); await waitLimit("ready");
    assert.equal(await total(),"321");
    assert.doesNotMatch(await limits(),/503|上次/);
    await focusClick('.t3-links a'); assert.equal(await evaluate("document.activeElement.id"),"t3-model-title");
    await focusClick('.t3-model-row summary'); await click("#t3-refresh"); await waitSelected("48h");
    assert.ok(await evaluate("document.activeElement.matches('.t3-model-row[open] summary')"));
    await evaluate("document.querySelector('#t3-plot').focus()"); await key("Home"); await key("ArrowRight");
    const second=await evaluate("document.querySelector('#t3-plot-detail').innerText");
    await click("#t3-previous"); await click("#t3-next");
    assert.equal(await evaluate("document.querySelector('#t3-plot-detail').innerText"),second);
    if (shots) await writeFile(path.join(shots,"window-readings.json"), JSON.stringify({
      fixture:"synthetic", viewport:await evaluate("[innerWidth,innerHeight]"), theme:quotaTheme,
      browser:(await send("Browser.getVersion")).product, windows:windowEvidence, cardGeometry:cardEvidence
    },null,2));
    console.log("PASS: quota and usage responses are independent; old, missing, invalid and zero windows; scoped errors, recovery, focus and chart controls");
  } else if (process.argv.includes("--native-evidence")) {
    assert.match(await evaluate("document.querySelector('#t3-plot').getAttribute('aria-description')"), /整轮完成时间.*未完成.*开始时间/);
    for (const range of ["7d", "24h", "30d", "all"]) {
      if (range !== "7d") { await click('[data-t3-range="' + range + '"]'); await waitSelected(range); }
      const fixtureCounts = fixture(range).coverage;
      const ok = await evaluate(`(() => {
        const c=window.__t3ReviewResponses?.get(${JSON.stringify(range)})?.coverage ?? ${JSON.stringify({nativeModelRecoveredTurns:fixtureCounts.nativeModelRecoveredTurns,nativeUsageRecoveredTurns:fixtureCounts.nativeUsageRecoveredTurns})};
        const note=document.querySelector('#t3-native-evidence'), models=c.nativeModelRecoveredTurns??0, usage=c.nativeUsageRecoveredTurns??0;
        if(!note || (${Boolean(endpoint)} && (!Number.isInteger(c.nativeModelRecoveredTurns) || !Number.isInteger(c.nativeUsageRecoveredTurns)
            || (${range === "all"} && !models && !usage)))) return false;
        if(!models && !usage) return note.hidden;
        return !note.hidden && note.textContent.includes('原生证据补全') && (models ? note.textContent.includes('模型 '+models.toLocaleString('zh-CN')+' 轮') : !note.textContent.includes('模型 0 轮'))
          && (usage ? note.textContent.includes('用量 '+usage.toLocaleString('zh-CN')+' 轮') && note.textContent.includes('单条响应') : !note.textContent.includes('单条响应') && !note.textContent.includes('用量 0 轮'));
      })()`);
      assert.ok(ok, "Native evidence coverage mismatch for " + range);
    }
    if (!endpoint) {
      await pickTrend("codex","gpt-6.2-astra");
      assert.match(await evaluate("document.querySelector('#t3-trend-scope').textContent"), /1 轮记录了多个模型标识.*不拆分/);
      await pickTrend("codex","gpt-6.2-sol");
      assert.match(await evaluate("document.querySelector('#t3-plot').textContent"), /只见于 1 轮含多个模型标识的记录/);
      assert.match(await evaluate("document.querySelector('#t3-model-list').textContent"), /同一轮记录了多个模型标识，该轮用量不拆分/);
      await pickTrend(null,null);
    }
    const directory = endpoint ? privateShots : shots;
    if (directory) {
      if (endpoint) await saveRealImages();
      else { await click('[data-t3-range="7d"]'); await waitSelected("7d"); }
      for(const width of [1440,390]) {
        await size(width);
        const clip=await evaluate("(() => {const b=document.querySelector('.t3-volume').getBoundingClientRect(); return {x:b.x+scrollX,y:b.y+scrollY,width:b.width,height:b.height,scale:1}})()");
        await capture(directory, "native-evidence-"+width, {clip,captureBeyondViewport:true});
      }
    }
    console.log("PASS: range-specific native evidence counts, no empty categories, and single-response scope");
  } else {
  assert.ok(await evaluate("getComputedStyle(document.querySelector('#dashboard-grid')).display === 'none' && getComputedStyle(document.querySelector('#claude-dashboard')).display === 'none'"));
  for (const width of [1440, 390]) {
    await size(width);
    await evaluate("window.scrollTo(0,0)");
    assert.ok(await evaluate(`(() => {
      const tab = document.querySelector('#provider-switch [data-provider=google]'), b = tab.getBoundingClientRect();
      const picker = document.querySelector('#usage-source'), p = picker.getBoundingClientRect();
      return b.height > 0 && b.width > 40 && b.right <= innerWidth && document.elementFromPoint(b.x+b.width/2,b.y+b.height/2) === tab
        && p.width > 40 && p.right <= innerWidth && document.elementFromPoint(p.x+p.width/2,p.y+p.height/2) === picker;
    })()`), "The Google tab and source selector must be visible and pointer-accessible at " + width);
    const overflows = await evaluate(`[document.documentElement,...document.querySelectorAll('#t3-dashboard .card')]
      .filter(e=>e.scrollWidth > (e===document.documentElement ? innerWidth : e.clientWidth)+1)
      .map(e=>[e.className,e.scrollWidth,e.clientWidth,[...e.querySelectorAll('#t3-dashboard, #t3-dashboard *')]
        .filter(n=>n.getBoundingClientRect().right>e.getBoundingClientRect().right+1 && n.checkVisibility())
        .slice(0,6).map(n=>[n.id||String(n.className),Math.round(n.getBoundingClientRect().right)])])`);
    assert.deepEqual(overflows,[],"Horizontal overflow at " + width + ": " + JSON.stringify(overflows));
    await pointerClick('#provider-switch [data-provider=google]');
    await waitSelected("48h");
    if (!endpoint) {
      assert.equal(await evaluate("document.querySelector('#t3-total').textContent"), "321");
      assert.match(await evaluate("document.querySelector('#t3-model-list').textContent"), /claude-via-google/);
      assert.doesNotMatch(await evaluate("document.querySelector('#t3-model-list').textContent"), /gpt-6/);
    }
    await evaluate("document.querySelector('#provider-switch [data-provider=google]').focus()");
    await key("ArrowRight"); assert.equal(await evaluate("document.body.dataset.supplier"), "overview");
    await key("ArrowLeft"); await waitSelected("48h"); assert.equal(await evaluate("document.body.dataset.supplier"), "google");
    await pointerClick('#provider-switch [data-provider=anthropic]');
    assert.equal(await evaluate("document.body.dataset.provider"), "claude");
    assert.equal(await chooseSource("all"), "all");
    await waitSelected("7d");
    await evaluate("document.activeElement.blur(); window.scrollTo(0,0)");
    if (!endpoint) {
      await click('[data-t3-group="instance"]');
      await withScreenshotMask(async () => {
        const visibleFields = await evaluate(`(() => {
          const visible = (selector, text) => {
            const node = document.querySelector(selector);
            return !!node?.checkVisibility() && node.textContent.includes(text);
          };
          return {
            activityHeading: visible('.t3-column-head>span:last-child', '最近活动（本地）'),
            activityCell: visible('.t3-row-time', '时间已隐去'),
            instance: visible('.t3-instance', '实例已隐去'),
            sources: visible('#t3-sources', '数据来源'),
            sourceSummary: visible('#t3-source-summary', '2 / 2 个来源可读  ·  时间已隐去'),
          };
        })()`);
        assert.deepEqual(visibleFields, {
          activityHeading: true, activityCell: true, instance: true, sources: true, sourceSummary: true,
        }, "Screenshot redaction must retain the visible time column and sources at " + width);
        if (shots) {
          await capture(shots, "review-mask-models-" + width, {
            clip: await ledgerClip(), captureBeyondViewport: true
          });
        }
      });
      await click('[data-t3-group="model"]');
    }
    if (shots && !endpoint) {
      await capture(shots, "dashboard-" + width);
      await capture(shots, "models-" + width, { clip: await ledgerClip(), captureBeyondViewport: true });
      if (width === 1440) {
        await evaluate("document.documentElement.dataset.theme='light'");
        await capture(shots, "dashboard-light-" + width);
        await evaluate("delete document.documentElement.dataset.theme");
      }
    }
    console.log("PASS: normal provider switch, keyboard and viewport at " + width + "px");
  }
  if (endpoint) {
    for (const range of ["24h", "all"]) {
      await click('[data-t3-range="' + range + '"]'); await waitSelected(range);
      const combined = await evaluate(`(() => {
        const data = window.__t3ReviewResponses.get(${JSON.stringify(range)});
        const groups = new Map();
        for (const r of data.models) {
          const key = JSON.stringify([r.provider,r.modelStatus,r.model,r.observedModels || []]);
          const current = groups.get(key) || {amount:null, turns:0, missing:0, states:new Set()};
          if (r.totalTokens !== null) current.amount = (current.amount ?? 0) + r.totalTokens;
          if (r.totalTokens == null) current.missing += r.turns;
          current.turns += r.turns; current.states.add(r.tokenStatus); groups.set(key,current);
        }
        const rows = [...document.querySelectorAll('.t3-model-row')];
        return rows.length === groups.size && rows.every(r => {
          const g = groups.get(r.dataset.modelKey);
          const partial = g && (g.states.size > 1 || g.states.has('partial')) && g.amount != null;
          return g && r.querySelector('.t3-row-tokens strong').title === (g.amount==null?'未记录':g.amount.toLocaleString('zh-CN'))+" Token"
            && r.querySelector('.t3-row-turns').textContent.trim() === g.turns.toLocaleString('zh-CN')+' 轮'
            && !!r.querySelector('.t3-partial-label') === (partial || g.missing>0);
        });
      })()`);
      assert.ok(combined, "Per-model rollups differ from the instance ledger for " + range);
      await click('[data-t3-group="instance"]');
      const result = await evaluate(`(() => {
      const data = window.__t3ReviewResponses.get(${JSON.stringify(range)}), box = document.querySelector('#t3-dashboard');
      const rows = [...box.querySelectorAll('.t3-model-row')];
      const text = n => n == null ? '未记录' : n.toLocaleString('zh-CN');
      const match = ['ready', 'partial'].includes(data.state) && document.querySelector('#t3-total').title === text(data.totals.totalTokens) + ' Token'
        && data.models.length === rows.length && data.models.every(m => rows.some(r => r.dataset.modelKey === JSON.stringify([m.provider,m.instanceId,m.modelStatus,m.model,m.observedModels || []]) && r.querySelector('.t3-row-tokens strong').title === text(m.totalTokens)+' Token' && r.querySelector('.t3-row-turns').textContent.trim() === text(m.turns)+' 轮' && [...r.querySelectorAll('.t3-parts dd')].map(e=>e.textContent).join('|') === [m.inputTokens,m.cachedInputTokens,m.cacheCreationTokens,m.outputTokens,m.reasoningTokens].map(text).join('|')));
      return {match, positive: data.models.some(m => m.totalTokens > 0), missing: data.models.some(m => m.totalTokens == null)};
    })()`);
      assert.ok(result.match, "Rendered groups, turns or tokens did not match the staged API for " + range);
      if (range === "all") assert.ok(result.positive, "No positive model-token observation in this staged corpus.");
      await click('[data-t3-group="model"]');
      const chartMatch = await evaluate(`(() => {
        const data = window.__t3ReviewResponses.get(${JSON.stringify(range)}), select = document.querySelector('#t3-trend-model');
        const options=[...select.options].filter(o => o.value!=='all');
        const list = options.map(o => {
          const [driver,,model] = JSON.parse(o.value);
          return {o, rows:data.models.filter(r => r.provider===driver && r.modelStatus==='observed' && r.model===model)};
        }).filter(g=>g.rows.some(r=>r.totalTokens>0)).sort((a,b)=>b.rows.length-a.rows.length);
        if(!list.length) return true;
        const {o,rows} = list[0]; select.value=o.value;select.dispatchEvent(new Event('change'));
        const points=rows.flatMap(r=>r.timeline || []), plot=document.querySelector('#t3-plot'), bars=[...plot.querySelectorAll('.t3-bar')];
        const key=k=>plot.dispatchEvent(new KeyboardEvent('keydown',{key:k,bubbles:true})); key('Home');
        const check=points.length>0 && bars.length>0 && bars.every((b,i)=>{
          if(i) key('ArrowRight');
          const lower=Number(b.dataset.start), upper=i+1<bars.length?Number(bars[i+1].dataset.start):Infinity;
          const sub=points.filter(p=>Date.parse(p.startsAt)>=lower && Date.parse(p.startsAt)<upper), known=sub.filter(p=>p.totalTokens!=null);
          const expected=!sub.length?'无轮次记录':!known.length?'Token 未记录':known.reduce((sum,p)=>sum+p.totalTokens,0).toLocaleString('zh-CN')+' Token';
          const eQual=!sub.length?'gap':!known.length?'missing':sub.every(p=>p.tokenStatus==='complete')?'complete':'partial';
          return document.querySelector('.t3-reading').textContent===expected && b.dataset.quality===eQual;
        });
        select.value='all';select.dispatchEvent(new Event('change')); return check;
      })()`);
      assert.ok(chartMatch, "Per-model chart differs from the precise same-response timeline for " + range);
      console.log("PASS: " + range + " real API/model and instance ledger match; measured=" + result.positive + ", unmetered=" + result.missing);
    }
    if (privateShots) await saveRealImages();
  } else {
    assert.equal(await evaluate("document.querySelector('#t3-total').textContent"), "100.1 万");
    const globalTrend = await inspectBars();
    assert.deepEqual(globalTrend.filter(b=>b.kind!=="gap").map(b=>[b.shown,b.kind]),
      [["359,300 Token","partial"],["185,000 Token","partial"],["0 Token","complete"],["457,090 Token","partial"],["Token 未记录","missing"]]);
    assert.ok(globalTrend.some(b=>b.kind==="gap" && !b.filled && !b.zero && !b.missing) && globalTrend.some(b=>b.zero) && globalTrend.some(b=>b.missing));
    assert.ok(await pickTrend("codex","gpt-6.2-astra"));
    const series = await inspectBars();
    assert.deepEqual(series.map(b=>b.at),globalTrend.map(b=>b.at), "Switch models without moving the time axis.");
    assert.deepEqual(series.filter(b=>b.kind!=="gap").map(b=>[b.shown,b.kind,b.turns]),
      [["359,300 Token","partial"," · 5 轮"],["0 Token","complete"," · 3 轮"],["385,960 Token","complete"," · 5 轮"],["Token 未记录","missing"," · 1 轮"]]);
    assert.match(await evaluate("document.querySelector('#t3-trend-scope').textContent"), /1 轮记录了多个模型标识/);
    await pointerClick('#t3-plot [data-quality=partial]');
    assert.equal(await evaluate("document.querySelector('.t3-reading').textContent"), "359,300 Token");
    await click('[data-t3-metric="turns"]');
    assert.deepEqual((await inspectBars()).filter(b=>b.kind!=="gap").map(b=>b.shown),["5 轮","3 轮","5 轮","1 轮"]);
    await click('[data-t3-metric="tokens"]');
    assert.ok(await pickTrend("codex","gpt-6.2-sol"));
    assert.match(await evaluate("document.querySelector('#t3-plot').textContent"), /只见于 1 轮含多个模型标识的记录/);
    assert.equal(await evaluate("document.querySelectorAll('.t3-bar').length"), 0, "Do not give a mixed turn to one model.");
    assert.ok(await pickTrend("gemini","gemini-pro"));
    assert.ok((await inspectBars()).some(b=>b.missing && b.shown==="Token 未记录"));
    assert.equal(await evaluate("document.querySelector('.t3-scale').textContent"), "");
    await pickTrend(null, null);
    assert.match(await evaluate("document.querySelector('#t3-model-list').innerText"), /未记录/);
    const filter = async provider => evaluate(`(() => { const s = document.querySelector('#t3-provider-filter'); s.value = ${JSON.stringify(provider)}; s.dispatchEvent(new Event('change')); })()`);
    await filter("gemini");
    assert.equal(await evaluate("document.querySelectorAll('.t3-model-row').length"), 1);
    assert.equal(await evaluate("document.querySelector('.t3-row-tokens strong').textContent"), "未记录");
    await filter("local"); await click(".t3-model-row summary");
    assert.match(await evaluate("document.querySelector('.t3-model-row').innerText"), /未记录模型名[\s\S]*请求模型[\s\S]*custom-requested-model/);
    await filter("codex");
    assert.match(await evaluate("document.querySelector('#t3-model-list').innerText"), /多个模型标识/);
    assert.equal(await evaluate("document.querySelectorAll('.t3-model-row').length"), 2, "Combine only the same model/provider.");
    assert.match(await evaluate("document.querySelector('.t3-model-row').innerText"), /2 个实例[\s\S]*14 轮[\s\S]*745,260[\s\S]*部分记录/);
    await click('[data-t3-group="instance"]');
    assert.equal(await evaluate("document.querySelectorAll('.t3-model-row').length"), 3);
    assert.match(await evaluate("document.querySelector('#t3-model-list').innerText"), /second-instance[\s\S]*59,300[\s\S]*部分记录/);
    await click('[data-t3-group="model"]');
    await click(".t3-model-row summary");
    assert.match(await evaluate("document.querySelector('.t3-model-row[open]').innerText"), /缓存读取[\s\S]*0/);
    await click("#t3-refresh"); await waitSelected("7d");
    assert.ok(await evaluate("!!document.querySelector('.t3-model-row[open]')"), "Refresh closed the inspected model.");
    await filter("all");
    const current = await evaluate("document.querySelector('#t3-plot-detail').textContent");
    await evaluate("document.querySelector('#t3-plot').focus()"); await key("Home");
    assert.notEqual(await evaluate("document.querySelector('#t3-plot-detail').textContent"), current);
    await pickTrend("gemini","gemini-pro");
    slowRange = "30d"; await click('[data-t3-range="30d"]'); await click('[data-t3-range="24h"]');
    await waitSelected("24h"); await delay(600);
    assert.equal(await evaluate("document.querySelector('#t3-total').textContent"), "0");
    assert.equal(await evaluate("document.querySelectorAll('.t3-model-row').length"), 1);
    assert.match(await evaluate("document.querySelector('#t3-trend-model').selectedOptions[0].textContent"), /gemini-pro.*此范围无记录/);
    assert.match(await evaluate("document.querySelector('#t3-plot').textContent"), /没有此模型/);
    await pickTrend(null,null);
    fixtureState = "failed"; await click("#t3-refresh");
    await wait("document.querySelector('#t3-refresh').ariaDisabled==='false' && !document.querySelector('#t3-notice').hidden", "refresh failure");
    assert.match(await evaluate("document.querySelector('#t3-notice').textContent"), /上次/);
    assert.equal(await evaluate("document.querySelector('#t3-total').textContent"), "0");
    fixtureState = "not_found"; await click("#t3-refresh");
    await wait("document.querySelector('#t3-dashboard').dataset.state === 'not_found'", "source not found");
    assert.equal(await evaluate("document.querySelectorAll('.t3-model-row').length"), 1);
    assert.ok(await evaluate("!document.querySelector('#t3-summary').hidden"));
    assert.match(await evaluate("document.querySelector('#t3-notice').textContent"), /未找到.*仍显示.*上次成功/);
    fixtureState = "unavailable"; await click("#t3-refresh");
    await wait("document.querySelector('#t3-dashboard').dataset.state === 'unavailable'", "unreadable source");
    assert.match(await evaluate("document.querySelector('#t3-notice').textContent"), /读取/);
    fixtureState = "empty"; await click("#t3-refresh");
    await wait("!document.querySelector('#t3-summary').hidden && document.querySelector('#t3-refresh').ariaDisabled==='false'", "readable source with no turns");
    assert.equal(await evaluate("document.querySelector('#t3-total').textContent"), "0");
    assert.match(await evaluate("document.querySelector('#t3-plot').textContent"), /没有带日期的轮次/);
    fixtureState = "partial"; await click("#t3-refresh");
    await wait("document.querySelector('#t3-dashboard').dataset.state === 'partial'", "partial source");
    assert.match(await evaluate("document.querySelector('#t3-notice').textContent"), /T3 School：格式暂不支持/);
    fixtureState = "sourceGap"; await click("#t3-refresh");
    await wait("document.querySelector('#t3-refresh').ariaDisabled==='false' && document.querySelector('#t3-total').textContent === '未记录'", "empty readable source plus unavailable source");
    assert.match(await evaluate("document.querySelector('#t3-plot').textContent"), /可读来源/);
    fixtureState = "ready";
    await send("Page.reload");
    await waitSelected("7d");
    assert.equal(await evaluate("document.body.dataset.provider"), "t3", "Remember the regular dashboard tab on reload.");
    assert.equal(await evaluate("document.hidden"), false);
    const started = Date.now(); publishNewTurn = true;
    await delay(29500);
    await wait("document.querySelector('#t3-total').title==='1,001,490 Token' && [...document.querySelector('#t3-trend-model').options].some(o => o.textContent.includes('scheduled-model-observation'))","natural 30-second foreground refresh");
    console.log("PASS: untouched foreground tab picked up a new model and updated total after " + Math.round((Date.now()-started)/1000) + "s");
    console.log("PASS: partial, unknown, zero, cross-instance Token/turn trends, missing model ranges, stale refresh, source gaps and tab restore");
  }
  }
  await send("Browser.close").catch(() => {});
  await until(() => chrome.exitCode === 0, "Chrome graceful close");
  const local = JSON.parse(await readFile(path.join(profile,"Local State"),"utf8"));
  async function directoryEntries(name) {
    try { return await readdir(path.join(profile,name),{recursive:true,withFileTypes:true}); }
    catch (error) { if (error.code === "ENOENT") return []; throw error; }
  }
  const crxEntries = (await directoryEntries("component_crx_cache")).filter(file => file.isFile());
  let crxCachedHashes = 0;
  let crxPayloadFiles = 0;
  for (const entry of crxEntries) {
    const file = path.join(entry.parentPath || path.join(profile, "component_crx_cache"), entry.name);
    if (entry.name === "metadata.json") {
      try { crxCachedHashes += Object.keys(JSON.parse(await readFile(file, "utf8"))?.hashes || {}).length; }
      catch { crxPayloadFiles++; }
    } else {
      crxPayloadFiles++;
    }
  }
  const activeUpdateApps = local.updateclientdata?.apps && typeof local.updateclientdata.apps === "object"
    ? Object.values(local.updateclientdata.apps).filter(app => app && (app.dlrc || app.cohort || app.pf || app.pv))
    : [];
  const outbound = {
    localState:true,
    networkTime:Boolean(local.network_time?.network_time_mapping),
    optimizationGuideFetch:Boolean(local.optimization_guide?.predictionmodelfetcher?.last_fetch_success),
    updateClientDataActiveApps:activeUpdateApps.length,
    componentCrxCachePayloadFiles:crxPayloadFiles,
    componentCrxCacheHashes:crxCachedHashes,
    optimizationGuideModelStoreEntries:(await directoryEntries("optimization_guide_model_store")).length,
  };
  const {localState,...signals} = outbound;
  const clean = !Object.values(signals).some(Boolean);
  if (shots) await writeFile(path.join(shots,"t3-outbound-check.json"),
    JSON.stringify({...outbound,outbound_check:clean ? "clean" : "dirty"},null,2));
  assert.ok(clean, `Unexpected Chrome background activity: ${JSON.stringify(outbound)}`);
} finally {
  socket?.close();
  if (chrome && chrome.exitCode === null && chrome.signalCode === null) chrome.kill();
  server?.closeAllConnections(); server?.close();
  if (!profileRoot && path.dirname(path.resolve(profile)) === path.resolve(tmpdir()) && path.basename(profile).startsWith("tokenscope-t3-review-")) {
    await rm(profile, { recursive: true, force: true, maxRetries: 4, retryDelay: 150 });
  }
}
