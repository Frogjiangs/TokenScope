[← Back to README](../README.md) · [简体中文](../README.zh-CN.md) · [Architecture](architecture.md) · [Accuracy](accuracy-and-data-sources.md) · [Collectors](source-collectors.md) · **Releases**

# Signing and Releases

This document defines the release status, verifiable asset contract, build gates, and safe upgrade/rollback boundaries for **TokenScope `6.7.0-beta.62`** on Windows x64.

## Current status

**TokenScope `6.7.0-beta.62` (Public Beta)** is an **unsigned pre-release** distributed as a Windows x64 portable archive. The project does not currently claim:

- a signed Windows publisher identity (Authenticode);
- an automated update channel;
- a hosted CI release-attestation badge or external build provenance signature.

| Property | Current Public Beta (`6.7.0-beta.62`) |
| --- | --- |
| **Target OS & architecture** | Windows 10 version 2004 or later (x64) |
| **Required runtimes** | **.NET 8 Desktop Runtime (x64)** and **ASP.NET Core 8.0 Runtime (x64)**, or **.NET 8 SDK** ([global.json](../global.json)) |
| **Distribution format** | Portable ZIP archive (a Windows installer is planned for a future release) |
| **Code signing** | **Unsigned** — Windows SmartScreen or unknown-publisher warnings may appear |

> [!WARNING]
> Do not bypass Windows SmartScreen warnings blindly. Always verify the official release source, release notes, and SHA-256 checksums before deciding whether to run an unsigned build.

A locally verified build is never equivalent to an installed, signed, attested, or published release; each claim requires fresh evidence produced from the frozen release asset set.

## Release asset set

Treat every Public Beta release as one **inseparable asset set** — never mix an archive from one build with a checksum file or SBOM from another.

| Artifact | Purpose |
| --- | --- |
| `TokenScope-6_7_0-beta_62-win-x64-portable.zip` | Portable Windows x64 application archive containing `TokenScope.exe`, `TokenScope.Cli.exe`, and embedded compliance/provenance files. |
| `SHA256SUMS.txt` | SHA-256 checksums covering every distributable artifact in the release. |
| `SOURCE-SHA256SUMS.txt` | Checksums of the snapshotted source tree reconstructed from the immutable Git revision. |
| `<release>.sbom.cdx.json` | CycloneDX SBOM generated from tracked `packages.lock.json` inputs (recording lock paths, SHA-256 hashes, NuGet `contentHash`, and resolved dependency graphs). |
| `<release>.provenance.json` | Provenance manifest binding the immutable Git revision to the source-manifest hash and SBOM hash. |
| `LICENSE` & `THIRD-PARTY-NOTICES.md` | Apache-2.0 license and offline-generated third-party dependency notices. |
| Release notes | Public version, supported OS/runtime, known limitations, migration boundaries, and rollback guidance. |

Inside the portable archive, the closed-world manifest verifies the presence of `TokenScope.Cli.exe`, `LICENSE`, `THIRD-PARTY-NOTICES.md`, `SOURCE-SHA256SUMS.txt`, `<release>.sbom.cdx.json`, and `<release>.provenance.json`. A future Windows installer will embed the same evidence files alongside the verified portable payload, display the license, and undergo extraction verification.

> [!NOTE]
> A SHA-256 checksum proves **file identity** relative to the published manifest — it does **not** prove publisher identity or software safety.

## Public Beta release gates

Before any Public Beta candidate can be published, every gate below must pass against the frozen snapshot:

### 1. Source freeze & locked dependencies
1. Require a clean Git working tree and index, record the immutable commit SHA, and reconstruct the build snapshot exclusively from tracked file blobs.
2. Restore and inventory the exact dependency graph using committed [global.json](../global.json), project files, [NuGet.Config](../NuGet.Config), and tracked `packages.lock.json` files (`--locked-mode`).
3. Regenerate `THIRD-PARTY-NOTICES.md` offline from the snapshotted lock files and verified local package archives, then verify the notice file byte-for-byte in the final asset set.

### 2. Verification & runtime security checks
4. Run the full regression suite and packaging lifecycle checks.
5. Verify the **packaged portable application**, not only the source checkout.
6. Confirm default ingestion is metadata-only with prompt and response body indexing disabled.
7. Confirm the web dashboard binds exclusively to loopback (`127.0.0.1`) and rejects unauthenticated API requests.
8. Confirm the optional OTel receiver binds to loopback only and documents default port `4319`.
9. Confirm the browser dashboard launches through the native desktop app and tolerates dynamic port fallback when preferred port `48271` is occupied.
10. Exercise install/extract, launch, upgrade, uninstall/removal, retained-data preservation, and rollback behavior.

### 3. Hash freeze & publication hygiene
11. Generate `SHA256SUMS.txt` only **after** the candidate directory is frozen.
12. Verify every SHA-256 checksum from a clean copy of the final release directory.
13. Add synthetic-data screenshots only after visual acceptance; never include real user data, private paths, or real account identifiers.

If any source file or package changes after tests or hashes are produced, prior evidence is stale and must be regenerated completely.

**CI vs release attestation boundary:** Repository CI is a source-verification signal — not hosted release attestation. CI enforces locked restore, outputs a machine-readable verification summary, generates the CycloneDX SBOM, and byte-compares the uploaded SBOM across two independent generations. Passing CI or local tests does not establish that a package was installed, signed, timestamped, or published; code-signing credentials, trusted timestamping, and hosted attestation remain external release boundaries.

## Version and provenance

Every published release note must explicitly record:

- public version (e.g. `6.7.0-beta.62`) and immutable Git source revision;
- build date, target runtime (`.NET 8 Desktop Runtime (x64)` + `ASP.NET Core 8.0 Runtime (x64)`), and supported Windows version (`Windows 10 2004+ x64`);
- accounting contract and storage migration boundaries;
- signing status (`signed` or `unsigned`);
- exact distributable filenames and SHA-256 hashes.

`<release>.provenance.json` complements — rather than replaces — release notes, and strictly binds the packaged source manifest and SBOM to the immutable Git revision. A missing Git revision, source-manifest hash, or SBOM hash blocks portable release assembly.

Private builds and internal development snapshots are never public versions; their filenames or historical test outputs must not be cited as evidence for a public release.

## Signing roadmap

Code signing is a planned distribution improvement, not a current capability claim. When Authenticode signing is introduced, releases will:

- store and protect signing credentials strictly outside the repository;
- sign only frozen, fully verified release artifacts;
- apply trusted RFC 3161 timestamps to every signature;
- verify Authenticode status on a clean Windows environment;
- publish both Authenticode and SHA-256 verification instructions;
- announce any publisher-name change as a trust-impacting release event.

Signing improves distribution trust; it never replaces regression tests, provenance manifests, dependency notices, or security review.

## Upgrade, user data, and rollback

Release packaging preserves user data unless you explicitly choose to remove it. TokenScope stores application state under `%LOCALAPPDATA%\TokenScope` by default; client source data (Codex, Claude Code, Antigravity, OpenCode, T3 Code) remains in its native directories outside TokenScope's ownership.

An upgrade must **never**:

- silently convert `estimated` or `legacy_unknown` history into `local exact` totals;
- modify or delete client source files;
- overwrite an existing SQLite database without creating a recoverable backup;
- enable prompt or response body indexing silently;
- bind the local dashboard or OTel receiver beyond loopback (`127.0.0.1`).

Before upgrading, exit TokenScope from the tray and back up `%LOCALAPPDATA%\TokenScope` (including `.db`, `-wal`, and `-shm` files together; see [Architecture](architecture.md#collection-and-storage)). Rollback notes must explicitly list compatible application versions and database schema versions — retaining an older archive is insufficient if a schema migration is irreversible.

## Verifying an unsigned package

Until signed releases ship, verify every Public Beta download before extraction:

1. Download the portable ZIP and `SHA256SUMS.txt` from the **same** official GitHub Release page.
2. Verify the SHA-256 hash in PowerShell and proceed only if the command prints `True`:

   ```powershell
   $zip = 'TokenScope-6_7_0-beta_62-win-x64-portable.zip'
   $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
   (Get-Content .\SHA256SUMS.txt) -contains "$hash  $zip"
   ```

3. Review the release notes, runtime requirements, and known limitations.
4. Scan the archive with your normal endpoint security tools.
5. Stop immediately if any filename, size, checksum, source URL, or warning deviates from the published release record.

No placeholder download link is kept in documentation; download URLs are published only when a verified release asset set exists.

---

[Architecture](architecture.md) · [Accuracy and data sources](accuracy-and-data-sources.md) · [Privacy](../PRIVACY.md) · [Security](../SECURITY.md)
