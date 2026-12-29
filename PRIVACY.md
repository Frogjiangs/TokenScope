# Privacy

TokenScope is designed as a local-first Codex observability tool. This document describes the intended Public Beta behavior and the data boundary contributors must preserve.

## Public Beta default

The Public Beta default is metadata-only. TokenScope does not index prompt text or assistant-response bodies by default. A build must not be published as Public Beta until this default has been verified in the packaged artifact.

If a compatible build provides an explicit content-indexing option and the user enables it, the additional content remains local. It is sensitive data and should have clear retention and deletion controls.

## Data TokenScope reads

Depending on enabled features and available Codex versions, TokenScope may read:

- Local Codex session JSONL files and session indexes under `CODEX_HOME` or the user's `.codex` directory.
- Session metadata such as identifiers, timestamps, working directories, model names, tool names, and task relationships.
- Local token-usage events and cumulative snapshots.
- Quota and reset snapshots exposed through a supported local Codex surface.
- Optional OpenTelemetry data sent by Codex to the TokenScope receiver.
- Local process resource information used for CPU and memory views.

TokenScope should read only what is needed for the enabled feature. Unsupported or ambiguous fields must be reported as unknown instead of being silently reinterpreted.

## Data TokenScope stores

TokenScope stores its application state under:

```text
%LOCALAPPDATA%\TokenScope
```

This may include:

- `tokenscope.db`, its SQLite sidecar files, and database backups.
- `settings.json`.
- `runtime.log` and bounded diagnostic metadata.
- Source checkpoints, freshness state, display preferences, and retained aggregates.

Codex source files remain in their original locations. TokenScope does not own or delete them.

## Network behavior

TokenScope does not operate a project-hosted cloud service, advertising service, analytics account, or remote sync backend.

- The optional OpenTelemetry receiver binds to `127.0.0.1:4319` by default and is configurable.
- The full dashboard binds to loopback only. It prefers port `48271` and selects a free dynamic port if necessary.
- The browser dashboard uses a runtime-scoped local access token.

No LAN or internet access is required for the local dashboard itself. Operating-system components, package restore, Codex, or links opened by the user may have their own network behavior outside TokenScope.

## Retention and deletion

Retention settings may differ by data class and version. The interface should disclose the active policy rather than imply that all rows share one lifetime.

To remove TokenScope data:

1. Exit TokenScope so the database and sidecar files are closed.
2. Uninstall the application if installed.
3. If local data was retained by the uninstaller, remove the `%LOCALAPPDATA%\TokenScope` directory manually after reviewing it.

Uninstalling TokenScope must not delete Codex source files. Backups made outside the application directory are the user's responsibility.

## Accuracy and privacy

`local exact` describes reproducibility from available local records; it does not mean official billing accuracy. `estimated` and `legacy_unknown` are kept separate. See [Accuracy and data sources](docs/accuracy-and-data-sources.md).

## Sharing diagnostics

Before sharing a report, screenshot, export, database, or log, remove:

- prompt and response text;
- credentials and dashboard access tokens;
- user, project, repository, task, and session names;
- absolute paths and machine identifiers;
- any data belonging to another person or organization.

Use synthetic fixtures for bug reports whenever possible. See [Security](SECURITY.md) for private vulnerability reporting.
