using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Storage;

public sealed record QuotaAdmissionReconciliationActionV12(
    string EventKey,
    string TargetState,
    string ReasonCode,
    DateTimeOffset DecidedAt,
    string ExpectedAdmissionSha256);

public sealed record QuotaAdmissionReconciliationResetV12(
    string ResetId,
    string AccountScopeHash,
    string SeriesKey,
    string WindowName,
    string BeforeEventKey,
    string CandidateEventKey,
    string ConfirmationEventKey,
    DateTimeOffset ResetObservedAt,
    DateTimeOffset ConfirmedAt,
    double BeforeUsedPercent,
    double AfterUsedPercent,
    string DetectionCode);

public sealed record QuotaAdmissionReconciliationHoldV12(
    string EventKey,
    string ReasonCode,
    string AdmissionSha256);

public sealed record QuotaAdmissionReconciliationPlanV12(
    string Contract,
    int ContractVersion,
    int SchemaVersion,
    bool ReadOnly,
    DateTimeOffset CheckedAt,
    long RawQuotaCount,
    long ExistingAcceptedCount,
    long ExistingRejectedCount,
    long PendingCount,
    string RawQuotaSha256,
    string AdmissionSha256,
    string ExistingTerminalSha256,
    string ExistingResetSha256,
    string PendingSha256,
    string SourceStateSha256,
    IReadOnlyList<QuotaAdmissionReconciliationActionV12> Actions,
    IReadOnlyList<QuotaAdmissionReconciliationResetV12> Resets,
    IReadOnlyList<QuotaAdmissionReconciliationHoldV12> Holds,
    string PlanSha256)
{
    public int ActionCount => Actions.Count;

    public int AcceptedActionCount =>
        Actions.Count(static item => item.TargetState == "accepted");

    public int RejectedActionCount =>
        Actions.Count(static item => item.TargetState == "rejected");
}

public sealed record QuotaAdmissionReconciliationApplyResultV12(
    string Contract,
    int ContractVersion,
    string Status,
    string PlanSha256,
    int AppliedActionCount,
    int InsertedResetCount,
    int HoldCount,
    long TotalChanges,
    bool ReadOnlyNoOp,
    string RawQuotaSha256,
    string PreservedTerminalSha256,
    string PreservedResetSha256,
    string PreservedHoldSha256);

public sealed partial class TelemetryRepository
{
    public const string QuotaAdmissionReconciliationContractV12 =
        "quota-admission-reconciliation-v1";

    public const int QuotaAdmissionReconciliationContractVersionV12 = 1;

    public static async Task<QuotaAdmissionReconciliationPlanV12>
        PlanQuotaAdmissionReconciliationV12Async(
            string databasePath,
            CancellationToken cancellationToken = default)
    {
        var fullPath = ValidateExistingReconciliationDatabasePath(databasePath);
        return await ReadQuotaReconciliationCopyAsync(
            fullPath,
            (connection, transaction) => BuildQuotaAdmissionReconciliationPlanV12Async(
                connection,
                transaction,
                DateTimeOffset.UtcNow,
                cancellationToken),
            cancellationToken);
    }

    public static async Task<QuotaAdmissionReconciliationApplyResultV12>
        ApplyQuotaAdmissionReconciliationV12Async(
            string databasePath,
            string expectedPlanSha256,
            CancellationToken cancellationToken = default)
    {
        ValidateHexV12(expectedPlanSha256, nameof(expectedPlanSha256));
        var fullPath = ValidateExistingReconciliationDatabasePath(databasePath);
        var preview = await PlanQuotaAdmissionReconciliationV12Async(
            fullPath,
            cancellationToken);
        EnsureExpectedReconciliationPlan(expectedPlanSha256, preview.PlanSha256);
        if (preview.ActionCount == 0 && preview.Resets.Count == 0)
        {
            return new QuotaAdmissionReconciliationApplyResultV12(
                QuotaAdmissionReconciliationContractV12,
                QuotaAdmissionReconciliationContractVersionV12,
                "already_converged",
                preview.PlanSha256,
                0,
                0,
                preview.Holds.Count,
                0,
                ReadOnlyNoOp: true,
                preview.RawQuotaSha256,
                preview.ExistingTerminalSha256,
                preview.ExistingResetSha256,
                await ComputeHoldAdmissionHashV12Async(
                    fullPath,
                    preview.Holds,
                    cancellationToken));
        }

        await using var connection = new SqliteConnection(
            CreateQuotaReconciliationConnectionString(
                fullPath,
                SqliteOpenMode.ReadWrite));
        await connection.OpenAsync(cancellationToken);
        await SqliteSession.ConfigureAsync(connection, cancellationToken);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var boundPlan = await BuildQuotaAdmissionReconciliationPlanV12Async(
            connection,
            transaction,
            DateTimeOffset.UtcNow,
            cancellationToken);
        EnsureExpectedReconciliationPlan(expectedPlanSha256, boundPlan.PlanSha256);

        var initialPendingKeys = boundPlan.Actions
            .Select(static item => item.EventKey)
            .Concat(boundPlan.Holds.Select(static item => item.EventKey))
            .ToHashSet(StringComparer.Ordinal);
        var newResetIds = boundPlan.Resets
            .Select(static item => item.ResetId)
            .ToHashSet(StringComparer.Ordinal);
        var changesBefore = await ReadTotalChangesV12Async(
            connection,
            transaction,
            cancellationToken);
        var holdKeys = boundPlan.Holds
            .Select(static item => item.EventKey)
            .ToHashSet(StringComparer.Ordinal);
        var expectedHoldEvidence = await ComputeAdmissionHashV12Async(
            connection,
            transaction,
            "all",
            excludedEventKeys: null,
            includedEventKeys: holdKeys,
            cancellationToken);

        foreach (var action in boundPlan.Actions)
        {
            await ApplyQuotaAdmissionActionV12Async(
                connection,
                transaction,
                action,
                cancellationToken);
        }

        foreach (var reset in boundPlan.Resets)
        {
            await InsertQuotaReconciliationResetV12Async(
                connection,
                transaction,
                reset,
                cancellationToken);
        }

        var changesAfter = await ReadTotalChangesV12Async(
            connection,
            transaction,
            cancellationToken);
        var totalChanges = changesAfter - changesBefore;
        var expectedChanges = boundPlan.Actions.Count + boundPlan.Resets.Count;
        if (totalChanges != expectedChanges)
        {
            throw new InvalidOperationException(
                "Quota reconciliation changed an unexpected number of rows.");
        }

        var rawEvidence = await ComputeRawQuotaHashV12Async(
            connection,
            transaction,
            cancellationToken);
        if (rawEvidence.Count != boundPlan.RawQuotaCount
            || !FixedTimeHexEquals(rawEvidence.Sha256, boundPlan.RawQuotaSha256))
        {
            throw new InvalidOperationException(
                "Quota reconciliation changed raw quota evidence.");
        }

        var preservedTerminal = await ComputeAdmissionHashV12Async(
            connection,
            transaction,
            "terminal",
            excludedEventKeys: initialPendingKeys,
            includedEventKeys: null,
            cancellationToken);
        if (!FixedTimeHexEquals(
                preservedTerminal.Sha256,
                boundPlan.ExistingTerminalSha256))
        {
            throw new InvalidOperationException(
                "Quota reconciliation changed a pre-existing terminal admission.");
        }

        var preservedResets = await ComputeResetHashV12Async(
            connection,
            transaction,
            excludedResetIds: newResetIds,
            cancellationToken);
        if (!FixedTimeHexEquals(
                preservedResets.Sha256,
                boundPlan.ExistingResetSha256))
        {
            throw new InvalidOperationException(
                "Quota reconciliation changed a pre-existing confirmed reset.");
        }

        var preservedHolds = await ComputeAdmissionHashV12Async(
            connection,
            transaction,
            "all",
            excludedEventKeys: null,
            includedEventKeys: holdKeys,
            cancellationToken);
        if (preservedHolds.Count != expectedHoldEvidence.Count
            || !FixedTimeHexEquals(
                preservedHolds.Sha256,
                expectedHoldEvidence.Sha256))
        {
            throw new InvalidOperationException(
                "Quota reconciliation changed a held pending admission.");
        }

        await EnsureNoForeignKeyViolationsV12Async(
            connection,
            transaction,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new QuotaAdmissionReconciliationApplyResultV12(
            QuotaAdmissionReconciliationContractV12,
            QuotaAdmissionReconciliationContractVersionV12,
            "applied",
            boundPlan.PlanSha256,
            boundPlan.Actions.Count,
            boundPlan.Resets.Count,
            boundPlan.Holds.Count,
            totalChanges,
            ReadOnlyNoOp: false,
            rawEvidence.Sha256,
            preservedTerminal.Sha256,
            preservedResets.Sha256,
            preservedHolds.Sha256);
    }

    private static async Task<QuotaAdmissionReconciliationPlanV12>
        BuildQuotaAdmissionReconciliationPlanV12Async(
            SqliteConnection connection,
            SqliteTransaction transaction,
            DateTimeOffset checkedAt,
            CancellationToken cancellationToken)
    {
        var schemaVersion = await ReadSchemaVersionV12Async(
            connection,
            transaction,
            cancellationToken);
        if (schemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Quota reconciliation requires schema {CurrentSchemaVersion}; observed {schemaVersion}.");
        }

        await EnsureQuotaReconciliationPreflightV12Async(
            connection,
            transaction,
            cancellationToken);

        var rawEvidence = await ComputeRawQuotaHashV12Async(
            connection,
            transaction,
            cancellationToken);
        var admissionEvidence = await ComputeAdmissionHashV12Async(
            connection,
            transaction,
            "all",
            excludedEventKeys: null,
            includedEventKeys: null,
            cancellationToken);
        var terminalEvidence = await ComputeAdmissionHashV12Async(
            connection,
            transaction,
            "terminal",
            excludedEventKeys: null,
            includedEventKeys: null,
            cancellationToken);
        var pendingEvidence = await ComputeAdmissionHashV12Async(
            connection,
            transaction,
            "pending",
            excludedEventKeys: null,
            includedEventKeys: null,
            cancellationToken);
        var resetEvidence = await ComputeResetHashV12Async(
            connection,
            transaction,
            excludedResetIds: null,
            cancellationToken);
        var rows = await ReadQuotaReconciliationRowsV12Async(
            connection,
            transaction,
            cancellationToken);
        var simulation = SimulateQuotaAdmissionReconciliationV12(rows);
        var acceptedCount = await ReadAdmissionStateCountV12Async(
            connection,
            transaction,
            "accepted",
            cancellationToken);
        var rejectedCount = await ReadAdmissionStateCountV12Async(
            connection,
            transaction,
            "rejected",
            cancellationToken);
        var pendingCount = rows.LongCount(
            static item => item.InitialState == "pending");
        var sourceStateSha256 = HashReconciliationFields(
            QuotaAdmissionReconciliationContractV12,
            schemaVersion.ToString(CultureInfo.InvariantCulture),
            rawEvidence.Count.ToString(CultureInfo.InvariantCulture),
            rawEvidence.Sha256,
            admissionEvidence.Count.ToString(CultureInfo.InvariantCulture),
            admissionEvidence.Sha256,
            resetEvidence.Count.ToString(CultureInfo.InvariantCulture),
            resetEvidence.Sha256);
        var planSha256 = ComputeQuotaReconciliationPlanHashV12(
            schemaVersion,
            rawEvidence,
            admissionEvidence,
            terminalEvidence,
            pendingEvidence,
            resetEvidence,
            simulation.Actions,
            simulation.Resets,
            simulation.Holds);
        return new QuotaAdmissionReconciliationPlanV12(
            QuotaAdmissionReconciliationContractV12,
            QuotaAdmissionReconciliationContractVersionV12,
            schemaVersion,
            ReadOnly: true,
            checkedAt,
            rawEvidence.Count,
            acceptedCount,
            rejectedCount,
            pendingCount,
            rawEvidence.Sha256,
            admissionEvidence.Sha256,
            terminalEvidence.Sha256,
            resetEvidence.Sha256,
            pendingEvidence.Sha256,
            sourceStateSha256,
            simulation.Actions,
            simulation.Resets,
            simulation.Holds,
            planSha256);
    }

    private static ReconciliationSimulationV12
        SimulateQuotaAdmissionReconciliationV12(
            IReadOnlyList<QuotaReconciliationRowV12> rows)
    {
        var actions = new Dictionary<
            string,
            QuotaAdmissionReconciliationActionV12>(StringComparer.Ordinal);
        var resets = new Dictionary<
            string,
            QuotaAdmissionReconciliationResetV12>(StringComparer.Ordinal);
        var pendingRows = rows
            .Where(static item => item.InitialState == "pending")
            .ToArray();
        var invalidSeries = pendingRows
            .Where(static item => !item.HasValidPersistedIdentity)
            .Select(static item => item.SeriesKey)
            .Where(static item => item is not null)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var group in rows
                     .Where(static item => item.SeriesKey is not null)
                     .GroupBy(static item => item.SeriesKey!, StringComparer.Ordinal))
        {
            if (invalidSeries.Contains(group.Key))
            {
                continue;
            }

            var series = group
                .OrderBy(static item => item.Point.ObservedAt)
                .ThenBy(static item => item.EventKey, StringComparer.Ordinal)
                .ToArray();
            foreach (var current in series.Where(
                         static item => item.InitialState == "pending"))
            {
                if (current.PlannedState != "pending")
                {
                    continue;
                }

                var currentIndex = Array.IndexOf(series, current);
                var anchor = series
                    .Take(currentIndex)
                    .LastOrDefault(static item => item.PlannedState == "accepted");
                var anchorIndex = anchor is null
                    ? -1
                    : Array.IndexOf(series, anchor);
                var candidate = series
                    .Skip(anchorIndex + 1)
                    .Take(currentIndex - anchorIndex - 1)
                    .LastOrDefault(static item => item.PlannedState == "pending");

                if (current.Point.BreakBefore)
                {
                    PlanAdmissionActionV12(
                        current,
                        "accepted",
                        "scoped_series_restart",
                        current.Point.ObservedAt,
                        actions);
                    continue;
                }

                if (candidate is not null && anchor is not null
                    && !IsResetCandidateV12(anchor.Point, candidate.Point))
                {
                    PlanAdmissionActionV12(
                        candidate,
                        "accepted",
                        "normal_progression",
                        current.Point.ObservedAt,
                        actions);
                    anchor = candidate;
                    candidate = null;
                }

                if (candidate is not null)
                {
                    if (anchor is not null
                        && IsResetIslandRecoveryV12(
                            anchor.Point,
                            candidate.Point,
                            current.Point))
                    {
                        PlanAdmissionActionV12(
                            candidate,
                            "rejected",
                            "reset_island_rejected",
                            candidate.Point.ObservedAt,
                            actions);
                        PlanAdmissionActionV12(
                            current,
                            "accepted",
                            "normal_progression",
                            current.Point.ObservedAt,
                            actions);
                        continue;
                    }

                    if (anchor is not null
                        && IsConfirmedResetV12(
                            anchor.Point,
                            candidate.Point,
                            current.Point))
                    {
                        PlanAdmissionActionV12(
                            candidate,
                            "accepted",
                            "confirmed_reset_candidate",
                            current.Point.ObservedAt,
                            actions);
                        PlanAdmissionActionV12(
                            current,
                            "accepted",
                            "confirmed_reset_followup",
                            current.Point.ObservedAt,
                            actions);
                        var reset = CreateQuotaReconciliationResetV12(
                            anchor,
                            candidate,
                            current);
                        resets.TryAdd(reset.ResetId, reset);
                        continue;
                    }

                    if (anchor is not null
                        && IsConfirmedQuotaTransitionWithoutResetV12(
                            anchor.Point,
                            candidate.Point,
                            current.Point))
                    {
                        PlanAdmissionActionV12(
                            candidate,
                            "accepted",
                            "confirmed_quota_transition_candidate",
                            current.Point.ObservedAt,
                            actions);
                        PlanAdmissionActionV12(
                            current,
                            "accepted",
                            "confirmed_quota_transition_followup",
                            current.Point.ObservedAt,
                            actions);
                    }

                    continue;
                }

                if (anchor is null)
                {
                    PlanAdmissionActionV12(
                        current,
                        "accepted",
                        "scoped_series_start",
                        current.Point.ObservedAt,
                        actions);
                    continue;
                }

                if (!IsResetCandidateV12(anchor.Point, current.Point))
                {
                    PlanAdmissionActionV12(
                        current,
                        "accepted",
                        "normal_progression",
                        current.Point.ObservedAt,
                        actions);
                }
            }

            // What a later accepted reading has overtaken, as SettleOvertakenV12Async does.
            for (var i = 0; i < series.Length; i++)
            {
                if (series[i].PlannedState == "pending"
                    && series.Take(i).LastOrDefault(static item => item.PlannedState == "accepted") is { } before
                    && series.Skip(i + 1).FirstOrDefault(static item => item.PlannedState == "accepted") is { } after
                    && JudgeOvertakenV12(before.Point, series[i].Point, after.Point) is var (state, reason))
                {
                    PlanAdmissionActionV12(series[i], state, reason, after.Point.ObservedAt, actions);
                }
            }
        }

        var holds = pendingRows
            .Where(static item => item.PlannedState == "pending")
            .OrderBy(static item => item.EventKey, StringComparer.Ordinal)
            .Select(
                static item => new QuotaAdmissionReconciliationHoldV12(
                    item.EventKey,
                    item.HasValidPersistedIdentity
                        ? item.PlannedReasonCode
                        : "invalid_persisted_identity",
                    item.InitialAdmissionSha256))
            .ToArray();
        return new ReconciliationSimulationV12(
            actions.Values
                .OrderBy(static item => item.EventKey, StringComparer.Ordinal)
                .ToArray(),
            resets.Values
                .OrderBy(static item => item.ResetId, StringComparer.Ordinal)
                .ToArray(),
            holds);
    }

    private static void PlanAdmissionActionV12(
        QuotaReconciliationRowV12 row,
        string targetState,
        string reasonCode,
        DateTimeOffset decidedAt,
        IDictionary<string, QuotaAdmissionReconciliationActionV12> actions)
    {
        if (row.InitialState != "pending" || row.PlannedState != "pending")
        {
            throw new InvalidOperationException(
                "Quota reconciliation attempted to change a non-pending admission.");
        }

        row.PlannedState = targetState;
        row.PlannedReasonCode = reasonCode;
        row.PlannedDecidedAt = decidedAt;
        actions.Add(
            row.EventKey,
            new QuotaAdmissionReconciliationActionV12(
                row.EventKey,
                targetState,
                reasonCode,
                decidedAt,
                row.InitialAdmissionSha256));
    }

    private static QuotaAdmissionReconciliationResetV12
        CreateQuotaReconciliationResetV12(
            QuotaReconciliationRowV12 anchor,
            QuotaReconciliationRowV12 candidate,
            QuotaReconciliationRowV12 confirmation)
    {
        if (string.IsNullOrWhiteSpace(candidate.AccountScopeHash))
        {
            throw new InvalidOperationException(
                "A confirmed quota reset lacks persisted account scope.");
        }

        return new QuotaAdmissionReconciliationResetV12(
            HashV12(
                candidate.Point.SeriesKey
                + "\0"
                + candidate.EventKey
                + "\0"
                + confirmation.EventKey),
            candidate.AccountScopeHash,
            candidate.Point.SeriesKey,
            candidate.Point.WindowName,
            anchor.EventKey,
            candidate.EventKey,
            confirmation.EventKey,
            candidate.Point.ObservedAt,
            confirmation.Point.ObservedAt,
            anchor.Point.UsedPercent,
            candidate.Point.UsedPercent,
            "confirmed_low_watermark_v1");
    }

    private static async Task<IReadOnlyList<QuotaReconciliationRowV12>>
        ReadQuotaReconciliationRowsV12Async(
            SqliteConnection connection,
            SqliteTransaction transaction,
            CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT
                samples.event_key,
                samples.provider,
                samples.session_id,
                samples.observed_at,
                samples.window_name,
                samples.used_percent,
                samples.window_minutes,
                samples.resets_at,
                samples.plan_type,
                samples.provenance,
                samples.quality_epoch,
                samples.source,
                samples.fetched_at,
                admissions.account_scope_hash,
                admissions.account_scope_source,
                admissions.series_key,
                admissions.material_fingerprint,
                admissions.admission_state,
                admissions.reason_code,
                admissions.break_before,
                admissions.created_at,
                admissions.decided_at
            FROM quota_sample_admissions AS admissions
            INNER JOIN quota_samples AS samples
                ON samples.event_key = admissions.event_key
            WHERE admissions.admission_state = 'pending'
               OR admissions.series_key IN (
                    SELECT DISTINCT series_key
                    FROM quota_sample_admissions
                    WHERE admission_state = 'pending'
                      AND series_key IS NOT NULL
               )
            ORDER BY admissions.series_key, samples.observed_at, samples.event_key;
            """;
        var rows = new List<QuotaReconciliationRowV12>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var eventKey = reader.GetString(0);
            var observedAt = ParseStorageTimeV12(reader.GetString(3));
            DateTimeOffset? resetsAt = reader.IsDBNull(7)
                ? null
                : ParseStorageTimeV12(reader.GetString(7));
            var seriesKey = reader.IsDBNull(15) ? null : reader.GetString(15);
            var breakBefore = reader.GetInt32(19) != 0;
            var point = new QuotaAdmissionPointV12(
                eventKey,
                observedAt,
                reader.GetString(4),
                reader.GetDouble(5),
                resetsAt,
                seriesKey ?? string.Empty,
                breakBefore)
            {
                WindowMinutes = reader.IsDBNull(6) ? null : reader.GetInt32(6)
            };
            var admissionValues = new string?[]
            {
                eventKey,
                reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.IsDBNull(14) ? null : reader.GetString(14),
                seriesKey,
                reader.IsDBNull(16) ? null : reader.GetString(16),
                reader.GetString(17),
                reader.GetString(18),
                breakBefore ? "1" : "0",
                reader.GetString(20),
                reader.IsDBNull(21) ? null : reader.GetString(21)
            };
            var initialState = reader.GetString(17);
            var initialReason = reader.GetString(18);
            var row = new QuotaReconciliationRowV12(
                eventKey,
                point,
                reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.IsDBNull(14) ? null : reader.GetString(14),
                seriesKey,
                reader.IsDBNull(16) ? null : reader.GetString(16),
                initialState,
                initialReason,
                HashReconciliationFields(admissionValues));
            row.HasValidPersistedIdentity =
                TryValidatePersistedQuotaIdentityV12(reader, row);
            rows.Add(row);
        }

        return rows;
    }

    private static bool TryValidatePersistedQuotaIdentityV12(
        SqliteDataReader reader,
        QuotaReconciliationRowV12 row)
    {
        if (row.InitialState != "pending")
        {
            return true;
        }

        if (!IsHexHashV12(row.AccountScopeHash)
            || !string.Equals(
                row.AccountScopeSource,
                AccountReadEmailScopeSourceV12,
                StringComparison.Ordinal)
            || !IsHexHashV12(row.SeriesKey)
            || !IsHexHashV12(row.MaterialFingerprint)
            || reader.GetInt32(10) != CurrentQualityEpoch)
        {
            return false;
        }

        try
        {
            var provenance = Enum.Parse<ProvenanceGrade>(
                reader.GetString(9),
                ignoreCase: false);
            var quota = new QuotaWindow(
                reader.GetString(4),
                reader.GetDouble(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6),
                reader.IsDBNull(7)
                    ? null
                    : ParseStorageTimeV12(reader.GetString(7)),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                provenance)
            {
                Source = reader.GetString(11),
                FetchedAt = reader.IsDBNull(12)
                    ? null
                    : ParseStorageTimeV12(reader.GetString(12))
            };
            var sample = new QuotaSampleWrite(
                row.EventKey,
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                row.Point.ObservedAt,
                quota);
            return FixedTimeHexEquals(
                CreateQuotaMaterialFingerprintV12(sample),
                row.MaterialFingerprint!);
        }
        catch (Exception exception) when (
            exception is ArgumentException
                or FormatException
                or OverflowException)
        {
            return false;
        }
    }

    private static async Task ApplyQuotaAdmissionActionV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        QuotaAdmissionReconciliationActionV12 action,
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
        AddParameter(command, "$state", action.TargetState);
        AddParameter(command, "$reason_code", action.ReasonCode);
        AddParameter(
            command,
            "$decided_at",
            action.DecidedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AddParameter(command, "$event_key", action.EventKey);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "Quota reconciliation action did not match exactly one pending row.");
        }
    }

    private static async Task InsertQuotaReconciliationResetV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        QuotaAdmissionReconciliationResetV12 reset,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO confirmed_quota_resets (
                reset_id, account_scope_hash, series_key, window_name,
                before_event_key, candidate_event_key, confirmation_event_key,
                reset_observed_at, confirmed_at, before_used_percent,
                after_used_percent, detection_code
            ) VALUES (
                $reset_id, $account_scope_hash, $series_key, $window_name,
                $before_event_key, $candidate_event_key, $confirmation_event_key,
                $reset_observed_at, $confirmed_at, $before_used_percent,
                $after_used_percent, $detection_code
            );
            """;
        AddParameter(command, "$reset_id", reset.ResetId);
        AddParameter(command, "$account_scope_hash", reset.AccountScopeHash);
        AddParameter(command, "$series_key", reset.SeriesKey);
        AddParameter(command, "$window_name", reset.WindowName);
        AddParameter(command, "$before_event_key", reset.BeforeEventKey);
        AddParameter(command, "$candidate_event_key", reset.CandidateEventKey);
        AddParameter(command, "$confirmation_event_key", reset.ConfirmationEventKey);
        AddParameter(
            command,
            "$reset_observed_at",
            reset.ResetObservedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AddParameter(
            command,
            "$confirmed_at",
            reset.ConfirmedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AddParameter(command, "$before_used_percent", reset.BeforeUsedPercent);
        AddParameter(command, "$after_used_percent", reset.AfterUsedPercent);
        AddParameter(command, "$detection_code", reset.DetectionCode);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "Quota reconciliation reset was not inserted exactly once.");
        }
    }

    private static async Task<HashEvidenceV12> ComputeRawQuotaHashV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        return await ComputeQueryHashV12Async(
            connection,
            transaction,
            """
            SELECT event_key, provider, session_id, observed_at, window_name,
                   used_percent, window_minutes, resets_at, plan_type,
                   provenance, quality_epoch, source, fetched_at
            FROM quota_samples
            ORDER BY event_key;
            """,
            13,
            include: null,
            cancellationToken);
    }

    private static async Task<HashEvidenceV12> ComputeAdmissionHashV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string scope,
        IReadOnlySet<string>? excludedEventKeys,
        IReadOnlySet<string>? includedEventKeys,
        CancellationToken cancellationToken)
    {
        var predicate = scope switch
        {
            "terminal" => "WHERE admission_state IN ('accepted', 'rejected')",
            "pending" => "WHERE admission_state = 'pending'",
            "all" => string.Empty,
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        };
        return await ComputeQueryHashV12Async(
            connection,
            transaction,
            $"""
            SELECT event_key, account_scope_hash, account_scope_source,
                   series_key, material_fingerprint, admission_state,
                   reason_code, break_before, created_at, decided_at
            FROM quota_sample_admissions
            {predicate}
            ORDER BY event_key;
            """,
            10,
            reader =>
            {
                var key = reader.GetString(0);
                return (excludedEventKeys is null || !excludedEventKeys.Contains(key))
                       && (includedEventKeys is null || includedEventKeys.Contains(key));
            },
            cancellationToken);
    }

    private static async Task<HashEvidenceV12> ComputeResetHashV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlySet<string>? excludedResetIds,
        CancellationToken cancellationToken)
    {
        return await ComputeQueryHashV12Async(
            connection,
            transaction,
            """
            SELECT reset_id, account_scope_hash, series_key, window_name,
                   before_event_key, candidate_event_key, confirmation_event_key,
                   reset_observed_at, confirmed_at, before_used_percent,
                   after_used_percent, detection_code
            FROM confirmed_quota_resets
            ORDER BY reset_id;
            """,
            12,
            reader => excludedResetIds is null
                      || !excludedResetIds.Contains(reader.GetString(0)),
            cancellationToken);
    }

    private static async Task<HashEvidenceV12> ComputeQueryHashV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string commandText,
        int columnCount,
        Func<SqliteDataReader, bool>? include,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long count = 0;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = commandText;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (include is not null && !include(reader))
            {
                continue;
            }

            count++;
            for (var index = 0; index < columnCount; index++)
            {
                AppendCanonicalHashField(
                    hash,
                    reader.IsDBNull(index)
                        ? null
                        : Convert.ToString(
                            reader.GetValue(index),
                            CultureInfo.InvariantCulture));
            }
        }

        return new HashEvidenceV12(
            count,
            Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }

    private static async Task<string> ComputeHoldAdmissionHashV12Async(
        string databasePath,
        IReadOnlyList<QuotaAdmissionReconciliationHoldV12> holds,
        CancellationToken cancellationToken)
    {
        if (holds.Count == 0)
        {
            return HashReconciliationFields(Array.Empty<string?>());
        }

        var holdKeys = holds.Select(static item => item.EventKey)
            .ToHashSet(StringComparer.Ordinal);
        var evidence = await ReadQuotaReconciliationCopyAsync(
            databasePath,
            (connection, transaction) => ComputeAdmissionHashV12Async(
                connection,
                transaction,
                "all",
                excludedEventKeys: null,
                includedEventKeys: holdKeys,
                cancellationToken),
            cancellationToken);
        return evidence.Sha256;
    }

    private static string ComputeQuotaReconciliationPlanHashV12(
        int schemaVersion,
        HashEvidenceV12 rawEvidence,
        HashEvidenceV12 admissionEvidence,
        HashEvidenceV12 terminalEvidence,
        HashEvidenceV12 pendingEvidence,
        HashEvidenceV12 resetEvidence,
        IReadOnlyList<QuotaAdmissionReconciliationActionV12> actions,
        IReadOnlyList<QuotaAdmissionReconciliationResetV12> resets,
        IReadOnlyList<QuotaAdmissionReconciliationHoldV12> holds)
    {
        var values = new List<string?>
        {
            QuotaAdmissionReconciliationContractV12,
            QuotaAdmissionReconciliationContractVersionV12.ToString(
                CultureInfo.InvariantCulture),
            schemaVersion.ToString(CultureInfo.InvariantCulture),
            rawEvidence.Count.ToString(CultureInfo.InvariantCulture),
            rawEvidence.Sha256,
            admissionEvidence.Count.ToString(CultureInfo.InvariantCulture),
            admissionEvidence.Sha256,
            terminalEvidence.Count.ToString(CultureInfo.InvariantCulture),
            terminalEvidence.Sha256,
            pendingEvidence.Count.ToString(CultureInfo.InvariantCulture),
            pendingEvidence.Sha256,
            resetEvidence.Count.ToString(CultureInfo.InvariantCulture),
            resetEvidence.Sha256
        };
        foreach (var action in actions)
        {
            values.Add("action");
            values.Add(action.EventKey);
            values.Add(action.TargetState);
            values.Add(action.ReasonCode);
            values.Add(action.DecidedAt.UtcDateTime.ToString(
                "O",
                CultureInfo.InvariantCulture));
            values.Add(action.ExpectedAdmissionSha256);
        }

        foreach (var reset in resets)
        {
            values.Add("reset");
            values.Add(reset.ResetId);
            values.Add(reset.AccountScopeHash);
            values.Add(reset.SeriesKey);
            values.Add(reset.WindowName);
            values.Add(reset.BeforeEventKey);
            values.Add(reset.CandidateEventKey);
            values.Add(reset.ConfirmationEventKey);
            values.Add(reset.ResetObservedAt.UtcDateTime.ToString(
                "O",
                CultureInfo.InvariantCulture));
            values.Add(reset.ConfirmedAt.UtcDateTime.ToString(
                "O",
                CultureInfo.InvariantCulture));
            values.Add(reset.BeforeUsedPercent.ToString(
                "R",
                CultureInfo.InvariantCulture));
            values.Add(reset.AfterUsedPercent.ToString(
                "R",
                CultureInfo.InvariantCulture));
            values.Add(reset.DetectionCode);
        }

        foreach (var hold in holds)
        {
            values.Add("hold");
            values.Add(hold.EventKey);
            values.Add(hold.ReasonCode);
            values.Add(hold.AdmissionSha256);
        }

        return HashReconciliationFields(values.ToArray());
    }

    private static string HashReconciliationFields(params string?[] values)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var value in values)
        {
            AppendCanonicalHashField(hash, value);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static void AppendCanonicalHashField(
        IncrementalHash hash,
        string? value)
    {
        Span<byte> length = stackalloc byte[4];
        if (value is null)
        {
            BinaryPrimitives.WriteInt32BigEndian(length, -1);
            hash.AppendData(length);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    private static async Task<int> ReadSchemaVersionV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken),
            CultureInfo.InvariantCulture);
    }

    private static async Task<long> ReadTotalChangesV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT total_changes();";
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken),
            CultureInfo.InvariantCulture);
    }

    private static async Task<long> ReadAdmissionStateCountV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string state,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT COUNT(*) FROM quota_sample_admissions "
            + "WHERE admission_state = $state;";
        AddParameter(command, "$state", state);
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken),
            CultureInfo.InvariantCulture);
    }

    private static async Task EnsureNoForeignKeyViolationsV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA foreign_key_check;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "Quota reconciliation produced a foreign-key violation.");
        }
    }

    private static async Task EnsureQuotaReconciliationPreflightV12Async(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using (var quickCheck = connection.CreateCommand())
        {
            quickCheck.Transaction = transaction;
            quickCheck.CommandText = "PRAGMA quick_check;";
            await using var reader = await quickCheck.ExecuteReaderAsync(
                cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)
                || !string.Equals(
                    reader.GetString(0),
                    "ok",
                    StringComparison.OrdinalIgnoreCase)
                || await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException(
                    "Quota reconciliation preflight quick_check failed.");
            }
        }

        await EnsureNoForeignKeyViolationsV12Async(
            connection,
            transaction,
            cancellationToken);
    }

    private static async Task<TResult> ReadQuotaReconciliationCopyAsync<TResult>(
        string databasePath,
        Func<SqliteConnection, SqliteTransaction, Task<TResult>> read,
        CancellationToken cancellationToken)
    {
        EnsureNoActiveReconciliationWal(databasePath);
        // Even a read-only SQLite connection can create WAL sidecars. Keep
        // those off the input copy, including on an already-converged apply.
        var scratch = Directory.CreateTempSubdirectory("tokenscope-quota-reconcile-");
        try
        {
            var copy = Path.Combine(scratch.FullName, Path.GetFileName(databasePath));
            File.Copy(databasePath, copy);
            var wal = databasePath + "-wal";
            if (File.Exists(wal))
            {
                File.Copy(wal, copy + "-wal");
            }

            EnsureNoActiveReconciliationWal(copy);
            await using var connection = new SqliteConnection(
                CreateQuotaReconciliationConnectionString(copy, SqliteOpenMode.ReadOnly));
            await connection.OpenAsync(cancellationToken);
            await SqliteSession.ConfigureAsync(connection, cancellationToken);
            await using var transaction = connection.BeginTransaction(deferred: true);
            var result = await read(connection, transaction);
            await transaction.RollbackAsync(cancellationToken);
            return result;
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private static string CreateQuotaReconciliationConnectionString(
        string databasePath,
        SqliteOpenMode mode)
    {
        return new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = mode,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 10
        }.ToString();
    }

    private static void EnsureNoActiveReconciliationWal(string databasePath)
    {
        var walPath = databasePath + "-wal";
        if (File.Exists(walPath) && new FileInfo(walPath).Length > 0)
        {
            throw new InvalidOperationException(
                "Quota reconciliation requires a closed, consistent database copy "
                + "without an active WAL. Capture an online backup first.");
        }
    }

    private static string ValidateExistingReconciliationDatabasePath(
        string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException(
                "Quota reconciliation requires an existing database copy.",
                fullPath);
        }

        return fullPath;
    }

    private static DateTimeOffset ParseStorageTimeV12(string value) =>
        DateTimeOffset.Parse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);

    private static bool IsHexHashV12(string? value) =>
        value is { Length: 64 }
        && value.All(Uri.IsHexDigit);

    private static void EnsureExpectedReconciliationPlan(
        string expected,
        string observed)
    {
        if (!FixedTimeHexEquals(expected, observed))
        {
            throw new InvalidOperationException(
                "Quota reconciliation plan hash no longer matches the database state.");
        }
    }

    private static bool FixedTimeHexEquals(string left, string right)
    {
        if (!IsHexHashV12(left) || !IsHexHashV12(right))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(left),
            Convert.FromHexString(right));
    }

    private sealed record HashEvidenceV12(long Count, string Sha256);

    private sealed record ReconciliationSimulationV12(
        IReadOnlyList<QuotaAdmissionReconciliationActionV12> Actions,
        IReadOnlyList<QuotaAdmissionReconciliationResetV12> Resets,
        IReadOnlyList<QuotaAdmissionReconciliationHoldV12> Holds);

    private sealed class QuotaReconciliationRowV12(
        string eventKey,
        QuotaAdmissionPointV12 point,
        string? accountScopeHash,
        string? accountScopeSource,
        string? seriesKey,
        string? materialFingerprint,
        string initialState,
        string initialReasonCode,
        string initialAdmissionSha256)
    {
        public string EventKey { get; } = eventKey;
        public QuotaAdmissionPointV12 Point { get; } = point;
        public string? AccountScopeHash { get; } = accountScopeHash;
        public string? AccountScopeSource { get; } = accountScopeSource;
        public string? SeriesKey { get; } = seriesKey;
        public string? MaterialFingerprint { get; } = materialFingerprint;
        public string InitialState { get; } = initialState;
        public string InitialAdmissionSha256 { get; } = initialAdmissionSha256;
        public string PlannedState { get; set; } = initialState;
        public string PlannedReasonCode { get; set; } = initialReasonCode;
        public DateTimeOffset? PlannedDecidedAt { get; set; }
        public bool HasValidPersistedIdentity { get; set; }
    }
}
