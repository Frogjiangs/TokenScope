# Privacy

[← README](README.md) · [简体中文](README.zh-CN.md) · [Changelog](CHANGELOG.md) · [Privacy](PRIVACY.md) · [Security](SECURITY.md) · [Contributing](CONTRIBUTING.md)

TokenScope collects usage and quota information on your Windows PC. Account labels, project paths and task titles can identify you even when message capture is off.

## What TokenScope reads

Depending on the clients installed and the sources available, TokenScope can read the following local data.

- Codex session logs and indexes under `CODEX_HOME` or `%USERPROFILE%\.codex`, plus quota readings from the Codex app server.
- Claude Code transcripts, local account metadata and quota signals from discovered or configured Claude directories.
- T3 Code records and provider instances, including Antigravity usage and cached quota information.
- Token counts, model and tool names, working directories, timestamps, session relationships and local process statistics.
- OpenTelemetry events that you configure a client to send to the local receiver.

TokenScope may parse messages to derive session titles. Full Codex prompt and response indexing is off by default. Enabling message capture adds sensitive text to the local database. Check the active retention settings before enabling it.

## Data TokenScope stores

By default, the desktop app stores its state here. A custom data directory overrides this location.

```text
%LOCALAPPDATA%\TokenScope
```

The directory can contain these files and records.

- `tokenscope.db`, its SQLite sidecar files, and database backups.
- `settings.json`.
- `runtime.log` and bounded diagnostic metadata.
- Source checkpoints, account identifiers, quota history, task titles, usage records and display preferences.

Codex source files remain in their original locations. TokenScope does not own or delete them.

## Network behavior

TokenScope does not operate a project-hosted cloud service, advertising service, analytics account, or remote sync backend.

- The OpenTelemetry receiver is enabled by default at `127.0.0.1:4319`. You can disable it or change its port. Client export requires separate configuration.
- The full dashboard binds to loopback only. It prefers `127.0.0.1:48271` and selects a free dynamic port if necessary.
- The browser dashboard uses a runtime-scoped local access token. The token is read from the URL fragment, removed from the address bar and browser history, and kept in session storage for that browser tab.

The dashboard runs locally. Provider clients can contact their services when refreshing account or quota information. Browser storage can retain display preferences.

## Retention and deletion

Retention varies by record type. To remove local data, exit TokenScope from the tray and stop any separately configured background launcher. Review the active data directory and back up anything you want to keep. Remove `%LOCALAPPDATA%\TokenScope` (or the configured custom data directory), including SQLite sidecars, and review any external backups. Deleting the portable program folder alone leaves the data in place.

The original client logs remain on disk. Launching TokenScope again can rebuild records from those logs.

## Accuracy and privacy

`local exact` describes reproducibility from available local records; it does not mean official billing accuracy. `estimated` and `legacy_unknown` are kept separate. See [Accuracy and data sources](docs/accuracy-and-data-sources.md).

## Sharing diagnostics

Use a synthetic example for public reports. Keep raw logs, session files and databases private. Remove the following from any screenshot or diagnostic excerpt.

- prompt and response text;
- credentials and dashboard access tokens;
- user, project, repository, task, and session names;
- absolute paths and machine identifiers;
- any data belonging to another person or organization.

See [Security](SECURITY.md) for private vulnerability reporting.
