# Architecture

TokenScope is a Windows-first hybrid application: native Windows surfaces provide the always-available experience, while the complete analytical dashboard is rendered in the user's system browser from a loopback-only local host.

It does not inject into or modify the Codex app. Other coding harnesses are read from their local session files and read-only databases; TokenScope does not patch them or silently rewrite their configuration. Optional telemetry setup is presented as user-copied snippets.

## System overview

```mermaid
flowchart LR
    J["Codex local session files<br/>and session index"] --> C["Collector and parsers"]
    LH["Other local harness<br/>sessions, transcripts, read-only SQLite"] --> HC["Probe-first harness collectors<br/>and WSL local resolver"]
    O["Optional OTLP GenAI receiver<br/>127.0.0.1:4319"] --> I["Telemetry ingestion<br/>and multi-schema OTLP normalizer"]
    Q["Supported local Codex<br/>quota source"] --> QC["Quota collector"]
    P["Windows process data"] --> PM["Process monitor"]

    C --> N["Canonical identity,<br/>deduplication, and provenance"]
    I --> N
    N --> DB[("Local SQLite store")]
    HC --> HD["Cross-harness authority tiers,<br/>deduplication, and attribution"]
    I --> HD
    N --> HD
    HD --> DB
    QC --> DB
    PM --> R["Shared read models"]
    DB --> R

    R --> W["Native WPF tray,<br/>compact window, overlay"]
    R --> H["Loopback dashboard host<br/>authenticated local API/SSE"]
    H --> B["System browser<br/>full dashboard"]
```

## Repository layers

### `TokenScope.Core`

The shared data and service layer owns:

- Codex source discovery and incremental collection.
- JSONL, session-index, quota, and optional OpenTelemetry parsing.
- Canonical session identity and root/subagent lineage.
- Exact accounting, conservative estimates, and legacy provenance.
- SQLite persistence, migrations, query models, and retention.
- Token-flow, runway, report, and Source Doctor services.
- Multi-harness discovery, authority tiers, deduplication, attribution, and sidecar persistence.
- The loopback ASP.NET Core host used by the full dashboard.

Accounting semantics belong here. A UI must not recalculate or silently reinterpret token totals.

### `TokenScope.Core.Harnesses`

The harness layer is part of `TokenScope.Core` and owns:

- **Contracts** (`HarnessContracts.cs`): normalized harness ids, billing provider ids, billing modes, authority tiers (`T1`–`T4`), token breakdowns, and event, registry, and checkpoint records.
- **Persistence** (`HarnessUsageStore`): the additive v12-compatible sidecar tables `harness_registry`, `harness_usage_events`, and `harness_checkpoints` in `tokenscope.db`. It never changes `PRAGMA user_version` or any existing v12 table, index, or trigger, and it verifies the exact conservation sum when projecting overview totals.
- **Deduplication** (`CrossHarnessDeduplicator`): deterministic L1/L2/L3 fingerprints, active Tier-1 gating for OTLP, trace leaf-LLM precedence, wrapper attribution, and subagent/fork lineage inheritance.
- **Discovery and collectors**: `HarnessDiscoveryService` (probe-first scheduling, 3-second initial delay, 30-second coalesced checkpoint flush), `IHarnessCollector`, `WslLocalHomeResolver` (registry-only local WSL2 discovery and strict UNC allowlisting), and the local collectors under `Collectors/` (`OpenCodeStandaloneCollector`, `GeminiCliCollector`, `ClineRooCollector`, `CursorUsageCollector`, `AiderHistoryCollector`, `ContinueCollector`, `GooseCollector`, `ProbeOnlyHarnessCollector`).
- **Registry and Source Doctor mapping** (`HarnessRegistryDefaults`): descriptor catalog, dedup role derivation, and optional source classification for `harness:*` and `otel:*`. Optional harness failures never degrade `CoreState`.

The OpenTelemetry layer in `TokenScope.Core.OpenTelemetry` keeps the existing Codex receiver contract and adds a multi-schema normalizer (`codex_otel`, `genai_semconv`, `claude_otel`, `gemini_otel`) plus a read-only configuration snippet gallery (`OtelConfigSnippetGallery`). Shell projection and native read models expose harness totals only after deduplication and attribution.

### `TokenScope.App`

The Windows application owns:

- Single-instance startup and application lifetime.
- System tray commands.
- Native WPF compact and overlay windows.
- Opening the complete dashboard in the system browser.
- Starting and stopping local services according to application state.

The native surfaces use shared core state. The browser dashboard uses the same core read models through the authenticated local API.

`App.xaml.cs` is the permitted desktop composition root for `TokenScope.Core.Storage`. Other UI sources must not reference Core storage, and no UI source may reference `TokenScope.Core.Accounting`, `Microsoft.Data.Sqlite`, or embed SQLite statements.

### `TokenScope.Cli`

The command-line project supports explicit non-graphical workflows built on the same core. It must not create an alternative accounting implementation.

The CLI may invoke canonical Core services and perform explicitly read-only maintenance diagnostics, but it must not define accounting helpers/types or write canonical ledger tables itself.

### Machine-checked dependency boundaries

`tools/ci/Test-ArchitectureBoundaries.ps1` is a source-level release guard. It checks that Core remains independent of desktop UI, confines App-to-Storage composition to `App.xaml.cs`, rejects UI accounting/SQLite implementation references, rejects direct canonical-ledger writes from CLI, and rejects canonical-ledger writes from `TelemetryRepository.DerivedReadModels.cs`. Derived read models may write only their own state/projection tables; they must never write `token_samples` or `logical_token_conflicts`.

### `tests`

The specification projects are executable, synthetic-data harnesses grouped by core behavior, usage, analytics, history, OpenTelemetry, and reliability.

## Runtime data flow

1. Source discovery locates supported Codex files under `CODEX_HOME` or the user's `.codex` directory.
2. Parsers normalize supported records without treating unknown fields as trusted facts.
3. Canonical identity, logical event keys, ordinals, and fingerprints prevent cumulative snapshots and copied fork history from being counted repeatedly.
4. Accepted rows are stored in the local SQLite database with provenance.
5. Read models expose exact and estimated layers separately.
6. Native windows and the browser dashboard display the same semantic results, with different information density.

Local harness collectors follow the same flow but write only to the harness sidecar tables; they never create a second provider ledger. Optional OTLP events enter through `127.0.0.1:4319`, pass the metadata whitelist, and then join the authority-tier and deduplication rules shared with native harness records.

Display titles and project labels are not accounting keys. Renaming or normalizing a visible label must not merge unrelated token events.

### Fork ancestry in history replay

A fork child is replayed against fingerprints of the parent pages that existed when it was forked: a parent page whose first record is more than five minutes after the child's `session_meta` is ignored, because the child cannot have copied any of it. Every remaining parent page must be a trusted complete replay, or a trusted prefix whose next unreplayed token record is later than the fork plus that margin. If no parent page predates the fork, the child is deferred as `fork_parent_unavailable`. A targeted-root deferral only guards a source that a parentless root session still names; once a newer page takes over the session, the page is released to ordinary replay, whose ledger-ordinal keys merge with rows the collector already stored.

## Local endpoints

| Endpoint | Default | Binding | Purpose |
| --- | --- | --- | --- |
| OTLP GenAI receiver | `4319` | `127.0.0.1` | Optional OTLP/HTTP JSON intake on `POST /v1/logs`, `POST /v1/traces`, and `POST /v1/metrics` for Codex and other harnesses |
| Full dashboard | Prefers `48271`, otherwise dynamic | `127.0.0.1` | Local HTML, API, and event stream |
| Harness API (dashboard host) | Same as dashboard host | `127.0.0.1` | Harness paths `/api/v1/harnesses/overview`, `/api/v1/harnesses/sources`, `POST /api/v1/harnesses/rescan` (triggers one rate-limited, single-flight discovery and incremental sync refresh via `HarnessDiscoveryService.RefreshAsync(forceProbe: true)`; strictly read-only against third-party configurations and external sources; never-seen `not_installed`/`disabled` slots perform zero registry writes, previously visible slots transitioning to `not_installed`/`disabled` skip usage collection and persist one retirement/disabled registry update, installed slots write local sidecar events/checkpoints/registry only on change, and read-only dashboard endpoints on a cold database without sidecar tables open `ReadOnly` with `PRAGMA query_only=ON`, create zero tables, and return empty conserved responses until discovery or ingestion writes sidecar tables), and `/api/v1/otel/snippets` |

The dashboard port is not a stable public API. The native application generates the current URL with a runtime access token and opens it for the user. API requests without that token are rejected.

The default `/api/v1/overview/bootstrap` response and its five `inputRevisions` keys are unchanged. Only a request carrying an exact single-value `X-TokenScope-Harnesses: 1` header receives the lightweight `harnessSummary`, which aligns to the bootstrap snapshot's `asOf` timestamp over `[from, asOf)` and computes `todayByHarness`, `todayExactTokens`, and `isExactConserved` over the same visible harness set. The complete harness breakdown, source status, and OTLP setup snippets are served by the separate harness API paths above and still require the dashboard token. The harness paths never expose plaintext user paths, raw locator hashes, raw metadata JSON, or free-text error strings: built-in harnesses always return canonical catalog display names, path-bearing dynamic `otlp:*` or custom harness IDs are projected consistently across all endpoints to stable anonymous public IDs (`otlp:redacted-<8-hex>` / `redacted-<8-hex>`) while preserving safe slugs such as `otlp:my_agent`, `errorCode` allows only controlled machine error codes (collapsing unknown values to `unavailable`), and on `wsl` slots `wslDistro` exposes only the local WSL distribution name, never the Linux username or home path.

The OTLP receiver is separate from the dashboard host. It remains bound to `IPAddress.Loopback` only, requires the existing fixed-time receiver secret (`Authorization: Bearer` or the equivalent `X-TokenScope-Token` header), and accepts only `Host: 127.0.0.1:<port>` or `Host: localhost:<port>` (case-insensitive); any other Host or combined `Content-Length` plus `Transfer-Encoding` is rejected. Supported transport is OTLP/HTTP JSON with bounded `Transfer-Encoding: chunked` and `Content-Encoding: gzip`: the gzip wire body is capped at 2 MiB and its decompressed body at 8 MiB (identity requests default to a 1 MiB limit), and oversized bodies return `413`. `application/x-protobuf` is rejected with `415` and Source Doctor points the user to `OTEL_EXPORTER_OTLP_PROTOCOL=http/json`.

Four schema families are normalized behind the single port: `codex_otel` (existing Codex events, kept compatible), `genai_semconv` (OpenTelemetry GenAI spans, logs, and `genai.client.token.usage` metrics), `claude_otel` (`claude_code.api_request`), and `gemini_otel` (`gemini_cli.api_response`). Resource attributes such as `harness.name`, `tokenscope.harness`, and `service.name` identify the harness; an unknown service maps to `otlp:<service-name>`. A strict metadata whitelist keeps token counters, timing, model, provider, and identity attributes; prompt, completion, message bodies, tool arguments/results, and user identifiers are discarded before caching or storage.

Users must explicitly configure each harness to send supported telemetry. TokenScope presents copyable configuration snippets (`/api/v1/otel/snippets`) and must not silently rewrite Codex or third-party harness configuration.

## Harness sidecar schema (v12-compatible)

The three core harness tables in `tokenscope.db` hold registrations, usage and checkpoints. The receiver and native writer also share `otlp_usage_signals` and `otlp_gemini_logs` so a later write from either source can reconcile earlier exports in the same transaction. The receiver records trace ancestry in `otlp_span_edges`.

| Table | Contents | Notable constraints |
| --- | --- | --- |
| `harness_registry` | One row per `(harness_id, instance_slot)`: display name, source tier, discovery kind, install state, platform environment, optional WSL distro, SHA-256 root locator hash, last probe/activity times, last error code, non-PII metadata JSON | Primary key `(harness_id, instance_slot) WITHOUT ROWID`; no plaintext user paths; partial indexes for visible rows and active Tier-1 platforms |
| `harness_usage_events` | Deduplicated cross-harness usage rows: outer and inner harness ids, source tier, billing provider and mode, optional quota pool reference, session/lineage/trace/span ids, token breakdown, cost, exactness, dedup level and fingerprint, supersede state and pointer, platform, locator hash, source position | Primary key `event_key WITHOUT ROWID`; partial active indexes by time (`ix_hue_active_time`) and billing provider (`ix_hue_provider_time`), plus non-partial composite index `ix_hue_session_time(harness_id, session_id, observed_at)` and dedup/lineage indexes; exact conservation is verified when projecting sidecar totals |
| `harness_checkpoints` | Incremental position per `(harness_id, source_path)`: byte offset, file length, last write time, file identity, cursor token (`seq`, `rowid`, or JSON baseline), records seen, completed flag | Primary key `(harness_id, source_path COLLATE NOCASE) WITHOUT ROWID`; 30-second coalesced flush; empty rounds perform zero writes |

`PRAGMA user_version` remains `12`. The three harness sidecar tables and their indexes are created idempotently with `CREATE TABLE/INDEX IF NOT EXISTS`, while existing `otel_events` receives only nullable additive columns via idempotent `ALTER TABLE otel_events ADD COLUMN` guards (`signal_kind`, `schema_family`, `harness_id`, `billing_provider_id`, `service_name`, `service_version`, `response_id`, `trace_id`, `span_id`, `parent_span_id`, `agent_name`, `operation_name`, `cost_usd`, `dedup_fingerprint`, `superseded_by_key`) plus `CREATE INDEX IF NOT EXISTS ix_otel_events_harness_time`. No existing column, primary key, trigger, or query path in `token_samples`, `sessions`, `logical_token_conflicts`, `codex_response_ledger`, `cc_messages`, or `ag_quota_observation` is changed. A build that only knows schema version 12 therefore continues to open and write the same database; it simply ignores the sidecar tables and nullable `otel_events` columns. Harness events are never written into provider-native ledgers such as `claude-code.db` or the Codex response ledger.

## Resource lifecycle

- Tray, compact, and overlay experiences do not require a remote service.
- The full dashboard host is started for the browser experience and releases cached analytical read models after inactivity.
- Event streams and active requests prevent premature cache release.
- Collection refresh rates differ between active, idle, and hidden states.

Caching may delay recomputation, but it must not change accounting provenance or promote estimated data.

## Trust boundaries

TokenScope assumes the current Windows user is trusted. Loopback binding and a runtime dashboard token reduce accidental exposure but do not isolate TokenScope from another malicious process running as that same user.

The Public Beta architecture intentionally excludes:

- Codex renderer modification or code injection.
- Remote accounts, remote sync, or a hosted dashboard.
- Browser-cookie or credential extraction.
- LAN access.

Adding any of these would change the security, privacy, and product architecture and requires an explicit design decision.

## Anthropic: native records and account scope

`TokenScope.Core.ClaudeCode` follows Claude Code transcripts under `~/.claude/projects` (or each directory in `CLAUDE_CONFIG_DIR`). It is deliberately separate from the Codex accounting path:

- Data lives in its own `claude-code.db`; the Codex ledger, quality epochs and repair tooling are untouched.
- Rows are keyed by the identities Claude Code writes (API message id, prompt uuid, transcript path plus byte offset), so replay after downtime, truncation or a resumed session converges to the same totals.
- The ledger stores counters and metadata. It excludes prompt and response text. A short usage-limit notice records a refusal and can establish the reset time.
- A versioned first-party price card gives the API-equivalent cost of recorded usage. Subscription charges may differ. The dashboard compares cost with a configured USD budget and keeps manual readings with their timestamps.
- Claude quota data comes from local observations. The collector reads no credentials and makes no requests to Anthropic. The overview and `claude.capacity.v1` match observations to the verified account, organization and plan. A current percentage requires a fresh, active pool with a future reset. The 24-hour and 48-hour ledgers remain available independently of the balance.

## OpenAI usage and capacity

The usage card of the OpenAI page reads its counts (today, yesterday, 7 and 30 days, all time, 48 hours) from `views.openai.usage` of `/api/v1/overview/bootstrap`, the packet the overview is drawn from. The exact count is the number; an estimate is written beside it and never added. The browser requests `/api/v1/usage/summary` independently of the forecast for the per-model ledger of the last 24 hours and the local-day subagent subtotal, which cover the entire machine. The subagent activity view can request the same local day up to the displayed endpoint, then reconcile the subtotal with response-level parent and model evidence.

`QuotaForecastV2Service` computes a shared snapshot for the model forecast, runway and capacity adapters. New committed inputs invalidate that snapshot. The usage-capacity estimate uses the longest eligible cycle, while the selected window for the model forecast and runway is the latest observed eligible reading (primary on a tie) and may be shorter. Each displays the time of its own meter, separate from the time of calculation.

`QuotaModelProjection.Ledger` groups actual usage by model and prices each call at its event time. It reports tokens and plan units per hour. `CodexCapacityMeter` measures plan units per percentage point from paired calls and official changes. It uses that scale and the standard tariff to bound token capacity for the whole window and the remaining share.

The optional composition estimate uses each model’s latest eligible completed window for the same account and plan. `OverviewHeroEstimates` also fits separate model rates using paired calls within reset windows. A saved quote can be reused only for its matching account, plan and open window. A new window requires its own verified evidence before the overview can reuse a model amount.

See [Accuracy and data sources](accuracy-and-data-sources.md#quota-is-not-a-token-total) for clock and coverage rules.
