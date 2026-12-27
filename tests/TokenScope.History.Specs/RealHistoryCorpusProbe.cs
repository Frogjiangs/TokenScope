using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Contracts;
using TokenScope.Core.History;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class RealHistoryCorpusProbe
{
    public static async Task<int> RunAsync(string[] arguments)
    {
        try
        {
            var options = ProbeOptions.Parse(arguments);
            EnsureDisjoint(options.DataDirectory, options.SessionsRoot);
            EnsureDisjoint(options.DataDirectory, options.ArchiveRoot);
            Directory.CreateDirectory(options.DataDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(options.EvidencePath)!);

            var databasePath = Path.Combine(
                options.DataDirectory,
                "tokenscope-history-probe.db");
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var backfill = new CodexHistoryBackfill(
                new CodexEventParser(),
                repository);
            var historyOptions = new HistoryBackfillOptions
            {
                SessionsRoot = options.SessionsRoot,
                AdditionalSessionsRoots = [options.ArchiveRoot],
                Enabled = true,
                OnlyWhenIdle = false,
                MaxFilesPerBatch = options.MaxFilesPerBatch,
                MaxBytesPerBatch = options.MaxMiBPerBatch * 1024 * 1024,
                ReadChunkBytes = options.ChunkMiB * 1024 * 1024,
                MaxLineBytes = 16 * 1024 * 1024,
                DelayBetweenChunksMilliseconds = 0,
                MinimumFileAge =
                    TimeSpan.FromSeconds(options.MinimumFileAgeSeconds)
            }.Normalize();

            var activeBefore = CaptureInventory(options.SessionsRoot);
            var archiveBefore = CaptureInventory(options.ArchiveRoot);
            var stopwatch = Stopwatch.StartNew();
            var batches = 0;
            long bytesInspected = 0;
            long tokenEvents = 0;
            long exactSamplesWritten = 0;
            long parseErrors = 0;
            long skippedOversizedLines = 0;
            var consecutiveZeroWorkProgress = 0;
            HistoryBackfillBatchResult? last = null;

            while (stopwatch.Elapsed < options.Timeout)
            {
                last = await backfill.RunBatchAsync(
                    historyOptions,
                    isSystemIdle: true);
                batches++;
                bytesInspected += last.BytesInspected;
                tokenEvents += last.TokenEvents;
                exactSamplesWritten += last.ExactSamplesWritten;
                parseErrors += last.ParseErrors;
                skippedOversizedLines += last.SkippedOversizedLines;
                consecutiveZeroWorkProgress =
                    last.Status == HistoryBackfillBatchStatus.Progress
                    && last.BytesInspected == 0
                    && last.FilesTouched == 0
                        ? consecutiveZeroWorkProgress + 1
                        : 0;

                if (batches == 1
                    || batches % 10 == 0
                    || last.Status is HistoryBackfillBatchStatus.Complete
                        or HistoryBackfillBatchStatus.NoEligibleFiles)
                {
                    Console.WriteLine(
                        JsonSerializer.Serialize(
                            new
                            {
                                eventName = "history_probe_progress",
                                batches,
                                last.Status,
                                last.CoveragePercent,
                                last.FilesTouched,
                                last.FilesCompleted,
                                last.NextSourcePath,
                                bytesInspected,
                                tokenEvents,
                                exactSamplesWritten,
                                parseErrors,
                                skippedOversizedLines,
                                elapsedSeconds = Math.Round(
                                    stopwatch.Elapsed.TotalSeconds,
                                    3)
                            }));
                }

                if (last.Status == HistoryBackfillBatchStatus.Complete)
                {
                    break;
                }

                if (last.Status == HistoryBackfillBatchStatus.NoEligibleFiles)
                {
                    break;
                }

                if (consecutiveZeroWorkProgress >= 3)
                {
                    var pendingAudit = await ReadPendingSourceAuditAsync(
                        databasePath,
                        last.NextSourcePath);
                    throw new InvalidOperationException(
                        "History replay made no work across three pending batches; "
                        + $"pending audit: {JsonSerializer.Serialize(pendingAudit)}.");
                }
            }

            if (last?.Status is not (
                    HistoryBackfillBatchStatus.Complete
                    or HistoryBackfillBatchStatus.NoEligibleFiles))
            {
                throw new TimeoutException(
                    $"History replay did not complete within {options.Timeout}.");
            }

            var stableCutoffUtc = DateTime.UtcNow
                .Subtract(TimeSpan.FromSeconds(options.MinimumFileAgeSeconds));
            var activeBeforeSecondPass = CaptureStableInventory(
                options.SessionsRoot,
                stableCutoffUtc);
            var archiveBeforeSecondPass = CaptureStableInventory(
                options.ArchiveRoot,
                stableCutoffUtc);
            var beforeSecondPass = await ReadAuditAsync(databasePath);
            var secondPass = await backfill.RunBatchAsync(
                historyOptions,
                isSystemIdle: true);
            var afterSecondPass = await ReadAuditAsync(databasePath);
            var activeAfter = CaptureInventory(options.SessionsRoot);
            var archiveAfter = CaptureInventory(options.ArchiveRoot);
            var activeStableAfter = FilterStableInventory(
                activeAfter,
                stableCutoffUtc);
            var archiveStableAfter = FilterStableInventory(
                archiveAfter,
                stableCutoffUtc);
            var archiveDrift = CompareInventory(archiveBefore, archiveAfter);
            var activeDrift = CompareInventory(activeBefore, activeAfter);
            var activeSecondPassDrift =
                CompareInventory(activeBeforeSecondPass, activeStableAfter);
            var archiveSecondPassDrift =
                CompareInventory(archiveBeforeSecondPass, archiveStableAfter);
            var checkpoints =
                await repository.GetHistoryBackfillCheckpointsAsync();
            var stableInventory = activeStableAfter.Values
                .Concat(archiveStableAfter.Values)
                .ToDictionary(
                    static item => item.Path,
                    StringComparer.OrdinalIgnoreCase);
            var incompleteCheckpointCount = stableInventory.Values.LongCount(
                item =>
                    !checkpoints.TryGetValue(item.Path, out var checkpoint)
                    || checkpoint.State != "complete"
                    || checkpoint.ByteOffset != item.Length
                    || checkpoint.FileLength != item.Length
                    || checkpoint.NextTokenOrdinal is null
                    || !string.Equals(
                        checkpoint.TokenOrdinalContract,
                        CodexSemanticContract.TokenOrdinalContractId,
                        StringComparison.Ordinal));
            var idempotent =
                secondPass.Status is (
                    HistoryBackfillBatchStatus.Complete
                    or HistoryBackfillBatchStatus.NoEligibleFiles)
                && secondPass.BytesInspected == 0
                && secondPass.FilesTouched == 0
                && secondPass.FilesCompleted == 0
                && activeSecondPassDrift == new InventoryDrift(0, 0, 0)
                && archiveSecondPassDrift == new InventoryDrift(0, 0, 0)
                && beforeSecondPass == afterSecondPass;
            var auditUnchanged = beforeSecondPass == afterSecondPass;
            var passed =
                stableInventory.Count > 0
                && archiveDrift.Changed == 0
                && archiveDrift.Removed == 0
                && incompleteCheckpointCount == 0
                && afterSecondPass.CurrentSessions > 0
                && afterSecondPass.CurrentTokenSamples > 0
                && afterSecondPass.CanonicalExactSamples > 0
                && afterSecondPass.LogicalDuplicateGroups == 0
                && afterSecondPass.OrdinalDuplicateGroups == 0
                && afterSecondPass.LogicalConflictCount == 0
                && afterSecondPass.InvalidCanonicalExactCount == 0
                && afterSecondPass.SourceIdentityDuplicateGroups == 0
                && idempotent;
            var result = new
            {
                schema = "tokenscope.real-history-probe/v2",
                passed,
                verifiedAccountingContract = new
                {
                    CodexSemanticContract.ContractId,
                    CodexSemanticContract.TokenAccountingContractId,
                    CodexSemanticContract.TokenOrdinalContractId,
                    historyReplayContractVersion =
                        CodexSemanticContract.HistoryReplayContractVersion,
                    CodexSemanticContract.SessionIdentityContractId,
                    CodexSemanticContract.ProjectIdentityContractId
                },
                source = new
                {
                    activeFiles = activeAfter.Count,
                    activeBytes = activeAfter.Values.Sum(static item => item.Length),
                    archivedFiles = archiveAfter.Count,
                    archivedBytes = archiveAfter.Values.Sum(static item => item.Length),
                    activeDrift,
                    archiveDrift,
                    activeSecondPassDrift,
                    archiveSecondPassDrift,
                    stableCutoffUtc,
                    stableFiles = stableInventory.Count,
                    stableBytes =
                        stableInventory.Values.Sum(static item => item.Length),
                    deferredHotFiles =
                        activeAfter.Count + archiveAfter.Count - stableInventory.Count,
                    deferredHotBytes =
                        activeAfter.Values.Concat(archiveAfter.Values)
                            .Where(item => !stableInventory.ContainsKey(item.Path))
                            .Sum(static item => item.Length)
                },
                replay = new
                {
                    batches,
                    elapsedSeconds = Math.Round(stopwatch.Elapsed.TotalSeconds, 3),
                    bytesInspected,
                    tokenEvents,
                    exactSamplesWritten,
                    parseErrors,
                    skippedOversizedLines,
                    minimumFileAgeSeconds = options.MinimumFileAgeSeconds,
                    finalStatus = last.Status.ToString(),
                    secondPassStatus = secondPass.Status.ToString(),
                    secondPassBytesInspected = secondPass.BytesInspected,
                    secondPassFilesTouched = secondPass.FilesTouched,
                    secondPassFilesCompleted = secondPass.FilesCompleted,
                    secondPassTokenEvents = secondPass.TokenEvents,
                    secondPassExactSamplesWritten =
                        secondPass.ExactSamplesWritten,
                    auditUnchanged,
                    idempotent,
                    incompleteCheckpointCount
                },
                database = afterSecondPass
            };
            await WriteAtomicAsync(options.EvidencePath, result);
            Console.WriteLine(JsonSerializer.Serialize(result));
            return passed ? 0 : 2;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                JsonSerializer.Serialize(
                    new
                    {
                        eventName = "history_probe_failed",
                        exception = exception.GetType().Name,
                        exception.Message
                    }));
            return 1;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private static async Task<DatabaseAudit> ReadAuditAsync(string databasePath)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
        await connection.OpenAsync();
        var exactEligibility =
            TokenAccountingContract.BuildCanonicalExactEligibilitySql("t");
        var commandText =
            $"""
            SELECT
                (SELECT COUNT(*) FROM sessions
                  WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}),
                (SELECT COUNT(*) FROM token_samples
                  WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}),
                (SELECT COUNT(*) FROM token_samples AS t
                  WHERE t.quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
                    AND {exactEligibility}),
                (SELECT COUNT(*) FROM token_samples
                  WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
                    AND is_baseline = 1),
                (SELECT COUNT(*) FROM logical_token_conflicts
                  WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}),
                (SELECT COUNT(*) FROM (
                    SELECT logical_event_key
                    FROM token_samples
                    WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
                      AND logical_event_key IS NOT NULL
                    GROUP BY logical_event_key
                    HAVING COUNT(*) > 1
                )),
                (SELECT COUNT(*) FROM (
                    SELECT provider, session_id, token_ordinal
                    FROM token_samples
                    WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
                      AND token_ordinal IS NOT NULL
                    GROUP BY provider, session_id, token_ordinal
                    HAVING COUNT(*) > 1
                )),
                (SELECT COUNT(*) FROM token_samples AS t
                  WHERE t.quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
                    AND t.is_baseline = 0
                    AND NOT ({exactEligibility})),
                (SELECT COUNT(*) FROM (
                    SELECT semantic_fingerprint
                    FROM token_samples
                    WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
                      AND semantic_fingerprint IS NOT NULL
                    GROUP BY semantic_fingerprint
                    HAVING COUNT(DISTINCT provider || ':' || session_id) > 1
                )),
                (SELECT COUNT(*) FROM (
                    SELECT LOWER(source_path)
                    FROM sessions
                    WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
                    GROUP BY LOWER(source_path)
                    HAVING COUNT(*) > 1
                )),
                (SELECT COUNT(*) FROM history_backfill_issues
                  WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
                    AND replay_contract_version =
                        {TokenAccountingContract.HistoryReplayVersion}),
                (SELECT COUNT(*) FROM history_backfill_files
                  WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
                    AND replay_contract_version =
                        {TokenAccountingContract.HistoryReplayVersion}),
                (SELECT MIN(started_at) FROM sessions
                  WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}),
                (SELECT MAX(last_event_at) FROM sessions
                  WHERE quality_epoch = {TelemetryRepository.CurrentQualityEpoch}),
                (SELECT MIN(observed_at) FROM token_samples AS t
                  WHERE t.quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
                    AND {exactEligibility}),
                (SELECT MAX(observed_at) FROM token_samples AS t
                  WHERE t.quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
                    AND {exactEligibility}),
                (SELECT COALESCE(SUM(delta_total_tokens), 0)
                   FROM token_samples AS t
                  WHERE t.quality_epoch = {TelemetryRepository.CurrentQualityEpoch}
                    AND {exactEligibility});
            """;
        await using var command = connection.CreateCommand();
        command.CommandText = commandText;
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new DatabaseAudit(
            CurrentSessions: reader.GetInt64(0),
            CurrentTokenSamples: reader.GetInt64(1),
            CanonicalExactSamples: reader.GetInt64(2),
            BaselineSamples: reader.GetInt64(3),
            LogicalConflictCount: reader.GetInt64(4),
            LogicalDuplicateGroups: reader.GetInt64(5),
            OrdinalDuplicateGroups: reader.GetInt64(6),
            InvalidCanonicalExactCount: reader.GetInt64(7),
            CrossSessionSemanticDuplicateGroups: reader.GetInt64(8),
            SourceIdentityDuplicateGroups: reader.GetInt64(9),
            HistoryIssueCount: reader.GetInt64(10),
            HistoryCheckpointCount: reader.GetInt64(11),
            EarliestSessionAt: reader.IsDBNull(12) ? null : reader.GetString(12),
            LatestSessionAt: reader.IsDBNull(13) ? null : reader.GetString(13),
            EarliestExactTokenAt: reader.IsDBNull(14) ? null : reader.GetString(14),
            LatestExactTokenAt: reader.IsDBNull(15) ? null : reader.GetString(15),
            CanonicalExactTotalTokens: reader.GetInt64(16));
    }

    private static async Task<PendingSourceAudit> ReadPendingSourceAuditAsync(
        string databasePath,
        string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return new PendingSourceAudit(
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null);
        }

        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                f.state,
                f.byte_offset,
                f.file_length,
                f.token_events,
                f.exact_samples,
                f.next_token_ordinal,
                f.token_ordinal_contract,
                f.pending_reason,
                (
                    SELECT i.kind
                    FROM history_backfill_issues AS i
                    WHERE i.source_path = f.source_path
                    ORDER BY i.observed_at DESC
                    LIMIT 1
                )
            FROM history_backfill_files AS f
            WHERE f.source_path = $source_path
            ORDER BY f.replay_contract_version DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$source_path", sourcePath);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            return new PendingSourceAudit(
                sourcePath,
                null,
                null,
                null,
                null,
                null,
                null,
                null,
                null);
        }

        return new PendingSourceAudit(
            sourcePath,
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetInt64(3),
            reader.IsDBNull(4) ? null : reader.GetInt64(4),
            reader.IsDBNull(5) ? null : reader.GetInt64(5),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8));
    }

    private static Dictionary<string, SourceFileState> CaptureInventory(string root)
    {
        var inventory = new Dictionary<string, SourceFileState>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(
                     root,
                     "*.jsonl",
                     SearchOption.AllDirectories))
        {
            try
            {
                var file = new FileInfo(path);
                file.Refresh();
                var item = new SourceFileState(
                    Path.GetFullPath(path),
                    file.Length,
                    file.LastWriteTimeUtc.Ticks);
                inventory[item.Path] = item;
            }
            catch (Exception exception) when (
                SourcePathStatusRegistry.IsRecoverableSourceException(exception))
            {
                // A live rollout can be archived between enumeration and metadata
                // capture. The paired root scan or the next replay pass observes it.
            }
        }

        return inventory;
    }

    private static Dictionary<string, SourceFileState> CaptureStableInventory(
        string root,
        DateTime cutoffUtc)
    {
        return FilterStableInventory(CaptureInventory(root), cutoffUtc);
    }

    private static Dictionary<string, SourceFileState> FilterStableInventory(
        IReadOnlyDictionary<string, SourceFileState> inventory,
        DateTime cutoffUtc)
    {
        return inventory.Values
            .Where(item => item.LastWriteTimeUtcTicks <= cutoffUtc.Ticks)
            .ToDictionary(
                static item => item.Path,
                StringComparer.OrdinalIgnoreCase);
    }

    private static InventoryDrift CompareInventory(
        IReadOnlyDictionary<string, SourceFileState> before,
        IReadOnlyDictionary<string, SourceFileState> after)
    {
        var added = after.Keys.Count(path => !before.ContainsKey(path));
        var removed = before.Keys.Count(path => !after.ContainsKey(path));
        var changed = before.Count(
            pair =>
                after.TryGetValue(pair.Key, out var current)
                && current != pair.Value);
        return new InventoryDrift(added, removed, changed);
    }

    private static void EnsureDisjoint(string candidate, string source)
    {
        var candidateFull = Path.GetFullPath(candidate)
            .TrimEnd(Path.DirectorySeparatorChar);
        var sourceFull = Path.GetFullPath(source)
            .TrimEnd(Path.DirectorySeparatorChar);
        var comparison = StringComparison.OrdinalIgnoreCase;
        if (string.Equals(candidateFull, sourceFull, comparison)
            || candidateFull.StartsWith(
                sourceFull + Path.DirectorySeparatorChar,
                comparison)
            || sourceFull.StartsWith(
                candidateFull + Path.DirectorySeparatorChar,
                comparison))
        {
            throw new ArgumentException(
                "Probe data and Codex source roots must be disjoint.");
        }
    }

    private static async Task WriteAtomicAsync(string path, object value)
    {
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(
            temporary,
            JsonSerializer.Serialize(
                value,
                new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, path, overwrite: true);
    }

    private sealed record ProbeOptions(
        string SessionsRoot,
        string ArchiveRoot,
        string DataDirectory,
        string EvidencePath,
        int MaxFilesPerBatch,
        int MaxMiBPerBatch,
        int ChunkMiB,
        int MinimumFileAgeSeconds,
        TimeSpan Timeout)
    {
        public static ProbeOptions Parse(IReadOnlyList<string> arguments)
        {
            var values = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < arguments.Count; index += 2)
            {
                if (index + 1 >= arguments.Count
                    || !arguments[index].StartsWith("--", StringComparison.Ordinal)
                    || !values.TryAdd(arguments[index][2..], arguments[index + 1]))
                {
                    throw new ArgumentException(
                        "Real history probe arguments must be unique name/value pairs.");
                }
            }

            return new ProbeOptions(
                RequirePath(values, "sessions-root"),
                RequirePath(values, "archive-root"),
                RequirePath(values, "data-dir"),
                RequirePath(values, "evidence"),
                ParseInt(values, "max-files", 256, 1, 256),
                ParseInt(values, "max-mib", 1024, 1, 1024),
                ParseInt(values, "chunk-mib", 64, 1, 64),
                ParseInt(values, "min-age-seconds", 120, 0, 3600),
                TimeSpan.FromSeconds(
                    ParseInt(values, "timeout-seconds", 18000, 60, 21600)));
        }

        private static string RequirePath(
            IReadOnlyDictionary<string, string> values,
            string name)
        {
            if (!values.TryGetValue(name, out var value)
                || string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException($"--{name} is required.");
            }

            return Path.GetFullPath(value);
        }

        private static int ParseInt(
            IReadOnlyDictionary<string, string> values,
            string name,
            int fallback,
            int minimum,
            int maximum)
        {
            return values.TryGetValue(name, out var raw)
                   && int.TryParse(raw, out var value)
                ? Math.Clamp(value, minimum, maximum)
                : fallback;
        }
    }

    private sealed record SourceFileState(
        string Path,
        long Length,
        long LastWriteTimeUtcTicks);

    private sealed record InventoryDrift(int Added, int Removed, int Changed);

    private sealed record DatabaseAudit(
        long CurrentSessions,
        long CurrentTokenSamples,
        long CanonicalExactSamples,
        long BaselineSamples,
        long LogicalConflictCount,
        long LogicalDuplicateGroups,
        long OrdinalDuplicateGroups,
        long InvalidCanonicalExactCount,
        long CrossSessionSemanticDuplicateGroups,
        long SourceIdentityDuplicateGroups,
        long HistoryIssueCount,
        long HistoryCheckpointCount,
        string? EarliestSessionAt,
        string? LatestSessionAt,
        string? EarliestExactTokenAt,
        string? LatestExactTokenAt,
        long CanonicalExactTotalTokens);

    private sealed record PendingSourceAudit(
        string? SourcePath,
        string? State,
        long? ByteOffset,
        long? FileLength,
        long? TokenEvents,
        long? ExactSamples,
        long? NextTokenOrdinal,
        string? PendingReason,
        string? LatestIssueKind);
}
