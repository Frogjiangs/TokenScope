using Microsoft.Data.Sqlite;
using TokenScope.Core.Contracts;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed record CollectorBatchCommitResult(
    bool Published,
    int SemanticConflicts)
{
    internal bool QuotaChanged { get; init; }
}

public sealed partial class TelemetryRepository
{
    internal Monitoring.RuntimeOperationMetrics? CollectorMetrics { get; set; }

    private const int MaximumCheckpointBatchPaths = 32;

    internal async Task<IReadOnlyDictionary<string, CollectorCheckpoint>>
        GetCollectorCheckpointsAsync(
            IReadOnlyList<string> sourcePaths,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        if (sourcePaths.Count > MaximumCheckpointBatchPaths)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sourcePaths),
                sourcePaths.Count,
                $"At most {MaximumCheckpointBatchPaths} checkpoint paths may be queried at once.");
        }

        var checkpoints = new Dictionary<string, CollectorCheckpoint>(
            StringComparer.Ordinal);
        if (sourcePaths.Count == 0)
        {
            return checkpoints;
        }

        var distinctPaths = sourcePaths
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var parameterNames = Enumerable
            .Range(0, distinctPaths.Length)
            .Select(static index => $"$source_path_{index}")
            .ToArray();

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            WITH requested(source_path) AS (
                VALUES {string.Join(", ", parameterNames.Select(static name => $"({name})"))}
            )
            SELECT checkpoint.source_path,
                   checkpoint.byte_offset,
                   checkpoint.file_length,
                   checkpoint.last_write_at,
                   checkpoint.pending_reason,
                   checkpoint.updated_at,
                   checkpoint.next_token_ordinal,
                   checkpoint.token_ordinal_contract
            FROM requested
            INNER JOIN collector_checkpoints AS checkpoint
                ON checkpoint.source_path = requested.source_path
            WHERE checkpoint.quality_epoch = $quality_epoch;
            """;
        for (var index = 0; index < distinctPaths.Length; index++)
        {
            AddParameter(command, parameterNames[index], distinctPaths[index]);
        }
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var checkpoint = new CollectorCheckpoint(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                DateTimeOffset.Parse(reader.GetString(3)),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                DateTimeOffset.Parse(reader.GetString(5)))
            {
                NextTokenOrdinal = reader.IsDBNull(6)
                    ? null
                    : reader.GetInt64(6),
                TokenOrdinalContract = reader.IsDBNull(7)
                    ? CodexSemanticContract.UntrustedTokenOrdinalContractId
                    : reader.GetString(7)
            };
            checkpoints[checkpoint.SourcePath] = checkpoint;
        }

        return checkpoints;
    }

    public async Task PublishCollectorStateAsync(
        CollectorCheckpoint checkpoint,
        SourceContinuityMarker marker,
        CancellationToken cancellationToken = default)
    {
        await CommitCollectorTokenBatchAsync(
            Array.Empty<TokenSample>(),
            checkpoint,
            marker,
            cancellationToken);
    }

    public async Task CommitCollectorTokenBatchAsync(
        IReadOnlyList<TokenSample> tokenSamples,
        CollectorCheckpoint checkpoint,
        SourceContinuityMarker marker,
        CancellationToken cancellationToken = default)
    {
        var expectedCheckpoint = await GetCheckpointAsync(
            checkpoint.SourcePath,
            cancellationToken);
        var expectedMarker = await GetSourceContinuityMarkerAsync(
            marker.Scope,
            marker.SourcePath,
            cancellationToken);
        await CommitCollectorBatchAsync(
            tokenSamples,
            Array.Empty<QuotaSampleWrite>(),
            session: null,
            expectedCheckpoint,
            expectedMarker,
            checkpoint,
            marker,
            cancellationToken);
    }

    public Task<CollectorBatchCommitResult> CommitCollectorBatchAsync(
        IReadOnlyList<TokenSample> tokenSamples,
        IReadOnlyList<QuotaSampleWrite> quotaSamples,
        SessionSnapshot? session,
        CollectorCheckpoint? expectedCheckpoint,
        SourceContinuityMarker? expectedMarker,
        CollectorCheckpoint checkpoint,
        SourceContinuityMarker marker,
        CancellationToken cancellationToken = default)
    {
        return CommitCollectorBatchAsync(
            tokenSamples,
            quotaSamples,
            Array.Empty<ToolObservation>(),
            Array.Empty<MessageObservation>(),
            session,
            expectedCheckpoint,
            expectedMarker,
            checkpoint,
            marker,
            cancellationToken);
    }

    public Task<CollectorBatchCommitResult> CommitCollectorBatchAsync(
        IReadOnlyList<TokenSample> tokenSamples,
        IReadOnlyList<QuotaSampleWrite> quotaSamples,
        IReadOnlyList<ToolObservation> toolObservations,
        IReadOnlyList<MessageObservation> messageObservations,
        SessionSnapshot? session,
        CollectorCheckpoint? expectedCheckpoint,
        SourceContinuityMarker? expectedMarker,
        CollectorCheckpoint checkpoint,
        SourceContinuityMarker marker,
        CancellationToken cancellationToken = default)
    {
        return CommitCollectorBatchAsync(
            tokenSamples,
            quotaSamples,
            toolObservations,
            messageObservations,
            Array.Empty<CanonicalSourceObservation>(),
            Array.Empty<MeteringAnomalyV12>(),
            session,
            expectedCheckpoint,
            expectedMarker,
            checkpoint,
            marker,
            cancellationToken);
    }

    public async Task<CollectorBatchCommitResult> CommitCollectorBatchAsync(
        IReadOnlyList<TokenSample> tokenSamples,
        IReadOnlyList<QuotaSampleWrite> quotaSamples,
        IReadOnlyList<ToolObservation> toolObservations,
        IReadOnlyList<MessageObservation> messageObservations,
        IReadOnlyList<CanonicalSourceObservation> sourceObservations,
        IReadOnlyList<MeteringAnomalyV12> meteringAnomalies,
        SessionSnapshot? session,
        CollectorCheckpoint? expectedCheckpoint,
        SourceContinuityMarker? expectedMarker,
        CollectorCheckpoint checkpoint,
        SourceContinuityMarker marker,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tokenSamples);
        ArgumentNullException.ThrowIfNull(quotaSamples);
        ArgumentNullException.ThrowIfNull(toolObservations);
        ArgumentNullException.ThrowIfNull(messageObservations);
        ArgumentNullException.ThrowIfNull(sourceObservations);
        ArgumentNullException.ThrowIfNull(meteringAnomalies);
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(marker);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpoint.SourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(marker.Scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(marker.SourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(marker.Fingerprint);
        if (!string.Equals(
                checkpoint.SourcePath,
                marker.SourcePath,
                StringComparison.Ordinal)
            || checkpoint.ByteOffset != marker.ByteOffset)
        {
            throw new ArgumentException(
                "The checkpoint and continuity marker must describe the same source boundary.");
        }

        if (expectedCheckpoint is not null
            && !string.Equals(
                expectedCheckpoint.SourcePath,
                checkpoint.SourcePath,
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The expected checkpoint must describe the same source.");
        }

        if (expectedMarker is not null
            && (!string.Equals(
                    expectedMarker.Scope,
                    marker.Scope,
                    StringComparison.Ordinal)
                || !string.Equals(
                    expectedMarker.SourcePath,
                    marker.SourcePath,
                    StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                "The expected continuity marker must describe the same source.");
        }

        if (session is not null
            && !string.Equals(
                session.SourcePath,
                checkpoint.SourcePath,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "The session snapshot must describe the collector source.");
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction =
            connection.BeginTransaction(deferred: false);

        var currentCheckpoint = await ReadCheckpointAsync(
            connection,
            transaction,
            checkpoint.SourcePath,
            cancellationToken);
        var currentMarker = await ReadSourceContinuityMarkerAsync(
            connection,
            transaction,
            marker.Scope,
            marker.SourcePath,
            cancellationToken);
        if (currentCheckpoint != expectedCheckpoint
            || currentMarker != expectedMarker)
        {
            throw new InvalidOperationException(
                "The collector boundary changed before the batch could be committed.");
        }

        var semanticConflicts = new List<TokenSample>();
        foreach (var sample in tokenSamples.Where(
                     static item => !string.IsNullOrWhiteSpace(
                         item.LogicalEventKey)))
        {
            if (await InspectExistingLogicalTokenAsync(
                    connection,
                    sample,
                    TokenSampleWriteOutcome.Applied,
                    cancellationToken,
                    transaction)
                == TokenSampleWriteOutcome.SemanticConflict)
            {
                semanticConflicts.Add(sample);
            }
        }

        if (semanticConflicts.Count > 0)
        {
            foreach (var conflict in semanticConflicts)
            {
                if (await HasRecordedSemanticConflictAsync(
                        connection,
                        transaction,
                        conflict,
                        cancellationToken))
                {
                    continue;
                }

                await using var conflictCommand = connection.CreateCommand();
                conflictCommand.Transaction = transaction;
                ConfigureTokenSampleCommand(conflictCommand, conflict);
                await conflictCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            // Publish only the quarantine evidence. The caller must rebuild its
            // optimistic in-memory state from the unchanged durable boundary.
            await WriteAccountingQualityDiagnosticAsync(
                connection,
                cancellationToken,
                transaction,
                force: true);
            await transaction.CommitAsync(cancellationToken);
            return new CollectorBatchCommitResult(
                Published: false,
                SemanticConflicts: semanticConflicts.Count);
        }

        var usageChanged = false;
        var owner = tokenSamples.Count > 0 ? tokenSamples[0].SessionId : null;
        if (tokenSamples.Count > 0)
        {
            await using var tokenCommand = connection.CreateCommand();
            tokenCommand.Transaction = transaction;
            ConfigureTokenSampleCommand(tokenCommand, tokenSamples[0], returnOwner: true);
            foreach (var sample in tokenSamples)
            {
                SetTokenSampleParameters(tokenCommand, sample);
                // Promoting a legacy baseline by logical key can retain the
                // stored spelling of its owner. A mismatch needs a full read.
                if (await tokenCommand.ExecuteScalarAsync(cancellationToken) is not string saved) continue;
                usageChanged = true;
                if (saved != owner || sample.SessionId != owner) owner = null;
            }
        }

        var quotaChanged = false;
        foreach (var quotaSample in quotaSamples)
        {
            quotaChanged |= await InsertQuotaSampleCoreAsync(
                connection,
                transaction,
                quotaSample,
                cancellationToken);
        }

        foreach (var sourceObservation in sourceObservations)
        {
            await StoreCanonicalSourceObservationCoreAsync(
                connection,
                transaction,
                sourceObservation,
                cancellationToken);
        }

        foreach (var anomaly in meteringAnomalies)
        {
            await RecordMeteringAnomalyV12CoreAsync(
                connection,
                transaction,
                anomaly,
                cancellationToken);
        }

        var filterChanged = session is not null;
        foreach (var toolObservation in toolObservations)
        {
            filterChanged |= await InsertToolObservationCoreAsync(
                connection,
                transaction,
                toolObservation,
                cancellationToken);
        }

        foreach (var messageObservation in messageObservations)
        {
            await InsertMessageCoreAsync(
                connection,
                transaction,
                messageObservation,
                cancellationToken);
        }

        if (session is not null)
        {
            await UpsertSessionCoreAsync(
                connection,
                transaction,
                session,
                updateSourceLifecycle: true,
                cancellationToken);
        }

        await using (var checkpointCommand = connection.CreateCommand())
        {
            checkpointCommand.Transaction = transaction;
            checkpointCommand.CommandText =
                """
                INSERT INTO collector_checkpoints (
                    source_path,
                    byte_offset,
                    file_length,
                    last_write_at,
                    pending_reason,
                    next_token_ordinal,
                    token_ordinal_contract,
                    updated_at,
                    quality_epoch
                ) VALUES (
                    $source_path,
                    $byte_offset,
                    $file_length,
                    $last_write_at,
                    $pending_reason,
                    $next_token_ordinal,
                    $token_ordinal_contract,
                    $updated_at,
                    $quality_epoch
                )
                ON CONFLICT(source_path) DO UPDATE SET
                    byte_offset = excluded.byte_offset,
                    file_length = excluded.file_length,
                    last_write_at = excluded.last_write_at,
                    pending_reason = excluded.pending_reason,
                    next_token_ordinal =
                        excluded.next_token_ordinal,
                    token_ordinal_contract =
                        excluded.token_ordinal_contract,
                    updated_at = excluded.updated_at,
                    quality_epoch = excluded.quality_epoch;
                """;
            AddParameter(
                checkpointCommand,
                "$source_path",
                checkpoint.SourcePath);
            AddParameter(
                checkpointCommand,
                "$byte_offset",
                checkpoint.ByteOffset);
            AddParameter(
                checkpointCommand,
                "$file_length",
                checkpoint.FileLength);
            AddParameter(
                checkpointCommand,
                "$last_write_at",
                checkpoint.LastWriteAt.UtcDateTime.ToString("O"));
            AddParameter(
                checkpointCommand,
                "$pending_reason",
                checkpoint.PendingReason);
            AddParameter(
                checkpointCommand,
                "$next_token_ordinal",
                checkpoint.NextTokenOrdinal);
            AddParameter(
                checkpointCommand,
                "$token_ordinal_contract",
                checkpoint.TokenOrdinalContract);
            AddParameter(
                checkpointCommand,
                "$updated_at",
                checkpoint.UpdatedAt.UtcDateTime.ToString("O"));
            AddParameter(
                checkpointCommand,
                "$quality_epoch",
                CurrentQualityEpoch);
            await checkpointCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var markerCommand = connection.CreateCommand())
        {
            markerCommand.Transaction = transaction;
            markerCommand.CommandText =
                """
                INSERT INTO source_continuity_markers (
                    scope,
                    source_path,
                    byte_offset,
                    fingerprint,
                    updated_at,
                    quality_epoch
                ) VALUES (
                    $scope,
                    $source_path,
                    $byte_offset,
                    $fingerprint,
                    $updated_at,
                    $quality_epoch
                )
                ON CONFLICT(scope, source_path) DO UPDATE SET
                    byte_offset = excluded.byte_offset,
                    fingerprint = excluded.fingerprint,
                    updated_at = excluded.updated_at,
                    quality_epoch = excluded.quality_epoch;
                """;
            AddParameter(markerCommand, "$scope", marker.Scope);
            AddParameter(
                markerCommand,
                "$source_path",
                marker.SourcePath);
            AddParameter(
                markerCommand,
                "$byte_offset",
                marker.ByteOffset);
            AddParameter(
                markerCommand,
                "$fingerprint",
                marker.Fingerprint);
            AddParameter(
                markerCommand,
                "$updated_at",
                marker.UpdatedAt.UtcDateTime.ToString("O"));
            AddParameter(
                markerCommand,
                "$quality_epoch",
                CurrentQualityEpoch);
            await markerCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        if (tokenSamples.Count > 0)
        {
            await WriteAccountingQualityDiagnosticAsync(
                connection,
                cancellationToken,
                transaction);
        }
        using (CollectorMetrics?.Measure("collector.tail.commit"))
            await CommitOverviewAsync(transaction, usageChanged, cancellationToken, owner);
        if (usageChanged || quotaChanged) MarkCodexCommitted();
        if (filterChanged) MarkRunwayFilterCommitted();
        return new CollectorBatchCommitResult(
            Published: true,
            SemanticConflicts: 0) { QuotaChanged = quotaChanged };
    }

    private static async Task<CollectorCheckpoint?> ReadCheckpointAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT source_path, byte_offset, file_length, last_write_at,
                   pending_reason, updated_at, next_token_ordinal,
                   token_ordinal_contract
            FROM collector_checkpoints
            WHERE source_path = $source_path
              AND quality_epoch = $quality_epoch;
            """;
        AddParameter(command, "$source_path", sourcePath);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new CollectorCheckpoint(
            reader.GetString(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            DateTimeOffset.Parse(reader.GetString(3)),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            DateTimeOffset.Parse(reader.GetString(5)))
        {
            NextTokenOrdinal = reader.IsDBNull(6)
                ? null
                : reader.GetInt64(6),
            TokenOrdinalContract = reader.IsDBNull(7)
                ? CodexSemanticContract.UntrustedTokenOrdinalContractId
                : reader.GetString(7)
        };
    }

    private static async Task<SourceContinuityMarker?> ReadSourceContinuityMarkerAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string scope,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT scope, source_path, byte_offset, fingerprint, updated_at
            FROM source_continuity_markers
            WHERE scope = $scope
              AND source_path = $source_path
              AND quality_epoch = $quality_epoch;
            """;
        AddParameter(command, "$scope", scope);
        AddParameter(command, "$source_path", sourcePath);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new SourceContinuityMarker(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt64(2),
            reader.GetString(3),
            DateTimeOffset.Parse(reader.GetString(4)));
    }
}
