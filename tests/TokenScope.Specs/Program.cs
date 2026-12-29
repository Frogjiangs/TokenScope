using System.Text.Json;
using TokenScope.Core.Accounting;
using TokenScope.Core.Domain;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.History;
using TokenScope.Core.IO;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

var allSpecs = new List<(string Name, Func<Task> Run)>
{
    ("History replay skips covered session writes without suppressing changes", CollectorAccuracySpecs.HistorySkipsCoveredSessionWritesAsync),
    ("r46-p2: CodexCollector live append deduplicates continuity reads while preserving tamper detection", R46P2CodexIoSpecs.CodexCollectorAppendDeduplicatesAndDetectsTamperAsync),
    ("r46-p2: CodexCollector rejects a block 0 rewrite at 500000 plus append", () => R46P2CodexIoSpecs.CollectorBlockZeroRewriteAsync(duringRead: false)),
    ("r46-p2: CodexCollector rejects a block 0 rewrite at 500000 during read", () => R46P2CodexIoSpecs.CollectorBlockZeroRewriteAsync(duringRead: true)),
    ("r46-p2: CodexCollector rejects a trailing-block rewrite before the 64 KiB tail window during read", R46P2CodexIoSpecs.CollectorTrailingBlockRewriteDuringReadAsync),
    ("r46-p2: CodexCollector rejects an aligned complete trailing-block rewrite during read", R46P2CodexIoSpecs.CollectorAlignedTrailingBlockRewriteDuringReadAsync),
    ("r46-p2: CodexCollector rebases after an incomplete tail shrinks above the committed offset", R46P2CodexIoSpecs.CollectorIncompleteTailShrinksAsync),
    ("r46-p2: CodexRateLimitObservationCollector verifies block 0 on a cached append", R46P2CodexIoSpecs.RateLimitCollectorAppendDeduplicatesAndDetectsTamperAsync),
    ("r46-p2: rate-limit proof rejects a block 0 rewrite at 500000 during read", R46P2CodexIoSpecs.RateLimitPostReadRewriteAsync),
    ("r46-p2: rate-limit proof rejects a trailing-block rewrite before the 64 KiB tail window during read", R46P2CodexIoSpecs.RateLimitPostReadTailRewriteAsync),
    ("r46-p2: rate-limit proof rejects an aligned complete trailing-block rewrite during read", R46P2CodexIoSpecs.RateLimitPostReadAlignedTailRewriteAsync),
    ("r46-p2: ActivePrefixRead shares VerifiedPrefixCache across history and quota-history and invalidates on mutation", R46P2CodexIoSpecs.SharedVerifiedPrefixCacheAcrossLanesAndMutationInvalidationAsync),
    ("r46-p2: ActiveSampleLookupSql uses token_ordinal partial covering index with identical results", R46P2CodexIoSpecs.ActiveSampleLookupUsesOrdinalIndexAsync),
    ("r46-p2: v12 preflight precedes the optional ordinal index lock and retries after contention", R46P2CodexIoSpecs.OrdinalIndexDefersOnBusyAsync),
    ("r46-p2: CodexResponseLedgerService reuses in-memory checkpoints across zero-change full sweeps", R46P2CodexIoSpecs.ResponseLedgerZeroChangeShortCircuitAsync),
    ("r46-p2: CodexSpeedMonitor skips resorting on zero-change ticks and rebuilds on change or expiry", R46P2CodexIoSpecs.SpeedMonitorZeroChangeShortCircuitAsync),
    ("r46-p2: CodexQuotaHistoryBackfill skips unchanged zero-progress diagnostic writes", R46P2CodexIoSpecs.QuotaHistoryZeroChangeDiagnosticShortCircuitAsync),
    ("Codex speed counts timed responses and follows live appends once", CodexSpeedSpecs.RunAsync),
    ("Codex speed tiering reads existing files on the first full scan", CodexSpeedSpecs.ColdTieringFirstScanAsync),
    ("Codex speed tiering discovers a new file only on the next full scan", CodexSpeedSpecs.ColdTieringNewFileAsync),
    ("Codex speed tiering follows an append to a recently written file on the hot pass", CodexSpeedSpecs.ColdTieringHotAppendAsync),
    ("Codex speed tiering defers an append to a cold file until the full scan", CodexSpeedSpecs.ColdTieringColdAppendAsync),
    ("Codex speed tiering keeps a file the full scan read in the hot set", CodexSpeedSpecs.ColdTieringReadFileStaysHotAsync),
    ("Codex speed tiering skips a deleted hot file and drops it after the full scan", CodexSpeedSpecs.ColdTieringDeletedFileAsync),
    ("Codex speed tiering disabled stays on full scans every pass", CodexSpeedSpecs.ColdTieringDisabledAsync),
    ("Codex speed tiering treats a backward clock step as a full scan", CodexSpeedSpecs.ColdTieringClockRollbackAsync),
    ("History sweep pacing backs off idle sweeps and is due at once after progress or discovery", HistorySweepPacerSpecs.RunAllAsync),
    ("Process CPU limit confines the service to the last logical processors", ProcessCpuLimitSpecs.RunAllAsync),
    ("Source file tiering decides full and hot rounds, the hot set and named files in one place", SourceFileTieringSpecs.RunAllAsync),
    ("Source file tiering exposes every file the last full round listed", SourceFileTieringSpecs.ListedFilesAsync),
    ("WS-F reliability: sampling cadence, fresh summary, runway fast path, oversized records, gap journal, startup receipt, source inventory", WsfReliabilitySpecs.RunAllAsync),
    ("Rollout reader streams .jsonl and .jsonl.zst lines with offsets and oversized reports", RolloutLineReaderSpecs.RunAllAsync),
    ("Codex rate-limit observations keep two-layer identity, exact credits and append-only account links", RateLimitObservationSpecs.RunAllAsync),
    ("Codex rate-limit active-link revoke checks never scan links after ANALYZE with zero revokes", RateLimitRevokePlanSpecs.RunAsync),
    ("Codex quota history owners verify each official poll before minute selection", QuotaHistoryOwnerSpecs.RunAsync),
    ("Codex quota history owners require independent reset evidence before sampling", QuotaHistoryOwnerSpecs.ResetsAsync),
    ("Codex quota history owners cache warm resolutions by watermark and invalidate immediately", QuotaHistoryOwnersCacheSpecs.RunAsync),
    ("Dashboard idle release keeps SQLite connection pool warm and StopAsync clears it", DashboardIdlePoolRetentionSpecs.RunAsync),
    ("Codex quota poll evidence cannot claim another tick in the same millisecond", QuotaPollEvidenceSpecs.DifferentTicksAsync),
    ("Codex quota poll evidence covers only windows written at the same tick", QuotaPollEvidenceSpecs.SameTickAsync),
    ("Codex quota poll evidence preserves verified owners across retries and offsets", QuotaPollEvidenceSpecs.VerifiedAsync),
    ("Codex quota poll evidence keeps legacy pairs except for the window missing peer proof", QuotaPollEvidenceSpecs.LegacyPairAsync),
    ("Codex quota poll evidence rejects a batch link after revoking the scoped writer", () => QuotaPollEvidenceSpecs.LegacyRevokedAsync(false)),
    ("Codex quota poll evidence rejects a null reference after revoking the scoped writer", () => QuotaPollEvidenceSpecs.LegacyRevokedAsync(true)),
    ("Codex quota poll evidence rejects a pending batch claim on an earlier secondary", () => QuotaPollEvidenceSpecs.LegacyPendingAsync(false)),
    ("Codex quota poll evidence rejects a pending null reference on an earlier secondary", () => QuotaPollEvidenceSpecs.LegacyPendingAsync(true)),
    ("Codex quota poll evidence rejects a batch claim when only the primary was written", () => QuotaPollEvidenceSpecs.LegacyLostWindowAsync(false)),
    ("Codex quota poll evidence rejects a null reference when only the primary was written", () => QuotaPollEvidenceSpecs.LegacyLostWindowAsync(true)),
    ("Codex quota poll evidence keeps the batch primary across a distinct same-tick reset", () => QuotaPollEvidenceSpecs.LegacyIndependentResetAsync(false)),
    ("Codex quota poll evidence keeps the null-reference primary across a distinct same-tick reset", () => QuotaPollEvidenceSpecs.LegacyIndependentResetAsync(true)),
    ("Codex quota poll evidence honors a stamped secondary alongside an agreeing batch pair", () => QuotaPollEvidenceSpecs.LegacyAndStampedAsync(false)),
    ("Codex quota poll evidence honors a stamped secondary alongside an agreeing null-reference pair", () => QuotaPollEvidenceSpecs.LegacyAndStampedAsync(true)),
    ("Codex quota poll evidence leaves the earlier secondary anonymous in a reversed same-tick batch pair", () => QuotaPollEvidenceSpecs.LegacyReversePairAsync(false)),
    ("Codex quota poll evidence leaves the earlier secondary anonymous in a reversed same-tick null-reference pair", () => QuotaPollEvidenceSpecs.LegacyReversePairAsync(true)),
    ("Codex quota poll evidence keeps the batch primary when secondary minutes exceed Int32", QuotaPollEvidenceSpecs.LegacyWideMinutesAsync),
    ("Codex quota poll evidence keeps both scoped batch windows in primary-first key order", () => QuotaPollEvidenceSpecs.LegacyScopedPairAsync(primaryFirst: true, reversed: false)),
    ("Codex quota poll evidence rejects the earlier secondary in a reversed scoped batch pair", () => QuotaPollEvidenceSpecs.LegacyScopedPairAsync(primaryFirst: true, reversed: true)),
    ("Codex quota poll evidence keeps both scoped null-reference windows in secondary-first key order", () => QuotaPollEvidenceSpecs.LegacyScopedPairAsync(primaryFirst: false, reversed: false)),
    ("Codex quota poll evidence rejects the earlier primary in a reversed scoped null-reference pair", () => QuotaPollEvidenceSpecs.LegacyScopedPairAsync(primaryFirst: false, reversed: true)),
    ("Codex quota poll evidence rejects the earlier primary when another sample splits a key-ordered batch pair", () => QuotaPollEvidenceSpecs.LegacySplitPairAsync(primaryFirst: true, split: true)),
    ("Codex quota poll evidence rejects the earlier secondary when another sample splits a key-ordered null-reference pair", () => QuotaPollEvidenceSpecs.LegacySplitPairAsync(primaryFirst: false, split: true)),
    ("Codex quota poll evidence keeps both scoped batch windows across an unused row number", () => QuotaPollEvidenceSpecs.LegacySplitPairAsync(primaryFirst: true, split: false)),
    ("Codex quota poll evidence keeps both scoped null-reference windows across an unused row number", () => QuotaPollEvidenceSpecs.LegacySplitPairAsync(primaryFirst: false, split: false)),
    ("Codex quota poll evidence keeps both unscoped windows when another sample is stored between their writes", QuotaPollEvidenceSpecs.LegacyUnscopedSplitAsync),
    ("Codex quota poll evidence honors a stamped secondary after a reversed scoped pair until revoked", QuotaPollEvidenceSpecs.LegacyReversedStampAsync),
    ("Codex quota poll evidence honors a stamped secondary beside a pending one from an agreeing batch pair until revoked", () => QuotaPollEvidenceSpecs.LegacyPendingStampedAsync(conflict: false)),
    ("Codex quota poll evidence rejects a stamped secondary when the pending batch pair names another account", () => QuotaPollEvidenceSpecs.LegacyPendingStampedAsync(conflict: true)),
    ("Codex quota poll evidence rejects the earlier secondary when reversed unscoped primary minutes exceed Int32", () => QuotaPollEvidenceSpecs.LegacyReversePairAsync(nullReference: false, widePrimary: true)),
    ("Codex quota poll evidence requires scope proof to identify the same-tick winner", QuotaPollEvidenceSpecs.ScopedWinnerAsync),
    ("Codex quota poll evidence cannot transfer a revoked same-tick collision to another account", QuotaPollEvidenceSpecs.MixedRevocationAsync),
    ("Codex quota poll evidence cannot transfer a pending claim to a restarted series", QuotaPollEvidenceSpecs.PendingRevocationAsync),
    ("Codex quota poll evidence keeps a unique scoped secondary despite an unscoped primary", QuotaPollEvidenceSpecs.UniqueSecondaryAsync),
    ("Codex quota poll evidence keeps a verified secondary across a primary-only drop", QuotaPollEvidenceSpecs.PrimaryDropAsync),
    ("Codex quota poll evidence keeps a verified secondary across an unclaimed same-value drop", QuotaPollEvidenceSpecs.UnclaimedSecondaryDropAsync),
    ("Codex quota poll evidence restores a verified secondary after revoking a conflicting drop", QuotaPollEvidenceSpecs.RevokedSecondaryDropAsync),
    ("Codex quota poll evidence reports a same-priority live conflict in either order", QuotaPollEvidenceSpecs.ConflictOrderAsync),
    ("Quota history backfill restores observed percentages without token replay", QuotaHistoryBackfillSpecs.RunAllAsync),
    ("Codex token_count parses exact token and quota fields", ParseTokenCountAsync),
    ("Codex token presence distinguishes absent fields from explicit zero",
        TokenFieldPresenceDistinguishesMissingFromExplicitZeroAsync),
    ("quota-only refresh cannot recount repeated last_token_usage",
        QuotaOnlyRefreshCannotRecountLastUsageAsync),
    ("live counter resets recover only a validated last-token delta",
        LiveCounterResetRecoversLastUsageAsync),
    ("quota windows retain source, staleness, fallback, and conflict semantics", QuotaAccuracySpecs.RunAllAsync),
    ("schema 12 metering integrity migration, admission, and reset contracts", MeteringIntegrityV12Specs.RunAllAsync),
    ("Codex early reset: an unused period is confirmed although its end keeps moving", CodexEarlyResetSpecs.UnusedPeriodAsync),
    ("Codex early reset: one odd reading blocks none of the later ones", CodexEarlyResetSpecs.OddReadingAsync),
    ("Codex early reset: the window names the reading that waits", CodexEarlyResetSpecs.WaitingIsNamedAsync),
    ("Codex early reset: a reading from before it contradicts nothing", CodexEarlyResetSpecs.OtherSourceAsync),
    ("Codex early reset: readings an older rule left waiting recover", CodexEarlyResetSpecs.StuckReadingsAsync),
    ("Codex quota sources: what was used between two readings is no contradiction", CodexQuotaSourcesSpecs.RiseAsync),
    ("Codex quota sources: a rise is one account's own, never two accounts'", CodexQuotaSourcesSpecs.AccountsAsync),
    ("Codex quota sources: a limit that is overdrawn is a limit that is used up", CodexQuotaSourcesSpecs.OverdrawnAsync),
    ("Codex quota sources: finding them takes no longer in a big ledger", CodexQuotaSourcesSpecs.ManyReadingsAsync),
    ("Codex quota history: a poll without a series does not cut the line of its own login", QuotaHistorySeriesBreakSpecs.RunAsync),
    ("workline D official-account, rate-card, process, and OTel contracts", WorklineDContractSpecs.RunAllAsync),
    ("Codex optional telemetry drift preserves valid token totals", OptionalTelemetryDriftPreservesTotalsAsync),
    ("Codex invalid timestamps fail closed", InvalidTimestampFailsClosedAsync),
    ("Codex task_completed event name is recognized", TaskCompletedNameIsRecognizedAsync),
    ("Codex parser ignores unknown fields in a known token shape", UnknownFieldsAreToleratedAsync),
    ("Copied fork history cannot rewrite or degrade a canonical session", CollectorAccuracySpecs.ForkHistoryCannotRewriteCanonicalSessionAsync),
    ("Codex token_count schema drift becomes an explicit degraded result", MissingCriticalTokenFieldDegradesAsync),
    ("Codex critical cumulative token type drift fails closed",
        CriticalCumulativeTokenTypeDriftFailsClosedAsync),
    ("Codex future event types are ignored without retaining their payload", FutureEventTypesAreIgnoredAsync),
    ("Codex compatibility anomalies deduplicate by stable source-aware identity",
        CompatibilityAnomaliesDeduplicateByIdentityAsync),
    ("Codex content capture is opt-in", ContentCaptureIsOptInAsync),
    ("Codex content capture excludes developer and system roles", NonUserAssistantRolesAreExcludedAsync),
    ("Codex tool call retains name without arguments", ToolCallIsMetadataOnlyAsync),
    ("real sub-agent metadata persists hierarchy and display identity", RealSubAgentMetadataPersistsAsync),
    ("explicit tool workdir overrides broad session cwd", ToolWorkdirOverridesBroadSessionCwdAsync),
    ("Project identity normalizes paths without leaking them into stable IDs", ProjectIdentityResolutionAsync),
    ("Native and Web session read models share one project identity contract",
        NativeAndWebProjectIdentityConvergeAsync),
    ("Dashboard surfaces share one cancellable generation-safe snapshot",
        DashboardSnapshotProviderSpecs.RunAllAsync),
    ("Session catalog paginates, sorts, aliases, and filters tags in SQLite", SessionCatalogQueryAsync),
    ("Visible task activity separates titled forks and conserves hidden exact usage",
        VisibleTaskActivityAccountingAsync),
    ("Startup diagnostics use atomic conditional replacement", SourceDiagnosticConditionalWriteSpecs.RunAllAsync),
    ("Collector checkpoint and continuity marker publish atomically", CollectorStateAtomicitySpecs.RunAllAsync),
    ("Ledger writes: one quota poll is one transaction", LedgerWriteSpecs.PollIsOneTransactionAsync),
    ("Ledger writes: a power cut leaves a whole quota poll or none of it", LedgerWriteSpecs.PollSurvivesAPowerCutWholeAsync),
    ("Ledger writes: refused rate-limit evidence never costs a quota reading", LedgerWriteSpecs.PollFailuresStayApartAsync),
    ("Ledger writes: quota savepoint failures preserve storage errors for backoff", LedgerWriteSpecs.PollPreservesStorageFailureAsync),
    ("Ledger writes: quota savepoints are released after refusal and success", LedgerWriteSpecs.PollReleasesSavepointAsync),
    ("Ledger writes: the main ledger flushes every commit", LedgerWriteSpecs.MainLedgerFlushesEveryCommitAsync),
    ("Ledger writes: the Claude ledger flushes every commit", LedgerWriteSpecs.ClaudeLedgerFlushesEveryCommitAsync),
    ("Ledger writes: the runtime journal does not flush every entry", LedgerWriteSpecs.RuntimeJournalDoesNotFlushEveryEntryAsync),
    ("Source positions wait while new rows are stored at once", SourceProgressSpecs.NewRowsAreNeverLateAsync),
    ("Source positions that wait to be stored survive a power cut at any moment", SourceProgressSpecs.PowerCutAtAnyMomentAsync),
    ("Source positions of one lane and file are stored together or not at all", SourceProgressSpecs.PositionsStayPairedAsync),
    ("Source positions survive equal markers and failed publications", SourceProgressSpecs.RollbacksKeepWaitingPositionsAsync),
    ("Source positions are announced before the next writer validates them", SourceProgressSpecs.WritersWaitForAnnouncementAsync),
    ("Source positions of a quiet source are stored in time", SourceProgressSpecs.QuietSourcesAreStoredInTimeAsync),
    ("Historical metadata-only shells are hidden reversibly without changing metrics",
        HistoricalGhostVisibilityAsync),
    ("Source lifecycle refreshes avoid unchanged database write amplification",
        SourceLifecycleSkipsUnchangedWritesAsync),
    ("Current schema startup skips migration replay",
        CurrentSchemaStartupSkipsMigrationReplayAsync),
    ("Project path evidence is rank-ordered and deterministic", ProjectPathEvidenceOrderingAsync),
    ("v2 source continuity incrementally extends block proofs and detects middle rewrites",
        Version2SourceContinuityFingerprintAsync),
    ("Fork bootstrap cannot inherit a copied parent project path", ForkBootstrapRejectsParentProjectAsync),
    ("Fork children inherit only a more specific ancestor project path", ForkProjectInheritanceIsPathSafeAsync),
    ("Shared reader keeps incomplete final line for retry", SharedReaderRetriesPartialLineAsync),
    ("Shared reader keeps a byte-exact checkpoint across pooled chunks", SharedReaderKeepsExactChunkCheckpointAsync),
    ("Shared reader advances safely across oversized lines", SharedReaderSkipsOversizedLineAsync),
    ("Codex process samples are shared across simultaneous views", ProcessSamplesAreCoalescedAsync),
    ("desktop launch options reject ambiguous CLI and map IPC commands", AppLaunchOptionsAreStrictAsync),
    ("single-instance IPC detaches from UI sync context and disposes without deadlock", SingleInstanceIpcSpecs.DisposeUnderBlockedSyncContextDoesNotDeadlockAsync),
    ("single-instance IPC delivers commands off UI sync context and cancels partial line without deadlock", SingleInstanceIpcSpecs.CommandDeliveryAndPartialLineCancelOffUiSyncContextAsync),
    ("fixture launch requires isolation and preserves the normal source contract", FixtureSourcesSpecs.LaunchAndDefaultPathsAsync),
    ("fixture source resolution denies external T3 homes and prevents ledger reuse across roots", FixtureSourcesSpecs.ConfinesSourcesAsync),
    ("fixture history replays only provenance-tracked decoded copies and preserves ordinary backfill", FixtureSourcesSpecs.DecodedHistoryProvenanceAsync),
    ("settings quarantine corruption preserve backups and normalize monitor layouts", SettingsRecoverAndNormalizeAsync),
    ("SQLite schema deduplicates token events and indexes messages", RepositoryDeduplicatesAsync)
    ,("Routine exact writes throttle full accounting diagnostics", AccountingDiagnosticRefreshIsBoundedAsync)
    ,("Estimated history is integer-conserving and cannot enter exact totals",
        EstimatedHistoryReadModelIsConservativeAsync)
    ,("Logical token identity is path-stable and ordinal-sensitive", LogicalTokenIdentityContractAsync)
    ,("Canonical session identity converges across live history and repair paths",
        CanonicalSessionIdentityConvergesAcrossPathsAsync)
    ,("Copied logical token events contribute exact usage only once", LogicalCopiedSourceDeduplicatesAsync)
    ,("Unkeyed current rows stay unverified and never enter exact surfaces", UnkeyedCurrentRowsAreExcludedFromExactUsageAsync)
    ,("Relocated token sources remain exactly once across copy move and restart", CollectorAccuracySpecs.RelocatedSourceRemainsExactlyOnceAsync)
    ,("Identical token records at different ordinals remain distinct", CollectorAccuracySpecs.IdenticalTokenRecordsAtDifferentOrdinalsRemainDistinctAsync)
    ,("Ingestor separates initial baselines from live deltas", IngestorSeparatesBaselineAsync)
    ,("Nonstandard sources wait for canonical metadata before locking identity",
        NonstandardSourceWaitsForCanonicalIdentityAsync)
    ,("Collector indexes a snapshot then retries a partial live line", CollectorIndexesAndTailsAsync)
    ,("Collector flush cancels uncommitted paths during and after disposal", CollectorAccuracySpecs.PendingFlushStopsWithCollectorAsync)
    ,("Collector admits a completed partial tail beside a busy root", CollectorAccuracySpecs.ReadyIncompleteSessionPassesBusyRootAsync)
    ,("Collector keeps a replacement fork behind its pending parent", CollectorAccuracySpecs.ReplacedRootWaitsForParentAsync)
    ,("Collector admits an independent ready session while an earlier root is busy", CollectorAccuracySpecs.ReadySessionCanPassBusyRootAsync)
    ,("Collector debounce coalesces bursts, bounds latency, and preserves exact checkpoints", CollectorDebounceIsBoundedAndExactAsync)
    ,("Large Codex compaction records preserve later exact token ordinals", CollectorAccuracySpecs.LargeCompactionPreservesExactOrdinalsAsync)
    ,("Trailing large compactions preserve snapshot and restart token anchors", CollectorAccuracySpecs.TrailingLargeCompactionPreservesTokenAnchorsAsync)
    ,("Trailing oversized compactions keep token anchors untrusted", CollectorAccuracySpecs.TrailingOversizedCompactionKeepsAnchorUntrustedAsync)
    ,("Foreground flush advances only already-pending collector paths", CollectorForegroundFlushIsPendingOnlyAsync)
    ,("Foreground fallback discovers a missed append on a known warm path", CollectorForegroundFallbackFindsMissedWarmAppendAsync)
    ,("Live-tail diagnostics recover immediately after a transient degraded state", LiveTailDiagnosticRecoversImmediatelyAsync)
    ,("Repository connections use the bounded WAL checkpoint interval", RepositoryUsesBoundedWalCheckpointAsync)
    ,("Collector uses a fixed boundary for files created after startup", CollectorAccuracySpecs.CreatedAfterStartUsesObservationBoundaryAsync)
    ,("Collector keeps complete pre-observation bytes as baselines", CollectorAccuracySpecs.PreObservedBytesRemainBaselineAsync)
    ,("Collector reconciliation recovers a missed watcher append", CollectorAccuracySpecs.ReconciliationRecoversMissedWatcherChangeAsync)
    ,("Collector rebuilds a missing or failed watcher and reconciles the gap", CollectorAccuracySpecs.WatcherRecoveryRebuildsAndReconcilesAsync)
    ,("Collector waits through a transient SQLite write lock and resumes exactly", CollectorAccuracySpecs.TransientSqliteLockRetriesExactlyAsync)
    ,("Live tail publishes recovery once after a retry without new input", CollectorAccuracySpecs.LiveTailPublishesRecoveryOnceAsync)
    ,("Live tail settles fork coverage at an incomplete boundary", CollectorAccuracySpecs.LiveTailSettlesForkAtIncompleteBoundaryAsync)
    ,("Live tail commits a repeated incomplete boundary only once", CollectorAccuracySpecs.LiveTailSkipsRepeatedIncompleteBoundaryAsync)
    ,("Live tail commits one final session snapshot per reader batch", CollectorAccuracySpecs.LiveTailBatchesFinalSessionSnapshotAsync)
    ,("Live tail snapshot failure cannot advance its exact checkpoint", CollectorAccuracySpecs.LiveTailSnapshotFailureKeepsCheckpointAsync)
    ,("Live worker retries snapshot failures without blocking sibling paths", CollectorAccuracySpecs.LiveWorkerRetriesSnapshotFailureWithoutBlockingAsync)
    ,("Live worker retries an atomic collector-state publish failure exactly", CollectorAccuracySpecs.CollectorStatePublishFailureRetriesExactlyAsync)
    ,("Atomic boundary retry preserves the first live token baseline", CollectorAccuracySpecs.CollectorStatePublishFailurePreservesBaselineAsync)
    ,("Session snapshot retry preserves the first live token baseline", CollectorAccuracySpecs.SessionSnapshotFailurePreservesBaselineAsync)
    ,("Live tail preserves appends that arrive while a batch is processing", CollectorAccuracySpecs.LiveTailProcessingAppendIsNotLostAsync)
    ,("Live tail rejects a source generation replaced after its batch read", CollectorAccuracySpecs.LiveTailRejectsPostReadGenerationChangeAsync)
    ,("Snapshot rejects a source generation replaced after its scan", CollectorAccuracySpecs.SnapshotRejectsPostReadGenerationChangeAsync)
    ,("Warm index isolates a locked JSONL and reconciliation recovers it", CollectorAccuracySpecs.WarmIndexIsolatesLockedSourceAndRecoversAsync)
    ,("Reconciliation isolates a locked source and continues readable changes", CollectorAccuracySpecs.ReconciliationIsolatesLockedSourceAsync)
    ,("Collector reconciliation completes every bounded slice", CollectorAccuracySpecs.ReconciliationCompletesEveryBoundedSliceAsync)
    ,("Watcher error storms are cooled, coalesced, and retain the final pass", CollectorAccuracySpecs.WatcherErrorStormIsCooledAndCoalescedAsync)
    ,("Collector cold indexing waits for idle and omits old content", CollectorAccuracySpecs.ColdIndexWaitsAndOmitsContentAsync)
    ,("Large warm snapshots defer full replay until the idle gate", CollectorAccuracySpecs.LargeWarmSnapshotDefersFullReplayUntilIdleAsync)
    ,("Trusted root history resumes a deferred live tail without idle", CollectorAccuracySpecs.TrustedRootHistoryResumesDeferredTailWithoutIdleAsync)
    ,("Fork history cannot resume a deferred live tail as a root", CollectorAccuracySpecs.ForkHistoryCannotResumeDeferredTailAsRootAsync)
    ,("Changed cold checkpoints wait before continuity reads", CollectorAccuracySpecs.ChangedColdCheckpointWaitsBeforeContinuityReadAsync)
    ,("Deferred source lifecycle waits for cold permission", CollectorAccuracySpecs.DeferredSourceLifecycleWaitsForColdPermissionAsync)
    ,("Complete cold checkpoints restart covered and lazily restore exact token anchors", CollectorAccuracySpecs.CompleteColdCheckpointRestartsCoveredAndRestoresAnchorAsync)
    ,("Earlier pages retain verified checkpoints without replay", CollectorAccuracySpecs.VerifiedEarlierPagesResumeWithoutReplayAsync)
    ,("Invalid completed ordinal checkpoints repair before exact append", CollectorAccuracySpecs.InvalidCompletedOrdinalCheckpointRepairsBeforeAppendAsync)
    ,("Untrusted completed ordinal checkpoints defer cold replay and remain conservative", CollectorAccuracySpecs.UntrustedCompletedOrdinalCheckpointDefersColdReplayAsync)
    ,("Reused fork checkpoints trust the durable append boundary without a parent anchor", CollectorAccuracySpecs.ReusedForkCheckpointsRestoreExactChildDeltasAsync)
    ,("Missing reused token anchors rebase once then resume exact deltas", CollectorAccuracySpecs.MissingReusedTokenAnchorRebasesThenRecoversAsync)
    ,("Ingestor serializes concurrent state for one session", CollectorAccuracySpecs.ConcurrentSessionUpdatesStayMonotonicAsync)
    ,("Snapshot and reconciliation share a per-path gate", CollectorAccuracySpecs.SnapshotAndReconciliationShareOnePathGateAsync)
    ,("Watcher and reconciliation publish one logical exact event", CollectorAccuracySpecs.WatcherAndReconciliationPublishOneLogicalExactEventAsync)
    ,("Legacy parentless sub-agents degrade lineage without degrading schema", CollectorAccuracySpecs.LegacySubAgentWithoutParentIsLineagePartialAsync)
    ,("Historical fork lineage schema alarms recover into partial lineage", CollectorAccuracySpecs.HistoricalForkLineageDiagnosticRecoversSchemaCompatibilityAsync)
    ,("Persisted schema degradation recovers after a clean current warm index", CollectorAccuracySpecs.PersistedSchemaDegradationRecoversAfterCleanWarmIndexAsync)
    ,("Current hard schema drift cannot be recovered by startup", CollectorAccuracySpecs.CurrentHardSchemaDriftRemainsDegradedAsync)
    ,("Collector persists optional schema warnings without parse failure", CollectorAccuracySpecs.OptionalSchemaWarningsPersistWithoutParseFailureAsync)
    ,("Concurrent copied metadata cannot split one session", CollectorAccuracySpecs.ConcurrentCopiedMetadataCannotSplitSessionAsync)
    ,("Tail scans without line one retain the filename session identity", CollectorAccuracySpecs.TailWithoutLineOneUsesCanonicalFilenameIdentityAsync)
    ,("Fresh databases keep session rows within canonical files", CollectorAccuracySpecs.FreshDatabaseHasAtMostOneSessionPerCanonicalFileAsync)
    ,("Live fork bootstrap excludes copied prefix without affecting normal sessions", CollectorAccuracySpecs.LiveForkBootstrapDeduplicatesCopiedPrefixAsync)
    ,("Zero-start fork children cannot seed exact deltas from a parent anchor", CollectorAccuracySpecs.ZeroStartForkChildCannotSeedFromParentAnchorAsync)
    ,("Normal startup orders warm files by recency with a stable path tie-break", CollectorAccuracySpecs.NormalStartupOrderingIsDeterministicAsync)
    ,("Collector lifecycle uses a fresh second scan before ghost eligibility", CollectorAccuracySpecs.SourceLifecycleSecondScanUsesFreshDiscoveryAsync)
    ,("Collector lifecycle requires two complete source scans before ghost eligibility", CollectorAccuracySpecs.SourceLifecycleRequiresTwoCompleteScansAsync)
    ,("Schema v4 replay trusts only the complete child-local copied-prefix boundary", CollectorAccuracySpecs.SchemaV4ReplayTrustsLocalChildBoundaryAsync)
    ,("Ordinary startup cannot promote a child-local copied-prefix boundary", CollectorAccuracySpecs.OrdinaryStartupCannotTrustLocalChildBoundaryAsync)
    ,("Schema v4 replay gaps fail closed before canonical child metadata", CollectorAccuracySpecs.SchemaV4ReplayGapsFailClosedAsync)
    ,("Interrupted schema v4 replay restarts from byte zero", CollectorAccuracySpecs.InterruptedSchemaV4ReplayRestartsFromZeroAsync)
    ,("Schema v4 replay cold maintenance bypasses the idle gate", CollectorAccuracySpecs.SchemaV4ReplayBypassesColdGateAsync)
    ,("Completed schema replay gates changed cold checks without rewriting checkpoints", CollectorAccuracySpecs.CompletedSchemaReplayReusesVerifiedCheckpointsAsync)
    ,("Schema v4 metadata replay repairs root identity without recounting tokens", CollectorAccuracySpecs.SchemaV4MetadataReplayRepairsRootWithoutRecountingAsync)
    ,("Schema v4 metadata replay preserves direct sub-agent identity as partial", CollectorAccuracySpecs.SchemaV4MetadataReplayPreservesSubAgentAsync)
    ,("Schema v4 metadata replay fails closed on a pre-canonical gap", CollectorAccuracySpecs.SchemaV4MetadataReplayFailsClosedBeforeCanonicalAsync)
    ,("Schema v4 metadata replay recovers a tail anchor behind a large compaction", CollectorAccuracySpecs.SchemaV4MetadataReplayRecoversAnchorBehindLargeCompactionAsync)
    ,("Schema v4 metadata replay rebases when an ordinary distant tail has no trusted anchor", CollectorAccuracySpecs.SchemaV4MetadataReplayMissingTailAnchorRebasesFirstAppendAsync)
    ,("Schema v4 metadata replay rejects a filename without canonical identity", CollectorAccuracySpecs.SchemaV4MetadataReplayRejectsNonCanonicalFilenameAsync)
    ,("Sparse parent snapshots cannot trust a stale live fork anchor", CollectorAccuracySpecs.SparseParentAnchorStaysPartialAsync)
    ,("Small incremental reads keep pre-canonical fork data provisional", CollectorAccuracySpecs.LateCanonicalForkMetadataStaysProvisionalAsync)
    ,("Stale parent anchors force a partial live fork rebase", CollectorAccuracySpecs.StaleParentAnchorFailsClosedAsync)
    ,("Large fork parent middle rewrites invalidate the persisted v2 anchor", CollectorAccuracySpecs.LargeForkParentMiddleRewriteFailsClosedAsync)
    ,("Collector fails closed after same-length rewrites in both counter directions", CollectorAccuracySpecs.SameLengthRewriteFailsClosedAsync)
    ,("Truncated trusted sources stay unknown after later appends", CollectorAccuracySpecs.TruncatedTrustedSourceStaysUnknownAfterAppendAsync)
    ,("Collector fails closed after large same-length middle rewrites", CollectorAccuracySpecs.LargeMiddleRewriteFailsClosedAsync)
    ,("Legacy continuity reuse avoids full-file migration and upgrades on append", CollectorAccuracySpecs.LegacyContinuityReuseDefersUpgradeUntilAppendAsync)
    ,("R46 P6 TelemetryIngestor evicts cold rollout states and resurrects appended lines equivalently", R46P6MemoryAndProcessSpecs.TelemetryIngestorColdEvictionAndResurrectionEquivalenceAsync)
    ,("R46 P6 TelemetryIngestor reconstruction retries after cancellation or transient SQLite failure and honors head-tail boundaries", R46P6MemoryAndProcessSpecs.TelemetryIngestorReconstructionRetryAndBoundarySpecsAsync)
    ,("R46 P6 CodexProcessMonitor excludes self app-server children without false-killing real Codex", R46P6MemoryAndProcessSpecs.ProcessMonitorExcludesSelfAppServerWithoutFalseKillsAsync)
    ,("Cross-harness orthogonal model, v12 sidecar tables, and 4-tier dedup", HarnessCoreAndDedupSpecs.RunAllAsync)
    ,("Cross-harness PR2: probe-first discovery keeps zero cost when uninstalled", HarnessDiscoveryAndWslSpecs.DiscoveryZeroCostAndProbeFirstAsync)
    ,("Cross-harness PR2: WSL2 resolver enforces registry allowlist and backoff", HarnessDiscoveryAndWslSpecs.WslResolverSecurityAndBackoffAsync)
    ,("Cross-harness PR2: path security gates and WSL root discovery", HarnessDiscoveryAndWslSpecs.PathGatesAndRootDiscoveryAsync)
    ,("Cross-harness PR2: OpenCode standalone SQLite and Gemini CLI collectors", LocalHarnessCollectorsSpecs.OpenCodeAndGeminiAsync)
    ,("Cross-harness PR2: Cline/Roo streaming and Cursor state.vscdb collectors", LocalHarnessCollectorsSpecs.ClineRooAndCursorAsync)
    ,("Cross-harness PR2: Aider, Continue, Goose, and probe-only collectors", LocalHarnessCollectorsSpecs.AiderContinueGooseAndProbesAsync)
};

// Apply --part=k/n after matching spec names.
if (!SpecSelection.TrySelect(allSpecs, args, "TokenScope.Core", out var specs))
{
    return 2;
}

var failures = new List<string>();
foreach (var spec in specs)
{
    try
    {
        await spec.Run();
        Console.WriteLine($"PASS {spec.Name}");
    }
    catch (Exception exception)
    {
        failures.Add(spec.Name + ": " + exception.Message);
        Console.WriteLine($"FAIL {spec.Name}");
        Console.WriteLine(exception);
    }
}

Console.WriteLine($"RESULT total={specs.Count} passed={specs.Count - failures.Count} failed={failures.Count}");
return failures.Count == 0 ? 0 : 1;

static async Task EstimatedHistoryReadModelIsConservativeAsync()
{
    var allocation = AccountingHistoryReadModel.AllocateUniformly(
        new TokenUsage(11, 7, 5, 3, 2, 13),
        bucketCount: 5);
    Expect(allocation.Count == 5, "Uniform allocation returned the wrong bucket count.");
    Expect(
        allocation.Sum(static item => item.InputTokens) == 11
        && allocation.Sum(static item => item.CachedInputTokens) == 7
        && allocation.Sum(static item => item.CacheWriteInputTokens) == 5
        && allocation.Sum(static item => item.OutputTokens) == 3
        && allocation.Sum(static item => item.ReasoningOutputTokens) == 2
        && allocation.Sum(static item => item.ReportedTotalTokens) == 13,
        "Uniform allocation did not conserve every token component.");

    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-estimated-read-model",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var databasePath = Path.Combine(directory, "estimated.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var localToday = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local).Date;
        var localYesterday = DateTime.SpecifyKind(
            localToday.AddDays(-1),
            DateTimeKind.Unspecified);
        var yesterdayStart = new DateTimeOffset(
            TimeZoneInfo.ConvertTimeToUtc(localYesterday, TimeZoneInfo.Local),
            TimeSpan.Zero);
        var todayStart = new DateTimeOffset(
            TimeZoneInfo.ConvertTimeToUtc(
                localYesterday.AddDays(1),
                TimeZoneInfo.Local),
            TimeSpan.Zero);
        var observedAt = yesterdayStart.AddHours(12);
        var earlierDayStart = new DateTimeOffset(
            TimeZoneInfo.ConvertTimeToUtc(
                localYesterday.AddDays(-1),
                TimeZoneInfo.Local),
            TimeSpan.Zero);
        var earlierObservedAt = earlierDayStart.AddHours(12);
        const string sessionId = "40000000-0000-0000-0000-000000000301";
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = sessionId,
                SourcePath = Path.Combine(directory, "estimated.jsonl"),
                LastEventAt = observedAt,
                TotalUsage = new TokenUsage(50, 0, 0, 0, 0, 50),
                LastUsage = new TokenUsage(50, 0, 0, 0, 0, 50),
                Coverage = "full_history",
                Provenance = ProvenanceGrade.LocalExact
            });
        await repository.InsertTokenSampleAsync(
            new TokenSample(
                "exact-estimate-boundary",
                "codex",
                sessionId,
                observedAt,
                new TokenUsage(50, 0, 0, 0, 0, 50),
                new TokenUsage(50, 0, 0, 0, 0, 50),
                IsBaseline: false,
                Provenance: ProvenanceGrade.LocalExact)
            {
                LogicalEventKey = "exact-estimate-boundary",
                TokenOrdinal = 1,
                SemanticFingerprint = "exact-estimate-boundary"
            });

        await using (var connection =
            new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText =
                """
                INSERT INTO token_samples (
                    event_key, provider, session_id, observed_at,
                    input_tokens, cached_input_tokens,
                    cache_write_input_tokens, output_tokens,
                    reasoning_output_tokens, total_tokens,
                    delta_input_tokens, delta_cached_input_tokens,
                    delta_cache_write_input_tokens, delta_output_tokens,
                    delta_reasoning_output_tokens, delta_total_tokens,
                    is_baseline, provenance, quality_epoch
                ) VALUES (
                    'legacy-estimate-boundary', 'codex', $session_id, $observed_at,
                    80, 10, 3, 20, 1, 101,
                    80, 10, 3, 20, 1, 101,
                    0, $legacy_unknown, $quality_epoch
                ), (
                    'legacy-estimate-earlier', 'codex', $session_id, $earlier_observed_at,
                    9, 0, 0, 0, 0, 7,
                    9, 0, 0, 0, 0, 7,
                    0, $legacy_unknown, $quality_epoch
                ), (
                    'legacy-estimate-invalid-negative', 'codex', $session_id, $observed_at,
                    17, 0, 0, 0, 0, 17,
                    -1, 0, 0, 0, 0, 17,
                    0, $legacy_unknown, $quality_epoch
                ), (
                    'legacy-estimate-baseline', 'codex', $session_id, $observed_at,
                    29, 0, 0, 0, 0, 29,
                    29, 0, 0, 0, 0, 29,
                    1, $legacy_unknown, $quality_epoch
                );
                """;
            insert.Parameters.AddWithValue("$session_id", sessionId);
            insert.Parameters.AddWithValue(
                "$observed_at",
                observedAt.UtcDateTime.ToString("O"));
            insert.Parameters.AddWithValue(
                "$earlier_observed_at",
                earlierObservedAt.UtcDateTime.ToString("O"));
            insert.Parameters.AddWithValue(
                "$legacy_unknown",
                TokenAccountingContract.LegacyUnknownAuditProvenance);
            insert.Parameters.AddWithValue(
                "$quality_epoch",
                TelemetryRepository.CurrentQualityEpoch);
            await insert.ExecuteNonQueryAsync();
        }

        var flow = await repository.GetTokenFlowSeriesRangeAsync(
            hours: 24,
            bucketMinutes: 60,
            includeEmptyBuckets: true,
            from: yesterdayStart,
            to: todayStart);
        Expect(
            flow.Points.Sum(static point => point.TotalTokens) == 50,
            "Estimated history contaminated the exact token-flow layer.");
        Expect(
            flow.Points.Sum(static point => point.EstimatedTotalTokens) == 101
            && flow.Points.Sum(static point => point.InclusiveTotalTokens) == 151,
            "Estimated token flow did not conserve the legacy total.");
        Expect(
            flow.Points.Any(static point => point.HasEstimatedSamples),
            "Estimated token flow did not expose its provenance layer.");
        Expect(
            flow.SchemaVersion == 4
            && flow.ExactCoverageStart == observedAt
            && flow.ExactCoverageEnd == observedAt
            && flow.EstimatedCoverageStart == earlierDayStart
            && flow.EstimatedCoverageEnd == observedAt.AddMinutes(1),
            "Exact and estimated token-flow coverage were not separated.");
        var fineFlow = await repository.GetTokenFlowSeriesRangeAsync(
            hours: 24,
            bucketMinutes: 5,
            includeEmptyBuckets: false,
            from: yesterdayStart,
            to: todayStart);
        Expect(
            fineFlow.Points.Sum(static point => point.EstimatedTotalTokens) == 101,
            "Estimated history changed totals across display resolutions.");
        var allHistory = await repository.GetTokenFlowSeriesRangeAsync(
            hours: 24,
            bucketMinutes: 60,
            includeEmptyBuckets: false,
            allHistory: true);
        Expect(
            allHistory.EffectiveFrom == earlierDayStart
            && allHistory.DatabaseCoverageStart == earlierDayStart
            && allHistory.ExactCoverageStart == observedAt
            && allHistory.EstimatedCoverageStart == earlierDayStart
            && allHistory.Points.Sum(
                static point => point.EstimatedTotalTokens) == 108
            && allHistory.Points.Sum(
                static point => point.EstimatedInputTokens) == 89,
            "Estimate-only early coverage was omitted from all-history mode.");
        var disjointMinute = await repository.GetTokenFlowSeriesRangeAsync(
            hours: 1,
            bucketMinutes: 60,
            includeEmptyBuckets: false,
            from: observedAt.AddMinutes(30),
            to: observedAt.AddMinutes(31));
        Expect(
            disjointMinute.Points.Sum(
                static point => point.EstimatedTotalTokens) == 0,
            "A coarse display bucket leaked estimate quanta outside the requested range.");

        var summary = await repository.GetUsageSummaryAsync(now);
        var yesterday = summary.Periods.Single(
            static period => period.Key == "yesterday");
        var lifetime = summary.Periods.Single(
            static period => period.Key == "lifetime");
        Expect(
            yesterday.Exact.ReportedTotalTokens == 50
            && yesterday.Estimated.ReportedTotalTokens == 101
            && yesterday.Inclusive.ReportedTotalTokens == 151
            && yesterday.HasEstimate,
            "Yesterday summary merged or lost exact and estimated totals.");
        Expect(
            lifetime.Exact.ReportedTotalTokens == 50
            && lifetime.Estimated.ReportedTotalTokens == 108
            && lifetime.Estimated.InputTokens == 89,
            "Lifetime summary did not preserve exact/estimated separation or excluded-row safety.");
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task Version2SourceContinuityFingerprintAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-continuity-v2",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, "large.jsonl");
    try
    {
        const int trailingBytes = 16 * 1024;
        var initialBytes = new byte[
            (SourceContinuityFingerprint.Version2BlockBytes * 3)
            + trailingBytes];
        for (var block = 0; block < 3; block++)
        {
            initialBytes.AsSpan(
                    block * SourceContinuityFingerprint.Version2BlockBytes,
                    SourceContinuityFingerprint.Version2BlockBytes)
                .Fill((byte)(0x11 * (block + 1)));
        }

        initialBytes.AsSpan(
                SourceContinuityFingerprint.Version2BlockBytes * 3,
                trailingBytes)
            .Fill(0x44);
        await File.WriteAllBytesAsync(path, initialBytes);

        var legacy =
            await SourceContinuityFingerprint
                .ComputeLegacyVersion1ForCompatibilityAsync(
                    path,
                    initialBytes.LongLength);
        Expect(
            SourceContinuityFingerprint.IsLegacyVersion1(legacy),
            "The compatibility fixture did not produce a v1 marker.");

        var initial =
            await SourceContinuityFingerprint.ComputeWithMetricsAsync(
                path,
                initialBytes.LongLength);
        Expect(
            SourceContinuityFingerprint.IsVersion2(initial.Fingerprint)
            && initial.BytesRead == initialBytes.LongLength
            && !initial.ReusedPrefix,
            "The initial v2 block proof was not a full deterministic build.");
        if (OperatingSystem.IsWindows())
        {
            // A verified tail can be extended once, and only by the same
            // generation of the same file. Verify the first block as well.
            const int suffix = 73;
            var offset = initialBytes.LongLength - suffix;
            var prev = await SourceContinuityFingerprint.ComputeAsync(path, offset);
            using var proof = new SourceContinuityFingerprint.VerifiedAppend();
            var verified = await SourceContinuityFingerprint.VerifyBeforeReadAsync(
                path, offset, prev, false, proof, default);
            Expect(verified.IsMatch && verified.BlocksVerified == 2,
                "Retaining the partial block skipped an edge verification.");
            await using var reader = RolloutLineReader.Open(path);
            var generation = reader.TryReadGeneration();
            var extended = await SourceContinuityFingerprint.UpdateAfterReadAsync(
                path, offset, prev, initialBytes.LongLength, proof, generation, default);
            Expect(extended.Fingerprint == initial.Fingerprint
                   && (generation is null || extended.BytesRead == suffix),
                "Extending a verified tail reread its prefix or changed its digest.");
            var retry = await SourceContinuityFingerprint.UpdateAfterReadAsync(
                path, offset, prev, initialBytes.LongLength, proof, generation, default);
            Expect(retry.Fingerprint == initial.Fingerprint && retry.BytesRead == trailingBytes,
                "A committed continuation must not be consumed twice.");

            var copy = Path.Combine(directory, "other.jsonl");
            var changed = initialBytes.ToArray();
            changed[^1024] ^= 1;
            await File.WriteAllBytesAsync(copy, changed);
            File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(path));
            using var replacement = new SourceContinuityFingerprint.VerifiedAppend();
            await SourceContinuityFingerprint.VerifyBeforeReadAsync(path, offset, prev, false, replacement, default);
            var afterReplacement = await SourceContinuityFingerprint.UpdateAfterReadAsync(
                copy, offset, prev, initialBytes.LongLength, replacement, generation, default);
            Expect(afterReplacement.BytesRead == trailingBytes && afterReplacement.Fingerprint != initial.Fingerprint
                   && afterReplacement.Fingerprint == await SourceContinuityFingerprint.ComputeAsync(copy, changed.Length),
                "A same-size replacement inherited the original partial block.");
        }

        // Reading an append must not allocate a full 1 MiB staging array.
        // MemoryStream keeps each iteration synchronous, excluding file I/O.
        const int split = SourceContinuityFingerprint.Version2BlockBytes * 2 - 4099;
        var prefix = await SourceContinuityFingerprint.ComputeAsync(path, split);
        using var source = new MemoryStream(initialBytes, writable: false);
        // The bounded pool may need to allocate once on cold start.
        using (await SourceContinuityFingerprint.CreateCaptureAsync(source, split, prefix)) { }
        var before = GC.GetAllocatedBytesForCurrentThread();
        var pending = SourceContinuityFingerprint.CreateCaptureAsync(source, split, prefix);
        Expect(pending.IsCompletedSuccessfully, "In-memory capture unexpectedly yielded.");
        using var captured = await pending;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Expect(captured.PrefixBytesRead == split % SourceContinuityFingerprint.Version2BlockBytes
               && captured.CreateFingerprint() == prefix && captured.CreateFingerprint() == prefix,
            "Reading a partial prefix must not consume the append state.");
        captured.Append(initialBytes.AsSpan(split, 4099));
        Expect(captured.CreateFingerprint() == await SourceContinuityFingerprint.ComputeAsync(path, split + 4099),
            "An exact block boundary changed the proof.");
        captured.Append(initialBytes.AsSpan(split + 4099));
        Expect(captured.CreateFingerprint() == initial.Fingerprint,
            "Appending across a second full block changed the proof.");
        Expect(allocated < SourceContinuityFingerprint.Version2BlockBytes,
            $"Capturing an existing partial prefix still allocated {allocated} bytes.");

        Expect(
            SourceContinuityFingerprint.RequiresFullPostReadVerification(
                0,
                initial.Fingerprint)
            && SourceContinuityFingerprint.RequiresFullPostReadVerification(
                initialBytes.LongLength,
                legacy)
            && !SourceContinuityFingerprint.RequiresFullPostReadVerification(
                initialBytes.LongLength,
                initial.Fingerprint),
            "Continuity verification did not reserve full scans for initial or legacy reads.");

        var appended = new byte[4096];
        Array.Fill(appended, (byte)0x55);
        await using (var append = new FileStream(
                         path,
                         FileMode.Append,
                         FileAccess.Write,
                         FileShare.ReadWrite | FileShare.Delete))
        {
            await append.WriteAsync(appended);
        }

        var newOffset = initialBytes.LongLength + appended.LongLength;
        var incremental = await SourceContinuityFingerprint.UpdateAsync(
            path,
            initialBytes.LongLength,
            initial.Fingerprint,
            newOffset);
        var rebuilt =
            await SourceContinuityFingerprint.ComputeWithMetricsAsync(
                path,
                newOffset);
        Expect(
            incremental.ReusedPrefix
            && incremental.BytesRead == trailingBytes + appended.LongLength
            && incremental.BytesRead < initialBytes.LongLength,
            "Normal append re-read the committed file instead of only the trailing partial block.");
        Expect(
            incremental.Fingerprint == rebuilt.Fingerprint,
            "Incremental and full v2 block proofs diverged.");

        var boundary = await SourceContinuityFingerprint.VerifyAsync(
            path,
            newOffset,
            incremental.Fingerprint,
            verifyAllBlocks: false);
        Expect(
            boundary.Status == SourceContinuityVerificationStatus.Match
            && boundary.BlocksVerified == 2
            && boundary.BytesRead < newOffset,
            "The trusted append verification did not stay bounded to edge blocks.");

        await using (var rewrite = new FileStream(
                         path,
                         FileMode.Open,
                         FileAccess.Write,
                         FileShare.ReadWrite | FileShare.Delete))
        {
            rewrite.Position =
                SourceContinuityFingerprint.Version2BlockBytes + 777;
            await rewrite.WriteAsync(new byte[] { 0xA5 });
        }

        var full = await SourceContinuityFingerprint.VerifyAsync(
            path,
            newOffset,
            incremental.Fingerprint,
            verifyAllBlocks: true);
        Expect(
            full.Status == SourceContinuityVerificationStatus.Mismatch,
            "A same-length rewrite in an interior v2 block was not detected.");

        var edgesOnly = await SourceContinuityFingerprint.VerifyAsync(
            path,
            newOffset,
            incremental.Fingerprint,
            verifyAllBlocks: false);
        Expect(
            edgesOnly.Status == SourceContinuityVerificationStatus.Match,
            "The fixture did not isolate its rewrite from append-path edge verification.");

        var legacyVerification = await SourceContinuityFingerprint.VerifyAsync(
            path,
            initialBytes.LongLength,
            legacy,
            verifyAllBlocks: true);
        Expect(
            legacyVerification.Status
            == SourceContinuityVerificationStatus.LegacyMatch,
            "A valid legacy marker was not accepted for controlled migration.");

        var malformed = await SourceContinuityFingerprint.VerifyAsync(
            path,
            newOffset,
            $"v2:{SourceContinuityFingerprint.Version2BlockBytes}:{newOffset}:not-base64",
            verifyAllBlocks: true);
        Expect(
            malformed.Status == SourceContinuityVerificationStatus.Invalid,
            "A malformed v2 marker did not fail closed.");
    }
    finally
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

static async Task ProjectIdentityResolutionAsync()
{
    var alpha = FixturePath.Rooted("Repos", "Alpha");
    var equivalentPaths = new[]
    {
        alpha + Path.DirectorySeparatorChar,
        FixturePath.Respelled(alpha),
        Path.Combine(alpha, ".")
    };
    var equivalent = equivalentPaths
        .Select(path => ProjectIdentityResolver.Resolve(path, "session-equivalent", "Alpha"))
        .ToArray();
    Expect(
        equivalent.Select(item => item.ProjectId).Distinct(StringComparer.Ordinal).Count() == 1,
        "Equivalent path spellings produced different project IDs.");
    Expect(
        OperatingSystem.IsWindows()
        == (ProjectIdentityResolver.Resolve(alpha.ToLowerInvariant(), "session-equivalent", "Alpha").ProjectId
            == equivalent[0].ProjectId),
        "Case has to join two spellings on Windows, and only there.");
    Expect(
        equivalent[0].ProjectId.StartsWith("p1:", StringComparison.Ordinal)
        && !equivalent[0].ProjectId.Contains("repos", StringComparison.OrdinalIgnoreCase)
        && !equivalent[0].ProjectId.Contains("alpha", StringComparison.OrdinalIgnoreCase),
        "The stable project ID is not an opaque p1 hash.");
    Expect(
        equivalent.All(item =>
            item.DisplayName == "Alpha"
            && item.Source == ProjectIdentityResolver.ObservedCwdSource
            && item.Confidence == ProjectIdentityResolver.LowConfidence),
        "An ordinary path did not retain its display name and honest provenance.");

    var sameLeafA = ProjectIdentityResolver.Resolve(
        FixturePath.Rooted("Team-A", "shared"),
        "session-team-a",
        "shared");
    var sameLeafB = ProjectIdentityResolver.Resolve(
        FixturePath.Rooted("Team-B", "shared"),
        "session-team-b",
        "shared");
    Expect(
        !string.Equals(sameLeafA.ProjectId, sameLeafB.ProjectId, StringComparison.Ordinal),
        "Projects with the same leaf under different roots were merged.");

    var genericLeaf = ProjectIdentityResolver.Resolve(
        FixturePath.Rooted("Work", "Meaningful", "code"),
        "session-generic",
        "code");
    var opaqueLeaf = ProjectIdentityResolver.Resolve(
        FixturePath.Rooted("Work", "Meaningful", "00000000-0000-4000-8000-00000000f001"),
        "session-opaque");
    var meaningfulRoot = ProjectIdentityResolver.Resolve(
        FixturePath.Rooted("Work", "Meaningful"),
        "session-meaningful");
    var anonymousLeaf = ProjectIdentityResolver.Resolve(
        FixturePath.Rooted("Work", "Meaningful", "anonymous"),
        "session-anonymous",
        FixturePath.Rooted("Work", "Meaningful", "anonymous"));
    Expect(
        genericLeaf.DisplayName == "Meaningful"
        && opaqueLeaf.DisplayName == "Meaningful"
        && anonymousLeaf.DisplayName == "Meaningful",
        "Generic, anonymous, opaque, or path-like labels did not fall back to the meaningful parent.");
    Expect(
        new[] { meaningfulRoot, genericLeaf, opaqueLeaf, anonymousLeaf }
            .Select(static item => item.ProjectId)
            .Distinct(StringComparer.Ordinal)
            .Count() == 1,
        "Generic/opaque child folders did not collapse to one meaningful project identity.");
    Expect(
        new[] { meaningfulRoot, genericLeaf, opaqueLeaf, anonymousLeaf }
            .Select(static item => item.ObservedPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() == 4,
        "Project identity normalization discarded the distinct observed path details.");

    var gitFixture = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-project-outer-git",
        Guid.NewGuid().ToString("N"));
    try
    {
        var outerWorkspace = Path.Combine(gitFixture, "outer-workspace");
        var nestedTokenScope = Path.Combine(outerWorkspace, "tokenscope");
        var nestedCode = Path.Combine(nestedTokenScope, "code");
        Directory.CreateDirectory(Path.Combine(outerWorkspace, ".git"));
        Directory.CreateDirectory(nestedCode);
        var nestedRootIdentity = ProjectIdentityResolver.Resolve(
            nestedTokenScope,
            "session-tokenscope-root");
        var nestedCodeIdentity = ProjectIdentityResolver.Resolve(
            nestedCode,
            "session-tokenscope-code");
        Expect(
            nestedCodeIdentity.DisplayName == "outer-workspace"
            && nestedCodeIdentity.ProjectId == nestedRootIdentity.ProjectId
            && nestedCodeIdentity.RepositoryId == nestedRootIdentity.RepositoryId
            && nestedCodeIdentity.Source == ProjectIdentityResolver.GitWorktreeSource
            && nestedCodeIdentity.Confidence == ProjectIdentityResolver.HighConfidence
            && string.Equals(
                nestedCodeIdentity.ObservedPath,
                Path.GetFullPath(nestedCode),
                StringComparison.OrdinalIgnoreCase),
            "Subdirectories of one Git worktree did not resolve to its repository root.");

        var manifestProject = Path.Combine(outerWorkspace, "manifest-project");
        var manifestProjectSource = Path.Combine(manifestProject, "src");
        Directory.CreateDirectory(manifestProjectSource);
        await File.WriteAllTextAsync(
            Path.Combine(manifestProject, "ManifestProject.sln"),
            string.Empty);
        var manifestIdentity = ProjectIdentityResolver.Resolve(
            manifestProjectSource,
            "session-manifest-project",
            "outer-workspace");
        Expect(
            manifestIdentity.DisplayName == "manifest-project"
            && manifestIdentity.CanonicalDisplayName == "manifest-project"
            && manifestIdentity.Source == ProjectIdentityResolver.ProjectManifestSource
            && manifestIdentity.Confidence == ProjectIdentityResolver.HighConfidence
            && manifestIdentity.ProjectId != nestedRootIdentity.ProjectId
            && manifestIdentity.WorktreeId == nestedRootIdentity.WorktreeId
            && manifestIdentity.RepositoryId == nestedRootIdentity.RepositoryId
            && string.Equals(
                manifestIdentity.ObservedPath,
                Path.GetFullPath(manifestProjectSource),
                StringComparison.OrdinalIgnoreCase),
            "A manifest-backed nested project was collapsed into its outer Git workspace.");

        var directoryBuildProject = Path.Combine(
            outerWorkspace,
            "directory-build-project");
        var directoryBuildSource = Path.Combine(directoryBuildProject, "src");
        Directory.CreateDirectory(directoryBuildSource);
        await File.WriteAllTextAsync(
            Path.Combine(directoryBuildProject, "Directory.Build.props"),
            "<Project />");
        var directoryBuildIdentity = ProjectIdentityResolver.Resolve(
            directoryBuildSource,
            "session-directory-build-project",
            "outer-workspace");
        Expect(
            directoryBuildIdentity.DisplayName == "directory-build-project"
            && directoryBuildIdentity.Source
                == ProjectIdentityResolver.ProjectManifestSource
            && directoryBuildIdentity.WorktreeId == nestedRootIdentity.WorktreeId
            && directoryBuildIdentity.RepositoryId == nestedRootIdentity.RepositoryId,
            "A Directory.Build.props project was collapsed into its outer Git workspace.");

        var pythonProject = Path.Combine(outerWorkspace, "python-project");
        Directory.CreateDirectory(pythonProject);
        await File.WriteAllTextAsync(
            Path.Combine(pythonProject, "requirements.txt"),
            "pytest");
        var pythonIdentity = ProjectIdentityResolver.Resolve(
            pythonProject,
            "session-python-project",
            "outer-workspace");
        Expect(
            pythonIdentity.DisplayName == "python-project"
            && pythonIdentity.Source
                == ProjectIdentityResolver.ProjectManifestSource
            && pythonIdentity.WorktreeId == nestedRootIdentity.WorktreeId,
            "A requirements.txt project was collapsed into its outer Git workspace.");

        var commonRepository = Path.Combine(gitFixture, "shared-repository");
        var commonGitDirectory = Path.Combine(commonRepository, ".git");
        var worktreeA = Path.Combine(gitFixture, "worktree-a");
        var worktreeB = Path.Combine(gitFixture, "worktree-b");
        var worktreeGitA = Path.Combine(commonGitDirectory, "worktrees", "a");
        var worktreeGitB = Path.Combine(commonGitDirectory, "worktrees", "b");
        Directory.CreateDirectory(worktreeGitA);
        Directory.CreateDirectory(worktreeGitB);
        Directory.CreateDirectory(Path.Combine(worktreeA, "src", "feature"));
        Directory.CreateDirectory(Path.Combine(worktreeB, "docs"));
        await File.WriteAllTextAsync(
            Path.Combine(worktreeA, ".git"),
            $"gitdir: {worktreeGitA}");
        await File.WriteAllTextAsync(
            Path.Combine(worktreeB, ".git"),
            $"gitdir: {worktreeGitB}");
        await File.WriteAllTextAsync(
            Path.Combine(worktreeGitA, "commondir"),
            "../..");
        await File.WriteAllTextAsync(
            Path.Combine(worktreeGitB, "commondir"),
            "../..");

        var linkedA = ProjectIdentityResolver.Resolve(
            Path.Combine(worktreeA, "src", "feature"),
            "session-worktree-a");
        var linkedB = ProjectIdentityResolver.Resolve(
            Path.Combine(worktreeB, "docs"),
            "session-worktree-b");
        Expect(
            linkedA.ProjectId != linkedB.ProjectId
            && linkedA.WorktreeId == linkedA.ProjectId
            && linkedB.WorktreeId == linkedB.ProjectId,
            "Linked worktrees were not kept as distinct execution scopes.");
        Expect(
            linkedA.RepositoryId is not null
            && linkedA.RepositoryId == linkedB.RepositoryId
            && linkedA.RepositoryDisplayName == "shared-repository"
            && linkedB.RepositoryDisplayName == "shared-repository",
            "Linked worktrees cannot be grouped through one canonical repository identity.");

        var namedProjectRoot = Path.Combine(gitFixture, "Alpha");
        var namedSiblingA = Path.Combine(namedProjectRoot, "src", "feature-a");
        var namedSiblingB = Path.Combine(namedProjectRoot, "tests", "feature-b");
        Directory.CreateDirectory(namedSiblingA);
        Directory.CreateDirectory(namedSiblingB);
        var namedA = ProjectIdentityResolver.Resolve(
            namedSiblingA,
            "session-named-sibling-a",
            "Alpha");
        var namedB = ProjectIdentityResolver.Resolve(
            namedSiblingB,
            "session-named-sibling-b",
            "Alpha");
        Expect(
            namedA.ProjectId == namedB.ProjectId
            && namedA.DisplayName == "Alpha"
            && namedB.DisplayName == "Alpha",
            "Explicit sibling paths under one named ancestor split into different project IDs.");

        var lateGitRoot = Path.Combine(gitFixture, "late-git-project");
        Directory.CreateDirectory(lateGitRoot);
        var beforeGit = ProjectIdentityResolver.Resolve(
            lateGitRoot,
            "session-late-git-before");
        Directory.CreateDirectory(Path.Combine(lateGitRoot, ".git"));
        var stillCached = ProjectIdentityResolver.Resolve(
            lateGitRoot,
            "session-late-git-cached");
        ProjectIdentityResolver.InvalidateCache(lateGitRoot);
        var afterGit = ProjectIdentityResolver.Resolve(
            lateGitRoot,
            "session-late-git-after");
        Expect(
            beforeGit.Source == ProjectIdentityResolver.ObservedCwdSource
            && stillCached.Source == ProjectIdentityResolver.ObservedCwdSource
            && afterGit.Source == ProjectIdentityResolver.GitWorktreeSource,
            "A negative project cache could not be explicitly refreshed after .git appeared.");

        // The paths of one query ask each folder once, and say what they say alone.
        var shared = Path.Combine(gitFixture, "shared-parents");
        var paths = new[] { "a", "a/b", "a/b/c", "a/b/d", "e/f", "e/g", "e/g/h", "with-manifest/x", "with-manifest/x/y" }
            .Select(name => Path.Combine(shared, name.Replace('/', Path.DirectorySeparatorChar)))
            .ToArray();
        foreach (var path in paths) Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(shared, "with-manifest", "package.json"), "{}");
        ProjectIdentity[] ResolveAll(ProjectIdentityResolver.FolderLookups? folders)
        {
            foreach (var path in paths) ProjectIdentityResolver.InvalidateCache(path);
            return paths.Select(path => ProjectIdentityResolver.Resolve(path, "session-shared", null, folders)).ToArray();
        }
        var folders = new ProjectIdentityResolver.FolderLookups();
        var alone = ResolveAll(null);
        Expect(
            ResolveAll(folders).SequenceEqual(alone)
            && alone.Count(static project => project.Source == ProjectIdentityResolver.ProjectManifestSource) == 2,
            "A query that asks each folder once named another project.");
        var above = 0;
        for (var folder = shared; folder is not null; folder = Path.GetDirectoryName(folder)) above++;
        Expect(
            folders.Asked >= 11 && folders.Asked <= 11 + above,
            $"The paths of one query asked {folders.Asked} times; there are {11 + above} folders.");
        File.WriteAllText(Path.Combine(shared, "e", "go.mod"), "module late");
        Expect(
            ResolveAll(new()).Count(static project => project.Source == ProjectIdentityResolver.ProjectManifestSource) == 5,
            "The next query did not see a new project file above its paths.");

        var genericGitRootA = Path.Combine(gitFixture, "generic-a", "code");
        var genericGitRootB = Path.Combine(gitFixture, "generic-b", "code");
        Directory.CreateDirectory(Path.Combine(genericGitRootA, ".git"));
        Directory.CreateDirectory(Path.Combine(genericGitRootB, ".git"));
        var genericGitA = ProjectIdentityResolver.Resolve(
            genericGitRootA,
            "session-generic-git-a");
        var genericGitB = ProjectIdentityResolver.Resolve(
            genericGitRootB,
            "session-generic-git-b");
        Expect(
            genericGitA.DisplayName.StartsWith(
                "Git worktree · ",
                StringComparison.Ordinal)
            && genericGitB.DisplayName.StartsWith(
                "Git worktree · ",
                StringComparison.Ordinal)
            && !string.Equals(
                genericGitA.DisplayName,
                genericGitB.DisplayName,
                StringComparison.Ordinal),
            "Generic Git roots remained visually indistinguishable.");
    }
    finally
    {
        Directory.Delete(gitFixture, recursive: true);
    }

    var unknownA = ProjectIdentityResolver.Resolve(null, "session-unknown-a");
    var unknownB = ProjectIdentityResolver.Resolve(null, "session-unknown-b");
    var nameOnlyA = ProjectIdentityResolver.Resolve(
        null,
        "session-name-only-a",
        "TokenScope");
    var nameOnlyB = ProjectIdentityResolver.Resolve(
        null,
        "session-name-only-b",
        "TokenScope");
    Expect(
        nameOnlyA.DisplayName == "TokenScope"
        && nameOnlyA.ProjectId == nameOnlyB.ProjectId
        && nameOnlyA.Source == ProjectIdentityResolver.SessionMetadataSource
        && nameOnlyA.Confidence == ProjectIdentityResolver.LowConfidence,
        "A valid project name was anonymized only because its path was unavailable.");
    Expect(
        unknownA.DisplayName.StartsWith("未归属 · ", StringComparison.Ordinal)
        && unknownA.Source == ProjectIdentityResolver.UnknownSource
        && unknownA.Confidence == ProjectIdentityResolver.UnknownConfidence,
        "Unknown project attribution is not explicit.");
    Expect(
        !string.Equals(unknownA.ProjectId, unknownB.ProjectId, StringComparison.Ordinal)
        && !string.Equals(
            unknownA.DisplayName,
            unknownB.DisplayName,
            StringComparison.Ordinal),
        "Unattributed sessions were merged or remained visually indistinguishable.");

}

static async Task NativeAndWebProjectIdentityConvergeAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-native-project-read-model",
        Guid.NewGuid().ToString("N"));
    var projectRoot = Path.Combine(directory, "manifest-project");
    var projectPath = Path.Combine(projectRoot, "src", "feature");
    Directory.CreateDirectory(projectPath);
    await File.WriteAllTextAsync(
        Path.Combine(projectRoot, "Directory.Build.props"),
        "<Project />");

    try
    {
        var repository = new TelemetryRepository(
            Path.Combine(directory, "native-read-model.db"));
        await repository.InitializeAsync();
        var observedAt = DateTimeOffset.UtcNow;
        const string sessionId = "native-project-contract";
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = sessionId,
                SourcePath = Path.Combine(directory, $"{sessionId}.jsonl"),
                ProjectPath = projectPath,
                ProjectName = "workspace",
                Model = "gpt-contract",
                StartedAt = observedAt.AddMinutes(-1),
                LastEventAt = observedAt,
                TotalUsage = TokenUsage.Empty,
                LastUsage = TokenUsage.Empty,
                ContextWindow = 200_000,
                Coverage = "canonical_metadata",
                Provenance = ProvenanceGrade.LocalExact
            });
        var canonicalProject = ProjectIdentityResolver.Resolve(
            projectPath,
            sessionId,
            "workspace");
        await repository.SetProjectAliasAsync(
            canonicalProject.ProjectId,
            "Native/Web shared alias");

        var webSession = (await repository.GetSessionsAsync(10))
            .Single(item => item.SessionId == sessionId);
        var sampler = new NativeTelemetrySampler(
            repository,
            new CodexProcessMonitor());
        var native = await sampler.GetSnapshotAsync(
            CancellationToken.None,
            TimeSpan.Zero);
        var webProject = webSession.Project;

        Expect(
            webProject is not null
            && native.Project.ProjectId == webProject.ProjectId
            && native.Project.DisplayName == webProject.DisplayName
            && native.Project.CanonicalDisplayName
                == webProject.CanonicalDisplayName
            && native.Project.Source == webProject.Source
            && native.Project.Confidence == webProject.Confidence
            && native.Project.RepositoryId == webProject.RepositoryId
            && native.Project.RepositoryDisplayName
                == webProject.RepositoryDisplayName
            && native.Project.WorktreeId == webProject.WorktreeId
            && native.Project.WorktreeDisplayName
                == webProject.WorktreeDisplayName
            && native.Project.ObservedPath == webProject.ObservedPath
            && native.Project.DisplayName == "Native/Web shared alias"
            && native.Project.DisplayAlias == "Native/Web shared alias",
            "Native recent-project identity diverged from the Web session read model.");
        Expect(
            native.Project.Source
                == ProjectIdentityResolver.ProjectManifestSource
            && native.Model == "gpt-contract",
            "The Core native read model did not resolve the fixture before rendering.");
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

static async Task SessionCatalogQueryAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-session-catalog",
        Guid.NewGuid().ToString("N"));
    var repositoryRoot = Path.Combine(directory, "catalog-repository");
    var projectPath = Path.Combine(repositoryRoot, "src", "feature");
    Directory.CreateDirectory(Path.Combine(repositoryRoot, ".git"));
    Directory.CreateDirectory(projectPath);
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "catalog.db"));
        await repository.InitializeAsync();
        var observedAt = DateTimeOffset.Parse("2026-07-26T08:00:00Z");
        const int sessionCount = 206;
        for (var index = 0; index < sessionCount; index++)
        {
            var total = index == 0 ? 1_000_000 : index;
            await repository.UpsertSessionAsync(
                new SessionSnapshot
                {
                    Provider = "codex",
                    SessionId = $"catalog-session-{index:D3}",
                    SourcePath = Path.Combine(directory, $"catalog-{index:D3}.jsonl"),
                    ProjectPath = projectPath,
                    ProjectName = "feature",
                    Model = index % 2 == 0 ? "gpt-even" : "gpt-odd",
                    SessionKind = index >= sessionCount - 2 ? "subagent" : "root",
                    AgentNickname = index == sessionCount - 2
                        ? "Zulu child"
                        : index == sessionCount - 1
                            ? "Alpha child"
                            : null,
                    StartedAt = observedAt.AddMinutes(index),
                    LastEventAt = observedAt.AddMinutes(index),
                    TotalUsage = new TokenUsage(total, 0, 0, 0, 0, total),
                    LastUsage = new TokenUsage(total, 0, 0, 0, 0, total)
                });
        }

        var identity = ProjectIdentityResolver.Resolve(
            projectPath,
            "catalog-session-000",
            "feature");
        Expect(
            identity.Source == ProjectIdentityResolver.GitWorktreeSource
            && identity.DisplayName == "catalog-repository"
            && identity.RepositoryId is not null,
            "Catalog fixture did not resolve through the Git root.");

        await repository.SetProjectAliasAsync(
            identity.RepositoryId!,
            "Research Catalog");
        Expect(
            await repository.AddSessionTagAsync(
                "codex",
                "catalog-session-000",
                "urgent"),
            "A session tag was not inserted.");
        Expect(
            await repository.AddProjectTagAsync(identity.RepositoryId!, "research"),
            "A repository-level project tag was not inserted.");
        Expect(
            await repository.InsertMessageAsync(
                new MessageObservation(
                    "catalog-prompt-preview",
                    "codex",
                    "catalog-session-000",
                    observedAt,
                    "user",
                    "ZZZ prompt preview must not become the sortable task title",
                    projectPath)),
            "The catalog prompt-preview fixture was not inserted.");
        await repository.UpsertOfficialSessionTitlesAsync(
            [
                new SessionTitleMetadata(
                    "codex",
                    "catalog-session-000",
                    "Official title retained behind the manual alias",
                    "codex_session_index",
                    observedAt.AddHours(1),
                    1),
                new SessionTitleMetadata(
                    "codex",
                    "catalog-session-001",
                    "ZZZ official title",
                    "codex_session_index",
                    observedAt.AddHours(1),
                    2)
            ],
            "codex_session_index");
        await repository.SetSessionManualAliasAsync(
            "codex",
            "catalog-session-000",
            "000 Manual title");
        await repository.SetSessionManualAliasAsync(
            "codex",
            "catalog-session-204",
            "000 Child manual title");

        var userTaskCatalog = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 20,
                Sort = "sessionId",
                Direction = "asc",
                TaskVisibility = "user"
            });
        var technicalCatalog = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 1000,
                Sort = "sessionId",
                Direction = "asc",
                TaskVisibility = "technical"
            });
        Expect(
            userTaskCatalog.Total == 2
            && userTaskCatalog.Items.Select(static item => item.SessionId)
                .SequenceEqual(
                    new[]
                    {
                        "catalog-session-000",
                        "catalog-session-001"
                    },
                    StringComparer.Ordinal)
            && userTaskCatalog.Items.All(
                static item => item.TaskVisibility == "user")
            && technicalCatalog.Total == sessionCount - 2
            && technicalCatalog.Items.All(
                static item =>
                    item.TaskVisibility.StartsWith(
                        "technical",
                        StringComparison.Ordinal)),
            "The catalog did not apply the shared user/technical task contract.");

        var titleSorted = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 3,
                Sort = "title",
                Direction = "asc",
                SessionKind = "root",
                TitleMode = "stable",
                IncludeDerivedTitle = true
            });
        Expect(
            titleSorted.Items[0].SessionId == "catalog-session-000"
            && titleSorted.Items[1].SessionId == "catalog-session-001"
            && titleSorted.Items[0].DisplayTitle == "000 Manual title"
            && titleSorted.Items[0].TitleProvenance == "manual_alias"
            && titleSorted.Items[0].OfficialTitle
                == "Official title retained behind the manual alias"
            && titleSorted.Items[0].OfficialTitleProvenance == "codex_session_index"
            && titleSorted.Items[0].OfficialTitleUpdatedAt == observedAt.AddHours(1)
            && titleSorted.Items[0].PromptPreview is not null,
            "Stable title sorting or independent official-title metadata is wrong.");

        foreach (var titleMode in new[] { "smart", "official" })
        {
            var officialTitleSorted = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 3,
                    Sort = "title",
                    Direction = "asc",
                    SessionKind = "root",
                    TitleMode = titleMode
                });
            Expect(
                officialTitleSorted.Items[0].SessionId == "catalog-session-000"
                && officialTitleSorted.Items[1].SessionId == "catalog-session-002",
                $"{titleMode} title sorting did not use manual alias, official title, then ID; "
                + $"actual={string.Join(",", officialTitleSorted.Items.Select(item => item.SessionId))}.");
        }

        foreach (var titleMode in new[] { "smart", "stable", "official" })
        {
            var childTitleSorted = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 3,
                    Sort = "title",
                    Direction = "asc",
                    SessionKind = "subagent",
                    TitleMode = titleMode
                });
            Expect(
                childTitleSorted.Total == 2
                && childTitleSorted.Items.Select(item => item.SessionId).SequenceEqual(
                    new[] { "catalog-session-204", "catalog-session-205" },
                    StringComparer.Ordinal),
                $"Child title sorting ignored the manual-alias precedence in {titleMode} mode.");
            Expect(
                childTitleSorted.Items[0].DisplayTitle == "000 Child manual title"
                && childTitleSorted.Items[0].TitleProvenance == "manual_alias",
                $"Child manual-title metadata was not preserved in {titleMode} mode.");
        }

        var stableOfficialFilter = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Filter = "ZZZ official title",
                TitleMode = "stable",
                IncludeDerivedTitle = true
            });
        var smartOfficialFilter = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Filter = "ZZZ official title",
                TitleMode = "smart",
                IncludeDerivedTitle = true
            });
        var smartPromptFilter = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Filter = "ZZZ prompt preview",
                TitleMode = "smart",
                IncludeDerivedTitle = true
            });
        var detailedPromptFilter = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Filter = "ZZZ prompt preview",
                TitleMode = "official",
                IncludeDerivedTitle = true
            });
        var stableChildFilter = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Filter = "Alpha child",
                TitleMode = "stable",
                IncludeDerivedTitle = true
            });
        Expect(
            stableOfficialFilter.Total == 0
            && smartOfficialFilter.Total == 1
            && smartOfficialFilter.Items[0].SessionId == "catalog-session-001",
            "Official-title filtering did not follow the visible title mode.");
        Expect(
            smartPromptFilter.Total == 0
            && detailedPromptFilter.Total == 1
            && detailedPromptFilter.Items[0].SessionId == "catalog-session-000",
            "Prompt filtering leaked into a mode where prompt context is hidden.");
        Expect(
            stableChildFilter.Total == 1
            && stableChildFilter.Items[0].SessionId == "catalog-session-205",
            "A visible child nickname was not searchable in stable mode.");

        var sorted = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 5,
                Sort = "totalTokens",
                Direction = "desc"
            });
        Expect(
            sorted.Total == sessionCount
            && sorted.Items.Count == 5
            && sorted.Items[0].SessionId == "catalog-session-000"
            && sorted.Items[0].TotalUsage.ReportedTotalTokens == 1_000_000,
            "Server-side token sorting was bounded by the most recent 200 sessions.");
        Expect(
            sorted.Items.All(item => item.ProjectName == "Research Catalog")
            && sorted.Items.All(item => item.Project?.DisplayAlias == "Research Catalog")
            && sorted.Items.All(item => item.Project?.WorktreeDisplayAlias is null)
            && sorted.Items.All(
                item => item.Project?.RepositoryDisplayAlias == "Research Catalog")
            && sorted.Items.All(item => item.Tags.Contains("research")),
            "Repository-only alias metadata or inherited project tags were not applied.");

        await repository.SetProjectAliasAsync(
            identity.ProjectId,
            "Feature Worktree");
        var doublyAliased = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 1,
                ProjectId = identity.ProjectId,
                Sort = "sessionId",
                Direction = "asc"
            });
        var doublyAliasedProject = doublyAliased.Items.Single().Project;
        Expect(
            doublyAliasedProject?.DisplayAlias == "Feature Worktree"
            && doublyAliasedProject.WorktreeDisplayAlias == "Feature Worktree"
            && doublyAliasedProject.RepositoryDisplayAlias == "Research Catalog",
            "Catalog did not retain both alias layers or prefer the worktree alias.");

        var urgent = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 10,
                FilterTag = "urgent",
                Sort = "sessionId",
                Direction = "asc"
            });
        Expect(
            urgent.Total == 1
            && urgent.Items.Single().SessionId == "catalog-session-000"
            && urgent.Items.Single().Tags.SequenceEqual(
                new[] { "research", "urgent" },
                StringComparer.OrdinalIgnoreCase),
            "Explicit session tag filtering or deterministic tag ordering is wrong.");

        var taggedFirst = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 3,
                Sort = "tag",
                SortTag = "urgent",
                Direction = "desc"
            });
        Expect(
            taggedFirst.Total == sessionCount
            && taggedFirst.Items[0].SessionId == "catalog-session-000",
            "Tag-presence descending sort filtered the catalog or did not put matches first.");

        var taggedLast = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Offset = sessionCount - 1,
                Limit = 1,
                Sort = "tag",
                SortTag = "urgent",
                Direction = "asc"
            });
        Expect(
            taggedLast.Total == sessionCount
            && taggedLast.Items.Single().SessionId == "catalog-session-000",
            "Tag-presence ascending sort did not put matches after non-matches.");

        var tagSummaries = await repository.GetTagSummariesAsync();
        Expect(
            tagSummaries.Any(item =>
                item.Tag == "urgent"
                && item.SessionCount == 1
                && item.ProjectCount == 0),
            "Global tag index did not include the session tag.");

        var repositorySessions = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Offset = 200,
                Limit = 10,
                ProjectId = identity.RepositoryId,
                Model = "gpt-even",
                Sort = "sessionId",
                Direction = "asc"
            });
        Expect(
            repositorySessions.Total == sessionCount / 2
            && repositorySessions.Items.Count == 0,
            "Repository grouping, model filtering, or offset pagination is wrong.");
        var finalPage = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Offset = 100,
                Limit = 10,
                ProjectId = identity.RepositoryId,
                Model = "gpt-even",
                Sort = "sessionId",
                Direction = "asc"
            });
        Expect(
            finalPage.Total == sessionCount / 2
            && finalPage.Items.Count == 3
            && finalPage.Items[0].SessionId == "catalog-session-200",
            "Global pagination did not operate over the fully filtered result set.");

        Expect(
            await repository.RemoveSessionTagAsync(
                "codex",
                "catalog-session-000",
                "URGENT"),
            "Session tag removal was not case-insensitive.");
        Expect(
            await repository.DeleteProjectAliasAsync(identity.ProjectId),
            "Worktree alias was not removed.");
        Expect(
            await repository.DeleteProjectAliasAsync(identity.RepositoryId!),
            "Repository alias was not removed.");

        var manifestRoot = Path.Combine(repositoryRoot, "manifest-project");
        var manifestSource = Path.Combine(manifestRoot, "src");
        Directory.CreateDirectory(manifestSource);
        await File.WriteAllTextAsync(
            Path.Combine(manifestRoot, "ManifestProject.sln"),
            string.Empty);
        var manifestIdentity = ProjectIdentityResolver.Resolve(
            manifestSource,
            "catalog-manifest-session",
            identity.DisplayName);
        Expect(
            manifestIdentity.Source == ProjectIdentityResolver.ProjectManifestSource
            && manifestIdentity.WorktreeId == identity.WorktreeId
            && manifestIdentity.RepositoryId == identity.RepositoryId,
            "Nested manifest catalog fixture did not retain its outer Git scopes.");
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = "catalog-manifest-session",
                SourcePath = Path.Combine(directory, "catalog-manifest.jsonl"),
                ProjectPath = manifestSource,
                ProjectName = identity.DisplayName,
                Model = "gpt-manifest",
                StartedAt = observedAt.AddDays(1),
                LastEventAt = observedAt.AddDays(1),
                TotalUsage = TokenUsage.Empty
            });
        await repository.SetProjectAliasAsync(
            manifestIdentity.ProjectId,
            "Manifest Project Alias");
        await repository.SetProjectAliasAsync(
            manifestIdentity.WorktreeId!,
            "Outer Worktree Alias");
        await repository.SetProjectAliasAsync(
            manifestIdentity.RepositoryId!,
            "Repository Alias");
        await repository.AddProjectTagAsync(
            manifestIdentity.WorktreeId!,
            "outer-scope");
        foreach (var scopeId in new[]
                 {
                     manifestIdentity.ProjectId,
                     manifestIdentity.WorktreeId!,
                     manifestIdentity.RepositoryId!
                 })
        {
            var manifestPage = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 5,
                    ProjectId = scopeId,
                    FilterTag = "outer-scope",
                    Model = "gpt-manifest"
                });
            var manifestProject = manifestPage.Items.Single().Project;
            Expect(
                manifestProject?.DisplayName == "Manifest Project Alias"
                && manifestProject.DisplayAlias == "Manifest Project Alias"
                && manifestProject.WorktreeDisplayAlias == "Outer Worktree Alias"
                && manifestProject.RepositoryDisplayAlias == "Repository Alias"
                && manifestProject.Tags.Contains("outer-scope"),
                "Manifest project catalog lost project/worktree/repository aliases or tags.");
        }
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task VisibleTaskActivityAccountingAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-visible-task-activity",
        Guid.NewGuid().ToString("N"));
    var archiveDirectory = Path.Combine(directory, "archived_sessions");
    Directory.CreateDirectory(archiveDirectory);
    try
    {
        var repository = new TelemetryRepository(
            Path.Combine(directory, "task-activity.db"));
        await repository.InitializeAsync();
        var observedAt = DateTimeOffset.Parse("2026-08-07T12:00:00Z");
        const string parentId = "71000000-0000-0000-0000-000000000001";
        const string forkId = "71000000-0000-0000-0000-000000000002";
        const string archivedId = "71000000-0000-0000-0000-000000000003";
        const string technicalId = "71000000-0000-0000-0000-000000000004";
        const string aliasedTechnicalId = "71000000-0000-0000-0000-000000000005";

        async Task AddSessionAsync(
            string sessionId,
            string sourcePath,
            long cumulativeTokens,
            long exactDelta,
            int ordinal,
            string sessionKind = "root",
            string? parentSessionId = null)
        {
            var at = observedAt.AddMinutes(ordinal);
            await repository.UpsertSessionAsync(
                new SessionSnapshot
                {
                    Provider = "codex",
                    SessionId = sessionId,
                    SourcePath = sourcePath,
                    ProjectPath = directory,
                    ProjectName = "task-activity",
                    Model = "gpt-test",
                    SessionKind = sessionKind,
                    ParentSessionId = parentSessionId,
                    ThreadSource = sessionKind == "root" ? "user" : "subagent",
                    StartedAt = at,
                    LastEventAt = at,
                    TotalUsage = new TokenUsage(
                        cumulativeTokens,
                        0,
                        0,
                        0,
                        0,
                        cumulativeTokens),
                    LastUsage = new TokenUsage(
                        cumulativeTokens,
                        0,
                        0,
                        0,
                        0,
                        cumulativeTokens),
                    Coverage = "full_history",
                    Provenance = ProvenanceGrade.LocalExact
                });
            var delta = new TokenUsage(exactDelta, 0, 0, 0, 0, exactDelta);
            Expect(
                await repository.InsertTokenSampleAsync(
                    new TokenSample(
                        $"task-activity-raw-{ordinal}",
                        "codex",
                        sessionId,
                        at,
                        new TokenUsage(
                            cumulativeTokens,
                            0,
                            0,
                            0,
                            0,
                            cumulativeTokens),
                        delta,
                        IsBaseline: false,
                        Provenance: ProvenanceGrade.LocalExact)
                    {
                        LogicalEventKey = $"task-activity-logical-{ordinal}",
                        TokenOrdinal = ordinal,
                        SemanticFingerprint = $"task-activity-fingerprint-{ordinal}"
                    }),
                $"Exact task-activity fixture {ordinal} was not inserted.");
        }

        await AddSessionAsync(
            parentId,
            Path.Combine(directory, "parent.jsonl"),
            cumulativeTokens: 1_000,
            exactDelta: 100,
            ordinal: 1);
        await AddSessionAsync(
            forkId,
            Path.Combine(directory, "fork.jsonl"),
            cumulativeTokens: 1_025,
            exactDelta: 25,
            ordinal: 2,
            sessionKind: "fork",
            parentSessionId: parentId);
        await AddSessionAsync(
            archivedId,
            Path.Combine(archiveDirectory, $"rollout-{archivedId}.jsonl"),
            cumulativeTokens: 40,
            exactDelta: 40,
            ordinal: 3);
        await AddSessionAsync(
            technicalId,
            Path.Combine(directory, "technical.jsonl"),
            cumulativeTokens: 10,
            exactDelta: 10,
            ordinal: 4,
            sessionKind: "subagent",
            parentSessionId: parentId);
        await AddSessionAsync(
            aliasedTechnicalId,
            Path.Combine(directory, "aliased-technical.jsonl"),
            cumulativeTokens: 7,
            exactDelta: 7,
            ordinal: 5,
            sessionKind: "subagent",
            parentSessionId: parentId);

        await repository.UpsertOfficialSessionTitlesAsync(
            [
                new SessionTitleMetadata(
                    "codex",
                    parentId,
                    "Parent visible task",
                    "codex_session_index",
                    observedAt.AddHours(1),
                    1),
                new SessionTitleMetadata(
                    "codex",
                    forkId,
                    "Fork became primary",
                    "codex_session_index",
                    observedAt.AddHours(1),
                    2),
                new SessionTitleMetadata(
                    "codex",
                    archivedId,
                    "Archived visible task",
                    "codex_session_index",
                    observedAt.AddHours(1),
                    3)
            ],
            "codex_session_index");
        await repository.SetSessionManualAliasAsync(
            "codex",
            aliasedTechnicalId,
            "Local alias must not create a visible Codex task");

        var page = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 20,
                Sort = "sessionId",
                Direction = "asc",
                CatalogScope = "all",
                TaskVisibility = "technical",
                IncludeHistoricalGhosts = true,
                VisibleTitledOnly = true
            });

        Expect(
            page.Scope == "current"
            && page.Total == 2
            && page.Items.Select(static item => item.SessionId).SequenceEqual(
                new[] { parentId, forkId },
                StringComparer.Ordinal)
            && page.Items.All(
                static item => item.SourceScope == "active"
                    && item.OfficialTitleProvenance == "codex_session_index"),
            "The task-activity page did not isolate active Codex-visible titles.");
        Expect(
            page.Items.Single(item => item.SessionId == parentId).ExactDeltaTokens == 100
            && page.Items.Single(item => item.SessionId == forkId).ExactDeltaTokens == 25,
            "A titled fork inherited its parent's cumulative usage or lost its own delta.");
        Expect(
            page.ArchivedAndOther is
            {
                ExactDeltaTokens: 57,
                ArchivedExactDeltaTokens: 40,
                OtherExactDeltaTokens: 17,
                ArchivedConversationCount: 1,
                OtherActivityCount: 2
            },
            "Archived and invisible activity was not conserved into one exact summary.");
        Expect(
            page.Items.Sum(static item => item.ExactDeltaTokens ?? 0)
                + page.ArchivedAndOther!.ExactDeltaTokens
                == 182,
            "Visible rows plus the hidden aggregate did not conserve exact usage once.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

static async Task HistoricalGhostVisibilityAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-historical-ghosts",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var repository = new TelemetryRepository(
            Path.Combine(directory, "historical-ghosts.db"));
        await repository.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var visibleLastEventAt = now.AddDays(-9);
        var ghostLastEventAt = now.AddDays(-8);

        SessionSnapshot Snapshot(
            string sessionId,
            string sessionKind = "subagent",
            string coverage = "fork_partial",
            string? parentSessionId = null,
            DateTimeOffset? lastEventAt = null)
        {
            var observedAt = lastEventAt ?? visibleLastEventAt;
            return new SessionSnapshot
            {
                Provider = "codex",
                SessionId = sessionId,
                SourcePath = Path.Combine(directory, sessionId + ".jsonl"),
                ParentSessionId = parentSessionId,
                SessionKind = sessionKind,
                ThreadSource = sessionKind == "root" ? "user" : "subagent",
                Coverage = coverage,
                ProjectPath = directory,
                ProjectName = "lifecycle-fixture",
                Model = "gpt-test",
                StartedAt = observedAt,
                LastEventAt = observedAt,
                TotalUsage = new TokenUsage(10, 0, 0, 0, 0, 10),
                LastUsage = new TokenUsage(10, 0, 0, 0, 0, 10)
            };
        }

        var fixtures = new[]
        {
            Snapshot(
                "ghost-empty",
                parentSessionId: "root-empty",
                lastEventAt: ghostLastEventAt),
            Snapshot("root-empty", sessionKind: "root"),
            Snapshot("child-token"),
            Snapshot("child-title"),
            Snapshot("child-tag"),
            Snapshot("child-parent", parentSessionId: "root-empty"),
            Snapshot(
                "child-evidence",
                coverage: "canonical_metadata",
                parentSessionId: "child-parent")
        };
        foreach (var fixture in fixtures)
        {
            await repository.UpsertSessionAsync(fixture);
        }

        var lifecycleTotal = new TokenUsage(10, 0, 0, 0, 0, 10);
        var lifecycleDelta = new TokenUsage(2, 0, 0, 0, 0, 2);
        Expect(
            await repository.InsertTokenSampleAsync(
                new TokenSample(
                    "lifecycle-token",
                    "codex",
                    "child-token",
                    visibleLastEventAt,
                    lifecycleTotal,
                    lifecycleDelta,
                    false,
                    ProvenanceGrade.LocalExact)
                {
                    LogicalEventKey = EventKeyFactory.CreateLogicalToken(
                        "codex",
                        "child-token",
                        0),
                    TokenOrdinal = 0,
                    SemanticFingerprint =
                        EventKeyFactory.CreateTokenSemanticFingerprint(
                            visibleLastEventAt,
                            lifecycleTotal,
                            lifecycleDelta,
                            null)
                }),
            "Lifecycle token evidence was not inserted.");
        await repository.UpsertOfficialSessionTitlesAsync(
            [
                new SessionTitleMetadata(
                    "codex",
                    "child-title",
                    "Protected official title",
                    "codex_session_index",
                    visibleLastEventAt,
                    1)
            ],
            "codex_session_index");
        Expect(
            await repository.AddSessionTagAsync("codex", "child-tag", "keep"),
            "Lifecycle tag evidence was not inserted.");

        await repository.RefreshSourceLifecycleAsync(
            "codex",
            [],
            scanComplete: true,
            now);
        var lifecycle = await repository.RefreshSourceLifecycleAsync(
            "codex",
            [],
            scanComplete: true,
            now);
        Expect(
            lifecycle.EligibleGhostSessions == 1,
            "The strict lifecycle predicate did not isolate exactly one empty shell.");

        var defaultCatalog = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 20,
                Sort = "sessionId",
                Direction = "asc",
                IncludeHistoricalGhosts = false
            });
        var completeCatalog = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 20,
                Sort = "sessionId",
                Direction = "asc",
                IncludeHistoricalGhosts = true
            });
        Expect(
            defaultCatalog.Total == 6
            && defaultCatalog.Items.All(item => item.SessionId != "ghost-empty")
            && completeCatalog.Total == 7
            && completeCatalog.Items.Any(item => item.SessionId == "ghost-empty"),
            "Historical-shell visibility was not default-hidden and reversibly restored.");
        Expect(
            defaultCatalog.Items.Any(item => item.SessionId == "root-empty")
            && defaultCatalog.Items.Any(item => item.SessionId == "child-token")
            && defaultCatalog.Items.Any(item => item.SessionId == "child-title")
            && defaultCatalog.Items.Any(item => item.SessionId == "child-tag")
            && defaultCatalog.Items.Any(item => item.SessionId == "child-parent")
            && defaultCatalog.Items.Any(item => item.SessionId == "child-evidence"),
            "A root or evidence-bearing lifecycle fixture was hidden.");
        Expect(
            defaultCatalog.Items.Single(item => item.SessionId == "root-empty")
                .ChildSessionCount == 1
            && completeCatalog.Items.Single(item => item.SessionId == "root-empty")
                .ChildSessionCount == 2
            && defaultCatalog.Items.Single(item => item.SessionId == "child-parent")
                .ChildSessionCount == 1,
            "Default child counts included a hidden shell or removed a protected child.");

        var overview = await repository.GetOverviewAsync(
            sessionLimit: 20,
            historyHours: 24);
        Expect(
            overview.Codex.IndexedSessions == 1
            && overview.Codex.ChildSessionCount == 5
            && overview.Codex.ActiveChildSessionCount == 0
            && overview.Codex.TotalIndexedTokens == 2
            && overview.Codex.CumulativeSnapshotTokens == 60
            && overview.Codex.LastObservedAt == visibleLastEventAt
            && overview.ActiveSessions.All(item => item.SessionId != "ghost-empty"),
            "Provider overview projections were inflated by a hidden historical shell.");
        var activityDays = await repository.GetSessionActivityDaysAsync(30);
        Expect(
            activityDays.Sum(item => item.SessionCount) == 1
            && activityDays.Sum(item => item.TechnicalTaskCount) == 3
            && activityDays.Sum(item => item.AuxiliarySessionCount) == 2,
            "Task activity did not collapse visible descendants or exclude the hidden historical shell.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task SourceLifecycleSkipsUnchangedWritesAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-source-lifecycle-write-budget",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var databasePath = Path.Combine(directory, "lifecycle-write-budget.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var sourcePath = Path.Combine(directory, "session.jsonl");
        var now = DateTimeOffset.UtcNow;
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = "lifecycle-write-budget",
                SourcePath = sourcePath,
                SessionKind = "root",
                ThreadSource = "user",
                StartedAt = now,
                LastEventAt = now,
                Coverage = "canonical_metadata",
                Provenance = ProvenanceGrade.LocalExact
            });

        await using var connection =
            new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={databasePath}");
        await connection.OpenAsync();
        await using (var installAudit = connection.CreateCommand())
        {
            installAudit.CommandText =
                """
                CREATE TABLE lifecycle_update_audit (
                    sequence INTEGER PRIMARY KEY AUTOINCREMENT
                );
                CREATE TRIGGER lifecycle_update_audit_au
                AFTER UPDATE ON source_lifecycle BEGIN
                    INSERT INTO lifecycle_update_audit(sequence) VALUES(NULL);
                END;
                """;
            await installAudit.ExecuteNonQueryAsync();
        }

        async Task<long> UpdateCountAsync()
        {
            await using var count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM lifecycle_update_audit;";
            return Convert.ToInt64(await count.ExecuteScalarAsync());
        }

        await repository.RefreshSourceLifecycleAsync(
            "codex",
            [sourcePath],
            scanComplete: true,
            now.AddMinutes(1));
        Expect(
            await UpdateCountAsync() == 0,
            "An unchanged present source was rewritten during lifecycle refresh.");

        await repository.RefreshSourceLifecycleAsync(
            "codex",
            [],
            scanComplete: true,
            now.AddMinutes(2));
        await repository.RefreshSourceLifecycleAsync(
            "codex",
            [],
            scanComplete: true,
            now.AddMinutes(3));
        Expect(
            await UpdateCountAsync() == 2,
            "The two required missing confirmations were not recorded exactly once each.");

        await repository.RefreshSourceLifecycleAsync(
            "codex",
            [],
            scanComplete: true,
            now.AddMinutes(4));
        Expect(
            await UpdateCountAsync() == 2,
            "A confirmed missing source kept rewriting the same lifecycle state.");

        await repository.RefreshSourceLifecycleAsync(
            "codex",
            [sourcePath],
            scanComplete: true,
            now.AddMinutes(5));
        await repository.RefreshSourceLifecycleAsync(
            "codex",
            [sourcePath],
            scanComplete: true,
            now.AddMinutes(6));
        Expect(
            await UpdateCountAsync() == 3,
            "Present recovery was not one state transition followed by a no-op refresh.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task CurrentSchemaStartupSkipsMigrationReplayAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-current-schema-startup",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var databasePath = Path.Combine(directory, "current-schema.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        await using (var connection =
                     new Microsoft.Data.Sqlite.SqliteConnection(
                         $"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var blocker = connection.CreateCommand();
            blocker.CommandText =
                """
                CREATE TRIGGER reject_replayed_schema_initialization
                BEFORE INSERT ON history_fingerprint_v10_meta
                BEGIN
                    SELECT RAISE(ABORT, 'schema initialization replayed');
                END;
                """;
            await blocker.ExecuteNonQueryAsync();
        }

        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task ProjectPathEvidenceOrderingAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-project-evidence",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "project-evidence.db"));
        await repository.InitializeAsync();
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        const string sessionId = "10000000-0000-0000-0000-000000000001";
        var sourcePath =
            $"rollout-2026-07-26T02-00-00-{sessionId}.jsonl";

        await IngestMetadataAsync(
            ingestor,
            sourcePath,
            TurnContextLine("2026-07-26T02:10:00Z", FixturePath.Rooted("turn-context-newer")));
        Expect(
            ingestor.GetSessionSnapshot(sourcePath)?.ProjectPath == FixturePath.Rooted("turn-context-newer"),
            "Initial turn_context cwd was not retained.");

        await IngestMetadataAsync(
            ingestor,
            sourcePath,
            SessionMetaLine(
                "2026-07-26T02:00:00Z",
                sessionId,
                FixturePath.Rooted("canonical-session")));
        Expect(
            ingestor.GetSessionSnapshot(sourcePath)?.ProjectPath == FixturePath.Rooted("canonical-session"),
            "Canonical session_meta did not override a newer lower-rank turn_context.");

        await IngestMetadataAsync(
            ingestor,
            sourcePath,
            TurnContextLine("2026-07-26T03:00:00Z", FixturePath.Rooted("late-turn-context")));
        await IngestMetadataAsync(
            ingestor,
            sourcePath,
            SessionMetaLine(
                "2026-07-26T01:00:00Z",
                sessionId,
                FixturePath.Rooted("older-session-meta")));
        Expect(
            ingestor.GetSessionSnapshot(sourcePath)?.ProjectPath == FixturePath.Rooted("canonical-session"),
            "A lower-rank or older same-rank observation rewrote the canonical cwd.");

        await IngestMetadataAsync(
            ingestor,
            sourcePath,
            SessionMetaLine(
                "2026-07-26T04:00:00Z",
                sessionId,
                FixturePath.Rooted("newer-session-meta")));
        Expect(
            ingestor.GetSessionSnapshot(sourcePath)?.ProjectPath == FixturePath.Rooted("newer-session-meta"),
            "A newer same-rank canonical cwd was not retained.");
        var storedSession = (await repository.GetSessionsAsync(10))
            .Single(item => item.SessionId == sessionId);
        Expect(
            storedSession.Project?.ProjectId.StartsWith("p1:", StringComparison.Ordinal) == true
            && storedSession.Project.DisplayName == "newer-session-meta"
            && storedSession.ProjectName == storedSession.Project.DisplayName
            && storedSession.ProjectPath == FixturePath.Rooted("newer-session-meta"),
            "Session reads did not attach the unified project identity while retaining path detail.");

        const string tieA = "20000000-0000-0000-0000-000000000001";
        const string tieB = "20000000-0000-0000-0000-000000000002";
        var tieSourceA = $"rollout-2026-07-26T02-00-00-{tieA}.jsonl";
        var tieSourceB = $"rollout-2026-07-26T02-00-00-{tieB}.jsonl";
        foreach (var item in new[]
                 {
                     (Source: tieSourceA, Session: tieA, First: FixturePath.Rooted("tie-a"), Second: FixturePath.Rooted("tie-z")),
                     (Source: tieSourceB, Session: tieB, First: FixturePath.Rooted("tie-z"), Second: FixturePath.Rooted("tie-a"))
                 })
        {
            await IngestMetadataAsync(
                ingestor,
                item.Source,
                SessionMetaLine("2026-07-26T05:00:00Z", item.Session, item.First));
            await IngestMetadataAsync(
                ingestor,
                item.Source,
                SessionMetaLine("2026-07-26T05:00:00Z", item.Session, item.Second));
            Expect(
                ingestor.GetSessionSnapshot(item.Source)?.ProjectPath == FixturePath.Rooted("tie-z"),
                "Equal-time project path tie-breaking depended on ingestion order.");
        }
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task ForkBootstrapRejectsParentProjectAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-project-fork",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "project-fork.db"));
        await repository.InitializeAsync();
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        const string childId = "30000000-0000-0000-0000-000000000001";
        const string parentId = "30000000-0000-0000-0000-000000000002";
        var sourcePath =
            $"rollout-2026-07-26T02-00-00-{childId}.jsonl";

        await IngestMetadataAsync(
            ingestor,
            sourcePath,
            SessionMetaLine("2026-07-26T02:00:00Z", parentId, FixturePath.Rooted("parent-project")));
        await IngestMetadataAsync(
            ingestor,
            sourcePath,
            TurnContextLine("2026-07-26T02:01:00Z", FixturePath.Rooted("parent-project")));
        var awaitingCanonical = ingestor.GetSessionSnapshot(sourcePath);
        Expect(
            awaitingCanonical is not null
            && awaitingCanonical.ProjectPath is null
            && awaitingCanonical.Project?.ProjectId.StartsWith(
                "unknown:",
                StringComparison.Ordinal) == true,
            "Fork bootstrap inherited the copied parent cwd while awaiting canonical metadata.");

        await IngestMetadataAsync(
            ingestor,
            sourcePath,
            SessionMetaLine("2026-07-26T02:02:00Z", childId, FixturePath.Rooted("child-project")));
        var canonical = ingestor.GetSessionSnapshot(sourcePath);
        Expect(
            canonical?.ProjectPath == FixturePath.Rooted("child-project")
            && canonical.Project?.DisplayName == "child-project",
            "The canonical child cwd was not accepted after copied fork metadata.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task ForkProjectInheritanceIsPathSafeAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-project-inheritance",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "project-inheritance.db"));
        await repository.InitializeAsync();
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        const string parentId = "31000000-0000-0000-0000-000000000001";
        var parentProject = FixturePath.Rooted("workspace", "focused-project");
        var timestamp = DateTimeOffset.Parse("2026-07-26T02:00:00Z");
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = parentId,
                SourcePath = Path.Combine(directory, $"parent-{parentId}.jsonl"),
                ProjectPath = parentProject,
                ProjectName = "focused-project",
                LastEventAt = timestamp
            });

        const string childId = "31000000-0000-0000-0000-000000000002";
        var childSource = $"rollout-2026-07-26T02-00-01-{childId}.jsonl";
        await IngestMetadataAsync(
            ingestor,
            childSource,
            ChildSessionMetaLine(
                timestamp.AddSeconds(1),
                childId,
                parentId,
                FixturePath.Rooted("workspace")));
        Expect(
            ingestor.GetSessionSnapshot(childSource)?.ProjectPath == parentProject,
            "A direct child did not inherit its parent's more specific descendant project path.");

        const string grandchildId = "31000000-0000-0000-0000-000000000003";
        var grandchildSource =
            $"rollout-2026-07-26T02-00-02-{grandchildId}.jsonl";
        await IngestMetadataAsync(
            ingestor,
            grandchildSource,
            ChildSessionMetaLine(
                timestamp.AddSeconds(2),
                grandchildId,
                childId,
                FixturePath.Rooted("workspace")));
        Expect(
            ingestor.GetSessionSnapshot(grandchildSource)?.ProjectPath == parentProject,
            "The inherited specific project path did not propagate across another fork level.");

        const string neighborId = "31000000-0000-0000-0000-000000000004";
        var neighborProject = FixturePath.Rooted("workspace-neighbor");
        var neighborSource =
            $"rollout-2026-07-26T02-00-03-{neighborId}.jsonl";
        await IngestMetadataAsync(
            ingestor,
            neighborSource,
            ChildSessionMetaLine(
                timestamp.AddSeconds(3),
                neighborId,
                parentId,
                neighborProject));
        Expect(
            ingestor.GetSessionSnapshot(neighborSource)?.ProjectPath == neighborProject,
            "A neighboring child path was incorrectly replaced by the parent's project path.");

        const string specificChildId = "31000000-0000-0000-0000-000000000005";
        var specificChildProject = FixturePath.Rooted("workspace", "focused-project", "src");
        var specificChildSource =
            $"rollout-2026-07-26T02-00-04-{specificChildId}.jsonl";
        await IngestMetadataAsync(
            ingestor,
            specificChildSource,
            ChildSessionMetaLine(
                timestamp.AddSeconds(4),
                specificChildId,
                parentId,
                specificChildProject));
        Expect(
            ingestor.GetSessionSnapshot(specificChildSource)?.ProjectPath
                == specificChildProject,
            "A child's already more specific project path was replaced by its broader parent path.");

        var stored = (await repository.GetSessionsAsync(20))
            .ToDictionary(item => item.SessionId, StringComparer.Ordinal);
        Expect(
            stored[childId].ProjectPath == parentProject
            && stored[grandchildId].ProjectPath == parentProject
            && stored[neighborId].ProjectPath == parentProject
            && stored[specificChildId].ProjectPath == parentProject,
            "The task-facing session read model did not normalize descendants to the mother task project.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static Task IngestMetadataAsync(
    TelemetryIngestor ingestor,
    string sourcePath,
    string line)
{
    return ingestor.IngestCodexLineAsync(
        sourcePath,
        line,
        includeContent: false,
        treatTokenAsBaseline: true,
        coverage: "tail_snapshot");
}

static string SessionMetaLine(string timestamp, string sessionId, string cwd)
{
    return System.Text.Json.JsonSerializer.Serialize(
        new
        {
            timestamp,
            type = "session_meta",
            payload = new
            {
                id = sessionId,
                cwd,
                cli_version = "project-evidence-spec"
            }
        });
}

static string ChildSessionMetaLine(
    DateTimeOffset timestamp,
    string childSessionId,
    string parentSessionId,
    string cwd)
{
    return System.Text.Json.JsonSerializer.Serialize(
        new
        {
            timestamp,
            type = "session_meta",
            payload = new
            {
                id = childSessionId,
                session_id = parentSessionId,
                parent_thread_id = parentSessionId,
                forked_from_id = parentSessionId,
                cwd,
                cli_version = "project-inheritance-spec"
            }
        });
}

static string TurnContextLine(string timestamp, string cwd)
{
    return System.Text.Json.JsonSerializer.Serialize(
        new
        {
            timestamp,
            type = "turn_context",
            payload = new
            {
                cwd,
                model = "gpt-test",
                turn_id = "turn-project-evidence"
            }
        });
}

static Task ParseTokenCountAsync()
{
    const string line =
        """
        {"timestamp":"2026-07-26T02:25:57.606Z","type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":120,"cached_input_tokens":80,"cache_write_input_tokens":5,"output_tokens":30,"reasoning_output_tokens":10,"total_tokens":160},"total_token_usage":{"input_tokens":1200,"cached_input_tokens":800,"cache_write_input_tokens":50,"output_tokens":300,"reasoning_output_tokens":100,"total_tokens":1600},"model_context_window":258400},"rate_limits":{"plan_type":"pro","primary":{"used_percent":42.5,"window_minutes":300,"resets_at":1785049200},"secondary":null}}}
        """;
    var parser = new CodexEventParser();
    var parsed = parser.Parse("fixture.jsonl", line, includeContent: false);
    Expect(parsed is not null, "Expected token event.");
    Expect(parsed!.Kind == "token_count", "Wrong event kind.");
    Expect(parsed.TotalTokenUsage?.ReportedTotalTokens == 1600, "Wrong total token count.");
    Expect(parsed.LastTokenUsage?.CachedInputTokens == 80, "Wrong cached input count.");
    Expect(
        parsed.TotalTokenUsageCompleteness == CanonicalTokenCompleteness.Complete
        && parsed.LastTokenUsageCompleteness == CanonicalTokenCompleteness.Complete,
        "A fully explicit token shape was not classified as complete.");
    Expect(parsed.ContextWindow == 258400, "Wrong context window.");
    Expect(parsed.PrimaryQuota?.UsedPercent == 42.5, "Wrong quota percentage.");
    Expect(parsed.PrimaryQuota?.Provenance == ProvenanceGrade.OfficialLive, "Quota must be official-live.");
    return Task.CompletedTask;
}

static Task TokenFieldPresenceDistinguishesMissingFromExplicitZeroAsync()
{
    const string legacyMissingCacheWrite =
        """
        {"timestamp":"2026-08-11T01:00:00Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":10,"cached_input_tokens":0,"output_tokens":3,"reasoning_output_tokens":0,"total_tokens":13}}}}
        """;
    const string explicitZero =
        """
        {"timestamp":"2026-08-11T01:00:01Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":10,"cached_input_tokens":0,"cache_write_input_tokens":0,"output_tokens":3,"reasoning_output_tokens":0,"total_tokens":13}}}}
        """;
    var parser = new CodexEventParser();
    var missing = parser.Parse("legacy-missing-cache-write.jsonl", legacyMissingCacheWrite, false);
    var present = parser.Parse("explicit-zero-cache-write.jsonl", explicitZero, false);

    Expect(
        missing?.TotalTokenUsage?.CacheWriteInputTokens == 0,
        "An absent legacy cache-write field changed its compatible numeric value.");
    Expect(
        missing?.TotalTokenUsageFieldPresence.HasFlag(
            TokenUsageFieldPresence.CacheWriteInputTokens) == false
        && missing.TotalTokenUsageCompleteness == CanonicalTokenCompleteness.Partial,
        "An absent cache-write field was misrepresented as explicit or complete.");
    Expect(
        present?.TotalTokenUsage?.CacheWriteInputTokens == 0
        && present.TotalTokenUsageFieldPresence == TokenUsageFieldPresence.All
        && present.TotalTokenUsageCompleteness == CanonicalTokenCompleteness.Complete,
        "An explicit zero was not retained as present complete schema evidence.");
    var serialized = JsonSerializer.Serialize(present);
    Expect(
        !serialized.Contains("FieldPresence", StringComparison.Ordinal)
        && !serialized.Contains("UsageCompleteness", StringComparison.Ordinal),
        "Internal token schema evidence leaked into the established JSON DTO.");
    return Task.CompletedTask;
}

static async Task QuotaOnlyRefreshCannotRecountLastUsageAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-quota-refresh",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        const string sessionId = "81100000-0000-0000-0000-000000000001";
        var sourcePath = $"rollout-2026-08-11T01-00-00-{sessionId}.jsonl";
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            SessionMetaLine(startedAt.ToString("O"), sessionId, @"C:\workspace"),
            false,
            true,
            "tail_snapshot");
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            TokenCountWithQuotaLine(startedAt.AddSeconds(1), 100, 10, 10),
            false,
            true,
            "tail_snapshot",
            tokenOrdinal: 0);
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            TokenCountWithQuotaLine(startedAt.AddSeconds(2), 110, 10, 11),
            false,
            false,
            "live_exact",
            tokenOrdinal: 1);
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            TokenCountWithQuotaLine(startedAt.AddSeconds(3), 110, 10, 12),
            false,
            false,
            "live_exact",
            tokenOrdinal: 2);

        var overview = await repository.GetOverviewAsync();
        var report = await repository.GetUsageReportAsync(
            new UsageReportQuery(
                startedAt.AddMinutes(-1),
                startedAt.AddMinutes(1),
                Period: "total"));
        Expect(
            overview.Codex.TotalIndexedTokens == 10
            && overview.RecentHistory.Sum(static item => item.TotalTokens) == 10
            && await repository.CountAsync("token_samples") == 2
            && report.Totals.TotalTokens == 10
            && report.Totals.SampleCount == 1
            && await repository.CountAsync("quota_samples") == 3,
            "A quota-only refresh recounted repeated last_token_usage as direct usage.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task LiveCounterResetRecoversLastUsageAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-live-counter-reset",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        const string sessionId = "81100000-0000-0000-0000-000000000002";
        var sourcePath = $"rollout-2026-08-11T02-00-00-{sessionId}.jsonl";
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var lines = new[]
        {
            SessionMetaLine(startedAt.ToString("O"), sessionId, @"C:\workspace"),
            TokenCountWithQuotaLine(startedAt.AddSeconds(1), 100, 10, 10),
            TokenCountWithQuotaLine(startedAt.AddSeconds(2), 130, 30, 11),
            TokenCountWithQuotaLine(startedAt.AddSeconds(3), 20, 20, 12),
            TokenCountWithQuotaLine(startedAt.AddSeconds(4), 30, 10, 13)
        };

        async Task ReplayAsync()
        {
            var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
            await ingestor.IngestCodexLineAsync(
                sourcePath,
                lines[0],
                false,
                true,
                "tail_snapshot");
            for (var index = 1; index < lines.Length; index++)
            {
                await ingestor.IngestCodexLineAsync(
                    sourcePath,
                    lines[index],
                    false,
                    index == 1,
                    index == 1 ? "tail_snapshot" : "live_exact",
                    tokenOrdinal: index - 1);
            }
        }

        await ReplayAsync();
        var overview = await repository.GetOverviewAsync();
        var report = await repository.GetUsageReportAsync(
            new UsageReportQuery(
                startedAt.AddMinutes(-1),
                startedAt.AddMinutes(1),
                Period: "total"));
        Expect(
            overview.Codex.TotalIndexedTokens == 60
            && await repository.CountAsync("token_samples") == 4
            && report.Totals.TotalTokens == 60
            && report.Totals.SampleCount == 3,
            "A validated live counter reset was dropped, inflated, or stored with the wrong sample count.");

        await ReplayAsync();
        var replayedReport = await repository.GetUsageReportAsync(
            new UsageReportQuery(
                startedAt.AddMinutes(-1),
                startedAt.AddMinutes(1),
                Period: "total"));
        Expect(
            await repository.CountAsync("token_samples") == 4
            && replayedReport.Totals.TotalTokens == 60
            && replayedReport.Totals.SampleCount == 3,
            "Replaying the recovered reset did not converge exactly once.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static string TokenCountWithQuotaLine(
    DateTimeOffset timestamp,
    long cumulativeTokens,
    long lastTokens,
    double usedPercent)
{
    return JsonSerializer.Serialize(
        new
        {
            timestamp,
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new
                {
                    last_token_usage = new
                    {
                        input_tokens = lastTokens,
                        cached_input_tokens = 0,
                        cache_write_input_tokens = 0,
                        output_tokens = 0,
                        reasoning_output_tokens = 0,
                        total_tokens = lastTokens
                    },
                    total_token_usage = new
                    {
                        input_tokens = cumulativeTokens,
                        cached_input_tokens = 0,
                        cache_write_input_tokens = 0,
                        output_tokens = 0,
                        reasoning_output_tokens = 0,
                        total_tokens = cumulativeTokens
                    }
                },
                rate_limits = new
                {
                    plan_type = "pro",
                    primary = new
                    {
                        used_percent = usedPercent,
                        window_minutes = 300,
                        resets_at = timestamp.AddHours(5).ToUnixTimeSeconds()
                    }
                }
            }
        });
}

static Task OptionalTelemetryDriftPreservesTotalsAsync()
{
    const string line =
        """
        {"timestamp":"2026-07-26T02:25:57.606Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":10,"output_tokens":3,"total_tokens":13},"model_context_window":"not-a-number"},"rate_limits":{"plan_type":"pro","primary":{"used_percent":150,"window_minutes":300}}}}
        """;
    var parsed = new CodexEventParser().Parse("optional-drift.jsonl", line, includeContent: false);
    Expect(parsed?.TotalTokenUsage?.ReportedTotalTokens == 13, "Valid total tokens were discarded.");
    Expect(parsed?.ContextWindow is null, "Invalid optional context was retained.");
    Expect(parsed?.PrimaryQuota is null, "Invalid optional quota was retained.");
    Expect(
        parsed?.CompatibilityWarnings.Select(item => item.FieldPath).Order().SequenceEqual(
            new[]
            {
                "payload.info.model_context_window",
                "payload.rate_limits.primary.used_percent"
            }) == true,
        "Optional field warnings were not retained.");
    return Task.CompletedTask;
}

static Task InvalidTimestampFailsClosedAsync()
{
    const string line =
        """
        {"timestamp":"not-a-time","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":10,"output_tokens":3,"total_tokens":13}}}}
        """;
    try
    {
        new CodexEventParser().Parse("invalid-time.jsonl", line, includeContent: false);
    }
    catch (CodexSchemaDriftException exception)
    {
        Expect(exception.FieldPath == "timestamp", "Timestamp drift reported the wrong field.");
        return Task.CompletedTask;
    }

    throw new InvalidOperationException("Invalid timestamp was accepted.");
}

static Task TaskCompletedNameIsRecognizedAsync()
{
    const string line =
        """
        {"timestamp":"2026-07-26T02:25:57.606Z","type":"event_msg","payload":{"type":"task_completed","turn_id":"turn-1"}}
        """;
    var parsed = new CodexEventParser().Parse("task-completed.jsonl", line, includeContent: false);
    Expect(parsed?.Kind == "task_completed", "Current task_completed event name was ignored.");
    return Task.CompletedTask;
}

static Task UnknownFieldsAreToleratedAsync()
{
    const string line =
        """
        {"timestamp":"2026-07-26T02:25:57.606Z","type":"event_msg","future_envelope_field":{"anything":true},"payload":{"type":"token_count","future_payload_field":"ignored","info":{"last_token_usage":{"input_tokens":1,"cached_input_tokens":0,"output_tokens":1,"reasoning_output_tokens":0,"total_tokens":2,"future_usage_field":99},"total_token_usage":{"input_tokens":10,"cached_input_tokens":2,"output_tokens":3,"reasoning_output_tokens":1,"total_tokens":14,"future_usage_field":{"nested":true}},"model_context_window":258400,"future_info_field":[1,2,3]},"rate_limits":{"plan_type":"pro","primary":{"used_percent":12.5,"window_minutes":300,"resets_at":1785049200,"future_quota_field":"ignored"}}}}
        """;
    var parser = new CodexEventParser();
    var parsed = parser.Parse("fixture-with-unknown-fields.jsonl", line, includeContent: false);
    Expect(parsed?.TotalTokenUsage?.ReportedTotalTokens == 14, "Unknown fields changed token parsing.");
    Expect(parsed?.PrimaryQuota?.UsedPercent == 12.5, "Unknown fields changed quota parsing.");
    Expect(
        parsed?.CompatibilityWarnings.Count == 0,
        "Unknown optional fields incorrectly degraded schema compatibility.");
    return Task.CompletedTask;
}

static async Task MissingCriticalTokenFieldDegradesAsync()
{
    var directory = Path.Combine(Path.GetTempPath(), "tokenscope-specs", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var databasePath = Path.Combine(directory, "spec.db");
    const string secret = "must-not-enter-compatibility-diagnostics";
    const string line =
        """
        {"timestamp":"2026-07-26T02:25:57.606Z","type":"event_msg","payload":{"type":"token_count","prompt":"must-not-enter-compatibility-diagnostics","info":{"total_token_usage":{"input_tokens":10,"output_tokens":3}}}}
        """;
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        var result = await ingestor.IngestCodexLineAsync(
            "schema-drift-fixture.jsonl",
            line,
            includeContent: true,
            treatTokenAsBaseline: false,
            coverage: "live_exact");

        Expect(result.Relevant, "Recognized token_count drift was treated as irrelevant.");
        Expect(!result.Persisted, "Invalid token_count shape must not be persisted as zeros.");
        Expect(result.ErrorCode == "codex_schema_drift", "Schema drift did not receive a stable error code.");
        Expect(
            result.ErrorFieldPath == "payload.info.total_token_usage.total_tokens",
            "Schema drift did not identify the missing critical field.");
        Expect(await repository.CountAsync("token_samples") == 0, "Invalid token sample reached storage.");

        var report = CodexSchemaCompatibility.CreateReport([]);
        Expect(report.State == "degraded", "Compatibility report did not become degraded.");
        Expect(
            report.RecentAnomalies.Any(
                item => item.FieldPath == "payload.info.total_token_usage.total_tokens"),
            "Compatibility report omitted the recent anomaly.");
        var serialized = System.Text.Json.JsonSerializer.Serialize(report);
        Expect(!serialized.Contains(secret, StringComparison.Ordinal), "Diagnostic retained prompt content.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static Task CriticalCumulativeTokenTypeDriftFailsClosedAsync()
{
    const string line =
        """
        {"timestamp":"2026-08-11T01:00:00Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":"10","cached_input_tokens":0,"cache_write_input_tokens":0,"output_tokens":3,"reasoning_output_tokens":0,"total_tokens":13}}}}
        """;
    try
    {
        new CodexEventParser().Parse("critical-type-drift.jsonl", line, false);
    }
    catch (CodexSchemaDriftException exception)
    {
        Expect(
            exception.FieldPath == "payload.info.total_token_usage.input_tokens",
            "Critical cumulative type drift reported the wrong field.");
        return Task.CompletedTask;
    }

    throw new InvalidOperationException("Critical cumulative token type drift was accepted.");
}

static Task FutureEventTypesAreIgnoredAsync()
{
    const string futureEvent =
        """
        {"timestamp":"2026-07-26T02:25:57.606Z","type":"event_msg","payload":{"type":"future_metric_v9","prompt":"future-sensitive-prompt","arguments":"future-sensitive-arguments","unknown":{"type":"nested"}}}
        """;
    const string futureEnvelope =
        """
        {"timestamp":"2026-07-26T02:25:57.606Z","type":"future_envelope_v9","payload":{"type":"token_count","prompt":"future-sensitive-prompt","arguments":"future-sensitive-arguments","info":{"unexpected":true}}}
        """;
    var parser = new CodexEventParser();
    var anomalyCount = CodexSchemaCompatibility.GetRecentAnomalies().Count;
    Expect(parser.Parse("future-event.jsonl", futureEvent, includeContent: true) is null, "Future event was misclassified.");
    Expect(
        parser.Parse("future-envelope.jsonl", futureEnvelope, includeContent: true) is null,
        "Future envelope was misclassified as a known token event.");
    Expect(
        CodexSchemaCompatibility.GetRecentAnomalies().Count == anomalyCount,
        "Unknown future types incorrectly generated a schema alarm.");
    return Task.CompletedTask;
}

static async Task CompatibilityAnomaliesDeduplicateByIdentityAsync()
{
    var suffix = Guid.NewGuid().ToString("N");
    var source = $"compatibility-{suffix}.jsonl";
    var otherSource = $"compatibility-other-{suffix}.jsonl";
    var field = $"payload.test.{suffix}";
    var otherField = field + ".other";
    CodexSchemaCompatibility.Record(
        new CodexSchemaDriftException("token_count", field, "first observation"),
        source,
        degradesCompatibility: false);
    var first = CodexSchemaCompatibility.GetRecentAnomalies()
        .Single(
            item => item.FieldPath == field
                    && item.SourceFile == source
                    && !item.DegradesCompatibility);

    await Task.Delay(2);
    CodexSchemaCompatibility.Record(
        new CodexSchemaDriftException("token_count", field, "latest observation"),
        source,
        degradesCompatibility: false);
    CodexSchemaCompatibility.Record(
        new CodexSchemaDriftException("token_count", field, "different source"),
        otherSource,
        degradesCompatibility: false);
    CodexSchemaCompatibility.Record(
        new CodexSchemaDriftException("token_count", otherField, "different field"),
        source,
        degradesCompatibility: false);
    CodexSchemaCompatibility.Record(
        new CodexSchemaDriftException("token_count", field, "degrading form"),
        source,
        degradesCompatibility: true);

    var recent = CodexSchemaCompatibility.GetRecentAnomalies();
    var deduplicated = recent
        .Where(
            item => item.FieldPath == field
                    && item.SourceFile == source
                    && !item.DegradesCompatibility)
        .ToArray();
    Expect(
        deduplicated.Length == 1
        && deduplicated[0].ObservedAt > first.ObservedAt
        && deduplicated[0].Message.Contains("latest observation", StringComparison.Ordinal),
        "Repeated compatibility observations were counted instead of refreshing the latest entry.");
    Expect(
        recent.Any(
            item => item.FieldPath == field
                    && item.SourceFile == otherSource
                    && !item.DegradesCompatibility)
        && recent.Any(
            item => item.FieldPath == otherField
                    && item.SourceFile == source
                    && !item.DegradesCompatibility)
        && recent.Any(
            item => item.FieldPath == field
                    && item.SourceFile == source
                    && item.DegradesCompatibility),
        "Compatibility deduplication merged distinct fields, sources, or degradation semantics.");
    Expect(
        recent.Count <= 32,
        "Compatibility anomaly cache exceeded its bounded independent-key capacity.");
}

static Task ContentCaptureIsOptInAsync()
{
    const string line =
        """
        {"timestamp":"2026-07-26T02:25:57.606Z","type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"sensitive fixture text"}]}}
        """;
    var parser = new CodexEventParser();
    Expect(parser.Parse("fixture.jsonl", line, includeContent: false) is null, "Content leaked while disabled.");
    var enabled = parser.Parse("fixture.jsonl", line, includeContent: true);
    Expect(enabled?.Content == "sensitive fixture text", "Content was not captured when enabled.");
    return Task.CompletedTask;
}

static Task NonUserAssistantRolesAreExcludedAsync()
{
    const string developer =
        """
        {"timestamp":"2026-07-26T02:25:57.606Z","type":"response_item","payload":{"type":"message","role":"developer","content":[{"type":"input_text","text":"private instruction"}]}}
        """;
    const string system =
        """
        {"timestamp":"2026-07-26T02:25:57.606Z","type":"response_item","payload":{"type":"message","role":"system","content":[{"type":"input_text","text":"private system message"}]}}
        """;
    var parser = new CodexEventParser();
    Expect(parser.Parse("developer.jsonl", developer, includeContent: true) is null, "Developer content was captured.");
    Expect(parser.Parse("system.jsonl", system, includeContent: true) is null, "System content was captured.");
    return Task.CompletedTask;
}

static Task ToolCallIsMetadataOnlyAsync()
{
    const string line =
        """
        {"timestamp":"2026-07-26T02:25:57.606Z","type":"response_item","payload":{"type":"function_call","name":"exec_command","namespace":"functions","call_id":"call-1","arguments":"secret-value"}}
        """;
    var parser = new CodexEventParser();
    var parsed = parser.Parse("fixture.jsonl", line, includeContent: true);
    Expect(parsed?.ToolName == "exec_command", "Tool name missing.");
    Expect(parsed?.ToolNamespace == "functions", "Tool namespace missing.");
    Expect(parsed?.Content is null, "Tool arguments must not be copied into content.");
    return Task.CompletedTask;
}

static async Task RealSubAgentMetadataPersistsAsync()
{
    const string rootSessionId = "20000000-0000-0000-0000-000000000001";
    const string parentSessionId = "20000000-0000-0000-0000-000000000002";
    const string childSessionId = "20000000-0000-0000-0000-000000000003";
    const string threadSource = "sub_agent";
    const string agentNickname = "identity-worker";
    const string agentRole = "explorer";
    const string agentPath = "/root/identity_worker";
    const int agentDepth = 2;
    var timestamp = DateTimeOffset.UtcNow;
    var metadata = System.Text.Json.JsonSerializer.Serialize(
        new
        {
            timestamp,
            type = "session_meta",
            payload = new
            {
                session_id = rootSessionId,
                id = childSessionId,
                cwd = @"C:\workspace\focused-project",
                originator = "codex",
                cli_version = "identity-spec",
                thread_source = threadSource,
                agent_nickname = agentNickname,
                agent_path = agentPath,
                parent_thread_id = parentSessionId,
                forked_from_id = parentSessionId,
                source = new
                {
                    subagent = new
                    {
                        thread_spawn = new
                        {
                            parent_thread_id = parentSessionId,
                            depth = agentDepth,
                            agent_path = agentPath,
                            agent_nickname = agentNickname,
                            agent_role = agentRole
                        }
                    }
                }
            }
        });

    var parser = new CodexEventParser();
    var parsed = parser.Parse("sub-agent.jsonl", metadata, includeContent: false);
    Expect(parsed?.SessionId == childSessionId, "The canonical child ID was not parsed.");
    Expect(
        parsed?.ForkedFromSessionId == parentSessionId && parsed.ForkAncestryAmbiguous is false,
        "Direct parent evidence was made ambiguous by the root session_id.");
    Expect(
        parsed?.SessionKind == "subagent"
        && parsed.ThreadSource == threadSource
        && parsed.AgentNickname == agentNickname
        && parsed.AgentRole == agentRole
        && parsed.AgentPath == agentPath
        && parsed.AgentDepth == agentDepth,
        "Real sub-agent identity fields were not parsed.");

    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-subagent-identity-spec",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var databasePath = Path.Combine(directory, "spec.db");
    var sourcePath = Path.Combine(
        directory,
        $"rollout-2026-07-26T02-00-00-{childSessionId}.jsonl");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var ingestor = new TelemetryIngestor(parser, repository);
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            metadata,
            includeContent: true,
            treatTokenAsBaseline: true,
            coverage: "tail_snapshot");
        var ownMessage = System.Text.Json.JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.AddSeconds(1),
                type = "event_msg",
                payload = new
                {
                    type = "user_message",
                    message = "Unproven child-prefix title candidate"
                }
            });
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            ownMessage,
            includeContent: true,
            treatTokenAsBaseline: true,
            coverage: "tail_snapshot");

        var snapshot = ingestor.GetSessionSnapshot(sourcePath);
        Expect(
            snapshot?.ParentSessionId == parentSessionId
            && snapshot.SessionKind == "subagent"
            && snapshot.ThreadSource == threadSource
            && snapshot.AgentNickname == agentNickname
            && snapshot.AgentRole == agentRole
            && snapshot.AgentPath == agentPath
            && snapshot.AgentDepth == agentDepth,
            "In-memory hierarchy/display identity did not retain parsed metadata.");

        var stored = (await repository.GetSessionsAsync(20, includeDerivedTitle: true))
            .Single(item => item.SessionId == childSessionId);
        Expect(
            stored.ParentSessionId == parentSessionId
            && stored.SessionKind == "subagent"
            && stored.ThreadSource == threadSource
            && stored.AgentNickname == agentNickname
            && stored.AgentRole == agentRole
            && stored.AgentPath == agentPath
            && stored.AgentDepth == agentDepth,
            "Stored hierarchy/display identity did not round-trip.");
        Expect(
            stored.DerivedTitle is null
            && stored.AgentNickname == agentNickname
            && stored.SessionId == childSessionId,
            "An unproven fork-prefix message became a child title or safe fallback identity was lost.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task ToolWorkdirOverridesBroadSessionCwdAsync()
{
    const string sessionId = "20000000-0000-0000-0000-000000000010";
    var broadCwd = FixturePath.Rooted("workspace");
    var explicitWorkdir = FixturePath.Rooted("workspace", "focused-project");
    var timestamp = DateTimeOffset.UtcNow;
    var arguments = System.Text.Json.JsonSerializer.Serialize(
        new { cmd = "dotnet test", workdir = explicitWorkdir });
    var line = System.Text.Json.JsonSerializer.Serialize(
        new
        {
            timestamp,
            type = "response_item",
            payload = new
            {
                type = "function_call",
                name = "exec_command",
                @namespace = "functions",
                call_id = "call-workdir",
                arguments
            }
        });
    var parser = new CodexEventParser();
    var parsed = parser.Parse("tool-workdir.jsonl", line, includeContent: true);
    Expect(parsed?.ProjectPath == explicitWorkdir, "Explicit tool workdir was not parsed.");
    Expect(parsed?.Content is null, "Parsing workdir retained the rest of the tool arguments.");
    var objectArgumentsLine = System.Text.Json.JsonSerializer.Serialize(
        new
        {
            timestamp = timestamp.AddMilliseconds(1),
            type = "response_item",
            payload = new
            {
                type = "custom_tool_call",
                name = "custom_exec",
                call_id = "call-object-cwd",
                arguments = new
                {
                    cwd = explicitWorkdir,
                    secret = "must-not-be-retained"
                }
            }
        });
    var objectArguments = parser.Parse(
        "tool-object-workdir.jsonl",
        objectArgumentsLine,
        includeContent: true);
    Expect(
        objectArguments?.ProjectPath == explicitWorkdir && objectArguments.Content is null,
        "Object-form tool cwd was not extracted metadata-only.");

    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-tool-workdir-spec",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var databasePath = Path.Combine(directory, "spec.db");
    var sourcePath = Path.Combine(
        directory,
        $"rollout-2026-07-26T02-00-00-{sessionId}.jsonl");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var ingestor = new TelemetryIngestor(parser, repository);
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            SessionMetaLine(timestamp.AddSeconds(-1).ToString("O"), sessionId, broadCwd),
            includeContent: false,
            treatTokenAsBaseline: true,
            coverage: "tail_snapshot");
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            line,
            includeContent: false,
            treatTokenAsBaseline: false,
            coverage: "live_exact");
        static string ToolWithWorkdir(
            DateTimeOffset observedAt,
            string callId,
            string workdir)
        {
            return System.Text.Json.JsonSerializer.Serialize(
                new
                {
                    timestamp = observedAt,
                    type = "response_item",
                    payload = new
                    {
                        type = "function_call",
                        name = "exec_command",
                        @namespace = "functions",
                        call_id = callId,
                        arguments = System.Text.Json.JsonSerializer.Serialize(
                            new { cmd = "pwd", workdir })
                    }
                });
        }

        await ingestor.IngestCodexLineAsync(
            sourcePath,
            ToolWithWorkdir(timestamp.AddMilliseconds(2), "call-temp", FixturePath.Rooted("Temp")),
            includeContent: false,
            treatTokenAsBaseline: false,
            coverage: "live_exact");
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            ToolWithWorkdir(timestamp.AddMilliseconds(3), "call-prefix-collision", FixturePath.Rooted("workspace2")),
            includeContent: false,
            treatTokenAsBaseline: false,
            coverage: "live_exact");

        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT project_path
            FROM sessions
            WHERE session_id = $session_id;
            """;
        command.Parameters.AddWithValue("$session_id", sessionId);
        var sessionProjectPath = (string?)await command.ExecuteScalarAsync();
        Expect(
            sessionProjectPath == explicitWorkdir,
            "A temporary or prefix-collision workdir flipped the focused session project.");

        await using var toolCommand = connection.CreateCommand();
        toolCommand.CommandText =
            """
            SELECT call_id, project_path
            FROM tool_events
            WHERE session_id = $session_id;
            """;
        toolCommand.Parameters.AddWithValue("$session_id", sessionId);
        var toolPaths = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await toolCommand.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            toolPaths[reader.GetString(0)] = reader.GetString(1);
        }

        Expect(
            toolPaths["call-workdir"] == explicitWorkdir,
            "Focused tool event kept the broad session cwd.");
        Expect(
            toolPaths["call-temp"] == FixturePath.Rooted("Temp"),
            "Temporary tool workdir was not preserved on its own event.");
        Expect(
            toolPaths["call-prefix-collision"] == FixturePath.Rooted("workspace2"),
            "A sibling path sharing only a string prefix was not preserved per event.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task SharedReaderRetriesPartialLineAsync()
{
    var directory = Path.Combine(Path.GetTempPath(), "tokenscope-specs", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, "partial.jsonl");
    try
    {
        await File.WriteAllTextAsync(path, "{\"a\":1}\n{\"a\":");
        var first = await SharedJsonlReader.ReadCompleteLinesAsync(path, 0);
        Expect(first.Lines.Count == 1, "Expected one complete line.");
        Expect(first.HasIncompleteTail, "Expected incomplete tail.");

        await File.AppendAllTextAsync(path, "2}\n");
        var second = await SharedJsonlReader.ReadCompleteLinesAsync(path, first.NextOffset);
        Expect(second.Lines.Count == 1 && second.Lines[0] == "{\"a\":2}", "Partial line was not retried.");
    }
    finally
    {
        Directory.Delete(directory, recursive: true);
    }
}

static async Task SharedReaderKeepsExactChunkCheckpointAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, "chunk-boundary.jsonl");
    try
    {
        var firstLine =
            "{\"value\":\""
            + new string('x', SharedJsonlReader.DefaultChunkBytes + 1024)
            + "\"}";
        const string partialLine = "{\"tail\":";
        await File.WriteAllTextAsync(
            path,
            firstLine + "\r\n" + partialLine);

        var first = await SharedJsonlReader.ReadCompleteLinesAsync(path, 0);
        var expectedOffset = System.Text.Encoding.UTF8.GetByteCount(
            firstLine + "\r\n");
        Expect(
            first.Lines.Count == 1
            && first.Lines[0] == firstLine
            && first.NextOffset == expectedOffset
            && first.HasIncompleteTail,
            "A line spanning pooled chunks changed content or advanced past its incomplete tail.");

        await File.AppendAllTextAsync(path, "2}\n{\"third\":3}\n");
        var second = await SharedJsonlReader.ReadCompleteLinesAsync(
            path,
            first.NextOffset);
        Expect(
            second.Lines.SequenceEqual(
                new[] { "{\"tail\":2}", "{\"third\":3}" },
                StringComparer.Ordinal)
            && second.NextOffset == new FileInfo(path).Length
            && !second.HasIncompleteTail,
            "Retry from the exact byte checkpoint lost or duplicated a completed line.");
    }
    finally
    {
        Directory.Delete(directory, recursive: true);
    }
}

static async Task SharedReaderSkipsOversizedLineAsync()
{
    var directory = Path.Combine(Path.GetTempPath(), "tokenscope-specs", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, "oversized.jsonl");
    try
    {
        await File.WriteAllTextAsync(path, new string('x', 30) + "\n{}\n");
        var offset = 0L;
        var discarding = false;
        var skipped = 0;
        var lines = new List<string>();
        for (var pass = 0; pass < 8 && offset < new FileInfo(path).Length; pass++)
        {
            var result = await SharedJsonlReader.ReadCompleteLinesAsync(
                path,
                offset,
                maxBytesToRead: 10,
                maxLineBytes: 8,
                discardLeadingOversizedLine: discarding);
            Expect(result.NextOffset > offset, "Oversized-line reader made no forward progress.");
            offset = result.NextOffset;
            discarding = result.IsDiscardingOversizedLine;
            skipped += result.SkippedOversizedLines;
            lines.AddRange(result.Lines);
        }

        Expect(offset == new FileInfo(path).Length, "Reader did not reach the end of the file.");
        Expect(skipped == 1, "Oversized line was not counted exactly once.");
        Expect(lines.Count == 1 && lines[0] == "{}", "Line after oversized input was lost.");
    }
    finally
    {
        Directory.Delete(directory, recursive: true);
    }
}

static async Task ProcessSamplesAreCoalescedAsync()
{
    var monitor = new CodexProcessMonitor();
    var samples = await Task.WhenAll(
        Enumerable.Range(0, 8).Select(_ => Task.Run(monitor.Sample)));
    var sample = samples[0];
    Expect(
        samples.Select(item => item.ObservedAt).Distinct().Count() == 1,
        "Simultaneous views received competing CPU baselines.");
    Expect(
        sample.TotalWorkingSetBytes
            == sample.Processes.Sum(static item => item.WorkingSetBytes)
        && sample.TotalPrivateMemoryBytes
            == sample.Processes.Sum(static item => item.PrivateMemoryBytes)
        && sample.RootProcessCount
            == sample.Processes.Count(
                static item => item.ProcessRole == "codex-root")
        && sample.DescendantProcessCount
            == sample.Processes.Count(
                static item => item.ProcessRole == "descendant")
        && sample.SampledProcessCount == sample.Processes.Count
        && sample.ClassifiedProcessCount
            == sample.SampledProcessCount + sample.SkippedProcessCount
        && sample.SamplingComplete == (sample.SkippedProcessCount == 0)
        && sample.Processes.All(static item =>
            item.TreeDepth >= 0
            && item.PrivateMemoryBytes >= 0
            && item.ThreadCount >= 0),
        "Codex process-tree totals or per-process metadata were inconsistent.");
}

static Task AppLaunchOptionsAreStrictAsync()
{
    var ordinary = AppLaunchOptions.Parse([]);
    var startup = AppLaunchOptions.Parse(["--startup"]);
    var compact = AppLaunchOptions.Parse(["--start-view", "compact"]);
    var overlay = AppLaunchOptions.Parse(["--start-view", "OVERLAY"]);
    var dataDirectory = AppLaunchOptions.Parse(["--data-dir", "."]);
    var isolated = AppLaunchOptions.Parse(
        ["--data-dir", ".", "--isolated-instance"]);
    Expect(
        ordinary.ActivationCommand == SingleInstanceCommand.OpenDashboard
        && startup.Startup
        && startup.ActivationCommand == SingleInstanceCommand.StartupNoop
        && compact.StartView == "compact"
        && compact.ActivationCommand == SingleInstanceCommand.ShowCompact
        && overlay.StartView == "overlay"
        && overlay.ActivationCommand == SingleInstanceCommand.ShowOverlay
        && dataDirectory.DataDirectory is not null
        && Path.IsPathFullyQualified(dataDirectory.DataDirectory)
        && isolated.IsolatedInstance
        && isolated.DataDirectory == dataDirectory.DataDirectory,
        "Valid launch options did not normalize or map to IPC commands.");
    Expect(
        ordinary.InitialCommand(startMinimized: false) == SingleInstanceCommand.OpenDashboard
        && ordinary.InitialCommand(startMinimized: true) is null
        && startup.InitialCommand(startMinimized: false) is null
        && compact.InitialCommand(startMinimized: true) == SingleInstanceCommand.ShowCompact
        && overlay.InitialCommand(startMinimized: false) == SingleInstanceCommand.ShowOverlay
        && AppLaunchOptions.Parse(["--smoke-test"]).InitialCommand(startMinimized: false) is null,
        "A first launch must open what it would ask a running instance for, unless it starts in the tray.");

    foreach (var command in Enum.GetValues<SingleInstanceCommand>())
    {
        var wire = AppLaunchOptions.ToWireCommand(command);
        Expect(
            AppLaunchOptions.TryParseWireCommand(wire, out var parsed)
            && parsed == command,
            $"IPC command '{command}' did not round-trip.");
    }

    Expect(
        !AppLaunchOptions.TryParseWireCommand("unknown", out _),
        "Unknown IPC command was accepted.");

    string[][] invalid =
    [
        ["--unknown"],
        ["compact"],
        ["--start-view"],
        ["--start-view", "full"],
        ["--start-view", "--startup"],
        ["--data-dir"],
        ["--data-dir", "--startup"],
        ["--startup", "--startup"],
        ["--data-dir", ".", "--DATA-DIR", "."],
        ["--startup", "--start-view", "compact"],
        ["--startup", "--smoke-test"],
        ["--isolated-instance"],
        ["--data-dir", ".", "--isolated-instance", "--isolated-instance"],
        ["--smoke-test", "--data-dir", ".", "--isolated-instance"]
    ];
    foreach (var arguments in invalid)
    {
        try
        {
            _ = AppLaunchOptions.Parse(arguments);
            throw new InvalidOperationException(
                $"Invalid launch options were accepted: {string.Join(' ', arguments)}");
        }
        catch (ArgumentException)
        {
        }
    }

    var clicks = new DeferredClickArbitration();
    var firstSingle = clicks.BeginSingle();
    clicks.CancelSingleForDoubleClick();
    Expect(
        !clicks.TryConsumeSingle(firstSingle),
        "A double-click did not cancel its deferred single-click.");
    var staleSingle = clicks.BeginSingle();
    var currentSingle = clicks.BeginSingle();
    Expect(
        !clicks.TryConsumeSingle(staleSingle)
        && clicks.TryConsumeSingle(currentSingle)
        && !clicks.TryConsumeSingle(currentSingle),
        "Deferred click generations were not consumed exactly once.");

    return Task.CompletedTask;
}

static async Task SettingsRecoverAndNormalizeAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-settings-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, "settings.json");
    try
    {
        var fresh = new SettingsStore(path);
        Expect(
            !fresh.Current.CaptureMessageContent,
            "A new installation enabled Prompt/response indexing without opt-in.");
        var legacyOrder = new[] { "usage-summary", "history", "quota", "advanced-token-flow" };
        var legacyLayout = (fresh.Current with
        {
            CardOrder = legacyOrder,
            LayoutProfiles = new Dictionary<string, DashboardLayoutProfile>
            {
                ["existing-monitor"] = new()
                {
                    CardOrder = legacyOrder,
                    CardSpans = new() { ["history"] = 3 },
                    CardHeights = new() { ["speed"] = 20 }
                }
            }
        }).Normalize();
        var existingMonitor = legacyLayout.LayoutProfiles["existing-monitor"];
        Expect(
            fresh.Current.CardOrder.Contains("speed")
            && Array.IndexOf(fresh.Current.CardOrder, "speed")
                < Array.IndexOf(fresh.Current.CardOrder, "advanced-token-flow")
            && legacyLayout.CardOrder.Take(legacyOrder.Length).SequenceEqual(legacyOrder)
            && existingMonitor.CardOrder.Take(legacyOrder.Length).SequenceEqual(legacyOrder)
            && existingMonitor.CardSpans.TryGetValue("speed", out var speedSpan) && speedSpan == 12
            && existingMonitor.CardSpans["history"] == 3
            && existingMonitor.CardHeights.TryGetValue("speed", out var speedHeight) && speedHeight == 300,
            "Adding the speed card discarded it, reordered a saved layout, or lost its size constraints.");
        await fresh.SaveAsync(
            fresh.Current with { CaptureMessageContent = true });
        var existing = new SettingsStore(path);
        Expect(
            existing.Current.CaptureMessageContent,
            "The new default overwrote an existing content-capture preference.");
        File.Delete(path);

        await File.WriteAllTextAsync(path, "{ this is not json");
        var recovered = new SettingsStore(path);
        Expect(
            recovered.LastLoadIssue is not null
            && !File.Exists(path)
            && Directory.EnumerateFiles(
                    directory,
                    "settings.corrupt-*.json")
                .Count() == 1,
            "Invalid settings were not quarantined with an explicit diagnostic.");

        var knownCards = recovered.Current.CardOrder;
        var saved = await recovered.SaveAsync(
            recovered.Current with
            {
                Theme = "colorblind",
                SessionTitleDisplayMode = "unsupported",
                ReduceMotion = true,
                HiddenCards = knownCards
                    .Concat(new[] { "unknown-card", "quota" })
                    .ToArray(),
                LayoutProfiles = new Dictionary<string, DashboardLayoutProfile>
                {
                    ["dashboard|3840x2160|1.5"] = new()
                    {
                        CardOrder = ["quota"]
                    },
                    ["  dashboard|3840x2160|1.5  "] = new()
                    {
                        SchemaVersion = 99,
                        CardOrder = ["sessions", "sessions", "invalid"],
                        CardSpans = new Dictionary<string, int>
                        {
                            ["sessions"] = 8,
                            ["quota"] = 2,
                            ["invalid"] = 12
                        },
                        CardHeights = new Dictionary<string, int>
                        {
                            ["sessions"] = 333,
                            ["quota"] = 20,
                            ["history"] = 9_999,
                            ["invalid"] = 400
                        },
                        HiddenCards = knownCards
                            .Concat(new[] { "invalid" })
                            .ToArray(),
                        UpdatedAt = default
                    }
                }
            });
        var profile = saved.LayoutProfiles["dashboard|3840x2160|1.5"];
        Expect(
            saved.Theme == "colorblind"
            && saved.SessionTitleDisplayMode == "smart"
            && saved.ReduceMotion
            && saved.HiddenCards.Length == knownCards.Length - 1
            && saved.LayoutProfiles.Count == 1
            && profile.SchemaVersion == 2
            && profile.CardOrder[0] == "usage-summary"
            && profile.CardOrder[1] == "sessions"
            && profile.CardOrder.Distinct(StringComparer.Ordinal).Count()
                == knownCards.Length
            && profile.CardSpans["sessions"] == 8
            && profile.CardSpans["quota"] == 2
            && profile.CardSpans["usage-summary"] == 12
            && profile.CardHeights["sessions"] == 340
            && profile.CardHeights["quota"] == 220
            && profile.CardHeights["history"] == 1_400
            && !profile.CardHeights.ContainsKey("invalid")
            && profile.HiddenCards.Length == knownCards.Length - 1
            && profile.UpdatedAt != default,
            "Monitor layout normalization retained invalid cards, sizes, or schema.");
        Expect(
            recovered.LastLoadIssue is null
            && File.Exists(path),
            "A successful save did not clear the settings recovery state.");

        var firstJson = await File.ReadAllTextAsync(path);
        var second = await recovered.SaveAsync(
            saved with
            {
                Theme = "high-contrast",
                SessionTitleDisplayMode = "official"
            });
        Expect(
            second.Theme == "high-contrast"
            && second.SessionTitleDisplayMode == "official"
            && File.Exists(path + ".bak")
            && await File.ReadAllTextAsync(path + ".bak") == firstJson,
            "Settings save did not preserve the immediately previous version.");

        var reloaded = new SettingsStore(path);
        Expect(
            reloaded.LastLoadIssue is null
            && reloaded.Current.Theme == "high-contrast"
            && reloaded.Current.SessionTitleDisplayMode == "official"
            && reloaded.Current.LayoutProfiles.ContainsKey(
                "dashboard|3840x2160|1.5"),
            "Normalized monitor profiles did not round-trip.");

        await File.WriteAllTextAsync(
            path,
            """
            {
              "schemaVersion": 1,
              "theme": "midnight",
              "futureOption": {
                "enabled": true,
                "mode": "future"
              }
            }
            """);
        var forwardCompatible = new SettingsStore(path);
        Expect(
            forwardCompatible.Current.SchemaVersion
                == TokenScopeSettings.CurrentSchemaVersion
            && forwardCompatible.Current.ExtensionData.ContainsKey("futureOption"),
            "Unknown settings fields were not retained during load.");
        await forwardCompatible.SaveAsync(
            forwardCompatible.Current with { ReduceMotion = true });
        using (var forwardJson = JsonDocument.Parse(
                   await File.ReadAllTextAsync(path)))
        {
            Expect(
                forwardJson.RootElement.GetProperty("schemaVersion").GetInt32()
                    == TokenScopeSettings.CurrentSchemaVersion
                && forwardJson.RootElement
                    .GetProperty("futureOption")
                    .GetProperty("mode")
                    .GetString() == "future",
                "Unknown settings fields or the current schema were lost on save.");
        }

        var beforeFailedSave = forwardCompatible.Current;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var saveFailed = false;
            try
            {
                await forwardCompatible.SaveAsync(
                    beforeFailedSave with { Theme = "light" });
            }
            catch (IOException)
            {
                saveFailed = true;
            }

            Expect(
                saveFailed
                && ReferenceEquals(forwardCompatible.Current, beforeFailedSave),
                "A failed atomic save published a new Current value.");
        }
        Expect(
            !Directory.EnumerateFiles(directory, ".settings.json.tmp-*").Any(),
            "A failed atomic settings save left a temporary file.");

        var validBackup = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path + ".bak", validBackup);
        await File.WriteAllTextAsync(path, "{ broken");
        var backupRecovered = new SettingsStore(path);
        Expect(
            backupRecovered.LastLoadIssue is not null
            && backupRecovered.Current.Theme == "midnight"
            && backupRecovered.Current.ExtensionData.ContainsKey("futureOption")
            && !File.Exists(path)
            && Directory.EnumerateFiles(
                    directory,
                    "settings.corrupt-*.json")
                .Count() == 2,
            "A corrupt primary did not recover the versioned backup.");
    }
    finally
    {
        Directory.Delete(directory, recursive: true);
    }
}

static async Task RepositoryDeduplicatesAsync()
{
    var directory = Path.Combine(Path.GetTempPath(), "tokenscope-specs", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, "spec.db");
    try
    {
        var repository = new TelemetryRepository(path);
        await repository.InitializeAsync();
        var usage = new TokenUsage(10, 5, 0, 3, 2, 15);
        var sample = new TokenSample(
            "event-1",
            "codex",
            "session-1",
            DateTimeOffset.UtcNow,
            usage,
            null,
            true,
            ProvenanceGrade.LocalExact);
        Expect(await repository.InsertTokenSampleAsync(sample), "Initial sample insert failed.");
        Expect(!await repository.InsertTokenSampleAsync(sample), "Duplicate sample was inserted.");

        var message = new MessageObservation(
            "message-1",
            "codex",
            "session-1",
            DateTimeOffset.UtcNow,
            "user",
            "searchable fixture",
            "C:\\fixture");
        Expect(await repository.InsertMessageAsync(message), "Message insert failed.");
        Expect(await repository.CountAsync("token_samples") == 1, "Wrong token sample count.");
        Expect(await repository.CountAsync("messages") == 1, "Wrong message count.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task AccountingDiagnosticRefreshIsBoundedAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var databasePath = Path.Combine(directory, "spec.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var timestamp = DateTimeOffset.UtcNow;
        var total = new TokenUsage(100, 0, 0, 0, 0, 100);
        var delta = new TokenUsage(10, 0, 0, 0, 0, 10);
        var sample = new TokenSample(
            "accounting-throttle-1",
            "codex",
            "session-accounting-throttle",
            timestamp,
            total,
            delta,
            false,
            ProvenanceGrade.LocalExact)
        {
            LogicalEventKey = EventKeyFactory.CreateLogicalToken(
                "codex",
                "session-accounting-throttle",
                0),
            TokenOrdinal = 0,
            SemanticFingerprint =
                EventKeyFactory.CreateTokenSemanticFingerprint(
                    timestamp,
                    total,
                    delta,
                    null)
        };

        Expect(
            await repository.InsertTokenSampleAsync(sample),
            "Canonical exact sample was not inserted.");
        var throttledDiagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-accounting-quality");
        Expect(
            throttledDiagnostic.ParsedEvents == 0,
            "A routine exact write bypassed the accounting diagnostic throttle.");

        await repository.InitializeAsync();
        var forcedDiagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-accounting-quality");
        Expect(
            forcedDiagnostic.State == "healthy"
            && forcedDiagnostic.ParsedEvents == 1
            && forcedDiagnostic.ParseErrors == 0,
            "A forced startup refresh did not publish current accounting quality.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task LogicalCopiedSourceDeduplicatesAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var databasePath = Path.Combine(directory, "spec.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        var timestamp = DateTimeOffset.UtcNow;
        const string sessionId = "40000000-0000-0000-0000-000000000001";
        var fileName =
            $"rollout-{timestamp.UtcDateTime:yyyy-MM-ddTHH-mm-ss}-{sessionId}.jsonl";
        var sourcePaths = new[]
        {
            Path.Combine(directory, "original", fileName),
            Path.Combine(directory, "copied", fileName)
        };
        var meta = SessionMetaLine(
            timestamp.AddSeconds(-2).ToString("O"),
            sessionId,
            @"C:\workspace\logical-copy");
        var baseline = CollectorTokenLine(timestamp.AddSeconds(-1), 100);
        var live = CollectorTokenLine(timestamp, 150);

        foreach (var sourcePath in sourcePaths)
        {
            await ingestor.IngestCodexLineAsync(
                sourcePath,
                meta,
                includeContent: false,
                treatTokenAsBaseline: true,
                coverage: "tail_snapshot");
            await ingestor.IngestCodexLineAsync(
                sourcePath,
                baseline,
                includeContent: false,
                treatTokenAsBaseline: true,
                coverage: "tail_snapshot",
                tokenOrdinal: 0);
            await ingestor.IngestCodexLineAsync(
                sourcePath,
                live,
                includeContent: false,
                treatTokenAsBaseline: false,
                coverage: "live_exact",
                tokenOrdinal: 1);
        }

        var conflictingSource = Path.Combine(directory, "conflicting", fileName);
        await ingestor.IngestCodexLineAsync(
            conflictingSource,
            meta,
            includeContent: false,
            treatTokenAsBaseline: true,
            coverage: "tail_snapshot");
        await ingestor.IngestCodexLineAsync(
            conflictingSource,
            baseline,
            includeContent: false,
            treatTokenAsBaseline: true,
            coverage: "tail_snapshot",
            tokenOrdinal: 0);
        await ingestor.IngestCodexLineAsync(
            conflictingSource,
            CollectorTokenLine(timestamp, 160),
            includeContent: false,
            treatTokenAsBaseline: false,
            coverage: "live_exact",
            tokenOrdinal: 1);

        await using var connection =
            new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*), COALESCE(SUM(delta_total_tokens), 0)
            FROM token_samples
            WHERE quality_epoch = $quality_epoch
              AND is_baseline = 0
              AND delta_total_tokens IS NOT NULL;
            """;
        command.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        var exactRows = reader.GetInt64(0);
        var exactTokens = reader.GetInt64(1);
        await reader.DisposeAsync();

        await using var conflictCommand = connection.CreateCommand();
        conflictCommand.CommandText =
            """
            SELECT COALESCE(SUM(occurrences), 0)
            FROM logical_token_conflicts
            WHERE quality_epoch = $quality_epoch
              AND provider = 'codex';
            """;
        conflictCommand.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        var conflicts = Convert.ToInt64(
            await conflictCommand.ExecuteScalarAsync());

        Expect(
            exactRows == 1 && exactTokens == 50,
            $"A copied logical event contributed more than once: rows={exactRows}, tokens={exactTokens}.");
        Expect(
            conflicts == 1,
            $"A same-ordinal semantic conflict was not quarantined exactly once: {conflicts}.");
        var accountingDiagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-accounting-quality");
        Expect(
            accountingDiagnostic.State == "degraded"
            && accountingDiagnostic.ParsedEvents == 1
            && accountingDiagnostic.ParseErrors == 1
            && Math.Abs(
                accountingDiagnostic.CoveragePercent - 100d) < 0.001d,
            "A quarantined logical conflict was still reported as healthy.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task UnkeyedCurrentRowsAreExcludedFromExactUsageAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var databasePath = Path.Combine(directory, "spec.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        var timestamp = DateTimeOffset.UtcNow;
        const string sessionId = "40000000-0000-0000-0000-000000000201";
        var sourcePath = Path.Combine(
            directory,
            $"rollout-{timestamp.UtcDateTime:yyyy-MM-ddTHH-mm-ss}-{sessionId}.jsonl");

        await ingestor.IngestCodexLineAsync(
            sourcePath,
            SessionMetaLine(
                timestamp.AddSeconds(-2).ToString("O"),
                sessionId,
                @"C:\workspace\canonical-exact"),
            includeContent: false,
            treatTokenAsBaseline: true,
            coverage: "tail_snapshot");
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            CollectorTokenLine(timestamp.AddSeconds(-1), 100),
            includeContent: false,
            treatTokenAsBaseline: true,
            coverage: "tail_snapshot",
            tokenOrdinal: 0);
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            CollectorTokenLine(timestamp, 150),
            includeContent: false,
            treatTokenAsBaseline: false,
            coverage: "live_exact",
            tokenOrdinal: 1);

        await using (var connection =
            new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText =
                """
                INSERT INTO token_samples (
                    event_key, provider, session_id, observed_at,
                    input_tokens, cached_input_tokens,
                    cache_write_input_tokens, output_tokens,
                    reasoning_output_tokens, total_tokens,
                    delta_input_tokens, delta_cached_input_tokens,
                    delta_cache_write_input_tokens, delta_output_tokens,
                    delta_reasoning_output_tokens, delta_total_tokens,
                    is_baseline, provenance, quality_epoch
                ) VALUES (
                    'unkeyed-current-history', 'codex', $session_id, $observed_at,
                    999, 0, 0, 0, 0, 999,
                    999, 0, 0, 0, 0, 999,
                    0, 'LocalExact', $quality_epoch
                );
                """;
            insert.Parameters.AddWithValue("$session_id", sessionId);
            insert.Parameters.AddWithValue(
                "$observed_at",
                timestamp.AddMilliseconds(1).UtcDateTime.ToString("O"));
            insert.Parameters.AddWithValue(
                "$quality_epoch",
                TelemetryRepository.CurrentQualityEpoch);
            await insert.ExecuteNonQueryAsync();
        }

        await repository.InitializeAsync();

        var overview = await repository.GetOverviewAsync();
        var native = await repository.GetNativeTelemetrySummaryAsync();
        var history = await repository.GetHistoryAsync(hours: 1);
        var flow = await repository.GetTokenFlowSeriesAsync(hours: 1);
        var advancedFlow = await repository.GetAdvancedTokenFlowAsync(
            new TokenFlowQuery(
                timestamp.AddMinutes(-1),
                timestamp.AddMinutes(1),
                BucketSeconds: 5,
                IncludeEmptyBuckets: false));
        var usageReport = await repository.GetUsageReportAsync(
            new UsageReportQuery(
                timestamp.AddMinutes(-1),
                timestamp.AddMinutes(1),
                Period: "total"));
        var session = (await repository.GetSessionsAsync(10))
            .Single(item => item.SessionId == sessionId);
        var analytics = await repository.GetUsageAnalyticsAsync(hours: 1);
        var diagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-accounting-quality");

        Expect(
            overview.Codex.TotalIndexedTokens == 50
            && overview.Codex.ExactDeltaTokensToday == 50,
            "Overview admitted an unkeyed row into exact usage.");
        Expect(
            native.ExactDeltaTokensToday == 50,
            "Native telemetry admitted an unkeyed row into exact usage.");
        Expect(
            history.Sum(static point => point.TotalTokens) == 50,
            "Hourly history admitted an unkeyed row into exact usage.");
        Expect(
            flow.Points.Sum(static point => point.TotalTokens) == 50,
            "Token flow admitted an unkeyed row into exact usage.");
        Expect(
            advancedFlow.Series.Sum(static series => series.TotalTokens) == 50,
            "Advanced token flow admitted an unkeyed row into exact usage.");
        Expect(
            usageReport.Totals.TotalTokens == 50
            && usageReport.Totals.SampleCount == 1,
            "Usage reporting admitted an unkeyed row into exact usage.");
        Expect(
            session.ExactDeltaTokens == 50,
            "Session catalog admitted an unkeyed row into exact usage.");
        Expect(
            analytics.Projects.Sum(static item => item.PeriodExactDeltaTokens) == 50
            && analytics.Models.Sum(static item => item.PeriodExactDeltaTokens) == 50,
            "Usage analytics admitted an unkeyed row into exact usage.");
        Expect(
            diagnostic.State == "degraded"
            && diagnostic.ParsedEvents == 1
            && diagnostic.ParseErrors == 1
            && Math.Abs(diagnostic.CoveragePercent - 50d) < 0.001d
            && diagnostic.Message.Contains(
                "active accounting quality errors",
                StringComparison.Ordinal),
            "Accounting diagnostic hid or misreported unkeyed current history.");

        await using var retained =
            new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath}");
        await retained.OpenAsync();
        await using var retainedCommand = retained.CreateCommand();
        retainedCommand.CommandText =
            """
            SELECT COUNT(*), COALESCE(SUM(delta_total_tokens), 0)
            FROM token_samples
            WHERE event_key = 'unkeyed-current-history';
            """;
        await using var retainedReader = await retainedCommand.ExecuteReaderAsync();
        await retainedReader.ReadAsync();
        Expect(
            retainedReader.GetInt64(0) == 1
            && retainedReader.GetInt64(1) == 999,
            "The conservative exact filter deleted or rewrote retained history.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static Task LogicalTokenIdentityContractAsync()
{
    const string provider = "codex";
    const string firstSession = "40000000-0000-0000-0000-000000000101";
    const string secondSession = "40000000-0000-0000-0000-000000000102";
    var first = EventKeyFactory.CreateLogicalToken(
        provider,
        firstSession,
        tokenOrdinal: 7);
    var relocated = EventKeyFactory.CreateLogicalToken(
        provider,
        firstSession,
        tokenOrdinal: 7);
    var nextOrdinal = EventKeyFactory.CreateLogicalToken(
        provider,
        firstSession,
        tokenOrdinal: 8);
    var otherSession = EventKeyFactory.CreateLogicalToken(
        provider,
        secondSession,
        tokenOrdinal: 7);

    Expect(first == relocated, "Relocating a logical token changed its identity.");
    Expect(first != nextOrdinal, "Different token ordinals were merged.");
    Expect(first != otherSession, "Different canonical sessions were merged.");

    var timestamp = DateTimeOffset.Parse("2026-07-28T02:00:00Z");
    var usage = new TokenUsage(10, 2, 0, 3, 1, 14);
    var originalFingerprint =
        EventKeyFactory.CreateTokenSemanticFingerprint(
            timestamp,
            usage,
            usage,
            1000);
    var rewrittenFingerprint =
        EventKeyFactory.CreateTokenSemanticFingerprint(
            timestamp,
            usage with { ReportedTotalTokens = 15 },
            usage,
            1000);
    Expect(
        originalFingerprint != rewrittenFingerprint,
        "A same-ordinal semantic rewrite was not distinguishable.");
    return Task.CompletedTask;
}

static async Task IngestorSeparatesBaselineAsync()
{
    var directory = Path.Combine(Path.GetTempPath(), "tokenscope-specs", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var databasePath = Path.Combine(directory, "spec.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        var fixtureNow = DateTimeOffset.UtcNow;
        var resetAt = fixtureNow.AddHours(5).ToUnixTimeSeconds();
        const string sourcePath = "rollout-session-00000000-0000-0000-0000-000000000001.jsonl";
        var meta =
            """
            {"timestamp":"__TIMESTAMP__","type":"session_meta","payload":{"id":"00000000-0000-0000-0000-000000000001","cwd":"C:\\workspace","cli_version":"1.2.3"}}
            """.Replace(
                "__TIMESTAMP__",
                fixtureNow.AddMinutes(-2).ToString("O"),
                StringComparison.Ordinal);
        var baseline =
            """
            {"timestamp":"__TIMESTAMP__","type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":10,"cached_input_tokens":2,"cache_write_input_tokens":0,"output_tokens":3,"reasoning_output_tokens":1,"total_tokens":14},"total_token_usage":{"input_tokens":100,"cached_input_tokens":20,"cache_write_input_tokens":0,"output_tokens":30,"reasoning_output_tokens":10,"total_tokens":140},"model_context_window":1000},"rate_limits":{"plan_type":"pro","primary":{"used_percent":10,"window_minutes":300,"resets_at":__RESET_AT__}}}}
            """.Replace(
                "__TIMESTAMP__",
                fixtureNow.AddMinutes(-1).ToString("O"),
                StringComparison.Ordinal).Replace(
                "__RESET_AT__",
                resetAt.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
        var live =
            """
            {"timestamp":"__TIMESTAMP__","type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":5,"cached_input_tokens":1,"cache_write_input_tokens":0,"output_tokens":2,"reasoning_output_tokens":1,"total_tokens":8},"total_token_usage":{"input_tokens":105,"cached_input_tokens":21,"cache_write_input_tokens":0,"output_tokens":32,"reasoning_output_tokens":11,"total_tokens":148},"model_context_window":1000},"rate_limits":{"plan_type":"pro","primary":{"used_percent":11,"window_minutes":300,"resets_at":__RESET_AT__}}}}
            """.Replace(
                "__TIMESTAMP__",
                fixtureNow.ToString("O"),
                StringComparison.Ordinal).Replace(
                "__RESET_AT__",
                resetAt.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
        await ingestor.IngestCodexLineAsync(sourcePath, meta, false, true, "tail_snapshot");
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            baseline,
            false,
            true,
            "tail_snapshot",
            tokenOrdinal: 0);
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            live,
            false,
            false,
            "live_exact",
            tokenOrdinal: 1);
        var overview = await repository.GetOverviewAsync();
        Expect(overview.Codex.IndexedSessions == 1, "Expected one indexed session.");
        Expect(overview.Codex.TotalIndexedTokens == 8, "Exact indexed total was not retained.");
        Expect(
            overview.Codex.CumulativeSnapshotTokens == 148,
            "Latest cumulative snapshot was not retained for diagnostics.");
        Expect(overview.RecentHistory.Sum(item => item.TotalTokens) == 8, "Live delta was not separated from baseline.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task NonstandardSourceWaitsForCanonicalIdentityAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-nonstandard-identity",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var databasePath = Path.Combine(directory, "spec.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        var sourcePath = Path.Combine(directory, "custom-session.jsonl");
        const string sessionId = "71000000-0000-0000-0000-000000000071";
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-5);

        await IngestMetadataAsync(
            ingestor,
            sourcePath,
            TurnContextLine(timestamp.ToString("O"), @"C:\provisional"));
        Expect(
            await repository.CountAsync("sessions") == 0,
            "Metadata without identity manufactured a fallback session row.");

        await IngestMetadataAsync(
            ingestor,
            sourcePath,
            SessionMetaLine(
                timestamp.AddSeconds(1).ToString("O"),
                sessionId,
                @"C:\canonical"));
        await ingestor.IngestCodexLineAsync(
            sourcePath,
            CollectorTokenLine(timestamp.AddSeconds(2), 100),
            includeContent: false,
            treatTokenAsBaseline: true,
            coverage: "tail_snapshot",
            tokenOrdinal: 0);

        var sessions = await repository.GetSessionsAsync(10);
        var storedSource =
            await repository.GetSessionSourcePathAsync("codex", sessionId);
        Expect(
            sessions.Count == 1
            && sessions[0].SessionId == sessionId
            && storedSource == sourcePath
            && sessions[0].ProjectPath == @"C:\canonical",
            "Pre-metadata activity split a nonstandard source into canonical and fallback sessions.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task CollectorIndexesAndTailsAsync()
{
    var directory = Path.Combine(Path.GetTempPath(), "tokenscope-specs", Guid.NewGuid().ToString("N"));
    var fixtureNow = DateTimeOffset.UtcNow;
    var resetAt = fixtureNow.AddHours(5).ToUnixTimeSeconds();
    var sessionsDirectory = Path.Combine(
        directory,
        "sessions",
        fixtureNow.UtcDateTime.ToString("yyyy"),
        fixtureNow.UtcDateTime.ToString("MM"),
        fixtureNow.UtcDateTime.ToString("dd"));
    Directory.CreateDirectory(sessionsDirectory);
    var databasePath = Path.Combine(directory, "spec.db");
    var sessionPath = Path.Combine(
        sessionsDirectory,
        $"rollout-{fixtureNow.UtcDateTime:yyyy-MM-ddTHH-mm-ss}-00000000-0000-0000-0000-000000000002.jsonl");
    var meta =
        """
        {"timestamp":"__TIMESTAMP__","type":"session_meta","payload":{"id":"00000000-0000-0000-0000-000000000002","cwd":"C:\\workspace","cli_version":"1.2.3"}}
        """.Replace(
            "__TIMESTAMP__",
            fixtureNow.AddMinutes(-2).ToString("O"),
            StringComparison.Ordinal);
    var baseline =
        """
        {"timestamp":"__TIMESTAMP__","type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":10,"cached_input_tokens":2,"cache_write_input_tokens":0,"output_tokens":3,"reasoning_output_tokens":1,"total_tokens":14},"total_token_usage":{"input_tokens":100,"cached_input_tokens":20,"cache_write_input_tokens":0,"output_tokens":30,"reasoning_output_tokens":10,"total_tokens":140},"model_context_window":1000},"rate_limits":{"plan_type":"pro","primary":{"used_percent":10,"window_minutes":300,"resets_at":__RESET_AT__}}}}
        """.Replace(
            "__TIMESTAMP__",
            fixtureNow.AddMinutes(-1).ToString("O"),
            StringComparison.Ordinal).Replace(
            "__RESET_AT__",
            resetAt.ToString(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    var live =
        """
        {"timestamp":"__TIMESTAMP__","type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":5,"cached_input_tokens":1,"cache_write_input_tokens":0,"output_tokens":2,"reasoning_output_tokens":1,"total_tokens":8},"total_token_usage":{"input_tokens":105,"cached_input_tokens":21,"cache_write_input_tokens":0,"output_tokens":32,"reasoning_output_tokens":11,"total_tokens":148},"model_context_window":1000},"rate_limits":{"plan_type":"pro","primary":{"used_percent":11,"window_minutes":300,"resets_at":__RESET_AT__}}}}
        """.Replace(
            "__TIMESTAMP__",
            fixtureNow.ToString("O"),
            StringComparison.Ordinal).Replace(
            "__RESET_AT__",
            resetAt.ToString(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    var zeroDeltaRefresh =
        """
        {"timestamp":"__TIMESTAMP__","type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":5,"cached_input_tokens":1,"cache_write_input_tokens":0,"output_tokens":2,"reasoning_output_tokens":1,"total_tokens":8},"total_token_usage":{"input_tokens":105,"cached_input_tokens":21,"cache_write_input_tokens":0,"output_tokens":32,"reasoning_output_tokens":11,"total_tokens":148},"model_context_window":1000},"rate_limits":{"plan_type":"pro","primary":{"used_percent":12,"window_minutes":300,"resets_at":__RESET_AT__}}}}
        """.Replace(
            "__TIMESTAMP__",
            fixtureNow.AddSeconds(1).ToString("O"),
            StringComparison.Ordinal).Replace(
            "__RESET_AT__",
            resetAt.ToString(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);

    await File.WriteAllTextAsync(sessionPath, meta + "\n" + baseline + "\n");
    var repository = new TelemetryRepository(databasePath);
    await repository.InitializeAsync();
    var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
    await using var collector = new CodexCollector(
        new CodexCollectorOptions
        {
            SessionsRoot = Path.Combine(directory, "sessions"),
            CaptureMessageContent = false,
            WarmSessionLimit = 8,
            ChangeDebounceMilliseconds = 100,
            ColdIndexDelayMilliseconds = 1
        },
        ingestor,
        repository);

    try
    {
        await collector.StartAsync();
        Expect(await repository.CountAsync("sessions") == 1, "Snapshot session was not indexed.");
        Expect(await repository.CountAsync("token_samples") == 1, "Snapshot token sample was not indexed.");

        var split = live.Length / 2;
        await File.AppendAllTextAsync(sessionPath, live[..split]);
        await Task.Delay(250);
        Expect(await repository.CountAsync("token_samples") == 1, "Incomplete live line was ingested.");
        await File.AppendAllTextAsync(sessionPath, live[split..] + "\n");
        await WaitUntilAsync(
            async () => await repository.CountAsync("token_samples") == 2,
            TimeSpan.FromSeconds(5));
        var overview = await repository.GetOverviewAsync();
        Expect(overview.RecentHistory.Sum(item => item.TotalTokens) == 8, "Live tail delta is wrong.");

        await File.AppendAllTextAsync(sessionPath, zeroDeltaRefresh + "\n");
        await WaitUntilAsync(
            async () =>
            {
                var checkpoint = await repository.GetCheckpointAsync(sessionPath);
                return checkpoint?.ByteOffset == new FileInfo(sessionPath).Length
                       && checkpoint.NextTokenOrdinal == 3
                       && await repository.CountAsync("quota_samples") == 3;
            },
            TimeSpan.FromSeconds(5));
        var report = await repository.GetUsageReportAsync(
            new UsageReportQuery(
                fixtureNow.AddMinutes(-2),
                fixtureNow.AddMinutes(2),
                Period: "total"));
        Expect(
            await repository.CountAsync("token_samples") == 2
            && report.Totals.TotalTokens == 8
            && report.Totals.SampleCount == 1,
            "A six-component zero delta wrote a token row or changed report samples.");
    }
    finally
    {
        await collector.StopAsync();
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task CollectorDebounceIsBoundedAndExactAsync()
{
    Expect(
        CodexCollector.CalculatePathDebounceDelayMilliseconds(
            firstChangeMilliseconds: 1_000,
            lastChangeMilliseconds: 1_120,
            nowMilliseconds: 1_179,
            quietMilliseconds: 180,
            maximumMilliseconds: 500) == 121,
        "A later change did not reset the deterministic quiet edge.");
    Expect(
        CodexCollector.CalculatePathDebounceDelayMilliseconds(
            firstChangeMilliseconds: 1_000,
            lastChangeMilliseconds: 1_120,
            nowMilliseconds: 1_300,
            quietMilliseconds: 180,
            maximumMilliseconds: 500) == 0,
        "The deterministic quiet edge did not become due exactly on time.");
    Expect(
        CodexCollector.CalculatePathDebounceDelayMilliseconds(
            firstChangeMilliseconds: 1_000,
            lastChangeMilliseconds: 1_450,
            nowMilliseconds: 1_499,
            quietMilliseconds: 180,
            maximumMilliseconds: 500) == 1,
        "Continuous changes were not held until the deterministic maximum edge.");
    Expect(
        CodexCollector.CalculatePathDebounceDelayMilliseconds(
            firstChangeMilliseconds: 1_000,
            lastChangeMilliseconds: 1_450,
            nowMilliseconds: 1_500,
            quietMilliseconds: 180,
            maximumMilliseconds: 500) == 0,
        "The deterministic maximum edge did not bound continuous changes.");

    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-debounce-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsDirectory = Path.Combine(
        directory,
        "sessions",
        "2026",
        "07",
        "27");
    Directory.CreateDirectory(sessionsDirectory);
    var databasePath = Path.Combine(directory, "spec.db");
    const string sessionId = "00000000-0000-0000-0000-000000000003";
    var sessionPath = Path.Combine(
        sessionsDirectory,
        $"rollout-2026-07-27T02-00-00-{sessionId}.jsonl");
    var startedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
    var meta = System.Text.Json.JsonSerializer.Serialize(
        new
        {
            timestamp = startedAt,
            type = "session_meta",
            payload = new
            {
                id = sessionId,
                cwd = @"C:\workspace",
                cli_version = "1.2.3"
            }
        });
    await File.WriteAllTextAsync(
        sessionPath,
        meta + "\n" + CollectorTokenLine(startedAt.AddSeconds(1), 100) + "\n");

    var repository = new TelemetryRepository(databasePath);
    await repository.InitializeAsync();
    await using var collector = new CodexCollector(
        new CodexCollectorOptions
        {
            SessionsRoot = Path.Combine(directory, "sessions"),
            CaptureMessageContent = false,
            EnableFileSystemWatcher = true,
            WarmSessionLimit = 8,
            ChangeDebounceMilliseconds = 180,
            MaximumChangeDebounceMilliseconds = 500,
            ColdIndexDelayMilliseconds = 1
        },
        new TelemetryIngestor(new CodexEventParser(), repository),
        repository);

    try
    {
        await collector.StartAsync();
        await Task.Delay(250);
        Expect(
            await repository.CountAsync("token_samples") == 1,
            "The debounce fixture did not begin with one baseline sample.");

        for (var index = 1; index <= 5; index++)
        {
            await File.AppendAllTextAsync(
                sessionPath,
                CollectorTokenLine(
                    startedAt.AddSeconds(index + 1),
                    100 + (index * 10)) + "\n");
        }

        await WaitUntilAsync(
            async () => await repository.CountAsync("token_samples") == 6,
            TimeSpan.FromSeconds(5));
        var burstCheckpoint = await repository.GetCheckpointAsync(sessionPath);
        var burstOverview = await repository.GetOverviewAsync();
        Expect(
            burstCheckpoint is not null
            && burstCheckpoint.PendingReason is null
            && burstCheckpoint.ByteOffset == new FileInfo(sessionPath).Length
            && burstOverview.Codex.TotalIndexedTokens == 50,
            "The coalesced burst did not publish one exact EOF state: "
            + $"pending={burstCheckpoint?.PendingReason ?? "<null>"}, "
            + $"offset={burstCheckpoint?.ByteOffset}, "
            + $"length={new FileInfo(sessionPath).Length}, "
            + $"tokens={burstOverview.Codex.TotalIndexedTokens}.");

        for (var index = 6; index <= 25; index++)
        {
            await File.AppendAllTextAsync(
                sessionPath,
                CollectorTokenLine(
                    startedAt.AddSeconds(index + 1),
                    100 + (index * 10)) + "\n");
        }

        await WaitUntilAsync(
            async () => await repository.CountAsync("token_samples") == 26,
            TimeSpan.FromSeconds(5));

        var completeBoundary = new FileInfo(sessionPath).Length;
        var partialLine = CollectorTokenLine(startedAt.AddSeconds(27), 360);
        var split = partialLine.Length / 2;
        await File.AppendAllTextAsync(sessionPath, partialLine[..split]);
        await WaitUntilAsync(
            async () =>
            {
                var checkpoint = await repository.GetCheckpointAsync(sessionPath);
                return checkpoint?.PendingReason == "incomplete_tail"
                       && checkpoint.ByteOffset == completeBoundary;
            },
            TimeSpan.FromSeconds(5));
        Expect(
            await repository.CountAsync("token_samples") == 26,
            "An incomplete burst tail was ingested before its newline.");

        await File.AppendAllTextAsync(sessionPath, partialLine[split..] + "\n");
        await WaitUntilAsync(
            async () => await repository.CountAsync("token_samples") == 27,
            TimeSpan.FromSeconds(5));
        var finalCheckpoint = await repository.GetCheckpointAsync(sessionPath);
        var overview = await repository.GetOverviewAsync();
        Expect(
            finalCheckpoint is not null
            && finalCheckpoint.PendingReason is null
            && finalCheckpoint.ByteOffset == new FileInfo(sessionPath).Length
            && overview.Codex.TotalIndexedTokens == 260,
            "Completed burst data did not publish one exact EOF checkpoint and exact deltas: "
            + $"pending={finalCheckpoint?.PendingReason ?? "<null>"}, "
            + $"offset={finalCheckpoint?.ByteOffset}, "
            + $"length={new FileInfo(sessionPath).Length}, "
            + $"nextOrdinal={finalCheckpoint?.NextTokenOrdinal}, "
            + $"contract={finalCheckpoint?.TokenOrdinalContract}, "
            + $"tokens={overview.Codex.TotalIndexedTokens}.");
    }
    finally
    {
        await collector.StopAsync();
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task CollectorForegroundFlushIsPendingOnlyAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-foreground-flush-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsDirectory = Path.Combine(directory, "sessions", "2026", "08", "12");
    Directory.CreateDirectory(sessionsDirectory);
    var sessionId = "00000000-0000-0000-0000-000000000046";
    var sessionPath = Path.Combine(
        sessionsDirectory,
        $"rollout-2026-08-12T12-00-00-{sessionId}.jsonl");
    var startedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
    var meta = System.Text.Json.JsonSerializer.Serialize(
        new
        {
            timestamp = startedAt,
            type = "session_meta",
            payload = new { id = sessionId, cwd = @"C:\workspace", cli_version = "1.2.3" }
        });
    await File.WriteAllTextAsync(
        sessionPath,
        meta + "\n" + CollectorTokenLine(startedAt.AddSeconds(1), 100) + "\n");

    var databasePath = Path.Combine(directory, "spec.db");
    var repository = new TelemetryRepository(databasePath);
    await repository.InitializeAsync();
    var blockProcessing = 0;
    var processingReached = new TaskCompletionSource(
        TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseProcessing = new TaskCompletionSource(
        TaskCreationOptions.RunContinuationsAsynchronously);
    await using var collector = new CodexCollector(
        new CodexCollectorOptions
        {
            SessionsRoot = Path.Combine(directory, "sessions"),
            CaptureMessageContent = false,
            EnableFileSystemWatcher = true,
            WarmSessionLimit = 8,
            ChangeDebounceMilliseconds = 4_000,
            MaximumChangeDebounceMilliseconds = 5_000,
            ColdIndexDelayMilliseconds = 1,
            AfterReadBeforeContinuityProofAsync = async (_, _, _, token) =>
            {
                if (Volatile.Read(ref blockProcessing) == 0)
                {
                    return;
                }

                processingReached.TrySetResult();
                await releaseProcessing.Task.WaitAsync(token);
            }
        },
        new TelemetryIngestor(new CodexEventParser(), repository),
        repository);
    var dataChanged = 0;
    collector.DataChanged += (_, _) => Interlocked.Increment(ref dataChanged);

    try
    {
        await collector.StartAsync();
        await collector.ColdIndexCompletion;
        var baselineChanged = Volatile.Read(ref dataChanged);
        var baselineCount = await repository.CountAsync("token_samples");
        Expect(baselineCount == 1, "Foreground-flush fixture did not establish its baseline.");

        var artifactsBeforeEmptyFlush = new[]
        {
            ReadArtifactFingerprint(databasePath),
            ReadArtifactFingerprint(databasePath + "-wal")
        };
        var emptyFlushCount = await collector.FlushPendingChangesAsync();
        var artifactsAfterEmptyFlush = new[]
        {
            ReadArtifactFingerprint(databasePath),
            ReadArtifactFingerprint(databasePath + "-wal")
        };
        Expect(emptyFlushCount == 0, "A foreground flush claimed work with no pending path.");
        Expect(
            await repository.CountAsync("token_samples") == baselineCount
            && Volatile.Read(ref dataChanged) == baselineChanged
            && artifactsBeforeEmptyFlush.SequenceEqual(artifactsAfterEmptyFlush),
            "An empty foreground flush wrote data or published DataChanged.");

        await File.AppendAllTextAsync(
            sessionPath,
            CollectorTokenLine(startedAt.AddSeconds(2), 150) + "\n");
        await Task.Delay(150);
        Expect(
            await repository.CountAsync("token_samples") == 1,
            "The long regular debounce did not hold the pending fixture.");

        Volatile.Write(ref blockProcessing, 1);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var firstFlushTask = collector.FlushPendingChangesAsync();
        await processingReached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var concurrentFlushTask = collector.FlushPendingChangesAsync();
        await Task.Delay(100);
        Expect(
            !concurrentFlushTask.IsCompleted,
            "A foreground snapshot raced a path already claimed by the worker.");
        releaseProcessing.TrySetResult();
        var flushedPaths = await firstFlushTask;
        var concurrentFlushedPaths = await concurrentFlushTask;
        stopwatch.Stop();
        Volatile.Write(ref blockProcessing, 0);
        var checkpoint = await repository.GetCheckpointAsync(sessionPath);
        Expect(flushedPaths == 1, "Foreground flush did not claim exactly one pending path.");
        Expect(
            concurrentFlushedPaths == 0,
            "A concurrent foreground flush claimed or duplicated in-flight work.");
        Expect(
            stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"Foreground flush waited for the regular debounce: {stopwatch.Elapsed}.");
        Expect(
            await repository.CountAsync("token_samples") == 2
            && checkpoint?.ByteOffset == new FileInfo(sessionPath).Length,
            "Foreground flush returned before the pending path committed exactly to EOF.");

        var producer = Task.Run(
            async () =>
            {
                for (var index = 0; index < 12; index++)
                {
                    await File.AppendAllTextAsync(
                        sessionPath,
                        CollectorTokenLine(
                            startedAt.AddSeconds(index + 3),
                            160 + (index * 10)) + "\n");
                    await Task.Delay(40);
                }
            });
        await Task.Delay(150);
        var sustainedStopwatch = System.Diagnostics.Stopwatch.StartNew();
        var sustainedFirstFlush = await collector.FlushPendingChangesAsync();
        sustainedStopwatch.Stop();
        await producer;
        await Task.Delay(150);
        await collector.FlushPendingChangesAsync();
        var sustainedCheckpoint = await repository.GetCheckpointAsync(sessionPath);
        Expect(
            sustainedFirstFlush == 1
            && sustainedStopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"Focused catch-up did not advance sustained writes promptly: "
            + $"paths={sustainedFirstFlush}, elapsed={sustainedStopwatch.Elapsed}.");
        Expect(
            await repository.CountAsync("token_samples") == 14
            && sustainedCheckpoint?.ByteOffset == new FileInfo(sessionPath).Length,
            "Focused catch-up lost or duplicated sustained appends before final EOF.");

        var afterFlushChanged = Volatile.Read(ref dataChanged);
        Expect(
            await collector.FlushPendingChangesAsync() == 0
            && Volatile.Read(ref dataChanged) == afterFlushChanged,
            "A repeated foreground flush reprocessed an already committed path.");
    }
    finally
    {
        await collector.StopAsync();
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task CollectorForegroundFallbackFindsMissedWarmAppendAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-foreground-fallback-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsDirectory = Path.Combine(directory, "sessions", "2026", "08", "12");
    Directory.CreateDirectory(sessionsDirectory);
    var sessionId = "00000000-0000-0000-0000-000000000047";
    var sessionPath = Path.Combine(
        sessionsDirectory,
        $"rollout-2026-08-12T12-00-00-{sessionId}.jsonl");
    var startedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
    var meta = System.Text.Json.JsonSerializer.Serialize(
        new
        {
            timestamp = startedAt,
            type = "session_meta",
            payload = new { id = sessionId, cwd = @"C:\workspace", cli_version = "1.2.3" }
        });
    await File.WriteAllTextAsync(
        sessionPath,
        meta + "\n" + CollectorTokenLine(startedAt.AddSeconds(1), 100) + "\n");

    var databasePath = Path.Combine(directory, "spec.db");
    var repository = new TelemetryRepository(databasePath);
    await repository.InitializeAsync();
    await using var collector = new CodexCollector(
        new CodexCollectorOptions
        {
            SessionsRoot = Path.Combine(directory, "sessions"),
            CaptureMessageContent = false,
            EnableFileSystemWatcher = false,
            WarmSessionLimit = 8,
            ColdIndexDelayMilliseconds = 1
        },
        new TelemetryIngestor(new CodexEventParser(), repository),
        repository);
    var dataChanged = 0;
    collector.DataChanged += (_, _) => Interlocked.Increment(ref dataChanged);

    try
    {
        await collector.StartAsync();
        await collector.ColdIndexCompletion;
        var baselineCount = await repository.CountAsync("token_samples");
        var baselineCheckpoint = await repository.GetCheckpointAsync(sessionPath);
        var baselineChanged = Volatile.Read(ref dataChanged);
        Expect(
            baselineCount == 1 && baselineCheckpoint is not null,
            "Foreground fallback fixture did not establish a baseline.");

        var artifactsBeforeNoChange = new[]
        {
            ReadArtifactFingerprint(databasePath),
            ReadArtifactFingerprint(databasePath + "-wal")
        };
        var unchanged = await collector.FlushForegroundChangesAsync();
        var artifactsAfterNoChange = new[]
        {
            ReadArtifactFingerprint(databasePath),
            ReadArtifactFingerprint(databasePath + "-wal")
        };
        Expect(
            unchanged == 0
            && await repository.CountAsync("token_samples") == baselineCount
            && Volatile.Read(ref dataChanged) == baselineChanged
            && artifactsBeforeNoChange.SequenceEqual(artifactsAfterNoChange),
            "An unchanged known-path probe wrote data or published DataChanged.");

        await File.AppendAllTextAsync(
            sessionPath,
            CollectorTokenLine(startedAt.AddSeconds(2), 150) + "\n");
        var appendedFile = new FileInfo(sessionPath);
        appendedFile.Refresh();
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                         $"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE collector_checkpoints
                SET file_length = $file_length,
                    last_write_at = $last_write_at
                WHERE source_path = $source_path;
                """;
            command.Parameters.AddWithValue("$file_length", appendedFile.Length);
            command.Parameters.AddWithValue(
                "$last_write_at",
                appendedFile.LastWriteTimeUtc.ToString("O"));
            command.Parameters.AddWithValue("$source_path", sessionPath);
            Expect(
                await command.ExecuteNonQueryAsync() == 1,
                "The lagging-checkpoint fault injection did not update one row.");
        }
        await Task.Delay(100);
        var laggingCheckpoint = await repository.GetCheckpointAsync(sessionPath);
        Expect(
            await repository.CountAsync("token_samples") == baselineCount
            && baselineCheckpoint is not null
            && laggingCheckpoint is not null
            && laggingCheckpoint.ByteOffset == baselineCheckpoint.ByteOffset
            && laggingCheckpoint.FileLength == appendedFile.Length
            && laggingCheckpoint.LastWriteAt.UtcDateTime
               == appendedFile.LastWriteTimeUtc,
            "The disabled-watcher fixture did not retain a metadata-current, offset-lagging checkpoint.");

        await Task.WhenAll(
            collector.FlushForegroundChangesAsync(),
            collector.FlushForegroundChangesAsync());
        var checkpoint = await repository.GetCheckpointAsync(sessionPath);
        var overview = await repository.GetOverviewAsync();
        Expect(
            await repository.CountAsync("token_samples") == 2
            && overview.Codex.TotalIndexedTokens == 50
            && checkpoint?.ByteOffset == new FileInfo(sessionPath).Length
            && checkpoint.PendingReason is null,
            "Concurrent foreground fallback did not recover the missed append exactly once.");
    }
    finally
    {
        await collector.StopAsync();
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static string ReadArtifactFingerprint(string path)
{
    if (!File.Exists(path))
    {
        return "missing";
    }

    using var stream = new FileStream(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete);
    var hash = System.Security.Cryptography.SHA256.HashData(stream);
    return $"{stream.Length}:{Convert.ToHexString(hash)}";
}

static async Task LiveTailDiagnosticRecoversImmediatelyAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-live-tail-diagnostic-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
    await repository.InitializeAsync();
    await using var collector = new CodexCollector(
        new CodexCollectorOptions
        {
            SessionsRoot = Path.Combine(directory, "sessions"),
            EnableFileSystemWatcher = false,
            LiveTailDiagnosticIntervalMilliseconds = 60_000
        },
        new TelemetryIngestor(new CodexEventParser(), repository),
        repository);

    var collectorType = typeof(CodexCollector);
    var writeLive = collectorType.GetMethod(
        "WriteLiveTailDiagnosticIfDueAsync",
        System.Reflection.BindingFlags.Instance
        | System.Reflection.BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Live-tail diagnostic method was not found.");
    var writeDiagnostic = collectorType.GetMethod(
        "WriteDiagnosticAsync",
        System.Reflection.BindingFlags.Instance
        | System.Reflection.BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Diagnostic method was not found.");

    try
    {
        await (Task)(writeLive.Invoke(collector, null)
            ?? throw new InvalidOperationException("Live-tail diagnostic did not return a task."));
        await (Task)(writeDiagnostic.Invoke(
            collector,
            ["degraded", "Transient storage failure."])
            ?? throw new InvalidOperationException("Degraded diagnostic did not return a task."));
        await (Task)(writeLive.Invoke(collector, null)
            ?? throw new InvalidOperationException("Recovery diagnostic did not return a task."));

        var diagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-local-jsonl");
        Expect(
            diagnostic.State == "healthy"
            && diagnostic.Message == "Live tail is current.",
            "A transient degraded state suppressed the immediate healthy recovery diagnostic.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static async Task RepositoryUsesBoundedWalCheckpointAsync()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-wal-checkpoint-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
    await repository.InitializeAsync();
    var openAsync = typeof(TelemetryRepository).GetMethod(
        "OpenAsync",
        System.Reflection.BindingFlags.Instance
        | System.Reflection.BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Repository OpenAsync was not found.");

    try
    {
        var openTask = (Task<Microsoft.Data.Sqlite.SqliteConnection>)(
            openAsync.Invoke(repository, [CancellationToken.None])
            ?? throw new InvalidOperationException("Repository OpenAsync did not return a task."));
        await using var connection = await openTask;
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_autocheckpoint;";
        var pages = Convert.ToInt32(await command.ExecuteScalarAsync());
        Expect(
            pages == 8192,
            $"Repository WAL checkpoint interval was {pages}, expected 8192 pages.");
    }
    finally
    {
        SqliteConnectionPoolClear();
        Directory.Delete(directory, recursive: true);
    }
}

static string CollectorTokenLine(DateTimeOffset timestamp, long totalTokens)
{
    var usage = new
    {
        input_tokens = totalTokens,
        cached_input_tokens = 0,
        cache_write_input_tokens = 0,
        output_tokens = 0,
        reasoning_output_tokens = 0,
        total_tokens = totalTokens
    };
    return System.Text.Json.JsonSerializer.Serialize(
        new
        {
            timestamp,
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new
                {
                    last_token_usage = usage,
                    total_token_usage = usage,
                    model_context_window = 1000
                },
                rate_limits = new
                {
                    plan_type = "pro",
                    primary = new
                    {
                        used_percent = 10,
                        window_minutes = 300
                    }
                }
            }
        });
}

static Task CanonicalSessionIdentityConvergesAcrossPathsAsync()
{
    var fileSessionId = Guid.NewGuid();
    var otherSessionId = Guid.NewGuid();
    var canonicalPath = Path.Combine(
        "sessions",
        $"rollout-2026-07-30T00-00-00-{fileSessionId:D}.jsonl");
    var nonstandardPath = Path.Combine("sessions", "custom-source.jsonl");
    var fixtures = new[]
    {
        new
        {
            Name = "matching canonical metadata",
            Path = canonicalPath,
            MetadataSessionId = fileSessionId.ToString("B").ToUpperInvariant(),
            ExpectedCanonicalSessionId = fileSessionId.ToString("D"),
            ExpectedFallback = false,
            ExpectedMismatch = false
        },
        new
        {
            Name = "foreign canonical metadata",
            Path = canonicalPath,
            MetadataSessionId = otherSessionId.ToString("D"),
            ExpectedCanonicalSessionId = fileSessionId.ToString("D"),
            ExpectedFallback = false,
            ExpectedMismatch = true
        },
        new
        {
            Name = "metadata canonical nonstandard source",
            Path = nonstandardPath,
            MetadataSessionId = otherSessionId.ToString("D"),
            ExpectedCanonicalSessionId = otherSessionId.ToString("D"),
            ExpectedFallback = false,
            ExpectedMismatch = false
        },
        new
        {
            Name = "deterministic fallback",
            Path = nonstandardPath,
            MetadataSessionId = "not-a-session-guid",
            ExpectedCanonicalSessionId =
                CanonicalSessionIdentity.CreateFallback(nonstandardPath),
            ExpectedFallback = true,
            ExpectedMismatch = false
        }
    };

    foreach (var fixture in fixtures)
    {
        var live = TelemetryIngestor.ResolveCanonicalSessionIdentity(
            fixture.Path,
            fixture.MetadataSessionId);
        var history = CodexHistoryBackfill.ResolveCanonicalSessionIdentity(
            fixture.Path,
            fixture.MetadataSessionId);
        var repair = CodexCollector.ResolveCanonicalSessionIdentity(
            fixture.Path,
            fixture.MetadataSessionId);

        Expect(
            live == history && history == repair,
            $"{fixture.Name} diverged across live, history, and repair identity paths.");
        Expect(
            live.CanonicalSessionId == fixture.ExpectedCanonicalSessionId
            && live.UsesFallback == fixture.ExpectedFallback
            && live.MetadataMismatch == fixture.ExpectedMismatch,
            $"{fixture.Name} changed canonical, fallback, or mismatch semantics.");
    }

    if (OperatingSystem.IsWindows())
    {
        var windowsFallbackPath = Path.GetFullPath(
            Path.Combine(
                Path.GetTempPath(),
                "TokenScope-Canonical-Identity",
                "Custom-Source.jsonl"));
        var windowsFallbackPathCaseVariant =
            windowsFallbackPath.ToUpperInvariant();
        var windowsFallbackDecisions = new[]
        {
            TelemetryIngestor.ResolveCanonicalSessionIdentity(
                windowsFallbackPath,
                "not-a-session-guid"),
            TelemetryIngestor.ResolveCanonicalSessionIdentity(
                windowsFallbackPathCaseVariant,
                "not-a-session-guid"),
            CodexHistoryBackfill.ResolveCanonicalSessionIdentity(
                windowsFallbackPath,
                "not-a-session-guid"),
            CodexHistoryBackfill.ResolveCanonicalSessionIdentity(
                windowsFallbackPathCaseVariant,
                "not-a-session-guid"),
            CodexCollector.ResolveCanonicalSessionIdentity(
                windowsFallbackPath,
                "not-a-session-guid"),
            CodexCollector.ResolveCanonicalSessionIdentity(
                windowsFallbackPathCaseVariant,
                "not-a-session-guid")
        };
        var expectedWindowsFallback =
            windowsFallbackDecisions[0].CanonicalSessionId;

        Expect(
            windowsFallbackDecisions.All(
                decision =>
                    decision.CanonicalSessionId == expectedWindowsFallback
                    && decision.UsesFallback
                    && !decision.MetadataMismatch),
            "Windows path casing split one anonymous source across live, history, or repair fallback identities.");

        var differentPathFallback =
            TelemetryIngestor.ResolveCanonicalSessionIdentity(
                Path.Combine(
                    Path.GetDirectoryName(windowsFallbackPath)!,
                    "Other-Source.jsonl"),
                "not-a-session-guid");
        Expect(
            differentPathFallback.CanonicalSessionId
            != expectedWindowsFallback,
            "Distinct Windows source paths collapsed to one fallback identity.");
    }

    return Task.CompletedTask;
}

static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
{
    var deadline = DateTimeOffset.UtcNow + timeout;
    while (DateTimeOffset.UtcNow < deadline)
    {
        if (await condition())
        {
            return;
        }

        await Task.Delay(50);
    }

    throw new TimeoutException("Condition was not met before timeout.");
}

static void SqliteConnectionPoolClear()
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
}

static void Expect(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

internal static class FixturePath
{
    // Absolute on every system: C:\workspace\a on Windows, /workspace/a elsewhere. Only the words count, nothing is created there.
    // Not below the temporary folder: a .git in one of the folders above it would change the project.
    internal static string Rooted(params string[] parts) =>
        Path.Combine([Path.GetPathRoot(Path.GetTempPath())!, .. parts]);

    // The same folder as another program may write it: c:/workspace/a on Windows. Elsewhere case matters: //workspace//a.
    internal static string Respelled(string path) =>
        OperatingSystem.IsWindows() ? path.ToLowerInvariant().Replace('\\', '/') : path.Replace("/", "//");
}
