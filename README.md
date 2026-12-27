<div align="center">
  <img src="docs/assets/tokenscope-hero-banner.svg" width="100%" alt="TokenScope for Windows · OpenAI Codex, Anthropic Claude Code, Google Gemini and DeepSeek">
  <h1>TokenScope</h1>
  <p><strong>Local-first token accounting, truthful quota history, and shared-pool runway forecasting for AI coding agents on Windows.</strong></p>
  <p>
    <img src="https://img.shields.io/badge/Windows-x64-0078D4?style=flat-square" alt="Windows x64">
    <img src="https://img.shields.io/badge/.NET-8-512BD4?style=flat-square" alt=".NET 8">
    <img src="https://img.shields.io/badge/Local--First-087F68?style=flat-square" alt="Local-First">
    <img src="https://img.shields.io/badge/Bilingual-EN%2F%E4%B8%AD%E6%96%87-40618A?style=flat-square" alt="Bilingual EN/中文">
    <a href="LICENSE"><img src="https://img.shields.io/badge/License-Apache--2.0-475569?style=flat-square" alt="Apache-2.0"></a>
  </p>
  <p>
    <b>English</b> &nbsp;|&nbsp; <a href="README.zh-CN.md">简体中文</a> &nbsp;·&nbsp;
    <a href="https://frogjiangs.github.io/TokenScope/">🌐 Live Showcase</a> &nbsp;·&nbsp;
    <a href="#why-tokenscope">Why TokenScope</a> &nbsp;·&nbsp;
    <a href="#core-engineering">Core Engineering</a> &nbsp;·&nbsp;
    <a href="#screenshots">Screenshots</a> &nbsp;·&nbsp;
    <a href="#quick-start">Quick Start</a> &nbsp;·&nbsp;
    <a href="CHANGELOG.md">Changelog</a>
  </p>
</div>

<a id="why-tokenscope" name="why-tokenscope"></a>

## ⚡ Why TokenScope?

Simple log counters and status bar scripts break down as soon as you fork sessions, delegate to subagents, run T3 Code alongside native CLIs, or switch accounts mid-week. TokenScope is built as a deterministic local accounting and observability engine for **OpenAI Codex**, **Anthropic Claude Code**, **Google Gemini (Antigravity)**, and **DeepSeek**.

| Real-World Failure Mode | Naive Scripts & Parsers | TokenScope |
| --- | --- | --- |
| **Forked & resumed sessions** | Re-read copied parent transcripts and double-count inherited tokens | Verifies fork and subagent lineage against parent fingerprints; credits only net-new incremental work |
| **T3 Code + native client overlap** | Sum each client separately and count the same turn twice | Reconciles native and T3 records by session/turn identity so matching turns count exactly once |
| **Missing readings vs `0%` left** | Render missing probes as fake `0%` or wipe valid prior history | Separates confirmed `0%` exhaustion, unverified collection gaps, and expired snapshots with observation timestamps |
| **Account & reset boundaries** | Flatten multiple logins and reset cycles into one misleading chart | Splits quota curves at confirmed resets, login switches, and pool changes while preserving history across restarts |
| **Remaining capacity planning** | Show raw percentages with no hint of model burn-rate differences | Calibrates per-model token runway from local usage vs real provider quota deltas inside each shared pool |
| **Desktop coding workflow** | Require keeping a heavy web tab open or polling CLI scripts manually | Instant native WPF **Quick Look**, non-focus-stealing floating strips beside your editor, and a loopback web dashboard |

<a id="core-engineering" name="core-engineering"></a>

## 🛠️ Core Engineering

### 1. Per-Response Exact Local Ledger & Cross-Source Reconciliation
Every provider tracks native response identity, ordinals, and continuity checks instead of fragile cumulative file totals. Codex fork replay verifies parent history and fingerprints to strip inherited context (deferring attribution when parent evidence is missing) and prevents subagent rollups from duplicating root totals, while native and T3 Code overlap reconciliation counts matching turns once. Reconstructed (`estimated`) and incomplete (`legacy_unknown`) records remain strictly isolated from `local exact` totals, and DeepSeek calls routed through Claude Code are classified under DeepSeek without polluting Anthropic usage or quota math.

### 2. Truthful Quota History, Reset Segmentation & Account Isolation
Quota timelines are keyed by account or instance, plan, pool, and reset window so five-hour and seven-day constraints never mask each other. Confirmed resets split curves cleanly at the reported boundary while tolerating minor reset-deadline jitter without creating spurious segments. Login switches, conflicting readings, or missing pools isolate the affected trace without corrupting sibling accounts, and saved history survives restarts and empty startup probes.

### 3. Shared-Pool Model Runway Forecasting
When enough same-window history exists, TokenScope pairs local token consumption against observed provider percentage-point deltas to estimate how many more tokens the remaining shared balance can sustain per model (such as `GPT-6.3 Astra` vs `GPT-6.2 Sol`, `Opus 5.6` vs `Fable 5.2`, and `Gemini 4 Neon`). Forecasts expire automatically on window reset and explicitly label rows inside the same pool as mutually exclusive alternatives rather than additive totals.

### 4. Lightweight Native WPF Tray & Non-Focus-Stealing Overlays
Single-click the tray icon for **Quick Look** (pinnable, instant <kbd>Esc</kbd> dismiss) or dock the multi-provider quota bar and Codex performance strip beside your editor without stealing keyboard focus (`ShowActivated = false`). The desktop layer minimizes background overhead using frame-free static progress bar templates, compare-before-write UI updates, tiered incremental log scanning, and `System.GC.ConserveMemory`, while sharing the exact same `TokenScope.Core` engine and SQLite WAL ledgers as the browser dashboard.

### 5. Local Loopback OpenTelemetry Receiver & Dry-Run-First Source Doctor
A built-in loopback OTLP receiver (`127.0.0.1:4319` by default) independently verifies live Codex event delivery without ever adding a second copy of tokens to the JSONL ledger. **Source Doctor** inspects SQLite integrity and client paths, enforcing a dry-run-first repair workflow with verified backups applied safely on restart; companion zero-write `TokenScope.Cli.exe status` and `doctor [--full]` commands inspect private snapshots and emit machine-readable JSON with deterministic exit codes (`0` healthy, `1` degraded, `2` unavailable/incompatible, `64` invalid args).

### 6. Local-First Privacy & Verifiable Supply Chain
Default ingestion is metadata-only with prompt and response body indexing disabled, and the local ASP.NET Core dashboard binds exclusively to loopback (`127.0.0.1:48271` preferred) behind a runtime access token consumed from the URL fragment and stripped from browser history. Releases use locked `packages.lock.json` restores, automated CycloneDX SBOMs byte-verified across two independent generations, and immutable Git revision provenance (`provenance.json`); both the web dashboard and Windows desktop support independent **EN / 中文** switching.

<a id="architecture" name="architecture"></a>

## 🏗️ Architecture

```mermaid
flowchart TD
    subgraph Sources["Local Data Sources"]
        S1["Codex JSONL & App-Server"]
        S2["Claude Code Transcripts & Limits"]
        S3["Antigravity & T3 Code State"]
        S4["Local OTLP (127.0.0.1:4319)"]
    end

    subgraph Ingest["Collection & Reconciliation"]
        C1["Tiered File & DB Collectors"]
        C2["Fork/Subagent Lineage & Overlap Dedup"]
        C3["OTel Delivery Verification"]
    end

    subgraph Core["Storage & Core Analytics"]
        DB[("SQLite WAL Ledgers")]
        AN["TokenScope.Core: Reset History & Runway Forecast"]
    end

    subgraph Surfaces["Local Presentation & Diagnostics"]
        UI1["Native WPF Tray, Quick Look & Floating Bars"]
        UI2["Loopback Dashboard (127.0.0.1:48271)"]
        UI3["Read-Only CLI (status / doctor)"]
    end

    S1 --> C1
    S2 --> C1
    S3 --> C1
    C1 --> C2
    C2 --> DB
    DB --> AN
    S4 --> C3
    C3 -. "Isolated from JSONL totals" .-> AN
    AN --> UI1
    AN --> UI2
    DB -. "Snapshot inspect, zero writes" .-> UI3
```

`TokenScope.Core` has zero dependency on WPF: derived views and the read-only CLI cannot mutate canonical token or conflict tables, and closing the browser leaves background collection running until you exit from the tray.

## Screenshots

<p align="center">
  <a href="docs/assets/en-overview-light.png#gh-light-mode-only"><img src="docs/assets/en-overview-light.png#gh-light-mode-only" width="100%" alt="Light overview dashboard showing four providers, quota history, and recent token usage"></a>
  <a href="docs/assets/en-overview-dark.png#gh-dark-mode-only"><img src="docs/assets/en-overview-dark.png#gh-dark-mode-only" width="100%" alt="Dark overview dashboard showing four providers, quota history, and recent token usage"></a>
  <br>
  <em>Overview (adapts automatically to GitHub light and dark themes) · All screenshots use synthetic data. Select any screenshot to enlarge it.</em>
</p>

<table>
  <tr>
    <td align="center" width="58%">
      <a href="docs/assets/en-overview-dark.png#gh-light-mode-only"><img src="docs/assets/en-overview-dark.png#gh-light-mode-only" width="100%" alt="Dark dashboard with token activity and quota charts"></a>
      <a href="docs/assets/en-overview-light.png#gh-dark-mode-only"><img src="docs/assets/en-overview-light.png#gh-dark-mode-only" width="100%" alt="Light dashboard with token activity and quota charts"></a><br>
      <strong>Light &amp; Dark Themes</strong> · Companion overview theme
    </td>
    <td align="center" width="42%">
      <a href="docs/assets/en-quick-look-compact.png"><img src="docs/assets/en-quick-look-compact.png" width="260" alt="Native WPF tray Quick Look panel with remaining quotas and reset times"></a><br>
      <strong>Windows Tray</strong> · Native WPF Quick Look
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <a href="docs/assets/en-openai-history.png"><img src="docs/assets/en-openai-history.png" width="100%" alt="OpenAI Codex usage before and after a confirmed quota reset"></a><br>
      <strong>OpenAI Codex</strong> · Reset-segmented history
    </td>
    <td align="center" width="50%">
      <a href="docs/assets/en-anthropic-pools.png"><img src="docs/assets/en-anthropic-pools.png" width="100%" alt="Anthropic Claude Code limits by account, time window, and model pool"></a><br>
      <strong>Anthropic Claude Code</strong> · Account quota pools
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <a href="docs/assets/en-google-deepseek.png"><img src="docs/assets/en-google-deepseek.png" width="100%" alt="Google Gemini quota windows and DeepSeek token counts by model and channel"></a><br>
      <strong>Google Gemini &amp; DeepSeek</strong> · Windows and channels
    </td>
    <td align="center" width="50%">
      <a href="docs/assets/en-dev-diagnostics.png"><img src="docs/assets/en-dev-diagnostics.png" width="100%" alt="Source Doctor health checks and local OpenTelemetry event delivery"></a><br>
      <strong>Source Doctor &amp; OTel</strong> · Health and diagnostics
    </td>
  </tr>
</table>

## Provider Comparison

| Provider | Local usage ledger | Quotas and resets | Shared-pool runway estimates |
| --- | --- | --- | --- |
| **OpenAI** · Codex | JSONL events, fork lineage, and subagents | Active account, including 5 h and 7 d windows where supported | Per model on eligible plans |
| **Anthropic** · Claude Code | Native message IDs, cache reads, and writes | 5 h, 7 d, and model-specific pools scoped by account | Per account and model |
| **Google** · Gemini | Antigravity per-call logs and eligible T3 turns | 5 h and 7 d windows per configured instance | Single connected instance only |
| **DeepSeek** | Claude Code and T3-linked OpenCode messages | Token counts only; no balance or reset data | Unavailable |

Matching T3 Code and native turns count once. Models sharing the same balance pool represent mutually exclusive alternatives and must not be added together.

## Tray Shortcuts

| Tray icon | Action |
| --- | --- |
| **Click** | Open **Quick Look** for live balances and reset countdowns. Pin it or press <kbd>Esc</kbd> to dismiss. |
| **Double-click** | Open the local loopback dashboard for reset charts, model breakdowns, and **Source Doctor**. |
| **Right-click** | Toggle the non-focus-stealing multi-provider quota bar or Codex performance bar, switch language, or exit. |

## English and Simplified Chinese

Both interfaces default to Simplified Chinese and persist language choices independently.

- **Web dashboard** · Toggle **EN / 中文** in the header, or pass `?lang=en` to view in English without altering your saved preference.
- **Windows desktop** · Right-click the tray icon and choose **Language / 语言 → English** (or set `TOKENSCOPE_UI_LANG=en`) for the menu, Quick Look, and floating bars.

<a id="get-started" name="get-started"></a>

## Quick Start

**Windows 10 version 2004 or later (x64)** · Requires **.NET 8 Desktop Runtime (x64)** and **ASP.NET Core 8.0 Runtime (x64)**, or the **.NET 8 SDK**, plus at least one supported client with local history.

### Portable beta · `6.7.0-beta.62`

1. Download the Windows x64 portable ZIP and `SHA256SUMS.txt` from the same release. The [Public Beta is unsigned](docs/signing-and-releases.md), so Windows may display an unknown publisher warning.
2. Verify the archive hash in PowerShell before extracting; proceed only if it prints `True`:

   ```powershell
   $zip = 'TokenScope-6_7_0-beta_62-win-x64-portable.zip'
   $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
   (Get-Content .\SHA256SUMS.txt) -contains "$hash  $zip"
   ```

3. Extract the complete ZIP and launch `TokenScope.exe`. Click the tray icon for **Quick Look** or double-click for the dashboard; right-click → **Exit TokenScope** to stop background collection.

### Build from source

Install the .NET 8 SDK pinned in [global.json](global.json) and run from the repository root in PowerShell:

```powershell
dotnet restore TokenScope.sln --locked-mode --configfile NuGet.Config
dotnet build TokenScope.sln -c Release --no-restore
dotnet run --project src/TokenScope.App/TokenScope.App.csproj -c Release --no-build
```

## Recent Updates

- **2026-12-27** · [6.7.0-beta.62](CHANGELOG.md#670-beta62---2026-12-27-public-beta) — Independent EN/中文 switching for the web dashboard and Windows WPF desktop, plus public-build privacy checks.
- **2026-12-26** · [Quota history](CHANGELOG.md#quota-history-2026-12-26) — Confirmed reset segmentation with jitter tolerance, account-switch isolation, and full history recovery across restarts.
- **2026-12-20** · [Quick Look](CHANGELOG.md#quick-look-2026-12-20) — Native WPF tray Quick Look, non-focus-stealing floating quota bar, live incremental updates, and reset-expiring estimates.
- **2026-12-19** · [DeepSeek usage](CHANGELOG.md#deepseek-usage-2026-12-19) — DeepSeek model and channel attribution isolated from Anthropic totals, plus per-call Antigravity Gemini accounting.
- **2026-12-12** · [Provider views](CHANGELOG.md#provider-views-2026-12-12) — Multi-account Anthropic quota pools, per-instance Gemini windows, and strict separation of missing readings from `0%`.
- **2026-12-11** · [Codex ledger](CHANGELOG.md#codex-ledger-2026-12-11) — Per-response Codex accounting with fork/subagent deduplication, Source Doctor, and local loopback OTel verification.

## Documentation

| Guide | Topics covered |
| --- | --- |
| [Accuracy and data sources](docs/accuracy-and-data-sources.md) · [Collectors](docs/source-collectors.md) | `local exact` vs `estimated` vs `legacy_unknown`, overlap rules, reset segmentation, runway math, and tiered file scanning. |
| [Architecture](docs/architecture.md) · [CLI diagnostics](docs/architecture.md#read-only-diagnostics) | `TokenScope.Core` / `App` / `Cli` boundaries, SQLite WAL stores, and zero-write `status` / `doctor` exit codes (`0/1/2/64`). |
| [Privacy and storage](PRIVACY.md) · [Security](SECURITY.md) | Metadata-only defaults, loopback dashboard (`127.0.0.1:48271`), fragment-consumed auth token, and OTel (`127.0.0.1:4319`). |
| [Signing and releases](docs/signing-and-releases.md) | Unsigned beta verification, CycloneDX SBOM, `provenance.json`, upgrades, and safe rollback boundaries. |

<p align="center">
  <a href="CHANGELOG.md">Full changelog</a> &nbsp;·&nbsp; <a href="CONTRIBUTING.md">Contributing</a> &nbsp;·&nbsp; <a href="SECURITY.md">Security</a> &nbsp;·&nbsp; <a href="LICENSE">Apache-2.0</a> &nbsp;·&nbsp; <a href="THIRD-PARTY-NOTICES.md">Third-party notices</a>
</p>
