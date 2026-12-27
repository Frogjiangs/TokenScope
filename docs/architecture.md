[← Back to README](../README.md) · [简体中文](../README.zh-CN.md) · **Architecture** · [Accuracy](accuracy-and-data-sources.md) · [Collectors](source-collectors.md) · [Releases](signing-and-releases.md)

# Architecture

**TokenScope `6.7.0-beta.62`** is a local-first Windows x64 tray application. One desktop process runs the local collectors, maintains the SQLite WAL stores, renders the native WPF surfaces, and hosts the authenticated browser dashboard on loopback. Closing a browser tab leaves collection running in the background; exiting from the tray stops it.

> [!NOTE]
> **Runtime requirements (Windows 10 version 2004 or later, x64):** requires **.NET 8 Desktop Runtime (x64)** and **ASP.NET Core 8.0 Runtime (x64)**, or the **.NET 8 SDK** pinned in [global.json](../global.json).

## From a local record to the screen

```mermaid
flowchart TB
    subgraph Sources["Local Data Sources"]
        S1["OpenAI Codex JSONL & App-Server"]
        S2["Anthropic Claude Code Transcripts & Limits"]
        S3["Google Antigravity Logs & Local Cache"]
        S4["DeepSeek via Claude Code & OpenCode"]
        S5["T3 Code statev2.sqlite & Provider Cache"]
        S6["Optional Codex OTLP (127.0.0.1:4319)"]
        S7["Windows Process Samples"]
    end

    subgraph Core["TokenScope.Core: Ingestion, Storage & Analytics"]
        COL["Tiered File, Cache & DB Collectors"]
        DB1[("tokenscope.db (WAL)")]
        DB2[("claude-code.db (WAL)")]
        DB3[("Antigravity Observation Stores")]
        REC["OverviewProjection & Cross-Source Dedup"]
        QUOTA["Quota History, Reset Splits & Runway"]
        DIAG["Isolated OTel & Process Diagnostics"]
    end

    subgraph Surfaces["Local Presentation & Read-Only CLI"]
        WPF["TokenScope.App: Tray, Quick Look & Floating Bars"]
        WEB["Loopback ASP.NET Core Host (127.0.0.1:48271)"]
        UI["Browser Dashboard (EN / 中文 + SSE)"]
        CLI["TokenScope.Cli: Snapshot status / doctor"]
    end

    S1 --> COL
    S2 --> COL
    S3 --> COL
    S4 --> COL
    S5 --> COL

    COL --> DB1
    COL --> DB2
    COL --> DB3
    COL --> REC

    DB1 --> REC
    DB2 --> REC
    DB3 --> QUOTA
    DB1 --> QUOTA
    DB2 --> QUOTA

    S6 --> DIAG
    S7 --> DIAG

    REC --> WPF
    QUOTA --> WPF
    DIAG --> WPF

    REC --> WEB
    QUOTA --> WEB
    DIAG --> WEB
    WEB --> UI

    DB1 -. "Private snapshot only, zero writes" .-> CLI
```

Not every source is copied into a single monolithic table. For example, TokenScope can match a T3 Code turn against a native Codex or Claude response directly when projecting a view, without duplicating that turn into the provider's canonical database. See [Source collectors](source-collectors.md) for per-client discovery and parsing rules.

## Components

| Project | Responsibilities | Boundary rules |
| --- | --- | --- |
| [TokenScope.Core](../src/TokenScope.Core/) | Discovers sources, parses counters, verifies fork/subagent lineage and account ownership, persists SQLite ledgers, computes quota history and runway projections, and serves the loopback API. | Zero dependency on WPF or Windows desktop UI types. |
| [TokenScope.App](../src/TokenScope.App/) | Coordinates single-instance startup, the tray icon, native WPF **Quick Look** and floating bars, service lifetime, and browser launch. Ships [dashboard assets](../src/TokenScope.App/wwwroot/). | [App.xaml.cs](../src/TokenScope.App/App.xaml.cs) wires up storage; UI views only consume shared projections. |
| [TokenScope.Cli](../src/TokenScope.Cli/) | Routes `status` and `doctor` to Core's read-only inspection service and emits machine-readable JSON with deterministic exit codes. | Cannot mutate canonical token, quota, or conflict tables. |

Neither a translated UI label nor a display name participates in accounting. Enforced [architecture boundary tests](../tools/ci/Test-ArchitectureBoundaries.ps1) verify that UI and CLI layers stay decoupled from canonical ledger writes.

## Collection and storage

TokenScope processes local activity through a deterministic five-stage pipeline:

1. **Discover.** Resolve configured client roots (`CODEX_HOME`, `CLAUDE_CONFIG_DIR`, `T3CODE_HOME`, and standard defaults). Append-only file readers alternate full directory scans with targeted hot-file rounds via [SourceFileTiering](../src/TokenScope.Core/IO/SourceFileTiering.cs); database and cache readers pull only supported columns in read-only transactions.
2. **Identify.** Attach provider, source, session, turn or message identity, and observation timestamp. Verify parent transcript history before crediting incremental work to a Codex fork. Preserve missing fields explicitly so later observations can resolve them rather than fabricating zeros.
3. **Persist.** Store ledgers under `%LOCALAPPDATA%\TokenScope` using SQLite write-ahead logging (WAL):
   - `tokenscope.db` — main Codex ledger, rate-limit history, checkpoints, and diagnostics metadata.
   - `claude-code.db` — Anthropic Claude Code message ledger and quota signal history.
   - Separate local observation stores — per-instance Antigravity Gemini quota history.
4. **Reconcile.** [OverviewProjection](../src/TokenScope.Core/Analytics/OverviewProjection.cs) compares native provider records with T3 Code turns by provider, session, and turn identity to isolate overlap, independent work, and unresolved evidence. Quota curves remain segmented by account/instance, plan, pool, and reset window.
5. **Present.** The browser overview, four provider pages, native WPF **Quick Look**, and floating bars all read from the exact same Core projections. [Accuracy and data sources](accuracy-and-data-sources.md) defines which figures are comparable and which are mutually exclusive.

> [!IMPORTANT]
> **Backing up SQLite WAL stores:** SQLite recovers committed transactions from the `-wal` and `-shm` sidecar files after an interruption. Copying `tokenscope.db` alone while the app is running can omit recent writes. Use SQLite's online backup API or exit TokenScope from the tray first, then copy each `.db` file together with its sidecar files.

### Provider boundaries

| Provider | Local usage path | Quota and reset path | Isolation boundary |
| --- | --- | --- | --- |
| **OpenAI** · Codex | Codex JSONL events and response history with fork and subagent lineage verification | Local rate-limit snapshots and optional refresh via the installed Codex app-server | Active account, plan, and `5 h` / `7 d` window boundaries |
| **Anthropic** · Claude Code | Message, cache read, and cache creation counters keyed by native message ID | Local usage snapshots and limit notices across `5 h`, `7 d`, and model-specific pools | **Personal / Organization** account, plan, active state, and reset cycle |
| **Google** · Gemini | Antigravity per-call logs (`transcript.jsonl`) plus eligible complete T3 turns where no native steps exist | Local T3 provider cache for each configured Antigravity instance | Tracked independently per connected instance; runway estimates require one instance |
| **DeepSeek** | Supported model records in Claude Code and T3-linked OpenCode sessions, with a labeled T3 fallback | No balance or reset calculation | Classified under DeepSeek without affecting Anthropic totals |

A single client (such as T3 Code or Claude Code) can route requests to multiple providers, and a model name alone never proves which subscription or account paid for a request.

### History and projections

- **Deterministic Codex replay.** The ledger validates event keys, ordinals, and fingerprints. For forked sessions, it compares the child against trusted parent history available around the fork point and defers attribution if required parent evidence is missing. Reconstructed (`estimated`) and incomplete (`legacy_unknown`) records remain isolated from `local exact` totals.
- **Independent dashboard data paths.** The browser loads overview and provider summaries from `/api/v1/overview/bootstrap`, while heavier model/subagent breakdowns and historical queries run independently so a slow query never blocks live balances.
- **Observation time vs calculation time.** Forecasts and remaining capacity can combine different windows, and every view keeps the original source observation timestamp visible even when a UI refresh just ran.
- **Write isolation.** Derived projections may update their own read models; neither derived views nor `TokenScope.Cli` may modify canonical token or conflict tables.

## Desktop and local services

| Surface | Lifecycle, binding, and behavior |
| --- | --- |
| **Tray & native WPF** | Single-click opens pinnable **Quick Look** (<kbd>Esc</kbd> to dismiss); double-click opens the browser dashboard; right-click toggles the non-focus-stealing multi-provider quota bar or Codex performance bar, switches language, or exits. Uses static progress bar templates, compare-before-write UI updates, and `System.GC.ConserveMemory` to keep idle overhead low. |
| **Loopback web host** | ASP.NET Core serves static assets, an authenticated JSON API, and server-sent events (SSE) exclusively on `127.0.0.1`. Prefers port `48271` and automatically picks a free local port if occupied. |
| **Local OTel receiver** | Separate, optional OTLP listener for supported Codex telemetry on `127.0.0.1:4319` by default. Enabling the receiver and configuring the Codex exporter are independent steps; received events verify delivery without duplicating JSONL token totals. |

### Startup modes and local security

Normal startup opens the browser dashboard unless `startMinimized` is enabled. Pass at most one launch mode flag at a time:

| Flag | Behavior |
| --- | --- |
| `--startup` | Quiet tray launch without opening the browser window |
| `--start-view compact` | Launch directly into the native WPF **Quick Look** panel |
| `--start-view overlay` | Launch directly into the Codex performance bar |

The desktop app opens the dashboard URL with a runtime-scoped access token passed in the URL fragment, which the client consumes and strips from browser history. Reopen the dashboard from the tray after restarting TokenScope. Keep dashboard URLs, logs, exports, and database files private.

TokenScope operates no hosted backend, cloud sync, or telemetry service. Individual provider clients keep their own network behavior — in particular, triggering a quota refresh through the Codex app-server can contact OpenAI, while the Claude collector reads local records only and never signs in to Anthropic. See [Privacy](../PRIVACY.md) and [Security](../SECURITY.md).

### Language preferences

Both interfaces default to Simplified Chinese (`zh`) and persist their language settings independently while reading the same underlying data:

| Interface | Startup resolution order | How to change the saved preference |
| --- | --- | --- |
| [Browser dashboard](../src/TokenScope.App/wwwroot/i18n.js) | `?lang=en` or `?lang=zh` query override → browser local storage → Simplified Chinese | Click **EN / 中文** in the dashboard header. |
| [Windows desktop](../src/TokenScope.App/Desktop/NativeStrings.cs) | `TOKENSCOPE_UI_LANG=en` or `TOKENSCOPE_UI_LANG=zh` → `ui-language.txt` in the data directory → Simplified Chinese | Right-click the tray icon → **Language / 语言**. |

## Read-only diagnostics

Run these commands from the extracted portable directory. Each command accepts `--data-dir <directory>` to target a specific folder containing `tokenscope.db` (default: `%LOCALAPPDATA%\TokenScope`).

| Command | Scope | Behavior |
| --- | --- | --- |
| `.\TokenScope.Cli.exe status` | Main database metadata & schema compatibility | Inspects a private temporary copy (including any WAL) when available; falls back to limited header reads (`degraded`) if another process holds an active non-empty WAL. |
| `.\TokenScope.Cli.exe doctor` | Quick SQLite consistency check | Requires an idle database without an active writer; exit the desktop app and retry if busy. |
| `.\TokenScope.Cli.exe doctor --full` | Full SQLite integrity check | Runs complete page-level integrity validation on an idle snapshot. |

The [read-only inspection service](../src/TokenScope.Core/Diagnostics/ReadOnlyStatusService.cs) never modifies the original database, `-wal`, or `-shm` files. Copying into a private temporary snapshot preserves committed WAL pages after an interrupted shutdown without touching live storage. To inspect per-provider freshness and collection gaps interactively, open **Source Doctor** in the dashboard.

All CLI commands output structured JSON and return deterministic exit codes:

| Exit code | Meaning |
| --- | --- |
| `0` | Healthy |
| `1` | Degraded (e.g. active writer holds a non-empty WAL during `status`, or non-fatal consistency warning) |
| `2` | Unavailable or incompatible schema/database |
| `64` | Invalid CLI arguments |

## Further reading

[Source collectors](source-collectors.md) · [Accuracy and data sources](accuracy-and-data-sources.md) · [Contributing](../CONTRIBUTING.md) · [Signing and releases](signing-and-releases.md)
