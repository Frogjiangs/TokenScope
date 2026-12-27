import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import {
  access,
  mkdir,
  readFile,
  realpath,
  rm,
  writeFile,
} from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

const scriptFile = fileURLToPath(import.meta.url);
const root = path.resolve(
  path.dirname(scriptFile),
  "..",
  "..",
);
const evidenceRootInput = process.env.TOKENSCOPE_REAL_CORPUS_EVIDENCE_ROOT;
assert.ok(
  evidenceRootInput,
  "TOKENSCOPE_REAL_CORPUS_EVIDENCE_ROOT is required.",
);
assert.ok(path.isAbsolute(evidenceRootInput), "Evidence root must be absolute.");
const evidenceRoot = path.resolve(evidenceRootInput);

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
const codexHome = process.env.CODEX_HOME || path.join(os.homedir(), ".codex");
const sessionsRoot = path.join(codexHome, "sessions");
const dataRoot = path.join(evidenceRoot, "data");
const endpointFile = path.join(evidenceRoot, "endpoint.txt");
await Promise.all([access(cli), access(sessionsRoot)]);
const canonicalSessionsRoot = await realpath(sessionsRoot);
const canonicalEvidenceParent = await realpath(path.dirname(evidenceRoot));
const canonicalEvidenceRoot = path.join(
  canonicalEvidenceParent,
  path.basename(evidenceRoot),
);
assert.equal(
  pathsOverlap(canonicalEvidenceRoot, canonicalSessionsRoot),
  false,
  "Evidence and real sessions roots must be disjoint.",
);
await mkdir(evidenceRoot);
await mkdir(dataRoot);
const startedAt = new Date().toISOString();

const child = spawn(
  "dotnet",
  [
    cli,
    "--sessions-root", sessionsRoot,
    "--data-dir", dataRoot,
    "--endpoint-file", endpointFile,
    "--duration", "8",
    "--warm", "4",
    "--cold-delay", "10000",
    "--capture-content", "false",
  ],
  { windowsHide: true, stdio: ["ignore", "pipe", "pipe"] },
);
const ownedProcessId = child.pid;
let stdout = "";
let stderr = "";
let spawnFailure;
let observedExit;
child.stdout.on("data", chunk => {
  stdout = (stdout + chunk.toString()).slice(-64_000);
});
child.stderr.on("data", chunk => {
  stderr = (stderr + chunk.toString()).slice(-64_000);
});
child.once("error", error => {
  spawnFailure = error;
});
child.once("exit", (code, signal) => {
  observedExit = { code, signal };
});

try {
  const dashboardUrl = new URL(await waitForEndpoint());
  const token = new URLSearchParams(dashboardUrl.hash.slice(1)).get("token");
  assert.ok(token, "Fragment token missing.");
  const headers = { "X-TokenScope-Token": token };
  let diagnostics;
  let codexDiagnostic;
  for (let attempt = 0; attempt < 20; attempt++) {
    diagnostics = await requestJson(
      new URL("/api/v1/diagnostics", dashboardUrl.origin),
      headers,
    );
    codexDiagnostic = diagnostics.find(
      item => item.sourceId === "codex-local-jsonl",
    );
    if (codexDiagnostic?.parsedEvents > 0) break;
    await delay(250);
  }
  const storage = await requestJson(
    new URL("/api/v1/content/storage", dashboardUrl.origin),
    headers,
  );
  assert.ok(codexDiagnostic, "codex-local-jsonl diagnostic missing.");
  assert.ok(
    codexDiagnostic.parsedEvents > 0,
    "Real corpus probe did not parse any events.",
  );
  assert.equal(
    codexDiagnostic.parseErrors,
    0,
    `Real corpus parseErrors=${codexDiagnostic.parseErrors}.`,
  );
  assert.equal(
    storage.messageCount,
    0,
    "Capture-content=false still persisted message content.",
  );

  const exit = await waitForExit(15_000);
  assert.equal(exit.signal, null, `CLI terminated by ${exit.signal}.`);
  assert.equal(exit.code, 0, `CLI exit=${exit.code}. ${stderr}`);
  const result = {
    probe: "real-codex-corpus-read-only",
    startedAt,
    finishedAt: new Date().toISOString(),
    scriptSha256: await sha256(scriptFile),
    cliSha256: await sha256(cli),
    ownedProcessId,
    sessionsRoot,
    isolatedDataRoot: dataRoot,
    durationSeconds: 8,
    warmSessionLimit: 4,
    coldIndexDelayMilliseconds: 10000,
    captureContent: false,
    cliExitCode: exit.code,
    sourceId: codexDiagnostic.sourceId,
    state: codexDiagnostic.state,
    parsedEvents: codexDiagnostic.parsedEvents,
    parseErrors: codexDiagnostic.parseErrors,
    coveragePercent: codexDiagnostic.coveragePercent,
    savedMessageCount: storage.messageCount,
    passed: true,
  };
  await writeFile(
    path.join(evidenceRoot, "result.json"),
    `${JSON.stringify(result, null, 2)}\n`,
    "utf8",
  );
  console.log(JSON.stringify(result, null, 2));
} finally {
  if (ownedProcessId && !observedExit && isProcessAlive(ownedProcessId)) {
    child.kill();
    await waitForExit(5_000).catch(() => undefined);
  }
  if (ownedProcessId && !observedExit && isProcessAlive(ownedProcessId)) {
    child.kill("SIGKILL");
    await waitForExit(5_000).catch(() => undefined);
  }
  await Promise.all([
    writeFile(path.join(evidenceRoot, "cli.stdout.log"), stdout, "utf8"),
    writeFile(path.join(evidenceRoot, "cli.stderr.log"), stderr, "utf8"),
    rm(endpointFile, { force: true }),
  ]);
  assert.equal(
    Boolean(ownedProcessId && !observedExit && isProcessAlive(ownedProcessId)),
    false,
    "Real corpus cleanup left its owned CLI process running.",
  );
}

async function waitForEndpoint() {
  for (let attempt = 0; attempt < 160; attempt++) {
    if (spawnFailure) throw spawnFailure;
    if (observedExit) {
      throw new Error(
        `CLI exited before writing endpoint `
        + `(code=${observedExit.code}, signal=${observedExit.signal}). `
        + stderr,
      );
    }
    try {
      const endpoint = (await readFile(endpointFile, "utf8")).trim();
      if (endpoint) return endpoint;
    } catch (error) {
      if (error.code !== "ENOENT") throw error;
    }
    await delay(50);
  }
  throw new Error(`Host endpoint was not written. ${stderr}`);
}

async function requestJson(url, headers) {
  const response = await fetch(url, {
    headers,
    signal: AbortSignal.timeout(3_000),
  });
  assert.equal(response.status, 200, `${url.pathname} returned ${response.status}.`);
  return response.json();
}

function waitForExit(timeoutMilliseconds) {
  if (observedExit) return Promise.resolve(observedExit);
  return new Promise((resolve, reject) => {
    const timeout = setTimeout(
      () => reject(new Error("Timed out waiting for CLI exit.")),
      timeoutMilliseconds,
    );
    child.once("exit", (code, signal) => {
      clearTimeout(timeout);
      resolve({ code, signal });
    });
  });
}

function isProcessAlive(processId) {
  try {
    process.kill(processId, 0);
    return true;
  } catch {
    return false;
  }
}

function delay(milliseconds) {
  return new Promise(resolve => setTimeout(resolve, milliseconds));
}

async function sha256(file) {
  return createHash("sha256").update(await readFile(file)).digest("hex");
}

function pathsOverlap(left, right) {
  return isSameOrDescendant(left, right) || isSameOrDescendant(right, left);
}

function isSameOrDescendant(candidate, rootPath) {
  const relative = path.relative(rootPath, candidate);
  return relative === ""
    || (!relative.startsWith(`..${path.sep}`) && !path.isAbsolute(relative));
}
