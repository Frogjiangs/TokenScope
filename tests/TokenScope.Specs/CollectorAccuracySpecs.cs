using TokenScope.Core.Collectors;
using TokenScope.Core.Contracts;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

public static class CollectorAccuracySpecs
{
    public static Task ReadySessionCanPassBusyRootAsync() =>
        CheckBusyRootAsync(replacedByFork: false);

    public static Task ReplacedRootWaitsForParentAsync() =>
        CheckBusyRootAsync(replacedByFork: true);

    public static Task ReadyIncompleteSessionPassesBusyRootAsync() =>
        CheckBusyRootAsync(replacedByFork: false, partial: true);

    public static async Task PendingFlushStopsWithCollectorAsync()
    {
        var fixture = CreateFixture();
        try
        {
            var repo = await CreateRepositoryAsync(fixture.DatabasePath);
            var collector = new CodexCollector(
                new CodexCollectorOptions { SessionsRoot = fixture.SessionsRoot, EnableFileSystemWatcher = false },
                new TelemetryIngestor(new CodexEventParser(), repo), repo);
            // A change can be queued before the worker starts. Disposal must
            // also release a foreground caller waiting on that unclaimed path.
            QueueCollectorChange(collector, fixture.SessionPath("49000000-0000-0000-0000-000000000003"));
            var flush = collector.FlushPendingChangesAsync();
            await collector.DisposeAsync();
            await ExpectStoppedAsync(flush);
            await ExpectStoppedAsync(collector.FlushPendingChangesAsync());
        }
        finally
        {
            Cleanup(fixture.Root);
        }

        static async Task ExpectStoppedAsync(Task flush)
        {
            try
            {
                await flush.WaitAsync(TimeSpan.FromSeconds(2));
                throw new InvalidOperationException("An uncommitted path appeared to be flushed on shutdown.");
            }
            catch (OperationCanceledException) { }
        }
    }

    private static async Task CheckBusyRootAsync(bool replacedByFork, bool partial = false)
    {
        var fixture = CreateFixture();
        try
        {
            var repo = await CreateRepositoryAsync(fixture.DatabasePath);
            var at = DateTimeOffset.UtcNow.AddMinutes(-1);
            const string firstId = "49000000-0000-0000-0000-000000000001";
            const string secondId = "49000000-0000-0000-0000-000000000002";
            var busy = fixture.SessionPath(firstId);
            var quiet = fixture.SessionPath(secondId);
            foreach (var (path, id) in new[] { (busy, firstId), (quiet, secondId) })
            {
                await File.WriteAllTextAsync(path, MetaLine(id, at) + "\n"
                    + TokenLine(at.AddSeconds(1), 100) + "\n");
            }

            var next = TokenLine(at.AddSeconds(5), 130, 20) + "\n";
            if (partial) await File.AppendAllTextAsync(quiet, next[..20]);

            // Feed the same queue as the watcher, without depending on OS event order.
            var firstRead = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var armed = false;
            await using var collector = new CodexCollector(
                new CodexCollectorOptions
                {
                    SessionsRoot = fixture.SessionsRoot,
                    EnableFileSystemWatcher = false,
                    ChangeDebounceMilliseconds = 200,
                    MaximumChangeDebounceMilliseconds = 1500,
                    AfterReadBeforeContinuityProofAsync = (path, _, _, _) =>
                    {
                        if (Volatile.Read(ref armed)) firstRead.TrySetResult(path);
                        return Task.CompletedTask;
                    }
                },
                new TelemetryIngestor(new CodexEventParser(), repo), repo);
            await collector.StartAsync();
            await collector.ColdIndexCompletion;
            Expect(await repo.CountAsync("token_samples") == 2, "Missing initial session anchors.");
            await File.AppendAllTextAsync(busy, TokenLine(at.AddSeconds(2), 110, 10) + "\n");
            if (replacedByFork)
            {
                // Reusing a known filename does not prove the same lineage.
                await File.WriteAllTextAsync(quiet, ForkMetaLine(secondId, firstId, at.AddSeconds(3)) + "\n"
                    + TokenLine(at.AddSeconds(4), 110) + "\n");
            }
            if (partial)
                Expect((await repo.GetCheckpointAsync(quiet))?.PendingReason == "incomplete_tail",
                    "The initial tail was not pending.");
            await File.AppendAllTextAsync(quiet, partial ? next[20..] : next);
            Volatile.Write(ref armed, true);
            QueueCollectorChange(collector, busy);
            QueueCollectorChange(collector, quiet);
            for (var i = 0; i < 50 && !firstRead.Task.IsCompleted; i++)
            {
                await Task.WhenAny(firstRead.Task, Task.Delay(40));
                if (!firstRead.Task.IsCompleted) QueueCollectorChange(collector, busy);
            }
            var leading = await firstRead.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Expect(leading == (replacedByFork ? busy : quiet), replacedByFork
                ? "A replaced session became a fork and ran before its pending parent."
                : "The continuously changing root blocked a ready, independent session.");
            await collector.FlushPendingChangesAsync().WaitAsync(TimeSpan.FromSeconds(3));
            if (replacedByFork)
            {
                Expect((await repo.GetCheckpointAsync(quiet))?.ByteOffset == new FileInfo(quiet).Length,
                    "The deferred replacement did not finish its conservative rebase.");
                return;
            }
            Expect(await repo.CountAsync("token_samples") == 4, "Lost or duplicated a live append.");
            foreach (var path in new[] { busy, quiet })
            {
                var checkpoint = await repo.GetCheckpointAsync(path);
                Expect(checkpoint is { PendingReason: null, NextTokenOrdinal: 2 }
                    && checkpoint.ByteOffset == new FileInfo(path).Length,
                    "Foreground flush missed the deferred root or the in-flight session.");
            }
        }
        finally
        {
            Cleanup(fixture.Root);
        }
    }

    public static async Task HistorySkipsCoveredSessionWritesAsync()
    {
        var fixture = CreateFixture();
        var repo = new TelemetryRepository(fixture.DatabasePath);
        try
        {
            await repo.InitializeAsync();
            var at = DateTimeOffset.UtcNow;
            const string id = "41000000-0000-0000-0000-000000000192";
            var path = fixture.SessionPath(id);
            var total = new TokenUsage(100, 5, 0, 20, 0, 120);
            var tail = new SessionSnapshot
            {
                Provider = "codex", SessionId = id, SourcePath = path,
                TotalUsage = total, LastUsage = total, LastEventAt = at, ContextWindow = 10000
            };
            var checkpoint = new HistoryBackfillCheckpoint(path, 1, 1, at, "complete",
                null, id, total, true, 1, 1, 0, 0, at, at);
            Task Replay(SessionSnapshot session) =>
                repo.PublishHistoryChunkAsync([], [], session, checkpoint, null);

            await repo.UpsertSessionAsync(tail with
            {
                SessionKind = "subagent", ParentSessionId = "parent", Coverage = "live_exact",
                ProjectName = "test", Model = "existing"
            });
            await InstallSessionWriteAuditAsync(fixture.DatabasePath);
            await Replay(tail);
            await Replay(tail with { LastEventAt = at.AddMilliseconds(-1), LastUsage = null });
            Expect(await CountSessionWritesAsync(fixture.DatabasePath) == 0,
                "A covered token replay rewrote a live child session.");
            Expect((await repo.GetHistoryBackfillCheckpointAsync(path))?.ByteOffset == 1,
                "Skipping a session write also skipped its checkpoint.");

            // Changes to an equal-time breakdown, last usage, attribution and
            // source must still be merged even if the reported total is unchanged.
            var split = new TokenUsage(90, 5, 0, 30, 0, 120);
            var newer = tail with { TotalUsage = split };
            await Replay(newer);
            await Replay(newer with { LastUsage = split });
            await Replay(newer with { LastUsage = split, ContextWindow = 20000 });
            await Replay(newer with { Model = "changed", SourcePath = path + ".moved" });
            await Replay(tail with { LastEventAt = at.AddSeconds(1) });
            await Replay(tail with { TotalUsage = new TokenUsage(190, 0, 0, 10, 0, 200) });
            Expect(await CountSessionWritesAsync(fixture.DatabasePath) == 6,
                "A history replay suppressed a changed field.");
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={fixture.DatabasePath}");
            await connection.OpenAsync();
            using var check = connection.CreateCommand();
            check.CommandText = """
                SELECT count(*) FROM sessions WHERE total_tokens=200 AND input_tokens=190
                  AND model='changed' AND session_kind='subagent' AND parent_session_id='parent'
                  AND coverage='live_exact' AND project_name='test'
                """;
            Expect(Convert.ToInt64(await check.ExecuteScalarAsync()) == 1,
                "History lost a token advance or replaced live attribution.");

            var next = tail with { LastEventAt = at.AddMinutes(1), Coverage = "live_exact",
                TotalUsage = new TokenUsage(190, 0, 0, 10, 0, 200) };
            await repo.UpsertSessionAsync(next);
            var later = next with { LastEventAt = next.LastEventAt.AddSeconds(1), Coverage = "tail_snapshot" };
            await Replay(later);
            check.CommandText = "SELECT last_event_at FROM sessions;";
            Expect((string?)await check.ExecuteScalarAsync() == later.LastEventAt.UtcDateTime.ToString("O"),
                "A later timestamp alone must advance an otherwise unchanged session.");

            await repo.UpsertSessionAsync(later with { SessionKind = "fork_ambiguous", ParentSessionId = "parent" });
            await Replay(later with { Coverage = "live_exact" });
            check.CommandText = "SELECT count(*) FROM sessions WHERE session_kind='root' AND parent_session_id IS NULL;";
            Expect(Convert.ToInt64(await check.ExecuteScalarAsync()) == 1,
                "An authoritative root must clear a previously ambiguous parent.");
        }
        finally
        {
            Cleanup(fixture.Root);
        }
    }

    public static async Task LiveTailRejectsPostReadGenerationChangeAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "41000000-0000-0000-0000-000000000091";
        var sessionPath = fixture.SessionPath(sessionId);
        var timestamp = DateTimeOffset.Parse("2026-07-28T04:00:00Z");
        var oldLine = TokenLine(timestamp, 120);
        var newLine = TokenLine(timestamp, 130);
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, timestamp.AddMinutes(-2))
            + "\n"
            + TokenLine(timestamp.AddMinutes(-1), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var armed = false;
        var hookCalls = 0;
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            pathRetryBaseMilliseconds: 30_000,
            watcherReconciliationCooldownMilliseconds: 30_000,
            afterReadBeforeContinuityProofAsync: async (
                path,
                startOffset,
                endOffset,
                cancellationToken) =>
            {
                if (!armed
                    || startOffset == 0
                    || !string.Equals(
                        Path.GetFullPath(path),
                        Path.GetFullPath(sessionPath),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                armed = false;
                hookCalls++;
                await RewriteSameLengthAndRestoreWriteTimeAsync(
                    sessionPath,
                    oldLine,
                    newLine,
                    cancellationToken);
                Expect(
                    endOffset == new FileInfo(sessionPath).Length,
                    "The live generation hook did not run at the read publish boundary.");
            });
        try
        {
            await collector.StartAsync();
            var checkpointBefore =
                await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "The live generation fixture did not create its baseline checkpoint.");
            var markerBefore =
                await repository.GetSourceContinuityMarkerAsync("collector", sessionPath)
                ?? throw new InvalidOperationException(
                    "The live generation fixture did not create its baseline marker.");
            var sessionsBefore = await repository.GetSessionsAsync(10);
            var tokenRowsBefore = await repository.CountAsync("token_samples");
            var quotaRowsBefore = await repository.CountAsync("quota_samples");

            await File.AppendAllTextAsync(sessionPath, oldLine + "\n");
            armed = true;
            await collector.ReconcileAsync();

            Expect(hookCalls == 1, "The live post-read generation hook was not invoked.");
            Expect(
                await repository.GetCheckpointAsync(sessionPath) == checkpointBefore
                && await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sessionPath) == markerBefore
                && await repository.CountAsync("token_samples") == tokenRowsBefore
                && await repository.CountAsync("quota_samples") == quotaRowsBefore
                && (await repository.GetSessionsAsync(10)).SequenceEqual(sessionsBefore),
                "The rejected live generation published token, quota, session, checkpoint, or marker state.");

            await collector.ReconcileAsync();
            await collector.ReconcileAsync();
            var oracle = await ReadLogicalTokenOracleAsync(
                fixture.DatabasePath,
                sessionId);
            var session = (await repository.GetSessionsAsync(10))
                .Single(item => item.SessionId == sessionId);
            var acceptedCheckpoint =
                await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "The replacement live generation did not publish a checkpoint.");
            var acceptedMarker =
                await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sessionPath)
                ?? throw new InvalidOperationException(
                    "The replacement live generation did not publish a marker.");
            Expect(
                oracle.Rows == 2
                && oracle.DistinctLogicalKeys == 2
                && oracle.Baselines == 1
                && oracle.ExactRows == 1
                && oracle.ExactDeltaTokens == 30
                && session.TotalUsage.ReportedTotalTokens == 130
                && acceptedCheckpoint.ByteOffset == new FileInfo(sessionPath).Length,
                $"The replacement live generation was not accepted exactly once: {oracle}.");
            var verification = await SourceContinuityFingerprint.VerifyAsync(
                sessionPath,
                acceptedMarker.ByteOffset,
                acceptedMarker.Fingerprint,
                verifyAllBlocks: true);
            Expect(
                verification.IsMatch,
                "The accepted live marker does not describe the replacement generation.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task SnapshotRejectsPostReadGenerationChangeAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "41000000-0000-0000-0000-000000000092";
        var sessionPath = fixture.SessionPath(sessionId);
        var timestamp = DateTimeOffset.Parse("2026-07-28T04:30:00Z");
        var oldLine = TokenLine(timestamp, 120);
        var newLine = TokenLine(timestamp, 130);
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, timestamp.AddMinutes(-2))
            + "\n"
            + TokenLine(timestamp.AddMinutes(-1), 100)
            + "\n"
            + oldLine
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var armed = true;
        var hookCalls = 0;
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            pathRetryBaseMilliseconds: 30_000,
            watcherReconciliationCooldownMilliseconds: 30_000,
            afterReadBeforeContinuityProofAsync: async (
                path,
                startOffset,
                endOffset,
                cancellationToken) =>
            {
                if (!armed
                    || startOffset != 0
                    || !string.Equals(
                        Path.GetFullPath(path),
                        Path.GetFullPath(sessionPath),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                armed = false;
                hookCalls++;
                await RewriteSameLengthAndRestoreWriteTimeAsync(
                    sessionPath,
                    oldLine,
                    newLine,
                    cancellationToken);
                Expect(
                    endOffset == new FileInfo(sessionPath).Length,
                    "The snapshot generation hook did not run at the scan publish boundary.");
            });
        try
        {
            await collector.StartAsync();
            Expect(hookCalls == 1, "The snapshot post-read generation hook was not invoked.");
            Expect(
                await repository.GetCheckpointAsync(sessionPath) is null
                && await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sessionPath) is null
                && await repository.CountAsync("token_samples") == 0
                && await repository.CountAsync("quota_samples") == 0
                && (await repository.GetSessionsAsync(10)).Count == 0,
                "The rejected snapshot generation published token, quota, session, checkpoint, or marker state.");

            await collector.ReconcileAsync();
            await collector.ReconcileAsync();
            var oracle = await ReadLogicalTokenOracleAsync(
                fixture.DatabasePath,
                sessionId);
            var session = (await repository.GetSessionsAsync(10))
                .Single(item => item.SessionId == sessionId);
            var acceptedCheckpoint =
                await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "The replacement snapshot generation did not publish a checkpoint.");
            var acceptedMarker =
                await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sessionPath)
                ?? throw new InvalidOperationException(
                    "The replacement snapshot generation did not publish a marker.");
            Expect(
                oracle.Rows == 2
                && oracle.DistinctLogicalKeys == 2
                && oracle.Baselines == 2
                && oracle.ExactRows == 0
                && session.TotalUsage.ReportedTotalTokens == 130
                && acceptedCheckpoint.ByteOffset == new FileInfo(sessionPath).Length,
                $"The replacement snapshot generation was not accepted exactly once: {oracle}.");
            var verification = await SourceContinuityFingerprint.VerifyAsync(
                sessionPath,
                acceptedMarker.ByteOffset,
                acceptedMarker.Fingerprint,
                verifyAllBlocks: true);
            Expect(
                verification.IsMatch,
                "The accepted snapshot marker does not describe the replacement generation.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task RelocatedSourceRemainsExactlyOnceAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "41000000-0000-0000-0000-000000000001";
        var originalPath = fixture.SessionPath(sessionId);
        var timestamp = DateTimeOffset.Parse("2026-07-28T02:00:00Z");
        await File.WriteAllTextAsync(
            originalPath,
            MetaLine(sessionId, timestamp.AddSeconds(-2))
            + "\n"
            + TokenLine(timestamp.AddSeconds(-1), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 16);
        try
        {
            await collector.StartAsync();
            await File.AppendAllTextAsync(
                originalPath,
                TokenLine(timestamp, 120) + "\n");
            await collector.ReconcileAsync();
            await collector.ReconcileAsync();
            await AssertExactlyOnceAsync("original append");

            var copiedDirectory = Path.Combine(
                fixture.SessionsRoot,
                "copied");
            Directory.CreateDirectory(copiedDirectory);
            var copiedPath = Path.Combine(
                copiedDirectory,
                Path.GetFileName(originalPath));
            File.Copy(originalPath, copiedPath);
            await collector.ReconcileAsync();
            await collector.ReconcileAsync();
            await AssertExactlyOnceAsync("byte-identical copy");

            File.Delete(copiedPath);
            var movedDirectory = Path.Combine(
                fixture.SessionsRoot,
                "moved");
            Directory.CreateDirectory(movedDirectory);
            var movedPath = Path.Combine(
                movedDirectory,
                Path.GetFileName(originalPath));
            File.Move(originalPath, movedPath);
            await collector.ReconcileAsync();
            await collector.ReconcileAsync();
            await AssertExactlyOnceAsync("rename/move");
            await collector.StopAsync();

            var restarted = CreateCollector(
                fixture.SessionsRoot,
                repository,
                enableWatcher: false,
                warmSessionLimit: 16);
            try
            {
                await restarted.StartAsync();
                await restarted.ReconcileAsync();
                await restarted.ReconcileAsync();
                await AssertExactlyOnceAsync("restart/rescan");
                var checkpoint = await repository.GetCheckpointAsync(movedPath);
                Expect(
                    checkpoint?.NextTokenOrdinal == 2
                    && checkpoint.TokenOrdinalContract
                        == "token-envelope-v1",
                    "The relocated source did not retain a trusted token ordinal boundary.");
            }
            finally
            {
                await restarted.StopAsync();
            }
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }

        async Task AssertExactlyOnceAsync(string stage)
        {
            var oracle = await ReadLogicalTokenOracleAsync(
                fixture.DatabasePath,
                sessionId);
            Expect(
                oracle.Rows == 2
                && oracle.DistinctLogicalKeys == 2
                && oracle.Baselines == 1
                && oracle.ExactRows == 1
                && oracle.ExactDeltaTokens == 20,
                $"{stage} changed the logical token ledger: {oracle}.");
        }
    }

    public static async Task IdenticalTokenRecordsAtDifferentOrdinalsRemainDistinctAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "41000000-0000-0000-0000-000000000002";
        var sessionPath = fixture.SessionPath(sessionId);
        var timestamp = DateTimeOffset.Parse("2026-07-28T03:00:00Z");
        var repeated = TokenLine(timestamp, 100);
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, timestamp.AddSeconds(-1))
            + "\n"
            + repeated
            + "\n"
            + repeated
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await collector.StartAsync();
            await collector.ReconcileAsync();
            var oracle = await ReadLogicalTokenOracleAsync(
                fixture.DatabasePath,
                sessionId);
            var checkpoint = await repository.GetCheckpointAsync(sessionPath);
            Expect(
                oracle.Rows == 2
                && oracle.DistinctLogicalKeys == 2
                && oracle.Baselines == 2
                && oracle.ExactRows == 0
                && oracle.MinimumOrdinal == 0
                && oracle.MaximumOrdinal == 1,
                $"Identical legal records were merged across ordinals: {oracle}.");
            Expect(
                checkpoint?.NextTokenOrdinal == 2
                && checkpoint.TokenOrdinalContract == "token-envelope-v1",
                "The repeated-record fixture did not publish ordinal 2 at EOF.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }

        await TokenEnvelopeOrdinalClassificationFailsClosedAsync();
    }

    private static async Task TokenEnvelopeOrdinalClassificationFailsClosedAsync()
    {
        await IrrelevantTokenCountStringDoesNotAdvanceOrdinalAsync();
        await QuotaOnlyTokenCountDoesNotAdvanceOrdinalAsync();
        await MalformedJsonInvalidatesOrdinalContractAsync();
        await SchemaDriftTokenConsumesOrdinalAndRebasesAsync();
    }

    private static async Task IrrelevantTokenCountStringDoesNotAdvanceOrdinalAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "41000000-0000-0000-0000-000000000012";
        var sessionPath = fixture.SessionPath(sessionId);
        var timestamp = DateTimeOffset.Parse("2026-07-28T03:10:00Z");
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, timestamp.AddSeconds(-2))
            + "\n"
            + MessageLine(timestamp.AddSeconds(-1), "token_count")
            + "\n"
            + TokenLine(timestamp, 100)
            + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var oracle = await ReadLogicalTokenOracleAsync(
                fixture.DatabasePath,
                sessionId);
            var checkpoint = await repository.GetCheckpointAsync(sessionPath);
            Expect(
                oracle.Rows == 1
                && oracle.MinimumOrdinal == 0
                && oracle.MaximumOrdinal == 0
                && checkpoint?.NextTokenOrdinal == 1
                && checkpoint.TokenOrdinalContract == "token-envelope-v1",
                "A non-token JSON string advanced the canonical token ordinal.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    private static async Task QuotaOnlyTokenCountDoesNotAdvanceOrdinalAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "41000000-0000-0000-0000-000000000015";
        var sessionPath = fixture.SessionPath(sessionId);
        var timestamp = DateTimeOffset.Parse("2026-07-28T03:20:00Z");
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, timestamp.AddSeconds(-3))
            + "\n"
            + QuotaOnlyTokenLine(timestamp.AddSeconds(-2))
            + "\n"
            + TokenLine(timestamp.AddSeconds(-1), 100)
            + "\n"
            + TokenLine(timestamp, 120)
            + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var oracle = await ReadLogicalTokenOracleAsync(
                fixture.DatabasePath,
                sessionId);
            var checkpoint = await repository.GetCheckpointAsync(sessionPath);
            var quota = (await repository.GetQuotaWindowsAsync())
                .Single(static item => item.WindowName == "primary");
            var compatibility = (await repository.GetDiagnosticsAsync())
                .Single(static item => item.SourceId == "codex-schema-compatibility");
            Expect(
                oracle.Rows == 2
                && oracle.MinimumOrdinal == 0
                && oracle.MaximumOrdinal == 1
                && checkpoint?.NextTokenOrdinal == 2
                && checkpoint.TokenOrdinalContract == "token-envelope-v1"
                && await repository.CountAsync("quota_samples") == 3
                && quota.UsedPercent == 10
                && compatibility.State == "healthy"
                && compatibility.ParseErrors == 0,
                "An info=null quota-only envelope advanced the token ordinal, lost quota, or degraded compatibility.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    private static async Task MalformedJsonInvalidatesOrdinalContractAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "41000000-0000-0000-0000-000000000013";
        var sessionPath = fixture.SessionPath(sessionId);
        var timestamp = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, timestamp.AddSeconds(-3))
            + "\n"
            + TokenLine(timestamp.AddSeconds(-2), 100)
            + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var appendedToken = TokenLine(timestamp, 120);
            await File.AppendAllTextAsync(
                sessionPath,
                "{not-json}\n" + appendedToken + "\n");
            await collector.ReconcileAsync();

            var checkpoint = await repository.GetCheckpointAsync(sessionPath);
            var classification = await ReadTokenClassificationAsync(
                fixture.DatabasePath,
                EventKeyFactory.Create(sessionPath, appendedToken));
            Expect(
                checkpoint?.NextTokenOrdinal is null
                && checkpoint?.TokenOrdinalContract == "untrusted"
                && classification.IsBaseline
                && classification.DeltaTotalTokens is null
                && (await repository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens) == 0,
                "Malformed JSON did not invalidate later exact token ordinals.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    private static async Task SchemaDriftTokenConsumesOrdinalAndRebasesAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "41000000-0000-0000-0000-000000000014";
        var sessionPath = fixture.SessionPath(sessionId);
        var timestamp = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, timestamp.AddSeconds(-4))
            + "\n"
            + TokenLine(timestamp.AddSeconds(-3), 100)
            + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await collector.StartAsync();
            await File.AppendAllTextAsync(
                sessionPath,
                SchemaDriftTokenEnvelopeLine(timestamp.AddSeconds(-2))
                + "\n");
            await collector.ReconcileAsync();

            var firstValid = TokenLine(timestamp.AddSeconds(-1), 120);
            var secondValid = TokenLine(timestamp, 130);
            await File.AppendAllTextAsync(
                sessionPath,
                firstValid
                + "\n"
                + secondValid
                + "\n");
            await collector.ReconcileAsync();

            var firstClassification = await ReadTokenClassificationAsync(
                fixture.DatabasePath,
                EventKeyFactory.Create(sessionPath, firstValid));
            var secondClassification = await ReadTokenClassificationAsync(
                fixture.DatabasePath,
                EventKeyFactory.Create(sessionPath, secondValid));
            var oracle = await ReadLogicalTokenOracleAsync(
                fixture.DatabasePath,
                sessionId);
            var checkpoint = await repository.GetCheckpointAsync(sessionPath);
            Expect(
                firstClassification.IsBaseline
                && firstClassification.DeltaTotalTokens is null
                && !secondClassification.IsBaseline
                && secondClassification.DeltaTotalTokens == 10
                && oracle.Rows == 3
                && oracle.MinimumOrdinal == 0
                && oracle.MaximumOrdinal == 3
                && checkpoint?.NextTokenOrdinal == 4
                && checkpoint.TokenOrdinalContract == "token-envelope-v1",
                "A schema-drift token envelope did not consume its ordinal and rebase the next valid token.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task CreatedAfterStartUsesObservationBoundaryAsync()
    {
        var fixture = CreateFixture();
        var sessionPath = fixture.SessionPath("00000000-0000-0000-0000-000000000101");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: true);
        try
        {
            await collector.StartAsync();
            await using (File.Create(sessionPath))
            {
            }

            await WaitUntilAsync(
                async () => await repository.GetCheckpointAsync(sessionPath) is not null,
                TimeSpan.FromSeconds(5));

            var now = DateTimeOffset.UtcNow;
            await File.AppendAllTextAsync(
                sessionPath,
                MetaLine("00000000-0000-0000-0000-000000000101", now.AddSeconds(-3))
                + "\n"
                + TokenLine(now.AddSeconds(-2), 100)
                + "\n"
                + TokenLine(now.AddSeconds(-1), 120)
                + "\n");

            await WaitUntilAsync(
                async () => await repository.CountAsync("token_samples") == 2,
                TimeSpan.FromSeconds(5));
            var history = await repository.GetHistoryAsync(24);
            Expect(
                history.Sum(static item => item.TotalTokens) == 20,
                "Bytes completed after the Created observation were all treated as snapshot baselines.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task PreObservedBytesRemainBaselineAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000102";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-3))
            + "\n"
            + TokenLine(now.AddMinutes(-2), 100)
            + "\n"
            + TokenLine(now.AddMinutes(-1), 120)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static item => item.TotalTokens) == 0,
                "Token events already complete before observation must remain baselines.");

            await File.AppendAllTextAsync(sessionPath, TokenLine(now, 130) + "\n");
            await collector.ReconcileAsync();
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static item => item.TotalTokens) == 10,
                "The first post-observation cumulative increment was not recorded exactly.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task ReconciliationRecoversMissedWatcherChangeAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000103";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-2))
            + "\n"
            + TokenLine(now.AddMinutes(-1), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            await File.AppendAllTextAsync(sessionPath, TokenLine(now, 108) + "\n");
            await Task.Delay(100);
            Expect(
                await repository.CountAsync("token_samples") == 1,
                "Watcher-disabled fixture unexpectedly tailed without reconciliation.");

            await collector.ReconcileAsync();
            Expect(
                await repository.CountAsync("token_samples") == 2,
                "Bounded reconciliation did not recover the missed append.");
            var checkpoint = await repository.GetCheckpointAsync(sessionPath);
            Expect(
                checkpoint?.ByteOffset == new FileInfo(sessionPath).Length,
                "Reconciliation left the complete file behind its checkpoint.");
            var diagnostic = (await repository.GetDiagnosticsAsync())
                .Single(static item => item.SourceId == "codex-local-jsonl");
            Expect(
                diagnostic.Message.Contains("reconciliation completed", StringComparison.OrdinalIgnoreCase),
                "Reconciliation completion was not persisted to source diagnostics.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task WatcherRecoveryRebuildsAndReconcilesAsync()
    {
        var fixture = CreateFixture();
        var lateSessionsRoot = Path.Combine(fixture.Root, "late-sessions");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            lateSessionsRoot,
            repository,
            enableWatcher: true,
            watcherReconciliationCooldownMilliseconds: 30,
            watcherRecoveryBaseMilliseconds: 30,
            watcherRecoveryActiveMaximumMilliseconds: 120,
            watcherRecoveryIdleMaximumMilliseconds: 120);
        try
        {
            await collector.StartAsync();
            var failedWatch = collector.SourcePathStatuses.Snapshot()
                .Single(
                    status =>
                        status.Operation == "watch"
                        && string.Equals(
                            status.Path,
                            Path.GetFullPath(lateSessionsRoot),
                            StringComparison.OrdinalIgnoreCase));
            Expect(
                failedWatch.State == "degraded"
                && failedWatch.ErrorCode == "not_found",
                "A missing watcher root was not exposed as a retryable degraded source.");

            Directory.CreateDirectory(lateSessionsRoot);
            var sessionId = "00000000-0000-0000-0000-000000000133";
            var sessionPath = Path.Combine(lateSessionsRoot, sessionId + ".jsonl");
            var now = DateTimeOffset.UtcNow;
            await File.WriteAllTextAsync(
                sessionPath,
                MetaLine(sessionId, now.AddMinutes(-2))
                + "\n"
                + TokenLine(now.AddMinutes(-1), 100)
                + "\n");

            await WaitUntilAsync(
                async () =>
                {
                    var checkpoint = await repository.GetCheckpointAsync(sessionPath);
                    var diagnostic = (await repository.GetDiagnosticsAsync())
                        .FirstOrDefault(
                            static item => item.SourceId == "codex-local-jsonl");
                    var watchStatus = collector.SourcePathStatuses.Snapshot()
                        .SingleOrDefault(
                            status =>
                                status.Operation == "watch"
                                && string.Equals(
                                    status.Path,
                                    Path.GetFullPath(lateSessionsRoot),
                                    StringComparison.OrdinalIgnoreCase));
                    return checkpoint?.ByteOffset == new FileInfo(sessionPath).Length
                           && diagnostic?.State == "healthy"
                           && watchStatus?.State == "recovered"
                           && watchStatus.RecoveredAt is not null;
                },
                TimeSpan.FromSeconds(8));

            var recoveredWatch = collector.SourcePathStatuses.Snapshot()
                .Single(
                    status =>
                        status.Operation == "watch"
                        && string.Equals(
                            status.Path,
                            Path.GetFullPath(lateSessionsRoot),
                            StringComparison.OrdinalIgnoreCase));
            Expect(
                recoveredWatch.State == "recovered"
                && recoveredWatch.RecoveredAt is not null,
                "The rebuilt watcher did not preserve explicit recovery evidence.");
            Expect(
                recoveredWatch.Attempts <= 12,
                "Watcher recovery retried too quickly instead of using bounded backoff.");

            SignalWatcherError(collector);
            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now, 108) + "\n");
            await WaitUntilAsync(
                async () =>
                {
                    var checkpoint = await repository.GetCheckpointAsync(sessionPath);
                    var diagnostic = (await repository.GetDiagnosticsAsync())
                        .FirstOrDefault(
                            static item => item.SourceId == "codex-local-jsonl");
                    return checkpoint?.ByteOffset == new FileInfo(sessionPath).Length
                           && diagnostic?.State == "healthy";
                },
                TimeSpan.FromSeconds(8));
            Expect(
                await repository.CountAsync("token_samples") == 2,
                "The rebuilt watcher reconciliation did not recover the missed append exactly once.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task TransientSqliteLockRetriesExactlyAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "00000000-0000-0000-0000-000000000134";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-2))
            + "\n"
            + TokenLine(now.AddMinutes(-1), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            pathRetryBaseMilliseconds: 30,
            pathRetryMaximumMilliseconds: 120);
        try
        {
            await collector.StartAsync();
            await using var blocker = new Microsoft.Data.Sqlite.SqliteConnection(
                new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                {
                    DataSource = fixture.DatabasePath,
                    Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite,
                    Pooling = false,
                    DefaultTimeout = 1
                }.ToString());
            await blocker.OpenAsync();
            await using var lockCommand = blocker.CreateCommand();
            lockCommand.CommandText = "BEGIN IMMEDIATE;";
            await lockCommand.ExecuteNonQueryAsync();

            await File.AppendAllTextAsync(sessionPath, TokenLine(now, 108) + "\n");
            QueueCollectorChange(collector, sessionPath);
            // Repository connections allow up to ten seconds for a transient
            // lock. Hold beyond that boundary so this test exercises the
            // collector's SqliteException retry path instead of merely waiting.
            await Task.Delay(TimeSpan.FromSeconds(11));

            await using (var rollback = blocker.CreateCommand())
            {
                rollback.CommandText = "ROLLBACK;";
                await rollback.ExecuteNonQueryAsync();
            }

            await WaitUntilAsync(
                async () =>
                {
                    var checkpoint = await repository.GetCheckpointAsync(sessionPath);
                    var diagnostic = (await repository.GetDiagnosticsAsync())
                        .FirstOrDefault(
                            static item => item.SourceId == "codex-local-jsonl");
                    return checkpoint?.ByteOffset == new FileInfo(sessionPath).Length
                           && diagnostic?.State == "healthy";
                },
                TimeSpan.FromSeconds(8));
            Expect(
                await repository.CountAsync("token_samples") == 2,
                "SQLite lock recovery duplicated or lost the exact token observation.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task LiveTailSkipsRepeatedIncompleteBoundaryAsync()
    {
        var fixture = CreateFixture();
        var id = "00000000-0000-0000-0000-000000000198";
        var path = fixture.SessionPath(id);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(path, MetaLine(id, now.AddMinutes(-5)) + "\n"
            + TokenLine(now.AddMinutes(-4), 100) + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        var metrics = new TokenScope.Core.Monitoring.RuntimeOperationMetrics();
        repository.CollectorMetrics = metrics;
        long Commits() => metrics.Snapshot().Operations.SingleOrDefault(x => x.Operation == "collector.tail.commit")?.Count ?? 0;
        try
        {
            await collector.StartAsync();
            var before = Commits();
            var last = TokenLine(now.AddMinutes(-1), 135);
            await File.AppendAllTextAsync(path, TokenLine(now.AddMinutes(-2), 120) + "\n" + last[..20]);
            await collector.ReconcileAsync();
            var checkpoint = await repository.GetCheckpointAsync(path);
            var marker = await repository.GetSourceContinuityMarkerAsync("collector", path, default);
            Expect(checkpoint is not null && marker is not null && checkpoint.ByteOffset < checkpoint.FileLength
                && marker.ByteOffset == checkpoint.ByteOffset, "An incomplete line advanced the durable boundary.");
            await collector.ReconcileAsync();
            Expect(await repository.GetCheckpointAsync(path) == checkpoint
                && await repository.GetSourceContinuityMarkerAsync("collector", path, default) == marker
                && Commits() == before + 1, $"The same incomplete boundary triggered {Commits() - before} commits.");
            await File.AppendAllTextAsync(path, last[20..] + "\n");
            await collector.ReconcileAsync();
            var done = await repository.GetCheckpointAsync(path);
            Expect(done?.ByteOffset == new FileInfo(path).Length && done.PendingReason is null
                && Commits() == before + 2
                && (await repository.GetHistoryAsync(24)).Sum(item => item.TotalTokens) == 35,
                "Completing a partial line failed to advance and count its tokens exactly once.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task LiveTailPublishesRecoveryOnceAsync()
    {
        var fixture = CreateFixture();
        var path = fixture.SessionPath("00000000-0000-0000-0000-000000000199");
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(path, MetaLine("00000000-0000-0000-0000-000000000199", now.AddMinutes(-3))
            + "\n" + TokenLine(now.AddMinutes(-2), 100) + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        int failOnce = 0, notifications = 0;
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false,
            pathRetryBaseMilliseconds: 30_000, afterReadBeforeContinuityProofAsync: (_, _, _, _) =>
            {
                if (Interlocked.Exchange(ref failOnce, 0) == 1) throw new IOException("transient test failure");
                return Task.CompletedTask;
            });
        try
        {
            await collector.StartAsync();
            await collector.ColdIndexCompletion;
            await File.AppendAllTextAsync(path, TokenLine(now.AddMinutes(-1), 120) + "\n{\"partial\":");
            await collector.ReconcileAsync();
            var checkpoint = await repository.GetCheckpointAsync(path);
            Expect(checkpoint?.PendingReason == "incomplete_tail", "Missing incomplete tail fixture.");
            collector.DataChanged += (_, _) => Interlocked.Increment(ref notifications);
            async Task FlushAsync()
            {
                QueueCollectorChange(collector, path);
                await collector.FlushPendingChangesAsync().WaitAsync(TimeSpan.FromSeconds(8));
            }
            await FlushAsync();
            Expect(Volatile.Read(ref notifications) == 0, "An unchanged tail published an empty refresh.");
            Volatile.Write(ref failOnce, 1);
            try
            {
                await FlushAsync();
                throw new InvalidOperationException("The transient read failure did not fire.");
            }
            catch (IOException ex) when (ex.InnerException?.Message == "transient test failure") { }
            await FlushAsync();
            Expect(Volatile.Read(ref notifications) == 1, "The zero-progress retry did not publish recovery.");
            await FlushAsync();
            Expect(Volatile.Read(ref notifications) == 1 && await repository.GetCheckpointAsync(path) == checkpoint,
                "An unchanged notification after recovery wrote the checkpoint or published twice.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task LiveTailSettlesForkAtIncompleteBoundaryAsync()
    {
        var fixture = CreateFixture();
        const string parent = "00000000-0000-0000-0000-000000000201";
        const string child = "00000000-0000-0000-0000-000000000202";
        var path = fixture.SessionPath(child);
        var at = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(fixture.SessionPath(parent), MetaLine(parent, at.AddMinutes(-6)) + "\n"
            + TokenLine(at.AddMinutes(-5), 100) + "\n" + TokenLine(at.AddMinutes(-4), 200) + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false, incrementalReadBytes: 640);
        try
        {
            await collector.StartAsync();
            await collector.ColdIndexCompletion;
            var count = await repository.CountAsync("token_samples");
            await File.WriteAllTextAsync(path, string.Empty);
            await collector.ReconcileAsync();
            var copy = ForkMetaLine(child, parent, at.AddMinutes(-3)) + "\n" + TokenLine(at.AddMinutes(-2), 100) + "\n";
            await File.AppendAllTextAsync(path, copy + "{\"partial\":");
            QueueCollectorChange(collector, path);
            await collector.FlushPendingChangesAsync().WaitAsync(TimeSpan.FromSeconds(8));
            var checkpoint = await repository.GetCheckpointAsync(path);
            Expect(checkpoint?.PendingReason == "incomplete_tail"
                && checkpoint.ByteOffset == System.Text.Encoding.UTF8.GetByteCount(copy)
                && (await repository.GetSessionsAsync(20)).Single(s => s.SessionId == child).Coverage == "fork_partial"
                && await repository.CountAsync("token_samples") == count,
                "An incomplete fork stopped without publishing partial coverage or counted copied tokens.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task LiveTailBatchesFinalSessionSnapshotAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000113";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-10))
            + "\n"
            + TokenLine(now.AddMinutes(-9), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            await InstallSessionWriteAuditAsync(fixture.DatabasePath);
            var tokenKeysBefore = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                sessionId);
            var firstTokenLine = TokenLine(now.AddMinutes(-4), 110);
            var toolLine = ToolLine(now.AddMinutes(-3), 911);
            var messageLine = MessageLine(now.AddMinutes(-2), "batched-session-snapshot");
            var finalTokenAt = now.AddMinutes(-1);
            var finalTokenLine = TokenLine(finalTokenAt, 130);
            await File.AppendAllTextAsync(
                sessionPath,
                firstTokenLine
                + "\n"
                + toolLine
                + "\n"
                + messageLine
                + "\n"
                + finalTokenLine
                + "\n");

            await collector.ReconcileAsync();

            var session = (await repository.GetSessionsAsync(10))
                .Single(item => item.SessionId == sessionId);
            var checkpoint = await repository.GetCheckpointAsync(sessionPath);
            var tokenKeysAfter = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                sessionId);
            var toolKeys = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "tool_events",
                sessionId);
            var messageKeys = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "messages",
                sessionId);
            Expect(
                await CountSessionWritesAsync(fixture.DatabasePath) == 1,
                "One ordinary reader batch wrote the mutable session projection more than once.");
            Expect(
                session.TotalUsage.ReportedTotalTokens == 130
                && session.LastEventAt == finalTokenAt,
                "The batched session projection did not retain the final in-memory snapshot.");
            Expect(
                tokenKeysAfter.SetEquals(
                    tokenKeysBefore.Append(
                        EventKeyFactory.Create(sessionPath, firstTokenLine))
                    .Append(
                        EventKeyFactory.Create(sessionPath, finalTokenLine))),
                "The batched tail changed token event keys or cardinality.");
            Expect(
                toolKeys.SetEquals([EventKeyFactory.Create(sessionPath, toolLine)])
                && messageKeys.SetEquals([EventKeyFactory.Create(sessionPath, messageLine)]),
                "Tool or message events stopped using exact per-event idempotency.");
            Expect(
                checkpoint?.ByteOffset == new FileInfo(sessionPath).Length
                && checkpoint.FileLength == checkpoint.ByteOffset,
                "The batched tail checkpoint did not match the exact complete file boundary.");
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static item => item.TotalTokens) == 30,
                "The batched session projection changed exact token deltas.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task LiveTailSnapshotFailureKeepsCheckpointAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000114";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-3))
            + "\n"
            + TokenLine(now.AddMinutes(-2), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var checkpointBefore = await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException("Initial checkpoint missing.");
            var keysBefore = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                sessionId);
            await InstallSessionWriteAuditAsync(
                fixture.DatabasePath,
                failSessionWrites: true);
            var appendedLine = TokenLine(now.AddMinutes(-1), 110);
            await File.AppendAllTextAsync(sessionPath, appendedLine + "\n");

            var failed = false;
            try
            {
                await collector.ReconcileAsync();
            }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
                failed = true;
            }

            var checkpointAfterFailure = await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException("Checkpoint disappeared after failure.");
            var keysAfterFailure = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                sessionId);
            var staleSession = (await repository.GetSessionsAsync(10))
                .Single(item => item.SessionId == sessionId);
            Expect(failed, "The session projection failure fixture did not fail.");
            Expect(
                CheckpointsEqual(checkpointBefore, checkpointAfterFailure),
                "Checkpoint advanced past an unpersisted final session snapshot.");
            Expect(
                keysAfterFailure.SetEquals(keysBefore),
                "A token event became visible ahead of its failed session/checkpoint boundary.");
            Expect(
                staleSession.TotalUsage.ReportedTotalTokens == 100
                && await CountSessionWritesAsync(fixture.DatabasePath) == 0,
                "A failed session projection was partially published.");

            await RemoveSessionWriteFailureAsync(fixture.DatabasePath);
            await collector.ReconcileAsync();
            var recoveredCheckpoint = await repository.GetCheckpointAsync(sessionPath);
            var recoveredSession = (await repository.GetSessionsAsync(10))
                .Single(item => item.SessionId == sessionId);
            var recoveredKeys = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                sessionId);
            Expect(
                recoveredCheckpoint?.ByteOffset == new FileInfo(sessionPath).Length,
                "Retry did not advance the checkpoint after the final snapshot succeeded.");
            Expect(
                recoveredSession.TotalUsage.ReportedTotalTokens == 110
                && await CountSessionWritesAsync(fixture.DatabasePath) == 1,
                "Retry did not publish exactly one final session snapshot.");
            Expect(
                recoveredKeys.SetEquals(
                    keysBefore.Append(
                        EventKeyFactory.Create(sessionPath, appendedLine))),
                "Retry did not commit the token event exactly with its recovered boundary.");
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static item => item.TotalTokens) == 10,
                "Snapshot retry changed the exact token delta.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task LiveWorkerRetriesSnapshotFailureWithoutBlockingAsync()
    {
        var fixture = CreateFixture();
        var failedSessionId = "00000000-0000-0000-0000-000000000116";
        var siblingSessionId = "00000000-0000-0000-0000-000000000117";
        var failedPath = fixture.SessionPath(failedSessionId);
        var siblingPath = fixture.SessionPath(siblingSessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            failedPath,
            MetaLine(failedSessionId, now.AddMinutes(-5))
            + "\n"
            + TokenLine(now.AddMinutes(-4), 100)
            + "\n");
        await File.WriteAllTextAsync(
            siblingPath,
            MetaLine(siblingSessionId, now.AddMinutes(-3))
            + "\n"
            + TokenLine(now.AddMinutes(-2), 200)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            pathRetryBaseMilliseconds: 3000,
            pathRetryMaximumMilliseconds: 3000);
        try
        {
            await collector.StartAsync();
            var failedCheckpointBefore =
                await repository.GetCheckpointAsync(failedPath)
                ?? throw new InvalidOperationException(
                    "Failed-path initial checkpoint missing.");
            var failedKeysBefore = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                failedSessionId);
            var siblingKeysBefore = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                siblingSessionId);
            await InstallSessionWriteAuditAsync(
                fixture.DatabasePath,
                failSessionWrites: true,
                failedSessionId: failedSessionId);

            var failedAppend = TokenLine(now.AddMinutes(-1), 110);
            await File.AppendAllTextAsync(failedPath, failedAppend + "\n");
            QueueCollectorChange(collector, failedPath);
            await WaitUntilAsync(
                () => Task.FromResult(
                    collector.SourcePathStatuses.Snapshot().Any(
                        status =>
                            string.Equals(
                                status.Path,
                                Path.GetFullPath(failedPath),
                                StringComparison.OrdinalIgnoreCase)
                            && status.Operation == "read_content"
                            && status.State == "degraded")),
                TimeSpan.FromSeconds(5));
            var failedCheckpoint = await repository.GetCheckpointAsync(failedPath)
                ?? throw new InvalidOperationException(
                    "Failed-path checkpoint disappeared.");
            Expect(
                CheckpointsEqual(failedCheckpointBefore, failedCheckpoint),
                "Worker failure advanced the checkpoint past an unpublished session snapshot.");
            Expect(
                (await ReadCurrentEventKeysAsync(
                    fixture.DatabasePath,
                    "token_samples",
                    failedSessionId)).SetEquals(failedKeysBefore),
                "Worker failure exposed a token event before its retry boundary.");

            await RemoveSessionWriteFailureAsync(fixture.DatabasePath);
            var siblingAppend = TokenLine(now, 210);
            await File.AppendAllTextAsync(siblingPath, siblingAppend + "\n");
            QueueCollectorChange(collector, siblingPath);
            await WaitUntilAsync(
                async () =>
                {
                    var checkpoint =
                        await repository.GetCheckpointAsync(siblingPath);
                    return checkpoint?.ByteOffset
                           == new FileInfo(siblingPath).Length;
                },
                TimeSpan.FromSeconds(2));
            Expect(
                CheckpointsEqual(
                    failedCheckpointBefore,
                    await repository.GetCheckpointAsync(failedPath)
                    ?? throw new InvalidOperationException(
                        "Failed-path checkpoint disappeared before retry.")),
                "The worker blocked the sibling path behind the failed path's delay.");

            await WaitUntilAsync(
                async () =>
                {
                    var checkpoint =
                        await repository.GetCheckpointAsync(failedPath);
                    var session = (await repository.GetSessionsAsync(10))
                        .Single(item => item.SessionId == failedSessionId);
                    return checkpoint?.ByteOffset
                               == new FileInfo(failedPath).Length
                           && session.TotalUsage.ReportedTotalTokens == 110;
                },
                TimeSpan.FromSeconds(8));

            var failedKeysAfter = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                failedSessionId);
            var siblingKeysAfter = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                siblingSessionId);
            var sessions = await repository.GetSessionsAsync(10);
            Expect(
                failedKeysAfter.SetEquals(
                    failedKeysBefore.Append(
                        EventKeyFactory.Create(failedPath, failedAppend))),
                "Automatic worker retry duplicated or changed the failed path event key.");
            Expect(
                siblingKeysAfter.SetEquals(
                    siblingKeysBefore.Append(
                        EventKeyFactory.Create(siblingPath, siblingAppend))),
                "The sibling path lost or duplicated its event while another path backed off.");
            Expect(
                sessions.Single(item => item.SessionId == failedSessionId)
                        .TotalUsage.ReportedTotalTokens == 110
                && sessions.Single(item => item.SessionId == siblingSessionId)
                        .TotalUsage.ReportedTotalTokens == 210
                && await CountSessionWritesAsync(fixture.DatabasePath) == 2,
                "Automatic recovery did not publish exactly one final snapshot per path.");

            for (var iteration = 1; iteration <= 8; iteration++)
            {
                await InstallSessionWriteAuditAsync(
                    fixture.DatabasePath,
                    failSessionWrites: true,
                    failedSessionId: failedSessionId);
                var retryCancelLine = TokenLine(
                    now.AddSeconds(iteration),
                    110 + iteration);
                await File.AppendAllTextAsync(
                    failedPath,
                    retryCancelLine + "\n");
                QueueCollectorChange(collector, failedPath);
                await WaitUntilAsync(
                    () => Task.FromResult(
                        collector.SourcePathStatuses.Snapshot().Any(
                            status =>
                                string.Equals(
                                    status.Path,
                                    Path.GetFullPath(failedPath),
                                    StringComparison.OrdinalIgnoreCase)
                                && status.Operation == "read_content"
                                && status.State == "degraded")),
                    TimeSpan.FromSeconds(5));

                await RemoveSessionWriteFailureAsync(fixture.DatabasePath);
                QueueCollectorChange(collector, failedPath);
                await WaitUntilAsync(
                    async () =>
                    {
                        var checkpoint =
                            await repository.GetCheckpointAsync(failedPath);
                        var session = (await repository.GetSessionsAsync(10))
                            .Single(
                                item =>
                                    item.SessionId == failedSessionId);
                        var sourceRecovered = collector.SourcePathStatuses
                            .Snapshot()
                            .Where(
                                status =>
                                    string.Equals(
                                        status.Path,
                                        Path.GetFullPath(failedPath),
                                        StringComparison.OrdinalIgnoreCase)
                                    && status.Operation == "read_content")
                            .All(status => status.State != "degraded");
                        return checkpoint?.ByteOffset
                                   == new FileInfo(failedPath).Length
                               && session.TotalUsage.ReportedTotalTokens
                                    == 110 + iteration
                               && sourceRecovered;
                    },
                    TimeSpan.FromSeconds(5));
                Expect(
                    collector.SourcePathStatuses.Snapshot()
                        .Where(
                            status =>
                                string.Equals(
                                    status.Path,
                                    Path.GetFullPath(failedPath),
                                    StringComparison.OrdinalIgnoreCase)
                                && status.Operation == "read_content")
                        .All(status => status.State != "degraded"),
                    "Canceling a pending path retry surfaced a spurious retry failure.");
            }
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task CollectorStatePublishFailureRetriesExactlyAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000118";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-3))
            + "\n"
            + TokenLine(now.AddMinutes(-2), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            pathRetryBaseMilliseconds: 2000,
            pathRetryMaximumMilliseconds: 2000);
        try
        {
            await collector.StartAsync();
            var initialCheckpoint =
                await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "Initial collector checkpoint missing.");
            var initialMarker =
                await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sessionPath)
                ?? throw new InvalidOperationException(
                    "Initial collector continuity marker missing.");
            var initialKeys = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                sessionId);
            await ExecuteDatabaseSqlAsync(
                fixture.DatabasePath,
                """
                CREATE TRIGGER fail_live_collector_marker_publish
                BEFORE INSERT ON source_continuity_markers
                WHEN NEW.scope = 'collector'
                BEGIN
                    SELECT RAISE(
                        ABORT,
                        'injected live marker publish failure');
                END;
                """);

            var firstAppend = TokenLine(now.AddMinutes(-1), 110);
            await File.AppendAllTextAsync(
                sessionPath,
                firstAppend + "\n");
            QueueCollectorChange(collector, sessionPath);
            await WaitUntilAsync(
                () => Task.FromResult(
                    collector.SourcePathStatuses.Snapshot().Any(
                        status =>
                            string.Equals(
                                status.Path,
                                Path.GetFullPath(sessionPath),
                                StringComparison.OrdinalIgnoreCase)
                            && status.Operation == "read_content"
                            && status.State == "degraded")),
                TimeSpan.FromSeconds(5));

            Expect(
                await repository.GetCheckpointAsync(sessionPath)
                    == initialCheckpoint,
                "A failed marker publish committed a newer checkpoint.");
            Expect(
                await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sessionPath)
                    == initialMarker,
                "A failed marker publish changed the continuity marker.");

            var secondAppend = TokenLine(now, 130);
            await File.AppendAllTextAsync(
                sessionPath,
                secondAppend + "\n");
            await ExecuteDatabaseSqlAsync(
                fixture.DatabasePath,
                "DROP TRIGGER fail_live_collector_marker_publish;");

            await WaitUntilAsync(
                async () =>
                {
                    var checkpoint =
                        await repository.GetCheckpointAsync(sessionPath);
                    var session = (await repository.GetSessionsAsync(10))
                        .Single(item => item.SessionId == sessionId);
                    return checkpoint?.ByteOffset
                               == new FileInfo(sessionPath).Length
                           && session.TotalUsage.ReportedTotalTokens == 130;
                },
                TimeSpan.FromSeconds(8));

            var finalCheckpoint =
                await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "Recovered collector checkpoint missing.");
            var finalMarker =
                await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sessionPath)
                ?? throw new InvalidOperationException(
                    "Recovered collector continuity marker missing.");
            var finalKeys = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                sessionId);
            var verification = await SourceContinuityFingerprint.VerifyAsync(
                sessionPath,
                finalMarker.ByteOffset,
                finalMarker.Fingerprint,
                verifyAllBlocks: true);
            Expect(
                finalCheckpoint.ByteOffset == finalMarker.ByteOffset
                && finalCheckpoint.ByteOffset
                    == new FileInfo(sessionPath).Length
                && finalCheckpoint.FileLength == finalCheckpoint.ByteOffset
                && verification.IsMatch,
                "Recovered checkpoint and marker did not publish one verified EOF boundary.");
            Expect(
                finalKeys.SetEquals(
                    initialKeys
                        .Append(
                            EventKeyFactory.Create(
                                sessionPath,
                                firstAppend))
                        .Append(
                            EventKeyFactory.Create(
                                sessionPath,
                                secondAppend))),
                "Atomic publish retry duplicated or changed exact token event keys.");
            Expect(
                (await repository.GetHistoryAsync(24))
                    .Sum(static item => item.TotalTokens) == 30,
                "Atomic publish retry lost or duplicated the exact appended delta.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task CollectorStatePublishFailurePreservesBaselineAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000119";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-3)) + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            pathRetryBaseMilliseconds: 2000,
            pathRetryMaximumMilliseconds: 2000);
        try
        {
            await collector.StartAsync();
            var initialCheckpoint =
                await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "Metadata-only checkpoint missing.");
            var initialMarker =
                await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sessionPath)
                ?? throw new InvalidOperationException(
                    "Metadata-only continuity marker missing.");
            Expect(
                initialCheckpoint.ByteOffset
                    == new FileInfo(sessionPath).Length
                && await repository.CountAsync("token_samples") == 0,
                "The no-anchor fixture unexpectedly contained token state.");

            await ExecuteDatabaseSqlAsync(
                fixture.DatabasePath,
                """
                CREATE TRIGGER fail_baseline_boundary_marker_publish
                BEFORE INSERT ON source_continuity_markers
                WHEN NEW.scope = 'collector'
                BEGIN
                    SELECT RAISE(
                        ABORT,
                        'injected baseline-boundary marker failure');
                END;
                """);

            var firstToken = TokenLine(now.AddMinutes(-1), 110);
            var firstEventKey =
                EventKeyFactory.Create(sessionPath, firstToken);
            await File.AppendAllTextAsync(
                sessionPath,
                firstToken + "\n");
            QueueCollectorChange(collector, sessionPath);
            await WaitUntilAsync(
                () => Task.FromResult(
                    collector.SourcePathStatuses.Snapshot().Any(
                        status =>
                            string.Equals(
                                status.Path,
                                Path.GetFullPath(sessionPath),
                                StringComparison.OrdinalIgnoreCase)
                            && status.Operation == "read_content"
                            && status.State == "degraded")),
                TimeSpan.FromSeconds(5));

            Expect(
                !(await ReadCurrentEventKeysAsync(
                    fixture.DatabasePath,
                    "token_samples",
                    sessionId)).Contains(firstEventKey),
                "A failed marker publish exposed the first baseline before its boundary.");
            Expect(
                await repository.GetCheckpointAsync(sessionPath)
                    == initialCheckpoint
                && await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sessionPath)
                    == initialMarker,
                "Failed baseline-boundary publication tore checkpoint and marker state.");

            var secondToken = TokenLine(now, 130);
            var secondEventKey =
                EventKeyFactory.Create(sessionPath, secondToken);
            await File.AppendAllTextAsync(
                sessionPath,
                secondToken + "\n");
            await ExecuteDatabaseSqlAsync(
                fixture.DatabasePath,
                "DROP TRIGGER fail_baseline_boundary_marker_publish;");

            await WaitUntilAsync(
                async () =>
                {
                    var checkpoint =
                        await repository.GetCheckpointAsync(sessionPath);
                    var session = (await repository.GetSessionsAsync(10))
                        .Single(item => item.SessionId == sessionId);
                    return checkpoint?.ByteOffset
                               == new FileInfo(sessionPath).Length
                           && session.TotalUsage.ReportedTotalTokens == 130;
                },
                TimeSpan.FromSeconds(8));

            var firstAfterRetry = await ReadTokenClassificationAsync(
                fixture.DatabasePath,
                firstEventKey);
            var secondAfterRetry = await ReadTokenClassificationAsync(
                fixture.DatabasePath,
                secondEventKey);
            var eventKeys = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                sessionId);
            Expect(
                firstAfterRetry.IsBaseline
                && firstAfterRetry.DeltaTotalTokens is null
                && !secondAfterRetry.IsBaseline
                && secondAfterRetry.DeltaTotalTokens == 20,
                "Retry reclassified the first baseline or lost the following exact delta.");
            Expect(
                eventKeys.SetEquals([firstEventKey, secondEventKey])
                && await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 110,
                    isBaseline: true) == 1
                && await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 130,
                    isBaseline: false) == 1,
                "Boundary retry changed baseline/exact cardinality or event identity.");
            Expect(
                (await repository.GetHistoryAsync(24))
                    .Sum(static item => item.TotalTokens) == 20,
                "Boundary retry changed the exact post-baseline total.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task SessionSnapshotFailurePreservesBaselineAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000120";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-3)) + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            pathRetryBaseMilliseconds: 2000,
            pathRetryMaximumMilliseconds: 2000);
        try
        {
            await collector.StartAsync();
            var initialCheckpoint =
                await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "Metadata-only checkpoint missing.");
            var initialMarker =
                await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sessionPath)
                ?? throw new InvalidOperationException(
                    "Metadata-only continuity marker missing.");
            await InstallSessionWriteAuditAsync(
                fixture.DatabasePath,
                failSessionWrites: true,
                failedSessionId: sessionId);

            var firstToken = TokenLine(now.AddMinutes(-1), 110);
            var firstEventKey =
                EventKeyFactory.Create(sessionPath, firstToken);
            await File.AppendAllTextAsync(
                sessionPath,
                firstToken + "\n");
            QueueCollectorChange(collector, sessionPath);
            await WaitUntilAsync(
                () => Task.FromResult(
                    collector.SourcePathStatuses.Snapshot().Any(
                        status =>
                            string.Equals(
                                status.Path,
                                Path.GetFullPath(sessionPath),
                                StringComparison.OrdinalIgnoreCase)
                            && status.Operation == "read_content"
                            && status.State == "degraded")),
                TimeSpan.FromSeconds(5));

            Expect(
                !(await ReadCurrentEventKeysAsync(
                    fixture.DatabasePath,
                    "token_samples",
                    sessionId)).Contains(firstEventKey),
                "Snapshot failure exposed the first baseline before its boundary.");
            Expect(
                await repository.GetCheckpointAsync(sessionPath)
                    == initialCheckpoint
                && await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sessionPath)
                    == initialMarker,
                "Snapshot failure advanced collector state before marker construction.");
            Expect(
                await CountSessionWritesAsync(fixture.DatabasePath) == 0,
                "The injected snapshot failure published a partial session projection.");

            var secondToken = TokenLine(now, 130);
            var secondEventKey =
                EventKeyFactory.Create(sessionPath, secondToken);
            await File.AppendAllTextAsync(
                sessionPath,
                secondToken + "\n");
            await RemoveSessionWriteFailureAsync(fixture.DatabasePath);

            await WaitUntilAsync(
                async () =>
                {
                    var checkpoint =
                        await repository.GetCheckpointAsync(sessionPath);
                    var session = (await repository.GetSessionsAsync(10))
                        .Single(item => item.SessionId == sessionId);
                    return checkpoint?.ByteOffset
                               == new FileInfo(sessionPath).Length
                           && session.TotalUsage.ReportedTotalTokens == 130;
                },
                TimeSpan.FromSeconds(8));

            var firstAfterRetry = await ReadTokenClassificationAsync(
                fixture.DatabasePath,
                firstEventKey);
            var secondAfterRetry = await ReadTokenClassificationAsync(
                fixture.DatabasePath,
                secondEventKey);
            var eventKeys = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                sessionId);
            var finalCheckpoint =
                await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "Recovered snapshot checkpoint missing.");
            var finalMarker =
                await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sessionPath)
                ?? throw new InvalidOperationException(
                    "Recovered snapshot continuity marker missing.");
            Expect(
                firstAfterRetry.IsBaseline
                && firstAfterRetry.DeltaTotalTokens is null
                && !secondAfterRetry.IsBaseline
                && secondAfterRetry.DeltaTotalTokens == 20,
                "Snapshot retry upgraded the first baseline or lost the next exact delta.");
            Expect(
                eventKeys.SetEquals([firstEventKey, secondEventKey])
                && await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 110,
                    isBaseline: true) == 1
                && await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 130,
                    isBaseline: false) == 1,
                "Snapshot retry changed event identity or baseline/exact cardinality.");
            Expect(
                finalCheckpoint.ByteOffset == finalMarker.ByteOffset
                && finalCheckpoint.ByteOffset
                    == new FileInfo(sessionPath).Length
                && await CountSessionWritesAsync(fixture.DatabasePath) == 1
                && (await repository.GetHistoryAsync(24))
                    .Sum(static item => item.TotalTokens) == 20,
                "Snapshot retry did not publish one exact final boundary and delta.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task LiveTailProcessingAppendIsNotLostAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000115";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-3))
            + "\n"
            + TokenLine(now.AddMinutes(-2), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            await InstallSessionWriteAuditAsync(fixture.DatabasePath);
            var initialTokenCount = await repository.CountAsync("token_samples");
            var batchLines = Enumerable.Range(1, 128)
                .Select(
                    index => TokenLine(
                        now.AddMilliseconds(index),
                        100 + index))
                .ToArray();
            await File.AppendAllTextAsync(
                sessionPath,
                string.Join("\n", batchLines) + "\n");

            var firstReconciliation = collector.ReconcileAsync();
            await WaitUntilAsync(
                async () => await repository.CountAsync("token_samples")
                            >= initialTokenCount + 4,
                TimeSpan.FromSeconds(5));
            var processingTimeAppend = TokenLine(now.AddSeconds(1), 250);
            await File.AppendAllTextAsync(
                sessionPath,
                processingTimeAppend + "\n");
            await firstReconciliation;

            var finalLength = new FileInfo(sessionPath).Length;
            var checkpointAfterFirst = await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException("First batch checkpoint missing.");
            Expect(
                checkpointAfterFirst.ByteOffset < finalLength,
                "The processing-time append fixture was consumed before it was appended.");
            Expect(
                await CountSessionWritesAsync(fixture.DatabasePath) == 1,
                "The first reader batch did not publish exactly one session snapshot.");

            await collector.ReconcileAsync();
            var finalCheckpoint = await repository.GetCheckpointAsync(sessionPath);
            var finalSession = (await repository.GetSessionsAsync(10))
                .Single(item => item.SessionId == sessionId);
            var finalKeys = await ReadCurrentEventKeysAsync(
                fixture.DatabasePath,
                "token_samples",
                sessionId);
            Expect(
                finalCheckpoint?.ByteOffset == finalLength
                && finalCheckpoint.FileLength == finalLength,
                "The next reader batch did not consume the processing-time append exactly.");
            Expect(
                finalSession.TotalUsage.ReportedTotalTokens == 250,
                "The final session snapshot lost the processing-time append.");
            Expect(
                finalKeys.Count == initialTokenCount + 129
                && finalKeys.Contains(
                    EventKeyFactory.Create(sessionPath, processingTimeAppend)),
                "The processing-time append event key was lost or duplicated.");
            Expect(
                await CountSessionWritesAsync(fixture.DatabasePath) == 2,
                "Two reader batches did not produce exactly two final session snapshots.");
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static item => item.TotalTokens) == 150,
                "Processing-time append recovery changed exact token deltas.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task WarmIndexIsolatesLockedSourceAndRecoversAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine(
                "SKIP Windows FileShare.None sharing-violation probe is not portable.");
            return;
        }

        var fixture = CreateFixture();
        var now = DateTimeOffset.UtcNow;
        var readableSessionId = "00000000-0000-0000-0000-000000000181";
        var lockedSessionId = "00000000-0000-0000-0000-000000000182";
        var readablePath = fixture.SessionPath(readableSessionId);
        var lockedPath = fixture.SessionPath(lockedSessionId);
        await File.WriteAllTextAsync(
            readablePath,
            MetaLine(readableSessionId, now.AddMinutes(-4))
            + "\n"
            + TokenLine(now.AddMinutes(-3), 100)
            + "\n");
        await File.WriteAllTextAsync(
            lockedPath,
            MetaLine(lockedSessionId, now.AddMinutes(-2))
            + "\n"
            + TokenLine(now.AddMinutes(-1), 200)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var lockedInfo = new FileInfo(lockedPath);
        await repository.UpsertCheckpointAsync(
            new CollectorCheckpoint(
                lockedPath,
                0,
                lockedInfo.Length,
                lockedInfo.LastWriteTimeUtc,
                null,
                now.AddHours(-1)));
        var checkpointBefore = await repository.GetCheckpointAsync(lockedPath)
            ?? throw new InvalidOperationException("Locked-source checkpoint setup failed.");
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        FileStream? exclusiveLock = null;
        try
        {
            exclusiveLock = new FileStream(
                lockedPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None);

            await collector.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));

            var warmSessionCount = await repository.CountAsync("sessions");
            var checkpointAfterFailure = await repository.GetCheckpointAsync(lockedPath)
                ?? throw new InvalidOperationException(
                    "The locked source lost its durable checkpoint.");
            var degraded = (await repository.GetDiagnosticsAsync())
                .Single(static item => item.SourceId == "codex-local-jsonl");

            exclusiveLock.Dispose();
            exclusiveLock = null;

            await collector.ReconcileAsync().WaitAsync(TimeSpan.FromSeconds(5));

            var recoveredSessionCount = await repository.CountAsync("sessions");
            var recoveredCheckpoint = await repository.GetCheckpointAsync(lockedPath)
                ?? throw new InvalidOperationException(
                    "Recovered source has no durable checkpoint.");
            var recovered = (await repository.GetDiagnosticsAsync())
                .Single(static item => item.SourceId == "codex-local-jsonl");
            var violations = new List<string>();
            if (warmSessionCount != 1)
            {
                violations.Add(
                    "A sharing violation stopped the readable warm source or indexed the locked source.");
            }

            if (!CheckpointsEqual(checkpointBefore, checkpointAfterFailure))
            {
                violations.Add("The locked warm source checkpoint changed.");
            }

            if (!string.Equals(
                    degraded.State,
                    "degraded",
                    StringComparison.OrdinalIgnoreCase))
            {
                violations.Add(
                    "A later readable source or warm-index summary overwrote the sharing violation.");
            }

            if (Math.Abs(degraded.CoveragePercent - 50d) >= 0.01)
            {
                violations.Add(
                    $"Locked source was marked indexed; expected 50% coverage, saw "
                    + $"{degraded.CoveragePercent:0.##}%.");
            }

            if (degraded.ParseErrors < 1)
            {
                violations.Add(
                    "The isolated sharing violation was not counted in diagnostics.");
            }

            if (recoveredSessionCount != 2)
            {
                violations.Add(
                    "Reconciliation did not ingest the source after its exclusive lock was released.");
            }

            if (recoveredCheckpoint.ByteOffset != new FileInfo(lockedPath).Length)
            {
                violations.Add(
                    "Recovered source checkpoint did not advance to the complete file boundary.");
            }

            if (!string.Equals(
                    recovered.State,
                    "healthy",
                    StringComparison.OrdinalIgnoreCase))
            {
                violations.Add("Collector remained degraded after the locked source recovered.");
            }

            if (Math.Abs(recovered.CoveragePercent - 100d) >= 0.01)
            {
                violations.Add(
                    $"Recovered source remained unindexed; expected 100% coverage, saw "
                    + $"{recovered.CoveragePercent:0.##}%.");
            }

            Expect(
                violations.Count == 0,
                string.Join(" ", violations));
        }
        finally
        {
            exclusiveLock?.Dispose();
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task ReconciliationIsolatesLockedSourceAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine(
                "SKIP Windows FileShare.None sharing-violation probe is not portable.");
            return;
        }

        var fixture = CreateFixture();
        const string lockedSessionId = "00000000-0000-0000-0000-000000000183";
        const string readableSessionId = "00000000-0000-0000-0000-000000000184";
        var lockedPath = fixture.SessionPath(lockedSessionId);
        var readablePath = fixture.SessionPath(readableSessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            lockedPath,
            MetaLine(lockedSessionId, now.AddMinutes(-4))
            + "\n"
            + TokenLine(now.AddMinutes(-3), 100)
            + "\n");
        await File.WriteAllTextAsync(
            readablePath,
            MetaLine(readableSessionId, now.AddMinutes(-2))
            + "\n"
            + TokenLine(now.AddMinutes(-1), 200)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        FileStream? exclusiveLock = null;
        try
        {
            await collector.StartAsync();
            var lockedCheckpointBefore = await repository.GetCheckpointAsync(lockedPath)
                ?? throw new InvalidOperationException(
                    "Locked-source checkpoint setup failed.");
            var readableCheckpointBefore = await repository.GetCheckpointAsync(readablePath)
                ?? throw new InvalidOperationException(
                    "Readable-source checkpoint setup failed.");

            await File.AppendAllTextAsync(
                lockedPath,
                TokenLine(now, 110) + "\n");
            await File.AppendAllTextAsync(
                readablePath,
                TokenLine(now.AddSeconds(1), 220) + "\n");
            exclusiveLock = new FileStream(
                lockedPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None);

            await collector.ReconcileAsync().WaitAsync(TimeSpan.FromSeconds(5));

            var lockedCheckpointAfter = await repository.GetCheckpointAsync(lockedPath)
                ?? throw new InvalidOperationException(
                    "Locked source lost its durable checkpoint.");
            var readableCheckpointAfter = await repository.GetCheckpointAsync(readablePath)
                ?? throw new InvalidOperationException(
                    "Readable source lost its durable checkpoint.");
            var diagnostic = (await repository.GetDiagnosticsAsync())
                .Single(item => item.SourceId == "codex-local-jsonl");
            Expect(
                CheckpointsEqual(lockedCheckpointBefore, lockedCheckpointAfter),
                "Reconciliation changed the checkpoint of a still-locked source.");
            Expect(
                readableCheckpointAfter.ByteOffset == new FileInfo(readablePath).Length
                && readableCheckpointAfter.ByteOffset > readableCheckpointBefore.ByteOffset,
                "A locked source stopped reconciliation before a readable change.");
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens)
                    == 20,
                "Readable exact usage was lost or locked-source usage leaked through.");
            Expect(
                diagnostic.State == "degraded"
                && diagnostic.ParseErrors >= 1
                && diagnostic.Message.Contains(
                    "1 unreadable source",
                    StringComparison.Ordinal),
                "The isolated reconciliation sharing violation was not retained as degraded.");
        }
        finally
        {
            exclusiveLock?.Dispose();
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task ReconciliationCompletesEveryBoundedSliceAsync()
    {
        var fixture = CreateFixture();
        var now = DateTimeOffset.UtcNow;
        var sessionPaths = Enumerable.Range(201, 3)
            .Select(index =>
            {
                var sessionId = $"00000000-0000-0000-0000-000000000{index}";
                return (sessionId, path: fixture.SessionPath(sessionId));
            })
            .ToArray();
        foreach (var (sessionId, path) in sessionPaths)
        {
            await File.WriteAllTextAsync(
                path,
                MetaLine(sessionId, now.AddMinutes(-2))
                + "\n"
                + TokenLine(now.AddMinutes(-1), 100)
                + "\n");
        }

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            reconciliationFileLimit: 1);
        try
        {
            await collector.StartAsync();
            foreach (var (_, path) in sessionPaths)
            {
                await File.AppendAllTextAsync(path, TokenLine(now, 110) + "\n");
            }

            await collector.ReconcileAsync();

            Expect(
                await repository.CountAsync("token_samples") == 6,
                "Reconciliation stopped after its first bounded slice.");
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static item => item.TotalTokens) == 30,
                "A later reconciliation slice missed an exact post-observation delta.");
            foreach (var (_, path) in sessionPaths)
            {
                var checkpoint = await repository.GetCheckpointAsync(path);
                Expect(
                    checkpoint?.ByteOffset == new FileInfo(path).Length,
                    "A file beyond the first reconciliation slice was not brought current.");
            }
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task WatcherErrorStormIsCooledAndCoalescedAsync()
    {
        const int cooldownMilliseconds = 250;
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        using var sourceTreeAccess =
            new BlockingCountingSourceTreeAccess(fixture.SessionsRoot);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            sourceTreeAccess: sourceTreeAccess,
            watcherReconciliationCooldownMilliseconds: cooldownMilliseconds);
        RootEnumerationBarrier? first = null;
        RootEnumerationBarrier? second = null;
        RootEnumerationBarrier? third = null;
        try
        {
            await collector.StartAsync();
            await WaitForCollectorColdIndexAsync(
                collector,
                TimeSpan.FromSeconds(5));
            var baseline = sourceTreeAccess.RootFileEnumerations;
            first = sourceTreeAccess.BlockRootFileEnumeration(baseline + 1);
            second = sourceTreeAccess.BlockRootFileEnumeration(baseline + 2);
            third = sourceTreeAccess.BlockRootFileEnumeration(baseline + 3);

            SignalWatcherError(collector);
            await first.Entered.WaitAsync(TimeSpan.FromSeconds(5));
            for (var index = 0; index < 32; index++)
            {
                SignalWatcherError(collector);
            }

            var firstReleasedAt = Stopwatch.GetTimestamp();
            first.Release();
            await second.Entered.WaitAsync(TimeSpan.FromSeconds(5));
            Expect(
                Stopwatch.GetElapsedTime(firstReleasedAt)
                    >= TimeSpan.FromMilliseconds(cooldownMilliseconds - 50),
                "A coalesced watcher reconciliation started without the minimum cooldown.");

            for (var index = 0; index < 32; index++)
            {
                SignalWatcherError(collector);
            }

            var secondReleasedAt = Stopwatch.GetTimestamp();
            second.Release();
            await third.Entered.WaitAsync(TimeSpan.FromSeconds(5));
            Expect(
                Stopwatch.GetElapsedTime(secondReleasedAt)
                    >= TimeSpan.FromMilliseconds(cooldownMilliseconds - 50),
                "The final watcher-error request escaped the cooldown.");

            third.Release();
            await Task.Delay(cooldownMilliseconds * 2);
            Expect(
                sourceTreeAccess.RootFileEnumerations == baseline + 3,
                "A finite watcher-error burst caused extra full-tree reconciliations.");
        }
        finally
        {
            first?.Release();
            second?.Release();
            third?.Release();
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task ColdIndexWaitsAndOmitsContentAsync()
    {
        var fixture = CreateFixture();
        var now = DateTimeOffset.UtcNow;
        var allowColdIndex = false;
        var sessionPaths = Enumerable.Range(301, 3)
            .Select(index =>
            {
                var sessionId = $"00000000-0000-0000-0000-000000000{index}";
                return (sessionId, path: fixture.SessionPath(sessionId));
            })
            .ToArray();
        for (var index = 0; index < sessionPaths.Length; index++)
        {
            var (sessionId, path) = sessionPaths[index];
            await File.WriteAllTextAsync(
                path,
                MetaLine(sessionId, now.AddMinutes(-3))
                + "\n"
                + TokenLine(now.AddMinutes(-2), 100)
                + "\n"
                + MessageLine(now.AddMinutes(-1), $"cold-content-{index}")
                + "\n");
            File.SetLastWriteTimeUtc(path, now.AddMinutes(-index).UtcDateTime);
        }

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 1,
            canRunColdIndex: () => Volatile.Read(ref allowColdIndex));
        try
        {
            await collector.StartAsync();
            await Task.Delay(100);
            Expect(
                await repository.CountAsync("sessions") == 1,
                "Cold indexing ran while its idle gate was closed.");
            Expect(
                await repository.CountAsync("messages") == 1,
                "The warm session did not honor enabled content capture.");

            Volatile.Write(ref allowColdIndex, true);
            await WaitUntilAsync(
                async () => await repository.CountAsync("sessions") == 3,
                TimeSpan.FromSeconds(5));
            Expect(
                await repository.CountAsync("messages") == 1,
                "Lightweight cold indexing retained historical prompt/response content.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task LargeWarmSnapshotDefersFullReplayUntilIdleAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "00000000-0000-0000-0000-000000000303";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        var allowColdIndex = false;
        var continuityProofCalls = 0;
        var initialLines = new List<string>
        {
            MetaLine(sessionId, now.AddMinutes(-3)),
            TokenLine(now.AddMinutes(-2), 100)
        };
        initialLines.AddRange(
            Enumerable.Range(0, 24)
                .Select(index => MessageLine(
                    now.AddMinutes(-1),
                    $"bounded-warm-padding-{index:D2}-"
                    + new string('x', 96))));
        await File.WriteAllTextAsync(
            sessionPath,
            string.Join('\n', initialLines) + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 1,
            canRunColdIndex: () => Volatile.Read(ref allowColdIndex),
            foregroundFullScanMaximumBytes: 512,
            afterReadBeforeContinuityProofAsync: (_, _, _, _) =>
            {
                Interlocked.Increment(ref continuityProofCalls);
                return Task.CompletedTask;
            });
        try
        {
            await collector.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var deferred = await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "The bounded warm snapshot did not publish a checkpoint.");
            Expect(
                deferred.PendingReason == "startup_cold_replay_deferred"
                && deferred.NextTokenOrdinal is null
                && deferred.TokenOrdinalContract == "untrusted"
                && Volatile.Read(ref continuityProofCalls) == 1,
                "A large warm source performed its full ordinal replay on the foreground path.");
            Expect(
                (await repository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens) == 0,
                "The bounded warm snapshot promoted pre-observation tokens to exact usage.");

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now, 125) + "\n");
            await collector.ReconcileAsync();
            var appendedWhileDeferred =
                await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "The deferred checkpoint disappeared after an append.");
            Expect(
                appendedWhileDeferred.PendingReason
                    == "startup_cold_replay_deferred"
                && appendedWhileDeferred.ByteOffset
                    == new FileInfo(sessionPath).Length
                && appendedWhileDeferred.NextTokenOrdinal is null
                && Volatile.Read(ref continuityProofCalls) == 2,
                "A live append either stalled or unsafely upgraded a deferred warm source.");
            Expect(
                (await repository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens) == 0,
                "An append before the cold proof escaped the conservative baseline boundary.");

            Volatile.Write(ref allowColdIndex, true);
            await collector.ColdIndexCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            var proven = await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "The idle cold proof did not retain a checkpoint.");
            Expect(
                proven.PendingReason is null
                && proven.NextTokenOrdinal.HasValue
                && proven.TokenOrdinalContract == "token-envelope-v1",
                "The idle cold replay did not upgrade the deferred source proof.");

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now.AddMinutes(1), 150) + "\n");
            await collector.ReconcileAsync();
            Expect(
                (await repository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens) == 25,
                "The first append after the idle proof was not counted exactly once.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task TrustedRootHistoryResumesDeferredTailWithoutIdleAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "00000000-0000-0000-0000-000000000320";
        const string blockedSessionId = "00000000-0000-0000-0000-000000000321";
        var sessionPath = fixture.SessionPath(sessionId);
        var blockedPath = fixture.SessionPath(blockedSessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-4))
            + "\n"
            + TokenLine(now.AddMinutes(-3), 100)
            + "\n"
            + string.Join(
                "\n",
                Enumerable.Range(0, 2200)
                    .Select(index => MessageLine(
                        now.AddMinutes(-2),
                        $"trusted-history-padding-{index:D4}-"
                        + new string('h', 96))))
            + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var firstColdGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferredCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 2,
            canRunColdIndex: () =>
            {
                firstColdGate.TrySetResult();
                return false;
            },
            foregroundFullScanMaximumBytes: 512);
        HistoryBackfillBatchResult replay;
        HistoryBackfillCheckpoint historyCheckpoint;
        try
        {
            // The cold worker tries trusted resumption before consulting the
            // idle gate. Let that first probe finish without historical proof
            // so this fixture can deterministically persist the provisional
            // tail before a later collector establishes the exact suffix.
            await Task.WhenAll(deferredCollector.StartAsync(), firstColdGate.Task)
                .WaitAsync(TimeSpan.FromSeconds(2));
            var deferred = await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "The deferred-root fixture did not publish a collector checkpoint.");
            Expect(
                deferred.PendingReason == "startup_cold_replay_deferred"
                && deferred.NextTokenOrdinal is null
                && deferred.TokenOrdinalContract == "untrusted",
                "The deferred-root fixture unexpectedly trusted its warm snapshot.");

            var backfill = new CodexHistoryBackfill(
                new CodexEventParser(),
                repository);
            do
            {
                replay = await backfill.RunBatchAsync(
                    new HistoryBackfillOptions
                    {
                        SessionsRoot = fixture.SessionsRoot,
                        Enabled = true,
                        OnlyWhenIdle = false,
                        MinimumFileAge = TimeSpan.Zero
                    },
                    isSystemIdle: true);
            }
            while (replay.Status == HistoryBackfillBatchStatus.Progress);
            historyCheckpoint = (await repository.GetHistoryBackfillCheckpointsAsync())
                .GetValueOrDefault(sessionPath)
                ?? throw new InvalidOperationException(
                    "The trusted-root fixture did not publish a history checkpoint.");
            Expect(
                replay.Status == HistoryBackfillBatchStatus.Complete
                && historyCheckpoint.State == "complete"
                && historyCheckpoint.SequenceTrusted
                && historyCheckpoint.TokenEvents == 1
                && historyCheckpoint.ExactSamples == 1
                && historyCheckpoint.NextTokenOrdinal == 1
                && new FileInfo(sessionPath).Length > 256 * 1024
                && await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 100,
                    isBaseline: false) == 1,
                "The trusted-root fixture did not establish a complete exact history prefix "
                + $"(batch={replay.Status}, state={historyCheckpoint.State}, "
                + $"reason={historyCheckpoint.PendingReason}, "
                + $"events={historyCheckpoint.TokenEvents}, "
                + $"exact={historyCheckpoint.ExactSamples}, "
                + $"next={historyCheckpoint.NextTokenOrdinal}, "
                + $"sessionExact={await CountTokenSampleAsync(fixture.DatabasePath, sessionId, 100, false)})." );

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now.AddMinutes(-1), 150) + "\n");
            await deferredCollector.ReconcileAsync();
            var baselineCheckpoint = await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "The deferred collector lost its checkpoint after the live append.");
            Expect(
                baselineCheckpoint.PendingReason == "startup_cold_replay_deferred"
                && baselineCheckpoint.ByteOffset == new FileInfo(sessionPath).Length
                && baselineCheckpoint.NextTokenOrdinal is null
                && await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 150,
                    isBaseline: true) == 1
                && await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 150,
                    isBaseline: false) == 0,
                "The live suffix did not reproduce the persisted baseline-at-EOF failure shape.");

            var deferredReplay = await backfill.RunBatchAsync(
                new HistoryBackfillOptions
                {
                    SessionsRoot = fixture.SessionsRoot,
                    Enabled = true,
                    OnlyWhenIdle = false,
                    MinimumFileAge = TimeSpan.FromHours(1)
                },
                isSystemIdle: true);
            historyCheckpoint = (await repository.GetHistoryBackfillCheckpointsAsync())
                .GetValueOrDefault(sessionPath)
                ?? throw new InvalidOperationException(
                    "The grown trusted-root fixture lost its history checkpoint.");
            Expect(
                deferredReplay.Status == HistoryBackfillBatchStatus.NoEligibleFiles
                && historyCheckpoint.State == "pending"
                && historyCheckpoint.PendingReason == "source_grew_after_complete"
                && historyCheckpoint.ByteOffset < new FileInfo(sessionPath).Length,
                "The fixture did not retain the same stale trusted history prefix as the formal failure.");
        }
        finally
        {
            await deferredCollector.StopAsync();
        }
        await File.WriteAllTextAsync(
            blockedPath,
            MetaLine(blockedSessionId, now.AddSeconds(-2))
            + "\n"
            + TokenLine(now.AddSeconds(-1), 10)
            + "\n"
            + MessageLine(now, new string('b', 2048))
            + "\n");
        var resumedRepository = await CreateRepositoryAsync(fixture.DatabasePath);
        var resumedCollector = CreateCollector(
            fixture.SessionsRoot,
            resumedRepository,
            enableWatcher: false,
            warmSessionLimit: 2,
            canRunColdIndex: static () => false,
            foregroundFullScanMaximumBytes: 512);
        try
        {
            await resumedCollector.StartAsync().WaitAsync(TimeSpan.FromSeconds(2));
            CollectorCheckpoint? resumed = null;
            await WaitUntilAsync(
                async () =>
                {
                    resumed = await resumedRepository.GetCheckpointAsync(sessionPath);
                    return resumed?.PendingReason is null
                           && resumed?.NextTokenOrdinal == 2;
                },
                TimeSpan.FromSeconds(2));
            var resumedCheckpoint = resumed
                ?? throw new InvalidOperationException(
                    "The trusted history prefix did not retain a collector checkpoint.");
            Expect(
                resumedCheckpoint.PendingReason is null
                && resumedCheckpoint.ByteOffset == new FileInfo(sessionPath).Length
                && resumedCheckpoint.NextTokenOrdinal == 2
                && resumedCheckpoint.TokenOrdinalContract == "token-envelope-v1",
                "A trusted root history prefix did not resume the live tail before the idle gate.");
            Expect(
                await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 150,
                    isBaseline: false) == 1
                && await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 150,
                    isBaseline: true) == 1
                && (await resumedRepository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens) == 150,
                "The resumed root suffix did not retain its baseline evidence while "
                + "entering canonical exact usage exactly once.");
            Expect(
                !resumedCollector.ColdIndexCompletion.IsCompleted,
                "A later unrelated untrusted source did not remain behind the idle gate "
                + $"(blockedLength={new FileInfo(blockedPath).Length}, "
                + $"blockedReason={(await resumedRepository.GetCheckpointAsync(blockedPath))?.PendingReason}, "
                + $"blockedNext={(await resumedRepository.GetCheckpointAsync(blockedPath))?.NextTokenOrdinal}).");
        }
        finally
        {
            await resumedCollector.StopAsync();
        }

        await File.AppendAllTextAsync(
            sessionPath,
            TokenLine(now, 175) + "\n");
        var finalRepository = await CreateRepositoryAsync(fixture.DatabasePath);
        await using var finalCollector = CreateCollector(
            fixture.SessionsRoot,
            finalRepository,
            enableWatcher: false,
            warmSessionLimit: 2,
            canRunColdIndex: static () => false,
            foregroundFullScanMaximumBytes: 512);
        await finalCollector.StartAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(
            async () => (await finalRepository.GetCheckpointAsync(sessionPath))
                ?.NextTokenOrdinal == 3,
            TimeSpan.FromSeconds(2));
        var finalCheckpoint = await finalRepository.GetCheckpointAsync(sessionPath);
        var finalSessionExact = await CountTokenSampleAsync(
            fixture.DatabasePath,
            sessionId,
            totalTokens: 175,
            isBaseline: false);
        Expect(
            finalSessionExact == 1
            && finalCheckpoint?.NextTokenOrdinal == 3
            && finalCheckpoint.TokenOrdinalContract == "token-envelope-v1"
            && await CountTokenSampleAsync(
                fixture.DatabasePath,
                sessionId,
                totalTokens: 150,
                isBaseline: true) == 1
            && (await finalRepository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens) == 175,
            "Restart duplicated or stranded an append after the trusted history resume "
            + $"(sessionExact={finalSessionExact}, offset={finalCheckpoint?.ByteOffset}, "
            + $"next={finalCheckpoint?.NextTokenOrdinal}, "
            + $"contract={finalCheckpoint?.TokenOrdinalContract}, "
            + $"reason={finalCheckpoint?.PendingReason}).");
        await finalCollector.StopAsync();
        Cleanup(fixture.Root);
    }

    public static async Task ForkHistoryCannotResumeDeferredTailAsRootAsync()
    {
        var fixture = CreateFixture();
        const string parentId = "00000000-0000-0000-0000-000000000322";
        const string childId = "00000000-0000-0000-0000-000000000323";
        var childPath = fixture.SessionPath(childId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            childPath,
            ForkMetaLine(childId, parentId, now.AddMinutes(-3))
            + "\n"
            + TokenLine(now.AddMinutes(-2), 100)
            + "\n"
            + string.Join(
                "\n",
                Enumerable.Range(0, 2200)
                    .Select(index => MessageLine(
                        now.AddMinutes(-1),
                        $"fork-history-padding-{index:D4}-"
                        + new string('f', 96))))
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var initial = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 1,
            canRunColdIndex: static () => false,
            foregroundFullScanMaximumBytes: 512);
        try
        {
            await initial.StartAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            await initial.StopAsync();
        }

        var child = (await repository.GetSessionsAsync(10))
            .Single(session => session.SessionId == childId);
        var file = new FileInfo(childPath);
        var fakeTotal = new TokenUsage(100, 0, 0, 0, 0, 100);
        await repository.UpsertHistoryBackfillCheckpointAsync(
            new HistoryBackfillCheckpoint(
                childPath,
                file.Length,
                file.Length,
                file.LastWriteTimeUtc,
                "complete",
                null,
                childId,
                fakeTotal,
                true,
                1,
                1,
                0,
                0,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                1,
                CodexSemanticContract.TokenOrdinalContractId));
        await repository.UpsertHistoryTokenFingerprintsAsync(
            [new HistoryTokenFingerprint(childPath, 0, fakeTotal, fakeTotal, 1000)]);
        await repository.UpsertSourceContinuityMarkerAsync(
            new SourceContinuityMarker(
                "history",
                childPath,
                file.Length,
                await SourceContinuityFingerprint.ComputeAsync(
                    childPath,
                    file.Length),
                DateTimeOffset.UtcNow));
        Expect(
            child.ParentSessionId == parentId
            && child.SessionKind == "fork",
            "The fork rejection fixture lost its persisted parent lineage.");

        await File.AppendAllTextAsync(
            childPath,
            TokenLine(now, 125) + "\n");
        var restartedRepository = await CreateRepositoryAsync(fixture.DatabasePath);
        await using var restarted = CreateCollector(
            fixture.SessionsRoot,
            restartedRepository,
            enableWatcher: false,
            warmSessionLimit: 1,
            canRunColdIndex: static () => false,
            foregroundFullScanMaximumBytes: 512);
        await restarted.StartAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(100);
        var checkpoint = await restartedRepository.GetCheckpointAsync(childPath);
        Expect(
            checkpoint?.PendingReason == "startup_cold_replay_deferred"
            && checkpoint.NextTokenOrdinal is null
            && checkpoint.TokenOrdinalContract == "untrusted"
            && await CountTokenSampleAsync(
                fixture.DatabasePath,
                childId,
                totalTokens: 125,
                isBaseline: false) == 0,
            "A fork history checkpoint was incorrectly admitted as a trusted root live prefix.");
        await restarted.StopAsync();
        Cleanup(fixture.Root);
    }

    public static async Task ChangedColdCheckpointWaitsBeforeContinuityReadAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "00000000-0000-0000-0000-000000000302";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-2))
            + "\n"
            + TokenLine(now.AddMinutes(-1), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var initialCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await initialCollector.StartAsync();
        }
        finally
        {
            await initialCollector.StopAsync();
        }

        File.SetLastWriteTimeUtc(sessionPath, now.UtcDateTime);
        var allowColdIndex = false;
        var restartedCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 0,
            canRunColdIndex: () => Volatile.Read(ref allowColdIndex));
        try
        {
            using (var exclusiveSourceLock = new FileStream(
                       sessionPath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.None))
            {
                await restartedCollector.StartAsync();
                await Task.Delay(150);
                Expect(
                    !restartedCollector.ColdIndexCompletion.IsCompleted,
                    "Cold continuity verification opened a changed source before the idle gate.");
            }

            Volatile.Write(ref allowColdIndex, true);
            await restartedCollector.ColdIndexCompletion.WaitAsync(
                TimeSpan.FromSeconds(5));
            var checkpoint = await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "The gated cold verification did not retain a checkpoint.");
            Expect(
                checkpoint.PendingReason is null
                && checkpoint.ByteOffset == new FileInfo(sessionPath).Length,
                "The gated cold verification did not complete after permission was granted.");
        }
        finally
        {
            await restartedCollector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task DeferredSourceLifecycleWaitsForColdPermissionAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var now = DateTimeOffset.UtcNow;
        var missingPath = fixture.SessionPath(
            "00000000-0000-0000-0000-000000000301");
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = "00000000-0000-0000-0000-000000000301",
                SourcePath = missingPath,
                SessionKind = "subagent",
                ThreadSource = "subagent",
                LastEventAt = now.AddDays(-8),
                Coverage = "fork_partial",
                Provenance = ProvenanceGrade.LocalExact
            });
        var allowColdIndex = false;
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 0,
            canRunColdIndex: () => Volatile.Read(ref allowColdIndex),
            deferSourceLifecycleUntilColdIndex: true);
        try
        {
            await collector.StartAsync();
            await Task.Delay(150);
            var beforePermission = await ReadSourceLifecycleAsync(
                fixture.DatabasePath,
                missingPath);
            Expect(
                beforePermission.State == "present"
                && !collector.ColdIndexCompletion.IsCompleted,
                "Deferred lifecycle maintenance ran on the foreground startup path.");

            Volatile.Write(ref allowColdIndex, true);
            await collector.ColdIndexCompletion.WaitAsync(TimeSpan.FromSeconds(5));
            var afterPermission = await ReadSourceLifecycleAsync(
                fixture.DatabasePath,
                missingPath);
            Expect(
                afterPermission.State == "missing"
                && afterPermission.ConsecutiveMissingScans == 1,
                "Deferred lifecycle maintenance did not run after cold permission.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task CompleteColdCheckpointRestartsCoveredAndRestoresAnchorAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "00000000-0000-0000-0000-000000000304";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-2))
            + "\n"
            + TokenLine(now.AddMinutes(-1), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var initialCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await initialCollector.StartAsync();
        }
        finally
        {
            await initialCollector.StopAsync();
        }

        var checkpointBeforeRestart = await repository.GetCheckpointAsync(sessionPath)
            ?? throw new InvalidOperationException("Initial checkpoint was not created.");
        var continuityBeforeRestart = await repository.GetSourceContinuityMarkerAsync(
            "collector",
            sessionPath)
            ?? throw new InvalidOperationException("Initial continuity proof was not created.");
        Expect(
            checkpointBeforeRestart.PendingReason is null
            && checkpointBeforeRestart.ByteOffset == new FileInfo(sessionPath).Length
            && continuityBeforeRestart.ByteOffset == checkpointBeforeRestart.ByteOffset
            && (await repository.GetSessionsAsync(10))
                .Any(item => item.SessionId == sessionId),
            "The restart fixture did not contain a complete checkpoint, continuity proof, and session.");
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 0,
            "The restart fixture unexpectedly contained exact token history.");

        var restartedCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 0,
            canRunColdIndex: static () => false);
        try
        {
            await using (var stableSourceLock = new FileStream(
                             sessionPath,
                             FileMode.Open,
                             FileAccess.Read,
                             FileShare.None))
            {
                await restartedCollector.StartAsync().WaitAsync(TimeSpan.FromSeconds(2));
                await WaitUntilAsync(
                    async () =>
                    {
                        var diagnostic = (await repository.GetDiagnosticsAsync())
                            .Single(item => item.SourceId == "codex-local-jsonl");
                        return diagnostic.CoveragePercent == 100;
                    },
                    TimeSpan.FromSeconds(2));
                var checkpointAfterRestart =
                    await repository.GetCheckpointAsync(sessionPath);
                Expect(
                    checkpointAfterRestart == checkpointBeforeRestart,
                    "Fast checkpoint reuse changed the durable accounting boundary.");
                Expect(
                    await repository.GetSourceContinuityMarkerAsync(
                        "collector",
                        sessionPath) == continuityBeforeRestart,
                    "Fast checkpoint reuse changed the continuity proof.");
                Expect(
                    stableSourceLock.Length == checkpointBeforeRestart.FileLength,
                    "Fast checkpoint reuse did not retain the stable source generation.");
            }

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now, 125) + "\n");
            await restartedCollector.ReconcileAsync().WaitAsync(TimeSpan.FromSeconds(2));

            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 25,
                "The first appended token did not use the pre-restart checkpoint anchor.");
            Expect(
                await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 125,
                    isBaseline: false) == 1,
                "The first appended token was not persisted as one exact observation.");
            Expect(
                await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 125,
                    isBaseline: true) == 0,
                "The first appended token was incorrectly rebased as a baseline.");
            var checkpointAfterAppend = await repository.GetCheckpointAsync(sessionPath);
            Expect(
                checkpointAfterAppend is not null
                && checkpointAfterAppend.PendingReason is null
                && checkpointAfterAppend.ByteOffset == new FileInfo(sessionPath).Length,
                "The appended token did not advance the reused checkpoint to EOF.");
        }
        finally
        {
            await restartedCollector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task VerifiedEarlierPagesResumeWithoutReplayAsync()
    {
        const string id = "00000000-0000-0000-0000-000000000307";
        foreach (var first in new[] { id, id + "_00000000-0000-0000-0000-000000000308" })
        {
            var fixture = CreateFixture();
            try
            {
                var older = fixture.SessionPath(first);
                var newer = fixture.SessionPath(id + "_00000000-0000-0000-0000-000000000309");
                var at = DateTimeOffset.UtcNow.AddMinutes(-10);
                var repository = await CreateRepositoryAsync(fixture.DatabasePath);
                var rebuilds = 0;
                async Task Restart(bool appendWhileRunning = false)
                {
                    await using var collector = CreateCollector(fixture.SessionsRoot, repository,
                        enableWatcher: false, warmSessionLimit: 1,
                        afterReadBeforeContinuityProofAsync: (file, start, end, _) =>
                        {
                            if (file.Equals(older, StringComparison.OrdinalIgnoreCase) && start == 0 && end > 0)
                                rebuilds++;
                            return Task.CompletedTask;
                        });
                    await collector.StartAsync();
                    await collector.ColdIndexCompletion;
                    if (appendWhileRunning)
                    {
                        await File.AppendAllTextAsync(older, TokenLine(at.AddSeconds(3), 125) + "\n");
                        File.SetLastWriteTimeUtc(older, at.AddSeconds(3).UtcDateTime);
                        await collector.ReconcileAsync();
                        await collector.ReconcileAsync();
                    }
                    await collector.StopAsync();
                }

                await File.WriteAllLinesAsync(older, [MetaLine(id, at), TokenLine(at.AddSeconds(1), 100)]);
                File.SetLastWriteTimeUtc(older, at.AddSeconds(2).UtcDateTime);
                await Restart();
                await File.WriteAllLinesAsync(newer, [MetaLine(id, at.AddSeconds(4)), TokenLine(at.AddSeconds(5), 150)]);
                File.SetLastWriteTimeUtc(newer, at.AddSeconds(6).UtcDateTime);
                await Restart();
                Expect(await repository.GetSessionSourcePathAsync("codex", id) == newer,
                    "A later page must own the single current session row.");
                var before = await repository.GetCheckpointAsync(older);
                var proof = await repository.GetSourceContinuityMarkerAsync("collector", older);
                rebuilds = 0;
                await Restart();
                Expect(rebuilds == 0 && before is not null && before == await repository.GetCheckpointAsync(older)
                       && proof is not null && proof == await repository.GetSourceContinuityMarkerAsync("collector", older),
                    "A complete earlier page was unnecessarily reindexed or republished.");

                await Restart(appendWhileRunning: true);
                Expect((await repository.GetHistoryAsync(24)).Sum(p => p.TotalTokens) == 25
                       && (await repository.GetCheckpointAsync(older))?.ByteOffset == new FileInfo(older).Length,
                    "A late append to an older page must still count exactly once.");

                // Same name, length and last write time are insufficient.
                var stamp = File.GetLastWriteTimeUtc(older);
                var original = await File.ReadAllTextAsync(older);
                var changed = original.Replace("1.2.3", "1.2.4", StringComparison.Ordinal);
                Expect(changed != original, "The rewrite fixture needs distinct content.");
                await File.WriteAllTextAsync(older, changed);
                File.SetLastWriteTimeUtc(older, stamp);
                rebuilds = 0;
                await Restart();
                Expect(rebuilds > 0, "A changed older page was treated as an unchanged checkpoint.");
            }
            finally
            {
                Cleanup(fixture.Root);
            }
        }
    }

    public static async Task InvalidCompletedOrdinalCheckpointRepairsBeforeAppendAsync()
    {
        var cases = new[]
        {
            (Name: "null ordinal", NextTokenOrdinal: (long?)null, Contract: "token-envelope-v1"),
            (Name: "negative ordinal", NextTokenOrdinal: (long?)-1, Contract: "token-envelope-v1"),
            (Name: "untrusted contract", NextTokenOrdinal: (long?)1, Contract: "untrusted")
        };
        for (var caseIndex = 0; caseIndex < cases.Length; caseIndex++)
        {
            var invalid = cases[caseIndex];
            var fixture = CreateFixture();
            var sessionId =
                $"00000000-0000-0000-0000-00000000031{caseIndex}";
            var sessionPath = fixture.SessionPath(sessionId);
            var now = DateTimeOffset.UtcNow.AddMinutes(caseIndex);
            await File.WriteAllTextAsync(
                sessionPath,
                MetaLine(sessionId, now.AddMinutes(-2))
                + "\n"
                + TokenLine(now.AddMinutes(-1), 100)
                + "\n");

            var repository = await CreateRepositoryAsync(fixture.DatabasePath);
            var initialCollector = CreateCollector(
                fixture.SessionsRoot,
                repository,
                enableWatcher: false);
            try
            {
                await initialCollector.StartAsync();
            }
            finally
            {
                await initialCollector.StopAsync();
            }

            var valid = await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    $"{invalid.Name}: initial checkpoint was not created.");
            Expect(
                valid.NextTokenOrdinal == 1
                && valid.TokenOrdinalContract == "token-envelope-v1",
                $"{invalid.Name}: fixture did not establish a valid ordinal checkpoint.");
            await repository.UpsertCheckpointAsync(
                valid with
                {
                    NextTokenOrdinal = invalid.NextTokenOrdinal,
                    TokenOrdinalContract = invalid.Contract,
                    UpdatedAt = DateTimeOffset.UtcNow
                });

            var restartedRepository =
                await CreateRepositoryAsync(fixture.DatabasePath);
            var restartedCollector = CreateCollector(
                fixture.SessionsRoot,
                restartedRepository,
                enableWatcher: false);
            try
            {
                await restartedCollector.StartAsync();
                var repaired =
                    await restartedRepository.GetCheckpointAsync(sessionPath);
                Expect(
                    repaired?.NextTokenOrdinal == 1
                    && repaired.TokenOrdinalContract == "token-envelope-v1"
                    && repaired.ByteOffset == new FileInfo(sessionPath).Length,
                    $"{invalid.Name}: restart reused an invalid completed ordinal checkpoint.");

                await File.AppendAllTextAsync(
                    sessionPath,
                    TokenLine(now, 125) + "\n");
                await restartedCollector.ReconcileAsync();

                Expect(
                    (await restartedRepository.GetHistoryAsync(24))
                        .Sum(static point => point.TotalTokens) == 25,
                    $"{invalid.Name}: repaired restart did not preserve the exact append delta.");
                Expect(
                    await CountTokenSampleAsync(
                        fixture.DatabasePath,
                        sessionId,
                        totalTokens: 125,
                        isBaseline: false) == 1
                    && await CountTokenSampleAsync(
                        fixture.DatabasePath,
                        sessionId,
                        totalTokens: 125,
                        isBaseline: true) == 0,
                    $"{invalid.Name}: post-repair append was not one exact observation.");
                var afterAppend =
                    await restartedRepository.GetCheckpointAsync(sessionPath);
                Expect(
                    afterAppend?.NextTokenOrdinal == 2
                    && afterAppend.TokenOrdinalContract == "token-envelope-v1",
                    $"{invalid.Name}: exact append did not advance the repaired ordinal.");
            }
            finally
            {
                await restartedCollector.StopAsync();
                Cleanup(fixture.Root);
            }
        }
    }

    public static async Task UntrustedCompletedOrdinalCheckpointDefersColdReplayAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "00000000-0000-0000-0000-000000000319";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-2))
            + "\n"
            + TokenLine(now.AddMinutes(-1), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var initialCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await initialCollector.StartAsync();
        }
        finally
        {
            await initialCollector.StopAsync();
        }

        var valid = await repository.GetCheckpointAsync(sessionPath)
            ?? throw new InvalidOperationException(
                "Initial untrusted-defer checkpoint was not created.");
        await repository.UpsertCheckpointAsync(
            valid with
            {
                NextTokenOrdinal = null,
                TokenOrdinalContract = "untrusted",
                UpdatedAt = DateTimeOffset.UtcNow
            });

        var restartedRepository =
            await CreateRepositoryAsync(fixture.DatabasePath);
        var restartedCollector = CreateCollector(
            fixture.SessionsRoot,
            restartedRepository,
            enableWatcher: false,
            warmSessionLimit: 0,
            canRunColdIndex: static () => false);
        try
        {
            await using (var stableSourceLock = new FileStream(
                             sessionPath,
                             FileMode.Open,
                             FileAccess.Read,
                             FileShare.None))
            {
                await restartedCollector.StartAsync()
                    .WaitAsync(TimeSpan.FromSeconds(2));
            }

            var deferred =
                await restartedRepository.GetCheckpointAsync(sessionPath);
            Expect(
                deferred is not null
                && deferred.NextTokenOrdinal is null
                && deferred.TokenOrdinalContract == "untrusted"
                && deferred.ByteOffset == new FileInfo(sessionPath).Length,
                "Unchanged untrusted cold source was reread or promoted at startup.");

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now, 125) + "\n");
            await restartedCollector.ReconcileAsync();

            Expect(
                (await restartedRepository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens) == 0,
                "Ambiguous untrusted append was incorrectly promoted to exact.");
            Expect(
                await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 125,
                    isBaseline: true) == 1
                && await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 125,
                    isBaseline: false) == 0,
                "Ambiguous untrusted append did not remain one conservative baseline.");
            var afterAppend =
                await restartedRepository.GetCheckpointAsync(sessionPath);
            Expect(
                afterAppend is not null
                && afterAppend.ByteOffset == new FileInfo(sessionPath).Length
                && afterAppend.NextTokenOrdinal is null
                && afterAppend.TokenOrdinalContract == "untrusted",
                "Ambiguous untrusted append did not advance its conservative checkpoint.");
        }
        finally
        {
            await restartedCollector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task ReusedForkCheckpointsRestoreExactChildDeltasAsync()
    {
        var fixture = CreateFixture();
        const string forkParentId = "00000000-0000-0000-0000-000000000305";
        const string forkId = "00000000-0000-0000-0000-000000000306";
        const string subAgentParentId = "00000000-0000-0000-0000-000000000307";
        const string subAgentId = "00000000-0000-0000-0000-000000000308";
        var forkPath = fixture.SessionPath(forkId);
        var subAgentPath = fixture.SessionPath(subAgentId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            forkPath,
            ForkMetaLine(forkId, forkParentId, now.AddMinutes(-4))
            + "\n"
            + TokenLine(now.AddMinutes(-3), 100)
            + "\n");
        await File.WriteAllTextAsync(
            subAgentPath,
            SubAgentMetaLine(
                subAgentId,
                subAgentParentId,
                now.AddMinutes(-2),
                "reused-child",
                "/root/reused_child")
            + "\n"
            + TokenLine(now.AddMinutes(-1), 200)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var initialCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await initialCollector.StartAsync();
        }
        finally
        {
            await initialCollector.StopAsync();
        }

        var forkCheckpoint = await repository.GetCheckpointAsync(forkPath)
            ?? throw new InvalidOperationException("Initial fork checkpoint was not created.");
        var subAgentCheckpoint = await repository.GetCheckpointAsync(subAgentPath)
            ?? throw new InvalidOperationException("Initial sub-agent checkpoint was not created.");
        var forkContinuity = await repository.GetSourceContinuityMarkerAsync(
            "collector",
            forkPath)
            ?? throw new InvalidOperationException("Initial fork continuity proof was not created.");
        var subAgentContinuity = await repository.GetSourceContinuityMarkerAsync(
            "collector",
            subAgentPath)
            ?? throw new InvalidOperationException(
                "Initial sub-agent continuity proof was not created.");
        var initialSessions = await repository.GetSessionsAsync(20);
        Expect(
            initialSessions.All(
                item => item.SessionId is not (forkParentId or subAgentParentId)),
            "The missing-parent fixture unexpectedly supplied a reusable parent anchor.");
        Expect(
            initialSessions.Single(item => item.SessionId == forkId).Coverage == "fork_partial"
            && initialSessions.Single(item => item.SessionId == subAgentId).Coverage
                == "fork_partial",
            "The fork restart fixture did not begin with conservative partial coverage.");
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 0,
            "The fork restart fixture unexpectedly contained exact child history.");

        var restartedCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 0,
            canRunColdIndex: static () => false);
        try
        {
            await restartedCollector.StartAsync().WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(
                async () => (await repository.GetDiagnosticsAsync())
                    .Single(item => item.SourceId == "codex-local-jsonl")
                    .CoveragePercent == 100,
                TimeSpan.FromSeconds(2));
            Expect(
                await repository.GetCheckpointAsync(forkPath) == forkCheckpoint
                && await repository.GetCheckpointAsync(subAgentPath) == subAgentCheckpoint
                && await repository.GetSourceContinuityMarkerAsync("collector", forkPath)
                    == forkContinuity
                && await repository.GetSourceContinuityMarkerAsync("collector", subAgentPath)
                    == subAgentContinuity,
                "Fast fork reuse changed a durable checkpoint or continuity proof.");

            await File.AppendAllTextAsync(
                forkPath,
                TokenLine(now, 115) + "\n");
            await File.AppendAllTextAsync(
                subAgentPath,
                TokenLine(now.AddSeconds(1), 225) + "\n");
            await restartedCollector.ReconcileAsync().WaitAsync(TimeSpan.FromSeconds(2));

            var exactAfterAppend = await ReadCurrentExactRowsAsync(fixture.DatabasePath);
            Expect(
                exactAfterAppend.Count == 2
                && exactAfterAppend.Values.Sum(static row => row.DeltaTotalTokens) == 40
                && exactAfterAppend.Values.Count(
                    static row => row.DeltaTotalTokens == 15) == 1
                && exactAfterAppend.Values.Count(
                    static row => row.DeltaTotalTokens == 25) == 1,
                "Reused fork checkpoints did not restore exact child-local deltas.");
            var appendedSessions = await repository.GetSessionsAsync(20);
            var appendedFork = appendedSessions.Single(item => item.SessionId == forkId);
            var appendedSubAgent = appendedSessions.Single(item => item.SessionId == subAgentId);
            Expect(
                appendedFork.SessionKind == "fork"
                && appendedFork.Coverage == "fork_partial"
                && appendedSubAgent.SessionKind == "subagent"
                && appendedSubAgent.Coverage == "fork_partial",
                "A trusted append boundary incorrectly promoted historical fork coverage.");
        }
        finally
        {
            await restartedCollector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task MissingReusedTokenAnchorRebasesThenRecoversAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "00000000-0000-0000-0000-000000000309";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-4))
            + "\n"
            + TokenLine(now.AddMinutes(-3), 100)
            + "\n"
            + IgnoredLine(now.AddMinutes(-2), 'r', 4 * 1024)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var initialCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            initialTailBytes: 128,
            maximumTailBytes: 512);
        try
        {
            await initialCollector.StartAsync();
        }
        finally
        {
            await initialCollector.StopAsync();
        }

        var restartedCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 0,
            canRunColdIndex: static () => false,
            initialTailBytes: 128,
            maximumTailBytes: 512);
        try
        {
            await restartedCollector.StartAsync().WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(
                async () => (await repository.GetDiagnosticsAsync())
                    .Single(item => item.SourceId == "codex-local-jsonl")
                    .CoveragePercent == 100,
                TimeSpan.FromSeconds(2));

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now.AddMinutes(-1), 125) + "\n");
            await restartedCollector.ReconcileAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Expect(
                (await ReadCurrentExactRowsAsync(fixture.DatabasePath)).Count == 0,
                "An unproven reused token anchor produced an unsafe exact delta.");
            Expect(
                await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 125,
                    isBaseline: true) == 1,
                "The first append without a bounded checkpoint-tail token was not rebased.");
            var degraded = (await repository.GetDiagnosticsAsync())
                .Single(item => item.SourceId == "codex-local-jsonl");
            var missingAnchorWasExposed =
                degraded.State == "degraded"
                && degraded.Message.Contains(
                    "could not be re-proven",
                    StringComparison.Ordinal);

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now, 150) + "\n");
            await restartedCollector.ReconcileAsync().WaitAsync(TimeSpan.FromSeconds(2));
            var exactAfterRecovery = await ReadCurrentExactRowsAsync(fixture.DatabasePath);
            var recoveredExactly =
                exactAfterRecovery.Count == 1
                && exactAfterRecovery.Values.Single().DeltaTotalTokens == 25;
            Expect(
                recoveredExactly && missingAnchorWasExposed,
                "The missing durable token anchor was not exposed as degraded, or exact "
                + "accounting did not recover after the conservative one-time rebase: "
                + $"degraded={missingAnchorWasExposed}, exact={recoveredExactly}, "
                + $"exactRows={exactAfterRecovery.Count}, "
                + $"delta={exactAfterRecovery.Values.Sum(static row => row.DeltaTotalTokens)}.");
        }
        finally
        {
            await restartedCollector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task ConcurrentSessionUpdatesStayMonotonicAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        var sourcePath = fixture.SessionPath("00000000-0000-0000-0000-000000000104");
        var now = DateTimeOffset.UtcNow;
        try
        {
            await ingestor.IngestCodexLineAsync(
                sourcePath,
                TokenLine(now.AddMinutes(-4), 100),
                false,
                true,
                "tail_snapshot",
                tokenOrdinal: 0);

            var newer = ingestor.IngestCodexLineAsync(
                sourcePath,
                TokenLine(now.AddMinutes(-2), 120),
                false,
                false,
                "live_exact",
                tokenOrdinal: 2);
            var stale = ingestor.IngestCodexLineAsync(
                sourcePath,
                TokenLine(now.AddMinutes(-3), 110),
                false,
                false,
                "live_exact",
                tokenOrdinal: 1);
            await Task.WhenAll(newer, stale);
            await ingestor.IngestCodexLineAsync(
                sourcePath,
                TokenLine(now.AddMinutes(-1), 130),
                false,
                false,
                "live_exact",
                tokenOrdinal: 3);

            var history = await repository.GetHistoryAsync(24);
            Expect(
                history.Sum(static item => item.TotalTokens) == 30,
                "Concurrent stale state rewrote the delta anchor or double-counted cumulative usage.");
            Expect(
                ingestor.GetSessionSnapshot(sourcePath)?.TotalUsage.ReportedTotalTokens == 130,
                "Concurrent mutation regressed the session total.");
        }
        finally
        {
            Cleanup(fixture.Root);
        }
    }

    public static async Task SnapshotAndReconciliationShareOnePathGateAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000105";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        var lines = new List<string>
        {
            MetaLine(sessionId, now.AddMinutes(-3)),
            TokenLine(now.AddMinutes(-2), 100)
        };
        for (var index = 0; index < 800; index++)
        {
            lines.Add(ToolLine(now.AddMinutes(-2).AddMilliseconds(index), index));
        }

        await File.WriteAllTextAsync(sessionPath, string.Join("\n", lines) + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            var start = collector.StartAsync();
            await WaitUntilAsync(
                async () => await repository.CountAsync("token_samples") == 1,
                TimeSpan.FromSeconds(5));
            await File.AppendAllTextAsync(sessionPath, TokenLine(now.AddMinutes(-1), 120) + "\n");
            var reconciliation = collector.ReconcileAsync();
            await Task.WhenAll(start, reconciliation);

            Expect(
                await repository.CountAsync("token_samples") == 2,
                "A line appended inside the snapshot window was skipped or duplicated.");
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static item => item.TotalTokens) == 20,
                "Concurrent snapshot/reconciliation changed the fixed-boundary baseline contract.");
            var checkpoint = await repository.GetCheckpointAsync(sessionPath);
            Expect(
                checkpoint?.ByteOffset == new FileInfo(sessionPath).Length,
                "Concurrent collectors regressed the per-file checkpoint.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task WatcherAndReconciliationPublishOneLogicalExactEventAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "41000000-0000-0000-0000-000000000118";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-3))
            + "\n"
            + TokenLine(now.AddMinutes(-2), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var hookEntered = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHook = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var hookArmed = 0;
        var hookCalls = 0;
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            afterReadBeforeContinuityProofAsync: async (
                path,
                startOffset,
                _,
                cancellationToken) =>
            {
                if (startOffset == 0
                    || !string.Equals(
                        Path.GetFullPath(path),
                        Path.GetFullPath(sessionPath),
                        StringComparison.OrdinalIgnoreCase)
                    || Interlocked.CompareExchange(ref hookArmed, 0, 1) != 1)
                {
                    return;
                }

                Interlocked.Increment(ref hookCalls);
                hookEntered.TrySetResult(null);
                await releaseHook.Task.WaitAsync(cancellationToken);
            });
        Task? reconciliation = null;
        try
        {
            await collector.StartAsync();
            var baselineCheckpoint =
                await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "The watcher/reconciliation fixture has no baseline checkpoint.");

            Volatile.Write(ref hookArmed, 1);
            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now.AddMinutes(-1), 120) + "\n");
            QueueCollectorChange(collector, sessionPath);
            await hookEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            reconciliation = collector.ReconcileAsync();
            await Task.Delay(50);
            Expect(
                !reconciliation.IsCompleted,
                "Reconciliation did not overlap the watcher worker held at the same source boundary.");

            releaseHook.TrySetResult(null);
            await reconciliation.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(
                async () =>
                {
                    var checkpoint = await repository.GetCheckpointAsync(sessionPath);
                    return checkpoint?.ByteOffset == new FileInfo(sessionPath).Length;
                },
                TimeSpan.FromSeconds(5));

            var eof = new FileInfo(sessionPath).Length;
            var checkpoint =
                await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "The concurrent collector boundary has no checkpoint.");
            var marker =
                await repository.GetSourceContinuityMarkerAsync(
                    "collector",
                    sessionPath)
                ?? throw new InvalidOperationException(
                    "The concurrent collector boundary has no continuity marker.");
            var oracle = await ReadLogicalTokenOracleAsync(
                fixture.DatabasePath,
                sessionId);
            Expect(
                hookCalls == 1
                && oracle.Rows == 2
                && oracle.DistinctLogicalKeys == 2
                && oracle.Baselines == 1
                && oracle.ExactRows == 1
                && oracle.ExactDeltaTokens == 20
                && oracle.MinimumOrdinal == 0
                && oracle.MaximumOrdinal == 1,
                $"Watcher/reconciliation overlap did not publish one logical exact event: {oracle}.");
            Expect(
                await CountLogicalTokenConflictsAsync(fixture.DatabasePath) == 0,
                "Watcher/reconciliation overlap created a semantic conflict.");
            Expect(
                checkpoint.ByteOffset == eof
                && checkpoint.FileLength == eof
                && checkpoint.NextTokenOrdinal == 2
                && checkpoint.TokenOrdinalContract == "token-envelope-v1"
                && marker.ByteOffset == eof,
                "Watcher/reconciliation overlap did not publish checkpoint and marker at EOF.");
            var verification = await SourceContinuityFingerprint.VerifyAsync(
                sessionPath,
                marker.ByteOffset,
                marker.Fingerprint,
                verifyAllBlocks: true);
            Expect(
                verification.IsMatch,
                "The concurrent watcher/reconciliation marker does not prove the EOF generation.");
            Expect(
                baselineCheckpoint.ByteOffset < checkpoint.ByteOffset,
                "The concurrent append did not advance beyond the baseline boundary.");
        }
        finally
        {
            releaseHook.TrySetResult(null);
            if (reconciliation is not null)
            {
                try
                {
                    await reconciliation.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch
                {
                    // The primary assertion reports the failure; stopping the
                    // isolated collector must not leave the hook blocked.
                }
            }

            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task LegacySubAgentWithoutParentIsLineagePartialAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000105";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        var legacyMetadata = JsonSerializer.Serialize(
            new
            {
                timestamp = now.AddMinutes(-1),
                type = "session_meta",
                payload = new
                {
                    id = sessionId,
                    cwd = @"C:\workspace\legacy-subagent",
                    cli_version = "legacy-parentless",
                    thread_source = "subagent"
                }
            });
        await File.WriteAllTextAsync(
            sessionPath,
            legacyMetadata + "\n" + TokenLine(now, 100) + "\n");

        var parsed = new CodexEventParser().Parse(
            sessionPath,
            legacyMetadata,
            includeContent: false);
        Expect(
            parsed?.CompatibilityWarnings.Count == 1
            && parsed.CompatibilityWarnings[0].FieldPath == "payload.forked_from_id"
            && !parsed.CompatibilityWarnings[0].DegradesCompatibility,
            "A known parentless sub-agent was still classified as schema drift.");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var diagnostics = await repository.GetDiagnosticsAsync();
            var compatibility = diagnostics.Single(
                static item => item.SourceId == "codex-schema-compatibility");
            var lineage = diagnostics.Single(
                static item => item.SourceId == "codex-fork-lineage");
            var session = (await repository.GetSessionsAsync(10))
                .Single(item => item.SessionId == sessionId);
            Expect(
                compatibility.State == "healthy"
                && compatibility.ParseErrors == 0,
                "A lineage-only limitation degraded schema compatibility.");
            Expect(
                lineage.State == "partial"
                && lineage.ParseErrors == 0,
                "A parentless sub-agent was not exposed as partial lineage.");
            Expect(
                session.SessionKind == "subagent"
                && session.ParentSessionId is null
                && session.Coverage == "fork_partial",
                "A parentless sub-agent did not retain conservative partial coverage.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task HistoricalForkLineageDiagnosticRecoversSchemaCompatibilityAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000107";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-1)) + "\n" + TokenLine(now, 100) + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        await repository.UpsertSourceDiagnosticAsync(
            new SourceDiagnostic(
                "codex-schema-compatibility",
                "codex",
                "degraded",
                "Accepted supported event data while ignoring 1 compatibility field(s); "
                + "first: payload.forked_from_id.",
                now.AddMinutes(-2),
                ParsedEvents: 1,
                ParseErrors: 0,
                SkippedOversizedLines: 0,
                CoveragePercent: 100));
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var diagnostics = await repository.GetDiagnosticsAsync();
            var compatibility = diagnostics.Single(
                static item => item.SourceId == "codex-schema-compatibility");
            var lineage = diagnostics.Single(
                static item => item.SourceId == "codex-fork-lineage");
            Expect(
                compatibility.State == "healthy",
                "A recognized historical lineage-only alarm remained sticky schema degradation.");
            Expect(
                lineage.State == "partial",
                "A migrated historical lineage alarm disappeared instead of becoming partial lineage.");
            Expect(
                CodexSchemaCompatibility.CreateReport(diagnostics).State == "compatible",
                "A newer healthy diagnostic did not resolve older in-memory schema anomalies.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task PersistedSchemaDegradationRecoversAfterCleanWarmIndexAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000108";
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            fixture.SessionPath(sessionId),
            MetaLine(sessionId, now.AddMinutes(-1)) + "\n" + TokenLine(now, 100) + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        await repository.UpsertSourceDiagnosticAsync(
            new SourceDiagnostic(
                "codex-schema-compatibility",
                "codex",
                "degraded",
                "A prior runtime observed an unsupported required token shape.",
                now.AddMinutes(-2),
                ParsedEvents: 12,
                ParseErrors: 7,
                SkippedOversizedLines: 0,
                CoveragePercent: 100));
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var compatibility = (await repository.GetDiagnosticsAsync()).Single(
                static item => item.SourceId == "codex-schema-compatibility");
            Expect(
                compatibility.State == "healthy",
                "A clean current warm index left an obsolete persisted degradation sticky.");
            Expect(
                compatibility.ParseErrors == 7,
                "Recovering an obsolete degradation erased its cumulative parse-error audit.");
            Expect(
                await repository.CountAsync("token_samples") == 1,
                "The clean recovery fixture did not retain its valid token sample.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task CurrentHardSchemaDriftRemainsDegradedAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000109";
        var now = DateTimeOffset.UtcNow;
        var unsupportedToken = JsonSerializer.Serialize(
            new
            {
                timestamp = now,
                type = "event_msg",
                payload = new
                {
                    type = "token_count",
                    info = new
                    {
                        total_token_usage = new
                        {
                            input_tokens = 100,
                            output_tokens = 5
                        }
                    }
                }
            });
        await File.WriteAllTextAsync(
            fixture.SessionPath(sessionId),
            MetaLine(sessionId, now.AddMinutes(-1)) + "\n" + unsupportedToken + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        await repository.UpsertSourceDiagnosticAsync(
            new SourceDiagnostic(
                "codex-schema-compatibility",
                "codex",
                "degraded",
                "A prior runtime observed an unsupported required token shape.",
                now.AddMinutes(-2),
                ParsedEvents: 12,
                ParseErrors: 7,
                SkippedOversizedLines: 0,
                CoveragePercent: 100));
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var compatibility = (await repository.GetDiagnosticsAsync()).Single(
                static item => item.SourceId == "codex-schema-compatibility");
            Expect(
                compatibility.State == "degraded",
                "Startup incorrectly recovered a hard schema drift observed in the current warm index.");
            Expect(
                compatibility.ParseErrors == 8,
                "Current hard drift did not extend the cumulative parse-error audit.");
            Expect(
                await repository.CountAsync("token_samples") == 0,
                "A hard required-token drift manufactured a token sample.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task OptionalSchemaWarningsPersistWithoutParseFailureAsync()
    {
        var fixture = CreateFixture();
        var sessionId = "00000000-0000-0000-0000-000000000106";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        var warningLine = JsonSerializer.Serialize(
            new
            {
                timestamp = now,
                type = "event_msg",
                payload = new
                {
                    type = "token_count",
                    info = new
                    {
                        total_token_usage = new
                        {
                            input_tokens = 100,
                            output_tokens = 0,
                            total_tokens = 100
                        },
                        model_context_window = "future-shape"
                    }
                }
            });
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-1)) + "\n" + warningLine + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            Expect(
                await repository.CountAsync("token_samples") == 1,
                "Optional schema drift caused a valid core total to be dropped.");
            var diagnostics = await repository.GetDiagnosticsAsync();
            var compatibility = diagnostics.Single(
                static item => item.SourceId == "codex-schema-compatibility");
            var local = diagnostics.Single(static item => item.SourceId == "codex-local-jsonl");
            Expect(compatibility.State == "degraded", "Optional drift was not persisted as schema degradation.");
            Expect(local.ParseErrors == 0, "Optional drift was incorrectly counted as a parse failure.");
            Expect(
                CodexSchemaCompatibility.CreateReport(diagnostics).State == "degraded",
                "A current optional token schema warning was incorrectly recovered.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task ForkHistoryCannotRewriteCanonicalSessionAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        var canonicalId = "00000000-0000-0000-0000-000000000401";
        var ancestorId = "00000000-0000-0000-0000-000000000499";
        var sourcePath = fixture.SessionPath(canonicalId);
        var now = DateTimeOffset.UtcNow;
        try
        {
            await ingestor.IngestCodexLineAsync(
                sourcePath,
                MetaLine(canonicalId, now.AddMinutes(-5)),
                false,
                true,
                "tail_snapshot");
            await ingestor.IngestCodexLineAsync(
                sourcePath,
                TokenLine(now.AddMinutes(-4), 100),
                false,
                true,
                "tail_snapshot");
            var conflict = await ingestor.IngestCodexLineAsync(
                sourcePath,
                MetaLine(ancestorId, now.AddMinutes(-3)),
                false,
                false,
                "live_exact");
            await ingestor.IngestCodexLineAsync(
                sourcePath,
                TokenLine(now.AddMinutes(-2), 120),
                false,
                false,
                "live_exact",
                tokenOrdinal: 1);
            var repeatedConflict = await ingestor.IngestCodexLineAsync(
                sourcePath,
                MetaLine(ancestorId, now.AddMinutes(-1)),
                false,
                false,
                "live_exact");
            await ingestor.IngestCodexLineAsync(
                sourcePath,
                TokenLine(now, 130),
                false,
                false,
                "live_exact",
                tokenOrdinal: 2);

            Expect(conflict.SessionId == canonicalId, "A copied ancestor session_meta rewrote the canonical ID.");
            Expect(
                conflict.CompatibilityWarnings.Count == 1
                && conflict.CompatibilityWarnings[0].FieldPath == "payload.id"
                && !conflict.CompatibilityWarnings[0].DegradesCompatibility,
                "The first conflicting identity did not emit an anonymous compatibility warning.");
            Expect(
                repeatedConflict.CompatibilityWarnings.Count == 0,
                "Repeated copied identity warnings were not deduplicated for one source.");
            Expect(await repository.CountAsync("sessions") == 1, "One source created multiple session rows.");
            Expect(await repository.CountAsync("token_samples") == 3, "Valid tokens after copied metadata were lost.");
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static item => item.TotalTokens) == 30,
                "Copied metadata broke the exact token delta chain.");
            Expect(
                ingestor.GetSessionSnapshot(sourcePath)?.SessionId == canonicalId,
                "The in-memory canonical identity regressed.");
            var compatibility = CodexSchemaCompatibility.CreateReport([]);
            Expect(
                compatibility.State == "compatible"
                && compatibility.RecentAnomalies.Any(
                    static item => item.FieldPath == "payload.id"
                        && !item.DegradesCompatibility),
                "A safely handled fork identity incorrectly degraded overall compatibility.");
        }
        finally
        {
            Cleanup(fixture.Root);
        }
    }

    public static async Task ConcurrentCopiedMetadataCannotSplitSessionAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        var canonicalId = "00000000-0000-0000-0000-000000000402";
        var sourcePath = fixture.SessionPath(canonicalId);
        var now = DateTimeOffset.UtcNow;
        try
        {
            await ingestor.IngestCodexLineAsync(
                sourcePath,
                MetaLine(canonicalId, now.AddMinutes(-2)),
                false,
                true,
                "tail_snapshot");

            var conflicts = Enumerable.Range(500, 24)
                .Select(
                    index => ingestor.IngestCodexLineAsync(
                        sourcePath,
                        MetaLine(
                            $"00000000-0000-0000-0000-000000000{index}",
                            now.AddSeconds(index)),
                        false,
                        false,
                        "live_exact"))
                .ToArray();
            var results = await Task.WhenAll(conflicts);

            Expect(
                results.All(result => result.SessionId == canonicalId),
                "Concurrent copied metadata returned more than one canonical ID.");
            Expect(
                results.Sum(static result => result.CompatibilityWarnings.Count) == 1,
                "Concurrent conflicts bypassed per-source warning deduplication.");
            Expect(await repository.CountAsync("sessions") == 1, "Concurrent metadata split one source into rows.");
        }
        finally
        {
            Cleanup(fixture.Root);
        }
    }

    public static async Task TailWithoutLineOneUsesCanonicalFilenameIdentityAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        var canonicalId = "00000000-0000-0000-0000-000000000403";
        var ancestorId = "00000000-0000-0000-0000-000000000498";
        var sourcePath = fixture.SessionPath(canonicalId);
        var now = DateTimeOffset.UtcNow;
        try
        {
            var firstTailEvent = await ingestor.IngestCodexLineAsync(
                sourcePath,
                MetaLine(ancestorId, now.AddMinutes(-1)),
                false,
                true,
                "tail_snapshot");
            await ingestor.IngestCodexLineAsync(
                sourcePath,
                TokenLine(now, 100),
                false,
                true,
                "tail_snapshot");

            Expect(
                firstTailEvent.SessionId == canonicalId,
                "A tail scan that skipped line 1 accepted an ancestor identity over the filename UUID.");
            Expect(
                firstTailEvent.CompatibilityWarnings.Count == 1,
                "Filename/session_meta mismatch did not produce an anonymous diagnostic.");
            Expect(
                ingestor.GetSessionSnapshot(sourcePath)?.SessionId == canonicalId,
                "Canonical filename identity was not locked before tail metadata.");
            Expect(await repository.CountAsync("sessions") == 1, "Tail-only identity created extra rows.");
            Expect(
                await repository.CountAsync("token_samples") == 0,
                "A token observed before canonical metadata was incorrectly attributed.");
        }
        finally
        {
            Cleanup(fixture.Root);
        }
    }

    public static async Task FreshDatabaseHasAtMostOneSessionPerCanonicalFileAsync()
    {
        var fixture = CreateFixture();
        var now = DateTimeOffset.UtcNow;
        var canonicalIds = Enumerable.Range(601, 3)
            .Select(index => $"00000000-0000-0000-0000-000000000{index}")
            .ToArray();
        foreach (var canonicalId in canonicalIds)
        {
            await File.WriteAllTextAsync(
                fixture.SessionPath(canonicalId),
                MetaLine(canonicalId, now.AddMinutes(-3))
                + "\n"
                + MetaLine("00000000-0000-0000-0000-000000000699", now.AddMinutes(-2))
                + "\n"
                + TokenLine(now.AddMinutes(-1), 100)
                + "\n");
        }

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var sessions = await repository.GetSessionsAsync(100);
            Expect(
                sessions.Count <= canonicalIds.Length,
                "Fresh indexing produced more session rows than canonical source files.");
            Expect(
                sessions.Select(static item => item.SessionId).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .SetEquals(canonicalIds),
                "Fresh indexing retained an ancestor identity instead of filename/current metadata IDs.");
            Expect(await repository.CountAsync("token_samples") == 3, "Fork metadata caused token loss.");
            var compatibility = (await repository.GetDiagnosticsAsync()).Single(
                static item => item.SourceId == "codex-schema-compatibility");
            Expect(
                compatibility.State == "healthy"
                && compatibility.Message.Contains(
                    "fork identity notice",
                    StringComparison.Ordinal),
                "Handled fork identity notices incorrectly degraded the collector.");
            Expect(compatibility.ParseErrors == 0, "Ignored ancestor identities became parse failures.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task LiveForkBootstrapDeduplicatesCopiedPrefixAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var parentId = "00000000-0000-0000-0000-000000000701";
        var childId = "00000000-0000-0000-0000-000000000702";
        var ordinaryId = "00000000-0000-0000-0000-000000000703";
        var parentPath = fixture.SessionPath(parentId);
        var childPath = fixture.SessionPath(childId);
        var ordinaryPath = fixture.SessionPath(ordinaryId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            parentPath,
            MetaLine(parentId, now.AddMinutes(-5))
            + "\n"
            + TokenLine(now.AddMinutes(-4), 100)
            + "\n"
            + TokenLine(now.AddMinutes(-3), 200)
            + "\n");
        var evictionClock = new SpecClock(DateTimeOffset.UtcNow);
        var ingestor = CreateConfigurableIngestor(
            new CodexEventParser(),
            repository,
            evictionClock,
            TimeSpan.FromMinutes(30),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(30),
            128);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            ingestor: ingestor);
        try
        {
            await collector.StartAsync();
            var baseTokenSamples = await repository.CountAsync("token_samples");
            var baseQuotaSamples = await repository.CountAsync("quota_samples");
            var baseToolEvents = await repository.CountAsync("tool_events");
            var baseMessages = await repository.CountAsync("messages");
            await File.WriteAllTextAsync(
                childPath,
                MetaLine(parentId, now.AddMinutes(-2).AddMilliseconds(-3))
                + "\n"
                + TokenLine(now.AddMinutes(-2).AddMilliseconds(-2), 100)
                + "\n"
                + ToolLine(now.AddMinutes(-2).AddMilliseconds(-1), 701)
                + "\n"
                + MessageLine(now.AddMinutes(-2), "copied-fork-message")
                + "\n"
                + TokenLine(now.AddMinutes(-2).AddMilliseconds(-1), 200)
                + "\n"
                + ForkMetaLine(childId, parentId, now.AddMinutes(-2))
                + "\n");
            await collector.ReconcileAsync();
            Expect(
                await repository.CountAsync("token_samples") == baseTokenSamples,
                "Overlapping snapshot head/tail passes leaked copied token baselines.");
            Expect(
                await repository.CountAsync("quota_samples") == baseQuotaSamples,
                "Overlapping snapshot head/tail passes leaked copied quota samples.");
            Expect(
                await repository.CountAsync("tool_events") == baseToolEvents
                && await repository.CountAsync("messages") == baseMessages,
                "Copied pre-anchor tools or messages leaked into attribution.");
            evictionClock.Advance(TimeSpan.FromMinutes(31));
            var evictedBeforeAppend = InvokeEvictColdStates(ingestor);
            var pendingResurrection = InvokeIsPendingResurrection(ingestor, childPath);
            Expect(
                evictedBeforeAppend >= 1 && pendingResurrection,
                $"Expected completed child fork state to evict before the 300 append "
                + $"(evicted={evictedBeforeAppend}, pending={pendingResurrection}).");
            await File.AppendAllTextAsync(
                childPath,
                TokenLine(now.AddMinutes(-1), 300)
                + "\n");
            await collector.ReconcileAsync();
            var afterChildTokenSamples = await repository.CountAsync("token_samples");
            var afterChildQuotaSamples = await repository.CountAsync("quota_samples");
            Expect(
                afterChildTokenSamples == baseTokenSamples + 1
                && afterChildQuotaSamples == baseQuotaSamples + 1,
                "The first proven child token/quota observation was not retained after fork eviction resurrection: "
                + $"tokens={afterChildTokenSamples}/{baseTokenSamples + 1}, "
                + $"quota={afterChildQuotaSamples}/{baseQuotaSamples + 1}.");

            var history = await repository.GetHistoryAsync(24);
            Expect(
                history.Sum(static point => point.TotalTokens) == 100,
                "Copied live fork prefix was counted as new exact usage after same-process eviction resurrection.");
            var child = (await repository.GetSessionsAsync(20))
                .Single(session => session.SessionId == childId);
            Expect(child.Coverage != "fork_partial", "A proven parent anchor was marked partial.");
            var titledChild = (await repository.GetSessionsAsync(
                    20,
                    includeDerivedTitle: true))
                .Single(session => session.SessionId == childId);
            Expect(
                titledChild.DerivedTitle is null,
                "A child without its own user message inherited a copied parent title.");

            await File.WriteAllTextAsync(
                ordinaryPath,
                MetaLine(ordinaryId, now.AddMinutes(-2)) + "\n");
            await collector.ReconcileAsync();
            await File.AppendAllTextAsync(
                ordinaryPath,
                TokenLine(now.AddMinutes(-1), 50)
                + "\n"
                + TokenLine(now, 70)
                + "\n");
            await collector.ReconcileAsync();
            history = await repository.GetHistoryAsync(24);
            Expect(
                history.Sum(static point => point.TotalTokens) == 120,
                "Ordinary non-fork session deltas were swallowed by fork protection.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task ZeroStartForkChildCannotSeedFromParentAnchorAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var parentId = "00000000-0000-0000-0000-000000000761";
        var zeroStartId = "00000000-0000-0000-0000-000000000762";
        var inheritedId = "00000000-0000-0000-0000-000000000763";
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            fixture.SessionPath(parentId),
            MetaLine(parentId, now.AddMinutes(-10))
            + "\n"
            + TokenLine(now.AddMinutes(-9), 100)
            + "\n"
            + TokenLine(now.AddMinutes(-8), 200, 100)
            + "\n");
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var before = (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens);
            // A sub-agent counts from zero; its third turn overtakes the
            // parent's small cumulative total without continuing it.
            await File.WriteAllTextAsync(
                fixture.SessionPath(zeroStartId),
                ForkMetaLine(zeroStartId, parentId, now.AddMinutes(-7))
                + "\n"
                + TokenLine(now.AddMinutes(-6), 50)
                + "\n"
                + TokenLine(now.AddMinutes(-5), 120, 70)
                + "\n");
            // A fork that continues the parent counter: its first turn sits
            // exactly on top of the inherited total.
            await File.WriteAllTextAsync(
                fixture.SessionPath(inheritedId),
                ForkMetaLine(inheritedId, parentId, now.AddMinutes(-7))
                + "\n");
            await collector.ReconcileAsync();
            await File.AppendAllTextAsync(
                fixture.SessionPath(zeroStartId),
                TokenLine(now.AddMinutes(-4), 260, 140)
                + "\n"
                + TokenLine(now.AddMinutes(-3), 300, 40)
                + "\n");
            await File.AppendAllTextAsync(
                fixture.SessionPath(inheritedId),
                TokenLine(now.AddMinutes(-6), 230, 30)
                + "\n"
                + TokenLine(now.AddMinutes(-5), 255, 25)
                + "\n");
            await collector.ReconcileAsync();

            Expect(
                await CountTokenSampleAsync(fixture.DatabasePath, zeroStartId, 260, isBaseline: false) == 0
                && await CountTokenSampleAsync(fixture.DatabasePath, zeroStartId, 300, isBaseline: false) == 0,
                "A zero-start child was seeded from an unrelated parent anchor.");
            Expect(
                await CountTokenSampleAsync(fixture.DatabasePath, inheritedId, 230, isBaseline: false) == 1,
                "A fork continuing the parent counter lost its first exact turn.");
            var after = (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens);
            Expect(
                after - before == 30 + 25,
                $"Only the inherited fork's own turns may become exact live usage (+{after - before}).");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task NormalStartupOrderingIsDeterministicAsync()
    {
        var recentFixture = CreateFixture();
        var recentRepository = await CreateRepositoryAsync(recentFixture.DatabasePath);
        var olderId = "00000000-0000-0000-0000-000000000731";
        var newerId = "00000000-0000-0000-0000-000000000732";
        var olderPath = recentFixture.SessionPath(olderId);
        var newerPath = recentFixture.SessionPath(newerId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            olderPath,
            MetaLine(olderId, now.AddMinutes(-2)) + "\n");
        await File.WriteAllTextAsync(
            newerPath,
            MetaLine(newerId, now.AddMinutes(-1)) + "\n");
        File.SetLastWriteTimeUtc(olderPath, now.AddMinutes(-2).UtcDateTime);
        File.SetLastWriteTimeUtc(newerPath, now.AddMinutes(-1).UtcDateTime);
        var recentCollector = CreateCollector(
            recentFixture.SessionsRoot,
            recentRepository,
            enableWatcher: false,
            warmSessionLimit: 1,
            canRunColdIndex: static () => false);
        try
        {
            await recentCollector.StartAsync();
            await Task.Delay(100);
            Expect(
                await recentRepository.GetCheckpointAsync(newerPath) is not null
                && await recentRepository.GetCheckpointAsync(olderPath) is null,
                "Normal startup did not reserve its warm slot for the newest file.");
        }
        finally
        {
            await recentCollector.StopAsync();
            Cleanup(recentFixture.Root);
        }

        var tieFixture = CreateFixture();
        var tieRepository = await CreateRepositoryAsync(tieFixture.DatabasePath);
        var firstId = "00000000-0000-0000-0000-000000000733";
        var secondId = "00000000-0000-0000-0000-000000000734";
        var firstPath = tieFixture.SessionPath(firstId);
        var secondPath = tieFixture.SessionPath(secondId);
        await File.WriteAllTextAsync(firstPath, MetaLine(firstId, now) + "\n");
        await File.WriteAllTextAsync(secondPath, MetaLine(secondId, now) + "\n");
        var tiedLastWrite = now.AddMinutes(-3).UtcDateTime;
        File.SetLastWriteTimeUtc(firstPath, tiedLastWrite);
        File.SetLastWriteTimeUtc(secondPath, tiedLastWrite);
        var expectedFirst = new[] { firstPath, secondPath }
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .First();
        var expectedCold = string.Equals(
                expectedFirst,
                firstPath,
                StringComparison.OrdinalIgnoreCase)
            ? secondPath
            : firstPath;
        var tieCollector = CreateCollector(
            tieFixture.SessionsRoot,
            tieRepository,
            enableWatcher: false,
            warmSessionLimit: 1,
            canRunColdIndex: static () => false);
        try
        {
            await tieCollector.StartAsync();
            await Task.Delay(100);
            Expect(
                await tieRepository.GetCheckpointAsync(expectedFirst) is not null
                && await tieRepository.GetCheckpointAsync(expectedCold) is null,
                "Equal LastWrite timestamps did not use FullName as a deterministic tie-break.");
        }
        finally
        {
            await tieCollector.StopAsync();
            Cleanup(tieFixture.Root);
        }
    }

    public static async Task SourceLifecycleSecondScanUsesFreshDiscoveryAsync()
    {
        var fixture = CreateFixture();
        var now = DateTimeOffset.UtcNow;
        var restoredSessionId = "00000000-0000-0000-0000-000000000704";
        var discoveredSessionId = "00000000-0000-0000-0000-000000000705";
        var restoredPath = fixture.SessionPath(restoredSessionId);
        var discoveredPath = fixture.SessionPath(discoveredSessionId);
        await File.WriteAllTextAsync(
            restoredPath,
            MetaLine(restoredSessionId, now.AddMinutes(-3)) + "\n");
        await File.WriteAllTextAsync(
            discoveredPath,
            MetaLine(discoveredSessionId, now.AddMinutes(-2))
            + "\n"
            + TokenLine(now.AddMinutes(-1), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = restoredSessionId,
                SourcePath = restoredPath,
                SessionKind = "subagent",
                ThreadSource = "subagent",
                LastEventAt = now.AddDays(-8),
                Coverage = "fork_partial",
                Provenance = ProvenanceGrade.LocalExact
            });
        var sourceTreeAccess = new RevealFileAfterFirstScanSourceTreeAccess(
            fixture.SessionsRoot,
            restoredPath);
        var allowColdIndex = false;
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 0,
            canRunColdIndex: () => Volatile.Read(ref allowColdIndex),
            sourceTreeAccess: sourceTreeAccess);
        try
        {
            await collector.StartAsync();
            var afterFirstScan = await ReadSourceLifecycleAsync(
                fixture.DatabasePath,
                restoredPath);
            Expect(
                sourceTreeAccess.RootFileEnumerations == 1
                && afterFirstScan.State == "missing"
                && afterFirstScan.ConsecutiveMissingScans == 1,
                "The first complete scan did not observe the controlled source as missing.");

            Volatile.Write(ref allowColdIndex, true);
            await WaitUntilAsync(
                async () =>
                {
                    var lifecycle = await ReadSourceLifecycleAsync(
                        fixture.DatabasePath,
                        restoredPath);
                    return sourceTreeAccess.RootFileEnumerations >= 2
                           && lifecycle.State == "present"
                           && lifecycle.ConsecutiveMissingScans == 0;
                },
                TimeSpan.FromSeconds(5));
            var diagnostic = (await repository.GetDiagnosticsAsync())
                .Single(item => item.SourceId == "codex-session-lifecycle");
            Expect(
                diagnostic.State == "healthy"
                && diagnostic.Message.Contains(
                    "0 eligible",
                    StringComparison.Ordinal),
                "A source revealed by the fresh second scan remained eligible as a ghost.");
            Expect(
                await repository.CountAsync("sessions") == 2,
                "Fresh lifecycle discovery deleted or duplicated a session.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task SourceLifecycleRequiresTwoCompleteScansAsync()
    {
        var fixture = CreateFixture();
        var now = DateTimeOffset.UtcNow;
        var ghostSessionId = "00000000-0000-0000-0000-000000000706";
        var discoveredSessionId = "00000000-0000-0000-0000-000000000707";
        var ghostPath = fixture.SessionPath(ghostSessionId);
        var discoveredPath = fixture.SessionPath(discoveredSessionId);
        await File.WriteAllTextAsync(
            discoveredPath,
            MetaLine(discoveredSessionId, now.AddMinutes(-2))
            + "\n"
            + TokenLine(now.AddMinutes(-1), 100)
            + "\n");

        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = ghostSessionId,
                SourcePath = ghostPath,
                SessionKind = "subagent",
                ThreadSource = "subagent",
                LastEventAt = now.AddDays(-8),
                Coverage = "fork_partial",
                Provenance = ProvenanceGrade.LocalExact
            });
        var allowColdIndex = false;
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 0,
            canRunColdIndex: () => Volatile.Read(ref allowColdIndex));
        var dataChanged = 0;
        collector.DataChanged += (_, _) => Interlocked.Increment(ref dataChanged);
        try
        {
            await collector.StartAsync();
            var afterOneScan = await ReadSourceLifecycleAsync(
                fixture.DatabasePath,
                ghostPath);
            var firstDiagnostic = (await repository.GetDiagnosticsAsync())
                .Single(item => item.SourceId == "codex-session-lifecycle");
            Expect(
                afterOneScan.State == "missing"
                && afterOneScan.ConsecutiveMissingScans == 1,
                "One complete source scan did not record exactly one missing confirmation.");
            Expect(
                !firstDiagnostic.Message.Contains(
                    "1 eligible",
                    StringComparison.Ordinal),
                "One complete source scan made an old ghost session eligible.");

            var eventsBeforeEligibility = Volatile.Read(ref dataChanged);
            Volatile.Write(ref allowColdIndex, true);
            await WaitUntilAsync(
                async () =>
                {
                    var lifecycle = await ReadSourceLifecycleAsync(
                        fixture.DatabasePath,
                        ghostPath);
                    return lifecycle.State == "missing"
                           && lifecycle.ConsecutiveMissingScans == 2;
                },
                TimeSpan.FromSeconds(5));
            await WaitUntilAsync(
                async () => (await repository.GetDiagnosticsAsync())
                    .Any(
                        item =>
                            item.SourceId == "codex-session-lifecycle"
                            && item.State == "healthy"
                            && item.Message.Contains(
                                "1 eligible",
                                StringComparison.Ordinal)),
                TimeSpan.FromSeconds(5));
            Expect(
                Volatile.Read(ref dataChanged) - eventsBeforeEligibility >= 2,
                "Eligibility transition did not notify data consumers.");
            Expect(
                await repository.CountAsync("sessions") == 2,
                "Lifecycle confirmation deleted a session instead of only classifying it.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task SchemaV4ReplayTrustsLocalChildBoundaryAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var parentId = "00000000-0000-0000-0000-000000000741";
        var childId = "00000000-0000-0000-0000-000000000742";
        var childPath = fixture.SessionPath(childId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            childPath,
            MetaLine(parentId, now.AddMinutes(-6))
            + "\n"
            + TokenLine(now.AddMinutes(-5), 100)
            + "\n"
            + ToolLine(now.AddMinutes(-4).AddMilliseconds(-1), 741)
            + "\n"
            + MessageLine(now.AddMinutes(-4), "copied-parent-content")
            + "\n"
            + TokenLine(now.AddMinutes(-3), 200)
            + "\n"
            + ForkMetaLine(childId, parentId, now.AddMinutes(-2))
            + "\n"
            + TokenLine(now.AddMinutes(-1), 300)
            + "\n");
        await MarkSchemaV4ReplayAsync(repository, childPath);
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await collector.StartAsync();
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 100,
                "A complete byte-zero replay did not subtract the copied cumulative prefix.");
            Expect(
                await repository.CountAsync("token_samples") == 1
                && await repository.CountAsync("tool_events") == 0
                && await repository.CountAsync("messages") == 0,
                "Pre-canonical copied tokens, tools, or messages escaped replay suppression.");
            var child = (await repository.GetSessionsAsync(10, includeDerivedTitle: true))
                .Single(session => session.SessionId == childId);
            Expect(
                child.ParentSessionId == parentId
                && child.SessionKind == "fork"
                && child.Coverage != "fork_partial"
                && child.DerivedTitle is null,
                "The child-local replay proof did not persist exact lineage without copied title data.");
            var checkpoint = await repository.GetCheckpointAsync(childPath);
            Expect(
                checkpoint?.ByteOffset == new FileInfo(childPath).Length
                && checkpoint.PendingReason is null,
                "A successful byte-zero replay did not atomically publish its EOF checkpoint.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task OrdinaryStartupCannotTrustLocalChildBoundaryAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var parentId = "00000000-0000-0000-0000-000000000751";
        var childId = "00000000-0000-0000-0000-000000000752";
        var childPath = fixture.SessionPath(childId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            childPath,
            MetaLine(parentId, now.AddMinutes(-4))
            + "\n"
            + TokenLine(now.AddMinutes(-3), 100)
            + "\n"
            + TokenLine(now.AddMinutes(-2), 200)
            + "\n"
            + ForkMetaLine(childId, parentId, now.AddMinutes(-1))
            + "\n"
            + TokenLine(now, 300)
            + "\n");
        var file = new FileInfo(childPath);
        await repository.UpsertCheckpointAsync(
            new TokenScope.Core.Domain.CollectorCheckpoint(
                childPath,
                0,
                file.Length,
                file.LastWriteTimeUtc,
                null,
                DateTimeOffset.UtcNow));
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await collector.StartAsync();
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 0,
                "An ordinary tail pass promoted a child-local cumulative prefix to trusted exact usage.");
            Expect(
                await repository.CountAsync("token_samples") == 0,
                "An unproven ordinary fork tail persisted copied or child token observations.");
            var child = (await repository.GetSessionsAsync(10))
                .Single(session => session.SessionId == childId);
            Expect(
                child.Coverage == "fork_partial",
                "An ordinary non-replay startup did not expose its missing fork proof.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task SchemaV4ReplayGapsFailClosedAsync()
    {
        foreach (var gap in new[]
                 {
                     (Name: "malformed", Line: "{not-json}"),
                     (
                         Name: "oversized",
                         Line: IgnoredLine(
                             DateTimeOffset.UtcNow.AddMinutes(-3),
                             'g',
                             CodexCollector.MaximumJsonlLineBytes + 1024))
                 })
        {
            var fixture = CreateFixture();
            var repository = await CreateRepositoryAsync(fixture.DatabasePath);
            var parentId = gap.Name == "malformed"
                ? "00000000-0000-0000-0000-000000000761"
                : "00000000-0000-0000-0000-000000000763";
            var childId = gap.Name == "malformed"
                ? "00000000-0000-0000-0000-000000000762"
                : "00000000-0000-0000-0000-000000000764";
            var childPath = fixture.SessionPath(childId);
            var now = DateTimeOffset.UtcNow;
            await File.WriteAllTextAsync(
                childPath,
                MetaLine(parentId, now.AddMinutes(-6))
                + "\n"
                + TokenLine(now.AddMinutes(-5), 100)
                + "\n"
                + TokenLine(now.AddMinutes(-4), 200)
                + "\n"
                + gap.Line
                + "\n"
                + ForkMetaLine(childId, parentId, now.AddMinutes(-2))
                + "\n"
                + TokenLine(now.AddMinutes(-1), 300)
                + "\n");
            await MarkSchemaV4ReplayAsync(repository, childPath);
            var collector = CreateCollector(
                fixture.SessionsRoot,
                repository,
                enableWatcher: false);
            try
            {
                await collector.StartAsync();
                var exactTotal = (await repository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens);
                Expect(
                    exactTotal == 0,
                    $"{gap.Name} pre-canonical replay gap was treated as a complete local proof "
                    + $"(exact={exactTotal}, samples={await repository.CountAsync("token_samples")}).");
                var child = (await repository.GetSessionsAsync(10))
                    .Single(session => session.SessionId == childId);
                Expect(
                    child.Coverage == "fork_partial",
                    $"{gap.Name} pre-canonical replay gap did not fail closed.");
                var diagnostic = (await repository.GetDiagnosticsAsync())
                    .Single(item => item.SourceId == "codex-local-jsonl");
                Expect(
                    gap.Name == "malformed"
                        ? diagnostic.ParseErrors > 0
                        : diagnostic.SkippedOversizedLines > 0,
                    $"{gap.Name} replay gap was not reflected in diagnostics.");
            }
            finally
            {
                await collector.StopAsync();
                Cleanup(fixture.Root);
            }
        }
    }

    public static async Task LargeCompactionPreservesExactOrdinalsAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var sessionId = "00000000-0000-0000-0000-000000000795";
        var path = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            path,
            MetaLine(sessionId, now.AddMinutes(-3))
            + "\n"
            + TokenLine(now.AddMinutes(-2), 100)
            + "\n");
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var compacted = CompactedLineWithExactUtf8Bytes(
                now.AddMinutes(-1),
                CodexCollector.MaximumJsonlLineBytes);
            Expect(
                Encoding.UTF8.GetByteCount(compacted)
                    == CodexCollector.MaximumJsonlLineBytes,
                "The exact-threshold compaction fixture did not match the collector line limit.");
            await File.AppendAllTextAsync(
                path,
                compacted
                + "\n"
                + TokenLine(now, 150)
                + "\n");

            await collector.ReconcileAsync();

            var exactTotal = (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens);
            var checkpoint = await repository.GetCheckpointAsync(path);
            var diagnostic = (await repository.GetDiagnosticsAsync())
                .Single(item => item.SourceId == "codex-local-jsonl");
            Expect(
                exactTotal == 50
                && checkpoint?.NextTokenOrdinal == 2
                && checkpoint.TokenOrdinalContract == "token-envelope-v1"
                && diagnostic.SkippedOversizedLines == 0,
                "A valid large compaction record invalidated the later exact-token ordinal "
                + $"(exact={exactTotal}, next={checkpoint?.NextTokenOrdinal}, "
                + $"contract={checkpoint?.TokenOrdinalContract}, "
                + $"oversized={diagnostic.SkippedOversizedLines}).");

            await collector.StopAsync();
            await using (var restarted = CreateCollector(
                             fixture.SessionsRoot,
                             repository,
                             enableWatcher: false))
            {
                await restarted.StartAsync();
                var totalAfterRestart =
                    (await repository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens);
                Expect(
                    totalAfterRestart == 50,
                    "Restart duplicated or lost the accepted live delta after a "
                    + $"large compaction record (exact={totalAfterRestart}).");
                await restarted.StopAsync();
            }

            var backfill = new CodexHistoryBackfill(
                new CodexEventParser(),
                repository);
            var replay = await backfill.RunBatchAsync(
                new HistoryBackfillOptions
                {
                    SessionsRoot = fixture.SessionsRoot,
                    Enabled = true,
                    OnlyWhenIdle = false,
                    MinimumFileAge = TimeSpan.Zero
                },
                isSystemIdle: true);
            var totalAfterRestartAndReplay =
                (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens);
            var replayAgain = await backfill.RunBatchAsync(
                new HistoryBackfillOptions
                {
                    SessionsRoot = fixture.SessionsRoot,
                    Enabled = true,
                    OnlyWhenIdle = false,
                    MinimumFileAge = TimeSpan.Zero
                },
                isSystemIdle: true);
            var totalAfterSecondReplay =
                (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens);
            Expect(
                replay.Status == HistoryBackfillBatchStatus.Complete
                && replayAgain.Status == HistoryBackfillBatchStatus.Complete
                && totalAfterRestartAndReplay == 150
                && totalAfterSecondReplay == 150,
                "History replay failed to upgrade the original baseline exactly "
                + "once after a valid large compaction record "
                + $"(first={replay.Status}/{totalAfterRestartAndReplay}, "
                + $"second={replayAgain.Status}/{totalAfterSecondReplay}).");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task TrailingLargeCompactionPreservesTokenAnchorsAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        const string sessionId = "00000000-0000-0000-0000-000000000796";
        var path = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        var compacted = CompactedLineWithExactUtf8Bytes(
            now.AddMinutes(-1),
            12 * 1024 * 1024);
        await File.WriteAllTextAsync(
            path,
            MetaLine(sessionId, now.AddMinutes(-4))
            + "\n"
            + IgnoredLine(now.AddMinutes(-3), 'h', 256 * 1024)
            + "\n"
            + TokenLine(now.AddMinutes(-2), 100)
            + "\n"
            + compacted
            + "\n");

        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 0,
            canRunColdIndex: static () => true);
        try
        {
            await collector.StartAsync();
            await WaitUntilAsync(
                async () =>
                {
                    var checkpoint = await repository.GetCheckpointAsync(path);
                    return checkpoint?.ByteOffset == new FileInfo(path).Length
                           && checkpoint.NextTokenOrdinal == 1
                           && checkpoint.TokenOrdinalContract
                           == CodexSemanticContract.TokenOrdinalContractId;
                },
                TimeSpan.FromSeconds(15));

            await File.AppendAllTextAsync(
                path,
                TokenLine(now, 150) + "\n");
            await collector.ReconcileAsync();
            var firstExactTotal = (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens);
            var firstCheckpoint = await repository.GetCheckpointAsync(path);
            Expect(
                firstExactTotal == 50
                && firstCheckpoint?.NextTokenOrdinal == 2,
                "A trailing 12 MiB compaction hid the snapshot token anchor "
                + $"(exact={firstExactTotal}, next={firstCheckpoint?.NextTokenOrdinal}).");

            await File.AppendAllTextAsync(path, compacted + "\n");
            await collector.ReconcileAsync();
            await collector.StopAsync();

            await using var restarted = CreateCollector(
                fixture.SessionsRoot,
                repository,
                enableWatcher: false);
            await restarted.StartAsync();
            await File.AppendAllTextAsync(
                path,
                TokenLine(now.AddSeconds(1), 200) + "\n");
            await restarted.ReconcileAsync();
            var exactAfterRestart = (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens);
            var checkpointAfterRestart =
                await repository.GetCheckpointAsync(path);
            Expect(
                exactAfterRestart == 100
                && checkpointAfterRestart?.NextTokenOrdinal == 3
                && checkpointAfterRestart.TokenOrdinalContract
                == CodexSemanticContract.TokenOrdinalContractId,
                "A trailing 12 MiB compaction hid the restarted checkpoint anchor "
                + $"(exact={exactAfterRestart}, "
                + $"next={checkpointAfterRestart?.NextTokenOrdinal}, "
                + $"contract={checkpointAfterRestart?.TokenOrdinalContract}).");
            await restarted.StopAsync();
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task TrailingOversizedCompactionKeepsAnchorUntrustedAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        const string sessionId = "00000000-0000-0000-0000-000000000797";
        var path = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        var oversized = CompactedLineWithExactUtf8Bytes(
            now.AddMinutes(-1),
            CodexCollector.MaximumJsonlLineBytes + 1);
        await File.WriteAllTextAsync(
            path,
            MetaLine(sessionId, now.AddMinutes(-4))
            + "\n"
            + IgnoredLine(now.AddMinutes(-3), 'h', 256 * 1024)
            + "\n"
            + TokenLine(now.AddMinutes(-2), 100)
            + "\n"
            + oversized
            + "\n");

        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 0,
            canRunColdIndex: static () => true);
        try
        {
            await collector.StartAsync();
            await WaitUntilAsync(
                async () =>
                {
                    var checkpoint = await repository.GetCheckpointAsync(path);
                    return checkpoint?.ByteOffset == new FileInfo(path).Length
                           && checkpoint.NextTokenOrdinal is null
                           && checkpoint.TokenOrdinalContract
                           == CodexSemanticContract.UntrustedTokenOrdinalContractId;
                },
                TimeSpan.FromSeconds(15));

            await File.AppendAllTextAsync(
                path,
                TokenLine(now, 150) + "\n");
            await collector.ReconcileAsync();
            var exactTotal = (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens);
            var checkpointAfterAppend = await repository.GetCheckpointAsync(path);
            Expect(
                exactTotal == 0
                && checkpointAfterAppend?.NextTokenOrdinal is null
                && checkpointAfterAppend?.TokenOrdinalContract
                == CodexSemanticContract.UntrustedTokenOrdinalContractId
                && await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 150,
                    isBaseline: true) == 1,
                "A 16 MiB+1 trailing compaction was trusted as a readable anchor "
                + $"(exact={exactTotal}, next={checkpointAfterAppend?.NextTokenOrdinal}, "
                + $"contract={checkpointAfterAppend?.TokenOrdinalContract}).");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task InterruptedSchemaV4ReplayRestartsFromZeroAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var parentId = "00000000-0000-0000-0000-000000000771";
        var childId = "00000000-0000-0000-0000-000000000772";
        var childPath = fixture.SessionPath(childId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            childPath,
            MetaLine(parentId, now.AddMinutes(-6))
            + "\n"
            + TokenLine(now.AddMinutes(-5), 100)
            + "\n"
            + TokenLine(now.AddMinutes(-4), 200)
            + "\n"
            + ForkMetaLine(childId, parentId, now.AddMinutes(-3))
            + "\n"
            + TokenLine(now.AddMinutes(-2), 300)
            + "\n"
            + ToolLine(now.AddMinutes(-1), 772)
            + "\n"
            + MessageLine(now, "schema-v4-atomic-activity"));
        await MarkSchemaV4ReplayAsync(repository, childPath);

        var firstCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await firstCollector.StartAsync();
            var interrupted = await repository.GetCheckpointAsync(childPath);
            Expect(
                interrupted?.ByteOffset == 0
                && interrupted.PendingReason == "schema_v4_replay",
                "An incomplete replay published a partial byte offset instead of preserving restart-from-zero.");
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(
                    static point => point.TotalTokens) == 0
                && await repository.CountAsync("token_samples") == 0
                && await repository.CountAsync("quota_samples") == 0
                && await repository.CountAsync("sessions") == 0
                && await repository.CountAsync("tool_events") == 0
                && await repository.CountAsync("messages") == 0
                && await repository.CountAsync("source_continuity_markers") == 0,
                "An interrupted replay exposed observations or a continuity marker ahead of its byte-zero checkpoint.");
        }
        finally
        {
            await firstCollector.StopAsync();
        }

        await File.AppendAllTextAsync(childPath, "\n");
        var secondCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await secondCollector.StartAsync();
            var completed = await repository.GetCheckpointAsync(childPath);
            Expect(
                completed?.ByteOffset == new FileInfo(childPath).Length
                && completed.PendingReason is null,
                "Restarted replay did not rebuild from zero and publish only the complete EOF.");
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 100
                && await repository.CountAsync("token_samples") == 1
                && await repository.CountAsync("quota_samples") == 1
                && await repository.CountAsync("sessions") == 1
                && await repository.CountAsync("tool_events") == 1
                && await repository.CountAsync("messages") == 1
                && await repository.CountAsync("collector_checkpoints") == 1
                && await repository.CountAsync("source_continuity_markers") == 1,
                "Restarting from byte zero did not atomically publish one complete observation set.");
        }
        finally
        {
            await secondCollector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task SchemaV4ReplayBypassesColdGateAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var now = DateTimeOffset.UtcNow;
        var paths = new List<string>();
        for (var index = 0; index < 4; index++)
        {
            var sessionId = $"00000000-0000-0000-0000-00000000078{index}";
            var path = fixture.SessionPath(sessionId);
            paths.Add(path);
            await File.WriteAllTextAsync(
                path,
                MetaLine(sessionId, now.AddMinutes(-index - 1))
                + "\n"
                + TokenLine(now.AddMinutes(-index), 100 + index)
                + "\n");
            await MarkSchemaV4ReplayAsync(repository, path);
        }

        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 1,
            canRunColdIndex: static () => false,
            coldIndexDelayMilliseconds: 500);
        try
        {
            await collector.StartAsync();
            await WaitUntilAsync(
                async () =>
                {
                    foreach (var path in paths)
                    {
                        var checkpoint = await repository.GetCheckpointAsync(path);
                        if (checkpoint is null
                            || checkpoint.PendingReason is not null
                            || checkpoint.ByteOffset != new FileInfo(path).Length)
                        {
                            return false;
                        }
                    }

                    var diagnostic = (await repository.GetDiagnosticsAsync())
                        .SingleOrDefault(item => item.SourceId == "codex-local-jsonl");
                    return diagnostic?.State == "healthy"
                           && diagnostic.CoveragePercent == 100
                           && diagnostic.Message.Contains(
                               "Schema v4 replay completed",
                               StringComparison.Ordinal);
                },
                TimeSpan.FromSeconds(5));
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task CompletedSchemaReplayReusesVerifiedCheckpointsAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var firstId = "00000000-0000-0000-0000-000000000791";
        var secondId = "00000000-0000-0000-0000-000000000792";
        var firstPath = Path.Combine(
            fixture.SessionsRoot,
            $"rollout-2026-07-26T01-00-00-{firstId}.jsonl");
        var secondPath = Path.Combine(
            fixture.SessionsRoot,
            $"rollout-2026-07-26T02-00-00-{secondId}.jsonl");
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            firstPath,
            MetaLine(firstId, now.AddMinutes(-2)) + "\n");
        await File.WriteAllTextAsync(
            secondPath,
            MetaLine(secondId, now.AddMinutes(-1)) + "\n");
        File.SetLastWriteTimeUtc(firstPath, now.UtcDateTime);
        File.SetLastWriteTimeUtc(secondPath, now.AddMinutes(-5).UtcDateTime);
        await MarkSchemaV4ReplayAsync(repository, firstPath);
        await MarkSchemaV4ReplayAsync(repository, secondPath);

        var replayCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 2);
        DateTimeOffset firstReplayUpdatedAt;
        DateTimeOffset secondReplayUpdatedAt;
        try
        {
            await replayCollector.StartAsync();
            var firstCheckpoint = await repository.GetCheckpointAsync(firstPath);
            var secondCheckpoint = await repository.GetCheckpointAsync(secondPath);
            Expect(
                firstCheckpoint is not null
                && secondCheckpoint is not null
                && firstCheckpoint.PendingReason is null
                && secondCheckpoint.PendingReason is null
                && firstCheckpoint.UpdatedAt <= secondCheckpoint.UpdatedAt,
                "Schema replay did not process rollout creation names before LastWrite recency.");
            firstReplayUpdatedAt = firstCheckpoint!.UpdatedAt;
            secondReplayUpdatedAt = secondCheckpoint!.UpdatedAt;
        }
        finally
        {
            await replayCollector.StopAsync();
        }

        await Task.Delay(30);
        File.SetLastWriteTimeUtc(firstPath, now.AddMinutes(5).UtcDateTime);
        File.SetLastWriteTimeUtc(secondPath, now.AddMinutes(-10).UtcDateTime);
        var allowColdIndex = false;
        var normalCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            warmSessionLimit: 1,
            canRunColdIndex: () => Volatile.Read(ref allowColdIndex));
        try
        {
            await normalCollector.StartAsync();
            await Task.Delay(150);
            var gatedFirstCheckpoint =
                await repository.GetCheckpointAsync(firstPath);
            var gatedSecondCheckpoint =
                await repository.GetCheckpointAsync(secondPath);
            Expect(
                !normalCollector.ColdIndexCompletion.IsCompleted
                && gatedFirstCheckpoint?.UpdatedAt == firstReplayUpdatedAt
                && gatedSecondCheckpoint?.UpdatedAt == secondReplayUpdatedAt,
                "A changed cold source bypassed the idle gate or rewrote a verified checkpoint.");

            Volatile.Write(ref allowColdIndex, true);
            await normalCollector.ColdIndexCompletion.WaitAsync(
                TimeSpan.FromSeconds(5));
            await WaitUntilAsync(
                async () =>
                {
                    var diagnostic = (await repository.GetDiagnosticsAsync())
                        .Single(item => item.SourceId == "codex-local-jsonl");
                    return diagnostic.CoveragePercent == 100;
                },
                TimeSpan.FromSeconds(2));
            var firstCheckpoint = await repository.GetCheckpointAsync(firstPath);
            var secondCheckpoint = await repository.GetCheckpointAsync(secondPath);
            Expect(
                firstCheckpoint?.UpdatedAt == firstReplayUpdatedAt
                && secondCheckpoint?.UpdatedAt == secondReplayUpdatedAt,
                "A verified completed replay checkpoint was unnecessarily rewritten after gated verification.");
        }
        finally
        {
            await normalCollector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task SparseParentAnchorStaysPartialAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var parentId = "00000000-0000-0000-0000-000000000721";
        var childId = "00000000-0000-0000-0000-000000000722";
        var parentPath = fixture.SessionPath(parentId);
        var childPath = fixture.SessionPath(childId);
        var now = DateTimeOffset.UtcNow;
        var childMetadataTimestamp = now.AddMinutes(-2);
        await File.WriteAllTextAsync(
            parentPath,
            MetaLine(parentId, now.AddMinutes(-8))
            + "\n"
            + TokenLine(now.AddMinutes(-7), 100)
            + "\n"
            + IgnoredLine(now.AddMinutes(-6), 'm', 256 * 1024)
            + "\n"
            + TokenLine(now.AddMinutes(-5), 200)
            + "\n"
            + TokenLine(now.AddMinutes(-4), 300)
            + "\n"
            + IgnoredLine(now.AddMinutes(-3), 'z', (8 * 1024 * 1024) + (64 * 1024))
            + "\n");
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var indexedParentAnchor = await repository.GetLatestTokenTotalAsync(
                "codex",
                parentId,
                childMetadataTimestamp);
            Expect(
                indexedParentAnchor?.ReportedTotalTokens == 100,
                "The sparse-parent fixture did not retain the intentionally stale head anchor.");
            var baseTokenSamples = await repository.CountAsync("token_samples");
            var baseQuotaSamples = await repository.CountAsync("quota_samples");
            var baseToolEvents = await repository.CountAsync("tool_events");
            var baseMessages = await repository.CountAsync("messages");

            await File.WriteAllTextAsync(childPath, string.Empty);
            await collector.ReconcileAsync();
            await File.AppendAllTextAsync(
                childPath,
                ForkMetaLine(childId, parentId, childMetadataTimestamp)
                + "\n"
                + TokenLine(now.AddMinutes(-1).AddMilliseconds(1), 100)
                + "\n"
                + TokenLine(now.AddMinutes(-1).AddMilliseconds(2), 200)
                + "\n"
                + TokenLine(now.AddMinutes(-1).AddMilliseconds(3), 300)
                + "\n"
                + TokenLine(now.AddMinutes(-1).AddMilliseconds(4), 400)
                + "\n"
                + ToolLine(now.AddMinutes(-1).AddMilliseconds(5), 722)
                + "\n"
                + MessageLine(now.AddMinutes(-1).AddMilliseconds(6), "untrusted-fork-message")
                + "\n");
            await collector.ReconcileAsync();

            Expect(
                await repository.CountAsync("token_samples") == baseTokenSamples
                && await repository.CountAsync("quota_samples") == baseQuotaSamples,
                "An untrusted sparse-parent anchor leaked copied token or quota observations.");
            Expect(
                await repository.CountAsync("tool_events") == baseToolEvents
                && await repository.CountAsync("messages") == baseMessages,
                "An untrusted sparse-parent anchor leaked copied tools or messages.");
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 0,
                "Equality with a stale head anchor unlocked exact child history.");
            var child = (await repository.GetSessionsAsync(20))
                .Single(session => session.SessionId == childId);
            Expect(
                child.Coverage == "fork_partial",
                "A parent without a terminal-tail token proof was marked exact.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task LateCanonicalForkMetadataStaysProvisionalAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var parentId = "00000000-0000-0000-0000-000000000711";
        var childId = "00000000-0000-0000-0000-000000000712";
        var parentPath = fixture.SessionPath(parentId);
        var childPath = fixture.SessionPath(childId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            parentPath,
            MetaLine(parentId, now.AddMinutes(-6))
            + "\n"
            + TokenLine(now.AddMinutes(-5), 100)
            + "\n"
            + TokenLine(now.AddMinutes(-4), 150)
            + "\n"
            + TokenLine(now.AddMinutes(-3), 200)
            + "\n");
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false,
            incrementalReadBytes: 640);
        try
        {
            await collector.StartAsync();
            var baseTokenSamples = await repository.CountAsync("token_samples");
            var baseQuotaSamples = await repository.CountAsync("quota_samples");
            var baseToolEvents = await repository.CountAsync("tool_events");
            var baseMessages = await repository.CountAsync("messages");

            await File.WriteAllTextAsync(childPath, string.Empty);
            await collector.ReconcileAsync();
            await File.AppendAllTextAsync(
                childPath,
                MetaLine(parentId, now.AddMinutes(-2))
                + "\n"
                + TokenLine(now.AddMinutes(-2).AddMilliseconds(1), 100)
                + "\n"
                + ToolLine(now.AddMinutes(-2).AddMilliseconds(2), 712)
                + "\n"
                + MessageLine(now.AddMinutes(-2).AddMilliseconds(3), "provisional-copy")
                + "\n"
                + TokenLine(now.AddMinutes(-2).AddMilliseconds(4), 150)
                + "\n");
            await collector.ReconcileAsync();

            Expect(
                await repository.CountAsync("token_samples") == baseTokenSamples
                && await repository.CountAsync("quota_samples") == baseQuotaSamples,
                "A quiet pre-canonical write leaked copied token or quota usage.");
            Expect(
                await repository.CountAsync("tool_events") == baseToolEvents
                && await repository.CountAsync("messages") == baseMessages,
                "Pre-canonical copied tools or messages were attributed.");

            await File.AppendAllTextAsync(
                childPath,
                ForkMetaLine(childId, parentId, now.AddMinutes(-1))
                + "\n"
                + TokenLine(now.AddMinutes(-1).AddMilliseconds(1), 200)
                + "\n");
            await collector.ReconcileAsync();
            Expect(
                await repository.CountAsync("token_samples") == baseTokenSamples
                && await repository.CountAsync("quota_samples") == baseQuotaSamples,
                "Canonical discovery promoted the earlier copied prefix.");

            await File.AppendAllTextAsync(
                childPath,
                TokenLine(now, 300) + "\n");
            await collector.ReconcileAsync();
            var lateHistoryTotal =
                (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens);
            Expect(
                lateHistoryTotal == 100,
                "The first post-anchor child delta was not exact: "
                + $"observed={lateHistoryTotal}.");
            Expect(
                await repository.CountAsync("token_samples") == baseTokenSamples + 1
                && await repository.CountAsync("quota_samples") == baseQuotaSamples + 1,
                "Only the proven post-anchor token/quota event should be stored.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task LargeMiddleRewriteFailsClosedAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var sessionId = "00000000-0000-0000-0000-000000000713";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        var originalToken = TokenLine(now.AddMinutes(-2), 100);
        var replacementToken = TokenLine(now.AddMinutes(-2), 900);
        Expect(
            Encoding.UTF8.GetByteCount(originalToken)
            == Encoding.UTF8.GetByteCount(replacementToken),
            "Large middle token replacement changed byte length.");
        var original = MetaLine(sessionId, now.AddMinutes(-3))
                       + "\n"
                       + IgnoredLine(
                           now.AddMinutes(-3),
                           'a',
                           SourceContinuityFingerprint.Version2BlockBytes
                           + (64 * 1024))
                       + "\n"
                       + originalToken
                       + "\n"
                       + IgnoredLine(
                           now.AddMinutes(-1),
                           'z',
                           (SourceContinuityFingerprint.Version2BlockBytes * 2)
                           + (64 * 1024))
                       + "\n";
        await File.WriteAllTextAsync(sessionPath, original);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var checkpoint = await repository.GetCheckpointAsync(sessionPath);
            var marker = await repository.GetSourceContinuityMarkerAsync(
                "collector",
                sessionPath);
            Expect(
                checkpoint!.ByteOffset
                    > SourceContinuityFingerprint.Version2BlockBytes * 3L
                && SourceContinuityFingerprint.IsVersion2(marker?.Fingerprint),
                "Large collector fixture did not persist a multi-block v2 proof.");
            var replacement = original.Replace(
                originalToken,
                replacementToken,
                StringComparison.Ordinal);
            Expect(
                Encoding.UTF8.GetByteCount(replacement)
                == Encoding.UTF8.GetByteCount(original),
                "Large middle rewrite changed file length.");
            await File.WriteAllTextAsync(sessionPath, replacement);
            File.SetLastWriteTimeUtc(
                sessionPath,
                checkpoint.LastWriteAt.UtcDateTime.AddSeconds(2));
            await collector.ReconcileAsync();

            var rebased = (await repository.GetSessionsAsync(10))
                .Single(session => session.SessionId == sessionId);
            var rewriteCheckpoint =
                await repository.GetCheckpointAsync(sessionPath);
            Expect(
                rebased.TotalUsage.ReportedTotalTokens == 900
                && rewriteCheckpoint?.NextTokenOrdinal is null
                && rewriteCheckpoint?.TokenOrdinalContract == "untrusted",
                "Large middle rewrite did not publish an untrusted conservative rebase.");
            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now, 920) + "\n");
            await collector.ReconcileAsync();
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 0
                && (await repository.GetCheckpointAsync(sessionPath))
                    ?.TokenOrdinalContract == "untrusted",
                "Post-middle-rewrite usage was exposed as exact without a trusted logical identity.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task LegacyContinuityReuseDefersUpgradeUntilAppendAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var sessionId = "00000000-0000-0000-0000-000000000714";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        var initial =
            MetaLine(sessionId, now.AddMinutes(-5))
            + "\n"
            + IgnoredLine(
                now.AddMinutes(-4),
                'a',
                SourceContinuityFingerprint.Version2BlockBytes + (64 * 1024))
            + "\n"
            + TokenLine(now.AddMinutes(-3), 100)
            + "\n"
            + IgnoredLine(
                now.AddMinutes(-2),
                'z',
                (SourceContinuityFingerprint.Version2BlockBytes * 2)
                + (64 * 1024))
            + "\n";
        await File.WriteAllTextAsync(sessionPath, initial);

        var initialCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await initialCollector.StartAsync();
        }
        finally
        {
            await initialCollector.StopAsync();
        }

        var checkpoint = await repository.GetCheckpointAsync(sessionPath)
            ?? throw new InvalidOperationException(
                "Initial continuity checkpoint was not created.");
        var initialTokenSamples = await repository.CountAsync("token_samples");
        Expect(
            initialTokenSamples == 1,
            "The initial baseline fixture did not create exactly one token sample.");
        var legacy =
            await SourceContinuityFingerprint
                .ComputeLegacyVersion1ForCompatibilityAsync(
                    sessionPath,
                    checkpoint.ByteOffset);
        var legacyMarker = new SourceContinuityMarker(
                "collector",
                sessionPath,
                checkpoint.ByteOffset,
                legacy,
                DateTimeOffset.UtcNow);
        await repository.UpsertSourceContinuityMarkerAsync(legacyMarker);

        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var reused = await repository.GetSourceContinuityMarkerAsync(
                "collector",
                sessionPath);
            Expect(
                reused == legacyMarker
                && SourceContinuityFingerprint.IsLegacyVersion1(
                    reused?.Fingerprint),
                "An unchanged completed source rewrote its legacy continuity marker.");
            Expect(
                await repository.CountAsync("token_samples")
                    == initialTokenSamples,
                "Reusing the unchanged legacy marker replayed an existing token sample.");

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now.AddMinutes(-1), 120) + "\n");
            await collector.ReconcileAsync();
            Expect(
                await repository.CountAsync("token_samples")
                    == initialTokenSamples + 1,
                "The post-touch append was not ingested exactly once.");
            Expect(
                (await repository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens) == 20,
                "The post-reuse append did not preserve the 20-token delta anchor.");
            var upgraded = await repository.GetSourceContinuityMarkerAsync(
                "collector",
                sessionPath);
            Expect(
                SourceContinuityFingerprint.IsVersion2(upgraded?.Fingerprint),
                "A real append did not replace the legacy marker with a v2 proof.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task SameLengthRewriteFailsClosedAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var sessionId = "00000000-0000-0000-0000-000000000704";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        var initial = MetaLine(sessionId, now.AddMinutes(-4))
                      + "\n"
                      + TokenLine(now.AddMinutes(-3), 100)
                      + "\n";
        await File.WriteAllTextAsync(sessionPath, initial);
        var collector = CreateCollector(fixture.SessionsRoot, repository, enableWatcher: false);
        try
        {
            await collector.StartAsync();
            var initialCheckpoint = await repository.GetCheckpointAsync(sessionPath);
            var rewrittenUp = MetaLine(sessionId, now.AddMinutes(-4))
                              + "\n"
                              + TokenLine(now.AddMinutes(-3), 900)
                              + "\n";
            Expect(
                Encoding.UTF8.GetByteCount(rewrittenUp)
                == Encoding.UTF8.GetByteCount(initial),
                "Upward rewrite fixture changed byte length.");
            await File.WriteAllTextAsync(sessionPath, rewrittenUp);
            File.SetLastWriteTimeUtc(
                sessionPath,
                initialCheckpoint!.LastWriteAt.UtcDateTime.AddSeconds(2));
            await collector.ReconcileAsync();
            var afterUp = (await repository.GetSessionsAsync(10))
                .Single(session => session.SessionId == sessionId);
            var afterUpCheckpoint =
                await repository.GetCheckpointAsync(sessionPath);
            Expect(
                afterUp.TotalUsage.ReportedTotalTokens == 900
                && afterUpCheckpoint?.NextTokenOrdinal is null
                && afterUpCheckpoint?.TokenOrdinalContract == "untrusted",
                "Same-length upward rewrite did not establish an untrusted rebase.");

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now.AddMinutes(-2), 920) + "\n");
            await collector.ReconcileAsync();
            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 0
                && (await repository.GetCheckpointAsync(sessionPath))
                    ?.TokenOrdinalContract == "untrusted",
                "Post-rewrite upward usage was exposed as exact without a trusted logical identity.");

            var beforeDown = await repository.GetCheckpointAsync(sessionPath);
            var rewrittenDown = MetaLine(sessionId, now.AddMinutes(-4))
                                + "\n"
                                + TokenLine(now.AddMinutes(-3), 300)
                                + "\n"
                                + TokenLine(now.AddMinutes(-2), 320)
                                + "\n";
            Expect(
                Encoding.UTF8.GetByteCount(rewrittenDown)
                == new FileInfo(sessionPath).Length,
                "Downward rewrite fixture changed byte length.");
            await File.WriteAllTextAsync(sessionPath, rewrittenDown);
            File.SetLastWriteTimeUtc(
                sessionPath,
                beforeDown!.LastWriteAt.UtcDateTime.AddSeconds(2));
            await collector.ReconcileAsync();
            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now.AddMinutes(-1), 330) + "\n");
            await collector.ReconcileAsync();

            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 0
                && (await repository.GetCheckpointAsync(sessionPath))
                    ?.TokenOrdinalContract == "untrusted",
                "Same-length downward rewrite escaped the fail-closed ordinal contract.");
            var continuity = (await repository.GetDiagnosticsAsync())
                .Single(item => item.SourceId == "codex-source-continuity");
            Expect(continuity.State == "partial", "Rewrite trust gap was not exposed.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task TruncatedTrustedSourceStaysUnknownAfterAppendAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        const string sessionId = "41000000-0000-0000-0000-000000000719";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-5))
            + "\n"
            + TokenLine(now.AddMinutes(-4), 100)
            + "\n");
        var collector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await collector.StartAsync();
            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now.AddMinutes(-3), 120) + "\n");
            await collector.ReconcileAsync();
            var exactBeforeRewrite =
                await ReadCurrentExactRowsAsync(fixture.DatabasePath);
            Expect(
                exactBeforeRewrite.Count == 1
                && exactBeforeRewrite.Values.Sum(
                    static row => row.DeltaTotalTokens) == 20
                && (await repository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens) == 20,
                "The trusted source did not establish the 20-token exact fixture.");

            var trustedLength = new FileInfo(sessionPath).Length;
            var replacement =
                MetaLine(sessionId, now.AddMinutes(-2))
                + "\n"
                + TokenLine(now.AddMinutes(-2), 300)
                + "\n";
            Expect(
                Encoding.UTF8.GetByteCount(replacement) < trustedLength,
                "The truncation fixture did not produce a shorter replacement generation.");
            await File.WriteAllTextAsync(sessionPath, replacement);
            await collector.ReconcileAsync();

            var rewriteCheckpoint =
                await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "The truncated source has no conservative checkpoint.");
            Expect(
                rewriteCheckpoint.ByteOffset == new FileInfo(sessionPath).Length
                && rewriteCheckpoint.NextTokenOrdinal is null
                && rewriteCheckpoint.TokenOrdinalContract == "untrusted",
                "The truncated source did not publish an untrusted EOF checkpoint.");
            ExpectExactRowsEqual(
                exactBeforeRewrite,
                await ReadCurrentExactRowsAsync(fixture.DatabasePath),
                "The truncated source changed an already accepted exact event.");
            Expect(
                (await repository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens) == 20,
                "The truncated replacement changed the accepted 20-token exact total.");

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now.AddMinutes(-1), 330) + "\n");
            await collector.ReconcileAsync();
            var appendCheckpoint =
                await repository.GetCheckpointAsync(sessionPath)
                ?? throw new InvalidOperationException(
                    "The post-truncation append has no checkpoint.");
            ExpectExactRowsEqual(
                exactBeforeRewrite,
                await ReadCurrentExactRowsAsync(fixture.DatabasePath),
                "A post-truncation append was exposed as a new exact event.");
            Expect(
                (await repository.GetHistoryAsync(24))
                    .Sum(static point => point.TotalTokens) == 20
                && appendCheckpoint.ByteOffset == new FileInfo(sessionPath).Length
                && appendCheckpoint.NextTokenOrdinal is null
                && appendCheckpoint.TokenOrdinalContract == "untrusted",
                "A post-truncation append escaped the fail-closed ordinal contract.");
            var continuity = (await repository.GetDiagnosticsAsync())
                .Single(item => item.SourceId == "codex-source-continuity");
            Expect(
                continuity.State == "partial",
                "Truncation trust loss was not exposed as a partial continuity gap.");
        }
        finally
        {
            await collector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task StaleParentAnchorFailsClosedAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
        var parentId = "00000000-0000-0000-0000-000000000705";
        var childId = "00000000-0000-0000-0000-000000000706";
        var parentPath = fixture.SessionPath(parentId);
        var childPath = fixture.SessionPath(childId);
        var now = DateTimeOffset.UtcNow;
        var meta = MetaLine(parentId, now.AddMinutes(-4));
        var first = TokenLine(now.AddMinutes(-3), 100);
        var second = TokenLine(now.AddMinutes(-2), 200);
        await File.WriteAllTextAsync(
            parentPath,
            meta + "\n" + first + "\n" + second + "\n");
        try
        {
            await ingestor.IngestCodexLineAsync(
                parentPath,
                meta,
                false,
                true,
                "tail_snapshot");
            await ingestor.IngestCodexLineAsync(
                parentPath,
                first,
                false,
                true,
                "tail_snapshot");
            var staleOffset = Encoding.UTF8.GetByteCount(meta + "\n" + first + "\n");
            var parentFile = new FileInfo(parentPath);
            await repository.UpsertCheckpointAsync(
                new TokenScope.Core.Domain.CollectorCheckpoint(
                    parentPath,
                    staleOffset,
                    parentFile.Length,
                    parentFile.LastWriteTimeUtc,
                    null,
                    DateTimeOffset.UtcNow));

            var forkMeta = ForkMetaLine(childId, parentId, now.AddMinutes(-1));
            var configured = await ingestor.IngestCodexLineAsync(
                childPath,
                forkMeta,
                false,
                true,
                "tail_snapshot");
            Expect(
                configured.CompatibilityWarnings.Any(
                    warning => warning.FieldPath == "payload.forked_from_id"),
                "A stale parent anchor did not surface partial lineage.");
            await ingestor.IngestCodexLineAsync(
                childPath,
                TokenLine(now.AddMinutes(-1).AddMilliseconds(1), 100),
                false,
                false,
                "live_exact");
            await ingestor.IngestCodexLineAsync(
                childPath,
                TokenLine(now.AddMinutes(-1).AddMilliseconds(2), 200),
                false,
                false,
                "live_exact");
            await ingestor.IngestCodexLineAsync(
                childPath,
                TokenLine(now, 300),
                false,
                false,
                "live_exact");
            Expect(
                !await ingestor.CompleteForkBootstrapAsync(childPath),
                "A quiet EOF incorrectly proved the end of an unknown fork prefix.");
            await ingestor.IngestCodexLineAsync(
                childPath,
                TokenLine(now.AddSeconds(1), 350),
                false,
                false,
                "live_exact");

            Expect(
                (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens) == 0,
                "A stale parent anchor or quiet EOF allowed copied usage into exact history.");
            Expect(
                await repository.CountAsync("token_samples") == 1,
                "Suppressed copied fork events leaked into token attribution.");
            var child = (await repository.GetSessionsAsync(10))
                .Single(session => session.SessionId == childId);
            Expect(child.Coverage == "fork_partial", "Partial fork coverage was not exposed.");
        }
        finally
        {
            Cleanup(fixture.Root);
        }
    }

    public static async Task LargeForkParentMiddleRewriteFailsClosedAsync()
    {
        var fixture = CreateFixture();
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var ingestor = new TelemetryIngestor(
            new CodexEventParser(),
            repository);
        var parentId = "00000000-0000-0000-0000-000000000715";
        var childId = "00000000-0000-0000-0000-000000000716";
        var parentPath = fixture.SessionPath(parentId);
        var childPath = fixture.SessionPath(childId);
        var now = DateTimeOffset.UtcNow;
        var parentMeta = MetaLine(parentId, now.AddMinutes(-5));
        var parentToken = TokenLine(now.AddMinutes(-2), 200);
        var parentContent =
            parentMeta
            + "\n"
            + IgnoredLine(
                now.AddMinutes(-4),
                'a',
                SourceContinuityFingerprint.Version2BlockBytes + (64 * 1024))
            + "\n"
            + parentToken
            + "\n"
            + IgnoredLine(
                now.AddMinutes(-3),
                'z',
                (SourceContinuityFingerprint.Version2BlockBytes * 2)
                + (64 * 1024))
            + "\n";
        await File.WriteAllTextAsync(parentPath, parentContent);

        try
        {
            await ingestor.IngestCodexLineAsync(
                parentPath,
                parentMeta,
                false,
                true,
                "tail_snapshot");
            await ingestor.IngestCodexLineAsync(
                parentPath,
                parentToken,
                false,
                true,
                "tail_snapshot");

            var parentFile = new FileInfo(parentPath);
            parentFile.Refresh();
            Expect(
                parentFile.Length
                    > SourceContinuityFingerprint.Version2BlockBytes * 3L,
                "The fork continuity fixture did not span multiple v2 blocks.");
            var checkpoint =
                new TokenScope.Core.Domain.CollectorCheckpoint(
                    parentPath,
                    parentFile.Length,
                    parentFile.Length,
                    parentFile.LastWriteTimeUtc,
                    null,
                    DateTimeOffset.UtcNow);
            await repository.UpsertCheckpointAsync(checkpoint);
            var fingerprint =
                await SourceContinuityFingerprint.ComputeAsync(
                    parentPath,
                    checkpoint.ByteOffset);
            await repository.UpsertSourceContinuityMarkerAsync(
                new SourceContinuityMarker(
                    "collector",
                    parentPath,
                    checkpoint.ByteOffset,
                    fingerprint,
                    DateTimeOffset.UtcNow));

            await using (var rewrite = new FileStream(
                             parentPath,
                             FileMode.Open,
                             FileAccess.Write,
                             FileShare.ReadWrite | FileShare.Delete))
            {
                rewrite.Position =
                    SourceContinuityFingerprint.Version2BlockBytes + 777;
                await rewrite.WriteAsync(new byte[] { (byte)'b' });
            }

            File.SetLastWriteTimeUtc(
                parentPath,
                checkpoint.LastWriteAt.UtcDateTime);
            var rewritten = new FileInfo(parentPath);
            rewritten.Refresh();
            Expect(
                rewritten.Length == checkpoint.FileLength
                && rewritten.LastWriteTimeUtc
                    == checkpoint.LastWriteAt.UtcDateTime,
                "The middle rewrite fixture did not preserve checkpoint metadata.");

            var configured = await ingestor.IngestCodexLineAsync(
                childPath,
                ForkMetaLine(childId, parentId, now.AddMinutes(-1)),
                false,
                true,
                "tail_snapshot");
            Expect(
                configured.CompatibilityWarnings.Any(
                    warning =>
                        warning.FieldPath == "payload.forked_from_id"),
                "A v2 interior mismatch was trusted as a fork parent anchor.");
            var child = (await repository.GetSessionsAsync(10))
                .Single(session => session.SessionId == childId);
            Expect(
                child.Coverage == "fork_partial",
                "The child did not retain partial coverage after a v2 anchor mismatch.");
        }
        finally
        {
            Cleanup(fixture.Root);
        }
    }

    public static async Task SchemaV4MetadataReplayRepairsRootWithoutRecountingAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "00000000-0000-0000-0000-000000000791";
        const string derivedTitle = "Repair this root identity without recounting";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-4))
            + "\n"
            + UserMessageLine(now.AddMinutes(-3), derivedTitle)
            + "\n"
            // The one-MiB metadata head normally stops in this complete JSONL
            // record. Canonical metadata was already confirmed, so that bounded
            // stop must not turn a safe repair into an infinite retry.
            + IgnoredLine(now.AddMinutes(-2), 'h', (1024 * 1024) + 64 * 1024)
            + "\n"
            + TokenLine(now.AddMinutes(-1), 100)
            + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var initialCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await initialCollector.StartAsync();
        }
        finally
        {
            await initialCollector.StopAsync();
        }

        var originalCheckpoint = await repository.GetCheckpointAsync(sessionPath)
            ?? throw new InvalidOperationException("Initial collector checkpoint was not created.");
        var originalContinuity = await repository.GetSourceContinuityMarkerAsync(
            "collector",
            sessionPath)
            ?? throw new InvalidOperationException("Initial collector continuity marker was not created.");
        originalContinuity = originalContinuity with
        {
            Fingerprint =
                await SourceContinuityFingerprint
                    .ComputeLegacyVersion1ForCompatibilityAsync(
                        sessionPath,
                        originalCheckpoint.ByteOffset),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await repository.UpsertSourceContinuityMarkerAsync(
            originalContinuity);
        var preservedUsage = new TokenUsage(17, 0, 0, 0, 0, 17);
        Expect(
            await repository.InsertTokenSampleAsync(
                new TokenSample(
                    "metadata-replay-preserved-exact",
                    "codex",
                    sessionId,
                    now.AddSeconds(-30),
                    preservedUsage,
                    preservedUsage,
                    false,
                    ProvenanceGrade.LocalExact)),
            "The preserved exact-row fixture was not inserted.");
        await SetMetadataReplayPlaceholderAsync(
            fixture.DatabasePath,
            repository,
            originalCheckpoint,
            sessionId);
        var exactBefore = await ReadCurrentExactRowsAsync(fixture.DatabasePath);
        Expect(
            exactBefore.Count == 1
            && exactBefore["metadata-replay-preserved-exact"].DeltaTotalTokens == 17,
            "The pre-repair exact-row fixture was not stable.");

        var repairCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await repairCollector.StartAsync();
            var repairedCheckpoint = await repository.GetCheckpointAsync(sessionPath);
            Expect(
                repairedCheckpoint?.ByteOffset == originalCheckpoint.ByteOffset
                && repairedCheckpoint.FileLength == originalCheckpoint.FileLength
                && repairedCheckpoint.LastWriteAt == originalCheckpoint.LastWriteAt
                && repairedCheckpoint.PendingReason is null,
                "Successful bounded metadata replay moved the durable accounting checkpoint.");
            var repairedContinuity = await repository.GetSourceContinuityMarkerAsync(
                "collector",
                sessionPath);
            Expect(
                repairedContinuity == originalContinuity,
                "Successful metadata replay discarded the existing continuity proof.");
            var repairedSession = (await repository.GetSessionsAsync(
                    10,
                    includeDerivedTitle: true))
                .Single(item => item.SessionId == sessionId);
            Expect(
                repairedSession.SessionKind == "root"
                && repairedSession.ParentSessionId is null
                && repairedSession.Coverage == "canonical_metadata"
                && repairedSession.DerivedTitle == derivedTitle,
                "Canonical metadata did not repair the root placeholder and optional title.");

            var exactAfterRepair = await ReadCurrentExactRowsAsync(fixture.DatabasePath);
            ExpectExactRowsEqual(
                exactBefore,
                exactAfterRepair,
                "Bounded metadata repair changed accepted exact rows.");

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now, 125) + "\n");
            await repairCollector.ReconcileAsync();
            var exactAfterAppend = await ReadCurrentExactRowsAsync(fixture.DatabasePath);
            Expect(
                exactAfterAppend.Count == exactBefore.Count + 1
                && exactBefore.All(
                    pair => exactAfterAppend.TryGetValue(pair.Key, out var row)
                            && row == pair.Value)
                && exactAfterAppend.Values.Sum(static row => row.DeltaTotalTokens) == 42
                && exactAfterAppend.Values.Count(
                    static row => row.DeltaTotalTokens == 25) == 1,
                "Metadata replay did not seed the tail anchor for the first appended delta.");
        }
        finally
        {
            await repairCollector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task SchemaV4MetadataReplayFailsClosedBeforeCanonicalAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "00000000-0000-0000-0000-000000000792";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            "{not-json}"
            + "\n"
            + MetaLine(sessionId, now.AddMinutes(-2))
            + "\n"
            + TokenLine(now.AddMinutes(-1), 100)
            + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var initialCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await initialCollector.StartAsync();
        }
        finally
        {
            await initialCollector.StopAsync();
        }

        var originalCheckpoint = await repository.GetCheckpointAsync(sessionPath)
            ?? throw new InvalidOperationException("Initial collector checkpoint was not created.");
        var preservedUsage = new TokenUsage(19, 0, 0, 0, 0, 19);
        Expect(
            await repository.InsertTokenSampleAsync(
                new TokenSample(
                    "metadata-replay-gap-preserved-exact",
                    "codex",
                    sessionId,
                    now.AddSeconds(-30),
                    preservedUsage,
                    preservedUsage,
                    false,
                    ProvenanceGrade.LocalExact)),
            "The fail-closed exact-row fixture was not inserted.");
        await SetMetadataReplayPlaceholderAsync(
            fixture.DatabasePath,
            repository,
            originalCheckpoint,
            sessionId);
        var exactBefore = await ReadCurrentExactRowsAsync(fixture.DatabasePath);

        var repairCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await repairCollector.StartAsync();
            var retainedCheckpoint = await repository.GetCheckpointAsync(sessionPath);
            Expect(
                retainedCheckpoint?.ByteOffset == originalCheckpoint.ByteOffset
                && retainedCheckpoint.FileLength == originalCheckpoint.FileLength
                && retainedCheckpoint.PendingReason == "schema_v4_metadata_replay",
                "A pre-canonical malformed line incorrectly completed metadata repair.");
            var placeholder = (await repository.GetSessionsAsync(10))
                .Single(item => item.SessionId == sessionId);
            Expect(
                placeholder.SessionKind == "fork_ambiguous"
                && placeholder.Coverage == "fork_partial",
                "Unconfirmed canonical metadata rewrote the migration placeholder.");
            ExpectExactRowsEqual(
                exactBefore,
                await ReadCurrentExactRowsAsync(fixture.DatabasePath),
                "A failed metadata repair changed accepted exact rows.");
            var diagnostic = (await repository.GetDiagnosticsAsync())
                .Single(item => item.SourceId == "codex-local-jsonl");
            Expect(
                diagnostic.State == "degraded"
                && diagnostic.ParseErrors > 0
                && diagnostic.Message.Contains(
                    "metadata repair",
                    StringComparison.OrdinalIgnoreCase),
                "The pre-canonical replay gap did not remain visible as degraded.");
        }
        finally
        {
            await repairCollector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task SchemaV4MetadataReplayPreservesSubAgentAsync()
    {
        var fixture = CreateFixture();
        const string parentSessionId = "00000000-0000-0000-0000-000000000793";
        const string childSessionId = "00000000-0000-0000-0000-000000000794";
        const string agentNickname = "metadata-child";
        const string agentPath = "/root/metadata_child";
        var sessionPath = fixture.SessionPath(childSessionId);
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            SubAgentMetaLine(
                childSessionId,
                parentSessionId,
                now.AddMinutes(-3),
                agentNickname,
                agentPath)
            + "\n"
            + UserMessageLine(now.AddMinutes(-2), "Copied parent title one")
            + "\n"
            + TurnContextLine(
                now.AddMinutes(-2).AddSeconds(1),
                FixturePath.Rooted("workspace", "copied-parent-project"),
                "copied-parent-model")
            + "\n"
            + ToolWorkdirLine(
                now.AddMinutes(-2).AddSeconds(2),
                "copied-parent-tool",
                FixturePath.Rooted("workspace", "copied-parent-project"))
            + "\n"
            + UserMessageLine(now.AddMinutes(-2).AddSeconds(3), "Copied parent title two")
            + "\n"
            + TokenLine(now.AddMinutes(-1), 80)
            + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var initialCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await initialCollector.StartAsync();
        }
        finally
        {
            await initialCollector.StopAsync();
        }

        var originalCheckpoint = await repository.GetCheckpointAsync(sessionPath)
            ?? throw new InvalidOperationException("Initial child checkpoint was not created.");
        var preservedUsage = new TokenUsage(23, 0, 0, 0, 0, 23);
        Expect(
            await repository.InsertTokenSampleAsync(
                new TokenSample(
                    "metadata-replay-child-preserved-exact",
                    "codex",
                    childSessionId,
                    now.AddSeconds(-30),
                    preservedUsage,
                    preservedUsage,
                    false,
                    ProvenanceGrade.LocalExact)),
            "The child exact-row fixture was not inserted.");
        await SetMetadataReplayPlaceholderAsync(
            fixture.DatabasePath,
            repository,
            originalCheckpoint,
            childSessionId);
        var exactBefore = await ReadCurrentExactRowsAsync(fixture.DatabasePath);

        var repairCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await repairCollector.StartAsync();
            var repairedCheckpoint = await repository.GetCheckpointAsync(sessionPath);
            Expect(
                repairedCheckpoint?.ByteOffset == originalCheckpoint.ByteOffset
                && repairedCheckpoint.PendingReason is null,
                "Confirmed child metadata did not complete the bounded repair.");
            var child = (await repository.GetSessionsAsync(
                    10,
                    includeDerivedTitle: true))
                .Single(item => item.SessionId == childSessionId);
            Expect(
                child.ParentSessionId == parentSessionId
                && child.SessionKind == "subagent"
                && child.ThreadSource == "subagent"
                && child.AgentNickname == agentNickname
                && child.AgentRole == "worker"
                && child.AgentPath == agentPath
                && child.AgentDepth == 2
                && child.Coverage == "fork_partial"
                && child.ProjectPath == FixturePath.Rooted("workspace", "child-project")
                && child.ProjectName == "child-project"
                && child.Model is null
                && child.DerivedTitle is null,
                "Metadata repair promoted or anonymized a direct sub-agent child.");
            Expect(
                await CountCurrentSessionObservationsAsync(
                    fixture.DatabasePath,
                    "messages",
                    childSessionId) == 0
                && await CountCurrentSessionObservationsAsync(
                    fixture.DatabasePath,
                    "tool_events",
                    childSessionId) == 0,
                "Copied child-prefix messages or tool workdir observations were persisted.");
            ExpectExactRowsEqual(
                exactBefore,
                await ReadCurrentExactRowsAsync(fixture.DatabasePath),
                "Child metadata repair changed accepted exact rows.");

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now, 95)
                + "\n"
                + ToolWorkdirLine(
                    now.AddSeconds(1),
                    "child-local-tool",
                    FixturePath.Rooted("workspace", "child-project"))
                + "\n"
                + UserMessageLine(
                    now.AddSeconds(2),
                    "Child-local title after trusted boundary")
                + "\n");
            await repairCollector.ReconcileAsync();
            var exactAfterAppend = await ReadCurrentExactRowsAsync(fixture.DatabasePath);
            Expect(
                exactAfterAppend.Count == exactBefore.Count + 1
                && exactBefore.All(
                    pair => exactAfterAppend.TryGetValue(pair.Key, out var row)
                            && row == pair.Value)
                && exactAfterAppend.Values.Sum(static row => row.DeltaTotalTokens) == 38
                && exactAfterAppend.Values.Count(
                    static row => row.DeltaTotalTokens == 15) == 1,
                "The trusted child checkpoint-tail token did not produce only the 15-token append delta.");
            Expect(
                await CountCurrentSessionObservationsAsync(
                    fixture.DatabasePath,
                    "messages",
                    childSessionId) == 1
                && await CountCurrentSessionObservationsAsync(
                    fixture.DatabasePath,
                    "tool_events",
                    childSessionId) == 1,
                "Child-local post-repair tool/message observations did not enter the current epoch.");
            var appendedChild = (await repository.GetSessionsAsync(
                    10,
                    includeDerivedTitle: true))
                .Single(item => item.SessionId == childSessionId);
            Expect(
                appendedChild.SessionKind == "subagent"
                && appendedChild.Coverage == "fork_partial"
                && appendedChild.DerivedTitle == "Child-local title after trusted boundary",
                "Post-repair child activity changed partial coverage or failed to supply its owned title.");
        }
        finally
        {
            await repairCollector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task SchemaV4MetadataReplayRecoversAnchorBehindLargeCompactionAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "00000000-0000-0000-0000-000000000795";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        var compacted = CompactedLineWithExactUtf8Bytes(
            now.AddMinutes(-2),
            12 * 1024 * 1024);
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-6))
            + "\n"
            + TokenLine(now.AddMinutes(-5), 100)
            + "\n"
            + IgnoredLine(
                now.AddMinutes(-4),
                'j',
                (1024 * 1024) + (128 * 1024))
            + "\n"
            + TokenLine(now.AddMinutes(-3), 200)
            + "\n"
            + compacted
            + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var initialCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await initialCollector.StartAsync();
        }
        finally
        {
            await initialCollector.StopAsync();
        }

        var originalCheckpoint = await repository.GetCheckpointAsync(sessionPath)
            ?? throw new InvalidOperationException("Initial long-tail checkpoint was not created.");
        Expect(
            Encoding.UTF8.GetByteCount(compacted) == 12L * 1024 * 1024,
            "The metadata-repair compaction fixture was not exactly 12 MiB.");
        await SetMetadataReplayPlaceholderAsync(
            fixture.DatabasePath,
            repository,
            originalCheckpoint,
            sessionId);

        var repairCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await repairCollector.StartAsync();
            var repairedCheckpoint = await repository.GetCheckpointAsync(sessionPath);
            Expect(
                repairedCheckpoint?.ByteOffset == originalCheckpoint.ByteOffset
                && repairedCheckpoint.PendingReason is null,
                "Metadata identity repair did not complete when only the token anchor was unavailable.");
            Expect(
                (await ReadCurrentExactRowsAsync(fixture.DatabasePath)).Count == 0,
                "Metadata repair promoted a head/tail token to exact usage.");

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now.AddSeconds(1), 225) + "\n");
            await repairCollector.ReconcileAsync();
            var exactAfterFirstAppend =
                await ReadCurrentExactRowsAsync(fixture.DatabasePath);
            Expect(
                exactAfterFirstAppend.Count == 1
                && exactAfterFirstAppend.Values.Single().DeltaTotalTokens == 25,
                "Metadata repair did not recover the token anchor before a valid "
                + "12 MiB trailing compaction.");

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now.AddSeconds(2), 250) + "\n");
            await repairCollector.ReconcileAsync();
            var exactAfterSecondAppend = await ReadCurrentExactRowsAsync(fixture.DatabasePath);
            Expect(
                exactAfterSecondAppend.Count == 2
                && exactAfterSecondAppend.Values.Sum(
                    static row => row.DeltaTotalTokens) == 50,
                "Metadata repair did not preserve exact deltas after the recovered anchor.");
        }
        finally
        {
            await repairCollector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task SchemaV4MetadataReplayMissingTailAnchorRebasesFirstAppendAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "00000000-0000-0000-0000-000000000798";
        var sessionPath = fixture.SessionPath(sessionId);
        var now = DateTimeOffset.UtcNow;
        // Several individually valid, ordinary ignored records can push the
        // last token outside the bounded tail without providing the single,
        // physically adjacent compacted-record proof required by the expanded
        // 16 MiB anchor path.
        var distantTail = string.Join(
            "\n",
            Enumerable.Range(0, 3)
                .Select(
                    index => IgnoredLine(
                        now.AddMinutes(-2).AddSeconds(index),
                        (char)('k' + index),
                        3 * 1024 * 1024)));
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-6))
            + "\n"
            + TokenLine(now.AddMinutes(-5), 100)
            + "\n"
            + IgnoredLine(
                now.AddMinutes(-4),
                'j',
                (1024 * 1024) + (128 * 1024))
            + "\n"
            + TokenLine(now.AddMinutes(-3), 200)
            + "\n"
            + distantTail
            + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var initialCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await initialCollector.StartAsync();
        }
        finally
        {
            await initialCollector.StopAsync();
        }

        var originalCheckpoint = await repository.GetCheckpointAsync(sessionPath)
            ?? throw new InvalidOperationException("Initial long-tail checkpoint was not created.");
        Expect(
            Encoding.UTF8.GetByteCount(distantTail) > 8L * 1024 * 1024,
            "The final pre-checkpoint token was not outside the bounded tail fixture.");
        await SetMetadataReplayPlaceholderAsync(
            fixture.DatabasePath,
            repository,
            originalCheckpoint,
            sessionId);

        var repairCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await repairCollector.StartAsync();
            var repairedCheckpoint = await repository.GetCheckpointAsync(sessionPath);
            Expect(
                repairedCheckpoint?.ByteOffset == originalCheckpoint.ByteOffset
                && repairedCheckpoint.PendingReason is null,
                "Metadata identity repair did not complete when only the token anchor was unavailable.");
            Expect(
                (await ReadCurrentExactRowsAsync(fixture.DatabasePath)).Count == 0,
                "Metadata repair promoted a head/tail token to exact usage.");

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now.AddSeconds(1), 225) + "\n");
            await repairCollector.ReconcileAsync();
            Expect(
                (await ReadCurrentExactRowsAsync(fixture.DatabasePath)).Count == 0,
                "The first append used a stale head token after an unproven ordinary tail.");
            Expect(
                await CountTokenSampleAsync(
                    fixture.DatabasePath,
                    sessionId,
                    totalTokens: 225,
                    isBaseline: true) == 1,
                "The first append without a trusted checkpoint-tail anchor was not persisted as a baseline.");

            await File.AppendAllTextAsync(
                sessionPath,
                TokenLine(now.AddSeconds(2), 250) + "\n");
            await repairCollector.ReconcileAsync();
            var exactAfterSecondAppend = await ReadCurrentExactRowsAsync(fixture.DatabasePath);
            Expect(
                exactAfterSecondAppend.Count == 1
                && exactAfterSecondAppend.Values.Single().DeltaTotalTokens == 25,
                "The append after the safe rebase did not resume with exactly 25 tokens.");
        }
        finally
        {
            await repairCollector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    public static async Task SchemaV4MetadataReplayRejectsNonCanonicalFilenameAsync()
    {
        var fixture = CreateFixture();
        const string sessionId = "00000000-0000-0000-0000-000000000796";
        var sessionPath = Path.Combine(
            fixture.SessionsRoot,
            "rollout-without-canonical-guid.jsonl");
        var now = DateTimeOffset.UtcNow;
        await File.WriteAllTextAsync(
            sessionPath,
            MetaLine(sessionId, now.AddMinutes(-2))
            + "\n"
            + TokenLine(now.AddMinutes(-1), 100)
            + "\n");
        var repository = await CreateRepositoryAsync(fixture.DatabasePath);
        var initialCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await initialCollector.StartAsync();
        }
        finally
        {
            await initialCollector.StopAsync();
        }

        var originalCheckpoint = await repository.GetCheckpointAsync(sessionPath)
            ?? throw new InvalidOperationException("Noncanonical filename checkpoint was not created.");
        await SetMetadataReplayPlaceholderAsync(
            fixture.DatabasePath,
            repository,
            originalCheckpoint,
            sessionId);
        var exactBefore = await ReadCurrentExactRowsAsync(fixture.DatabasePath);
        var repairCollector = CreateCollector(
            fixture.SessionsRoot,
            repository,
            enableWatcher: false);
        try
        {
            await repairCollector.StartAsync();
            var retainedCheckpoint = await repository.GetCheckpointAsync(sessionPath);
            Expect(
                retainedCheckpoint?.ByteOffset == originalCheckpoint.ByteOffset
                && retainedCheckpoint.FileLength == originalCheckpoint.FileLength
                && retainedCheckpoint.PendingReason == "schema_v4_metadata_replay",
                "Metadata repair trusted a source filename without canonical GUID identity.");
            ExpectExactRowsEqual(
                exactBefore,
                await ReadCurrentExactRowsAsync(fixture.DatabasePath),
                "Rejected noncanonical metadata repair changed exact rows.");
        }
        finally
        {
            await repairCollector.StopAsync();
            Cleanup(fixture.Root);
        }
    }

    private static async Task<SourceLifecycleRow> ReadSourceLifecycleAsync(
        string databasePath,
        string sourcePath)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT state, consecutive_missing_scans
            FROM source_lifecycle
            WHERE source_path = $source_path COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$source_path", Path.GetFullPath(sourcePath));
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException(
                $"Source lifecycle row was not found for '{sourcePath}'.");
        }

        return new SourceLifecycleRow(
            reader.GetString(0),
            reader.GetInt32(1));
    }

    private static async Task ExecuteDatabaseSqlAsync(
        string databasePath,
        string sql)
    {
        await using var connection =
            new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={databasePath};Mode=ReadWrite");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InstallSessionWriteAuditAsync(
        string databasePath,
        bool failSessionWrites = false,
        string? failedSessionId = null)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS session_write_audit (
                sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                operation TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS session_write_failure_target (
                session_id TEXT NOT NULL PRIMARY KEY
            );
            DELETE FROM session_write_audit;
            DELETE FROM session_write_failure_target;
            DROP TRIGGER IF EXISTS audit_session_insert;
            DROP TRIGGER IF EXISTS audit_session_update;
            DROP TRIGGER IF EXISTS fail_session_update;
            CREATE TRIGGER audit_session_insert
            AFTER INSERT ON sessions
            BEGIN
                INSERT INTO session_write_audit(operation) VALUES ('insert');
            END;
            CREATE TRIGGER audit_session_update
            AFTER UPDATE ON sessions
            BEGIN
                INSERT INTO session_write_audit(operation) VALUES ('update');
            END;
            """;
        await command.ExecuteNonQueryAsync();
        if (!failSessionWrites)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(failedSessionId))
        {
            command.CommandText =
                """
                INSERT INTO session_write_failure_target(session_id)
                VALUES($session_id);
                """;
            command.Parameters.AddWithValue("$session_id", failedSessionId);
            await command.ExecuteNonQueryAsync();
            command.Parameters.Clear();
        }

        command.CommandText =
            """
            CREATE TRIGGER fail_session_update
            BEFORE UPDATE ON sessions
            WHEN NOT EXISTS (
                SELECT 1
                FROM session_write_failure_target
            )
            OR EXISTS (
                SELECT 1
                FROM session_write_failure_target
                WHERE session_id = NEW.session_id
            )
            BEGIN
                SELECT RAISE(ABORT, 'session projection fixture failure');
            END;
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task RemoveSessionWriteFailureAsync(string databasePath)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DROP TRIGGER IF EXISTS fail_session_update;";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountSessionWritesAsync(string databasePath)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM session_write_audit;";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<HashSet<string>> ReadCurrentEventKeysAsync(
        string databasePath,
        string table,
        string sessionId)
    {
        if (table is not ("token_samples" or "tool_events" or "messages"))
        {
            throw new ArgumentOutOfRangeException(nameof(table));
        }

        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        var eventKeyExpression = table == "token_samples"
            ? "COALESCE(raw_event_key, event_key)"
            : "event_key";
        command.CommandText =
            $"""
             SELECT {eventKeyExpression}
             FROM {table}
             WHERE provider = 'codex'
               AND session_id = $session_id
               AND quality_epoch = $quality_epoch;
             """;
        command.Parameters.AddWithValue("$session_id", sessionId);
        command.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    private static async Task<TokenClassificationRow> ReadTokenClassificationAsync(
        string databasePath,
        string eventKey)
    {
        await using var connection =
            new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT is_baseline, delta_total_tokens
            FROM token_samples
            WHERE COALESCE(raw_event_key, event_key) = $event_key
              AND quality_epoch = $quality_epoch;
            """;
        command.Parameters.AddWithValue("$event_key", eventKey);
        command.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException(
                $"Token sample '{eventKey}' was not stored.");
        }

        return new TokenClassificationRow(
            reader.GetInt64(0) != 0,
            reader.IsDBNull(1) ? null : reader.GetInt64(1));
    }

    private static async Task SetMetadataReplayPlaceholderAsync(
        string databasePath,
        TelemetryRepository repository,
        CollectorCheckpoint checkpoint,
        string sessionId)
    {
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                         $"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE sessions
                SET parent_session_id = NULL,
                    session_kind = 'fork_ambiguous',
                    thread_source = NULL,
                    agent_nickname = NULL,
                    agent_role = NULL,
                    agent_path = NULL,
                    agent_depth = NULL,
                    project_path = NULL,
                    project_name = NULL,
                    model = NULL,
                    coverage = 'fork_partial'
                WHERE provider = 'codex'
                  AND session_id = $session_id
                  AND quality_epoch = $quality_epoch;
                DELETE FROM messages
                WHERE provider = 'codex'
                  AND session_id = $session_id
                  AND quality_epoch = $quality_epoch;
                DELETE FROM tool_events
                WHERE provider = 'codex'
                  AND session_id = $session_id
                  AND quality_epoch = $quality_epoch;
                """;
            command.Parameters.AddWithValue("$session_id", sessionId);
            command.Parameters.AddWithValue(
                "$quality_epoch",
                TelemetryRepository.CurrentQualityEpoch);
            await command.ExecuteNonQueryAsync();
        }

        await repository.UpsertCheckpointAsync(
            checkpoint with
            {
                PendingReason = "schema_v4_metadata_replay",
                UpdatedAt = DateTimeOffset.UtcNow
            });
    }

    private static async Task<IReadOnlyDictionary<string, ExactTokenRow>> ReadCurrentExactRowsAsync(
        string databasePath)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT *
            FROM token_samples
            WHERE quality_epoch = $quality_epoch
              AND is_baseline = 0
              AND delta_total_tokens IS NOT NULL
            ORDER BY event_key;
            """;
        command.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        var rows = new Dictionary<string, ExactTokenRow>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var eventKey = reader.GetString(reader.GetOrdinal("event_key"));
            var deltaTotalTokens = reader.GetInt64(
                reader.GetOrdinal("delta_total_tokens"));
            var allFields = Enumerable.Range(0, reader.FieldCount)
                .Select(
                    index => reader.IsDBNull(index)
                        ? $"{reader.GetName(index)}=<null>"
                        : $"{reader.GetName(index)}="
                          + Convert.ToString(
                              reader.GetValue(index),
                              System.Globalization.CultureInfo.InvariantCulture))
                .ToArray();
            rows.Add(
                eventKey,
                new ExactTokenRow(
                    eventKey,
                    deltaTotalTokens,
                    string.Join("\u001f", allFields)));
        }

        return rows;
    }

    private static async Task<LogicalTokenOracle> ReadLogicalTokenOracleAsync(
        string databasePath,
        string sessionId)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                COUNT(*),
                COUNT(DISTINCT logical_event_key),
                COALESCE(SUM(CASE WHEN is_baseline = 1 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN is_baseline = 0 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(
                    CASE WHEN is_baseline = 0
                        THEN delta_total_tokens
                        ELSE 0
                    END), 0),
                MIN(token_ordinal),
                MAX(token_ordinal)
            FROM token_samples
            WHERE provider = 'codex'
              AND session_id = $session_id
              AND quality_epoch = $quality_epoch;
            """;
        command.Parameters.AddWithValue("$session_id", sessionId);
        command.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new LogicalTokenOracle(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.IsDBNull(5) ? null : reader.GetInt64(5),
            reader.IsDBNull(6) ? null : reader.GetInt64(6));
    }

    private static void ExpectExactRowsEqual(
        IReadOnlyDictionary<string, ExactTokenRow> expected,
        IReadOnlyDictionary<string, ExactTokenRow> actual,
        string message)
    {
        Expect(
            expected.Count == actual.Count
            && expected.All(
                pair => actual.TryGetValue(pair.Key, out var row)
                        && row == pair.Value),
            message);
    }

    private static async Task<long> CountCurrentSessionObservationsAsync(
        string databasePath,
        string table,
        string sessionId)
    {
        if (table is not ("messages" or "tool_events"))
        {
            throw new ArgumentOutOfRangeException(nameof(table));
        }

        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
             SELECT COUNT(*)
             FROM {table}
             WHERE provider = 'codex'
               AND session_id = $session_id
               AND quality_epoch = $quality_epoch;
             """;
        command.Parameters.AddWithValue("$session_id", sessionId);
        command.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<long> CountLogicalTokenConflictsAsync(
        string databasePath)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM logical_token_conflicts;";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<long> CountTokenSampleAsync(
        string databasePath,
        string sessionId,
        long totalTokens,
        bool isBaseline)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*)
            FROM token_samples
            WHERE provider = 'codex'
              AND session_id = $session_id
              AND total_tokens = $total_tokens
              AND is_baseline = $is_baseline
              AND quality_epoch = $quality_epoch;
            """;
        command.Parameters.AddWithValue("$session_id", sessionId);
        command.Parameters.AddWithValue("$total_tokens", totalTokens);
        command.Parameters.AddWithValue("$is_baseline", isBaseline ? 1 : 0);
        command.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private sealed record ExactTokenRow(
        string EventKey,
        long DeltaTotalTokens,
        string AllFields);

    private sealed record LogicalTokenOracle(
        long Rows,
        long DistinctLogicalKeys,
        long Baselines,
        long ExactRows,
        long ExactDeltaTokens,
        long? MinimumOrdinal,
        long? MaximumOrdinal);

    private sealed record TokenClassificationRow(
        bool IsBaseline,
        long? DeltaTotalTokens);

    private sealed record SourceLifecycleRow(
        string State,
        int ConsecutiveMissingScans);

    private static async Task RewriteSameLengthAndRestoreWriteTimeAsync(
        string path,
        string oldLine,
        string newLine,
        CancellationToken cancellationToken)
    {
        var before = new FileInfo(path);
        before.Refresh();
        var originalLength = before.Length;
        var originalWriteTime = before.LastWriteTimeUtc;
        var content = await File.ReadAllTextAsync(path, cancellationToken);
        var replacement = content.Replace(
            oldLine,
            newLine,
            StringComparison.Ordinal);
        Expect(
            !string.Equals(content, replacement, StringComparison.Ordinal),
            "The generation-change fixture did not find the token record to replace.");
        Expect(
            Encoding.UTF8.GetByteCount(content)
            == Encoding.UTF8.GetByteCount(replacement),
            "The generation-change fixture is not byte-length preserving.");
        await File.WriteAllTextAsync(path, replacement, cancellationToken);
        File.SetLastWriteTimeUtc(path, originalWriteTime);
        var after = new FileInfo(path);
        after.Refresh();
        Expect(
            after.Length == originalLength
            && after.LastWriteTimeUtc == originalWriteTime,
            "The generation-change fixture did not preserve length and mtime.");
    }

    private static CodexCollector CreateCollector(
        string sessionsRoot,
        TelemetryRepository repository,
        bool enableWatcher,
        int reconciliationFileLimit = 64,
        int warmSessionLimit = 8,
        Func<bool>? canRunColdIndex = null,
        int incrementalReadBytes = 64 * 1024 * 1024,
        int coldIndexDelayMilliseconds = 1,
        int initialTailBytes = 256 * 1024,
        int maximumTailBytes = 8 * 1024 * 1024,
        ISourceTreeAccess? sourceTreeAccess = null,
        int pathRetryBaseMilliseconds = 1000,
        int pathRetryMaximumMilliseconds = 30_000,
        int watcherReconciliationCooldownMilliseconds = 5000,
        int watcherRecoveryBaseMilliseconds = 5000,
        int watcherRecoveryActiveMaximumMilliseconds = 60_000,
        int watcherRecoveryIdleMaximumMilliseconds = 300_000,
        long foregroundFullScanMaximumBytes = 16 * 1024 * 1024,
        bool deferSourceLifecycleUntilColdIndex = false,
        Func<string, long, long, CancellationToken, Task>?
            afterReadBeforeContinuityProofAsync = null,
        TelemetryIngestor? ingestor = null)
    {
        return new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsRoot,
                CaptureMessageContent = true,
                EnableFileSystemWatcher = enableWatcher,
                WarmSessionLimit = warmSessionLimit,
                ForegroundFullScanMaximumBytes = foregroundFullScanMaximumBytes,
                DeferSourceLifecycleUntilColdIndex =
                    deferSourceLifecycleUntilColdIndex,
                ChangeDebounceMilliseconds = 30,
                ColdIndexDelayMilliseconds = coldIndexDelayMilliseconds,
                ColdIndexGatePollMilliseconds = 20,
                CanRunColdIndex = canRunColdIndex,
                IncrementalReadBytes = incrementalReadBytes,
                InitialTailBytes = initialTailBytes,
                MaximumTailBytes = maximumTailBytes,
                PathRetryBaseMilliseconds = pathRetryBaseMilliseconds,
                PathRetryMaximumMilliseconds = pathRetryMaximumMilliseconds,
                ReconciliationFileLimit = reconciliationFileLimit,
                ReconciliationTimeBudgetMilliseconds = 5000,
                WatcherReconciliationCooldownMilliseconds =
                    watcherReconciliationCooldownMilliseconds,
                WatcherRecoveryBaseMilliseconds = watcherRecoveryBaseMilliseconds,
                WatcherRecoveryActiveMaximumMilliseconds =
                    watcherRecoveryActiveMaximumMilliseconds,
                WatcherRecoveryIdleMaximumMilliseconds =
                    watcherRecoveryIdleMaximumMilliseconds,
                AfterReadBeforeContinuityProofAsync =
                    afterReadBeforeContinuityProofAsync
            },
            ingestor ?? new TelemetryIngestor(new CodexEventParser(), repository),
            repository,
            sourceTreeAccess: sourceTreeAccess);
    }

    private sealed class SpecClock(DateTimeOffset initialUtc) : TimeProvider
    {
        private long _utcTicks = initialUtc.UtcTicks;

        public override DateTimeOffset GetUtcNow() =>
            new(Volatile.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
    }

    private static TelemetryIngestor CreateConfigurableIngestor(
        CodexEventParser parser,
        TelemetryRepository repository,
        TimeProvider clock,
        TimeSpan idleEvictionThreshold,
        TimeSpan archivedIdleThreshold,
        TimeSpan evictionSweepInterval,
        int maxResidentStates)
    {
        var ctor = typeof(TelemetryIngestor).GetConstructor(
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            types:
            [
                typeof(CodexEventParser),
                typeof(TelemetryRepository),
                typeof(TokenScope.Core.Configuration.FixtureSources),
                typeof(TimeProvider),
                typeof(TimeSpan?),
                typeof(TimeSpan?),
                typeof(TimeSpan?),
                typeof(int?)
            ],
            modifiers: null);
        Expect(
            ctor is not null,
            "TelemetryIngestor does not expose the exact 8-parameter configurable eviction/reconstruction constructor.");
        return (TelemetryIngestor)ctor!.Invoke(
            [
                parser,
                repository,
                null,
                clock,
                idleEvictionThreshold,
                archivedIdleThreshold,
                evictionSweepInterval,
                maxResidentStates
            ]);
    }

    private static int InvokeEvictColdStates(TelemetryIngestor ingestor)
    {
        var method = typeof(TelemetryIngestor).GetMethod(
            "EvictColdStates",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            types: [typeof(string)],
            modifiers: null);
        Expect(method is not null, "TelemetryIngestor.EvictColdStates helper was not found.");
        return (int)method!.Invoke(ingestor, [null])!;
    }

    private static bool InvokeIsPendingResurrection(
        TelemetryIngestor ingestor,
        string sourcePath)
    {
        var method = typeof(TelemetryIngestor).GetMethod(
            "IsPendingResurrection",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            types: [typeof(string)],
            modifiers: null);
        Expect(method is not null, "TelemetryIngestor.IsPendingResurrection helper was not found.");
        return (bool)method!.Invoke(ingestor, [sourcePath])!;
    }

    private static async Task MarkSchemaV4ReplayAsync(
        TelemetryRepository repository,
        string path)
    {
        var file = new FileInfo(path);
        await repository.UpsertCheckpointAsync(
            new TokenScope.Core.Domain.CollectorCheckpoint(
                path,
                0,
                file.Length,
                file.LastWriteTimeUtc,
                "schema_v4_replay",
                DateTimeOffset.UtcNow));
    }

    private static async Task<TelemetryRepository> CreateRepositoryAsync(string databasePath)
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        return repository;
    }

    private static Fixture CreateFixture()
    {
        var root = Path.Combine(Path.GetTempPath(), "tokenscope-collector-specs", Guid.NewGuid().ToString("N"));
        var sessionsRoot = Path.Combine(root, "sessions", "2026", "07", "26");
        Directory.CreateDirectory(sessionsRoot);
        return new Fixture(root, Path.Combine(root, "spec.db"), sessionsRoot);
    }

    private static string MetaLine(string sessionId, DateTimeOffset timestamp)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "session_meta",
                payload = new { id = sessionId, cwd = @"C:\workspace", cli_version = "1.2.3" }
            });
    }

    private static string ForkMetaLine(
        string sessionId,
        string parentSessionId,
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
                    session_id = parentSessionId,
                    forked_from_id = parentSessionId,
                    parent_thread_id = parentSessionId,
                    cwd = @"C:\workspace",
                    cli_version = "1.2.3"
                }
            });
    }

    private static string SubAgentMetaLine(
        string sessionId,
        string parentSessionId,
        DateTimeOffset timestamp,
        string agentNickname,
        string agentPath)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "session_meta",
                payload = new
                {
                    id = sessionId,
                    session_id = parentSessionId,
                    parent_thread_id = parentSessionId,
                    forked_from_id = parentSessionId,
                    cwd = FixturePath.Rooted("workspace", "child-project"),
                    cli_version = "1.2.3",
                    thread_source = "subagent",
                    source = new
                    {
                        subagent = new
                        {
                            thread_spawn = new
                            {
                                parent_thread_id = parentSessionId,
                                depth = 2,
                                agent_path = agentPath,
                                agent_nickname = agentNickname,
                                agent_role = "worker"
                            }
                        }
                    }
                }
            });
    }

    private static string TokenLine(DateTimeOffset timestamp, long total)
    {
        return TokenLine(timestamp, total, total);
    }

    private static string TokenLine(DateTimeOffset timestamp, long total, long last)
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
        var lastUsage = new
        {
            input_tokens = last,
            cached_input_tokens = 0,
            cache_write_input_tokens = 0,
            output_tokens = 0,
            reasoning_output_tokens = 0,
            total_tokens = last
        };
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
                        last_token_usage = lastUsage,
                        total_token_usage = usage,
                        model_context_window = 1000
                    },
                    rate_limits = new
                    {
                        plan_type = "pro",
                        primary = new { used_percent = 10, window_minutes = 300 }
                    }
                }
            });
    }

    private static string QuotaOnlyTokenLine(DateTimeOffset timestamp)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "event_msg",
                payload = new
                {
                    type = "token_count",
                    info = (object?)null,
                    rate_limits = new
                    {
                        plan_type = "pro",
                        primary = new { used_percent = 10, window_minutes = 300 }
                    }
                }
            });
    }

    private static string SchemaDriftTokenEnvelopeLine(
        DateTimeOffset timestamp)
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
                        total_token_usage = new
                        {
                            input_tokens = 110,
                            output_tokens = 0
                        }
                    }
                }
            });
    }

    private static string ToolLine(DateTimeOffset timestamp, int index)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "response_item",
                payload = new
                {
                    type = "function_call",
                    name = "exec_command",
                    @namespace = "functions",
                    call_id = $"collector-gate-{index}",
                    arguments = "not-retained"
                }
            });
    }

    private static string MessageLine(DateTimeOffset timestamp, string content)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "response_item",
                payload = new
                {
                    type = "message",
                    role = "assistant",
                    content = new[]
                    {
                        new { type = "output_text", text = content }
                    }
                }
            });
    }

    private static string UserMessageLine(DateTimeOffset timestamp, string content)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "event_msg",
                payload = new
                {
                    type = "user_message",
                    message = content
                }
            });
    }

    private static string TurnContextLine(
        DateTimeOffset timestamp,
        string cwd,
        string model)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "turn_context",
                payload = new
                {
                    cwd,
                    model,
                    turn_id = "copied-parent-turn"
                }
            });
    }

    private static string ToolWorkdirLine(
        DateTimeOffset timestamp,
        string callId,
        string workdir)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "response_item",
                payload = new
                {
                    type = "function_call",
                    name = "exec_command",
                    @namespace = "functions",
                    call_id = callId,
                    arguments = JsonSerializer.Serialize(
                        new
                        {
                            cmd = "not-retained",
                            workdir
                        })
                }
            });
    }

    private static string IgnoredLine(
        DateTimeOffset timestamp,
        char value,
        int count)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "ignored",
                payload = new { pad = new string(value, count) }
            });
    }

    private static string CompactedLine(DateTimeOffset timestamp, int paddingBytes)
    {
        return JsonSerializer.Serialize(
            new
            {
                timestamp,
                type = "compacted",
                payload = new
                {
                    replacement_history = new string('c', paddingBytes),
                    window_number = 2
                }
            });
    }

    private static string CompactedLineWithExactUtf8Bytes(
        DateTimeOffset timestamp,
        int totalBytes)
    {
        var empty = CompactedLine(timestamp, 0);
        var paddingBytes = checked(totalBytes - Encoding.UTF8.GetByteCount(empty));
        if (paddingBytes < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(totalBytes),
                "The requested compacted record is smaller than its JSON envelope.");
        }

        return CompactedLine(timestamp, paddingBytes);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("Condition was not met before timeout.");
    }

    private static void QueueCollectorChange(
        CodexCollector collector,
        string path)
    {
        var queueChange = typeof(CodexCollector).GetMethod(
            "QueueChange",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException(
                "Collector change queue method was not found.");
        queueChange.Invoke(collector, [path]);
    }

    private static void SignalWatcherError(CodexCollector collector)
    {
        var onWatcherError = typeof(CodexCollector).GetMethod(
            "OnWatcherError",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException(
                "Collector watcher-error handler was not found.");
        onWatcherError.Invoke(
            collector,
            [collector, new ErrorEventArgs(new IOException("simulated watcher overflow"))]);
    }

    private static async Task WaitForCollectorColdIndexAsync(
        CodexCollector collector,
        TimeSpan timeout)
    {
        var coldIndexer = typeof(CodexCollector).GetField(
            "_coldIndexer",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic)
            ?.GetValue(collector) as Task
            ?? throw new InvalidOperationException(
                "Collector cold-index task was not found.");
        await coldIndexer.WaitAsync(timeout);
    }

    private static void Cleanup(string root)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static bool CheckpointsEqual(
        CollectorCheckpoint expected,
        CollectorCheckpoint actual)
    {
        return actual.SourcePath == expected.SourcePath
               && actual.ByteOffset == expected.ByteOffset
               && actual.FileLength == expected.FileLength
               && actual.LastWriteAt == expected.LastWriteAt
               && actual.PendingReason == expected.PendingReason
               && actual.UpdatedAt == expected.UpdatedAt;
    }

    private sealed record Fixture(string Root, string DatabasePath, string SessionsRoot)
    {
        public string SessionPath(string sessionId)
        {
            return Path.Combine(
                SessionsRoot,
                $"rollout-2026-07-26T02-00-00-{sessionId}.jsonl");
        }
    }

    private sealed class RevealFileAfterFirstScanSourceTreeAccess : ISourceTreeAccess
    {
        private readonly PhysicalSourceTreeAccess _inner = new();
        private readonly string _root;
        private readonly string _revealedPath;
        private int _rootFileEnumerations;

        public RevealFileAfterFirstScanSourceTreeAccess(
            string root,
            string revealedPath)
        {
            _root = Path.GetFullPath(root);
            _revealedPath = Path.GetFullPath(revealedPath);
        }

        public int RootFileEnumerations =>
            Volatile.Read(ref _rootFileEnumerations);

        public IReadOnlyList<string> GetFiles(
            string directory,
            string searchPattern)
        {
            var files = _inner.GetFiles(directory, searchPattern);
            if (!string.Equals(
                    Path.GetFullPath(directory),
                    _root,
                    StringComparison.OrdinalIgnoreCase))
            {
                return files;
            }

            var enumeration = Interlocked.Increment(ref _rootFileEnumerations);
            return enumeration == 1
                ? files
                    .Where(
                        path => !string.Equals(
                            Path.GetFullPath(path),
                            _revealedPath,
                            StringComparison.OrdinalIgnoreCase))
                    .ToArray()
                : files;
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

    private sealed class BlockingCountingSourceTreeAccess : ISourceTreeAccess, IDisposable
    {
        private readonly PhysicalSourceTreeAccess _inner = new();
        private readonly string _root;
        private readonly ConcurrentDictionary<int, RootEnumerationBarrier> _barriers = new();
        private int _rootFileEnumerations;

        public BlockingCountingSourceTreeAccess(string root)
        {
            _root = Path.GetFullPath(root);
        }

        public int RootFileEnumerations =>
            Volatile.Read(ref _rootFileEnumerations);

        public RootEnumerationBarrier BlockRootFileEnumeration(int enumeration)
        {
            var barrier = new RootEnumerationBarrier();
            if (!_barriers.TryAdd(enumeration, barrier))
            {
                barrier.Dispose();
                throw new InvalidOperationException(
                    $"Root enumeration {enumeration} already has a barrier.");
            }

            return barrier;
        }

        public IReadOnlyList<string> GetFiles(
            string directory,
            string searchPattern)
        {
            if (string.Equals(
                    Path.GetFullPath(directory),
                    _root,
                    StringComparison.OrdinalIgnoreCase))
            {
                var enumeration = Interlocked.Increment(
                    ref _rootFileEnumerations);
                if (_barriers.TryRemove(enumeration, out var barrier))
                {
                    barrier.Enter();
                }
            }

            return _inner.GetFiles(directory, searchPattern);
        }

        public IReadOnlyList<string> GetDirectories(string directory) =>
            _inner.GetDirectories(directory);

        public FileAttributes GetAttributes(string path) =>
            _inner.GetAttributes(path);

        public FileInfo GetFileInfo(string path) =>
            _inner.GetFileInfo(path);

        public void Dispose()
        {
            foreach (var barrier in _barriers.Values)
            {
                barrier.Release();
                barrier.Dispose();
            }

            _barriers.Clear();
        }
    }

    private sealed class RootEnumerationBarrier : IDisposable
    {
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _released = new();

        public Task Entered => _entered.Task;

        public void Release()
        {
            _released.Set();
        }

        public void Dispose()
        {
            _released.Dispose();
        }

        public void Enter()
        {
            _entered.TrySetResult();
            if (!_released.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException(
                    "Root enumeration barrier was not released.");
            }
        }
    }
}
