using System.Diagnostics;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Storage;

internal static class DerivedAttributionReadModelSpecs
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-derived-attribution",
            Guid.NewGuid().ToString("N"));
        var repositoryRoot = Path.Combine(directory, "repository");
        var projectPath = Path.Combine(repositoryRoot, "src", "feature");
        var archiveDirectory = Path.Combine(directory, "archived_sessions");
        Directory.CreateDirectory(Path.Combine(repositoryRoot, ".git"));
        Directory.CreateDirectory(projectPath);
        Directory.CreateDirectory(archiveDirectory);
        var databasePath = Path.Combine(directory, "attribution.db");
        var runtimeMetrics = new RuntimeOperationMetrics();
        using var maintenanceCoordinator =
            new BackgroundMaintenanceCoordinator(runtimeMetrics);
        TelemetryRepository? repository = null;

        try
        {
            repository = new TelemetryRepository(
                databasePath,
                maintenanceCoordinator: maintenanceCoordinator);
            await repository.InitializeAsync();
            var observedAt = DateTimeOffset.Parse("2026-08-10T02:00:00Z");
            const string visibleId = "attribution-visible";
            const string archivedId = "attribution-archived";
            const string otherId = "attribution-other";
            const string aliasOnlyId = "attribution-alias-only";

            await AddSessionAsync(
                repository,
                visibleId,
                Path.Combine(directory, "visible.jsonl"),
                projectPath,
                observedAt,
                10,
                1);
            await AddSessionAsync(
                repository,
                archivedId,
                Path.Combine(archiveDirectory, "archived.jsonl"),
                projectPath,
                observedAt.AddMinutes(1),
                20,
                2);
            await AddSessionAsync(
                repository,
                otherId,
                Path.Combine(directory, "other.jsonl"),
                projectPath,
                observedAt.AddMinutes(2),
                30,
                3,
                sessionKind: "subagent",
                parentSessionId: visibleId);
            await AddSessionAsync(
                repository,
                aliasOnlyId,
                Path.Combine(directory, "alias-only.jsonl"),
                projectPath,
                observedAt.AddMinutes(3),
                40,
                4,
                inferThreadSource: false);
            await repository.SetSessionManualAliasAsync(
                "codex",
                aliasOnlyId,
                "Alias-only technical root");
            await repository.UpsertOfficialSessionTitlesAsync(
                [
                    new SessionTitleMetadata(
                        "codex",
                        visibleId,
                        "Visible task",
                        "codex_session_index",
                        observedAt,
                        1),
                    new SessionTitleMetadata(
                        "codex",
                        archivedId,
                        "Archived task",
                        "codex_session_index",
                        observedAt,
                        2)
                ],
                "codex_session_index");

            var page = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 1000,
                    Sort = "sessionId",
                    Direction = "asc",
                    VisibleTitledOnly = true
                });
            var status = await WaitForDerivedReadModelStatusAsync(
                repository,
                static candidate => candidate.IsReady,
                "The initial background attribution build did not converge.");
            Console.WriteLine(
                $"STATE status={status.Status} reason={status.Reason} "
                + $"source={status.Source} revision={status.SourceRevision}/"
                + status.BuiltRevision);

            Expect(
                status.IsReady
                && status.ContractVersion
                    == ProjectIdentityResolver.AttributionReadModelContractVersion
                && status.Reason == "deterministic_rebuild_verified"
                && status.Source == "canonical_sessions_titles_lifecycle"
                && status.Confidence == "high",
                "The persisted attribution gate did not publish its contract evidence.");
            Expect(
                status.RowCount == 4
                && status.VisibleCount == 1
                && status.ArchivedCount == 1
                && status.OtherCount == 2,
                "Visible, archived, and other sessions did not partition exactly.");
            Expect(
                page.Total == 1
                && page.Items.Single().SessionId == visibleId
                && page.Items.Single().Project?.RepositoryId is not null
                && page.Items.Single().Project?.WorktreeId is not null,
                "The derived catalog lost its visible row or Git identities.");
            Expect(
                page.ArchivedAndOther is
                {
                    ExactDeltaTokens: 90,
                    ArchivedExactDeltaTokens: 20,
                    OtherExactDeltaTokens: 70,
                    ArchivedConversationCount: 1,
                    OtherActivityCount: 2
                },
                "The hidden exact-token buckets were not conserved.");
            Expect(
                page.Items.Sum(static item => item.ExactDeltaTokens ?? 0)
                    + page.ArchivedAndOther!.ExactDeltaTokens
                    == 100,
                "Visible plus hidden exact usage did not conserve the canonical ledger.");

            var interactionPage = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 1000,
                    Sort = "sessionId",
                    Direction = "asc",
                    VisibleTitledOnly = true,
                    IncludeActivityAggregate = false
                });
            Expect(
                interactionPage.Total == page.Total
                && interactionPage.Items.Select(static item => item.SessionId)
                    .SequenceEqual(
                        page.Items.Select(static item => item.SessionId))
                && interactionPage.ArchivedAndOther is null,
                "A sort/paging read rescanned or changed the archived-and-other aggregate contract.");

            var derivedTechnicalPage = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 1000,
                    Sort = "sessionId",
                    Direction = "asc",
                    CatalogScope = "all",
                    TaskVisibility = "technical"
                });
            var derivedAliasOnly = derivedTechnicalPage.Items.Single(
                item => item.SessionId == aliasOnlyId);
            Expect(
                derivedAliasOnly.DisplayTitle == "Alias-only technical root"
                && derivedAliasOnly.TaskVisibility == "technical_unattributed",
                "A manual alias changed derived task membership instead of only its label.");
            var activityLocalDate = TimeZoneInfo.ConvertTime(
                    observedAt,
                    TimeZoneInfo.Local)
                .ToString("yyyy-MM-dd");
            var derivedActivity = await repository.GetSessionActivityDaysAsync(
                days: 366);
            AssertActivityMembership(
                derivedActivity,
                activityLocalDate,
                userTasks: 2,
                technicalTasks: 1,
                auxiliarySessions: 1,
                "derived");

            await using (var maintenanceBlocker =
                         await maintenanceCoordinator.AcquireAsync(
                             "derived_attribution.alias_contract"))
            {
                await repository.SetSessionManualAliasAsync(
                    "codex",
                    aliasOnlyId,
                    "Alias-only revised label");
                var legacyTechnicalPage =
                    await repository.GetSessionCatalogAsync(
                        new SessionCatalogQuery
                        {
                            Limit = 1000,
                            Sort = "sessionId",
                            Direction = "asc",
                            CatalogScope = "all",
                            TaskVisibility = "technical"
                        });
                var legacyAliasOnly = legacyTechnicalPage.Items.Single(
                    item => item.SessionId == aliasOnlyId);
                Expect(
                    legacyAliasOnly.DisplayTitle == "Alias-only revised label"
                    && legacyAliasOnly.TaskVisibility
                        == "technical_unattributed",
                    "A manual alias changed legacy task membership instead of only its label.");
                var legacyActivity = await repository.GetSessionActivityDaysAsync(
                    days: 366);
                AssertActivityMembership(
                    legacyActivity,
                    activityLocalDate,
                    userTasks: 2,
                    technicalTasks: 1,
                    auxiliarySessions: 1,
                    "legacy");
            }
            await WaitForDerivedReadModelStatusAsync(
                repository,
                static candidate => candidate.IsReady,
                "The alias-only attribution refresh did not converge.");
            var rebuiltActivity = await repository.GetSessionActivityDaysAsync(
                days: 366);
            AssertActivityMembership(
                rebuiltActivity,
                activityLocalDate,
                userTasks: 2,
                technicalTasks: 1,
                auxiliarySessions: 1,
                "rebuilt derived");

            var orphanUsage = new TokenUsage(7, 0, 0, 0, 0, 7);
            Expect(
                await repository.InsertTokenSampleAsync(
                    new TokenSample(
                        "attribution-orphan-raw",
                        "codex",
                        "attribution-unresolved-sample",
                        observedAt.AddMinutes(4),
                        orphanUsage,
                        orphanUsage,
                        IsBaseline: false,
                        Provenance: ProvenanceGrade.LocalExact)
                    {
                        LogicalEventKey = "attribution-orphan-logical",
                        TokenOrdinal = 5,
                        SemanticFingerprint = "attribution-orphan-fingerprint"
                    }),
                "The unresolved exact-token fixture was not inserted.");
            var unresolvedReport = await repository.GetUsageReportAsync(
                new UsageReportQuery(
                    observedAt.AddHours(-1),
                    observedAt.AddHours(1),
                    Period: "total"));
            Expect(
                unresolvedReport.Totals.TotalTokens == 107
                && unresolvedReport.Totals.SessionCount == 2
                && unresolvedReport.Totals.TechnicalTaskCount >= 2
                && unresolvedReport.Totals.ExactTokenAttribution is
                {
                    DirectExactTokens: 70,
                    FamilyExactTokens: 30,
                    InheritedExactTokens: 0,
                    UnresolvedExactTokens: 7,
                    InheritedIsProvenanceOnly: true
                }
                && unresolvedReport.Totals.ExactTokenAttribution
                    .ConservedExactTokens
                    == unresolvedReport.Totals.TotalTokens,
                "Exact token attribution was not fail-closed or conserved.");

            await VerifyV1ProjectionUpgradeAsync(
                repository,
                maintenanceCoordinator,
                databasePath,
                visibleId,
                activityLocalDate);

            Directory.Delete(Path.Combine(repositoryRoot, ".git"));
            await AgeDerivedReadModelAsync(databasePath);
            var refreshBoundary = DateTimeOffset.UtcNow;
            await using (var maintenanceBlocker =
                         await maintenanceCoordinator.AcquireAsync(
                             "derived_attribution.test_block"))
            {
                var staleReadWatch = Stopwatch.StartNew();
                var stalePage = await repository.GetSessionCatalogAsync(
                    new SessionCatalogQuery
                    {
                        Limit = 1000,
                        Sort = "sessionId",
                        Direction = "asc",
                        VisibleTitledOnly = true
                    });
                staleReadWatch.Stop();
                Expect(
                    staleReadWatch.Elapsed < TimeSpan.FromSeconds(2),
                    "An aged projection blocked the request on its rebuild.");
                Expect(
                    stalePage.Items.Single().Project is
                    {
                        RepositoryId: not null,
                        WorktreeId: not null
                    },
                    "The request did not serve the complete last-good projection.");
                await Task.Delay(50);
                var blockedStatus =
                    await repository.GetDerivedReadModelStatusAsync();
                Expect(
                    blockedStatus.IsReady && blockedStatus.IsStale,
                    "The derived refresh bypassed the shared maintenance lease.");
            }

            await WaitForDerivedReadModelStatusAsync(
                repository,
                status => status.IsReady
                    && status.RebuiltAt >= refreshBoundary,
                "The background filesystem refresh did not converge.");
            var refreshedPage = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 1000,
                    Sort = "sessionId",
                    Direction = "asc",
                    VisibleTitledOnly = true
                });
            Expect(
                refreshedPage.Items.Single().Project is
                {
                    RepositoryId: null,
                    WorktreeId: null
                },
                "The periodic filesystem refresh retained a removed Git identity.");

            await VerifyDirtyTriggerScopeAsync(
                repository,
                databasePath,
                visibleId,
                Path.Combine(directory, "history-trigger.jsonl"),
                observedAt);

            var canonicalBefore = await ReadCanonicalDigestAsync(databasePath);
            var firstProjection = await ReadProjectionDigestAsync(databasePath);
            await repository.RebuildDerivedReadModelsAsync();
            var secondProjection = await ReadProjectionDigestAsync(databasePath);
            var canonicalAfter = await ReadCanonicalDigestAsync(databasePath);
            Expect(
                firstProjection == secondProjection,
                "Two deterministic rebuilds produced different attribution content.");
            Expect(
                canonicalBefore == canonicalAfter,
                "Rebuilding the derived model changed canonical session or token rows.");

            await InjectRebuildFailureAsync(databasePath);
            var fallbackPage = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 1000,
                    Sort = "sessionId",
                    Direction = "asc",
                    CatalogScope = "all",
                    IncludeHistoricalGhosts = true
                });
            Expect(
                fallbackPage.Total == 4,
                "A failed consistency rebuild did not retain a complete last-good catalog.");
            var failed = await WaitForDerivedReadModelStatusAsync(
                repository,
                status => status.Status == "failed",
                "The failed background rebuild did not publish its status.");
            Expect(
                failed.Status == "failed"
                && failed.IsStale
                && failed.HasPublishedSnapshot
                && !failed.IsRefreshing
                && failed.Reason.StartsWith("rebuild_", StringComparison.Ordinal),
                "The failed rebuild was not explicit in the persisted gate.");
            await VerifyFailedRefreshBackoffAsync(repository, databasePath);
            await RemoveRebuildFailureAsync(databasePath);
            await repository.RebuildDerivedReadModelsAsync();

            await AddPerformanceSessionsAsync(
                repository,
                directory,
                projectPath,
                observedAt);
            await repository.RebuildDerivedReadModelsAsync();
            var performance = await CompareSyntheticReadPathsAsync(databasePath, 50);
            Console.WriteLine(
                $"PERF attribution rows={performance.Rows} iterations={performance.Iterations} "
                + $"derived_ms={performance.Derived.TotalMilliseconds:F2} "
                + $"legacy_resolve_ms={performance.Legacy.TotalMilliseconds:F2}");
            Expect(
                performance.DerivedChecksum == performance.LegacyChecksum,
                "The synthetic legacy and derived read paths resolved different projects.");

            await VerifyIncompleteProjectionFallsBackAndSingleFlightsAsync(
                directory,
                projectPath,
                observedAt);
            await VerifyBareRepositoryHasNoBackgroundSideEffectsAsync(observedAt);
        }
        finally
        {
            if (repository is not null)
            {
                await repository.StopDerivedReadModelRefreshAsync();
            }
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static void AssertActivityMembership(
        IReadOnlyList<SessionActivityDay> activity,
        string localDate,
        int userTasks,
        int technicalTasks,
        int auxiliarySessions,
        string route)
    {
        var day = activity.SingleOrDefault(candidate =>
            candidate.LocalDate == localDate);
        Expect(
            day is not null
            && day.SessionCount == userTasks
            && day.TechnicalTaskCount == technicalTasks
            && day.AuxiliarySessionCount == auxiliarySessions,
            $"The {route} activity read changed task membership or child accounting.");
    }

    private static async Task VerifyV1ProjectionUpgradeAsync(
        TelemetryRepository repository,
        BackgroundMaintenanceCoordinator maintenanceCoordinator,
        string databasePath,
        string visibleId,
        string activityLocalDate)
    {
        const string previousContract =
            "task-session-project-attribution/v1";
        await using (var connection = Open(databasePath))
        {
            await connection.OpenAsync();
            await using var downgrade = connection.CreateCommand();
            downgrade.CommandText =
                """
                UPDATE derived_read_model_state
                SET contract_version = $previous_contract,
                    status = 'ready',
                    reason = 'fixture_fresh_v1',
                    source = 'fixture',
                    confidence = 'high'
                WHERE model_name = 'task_session_project_attribution';

                UPDATE session_attribution_read_model
                SET contract_version = $previous_contract;
                """;
            downgrade.Parameters.AddWithValue(
                "$previous_contract",
                previousContract);
            await downgrade.ExecuteNonQueryAsync();
        }

        var downgraded = await repository.GetDerivedReadModelStatusAsync();
        Expect(
            downgraded.ContractVersion == previousContract
            && !downgraded.IsReady
            && !downgraded.HasPublishedSnapshot,
            "A fresh v1 projection was incorrectly accepted after the v2 upgrade.");

        await using (var maintenanceBlocker =
                     await maintenanceCoordinator.AcquireAsync(
                         "derived_attribution.v1_upgrade"))
        {
            var legacyPage = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 1000,
                    Sort = "sessionId",
                    Direction = "asc",
                    VisibleTitledOnly = true
                });
            Expect(
                legacyPage.Total == 1
                && legacyPage.Items.Single().SessionId == visibleId,
                "The rejected v1 projection did not fall back to the legacy catalog.");
            var legacyActivity = await repository.GetSessionActivityDaysAsync(
                days: 366);
            AssertActivityMembership(
                legacyActivity,
                activityLocalDate,
                userTasks: 2,
                technicalTasks: 1,
                auxiliarySessions: 1,
                "v1 legacy fallback");
        }

        var upgraded = await WaitForDerivedReadModelStatusAsync(
            repository,
            candidate => candidate.IsReady
                && candidate.ContractVersion
                    == ProjectIdentityResolver.AttributionReadModelContractVersion,
            "The rejected v1 projection did not rebuild as v2.");
        Expect(
            upgraded.RowCount == upgraded.VisibleCount
                + upgraded.ArchivedCount
                + upgraded.OtherCount,
            "The v2 upgrade did not republish a complete attribution partition.");

        await using var verification = Open(databasePath);
        await verification.OpenAsync();
        await using var verifyProjection = verification.CreateCommand();
        verifyProjection.CommandText =
            """
            SELECT
                COUNT(*),
                SUM(CASE
                    WHEN contract_version = $contract_version THEN 1
                    ELSE 0
                END)
            FROM session_attribution_read_model;
            """;
        verifyProjection.Parameters.AddWithValue(
            "$contract_version",
            ProjectIdentityResolver.AttributionReadModelContractVersion);
        await using var reader = await verifyProjection.ExecuteReaderAsync();
        Expect(
            await reader.ReadAsync()
            && reader.GetInt64(0) == reader.GetInt64(1),
            "The v2 rebuild retained a v1 attribution row.");
    }

    private static async Task AgeDerivedReadModelAsync(string databasePath)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE derived_read_model_state SET rebuilt_at = $rebuilt_at;";
        command.Parameters.AddWithValue(
            "$rebuilt_at",
            DateTimeOffset.UtcNow.AddMinutes(-10).UtcDateTime.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task VerifyBareRepositoryHasNoBackgroundSideEffectsAsync(
        DateTimeOffset observedAt)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-derived-bare",
            Guid.NewGuid().ToString("N"));
        var repositoryRoot = Path.Combine(root, "repository");
        var projectPath = Path.Combine(repositoryRoot, "src");
        var databasePath = Path.Combine(root, "bare.db");
        Directory.CreateDirectory(Path.Combine(repositoryRoot, ".git"));
        Directory.CreateDirectory(projectPath);
        TelemetryRepository? repository = null;
        try
        {
            repository = new TelemetryRepository(databasePath);
            await repository.InitializeAsync();
            await AddSessionAsync(
                repository,
                "bare-session",
                Path.Combine(root, "bare.jsonl"),
                projectPath,
                observedAt,
                3,
                910);
            await repository.UpsertOfficialSessionTitlesAsync(
                [
                    new SessionTitleMetadata(
                        "codex",
                        "bare-session",
                        "Bare repository session",
                        "codex_session_index",
                        observedAt,
                        1)
                ],
                "codex_session_index");
            await repository.RebuildDerivedReadModelsAsync();

            var fresh = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 10,
                    VisibleTitledOnly = true
                });
            Expect(
                fresh.Items.Single().Project is
                {
                    RepositoryId: not null,
                    WorktreeId: not null
                },
                "The bare repository fixture did not read its explicit rebuild.");

            Directory.Delete(Path.Combine(repositoryRoot, ".git"));
            ProjectIdentityResolver.InvalidateCache(projectPath);
            await AgeDerivedReadModelAsync(databasePath);
            var stale = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 10,
                    VisibleTitledOnly = true
                });
            var status = await repository.GetDerivedReadModelStatusAsync();
            var refreshTask = (Task?)typeof(TelemetryRepository)
                .GetField(
                    "_derivedReadModelRefreshTask",
                    System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic)
                ?.GetValue(repository);
            Expect(
                stale.Items.Single().Project is
                {
                    RepositoryId: null,
                    WorktreeId: null
                }
                && status.IsReady
                && status.IsStale
                && refreshTask is { IsCompleted: true },
                "A bare repository served stale attribution or started hidden background work.");
        }
        finally
        {
            if (repository is not null)
            {
                await repository.StopDerivedReadModelRefreshAsync();
                repository.ClearIdleConnectionPool();
            }
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task AddSessionAsync(
        TelemetryRepository repository,
        string sessionId,
        string sourcePath,
        string projectPath,
        DateTimeOffset observedAt,
        long exactDelta,
        int ordinal,
        string sessionKind = "root",
        string? parentSessionId = null,
        bool inferThreadSource = true)
    {
        var usage = new TokenUsage(exactDelta, 0, 0, 0, 0, exactDelta);
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = sessionId,
                SourcePath = sourcePath,
                ProjectPath = projectPath,
                ProjectName = "feature",
                Model = "gpt-derived",
                StartedAt = observedAt,
                LastEventAt = observedAt,
                TotalUsage = usage,
                LastUsage = usage,
                Coverage = "canonical_metadata",
                Provenance = ProvenanceGrade.LocalExact,
                SessionKind = sessionKind,
                ParentSessionId = parentSessionId,
                ThreadSource = inferThreadSource
                    ? sessionKind == "root" ? "user" : "subagent"
                    : null
            });
        Expect(
            await repository.InsertTokenSampleAsync(
                new TokenSample(
                    "attribution-raw-" + ordinal,
                    "codex",
                    sessionId,
                    observedAt,
                    usage,
                    usage,
                    IsBaseline: false,
                    Provenance: ProvenanceGrade.LocalExact)
                {
                    LogicalEventKey = "attribution-logical-" + ordinal,
                    TokenOrdinal = ordinal,
                    SemanticFingerprint = "attribution-fingerprint-" + ordinal
                }),
            "The exact attribution fixture was not inserted.");
    }

    private static async Task AddPerformanceSessionsAsync(
        TelemetryRepository repository,
        string directory,
        string projectPath,
        DateTimeOffset observedAt)
    {
        for (var index = 0; index < 250; index++)
        {
            await repository.UpsertSessionAsync(
                new SessionSnapshot
                {
                    Provider = "codex",
                    SessionId = $"attribution-perf-{index:D3}",
                    SourcePath = Path.Combine(directory, $"perf-{index:D3}.jsonl"),
                    ProjectPath = projectPath,
                    ProjectName = "feature",
                    Model = "gpt-derived",
                    StartedAt = observedAt.AddSeconds(index),
                    LastEventAt = observedAt.AddSeconds(index),
                    TotalUsage = TokenUsage.Empty,
                    LastUsage = TokenUsage.Empty,
                    Coverage = "canonical_metadata",
                    Provenance = ProvenanceGrade.LocalExact,
                    ThreadSource = "user"
                });
        }
    }

    private static async Task VerifyDirtyTriggerScopeAsync(
        TelemetryRepository repository,
        string databasePath,
        string sessionId,
        string historySourcePath,
        DateTimeOffset observedAt)
    {
        await using (var connection = Open(databasePath))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText =
                """
                INSERT INTO history_backfill_files (
                    source_path, byte_offset, file_length, last_write_at, state,
                    pending_reason, session_id, sequence_trusted, token_events,
                    exact_samples, parse_errors, skipped_oversized_lines,
                    updated_at, completed_at, quality_epoch,
                    replay_contract_version, next_token_ordinal)
                VALUES (
                    $source_path, 10, 100, $observed_at, 'pending', NULL,
                    $session_id, 1, 1, 1, 0, 0, $observed_at, NULL, 1, 2, 2);
                """;
            insert.Parameters.AddWithValue("$source_path", historySourcePath);
            insert.Parameters.AddWithValue("$session_id", sessionId);
            insert.Parameters.AddWithValue(
                "$observed_at",
                observedAt.UtcDateTime.ToString("O"));
            await insert.ExecuteNonQueryAsync();
        }

        await repository.RebuildDerivedReadModelsAsync();
        var ready = await repository.GetDerivedReadModelStatusAsync();
        Expect(ready.IsReady, "The trigger-scope fixture did not start ready.");

        await using (var connection = Open(databasePath))
        {
            await connection.OpenAsync();
            await using var irrelevant = connection.CreateCommand();
            irrelevant.CommandText =
                """
                UPDATE sessions
                SET total_tokens = total_tokens + 1,
                    last_event_at = $later
                WHERE provider = 'codex' AND session_id = $session_id;

                UPDATE history_backfill_files
                SET byte_offset = byte_offset + 1,
                    file_length = file_length + 1,
                    token_events = token_events + 1,
                    updated_at = $later
                WHERE quality_epoch = 1
                  AND replay_contract_version = 2
                  AND source_path = $source_path;
                """;
            irrelevant.Parameters.AddWithValue("$session_id", sessionId);
            irrelevant.Parameters.AddWithValue("$source_path", historySourcePath);
            irrelevant.Parameters.AddWithValue(
                "$later",
                observedAt.AddMinutes(5).UtcDateTime.ToString("O"));
            await irrelevant.ExecuteNonQueryAsync();
        }

        var afterProgress = await repository.GetDerivedReadModelStatusAsync();
        Expect(
            afterProgress.IsReady
            && afterProgress.SourceRevision == ready.SourceRevision
            && afterProgress.BuiltRevision == ready.BuiltRevision,
            "Token totals or backfill progress dirtied the attribution model.");

        await using (var connection = Open(databasePath))
        {
            await connection.OpenAsync();
            await using var relevant = connection.CreateCommand();
            relevant.CommandText =
                """
                UPDATE sessions
                SET project_name = project_name || '-renamed'
                WHERE provider = 'codex' AND session_id = $session_id;
                """;
            relevant.Parameters.AddWithValue("$session_id", sessionId);
            await relevant.ExecuteNonQueryAsync();
        }

        var afterIdentity = await repository.GetDerivedReadModelStatusAsync();
        Expect(
            afterIdentity.Status == "dirty"
            && afterIdentity.SourceRevision == ready.SourceRevision + 1
            && afterIdentity.BuiltRevision == ready.BuiltRevision,
            "A project identity change did not dirty the attribution model once.");
        await using (var blocker = Open(databasePath))
        {
            await blocker.OpenAsync();
            await using var writeLock = blocker.BeginTransaction(
                deferred: false);
            var page = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 100,
                    Sort = "sessionId",
                    Direction = "asc",
                    CatalogScope = "all",
                    IncludeHistoricalGhosts = true
                });
            Expect(
                page.Items.Single(item => item.SessionId == sessionId).ProjectName
                    == "feature-renamed",
                "A dirty same-count projection returned stale project identity.");
            await writeLock.RollbackAsync();
        }
        await WaitForDerivedReadModelStatusAsync(
            repository,
            status => status.IsReady
                && status.SourceRevision == ready.SourceRevision + 1,
            "The dirty identity projection did not converge in the background.");
    }

    private static async Task<DerivedReadModelStatus>
        WaitForDerivedReadModelStatusAsync(
            TelemetryRepository repository,
            Func<DerivedReadModelStatus, bool> predicate,
            string failureMessage)
    {
        var timeout = Stopwatch.StartNew();
        DerivedReadModelStatus? lastStatus = null;
        while (timeout.Elapsed < TimeSpan.FromSeconds(10))
        {
            lastStatus = await repository.GetDerivedReadModelStatusAsync();
            if (predicate(lastStatus))
            {
                return lastStatus;
            }

            await Task.Delay(25);
        }

        throw new InvalidOperationException(
            failureMessage
            + $" Last status was {lastStatus?.Status ?? "missing"} "
            + $"at revision {lastStatus?.SourceRevision}/"
            + $"{lastStatus?.BuiltRevision}.");
    }

    private static async Task
        VerifyIncompleteProjectionFallsBackAndSingleFlightsAsync(
            string directory,
        string projectPath,
        DateTimeOffset observedAt)
    {
        var databasePath = Path.Combine(directory, "singleflight.db");
        var runtimeMetrics = new RuntimeOperationMetrics();
        using var maintenanceCoordinator =
            new BackgroundMaintenanceCoordinator(runtimeMetrics);
        var repository = new TelemetryRepository(
            databasePath,
            maintenanceCoordinator: maintenanceCoordinator);
        await repository.InitializeAsync();
        await AddSessionAsync(
            repository,
            "singleflight-first",
            Path.Combine(directory, "singleflight-first.jsonl"),
            projectPath,
            observedAt,
            7,
            701);
        await repository.UpsertOfficialSessionTitlesAsync(
            [
                new SessionTitleMetadata(
                    "codex",
                    "singleflight-first",
                    "Singleflight first",
                    "codex_session_index",
                    observedAt,
                    1)
            ],
            "codex_session_index");
        await repository.GetSessionCatalogAsync(
            new SessionCatalogQuery
            {
                Limit = 100,
                VisibleTitledOnly = true
            });
        await WaitForDerivedReadModelStatusAsync(
            repository,
            static status => status.IsReady,
            "The single-flight fixture did not publish its initial projection.");

        await using (var connection = Open(databasePath))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE derived_rebuild_observations (
                    publish_count INTEGER NOT NULL
                );
                INSERT INTO derived_rebuild_observations VALUES (0);
                CREATE TRIGGER count_derived_rebuild_publish
                AFTER UPDATE OF status ON derived_read_model_state
                WHEN NEW.model_name = 'task_session_project_attribution'
                  AND NEW.status = 'ready'
                  AND (
                        OLD.status <> 'ready'
                        OR OLD.built_revision <> NEW.built_revision)
                BEGIN
                    UPDATE derived_rebuild_observations
                    SET publish_count = publish_count + 1;
                END;
                """;
            await command.ExecuteNonQueryAsync();
        }

        await AddSessionAsync(
            repository,
            "singleflight-second",
            Path.Combine(directory, "singleflight-second.jsonl"),
            projectPath,
            observedAt.AddMinutes(1),
            11,
            702);
        await repository.UpsertOfficialSessionTitlesAsync(
            [
                new SessionTitleMetadata(
                    "codex",
                    "singleflight-second",
                    "Singleflight second",
                    "codex_session_index",
                    observedAt.AddMinutes(1),
                    2)
            ],
            "codex_session_index");

        SessionCatalogPage firstPage;
        await using (var blocker = Open(databasePath))
        {
            await blocker.OpenAsync();
            await using var writeLock = blocker.BeginTransaction(
                deferred: false);
            using var canceledRequest = new CancellationTokenSource();
            firstPage = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 100,
                    Sort = "sessionId",
                    Direction = "asc",
                    VisibleTitledOnly = true
                },
                canceledRequest.Token);
            var activeRefresh = (Task?)typeof(TelemetryRepository)
                .GetField(
                    "_derivedReadModelRefreshTask",
                    System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.NonPublic)
                ?.GetValue(repository);
            Expect(
                activeRefresh is { IsCompleted: false },
                "The request did not leave a tracked shared refresh in flight.");
            canceledRequest.Cancel();
            await Task.Delay(50);
            Expect(
                activeRefresh is { IsCompleted: false, IsCanceled: false },
                "Canceling the request lifetime canceled the shared refresh.");
            await writeLock.RollbackAsync();
        }

        Expect(
            firstPage.Total == 2
            && firstPage.Items.Sum(item => item.ExactDeltaTokens ?? 0) == 18,
            "The legacy fallback hid a new session or exact tokens.");
        await WaitForDerivedReadModelStatusAsync(
            repository,
            static status => status.IsReady && status.RowCount == 2,
            "Canceling the request lifetime canceled the original shared refresh.");

        await repository.UpsertOfficialSessionTitlesAsync(
            [
                new SessionTitleMetadata(
                    "codex",
                    "singleflight-second",
                    "Singleflight second renamed",
                    "codex_session_index",
                    observedAt.AddMinutes(2),
                    3)
            ],
            "codex_session_index");
        SessionCatalogPage[] pages;
        await using (var blocker = Open(databasePath))
        {
            await blocker.OpenAsync();
            await using var writeLock = blocker.BeginTransaction(
                deferred: false);
            pages = await Task.WhenAll(
                Enumerable.Range(0, 20).Select(
                    _ => repository.GetSessionCatalogAsync(
                        new SessionCatalogQuery
                        {
                            Limit = 100,
                            Sort = "sessionId",
                            Direction = "asc",
                            VisibleTitledOnly = true
                        })));
            await writeLock.RollbackAsync();
        }

        Expect(
            pages.All(page => page.Total == 2
                && page.Items.Sum(item => item.ExactDeltaTokens ?? 0) == 18),
            "Concurrent fallback readers hid sessions or exact tokens.");
        await WaitForDerivedReadModelStatusAsync(
            repository,
            static status => status.IsReady && status.RowCount == 2,
            "The concurrent single-flight background rebuild did not converge.");

        await using var verifyConnection = Open(databasePath);
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText =
            "SELECT publish_count FROM derived_rebuild_observations;";
        Expect(
            Convert.ToInt64(await verify.ExecuteScalarAsync()) == 2,
            "Concurrent stale readers published more than one rebuild.");
        await repository.StopDerivedReadModelRefreshAsync();
    }

    private static async Task VerifyFailedRefreshBackoffAsync(
        TelemetryRepository repository,
        string databasePath)
    {
        var attemptsBefore = await ReadRefreshAttemptCountAsync(databasePath);
        Expect(
            attemptsBefore == 1,
            "The failed refresh fixture did not record exactly one attempt.");
        await Task.WhenAll(
            Enumerable.Range(0, 50).Select(
                _ => repository.GetSessionCatalogAsync(
                    new SessionCatalogQuery
                    {
                        Limit = 100,
                        VisibleTitledOnly = true
                    })));
        await Task.Delay(100);
        Expect(
            await ReadRefreshAttemptCountAsync(databasePath) == attemptsBefore,
            "Failed refreshes retried inside the bounded backoff window.");
    }

    private static async Task<long> ReadRefreshAttemptCountAsync(
        string databasePath)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT attempt_count FROM derived_refresh_attempts;";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<string> ReadCanonicalDigestAsync(string databasePath)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                (SELECT COUNT(*) FROM sessions) || ':' ||
                (SELECT COALESCE(SUM(total_tokens), 0) FROM sessions) || ':' ||
                (SELECT COUNT(*) FROM token_samples) || ':' ||
                (SELECT COALESCE(SUM(delta_total_tokens), 0) FROM token_samples);
            """;
        return Convert.ToString(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string> ReadProjectionDigestAsync(string databasePath)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT GROUP_CONCAT(
                provider || ':' || session_id || ':' || task_id || ':' ||
                attribution_reason || ':' || attribution_source || ':' ||
                attribution_confidence || ':' || session_visibility || ':' ||
                session_visibility_reason || ':' || source_scope || ':' ||
                activity_bucket || ':' || project_id || ':' ||
                COALESCE(repository_id, '') || ':' || COALESCE(worktree_id, ''),
                '|')
            FROM (
                SELECT *
                FROM session_attribution_read_model
                ORDER BY provider, session_id
            );
            """;
        return Convert.ToString(await command.ExecuteScalarAsync())!;
    }

    private static async Task InjectRebuildFailureAsync(string databasePath)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TRIGGER fail_attribution_rebuild
            BEFORE INSERT ON session_attribution_read_model
            BEGIN
                SELECT RAISE(ABORT, 'synthetic attribution rebuild failure');
            END;
            CREATE TABLE derived_refresh_attempts (
                attempt_count INTEGER NOT NULL
            );
            INSERT INTO derived_refresh_attempts VALUES (0);
            CREATE TRIGGER count_derived_refresh_attempt
            AFTER UPDATE OF status ON derived_read_model_state
            WHEN NEW.model_name = 'task_session_project_attribution'
              AND NEW.status = 'building'
            BEGIN
                UPDATE derived_refresh_attempts
                SET attempt_count = attempt_count + 1;
            END;
            UPDATE derived_read_model_state
            SET source_revision = source_revision + 1,
                status = 'dirty',
                reason = 'synthetic_failure_fixture',
                source = 'usage_specs',
                confidence = 'high'
            WHERE model_name = 'task_session_project_attribution';
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task RemoveRebuildFailureAsync(string databasePath)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DROP TRIGGER fail_attribution_rebuild;";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<PerformanceResult> CompareSyntheticReadPathsAsync(
        string databasePath,
        int iterations)
    {
        await using var connection = Open(databasePath);
        await connection.OpenAsync();
        var derivedWatch = Stopwatch.StartNew();
        long derivedChecksum = 0;
        var rows = 0;
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                SELECT project_id
                FROM session_attribution_read_model
                ORDER BY provider, session_id;
                """;
            await using var reader = await command.ExecuteReaderAsync();
            var currentRows = 0;
            while (await reader.ReadAsync())
            {
                derivedChecksum += reader.GetString(0).Length;
                currentRows++;
            }

            rows = currentRows;
        }
        derivedWatch.Stop();

        var legacyWatch = Stopwatch.StartNew();
        long legacyChecksum = 0;
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                SELECT project_path, project_name, session_id
                FROM sessions
                ORDER BY provider, session_id;
                """;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var identity = ProjectIdentityResolver.Resolve(
                    reader.IsDBNull(0) ? null : reader.GetString(0),
                    reader.GetString(2),
                    reader.IsDBNull(1) ? null : reader.GetString(1));
                legacyChecksum += identity.ProjectId.Length;
            }
        }
        legacyWatch.Stop();

        return new PerformanceResult(
            rows,
            iterations,
            derivedWatch.Elapsed,
            legacyWatch.Elapsed,
            derivedChecksum,
            legacyChecksum);
    }

    private static SqliteConnection Open(string databasePath) =>
        new(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                ForeignKeys = true
            }.ToString());

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed record PerformanceResult(
        int Rows,
        int Iterations,
        TimeSpan Derived,
        TimeSpan Legacy,
        long DerivedChecksum,
        long LegacyChecksum);
}
