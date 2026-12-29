using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Hosting;
using TokenScope.Core.Storage;

namespace TokenScope.Core.ClaudeCode;

/// <summary>A stored reading together with the provenance of its observation.</summary>
public sealed record ClaudeQuotaSignalRow(
    string ReadingKey,
    string ObservationKey,
    string Source,
    string? SourceDetail,
    DateTimeOffset ObservedAt,
    DateTimeOffset IngestedAt,
    string? Instance,
    string? SessionKey,
    string? AccountHash,
    string? OrgHash,
    string AccountBasis,
    string? AccountCheck,
    string? PlanType,
    string? RateLimitTier,
    string? EventStatus,
    string WindowKey,
    string LimitScope,
    string? ScopeModel,
    double? UsedPercent,
    string? ValueRaw,
    string ValueScale,
    double? ValuePrecision,
    string? Rounding,
    double? ResolutionPoints,
    double? ReportedPercent,
    DateTimeOffset? ResetsAt,
    string? WindowStatus,
    bool? IsActive,
    DateTimeOffset? PreviousFetchAt,
    string? ObservationExtraJson,
    string? ReadingExtraJson = null,
    string? ClaimedAccountHash = null,
    string? QuarantineReason = null,
    string? SeriesCheck = null);

public sealed record ClaudeQuotaSignalQuery(
    string? AccountHash = null,
    bool UnassignedOnly = false,
    string? LimitScope = null,
    string? Source = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    int Limit = 5000);

public sealed record ClaudeQuotaSignalCount(
    string Source,
    string? AccountHash,
    string LimitScope,
    long Readings,
    DateTimeOffset? FirstAt,
    DateTimeOffset? LastAt);

public sealed record ClaudeQuotaSignalTotals(
    string Source,
    long Observations,
    DateTimeOffset? FirstAt,
    DateTimeOffset? LastAt,
    DateTimeOffset? LastIngestedAt);

public sealed record ClaudeQuotaInsertResult(int Observations, int Readings);

/// <summary>
/// Append-only store for Claude quota signals, kept in <c>claude-code.db</c>
/// next to the transcripts it explains. Rows are written with
/// <c>INSERT OR IGNORE</c> under path-independent keys; triggers refuse any
/// UPDATE or DELETE, so a stored observation can never change afterwards.
/// </summary>
public sealed partial class ClaudeQuotaSignalStore
{
    public const int SchemaVersion = 2;
    private const string SchemaMetaKey = "quota_signals.schema_version";
    private readonly string _connectionString;
    private readonly string _readOnlyConnectionString;

    private ISnapshotRevisionTracker? _revisions;
    internal void AttachRevisionTracker(ISnapshotRevisionTracker? tracker) => _revisions = tracker;

    public ClaudeQuotaSignalStore(string databasePath) : this(databasePath, null) { }

    internal ClaudeQuotaSignalStore(string databasePath, ISnapshotRevisionTracker? tracker)
    {
        _revisions = tracker;
        DatabasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true
        }.ToString();
        _readOnlyConnectionString = new SqliteConnectionStringBuilder(_connectionString)
        {
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();
    }

    public string DatabasePath { get; }

    public void ClearIdleConnectionPool()
    {
        using (var rwMarker = new SqliteConnection(_connectionString))
        {
            SqliteConnection.ClearPool(rwMarker);
        }

        using (var roMarker = new SqliteConnection(_readOnlyConnectionString))
        {
            SqliteConnection.ClearPool(roMarker);
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS cc_meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS cc_quota_observations (
                observation_key TEXT PRIMARY KEY,
                source TEXT NOT NULL,
                source_record_id TEXT CHECK (source NOT IN ('t3_provider_log','t3_seed_csv','transcript_limit_event')
                    OR (length(source_record_id) = 10 AND source_record_id NOT GLOB '*[^a-f0-9]*')),
                source_detail TEXT,
                observed_at TEXT NOT NULL,
                observed_at_raw TEXT NOT NULL,
                ingested_at TEXT NOT NULL,
                instance TEXT,
                session_key TEXT CHECK (length(session_key) = 10 AND session_key NOT GLOB '*[^a-f0-9]*'),
                account_hash TEXT CHECK (source IN ('claude_config_cache','claude_config_profile')
                    AND length(account_hash) = 10 AND account_hash NOT GLOB '*[^a-f0-9]*' OR account_hash IS NULL),
                org_hash TEXT CHECK (length(org_hash) = 10 AND org_hash NOT GLOB '*[^a-f0-9]*'),
                account_basis TEXT NOT NULL,
                account_check TEXT,
                plan_type TEXT,
                rate_limit_tier TEXT,
                event_status TEXT,
                event_limit_type TEXT,
                event_resets_at TEXT,
                event_utilization_raw TEXT,
                surpassed_threshold_raw TEXT,
                overage_status TEXT,
                extra_json TEXT,
                previous_fetch_at TEXT,
                content_hash TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_cc_quota_observations_source_time
                ON cc_quota_observations(source, instance, observed_at);
            CREATE INDEX IF NOT EXISTS ix_cc_quota_observations_session
                ON cc_quota_observations(session_key, observed_at);
            CREATE TABLE IF NOT EXISTS cc_quota_readings (
                reading_key TEXT PRIMARY KEY,
                observation_key TEXT NOT NULL,
                source TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                account_hash TEXT CHECK (source IN ('claude_config_cache','claude_config_profile')
                    AND length(account_hash) = 10 AND account_hash NOT GLOB '*[^a-f0-9]*' OR account_hash IS NULL),
                window_key TEXT NOT NULL,
                limit_scope TEXT NOT NULL,
                scope_model TEXT,
                used_percent REAL,
                value_raw TEXT,
                value_scale TEXT NOT NULL,
                value_precision REAL,
                rounding TEXT,
                resolution_points REAL,
                reported_percent REAL,
                resets_at TEXT,
                resets_at_raw TEXT,
                window_status TEXT,
                is_active INTEGER,
                extra_json TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_cc_quota_readings_account_scope_time
                ON cc_quota_readings(account_hash, limit_scope, observed_at);
            CREATE INDEX IF NOT EXISTS ix_cc_quota_readings_observation
                ON cc_quota_readings(observation_key);
            CREATE TRIGGER IF NOT EXISTS cc_quota_observations_append_only_update
                BEFORE UPDATE ON cc_quota_observations
                BEGIN SELECT RAISE(ABORT, 'cc_quota_observations is append-only'); END;
            CREATE TRIGGER IF NOT EXISTS cc_quota_observations_append_only_delete
                BEFORE DELETE ON cc_quota_observations
                BEGIN SELECT RAISE(ABORT, 'cc_quota_observations is append-only'); END;
            CREATE TRIGGER IF NOT EXISTS cc_quota_readings_append_only_update
                BEFORE UPDATE ON cc_quota_readings
                BEGIN SELECT RAISE(ABORT, 'cc_quota_readings is append-only'); END;
            CREATE TRIGGER IF NOT EXISTS cc_quota_readings_append_only_delete
                BEFORE DELETE ON cc_quota_readings
                BEGIN SELECT RAISE(ABORT, 'cc_quota_readings is append-only'); END;
            CREATE TABLE IF NOT EXISTS cc_turn_usage (
                result_id TEXT NOT NULL,
                model TEXT NOT NULL,
                session_id TEXT NOT NULL,
                instance TEXT,
                started_at TEXT NOT NULL,
                observed_at TEXT NOT NULL,
                opening_cost_usd REAL NOT NULL,
                closing_cost_usd REAL NOT NULL,
                input_tokens INTEGER NOT NULL,
                output_tokens INTEGER NOT NULL,
                cache_write_5m_tokens INTEGER NOT NULL,
                cache_write_1h_tokens INTEGER NOT NULL,
                cache_read_tokens INTEGER NOT NULL,
                web_search_requests INTEGER NOT NULL,
                cost_usd REAL NOT NULL,
                recorded_at TEXT NOT NULL,
                PRIMARY KEY (result_id, model)
            );
            CREATE INDEX IF NOT EXISTS ix_cc_turn_usage_session ON cc_turn_usage(session_id, observed_at);
            CREATE INDEX IF NOT EXISTS ix_cc_turn_usage_time ON cc_turn_usage(observed_at, session_id);
            CREATE TABLE IF NOT EXISTS claude_instance_account_links (
                instance TEXT NOT NULL,
                account_key TEXT NOT NULL CHECK (length(account_key) = 10 AND account_key NOT GLOB '*[^a-f0-9]*'),
                org_key TEXT NOT NULL CHECK (length(org_key) = 10 AND org_key NOT GLOB '*[^a-f0-9]*'),
                action TEXT NOT NULL CHECK (action IN ('open','close')),
                at TEXT NOT NULL,
                evidence TEXT NOT NULL,
                rule_version TEXT NOT NULL,
                recorded_at TEXT NOT NULL,
                PRIMARY KEY (instance, at, account_key, org_key, action, evidence, rule_version)
            );
            CREATE TABLE IF NOT EXISTS claude_observation_quarantine (
                source_event_key TEXT NOT NULL,
                reason TEXT NOT NULL,
                rule_version TEXT NOT NULL,
                at TEXT NOT NULL,
                PRIMARY KEY (source_event_key, reason, rule_version)
            );
            CREATE TABLE IF NOT EXISTS claude_signal_decisions (
                id INTEGER PRIMARY KEY,
                event_key TEXT NOT NULL,
                account_key TEXT, org_key TEXT, basis TEXT NOT NULL,
                reason TEXT, series_check TEXT NOT NULL, rule_version TEXT NOT NULL,
                recorded_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_claude_signal_decisions_event
                ON claude_signal_decisions(event_key, id);
            CREATE TRIGGER IF NOT EXISTS claude_signal_decisions_update
                BEFORE UPDATE ON claude_signal_decisions
                BEGIN SELECT RAISE(ABORT, 'claude_signal_decisions is append-only'); END;
            CREATE TRIGGER IF NOT EXISTS claude_signal_decisions_delete
                BEFORE DELETE ON claude_signal_decisions
                BEGIN SELECT RAISE(ABORT, 'claude_signal_decisions is append-only'); END;
            CREATE TRIGGER IF NOT EXISTS claude_links_update
                BEFORE UPDATE ON claude_instance_account_links
                BEGIN SELECT RAISE(ABORT, 'claude_instance_account_links is append-only'); END;
            CREATE TRIGGER IF NOT EXISTS claude_links_delete
                BEFORE DELETE ON claude_instance_account_links
                BEGIN SELECT RAISE(ABORT, 'claude_instance_account_links is append-only'); END;
            CREATE TRIGGER IF NOT EXISTS claude_quarantine_update
                BEFORE UPDATE ON claude_observation_quarantine
                BEGIN SELECT RAISE(ABORT, 'claude_observation_quarantine is append-only'); END;
            CREATE TRIGGER IF NOT EXISTS claude_quarantine_delete
                BEFORE DELETE ON claude_observation_quarantine
                BEGIN SELECT RAISE(ABORT, 'claude_observation_quarantine is append-only'); END;
            CREATE VIEW IF NOT EXISTS claude_instance_intervals AS
                WITH anchors AS (
                    SELECT instance, at, MIN(account_key) AS account_key, MIN(org_key) AS org_key,
                           COUNT(DISTINCT account_key || org_key) AS identities,
                           MAX(action='close') AS closed
                    FROM claude_instance_account_links
                    GROUP BY instance, at
                )
                SELECT *, LEAD(at) OVER (PARTITION BY instance ORDER BY at) AS next_at FROM anchors;
            INSERT INTO cc_meta (key, value) VALUES ($schemaKey, $schemaVersion)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$schemaKey", SchemaMetaKey);
        command.Parameters.AddWithValue("$schemaVersion", SchemaVersion.ToString(CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await ClaudePageGuards.EnsureQuotaAsync(connection, cancellationToken);
    }

    /// <summary>
    /// Writes observations and their readings in one transaction. An
    /// observation or reading whose key is already stored is left exactly as
    /// it was; the counts say what was new.
    /// </summary>
    public Task<ClaudeQuotaInsertResult> InsertAsync(
        IReadOnlyList<ClaudeQuotaRecord> records,
        CancellationToken cancellationToken = default) =>
        InsertBatchAsync(records, null, null, cancellationToken);

    internal async Task<ClaudeQuotaInsertResult> InsertBatchAsync(
        IReadOnlyList<ClaudeQuotaRecord> records, string? cursorKey, string? cursor, CancellationToken cancellationToken,
        IReadOnlyList<ClaudeTurnResult>? results = null)
    {
        if (records.Count == 0 && cursorKey is null)
        {
            return new ClaudeQuotaInsertResult(0, 0);
        }

        // A batch with a cursor is read again from its log after a power loss.
        // Without one the source may be gone: Claude overwrites .claude.json.
        await using var connection = await OpenAsync(cancellationToken, durable: cursorKey is null);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var observation = connection.CreateCommand();
        observation.Transaction = transaction;
        observation.CommandText =
            """
            INSERT OR IGNORE INTO cc_quota_observations (
                observation_key, source, source_record_id, source_detail,
                observed_at, observed_at_raw, ingested_at, instance, session_key,
                account_hash, org_hash, account_basis, account_check, plan_type,
                rate_limit_tier, event_status, event_limit_type, event_resets_at,
                event_utilization_raw, surpassed_threshold_raw, overage_status,
                extra_json, previous_fetch_at, content_hash)
            VALUES (
                $key, $source, $record, $detail, $observed, $observedRaw, $ingested,
                $instance, $session, $account, $org, $basis, $check, $plan, $tier,
                $status, $type, $resets, $utilization, $surpassed, $overage, $extra,
                $previous, $content);
            """;
        foreach (var name in new[]
                 {
                     "$key", "$source", "$record", "$detail", "$observed", "$observedRaw", "$ingested",
                     "$instance", "$session", "$account", "$org", "$basis", "$check", "$plan", "$tier",
                     "$status", "$type", "$resets", "$utilization", "$surpassed", "$overage", "$extra",
                     "$previous", "$content"
                 })
        {
            observation.Parameters.Add(new SqliteParameter(name, DBNull.Value));
        }

        await using var reading = connection.CreateCommand();
        reading.Transaction = transaction;
        reading.CommandText =
            """
            INSERT OR IGNORE INTO cc_quota_readings (
                reading_key, observation_key, source, observed_at, account_hash,
                window_key, limit_scope, scope_model, used_percent, value_raw,
                value_scale, value_precision, rounding, resolution_points,
                reported_percent, resets_at, resets_at_raw, window_status,
                is_active, extra_json)
            VALUES (
                $key, $observation, $source, $observed, $account, $window, $scope,
                $model, $used, $raw, $scale, $precision, $rounding, $resolution,
                $reported, $resets, $resetsRaw, $status, $active, $extra);
            """;
        foreach (var name in new[]
                 {
                     "$key", "$observation", "$source", "$observed", "$account", "$window", "$scope",
                     "$model", "$used", "$raw", "$scale", "$precision", "$rounding", "$resolution",
                     "$reported", "$resets", "$resetsRaw", "$status", "$active", "$extra"
                 })
        {
            reading.Parameters.Add(new SqliteParameter(name, DBNull.Value));
        }

        var observations = 0;
        var readings = 0;
        foreach (var record in records)
        {
            var o = record.Observation;
            Set(observation, "$key", o.ObservationKey);
            Set(observation, "$source", o.Source);
            Set(observation, "$record", o.SourceRecordId);
            Set(observation, "$detail", o.SourceDetail);
            Set(observation, "$observed", ClaudeQuotaSignalKeys.Format(o.ObservedAt));
            Set(observation, "$observedRaw", o.ObservedAtRaw);
            Set(observation, "$ingested", ClaudeQuotaSignalKeys.Format(o.IngestedAt));
            Set(observation, "$instance", o.Instance);
            Set(observation, "$session", o.SessionKey);
            Set(observation, "$account", o.AccountHash);
            Set(observation, "$org", o.OrgHash);
            Set(observation, "$basis", o.AccountBasis);
            Set(observation, "$check", o.AccountCheck);
            Set(observation, "$plan", o.PlanType);
            Set(observation, "$tier", o.RateLimitTier);
            Set(observation, "$status", o.EventStatus);
            Set(observation, "$type", o.EventLimitType);
            Set(observation, "$resets", o.EventResetsAt is { } eventResets ? ClaudeQuotaSignalKeys.Format(eventResets) : null);
            Set(observation, "$utilization", o.EventUtilizationRaw);
            Set(observation, "$surpassed", o.SurpassedThresholdRaw);
            Set(observation, "$overage", o.OverageStatus);
            Set(observation, "$extra", o.ExtraJson);
            Set(observation, "$previous", o.PreviousFetchAt is { } previous ? ClaudeQuotaSignalKeys.Format(previous) : null);
            Set(observation, "$content", ContentHash(record));
            if (await observation.ExecuteNonQueryAsync(cancellationToken) == 0) continue;
            observations++;

            foreach (var r in record.Readings)
            {
                Set(reading, "$key", r.ReadingKey);
                Set(reading, "$observation", r.ObservationKey);
                Set(reading, "$source", r.Source);
                Set(reading, "$observed", ClaudeQuotaSignalKeys.Format(r.ObservedAt));
                Set(reading, "$account", r.AccountHash);
                Set(reading, "$window", r.WindowKey);
                Set(reading, "$scope", r.LimitScope);
                Set(reading, "$model", r.ScopeModel);
                Set(reading, "$used", r.UsedPercent);
                Set(reading, "$raw", r.ValueRaw);
                Set(reading, "$scale", r.ValueScale);
                Set(reading, "$precision", r.ValuePrecision);
                Set(reading, "$rounding", r.Rounding);
                Set(reading, "$resolution", r.ResolutionPoints);
                Set(reading, "$reported", r.ReportedPercent);
                Set(reading, "$resets", r.ResetsAt is { } resets ? ClaudeQuotaSignalKeys.Format(resets) : null);
                Set(reading, "$resetsRaw", r.ResetsAtRaw);
                Set(reading, "$status", r.WindowStatus);
                Set(reading, "$active", r.IsActive is { } active ? (active ? 1 : 0) : null);
                Set(reading, "$extra", r.ExtraJson);
                readings += await reading.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        var turns = 0;
        foreach (var result in results ?? [])
        {
            // The same message can come again: after a restart, or from a log that was renamed.
            await using var turn = connection.CreateCommand();
            turn.Transaction = transaction;
            turn.CommandText = """
                INSERT OR IGNORE INTO cc_turn_usage VALUES ($id, $model, $session, $instance, $started, $at, $opening, $closing,
                    $input, $output, $five, $hour, $read, $web, $usd, $now);
                """;
            foreach (var (model, used) in result.Models)
            {
                turn.Parameters.Clear();
                foreach (var (name, value) in new (string, object?)[]
                         {
                             ("$id", result.ResultId), ("$model", model), ("$session", result.SessionId), ("$instance", result.Instance),
                             ("$started", ClaudeQuotaSignalKeys.Format(result.StartedAt)), ("$at", ClaudeQuotaSignalKeys.Format(result.At)),
                             ("$opening", result.OpeningUsd), ("$closing", result.ClosingUsd),
                             ("$input", used.Input), ("$output", used.Output), ("$five", used.Write5m), ("$hour", used.Write1h),
                             ("$read", used.CacheRead), ("$web", used.Searches), ("$usd", (double)used.Usd),
                             ("$now", ClaudeQuotaSignalKeys.Format(DateTimeOffset.UtcNow))
                         })
                    turn.Parameters.AddWithValue(name, value ?? DBNull.Value);
                turns += await turn.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        if (cursorKey is not null)
        {
            await using var progress = connection.CreateCommand();
            progress.Transaction = transaction;
            progress.CommandText = """
                INSERT INTO cc_meta (key, value) VALUES ($key, $value)
                ON CONFLICT(key) DO UPDATE SET value=excluded.value WHERE cc_meta.value IS NOT excluded.value;
                """;
            progress.Parameters.AddWithValue("$key", cursorKey);
            progress.Parameters.AddWithValue("$value", cursor);
            await progress.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        if (observations != 0 || readings != 0 || turns != 0) _revisions?.Advance(SnapshotSource.Claude);
        return new ClaudeQuotaInsertResult(observations, readings);
    }

    /// <summary>
    /// Content comparison independent of observation and ingest time.
    /// A new fetch is retained even if its contents describe a plateau.
    /// </summary>
    public static string ContentHash(ClaudeQuotaRecord record)
    {
        var o = record.Observation;
        var builder = new StringBuilder();
        builder.Append(o.Source).Append('|')
            .Append(o.EventStatus).Append('|').Append(o.EventLimitType).Append('|').Append(o.EventUtilizationRaw)
            .Append('|').Append(o.SurpassedThresholdRaw).Append('|').Append(o.ExtraJson).Append('|')
            .Append(o.AccountHash).Append('|').Append(o.PlanType).Append('|').Append(o.RateLimitTier);
        foreach (var r in record.Readings.OrderBy(static r => r.WindowKey, StringComparer.Ordinal))
        {
            builder.Append(';').Append(r.WindowKey).Append('=').Append(r.ValueScale).Append(':').Append(r.ValueRaw).Append('/')
                .Append(r.ReportedPercent?.ToString("R", CultureInfo.InvariantCulture)).Append('@')
                .Append(r.ResetsAtRaw).Append('#').Append(r.WindowStatus).Append(r.IsActive).Append(r.ExtraJson);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    public async Task<IReadOnlyList<ClaudeQuotaSignalRow>> GetReadingsAsync(
        ClaudeQuotaSignalQuery query,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken, readOnly: true);
        return await GetReadingsAsync(connection, null, query, Resolutions, false, cancellationToken);
    }

    internal static async Task<IReadOnlyList<ClaudeQuotaSignalRow>> GetReadingsAsync(
        SqliteConnection connection, SqliteTransaction? transaction, ClaudeQuotaSignalQuery query,
        IReadOnlyDictionary<string, ClaudeSignalResolution> resolutions, bool newestFirst,
        CancellationToken cancellationToken)
    {
        var rows = new List<ClaudeQuotaSignalRow>();
        await ReadIntoAsync(connection, transaction, query, resolutions, newestFirst, cancellationToken,
            account => (query.UnassignedOnly ? account is not null
                : query.AccountHash is { } wanted && account != wanted) ? null : rows, 1, selectDayRows: false);
        return rows;
    }

    // Scheme B displays the same slice twice. Read it once in the current
    // transaction, applying the limit independently after identity resolution.
    internal static async Task<Dictionary<string, List<ClaudeQuotaSignalRow>>> ReadHistoriesAsync(
        SqliteConnection connection, SqliteTransaction transaction, string? school, string? personal,
        DateTimeOffset from, DateTimeOffset to, int limit,
        IReadOnlyDictionary<string, ClaudeSignalResolution> resolutions, CancellationToken token)
    {
        var rows = new Dictionary<string, List<ClaudeQuotaSignalRow>>(StringComparer.Ordinal);
        if (school is not null) rows[school] = [];
        if (personal is not null) rows[personal] = [];
        if (rows.Count == 0) return rows;
        await ReadIntoAsync(connection, transaction, new(From: from, To: to, Limit: limit), resolutions, true,
            token, account => account is null ? null : rows.GetValueOrDefault(account), rows.Count,
            selectDayRows: to - from == TimeSpan.FromDays(1));
        return rows;
    }

    private static async Task ReadIntoAsync(SqliteConnection connection, SqliteTransaction? transaction,
        ClaudeQuotaSignalQuery query, IReadOnlyDictionary<string, ClaudeSignalResolution> resolutions,
        bool newestFirst, CancellationToken cancellationToken,
        Func<string?, List<ClaudeQuotaSignalRow>?> select, int remaining, bool selectDayRows)
    {
        var limit = Math.Max(1, query.Limit);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var filters = new List<string>();
        if (query.LimitScope is { } scope)
        {
            filters.Add("r.limit_scope = $scope");
            command.Parameters.AddWithValue("$scope", scope);
        }

        if (query.Source is { } source)
        {
            filters.Add("r.source = $source");
            command.Parameters.AddWithValue("$source", source);
        }

        // For the one-day history, scan the full narrow index and fetch
        // matching rows in table order. The claimed account is not ownership.
        if (selectDayRows)
            filters.Add("r.rowid IN (SELECT rowid FROM cc_quota_readings WHERE observed_at >= $from AND observed_at < $to)");
        if (query.From is { } from)
        {
            if (!selectDayRows) filters.Add("r.observed_at >= $from");
            command.Parameters.AddWithValue("$from", ClaudeQuotaSignalKeys.Format(from));
        }

        if (query.To is { } to)
        {
            if (!selectDayRows) filters.Add("r.observed_at < $to");
            command.Parameters.AddWithValue("$to", ClaudeQuotaSignalKeys.Format(to));
        }

        command.CommandText =
            $"""
            SELECT r.reading_key, r.observation_key, r.source, o.source_detail, r.observed_at,
                   o.ingested_at, o.instance, o.session_key, r.account_hash, o.org_hash,
                   o.account_basis, o.account_check, o.plan_type, o.rate_limit_tier,
                   o.event_status, r.window_key, r.limit_scope, r.scope_model, r.used_percent,
                   r.value_raw, r.value_scale, r.value_precision, r.rounding,
                   r.resolution_points, r.reported_percent, r.resets_at, r.window_status,
                   r.is_active, o.previous_fetch_at, o.extra_json, r.extra_json
            FROM cc_quota_readings r
            JOIN cc_quota_observations o ON o.observation_key = r.observation_key
            {(filters.Count == 0 ? string.Empty : "WHERE " + string.Join(" AND ", filters))}
            ORDER BY r.observed_at {(newestFirst ? "DESC" : "ASC")}, r.reading_key {(newestFirst ? "DESC" : "ASC")};
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = reader.GetString(1);
            var decision = resolutions.GetValueOrDefault(key) ?? ClaudeSignalResolution.Isolate("pending");
            var result = select(decision.Account);
            if (result is null || result.Count >= limit) continue;
            result.Add(new ClaudeQuotaSignalRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                NullableString(reader, 3),
                ClaudeQuotaSignalKeys.ParseTime(reader.GetString(4)),
                ClaudeQuotaSignalKeys.ParseTime(reader.GetString(5)),
                NullableString(reader, 6),
                NullableString(reader, 7),
                decision.Account,
                decision.Org ?? NullableString(reader, 9),
                decision.Basis,
                decision.Reason ?? NullableString(reader, 11),
                NullableString(reader, 12),
                NullableString(reader, 13),
                NullableString(reader, 14),
                reader.GetString(15),
                reader.GetString(16),
                NullableString(reader, 17),
                reader.IsDBNull(18) ? null : reader.GetDouble(18),
                NullableString(reader, 19),
                reader.GetString(20),
                reader.IsDBNull(21) ? null : reader.GetDouble(21),
                NullableString(reader, 22),
                reader.IsDBNull(23) ? null : reader.GetDouble(23),
                reader.IsDBNull(24) ? null : reader.GetDouble(24),
                reader.IsDBNull(25) ? null : ClaudeQuotaSignalKeys.ParseTime(reader.GetString(25)),
                NullableString(reader, 26),
                reader.IsDBNull(27) ? null : reader.GetInt64(27) != 0,
                reader.IsDBNull(28) ? null : ClaudeQuotaSignalKeys.ParseTime(reader.GetString(28)),
                NullableString(reader, 29),
                NullableString(reader, 30),
                NullableString(reader, 8),
                decision.Reason,
                decision.Check));
            if (result.Count == limit && --remaining == 0) break;
        }
    }

    public async Task<IReadOnlyList<ClaudeQuotaSignalCount>> GetCountsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken, readOnly: true);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT observation_key, source, limit_scope, observed_at FROM cc_quota_readings;";
        var resolutions = Resolutions;
        var rows = new List<(string Source, string? Account, string Scope, string At)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add((reader.GetString(1), resolutions.GetValueOrDefault(reader.GetString(0))?.Account,
                reader.GetString(2), reader.GetString(3)));
        }
        return rows.GroupBy(row => (row.Source, row.Account, row.Scope))
            .Select(group => new ClaudeQuotaSignalCount(group.Key.Source, group.Key.Account, group.Key.Scope,
                group.LongCount(), ClaudeQuotaSignalKeys.ParseTime(group.Min(r => r.At)!),
                ClaudeQuotaSignalKeys.ParseTime(group.Max(r => r.At)!)))
            .OrderBy(r => r.Source).ThenBy(r => r.AccountHash).ThenBy(r => r.LimitScope).ToArray();
    }

    public async Task<IReadOnlyList<ClaudeQuotaSignalTotals>> GetTotalsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken, readOnly: true);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT source, COUNT(*), MIN(observed_at), MAX(observed_at), MAX(ingested_at)
            FROM cc_quota_observations
            GROUP BY source
            ORDER BY source;
            """;
        var result = new List<ClaudeQuotaSignalTotals>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new ClaudeQuotaSignalTotals(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.IsDBNull(2) ? null : ClaudeQuotaSignalKeys.ParseTime(reader.GetString(2)),
                reader.IsDBNull(3) ? null : ClaudeQuotaSignalKeys.ParseTime(reader.GetString(3)),
                reader.IsDBNull(4) ? null : ClaudeQuotaSignalKeys.ParseTime(reader.GetString(4))));
        }

        return result;
    }

    /// <summary>The newest stored snapshot of one config directory: its fetch time and content hash.</summary>
    public async Task<(DateTimeOffset ObservedAt, string ContentHash)?> GetLatestConfigSnapshotAsync(
        string configLabel,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken, readOnly: true);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT observed_at, content_hash
            FROM cc_quota_observations
            WHERE source = $source AND instance = $label
            ORDER BY observed_at DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$source", ClaudeQuotaSources.ClaudeConfigCache);
        command.Parameters.AddWithValue("$label", configLabel);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (ClaudeQuotaSignalKeys.ParseTime(reader.GetString(0)), reader.GetString(1))
            : null;
    }

    /// <summary>Read the existing refusal ledger; reduce identifiers and discard the message at the boundary.</summary>
    internal async Task<IReadOnlyList<ClaudeQuotaNotice>> ReadLimitEventsAsync(
        ClaudeQuotaIdentities identities, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken, readOnly: true);
        if (!await TableExistsAsync(connection, "cc_limit_events", cancellationToken)) return [];
        await using var command = connection.CreateCommand();
        // WS-C keeps the original type and late reset metadata in append-only
        // supplements. Older databases have only the native six columns.
        command.CommandText = await TableExistsAsync(connection, "cc_limit_event_supplements", cancellationToken)
            ? """
                SELECT e.event_key, e.session_id, e.observed_at, e.kind, COALESCE(e.resets_at, r.value),
                       e.message, COALESCE(e.limit_type, t.value)
                FROM cc_limit_events e
                LEFT JOIN cc_limit_event_supplements r ON r.event_key=e.event_key AND r.field='resets_at'
                LEFT JOIN cc_limit_event_supplements t ON t.event_key=e.event_key AND t.field='limit_type'
                ORDER BY e.observed_at;
                """
            : "SELECT event_key, session_id, observed_at, kind, resets_at, message, NULL FROM cc_limit_events ORDER BY observed_at;";
        var result = new List<ClaudeQuotaNotice>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new ClaudeQuotaNotice(
                identities.Event(reader.GetString(0)),
                identities.Session(reader.GetString(1)),
                ClaudeQuotaSignalKeys.ParseTime(reader.GetString(2)),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : ClaudeQuotaSignalKeys.ParseTime(reader.GetString(4)),
                ClaudeQuotaSignalRecords.ScopeModelFromNotice(NullableString(reader, 5)), NullableString(reader, 6)));
        }
        return result;
    }

    public async Task<string?> GetMetaAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken, readOnly: true);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM cc_meta WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>Collector bookkeeping (log cursors) lives in cc_meta, never in the fact tables.</summary>
    public async Task SetMetaAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO cc_meta (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value WHERE cc_meta.value IS NOT excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 0
            && key == "setting." + ClaudeCodeAnalyticsService.DesktopAccountLabelsKey)
            _revisions?.Advance(SnapshotSource.Claude, scopeChanged: true);
    }

    /// <summary>Desktop account labels the Claude page already keeps (64-digit key → label).</summary>
    public async Task<IReadOnlyDictionary<string, string>> GetAccountLabelsAsync(CancellationToken cancellationToken = default)
    {
        var json = await GetMetaAsync("setting." + ClaudeCodeAnalyticsService.DesktopAccountLabelsKey, cancellationToken);
        return new ClaudeAccountLabels(ParseLabels(json), ForecastBindings);
    }

    internal static Dictionary<string, string> ParseLabels(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// <paramref name="durable"/> flushes the log when the transaction commits.
    /// A transaction that finds nothing new writes no page and flushes nothing.
    /// Every open sets the level, so it never carries over to the next user of
    /// a pooled connection.
    /// </summary>
    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken, bool readOnly = false,
        bool durable = false)
    {
        var connection = new SqliteConnection(readOnly ? _readOnlyConnectionString : _connectionString);
        await connection.OpenAsync(cancellationToken);
        await SqliteSession.ConfigureAsync(connection, cancellationToken);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = readOnly
            ? "PRAGMA busy_timeout = 5000; PRAGMA mmap_size=2147483648;"
            : "PRAGMA busy_timeout = 5000; PRAGMA mmap_size=2147483648; PRAGMA synchronous = "
              + (durable ? "FULL;" : "NORMAL;");
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        if (!readOnly) await ClaudeCodeStore.EnableWriteGuardsAsync(connection, cancellationToken);
        return connection;
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", table);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static string? NullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static void Set(SqliteCommand command, string name, object? value) =>
        command.Parameters[name].Value = value ?? DBNull.Value;
}
