using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

if (args.Length > 0
    && string.Equals(
        args[0],
        "--real-history-probe",
        StringComparison.OrdinalIgnoreCase))
{
    return await RealHistoryCorpusProbe.RunAsync(args[1..]);
}

var specs = new List<(string Name, Func<Task> Run)>
{
    ("Ledger discovery keeps time ties and sees additions on the next sweep", RolloutEnumerationAsync),
    ("Forecast ignores restamped inherited settings and unverified legacy tiers", ForecastIgnoresInheritedModelAndTierAsync),
    ("Forecast model attribution follows recorded turn time instead of the current session model", ForecastModelsFollowTurnTimeAsync),
    ("Forecast quota evidence excludes local observations and older account series", ForecastQuotaUsesCurrentOfficialSeriesAsync),
    ("Verified fork suffix resumes with only later parent pages and rejects unproven prefixes", ProvenForkSuffixWithLaterParentPagesAsync),
    ("Proven unique fork suffix resumes when its parent source disappears", ProvenUniqueForkResumesWithoutParentAsync),
    ("All-copied fork prefix stays blocked without its parent", CopiedForkCannotResumeWithoutParentAsync),
    ("Blocked history sources cannot starve later root replay", BlockedSourcesCannotStarveRootsAsync),
    ("Unavailable old sources retain quality gaps without blocking the current sweep", UnavailableOldSourceDoesNotBlockCurrentSweepAsync),
    ("Paginated rollouts merge sessions without inherited totals or ordinal collisions", PaginatedRolloutsAsync),
    ("Speed metadata reuse expires at 100 ms", SpeedRefreshDeadlineAsync),
    ("Source stat: every reader sees an old session that grows behind an open handle", SourceFileStatSpecs.HeldOpenGrowthAsync),
    ("Source stat: folder watchers hear of growth behind an open handle after a round", SourceFileStatSpecs.WatcherHearsHeldOpenGrowthAsync),
    ("Source stat: random writes, moves, twins and replacements give the answers of a full refresh", SourceFileStatSpecs.SameAnswersAsync),
    ("Source stat: a folder that was unreadable comes back with what was written meanwhile", SourceFileStatSpecs.UnreadableFolderAsync),
    ("Source stat: concurrent readers never get an answer older than their question", SourceFileStatSpecs.NeverOlderThanTheQuestionAsync),
    ("Source stat: existence is the framework's own answer", SourceFileStatSpecs.ExistsAsync),
    ("Source stat: a file with an impossible creation time does not end the round", SourceFileStatSpecs.ImpossibleTimeAsync),
    ("Memoized and direct path checks agree on missing, restricted and linked ancestors", InventoryRegressionSpecs.CheckPathSemanticsAsync),
    ("Scheduled discovery remembers only regular directories of the current batch", BatchDirectoriesAsync),
    ("Batch-end coverage refreshes untouched files even within 100 ms", CoverageAfterGrowthAsync),
    ("Disabled and missing-root busy gates avoid filesystem work", DisabledAndBusyGatesAsync),
    ("Busy backfill avoids discovery and resumes source growth when idle",
        BusyBackfillAvoidsDiscoveryUntilIdleAsync),
    ("Young pending files report ineligible without a zero-work progress loop",
        YoungPendingFileIsIneligibleAsync),
    ("Young pending files prevent completion after older work finishes",
        YoungPendingAfterEligibleFileDoesNotCompleteAsync),
    ("EOF pending checkpoints remain unresolved until their state completes",
        EofPendingCheckpointDoesNotCompleteAsync),
    ("Progress batches reuse one source manifest and refresh after a sweep",
        ProgressBatchesReuseSourceManifestAsync),
    ("Long progress sweeps rediscover newly archived sources before completion",
        ProgressSweepsRediscoverNewSourcesAsync),
    ("History replay throughput limits stay bounded without forcing 4 MiB gaps",
        HistoryReplayThroughputLimitsAreBoundedAsync),
    ("Access-denied history subtrees are isolated, retried, and recovered",
        AccessDeniedSubtreeIsRetriedAsync),
    ("Active rollouts moved to archive during discovery are retried exactly once",
        ActiveRolloutMoveDuringDiscoveryIsRetriedAsync),
    ("Token flow aggregates all six dimensions into real 15-minute buckets",
        TokenFlowAggregatesFifteenMinuteBucketsAsync),
    ("Token flow distinguishes exact, no-event, pending, source-gap, and unavailable buckets",
        TokenFlowDistinguishesMissingFromObservedZeroAsync),
    ("Token flow coarsens over-fine requests to at most 500 points",
        TokenFlowCoarsensOverFineRequestsAsync),
    ("Token flow exposes exact coverage for custom and all-history windows",
        TokenFlowCustomAndAllHistoryWindowsAsync),
    ("Anonymous source copies remain baseline unknown evidence",
        AnonymousSourceCopiesRemainBaselineUnknownAsync),
    ("Full replay upgrades a snapshot baseline to an exact sample", BaselineUpgradeAsync),
    ("History semantic conflicts quarantine every later ordinal",
        HistorySemanticConflictQuarantinesSuffixAsync),
    ("Fork anchors choose the highest ordinal at a shared timestamp",
        LatestTokenAnchorUsesOrdinalAsync),
    ("Byte budget pauses and resumes a file without double counting", BudgetedResumeAsync),
    ("History checkpoint progress never reassigns the same owner", HistoryCheckpointProgressKeepsOwnerAsync),
    ("Corrupt and oversized records break the exact delta chain", CorruptRecordsBreakDeltaChainAsync),
    ("Full replay ignores copied ancestor session identities", ForkHistoryKeepsCanonicalFilenameIdentityAsync),
    ("Mid-file resume restores canonical filename identity without line one", MidFileResumeKeepsCanonicalFilenameIdentityAsync),
    ("Fork replay deduplicates copied prefix across checkpoint restart", ForkReplayDeduplicatesCopiedPrefixAcrossRestartAsync),
    ("Grown fork parents are replayed before older blocked children",
        GrownForkParentIsReplayedBeforeBlockedChildAsync),
    ("Case-variant child aliases do not abort dependency ordering",
        CaseVariantHistoryDependenciesAreMergedAsync),
    ("First unique fork token recovers only a proven last-usage delta",
        ForkFirstUniqueLastUsageRecoveryIsConservativeAsync),
    ("Recovered first unique fork replay survives pause resume and append",
        RecoveredFirstUniqueForkSurvivesPauseResumeAndAppendAsync),
    ("Metadata-canonical first unique fork survives pause with a nonstandard filename",
        MetadataCanonicalFirstUniqueForkSurvivesPauseAsync),
    ("Counter resets recover only a valid last-usage delta",
        CounterResetLastUsageRecoveryIsConservativeAsync),
    ("History replay skips zero deltas without losing ordinal or anchor progress",
        HistoryZeroDeltaSkipsSampleAndAdvancesCheckpointAsync),
    ("Null token-count info is skipped as quota-only history",
        NullTokenInfoIsSkippedAsQuotaOnlyAsync),
    ("Recognized invalid token timestamps consume the shared ordinal",
        InvalidTimestampConsumesSharedOrdinalAsync),
    ("Live collector and history replay share token ordinals and exact deltas",
        LiveAndHistoryTokenContractsMatchAsync),
    ("Active and archived roots share one exact replay view",
        ActiveAndArchivedRootsReplayTogetherAsync),
    ("History replay v2 preserves legacy evidence and is idempotent",
        HistoryReplayContractPreservesLegacyEvidenceAsync),
    ("History source reassociation preserves legacy contracts and fails closed",
        HistorySourceReassociationIsContractSafeAsync),
    ("Independent create-thread proof is re-derived before parentless subagent replay",
        IndependentCreateThreadProofIsRevalidatedAsync),
    ("Independent create-thread proof accepts active and archived roots",
        IndependentCreateThreadProofSpansHistoryRootsAsync),
    ("First-record parentless subagents prove a zero copied prefix",
        FirstRecordParentlessSubagentProvesZeroPrefixAsync),
    ("Targeted no-history roots replay byte zero atomically and idempotently",
        TargetedNoHistoryRootReplayIsAtomicAsync),
    ("Targeted no-history roots replay sealed large sources with v2 proof",
        TargetedNoHistoryRootReplaysLegacyLargeSourceAsync),
    ("Targeted no-history roots reject unsafe sources without partial evidence",
        TargetedNoHistoryRootRejectsUnsafeSourcesAsync),
    ("Targeted no-history root publication faults roll back every row",
        TargetedNoHistoryRootFaultRollsBackAsync),
    ("RunBatch exclusively routes sealed no-history roots through targeted repair",
        RunBatchRoutesNoHistoryRootsExclusivelyAsync),
    ("Strict no-history roots are repaired before ordinary history inventory",
        PriorityRootReplayIsNotStarvedByOrdinaryHistoryAsync),
    ("No-history root prerequisite gaps stay fail-closed without a retry loop",
        NoHistoryRootPrerequisiteGapsStayDeferredAsync),
    ("Stable targeted deferrals obey the assessment attempt cap",
        StableTargetedDeferralsObeyAttemptCapAsync),
    ("Priority legacy assessments obey the public attempt cap",
        PriorityLegacyAssessmentsObeyAttemptCapAsync),
    ("Outside-root priority candidates cannot starve configured roots",
        OutsideRootPriorityCannotStarveConfiguredRootsAsync),
    ("Archived priority candidates cannot abort the history batch",
        ArchivedPriorityCandidateCannotAbortBatchAsync),
    ("Oversized compaction records keep the exact-delta chain",
        OversizedCompactionKeepsExactChainAsync),
    ("Oversized token-capable records still rebase the exact-delta chain",
        OversizedEventRecordStillRebasesChainAsync),
    ("A compaction record spanning two reads stays a non-token skip",
        StraddlingCompactionStaysNonTokenAsync),
    ("Checkpoints rebased by an old oversized skip are replayed exactly once",
        RebasedOversizedCheckpointIsReplayedOnceAsync),
    ("Targeted deferrals that left root scope replay once without double counting",
        ReleasedTargetedRootPageReplaysOnceAsync),
    ("Fork children ignore parent pages opened after the fork",
        ForkChildIgnoresParentPagesOpenedAfterForkAsync),
    ("A growing parent prefix releases only children it provably covers",
        GrowingParentPrefixCoversOnlyEarlierForksAsync),
    ("Missing session models are filled from turn context without replacing recorded ones",
        MissingSessionModelsAreRecoveredAsync),
    ("Service tiers reach the forecast inputs from replay and a one-time catch-up scan",
        ServiceTiersReachTheForecastInputsAsync),
    ("Targeted no-history replay respects the remaining byte budget",
        TargetedNoHistoryReplayRespectsByteBudgetAsync),
    ("Real partial-tail tuples align at parent ordinals 99 through 177", RealPartialTailAlignsAtArbitraryParentOffsetAsync),
    ("Repeated fork candidates filter without Cartesian matching", RepeatedForkCandidatesFilterLinearlyAsync),
    ("Canonical fork metadata discovered after the first chunk protects earlier tokens", LateCanonicalForkMetadataFailsClosedAsync),
    ("Missing fork parents defer exact replay", MissingForkParentDefersExactReplayAsync),
    ("History checkpoints fail closed on shrink and same-length rewrite", ContinuityBreakInvalidatesHistoryAsync),
    ("Large same-length middle rewrites fail closed across v2 interior blocks", LargeMiddleRewriteInvalidatesHistoryAsync),
    ("Touch-only metadata drift preserves v2 history continuity", TouchOnlyMetadataDriftPreservesHistoryAsync),
    ("Quiet cold tails: an unchanged unterminated record is not reread, rewritten or reported as work",
        QuietTailSpecs.UnchangedTailIsNotReplayedAsync),
    ("Quiet cold tails: an oversized record cut at end of file waits for its newline without busy batches",
        QuietTailSpecs.OversizedTailAtEndOfFileWaitsAsync),
    ("Quiet cold tails: moved, restored and shortened sources are checked again",
        QuietTailSpecs.MovedRestoredAndShortenedTailsAreRecheckedAsync),
    ("Fingerprint v10 shadow compaction preserves exact sequence and primary deltas",
        FingerprintV10ShadowCompactionPreservesSequenceAsync),
    ("Active lane counts files signalled again after a complete read as backlog",
        ActiveLaneBacklogSpecs.SignalledFilesAreBacklogAsync),
    ("Fork declarations read from the head of a file match a whole-chunk read",
        ForkDeclarationHeadSpecs.HeadMatchesWholeChunkAsync),
    ("Active fork children do not reread a whole chunk for every append",
        ForkDeclarationHeadSpecs.AppendsReadOnlyTheHeadAsync),
    ("Active prefix verification without a cache accepts the matching proof and rejects a wrong one",
        IncrementalVerificationSpecs.WithoutCacheAsync),
    ("Cached prefix verification proves the whole prefix on first use",
        IncrementalVerificationSpecs.FirstCheckProvesWholePrefixAsync),
    ("Cached prefix verification hashes only appended bytes on later checks",
        IncrementalVerificationSpecs.AppendsUseIncrementalProofsAsync),
    ("Cached prefix verification at the same boundary counts as incremental",
        IncrementalVerificationSpecs.SameBoundaryCheckIsIncrementalAsync),
    ("Cached prefix verification rejects a mismatch inside the appended bytes",
        IncrementalVerificationSpecs.AppendedMismatchIsRejectedAsync),
    ("Cached prefix verification falls back when the trailing partial block is rewritten in place",
        IncrementalVerificationSpecs.RewrittenTrailingBlockFallsBackToFullProofAsync),
    ("Cached prefix verification accepts an early-block rewrite until the full proof is due",
        IncrementalVerificationSpecs.EarlyBlockRewriteWaitsForFullProofIntervalAsync),
    ("Cached prefix verification repeats the full proof once the interval elapses",
        IncrementalVerificationSpecs.ElapsedIntervalRepeatsFullProofAsync),
    ("Cached prefix verification treats a backward clock step as a due full proof",
        IncrementalVerificationSpecs.BackwardClockIsTreatedAsDueAsync),
    ("Cached prefix verification proves fully when the file identity changes",
        IncrementalVerificationSpecs.FileIdentityChangeForcesFullProofAsync),
    ("Cached prefix verification proves fully when the boundary moves behind the verified prefix",
        IncrementalVerificationSpecs.BoundaryBehindVerifiedPrefixForcesFullProofAsync),
    ("Cached prefix verification shares verified prefixes between history and quota-history for the same file",
        IncrementalVerificationSpecs.LanesShareVerifiedPrefixAsync),
    ("Cached prefix verification forgets the prefix after a failed check",
        IncrementalVerificationSpecs.FailedCheckForgetsPrefixAsync),
    ("Cached prefix verification notices a rewritten trailing block at the same boundary",
        IncrementalVerificationSpecs.SameBoundaryNoticesRewrittenTrailingBlockAsync),
    ("Cached prefix verification invalidates a source whose read fails after a rewrite",
        IncrementalVerificationSpecs.ReadFailureAfterRewriteIsInvalidatedAsync),
    ("Cached prefix verification keeps a witness at a block-aligned boundary",
        IncrementalVerificationSpecs.AlignedBoundaryStillHasAWitnessAsync),
    ("Cached prefix verification proves the whole prefix when forced",
        IncrementalVerificationSpecs.ForcedCheckProvesWholePrefixAsync),
    ("Verified prefix cache evicts the oldest full proof beyond capacity",
        IncrementalVerificationSpecs.CacheEvictsOldestFullProofAsync)
};

var requestedFilters = args
    .Where(static value => !string.IsNullOrWhiteSpace(value))
    .ToArray();
if (requestedFilters.Length > 0)
{
    specs = specs
        .Where(spec => requestedFilters.Any(
            filter => spec.Name.Contains(
                filter,
                StringComparison.OrdinalIgnoreCase)))
        .ToList();
    if (specs.Count == 0)
    {
        Console.Error.WriteLine(
            "No TokenScope.History spec matched the requested filter.");
        return 2;
    }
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

static Task HistoryReplayThroughputLimitsAreBoundedAsync()
{
    var normalized = new HistoryBackfillOptions
    {
        SessionsRoot = Path.GetTempPath(),
        Enabled = true,
        MaxFilesPerBatch = int.MaxValue,
        MaxBytesPerBatch = int.MaxValue,
        ReadChunkBytes = 1,
        MaxLineBytes = int.MaxValue
    }.Normalize();
    Expect(
        normalized.MaxFilesPerBatch == 256,
        "The file-count throughput guard did not retain its bounded 256-file ceiling.");
    Expect(
        normalized.MaxBytesPerBatch == 1024 * 1024 * 1024,
        "The byte throughput guard exceeded one GiB.");
    Expect(
        normalized.MaxLineBytes == 16 * 1024 * 1024,
        "Historical replay did not preserve the supported 16 MiB line ceiling.");
    Expect(
        normalized.ReadChunkBytes
        == normalized.MaxLineBytes + (256 * 1024),
        "The chunk guard cannot read one maximum supported line plus framing.");
    return Task.CompletedTask;
}

static Task RolloutEnumerationAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        var first = Path.Combine(root, "z.jsonl");
        var archive = Path.Combine(root, "a.jsonl.zst");
        var time = DateTime.UtcNow.AddMinutes(-10);
        foreach (var path in new[] { archive, first, first + ".extra" })
        {
            File.WriteAllText(path, "{}");
            File.SetLastWriteTimeUtc(path, time);
        }

        var observed = CodexResponseLedgerService.EnumerateRollouts(root).ToList();
        observed.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
        Expect(observed.Select(f => f.FullName).SequenceEqual(new[] { first, archive }),
            "An archive displaced an equal-time plain file at a sweep boundary.");

        var next = Path.Combine(root, "new.jsonl");
        File.WriteAllText(next, "{}");
        Expect(CodexResponseLedgerService.EnumerateRollouts(root).Any(f => f.FullName == next),
            "A new file was not visible on the next sweep.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
    return InventoryRegressionSpecs.SweepBudgetAsync();
}

static Task SpeedRefreshDeadlineAsync()
{
    var limit = TimeSpan.FromMilliseconds(100);
    Expect(CodexSpeedMonitor.CanUseScanMetadata(limit - TimeSpan.FromTicks(1)), "Fresh stat was rejected.");
    Expect(!CodexSpeedMonitor.CanUseScanMetadata(limit), "The age limit must be exclusive.");
    Expect(!CodexSpeedMonitor.CanUseScanMetadata(limit * 2), "A slow scan reused stale metadata.");
    return InventoryRegressionSpecs.SpeedScanAsync();
}

static Task BatchDirectoriesAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        var nested = Directory.CreateDirectory(Path.Combine(root, "year", "month")).FullName;
        var path = Path.Combine(nested, "live.jsonl");
        var options = new HistoryBackfillOptions { SessionsRoot = root, ScheduledSweep = true };
        var expected = new[] { root, Path.Combine(root, "year"), nested };
        var first = new HashSet<string>(StringComparer.Ordinal);
        var second = new HashSet<string>(StringComparer.Ordinal);
        var lane = new ActiveHistoryLane();
        var inventory = new[] { (path, new ActiveFileProgress(3, 3, null, Complete: true)) };
        lane.Discover(inventory, options, first);
        Expect(first.SetEquals(expected), "An absent leaf became a directory memo entry.");
        File.WriteAllText(path, "{}\n");
        lane.Discover(inventory, options, first);
        Expect(first.SetEquals(expected) && lane.Snapshot(null).FileCount == 1,
            "A same-batch leaf was not checked again.");
        lane.Discover(inventory, options, second);
        Expect(second.SetEquals(expected) && !second.Contains(path),
            "A later batch did not recheck the ancestors or remembered a leaf.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
    return InventoryRegressionSpecs.ReusedManifestAsync();
}

static Task CoverageAfterGrowthAsync()
{
    var limit = TimeSpan.FromMilliseconds(100);
    Expect(CodexHistoryBackfill.CanReuseReconciledFiles(true, limit - TimeSpan.FromTicks(1)),
        "A fresh uninterrupted reconciliation should be reusable.");
    Expect(!CodexHistoryBackfill.CanReuseReconciledFiles(true, limit)
        && !CodexHistoryBackfill.CanReuseReconciledFiles(false, TimeSpan.Zero),
        "A slow reconciliation or a checkpoint write must force a fresh stat.");

    var root = CreateTemporaryDirectory();
    try
    {
        var path = Path.Combine(root, "growing.jsonl");
        File.WriteAllText(path, "{}\n");
        var info = new FileInfo(path);
        var checkpoint = info.Length;
        File.AppendAllText(path, "x");
        Expect(info.Length == checkpoint, "Fixture must expose the false completion from a stale length.");
        var refreshed = CodexHistoryBackfill.RefreshAvailableFiles(new[] { info }).Single();
        Expect(refreshed.Length == checkpoint + 1, "An untouched growing file was reported as complete.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
    return InventoryRegressionSpecs.ReconcileAndGrowAsync();
}

static async Task DisabledAndBusyGatesAsync()
{
    var missingRoot = Path.Combine(Path.GetTempPath(), "tokenscope-missing", Guid.NewGuid().ToString("N"));
    var directory = CreateTemporaryDirectory();
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var disabled = await backfill.RunBatchAsync(
            new HistoryBackfillOptions { SessionsRoot = missingRoot, Enabled = false },
            isSystemIdle: true);
        Expect(disabled.Status == HistoryBackfillBatchStatus.Disabled, "Disabled gate did not stop first.");

        var busy = await backfill.RunBatchAsync(
            new HistoryBackfillOptions
            {
                SessionsRoot = missingRoot,
                Enabled = true,
                OnlyWhenIdle = true
            },
            isSystemIdle: false);
        Expect(busy.Status == HistoryBackfillBatchStatus.WaitingForIdle, "Idle gate did not stop first.");
        Expect(!Directory.Exists(missingRoot), "A gated run touched the sessions root.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task BusyBackfillAvoidsDiscoveryUntilIdleAsync()
{
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var databasePath = Path.Combine(directory, "spec.db");
    const string sessionId = "74000000-0000-0000-0000-000000000074";
    var timestamp = DateTimeOffset.UtcNow.AddMinutes(-10);
    var source = Path.Combine(
        sessions,
        $"rollout-2026-07-29T21-00-00-{sessionId}.jsonl");
    await File.WriteAllTextAsync(
        source,
        string.Join(
            "\n",
            SessionMeta(timestamp, sessionId),
            TokenLine(timestamp.AddSeconds(1), Usage(100)),
            string.Empty));

    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var sourceAccess = new CountingSourceTreeAccess();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository,
            sourceTreeAccess: sourceAccess);
        var first = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        Expect(first.Status == HistoryBackfillBatchStatus.Complete,
            "The initial history source did not complete.");
        var completed = (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        var initialRows = await ReadStoredTokenRowsAsync(databasePath, sessionId);
        Expect(
            completed.State == "complete"
            && completed.ByteOffset == new FileInfo(source).Length
            && initialRows.Count == 1,
            "The initial completed checkpoint fixture is invalid.");

        await File.AppendAllTextAsync(
            source,
            TokenLine(timestamp.AddSeconds(2), Usage(150)) + "\n");
        File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddMinutes(-5));
        var grownLength = new FileInfo(source).Length;

        var busy = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with { OnlyWhenIdle = true },
            isSystemIdle: false);
        var pending = (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        var rowsWhileBusy = await ReadStoredTokenRowsAsync(databasePath, sessionId);
        Expect(
            busy.Status == HistoryBackfillBatchStatus.WaitingForIdle
            && busy.BytesInspected == 0
            && busy.FilesTouched == 0
            && sourceAccess.GetFilesCallCount == 1,
            "A busy batch performed source discovery instead of returning at the idle gate.");
        Expect(
            pending.State == "complete"
            && pending.ByteOffset == completed.ByteOffset
            && pending.FileLength < grownLength
            && rowsWhileBusy.Count == initialRows.Count,
            "A busy batch mutated the completed checkpoint or replayed source growth.");

        var resumed = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with { OnlyWhenIdle = true },
            isSystemIdle: true);
        var finalRows = await ReadStoredTokenRowsAsync(databasePath, sessionId);
        Expect(
            resumed.Status == HistoryBackfillBatchStatus.Complete
            && sourceAccess.GetFilesCallCount > 1
            && finalRows.Count == 2
            && finalRows.Sum(static row => row.Delta?.ReportedTotalTokens ?? 0)
                == 150
            && finalRows.Select(static row => row.TokenOrdinal).Distinct().Count()
                == finalRows.Count,
            "Resuming a discovered append lost or duplicated exact token history: "
            + $"status={resumed.Status}, rows={finalRows.Count}, "
            + $"baselines={finalRows.Count(static row => row.IsBaseline)}, "
            + $"deltas={string.Join(',', finalRows.Select(static row => row.Delta?.ReportedTotalTokens))}.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task YoungPendingFileIsIneligibleAsync()
{
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    const string sessionId = "75000000-0000-0000-0000-000000000075";
    var source = Path.Combine(
        sessions,
        $"rollout-2026-07-29T22-00-00-{sessionId}.jsonl");
    await File.WriteAllTextAsync(
        source,
        string.Join(
            "\n",
            SessionMeta(DateTimeOffset.UtcNow, sessionId),
            TokenLine(DateTimeOffset.UtcNow, Usage(10)),
            string.Empty));

    try
    {
        var repository = new TelemetryRepository(
            Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var result = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with
            {
                MinimumFileAge = TimeSpan.FromMinutes(5)
            },
            isSystemIdle: true);

        Expect(
            result.Status == HistoryBackfillBatchStatus.NoEligibleFiles
            && result.BytesInspected == 0
            && result.FilesTouched == 0
            && result.NextSourcePath == source,
            "A young pending file was mislabeled as zero-work progress.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task YoungPendingAfterEligibleFileDoesNotCompleteAsync()
{
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    const string oldSessionId = "76000000-0000-0000-0000-000000000076";
    const string youngSessionId = "77000000-0000-0000-0000-000000000077";
    var oldSource = Path.Combine(
        sessions,
        $"rollout-2026-07-29T23-00-00-{oldSessionId}.jsonl");
    var youngSource = Path.Combine(
        sessions,
        $"rollout-2026-07-29T23-01-00-{youngSessionId}.jsonl");
    var now = DateTimeOffset.UtcNow;
    await File.WriteAllTextAsync(
        oldSource,
        string.Join(
            "\n",
            SessionMeta(now.AddMinutes(-10), oldSessionId),
            TokenLine(now.AddMinutes(-10).AddSeconds(1), Usage(10)),
            string.Empty));
    await File.WriteAllTextAsync(
        youngSource,
        string.Join(
            "\n",
            SessionMeta(now, youngSessionId),
            TokenLine(now.AddSeconds(1), Usage(20)),
            string.Empty));
    File.SetLastWriteTimeUtc(oldSource, now.AddMinutes(-10).UtcDateTime);
    File.SetLastWriteTimeUtc(youngSource, now.UtcDateTime);

    try
    {
        var repository = new TelemetryRepository(
            Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var result = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with
            {
                MaxFilesPerBatch = 1,
                MinimumFileAge = TimeSpan.FromMinutes(5)
            },
            isSystemIdle: true);
        var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();

        Expect(
            result.Status == HistoryBackfillBatchStatus.NoEligibleFiles
            && checkpoints.TryGetValue(oldSource, out var oldCheckpoint)
            && oldCheckpoint.State == "complete"
            && !checkpoints.ContainsKey(youngSource)
            && result.NextSourcePath == youngSource,
            "A young pending source was hidden by completion after older work finished.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task EofPendingCheckpointDoesNotCompleteAsync()
{
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    const string sessionId = "78000000-0000-0000-0000-000000000078";
    var source = Path.Combine(
        sessions,
        $"rollout-2026-07-29T23-02-00-{sessionId}.jsonl");
    var now = DateTimeOffset.UtcNow;
    await File.WriteAllTextAsync(
        source,
        string.Join(
            "\n",
            SessionMeta(now, sessionId),
            TokenLine(now.AddSeconds(1), Usage(10)),
            string.Empty));
    File.SetLastWriteTimeUtc(source, now.UtcDateTime);

    try
    {
        var repository = new TelemetryRepository(
            Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var file = new FileInfo(source);
        await repository.UpsertHistoryBackfillCheckpointAsync(
            new HistoryBackfillCheckpoint(
                SourcePath: source,
                ByteOffset: file.Length,
                FileLength: file.Length,
                LastWriteAt: new DateTimeOffset(file.LastWriteTimeUtc),
                State: "pending",
                PendingReason: "incomplete_tail",
                SessionId: sessionId,
                PreviousTotal: null,
                SequenceTrusted: true,
                TokenEvents: 0,
                ExactSamples: 0,
                ParseErrors: 0,
                SkippedOversizedLines: 0,
                UpdatedAt: now,
                CompletedAt: null));
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var result = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with
            {
                MinimumFileAge = TimeSpan.FromMinutes(5)
            },
            isSystemIdle: true);
        var checkpoint =
            (await repository.GetHistoryBackfillCheckpointsAsync())[source];

        Expect(
            result.Status == HistoryBackfillBatchStatus.NoEligibleFiles
            && result.CoveragePercent >= 100d - 0.001d
            && checkpoint.State == "pending"
            && result.NextSourcePath == source,
            "An EOF checkpoint with unresolved state was treated as complete.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task ProgressBatchesReuseSourceManifestAsync()
{
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var timestamp = DateTimeOffset.UtcNow.AddMinutes(-5);

    static async Task WriteSessionAsync(
        string sessionsRoot,
        string sessionId,
        DateTimeOffset observedAt,
        long total)
    {
        await File.WriteAllLinesAsync(
            Path.Combine(sessionsRoot, $"rollout-{sessionId}.jsonl"),
            new[]
            {
                SessionMeta(observedAt, sessionId),
                TokenLine(observedAt.AddSeconds(1), Usage(total))
            });
    }

    await WriteSessionAsync(
        sessions,
        "75100000-0000-0000-0000-000000000001",
        timestamp,
        11);
    await WriteSessionAsync(
        sessions,
        "75100000-0000-0000-0000-000000000002",
        timestamp.AddSeconds(1),
        22);
    await File.WriteAllTextAsync(
        Path.Combine(sessions, "rollout-75100000-0000-0000-0000-000000000004.jsonl.zst"),
        "inventory-only archive fixture");

    try
    {
        var repository = new TelemetryRepository(
            Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var access = new CountingSourceTreeAccess();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository,
            sourceTreeAccess: access);
        var options = EnabledOptions(sessions) with
        {
            MaxFilesPerBatch = 1,
            MinimumFileAge = TimeSpan.Zero
        };

        var first = await backfill.RunBatchAsync(
            options,
            isSystemIdle: true);
        Expect(
            first.Status == HistoryBackfillBatchStatus.Progress,
            "The first bounded batch did not leave the sweep in progress.");
        Expect(
            access.GetFilesCallCount == 1
            && backfill.SourceInventory?.CompressedSources == 1,
            "The same root enumeration must discover both JSONL and compressed inventory.");

        var second = await backfill.RunBatchAsync(
            options,
            isSystemIdle: true);
        Expect(
            second.Status == HistoryBackfillBatchStatus.Complete,
            "The second bounded batch did not finish the cached sweep.");
        Expect(
            access.GetFilesCallCount == 1,
            "A progress continuation recursively enumerated the source tree again.");

        await WriteSessionAsync(
            sessions,
            "75100000-0000-0000-0000-000000000003",
            timestamp.AddSeconds(2),
            33);
        var refreshed = await backfill.RunBatchAsync(
            options,
            isSystemIdle: true);
        Expect(
            refreshed.Status == HistoryBackfillBatchStatus.Complete,
            "A new source was not discovered after the completed sweep reset.");
        Expect(
            access.GetFilesCallCount == 2,
            "A completed sweep did not refresh its source manifest.");
        Expect(
            await repository.CountAsync("token_samples") == 3,
            "Manifest reuse lost or duplicated a history token sample.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task ProgressSweepsRediscoverNewSourcesAsync()
{
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var timestamp = DateTimeOffset.UtcNow.AddMinutes(-5);

    static async Task WriteSessionAsync(
        string sessionsRoot,
        string sessionId,
        DateTimeOffset observedAt,
        long total)
    {
        await File.WriteAllLinesAsync(
            Path.Combine(sessionsRoot, $"rollout-{sessionId}.jsonl"),
            new[]
            {
                SessionMeta(observedAt, sessionId),
                TokenLine(observedAt.AddSeconds(1), Usage(total))
            });
    }

    try
    {
        for (var index = 0; index < 12; index++)
        {
            await WriteSessionAsync(
                sessions,
                $"75200000-0000-0000-0000-{index + 1:000000000000}",
                timestamp.AddSeconds(index),
                index + 1);
        }

        var repository = new TelemetryRepository(
            Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var access = new CountingSourceTreeAccess();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository,
            sourceTreeAccess: access);
        var options = EnabledOptions(sessions) with
        {
            MaxFilesPerBatch = 1,
            MinimumFileAge = TimeSpan.Zero
        };

        var first = await backfill.RunBatchAsync(options, isSystemIdle: true);
        Expect(
            first.Status == HistoryBackfillBatchStatus.Progress
            && access.GetFilesCallCount == 1,
            "The long sweep did not start from exactly one cached source manifest.");

        await WriteSessionAsync(
            sessions,
            "75200000-0000-0000-0000-000000000013",
            timestamp.AddMinutes(1),
            13);

        for (var pass = 0; pass < 8; pass++)
        {
            var continued = await backfill.RunBatchAsync(options, isSystemIdle: true);
            Expect(
                continued.Status == HistoryBackfillBatchStatus.Progress,
                "The fixture ended before its bounded manifest refresh point.");
        }

        var refreshed = await backfill.RunBatchAsync(options, isSystemIdle: true);
        Expect(
            refreshed.Status == HistoryBackfillBatchStatus.Progress
            && access.GetFilesCallCount == 2,
            "An in-progress sweep did not refresh its manifest after the bounded reuse interval.");

        HistoryBackfillBatchResult terminal = refreshed;
        for (var pass = 0;
            pass < 8 && terminal.Status == HistoryBackfillBatchStatus.Progress;
            pass++)
        {
            terminal = await backfill.RunBatchAsync(options, isSystemIdle: true);
        }

        Expect(
            terminal.Status == HistoryBackfillBatchStatus.Complete,
            "The refreshed sweep did not complete deterministically.");
        Expect(
            await repository.CountAsync("token_samples") == 13,
            "A source added during a long progress sweep was lost or double counted.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task AccessDeniedSubtreeIsRetriedAsync()
{
    var directory = CreateTemporaryDirectory();
    var sessionsRoot = Path.Combine(directory, "sessions");
    var readableRoot = Path.Combine(sessionsRoot, "readable");
    var deniedRoot = Path.Combine(sessionsRoot, "denied");
    Directory.CreateDirectory(readableRoot);
    Directory.CreateDirectory(deniedRoot);
    var now = DateTimeOffset.UtcNow.AddMinutes(-3);
    var readableSessionId = Guid.NewGuid().ToString("D");
    var deniedSessionId = Guid.NewGuid().ToString("D");
    await File.WriteAllLinesAsync(
        Path.Combine(readableRoot, $"rollout-{readableSessionId}.jsonl"),
        new[]
        {
            SessionMeta(now, readableSessionId),
            TokenLine(now.AddSeconds(1), Usage(11))
        });
    await File.WriteAllLinesAsync(
        Path.Combine(deniedRoot, $"rollout-{deniedSessionId}.jsonl"),
        new[]
        {
            SessionMeta(now, deniedSessionId),
            TokenLine(now.AddSeconds(1), Usage(22))
        });

    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var access = new ToggleDenySourceTreeAccess(deniedRoot);
        var statuses = new SourcePathStatusRegistry();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository,
            statuses,
            access);

        var first = await backfill.RunBatchAsync(
            EnabledOptions(sessionsRoot) with { MaxFilesPerBatch = 8 },
            isSystemIdle: true);
        Expect(
            await repository.CountAsync("token_samples") == 1,
            "An inaccessible subtree prevented the readable sibling from replaying.");
        Expect(
            first.ParseErrors == 0,
            "A directory access failure was incorrectly counted as a JSON parse error.");
        Expect(
            first.Status != HistoryBackfillBatchStatus.Complete,
            "An unreadable subtree was incorrectly reported as a complete observed inventory.");
        var degraded = statuses.Snapshot()
            .Where(status => status.Path == Path.GetFullPath(deniedRoot))
            .ToArray();
        Expect(
            degraded.Length == 2
            && degraded.All(status => status.State == "degraded")
            && degraded.All(status => status.ErrorCode == "access_denied"),
            "Path-level access-denied status was not recorded for both enumerations.");
        var failedDiagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-history-backfill");
        Expect(
            failedDiagnostic.State == "degraded",
            "A current history source read failure was not operationally degraded.");

        access.Deny = false;
        var recoveredBatch = await backfill.RunBatchAsync(
            EnabledOptions(sessionsRoot) with { MaxFilesPerBatch = 8 },
            isSystemIdle: true);
        Expect(
            recoveredBatch.Status == HistoryBackfillBatchStatus.Complete,
            "The observed inventory did not become complete after the inaccessible subtree recovered.");
        Expect(
            await repository.CountAsync("token_samples") == 2,
            "The recovered subtree was not retried.");
        var recovered = statuses.Snapshot()
            .Where(status => status.Path == Path.GetFullPath(deniedRoot))
            .ToArray();
        Expect(
            recovered.Length == 2
            && recovered.All(status => status.State == "recovered")
            && recovered.All(status => status.RecoveredAt is not null)
            && recovered.All(status => status.Attempts >= 2),
            "A successful retry did not retain path-level recovery evidence.");
        var recoveredDiagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-history-backfill");
        Expect(
            recoveredDiagnostic.State == "healthy",
            "A recovered clean history source remained operationally degraded.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task ActiveRolloutMoveDuringDiscoveryIsRetriedAsync()
{
    var directory = CreateTemporaryDirectory();
    var sessionsRoot = Path.Combine(directory, "sessions");
    var archiveRoot = Path.Combine(directory, "archived_sessions");
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(archiveRoot);
    const string sessionId = "72000000-0000-0000-0000-000000000072";
    var source = Path.Combine(
        sessionsRoot,
        $"rollout-2026-07-29T22-00-00-{sessionId}.jsonl");
    var archivedSource = Path.Combine(archiveRoot, Path.GetFileName(source));
    var timestamp = DateTimeOffset.UtcNow.AddMinutes(-10);
    await File.WriteAllLinesAsync(
        source,
        new[]
        {
            SessionMeta(timestamp, sessionId),
            TokenLine(timestamp.AddSeconds(1), Usage(42))
        });

    try
    {
        var repository = new TelemetryRepository(
            Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var access = new MoveDuringDiscoverySourceTreeAccess(
            sessionsRoot,
            source,
            archivedSource);
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository,
            sourceTreeAccess: access);
        var options = EnabledOptions(sessionsRoot) with
        {
            AdditionalSessionsRoots = [archiveRoot],
            MaxFilesPerBatch = 8
        };

        var first = await backfill.RunBatchAsync(options, isSystemIdle: true);
        var second = await backfill.RunBatchAsync(options, isSystemIdle: true);
        var checkpoints =
            await repository.GetHistoryBackfillCheckpointsAsync();

        Expect(
            first.Status == HistoryBackfillBatchStatus.Complete
            && second.Status == HistoryBackfillBatchStatus.Complete
            && second.BytesInspected == 0
            && second.FilesTouched == 0,
            "A source move did not settle cleanly across the paired roots.");
        Expect(
            await repository.CountAsync("token_samples") == 1
            && checkpoints.TryGetValue(archivedSource, out var checkpoint)
            && checkpoint.State == "complete"
            && checkpoint.TokenEvents == 1,
            "A moved rollout was lost or counted more than once.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task TokenFlowAggregatesFifteenMinuteBucketsAsync()
{
    var directory = CreateTemporaryDirectory();
    var databasePath = Path.Combine(directory, "spec.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var currentBucket = FloorToUtcBucket(DateTimeOffset.UtcNow, 15);
        var firstBucket = currentBucket.AddMinutes(-30);
        var secondBucket = currentBucket.AddMinutes(-15);

        var firstDelta = new TokenUsage(10, 4, 2, 6, 3, 19);
        var secondDelta = new TokenUsage(20, 8, 5, 7, 4, 31);
        await repository.InsertTokenSampleAsync(
            FlowSample(
                "flow-15-a",
                firstBucket.AddMinutes(1),
                new TokenUsage(100, 40, 20, 60, 30, 190),
                firstDelta));
        await repository.InsertTokenSampleAsync(
            FlowSample(
                "flow-15-b",
                firstBucket.AddMinutes(12),
                new TokenUsage(120, 48, 25, 67, 34, 221),
                secondDelta));
        await repository.InsertTokenSampleAsync(
            FlowSample(
                "flow-15-next",
                secondBucket.AddMinutes(2),
                new TokenUsage(125, 50, 26, 70, 35, 226),
                new TokenUsage(5, 2, 1, 3, 1, 5)));

        await repository.InsertTokenSampleAsync(
            FlowSample(
                "flow-baseline-excluded",
                firstBucket.AddMinutes(4),
                new TokenUsage(9_999, 9_999, 9_999, 9_999, 9_999, 9_999),
                new TokenUsage(1_000, 1_000, 1_000, 1_000, 1_000, 1_000),
                isBaseline: true));
        await repository.InsertTokenSampleAsync(
            FlowSample(
                "flow-old-epoch-excluded",
                firstBucket.AddMinutes(5),
                new TokenUsage(8_888, 8_888, 8_888, 8_888, 8_888, 8_888),
                new TokenUsage(2_000, 2_000, 2_000, 2_000, 2_000, 2_000)));
        await SetTokenSampleQualityEpochAsync(
            databasePath,
            "flow-old-epoch-excluded",
            TelemetryRepository.CurrentQualityEpoch - 1);

        var series = await repository.GetTokenFlowSeriesAsync(
            hours: 2,
            bucketMinutes: 15,
            includeEmptyBuckets: false,
            CancellationToken.None);

        Expect(series.Hours == 2, "Token flow did not retain the requested window.");
        Expect(series.BucketMinutes == 15, "A valid 15-minute request was unexpectedly coarsened.");
        var first = series.Points.Single(point => point.BucketStart == firstBucket);
        Expect(first.BucketMinutes == 15, "Point metadata did not report its real bucket width.");
        Expect(first.BucketStart.Second == 0 && first.BucketStart.Millisecond == 0,
            "Token flow returned an ordinal rather than a real time bucket.");
        Expect(first.BucketStart.Minute % 15 == 0,
            "Token flow did not align the bucket to a 15-minute UTC boundary.");
        Expect(first.InputTokens == 30, "15-minute input tokens were not summed.");
        Expect(first.CachedInputTokens == 12, "15-minute cached input tokens were not summed.");
        Expect(first.CacheWriteInputTokens == 7, "15-minute cache-write tokens were not summed.");
        Expect(first.OutputTokens == 13, "15-minute output tokens were not summed.");
        Expect(first.ReasoningOutputTokens == 7, "15-minute reasoning tokens were not summed.");
        Expect(first.TotalTokens == 50, "15-minute reported totals were not summed.");
        Expect(first.HasSamples, "An observed bucket was marked as an empty fill.");
        Expect(first.Provenance == ProvenanceGrade.LocalExact,
            "Exact local token flow lost its provenance.");

        var second = series.Points.Single(point => point.BucketStart == secondBucket);
        Expect(
            second.InputTokens == 5
            && second.CachedInputTokens == 2
            && second.CacheWriteInputTokens == 1
            && second.OutputTokens == 3
            && second.ReasoningOutputTokens == 1
            && second.TotalTokens == 5,
            "A neighboring real-time bucket was merged into the wrong interval.");
        Expect(series.Points.Count == 2,
            "Baseline, old-epoch, or empty rows leaked into the sparse token flow.");

        var legacyHistory = await repository.GetHistoryAsync(2);
        Expect(
            legacyHistory.Sum(point => point.TotalTokens) == 55,
            "GetHistoryAsync compatibility changed while adding token flow.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task TokenFlowDistinguishesMissingFromObservedZeroAsync()
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var currentBucket = FloorToUtcBucket(DateTimeOffset.UtcNow, 5);
        var observedZeroBucket = currentBucket.AddMinutes(-10);
        var noEventBucket = currentBucket.AddMinutes(-15);
        var unobservedMiddleBucket = currentBucket.AddMinutes(-35);
        var sourceGapBucket = currentBucket.AddMinutes(-45);
        var firstExactBucket = currentBucket.AddMinutes(-60);
        var unavailableBucket = currentBucket.AddMinutes(-90);
        await repository.InsertTokenSampleAsync(
            FlowSample(
                "flow-first-exact",
                firstExactBucket.AddMinutes(3),
                new TokenUsage(50, 10, 2, 5, 1, 55),
                new TokenUsage(50, 10, 2, 5, 1, 55)));
        await repository.InsertTokenSampleAsync(
            FlowSample(
                "flow-source-gap",
                sourceGapBucket.AddMinutes(3),
                new TokenUsage(75, 15, 3, 8, 2, 83),
                TokenUsage.Empty,
                isBaseline: true));
        await repository.InsertTokenSampleAsync(
            FlowSample(
                "flow-before-short-gap",
                currentBucket.AddMinutes(-20).AddSeconds(30),
                new TokenUsage(90, 25, 4, 12, 3, 102),
                new TokenUsage(10, 2, 0, 2, 0, 12)));
        await repository.InsertTokenSampleAsync(
            FlowSample(
                "flow-observed-zero",
                observedZeroBucket.AddMinutes(3),
                new TokenUsage(100, 25, 4, 12, 3, 112),
                TokenUsage.Empty));

        var series = await repository.GetTokenFlowSeriesAsync(
            hours: 2,
            bucketMinutes: 5,
            includeEmptyBuckets: true,
            CancellationToken.None);

        var observedZero = series.Points.Single(point => point.BucketStart == observedZeroBucket);
        var noEvent = series.Points.Single(point => point.BucketStart == noEventBucket);
        var sourceGap = series.Points.Single(point => point.BucketStart == sourceGapBucket);
        var pending = series.Points.Single(point => point.BucketStart == currentBucket);
        var unavailable = series.Points.Single(
            point => point.BucketStart == unavailableBucket);
        var unknownMiddle = series.Points.Single(point => point.BucketStart == unobservedMiddleBucket);
        Expect(!unknownMiddle.HasSamples && unknownMiddle.CoverageState == TokenFlowCoverageStates.Unavailable
            && unknownMiddle.CoverageReason == "continuity_not_observed",
            "A long gap between real samples became confirmed zero usage.");
        Expect(series.Points.Sum(point => point.TotalTokens) == 67,
            "Separating no observation from zero changed recorded usage.");
        Expect(observedZero.HasSamples,
            "A persisted zero-delta observation was mislabeled as an empty bucket.");
        Expect(!noEvent.HasSamples && !sourceGap.HasSamples
            && !pending.HasSamples && !unavailable.HasSamples,
            "A synthetic time bucket was mislabeled as an observed sample.");
        Expect(
            new[] { observedZero, noEvent, sourceGap, pending, unavailable }
                .All(AllTokenDimensionsAreZero),
            "The temporal coverage fixture did not retain zero numeric values.");
        Expect(observedZero.Provenance == ProvenanceGrade.LocalExact,
            "An observed zero sample lost exact provenance.");
        Expect(observedZero.CoverageState == TokenFlowCoverageStates.Exact,
            "An observed zero sample lost its exact coverage state.");
        Expect(noEvent.CoverageState == TokenFlowCoverageStates.NoEvent
            && noEvent.Provenance == ProvenanceGrade.LocalExact,
            "A bucket inside exact coverage was mislabeled as missing data.");
        Expect(sourceGap.CoverageState == TokenFlowCoverageStates.SourceGap
            && sourceGap.Provenance == ProvenanceGrade.StaleOrUnknown,
            "A baseline/rebase bucket did not break source continuity.");
        Expect(pending.CoverageState == TokenFlowCoverageStates.Pending,
            "The open current bucket was presented as a historical gap.");
        Expect(unavailable.CoverageState == TokenFlowCoverageStates.Unavailable
            && unavailable.Provenance == ProvenanceGrade.StaleOrUnknown,
            "A bucket outside exact coverage claimed observed provenance.");
        Expect(series.SchemaVersion == 4,
            "The public token-flow contract version was not advanced.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task TokenFlowCoarsensOverFineRequestsAsync()
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();

        var series = await repository.GetTokenFlowSeriesAsync(
            hours: 24 * 30,
            bucketMinutes: 1,
            includeEmptyBuckets: true,
            CancellationToken.None);

        Expect(series.Hours == 24 * 30, "Token flow changed the requested history window.");
        Expect(series.BucketMinutes > 1,
            "An over-fine request was not coarsened.");
        Expect(series.Points.Count > 0 && series.Points.Count <= 500,
            "An over-fine request exceeded the 500-point response bound.");
        Expect(series.Points.All(point => point.BucketMinutes == series.BucketMinutes),
            "Point bucket metadata disagreed with the actual coarsened interval.");
        Expect(
            series.Points.Zip(series.Points.Skip(1))
                .All(pair => pair.Second.BucketStart - pair.First.BucketStart
                    == TimeSpan.FromMinutes(series.BucketMinutes)),
            "Coarsened points were not spaced on real time intervals.");
        Expect(series.Points.All(point => !point.HasSamples),
            "An empty database returned invented observations.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task TokenFlowCustomAndAllHistoryWindowsAsync()
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var oldObservation = DateTimeOffset.UtcNow.AddDays(-120);
        var recentObservation = DateTimeOffset.UtcNow.AddHours(-2);
        await repository.InsertTokenSampleAsync(
            FlowSample(
                "flow-custom-old",
                oldObservation,
                new TokenUsage(10, 0, 0, 0, 0, 10),
                new TokenUsage(10, 0, 0, 0, 0, 10)));
        await repository.InsertTokenSampleAsync(
            FlowSample(
                "flow-custom-recent",
                recentObservation,
                new TokenUsage(30, 0, 0, 0, 0, 30),
                new TokenUsage(20, 0, 0, 0, 0, 20)));

        var customFrom = oldObservation.AddHours(-1).AddSeconds(17);
        var customTo = recentObservation.AddHours(1);
        var excludedObservation = customFrom.AddSeconds(-1);
        await repository.InsertTokenSampleAsync(
            FlowSample(
                "flow-custom-before-boundary",
                excludedObservation,
                new TokenUsage(5, 0, 0, 0, 0, 5),
                new TokenUsage(5, 0, 0, 0, 0, 5)));
        var custom = await repository.GetTokenFlowSeriesRangeAsync(
            hours: 24,
            bucketMinutes: 1,
            includeEmptyBuckets: false,
            from: customFrom,
            to: customTo,
            allHistory: false,
            CancellationToken.None);

        Expect(custom.Selection == "custom", "Custom history lost its selection contract.");
        Expect(custom.EffectiveFrom == customFrom && custom.EffectiveTo == customTo,
            "Custom history did not return its actual effective boundaries.");
        Expect(custom.DatabaseCoverageStart == excludedObservation
            && custom.DatabaseCoverageEnd == recentObservation
            && custom.ExactCoverageStart == excludedObservation
            && custom.ExactCoverageEnd == recentObservation
            && custom.EstimatedCoverageStart is null
            && custom.EstimatedCoverageEnd is null,
            "Custom history did not expose the database exact-coverage boundaries.");
        Expect(custom.Points.Sum(point => point.TotalTokens) == 30,
            "A custom window lost in-range exact tokens or included the preceding aligned-bucket sample.");
        Expect(custom.Points.Count <= TelemetryRepository.MaximumTokenFlowPoints,
            "A custom window exceeded the bounded 500-point response.");

        var all = await repository.GetTokenFlowSeriesRangeAsync(
            hours: 24,
            bucketMinutes: 1,
            includeEmptyBuckets: false,
            allHistory: true,
            cancellationToken: CancellationToken.None);
        Expect(all.Selection == "all", "All-history selection was not explicit.");
        Expect(all.EffectiveFrom == excludedObservation,
            "All-history did not begin at the first canonical exact sample.");
        Expect(all.Points.Sum(point => point.TotalTokens) == 35,
            "All-history did not retain every canonical exact token delta.");
        Expect(all.Points.Count <= TelemetryRepository.MaximumTokenFlowPoints,
            "All-history exceeded the bounded 500-point response.");

        // "The last hour" counts its first bucket whole, also what came before the exact minute.
        const long half = 30 * 60;
        var firstBucket = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds() / half * half);
        await repository.InsertTokenSampleAsync(
            FlowSample(
                "flow-first-bucket",
                firstBucket,
                new TokenUsage(7, 0, 0, 0, 0, 7),
                new TokenUsage(7, 0, 0, 0, 0, 7)));
        var relative = await repository.GetTokenFlowSeriesAsync(hours: 3, bucketMinutes: 30);
        Expect(relative.Hours == 3 && relative.EffectiveFrom == firstBucket && relative.WindowStart == firstBucket
            && relative.Points[0].BucketStart == firstBucket && relative.Points[0].TotalTokens == 7,
            $"A relative window must begin with a whole bucket: {relative.EffectiveFrom:O}, {relative.Points[0].TotalTokens} Token.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task AnonymousSourceCopiesRemainBaselineUnknownAsync()
{
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var databasePath = Path.Combine(directory, "spec.db");
    var original = Path.Combine(sessions, "anonymous-original.jsonl");
    var copied = Path.Combine(sessions, "anonymous-copy.jsonl");
    var timestamp = DateTimeOffset.UtcNow.AddMinutes(-20);
    var contents = string.Join(
        "\n",
        TokenLine(timestamp, Usage(100)),
        TokenLine(timestamp.AddMinutes(1), Usage(120)),
        string.Empty);
    await File.WriteAllTextAsync(original, contents);
    File.Copy(original, copied);

    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var backfill =
            new CodexHistoryBackfill(new CodexEventParser(), repository);

        var result = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);

        Expect(
            result.Status == HistoryBackfillBatchStatus.Complete
            && result.TokenEvents == 4
            && result.ExactSamplesWritten == 0,
            "Anonymous original/copy replay was not retained conservatively.");
        Expect(
            (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens) == 0,
            "Anonymous original/copy replay contributed additive exact usage.");

        await using var connection =
            new SqliteConnection($"Data Source={databasePath};Mode=ReadWrite");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                COUNT(*),
                COALESCE(SUM(CASE WHEN is_baseline = 1 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(
                    CASE WHEN provenance = 'StaleOrUnknown' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(
                    CASE WHEN logical_event_key IS NULL THEN 1 ELSE 0 END), 0)
            FROM token_samples;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        Expect(
            reader.GetInt64(0) == 4
            && reader.GetInt64(1) == 4
            && reader.GetInt64(2) == 4
            && reader.GetInt64(3) == 4,
            "Anonymous observations were not preserved solely as baseline/unknown evidence.");

        var checkpoints =
            await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(
            checkpoints.Count == 2
            && checkpoints.Values.All(
                static checkpoint =>
                    checkpoint.SessionId?.StartsWith(
                        "file-",
                        StringComparison.Ordinal) == true
                    && checkpoint.TokenEvents == 2
                    && checkpoint.ExactSamples == 0
                    && !checkpoint.SequenceTrusted),
            "Anonymous checkpoints incorrectly claimed an exact trusted sequence.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task BaselineUpgradeAsync()
{
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var source = Path.Combine(
        sessions,
        "rollout-2026-07-26T00-00-00-10000000-0000-0000-0000-000000000001.jsonl");
    var timestamp = DateTimeOffset.UtcNow.AddMinutes(-20);
    var firstUsage = new TokenUsage(100, 20, 0, 20, 0, 140);
    var secondUsage = new TokenUsage(105, 21, 0, 21, 1, 148);
    var first = TokenLine(timestamp, firstUsage);
    var second = TokenLine(timestamp.AddMinutes(1), secondUsage);
    await File.WriteAllTextAsync(
        source,
        SessionMeta(timestamp.AddMinutes(-1), "10000000-0000-0000-0000-000000000001")
        + "\n" + first + "\n" + second + "\n");

    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var parser = new CodexEventParser();
        var snapshotEvent = parser.Parse(source, second, includeContent: false)!;
        await repository.InsertTokenSampleAsync(
            new TokenSample(
                snapshotEvent.EventKey,
                "codex",
                "10000000-0000-0000-0000-000000000001",
                snapshotEvent.Timestamp,
                secondUsage,
                null,
                true,
                ProvenanceGrade.LocalExact)
            {
                LogicalEventKey = EventKeyFactory.CreateLogicalToken(
                    "codex",
                    "10000000-0000-0000-0000-000000000001",
                    1),
                TokenOrdinal = 1,
                SemanticFingerprint =
                    EventKeyFactory.CreateTokenSemanticFingerprint(
                        snapshotEvent.Timestamp,
                        secondUsage,
                        snapshotEvent.LastTokenUsage,
                        snapshotEvent.ContextWindow)
            });

        var backfill = new CodexHistoryBackfill(parser, repository);
        var result = await backfill.RunBatchAsync(EnabledOptions(sessions), isSystemIdle: true);
        Expect(result.Status == HistoryBackfillBatchStatus.Complete, "Replay did not complete.");
        Expect(result.ExactSamplesWritten == 2, "Insert plus baseline upgrade were not both applied.");
        Expect(await repository.CountAsync("token_samples") == 2, "Upgrade created a duplicate event.");
        var history = await repository.GetHistoryAsync(24);
        Expect(history.Sum(point => point.TotalTokens) == 148, "Baseline was not upgraded to exact history.");
        Expect(
            !await repository.InsertTokenSampleAsync(
                new TokenSample(
                    snapshotEvent.EventKey,
                    "codex",
                    "10000000-0000-0000-0000-000000000001",
                    snapshotEvent.Timestamp,
                    secondUsage,
                    null,
                    true,
                    ProvenanceGrade.LocalExact)
                {
                    LogicalEventKey = EventKeyFactory.CreateLogicalToken(
                        "codex",
                        "10000000-0000-0000-0000-000000000001",
                        1),
                    TokenOrdinal = 1,
                    SemanticFingerprint =
                        EventKeyFactory.CreateTokenSemanticFingerprint(
                            snapshotEvent.Timestamp,
                            secondUsage,
                            snapshotEvent.LastTokenUsage,
                            snapshotEvent.ContextWindow)
                }),
            "A later snapshot was allowed to downgrade an exact event.");
        history = await repository.GetHistoryAsync(24);
        Expect(history.Sum(point => point.TotalTokens) == 148, "Exact history was downgraded by a snapshot.");

        var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();
        var checkpoint = checkpoints[source];
        Expect(checkpoint.State == "complete", "Completion checkpoint was not durable.");
        Expect(checkpoint.ByteOffset == new FileInfo(source).Length, "Checkpoint stopped before EOF.");
        Expect(checkpoint.PreviousTotal?.ReportedTotalTokens == 148, "Resume total was not stored.");
        Expect(checkpoint.SequenceTrusted, "A clean replay unexpectedly lost sequence trust.");

        var secondRun = await backfill.RunBatchAsync(EnabledOptions(sessions), isSystemIdle: true);
        Expect(secondRun.Status == HistoryBackfillBatchStatus.Complete, "Completed replay did not stay complete.");
        Expect(await repository.CountAsync("token_samples") == 2, "Completed replay double counted.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task HistorySemanticConflictQuarantinesSuffixAsync()
{
    await RunHistorySemanticConflictCaseAsync(zeroDeltaConflict: false);
    await RunHistorySemanticConflictCaseAsync(zeroDeltaConflict: true);
}

static async Task RunHistorySemanticConflictCaseAsync(bool zeroDeltaConflict)
{
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var sessionId = zeroDeltaConflict
        ? "12000000-0000-0000-0000-000000000012"
        : "11000000-0000-0000-0000-000000000011";
    var source = Path.Combine(
        sessions,
        $"rollout-2026-07-26T00-00-00-{sessionId}.jsonl");
    var timestamp = DateTimeOffset.UtcNow.AddMinutes(-20);
    var conflictTotal = zeroDeltaConflict ? 100 : 200;
    await File.WriteAllTextAsync(
        source,
        string.Join(
            "\n",
            SessionMeta(timestamp.AddSeconds(-1), sessionId),
            TokenLine(timestamp, Usage(100)),
            TokenLine(timestamp.AddSeconds(1), Usage(conflictTotal)),
            TokenLine(timestamp.AddSeconds(2), Usage(250)),
            string.Empty));

    try
    {
        var databasePath = Path.Combine(directory, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var parser = new CodexEventParser();
        var acceptedLine = TokenLine(timestamp.AddSeconds(1), Usage(150));
        var accepted = parser.Parse(source, acceptedLine, includeContent: false)!;
        Expect(
            await repository.InsertTokenSampleAsync(
                new TokenSample(
                    accepted.EventKey,
                    "codex",
                    sessionId,
                    accepted.Timestamp,
                    Usage(150),
                    Usage(50),
                    false,
                    ProvenanceGrade.LocalExact)
                {
                    LogicalEventKey = EventKeyFactory.CreateLogicalToken(
                        "codex",
                        sessionId,
                        1),
                    TokenOrdinal = 1,
                    SemanticFingerprint =
                        EventKeyFactory.CreateTokenSemanticFingerprint(
                            accepted.Timestamp,
                            Usage(150),
                            accepted.LastTokenUsage,
                            accepted.ContextWindow)
                }),
            "The accepted ordinal fixture was not inserted.");

        var backfill = new CodexHistoryBackfill(parser, repository);
        var first = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        var checkpoint =
            (await repository.GetHistoryBackfillCheckpointsAsync())[source];

        Expect(
            first.Status == HistoryBackfillBatchStatus.NoEligibleFiles
            && first.ExactSamplesWritten == 0,
            "A semantic conflict did not roll back the complete history chunk.");
        Expect(
            checkpoint.State == "invalidated"
            && checkpoint.PendingReason == "semantic_token_conflict"
            && checkpoint.ByteOffset == 0
            && !checkpoint.SequenceTrusted
            && checkpoint.CompletedAt is null
            && checkpoint.NextTokenOrdinal is null
            && checkpoint.TokenOrdinalContract
                == CodexTokenEnvelopeClassifier.UntrustedOrdinalContract,
            "A semantic conflict left a complete or trusted history checkpoint.");

        var second = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        Expect(
            second.Status == HistoryBackfillBatchStatus.NoEligibleFiles
            && second.ExactSamplesWritten == 0,
            "An invalidated semantic-conflict source was automatically replayed.");

        await using var connection =
            new SqliteConnection($"Data Source={databasePath};Mode=ReadWrite");
        await connection.OpenAsync();
        await using (var tokenCommand = connection.CreateCommand())
        {
            tokenCommand.CommandText =
                """
                SELECT token_ordinal, delta_total_tokens
                FROM token_samples
                WHERE quality_epoch = $quality_epoch
                  AND provider = 'codex'
                  AND session_id = $session_id
                  AND is_baseline = 0
                ORDER BY token_ordinal;
                """;
            tokenCommand.Parameters.AddWithValue(
                "$quality_epoch",
                TelemetryRepository.CurrentQualityEpoch);
            tokenCommand.Parameters.AddWithValue("$session_id", sessionId);
            var rows = new List<(long Ordinal, long Delta)>();
            await using var reader = await tokenCommand.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows.Add((reader.GetInt64(0), reader.GetInt64(1)));
            }

            Expect(
                rows.SequenceEqual(new[] { (1L, 50L) }),
                $"A semantic-conflict suffix entered exact usage: {string.Join(",", rows)}.");
        }

        await using (var auditCommand = connection.CreateCommand())
        {
            auditCommand.CommandText =
                """
                SELECT
                    (SELECT COALESCE(SUM(occurrences), 0)
                     FROM logical_token_conflicts
                     WHERE quality_epoch = $quality_epoch
                       AND provider = 'codex'),
                    (SELECT COUNT(*)
                     FROM history_backfill_issues
                     WHERE quality_epoch = $quality_epoch
                       AND replay_contract_version = $replay_contract_version
                       AND source_path = $source_path
                       AND kind = 'semantic_token_conflict'),
                    (SELECT COUNT(*)
                     FROM history_token_fingerprints
                     WHERE quality_epoch = $quality_epoch
                       AND replay_contract_version = $replay_contract_version
                       AND source_path = $source_path
                       AND token_ordinal >= 1);
                """;
            auditCommand.Parameters.AddWithValue(
                "$quality_epoch",
                TelemetryRepository.CurrentQualityEpoch);
            auditCommand.Parameters.AddWithValue(
                "$replay_contract_version",
                TelemetryRepository.CurrentHistoryReplayContract);
            auditCommand.Parameters.AddWithValue("$source_path", source);
            await using var reader = await auditCommand.ExecuteReaderAsync();
            await reader.ReadAsync();
            Expect(
                reader.GetInt64(0) == 0
                && reader.GetInt64(1) == 1
                && reader.GetInt64(2) == 0,
                "A rolled-back semantic-conflict chunk retained transactional rows or lost its fail-closed issue.");
        }
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task LatestTokenAnchorUsesOrdinalAsync()
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-5);
        const string sessionId = "10000000-0000-0000-0000-000000000099";

        await repository.InsertTokenSampleAsync(
            new TokenSample(
                "anchor-event-1",
                "codex",
                sessionId,
                timestamp,
                Usage(20),
                Usage(10),
                false,
                ProvenanceGrade.LocalExact)
            {
                LogicalEventKey = "anchor-logical-1",
                TokenOrdinal = 11
            });
        await repository.InsertTokenSampleAsync(
            new TokenSample(
                "anchor-event-2",
                "codex",
                sessionId,
                timestamp,
                Usage(10),
                Usage(10),
                false,
                ProvenanceGrade.LocalExact)
            {
                LogicalEventKey = "anchor-logical-2",
                TokenOrdinal = 10
            });

        var latest = await repository.GetLatestTokenTotalAsync(
            "codex",
            sessionId,
            timestamp);
        Expect(
            latest?.ReportedTotalTokens == 20,
            "The same-timestamp fork anchor was not ordered by its durable token ordinal.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task HistoryCheckpointProgressKeepsOwnerAsync()
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var databasePath = Path.Combine(directory, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        const string owner = "abc00000-0000-4000-8000-0000000000aa";
        var path = Path.Combine(directory, $"rollout-{owner}.jsonl");
        var now = DateTimeOffset.UtcNow;
        var first = new HistoryBackfillCheckpoint(path, 10, 40, now, "paused", "budget_paused",
            owner, new TokenUsage(10, 0, 0, 2, 0, 12), true, 1, 1, 0, 0, now, null, 1);
        await repository.UpsertHistoryBackfillCheckpointAsync(first);
        await using var db = new SqliteConnection($"Data Source={databasePath}");
        await db.OpenAsync();
        using var probe = db.CreateCommand();
        probe.CommandText = """
            CREATE TRIGGER redundant_history_owner BEFORE UPDATE OF session_id ON history_backfill_files
            WHEN OLD.session_id IS NEW.session_id
            BEGIN SELECT RAISE(ABORT, 'redundant history session index assignment'); END;
            CREATE TRIGGER reject_history_progress BEFORE UPDATE ON history_backfill_files
            WHEN NEW.byte_offset = 19
            BEGIN SELECT RAISE(ABORT, 'simulated checkpoint failure'); END;
            """;
        await probe.ExecuteNonQueryAsync();
        try
        {
            await repository.UpsertHistoryBackfillCheckpointAsync(first with { ByteOffset = 19 });
            throw new InvalidOperationException("The failing checkpoint update succeeded.");
        }
        catch (SqliteException ex) when (ex.Message.Contains("simulated checkpoint failure", StringComparison.Ordinal)) { }
        Expect(await repository.GetHistoryBackfillCheckpointAsync(path) == first, "A failed update changed history.");

        async Task Write(HistoryBackfillCheckpoint value, long revisionDelta)
        {
            var revision = (await repository.GetDerivedReadModelStatusAsync()).SourceRevision;
            await repository.UpsertHistoryBackfillCheckpointAsync(value);
            Expect(await repository.GetHistoryBackfillCheckpointAsync(path) == value,
                "Progress, ownership or ordinal did not round-trip.");
            Expect((await repository.GetDerivedReadModelStatusAsync()).SourceRevision == revision + revisionDelta,
                "History did not invalidate attribution exactly on ownership change.");
        }
        var next = first with
        {
            ByteOffset = 40, State = "complete", PendingReason = null, PreviousTotal = null, CompletedAt = now,
            SequenceTrusted = false, TokenEvents = 4, ExactSamples = 2, ParseErrors = 1,
            SkippedOversizedLines = 1, UpdatedAt = now.AddSeconds(1), NextTokenOrdinal = 4
        };
        await Write(next, 0);
        await Write(next with { SessionId = owner.ToUpperInvariant() }, 1);
        await Write(first with { SessionId = "other" }, 1);
        await Write(next with { SessionId = "other" }, 0);
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task BudgetedResumeAsync()
{
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var source = Path.Combine(
        sessions,
        "rollout-2026-07-26T00-00-00-20000000-0000-0000-0000-000000000002.jsonl");
    var timestamp = DateTimeOffset.UtcNow.AddMinutes(-30);
    var firstUsage = new TokenUsage(80, 10, 0, 10, 0, 100);
    var secondUsage = new TokenUsage(120, 15, 0, 15, 0, 150);
    var text = new StringBuilder();
    text.AppendLine(SessionMeta(timestamp.AddMinutes(-1), "20000000-0000-0000-0000-000000000002"));
    text.AppendLine(TokenLine(timestamp, firstUsage));
    for (var index = 0; index < 500; index++)
    {
        text.Append("{\"timestamp\":\"")
            .Append(timestamp.ToString("O"))
            .Append("\",\"type\":\"ignored\",\"payload\":{\"pad\":\"")
            .Append('x', 1800)
            .AppendLine("\"}}");
    }

    text.AppendLine(TokenLine(timestamp.AddMinutes(1), secondUsage));
    await File.WriteAllTextAsync(source, text.ToString());

    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var options = EnabledOptions(sessions) with
        {
            MaxLineBytes = 64 * 1024,
            ReadChunkBytes = 128 * 1024,
            MaxBytesPerBatch = 128 * 1024
        };

        var firstBatch = await backfill.RunBatchAsync(options, isSystemIdle: true);
        Expect(firstBatch.Status == HistoryBackfillBatchStatus.Progress, "Byte budget did not pause replay.");
        var progressDiagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-history-backfill");
        Expect(
            progressDiagnostic.State == "healthy",
            "A clean progress batch was mislabeled as a quality problem.");
        var firstCheckpoint = (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        Expect(firstCheckpoint.ByteOffset > 0, "Paused replay made no durable progress.");
        Expect(firstCheckpoint.ByteOffset < new FileInfo(source).Length, "First batch ignored its budget.");

        HistoryBackfillBatchResult batch = firstBatch;
        for (var pass = 0; pass < 10 && batch.Status != HistoryBackfillBatchStatus.Complete; pass++)
        {
            batch = await backfill.RunBatchAsync(options, isSystemIdle: true);
        }

        Expect(batch.Status == HistoryBackfillBatchStatus.Complete, "Replay did not resume to completion.");
        Expect(await repository.CountAsync("token_samples") == 2, "Resume duplicated token samples.");
        var history = await repository.GetHistoryAsync(24);
        Expect(history.Sum(point => point.TotalTokens) == 150, "Resumed deltas are not exact.");
        var diagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-history-backfill");
        Expect(
            diagnostic.State == "healthy",
            "A clean completed history replay was not healthy.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task CorruptRecordsBreakDeltaChainAsync()
{
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var source = Path.Combine(
        sessions,
        "rollout-2026-07-26T00-00-00-30000000-0000-0000-0000-000000000003.jsonl");
    var timestamp = DateTimeOffset.UtcNow.AddMinutes(-40);
    var text = new StringBuilder();
    text.AppendLine(SessionMeta(timestamp.AddMinutes(-1), "30000000-0000-0000-0000-000000000003"));
    text.AppendLine(TokenLine(timestamp, new TokenUsage(80, 10, 0, 10, 0, 100)));
    text.AppendLine("{\"timestamp\":\"broken\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\"");
    text.AppendLine(TokenLine(timestamp.AddMinutes(1), new TokenUsage(120, 15, 0, 15, 0, 150)));
    text.Append('z', 70 * 1024).AppendLine();
    text.AppendLine(TokenLine(timestamp.AddMinutes(2), new TokenUsage(128, 16, 0, 16, 0, 160)));
    text.AppendLine(TokenLine(timestamp.AddMinutes(3), new TokenUsage(132, 16, 0, 17, 0, 165)));
    await File.WriteAllTextAsync(source, text.ToString());

    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var result = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with
            {
                MaxLineBytes = 64 * 1024,
                ReadChunkBytes = 512 * 1024,
                MaxBytesPerBatch = 512 * 1024
            },
            isSystemIdle: true);

        Expect(result.Status == HistoryBackfillBatchStatus.Complete, "Damaged file did not finish safely.");
        Expect(result.ParseErrors == 1, "Corrupt token record was not reported.");
        Expect(result.SkippedOversizedLines == 1, "Oversized record was not reported.");
        Expect(await repository.CountAsync("history_backfill_issues") >= 2, "Issues were not persisted.");
        var history = await repository.GetHistoryAsync(24);
        Expect(
            history.Sum(point => point.TotalTokens) == 100,
            "Unknown intervals leaked into the exact history total.");
        Expect(
            await repository.CountAsync("token_samples") == 4,
            "A damaged root source discarded later valid cumulative baselines.");
        var checkpoint = (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        Expect(checkpoint.ParseErrors == 1, "Parse error was not checkpointed.");
        Expect(checkpoint.SkippedOversizedLines == 1, "Oversized count was not checkpointed.");
        Expect(
            checkpoint.NextTokenOrdinal is null
            && checkpoint.TokenOrdinalContract
                == CodexTokenEnvelopeClassifier.UntrustedOrdinalContract,
            "An unknowable physical record did not durably invalidate later ordinal evidence.");
        var diagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-history-backfill");
        Expect(
            diagnostic.State == "partial"
            && diagnostic.Message.Contains(
                "parse_errors=1; skipped_oversized_lines=1",
                StringComparison.Ordinal),
            "Historical gaps were not separated from current operational health.");

        var terminal = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with
            {
                MaxLineBytes = 64 * 1024,
                ReadChunkBytes = 512 * 1024,
                MaxBytesPerBatch = 512 * 1024
            },
            isSystemIdle: true);
        Expect(
            terminal.Status == HistoryBackfillBatchStatus.Complete
            && terminal.BytesInspected == 0
            && terminal.FilesTouched == 0,
            "A completed history replay did not settle into a zero-work terminal batch.");
        var terminalDiagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-history-backfill");
        Expect(
            terminalDiagnostic.State == "partial",
            "A zero-work terminal batch mislabeled historical gaps as an active failure.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task InvalidTimestampConsumesSharedOrdinalAsync()
{
    const string sessionId = "66000000-0000-0000-0000-000000000066";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var source = Path.Combine(
        sessions,
        $"rollout-2026-07-27T23-00-00-{sessionId}.jsonl");
    var databasePath = Path.Combine(directory, "spec.db");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-5);
    var validTimestampToken = TokenLine(
        timestamp.AddSeconds(2),
        new TokenUsage(130, 0, 0, 20, 0, 150));
    var timestampSuffix = validTimestampToken.IndexOf(
        "\",\"type\"",
        StringComparison.Ordinal);
    var invalidTimestampToken =
        "{\"timestamp\":\"not-a-timestamp"
        + validTimestampToken[timestampSuffix..];
    await File.WriteAllTextAsync(
        source,
        string.Join(
            "\n",
            SessionMeta(timestamp, sessionId),
            TokenLine(
                timestamp.AddSeconds(1),
                new TokenUsage(80, 0, 0, 20, 0, 100)),
            invalidTimestampToken,
            TokenLine(
                timestamp.AddSeconds(3),
                new TokenUsage(140, 0, 0, 20, 0, 160)),
            TokenLine(
                timestamp.AddSeconds(4),
                new TokenUsage(148, 0, 0, 22, 0, 170)),
            string.Empty));

    try
    {
        Expect(
            CodexTokenEnvelopeClassifier.Classify(invalidTimestampToken)
                == CodexTokenEnvelopeClassification.Token,
            "The shared classifier did not recognize the invalid-timestamp token envelope.");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var result = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        var rows = await ReadStoredTokenRowsAsync(databasePath, sessionId);
        Expect(
            result.Status == HistoryBackfillBatchStatus.Complete
            && result.TokenEvents == 4
            && result.ParseErrors == 1,
            $"The recognized invalid token was not consumed and reported exactly once: status={result.Status}; token_events={result.TokenEvents}; parse_errors={result.ParseErrors}.");
        Expect(
            rows.Count == 3
            && rows[0].TokenOrdinal == 0
            && rows[1].TokenOrdinal == 2
            && rows[1].IsBaseline
            && rows[2].TokenOrdinal == 3
            && rows[2].Delta?.ReportedTotalTokens == 10,
            "History replay compressed the shared ordinal or failed to rebase the delta chain.");
        var checkpoint =
            (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        Expect(
            checkpoint.NextTokenOrdinal == 4
            && checkpoint.TokenEvents == 4
            && checkpoint.TokenOrdinalContract
                == CodexTokenEnvelopeClassifier.CurrentOrdinalContract,
            "The recognized parse failure did not preserve durable ordinal continuity.");
        Expect(
            (await repository.GetHistoryAsync(24))
                .Sum(point => point.TotalTokens) == 110,
            "The invalid-timestamp interval leaked into exact usage.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task LiveAndHistoryTokenContractsMatchAsync()
{
    const string sessionId = "75000000-0000-0000-0000-000000000075";
    var directory = CreateTemporaryDirectory();
    var liveRoot = Path.Combine(directory, "live-sessions");
    var historyRoot = Path.Combine(directory, "history-sessions");
    Directory.CreateDirectory(liveRoot);
    Directory.CreateDirectory(historyRoot);
    var timestamp = DateTimeOffset.UtcNow.AddHours(-2);
    var validTimestampToken = TokenLine(
        timestamp.AddSeconds(2),
        new TokenUsage(130, 0, 0, 20, 0, 150));
    var timestampSuffix = validTimestampToken.IndexOf(
        "\",\"type\"",
        StringComparison.Ordinal);
    var invalidTimestampToken =
        "{\"timestamp\":\"not-a-timestamp"
        + validTimestampToken[timestampSuffix..];
    var initialContent = string.Join(
        "\n",
        SessionMeta(timestamp, sessionId),
        TokenLine(
            timestamp.AddSeconds(1),
            new TokenUsage(80, 0, 0, 20, 0, 100)),
        string.Empty);
    var appendedContent = string.Join(
        "\n",
        invalidTimestampToken,
        TokenLine(
            timestamp.AddSeconds(3),
            new TokenUsage(140, 0, 0, 20, 0, 160)),
        TokenLine(
            timestamp.AddSeconds(4),
            new TokenUsage(148, 0, 0, 22, 0, 170)),
        string.Empty);
    var fullContent = initialContent + appendedContent;
    var fileName =
        $"rollout-2026-07-27T23-30-00-{sessionId}.jsonl";
    await File.WriteAllTextAsync(
        Path.Combine(liveRoot, fileName),
        initialContent);
    await File.WriteAllTextAsync(
        Path.Combine(historyRoot, fileName),
        fullContent);

    try
    {
        var liveDatabasePath = Path.Combine(directory, "live.db");
        var liveRepository = new TelemetryRepository(liveDatabasePath);
        await liveRepository.InitializeAsync();
        await using (var collector = new CodexCollector(
                         new CodexCollectorOptions
                         {
                             SessionsRoot = liveRoot,
                             CaptureMessageContent = false,
                             EnableFileSystemWatcher = false,
                             WarmSessionLimit = 8
                         },
                         new TelemetryIngestor(
                             new CodexEventParser(),
                             liveRepository),
                         liveRepository))
        {
            await collector.StartAsync();
            await File.AppendAllTextAsync(
                Path.Combine(liveRoot, fileName),
                appendedContent);
            await collector.ReconcileAsync();
            await collector.StopAsync();
        }

        var historyDatabasePath = Path.Combine(directory, "history.db");
        var historyRepository =
            new TelemetryRepository(historyDatabasePath);
        await historyRepository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            historyRepository);
        var historyResult = await backfill.RunBatchAsync(
            EnabledOptions(historyRoot),
            isSystemIdle: true);

        var liveRows = await ReadStoredTokenRowsAsync(
            liveDatabasePath,
            sessionId);
        var historyRows = await ReadStoredTokenRowsAsync(
            historyDatabasePath,
            sessionId);
        Expect(
            historyResult.Status == HistoryBackfillBatchStatus.Complete
            && liveRows.Select(static row => row.TokenOrdinal)
                .SequenceEqual(new long?[] { 0, 2, 3 })
            && historyRows.Select(static row => row.TokenOrdinal)
                .SequenceEqual(new long?[] { 0, 2, 3 })
            && liveRows[0].IsBaseline
            && !historyRows[0].IsBaseline
            && liveRows[1].IsBaseline
            && historyRows[1].IsBaseline
            && liveRows[2] == historyRows[2]
            && liveRows[2].Delta?.ReportedTotalTokens == 10,
            "Live and history paths diverged on the shared ordinal/delta contract. "
            + $"live={JsonSerializer.Serialize(liveRows)}; "
            + $"history={JsonSerializer.Serialize(historyRows)}.");
        var liveExact = (await liveRepository.GetHistoryAsync(24))
            .Sum(point => point.TotalTokens);
        var historyExact = (await historyRepository.GetHistoryAsync(24))
            .Sum(point => point.TotalTokens);
        Expect(
            liveExact == 10
            && historyExact == 110,
            "The startup baseline and full-history recovery boundary were not applied consistently.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task PaginatedRolloutsAsync()
{
    const string id = "67000000-0000-0000-0000-000000000067";
    var directory = CreateTemporaryDirectory();
    var sources = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sources);
    var at = DateTimeOffset.UtcNow.AddHours(-2);
    var paths = new[] {
        Path.Combine(sources, $"rollout-2026-09-29T00-00-00-{id}.jsonl"),
        Path.Combine(sources, $"rollout-2026-09-29T01-00-00-{id}_68000000-0000-0000-0000-000000000068.jsonl"),
        Path.Combine(sources, $"rollout-2026-09-29T02-00-00-{id}_69000000-0000-0000-0000-000000000069.jsonl")
    };
    try
    {
        await File.WriteAllTextAsync(paths[0], SessionMeta(at, id) + "\n" + TokenLine(at.AddSeconds(1), Usage(100)) + "\n");
        await File.WriteAllTextAsync(paths[1], SessionMeta(at, id) + "\n" + TokenLine(at.AddMinutes(1), Usage(110), Usage(20)) + "\n" + TokenLine(at.AddMinutes(2), Usage(140), Usage(30)) + "\n");
        await File.WriteAllTextAsync(paths[2], SessionMeta(at, id) + "\n" + TokenLine(at.AddMinutes(3), Usage(115), Usage(25)) + "\n" + TokenLine(at.AddMinutes(4), Usage(150), Usage(35)) + "\n");
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var options = EnabledOptions(sources) with { MaxFilesPerBatch = 16 };
        var result = await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
        var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(checkpoints.Count == 3 && checkpoints.Values.All(c => c.State == "complete" && c.SessionId == id), "Paginated file IDs escaped into session identity.");
        Expect((await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 210, "Pagination inherited totals were double counted or page ordinals collided; expected 100+20+30+25+35.");
        // Live ingestion must use the same keys as replay, including across restarts.
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        foreach (var path in paths)
        {
            long ordinal = 0;
            foreach (var line in await File.ReadAllLinesAsync(path))
                await ingestor.IngestCodexLineAsync(path, line, false, false, "full", fullSequentialReplayFromStart: true, tokenOrdinal: line.Contains("token_count") ? ordinal++ : null);
        }
        await File.AppendAllTextAsync(paths[2], TokenLine(at.AddMinutes(5), Usage(160), Usage(10)) + "\n");
        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
        Expect((await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 220, "Live replay, page append, or restart duplicated/missed page usage.");
        const string childId = "70000000-0000-0000-0000-000000000070";
        var child = Path.Combine(sources, $"rollout-2026-09-29T03-00-00-{childId}.jsonl");
        await File.WriteAllTextAsync(child, ForkSessionMeta(at, childId, id) + "\n"
            + TokenLine(at.AddMinutes(6), Usage(115), Usage(25)) + "\n"
            + TokenLine(at.AddMinutes(7), Usage(150), Usage(35)) + "\n"
            + TokenLine(at.AddMinutes(8), Usage(165), Usage(15)) + "\n");
        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
        Expect((await repository.GetHistoryBackfillCheckpointsAsync()).ContainsKey(child), "Children of paginated parents were starved.");
        Expect((await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 235, "Copied parent page prefix was not excluded from child usage.");
    }
    finally { ClearPoolsAndDelete(directory); }
}

static async Task ActiveAndArchivedRootsReplayTogetherAsync()
{
    const string activeId = "67000000-0000-0000-0000-000000000067";
    const string archiveId = "68000000-0000-0000-0000-000000000068";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    var archive = Path.Combine(directory, "archived_sessions");
    Directory.CreateDirectory(sessions);
    Directory.CreateDirectory(archive);
    var timestamp = DateTimeOffset.UtcNow.AddHours(-6);
    var activeSource = Path.Combine(
        sessions,
        $"rollout-2026-07-27T18-00-00-{activeId}.jsonl");
    var archiveSource = Path.Combine(
        archive,
        $"rollout-2026-07-27T17-00-00-{archiveId}.jsonl");
    await File.WriteAllTextAsync(
        activeSource,
        string.Join(
            "\n",
            SessionMeta(timestamp, activeId),
            TokenLine(
                timestamp.AddSeconds(1),
                new TokenUsage(24, 0, 0, 6, 0, 30)),
            string.Empty));
    await File.WriteAllTextAsync(
        archiveSource,
        string.Join(
            "\n",
            SessionMeta(timestamp.AddMinutes(-1), archiveId),
            TokenLine(
                timestamp,
                new TokenUsage(32, 0, 0, 8, 0, 40)),
            string.Empty));

    try
    {
        var databasePath = Path.Combine(directory, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var result = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with
            {
                AdditionalSessionsRoots = new[] { archive },
                MaxFilesPerBatch = 4
            },
            isSystemIdle: true);
        var checkpoints =
            await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(
            result.Status == HistoryBackfillBatchStatus.Complete
            && checkpoints.Count == 2
            && checkpoints[activeSource].State == "complete"
            && checkpoints[archiveSource].State == "complete",
            "The active and archived sources did not complete in one replay view.");
        Expect(
            (await repository.GetHistoryAsync(24))
                .Sum(point => point.TotalTokens) == 70,
            "One history root was omitted or counted more than once.");
        var catalog = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 10,
                TitleMode = "smart",
                CatalogScope = "all"
            });
        Expect(
            catalog.Total == 2
            && catalog.Items.All(
                item => !string.IsNullOrWhiteSpace(
                    item.Project?.DisplayName ?? item.ProjectName)),
            "Archived replay produced token rows without durable session/project identity.");
        await repository.RefreshSourceLifecycleAsync(
            "codex",
            new[] { activeSource },
            scanComplete: true,
            now: DateTimeOffset.UtcNow);
        var currentBeforeSecondReplay = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 10,
                CatalogScope = "current"
            });
        var historyBeforeSecondReplay = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 10,
                CatalogScope = "history"
            });
        Expect(
            currentBeforeSecondReplay.Total == 1
            && currentBeforeSecondReplay.Items.Single().SessionId == activeId
            && historyBeforeSecondReplay.Total == 1
            && historyBeforeSecondReplay.Items.Single().SessionId == archiveId,
            "The collector source-root scan did not establish current/history scope.");
        var second = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with
            {
                AdditionalSessionsRoots = new[] { archive },
                MaxFilesPerBatch = 4
            },
            isSystemIdle: true);
        Expect(
            second.Status == HistoryBackfillBatchStatus.Complete
            && second.ExactSamplesWritten == 0
            && await repository.CountAsync("token_samples") == 2,
            "A second dual-root replay duplicated an already recorded token event.");
        var currentAfterSecondReplay = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 10,
                CatalogScope = "current"
            });
        var historyAfterSecondReplay = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 10,
                CatalogScope = "history"
            });
        var allAfterSecondReplay = await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 10,
                CatalogScope = "all"
            });
        Expect(
            currentAfterSecondReplay.Total == 1
            && currentAfterSecondReplay.Items.Single().SessionId == activeId
            && historyAfterSecondReplay.Total == 1
            && historyAfterSecondReplay.Items.Single().SessionId == archiveId
            && allAfterSecondReplay.Total == 2,
            "Historical replay overrode the collector-owned current/history lifecycle.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task HistoryReplayContractPreservesLegacyEvidenceAsync()
{
    const string sessionId = "76000000-0000-0000-0000-000000000076";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var timestamp = DateTimeOffset.UtcNow.AddHours(-8);
    var source = Path.Combine(
        sessions,
        $"rollout-2026-07-27T16-00-00-{sessionId}.jsonl");
    await File.WriteAllTextAsync(
        source,
        string.Join(
            "\n",
            SessionMeta(timestamp, sessionId),
            TokenLine(
                timestamp.AddSeconds(1),
                new TokenUsage(80, 0, 0, 20, 0, 100)),
            TokenLine(
                timestamp.AddSeconds(2),
                new TokenUsage(120, 0, 0, 30, 0, 150)),
            string.Empty));

    try
    {
        var databasePath = Path.Combine(directory, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var file = new FileInfo(source);
        var now = DateTimeOffset.UtcNow;
        await repository.UpsertHistoryBackfillCheckpointAsync(
            new HistoryBackfillCheckpoint(
                source,
                file.Length,
                file.Length,
                file.LastWriteTimeUtc,
                "complete",
                null,
                sessionId,
                new TokenUsage(120, 0, 0, 30, 0, 150),
                true,
                2,
                1,
                0,
                0,
                now,
                now,
                2,
                CodexTokenEnvelopeClassifier.CurrentOrdinalContract));
        await repository.RecordHistoryBackfillIssueAsync(
            new HistoryBackfillIssue(
                source,
                0,
                "legacy_fixture",
                "Legacy audit evidence.",
                now));
        await repository.UpsertHistoryTokenFingerprintsAsync(
            new[]
            {
                new HistoryTokenFingerprint(
                    source,
                    0,
                    new TokenUsage(80, 0, 0, 20, 0, 100),
                    new TokenUsage(80, 0, 0, 20, 0, 100),
                    258400)
            });
        await using (var connection = new SqliteConnection(
                         $"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE history_backfill_files
                SET replay_contract_version = 1,
                    next_token_ordinal = NULL,
                    token_ordinal_contract = 'legacy-unkeyed-v0'
                WHERE source_path = $source;
                UPDATE history_backfill_issues
                SET replay_contract_version = 1
                WHERE source_path = $source;
                UPDATE history_token_fingerprints
                SET replay_contract_version = 1
                WHERE source_path = $source;
                """;
            command.Parameters.AddWithValue("$source", source);
            await command.ExecuteNonQueryAsync();
        }

        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var first = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        var rowsAfterFirst = await repository.CountAsync("token_samples");
        var second = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);

        await using var auditConnection = new SqliteConnection(
            $"Data Source={databasePath}");
        await auditConnection.OpenAsync();
        await using var audit = auditConnection.CreateCommand();
        audit.CommandText =
            """
            SELECT
                (SELECT COUNT(*) FROM history_backfill_files
                 WHERE source_path = $source
                   AND replay_contract_version = 1
                   AND token_ordinal_contract = 'legacy-unkeyed-v0'),
                (SELECT COUNT(*) FROM history_backfill_files
                 WHERE source_path = $source
                   AND replay_contract_version = $current_contract
                   AND state = 'complete'
                   AND byte_offset = file_length),
                (SELECT COUNT(*) FROM history_backfill_issues
                 WHERE source_path = $source
                   AND replay_contract_version = 1
                   AND kind = 'legacy_fixture'),
                (SELECT COUNT(*) FROM history_token_fingerprints
                 WHERE source_path = $source
                   AND replay_contract_version = 1),
                (SELECT COUNT(*) FROM history_token_fingerprints
                 WHERE source_path = $source
                   AND replay_contract_version = $current_contract);
            """;
        audit.Parameters.AddWithValue("$source", source);
        audit.Parameters.AddWithValue(
            "$current_contract",
            TelemetryRepository.CurrentHistoryReplayContract);
        await using var reader = await audit.ExecuteReaderAsync();
        await reader.ReadAsync();
        Expect(
            first.Status == HistoryBackfillBatchStatus.Complete
            && second.Status == HistoryBackfillBatchStatus.Complete
            && second.ExactSamplesWritten == 0
            && await repository.CountAsync("token_samples") == rowsAfterFirst
            && reader.GetInt64(0) == 1
            && reader.GetInt64(1) == 1
            && reader.GetInt64(2) == 1
            && reader.GetInt64(3) == 1
            && reader.GetInt64(4) == 2,
            "Replay v2 overwrote legacy evidence or was not idempotent.");
        var replayTotal = (await repository.GetHistoryAsync(24))
            .Sum(point => point.TotalTokens);
        Expect(
            replayTotal == 150,
            "Replay v2 did not expose the verified first last-usage event plus the following delta. "
            + $"observed={replayTotal}.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task HistorySourceReassociationIsContractSafeAsync()
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var databasePath = Path.Combine(directory, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var previous = Path.Combine(directory, "previous.jsonl");
        var current = Path.Combine(directory, "current.jsonl");
        var now = DateTimeOffset.UtcNow;

        HistoryBackfillCheckpoint Checkpoint(string path)
        {
            return new HistoryBackfillCheckpoint(
                path,
                10,
                10,
                now,
                "complete",
                null,
                "77000000-0000-0000-0000-000000000077",
                Usage(10),
                true,
                1,
                0,
                0,
                0,
                now,
                now,
                1,
                CodexTokenEnvelopeClassifier.CurrentOrdinalContract);
        }

        await repository.UpsertHistoryBackfillCheckpointAsync(
            Checkpoint(previous));
        await repository.RecordHistoryBackfillIssueAsync(
            new HistoryBackfillIssue(
                previous,
                0,
                "fixture",
                "Current replay evidence.",
                now));
        await repository.UpsertHistoryTokenFingerprintsAsync(
            new[]
            {
                new HistoryTokenFingerprint(
                    previous,
                    0,
                    Usage(10),
                    Usage(10),
                    258400)
            });
        await repository.UpsertSourceContinuityMarkerAsync(
            new SourceContinuityMarker(
                "history",
                previous,
                10,
                "fixture-fingerprint",
                now));

        await using (var connection = new SqliteConnection(
                         $"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var copyLegacy = connection.CreateCommand();
            copyLegacy.CommandText =
                """
                INSERT INTO history_backfill_files
                SELECT source_path, byte_offset, file_length, last_write_at,
                       state, pending_reason, session_id,
                       previous_input_tokens, previous_cached_input_tokens,
                       previous_cache_write_input_tokens,
                       previous_output_tokens,
                       previous_reasoning_output_tokens,
                       previous_total_tokens, sequence_trusted,
                       token_events, exact_samples, parse_errors,
                       skipped_oversized_lines, updated_at, completed_at,
                       quality_epoch, 1, NULL, 'legacy-unkeyed-v0'
                FROM history_backfill_files
                WHERE source_path = $previous
                  AND replay_contract_version = $current_contract;
                INSERT INTO history_backfill_issues
                SELECT source_path, byte_offset, kind, message, observed_at,
                       quality_epoch, 1
                FROM history_backfill_issues
                WHERE source_path = $previous
                  AND replay_contract_version = $current_contract;
                INSERT INTO history_token_fingerprints
                SELECT source_path, token_ordinal, input_tokens,
                       cached_input_tokens, cache_write_input_tokens,
                       output_tokens, reasoning_output_tokens, total_tokens,
                       last_input_tokens, last_cached_input_tokens,
                       last_cache_write_input_tokens, last_output_tokens,
                       last_reasoning_output_tokens, last_total_tokens,
                       context_window, quality_epoch, 1
                FROM history_token_fingerprints
                WHERE source_path = $previous
                  AND replay_contract_version = $current_contract;
                """;
            copyLegacy.Parameters.AddWithValue("$previous", previous);
            copyLegacy.Parameters.AddWithValue(
                "$current_contract",
                TelemetryRepository.CurrentHistoryReplayContract);
            await copyLegacy.ExecuteNonQueryAsync();
        }

        await repository.ReassociateHistorySourceAsync(previous, current);
        await using (var auditConnection = new SqliteConnection(
                         $"Data Source={databasePath}"))
        {
            await auditConnection.OpenAsync();
            await using var audit = auditConnection.CreateCommand();
            audit.CommandText =
                """
                SELECT
                    (SELECT COUNT(*) FROM history_backfill_files
                     WHERE source_path = $previous
                       AND replay_contract_version = 1),
                    (SELECT COUNT(*) FROM history_backfill_files
                     WHERE source_path = $current
                       AND replay_contract_version = $current_contract),
                    (SELECT COUNT(*) FROM history_backfill_issues
                     WHERE source_path = $previous
                       AND replay_contract_version = 1),
                    (SELECT COUNT(*) FROM history_backfill_issues
                     WHERE source_path = $current
                       AND replay_contract_version = $current_contract),
                    (SELECT COUNT(*) FROM history_token_fingerprints
                     WHERE source_path = $previous
                       AND replay_contract_version = 1),
                    (SELECT COUNT(*) FROM history_token_fingerprints
                     WHERE source_path = $current
                       AND replay_contract_version = $current_contract),
                    (SELECT COUNT(*) FROM source_continuity_markers
                     WHERE scope = 'history' AND source_path = $current);
                """;
            audit.Parameters.AddWithValue("$previous", previous);
            audit.Parameters.AddWithValue("$current", current);
            audit.Parameters.AddWithValue(
                "$current_contract",
                TelemetryRepository.CurrentHistoryReplayContract);
            await using var reader = await audit.ExecuteReaderAsync();
            await reader.ReadAsync();
            Expect(
                Enumerable.Range(0, 7).All(
                    index => reader.GetInt64(index) == 1),
                "Reassociation moved legacy evidence or omitted current replay state.");
        }

        var collisionPrevious = Path.Combine(
            directory,
            "collision-previous.jsonl");
        var collisionCurrent = Path.Combine(
            directory,
            "collision-current.jsonl");
        await repository.UpsertHistoryBackfillCheckpointAsync(
            Checkpoint(collisionPrevious));
        await repository.UpsertHistoryBackfillCheckpointAsync(
            Checkpoint(collisionCurrent));
        await repository.UpsertSourceContinuityMarkerAsync(
            new SourceContinuityMarker(
                "history",
                collisionPrevious,
                10,
                "previous-fingerprint",
                now));
        await repository.UpsertSourceContinuityMarkerAsync(
            new SourceContinuityMarker(
                "history",
                collisionCurrent,
                10,
                "current-fingerprint",
                now));
        var collisionFailedClosed = false;
        try
        {
            await repository.ReassociateHistorySourceAsync(
                collisionPrevious,
                collisionCurrent);
        }
        catch (InvalidOperationException)
        {
            collisionFailedClosed = true;
        }

        var checkpoints =
            await repository.GetHistoryBackfillCheckpointsAsync();
        var markers = await repository.GetSourceContinuityMarkersAsync(
            "history");
        Expect(
            collisionFailedClosed
            && checkpoints.ContainsKey(collisionPrevious)
            && checkpoints.ContainsKey(collisionCurrent)
            && markers.Any(
                marker => string.Equals(
                    marker.SourcePath,
                    collisionPrevious,
                    StringComparison.OrdinalIgnoreCase))
            && markers.Any(
                marker => string.Equals(
                    marker.SourcePath,
                    collisionCurrent,
                    StringComparison.OrdinalIgnoreCase)),
            "A reassociation collision did not leave every table and marker unchanged.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task ForkHistoryKeepsCanonicalFilenameIdentityAsync()
{
    const string canonicalId = "40000000-0000-0000-0000-000000000004";
    const string ancestorId = "90000000-0000-0000-0000-000000000009";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var source = Path.Combine(
        sessions,
        $"rollout-2026-07-26T00-00-00-{canonicalId}.jsonl");
    var databasePath = Path.Combine(directory, "spec.db");
    var timestamp = DateTimeOffset.UtcNow.AddMinutes(-50);
    var text = string.Join(
        "\n",
        SessionMeta(timestamp.AddMinutes(-1), canonicalId),
        TokenLine(timestamp, new TokenUsage(80, 10, 0, 10, 0, 100)),
        SessionMeta(timestamp.AddSeconds(1), ancestorId),
        TokenLine(timestamp.AddMinutes(1), new TokenUsage(120, 15, 0, 15, 0, 150)),
        SessionMeta(timestamp.AddMinutes(1).AddSeconds(1), ancestorId),
        TokenLine(timestamp.AddMinutes(2), new TokenUsage(136, 17, 0, 17, 0, 170)),
        string.Empty);
    await File.WriteAllTextAsync(source, text);

    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var result = await backfill.RunBatchAsync(EnabledOptions(sessions), isSystemIdle: true);

        Expect(result.Status == HistoryBackfillBatchStatus.Complete, "Fork replay did not complete.");
        Expect(result.TokenEvents == 3, "A token after copied metadata was dropped.");
        var history = await repository.GetHistoryAsync(24);
        Expect(history.Sum(point => point.TotalTokens) == 170, "Fork replay lost exact deltas.");
        var checkpoint = (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        Expect(checkpoint.SessionId == canonicalId, "Copied metadata rewrote the checkpoint identity.");
        var sessionIds = await ReadDistinctTokenSessionIdsAsync(databasePath);
        Expect(
            sessionIds.SequenceEqual([canonicalId]),
            "One source file was split across multiple session identities.");
        Expect(
            await repository.CountAsync("history_backfill_issues") == 1,
            "Conflicting copied metadata did not produce one durable diagnostic.");
        var issueMessage = await ReadIdentityConflictMessageAsync(databasePath);
        Expect(
            !issueMessage.Contains(canonicalId, StringComparison.OrdinalIgnoreCase)
            && !issueMessage.Contains(ancestorId, StringComparison.OrdinalIgnoreCase),
            "The identity diagnostic exposed a session identifier.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task MidFileResumeKeepsCanonicalFilenameIdentityAsync()
{
    const string canonicalId = "50000000-0000-0000-0000-000000000005";
    const string ancestorId = "a0000000-0000-0000-0000-00000000000a";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var source = Path.Combine(
        sessions,
        $"rollout-2026-07-26T00-00-00-{canonicalId}.jsonl");
    var databasePath = Path.Combine(directory, "spec.db");
    var timestamp = DateTimeOffset.UtcNow.AddMinutes(-60);
    var firstLine = SessionMeta(timestamp.AddMinutes(-1), canonicalId);
    var text = string.Join(
        "\n",
        firstLine,
        SessionMeta(timestamp.AddSeconds(1), ancestorId),
        TokenLine(timestamp.AddMinutes(1), new TokenUsage(120, 15, 0, 15, 0, 150)),
        TokenLine(timestamp.AddMinutes(2), new TokenUsage(144, 18, 0, 18, 0, 180)),
        string.Empty);
    await File.WriteAllTextAsync(source, text);
    var resumeOffset = Encoding.UTF8.GetByteCount(firstLine + "\n");

    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var file = new FileInfo(source);
        var seededAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await repository.UpsertHistoryBackfillCheckpointAsync(
            new HistoryBackfillCheckpoint(
                source,
                resumeOffset,
                file.Length,
                file.LastWriteTimeUtc,
                "paused",
                null,
                ancestorId,
                null,
                true,
                0,
                0,
                0,
                0,
                seededAt,
                null));
        await repository.UpsertSourceContinuityMarkerAsync(
            new SourceContinuityMarker(
                "history",
                source,
                resumeOffset,
                await SourceContinuityFingerprint.ComputeAsync(source, resumeOffset),
                seededAt));

        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var result = await backfill.RunBatchAsync(EnabledOptions(sessions), isSystemIdle: true);

        Expect(result.Status == HistoryBackfillBatchStatus.Complete, "Resumed replay did not complete.");
        Expect(result.TokenEvents == 2, "Resumed replay dropped a token after copied metadata.");
        var checkpoint = (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        Expect(checkpoint.SessionId == canonicalId, "Resume retained the stale checkpoint identity.");
        var sessionIds = await ReadDistinctTokenSessionIdsAsync(databasePath);
        Expect(
            sessionIds.SequenceEqual([canonicalId]),
            "Resume attributed tail tokens to a copied identity.");
        var history = await repository.GetHistoryAsync(24);
        Expect(history.Sum(point => point.TotalTokens) == 180, "Resumed exact totals are incorrect.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task ForkReplayDeduplicatesCopiedPrefixAcrossRestartAsync()
{
    const string parentId = "60000000-0000-0000-0000-000000000006";
    const string childId = "70000000-0000-0000-0000-000000000007";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var parentSource = Path.Combine(
        sessions,
        $"rollout-2026-07-26T00-00-00-{parentId}.jsonl");
    var childSource = Path.Combine(
        sessions,
        $"rollout-2026-07-26T00-10-00-{childId}.jsonl");
    var databasePath = Path.Combine(directory, "spec.db");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-2);
    await File.WriteAllTextAsync(
        parentSource,
        string.Join(
            "\n",
            SessionMeta(timestamp, parentId),
            TokenLine(timestamp.AddSeconds(30), new TokenUsage(40, 5, 0, 5, 0, 50)),
            TokenLine(timestamp.AddMinutes(1), new TokenUsage(80, 10, 0, 20, 0, 100)),
            TokenLine(timestamp.AddMinutes(2), new TokenUsage(120, 15, 0, 30, 0, 150)),
            TokenLine(timestamp.AddMinutes(3), new TokenUsage(160, 20, 0, 40, 0, 200)),
            TokenLine(timestamp.AddMinutes(8), new TokenUsage(184, 23, 0, 46, 0, 230)),
            string.Empty));
    var childText = new StringBuilder();
    childText.AppendLine(ForkSessionMeta(timestamp.AddMinutes(4), childId, parentId));
    childText.AppendLine(TokenLine(
        timestamp.AddMinutes(4).AddMilliseconds(1),
        new TokenUsage(80, 10, 0, 20, 0, 100)));
    childText.AppendLine(TokenLine(
        timestamp.AddMinutes(4).AddMilliseconds(2),
        new TokenUsage(120, 15, 0, 30, 0, 150)));
    childText.AppendLine(TokenLine(
        timestamp.AddMinutes(4).AddMilliseconds(3),
        new TokenUsage(160, 20, 0, 40, 0, 200)));
    for (var index = 0; index < 500; index++)
    {
        childText.Append("{\"timestamp\":\"")
            .Append(timestamp.AddMinutes(5).ToString("O"))
            .Append("\",\"type\":\"ignored\",\"payload\":{\"pad\":\"")
            .Append('x', 1800)
            .AppendLine("\"}}");
    }

    childText.AppendLine(TokenLine(
        timestamp.AddMinutes(6),
        new TokenUsage(180, 22, 0, 45, 0, 225)));
    childText.AppendLine(TokenLine(
        timestamp.AddMinutes(7),
        new TokenUsage(200, 25, 0, 50, 0, 250)));
    await File.WriteAllTextAsync(childSource, childText.ToString());
    File.SetLastWriteTimeUtc(parentSource, timestamp.AddMinutes(9).UtcDateTime);
    File.SetLastWriteTimeUtc(childSource, timestamp.AddMinutes(10).UtcDateTime);

    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var options = EnabledOptions(sessions) with
        {
            MaxFilesPerBatch = 1,
            MaxLineBytes = 64 * 1024,
            ReadChunkBytes = 320 * 1024,
            MaxBytesPerBatch = 320 * 1024
        };

        var firstBackfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var parentBatch = await firstBackfill.RunBatchAsync(options, isSystemIdle: true);
        Expect(parentBatch.FilesCompleted == 1, "Parent replay did not complete first.");
        var childHeadBatch = await firstBackfill.RunBatchAsync(options, isSystemIdle: true);
        Expect(
            childHeadBatch.Status == HistoryBackfillBatchStatus.Progress,
            "Child copied prefix did not pause at the byte budget.");
        var paused = (await repository.GetHistoryBackfillCheckpointsAsync())[childSource];
        Expect(paused.TokenEvents == 3, "Copied prefix token ordinals were not checkpointed.");
        Expect(paused.ExactSamples == 0, "Copied prefix was counted as exact before restart.");
        Expect(
            paused.PreviousTotal?.ReportedTotalTokens == 200,
            "Inherited prefix anchor was not durable.");

        var restarted = new CodexHistoryBackfill(new CodexEventParser(), repository);
        HistoryBackfillBatchResult batch = childHeadBatch;
        for (var pass = 0; pass < 10 && batch.Status != HistoryBackfillBatchStatus.Complete; pass++)
        {
            batch = await restarted.RunBatchAsync(options, isSystemIdle: true);
        }

        Expect(batch.Status == HistoryBackfillBatchStatus.Complete, "Fork replay did not resume.");
        var history = await repository.GetHistoryAsync(24);
        Expect(
            history.Sum(point => point.TotalTokens) == 280,
            "Copied ancestry was double-counted or genuine branch deltas were lost.");
        var completed = (await repository.GetHistoryBackfillCheckpointsAsync())[childSource];
        Expect(completed.ExactSamples == 2, "Only the two genuine child deltas should be exact.");
        Expect(completed.TokenEvents == 5, "Child raw token sequence was not fully audited.");
        Expect(
            await repository.CountAsync("history_token_fingerprints") == 10,
            "Raw parent/child fingerprint sequences were not complete.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task GrownForkParentIsReplayedBeforeBlockedChildAsync()
{
    const string parentId = "64000000-0000-0000-0000-000000000064";
    const string childId = "65000000-0000-0000-0000-000000000065";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var parentSource = Path.Combine(
        sessions,
        $"rollout-2026-07-26T01-00-00-{parentId}.jsonl");
    var childSource = Path.Combine(
        sessions,
        $"rollout-2026-07-26T01-10-00-{childId}.jsonl");
    var databasePath = Path.Combine(directory, "spec.db");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-3);
    var copiedOne = new TokenUsage(40, 5, 0, 5, 0, 50);
    var copiedTwo = new TokenUsage(80, 10, 0, 20, 0, 100);
    var copiedGrowth = new TokenUsage(120, 15, 0, 30, 0, 150);
    var uniqueChild = new TokenUsage(140, 18, 0, 35, 0, 175);

    await File.WriteAllTextAsync(
        parentSource,
        string.Join(
            "\n",
            SessionMeta(timestamp, parentId),
            TokenLine(timestamp.AddSeconds(1), copiedOne),
            TokenLine(timestamp.AddSeconds(2), copiedTwo),
            string.Empty));
    await File.WriteAllTextAsync(
        childSource,
        string.Join(
            "\n",
            ForkSessionMeta(timestamp.AddMinutes(1), childId, parentId),
            TokenLine(timestamp.AddMinutes(1).AddSeconds(1), copiedOne),
            TokenLine(timestamp.AddMinutes(1).AddSeconds(2), copiedTwo),
            string.Empty));
    File.SetLastWriteTimeUtc(parentSource, timestamp.AddMinutes(2).UtcDateTime);
    File.SetLastWriteTimeUtc(childSource, timestamp.AddMinutes(3).UtcDateTime);

    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var initial = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with { MaxFilesPerBatch = 8 },
            isSystemIdle: true);
        var initialStates = await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(
            initial.Status == HistoryBackfillBatchStatus.Complete
            && initialStates[childSource].ExactSamples == 0
            && initialStates[childSource].TokenEvents == 2,
            "The initial all-copied child prefix was not trusted and deduplicated.");

        await File.AppendAllTextAsync(
            childSource,
            string.Join(
                "\n",
                TokenLine(timestamp.AddMinutes(4), copiedGrowth),
                TokenLine(timestamp.AddMinutes(4).AddSeconds(1), uniqueChild),
                string.Empty));
        await File.AppendAllTextAsync(
            parentSource,
            TokenLine(timestamp.AddMinutes(5), copiedGrowth) + "\n");
        // The child is deliberately older so chronological order alone would
        // consume a one-file batch on the blocked child forever.
        File.SetLastWriteTimeUtc(childSource, timestamp.AddMinutes(6).UtcDateTime);
        File.SetLastWriteTimeUtc(parentSource, timestamp.AddMinutes(7).UtcDateTime);

        var oneFileOptions = EnabledOptions(sessions) with
        {
            MaxFilesPerBatch = 1
        };
        var parentGrowth = await backfill.RunBatchAsync(
            oneFileOptions,
            isSystemIdle: true);
        var afterParent = await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(
            parentGrowth.ExactSamplesWritten == 1
            && afterParent[parentSource].State == "complete"
            && afterParent[childSource].State == "pending",
            "The pending parent dependency was not processed before the older child.");

        var childGrowth = await backfill.RunBatchAsync(
            oneFileOptions,
            isSystemIdle: true);
        var afterChild = await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(
            childGrowth.ExactSamplesWritten == 1
            && afterChild[childSource].State == "complete"
            && afterChild[childSource].TokenEvents == 4
            && afterChild[childSource].ExactSamples == 1,
            "The child did not exclude the newly proven copied parent event and publish only its unique suffix.");
        Expect(
            (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens) == 175,
            "The parent growth or copied child event was double-counted.");

        var secondPass = await backfill.RunBatchAsync(
            oneFileOptions,
            isSystemIdle: true);
        Expect(
            secondPass.ExactSamplesWritten == 0
            && (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens) == 175,
            "A second dependency replay changed the exact ledger.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task CaseVariantHistoryDependenciesAreMergedAsync()
{
    const string parentId = "66000000-0000-0000-0000-000000000066";
    const string otherParentId = "69000000-0000-0000-0000-000000000069";
    var directory = CreateTemporaryDirectory();
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-10);
        var parentSource = Path.Combine(directory, "Parent.jsonl");
        var childSource = Path.Combine(directory, "CaseAlias.jsonl");
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = parentId,
                SourcePath = parentSource,
                StartedAt = timestamp,
                LastEventAt = timestamp,
                SessionKind = "root",
                AgentDepth = 0,
                Coverage = "canonical_metadata",
                Provenance = ProvenanceGrade.LocalExact
            });
        foreach (var (sessionId, sourcePath) in new[]
                 {
                     ("67000000-0000-0000-0000-000000000067", childSource),
                     ("68000000-0000-0000-0000-000000000068", childSource.ToUpperInvariant())
                 })
        {
            await repository.UpsertSessionAsync(
                new SessionSnapshot
                {
                    Provider = "codex",
                    SessionId = sessionId,
                    SourcePath = sourcePath,
                    ParentSessionId = parentId,
                    StartedAt = timestamp,
                    LastEventAt = timestamp,
                    SessionKind = "subagent",
                    AgentDepth = 1,
                    Coverage = "canonical_metadata",
                    Provenance = ProvenanceGrade.LocalExact
                });
        }

        var dependencies =
            await repository.GetCurrentHistorySourceDependenciesAsync();
        Expect(
            dependencies.Count == 1
            && dependencies.TryGetValue(childSource, out var resolvedParent)
            && string.Equals(
                resolvedParent,
                parentSource,
                StringComparison.OrdinalIgnoreCase),
            "Case-only source aliases produced duplicate dependency keys or lost their unique parent.");

        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = otherParentId,
                SourcePath = Path.Combine(directory, "OtherParent.jsonl"),
                StartedAt = timestamp,
                LastEventAt = timestamp,
                SessionKind = "root",
                AgentDepth = 0,
                Coverage = "canonical_metadata",
                Provenance = ProvenanceGrade.LocalExact
            });
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = "70000000-0000-0000-0000-000000000070",
                SourcePath = childSource.ToLowerInvariant(),
                ParentSessionId = otherParentId,
                StartedAt = timestamp,
                LastEventAt = timestamp,
                SessionKind = "subagent",
                AgentDepth = 1,
                Coverage = "canonical_metadata",
                Provenance = ProvenanceGrade.LocalExact
            });
        var ambiguousDependencies =
            await repository.GetCurrentHistorySourceDependenciesAsync();
        Expect(
            !ambiguousDependencies.ContainsKey(childSource),
            "Case-only aliases with different parents were not kept fail-closed.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task ForkFirstUniqueLastUsageRecoveryIsConservativeAsync()
{
    const string parentId = "61000000-0000-0000-0000-000000000061";
    const string recoveredChildId = "62000000-0000-0000-0000-000000000062";
    const string conservativeChildId = "63000000-0000-0000-0000-000000000063";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var parentSource = Path.Combine(
        sessions,
        $"rollout-2026-07-27T20-00-00-{parentId}.jsonl");
    var recoveredSource = Path.Combine(
        sessions,
        $"rollout-2026-07-27T20-10-00-{recoveredChildId}.jsonl");
    var conservativeSource = Path.Combine(
        sessions,
        $"rollout-2026-07-27T20-20-00-{conservativeChildId}.jsonl");
    var databasePath = Path.Combine(directory, "spec.db");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-6);
    var recoveredTotal = new TokenUsage(101, 12, 3, 15, 7, 138);
    var recoveredLast = new TokenUsage(11, 2, 1, 5, 2, 21);
    var conservativeTotal = new TokenUsage(202, 24, 6, 30, 14, 276);

    await File.WriteAllTextAsync(
        parentSource,
        string.Join(
            "\n",
            SessionMeta(timestamp, parentId),
            TokenLine(
                timestamp.AddSeconds(1),
                new TokenUsage(500, 50, 10, 80, 20, 660),
                new TokenUsage(50, 5, 1, 8, 2, 66)),
            string.Empty));
    await File.WriteAllTextAsync(
        recoveredSource,
        string.Join(
            "\n",
            ForkSessionMeta(
                timestamp.AddMinutes(1),
                recoveredChildId,
                parentId),
            TokenLine(
                timestamp.AddMinutes(1).AddSeconds(1),
                recoveredTotal,
                recoveredLast),
            string.Empty));
    await File.WriteAllTextAsync(
        conservativeSource,
        string.Join(
            "\n",
            ForkSessionMeta(
                timestamp.AddMinutes(2),
                conservativeChildId,
                parentId),
            TokenLineWithoutLast(
                timestamp.AddMinutes(2).AddSeconds(1),
                conservativeTotal),
            string.Empty));
    File.SetLastWriteTimeUtc(parentSource, timestamp.AddMinutes(3).UtcDateTime);
    File.SetLastWriteTimeUtc(recoveredSource, timestamp.AddMinutes(4).UtcDateTime);
    File.SetLastWriteTimeUtc(conservativeSource, timestamp.AddMinutes(5).UtcDateTime);

    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var first = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with { MaxFilesPerBatch = 8 },
            isSystemIdle: true);
        Expect(
            first.Status == HistoryBackfillBatchStatus.Complete,
            "The first-unique fork recovery fixture did not complete.");

        var recoveredRows = await ReadStoredTokenRowsAsync(
            databasePath,
            recoveredChildId);
        var conservativeRows = await ReadStoredTokenRowsAsync(
            databasePath,
            conservativeChildId);
        Expect(
            recoveredRows.Count == 1
            && !recoveredRows[0].IsBaseline
            && recoveredRows[0].TokenOrdinal == 0
            && recoveredRows[0].Delta == recoveredLast,
            "A valid first unique fork last_token_usage was not recovered exactly.");
        Expect(
            conservativeRows.Count == 1
            && conservativeRows[0].IsBaseline
            && conservativeRows[0].TokenOrdinal == 0
            && conservativeRows[0].Delta is null,
            "A first unique fork token without last_token_usage escaped fail-closed replay.");
        Expect(
            await CountHistoryIssuesAsync(
                databasePath,
                recoveredChildId,
                "fork_first_unique_last_usage_recovered") == 1,
            "The recovered first unique fork delta has no positive audit issue.");
        Expect(
            await CountHistoryIssuesAsync(
                databasePath,
                recoveredChildId,
                "fork_prefix_deduplicated") == 0,
            "First-unique last-usage recovery fabricated copied-prefix evidence.");

        var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(
            checkpoints[recoveredSource].ExactSamples == 1
            && checkpoints[recoveredSource].TokenEvents == 1
            && checkpoints[conservativeSource].ExactSamples == 0
            && checkpoints[conservativeSource].TokenEvents == 1,
            "Fork first-unique exact/baseline checkpoint accounting is wrong.");
        var tokenRowsBeforeSecond =
            await repository.CountAsync("token_samples");
        var issuesBeforeSecond =
            await repository.CountAsync("history_backfill_issues");
        var second = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with { MaxFilesPerBatch = 8 },
            isSystemIdle: true);
        Expect(
            second.Status == HistoryBackfillBatchStatus.Complete
            && second.ExactSamplesWritten == 0
            && await repository.CountAsync("token_samples")
                == tokenRowsBeforeSecond
            && await repository.CountAsync("history_backfill_issues")
                == issuesBeforeSecond,
            "A second fork replay changed recovered usage or audit evidence.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task RecoveredFirstUniqueForkSurvivesPauseResumeAndAppendAsync()
{
    const string parentId = "68000000-0000-0000-0000-000000000068";
    const string childId = "69000000-0000-0000-0000-000000000069";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var parentSource = Path.Combine(
        sessions,
        $"rollout-2026-07-27T20-30-00-{parentId}.jsonl");
    var childSource = Path.Combine(
        sessions,
        $"rollout-2026-07-27T20-40-00-{childId}.jsonl");
    var databasePath = Path.Combine(directory, "spec.db");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-5);
    var firstTotal = new TokenUsage(101, 12, 3, 15, 7, 138);
    var firstLast = new TokenUsage(11, 2, 1, 5, 2, 21);
    var appendedTotal = new TokenUsage(121, 15, 4, 21, 9, 170);
    var appendedDelta = appendedTotal.DeltaFrom(firstTotal);

    await File.WriteAllTextAsync(
        parentSource,
        string.Join(
            "\n",
            SessionMeta(timestamp, parentId),
            TokenLine(
                timestamp.AddSeconds(1),
                new TokenUsage(500, 50, 10, 80, 20, 660),
                new TokenUsage(50, 5, 1, 8, 2, 66)),
            string.Empty));
    var childText = new StringBuilder();
    childText.AppendLine(ForkSessionMeta(
        timestamp.AddMinutes(1),
        childId,
        parentId));
    childText.AppendLine(TokenLine(
        timestamp.AddMinutes(1).AddSeconds(1),
        firstTotal,
        firstLast));
    for (var index = 0; index < 10; index++)
    {
        childText.AppendLine(IgnoredLine(
            timestamp.AddMinutes(1).AddSeconds(2 + index),
            'p',
            50_000));
    }

    await File.WriteAllTextAsync(childSource, childText.ToString());
    File.SetLastWriteTimeUtc(parentSource, timestamp.AddMinutes(2).UtcDateTime);
    File.SetLastWriteTimeUtc(childSource, timestamp.AddMinutes(3).UtcDateTime);

    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var options = EnabledOptions(sessions) with
        {
            MaxFilesPerBatch = 1,
            MaxLineBytes = 64 * 1024,
            ReadChunkBytes = 320 * 1024,
            MaxBytesPerBatch = 320 * 1024
        };
        var firstBackfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var parentBatch = await firstBackfill.RunBatchAsync(
            options,
            isSystemIdle: true);
        Expect(
            parentBatch.FilesCompleted == 1,
            "The parent fixture did not complete before the fork child.");

        var pausedBatch = await firstBackfill.RunBatchAsync(
            options,
            isSystemIdle: true);
        Expect(
            pausedBatch.Status == HistoryBackfillBatchStatus.Progress,
            "The recovered first-unique fixture did not pause at its byte budget.");
        var paused = (await repository.GetHistoryBackfillCheckpointsAsync())[childSource];
        Expect(
            paused.State == "paused"
            && paused.TokenEvents == 1
            && paused.ExactSamples == 1
            && paused.ByteOffset > 0
            && paused.ByteOffset < new FileInfo(childSource).Length,
            "The pause did not durably retain the recovered first unique exact sample.");

        var restarted = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        HistoryBackfillBatchResult resumedBatch = pausedBatch;
        for (var pass = 0;
             pass < 4
             && resumedBatch.Status != HistoryBackfillBatchStatus.Complete;
             pass++)
        {
            resumedBatch = await restarted.RunBatchAsync(
                options,
                isSystemIdle: true);
        }

        Expect(
            resumedBatch.Status == HistoryBackfillBatchStatus.Complete,
            "A paused recovered first unique fork was rejected during resume.");
        Expect(
            await CountHistoryIssuesAsync(
                databasePath,
                childId,
                "fork_child_alignment_state_untrusted") == 0,
            "Resume incorrectly rejected the durable recovered exact-sample state.");
        var resumedRows = await ReadStoredTokenRowsAsync(databasePath, childId);
        Expect(
            resumedRows.Count == 1
            && !resumedRows[0].IsBaseline
            && resumedRows[0].Delta == firstLast,
            "Resume changed the recovered first unique fork delta.");

        await File.AppendAllTextAsync(
            childSource,
            TokenLine(
                timestamp.AddMinutes(4),
                appendedTotal,
                appendedDelta)
            + Environment.NewLine);
        var appendedBatch = await restarted.RunBatchAsync(
            options,
            isSystemIdle: true);
        Expect(
            appendedBatch.Status == HistoryBackfillBatchStatus.Complete
            && appendedBatch.ExactSamplesWritten == 1,
            "The resumed fork did not accept a later appended exact token.");
        var appendedRows = await ReadStoredTokenRowsAsync(databasePath, childId);
        Expect(
            appendedRows.Count == 2
            && appendedRows.All(static row => !row.IsBaseline)
            && appendedRows[0].TokenOrdinal == 0
            && appendedRows[0].Delta == firstLast
            && appendedRows[1].TokenOrdinal == 1
            && appendedRows[1].Delta == appendedDelta,
            "Append replay changed ordinals or exact deltas after the paused fork.");

        var parentAppended = new TokenUsage(550, 55, 11, 88, 22, 726);
        var secondAppendedTotal =
            new TokenUsage(141, 18, 5, 27, 11, 202);
        var secondAppendedDelta =
            secondAppendedTotal.DeltaFrom(appendedTotal);
        await File.AppendAllTextAsync(
            parentSource,
            TokenLine(timestamp.AddMinutes(5), parentAppended)
            + Environment.NewLine);
        await File.AppendAllTextAsync(
            childSource,
            TokenLine(
                timestamp.AddMinutes(6),
                secondAppendedTotal,
                secondAppendedDelta)
            + Environment.NewLine);
        File.SetLastWriteTimeUtc(
            childSource,
            DateTime.UtcNow.Subtract(TimeSpan.FromMinutes(1)));
        File.SetLastWriteTimeUtc(parentSource, DateTime.UtcNow);
        var staleParentOptions = options with
        {
            MinimumFileAge = TimeSpan.FromSeconds(30)
        };
        var crossedBoundaryAppend = await restarted.RunBatchAsync(
            staleParentOptions,
            isSystemIdle: true);
        var crossedBoundaryRows = await ReadStoredTokenRowsAsync(
            databasePath,
            childId);
        Expect(
            crossedBoundaryAppend.ExactSamplesWritten == 1
            && crossedBoundaryRows.Count == 3
            && crossedBoundaryRows[2].TokenOrdinal == 2
            && crossedBoundaryRows[2].Delta == secondAppendedDelta,
            "A proven child-local fork append waited for an unrelated live parent append.");

        var tokenRowsBeforeSecond =
            await repository.CountAsync("token_samples");
        var fingerprintsBeforeSecond =
            await repository.CountAsync("history_token_fingerprints");
        var issuesBeforeSecond =
            await repository.CountAsync("history_backfill_issues");
        var secondReplay = await restarted.RunBatchAsync(
            staleParentOptions,
            isSystemIdle: true);
        Expect(
            secondReplay.Status is (
                HistoryBackfillBatchStatus.Complete
                or HistoryBackfillBatchStatus.NoEligibleFiles)
            && secondReplay.ExactSamplesWritten == 0
            && await repository.CountAsync("token_samples")
                == tokenRowsBeforeSecond
            && await repository.CountAsync("history_token_fingerprints")
                == fingerprintsBeforeSecond
            && await repository.CountAsync("history_backfill_issues")
                == issuesBeforeSecond,
            "A second replay changed paused/resumed/appended fork evidence.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task MetadataCanonicalFirstUniqueForkSurvivesPauseAsync()
{
    const string parentId = "6a000000-0000-0000-0000-00000000006a";
    const string childId = "6b000000-0000-0000-0000-00000000006b";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var parentSource = Path.Combine(
        sessions,
        $"rollout-2026-07-27T20-50-00-{parentId}.jsonl");
    var childSource = Path.Combine(sessions, "custom-fork-child.jsonl");
    var databasePath = Path.Combine(directory, "spec.db");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-4);
    var childTotal = new TokenUsage(111, 14, 4, 17, 8, 154);
    var childLast = new TokenUsage(13, 3, 1, 6, 2, 25);

    await File.WriteAllTextAsync(
        parentSource,
        string.Join(
            "\n",
            SessionMeta(timestamp, parentId),
            TokenLine(
                timestamp.AddSeconds(1),
                new TokenUsage(500, 50, 10, 80, 20, 660),
                new TokenUsage(50, 5, 1, 8, 2, 66)),
            string.Empty));
    var childText = new StringBuilder();
    childText.AppendLine(ForkSessionMeta(
        timestamp.AddMinutes(1),
        childId,
        parentId));
    childText.AppendLine(TokenLine(
        timestamp.AddMinutes(1).AddSeconds(1),
        childTotal,
        childLast));
    for (var index = 0; index < 10; index++)
    {
        childText.AppendLine(IgnoredLine(
            timestamp.AddMinutes(1).AddSeconds(2 + index),
            'm',
            50_000));
    }

    await File.WriteAllTextAsync(childSource, childText.ToString());
    File.SetLastWriteTimeUtc(parentSource, timestamp.AddMinutes(2).UtcDateTime);
    File.SetLastWriteTimeUtc(childSource, timestamp.AddMinutes(3).UtcDateTime);

    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var options = EnabledOptions(sessions) with
        {
            MaxFilesPerBatch = 1,
            MaxLineBytes = 64 * 1024,
            ReadChunkBytes = 320 * 1024,
            MaxBytesPerBatch = 320 * 1024
        };
        var firstBackfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var parentBatch = await firstBackfill.RunBatchAsync(
            options,
            isSystemIdle: true);
        Expect(
            parentBatch.FilesCompleted == 1,
            "The canonical parent did not complete before its nonstandard child.");

        var pausedBatch = await firstBackfill.RunBatchAsync(
            options,
            isSystemIdle: true);
        var paused = (await repository.GetHistoryBackfillCheckpointsAsync())[childSource];
        Expect(
            pausedBatch.Status == HistoryBackfillBatchStatus.Progress
            && paused.State == "paused"
            && paused.SessionId == childId
            && paused.TokenEvents == 1
            && paused.ExactSamples == 1,
            "Canonical session_meta did not durably recover the nonstandard child's first exact token.");

        var restarted = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        HistoryBackfillBatchResult resumedBatch = pausedBatch;
        for (var pass = 0;
             pass < 4
             && resumedBatch.Status != HistoryBackfillBatchStatus.Complete;
             pass++)
        {
            resumedBatch = await restarted.RunBatchAsync(
                options,
                isSystemIdle: true);
        }

        Expect(
            resumedBatch.Status == HistoryBackfillBatchStatus.Complete,
            "Checkpoint resume rejected a canonical session_meta solely because its filename was nonstandard.");
        Expect(
            await CountHistoryIssuesAsync(
                databasePath,
                childId,
                "fork_child_alignment_state_untrusted") == 0,
            "The nonstandard filename caused a false fork alignment rejection.");
        var rows = await ReadStoredTokenRowsAsync(databasePath, childId);
        Expect(
            rows.Count == 1
            && rows[0].TokenOrdinal == 0
            && !rows[0].IsBaseline
            && rows[0].Delta == childLast,
            "Pause/resume changed the metadata-canonical first unique delta.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task CounterResetLastUsageRecoveryIsConservativeAsync()
{
    const string sessionId = "64000000-0000-0000-0000-000000000064";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var source = Path.Combine(
        sessions,
        $"rollout-2026-07-27T21-00-00-{sessionId}.jsonl");
    var databasePath = Path.Combine(directory, "spec.db");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-5);
    var firstTotal = new TokenUsage(100, 20, 4, 30, 5, 159);
    var secondTotal = new TokenUsage(140, 30, 6, 50, 9, 235);
    var validResetTotal = new TokenUsage(30, 8, 2, 12, 3, 55);
    var validResetLast = new TokenUsage(7, 2, 1, 4, 1, 15);
    var invalidResetTotal = new TokenUsage(20, 4, 1, 8, 2, 35);
    var invalidResetLast = new TokenUsage(21, 2, 1, 4, 1, 15);
    await File.WriteAllTextAsync(
        source,
        string.Join(
            "\n",
            SessionMeta(timestamp, sessionId),
            TokenLine(timestamp.AddSeconds(1), firstTotal),
            TokenLine(
                timestamp.AddSeconds(2),
                secondTotal,
                new TokenUsage(40, 10, 2, 20, 4, 76)),
            TokenLine(
                timestamp.AddSeconds(3),
                validResetTotal,
                validResetLast),
            TokenLine(
                timestamp.AddSeconds(4),
                invalidResetTotal,
                invalidResetLast),
            string.Empty));

    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var first = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        Expect(
            first.Status == HistoryBackfillBatchStatus.Complete,
            "The counter-reset recovery fixture did not complete.");

        var rows = await ReadStoredTokenRowsAsync(databasePath, sessionId);
        Expect(
            rows.Count == 4
            && !rows[2].IsBaseline
            && rows[2].Delta == validResetLast,
            "A valid reset last_token_usage was not recovered as the exact delta.");
        Expect(
            rows[3].IsBaseline && rows[3].Delta is null,
            "A reset last_token_usage larger than total escaped fail-closed replay.");
        Expect(
            await CountHistoryIssuesAsync(
                databasePath,
                sessionId,
                "counter_reset_last_usage_recovered") == 1
            && await CountHistoryIssuesAsync(
                databasePath,
                sessionId,
                "counter_reset") == 1,
            "Counter reset recovery/fallback audit issues are not one-to-one.");
        var checkpoint =
            (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        Expect(
            checkpoint.TokenEvents == 4
            && checkpoint.ExactSamples == 3
            && checkpoint.ParseErrors == 1,
            "Counter reset recovery changed token, exact, or fallback error counts.");

        var rowsBeforeSecond =
            await repository.CountAsync("token_samples");
        var second = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        Expect(
            second.Status == HistoryBackfillBatchStatus.Complete
            && second.ExactSamplesWritten == 0
            && await repository.CountAsync("token_samples")
                == rowsBeforeSecond,
            "A second counter-reset replay changed exact usage.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task HistoryZeroDeltaSkipsSampleAndAdvancesCheckpointAsync()
{
    const string sessionId = "64000000-0000-0000-0000-000000000065";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var source = Path.Combine(
        sessions,
        $"rollout-2026-07-27T21-30-00-{sessionId}.jsonl");
    var databasePath = Path.Combine(directory, "spec.db");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-5);
    var firstTotal = new TokenUsage(80, 10, 2, 20, 4, 116);
    var finalTotal = new TokenUsage(100, 15, 3, 28, 6, 146);
    await File.WriteAllTextAsync(
        source,
        string.Join(
            "\n",
            SessionMeta(timestamp, sessionId),
            TokenLine(timestamp.AddSeconds(1), firstTotal),
            TokenLine(timestamp.AddSeconds(2), firstTotal, TokenUsage.Empty),
            TokenLine(
                timestamp.AddSeconds(3),
                finalTotal,
                new TokenUsage(20, 5, 1, 8, 2, 30)),
            string.Empty));

    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var first = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        var rows = await ReadStoredTokenRowsAsync(databasePath, sessionId);
        var report = await repository.GetUsageReportAsync(
            new UsageReportQuery(
                timestamp.AddMinutes(-1),
                timestamp.AddMinutes(1),
                Period: "total"));
        var checkpoint =
            (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        Expect(
            first.Status == HistoryBackfillBatchStatus.Complete
            && rows.Count == 2
            && rows.Select(static row => row.TokenOrdinal).SequenceEqual(new long?[] { 0, 2 })
            && report.Totals.TotalTokens == 146
            && report.Totals.SampleCount == 2,
            "A zero history delta wrote a row or changed exact report accounting.");
        Expect(
            checkpoint.TokenEvents == 3
            && checkpoint.ExactSamples == 3
            && checkpoint.NextTokenOrdinal == 3
            && checkpoint.PreviousTotal == finalTotal,
            "Skipping a zero history delta lost token ordinal, checkpoint, or cumulative anchor progress.");

        var second = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        Expect(
            second.Status == HistoryBackfillBatchStatus.Complete
            && second.ExactSamplesWritten == 0
            && await repository.CountAsync("token_samples") == 2,
            "A repeated zero-delta history replay changed stored accounting.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task NullTokenInfoIsSkippedAsQuotaOnlyAsync()
{
    const string sessionId = "65000000-0000-0000-0000-000000000065";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var source = Path.Combine(
        sessions,
        $"rollout-2026-07-27T22-00-00-{sessionId}.jsonl");
    var databasePath = Path.Combine(directory, "spec.db");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-4);
    var firstTotal = new TokenUsage(100, 20, 4, 30, 5, 159);
    var secondTotal = new TokenUsage(120, 24, 6, 40, 7, 197);
    var secondLast = new TokenUsage(20, 4, 2, 10, 2, 38);
    await File.WriteAllTextAsync(
        source,
        string.Join(
            "\n",
            SessionMeta(timestamp, sessionId),
            TokenLine(timestamp.AddSeconds(1), firstTotal),
            NullTokenInfoLine(timestamp.AddSeconds(2)),
            TokenLine(timestamp.AddSeconds(3), secondTotal, secondLast),
            string.Empty));

    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var first = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        Expect(
            first.Status == HistoryBackfillBatchStatus.Complete
            && first.TokenEvents == 2
            && first.ParseErrors == 0,
            "An info=null quota-only row was counted as a token event or parse error.");
        var rows = await ReadStoredTokenRowsAsync(databasePath, sessionId);
        Expect(
            rows.Count == 2
            && rows[0].TokenOrdinal == 0
            && rows[1].TokenOrdinal == 1
            && rows[1].Delta == secondLast,
            "The quota-only row consumed an ordinal or broke the exact delta chain.");
        var checkpoint =
            (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        Expect(
            checkpoint.TokenEvents == 2
            && checkpoint.ExactSamples == 2
            && checkpoint.ParseErrors == 0,
            "The quota-only row contaminated the durable history checkpoint.");
        Expect(
            await repository.CountAsync("history_token_fingerprints") == 2
            && await repository.CountAsync("history_backfill_issues") == 0,
            "The quota-only row created token fingerprint or issue evidence.");

        var second = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        Expect(
            second.Status == HistoryBackfillBatchStatus.Complete
            && second.ExactSamplesWritten == 0
            && await repository.CountAsync("token_samples") == 2,
            "A second quota-only replay changed token usage.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task IndependentCreateThreadProofIsRevalidatedAsync()
{
    const string validParentId =
        "66000000-0000-0000-0000-000000000066";
    const string validChildId =
        "67000000-0000-0000-0000-000000000067";
    const string forgedParentId =
        "68000000-0000-0000-0000-000000000068";
    const string forgedChildId =
        "69000000-0000-0000-0000-000000000069";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var databasePath = Path.Combine(directory, "spec.db");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-3);

    try
    {
        var validProof =
            await WriteIndependentCreateThreadProofFixtureAsync(
                sessions,
                "2026-07-27T22-10-00",
                validParentId,
                validChildId,
                timestamp,
                sourceManifestIndex: 0);
        var forgedBase =
            await WriteIndependentCreateThreadProofFixtureAsync(
                sessions,
                "2026-07-27T22-20-00",
                forgedParentId,
                forgedChildId,
                timestamp.AddMinutes(10),
                sourceManifestIndex: 2);
        var forgedProof = forgedBase with
        {
            ChildContinuityFingerprint = "v2:forged"
        };

        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var result = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with
            {
                MaxFilesPerBatch = 8,
                ProvenIndependentCreateThreads =
                    new Dictionary<string, HistoryIndependentRootProof>(
                        StringComparer.OrdinalIgnoreCase)
                    {
                        [validChildId] = validProof,
                        [forgedChildId] = forgedProof
                    }
            },
            isSystemIdle: true);

        var validRows = await ReadStoredTokenRowsAsync(
            databasePath,
            validChildId);
        var forgedRows = await ReadStoredTokenRowsAsync(
            databasePath,
            forgedChildId);
        Expect(
            result.Status == HistoryBackfillBatchStatus.NoEligibleFiles
            && backfill.SourceInventory?.DeferredForks.Any(
                fork => fork.SourcePath == forgedProof.ChildSourcePath) == true,
            "A forged proof must remain explicitly deferred, not runnable or complete.");
        Expect(
            validRows.Count == 1
            && !validRows[0].IsBaseline
            && validRows[0].TokenOrdinal == 0
            && validRows[0].Delta?.ReportedTotalTokens == 30,
            "A scanner-derived sealed proof did not unlock exact zero-boundary replay.");
        Expect(
            forgedRows.Count == 0,
            "A forged sealed-source fingerprint unlocked exact subagent replay.");
        Expect(
            await CountHistoryIssuesForSourceAsync(
                databasePath,
                validProof.ChildSourcePath,
                "independent_create_thread_provenance") == 1
            && await CountHistoryIssuesForSourceAsync(
                databasePath,
                validProof.ChildSourcePath,
                "fork_ancestry_ambiguous") == 0,
            "A valid independent-thread proof lacks its positive audit evidence.");
        Expect(
            await CountHistoryIssuesForSourceAsync(
                databasePath,
                forgedProof.ChildSourcePath,
                "independent_create_thread_proof_invalid") == 1
            && await CountHistoryIssuesForSourceAsync(
                databasePath,
                forgedProof.ChildSourcePath,
                "fork_ancestry_ambiguous") == 1,
            "A forged proof did not fail closed with durable diagnostics.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task IndependentCreateThreadProofSpansHistoryRootsAsync()
{
    const string activeParentId =
        "71000000-0000-0000-0000-000000000071";
    const string archiveChildId =
        "72000000-0000-0000-0000-000000000072";
    const string archiveParentId =
        "73000000-0000-0000-0000-000000000073";
    const string activeChildId =
        "74000000-0000-0000-0000-000000000074";
    var directory = CreateTemporaryDirectory();
    var active = Path.Combine(directory, "sessions");
    var archive = Path.Combine(directory, "archived_sessions");
    Directory.CreateDirectory(active);
    Directory.CreateDirectory(archive);
    var databasePath = Path.Combine(directory, "spec.db");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-4);

    try
    {
        var activeParentProof =
            await WriteIndependentCreateThreadProofFixtureAsync(
                active,
                "2026-07-27T21-10-00",
                activeParentId,
                archiveChildId,
                timestamp,
                sourceManifestIndex: 0,
                childSessionsRoot: archive);
        var archiveParentProof =
            await WriteIndependentCreateThreadProofFixtureAsync(
                archive,
                "2026-07-27T21-20-00",
                archiveParentId,
                activeChildId,
                timestamp.AddMinutes(10),
                sourceManifestIndex: 2,
                childSessionsRoot: active);

        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var options = EnabledOptions(active) with
        {
            AdditionalSessionsRoots = new[] { archive },
            MaxFilesPerBatch = 8,
            ProvenIndependentCreateThreads =
                new Dictionary<string, HistoryIndependentRootProof>(
                    StringComparer.OrdinalIgnoreCase)
                {
                    [archiveChildId] = activeParentProof,
                    [activeChildId] = archiveParentProof
                }
        };
        var first = await backfill.RunBatchAsync(
            options,
            isSystemIdle: true);
        var archivedChildRows = await ReadStoredTokenRowsAsync(
            databasePath,
            archiveChildId);
        var activeChildRows = await ReadStoredTokenRowsAsync(
            databasePath,
            activeChildId);
        Expect(
            first.Status == HistoryBackfillBatchStatus.Complete
            && archivedChildRows is
            [
            {
                TokenOrdinal: 0,
                IsBaseline: false
            }
            ]
            && activeChildRows is
            [
                {
                    TokenOrdinal: 0,
                    IsBaseline: false
                }
            ]
            && archivedChildRows[0].Delta?.ReportedTotalTokens == 30
            && activeChildRows[0].Delta?.ReportedTotalTokens == 30,
            "A valid proof spanning active/archive roots did not unlock only the child unique token.");
        var rowsAfterFirst = await repository.CountAsync("token_samples");
        var second = await backfill.RunBatchAsync(
            options,
            isSystemIdle: true);
        Expect(
            second.Status == HistoryBackfillBatchStatus.Complete
            && second.ExactSamplesWritten == 0
            && await repository.CountAsync("token_samples") == rowsAfterFirst,
            "A second cross-root proof replay duplicated canonical token events.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task TargetedNoHistoryRootReplayIsAtomicAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        var sessions = Path.Combine(root, "sessions");
        Directory.CreateDirectory(sessions);
        const string sessionId = "41000000-0000-0000-0000-000000000001";
        var source = Path.Combine(sessions, $"rollout-{sessionId}.jsonl");
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-10);
        await File.WriteAllLinesAsync(source, new[]
        {
            SessionMeta(timestamp, sessionId),
            TokenLine(timestamp.AddSeconds(1), Usage(100)),
            TokenLine(timestamp.AddSeconds(2), Usage(150))
        });

        var repository = new TelemetryRepository(Path.Combine(root, "spec.db"));
        await repository.InitializeAsync();
        await SeedTargetedRootCandidateAsync(repository, source, sessionId, timestamp);
        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        Expect(
            CodexHistoryBackfill.IsWithinTargetedSourceByteBudget(512L * 1024 * 1024)
            && !CodexHistoryBackfill.IsWithinTargetedSourceByteBudget(
                512L * 1024 * 1024 + 1),
            "The targeted sealed-source byte budget boundary changed.");
        Expect(
            CodexHistoryBackfill.IsWithinTargetedTokenEventBudget(100_000)
            && !CodexHistoryBackfill.IsWithinTargetedTokenEventBudget(100_001),
            "The targeted token-event budget boundary changed.");
        await using (var lease = new FileStream(
                         source, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var writeBlocked = false;
            try
            {
                await using var writer = new FileStream(
                    source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            }
            catch (IOException)
            {
                writeBlocked = true;
            }
            Expect(writeBlocked, "The targeted source lease did not exclude writers.");
        }
        await using (var writer = new FileStream(
                         source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            Expect(writer.CanWrite, "The targeted source remained locked after its lease ended.");
        }
        var outside = await backfill.RepairNoHistoryParentlessRootAsync(
            source,
            new[] { Path.Combine(root, "different-root") },
            TimeSpan.FromMinutes(2));
        Expect(!outside.Applied && outside.Reason == "source_outside_allowed_roots",
            "A targeted source outside the caller-authorized roots was admitted.");
        var staleCandidate = await repository.GetHistoryByteZeroRootCandidateAsync(source);
        Expect(staleCandidate is not null, "The transaction-race fixture was not eligible.");
        await using (var raceConnection = new SqliteConnection($"Data Source={Path.Combine(root, "spec.db")}"))
        {
            await raceConnection.OpenAsync();
            await using var race = raceConnection.CreateCommand();
            race.CommandText = "UPDATE source_lifecycle SET state = 'unknown' WHERE source_path = $source;";
            race.Parameters.AddWithValue("$source", source);
            await race.ExecuteNonQueryAsync();
        }
        var raceRejected = false;
        try
        {
            await repository.PublishHistoryChunkAsync(
                Array.Empty<TokenSampleBatchItem>(),
                Array.Empty<HistoryTokenFingerprint>(),
                null,
                new HistoryBackfillCheckpoint(
                    source, 0, staleCandidate!.SealedLength, staleCandidate.LastWriteAt,
                    "pending", null, sessionId, null, false, 0, 0, 0, 0,
                    DateTimeOffset.UtcNow, null),
                null,
                staleCandidate);
        }
        catch (HistoryCandidateChangedException)
        {
            raceRejected = true;
        }
        Expect(raceRejected, "A DB candidate change before publication was not rejected.");
        await repository.UpsertSessionAsync(new SessionSnapshot
        {
            Provider = "codex",
            SessionId = sessionId,
            SourcePath = source,
            StartedAt = timestamp,
            LastEventAt = timestamp,
            SessionKind = "root",
            AgentDepth = 0,
            Coverage = "canonical_metadata",
            Provenance = ProvenanceGrade.LocalExact
        });
        HistoryTargetedRootRepairResult first;
        await using (var retainedWriter = new FileStream(
                         source,
                         FileMode.Open,
                         FileAccess.Write,
                         FileShare.ReadWrite))
        {
            first = await backfill.RepairNoHistoryParentlessRootAsync(
                source, new[] { root }, TimeSpan.FromMinutes(2));
        }
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(root, "spec.db")}"))
        {
            await connection.OpenAsync();
            await using var resetHistory = connection.CreateCommand();
            resetHistory.CommandText =
                "DELETE FROM history_backfill_files; "
                + "DELETE FROM history_token_fingerprints; "
                + "DELETE FROM source_continuity_markers WHERE scope = 'history';";
            await resetHistory.ExecuteNonQueryAsync();
        }
        var existingExact = await backfill.RepairNoHistoryParentlessRootAsync(
            source, new[] { root }, TimeSpan.FromMinutes(2));
        var second = await backfill.RepairNoHistoryParentlessRootAsync(
            source, new[] { root }, TimeSpan.FromMinutes(2));
        var checkpoint = (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        Expect(
            existingExact.Applied && existingExact.ExactSamplesChanged == 0,
            "Existing identical exact coverage was counted again.");
        Expect(
            first.Applied && first.TokenEvents == 2 && first.ExactSamplesChanged == 2,
            "The eligible no-history root was not replayed from byte zero.");
        Expect(
            !second.Applied && second.Reason == "not_eligible"
            && second.ExactSamplesChanged == 0,
            "The completed targeted replay was not idempotent.");
        Expect(
            checkpoint.State == "complete"
            && checkpoint.ByteOffset == new FileInfo(source).Length
            && checkpoint.TokenEvents == 2
            && checkpoint.ExactSamples == 2,
            "The targeted replay did not publish its trusted EOF checkpoint.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task SeedTargetedRootCandidateAsync(
    TelemetryRepository repository,
    string source,
    string sessionId,
    DateTimeOffset startedAt,
    bool useLegacyMarker = false,
    bool useDeferredCollectorState = false,
    bool useLegacyNullRootDepth = false)
{
    File.SetLastWriteTimeUtc(source, startedAt.UtcDateTime);
    var file = new FileInfo(source);
    file.Refresh();
    await repository.UpsertSessionAsync(
        new SessionSnapshot
        {
            Provider = "codex",
            SessionId = sessionId,
            SourcePath = source,
            StartedAt = startedAt,
            LastEventAt = startedAt,
            SessionKind = "root",
            AgentDepth = useLegacyNullRootDepth ? null : 0,
            Coverage = "canonical_metadata",
            Provenance = ProvenanceGrade.LocalExact
        });
    await repository.UpsertCheckpointAsync(
        new CollectorCheckpoint(
            source,
            file.Length,
            file.Length,
            file.LastWriteTimeUtc,
            useDeferredCollectorState
                ? "startup_cold_replay_deferred"
                : null,
            DateTimeOffset.UtcNow));
    var fingerprint = useLegacyMarker
        ? await SourceContinuityFingerprint.ComputeLegacyVersion1ForCompatibilityAsync(
            source,
            file.Length,
            CancellationToken.None)
        : await SourceContinuityFingerprint.ComputeAsync(
            source,
            file.Length,
            CancellationToken.None);
    await repository.UpsertSourceContinuityMarkerAsync(
        new SourceContinuityMarker(
            "collector",
            source,
            file.Length,
            fingerprint,
            DateTimeOffset.UtcNow));
}

static async Task TargetedNoHistoryRootReplaysLegacyLargeSourceAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        const string sessionId = "41500000-0000-0000-0000-000000000001";
        var source = Path.Combine(root, $"rollout-{sessionId}.jsonl");
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-10);
        var filler = JsonSerializer.Serialize(
            new { type = "compacted", payload = new string('x', 1024 * 1024) });
        await using (var writer = new StreamWriter(source, append: false))
        {
            await writer.WriteLineAsync(SessionMeta(timestamp, sessionId));
            for (var index = 0; index < 70; index++)
            {
                await writer.WriteLineAsync(filler);
            }

            await writer.WriteLineAsync(
                TokenLine(timestamp.AddSeconds(1), Usage(250)));
        }

        var file = new FileInfo(source);
        Expect(
            file.Length > 64L * 1024 * 1024
            && file.Length < 512L * 1024 * 1024,
            "The legacy large-root fixture did not cross the old 64 MiB limit.");
        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        await SeedTargetedRootCandidateAsync(
            repository,
            source,
            sessionId,
            timestamp,
            useLegacyMarker: true,
            useDeferredCollectorState: true,
            useLegacyNullRootDepth: true);

        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var result = await backfill.RunBatchAsync(
            EnabledOptions(root) with
            {
                MaxFilesPerBatch = 1,
                MaxBytesPerBatch = 128 * 1024 * 1024,
                MinimumFileAge = TimeSpan.Zero
            },
            isSystemIdle: true);
        var checkpoint =
            (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        var historyMarker = await repository.GetSourceContinuityMarkerAsync(
            "history",
            source);
        Expect(
            result.FilesTouched == 1
            && result.FilesCompleted == 1
            && result.TokenEvents == 1
            && result.ExactSamplesWritten == 1
            && await CountExactRowsAsync(databasePath, sessionId) == 1,
            "A deferred root with legacy collector evidence did not replay byte zero exactly once.");
        Expect(
            checkpoint.State == "complete"
            && checkpoint.ByteOffset == file.Length
            && checkpoint.TokenEvents == 1
            && checkpoint.ExactSamples == 1
            && historyMarker is not null
            && SourceContinuityFingerprint.IsVersion2(historyMarker.Fingerprint),
            "The large replay did not publish a trusted v2 history boundary.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task TargetedNoHistoryRootRejectsUnsafeSourcesAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "spec.db"));
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-10);

        async Task<HistoryTargetedRootRepairResult> RunCaseAsync(
            string sessionId,
            string content)
        {
            var source = Path.Combine(root, $"rollout-{sessionId}.jsonl");
            await File.WriteAllTextAsync(source, content);
            await SeedTargetedRootCandidateAsync(repository, source, sessionId, timestamp);
            return await backfill.RepairNoHistoryParentlessRootAsync(
                source, new[] { root }, TimeSpan.FromMinutes(2));
        }

        var identityId = "42000000-0000-0000-0000-000000000001";
        var identity = await RunCaseAsync(
            identityId,
            SessionMeta(timestamp, "42000000-0000-0000-0000-000000000099") + "\n"
            + TokenLine(timestamp.AddSeconds(1), Usage(10)) + "\n");
        Expect(!identity.Applied && identity.Reason == "canonical_identity_mismatch",
            "A mismatched canonical identity was admitted.");

        var forkId = "42000000-0000-0000-0000-000000000002";
        var fork = await RunCaseAsync(
            forkId,
            ForkSessionMeta(
                timestamp,
                forkId,
                "42000000-0000-0000-0000-000000000098") + "\n"
            + TokenLine(timestamp.AddSeconds(1), Usage(10)) + "\n");
        Expect(!fork.Applied && fork.Reason == "fork_or_ambiguous_identity",
            "A fork-shaped root candidate was admitted.");

        var tailId = "42000000-0000-0000-0000-000000000003";
        var tail = await RunCaseAsync(
            tailId,
            SessionMeta(timestamp, tailId) + "\n{\"type\":\"event_msg\"");
        Expect(!tail.Applied && tail.Reason == "source_not_complete_jsonl",
            "An incomplete JSONL tail was admitted.");

        var largeId = "42000000-0000-0000-0000-000000000004";
        var large = await RunCaseAsync(
            largeId,
            SessionMeta(timestamp, largeId) + "\n"
            + new string('x', 16 * 1024 * 1024 + 1) + "\n");
        Expect(!large.Applied && large.Reason == "oversized_token_capable_line",
            $"A long unclassifiable line must fail closed as potentially token-bearing: {large.Reason}.");

        var realDirectory = Path.Combine(root, "real-source");
        var linkedDirectory = Path.Combine(root, "linked-source");
        Directory.CreateDirectory(realDirectory);
        try
        {
            Directory.CreateSymbolicLink(linkedDirectory, realDirectory);
            var linkedId = "42000000-0000-0000-0000-000000000005";
            var linkedSource = Path.Combine(linkedDirectory, $"rollout-{linkedId}.jsonl");
            await File.WriteAllTextAsync(
                linkedSource,
                SessionMeta(timestamp, linkedId) + "\n"
                + TokenLine(timestamp.AddSeconds(1), Usage(10)) + "\n");
            var linked = await backfill.RepairNoHistoryParentlessRootAsync(
                linkedSource,
                new[] { root },
                TimeSpan.FromMinutes(2));
            Expect(!linked.Applied && linked.Reason == "source_outside_allowed_roots",
                "A source beneath a reparse-point component was admitted.");
        }
        catch (Exception exception) when (
            exception is UnauthorizedAccessException
                or IOException
                or PlatformNotSupportedException)
        {
            Console.WriteLine("SKIP reparse-point fixture unavailable on this platform");
        }

        Expect((await repository.GetHistoryBackfillCheckpointsAsync()).Count == 0,
            "A rejected targeted source published a history checkpoint.");
        Expect(await repository.CountAsync("token_samples") == 0,
            "A rejected targeted source published exact token evidence.");

        var nonTokenId = "42000000-0000-0000-0000-000000000006";
        var oversizedMessage = JsonSerializer.Serialize(new
        {
            timestamp = timestamp.AddSeconds(2).ToString("O"),
            type = "event_msg",
            payload = new { type = "user_message", message = new string('x', 16 * 1024 * 1024 + 1) }
        });
        var nonToken = await RunCaseAsync(
            nonTokenId,
            SessionMeta(timestamp, nonTokenId) + "\n"
            + TokenLine(timestamp.AddSeconds(1), Usage(10)) + "\n"
            + oversizedMessage + "\n"
            + TokenLine(timestamp.AddSeconds(3), Usage(25), Usage(15)) + "\n");
        var rows = await ReadStoredTokenRowsAsync(Path.Combine(root, "spec.db"), nonTokenId);
        Expect(nonToken.Applied && nonToken.Reason == "complete"
               && rows.Count == 2
               && rows.All(static row => !row.IsBaseline)
               && rows.Sum(static row => row.Delta?.ReportedTotalTokens ?? 0) == 25
               && (await repository.GetOversizedHistoryLineCountsAsync()).NonTokenRecordsSkipped == 1,
            "E-03 must skip only the proven non-token line and keep both exact token deltas.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task TargetedNoHistoryRootFaultRollsBackAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        const string sessionId = "43000000-0000-0000-0000-000000000001";
        var source = Path.Combine(root, $"rollout-{sessionId}.jsonl");
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-10);
        await File.WriteAllLinesAsync(source, new[]
        {
            SessionMeta(timestamp, sessionId),
            TokenLine(timestamp.AddSeconds(1), Usage(100))
        });
        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        await SeedTargetedRootCandidateAsync(repository, source, sessionId, timestamp);
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var trigger = connection.CreateCommand();
            trigger.CommandText =
                "CREATE TRIGGER fail_targeted_history BEFORE INSERT ON history_backfill_files "
                + "BEGIN SELECT RAISE(ABORT, 'targeted fault'); END;";
            await trigger.ExecuteNonQueryAsync();
        }

        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var failed = false;
        try
        {
            await backfill.RepairNoHistoryParentlessRootAsync(
                source, new[] { root }, TimeSpan.FromMinutes(2));
        }
        catch (SqliteException)
        {
            failed = true;
        }

        Expect(failed, "The publication fault fixture did not fire.");
        await using var audit = new SqliteConnection($"Data Source={databasePath}");
        await audit.OpenAsync();
        await using var command = audit.CreateCommand();
        command.CommandText =
            "SELECT (SELECT COUNT(*) FROM token_samples), "
            + "(SELECT COUNT(*) FROM history_token_fingerprints), "
            + "(SELECT COUNT(*) FROM history_backfill_files), "
            + "(SELECT COUNT(*) FROM source_continuity_markers WHERE scope = 'history');";
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        Expect(reader.GetInt64(0) == 0 && reader.GetInt64(1) == 0
               && reader.GetInt64(2) == 0 && reader.GetInt64(3) == 0,
            "A targeted publication fault left a partially visible chunk.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task RunBatchRoutesNoHistoryRootsExclusivelyAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-10);
        const string acceptedId = "44000000-0000-0000-0000-000000000001";
        var acceptedSource = Path.Combine(root, $"a-rollout-{acceptedId}.jsonl");
        await File.WriteAllLinesAsync(acceptedSource, new[]
        {
            SessionMeta(timestamp, acceptedId),
            TokenLine(timestamp.AddSeconds(1), Usage(10))
        });
        const string rejectedId = "44000000-0000-0000-0000-000000000002";
        var rejectedSource = Path.Combine(root, $"b-rollout-{rejectedId}.jsonl");
        await File.WriteAllLinesAsync(rejectedSource, new[]
        {
            ForkSessionMeta(
                timestamp,
                rejectedId,
                "44000000-0000-0000-0000-000000000099"),
            TokenLine(timestamp.AddSeconds(1), Usage(99))
        });
        var repository = new TelemetryRepository(Path.Combine(root, "spec.db"));
        await repository.InitializeAsync();
        await SeedTargetedRootCandidateAsync(
            repository, acceptedSource, acceptedId, timestamp);
        await SeedTargetedRootCandidateAsync(
            repository, rejectedSource, rejectedId, timestamp);
        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var options = EnabledOptions(root) with
        {
            MaxFilesPerBatch = 1,
            MinimumFileAge = TimeSpan.FromMinutes(5)
        };
        var first = await backfill.RunBatchAsync(options, isSystemIdle: true);
        Expect(
            first.FilesTouched == 1 && first.FilesCompleted == 1
            && first.TokenEvents == 1 && first.ExactSamplesWritten == 1,
            "RunBatch did not merge targeted repair metrics or respect its file cap.");
        var second = await backfill.RunBatchAsync(options, isSystemIdle: true);
        Expect(
            second.FilesTouched == 1 && second.FilesCompleted == 0
            && second.TokenEvents == 0 && second.ExactSamplesWritten == 0,
            "A rejected targeted candidate fell back to ordinary replay.");
        var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(
            checkpoints.ContainsKey(acceptedSource)
            && checkpoints.TryGetValue(rejectedSource, out var rejectedCheckpoint)
            && rejectedCheckpoint.State == "invalidated"
            && rejectedCheckpoint.PendingReason?.StartsWith(
                "targeted_root_deferred:",
                StringComparison.Ordinal) == true
            && rejectedCheckpoint.TokenEvents == 0
            && rejectedCheckpoint.ExactSamples == 0,
            "Exclusive targeted routing did not persist a fail-closed rejection.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task PriorityRootReplayIsNotStarvedByOrdinaryHistoryAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        var ordinaryTimestamp = DateTimeOffset.UtcNow.AddMinutes(-20);
        const string ordinaryId = "44500000-0000-0000-0000-000000000001";
        var ordinarySource = Path.Combine(
            root,
            $"a-rollout-{ordinaryId}.jsonl");
        await File.WriteAllLinesAsync(ordinarySource, new[]
        {
            SessionMeta(ordinaryTimestamp, ordinaryId),
            TokenLine(ordinaryTimestamp.AddSeconds(1), Usage(900))
        });
        File.SetLastWriteTimeUtc(
            ordinarySource,
            ordinaryTimestamp.UtcDateTime);

        var priorityTimestamp = DateTimeOffset.UtcNow.AddMinutes(-10);
        const string priorityId = "44500000-0000-0000-0000-000000000002";
        var prioritySource = Path.Combine(
            root,
            $"z-rollout-{priorityId}.jsonl");
        await File.WriteAllLinesAsync(prioritySource, new[]
        {
            SessionMeta(priorityTimestamp, priorityId),
            TokenLine(priorityTimestamp.AddSeconds(1), Usage(125))
        });

        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        await SeedTargetedRootCandidateAsync(
            repository,
            prioritySource,
            priorityId,
            priorityTimestamp);
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);

        var result = await backfill.RunBatchAsync(
            EnabledOptions(root) with
            {
                MaxFilesPerBatch = 1,
                MinimumFileAge = TimeSpan.FromMinutes(5)
            },
            isSystemIdle: true);
        var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();

        Expect(
            result.FilesTouched == 1
            && result.FilesCompleted == 1
            && result.TokenEvents == 1
            && result.ExactSamplesWritten == 1,
            "The strict root did not consume the first bounded batch slot.");
        Expect(
            checkpoints.TryGetValue(prioritySource, out var priorityCheckpoint)
            && priorityCheckpoint.State == "complete"
            && priorityCheckpoint.TokenEvents == 1
            && !checkpoints.ContainsKey(ordinarySource)
            && await CountExactRowsAsync(databasePath, priorityId) == 1
            && await CountExactRowsAsync(databasePath, ordinaryId) == 0,
            "Older ordinary inventory starved or replaced the strict root repair.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task NoHistoryRootPrerequisiteGapsStayDeferredAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        async Task RunCaseAsync(
            string label,
            string sessionId,
            Func<TelemetryRepository, string, string, Task> breakPrerequisite,
            bool proveRecovery = false)
        {
            var caseRoot = Path.Combine(root, label);
            Directory.CreateDirectory(caseRoot);
            var source = Path.Combine(caseRoot, $"rollout-{sessionId}.jsonl");
            var timestamp = DateTimeOffset.UtcNow.AddMinutes(-10);
            await File.WriteAllLinesAsync(source, new[]
            {
                SessionMeta(timestamp, sessionId),
                TokenLine(timestamp.AddSeconds(1), Usage(25))
            });
            var databasePath = Path.Combine(caseRoot, "spec.db");
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            await SeedTargetedRootCandidateAsync(
                repository,
                source,
                sessionId,
                timestamp);
            await breakPrerequisite(repository, databasePath, source);

            var backfill = new CodexHistoryBackfill(
                new CodexEventParser(),
                repository);
            var options = EnabledOptions(caseRoot) with
            {
                MaxFilesPerBatch = 1,
                MinimumFileAge = TimeSpan.Zero
            };
            var first = await backfill.RunBatchAsync(options, isSystemIdle: true);
            var firstCheckpoint =
                (await repository.GetHistoryBackfillCheckpointsAsync())[source];
            var firstIssue = await ReadTargetedIssueStateAsync(
                databasePath,
                source);
            var firstDiagnostic = (await repository.GetDiagnosticsAsync())
                .Single(item => item.SourceId == "codex-history-backfill");
            Expect(
                first.Status == HistoryBackfillBatchStatus.NoEligibleFiles
                && first.FilesTouched == 1
                && first.FilesCompleted == 0
                && first.TokenEvents == 0
                && first.ExactSamplesWritten == 0
                && firstCheckpoint.State == "invalidated"
                && firstCheckpoint.PendingReason?.StartsWith(
                    "targeted_root_deferred:",
                    StringComparison.Ordinal) == true,
                $"{label}: a missing strict prerequisite fell back to ordinary replay.");
            Expect(
                firstDiagnostic.State == "partial"
                && firstDiagnostic.Message.Contains(
                    "Fail-closed unresolved history sources: 1",
                    StringComparison.Ordinal),
                $"{label}: a rejected root was reported as healthy history.");

            var second = await backfill.RunBatchAsync(options, isSystemIdle: true);
            var secondCheckpoint =
                (await repository.GetHistoryBackfillCheckpointsAsync())[source];
            var secondIssue = await ReadTargetedIssueStateAsync(
                databasePath,
                source);
            var exactRows = await CountExactRowsAsync(databasePath, sessionId);
            Expect(
                second.Status == HistoryBackfillBatchStatus.NoEligibleFiles
                && second.FilesTouched == 0
                && exactRows == 0
                && secondCheckpoint.UpdatedAt == firstCheckpoint.UpdatedAt
                && firstIssue == secondIssue
                && firstIssue.Count == 1,
                $"{label}: a persisted rejection retried or rewrote evidence immediately.");

            if (!proveRecovery)
            {
                return;
            }

            var file = new FileInfo(source);
            var fingerprint = await SourceContinuityFingerprint.ComputeAsync(
                source,
                file.Length,
                CancellationToken.None);
            await repository.UpsertSourceContinuityMarkerAsync(
                new SourceContinuityMarker(
                    "collector",
                    source,
                    file.Length,
                    fingerprint,
                    DateTimeOffset.UtcNow));
            await using (var connection = new SqliteConnection(
                             $"Data Source={databasePath}"))
            {
                await connection.OpenAsync();
                await using var makeDue = connection.CreateCommand();
                makeDue.CommandText =
                    "UPDATE history_backfill_files "
                    + "SET updated_at = $updated_at WHERE source_path = $source;";
                makeDue.Parameters.AddWithValue(
                    "$updated_at",
                    DateTimeOffset.UtcNow.AddDays(-2).UtcDateTime.ToString("O"));
                makeDue.Parameters.AddWithValue("$source", source);
                await makeDue.ExecuteNonQueryAsync();
            }

            var recovered = await backfill.RunBatchAsync(
                options,
                isSystemIdle: true);
            Expect(
                recovered.FilesCompleted == 1
                && recovered.TokenEvents == 1
                && recovered.ExactSamplesWritten == 1
                && await CountExactRowsAsync(databasePath, sessionId) == 1,
                "A changed collector proof did not reopen the deferred root safely.");
        }

        await RunCaseAsync(
            "missing-marker",
            "45000000-0000-0000-0000-000000000001",
            async (_, databasePath, source) =>
            {
                await ExecuteSourceSqlAsync(
                    databasePath,
                    "DELETE FROM source_continuity_markers "
                    + "WHERE scope = 'collector' AND source_path = $source;",
                    source);
            },
            proveRecovery: true);
        await RunCaseAsync(
            "legacy-marker",
            "45000000-0000-0000-0000-000000000005",
            async (_, databasePath, source) =>
            {
                var legacy = await SourceContinuityFingerprint
                    .ComputeLegacyVersion1ForCompatibilityAsync(
                        source,
                        new FileInfo(source).Length,
                        CancellationToken.None);
                await using var connection = new SqliteConnection(
                    $"Data Source={databasePath}");
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText =
                    "UPDATE source_continuity_markers SET fingerprint = $fingerprint "
                    + "WHERE scope = 'collector' AND source_path = $source;";
                command.Parameters.AddWithValue("$fingerprint", legacy);
                command.Parameters.AddWithValue("$source", source);
                await command.ExecuteNonQueryAsync();
            });
        await RunCaseAsync(
            "non-eof",
            "45000000-0000-0000-0000-000000000002",
            async (_, databasePath, source) =>
            {
                await ExecuteSourceSqlAsync(
                    databasePath,
                    "UPDATE collector_checkpoints "
                    + "SET byte_offset = MAX(0, file_length - 1) "
                    + "WHERE source_path = $source;",
                    source);
            });
        await RunCaseAsync(
            "unknown-lifecycle",
            "45000000-0000-0000-0000-000000000003",
            async (_, databasePath, source) =>
            {
                await ExecuteSourceSqlAsync(
                    databasePath,
                    "UPDATE source_lifecycle SET state = 'unknown' "
                    + "WHERE source_path = $source;",
                    source);
            });
        await RunCaseAsync(
            "duplicate-session",
            "45000000-0000-0000-0000-000000000004",
            async (repository, _, source) =>
            {
                await repository.UpsertSessionAsync(
                    new SessionSnapshot
                    {
                        Provider = "codex",
                        SessionId = "45000000-0000-0000-0000-000000000099",
                        SourcePath = source,
                        StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                        LastEventAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                        SessionKind = "root",
                        AgentDepth = 0,
                        Coverage = "canonical_metadata",
                        Provenance = ProvenanceGrade.LocalExact
                    });
            });
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task StableTargetedDeferralsObeyAttemptCapAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "spec.db"));
        await repository.InitializeAsync();
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-10);
        for (var index = 1; index <= 3; index++)
        {
            var sessionId = $"45500000-0000-0000-0000-{index:D12}";
            var source = Path.Combine(root, $"rollout-{sessionId}.jsonl");
            await File.WriteAllLinesAsync(source, new[]
            {
                SessionMeta(timestamp, sessionId),
                TokenLine(timestamp.AddSeconds(index), Usage(index * 10))
            });
            await SeedTargetedRootCandidateAsync(
                repository, source, sessionId, timestamp);
            await ExecuteSourceSqlAsync(
                Path.Combine(root, "spec.db"),
                "DELETE FROM source_continuity_markers "
                + "WHERE scope = 'collector' AND source_path = $source;",
                source);
        }

        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var initial = await backfill.RunBatchAsync(
            EnabledOptions(root) with
            {
                MaxFilesPerBatch = 3,
                MinimumFileAge = TimeSpan.Zero
            },
            true);
        Expect(initial.AssessmentAttempts == 3 && initial.AttemptedFiles == 3,
            "The fixture did not persist all stable targeted deferrals.");
        var bounded = await backfill.RunBatchAsync(
            EnabledOptions(root) with
            {
                MaxFilesPerBatch = 1,
                MinimumFileAge = TimeSpan.Zero
            },
            true);
        Expect(
            bounded.AssessmentAttempts == 1
            && bounded.AttemptedFiles == 1
            && bounded.FilesTouched == 0
            && bounded.ExactSamplesWritten == 0,
            "Stable deferred assessments bypassed the per-batch attempt cap.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task PriorityLegacyAssessmentsObeyAttemptCapAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "spec.db"));
        await repository.InitializeAsync();
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-10);
        for (var index = 1; index <= 32; index++)
        {
            var sessionId = $"45600000-0000-0000-0000-{index:D12}";
            var source = Path.Combine(root, $"rollout-{sessionId}.jsonl");
            await File.WriteAllLinesAsync(source, new[]
            {
                SessionMeta(timestamp, sessionId),
                TokenLine(timestamp.AddSeconds(index), Usage(index))
            });
            await SeedTargetedRootCandidateAsync(
                repository,
                source,
                sessionId,
                timestamp,
                useLegacyMarker: true);
        }

        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var result = await backfill.RunBatchAsync(
            EnabledOptions(root) with
            {
                MaxFilesPerBatch = 1,
                MinimumFileAge = TimeSpan.Zero
            },
            true);
        Expect(
            result.AssessmentAttempts == 1
            && result.AttemptedFiles == 1
            && result.FilesTouched == 1
            && result.ExactSamplesWritten == 0
            && (await repository.GetHistoryBackfillCheckpointsAsync()).Count == 1,
            "Priority legacy evidence hid assessments beyond the public attempt cap.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task OutsideRootPriorityCannotStarveConfiguredRootsAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        var allowedRoot = Path.Combine(root, "allowed");
        var outsideRoot = Path.Combine(root, "outside");
        Directory.CreateDirectory(allowedRoot);
        Directory.CreateDirectory(outsideRoot);
        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-20);
        var allowed = new List<(string Id, string Source)>();
        for (var index = 1; index <= 2; index++)
        {
            var id = $"45700000-0000-0000-0000-{index:D12}";
            var source = Path.Combine(allowedRoot, $"rollout-{id}.jsonl");
            await File.WriteAllLinesAsync(source, new[]
            {
                SessionMeta(timestamp.AddMinutes(index), id),
                TokenLine(timestamp.AddMinutes(index).AddSeconds(1), Usage(index * 10))
            });
            await SeedTargetedRootCandidateAsync(
                repository, source, id, timestamp.AddMinutes(index));
            allowed.Add((id, source));
        }

        const string outsideId = "45700000-0000-0000-0000-000000000099";
        var outsideSource = Path.Combine(outsideRoot, $"rollout-{outsideId}.jsonl");
        await File.WriteAllLinesAsync(outsideSource, new[]
        {
            SessionMeta(timestamp.AddMinutes(10), outsideId),
            TokenLine(timestamp.AddMinutes(10).AddSeconds(1), Usage(99))
        });
        await SeedTargetedRootCandidateAsync(
            repository, outsideSource, outsideId, timestamp.AddMinutes(10));

        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var options = EnabledOptions(allowedRoot) with
        {
            MaxFilesPerBatch = 1,
            MinimumFileAge = TimeSpan.Zero
        };
        var first = await backfill.RunBatchAsync(options, true);
        var second = await backfill.RunBatchAsync(options, true);
        Expect(
            first.AssessmentAttempts == 1 && first.FilesCompleted == 1
            && second.AssessmentAttempts == 1 && second.FilesCompleted == 1
            && await CountExactRowsAsync(databasePath, allowed[0].Id)
               + await CountExactRowsAsync(databasePath, allowed[1].Id) == 2
            && await CountExactRowsAsync(databasePath, outsideId) == 0,
            "An outside-root priority candidate consumed configured attempts or starved allowed roots.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static string OversizedRecordLine(
    DateTimeOffset timestamp,
    string type,
    int paddingBytes,
    bool tokenPayload = false)
{
    var padding = new string('x', paddingBytes);
    return tokenPayload
        ? JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type,
                payload = new { type = "token_count", info = (object?)null, note = padding }
            })
        : JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type,
                payload = new { message = padding }
            });
}

static async Task<(long Exact, HistoryBackfillCheckpoint Checkpoint)> ReplayWithOversizedLineAsync(
    string root,
    string sessionId,
    string oversizedLine)
{
    var timestamp = DateTimeOffset.UtcNow.AddMinutes(-30);
    var source = Path.Combine(root, $"rollout-{sessionId}.jsonl");
    await File.WriteAllLinesAsync(source, new[]
    {
        SessionMeta(timestamp, sessionId),
        TokenLine(timestamp.AddSeconds(1), Usage(100)),
        oversizedLine,
        TokenLine(timestamp.AddSeconds(3), Usage(250)),
        TokenLine(timestamp.AddSeconds(4), Usage(400))
    });
    var databasePath = Path.Combine(root, "spec.db");
    var repository = new TelemetryRepository(databasePath);
    await repository.InitializeAsync();
    var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
    await backfill.RunBatchAsync(
        EnabledOptions(root) with { MaxLineBytes = 64 * 1024 },
        isSystemIdle: true);
    var checkpoint = (await repository.GetHistoryBackfillCheckpointsAsync())[source];
    return (await CountExactRowsAsync(databasePath, sessionId), checkpoint);
}

static async Task OversizedCompactionKeepsExactChainAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        const string sessionId = "45900000-0000-0000-0000-000000000001";
        var (exact, checkpoint) = await ReplayWithOversizedLineAsync(
            root,
            sessionId,
            OversizedRecordLine(DateTimeOffset.UtcNow.AddMinutes(-29), "compacted", 200 * 1024));
        Expect(
            exact == 3
            && checkpoint.State == "complete"
            && checkpoint.ExactSamples == 3
            && checkpoint.SkippedOversizedLines == 0,
            $"A skipped compaction record broke the exact chain (exact={exact}, skipped={checkpoint.SkippedOversizedLines}).");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task OversizedEventRecordStillRebasesChainAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        const string sessionId = "45900000-0000-0000-0000-000000000002";
        var (exact, checkpoint) = await ReplayWithOversizedLineAsync(
            root,
            sessionId,
            OversizedRecordLine(
                DateTimeOffset.UtcNow.AddMinutes(-29),
                "event_msg",
                200 * 1024,
                tokenPayload: true));
        Expect(
            exact < 3 && checkpoint.SkippedOversizedLines == 1,
            "An unreadable event_msg record was treated as provably non-token.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task RebasedOversizedCheckpointIsReplayedOnceAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        const string sessionId = "45900000-0000-0000-0000-000000000003";
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-30);
        var source = Path.Combine(root, $"rollout-{sessionId}.jsonl");
        var lines = new[]
        {
            SessionMeta(timestamp, sessionId),
            TokenLine(timestamp.AddSeconds(1), Usage(100)),
            OversizedRecordLine(timestamp.AddSeconds(2), "compacted", 200 * 1024),
            TokenLine(timestamp.AddSeconds(3), Usage(250)),
            TokenLine(timestamp.AddSeconds(4), Usage(400))
        };
        await File.WriteAllLinesAsync(source, lines);
        var file = new FileInfo(source);
        var offsetAfterCompaction = lines
            .Take(3)
            .Sum(static line => Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length);
        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        // The state an older reader left behind: the compaction record was
        // skipped as untrusted, the ordinal chain was dropped, and the file
        // later grew, so the checkpoint is pending rather than complete.
        await repository.UpsertHistoryBackfillCheckpointAsync(
            new HistoryBackfillCheckpoint(
                source,
                offsetAfterCompaction,
                offsetAfterCompaction,
                file.LastWriteTimeUtc,
                "pending",
                "source_grew_after_complete",
                sessionId,
                Usage(100),
                false,
                1,
                1,
                0,
                1,
                DateTimeOffset.UtcNow,
                null,
                null,
                CodexTokenEnvelopeClassifier.UntrustedOrdinalContract));

        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var options = EnabledOptions(root) with { MaxLineBytes = 64 * 1024 };
        await backfill.RunBatchAsync(options, isSystemIdle: true);
        var replayed = (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        Expect(
            await CountExactRowsAsync(databasePath, sessionId) == 3
            && replayed.State == "complete"
            && replayed.ExactSamples == 3
            && replayed.SkippedOversizedLines == 0,
            "A checkpoint rebased by an old oversized skip was not replayed exactly.");

        var second = new CodexHistoryBackfill(new CodexEventParser(), repository);
        await second.RunBatchAsync(options, isSystemIdle: true);
        var settled = (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        Expect(
            await CountExactRowsAsync(databasePath, sessionId) == 3
            && settled.UpdatedAt == replayed.UpdatedAt,
            "The one-time oversized repair ran again on a later startup.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task StraddlingCompactionStaysNonTokenAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        var source = Path.Combine(root, "straddle.jsonl");
        var timestamp = DateTimeOffset.UtcNow;
        var compaction = OversizedRecordLine(timestamp, "compacted", 900 * 1024);
        await File.WriteAllLinesAsync(source, new[]
        {
            TokenLine(timestamp, Usage(10)),
            compaction,
            TokenLine(timestamp.AddSeconds(1), Usage(20))
        });
        var first = await SharedJsonlReader.ReadCompleteLinesAsync(
            source,
            0,
            512 * 1024,
            64 * 1024);
        Expect(
            first.IsDiscardingOversizedLine
            && first.IsDiscardingNonTokenOversizedLine
            && first.OversizedLineBoundaries.Count == 0,
            "The first read did not prove the leading part of a compaction record non-token.");
        var second = await SharedJsonlReader.ReadCompleteLinesAsync(
            source,
            first.NextOffset,
            4 * 1024 * 1024,
            64 * 1024,
            discardLeadingOversizedLine: true,
            leadingOversizedLineIsNonToken: true);
        Expect(
            second.OversizedLineBoundaries.Count == 0
            && second.SkippedOversizedLines == 0
            && second.SkippedNonTokenOversizedLines == 1
            && second.Lines.Count == 1,
            "A continued compaction record became a token-chain boundary.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task ArchivedPriorityCandidateCannotAbortBatchAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        var sessionsRoot = Path.Combine(root, "sessions");
        var archiveRoot = Path.Combine(root, "archived_sessions");
        Directory.CreateDirectory(sessionsRoot);
        Directory.CreateDirectory(archiveRoot);
        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-20);

        const string remainingId = "45800000-0000-0000-0000-000000000001";
        var remainingSource = Path.Combine(
            sessionsRoot,
            $"rollout-{remainingId}.jsonl");
        await File.WriteAllLinesAsync(remainingSource, new[]
        {
            SessionMeta(timestamp, remainingId),
            TokenLine(timestamp.AddSeconds(1), Usage(40))
        });
        await SeedTargetedRootCandidateAsync(
            repository, remainingSource, remainingId, timestamp);

        // The newest candidate is selected first. Codex then archives it, so
        // the collector checkpoint and lifecycle still name the old path.
        const string movedId = "45800000-0000-0000-0000-000000000002";
        var movedSource = Path.Combine(sessionsRoot, $"rollout-{movedId}.jsonl");
        await File.WriteAllLinesAsync(movedSource, new[]
        {
            SessionMeta(timestamp.AddMinutes(5), movedId),
            TokenLine(timestamp.AddMinutes(5).AddSeconds(1), Usage(70))
        });
        await SeedTargetedRootCandidateAsync(
            repository, movedSource, movedId, timestamp.AddMinutes(5));
        File.Move(
            movedSource,
            Path.Combine(archiveRoot, Path.GetFileName(movedSource)));

        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var options = EnabledOptions(sessionsRoot) with
        {
            AdditionalSessionsRoots = new[] { archiveRoot },
            MaxFilesPerBatch = 1,
            MinimumFileAge = TimeSpan.Zero
        };
        var first = await backfill.RunBatchAsync(options, true);
        var second = await backfill.RunBatchAsync(options, true);
        var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(
            first.FilesCompleted == 1
            && await CountExactRowsAsync(databasePath, remainingId) == 1
            && !checkpoints.ContainsKey(movedSource),
            "An archived priority candidate blocked the remaining strict root.");
        Expect(
            second.Status is HistoryBackfillBatchStatus.Progress
                or HistoryBackfillBatchStatus.NoEligibleFiles
                or HistoryBackfillBatchStatus.Complete,
            "The batch after an archive move did not keep making progress.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task ReleasedTargetedRootPageReplaysOnceAsync()
{
    const string sessionId = "47000000-0000-0000-0000-000000000001";
    var root = CreateTemporaryDirectory();
    var sessions = Path.Combine(root, "sessions");
    Directory.CreateDirectory(sessions);
    var at = DateTimeOffset.UtcNow.AddHours(-6);
    var older = Path.Combine(
        sessions,
        $"rollout-2026-10-25T00-00-00-{sessionId}_47000000-0000-0000-0000-0000000000a1.jsonl");
    var newer = Path.Combine(
        sessions,
        $"rollout-2026-10-25T03-00-00-{sessionId}_47000000-0000-0000-0000-0000000000a2.jsonl");
    await File.WriteAllTextAsync(older, string.Join("\n",
        SessionMeta(at, sessionId),
        TokenLine(at.AddMinutes(1), Usage(1_000), Usage(100)),
        TokenLine(at.AddMinutes(2), Usage(1_150), Usage(150)),
        string.Empty));
    await File.WriteAllTextAsync(newer, string.Join("\n",
        SessionMeta(at.AddHours(3), sessionId),
        TokenLine(at.AddHours(3).AddMinutes(1), Usage(1_200), Usage(50)),
        string.Empty));
    try
    {
        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        // The collector stored both pages with trusted ordinals, and the newer
        // page then became the session's source.
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        foreach (var path in new[] { older, newer })
        {
            long ordinal = 0;
            foreach (var line in await File.ReadAllLinesAsync(path))
            {
                await ingestor.IngestCodexLineAsync(
                    path, line, false, false, "full",
                    fullSequentialReplayFromStart: true,
                    tokenOrdinal: line.Contains("token_count") ? ordinal++ : null);
            }
        }

        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = sessionId,
                SourcePath = newer,
                StartedAt = at,
                LastEventAt = at.AddHours(3).AddMinutes(1),
                SessionKind = "root",
                AgentDepth = 0,
                Coverage = "canonical_metadata",
                Provenance = ProvenanceGrade.LocalExact
            });
        // The older page was deferred while it was still the strict root
        // source and had not written a token yet.
        var olderInfo = new FileInfo(older);
        await repository.UpsertHistoryBackfillCheckpointAsync(
            new HistoryBackfillCheckpoint(
                older, 0, olderInfo.Length, olderInfo.LastWriteTimeUtc, "invalidated",
                "targeted_root_deferred:no_token_evidence:" + new string('0', 64),
                sessionId, null, false, 0, 0, 0, 0, DateTimeOffset.UtcNow, null, null,
                CodexTokenEnvelopeClassifier.UntrustedOrdinalContract));
        var totalBefore = (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens);
        var exactBefore = await CountExactRowsAsync(databasePath, sessionId);

        var options = EnabledOptions(sessions) with { MaxFilesPerBatch = 8 };
        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
        var released = (await repository.GetHistoryBackfillCheckpointsAsync())[older];
        Expect(
            released.State == "complete"
            && released.TokenEvents == 2
            && released.ExactSamples == 2,
            "A deferral whose source left strict root scope was not released to ordinary replay.");
        // The live collector keeps each page's first token as a baseline, so
        // only the older page's second turn (150) was counted before replay.
        Expect(
            totalBefore == 150 && exactBefore == 1,
            "The collector fixture did not store the expected live rows.");
        // Replay adds the page's own first turn (100) exactly once and must not
        // count the already stored 150 again.
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 250
            && await CountExactRowsAsync(databasePath, sessionId) == 2,
            "Releasing the deferral double counted events the collector had already stored.");
        Expect(
            await CountHistoryIssuesAsync(databasePath, sessionId, "targeted_root_released") == 1,
            "The released deferral left no audit issue.");

        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 250
            && (await repository.GetHistoryBackfillCheckpointsAsync())[older].State == "complete",
            "A repeated batch changed the released page.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task ForkChildIgnoresParentPagesOpenedAfterForkAsync()
{
    const string parentId = "47100000-0000-0000-0000-000000000001";
    const string earlyChildId = "47100000-0000-0000-0000-000000000002";
    const string lateChildId = "47100000-0000-0000-0000-000000000003";
    var root = CreateTemporaryDirectory();
    var sessions = Path.Combine(root, "sessions");
    Directory.CreateDirectory(sessions);
    var at = DateTimeOffset.UtcNow.AddHours(-8);
    var parentBase = Path.Combine(
        sessions,
        $"rollout-2026-10-25T00-00-00-{parentId}.jsonl");
    var parentLater = Path.Combine(
        sessions,
        $"rollout-2026-10-25T02-00-00-{parentId}_47100000-0000-0000-0000-0000000000b2.jsonl");
    var earlyChild = Path.Combine(
        sessions,
        $"rollout-2026-10-25T00-30-00-{earlyChildId}.jsonl");
    var lateChild = Path.Combine(
        sessions,
        $"rollout-2026-10-25T03-00-00-{lateChildId}.jsonl");
    await File.WriteAllTextAsync(parentBase, string.Join("\n",
        SessionMeta(at, parentId),
        TokenLine(at.AddMinutes(1), Usage(100)),
        TokenLine(at.AddMinutes(2), Usage(160), Usage(60)),
        string.Empty));
    await File.WriteAllTextAsync(parentLater, string.Join("\n",
        SessionMeta(at.AddHours(2), parentId),
        TokenLine(at.AddHours(2).AddMinutes(1), Usage(200), Usage(40)),
        string.Empty));
    await File.WriteAllTextAsync(earlyChild, string.Join("\n",
        ForkSessionMeta(at.AddMinutes(30), earlyChildId, parentId),
        TokenLine(at.AddMinutes(31), Usage(185), Usage(25)),
        TokenLine(at.AddMinutes(32), Usage(215), Usage(30)),
        string.Empty));
    await File.WriteAllTextAsync(lateChild, string.Join("\n",
        ForkSessionMeta(at.AddHours(3), lateChildId, parentId),
        TokenLine(at.AddHours(3).AddMinutes(1), Usage(240), Usage(40)),
        string.Empty));
    File.SetLastWriteTimeUtc(parentBase, at.AddMinutes(3).UtcDateTime);
    File.SetLastWriteTimeUtc(earlyChild, at.AddMinutes(33).UtcDateTime);
    File.SetLastWriteTimeUtc(parentLater, at.AddHours(2).AddMinutes(2).UtcDateTime);
    File.SetLastWriteTimeUtc(lateChild, at.AddHours(3).AddMinutes(2).UtcDateTime);
    try
    {
        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        // The parent's later page cannot be replayed (its prefix was rewritten).
        var laterInfo = new FileInfo(parentLater);
        await repository.UpsertHistoryBackfillCheckpointAsync(
            new HistoryBackfillCheckpoint(
                parentLater, 0, laterInfo.Length, laterInfo.LastWriteTimeUtc, "invalidated",
                "source_rewritten", parentId, null, false, 0, 0, 1, 0,
                DateTimeOffset.UtcNow, null, null,
                CodexTokenEnvelopeClassifier.UntrustedOrdinalContract));

        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(
            EnabledOptions(sessions) with { MaxFilesPerBatch = 8 },
            true);
        var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(
            checkpoints.TryGetValue(earlyChild, out var early)
            && early.State == "complete"
            && early.TokenEvents == 2
            && early.ExactSamples == 2,
            "A child forked before the parent opened its later page still waited for that page.");
        Expect(
            !checkpoints.ContainsKey(lateChild)
            && await CountExactRowsAsync(databasePath, lateChildId) == 0,
            "A child forked after an unreplayable parent page was replayed without its ancestry.");
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 215,
            "Expected the parent's first page plus the early child's own turns (160 + 25 + 30).");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task GrowingParentPrefixCoversOnlyEarlierForksAsync()
{
    const string parentId = "47200000-0000-0000-0000-000000000001";
    const string coveredChildId = "47200000-0000-0000-0000-000000000002";
    const string recentChildId = "47200000-0000-0000-0000-000000000003";
    var root = CreateTemporaryDirectory();
    var sessions = Path.Combine(root, "sessions");
    Directory.CreateDirectory(sessions);
    var at = DateTimeOffset.UtcNow.AddHours(-8);
    var parent = Path.Combine(
        sessions,
        $"rollout-2026-10-25T00-00-00-{parentId}.jsonl");
    var coveredChild = Path.Combine(
        sessions,
        $"rollout-2026-10-25T00-20-00-{coveredChildId}.jsonl");
    var recentChild = Path.Combine(
        sessions,
        $"rollout-2026-10-25T00-38-00-{recentChildId}.jsonl");
    await File.WriteAllTextAsync(parent, string.Join("\n",
        SessionMeta(at, parentId),
        TokenLine(at.AddMinutes(1), Usage(100)),
        TokenLine(at.AddMinutes(2), Usage(160), Usage(60)),
        string.Empty));
    File.SetLastWriteTimeUtc(parent, at.AddMinutes(3).UtcDateTime);
    try
    {
        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var settled = EnabledOptions(sessions) with { MaxFilesPerBatch = 8 };
        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(settled, true);

        // The parent keeps running: its next turn lands 40 minutes in and the
        // file is still being written, so its replay cannot finish yet.
        await File.AppendAllTextAsync(
            parent,
            TokenLine(at.AddMinutes(40), Usage(220), Usage(60)) + "\n");
        File.SetLastWriteTimeUtc(parent, DateTime.UtcNow);
        await File.WriteAllTextAsync(coveredChild, string.Join("\n",
            ForkSessionMeta(at.AddMinutes(20), coveredChildId, parentId),
            TokenLine(at.AddMinutes(21), Usage(185), Usage(25)),
            TokenLine(at.AddMinutes(22), Usage(215), Usage(30)),
            string.Empty));
        await File.WriteAllTextAsync(recentChild, string.Join("\n",
            ForkSessionMeta(at.AddMinutes(38), recentChildId, parentId),
            TokenLine(at.AddMinutes(39), Usage(180), Usage(20)),
            TokenLine(at.AddMinutes(39).AddSeconds(30), Usage(210), Usage(30)),
            string.Empty));
        File.SetLastWriteTimeUtc(coveredChild, at.AddMinutes(23).UtcDateTime);
        File.SetLastWriteTimeUtc(recentChild, at.AddMinutes(41).UtcDateTime);

        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(
            settled with { MinimumFileAge = TimeSpan.FromMinutes(10) },
            true);
        var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(
            checkpoints[parent].State == "pending"
            && checkpoints[parent].PendingReason == "source_grew_after_complete",
            "The fixture parent did not stay a growing trusted prefix.");
        Expect(
            checkpoints.TryGetValue(coveredChild, out var covered)
            && covered.State == "complete"
            && covered.ExactSamples == 2,
            "A child forked inside the replayed parent prefix waited for the parent's live tail.");
        Expect(
            !checkpoints.ContainsKey(recentChild)
            && await CountExactRowsAsync(databasePath, recentChildId) == 0,
            "A child forked too close to the end of the replayed prefix was replayed without proof.");
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 215,
            "Expected the parent prefix plus the covered child's own turns (160 + 25 + 30).");

        File.SetLastWriteTimeUtc(parent, at.AddMinutes(41).UtcDateTime);
        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(settled, true);
        checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(
            checkpoints[parent].State == "complete"
            && checkpoints.TryGetValue(recentChild, out var recent)
            && recent.State == "complete"
            && recent.ExactSamples == 2,
            "The recent child was not replayed once its parent completed.");
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 325,
            "Expected 215 plus the parent's new turn (60) and the recent child's turns (20 + 30).");

        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(settled, true);
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 325,
            "A repeated batch changed the exact ledger.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task MissingSessionModelsAreRecoveredAsync()
{
    const string parentId = "47300000-0000-0000-0000-000000000001";
    const string liveChildId = "47300000-0000-0000-0000-000000000002";
    const string replayedChildId = "47300000-0000-0000-0000-000000000003";
    var root = CreateTemporaryDirectory();
    var sessions = Path.Combine(root, "sessions");
    Directory.CreateDirectory(sessions);
    var at = DateTimeOffset.UtcNow.AddHours(-5);
    var replayedChild = Path.Combine(
        sessions,
        $"rollout-2026-10-25T00-10-00-{replayedChildId}.jsonl");
    await File.WriteAllTextAsync(replayedChild, string.Join("\n",
        ForkSessionMeta(at, replayedChildId, parentId),
        TurnContextLine(at.AddSeconds(1), "gpt-6.1-sol"),
        TokenLine(at.AddSeconds(5), Usage(40)),
        string.Empty));
    try
    {
        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        SessionSnapshot ChildRow(string sessionId, string? model, DateTimeOffset lastEventAt, string coverage) => new()
        {
            Provider = "codex",
            SessionId = sessionId,
            SourcePath = sessionId == replayedChildId
                ? replayedChild
                : Path.Combine(sessions, $"rollout-2026-10-25T00-05-00-{sessionId}.jsonl"),
            ParentSessionId = parentId,
            StartedAt = at,
            LastEventAt = lastEventAt,
            SessionKind = "subagent",
            AgentDepth = 1,
            Model = model,
            Coverage = coverage,
            Provenance = ProvenanceGrade.LocalExact
        };

        // The collector stored the child with a later event and no model; an
        // older turn context may fill the gap but never replace a model.
        await repository.UpsertSessionAsync(ChildRow(liveChildId, null, at.AddMinutes(30), "live_exact"));
        await repository.UpsertHistoricalSessionAsync(ChildRow(liveChildId, "gpt-6-astra", at.AddSeconds(1), "tail_snapshot"));
        var filled = await ReadSessionModelAsync(databasePath, liveChildId);
        await repository.UpsertHistoricalSessionAsync(ChildRow(liveChildId, "gpt-6-luna", at.AddSeconds(2), "tail_snapshot"));
        Expect(
            filled == "gpt-6-astra"
            && await ReadSessionModelAsync(databasePath, liveChildId) == "gpt-6-astra",
            "An older turn context did not fill a missing model, or replaced a recorded one.");

        // A source that finished replay before that rule existed is never read
        // again; the backfill recovers its model from the rollout once.
        await repository.UpsertSessionAsync(ChildRow(replayedChildId, null, at.AddMinutes(30), "full"));
        var info = new FileInfo(replayedChild);
        await repository.UpsertHistoryBackfillCheckpointAsync(
            new HistoryBackfillCheckpoint(
                replayedChild, info.Length, info.Length, info.LastWriteTimeUtc, "complete", null,
                replayedChildId, Usage(40), true, 1, 1, 0, 0, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow, 1, CodexTokenEnvelopeClassifier.CurrentOrdinalContract));
        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(
            EnabledOptions(sessions) with { MaxFilesPerBatch = 4 },
            true);
        Expect(
            await ReadSessionModelAsync(databasePath, replayedChildId) == "gpt-6.1-sol",
            "A completed sub-agent kept an unknown model although its turn context names one.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task ForecastIgnoresInheritedModelAndTierAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        const string sessionId = "47600000-0000-0000-0000-000000000001";
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        string Ordinal(string line, long ordinal)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(line)!;
            node["ordinal"] = ordinal;
            return node.ToJsonString();
        }
        var meta = System.Text.Json.Nodes.JsonNode.Parse(SessionMeta(at, sessionId))!;
        meta["payload"]!["subagent_history_start_ordinal"] = 3;
        var source = Path.Combine(root, $"rollout-{sessionId}.jsonl");
        await File.WriteAllTextAsync(source, string.Join("\n",
            Ordinal(meta.ToJsonString(), 0),
            Ordinal(ThreadSettingsLine(at.AddMinutes(1), "priority").Replace("gpt-6.1-sol", "model-copied"), 1),
            Ordinal(TokenLine(at.AddMinutes(2), Usage(100)), 3),
            Ordinal(TurnContextLine(at.AddMinutes(3), "model-own"), 4),
            Ordinal(TokenLine(at.AddMinutes(4), Usage(160), Usage(60)), 5),
            string.Empty));
        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        await new CodexHistoryBackfill(new CodexEventParser(), repository)
            .RunBatchAsync(EnabledOptions(root), true);
        // Simulate the retained pre-fix tier table. It has no source or
        // inheritance contract and must not bypass the fresh context proof.
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT OR IGNORE INTO codex_service_tier_events (quality_epoch,session_id,observed_at,service_tier) VALUES (1,$session,$at,'priority');";
            insert.Parameters.AddWithValue("$session", sessionId);
            insert.Parameters.AddWithValue("$at", at.AddMinutes(1).UtcDateTime.ToString("O"));
            await insert.ExecuteNonQueryAsync();
        }
        var inputs = await repository.GetModelQuotaForecastInputsAsync(at.AddMinutes(-1), DateTimeOffset.UtcNow, 60);
        var actual = string.Join(",", inputs.Tokens.OrderBy(p => p.BucketStart)
            .Select(p => $"{p.TotalTokens}:{(p.ModelKey.Length == 0 ? "?" : p.ModelKey)}:{p.ServiceTier ?? "?"}"));
        Expect(actual == "100:?:?,60:model-own:?", $"Inherited model/tier contaminated a child quota fit ({actual}).");
    }
    finally { ClearPoolsAndDelete(root); }
}

static async Task ForecastModelsFollowTurnTimeAsync()
{
    const string sessionId = "47500000-0000-0000-0000-000000000001";
    var root = CreateTemporaryDirectory();
    var sessions = Path.Combine(root, "sessions");
    Directory.CreateDirectory(sessions);
    var at = DateTimeOffset.UtcNow.AddHours(-3);
    var source = Path.Combine(sessions, $"rollout-{sessionId}.jsonl");
    await File.WriteAllTextAsync(source, string.Join("\n",
        SessionMeta(at, sessionId),
        TokenLine(at.AddSeconds(30), Usage(40)),
        TurnContextLine(at.AddMinutes(1), "model-old"),
        TokenLine(at.AddMinutes(2), Usage(100), Usage(60)),
        ThreadSettingsLine(at.AddMinutes(10), "default").Replace("gpt-6.1-sol", "model-new"),
        TokenLine(at.AddMinutes(11), Usage(160), Usage(60)),
        TurnContextLine(at.AddMinutes(12), "model-later-no-tokens"),
        string.Empty));
    try
    {
        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var options = EnabledOptions(sessions) with { MaxFilesPerBatch = 4 };
        async Task<string> ReadModelsAsync(TelemetryRepository target)
        {
            var input = await target.GetModelQuotaForecastInputsAsync(at.AddMinutes(-1), DateTimeOffset.UtcNow, 60);
            return string.Join(",", input.Tokens.OrderBy(p => p.BucketStart).Select(p => $"{p.TotalTokens}:{(p.ModelKey.Length == 0 ? "?" : p.ModelKey)}"));
        }
        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
        const string expected = "40:?,60:model-old,60:model-new";
        Expect(await ReadModelsAsync(repository) == expected, "A later session model was used to attribute older token observations.");

        var legacyPath = Path.Combine(root, "legacy.db");
        var legacy = await CreateLegacyForecastFixtureAsync(databasePath, legacyPath, hasLegacyTierContext: true);
        Expect(await CountRowsAsync(legacyPath, "codex_model_events") == 0,
            "The legacy model fixture already contained timing evidence.");
        await new CodexHistoryBackfill(new CodexEventParser(), legacy).RunBatchAsync(options, true);
        Expect(await ReadModelsAsync(legacy) == expected, "A completed legacy source was not rescanned for model timing evidence.");
        var count = await CountRowsAsync(legacyPath, "codex_model_events");
        await new CodexHistoryBackfill(new CodexEventParser(), legacy).RunBatchAsync(options, true);
        Expect(count == 3 && await CountRowsAsync(legacyPath, "codex_model_events") == count, "Model timing evidence duplicated on replay.");
    }
    finally { ClearPoolsAndDelete(root); }
}

static async Task ForecastQuotaUsesCurrentOfficialSeriesAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "spec.db"));
        await repository.InitializeAsync();
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var scopeA = TelemetryRepository.CreateAccountReadEmailScopeV12("chatgpt", "forecast-a@example.test")!;
        var scopeB = TelemetryRepository.CreateAccountReadEmailScopeV12("chatgpt", "forecast-b@example.test")!;
        QuotaSampleWrite Official(string key, DateTimeOffset when, double used) => new(key, "codex", null, when,
            new QuotaWindow("primary", used, 10080, at.AddDays(2), "pro", ProvenanceGrade.OfficialLive)
            { Source = QuotaSources.CodexAppServerV2, FetchedAt = when });
        await repository.StoreQuotaSamplesV12Async(new[] {
            TelemetryRepository.CreateQuotaEnvelopeV12(Official("scope-a", at, 10), scopeA),
            TelemetryRepository.CreateQuotaEnvelopeV12(Official("scope-b-old-plan", at.AddSeconds(30), 15) with { Quota = Official("unused", at, 15).Quota with { PlanType = "plus" } }, scopeB),
            TelemetryRepository.CreateQuotaEnvelopeV12(Official("scope-b-old-window", at.AddSeconds(40), 16) with { Quota = Official("unused", at, 16).Quota with { WindowMinutes = 60 } }, scopeB),
            TelemetryRepository.CreateQuotaEnvelopeV12(Official("scope-b", at.AddMinutes(1), 20), scopeB),
            TelemetryRepository.CreateQuotaEnvelopeV12(Official("scope-a-return", at.AddSeconds(90), 40), scopeA),
            TelemetryRepository.CreateQuotaEnvelopeV12(Official("scope-b-return", at.AddMinutes(2), 30), scopeB)
        });
        var local = Official("local-unverified", at.AddMinutes(3), 99);
        await repository.InsertQuotaSampleAsync(local.EventKey, "codex", null, local.Timestamp,
            local.Quota with { Source = QuotaSources.CodexLocalJsonl });
        var inputs = await repository.GetModelQuotaForecastInputsAsync(at.AddMinutes(-1), DateTimeOffset.UtcNow, 60);
        Expect(inputs.Quota.Select(p => p.UsedPercent).SequenceEqual(new[] {20d,30d})
            && inputs.Quota.All(p => p.Source == QuotaSources.CodexAppServerV2)
            && inputs.Quota[1].BreakBefore && inputs.Quota[0].SeriesKey != inputs.Quota[1].SeriesKey,
            "Local quota or an old account series entered the model quota fit.");
    }
    finally { ClearPoolsAndDelete(root); }
}

static async Task ServiceTiersReachTheForecastInputsAsync()
{
    const string sessionId = "47400000-0000-0000-0000-000000000001";
    var root = CreateTemporaryDirectory();
    var sessions = Path.Combine(root, "sessions");
    Directory.CreateDirectory(sessions);
    var at = DateTimeOffset.UtcNow.AddHours(-6);
    var source = Path.Combine(sessions, $"rollout-2026-10-26T00-00-00-{sessionId}.jsonl");
    await File.WriteAllTextAsync(source, string.Join("\n",
        SessionMeta(at, sessionId),
        ThreadSettingsLine(at.AddMinutes(1), "priority"),
        TokenLine(at.AddMinutes(2), Usage(100)),
        TokenLine(at.AddMinutes(3), Usage(160), Usage(60)),
        ThreadSettingsLine(at.AddMinutes(30), "default"),
        TokenLine(at.AddMinutes(31), Usage(200), Usage(40)),
        string.Empty));
    try
    {
        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var options = EnabledOptions(sessions) with { MaxFilesPerBatch = 4 };
        async Task<string> TiersAsync(TelemetryRepository target)
        {
            var inputs = await target.GetModelQuotaForecastInputsAsync(
                at.AddHours(-1), DateTimeOffset.UtcNow, 60);
            return string.Join(
                ",",
                inputs.Tokens
                    .OrderBy(static bucket => bucket.BucketStart)
                    .Select(static bucket => $"{bucket.TotalTokens}:{bucket.ServiceTier ?? "?"}"));
        }

        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
        var replayed = await TiersAsync(repository);
        Expect(
            replayed == "100:priority,60:priority,40:default",
            $"History replay did not attach the tier in effect to each token ({replayed}).");

        // The completed checkpoint suppresses ordinary replay, but a pre-tier
        // database has neither tier events nor proof of tier source coverage.
        var legacyPath = Path.Combine(root, "legacy.db");
        var legacy = await CreateLegacyForecastFixtureAsync(databasePath, legacyPath, hasLegacyTierContext: false);
        Expect(await CountRowsAsync(legacyPath, "codex_service_tier_events") == 0
            && await CountRowsAsync(legacyPath, "codex_service_tier_sources") == 0,
            "The legacy tier fixture already contained tier evidence.");
        var catchUp = await new CodexHistoryBackfill(new CodexEventParser(), legacy)
            .RunBatchAsync(options, true);
        var recovered = await TiersAsync(legacy);
        Expect(
            recovered == replayed
            && catchUp.Status == HistoryBackfillBatchStatus.Complete,
            $"The one-time tier scan did not recover the replayed source ({recovered}, {catchUp.Status}).");
        var events = await CountRowsAsync(legacyPath, "codex_service_tier_events");
        await new CodexHistoryBackfill(new CodexEventParser(), legacy).RunBatchAsync(options, true);
        Expect(
            events == 2
            && await CountRowsAsync(legacyPath, "codex_service_tier_events") == 2,
            "Tier events were duplicated or rescanned.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task<TelemetryRepository> CreateLegacyForecastFixtureAsync(
    string replayedPath, string legacyPath, bool hasLegacyTierContext)
{
    var legacy = new TelemetryRepository(legacyPath);
    await legacy.InitializeAsync();
    await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        // Enable URI handling for the read-only attached fixture.
        DataSource = new Uri(legacyPath).AbsoluteUri,
        Mode = SqliteOpenMode.ReadWrite,
        Pooling = false
    }.ToString());
    await connection.OpenAsync();
    await using var attach = connection.CreateCommand();
    attach.CommandText = "ATTACH DATABASE $replayed AS replayed;";
    attach.Parameters.AddWithValue("$replayed", new Uri(replayedPath).AbsoluteUri + "?mode=ro");
    await attach.ExecuteNonQueryAsync();

    // Reuse the replayed samples and completed cursor; insert only the
    // context tables that existed in the historical state under test.
    await using var seed = connection.CreateCommand();
    seed.CommandText = """
        INSERT INTO sessions SELECT * FROM replayed.sessions;
        INSERT INTO token_samples SELECT * FROM replayed.token_samples;
        INSERT INTO history_backfill_files SELECT * FROM replayed.history_backfill_files;
        """ + (hasLegacyTierContext ? """
        INSERT INTO codex_service_tier_events SELECT * FROM replayed.codex_service_tier_events;
        INSERT INTO codex_service_tier_sources (quality_epoch, source_path, covered_bytes, updated_at)
            SELECT quality_epoch, source_path, covered_bytes, updated_at FROM replayed.codex_service_tier_sources;
        """ : """
        INSERT INTO codex_model_events SELECT * FROM replayed.codex_model_events;
        """);
    await seed.ExecuteNonQueryAsync();
    return legacy;
}

static string ThreadSettingsLine(DateTimeOffset timestamp, string serviceTier)
{
    return JsonSerializer.Serialize(
        new
        {
            timestamp = timestamp.ToString("O"),
            type = "event_msg",
            payload = new
            {
                type = "thread_settings_applied",
                thread_id = "fixture",
                thread_settings = new
                {
                    model = "gpt-6.1-sol",
                    model_provider_id = "openai",
                    service_tier = serviceTier
                }
            }
        });
}

static async Task<long> CountRowsAsync(string databasePath, string table)
{
    await using var connection = new SqliteConnection($"Data Source={databasePath}");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = $"SELECT COUNT(*) FROM {table};";
    return Convert.ToInt64(await command.ExecuteScalarAsync());
}

static string TurnContextLine(DateTimeOffset timestamp, string model)
{
    return JsonSerializer.Serialize(
        new
        {
            timestamp = timestamp.ToString("O"),
            type = "turn_context",
            payload = new { cwd = @"C:\fixture", model }
        });
}

static async Task<string?> ReadSessionModelAsync(string databasePath, string sessionId)
{
    await using var connection = new SqliteConnection($"Data Source={databasePath}");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText =
        "SELECT model FROM sessions WHERE provider = 'codex' AND session_id = $session_id;";
    command.Parameters.AddWithValue("$session_id", sessionId);
    return await command.ExecuteScalarAsync() as string;
}

static async Task TargetedNoHistoryReplayRespectsByteBudgetAsync()
{
    var root = CreateTemporaryDirectory();
    try
    {
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-10);
        var filler = JsonSerializer.Serialize(
            new { type = "compacted", payload = new string('x', 58_000) });
        var sources = new List<(string SessionId, string Source)>();
        for (var index = 1; index <= 2; index++)
        {
            var sessionId = $"46000000-0000-0000-0000-{index:D12}";
            var source = Path.Combine(root, $"{index}-rollout-{sessionId}.jsonl");
            await File.WriteAllLinesAsync(source, new[]
            {
                SessionMeta(timestamp, sessionId),
                filler,
                filler,
                filler,
                filler,
                TokenLine(timestamp.AddSeconds(index), Usage(index * 10))
            });
            sources.Add((sessionId, source));
        }

        var databasePath = Path.Combine(root, "spec.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        foreach (var item in sources)
        {
            await SeedTargetedRootCandidateAsync(
                repository,
                item.Source,
                item.SessionId,
                timestamp);
        }

        var options = EnabledOptions(root) with
        {
            MaxFilesPerBatch = 2,
            MaxLineBytes = 64 * 1024,
            ReadChunkBytes = 320 * 1024,
            MaxBytesPerBatch = 350 * 1024,
            MinimumFileAge = TimeSpan.Zero
        };
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var first = await backfill.RunBatchAsync(options, isSystemIdle: true);
        var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(
            first.Status == HistoryBackfillBatchStatus.Progress
            && first.BytesInspected <= options.MaxBytesPerBatch
            && first.FilesTouched == 1
            && first.FilesCompleted == 1
            && checkpoints.Count == 1
            && checkpoints.ContainsKey(sources[0].Source)
            && await CountExactRowsAsync(databasePath, sources[1].SessionId) == 0,
            "A targeted repair read past the remaining batch byte budget.");

        var second = await backfill.RunBatchAsync(options, isSystemIdle: true);
        Expect(
            second.FilesTouched == 1
            && second.FilesCompleted == 1
            && second.BytesInspected <= options.MaxBytesPerBatch
            && await CountExactRowsAsync(databasePath, sources[1].SessionId) == 1,
            "A byte-budget-deferred targeted root did not resume in the next batch.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task ExecuteSourceSqlAsync(
    string databasePath,
    string sql,
    string source)
{
    await using var connection = new SqliteConnection($"Data Source={databasePath}");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$source", source);
    await command.ExecuteNonQueryAsync();
}

static async Task<(long Count, string? ObservedAt)> ReadTargetedIssueStateAsync(
    string databasePath,
    string source)
{
    await using var connection = new SqliteConnection($"Data Source={databasePath}");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText =
        "SELECT COUNT(*), MAX(observed_at) FROM history_backfill_issues "
        + "WHERE source_path = $source AND kind LIKE 'targeted_root_%';";
    command.Parameters.AddWithValue("$source", source);
    await using var reader = await command.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (
        reader.GetInt64(0),
        reader.IsDBNull(1) ? null : reader.GetString(1));
}

static async Task<long> CountExactRowsAsync(
    string databasePath,
    string sessionId)
{
    await using var connection = new SqliteConnection($"Data Source={databasePath}");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText =
        "SELECT COUNT(*) FROM token_samples "
        + "WHERE provider = 'codex' AND session_id = $session_id "
        + "AND is_baseline = 0;";
    command.Parameters.AddWithValue("$session_id", sessionId);
    return Convert.ToInt64(await command.ExecuteScalarAsync());
}

static async Task RealPartialTailAlignsAtArbitraryParentOffsetAsync()
{
    const string parentId = "71000000-0000-0000-0000-000000000071";
    const string childId = "72000000-0000-0000-0000-000000000072";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var parentSource = Path.Combine(
        sessions,
        $"rollout-2026-07-26T01-00-00-{parentId}.jsonl");
    var childSource = Path.Combine(
        sessions,
        $"rollout-2026-07-26T01-10-00-{childId}.jsonl");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-4);
    // Privacy-safe numeric excerpt from the read-only RC1 pair. Child ordinals
    // 0..78 are parent ordinals 99..177; ordinal 79 is the first branch event.
    (long Total, long Last)[] copied =
    [
        (9729077L, 88025L), (9817633L, 88556L), (9906853L, 89220L),
        (9997272L, 90419L), (10089519L, 92247L), (10182247L, 92728L),
        (10281535L, 99288L), (10381774L, 100239L), (10484195L, 102421L),
        (10587480L, 103285L), (10691569L, 104089L), (10796040L, 104471L),
        (10901697L, 105657L), (11024963L, 123266L), (11149006L, 124043L),
        (11273245L, 124239L), (11409784L, 136539L), (11546977L, 137193L),
        (11684891L, 137914L), (11823395L, 138504L), (11962119L, 138724L),
        (12102631L, 140512L), (12243358L, 140727L), (12390584L, 147226L),
        (12538129L, 147545L), (12686182L, 148053L), (12834390L, 148208L),
        (13004350L, 169960L), (13174786L, 170436L), (13349556L, 174770L),
        (13524569L, 175013L), (13703999L, 179430L), (13883797L, 179798L),
        (14064534L, 180737L), (14245933L, 181399L), (14427771L, 181838L),
        (14611946L, 184175L), (14800423L, 188477L), (14989708L, 189285L),
        (15189095L, 199387L), (15389000L, 199905L), (15595976L, 206976L),
        (15805683L, 209707L), (16016281L, 210598L), (16228386L, 212105L),
        (16442307L, 213921L), (16656735L, 214428L), (16872072L, 215337L),
        (17087922L, 215850L), (17304595L, 216673L), (17521537L, 216942L),
        (17738587L, 217050L), (17956968L, 218381L), (18175503L, 218535L),
        (18394382L, 218879L), (18613602L, 219220L), (18833328L, 219726L),
        (19053386L, 220058L), (19053386L, 21081L), (19082343L, 28957L),
        (19123293L, 40950L), (19168845L, 45552L), (19218939L, 50094L),
        (19276799L, 57860L), (19335178L, 58379L), (19393920L, 58742L),
        (19453008L, 59088L), (19513211L, 60203L), (19573575L, 60364L),
        (19634525L, 60950L), (19695608L, 61083L), (19759064L, 63456L),
        (19822671L, 63607L), (19886514L, 63843L), (19950762L, 64248L),
        (20015624L, 64862L), (20081125L, 65501L), (20148358L, 67233L),
        (20215843L, 67485L)
    ];
    var parent = new StringBuilder();
    parent.AppendLine(SessionMeta(timestamp, parentId));
    for (var ordinal = 0; ordinal < 99; ordinal++)
    {
        var total = (ordinal + 1L) * 10_000L;
        parent.AppendLine(
            TokenLine(
                timestamp.AddMilliseconds(ordinal + 1),
                Usage(total),
                Usage(ordinal + 1L)));
    }

    for (var index = 0; index < copied.Length; index++)
    {
        parent.AppendLine(
            TokenLine(
                timestamp.AddSeconds(1).AddMilliseconds(index),
                Usage(copied[index].Total),
                Usage(copied[index].Last)));
    }

    parent.AppendLine(
        TokenLine(
            timestamp.AddSeconds(2),
            Usage(20_283_544L),
            Usage(67_701L)));
    await File.WriteAllTextAsync(parentSource, parent.ToString());

    var child = new StringBuilder();
    child.AppendLine(ForkSessionMeta(timestamp.AddMinutes(1), childId, parentId));
    for (var index = 0; index < copied.Length; index++)
    {
        child.AppendLine(
            TokenLine(
                timestamp.AddMinutes(1).AddMilliseconds(index + 1),
                Usage(copied[index].Total),
                Usage(copied[index].Last)));
    }

    child.AppendLine(
        TokenLine(
            timestamp.AddMinutes(1).AddSeconds(1),
            Usage(20_253_275L),
            Usage(37_432L)));
    await File.WriteAllTextAsync(childSource, child.ToString());
    File.SetLastWriteTimeUtc(parentSource, timestamp.AddMinutes(2).UtcDateTime);
    File.SetLastWriteTimeUtc(childSource, timestamp.AddMinutes(3).UtcDateTime);

    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var result = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with { MaxFilesPerBatch = 2 },
            isSystemIdle: true);

        Expect(result.Status == HistoryBackfillBatchStatus.Complete, "Real tuple replay did not complete.");
        var childCheckpoint = (await repository.GetHistoryBackfillCheckpointsAsync())[childSource];
        Expect(childCheckpoint.TokenEvents == 80, "The bounded real child tuple count changed.");
        Expect(childCheckpoint.ExactSamples == 1, "Copied real tuples were promoted to exact usage.");
        var parentFingerprints = await repository.GetHistoryTokenFingerprintsAsync(parentSource);
        var childFingerprints = await repository.GetHistoryTokenFingerprintsAsync(childSource);
        Expect(
            parentFingerprints[99].Total == childFingerprints[0].Total
            && parentFingerprints[177].Total == childFingerprints[78].Total,
            "The real 99..177 alignment fixture no longer represents the audited pair.");
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens)
            == 20_320_976L,
            "Arbitrary-offset copied usage was double counted.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task RepeatedForkCandidatesFilterLinearlyAsync()
{
    const string parentId = "73000000-0000-0000-0000-000000000073";
    const string childId = "74000000-0000-0000-0000-000000000074";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var parentSource = Path.Combine(sessions, $"rollout-2026-07-26T02-00-00-{parentId}.jsonl");
    var childSource = Path.Combine(sessions, $"rollout-2026-07-26T02-10-00-{childId}.jsonl");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-3);
    await File.WriteAllTextAsync(
        parentSource,
        string.Join(
            "\n",
            SessionMeta(timestamp, parentId),
            TokenLine(timestamp.AddSeconds(1), Usage(100), Usage(10)),
            TokenLine(timestamp.AddSeconds(2), Usage(100), Usage(10)),
            TokenLine(timestamp.AddSeconds(3), Usage(100), Usage(10)),
            TokenLine(timestamp.AddSeconds(4), Usage(150), Usage(20)),
            string.Empty));
    await File.WriteAllTextAsync(
        childSource,
        string.Join(
            "\n",
            ForkSessionMeta(timestamp.AddMinutes(1), childId, parentId),
            TokenLine(timestamp.AddMinutes(1).AddSeconds(1), Usage(100), Usage(10)),
            TokenLine(timestamp.AddMinutes(1).AddSeconds(2), Usage(100), Usage(10)),
            TokenLine(timestamp.AddMinutes(1).AddSeconds(3), Usage(150), Usage(20)),
            TokenLine(timestamp.AddMinutes(1).AddSeconds(4), Usage(170), Usage(20)),
            string.Empty));
    File.SetLastWriteTimeUtc(parentSource, timestamp.AddMinutes(2).UtcDateTime);
    File.SetLastWriteTimeUtc(childSource, timestamp.AddMinutes(3).UtcDateTime);

    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var result = await backfill.RunBatchAsync(
            EnabledOptions(sessions) with { MaxFilesPerBatch = 2 },
            isSystemIdle: true);

        Expect(result.Status == HistoryBackfillBatchStatus.Complete, "Repeated-candidate replay did not complete.");
        var checkpoint = (await repository.GetHistoryBackfillCheckpointsAsync())[childSource];
        Expect(checkpoint.ExactSamples == 1, "Repeated candidates leaked copied tokens.");
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 170,
            "The surviving repeated candidate was not filtered continuously.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task LateCanonicalForkMetadataFailsClosedAsync()
{
    const string parentId = "75000000-0000-0000-0000-000000000075";
    const string childId = "76000000-0000-0000-0000-000000000076";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var parentSource = Path.Combine(sessions, $"rollout-2026-07-26T03-00-00-{parentId}.jsonl");
    var childSource = Path.Combine(sessions, $"rollout-2026-07-26T03-10-00-{childId}.jsonl");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-2);
    await File.WriteAllTextAsync(
        parentSource,
        string.Join(
            "\n",
            SessionMeta(timestamp, parentId),
            TokenLine(timestamp.AddSeconds(1), Usage(50)),
            TokenLine(timestamp.AddSeconds(2), Usage(100)),
            TokenLine(timestamp.AddSeconds(3), Usage(150)),
            TokenLine(timestamp.AddSeconds(4), Usage(200)),
            string.Empty));
    var child = new StringBuilder();
    child.AppendLine(SessionMeta(timestamp.AddMinutes(1), parentId));
    child.AppendLine(TokenLine(timestamp.AddMinutes(1).AddSeconds(1), Usage(100)));
    child.AppendLine(TokenLine(timestamp.AddMinutes(1).AddSeconds(2), Usage(150)));
    for (var index = 0; index < 240; index++)
    {
        child.AppendLine(IgnoredLine(timestamp.AddMinutes(1), 'x', 1800));
    }

    child.AppendLine(ForkSessionMeta(timestamp.AddMinutes(2), childId, parentId));
    child.AppendLine(TokenLine(timestamp.AddMinutes(2).AddSeconds(1), Usage(200)));
    child.AppendLine(TokenLine(timestamp.AddMinutes(2).AddSeconds(2), Usage(225)));
    await File.WriteAllTextAsync(childSource, child.ToString());
    File.SetLastWriteTimeUtc(parentSource, timestamp.AddMinutes(3).UtcDateTime);
    File.SetLastWriteTimeUtc(childSource, timestamp.AddMinutes(4).UtcDateTime);

    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var options = EnabledOptions(sessions) with
        {
            MaxFilesPerBatch = 1,
            MaxLineBytes = 64 * 1024,
            ReadChunkBytes = 320 * 1024,
            MaxBytesPerBatch = 320 * 1024
        };
        var first = new CodexHistoryBackfill(new CodexEventParser(), repository);
        await first.RunBatchAsync(options, isSystemIdle: true);
        var partial = await first.RunBatchAsync(options, isSystemIdle: true);
        Expect(partial.Status == HistoryBackfillBatchStatus.Progress, "Late-meta child did not pause.");
        var paused = (await repository.GetHistoryBackfillCheckpointsAsync())[childSource];
        Expect(paused.TokenEvents == 2, "First child chunk did not audit both provisional tokens.");
        Expect(paused.ExactSamples == 0, "Tokens before canonical metadata were treated as non-fork exact usage.");

        var restarted = new CodexHistoryBackfill(new CodexEventParser(), repository);
        HistoryBackfillBatchResult result = partial;
        for (var pass = 0; pass < 8 && result.Status != HistoryBackfillBatchStatus.Complete; pass++)
        {
            result = await restarted.RunBatchAsync(options, isSystemIdle: true);
        }

        Expect(result.Status == HistoryBackfillBatchStatus.Complete, "Late-meta child did not resume.");
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 225,
            "Late canonical discovery lost or duplicated fork usage.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task UnavailableOldSourceDoesNotBlockCurrentSweepAsync()
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        const string id = "82000000-0000-0000-0000-000000000008";
        var source = Path.Combine(directory, $"rollout-{id}.jsonl");
        await File.WriteAllTextAsync(source, SessionMeta(at, id) + "\n" + TokenLine(at.AddSeconds(1), Usage(100)) + "\n");
        var unavailable = source + ".removed";
        await repository.UpsertHistoryBackfillCheckpointAsync(new HistoryBackfillCheckpoint(
            unavailable, 0, 123, at, "invalidated", "source_removed", id,
            null, false, 0, 0, 0, 0, at, null));
        var result = await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(EnabledOptions(directory), true);
        Expect(result.Status == HistoryBackfillBatchStatus.Complete && result.CoveragePercent == 100, "An unavailable old checkpoint blocked completion of every current source.");
        var checkpoint = (await repository.GetHistoryBackfillCheckpointsAsync())[unavailable];
        Expect(checkpoint.State == "invalidated" && checkpoint.ByteOffset == 0, "Unavailable old evidence was erased or falsely marked replayed.");
        var diagnostic = (await repository.GetDiagnosticsAsync()).Single(d => d.SourceId == "codex-history-backfill");
        Expect(diagnostic.State == "partial", "The retained old source quality gap was silently promoted to healthy.");
    }
    finally { ClearPoolsAndDelete(directory); }
}

static async Task BlockedSourcesCannotStarveRootsAsync()
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        const string missingParent = "90000000-0000-0000-0000-000000000009";
        for (var i = 1; i <= 2; i++)
        {
            var id = $"81000000-0000-0000-0000-{i:D12}";
            var child = Path.Combine(directory, $"rollout-{id}.jsonl");
            await File.WriteAllTextAsync(child, ForkSessionMeta(at, id, missingParent) + "\n" + TokenLine(at.AddSeconds(i), Usage(40)) + "\n");
            File.SetLastWriteTimeUtc(child, at.AddMinutes(i).UtcDateTime);
        }
        const string rootId = "82000000-0000-0000-0000-000000000008";
        var root = Path.Combine(directory, $"rollout-{rootId}.jsonl");
        await File.WriteAllTextAsync(root, SessionMeta(at, rootId) + "\n" + TokenLine(at.AddMinutes(3), Usage(100)) + "\n");
        File.SetLastWriteTimeUtc(root, at.AddMinutes(4).UtcDateTime);
        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var options = EnabledOptions(directory) with { MaxFilesPerBatch = 1 };
        for (var i = 0; i < 3; i++)
        {
            var result = await backfill.RunBatchAsync(options, true);
            Expect(result.AttemptedFiles <= 1, "Fair replay exceeded the bounded attempt budget.");
        }
        var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();
        Expect(checkpoints.TryGetValue(root, out var checkpoint) && checkpoint.State == "complete", "Earlier deferred children consumed every batch; the later root never received an attempt.");
        Expect((await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 100, "Blocked child evidence leaked into exact root accounting.");
    }
    finally { ClearPoolsAndDelete(directory); }
}

static async Task ProvenForkSuffixWithLaterParentPagesAsync()
{
    foreach (var (hasUnique, corrupt) in new[] { (true, false), (false, false), (true, true) })
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var at = DateTimeOffset.UtcNow.AddHours(-2);
            const string parentId = "87000000-0000-0000-0000-000000000087";
            const string childId = "88000000-0000-0000-0000-000000000088";
            var parent = Path.Combine(directory, $"rollout-{parentId}.jsonl");
            var child = Path.Combine(directory, $"rollout-{childId}.jsonl");
            await File.WriteAllTextAsync(parent, SessionMeta(at, parentId) + "\n" + TokenLine(at.AddMinutes(1), Usage(100)) + "\n");
            await File.WriteAllTextAsync(child, ForkSessionMeta(at.AddMinutes(10), childId, parentId) + "\n" + TokenLine(at.AddMinutes(11), Usage(100)) + "\n"
                + (hasUnique ? TokenLine(at.AddMinutes(12), Usage(120), Usage(20)) + "\n" : string.Empty));
            File.SetLastWriteTimeUtc(parent, at.AddMinutes(2).UtcDateTime);
            File.SetLastWriteTimeUtc(child, at.AddMinutes(13).UtcDateTime);
            var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
            await repository.InitializeAsync();
            var options = EnabledOptions(directory) with { MaxFilesPerBatch = 16 };
            await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
            var original = (await repository.GetHistoryBackfillCheckpointsAsync())[child];
            Expect(original.State == "complete" && original.ExactSamples == (hasUnique ? 1 : 0), "The copied/unique prefix fixture was not proven before its parent moved away.");
            if (corrupt)
                await repository.UpsertHistoryBackfillCheckpointAsync(original with { ParseErrors = 1 });
            File.Move(parent, parent + ".retained");
            var later = Path.Combine(directory, $"rollout-{parentId}_89000000-0000-0000-0000-000000000089.jsonl");
            await File.WriteAllTextAsync(later, SessionMeta(at.AddMinutes(30), parentId) + "\n" + TokenLine(at.AddMinutes(31), Usage(500), Usage(50)) + "\n");
            File.SetLastWriteTimeUtc(later, at.AddMinutes(32).UtcDateTime);
            await File.AppendAllTextAsync(child, TokenLine(at.AddMinutes(14), Usage(hasUnique ? 145 : 125), Usage(25)) + "\n");
            File.SetLastWriteTimeUtc(child, at.AddMinutes(15).UtcDateTime);
            var result = await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
            var checkpoint = (await repository.GetHistoryBackfillCheckpointsAsync())[child];
            var allowed = hasUnique && !corrupt;
            Expect(allowed ? checkpoint.State == "complete" && checkpoint.ByteOffset == new FileInfo(child).Length
                : checkpoint.ByteOffset == original.ByteOffset,
                "Only a clean child prefix proven Unique may resume after all ancestral parent pages disappear.");
            var expected = 100 + (hasUnique ? 20 : 0) + 50 + (allowed ? 25 : 0);
            Expect((await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == expected,
                "A later parent page supplied fake ancestry, copied prefix was recounted, or an unproven child turn entered exact usage.");
            await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
            Expect((await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == expected,
                "Checkpoint-based Unique suffix continuation was not idempotent.");
        }
        finally { ClearPoolsAndDelete(directory); }
    }
}

static async Task CopiedForkCannotResumeWithoutParentAsync()
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        const string parentId = "85000000-0000-0000-0000-000000000008";
        const string childId = "86000000-0000-0000-0000-000000000008";
        var parent = Path.Combine(directory, $"rollout-{parentId}.jsonl");
        var child = Path.Combine(directory, $"rollout-{childId}.jsonl");
        await File.WriteAllTextAsync(parent, SessionMeta(at, parentId) + "\n" + TokenLine(at.AddSeconds(1), Usage(100)) + "\n");
        await File.WriteAllTextAsync(child, ForkSessionMeta(at, childId, parentId) + "\n" + TokenLine(at.AddSeconds(2), Usage(100)) + "\n");
        File.SetLastWriteTimeUtc(parent, at.UtcDateTime);
        File.SetLastWriteTimeUtc(child, at.AddMinutes(1).UtcDateTime);
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var options = EnabledOptions(directory) with { MaxFilesPerBatch = 16 };
        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
        File.Move(parent, parent + ".retained");
        await File.AppendAllTextAsync(child, TokenLine(at.AddSeconds(3), Usage(120), Usage(20)) + "\n");
        var result = await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
        Expect(result.FilesTouched == 0, "An unproven copied prefix resumed without parent evidence.");
        Expect((await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 100, "Unproven child usage entered the exact ledger.");
    }
    finally { ClearPoolsAndDelete(directory); }
}

static async Task ProvenUniqueForkResumesWithoutParentAsync()
{
    var directory = CreateTemporaryDirectory();
    try
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        const string parentId = "83000000-0000-0000-0000-000000000008";
        const string childId = "84000000-0000-0000-0000-000000000008";
        var parent = Path.Combine(directory, $"rollout-{parentId}.jsonl");
        var child = Path.Combine(directory, $"rollout-{childId}.jsonl");
        await File.WriteAllTextAsync(parent, SessionMeta(at, parentId) + "\n" + TokenLine(at.AddSeconds(1), Usage(100)) + "\n");
        await File.WriteAllTextAsync(child, ForkSessionMeta(at, childId, parentId) + "\n" + TokenLine(at.AddSeconds(2), Usage(100)) + "\n" + TokenLine(at.AddSeconds(3), Usage(120), Usage(20)) + "\n");
        File.SetLastWriteTimeUtc(parent, at.UtcDateTime);
        File.SetLastWriteTimeUtc(child, at.AddMinutes(1).UtcDateTime);
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var options = EnabledOptions(directory) with { MaxFilesPerBatch = 16 };
        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
        File.Move(parent, parent + ".retained");
        await File.AppendAllTextAsync(child, TokenLine(at.AddSeconds(4), Usage(145), Usage(25)) + "\n");
        var result = await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
        Expect(result.Status == HistoryBackfillBatchStatus.Complete, "A proven unique child suffix was blocked after parent log removal.");
        Expect((await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 145, "Resumed child usage repeated the copied prefix or lost its unique appended turn.");
        await new CodexHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
        Expect((await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 145, "Resuming without the parent was not idempotent.");
    }
    finally { ClearPoolsAndDelete(directory); }
}

static async Task MissingForkParentDefersExactReplayAsync()
{
    const string childId = "80000000-0000-0000-0000-000000000008";
    const string missingParentId = "90000000-0000-0000-0000-000000000009";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var childSource = Path.Combine(
        sessions,
        $"rollout-2026-07-26T00-20-00-{childId}.jsonl");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-1);
    await File.WriteAllTextAsync(
        childSource,
        string.Join(
            "\n",
            ForkSessionMeta(timestamp, childId, missingParentId),
            TokenLine(timestamp.AddMinutes(1), new TokenUsage(80, 10, 0, 20, 0, 100)),
            TokenLine(timestamp.AddMinutes(2), new TokenUsage(160, 20, 0, 40, 0, 200)),
            string.Empty));

    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        var result = await backfill.RunBatchAsync(EnabledOptions(sessions), isSystemIdle: true);

        Expect(
            result.Status == HistoryBackfillBatchStatus.NoEligibleFiles
            && backfill.SourceInventory?.DeferredForks.SingleOrDefault()
                is { ParentAvailability: "parent_missing", ParentSessionId: missingParentId },
            "The missing parent was not reported as a pending fork with no runnable work.");
        Expect(result.FilesTouched == 0, "A child with no parent proof was replayed.");
        Expect(await repository.CountAsync("token_samples") == 0, "Unknown ancestry produced exact rows.");
        Expect(
            await repository.CountAsync("history_token_fingerprints") == 0,
            "Unknown ancestry advanced the raw sequence checkpoint.");
        Expect(
            await repository.CountAsync("history_backfill_issues") == 1,
            "Missing parent did not leave a durable trust diagnostic.");
        var unchanged = await backfill.RunBatchAsync(EnabledOptions(sessions), isSystemIdle: true);
        Expect(unchanged.Status == HistoryBackfillBatchStatus.NoEligibleFiles
               && unchanged.FilesTouched == 0 && unchanged.BytesInspected == 0
               && await repository.CountAsync("history_backfill_issues") == 1,
            "An unchanged blocked child was retried instead of waiting for a source change.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task FirstRecordParentlessSubagentProvesZeroPrefixAsync()
{
    const string acceptedId = "73000000-0000-0000-0000-000000000073";
    const string deferredId = "74000000-0000-0000-0000-000000000074";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var acceptedSource = Path.Combine(
        sessions,
        $"rollout-2026-07-29T20-00-00-{acceptedId}.jsonl");
    var deferredSource = Path.Combine(
        sessions,
        $"rollout-2026-07-29T20-01-00-{deferredId}.jsonl");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-2);
    await File.WriteAllTextAsync(
        acceptedSource,
        string.Join(
            "\n",
            CreateProvenanceSessionMetaLine(
                timestamp,
                acceptedId,
                @"C:\fixture\independent",
                "subagent"),
            TokenLine(timestamp.AddSeconds(1), Usage(100)),
            TokenLine(timestamp.AddSeconds(2), Usage(150)),
            string.Empty));

    try
    {
        var repository = new TelemetryRepository(
            Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(
            new CodexEventParser(),
            repository);
        var accepted = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        var acceptedRows = await ReadStoredTokenRowsAsync(
            Path.Combine(directory, "spec.db"),
            acceptedId);

        Expect(
            accepted.Status == HistoryBackfillBatchStatus.Complete
            && acceptedRows.Count == 2
            && acceptedRows.All(static row => !row.IsBaseline)
            && acceptedRows.Sum(
                static row => row.Delta?.ReportedTotalTokens ?? 0) == 150,
            "A structurally independent parentless subagent was not replayed exactly.");
        Expect(
            await CountHistoryIssuesAsync(
                Path.Combine(directory, "spec.db"),
                acceptedId,
                "parentless_subagent_zero_prefix_proven") == 1,
            "The structural zero-prefix proof was not auditable.");

        await File.WriteAllTextAsync(
            deferredSource,
            string.Join(
                "\n",
                IgnoredLine(timestamp.AddMinutes(1), 'p', 128),
                CreateProvenanceSessionMetaLine(
                    timestamp.AddMinutes(1).AddSeconds(1),
                    deferredId,
                    @"C:\fixture\ambiguous",
                    "subagent"),
                TokenLine(timestamp.AddMinutes(1).AddSeconds(2), Usage(75)),
                string.Empty));
        var deferred = await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);

        Expect(
            deferred.Status == HistoryBackfillBatchStatus.NoEligibleFiles
            && backfill.SourceInventory?.DeferredForks.Any(
                fork => fork.SourcePath == deferredSource) == true
            && await ReadStoredTokenRowsAsync(
                Path.Combine(directory, "spec.db"),
                deferredId) is { Count: 0 },
            "A late parentless subagent metadata record was trusted without a zero-prefix proof.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task ContinuityBreakInvalidatesHistoryAsync()
{
    const string rewriteId = "a0000000-0000-0000-0000-00000000000a";
    const string shrinkId = "b0000000-0000-0000-0000-00000000000b";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var rewriteSource = Path.Combine(
        sessions,
        $"rollout-2026-07-26T00-30-00-{rewriteId}.jsonl");
    var shrinkSource = Path.Combine(
        sessions,
        $"rollout-2026-07-26T00-40-00-{shrinkId}.jsonl");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-1);
    var original = SessionMeta(timestamp, rewriteId)
                   + "\n"
                   + TokenLine(timestamp.AddMinutes(1), new TokenUsage(80, 10, 0, 20, 0, 100))
                   + "\n";
    await File.WriteAllTextAsync(rewriteSource, original);

    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        await backfill.RunBatchAsync(EnabledOptions(sessions), isSystemIdle: true);
        var oldWrite = File.GetLastWriteTimeUtc(rewriteSource);
        var replacement = SessionMeta(timestamp, rewriteId)
                          + "\n"
                          + TokenLine(timestamp.AddMinutes(1), new TokenUsage(80, 10, 0, 20, 0, 900))
                          + "\n";
        Expect(
            Encoding.UTF8.GetByteCount(replacement) == Encoding.UTF8.GetByteCount(original),
            "Rewrite fixture changed byte length.");
        await File.WriteAllTextAsync(rewriteSource, replacement);
        File.SetLastWriteTimeUtc(rewriteSource, oldWrite.AddSeconds(-2));

        await backfill.RunBatchAsync(EnabledOptions(sessions), isSystemIdle: true);
        var rewritten = (await repository.GetHistoryBackfillCheckpointsAsync())[rewriteSource];
        Expect(
            rewritten.State == "invalidated",
            "Same-length rewrite was accepted as append continuity: "
            + $"state={rewritten.State}, checkpointWrite={rewritten.LastWriteAt:O}, "
            + $"fileWrite={File.GetLastWriteTimeUtc(rewriteSource):O}, "
            + $"checkpointLength={rewritten.FileLength}, fileLength={new FileInfo(rewriteSource).Length}.");
        Expect(rewritten.PendingReason == "source_rewritten", "Rewrite reason was not durable.");
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(point => point.TotalTokens) == 100,
            "Rewritten content was silently added to exact history.");

        await File.WriteAllTextAsync(shrinkSource, SessionMeta(timestamp, shrinkId) + "\n");
        var shrinkFile = new FileInfo(shrinkSource);
        await repository.UpsertHistoryBackfillCheckpointAsync(
            new HistoryBackfillCheckpoint(
                shrinkSource,
                Math.Max(0, shrinkFile.Length - 1),
                shrinkFile.Length + 100,
                shrinkFile.LastWriteTimeUtc.AddSeconds(-2),
                "paused",
                null,
                shrinkId,
                null,
                true,
                0,
                0,
                0,
                0,
                timestamp,
                null));
        await backfill.RunBatchAsync(EnabledOptions(sessions), isSystemIdle: true);
        var shrunk = (await repository.GetHistoryBackfillCheckpointsAsync())[shrinkSource];
        Expect(shrunk.State == "invalidated", "Shrink above byte offset was not detected.");
        Expect(shrunk.PendingReason == "source_truncated", "Shrink reason was not durable.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task LargeMiddleRewriteInvalidatesHistoryAsync()
{
    const string sessionId = "c0000000-0000-0000-0000-00000000000c";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var source = Path.Combine(
        sessions,
        $"rollout-2026-07-26T04-00-00-{sessionId}.jsonl");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-1);
    var originalToken = TokenLine(timestamp.AddSeconds(1), Usage(100));
    var replacementToken = TokenLine(timestamp.AddSeconds(1), Usage(900));
    Expect(
        Encoding.UTF8.GetByteCount(originalToken)
        == Encoding.UTF8.GetByteCount(replacementToken),
        "Middle rewrite token changed byte length.");
    var original = string.Join(
        "\n",
        SessionMeta(timestamp, sessionId),
        IgnoredLine(
            timestamp,
            'a',
            SourceContinuityFingerprint.Version2BlockBytes + (64 * 1024)),
        originalToken,
        IgnoredLine(
            timestamp,
            'z',
            (SourceContinuityFingerprint.Version2BlockBytes * 2)
            + (64 * 1024)),
        string.Empty);
    await File.WriteAllTextAsync(source, original);

    try
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
        await backfill.RunBatchAsync(EnabledOptions(sessions), isSystemIdle: true);
        var before = (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        var marker = await repository.GetSourceContinuityMarkerAsync(
            "history",
            source);
        Expect(
            before.ByteOffset
                > SourceContinuityFingerprint.Version2BlockBytes * 3L
            && SourceContinuityFingerprint.IsVersion2(marker?.Fingerprint),
            "Large rewrite fixture did not persist a multi-block v2 proof.");

        var replacement = original.Replace(
            originalToken,
            replacementToken,
            StringComparison.Ordinal);
        Expect(
            Encoding.UTF8.GetByteCount(replacement)
            == Encoding.UTF8.GetByteCount(original),
            "Large middle rewrite changed source length.");
        await File.WriteAllTextAsync(source, replacement);
        File.SetLastWriteTimeUtc(source, before.LastWriteAt.UtcDateTime.AddSeconds(-2));
        await backfill.RunBatchAsync(EnabledOptions(sessions), isSystemIdle: true);

        var invalidated = (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        Expect(invalidated.State == "invalidated", "Unobserved middle rewrite retained exact trust.");
        Expect(invalidated.PendingReason == "source_rewritten", "Middle rewrite reason was not durable.");
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 100,
            "Rewritten middle content entered exact history.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static async Task TouchOnlyMetadataDriftPreservesHistoryAsync()
{
    const string sessionId = "d0000000-0000-0000-0000-00000000000d";
    var directory = CreateTemporaryDirectory();
    var sessions = Path.Combine(directory, "sessions");
    Directory.CreateDirectory(sessions);
    var source = Path.Combine(
        sessions,
        $"rollout-2026-07-26T05-00-00-{sessionId}.jsonl");
    var timestamp = DateTimeOffset.UtcNow.AddHours(-1);
    var original = string.Join(
        "\n",
        SessionMeta(timestamp, sessionId),
        IgnoredLine(
            timestamp,
            'a',
            SourceContinuityFingerprint.Version2BlockBytes + (64 * 1024)),
        TokenLine(timestamp.AddSeconds(1), Usage(100)),
        IgnoredLine(
            timestamp,
            'z',
            (SourceContinuityFingerprint.Version2BlockBytes * 2)
            + (64 * 1024)),
        string.Empty);
    await File.WriteAllTextAsync(source, original);

    try
    {
        var repository =
            new TelemetryRepository(Path.Combine(directory, "spec.db"));
        await repository.InitializeAsync();
        var backfill =
            new CodexHistoryBackfill(new CodexEventParser(), repository);
        await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        var before =
            (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        var markerBefore = await repository.GetSourceContinuityMarkerAsync(
            "history",
            source);
        var samplesBefore = await repository.CountAsync("token_samples");
        Expect(
            before.State == "complete"
            && SourceContinuityFingerprint.IsVersion2(
                markerBefore?.Fingerprint)
            && samplesBefore == 1,
            "The touch fixture did not establish a complete v2 checkpoint.");

        File.SetLastWriteTimeUtc(
            source,
            before.LastWriteAt.UtcDateTime.AddSeconds(5));
        await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        var touched =
            (await repository.GetHistoryBackfillCheckpointsAsync())[source];
        Expect(
            touched.State == "complete"
            && touched.ByteOffset == before.ByteOffset
            && touched.FileLength == before.FileLength,
            "Touch-only metadata drift invalidated a verified v2 checkpoint.");
        Expect(
            await repository.CountAsync("token_samples") == samplesBefore
            && (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens) == 100,
            "Touch-only metadata drift duplicated or removed exact history.");

        var legacy =
            await SourceContinuityFingerprint
                .ComputeLegacyVersion1ForCompatibilityAsync(
                    source,
                    touched.ByteOffset);
        var legacyMarker = new SourceContinuityMarker(
            "history",
            source,
            touched.ByteOffset,
            legacy,
            DateTimeOffset.UtcNow);
        await repository.UpsertSourceContinuityMarkerAsync(legacyMarker);
        await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        var reused = await repository.GetSourceContinuityMarkerAsync(
            "history",
            source);
        Expect(
            reused == legacyMarker
            && await repository.CountAsync("token_samples") == samplesBefore,
            "An unchanged completed history source was rewritten solely to migrate its legacy marker.");

        await File.AppendAllTextAsync(
            source,
            TokenLine(timestamp.AddMinutes(1), Usage(120)) + "\n");
        await backfill.RunBatchAsync(
            EnabledOptions(sessions),
            isSystemIdle: true);
        var markerAfter = await repository.GetSourceContinuityMarkerAsync(
            "history",
            source);
        Expect(
            await repository.CountAsync("token_samples")
                == samplesBefore + 1
            && (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens) == 120,
            "The post-reuse history append lost its exact 20-token delta.");
        Expect(
            SourceContinuityFingerprint.IsVersion2(markerAfter?.Fingerprint),
            "The append path did not retain its v2 continuity marker.");
    }
    finally
    {
        ClearPoolsAndDelete(directory);
    }
}

static HistoryBackfillOptions EnabledOptions(string sessionsRoot)
{
    return new HistoryBackfillOptions
    {
        SessionsRoot = sessionsRoot,
        Enabled = true,
        OnlyWhenIdle = false,
        MinimumFileAge = TimeSpan.Zero,
        DelayBetweenChunksMilliseconds = 0
    };
}

static string SessionMeta(DateTimeOffset timestamp, string sessionId)
{
    return JsonSerializer.Serialize(
        new
        {
            timestamp = timestamp.ToString("O"),
            type = "session_meta",
            payload = new { id = sessionId, cwd = @"C:\fixture", cli_version = "spec" }
        });
}

static async Task<HistoryIndependentRootProof>
    WriteIndependentCreateThreadProofFixtureAsync(
        string sessionsRoot,
        string fileTimestamp,
        string parentSessionId,
        string childSessionId,
        DateTimeOffset timestamp,
        int sourceManifestIndex,
        string? childSessionsRoot = null)
{
    const string cwd = @"C:\fixture\independent-thread";
    const string prompt = "Inspect the fixture accounting boundary.";
    const string childTask =
        "Fixture envelope: Inspect the fixture accounting boundary.";
    var callId = $"call-{childSessionId}";
    var parentSource = Path.Combine(
        sessionsRoot,
        $"rollout-{fileTimestamp}-{parentSessionId}.jsonl");
    var childSource = Path.Combine(
        childSessionsRoot ?? sessionsRoot,
        $"rollout-{fileTimestamp}-{childSessionId}.jsonl");
    var callAt = timestamp.AddSeconds(2);
    var outputAt = timestamp.AddSeconds(3);
    var childStartedAt = timestamp.AddSeconds(4);
    await File.WriteAllTextAsync(
        parentSource,
        string.Join(
            "\n",
            CreateProvenanceSessionMetaLine(
                timestamp,
                parentSessionId,
                cwd,
                "user"),
            TokenLine(
                timestamp.AddSeconds(1),
                new TokenUsage(90, 0, 0, 10, 0, 100)),
            CreateDirectCreateThreadCallLine(
                callAt,
                callId,
                prompt),
            CreateDirectCreateThreadOutputLine(
                outputAt,
                callId,
                childSessionId),
            string.Empty),
        new UTF8Encoding(false));
    await File.WriteAllTextAsync(
        childSource,
        string.Join(
            "\n",
            CreateProvenanceSessionMetaLine(
                childStartedAt,
                childSessionId,
                cwd,
                "subagent"),
            JsonSerializer.Serialize(
                new
                {
                    timestamp =
                        childStartedAt.AddMilliseconds(10)
                            .ToString("O"),
                    type = "event_msg",
                    payload = new
                    {
                        type = "user_message",
                        message = childTask
                    }
                }),
            TokenLine(
                childStartedAt.AddSeconds(1),
                new TokenUsage(27, 0, 0, 3, 0, 30)),
            string.Empty),
        new UTF8Encoding(false));
    File.SetLastWriteTimeUtc(
        parentSource,
        timestamp.AddMinutes(1).UtcDateTime);
    File.SetLastWriteTimeUtc(
        childSource,
        timestamp.AddMinutes(2).UtcDateTime);

    var parentLength = new FileInfo(parentSource).Length;
    var childLength = new FileInfo(childSource).Length;
    var parentFingerprint =
        await SourceContinuityFingerprint.ComputeAsync(
            parentSource,
            parentLength);
    var childFingerprint =
        await SourceContinuityFingerprint.ComputeAsync(
            childSource,
            childLength);
    return new HistoryIndependentRootProof(
        ChildSessionId: childSessionId,
        ParentSessionId: parentSessionId,
        ChildSourcePath: childSource,
        ParentSourcePath: parentSource,
        ChildSourceManifestIndex: sourceManifestIndex + 1,
        ParentSourceManifestIndex: sourceManifestIndex,
        ChildSealedLength: childLength,
        ParentSealedLength: parentLength,
        ChildContinuityFingerprint: childFingerprint,
        ParentContinuityFingerprint: parentFingerprint,
        CreationKind: "codex_app_create_thread",
        CreationCallIdSha256: Sha256Hex(callId),
        CreationCallLine: 3,
        CreationOutputLine: 4,
        CreationCallAt: callAt,
        CreationOutputAt: outputAt,
        ChildStartedAt: childStartedAt,
        PromptSha256: Sha256Hex(prompt),
        TaskPayloadSha256: Sha256Hex(childTask),
        PromptEnvelopeVerified: true,
        ForkPrefixBoundary: 0,
        ThreadIdExactMatch: true,
        NoExplicitAncestry: true,
        FirstTotalEqualsLast: true,
        FirstTotalPositive: true,
        SequenceMonotonic: true,
        ParentFingerprintOverlapAbsent: true,
        SealedSourcesVerified: true);
}

static string CreateProvenanceSessionMetaLine(
    DateTimeOffset timestamp,
    string sessionId,
    string cwd,
    string threadSource)
{
    return JsonSerializer.Serialize(
        new
        {
            timestamp = timestamp.ToString("O"),
            type = "session_meta",
            payload = new
            {
                id = sessionId,
                cwd,
                originator = "Codex Desktop",
                thread_source = threadSource,
                history_mode = "legacy",
                source = "vscode"
            }
        });
}

static string CreateDirectCreateThreadCallLine(
    DateTimeOffset timestamp,
    string callId,
    string prompt)
{
    return JsonSerializer.Serialize(
        new
        {
            timestamp = timestamp.ToString("O"),
            type = "response_item",
            payload = new
            {
                type = "function_call",
                name = "create_thread",
                @namespace = "codex_app",
                call_id = callId,
                arguments = JsonSerializer.Serialize(
                    new
                    {
                        prompt,
                        target = new { type = "current" },
                        model = "fixture",
                        thinking = "medium"
                    })
            }
        });
}

static string CreateDirectCreateThreadOutputLine(
    DateTimeOffset timestamp,
    string callId,
    string childSessionId)
{
    return JsonSerializer.Serialize(
        new
        {
            timestamp = timestamp.ToString("O"),
            type = "response_item",
            payload = new
            {
                type = "function_call_output",
                call_id = callId,
                output = JsonSerializer.Serialize(
                    new
                    {
                        hostId = "fixture-host",
                        threadId = childSessionId
                    })
            }
        });
}

static string Sha256Hex(string value)
{
    return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(value)))
        .ToLowerInvariant();
}

static string ForkSessionMeta(
    DateTimeOffset timestamp,
    string sessionId,
    string parentSessionId)
{
    return JsonSerializer.Serialize(
        new
        {
            timestamp = timestamp.ToString("O"),
            type = "session_meta",
            payload = new
            {
                id = sessionId,
                session_id = parentSessionId,
                forked_from_id = parentSessionId,
                parent_thread_id = parentSessionId,
                cwd = @"C:\fixture",
                cli_version = "spec"
            }
        });
}

static string TokenLine(
    DateTimeOffset timestamp,
    TokenUsage usage,
    TokenUsage? lastUsage = null,
    long contextWindow = 258400)
{
    lastUsage ??= usage;
    return JsonSerializer.Serialize(
        new
        {
            timestamp = timestamp.ToString("O"),
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new
                {
                    last_token_usage = new
                    {
                        input_tokens = lastUsage.InputTokens,
                        cached_input_tokens = lastUsage.CachedInputTokens,
                        cache_write_input_tokens = lastUsage.CacheWriteInputTokens,
                        output_tokens = lastUsage.OutputTokens,
                        reasoning_output_tokens = lastUsage.ReasoningOutputTokens,
                        total_tokens = lastUsage.ReportedTotalTokens
                    },
                    total_token_usage = new
                    {
                        input_tokens = usage.InputTokens,
                        cached_input_tokens = usage.CachedInputTokens,
                        cache_write_input_tokens = usage.CacheWriteInputTokens,
                        output_tokens = usage.OutputTokens,
                        reasoning_output_tokens = usage.ReasoningOutputTokens,
                        total_tokens = usage.ReportedTotalTokens
                    },
                    model_context_window = contextWindow
                }
            }
        });
}

static string TokenLineWithoutLast(
    DateTimeOffset timestamp,
    TokenUsage usage,
    long contextWindow = 258400)
{
    return JsonSerializer.Serialize(
        new
        {
            timestamp = timestamp.ToString("O"),
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new
                {
                    total_token_usage = new
                    {
                        input_tokens = usage.InputTokens,
                        cached_input_tokens = usage.CachedInputTokens,
                        cache_write_input_tokens = usage.CacheWriteInputTokens,
                        output_tokens = usage.OutputTokens,
                        reasoning_output_tokens = usage.ReasoningOutputTokens,
                        total_tokens = usage.ReportedTotalTokens
                    },
                    model_context_window = contextWindow
                }
            }
        });
}

static string NullTokenInfoLine(DateTimeOffset timestamp)
{
    return JsonSerializer.Serialize(
        new
        {
            timestamp = timestamp.ToString("O"),
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = (object?)null,
                rate_limits = new
                {
                    primary = new
                    {
                        used_percent = 50.0,
                        window_minutes = 300
                    }
                }
            }
        });
}

static TokenUsage Usage(long total)
{
    return new TokenUsage(total, 0, 0, 0, 0, total);
}

static async Task FingerprintV10ShadowCompactionPreservesSequenceAsync()
{
    var root = CreateTemporaryDirectory();
    var databasePath = Path.Combine(root, "fingerprint-v10.db");
    const string sourcePath = "C:\\history\\fingerprint-v10.jsonl";
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var expected = Enumerable.Range(0, 5000)
            .Select(index =>
            {
                var total = new TokenUsage(
                    index * 37L,
                    index * 11L,
                    index * 3L,
                    index * 7L,
                    index * 2L,
                    index * 60L);
                TokenUsage? last = index % 17 == 0
                    ? null
                    : new TokenUsage(37, 11, 3, 7, 2, 60);
                return new HistoryTokenFingerprint(
                    sourcePath,
                    index,
                    total,
                    last,
                    index % 13 == 0 ? null : 200_000L);
            })
            .ToArray();
        await repository.UpsertHistoryTokenFingerprintsAsync(expected);

        var shadow = await repository.GetHistoryFingerprintCompactionStatusAsync();
        Expect(shadow.Mode == "shadow", "Fingerprint v10 must start in shadow mode.");
        Expect(shadow.LegacyRows == expected.Length,
            "Shadow writes must retain the verified legacy sequence until promotion.");
        Expect(shadow.DirtySources == 1,
            "A legacy write must mark exactly its affected compact source dirty.");

        var batch = await repository.CompactHistoryFingerprintSourcesAsync();
        Expect(batch.SourcesCompacted == 1 && batch.FingerprintsCompacted == expected.Length,
            "The bounded compactor did not materialize the complete source.");
        Expect(batch.CompressedBytes < expected.Length * 36L,
            "The compact representation did not reach the required storage reduction.");
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var layout = connection.CreateCommand();
            layout.CommandText =
                """
                SELECT COUNT(*), MAX(fingerprint_count), SUM(fingerprint_count)
                FROM history_fingerprint_v10_chunks
                WHERE source_path = $source_path;
                """;
            layout.Parameters.AddWithValue("$source_path", sourcePath);
            await using var reader = await layout.ExecuteReaderAsync();
            Expect(
                await reader.ReadAsync()
                && reader.GetInt64(0) == 3
                && reader.GetInt64(1) <= 2048
                && reader.GetInt64(2) == expected.Length,
                "The multi-chunk fixture was not compacted in bounded constant-size chunks.");
        }
        var shadowRead = await repository.GetHistoryTokenFingerprintsAsync(sourcePath);
        ExpectFingerprintSequence(expected, shadowRead, "shadow compact read");

        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var corrupt = connection.CreateCommand();
            corrupt.CommandText =
                """
                UPDATE history_fingerprint_v10_chunks
                SET payload = X'010203'
                WHERE source_path = $source_path AND chunk_ordinal = 0;
                """;
            corrupt.Parameters.AddWithValue("$source_path", sourcePath);
            Expect(await corrupt.ExecuteNonQueryAsync() == 1,
                "The compact corruption fixture was not applied.");
        }

        var legacyFallback = await repository.GetHistoryTokenFingerprintsAsync(sourcePath);
        ExpectFingerprintSequence(expected, legacyFallback, "shadow corruption fallback");
        var corruptPromotionBlocked = false;
        try
        {
            await repository.PromoteHistoryFingerprintV10Async(dropLegacyRows: true);
        }
        catch (InvalidOperationException exception) when (
            exception.Message.Contains(
                "compact_payload_invalid",
                StringComparison.Ordinal))
        {
            corruptPromotionBlocked = true;
        }
        Expect(
            corruptPromotionBlocked
            && (await repository.GetHistoryFingerprintCompactionStatusAsync()).LegacyRows
                == expected.Length,
            "Promotion deleted legacy fingerprints without decoding compact chunks.");
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var truncate = connection.CreateCommand();
            truncate.CommandText =
                """
                UPDATE history_fingerprint_v10_chunks
                SET payload = $payload,
                    sequence_sha256 = $sha256
                WHERE source_path = $source_path AND chunk_ordinal = 0;
                """;
            truncate.Parameters.AddWithValue("$payload", CompressBrotli([]));
            truncate.Parameters.AddWithValue(
                "$sha256",
                Convert.ToHexString(SHA256.HashData([])));
            truncate.Parameters.AddWithValue("$source_path", sourcePath);
            Expect(await truncate.ExecuteNonQueryAsync() == 1,
                "The EndOfStream corruption fixture was not applied.");
        }
        ExpectFingerprintSequence(
            expected,
            await repository.GetHistoryTokenFingerprintsAsync(sourcePath),
            "shadow EndOfStream fallback");
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var dirty = connection.CreateCommand();
            dirty.CommandText =
                """
                UPDATE history_fingerprint_v10_sources
                SET state = 'dirty'
                WHERE source_path = $source_path;
                """;
            dirty.Parameters.AddWithValue("$source_path", sourcePath);
            await dirty.ExecuteNonQueryAsync();
        }

        await repository.CompactHistoryFingerprintSourcesAsync();
        await repository.PromoteHistoryFingerprintV10Async(dropLegacyRows: true);
        var promoted = await repository.GetHistoryFingerprintCompactionStatusAsync();
        Expect(promoted.Mode == "primary" && promoted.LegacyRows == 0,
            "Promotion must atomically switch reads before legacy rows are removed.");

        var appended = new HistoryTokenFingerprint(
            sourcePath,
            expected.Length,
            new TokenUsage(190_000, 56_000, 15_000, 36_000, 10_000, 307_000),
            new TokenUsage(37, 11, 3, 7, 2, 60),
            200_000);
        await repository.UpsertHistoryTokenFingerprintsAsync(new[] { appended });
        await AdjustFingerprintManifestCountAsync(databasePath, sourcePath, 1);
        var dirtyGenerationRejected = false;
        try
        {
            _ = await repository.GetHistoryTokenFingerprintsAsync(sourcePath);
        }
        catch (InvalidDataException)
        {
            dirtyGenerationRejected = true;
        }
        finally
        {
            await AdjustFingerprintManifestCountAsync(databasePath, sourcePath, -1);
        }
        Expect(dirtyGenerationRejected,
            "Primary dirty reads did not validate the active generation manifest.");
        var primaryRead = await repository.GetHistoryTokenFingerprintsAsync(sourcePath);
        Expect(primaryRead.Count == expected.Length + 1
               && primaryRead[^1] == appended,
            "Primary-mode delta writes must be readable before compaction.");
        await repository.CompactHistoryFingerprintSourcesAsync();

        const string newSourcePath = "C:\\history\\fingerprint-v10-new.jsonl";
        var newSourceFingerprint = new HistoryTokenFingerprint(
            newSourcePath,
            0,
            new TokenUsage(41, 13, 5, 7, 3, 69),
            new TokenUsage(41, 13, 5, 7, 3, 69),
            200_000);
        await repository.UpsertHistoryTokenFingerprintsAsync([newSourceFingerprint]);
        var newSourceCompaction =
            await repository.CompactHistoryFingerprintSourcesAsync();
        Expect(
            newSourceCompaction.SourcesCompacted == 1
            && newSourceCompaction.FingerprintsCompacted == 1
            && newSourceCompaction.FailureCodes.Count == 0,
            "A source created after primary promotion could not compact from generation zero.");
        ExpectFingerprintSequence(
            [newSourceFingerprint],
            await repository.GetHistoryTokenFingerprintsAsync(newSourcePath),
            "primary new-source compaction");

        repository.ClearIdleConnectionPool();
        repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var reopened = await repository.GetHistoryTokenFingerprintsAsync(sourcePath);
        Expect(reopened.Count == expected.Length + 1
               && reopened[^1] == appended,
            "The promoted compact sequence did not survive repository restart.");
    }
    finally
    {
        ClearPoolsAndDelete(root);
    }
}

static async Task AdjustFingerprintManifestCountAsync(
    string databasePath,
    string sourcePath,
    int delta)
{
    await using var connection = new SqliteConnection($"Data Source={databasePath}");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText =
        """
        UPDATE history_fingerprint_v10_sources
        SET fingerprint_count = fingerprint_count + $delta
        WHERE source_path = $source_path;
        """;
    command.Parameters.AddWithValue("$delta", delta);
    command.Parameters.AddWithValue("$source_path", sourcePath);
    Expect(await command.ExecuteNonQueryAsync() == 1,
        "The dirty-generation manifest fixture was not applied.");
}

static byte[] CompressBrotli(byte[] value)
{
    using var compressed = new MemoryStream();
    using (var brotli = new System.IO.Compression.BrotliStream(
               compressed,
               System.IO.Compression.CompressionLevel.Fastest,
               leaveOpen: true))
    {
        brotli.Write(value);
    }

    return compressed.ToArray();
}

static void ExpectFingerprintSequence(
    IReadOnlyList<HistoryTokenFingerprint> expected,
    IReadOnlyList<HistoryTokenFingerprint> actual,
    string context)
{
    Expect(actual.Count == expected.Count,
        $"{context}: fingerprint count changed.");
    for (var index = 0; index < expected.Count; index++)
    {
        Expect(actual[index] == expected[index],
            $"{context}: fingerprint {index} changed.");
    }
}

static TokenSample FlowSample(
    string eventKey,
    DateTimeOffset timestamp,
    TokenUsage total,
    TokenUsage delta,
    bool isBaseline = false)
{
    return new TokenSample(
        eventKey,
        "codex",
        "token-flow-session",
        timestamp,
        total,
        delta,
        isBaseline,
        ProvenanceGrade.LocalExact)
    {
        LogicalEventKey = EventKeyFactory.CreateLogicalToken(
            "codex",
            "token-flow-session",
            timestamp.UtcTicks),
        TokenOrdinal = timestamp.UtcTicks,
        SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(
            timestamp,
            total,
            delta,
            null)
    };
}

static DateTimeOffset FloorToUtcBucket(DateTimeOffset timestamp, int bucketMinutes)
{
    var utc = timestamp.UtcDateTime;
    var ticks = TimeSpan.FromMinutes(bucketMinutes).Ticks;
    return new DateTimeOffset(utc.Ticks - utc.Ticks % ticks, TimeSpan.Zero);
}

static bool AllTokenDimensionsAreZero(TokenFlowPoint point)
{
    return point.InputTokens == 0
        && point.CachedInputTokens == 0
        && point.CacheWriteInputTokens == 0
        && point.OutputTokens == 0
        && point.ReasoningOutputTokens == 0
        && point.TotalTokens == 0;
}

static async Task SetTokenSampleQualityEpochAsync(
    string databasePath,
    string eventKey,
    int qualityEpoch)
{
    await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
        $"Data Source={databasePath}");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText =
        "UPDATE token_samples SET quality_epoch = $quality_epoch WHERE raw_event_key = $event_key;";
    command.Parameters.AddWithValue("$quality_epoch", qualityEpoch);
    command.Parameters.AddWithValue("$event_key", eventKey);
    Expect(await command.ExecuteNonQueryAsync() == 1,
        "The old-quality fixture row was not updated.");
}

static string IgnoredLine(DateTimeOffset timestamp, char value, int count)
{
    return JsonSerializer.Serialize(
        new
        {
            timestamp = timestamp.ToString("O"),
            type = "ignored",
            payload = new { pad = new string(value, count) }
        });
}

static string CreateTemporaryDirectory()
{
    var directory = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-history-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    return directory;
}

static void ClearPoolsAndDelete(string directory)
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    if (Directory.Exists(directory))
    {
        Directory.Delete(directory, recursive: true);
    }
}

static async Task<IReadOnlyList<string>> ReadDistinctTokenSessionIdsAsync(string databasePath)
{
    var result = new List<string>();
    await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
        $"Data Source={databasePath}");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText =
        "SELECT DISTINCT session_id FROM token_samples ORDER BY session_id;";
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync())
    {
        result.Add(reader.GetString(0));
    }

    return result;
}

static async Task<string> ReadIdentityConflictMessageAsync(string databasePath)
{
    await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
        $"Data Source={databasePath}");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText =
        """
        SELECT message
        FROM history_backfill_issues
        WHERE kind = 'session_identity_conflict'
        LIMIT 1;
        """;
    return (string?)await command.ExecuteScalarAsync() ?? string.Empty;
}

static async Task<IReadOnlyList<StoredTokenRow>> ReadStoredTokenRowsAsync(
    string databasePath,
    string sessionId)
{
    var rows = new List<StoredTokenRow>();
    await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
        $"Data Source={databasePath}");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText =
        """
        SELECT token_ordinal, is_baseline,
               delta_input_tokens, delta_cached_input_tokens,
               delta_cache_write_input_tokens, delta_output_tokens,
               delta_reasoning_output_tokens, delta_total_tokens
        FROM token_samples
        WHERE provider = 'codex'
          AND session_id = $session_id
          AND quality_epoch = $quality_epoch
        ORDER BY token_ordinal;
        """;
    command.Parameters.AddWithValue("$session_id", sessionId);
    command.Parameters.AddWithValue(
        "$quality_epoch",
        TelemetryRepository.CurrentQualityEpoch);
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync())
    {
        rows.Add(
            new StoredTokenRow(
                reader.IsDBNull(0) ? null : reader.GetInt64(0),
                reader.GetInt64(1) != 0,
                reader.IsDBNull(7)
                    ? null
                    : new TokenUsage(
                        reader.GetInt64(2),
                        reader.GetInt64(3),
                        reader.GetInt64(4),
                        reader.GetInt64(5),
                        reader.GetInt64(6),
                        reader.GetInt64(7))));
    }

    return rows;
}

static async Task<long> CountHistoryIssuesAsync(
    string databasePath,
    string sessionId,
    string kind)
{
    await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
        $"Data Source={databasePath}");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText =
        """
        SELECT COUNT(*)
        FROM history_backfill_issues AS issues
        INNER JOIN history_backfill_files AS files
          ON files.source_path = issues.source_path
         AND files.quality_epoch = issues.quality_epoch
        WHERE files.session_id = $session_id
          AND issues.kind = $kind
          AND issues.quality_epoch = $quality_epoch;
        """;
    command.Parameters.AddWithValue("$session_id", sessionId);
    command.Parameters.AddWithValue("$kind", kind);
    command.Parameters.AddWithValue(
        "$quality_epoch",
        TelemetryRepository.CurrentQualityEpoch);
    return Convert.ToInt64(await command.ExecuteScalarAsync());
}

static async Task<long> CountHistoryIssuesForSourceAsync(
    string databasePath,
    string sourcePath,
    string kind)
{
    await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
        $"Data Source={databasePath}");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText =
        """
        SELECT COUNT(*)
        FROM history_backfill_issues
        WHERE source_path = $source_path
          AND kind = $kind
          AND quality_epoch = $quality_epoch;
        """;
    command.Parameters.AddWithValue("$source_path", sourcePath);
    command.Parameters.AddWithValue("$kind", kind);
    command.Parameters.AddWithValue(
        "$quality_epoch",
        TelemetryRepository.CurrentQualityEpoch);
    return Convert.ToInt64(await command.ExecuteScalarAsync());
}

static void Expect(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

sealed class ToggleDenySourceTreeAccess : ISourceTreeAccess
{
    private readonly PhysicalSourceTreeAccess _inner = new();
    private readonly string _deniedDirectory;

    public ToggleDenySourceTreeAccess(string deniedDirectory)
    {
        _deniedDirectory = Path.GetFullPath(deniedDirectory);
    }

    public bool Deny { get; set; } = true;

    public IReadOnlyList<string> GetFiles(string directory, string searchPattern)
    {
        ThrowWhenDenied(directory);
        return _inner.GetFiles(directory, searchPattern);
    }

    public IReadOnlyList<string> GetDirectories(string directory)
    {
        ThrowWhenDenied(directory);
        return _inner.GetDirectories(directory);
    }

    public FileAttributes GetAttributes(string path)
    {
        return _inner.GetAttributes(path);
    }

    public FileInfo GetFileInfo(string path)
    {
        return _inner.GetFileInfo(path);
    }

    private void ThrowWhenDenied(string directory)
    {
        if (Deny
            && string.Equals(
                Path.GetFullPath(directory),
                _deniedDirectory,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Simulated path-level denial.");
        }
    }
}

sealed class CountingSourceTreeAccess : ISourceTreeAccess
{
    private readonly PhysicalSourceTreeAccess _inner = new();

    public int GetFilesCallCount { get; private set; }

    public IReadOnlyList<string> GetFiles(
        string directory,
        string searchPattern)
    {
        GetFilesCallCount++;
        return _inner.GetFiles(directory, searchPattern);
    }

    public IReadOnlyList<string> GetDirectories(string directory)
    {
        return _inner.GetDirectories(directory);
    }

    public FileAttributes GetAttributes(string path)
    {
        return _inner.GetAttributes(path);
    }

    public FileInfo GetFileInfo(string path)
    {
        return _inner.GetFileInfo(path);
    }
}

sealed class MoveDuringDiscoverySourceTreeAccess : ISourceTreeAccess
{
    private readonly PhysicalSourceTreeAccess _inner = new();
    private readonly string _sessionsRoot;
    private readonly string _source;
    private readonly string _archivedSource;
    private bool _moved;

    public MoveDuringDiscoverySourceTreeAccess(
        string sessionsRoot,
        string source,
        string archivedSource)
    {
        _sessionsRoot = Path.GetFullPath(sessionsRoot);
        _source = Path.GetFullPath(source);
        _archivedSource = Path.GetFullPath(archivedSource);
    }

    public IReadOnlyList<string> GetFiles(
        string directory,
        string searchPattern)
    {
        return _inner.GetFiles(directory, searchPattern);
    }

    public IReadOnlyList<string> GetDirectories(string directory)
    {
        if (!_moved
            && string.Equals(
                Path.GetFullPath(directory),
                _sessionsRoot,
                StringComparison.OrdinalIgnoreCase))
        {
            File.Move(_source, _archivedSource);
            _moved = true;
        }

        return _inner.GetDirectories(directory);
    }

    public FileAttributes GetAttributes(string path)
    {
        return _inner.GetAttributes(path);
    }

    public FileInfo GetFileInfo(string path)
    {
        return _inner.GetFileInfo(path);
    }
}

sealed record StoredTokenRow(
    long? TokenOrdinal,
    bool IsBaseline,
    TokenUsage? Delta);
