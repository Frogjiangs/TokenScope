# Accuracy and Data Sources

TokenScope is designed to make uncertainty visible. Its numbers come from several local sources with different semantics, availability, and update schedules. No single label should imply more authority than its source supports.

## The three accounting states

### `local exact`

`local exact` means a value is reproducible from the local Codex records currently available to TokenScope under its versioned accounting contract.

An event is eligible for the exact ledger only when TokenScope can establish all required evidence, including:

- a canonical source/session identity;
- a non-baseline event;
- stable raw and logical event keys;
- a valid event ordinal and semantic fingerprint;
- non-negative token deltas;
- `LocalExact` provenance.

The collector uses identity, event keys, ordinals, fingerprints, and deltas to avoid:

- recounting cumulative token snapshots as independent totals;
- counting copied ancestor history again in a fork or subagent;
- merging unrelated sessions merely because their titles or paths look similar;
- treating a partially read or changed source generation as complete.

“Exact” is local and contractual. It does **not** mean OpenAI billing exactness, and it does not guarantee parity with the Codex profile “Token activity” page.

### `estimated`

`estimated` is a separate, conservative reconstruction used when an aggregate can be supported but exact event-level timing or provenance cannot.

Examples include historical intervals for which an aggregate total is available but the original fine-grained events are not. An estimate may distribute a known non-negative total deterministically across eligible time buckets. This preserves the estimated aggregate, not the original per-minute shape.

Estimated rows:

- remain identifiable as estimates;
- never overwrite or backfill the exact ledger;
- are shown separately by default;
- may be included only in an explicitly labeled inclusive view.

### `legacy_unknown`

`legacy_unknown` retains historical values whose original provenance no longer supports either an exact claim or a defensible current reconstruction.

These values remain available for audit and migration diagnostics, but they are excluded from exact totals. A later release must not relabel them as exact unless new source evidence independently satisfies the current contract.

## Source families

| Source | Typical data | Authority and limitations |
| --- | --- | --- |
| Codex session JSONL | Token events, timestamps, session metadata, tool and model context | Primary local event source; coverage depends on retained files and supported schemas |
| Codex session index | Titles and discoverability metadata | Useful for display identity; not a token-accounting authority |
| Optional Codex OTel | Supported live telemetry | Near-real-time auxiliary source; configuration, delivery, and schema may vary |
| Local harness session logs | Gemini CLI JSON snapshots and JSONL logs, Cline / Roo Code task messages, Continue JSONL | Tiered local sources: T1 for Gemini CLI response records (`partial` on reported total mismatch; skips when timestamp or both input/output are absent, defaulting a single missing side to `0`), T3 for Cline / Roo Code (`partial` when cache splits are absent) and Continue (requires `timestamp`, `promptTokens`, and `completionTokens`, emitting `exact` without requiring cache splits) |
| Local harness read-only SQLite | OpenCode finalized responses, Cursor bubble usage, Goose session totals | T1 for OpenCode; T3 for Cursor and Goose; read-only and schema-gated; an unsupported schema is reported, never guessed as zero |
| Aider history markdown | Session summary lines and cost | Tier 4 estimated reconstruction only; never enters exact totals |
| Multi-harness OTLP GenAI | GenAI spans, logs, and metrics accepted on loopback `4319` | Tier 2 auxiliary or fallback source; corroborates native T1 when present and yields to it |
| Supported local quota surface | Window utilization and reset times | Quota source when available; separate from local token accounting and subject to Codex compatibility |
| Windows process information | CPU, memory, and process relationships | Runtime observation only; does not establish token ownership by itself |
| TokenScope SQLite database | Normalized rows, checkpoints, aggregates, and provenance | Derived local store; accuracy cannot exceed the accepted source evidence |

## Quota is not a token total

Quota utilization and local token activity answer different questions.

- Token totals describe activity observed in supported local records.
- A quota reading describes one provider window at the last observation. A new calculation can still use an old reading.
- Provider-side routing, caching, weighting, limits, delayed reporting, or account policies may prevent a simple conversion between them.

TokenScope must show the quota source, last successful refresh, and stale/error state. It must not calculate an “official” quota percentage from local token totals or claim a billing price without a versioned source.

### Reading the OpenAI model table

The 60-minute and 24-hour rates include idle time. Each interval ends at the snapshot time. Responses at the start are excluded and those at the end are included. Calls made after the plan reaches its limit stay in the token ledger but add no plan units before reset. An unknown tier or price leaves the token count visible and the cost incomplete.

The official rate is the change between the first and last readings of the same window, divided by the elapsed hours. Conflicting values at either endpoint leave the rate blank. An hour with 300 measured plan units still counts as 300 units per hour. Inferring a percentage requires a separate measurement of the pool.

For a supported Codex plan, TokenScope pairs changes in official usage with calls from the same account and window. If a primary window has little measured activity, a completed previous window can supply the scale. Both windows must match the account, plan, limit and duration. The display identifies which windows contributed. A conversion that depends on an unconfirmed settlement is marked conditional.

Each model row shows an alternative use of the shared balance. Adding the rows would count the same balance several times. The ranges reflect rounding of the official percentage and standard prices for input, cached input and output. A single step can give only a lower bound. Historical token mix and fitted per-model amounts are estimates. A fresh, confirmed 100% used means zero remaining, even when a full-window estimate is unavailable.

The current conversion requires a fresh reading with a known reset still in the future. A conflict or a drop below an earlier reading in the same window suspends it. Paid balances, unsettled calls and post-limit usage are reported separately. The dashboard does not predict a personal exhaustion time.

### Usage report credit estimates

The usage report and CSV export price each response at its UTC observation time, before grouping. The amount is a personal paid-credit equivalent using the recorded execution model and speed tier, not a balance deduction or a percentage of a subscription. Input includes cache hits, and reasoning tokens are part of output. An October single-rate record can use its published base price when the historical card applies and no alternate paid rate is available. An unrecognized model, uncovered date or unresolved multi-rate tier contributes to unpriced tokens, not a zero charge.

The credit source names the rates actually used, with + between versions, -replay for a historical proxy and _partial for incomplete price coverage. Only rows with a price contribute to the estimated amount. A later export does not reprice old usage at today's rates.

## OpenTelemetry and JSONL

Optional OpenTelemetry data and local JSONL token events are stored with separate provenance. TokenScope may correlate them for diagnostics, but it must not add two representations of the same activity into one exact total.

The default OTel receiver is `127.0.0.1:4319`. It accepts OTLP/HTTP JSON on `POST /v1/logs`, `POST /v1/traces`, and `POST /v1/metrics` behind the fixed local receiver secret, with bounded chunked and gzip bodies and a loopback-only Host allowlist. Four schema families are recognized: `codex_otel`, `genai_semconv`, `claude_otel`, and `gemini_otel`. Only whitelisted metadata and token counters are retained; prompt, completion, tool content, and user identifiers are discarded before storage. A cleanly accepted batch proves local receiver delivery, not end-to-end completeness for every harness action.

## Multi-Harness Authority Tiers & Conservation

A harness and a billing provider are different things. A harness is the tool that drives a model run; a billing provider is who charges for it or meters its quota. The same model can be driven by T3 Code, Codex CLI, Claude Code, OpenCode, Cursor, or a custom agent, and the same harness can call several providers. Every multi-harness usage event records `billing_provider_id`, `billing_mode`, `harness_id`, an optional `inner_harness_id`, and `harness_source_tier` as separate fields.

For example, a Claude model executed through Antigravity is attributed to the channel that bills or meters it and to the harness that drove it, not to Anthropic by model name alone. A DeepSeek model called from Claude Code through a compatible endpoint is DeepSeek and `api_metered`, not Anthropic subscription usage. Cline through OpenRouter is OpenRouter and `api_metered`. AWS Bedrock through a custom OTLP agent is `aws_bedrock` with an `otlp:<service-name>` harness id. The execution model stays visible separately.

### Authority tiers (T1–T4)

| Tier | Name | Representative sources | When it counts toward exact totals |
| --- | --- | --- | --- |
| **T1** (`10`) | Native response ledger | Codex response ledger, Claude Code `cc_messages`, Antigravity transcripts, OpenCode finalized responses (`opencode.db`), Gemini CLI `session-*.json` and `session-*.jsonl` | Primary source whenever its own exact contract is satisfied. A wrapper may attribute it to an outer harness without taking over the numbers. |
| **T2** (`20`) | Verified OTLP GenAI | Whitelisted GenAI spans, logs, and metrics accepted at `127.0.0.1:4319` (`genai_semconv`, `claude_otel`, `gemini_otel`; Codex events keep their existing path) | Only when the same harness and platform have no active T1 coverage, or that T1 coverage is missing or unreadable. Otherwise marked `corroboration_only`. |
| **T3** (`30`) | Wrapper harness turn | T3 Code provider-turn projection, Cursor `state.vscdb`, Cline / Roo Code task messages, Continue JSONL, Goose session totals | Standalone wrappers with no underlying T1 ledger. A wrapper turn matching a T1 row by fingerprint is superseded for totals and used only for attribution. |
| **T4** (`40`) | Fallback estimate | Aider `.aider.chat.history.md` summary lines and other coarsely reported history | Estimated layer only. Never added to exact totals; yields to any higher tier covering the same activity. |

Authority follows the numeric order: 10 is stronger than 20, which is stronger than 30, which is stronger than 40. Equal-tier records with the same response fingerprint never add: equal counts are marked `duplicate`; conflicting counts keep one deterministic winner and record the conflict. For harnesses beyond Codex, `exact` follows the same principle as `local exact`, with explicit per-source rules for partial or missing sub-counters:

- `ClineRooCollector` marks rows `partial` when the cache breakdown is absent.
- `ContinueCollector` requires valid `timestamp`, `promptTokens`, and `completionTokens` (skipping lines missing any of them) and emits `exact` rows without requiring a cache breakdown.
- `GeminiCliCollector` skips messages when `timestamp` is missing or **both** `input` and `output` are missing; when only one of `input` or `output` is absent, the missing side defaults to `0`. It marks rows `partial` only when a reported `total` disagrees with the summed parts; omitting `total` still allows an `exact` row.
- `UniversalOtlpNormalizer` follows signal-specific rules: for **spans and logs**, `claude_otel`, `gemini_otel`, and `genai_semconv` rows are marked `partial` when core input or output tokens are missing, while optional absent cache-read, cache-write, or reasoning attributes default to `0` when both core input and output are present (for `gemini_otel`, a conflicting `total_token_count` drops the event rather than accepting it). For **metrics** (`OtelSignalKind.Metrics` carrying `gen_ai.token.type` of `"input"` or `"output"`), a valid single-direction datapoint is accepted as `exact` for that single direction (with the opposite direction at `0`), rather than applying span/log missing-side rules; unknown token types or invalid counts are skipped, and cumulative snapshots are retained as evidence rather than added as deltas.
- `OpenCodeStandaloneCollector` skips rows where all five token columns are null; on finalized messages with at least one populated token column, remaining null sub-columns normalize to `0` under the finalized-message schema (`exact`).
- An unknown external schema is always reported as `unsupported_schema` rather than guessed as zero.

### Deterministic deduplication (L1–L3)

Cross-harness deduplication uses deterministic fingerprints rather than a fuzzy time-window merge; a loose window (for example ±60 seconds) would wrongly merge concurrent subagents.

1. **L1 `fp_resp` — upstream response identity.** `SHA256("resp:v1|" + billing_provider_id + "|" + lower(trim(response_id)))`. The response id comes from OpenAI `response_id` or `chatcmpl-...`, Anthropic `message.id` or `requestId`, Gemini `responseId`, or OTLP `gen_ai.response.id`. Any two sources—native ledgers, wrapper projections, or OTLP—that produce the same `fp_resp` keep a single winner ordered by `(harness_source_tier ascending, exactness rank ascending, content fingerprint ascending)`; the others become `superseded_by_higher_tier` or `duplicate`.
2. **L2 `fp_turn` — wrapper session/turn anchor.** `SHA256("turn:v1|" + inner_harness_id + "|" + canonical_session_id + "|" + native_turn_or_uuid)`. This generalizes the T3 ↔ Codex, T3 ↔ Claude Code, T3 ↔ Antigravity, and T3 ↔ OpenCode anchors to any wrapper that records the inner harness plus native session/turn or record id. A wrapper claim cannot add to the native row it anchors to.
3. **L3 `fp_tuple` — OTLP/local same-run isolation.** `SHA256("tuple:v1|" + harness_id + "|" + session_id + "|" + model_normalized + "|" + floor(observed_at_epoch_seconds / 5) + "|" + input_tokens + "|" + cached_input_tokens + "|" + cache_write_total + "|" + output_tokens)`. This covers exporters such as Claude Code OTel that omit a message id. Matching requires the same session, model, exact 4-token tuple, and the same 5-second bucket; it is never an approximate match.

Gemini uses the snapshot’s top-level `sessionId` or the JSONL header’s `sessionId` for coverage, falling back to the file stem when missing or blank. The event key always uses the stem. JSONL revisions with the same message ID update a single usage event. An unterminated line waits for its newline. Lines over 4 MiB are skipped and may contain uncounted usage. Within one Gemini CLI service, session and model, the two named completion logs can pair once within 5 ms when their prompt and output counts agree after accounting for thoughts. Conflicting event timestamps, trace IDs, span IDs or response IDs prevent pairing. The API log supplies the detailed usage and the operation details preserve the response identity. Either log can count alone.

For directional OTLP deltas with a response ID, the store checks the final counted owner for that provider and response before committing. An exact owner can cover input and output independently. If an input-only native row takes over a complete span, the output delta resumes counting in the same transaction.

Two gating rules protect totals:

- **Active T1 platform gate.** When a harness's local T1 collector is active and complete on a platform, T2 OTLP from the same harness and explicit platform is stored as `corroboration_only`. Because loopback OTLP (`otlp_loopback`) cannot distinguish Windows from WSL by transport alone, live discovery gates `otlp_loopback` events only when they match recently collected local T1 session or upstream response evidence for that harness; active T1 on one platform (such as WSL) therefore does not suppress or overwrite fallback usage from another uncovered platform (such as Windows), including late arrivals and replays. Corroboration-only rows remain available for latency, error, and tool diagnostics but do not enter totals. T2 may be `active` when no local T1 covers it (for example a container, remote machine, unmounted WSL distribution, or absent/empty directory); if T1 records later arrive and match by `fp_resp`, `fp_turn`, or `fp_tuple`, the T2 row is updated to `superseded_by_higher_tier`. OTLP never becomes a second exact total.
- **Trace leaf-LLM-first.** Inside one OTLP trace, when a parent `invoke_agent`, `create_agent`, `execute_tool`, or `chain` span has a descendant leaf LLM span (`chat`, `text_completion`, `generate_content`, or `embeddings`) with usage, the parent rollup is superseded and only the leaf call counts. This prevents the common agent-framework double count of parent and child spans.

### Conservation axiom and coverage scope

For any half-open time window `W = [fromUtc, toUtc)` over the deduplicated harness sidecar dataset (`harness_usage_events`):

`Σ (By Harness exact tokens) == Global sidecar deduplicated exact tokens == Σ (By Billing Provider exact tokens)`

Conservation is enforced at two layers: `HarnessUsageStore.GetUsageOverviewAsync` verifies `Σ (By Harness exact) == Global exact == Σ (By Billing Provider exact)` internally and throws `InvalidOperationException` if its own store aggregation violates the invariant; after receiving a snapshot, the HTTP API independently re-verifies the exact sums when projecting `/api/v1/harnesses/overview` (and `bootstrap.harnessSummary`), returning `isExactConserved: false` rather than silently adjusting numbers if that post-snapshot API check fails or the snapshot itself reports `IsExactConserved = false`. `partial` and `estimated` totals are reported beside the exact total and are excluded from this exact conservation sum. Likewise, `bootstrap.harnessSummary` aligns to the bootstrap snapshot's `asOf` timestamp over `[from, asOf)` and computes `todayByHarness`, `todayExactTokens`, and `isExactConserved` over the exact same visible harness set (`Σ todayByHarness == todayExactTokens`).

**Sidecar scope vs classic provider ledgers.** `harness_usage_events` is an independent sidecar coverage scope containing events ingested by local harness collectors, multi-harness OTLP GenAI intake, and any explicitly projected native records. Classic provider overview views (`/api/v1/overview/bootstrap` `views.*`) project directly from the native Codex (`token_samples`), Claude Code (`cc_messages`), T3 turn, and Antigravity ledgers. Until native provider ledgers are projected into the same deduplicated dataset, internal sidecar conservation guarantees exact equality between the sidecar's own "By Harness" and "By Billing Provider" axes, **not** automatic numeric equality with the classic provider overview. The two ledgers must never be naively added together; cross-view parity when switching between "By Provider" and "By Harness" applies only when both views project the same time window and deduplicated dataset.

In `/api/v1/harnesses/overview`, `byHarness` and `today.byHarness` each report the strongest `harness_source_tier` (lowest number) among the deduplicated `active` events counted in their own window. This `sourceTier` follows the event when a nested run is attributed to its outer harness, so the run counts once. Current registry status does not change the tier. T4 estimates alone report `40`, and `catalogSourceTier` always reports the static catalog default. For older snapshots without event tiers, `sourceTier` falls back to the catalog default, with two exceptions. Estimate-only usage reports `40`, and exact or partial usage on a T4-default harness reports `20` because T4 only produces estimates.

Token columns follow one convention across harnesses: `input` is fresh input excluding cached and cache-write tokens, `output` already includes reasoning output, and total = fresh input + cached input + cache write (5m/1h) + output. Reasoning is a breakdown of output and is never added a second time.

### Accounting owner vs attribution overlay

Token numbers and harness attribution are deliberately decoupled:

- **Accounting owner.** The highest-authority active row owns the numeric contribution (for example a T1 Codex ledger row or a Claude `cc_messages` row). This preserves subagent, compaction, and multi-turn coverage without double counting.
- **Attribution overlay.** Each counted row gets one `effective_harness_id` in this order: (1) an explicit wrapper anchor (a T3 session/turn/record anchor or a T3-managed instance directory) assigns the outer harness and records `inner_harness_id` for the nested driver; (2) otherwise the native record's declared originator or entrypoint decides (`codex_desktop`, `codex_ide`, `claude_desktop`, `claude_code`); (3) otherwise the native harness itself; (4) for a standalone harness with no T1 ledger (Cursor, Cline / Roo Code, Continue, Goose, or an OTLP-only agent), its own T3 or T2 row is both the accounting owner and the attribution target.
- **Lineage inheritance.** Subagents and forks inherit the effective harness of their parent or root session (`parent_session_id`, `root_session_id`, `is_sidechain`) so nested child work stays attributed to the same outer harness instead of leaking into a native-only bucket.
- **Attribution changes never change numbers.** Re-attributing an OpenCode row to `t3_code` (with `inner_harness_id = opencode`) keeps the same event key and token total; only the harness bucket moves.

### Tier 4 and subscription-pool isolation

- **Tier 4 never enters exact totals.** Aider summary lines and other fallback estimates carry `estimated` exactness, may contribute to their own estimated total, and are excluded from the exact sum and exact conservation. If a higher-tier source later covers the same activity, the Tier 4 estimate yields.
- **Local collectors never claim a subscription pool.** Local harness collectors leave the quota pool reference and account hint unset and never turn local usage into a vendor subscription percentage. Cursor, Cline / Roo Code, and OpenCode rows with a known provider may be marked `api_metered` without a pool reference; Gemini CLI, Continue, Goose, and Aider stay at `unknown` billing mode; Aider is Tier 4 estimated. Records with no usable counters (such as missing timestamp or both `input` and `output` in `GeminiCliCollector`, missing `timestamp`/`promptTokens`/`completionTokens` in `ContinueCollector`, or missing required counters in `CursorUsageCollector` and `GooseCollector`) are skipped rather than fabricated as zero; single-side defaults and optional sub-counters in `GeminiCliCollector`, `OpenCodeStandaloneCollector`, and `UniversalOtlpNormalizer` follow the explicit per-source rules above.
- **Subscription pools require verified ownership.** A call may reference a subscription pool only when its billing provider, account, and plan are explicitly verified. Quota readings remain separate: a quota reading is not a token total, local token totals never synthesize a quota percentage, and `corroboration_only` OTLP rows never feed forecast or subscription-pool fitting.
- **Model author is not billing provider.** A Claude model served through Antigravity is attributed to that channel's billing provider and to the driving harness; a DeepSeek model called from Claude Code through a compatible endpoint is DeepSeek and API-metered, not an Anthropic subscription call. The model name alone identifies neither an account nor a quota pool.

## Supplier views and cross-source reconciliation

Pick OpenAI, Anthropic or Google, then select the source to inspect. OpenAI and Anthropic default to their respective native ledgers. The T3 source is scoped to that supplier; cross-supplier reconciliation and unassigned channels remain available separately. Google includes the Antigravity and Gemini channels. A Claude model served by Antigravity is attributed to that Google channel, not to a direct Anthropic account. The execution model remains visible. A model name alone cannot identify an account or a quota pool.

### T3 Code is a client view, not another provider ledger

The T3 source reads T3's local provider-turn projections in a read-only SQLite transaction. It discovers `T3CODE_HOME` when explicitly configured; otherwise it checks `~/.t3` and the installed T3 School home under `%LOCALAPPDATA%/T3-School/t3`. The supported projection schema is present in T3 Code 0.1.13. Unavailable files and unsupported schemas produce a source status rather than a zero-usage claim.

T3 can run Codex and Claude Code against the same native profiles used by other clients. Its counters are therefore not imported into `token_samples` or `cc_messages`, and the T3 source must not be added to those provider totals. A T3 provider instance identifies a client configuration, not a Claude Desktop billing account. T3 instance-only records do not enter the Desktop personal, school, or account-unassigned groups.

T3's own usage-scan cache also scans default native provider directories shared with other clients. Presence in that cache, or in T3's imported/discoverable thread metadata, does not identify a T3-executed turn. This view uses recorded provider turns rather than treating the cache's broader model inventory as T3 activity.

Each model row retains the model ids observed on historical provider turns. A turn with more than one observed model stays an unsplit mixed-model row. A requested model is retained separately and does not replace missing response-model evidence. Matching native thread/turn identities deduplicate restored or copied T3 sources.

The model evidence is provider-specific. In T3 Code 0.1.13, Claude's `handleSdkMessage` takes real `assistant.message.model` values, excludes `<synthetic>`, and records them in `rootModels`; `normalizeClaudeTurnTokenUsage` publishes these raw ids as `turnTokenUsage.models`. Claude's `turn.model` is the catalog-resolved `executedModel`. Codex's `completeProviderTurn` uses `reportedTurnModel`: a `model/rerouted.toModel` report takes precedence, otherwise it uses the model reported by the native app-server's thread settings/readback. `completeCodexTurnTokenUsage` copies that reported model into its model list. These are distinct from `run.modelSelection`, which is a request selection and appears only in `requestedModels`.

`models[].modelEvidenceSources` identifies `t3_provider_turn_model`, `t3_turn_usage_models`, or a recovered `claude_native_assistant_response_model`. Multiple reported ids remain an unsplit row; a Claude catalog slug and raw response id can differ, so the row does not allocate usage to each id or prove separate executions of different backend models. The installed implementations are in `%LOCALAPPDATA%/Programs/T3-School/resources/server.asar`: `runtimeLayer-*.mjs` contains the Claude functions, and `server-*.mjs` contains the Codex functions.

The T3 usage scope is the main-agent usage reported for each provider turn. T3's inclusive input counter already contains cache reads and cache creation; output already contains reasoning. Consequently `totalTokens = inputTokens + outputTokens`. Cache and reasoning fields are breakdowns, not additional tokens. Missing counters remain null, explicit zero remains zero, and known partial totals keep a partial status.

For Claude, T3's `turnTokenUsage.otherUsage` is the non-negative difference between the SDK's cumulative model-ledger increase and the current main-agent input/output counters. Its input is already inclusive of cache reads and cache creation. This difference has no per-model breakdown and is not added to the main-agent total or assigned to the root model. It is not a count of subagents, and nonzero `otherUsage` does not require `hasSubagents` to be true.

The T3 overview API accepts supplier=openai, anthropic, google, other or all (the default). It offers rolling 24h and 48h, 7d, 30d and all-recorded ranges. The 48h range is [as of − 48 hours, as of), including across DST changes. A turn belongs to its completion time, or its start time while unfinished. Model rows, totals, and sparse timeline buckets use the same range. Undated records are counted in coverage rather than assigned an invented historical time. No costs or quota percentages are inferred from this view.

Each `models[]` row includes its own `timeline[]` with `startsAt`, `turns`, `totalTokens`, and `tokenStatus`. It uses the top-level `bucketMinutes` (60 for 24h and 48h, otherwise 1440) and the same selected local boundaries (UTC by default) as the global timeline. Both curves are built from the already deduplicated, range-filtered turns without another database scan. Model buckets preserve known partial usage, recorded zero, and unavailable counters separately; unobserved buckets are omitted. Unknown-model and unsplit mixed-model rows keep their own curves rather than assigning their usage to a chosen model.

Source coverage is independent of observed-turn completeness. `coverage.readableSources`, `unavailableSources`, and `sourceStatus` report projection availability; `completeTurns`, `partialTurns`, and `unavailableTurns` classify only the turns actually observed. An inaccessible source has an unknown turn count. If any source is unavailable, recorded totals, model rows, and timeline buckets remain known subtotals with a partial token status. If the readable sources have no turns in the selected range, the cross-source total is null/unavailable rather than zero. An empty range becomes zero/complete only when every discovered projection source is readable. Errors in optional version or instance-settings metadata do not invalidate otherwise readable turn counters.

### Native evidence fills supported gaps without another ledger

When a selected T3 turn lacks a model or main input/output field, the view can consult the exact native identities already recorded by T3. Claude evidence requires the configured instance's native session and an exact `assistant.uuid`; only a real response model and that response's usage are read. Repeated content blocks and copied records merge without addition. One response is a known lower bound for its T3 turn, not proof of the whole turn's usage.

Codex evidence requires a matching canonical native session, `task_started.turn_id`, and `turn_context.turn_id`. A request contributes only when adjacent non-negative cumulative counters are monotonic and their difference equals every supported field of `last_token_usage`. First snapshots without a baseline, repeats, resets, foreign session/child events, and unmatched contexts contribute nothing. Matching request snapshots deduplicate across active and archived copies. A context's selected model is not used to recover an actual response model. Newly appended complete records can increase the same running turn's known subtotal; an unfinished line waits for its newline.

Oversized records are handled at their position, without dropping valid neighboring records from the same read. Proven `compacted` and `response_item` records do not change token ownership. An oversized `turn_context` invalidates context and baseline until an explicit matching context can reestablish attribution; an unknown oversized record breaks the active turn chain until a matching start/context is observed. The shared reader exposes additive skipped-record type/boundary metadata, including continuation across chunks, while preserving its existing method and token-boundary/count contract.

Native counters fill missing main fields only. Existing T3 counters, including explicit zero, are preserved; native and T3 representations of the same usage are never added together. Every native usage recovery has a partial status. `coverage.nativeUsageRecoveredTurns` and `nativeUsageLowerBoundTurns` count these turns; `nativeModelRecoveredTurns` is separate. `nativeKnownTokensAdded` is the increase in known input plus output relative to the projection, so changing a model group alone adds zero tokens. The same recovery counts and added-token amount are exposed per model. `provenance` becomes `t3_projection_with_native_evidence`, and `evidenceSources` names `claude_native_assistant_uuid` or `codex_native_turn_delta`.

The reader is restricted to local configured T3 profile roots and the approved native Codex `sessions`/`archived_sessions` trees. UUID-only references select files; network paths and reparse-point escapes are rejected. It keeps per-file metadata indexes and byte offsets, reads only new complete lines on append, and resets its cache after a detected replacement/truncation. It does not reread every native transcript on each dashboard refresh and does not write either provider ledger. `coverage.nativeFilesRead`, `nativeBytesRead`, and `nativeCacheHits` describe the native read performed for that response; a warm unchanged refresh reads zero transcript bytes. Message text, raw native ids, and local paths do not appear in the DTO.

## Historical backfill

Backfill is conservative because older files can be truncated, copied, forked, archived, denied, or written under an older schema.

The intended order is:

1. Preserve currently trusted exact rows.
2. Discover historical sources without assuming every file is unique.
3. Validate identity, generation, and continuity.
4. Import only events that satisfy the exact contract.
5. Put defensible aggregate reconstruction in `estimated`.
6. Keep irreducible history as `legacy_unknown`.

If fine-grained timestamps cannot be recovered, a uniformly allocated estimate can preserve the estimated total while explicitly sacrificing the original temporal shape. It must never be presented as an exact historical line.

## Titles, projects, roots, and subagents

Visible task titles and project names are display concepts. They may come from canonical metadata, a session index, a normalized working directory, or a clearly marked fallback.

They must not be used as the sole key for token ownership. Root and subagent relationships require supported lineage evidence; otherwise TokenScope should display an unresolved relationship instead of inventing a hierarchy.

Worktrees, generated branches, internal helper sessions, and archived tasks may be grouped for usability while their accounting rows remain independently traceable.

## Known causes of gaps or divergence

- Codex source schema changes.
- Deleted, archived, truncated, or inaccessible local files.
- `AccessDenied` or transient sharing violations.
- A source changing during a scan.
- Clock skew or timezone changes.
- TokenScope starting after earlier source records were already removed.
- OTel disabled, misconfigured, rejected, or delivered late.
- An optional harness not installed, disabled, or its WSL distribution stopped or unreachable.
- A local harness schema change or an unsupported schema, reported as `unsupported_schema` rather than zero usage.
- An OTLP exporter configured for protobuf instead of HTTP/JSON.
- Quota source unavailable or stale.
- An older TokenScope build using a superseded accounting contract.

Source Doctor should surface these conditions with the affected source and the last known state. Unknown data must remain unknown.

## Export requirements

Exports should include enough context to interpret each number:

- accounting contract/version;
- exact, estimated, or `legacy_unknown` layer;
- source family and coverage interval;
- generated-at time and relevant timezone;
- filters and grouping;
- harness attribution (outer and inner harness ids) and authority tier where harness usage is included;
- quota source and freshness where applicable.

An exported total without provenance is not a complete TokenScope result.
