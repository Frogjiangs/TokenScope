# Changelog

[← README](README.md) · [简体中文](README.zh-CN.md) · [Changelog](CHANGELOG.md) · [Privacy](PRIVACY.md) · [Security](SECURITY.md) · [Contributing](CONTRIBUTING.md)

This log follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). The dated milestones summarize development leading up to the Public Beta. Only versioned entries identify releases.

## Release Timeline

| Date | Version or milestone | What changed |
| --- | --- | --- |
| 2026-12-27 | [6.7.0-beta.62 · Public Beta](#670-beta62---2026-12-27-public-beta) | English and Simplified Chinese across the web dashboard and Windows desktop, with privacy checks for public builds. |
| 2026-12-26 | [Quota history](#quota-history-2026-12-26) | Charts separate accounts and reset windows and retain history across restarts. |
| 2026-12-20 | [Quick Look](#quick-look-2026-12-20) | Check balances from the tray or keep a floating quota bar beside your editor. |
| 2026-12-19 | [DeepSeek usage](#deepseek-usage-2026-12-19) | Trace local token counts to a model and client without affecting Claude totals. |
| 2026-12-12 | [Provider views](#provider-views-2026-12-12) | Compare Anthropic quota pools and Google Gemini windows alongside Codex. |
| 2026-12-11 | [Codex ledger](#codex-ledger-2026-12-11) | Count each response once, even when a fork inherits earlier work. |

## [6.7.0-beta.62] - 2026-12-27 (Public Beta)

### Added

- **Web dashboard.** Switch between English and Simplified Chinese on the overview, provider pages, Source Doctor and OpenTelemetry panels. Open a page with `?lang=en` without changing the saved preference.
- **Windows desktop.** Choose the language for the native WPF tray menu, Quick Look and floating bars independently of the browser. See [language settings](README.md#english-and-simplified-chinese).
- **Per-response exact ledger.** Codex usage is accounted per response, so T3 Code turns and native records that describe the same turn count once. Forks and subagents contribute only new work, and cumulative snapshots or copied histories are deduplicated by canonical source identity rather than visible names. Reconstructed usage stays separate from `local exact` totals. See [Codex ledger](#codex-ledger-2026-12-11).
- **Reset-aware quota history.** Charts keep the selected time range across refreshes and retain history across restarts. Confirmed resets split the curve at the reported boundary, while small shifts in a reset deadline no longer create extra segments; login switches, conflicting readings and missing pools stop a line without corrupting sibling accounts. See [Quota history](#quota-history-2026-12-26).
- **Shared-pool runway.** Per-model Codex token runway is calibrated from local usage against actual provider quota deltas inside each shared pool, and model estimates expire when the shared quota window resets.
- **Quick Look and floating bars.** The native WPF tray panel compares balances and reset times and links each reading to its source. The optional quota bar stays visible without taking keyboard focus. See [Quick Look](#quick-look-2026-12-20).
- **Local OTLP receiver and Source Doctor.** A loopback OpenTelemetry receiver verifies event delivery separately from the JSONL token ledger and never adds a second copy of tokens. Source Doctor identifies collection gaps, and the read-only `status` and `doctor` commands report health with deterministic exit codes. See [accuracy and data sources](docs/accuracy-and-data-sources.md).
- **Provider views.** Inspect Anthropic Claude Code activity by model and compare verified quota pools across accounts, view Gemini windows from local Antigravity caches, and trace DeepSeek token counts by model and channel without affecting Anthropic totals. See [Provider views](#provider-views-2026-12-12) and [DeepSeek usage](#deepseek-usage-2026-12-19).

### Security & Privacy

- **Metadata-only defaults.** The default index excludes prompt and response bodies. The dashboard API requires a runtime-scoped local access token, reads it from the URL fragment, removes it from the address bar and browser history, and listens only on loopback. See [privacy and data removal](PRIVACY.md).
- **Public-build privacy checks.** The screenshots use synthetic data. The public export checks source files and portable archives for private paths, flagged account names, email addresses and local databases.
- **Reproducible supply chain.** Dependencies restore from locked `packages.lock.json` graphs. Release bundles include a CycloneDX SBOM, a provenance manifest bound to the recorded Git revision, and third-party notices generated offline from the recorded dependency graph. See [signing and releases](docs/signing-and-releases.md).

The Windows x64 portable beta is **unsigned**. Verify the ZIP against `SHA256SUMS.txt` from the same release before extracting it. [Get started](README.md#get-started) · [Signing and releases](docs/signing-and-releases.md)

## Quota history (2026-12-26)

### Changed

- **Interactive charts.** Refreshing a chart keeps the time you selected. Confirmed resets split the curve at the reported boundary. Small changes to a reset deadline no longer create extra segments.

### Fixed

- **Account changes.** Quota lines stop at a change of login, a conflicting reading or a missing pool. Usage recorded during a gap still counts.
- **History recovery.** An empty response at startup or a switch to a one-day view could overwrite a longer saved history. The complete curve now survives both.

## Quick Look (2026-12-20)

### Added

- **Windows tray.** Open the native WPF Quick Look panel to compare balances and reset times. Select a reading to see its source. The optional quota bar stays visible without taking keyboard focus.

### Changed

- **Live updates.** New quota readings appear without a full dashboard reload. Charts and supporting details load independently, so a slow history query no longer holds up the latest balance.

### Fixed

- **Missing data.** Days without DeepSeek coverage stay unknown. The dashboard distinguishes a gap in collection from a measured interval with no activity.
- **Model estimates.** Codex estimates now expire when the shared quota window resets.

## DeepSeek usage (2026-12-19)

### Added

- **DeepSeek.** Inspect input, cache hits and output by model and channel from Claude Code and T3-linked OpenCode records. DeepSeek reports token counts only.

### Changed

- **Google.** Since 2026-12-16, Gemini activity and quota estimates have used per-call token counts from native Antigravity transcripts.

### Fixed

- **Attribution.** Repeated copies of a DeepSeek response count once. DeepSeek calls made through Claude Code stay out of Anthropic usage and quota calculations.

## Provider views (2026-12-12)

### Added

- **Anthropic.** Inspect Claude Code activity by model and compare verified quota pools across accounts.
- **Google.** View Gemini quota windows from local Antigravity caches alongside related T3 Code activity.

### Fixed

- **Reconciliation.** Partial T3 Code totals no longer establish a confirmed match with native Claude activity. Missing quota readings remain distinct from a verified zero.

## Codex ledger (2026-12-11)

### Added

- **Local accounting.** A per-response Codex ledger powers the Windows tray and dashboard. Matching T3 Code turns and native records count once. Forks and subagents contribute only new work. Reconstructed usage stays separate from exact local totals.

### Privacy & Reliability

- **Diagnostics.** Source Doctor identifies collection gaps. The local OpenTelemetry receiver lets you check event delivery separately from the JSONL token ledger. [How usage is verified](docs/accuracy-and-data-sources.md)
