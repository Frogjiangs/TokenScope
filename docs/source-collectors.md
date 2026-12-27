[← Back to README](../README.md) · [简体中文](../README.zh-CN.md) · [Architecture](architecture.md) · [Accuracy](accuracy-and-data-sources.md) · **Collectors** · [Releases](signing-and-releases.md)

# Source collectors

Start with the client that executed the task. One client can route calls to multiple providers, and two clients (such as T3 Code and a native CLI) can record the same turn. **TokenScope `6.7.0-beta.62`** reads local client files and databases on Windows x64 (requiring **.NET 8 Desktop Runtime (x64)** and **ASP.NET Core 8.0 Runtime (x64)**) and reconciles native identifiers before adding any figure to the overview.

## Source map

| Provider | Local usage sources | Local quota & limit sources | Primary dedup / isolation key |
| --- | --- | --- | --- |
| **OpenAI** · Codex | Codex session JSONL, archived sessions, and eligible T3 Code turns | Local rate-limit snapshots and optional refresh from the installed Codex app-server | Canonical session ID, response ordinal, parent fork fingerprint |
| **Anthropic** · Claude Code | Claude Code project transcripts across discovered profiles | Local Claude usage snapshots, provider logs, and supported limit notices | Native message ID; **Personal / Organization** account, plan & pool |
| **Google** · Gemini | Antigravity `transcript.jsonl` per-call counters and eligible T3 Code turns | Local T3 provider cache per configured Antigravity instance | Native Antigravity step presence; per-instance pool history |
| **DeepSeek** | Claude Code messages (DeepSeek models) and T3-linked OpenCode `opencode.db` sessions, plus labeled T3 fallback | Token counts only (no balance or reset data) | Native message / OpenCode session precedence; channel alias |

Usage records and quota snapshots arrive on independent schedules — if one column is missing, inspect the other. See [Accuracy and data sources](accuracy-and-data-sources.md) for overlap deduplication, fallback eligibility, and `current` vs `expired` vs `unknown` states.

## Discovery and collection

### OpenAI

- **Path discovery:** [CodexPathResolver](../src/TokenScope.Core/Configuration/CodexPathResolver.cs) resolves `CODEX_HOME` or falls back to `%USERPROFILE%\.codex`. Session indexes provide discovery and display titles.
- **Response ledger:** [CodexResponseLedgerService](../src/TokenScope.Core/Ingestion/CodexResponseLedgerService.cs) ingests per-response records into `tokenscope.db`. Because forks, restored logs, and archived copies repeat earlier events, identity and parent-history validation always run before crediting incremental tokens.
- **Rate-limit observations:** [CodexRateLimitObservationCollector](../src/TokenScope.Core/Collectors/CodexRateLimitObservationCollector.cs) tracks local quota snapshots separately from token events. Refreshing via the installed Codex app-server can contact OpenAI directly.
- **Process telemetry:** Local Windows process samples explain CPU or memory spikes during active sessions; they never establish which account paid for a token event.

### Anthropic

- **Multi-root discovery:** [ClaudeProjectRoots](../src/TokenScope.Core/ClaudeCode/ClaudeProjectRoots.cs) scans `~/.claude/projects` by default and adds roots configured via `CLAUDE_CONFIG_DIR` or supported T3 Code instance settings without hiding the default profile.
- **Transcript ledger:** [ClaudeCodeCollector](../src/TokenScope.Core/ClaudeCode/ClaudeCodeCollector.cs) tracks byte/file checkpoints and persists message counters to `claude-code.db`. Native message IDs prevent resumed sessions or replayed chunks from double-counting responses.
- **Local quota signals:** [ClaudeQuotaSignalCollector](../src/TokenScope.Core/ClaudeCode/ClaudeQuotaSignalCollector.cs) parses local usage snapshots and limit notices, using **Personal / Organization** account and plan metadata to scope each pool. Limit refusals can establish a reset deadline even without a remaining percentage. This collector never reads Claude credentials and makes no direct Anthropic API calls.

### Google

- **Per-call transcripts:** [AntigravityTranscriptLedger](../src/TokenScope.Core/T3Code/AntigravityTranscriptLedger.cs) reads `transcript.jsonl` under each supported conversation's generated logs, extracting creation time, model, input, cache reads, and output. Full transcript dumps and chunk copies repeat those calls and are intentionally skipped; native steps can appear before a T3 turn completes.
- **Local cache & observation store:** The [Antigravity cache reader](../src/TokenScope.Core/T3Code/T3CodeAnalyticsService.Antigravity.cs) resolves configured instances from T3 settings and tracks the source's check timestamp separately from TokenScope's file read time. [AntigravityObservationStore](../src/TokenScope.Core/T3Code/AntigravityObservationStore.cs) stores pool history per instance so the dashboard can show the last observation with its age and status if a read fails. [Gemini runway estimates](accuracy-and-data-sources.md#google--antigravity-and-gemini) require a single connected instance.

### DeepSeek

- **Model attribution & OpenCode reader:** [DeepSeekUsage](../src/TokenScope.Core/Analytics/DeepSeekUsage.cs) detects supported DeepSeek model IDs in Claude Code and OpenCode records. [OpenCodeUsageReader](../src/TokenScope.Core/T3Code/OpenCodeUsageReader.cs) queries `opencode.db` for sessions referenced by selected T3 turns, replacing a modified session's counters atomically.
- **Precedence & routing channels:** Native OpenCode session messages always take precedence over T3 summaries, even if some counters are incomplete. Only an absent OpenCode session falls back to a complete, verified T3 turn. Channel aliases identify local routes; missing or conflicting bindings leave the channel `unknown`.

### T3 Code across providers

- **Read-only state queries:** [T3CodeAnalyticsService](../src/TokenScope.Core/T3Code/T3CodeAnalyticsService.cs) inspects `T3CODE_HOME` (or supported default/installed profiles) and queries `userdata/statev2.sqlite` inside a read-only transaction. Settings locate configured provider instances; cached model inventories and imported threads alone do not create turns.
- **Native evidence recovery:** [T3NativeEvidenceReader](../src/TokenScope.Core/T3Code/T3NativeEvidenceReader.cs) resolves missing counters or model identifiers using the native IDs recorded on a T3 turn. It parses complete lines only, preserves explicit zeros, labels partial evidence, and keeps recovered rows inside the T3 projection without writing synthetic entries into native provider ledgers.

## Local OpenTelemetry intake

The optional Codex OpenTelemetry (OTLP) receiver listens on **`127.0.0.1:4319`** by default, separate from the authenticated loopback dashboard API (which prefers **`127.0.0.1:48271`**).

1. **Check listener state.** Open the **OTel** panel in the dashboard to inspect the receiver status and bound port (enabled by default).
2. **Configure the exporter separately.** Point the Codex OTel exporter at the matching loopback endpoint — an idle listening port generates no events on its own.
3. **Compare delivery independently.** Check the last received batch against recent Codex turns. OTel events keep their own source identity and never double-count JSONL ledger totals.
4. **Disable cleanly.** Turn off the receiver and restart TokenScope to stop listening; update the client exporter if you also want to stop retry traffic.

Default indexing omits prompt and response bodies, though metadata, paths, logs, and exports can still identify a workspace. Use synthetic records when sharing reports and never share authenticated dashboard URLs. See [Privacy](../PRIVACY.md).

## When a source looks quiet

| Symptom | First check |
| --- | --- |
| Provider shows no usage | Confirm the client wrote supported local files and that **Source Doctor** can read the profile without permission errors. |
| Usage appears, but quota is blank | Verify account/instance binding, pool scope, observation freshness, and reset deadline — usage and quota update independently. |
| Same turn appears in two source views | Check the overlap state before comparing raw source totals; the overview already deduplicates matching turns. |
| Newly created log file is missing | Wait for the next full discovery scan and check for file-lock errors or an unterminated trailing JSONL line. |
| **OTel** panel stays empty | Verify the Codex exporter destination matches the receiver port (`127.0.0.1:4319` default); OTel is independent of JSONL ingestion. |

## Contributor reference · incremental file scans

All polling readers for append-only logs share [SourceFileTiering](../src/TokenScope.Core/IO/SourceFileTiering.cs), alternating full directory enumerations with low-overhead hot-file rounds covering recently modified, unfinished, newly read, or explicitly named files. Database and cache readers maintain separate refresh schedules.

| Reader | Full scan interval | Recent-write window | Unlisted name forces full scan |
| --- | --- | --- | --- |
| Codex response ledger | `10 s` | `10 min` | No |
| Codex rate-limit observations | `30 s` | `10 min` | No |
| Codex speed monitor | `30 s` | `10 min` | No |
| Claude Code transcripts | `30 s` | `10 min` | **Yes** |
| Antigravity transcripts | `30 s` | `10 min` | No |
| Claude quota signal logs | `60 s` | `10 min` | No |

Each full-scan interval is measured from the **end** of the previous full scan, ensuring hot-file rounds still make progress on busy disks. Watchers or cross-source references can surface a file sooner; parsing and UI projection add a brief delay after discovery.

### Adding or changing a reader

1. **One instance per scan scope.** Create a dedicated `SourceFileTiering` instance per root scope and inject a monotonic clock for deterministic tests. When `ColdFileTiering` is disabled, run full scans every round (enable tiering at desktop startup; keep full scans for test fixtures).
2. **Choose the round via `Begin`.** Initial discovery, elapsed full-scan interval, clock rollback, failed rounds, or incomplete full scans automatically require a full listing. Call `Name(path)` for file-watcher events and cross-source references; set `unlistedNameForcesFull` when the reader depends on directory-enumerated casing.
3. **Share one per-file parser.** Hot rounds process `HotFiles` without enumerating directories and retain the previous file list and counts. Any failure may lower coverage immediately, while only a completed full round restores full-coverage status.
4. **Track active writes accurately.** Call `MarkRead(path)` whenever new bytes arrive, even if the writer has not yet flushed file modification times. Finish every full round with `CompleteFull`, passing monotonic start/end timestamps, UTC time, observed files, modification times, and unfinished entries.
5. **Escalate errors explicitly.** Call `RequireFull()` or `Fail()` on listing/read errors, unexpected exceptions, or vanished active files. Retain the prior file entry until a full listing confirms removal. When an upstream source changes, call `Name(path)` on referenced files or request a full round.

Test coverage must exercise disabled tiering, initial discovery, hot and cold appends, named and unlisted paths, failed reads/listings, interrupted rounds, and clock rollback — asserting exact counter parity against a full scan over identical inputs.

---

[Architecture](architecture.md) · [Accuracy and data sources](accuracy-and-data-sources.md) · [Contributing](../CONTRIBUTING.md) · [Signing and releases](signing-and-releases.md)
