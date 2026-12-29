# Security Policy

## Supported versions

TokenScope is Public Beta software and does not yet promise a stable public API. Security fixes are provided on a best-effort basis for the latest published Public Beta only. Older private builds, development snapshots, and superseded release candidates are not supported.

The current Public Beta release line is unsigned. Code signing status is a distribution property, not proof that a build is safe; see [Signing and releases](docs/signing-and-releases.md).

## Reporting a vulnerability

Do not open a public issue containing a vulnerability proof, credentials, access tokens, private paths, database contents, prompt text, or response text.

If GitHub Private Vulnerability Reporting is available in the repository's **Security** tab, use it. If it is not available, open a minimal public issue asking a maintainer to establish a private contact channel. Include no exploit details or sensitive diagnostics in that issue.

This project does not currently promise a response or remediation SLA. A maintainer should acknowledge a valid private report, establish impact and affected versions, prepare a fix, and coordinate disclosure before publishing technical details.

## Data to remove before reporting

Never attach these files unredacted:

- Codex `auth.json`, cookies, credentials, or bearer tokens.
- TokenScope dashboard URLs or URL fragments containing a runtime access token.
- Prompt or assistant-response bodies.
- A real TokenScope database, Codex JSONL session file, or session index.
- User names, home-directory paths, project paths, task titles, or repository names.

Prefer a synthetic reproduction. If logs are necessary, review every line and replace identifying values with stable placeholders so relationships remain debuggable.

## Security boundaries

TokenScope is a local observability tool, not a security boundary between processes running as the same Windows user.

- The full dashboard and optional OpenTelemetry receiver bind to loopback only.
- The dashboard uses a runtime-scoped access token, but another process running as the same user may still be able to inspect local process state, files, or traffic.
- The default OpenTelemetry receiver is `127.0.0.1:4319`; it is optional and configurable.
- The dashboard prefers a local port and falls back to a free dynamic port.
- TokenScope does not intentionally expose a LAN or internet listener.

If an attacker can read the user's Codex directory or `%LOCALAPPDATA%\TokenScope`, TokenScope cannot restore confidentiality for data already available to that account.

## Security invariants

Changes must preserve these properties:

- No Codex app patching, renderer injection, DLL injection, or browser-cookie extraction.
- No storage or transmission of Codex credentials.
- No remote dashboard binding by default.
- No silent editing of Codex configuration.
- No prompt or response body indexing by default in a Public Beta artifact.
- No exact-accounting claim for estimated or `legacy_unknown` data.
- No real user data in tests, screenshots, or issue templates.

Please report regressions in any of these invariants as security issues.
