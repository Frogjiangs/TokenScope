using System.IO.Compression;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.History;

namespace TokenScope.Core.Storage;

public sealed record HistoryFingerprintCompactionStatus(
    string Mode,
    long LegacyRows,
    long CompactSources,
    long DirtySources,
    long FailedSources,
    long CompactFingerprints,
    long CompressedBytes,
    DateTimeOffset? LastUpdatedAt);

public sealed record HistoryFingerprintCompactionBatchResult(
    int SourcesCompacted,
    long FingerprintsCompacted,
    long CompressedBytes,
    int SourcesRemaining,
    IReadOnlyList<string> FailureCodes);

public sealed record HistoryFingerprintParityResult(
    bool IsMatch,
    long SourcesCompared,
    long FingerprintsCompared,
    string? FailureCode);

public sealed partial class TelemetryRepository
{
    private const int HistoryFingerprintChunkSize = 2048;
    private const string HistoryFingerprintModeShadow = "shadow";
    private const string HistoryFingerprintModePrimary = "primary";

    private static async Task InitializeHistoryFingerprintV10SchemaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS history_fingerprint_v10_meta (
                singleton INTEGER NOT NULL PRIMARY KEY CHECK(singleton = 1),
                mode TEXT NOT NULL CHECK(mode IN ('shadow', 'primary')),
                promoted_at TEXT,
                legacy_dropped INTEGER NOT NULL DEFAULT 0 CHECK(legacy_dropped IN (0, 1)),
                updated_at TEXT NOT NULL
            );
            INSERT OR IGNORE INTO history_fingerprint_v10_meta (
                singleton, mode, promoted_at, legacy_dropped, updated_at
            ) VALUES (1, 'shadow', NULL, 0, CURRENT_TIMESTAMP);

            CREATE TABLE IF NOT EXISTS history_fingerprint_v10_sources (
                quality_epoch INTEGER NOT NULL,
                replay_contract_version INTEGER NOT NULL,
                source_path TEXT NOT NULL,
                state TEXT NOT NULL CHECK(state IN ('dirty', 'clean', 'failed')),
                active_generation INTEGER NOT NULL DEFAULT 0,
                fingerprint_count INTEGER NOT NULL DEFAULT 0,
                sequence_sha256 TEXT,
                compressed_bytes INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL,
                last_error_code TEXT,
                PRIMARY KEY (quality_epoch, replay_contract_version, source_path)
            );

            CREATE TABLE IF NOT EXISTS history_fingerprint_v10_chunks (
                quality_epoch INTEGER NOT NULL,
                replay_contract_version INTEGER NOT NULL,
                source_path TEXT NOT NULL,
                generation INTEGER NOT NULL,
                chunk_ordinal INTEGER NOT NULL,
                first_token_ordinal INTEGER NOT NULL,
                fingerprint_count INTEGER NOT NULL,
                sequence_sha256 TEXT NOT NULL,
                payload BLOB NOT NULL,
                PRIMARY KEY (
                    quality_epoch,
                    replay_contract_version,
                    source_path,
                    generation,
                    chunk_ordinal)
            );
            CREATE INDEX IF NOT EXISTS ix_history_fingerprint_v10_chunks_source
                ON history_fingerprint_v10_chunks (
                    quality_epoch,
                    replay_contract_version,
                    source_path,
                    generation,
                    chunk_ordinal);

            CREATE TABLE IF NOT EXISTS history_fingerprint_v10_delta (
                quality_epoch INTEGER NOT NULL,
                replay_contract_version INTEGER NOT NULL,
                source_path TEXT NOT NULL,
                token_ordinal INTEGER NOT NULL,
                input_tokens INTEGER NOT NULL,
                cached_input_tokens INTEGER NOT NULL,
                cache_write_input_tokens INTEGER NOT NULL,
                output_tokens INTEGER NOT NULL,
                reasoning_output_tokens INTEGER NOT NULL,
                total_tokens INTEGER NOT NULL,
                last_input_tokens INTEGER,
                last_cached_input_tokens INTEGER,
                last_cache_write_input_tokens INTEGER,
                last_output_tokens INTEGER,
                last_reasoning_output_tokens INTEGER,
                last_total_tokens INTEGER,
                context_window INTEGER,
                PRIMARY KEY (
                    quality_epoch,
                    replay_contract_version,
                    source_path,
                    token_ordinal)
            );

            INSERT OR IGNORE INTO history_fingerprint_v10_sources (
                quality_epoch,
                replay_contract_version,
                source_path,
                state,
                updated_at)
            SELECT
                quality_epoch,
                replay_contract_version,
                source_path,
                'dirty',
                CURRENT_TIMESTAMP
            FROM history_backfill_files
            WHERE quality_epoch = 1
              AND replay_contract_version = 2;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> IsHistoryFingerprintV10PrimaryAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT mode FROM history_fingerprint_v10_meta WHERE singleton = 1;";
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return string.Equals(
            Convert.ToString(value),
            HistoryFingerprintModePrimary,
            StringComparison.Ordinal);
    }

    // An active writer cannot update an existing v10 source, even in shadow mode.
    // Track outstanding legacy appends in scheduling metadata until compaction
    // atomically installs the new generation and retires its marker.
    private static async Task MarkActiveShadowDirtyAsync(SqliteConnection connection,
        SqliteTransaction transaction, SourceContinuityMarker marker, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO history_fingerprint_v10_sources
                (quality_epoch,replay_contract_version,source_path,state,updated_at)
            VALUES ($epoch,$contract,$path,'dirty',CURRENT_TIMESTAMP);
            SELECT state FROM history_fingerprint_v10_sources
            WHERE quality_epoch=$epoch AND replay_contract_version=$contract AND source_path=$path;
            """;
        AddParameter(command, "$epoch", CurrentQualityEpoch);
        AddParameter(command, "$contract", CurrentHistoryReplayContract);
        AddParameter(command, "$path", marker.SourcePath);
        var state = await command.ExecuteScalarAsync(token);
        if (state is null) throw new InvalidDataException("conflict");
        // Only the marker's presence is ever asked for.
        const string scope = "history-v10-shadow-dirty";
        if (state is "clean" && await ReadStoredContinuityMarkerAsync(
                connection, transaction, scope, marker.SourcePath, token) is null)
            await UpsertSourceContinuityMarkerCoreAsync(connection, transaction, marker with { Scope = scope }, token);
    }

    private const string EffectiveFingerprintSources = """
        WITH effective_sources AS (
            SELECT s.quality_epoch, s.replay_contract_version, s.source_path,
                   s.fingerprint_count, s.compressed_bytes, s.updated_at,
                   CASE WHEN s.state='clean' AND m.source_path IS NOT NULL
                        THEN 'dirty' ELSE s.state END AS state
            FROM history_fingerprint_v10_sources s
            LEFT JOIN source_continuity_markers m ON m.scope='history-v10-shadow-dirty'
                AND m.source_path=s.source_path AND m.quality_epoch=s.quality_epoch
        )

        """;

    private static async Task MarkHistoryFingerprintV10DirtyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO history_fingerprint_v10_sources (
                quality_epoch, replay_contract_version, source_path,
                state, active_generation, fingerprint_count,
                compressed_bytes, updated_at, last_error_code)
            VALUES (
                $quality_epoch, $replay_contract_version, $source_path,
                'dirty', 0, 0, 0, CURRENT_TIMESTAMP, NULL)
            ON CONFLICT(quality_epoch, replay_contract_version, source_path)
            DO UPDATE SET
                state = 'dirty',
                updated_at = excluded.updated_at,
                last_error_code = NULL;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$replay_contract_version", CurrentHistoryReplayContract);
        AddParameter(command, "$source_path", sourcePath);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertHistoryFingerprintV10DeltaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<HistoryTokenFingerprint> fingerprints,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO history_fingerprint_v10_delta (
                quality_epoch, replay_contract_version, source_path, token_ordinal,
                input_tokens, cached_input_tokens, cache_write_input_tokens,
                output_tokens, reasoning_output_tokens, total_tokens,
                last_input_tokens, last_cached_input_tokens,
                last_cache_write_input_tokens, last_output_tokens,
                last_reasoning_output_tokens, last_total_tokens, context_window)
            VALUES (
                $quality_epoch, $replay_contract_version, $source_path, $token_ordinal,
                $input_tokens, $cached_input_tokens, $cache_write_input_tokens,
                $output_tokens, $reasoning_output_tokens, $total_tokens,
                $last_input_tokens, $last_cached_input_tokens,
                $last_cache_write_input_tokens, $last_output_tokens,
                $last_reasoning_output_tokens, $last_total_tokens, $context_window)
            ON CONFLICT(
                quality_epoch, replay_contract_version, source_path, token_ordinal)
            DO UPDATE SET
                input_tokens = excluded.input_tokens,
                cached_input_tokens = excluded.cached_input_tokens,
                cache_write_input_tokens = excluded.cache_write_input_tokens,
                output_tokens = excluded.output_tokens,
                reasoning_output_tokens = excluded.reasoning_output_tokens,
                total_tokens = excluded.total_tokens,
                last_input_tokens = excluded.last_input_tokens,
                last_cached_input_tokens = excluded.last_cached_input_tokens,
                last_cache_write_input_tokens = excluded.last_cache_write_input_tokens,
                last_output_tokens = excluded.last_output_tokens,
                last_reasoning_output_tokens = excluded.last_reasoning_output_tokens,
                last_total_tokens = excluded.last_total_tokens,
                context_window = excluded.context_window;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$replay_contract_version", CurrentHistoryReplayContract);
        AddParameter(command, "$source_path", fingerprints[0].SourcePath);
        AddParameter(command, "$token_ordinal", fingerprints[0].TokenOrdinal);
        AddTokenUsageParameters(command, fingerprints[0].Total, string.Empty);
        AddTokenUsageParameters(command, fingerprints[0].Last, "last_");
        AddParameter(command, "$context_window", fingerprints[0].ContextWindow);
        foreach (var fingerprint in fingerprints)
        {
            command.Parameters["$source_path"].Value = fingerprint.SourcePath;
            command.Parameters["$token_ordinal"].Value = fingerprint.TokenOrdinal;
            SetTokenUsageParameterValues(command, fingerprint.Total, string.Empty);
            SetTokenUsageParameterValues(command, fingerprint.Last, "last_");
            command.Parameters["$context_window"].Value =
                (object?)fingerprint.ContextWindow ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task ReassociateHistoryFingerprintV10Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string previousSourcePath,
        string currentSourcePath,
        CancellationToken cancellationToken)
    {
        var primary = await IsHistoryFingerprintV10PrimaryAsync(
            connection,
            transaction,
            cancellationToken);
        if (!primary)
        {
            await using var reset = connection.CreateCommand();
            reset.Transaction = transaction;
            reset.CommandText =
                """
                DELETE FROM history_fingerprint_v10_chunks
                WHERE quality_epoch = $quality_epoch
                  AND replay_contract_version = $replay_contract_version
                  AND source_path IN ($previous, $current);
                DELETE FROM history_fingerprint_v10_delta
                WHERE quality_epoch = $quality_epoch
                  AND replay_contract_version = $replay_contract_version
                  AND source_path IN ($previous, $current);
                DELETE FROM history_fingerprint_v10_sources
                WHERE quality_epoch = $quality_epoch
                  AND replay_contract_version = $replay_contract_version
                  AND source_path IN ($previous, $current);
                """;
            AddParameter(reset, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(reset, "$replay_contract_version", CurrentHistoryReplayContract);
            AddParameter(reset, "$previous", previousSourcePath);
            AddParameter(reset, "$current", currentSourcePath);
            await reset.ExecuteNonQueryAsync(cancellationToken);
            await MarkHistoryFingerprintV10DirtyAsync(
                connection,
                transaction,
                currentSourcePath,
                cancellationToken);
            return;
        }

        await using (var collision = connection.CreateCommand())
        {
            collision.Transaction = transaction;
            collision.CommandText =
                """
                SELECT EXISTS (
                    SELECT 1 FROM history_fingerprint_v10_sources
                    WHERE quality_epoch = $quality_epoch
                      AND replay_contract_version = $replay_contract_version
                      AND source_path = $current
                ) OR EXISTS (
                    SELECT 1 FROM history_fingerprint_v10_delta
                    WHERE quality_epoch = $quality_epoch
                      AND replay_contract_version = $replay_contract_version
                      AND source_path = $current
                );
                """;
            AddParameter(collision, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(collision, "$replay_contract_version", CurrentHistoryReplayContract);
            AddParameter(collision, "$current", currentSourcePath);
            if (Convert.ToInt32(await collision.ExecuteScalarAsync(cancellationToken)) != 0)
            {
                throw new InvalidOperationException(
                    "Fingerprint v10 reassociation target already exists.");
            }
        }

        foreach (var table in new[]
                 {
                     "history_fingerprint_v10_sources",
                     "history_fingerprint_v10_chunks",
                     "history_fingerprint_v10_delta"
                 })
        {
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText =
                $"UPDATE {table} SET source_path = $current "
                + "WHERE quality_epoch = $quality_epoch "
                + "AND replay_contract_version = $replay_contract_version "
                + "AND source_path = $previous;";
            AddParameter(update, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(update, "$replay_contract_version", CurrentHistoryReplayContract);
            AddParameter(update, "$previous", previousSourcePath);
            AddParameter(update, "$current", currentSourcePath);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task<HistoryFingerprintCompactionBatchResult>
        CompactHistoryFingerprintSourcesAsync(
            int maxSources = 1,
            CancellationToken cancellationToken = default)
    {
        if (maxSources is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSources));
        }

        await _maintenanceGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            var sourcePaths = new List<string>();
            await using (var select = connection.CreateCommand())
            {
                select.CommandText = EffectiveFingerprintSources +
                    """
                    SELECT source_path
                    FROM effective_sources
                    WHERE quality_epoch = $quality_epoch
                      AND replay_contract_version = $replay_contract_version
                      AND state IN ('dirty', 'failed')
                    ORDER BY CASE state WHEN 'dirty' THEN 0 ELSE 1 END, updated_at
                    LIMIT $limit;
                    """;
                AddParameter(select, "$quality_epoch", CurrentQualityEpoch);
                AddParameter(select, "$replay_contract_version", CurrentHistoryReplayContract);
                AddParameter(select, "$limit", maxSources);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    sourcePaths.Add(reader.GetString(0));
                }
            }

            var compacted = 0;
            long fingerprints = 0;
            long compressedBytes = 0;
            var failures = new List<string>();
            foreach (var sourcePath in sourcePaths)
            {
                try
                {
                    var result = await CompactOneHistoryFingerprintSourceAsync(
                        connection,
                        sourcePath,
                        cancellationToken);
                    compacted++;
                    fingerprints += result.FingerprintCount;
                    compressedBytes += result.CompressedBytes;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    const string code = "fingerprint_compaction_failed";
                    failures.Add(code);
                    await MarkHistoryFingerprintV10FailedAsync(
                        connection,
                        sourcePath,
                        code,
                        exception,
                        cancellationToken);
                }
            }

            await using var remaining = connection.CreateCommand();
            remaining.CommandText = EffectiveFingerprintSources +
                """
                SELECT COUNT(*)
                FROM effective_sources
                WHERE quality_epoch = $quality_epoch
                  AND replay_contract_version = $replay_contract_version
                  AND state <> 'clean';
                """;
            AddParameter(remaining, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(remaining, "$replay_contract_version", CurrentHistoryReplayContract);
            var sourcesRemaining = Convert.ToInt32(
                await remaining.ExecuteScalarAsync(cancellationToken));
            return new HistoryFingerprintCompactionBatchResult(
                compacted,
                fingerprints,
                compressedBytes,
                sourcesRemaining,
                failures);
        }
        finally
        {
            _maintenanceGate.Release();
        }
    }

    public async Task<HistoryFingerprintCompactionStatus>
        GetHistoryFingerprintCompactionStatusAsync(
            CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = EffectiveFingerprintSources +
            """
            SELECT
                (SELECT mode FROM history_fingerprint_v10_meta WHERE singleton = 1),
                (SELECT COUNT(*) FROM history_token_fingerprints
                    WHERE quality_epoch = $quality_epoch
                      AND replay_contract_version = $replay_contract_version),
                COALESCE(SUM(CASE WHEN state = 'clean' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN state = 'dirty' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN state = 'failed' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN state = 'clean' THEN fingerprint_count ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN state = 'clean' THEN compressed_bytes ELSE 0 END), 0),
                MAX(updated_at)
            FROM effective_sources
            WHERE quality_epoch = $quality_epoch
              AND replay_contract_version = $replay_contract_version;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$replay_contract_version", CurrentHistoryReplayContract);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new HistoryFingerprintCompactionStatus(
            reader.IsDBNull(0) ? HistoryFingerprintModeShadow : reader.GetString(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.IsDBNull(7) ? null : DateTimeOffset.Parse(reader.GetString(7)));
    }

    public async Task<HistoryFingerprintParityResult> PromoteHistoryFingerprintV10Async(
        bool dropLegacyRows,
        CancellationToken cancellationToken = default)
    {
        await _maintenanceGate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = connection.BeginTransaction(deferred: false);
            await using (var gate = connection.CreateCommand())
            {
                gate.Transaction = transaction;
                gate.CommandText = EffectiveFingerprintSources +
                    """
                    SELECT
                        COUNT(*) FILTER (WHERE state <> 'clean'),
                        COALESCE(SUM(fingerprint_count), 0),
                        (SELECT COUNT(*) FROM history_token_fingerprints
                            WHERE quality_epoch = $quality_epoch
                              AND replay_contract_version = $replay_contract_version)
                    FROM effective_sources
                    WHERE quality_epoch = $quality_epoch
                      AND replay_contract_version = $replay_contract_version;
                    """;
                AddParameter(gate, "$quality_epoch", CurrentQualityEpoch);
                AddParameter(gate, "$replay_contract_version", CurrentHistoryReplayContract);
                await using var reader = await gate.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                var notClean = reader.GetInt64(0);
                var compactCount = reader.GetInt64(1);
                var legacyCount = reader.GetInt64(2);
                if (notClean != 0 || compactCount != legacyCount)
                {
                    throw new InvalidOperationException(
                        "Fingerprint v10 promotion requires every source to be clean and row-count parity to hold.");
                }
            }

            var parity = await VerifyHistoryFingerprintV10ParityCoreAsync(
                connection,
                transaction,
                cancellationToken);
            if (!parity.IsMatch)
            {
                throw new InvalidOperationException(
                    $"Fingerprint v10 promotion parity failed: {parity.FailureCode}.");
            }

            await using (var promote = connection.CreateCommand())
            {
                promote.Transaction = transaction;
                promote.CommandText =
                    """
                    UPDATE history_fingerprint_v10_meta
                    SET mode = 'primary',
                        promoted_at = CURRENT_TIMESTAMP,
                        legacy_dropped = $legacy_dropped,
                        updated_at = CURRENT_TIMESTAMP
                    WHERE singleton = 1;
                    """;
                AddParameter(promote, "$legacy_dropped", dropLegacyRows ? 1 : 0);
                await promote.ExecuteNonQueryAsync(cancellationToken);
            }

            if (dropLegacyRows)
            {
                await using var drop = connection.CreateCommand();
                drop.Transaction = transaction;
                drop.CommandText =
                    """
                    DELETE FROM history_token_fingerprints
                    WHERE quality_epoch = $quality_epoch
                      AND replay_contract_version = $replay_contract_version;
                    """;
                AddParameter(drop, "$quality_epoch", CurrentQualityEpoch);
                AddParameter(drop, "$replay_contract_version", CurrentHistoryReplayContract);
                await drop.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return parity;
        }
        finally
        {
            _maintenanceGate.Release();
        }
    }

    public async Task<HistoryFingerprintParityResult>
        VerifyHistoryFingerprintV10ParityAsync(
            CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: true);
        var result = await VerifyHistoryFingerprintV10ParityCoreAsync(
            connection,
            transaction,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task<HistoryFingerprintParityResult>
        VerifyHistoryFingerprintV10ParityCoreAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            CancellationToken cancellationToken)
    {
        var expected = new Dictionary<string, (long Count, string Sha)>(
            StringComparer.Ordinal);
        var payloadSources = new List<string>();
        await using (var manifest = connection.CreateCommand())
        {
            manifest.Transaction = transaction;
            manifest.CommandText =
                """
                SELECT source_path, fingerprint_count, sequence_sha256
                FROM history_fingerprint_v10_sources
                WHERE quality_epoch = $quality_epoch
                  AND replay_contract_version = $replay_contract_version
                  AND state = 'clean';
                """;
            AddParameter(manifest, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(manifest, "$replay_contract_version", CurrentHistoryReplayContract);
            await using var reader = await manifest.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var sourcePath = reader.GetString(0);
                var count = reader.GetInt64(1);
                payloadSources.Add(sourcePath);
                if (count > 0)
                {
                    expected[sourcePath] = (count, reader.GetString(2));
                }
            }
        }

        foreach (var sourcePath in payloadSources)
        {
            try
            {
                _ = await LoadHistoryFingerprintV10CoreAsync(
                    connection,
                    transaction,
                    sourcePath,
                    allowDirty: false,
                    cancellationToken);
            }
            catch (Exception exception) when (
                exception is InvalidDataException or EndOfStreamException)
            {
                return new HistoryFingerprintParityResult(
                    false,
                    0,
                    0,
                    "compact_payload_invalid");
            }
        }

        long sourcesCompared = 0;
        long fingerprintsCompared = 0;
        string? currentSource = null;
        long currentCount = 0;
        IncrementalHash? currentHash = null;
        var hashBuffer = new byte[114];

        HistoryFingerprintParityResult? FinalizeCurrent()
        {
            if (currentSource is null || currentHash is null)
            {
                return null;
            }

            var actualSha = Convert.ToHexString(currentHash.GetHashAndReset());
            currentHash.Dispose();
            currentHash = null;
            if (!expected.Remove(currentSource, out var compact))
            {
                return new HistoryFingerprintParityResult(
                    false,
                    sourcesCompared,
                    fingerprintsCompared,
                    "compact_source_missing");
            }

            if (compact.Count != currentCount
                || !string.Equals(compact.Sha, actualSha, StringComparison.OrdinalIgnoreCase))
            {
                return new HistoryFingerprintParityResult(
                    false,
                    sourcesCompared,
                    fingerprintsCompared,
                    "sequence_mismatch");
            }

            sourcesCompared++;
            return null;
        }

        await using var legacy = connection.CreateCommand();
        legacy.Transaction = transaction;
        legacy.CommandText =
            """
            SELECT source_path, token_ordinal, input_tokens, cached_input_tokens,
                cache_write_input_tokens, output_tokens, reasoning_output_tokens,
                total_tokens, last_input_tokens, last_cached_input_tokens,
                last_cache_write_input_tokens, last_output_tokens,
                last_reasoning_output_tokens, last_total_tokens, context_window
            FROM history_token_fingerprints
            WHERE quality_epoch = $quality_epoch
              AND replay_contract_version = $replay_contract_version
            ORDER BY source_path, token_ordinal;
            """;
        AddParameter(legacy, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(legacy, "$replay_contract_version", CurrentHistoryReplayContract);
        await using var rows = await legacy.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
        {
            var sourcePath = rows.GetString(0);
            if (!string.Equals(sourcePath, currentSource, StringComparison.Ordinal))
            {
                var mismatch = FinalizeCurrent();
                if (mismatch is not null)
                {
                    return mismatch;
                }

                currentSource = sourcePath;
                currentCount = 0;
                currentHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            }

            var fingerprint = ReadHistoryFingerprintRow(rows, sourcePath, startIndex: 1);
            AppendHistoryFingerprintCanonicalHash(
                currentHash!,
                fingerprint,
                hashBuffer);
            currentCount++;
            fingerprintsCompared++;
        }

        var finalMismatch = FinalizeCurrent();
        if (finalMismatch is not null)
        {
            return finalMismatch;
        }

        if (expected.Count != 0)
        {
            return new HistoryFingerprintParityResult(
                false,
                sourcesCompared,
                fingerprintsCompared,
                "legacy_source_missing");
        }

        return new HistoryFingerprintParityResult(
            true,
            sourcesCompared,
            fingerprintsCompared,
            null);
    }

    private async Task<(long FingerprintCount, long CompressedBytes)>
        CompactOneHistoryFingerprintSourceAsync(
            SqliteConnection connection,
            string sourcePath,
            CancellationToken cancellationToken)
    {
        await using var transaction = connection.BeginTransaction(deferred: false);
        var primary = await IsHistoryFingerprintV10PrimaryAsync(
            connection,
            transaction,
            cancellationToken);
        await InitializeHistoryFingerprintMergeTableAsync(
            connection,
            transaction,
            cancellationToken);
        if (primary)
        {
            await SeedHistoryFingerprintMergeFromV10Async(
                connection,
                transaction,
                sourcePath,
                cancellationToken);
        }

        await MergeHistoryFingerprintRowsFromTableAsync(
            connection,
            transaction,
            "history_token_fingerprints",
            sourcePath,
            cancellationToken);
        await MergeHistoryFingerprintRowsFromTableAsync(
            connection,
            transaction,
            "history_fingerprint_v10_delta",
            sourcePath,
            cancellationToken);

        var fingerprintCount = Convert.ToInt64(
            await ScalarInTransactionAsync(
                connection,
                transaction,
                "SELECT COUNT(*) FROM temp.history_fingerprint_v10_merge;",
                cancellationToken));
        var generation = await GetNextHistoryFingerprintGenerationAsync(
            connection,
            transaction,
            sourcePath,
            cancellationToken);
        long compressedBytes = 0;
        using var streamHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long? lastOrdinal = null;
        var chunkOrdinal = 0;
        while (true)
        {
            var chunk = await ReadHistoryFingerprintMergeChunkAsync(
                connection,
                transaction,
                sourcePath,
                lastOrdinal,
                cancellationToken);
            if (chunk.Count == 0)
            {
                break;
            }

            var encoded = EncodeHistoryFingerprintChunk(
                chunk.ToArray(),
                streamHash);
            compressedBytes += encoded.Payload.LongLength;
            await InsertHistoryFingerprintV10ChunkAsync(
                connection,
                transaction,
                sourcePath,
                generation,
                chunkOrdinal,
                chunk[0].TokenOrdinal,
                chunk.Count,
                encoded.Sha256,
                encoded.Payload,
                cancellationToken);
            lastOrdinal = chunk[^1].TokenOrdinal;
            chunkOrdinal++;
        }

        var sequenceSha = Convert.ToHexString(streamHash.GetHashAndReset());
        await using (var activate = connection.CreateCommand())
        {
            activate.Transaction = transaction;
            activate.CommandText =
                """
                INSERT INTO history_fingerprint_v10_sources (
                    quality_epoch, replay_contract_version, source_path,
                    state, active_generation, fingerprint_count, sequence_sha256,
                    compressed_bytes, updated_at, last_error_code)
                VALUES (
                    $quality_epoch, $replay_contract_version, $source_path,
                    'clean', $generation, $fingerprint_count, $sequence_sha256,
                    $compressed_bytes, CURRENT_TIMESTAMP, NULL)
                ON CONFLICT(quality_epoch, replay_contract_version, source_path)
                DO UPDATE SET
                    state = 'clean',
                    active_generation = excluded.active_generation,
                    fingerprint_count = excluded.fingerprint_count,
                    sequence_sha256 = excluded.sequence_sha256,
                    compressed_bytes = excluded.compressed_bytes,
                    updated_at = excluded.updated_at,
                    last_error_code = NULL;
                DELETE FROM source_continuity_markers
                WHERE scope = 'history-v10-shadow-dirty' AND quality_epoch = $quality_epoch
                  AND source_path = $source_path;
                DELETE FROM history_fingerprint_v10_chunks
                WHERE quality_epoch = $quality_epoch
                  AND replay_contract_version = $replay_contract_version
                  AND source_path = $source_path
                  AND generation <> $generation;
                DELETE FROM history_fingerprint_v10_delta
                WHERE quality_epoch = $quality_epoch
                  AND replay_contract_version = $replay_contract_version
                  AND source_path = $source_path;
                """;
            AddParameter(activate, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(activate, "$replay_contract_version", CurrentHistoryReplayContract);
            AddParameter(activate, "$source_path", sourcePath);
            AddParameter(activate, "$generation", generation);
            AddParameter(activate, "$fingerprint_count", fingerprintCount);
            AddParameter(activate, "$sequence_sha256", sequenceSha);
            AddParameter(activate, "$compressed_bytes", compressedBytes);
            await activate.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return (fingerprintCount, compressedBytes);
    }

    private static async Task InitializeHistoryFingerprintMergeTableAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            CREATE TEMP TABLE IF NOT EXISTS history_fingerprint_v10_merge (
                token_ordinal INTEGER NOT NULL PRIMARY KEY,
                input_tokens INTEGER NOT NULL,
                cached_input_tokens INTEGER NOT NULL,
                cache_write_input_tokens INTEGER NOT NULL,
                output_tokens INTEGER NOT NULL,
                reasoning_output_tokens INTEGER NOT NULL,
                total_tokens INTEGER NOT NULL,
                last_input_tokens INTEGER,
                last_cached_input_tokens INTEGER,
                last_cache_write_input_tokens INTEGER,
                last_output_tokens INTEGER,
                last_reasoning_output_tokens INTEGER,
                last_total_tokens INTEGER,
                context_window INTEGER
            );
            DELETE FROM temp.history_fingerprint_v10_merge;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MergeHistoryFingerprintRowsFromTableAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        if (table is not "history_token_fingerprints"
            and not "history_fingerprint_v10_delta")
        {
            throw new ArgumentOutOfRangeException(nameof(table));
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            INSERT OR REPLACE INTO temp.history_fingerprint_v10_merge (
                token_ordinal, input_tokens, cached_input_tokens,
                cache_write_input_tokens, output_tokens, reasoning_output_tokens,
                total_tokens, last_input_tokens, last_cached_input_tokens,
                last_cache_write_input_tokens, last_output_tokens,
                last_reasoning_output_tokens, last_total_tokens, context_window)
            SELECT token_ordinal, input_tokens, cached_input_tokens,
                cache_write_input_tokens, output_tokens, reasoning_output_tokens,
                total_tokens, last_input_tokens, last_cached_input_tokens,
                last_cache_write_input_tokens, last_output_tokens,
                last_reasoning_output_tokens, last_total_tokens, context_window
            FROM {table}
            WHERE source_path = $source_path
              AND quality_epoch = $quality_epoch
              AND replay_contract_version = $replay_contract_version;
            """;
        AddParameter(command, "$source_path", sourcePath);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$replay_contract_version", CurrentHistoryReplayContract);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SeedHistoryFingerprintMergeFromV10Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        long generation;
        long expectedCount;
        string? expectedSha;
        await using (var source = connection.CreateCommand())
        {
            source.Transaction = transaction;
            source.CommandText =
                """
                SELECT active_generation, fingerprint_count, sequence_sha256
                FROM history_fingerprint_v10_sources
                WHERE quality_epoch = $quality_epoch
                  AND replay_contract_version = $replay_contract_version
                  AND source_path = $source_path;
                """;
            AddParameter(source, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(source, "$replay_contract_version", CurrentHistoryReplayContract);
            AddParameter(source, "$source_path", sourcePath);
            await using var reader = await source.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return;
            }

            generation = reader.GetInt64(0);
            expectedCount = reader.GetInt64(1);
            expectedSha = reader.IsDBNull(2) ? null : reader.GetString(2);
        }

        if (generation <= 0)
        {
            if (generation != 0 || expectedCount != 0 || expectedSha is not null)
            {
                throw new InvalidDataException(
                    "Fingerprint v10 empty generation metadata is inconsistent.");
            }

            return;
        }

        long actualCount = 0;
        using var streamHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (generation > 0)
        {
            await using var chunks = connection.CreateCommand();
            chunks.Transaction = transaction;
            chunks.CommandText =
                """
                SELECT fingerprint_count, sequence_sha256, payload
                FROM history_fingerprint_v10_chunks
                WHERE quality_epoch = $quality_epoch
                  AND replay_contract_version = $replay_contract_version
                  AND source_path = $source_path
                  AND generation = $generation
                ORDER BY chunk_ordinal;
                """;
            AddParameter(chunks, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(chunks, "$replay_contract_version", CurrentHistoryReplayContract);
            AddParameter(chunks, "$source_path", sourcePath);
            AddParameter(chunks, "$generation", generation);
            await using var reader = await chunks.ExecuteReaderAsync(cancellationToken);
            await using var insert = CreateHistoryFingerprintMergeInsert(
                connection,
                transaction);
            while (await reader.ReadAsync(cancellationToken))
            {
                var decoded = DecodeHistoryFingerprintChunk(
                    sourcePath,
                    (byte[])reader.GetValue(2),
                    reader.GetInt32(0),
                    reader.GetString(1),
                    streamHash);
                foreach (var item in decoded)
                {
                    SetHistoryFingerprintMergeInsertValues(insert, item);
                    await insert.ExecuteNonQueryAsync(cancellationToken);
                    actualCount++;
                }
            }
        }

        var actualSha = Convert.ToHexString(streamHash.GetHashAndReset());
        if (actualCount != expectedCount
            || !string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "Fingerprint v10 active generation failed streaming verification.");
        }
    }

    private static SqliteCommand CreateHistoryFingerprintMergeInsert(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT OR REPLACE INTO temp.history_fingerprint_v10_merge (
                token_ordinal, input_tokens, cached_input_tokens,
                cache_write_input_tokens, output_tokens, reasoning_output_tokens,
                total_tokens, last_input_tokens, last_cached_input_tokens,
                last_cache_write_input_tokens, last_output_tokens,
                last_reasoning_output_tokens, last_total_tokens, context_window)
            VALUES (
                $token_ordinal, $input_tokens, $cached_input_tokens,
                $cache_write_input_tokens, $output_tokens,
                $reasoning_output_tokens, $total_tokens, $last_input_tokens,
                $last_cached_input_tokens, $last_cache_write_input_tokens,
                $last_output_tokens, $last_reasoning_output_tokens,
                $last_total_tokens, $context_window);
            """;
        AddParameter(command, "$token_ordinal", 0L);
        AddTokenUsageParameters(command, TokenUsage.Empty, string.Empty);
        AddTokenUsageParameters(command, null, "last_");
        AddParameter(command, "$context_window", null);
        return command;
    }

    private static void SetHistoryFingerprintMergeInsertValues(
        SqliteCommand command,
        HistoryTokenFingerprint fingerprint)
    {
        command.Parameters["$token_ordinal"].Value = fingerprint.TokenOrdinal;
        SetTokenUsageParameterValues(command, fingerprint.Total, string.Empty);
        SetTokenUsageParameterValues(command, fingerprint.Last, "last_");
        command.Parameters["$context_window"].Value =
            (object?)fingerprint.ContextWindow ?? DBNull.Value;
    }

    private static async Task<IReadOnlyList<HistoryTokenFingerprint>>
        ReadHistoryFingerprintMergeChunkAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            string sourcePath,
            long? lastOrdinal,
            CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT token_ordinal, input_tokens, cached_input_tokens,
                cache_write_input_tokens, output_tokens, reasoning_output_tokens,
                total_tokens, last_input_tokens, last_cached_input_tokens,
                last_cache_write_input_tokens, last_output_tokens,
                last_reasoning_output_tokens, last_total_tokens, context_window
            FROM temp.history_fingerprint_v10_merge
            WHERE $has_last = 0 OR token_ordinal > $last_ordinal
            ORDER BY token_ordinal
            LIMIT $limit;
            """;
        AddParameter(command, "$has_last", lastOrdinal.HasValue ? 1 : 0);
        AddParameter(command, "$last_ordinal", lastOrdinal ?? 0);
        AddParameter(command, "$limit", HistoryFingerprintChunkSize);
        var result = new List<HistoryTokenFingerprint>(HistoryFingerprintChunkSize);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadHistoryFingerprintRow(reader, sourcePath));
        }

        return result;
    }

    private static async Task<object?> ScalarInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<HistoryTokenFingerprint>?>
        TryLoadHistoryFingerprintV10Async(
            SqliteConnection connection,
            SqliteTransaction transaction,
            string sourcePath,
            CancellationToken cancellationToken)
    {
        var primary = await IsHistoryFingerprintV10PrimaryAsync(
            connection,
            transaction,
            cancellationToken);
        // Shadow chunks may be clean but older than insert-only history rows.
        // The uncompressed ledger remains authoritative until promotion.
        if (!primary) return null;

        return await LoadHistoryFingerprintV10CoreAsync(
            connection, transaction, sourcePath, allowDirty: true, cancellationToken);
    }

    private static async Task<IReadOnlyList<HistoryTokenFingerprint>>
        LoadHistoryFingerprintV10CoreAsync(
            SqliteConnection connection,
            SqliteTransaction? transaction,
            string sourcePath,
            bool allowDirty,
            CancellationToken cancellationToken)
    {
        long generation;
        long expectedCount;
        string? expectedSha;
        string state;
        await using (var source = connection.CreateCommand())
        {
            source.Transaction = transaction;
            source.CommandText =
                """
                SELECT state, active_generation, fingerprint_count, sequence_sha256
                FROM history_fingerprint_v10_sources
                WHERE quality_epoch = $quality_epoch
                  AND replay_contract_version = $replay_contract_version
                  AND source_path = $source_path;
                """;
            AddParameter(source, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(source, "$replay_contract_version", CurrentHistoryReplayContract);
            AddParameter(source, "$source_path", sourcePath);
            await using var reader = await source.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return Array.Empty<HistoryTokenFingerprint>();
            }

            state = reader.GetString(0);
            generation = reader.GetInt64(1);
            expectedCount = reader.GetInt64(2);
            expectedSha = reader.IsDBNull(3) ? null : reader.GetString(3);
        }

        if (generation <= 0
            && (generation != 0 || expectedCount != 0 || expectedSha is not null))
        {
            throw new InvalidDataException(
                "Fingerprint v10 empty generation metadata is inconsistent.");
        }

        if (!allowDirty && !string.Equals(state, "clean", StringComparison.Ordinal))
        {
            return Array.Empty<HistoryTokenFingerprint>();
        }

        var merged = new Dictionary<long, HistoryTokenFingerprint>();
        using var streamHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (generation > 0)
        {
            await using var chunks = connection.CreateCommand();
            chunks.Transaction = transaction;
            chunks.CommandText =
                """
                SELECT fingerprint_count, sequence_sha256, payload
                FROM history_fingerprint_v10_chunks
                WHERE quality_epoch = $quality_epoch
                  AND replay_contract_version = $replay_contract_version
                  AND source_path = $source_path
                  AND generation = $generation
                ORDER BY chunk_ordinal;
                """;
            AddParameter(chunks, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(chunks, "$replay_contract_version", CurrentHistoryReplayContract);
            AddParameter(chunks, "$source_path", sourcePath);
            AddParameter(chunks, "$generation", generation);
            await using var reader = await chunks.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var count = reader.GetInt32(0);
                var sha = reader.GetString(1);
                var payload = (byte[])reader.GetValue(2);
                foreach (var item in DecodeHistoryFingerprintChunk(
                             sourcePath,
                             payload,
                             count,
                             sha,
                             streamHash))
                {
                    merged[item.TokenOrdinal] = item;
                }
            }
        }

        if (generation > 0)
        {
            var actualSha = Convert.ToHexString(streamHash.GetHashAndReset());
            if (merged.Count != expectedCount
                || !string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "Fingerprint v10 sequence verification failed.");
            }
        }

        if (allowDirty)
        {
            await using var delta = connection.CreateCommand();
            delta.Transaction = transaction;
            delta.CommandText =
                """
                SELECT token_ordinal, input_tokens, cached_input_tokens,
                    cache_write_input_tokens, output_tokens, reasoning_output_tokens,
                    total_tokens, last_input_tokens, last_cached_input_tokens,
                    last_cache_write_input_tokens, last_output_tokens,
                    last_reasoning_output_tokens, last_total_tokens, context_window
                FROM history_fingerprint_v10_delta
                WHERE quality_epoch = $quality_epoch
                  AND replay_contract_version = $replay_contract_version
                  AND source_path = $source_path
                ORDER BY token_ordinal;
                """;
            AddParameter(delta, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(delta, "$replay_contract_version", CurrentHistoryReplayContract);
            AddParameter(delta, "$source_path", sourcePath);
            await using var reader = await delta.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var item = ReadHistoryFingerprintRow(reader, sourcePath);
                merged[item.TokenOrdinal] = item;
            }
        }

        return merged.Values.OrderBy(static item => item.TokenOrdinal).ToArray();
    }

    private static HistoryTokenFingerprint ReadHistoryFingerprintRow(
        SqliteDataReader reader,
        string sourcePath,
        int startIndex = 0)
    {
        var total = ReadTokenUsage(reader, startIndex + 1);
        TokenUsage? last = reader.IsDBNull(startIndex + 12)
            ? null
            : ReadTokenUsage(reader, startIndex + 7);
        return new HistoryTokenFingerprint(
            sourcePath,
            reader.GetInt64(startIndex),
            total,
            last,
            reader.IsDBNull(startIndex + 13)
                ? null
                : reader.GetInt64(startIndex + 13));
    }

    private static void AppendHistoryFingerprintCanonicalHash(
        IncrementalHash hash,
        HistoryTokenFingerprint fingerprint,
        byte[] buffer)
    {
        if (buffer.Length < 114)
        {
            throw new ArgumentException("Fingerprint hash buffer is too small.", nameof(buffer));
        }
        var offset = 0;
        WriteInt64(fingerprint.TokenOrdinal);
        WriteUsage(fingerprint.Total);
        buffer[offset++] = fingerprint.Last is null ? (byte)0 : (byte)1;
        if (fingerprint.Last is not null)
        {
            WriteUsage(fingerprint.Last);
        }

        buffer[offset++] = fingerprint.ContextWindow.HasValue ? (byte)1 : (byte)0;
        if (fingerprint.ContextWindow.HasValue)
        {
            WriteInt64(fingerprint.ContextWindow.Value);
        }

        hash.AppendData(buffer, 0, offset);
        return;

        void WriteUsage(TokenUsage usage)
        {
            WriteInt64(usage.InputTokens);
            WriteInt64(usage.CachedInputTokens);
            WriteInt64(usage.CacheWriteInputTokens);
            WriteInt64(usage.OutputTokens);
            WriteInt64(usage.ReasoningOutputTokens);
            WriteInt64(usage.ReportedTotalTokens);
        }

        void WriteInt64(long value)
        {
            BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(offset, sizeof(long)), value);
            offset += sizeof(long);
        }
    }

    private static async Task<long> GetNextHistoryFingerprintGenerationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sourcePath,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT COALESCE(MAX(generation), 0) + 1
            FROM history_fingerprint_v10_chunks
            WHERE quality_epoch = $quality_epoch
              AND replay_contract_version = $replay_contract_version
              AND source_path = $source_path;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$replay_contract_version", CurrentHistoryReplayContract);
        AddParameter(command, "$source_path", sourcePath);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task InsertHistoryFingerprintV10ChunkAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sourcePath,
        long generation,
        int chunkOrdinal,
        long firstTokenOrdinal,
        int fingerprintCount,
        string sha256,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO history_fingerprint_v10_chunks (
                quality_epoch, replay_contract_version, source_path,
                generation, chunk_ordinal, first_token_ordinal,
                fingerprint_count, sequence_sha256, payload)
            VALUES (
                $quality_epoch, $replay_contract_version, $source_path,
                $generation, $chunk_ordinal, $first_token_ordinal,
                $fingerprint_count, $sequence_sha256, $payload);
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$replay_contract_version", CurrentHistoryReplayContract);
        AddParameter(command, "$source_path", sourcePath);
        AddParameter(command, "$generation", generation);
        AddParameter(command, "$chunk_ordinal", chunkOrdinal);
        AddParameter(command, "$first_token_ordinal", firstTokenOrdinal);
        AddParameter(command, "$fingerprint_count", fingerprintCount);
        AddParameter(command, "$sequence_sha256", sha256);
        AddParameter(command, "$payload", payload);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MarkHistoryFingerprintV10FailedAsync(
        SqliteConnection connection,
        string sourcePath,
        string errorCode,
        Exception exception,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE history_fingerprint_v10_sources
            SET state = 'failed',
                updated_at = CURRENT_TIMESTAMP,
                last_error_code = $error_code
            WHERE quality_epoch = $quality_epoch
              AND replay_contract_version = $replay_contract_version
              AND source_path = $source_path;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$replay_contract_version", CurrentHistoryReplayContract);
        AddParameter(command, "$source_path", sourcePath);
        AddParameter(command, "$error_code", errorCode);
        await command.ExecuteNonQueryAsync(cancellationToken);
        _ = exception;
    }

    private static (byte[] Payload, string Sha256) EncodeHistoryFingerprintChunk(
        ReadOnlySpan<HistoryTokenFingerprint> fingerprints,
        IncrementalHash streamHash)
    {
        using var raw = new MemoryStream(fingerprints.Length * 96);
        using (var writer = new BinaryWriter(raw, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write((byte)1);
            writer.Write(fingerprints.Length);
            foreach (var fingerprint in fingerprints)
            {
                WriteHistoryFingerprint(writer, fingerprint);
            }
        }

        var bytes = raw.ToArray();
        streamHash.AppendData(bytes.AsSpan(5));
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        using var compressed = new MemoryStream();
        using (var brotli = new BrotliStream(
                   compressed,
                   CompressionLevel.Optimal,
                   leaveOpen: true))
        {
            brotli.Write(bytes);
        }

        return (compressed.ToArray(), sha);
    }

    private static IReadOnlyList<HistoryTokenFingerprint> DecodeHistoryFingerprintChunk(
        string sourcePath,
        byte[] payload,
        int expectedCount,
        string expectedSha,
        IncrementalHash streamHash)
    {
        if (expectedCount < 0 || expectedCount > HistoryFingerprintChunkSize)
        {
            throw new InvalidDataException("Fingerprint v10 chunk count is out of range.");
        }

        using var compressed = new MemoryStream(payload, writable: false);
        using var brotli = new BrotliStream(compressed, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        var maximumDecodedBytes = 5L + expectedCount * 114L;
        var decodeBuffer = new byte[32 * 1024];
        while (true)
        {
            var read = brotli.Read(decodeBuffer, 0, decodeBuffer.Length);
            if (read == 0)
            {
                break;
            }

            if (raw.Length + read > maximumDecodedBytes)
            {
                throw new InvalidDataException(
                    "Fingerprint v10 chunk exceeds its bounded decoded size.");
            }

            raw.Write(decodeBuffer, 0, read);
        }
        var bytes = raw.ToArray();
        if (!string.Equals(
                Convert.ToHexString(SHA256.HashData(bytes)),
                expectedSha,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Fingerprint v10 chunk checksum mismatch.");
        }

        using var reader = new BinaryReader(
            new MemoryStream(bytes, writable: false),
            System.Text.Encoding.UTF8,
            leaveOpen: false);
        if (reader.ReadByte() != 1)
        {
            throw new InvalidDataException("Unsupported fingerprint v10 codec.");
        }

        var count = reader.ReadInt32();
        if (count != expectedCount || count < 0 || count > HistoryFingerprintChunkSize)
        {
            throw new InvalidDataException("Fingerprint v10 chunk count mismatch.");
        }

        streamHash.AppendData(bytes.AsSpan(5));
        var result = new HistoryTokenFingerprint[count];
        for (var index = 0; index < count; index++)
        {
            result[index] = ReadHistoryFingerprint(reader, sourcePath);
        }

        if (reader.BaseStream.Position != reader.BaseStream.Length)
        {
            throw new InvalidDataException("Fingerprint v10 chunk has trailing data.");
        }

        return result;
    }

    private static void WriteHistoryFingerprint(
        BinaryWriter writer,
        HistoryTokenFingerprint fingerprint)
    {
        writer.Write(fingerprint.TokenOrdinal);
        WriteTokenUsage(writer, fingerprint.Total);
        writer.Write(fingerprint.Last is not null);
        if (fingerprint.Last is not null)
        {
            WriteTokenUsage(writer, fingerprint.Last);
        }

        writer.Write(fingerprint.ContextWindow.HasValue);
        if (fingerprint.ContextWindow.HasValue)
        {
            writer.Write(fingerprint.ContextWindow.Value);
        }
    }

    private static HistoryTokenFingerprint ReadHistoryFingerprint(
        BinaryReader reader,
        string sourcePath)
    {
        var ordinal = reader.ReadInt64();
        var total = ReadTokenUsage(reader);
        var last = reader.ReadBoolean() ? ReadTokenUsage(reader) : null;
        long? context = reader.ReadBoolean() ? reader.ReadInt64() : null;
        return new HistoryTokenFingerprint(sourcePath, ordinal, total, last, context);
    }

    private static void WriteTokenUsage(BinaryWriter writer, TokenUsage usage)
    {
        writer.Write(usage.InputTokens);
        writer.Write(usage.CachedInputTokens);
        writer.Write(usage.CacheWriteInputTokens);
        writer.Write(usage.OutputTokens);
        writer.Write(usage.ReasoningOutputTokens);
        writer.Write(usage.ReportedTotalTokens);
    }

    private static TokenUsage ReadTokenUsage(BinaryReader reader)
    {
        return new TokenUsage(
            reader.ReadInt64(),
            reader.ReadInt64(),
            reader.ReadInt64(),
            reader.ReadInt64(),
            reader.ReadInt64(),
            reader.ReadInt64());
    }
}
