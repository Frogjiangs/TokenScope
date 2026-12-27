using Microsoft.Data.Sqlite;
using TokenScope.Core.Contracts;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

internal static class CanonicalMeteringContractSpecs
{
    public static async Task RunAsync()
    {
        await SchemaV10UpgradeIsAdditiveIdempotentAndRollbackSafeAsync();
        await MultipleObservationsOwnOneEventExactlyOnceAsync();
        await NonDetailedRepresentationsCannotBecomePrimaryAsync();
        await CountedFactsAndPrimaryEvidenceAreImmutableAsync();
    }

    private static async Task
        SchemaV10UpgradeIsAdditiveIdempotentAndRollbackSafeAsync()
    {
        var root = CreateTempRoot();
        var databasePath = Path.Combine(root, "rollback.db");
        try
        {
            await using (var setup = Open(databasePath))
            {
                await setup.OpenAsync();
                await ExecuteAsync(
                    setup,
                    """
                    PRAGMA user_version = 10;
                    CREATE VIEW source_observations AS SELECT 1 AS incompatible;
                    """);
            }

            var repository = new TelemetryRepository(databasePath);
            await ExpectSqliteFailureAsync(
                () => repository.InitializeAsync(),
                "A malformed v10 predecessor must fail the additive migration.");

            await using (var inspectFailure = Open(databasePath))
            {
                await inspectFailure.OpenAsync();
                Expect(
                    await ScalarLongAsync(inspectFailure, "PRAGMA user_version;") == 10,
                    "A failed migration changed the v10 user_version.");
                Expect(
                    await ObjectCountAsync(inspectFailure, "canonical_token_events") == 0
                    && await ObjectCountAsync(inspectFailure, "event_evidence") == 0
                    && await ObjectCountAsync(inspectFailure, "quota_sample_admissions") == 0
                    && await ObjectCountAsync(inspectFailure, "confirmed_quota_resets") == 0,
                    "A failed migration leaked v11 or v12 contract objects.");
                await ExecuteAsync(inspectFailure, "DROP VIEW source_observations;");
            }

            await repository.InitializeAsync();
            await repository.InitializeAsync();
            var status = await repository.GetCanonicalMeteringContractStatusAsync();
            Expect(
                status.SchemaVersion == 12
                && status.ShadowQualityEpoch
                    == CanonicalMeteringContract.ShadowQualityEpoch
                && !status.ShadowEpochActivated,
                "The idempotent v10-to-v12 migration activated or mis-versioned the shadow contract.");

            await using var inspectSuccess = Open(databasePath);
            await inspectSuccess.OpenAsync();
            var columns = await ReadColumnNamesAsync(
                inspectSuccess,
                "source_observations");
            Expect(
                await ObjectCountAsync(inspectSuccess, "quota_sample_admissions") == 1
                && await ObjectCountAsync(inspectSuccess, "confirmed_quota_resets") == 1
                && await ObjectCountAsync(inspectSuccess, "admitted_quota_samples_v12") == 1
                && await ScalarLongAsync(
                    inspectSuccess,
                    "SELECT COUNT(*) FROM accounting_quality_epochs WHERE epoch = 2 AND activated_at IS NULL;") == 1
                && await ScalarLongAsync(
                    inspectSuccess,
                    "SELECT COUNT(*) FROM accounting_quality_epochs WHERE epoch = 3;") == 0,
                "Schema 12 sidecars were missing or canonical epoch activation changed.");
            Expect(
                !columns.Contains("source_path", StringComparer.OrdinalIgnoreCase)
                && !columns.Contains("raw_path", StringComparer.OrdinalIgnoreCase)
                && !columns.Contains("payload", StringComparer.OrdinalIgnoreCase)
                && !columns.Contains("raw_payload", StringComparer.OrdinalIgnoreCase)
                && !columns.Contains("raw_json", StringComparer.OrdinalIgnoreCase)
                && columns.Contains(
                    "source_locator_hash",
                    StringComparer.OrdinalIgnoreCase)
                && columns.Contains(
                    "payload_fingerprint",
                    StringComparer.OrdinalIgnoreCase),
                "The source observation contract retained a raw path or raw payload field.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task MultipleObservationsOwnOneEventExactlyOnceAsync()
    {
        var root = CreateTempRoot();
        var databasePath = Path.Combine(root, "exactly-once.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var active = Observation(
                "obs-active",
                "active-source",
                "1",
                SourceRepresentationKind.DetailedTokenEvent);
            var archived = Observation(
                "obs-archive",
                "archive-source",
                "1",
                SourceRepresentationKind.ArchivedCopy);
            var tokenEvent = ExactEvent("event-1", "thread-1", total: 100);

            Expect(
                await repository.StoreCanonicalSourceObservationAsync(active)
                    == CanonicalMeteringWriteOutcome.Applied
                && await repository.StoreCanonicalSourceObservationAsync(archived)
                    == CanonicalMeteringWriteOutcome.Applied
                && await repository.StoreCanonicalTokenEventAsync(tokenEvent)
                    == CanonicalMeteringWriteOutcome.Applied,
                "The canonical bundle could not be staged.");
            await repository.AttachCanonicalEventEvidenceAsync(
                Evidence(
                    tokenEvent,
                    active.ObservationId,
                    EventEvidenceRelation.PrimaryEvidence));
            await repository.AttachCanonicalEventEvidenceAsync(
                Evidence(
                    tokenEvent,
                    archived.ObservationId,
                    EventEvidenceRelation.Duplicates));
            await ExpectSqliteFailureAsync(
                () => repository.AttachCanonicalEventEvidenceAsync(
                    Evidence(
                        tokenEvent,
                        archived.ObservationId,
                        EventEvidenceRelation.PrimaryEvidence)),
                "The archived duplicate silently replaced its evidence relation.");
            Expect(
                await repository.PublishCanonicalTokenEventAsync(
                    tokenEvent.QualityEpoch,
                    tokenEvent.AccountingContractId,
                    tokenEvent.CanonicalEventId)
                    == CanonicalMeteringWriteOutcome.Applied,
                "The evidence-backed event was not published.");

            Expect(
                await repository.StoreCanonicalSourceObservationAsync(active)
                    == CanonicalMeteringWriteOutcome.Duplicate
                && await repository.StoreCanonicalTokenEventAsync(tokenEvent)
                    == CanonicalMeteringWriteOutcome.Duplicate
                && await repository.AttachCanonicalEventEvidenceAsync(
                    Evidence(
                        tokenEvent,
                        archived.ObservationId,
                        EventEvidenceRelation.Duplicates))
                    == CanonicalMeteringWriteOutcome.Duplicate
                && await repository.PublishCanonicalTokenEventAsync(
                    tokenEvent.QualityEpoch,
                    tokenEvent.AccountingContractId,
                    tokenEvent.CanonicalEventId)
                    == CanonicalMeteringWriteOutcome.Duplicate,
                "Replay was not idempotent.");

            var status = await repository.GetCanonicalMeteringContractStatusAsync();
            Expect(
                status.ObservationCount == 2
                && status.EventCount == 1
                && status.ExactCountedEventCount == 1
                && status.EvidenceCount == 2,
                "Multiple source observations changed the exactly-once event count.");

            var otherEvent = ExactEvent("event-2", "thread-2", total: 50);
            await repository.StoreCanonicalTokenEventAsync(otherEvent);
            await ExpectSqliteFailureAsync(
                () => repository.AttachCanonicalEventEvidenceAsync(
                    Evidence(
                        otherEvent,
                        active.ObservationId,
                        EventEvidenceRelation.PrimaryEvidence)),
                "One source observation became primary evidence for two events.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task NonDetailedRepresentationsCannotBecomePrimaryAsync()
    {
        var root = CreateTempRoot();
        var databasePath = Path.Combine(root, "representations.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var forbiddenKinds = new[]
            {
                SourceRepresentationKind.CumulativeSnapshot,
                SourceRepresentationKind.Summary,
                SourceRepresentationKind.LiveNotification,
                SourceRepresentationKind.OtelDelivery
            };

            for (var index = 0; index < forbiddenKinds.Length; index++)
            {
                var observation = Observation(
                    $"obs-{index}",
                    $"source-{index}",
                    "1",
                    forbiddenKinds[index]);
                var tokenEvent = ExactEvent(
                    $"representation-{index}",
                    $"thread-{index}",
                    total: 10 + index);
                await repository.StoreCanonicalSourceObservationAsync(observation);
                await repository.StoreCanonicalTokenEventAsync(tokenEvent);
                await ExpectSqliteFailureAsync(
                    () => repository.AttachCanonicalEventEvidenceAsync(
                        Evidence(
                            tokenEvent,
                            observation.ObservationId,
                            EventEvidenceRelation.PrimaryEvidence)),
                    $"{forbiddenKinds[index]} became primary evidence.");

                await repository.AttachCanonicalEventEvidenceAsync(
                    Evidence(
                        tokenEvent,
                        observation.ObservationId,
                        forbiddenKinds[index] is SourceRepresentationKind.Summary
                            or SourceRepresentationKind.CumulativeSnapshot
                                ? EventEvidenceRelation.Summarizes
                                : EventEvidenceRelation.Corroborates));
                await ExpectSqliteFailureAsync(
                    () => repository.PublishCanonicalTokenEventAsync(
                        tokenEvent.QualityEpoch,
                        tokenEvent.AccountingContractId,
                        tokenEvent.CanonicalEventId),
                    "An event without primary detailed evidence became counted.");
            }

            var spoofedDetailed = Observation(
                "obs-spoofed-otel",
                "otel-source",
                "1",
                SourceRepresentationKind.DetailedTokenEvent);
            var spoofedEvent = ExactEvent("spoofed-otel", "thread-otel", 20);
            await repository.StoreCanonicalSourceObservationAsync(spoofedDetailed);
            await repository.StoreCanonicalTokenEventAsync(spoofedEvent);
            await ExpectSqliteFailureAsync(
                () => repository.AttachCanonicalEventEvidenceAsync(
                    Evidence(
                        spoofedEvent,
                        spoofedDetailed.ObservationId,
                        EventEvidenceRelation.PrimaryEvidence) with
                    {
                        Authority = EventEvidenceAuthority.Otel
                    }),
                "OTel authority became primary by claiming a detailed representation.");

            Expect(
                (await repository.GetCanonicalMeteringContractStatusAsync())
                    .ExactCountedEventCount == 0,
                "A cumulative, summary, live, or OTel representation entered exact totals.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CountedFactsAndPrimaryEvidenceAreImmutableAsync()
    {
        var root = CreateTempRoot();
        var databasePath = Path.Combine(root, "immutability.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var observation = Observation(
                "obs-primary",
                "source-primary",
                "1",
                SourceRepresentationKind.DetailedTokenEvent);
            var tokenEvent = ExactEvent("immutable", "thread-owner", total: 25);
            await repository.StoreCanonicalSourceObservationAsync(observation);
            await repository.StoreCanonicalTokenEventAsync(tokenEvent);
            await repository.AttachCanonicalEventEvidenceAsync(
                Evidence(
                    tokenEvent,
                    observation.ObservationId,
                    EventEvidenceRelation.PrimaryEvidence));
            await repository.PublishCanonicalTokenEventAsync(
                tokenEvent.QualityEpoch,
                tokenEvent.AccountingContractId,
                tokenEvent.CanonicalEventId);

            await using var connection = Open(databasePath);
            await connection.OpenAsync();
            await ExpectSqliteFailureAsync(
                () => ExecuteAsync(
                    connection,
                    """
                    UPDATE canonical_token_events
                    SET owner_thread_id = 'different-owner'
                    WHERE status = 'counted';
                    """),
                "A counted event owner was mutable.");
            await ExpectSqliteFailureAsync(
                () => ExecuteAsync(
                    connection,
                    """
                    UPDATE canonical_token_events
                    SET delta_total_tokens = 999
                    WHERE status = 'counted';
                    """),
                "A counted event delta was mutable.");
            await ExpectSqliteFailureAsync(
                () => ExecuteAsync(
                    connection,
                    "UPDATE canonical_token_events SET status = 'staged' WHERE status = 'counted';"),
                "A counted event returned to staged status.");
            await ExpectSqliteFailureAsync(
                () => ExecuteAsync(
                    connection,
                    "DELETE FROM event_evidence WHERE relation = 'primary_evidence';"),
                "Primary evidence for a counted event was deletable.");
            Expect(
                await ScalarLongAsync(
                    connection,
                    "SELECT SUM(delta_total_tokens) FROM canonical_exact_token_events;")
                    == 25,
                "The immutable canonical exact view changed after rejected writes.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static CanonicalSourceObservation Observation(
        string observationId,
        string sourceInstanceId,
        string sourcePosition,
        SourceRepresentationKind representationKind)
    {
        return new CanonicalSourceObservation(
            CanonicalMeteringContract.ShadowQualityEpoch,
            observationId,
            sourceInstanceId,
            "codex_jsonl",
            new string('a', 64),
            SourceGeneration: 0,
            sourcePosition,
            DateTimeOffset.Parse("2026-08-11T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-10T23:59:59Z"),
            "codex-jsonl-fixture-v1",
            "tokenscope-parser-fixture-v1",
            new string('b', 64),
            representationKind,
            "collection-fixture-1",
            SourceObservationParseStatus.Parsed);
    }

    private static CanonicalTokenEvent ExactEvent(
        string suffix,
        string ownerThreadId,
        long total)
    {
        return new CanonicalTokenEvent(
            CanonicalMeteringContract.ShadowQualityEpoch,
            $"{CanonicalMeteringContract.ContractId}:{suffix}",
            CanonicalMeteringContract.ContractId,
            "codex",
            ownerThreadId,
            DateTimeOffset.Parse("2026-08-10T23:59:59Z"),
            DeltaInputTokens: total,
            DeltaCachedInputTokens: 0,
            DeltaCacheWriteInputTokens: 0,
            DeltaOutputTokens: 0,
            DeltaReasoningOutputTokens: 0,
            DeltaTotalTokens: total,
            CanonicalTokenExactness.Exact,
            CanonicalTokenCompleteness.Complete,
            CanonicalTokenEventStatus.Staged,
            new string('c', 64));
    }

    private static CanonicalEventEvidence Evidence(
        CanonicalTokenEvent tokenEvent,
        string observationId,
        EventEvidenceRelation relation)
    {
        return new CanonicalEventEvidence(
            tokenEvent.QualityEpoch,
            tokenEvent.AccountingContractId,
            tokenEvent.CanonicalEventId,
            observationId,
            relation,
            EventEvidenceAuthority.OfficialLocalStore,
            $"fixture_{relation.ToString().ToLowerInvariant()}");
    }

    private static async Task ExpectSqliteFailureAsync(
        Func<Task> action,
        string message)
    {
        try
        {
            await action();
        }
        catch (SqliteException)
        {
            return;
        }

        throw new InvalidOperationException(message);
    }

    private static async Task<long> ObjectCountAsync(
        SqliteConnection connection,
        string name)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sqlite_schema WHERE name = $name;";
        command.Parameters.AddWithValue("$name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<HashSet<string>> ReadColumnNamesAsync(
        SqliteConnection connection,
        string table)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await command.ExecuteReaderAsync();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(1));
        }

        return names;
    }

    private static async Task<long> ScalarLongAsync(
        SqliteConnection connection,
        string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static SqliteConnection Open(string databasePath) =>
        new(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                ForeignKeys = true,
                Pooling = false
            }.ToString());

    private static string CreateTempRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-canonical-metering-specs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
