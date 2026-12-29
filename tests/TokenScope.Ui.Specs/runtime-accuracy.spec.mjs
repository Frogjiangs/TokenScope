import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import {
  access,
  appendFile,
  mkdir,
  mkdtemp,
  readFile,
  rm,
  stat,
  utimes,
  writeFile,
} from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

const repositoryRoot = path.resolve(
  path.dirname(fileURLToPath(import.meta.url)),
  "..",
  "..",
);
const cliAssembly = path.join(
  repositoryRoot,
  "src",
  "TokenScope.Cli",
  "bin",
  "Release",
  "net8.0",
  "TokenScope.Cli.dll",
);

const parentId = "10000000-0000-0000-0000-000000000001";
const ordinaryId = "10000000-0000-0000-0000-000000000002";
const childId = "10000000-0000-0000-0000-000000000003";
const temporaryRoot = await mkdtemp(
  path.join(os.tmpdir(), "tokenscope-runtime-accuracy-"),
);
const sessionsRoot = path.join(temporaryRoot, "sessions", "2026", "07", "26");
const dataRoot = path.join(temporaryRoot, "data");
const endpointFile = path.join(temporaryRoot, "endpoint.txt");
const parentPath = rolloutPath(sessionsRoot, "00-00-00", parentId);
const ordinaryPath = rolloutPath(sessionsRoot, "00-00-01", ordinaryId);
const childPath = rolloutPath(sessionsRoot, "00-00-02", childId);
// Absolute on every system: C:\workspace\... on Windows, /workspace/... elsewhere. Nothing is created there.
const projectPath = path.join(path.parse(os.tmpdir()).root, "workspace", "alpha-project");

let childProcess;
let childOutput = "";
let spawnFailure;

try {
  await access(cliAssembly);
  await Promise.all([
    mkdir(sessionsRoot, { recursive: true }),
    mkdir(dataRoot, { recursive: true }),
  ]);

  const localTodayStart = new Date();
  localTodayStart.setHours(0, 0, 0, 0);
  const baseTime = Math.max(
    Date.now() - 60_000,
    localTodayStart.getTime() + 1_000,
  );
  const parentMeta = sessionMetaLine(parentId, timestamp(baseTime));
  const parent50 = tokenLine(50, timestamp(baseTime + 500));
  const parent100 = tokenLine(100, timestamp(baseTime + 1_000));
  const parent200 = tokenLine(200, timestamp(baseTime + 2_000));
  const ordinaryMeta = sessionMetaLine(
    ordinaryId,
    timestamp(baseTime + 3_000),
  );
  const ordinaryTokenTimestamp = timestamp(baseTime + 4_000);
  const ordinary100 = tokenLine(100, ordinaryTokenTimestamp);
  const ordinary900 = tokenLine(900, ordinaryTokenTimestamp);
  const ordinaryInitial = lines(ordinaryMeta, ordinary100);
  const ordinaryRewritten = lines(ordinaryMeta, ordinary900);

  assert.equal(
    Buffer.byteLength(ordinaryInitial),
    Buffer.byteLength(ordinaryRewritten),
    "The ordinary-session rewrite fixture must preserve the exact byte length.",
  );

  await Promise.all([
    writeFile(
      parentPath,
      lines(parentMeta, parent50, parent100, parent200),
      "utf8",
    ),
    writeFile(ordinaryPath, ordinaryInitial, "utf8"),
  ]);

  childProcess = spawn(
    "dotnet",
    [
      cliAssembly,
      "--sessions-root", sessionsRoot,
      "--data-dir", dataRoot,
      "--endpoint-file", endpointFile,
      "--duration", "7",
      "--warm", "8",
      "--cold-delay", "10000",
      "--capture-content", "false",
    ],
    {
      windowsHide: true,
      shell: false,
      stdio: ["ignore", "pipe", "pipe"],
    },
  );
  const ownedProcessId = childProcess.pid;
  assert.ok(ownedProcessId, "The TokenScope CLI process did not receive a PID.");

  const retainOutputTail = chunk => {
    childOutput = (childOutput + chunk.toString()).slice(-16_000);
  };
  childProcess.stdout.on("data", retainOutputTail);
  childProcess.stderr.on("data", retainOutputTail);
  childProcess.once("error", error => {
    spawnFailure = error;
  });

  const dashboardAddress = await poll(
    "Kestrel endpoint",
    async () => {
      try {
        const value = (await readFile(endpointFile, "utf8")).trim();
        return value || undefined;
      } catch (error) {
        if (error.code === "ENOENT") return undefined;
        throw error;
      }
    },
    4_000,
  );
  const dashboardUrl = new URL(dashboardAddress);
  const accessToken = new URLSearchParams(
    dashboardUrl.hash.slice(1),
  ).get("token");
  assert.ok(accessToken, "The dashboard endpoint omitted its access token.");
  const baseUrl = new URL("/", dashboardUrl);

  const getJson = async route => {
    const response = await fetch(new URL(route, baseUrl), {
      headers: { "X-TokenScope-Token": accessToken },
      signal: AbortSignal.timeout(1_000),
    });
    assert.equal(
      response.status,
      200,
      `${route} returned HTTP ${response.status}.`,
    );
    return await response.json();
  };
  const getSessions = () => getJson("/api/v1/sessions?limit=20");

  await poll(
    "initial parent and ordinary baselines",
    async () => {
      const sessions = await getSessions();
      return (
        sessionTotal(sessions, parentId) === 200
        && sessionTotal(sessions, ordinaryId) === 100
        && sessions.length === 2
      ) ? sessions : undefined;
    },
    3_500,
  );

  const forkMeta = forkMetaLine(
    childId,
    parentId,
    timestamp(baseTime + 5_000),
  );
  const live300 = tokenLine(300, timestamp(baseTime + 6_000));
  const partialLength = Math.max(1, Math.floor(live300.length * 0.55));
  // Start at parent token ordinal 1, not ordinal 0, to prove suffix alignment.
  const copiedForkPrefix = lines(
    parentMeta,
    parent100,
    parent200,
    forkMeta,
  );

  await writeFile(
    childPath,
    copiedForkPrefix + live300.slice(0, partialLength),
    "utf8",
  );

  await poll(
    "partial-tail fork baseline",
    async () => {
      const sessions = await getSessions();
      return sessionTotal(sessions, childId) === 200
        ? sessions
        : undefined;
    },
    3_000,
  );

  const ordinaryBeforeRewrite = await stat(ordinaryPath);
  await Promise.all([
    appendFile(childPath, live300.slice(partialLength) + "\n", "utf8"),
    writeFile(ordinaryPath, ordinaryRewritten, "utf8"),
  ]);
  await utimes(
    ordinaryPath,
    ordinaryBeforeRewrite.atime,
    new Date(ordinaryBeforeRewrite.mtimeMs + 2_000),
  );

  await poll(
    "fork completion and same-length rewrite",
    async () => {
      const sessions = await getSessions();
      return (
        sessionTotal(sessions, childId) === 300
        && sessionTotal(sessions, ordinaryId) === 900
      ) ? sessions : undefined;
    },
    3_000,
  );

  await appendFile(
    ordinaryPath,
    tokenLine(920, timestamp(baseTime + 7_000)) + "\n",
    "utf8",
  );

  const finalState = await poll(
    "fresh-database accuracy oracle",
    async () => {
      const [sessions, history, tokenSeries, diagnostics] = await Promise.all([
        getSessions(),
        getJson("/api/v1/history?hours=24"),
        getJson("/api/v1/history/series?hours=24&bucketMinutes=5&fill=true"),
        getJson("/api/v1/diagnostics"),
      ]);
      const historyTotal = sumHistory(history);
      const tokenSeriesTotal = sumHistory(tokenSeries.points);
      if (
        sessions.length === 3
        && sessionTotal(sessions, parentId) === 200
        && sessionTotal(sessions, ordinaryId) === 920
        && sessionTotal(sessions, childId) === 300
        && historyTotal >= 100
        && tokenSeriesTotal >= 100
      ) {
        return {
          sessions,
          history,
          tokenSeries,
          diagnostics,
          historyTotal,
          tokenSeriesTotal,
        };
      }
      throw new Error(JSON.stringify({
        sessionCount: sessions.length,
        parentTotal: sessionTotal(sessions, parentId),
        ordinaryTotal: sessionTotal(sessions, ordinaryId),
        childTotal: sessionTotal(sessions, childId),
        historyTotal,
        tokenSeriesTotal,
      }));
    },
    3_000,
  );

  assert.equal(
    finalState.historyTotal,
    100,
    "Copied fork usage or an untrusted post-rewrite delta leaked into exact history.",
  );
  assert.equal(
    finalState.tokenSeriesTotal,
    100,
    "Fine-grained history did not preserve only the trusted monitored delta.",
  );
  assert.equal(finalState.tokenSeries.schemaVersion, 4);
  assert.equal(finalState.tokenSeries.provider, "codex");
  assert.equal(finalState.tokenSeries.bucketMinutes, 5);
  assert.ok(finalState.tokenSeries.exactCoverageStart);
  assert.ok(finalState.tokenSeries.exactCoverageEnd);
  assert.equal(finalState.tokenSeries.estimatedCoverageStart, null);
  assert.equal(finalState.tokenSeries.estimatedCoverageEnd, null);
  assert.ok(finalState.tokenSeries.points.length <= 500);
  assert.ok(
    finalState.tokenSeries.points.some(point => point.hasSamples === false),
    "Fine-grained history did not preserve unobserved gaps.",
  );
  const childSession = finalState.sessions.find(
    session => session.sessionId === childId,
  );
  assert.notEqual(
    childSession?.coverage,
    "fork_partial",
    "A complete and proven parent prefix was reported as a partial fork.",
  );
  for (const session of finalState.sessions) {
    assert.match(session.project.projectId, /^p1:[0-9a-f]{64}$/);
    assert.equal(session.project.displayName, "alpha-project");
    assert.equal(session.project.source, "observed_cwd");
    assert.equal(session.project.confidence, "low");
    assert.equal(session.projectName, "alpha-project");
  }

  const localDiagnostic = finalState.diagnostics.find(
    item => item.sourceId === "codex-local-jsonl",
  );
  assert.ok(localDiagnostic, "The local JSONL diagnostic is missing.");
  assert.equal(localDiagnostic.parseErrors, 0, "Local JSONL parsing degraded.");
  for (const diagnostic of finalState.diagnostics) {
    assert.equal(
      diagnostic.parseErrors,
      0,
      `${diagnostic.sourceId} reported parse errors.`,
    );
  }
  const continuityDiagnostic = finalState.diagnostics.find(
    item => item.sourceId === "codex-source-continuity",
  );
  assert.equal(
    continuityDiagnostic?.state,
    "partial",
    "The deliberate same-length rewrite did not expose its trust gap.",
  );

  // This is intentionally the first overview request so its heavy cache is fresh.
  const overview = await getJson("/api/v1/overview");
  assert.equal(
    overview.codex.indexedSessions,
    2,
    "Root task count included the child fork.",
  );
  assert.equal(overview.codex.childSessionCount, 1);
  // The live projection in /overview does not read the ledger.
  assert.equal(overview.codex.totalIndexedTokens, null);
  assert.equal(overview.codex.exactDeltaTokensToday, null);
  assert.equal(
    overview.codex.cumulativeSnapshotTokens,
    1_420,
    "The diagnostic cumulative snapshot total was not preserved separately.",
  );
  assert.equal(sumHistory(overview.recentHistory), 100);

  // The OpenAI page reads these totals from the asynchronously refreshed overview packet.
  await poll(
    "OpenAI usage after the fork and rewrite",
    async () => {
      const { views } = await getJson("/api/v1/overview/bootstrap");
      const exact = period => views.openai.usage.find(row => row.period === period)?.exact;
      assert.equal(exact("all"), 100, "All-time usage included untrusted or copied tokens.");
      assert.equal(exact("today"), 100, "Today's usage lost the trusted monitored delta.");
      return true;
    },
    3_000,
  );

  const processExit = await waitForExit(childProcess, 8_000);
  assert.equal(
    processExit.code,
    0,
    `TokenScope CLI exited abnormally. ${childOutput}`,
  );
  await poll(
    "owned CLI process exit",
    async () => isProcessAlive(ownedProcessId) ? undefined : true,
    1_000,
    false,
  );
  assert.equal(
    isProcessAlive(ownedProcessId),
    false,
    "The owned TokenScope CLI process remained after its bounded run.",
  );

  console.log(
    "PASS runtime fork suffix, partial-tail, fail-closed rewrite, API, and process cleanup accuracy",
  );
  console.log("RESULT total=1 passed=1 failed=0");
} finally {
  let ownedProcessStillAlive = false;
  try {
    if (childProcess?.pid && !hasExited(childProcess)) {
      childProcess.kill();
      await waitForExit(childProcess, 2_000).catch(() => undefined);
    }
    // On Linux the CLI goes on after SIGTERM until its --duration is over. Left like that, the check
    // below would hide what really failed.
    if (childProcess?.pid && !hasExited(childProcess)) {
      childProcess.kill("SIGKILL");
      await waitForExit(childProcess, 2_000).catch(() => undefined);
    }
    ownedProcessStillAlive = Boolean(
      childProcess?.pid
      && !hasExited(childProcess)
      && isProcessAlive(childProcess.pid),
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
    "The test cleanup left its owned CLI process running.",
  );
}

function rolloutPath(directory, time, sessionId) {
  return path.join(
    directory,
    `rollout-2026-07-26T${time}-${sessionId}.jsonl`,
  );
}

function timestamp(milliseconds) {
  return new Date(milliseconds).toISOString();
}

function lines(...records) {
  return records.join("\n") + "\n";
}

function sessionMetaLine(sessionId, observedAt) {
  return JSON.stringify({
    timestamp: observedAt,
    type: "session_meta",
    payload: {
      id: sessionId,
      cwd: projectPath,
      cli_version: "1.2.3",
    },
  });
}

function forkMetaLine(sessionId, parentSessionId, observedAt) {
  return JSON.stringify({
    timestamp: observedAt,
    type: "session_meta",
    payload: {
      id: sessionId,
      session_id: parentSessionId,
      forked_from_id: parentSessionId,
      parent_thread_id: parentSessionId,
      cwd: projectPath,
      cli_version: "1.2.3",
    },
  });
}

function tokenLine(total, observedAt) {
  const usage = {
    input_tokens: total,
    cached_input_tokens: 0,
    cache_write_input_tokens: 0,
    output_tokens: 0,
    reasoning_output_tokens: 0,
    total_tokens: total,
  };
  return JSON.stringify({
    timestamp: observedAt,
    type: "event_msg",
    payload: {
      type: "token_count",
      info: {
        last_token_usage: usage,
        total_token_usage: usage,
        model_context_window: 1_000,
      },
      rate_limits: {
        plan_type: "pro",
        primary: {
          used_percent: 10,
          window_minutes: 300,
        },
      },
    },
  });
}

function sessionTotal(sessions, sessionId) {
  return sessions.find(session => session.sessionId === sessionId)
    ?.totalUsage?.reportedTotalTokens;
}

function sumHistory(history) {
  return history.reduce((total, point) => total + point.totalTokens, 0);
}

async function poll(
  description,
  operation,
  timeoutMilliseconds,
  requireLiveChild = true,
) {
  const deadline = performance.now() + timeoutMilliseconds;
  let lastError;
  while (performance.now() < deadline) {
    if (spawnFailure) throw spawnFailure;
    if (
      requireLiveChild
      && childProcess
      && hasExited(childProcess)
    ) {
      throw new Error(
        `TokenScope CLI exited before ${description}. ${childOutput}`,
      );
    }
    try {
      const value = await operation();
      if (value !== undefined && value !== false) return value;
    } catch (error) {
      lastError = error;
    }
    await new Promise(resolve => setTimeout(resolve, 25));
  }
  const detail = lastError ? ` Last error: ${lastError.message}` : "";
  throw new Error(
    `Timed out while polling ${description}.${detail} ${childOutput}`,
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
