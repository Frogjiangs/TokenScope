using System.Diagnostics;
using System.Text.Json;
using TokenScope.Core.Accounting;
using TokenScope.Core.Configuration;
using TokenScope.Core.Domain;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

namespace TokenScope.Core.History;

public sealed partial class CodexHistoryBackfill
{
    private const string DiagnosticSourceId = "codex-history-backfill";
    private const string ContinuityScope = "history";
    // Keep routine replay inexpensive, but do not let a long-running sweep
    // miss files that Codex moves into an archive before the sweep completes.
    private const int SweepManifestReuseBatchLimit = 8;
    private const int ForkDeclarationScanBytes = 16 * 1024 * 1024;
    // One reader buffer. The declaration is normally the first record.
    private const int ForkDeclarationHeadBytes = SharedJsonlReader.DefaultChunkBytes;
    private const string DirectCreateThreadProofKind =
        "codex_app_create_thread";
    private const string NestedCreateThreadProofKind =
        "exec_nested_codex_app_create_thread";
    private const string TargetedRootDeferredPrefix =
        "targeted_root_deferred:";
    private const string OversizedNonTokenLineReason =
        SharedJsonlReader.OversizedNonTokenLineReason;
    private static readonly TimeSpan MaximumCreateThreadProofLead =
        TimeSpan.FromMinutes(5);
    // A child can only restate parent records that existed when it forked.
    // The margin absorbs a parent turn that was still finishing at that time.
    private static readonly TimeSpan ForkAncestryMargin = TimeSpan.FromMinutes(5);
    private const int SourceStartProbeBytes = 2 * 1024 * 1024;
    private const int ForkCoverageProbeBytes = 8 * 1024 * 1024;
    private readonly Dictionary<string, (long Length, DateTimeOffset StartedAt)> _sourceStartedAt =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long?> _sourceHistoryStartOrdinals = new(StringComparer.OrdinalIgnoreCase);
    private const int ModelProbeBytes = 4 * 1024 * 1024;
    private const int ModelProbeChunkBytes = 512 * 1024;
    private bool _missingModelRepairChecked;
    private readonly HashSet<string> _serviceTierScanFailures =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly CodexEventParser _parser;
    private readonly TelemetryRepository _repository;
    private readonly SourcePathStatusRegistry _sourcePathStatuses;
    private readonly SafeSourceTreeScanner _sourceTreeScanner;
    private readonly FixtureSources? _fixture;
    private readonly string? _fixtureDecodedRoot;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private HistorySweepManifest? _activeSweepManifest;
    private readonly Dictionary<string, long> _lastAttemptBySource =
        new(StringComparer.OrdinalIgnoreCase);
    private long _attemptSequence;
    private bool _oversizedRescanChecked;

    public CodexHistoryBackfill(
        CodexEventParser parser,
        TelemetryRepository repository,
        SourcePathStatusRegistry? sourcePathStatuses = null,
        ISourceTreeAccess? sourceTreeAccess = null,
        FixtureSources? fixture = null)
    {
        _parser = parser;
        _repository = repository;
        _sourcePathStatuses = sourcePathStatuses ?? new SourcePathStatusRegistry();
        _sourceTreeScanner = new SafeSourceTreeScanner(
            _sourcePathStatuses,
            fixture?.SourceTreeAccess ?? sourceTreeAccess);
        _fixture = fixture;
        _fixtureDecodedRoot = fixture is null
            ? null : Path.Combine(fixture.DecodedHistoryRoot, Guid.NewGuid().ToString("N"));
    }

    public SourcePathStatusRegistry SourcePathStatuses => _sourcePathStatuses;

    public async Task<HistoryBackfillBatchResult> RunBatchAsync(
        HistoryBackfillOptions options,
        bool isSystemIdle,
        CancellationToken cancellationToken = default)
    {
        options = options.Normalize();
        if (_fixture is not null)
        {
            // Only this backfill may contribute decoded scratch input. In
            // particular, the database directory is not a source namespace.
            options = options with { DecodedSourcesRoot = _fixtureDecodedRoot };
            _fixture.RequireSourcePath(options.SessionsRoot);
        }
        if (!options.Enabled)
        {
            return EmptyResult(HistoryBackfillBatchStatus.Disabled);
        }

        if (!Directory.Exists(options.SessionsRoot))
        {
            if (options.OnlyWhenIdle && !isSystemIdle)
            {
                return EmptyResult(HistoryBackfillBatchStatus.WaitingForIdle);
            }

            throw new DirectoryNotFoundException(options.SessionsRoot);
        }

        await _runGate.WaitAsync(cancellationToken);
        try
        {
            var active = options.ActiveLane || options.OnlyWhenIdle && !isSystemIdle;
            // A button request may be routed to either lane. If the active lane
            // runs first, the next cold turn still owes the requested check.
            if (options.RecheckQuietTails || (!active && !options.ScheduledSweep))
                _quietTails.Clear();
            if (active) return await RunActiveBatchAsync(options, cancellationToken);

            var result = await RunExclusiveBatchAsync(
                options,
                cancellationToken);
            if (result.Status is not HistoryBackfillBatchStatus.Progress
                and not HistoryBackfillBatchStatus.WaitingForIdle)
            {
                _activeSweepManifest = null;
            }

            return result;
        }
        catch
        {
            _activeSweepManifest = null;
            throw;
        }
        finally
        {
            _runGate.Release();
        }
    }

    private HistorySweepManifest DiscoverSweepFiles(
        IReadOnlyList<string> roots,
        CancellationToken cancellationToken)
    {
        var normalizedRoots = roots
            .Select(Path.GetFullPath)
            .ToArray();
        if (_activeSweepManifest is not null
            && _activeSweepManifest.Roots.SequenceEqual(
                normalizedRoots,
                StringComparer.OrdinalIgnoreCase)
            && _activeSweepManifest.BatchesSinceDiscovery
                < SweepManifestReuseBatchLimit)
        {
            _activeSweepManifest = _activeSweepManifest with
            {
                BatchesSinceDiscovery =
                    _activeSweepManifest.BatchesSinceDiscovery + 1
            };
            return _activeSweepManifest;
        }

        var sourceScans = normalizedRoots
            .Select(
                root => _sourceTreeScanner.Scan(
                    root,
                    "*.jsonl*",
                    ContinuityScope,
                    cancellationToken,
                    path => (path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                             || path.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase))
                            && IsFixtureHistorySource(path)))
            .ToArray();
        var sourceFailures = sourceScans.Sum(static scan => scan.Failures);
        var discovered = sourceScans
            .SelectMany(static scan => scan.Files)
            .DistinctBy(
                static file => file.FullName,
                StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var files = discovered
            .Where(static file => file.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static file => file.LastWriteTimeUtc)
            .ThenBy(
                static file => file.FullName,
                StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _activeSweepManifest = new HistorySweepManifest(
            normalizedRoots,
            files,
            discovered.Where(static file => file.Name.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase)).ToArray(),
            sourceFailures,
            BatchesSinceDiscovery: 0);
        var currentPaths = files.Select(static file => file.FullName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in _lastAttemptBySource.Keys
                     .Where(path => !currentPaths.Contains(path)).ToArray())
        {
            _lastAttemptBySource.Remove(path);
        }
        foreach (var path in _quietTails.Keys
                     .Where(path => !currentPaths.Contains(path)).ToArray())
        {
            _quietTails.Remove(path);
        }
        return _activeSweepManifest;
    }

    internal static bool CanReuseReconciledFiles(bool uninterrupted, TimeSpan elapsed) =>
        uninterrupted && elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMilliseconds(100);

    private async Task<bool> ReconcileGrownCompletedCheckpointsAsync(
        IEnumerable<FileInfo> files,
        IDictionary<string, HistoryBackfillCheckpoint> checkpoints,
        HistoryBackfillOptions options,
        CancellationToken cancellationToken)
    {
        var uninterrupted = _fixture is null;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!IsFixtureHistorySource(file.FullName)) continue;
                file.RefreshLive();
                if (!file.Exists)
                {
                    uninterrupted = false;
                    continue;
                }
                if (!checkpoints.TryGetValue(file.FullName, out var checkpoint)) continue;
                if (options.ScheduledSweep && checkpoint.ByteOffset > 0
                    && checkpoint.State != "invalidated"
                    && (checkpoint.State is "paused" or "pending" || file.Length != checkpoint.FileLength
                        || HasSourceMetadataChange(file, checkpoint))
                    && IsActivePath(file.FullName, options))
                {
                    _repository.ActiveTokens.QueueIfChanged(file);
                    continue;
                }
                if (!string.Equals(
                        checkpoint.State,
                        "complete",
                        StringComparison.Ordinal)
                    || file.Length <= checkpoint.ByteOffset)
                {
                    continue;
                }

                var pending = checkpoint with
                {
                    FileLength = file.Length,
                    LastWriteAt = new DateTimeOffset(file.LastWriteTimeUtc),
                    State = "pending",
                    PendingReason = "source_grew_after_complete",
                    UpdatedAt = DateTimeOffset.UtcNow,
                    CompletedAt = null
                };
                uninterrupted = false;
                await _repository.UpsertHistoryBackfillCheckpointAsync(
                    pending,
                    cancellationToken);
                checkpoints[file.FullName] = pending;
            }
            catch (Exception exception) when (
                SourcePathStatusRegistry.IsRecoverableSourceException(exception))
            {
                uninterrupted = false;
                // Discovery can race an active-to-archive move. The scanner's
                // next refresh will surface the canonical path without making
                // a stale completed checkpoint look current.
            }
        }
        return uninterrupted;
    }

    private async Task<HistoryBackfillBatchResult> RunExclusiveBatchAsync(
        HistoryBackfillOptions options,
        CancellationToken cancellationToken)
    {
        var roots = new[] { options.SessionsRoot }
            .Concat(options.AdditionalSessionsRoots)
            .Concat(options.DecodedSourcesRoot is { } decodedRoot
                ? new[] { decodedRoot }
                : Array.Empty<string>())
            .Where(root => (_fixture is null || _fixture.AllowsSourcePath(root)) && Directory.Exists(root))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (!_oversizedRescanChecked && (!options.ScheduledSweep
            || !await _repository.HasActiveOversizedSourcesAsync(options, cancellationToken)))
        {
            await _repository.ReopenOversizedHistoryCheckpointsOnceAsync(
                cancellationToken);
            _oversizedRescanChecked = true;
        }

        var now = DateTimeOffset.UtcNow;
        long bytesInspected = 0;
        var filesTouched = 0;
        var assessmentAttempts = 0;
        var attemptedFiles = 0;
        var filesCompleted = 0;
        long batchTokenEvents = 0;
        long batchExactSamplesWritten = 0;
        long batchParseErrors = 0;
        long batchOversized = 0;

        // The priority candidate comes from collector checkpoints, which can
        // still name the active path after Codex has moved the rollout into
        // archived_sessions. A vanished path must be skipped here: it used to
        // throw from FileInfo.Length on every batch, so one archived session
        // stalled the whole backfill and every later source stayed pending.
        var priorityAssessment =
            await _repository.GetNextPriorityHistoryByteZeroRootAsync(
                now - options.MinimumFileAge,
                Math.Min(
                    options.MaxBytesPerBatch,
                    TargetedRootMaximumSourceBytes),
                path => (!options.ScheduledSweep || !_repository.ActiveTokens.Owns(path, options))
                        && IsFixtureHistorySource(path)
                        && roots.Any(root => IsPathWithin(path, root))
                        && !HasExistingReparsePoint(path, roots)
                        && File.Exists(path),
                cancellationToken);
        if (priorityAssessment is not null)
        {
            assessmentAttempts++;
            attemptedFiles++;
            var priorityPath = Path.GetFullPath(priorityAssessment.SourcePath);
            if (IsFixtureHistorySource(priorityPath) && roots.Any(root => IsPathWithin(priorityPath, root))
                && !HasExistingReparsePoint(priorityPath, roots))
            {
                try
                {
                    filesTouched = 1;
                    if (priorityAssessment.Kind
                            == HistoryByteZeroRootAssessmentKind.Eligible
                        && priorityAssessment.Candidate is { } priorityCandidate)
                    {
                        var targeted =
                            await RepairNoHistoryParentlessRootExclusiveAsync(
                                priorityCandidate,
                                roots,
                                options.MinimumFileAge,
                                cancellationToken);
                        bytesInspected = priorityCandidate.SealedLength;
                        batchTokenEvents = targeted.TokenEvents;
                        batchExactSamplesWritten = targeted.ExactSamplesChanged;
                        if (targeted.Applied)
                        {
                            filesCompleted = 1;
                        }
                        else
                        {
                            await PersistTargetedRootDeferralAsync(
                                new FileInfo(priorityPath),
                                priorityAssessment,
                                targeted.Reason,
                                cancellationToken);
                        }
                    }
                    else
                    {
                        await PersistTargetedRootDeferralAsync(
                            new FileInfo(priorityPath),
                            priorityAssessment,
                            priorityAssessment.Reason,
                            cancellationToken);
                    }
                }
                catch (Exception exception) when (
                    SourcePathStatusRegistry.IsRecoverableSourceException(exception))
                {
                    // The file moved between selection and repair. Leave it
                    // untouched; the sweep below discovers the archived copy
                    // and this batch still makes progress on other sources.
                    filesTouched = 0;
                }
            }
        }

        var manifest = DiscoverSweepFiles(roots, cancellationToken);
        var files = manifest.Files;
        var sourceFailures = manifest.SourceFailures;
        var stored = await _repository.GetHistoryBackfillCheckpointsAsync(cancellationToken);
        var checkpoints = stored.ToDictionary(
            pair => pair.Key,
            pair => pair.Value,
            StringComparer.OrdinalIgnoreCase);
        var reconcileStarted = Stopwatch.GetTimestamp();
        var uninterrupted = await ReconcileGrownCompletedCheckpointsAsync(
            files,
            checkpoints,
            options,
            cancellationToken);
        var availableFiles = new List<FileInfo>(files.Length);
        long totalBytes = 0;
        foreach (var file in files)
        {
            try
            {
                if (!IsFixtureHistorySource(file.FullName)) continue;
                if (!CanReuseReconciledFiles(uninterrupted, Stopwatch.GetElapsedTime(reconcileStarted)))
                    file.RefreshLive();
                if (!file.Exists)
                {
                    continue;
                }

                totalBytes = checked(totalBytes + file.Length);
                availableFiles.Add(file);
            }
            catch (Exception exception) when (
                SourcePathStatusRegistry.IsRecoverableSourceException(exception))
            {
                sourceFailures++;
            }
        }

        files = availableFiles.ToArray();
        if (_activeSweepManifest is not null)
        {
            _activeSweepManifest = _activeSweepManifest with
            {
                Files = files,
                SourceFailures = sourceFailures
            };
        }
        var canonicalSources = files
            .Select(
                file => new
                {
                    SessionId = ExtractCanonicalSessionIdFromPath(file.FullName),
                    File = file
                })
            .Where(static item => item.SessionId is not null)
            .GroupBy(static item => item.SessionId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static group => group.Key,
                static group => group.Select(static item => item.File).ToArray(),
                StringComparer.OrdinalIgnoreCase);
        if (!_missingModelRepairChecked)
        {
            _missingModelRepairChecked = true;
            await RepairMissingSessionModelsAsync(
                canonicalSources,
                options,
                cancellationToken);
        }

        RefreshSourceInventory(
            roots,
            files,
            manifest,
            checkpoints,
            canonicalSources,
            now,
            options.DecodedSourcesRoot);
        bytesInspected += await MaterializeBlockedCompressedSourcesAsync(
            options,
            cancellationToken);
        // Never stored on the lane, sweep manifest or options: even a reused
        // manifest must start the next batch with fresh directory checks.
        var checkedDirectories = new HashSet<string>(StringComparer.Ordinal);
        var serviceTierScan = await BackfillServiceTiersAsync(
            files,
            checkpoints,
            options,
            bytesInspected,
            checkedDirectories,
            cancellationToken);
        var serviceTierScanPending = serviceTierScan.Pending;
        // Real reads: they count against the batch budget and tell the
        // scheduler this batch made progress rather than idled.
        bytesInspected += serviceTierScan.BytesScanned;

        var eligible = files
            .Where(file => !options.ScheduledSweep || !_repository.ActiveTokens.Owns(file.FullName, options, checkedDirectories))
            .Where(file => now - new DateTimeOffset(file.LastWriteTimeUtc) >= options.MinimumFileAge)
            .Where(
                file => IsPending(file, checkpoints)
                        || IsTargetedRootDeferred(
                            checkpoints.GetValueOrDefault(file.FullName)))
            // A fork child whose parent wait is unchanged is not re-read.
            .Where(file => !IsForkDeferralCurrent(file, canonicalSources, checkpoints, now))
            // Nor is a source whose unterminated tail was already read in full.
            .Where(file => !IsQuietTail(file, checkpoints))
            // Deferred sources still consume a bounded attempt. A source with a
            // resumable checkpoint already passed fork preparation once, so it
            // goes first: hundreds of archived fork children waiting for their
            // parents used to fill every attempt slot, leaving grown or
            // repaired sources pending for hours. Then give untouched sources
            // a turn on the next batch and preserve parent ordering.
            .OrderBy(file => IsResumableCheckpoint(
                checkpoints.GetValueOrDefault(file.FullName)) ? 0 : 1)
            .ThenBy(file => _lastAttemptBySource.GetValueOrDefault(file.FullName))
            .ToArray();
        if (eligible.Length > 1)
        {
            var dependencies =
                await _repository.GetCurrentHistorySourceDependenciesAsync(
                    cancellationToken);
            eligible = OrderEligibleParentsBeforeChildren(
                eligible,
                dependencies);
        }

        void ObserveSweep(IEnumerable<FileInfo> visible)
        {
            if (options.ScheduledSweep)
                _repository.ActiveTokens.Discover(visible.Select(file =>
                {
                    var saved = checkpoints.GetValueOrDefault(file.FullName);
                    var reason = IsTargetedRootDeferred(saved) ? "collector_not_at_eof"
                        : saved?.State == "invalidated" ? "invalidated"
                        : IsForkDeferralCurrent(file, canonicalSources, checkpoints, now) ? "fork_wait"
                        : saved?.PendingReason ?? "waiting";
                    var complete = saved?.State == "complete" && saved.ByteOffset == file.Length;
                    return (file.FullName, new ActiveFileProgress(file.Length, saved?.ByteOffset ?? 0,
                        complete ? null : reason, Complete: complete));
                }), options, checkedDirectories);
        }

        if (eligible.Length == 0)
        {
            ObserveSweep(files);
            var coverage = CalculateCoverage(files, checkpoints, totalBytes);
            var hasUnresolvedBeforeBatch = HasUnresolvedSource(files, checkpoints);
            var noEligibleStatus = serviceTierScanPending
                ? HistoryBackfillBatchStatus.Progress
                : hasUnresolvedBeforeBatch || sourceFailures > 0
                    ? HistoryBackfillBatchStatus.NoEligibleFiles
                    : HistoryBackfillBatchStatus.Complete;
            await WriteDiagnosticAsync(
                "No eligible history files in this batch.",
                checkpoints,
                coverage,
                sourceFailures,
                cancellationToken);
            return new HistoryBackfillBatchResult(
                noEligibleStatus,
                bytesInspected,
                filesTouched,
                filesCompleted,
                batchTokenEvents,
                batchExactSamplesWritten,
                batchParseErrors,
                batchOversized,
                coverage,
                FindNextSourcePath(files, checkpoints),
                assessmentAttempts,
                attemptedFiles);
        }

        foreach (var file in eligible)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bytesInspected >= options.MaxBytesPerBatch
                || filesTouched >= options.MaxFilesPerBatch
                || assessmentAttempts >= options.MaxFilesPerBatch
                || attemptedFiles >= options.MaxFilesPerBatch)
            {
                break;
            }

            try
            {
                attemptedFiles++;
                _lastAttemptBySource[file.FullName] = ++_attemptSequence;
                checkpoints.TryGetValue(file.FullName, out var checkpoint);
                var hasTargetedDeferral = IsTargetedRootDeferred(checkpoint);
                if (checkpoint is null || hasTargetedDeferral)
                {
                    assessmentAttempts++;
                    var assessment =
                        await _repository.AssessHistoryByteZeroRootAsync(
                            file.FullName,
                            cancellationToken);
                    if (hasTargetedDeferral
                        && assessment.Kind
                            == HistoryByteZeroRootAssessmentKind.NotApplicable)
                    {
                        // The deferral guarded strict root scope only. A page
                        // that a newer page replaced as the session's source
                        // (or one that became a fork) is ordinary history
                        // again; its rows carry ledger-ordinal keys, so events
                        // the collector already stored merge instead of
                        // counting twice. Staying deferred blocked the page and
                        // every fork child waiting on it indefinitely.
                        if (!await _repository.ReleaseTargetedRootDeferralAsync(
                                file.FullName,
                                checkpoint!.PendingReason!,
                                cancellationToken))
                        {
                            continue;
                        }

                        await _repository.RecordHistoryBackfillIssueAsync(
                            new HistoryBackfillIssue(
                                file.FullName,
                                0,
                                TelemetryRepository.TargetedRootReleasedReason,
                                "The source left strict root scope, so its targeted-root deferral was released to ordinary exact replay.",
                                DateTimeOffset.UtcNow),
                            cancellationToken);
                        checkpoint = await _repository.GetHistoryBackfillCheckpointAsync(
                            file.FullName,
                            cancellationToken);
                        if (checkpoint is null)
                        {
                            checkpoints.Remove(file.FullName);
                            continue;
                        }

                        checkpoints[file.FullName] = checkpoint;
                        hasTargetedDeferral = false;
                    }
                    else if (hasTargetedDeferral
                        && checkpoint!.PendingReason?.EndsWith(
                            assessment.EvidenceKey,
                            StringComparison.Ordinal) == true)
                    {
                        continue;
                    }
                    if (assessment.Kind
                            != HistoryByteZeroRootAssessmentKind.NotApplicable
                        || hasTargetedDeferral)
                    {
                        filesTouched++;
                        if (assessment.Kind
                                == HistoryByteZeroRootAssessmentKind.Eligible
                            && assessment.Candidate is { } targetedCandidate)
                        {
                            var remainingBytes =
                                options.MaxBytesPerBatch - bytesInspected;
                            if (targetedCandidate.SealedLength > remainingBytes)
                            {
                                filesTouched--;
                                break;
                            }

                            var targeted =
                                await RepairNoHistoryParentlessRootExclusiveAsync(
                                    targetedCandidate,
                                    roots,
                                    options.MinimumFileAge,
                                    cancellationToken);
                            bytesInspected += targetedCandidate.SealedLength;
                            batchTokenEvents += targeted.TokenEvents;
                            batchExactSamplesWritten +=
                                targeted.ExactSamplesChanged;
                            if (targeted.Applied)
                            {
                                filesCompleted++;
                                var published =
                                    await _repository.GetHistoryBackfillCheckpointAsync(
                                        file.FullName,
                                        cancellationToken);
                                if (published is not null)
                                {
                                    checkpoints[file.FullName] = published;
                                }
                            }
                            else
                            {
                                checkpoints[file.FullName] =
                                    await PersistTargetedRootDeferralAsync(
                                        file,
                                        assessment,
                                        targeted.Reason,
                                        cancellationToken);
                            }
                        }
                        else
                        {
                            var reason = assessment.Kind
                                == HistoryByteZeroRootAssessmentKind.Rejected
                                    ? assessment.Reason
                                    : "scope_evidence_disappeared";
                            checkpoints[file.FullName] =
                                await PersistTargetedRootDeferralAsync(
                                    file,
                                    assessment,
                                    reason,
                                    cancellationToken);
                        }

                        continue;
                    }
                }

                if (checkpoint is not null
                    && await HasSourceContinuityBreakAsync(
                        file,
                        checkpoint,
                        cancellationToken))
                {
                    filesTouched++;
                    var continuityKind = file.Length < checkpoint.FileLength
                        ? "source_truncated"
                        : "source_rewritten";
                    var invalidated = checkpoint with
                    {
                        ByteOffset = 0,
                        FileLength = file.Length,
                        LastWriteAt = file.LastWriteTimeUtc,
                        State = "invalidated",
                        PendingReason = continuityKind,
                        PreviousTotal = null,
                        SequenceTrusted = false,
                        ParseErrors = checkpoint.ParseErrors + 1,
                        UpdatedAt = now,
                        CompletedAt = null
                    };
                    await _repository.UpsertHistoryBackfillCheckpointAsync(invalidated, cancellationToken);
                    await _repository.RecordHistoryBackfillIssueAsync(
                        new HistoryBackfillIssue(
                            file.FullName,
                            checkpoint.ByteOffset,
                            continuityKind,
                            "Source continuity changed behind the durable checkpoint; automatic exact replay was stopped.",
                            now),
                        cancellationToken);
                    checkpoints[file.FullName] = invalidated;
                    batchParseErrors++;
                    continue;
                }

                if (checkpoint is not null
                    && file.Length == checkpoint.FileLength
                    && file.LastWriteTimeUtc != checkpoint.LastWriteAt.UtcDateTime)
                {
                    checkpoint = checkpoint with
                    {
                        LastWriteAt = file.LastWriteTimeUtc,
                        UpdatedAt = DateTimeOffset.UtcNow
                    };
                    await _repository.UpsertHistoryBackfillCheckpointAsync(
                        checkpoint,
                        cancellationToken);
                    checkpoints[file.FullName] = checkpoint;
                }

                var forkPreparation = await PrepareForkReplayAsync(
                    file,
                    options,
                    canonicalSources,
                    checkpoints,
                    cancellationToken);
                if (!forkPreparation.CanProcess)
                {
                    RememberForkDeferral(file, canonicalSources, checkpoints, now);
                    continue;
                }

                ForgetForkDeferral(file.FullName);

                var modelContextStartsAt = await ReadSourceStartedAtAsync(file, options, cancellationToken);
                var historyStartOrdinal = _sourceHistoryStartOrdinals.GetValueOrDefault(file.FullName);
                var state = checkpoint ?? NewCheckpoint(file, now);
                var fileNameSessionId = ExtractCanonicalSessionIdFromPath(file.FullName);
                if (fileNameSessionId is not null
                    && !string.Equals(
                        state.SessionId,
                        fileNameSessionId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    // A standard rollout filename is the durable source identity. This
                    // repairs future tail attribution in a paused checkpoint from an
                    // older build; already-persisted rows still require a full rebuild.
                    state = state with { SessionId = fileNameSessionId };
                }

                var forkMatcherPreparation = await PrepareForkPrefixMatcherAsync(
                    file.FullName,
                    state,
                    forkPreparation.Context,
                    cancellationToken);
                if (!forkMatcherPreparation.CanProcess)
                {
                    continue;
                }

                var forkMatcher = forkMatcherPreparation.Matcher;
                filesTouched++;
                if (file.Length == 0)
                {
                    state = state with
                    {
                        State = "complete",
                        FileLength = 0,
                        LastWriteAt = file.LastWriteTimeUtc,
                        UpdatedAt = now,
                        CompletedAt = now
                    };
                    var emptyMarker = await CreateContinuityMarkerAsync(
                        file.FullName,
                        state.ByteOffset,
                        cancellationToken);
                    await _repository.PublishHistoryChunkAsync(
                        Array.Empty<TokenSampleBatchItem>(),
                        Array.Empty<HistoryTokenFingerprint>(),
                        session: null,
                        state,
                        emptyMarker,
                        cancellationToken: cancellationToken);
                    checkpoints[file.FullName] = state;
                    filesCompleted++;
                    continue;
                }

                var durable = checkpoint;
                if (durable is not null
                    && state == durable
                    && durable.State == "paused"
                    && durable.PendingReason is "oversized_line" or OversizedNonTokenLineReason
                    && durable.ByteOffset == file.Length)
                {
                    // An earlier read consumed this whole generation, for example the
                    // discarded remainder of an oversized record with no newline yet.
                    RememberQuietTail(file, TryReadSourceGeneration(file.FullName), durable);
                }

                while (state.ByteOffset < file.Length && bytesInspected < options.MaxBytesPerBatch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    file.Refresh();
                    // The previous chunk read this generation's unterminated tail in full and
                    // nothing was appended since: reading it again cannot advance.
                    if (IsQuietTail(file, checkpoints))
                    {
                        break;
                    }

                    var chunkStart = state.ByteOffset;
                    var availableAtReadStart = Math.Max(0, file.Length - chunkStart);
                    var remainingBatchBytes = options.MaxBytesPerBatch - bytesInspected;
                    var requestedBytes = checked((int)Math.Min(
                        options.ReadChunkBytes,
                        remainingBatchBytes));
                    var leadingNonTokenOversized = string.Equals(
                        state.PendingReason,
                        OversizedNonTokenLineReason,
                        StringComparison.Ordinal);
                    SourceGeneration? generation;
                    JsonlReadResult result;
                    // Capture identity on the same open file that supplies the bytes. A path
                    // replacement between two open calls must never park the wrong generation.
                    await using (var stream = SharedJsonlReader.OpenShared(HistoryReadPath(file.FullName)))
                    {
                        generation = availableAtReadStart <= requestedBytes
                            ? TryReadSourceGeneration(stream.SafeFileHandle) : null;
                        result = await SharedJsonlReader.ReadCompleteLinesAsync(
                            stream, chunkStart, requestedBytes, options.MaxLineBytes,
                            leadingNonTokenOversized || state.PendingReason == "oversized_line",
                            cancellationToken, captureContinuityProof: false, previousContinuityFingerprint: null,
                            leadingOversizedLineIsNonToken: leadingNonTokenOversized);
                        if (stream.Position != generation?.Length) generation = null;
                    }
                    var discardingTokenAmbiguousLine =
                        result.IsDiscardingOversizedLine
                        && !result.IsDiscardingNonTokenOversizedLine;
                    var inspected = Math.Min(requestedBytes, availableAtReadStart);
                    bytesInspected += inspected;

                    var sessionId = state.SessionId;
                    var sessionIdentityLocked = fileNameSessionId is not null
                                                || !IsFallbackSessionId(sessionId)
                                                || state.TokenEvents > 0;
                    var identityConflictRecorded = false;
                    var previous = state.PreviousTotal;
                    var sequenceTrusted = state.SequenceTrusted;
                    long? nextTokenOrdinal =
                        string.Equals(
                            state.TokenOrdinalContract,
                            CodexTokenEnvelopeClassifier.CurrentOrdinalContract,
                            StringComparison.Ordinal)
                            ? state.NextTokenOrdinal ?? state.TokenEvents
                            : null;
                    var forkPrefixNoticeRecorded =
                        forkMatcher?.MatchedPrefixLength > 0;
                    if (forkPreparation.Context is not null && state.TokenEvents == 0)
                    {
                        // A child without a proven copied prefix must not be counted from
                        // zero. The first unique event becomes a conservative baseline.
                        sequenceTrusted = false;
                    }

                    var tokenSampleItems = new List<TokenSampleBatchItem>();
                    var fingerprints = new List<HistoryTokenFingerprint>();
                    var serviceTiers = new List<CodexServiceTierEvent>();
                    long chunkTokenEvents = 0;
                    long chunkExactEvents = 0;
                    long chunkParseErrors = 0;
                    ParsedTelemetryEvent? lastValidToken = null;

                    if (result.SkippedOversizedLines > 0 || discardingTokenAmbiguousLine)
                    {
                        forkMatcher?.Invalidate();
                        await _repository.RecordHistoryBackfillIssueAsync(
                            new HistoryBackfillIssue(
                                file.FullName,
                                chunkStart,
                                "oversized_line",
                                "An oversized JSONL record was skipped; the exact-delta chain was rebased.",
                                DateTimeOffset.UtcNow),
                            cancellationToken);
                    }
                    else if (result.SkippedNonTokenOversizedLines > 0
                             && !leadingNonTokenOversized)
                    {
                        await _repository.RecordHistoryBackfillIssueAsync(
                            new HistoryBackfillIssue(
                                file.FullName,
                                chunkStart,
                                "oversized_non_token_line",
                                "An oversized non-token record (such as a compaction history) was skipped; the exact-delta chain is unaffected.",
                                DateTimeOffset.UtcNow),
                            cancellationToken);
                    }

                    var oversizedBoundaryIndex = 0;
                    for (var lineIndex = 0; lineIndex < result.Lines.Count; lineIndex++)
                    {
                        while (oversizedBoundaryIndex < result.OversizedLineBoundaries.Count
                               && result.OversizedLineBoundaries[oversizedBoundaryIndex] == lineIndex)
                        {
                            sequenceTrusted = false;
                            nextTokenOrdinal = null;
                            forkMatcher?.Invalidate();
                            oversizedBoundaryIndex++;
                        }

                        var line = result.Lines[lineIndex];
                        if (line.Contains("\"type\":\"session_meta\"", StringComparison.Ordinal))
                        {
                            var identityObservation = ObserveSessionIdentity(
                                file.FullName,
                                line,
                                ref sessionId,
                                ref sessionIdentityLocked);
                            if (identityObservation == SessionIdentityObservation.Conflict
                                && !identityConflictRecorded)
                            {
                                await _repository.RecordHistoryBackfillIssueAsync(
                                    new HistoryBackfillIssue(
                                        file.FullName,
                                        0,
                                        "session_identity_conflict",
                                        "A differing identity in copied or ancestor session metadata was ignored; canonical source attribution was retained.",
                                        DateTimeOffset.UtcNow),
                                    cancellationToken);
                                identityConflictRecorded = true;
                            }
                            if (identityObservation
                                is SessionIdentityObservation.Accepted
                                   or SessionIdentityObservation.Matched)
                            {
                                await TryPersistSessionMetadataAsync(
                                    file.FullName,
                                    line,
                                    sessionId,
                                    cancellationToken);
                            }
                        }
                        else if (line.Contains(
                                     "\"type\":\"turn_context\"",
                                     StringComparison.Ordinal))
                        {
                            await TryPersistSessionMetadataAsync(
                                file.FullName,
                                line,
                                sessionId,
                                cancellationToken);
                        }
                        if (CodexServiceTierRecord.IsCandidate(line)
                                 && CodexServiceTierRecord.TryParseContext(
                                     line,
                                     out var tierObservedAt,
                                     out var serviceTier,
                                     out var contextModel,
                                     historyStartOrdinal))
                        {
                            serviceTiers.Add(
                                new CodexServiceTierEvent(
                                    sessionId,
                                    tierObservedAt,
                                    serviceTier,
                                    modelContextStartsAt is { } sourceStarted && tierObservedAt >= sourceStarted ? contextModel : null));
                        }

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
                            chunkParseErrors++;
                            sequenceTrusted = false;
                            nextTokenOrdinal = null;
                            forkMatcher?.Invalidate();
                            await RecordParseIssueAsync(
                                file.FullName,
                                chunkStart,
                                "A malformed JSONL record made the token ordinal unknowable; subsequent records remain non-exact.",
                                cancellationToken);
                            continue;
                        }

                        chunkTokenEvents++;
                        var tokenOrdinal = nextTokenOrdinal;
                        if (nextTokenOrdinal.HasValue)
                        {
                            nextTokenOrdinal++;
                        }
                        if (!sessionIdentityLocked)
                        {
                            // A malformed/nonstandard source with no valid session_meta
                            // still gets one stable identity. Once a token is attributed,
                            // later metadata cannot split the file across session rows.
                            sessionIdentityLocked = true;
                        }

                        ParsedTelemetryEvent? parsed;
                        try
                        {
                            parsed = _parser.Parse(file.FullName, line, includeContent: false);
                        }
                        catch (Exception exception) when (exception is JsonException or FormatException)
                        {
                            chunkParseErrors++;
                            sequenceTrusted = false;
                            forkMatcher?.Invalidate();
                            await RecordParseIssueAsync(
                                file.FullName,
                                chunkStart,
                                exception.Message,
                                cancellationToken);
                            continue;
                        }

                        if (parsed?.Kind != "token_count" || parsed.TotalTokenUsage is null)
                        {
                            chunkParseErrors++;
                            sequenceTrusted = false;
                            forkMatcher?.Invalidate();
                            await RecordParseIssueAsync(
                                file.FullName,
                                chunkStart,
                                "Structurally valid token_count did not contain a supported total_token_usage object.",
                                cancellationToken);
                            continue;
                        }

                        var total = parsed.TotalTokenUsage;
                        if (!IsValid(total))
                        {
                            chunkParseErrors++;
                            sequenceTrusted = false;
                            forkMatcher?.Invalidate();
                            await RecordParseIssueAsync(
                                file.FullName,
                                chunkStart,
                                "Negative token counters are not accepted.",
                                cancellationToken);
                            continue;
                        }

                        HistoryTokenFingerprint? fingerprint = tokenOrdinal.HasValue
                            ? new HistoryTokenFingerprint(
                                file.FullName,
                                tokenOrdinal.Value,
                                total,
                                parsed.LastTokenUsage,
                                parsed.ContextWindow)
                            : null;
                        if (fingerprint is not null)
                        {
                            fingerprints.Add(fingerprint);
                        }
                        var forkClassification = fingerprint is null
                            ? forkMatcher is null
                                ? ForkTokenClassification.Unique
                                : ForkTokenClassification.Unproven
                            : forkMatcher?.Classify(fingerprint)
                              ?? ForkTokenClassification.Unique;
                        if (forkClassification == ForkTokenClassification.Copied)
                        {
                            // The privacy-safe fingerprint is sufficient audit evidence.
                            // Do not add copied ancestry to token samples, activity, or
                            // session attribution.
                            previous = total;
                            sequenceTrusted = true;
                            if (!forkPrefixNoticeRecorded)
                            {
                                await _repository.RecordHistoryBackfillIssueAsync(
                                    new HistoryBackfillIssue(
                                        file.FullName,
                                        0,
                                        "fork_prefix_deduplicated",
                                        "A proven copied fork prefix was retained only as baseline evidence and excluded from exact usage.",
                                        DateTimeOffset.UtcNow),
                                    cancellationToken);
                                forkPrefixNoticeRecorded = true;
                            }

                            continue;
                        }

                        if (forkClassification == ForkTokenClassification.Unproven)
                        {
                            // A corrupt/oversized gap while the copied prefix was still
                            // being matched makes the branch boundary unknowable. Keep
                            // only the privacy-safe raw fingerprint and never promote
                            // subsequent fork tokens to exact usage in this replay.
                            previous = total;
                            sequenceTrusted = false;
                            continue;
                        }

                        var hasCanonicalIdentity =
                            !IsFallbackSessionId(sessionId);
                        TokenUsage? delta = null;
                        var firstUniqueLast =
                            (forkPreparation.Context is not null
                             || CanonicalSessionIdentity.GetPageId(file.FullName) is not null)
                            && tokenOrdinal == 0
                            && previous is null
                            && (!sequenceTrusted || CanonicalSessionIdentity.GetPageId(file.FullName) is not null)
                            && hasCanonicalIdentity
                                ? GetRecoverableLastUsage(parsed, total)
                                : null;
                        var canRecoverFirstUniqueFork =
                            firstUniqueLast is not null;
                        var isBaseline =
                            !hasCanonicalIdentity
                            || !tokenOrdinal.HasValue
                            || (!sequenceTrusted && !canRecoverFirstUniqueFork)
                            || (tokenOrdinal == 0 && previous is null
                                && CanonicalSessionIdentity.GetPageId(file.FullName) is not null
                                && !canRecoverFirstUniqueFork);
                        if (canRecoverFirstUniqueFork)
                        {
                            // A first Unique fork token has no proven copied prefix.
                            // Its own validated last_token_usage is positive evidence
                            // for this turn only; do not manufacture prefix ancestry.
                            delta = firstUniqueLast;
                            await _repository.RecordHistoryBackfillIssueAsync(
                                new HistoryBackfillIssue(
                                    file.FullName,
                                    chunkStart,
                                    "fork_first_unique_last_usage_recovered",
                                    "The first unique fork token had a valid last_token_usage; that turn alone was restored as exact without claiming a copied prefix.",
                                    DateTimeOffset.UtcNow),
                                cancellationToken);
                        }
                        else if (!isBaseline && previous is null)
                        {
                            delta = total.DeltaFrom(TokenUsage.Empty);
                        }
                        else if (!isBaseline && total.IsMonotonicFrom(previous!))
                        {
                            delta = total.DeltaFrom(previous!);
                        }
                        else if (!isBaseline)
                        {
                            var resetLast =
                                GetRecoverableLastUsage(parsed, total);
                            if (resetLast is not null)
                            {
                                delta = resetLast;
                                await _repository.RecordHistoryBackfillIssueAsync(
                                    new HistoryBackfillIssue(
                                        file.FullName,
                                        chunkStart,
                                        "counter_reset_last_usage_recovered",
                                        "Cumulative token totals reset, but a valid last_token_usage was retained as this turn's exact delta.",
                                        DateTimeOffset.UtcNow),
                                    cancellationToken);
                            }
                            else
                            {
                                isBaseline = true;
                                chunkParseErrors++;
                                await _repository.RecordHistoryBackfillIssueAsync(
                                    new HistoryBackfillIssue(
                                        file.FullName,
                                        chunkStart,
                                        "counter_reset",
                                        "Token totals decreased; this sample was retained only as a new baseline.",
                                        DateTimeOffset.UtcNow),
                                    cancellationToken);
                            }
                        }

                        var hasZeroDelta = delta is not null && IsZero(delta);
                        tokenSampleItems.Add(
                            new TokenSampleBatchItem(
                                new TokenSample(
                                    parsed.EventKey,
                                    "codex",
                                    sessionId,
                                    parsed.Timestamp,
                                    total,
                                    delta,
                                    isBaseline,
                                    hasCanonicalIdentity && tokenOrdinal.HasValue
                                        ? ProvenanceGrade.LocalExact
                                        : ProvenanceGrade.StaleOrUnknown)
                                {
                                    LogicalEventKey =
                                        !IsFallbackSessionId(sessionId)
                                        && tokenOrdinal.HasValue
                                            ? EventKeyFactory.CreateLogicalToken(
                                                "codex",
                                                sessionId,
                                                CanonicalSessionIdentity.LedgerOrdinal(file.FullName, tokenOrdinal.Value))
                                            : null,
                                    TokenOrdinal = tokenOrdinal.HasValue ? CanonicalSessionIdentity.LedgerOrdinal(file.FullName, tokenOrdinal.Value) : null,
                                    SemanticFingerprint =
                                        EventKeyFactory.CreateTokenSemanticFingerprint(
                                            parsed.Timestamp,
                                            total,
                                            parsed.LastTokenUsage,
                                            parsed.ContextWindow)
                                },
                                Persist: !hasZeroDelta));

                        if (!isBaseline)
                        {
                            chunkExactEvents++;
                        }

                        previous = total;
                        sequenceTrusted = hasCanonicalIdentity;
                        lastValidToken = parsed;
                    }

                    if (oversizedBoundaryIndex < result.OversizedLineBoundaries.Count
                        || discardingTokenAmbiguousLine)
                    {
                        sequenceTrusted = false;
                        nextTokenOrdinal = null;
                        forkMatcher?.Invalidate();
                    }

                    var completed = result.NextOffset >= result.FileLength
                        && !result.HasIncompleteTail
                        && !result.IsDiscardingOversizedLine;
                    var publishedState = state with
                    {
                        ByteOffset = result.NextOffset,
                        FileLength = result.FileLength,
                        LastWriteAt = file.LastWriteTimeUtc,
                        State = completed ? "complete" : "paused",
                        PendingReason = result.IsDiscardingOversizedLine
                            ? result.IsDiscardingNonTokenOversizedLine
                                ? OversizedNonTokenLineReason
                                : "oversized_line"
                            : result.HasIncompleteTail
                                ? inspected < availableAtReadStart ? "budget_paused" : "incomplete_tail"
                                : null,
                        SessionId = sessionId,
                        PreviousTotal = previous,
                        SequenceTrusted = sequenceTrusted,
                        TokenEvents = state.TokenEvents + chunkTokenEvents,
                        ExactSamples = state.ExactSamples + chunkExactEvents,
                        ParseErrors = state.ParseErrors + chunkParseErrors,
                        SkippedOversizedLines = state.SkippedOversizedLines
                                                + result.SkippedOversizedLines,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        CompletedAt = completed ? DateTimeOffset.UtcNow : null,
                        NextTokenOrdinal = nextTokenOrdinal,
                        TokenOrdinalContract = nextTokenOrdinal.HasValue
                            ? CodexTokenEnvelopeClassifier.CurrentOrdinalContract
                            : CodexTokenEnvelopeClassifier.UntrustedOrdinalContract
                    };
                    var sessionUsage = lastValidToken?.TotalTokenUsage is not null
                        ? CreateHistorySessionUsage(
                            file.FullName, sessionId, lastValidToken,
                            nextTokenOrdinal.HasValue)
                        : null;
                    if (result.NextOffset == chunkStart
                        && durable is not null
                        && (publishedState with { UpdatedAt = durable.UpdatedAt }) == durable)
                    {
                        // The same unterminated bytes were read again and nothing else
                        // changed: keep the durable checkpoint, marker and tier coverage
                        // instead of restamping them with a new time.
                        state = durable;
                        checkpoints[file.FullName] = durable;
                        if (result.HasIncompleteTail && result.FileLength == generation?.Length)
                        {
                            RememberQuietTail(file, generation, durable);
                        }

                        break;
                    }

                    var boundaryMarker = await CreateContinuityMarkerAsync(
                        file.FullName,
                        publishedState.ByteOffset,
                        cancellationToken);
                    // Tier changes are metadata, recorded idempotently for the
                    // bytes this chunk read, even if the token publish below
                    // later quarantines part of it.
                    await _repository.RecordCodexServiceTiersAsync(
                        file.FullName,
                        chunkStart,
                        result.NextOffset,
                        serviceTiers,
                        cancellationToken);
                    var tokenWrite = await _repository.PublishHistoryChunkAsync(
                        tokenSampleItems,
                        fingerprints,
                        sessionUsage,
                        publishedState,
                        continuityMarker: boundaryMarker,
                        cancellationToken: cancellationToken);
                    batchExactSamplesWritten += tokenWrite.ExactSamplesChanged;
                    if (tokenWrite.SemanticConflict is not null)
                    {
                        var conflictOrdinal = tokenWrite.SemanticConflict.TokenOrdinal;
                        await _repository.RecordHistoryBackfillIssueAsync(
                            new HistoryBackfillIssue(
                                file.FullName,
                                chunkStart,
                                "semantic_token_conflict",
                                "A canonical token ordinal conflicted with accepted semantic evidence; the conflicting observation and every later token in this source were quarantined.",
                                DateTimeOffset.UtcNow),
                            cancellationToken);

                        batchTokenEvents += chunkTokenEvents;
                        batchParseErrors += chunkParseErrors + 1;
                        batchOversized += result.SkippedOversizedLines;
                        state = state with
                        {
                            ByteOffset = chunkStart,
                            FileLength = result.FileLength,
                            LastWriteAt = file.LastWriteTimeUtc,
                            State = "invalidated",
                            PendingReason = "semantic_token_conflict",
                            PreviousTotal = null,
                            SequenceTrusted = false,
                            TokenEvents = conflictOrdinal.HasValue
                                ? Math.Max(
                                    state.TokenEvents,
                                    conflictOrdinal.Value + 1)
                                : state.TokenEvents,
                            ExactSamples =
                                state.ExactSamples + tokenWrite.ExactSamplesChanged,
                            ParseErrors =
                                state.ParseErrors + chunkParseErrors + 1,
                            SkippedOversizedLines =
                                state.SkippedOversizedLines
                                + result.SkippedOversizedLines,
                            UpdatedAt = DateTimeOffset.UtcNow,
                            CompletedAt = null,
                            NextTokenOrdinal = null,
                            TokenOrdinalContract =
                                CodexTokenEnvelopeClassifier.UntrustedOrdinalContract
                        };
                        await _repository.UpsertHistoryBackfillCheckpointAsync(
                            state,
                            cancellationToken);
                        checkpoints[file.FullName] = state;
                        break;
                    }

                    batchTokenEvents += chunkTokenEvents;
                    batchParseErrors += chunkParseErrors;
                    batchOversized += result.SkippedOversizedLines;

                    state = publishedState;
                    checkpoints[file.FullName] = state;
                    durable = state;
                    if (result.HasIncompleteTail && result.FileLength == generation?.Length)
                    {
                        RememberQuietTail(file, generation, state);
                    }

                    if (completed)
                    {
                        filesCompleted++;
                        await _repository.MarkSessionCoverageAsync(
                            "codex",
                            sessionId,
                            state.ParseErrors == 0 && state.SkippedOversizedLines == 0
                                ? "full"
                                : "full_with_gaps",
                            cancellationToken);
                        break;
                    }

                    if (result.NextOffset <= chunkStart)
                    {
                        break;
                    }

                    if (options.DelayBetweenChunksMilliseconds > 0)
                    {
                        await Task.Delay(options.DelayBetweenChunksMilliseconds, cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (
                SourcePathStatusRegistry.IsRecoverableSourceException(exception))
            {
                sourceFailures++;
                _sourcePathStatuses.RecordFailure(
                    ContinuityScope,
                    file.FullName,
                    "read_content",
                    exception);
                await _repository.RecordHistoryBackfillIssueAsync(
                    new HistoryBackfillIssue(
                        file.FullName,
                        0,
                        "source_unreadable",
                        $"{exception.GetType().Name}; the file was deferred and sibling "
                        + "sources continued.",
                        DateTimeOffset.UtcNow),
                    cancellationToken);
                continue;
            }

            _sourcePathStatuses.RecordSuccess(
                ContinuityScope,
                file.FullName,
                "read_content");
        }

        var observableFiles = RefreshAvailableFiles(files);
        var observableTotalBytes =
            observableFiles.Sum(static file => file.Length);
        var coveragePercent = CalculateCoverage(
            observableFiles,
            checkpoints,
            observableTotalBytes);
        var nextEligibleSourcePath = FindNextEligibleSourcePath(
            observableFiles
                .Where(file => !options.ScheduledSweep || !_repository.ActiveTokens.Owns(file.FullName, options, checkedDirectories))
                .Where(file => !IsForkDeferralCurrent(file, canonicalSources, checkpoints, now))
                .Where(file => !IsQuietTail(file, checkpoints))
                .ToArray(),
            checkpoints,
            now,
            options.MinimumFileAge);
        var nextSourcePath =
            nextEligibleSourcePath
            ?? FindNextSourcePath(observableFiles, checkpoints);
        var hasUnresolvedSource = HasUnresolvedSource(
            observableFiles,
            checkpoints);
        var status = nextEligibleSourcePath is not null || serviceTierScanPending
            ? HistoryBackfillBatchStatus.Progress
            : hasUnresolvedSource || sourceFailures > 0
                ? HistoryBackfillBatchStatus.NoEligibleFiles
                : HistoryBackfillBatchStatus.Complete;
        PublishSourceInventory(canonicalSources, checkpoints, now);
        ObserveSweep(observableFiles);
        var message =
            $"Batch inspected {bytesInspected} bytes across {filesTouched} files; "
            + $"exact token samples changed: {batchExactSamplesWritten}.";
        await WriteDiagnosticAsync(
            message,
            checkpoints,
            coveragePercent,
            sourceFailures,
            cancellationToken);
        return new HistoryBackfillBatchResult(
            status,
            bytesInspected,
            filesTouched,
            filesCompleted,
            batchTokenEvents,
            batchExactSamplesWritten,
            batchParseErrors,
            batchOversized,
            coveragePercent,
            nextSourcePath,
            assessmentAttempts,
            attemptedFiles);
    }

    private async Task<HistoryBackfillCheckpoint>
        PersistTargetedRootDeferralAsync(
            FileInfo file,
            HistoryByteZeroRootAssessment assessment,
            string reason,
            CancellationToken cancellationToken)
    {
        file.Refresh();
        var now = DateTimeOffset.UtcNow;
        var sessionId = assessment.SessionId;
        if (sessionId is null
            || !CanonicalSessionIdentity.TryNormalize(sessionId, out _))
        {
            sessionId = ExtractCanonicalSessionIdFromPath(file.FullName)
                        ?? CreateFallbackSessionId(file.FullName);
        }

        var checkpoint = new HistoryBackfillCheckpoint(
            file.FullName,
            0,
            file.Length,
            file.LastWriteTimeUtc,
            "invalidated",
            $"{TargetedRootDeferredPrefix}{reason}:{assessment.EvidenceKey}",
            sessionId,
            null,
            false,
            0,
            0,
            0,
            0,
            now,
            null,
            null,
            CodexTokenEnvelopeClassifier.UntrustedOrdinalContract);
        await _repository.UpsertHistoryBackfillCheckpointAsync(
            checkpoint,
            cancellationToken);
        await _repository.RecordHistoryBackfillIssueAsync(
            new HistoryBackfillIssue(
                file.FullName,
                0,
                $"targeted_root_{reason}",
                "The no-history parentless root remained fail-closed after strict byte-zero eligibility assessment. No token evidence was published.",
                now),
            cancellationToken);
        return checkpoint;
    }

    private async Task WriteDiagnosticAsync(
        string message,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints,
        double coveragePercent,
        int sourceFailures,
        CancellationToken cancellationToken)
    {
        var parseErrors = checkpoints.Values.Sum(static checkpoint => checkpoint.ParseErrors);
        var skipped = checkpoints.Values.Sum(static checkpoint => checkpoint.SkippedOversizedLines);
        var invalidated = checkpoints.Values.Count(
            static checkpoint => checkpoint.State == "invalidated");
        var hasHistoricalGaps = parseErrors > 0 || skipped > 0;
        var state = sourceFailures > 0
            ? "degraded"
            : hasHistoricalGaps || invalidated > 0
                ? "partial"
                : "healthy";
        var diagnosticMessage = sourceFailures > 0
            ? $"{message} Isolated {sourceFailures} unreadable path operation(s); "
              + "other source subtrees continued."
            : hasHistoricalGaps
                ? $"{message} Historical quality gaps retained: "
                  + $"parse_errors={parseErrors}; skipped_oversized_lines={skipped}."
                : invalidated > 0
                    ? $"{message} Fail-closed unresolved history sources: {invalidated}."
                    : message;
        await _repository.UpsertSourceDiagnosticAsync(
            new SourceDiagnostic(
                DiagnosticSourceId,
                "codex",
                state,
                diagnosticMessage,
                DateTimeOffset.UtcNow,
                checkpoints.Values.Sum(static checkpoint => checkpoint.TokenEvents),
                parseErrors,
                skipped,
                coveragePercent),
            cancellationToken);
    }

    private async Task RecordParseIssueAsync(
        string sourcePath,
        long byteOffset,
        string message,
        CancellationToken cancellationToken)
    {
        await _repository.RecordHistoryBackfillIssueAsync(
            new HistoryBackfillIssue(
                sourcePath,
                byteOffset,
                "token_parse_error",
                message,
                DateTimeOffset.UtcNow),
            cancellationToken);
    }

    private async Task<ForkPreparation> PrepareForkReplayAsync(
        FileInfo file,
        HistoryBackfillOptions options,
        IReadOnlyDictionary<string, FileInfo[]> canonicalSources,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints,
        CancellationToken cancellationToken)
    {
        var declaration = await ReadForkDeclarationAsync(file, options, cancellationToken);
        _lastDeclaredParentSessionId = declaration.Readable
            ? declaration.ParentSessionId
            : null;
        if (!declaration.Readable)
        {
            await RecordForkIssueAsync(
                file.FullName,
                "fork_ancestry_unreadable",
                "The canonical session metadata was not safely readable; exact history replay was deferred.",
                cancellationToken);
            return new ForkPreparation(false, null);
        }

        if (declaration.IndependentZeroPrefix)
        {
            var suppliedProof =
                await ValidateIndependentCreateThreadProofAsync(
                    file,
                    options,
                    cancellationToken);
            if (suppliedProof == IndependentRootProofValidation.Invalid)
            {
                await RecordForkIssueAsync(
                    file.FullName,
                    "independent_create_thread_proof_invalid",
                    "An independent create_thread proof was present but failed its identity, chronology, assertion, or sealed-source checks.",
                    cancellationToken);
                await RecordForkIssueAsync(
                    file.FullName,
                    "fork_ancestry_ambiguous",
                    "A conflicting supplied proof prevented structural zero-prefix promotion.",
                    cancellationToken);
                return new ForkPreparation(false, null);
            }

            if (suppliedProof == IndependentRootProofValidation.Valid)
            {
                await RecordForkIssueAsync(
                    file.FullName,
                    "independent_create_thread_provenance",
                    "A sealed create_thread call/output proof established this parentless subagent source as an independent thread with a zero fork boundary.",
                    cancellationToken);
                return new ForkPreparation(true, null);
            }

            await RecordForkIssueAsync(
                file.FullName,
                "parentless_subagent_zero_prefix_proven",
                "Canonical parentless subagent metadata was the first JSONL record; the source therefore has a structurally proven zero copied prefix.",
                cancellationToken);
            return new ForkPreparation(true, null);
        }

        if (declaration.Ambiguous)
        {
            var independentRootProof =
                await ValidateIndependentCreateThreadProofAsync(
                    file,
                    options,
                    cancellationToken);
            if (independentRootProof
                == IndependentRootProofValidation.Valid)
            {
                await RecordForkIssueAsync(
                    file.FullName,
                    "independent_create_thread_provenance",
                    "A sealed create_thread call/output proof established this parentless subagent source as an independent thread with a zero fork boundary.",
                    cancellationToken);
                return new ForkPreparation(true, null);
            }

            if (independentRootProof
                == IndependentRootProofValidation.Invalid)
            {
                await RecordForkIssueAsync(
                    file.FullName,
                    "independent_create_thread_proof_invalid",
                    "An independent create_thread proof was present but failed its identity, chronology, assertion, or sealed-source checks.",
                    cancellationToken);
            }

            await RecordForkIssueAsync(
                file.FullName,
                "fork_ancestry_ambiguous",
                "Fork ancestry fields were inconsistent; exact child replay was deferred.",
                cancellationToken);
            return new ForkPreparation(false, null);
        }

        if (declaration.ParentSessionId is null)
        {
            return new ForkPreparation(true, null);
        }

        if (!canonicalSources.ContainsKey(declaration.ParentSessionId)
            && await TryResumeProvenUniqueForkSuffixAsync(file, checkpoints, cancellationToken))
        {
            return new ForkPreparation(true, null);
        }

        if (!canonicalSources.TryGetValue(
                declaration.ParentSessionId,
                out var parentCandidates)
            || parentCandidates.Length == 0
            || parentCandidates.Count(p => CanonicalSessionIdentity.GetPageId(p.FullName) is null) > 1
            || string.Equals(
                parentCandidates[0].FullName,
                file.FullName,
                StringComparison.OrdinalIgnoreCase))
        {
            await RecordForkIssueAsync(
                file.FullName,
                "fork_parent_unavailable",
                "The declared immediate parent source was missing or ambiguous; exact child replay was deferred.",
                cancellationToken);
            return new ForkPreparation(false, null);
        }

        var parentFingerprints = new List<HistoryTokenFingerprint>();
        var ancestryPages = 0;
        foreach (var parent in parentCandidates)
        {
        parent.Refresh();
        if (await StartedAfterForkAsync(
                parent,
                declaration,
                options,
                cancellationToken))
        {
            // A page the parent opened after this child was forked holds no
            // record the child could have copied. Waiting for it kept every
            // child of a long-running session blocked behind its live page.
            continue;
        }

        ancestryPages++;
        checkpoints.TryGetValue(parent.FullName, out var parentCheckpoint);
        // A scheduled sweep queues a touched parent for the active lane. At EOF
        // there is no suffix to publish, so its checkpoint can retain the old
        // timestamp. Prove all bytes before using that parent for a new fork.
        var parentIsCurrentAndTrusted =
            parentCheckpoint is not null
            && IsTrustedCompletedCheckpoint(parentCheckpoint)
            && parent.Length == parentCheckpoint.ByteOffset
            && (!HasSourceMetadataChange(parent, parentCheckpoint)
                || !await HasSourceContinuityBreakAsync(
                    parent,
                    parentCheckpoint,
                    cancellationToken));
        var parentPrefixCoversFork =
            !parentIsCurrentAndTrusted
            && parentCheckpoint is not null
            && declaration.StartedAt is { } forkedAt
            && IsTrustedReplayPrefixCheckpoint(parentCheckpoint)
            && !await HasSourceContinuityBreakAsync(
                parent,
                parentCheckpoint,
                cancellationToken)
            && await ParentPrefixCoversForkAsync(
                parent,
                parentCheckpoint,
                forkedAt,
                options,
                cancellationToken);
        var canReuseProvenForkBoundary =
            !parentIsCurrentAndTrusted
            && !parentPrefixCoversFork
            && parentCheckpoint is not null
            && IsTrustedCompletedPrefixCheckpoint(parentCheckpoint)
            && checkpoints.TryGetValue(
                file.FullName,
                out var childCheckpoint)
            && IsTrustedCompletedPrefixCheckpoint(childCheckpoint)
            && childCheckpoint.ExactSamples > 0
            && !await HasSourceContinuityBreakAsync(
                parent,
                parentCheckpoint,
                cancellationToken);
        if (parentCheckpoint is null
            || !(parentIsCurrentAndTrusted || parentPrefixCoversFork || canReuseProvenForkBoundary))
        {
            await RecordForkIssueAsync(
                file.FullName,
                "fork_parent_not_ready",
                "The declared immediate parent did not have a complete trusted replay; exact child replay was deferred.",
                cancellationToken);
            return new ForkPreparation(false, null);
        }

        var pageFingerprints =
            await _repository.GetHistoryTokenFingerprintsAsync(
                parent.FullName,
                cancellationToken);
        var contiguous = !pageFingerprints.Where(
            static (fingerprint, index) => fingerprint.TokenOrdinal != index).Any();
        var events = parentCheckpoint.TokenEvents;
        if (pageFingerprints.Count != events || !contiguous)
        {
            // Active reads commit fingerprints immediately. A power cut can leave their
            // checkpoint behind. Let the parent replay and compare the committed rows
            // before the child uses them, even if the child was restored first.
            if (contiguous && events >= 0 && pageFingerprints.Count > events
                && parent.Length > parentCheckpoint.ByteOffset
                && parentCheckpoint.NextTokenOrdinal == events
                && (events == 0 || pageFingerprints[(int)events - 1].Total == parentCheckpoint.PreviousTotal)
                && await _repository.GetSourceContinuityMarkerAsync(
                    ContinuityScope + "-active-identity", parent.FullName, cancellationToken) is { } identity
                && identity.ByteOffset <= parentCheckpoint.ByteOffset)
            {
                var lane = _repository.ActiveTokens;
                if (lane.Restored && IsActivePath(parent.FullName, options)
                    && (lane.IsParked(parent.FullName) || !lane.Owns(parent.FullName, options)))
                    lane.QueueIfChanged(parent);
                return new ForkPreparation(false, null);
            }

            await RecordForkIssueAsync(
                file.FullName,
                "fork_parent_fingerprints_incomplete",
                "The parent replay predates fork-safe fingerprints or has a gap; rebuild is required before exact child replay.",
                cancellationToken);
            return new ForkPreparation(false, null);
        }

            parentFingerprints.AddRange(pageFingerprints);
        }

        if (ancestryPages == 0)
        {
            if (await TryResumeProvenUniqueForkSuffixAsync(file, checkpoints, cancellationToken))
            {
                return new ForkPreparation(true, null);
            }

            // Every surviving parent page began after the fork, so the records
            // the child may restate are gone; it cannot be proven unique.
            await RecordForkIssueAsync(
                file.FullName,
                "fork_parent_unavailable",
                "No source of the declared parent predates the fork; exact child replay was deferred.",
                cancellationToken);
            return new ForkPreparation(false, null);
        }

        return new ForkPreparation(
            true,
            new ForkReplayContext(parentFingerprints));
    }

    private async Task<bool> TryResumeProvenUniqueForkSuffixAsync(
        FileInfo file,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints,
        CancellationToken cancellationToken)
    {
        if (checkpoints.TryGetValue(file.FullName, out var provenChild)
            && IsTrustedCompletedPrefixCheckpoint(provenChild)
            && provenChild.ExactSamples > 0
            && provenChild.PreviousTotal is not null)
        {
            var fingerprints = await _repository.GetHistoryTokenFingerprintsAsync(
                file.FullName, cancellationToken);
            if (fingerprints.Count == provenChild.TokenEvents
                && fingerprints.Count > 0
                && !fingerprints.Where((item, index) => item.TokenOrdinal != index).Any()
                && fingerprints[^1].Total == provenChild.PreviousTotal)
            {
                // Continuity was verified before this call. Exact samples in a
                // clean fork prefix prove the matcher already reached Unique;
                // copied ancestry cannot resume after that boundary. Continue
                // from the child's durable anchor even if its parent was removed.
                await RecordForkIssueAsync(file.FullName,
                    "fork_unique_suffix_resumed_from_checkpoint",
                    "The verified child prefix had crossed the unique-token boundary; its trusted anchor resumed the suffix after parent-source removal.",
                    cancellationToken);
                return true;
            }
        }
        return false;
    }

    private async Task<bool> StartedAfterForkAsync(
        FileInfo parent,
        ForkDeclaration declaration,
        HistoryBackfillOptions options,
        CancellationToken cancellationToken)
    {
        if (declaration.StartedAt is not { } forkedAt)
        {
            return false;
        }

        var startedAt = await ReadSourceStartedAtAsync(
            parent,
            options,
            cancellationToken);
        return startedAt > forkedAt + ForkAncestryMargin;
    }

    private async Task<DateTimeOffset?> ReadSourceStartedAtAsync(
        FileInfo file,
        HistoryBackfillOptions options,
        CancellationToken cancellationToken)
    {
        if (_sourceStartedAt.TryGetValue(file.FullName, out var cached)
            && cached.Length <= file.Length)
        {
            return cached.StartedAt;
        }

        var canonicalSessionId = ExtractCanonicalSessionIdFromPath(file.FullName);
        if (canonicalSessionId is null || file.Length == 0)
        {
            return null;
        }

        var head = await SharedJsonlReader.ReadCompleteLinesAsync(
            HistoryReadPath(file.FullName),
            0,
            checked((int)Math.Min(file.Length, SourceStartProbeBytes)),
            options.MaxLineBytes,
            cancellationToken: cancellationToken);
        if (head.Lines.Count == 0 || head.OversizedLineBoundaries.Contains(0))
        {
            return null;
        }

        ParsedTelemetryEvent? parsed;
        try
        {
            parsed = _parser.Parse(file.FullName, head.Lines[0], includeContent: false);
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            return null;
        }

        _sourceHistoryStartOrdinals[file.FullName] =
            CodexServiceTierRecord.ReadHistoryStartOrdinal(head.Lines[0]);

        // Only the source's own leading metadata dates it; anything else
        // leaves the page required, which is the conservative choice.
        if (parsed?.Kind != "session_meta"
            || !CanonicalSessionIdentity.TryNormalize(parsed.SessionId, out var metadataSessionId)
            || !string.Equals(
                metadataSessionId,
                canonicalSessionId,
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        _sourceStartedAt[file.FullName] = (file.Length, parsed.Timestamp);
        return parsed.Timestamp;
    }

    private static bool IsTrustedReplayPrefixCheckpoint(
        HistoryBackfillCheckpoint checkpoint)
    {
        // A replay paused at a batch boundary, or a completed source that has
        // grown since, holds a trusted contiguous prefix of the source.
        var resumable =
            string.Equals(checkpoint.State, "paused", StringComparison.Ordinal)
            && (checkpoint.PendingReason is null
                || string.Equals(
                    checkpoint.PendingReason,
                    "incomplete_tail",
                    StringComparison.Ordinal))
            || string.Equals(checkpoint.State, "pending", StringComparison.Ordinal)
            && string.Equals(
                checkpoint.PendingReason,
                "source_grew_after_complete",
                StringComparison.Ordinal);
        return resumable
               && checkpoint.ByteOffset > 0
               && checkpoint.NextTokenOrdinal == checkpoint.TokenEvents
               && HasTrustedReplayState(checkpoint);
    }

    private async Task<bool> ParentPrefixCoversForkAsync(
        FileInfo parent,
        HistoryBackfillCheckpoint checkpoint,
        DateTimeOffset forkedAt,
        HistoryBackfillOptions options,
        CancellationToken cancellationToken)
    {
        var horizon = forkedAt + ForkAncestryMargin;
        if (DateTimeOffset.UtcNow <= horizon)
        {
            return false;
        }

        // Codex appends rollout records in time order. If the first token
        // record after the replayed prefix is later than the fork, every
        // parent token the child could have restated is already in the
        // prefix's fingerprints. Anything that cannot be read is unproven.
        var offset = checkpoint.ByteOffset;
        var probeEnd = Math.Min(parent.Length, offset + ForkCoverageProbeBytes);
        while (offset < probeEnd)
        {
            var requested = checked((int)Math.Min(
                options.ReadChunkBytes,
                probeEnd - offset));
            var read = await SharedJsonlReader.ReadCompleteLinesAsync(
                HistoryReadPath(parent.FullName),
                offset,
                requested,
                options.MaxLineBytes,
                cancellationToken: cancellationToken);
            for (var index = 0; index < read.Lines.Count; index++)
            {
                if (read.OversizedLineBoundaries.Contains(index))
                {
                    return false;
                }

                var envelope = CodexTokenEnvelopeClassifier.Classify(read.Lines[index]);
                if (envelope == CodexTokenEnvelopeClassification.NonToken)
                {
                    continue;
                }

                if (envelope == CodexTokenEnvelopeClassification.Unclassifiable)
                {
                    return false;
                }

                try
                {
                    var parsed = _parser.Parse(
                        parent.FullName,
                        read.Lines[index],
                        includeContent: false);
                    return parsed?.Kind == "token_count" && parsed.Timestamp > horizon;
                }
                catch (Exception exception) when (exception is JsonException or FormatException)
                {
                    return false;
                }
            }

            if (read.OversizedLineBoundaries.Contains(read.Lines.Count)
                || read.IsDiscardingOversizedLine)
            {
                return false;
            }

            if (read.NextOffset >= read.FileLength)
            {
                // Nothing token-bearing follows the prefix: whatever the parent
                // writes from now on postdates the fork.
                return true;
            }

            if (read.NextOffset <= offset
                || offset + requested >= read.FileLength)
            {
                // No progress, or a record still being written at the end.
                return false;
            }

            offset = read.NextOffset;
        }

        return false;
    }

    private static bool IsTrustedCompletedCheckpoint(
        HistoryBackfillCheckpoint checkpoint)
    {
        return string.Equals(
                   checkpoint.State,
                   "complete",
                   StringComparison.Ordinal)
               && checkpoint.ByteOffset == checkpoint.FileLength
               && HasTrustedReplayState(checkpoint);
    }

    private static bool IsTrustedCompletedPrefixCheckpoint(
        HistoryBackfillCheckpoint checkpoint)
    {
        return IsTrustedCompletedCheckpoint(checkpoint)
               || (string.Equals(
                       checkpoint.State,
                       "pending",
                       StringComparison.Ordinal)
                   && string.Equals(
                       checkpoint.PendingReason,
                       "source_grew_after_complete",
                       StringComparison.Ordinal)
                   && checkpoint.ByteOffset > 0
                   && checkpoint.ByteOffset < checkpoint.FileLength
                   && HasTrustedReplayState(checkpoint));
    }

    private static bool HasTrustedReplayState(
        HistoryBackfillCheckpoint checkpoint)
    {
        return checkpoint.ParseErrors == 0
               && checkpoint.SkippedOversizedLines == 0
               && checkpoint.SequenceTrusted
               && checkpoint.NextTokenOrdinal is not null
               && string.Equals(
                   checkpoint.TokenOrdinalContract,
                   CodexTokenEnvelopeClassifier.CurrentOrdinalContract,
                   StringComparison.Ordinal);
    }

    private async Task<IndependentRootProofValidation>
        ValidateIndependentCreateThreadProofAsync(
            FileInfo childFile,
            HistoryBackfillOptions options,
            CancellationToken cancellationToken)
    {
        HistoryIndependentRootProof? proof = null;
        var canonicalFileSessionId =
            ExtractCanonicalSessionIdFromPath(childFile.FullName);
        if (canonicalFileSessionId is not null)
        {
            options.ProvenIndependentCreateThreads.TryGetValue(
                canonicalFileSessionId,
                out proof);
        }
        else
        {
            var pathMatches =
                options.ProvenIndependentCreateThreads.Values
                    .Where(
                        candidate => PathsEqual(
                            candidate.ChildSourcePath,
                            childFile.FullName))
                    .Take(2)
                    .ToArray();
            if (pathMatches.Length > 1)
            {
                return IndependentRootProofValidation.Invalid;
            }

            proof = pathMatches.SingleOrDefault();
        }

        if (proof is null)
        {
            return IndependentRootProofValidation.NotPresent;
        }

        var directProof =
            string.Equals(
                proof.CreationKind,
                DirectCreateThreadProofKind,
                StringComparison.Ordinal)
            && proof.PromptEnvelopeVerified
            && IsSha256(proof.PromptSha256)
            && IsSha256(proof.TaskPayloadSha256);
        var nestedProof =
            string.Equals(
                proof.CreationKind,
                NestedCreateThreadProofKind,
                StringComparison.Ordinal)
            && !proof.PromptEnvelopeVerified
            && proof.PromptSha256 is null
            && IsSha256(proof.TaskPayloadSha256);
        if (!CanonicalSessionIdentity.TryNormalize(
                proof.ChildSessionId,
                out var childSessionId)
            || !CanonicalSessionIdentity.TryNormalize(
                proof.ParentSessionId,
                out var parentSessionId)
            || string.Equals(
                childSessionId,
                parentSessionId,
                StringComparison.OrdinalIgnoreCase)
            || canonicalFileSessionId is not null
               && !string.Equals(
                   childSessionId,
                   canonicalFileSessionId,
                   StringComparison.OrdinalIgnoreCase)
            || !proof.SealedSourcesVerified
            || proof.ForkPrefixBoundary != 0
            || !proof.ThreadIdExactMatch
            || !proof.NoExplicitAncestry
            || !proof.FirstTotalEqualsLast
            || !proof.FirstTotalPositive
            || !proof.SequenceMonotonic
            || !proof.ParentFingerprintOverlapAbsent
            || !IsSha256(proof.CreationCallIdSha256)
            || !directProof && !nestedProof
            || proof.ChildSourceManifestIndex < 0
            || proof.ParentSourceManifestIndex < 0
            || proof.ChildSourceManifestIndex
               == proof.ParentSourceManifestIndex
            || proof.CreationCallLine <= 0
            || proof.CreationOutputLine
               <= proof.CreationCallLine
            || proof.CreationCallAt > proof.CreationOutputAt
            || proof.CreationOutputAt > proof.ChildStartedAt
            || proof.ChildStartedAt - proof.CreationOutputAt
               > MaximumCreateThreadProofLead
            || proof.ChildSealedLength <= 0
            || proof.ParentSealedLength <= 0
            || string.IsNullOrWhiteSpace(
                proof.ChildContinuityFingerprint)
            || string.IsNullOrWhiteSpace(
                proof.ParentContinuityFingerprint)
            || !PathsEqual(
                proof.ChildSourcePath,
                childFile.FullName)
            || PathsEqual(
                proof.ParentSourcePath,
                childFile.FullName)
            || !IsPathWithinConfiguredRoots(
                proof.ChildSourcePath,
                options)
            || !IsPathWithinConfiguredRoots(
                proof.ParentSourcePath,
                options))
        {
            return IndependentRootProofValidation.Invalid;
        }

        try
        {
            childFile.Refresh();
            var parentFile = new FileInfo(
                Path.GetFullPath(proof.ParentSourcePath));
            parentFile.Refresh();
            if (!childFile.Exists
                || !parentFile.Exists
                || childFile.Length != proof.ChildSealedLength
                || parentFile.Length != proof.ParentSealedLength)
            {
                return IndependentRootProofValidation.Invalid;
            }

            var childFingerprint =
                await SourceContinuityFingerprint.ComputeAsync(
                    HistoryReadPath(childFile.FullName),
                    proof.ChildSealedLength,
                    cancellationToken);
            var parentFingerprint =
                await SourceContinuityFingerprint.ComputeAsync(
                    HistoryReadPath(parentFile.FullName),
                    proof.ParentSealedLength,
                    cancellationToken);
            childFile.Refresh();
            parentFile.Refresh();
            if (!childFile.Exists
                || !parentFile.Exists
                || childFile.Length != proof.ChildSealedLength
                || parentFile.Length != proof.ParentSealedLength
                || !string.Equals(
                    childFingerprint,
                    proof.ChildContinuityFingerprint,
                    StringComparison.Ordinal)
                || !string.Equals(
                    parentFingerprint,
                    proof.ParentContinuityFingerprint,
                    StringComparison.Ordinal))
            {
                return IndependentRootProofValidation.Invalid;
            }

            // Treat the injected proof as an index, not as authority. Re-scan
            // the sealed parent/child pair and require the scanner to derive
            // the same call/output, chronology, metadata, and token assertions.
            var rescanned =
                await AccountingCreateThreadProvenanceScanner.ScanAsync(
                    new[]
                    {
                        new AccountingCreateThreadProvenanceSource(
                            proof.ParentSourceManifestIndex,
                            parentFile.FullName,
                            proof.ParentSealedLength,
                            parentSessionId,
                            parentFingerprint),
                        new AccountingCreateThreadProvenanceSource(
                            proof.ChildSourceManifestIndex,
                            childFile.FullName,
                            proof.ChildSealedLength,
                            childSessionId,
                            childFingerprint)
                    },
                    cancellationToken);
            var expected = proof with { SealedSourcesVerified = false };
            // A parent can contain several valid create_thread calls. This
            // targeted re-scan intentionally includes only the child being
            // validated, so siblings appear as rejected candidates because
            // their sealed sources are absent from this two-file view. The
            // injected proof was already produced by the full sealed-source
            // scan; here we only require the target proof to be reproduced
            // exactly and reject any actual scan conflict.
            return rescanned.ConflictCount == 0
                   && rescanned.Proofs.Count == 1
                   && rescanned.ProofsBySessionId.TryGetValue(
                       childSessionId,
                       out var rescannedProof)
                   && rescannedProof == expected
                ? IndependentRootProofValidation.Valid
                : IndependentRootProofValidation.Invalid;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException)
        {
            return IndependentRootProofValidation.Invalid;
        }
    }

    private static bool PathsEqual(
        string left,
        string right)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(left),
                Path.GetFullPath(right),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or NotSupportedException
                or IOException)
        {
            return false;
        }
    }

    private static bool IsPathWithin(
        string candidate,
        string root)
    {
        try
        {
            var relative = Path.GetRelativePath(
                Path.GetFullPath(root),
                Path.GetFullPath(candidate));
            return !Path.IsPathRooted(relative)
                && !string.Equals(
                    relative,
                    "..",
                    StringComparison.Ordinal)
                && !relative.StartsWith(
                    $"..{Path.DirectorySeparatorChar}",
                    StringComparison.Ordinal)
                && !relative.StartsWith(
                    $"..{Path.AltDirectorySeparatorChar}",
                    StringComparison.Ordinal);
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or NotSupportedException
                or IOException)
        {
            return false;
        }
    }

    private static bool IsPathWithinConfiguredRoots(
        string candidate,
        HistoryBackfillOptions options)
    {
        return new[] { options.SessionsRoot }
            .Concat(options.AdditionalSessionsRoots)
            .Any(root => IsPathWithin(candidate, root));
    }

    private static bool IsSha256(string? value)
    {
        return value is { Length: 64 }
            && value.All(
                static character =>
                    character is >= '0' and <= '9'
                    or >= 'a' and <= 'f');
    }

    private async Task<ForkMatcherPreparation> PrepareForkPrefixMatcherAsync(
        string sourcePath,
        HistoryBackfillCheckpoint checkpoint,
        ForkReplayContext? context,
        CancellationToken cancellationToken)
    {
        if (context is null)
        {
            return new ForkMatcherPreparation(true, null);
        }

        var childFingerprints =
            await _repository.GetHistoryTokenFingerprintsAsync(
                sourcePath,
                cancellationToken);
        if (childFingerprints.Count != checkpoint.TokenEvents
            || childFingerprints.Where(
                    static (fingerprint, index) => fingerprint.TokenOrdinal != index)
                .Any())
        {
            await RecordForkIssueAsync(
                sourcePath,
                "fork_child_fingerprints_incomplete",
                "The child checkpoint could not be reconstructed from a complete raw fingerprint sequence; exact replay was deferred.",
                cancellationToken);
            return new ForkMatcherPreparation(false, null);
        }

        var matcher = new ForkPrefixMatcher(context.ParentFingerprints);
        foreach (var fingerprint in childFingerprints)
        {
            matcher.Classify(fingerprint);
        }

        if (!checkpoint.SequenceTrusted
            && (checkpoint.ParseErrors > 0
                || checkpoint.SkippedOversizedLines > 0))
        {
            matcher.RestoreUnproven();
        }

        if (checkpoint.ParseErrors == 0
            && checkpoint.SkippedOversizedLines == 0)
        {
            var hasRecoveredFirstUniqueExact =
                matcher.Classification == ForkTokenClassification.Unique
                && matcher.MatchedPrefixLength == 0
                && HasRecoverableFirstUniqueFingerprint(
                    sourcePath,
                    checkpoint.SessionId,
                    childFingerprints);
            var expectedExact = matcher.Classification switch
            {
                ForkTokenClassification.Copied => 0,
                ForkTokenClassification.Unique when matcher.MatchedPrefixLength > 0 =>
                    checkpoint.TokenEvents - matcher.MatchedPrefixLength,
                ForkTokenClassification.Unique =>
                    Math.Max(0, checkpoint.TokenEvents - 1)
                    + (hasRecoveredFirstUniqueExact ? 1 : 0),
                _ => 0
            };
            if (checkpoint.ExactSamples != expectedExact)
            {
                await RecordForkIssueAsync(
                    sourcePath,
                    "fork_child_alignment_state_untrusted",
                    "The durable child exact-sample state does not agree with arbitrary-offset fork alignment; a rebuild is required.",
                    cancellationToken);
                return new ForkMatcherPreparation(false, null);
            }
        }

        return new ForkMatcherPreparation(true, matcher);
    }

    private async Task<ForkDeclaration> ReadForkDeclarationAsync(
        FileInfo file,
        HistoryBackfillOptions options,
        CancellationToken cancellationToken)
    {
        if (file.Length == 0)
        {
            return new ForkDeclaration(true, false, null);
        }

        var canonicalSessionId = ExtractCanonicalSessionIdFromPath(file.FullName);
        var offset = 0L;
        var hasPriorJsonRecord = false;
        var scanLimit = Math.Min(
            file.Length,
            Math.Max(options.ReadChunkBytes, ForkDeclarationScanBytes));
        // A fork child is asked again on every append. Records are judged in
        // file order, so whatever the head decides, the full chunk decides too.
        // An undecided head proves nothing: the scan then starts over at byte
        // zero with full chunks, and every rule below applies unchanged.
        var headOnly = Math.Min(scanLimit, options.ReadChunkBytes) > ForkDeclarationHeadBytes;
        while (offset < scanLimit)
        {
            var readBytes = headOnly
                ? ForkDeclarationHeadBytes
                : checked((int)Math.Min(
                    options.ReadChunkBytes,
                    scanLimit - offset));
            var result = await SharedJsonlReader.ReadCompleteLinesAsync(
                HistoryReadPath(file.FullName),
                offset,
                readBytes,
                options.MaxLineBytes,
                cancellationToken: cancellationToken);
            foreach (var line in result.Lines)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var isFirstJsonRecord = !hasPriorJsonRecord;
                hasPriorJsonRecord = true;
                ParsedTelemetryEvent? parsed;
                try
                {
                    parsed = _parser.Parse(file.FullName, line, includeContent: false);
                }
                catch (Exception exception) when (exception is JsonException or FormatException)
                {
                    return new ForkDeclaration(false, true, null);
                }

                if (parsed?.Kind != "session_meta")
                {
                    continue;
                }

                if (canonicalSessionId is not null
                    && (!CanonicalSessionIdentity.TryNormalize(parsed.SessionId, out var metadataSessionId)
                        || !string.Equals(
                            metadataSessionId,
                            canonicalSessionId,
                            StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (parsed.ForkAncestryAmbiguous)
                {
                    if (isFirstJsonRecord
                        && IsCanonicalParentlessSubagentRecord(
                            line,
                            canonicalSessionId,
                            parsed))
                    {
                        return new ForkDeclaration(
                            true,
                            false,
                            null,
                            IndependentZeroPrefix: true);
                    }

                    return new ForkDeclaration(true, true, null);
                }

                if (parsed.ForkedFromSessionId is null)
                {
                    return new ForkDeclaration(true, false, null);
                }

                return CanonicalSessionIdentity.TryNormalize(parsed.ForkedFromSessionId, out var parentId)
                    ? new ForkDeclaration(true, false, parentId, StartedAt: parsed.Timestamp)
                    : new ForkDeclaration(true, true, null);
            }

            if (headOnly)
            {
                headOnly = false;
                hasPriorJsonRecord = false;
                continue;
            }

            if (result.SkippedOversizedLines > 0 || result.IsDiscardingOversizedLine)
            {
                return new ForkDeclaration(false, true, null);
            }

            if (result.NextOffset <= offset)
            {
                return new ForkDeclaration(false, false, null);
            }

            offset = result.NextOffset;
        }

        // A canonical rollout filename without its matching metadata is
        // provisional, not evidence of a non-fork session.
        return canonicalSessionId is null && offset >= file.Length
            ? new ForkDeclaration(true, false, null)
            : new ForkDeclaration(false, false, null);
    }

    private static bool IsCanonicalParentlessSubagentRecord(
        string line,
        string? canonicalSessionId,
        ParsedTelemetryEvent parsed)
    {
        if (canonicalSessionId is null
            || !string.Equals(
                parsed.SessionKind,
                "subagent",
                StringComparison.OrdinalIgnoreCase)
            || parsed.ForkedFromSessionId is not null)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (!root.TryGetProperty("type", out var type)
                || !string.Equals(
                    type.GetString(),
                    "session_meta",
                    StringComparison.Ordinal)
                || !root.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var metadataSessionId =
                GetJsonString(payload, "id")
                ?? GetJsonString(payload, "session_id");
            if (!CanonicalSessionIdentity.TryNormalize(
                    metadataSessionId,
                    out var normalizedSessionId)
                || !string.Equals(
                    normalizedSessionId,
                    canonicalSessionId,
                    StringComparison.OrdinalIgnoreCase)
                || HasJsonString(payload, "forked_from_id")
                || HasJsonString(payload, "parent_thread_id"))
            {
                return false;
            }

            var legacySessionId = GetJsonString(payload, "session_id");
            if (CanonicalSessionIdentity.TryNormalize(legacySessionId, out var normalizedLegacy)
                && !string.Equals(
                    normalizedLegacy,
                    canonicalSessionId,
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (payload.TryGetProperty("source", out var source)
                && source.ValueKind == JsonValueKind.Object
                && source.TryGetProperty("subagent", out var subagent)
                && subagent.ValueKind == JsonValueKind.Object
                && subagent.TryGetProperty("thread_spawn", out var spawn)
                && spawn.ValueKind == JsonValueKind.Object
                && HasJsonString(spawn, "parent_thread_id"))
            {
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasJsonString(JsonElement parent, string name)
    {
        return !string.IsNullOrWhiteSpace(GetJsonString(parent, name));
    }

    private static string? GetJsonString(JsonElement parent, string name)
    {
        return parent.TryGetProperty(name, out var value)
               && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private async Task RecordForkIssueAsync(
        string sourcePath,
        string kind,
        string message,
        CancellationToken cancellationToken)
    {
        await _repository.RecordHistoryBackfillIssueAsync(
            new HistoryBackfillIssue(
                sourcePath,
                0,
                kind,
                message,
                DateTimeOffset.UtcNow),
            cancellationToken);
    }

    private SessionIdentityObservation ObserveSessionIdentity(
        string sourcePath,
        string line,
        ref string sessionId,
        ref bool sessionIdentityLocked)
    {
        try
        {
            var parsed = _parser.Parse(sourcePath, line, includeContent: false);
            var identity = ResolveCanonicalSessionIdentity(
                sourcePath,
                parsed?.SessionId);
            if (parsed?.Kind != "session_meta"
                || identity.MetadataSessionId is not { } incomingSessionId)
            {
                return SessionIdentityObservation.Invalid;
            }

            if (!sessionIdentityLocked)
            {
                sessionId = incomingSessionId;
                sessionIdentityLocked = true;
                return SessionIdentityObservation.Accepted;
            }

            return string.Equals(
                sessionId,
                incomingSessionId,
                StringComparison.OrdinalIgnoreCase)
                ? SessionIdentityObservation.Matched
                : SessionIdentityObservation.Conflict;
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            // Only token-bearing corrupt records affect the exact-delta chain.
            return SessionIdentityObservation.Invalid;
        }
    }

    private static bool IsValid(TokenUsage usage)
    {
        return usage.InputTokens >= 0
            && usage.CachedInputTokens >= 0
            && usage.CacheWriteInputTokens >= 0
            && usage.OutputTokens >= 0
            && usage.ReasoningOutputTokens >= 0
            && usage.ReportedTotalTokens >= 0;
    }

    private static bool IsZero(TokenUsage usage)
    {
        return usage.InputTokens == 0
            && usage.CachedInputTokens == 0
            && usage.CacheWriteInputTokens == 0
            && usage.OutputTokens == 0
            && usage.ReasoningOutputTokens == 0
            && usage.ReportedTotalTokens == 0;
    }

    // Sources replayed before service tiers were recorded hold Fast-mode
    // evidence that History will never read again. Scan exactly that prefix
    // once, newest first, within half of the batch byte budget; returns
    // whether any source still owes a scan and how many bytes were read.
    private async Task<(bool Pending, long BytesScanned)> BackfillServiceTiersAsync(
        IReadOnlyList<FileInfo> files,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints,
        HistoryBackfillOptions options,
        long alreadyInspected,
        HashSet<string> checkedDirectories,
        CancellationToken cancellationToken)
    {
        var coverage = await _repository.GetCodexServiceTierCoverageAsync(
            cancellationToken);
        var owed = files
            .Where(file => !options.ScheduledSweep || !_repository.ActiveTokens.Owns(file.FullName, options, checkedDirectories))
            .Select(file => (
                File: file,
                From: coverage.GetValueOrDefault(file.FullName),
                To: checkpoints.TryGetValue(file.FullName, out var checkpoint)
                    ? Math.Min(checkpoint.ByteOffset, file.Length)
                    : 0))
            .Where(item => item.To > item.From
                           && !_serviceTierScanFailures.Contains(item.File.FullName))
            .OrderByDescending(static item => item.File.LastWriteTimeUtc)
            .ToList();
        var budget = Math.Min(
            options.MaxBytesPerBatch / 2L,
            options.MaxBytesPerBatch - alreadyInspected);
        long spent = 0;
        foreach (var (file, from, to) in owed)
        {
            // A range larger than the whole share may still go first in an
            // otherwise idle batch, so a big source cannot stall the scan.
            if (spent + (to - from) > budget
                && (spent > 0 || alreadyInspected > 0 || budget <= 0))
            {
                return (true, spent);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var sessionId = ExtractCanonicalSessionIdFromPath(file.FullName)
                            ?? CreateFallbackSessionId(file.FullName);
            var events = new List<CodexServiceTierEvent>();
            var modelContextStartsAt = await ReadSourceStartedAtAsync(file, options, cancellationToken);
            var historyStartOrdinal = _sourceHistoryStartOrdinals.GetValueOrDefault(file.FullName);
            var offset = from;
            var discardLeading = false;
            try
            {
                while (offset < to)
                {
                    var read = await SharedJsonlReader.ReadCompleteLinesAsync(
                        HistoryReadPath(file.FullName),
                        offset,
                        checked((int)Math.Min(options.ReadChunkBytes, to - offset)),
                        options.MaxLineBytes,
                        discardLeadingOversizedLine: discardLeading,
                        cancellationToken: cancellationToken);
                    foreach (var line in read.Lines)
                    {
                        if (CodexServiceTierRecord.IsCandidate(line)
                            && CodexServiceTierRecord.TryParseContext(
                                line,
                                out var observedAt,
                                out var serviceTier,
                                out var contextModel,
                                historyStartOrdinal))
                        {
                            events.Add(
                                new CodexServiceTierEvent(sessionId, observedAt, serviceTier,
                                    modelContextStartsAt is { } sourceStarted && observedAt >= sourceStarted ? contextModel : null));
                        }
                    }

                    if (read.NextOffset <= offset)
                    {
                        break;
                    }

                    offset = read.NextOffset;
                    discardLeading = read.IsDiscardingOversizedLine;
                }
            }
            catch (Exception exception) when (
                SourcePathStatusRegistry.IsRecoverableSourceException(exception))
            {
                // Retried on the next process start, not on every batch.
                _serviceTierScanFailures.Add(file.FullName);
                continue;
            }

            // A range that cannot advance (a record cut at the boundary) is
            // treated as read; its tail cannot hold a settings record.
            await _repository.RecordCodexServiceTiersAsync(
                file.FullName,
                from,
                Math.Max(offset, to),
                events,
                cancellationToken);
            spent += to - from;
        }

        return (false, spent);
    }

    // A completed source is never replayed again, so a session whose turn
    // context was dropped before missing models could be filled keeps NULL
    // and lands in "unknown model" for reports, credits and forecasts. Once
    // per process, recover it from the newest page's first turn context.
    private async Task RepairMissingSessionModelsAsync(
        IReadOnlyDictionary<string, FileInfo[]> canonicalSources,
        HistoryBackfillOptions options,
        CancellationToken cancellationToken)
    {
        var missing = await _repository.GetCodexSessionsMissingModelAsync(
            cancellationToken);
        foreach (var sessionId in missing)
        {
            if (!canonicalSources.TryGetValue(sessionId, out var sources))
            {
                continue;
            }

            foreach (var source in sources.OrderByDescending(
                         static file => file.Name,
                         StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (options.ScheduledSweep && _repository.ActiveTokens.Owns(source.FullName, options)) continue;
                string? model;
                try
                {
                    model = await ReadFirstTurnContextModelAsync(
                        source,
                        options,
                        cancellationToken);
                }
                catch (Exception exception) when (
                    SourcePathStatusRegistry.IsRecoverableSourceException(exception))
                {
                    continue;
                }

                if (model is not null)
                {
                    await _repository.FillMissingSessionModelAsync(
                        sessionId,
                        model,
                        cancellationToken);
                    break;
                }
            }
        }
    }

    private async Task<string?> ReadFirstTurnContextModelAsync(
        FileInfo source,
        HistoryBackfillOptions options,
        CancellationToken cancellationToken)
    {
        source.Refresh();
        var limit = Math.Min(source.Length, ModelProbeBytes);
        var requested = ModelProbeChunkBytes;
        long offset = 0;
        while (offset < limit)
        {
            var read = await SharedJsonlReader.ReadCompleteLinesAsync(
                HistoryReadPath(source.FullName),
                offset,
                checked((int)Math.Min(requested, limit - offset)),
                options.MaxLineBytes,
                cancellationToken: cancellationToken);
            foreach (var line in read.Lines)
            {
                if (!line.Contains("\"type\":\"turn_context\"", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    var parsed = _parser.Parse(source.FullName, line, includeContent: false);
                    if (parsed?.Kind == "turn_context"
                        && !string.IsNullOrWhiteSpace(parsed.Model))
                    {
                        return parsed.Model;
                    }
                }
                catch (Exception exception) when (exception is JsonException or FormatException)
                {
                }
            }

            if (read.NextOffset <= offset)
            {
                // A record longer than the window: widen it until the cap.
                if (requested >= limit - offset)
                {
                    break;
                }

                requested = (int)Math.Min((long)requested * 4, limit - offset);
                continue;
            }

            offset = read.NextOffset;
        }

        return null;
    }

    private async Task TryPersistSessionMetadataAsync(
        string sourcePath,
        string line,
        string sessionId,
        CancellationToken cancellationToken)
    {
        try
        {
            var parsed = _parser.Parse(
                sourcePath,
                line,
                includeContent: false);
            if (parsed is null
                || parsed.Kind is not ("session_meta" or "turn_context"))
            {
                return;
            }

            if (parsed.Kind == "session_meta"
                && (!CanonicalSessionIdentity.TryNormalize(
                        parsed.SessionId,
                        out var metadataSessionId)
                    || !string.Equals(
                        metadataSessionId,
                        sessionId,
                        StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            ProjectIdentity? project = null;
            if (!string.IsNullOrWhiteSpace(parsed.ProjectPath))
            {
                project = ProjectIdentityResolver.Resolve(
                    parsed.ProjectPath,
                    sessionId);
            }

            await _repository.UpsertHistoricalSessionAsync(
                new SessionSnapshot
                {
                    Provider = "codex",
                    SessionId = sessionId,
                    SourcePath = sourcePath,
                    ParentSessionId = parsed.Kind == "session_meta"
                        ? parsed.ForkedFromSessionId
                        : null,
                    SessionKind = parsed.Kind == "session_meta"
                        ? parsed.SessionKind
                        : "root",
                    ThreadSource = parsed.ThreadSource,
                    AgentNickname = parsed.AgentNickname,
                    AgentRole = parsed.AgentRole,
                    AgentPath = parsed.AgentPath,
                    AgentDepth = parsed.AgentDepth,
                    ProjectPath = parsed.ProjectPath,
                    ProjectName = project?.DisplayName,
                    Project = project,
                    Model = parsed.Model,
                    CliVersion = parsed.CliVersion,
                    StartedAt = parsed.Kind == "session_meta"
                        ? parsed.Timestamp
                        : null,
                    LastEventAt = parsed.Timestamp,
                    Coverage = parsed.Kind == "session_meta"
                        ? "canonical_metadata"
                        : "tail_snapshot",
                    Provenance = IsFallbackSessionId(sessionId)
                        ? ProvenanceGrade.StaleOrUnknown
                        : ProvenanceGrade.LocalExact
                },
                cancellationToken);
        }
        catch (Exception exception) when (
            exception is JsonException or FormatException)
        {
            // The accounting loop records malformed token-bearing lines. Never
            // invent session metadata from a record rejected by the parser.
        }
    }

    private static SessionSnapshot CreateHistorySessionUsage(
        string sourcePath,
        string sessionId,
        ParsedTelemetryEvent parsed,
        bool ordinalTrusted)
    {
        return new SessionSnapshot
        {
            Provider = "codex",
            SessionId = sessionId,
            SourcePath = sourcePath,
            LastEventAt = parsed.Timestamp,
            TotalUsage = parsed.TotalTokenUsage ?? TokenUsage.Empty,
            LastUsage = parsed.LastTokenUsage,
            ContextWindow = parsed.ContextWindow,
            Coverage = "tail_snapshot",
            Provenance =
                    ordinalTrusted && !IsFallbackSessionId(sessionId)
                        ? ProvenanceGrade.LocalExact
                        : ProvenanceGrade.StaleOrUnknown
        };
    }

    private static TokenUsage? GetRecoverableLastUsage(
        ParsedTelemetryEvent parsed,
        TokenUsage total)
    {
        var last = parsed.LastTokenUsage;
        return last is not null
               && IsValid(last)
               && total.IsMonotonicFrom(last)
            ? last
            : null;
    }

    private static bool HasRecoverableFirstUniqueFingerprint(
        string sourcePath,
        string sessionId,
        IReadOnlyList<HistoryTokenFingerprint> fingerprints)
    {
        if (IsFallbackSessionId(sessionId)
            || !CanonicalSessionIdentity.TryNormalize(sessionId, out _)
            || fingerprints.Count == 0)
        {
            return false;
        }

        var first = fingerprints[0];
        var last = first.Last;
        return first.TokenOrdinal == 0
            && string.Equals(
                first.SourcePath,
                sourcePath,
                StringComparison.OrdinalIgnoreCase)
            && last is not null
            && IsValid(last)
            && first.Total.IsMonotonicFrom(last);
    }

    private static HistoryBackfillCheckpoint NewCheckpoint(FileInfo file, DateTimeOffset now)
    {
        return new HistoryBackfillCheckpoint(
            file.FullName,
            0,
            file.Length,
            file.LastWriteTimeUtc,
            "pending",
            null,
            ExtractCanonicalSessionIdFromPath(file.FullName)
            ?? CreateFallbackSessionId(file.FullName),
            null,
            true,
            0,
            0,
            0,
            0,
            now,
            null,
            0,
            CodexTokenEnvelopeClassifier.CurrentOrdinalContract);
    }

    private static bool IsPending(
        FileInfo file,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints)
    {
        if (!checkpoints.TryGetValue(file.FullName, out var checkpoint))
        {
            return true;
        }

        if (checkpoint.State == "invalidated")
        {
            return false;
        }

        return HasSourceMetadataChange(file, checkpoint)
            || checkpoint.ByteOffset > file.Length
            || checkpoint.ByteOffset < file.Length
            || checkpoint.State != "complete";
    }

    private static bool IsResumableCheckpoint(HistoryBackfillCheckpoint? checkpoint)
    {
        return checkpoint is not null
               && (string.Equals(checkpoint.State, "pending", StringComparison.Ordinal)
                   || string.Equals(checkpoint.State, "paused", StringComparison.Ordinal));
    }

    private static bool IsTargetedRootDeferred(
        HistoryBackfillCheckpoint? checkpoint)
    {
        return checkpoint is not null
               && string.Equals(
                   checkpoint.State,
                   "invalidated",
                   StringComparison.Ordinal)
               && checkpoint.PendingReason?.StartsWith(
                   TargetedRootDeferredPrefix,
                   StringComparison.Ordinal) == true
               && checkpoint.ByteOffset == 0
               && checkpoint.TokenEvents == 0
               && checkpoint.ExactSamples == 0;
    }

    private static bool IsTargetedRootRetryDue(
        FileInfo file,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints,
        DateTimeOffset now)
    {
        if (!checkpoints.TryGetValue(file.FullName, out var checkpoint)
            || !IsTargetedRootDeferred(checkpoint))
        {
            return false;
        }

        return file.Length != checkpoint.FileLength
               || file.LastWriteTimeUtc != checkpoint.LastWriteAt.UtcDateTime;
    }

    private static bool HasUnresolvedSource(
        IReadOnlyList<FileInfo> files,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints)
    {
        // Retain unavailable old checkpoints and their quality diagnostics, but
        // completion describes the currently observable source inventory.
        return files.Any(file =>
            checkpoints.TryGetValue(file.FullName, out var checkpoint)
                && checkpoint.State == "invalidated"
            || IsPending(file, checkpoints));
    }

    private static bool HasSourceMetadataChange(
        FileInfo file,
        HistoryBackfillCheckpoint checkpoint)
    {
        return file.Length < checkpoint.FileLength
            || (file.Length > 0
                && file.Length == checkpoint.FileLength
                && file.LastWriteTimeUtc != checkpoint.LastWriteAt.UtcDateTime);
    }

    private async Task<bool> HasSourceContinuityBreakAsync(
        FileInfo file,
        HistoryBackfillCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        if (file.Length < checkpoint.FileLength
            || checkpoint.ByteOffset > file.Length)
        {
            return true;
        }

        var marker = await _repository.GetSourceContinuityMarkerAsync(
            ContinuityScope,
            file.FullName,
            cancellationToken);
        if (checkpoint.ByteOffset == 0 && marker is null)
        {
            return false;
        }

        if (marker is null || marker.ByteOffset != checkpoint.ByteOffset)
        {
            return true;
        }

        var sameLengthMetadataDrift =
            file.Length == checkpoint.FileLength
            && file.LastWriteTimeUtc != checkpoint.LastWriteAt.UtcDateTime;
        if (sameLengthMetadataDrift
            && SourceContinuityFingerprint.IsLegacyVersion1(marker.Fingerprint)
            && SourceContinuityFingerprint.HasUnobservedInterior(checkpoint.ByteOffset))
        {
            // A v1 marker cannot prove an unchanged large middle. Do not
            // manufacture v2 trust after metadata drift.
            return true;
        }

        var verification = await SourceContinuityFingerprint.VerifyAsync(
            HistoryReadPath(file.FullName),
            checkpoint.ByteOffset,
            marker.Fingerprint,
            verifyAllBlocks: sameLengthMetadataDrift,
            cancellationToken);
        if (!verification.IsMatch)
        {
            return true;
        }

        return false;
    }

    private async Task<SourceContinuityMarker> CreateContinuityMarkerAsync(
        string path,
        long offset,
        CancellationToken cancellationToken)
    {
        var previous = await _repository.GetSourceContinuityMarkerAsync(
            ContinuityScope,
            path,
            cancellationToken);
        var update = previous is not null && previous.ByteOffset <= offset
            ? await SourceContinuityFingerprint.UpdateAsync(
                HistoryReadPath(path),
                previous.ByteOffset,
                previous.Fingerprint,
                offset,
                cancellationToken)
            : await SourceContinuityFingerprint.ComputeWithMetricsAsync(
                HistoryReadPath(path),
                offset,
                cancellationToken);
        return new SourceContinuityMarker(
            ContinuityScope,
            path,
            offset,
            update.Fingerprint,
            DateTimeOffset.UtcNow);
    }

    private static double CalculateCoverage(
        IReadOnlyList<FileInfo> files,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints,
        long totalBytes)
    {
        if (totalBytes <= 0)
        {
            return 100;
        }

        long covered = 0;
        foreach (var file in files)
        {
            if (checkpoints.TryGetValue(file.FullName, out var checkpoint)
                && checkpoint.State != "invalidated")
            {
                covered += Math.Clamp(checkpoint.ByteOffset, 0, file.Length);
            }
        }

        return Math.Clamp(covered * 100d / totalBytes, 0, 100);
    }

    // The end-of-batch coverage boundary must observe growth even on untouched files.
    internal static FileInfo[] RefreshAvailableFiles(
        IEnumerable<FileInfo> files)
    {
        var available = new List<FileInfo>();
        foreach (var file in files)
        {
            try
            {
                file.RefreshLive();
                _ = file.Length;
                _ = file.LastWriteTimeUtc;
                available.Add(file);
            }
            catch (Exception exception) when (
                SourcePathStatusRegistry.IsRecoverableSourceException(exception))
            {
                // A live Codex rollout can move from sessions to archived_sessions
                // after discovery. The next batch rescans both roots; do not let a
                // stale FileInfo abort coverage or next-source calculation.
            }
        }

        return available.ToArray();
    }

    private static FileInfo[] OrderEligibleParentsBeforeChildren(
        IReadOnlyList<FileInfo> eligible,
        IReadOnlyDictionary<string, string> dependencies)
    {
        var indexByPath = eligible
            .Select((file, index) => (file.FullName, index))
            .ToDictionary(
                static item => item.FullName,
                static item => item.index,
                StringComparer.OrdinalIgnoreCase);
        var childrenByParent = new List<int>[eligible.Count];
        var indegree = new int[eligible.Count];
        for (var index = 0; index < eligible.Count; index++)
        {
            if (!dependencies.TryGetValue(
                    eligible[index].FullName,
                    out var parentPath)
                || !indexByPath.TryGetValue(parentPath, out var parentIndex)
                || parentIndex == index)
            {
                continue;
            }

            childrenByParent[parentIndex] ??= [];
            childrenByParent[parentIndex].Add(index);
            indegree[index]++;
        }

        var ready = new SortedSet<int>(
            Enumerable.Range(0, eligible.Count)
                .Where(index => indegree[index] == 0));
        var ordered = new List<FileInfo>(eligible.Count);
        var emitted = new bool[eligible.Count];
        while (ready.Count > 0)
        {
            var index = ready.Min;
            ready.Remove(index);
            emitted[index] = true;
            ordered.Add(eligible[index]);
            foreach (var child in childrenByParent[index] ?? [])
            {
                indegree[child]--;
                if (indegree[child] == 0)
                {
                    ready.Add(child);
                }
            }
        }

        // A cyclic or ambiguous relationship is not trusted by fork replay.
        // Keep those files in their original stable order so the normal
        // fail-closed ancestry checks remain authoritative.
        for (var index = 0; index < eligible.Count; index++)
        {
            if (!emitted[index])
            {
                ordered.Add(eligible[index]);
            }
        }

        return ordered.ToArray();
    }

    private static string? FindNextSourcePath(
        IReadOnlyList<FileInfo> files,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints)
    {
        return files.FirstOrDefault(
            file => IsPending(file, checkpoints)
                    || checkpoints.TryGetValue(file.FullName, out var checkpoint)
                    && IsTargetedRootDeferred(checkpoint))?.FullName;
    }

    private static string? FindNextEligibleSourcePath(
        IReadOnlyList<FileInfo> files,
        IReadOnlyDictionary<string, HistoryBackfillCheckpoint> checkpoints,
        DateTimeOffset now,
        TimeSpan minimumFileAge)
    {
        return files.FirstOrDefault(
            file =>
                now - new DateTimeOffset(file.LastWriteTimeUtc)
                    >= minimumFileAge
                && (IsPending(file, checkpoints)
                    || IsTargetedRootRetryDue(
                        file,
                        checkpoints,
                        now)))?.FullName;
    }

    private static string? ExtractCanonicalSessionIdFromPath(string path)
    {
        return ResolveCanonicalSessionIdentity(path, null).FileNameSessionId;
    }

    private sealed record HistorySweepManifest(
        string[] Roots,
        FileInfo[] Files,
        FileInfo[] CompressedFiles,
        int SourceFailures,
        int BatchesSinceDiscovery);

    private static string CreateFallbackSessionId(string path)
    {
        return CanonicalSessionIdentity.CreateFallback(path);
    }

    private static bool IsFallbackSessionId(string sessionId)
    {
        return CanonicalSessionIdentity.IsFallback(sessionId);
    }

    internal static CanonicalSessionIdentityDecision ResolveCanonicalSessionIdentity(
        string path,
        string? metadataSessionId)
    {
        return CanonicalSessionIdentity.Resolve(path, metadataSessionId);
    }

    private static HistoryBackfillBatchResult EmptyResult(HistoryBackfillBatchStatus status)
    {
        return new HistoryBackfillBatchResult(status, 0, 0, 0, 0, 0, 0, 0, 0, null);
    }

    private sealed record ForkDeclaration(
        bool Readable,
        bool Ambiguous,
        string? ParentSessionId,
        bool IndependentZeroPrefix = false,
        DateTimeOffset? StartedAt = null);

    private sealed record ForkReplayContext(
        IReadOnlyList<HistoryTokenFingerprint> ParentFingerprints);

    private sealed record ForkPreparation(
        bool CanProcess,
        ForkReplayContext? Context);

    private sealed record ForkMatcherPreparation(
        bool CanProcess,
        ForkPrefixMatcher? Matcher);

    private enum IndependentRootProofValidation
    {
        NotPresent,
        Valid,
        Invalid
    }

    private sealed class ForkPrefixMatcher
    {
        private readonly List<ForkAutomatonState> _states = [new ForkAutomatonState()];
        private int _lastState;
        private int _activeState;

        public ForkPrefixMatcher(IReadOnlyList<HistoryTokenFingerprint> parent)
        {
            string? previousSource = null;
            foreach (var fingerprint in parent)
            {
                // No child can prove an uninterrupted prefix across a page boundary.
                // The negative signature is internal to the matcher and cannot match
                // any valid source token; it is never published as token evidence.
                if (previousSource is not null && !string.Equals(previousSource, fingerprint.SourcePath, StringComparison.OrdinalIgnoreCase))
                    Extend(new ForkFingerprintKey(new TokenUsage(-1, -1, -1, -1, -1, -1), null, null));
                Extend(ForkFingerprintKey.From(fingerprint));
                previousSource = fingerprint.SourcePath;
            }
        }

        public long MatchedPrefixLength { get; private set; }

        public ForkTokenClassification Classification { get; private set; } =
            ForkTokenClassification.Copied;

        public ForkTokenClassification Classify(HistoryTokenFingerprint fingerprint)
        {
            if (Classification != ForkTokenClassification.Copied)
            {
                return Classification;
            }

            var key = ForkFingerprintKey.From(fingerprint);
            if (_states[_activeState].Transitions.TryGetValue(key, out var next))
            {
                _activeState = next;
                MatchedPrefixLength++;
                return Classification;
            }

            Classification = ForkTokenClassification.Unique;
            return Classification;
        }

        public void Invalidate()
        {
            if (Classification == ForkTokenClassification.Copied)
            {
                Classification = ForkTokenClassification.Unproven;
            }
        }

        public void RestoreUnproven()
        {
            Classification = ForkTokenClassification.Unproven;
        }

        private void Extend(ForkFingerprintKey key)
        {
            var current = _states.Count;
            _states.Add(
                new ForkAutomatonState
                {
                    MaximumLength = _states[_lastState].MaximumLength + 1
                });
            var predecessor = _lastState;
            while (predecessor >= 0
                   && !_states[predecessor].Transitions.ContainsKey(key))
            {
                _states[predecessor].Transitions[key] = current;
                predecessor = _states[predecessor].SuffixLink;
            }

            if (predecessor < 0)
            {
                _states[current].SuffixLink = 0;
            }
            else
            {
                var target = _states[predecessor].Transitions[key];
                if (_states[predecessor].MaximumLength + 1
                    == _states[target].MaximumLength)
                {
                    _states[current].SuffixLink = target;
                }
                else
                {
                    var clone = _states.Count;
                    _states.Add(
                        new ForkAutomatonState
                        {
                            MaximumLength = _states[predecessor].MaximumLength + 1,
                            SuffixLink = _states[target].SuffixLink,
                            Transitions = new Dictionary<ForkFingerprintKey, int>(
                                _states[target].Transitions)
                        });
                    while (predecessor >= 0
                           && _states[predecessor].Transitions.TryGetValue(key, out var linked)
                           && linked == target)
                    {
                        _states[predecessor].Transitions[key] = clone;
                        predecessor = _states[predecessor].SuffixLink;
                    }

                    _states[target].SuffixLink = clone;
                    _states[current].SuffixLink = clone;
                }
            }

            _lastState = current;
        }
    }

    private sealed class ForkAutomatonState
    {
        public int MaximumLength { get; init; }
        public int SuffixLink { get; set; } = -1;
        public Dictionary<ForkFingerprintKey, int> Transitions { get; set; } = [];
    }

    private readonly record struct ForkFingerprintKey(
        TokenUsage Total,
        TokenUsage? Last,
        long? ContextWindow)
    {
        public static ForkFingerprintKey From(HistoryTokenFingerprint fingerprint)
        {
            return new ForkFingerprintKey(
                fingerprint.Total,
                fingerprint.Last,
                fingerprint.ContextWindow);
        }
    }

    private enum ForkTokenClassification
    {
        Copied,
        Unique,
        Unproven
    }

    private enum SessionIdentityObservation
    {
        Invalid,
        Accepted,
        Matched,
        Conflict
    }

}

public sealed partial class CodexHistoryBackfill
{
    public event Action ActiveSourceAdvanced
    {
        add => _repository.ActiveSourceAdvanced += value;
        remove => _repository.ActiveSourceAdvanced -= value;
    }

    public async Task RestoreActiveSourcesAsync(HistoryBackfillOptions options, CancellationToken token)
    {
        if (!options.Enabled) return;
        await _repository.RestoreActiveSourcesAsync(_repository.ActiveTokens, options, token);
        await _repository.RestoreActiveSourcesAsync(_repository.ActiveQuota, options, token);
    }

    public bool HasActiveWork => _repository.ActiveTokens.HasWork || _repository.ActiveQuota.HasWork;

    /// <summary>
    /// Lets both active lanes share and prove only the bytes appended since their last proof and prove the
    /// whole prefix again at most every <paramref name="fullProofInterval"/> (60 minutes by default).
    /// Off unless called: every proof then covers the whole prefix.
    /// </summary>
    public void EnableIncrementalActiveVerification(TimeSpan? fullProofInterval = null) =>
        _repository.ActiveVerifiedPrefixes ??= new VerifiedPrefixCache(
            fullProofInterval ?? TimeSpan.FromMinutes(60));

    public Task PublishActiveManifestAsync(DateTimeOffset? next, CancellationToken cancellationToken) =>
        _repository.PublishActiveManifestAsync(next, cancellationToken);

    internal static bool IsActivePath(string path, HistoryBackfillOptions options, bool checkReparse = true,
        HashSet<string>? checkedDirectories = null) =>
        Path.IsPathFullyQualified(path) && path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
        && IsPathWithin(path, options.SessionsRoot)
        && !IsPathWithin(path, Path.Combine(options.SessionsRoot, "archived_sessions"))
        && !options.AdditionalSessionsRoots.Any(root => IsPathWithin(path, root))
        && (options.DecodedSourcesRoot is null || !IsPathWithin(path, options.DecodedSourcesRoot))
        && (!checkReparse || !HasExistingReparsePoint(path, new[] { options.SessionsRoot }, checkedDirectories));

    private sealed class ActiveChunk(HistoryBackfillCheckpoint checkpoint)
    {
        public HistoryBackfillCheckpoint State = checkpoint;
        public readonly List<TokenSampleBatchItem> Samples = [];
        public readonly List<HistoryTokenFingerprint> Fingerprints = [];
        public readonly List<CodexServiceTierEvent> Tiers = [];
        public ParsedTelemetryEvent? Last;
        public ParsedTelemetryEvent? Metadata;
        public long? HistoryStart;
        public long Lines;
        public SourceContinuityMarker? Boundary;
    }

    private sealed record RootStage(HistoryByteZeroRootCandidate Candidate, string Identity,
        HistoryBackfillCheckpoint? Expected, ActiveChunk Chunk);
    private readonly Dictionary<string, ForkDeclaration> _activeDeclarations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RootStage> _activeRoots = new(StringComparer.OrdinalIgnoreCase);

    private async Task<HistoryBackfillBatchResult> RunActiveBatchAsync(
        HistoryBackfillOptions options, CancellationToken token)
    {
        var lane = _repository.ActiveTokens;
        await _repository.RestoreActiveSourcesAsync(lane, options, token);
        var path = lane.Take();
        if (path is null || !IsFixtureHistorySource(path) || !IsActivePath(path, options, checkReparse: false))
        {
            if (path is not null) lane.Forget(path);
            return EmptyResult(HistoryBackfillBatchStatus.WaitingForIdle) with { ActiveLane = true };
        }
        var file = new FileInfo(path);
        var expected = await _repository.GetHistoryBackfillCheckpointAsync(path, token);
        var offset = expected?.ByteOffset ?? 0;
        var marker = await _repository.GetSourceContinuityMarkerAsync(ContinuityScope, path, token);
        var result = EmptyResult(HistoryBackfillBatchStatus.NoEligibleFiles) with { ActiveLane = true };
        string? identity = null;
        long? collectorOffset = null;
        HistoryBackfillBatchResult Stop(string reason)
        {
            _activeRoots.Remove(path);
            _activeDeclarations.Remove(path);
            lane.Record(file, new(file.Exists ? file.Length : expected?.FileLength ?? 0, offset, reason),
                marker: marker, identity: identity, collector: collectorOffset);
            return result with { CanContinue = lane.CanContinue };
        }
        try
        {
            if (!IsActivePath(path, options))
            {
                lane.Forget(path);
                return result;
            }
            if (!file.Exists) return Stop("source_unavailable");
            if (_activeRoots.TryGetValue(path, out var staged) && staged.Expected != expected)
                throw new HistoryCandidateChangedException();
            if (offset == 0 && SourceContinuityFingerprint.IsLegacyVersion1(
                    (await _repository.GetSourceContinuityMarkerAsync("collector", path, token))?.Fingerprint))
                return Stop("waiting");
            if (expected?.State == "invalidated" && !IsTargetedRootDeferred(expected)
                || offset > file.Length || offset > 0 && marker?.ByteOffset != offset
                || expected is not null && file.Length < expected.FileLength)
                throw new InvalidDataException("invalidated");
            await using var source = new ActivePrefixRead(HistoryReadPath(path),
                _repository.ActiveVerifiedPrefixes, ContinuityScope);
            if (!await _repository.ActiveIdentityMatchesAsync(ContinuityScope, path,
                    marker, source.Identity, token)) throw new InvalidDataException("invalidated");
            identity = source.Identity;
            if (lane.IsParked(path))
            {
                collectorOffset = (await _repository.GetCheckpointAsync(path, token))?.ByteOffset;
                if (lane.Unchanged(file, identity, marker, collectorOffset))
                    return result with { CanContinue = lane.CanContinue };
            }

            var limit = source.Length;
            ActiveChunk chunk;
            HistoryByteZeroRootCandidate? root = null;
            ForkPrefixMatcher? matcher = null;
            var isFork = false;
            if (offset == 0)
            {
                var assessment = await _repository.AssessHistoryByteZeroRootAsync(path, token, activePrefix: true);
                if (assessment.Candidate is not { } current || marker is { ByteOffset: > 0 })
                    return Stop(assessment.Reason is "ambiguous_root_session" or "duplicate_source_session"
                        or "not_parentless_root_scope" ? "fork_wait" : "collector_not_at_eof");
                collectorOffset = current.SealedLength;
                if (current.SealedLength > source.Length || !source.EndsWithLf(current.SealedLength))
                    return Stop("collector_not_at_eof");
                if (!_activeRoots.TryGetValue(path, out var stage))
                {
                    if (!IsWithinTargetedSourceByteBudget(current.SealedLength)) return Stop("root_budget");
                    stage = new(current, source.Identity, expected, new(NewCheckpoint(file, DateTimeOffset.UtcNow)));
                    _activeRoots.Add(path, stage);
                }
                root = stage.Candidate;
                if (stage.Identity != source.Identity
                    || current.SessionId != root.SessionId || current.SealedLength < root.SealedLength
                    || !source.EndsWithLf(root.SealedLength))
                    throw new InvalidDataException("invalidated");
                limit = root.SealedLength;
                chunk = stage.Chunk;
            }
            else
            {
                if (expected is null || !string.Equals(expected.SessionId, ExtractCanonicalSessionIdFromPath(path),
                    StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("invalidated");
                chunk = new(expected) { Boundary = marker };
                // A verified prior prefix already contains the declaration. Do not
                // scan an entire chunk again on every append to a known root.
                if (!_activeDeclarations.TryGetValue(path, out var declaration))
                {
                    declaration = await ReadForkDeclarationAsync(file, options, token);
                    if (declaration.Readable && !declaration.Ambiguous) _activeDeclarations[path] = declaration;
                }
                if (!declaration.Readable || declaration.Ambiguous) return Stop("fork_wait");
                if (declaration.ParentSessionId is not null)
                {
                    isFork = true;
                    var known = await _repository.GetHistoryBackfillCheckpointsAsync(token);
                    var parents = known.Values.Where(c => c.SessionId == declaration.ParentSessionId
                        && IsFixtureHistorySource(c.SourcePath) && IsPathWithinConfiguredRoots(c.SourcePath, options)
                        && !HasExistingReparsePoint(c.SourcePath, new[] { options.SessionsRoot }
                            .Concat(options.AdditionalSessionsRoots).ToArray())).Select(c => new FileInfo(c.SourcePath)).ToArray();
                    var canonical = new Dictionary<string, FileInfo[]>(StringComparer.OrdinalIgnoreCase);
                    if (parents.Length > 0) canonical.Add(declaration.ParentSessionId, parents);
                    var fork = await PrepareForkReplayAsync(file, options, canonical, known, token);
                    if (!fork.CanProcess) return Stop("fork_wait");
                    var prepared = await PrepareForkPrefixMatcherAsync(path, expected, fork.Context, token);
                    if (!prepared.CanProcess) return Stop("fork_wait");
                    matcher = prepared.Matcher;
                }
                chunk.HistoryStart = _sourceHistoryStartOrdinals.GetValueOrDefault(path);
            }

            var state = chunk.State;
            var discard = state.PendingReason is "oversized_line" or OversizedNonTokenLineReason;
            var read = await source.ReadAsync(state.ByteOffset, limit, options, chunk.Boundary,
                discard, state.PendingReason == OversizedNonTokenLineReason, token);
            var end = source.End;
            result = result with { BytesInspected = end - state.ByteOffset, FilesTouched = 1 };
            var progress = ActivePrefixRead.Progress(read, end, limit, source.CurrentLength);
            if (source.CurrentLength > limit && root is null && progress.Reason == "incomplete_tail")
                progress = progress with { Reason = "budget_paused" };
            if (read.NextOffset == state.ByteOffset)
            {
                if (root is not null) return Stop("collector_not_at_eof");
                await source.VerifyAsync(read.NextOffset, read.ContinuityFingerprint!, discard, token);
                collectorOffset ??= (await _repository.GetCheckpointAsync(path, token))?.ByteOffset;
                lane.Record(file, progress, marker: marker, identity: source.Identity, collector: collectorOffset);
                return result with { CanContinue = lane.CanContinue };
            }
            ParseActiveChunk(chunk, read, matcher, root, token);
            var now = DateTimeOffset.UtcNow;
            var boundary = new SourceContinuityMarker(ContinuityScope, path, read.NextOffset,
                read.ContinuityFingerprint!, now);
            chunk.Boundary = boundary;
            chunk.Lines += read.CompleteLines;
            chunk.State = chunk.State with
            {
                ByteOffset = read.NextOffset,
                PendingReason = read.IsDiscardingOversizedLine
                    ? read.IsDiscardingNonTokenOversizedLine ? OversizedNonTokenLineReason : "oversized_line"
                    : progress.Reason
            };
            if (root is not null)
            {
                if (read.NextOffset < limit)
                {
                    lane.Record(file, new(source.CurrentLength, offset, "budget_paused"));
                    return result with { CanContinue = true };
                }
                if (read.HasIncompleteTail || read.IsDiscardingOversizedLine || !source.EndsWithLf(limit)
                    || chunk.Last is null) return Stop("collector_not_at_eof");
                if (boundary.Fingerprint != root.CollectorContinuityFingerprint) return Stop("invalidated");
                if (source.CurrentLength > limit)
                    progress = new(source.CurrentLength, limit, "collector_pending");
            }

            file.Refresh();
            var checkpoint = chunk.State with
            {
                FileLength = progress.Length, LastWriteAt = file.LastWriteTimeUtc,
                State = progress.Complete ? "complete" : "paused",
                PendingReason = read.IsDiscardingOversizedLine ? chunk.State.PendingReason : progress.Reason,
                UpdatedAt = now, CompletedAt = progress.Complete ? now : null
            };
            var session = chunk.Last is null ? null : CreateHistorySessionUsage(
                path, checkpoint.SessionId, chunk.Last, checkpoint.NextTokenOrdinal.HasValue);
            var publication = await _repository.PublishActiveHistoryAsync(expected, marker, root,
                checkpoint, boundary, source, chunk.Samples, chunk.Fingerprints, chunk.Tiers,
                session, read.IsDiscardingOversizedLine, isFork, token);
            if (publication.Length > progress.Length)
                progress = progress with { Length = publication.Length, Complete = false,
                    Reason = root is null ? "budget_paused" : "collector_pending" };
            _activeRoots.Remove(path);
            if (root is not null)
            {
                _activeDeclarations[path] = new(true, false, null);
                _sourceHistoryStartOrdinals[path] = chunk.HistoryStart;
            }
            // Growth after freezing L0 is new work, not the previously observed tail.
            if (progress.Reason == "collector_pending" && progress.Length > source.Length)
                progress = progress with { Reason = "budget_paused" };
            if (progress.Reason == "incomplete_tail")
                collectorOffset = (await _repository.GetCheckpointAsync(path, token))?.ByteOffset;
            lane.Record(file, progress, chunk.Lines, boundary, source.Identity, collectorOffset);
            return result with
            {
                Status = progress.Complete && !lane.HasWork
                    ? HistoryBackfillBatchStatus.Complete : HistoryBackfillBatchStatus.Progress,
                FilesCompleted = progress.Complete ? 1 : 0,
                TokenEvents = checkpoint.TokenEvents - (expected?.TokenEvents ?? 0),
                ExactSamplesWritten = publication.Exact,
                ParseErrors = checkpoint.ParseErrors - (expected?.ParseErrors ?? 0),
                SkippedOversizedLines = checkpoint.SkippedOversizedLines - (expected?.SkippedOversizedLines ?? 0),
                CoveragePercent = lane.Snapshot(null).ScannedPercent ?? 0,
                CommittedCompleteLines = chunk.Lines,
                CanContinue = lane.CanContinue
            };
        }
        catch (HistoryCandidateChangedException) { return Stop("budget_paused"); }
        catch (InvalidDataException error)
        {
            if (error.Message is "conflict" or "fork_wait" or "root_budget") return Stop(error.Message);
            // Database codec failures are not evidence of an on-disk rewrite.
            if (error.Message != "invalidated") return Stop("conflict");
            await _repository.InvalidateActiveSourceAsync(ContinuityScope, path, offset, marker, token);
            return Stop("invalidated");
        }
        catch (Exception error) when (SourcePathStatusRegistry.IsRecoverableSourceException(error))
        {
            _sourcePathStatuses.RecordFailure(ContinuityScope, path, "active_prefix", error);
            return Stop("source_unavailable");
        }
        catch
        {
            _activeRoots.Remove(path);
            lane.Queue(path);
            throw;
        }
    }

    private void ParseActiveChunk(ActiveChunk chunk, JsonlReadResult read, ForkPrefixMatcher? matcher,
        HistoryByteZeroRootCandidate? root, CancellationToken token)
    {
        var state = chunk.State;
        var session = state.SessionId;
        var path = state.SourcePath;
        var previous = state.PreviousTotal;
        var trusted = state.SequenceTrusted && (matcher is null || state.TokenEvents > 0);
        long? ordinal = state.TokenOrdinalContract == CodexTokenEnvelopeClassifier.CurrentOrdinalContract
            ? state.NextTokenOrdinal ?? state.TokenEvents : null;
        long events = state.TokenEvents, exact = state.ExactSamples, errors = state.ParseErrors;
        var oversized = 0;
        void BreakChain()
        {
            if (root is not null) throw new InvalidDataException("conflict");
            matcher?.Invalidate();
            trusted = false;
            ordinal = null;
        }
        for (var i = 0; i < read.Lines.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            while (oversized < read.OversizedLineBoundaries.Count && read.OversizedLineBoundaries[oversized] == i)
            {
                BreakChain();
                oversized++;
            }
            var line = read.Lines[i];
            var kind = CodexTokenEnvelopeClassifier.Classify(line);
            var first = root is not null && chunk.Metadata is null;
            if (kind == CodexTokenEnvelopeClassification.NonToken)
            {
                if (first || line.Contains("\"session_meta\"", StringComparison.Ordinal))
                {
                    ParsedTelemetryEvent? metadata;
                    try { metadata = _parser.Parse(path, line, includeContent: false); }
                    catch (Exception error) when (error is JsonException or FormatException)
                    { throw new InvalidDataException("fork_wait", error); }
                    if (first && (metadata?.Kind != "session_meta" || metadata.SessionId != root!.SessionId
                            || session != root.SessionId)
                        || root is not null && metadata?.Kind == "session_meta" &&
                           (metadata.ForkAncestryAmbiguous || metadata.ForkedFromSessionId is not null
                            || metadata.SessionId != session || metadata.SessionKind != "root"))
                        throw new InvalidDataException("fork_wait");
                    if (first)
                    {
                        chunk.Metadata = metadata;
                        chunk.HistoryStart = CodexServiceTierRecord.ReadHistoryStartOrdinal(line);
                    }
                }
                if (CodexServiceTierRecord.IsCandidate(line)
                    && CodexServiceTierRecord.TryParseContext(line, out var at, out var tier, out var model, chunk.HistoryStart))
                    chunk.Tiers.Add(new(session, at, tier, chunk.Metadata is null || at >= chunk.Metadata.Timestamp ? model : null));
                continue;
            }
            if (first) throw new InvalidDataException("fork_wait");
            if (kind == CodexTokenEnvelopeClassification.Unclassifiable)
            {
                BreakChain();
                errors++;
                continue;
            }
            if (root is not null && !IsWithinTargetedTokenEventBudget(events + 1))
                throw new InvalidDataException("root_budget");
            events++;
            var index = ordinal++;
            ParsedTelemetryEvent? parsed;
            try { parsed = _parser.Parse(path, line, includeContent: false); }
            catch (Exception error) when (error is JsonException or FormatException) { parsed = null; }
            if (parsed?.Kind != "token_count" || parsed.TotalTokenUsage is not { } total || !IsValid(total))
            {
                if (root is not null) throw new InvalidDataException("conflict");
                matcher?.Invalidate();
                errors++;
                trusted = false;
                continue;
            }
            if (index is { } n)
            {
                var fp = new HistoryTokenFingerprint(path, n, total, parsed.LastTokenUsage, parsed.ContextWindow);
                chunk.Fingerprints.Add(fp);
                var classification = matcher?.Classify(fp) ?? ForkTokenClassification.Unique;
                if (classification != ForkTokenClassification.Unique)
                {
                    previous = total;
                    trusted = classification == ForkTokenClassification.Copied;
                    continue;
                }
            }
            else if (matcher is not null) continue;

            TokenUsage? delta = null;
            if (index.HasValue)
            {
                if (previous is null && index == 0 && (matcher is not null || CanonicalSessionIdentity.GetPageId(path) is not null))
                    delta = GetRecoverableLastUsage(parsed, total);
                else if (trusted && (previous is null || total.IsMonotonicFrom(previous)))
                    delta = total.DeltaFrom(previous ?? TokenUsage.Empty);
                else if (trusted)
                {
                    if (root is not null) throw new InvalidDataException("conflict");
                    delta = GetRecoverableLastUsage(parsed, total);
                    if (delta is null) errors++;
                }
            }
            long? ledger = index.HasValue ? CanonicalSessionIdentity.LedgerOrdinal(path, index.Value) : null;
            var sample = new TokenSample(parsed.EventKey, "codex", session, parsed.Timestamp,
                total, delta, delta is null, ledger.HasValue ? ProvenanceGrade.LocalExact : ProvenanceGrade.StaleOrUnknown)
            {
                LogicalEventKey = ledger.HasValue ? EventKeyFactory.CreateLogicalToken("codex", session, ledger.Value) : null,
                TokenOrdinal = ledger,
                SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(parsed.Timestamp, total,
                    parsed.LastTokenUsage, parsed.ContextWindow)
            };
            chunk.Samples.Add(new(sample, delta is null || !IsZero(delta), read.LineEndOffsets[i]));
            if (delta is not null) exact++;
            chunk.Last = parsed;
            previous = total;
            trusted = true;
        }
        if (oversized < read.OversizedLineBoundaries.Count
            || read.IsDiscardingOversizedLine && !read.IsDiscardingNonTokenOversizedLine) BreakChain();
        chunk.State = state with
        {
            TokenEvents = events, PreviousTotal = previous, SequenceTrusted = trusted, NextTokenOrdinal = ordinal,
            TokenOrdinalContract = ordinal.HasValue ? CodexTokenEnvelopeClassifier.CurrentOrdinalContract
                : CodexTokenEnvelopeClassifier.UntrustedOrdinalContract,
            ExactSamples = exact, ParseErrors = errors,
            SkippedOversizedLines = state.SkippedOversizedLines + read.SkippedOversizedLines
        };
    }
}
