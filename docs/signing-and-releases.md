# Signing and Releases

## Current status

The next TokenScope Public Beta is an **unsigned pre-release**. The project does not currently claim:

- a signed Windows publisher identity;
- an official binary download URL in the README;
- an automated update channel;
- a CI badge or hosted-build attestation.

Windows may display SmartScreen or unknown-publisher warnings. Do not teach users to bypass a warning blindly. Users should first confirm the source, release notes, and hashes, then decide whether they trust the unsigned build.

The version and packaging contracts are implemented in the source tree, but a
locally verified candidate is not thereby claimed as installed, signed,
attested, or published. Those outcomes require fresh evidence from the frozen
release asset set.

## Release asset set

A Public Beta release should be treated as one inseparable asset set. Depending on the release, that set may contain a portable archive, an installer, or both, together with:

- a SHA-256 checksum file covering every distributable artifact;
- a machine-readable file manifest when the package format supports it;
- this license and all required third-party notices;
- a CycloneDX SBOM generated from the snapshotted `packages.lock.json` inputs, including each lock path/SHA-256, NuGet `contentHash`, and resolved dependency relationships;
- a source/provenance manifest that records the immutable Git revision plus the source-manifest and SBOM hashes;
- release notes with supported Windows and architecture;
- known limitations, migration notes, and rollback instructions.

Do not copy an installer from one release and a checksum file from another. A checksum proves file identity relative to the published manifest; it does not prove publisher identity or software safety.

The portable archive must contain `TokenScope.Cli.exe`, `LICENSE`,
`THIRD-PARTY-NOTICES.md`, `SOURCE-SHA256SUMS.txt`,
`<release>.sbom.cdx.json`, and `<release>.provenance.json`. The Windows installer
embeds the same evidence files alongside the verified portable archive and
displays the license. The portable closed-world manifest and installer
extraction verification both cover these files.

## Public Beta release gates

Before publishing an artifact:

1. Require a clean Git working tree and index, record the immutable revision,
   and reconstruct the build snapshot from that revision's tracked file blobs.
2. Use the committed `global.json`, project files, NuGet configuration, and
   tracked lock files to restore and inventory the exact dependency graph.
3. Run the relevant full regression and packaging lifecycle checks.
4. Verify the packaged application, not only the source checkout.
5. Confirm the default is metadata-only and prompt/response body indexing is off.
6. Confirm the dashboard binds only to loopback and rejects unauthenticated API requests.
7. Confirm the optional OTel receiver binds to loopback and documents default port `4319`.
8. Confirm the browser dashboard opens through the native app and tolerates a dynamic dashboard port when the preferred port is occupied.
9. Exercise install, launch, upgrade, uninstall, retained-data, and rollback behavior.
10. Generate hashes only after the candidate is frozen.
11. Verify every hash from a clean copy of the final release directory.
12. Add synthetic-data screenshots only after visual acceptance; never publish real user data.
13. Regenerate third-party notices offline from the source snapshot's tracked
    lock files and verified local package archives, then verify the generated
    notice byte-for-byte as part of the final asset set.

If the source or package changes after hashes or tests are produced, the affected evidence is stale and must be regenerated.

The repository CI is a source-verification signal, not a hosted release
attestation. Its contract performs locked restore, emits a machine-readable
verification summary, generates the SBOM, and byte-compares the final uploaded
SBOM with two independent generations. A successful local or repository run
does not establish that a package was installed, signed, timestamped, or
published. Packaging and installation evidence are candidate-specific;
signing credentials, trusted timestamping, and hosted release attestation are
external release boundaries.

## Version and provenance

Release notes should identify:

- the public version;
- the source revision;
- build date and target runtime;
- supported Windows version and architecture;
- accounting contract and storage migration boundaries;
- whether the artifact is signed or unsigned;
- exact filenames and SHA-256 values.

The portable provenance manifest is not a substitute for release notes, but it must bind the packaged source manifest and SBOM to the recorded Git revision. A missing Git revision, source-manifest hash, or SBOM hash blocks portable release assembly.

Private builds and internal release candidates are not public versions. Their filenames or historical validation results must not be used to imply support for a public artifact.

## Signing roadmap

Code signing is a future distribution improvement, not a current capability claim. When signing is introduced:

- protect signing credentials outside the repository;
- sign only a frozen, verified artifact;
- timestamp signatures using an appropriate trusted service;
- verify Authenticode status on a clean Windows environment;
- publish both signature and SHA-256 verification instructions;
- document publisher-name changes as a trust-impacting release event.

A signed artifact still requires tests, provenance, dependency notices, and a security review.

## Upgrade, user data, and rollback

Release packaging must preserve user data unless the user explicitly chooses to remove it. TokenScope application data normally lives under `%LOCALAPPDATA%\TokenScope`; Codex source data is outside TokenScope's ownership.

An upgrade must not:

- silently convert `estimated` or `legacy_unknown` history into exact data;
- delete Codex source files;
- replace an existing database without a recoverable backup;
- change content-indexing defaults without disclosure;
- expose the local dashboard beyond loopback.

Rollback instructions must state which application versions and database schemas are compatible. Keeping an old installer is not sufficient if the database migration is not reversible.

## Verifying an unsigned package

Until signed releases exist:

1. Obtain every file from the same official repository release page once one is published.
2. Compare the artifact's SHA-256 value with the checksum asset from that release.
3. Read the release notes and known limitations.
4. Scan the artifact using the user's normal security tools.
5. If any filename, size, hash, source, or warning differs from the published record, stop.

This repository intentionally provides no placeholder download link: a link will be added only when an actual release asset set exists.
