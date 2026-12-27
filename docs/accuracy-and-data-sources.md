[← Back to README](../README.md) · [简体中文](../README.zh-CN.md) · [Architecture](architecture.md) · **Accuracy** · [Collectors](source-collectors.md) · [Releases](signing-and-releases.md)

# Accuracy and data sources

A five-hour window can have `70%` remaining while the same account has only `3%` left for the week — and the weekly cap will stop a run even right after the five-hour window resets. **TokenScope `6.7.0-beta.62`** separates what each local client actually recorded from what each provider reported for an account's quota windows, then connects the two only where the evidence is verifiable.

- **Token usage** — what local client transcripts and ledgers recorded on this Windows x64 machine.
- **Quota** — what the provider reported for a specific account/instance, plan, pool, and reset cycle.
- **Runway estimate** — a model-specific projection pairing verified local usage against observed provider percentage-point drops inside the same shared pool.

## Reading a number

TokenScope never collapses missing data into `0%` and never blends reconstructed history into exact local counts. Use the two contract tables below to interpret any card or chart at a glance.

### Quota reading states (`current` vs `expired` vs `unknown` vs `verified 0%`)

| State | Meaning | Shown value & timestamp behavior | Safe interpretation |
| --- | --- | --- | --- |
| `current` | Valid provider reading observed within the freshness window (`15 min` for OpenAI/Anthropic, `17 min` for Antigravity) and before the pool's reset boundary. | Displays live remaining/used `%`, observation time, and reset time. | Reflects active pool balance at the stated observation time. |
| `verified 0%` | A `current`, valid provider reading explicitly reports `0%` remaining (`100%` used). | Displays confirmed `0%` exhaustion together with the next reset timestamp. | Pool is genuinely exhausted — check which window resets next. |
| `expired` | The freshness window elapsed, a reset deadline passed without a newer reading, or the snapshot is marked stale/last-good. | Retains the previous percentage and original observation timestamp for context; excluded from live capacity claims. | Wait for a fresh provider reading; a UI refresh does not renew observation age. |
| `unknown` | Missing, unreadable, unanchored, or conflicting readings (e.g. login switch, unreadable profile, or simultaneous incompatible values). | Displays gap/conflict reason rather than fabricating a percentage. | Never read as `0%` left or `0` usage; inspect **Source Doctor**. |

### Usage ledger layers (`local exact` vs `estimated` vs `legacy_unknown`)

| Layer | Evidence requirement | Included in exact totals? | Timing & billing caveat |
| --- | --- | --- | --- |
| `local exact` | Reproducible non-baseline record with canonical session/message identity, stable keys, valid ordinal and fingerprint, and non-negative deltas. | **Yes** | Exact relative to available local client logs; not an official provider invoice. |
| `estimated` | Separate reconstruction where an aggregate token total is defensible but per-event detail is missing (or a turn total is spread across its duration). | **No** (isolated) | Preserves aggregate volume while losing per-call timestamp precision. |
| `legacy_unknown` | Retained historical records lacking sufficient source identity or continuity metadata. | **No** (excluded) | Kept for auditability only; never silently promoted to `local exact`. |

> [!NOTE]
> A browser refresh updates the **calculation timestamp**; only new evidence from a local collector or provider cache advances the **observation timestamp**.

## How the four providers differ

### OpenAI · Codex

Codex session JSONL files are the primary local usage source, with session indexes supplying discovery and display metadata. Supported local rate-limit snapshots and the installed Codex app-server supply window readings (refreshing through the app-server may contact OpenAI).

- **Continuity and deltas.** A cumulative snapshot of `1,200` tokens following a trusted `1,000`-token snapshot establishes a `200`-token increment. Repeated identical snapshots add `0`. Counter resets break continuity, and the first snapshot after an unknown interval cannot establish when earlier tokens were spent.
- **Forks and subagents.** A forked child often inherits a copy of its parent's transcript. TokenScope validates fingerprints against trusted parent history available at the fork point and defers attribution whenever parent evidence is missing. Because a root task can already include its subagents' totals, subagent subtotals are tracked without double-counting into the root total. Titles, folder paths, and nearby timestamps alone never establish lineage.
- **Account boundaries.** A reading without account identity needs matching verified evidence before supporting account-specific runway math. Switching accounts or plans splits comparisons across that boundary; machine-wide local usage can span more accounts than the currently displayed quota card.

### Anthropic · Claude Code

Claude Code usage comes from local transcript counters keyed by native message identity, preventing resumed sessions, repeated content blocks, and replayed chunks from counting the same assistant response twice. Input, cache reads, cache creation, and output are tracked separately. Supported DeepSeek calls recorded inside Claude Code are routed to the DeepSeek view so they never pollute Anthropic usage or quota math.

- **Personal / Organization scoping.** Personal and Organization accounts can carry distinct **five-hour**, **seven-day**, and **model-specific** pools. TokenScope verifies account, organization, plan, active state, and observation time before attaching a reading to a pool. A T3 Code provider instance identifies a local client configuration and cannot prove subscription ownership on its own.
- **Unused pools and refusals.** Active pools normally carry a future reset timestamp. Before the first debit starts a clock, a fresh native snapshot may legitimately report an unused five-hour or weekly all-model pool with an unknown reset time. A limit refusal can establish a reset boundary without supplying an exact remaining percentage.
- **Runway and API-equivalent costs.** When same-window usage aligns with observed changes in a five-hour or weekly pool, TokenScope estimates remaining tokens per model while keeping the official provider percentage independently visible. Manual percentages and local budgets carry separate labels. API-equivalent figures price input, cache, and output at separate rates; actual subscription billing follows Anthropic's terms.

### Google · Antigravity and Gemini

The Google view tracks the service that executed the call. For example, a Claude model invoked through Antigravity stays under **Google** (with its execution model visible) and never deducts from a directly observed Claude Code quota pool by attribution alone.

- **Per-call logs vs T3 fallback.** Antigravity `transcript.jsonl` files provide individual calls — including internal calls that T3 Code may omit from a completed turn summary. Once a conversation has native Antigravity steps, its T3 turns count as overlap. For conversations without native steps, eligible complete T3 turns can supply usage; if a turn total is spread across its execution span, the chart marks it as an allocation because individual call times remain unknown.
- **Per-instance quota isolation.** Gemini pool summaries read recognized windows from the local Antigravity cache and isolate each configured instance. A missing seven-day window remains `unknown` even when the five-hour window is `current`. Runway estimates run only when **one** connected instance is active — with multiple instances, readings stay separate because combined call history cannot prove which instance paid for each request.

### DeepSeek · local token counts

Supported Claude Code messages and T3-linked OpenCode sessions (`opencode.db`) provide input, cached input, and output totals.

- **Native precedence.** Whenever an OpenCode session exists, its native messages take precedence even if the turn is incomplete. Only a missing OpenCode session qualifies for a labeled T3 fallback, and only when the turn is complete with unambiguous identity, instance, model, and counts.
- **Channels and balance limits.** Channel aliases reflect local routing; a missing or conflicting instance binding leaves the channel `unknown`. DeepSeek reports local token usage only — balance and reset times are unavailable.

## Comparing quota readings

Two readings are comparable only when they share the same **provider**, **account or instance**, **plan** (where available), **pool**, and **reset cycle**.

| Rule | Concrete contract |
| --- | --- |
| **1. Freshness window** | OpenAI conversion and Claude capacity checks use a **15-minute** freshness window; Antigravity cache observations use **17 minutes**. Passing a reset boundary invalidates a reading immediately. |
| **2. Reset segmentation** | A jump from `95%` used before reset to `2%` used after reset starts a new curve segment; minor reset-deadline jitter does not create spurious splits. |
| **3. Conflict isolation** | Incompatible values at the same endpoint, login switches, or unexplained drops inside one window halt rate/runway math for that series while leaving sibling accounts and pools intact. |
| **4. Explicit units** | `tokens / hour` measures local call activity; `percentage points / hour` requires two comparable provider readings across elapsed time. Model mix, prompt caching, and plan rules change the ratio between the two. |

### OpenAI model estimates and exports

For supported plans, TokenScope calibrates per-model token runway by pairing verified local consumption with percentage-point changes in the official meter:

- **Cross-window calibration.** A prior completed window may calibrate a sparse current window only when account, plan, limit, and window duration match. The UI states which windows contributed, and a single observed step may yield only a lower bound.
- **Mutually exclusive pool rows.** Every model row inside a shared pool represents an *alternative* way to spend the same balance. If one row shows `80,000` tokens remaining and another shows `50,000`, pick the row for the model you intend to run — never add them together.
- **Rates and limit boundaries.** Rolling 60-minute and 24-hour rates include idle time and use half-open intervals `(start, end]`. Calls executed after hitting a limit stay in the usage ledger, while forecasts exclude further plan consumption before reset once a pool reaches `verified 0%`.
- **Pricing exports.** Usage exports price each supported response at its observation timestamp before aggregation. Cached input is already included inside total input, and reasoning tokens are included inside total output. Unrecognized models, rate tiers, or dates remain explicitly unpriced; provider billing remains authoritative.

## Reconciling T3 and native records

Because T3 Code can drive multiple providers, summing T3 totals directly onto native client ledgers would double-count shared turns. [OverviewProjection](../src/TokenScope.Core/Analytics/OverviewProjection.cs) classifies every overlap case deterministically:

| Observed evidence | Overview accounting behavior |
| --- | --- |
| Matching native session and turn | Counts native work once; surfaces any token-count disagreement separately without double-counting. |
| Independent, complete T3 turn | Counts once when provider rules prove independence (for Codex and Claude, requires complete native coverage and an unambiguous owner). |
| Incomplete, conflicting, or unresolved match | Separates the confirmed portion from independently verified activity instead of guessing. |
| Missing model or primary counter | Recovers from supported native evidence sharing the same identity, preserves explicit zeros, and labels partial recovery. |

- **Lower bounds and recovery.** For Claude, a single matching native assistant message establishes a lower bound for the turn. For Codex, recovering a request requires matching session/turn context, consistent adjacent cumulative counters, and matching last-request usage. A requested model alone never proves which model actually executed; multi-model turns stay grouped when records cannot attribute work cleanly.
- **Token composition.** T3 main-agent totals equal `input + output` (cache reads are already part of `input`; reasoning is already part of `output`). Claude's T3 `otherUsage` captures a delta against a broader cumulative counter and cannot establish a subagent count or per-model split.

## Investigating a discrepancy

1. **Align scope first.** Match provider, **Personal / Organization** account (or Antigravity instance), source filter, and time window — a local calendar day and a rolling 24-hour window rarely hold identical turns.
2. **Inspect Source Doctor.** Check for missing files, incomplete history, denied permissions, schema drift, or a collector still finishing a full scan. An unreadable source yields `unknown` usage, not `0`.
3. **Check observation age and resets.** On the provider page, confirm the last observation timestamp and reset deadline; after an account switch, wait for a fresh reading bound to the new account.
4. **Verify OTel independently.** Open the **OTel** panel to confirm live delivery to `127.0.0.1:4319`. OTel batches verify delivery only and never add a second copy of JSONL tokens.
5. **Redact before sharing.** When reporting a mismatch, include time range, timezone, active filters, coverage state, and displayed units — and strip all private paths, account identifiers, prompt/response bodies, and authenticated dashboard URLs. See [Privacy](../PRIVACY.md).

---

[Source collectors](source-collectors.md) · [Architecture](architecture.md) · [Privacy](../PRIVACY.md) · [Signing and releases](signing-and-releases.md)
