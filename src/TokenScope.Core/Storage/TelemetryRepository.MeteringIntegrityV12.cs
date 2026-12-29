using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed class QuotaAccountScopeV12
{
    internal QuotaAccountScopeV12(
        string accountScopeHash,
        string sourceCode)
    {
        AccountScopeHash = accountScopeHash;
        SourceCode = sourceCode;
    }

    public string AccountScopeHash { get; }

    public string SourceCode { get; }
}

public sealed record QuotaSampleEnvelopeV12(
    QuotaSampleWrite Sample,
    string MaterialFingerprint,
    QuotaAccountScopeV12? AccountScope);

public sealed record MeteringAnomalyV12(
    string AnomalyCode,
    string AggregationKey,
    DateTimeOffset ObservedAt,
    string? MaterialFingerprint = null);

public sealed record QuotaAdmissionWriteResultV12(
    string EventKey,
    string AdmissionState,
    string ReasonCode,
    bool BreakBefore,
    bool Duplicate);

public sealed partial class TelemetryRepository
{
    public const string AccountReadEmailScopeSourceV12 =
        "account_read_email_v1";

    private const double StrongQuotaDropV12 = 20d;
    private const double ResetIslandRecoveryToleranceV12 = 2d;
    private const double ResetConfirmationMaximumV12 = 5d;
    private const string OvertakenReasonV12 = "overtaken_unconfirmed";
    // A ledger that was stuck for days is brought up to date over several writes, not under one lock.
    private const int MaximumSettledPerWriteV12 = 24;
    private static readonly TimeSpan ResetTargetToleranceV12 =
        TimeSpan.FromMinutes(5);

    private static async Task InitializeMeteringIntegrityV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        int predecessorSchemaVersion,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS metering_anomalies (
                quality_epoch INTEGER NOT NULL,
                anomaly_code TEXT NOT NULL
                    CHECK (
                        LENGTH(anomaly_code) BETWEEN 1 AND 96
                        AND anomaly_code NOT GLOB '*[^a-z0-9_.:-]*'
                    ),
                aggregation_key TEXT NOT NULL
                    CHECK (
                        LENGTH(aggregation_key) = 64
                        AND aggregation_key NOT GLOB '*[^0-9A-Fa-f]*'
                    ),
                first_seen_at TEXT NOT NULL
                    CHECK (LENGTH(first_seen_at) BETWEEN 1 AND 64),
                last_seen_at TEXT NOT NULL
                    CHECK (LENGTH(last_seen_at) BETWEEN 1 AND 64),
                occurrences INTEGER NOT NULL DEFAULT 1
                    CHECK (occurrences > 0),
                last_material_fingerprint TEXT,
                CHECK (
                    last_material_fingerprint IS NULL
                    OR (
                        LENGTH(last_material_fingerprint) = 64
                        AND last_material_fingerprint
                            NOT GLOB '*[^0-9A-Fa-f]*'
                    )
                ),
                PRIMARY KEY (quality_epoch, anomaly_code, aggregation_key)
            );

            CREATE INDEX IF NOT EXISTS ix_metering_anomalies_last_seen
                ON metering_anomalies(quality_epoch, last_seen_at DESC);

            CREATE TABLE IF NOT EXISTS quota_sample_admissions (
                event_key TEXT PRIMARY KEY,
                account_scope_hash TEXT,
                account_scope_source TEXT,
                series_key TEXT,
                material_fingerprint TEXT,
                admission_state TEXT NOT NULL
                    CHECK (admission_state IN (
                        'pending',
                        'accepted',
                        'rejected'
                    )),
                reason_code TEXT NOT NULL
                    CHECK (
                        LENGTH(reason_code) BETWEEN 1 AND 96
                        AND reason_code NOT GLOB '*[^a-z0-9_.:-]*'
                    ),
                break_before INTEGER NOT NULL DEFAULT 0
                    CHECK (break_before IN (0, 1)),
                created_at TEXT NOT NULL
                    CHECK (LENGTH(created_at) BETWEEN 1 AND 64),
                decided_at TEXT,
                CHECK (
                    account_scope_hash IS NULL
                    OR (
                        LENGTH(account_scope_hash) = 64
                        AND account_scope_hash NOT GLOB '*[^0-9A-Fa-f]*'
                    )
                ),
                CHECK (
                    account_scope_source IS NULL
                    OR account_scope_source = 'account_read_email_v1'
                ),
                CHECK (
                    (account_scope_hash IS NULL)
                    = (account_scope_source IS NULL)
                ),
                CHECK (
                    series_key IS NULL
                    OR (
                        LENGTH(series_key) = 64
                        AND series_key NOT GLOB '*[^0-9A-Fa-f]*'
                    )
                ),
                CHECK (
                    material_fingerprint IS NULL
                    OR (
                        LENGTH(material_fingerprint) = 64
                        AND material_fingerprint NOT GLOB '*[^0-9A-Fa-f]*'
                    )
                ),
                CHECK (
                    admission_state = 'pending'
                    OR reason_code IN (
                        'legacy_pre_v12',
                        'legacy_current_v12'
                    )
                    OR (
                        account_scope_hash IS NOT NULL
                        AND series_key IS NOT NULL
                        AND material_fingerprint IS NOT NULL
                        AND decided_at IS NOT NULL
                    )
                ),
                FOREIGN KEY (event_key)
                    REFERENCES quota_samples(event_key)
                    ON DELETE RESTRICT
            );

            CREATE TABLE IF NOT EXISTS confirmed_quota_resets (
                reset_id TEXT PRIMARY KEY
                    CHECK (
                        LENGTH(reset_id) = 64
                        AND reset_id NOT GLOB '*[^0-9A-Fa-f]*'
                    ),
                account_scope_hash TEXT NOT NULL
                    CHECK (
                        LENGTH(account_scope_hash) = 64
                        AND account_scope_hash NOT GLOB '*[^0-9A-Fa-f]*'
                    ),
                series_key TEXT NOT NULL
                    CHECK (
                        LENGTH(series_key) = 64
                        AND series_key NOT GLOB '*[^0-9A-Fa-f]*'
                    ),
                window_name TEXT NOT NULL
                    CHECK (
                        LENGTH(window_name) BETWEEN 1 AND 64
                        AND window_name NOT GLOB '*[^A-Za-z0-9_.:-]*'
                    ),
                before_event_key TEXT NOT NULL,
                candidate_event_key TEXT NOT NULL UNIQUE,
                confirmation_event_key TEXT NOT NULL UNIQUE,
                reset_observed_at TEXT NOT NULL
                    CHECK (LENGTH(reset_observed_at) BETWEEN 1 AND 64),
                confirmed_at TEXT NOT NULL
                    CHECK (LENGTH(confirmed_at) BETWEEN 1 AND 64),
                before_used_percent REAL NOT NULL
                    CHECK (before_used_percent BETWEEN 0 AND 100),
                after_used_percent REAL NOT NULL
                    CHECK (after_used_percent BETWEEN 0 AND 100),
                detection_code TEXT NOT NULL
                    CHECK (
                        LENGTH(detection_code) BETWEEN 1 AND 96
                        AND detection_code NOT GLOB '*[^a-z0-9_.:-]*'
                    ),
                FOREIGN KEY (before_event_key)
                    REFERENCES quota_sample_admissions(event_key),
                FOREIGN KEY (candidate_event_key)
                    REFERENCES quota_sample_admissions(event_key),
                FOREIGN KEY (confirmation_event_key)
                    REFERENCES quota_sample_admissions(event_key)
            );

            INSERT OR IGNORE INTO quota_sample_admissions (
                event_key,
                admission_state,
                reason_code,
                break_before,
                created_at,
                decided_at
            )
            SELECT
                event_key,
                'accepted',
                'legacy_pre_v12',
                0,
                COALESCE(fetched_at, observed_at),
                COALESCE(fetched_at, observed_at)
            FROM quota_samples
            WHERE $is_pre_v12 = 1;

            CREATE TRIGGER IF NOT EXISTS quota_samples_v12_pending_ai
            AFTER INSERT ON quota_samples
            BEGIN
                INSERT OR IGNORE INTO quota_sample_admissions (
                    event_key,
                    admission_state,
                    reason_code,
                    break_before,
                    created_at
                ) VALUES (
                    NEW.event_key,
                    'pending',
                    'account_scope_unavailable',
                    0,
                    COALESCE(NEW.fetched_at, NEW.observed_at)
                );
            END;

            CREATE TRIGGER IF NOT EXISTS quota_admissions_terminal_bu
            BEFORE UPDATE ON quota_sample_admissions
            WHEN OLD.admission_state IN ('accepted', 'rejected')
            BEGIN
                SELECT RAISE(ABORT, 'terminal_quota_admission_is_immutable');
            END;

            CREATE TRIGGER IF NOT EXISTS quota_admissions_terminal_bd
            BEFORE DELETE ON quota_sample_admissions
            WHEN OLD.admission_state IN ('accepted', 'rejected')
            BEGIN
                SELECT RAISE(ABORT, 'terminal_quota_admission_is_immutable');
            END;

            CREATE TRIGGER IF NOT EXISTS confirmed_quota_resets_immutable_bu
            BEFORE UPDATE ON confirmed_quota_resets
            BEGIN
                SELECT RAISE(ABORT, 'confirmed_quota_reset_is_immutable');
            END;

            CREATE TRIGGER IF NOT EXISTS confirmed_quota_resets_immutable_bd
            BEFORE DELETE ON confirmed_quota_resets
            BEGIN
                SELECT RAISE(ABORT, 'confirmed_quota_reset_is_immutable');
            END;

            CREATE TRIGGER IF NOT EXISTS source_observations_v12_bounds_bi
            BEFORE INSERT ON source_observations
            WHEN LENGTH(NEW.observation_id) NOT BETWEEN 1 AND 128
              OR NEW.observation_id GLOB '*[^A-Za-z0-9_.:-]*'
              OR LENGTH(NEW.source_instance_id) NOT BETWEEN 1 AND 128
              OR NEW.source_instance_id GLOB '*[^A-Za-z0-9_.:-]*'
              OR LENGTH(NEW.source_kind) NOT BETWEEN 1 AND 64
              OR NEW.source_kind GLOB '*[^A-Za-z0-9_.:-]*'
              OR LENGTH(NEW.source_position) NOT BETWEEN 1 AND 128
              OR NEW.source_position GLOB '*[^A-Za-z0-9_.:-]*'
              OR LENGTH(NEW.source_schema_id) NOT BETWEEN 1 AND 96
              OR NEW.source_schema_id GLOB '*[^A-Za-z0-9_.:-]*'
              OR LENGTH(NEW.parser_contract_id) NOT BETWEEN 1 AND 96
              OR NEW.parser_contract_id GLOB '*[^A-Za-z0-9_.:-]*'
              OR LENGTH(NEW.collection_run_id) NOT BETWEEN 1 AND 128
              OR NEW.collection_run_id GLOB '*[^A-Za-z0-9_.:-]*'
              OR LENGTH(NEW.observed_at) NOT BETWEEN 1 AND 64
              OR (NEW.event_time IS NOT NULL
                  AND LENGTH(NEW.event_time) NOT BETWEEN 1 AND 64)
            BEGIN
                SELECT RAISE(ABORT, 'source_observation_v12_bounds');
            END;

            CREATE TRIGGER IF NOT EXISTS metering_anomalies_monotonic_bu
            BEFORE UPDATE ON metering_anomalies
            WHEN NEW.first_seen_at IS NOT OLD.first_seen_at
              OR NEW.occurrences <= OLD.occurrences
            BEGIN
                SELECT RAISE(ABORT, 'metering_anomaly_update_is_not_monotonic');
            END;

            DROP VIEW IF EXISTS admitted_quota_samples_v12;
            CREATE VIEW admitted_quota_samples_v12 AS
            SELECT
                samples.*,
                admissions.account_scope_hash,
                admissions.account_scope_source,
                admissions.series_key,
                admissions.material_fingerprint,
                admissions.reason_code AS admission_reason_code,
                admissions.break_before
            FROM quota_samples AS samples
            INNER JOIN quota_sample_admissions AS admissions
                ON admissions.event_key = samples.event_key
            WHERE admissions.admission_state = 'accepted';

            PRAGMA user_version = 12;
            """;
        AddParameter(
            command,
            "$is_pre_v12",
            predecessorSchemaVersion < 12 ? 1 : 0);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await ApplyWriteIndexesAsync(command, cancellationToken);
    }

    /// <summary>
    /// Creates a persisted account scope only from explicit account/read
    /// identity. A missing email remains unscoped; plan, limit and reset fields
    /// are intentionally not accepted by this contract.
    /// </summary>
    public static QuotaAccountScopeV12? CreateAccountReadEmailScopeV12(
        string? accountType,
        string? email)
    {
        var normalizedType = NormalizeIdentityPart(accountType);
        var normalizedEmail = NormalizeIdentityPart(email);
        if (!string.Equals(normalizedType, "chatgpt", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(normalizedEmail)
            || normalizedEmail.Length > 320
            || !normalizedEmail.Contains('@', StringComparison.Ordinal))
        {
            return null;
        }

        return new QuotaAccountScopeV12(
            HashV12(
                AccountReadEmailScopeSourceV12
                + "\0"
                + normalizedType
                + "\0"
                + normalizedEmail),
            AccountReadEmailScopeSourceV12);
    }

    public static string CreateQuotaMaterialFingerprintV12(
        QuotaSampleWrite sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        var quota = sample.Quota;
        return HashV12(
            string.Join(
                "\0",
                sample.Provider.Trim().ToLowerInvariant(),
                quota.WindowName.Trim().ToLowerInvariant(),
                sample.Timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                quota.UsedPercent.ToString("R", CultureInfo.InvariantCulture),
                quota.WindowMinutes?.ToString(CultureInfo.InvariantCulture) ?? "",
                quota.ResetsAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) ?? "",
                quota.PlanType?.Trim().ToLowerInvariant() ?? "",
                quota.Provenance.ToString(),
                quota.Source.Trim().ToLowerInvariant(),
                (quota.FetchedAt ?? sample.Timestamp).UtcDateTime.ToString(
                    "O",
                    CultureInfo.InvariantCulture)));
    }

    public static QuotaSampleEnvelopeV12 CreateQuotaEnvelopeV12(
        QuotaSampleWrite sample,
        QuotaAccountScopeV12? accountScope) =>
        new(sample, CreateQuotaMaterialFingerprintV12(sample), accountScope);

    public async Task<IReadOnlyList<QuotaAdmissionWriteResultV12>>
        StoreQuotaSamplesV12Async(
            IReadOnlyList<QuotaSampleEnvelopeV12> samples,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        foreach (var envelope in samples)
        {
            ValidateQuotaEnvelopeV12(envelope);
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var results = new List<QuotaAdmissionWriteResultV12>(samples.Count);
        foreach (var envelope in samples
                     .OrderBy(static item => item.Sample.Timestamp)
                     .ThenBy(static item => item.Sample.EventKey, StringComparer.Ordinal))
        {
            results.Add(
                await StoreQuotaSampleV12CoreAsync(
                    connection,
                    transaction,
                    envelope,
                    cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);
        if (results.Any(static r => !r.Duplicate)) MarkCodexCommitted();
        return results;
    }

    public async Task RecordMeteringAnomalyV12Async(
        MeteringAnomalyV12 anomaly,
        CancellationToken cancellationToken = default)
    {
        ValidateMeteringAnomalyV12(anomaly);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await RecordMeteringAnomalyV12CoreAsync(
            connection,
            transaction,
            anomaly,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<QuotaAdmissionWriteResultV12>
        StoreQuotaSampleV12CoreAsync(
            SqliteConnection connection,
            SqliteTransaction transaction,
            QuotaSampleEnvelopeV12 envelope,
            CancellationToken cancellationToken)
    {
        var physicalEventKey = await ResolveQuotaPhysicalEventKeyV12Async(
            connection,
            transaction,
            envelope.Sample.EventKey,
            envelope.MaterialFingerprint,
            cancellationToken);
        var existing = await ReadAdmissionV12Async(
            connection,
            transaction,
            physicalEventKey,
            cancellationToken);
        if (existing is not null
            && string.Equals(
                existing.MaterialFingerprint,
                envelope.MaterialFingerprint,
                StringComparison.OrdinalIgnoreCase)
            && existing.AdmissionState is "accepted" or "rejected")
        {
            return new QuotaAdmissionWriteResultV12(
                physicalEventKey,
                existing.AdmissionState,
                existing.ReasonCode,
                existing.BreakBefore,
                Duplicate: true);
        }

        await InsertQuotaSampleCoreAsync(
            connection,
            transaction,
            envelope.Sample with { EventKey = physicalEventKey },
            cancellationToken,
            recordUnscopedAnomaly: false);

        if (envelope.AccountScope is null)
        {
            await AssignPendingAdmissionIdentityV12Async(
                connection,
                transaction,
                physicalEventKey,
                accountScope: null,
                seriesKey: null,
                envelope.MaterialFingerprint,
                breakBefore: false,
                "account_scope_unavailable",
                cancellationToken);
            await RecordUnscopedQuotaAnomalyV12Async(
                connection,
                transaction,
                envelope.Sample,
                envelope.MaterialFingerprint,
                cancellationToken);
            return new QuotaAdmissionWriteResultV12(
                physicalEventKey,
                "pending",
                "account_scope_unavailable",
                false,
                existing is not null);
        }

        var series = await ResolveQuotaSeriesV12Async(
            connection,
            transaction,
            physicalEventKey,
            envelope.Sample,
            envelope.AccountScope,
            cancellationToken);
        var seriesKey = series.SeriesKey;
        var breakBefore = series.BreakBefore;
        await AssignPendingAdmissionIdentityV12Async(
            connection,
            transaction,
            physicalEventKey,
            envelope.AccountScope,
            seriesKey,
            envelope.MaterialFingerprint,
            breakBefore,
            "awaiting_admission",
            cancellationToken);

        var current = QuotaAdmissionPointV12.From(
            physicalEventKey,
            envelope.Sample,
            seriesKey,
            breakBefore);
        if (current.BreakBefore)
        {
            await DecideAdmissionV12Async(
                connection,
                transaction,
                current.EventKey,
                "accepted",
                "scoped_series_restart",
                current.ObservedAt,
                cancellationToken);
            return new QuotaAdmissionWriteResultV12(
                current.EventKey,
                "accepted",
                "scoped_series_restart",
                BreakBefore: true,
                Duplicate: false);
        }

        var previous = await ReadLatestAcceptedBeforeV12Async(
            connection,
            transaction,
            seriesKey,
            current,
            cancellationToken);
        var pending = await ReadLatestPendingBeforeV12Async(
            connection,
            transaction,
            seriesKey,
            current,
            cancellationToken);
        if (pending is not null && previous is not null)
        {
            if (IsAfterV12(pending, previous) && !IsResetCandidateV12(previous, pending))
            {
                // Left waiting by an older rule, although it goes on from the last accepted reading.
                await DecideAdmissionV12Async(
                    connection,
                    transaction,
                    pending.EventKey,
                    "accepted",
                    "normal_progression",
                    current.ObservedAt,
                    cancellationToken);
                previous = pending;
            }

            if (!IsAfterV12(pending, previous))
            {
                await SettleOvertakenV12Async(
                    connection,
                    transaction,
                    previous,
                    current.ObservedAt,
                    cancellationToken);
            }
        }

        if (pending is not null
            && (previous is null || IsAfterV12(pending, previous)))
        {
            var anchor = previous;
            if (anchor is not null
                && IsResetIslandRecoveryV12(anchor, pending, current))
            {
                await DecideAdmissionV12Async(
                    connection,
                    transaction,
                    pending.EventKey,
                    "rejected",
                    "reset_island_rejected",
                    pending.ObservedAt,
                    cancellationToken);
                await DecideAdmissionV12Async(
                    connection,
                    transaction,
                    current.EventKey,
                    "accepted",
                    "normal_progression",
                    current.ObservedAt,
                    cancellationToken);
                return new QuotaAdmissionWriteResultV12(
                    current.EventKey,
                    "accepted",
                    "normal_progression",
                    current.BreakBefore,
                    Duplicate: false);
            }

            if (anchor is not null
                && IsConfirmedResetV12(anchor, pending, current))
            {
                await DecideAdmissionV12Async(
                    connection,
                    transaction,
                    pending.EventKey,
                    "accepted",
                    "confirmed_reset_candidate",
                    current.ObservedAt,
                    cancellationToken);
                await DecideAdmissionV12Async(
                    connection,
                    transaction,
                    current.EventKey,
                    "accepted",
                    "confirmed_reset_followup",
                    current.ObservedAt,
                    cancellationToken);
                await InsertConfirmedResetV12Async(
                    connection,
                    transaction,
                    envelope.AccountScope.AccountScopeHash,
                    anchor,
                    pending,
                    current,
                    cancellationToken);
                return new QuotaAdmissionWriteResultV12(
                    current.EventKey,
                    "accepted",
                    "confirmed_reset_followup",
                    current.BreakBefore,
                    Duplicate: false);
            }

            if (anchor is not null
                && IsConfirmedQuotaTransitionWithoutResetV12(
                    anchor,
                    pending,
                    current))
            {
                await DecideAdmissionV12Async(
                    connection,
                    transaction,
                    pending.EventKey,
                    "accepted",
                    "confirmed_quota_transition_candidate",
                    current.ObservedAt,
                    cancellationToken);
                await DecideAdmissionV12Async(
                    connection,
                    transaction,
                    current.EventKey,
                    "accepted",
                    "confirmed_quota_transition_followup",
                    current.ObservedAt,
                    cancellationToken);
                return new QuotaAdmissionWriteResultV12(
                    current.EventKey,
                    "accepted",
                    "confirmed_quota_transition_followup",
                    current.BreakBefore,
                    Duplicate: false);
            }

            await UpdatePendingReasonV12Async(
                connection,
                transaction,
                current.EventKey,
                "awaiting_previous_candidate",
                cancellationToken);
            return new QuotaAdmissionWriteResultV12(
                current.EventKey,
                "pending",
                "awaiting_previous_candidate",
                current.BreakBefore,
                Duplicate: false);
        }

        if (previous is null)
        {
            await DecideAdmissionV12Async(
                connection,
                transaction,
                current.EventKey,
                "accepted",
                "scoped_series_start",
                current.ObservedAt,
                cancellationToken);
            return new QuotaAdmissionWriteResultV12(
                current.EventKey,
                "accepted",
                "scoped_series_start",
                current.BreakBefore,
                Duplicate: false);
        }

        if (IsResetCandidateV12(previous, current))
        {
            await UpdatePendingReasonV12Async(
                connection,
                transaction,
                current.EventKey,
                "awaiting_reset_confirmation",
                cancellationToken);
            return new QuotaAdmissionWriteResultV12(
                current.EventKey,
                "pending",
                "awaiting_reset_confirmation",
                current.BreakBefore,
                Duplicate: false);
        }

        await DecideAdmissionV12Async(
            connection,
            transaction,
            current.EventKey,
            "accepted",
            "normal_progression",
            current.ObservedAt,
            cancellationToken);
        return new QuotaAdmissionWriteResultV12(
            current.EventKey,
            "accepted",
            "normal_progression",
            current.BreakBefore,
            Duplicate: false);
    }

    /// <summary>
    /// Readings that still wait although a later one has been accepted. The accepted readings on both sides
    /// decide, oldest first as they arrived, and only the verdict changes. Each is looked at once: what stays
    /// unproven keeps waiting under its own reason. A reset recorded with a later pair keeps that time.
    /// </summary>
    private static async Task SettleOvertakenV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        QuotaAdmissionPointV12 accepted,
        DateTimeOffset decidedAt,
        CancellationToken cancellationToken)
    {
        foreach (var waiting in await ReadSeriesPointsV12Async(
                     connection,
                     transaction,
                     accepted.SeriesKey,
                     $"admissions.admission_state = 'pending' AND admissions.reason_code <> '{OvertakenReasonV12}'",
                     accepted,
                     before: true,
                     newestFirst: false,
                     MaximumSettledPerWriteV12,
                     cancellationToken))
        {
            var before = await ReadLatestAcceptedBeforeV12Async(
                connection,
                transaction,
                accepted.SeriesKey,
                waiting,
                cancellationToken);
            var after = await ReadFirstAcceptedAfterV12Async(
                connection,
                transaction,
                accepted.SeriesKey,
                waiting,
                cancellationToken);
            if (before is not null
                && JudgeOvertakenV12(before, waiting, after ?? accepted) is var (state, reason))
            {
                await DecideAdmissionV12Async(
                    connection,
                    transaction,
                    waiting.EventKey,
                    state,
                    reason,
                    decidedAt,
                    cancellationToken);
            }
            else
            {
                await UpdatePendingReasonV12Async(
                    connection,
                    transaction,
                    waiting.EventKey,
                    OvertakenReasonV12,
                    cancellationToken);
            }
        }
    }

    // The accepted reading after it can be much later, so it has to name the same new end or be close to zero too.
    private static (string State, string Reason)? JudgeOvertakenV12(
        QuotaAdmissionPointV12 before,
        QuotaAdmissionPointV12 waiting,
        QuotaAdmissionPointV12 after) =>
        !IsResetCandidateV12(before, waiting) ? ("accepted", "normal_progression")
        : IsResetIslandRecoveryV12(before, waiting, after) ? ("rejected", "reset_island_rejected")
        : IsConfirmedResetV12(before, waiting, after)
          || !IsSamePeriodV12(before, waiting)
             && IsConfirmedQuotaTransitionWithoutResetV12(before, waiting, after)
            ? ("accepted", "confirmed_by_later_reading")
        : null;

    private static async Task<string> ResolveQuotaPhysicalEventKeyV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string requestedEventKey,
        string materialFingerprint,
        CancellationToken cancellationToken)
    {
        var existing = await ReadAdmissionV12Async(
            connection,
            transaction,
            requestedEventKey,
            cancellationToken);
        if (existing is null
            || string.Equals(
                existing.MaterialFingerprint,
                materialFingerprint,
                StringComparison.OrdinalIgnoreCase))
        {
            return requestedEventKey;
        }

        return QuotaCollisionKeyV12(requestedEventKey, materialFingerprint);
    }

    private static string QuotaCollisionKeyV12(string requestedEventKey, string materialFingerprint) =>
        "quota-v12:" + HashV12(requestedEventKey + "\0" + materialFingerprint);

    private static async Task<QuotaAdmissionRowV12?> ReadAdmissionV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string eventKey,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT
                admission_state,
                reason_code,
                break_before,
                material_fingerprint
            FROM quota_sample_admissions
            WHERE event_key = $event_key;
            """;
        AddParameter(command, "$event_key", eventKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new QuotaAdmissionRowV12(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2) != 0,
                reader.IsDBNull(3) ? null : reader.GetString(3))
            : null;
    }

    private static async Task AssignPendingAdmissionIdentityV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string eventKey,
        QuotaAccountScopeV12? accountScope,
        string? seriesKey,
        string materialFingerprint,
        bool breakBefore,
        string reasonCode,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE quota_sample_admissions
            SET account_scope_hash = $account_scope_hash,
                account_scope_source = $account_scope_source,
                series_key = $series_key,
                material_fingerprint = $material_fingerprint,
                reason_code = $reason_code,
                break_before = $break_before
            WHERE event_key = $event_key
              AND admission_state = 'pending';
            """;
        AddParameter(command, "$account_scope_hash", accountScope?.AccountScopeHash);
        AddParameter(command, "$account_scope_source", accountScope?.SourceCode);
        AddParameter(command, "$series_key", seriesKey);
        AddParameter(command, "$material_fingerprint", materialFingerprint);
        AddParameter(command, "$reason_code", reasonCode);
        AddParameter(command, "$break_before", breakBefore ? 1 : 0);
        AddParameter(command, "$event_key", eventKey);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task DecideAdmissionV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string eventKey,
        string state,
        string reasonCode,
        DateTimeOffset decidedAt,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE quota_sample_admissions
            SET admission_state = $state,
                reason_code = $reason_code,
                decided_at = $decided_at
            WHERE event_key = $event_key
              AND admission_state = 'pending';
            """;
        AddParameter(command, "$state", state);
        AddParameter(command, "$reason_code", reasonCode);
        AddParameter(
            command,
            "$decided_at",
            decidedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AddParameter(command, "$event_key", eventKey);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdatePendingReasonV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string eventKey,
        string reasonCode,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE quota_sample_admissions
            SET reason_code = $reason_code
            WHERE event_key = $event_key
              AND admission_state = 'pending';
            """;
        AddParameter(command, "$reason_code", reasonCode);
        AddParameter(command, "$event_key", eventKey);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<QuotaAdmissionPointV12?>
        ReadLatestAcceptedBeforeV12Async(
            SqliteConnection connection,
            SqliteTransaction transaction,
            string seriesKey,
            QuotaAdmissionPointV12 boundary,
            CancellationToken cancellationToken)
    {
        return await ReadLatestSeriesPointV12Async(
            connection,
            transaction,
            seriesKey,
            "accepted",
            boundary,
            cancellationToken);
    }

    private static async Task<QuotaAdmissionPointV12?>
        ReadLatestPendingBeforeV12Async(
            SqliteConnection connection,
            SqliteTransaction transaction,
            string seriesKey,
            QuotaAdmissionPointV12 boundary,
            CancellationToken cancellationToken)
    {
        return await ReadLatestSeriesPointV12Async(
            connection,
            transaction,
            seriesKey,
            "pending",
            boundary,
            cancellationToken);
    }

    private static async Task<QuotaAdmissionPointV12?>
        ReadFirstAcceptedAfterV12Async(
            SqliteConnection connection,
            SqliteTransaction transaction,
            string seriesKey,
            QuotaAdmissionPointV12 boundary,
            CancellationToken cancellationToken) =>
        (await ReadSeriesPointsV12Async(
            connection,
            transaction,
            seriesKey,
            "admissions.admission_state = 'accepted'",
            boundary,
            before: false,
            newestFirst: false,
            limit: 1,
            cancellationToken)).FirstOrDefault();

    private static async Task<QuotaAdmissionPointV12?>
        ReadLatestSeriesPointV12Async(
            SqliteConnection connection,
            SqliteTransaction transaction,
            string seriesKey,
            string state,
            QuotaAdmissionPointV12 boundary,
            CancellationToken cancellationToken) =>
        (await ReadSeriesPointsV12Async(
            connection,
            transaction,
            seriesKey,
            $"admissions.admission_state = '{state}'",
            boundary,
            before: true,
            newestFirst: true,
            limit: 1,
            cancellationToken)).FirstOrDefault();

    // The condition is always one of the fixed texts above.
    private static async Task<IReadOnlyList<QuotaAdmissionPointV12>>
        ReadSeriesPointsV12Async(
            SqliteConnection connection,
            SqliteTransaction transaction,
            string seriesKey,
            string condition,
            QuotaAdmissionPointV12 boundary,
            bool before,
            bool newestFirst,
            int limit,
            CancellationToken cancellationToken)
    {
        var (side, order) = (before ? "<" : ">", newestFirst ? "DESC" : "ASC");
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            SELECT
                samples.event_key,
                samples.observed_at,
                samples.window_name,
                samples.used_percent,
                samples.resets_at,
                admissions.series_key,
                admissions.break_before,
                samples.window_minutes
            FROM quota_sample_admissions AS admissions
            INNER JOIN quota_samples AS samples
                ON samples.event_key = admissions.event_key
            WHERE admissions.series_key = $series_key
              AND {condition}
              AND (
                    samples.observed_at {side} $observed_at
                    OR (
                        samples.observed_at = $observed_at
                        AND samples.event_key {side} $event_key
                    )
              )
            ORDER BY samples.observed_at {order}, samples.event_key {order}
            LIMIT {limit};
            """;
        AddParameter(command, "$series_key", seriesKey);
        AddParameter(
            command,
            "$observed_at",
            boundary.ObservedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AddParameter(command, "$event_key", boundary.EventKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var points = new List<QuotaAdmissionPointV12>();
        while (await reader.ReadAsync(cancellationToken))
        {
            points.Add(
                new QuotaAdmissionPointV12(
                    reader.GetString(0),
                    DateTimeOffset.Parse(
                        reader.GetString(1),
                        CultureInfo.InvariantCulture),
                    reader.GetString(2),
                    reader.GetDouble(3),
                    reader.IsDBNull(4)
                        ? null
                        : DateTimeOffset.Parse(
                            reader.GetString(4),
                            CultureInfo.InvariantCulture),
                    reader.GetString(5),
                    reader.GetInt32(6) != 0)
                {
                    WindowMinutes = reader.IsDBNull(7) ? null : reader.GetInt32(7)
                });
        }

        return points;
    }

    private static async Task<QuotaSeriesResolutionV12> ResolveQuotaSeriesV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string eventKey,
        QuotaSampleWrite sample,
        QuotaAccountScopeV12 accountScope,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT
                admissions.account_scope_hash,
                admissions.series_key
            FROM quota_samples AS samples
                INDEXED BY ix_quota_samples_quality_time
            INNER JOIN quota_sample_admissions AS admissions
                ON admissions.event_key = samples.event_key
            WHERE admissions.admission_state = 'accepted'
              AND admissions.account_scope_hash IS NOT NULL
              AND admissions.series_key IS NOT NULL
              AND samples.quality_epoch = $quality_epoch
              AND samples.provider = $provider
              AND samples.window_name = $window_name COLLATE NOCASE
              AND (
                    samples.observed_at < $observed_at
                    OR (
                        samples.observed_at = $observed_at
                        AND samples.event_key < $event_key
                    )
              )
            ORDER BY samples.observed_at DESC, samples.event_key DESC
            LIMIT 1;
            """;
        AddParameter(command, "$provider", sample.Provider);
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$window_name", sample.Quota.WindowName);
        AddParameter(
            command,
            "$observed_at",
            sample.Timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AddParameter(command, "$event_key", eventKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new QuotaSeriesResolutionV12(
                CreateQuotaSeriesKeyV12(sample, accountScope),
                BreakBefore: false);
        }

        var previousScopeHash = reader.GetString(0);
        var previousSeriesKey = reader.GetString(1);
        if (string.Equals(
                previousScopeHash,
                accountScope.AccountScopeHash,
                StringComparison.OrdinalIgnoreCase))
        {
            return new QuotaSeriesResolutionV12(
                previousSeriesKey,
                BreakBefore: false);
        }

        return new QuotaSeriesResolutionV12(
            HashV12(
                CreateQuotaSeriesKeyV12(sample, accountScope)
                + "\0segment\0"
                + eventKey),
            BreakBefore: true);
    }

    private static async Task InsertConfirmedResetV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string accountScopeHash,
        QuotaAdmissionPointV12 anchor,
        QuotaAdmissionPointV12 candidate,
        QuotaAdmissionPointV12 confirmation,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT OR IGNORE INTO confirmed_quota_resets (
                reset_id,
                account_scope_hash,
                series_key,
                window_name,
                before_event_key,
                candidate_event_key,
                confirmation_event_key,
                reset_observed_at,
                confirmed_at,
                before_used_percent,
                after_used_percent,
                detection_code
            ) VALUES (
                $reset_id,
                $account_scope_hash,
                $series_key,
                $window_name,
                $before_event_key,
                $candidate_event_key,
                $confirmation_event_key,
                $reset_observed_at,
                $confirmed_at,
                $before_used_percent,
                $after_used_percent,
                'confirmed_low_watermark_v1'
            );
            """;
        AddParameter(
            command,
            "$reset_id",
            HashV12(
                candidate.SeriesKey
                + "\0"
                + candidate.EventKey
                + "\0"
                + confirmation.EventKey));
        AddParameter(command, "$account_scope_hash", accountScopeHash);
        AddParameter(command, "$series_key", candidate.SeriesKey);
        AddParameter(command, "$window_name", candidate.WindowName);
        AddParameter(command, "$before_event_key", anchor.EventKey);
        AddParameter(command, "$candidate_event_key", candidate.EventKey);
        AddParameter(command, "$confirmation_event_key", confirmation.EventKey);
        AddParameter(
            command,
            "$reset_observed_at",
            candidate.ObservedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AddParameter(
            command,
            "$confirmed_at",
            confirmation.ObservedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AddParameter(command, "$before_used_percent", Math.Clamp(anchor.UsedPercent, 0d, 100d));
        AddParameter(command, "$after_used_percent", Math.Clamp(candidate.UsedPercent, 0d, 100d));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool IsStrongDropV12(
        QuotaAdmissionPointV12 previous,
        QuotaAdmissionPointV12 current) =>
        previous.UsedPercent - current.UsedPercent >= StrongQuotaDropV12;

    private static bool IsAfterV12(
        QuotaAdmissionPointV12 candidate,
        QuotaAdmissionPointV12 boundary) =>
        candidate.ObservedAt > boundary.ObservedAt
        || (candidate.ObservedAt == boundary.ObservedAt
            && string.CompareOrdinal(candidate.EventKey, boundary.EventKey) > 0);

    private static bool HasStrongResetTargetChangeV12(
        QuotaAdmissionPointV12 previous,
        QuotaAdmissionPointV12 current) =>
        previous.ResetsAt is not null
        && current.ResetsAt is not null
        && (previous.ResetsAt.Value - current.ResetsAt.Value).Duration()
            > ResetTargetToleranceV12;

    /// <summary>
    /// One period of the window, although its end may have moved: before the first request Codex answers
    /// with "now plus the whole window", so polls more than five minutes apart never named the same end
    /// and a reset stayed unconfirmed for as long as the window was not used.
    /// </summary>
    private static bool IsSamePeriodV12(
        QuotaAdmissionPointV12 earlier,
        QuotaAdmissionPointV12 later) =>
        !HasStrongResetTargetChangeV12(earlier, later)
        || earlier.WindowMinutes is { } minutes
           && QuotaPeriods.Same(
               earlier.ObservedAt,
               earlier.ResetsAt!.Value,
               earlier.UsedPercent,
               later.ObservedAt,
               later.ResetsAt!.Value,
               TimeSpan.FromMinutes(minutes),
               ResetTargetToleranceV12);

    private static bool IsResetCandidateV12(
        QuotaAdmissionPointV12 previous,
        QuotaAdmissionPointV12 current) =>
        IsStrongDropV12(previous, current)
        || !IsSamePeriodV12(previous, current);

    private static bool IsResetIslandRecoveryV12(
        QuotaAdmissionPointV12 anchor,
        QuotaAdmissionPointV12 candidate,
        QuotaAdmissionPointV12 current) =>
        IsResetCandidateV12(anchor, candidate)
        && !HasStrongResetTargetChangeV12(anchor, current)
        && (Math.Abs(anchor.UsedPercent - current.UsedPercent)
                <= ResetIslandRecoveryToleranceV12
            // The candidate named another end, and this reading is back on the one before it. Requiring the
            // same percentage too left every later reading waiting as soon as a little more had been used.
            || !IsSamePeriodV12(anchor, candidate)
               && !IsStrongDropV12(anchor, current));

    private static bool IsConfirmedResetV12(
        QuotaAdmissionPointV12 anchor,
        QuotaAdmissionPointV12 candidate,
        QuotaAdmissionPointV12 current) =>
        IsResetCandidateV12(anchor, candidate)
        && anchor.UsedPercent > candidate.UsedPercent
        && candidate.UsedPercent <= 1d
        && current.UsedPercent >= candidate.UsedPercent
        && current.UsedPercent <= ResetConfirmationMaximumV12
        && IsSamePeriodV12(candidate, current);

    private static bool IsConfirmedQuotaTransitionWithoutResetV12(
        QuotaAdmissionPointV12 anchor,
        QuotaAdmissionPointV12 candidate,
        QuotaAdmissionPointV12 current) =>
        IsResetCandidateV12(anchor, candidate)
        && current.UsedPercent >= candidate.UsedPercent
        && IsSamePeriodV12(candidate, current);

    private static string CreateQuotaSeriesKeyV12(
        QuotaSampleWrite sample,
        QuotaAccountScopeV12 accountScope) =>
        HashV12(
            accountScope.AccountScopeHash.ToLowerInvariant()
            + "\0"
            + sample.Provider.Trim().ToLowerInvariant()
            + "\0"
            + sample.Quota.WindowName.Trim().ToLowerInvariant());

    private static async Task RecordUnscopedQuotaAnomalyV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        QuotaSampleWrite sample,
        string? materialFingerprint,
        CancellationToken cancellationToken)
    {
        await RecordMeteringAnomalyV12CoreAsync(
            connection,
            transaction,
            new MeteringAnomalyV12(
                "quota.account_scope_unavailable",
                HashV12(
                    "quota.account_scope_unavailable\0"
                    + sample.Provider.Trim().ToLowerInvariant()
                    + "\0"
                    + sample.Quota.WindowName.Trim().ToLowerInvariant()),
                sample.Quota.FetchedAt ?? sample.Timestamp,
                materialFingerprint),
            cancellationToken);
    }

    private static async Task AdmitLegacyCurrentQuotaSampleV12CoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        QuotaSampleWrite sample,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE quota_sample_admissions
            SET admission_state = 'accepted',
                reason_code = 'legacy_current_v12',
                decided_at = COALESCE($decided_at, created_at)
            WHERE event_key = $event_key
              AND admission_state = 'pending';
            """;
        AddParameter(
            command,
            "$decided_at",
            (sample.Quota.FetchedAt ?? sample.Timestamp)
                .UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AddParameter(command, "$event_key", sample.EventKey);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task RecordMeteringAnomalyV12CoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        MeteringAnomalyV12 anomaly,
        CancellationToken cancellationToken)
    {
        ValidateMeteringAnomalyV12(anomaly);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO metering_anomalies (
                quality_epoch,
                anomaly_code,
                aggregation_key,
                first_seen_at,
                last_seen_at,
                occurrences,
                last_material_fingerprint
            ) VALUES (
                $quality_epoch,
                $anomaly_code,
                $aggregation_key,
                $observed_at,
                $observed_at,
                1,
                $material_fingerprint
            )
            ON CONFLICT(quality_epoch, anomaly_code, aggregation_key)
            DO UPDATE SET
                last_seen_at = CASE
                    WHEN excluded.last_seen_at > metering_anomalies.last_seen_at
                        THEN excluded.last_seen_at
                    ELSE metering_anomalies.last_seen_at
                END,
                occurrences = metering_anomalies.occurrences + 1,
                last_material_fingerprint =
                    COALESCE(
                        excluded.last_material_fingerprint,
                        metering_anomalies.last_material_fingerprint
                    );
            """;
        AddParameter(command, "$quality_epoch", CurrentQualityEpoch);
        AddParameter(command, "$anomaly_code", anomaly.AnomalyCode);
        AddParameter(command, "$aggregation_key", anomaly.AggregationKey);
        AddParameter(
            command,
            "$observed_at",
            anomaly.ObservedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AddParameter(command, "$material_fingerprint", anomaly.MaterialFingerprint);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<CanonicalMeteringWriteOutcome>
        StoreCanonicalSourceObservationCoreAsync(
            SqliteConnection connection,
            SqliteTransaction? transaction,
            CanonicalSourceObservation observation,
            CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observation);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO source_observations (
                quality_epoch,
                observation_id,
                source_instance_id,
                source_kind,
                source_locator_hash,
                source_generation,
                source_position,
                observed_at,
                event_time,
                source_schema_id,
                parser_contract_id,
                payload_fingerprint,
                representation_kind,
                collection_run_id,
                parse_status
            ) VALUES (
                $quality_epoch,
                $observation_id,
                $source_instance_id,
                $source_kind,
                $source_locator_hash,
                $source_generation,
                $source_position,
                $observed_at,
                $event_time,
                $source_schema_id,
                $parser_contract_id,
                $payload_fingerprint,
                $representation_kind,
                $collection_run_id,
                $parse_status
            )
            ON CONFLICT(quality_epoch, observation_id) DO NOTHING;
            """;
        AddParameter(command, "$quality_epoch", observation.QualityEpoch);
        AddParameter(command, "$observation_id", observation.ObservationId);
        AddParameter(command, "$source_instance_id", observation.SourceInstanceId);
        AddParameter(command, "$source_kind", observation.SourceKind);
        AddParameter(command, "$source_locator_hash", observation.SourceLocatorHash);
        AddParameter(command, "$source_generation", observation.SourceGeneration);
        AddParameter(command, "$source_position", observation.SourcePosition);
        AddParameter(command, "$observed_at", ToStorageTime(observation.ObservedAt));
        AddParameter(command, "$event_time", ToStorageTime(observation.EventTime));
        AddParameter(command, "$source_schema_id", observation.SourceSchemaId);
        AddParameter(command, "$parser_contract_id", observation.ParserContractId);
        AddParameter(command, "$payload_fingerprint", observation.PayloadFingerprint);
        AddParameter(
            command,
            "$representation_kind",
            ToStorageValue(observation.RepresentationKind));
        AddParameter(command, "$collection_run_id", observation.CollectionRunId);
        AddParameter(command, "$parse_status", ToStorageValue(observation.ParseStatus));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1
            ? CanonicalMeteringWriteOutcome.Applied
            : CanonicalMeteringWriteOutcome.Duplicate;
    }

    private static void ValidateQuotaEnvelopeV12(QuotaSampleEnvelopeV12 envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(envelope.Sample);
        ArgumentException.ThrowIfNullOrWhiteSpace(envelope.Sample.EventKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(envelope.Sample.Provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(envelope.Sample.Quota.WindowName);
        ValidateHexV12(envelope.MaterialFingerprint, nameof(envelope.MaterialFingerprint));
        var expectedFingerprint =
            CreateQuotaMaterialFingerprintV12(envelope.Sample);
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(envelope.MaterialFingerprint),
                Convert.FromHexString(expectedFingerprint)))
        {
            throw new ArgumentException(
                "The material fingerprint does not match the quota sample.",
                nameof(envelope));
        }

        if (envelope.AccountScope is null)
        {
            return;
        }

        ValidateHexV12(
            envelope.AccountScope.AccountScopeHash,
            nameof(envelope.AccountScope.AccountScopeHash));
        if (!string.Equals(
                envelope.AccountScope.SourceCode,
                AccountReadEmailScopeSourceV12,
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Only explicit account/read email scope is supported.",
                nameof(envelope));
        }
    }

    private static void ValidateMeteringAnomalyV12(MeteringAnomalyV12 anomaly)
    {
        ArgumentNullException.ThrowIfNull(anomaly);
        ValidateSafeCodeV12(anomaly.AnomalyCode, 96, nameof(anomaly.AnomalyCode));
        ValidateHexV12(anomaly.AggregationKey, nameof(anomaly.AggregationKey));
        if (anomaly.MaterialFingerprint is not null)
        {
            ValidateHexV12(
                anomaly.MaterialFingerprint,
                nameof(anomaly.MaterialFingerprint));
        }
    }

    private static void ValidateSafeCodeV12(
        string value,
        int maximumLength,
        string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length > maximumLength
            || value.Any(
                static character =>
                    !(character is >= 'a' and <= 'z'
                      or >= '0' and <= '9'
                      or '.' or '_' or ':' or '-')))
        {
            throw new ArgumentException(
                "The value must be a bounded lowercase safe code.",
                parameterName);
        }
    }

    private static void ValidateHexV12(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length != 64
            || value.Any(
                static character => !Uri.IsHexDigit(character)))
        {
            throw new ArgumentException(
                "The value must be a 64-character hexadecimal hash.",
                parameterName);
        }
    }

    private static string NormalizeIdentityPart(string? value) =>
        value?.Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant()
        ?? string.Empty;

    private static string HashV12(string value) =>
        Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant();

    private sealed record QuotaAdmissionRowV12(
        string AdmissionState,
        string ReasonCode,
        bool BreakBefore,
        string? MaterialFingerprint);

    private sealed record QuotaSeriesResolutionV12(
        string SeriesKey,
        bool BreakBefore);

    private sealed record QuotaAdmissionPointV12(
        string EventKey,
        DateTimeOffset ObservedAt,
        string WindowName,
        double UsedPercent,
        DateTimeOffset? ResetsAt,
        string SeriesKey,
        bool BreakBefore)
    {
        public int? WindowMinutes { get; init; }

        public static QuotaAdmissionPointV12 From(
            string eventKey,
            QuotaSampleWrite sample,
            string seriesKey,
            bool breakBefore) =>
            new(
                eventKey,
                sample.Timestamp,
                sample.Quota.WindowName,
                sample.Quota.UsedPercent,
                sample.Quota.ResetsAt,
                seriesKey,
                breakBefore)
            {
                WindowMinutes = sample.Quota.WindowMinutes
            };
    }
}
