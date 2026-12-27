import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, mkdir, readFile, rm } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.resolve(
  path.dirname(fileURLToPath(import.meta.url)),
  "..",
  "..",
);
const configuration = process.env.TOKENSCOPE_CONFIGURATION || "Release";
const cli = path.join(
  root,
  "src",
  "TokenScope.Cli",
  "bin",
  configuration,
  "net8.0",
  "TokenScope.Cli.dll",
);
const temporaryRoot = await mkdtemp(path.join(os.tmpdir(), "tokenscope-ui-api-"));
const sessionsRoot = path.join(temporaryRoot, "sessions");
const dataRoot = path.join(temporaryRoot, "data");
const endpointFile = path.join(temporaryRoot, "endpoint.txt");
await Promise.all([mkdir(sessionsRoot), mkdir(dataRoot)]);

const child = spawn(
  "dotnet",
  [
    cli,
    "--sessions-root", sessionsRoot,
    "--data-dir", dataRoot,
    "--endpoint-file", endpointFile,
    "--duration", "30",
    "--capture-content", "true",
    "--warm", "1",
    "--cold-delay", "0",
  ],
  { windowsHide: true, stdio: ["ignore", "pipe", "pipe"] },
);
const ownedProcessId = child.pid;
let childOutput = "";
let spawnFailure;
let observedExit;
const retainOutputTail = chunk => {
  childOutput = (childOutput + chunk.toString()).slice(-16_000);
};
child.stdout.on("data", retainOutputTail);
child.stderr.on("data", retainOutputTail);
child.once("error", error => {
  spawnFailure = error;
});
child.once("exit", (code, signal) => {
  observedExit = { code, signal };
});

async function waitForEndpoint() {
  for (let attempt = 0; attempt < 160; attempt++) {
    if (spawnFailure) throw spawnFailure;
    if (observedExit) {
      throw new Error(
        `TokenScope CLI exited before writing its endpoint `
        + `(code=${observedExit.code}, signal=${observedExit.signal}). `
        + childOutput,
      );
    }
    try {
      const value = (await readFile(endpointFile, "utf8")).trim();
      if (value) return value;
    } catch (error) {
      if (error.code !== "ENOENT") throw error;
      // The host writes the endpoint only after Kestrel has bound its random port.
    }
    await new Promise(resolve => setTimeout(resolve, 50));
  }
  if (spawnFailure) throw spawnFailure;
  throw new Error(`Host endpoint was not written. ${childOutput}`);
}

async function request(baseUrl, token, route, options = {}) {
  return fetch(new URL(route, baseUrl), {
    ...options,
    signal: options.signal ?? AbortSignal.timeout(5_000),
    headers: {
      "X-TokenScope-Token": token,
      "Content-Type": "application/json",
      ...(options.headers || {}),
    },
  });
}

const checks = [];
try {
  const dashboardUrl = new URL(await waitForEndpoint());
  const token = new URLSearchParams(dashboardUrl.hash.slice(1)).get("token");
  assert.ok(token, "Fragment token missing.");
  dashboardUrl.hash = "";
  dashboardUrl.search = "";
  const baseUrl = dashboardUrl.href;

  const unauthorized = await fetch(new URL("/api/v1/overview", baseUrl), {
    signal: AbortSignal.timeout(5_000),
  });
  assert.equal(unauthorized.status, 401);
  assert.match(unauthorized.headers.get("cache-control") || "", /no-store/);
  checks.push("unauthorized API is rejected without caching");

  const firstLive = await request(baseUrl, token, "/api/v1/live");
  assert.equal(firstLive.status, 200);
  assert.match(firstLive.headers.get("cache-control") || "", /no-store/);
  const firstLiveJson = await firstLive.json();
  const secondLiveJson = await (
    await request(baseUrl, token, "/api/v1/live")
  ).json();
  assert.equal(firstLiveJson.generatedAt, secondLiveJson.generatedAt);
  assert.ok(Array.isArray(firstLiveJson.diagnostics));
  checks.push("live endpoint uses the shared five-second snapshot cache");

  const legacySearch = await request(
    baseUrl,
    token,
    "/api/v1/messages/search?q=secret",
  );
  assert.equal(legacySearch.status, 405);
  assert.match(legacySearch.headers.get("cache-control") || "", /no-store/);
  checks.push("sensitive GET search is method-blocked");

  const safeSearch = await request(baseUrl, token, "/api/v1/messages/search", {
    method: "POST",
    body: JSON.stringify({ query: "\" NEAR( alpha OR *", limit: 99999 }),
  });
  assert.equal(safeSearch.status, 200);
  assert.deepEqual(await safeSearch.json(), []);
  checks.push("invalid FTS syntax is normalized and bounded");

  const content = await request(baseUrl, token, "/api/v1/analytics/content", {
    method: "POST",
    body: JSON.stringify({
      hours: 999999,
      limit: 999999,
      sessionLimit: 999999,
      keywords: "\"alpha\" OR *",
    }),
  });
  assert.equal(content.status, 200);
  assert.equal((await content.json()).state, "empty");
  checks.push("aggregate content POST accepts bounded JSON input");

  const activity = await request(
    baseUrl,
    token,
    "/api/v1/activity/daily?days=99999",
  );
  assert.equal(activity.status, 200);
  assert.deepEqual(await activity.json(), []);
  checks.push("daily activity endpoint is authenticated and bounded");

  const sessionPage = await request(
    baseUrl,
    token,
    "/api/v1/sessions/page?limit=9999&sort=tag&sortTag=focus"
      + "&filterTag=focus&direction=desc",
  );
  assert.equal(sessionPage.status, 200);
  const sessionPageJson = await sessionPage.json();
  assert.deepEqual(sessionPageJson.items, []);
  assert.equal(sessionPageJson.total, 0);
  assert.ok(sessionPageJson.limit <= 200);
  const tags = await request(baseUrl, token, "/api/v1/tags");
  assert.equal(tags.status, 200);
  assert.deepEqual(await tags.json(), []);
  checks.push("session paging and exact tag sort/filter are authenticated and bounded");

  const customHistory = await request(
    baseUrl,
    token,
    "/api/v1/history/series?from=2025-01-01T00%3A00%3A00Z"
      + "&to=2025-05-15T00%3A00%3A00Z&bucketMinutes=1&fill=true",
  );
  assert.equal(customHistory.status, 200);
  const customHistoryJson = await customHistory.json();
  assert.equal(customHistoryJson.selection, "custom");
  assert.equal(customHistoryJson.effectiveFrom, "2025-01-01T00:00:00+00:00");
  assert.equal(customHistoryJson.effectiveTo, "2025-05-15T00:00:00+00:00");
  assert.equal(customHistoryJson.schemaVersion, 4);
  assert.equal(customHistoryJson.databaseCoverageStart, null);
  assert.equal(customHistoryJson.exactCoverageStart, null);
  assert.equal(customHistoryJson.estimatedCoverageStart, null);
  assert.ok(customHistoryJson.points.length <= 500);
  const invalidHistory = await request(
    baseUrl,
    token,
    "/api/v1/history/series?from=2025-01-01T00%3A00%3A00Z",
  );
  assert.equal(invalidHistory.status, 400);
  checks.push("history API exposes effective custom bounds beyond 90 days and stays point-bounded");

  const lifetimeUsage = await request(
    baseUrl,
    token,
    "/api/v1/analytics/usage?hours=0&limit=12",
  );
  assert.equal(lifetimeUsage.status, 200);
  const lifetimeUsageJson = await lifetimeUsage.json();
  assert.equal(lifetimeUsageJson.lifetime, true);
  assert.equal(lifetimeUsageJson.windowHours, 0);
  checks.push("usage API exposes an explicit lifetime range");

  const advancedFlow = await request(
    baseUrl,
    token,
    "/api/v1/analytics/token-flow?lastSeconds=999999"
      + "&bucketSeconds=1&groupBy=project",
  );
  assert.equal(advancedFlow.status, 200);
  const advancedFlowJson = await advancedFlow.json();
  assert.ok(Array.isArray(advancedFlowJson.series));
  assert.ok(advancedFlowJson.bucketSeconds >= 1);
  const runway = await request(
    baseUrl,
    token,
    "/api/v1/analytics/runway",
  );
  assert.equal(runway.status, 200);
  assert.ok((await runway.json()).generatedAt);
  const usageReport = await request(
    baseUrl,
    token,
    "/api/v1/reports/usage?period=day&tzOffsetMinutes=480",
  );
  assert.equal(usageReport.status, 200);
  const usageReportJson = await usageReport.json();
  assert.deepEqual(usageReportJson.rows, []);
  assert.equal(usageReportJson.timeZone, "UTC+08:00");
  assert.equal(
    usageReportJson.totals.costSource,
    "official_openai_credits_no_priced_samples_2026-10-24",
  );
  checks.push("advanced flow runway and local-time reports expose explicit empty evidence");

  const doctor = await request(baseUrl, token, "/api/v1/doctor");
  assert.equal(doctor.status, 200);
  const doctorJson = await doctor.json();
  assert.ok(Number.isInteger(doctorJson.database.schemaVersion));
  assert.ok(doctorJson.database.quickCheck.includes("ok"));
  assert.equal(doctorJson.inspectionLevel, "quick");
  assert.ok(Array.isArray(doctorJson.paths));
  const fullDoctor = await request(baseUrl, token, "/api/v1/doctor?level=full");
  assert.equal(fullDoctor.status, 200);
  const fullDoctorJson = await fullDoctor.json();
  assert.equal(fullDoctorJson.inspectionLevel, "full");
  checks.push("Source Doctor keeps quick default and exposes explicit full inspection");

  const otelStatus = await request(baseUrl, token, "/api/v1/otel/status");
  assert.equal(otelStatus.status, 200);
  const otelStatusJson = await otelStatus.json();
  assert.deepEqual(otelStatusJson, {
    enabled: false,
    state: "unavailable",
    listenerState: "unavailable",
    freshnessState: "unknown",
    lastBatchAgeSeconds: null,
    errorCode: "runtime_unavailable",
    compatibilityWarningCode: null,
    lastRejectedRequestAtUtc: null,
    lastRejectedRequestCode: null,
    rejectedRequestCount: 0,
    evidenceState: "disabled",
    evidenceReason: "receiver_and_configuration_disabled",
    configurationOwnership: "none",
    configurationMutationAllowed: false,
    evidenceProvenance: "StaleOrUnknown",
    lastAcceptedAtUtc: null,
  });
  const otelConfig = await request(
    baseUrl,
    token,
    "/api/v1/otel/config-snippet",
    { method: "POST" },
  );
  assert.equal(otelConfig.status, 400);
  checks.push("OTel API fails closed when its runtime is not attached");

  const currentSettings = await (
    await request(baseUrl, token, "/api/v1/settings")
  ).json();
  assert.equal(currentSettings.codexOtelEnabled, true);
  assert.equal(currentSettings.codexOtelPort, 4319);
  assert.ok(currentSettings.cardOrder.includes("otel"));
  const savedSettings = await (
    await request(baseUrl, token, "/api/v1/settings", {
      method: "POST",
      body: JSON.stringify({
        ...currentSettings,
        contentRetentionDays: -5,
        cardOrder: ["diagnostics", "not-a-card", ...currentSettings.cardOrder],
        cardSpans: { diagnostics: 99, sessions: 2, "not-a-card": 12 },
      }),
    })
  ).json();
  assert.equal(savedSettings.contentRetentionDays, 0);
  assert.equal(savedSettings.cardOrder[0], "diagnostics");
  assert.equal(savedSettings.cardSpans.sessions, 2);
  assert.equal(savedSettings.cardSpans.diagnostics, 5);
  assert.equal(savedSettings.cardSpans["not-a-card"], undefined);
  const onDiskSettings = JSON.parse(
    await readFile(path.join(dataRoot, "settings.json"), "utf8"),
  );
  assert.equal(onDiskSettings.cardOrder[0], "diagnostics");
  assert.equal(onDiskSettings.cardSpans.sessions, 2);
  checks.push("layout survives bounded normalization and atomic disk persistence");

  const capacity = await request(
    baseUrl,
    token,
    "/api/v1/usage/capacity",
  );
  assert.equal(capacity.status, 200);
  const capacityJson = await capacity.json();
  assert.equal(capacityJson.schemaVersion, 1);
  assert.equal(capacityJson.provider, "codex");
  assert.equal(capacityJson.state, "unavailable");
  checks.push("capacity API fails closed without a same-cycle quota sample pair");

  const accountActivity = await request(
    baseUrl,
    token,
    "/api/v1/account/activity",
  );
  assert.equal(accountActivity.status, 200);
  const accountActivityJson = await accountActivity.json();
  assert.equal(accountActivityJson.state, "unavailable");
  assert.equal(accountActivityJson.failureCode, "runtime_unavailable");
  assert.equal(accountActivityJson.source, "codex-app-server-account-usage");
  checks.push("official account activity stays separate and fails closed without a runtime");

  const badPurge = await request(baseUrl, token, "/api/v1/content/purge", {
    method: "POST",
    body: JSON.stringify({ confirmation: "DELETE" }),
  });
  assert.equal(badPurge.status, 400);
  const confirmedPurge = await request(baseUrl, token, "/api/v1/content/purge", {
    method: "POST",
    body: JSON.stringify({ confirmation: "DELETE CONTENT" }),
  });
  assert.equal(confirmedPurge.status, 200);
  const confirmedPurgeJson = await confirmedPurge.json();
  assert.equal(confirmedPurgeJson.deletedMessages, 0);
  assert.equal(confirmedPurgeJson.logicalDeleteCompleted, false);
  assert.equal(confirmedPurgeJson.physicalReclaimPending, false);
  const badReclaim = await request(baseUrl, token, "/api/v1/content/reclaim", {
    method: "POST",
    body: JSON.stringify({ confirmation: "RECLAIM" }),
  });
  assert.equal(badReclaim.status, 400);
  checks.push("content logical purge and physical reclaim use separate confirmation gates");

  const page = await fetch(baseUrl, {
    signal: AbortSignal.timeout(5_000),
  });
  assert.equal(page.status, 200);
  assert.match(page.headers.get("content-security-policy") || "", /default-src 'self'/);
  checks.push("dashboard keeps its restrictive CSP");

  checks.forEach(name => console.log(`PASS ${name}`));
  console.log(`RESULT total=${checks.length} passed=${checks.length} failed=0`);
} finally {
  let ownedProcessStillAlive = false;
  try {
    if (ownedProcessId && !hasExited(child) && isProcessAlive(ownedProcessId)) {
      child.kill();
      await waitForExit(child, 5_000).catch(() => undefined);
    }
    if (ownedProcessId && !hasExited(child) && isProcessAlive(ownedProcessId)) {
      child.kill("SIGKILL");
      await waitForExit(child, 5_000).catch(() => undefined);
    }
    ownedProcessStillAlive = Boolean(
      ownedProcessId
      && !hasExited(child)
      && isProcessAlive(ownedProcessId),
    );
  } finally {
    await rm(temporaryRoot, {
      recursive: true,
      force: true,
      maxRetries: 5,
      retryDelay: 50,
    });
  }
  assert.equal(
    ownedProcessStillAlive,
    false,
    "The API smoke cleanup left its owned CLI process running.",
  );
}

function hasExited(processHandle) {
  return processHandle.exitCode !== null || processHandle.signalCode !== null;
}

function waitForExit(processHandle, timeoutMilliseconds) {
  if (hasExited(processHandle)) {
    return Promise.resolve({
      code: processHandle.exitCode,
      signal: processHandle.signalCode,
    });
  }
  return new Promise((resolve, reject) => {
    let timeout;
    const onExit = (code, signal) => {
      clearTimeout(timeout);
      processHandle.off("exit", onExit);
      resolve({ code, signal });
    };
    timeout = setTimeout(() => {
      processHandle.off("exit", onExit);
      reject(new Error("Timed out waiting for the owned CLI process to exit."));
    }, timeoutMilliseconds);
    processHandle.once("exit", onExit);
    if (hasExited(processHandle)) {
      onExit(processHandle.exitCode, processHandle.signalCode);
    }
  });
}

function isProcessAlive(processId) {
  try {
    process.kill(processId, 0);
    return true;
  } catch (error) {
    if (error.code === "ESRCH") return false;
    if (error.code === "EPERM") return true;
    throw error;
  }
}
