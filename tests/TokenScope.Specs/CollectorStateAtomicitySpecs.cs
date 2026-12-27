using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Ingestion;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

public static class CollectorStateAtomicitySpecs
{
    public static async Task RunAllAsync()
    {
        await BoundedCheckpointBatchQueryAsync();
        await AtomicBatchRollbackRecoveryAndCasAsync();
        await LogicalTokenIndexIsRebuiltAndDuplicatesFailClosedAsync();
        await AnonymousFallbackSourcesNeverAddExactUsageAsync();
        await QuarantinedSemanticConflictDoesNotAdvanceDeltaAnchorAsync();
        await ConflictingCanonicalBaselineCannotPublishBoundaryOrSuffixAsync();
    }

    private static async Task BoundedCheckpointBatchQueryAsync()
    {
        var root = CreateRoot("tokenscope-checkpoint-batch");
        var databasePath = Path.Combine(root, "tokenscope.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var observedAt = DateTimeOffset.UtcNow;
            var requestedPath = Path.Combine(root, "MixedCaseSession.jsonl");
            var unrequestedPath = Path.Combine(root, "unrequested.jsonl");
            var requestedCheckpoint = Checkpoint(requestedPath, 17, observedAt);
            var unrequestedCheckpoint = Checkpoint(
                unrequestedPath,
                29,
                observedAt.AddSeconds(1));
            await repository.PublishCollectorStateAsync(
                requestedCheckpoint,
                Marker(requestedPath, 17, "requested", observedAt));
            await repository.PublishCollectorStateAsync(
                unrequestedCheckpoint,
                Marker(
                    unrequestedPath,
                    29,
                    "unrequested",
                    observedAt.AddSeconds(1)));

            var empty = await repository.GetCollectorCheckpointsAsync(
                Array.Empty<string>());
            Expect(empty.Count == 0, "An empty checkpoint batch returned rows.");

            var missingPath = Path.Combine(root, "missing.jsonl");
            var selected = await repository.GetCollectorCheckpointsAsync(
                [requestedPath, missingPath, requestedPath]);
            Expect(
                selected.Count == 1
                && selected.TryGetValue(requestedPath, out var selectedCheckpoint)
                && selectedCheckpoint == requestedCheckpoint,
                "The bounded checkpoint batch did not return exactly the requested row.");
            Expect(
                !selected.ContainsKey(unrequestedPath),
                "The bounded checkpoint batch leaked an unrequested row.");

            var differentCasePath = Path.Combine(root, "mixedcasesession.jsonl");
            var differentCase = await repository.GetCollectorCheckpointsAsync(
                [differentCasePath]);
            Expect(
                differentCase.Count == 0,
                "The bounded checkpoint batch changed source_path case semantics.");

            var rejected = false;
            try
            {
                await repository.GetCollectorCheckpointsAsync(
                    Enumerable.Range(0, 33)
                        .Select(index => Path.Combine(root, $"{index}.jsonl"))
                        .ToArray());
            }
            catch (ArgumentOutOfRangeException exception) when (
                exception.ParamName == "sourcePaths")
            {
                rejected = true;
            }

            Expect(rejected, "A checkpoint batch larger than 32 paths was not rejected.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task AtomicBatchRollbackRecoveryAndCasAsync()
    {
        var root = CreateRoot("tokenscope-collector-state");
        var databasePath = Path.Combine(root, "tokenscope.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var sourcePath = Path.Combine(root, "session.jsonl");
            const string sessionId = "42000000-0000-0000-0000-000000000001";
            var initialAt = DateTimeOffset.UtcNow.AddSeconds(-2);
            var initialCheckpoint = Checkpoint(sourcePath, 10, initialAt);
            var initialMarker = Marker(sourcePath, 10, "initial-fingerprint", initialAt);
            var initialSession = Session(sourcePath, sessionId, initialAt, 5);
            await repository.UpsertSessionAsync(initialSession);
            await repository.PublishCollectorStateAsync(
                initialCheckpoint,
                initialMarker);

            await ExecuteAsync(
                databasePath,
                """
                CREATE TRIGGER fail_collector_marker_publish
                BEFORE INSERT ON source_continuity_markers
                WHEN NEW.scope = 'collector'
                BEGIN
                    SELECT RAISE(ABORT, 'injected marker publish failure');
                END;
                """);

            var replacementAt = DateTimeOffset.UtcNow;
            var replacementCheckpoint = Checkpoint(sourcePath, 20, replacementAt);
            var replacementMarker = Marker(
                sourcePath,
                20,
                "replacement-fingerprint",
                replacementAt);
            var tokenSample = Token(sessionId, replacementAt, 15, 0);
            var quotaSample = Quota(sessionId, replacementAt, 0);
            var toolObservation = Tool(sessionId, replacementAt, 0);
            var messageObservation = Message(sessionId, replacementAt, 0);
            var replacementSession = Session(
                sourcePath,
                sessionId,
                replacementAt,
                15);
            var failed = false;
            try
            {
                await repository.CommitCollectorBatchAsync(
                    [tokenSample],
                    [quotaSample],
                    [toolObservation],
                    [messageObservation],
                    replacementSession,
                    initialCheckpoint,
                    initialMarker,
                    replacementCheckpoint,
                    replacementMarker);
            }
            catch (SqliteException)
            {
                failed = true;
            }

            Expect(failed, "The marker publish fault was not injected.");
            Expect(
                await repository.GetCheckpointAsync(sourcePath)
                    == initialCheckpoint,
                "A failed marker write left a newer checkpoint committed.");
            Expect(
                await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sourcePath)
                    == initialMarker,
                "A failed marker write changed the durable continuity marker.");
            Expect(
                await repository.CountAsync("token_samples") == 0
                && await repository.CountAsync("quota_samples") == 0
                && await repository.CountAsync("tool_events") == 0
                && await repository.CountAsync("messages") == 0,
                "A failed marker write exposed staged observations.");
            Expect(
                (await repository.GetSessionsAsync(10))
                    .Single(item => item.SessionId == sessionId)
                    .TotalUsage.ReportedTotalTokens == 5,
                "A failed marker write exposed the staged session projection.");

            await ExecuteAsync(
                databasePath,
                "DROP TRIGGER fail_collector_marker_publish;");
            await repository.CommitCollectorBatchAsync(
                [tokenSample],
                [quotaSample],
                [toolObservation],
                [messageObservation],
                replacementSession,
                initialCheckpoint,
                initialMarker,
                replacementCheckpoint,
                replacementMarker);
            Expect(
                await repository.GetCheckpointAsync(sourcePath)
                    == replacementCheckpoint,
                "The recovered atomic publish did not advance its checkpoint.");
            Expect(
                await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sourcePath)
                    == replacementMarker,
                "The recovered atomic publish did not advance its marker.");
            Expect(
                await repository.CountAsync("token_samples") == 1
                && await repository.CountAsync("quota_samples") == 1
                && await repository.CountAsync("tool_events") == 1
                && await repository.CountAsync("messages") == 1,
                "The recovered atomic publish did not commit every observation exactly once.");
            Expect(
                (await repository.GetSessionsAsync(10))
                    .Single(item => item.SessionId == sessionId)
                    .TotalUsage.ReportedTotalTokens == 15,
                "The recovered atomic publish did not commit its final session snapshot.");

            var staleCheckpoint = Checkpoint(
                sourcePath,
                30,
                replacementAt.AddSeconds(1));
            var staleMarker = Marker(
                sourcePath,
                30,
                "stale-writer-fingerprint",
                replacementAt.AddSeconds(1));
            var staleRejected = false;
            try
            {
                await repository.CommitCollectorBatchAsync(
                    [Token(sessionId, replacementAt.AddSeconds(1), 30, 1)],
                    [Quota(sessionId, replacementAt.AddSeconds(1), 1)],
                    [Tool(sessionId, replacementAt.AddSeconds(1), 1)],
                    [Message(sessionId, replacementAt.AddSeconds(1), 1)],
                    Session(
                        sourcePath,
                        sessionId,
                        replacementAt.AddSeconds(1),
                        30),
                    initialCheckpoint,
                    initialMarker,
                    staleCheckpoint,
                    staleMarker);
            }
            catch (InvalidOperationException)
            {
                staleRejected = true;
            }

            Expect(staleRejected, "A stale collector writer bypassed boundary CAS.");
            Expect(
                await repository.GetCheckpointAsync(sourcePath)
                    == replacementCheckpoint
                && await repository.CountAsync("token_samples") == 1
                && await repository.CountAsync("quota_samples") == 1
                && await repository.CountAsync("tool_events") == 1
                && await repository.CountAsync("messages") == 1,
                "A rejected stale writer changed durable observations or boundaries.");

            async Task<bool> TryConcurrentCommitAsync(
                long offset,
                long total,
                long ordinal)
            {
                var observedAt = replacementAt.AddSeconds(ordinal + 2);
                try
                {
                    await repository.CommitCollectorBatchAsync(
                        [Token(sessionId, observedAt, total, ordinal)],
                        [Quota(sessionId, observedAt, ordinal)],
                        [Tool(sessionId, observedAt, ordinal)],
                        [Message(sessionId, observedAt, ordinal)],
                        Session(sourcePath, sessionId, observedAt, total),
                        replacementCheckpoint,
                        replacementMarker,
                        Checkpoint(sourcePath, offset, observedAt),
                        Marker(
                            sourcePath,
                            offset,
                            $"concurrent-{ordinal}",
                            observedAt));
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }

            var concurrentResults = await Task.WhenAll(
                TryConcurrentCommitAsync(40, 40, 2),
                TryConcurrentCommitAsync(50, 50, 3));
            Expect(
                concurrentResults.Count(static succeeded => succeeded) == 1,
                "Two concurrent writers escaped one expected collector boundary.");
            var finalCheckpoint = await repository.GetCheckpointAsync(sourcePath);
            var finalMarker = await repository.GetSourceContinuityMarkerAsync(
                "collector",
                sourcePath);
            Expect(
                finalCheckpoint?.ByteOffset is 40 or 50
                && finalMarker?.ByteOffset == finalCheckpoint.ByteOffset,
                "The concurrent winner did not publish one coherent boundary.");
            Expect(
                await repository.CountAsync("token_samples") == 2
                && await repository.CountAsync("quota_samples") == 2
                && await repository.CountAsync("tool_events") == 2
                && await repository.CountAsync("messages") == 2,
                "The concurrent loser leaked staged observations.");
            Expect(
                (await repository.GetSessionsAsync(10))
                    .Single(item => item.SessionId == sessionId)
                    .TotalUsage.ReportedTotalTokens
                    == (finalCheckpoint!.ByteOffset == 40 ? 40 : 50),
                "The final session snapshot did not match the concurrent winner.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task LogicalTokenIndexIsRebuiltAndDuplicatesFailClosedAsync()
    {
        var root = CreateRoot("tokenscope-logical-index");
        var databasePath = Path.Combine(root, "tokenscope.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            await ExecuteAsync(
                databasePath,
                """
                DROP INDEX ux_token_samples_logical_event;
                CREATE INDEX ux_token_samples_logical_event
                    ON token_samples(provider, logical_event_key);
                """);

            await repository.InitializeAsync();
            var indexSql = await ScalarAsync<string>(
                databasePath,
                """
                SELECT sql
                FROM sqlite_master
                WHERE type = 'index'
                  AND name = 'ux_token_samples_logical_event';
                """);
            var indexColumns = await ReadStringsAsync(
                databasePath,
                """
                SELECT name
                FROM pragma_index_info('ux_token_samples_logical_event')
                ORDER BY seqno;
                """);
            Expect(
                indexSql is not null
                && indexSql.Contains("CREATE UNIQUE INDEX", StringComparison.OrdinalIgnoreCase)
                && indexSql.Contains(
                    "WHERE logical_event_key IS NOT NULL",
                    StringComparison.OrdinalIgnoreCase)
                && indexColumns.SequenceEqual(
                    ["quality_epoch", "provider", "logical_event_key"]),
                "Initialize preserved a malformed same-name logical token index.");

            await ExecuteAsync(
                databasePath,
                """
                DROP INDEX ux_token_samples_logical_event;
                INSERT INTO token_samples (
                    event_key, raw_event_key, logical_event_key, token_ordinal,
                    semantic_fingerprint, provider, session_id, observed_at,
                    input_tokens, cached_input_tokens, cache_write_input_tokens,
                    output_tokens, reasoning_output_tokens, total_tokens,
                    delta_input_tokens, delta_cached_input_tokens,
                    delta_cache_write_input_tokens, delta_output_tokens,
                    delta_reasoning_output_tokens, delta_total_tokens,
                    is_baseline, provenance, quality_epoch
                ) VALUES
                    (
                        'duplicate-row-1', 'raw-1', 'duplicate-logical', 0,
                        'same-semantic', 'codex', 'duplicate-session',
                        '2026-07-28T00:00:00.0000000Z',
                        1, 0, 0, 0, 0, 1,
                        NULL, NULL, NULL, NULL, NULL, NULL,
                        1, 'LocalExact', 1
                    ),
                    (
                        'duplicate-row-2', 'raw-2', 'duplicate-logical', 0,
                        'same-semantic', 'codex', 'duplicate-session',
                        '2026-07-28T00:00:01.0000000Z',
                        1, 0, 0, 0, 0, 1,
                        NULL, NULL, NULL, NULL, NULL, NULL,
                        1, 'LocalExact', 1
                    );
                """);
            var duplicateRejected = false;
            try
            {
                await repository.InitializeAsync();
            }
            catch (SqliteException)
            {
                duplicateRejected = true;
            }

            Expect(
                duplicateRejected,
                "Initialization silently accepted duplicate canonical logical token rows.");
            Expect(
                await ScalarAsync<long>(
                    databasePath,
                    "SELECT COUNT(*) FROM token_samples WHERE logical_event_key = 'duplicate-logical';")
                    == 2,
                "Failed initialization destructively rewrote duplicate evidence.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task AnonymousFallbackSourcesNeverAddExactUsageAsync()
    {
        var root = CreateRoot("tokenscope-anonymous-fallback");
        var databasePath = Path.Combine(root, "tokenscope.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var ingestor = new TelemetryIngestor(
                new CodexEventParser(),
                repository);
            var firstPath = Path.Combine(root, "anonymous-source.jsonl");
            var copiedPath = Path.Combine(root, "anonymous-copy.jsonl");
            var now = DateTimeOffset.UtcNow;
            var firstLine = TokenLine(now.AddSeconds(-1), 100);
            var secondLine = TokenLine(now, 150);

            foreach (var path in new[] { firstPath, copiedPath })
            {
                await ingestor.IngestCodexLineAsync(
                    path,
                    firstLine,
                    includeContent: false,
                    treatTokenAsBaseline: false,
                    coverage: "live_exact");
                await ingestor.IngestCodexLineAsync(
                    path,
                    secondLine,
                    includeContent: false,
                    treatTokenAsBaseline: false,
                    coverage: "live_exact");
            }

            Expect(
                (await repository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens) == 0,
                "A copied anonymous fallback source contributed additive exact usage.");
            Expect(
                await repository.CountAsync("token_samples") == 4,
                "Anonymous fallback observations were not retained as non-additive evidence.");
            Expect(
                await ScalarAsync<long>(
                    databasePath,
                    """
                    SELECT COUNT(*)
                    FROM token_samples
                    WHERE is_baseline = 1
                      AND provenance = 'StaleOrUnknown'
                      AND logical_event_key IS NULL;
                    """)
                    == 4,
                "Anonymous fallback token evidence was exposed as exact or canonical.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task QuarantinedSemanticConflictDoesNotAdvanceDeltaAnchorAsync()
    {
        var root = CreateRoot("tokenscope-conflict-anchor");
        var databasePath = Path.Combine(root, "tokenscope.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var winnerIngestor = new TelemetryIngestor(
                new CodexEventParser(),
                repository);
            var loserIngestor = new TelemetryIngestor(
                new CodexEventParser(),
                repository);
            const string sessionId =
                "42000000-0000-0000-0000-000000000099";
            var winnerSource = Path.Combine(
                root,
                "winner",
                $"rollout-2026-07-28T00-00-00-{sessionId}.jsonl");
            var loserSource = Path.Combine(
                root,
                "loser",
                $"rollout-2026-07-28T00-00-00-{sessionId}.jsonl");
            var now = DateTimeOffset.UtcNow;
            var meta = MetaLine(sessionId, now.AddSeconds(-3));
            var acceptedLine = TokenLine(now.AddSeconds(-2), 100);
            var conflictLine = TokenLine(now.AddSeconds(-1), 999);
            var suffixLine = TokenLine(now, 130, includeLastUsage: false);

            await SeedAnchorAsync(winnerIngestor, winnerSource);
            await SeedAnchorAsync(loserIngestor, loserSource);
            var winner = await winnerIngestor.IngestCodexLineAsync(
                winnerSource,
                acceptedLine,
                includeContent: false,
                treatTokenAsBaseline: true,
                coverage: "tail_snapshot",
                persistSessionObservation: false,
                tokenOrdinal: 0,
                deferTokenPersistence: true);
            var conflict = await loserIngestor.IngestCodexLineAsync(
                loserSource,
                conflictLine,
                includeContent: false,
                treatTokenAsBaseline: false,
                coverage: "live_exact",
                persistSessionObservation: false,
                tokenOrdinal: 0,
                deferTokenPersistence: true);
            var staleSuffix = await loserIngestor.IngestCodexLineAsync(
                loserSource,
                suffixLine,
                includeContent: false,
                treatTokenAsBaseline: false,
                coverage: "live_exact",
                persistSessionObservation: false,
                tokenOrdinal: 1,
                deferTokenPersistence: true);
            Expect(
                winner.PendingTokenSample is not null
                && conflict.PendingTokenSample is not null
                && staleSuffix.PendingTokenSample is
                {
                    IsBaseline: true,
                    Delta: null
                },
                "The deterministic race was not staged before either commit.");

            var winnerCommit = await repository.CommitCollectorBatchAsync(
                [winner.PendingTokenSample!],
                winner.PendingQuotaSamples,
                winnerIngestor.GetSessionSnapshot(winnerSource),
                expectedCheckpoint: null,
                expectedMarker: null,
                Checkpoint(winnerSource, 10, now),
                Marker(winnerSource, 10, "winner", now));
            var loserCommit = await repository.CommitCollectorBatchAsync(
                [conflict.PendingTokenSample!, staleSuffix.PendingTokenSample!],
                conflict.PendingQuotaSamples
                    .Concat(staleSuffix.PendingQuotaSamples)
                    .ToArray(),
                loserIngestor.GetSessionSnapshot(loserSource),
                expectedCheckpoint: null,
                expectedMarker: null,
                Checkpoint(loserSource, 20, now),
                Marker(loserSource, 20, "loser-stale", now));
            Expect(
                winnerCommit.Published
                && !loserCommit.Published
                && loserCommit.SemanticConflicts == 1
                && await repository.GetCheckpointAsync(loserSource) is null,
                "The transaction published a loser whose preflight became stale.");

            loserIngestor.ResetSourceState(loserSource);
            await SeedAnchorAsync(loserIngestor, loserSource);
            var knownConflict = await loserIngestor.IngestCodexLineAsync(
                loserSource,
                conflictLine,
                includeContent: false,
                treatTokenAsBaseline: false,
                coverage: "live_exact",
                persistSessionObservation: false,
                tokenOrdinal: 0,
                deferTokenPersistence: true);
            var correctedSuffix = await loserIngestor.IngestCodexLineAsync(
                loserSource,
                suffixLine,
                includeContent: false,
                treatTokenAsBaseline: false,
                coverage: "live_exact",
                persistSessionObservation: false,
                tokenOrdinal: 1,
                deferTokenPersistence: true);
            Expect(
                knownConflict.PendingTokenSample is null
                && correctedSuffix.PendingTokenSample is
                {
                    IsBaseline: false,
                    Delta.ReportedTotalTokens: 30
                },
                "Retry did not rebuild the suffix from the durable accepted anchor.");
            var retryCommit = await repository.CommitCollectorBatchAsync(
                [correctedSuffix.PendingTokenSample!],
                correctedSuffix.PendingQuotaSamples,
                loserIngestor.GetSessionSnapshot(loserSource),
                expectedCheckpoint: null,
                expectedMarker: null,
                Checkpoint(loserSource, 20, now),
                Marker(loserSource, 20, "loser-corrected", now));
            Expect(
                retryCommit.Published,
                "The conflict-aware retry did not terminate successfully.");

            Expect(
                (await repository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens) == 30,
                "A quarantined same-ordinal conflict replaced the accepted delta anchor.");
            Expect(
                await ScalarAsync<long>(
                    databasePath,
                    """
                    SELECT COALESCE(SUM(occurrences), 0)
                    FROM logical_token_conflicts
                    WHERE quality_epoch = 1
                      AND provider = 'codex';
                    """)
                    == 1,
                "The deterministic race did not preserve exactly one conflict diagnostic.");

            async Task SeedAnchorAsync(
                TelemetryIngestor ingestor,
                string sourcePath)
            {
                await ingestor.IngestCodexLineAsync(
                    sourcePath,
                    meta,
                    includeContent: false,
                    treatTokenAsBaseline: true,
                    coverage: "tail_snapshot",
                    persistTokenObservations: false,
                    persistSessionObservation: false);
                await ingestor.IngestCodexLineAsync(
                    sourcePath,
                    acceptedLine,
                    includeContent: false,
                    treatTokenAsBaseline: true,
                    coverage: "tail_snapshot",
                    persistTokenObservations: false,
                    persistSessionObservation: false,
                    tokenOrdinal: 0);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task ConflictingCanonicalBaselineCannotPublishBoundaryOrSuffixAsync()
    {
        var root = CreateRoot("tokenscope-conflicting-baseline");
        var databasePath = Path.Combine(root, "tokenscope.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var winnerIngestor = new TelemetryIngestor(
                new CodexEventParser(),
                repository);
            var loserIngestor = new TelemetryIngestor(
                new CodexEventParser(),
                repository);
            const string sessionId =
                "42000000-0000-0000-0000-000000000100";
            var winnerSource = Path.Combine(
                root,
                "winner",
                $"rollout-2026-07-28T00-00-00-{sessionId}.jsonl");
            var loserSource = Path.Combine(
                root,
                "loser",
                $"rollout-2026-07-28T00-00-00-{sessionId}.jsonl");
            var now = DateTimeOffset.UtcNow;
            var meta = MetaLine(sessionId, now.AddSeconds(-3));

            foreach (var (ingestor, source) in new[]
                     {
                         (winnerIngestor, winnerSource),
                         (loserIngestor, loserSource)
                     })
            {
                await ingestor.IngestCodexLineAsync(
                    source,
                    meta,
                    includeContent: false,
                    treatTokenAsBaseline: true,
                    coverage: "tail_snapshot",
                    persistTokenObservations: false,
                    persistSessionObservation: false);
            }

            var winner = await winnerIngestor.IngestCodexLineAsync(
                winnerSource,
                TokenLine(now.AddSeconds(-2), 100),
                includeContent: false,
                treatTokenAsBaseline: true,
                coverage: "tail_snapshot",
                persistSessionObservation: false,
                tokenOrdinal: 0,
                deferTokenPersistence: true);
            var loserBaseline = await loserIngestor.IngestCodexLineAsync(
                loserSource,
                TokenLine(now.AddSeconds(-1), 999),
                includeContent: false,
                treatTokenAsBaseline: true,
                coverage: "tail_snapshot",
                persistSessionObservation: false,
                tokenOrdinal: 0,
                deferTokenPersistence: true);
            var loserSuffix = await loserIngestor.IngestCodexLineAsync(
                loserSource,
                TokenLine(now, 1030),
                includeContent: false,
                treatTokenAsBaseline: false,
                coverage: "live_exact",
                persistSessionObservation: false,
                tokenOrdinal: 1,
                deferTokenPersistence: true);
            Expect(
                winner.PendingTokenSample is { IsBaseline: true }
                && loserBaseline.PendingTokenSample is { IsBaseline: true }
                && loserSuffix.PendingTokenSample is
                {
                    IsBaseline: false,
                    Delta.ReportedTotalTokens: 31
                },
                "The canonical baseline conflict race was not staged deterministically.");

            var winnerCommit = await repository.CommitCollectorBatchAsync(
                [winner.PendingTokenSample!],
                winner.PendingQuotaSamples,
                winnerIngestor.GetSessionSnapshot(winnerSource),
                expectedCheckpoint: null,
                expectedMarker: null,
                Checkpoint(winnerSource, 10, now),
                Marker(winnerSource, 10, "winner-baseline", now));
            var loserCommit = await repository.CommitCollectorBatchAsync(
                [loserBaseline.PendingTokenSample!, loserSuffix.PendingTokenSample!],
                loserBaseline.PendingQuotaSamples
                    .Concat(loserSuffix.PendingQuotaSamples)
                    .ToArray(),
                loserIngestor.GetSessionSnapshot(loserSource),
                expectedCheckpoint: null,
                expectedMarker: null,
                Checkpoint(loserSource, 20, now),
                Marker(loserSource, 20, "loser-baseline", now));

            Expect(
                winnerCommit.Published
                && !loserCommit.Published
                && loserCommit.SemanticConflicts == 1
                && await repository.GetCheckpointAsync(loserSource) is null,
                "A conflicting canonical baseline published the loser boundary.");
            Expect(
                (await repository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens) == 0,
                "A suffix derived from a conflicting baseline was published as exact usage.");
            Expect(
                await ScalarAsync<long>(
                    databasePath,
                    """
                    SELECT total_tokens
                    FROM sessions
                    WHERE quality_epoch = 1
                      AND provider = 'codex'
                      AND session_id = '42000000-0000-0000-0000-000000000100';
                    """)
                    == 100,
                "A conflicting canonical baseline polluted the shared session projection.");
            Expect(
                string.Equals(
                    await ScalarAsync<string>(
                        databasePath,
                        """
                        SELECT source_path
                        FROM sessions
                        WHERE quality_epoch = 1
                          AND provider = 'codex'
                          AND session_id = '42000000-0000-0000-0000-000000000100';
                        """),
                    winnerSource,
                    StringComparison.OrdinalIgnoreCase),
                "A conflicting canonical baseline replaced the accepted session source.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static CollectorCheckpoint Checkpoint(
        string sourcePath,
        long offset,
        DateTimeOffset timestamp)
    {
        return new CollectorCheckpoint(
            sourcePath,
            offset,
            offset,
            timestamp,
            null,
            timestamp)
        {
            NextTokenOrdinal = offset / 10,
            TokenOrdinalContract = "token-envelope-v1"
        };
    }

    private static SourceContinuityMarker Marker(
        string sourcePath,
        long offset,
        string fingerprint,
        DateTimeOffset timestamp)
    {
        return new SourceContinuityMarker(
            "collector",
            sourcePath,
            offset,
            fingerprint,
            timestamp);
    }

    private static SessionSnapshot Session(
        string sourcePath,
        string sessionId,
        DateTimeOffset timestamp,
        long total)
    {
        var usage = new TokenUsage(total, 0, 0, 0, 0, total);
        return new SessionSnapshot
        {
            Provider = "codex",
            SessionId = sessionId,
            SourcePath = sourcePath,
            LastEventAt = timestamp,
            TotalUsage = usage,
            LastUsage = usage,
            Coverage = "live_exact",
            Provenance = ProvenanceGrade.LocalExact
        };
    }

    private static TokenSample Token(
        string sessionId,
        DateTimeOffset timestamp,
        long total,
        long ordinal)
    {
        var usage = new TokenUsage(total, 0, 0, 0, 0, total);
        var logicalEventKey = EventKeyFactory.CreateLogicalToken(
            "codex",
            sessionId,
            ordinal);
        return new TokenSample(
            $"raw-event-{ordinal}",
            "codex",
            sessionId,
            timestamp,
            usage,
            ordinal == 0 ? null : new TokenUsage(1, 0, 0, 0, 0, 1),
            ordinal == 0,
            ProvenanceGrade.LocalExact)
        {
            LogicalEventKey = logicalEventKey,
            TokenOrdinal = ordinal,
            SemanticFingerprint =
                EventKeyFactory.CreateTokenSemanticFingerprint(
                    timestamp,
                    usage,
                    usage,
                    1000)
        };
    }

    private static QuotaSampleWrite Quota(
        string sessionId,
        DateTimeOffset timestamp,
        long ordinal)
    {
        return new QuotaSampleWrite(
            $"quota-event-{ordinal}",
            "codex",
            sessionId,
            timestamp,
            new QuotaWindow(
                "primary",
                10 + ordinal,
                300,
                timestamp.AddMinutes(300),
                "pro",
                ProvenanceGrade.LocalExact));
    }

    private static ToolObservation Tool(
        string sessionId,
        DateTimeOffset timestamp,
        long ordinal)
    {
        return new ToolObservation(
            $"tool-event-{ordinal}",
            "codex",
            sessionId,
            timestamp,
            "exec_command",
            "functions",
            $"call-{ordinal}",
            10,
            @"C:\workspace");
    }

    private static MessageObservation Message(
        string sessionId,
        DateTimeOffset timestamp,
        long ordinal)
    {
        return new MessageObservation(
            $"message-event-{ordinal}",
            "codex",
            sessionId,
            timestamp,
            "assistant",
            $"message-{ordinal}",
            @"C:\workspace");
    }

    private static string TokenLine(
        DateTimeOffset timestamp,
        long total,
        bool includeLastUsage = true)
    {
        var usage = new
        {
            input_tokens = total,
            cached_input_tokens = 0,
            cache_write_input_tokens = 0,
            output_tokens = 0,
            reasoning_output_tokens = 0,
            total_tokens = total
        };
        var info = new Dictionary<string, object?>
        {
            ["total_token_usage"] = usage,
            ["model_context_window"] = 1000
        };
        if (includeLastUsage)
        {
            info["last_token_usage"] = usage;
        }
        return JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "event_msg",
                payload = new
                {
                    type = "token_count",
                    info,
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

    private static string MetaLine(
        string sessionId,
        DateTimeOffset timestamp)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "session_meta",
                payload = new
                {
                    id = sessionId,
                    cwd = @"C:\workspace",
                    cli_version = "1.2.3"
                }
            });
    }

    private static string CreateRoot(string prefix)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static async Task ExecuteAsync(string databasePath, string sql)
    {
        await using var connection =
            new SqliteConnection($"Data Source={databasePath};Mode=ReadWrite");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T?> ScalarAsync<T>(
        string databasePath,
        string sql)
    {
        await using var connection =
            new SqliteConnection($"Data Source={databasePath};Mode=ReadWrite");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull
            ? default
            : (T)Convert.ChangeType(value, typeof(T));
    }

    private static async Task<IReadOnlyList<string>> ReadStringsAsync(
        string databasePath,
        string sql)
    {
        await using var connection =
            new SqliteConnection($"Data Source={databasePath};Mode=ReadWrite");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
