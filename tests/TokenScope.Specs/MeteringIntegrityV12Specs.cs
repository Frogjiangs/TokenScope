using Microsoft.Data.Sqlite;
using TokenScope.Core.Contracts;
using TokenScope.Core.Domain;
using TokenScope.Core.Storage;

public static class MeteringIntegrityV12Specs
{
    public static async Task RunAllAsync()
    {
        await MigrationIsAdditiveIdempotentAndRollbackSafeAsync();
        await ExistingV12IndexesUpgradeOnceAsync();
        await LegacyAndNakedWritesHaveExplicitAdmissionAsync();
        await ObservationAndAnomalyContractsAreBoundedAsync();
        await SameMinuteIdentityAndAccountBreaksAreStableAsync();
        await HistoryAndRunwayStayWithinAccountSegmentsAsync();
        await ResetAdmissionStateMachineIsFailClosedAsync();
        await StalePendingCannotCrossNewerAcceptedAnchorAsync();
        await QuotaReconciliationRejectsActiveWalAsync();
        await QuotaReconciliationIsBoundAndIdempotentAsync();
        await ConcurrentConfirmationCreatesOneResetAsync();
        await V12BatchesRollbackAtomicallyAsync();
    }

    private static async Task MigrationIsAdditiveIdempotentAndRollbackSafeAsync()
    {
        var root = CreateRoot("tokenscope-v12-migration");
        try
        {
            var v11Path = Path.Combine(root, "v11.db");
            var v11 = new TelemetryRepository(v11Path);
            await v11.InitializeAsync(runAccountingQualityDiagnostic: false);
            await v11.InsertTokenSampleAsync(
                new TokenSample(
                    "epoch1-exact",
                    "codex",
                    "v12-migration-session",
                    DateTimeOffset.Parse("2026-08-11T00:00:00Z"),
                    new TokenUsage(7, 2, 0, 3, 0, 10),
                    new TokenUsage(7, 2, 0, 3, 0, 10),
                    IsBaseline: false,
                    ProvenanceGrade.LocalExact)
                {
                    LogicalEventKey = "v12-migration-logical",
                    TokenOrdinal = 1,
                    SemanticFingerprint = new string('a', 64)
                });
            await DowngradeV12FixtureAsync(v11Path, 11);
            await InsertRawQuotaAsync(
                v11Path,
                "legacy-quota-v11",
                DateTimeOffset.Parse("2026-08-11T00:00:00Z"),
                25);
            var before = await ReadEpochOneTotalsAsync(v11Path);

            await v11.InitializeAsync(runAccountingQualityDiagnostic: false);
            await v11.InitializeAsync(runAccountingQualityDiagnostic: false);
            var after = await ReadEpochOneTotalsAsync(v11Path);
            Expect(await ScalarLongAsync(v11Path, "PRAGMA user_version;") == 12,
                "The v11 migration did not finish at schema 12.");
            Expect(
                await ScalarLongAsync(
                    v11Path,
                    "SELECT COUNT(*) FROM accounting_quality_epochs WHERE epoch = 2 AND activated_at IS NULL;") == 1
                && await ScalarLongAsync(
                    v11Path,
                    "SELECT COUNT(*) FROM accounting_quality_epochs WHERE epoch = 3;") == 0,
                "Schema 12 activated canonical epoch 2 or invented epoch 3.");
            Expect(before == after,
                "The v12 migration changed epoch-1 token sums or counts.");
            Expect(
                await ScalarLongAsync(
                    v11Path,
                    "SELECT COUNT(*) FROM quota_sample_admissions WHERE admission_state = 'accepted' AND reason_code = 'legacy_pre_v12';") == 1,
                "A pre-v12 quota row was not explicitly admitted as legacy evidence.");

            var v10Path = Path.Combine(root, "v10.db");
            var v10 = new TelemetryRepository(v10Path);
            await v10.InitializeAsync(runAccountingQualityDiagnostic: false);
            await DowngradeV12FixtureAsync(v10Path, 10);
            await v10.InitializeAsync(runAccountingQualityDiagnostic: false);
            Expect(await ScalarLongAsync(v10Path, "PRAGMA user_version;") == 12,
                "The v10-to-v12 additive migration failed.");

            var rollbackPath = Path.Combine(root, "rollback.db");
            var rollback = new TelemetryRepository(rollbackPath);
            await rollback.InitializeAsync(runAccountingQualityDiagnostic: false);
            await DowngradeV12FixtureAsync(rollbackPath, 11);
            await ExecuteAsync(
                rollbackPath,
                "CREATE TABLE metering_anomalies (incompatible TEXT);");
            await ExpectSqliteFailureAsync(
                () => rollback.InitializeAsync(runAccountingQualityDiagnostic: false),
                "A malformed schema-11 predecessor did not fail migration.");
            Expect(await ScalarLongAsync(rollbackPath, "PRAGMA user_version;") == 11,
                "A failed v12 migration changed user_version.");
            Expect(
                await ObjectCountAsync(rollbackPath, "quota_sample_admissions") == 0
                && await ObjectCountAsync(rollbackPath, "confirmed_quota_resets") == 0,
                "A failed v12 migration leaked sidecar objects.");
            await ExecuteAsync(rollbackPath, "DROP TABLE metering_anomalies;");
            await rollback.InitializeAsync(runAccountingQualityDiagnostic: false);
            Expect(await ScalarLongAsync(rollbackPath, "PRAGMA user_version;") == 12,
                "A repaired v11 database did not migrate to v12.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task ExistingV12IndexesUpgradeOnceAsync()
    {
        var root = CreateRoot("tokenscope-v12-indexes");
        var path = Path.Combine(root, "spec.db");
        Task OpenAsync() => new TelemetryRepository(path)
            .InitializeAsync(runAccountingQualityDiagnostic: false);
        try
        {
            await OpenAsync();
            var repository = new TelemetryRepository(path);
            var at = DateTimeOffset.UtcNow.AddMinutes(-3);
            await repository.StoreQuotaSamplesV12Async(
                [Envelope("anchor", at, 70, Scope()), Envelope("candidate", at.AddSeconds(1), 0, Scope())]);
            await InsertRawQuotaAsync(path, "unscoped", at.AddSeconds(2), 30);
            await repository.InsertQuotaSampleAsync(
                "legacy", "codex", null, at.AddSeconds(3), Quota(25, at.AddHours(5), at.AddSeconds(3)));

            // Reproduce a current v12 database that takes the fast startup path.
            await ExecuteAsync(path, """
                DROP INDEX IF EXISTS ix_quota_admissions_known_series;
                DROP INDEX IF EXISTS ix_quota_admissions_known_scope;
                DROP INDEX IF EXISTS ix_token_samples_baseline_time;
                CREATE INDEX IF NOT EXISTS ix_quota_admissions_series_time
                    ON quota_sample_admissions(series_key, admission_state, event_key);
                CREATE INDEX IF NOT EXISTS ix_quota_admissions_scope
                    ON quota_sample_admissions(account_scope_hash, admission_state);
                CREATE INDEX IF NOT EXISTS ix_token_samples_quality_time
                    ON token_samples(quality_epoch, provider, is_baseline, observed_at);
                CREATE INDEX IF NOT EXISTS ix_sessions_project ON sessions(project_name, last_event_at DESC);
                CREATE INDEX IF NOT EXISTS ix_quota_samples_time ON quota_samples(provider, observed_at DESC);
                CREATE INDEX IF NOT EXISTS ix_tool_events_session_time ON tool_events(provider, session_id, observed_at);
                CREATE INDEX IF NOT EXISTS ix_tool_events_provider_time ON tool_events(provider, observed_at DESC);
                """);
            SqliteConnection.ClearAllPools();
            var before = await TelemetryRepository.PlanQuotaAdmissionReconciliationV12Async(path);
            const string oldIndexes = """
                SELECT count(*) FROM sqlite_schema WHERE type = 'index' AND name IN (
                    'ix_sessions_project', 'ix_tool_events_session_time', 'ix_tool_events_provider_time',
                    'ix_quota_samples_time', 'ix_token_samples_quality_time',
                    'ix_quota_admissions_series_time', 'ix_quota_admissions_scope')
                """;
            await new TelemetryRepository(path, _ => 0).InitializeAsync(runAccountingQualityDiagnostic: false);
            Expect(await ScalarLongAsync(path, oldIndexes) == 7,
                "A low-space startup should defer optional index replacement.");
            await ExecuteAsync(path, "CREATE TABLE ix_quota_admissions_known_scope (collision INTEGER);");
            await ExpectSqliteFailureAsync(OpenAsync, "A failed index replacement was not reported.");
            Expect(await ScalarLongAsync(path, oldIndexes) == 7
                && await ObjectCountAsync(path, "ix_quota_admissions_known_series") == 0,
                "Failed index replacement left a partially modified database.");
            await ExecuteAsync(path, "DROP TABLE ix_quota_admissions_known_scope;");

            await OpenAsync();
            var version = await ScalarLongAsync(path, "PRAGMA schema_version;");
            Expect(await ScalarLongAsync(path, oldIndexes) == 0
                && await ScalarLongAsync(path, """
                    SELECT count(*) FROM pragma_index_list('quota_sample_admissions')
                    WHERE name IN ('ix_quota_admissions_known_scope', 'ix_quota_admissions_known_series')
                      AND partial = 1 AND "unique" = 0
                    """) == 2
                && await ScalarLongAsync(path, """
                    SELECT count(*) FROM pragma_index_list('token_samples')
                    WHERE name = 'ix_token_samples_baseline_time' AND partial = 1
                    """) == 1,
                "Expected partial indexes on known identities and baseline samples.");
            await OpenAsync();
            Expect(await ScalarLongAsync(path, "PRAGMA user_version;") == 12
                && await ScalarLongAsync(path, "PRAGMA schema_version;") == version,
                "A second v12 startup changed the schema.");
            // An older binary doing a full schema repair can add obsolete
            // indexes back alongside all three replacements.
            await ExecuteAsync(path, """
                CREATE INDEX ix_sessions_project ON sessions(project_name, last_event_at DESC);
                CREATE INDEX ix_quota_admissions_scope
                    ON quota_sample_admissions(account_scope_hash, admission_state);
                """);
            await OpenAsync();
            Expect(await ScalarLongAsync(path, oldIndexes) == 0,
                "Reopening a repaired older v12 database retained duplicate indexes.");
            await ExecuteAsync(path, """
                ANALYZE;
                DROP INDEX ix_quota_admissions_known_scope;
                CREATE INDEX ix_quota_admissions_scope
                    ON quota_sample_admissions(account_scope_hash, admission_state);
                """);
            await OpenAsync();
            Expect(await ScalarLongAsync(path, """
                SELECT count(*) FROM sqlite_stat1 WHERE idx IN (
                    'ix_quota_admissions_known_series', 'ix_quota_admissions_known_scope')
                """) == 2,
                "Replacement indexes lost statistics on an already analyzed v12 database.");
            SqliteConnection.ClearAllPools();
            var after = await TelemetryRepository.PlanQuotaAdmissionReconciliationV12Async(path);
            Expect(before.PlanSha256 == after.PlanSha256 && before.SourceStateSha256 == after.SourceStateSha256,
                "Index replacement changed quota rows, admissions, resets or pending decisions.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task LegacyAndNakedWritesHaveExplicitAdmissionAsync()
    {
        var root = CreateRoot("tokenscope-v12-naked");
        var databasePath = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var observedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
            await InsertRawQuotaAsync(databasePath, "naked-v12", observedAt, 30);
            Expect(
                await ScalarTextAsync(
                    databasePath,
                    "SELECT admission_state || ':' || reason_code FROM quota_sample_admissions WHERE event_key = 'naked-v12';")
                    == "pending:account_scope_unavailable",
                "A naked post-v12 row was not pending fail-closed.");

            await repository.InsertQuotaSampleAsync(
                "legacy-api-v12",
                "codex",
                null,
                observedAt.AddSeconds(1),
                Quota(31, observedAt.AddHours(5), observedAt.AddSeconds(1)));
            Expect(
                await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(*) FROM quota_samples WHERE event_key = 'legacy-api-v12';") == 1
                && await ScalarTextAsync(
                    databasePath,
                    "SELECT admission_state || ':' || reason_code FROM quota_sample_admissions WHERE event_key = 'legacy-api-v12';") == "accepted:legacy_current_v12",
                "The legacy public write API stopped persisting explicitly admitted current evidence.");
            Expect((await repository.GetQuotaWindowsAsync()).Single().UsedPercent == 31,
                "The compatible public quota API disappeared from current quota.");
            Expect(
                await ScalarLongAsync(
                    databasePath,
                    "SELECT occurrences FROM metering_anomalies WHERE anomaly_code = 'quota.account_scope_unavailable';") == 1,
                "The legacy unscoped API did not aggregate a bounded anomaly.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task ObservationAndAnomalyContractsAreBoundedAsync()
    {
        var root = CreateRoot("tokenscope-v12-bounds");
        var databasePath = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var observation = Observation("observation-1");
            await repository.StoreCanonicalSourceObservationAsync(observation);
            await ExpectSqliteFailureAsync(
                () => repository.StoreCanonicalSourceObservationAsync(
                    observation with
                    {
                        ObservationId = new string('x', 129),
                        SourcePosition = "position-2"
                    }),
                "An oversized observation identity bypassed schema bounds.");
            var observationColumns = await ReadColumnNamesAsync(
                databasePath,
                "source_observations");
            var anomalyColumns = await ReadColumnNamesAsync(
                databasePath,
                "metering_anomalies");
            var forbidden = new[]
            {
                "source_path", "raw_path", "payload", "raw_payload",
                "raw_json", "prompt", "response"
            };
            Expect(
                forbidden.All(name =>
                    !observationColumns.Contains(name, StringComparer.OrdinalIgnoreCase)
                    && !anomalyColumns.Contains(name, StringComparer.OrdinalIgnoreCase)),
                "A v12 observation/anomaly table retained a raw path or content column.");

            var anomaly = new MeteringAnomalyV12(
                "quota.synthetic_drift",
                new string('c', 64),
                DateTimeOffset.Parse("2026-08-11T00:00:00Z"),
                new string('d', 64));
            await repository.RecordMeteringAnomalyV12Async(anomaly);
            await repository.RecordMeteringAnomalyV12Async(
                anomaly with { ObservedAt = anomaly.ObservedAt.AddMinutes(1) });
            Expect(
                await ScalarLongAsync(
                    databasePath,
                    "SELECT occurrences FROM metering_anomalies WHERE anomaly_code = 'quota.synthetic_drift';") == 2,
                "Repeated safe anomalies were not aggregated.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task SameMinuteIdentityAndAccountBreaksAreStableAsync()
    {
        var root = CreateRoot("tokenscope-v12-identity");
        var databasePath = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var scopeA = TelemetryRepository.CreateAccountReadEmailScopeV12(
                "chatgpt", "owner-a@example.test")!;
            var scopeB = TelemetryRepository.CreateAccountReadEmailScopeV12(
                "CHATGPT", "OWNER-B@example.test")!;
            Expect(
                TelemetryRepository.CreateAccountReadEmailScopeV12("chatgpt", null) is null,
                "A missing account/read email invented an account scope.");
            var composedScope =
                TelemetryRepository.CreateAccountReadEmailScopeV12(
                    "chatgpt",
                    "t\u00e9st@example.test")!;
            var decomposedScope =
                TelemetryRepository.CreateAccountReadEmailScopeV12(
                    "chatgpt",
                    "te\u0301st@example.test")!;
            Expect(
                composedScope.AccountScopeHash
                    == decomposedScope.AccountScopeHash,
                "NFC-equivalent account/read emails produced different scope hashes.");
            var at = DateTimeOffset.UtcNow.AddMinutes(-5);
            var first = Sample("same-minute", at, 10);
            var firstEnvelope = TelemetryRepository.CreateQuotaEnvelopeV12(first, scopeA);
            await ExpectArgumentFailureAsync(
                () => repository.StoreQuotaSamplesV12Async(
                    [firstEnvelope with { MaterialFingerprint = new string('f', 64) }]),
                "A forged valid-hex material fingerprint was accepted.");
            Expect(
                await ScalarLongAsync(databasePath, "SELECT COUNT(*) FROM quota_samples;") == 0,
                "A rejected forged fingerprint leaked raw quota evidence.");
            var firstResults = await repository.StoreQuotaSamplesV12Async(
                [firstEnvelope, firstEnvelope]);
            Expect(
                firstResults.Count == 2
                && firstResults[1].Duplicate
                && await ScalarLongAsync(databasePath, "SELECT COUNT(*) FROM quota_samples;") == 1,
                "An identical same-minute retry created a second raw row.");

            var changed = Sample("same-minute", at, 11);
            await repository.StoreQuotaSamplesV12Async(
                [TelemetryRepository.CreateQuotaEnvelopeV12(changed, scopeA)]);
            Expect(
                await ScalarLongAsync(databasePath, "SELECT COUNT(*) FROM quota_samples;") == 2
                && await ScalarLongAsync(databasePath, "SELECT COUNT(DISTINCT material_fingerprint) FROM quota_sample_admissions;") == 2,
                "A material same-minute change collided with the first raw sample.");

            await repository.StoreQuotaSamplesV12Async(
                [TelemetryRepository.CreateQuotaEnvelopeV12(
                    Sample("account-b", at.AddMinutes(1), 5),
                    scopeB)]);
            Expect(
                await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(DISTINCT series_key) FROM quota_sample_admissions WHERE admission_state = 'accepted';") == 2
                && await ScalarLongAsync(
                    databasePath,
                    "SELECT break_before FROM quota_sample_admissions WHERE event_key = 'account-b';") == 1,
                "An explicit account scope switch did not start a broken series.");

            await repository.StoreQuotaSamplesV12Async(
                [TelemetryRepository.CreateQuotaEnvelopeV12(
                    Sample("account-a-return-low", at.AddMinutes(2), 0),
                    scopeA)]);
            await repository.StoreQuotaSamplesV12Async(
                [TelemetryRepository.CreateQuotaEnvelopeV12(
                    Sample("account-a-return-followup", at.AddMinutes(3), 1),
                    scopeA)]);
            Expect(
                await ScalarTextAsync(
                    databasePath,
                    "SELECT admission_state || ':' || reason_code || ':' || break_before FROM quota_sample_admissions WHERE event_key = 'account-a-return-low';")
                    == "accepted:scoped_series_restart:1"
                && await AdmissionStateAsync(
                    databasePath,
                    "account-a-return-followup") == "accepted"
                && await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(DISTINCT series_key) FROM quota_sample_admissions WHERE admission_state = 'accepted';") == 3
                && await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(*) FROM confirmed_quota_resets;") == 0,
                "A-to-B-to-A reused the old A segment and inferred a cross-account reset.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task ResetAdmissionStateMachineIsFailClosedAsync()
    {
        await RunResetCaseAsync(
            "island",
            [80, 0, 80],
            async (repository, databasePath, eventKeys) =>
            {
                Expect(
                    await AdmissionStateAsync(databasePath, eventKeys[1]) == "rejected"
                    && await AdmissionStateAsync(databasePath, eventKeys[2]) == "accepted"
                    && await ScalarLongAsync(databasePath, "SELECT COUNT(*) FROM confirmed_quota_resets;") == 0,
                    "The 80-to-0-to-80 island was not rejected without a reset.");
                Expect(
                    (await repository.GetQuotaHistoryAsync(1)).Points
                        .All(static point => point.UsedPercent != 0)
                    && await ScalarLongAsync(
                        databasePath,
                        "SELECT COUNT(*) FROM admitted_quota_samples_v12;") == 2,
                    "A rejected quota island leaked into admitted history.");
            });

        await RunResetCaseAsync(
            "terminal",
            [80, 0],
            async (repository, databasePath, eventKeys) =>
            {
                Expect(await AdmissionStateAsync(databasePath, eventKeys[1]) == "pending",
                    "A terminal 80-to-0 candidate was accepted without confirmation.");
                Expect((await repository.GetQuotaWindowsAsync()).Single().UsedPercent == 80,
                    "A terminal pending drop leaked into current quota.");
                Expect((await repository.GetQuotaHistoryAsync(1)).Points.Count == 1,
                    "A terminal pending drop leaked into history.");
                Expect((await repository.GetQuotaRunwayObservationsAsync(
                    DateTimeOffset.UtcNow.AddHours(-1))).Count == 1,
                    "A terminal pending drop leaked into Runway.");
            });

        await RunResetCaseAsync(
            "confirmed",
            [80, 0, 1],
            async (repository, databasePath, eventKeys) =>
            {
                Expect(
                    await AdmissionStateAsync(databasePath, eventKeys[1]) == "accepted"
                    && await AdmissionStateAsync(databasePath, eventKeys[2]) == "accepted"
                    && await ScalarLongAsync(databasePath, "SELECT COUNT(*) FROM confirmed_quota_resets;") == 1,
                    "The 80-to-0-to-1 confirmation did not publish one reset.");
                Expect(
                    await ScalarLongAsync(
                        databasePath,
                        "SELECT COUNT(*) FROM admitted_quota_samples_v12;") == 3
                    && await ScalarLongAsync(
                        databasePath,
                        "SELECT COUNT(*) FROM confirmed_quota_resets WHERE detection_code = 'confirmed_low_watermark_v1';") == 1,
                    "The confirmed drop was not recorded with what proved it.");
                await ExpectSqliteFailureAsync(
                    () => ExecuteAsync(
                        databasePath,
                        $"UPDATE quota_sample_admissions SET reason_code = 'changed' WHERE event_key = '{eventKeys[0]}';"),
                    "A terminal quota admission was mutable.");
                await ExpectSqliteFailureAsync(
                    () => ExecuteAsync(
                        databasePath,
                        "DELETE FROM confirmed_quota_resets;"),
                    "A confirmed quota reset was mutable.");
            });

        await RunResetTargetChangeCaseAsync();
        await RunTargetRolloverWithoutResetCaseAsync(0, 1, 1);
        await RunTargetRolloverWithoutResetCaseAsync(1, 1, 1);
        await RunTargetRolloverWithoutResetCaseAsync(80, 5, 6);
        await RunTargetRolloverWithoutResetCaseAsync(11, 2, 3);
        await RunStrongDropWithoutResetCaseAsync(80, 5, 6);
        await RunStrongDropWithoutResetCaseAsync(40, 10, 11);
    }

    private static async Task RunResetTargetChangeCaseAsync()
    {
        var root = CreateRoot("tokenscope-v12-reset-target-change");
        var databasePath = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var scope = Scope();
            var at = DateTimeOffset.UtcNow.AddMinutes(-5);
            var oldResetTarget = at.AddHours(5);
            var newResetTarget = at.AddDays(1).AddHours(5);
            await repository.StoreQuotaSamplesV12Async(
                [
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample("target-anchor", at, 11, resetTarget: oldResetTarget),
                        scope),
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample(
                            "target-candidate",
                            at.AddSeconds(1),
                            0,
                            resetTarget: newResetTarget),
                        scope),
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample(
                            "target-confirmation",
                            at.AddSeconds(2),
                            1,
                            resetTarget: newResetTarget),
                        scope)
                ]);

            Expect(
                await AdmissionStateAsync(databasePath, "target-candidate")
                    == "accepted"
                && await AdmissionStateAsync(databasePath, "target-confirmation")
                    == "accepted"
                && await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(*) FROM confirmed_quota_resets;") == 1,
                "A low-watermark reset announced only by a changed reset target remained pending.");
            Expect(
                (await repository.GetQuotaWindowsAsync()).Single().UsedPercent == 1
                && (await repository.GetQuotaHistoryAsync(1)).Points
                    .Last().UsedPercent == 1
                && await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(*) FROM admitted_quota_samples_v12;") == 3,
                "A reset-target-only confirmation did not reach current quota and history.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task RunTargetRolloverWithoutResetCaseAsync(
        double anchorUsedPercent,
        double rolloverUsedPercent,
        double followupUsedPercent)
    {
        var root = CreateRoot(
            $"tokenscope-v12-target-rollover-{anchorUsedPercent:R}-{rolloverUsedPercent:R}-{followupUsedPercent:R}");
        var databasePath = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var scope = Scope();
            var at = DateTimeOffset.UtcNow.AddMinutes(-5);
            var oldResetTarget = at.AddHours(5);
            var newResetTarget = at.AddDays(1).AddHours(5);
            await repository.StoreQuotaSamplesV12Async(
                [
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample(
                            "rollover-anchor",
                            at,
                            anchorUsedPercent,
                            resetTarget: oldResetTarget),
                        scope),
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample(
                            "rollover-candidate",
                            at.AddSeconds(1),
                            rolloverUsedPercent,
                            resetTarget: newResetTarget),
                        scope),
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample(
                            "rollover-followup",
                            at.AddSeconds(2),
                            followupUsedPercent,
                            resetTarget: newResetTarget),
                        scope)
                ]);

            Expect(
                await AdmissionStateAsync(databasePath, "rollover-candidate")
                    == "accepted"
                && await AdmissionStateAsync(databasePath, "rollover-followup")
                    == "accepted"
                && await ScalarTextAsync(
                    databasePath,
                    "SELECT reason_code FROM quota_sample_admissions "
                    + "WHERE event_key = 'rollover-followup';")
                    == "confirmed_quota_transition_followup"
                && await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(*) FROM confirmed_quota_resets;") == 0,
                "A confirmed reset-target rollover without strict low-watermark proof was misclassified as a reset or left pending.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task RunStrongDropWithoutResetCaseAsync(
        double anchorUsedPercent,
        double candidateUsedPercent,
        double followupUsedPercent)
    {
        var root = CreateRoot(
            $"tokenscope-v12-unclassified-drop-{anchorUsedPercent:R}-{candidateUsedPercent:R}-{followupUsedPercent:R}");
        var databasePath = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var scope = Scope();
            var at = DateTimeOffset.UtcNow.AddMinutes(-5);
            var resetTarget = at.AddHours(5);
            await repository.StoreQuotaSamplesV12Async(
                [
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample(
                            "drop-anchor",
                            at,
                            anchorUsedPercent,
                            resetTarget: resetTarget),
                        scope),
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample(
                            "drop-candidate",
                            at.AddSeconds(1),
                            candidateUsedPercent,
                            resetTarget: resetTarget),
                        scope),
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample(
                            "drop-followup",
                            at.AddSeconds(2),
                            followupUsedPercent,
                            resetTarget: resetTarget),
                        scope)
                ]);

            Expect(
                await AdmissionStateAsync(databasePath, "drop-candidate")
                    == "accepted"
                && await AdmissionStateAsync(databasePath, "drop-followup")
                    == "accepted"
                && await ScalarTextAsync(
                    databasePath,
                    "SELECT reason_code FROM quota_sample_admissions "
                    + "WHERE event_key = 'drop-followup';")
                    == "confirmed_quota_transition_followup"
                && await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(*) FROM confirmed_quota_resets;") == 0,
                "A two-sample official drop without strict reset proof remained pending or wrote a reset sidecar.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task HistoryAndRunwayStayWithinAccountSegmentsAsync()
    {
        var root = CreateRoot("tokenscope-v12-history-segments");
        var databasePath = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var scopeA = TelemetryRepository.CreateAccountReadEmailScopeV12(
                "chatgpt",
                "history-a@example.test")!;
            var scopeB = TelemetryRepository.CreateAccountReadEmailScopeV12(
                "chatgpt",
                "history-b@example.test")!;
            var at = DateTimeOffset.UtcNow.AddMinutes(-30);
            var segmentReset = at.AddHours(5);
            await repository.StoreQuotaSamplesV12Async(
                [
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample(
                            "history-a-80",
                            at,
                            80,
                            resetTarget: segmentReset),
                        scopeA),
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample(
                            "history-b-40",
                            at.AddMinutes(1),
                            40,
                            resetTarget: segmentReset),
                        scopeB),
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample(
                            "history-a-return-0",
                            at.AddMinutes(2),
                            0,
                            resetTarget: segmentReset),
                        scopeA),
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample(
                            "history-a-return-1",
                            at.AddMinutes(3),
                            1,
                            resetTarget: segmentReset),
                        scopeA)
                ]);

            var history = await repository.GetQuotaHistoryAsync(1);
            var primary = history.Points
                .Where(static point => point.WindowName == "primary")
                .ToArray();
            var segments = primary
                .GroupBy(static point => point.SeriesKey)
                .ToArray();
            var returnedA = segments.Single(
                static segment => segment.Any(point => point.UsedPercent == 0));
            Expect(
                primary.Select(static point => point.UsedPercent)
                    .SequenceEqual([80d, 40d, 0d, 1d])
                && segments.Length == 3
                && primary.Single(static point => point.UsedPercent == 40)
                    .BreakBefore
                && returnedA.First().BreakBefore
                && returnedA.Select(static point => point.UsedPercent)
                    .SequenceEqual([0d, 1d])
                && history.ResetEvents.Count == 0,
                "Quota history curated across an A-to-B-to-A segment boundary.");

            var runway = await repository.GetQuotaRunwayObservationsAsync(
                at.AddMinutes(-1));
            Expect(
                runway.Select(static point => point.UsedPercent)
                    .SequenceEqual([0d, 1d]),
                "Runway mixed a prior account segment into the returned A segment.");

            var downsampleStart = DateTimeOffset.UtcNow.AddMinutes(-1_700);
            var downsampleWrites = new List<QuotaSampleEnvelopeV12>(1_503)
            {
                TelemetryRepository.CreateQuotaEnvelopeV12(
                    Sample(
                        "downsample-a-anchor",
                        downsampleStart,
                        50,
                        "downsample"),
                    scopeA)
            };
            for (var index = 0; index < 1_502; index++)
            {
                downsampleWrites.Add(
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample(
                            $"downsample-b-{index:D4}",
                            downsampleStart.AddMinutes(index + 1),
                            40,
                            "downsample"),
                        scopeB));
            }

            await repository.StoreQuotaSamplesV12Async(downsampleWrites);
            var downsampled = (await repository.GetQuotaHistoryAsync(2)).Points
                .Where(static point => point.WindowName == "downsample")
                .ToArray();
            var breakPoint = downsampled.Single(
                static point => point.BreakBefore);
            var brokenSegment = downsampled
                .Where(point => point.SeriesKey == breakPoint.SeriesKey)
                .ToArray();
            Expect(
                downsampled.Length
                    == TelemetryRepository.MaximumQuotaHistoryPointsPerWindow + 1
                && brokenSegment.Length
                    == TelemetryRepository.MaximumQuotaHistoryPointsPerWindow
                && brokenSegment[0].BreakBefore
                && brokenSegment[0].ObservedAt == breakPoint.ObservedAt,
                "Segment downsampling discarded its BreakBefore anchor.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task StalePendingCannotCrossNewerAcceptedAnchorAsync()
    {
        var root = CreateRoot("tokenscope-v12-stale-pending");
        var databasePath = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var scope = Scope();
            var at = DateTimeOffset.UtcNow.AddMinutes(-5);
            await repository.StoreQuotaSamplesV12Async(
                [Envelope("stale-anchor", at, 80, scope)]);
            var seriesKey = await ScalarTextAsync(
                databasePath,
                "SELECT series_key FROM quota_sample_admissions WHERE event_key = 'stale-anchor';");

            await InsertScopedPendingFixtureAsync(
                databasePath,
                Sample("stale-orphan", at.AddSeconds(1), 0),
                scope,
                seriesKey);
            await InsertScopedPendingFixtureAsync(
                databasePath,
                Sample("newer-anchor", at.AddSeconds(2), 50),
                scope,
                seriesKey);
            await ExecuteAsync(
                databasePath,
                $"""
                UPDATE quota_sample_admissions
                SET admission_state = 'accepted',
                    reason_code = 'fixture_new_anchor',
                    decided_at = '{at.AddSeconds(2).UtcDateTime:O}'
                WHERE event_key = 'newer-anchor';
                """);

            await repository.StoreQuotaSamplesV12Async(
                [Envelope("after-newer-anchor", at.AddSeconds(3), 51, scope)]);

            Expect(
                await AdmissionStateAsync(databasePath, "stale-orphan") == "pending"
                && await AdmissionStateAsync(databasePath, "after-newer-anchor") == "accepted",
                "An orphaned pending admission crossed a newer accepted anchor and blocked live quota.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task QuotaReconciliationRejectsActiveWalAsync()
    {
        var root = CreateRoot("tokenscope-v12-reconcile-wal");
        var databasePath = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            await using var writer = Open(databasePath);
            await writer.OpenAsync();
            await using var command = writer.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA wal_autocheckpoint=0;
                CREATE TABLE wal_fixture (value INTEGER NOT NULL);
                INSERT INTO wal_fixture VALUES (1);
                """;
            await command.ExecuteNonQueryAsync();
            Expect(new FileInfo(databasePath + "-wal").Length > 0,
                "The reconciliation fixture did not contain a live WAL.");

            foreach (var reconcile in new Func<Task>[]
            {
                () => TelemetryRepository.PlanQuotaAdmissionReconciliationV12Async(databasePath),
                () => TelemetryRepository.ApplyQuotaAdmissionReconciliationV12Async(
                    databasePath, new string('0', 64))
            })
            {
                try
                {
                    await reconcile();
                }
                catch (InvalidOperationException exception) when (
                    exception.Message.Contains("without an active WAL.", StringComparison.Ordinal))
                {
                    continue;
                }

                throw new InvalidOperationException("Quota reconciliation accepted a non-empty WAL.");
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task QuotaReconciliationIsBoundAndIdempotentAsync()
    {
        var root = CreateRoot("tokenscope-v12-quota-reconcile");
        var databasePath = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var scope = Scope();
            var at = DateTimeOffset.UtcNow.AddHours(-2);

            await repository.StoreQuotaSamplesV12Async(
                [
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample("existing-anchor", at, 80, "existing-reset"),
                        scope),
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample("existing-candidate", at.AddSeconds(1), 0, "existing-reset"),
                        scope),
                    TelemetryRepository.CreateQuotaEnvelopeV12(
                        Sample("existing-confirmation", at.AddSeconds(2), 1, "existing-reset"),
                        scope)
                ]);

            var oldTarget = at.AddHours(5);
            var orphanTarget = at.AddDays(1).AddHours(5);
            var confirmedTarget = orphanTarget.AddMinutes(10);
            var anchor = Sample(
                "reconcile-anchor",
                at.AddMinutes(1),
                11,
                resetTarget: oldTarget);
            await repository.StoreQuotaSamplesV12Async(
                [TelemetryRepository.CreateQuotaEnvelopeV12(anchor, scope)]);
            var seriesKey = await ScalarTextAsync(
                databasePath,
                "SELECT series_key FROM quota_sample_admissions "
                + "WHERE event_key = 'reconcile-anchor';");
            var orphan = Sample(
                "reconcile-orphan",
                at.AddMinutes(2),
                0,
                resetTarget: orphanTarget);
            var candidate = Sample(
                "reconcile-candidate",
                at.AddMinutes(3),
                0,
                resetTarget: confirmedTarget);
            var confirmation = Sample(
                "reconcile-confirmation",
                at.AddMinutes(4),
                1,
                resetTarget: confirmedTarget);
            var progression = Sample(
                "reconcile-progression",
                at.AddMinutes(5),
                2,
                resetTarget: confirmedTarget);
            foreach (var sample in new[]
                     {
                         orphan,
                         candidate,
                         confirmation,
                         progression
                     })
            {
                await InsertScopedPendingFixtureAsync(
                    databasePath,
                    sample,
                    scope,
                    seriesKey);
            }

            var rolloverAnchor = Sample(
                "reconcile-rollover-anchor",
                at.AddMinutes(6),
                0,
                "reconcile-rollover",
                oldTarget);
            await repository.StoreQuotaSamplesV12Async(
                [TelemetryRepository.CreateQuotaEnvelopeV12(
                    rolloverAnchor,
                    scope)]);
            var rolloverSeriesKey = await ScalarTextAsync(
                databasePath,
                "SELECT series_key FROM quota_sample_admissions "
                + "WHERE event_key = 'reconcile-rollover-anchor';");
            var rolloverCandidate = Sample(
                "reconcile-rollover-candidate",
                at.AddMinutes(7),
                1,
                "reconcile-rollover",
                orphanTarget);
            var rolloverFollowup = Sample(
                "reconcile-rollover-followup",
                at.AddMinutes(8),
                1,
                "reconcile-rollover",
                orphanTarget);
            await InsertScopedPendingFixtureAsync(
                databasePath,
                rolloverCandidate,
                scope,
                rolloverSeriesKey);
            await InsertScopedPendingFixtureAsync(
                databasePath,
                rolloverFollowup,
                scope,
                rolloverSeriesKey);

            SqliteConnection.ClearAllPools();
            var rawCountBefore = await ScalarLongAsync(
                databasePath,
                "SELECT COUNT(*) FROM quota_samples;");
            SqliteConnection.ClearAllPools();
            var filesBeforePlan = SnapshotQuotaReconciliationFiles(databasePath);
            var plan = await TelemetryRepository
                .PlanQuotaAdmissionReconciliationV12Async(databasePath);
            SqliteConnection.ClearAllPools();
            var filesAfterPlan = SnapshotQuotaReconciliationFiles(databasePath);
            Expect(
                filesBeforePlan == filesAfterPlan
                && plan.ReadOnly
                && plan.ActionCount == 5
                && plan.AcceptedActionCount == 5
                && plan.RejectedActionCount == 0
                && plan.Resets.Count == 1
                && plan.Holds.Count == 1
                && plan.Holds[0].EventKey == orphan.EventKey,
                "Quota reconciliation planning wrote the copy or did not preserve "
                + "the fail-closed HOLD: "
                + $"files_equal={filesBeforePlan == filesAfterPlan}, "
                + $"actions={plan.ActionCount}, accepted={plan.AcceptedActionCount}, "
                + $"rejected={plan.RejectedActionCount}, resets={plan.Resets.Count}, "
                + $"holds={plan.Holds.Count}, "
                + $"hold_key={plan.Holds.FirstOrDefault()?.EventKey}, "
                + $"before={filesBeforePlan}, after={filesAfterPlan}.");

            var mismatchBlocked = false;
            try
            {
                await TelemetryRepository
                    .ApplyQuotaAdmissionReconciliationV12Async(
                        databasePath,
                        new string('f', 64));
            }
            catch (InvalidOperationException)
            {
                mismatchBlocked = true;
            }

            SqliteConnection.ClearAllPools();
            Expect(
                mismatchBlocked
                && SnapshotQuotaReconciliationFiles(databasePath)
                    == filesAfterPlan,
                "A mismatched quota reconciliation plan hash wrote the copy.");

            var applied = await TelemetryRepository
                .ApplyQuotaAdmissionReconciliationV12Async(
                    databasePath,
                    plan.PlanSha256);
            Expect(
                applied.Status == "applied"
                && applied.AppliedActionCount == 5
                && applied.InsertedResetCount == 1
                && applied.HoldCount == 1
                && applied.TotalChanges == 6
                && !applied.ReadOnlyNoOp
                && applied.RawQuotaSha256 == plan.RawQuotaSha256
                && applied.PreservedTerminalSha256
                    == plan.ExistingTerminalSha256
                && applied.PreservedResetSha256
                    == plan.ExistingResetSha256,
                "Quota reconciliation did not preserve its bound raw/terminal/reset contract.");
            Expect(
                await AdmissionStateAsync(databasePath, orphan.EventKey) == "pending"
                && await AdmissionStateAsync(databasePath, candidate.EventKey) == "accepted"
                && await AdmissionStateAsync(databasePath, confirmation.EventKey) == "accepted"
                && await AdmissionStateAsync(databasePath, progression.EventKey) == "accepted"
                && await AdmissionStateAsync(
                    databasePath,
                    rolloverCandidate.EventKey) == "accepted"
                && await AdmissionStateAsync(
                    databasePath,
                    rolloverFollowup.EventKey) == "accepted"
                && await AdmissionStateAsync(databasePath, "existing-anchor") == "accepted"
                && await AdmissionStateAsync(databasePath, "existing-candidate") == "accepted"
                && await AdmissionStateAsync(databasePath, "existing-confirmation") == "accepted"
                && await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(*) FROM quota_samples;") == rawCountBefore
                && await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(*) FROM confirmed_quota_resets;") == 2,
                "Quota reconciliation changed raw/old terminal evidence or failed the provable chain.");

            var convergedPlan = await TelemetryRepository
                .PlanQuotaAdmissionReconciliationV12Async(databasePath);
            Expect(
                convergedPlan.ActionCount == 0
                && convergedPlan.Resets.Count == 0
                && convergedPlan.Holds.Count == 1,
                "The first reconciliation pass did not converge to one held orphan.");
            SqliteConnection.ClearAllPools();
            var filesBeforeSecondRun = SnapshotQuotaReconciliationFiles(databasePath);
            var second = await TelemetryRepository
                .ApplyQuotaAdmissionReconciliationV12Async(
                    databasePath,
                    convergedPlan.PlanSha256);
            SqliteConnection.ClearAllPools();
            var filesAfterSecondRun = SnapshotQuotaReconciliationFiles(databasePath);
            Expect(
                second.Status == "already_converged"
                && second.AppliedActionCount == 0
                && second.InsertedResetCount == 0
                && second.TotalChanges == 0
                && second.ReadOnlyNoOp
                && filesBeforeSecondRun == filesAfterSecondRun,
                "The second quota reconciliation pass was not physically zero-write.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static string SnapshotQuotaReconciliationFiles(string databasePath)
    {
        return string.Join(
            "|",
            new[] { databasePath, databasePath + "-wal", databasePath + "-shm" }
                .Select(
                    static path =>
                    {
                        if (!File.Exists(path))
                        {
                            return Path.GetFileName(path) + ":missing";
                        }

                        var info = new FileInfo(path);
                        var sha = Convert.ToHexString(
                            System.Security.Cryptography.SHA256.HashData(
                                File.ReadAllBytes(path)));
                        return string.Join(
                            ":",
                            Path.GetFileName(path),
                            info.Length,
                            info.LastWriteTimeUtc.Ticks,
                            sha);
                    }));
    }

    private static async Task ConcurrentConfirmationCreatesOneResetAsync()
    {
        var root = CreateRoot("tokenscope-v12-concurrent-reset");
        var databasePath = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var scope = Scope();
            var at = DateTimeOffset.UtcNow.AddMinutes(-5);
            await repository.StoreQuotaSamplesV12Async(
                [Envelope("anchor", at, 80, scope)]);
            await repository.StoreQuotaSamplesV12Async(
                [Envelope("candidate", at.AddSeconds(1), 0, scope)]);
            await Task.WhenAll(
                repository.StoreQuotaSamplesV12Async(
                    [Envelope("confirmation-a", at.AddSeconds(2), 1, scope)]),
                repository.StoreQuotaSamplesV12Async(
                    [Envelope("confirmation-b", at.AddSeconds(3), 1, scope)]));
            Expect(
                await ScalarLongAsync(databasePath, "SELECT COUNT(*) FROM confirmed_quota_resets;") == 1
                && await AdmissionStateAsync(databasePath, "candidate") == "accepted",
                "Concurrent confirmations created duplicate resets or lost the candidate.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task V12BatchesRollbackAtomicallyAsync()
    {
        var root = CreateRoot("tokenscope-v12-batch");
        var databasePath = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var scope = Scope();
            var at = DateTimeOffset.UtcNow.AddMinutes(-5);
            await repository.StoreQuotaSamplesV12Async(
                [Envelope("batch-anchor", at, 80, scope)]);
            await ExecuteAsync(
                databasePath,
                """
                CREATE TRIGGER fail_confirmed_reset
                BEFORE INSERT ON confirmed_quota_resets
                BEGIN
                    SELECT RAISE(ABORT, 'injected_reset_failure');
                END;
                """);
            await ExpectSqliteFailureAsync(
                () => repository.StoreQuotaSamplesV12Async(
                    [
                        Envelope("batch-candidate", at.AddSeconds(1), 0, scope),
                        Envelope("batch-confirmation", at.AddSeconds(2), 1, scope)
                    ]),
                "A reset-sidecar failure did not fail the whole quota batch.");
            Expect(
                await ScalarLongAsync(databasePath, "SELECT COUNT(*) FROM quota_samples;") == 1
                && await ScalarLongAsync(databasePath, "SELECT COUNT(*) FROM confirmed_quota_resets;") == 0,
                "A failed quota batch leaked raw rows or reset sidecars.");

            await ExecuteAsync(
                databasePath,
                """
                DROP TRIGGER fail_confirmed_reset;
                CREATE TRIGGER fail_v12_marker
                BEFORE INSERT ON source_continuity_markers
                BEGIN
                    SELECT RAISE(ABORT, 'injected_marker_failure');
                END;
                """);
            var sourcePath = Path.Combine(root, "collector.jsonl");
            var checkpoint = new CollectorCheckpoint(
                sourcePath, 10, 10, at, null, at);
            var marker = new SourceContinuityMarker(
                "collector", sourcePath, 10, "fingerprint", at);
            var anomaly = new MeteringAnomalyV12(
                "quota.batch_probe",
                new string('e', 64),
                at);
            await ExpectSqliteFailureAsync(
                () => repository.CommitCollectorBatchAsync(
                    Array.Empty<TokenSample>(),
                    Array.Empty<QuotaSampleWrite>(),
                    Array.Empty<ToolObservation>(),
                    Array.Empty<MessageObservation>(),
                    [Observation("batch-observation")],
                    [anomaly],
                    session: null,
                    expectedCheckpoint: null,
                    expectedMarker: null,
                    checkpoint,
                    marker),
                "A collector marker failure did not fail observation/anomaly plumbing.");
            Expect(
                await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(*) FROM source_observations WHERE observation_id = 'batch-observation';") == 0
                && await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(*) FROM metering_anomalies WHERE anomaly_code = 'quota.batch_probe';") == 0,
                "A failed collector batch leaked source observations or anomalies.");
            await ExecuteAsync(databasePath, "DROP TRIGGER fail_v12_marker;");
            await repository.CommitCollectorBatchAsync(
                Array.Empty<TokenSample>(),
                Array.Empty<QuotaSampleWrite>(),
                Array.Empty<ToolObservation>(),
                Array.Empty<MessageObservation>(),
                [Observation("batch-observation")],
                [anomaly],
                session: null,
                expectedCheckpoint: null,
                expectedMarker: null,
                checkpoint,
                marker);
            Expect(
                await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(*) FROM source_observations WHERE observation_id = 'batch-observation';") == 1
                && await ScalarLongAsync(
                    databasePath,
                    "SELECT COUNT(*) FROM metering_anomalies WHERE anomaly_code = 'quota.batch_probe';") == 1,
                "The transaction-aware observation/anomaly batch did not publish.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task RunResetCaseAsync(
        string name,
        IReadOnlyList<double> values,
        Func<TelemetryRepository, string, IReadOnlyList<string>, Task> verify)
    {
        var root = CreateRoot("tokenscope-v12-reset-" + name);
        var databasePath = Path.Combine(root, "spec.db");
        try
        {
            var repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var scope = Scope();
            var at = DateTimeOffset.UtcNow.AddMinutes(-5);
            var eventKeys = values
                .Select((_, index) => name + "-" + index)
                .ToArray();
            for (var index = 0; index < values.Count; index++)
            {
                await repository.StoreQuotaSamplesV12Async(
                    [Envelope(
                        eventKeys[index],
                        at.AddSeconds(index),
                        values[index],
                        scope)]);
            }

            await verify(repository, databasePath, eventKeys);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static QuotaAccountScopeV12 Scope() =>
        TelemetryRepository.CreateAccountReadEmailScopeV12(
            "chatgpt", "owner@example.test")!;

    private static QuotaSampleEnvelopeV12 Envelope(
        string eventKey,
        DateTimeOffset observedAt,
        double usedPercent,
        QuotaAccountScopeV12 scope) =>
        TelemetryRepository.CreateQuotaEnvelopeV12(
            Sample(eventKey, observedAt, usedPercent),
            scope);

    private static QuotaSampleWrite Sample(
        string eventKey,
        DateTimeOffset observedAt,
        double usedPercent,
        string windowName = "primary",
        DateTimeOffset? resetTarget = null) =>
        new(
            eventKey,
            "codex",
            null,
            observedAt,
            Quota(
                usedPercent,
                resetTarget ?? observedAt.AddHours(5),
                observedAt,
                windowName));

    private static QuotaWindow Quota(
        double usedPercent,
        DateTimeOffset resetsAt,
        DateTimeOffset fetchedAt,
        string windowName = "primary") =>
        new(
            windowName,
            usedPercent,
            300,
            resetsAt,
            "pro",
            ProvenanceGrade.OfficialLive)
        {
            Source = QuotaSources.CodexAppServerV2,
            FetchedAt = fetchedAt
        };

    private static CanonicalSourceObservation Observation(string id) =>
        new(
            CanonicalMeteringContract.ShadowQualityEpoch,
            id,
            "source-instance-1",
            "codex_jsonl",
            new string('a', 64),
            0,
            "position-1",
            DateTimeOffset.Parse("2026-08-11T00:00:00Z"),
            DateTimeOffset.Parse("2026-08-11T00:00:00Z"),
            "codex-jsonl-v1",
            "tokenscope-parser-v1",
            new string('b', 64),
            SourceRepresentationKind.DetailedTokenEvent,
            "collection-1",
            SourceObservationParseStatus.Parsed);

    private static async Task DowngradeV12FixtureAsync(
        string databasePath,
        int version)
    {
        SqliteConnection.ClearAllPools();
        await ExecuteAsync(
            databasePath,
            $"""
            DROP VIEW admitted_quota_samples_v12;
            DROP TRIGGER quota_samples_v12_pending_ai;
            DROP TRIGGER quota_admissions_terminal_bu;
            DROP TRIGGER quota_admissions_terminal_bd;
            DROP TRIGGER confirmed_quota_resets_immutable_bu;
            DROP TRIGGER confirmed_quota_resets_immutable_bd;
            DROP TRIGGER source_observations_v12_bounds_bi;
            DROP TRIGGER metering_anomalies_monotonic_bu;
            DROP TABLE confirmed_quota_resets;
            DROP TABLE quota_sample_admissions;
            DROP TABLE metering_anomalies;
            PRAGMA user_version = {version};
            """);
    }

    private static async Task InsertRawQuotaAsync(
        string databasePath,
        string eventKey,
        DateTimeOffset observedAt,
        double usedPercent)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO quota_samples (
                event_key, provider, session_id, observed_at, window_name,
                used_percent, window_minutes, resets_at, plan_type, provenance,
                source, fetched_at, quality_epoch
            ) VALUES (
                $event_key, 'codex', NULL, $observed_at, 'primary',
                $used_percent, 300, $resets_at, 'pro', 'OfficialLive',
                'codex_app_server_v2', $observed_at, 1
            );
            """;
        command.Parameters.AddWithValue("$event_key", eventKey);
        command.Parameters.AddWithValue("$observed_at", observedAt.UtcDateTime.ToString("O"));
        command.Parameters.AddWithValue("$used_percent", usedPercent);
        command.Parameters.AddWithValue("$resets_at", observedAt.AddHours(5).UtcDateTime.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertScopedPendingFixtureAsync(
        string databasePath,
        QuotaSampleWrite sample,
        QuotaAccountScopeV12 scope,
        string seriesKey)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO quota_samples (
                    event_key, provider, session_id, observed_at, window_name,
                    used_percent, window_minutes, resets_at, plan_type,
                    provenance, source, fetched_at, quality_epoch
                ) VALUES (
                    $event_key, $provider, $session_id, $observed_at, $window_name,
                    $used_percent, $window_minutes, $resets_at, $plan_type,
                    $provenance, $source, $fetched_at, 1
                );
                """;
            insert.Parameters.AddWithValue("$event_key", sample.EventKey);
            insert.Parameters.AddWithValue("$provider", sample.Provider);
            insert.Parameters.AddWithValue(
                "$session_id",
                (object?)sample.SessionId ?? DBNull.Value);
            insert.Parameters.AddWithValue(
                "$observed_at",
                sample.Timestamp.UtcDateTime.ToString("O"));
            insert.Parameters.AddWithValue("$window_name", sample.Quota.WindowName);
            insert.Parameters.AddWithValue("$used_percent", sample.Quota.UsedPercent);
            insert.Parameters.AddWithValue(
                "$window_minutes",
                (object?)sample.Quota.WindowMinutes ?? DBNull.Value);
            insert.Parameters.AddWithValue(
                "$resets_at",
                (object?)sample.Quota.ResetsAt?.UtcDateTime.ToString("O")
                ?? DBNull.Value);
            insert.Parameters.AddWithValue(
                "$plan_type",
                (object?)sample.Quota.PlanType ?? DBNull.Value);
            insert.Parameters.AddWithValue(
                "$provenance",
                sample.Quota.Provenance.ToString());
            insert.Parameters.AddWithValue("$source", sample.Quota.Source);
            insert.Parameters.AddWithValue(
                "$fetched_at",
                (sample.Quota.FetchedAt ?? sample.Timestamp).UtcDateTime.ToString("O"));
            await insert.ExecuteNonQueryAsync();
        }

        await using (var admission = connection.CreateCommand())
        {
            admission.Transaction = transaction;
            admission.CommandText =
                """
                UPDATE quota_sample_admissions
                SET account_scope_hash = $account_scope_hash,
                    account_scope_source = $account_scope_source,
                    series_key = $series_key,
                    material_fingerprint = $material_fingerprint,
                    reason_code = 'awaiting_previous_candidate'
                WHERE event_key = $event_key
                  AND admission_state = 'pending';
                """;
            admission.Parameters.AddWithValue(
                "$account_scope_hash",
                scope.AccountScopeHash);
            admission.Parameters.AddWithValue(
                "$account_scope_source",
                scope.SourceCode);
            admission.Parameters.AddWithValue("$series_key", seriesKey);
            admission.Parameters.AddWithValue(
                "$material_fingerprint",
                TelemetryRepository.CreateQuotaMaterialFingerprintV12(sample));
            admission.Parameters.AddWithValue("$event_key", sample.EventKey);
            await admission.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    private static async Task<(long Count, long Sum)> ReadEpochOneTotalsAsync(
        string databasePath)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*), COALESCE(SUM(delta_total_tokens), 0) FROM token_samples WHERE quality_epoch = 1;";
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task<string> AdmissionStateAsync(
        string databasePath,
        string eventKey) =>
        await ScalarTextAsync(
            databasePath,
            $"SELECT admission_state FROM quota_sample_admissions WHERE event_key = '{eventKey}';");

    private static async Task<IReadOnlyList<string>> ReadColumnNamesAsync(
        string databasePath,
        string table)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(1));
        }

        return names;
    }

    private static async Task<long> ObjectCountAsync(
        string databasePath,
        string name)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE name = $name;";
        command.Parameters.AddWithValue("$name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<long> ScalarLongAsync(
        string databasePath,
        string sql)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<string> ScalarTextAsync(
        string databasePath,
        string sql)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? string.Empty;
    }

    private static async Task ExecuteAsync(string databasePath, string sql)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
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

    private static async Task ExpectArgumentFailureAsync(
        Func<Task> action,
        string message)
    {
        try
        {
            await action();
        }
        catch (ArgumentException)
        {
            return;
        }

        throw new InvalidOperationException(message);
    }

    private static SqliteConnection Open(string databasePath) =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true
        }.ToString());

    private static string CreateRoot(string prefix)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            prefix,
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
