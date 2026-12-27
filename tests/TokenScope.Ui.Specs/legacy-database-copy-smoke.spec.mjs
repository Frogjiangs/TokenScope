import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import {
  access,
  copyFile,
  mkdir,
  mkdtemp,
  readFile,
  realpath,
  rm,
  stat,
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
const evidenceRootInput = process.env.TOKENSCOPE_LEGACY_DB_EVIDENCE_ROOT;
assert.ok(
  evidenceRootInput,
  "TOKENSCOPE_LEGACY_DB_EVIDENCE_ROOT is required.",
);
assert.ok(path.isAbsolute(evidenceRootInput), "Evidence root must be absolute.");
const evidenceRoot = path.resolve(evidenceRootInput);

const localAppData = process.env.LOCALAPPDATA;
assert.ok(localAppData, "LOCALAPPDATA is required.");
const original = {
  main: path.join(localAppData, "TokenScope", "tokenscope.db"),
  wal: path.join(localAppData, "TokenScope", "tokenscope.db-wal"),
  shm: path.join(localAppData, "TokenScope", "tokenscope.db-shm"),
};
await Promise.all(Object.values(original).map(file => access(file)));
const canonicalOriginalDirectory = await realpath(path.dirname(original.main));
const canonicalEvidenceParent = await realpath(path.dirname(evidenceRoot));
const canonicalEvidenceRoot = path.join(
  canonicalEvidenceParent,
  path.basename(evidenceRoot),
);
assert.equal(
  pathsOverlap(canonicalEvidenceRoot, canonicalOriginalDirectory),
  false,
  "Evidence and real database roots must be disjoint.",
);
await mkdir(evidenceRoot);

const beforeFirst = await fingerprintSet(original);
await delay(100);
const before = await fingerprintSet(original);
assert.deepEqual(before, beforeFirst, "Original database files were not stable.");
assert.equal(before.wal.bytes, 0, "Original WAL is non-empty; fail closed.");
const sourceUserVersion = await readUserVersion(original.main);

const temporaryRoot = await mkdtemp(
  path.join(os.tmpdir(), "tokenscope-legacy-probe-"),
);
const relativeTemporaryRoot = path.relative(os.tmpdir(), temporaryRoot);
assert.ok(
  relativeTemporaryRoot
  && !relativeTemporaryRoot.startsWith(`..${path.sep}`)
  && !path.isAbsolute(relativeTemporaryRoot),
  "Temporary root escaped the system temp directory.",
);
const sessionsRoot = path.join(temporaryRoot, "sessions");
const dataRoot = path.join(temporaryRoot, "data");
const endpointFile = path.join(temporaryRoot, "endpoint.txt");
let child;
let ownedProcessId;
let stdout = "";
let stderr = "";
let spawnFailure;
let observedExit;
try {
await Promise.all([
  mkdir(sessionsRoot),
  mkdir(dataRoot),
]);
const copiedDatabase = path.join(dataRoot, "tokenscope.db");
await copyFile(original.main, copiedDatabase);
assert.equal(
  await sha256(copiedDatabase),
  before.main.sha256,
  "Copied database hash differs from the stable original.",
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
await access(cli);
const startedAt = new Date().toISOString();
child = spawn(
  "dotnet",
  [
    cli,
    "--sessions-root", sessionsRoot,
    "--data-dir", dataRoot,
    "--endpoint-file", endpointFile,
    "--duration", "6",
    "--warm", "1",
    "--cold-delay", "10000",
    "--capture-content", "false",
  ],
  { windowsHide: true, stdio: ["ignore", "pipe", "pipe"] },
);
ownedProcessId = child.pid;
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
  const overview = await requestJson(
    new URL("/api/v1/overview", dashboardUrl.origin),
    headers,
  );
  const diagnostics = await requestJson(
    new URL("/api/v1/diagnostics", dashboardUrl.origin),
    headers,
  );
  const doctor = await requestJson(
    new URL("/api/v1/doctor", dashboardUrl.origin),
    headers,
  );
  const targetSchemaVersion = doctor?.database?.schemaVersion;
  assert.ok(
    Number.isInteger(targetSchemaVersion)
      && sourceUserVersion < targetSchemaVersion,
    `Expected a database older than the runtime schema, found `
      + `source=${sourceUserVersion}, target=${targetSchemaVersion}.`,
  );
  const qualityDiagnostic = diagnostics.find(
    item => item.sourceId === "codex-accounting-quality",
  );

  assert.equal(overview.codex.indexedSessions, 0);
  assert.equal(overview.codex.activeSessionCount, 0);
  assert.equal(overview.codex.totalIndexedTokens, 0);
  assert.equal(overview.codex.exactDeltaTokensToday, 0);
  assert.equal(overview.codex.quotaUsedPercent, null);
  assert.ok(qualityDiagnostic, "Accounting quality diagnostic missing.");
  assert.match(qualityDiagnostic.message, /Accounting quality epoch \d+ is active/i);
  const legacyCountsMatch = qualityDiagnostic.message.match(
    /sessions=(\d+), token_samples=(\d+), legacy_nonbaseline=(\d+), quota_samples=(\d+)/i,
  );
  assert.ok(legacyCountsMatch, "Legacy row counts missing from the diagnostic.");
  const legacyCounts = legacyCountsMatch.slice(1).map(Number);
  assert.ok(
    legacyCounts.every(count => count > 0),
    `Expected nonzero legacy rows, found ${legacyCounts.join(",")}.`,
  );

  const exit = await waitForExit(15_000);
  assert.equal(exit.signal, null, `CLI terminated by ${exit.signal}.`);
  assert.equal(exit.code, 0, `CLI exit=${exit.code}. ${stderr}`);
  const migratedUserVersion = await readUserVersion(copiedDatabase);
  assert.equal(migratedUserVersion, targetSchemaVersion);
  const after = await fingerprintSet(original);
  assert.deepEqual(
    after,
    before,
    "The real legacy database files changed during the copy probe.",
  );
  const result = {
    probe: "older-database-copy-current-schema-migration",
    startedAt,
    finishedAt: new Date().toISOString(),
    scriptSha256: await sha256(scriptFile),
    cliSha256: await sha256(cli),
    ownedProcessId,
    originalDatabase: original.main,
    originalWalBytes: before.wal.bytes,
    sourceUserVersion,
    targetSchemaVersion,
    migratedCopyUserVersion: migratedUserVersion,
    legacySessions: legacyCounts[0],
    legacyTokenSamples: legacyCounts[1],
    legacyNonBaselineSamples: legacyCounts[2],
    legacyQuotaSamples: legacyCounts[3],
    originalHashes: Object.fromEntries(
      Object.entries(before).map(([name, value]) => [name, value.sha256]),
    ),
    originalHashesUnchanged: true,
    copyHashMatched: true,
    durationSeconds: 6,
    cliExitCode: exit.code,
    indexedSessions: overview.codex.indexedSessions,
    totalIndexedTokens: overview.codex.totalIndexedTokens,
    exactDeltaTokensToday: overview.codex.exactDeltaTokensToday,
    quotaUsedPercent: overview.codex.quotaUsedPercent,
    accountingQualityDiagnostic: qualityDiagnostic.message,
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
  ]);
  assert.equal(
    Boolean(ownedProcessId && !observedExit && isProcessAlive(ownedProcessId)),
    false,
    "Legacy database cleanup left its owned CLI process running.",
  );
}
} finally {
  let sourceProtectionError;
  try {
    const finalSourceFingerprint = await fingerprintSet(original);
    assert.deepEqual(
      finalSourceFingerprint,
      before,
      "The real legacy database files changed during a failed copy probe.",
    );
  } catch (error) {
    sourceProtectionError = error;
  } finally {
    const relativeCleanupRoot = path.relative(os.tmpdir(), temporaryRoot);
    assert.ok(
      relativeCleanupRoot
      && relativeCleanupRoot !== ".."
      && !relativeCleanupRoot.startsWith(`..${path.sep}`)
      && !path.isAbsolute(relativeCleanupRoot),
      "Refusing to clean a path outside the system temp directory.",
    );
    await rm(temporaryRoot, { recursive: true, force: true });
  }
  if (sourceProtectionError) throw sourceProtectionError;
}

async function fingerprintSet(files) {
  return Object.fromEntries(
    await Promise.all(
      Object.entries(files).map(async ([name, file]) => {
        const metadata = await stat(file);
        return [
          name,
          {
            bytes: metadata.size,
            modifiedMilliseconds: metadata.mtimeMs,
            sha256: await sha256(file),
          },
        ];
      }),
    ),
  );
}

async function sha256(file) {
  return createHash("sha256").update(await readFile(file)).digest("hex");
}

async function readUserVersion(file) {
  const header = await readFile(file);
  assert.ok(header.length >= 64, "SQLite header is truncated.");
  assert.equal(
    header.subarray(0, 16).toString("binary"),
    "SQLite format 3\u0000",
    "Unexpected database header.",
  );
  return header.readUInt32BE(60);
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

function pathsOverlap(left, right) {
  return isSameOrDescendant(left, right) || isSameOrDescendant(right, left);
}

function isSameOrDescendant(candidate, rootPath) {
  const relative = path.relative(rootPath, candidate);
  return relative === ""
    || (!relative.startsWith(`..${path.sep}`) && !path.isAbsolute(relative));
}
