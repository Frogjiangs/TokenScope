using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Storage;

public static class SchemaV5ToV6MigrationSpecs
{
    public static async Task RunAsync()
    {
        await VersionFiveMigrationPreservesLogicalDataAsync();
        await BinaryLifecycleSchemaIsRepairedAsync();
        await VersionSixMissingQuotaSessionIndexIsSelfHealedAsync();
        await HistoricalGhostQuotaPredicateUsesSessionIndexAsync();
        await SourceDiagnosticIdenticalUpsertDoesNotWriteAsync();
        await QuotaFreshnessOrderUsesExpressionIndexAsync();
    }

    private static async Task VersionFiveMigrationPreservesLogicalDataAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-schema-v5-v6-specs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "schema-v5.db");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            ForeignKeys = true
        }.ToString();

        try
        {
            var bootstrap = new TelemetryRepository(databasePath);
            await bootstrap.InitializeAsync();
            await SeedVersionFiveFixtureAsync(connectionString);
            SqliteConnection.ClearAllPools();

            var before = await ReadLogicalDataSnapshotAsync(connectionString);
            Expect(
                before.TableCount >= 16,
                "The v5 fidelity fixture did not cover the expected logical tables.");

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            await VerifyVersionSixSchemaAsync(connectionString);
            await VerifyLegacyLogicalIdentityWasNotGuessedAsync(connectionString);
            var afterMigration = await ReadLogicalDataSnapshotAsync(
                connectionString,
                before.ColumnsByTable);
            Expect(
                LogicalDataMatchesExceptClassifiedTokenAudit(
                    before,
                    afterMigration),
                "The v5-to-v12 migration changed data beyond the required token-audit classification: "
                + DescribeSnapshotDifference(before, afterMigration));

            await repository.InitializeAsync();
            await VerifyVersionSixSchemaAsync(connectionString);
            await VerifyLegacyLogicalIdentityWasNotGuessedAsync(connectionString);
            var afterSecondInitialize = await ReadLogicalDataSnapshotAsync(
                connectionString,
                before.ColumnsByTable);
            Expect(
                afterSecondInitialize.Json == afterMigration.Json,
                "A second version-ten initialization was not data-idempotent: "
                + DescribeSnapshotDifference(
                    afterMigration,
                    afterSecondInitialize));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task BinaryLifecycleSchemaIsRepairedAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-schema-v6-binary-lifecycle-specs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "schema-v6-binary.db");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            ForeignKeys = true
        }.ToString();
        var presentPath = @"c:\fixture\case\session.jsonl";
        var queryPath = @"C:\FIXTURE\CASE\SESSION.JSONL";
        var missingOnlyPath = @"C:\fixture\only-missing.jsonl";
        var now = DateTimeOffset.UtcNow;

        try
        {
            var bootstrap = new TelemetryRepository(databasePath);
            await bootstrap.InitializeAsync();
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText =
                    """
                    DROP TABLE source_lifecycle;
                    CREATE TABLE source_lifecycle (
                        source_path TEXT NOT NULL PRIMARY KEY,
                        state TEXT NOT NULL
                            CHECK (state IN ('present', 'missing', 'unknown')),
                        last_seen_at TEXT,
                        missing_since TEXT,
                        consecutive_missing_scans INTEGER NOT NULL DEFAULT 0
                            CHECK (consecutive_missing_scans >= 0)
                    );
                    CREATE INDEX ix_source_lifecycle_state
                        ON source_lifecycle(
                            state,
                            consecutive_missing_scans,
                            missing_since);
                    INSERT INTO source_lifecycle VALUES (
                        'C:\Fixture\Case\Session.jsonl',
                        'missing',
                        $older,
                        $missing_since,
                        4
                    );
                    INSERT INTO source_lifecycle VALUES (
                        $present_path,
                        'present',
                        $now,
                        NULL,
                        0
                    );
                    INSERT INTO source_lifecycle VALUES (
                        $missing_only_path,
                        'missing',
                        $older,
                        $missing_since,
                        3
                    );
                    PRAGMA user_version = 6;
                    """;
                command.Parameters.AddWithValue(
                    "$older",
                    now.AddDays(-2).UtcDateTime.ToString("O"));
                command.Parameters.AddWithValue(
                    "$missing_since",
                    now.AddDays(-1).UtcDateTime.ToString("O"));
                command.Parameters.AddWithValue(
                    "$now",
                    now.UtcDateTime.ToString("O"));
                command.Parameters.AddWithValue("$present_path", presentPath);
                command.Parameters.AddWithValue("$missing_only_path", missingOnlyPath);
                await command.ExecuteNonQueryAsync();
            }

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            await VerifySourcePathPrimaryKeyIsNoCaseAsync(connectionString);
            var afterRepair = await ReadLifecycleSnapshotJsonAsync(connectionString);

            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var mergedCommand = connection.CreateCommand();
                mergedCommand.CommandText =
                    """
                    SELECT
                        source_path,
                        state,
                        last_seen_at,
                        missing_since,
                        consecutive_missing_scans
                    FROM source_lifecycle
                    WHERE source_path = $source_path;
                    """;
                mergedCommand.Parameters.AddWithValue("$source_path", queryPath);
                await using var reader = await mergedCommand.ExecuteReaderAsync();
                Expect(
                    await reader.ReadAsync(),
                    "The NOCASE repair lost the case-only lifecycle rows.");
                Expect(
                    reader.GetString(0) == presentPath
                    && reader.GetString(1) == "present"
                    && reader.GetString(2) == now.UtcDateTime.ToString("O")
                    && reader.IsDBNull(3)
                    && reader.GetInt32(4) == 0,
                    "Case-only missing and present rows did not merge to present.");
                Expect(
                    !await reader.ReadAsync(),
                    "The NOCASE repair retained duplicate case-only lifecycle rows.");
            }

            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var retainedMissingCommand = connection.CreateCommand();
                retainedMissingCommand.CommandText =
                    """
                    SELECT state, missing_since, consecutive_missing_scans
                    FROM source_lifecycle
                    WHERE source_path = $source_path;
                    """;
                retainedMissingCommand.Parameters.AddWithValue(
                    "$source_path",
                    missingOnlyPath.ToUpperInvariant());
                await using var reader =
                    await retainedMissingCommand.ExecuteReaderAsync();
                Expect(
                    await reader.ReadAsync()
                    && reader.GetString(0) == "missing"
                    && !reader.IsDBNull(1)
                    && reader.GetInt32(2) == 3,
                    "The NOCASE repair changed an unambiguous missing lifecycle row.");
            }

            await repository.InitializeAsync();
            await VerifySourcePathPrimaryKeyIsNoCaseAsync(connectionString);
            var afterSecondInitialize =
                await ReadLifecycleSnapshotJsonAsync(connectionString);
            Expect(
                afterSecondInitialize == afterRepair,
                "A second initialization changed the repaired lifecycle rows.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task VersionSixMissingQuotaSessionIndexIsSelfHealedAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-schema-v6-quota-index-specs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "schema-v6.db");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            ForeignKeys = true
        }.ToString();

        try
        {
            var bootstrap = new TelemetryRepository(databasePath);
            await bootstrap.InitializeAsync();
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText =
                    """
                    DROP INDEX ix_quota_samples_quality_session_time;
                    DROP INDEX ix_quota_samples_quality_freshness;
                    PRAGMA user_version = 6;
                    """;
                await command.ExecuteNonQueryAsync();
            }

            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            await VerifyQuotaSessionIndexAsync(connectionString);
            await VerifyQuotaFreshnessIndexAsync(connectionString);

            await repository.InitializeAsync();
            await VerifyQuotaSessionIndexAsync(connectionString);
            await VerifyQuotaFreshnessIndexAsync(connectionString);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task HistoricalGhostQuotaPredicateUsesSessionIndexAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-ghost-quota-plan-specs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "ghost-quota.db");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            ForeignKeys = true
        }.ToString();

        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                EXPLAIN QUERY PLAN
                SELECT candidate.session_id
                FROM sessions AS candidate
                WHERE candidate.quality_epoch = 1
                  AND candidate.provider = 'codex'
                  AND NOT EXISTS (
                      SELECT 1
                      FROM quota_samples AS ghost_quota
                      WHERE ghost_quota.provider = candidate.provider
                        AND ghost_quota.session_id = candidate.session_id
                        AND ghost_quota.quality_epoch = 1
                  );
                """;
            var planDetails = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                planDetails.Add(reader.GetString(3));
            }

            var quotaPlan = planDetails.SingleOrDefault(
                static detail => detail.Contains(
                    "ghost_quota",
                    StringComparison.OrdinalIgnoreCase));
            Expect(
                quotaPlan is not null
                && quotaPlan.Contains(
                    "ix_quota_samples_quality_session_time",
                    StringComparison.Ordinal)
                && quotaPlan.Contains("SEARCH", StringComparison.OrdinalIgnoreCase)
                && !quotaPlan.Contains("SCAN", StringComparison.OrdinalIgnoreCase),
                "The historical-ghost quota predicate did not use the bounded "
                + "quality/provider/session index. Plan: "
                + string.Join(" | ", planDetails));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task SourceDiagnosticIdenticalUpsertDoesNotWriteAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-diagnostic-write-amplification-specs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "diagnostic.db");
        var observerConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            var first = new TokenScope.Core.Domain.SourceDiagnostic(
                "write-amplification-source",
                "codex",
                "healthy",
                "Stable diagnostic payload.",
                DateTimeOffset.UtcNow.AddMinutes(-1),
                17,
                2,
                1,
                75);
            await repository.UpsertSourceDiagnosticAsync(first);

            await using var observer =
                new SqliteConnection(observerConnectionString);
            await observer.OpenAsync();
            var versionBeforeNoOp = await ReadDataVersionAsync(observer);
            await repository.UpsertSourceDiagnosticAsync(
                first with { UpdatedAt = first.UpdatedAt.AddSeconds(30) });
            var versionAfterNoOp = await ReadDataVersionAsync(observer);
            Expect(
                versionAfterNoOp == versionBeforeNoOp,
                "An identical diagnostic payload still modified the database.");

            var afterNoOp = (await repository.GetDiagnosticsAsync())
                .Single(
                    static item =>
                        item.SourceId == "write-amplification-source");
            Expect(
                afterNoOp.UpdatedAt == first.UpdatedAt,
                "A timestamp-only diagnostic upsert replaced the last substantive "
                + "change time.");

            var changed = first with
            {
                Message = "Diagnostic payload changed.",
                UpdatedAt = first.UpdatedAt.AddMinutes(1),
                ParsedEvents = first.ParsedEvents + 1
            };
            await repository.UpsertSourceDiagnosticAsync(changed);
            var versionAfterChange = await ReadDataVersionAsync(observer);
            Expect(
                versionAfterChange != versionAfterNoOp,
                "A substantive diagnostic change did not modify the database.");
            var afterChange = (await repository.GetDiagnosticsAsync())
                .Single(
                    static item =>
                        item.SourceId == "write-amplification-source");
            Expect(
                afterChange == changed,
                "A substantive diagnostic change was not persisted completely.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task QuotaFreshnessOrderUsesExpressionIndexAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-quota-freshness-plan-specs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var databasePath = Path.Combine(root, "quota-freshness.db");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            ForeignKeys = true
        }.ToString();

        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                EXPLAIN QUERY PLAN
                SELECT
                    window_name,
                    used_percent,
                    window_minutes,
                    resets_at,
                    plan_type,
                    provenance,
                    observed_at,
                    source,
                    COALESCE(fetched_at, observed_at)
                FROM quota_samples
                WHERE provider = 'codex'
                  AND quality_epoch = 1
                ORDER BY
                    COALESCE(fetched_at, observed_at) DESC,
                    observed_at DESC
                LIMIT 512;
                """;
            var planDetails = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                planDetails.Add(reader.GetString(3));
            }

            Expect(
                planDetails.Any(
                    static detail =>
                        detail.Contains(
                            "ix_quota_samples_quality_freshness",
                            StringComparison.Ordinal)
                        && detail.Contains(
                            "SEARCH",
                            StringComparison.OrdinalIgnoreCase)),
                "The quota freshness query did not use its expression index. Plan: "
                + string.Join(" | ", planDetails));
            Expect(
                !planDetails.Any(
                    static detail =>
                        detail.Contains(
                            "TEMP B-TREE",
                            StringComparison.OrdinalIgnoreCase)),
                "The quota freshness query still materialized a temporary ORDER BY "
                + "B-tree. Plan: "
                + string.Join(" | ", planDetails));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task SeedVersionFiveFixtureAsync(string connectionString)
    {
        var now = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            DROP TRIGGER IF EXISTS token_samples_logical_conflict_bi;
            DROP INDEX IF EXISTS ux_token_samples_logical_event;
            DROP TABLE IF EXISTS logical_token_conflicts;
            DROP TABLE token_samples; -- v5-empty-bootstrap-fixture
            CREATE TABLE token_samples (
                event_key TEXT PRIMARY KEY,
                provider TEXT NOT NULL,
                session_id TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                input_tokens INTEGER NOT NULL,
                cached_input_tokens INTEGER NOT NULL,
                cache_write_input_tokens INTEGER NOT NULL,
                output_tokens INTEGER NOT NULL,
                reasoning_output_tokens INTEGER NOT NULL,
                total_tokens INTEGER NOT NULL,
                delta_input_tokens INTEGER,
                delta_cached_input_tokens INTEGER,
                delta_cache_write_input_tokens INTEGER,
                delta_output_tokens INTEGER,
                delta_reasoning_output_tokens INTEGER,
                delta_total_tokens INTEGER,
                is_baseline INTEGER NOT NULL,
                provenance TEXT NOT NULL,
                quality_epoch INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX ix_token_samples_time
                ON token_samples(observed_at);
            CREATE INDEX ix_token_samples_session_time
                ON token_samples(provider, session_id, observed_at);
            CREATE INDEX ix_token_samples_quality_time
                ON token_samples(
                    quality_epoch,
                    provider,
                    is_baseline,
                    observed_at);
            CREATE INDEX ix_token_samples_quality_session_time
                ON token_samples(
                    quality_epoch,
                    provider,
                    session_id,
                    observed_at);

            DROP TABLE collector_checkpoints;
            CREATE TABLE collector_checkpoints (
                source_path TEXT PRIMARY KEY,
                byte_offset INTEGER NOT NULL,
                file_length INTEGER NOT NULL,
                last_write_at TEXT NOT NULL,
                pending_reason TEXT,
                updated_at TEXT NOT NULL,
                quality_epoch INTEGER NOT NULL DEFAULT 0
            );

            INSERT INTO sessions (
                provider, session_id, source_path, project_path, project_name,
                model, cli_version, started_at, last_event_at, input_tokens,
                cached_input_tokens, cache_write_input_tokens, output_tokens,
                reasoning_output_tokens, total_tokens, last_input_tokens,
                last_cached_input_tokens, last_cache_write_input_tokens,
                last_output_tokens, last_reasoning_output_tokens,
                last_total_tokens, context_window, coverage, provenance,
                parent_session_id, session_kind, thread_source, quality_epoch
            ) VALUES (
                'codex', 'v5-session', 'C:\fixture\v5-session.jsonl',
                'C:\fixture\v5-project', 'v5-project', 'gpt-v5',
                'v5-fixture', $now, $now, 100, 20, 0, 30, 10, 160,
                100, 20, 0, 30, 10, 160, 258400, 'full', 'LocalExact',
                NULL, 'root', 'cli', 1
            );

            INSERT INTO token_samples (
                event_key, provider, session_id, observed_at, input_tokens,
                cached_input_tokens, cache_write_input_tokens, output_tokens,
                reasoning_output_tokens, total_tokens, delta_input_tokens,
                delta_cached_input_tokens, delta_cache_write_input_tokens,
                delta_output_tokens, delta_reasoning_output_tokens,
                delta_total_tokens, is_baseline, provenance, quality_epoch
            ) VALUES (
                'v5-token', 'codex', 'v5-session', $now,
                100, 20, 0, 30, 10, 160,
                100, 20, 0, 30, 10, 160, 0, 'LocalExact', 1
            );

            INSERT INTO quota_samples (
                event_key, provider, session_id, observed_at, window_name,
                used_percent, window_minutes, resets_at, plan_type, provenance,
                source, fetched_at, quality_epoch
            ) VALUES (
                'v5-quota', 'codex', 'v5-session', $now, 'primary',
                42.5, 300, $now, 'pro', 'OfficialLive',
                'codex_jsonl', $now, 1
            );

            INSERT INTO tool_events (
                event_key, provider, session_id, observed_at, tool_name,
                tool_namespace, call_id, duration_ms, project_path, quality_epoch
            ) VALUES (
                'v5-tool', 'codex', 'v5-session', $now, 'exec_command',
                'functions', 'v5-call', 25, 'C:\fixture\v5-project', 1
            );

            INSERT INTO messages (
                event_key, provider, session_id, observed_at, role, content,
                project_path, quality_epoch
            ) VALUES (
                'v5-message', 'codex', 'v5-session', $now, 'user',
                'v5 migration fidelity message', 'C:\fixture\v5-project', 1
            );

            INSERT INTO collector_checkpoints (
                source_path, byte_offset, file_length, last_write_at,
                pending_reason, updated_at, quality_epoch
            ) VALUES (
                'C:\fixture\v5-session.jsonl', 128, 256, $now,
                'v5-pending', $now, 1
            );

            INSERT INTO source_continuity_markers (
                scope, source_path, byte_offset, fingerprint, updated_at,
                quality_epoch
            ) VALUES (
                'collector', 'C:\fixture\v5-session.jsonl', 128,
                'v5-fingerprint', $now, 1
            );

            INSERT INTO history_backfill_files (
                source_path, byte_offset, file_length, last_write_at, state,
                pending_reason, session_id, previous_input_tokens,
                previous_cached_input_tokens, previous_cache_write_input_tokens,
                previous_output_tokens, previous_reasoning_output_tokens,
                previous_total_tokens, sequence_trusted, token_events,
                exact_samples, parse_errors, skipped_oversized_lines,
                updated_at, completed_at, quality_epoch
            ) VALUES (
                'C:\fixture\v5-history.jsonl', 64, 512, $now, 'running',
                'v5-history-pending', 'v5-session', 50, 10, 0, 15, 5, 80,
                1, 2, 1, 0, 0, $now, NULL, 1
            );

            INSERT INTO history_backfill_issues (
                source_path, byte_offset, kind, message, observed_at,
                quality_epoch
            ) VALUES (
                'C:\fixture\v5-history.jsonl', 32, 'v5-kind',
                'v5 retained issue', $now, 1
            );

            INSERT INTO history_token_fingerprints (
                source_path, token_ordinal, input_tokens, cached_input_tokens,
                cache_write_input_tokens, output_tokens,
                reasoning_output_tokens, total_tokens, last_input_tokens,
                last_cached_input_tokens, last_cache_write_input_tokens,
                last_output_tokens, last_reasoning_output_tokens,
                last_total_tokens, context_window, quality_epoch
            ) VALUES (
                'C:\fixture\v5-history.jsonl', 1, 50, 10, 0, 15, 5, 80,
                50, 10, 0, 15, 5, 80, 258400, 1
            );

            INSERT INTO source_diagnostics (
                source_id, provider, state, message, updated_at, parsed_events,
                parse_errors, skipped_oversized_lines, coverage_percent
            ) VALUES (
                'v5-diagnostic', 'codex', 'healthy', 'v5 retained diagnostic',
                $now, 8, 0, 0, 100
            );

            INSERT INTO otel_events (
                event_key, observed_at, event_name, conversation_id, model,
                total_tokens, provenance
            ) VALUES (
                'v5-otel', $now, 'codex.user_prompt', 'v5-session',
                'gpt-v5', 160, 'OfficialLive'
            );

            INSERT INTO session_titles (
                provider, session_id, official_title, official_source,
                official_updated_at, official_line_ordinal, manual_alias,
                manual_alias_updated_at
            ) VALUES (
                'codex', 'v5-session', 'V5 official title', 'codex_session_index',
                $now, 3, 'V5 manual title', $now
            );

            INSERT INTO settings (key, value, updated_at)
            VALUES ('v5-setting', 'retained-value', $now);

            INSERT INTO project_aliases (project_id, display_alias, updated_at)
            VALUES ('v5-project-id', 'V5 project alias', $now);

            INSERT INTO session_tags (provider, session_id, tag, created_at)
            VALUES ('codex', 'v5-session', 'v5-session-tag', $now);

            INSERT INTO project_tags (project_id, tag, created_at)
            VALUES ('v5-project-id', 'v5-project-tag', $now);

            DROP TABLE source_lifecycle;
            PRAGMA user_version = 5;
            """;
        command.Parameters.AddWithValue("$now", now);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<LogicalDataSnapshot> ReadLogicalDataSnapshotAsync(
        string connectionString,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? columnProjection = null)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var tableCommand = connection.CreateCommand())
        {
            tableCommand.CommandText =
                """
                SELECT name
                FROM sqlite_schema
                WHERE type = 'table'
                  AND name NOT LIKE 'sqlite_%'
                  AND name NOT LIKE 'messages_fts%'
                  AND name <> 'source_lifecycle'
                ORDER BY name;
                """;
            await using var reader = await tableCommand.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        var snapshot = new SortedDictionary<string, IReadOnlyList<string>>(
            StringComparer.Ordinal);
        var columnsByTable =
            new SortedDictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        IEnumerable<string> selectedTables = columnProjection is null
            ? tables
            : columnProjection.Keys.OrderBy(static table => table, StringComparer.Ordinal);
        foreach (var table in selectedTables)
        {
            Expect(
                tables.Contains(table, StringComparer.Ordinal),
                $"The migration removed the pre-existing table '{table}'.");
            var quotedTable = QuoteIdentifier(table);
            var actualColumns = new List<string>();
            await using (var columnsCommand = connection.CreateCommand())
            {
                columnsCommand.CommandText = $"PRAGMA table_info({quotedTable});";
                await using var reader = await columnsCommand.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    actualColumns.Add(reader.GetString(1));
                }
            }

            var columns = columnProjection is null
                ? actualColumns
                : columnProjection[table].ToList();
            foreach (var column in columns)
            {
                Expect(
                    actualColumns.Contains(column, StringComparer.Ordinal),
                    $"The migration removed pre-existing column '{table}.{column}'.");
            }

            columnsByTable[table] = columns;
            var selectColumns = string.Join(", ", columns.Select(QuoteIdentifier));
            var orderBy = string.Join(", ", columns.Select(QuoteIdentifier));
            await using var dataCommand = connection.CreateCommand();
            dataCommand.CommandText =
                $"SELECT {selectColumns} FROM {quotedTable}"
                + (table == "source_diagnostics"
                    ? " WHERE source_id <> 'codex-accounting-quality'"
                    : string.Empty)
                + $" ORDER BY {orderBy};";
            var rows = new List<string>();
            await using var dataReader = await dataCommand.ExecuteReaderAsync();
            while (await dataReader.ReadAsync())
            {
                var values = new object?[dataReader.FieldCount];
                for (var index = 0; index < values.Length; index++)
                {
                    values[index] = dataReader.IsDBNull(index)
                        ? null
                        : dataReader.GetValue(index);
                }

                rows.Add(JsonSerializer.Serialize(values));
            }

            snapshot[table] = rows;
        }

        return new LogicalDataSnapshot(
            snapshot.Count,
            JsonSerializer.Serialize(snapshot),
            snapshot,
            columnsByTable);
    }

    private static async Task VerifyVersionSixSchemaAsync(string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();

        await using (var versionCommand = connection.CreateCommand())
        {
            versionCommand.CommandText = "PRAGMA user_version;";
            Expect(
                Convert.ToInt32(await versionCommand.ExecuteScalarAsync()) == 12,
                "The dedicated v5 migration did not finish at schema version 12.");
        }

        await using (var v12Command = connection.CreateCommand())
        {
            v12Command.CommandText =
                """
                SELECT
                    (SELECT COUNT(*) FROM sqlite_schema
                     WHERE name IN (
                        'quota_sample_admissions',
                        'confirmed_quota_resets',
                        'admitted_quota_samples_v12')),
                    (SELECT COUNT(*) FROM accounting_quality_epochs
                     WHERE epoch = 2 AND activated_at IS NULL),
                    (SELECT COUNT(*) FROM accounting_quality_epochs
                     WHERE epoch = 3);
                """;
            await using var reader = await v12Command.ExecuteReaderAsync();
            await reader.ReadAsync();
            Expect(
                reader.GetInt32(0) == 3
                && reader.GetInt32(1) == 1
                && reader.GetInt32(2) == 0,
                "The v5 migration omitted v12 sidecars or changed canonical epoch activation.");
        }

        await using (var lifecycleCommand = connection.CreateCommand())
        {
            lifecycleCommand.CommandText =
                """
                SELECT COUNT(*)
                FROM pragma_table_info('source_lifecycle')
                WHERE name IN (
                    'source_path',
                    'state',
                    'last_seen_at',
                    'missing_since',
                    'consecutive_missing_scans');
                """;
            Expect(
                Convert.ToInt32(await lifecycleCommand.ExecuteScalarAsync()) == 5,
                "The v5 migration did not create the complete source lifecycle schema.");
        }

        await using (var indexCommand = connection.CreateCommand())
        {
            indexCommand.CommandText =
                """
                SELECT COUNT(*)
                FROM sqlite_schema
                WHERE type = 'index'
                  AND name = 'ix_source_lifecycle_state'
                  AND tbl_name = 'source_lifecycle';
                """;
            Expect(
                Convert.ToInt32(await indexCommand.ExecuteScalarAsync()) == 1,
                "The v5 migration did not create the source lifecycle state index.");
        }
        await VerifyQuotaSessionIndexAsync(connectionString);
        await VerifyQuotaFreshnessIndexAsync(connectionString);
        await VerifySourcePathPrimaryKeyIsNoCaseAsync(connectionString);
        await VerifyLogicalTokenSchemaAsync(connection);

        await using (var lifecycleRowsCommand = connection.CreateCommand())
        {
            lifecycleRowsCommand.CommandText = "SELECT COUNT(*) FROM source_lifecycle;";
            Expect(
                Convert.ToInt64(await lifecycleRowsCommand.ExecuteScalarAsync()) == 0,
                "Initialization invented lifecycle evidence for pre-existing v5 sources.");
        }

        await using (var integrityCommand = connection.CreateCommand())
        {
            integrityCommand.CommandText = "PRAGMA integrity_check;";
            Expect(
                string.Equals(
                    Convert.ToString(await integrityCommand.ExecuteScalarAsync()),
                    "ok",
                    StringComparison.OrdinalIgnoreCase),
                "The migrated database failed SQLite integrity_check.");
        }

        await using (var foreignKeyCommand = connection.CreateCommand())
        {
            foreignKeyCommand.CommandText = "PRAGMA foreign_key_check;";
            await using var reader = await foreignKeyCommand.ExecuteReaderAsync();
            Expect(
                !await reader.ReadAsync(),
                "The migrated database contains a foreign-key violation.");
        }
    }

    private static async Task VerifyLogicalTokenSchemaAsync(
        SqliteConnection connection)
    {
        await using (var tokenColumnsCommand = connection.CreateCommand())
        {
            tokenColumnsCommand.CommandText =
                """
                SELECT COUNT(*)
                FROM pragma_table_info('token_samples')
                WHERE name IN (
                    'raw_event_key',
                    'logical_event_key',
                    'token_ordinal',
                    'semantic_fingerprint');
                """;
            Expect(
                Convert.ToInt32(
                    await tokenColumnsCommand.ExecuteScalarAsync()) == 4,
                "Schema v7 did not create the complete logical-token columns.");
        }

        await using (var checkpointColumnsCommand = connection.CreateCommand())
        {
            checkpointColumnsCommand.CommandText =
                """
                SELECT COUNT(*)
                FROM pragma_table_info('collector_checkpoints')
                WHERE name IN (
                    'next_token_ordinal',
                    'token_ordinal_contract');
                """;
            Expect(
                Convert.ToInt32(
                    await checkpointColumnsCommand.ExecuteScalarAsync()) == 2,
                "Schema v7 did not create the token-ordinal checkpoint columns.");
        }

        await using (var historyContractColumns = connection.CreateCommand())
        {
            historyContractColumns.CommandText =
                """
                SELECT
                    (SELECT COUNT(*)
                     FROM pragma_table_info('history_backfill_files')
                     WHERE name IN (
                        'replay_contract_version',
                        'next_token_ordinal',
                        'token_ordinal_contract')),
                    (SELECT COUNT(*)
                     FROM pragma_table_info('history_backfill_issues')
                     WHERE name = 'replay_contract_version'),
                    (SELECT COUNT(*)
                     FROM pragma_table_info('history_token_fingerprints')
                     WHERE name = 'replay_contract_version');
                """;
            await using var reader =
                await historyContractColumns.ExecuteReaderAsync();
            await reader.ReadAsync();
            Expect(
                reader.GetInt64(0) == 3
                && reader.GetInt64(1) == 1
                && reader.GetInt64(2) == 1,
                "Schema v8 did not create the complete versioned history replay contract.");
        }

        await using (var conflictTableCommand = connection.CreateCommand())
        {
            conflictTableCommand.CommandText =
                """
                SELECT COUNT(*)
                FROM sqlite_schema
                WHERE type = 'table'
                  AND name = 'logical_token_conflicts';
                """;
            Expect(
                Convert.ToInt32(
                    await conflictTableCommand.ExecuteScalarAsync()) == 1,
                "Schema v7 did not create the logical-token conflict quarantine.");
        }

        await using (var logicalIndexCommand = connection.CreateCommand())
        {
            logicalIndexCommand.CommandText =
                """
                SELECT COUNT(*)
                FROM pragma_index_list('token_samples')
                WHERE name = 'ux_token_samples_logical_event'
                  AND "unique" = 1
                  AND partial = 1;
                """;
            Expect(
                Convert.ToInt32(
                    await logicalIndexCommand.ExecuteScalarAsync()) == 1,
                "Schema v7 logical-token index is not both unique and partial.");
        }

        await using (var logicalIndexColumnsCommand = connection.CreateCommand())
        {
            logicalIndexColumnsCommand.CommandText =
                """
                SELECT name
                FROM pragma_index_xinfo('ux_token_samples_logical_event')
                WHERE key = 1
                ORDER BY seqno;
                """;
            var columns = new List<string>();
            await using var reader =
                await logicalIndexColumnsCommand.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(0));
            }

            Expect(
                columns.SequenceEqual(
                    new[]
                    {
                        "quality_epoch",
                        "provider",
                        "logical_event_key"
                    },
                    StringComparer.Ordinal),
                "Schema v7 logical-token uniqueness index has the wrong key order: "
                + string.Join(", ", columns));
        }

        await using (var logicalIndexDefinitionCommand = connection.CreateCommand())
        {
            logicalIndexDefinitionCommand.CommandText =
                """
                SELECT sql
                FROM sqlite_schema
                WHERE type = 'index'
                  AND name = 'ux_token_samples_logical_event'
                  AND tbl_name = 'token_samples';
                """;
            var definition = Convert.ToString(
                await logicalIndexDefinitionCommand.ExecuteScalarAsync());
            Expect(
                definition is not null
                && definition.Contains(
                    "WHERE logical_event_key IS NOT NULL",
                    StringComparison.OrdinalIgnoreCase),
                "Schema v7 logical-token index has the wrong partial predicate.");
        }

        await using (var conflictTriggerCommand = connection.CreateCommand())
        {
            conflictTriggerCommand.CommandText =
                """
                SELECT COUNT(*)
                FROM sqlite_schema
                WHERE type = 'trigger'
                  AND name = 'token_samples_logical_conflict_bi'
                  AND tbl_name = 'token_samples';
                """;
            Expect(
                Convert.ToInt32(
                    await conflictTriggerCommand.ExecuteScalarAsync()) == 1,
                "Schema v7 did not create the logical-token conflict trigger.");
        }

        await VerifyLogicalTokenUniquenessBehaviorAsync(connection);
    }

    private static async Task VerifyLogicalTokenUniquenessBehaviorAsync(
        SqliteConnection connection)
    {
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync();
        const string insertSql =
            """
            INSERT INTO token_samples (
                event_key,
                raw_event_key,
                logical_event_key,
                token_ordinal,
                semantic_fingerprint,
                provider,
                session_id,
                observed_at,
                input_tokens,
                cached_input_tokens,
                cache_write_input_tokens,
                output_tokens,
                reasoning_output_tokens,
                total_tokens,
                is_baseline,
                provenance,
                quality_epoch
            ) VALUES (
                $event_key,
                $raw_event_key,
                $logical_event_key,
                0,
                'same-semantic-fingerprint',
                'codex',
                'logical-index-contract-session',
                '2026-07-28T00:00:00.0000000Z',
                1,
                0,
                0,
                0,
                0,
                1,
                1,
                'LocalExact',
                1
            );
            """;

        async Task InsertAsync(
            string eventKey,
            string? logicalEventKey)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = insertSql;
            command.Parameters.AddWithValue("$event_key", eventKey);
            command.Parameters.AddWithValue("$raw_event_key", eventKey);
            command.Parameters.AddWithValue(
                "$logical_event_key",
                (object?)logicalEventKey ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }

        await InsertAsync("logical-index-contract-a", "same-logical-event");
        await InsertAsync("logical-index-null-a", null);
        await InsertAsync("logical-index-null-b", null);

        var duplicateRejected = false;
        try
        {
            await InsertAsync(
                "logical-index-contract-b",
                "same-logical-event");
        }
        catch (SqliteException exception)
            when (exception.SqliteErrorCode == 19)
        {
            duplicateRejected = true;
        }

        Expect(
            duplicateRejected,
            "Different row keys bypassed logical-token uniqueness.");
        await transaction.RollbackAsync();
    }

    private static async Task VerifyLegacyLogicalIdentityWasNotGuessedAsync(
        string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();

        await using (var tokenCommand = connection.CreateCommand())
        {
            tokenCommand.CommandText =
                """
                SELECT COUNT(*)
                FROM token_samples
                WHERE event_key = 'v5-token'
                  AND raw_event_key IS NULL
                  AND logical_event_key IS NULL
                  AND token_ordinal IS NULL
                  AND semantic_fingerprint IS NULL
                  AND input_tokens = 100
                  AND cached_input_tokens = 20
                  AND output_tokens = 30
                  AND reasoning_output_tokens = 10
                  AND total_tokens = 160
                  AND delta_input_tokens = 100
                  AND delta_cached_input_tokens = 20
                  AND delta_output_tokens = 30
                  AND delta_reasoning_output_tokens = 10
                  AND delta_total_tokens = 160
                  AND provenance = $legacy_unknown
                  AND quality_epoch = 1;
                """;
            tokenCommand.Parameters.AddWithValue(
                "$legacy_unknown",
                TokenAccountingContract.LegacyUnknownAuditProvenance);
            Expect(
                Convert.ToInt32(await tokenCommand.ExecuteScalarAsync()) == 1,
                "Schema v9 guessed logical identity or failed to preserve and classify a legacy token row.");
        }

        await using (var checkpointCommand = connection.CreateCommand())
        {
            checkpointCommand.CommandText =
                """
                SELECT COUNT(*)
                FROM collector_checkpoints
                WHERE source_path = 'C:\fixture\v5-session.jsonl'
                  AND next_token_ordinal IS NULL
                  AND token_ordinal_contract = 'untrusted';
                """;
            Expect(
                Convert.ToInt32(
                    await checkpointCommand.ExecuteScalarAsync()) == 1,
                "Schema v9 treated a legacy byte checkpoint as a trusted ordinal boundary.");
        }
    }

    private static bool LogicalDataMatchesExceptClassifiedTokenAudit(
        LogicalDataSnapshot before,
        LogicalDataSnapshot after)
    {
        return before.Tables.Keys
            .Union(after.Tables.Keys, StringComparer.Ordinal)
            .Where(
                static table =>
                    !string.Equals(
                        table,
                        "token_samples",
                        StringComparison.Ordinal)
                    && !table.StartsWith(
                        "history_fingerprint_v10_",
                        StringComparison.Ordinal))
            .All(
                table =>
                    before.Tables.TryGetValue(table, out var beforeRows)
                    && after.Tables.TryGetValue(table, out var afterRows)
                    && beforeRows.SequenceEqual(afterRows, StringComparer.Ordinal));
    }

    private static async Task VerifyQuotaSessionIndexAsync(string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT name
            FROM pragma_index_xinfo(
                'ix_quota_samples_quality_session_time')
            WHERE key = 1
            ORDER BY seqno;
            """;
        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }

        Expect(
            columns.SequenceEqual(
                new[]
                {
                    "quality_epoch",
                    "provider",
                    "session_id",
                    "observed_at"
                },
                StringComparer.Ordinal),
            "The quota session lookup index is missing or has the wrong key order: "
            + string.Join(", ", columns));
    }

    private static async Task VerifyQuotaFreshnessIndexAsync(
        string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT sql
            FROM sqlite_schema
            WHERE type = 'index'
              AND name = 'ix_quota_samples_quality_freshness'
              AND tbl_name = 'quota_samples';
            """;
        var definition = Convert.ToString(await command.ExecuteScalarAsync());
        Expect(
            definition is not null
            && definition.Contains(
                "COALESCE(fetched_at, observed_at)",
                StringComparison.OrdinalIgnoreCase),
            "The quota freshness expression index is missing or malformed.");
    }

    private static async Task<long> ReadDataVersionAsync(
        SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA data_version;";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task VerifySourcePathPrimaryKeyIsNoCaseAsync(
        string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT xinfo.coll
            FROM pragma_index_list('source_lifecycle') AS list
            JOIN pragma_index_xinfo(list.name) AS xinfo
            WHERE list.origin = 'pk'
              AND xinfo.name = 'source_path'
              AND xinfo.key = 1
            LIMIT 1;
            """;
        Expect(
            string.Equals(
                Convert.ToString(await command.ExecuteScalarAsync()),
                "NOCASE",
                StringComparison.OrdinalIgnoreCase),
            "source_lifecycle.source_path does not use a NOCASE primary key.");
    }

    private static async Task<string> ReadLifecycleSnapshotJsonAsync(
        string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                source_path,
                state,
                last_seen_at,
                missing_since,
                consecutive_missing_scans
            FROM source_lifecycle
            ORDER BY source_path COLLATE NOCASE;
            """;
        var rows = new List<object?[]>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var values = new object?[reader.FieldCount];
            for (var index = 0; index < values.Length; index++)
            {
                values[index] = reader.IsDBNull(index)
                    ? null
                    : reader.GetValue(index);
            }

            rows.Add(values);
        }

        return JsonSerializer.Serialize(rows);
    }

    private static string QuoteIdentifier(string identifier)
    {
        return "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static string DescribeSnapshotDifference(
        LogicalDataSnapshot before,
        LogicalDataSnapshot after)
    {
        var changedTables = before.Tables.Keys
            .Union(after.Tables.Keys, StringComparer.Ordinal)
            .Where(
                table =>
                    !before.Tables.TryGetValue(table, out var beforeRows)
                    || !after.Tables.TryGetValue(table, out var afterRows)
                    || !beforeRows.SequenceEqual(afterRows, StringComparer.Ordinal))
            .Select(
                table =>
                    $"{table} before=[{string.Join(";", before.Tables.GetValueOrDefault(table) ?? Array.Empty<string>())}] "
                    + $"after=[{string.Join(";", after.Tables.GetValueOrDefault(table) ?? Array.Empty<string>())}]")
            .ToArray();
        return changedTables.Length == 0
            ? "serialized snapshots differed without a row-level difference"
            : string.Join(" | ", changedTables);
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed record LogicalDataSnapshot(
        int TableCount,
        string Json,
        IReadOnlyDictionary<string, IReadOnlyList<string>> Tables,
        IReadOnlyDictionary<string, IReadOnlyList<string>> ColumnsByTable);
}
