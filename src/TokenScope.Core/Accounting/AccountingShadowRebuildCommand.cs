using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

namespace TokenScope.Core.Accounting;

internal sealed record AccountingShadowRebuildTestHooks(
    Func<string, CancellationToken, Task>? BeforeOutputDirectoryCreateAsync = null,
    Func<string, CancellationToken, Task>? BeforeFinalManifestPublishAsync = null,
    Func<string, CancellationToken, Task>? AfterFinalProofAsync = null);

internal static class AccountingShadowRebuildCommand
{
    private const int ValidationExitCode = 2;
    private const int SourceChangedExitCode = 3;
    private const int OperationalFailureExitCode = 5;
    private const string BuildPhase = "build";
    private const string PlanKind = "tokenscope-accounting-rebuild-plan";
    private const string ShadowKind = "tokenscope-accounting-shadow-build";
    private const string ActiveOnlyScopeProof = "active_only";
    private const string CanonicalRootsScopeProof = "canonical_roots";
    private const string OperatorAttestedScopeProof =
        "operator_attested_frozen_copy";
    private const string UnattestedCopyScopeProof =
        "unattested_frozen_copy";
    private const string LegacyUnattestedScopeProof =
        "legacy_unattested";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static async Task<AccountingRebuildCommandResult> TryRunAsync(
        string[] arguments,
        TextWriter standardOutput,
        TextWriter standardError,
        CancellationToken cancellationToken)
    {
        return await TryRunAsync(
            arguments,
            standardOutput,
            standardError,
            testHooks: null,
            cancellationToken);
    }

    internal static async Task<AccountingRebuildCommandResult> TryRunAsync(
        string[] arguments,
        TextWriter standardOutput,
        TextWriter standardError,
        AccountingShadowRebuildTestHooks? testHooks,
        CancellationToken cancellationToken = default)
    {
        _ = standardError;
        ShadowBuildOptions options;
        try
        {
            options = Parse(arguments);
        }
        catch (ShadowBuildValidationException exception)
        {
            await WriteEventBestEffortAsync(
                standardOutput,
                new
                {
                    eventName = "accounting_rebuild_build_error",
                    implementedPhase = BuildPhase,
                    exitCode = ValidationExitCode,
                    errorCode = exception.ErrorCode,
                    message = exception.Message
                });
            return new AccountingRebuildCommandResult(true, ValidationExitCode);
        }

        await WriteEventBestEffortAsync(
            standardOutput,
            new
            {
                eventName = "accounting_rebuild_build_started",
                implementedPhase = BuildPhase,
                options.PlanDirectory,
                options.OutputDirectory
            });

        try
        {
            var result = await ExecuteAsync(
                options,
                testHooks,
                cancellationToken);
            await WriteEventBestEffortAsync(
                standardOutput,
                new
                {
                    eventName = "accounting_rebuild_build_completed",
                    implementedPhase = BuildPhase,
                    status = "verified",
                    result.SourceFileCount,
                    result.OldActiveExactTokens,
                    result.ShadowExactTokens,
                    result.SecondPassExactTokenDelta,
                    result.PathDuplicateTokens,
                    result.UnexplainedDecreaseTokens,
                    result.LogicalDataSha256,
                    result.ShadowDatabasePath,
                    result.AuditPath,
                    result.SummaryPath,
                    result.ShadowManifestPath
                });
            return new AccountingRebuildCommandResult(true, 0);
        }
        catch (ShadowBuildValidationException exception)
        {
            await WriteEventBestEffortAsync(
                standardOutput,
                new
                {
                    eventName = "accounting_rebuild_build_error",
                    implementedPhase = BuildPhase,
                    exitCode = ValidationExitCode,
                    errorCode = exception.ErrorCode,
                    message = exception.Message
                });
            return new AccountingRebuildCommandResult(true, ValidationExitCode);
        }
        catch (ShadowSourceChangedException exception)
        {
            await WriteEventBestEffortAsync(
                standardOutput,
                new
                {
                    eventName = "accounting_rebuild_build_error",
                    implementedPhase = BuildPhase,
                    exitCode = SourceChangedExitCode,
                    errorCode = "source_changed",
                    message = exception.Message,
                    workDirectory = options.OutputDirectory,
                    workDirectoryRetained = Directory.Exists(options.OutputDirectory),
                    retryRequiresNewWorkDirectory = true
                });
            return new AccountingRebuildCommandResult(true, SourceChangedExitCode);
        }
        catch (OperationCanceledException exception)
        {
            await WriteEventBestEffortAsync(
                standardOutput,
                new
                {
                    eventName = "accounting_rebuild_build_error",
                    implementedPhase = BuildPhase,
                    exitCode = OperationalFailureExitCode,
                    errorCode = "canceled",
                    message = "The shadow rebuild was canceled before commit.",
                    detail = exception.Message,
                    workDirectory = options.OutputDirectory,
                    workDirectoryRetained = Directory.Exists(options.OutputDirectory),
                    retryRequiresNewWorkDirectory = true
                });
            return new AccountingRebuildCommandResult(true, OperationalFailureExitCode);
        }
        catch (Exception exception) when (IsOperationalFailure(exception))
        {
            await WriteEventBestEffortAsync(
                standardOutput,
                new
                {
                    eventName = "accounting_rebuild_build_error",
                    implementedPhase = BuildPhase,
                    exitCode = OperationalFailureExitCode,
                    errorCode = "operational_failure",
                    failureType = exception.GetType().Name,
                    message = "The accounting shadow rebuild could not be verified.",
                    detail = exception.Message,
                    workDirectory = options.OutputDirectory,
                    workDirectoryRetained = Directory.Exists(options.OutputDirectory),
                    retryRequiresNewWorkDirectory = true
                });
            return new AccountingRebuildCommandResult(true, OperationalFailureExitCode);
        }
    }

    private static ShadowBuildOptions Parse(IReadOnlyList<string> arguments)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 2; index < arguments.Count; index++)
        {
            var key = arguments[index];
            if (key is not "--plan-dir" and not "--output-dir")
            {
                throw Validation(
                    key.StartsWith("--", StringComparison.Ordinal)
                        ? "unknown_option"
                        : "unexpected_argument",
                    $"Unexpected accounting-rebuild build argument '{key}'.");
            }

            if (!values.TryAdd(key, string.Empty))
            {
                throw Validation(
                    "duplicate_option",
                    $"The option '{key}' may be specified only once.");
            }

            if (index + 1 >= arguments.Count
                || arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                throw Validation(
                    "missing_option_value",
                    $"The option '{key}' requires a value.");
            }

            values[key] = arguments[++index];
        }

        var planDirectory = RequireAbsolutePath(values, "--plan-dir");
        var outputDirectory = RequireAbsolutePath(values, "--output-dir");
        if (!Directory.Exists(planDirectory))
        {
            throw Validation(
                "plan_directory_missing",
                "The plan directory must exist.");
        }

        if (File.Exists(outputDirectory) || Directory.Exists(outputDirectory))
        {
            throw Validation(
                "output_directory_exists",
                "The shadow output directory must not already exist.");
        }

        if (PathsOverlap(planDirectory, outputDirectory))
        {
            throw Validation(
                "paths_overlap",
                "The plan and shadow output directories must not overlap.");
        }

        if (PathContainsExistingReparsePoint(planDirectory)
            || PathContainsExistingReparsePoint(outputDirectory))
        {
            throw Validation(
                "reparse_path_not_supported",
                "Reparse points are not supported in shadow rebuild paths.");
        }

        if (!File.Exists(Path.Combine(planDirectory, "rebuild-manifest.json")))
        {
            throw Validation(
                "plan_manifest_missing",
                "The plan directory has no authoritative rebuild manifest.");
        }

        return new ShadowBuildOptions(planDirectory, outputDirectory);
    }

    private static async Task<ShadowBuildResult> ExecuteAsync(
        ShadowBuildOptions options,
        AccountingShadowRebuildTestHooks? testHooks,
        CancellationToken cancellationToken)
    {
        var plan = await LoadPlanAsync(options.PlanDirectory, cancellationToken);
        await VerifyPlanInputsRemainReadableAsync(
            plan,
            cancellationToken);
        if (PathsOverlap(options.OutputDirectory, plan.Manifest.SessionsRoot)
            || PathsOverlap(options.OutputDirectory, plan.Manifest.SourceDatabasePath)
            || (plan.Manifest.IdentitySessionsRoot is not null
                && PathsOverlap(
                    options.OutputDirectory,
                    plan.Manifest.IdentitySessionsRoot))
            || (plan.Manifest.ArchiveRoot is not null
                && PathsOverlap(
                    options.OutputDirectory,
                    plan.Manifest.ArchiveRoot))
            || (plan.Manifest.IdentityArchiveRoot is not null
                && PathsOverlap(
                    options.OutputDirectory,
                    plan.Manifest.IdentityArchiveRoot)))
        {
            throw Validation(
                "paths_overlap",
                "The shadow output directory must not overlap a source path.");
        }

        if (testHooks?.BeforeOutputDirectoryCreateAsync is not null)
        {
            await testHooks.BeforeOutputDirectoryCreateAsync(
                options.OutputDirectory,
                cancellationToken);
        }

        if (File.Exists(options.OutputDirectory)
            || Directory.Exists(options.OutputDirectory))
        {
            throw SourceChanged(
                "The shadow output path was occupied after validation.");
        }

        Directory.CreateDirectory(options.OutputDirectory);
        using var outputSeal = AcquireOutputDirectorySeal(
            options,
            plan,
            requireEmpty: true);
        await VerifySourceDatabaseGenerationAsync(
            plan,
            options.OutputDirectory,
            cancellationToken);
        var replayRoot = Path.Combine(options.OutputDirectory, "replay-sources");
        Directory.CreateDirectory(replayRoot);
        var replayMapPath = Path.Combine(
            options.OutputDirectory,
            "replay-source-map.jsonl");
        var replayMap = await CopySealedSourcesAsync(
            plan.SourceRecords,
            replayRoot,
            cancellationToken);
        await WriteJsonLinesAtomicallyAsync(
            replayMapPath,
            replayMap,
            cancellationToken);
        await VerifyReplayCopiesRemainSealedAsync(
            replayMap,
            cancellationToken);
        var provenanceScan =
            await AccountingCreateThreadProvenanceScanner.ScanAsync(
                replayMap.Select(
                        static record =>
                            new AccountingCreateThreadProvenanceSource(
                                record.SourceManifestIndex,
                                record.ReplayPath,
                                record.SealedLength,
                                record.CanonicalSessionId,
                                record.ContinuityFingerprint))
                    .ToArray(),
                cancellationToken);
        await VerifyReplayCopiesRemainSealedAsync(
            replayMap,
            cancellationToken);
        var independentCreateThreadProofs =
            provenanceScan.Proofs
                .Select(
                    static proof => proof with
                    {
                        SealedSourcesVerified = true
                    })
                .ToArray();
        var independentCreateThreadProofMap =
            independentCreateThreadProofs.ToDictionary(
                static proof => proof.ChildSessionId,
                static proof => proof,
                StringComparer.OrdinalIgnoreCase);
        var independentCreateThreadProofPath = Path.Combine(
            options.OutputDirectory,
            "independent-create-thread-proofs.jsonl");
        await WriteJsonLinesAtomicallyAsync(
            independentCreateThreadProofPath,
            independentCreateThreadProofs,
            cancellationToken);
        var independentCreateThreadProofSha256 =
            await ComputeSha256Async(
                independentCreateThreadProofPath,
                cancellationToken);

        var shadowDatabasePath = Path.Combine(
            options.OutputDirectory,
            "shadow.db");
        var repository = new TelemetryRepository(shadowDatabasePath);
        await repository.InitializeAsync(cancellationToken);
        var parser = new CodexEventParser();
        var ingestor = new TelemetryIngestor(parser, repository);
        await using (var collector = new CodexCollector(
                         new CodexCollectorOptions
                         {
                             SessionsRoot = replayRoot,
                             EnableFileSystemWatcher = false,
                             CaptureMessageContent = false,
                             CaptureColdMessageContent = false,
                             WarmSessionLimit = Math.Max(16, replayMap.Count),
                             ColdIndexDelayMilliseconds = 0,
                             CanRunColdIndex = static () => true
                         },
                         ingestor,
                         repository))
        {
            await collector.StartAsync(cancellationToken);
            await collector.StopAsync();
        }

        var backfill = new CodexHistoryBackfill(parser, repository);
        var backfillOptions = new HistoryBackfillOptions
        {
            SessionsRoot = replayRoot,
            Enabled = true,
            OnlyWhenIdle = false,
            MaxFilesPerBatch = 32,
            MaxBytesPerBatch = 1024 * 1024 * 1024,
            ReadChunkBytes = 64 * 1024 * 1024,
            MaxLineBytes = 16 * 1024 * 1024,
            DelayBetweenChunksMilliseconds = 0,
            MinimumFileAge = TimeSpan.Zero,
            ProvenIndependentCreateThreads =
                independentCreateThreadProofMap
        };
        var firstPass = await RunBackfillToCompletionAsync(
            backfill,
            backfillOptions,
            replayMap,
            cancellationToken);
        var firstVector = await ReadExactVectorAsync(
            shadowDatabasePath,
            TelemetryRepository.CurrentQualityEpoch,
            cancellationToken);
        var firstRowCount = await ReadExactRowCountAsync(
            shadowDatabasePath,
            TelemetryRepository.CurrentQualityEpoch,
            cancellationToken);
        var secondPassExecuted = false;
        var secondPassStatus = "skipped_incomplete_first_pass";
        var secondVectorDelta = TokenVector.Zero;
        long secondRowDelta = 0;
        if (firstPass.Completed)
        {
            var conflictsBeforeSecond = await ReadLogicalConflictOccurrencesAsync(
                shadowDatabasePath,
                cancellationToken);
            var secondPass = await backfill.RunBatchAsync(
                backfillOptions,
                isSystemIdle: true,
                cancellationToken);
            secondPassExecuted = true;
            secondPassStatus = secondPass.Status switch
            {
                HistoryBackfillBatchStatus.Complete => "complete",
                HistoryBackfillBatchStatus.NoEligibleFiles => "no_eligible_files",
                _ => "unexpected_non_complete"
            };
            if (secondPass.Status != HistoryBackfillBatchStatus.Complete)
            {
                throw new InvalidDataException(
                    "A completed shadow replay did not remain complete on its second pass.");
            }

            var secondVector = await ReadExactVectorAsync(
                shadowDatabasePath,
                TelemetryRepository.CurrentQualityEpoch,
                cancellationToken);
            var secondRowCount = await ReadExactRowCountAsync(
                shadowDatabasePath,
                TelemetryRepository.CurrentQualityEpoch,
                cancellationToken);
            var conflictsAfterSecond = await ReadLogicalConflictOccurrencesAsync(
                shadowDatabasePath,
                cancellationToken);
            secondVectorDelta = secondVector - firstVector;
            secondRowDelta = secondRowCount - firstRowCount;
            if (!secondVectorDelta.IsZero
                || secondRowDelta != 0
                || secondPass.ExactSamplesWritten != 0
                || conflictsAfterSecond != conflictsBeforeSecond)
            {
                throw new InvalidDataException(
                    "The second shadow replay changed exact accounting or conflict state.");
            }
        }

        await VerifyReplayCopiesRemainSealedAsync(
            replayMap,
            cancellationToken);
        await VerifyPlanInputsRemainReadableAsync(plan, cancellationToken);
        await VerifySourceDatabaseGenerationAsync(
            plan,
            options.OutputDirectory,
            cancellationToken);
        var replayHealth = await VerifyReplayHealthAsync(
            repository,
            shadowDatabasePath,
            replayMap,
            cancellationToken);
        var audit = await BuildAuditAsync(
            plan,
            shadowDatabasePath,
            replayMap,
            cancellationToken);
        var activationBlockers = BuildActivationBlockers(
            audit,
            replayHealth,
            plan,
            firstPass.Completed);
        var activationEligible = activationBlockers.Count == 0;

        var auditPath = Path.Combine(
            options.OutputDirectory,
            "accounting-audit.jsonl");
        await WriteJsonLinesAtomicallyAsync(
            auditPath,
            audit.Records,
            cancellationToken);
        await PersistAuditTablesAsync(
            shadowDatabasePath,
            plan.PlanManifestSha256,
            audit,
            activationEligible,
            cancellationToken);

        var integrity = await VerifyShadowIntegrityAsync(
            repository,
            shadowDatabasePath,
            cancellationToken);
        if (!string.Equals(
                integrity.QuickCheck,
                "ok",
                StringComparison.OrdinalIgnoreCase)
            || integrity.ForeignKeyViolations != 0
            || integrity.LogicalDuplicateGroups != 0
            || integrity.InvalidExactRows != 0
            || integrity.LogicalConflictGroups != 0
            || !integrity.ConservationPassed
            || !integrity.RepositoryProjectionPassed)
        {
            throw new InvalidDataException(
                "The shadow database failed integrity, uniqueness, or conservation verification. "
                + $"quickCheck={integrity.QuickCheck}; "
                + $"foreignKeys={integrity.ForeignKeyViolations}; "
                + $"logicalDuplicates={integrity.LogicalDuplicateGroups}; "
                + $"invalidExactRows={integrity.InvalidExactRows}; "
                + $"logicalConflicts={integrity.LogicalConflictGroups}; "
                + $"conservation={integrity.ConservationPassed}; "
                + $"repositoryProjection={integrity.RepositoryProjectionPassed}.");
        }

        await CheckpointAndCloseShadowAsync(
            repository,
            shadowDatabasePath,
            cancellationToken);
        await VerifySealedShadowDatabaseAsync(
            shadowDatabasePath,
            cancellationToken);
        var logicalDataSha256 = await ComputeLogicalDataSha256Async(
            shadowDatabasePath,
            cancellationToken);
        EnsureNoDatabaseSidecars(shadowDatabasePath);
        var summaryPath = Path.Combine(
            options.OutputDirectory,
            "build-summary.json");
        var summary = new ShadowBuildSummary(
            FormatVersion: 3,
            Status: activationEligible
                ? "verified_candidate"
                : "partial_candidate",
            Authoritative: false,
            RequiresArtifact: "shadow-manifest.json",
            ActivationEligible: activationEligible,
            ActivationBlockers: activationBlockers,
            SourceScope: GetSourceScopeLabel(
                plan.Manifest.SourceScopeProof),
            SourceScopeProof: plan.Manifest.SourceScopeProof
                              ?? LegacyUnattestedScopeProof,
            ReplayHealthPassed: replayHealth.Passed,
            ReplayCheckpointCount: replayHealth.CheckpointCount,
            ReplayDegradedFileCount: replayHealth.DegradedFileCount,
            ReplayUnprovenGapFileCount:
                replayHealth.UnprovenGapFileCount,
            ReplaySuffixPendingFileCount:
                replayHealth.SuffixPendingFileCount,
            RequiresLiveGenerationCheck: true,
            SourceFileCount: replayMap.Count,
            IndependentCreateThreadCandidateCount:
                provenanceScan.CandidateChildCount,
            IndependentCreateThreadProofCount:
                independentCreateThreadProofs.Length,
            IndependentCreateThreadRejectedCandidateCount:
                provenanceScan.RejectedCandidateCount,
            IndependentCreateThreadConflictCount:
                provenanceScan.ConflictCount,
            IndependentCreateThreadProofPath:
                independentCreateThreadProofPath,
            IndependentCreateThreadProofSha256:
                independentCreateThreadProofSha256,
            FirstPassReplayCompleted: firstPass.Completed,
            FirstPassTerminalStatus: firstPass.TerminalStatus,
            FirstPassCoveragePercent: firstPass.CoveragePercent,
            FirstPassBatchCount: firstPass.Batches,
            FirstPassExactSamplesChanged: firstPass.ExactSamplesWritten,
            FirstPassExactTokens: firstVector.Total,
            SecondPassExecuted: secondPassExecuted,
            SecondPassStatus: secondPassStatus,
            SecondPassExactTokenDelta: secondVectorDelta.Total,
            SecondPassExactRowDelta: secondRowDelta,
            OldActiveExactTokens: audit.OldActiveExact.Total,
            ShadowExactTokens: audit.ShadowExact.Total,
            PathDuplicateTokens: audit.PathDuplicate.Total,
            ForkBaselineTokens: audit.ForkBaseline.Total,
            LegacyBaselineTokens: audit.LegacyBaseline.Total,
            ConservativeUnknownTokens: audit.ConservativeUnknown.Total,
            RecoveredExactTokens: audit.RecoveredExact.Total,
            UnexplainedDecreaseTokens: Math.Max(0, audit.Unexplained.Total),
            OldActiveExact: audit.OldActiveExact,
            ShadowExact: audit.ShadowExact,
            PathDuplicate: audit.PathDuplicate,
            ForkBaseline: audit.ForkBaseline,
            LegacyBaseline: audit.LegacyBaseline,
            ConservativeUnknown: audit.ConservativeUnknown,
            RecoveredExact: audit.RecoveredExact,
            Unexplained: audit.Unexplained,
            AuditNewAllocation: audit.AuditNewAllocation,
            QuickCheck: integrity.QuickCheck,
            ForeignKeyViolations: integrity.ForeignKeyViolations,
            LogicalDuplicateGroups: integrity.LogicalDuplicateGroups,
            InvalidExactRows: integrity.InvalidExactRows,
            LogicalConflictGroups: integrity.LogicalConflictGroups,
            ConservationPassed: integrity.ConservationPassed,
            RepositoryProjectionPassed: integrity.RepositoryProjectionPassed,
            LogicalDataSha256: logicalDataSha256);
        await WriteJsonAtomicallyAsync(
            summaryPath,
            summary,
            cancellationToken);

        if (!activationEligible)
        {
            throw new InvalidDataException(
                $"The shadow candidate is not activation eligible: {string.Join(", ", activationBlockers)}.");
        }

        await VerifyPlanInputsRemainReadableAsync(plan, cancellationToken);
        var shadowDatabaseSha256 = await ComputeSha256Async(
            shadowDatabasePath,
            cancellationToken);
        var replayMapSha256 = await ComputeSha256Async(
            replayMapPath,
            cancellationToken);
        var auditSha256 = await ComputeSha256Async(
            auditPath,
            cancellationToken);
        var summarySha256 = await ComputeSha256Async(
            summaryPath,
            cancellationToken);
        var shadowManifestPath = Path.Combine(
            options.OutputDirectory,
            "shadow-manifest.json");
        var shadowManifest = new ShadowBuildManifest(
            FormatVersion: 3,
            Kind: ShadowKind,
            ImplementedPhase: BuildPhase,
            Status: "verified",
            Authoritative: true,
            ActivationEligible: true,
            ActivationScope: "sealed_plan_snapshot",
            SourceScopeProof: plan.Manifest.SourceScopeProof
                              ?? LegacyUnattestedScopeProof,
            RequiresLiveGenerationCheck: true,
            SourcePlanManifestSha256: plan.PlanManifestSha256,
            SourceBackupLogicalSnapshotSha256:
                plan.Manifest.BackupLogicalSnapshotSha256,
            SourceManifestSha256: plan.Manifest.SourceManifestSha256,
            SourceFileCount: replayMap.Count,
            ShadowDatabasePath: shadowDatabasePath,
            ShadowDatabaseSha256: shadowDatabaseSha256,
            ReplaySourceMapPath: replayMapPath,
            ReplaySourceMapSha256: replayMapSha256,
            IndependentCreateThreadProofPath:
                independentCreateThreadProofPath,
            IndependentCreateThreadProofSha256:
                independentCreateThreadProofSha256,
            AuditPath: auditPath,
            AuditSha256: auditSha256,
            SummaryPath: summaryPath,
            SummarySha256: summarySha256,
            LogicalDataSha256: logicalDataSha256,
            ShadowWalBytes: 0);
        await PublishShadowManifestAsync(
            shadowManifestPath,
            shadowManifest,
            candidateManifestPath => AcquireFinalCommitLease(
                replayMap,
                new[]
                {
                    shadowDatabasePath,
                    replayMapPath,
                    independentCreateThreadProofPath,
                    auditPath,
                    summaryPath
                },
                candidateManifestPath),
            async sealCancellationToken =>
            {
                AcquireOutputDirectorySeal(
                    options,
                    plan,
                    requireEmpty: false).Dispose();
                await VerifyPlanInputsRemainReadableAsync(
                    plan,
                    sealCancellationToken);
                await VerifySourceDatabaseGenerationAsync(
                    plan,
                    options.OutputDirectory,
                    sealCancellationToken);
                await VerifyReplayCopiesRemainSealedAsync(
                    replayMap,
                    sealCancellationToken);
                EnsureNoDatabaseSidecars(shadowDatabasePath);
                await VerifyArtifactHashAsync(
                    shadowDatabasePath,
                    shadowManifest.ShadowDatabaseSha256,
                    sealCancellationToken);
                await VerifyArtifactHashAsync(
                    replayMapPath,
                    shadowManifest.ReplaySourceMapSha256,
                    sealCancellationToken);
                await VerifyArtifactHashAsync(
                    independentCreateThreadProofPath,
                    shadowManifest
                        .IndependentCreateThreadProofSha256,
                    sealCancellationToken);
                await VerifyArtifactHashAsync(
                    auditPath,
                    shadowManifest.AuditSha256,
                    sealCancellationToken);
                await VerifyArtifactHashAsync(
                    summaryPath,
                    shadowManifest.SummarySha256,
                    sealCancellationToken);
                await VerifySealedShadowDatabaseAsync(
                    shadowDatabasePath,
                    sealCancellationToken);
                var sealedLogicalSha256 =
                    await ComputeLogicalDataSha256Async(
                        shadowDatabasePath,
                        sealCancellationToken);
                if (!string.Equals(
                        sealedLogicalSha256,
                        shadowManifest.LogicalDataSha256,
                        StringComparison.Ordinal))
                {
                    throw SourceChanged(
                        "The shadow database logical data changed during final sealing.");
                }
            },
            testHooks,
            cancellationToken);

        return new ShadowBuildResult(
            replayMap.Count,
            audit.OldActiveExact.Total,
            audit.ShadowExact.Total,
            secondVectorDelta.Total,
            audit.PathDuplicate.Total,
            Math.Max(0, audit.Unexplained.Total),
            logicalDataSha256,
            shadowDatabasePath,
            auditPath,
            summaryPath,
            shadowManifestPath);
    }

    private static async Task<LoadedPlan> LoadPlanAsync(
        string planDirectory,
        CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(
            planDirectory,
            "rebuild-manifest.json");
        if (PathContainsExistingReparsePoint(manifestPath))
        {
            throw Validation(
                "reparse_path_not_supported",
                "The plan manifest path contains an unsupported reparse point.");
        }

        byte[] manifestBytes;
        AccountingRebuildPlanArtifact manifest;
        try
        {
            manifestBytes = await File.ReadAllBytesAsync(
                manifestPath,
                cancellationToken);
            manifest = JsonSerializer.Deserialize<AccountingRebuildPlanArtifact>(
                           manifestBytes,
                           JsonOptions)
                       ?? throw new JsonException("The plan manifest is empty.");
        }
        catch (JsonException exception)
        {
            throw Validation(
                "plan_manifest_invalid",
                $"The rebuild manifest is not valid JSON: {exception.Message}");
        }

        if (manifest.FormatVersion is not 2 and not 3 and not 4
            and not 5 and not 6
            || !string.Equals(manifest.Kind, PlanKind, StringComparison.Ordinal)
            || !string.Equals(
                manifest.ImplementedPhase,
                "plan",
                StringComparison.Ordinal)
            || manifest.SchemaVersion
                > TelemetryRepository.CurrentSchemaVersion)
        {
            throw Validation(
                "plan_manifest_contract_mismatch",
                "The rebuild manifest does not use the supported plan contract.");
        }

        var identitySessionsRoot = manifest.FormatVersion >= 4
            ? manifest.IdentitySessionsRoot
            : manifest.SessionsRoot;
        var identityArchiveRoot = manifest.FormatVersion >= 5
            ? manifest.IdentityArchiveRoot
            : manifest.ArchiveRoot;
        var sourceScopeProof = manifest.FormatVersion >= 6
            ? manifest.SourceScopeProof
            : manifest.ArchiveRoot is null
                ? ActiveOnlyScopeProof
                : LegacyUnattestedScopeProof;
        if (!Path.IsPathFullyQualified(manifest.SessionsRoot)
            || !Directory.Exists(manifest.SessionsRoot)
            || (manifest.ArchiveRoot is not null
                && (!Path.IsPathFullyQualified(manifest.ArchiveRoot)
                    || !Directory.Exists(manifest.ArchiveRoot)))
            || identitySessionsRoot is null
            || !Path.IsPathFullyQualified(identitySessionsRoot)
            || !Directory.Exists(identitySessionsRoot)
            || (manifest.ArchiveRoot is not null
                && (identityArchiveRoot is null
                    || !Path.IsPathFullyQualified(identityArchiveRoot)
                    || !Directory.Exists(identityArchiveRoot)))
            || PathContainsExistingReparsePoint(manifest.SessionsRoot)
            || (manifest.ArchiveRoot is not null
                && PathContainsExistingReparsePoint(
                    manifest.ArchiveRoot))
            || PathContainsExistingReparsePoint(identitySessionsRoot)
            || (identityArchiveRoot is not null
                && PathContainsExistingReparsePoint(
                    identityArchiveRoot)))
        {
            throw Validation(
                "plan_source_root_invalid",
                "A sealed plan source root is missing, relative, or contains a reparse point.");
        }

        if (!IsSourceScopeContractValid(
                manifest,
                identitySessionsRoot,
                identityArchiveRoot,
                sourceScopeProof))
        {
            throw Validation(
                "plan_source_scope_contract_mismatch",
                "The plan source-scope proof does not match its physical and identity roots.");
        }

        var expectedBackupPath = Path.Combine(
            planDirectory,
            "source-backup.db");
        var expectedSourceManifestPath = Path.Combine(
            planDirectory,
            "source-manifest.jsonl");
        if (!PathsEqual(expectedBackupPath, manifest.BackupPath)
            || !PathsEqual(
                expectedSourceManifestPath,
                manifest.SourceManifestPath))
        {
            throw Validation(
                "plan_artifact_path_mismatch",
                "The plan manifest references artifacts outside its plan directory.");
        }

        if (!File.Exists(expectedBackupPath)
            || !File.Exists(expectedSourceManifestPath))
        {
            throw Validation(
                "plan_artifact_missing",
                "A referenced plan artifact is missing.");
        }

        EnsureNoDatabaseSidecars(expectedBackupPath);
        if (PathContainsExistingReparsePoint(expectedBackupPath)
            || PathContainsExistingReparsePoint(expectedSourceManifestPath))
        {
            throw Validation(
                "reparse_path_not_supported",
                "A referenced plan artifact contains an unsupported reparse point.");
        }

        var planManifestSha256 = Convert.ToHexString(
                SHA256.HashData(manifestBytes))
            .ToLowerInvariant();
        var backupSha256 = await ComputeSha256Async(
            expectedBackupPath,
            cancellationToken);
        var sourceManifestBytes = await File.ReadAllBytesAsync(
            expectedSourceManifestPath,
            cancellationToken);
        var sourceManifestSha256 = Convert.ToHexString(
                SHA256.HashData(sourceManifestBytes))
            .ToLowerInvariant();
        if (!string.Equals(
                backupSha256,
                manifest.BackupLogicalSnapshotSha256,
                StringComparison.Ordinal)
            || !string.Equals(
                sourceManifestSha256,
                manifest.SourceManifestSha256,
                StringComparison.Ordinal))
        {
            throw Validation(
                "plan_artifact_hash_mismatch",
                "A plan artifact does not match its sealed hash.");
        }

        var records = new List<AccountingRebuildSourceArtifact>();
        var seenPaths = new HashSet<string>(PathComparer);
        var seenMetadataSessionIds = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var line in DecodeJsonLines(
                     sourceManifestBytes,
                     "source manifest"))
        {
            AccountingRebuildSourceArtifact record;
            try
            {
                record = JsonSerializer.Deserialize<AccountingRebuildSourceArtifact>(
                             line,
                             JsonOptions)
                         ?? throw new JsonException("A source record is empty.");
            }
            catch (JsonException exception)
            {
                throw Validation(
                    "source_manifest_invalid",
                    $"A source record is invalid: {exception.Message}");
            }

            var fullRecordPath = Path.IsPathFullyQualified(record.Path)
                ? Path.GetFullPath(record.Path)
                : string.Empty;
            var sourceKind = manifest.FormatVersion == 2
                ? "active"
                : record.SourceKind?.Trim().ToLowerInvariant();
            var originalSourcePath = manifest.FormatVersion == 2
                ? fullRecordPath
                : record.OriginalSourcePath is not null
                  && Path.IsPathFullyQualified(record.OriginalSourcePath)
                    ? record.OriginalSourcePath
                    : null;
            var isActive = string.Equals(
                sourceKind,
                "active",
                StringComparison.Ordinal);
            var isMappedActive = string.Equals(
                sourceKind,
                "active_mapped",
                StringComparison.Ordinal);
            var isMappedArchive = string.Equals(
                sourceKind,
                "archive_mapped",
                StringComparison.Ordinal);
            var isUnmappedArchive = string.Equals(
                sourceKind,
                "archive_unmapped",
                StringComparison.Ordinal);
            var physicalBelongsToRoot =
                isActive || isMappedActive
                    ? IsSameOrDescendant(
                        fullRecordPath,
                        manifest.SessionsRoot)
                    : manifest.ArchiveRoot is not null
                      && IsSameOrDescendant(
                          fullRecordPath,
                          manifest.ArchiveRoot);
            var originalPathContractValid =
                isActive
                    ? originalSourcePath is not null
                      && PathsEqual(
                          originalSourcePath,
                          fullRecordPath)
                    : isMappedActive
                        ? originalSourcePath is not null
                          && IsSameOrDescendant(
                              originalSourcePath,
                              identitySessionsRoot)
                    : isMappedArchive
                        ? originalSourcePath is not null
                          && IsSameOrDescendant(
                              originalSourcePath,
                              identitySessionsRoot)
                        : isUnmappedArchive
                          && originalSourcePath is null;
            var metadataIdentityContractValid =
                manifest.FormatVersion < 6
                || record.MetadataSessionId is not null
                   && Guid.TryParseExact(
                       record.MetadataSessionId,
                       "D",
                       out _)
                   && record.CanonicalSessionId is not null
                   && string.Equals(
                       record.MetadataSessionId,
                       record.CanonicalSessionId,
                       StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(fullRecordPath)
                || record.Length < 0
                || !SourceContinuityFingerprint.IsVersion2(
                    record.ContinuityFingerprint)
                || !string.Equals(
                    Path.GetExtension(fullRecordPath),
                    ".jsonl",
                    StringComparison.OrdinalIgnoreCase)
                 || !physicalBelongsToRoot
                 || !originalPathContractValid
                 || !metadataIdentityContractValid
                 || manifest.FormatVersion >= 6
                    && !seenMetadataSessionIds.Add(
                        record.MetadataSessionId!)
                 || !seenPaths.Add(fullRecordPath))
            {
                throw Validation(
                    "source_manifest_contract_mismatch",
                    "A source record must have a unique metadata session identity and a unique absolute JSONL path under the sealed sessions root with a valid fingerprint.");
            }

            records.Add(
                record with
                {
                    Path = fullRecordPath,
                    OriginalSourcePath = originalSourcePath,
                    SourceKind = sourceKind
                });
        }

        if (records.Count != manifest.SourceFileCount)
        {
            throw Validation(
                "source_manifest_count_mismatch",
                "The source manifest count does not match the rebuild manifest.");
        }

        return new LoadedPlan(
            manifest with
            {
                IdentitySessionsRoot = identitySessionsRoot,
                IdentityArchiveRoot = identityArchiveRoot,
                SourceScopeProof = sourceScopeProof
            },
            records,
            manifestPath,
            planManifestSha256);
    }

    private static async Task<IReadOnlyList<ReplaySourceMapRecord>>
        CopySealedSourcesAsync(
            IReadOnlyList<AccountingRebuildSourceArtifact> records,
            string replayRoot,
            CancellationToken cancellationToken)
    {
        var result = new List<ReplaySourceMapRecord>(records.Count);
        for (var index = 0; index < records.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = records[index];
            var destinationDirectory = Path.Combine(
                replayRoot,
                index.ToString("D8"));
            Directory.CreateDirectory(destinationDirectory);
            var destinationPath = Path.Combine(
                destinationDirectory,
                Path.GetFileName(record.Path));
            var before = new FileInfo(record.Path);
            before.Refresh();
            if (!before.Exists || before.Length < record.Length)
            {
                throw SourceChanged(
                    "A planned JSONL source disappeared or shrank before shadow replay.");
            }

            await VerifySourcePrefixAsync(record, cancellationToken);
            await CopyPrefixAsync(
                record.Path,
                destinationPath,
                record.Length,
                cancellationToken);
            File.SetLastWriteTimeUtc(
                destinationPath,
                record.Mtime.UtcDateTime);
            var copiedFingerprint =
                await SourceContinuityFingerprint.ComputeAsync(
                    destinationPath,
                    record.Length,
                    cancellationToken);
            if (!string.Equals(
                    copiedFingerprint,
                    record.ContinuityFingerprint,
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "A replay copy does not match its sealed source fingerprint.");
            }

            await VerifySourcePrefixAsync(record, cancellationToken);
            var after = new FileInfo(record.Path);
            after.Refresh();
            result.Add(
                new ReplaySourceMapRecord(
                    SourceManifestIndex: index,
                    SourcePath: record.Path,
                    OriginalSourcePath: record.OriginalSourcePath,
                    SourceKind: record.SourceKind ?? "active",
                    ReplayPath: destinationPath,
                    SealedLength: record.Length,
                    ObservedLength: after.Length,
                    IgnoredSuffixBytes: Math.Max(0, after.Length - record.Length),
                    Mtime: record.Mtime,
                    CanonicalSessionId: record.CanonicalSessionId,
                    ContinuityFingerprint: record.ContinuityFingerprint));
        }

        return result;
    }

    private static async Task VerifyReplayCopiesRemainSealedAsync(
        IReadOnlyList<ReplaySourceMapRecord> replayMap,
        CancellationToken cancellationToken)
    {
        foreach (var record in replayMap)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PathContainsExistingReparsePoint(record.ReplayPath))
            {
                throw SourceChanged(
                    "A replay JSONL path became a reparse point.");
            }

            var before = new FileInfo(record.ReplayPath);
            before.Refresh();
            if (!before.Exists || before.Length != record.SealedLength)
            {
                throw SourceChanged(
                    "A replay JSONL copy changed length after collection.");
            }

            SourceContinuityVerification verification;
            try
            {
                verification = await SourceContinuityFingerprint.VerifyAsync(
                    record.ReplayPath,
                    record.SealedLength,
                    record.ContinuityFingerprint,
                    verifyAllBlocks: true,
                    cancellationToken);
            }
            catch (EndOfStreamException)
            {
                throw SourceChanged(
                    "A replay JSONL copy changed while it was verified.");
            }
            catch (Exception exception) when (
                exception is FileNotFoundException
                    or DirectoryNotFoundException)
            {
                throw SourceChanged(
                    "A replay JSONL copy disappeared while it was verified.");
            }

            var after = new FileInfo(record.ReplayPath);
            after.Refresh();
            if (!verification.IsMatch
                || !after.Exists
                || after.Length != record.SealedLength)
            {
                throw SourceChanged(
                    "A replay JSONL copy no longer matches its sealed fingerprint.");
            }
        }
    }

    private static IDisposable AcquireFinalCommitLease(
        IReadOnlyList<ReplaySourceMapRecord> replayMap,
        IReadOnlyList<string> authoritativeArtifactPaths,
        string candidateManifestPath)
    {
        var paths = replayMap
            .Select(static record => record.ReplayPath)
            .Concat(authoritativeArtifactPaths)
            .Append(candidateManifestPath)
            .Distinct(PathComparer)
            .OrderBy(static path => path, PathComparer)
            .ToArray();
        var leases = new List<IDisposable>(paths.Length);
        try
        {
            foreach (var path in paths)
            {
                if (PathContainsExistingReparsePoint(path))
                {
                    throw SourceChanged(
                        "An authoritative shadow artifact became a reparse point before final commit.");
                }

                if (OperatingSystem.IsWindows())
                {
                    var shareMode = FileShareRead;
                    var handle = CreateFileW(
                        Path.GetFullPath(path),
                        GenericRead,
                        shareMode,
                        IntPtr.Zero,
                        OpenExisting,
                        0,
                        IntPtr.Zero);
                    if (handle.IsInvalid)
                    {
                        var error = Marshal.GetLastWin32Error();
                        handle.Dispose();
                        throw SourceChanged(
                            $"An authoritative shadow artifact could not be write-sealed for final commit (Win32 {error}).");
                    }

                    leases.Add(handle);
                }
                else
                {
                    var shareMode = FileShare.Read;
                    if (PathsEqual(path, candidateManifestPath))
                    {
                        shareMode |= FileShare.Delete;
                    }

                    leases.Add(
                        new FileStream(
                            path,
                            FileMode.Open,
                            FileAccess.Read,
                            shareMode));
                }
            }

            return new CompositeLease(leases);
        }
        catch
        {
            foreach (var lease in leases)
            {
                lease.Dispose();
            }

            throw;
        }
    }

    private static async Task CopyPrefixAsync(
        string sourcePath,
        string destinationPath,
        long length,
        CancellationToken cancellationToken)
    {
        await using var source = SharedJsonlReader.OpenShared(sourcePath);
        await using var destination = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.WriteThrough);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long remaining = length;
            while (remaining > 0)
            {
                var requested = checked(
                    (int)Math.Min(remaining, buffer.Length));
                var read = await source.ReadAsync(
                    buffer.AsMemory(0, requested),
                    cancellationToken);
                if (read == 0)
                {
                    throw SourceChanged(
                        "A planned JSONL source shrank while its replay prefix was copied.");
                }

                await destination.WriteAsync(
                    buffer.AsMemory(0, read),
                    cancellationToken);
                remaining -= read;
            }

            await destination.FlushAsync(cancellationToken);
            destination.Flush(flushToDisk: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task VerifySourcePrefixAsync(
        AccountingRebuildSourceArtifact record,
        CancellationToken cancellationToken,
        bool requireExactLength = false)
    {
        if (PathContainsExistingReparsePoint(record.Path))
        {
            throw SourceChanged(
                "A planned JSONL source path became a reparse point.");
        }

        var before = new FileInfo(record.Path);
        before.Refresh();
        var requiresExactLength =
            requireExactLength
            || !string.Equals(
                record.SourceKind,
                "active",
                StringComparison.Ordinal);
        if (!before.Exists
            || before.Length < record.Length
            || (requiresExactLength
                && before.Length != record.Length))
        {
            throw SourceChanged(
                requiresExactLength
                    ? "A planned JSONL source changed length."
                    : "A planned JSONL source disappeared or shrank.");
        }

        SourceContinuityVerification verification;
        try
        {
            verification = await SourceContinuityFingerprint.VerifyAsync(
                record.Path,
                record.Length,
                record.ContinuityFingerprint,
                verifyAllBlocks: true,
                cancellationToken);
        }
        catch (EndOfStreamException)
        {
            throw SourceChanged(
                "A planned JSONL source changed while it was verified.");
        }
        catch (Exception exception) when (
            exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw SourceChanged(
                "A planned JSONL source disappeared while it was verified.");
        }

        var after = new FileInfo(record.Path);
        after.Refresh();
        if (!verification.IsMatch
            || !after.Exists
            || after.Length < record.Length
            || (requiresExactLength
                && after.Length != record.Length))
        {
            throw SourceChanged(
                "A planned JSONL source prefix no longer matches the sealed generation.");
        }
    }

    private static async Task VerifyPlanInputsRemainReadableAsync(
        LoadedPlan plan,
        CancellationToken cancellationToken)
    {
        VerifyPlanSourceSetUnchanged(plan);
        EnsureNoDatabaseSidecars(plan.Manifest.BackupPath);
        var backupSha256 = await ComputeSha256Async(
            plan.Manifest.BackupPath,
            cancellationToken);
        var sourceManifestSha256 = await ComputeSha256Async(
            plan.Manifest.SourceManifestPath,
            cancellationToken);
        var planManifestSha256 = await ComputeSha256Async(
            plan.PlanManifestPath,
            cancellationToken);
        if (!string.Equals(
                backupSha256,
                plan.Manifest.BackupLogicalSnapshotSha256,
                StringComparison.Ordinal)
            || !string.Equals(
                sourceManifestSha256,
                plan.Manifest.SourceManifestSha256,
                StringComparison.Ordinal)
            || !string.Equals(
                planManifestSha256,
                plan.PlanManifestSha256,
                StringComparison.Ordinal))
        {
            throw SourceChanged(
                "A sealed plan artifact changed during shadow replay.");
        }

        foreach (var record in plan.SourceRecords)
        {
            await VerifySourcePrefixAsync(
                record,
                cancellationToken,
                requireExactLength: true);
        }
    }

    private static async Task VerifySourceDatabaseGenerationAsync(
        LoadedPlan plan,
        string scratchDirectory,
        CancellationToken cancellationToken)
    {
        var snapshotPath = Path.Combine(
            scratchDirectory,
            $".source-generation-{Guid.NewGuid():N}.db");
        try
        {
            await using (var source = new SqliteConnection(
                             CreateReadOnlyConnectionString(
                                 plan.Manifest.SourceDatabasePath)))
            await using (var destination = new SqliteConnection(
                             new SqliteConnectionStringBuilder
                             {
                                 DataSource = snapshotPath,
                                 Mode = SqliteOpenMode.ReadWriteCreate,
                                 Pooling = false,
                                 DefaultTimeout = 10
                             }.ToString()))
            {
                await source.OpenAsync(cancellationToken);
                await destination.OpenAsync(cancellationToken);
                source.BackupDatabase(destination);
                await using (var checkpoint = destination.CreateCommand())
                {
                    checkpoint.CommandText =
                        "PRAGMA wal_checkpoint(TRUNCATE);";
                    await using var reader =
                        await checkpoint.ExecuteReaderAsync(
                            cancellationToken);
                    if (!await reader.ReadAsync(cancellationToken)
                        || reader.GetInt64(0) != 0
                        || reader.GetInt64(1) != reader.GetInt64(2))
                    {
                        throw new InvalidDataException(
                            "The current source database snapshot could not be fully checkpointed.");
                    }
                }

                await using (var journalMode =
                             destination.CreateCommand())
                {
                    journalMode.CommandText =
                        "PRAGMA journal_mode=DELETE;";
                    var mode = Convert.ToString(
                        await journalMode.ExecuteScalarAsync(
                            cancellationToken));
                    if (!string.Equals(
                            mode,
                            "delete",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            "The current source database snapshot could not be sealed.");
                    }
                }
            }

            SqliteConnection.ClearAllPools();
            EnsureNoDatabaseSidecars(snapshotPath);
            var currentSnapshotSha256 = await ComputeSha256Async(
                snapshotPath,
                cancellationToken);
            if (!string.Equals(
                    currentSnapshotSha256,
                    plan.Manifest.BackupLogicalSnapshotSha256,
                    StringComparison.Ordinal))
            {
                throw SourceChanged(
                    "The source database logical generation changed after the plan was sealed.");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteFile(snapshotPath);
            TryDeleteFile($"{snapshotPath}-wal");
            TryDeleteFile($"{snapshotPath}-shm");
            TryDeleteFile($"{snapshotPath}-journal");
        }
    }

    private static void VerifyPlanSourceSetUnchanged(LoadedPlan plan)
    {
        var actual = EnumerateJsonlSourcePathsOrChanged(
                plan.Manifest.SessionsRoot)
            .Concat(
                plan.Manifest.ArchiveRoot is null
                    ? []
                    : EnumerateJsonlSourcePathsOrChanged(
                        plan.Manifest.ArchiveRoot))
            .OrderBy(static path => path, PathComparer)
            .ToArray();
        var expected = plan.SourceRecords
            .Select(static record => record.Path)
            .OrderBy(static path => path, PathComparer)
            .ToArray();
        if (!expected.SequenceEqual(actual, PathComparer))
        {
            throw SourceChanged(
                "The active or archive JSONL source set changed after the plan was sealed.");
        }
    }

    private static IReadOnlyList<string> EnumerateJsonlSourcePathsOrChanged(
        string root)
    {
        try
        {
            var result = new List<string>();
            var pending = new Stack<string>();
            pending.Push(Path.GetFullPath(root));
            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                foreach (var entry in Directory.EnumerateFileSystemEntries(
                             directory,
                             "*",
                             SearchOption.TopDirectoryOnly))
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        throw SourceChanged(
                            "A source root gained an unsupported reparse point.");
                    }

                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push(Path.GetFullPath(entry));
                    }
                    else if (string.Equals(
                                 Path.GetExtension(entry),
                                 ".jsonl",
                                 StringComparison.OrdinalIgnoreCase))
                    {
                        result.Add(Path.GetFullPath(entry));
                    }
                }
            }

            return result;
        }
        catch (ShadowSourceChangedException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or NotSupportedException)
        {
            throw SourceChanged(
                "A sealed source root could not be re-enumerated.");
        }
    }

    private static async Task<BackfillRunSummary> RunBackfillToCompletionAsync(
        CodexHistoryBackfill backfill,
        HistoryBackfillOptions options,
        IReadOnlyList<ReplaySourceMapRecord> sources,
        CancellationToken cancellationToken)
    {
        var totalBytes = sources.Sum(static source => source.SealedLength);
        var byteBatches = Math.Max(
            1L,
            (totalBytes + options.MaxBytesPerBatch - 1L)
            / options.MaxBytesPerBatch);
        var maximumBatches = checked(
            (int)Math.Min(
                int.MaxValue,
                byteBatches * 3L + sources.Count * 4L + 16L));
        long exactSamplesWritten = 0;
        var stalledBatches = 0;
        double previousCoverage = -1;
        for (var batchIndex = 0; batchIndex < maximumBatches; batchIndex++)
        {
            var batch = await backfill.RunBatchAsync(
                options,
                isSystemIdle: true,
                cancellationToken);
            exactSamplesWritten += batch.ExactSamplesWritten;
            if (batch.Status == HistoryBackfillBatchStatus.Complete)
            {
                return new BackfillRunSummary(
                    batchIndex + 1,
                    exactSamplesWritten,
                    batch.CoveragePercent,
                    Completed: true,
                    TerminalStatus: "complete");
            }

            var progressed = batch.FilesCompleted > 0
                             || batch.ExactSamplesWritten > 0
                             || batch.CoveragePercent > previousCoverage;
            stalledBatches = progressed ? 0 : stalledBatches + 1;
            previousCoverage = Math.Max(
                previousCoverage,
                batch.CoveragePercent);
            if (batch.Status == HistoryBackfillBatchStatus.NoEligibleFiles)
            {
                return new BackfillRunSummary(
                    batchIndex + 1,
                    exactSamplesWritten,
                    batch.CoveragePercent,
                    Completed: false,
                    TerminalStatus: "no_eligible_files");
            }

            if (stalledBatches >= 2)
            {
                return new BackfillRunSummary(
                    batchIndex + 1,
                    exactSamplesWritten,
                    batch.CoveragePercent,
                    Completed: false,
                    TerminalStatus: "stalled");
            }
        }

        return new BackfillRunSummary(
            maximumBatches,
            exactSamplesWritten,
            previousCoverage,
            Completed: false,
            TerminalStatus: "progress_bound_exceeded");
    }

    private static async Task<AuditResult> BuildAuditAsync(
        LoadedPlan plan,
        string shadowDatabasePath,
        IReadOnlyList<ReplaySourceMapRecord> replayMap,
        CancellationToken cancellationToken)
    {
        var oldRows = await ReadAccountingRowsAsync(
            plan.Manifest.BackupPath,
            cancellationToken);
        var newRows = await ReadAccountingRowsAsync(
            shadowDatabasePath,
            cancellationToken);
        var newExactRows = newRows
            .Where(
                static row =>
                    row.QualityEpoch == TelemetryRepository.CurrentQualityEpoch
                    && !row.IsBaseline)
            .ToArray();
        var newByLogical = newExactRows
            .Where(static row => !string.IsNullOrWhiteSpace(row.LogicalEventKey))
            .GroupBy(
                row => $"{row.Provider}\u001f{row.LogicalEventKey}",
                StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.ToArray(),
                StringComparer.Ordinal);
        var rawReplayEvidence = await BuildRawReplayEvidenceAsync(
            oldRows,
            newExactRows,
            shadowDatabasePath,
            replayMap,
            cancellationToken);
        var replayByPath = replayMap.ToDictionary(
            static item => item.ReplayPath,
            static item => item,
            PathComparer);
        var records = new List<AuditRecord>(
            oldRows.Count + newExactRows.Length);
        var matchedNew = new HashSet<string>(StringComparer.Ordinal);
        var oldActive = TokenVector.Zero;
        var pathDuplicate = TokenVector.Zero;
        var forkBaseline = TokenVector.Zero;
        var legacyBaseline = TokenVector.Zero;
        var conservativeUnknown = TokenVector.Zero;
        var allocationSources =
            new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var old in oldRows.OrderBy(static row => row.EventKey, StringComparer.Ordinal))
        {
            var isOldActiveExact =
                old.QualityEpoch == TelemetryRepository.CurrentQualityEpoch
                && !old.IsBaseline;
            if (isOldActiveExact)
            {
                oldActive += old.Delta;
            }

            AccountingRow? matched = null;
            RawReplayEvidence? rawEvidence = null;
            if (isOldActiveExact)
            {
                matched = FindUniqueLogicalMatch(old, newByLogical);
                var rawKey = old.RawEventKey ?? old.EventKey;
                if (matched is null
                    && rawReplayEvidence.TryGetValue(rawKey, out rawEvidence))
                {
                    matched = rawEvidence.CurrentExact;
                }
            }

            string reason;
            string certainty;
            string evidence;
            TokenVector newDelta = TokenVector.Zero;
            if (!isOldActiveExact)
            {
                reason = "legacy_baseline";
                certainty = "exact_rule";
                evidence = old.IsBaseline
                    ? "old_is_baseline"
                    : "old_quality_epoch_excluded";
                legacyBaseline += old.Delta;
            }
            else if (matched is not null
                     && matched.Delta == old.Delta
                     && matchedNew.Add(matched.StableNewIdentity))
            {
                reason = "retained_exact";
                certainty = "exact_identity";
                evidence = rawEvidence?.Evidence
                           ?? "validated_logical_key_and_semantic_fingerprint";
                newDelta = matched.Delta;
                allocationSources[matched.StableNewIdentity] =
                    rawEvidence?.OriginalSourcePath;
            }
            else if (matched is not null
                     && matched.Delta == old.Delta
                     && matchedNew.Contains(matched.StableNewIdentity)
                     && rawEvidence?.OriginalSourcePath is not null
                     && allocationSources.TryGetValue(
                         matched.StableNewIdentity,
                         out var allocatedSource)
                     && allocatedSource is not null
                     && !PathsEqual(
                         allocatedSource,
                         rawEvidence.OriginalSourcePath))
            {
                reason = "path_duplicate";
                certainty = "raw_path_and_logical_identity";
                evidence =
                    "distinct_original_paths_map_to_one_new_logical_event";
                pathDuplicate += old.Delta;
            }
            else if (matched is null
                     && rawEvidence?.ProvenForkBaseline == true)
            {
                reason = "fork_baseline";
                certainty = "raw_path_ordinal_and_fork_prefix_proof";
                evidence = rawEvidence.Evidence;
                forkBaseline += old.Delta;
            }
            else
            {
                reason = "conservative_unknown";
                certainty = "unproven";
                evidence = matched is null
                    ? "no_unique_exact_identity_match"
                    : "matched_identity_has_different_delta_vector";
                conservativeUnknown += old.Delta;
            }

            records.Add(
                new AuditRecord(
                    OldEventKey: old.EventKey,
                    NewLogicalEventKey: matched?.LogicalEventKey,
                    SourcePath: rawEvidence?.OriginalSourcePath
                                ?? old.SourcePath,
                    SessionId: old.SessionId,
                    TokenOrdinal: old.TokenOrdinal,
                    MergeReason: reason,
                    Certainty: certainty,
                    Evidence: evidence,
                    OldDelta: old.Delta,
                    NewDelta: newDelta));
        }

        var recovered = TokenVector.Zero;
        foreach (var row in newExactRows
                     .Where(row => !matchedNew.Contains(row.StableNewIdentity))
                     .OrderBy(static row => row.StableNewIdentity, StringComparer.Ordinal))
        {
            recovered += row.Delta;
            replayByPath.TryGetValue(
                row.SourcePath,
                out var sourceMap);
            records.Add(
                new AuditRecord(
                    OldEventKey: null,
                    NewLogicalEventKey: row.LogicalEventKey,
                    SourcePath: sourceMap?.OriginalSourcePath
                                ?? sourceMap?.SourcePath
                                ?? row.SourcePath,
                    SessionId: row.SessionId,
                    TokenOrdinal: row.TokenOrdinal,
                    MergeReason: "recovered_exact",
                    Certainty: "exact_identity",
                    Evidence: "new_exact_event_has_no_retained_old_allocation",
                    OldDelta: TokenVector.Zero,
                    NewDelta: row.Delta));
        }

        var shadowExact = newExactRows.Aggregate(
            TokenVector.Zero,
            static (current, row) => current + row.Delta);
        var auditNewAllocation = records.Aggregate(
            TokenVector.Zero,
            static (current, record) => current + record.NewDelta);
        var expectedShadow =
            oldActive
            - pathDuplicate
            - forkBaseline
            + recovered;
        return new AuditResult(
            records,
            oldActive,
            shadowExact,
            pathDuplicate,
            forkBaseline,
            legacyBaseline,
            conservativeUnknown,
            recovered,
            expectedShadow - shadowExact,
            auditNewAllocation);
    }

    private static AccountingRow? FindUniqueLogicalMatch(
        AccountingRow old,
        IReadOnlyDictionary<string, AccountingRow[]> newByLogical)
    {
        if (old.TokenOrdinal is >= 0
            && !string.IsNullOrWhiteSpace(old.LogicalEventKey)
            && !string.IsNullOrWhiteSpace(old.SemanticFingerprint)
            && string.Equals(
                old.LogicalEventKey,
                EventKeyFactory.CreateLogicalToken(
                    old.Provider,
                    old.SessionId,
                    old.TokenOrdinal.Value),
                StringComparison.Ordinal)
            && newByLogical.TryGetValue(
                $"{old.Provider}\u001f{old.LogicalEventKey}",
                out var logicalCandidates)
            && logicalCandidates.Length == 1
            && logicalCandidates[0].TokenOrdinal == old.TokenOrdinal
            && string.Equals(
                logicalCandidates[0].SessionId,
                old.SessionId,
                StringComparison.OrdinalIgnoreCase)
            && SemanticIdentityMatches(old, logicalCandidates[0]))
        {
            return logicalCandidates[0];
        }

        return null;
    }

    private static IReadOnlyList<string> BuildActivationBlockers(
        AuditResult audit,
        ReplayHealthResult replayHealth,
        LoadedPlan plan,
        bool replayCompleted)
    {
        var blockers = new List<string>();
        if (string.Equals(
                plan.Manifest.SourceScopeProof,
                ActiveOnlyScopeProof,
                StringComparison.Ordinal))
        {
            blockers.Add("incomplete_source_scope");
        }
        else if (!IsCompleteSourceScopeProof(
                     plan.Manifest.SourceScopeProof))
        {
            blockers.Add("unattested_source_scope");
        }

        if (!replayCompleted || !replayHealth.Passed)
        {
            blockers.Add("replay_incomplete_or_degraded");
        }

        if (replayHealth.SuffixPendingFileCount > 0)
        {
            blockers.Add("source_suffix_pending");
        }

        if (!audit.ConservativeUnknown.IsZero)
        {
            blockers.Add("conservative_unknown");
        }

        if (!audit.Unexplained.IsZero)
        {
            blockers.Add("unexplained_accounting_difference");
        }

        if (audit.AuditNewAllocation != audit.ShadowExact)
        {
            blockers.Add("audit_new_allocation_mismatch");
        }

        if (audit.OldActiveExact.HasNegative
            || audit.ShadowExact.HasNegative
            || audit.PathDuplicate.HasNegative
            || audit.ForkBaseline.HasNegative
            || audit.RecoveredExact.HasNegative)
        {
            blockers.Add("negative_accounting_vector");
        }

        return blockers;
    }

    private static bool IsCompleteSourceScopeProof(string? proof)
    {
        return string.Equals(
                   proof,
                   CanonicalRootsScopeProof,
                   StringComparison.Ordinal)
               || string.Equals(
                   proof,
                   OperatorAttestedScopeProof,
                   StringComparison.Ordinal);
    }

    private static string GetSourceScopeLabel(string? proof)
    {
        return proof switch
        {
            CanonicalRootsScopeProof =>
                "canonical_active_and_archive",
            OperatorAttestedScopeProof =>
                "operator_attested_active_and_archive_copy",
            ActiveOnlyScopeProof => "active_only",
            _ => "unattested_active_and_archive_copy"
        };
    }

    private static bool IsSourceScopeContractValid(
        AccountingRebuildPlanArtifact manifest,
        string identitySessionsRoot,
        string? identityArchiveRoot,
        string? proof)
    {
        if (manifest.FormatVersion < 6)
        {
            return manifest.ArchiveRoot is null
                ? string.Equals(
                    proof,
                    ActiveOnlyScopeProof,
                    StringComparison.Ordinal)
                : string.Equals(
                    proof,
                    LegacyUnattestedScopeProof,
                    StringComparison.Ordinal);
        }

        if (manifest.ArchiveRoot is null)
        {
            return identityArchiveRoot is null
                   && string.Equals(
                       proof,
                       ActiveOnlyScopeProof,
                       StringComparison.Ordinal);
        }

        if (identityArchiveRoot is null
            || !PathsEqual(
                identityArchiveRoot,
                GetDefaultIdentityArchiveRoot(
                    identitySessionsRoot)))
        {
            return false;
        }

        if (string.Equals(
                proof,
                CanonicalRootsScopeProof,
                StringComparison.Ordinal))
        {
            return PathsEqual(
                       identitySessionsRoot,
                       GetTrustedCodexSessionsRoot())
                   && PathsEqual(
                       manifest.SessionsRoot,
                       identitySessionsRoot)
                   && PathsEqual(
                       manifest.ArchiveRoot,
                       identityArchiveRoot);
        }

        if (string.Equals(
                proof,
                OperatorAttestedScopeProof,
                StringComparison.Ordinal))
        {
            return true;
        }

        return string.Equals(
            proof,
            UnattestedCopyScopeProof,
            StringComparison.Ordinal);
    }

    private static string GetDefaultIdentityArchiveRoot(
        string identitySessionsRoot)
    {
        var parent = Directory.GetParent(
            Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(identitySessionsRoot)));
        return parent is null
            ? string.Empty
            : Path.Combine(parent.FullName, "archived_sessions");
    }

    private static string GetTrustedCodexSessionsRoot()
    {
        try
        {
            return CodexPathResolver.GetSessionsRoot();
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or InvalidOperationException
                or NotSupportedException
                or PathTooLongException)
        {
            throw Validation(
                "codex_home_invalid",
                $"The configured Codex home could not be resolved: {exception.Message}");
        }
    }

    private static async Task<ReplayHealthResult> VerifyReplayHealthAsync(
        TelemetryRepository repository,
        string shadowDatabasePath,
        IReadOnlyList<ReplaySourceMapRecord> replayMap,
        CancellationToken cancellationToken)
    {
        var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync(
            cancellationToken);
        var provenForkPrefixes =
            await ReadProvenForkPrefixBoundariesAsync(
                shadowDatabasePath,
                cancellationToken);
        var expectedPaths = replayMap
            .Select(static source => source.ReplayPath)
            .ToHashSet(PathComparer);
        var degraded = 0;
        var unprovenGaps = 0;
        foreach (var source in replayMap)
        {
            checkpoints.TryGetValue(
                source.ReplayPath,
                out var checkpoint);
            var hasTrustedExactSequence =
                checkpoint is not null
                && IsExactSequenceTrustedForReplayHealth(checkpoint);
            if (checkpoint is null
                || !string.Equals(
                    checkpoint.State,
                    "complete",
                    StringComparison.Ordinal)
                || checkpoint.ByteOffset != source.SealedLength
                || checkpoint.FileLength != source.SealedLength
                || checkpoint.ParseErrors != 0
                || checkpoint.SkippedOversizedLines != 0
                || !hasTrustedExactSequence
                || checkpoint.TokenEvents < checkpoint.ExactSamples
                || checkpoint.ExactSamples < 0)
            {
                degraded++;
                continue;
            }

            var unexplainedGap =
                checkpoint.TokenEvents - checkpoint.ExactSamples;
            if (unexplainedGap > 0
                && (!provenForkPrefixes.TryGetValue(
                        source.ReplayPath,
                        out var copiedPrefix)
                    || copiedPrefix != unexplainedGap))
            {
                unprovenGaps++;
            }
        }

        var unexpectedCheckpoints = checkpoints.Keys.Count(
            path => !expectedPaths.Contains(path));
        degraded += unexpectedCheckpoints;
        var suffixPending = replayMap.Count(
            static source => source.IgnoredSuffixBytes > 0);
        return new ReplayHealthResult(
            Passed: degraded == 0
                    && unprovenGaps == 0
                    && checkpoints.Count == replayMap.Count,
            CheckpointCount: checkpoints.Count,
            DegradedFileCount: degraded,
            UnprovenGapFileCount: unprovenGaps,
            SuffixPendingFileCount: suffixPending);
    }

    internal static bool IsExactSequenceTrustedForReplayHealth(
        HistoryBackfillCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        return checkpoint.SequenceTrusted
               || checkpoint.TokenEvents == 0
                  && checkpoint.ExactSamples == 0;
    }

    private static bool SemanticIdentityMatches(
        AccountingRow old,
        AccountingRow current)
    {
        return !string.IsNullOrWhiteSpace(old.SemanticFingerprint)
               && string.Equals(
                   old.SemanticFingerprint,
                   current.SemanticFingerprint,
                   StringComparison.Ordinal);
    }

    private static async Task<IReadOnlyDictionary<string, RawReplayEvidence>>
        BuildRawReplayEvidenceAsync(
            IReadOnlyList<AccountingRow> oldRows,
            IReadOnlyList<AccountingRow> newExactRows,
            string shadowDatabasePath,
            IReadOnlyList<ReplaySourceMapRecord> replayMap,
            CancellationToken cancellationToken)
    {
        var soughtRowsByRawKey = oldRows
            .Where(
                static row =>
                    row.QualityEpoch == TelemetryRepository.CurrentQualityEpoch
                    && !row.IsBaseline)
            .GroupBy(
                static row => row.RawEventKey ?? row.EventKey,
                StringComparer.Ordinal)
            .Where(
                static group =>
                    !string.IsNullOrWhiteSpace(group.Key)
                    && group.Count() == 1)
            .ToDictionary(
                static group => group.Key,
                static group => group.Single(),
                StringComparer.Ordinal);
        if (soughtRowsByRawKey.Count == 0 || replayMap.Count == 0)
        {
            return new Dictionary<string, RawReplayEvidence>(
                StringComparer.Ordinal);
        }

        var newByRaw = newExactRows
            .Where(static row => !string.IsNullOrWhiteSpace(row.RawEventKey))
            .GroupBy(static row => row.RawEventKey!, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.ToArray(),
                StringComparer.Ordinal);
        var newByLogical = newExactRows
            .Where(static row => !string.IsNullOrWhiteSpace(row.LogicalEventKey))
            .GroupBy(
                row => $"{row.Provider}\u001f{row.LogicalEventKey}",
                StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.ToArray(),
                StringComparer.Ordinal);
        var trustedReplayFiles = await ReadTrustedReplayFileIdentitiesAsync(
            shadowDatabasePath,
            cancellationToken);
        var forkBoundaries = await ReadProvenForkPrefixBoundariesAsync(
            shadowDatabasePath,
            cancellationToken);
        var candidates =
            new Dictionary<string, List<RawReplayEvidence>>(
                StringComparer.Ordinal);
        var parser = new CodexEventParser();

        foreach (var source in replayMap.OrderBy(
                     static item => item.SourceManifestIndex))
        {
            long offset = 0;
            long? nextTokenOrdinal = 0;
            while (offset < source.SealedLength)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await SharedJsonlReader.ReadCompleteLinesAsync(
                    source.ReplayPath,
                    offset,
                    maxBytesToRead: 64 * 1024 * 1024,
                    maxLineBytes: 16 * 1024 * 1024,
                    cancellationToken: cancellationToken);
                var oversizedBoundaryIndex = 0;
                for (var lineIndex = 0;
                     lineIndex < result.Lines.Count;
                     lineIndex++)
                {
                    while (oversizedBoundaryIndex
                               < result.OversizedLineBoundaries.Count
                           && result.OversizedLineBoundaries[
                               oversizedBoundaryIndex] == lineIndex)
                    {
                        nextTokenOrdinal = null;
                        oversizedBoundaryIndex++;
                    }

                    var line = result.Lines[lineIndex];
                    var tokenEnvelope =
                        CodexTokenEnvelopeClassifier.Classify(line);
                    if (tokenEnvelope
                        == CodexTokenEnvelopeClassification.NonToken)
                    {
                        continue;
                    }
                    if (tokenEnvelope
                        == CodexTokenEnvelopeClassification.Unclassifiable)
                    {
                        nextTokenOrdinal = null;
                        continue;
                    }

                    var currentOrdinal = nextTokenOrdinal;
                    if (nextTokenOrdinal.HasValue)
                    {
                        nextTokenOrdinal++;
                    }
                    ParsedTelemetryEvent? parsed;
                    try
                    {
                        parsed = parser.Parse(
                            source.ReplayPath,
                            line,
                            includeContent: false);
                    }
                    catch (Exception exception) when (
                        exception is JsonException or FormatException)
                    {
                        continue;
                    }

                    if (parsed?.Kind != "token_count"
                        || parsed.TotalTokenUsage is null
                        || !currentOrdinal.HasValue)
                    {
                        continue;
                    }

                    if (source.OriginalSourcePath is null)
                    {
                        continue;
                    }

                    var originalRawKey = EventKeyFactory.Create(
                        source.OriginalSourcePath,
                        line);
                    if (!soughtRowsByRawKey.TryGetValue(
                            originalRawKey,
                            out var oldRow))
                    {
                        continue;
                    }

                    RawReplayEvidence? evidence = null;
                    trustedReplayFiles.TryGetValue(
                        source.ReplayPath,
                        out var replayIdentity);
                    if (newByRaw.TryGetValue(
                            parsed.EventKey,
                            out var exactCandidates)
                        && exactCandidates.Length == 1
                        && SameProviderAndSession(
                            oldRow,
                            exactCandidates[0]))
                    {
                        evidence = new RawReplayEvidence(
                            exactCandidates[0],
                            source.OriginalSourcePath,
                            currentOrdinal.Value,
                            ProvenForkBaseline: false,
                            Evidence:
                                "original_raw_key_bridged_to_unique_replay_raw_and_logical_key");
                    }
                    else if (replayIdentity is not null
                             && string.Equals(
                                 oldRow.Provider,
                                 "codex",
                                 StringComparison.Ordinal)
                             && string.Equals(
                                 oldRow.SessionId,
                                 replayIdentity.SessionId,
                                 StringComparison.OrdinalIgnoreCase))
                    {
                        var logicalKey = EventKeyFactory.CreateLogicalToken(
                            "codex",
                            replayIdentity.SessionId,
                            CanonicalSessionIdentity.LedgerOrdinal(source.ReplayPath, currentOrdinal.Value));
                        var semanticFingerprint =
                            EventKeyFactory.CreateTokenSemanticFingerprint(
                                parsed.Timestamp,
                                parsed.TotalTokenUsage,
                                parsed.LastTokenUsage,
                                parsed.ContextWindow);
                        if (newByLogical.TryGetValue(
                                $"codex\u001f{logicalKey}",
                                out var logicalCandidates)
                            && logicalCandidates.Length == 1
                            && string.Equals(
                                logicalCandidates[0].SemanticFingerprint,
                                semanticFingerprint,
                                StringComparison.Ordinal))
                        {
                            evidence = new RawReplayEvidence(
                                logicalCandidates[0],
                                source.OriginalSourcePath,
                                currentOrdinal.Value,
                                ProvenForkBaseline: false,
                                Evidence:
                                    "original_raw_key_replayed_under_clean_ordinal_contract_to_unique_logical_key");
                        }
                    }

                    if (evidence is null
                        && !newByRaw.ContainsKey(parsed.EventKey)
                        && replayIdentity is not null
                        && string.Equals(
                            oldRow.Provider,
                            "codex",
                            StringComparison.Ordinal)
                        && string.Equals(
                            oldRow.SessionId,
                            replayIdentity.SessionId,
                            StringComparison.OrdinalIgnoreCase)
                        && forkBoundaries.TryGetValue(
                            source.ReplayPath,
                            out var copiedPrefixLength)
                        && currentOrdinal < copiedPrefixLength)
                    {
                        evidence = new RawReplayEvidence(
                            CurrentExact: null,
                            source.OriginalSourcePath,
                                currentOrdinal.Value,
                            ProvenForkBaseline: true,
                            Evidence:
                                "original_raw_key_and_ordinal_within_proven_copied_fork_prefix");
                    }

                    if (evidence is not null)
                    {
                        if (!candidates.TryGetValue(
                                originalRawKey,
                                out var evidenceCandidates))
                        {
                            evidenceCandidates = [];
                            candidates.Add(
                                originalRawKey,
                                evidenceCandidates);
                        }

                        evidenceCandidates.Add(evidence);
                    }
                }

                if (oversizedBoundaryIndex
                        < result.OversizedLineBoundaries.Count
                    || result.IsDiscardingOversizedLine)
                {
                    nextTokenOrdinal = null;
                }
                if (result.NextOffset <= offset)
                {
                    break;
                }

                offset = result.NextOffset;
            }
        }

        return candidates
            .Where(static pair => pair.Value.Count == 1)
            .ToDictionary(
                static pair => pair.Key,
                static pair => pair.Value[0],
                StringComparer.Ordinal);
    }

    private static bool SameProviderAndSession(
        AccountingRow oldRow,
        AccountingRow newRow)
    {
        return string.Equals(
                   oldRow.Provider,
                   newRow.Provider,
                   StringComparison.Ordinal)
               && string.Equals(
                   oldRow.SessionId,
                   newRow.SessionId,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<List<AccountingRow>> ReadAccountingRowsAsync(
        string databasePath,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(
            CreateReadOnlyConnectionString(databasePath));
        await connection.OpenAsync(cancellationToken);
        var tokenColumns = await ReadColumnNamesAsync(
            connection,
            "token_samples",
            cancellationToken);
        var sessionColumns = await ReadColumnNamesAsync(
            connection,
            "sessions",
            cancellationToken);
        string TokenColumn(string name, string fallback) =>
            tokenColumns.Contains(name) ? $"tokens.{name}" : fallback;
        string SessionColumn(string name, string fallback) =>
            sessionColumns.Contains(name) ? $"sessions.{name}" : fallback;
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
             SELECT
                 tokens.event_key,
                 {TokenColumn("raw_event_key", "tokens.event_key")},
                 {TokenColumn("logical_event_key", "NULL")},
                 {TokenColumn("token_ordinal", "NULL")},
                 {TokenColumn("semantic_fingerprint", "NULL")},
                 tokens.provider,
                 tokens.session_id,
                 COALESCE(tokens.delta_input_tokens, 0),
                 COALESCE(tokens.delta_cached_input_tokens, 0),
                 COALESCE(tokens.delta_cache_write_input_tokens, 0),
                 COALESCE(tokens.delta_output_tokens, 0),
                 COALESCE(tokens.delta_reasoning_output_tokens, 0),
                 COALESCE(tokens.delta_total_tokens, 0),
                 tokens.is_baseline,
                 {TokenColumn("quality_epoch", "0")},
                 {SessionColumn("source_path", "''")},
                 {SessionColumn("parent_session_id", "NULL")},
                 {SessionColumn("session_kind", "'root'")}
             FROM token_samples AS tokens
             LEFT JOIN sessions
               ON sessions.provider = tokens.provider
              AND sessions.session_id = tokens.session_id
             ORDER BY tokens.event_key;
             """;
        var rows = new List<AccountingRow>();
        await using var reader = await command.ExecuteReaderAsync(
            cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(
                new AccountingRow(
                    EventKey: reader.GetString(0),
                    RawEventKey: ReadNullableString(reader, 1),
                    LogicalEventKey: ReadNullableString(reader, 2),
                    TokenOrdinal: reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    SemanticFingerprint: ReadNullableString(reader, 4),
                    Provider: reader.GetString(5),
                    SessionId: reader.GetString(6),
                    Delta: new TokenVector(
                        reader.GetInt64(7),
                        reader.GetInt64(8),
                        reader.GetInt64(9),
                        reader.GetInt64(10),
                        reader.GetInt64(11),
                        reader.GetInt64(12)),
                    IsBaseline: reader.GetInt64(13) != 0,
                    QualityEpoch: reader.GetInt32(14),
                    SourcePath: reader.GetString(15),
                    ParentSessionId: ReadNullableString(reader, 16),
                    SessionKind: reader.GetString(17)));
        }

        return rows;
    }

    private static async Task<HashSet<string>> ReadColumnNamesAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(
            cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetString(1));
        }

        return result;
    }

    private static async Task<Dictionary<string, long>>
        ReadProvenForkPrefixBoundariesAsync(
        string shadowDatabasePath,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(
            CreateReadOnlyConnectionString(shadowDatabasePath));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT files.source_path,
                   files.token_events - files.exact_samples
            FROM history_backfill_files AS files
            WHERE files.quality_epoch = $quality_epoch
              AND files.replay_contract_version = $replay_contract_version
              AND files.token_ordinal_contract = $token_ordinal_contract
              AND files.state = 'complete'
              AND files.sequence_trusted = 1
              AND files.parse_errors = 0
              AND files.skipped_oversized_lines = 0
              AND files.token_events >= files.exact_samples
              AND files.token_events - files.exact_samples > 0
              AND EXISTS (
                  SELECT 1
                  FROM history_backfill_issues AS issues
                  WHERE issues.source_path = files.source_path
                    AND issues.quality_epoch = files.quality_epoch
                    AND issues.replay_contract_version =
                        files.replay_contract_version
                    AND issues.kind = 'fork_prefix_deduplicated'
              );
            """;
        command.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        command.Parameters.AddWithValue(
            "$replay_contract_version",
            TelemetryRepository.CurrentHistoryReplayContract);
        command.Parameters.AddWithValue(
            "$token_ordinal_contract",
            CodexTokenEnvelopeClassifier.CurrentOrdinalContract);
        var result = new Dictionary<string, long>(PathComparer);
        await using var reader = await command.ExecuteReaderAsync(
            cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetString(0), reader.GetInt64(1));
        }

        return result;
    }

    private static async Task<Dictionary<string, ReplayFileIdentity>>
        ReadTrustedReplayFileIdentitiesAsync(
            string shadowDatabasePath,
            CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(
            CreateReadOnlyConnectionString(shadowDatabasePath));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT source_path, session_id, token_events
            FROM history_backfill_files
            WHERE quality_epoch = $quality_epoch
              AND replay_contract_version = $replay_contract_version
              AND token_ordinal_contract = $token_ordinal_contract
              AND state = 'complete'
              AND sequence_trusted = 1
              AND parse_errors = 0
              AND skipped_oversized_lines = 0;
            """;
        command.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        command.Parameters.AddWithValue(
            "$replay_contract_version",
            TelemetryRepository.CurrentHistoryReplayContract);
        command.Parameters.AddWithValue(
            "$token_ordinal_contract",
            CodexTokenEnvelopeClassifier.CurrentOrdinalContract);
        var result =
            new Dictionary<string, ReplayFileIdentity>(PathComparer);
        await using var reader = await command.ExecuteReaderAsync(
            cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(
                reader.GetString(0),
                new ReplayFileIdentity(
                    reader.GetString(1),
                    reader.GetInt64(2)));
        }

        return result;
    }

    private static async Task PersistAuditTablesAsync(
        string shadowDatabasePath,
        string runId,
        AuditResult audit,
        bool activationEligible,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = shadowDatabasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                ForeignKeys = true,
                DefaultTimeout = 10
            }.ToString());
        await connection.OpenAsync(cancellationToken);
        using var transaction = connection.BeginTransaction();
        await using (var schema = connection.CreateCommand())
        {
            schema.Transaction = transaction;
            schema.CommandText =
                """
                CREATE TABLE accounting_rebuild_runs (
                    run_id TEXT PRIMARY KEY,
                    status TEXT NOT NULL,
                    authoritative INTEGER NOT NULL,
                    requires_artifact TEXT NOT NULL,
                    activation_eligible INTEGER NOT NULL,
                    old_active_exact_tokens INTEGER NOT NULL,
                    shadow_exact_tokens INTEGER NOT NULL,
                    unexplained_tokens INTEGER NOT NULL
                );
                CREATE TABLE accounting_rebuild_event_audit (
                    run_id TEXT NOT NULL,
                    audit_index INTEGER NOT NULL,
                    old_event_key TEXT,
                    new_logical_event_key TEXT,
                    source_path TEXT,
                    session_id TEXT NOT NULL,
                    token_ordinal INTEGER,
                    merge_reason TEXT NOT NULL,
                    certainty TEXT NOT NULL,
                    evidence TEXT NOT NULL,
                    old_delta_input INTEGER NOT NULL,
                    old_delta_cached_input INTEGER NOT NULL,
                    old_delta_cache_write INTEGER NOT NULL,
                    old_delta_output INTEGER NOT NULL,
                    old_delta_reasoning INTEGER NOT NULL,
                    old_delta_total INTEGER NOT NULL,
                    new_delta_input INTEGER NOT NULL,
                    new_delta_cached_input INTEGER NOT NULL,
                    new_delta_cache_write INTEGER NOT NULL,
                    new_delta_output INTEGER NOT NULL,
                    new_delta_reasoning INTEGER NOT NULL,
                    new_delta_total INTEGER NOT NULL,
                    PRIMARY KEY (run_id, audit_index),
                    FOREIGN KEY (run_id)
                        REFERENCES accounting_rebuild_runs(run_id)
                );
                """;
            await schema.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var run = connection.CreateCommand())
        {
            run.Transaction = transaction;
            run.CommandText =
                """
                INSERT INTO accounting_rebuild_runs (
                    run_id, status, authoritative, requires_artifact,
                    activation_eligible, old_active_exact_tokens,
                    shadow_exact_tokens, unexplained_tokens
                ) VALUES (
                    $run_id, $status, 0, 'shadow-manifest.json',
                    $activation_eligible, $old, $shadow, $unexplained
                );
                """;
            run.Parameters.AddWithValue("$run_id", runId);
            run.Parameters.AddWithValue(
                "$status",
                activationEligible
                    ? "verified_candidate"
                    : "partial_candidate");
            run.Parameters.AddWithValue(
                "$activation_eligible",
                activationEligible ? 1 : 0);
            run.Parameters.AddWithValue("$old", audit.OldActiveExact.Total);
            run.Parameters.AddWithValue("$shadow", audit.ShadowExact.Total);
            run.Parameters.AddWithValue("$unexplained", audit.Unexplained.Total);
            await run.ExecuteNonQueryAsync(cancellationToken);
        }

        for (var index = 0; index < audit.Records.Count; index++)
        {
            var record = audit.Records[index];
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO accounting_rebuild_event_audit (
                    run_id, audit_index, old_event_key, new_logical_event_key,
                    source_path, session_id, token_ordinal, merge_reason,
                    certainty, evidence,
                    old_delta_input, old_delta_cached_input,
                    old_delta_cache_write, old_delta_output,
                    old_delta_reasoning, old_delta_total,
                    new_delta_input, new_delta_cached_input,
                    new_delta_cache_write, new_delta_output,
                    new_delta_reasoning, new_delta_total
                ) VALUES (
                    $run_id, $audit_index, $old_event_key,
                    $new_logical_event_key, $source_path, $session_id,
                    $token_ordinal, $merge_reason, $certainty, $evidence,
                    $old_input, $old_cached, $old_cache_write,
                    $old_output, $old_reasoning, $old_total,
                    $new_input, $new_cached, $new_cache_write,
                    $new_output, $new_reasoning, $new_total
                );
                """;
            insert.Parameters.AddWithValue("$run_id", runId);
            insert.Parameters.AddWithValue("$audit_index", index);
            AddNullable(insert, "$old_event_key", record.OldEventKey);
            AddNullable(
                insert,
                "$new_logical_event_key",
                record.NewLogicalEventKey);
            AddNullable(insert, "$source_path", record.SourcePath);
            insert.Parameters.AddWithValue("$session_id", record.SessionId);
            AddNullable(insert, "$token_ordinal", record.TokenOrdinal);
            insert.Parameters.AddWithValue(
                "$merge_reason",
                record.MergeReason);
            insert.Parameters.AddWithValue("$certainty", record.Certainty);
            insert.Parameters.AddWithValue("$evidence", record.Evidence);
            AddVectorParameters(insert, "old", record.OldDelta);
            AddVectorParameters(insert, "new", record.NewDelta);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<ShadowIntegrityResult> VerifyShadowIntegrityAsync(
        TelemetryRepository repository,
        string shadowDatabasePath,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(
            CreateReadOnlyConnectionString(shadowDatabasePath));
        await connection.OpenAsync(cancellationToken);
        var quickCheck = await ExecuteScalarStringAsync(
            connection,
            "PRAGMA quick_check;",
            cancellationToken);
        var foreignKeyViolations = await ExecuteCountAsync(
            connection,
            "SELECT COUNT(*) FROM pragma_foreign_key_check;",
            cancellationToken);
        var logicalDuplicateGroups = await ExecuteCountAsync(
            connection,
            """
            SELECT COUNT(*)
            FROM (
                SELECT quality_epoch, provider, logical_event_key
                FROM token_samples
                WHERE logical_event_key IS NOT NULL
                GROUP BY quality_epoch, provider, logical_event_key
                HAVING COUNT(*) <> 1
            );
            """,
            cancellationToken);
        var invalidExactRows = await ExecuteCountAsync(
            connection,
            $"""
            SELECT COUNT(*)
            FROM token_samples AS tokens
            WHERE tokens.quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
              AND tokens.provider = 'codex'
              AND (
                tokens.is_baseline NOT IN (0, 1)
                OR tokens.input_tokens < 0
                OR tokens.cached_input_tokens < 0
                OR tokens.cache_write_input_tokens < 0
                OR tokens.output_tokens < 0
                OR tokens.reasoning_output_tokens < 0
                OR tokens.total_tokens < 0
                OR
                (tokens.is_baseline = 1 AND NOT (
                    tokens.delta_input_tokens IS NULL
                    AND tokens.delta_cached_input_tokens IS NULL
                    AND tokens.delta_cache_write_input_tokens IS NULL
                    AND tokens.delta_output_tokens IS NULL
                    AND tokens.delta_reasoning_output_tokens IS NULL
                    AND tokens.delta_total_tokens IS NULL))
                OR
                (tokens.is_baseline = 0 AND (
                    NOT {
                        TokenAccountingContract
                            .BuildCanonicalExactEligibilitySql("tokens")
                    }
                    OR NOT EXISTS (
                        SELECT 1
                        FROM sessions
                        WHERE sessions.provider = tokens.provider
                          AND sessions.session_id = tokens.session_id
                          AND sessions.quality_epoch =
                              {TelemetryRepository.CurrentQualityEpoch}
                    )
                ))
              );
            """,
            cancellationToken);
        var invalidLogicalKeys = await CountInvalidLogicalKeysAsync(
            connection,
            cancellationToken);
        var logicalConflictGroups = await ExecuteCountAsync(
            connection,
            "SELECT COUNT(*) FROM logical_token_conflicts;",
            cancellationToken);
        var exactRowCount = await ExecuteCountAsync(
            connection,
            $"""
            SELECT COUNT(*)
            FROM token_samples
            WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
              AND provider = 'codex'
              AND is_baseline = 0;
            """,
            cancellationToken);
        var exactSessionCount = await ExecuteCountAsync(
            connection,
            $"""
            SELECT COUNT(DISTINCT session_id)
            FROM token_samples
            WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
              AND provider = 'codex'
              AND is_baseline = 0;
            """,
            cancellationToken);
        var exactProjectCount = await ReadExactProjectDimensionCountAsync(
            connection,
            cancellationToken);
        var exactWindow = await ReadExactObservationWindowAsync(
            connection,
            cancellationToken);
        var global = await ReadExactVectorAsync(
            connection,
            TelemetryRepository.CurrentQualityEpoch,
            cancellationToken);
        var byDay = await ReadGroupedVectorAsync(
            connection,
            "date(tokens.observed_at)",
            cancellationToken);
        var byProject = await ReadGroupedVectorAsync(
            connection,
            "COALESCE(sessions.project_name, 'unknown:all')",
            cancellationToken);
        var bySession = await ReadGroupedVectorAsync(
            connection,
            "tokens.session_id",
            cancellationToken);
        var conservationPassed =
            global == byDay
            && global == byProject
            && global == bySession;
        var repositoryProjectionPassed =
            await VerifyRepositoryProjectionsAsync(
                repository,
                global,
                exactRowCount,
                exactSessionCount,
                exactProjectCount,
                exactWindow,
                cancellationToken);
        return new ShadowIntegrityResult(
            quickCheck,
            foreignKeyViolations,
            logicalDuplicateGroups,
            checked(invalidExactRows + invalidLogicalKeys),
            logicalConflictGroups,
            conservationPassed,
            repositoryProjectionPassed);
    }

    private static async Task<long> ReadExactProjectDimensionCountAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var aliasedProjectIds = new HashSet<string>(StringComparer.Ordinal);
        await using (var aliasCommand = connection.CreateCommand())
        {
            aliasCommand.CommandText =
                """
                SELECT project_id
                FROM project_aliases;
                """;
            await using var aliasReader = await aliasCommand.ExecuteReaderAsync(
                cancellationToken);
            while (await aliasReader.ReadAsync(cancellationToken))
            {
                aliasedProjectIds.Add(aliasReader.GetString(0));
            }
        }

        var projectIds = new HashSet<string>(StringComparer.Ordinal);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT DISTINCT
                   tokens.session_id,
                   sessions.project_path,
                   sessions.project_name
            FROM token_samples AS tokens
            LEFT JOIN sessions
              ON sessions.provider = tokens.provider
             AND sessions.session_id = tokens.session_id
             AND sessions.quality_epoch = $quality_epoch
            WHERE tokens.quality_epoch = $quality_epoch
              AND tokens.provider = 'codex'
              AND tokens.is_baseline = 0;
            """;
        command.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync(
            cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var sessionId = reader.GetString(0);
            var projectPath = reader.IsDBNull(1) ? null : reader.GetString(1);
            var projectName = reader.IsDBNull(2) ? null : reader.GetString(2);
            var identity = ProjectIdentityResolver.Resolve(
                projectPath,
                sessionId,
                projectName);
            projectIds.Add(
                string.Equals(
                    identity.Source,
                    ProjectIdentityResolver.UnknownSource,
                    StringComparison.Ordinal)
                && !aliasedProjectIds.Contains(identity.ProjectId)
                    ? "unknown:all"
                    : identity.ProjectId);
        }

        return projectIds.Count;
    }

    private static async Task<bool> VerifyRepositoryProjectionsAsync(
        TelemetryRepository repository,
        TokenVector expected,
        long expectedSampleCount,
        long expectedSessionCount,
        long expectedProjectCount,
        (DateTimeOffset Start, DateTimeOffset End) window,
        CancellationToken cancellationToken)
    {
        foreach (var (period, groupBy) in new[]
                 {
                     ("total", "none"),
                     ("day", "none"),
                     ("total", "project"),
                     ("total", "session")
                 })
        {
            var report = await repository.GetUsageReportAsync(
                new UsageReportQuery(
                    window.Start,
                    window.End,
                    period,
                    groupBy,
                    DimensionLimit: 100,
                    RowLimit: 10_000,
                    Filter: null,
                    TimeZoneOffsetMinutes: 480),
                cancellationToken);
            var totals = new TokenVector(
                report.Totals.InputTokens,
                report.Totals.CachedInputTokens,
                report.Totals.CacheWriteInputTokens,
                report.Totals.OutputTokens,
                report.Totals.ReasoningOutputTokens,
                report.Totals.TotalTokens);
            if (totals != expected)
            {
                return false;
            }

            if (report.Totals.SampleCount != expectedSampleCount
                || report.Totals.SessionCount < 0
                || report.Totals.SessionCount > expectedSessionCount)
            {
                return false;
            }

            var rowTotals = report.Rows.Aggregate(
                TokenVector.Zero,
                static (current, row) =>
                    current
                    + new TokenVector(
                        row.InputTokens,
                        row.CachedInputTokens,
                        row.CacheWriteInputTokens,
                        row.OutputTokens,
                        row.ReasoningOutputTokens,
                        row.TotalTokens));
            var rowSampleCount = report.Rows.Sum(static row => row.SampleCount);
            if (!report.Truncated)
            {
                if (rowTotals != expected
                    || rowSampleCount != expectedSampleCount)
                {
                    return false;
                }
            }
            else if (!string.Equals(
                         groupBy,
                         "session",
                         StringComparison.Ordinal)
                     && !string.Equals(
                         groupBy,
                         "project",
                         StringComparison.Ordinal)
                     || (string.Equals(
                             groupBy,
                             "session",
                             StringComparison.Ordinal)
                             ? expectedSessionCount
                             : expectedProjectCount)
                         <= TelemetryRepository.MaximumUsageReportDimensions
                     || report.Rows.Count
                         != TelemetryRepository.MaximumUsageReportDimensions
                     || !rowTotals.IsComponentwiseAtMost(expected)
                     || rowSampleCount >= expectedSampleCount)
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<(DateTimeOffset Start, DateTimeOffset End)>
        ReadExactObservationWindowAsync(
            SqliteConnection connection,
            CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT MIN(observed_at), MAX(observed_at)
            FROM token_samples
            WHERE quality_epoch = $quality_epoch
              AND provider = 'codex'
              AND is_baseline = 0;
            """;
        command.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync(
            cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (reader.IsDBNull(0) || reader.IsDBNull(1))
        {
            return (
                DateTimeOffset.UnixEpoch,
                DateTimeOffset.UnixEpoch.AddSeconds(1));
        }

        var start = DateTimeOffset.Parse(
            reader.GetString(0),
            CultureInfo.InvariantCulture);
        var end = DateTimeOffset.Parse(
                reader.GetString(1),
                CultureInfo.InvariantCulture)
            .AddTicks(1);
        if (end - start
            > TimeSpan.FromDays(
                TelemetryRepository.MaximumUsageReportWindowDays))
        {
            throw new InvalidDataException(
                "The exact accounting window exceeds the repository report contract.");
        }

        return (start, end);
    }

    private static async Task<TokenVector> ReadGroupedVectorAsync(
        SqliteConnection connection,
        string groupExpression,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
             SELECT
                 COALESCE(SUM(grouped.input_tokens), 0),
                 COALESCE(SUM(grouped.cached_input_tokens), 0),
                 COALESCE(SUM(grouped.cache_write_input_tokens), 0),
                 COALESCE(SUM(grouped.output_tokens), 0),
                 COALESCE(SUM(grouped.reasoning_output_tokens), 0),
                 COALESCE(SUM(grouped.total_tokens), 0)
             FROM (
                 SELECT
                     {groupExpression} AS group_key,
                     SUM(tokens.delta_input_tokens) AS input_tokens,
                     SUM(tokens.delta_cached_input_tokens) AS cached_input_tokens,
                     SUM(tokens.delta_cache_write_input_tokens) AS cache_write_input_tokens,
                     SUM(tokens.delta_output_tokens) AS output_tokens,
                     SUM(tokens.delta_reasoning_output_tokens) AS reasoning_output_tokens,
                     SUM(tokens.delta_total_tokens) AS total_tokens
                 FROM token_samples AS tokens
                 LEFT JOIN sessions
                   ON sessions.provider = tokens.provider
                  AND sessions.session_id = tokens.session_id
                 WHERE tokens.quality_epoch = 1
                   AND tokens.provider = 'codex'
                   AND tokens.is_baseline = 0
                 GROUP BY group_key
             ) AS grouped;
             """;
        await using var reader = await command.ExecuteReaderAsync(
            cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadVector(reader, 0);
    }

    private static async Task<TokenVector> ReadExactVectorAsync(
        string databasePath,
        int qualityEpoch,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(
            CreateReadOnlyConnectionString(databasePath));
        await connection.OpenAsync(cancellationToken);
        return await ReadExactVectorAsync(
            connection,
            qualityEpoch,
            cancellationToken);
    }

    private static async Task<TokenVector> ReadExactVectorAsync(
        SqliteConnection connection,
        int qualityEpoch,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                COALESCE(SUM(delta_input_tokens), 0),
                COALESCE(SUM(delta_cached_input_tokens), 0),
                COALESCE(SUM(delta_cache_write_input_tokens), 0),
                COALESCE(SUM(delta_output_tokens), 0),
                COALESCE(SUM(delta_reasoning_output_tokens), 0),
                COALESCE(SUM(delta_total_tokens), 0)
            FROM token_samples
            WHERE quality_epoch = $quality_epoch
              AND provider = 'codex'
              AND is_baseline = 0;
            """;
        command.Parameters.AddWithValue("$quality_epoch", qualityEpoch);
        await using var reader = await command.ExecuteReaderAsync(
            cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return ReadVector(reader, 0);
    }

    private static TokenVector ReadVector(
        SqliteDataReader reader,
        int start)
    {
        return new TokenVector(
            reader.GetInt64(start),
            reader.GetInt64(start + 1),
            reader.GetInt64(start + 2),
            reader.GetInt64(start + 3),
            reader.GetInt64(start + 4),
            reader.GetInt64(start + 5));
    }

    private static async Task<long> ReadExactRowCountAsync(
        string databasePath,
        int qualityEpoch,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(
            CreateReadOnlyConnectionString(databasePath));
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*)
            FROM token_samples
            WHERE quality_epoch = $quality_epoch
              AND provider = 'codex'
              AND is_baseline = 0;
            """;
        command.Parameters.AddWithValue("$quality_epoch", qualityEpoch);
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task<long> ReadLogicalConflictOccurrencesAsync(
        string databasePath,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(
            CreateReadOnlyConnectionString(databasePath));
        await connection.OpenAsync(cancellationToken);
        return await ExecuteCountAsync(
            connection,
            "SELECT COALESCE(SUM(occurrences), 0) FROM logical_token_conflicts;",
            cancellationToken);
    }

    private static async Task<string> ComputeLogicalDataSha256Async(
        string databasePath,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(
            CreateReadOnlyConnectionString(databasePath));
        await connection.OpenAsync(cancellationToken);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendHashValue(hash, "tokenscope.accounting-logical.v2");
        foreach (var (domain, sql) in new[]
                 {
                     (
                         "sessions",
                         """
                         SELECT provider, session_id, project_path, project_name,
                                model, cli_version,
                                input_tokens, cached_input_tokens,
                                cache_write_input_tokens, output_tokens,
                                reasoning_output_tokens, total_tokens,
                                last_input_tokens, last_cached_input_tokens,
                                last_cache_write_input_tokens, last_output_tokens,
                                last_reasoning_output_tokens, last_total_tokens,
                                context_window, coverage, provenance,
                                parent_session_id, session_kind, thread_source,
                                agent_nickname, agent_role, agent_path, agent_depth,
                                quality_epoch
                         FROM sessions
                         ORDER BY provider, session_id;
                         """),
                     (
                         "token_samples",
                         """
                         SELECT provider, session_id, logical_event_key,
                                token_ordinal, semantic_fingerprint,
                                input_tokens, cached_input_tokens,
                                cache_write_input_tokens, output_tokens,
                                reasoning_output_tokens, total_tokens,
                                delta_input_tokens, delta_cached_input_tokens,
                                delta_cache_write_input_tokens, delta_output_tokens,
                                delta_reasoning_output_tokens, delta_total_tokens,
                                is_baseline, provenance, quality_epoch
                         FROM token_samples
                         ORDER BY provider, session_id, logical_event_key,
                                  token_ordinal, semantic_fingerprint,
                                  input_tokens, cached_input_tokens,
                                  cache_write_input_tokens, output_tokens,
                                  reasoning_output_tokens, total_tokens;
                         """),
                     (
                         "tool_events",
                         """
                         SELECT provider, session_id, observed_at, tool_name,
                                tool_namespace, call_id, duration_ms, project_path,
                                quality_epoch
                         FROM tool_events
                         ORDER BY provider, session_id, observed_at, tool_name,
                                  tool_namespace, call_id, duration_ms, project_path;
                         """),
                     (
                         "project_aliases",
                         """
                         SELECT project_id, display_alias
                         FROM project_aliases
                         ORDER BY project_id, display_alias;
                         """),
                     (
                         "project_tags",
                         """
                         SELECT project_id, tag
                         FROM project_tags
                         ORDER BY project_id, tag COLLATE BINARY;
                         """),
                     (
                         "session_tags",
                         """
                         SELECT provider, session_id, tag
                         FROM session_tags
                         ORDER BY provider, session_id, tag COLLATE BINARY;
                         """),
                     (
                         "session_titles",
                         """
                         SELECT provider, session_id, official_title,
                                official_source, official_line_ordinal,
                                manual_alias
                         FROM session_titles
                         ORDER BY provider, session_id;
                         """),
                     (
                         "accounting_audit",
                         """
                         SELECT new_logical_event_key, session_id, token_ordinal,
                                merge_reason, certainty, evidence,
                                old_delta_input, old_delta_cached_input,
                                old_delta_cache_write, old_delta_output,
                                old_delta_reasoning, old_delta_total,
                                new_delta_input, new_delta_cached_input,
                                new_delta_cache_write, new_delta_output,
                                new_delta_reasoning, new_delta_total
                         FROM accounting_rebuild_event_audit
                         ORDER BY 1, 2, 3, 4, 5, 6, 7, 8, 9,
                                  10, 11, 12, 13, 14, 15, 16, 17, 18;
                         """)
                 })
        {
            AppendHashValue(hash, domain);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync(
                cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                hash.AppendData([(byte)0xA5]);
                AppendHashInt64(hash, reader.FieldCount);
                for (var index = 0; index < reader.FieldCount; index++)
                {
                    AppendHashValue(
                        hash,
                        reader.IsDBNull(index)
                            ? null
                            : reader.GetValue(index));
                }
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset())
            .ToLowerInvariant();
    }

    private static void AppendHashValue(
        IncrementalHash hash,
        object? value)
    {
        switch (value)
        {
            case null:
                hash.AppendData([(byte)0]);
                return;
            case long integer:
                hash.AppendData([(byte)1]);
                AppendHashInt64(hash, integer);
                return;
            case int integer:
                hash.AppendData([(byte)1]);
                AppendHashInt64(hash, integer);
                return;
            case double number:
                hash.AppendData([(byte)2]);
                AppendHashInt64(hash, BitConverter.DoubleToInt64Bits(number));
                return;
            case byte[] bytes:
                hash.AppendData([(byte)3]);
                AppendHashInt64(hash, bytes.Length);
                hash.AppendData(bytes);
                return;
            default:
                hash.AppendData([(byte)4]);
                var text = Convert.ToString(
                               value,
                               CultureInfo.InvariantCulture)
                           ?? string.Empty;
                var textBytes = Encoding.UTF8.GetBytes(
                    text.Normalize(NormalizationForm.FormC));
                AppendHashInt64(hash, textBytes.Length);
                hash.AppendData(textBytes);
                return;
        }
    }

    private static void AppendHashInt64(
        IncrementalHash hash,
        long value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        hash.AppendData(bytes);
    }

    private static async Task CheckpointAndCloseShadowAsync(
        TelemetryRepository repository,
        string shadowDatabasePath,
        CancellationToken cancellationToken)
    {
        repository.ClearIdleConnectionPool();
        SqliteConnection.ClearAllPools();
        await using (var connection = new SqliteConnection(
                         new SqliteConnectionStringBuilder
                         {
                             DataSource = shadowDatabasePath,
                             Mode = SqliteOpenMode.ReadWrite,
                             Pooling = false,
                             DefaultTimeout = 10
                         }.ToString()))
        {
            await connection.OpenAsync(cancellationToken);
            await using (var checkpoint = connection.CreateCommand())
            {
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await using var reader = await checkpoint.ExecuteReaderAsync(
                    cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw new InvalidDataException(
                        "SQLite returned no WAL checkpoint result.");
                }

                var busy = reader.GetInt64(0);
                var logFrames = reader.GetInt64(1);
                var checkpointedFrames = reader.GetInt64(2);
                if (busy != 0 || logFrames != checkpointedFrames)
                {
                    throw new InvalidDataException(
                        $"The shadow WAL could not be fully checkpointed (busy={busy}, log={logFrames}, checkpointed={checkpointedFrames}).");
                }
            }

            await using (var journalMode = connection.CreateCommand())
            {
                journalMode.CommandText = "PRAGMA journal_mode=DELETE;";
                var mode = Convert.ToString(
                    await journalMode.ExecuteScalarAsync(cancellationToken));
                if (!string.Equals(
                        mode,
                        "delete",
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"The shadow database did not leave WAL mode (reported '{mode}').");
                }
            }
        }

        SqliteConnection.ClearAllPools();
        EnsureNoDatabaseSidecars(shadowDatabasePath);
    }

    private static async Task VerifySealedShadowDatabaseAsync(
        string shadowDatabasePath,
        CancellationToken cancellationToken)
    {
        EnsureNoDatabaseSidecars(shadowDatabasePath);
        await using var connection = new SqliteConnection(
            CreateReadOnlyConnectionString(shadowDatabasePath));
        await connection.OpenAsync(cancellationToken);
        var quickCheck = await ExecuteScalarStringAsync(
            connection,
            "PRAGMA quick_check;",
            cancellationToken);
        var foreignKeyViolations = await ExecuteCountAsync(
            connection,
            "SELECT COUNT(*) FROM pragma_foreign_key_check;",
            cancellationToken);
        if (!string.Equals(
                quickCheck,
                "ok",
                StringComparison.OrdinalIgnoreCase)
            || foreignKeyViolations != 0)
        {
            throw new InvalidDataException(
                "The main shadow database file failed its post-checkpoint integrity check.");
        }
    }

    private static void EnsureNoDatabaseSidecars(string databasePath)
    {
        foreach (var sidecar in new[]
                 {
                     $"{databasePath}-wal",
                     $"{databasePath}-shm",
                     $"{databasePath}-journal"
                 })
        {
            var file = new FileInfo(sidecar);
            file.Refresh();
            if (file.Exists)
            {
                throw new InvalidDataException(
                    $"A SQLite sidecar remained after sealing: {sidecar}");
            }
        }
    }

    private static async Task<string> ExecuteScalarStringAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(
                   await command.ExecuteScalarAsync(cancellationToken))
               ?? string.Empty;
    }

    private static async Task<long> ExecuteCountAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task<long> CountInvalidLogicalKeysAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT provider, session_id, token_ordinal, logical_event_key
            FROM token_samples
            WHERE quality_epoch = $quality_epoch
              AND provider = 'codex'
              AND is_baseline = 0
              AND token_ordinal IS NOT NULL
              AND logical_event_key IS NOT NULL;
            """;
        command.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        long invalid = 0;
        await using var reader = await command.ExecuteReaderAsync(
            cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var expected = EventKeyFactory.CreateLogicalToken(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2));
            if (!string.Equals(
                    expected,
                    reader.GetString(3),
                    StringComparison.Ordinal))
            {
                invalid++;
            }
        }

        return invalid;
    }

    private static async Task WriteJsonLinesAtomicallyAsync<T>(
        string path,
        IEnumerable<T> values,
        CancellationToken cancellationToken)
    {
        var temporaryPath = CreateTemporaryPath(path);
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            await using (var writer = new StreamWriter(
                             stream,
                             new UTF8Encoding(false),
                             64 * 1024,
                             leaveOpen: true))
            {
                foreach (var value in values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await writer.WriteLineAsync(
                        JsonSerializer.Serialize(value, JsonOptions));
                }

                await writer.FlushAsync(cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: false);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private static async Task WriteJsonAtomicallyAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(
            $"{JsonSerializer.Serialize(value, JsonOptions)}\n");
        var temporaryPath = CreateTemporaryPath(path);
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            var actual = await ComputeSha256Async(
                temporaryPath,
                cancellationToken);
            var expected = Convert.ToHexString(SHA256.HashData(bytes))
                .ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    "An atomic JSON artifact changed before publication.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite: false);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private static async Task PublishShadowManifestAsync(
        string path,
        ShadowBuildManifest manifest,
        Func<string, IDisposable> acquireCommitLease,
        Func<CancellationToken, Task> finalProof,
        AccountingShadowRebuildTestHooks? testHooks,
        CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(
            $"{JsonSerializer.Serialize(manifest, JsonOptions)}\n");
        var expectedSha256 = Convert.ToHexString(SHA256.HashData(bytes))
            .ToLowerInvariant();
        var temporaryPath = CreateTemporaryPath(path);
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            await VerifyArtifactHashAsync(
                temporaryPath,
                expectedSha256,
                cancellationToken);
            if (testHooks?.BeforeFinalManifestPublishAsync is not null)
            {
                await testHooks.BeforeFinalManifestPublishAsync(
                    temporaryPath,
                    cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            using var commitLease = acquireCommitLease(temporaryPath);
            await finalProof(cancellationToken);
            if (testHooks?.AfterFinalProofAsync is not null)
            {
                await testHooks.AfterFinalProofAsync(
                    temporaryPath,
                    cancellationToken);
            }

            await VerifyArtifactHashAsync(
                temporaryPath,
                expectedSha256,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            CommitManifestCandidate(temporaryPath, path);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private static async Task VerifyArtifactHashAsync(
        string path,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        var actualSha256 = await ComputeSha256Async(
            path,
            cancellationToken);
        if (!string.Equals(
                actualSha256,
                expectedSha256,
                StringComparison.Ordinal))
        {
            throw SourceChanged(
                $"A sealed artifact changed before publication: {path}");
        }
    }

    private static IReadOnlyList<string> DecodeJsonLines(
        byte[] bytes,
        string artifactName)
    {
        string text;
        try
        {
            text = new UTF8Encoding(
                    encoderShouldEmitUTF8Identifier: false,
                    throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw Validation(
                "source_manifest_invalid",
                $"The {artifactName} is not valid UTF-8: {exception.Message}");
        }

        if (text.Length == 0)
        {
            return [];
        }

        var split = text.Split('\n');
        var lines = new List<string>(split.Length);
        for (var index = 0; index < split.Length; index++)
        {
            var line = split[index].TrimEnd('\r');
            if (index == split.Length - 1 && line.Length == 0)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                throw Validation(
                    "source_manifest_invalid",
                    $"The {artifactName} contains an empty record.");
            }

            lines.Add(line);
        }

        return lines;
    }

    private static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(
                await SHA256.HashDataAsync(stream, cancellationToken))
            .ToLowerInvariant();
    }

    private static string CreateReadOnlyConnectionString(string path)
    {
        return new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 10
        }.ToString();
    }

    private static string RequireAbsolutePath(
        IReadOnlyDictionary<string, string> values,
        string key)
    {
        if (!values.TryGetValue(key, out var value)
            || string.IsNullOrWhiteSpace(value))
        {
            throw Validation(
                "missing_required_option",
                $"The required option '{key}' is missing.");
        }

        if (!Path.IsPathFullyQualified(value))
        {
            throw Validation(
                "relative_path",
                $"The option '{key}' requires an absolute path.");
        }

        return Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(value));
    }

    private static OutputDirectorySeal AcquireOutputDirectorySeal(
        ShadowBuildOptions options,
        LoadedPlan plan,
        bool requireEmpty)
    {
        if (!Directory.Exists(options.OutputDirectory)
            || PathContainsExistingReparsePoint(options.OutputDirectory)
            || PathContainsExistingReparsePoint(options.PlanDirectory)
            || PathContainsExistingReparsePoint(plan.Manifest.SessionsRoot)
            || (plan.Manifest.ArchiveRoot is not null
                && PathContainsExistingReparsePoint(
                    plan.Manifest.ArchiveRoot))
            || (plan.Manifest.IdentitySessionsRoot is not null
                && PathContainsExistingReparsePoint(
                    plan.Manifest.IdentitySessionsRoot))
            || (plan.Manifest.IdentityArchiveRoot is not null
                && PathContainsExistingReparsePoint(
                    plan.Manifest.IdentityArchiveRoot))
            || PathContainsExistingReparsePoint(
                plan.Manifest.SourceDatabasePath))
        {
            throw SourceChanged(
                "A rebuild path disappeared or became a reparse point.");
        }

        if (requireEmpty
            && Directory.EnumerateFileSystemEntries(
                    options.OutputDirectory)
                .Any())
        {
            throw SourceChanged(
                "The shadow output directory was not empty when it was acquired.");
        }

        SafeFileHandle? retainedHandle = null;
        try
        {
            var outputPhysical = ResolvePhysicalPath(
                options.OutputDirectory,
                retainWithoutDeleteShare: true,
                out retainedHandle);
            var planPhysical = ResolvePhysicalPath(
                options.PlanDirectory,
                retainWithoutDeleteShare: false,
                out _);
            var sessionsPhysical = ResolvePhysicalPath(
                plan.Manifest.SessionsRoot,
                retainWithoutDeleteShare: false,
                out _);
            var archivePhysical = plan.Manifest.ArchiveRoot is null
                ? null
                : ResolvePhysicalPath(
                    plan.Manifest.ArchiveRoot,
                    retainWithoutDeleteShare: false,
                    out _);
            var identitySessionsPhysical =
                plan.Manifest.IdentitySessionsRoot is null
                    ? null
                    : ResolvePhysicalPath(
                        plan.Manifest.IdentitySessionsRoot,
                        retainWithoutDeleteShare: false,
                        out _);
            var identityArchivePhysical =
                plan.Manifest.IdentityArchiveRoot is null
                    ? null
                    : ResolvePhysicalPath(
                        plan.Manifest.IdentityArchiveRoot,
                        retainWithoutDeleteShare: false,
                        out _);
            var databasePhysical = ResolvePhysicalPath(
                plan.Manifest.SourceDatabasePath,
                retainWithoutDeleteShare: false,
                out _);
            if (PathsOverlap(outputPhysical, planPhysical)
                || PathsOverlap(outputPhysical, sessionsPhysical)
                || (archivePhysical is not null
                    && PathsOverlap(
                        outputPhysical,
                        archivePhysical))
                || (identitySessionsPhysical is not null
                    && PathsOverlap(
                        outputPhysical,
                        identitySessionsPhysical))
                || (identityArchivePhysical is not null
                    && PathsOverlap(
                        outputPhysical,
                        identityArchivePhysical))
                || PathsOverlap(outputPhysical, databasePhysical))
            {
                throw SourceChanged(
                    "The physical shadow output path overlaps a sealed input.");
            }

            foreach (var source in plan.SourceRecords)
            {
                if (PathContainsExistingReparsePoint(source.Path))
                {
                    throw SourceChanged(
                        "A planned JSONL source became a reparse point.");
                }

                var sourcePhysical = ResolvePhysicalPath(
                    source.Path,
                    retainWithoutDeleteShare: false,
                    out _);
                var expectedRoot = IsPhysicalActiveSourceKind(
                    source.SourceKind)
                    ? sessionsPhysical
                    : archivePhysical;
                if (expectedRoot is null
                    || !IsSameOrDescendant(
                        sourcePhysical,
                        expectedRoot))
                {
                    throw SourceChanged(
                        "A planned JSONL source no longer belongs to the physical sessions root.");
                }
            }

            return new OutputDirectorySeal(
                outputPhysical,
                retainedHandle);
        }
        catch
        {
            retainedHandle?.Dispose();
            throw;
        }
    }

    private static string ResolvePhysicalPath(
        string path,
        bool retainWithoutDeleteShare,
        out SafeFileHandle? retainedHandle)
    {
        retainedHandle = null;
        var fullPath = Path.GetFullPath(path);
        if (!OperatingSystem.IsWindows())
        {
            return fullPath;
        }

        var isDirectory = Directory.Exists(fullPath);
        var shareMode = FileShareRead | FileShareWrite;
        if (!retainWithoutDeleteShare)
        {
            shareMode |= FileShareDelete;
        }

        var handle = CreateFileW(
            fullPath,
            0,
            shareMode,
            IntPtr.Zero,
            OpenExisting,
            isDirectory ? FileFlagBackupSemantics : 0,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException(
                $"Could not acquire a physical path handle for '{fullPath}' (Win32 {error}).");
        }

        var builder = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(
            handle,
            builder,
            (uint)builder.Capacity,
            0);
        if (length == 0)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException(
                $"Could not resolve the physical path for '{fullPath}' (Win32 {error}).");
        }

        if (length >= builder.Capacity)
        {
            builder = new StringBuilder(checked((int)length + 1));
            length = GetFinalPathNameByHandleW(
                handle,
                builder,
                (uint)builder.Capacity,
                0);
            if (length == 0 || length >= builder.Capacity)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException(
                    $"Could not resolve the complete physical path for '{fullPath}' (Win32 {error}).");
            }
        }

        var resolved = NormalizeWindowsFinalPath(builder.ToString());
        if (retainWithoutDeleteShare)
        {
            retainedHandle = handle;
        }
        else
        {
            handle.Dispose();
        }

        return resolved;
    }

    private static string NormalizeWindowsFinalPath(string path)
    {
        const string uncPrefix = @"\\?\UNC\";
        const string localPrefix = @"\\?\";
        if (path.StartsWith(
                uncPrefix,
                StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(
                @"\\" + path[uncPrefix.Length..]);
        }

        if (path.StartsWith(
                localPrefix,
                StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(path[localPrefix.Length..]);
        }

        return Path.GetFullPath(path);
    }

    private static void CommitManifestCandidate(
        string temporaryPath,
        string finalPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(temporaryPath, finalPath, overwrite: false);
            return;
        }

        if (CreateHardLinkW(
                finalPath,
                temporaryPath,
                IntPtr.Zero))
        {
            return;
        }

        var error = Marshal.GetLastWin32Error();
        throw new IOException(
            $"Could not atomically commit the exact shadow manifest candidate (Win32 {error}).");
    }

    private static bool PathsEqual(string first, string second)
    {
        return string.Equals(
            Path.GetFullPath(first),
            Path.GetFullPath(second),
            PathComparison);
    }

    private static bool IsPhysicalActiveSourceKind(string? sourceKind)
    {
        return string.Equals(
                   sourceKind,
                   "active",
                   StringComparison.Ordinal)
               || string.Equals(
                   sourceKind,
                   "active_mapped",
                   StringComparison.Ordinal);
    }

    private static bool PathContainsExistingReparsePoint(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root))
        {
            throw Validation(
                "invalid_path",
                "A shadow rebuild path has no filesystem root.");
        }

        var current = root;
        foreach (var segment in fullPath[root.Length..].Split(
                     new[]
                     {
                         Path.DirectorySeparatorChar,
                         Path.AltDirectorySeparatorChar
                     },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (FileNotFoundException)
            {
                break;
            }
            catch (DirectoryNotFoundException)
            {
                break;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool PathsOverlap(string first, string second)
    {
        return IsSameOrDescendant(first, second)
               || IsSameOrDescendant(second, first);
    }

    private static bool IsSameOrDescendant(
        string candidate,
        string ancestor)
    {
        var relative = Path.GetRelativePath(ancestor, candidate);
        return relative == "."
               || (!Path.IsPathRooted(relative)
                   && relative != ".."
                   && !relative.StartsWith(
                       $"..{Path.DirectorySeparatorChar}",
                       StringComparison.Ordinal)
                   && !relative.StartsWith(
                       $"..{Path.AltDirectorySeparatorChar}",
                       StringComparison.Ordinal));
    }

    private static string? ReadNullableString(
        SqliteDataReader reader,
        int ordinal)
    {
        return reader.IsDBNull(ordinal)
            ? null
            : reader.GetString(ordinal);
    }

    private static void AddNullable(
        SqliteCommand command,
        string name,
        object? value)
    {
        command.Parameters.AddWithValue(
            name,
            value ?? DBNull.Value);
    }

    private static void AddVectorParameters(
        SqliteCommand command,
        string prefix,
        TokenVector vector)
    {
        command.Parameters.AddWithValue(
            $"${prefix}_input",
            vector.Input);
        command.Parameters.AddWithValue(
            $"${prefix}_cached",
            vector.CachedInput);
        command.Parameters.AddWithValue(
            $"${prefix}_cache_write",
            vector.CacheWriteInput);
        command.Parameters.AddWithValue(
            $"${prefix}_output",
            vector.Output);
        command.Parameters.AddWithValue(
            $"${prefix}_reasoning",
            vector.ReasoningOutput);
        command.Parameters.AddWithValue(
            $"${prefix}_total",
            vector.Total);
    }

    private static string CreateTemporaryPath(string path)
    {
        return $"{path}.tmp-{Guid.NewGuid():N}";
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static async Task WriteEventBestEffortAsync<T>(
        TextWriter writer,
        T value)
    {
        try
        {
            await writer.WriteLineAsync(
                JsonSerializer.Serialize(value, JsonOptions));
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or ObjectDisposedException)
        {
        }
    }

    private static bool IsOperationalFailure(Exception exception)
    {
        return exception is IOException
            or UnauthorizedAccessException
            or SqliteException
            or CryptographicException
            or JsonException
            or InvalidDataException
            or NotSupportedException;
    }

    private static ShadowBuildValidationException Validation(
        string code,
        string message)
    {
        return new ShadowBuildValidationException(code, message);
    }

    private static ShadowSourceChangedException SourceChanged(
        string message)
    {
        return new ShadowSourceChangedException(message);
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint GenericRead = 0x80000000;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    [DllImport(
        "kernel32.dll",
        CharSet = CharSet.Unicode,
        SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport(
        "kernel32.dll",
        CharSet = CharSet.Unicode,
        SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file,
        StringBuilder filePath,
        uint filePathLength,
        uint flags);

    [DllImport(
        "kernel32.dll",
        CharSet = CharSet.Unicode,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(
        string fileName,
        string existingFileName,
        IntPtr securityAttributes);

    private sealed class OutputDirectorySeal : IDisposable
    {
        private SafeFileHandle? _handle;

        public OutputDirectorySeal(
            string physicalPath,
            SafeFileHandle? handle)
        {
            PhysicalPath = physicalPath;
            _handle = handle;
        }

        public string PhysicalPath { get; }

        public void Dispose()
        {
            Interlocked.Exchange(ref _handle, null)?.Dispose();
        }
    }

    private sealed class CompositeLease : IDisposable
    {
        private IReadOnlyList<IDisposable>? _leases;

        public CompositeLease(IReadOnlyList<IDisposable> leases)
        {
            _leases = leases;
        }

        public void Dispose()
        {
            var leases = Interlocked.Exchange(ref _leases, null);
            if (leases is null)
            {
                return;
            }

            foreach (var lease in leases.Reverse())
            {
                lease.Dispose();
            }
        }
    }

    private sealed record ShadowBuildOptions(
        string PlanDirectory,
        string OutputDirectory);

    private sealed record AccountingRebuildPlanArtifact(
        int FormatVersion,
        string Kind,
        string ImplementedPhase,
        int SchemaVersion,
        string SourceDatabasePath,
        string SourceDatabaseMainFileSha256,
        string SourceDatabaseJournalMode,
        long SourceDatabaseInitialDataVersion,
        string BackupPath,
        string BackupLogicalSnapshotSha256,
        string SessionsRoot,
        string? ArchiveRoot,
        string? IdentitySessionsRoot,
        string? IdentityArchiveRoot,
        string? SourceScopeProof,
        string SourceManifestPath,
        string SourceManifestSha256,
        int SourceFileCount);

    private sealed record AccountingRebuildSourceArtifact(
        string Path,
        string? OriginalSourcePath,
        string? SourceKind,
        long Length,
        DateTimeOffset Mtime,
        string? CanonicalSessionId,
        string? MetadataSessionId,
        string ContinuityFingerprint);

    private sealed record LoadedPlan(
        AccountingRebuildPlanArtifact Manifest,
        IReadOnlyList<AccountingRebuildSourceArtifact> SourceRecords,
        string PlanManifestPath,
        string PlanManifestSha256);

    private sealed record ReplaySourceMapRecord(
        int SourceManifestIndex,
        string SourcePath,
        string? OriginalSourcePath,
        string SourceKind,
        string ReplayPath,
        long SealedLength,
        long ObservedLength,
        long IgnoredSuffixBytes,
        DateTimeOffset Mtime,
        string? CanonicalSessionId,
        string ContinuityFingerprint);

    private sealed record BackfillRunSummary(
        int Batches,
        long ExactSamplesWritten,
        double CoveragePercent,
        bool Completed,
        string TerminalStatus);

    private sealed record AccountingRow(
        string EventKey,
        string? RawEventKey,
        string? LogicalEventKey,
        long? TokenOrdinal,
        string? SemanticFingerprint,
        string Provider,
        string SessionId,
        TokenVector Delta,
        bool IsBaseline,
        int QualityEpoch,
        string SourcePath,
        string? ParentSessionId,
        string SessionKind)
    {
        public string StableNewIdentity =>
            $"{Provider}\u001f{LogicalEventKey}\u001f{TokenOrdinal}\u001f{SemanticFingerprint}";
    }

    private sealed record RawReplayEvidence(
        AccountingRow? CurrentExact,
        string OriginalSourcePath,
        long TokenOrdinal,
        bool ProvenForkBaseline,
        string Evidence);

    private sealed record ReplayFileIdentity(
        string SessionId,
        long TokenEvents);

    private sealed record ReplayHealthResult(
        bool Passed,
        int CheckpointCount,
        int DegradedFileCount,
        int UnprovenGapFileCount,
        int SuffixPendingFileCount);

    private sealed record AuditRecord(
        string? OldEventKey,
        string? NewLogicalEventKey,
        string? SourcePath,
        string SessionId,
        long? TokenOrdinal,
        string MergeReason,
        string Certainty,
        string Evidence,
        TokenVector OldDelta,
        TokenVector NewDelta);

    private sealed record AuditResult(
        IReadOnlyList<AuditRecord> Records,
        TokenVector OldActiveExact,
        TokenVector ShadowExact,
        TokenVector PathDuplicate,
        TokenVector ForkBaseline,
        TokenVector LegacyBaseline,
        TokenVector ConservativeUnknown,
        TokenVector RecoveredExact,
        TokenVector Unexplained,
        TokenVector AuditNewAllocation);

    private sealed record ShadowIntegrityResult(
        string QuickCheck,
        long ForeignKeyViolations,
        long LogicalDuplicateGroups,
        long InvalidExactRows,
        long LogicalConflictGroups,
        bool ConservationPassed,
        bool RepositoryProjectionPassed);

    private sealed record ShadowBuildSummary(
        int FormatVersion,
        string Status,
        bool Authoritative,
        string RequiresArtifact,
        bool ActivationEligible,
        IReadOnlyList<string> ActivationBlockers,
        string SourceScope,
        string SourceScopeProof,
        bool ReplayHealthPassed,
        int ReplayCheckpointCount,
        int ReplayDegradedFileCount,
        int ReplayUnprovenGapFileCount,
        int ReplaySuffixPendingFileCount,
        bool RequiresLiveGenerationCheck,
        int SourceFileCount,
        int IndependentCreateThreadCandidateCount,
        int IndependentCreateThreadProofCount,
        int IndependentCreateThreadRejectedCandidateCount,
        int IndependentCreateThreadConflictCount,
        string IndependentCreateThreadProofPath,
        string IndependentCreateThreadProofSha256,
        bool FirstPassReplayCompleted,
        string FirstPassTerminalStatus,
        double FirstPassCoveragePercent,
        int FirstPassBatchCount,
        long FirstPassExactSamplesChanged,
        long FirstPassExactTokens,
        bool SecondPassExecuted,
        string SecondPassStatus,
        long SecondPassExactTokenDelta,
        long SecondPassExactRowDelta,
        long OldActiveExactTokens,
        long ShadowExactTokens,
        long PathDuplicateTokens,
        long ForkBaselineTokens,
        long LegacyBaselineTokens,
        long ConservativeUnknownTokens,
        long RecoveredExactTokens,
        long UnexplainedDecreaseTokens,
        TokenVector OldActiveExact,
        TokenVector ShadowExact,
        TokenVector PathDuplicate,
        TokenVector ForkBaseline,
        TokenVector LegacyBaseline,
        TokenVector ConservativeUnknown,
        TokenVector RecoveredExact,
        TokenVector Unexplained,
        TokenVector AuditNewAllocation,
        string QuickCheck,
        long ForeignKeyViolations,
        long LogicalDuplicateGroups,
        long InvalidExactRows,
        long LogicalConflictGroups,
        bool ConservationPassed,
        bool RepositoryProjectionPassed,
        string LogicalDataSha256);

    private sealed record ShadowBuildManifest(
        int FormatVersion,
        string Kind,
        string ImplementedPhase,
        string Status,
        bool Authoritative,
        bool ActivationEligible,
        string ActivationScope,
        string SourceScopeProof,
        bool RequiresLiveGenerationCheck,
        string SourcePlanManifestSha256,
        string SourceBackupLogicalSnapshotSha256,
        string SourceManifestSha256,
        int SourceFileCount,
        string ShadowDatabasePath,
        string ShadowDatabaseSha256,
        string ReplaySourceMapPath,
        string ReplaySourceMapSha256,
        string IndependentCreateThreadProofPath,
        string IndependentCreateThreadProofSha256,
        string AuditPath,
        string AuditSha256,
        string SummaryPath,
        string SummarySha256,
        string LogicalDataSha256,
        long ShadowWalBytes);

    private sealed record ShadowBuildResult(
        int SourceFileCount,
        long OldActiveExactTokens,
        long ShadowExactTokens,
        long SecondPassExactTokenDelta,
        long PathDuplicateTokens,
        long UnexplainedDecreaseTokens,
        string LogicalDataSha256,
        string ShadowDatabasePath,
        string AuditPath,
        string SummaryPath,
        string ShadowManifestPath);

    private readonly record struct TokenVector(
        long Input,
        long CachedInput,
        long CacheWriteInput,
        long Output,
        long ReasoningOutput,
        long Total)
    {
        public static TokenVector Zero => new(0, 0, 0, 0, 0, 0);

        [JsonIgnore]
        public bool IsZero =>
            Input == 0
            && CachedInput == 0
            && CacheWriteInput == 0
            && Output == 0
            && ReasoningOutput == 0
            && Total == 0;

        [JsonIgnore]
        public bool HasNegative =>
            Input < 0
            || CachedInput < 0
            || CacheWriteInput < 0
            || Output < 0
            || ReasoningOutput < 0
            || Total < 0;

        public bool IsComponentwiseAtMost(TokenVector other) =>
            Input <= other.Input
            && CachedInput <= other.CachedInput
            && CacheWriteInput <= other.CacheWriteInput
            && Output <= other.Output
            && ReasoningOutput <= other.ReasoningOutput
            && Total <= other.Total;

        public static TokenVector operator +(
            TokenVector left,
            TokenVector right)
        {
            return new TokenVector(
                checked(left.Input + right.Input),
                checked(left.CachedInput + right.CachedInput),
                checked(left.CacheWriteInput + right.CacheWriteInput),
                checked(left.Output + right.Output),
                checked(left.ReasoningOutput + right.ReasoningOutput),
                checked(left.Total + right.Total));
        }

        public static TokenVector operator -(
            TokenVector left,
            TokenVector right)
        {
            return new TokenVector(
                checked(left.Input - right.Input),
                checked(left.CachedInput - right.CachedInput),
                checked(left.CacheWriteInput - right.CacheWriteInput),
                checked(left.Output - right.Output),
                checked(left.ReasoningOutput - right.ReasoningOutput),
                checked(left.Total - right.Total));
        }
    }

    private sealed class ShadowBuildValidationException : Exception
    {
        public ShadowBuildValidationException(
            string errorCode,
            string message)
            : base(message)
        {
            ErrorCode = errorCode;
        }

        public string ErrorCode { get; }
    }

    private sealed class ShadowSourceChangedException : Exception
    {
        public ShadowSourceChangedException(string message)
            : base(message)
        {
        }
    }
}
