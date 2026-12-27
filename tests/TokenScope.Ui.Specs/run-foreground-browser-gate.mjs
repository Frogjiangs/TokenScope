import { spawn, spawnSync } from "node:child_process";
import {
  appendFileSync,
  createWriteStream,
  existsSync,
  mkdirSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import path from "node:path";
import process from "node:process";
import { fileURLToPath } from "node:url";
import { DatabaseSync } from "node:sqlite";
import { formatTokens } from "../../src/TokenScope.App/wwwroot/t3-dashboard.js";

const sleep = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));

function parseArguments(argv) {
  const options = { outputDirectory: "", edgePath: "", skipBuild: false };
  for (let index = 0; index < argv.length; index += 1) {
    const argument = argv[index];
    if (argument === "--skip-build") {
      options.skipBuild = true;
    } else if (argument === "--output") {
      options.outputDirectory = argv[++index] || "";
    } else if (argument === "--edge") {
      options.edgePath = argv[++index] || "";
    } else {
      throw new Error(`Unknown argument: ${argument}`);
    }
  }
  return options;
}

function findEdge(explicitPath) {
  const candidates = [
    explicitPath,
    process.env.ProgramFiles
      ? path.join(process.env.ProgramFiles, "Microsoft", "Edge", "Application", "msedge.exe")
      : "",
    process.env["ProgramFiles(x86)"]
      ? path.join(process.env["ProgramFiles(x86)"], "Microsoft", "Edge", "Application", "msedge.exe")
      : "",
  ].filter(Boolean);
  const found = candidates.find(candidate => existsSync(candidate));
  if (!found) throw new Error("Microsoft Edge was not found.");
  return path.resolve(found);
}

function ensureNewOutputDirectory(requested, outputsRoot) {
  const stamp = new Date().toISOString().replaceAll(/[-:.TZ]/g, "");
  const output = path.resolve(
    requested || path.join(outputsRoot, `tokenscope-foreground-browser-gate-${stamp}`),
  );
  const relative = path.relative(outputsRoot, output);
  if (!relative || relative.startsWith("..") || path.isAbsolute(relative)) {
    throw new Error(`Output must be a new child of ${outputsRoot}`);
  }
  if (existsSync(output)) throw new Error(`Output already exists: ${output}`);
  mkdirSync(output, { recursive: false });
  return output;
}

function runChecked(command, args, { cwd, logPath }) {
  const result = spawnSync(command, args, {
    cwd,
    encoding: "utf8",
    windowsHide: true,
    timeout: 120_000,
  });
  writeFileSync(
    logPath,
    `${result.stdout || ""}${result.stderr || ""}`,
    "utf8",
  );
  if (result.error) throw result.error;
  if (result.status !== 0) {
    throw new Error(`${command} exited with code ${result.status}; see ${logPath}`);
  }
}

function sqliteInstant(date) {
  return date.toISOString().replace("Z", "0000Z");
}

function seedOfficialQuotaFixture(databasePath, now) {
  const database = new DatabaseSync(databasePath);
  try {
    database.exec("PRAGMA busy_timeout = 5000; BEGIN IMMEDIATE;");
    const qualityEpochRow = database.prepare(`
      SELECT quality_epoch AS epoch, COUNT(*) AS rows
      FROM token_samples
      WHERE provider = 'codex'
      GROUP BY quality_epoch
      ORDER BY rows DESC, quality_epoch DESC
      LIMIT 1;
    `).get();
    const qualityEpoch = Number(qualityEpochRow?.epoch);
    if (!Number.isInteger(qualityEpoch) || Number(qualityEpochRow?.rows) < 1) {
      throw new Error("The isolated canonical token epoch was not available.");
    }
    const insert = database.prepare(`
      INSERT INTO quota_samples (
        event_key, provider, session_id, observed_at, window_name,
        used_percent, window_minutes, resets_at, plan_type, provenance,
        source, fetched_at, quality_epoch
      ) VALUES (?, 'codex', NULL, ?, 'primary', ?, 10080, ?, 'pro',
        'OfficialLive', 'codex_app_server_v2', ?, ?);
    `);
    const admit = database.prepare(`
      UPDATE quota_sample_admissions
      SET account_scope_hash = ?,
          account_scope_source = 'account_read_email_v1',
          series_key = ?,
          material_fingerprint = ?,
          admission_state = 'accepted',
          reason_code = 'official_fixture',
          break_before = 0,
          decided_at = ?
      WHERE event_key = ? AND admission_state = 'pending';
    `);
    const accountScope = "a".repeat(64);
    const seriesKey = "b".repeat(64);
    const resetAt = sqliteInstant(new Date(now.getTime() + 7 * 86400000));
    const used = [26, 32, 39];
    for (let index = 0; index < used.length; index += 1) {
      const observed = sqliteInstant(
        new Date(now.getTime() - (used.length - index) * 5 * 60000),
      );
      const eventKey = `foreground-official-quota-${index}`;
      insert.run(
        eventKey,
        observed,
        used[index],
        resetAt,
        observed,
        qualityEpoch,
      );
      const admitted = admit.run(
        accountScope,
        seriesKey,
        String(index + 1).repeat(64),
        observed,
        eventKey,
      );
      if (admitted.changes !== 1) {
        throw new Error(`Official quota admission failed for ${eventKey}.`);
      }
    }
    database.exec("COMMIT;");
    const audit = database.prepare(`
      SELECT COUNT(*) AS rows,
             COUNT(DISTINCT series_key) AS series_count,
             MIN(used_percent) AS minimum_used,
             MAX(used_percent) AS maximum_used
      FROM admitted_quota_samples_v12
      WHERE source = 'codex_app_server_v2'
        AND series_key = ?;
    `).get(seriesKey);
    return {
      qualityEpoch,
      rows: Number(audit.rows),
      seriesCount: Number(audit.series_count),
      minimumUsed: Number(audit.minimum_used),
      maximumUsed: Number(audit.maximum_used),
      source: "codex_app_server_v2",
      seriesKey,
    };
  } catch (error) {
    try {
      database.exec("ROLLBACK;");
    } catch {
    }
    throw error;
  } finally {
    database.close();
  }
}

async function waitFor(predicate, timeoutMilliseconds, description, interval = 100) {
  const deadline = Date.now() + timeoutMilliseconds;
  let lastError = null;
  while (Date.now() < deadline) {
    try {
      const value = await predicate();
      if (value) return value;
    } catch (error) {
      lastError = error;
    }
    await sleep(interval);
  }
  throw new Error(
    `Timed out waiting for ${description}${lastError ? `: ${lastError.message}` : ""}`,
  );
}

class CdpClient {
  constructor(socket) {
    this.socket = socket;
    this.nextId = 0;
    this.pending = new Map();
    socket.addEventListener("message", event => {
      const message = JSON.parse(String(event.data));
      if (!message.id || !this.pending.has(message.id)) return;
      const pending = this.pending.get(message.id);
      this.pending.delete(message.id);
      clearTimeout(pending.timer);
      if (message.error) {
        pending.reject(new Error(`CDP ${pending.method}: ${message.error.message}`));
      } else {
        pending.resolve(message.result);
      }
    });
    socket.addEventListener("close", () => {
      for (const pending of this.pending.values()) {
        clearTimeout(pending.timer);
        pending.reject(new Error("CDP socket closed."));
      }
      this.pending.clear();
    });
  }

  static async connect(url) {
    const socket = new WebSocket(url);
    await new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error("CDP connection timed out.")), 10_000);
      socket.addEventListener("open", () => {
        clearTimeout(timer);
        resolve();
      }, { once: true });
      socket.addEventListener("error", () => {
        clearTimeout(timer);
        reject(new Error("CDP connection failed."));
      }, { once: true });
    });
    return new CdpClient(socket);
  }

  send(method, params = {}, timeoutMilliseconds = 10_000) {
    const id = ++this.nextId;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new Error(`CDP ${method} timed out.`));
      }, timeoutMilliseconds);
      this.pending.set(id, { method, resolve, reject, timer });
      this.socket.send(JSON.stringify({ id, method, params }));
    });
  }

  async evaluate(expression, { awaitPromise = false, timeout = 10_000 } = {}) {
    const result = await this.send("Runtime.evaluate", {
      expression,
      returnByValue: true,
      awaitPromise,
      userGesture: true,
    }, timeout);
    if (result.exceptionDetails) {
      throw new Error(`Browser evaluation failed: ${JSON.stringify(result.exceptionDetails)}`);
    }
    return result.result?.value;
  }

  close() {
    try {
      this.socket.close();
    } catch {
    }
  }
}

const instrumentationSource = String.raw`
(() => {
  const originalFetch = window.fetch.bind(window);
  const nativeSetTimeout = window.setTimeout.bind(window);
  const nativeClearTimeout = window.clearTimeout.bind(window);
  const trackedTimeouts = new Set();
  const timeoutMetadata = new Map();
  let activeTimeout = null;
  window.setTimeout = (handler, milliseconds, ...args) => {
    let handle = null;
    const metadata = {
      milliseconds: Number(milliseconds),
      scheduledAt: performance.now(),
      stack: new Error("timer scheduled").stack,
    };
    const wrapped = typeof handler === "function"
      ? (...callbackArgs) => {
          trackedTimeouts.delete(handle);
          timeoutMetadata.delete(handle);
          const previous = activeTimeout;
          activeTimeout = metadata;
          try {
            return handler(...callbackArgs);
          } finally {
            activeTimeout = previous;
          }
        }
      : handler;
    handle = nativeSetTimeout(wrapped, milliseconds, ...args);
    trackedTimeouts.add(handle);
    timeoutMetadata.set(handle, metadata);
    return handle;
  };
  window.clearTimeout = handle => {
    trackedTimeouts.delete(handle);
    timeoutMetadata.delete(handle);
    return nativeClearTimeout(handle);
  };
  const NativeEventSource = window.EventSource;
  const trackedEventSources = new Set();
  class TrackedEventSource extends NativeEventSource {
    constructor(...args) {
      super(...args);
      trackedEventSources.add(this);
    }
    close() {
      trackedEventSources.delete(this);
      return super.close();
    }
  }
  window.EventSource = TrackedEventSource;
  const gate = {
    phase: "initial",
    requests: [],
    focusEvents: [],
    visibilityEvents: [],
    runtimeErrors: [],
    auxiliaryDelayMilliseconds: 0,
    failGraphRequests: false,
    pauseProductActivityForInteraction() {
      for (const source of [...trackedEventSources]) source.close();
      for (const handle of [...trackedTimeouts]) nativeClearTimeout(handle);
      trackedTimeouts.clear();
    },
  };
  const pathOf = value => {
    const url = new URL(
      typeof value === "string" ? value : value?.url || String(value),
      location.href,
    );
    return url.pathname + url.search;
  };
  const graphKind = requestPath => {
    if (requestPath.startsWith("/api/v1/history/series?")) return "history";
    if (requestPath.startsWith("/api/v1/analytics/token-flow?")) return "advanced";
    if (requestPath.startsWith("/api/v1/quota/history?")) return "quota";
    return null;
  };
  const isAuxiliary = requestPath =>
    requestPath === "/api/v1/usage/summary"
    || requestPath === "/api/v1/usage/capacity"
    || requestPath.startsWith("/api/v1/sessions");
  const delay = milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds));
  window.__tokenscopeForegroundGate = gate;
  window.fetch = async (input, init) => {
    const requestPath = pathOf(input);
    const entry = {
      phase: gate.phase,
      path: requestPath,
      graphKind: graphKind(requestPath),
      auxiliary: isAuxiliary(requestPath),
      foreground: requestPath === "/api/v1/live/foreground-refresh",
      method: String(init?.method || input?.method || "GET").toUpperCase(),
      startedAt: performance.now(),
      settledAt: null,
      outcome: "pending",
      stack: graphKind(requestPath) ? new Error("graph fetch").stack : null,
      timerOrigin: graphKind(requestPath) && activeTimeout
        ? { ...activeTimeout }
        : null,
    };
    gate.requests.push(entry);
    try {
      if (gate.phase === "foreground-fail" && entry.auxiliary) {
        await delay(gate.auxiliaryDelayMilliseconds);
      }
      if (gate.phase === "foreground-fail" && entry.graphKind && gate.failGraphRequests) {
        await delay(80);
        entry.outcome = "injected-503";
        entry.settledAt = performance.now();
        return new Response(JSON.stringify({ error: "injected foreground graph failure" }), {
          status: 503,
          headers: { "content-type": "application/json" },
        });
      }
      const response = await originalFetch(input, init);
      entry.outcome = "http-" + response.status;
      entry.settledAt = performance.now();
      return response;
    } catch (error) {
      entry.outcome = error?.name || "fetch-error";
      entry.settledAt = performance.now();
      throw error;
    }
  };
  window.addEventListener("focus", () => {
    gate.focusEvents.push({ phase: gate.phase, at: performance.now() });
  }, true);
  document.addEventListener("visibilitychange", () => {
    gate.visibilityEvents.push({
      phase: gate.phase,
      at: performance.now(),
      hidden: document.hidden,
    });
  }, true);
  window.addEventListener("error", event => {
    gate.runtimeErrors.push({
      kind: "error",
      message: String(event.error?.stack || event.message || "unknown error").slice(0, 2000),
    });
  }, true);
  window.addEventListener("unhandledrejection", event => {
    gate.runtimeErrors.push({
      kind: "unhandledrejection",
      message: String(event.reason?.stack || event.reason || "unknown rejection").slice(0, 2000),
    });
  }, true);
})();
`;

const curveSnapshotExpression = String.raw`
(() => ({
  history: {
    line: document.querySelector("#history-chart .line-path")?.getAttribute("d") || "",
    gap: document.querySelector("#history-chart .gap-path")?.getAttribute("d") || "",
    empty: document.querySelector("#history-chart")?.classList.contains("empty") ?? true,
  },
  advanced: {
    paths: [...document.querySelectorAll("#advanced-flow-paths path")]
      .map(path => path.getAttribute("d") || ""),
    empty: document.querySelector("#advanced-flow-chart")?.classList.contains("empty") ?? true,
  },
  quota: {
    line: document.querySelector("#quota-history-chart .quota-history-line")
      ?.getAttribute("d") || "",
    empty: document.querySelector("#quota-history-chart")?.classList.contains("empty") ?? true,
  },
}))()
`;

function curveSnapshotIsPopulated(snapshot) {
  return Boolean(
    snapshot
      && !snapshot.history.empty
      && snapshot.history.line.length > 1
      && !snapshot.advanced.empty
      && snapshot.advanced.paths.some(value => value.length > 1)
      && !snapshot.quota.empty
      && snapshot.quota.line.length > 1,
  );
}

function curvesEqual(left, right) {
  return JSON.stringify(left) === JSON.stringify(right);
}

async function stopOwnedProcess(child, timeoutMilliseconds = 5_000) {
  if (!child || child.exitCode !== null) return;
  const exited = new Promise(resolve => child.once("exit", resolve));
  child.kill();
  await Promise.race([exited, sleep(timeoutMilliseconds)]);
  if (child.exitCode === null) child.kill("SIGKILL");
}

const options = parseArguments(process.argv.slice(2));
const specDirectory = path.dirname(fileURLToPath(import.meta.url));
const repositoryRoot = path.resolve(specDirectory, "..", "..");
const workspaceRoot = path.resolve(repositoryRoot, "..", "..");
const outputsRoot = path.join(workspaceRoot, "outputs");
mkdirSync(outputsRoot, { recursive: true });
const outputDirectory = ensureNewOutputDirectory(options.outputDirectory, outputsRoot);
const runtimeDirectory = path.join(outputDirectory, "runtime");
const sessionsRoot = path.join(outputDirectory, "dense-public-sessions");
const edgeProfile = path.join(outputDirectory, "edge-profile");
mkdirSync(runtimeDirectory);
mkdirSync(edgeProfile);

const summaryPath = path.join(outputDirectory, "summary.json");
const screenshotPath = path.join(outputDirectory, "foreground-failure-last-good.png");
const cliStdoutPath = path.join(outputDirectory, "cli.stdout.log");
const cliStderrPath = path.join(outputDirectory, "cli.stderr.log");
const edgeStdoutPath = path.join(outputDirectory, "edge.stdout.log");
const edgeStderrPath = path.join(outputDirectory, "edge.stderr.log");
const generatorLogPath = path.join(outputDirectory, "fixture-generator.log");
const quotaSeedPath = path.join(outputDirectory, "official-quota-seed.json");
const buildLogPath = path.join(outputDirectory, "cli-build.log");
const commandsPath = path.join(outputDirectory, "commands.txt");
const endpointPath = path.join(runtimeDirectory, "dashboard.endpoint");
const cliProject = path.join(repositoryRoot, "src", "TokenScope.Cli", "TokenScope.Cli.csproj");
const cliDll = path.join(
  repositoryRoot,
  "src",
  "TokenScope.Cli",
  "bin",
  "Release",
  "net8.0",
  "TokenScope.Cli.dll",
);
const fixtureGenerator = path.join(specDirectory, "generate-public-demo-fixture.mjs");
const edgePath = findEdge(options.edgePath);
const commands = [];
const checks = [];
let cliProcess = null;
let edgeProcess = null;
let cdp = null;
let fatalError = null;
let evidence = null;
let focusMechanism = null;

const addCheck = (name, passed, detail) => {
  checks.push({ name, passed: Boolean(passed), evidence: detail });
};

try {
  if (!options.skipBuild) {
    commands.push(`dotnet build "${cliProject}" -c Release --no-restore`);
    runChecked("dotnet", ["build", cliProject, "-c", "Release", "--no-restore"], {
      cwd: repositoryRoot,
      logPath: buildLogPath,
    });
  } else {
    writeFileSync(buildLogPath, "build skipped\n", "utf8");
  }
  if (!existsSync(cliDll)) throw new Error(`CLI binary is missing: ${cliDll}`);

  const now = new Date();
  const anchor = now.getUTCHours() >= 12
    ? now
    : new Date(now.getTime() - 24 * 60 * 60 * 1000);
  const anchorDate = anchor.toISOString().slice(0, 10);
  commands.push(`node "${fixtureGenerator}" "${sessionsRoot}" ${anchorDate}`);
  runChecked(process.execPath, [fixtureGenerator, sessionsRoot, anchorDate], {
    cwd: repositoryRoot,
    logPath: generatorLogPath,
  });
  const manifest = JSON.parse(readFileSync(
    path.join(sessionsRoot, "public-demo-manifest.json"),
    "utf8",
  ));

  const cliOut = createWriteStream(cliStdoutPath);
  const cliErr = createWriteStream(cliStderrPath);
  const cliArguments = [
    cliDll,
    "--data-dir", runtimeDirectory,
    "--sessions-root", sessionsRoot,
    "--endpoint-file", endpointPath,
    "--duration", "150",
    "--capture-content", "false",
    "--warm", "12",
    "--cold-delay", "0",
  ];
  commands.push(
    `dotnet "${cliDll}" --data-dir "${runtimeDirectory}" --sessions-root "${sessionsRoot}" `
      + `--endpoint-file "${endpointPath}" --duration 150 --capture-content false --warm 12 --cold-delay 0`,
  );
  cliProcess = spawn("dotnet", cliArguments, {
    cwd: repositoryRoot,
    windowsHide: true,
    stdio: ["ignore", "pipe", "pipe"],
  });
  cliProcess.stdout.pipe(cliOut);
  cliProcess.stderr.pipe(cliErr);
  await waitFor(() => {
    if (cliProcess.exitCode !== null) {
      throw new Error(`isolated CLI exited with code ${cliProcess.exitCode}`);
    }
    return existsSync(endpointPath) && readFileSync(endpointPath, "utf8").trim();
  }, 30_000, "the isolated CLI endpoint");

  const dashboardUrl = new URL(readFileSync(endpointPath, "utf8").trim());
  const token = new URLSearchParams(dashboardUrl.hash.slice(1)).get("token");
  if (!token) throw new Error("The isolated endpoint omitted its fragment token.");
  const apiBase = new URL(dashboardUrl.origin);
  await waitFor(async () => {
    const response = await fetch(new URL("/api/v1/live", apiBase), {
      headers: { "X-TokenScope-Token": token },
    });
    if (!response.ok) return false;
    const live = await response.json();
    return Number(live?.codex?.indexedSessions) >= Number(manifest.rootSessions)
      && Number(live?.codex?.childSessionCount) >= Number(manifest.technicalSessions)
      && Number(live?.codex?.indexCoveragePercent) >= 100;
  }, 30_000, "the synthetic corpus to finish indexing", 250);
  addCheck(
    "isolated-corpus-indexed",
    true,
    `root>=${manifest.rootSessions}; child>=${manifest.technicalSessions}; coverage=100%`,
  );
  const quotaSeed = seedOfficialQuotaFixture(
    path.join(runtimeDirectory, "tokenscope.db"),
    new Date(),
  );
  writeFileSync(quotaSeedPath, `${JSON.stringify(quotaSeed, null, 2)}\n`, "utf8");
  addCheck(
    "isolated-official-quota-series-seeded",
    quotaSeed.rows === 3
      && quotaSeed.seriesCount === 1
      && quotaSeed.minimumUsed === 26
      && quotaSeed.maximumUsed === 39,
    quotaSeed,
  );

  const edgeOut = createWriteStream(edgeStdoutPath);
  const edgeErr = createWriteStream(edgeStderrPath);
  const edgeArguments = [
    "--headless=new",
    "--disable-gpu",
    "--disable-extensions",
    "--disable-background-networking",
    "--disable-component-update",
    "--disable-sync",
    "--no-first-run",
    "--no-default-browser-check",
    "--force-color-profile=srgb",
    "--remote-debugging-port=0",
    "--window-size=1366,900",
    `--user-data-dir=${edgeProfile}`,
    "about:blank",
  ];
  commands.push(`"${edgePath}" ${edgeArguments.join(" ")}`);
  edgeProcess = spawn(edgePath, edgeArguments, {
    cwd: repositoryRoot,
    windowsHide: true,
    stdio: ["ignore", "pipe", "pipe"],
  });
  edgeProcess.stdout.pipe(edgeOut);
  edgeProcess.stderr.pipe(edgeErr);
  const devToolsPortFile = path.join(edgeProfile, "DevToolsActivePort");
  // On Windows the file may exist while Chrome still holds its write lock.
  const devToolsPort = await waitFor(() => {
    const port = Number(readFileSync(devToolsPortFile, "ascii").split(/\r?\n/)[0]);
    return Number.isInteger(port) && port >= 1 && port <= 65535 ? port : null;
  }, 20_000, "a readable Edge DevToolsActivePort");
  const originalTarget = await waitFor(async () => {
    const response = await fetch(`http://127.0.0.1:${devToolsPort}/json/list`);
    const targets = await response.json();
    return targets.find(target => target.type === "page" && target.url === "about:blank");
  }, 10_000, "the Edge page target");
  cdp = await CdpClient.connect(originalTarget.webSocketDebuggerUrl);
  await cdp.send("Page.enable");
  await cdp.send("Runtime.enable");
  await cdp.send("Page.addScriptToEvaluateOnNewDocument", {
    source: instrumentationSource,
  });

  dashboardUrl.searchParams.set("view", "full");
  await cdp.send("Page.navigate", { url: dashboardUrl.href });
  await waitFor(
    () => cdp.evaluate(`document.readyState === "complete"
      && document.body?.dataset?.view === "full"
      && Boolean(window.__tokenscopeForegroundGate)`),
    20_000,
    "the instrumented dashboard page",
  );
  await cdp.evaluate(String.raw`
(() => {
  document.querySelector('[data-dashboard-mode="advanced"]')?.click();
  const range = document.querySelector("#advanced-flow-range");
  if (range) {
    range.value = "86400";
    range.dispatchEvent(new Event("change", { bubbles: true }));
  }
  document.querySelector("#advanced-flow-form")?.requestSubmit();
  return true;
})()
`);
  let lastInitialCurves = null;
  let beforeCurves;
  try {
    beforeCurves = await waitFor(async () => {
      const snapshot = await cdp.evaluate(curveSnapshotExpression);
      lastInitialCurves = snapshot;
      return curveSnapshotIsPopulated(snapshot) ? snapshot : false;
    }, 30_000, "all three real chart paths to become populated", 200);
  } catch (error) {
    throw new Error(
      `${error.message}; last curve snapshot=${JSON.stringify(lastInitialCurves)}`,
      { cause: error },
    );
  }
  await waitFor(
    () => cdp.evaluate(String.raw`
(() => {
  const gate = window.__tokenscopeForegroundGate;
  const relevant = gate.requests.filter(request =>
    request.graphKind || request.auxiliary);
  return relevant.every(request => request.settledAt !== null);
})()
`),
    10_000,
    "initial graph and auxiliary requests to settle",
  );
  await sleep(500);
  addCheck("initial-three-curves-populated", curveSnapshotIsPopulated(beforeCurves), {
    historyPathLength: beforeCurves.history.line.length,
    advancedPathLengths: beforeCurves.advanced.paths.map(value => value.length),
    quotaPathLength: beforeCurves.quota.line.length,
  });

  // End-to-end freshness proof: hide the real page, append one valid token
  // envelope to a known warm JSONL source, then require native target
  // reactivation to make both the API and visible DOM reflect it exactly once.
  const liveTail = manifest.liveTailMap.find(item => item.live === true);
  if (!liveTail) throw new Error("The public fixture has no live tail entry.");
  const targetPath = path.resolve(sessionsRoot, liveTail.relativePath);
  const relativeTarget = path.relative(sessionsRoot, targetPath);
  if (relativeTarget.startsWith("..") || path.isAbsolute(relativeTarget)) {
    throw new Error("The foreground live-tail path escaped the fixture root.");
  }
  const readTodayExact = async () => {
    const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
    const response = await fetch(new URL("/api/v1/overview/bootstrap?tz=" + encodeURIComponent(zone), apiBase), {
      headers: { "X-TokenScope-Token": token },
    });
    if (!response.ok) throw new Error(`overview returned ${response.status}`);
    const payload = await response.json();
    return payload.views?.openai?.usage?.find(period => period.period === "today")?.exact ?? NaN;
  };
  await cdp.evaluate(String.raw`
(() => {
  document.querySelector('[data-accounting-mode="exact"]')?.click();
  const gate = window.__tokenscopeForegroundGate;
  gate.phase = "foreground-data";
  gate.requests = [];
  gate.focusEvents = [];
  gate.visibilityEvents = [];
  gate.failGraphRequests = false;
  gate.auxiliaryDelayMilliseconds = 0;
  return true;
})()
`);
  const beforeTodayExact = await readTodayExact();
  if (!Number.isFinite(beforeTodayExact)) {
    throw new Error("The initial today exact total was unavailable.");
  }
  const beforeDataCurves = await cdp.evaluate(curveSnapshotExpression);
  const beforeTodayText = await cdp.evaluate(
    `document.querySelector('[data-usage-period="today"] strong')?.textContent || ""`,
  );
  const dataTarget = await cdp.send("Target.createTarget", {
    url: "about:blank",
    background: false,
  });
  await cdp.send("Target.activateTarget", { targetId: dataTarget.targetId });
  await waitFor(
    () => cdp.evaluate(String.raw`
(() => document.hidden
  && window.__tokenscopeForegroundGate.visibilityEvents.some(event =>
    event.phase === "foreground-data" && event.hidden === true))()
`),
    3_000,
    "the dashboard target to become natively hidden",
    25,
  );
  const liveEvent = structuredClone(liveTail.event);
  const observedAt = new Date();
  liveEvent.timestamp = observedAt.toISOString();
  liveEvent.payload.rate_limits.primary.resets_at = Math.floor(
    (observedAt.getTime() + 3 * 60 * 60 * 1000) / 1000,
  );
  liveEvent.payload.rate_limits.secondary.resets_at = Math.floor(
    (observedAt.getTime() + 5 * 24 * 60 * 60 * 1000) / 1000,
  );
  appendFileSync(targetPath, `${JSON.stringify(liveEvent)}\n`, "utf8");
  await cdp.send("Target.activateTarget", { targetId: originalTarget.id });
  await cdp.send("Page.bringToFront");
  const dataResume = await waitFor(
    () => cdp.evaluate(String.raw`
(() => {
  const gate = window.__tokenscopeForegroundGate;
  const focus = gate.focusEvents.find(event => event.phase === "foreground-data");
  const visible = gate.visibilityEvents.find(event =>
    event.phase === "foreground-data" && event.hidden === false);
  const foreground = gate.requests.find(request =>
    request.phase === "foreground-data" && request.foreground);
  if (!focus || !visible || !foreground) return null;
  const resumeAt = Math.min(focus.at, visible.at);
  return {
    resumeAt,
    resumeWallAt: performance.timeOrigin + resumeAt,
    foregroundStartedAt: foreground.startedAt,
    foregroundStartMilliseconds: foreground.startedAt - resumeAt,
  };
})()
`),
    3_000,
    "native resume and foreground-refresh request after a hidden append",
    25,
  );
  const expectedTodayExact = beforeTodayExact + Number(liveTail.expectedDeltaTokens);
  let apiUpdatedAt = null;
  let observedTodayExact = null;
  await waitFor(async () => {
    observedTodayExact = await readTodayExact();
    if (observedTodayExact !== expectedTodayExact) return false;
    apiUpdatedAt = Date.now();
    return true;
  }, 2_000, "the raw usage API to expose the hidden append", 30);
  const domUpdate = await waitFor(
    () => cdp.evaluate(`
(() => {
  const expectedText = ${JSON.stringify(formatTokens(expectedTodayExact))};
  const today = document.querySelector('[data-usage-period="today"] strong');
  if (document.hidden || !today?.getClientRects().length) return null;
  const todayText = today.textContent;
  const status = document.querySelector("#usage-summary-status")?.textContent || "";
  const curves = ${curveSnapshotExpression};
  if (todayText !== expectedText || curves.history.line === ${JSON.stringify(beforeDataCurves.history.line)}) {
    return null;
  }
  return { at: performance.timeOrigin + performance.now(), todayText, expectedText, status, curves };
})()
`),
    2_000,
    "the visible usage summary and history path to expose the hidden append",
    30,
  );
  const repeatedTodayExact = await readTodayExact();
  addCheck(
    "hidden-token-append-is-visible-within-two-seconds-and-exactly-once",
    dataResume.foregroundStartMilliseconds >= 0
      && dataResume.foregroundStartMilliseconds <= 500
      && apiUpdatedAt - dataResume.resumeWallAt <= 2000
      && domUpdate.at - dataResume.resumeWallAt <= 2000
      && observedTodayExact === expectedTodayExact
      && repeatedTodayExact === expectedTodayExact
      && domUpdate.todayText === domUpdate.expectedText
      && domUpdate.status !== "上次有效数据"
      && domUpdate.status !== "暂不可用",
    {
      beforeTodayExact,
      expectedDeltaTokens: liveTail.expectedDeltaTokens,
      expectedTodayExact,
      observedTodayExact,
      repeatedTodayExact,
      beforeTodayText,
      afterTodayText: domUpdate.todayText,
      foregroundStartMilliseconds: dataResume.foregroundStartMilliseconds,
      apiUpdateMilliseconds: apiUpdatedAt - dataResume.resumeWallAt,
      domUpdateMilliseconds: domUpdate.at - dataResume.resumeWallAt,
      historyPathChanged: beforeDataCurves.history.line !== domUpdate.curves.history.line,
    },
  );
  await waitFor(
    () => cdp.evaluate(String.raw`
(() => {
  const relevant = window.__tokenscopeForegroundGate.requests.filter(request =>
    request.phase === "foreground-data"
    && (request.foreground || request.graphKind || request.auxiliary));
  if (!relevant.length || relevant.some(request => request.settledAt === null)) return false;
  const latest = Math.max(...relevant.map(request => request.settledAt));
  return performance.now() - latest >= 700;
})()
`),
    10_000,
    "the hidden-append foreground and post-commit refreshes to settle",
    100,
  );
  const beforeFailureCurves = await cdp.evaluate(curveSnapshotExpression);

  await cdp.evaluate(String.raw`
(() => {
  const gate = window.__tokenscopeForegroundGate;
  gate.phase = "foreground-fail";
  gate.requests = [];
  gate.focusEvents = [];
  gate.visibilityEvents = [];
  gate.auxiliaryDelayMilliseconds = 4000;
  gate.failGraphRequests = true;
  return true;
})()
`);
  const alternateTarget = await cdp.send("Target.createTarget", {
    url: "about:blank",
    background: false,
  });
  await cdp.send("Target.activateTarget", { targetId: alternateTarget.targetId });
  await sleep(250);
  await cdp.send("Target.activateTarget", { targetId: originalTarget.id });
  await cdp.send("Page.bringToFront");
  await sleep(300);
  const nativeFocusProbe = await cdp.evaluate(String.raw`
(() => ({
  hidden: document.hidden,
  focusEventCount: window.__tokenscopeForegroundGate.focusEvents.filter(event =>
    event.phase === "foreground-fail").length,
}))()
`);
  if (nativeFocusProbe.focusEventCount > 0) {
    focusMechanism = "Target.activateTarget away/back plus Page.bringToFront";
  } else {
    throw new Error(
      `Native target reactivation emitted no focus event (hidden=${nativeFocusProbe.hidden}); `
        + "synthetic focus is not accepted as release evidence.",
    );
  }

  let foregroundLaunch = null;
  try {
    foregroundLaunch = await waitFor(
      () => cdp.evaluate(String.raw`
(() => {
  const gate = window.__tokenscopeForegroundGate;
  const focus = gate.focusEvents.find(event => event.phase === "foreground-fail");
  const visible = gate.visibilityEvents.find(event =>
    event.phase === "foreground-fail" && event.hidden === false);
  if (!focus || !visible) return null;
  const resumeAt = Math.min(focus.at, visible.at);
  const requestFor = kind => gate.requests.find(request =>
    request.phase === "foreground-fail" && request.graphKind === kind);
  const auxiliary = gate.requests.find(request =>
    request.phase === "foreground-fail" && request.auxiliary);
  const liveSettled = gate.requests.find(request => request.phase === "foreground-fail" && request.foreground)?.settledAt;
  const history = requestFor("history");
  const advanced = requestFor("advanced");
  const quota = requestFor("quota");
  if (!history || !advanced || !quota || !auxiliary) return null;
  return {
    resumeAt,
    focusAt: focus.at,
    visibleAt: visible.at,
    focusEventCount: gate.focusEvents.filter(event =>
      event.phase === "foreground-fail").length,
    visibilityEvents: gate.visibilityEvents.filter(event =>
      event.phase === "foreground-fail"),
    graphStartMilliseconds: {
      history: history.startedAt - resumeAt,
      advanced: advanced.startedAt - resumeAt,
      quota: quota.startedAt - resumeAt,
    },
    liveCommitMilliseconds: liveSettled == null ? null : liveSettled - resumeAt,
    processSamplePending: gate.requests.some(r => r.phase === "foreground-fail" &&
      r.path === "/api/v1/processes" && (r.settledAt === null || r.settledAt > auxiliary.startedAt)),
    auxiliaryStartMilliseconds: auxiliary.startedAt - resumeAt,
    auxiliaryPending: auxiliary.settledAt === null,
  };
})()
`),
      3_000,
      "a browser focus event and all foreground requests",
      40,
    );
  } catch (error) {
    const diagnostic = await cdp.evaluate(String.raw`
(() => ({
  hidden: document.hidden,
  focusEvents: window.__tokenscopeForegroundGate.focusEvents,
  visibilityEvents: window.__tokenscopeForegroundGate.visibilityEvents,
  requests: window.__tokenscopeForegroundGate.requests.map(request => ({
    phase: request.phase,
    path: request.path,
    graphKind: request.graphKind,
    auxiliary: request.auxiliary,
    startedAt: request.startedAt,
    settledAt: request.settledAt,
    outcome: request.outcome,
  })),
}))()
`);
    throw new Error(`${error.message}; diagnostic=${JSON.stringify(diagnostic)}`);
  }
  const duringCurves = await cdp.evaluate(curveSnapshotExpression);
  const launchValues = Object.values(foregroundLaunch.graphStartMilliseconds);
  const graphsLaunchedWithin500Milliseconds = launchValues.every(value =>
    value >= 0 && value <= 500);
  addCheck(
    "foreground-target-reactivation-fired-focus",
    foregroundLaunch.focusEventCount >= 1,
    {
      focusEventCount: foregroundLaunch.focusEventCount,
      visibilityEvents: foregroundLaunch.visibilityEvents,
    },
  );
  addCheck(
    "foreground-graphs-start-within-500ms-despite-slow-auxiliary",
    graphsLaunchedWithin500Milliseconds
      && foregroundLaunch.auxiliaryStartMilliseconds >= 0
      && foregroundLaunch.auxiliaryStartMilliseconds <= 500
      && foregroundLaunch.auxiliaryPending,
    foregroundLaunch,
  );
  addCheck(
    "curves-preserved-while-refreshing-and-failing",
    curvesEqual(beforeFailureCurves, duringCurves),
    {
      equal: curvesEqual(beforeFailureCurves, duringCurves),
      populatedDuringRefresh: curveSnapshotIsPopulated(duringCurves),
    },
  );

  await waitFor(
    () => cdp.evaluate(String.raw`
(() => {
  const gate = window.__tokenscopeForegroundGate;
  const relevant = gate.requests.filter(request =>
    request.phase === "foreground-fail"
    && (request.graphKind || request.auxiliary));
  if (!relevant.length || relevant.some(request => request.settledAt === null)) return false;
  const latest = Math.max(...relevant.map(request => request.settledAt));
  return performance.now() - latest >= 700;
})()
`),
    18_000,
    "the foreground refresh and any coalesced follow-up to settle",
    100,
  );
  const afterFailureCurves = await cdp.evaluate(curveSnapshotExpression);
  addCheck(
    "curves-preserved-after-foreground-failures",
    curvesEqual(beforeFailureCurves, afterFailureCurves),
    {
      equal: curvesEqual(beforeFailureCurves, afterFailureCurves),
      populatedAfterFailure: curveSnapshotIsPopulated(afterFailureCurves),
    },
  );

  await cdp.evaluate(String.raw`
new Promise(resolve => {
  document.querySelector('[data-card-id="quota-history"]')
    ?.scrollIntoView({ block: "center", inline: "nearest" });
  requestAnimationFrame(() => requestAnimationFrame(resolve));
})
`);
  const screenshot = await cdp.send("Page.captureScreenshot", {
    format: "png",
    fromSurface: true,
    captureBeyondViewport: false,
  }, 15_000);
  writeFileSync(screenshotPath, Buffer.from(screenshot.data, "base64"));

  let interactionRect = await cdp.evaluate(String.raw`
(() => {
  const gate = window.__tokenscopeForegroundGate;
  gate.phase = "interaction-warmup";
  gate.phaseStartedAt = performance.now();
  gate.requests = [];
  gate.focusEvents = [];
  gate.failGraphRequests = false;
  gate.auxiliaryDelayMilliseconds = 0;
  const target = document.querySelector('[data-card-id="processes"] .usage-attribution-note');
  target?.scrollIntoView({ block: "center", inline: "nearest" });
  return new Promise(resolve => requestAnimationFrame(() =>
    requestAnimationFrame(() => {
      const rect = target?.getBoundingClientRect();
      const textNode = target
        ? [...target.childNodes].find(node =>
          node.nodeType === Node.TEXT_NODE && node.textContent?.trim())
        : null;
      const characterRange = textNode ? document.createRange() : null;
      if (characterRange) {
        const firstCharacter = textNode.textContent.search(/\S/);
        characterRange.setStart(textNode, Math.max(0, firstCharacter));
        characterRange.setEnd(textNode, Math.max(0, firstCharacter) + 1);
      }
      const characterRect = characterRange?.getBoundingClientRect();
      resolve(rect ? {
        left: rect.left,
        top: rect.top,
        width: rect.width,
        height: rect.height,
        selectionX: characterRect?.left + characterRect?.width / 2,
        selectionY: characterRect?.top + characterRect?.height / 2,
      } : null);
    })));
})()
`, { awaitPromise: true });
  if (!interactionRect || interactionRect.width < 80 || interactionRect.height < 10) {
    throw new Error("The interaction target was not visible.");
  }
  const clickX = interactionRect.left + Math.min(interactionRect.width - 8, 80);
  const clickY = interactionRect.top + Math.min(interactionRect.height - 4, 10);
  await cdp.send("Input.dispatchMouseEvent", {
    type: "mouseMoved", x: clickX, y: clickY, button: "none",
  });
  await cdp.send("Input.dispatchMouseEvent", {
    type: "mousePressed", x: clickX, y: clickY, button: "left", clickCount: 1,
  });
  await cdp.send("Input.dispatchMouseEvent", {
    type: "mouseReleased", x: clickX, y: clickY, button: "left", clickCount: 1,
  });
  // Start and settle one explicit foreground cycle immediately before the
  // measured interaction. This advances the product's own slice cadence, so
  // an independent 15-second refresh cannot contaminate the sub-second click
  // and selection window below.
  await cdp.evaluate(String.raw`
(() => {
  window.dispatchEvent(new FocusEvent("focus"));
  return true;
})()
`);
  await waitFor(
    () => cdp.evaluate(String.raw`
(() => {
  const gate = window.__tokenscopeForegroundGate;
  const relevant = gate.requests.filter(request =>
    request.phase === "interaction-warmup"
    && (request.graphKind || request.auxiliary));
  const graphKinds = new Set(relevant.map(request => request.graphKind).filter(Boolean));
  if (!["history", "advanced", "quota"].every(kind => graphKinds.has(kind))) return false;
  if (!relevant.some(request => request.auxiliary)) return false;
  if (relevant.some(request => request.settledAt === null)) return false;
  const latest = Math.max(...relevant.map(request => request.settledAt));
  // A foreground cycle can schedule the independent visible-analysis pass
  // 1200ms later. Require a wider quiet period so it completes before the
  // measured click/selection phase rather than racing its boundary.
  return performance.now() - latest >= 2500;
})()
`),
    15_000,
    "the mouse-focus warmup to settle",
    100,
  );
  interactionRect = await cdp.evaluate(String.raw`
(() => {
  const target = document.querySelector('[data-card-id="processes"] .usage-attribution-note');
  target?.scrollIntoView({ block: "center", inline: "nearest" });
  return new Promise(resolve => requestAnimationFrame(() =>
    requestAnimationFrame(() => {
      const rect = target?.getBoundingClientRect();
      const textNode = target
        ? [...target.childNodes].find(node =>
          node.nodeType === Node.TEXT_NODE && node.textContent?.trim())
        : null;
      const characterRange = textNode ? document.createRange() : null;
      if (characterRange) {
        const firstCharacter = textNode.textContent.search(/\S/);
        characterRange.setStart(textNode, Math.max(0, firstCharacter));
        characterRange.setEnd(textNode, Math.max(0, firstCharacter) + 1);
      }
      const characterRect = characterRange?.getBoundingClientRect();
      resolve(rect ? {
        left: rect.left,
        top: rect.top,
        width: rect.width,
        height: rect.height,
        selectionX: characterRect?.left + characterRect?.width / 2,
        selectionY: characterRect?.top + characterRect?.height / 2,
      } : null);
    })));
})()
`, { awaitPromise: true });
  if (!interactionRect || interactionRect.width < 80 || interactionRect.height < 10) {
    throw new Error("The settled interaction target was not visible.");
  }
  const beforeInteractionCurves = await cdp.evaluate(curveSnapshotExpression);
  await cdp.evaluate(String.raw`
(() => {
  const gate = window.__tokenscopeForegroundGate;
  // Pause EventSource and all product-owned cadence timers only for this
  // interaction subtest. Foreground behavior was already measured above;
  // isolating cadence here makes any subsequent graph request causally
  // attributable to click/selection rather than a coincident 15-second tick.
  if (typeof gate.pauseProductActivityForInteraction !== "function") {
    throw new Error("The interaction activity-isolation hook is unavailable.");
  }
  gate.pauseProductActivityForInteraction();
  gate.phase = "interaction-isolation";
  gate.phaseStartedAt = performance.now();
  gate.requests = [];
  gate.focusEvents = [];
  gate.clickAt = null;
  gate.selectionAt = null;
  window.getSelection()?.removeAllRanges();
  return true;
})()
`);
  await sleep(1050);
  const isolationEvidence = await cdp.evaluate(String.raw`
(() => ({
  requests: window.__tokenscopeForegroundGate.requests
    .filter(request => request.phase === "interaction-isolation")
    .map(request => ({ path: request.path, graphKind: request.graphKind })),
  focusEventCount: window.__tokenscopeForegroundGate.focusEvents
    .filter(event => event.phase === "interaction-isolation").length,
}))()
`);
  addCheck(
    "interaction-observation-window-is-free-of-product-cadence",
    isolationEvidence.requests.filter(request => request.graphKind).length === 0
      && isolationEvidence.focusEventCount === 0,
    isolationEvidence,
  );
  await cdp.evaluate(String.raw`
(() => {
  const gate = window.__tokenscopeForegroundGate;
  // A request that was already resolving when the first isolation pass ran
  // can schedule its next cadence timer from a finally block. Clear that
  // newly scheduled timer at the exact start of the causal window as well.
  gate.pauseProductActivityForInteraction();
  gate.phase = "interaction";
  gate.phaseStartedAt = performance.now();
  gate.requests = [];
  gate.focusEvents = [];
  gate.clickAt = null;
  gate.selectionAt = null;
  return true;
})()
`);

  await cdp.evaluate(String.raw`
(() => {
  window.__tokenscopeForegroundGate.clickAt = performance.now();
  return true;
})()
`);
  await cdp.send("Input.dispatchMouseEvent", {
    type: "mouseMoved", x: clickX, y: clickY, button: "none",
  });
  await cdp.send("Input.dispatchMouseEvent", {
    type: "mousePressed", x: clickX, y: clickY, button: "left", clickCount: 1,
  });
  await cdp.send("Input.dispatchMouseEvent", {
    type: "mouseReleased", x: clickX, y: clickY, button: "left", clickCount: 1,
  });
  await sleep(100);

  const selectionStartX = Number(interactionRect.selectionX);
  const selectionY = Number(interactionRect.selectionY);
  if (!Number.isFinite(selectionStartX) || !Number.isFinite(selectionY)) {
    throw new Error("The interaction text character geometry was unavailable.");
  }
  const selectedByMouse = await (async () => {
    await cdp.evaluate(String.raw`
(() => {
  window.__tokenscopeForegroundGate.selectionAt = performance.now();
  return true;
})()
`);
    await cdp.send("Input.dispatchMouseEvent", {
      type: "mouseMoved", x: selectionStartX, y: selectionY, button: "none",
    });
    await cdp.send("Input.dispatchMouseEvent", {
      type: "mousePressed", x: selectionStartX, y: selectionY, button: "left", clickCount: 2,
    });
    await cdp.send("Input.dispatchMouseEvent", {
      type: "mouseReleased", x: selectionStartX, y: selectionY, button: "left", clickCount: 2,
    });
    await sleep(100);
    return cdp.evaluate("window.getSelection()?.toString() || ''");
  })();
  let selectionMechanism = "real double-click word selection";
  if (!String(selectedByMouse).trim()) {
    // Headless Edge can omit native text selection for CDP mouse events. Keep
    // the click real, then use the browser Selection/Range API on the same
    // visible text node. The measured product behavior remains a genuine
    // selectionchange on the real dashboard DOM.
    selectionMechanism =
      "real click plus browser Range selection (headless mouse selected no text)";
    await cdp.evaluate(String.raw`
(() => {
  window.__tokenscopeForegroundGate.selectionAt = performance.now();
  const target = document.querySelector('[data-card-id="processes"] .usage-attribution-note');
  const textNode = target
    ? [...target.childNodes].find(node =>
      node.nodeType === Node.TEXT_NODE && node.textContent?.trim())
    : null;
  if (!textNode) return false;
  const firstCharacter = textNode.textContent.search(/\S/);
  const range = document.createRange();
  range.setStart(textNode, Math.max(0, firstCharacter));
  range.setEnd(textNode, Math.min(textNode.length, Math.max(0, firstCharacter) + 12));
  const selection = window.getSelection();
  selection.removeAllRanges();
  selection.addRange(range);
  document.dispatchEvent(new Event("selectionchange", { bubbles: true }));
  return selection.toString();
})()
`);
  }
  // Keep the causal observation window long enough to catch delayed handlers,
  // while the preceding quiet-period gate keeps legal cadence refreshes away
  // from this interval.
  await sleep(1050);
  const afterInteractionCurves = await cdp.evaluate(curveSnapshotExpression);
  const interactionEvidence = await cdp.evaluate(String.raw`
(() => {
  const gate = window.__tokenscopeForegroundGate;
  const requests = gate.requests.filter(request => request.phase === "interaction");
  const graphRequests = requests.filter(request => request.graphKind);
  const causalWindowMilliseconds = 1000;
  const withinCausalWindow = (request, eventAt) => Number.isFinite(eventAt)
    && request.startedAt >= eventAt
    && request.startedAt - eventAt <= causalWindowMilliseconds;
  const causalGraphRequests = graphRequests.filter(request =>
    withinCausalWindow(request, gate.clickAt)
    || withinCausalWindow(request, gate.selectionAt));
  return {
    selection: window.getSelection()?.toString() || "",
    graphRequestCount: graphRequests.length,
    causalGraphRequestCount: causalGraphRequests.length,
    causalWindowMilliseconds,
    clickAt: gate.clickAt,
    selectionAt: gate.selectionAt,
    causalGraphRequests: causalGraphRequests.map(request => ({
      path: request.path,
      startedAt: request.startedAt,
      afterClickMilliseconds: request.startedAt - gate.clickAt,
      afterSelectionMilliseconds: request.startedAt - gate.selectionAt,
      stack: request.stack,
      timerOrigin: request.timerOrigin,
    })),
    graphRequests: graphRequests.map(request => ({
      path: request.path,
      startedAt: request.startedAt,
      stack: request.stack,
      timerOrigin: request.timerOrigin,
    })),
    totalFetchCount: requests.length,
    focusEventCount: gate.focusEvents.filter(event =>
      event.phase === "interaction").length,
    runtimeErrors: gate.runtimeErrors,
  };
})()
`);
  const curvesUnchangedDuringCausalWindow =
    interactionEvidence.causalGraphRequestCount === 0
      ? true
      : curvesEqual(beforeInteractionCurves, afterInteractionCurves);
  addCheck(
    "ordinary-click-and-real-mouse-selection-do-not-refresh-three-curves",
    interactionEvidence.selection.trim().length > 0
      && interactionEvidence.graphRequestCount === 0
      && interactionEvidence.focusEventCount === 0
      && curvesEqual(beforeInteractionCurves, afterInteractionCurves),
    {
      selectedCharacters: interactionEvidence.selection.trim().length,
      graphRequestCount: interactionEvidence.graphRequestCount,
      causalGraphRequestCount: interactionEvidence.causalGraphRequestCount,
      causalWindowMilliseconds: interactionEvidence.causalWindowMilliseconds,
      totalFetchCount: interactionEvidence.totalFetchCount,
      focusEventCount: interactionEvidence.focusEventCount,
      selectionMechanism,
      curvesUnchangedDuringCausalWindow,
      curvesUnchangedAcrossObservationWindow:
        curvesEqual(beforeInteractionCurves, afterInteractionCurves),
      graphRequests: interactionEvidence.graphRequests,
      causalGraphRequests: interactionEvidence.causalGraphRequests,
    },
  );
  addCheck(
    "browser-runtime-errors-empty",
    interactionEvidence.runtimeErrors.length === 0,
    interactionEvidence.runtimeErrors,
  );

  evidence = {
    browser: /chrome\.exe$/i.test(edgePath)
      ? "Google Chrome headless via native CDP"
      : "Microsoft Edge headless via native CDP",
    focusMechanism,
    networkMechanism: "pre-document wrapper around the isolated page fetch only",
    auxiliaryDelayMilliseconds: 4000,
    foregroundLaunch,
    curves: {
      before: {
        historyPathLength: beforeCurves.history.line.length,
        advancedPathLengths: beforeCurves.advanced.paths.map(value => value.length),
        quotaPathLength: beforeCurves.quota.line.length,
      },
      duringEqual: curvesEqual(beforeFailureCurves, duringCurves),
      afterFailureEqual: curvesEqual(beforeFailureCurves, afterFailureCurves),
    },
    interaction: {
      selectedCharacters: interactionEvidence.selection.trim().length,
      graphRequestCount: interactionEvidence.graphRequestCount,
      causalGraphRequestCount: interactionEvidence.causalGraphRequestCount,
      causalWindowMilliseconds: interactionEvidence.causalWindowMilliseconds,
      totalFetchCount: interactionEvidence.totalFetchCount,
      focusEventCount: interactionEvidence.focusEventCount,
      selectionMechanism,
      curvesUnchangedDuringCausalWindow,
      curvesUnchangedAcrossObservationWindow:
        curvesEqual(beforeInteractionCurves, afterInteractionCurves),
    },
    screenshot: screenshotPath,
  };
} catch (error) {
  fatalError = error?.stack || String(error);
} finally {
  if (cdp) {
    try {
      await cdp.send("Browser.close", {}, 3_000);
    } catch {
    }
    cdp.close();
  }
  await stopOwnedProcess(edgeProcess);
  await stopOwnedProcess(cliProcess);
  if (existsSync(endpointPath)) rmSync(endpointPath, { force: true });
  writeFileSync(commandsPath, `${commands.join("\n")}\n`, "utf8");
}

const passed = !fatalError && checks.length === 11 && checks.every(check => check.passed);
const summary = {
  schema: "tokenscope.foreground-browser-gate/v1",
  generatedAt: new Date().toISOString(),
  passed,
  isolated: true,
  repositoryRoot,
  outputDirectory,
  formalDataAccessed: false,
  formalProcessTouched: false,
  checks,
  evidence,
  fatalError,
  artifacts: {
    summary: summaryPath,
    commands: commandsPath,
    screenshot: existsSync(screenshotPath) ? screenshotPath : null,
    cliStdout: cliStdoutPath,
    cliStderr: cliStderrPath,
    edgeStdout: edgeStdoutPath,
    edgeStderr: edgeStderrPath,
    officialQuotaSeed: existsSync(quotaSeedPath) ? quotaSeedPath : null,
  },
};
writeFileSync(summaryPath, `${JSON.stringify(summary, null, 2)}\n`, "utf8");
process.stdout.write(`${JSON.stringify(summary, null, 2)}\n`);
process.exitCode = passed ? 0 : 1;
