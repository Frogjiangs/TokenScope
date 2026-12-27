# Security Policy

[← README](README.md) · [简体中文](README.zh-CN.md) · [Changelog](CHANGELOG.md) · [Privacy](PRIVACY.md) · [Security](SECURITY.md) · [Contributing](CONTRIBUTING.md)

## Supported versions

TokenScope is Public Beta software and does not yet promise a stable public API. Security fixes are provided on a best-effort basis for the latest published Public Beta only. Older private builds, development snapshots, and superseded release candidates are not supported.

The current Public Beta release line is unsigned. Code signing status is a distribution property, not proof that a build is safe; see [Signing and releases](docs/signing-and-releases.md).

## Reporting a vulnerability

Keep vulnerability details private. Include the affected version, the impact and minimal steps to reproduce with synthetic data.

If GitHub Private Vulnerability Reporting is available in the repository's **Security** tab, use it. If it is not available, open a minimal public issue asking a maintainer to establish a private contact channel. Include no exploit details or sensitive diagnostics in that issue.

This project does not currently promise a response or remediation SLA. A maintainer should acknowledge a valid private report, establish impact and affected versions, prepare a fix, and coordinate disclosure before publishing technical details.

## Data to remove before reporting

Keep these items out of reports and attachments.

- Provider account files, `auth.json`, cookies, credentials and bearer tokens.
- TokenScope dashboard URLs or URL fragments containing a runtime access token.
- Prompt or assistant-response bodies.
- Real databases, client transcripts, session indexes and unredacted logs.
- User names, home-directory paths, project paths, task titles, or repository names.

Prefer a synthetic reproduction. If logs are necessary, review every line and replace identifying values with stable placeholders so relationships remain debuggable.

## Security boundaries

TokenScope relies on Windows account isolation. Local state is stored under `%LOCALAPPDATA%\TokenScope` (or a configured custom data directory). Protect that directory and [local source files](PRIVACY.md) accordingly.

- The full dashboard and optional OpenTelemetry receiver bind to loopback (`127.0.0.1`) only.
- The dashboard prefers `127.0.0.1:48271` and falls back to a free dynamic port on `127.0.0.1`.
- The OpenTelemetry receiver defaults to `127.0.0.1:4319` and can be disabled or moved to another port.
- The dashboard access token is runtime-scoped, read from the URL fragment, removed from the address bar and browser history, and kept in session storage for that browser tab. Another process running as the same user may still be able to inspect local process state, files, or traffic.
- TokenScope does not intentionally expose a LAN or internet listener.

## Security invariants

Changes must preserve the following properties.

- No client patching, renderer injection, DLL injection, or browser-cookie extraction.
- No storage or transmission of provider credentials by TokenScope.
- No remote dashboard binding by default.
- No silent editing of client configuration.
- No prompt or response body indexing by default in a Public Beta artifact.
- No exact-accounting claim for estimated or `legacy_unknown` data.
- No real user data in tests, screenshots, or issue templates.

Please report regressions in any of these invariants as security issues.
