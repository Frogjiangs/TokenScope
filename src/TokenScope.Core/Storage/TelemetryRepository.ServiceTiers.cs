using Microsoft.Data.Sqlite;

namespace TokenScope.Core.Storage;

internal sealed record CodexServiceTierEvent(
    string SessionId,
    DateTimeOffset ObservedAt,
    string ServiceTier,
    string? Model = null);

public sealed partial class TelemetryRepository
{
    private int _serviceTierSchemaReady;

    // A current-version database skips the full schema pass at startup, so
    // these tables are also created on first use.
    private async Task EnsureServiceTierSchemaAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _serviceTierSchemaReady) == 1)
        {
            return;
        }

        await using (var transaction =
                     (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken))
        {
            await InitializeServiceTierSchemaAsync(connection, transaction, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        Volatile.Write(ref _serviceTierSchemaReady, 1);
    }

    // Service-tier changes per session (Fast mode is "priority"), and how far
    // each rollout has been read for them. Coverage advances only through a
    // contiguous byte prefix, so a source is either covered or listed as
    // still owing a scan of the part History replay will not read again.
    private static async Task InitializeServiceTierSchemaAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS codex_service_tier_events (
                quality_epoch INTEGER NOT NULL,
                session_id TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                service_tier TEXT NOT NULL,
                PRIMARY KEY (quality_epoch, session_id, observed_at, service_tier)
            ) WITHOUT ROWID;

            CREATE TABLE IF NOT EXISTS codex_service_tier_sources (
                quality_epoch INTEGER NOT NULL,
                source_path TEXT NOT NULL,
                covered_bytes INTEGER NOT NULL,
                updated_at TEXT NOT NULL,
                context_version INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (quality_epoch, source_path)
            );
            CREATE TABLE IF NOT EXISTS codex_model_events (
                quality_epoch INTEGER NOT NULL,
                session_id TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                model TEXT NOT NULL,
                service_tier TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (quality_epoch, session_id, observed_at, model)
            ) WITHOUT ROWID;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await using var inspect = connection.CreateCommand();
        inspect.Transaction = transaction;
        inspect.CommandText = "SELECT COUNT(*) FROM pragma_table_info('codex_service_tier_sources') WHERE name='context_version';";
        if (Convert.ToInt32(await inspect.ExecuteScalarAsync(cancellationToken)) == 0)
        {
            await using var alter = connection.CreateCommand();
            alter.Transaction = transaction;
            alter.CommandText = "ALTER TABLE codex_service_tier_sources ADD COLUMN context_version INTEGER NOT NULL DEFAULT 0;";
            await alter.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    internal async Task RecordCodexServiceTiersAsync(
        string sourcePath,
        long coveredFrom,
        long coveredTo,
        IReadOnlyCollection<CodexServiceTierEvent> events,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureServiceTierSchemaAsync(connection, cancellationToken);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var forecastChanged = false;
        if (events.Count > 0)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT OR IGNORE INTO codex_service_tier_events (
                    quality_epoch, session_id, observed_at, service_tier)
                VALUES ($quality_epoch, $session_id, $observed_at, $service_tier);
                """;
            AddParameter(insert, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(insert, "$session_id", string.Empty);
            AddParameter(insert, "$observed_at", string.Empty);
            AddParameter(insert, "$service_tier", string.Empty);
            foreach (var item in events.Where(static item => item.ServiceTier.Length > 0))
            {
                insert.Parameters["$session_id"].Value = item.SessionId;
                insert.Parameters["$observed_at"].Value =
                    item.ObservedAt.UtcDateTime.ToString("O");
                insert.Parameters["$service_tier"].Value = item.ServiceTier;
                forecastChanged |= await insert.ExecuteNonQueryAsync(cancellationToken) > 0;
            }
        }

        var modelEvidence = false;
        if (events.Any(static item => item.Model is not null))
        {
            await using var modelInsert = connection.CreateCommand();
            modelInsert.Transaction = transaction;
            modelInsert.CommandText = """
                INSERT INTO codex_model_events (quality_epoch, session_id, observed_at, model, service_tier)
                VALUES ($epoch,$session,$at,$model,$tier)
                ON CONFLICT(quality_epoch,session_id,observed_at,model) DO UPDATE SET
                    service_tier=CASE
                        WHEN service_tier=excluded.service_tier THEN service_tier
                        WHEN service_tier='' THEN excluded.service_tier
                        WHEN excluded.service_tier='' THEN service_tier
                        ELSE 'conflicting' END
                    WHERE excluded.service_tier <> '' AND service_tier <> excluded.service_tier
                      AND service_tier <> 'conflicting';
                """;
            AddParameter(modelInsert, "$epoch", CurrentQualityEpoch);
            AddParameter(modelInsert, "$session", string.Empty);
            AddParameter(modelInsert, "$at", string.Empty);
            AddParameter(modelInsert, "$model", string.Empty);
            AddParameter(modelInsert, "$tier", string.Empty);
            foreach (var item in events.Where(static item => item.Model is not null))
            {
                modelInsert.Parameters["$session"].Value = item.SessionId;
                modelInsert.Parameters["$at"].Value = item.ObservedAt.UtcDateTime.ToString("O");
                modelInsert.Parameters["$model"].Value = item.Model!;
                modelInsert.Parameters["$tier"].Value = item.ServiceTier;
                modelEvidence |= await modelInsert.ExecuteNonQueryAsync(cancellationToken) > 0;
            }
        }

        // Extend coverage only when this range starts inside what is already
        // covered; a gap would otherwise hide tiers nobody has read.
        await using (var cover = connection.CreateCommand())
        {
            cover.Transaction = transaction;
            cover.CommandText =
                """
                INSERT INTO codex_service_tier_sources (
                    quality_epoch, source_path, covered_bytes, updated_at, context_version)
                SELECT $quality_epoch, $source_path, $covered_to, $now, 1
                WHERE $covered_from = 0
                   OR EXISTS (
                       SELECT 1 FROM codex_service_tier_sources
                       WHERE quality_epoch = $quality_epoch
                         AND source_path = $source_path
                         AND covered_bytes >= $covered_from
                         AND context_version = 1)
                ON CONFLICT(quality_epoch, source_path) DO UPDATE SET
                    covered_bytes = CASE WHEN context_version = 1 THEN MAX(covered_bytes, excluded.covered_bytes) ELSE excluded.covered_bytes END,
                    updated_at = excluded.updated_at,
                    context_version = 1;
                """;
            AddParameter(cover, "$quality_epoch", CurrentQualityEpoch);
            AddParameter(cover, "$source_path", sourcePath);
            AddParameter(cover, "$covered_from", coveredFrom);
            AddParameter(cover, "$covered_to", coveredTo);
            AddParameter(cover, "$now", DateTimeOffset.UtcNow.UtcDateTime.ToString("O"));
            await cover.ExecuteNonQueryAsync(cancellationToken);
        }

        var owner = modelEvidence ? events.First().SessionId : null;
        if (owner is not null && events.Any(t => t.SessionId != owner)) owner = null;
        await CommitOverviewAsync(transaction, modelEvidence, cancellationToken, owner);
        if (forecastChanged || modelEvidence) MarkCodexCommitted();
    }

    internal async Task<IReadOnlyDictionary<string, long>> GetCodexServiceTierCoverageAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await EnsureServiceTierSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT source_path, covered_bytes
            FROM codex_service_tier_sources
            WHERE quality_epoch = $quality_epoch AND context_version = 1;
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result[reader.GetString(0)] = reader.GetInt64(1);
        }

        return result;
    }
}
