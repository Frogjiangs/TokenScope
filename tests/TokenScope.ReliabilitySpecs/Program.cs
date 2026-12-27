using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.Contracts;
using TokenScope.Core.Diagnostics;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Hosting;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

var specs = new (string Name, Func<Task> Run)[]
{
    ("runtime operation metrics stay bounded and separate failures", RuntimeInfrastructureSpecs.RuntimeMetricsAreBoundedAsync),
    ("heavy background maintenance shares one lease", RuntimeInfrastructureSpecs.MaintenanceLeaseSerializesAsync),
    ("deleted source path diagnostics can be released by scope", RuntimeInfrastructureSpecs.SourcePathStatusesCanBeReleasedAsync),
    ("dashboard constructor validation cannot leak collector subscriptions", RuntimeInfrastructureSpecs.DashboardConstructorFailureDoesNotSubscribeAsync),
    ("fingerprint CLI rejects unsafe arguments and shares runtime infrastructure", HistoryFingerprintMaintenanceCliSpecs.StrictArgumentsLeaseAndSharedRuntimeAsync),
    ("status and doctor CLI are strictly read-only and fail closed", ReadOnlyStatusCliSpecs.StatusAndDoctorAreStrictlyReadOnlyAsync),
    ("status and doctor read a leftover WAL through a private copy without writing the source", ReadOnlyStatusWalSpecs.LeftoverWalIsReadWithoutWritingTheSourceAsync),
    ("stale and expired official quota is downgraded", StaleQuotaIsDowngradedAsync),
    ("today token boundary follows the local timezone", TodayBoundaryUsesLocalTimeAsync),
    ("native telemetry summary stays bounded and preserves native semantics", NativeTelemetrySummaryIsBoundedAsync),
    ("concurrent schema v3 metadata migration preserves continuity and quarantines unverifiable usage", SchemaV3MetadataMigrationQuarantinesUnverifiableAccountingAsync),
    ("schema v8 classifies superseded and legacy-unknown audit evidence without changing exact totals", SchemaV8AuditEvidenceClassificationIsIdempotentAsync),
    ("populated v0 accounting data is isolated by quality epoch", PopulatedV0AccountingDataIsIsolatedAsync),
    ("schema v5-to-v12 migration preserves logical data and second initialize is idempotent", SchemaV5ToV6MigrationSpecs.RunAsync),
    ("failed v0 migration rolls back schema and version", FailedV0MigrationRollsBackAsync),
    ("purge removes message rows, FTS hits, and updates storage stats", PurgeContentUpdatesStorageAsync),
    ("message search handles Chinese substrings and malformed syntax", SearchHandlesChineseAndMalformedInputAsync),
    ("legacy-epoch tools and messages stay hidden and same-key observations upgrade", ObservationEpochUpgradeIsIsolatedAsync),
    ("session titles are derived from the earliest nonempty user line", SessionTitlesAreDerivedSafelyAsync),
    ("Codex title index applies latest rename and survives partial, truncated, locked, and denied sources", CodexTitleIndexIsResilientAsync),
    ("Codex title index publishes valid rows around malformed input without restart loops", CodexTitleIndexSkipsMalformedRowsAsync),
    ("session-title runtime imports append and replacement without dashboard startup", SessionTitleMaintenanceRunsWithoutDashboardAsync),
    ("fork titles never inherit a parent user message", ForkTitlesDoNotInheritParentMessagesAsync),
    ("session titles are opt-in and disappear after content purge", SessionTitlesHonorDisableAndPurgeAsync),
    ("tray counts only active conversations and their context", TraySummaryUsesActiveWindowAsync),
    ("concurrent process sampling shares one observation", ConcurrentProcessSamplesCoalesceAsync),
    ("dashboard host disposes a canceled start and can retry", DashboardHostRetriesAfterCanceledStartAsync),
    ("dashboard host falls back atomically when its stable port is occupied", DashboardHostFallsBackWhenStablePortIsOccupiedAsync),
    ("dashboard host stops promptly with an active event stream", DashboardHostStopsWithActiveEventStreamAsync),
    ("dashboard host starts the title runtime it constructs", DashboardHostStartsOwnedTitleMaintenanceAsync),
    ("dashboard live overview cache holds one snapshot for five seconds", DashboardLiveOverviewCacheUsesFiveSecondWindowAsync),
    ("foreground refresh is authenticated, fresh, and preserves ordinary live caching", DashboardForegroundRefreshIsAuthenticatedAndFreshAsync),
    ("foreground missed append stays exactly once through host refresh and collector restart", DashboardForegroundMissedAppendSurvivesRestartExactlyOnceAsync),
    ("dashboard title refresh publishes a dedicated catalog event", DashboardTitleRefreshPublishesDedicatedEventAsync),
    ("dashboard idle release keeps its listener, ignores idle SSE, and respects active requests", DashboardIdleReleaseKeepsListenerAsync),
    ("content retention runs without starting the large dashboard", RetentionRunsWithoutDashboardStartAsync),
    ("content retention waits for an active warm-index read/write phase", RetentionWaitsForActiveWarmIndexReadWriteAsync),
    ("collector isolates and recovers an access-denied subtree", CollectorRetriesDeniedSubtreeAsync),
    ("collector lifecycle makes denied scans unknown and restores present sources", CollectorLifecycleDeniedScanIsUnknownAndRecoversAsync),
    ("database integrity distinguishes missing from unreadable file sizes", DatabaseIntegrityFileSizesAreTriStateAsync),
    ("source doctor defaults to quick check and makes full integrity explicit", SourceDoctorDefaultIsQuickAsync),
    ("source doctor distinguishes a diagnostics failure from an empty result", SourceDoctorDiagnosticsFailureIsDegradedAsync),
    ("source doctor applies source-aware core and optional severity", SourceDoctorSeverityMatrixIsSourceAwareAsync),
    ("source doctor treats partial fork lineage as an informational limitation", SourceDoctorForkLineagePartialIsHealthyAsync),
    ("source doctor coalesces concurrent inspections and recovers after cancellation and failure", SourceDoctorInspectionIsSingleFlightAsync),
    ("database repair is dry-run first and applies a verified backup", DatabaseRepairIsStagedAsync),
    ("database repair cancellation removes uncommitted temporary artifacts", DatabaseRepairCancellationCleansTemporaryArtifactsAsync),
    ("database artifact copy is cancelable and removes its temporary file", CancellableDatabaseArtifactCopyCleansTemporaryArtifactsAsync),
    ("database repair completes its verified swap after late cancellation", DatabaseRepairLateCancellationIsAtomicAsync),
    ("database repair refuses a concurrent TokenScope writer", DatabaseRepairWriterLeaseFailsClosedAsync),
    ("pending repair host guard blocks only an unproven post-swap rollback", PendingRepairHostGuardFailsClosedAsync),
    ("stale repair candidates cannot replace newer database writes", StaleRepairCandidateFailsClosedAsync),
    ("database repair restores the original when swap fails", DatabaseRepairRollsBackAsync),
    ("locked databases fail closed without rebuild artifacts", LockedDatabaseFailsClosedAsync),
    ("corrupt databases require consent and retain a raw backup", CorruptDatabaseIsDiagnosedAsync),
    ("maintenance preflight blocks repair artifacts before disk writes", MaintenancePreflightBlocksRepairAsync),
    ("migration preflight blocks schema writes before temporary allocation", MigrationPreflightBlocksSchemaWritesAsync),
    ("content logical purge and physical reclaim are separately traceable", ContentPurgeAndReclaimAreSeparateAsync),
    ("CJK search uses trigram when available and names the slow path otherwise", CjkSearchCapabilityIsExplicitAsync),
    ("accounting rebuild plan is auditable and leaves every source unchanged", AccountingRebuildPlanSpecs.SuccessIsAuditableAndReadOnlyAsync),
    ("accounting rebuild plan rejects ambiguous paths and arguments before writing", AccountingRebuildPlanSpecs.StrictValidationFailsClosedAsync),
    ("accounting rebuild plan reports source mutation separately", AccountingRebuildPlanSpecs.SourceMutationReturnsChangedExitCodeAsync),
    ("accounting rebuild plan detects a concurrent WAL commit", AccountingRebuildPlanSpecs.ConcurrentWalCommitReturnsChangedExitCodeAsync),
    ("accounting rebuild plan rejects reparse aliases before creating artifacts", AccountingRebuildPlanSpecs.ReparseAliasesFailBeforeArtifactsAsync),
    ("accounting rebuild plan seals an append-only JSONL prefix", AccountingRebuildPlanSpecs.PostFingerprintAppendPreservesSealedPrefixAsync),
    ("accounting rebuild plan maps archived JSONL to its original active path", AccountingRebuildPlanSpecs.ArchivedSourceRetainsOriginalIdentityAsync),
    ("accounting rebuild plan maps a frozen active copy to its original identity", AccountingRebuildPlanSpecs.FrozenActiveSourceRetainsOriginalIdentityAsync),
    ("accounting rebuild plan preserves the database raw path used by legacy event keys", AccountingRebuildPlanSpecs.NonCanonicalDatabasePathRetainsRawIdentityAsync),
    ("accounting rebuild plan rejects one canonical session in both source roots", AccountingRebuildPlanSpecs.CrossRootCanonicalDuplicateFailsClosedAsync),
    ("accounting rebuild plan rejects filename and session metadata identity disagreement", AccountingRebuildPlanSpecs.FilenameMetadataSessionMismatchFailsClosedAsync),
    ("accounting rebuild plan rejects one metadata session in multiple physical sources", AccountingRebuildPlanSpecs.SameRootMetadataSessionDuplicateFailsClosedAsync),
    ("accounting rebuild plan detects a new JSONL source during final sealing", AccountingRebuildPlanSpecs.FinalSealSourceSetChangeReturnsChangedExitCodeAsync),
    ("accounting rebuild plan detects a WAL commit during final sealing", AccountingRebuildPlanSpecs.FinalSealWalCommitReturnsChangedExitCodeAsync),
    ("accounting rebuild plan never publishes a corrupted final manifest", AccountingRebuildPlanSpecs.CorruptedManifestCandidateFailsBeforePublicationAsync),
    ("accounting rebuild plan cancellation before commit leaves no authoritative manifest", AccountingRebuildPlanSpecs.FinalSealCancellationLeavesNoManifestAsync),
    ("accounting rebuild plan completion logging cannot invalidate a committed manifest", AccountingRebuildPlanSpecs.CompletionOutputFailurePreservesCommittedSuccessAsync),
    ("accounting shadow rebuild is deterministic idempotent conserved and fully attributed", AccountingRebuildPlanSpecs.ShadowRebuildIsDeterministicAndAuditableAsync),
    ("accounting shadow keeps legacy duplicate attribution diagnostic-only", AccountingRebuildPlanSpecs.LegacyFormat5DuplicateAuditRemainsConservativeAsync),
    ("accounting shadow rebuild fails closed on changed source and plan artifacts", AccountingRebuildPlanSpecs.ShadowRebuildRejectsChangedInputsAsync),
    ("accounting shadow rebuild keeps schema-6 unknown evidence non-activatable", AccountingRebuildPlanSpecs.Schema6UnknownCannotActivateAsync),
    ("accounting shadow rejects degraded replay completion", AccountingRebuildPlanSpecs.ReplayDegradationCannotActivateAsync),
    ("accounting shadow emits a non-authoritative audit at an ambiguous fork boundary", AccountingRebuildPlanSpecs.ForkAmbiguityProducesPartialAuditAsync),
    ("accounting shadow treats repeated incomplete-tail reads as no progress", AccountingRebuildPlanSpecs.IncompleteTailStopsAtMonotonicBoundaryAsync),
    ("accounting shadow refuses raw-key bridges across session identities", AccountingRebuildPlanSpecs.RawBridgeSessionMismatchCannotActivateAsync),
    ("accounting shadow rejects a source added after plan sealing", AccountingRebuildPlanSpecs.PostPlanArchiveAdditionFailsClosedAsync),
    ("accounting shadow rejects an archive suffix after plan sealing", AccountingRebuildPlanSpecs.PostPlanArchiveAppendFailsClosedAsync),
    ("accounting shadow keeps an active suffix non-activatable", AccountingRebuildPlanSpecs.PostPlanActiveAppendCannotActivateAsync),
    ("accounting shadow rejects a replay copy mutated during final sealing", AccountingRebuildPlanSpecs.ReplayCopyMutationCannotActivateAsync),
    ("accounting shadow holds replay and artifact write leases through final commit", AccountingRebuildPlanSpecs.FinalCommitLeaseBlocksArtifactMutationAsync),
    ("accounting shadow rejects a stale source database generation", AccountingRebuildPlanSpecs.SourceDatabaseGenerationDriftFailsClosedAsync),
    ("accounting shadow rejects any plan backup sidecar", AccountingRebuildPlanSpecs.InjectedPlanBackupSidecarFailsClosedAsync),
    ("accounting shadow keeps active-only source scope non-activatable", AccountingRebuildPlanSpecs.ActiveOnlyScopeCannotActivateAsync),
    ("accounting shadow keeps an unrelated unattested archive root non-activatable", AccountingRebuildPlanSpecs.UnattestedArchiveScopeCannotActivateAsync),
    ("accounting shadow does not let temporary Codex-named roots self-attest", AccountingRebuildPlanSpecs.TemporaryCodexNamedRootsCannotSelfAttestAsync),
    ("accounting plan and shadow share the configured CODEX_HOME roots", AccountingRebuildPlanSpecs.ConfiguredCodexHomeDefinesCanonicalScopeAsync),
    ("accounting shadow output and final seal races fail closed", AccountingRebuildPlanSpecs.ShadowOutputAndFinalSealRacesFailClosedAsync),
    ("accounting shadow accepts a truly empty accounting plan", AccountingRebuildPlanSpecs.EmptyPlanBuildsZeroShadowAsync),
    ("accounting shadow conserves high-cardinality truncated session projections", AccountingRebuildPlanSpecs.HighCardinalitySessionsConserveAsync),
    ("accounting rebuild plan reports corrupt SQLite as an operational failure", AccountingRebuildPlanSpecs.CorruptDatabaseReturnsOperationalFailureAsync),
    ("accounting rebuild plan rejects databases newer than the supported schema", AccountingRebuildPlanSpecs.FutureSchemaDatabaseFailsClosedAsync),
    ("accounting rebuild CLI dispatches before dashboard and collector startup", AccountingRebuildPlanSpecs.CliDispatchesBeforeRuntimeStartupAsync),
    ("support summary is authenticated and redacts private diagnostics", SupportSummaryIsAuthenticatedAndRedactedAsync),
    ("local API requires a header token and disables caching", ApiRequiresHeaderTokenAsync)
};

var requestedFilters = args
    .Where(static value => !string.IsNullOrWhiteSpace(value))
    .ToArray();
var selectedSpecs = requestedFilters.Length == 0
    ? specs
    : specs
        .Where(spec => requestedFilters.Any(
            filter => spec.Name.Contains(
                filter,
                StringComparison.OrdinalIgnoreCase)))
        .ToArray();
if (selectedSpecs.Length == 0)
{
    Console.Error.WriteLine(
        "No TokenScope.Reliability spec matched the requested filter.");
    return 2;
}

var failures = new List<string>();
foreach (var spec in selectedSpecs)
{
    try
    {
        await spec.Run();
        Console.WriteLine($"PASS {spec.Name}");
    }
    catch (Exception exception)
    {
        failures.Add($"{spec.Name}: {exception.Message}");
        Console.WriteLine($"FAIL {spec.Name}");
        Console.WriteLine(exception);
    }
}

Console.WriteLine(
    $"RESULT total={selectedSpecs.Length} passed={selectedSpecs.Length - failures.Count} failed={failures.Count}");
return failures.Count == 0 ? 0 : 1;

static async Task StaleQuotaIsDowngradedAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var now = DateTimeOffset.UtcNow;
    await fixture.Repository.InsertQuotaSampleAsync(
        "quota-stale",
        "codex",
        "session-quota",
        now.AddMinutes(-16),
        new QuotaWindow(
            "primary",
            82.5,
            300,
            now.AddHours(2),
            "pro",
            ProvenanceGrade.OfficialLive));

    var staleOverview = await fixture.Repository.GetOverviewAsync();
    Expect(staleOverview.Codex.QuotaUsedPercent is null, "Stale quota retained used_percent.");
    Expect(staleOverview.Codex.QuotaWindowMinutes is null, "Stale quota retained its window.");
    Expect(staleOverview.Codex.QuotaResetsAt is null, "Stale quota retained reset time.");
    Expect(
        staleOverview.Codex.QuotaProvenance == ProvenanceGrade.StaleOrUnknown,
        "Stale quota remained OfficialLive.");

    await fixture.Repository.InsertQuotaSampleAsync(
        "quota-expired",
        "codex",
        "session-quota",
        now,
        new QuotaWindow(
            "primary",
            84,
            300,
            now.AddMinutes(-1),
            "pro",
            ProvenanceGrade.OfficialLive));

    var expiredOverview = await fixture.Repository.GetOverviewAsync();
    Expect(expiredOverview.Codex.QuotaUsedPercent is null, "Expired quota retained used_percent.");
    Expect(
        expiredOverview.Codex.QuotaProvenance == ProvenanceGrade.StaleOrUnknown,
        "Expired quota remained OfficialLive.");
}

static async Task TodayBoundaryUsesLocalTimeAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var localNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.Local);
    var localMidnight = DateTime.SpecifyKind(localNow.Date, DateTimeKind.Unspecified);
    var localMidnightUtc = TimeZoneInfo.ConvertTimeToUtc(localMidnight, TimeZoneInfo.Local);
    var beforeMidnight = new DateTimeOffset(localMidnightUtc.AddTicks(-1), TimeSpan.Zero);
    var afterMidnight = new DateTimeOffset(localMidnightUtc.AddTicks(1), TimeSpan.Zero);

    await fixture.Repository.InsertTokenSampleAsync(
        DeltaSample("before-local-midnight", beforeMidnight, 111));
    await fixture.Repository.InsertTokenSampleAsync(
        DeltaSample("after-local-midnight", afterMidnight, 222));

    var overview = await fixture.Repository.GetOverviewAsync();
    Expect(
        overview.Codex.ExactDeltaTokensToday == 222,
        $"Expected only the post-midnight delta in {TimeZoneInfo.Local.Id}, "
        + $"but saw {overview.Codex.ExactDeltaTokensToday}.");
}

static async Task NativeTelemetrySummaryIsBoundedAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var now = DateTimeOffset.UtcNow;
    var localNow = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local);
    var localMidnight = DateTime.SpecifyKind(localNow.Date, DateTimeKind.Unspecified);
    var localMidnightUtc = TimeZoneInfo.ConvertTimeToUtc(localMidnight, TimeZoneInfo.Local);
    var primaryReset = now.AddHours(2);
    var recentRootSource = Path.Combine(fixture.Root, "native-recent-root.jsonl");
    var activeRootSource = Path.Combine(fixture.Root, "native-active-root.jsonl");
    var staleRootSource = Path.Combine(fixture.Root, "native-stale-root.jsonl");
    var newerChildSource = Path.Combine(fixture.Root, "native-newer-child.jsonl");
    var ghostSource = Path.Combine(fixture.Root, "native-historical-ghost.jsonl");

    await fixture.Repository.InsertTokenSampleAsync(
        DeltaSample(
            "native-before-local-midnight",
            new DateTimeOffset(localMidnightUtc.AddTicks(-1), TimeSpan.Zero),
            111));
    await fixture.Repository.InsertTokenSampleAsync(
        DeltaSample("native-today", now.AddSeconds(-1), 222));

    await fixture.Repository.UpsertSessionAsync(
        new SessionSnapshot
        {
            Provider = "codex",
            SessionId = "native-recent-root",
            SourcePath = recentRootSource,
            SessionKind = "root",
            ProjectPath = @"C:\work\native-project",
            ProjectName = "native-project",
            Model = "gpt-native",
            StartedAt = now.AddHours(-1),
            LastEventAt = now.AddMinutes(-1),
            TotalUsage = new TokenUsage(750, 0, 0, 0, 0, 750),
            LastUsage = new TokenUsage(750, 0, 0, 0, 0, 750),
            ContextWindow = 1000,
            Coverage = "full",
            Provenance = ProvenanceGrade.LocalExact
        });
    await fixture.Repository.UpsertSessionAsync(
        new SessionSnapshot
        {
            Provider = "codex",
            SessionId = "native-active-root",
            SourcePath = activeRootSource,
            SessionKind = "root",
            LastEventAt = now.AddMinutes(-2),
            TotalUsage = new TokenUsage(900, 0, 0, 0, 0, 900),
            LastUsage = new TokenUsage(900, 0, 0, 0, 0, 900),
            ContextWindow = 1000
        });
    await fixture.Repository.UpsertSessionAsync(
        new SessionSnapshot
        {
            Provider = "codex",
            SessionId = "native-stale-root",
            SourcePath = staleRootSource,
            SessionKind = "root",
            LastEventAt = now.AddMinutes(-11),
            TotalUsage = new TokenUsage(990, 0, 0, 0, 0, 990),
            LastUsage = new TokenUsage(990, 0, 0, 0, 0, 990),
            ContextWindow = 1000
        });
    await fixture.Repository.UpsertSessionAsync(
        new SessionSnapshot
        {
            Provider = "codex",
            SessionId = "native-newer-child",
            SourcePath = newerChildSource,
            ParentSessionId = "native-recent-root",
            SessionKind = "subagent",
            LastEventAt = now,
            TotalUsage = new TokenUsage(1000, 0, 0, 0, 0, 1000),
            LastUsage = new TokenUsage(1000, 0, 0, 0, 0, 1000),
            ContextWindow = 1000
        });
    await fixture.Repository.UpsertSessionAsync(
        new SessionSnapshot
        {
            Provider = "codex",
            SessionId = "native-historical-ghost",
            SourcePath = ghostSource,
            ParentSessionId = "native-recent-root",
            SessionKind = "subagent",
            ThreadSource = "sub_agent",
            LastEventAt = now.AddDays(-8),
            Coverage = "fork_partial"
        });

    var discoveredSources = new[]
    {
        recentRootSource,
        activeRootSource,
        staleRootSource,
        newerChildSource
    };
    await fixture.Repository.RefreshSourceLifecycleAsync(
        "codex",
        discoveredSources,
        scanComplete: true,
        now);
    var lifecycle = await fixture.Repository.RefreshSourceLifecycleAsync(
        "codex",
        discoveredSources,
        scanComplete: true,
        now.AddSeconds(1));
    Expect(
        lifecycle.EligibleGhostSessions == 1,
        "The native summary fixture did not establish one eligible historical ghost.");

    await fixture.Repository.InsertQuotaSampleAsync(
        "native-primary-quota",
        "codex",
        "native-recent-root",
        now,
        new QuotaWindow(
            "primary",
            41,
            300,
            primaryReset,
            "pro",
            ProvenanceGrade.LocalExact)
        {
            Source = QuotaSources.CodexLocalJsonl,
            FetchedAt = now
        });
    await fixture.Repository.InsertQuotaSampleAsync(
        "native-secondary-quota",
        "codex",
        "native-recent-root",
        now,
        new QuotaWindow(
            "secondary",
            62,
            10080,
            now.AddDays(3),
            "pro",
            ProvenanceGrade.OfficialLive)
        {
            Source = QuotaSources.CodexAppServerV2,
            FetchedAt = now
        });
    await fixture.Repository.InsertQuotaSampleAsync(
        "native-stale-quota",
        "codex",
        "native-recent-root",
        now.AddMinutes(-20),
        new QuotaWindow(
            "weekly",
            73,
            10080,
            now.AddDays(4),
            "pro",
            ProvenanceGrade.LocalExact)
        {
            Source = QuotaSources.CodexLocalJsonl,
            FetchedAt = now.AddMinutes(-20)
        });

    var summary = await fixture.Repository.GetNativeTelemetrySummaryAsync();
    Expect(
        summary.ExactDeltaTokensToday == 222,
        "Native summary scanned or counted a pre-local-midnight exact delta.");
    Expect(
        summary.ActiveRootSessionCount == 2,
        "Native summary did not restrict activity to ten-minute root sessions.");
    Expect(
        Math.Abs(summary.MaxActiveRootContextPercent - 90) < 0.01,
        "Native summary context was not the maximum among active roots.");
    Expect(
        summary.RecentRootSessionId == "native-recent-root"
        && summary.RecentRootProjectPath == @"C:\work\native-project"
        && summary.RecentRootProjectName == "native-project"
        && summary.RecentRootModel == "gpt-native"
        && summary.RecentRootLastEventAt == now.AddMinutes(-1),
        "Native summary did not return the latest root identity metadata.");
    Expect(
        summary.QuotaUsedPercent == 41
        && summary.QuotaResetsAt == primaryReset
        && summary.QuotaProvenance == ProvenanceGrade.LocalExact,
        "Native summary changed the primary quota compatibility projection.");
    Expect(
        summary.QuotaWindows.Count == 3
        && summary.QuotaWindows.Any(
            static item =>
                item.WindowName == "primary"
                && item.Source == QuotaSources.CodexLocalJsonl
                && !item.IsStale)
        && summary.QuotaWindows.Any(
            static item =>
                item.WindowName == "secondary"
                && item.Source == QuotaSources.CodexAppServerV2
                && !item.IsStale)
        && summary.QuotaWindows.Any(
            static item =>
                item.WindowName == "weekly"
                && item.Source == QuotaSources.CodexLocalJsonl
                && item.IsStale
                && item.Provenance == ProvenanceGrade.StaleOrUnknown),
        "Native summary lost quota windows, source provenance, or freshness.");
}

static async Task SchemaV3MetadataMigrationQuarantinesUnverifiableAccountingAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-schema-v3-metadata-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "schema-v3.db");
    TelemetryRepository? repository = null;
    TelemetryRepository? competingRepository = null;
    const string sessionId = "schema-v3-session";
    var sourcePath = Path.Combine(root, sessionId + ".jsonl");
    var lastWriteAt = DateTimeOffset.UtcNow.AddMinutes(-3);
    var updatedAt = lastWriteAt.AddSeconds(1);
    const long checkpointOffset = 4_096;
    const long fileLength = 8_192;
    const long exactDelta = 321;
    try
    {
        await using (var legacy = new SqliteConnection($"Data Source={databasePath}"))
        {
            await legacy.OpenAsync();
            await using var command = legacy.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE sessions (
                    provider TEXT NOT NULL,
                    session_id TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    project_path TEXT,
                    project_name TEXT,
                    model TEXT,
                    cli_version TEXT,
                    started_at TEXT,
                    last_event_at TEXT NOT NULL,
                    input_tokens INTEGER NOT NULL DEFAULT 0,
                    cached_input_tokens INTEGER NOT NULL DEFAULT 0,
                    cache_write_input_tokens INTEGER NOT NULL DEFAULT 0,
                    output_tokens INTEGER NOT NULL DEFAULT 0,
                    reasoning_output_tokens INTEGER NOT NULL DEFAULT 0,
                    total_tokens INTEGER NOT NULL DEFAULT 0,
                    last_input_tokens INTEGER,
                    last_cached_input_tokens INTEGER,
                    last_cache_write_input_tokens INTEGER,
                    last_output_tokens INTEGER,
                    last_reasoning_output_tokens INTEGER,
                    last_total_tokens INTEGER,
                    context_window INTEGER,
                    quota_used_percent REAL,
                    quota_window_minutes INTEGER,
                    quota_resets_at TEXT,
                    plan_type TEXT,
                    coverage TEXT NOT NULL,
                    provenance TEXT NOT NULL,
                    quality_epoch INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (provider, session_id)
                );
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
                CREATE TABLE collector_checkpoints (
                    source_path TEXT PRIMARY KEY,
                    byte_offset INTEGER NOT NULL,
                    file_length INTEGER NOT NULL,
                    last_write_at TEXT NOT NULL,
                    pending_reason TEXT,
                    updated_at TEXT NOT NULL,
                    quality_epoch INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE source_continuity_markers (
                    scope TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    byte_offset INTEGER NOT NULL,
                    fingerprint TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    quality_epoch INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (scope, source_path)
                );
                INSERT INTO sessions (
                    provider, session_id, source_path, project_path, project_name,
                    model, cli_version, started_at, last_event_at, input_tokens,
                    total_tokens, last_input_tokens, last_total_tokens, coverage,
                    provenance, quality_epoch
                ) VALUES (
                    'codex', $session_id, $source_path, 'C:\fixture\Schema v3 project',
                    'Schema v3 project', 'gpt-v3', 'v3-fixture', $started_at,
                    $last_write_at, 1000, 1000, 1000, 1000, 'live_exact',
                    'LocalExact', 1
                );
                INSERT INTO token_samples (
                    event_key, provider, session_id, observed_at, input_tokens,
                    cached_input_tokens, cache_write_input_tokens, output_tokens,
                    reasoning_output_tokens, total_tokens, delta_input_tokens,
                    delta_cached_input_tokens, delta_cache_write_input_tokens,
                    delta_output_tokens, delta_reasoning_output_tokens,
                    delta_total_tokens, is_baseline, provenance, quality_epoch
                ) VALUES (
                    'schema-v3-exact', 'codex', $session_id, $last_write_at,
                    $exact_delta, 0, 0, 0, 0, $exact_delta,
                    $exact_delta, 0, 0, 0, 0, $exact_delta, 0, 'LocalExact', 1
                );
                INSERT INTO collector_checkpoints VALUES (
                    $source_path, $checkpoint_offset, $file_length, $last_write_at,
                    NULL, $updated_at, 1
                );
                INSERT INTO source_continuity_markers VALUES (
                    'collector', $source_path, $checkpoint_offset,
                    'schema-v3-continuity-fingerprint', $updated_at, 1
                );
                PRAGMA user_version = 3;
                """;
            command.Parameters.AddWithValue("$session_id", sessionId);
            command.Parameters.AddWithValue("$source_path", sourcePath);
            command.Parameters.AddWithValue(
                "$started_at",
                lastWriteAt.AddMinutes(-10).UtcDateTime.ToString("O"));
            command.Parameters.AddWithValue(
                "$last_write_at",
                lastWriteAt.UtcDateTime.ToString("O"));
            command.Parameters.AddWithValue(
                "$updated_at",
                updatedAt.UtcDateTime.ToString("O"));
            command.Parameters.AddWithValue("$checkpoint_offset", checkpointOffset);
            command.Parameters.AddWithValue("$file_length", fileLength);
            command.Parameters.AddWithValue("$exact_delta", exactDelta);
            await command.ExecuteNonQueryAsync();
        }

        repository = new TelemetryRepository(databasePath);
        competingRepository = new TelemetryRepository(databasePath);
        await Task.WhenAll(
            repository.InitializeAsync(),
            competingRepository.InitializeAsync());
        await repository.InitializeAsync();

        await using (var verified = new SqliteConnection($"Data Source={databasePath}"))
        {
            await verified.OpenAsync();
            await using var versionCommand = verified.CreateCommand();
            versionCommand.CommandText = "PRAGMA user_version;";
            Expect(
                Convert.ToInt32(await versionCommand.ExecuteScalarAsync()) == 12,
                "Schema-v3 metadata migration did not finish at version 12.");
            await using var schemaCommand = verified.CreateCommand();
            schemaCommand.CommandText = "PRAGMA table_info(\"sessions\");";
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var schemaReader = await schemaCommand.ExecuteReaderAsync();
            while (await schemaReader.ReadAsync())
            {
                columns.Add(schemaReader.GetString(1));
            }

            Expect(
                new[]
                {
                    "parent_session_id",
                    "session_kind",
                    "thread_source",
                    "agent_nickname",
                    "agent_role",
                    "agent_path",
                    "agent_depth"
                }.All(columns.Contains),
                "Schema-v3 migration did not add the lineage/display identity columns.");

            await using var titleSchemaCommand = verified.CreateCommand();
            titleSchemaCommand.CommandText = "PRAGMA table_info(\"session_titles\");";
            var titleColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var titleSchemaReader =
                await titleSchemaCommand.ExecuteReaderAsync();
            while (await titleSchemaReader.ReadAsync())
            {
                titleColumns.Add(titleSchemaReader.GetString(1));
            }

            Expect(
                new[]
                {
                    "provider",
                    "session_id",
                    "official_title",
                    "official_source",
                    "official_updated_at",
                    "official_line_ordinal",
                    "manual_alias",
                    "manual_alias_updated_at"
                }.All(titleColumns.Contains),
                "Schema-v3 migration did not add the independent title metadata table.");
        }

        var checkpoint = await repository.GetCheckpointAsync(sourcePath);
        Expect(
            checkpoint?.ByteOffset == checkpointOffset
            && checkpoint.FileLength == fileLength
            && checkpoint.LastWriteAt == lastWriteAt
            && checkpoint.PendingReason == "schema_v4_metadata_replay",
            "Schema-v3 migration rewound source progress instead of scheduling bounded metadata replay.");
        var continuity = await repository.GetSourceContinuityMarkerAsync(
            "collector",
            sourcePath);
        Expect(
            continuity?.ByteOffset == checkpointOffset
            && continuity.Fingerprint == "schema-v3-continuity-fingerprint"
            && continuity.UpdatedAt == updatedAt,
            "Schema-v3 migration removed or rewrote the trusted continuity marker.");

        var after = await repository.GetOverviewAsync();
        Expect(
            after.Codex.TotalIndexedTokens == 0
            && after.Codex.ExactDeltaTokensToday == 0,
            "Schema-v3 metadata migration exposed a row without canonical identity as exact usage: "
            + $"total={after.Codex.TotalIndexedTokens}, "
            + $"today={after.Codex.ExactDeltaTokensToday}.");
        var exactRows = await repository.GetHistoryAsync(24);
        Expect(
            exactRows.Sum(static point => point.TotalTokens) == 0,
            "Schema-v3 metadata migration exposed unverifiable history as exact usage.");
        var accountingDiagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-accounting-quality");
        Expect(
            accountingDiagnostic.State == "healthy"
            && accountingDiagnostic.ParsedEvents == 0
            && accountingDiagnostic.ParseErrors == 0
            && accountingDiagnostic.CoveragePercent == 100
            && accountingDiagnostic.Message.Contains(
                "legacy_unknown=1",
                StringComparison.Ordinal),
            "Schema-v3 metadata migration did not classify the retained row as non-actionable legacy evidence.");

        await using var retained = new SqliteConnection($"Data Source={databasePath}");
        await retained.OpenAsync();
        await using var retainedCommand = retained.CreateCommand();
        retainedCommand.CommandText =
            """
            SELECT COUNT(*), COALESCE(SUM(delta_total_tokens), 0), MIN(provenance)
            FROM token_samples
            WHERE event_key = 'schema-v3-exact';
            """;
        await using var retainedReader = await retainedCommand.ExecuteReaderAsync();
        await retainedReader.ReadAsync();
        Expect(
            retainedReader.GetInt64(0) == 1
            && retainedReader.GetInt64(1) == exactDelta
            && retainedReader.GetString(2)
                == TokenAccountingContract.LegacyUnknownAuditProvenance,
            "Schema-v3 metadata migration did not preserve and classify retained historical evidence.");
    }
    finally
    {
        if (repository is not null)
        {
            await repository.StopDerivedReadModelRefreshAsync();
        }
        if (competingRepository is not null)
        {
            await competingRepository.StopDerivedReadModelRefreshAsync();
        }
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}

static async Task SchemaV8AuditEvidenceClassificationIsIdempotentAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "schema-v8-audit.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var observedAt = DateTimeOffset.UtcNow.UtcDateTime.ToString("O");
        var legacyObservedAt =
            DateTimeOffset.UtcNow.AddSeconds(1).UtcDateTime.ToString("O");
        await using (var connection =
            new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                PRAGMA user_version = 8;
                INSERT INTO token_samples (
                    event_key, raw_event_key, logical_event_key, token_ordinal,
                    semantic_fingerprint, provider, session_id, observed_at,
                    input_tokens, cached_input_tokens,
                    cache_write_input_tokens, output_tokens,
                    reasoning_output_tokens, total_tokens,
                    delta_input_tokens, delta_cached_input_tokens,
                    delta_cache_write_input_tokens, delta_output_tokens,
                    delta_reasoning_output_tokens, delta_total_tokens,
                    is_baseline, provenance, quality_epoch
                ) VALUES (
                    'canonical-v8', 'raw-v8', 'logical-v8', 0,
                    'semantic-v8', 'codex', 'session-v8', $observed_at,
                    50, 0, 0, 0, 0, 50,
                    50, 0, 0, 0, 0, 50,
                    0, 'LocalExact', $quality_epoch
                );
                INSERT INTO token_samples (
                    event_key, provider, session_id, observed_at,
                    input_tokens, cached_input_tokens,
                    cache_write_input_tokens, output_tokens,
                    reasoning_output_tokens, total_tokens,
                    delta_input_tokens, delta_cached_input_tokens,
                    delta_cache_write_input_tokens, delta_output_tokens,
                    delta_reasoning_output_tokens, delta_total_tokens,
                    is_baseline, provenance, quality_epoch
                ) VALUES (
                    'superseded-v8', 'codex', 'session-v8', $observed_at,
                    50, 0, 0, 0, 0, 50,
                    50, 0, 0, 0, 0, 50,
                    0, 'LocalExact', $quality_epoch
                );
                INSERT INTO token_samples (
                    event_key, provider, session_id, observed_at,
                    input_tokens, cached_input_tokens,
                    cache_write_input_tokens, output_tokens,
                    reasoning_output_tokens, total_tokens,
                    delta_input_tokens, delta_cached_input_tokens,
                    delta_cache_write_input_tokens, delta_output_tokens,
                    delta_reasoning_output_tokens, delta_total_tokens,
                    is_baseline, provenance, quality_epoch
                ) VALUES (
                    'legacy-unknown-v8', 'codex', 'legacy-session-v8',
                    $legacy_observed_at,
                    16846, 0, 0, 0, 0, 16846,
                    16846, 0, 0, 0, 0, 16846,
                    0, 'LocalExact', $quality_epoch
                );
                INSERT INTO source_diagnostics (
                    source_id, provider, state, message, updated_at,
                    parsed_events, parse_errors, skipped_oversized_lines,
                    coverage_percent
                ) VALUES (
                    'codex-source-continuity',
                    'codex',
                    'degraded',
                    'A JSONL source became shorter or changed without append continuity; the new generation was rebased and the uncertain interval was not counted as exact.',
                    $observed_at,
                    0,
                    0,
                    0,
                    1
                );
                """;
            command.Parameters.AddWithValue("$observed_at", observedAt);
            command.Parameters.AddWithValue(
                "$legacy_observed_at",
                legacyObservedAt);
            command.Parameters.AddWithValue(
                "$quality_epoch",
                TelemetryRepository.CurrentQualityEpoch);
            await command.ExecuteNonQueryAsync();
        }

        await repository.InitializeAsync();
        await repository.InitializeAsync();

        await using var verified =
            new SqliteConnection($"Data Source={databasePath}");
        await verified.OpenAsync();
        await using var auditCommand = verified.CreateCommand();
        auditCommand.CommandText =
            """
            SELECT
                SUM(CASE WHEN provenance = $superseded THEN 1 ELSE 0 END),
                SUM(CASE WHEN provenance = $legacy_unknown THEN 1 ELSE 0 END),
                SUM(CASE WHEN provenance = 'LocalExact' THEN 1 ELSE 0 END)
            FROM token_samples
            WHERE quality_epoch = $quality_epoch
              AND is_baseline = 0;
            """;
        auditCommand.Parameters.AddWithValue(
            "$superseded",
            TokenAccountingContract.SupersededExactAuditProvenance);
        auditCommand.Parameters.AddWithValue(
            "$legacy_unknown",
            TokenAccountingContract.LegacyUnknownAuditProvenance);
        auditCommand.Parameters.AddWithValue(
            "$quality_epoch",
            TelemetryRepository.CurrentQualityEpoch);
        await using var auditReader = await auditCommand.ExecuteReaderAsync();
        await auditReader.ReadAsync();
        Expect(
            auditReader.GetInt64(0) == 1
            && auditReader.GetInt64(1) == 1
            && auditReader.GetInt64(2) == 1,
            "Schema-v8 audit classification was incomplete or not idempotent.");

        var diagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-accounting-quality");
        var continuityDiagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-source-continuity");
        Expect(
            diagnostic.State == "healthy"
            && diagnostic.ParsedEvents == 1
            && diagnostic.ParseErrors == 0
            && diagnostic.CoveragePercent == 100
            && diagnostic.Message.Contains(
                "superseded_exact=1",
                StringComparison.Ordinal)
            && diagnostic.Message.Contains(
                "legacy_unknown=1",
                StringComparison.Ordinal),
            "Classified audit evidence still degraded exact accounting health.");
        Expect(
            continuityDiagnostic.State == "partial",
            "A persisted conservative continuity gap remained a global degraded state.");
        Expect(
            (await repository.GetHistoryAsync(24))
                .Sum(static point => point.TotalTokens) == 50,
            "Audit classification changed the canonical exact total.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }
}

static async Task PopulatedV0AccountingDataIsIsolatedAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "populated-v0.db");
    var connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Pooling = false
    }.ToString();
    var now = DateTimeOffset.UtcNow;
    var timestamp = now.UtcDateTime.ToString("O");
    var startedAt = now.AddMinutes(-30).UtcDateTime.ToString("O");
    var resetAt = now.AddHours(2).UtcDateTime.ToString("O");

    try
    {
        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE sessions (
                    provider TEXT NOT NULL,
                    session_id TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    project_path TEXT,
                    project_name TEXT,
                    model TEXT,
                    cli_version TEXT,
                    started_at TEXT,
                    last_event_at TEXT NOT NULL,
                    input_tokens INTEGER NOT NULL DEFAULT 0,
                    cached_input_tokens INTEGER NOT NULL DEFAULT 0,
                    cache_write_input_tokens INTEGER NOT NULL DEFAULT 0,
                    output_tokens INTEGER NOT NULL DEFAULT 0,
                    reasoning_output_tokens INTEGER NOT NULL DEFAULT 0,
                    total_tokens INTEGER NOT NULL DEFAULT 0,
                    last_input_tokens INTEGER,
                    last_cached_input_tokens INTEGER,
                    last_cache_write_input_tokens INTEGER,
                    last_output_tokens INTEGER,
                    last_reasoning_output_tokens INTEGER,
                    last_total_tokens INTEGER,
                    context_window INTEGER,
                    quota_used_percent REAL,
                    quota_window_minutes INTEGER,
                    quota_resets_at TEXT,
                    plan_type TEXT,
                    coverage TEXT NOT NULL,
                    provenance TEXT NOT NULL,
                    PRIMARY KEY (provider, session_id)
                );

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
                    provenance TEXT NOT NULL
                );

                CREATE TABLE quota_samples (
                    event_key TEXT PRIMARY KEY,
                    provider TEXT NOT NULL,
                    session_id TEXT,
                    observed_at TEXT NOT NULL,
                    window_name TEXT NOT NULL,
                    used_percent REAL NOT NULL,
                    window_minutes INTEGER,
                    resets_at TEXT,
                    plan_type TEXT,
                    provenance TEXT NOT NULL
                );

                CREATE TABLE collector_checkpoints (
                    source_path TEXT PRIMARY KEY,
                    byte_offset INTEGER NOT NULL,
                    file_length INTEGER NOT NULL,
                    last_write_at TEXT NOT NULL,
                    pending_reason TEXT,
                    updated_at TEXT NOT NULL
                );

                CREATE TABLE source_continuity_markers (
                    scope TEXT NOT NULL,
                    source_path TEXT NOT NULL,
                    byte_offset INTEGER NOT NULL,
                    fingerprint TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    PRIMARY KEY (scope, source_path)
                );

                CREATE TABLE history_backfill_files (
                    source_path TEXT PRIMARY KEY,
                    byte_offset INTEGER NOT NULL,
                    file_length INTEGER NOT NULL,
                    last_write_at TEXT NOT NULL,
                    state TEXT NOT NULL,
                    pending_reason TEXT,
                    session_id TEXT NOT NULL,
                    previous_input_tokens INTEGER,
                    previous_cached_input_tokens INTEGER,
                    previous_cache_write_input_tokens INTEGER,
                    previous_output_tokens INTEGER,
                    previous_reasoning_output_tokens INTEGER,
                    previous_total_tokens INTEGER,
                    token_events INTEGER NOT NULL,
                    exact_samples INTEGER NOT NULL,
                    parse_errors INTEGER NOT NULL,
                    skipped_oversized_lines INTEGER NOT NULL,
                    updated_at TEXT NOT NULL,
                    completed_at TEXT
                );

                CREATE TABLE history_backfill_issues (
                    source_path TEXT NOT NULL,
                    byte_offset INTEGER NOT NULL,
                    kind TEXT NOT NULL,
                    message TEXT NOT NULL,
                    observed_at TEXT NOT NULL,
                    PRIMARY KEY (source_path, byte_offset, kind)
                );

                CREATE TABLE history_token_fingerprints (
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
                    PRIMARY KEY (source_path, token_ordinal)
                );

                INSERT INTO sessions (
                    provider, session_id, source_path, project_path, project_name, model,
                    cli_version, started_at, last_event_at, input_tokens, cached_input_tokens,
                    cache_write_input_tokens, output_tokens, reasoning_output_tokens, total_tokens,
                    last_input_tokens, last_cached_input_tokens, last_cache_write_input_tokens,
                    last_output_tokens, last_reasoning_output_tokens, last_total_tokens,
                    context_window, quota_used_percent, quota_window_minutes, quota_resets_at,
                    plan_type, coverage, provenance
                ) VALUES (
                    'codex', 'legacy-session', 'legacy-session.jsonl', 'C:\legacy',
                    'Legacy project', 'legacy-model', 'legacy-cli', $started_at, $now,
                    21405312153, 0, 0, 0, 0, 21405312153,
                    21405312153, 0, 0, 0, 0, 21405312153,
                    100000, 87, 300, $reset_at, 'pro', 'full', 'LocalExact'
                );

                INSERT INTO token_samples VALUES (
                    'legacy-exact', 'codex', 'legacy-session', $now,
                    999, 0, 0, 0, 0, 999,
                    999, 0, 0, 0, 0, 999, 0, 'LocalExact'
                );
                INSERT INTO token_samples VALUES (
                    'legacy-baseline', 'codex', 'legacy-session', $now,
                    25, 0, 0, 0, 0, 25,
                    NULL, NULL, NULL, NULL, NULL, NULL, 1, 'LocalExact'
                );
                INSERT INTO token_samples VALUES (
                    'legacy-untouched', 'codex', 'legacy-session', $now,
                    77, 0, 0, 0, 0, 77,
                    77, 0, 0, 0, 0, 77, 0, 'LocalExact'
                );

                INSERT INTO quota_samples VALUES (
                    'legacy-quota', 'codex', 'legacy-session', $now, 'primary',
                    87, 300, $reset_at, 'pro', 'OfficialLive'
                );
                INSERT INTO collector_checkpoints VALUES (
                    'legacy-session.jsonl', 123, 456, $now, 'legacy-pending', $now
                );
                INSERT INTO source_continuity_markers VALUES (
                    'history', 'legacy-history.jsonl', 64, 'legacy-fingerprint', $now
                );
                INSERT INTO history_backfill_files VALUES (
                    'legacy-history.jsonl', 128, 1024, $now, 'running', 'legacy-pending',
                    'legacy-session', 77, 0, 0, 0, 0, 77, 3, 2, 0, 0, $now, NULL
                );
                INSERT INTO history_backfill_issues VALUES (
                    'legacy-history.jsonl', 128, 'legacy-kind', 'legacy issue', $now
                );
                INSERT INTO history_token_fingerprints VALUES (
                    'legacy-history.jsonl', 1, 77, 0, 0, 0, 0, 77,
                    77, 0, 0, 0, 0, 77, 100000
                );
                PRAGMA user_version = 0;
                """;
            command.Parameters.AddWithValue("$started_at", startedAt);
            command.Parameters.AddWithValue("$now", timestamp);
            command.Parameters.AddWithValue("$reset_at", resetAt);
            await command.ExecuteNonQueryAsync();
        }

        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        await repository.InitializeAsync();

        var accountingTables = new[]
        {
            "sessions",
            "token_samples",
            "quota_samples",
            "tool_events",
            "messages",
            "collector_checkpoints",
            "source_continuity_markers",
            "history_backfill_files",
            "history_backfill_issues",
            "history_token_fingerprints"
        };
        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync();
            await using (var versionCommand = connection.CreateCommand())
            {
                versionCommand.CommandText = "PRAGMA user_version;";
                Expect(
                    Convert.ToInt32(await versionCommand.ExecuteScalarAsync()) == 12,
                    "Populated v0 migration did not finish at schema version 12.");
            }

            foreach (var table in accountingTables)
            {
                await using var schemaCommand = connection.CreateCommand();
                schemaCommand.CommandText = $"PRAGMA table_info(\"{table}\");";
                var hasQualityEpoch = false;
                await using (var reader = await schemaCommand.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        hasQualityEpoch |= string.Equals(
                            reader.GetString(1),
                            "quality_epoch",
                            StringComparison.OrdinalIgnoreCase);
                    }
                }

                Expect(hasQualityEpoch, $"{table} was not migrated with quality_epoch.");
            }

            await using (var historySchemaCommand = connection.CreateCommand())
            {
                historySchemaCommand.CommandText =
                    "PRAGMA table_info(\"history_backfill_files\");";
                var hasSequenceTrusted = false;
                await using var historySchemaReader =
                    await historySchemaCommand.ExecuteReaderAsync();
                while (await historySchemaReader.ReadAsync())
                {
                    hasSequenceTrusted |= string.Equals(
                        historySchemaReader.GetString(1),
                        "sequence_trusted",
                        StringComparison.OrdinalIgnoreCase);
                }

                Expect(
                    hasSequenceTrusted,
                    "Real v0 history_backfill_files shape was not migrated with sequence_trusted.");
            }

            await using var retainedCommand = connection.CreateCommand();
            retainedCommand.CommandText =
                """
                SELECT
                    (SELECT COUNT(*) FROM sessions),
                    (SELECT COUNT(*) FROM token_samples),
                    (SELECT COUNT(*) FROM quota_samples),
                    (SELECT COUNT(*) FROM collector_checkpoints),
                    (SELECT COUNT(*) FROM source_continuity_markers),
                    (SELECT COUNT(*) FROM history_backfill_files),
                    (SELECT COUNT(*) FROM history_backfill_issues),
                    (SELECT COUNT(*) FROM history_token_fingerprints),
                    (SELECT COUNT(*) FROM accounting_quality_epochs),
                    (SELECT COUNT(*) FROM sessions WHERE quality_epoch = 0),
                    (SELECT COUNT(*) FROM token_samples WHERE quality_epoch = 0),
                    (SELECT COUNT(*) FROM quota_samples WHERE quality_epoch = 0),
                    (SELECT COUNT(*) FROM collector_checkpoints WHERE quality_epoch = 0),
                    (SELECT COUNT(*) FROM source_continuity_markers WHERE quality_epoch = 0),
                    (SELECT COUNT(*) FROM history_backfill_files WHERE quality_epoch = 0),
                    (SELECT COUNT(*) FROM history_backfill_issues WHERE quality_epoch = 0),
                    (SELECT COUNT(*) FROM history_token_fingerprints WHERE quality_epoch = 0),
                    (SELECT sequence_trusted FROM history_backfill_files
                        WHERE source_path = 'legacy-history.jsonl'),
                    (SELECT COUNT(*) FROM history_backfill_files
                        WHERE replay_contract_version = 1),
                    (SELECT COUNT(*) FROM history_backfill_issues
                        WHERE replay_contract_version = 1),
                    (SELECT COUNT(*) FROM history_token_fingerprints
                        WHERE replay_contract_version = 1),
                    (SELECT COUNT(*) FROM history_backfill_files
                        WHERE replay_contract_version = 2),
                    (SELECT COUNT(*) FROM history_backfill_issues
                        WHERE replay_contract_version = 2),
                    (SELECT COUNT(*) FROM history_token_fingerprints
                        WHERE replay_contract_version = 2);
                """;
            await using var retainedReader = await retainedCommand.ExecuteReaderAsync();
            await retainedReader.ReadAsync();
            var expectedCounts = new long[]
            {
                1, 3, 1, 1, 1, 1, 1, 1, 3, 1, 3, 1, 0, 1, 1, 1, 1, 0,
                1, 1, 1, 0, 0, 0
            };
            for (var index = 0; index < expectedCounts.Length; index++)
            {
                Expect(
                    retainedReader.GetInt64(index) == expectedCounts[index],
                    $"Migration retention column {index} expected {expectedCounts[index]} "
                    + $"but saw {retainedReader.GetInt64(index)}.");
            }

            await retainedReader.DisposeAsync();
            await using var shadowEpochCommand = connection.CreateCommand();
            shadowEpochCommand.CommandText =
                """
                SELECT COUNT(*)
                FROM accounting_quality_epochs
                WHERE epoch = 2
                  AND contract = 'tokenscope-canonical-metering-v3'
                  AND activated_at IS NULL;
                """;
            Expect(
                Convert.ToInt64(await shadowEpochCommand.ExecuteScalarAsync()) == 1,
                "The additive canonical metering epoch was missing or activated during migration.");
        }

        var migratedOverview = await repository.GetOverviewAsync();
        Expect(migratedOverview.Codex.IndexedSessions == 0, "Legacy session remained visible.");
        Expect(migratedOverview.Codex.ActiveSessionCount == 0, "Legacy session remained active.");
        Expect(
            migratedOverview.Codex.TotalIndexedTokens == 0,
            "Legacy 21.4B session total remained visible.");
        Expect(
            migratedOverview.Codex.ExactDeltaTokensToday == 0,
            "Legacy exact deltas remained visible.");
        Expect(migratedOverview.Codex.QuotaUsedPercent is null, "Legacy quota remained visible.");
        Expect(migratedOverview.ActiveSessions.Count == 0, "Legacy session list was not isolated.");
        Expect(migratedOverview.RecentHistory.Count == 0, "Legacy history was not isolated.");
        Expect(
            (await repository.GetSessionActivityDaysAsync()).Count == 0,
            "Legacy activity heatmap was not isolated.");
        Expect(
            await repository.GetSessionSourcePathAsync("codex", "legacy-session") is null,
            "Legacy session source path remained visible.");
        Expect(
            await repository.GetLatestTokenTotalAsync("codex", "legacy-session", now) is null,
            "Legacy token anchor remained visible.");
        var replayCheckpoint = await repository.GetCheckpointAsync("legacy-session.jsonl");
        Expect(
            replayCheckpoint?.ByteOffset == 123
            && replayCheckpoint.FileLength == 456
            && replayCheckpoint.PendingReason == "legacy-pending",
            "Schema-v4 migration overwrote an existing legacy pending state or source progress.");
        Expect(
            await repository.GetSourceContinuityMarkerAsync("history", "legacy-history.jsonl") is null,
            "Legacy continuity marker remained visible.");
        Expect(
            (await repository.FindSourceContinuityMarkersAsync(
                "history",
                64,
                "legacy-fingerprint")).Count == 0,
            "Legacy continuity marker remained searchable.");
        Expect(
            (await repository.GetHistoryBackfillCheckpointsAsync()).Count == 0,
            "Legacy history checkpoint remained visible.");
        Expect(
            (await repository.GetHistoryTokenFingerprintsAsync("legacy-history.jsonl")).Count == 0,
            "Legacy history fingerprints remained visible.");
        var migratedAnalytics = await repository.GetUsageAnalyticsAsync();
        Expect(migratedAnalytics.Projects.Count == 0, "Legacy project analytics remained visible.");
        Expect(migratedAnalytics.Models.Count == 0, "Legacy model analytics remained visible.");
        Expect(
            migratedAnalytics.AttributionPolicy.IndexedTokenTotal.Contains(
                "all-time non-baseline exact deltas",
                StringComparison.OrdinalIgnoreCase),
            "Usage policy did not describe indexed totals as exact deltas.");
        Expect(
            migratedAnalytics.AttributionPolicy.ObservedDistinctCallIds.Contains(
                "quality epoch",
                StringComparison.OrdinalIgnoreCase),
            "Usage policy did not disclose tool/message quality isolation.");
        var qualityDiagnostic = (await repository.GetDiagnosticsAsync())
            .SingleOrDefault(item => item.SourceId == "codex-accounting-quality");
        Expect(qualityDiagnostic is not null, "Accounting quality diagnostic was not written.");
        Expect(
            qualityDiagnostic!.Message.Contains("Legacy rows", StringComparison.OrdinalIgnoreCase),
            "Accounting quality diagnostic did not disclose retained legacy rows.");
        Expect(
            qualityDiagnostic.Message.Contains("tool", StringComparison.OrdinalIgnoreCase)
            && qualityDiagnostic.Message.Contains("message", StringComparison.OrdinalIgnoreCase),
            "Accounting quality diagnostic did not disclose isolated observations.");
        Expect(
            qualityDiagnostic.Message.Contains(
                "independently keyed",
                StringComparison.OrdinalIgnoreCase)
            && qualityDiagnostic.Message.Contains(
                "only the canonical row",
                StringComparison.OrdinalIgnoreCase),
            "Accounting quality diagnostic did not disclose canonical/legacy retention limits.");

        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = "legacy-session",
                SourcePath = "current-session.jsonl",
                LastEventAt = now,
                TotalUsage = new TokenUsage(100, 0, 0, 0, 0, 100),
                Coverage = "tail_snapshot",
                Provenance = ProvenanceGrade.LocalExact
            });
        var replacement = (await repository.GetSessionsAsync()).Single();
        Expect(replacement.TotalUsage.ReportedTotalTokens == 100, "Epoch upgrade kept the legacy total.");
        Expect(
            replacement.ProjectName?.StartsWith(
                "未归属 · ",
                StringComparison.Ordinal) == true
            && replacement.Project?.Source == ProjectIdentityResolver.UnknownSource,
            "Epoch upgrade did not replace the legacy project with explicit unknown attribution.");
        Expect(replacement.Model is null, "Epoch upgrade kept the legacy model.");
        Expect(replacement.ContextWindow is null, "Epoch upgrade kept the legacy context window.");
        Expect(replacement.Coverage == "tail_snapshot", "Epoch upgrade kept legacy coverage.");

        var newerAt = now.AddMinutes(1);
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = "legacy-session",
                SourcePath = "current-session.jsonl",
                ProjectPath = @"C:\current",
                ProjectName = "Current project",
                Model = "gpt-5.6",
                CliVersion = "current-cli",
                StartedAt = now.AddMinutes(-20),
                LastEventAt = newerAt,
                TotalUsage = new TokenUsage(300, 0, 0, 0, 0, 300),
                LastUsage = new TokenUsage(30, 0, 0, 0, 0, 30),
                ContextWindow = 200000,
                Coverage = "full",
                Provenance = ProvenanceGrade.LocalExact
            });
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = "legacy-session",
                SourcePath = "out-of-order-session.jsonl",
                ProjectPath = @"C:\stale",
                ProjectName = "Stale project",
                Model = "stale-model",
                CliVersion = "stale-cli",
                LastEventAt = now.AddMinutes(-1),
                TotalUsage = new TokenUsage(200, 0, 0, 0, 0, 200),
                Coverage = "tail_snapshot",
                Provenance = ProvenanceGrade.DerivedEstimate
            });
        var monotonic = (await repository.GetSessionsAsync()).Single();
        Expect(monotonic.TotalUsage.ReportedTotalTokens == 300, "Same-epoch upsert regressed total.");
        Expect(monotonic.LastEventAt == newerAt, "Same-epoch upsert regressed last event time.");
        Expect(monotonic.ProjectPath == @"C:\current", "Same-epoch upsert regressed project path.");
        Expect(monotonic.ProjectName == "Current project", "Same-epoch upsert erased project metadata.");
        Expect(monotonic.Model == "gpt-5.6", "Same-epoch upsert erased model metadata.");
        Expect(monotonic.ContextWindow == 200000, "Same-epoch upsert erased context window.");
        Expect(monotonic.Coverage == "full", "Same-epoch upsert regressed full coverage.");
        Expect(
            monotonic.Provenance == ProvenanceGrade.LocalExact,
            "Older same-epoch upsert downgraded session provenance.");
        Expect(
            await repository.GetSessionSourcePathAsync("codex", "legacy-session")
                == "current-session.jsonl",
            "Older same-epoch upsert replaced the canonical session source.");
        await using (var metadataConnection = new SqliteConnection(connectionString))
        {
            await metadataConnection.OpenAsync();
            await using var metadataCommand = metadataConnection.CreateCommand();
            metadataCommand.CommandText =
                """
                SELECT cli_version
                FROM sessions
                WHERE provider = 'codex'
                  AND session_id = 'legacy-session';
                """;
            Expect(
                (string?)await metadataCommand.ExecuteScalarAsync() == "current-cli",
                "Older same-epoch upsert regressed CLI metadata.");
        }

        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = "legacy-session",
                SourcePath = "current-session.jsonl",
                LastEventAt = newerAt,
                TotalUsage = new TokenUsage(300, 0, 0, 0, 0, 300),
                Coverage = "full",
                Provenance = ProvenanceGrade.DerivedEstimate
            });
        Expect(
            (await repository.GetSessionsAsync()).Single().Provenance
                == ProvenanceGrade.LocalExact,
            "Equal-time same-epoch upsert downgraded LocalExact provenance.");

        var replacementBaseline = new TokenSample(
            "legacy-exact",
            "codex",
            "legacy-session",
            now,
            new TokenUsage(10, 0, 0, 0, 0, 10),
            null,
            true,
            ProvenanceGrade.LocalExact);
        Expect(
            await repository.InsertTokenSampleAsync(replacementBaseline),
            "Higher quality epoch did not replace a legacy exact token row.");
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(item => item.TotalTokens) == 0,
            "Epoch-upgraded baseline was incorrectly counted as exact.");

        var replacementExact = DeltaSampleForSession(
            "legacy-baseline",
            "legacy-session",
            now,
            25);
        Expect(
            await repository.InsertTokenSampleAsync(replacementExact),
            "Higher quality epoch did not replace a legacy baseline token row.");
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(item => item.TotalTokens) == 25,
            "Epoch-upgraded exact token row was not counted.");
        Expect(
            !await repository.InsertTokenSampleAsync(replacementExact with
            {
                Total = new TokenUsage(1, 0, 0, 0, 0, 1),
                Delta = null,
                IsBaseline = true
            }),
            "Same-epoch exact token row was downgraded to baseline.");
        Expect(
            (await repository.GetHistoryAsync(24)).Sum(item => item.TotalTokens) == 25,
            "Same-epoch baseline attempt changed exact history.");
        // D-02: the 25-token legacy-session delta has no paired response
        // or model event. The later gpt-5.6 session label cannot backfill it.
        var beforeOrphan = await repository.GetUsageAnalyticsAsync();
        Expect(
            beforeOrphan.Models is [{ Key: "(unattributed-model)", PeriodExactDeltaTokens: 25 }],
            "The 25-token replacement must remain unattributed without event-time evidence.");
        Expect(
            await repository.InsertTokenSampleAsync(
                DeltaSampleForSession(
                    "current-orphan",
                    "current-orphan-session",
                    now,
                    5)),
            "Current exact sample without session metadata was not inserted.");
        var currentAnalytics = await repository.GetUsageAnalyticsAsync();
        Expect(
            currentAnalytics.Projects.Single(
                item => item.Key.StartsWith("unknown:", StringComparison.Ordinal)
                        && item.Project?.DisplayName
                        == ProjectIdentityResolver.UnattributedDisplayName
                        && item.Project.Source == ProjectIdentityResolver.UnknownSource)
                .PeriodExactDeltaTokens == 5,
            "Project analytics dropped current exact usage without session metadata.");
        // The orphan also lacks model evidence: 25 + 5, not just the
        // orphan's 5. Baselines and retained epoch-0 rows contribute nothing.
        Expect(
            currentAnalytics.Models is [{ Key: "(unattributed-model)", PeriodExactDeltaTokens: 30 }],
            "Expected exactly 30 unattributed tokens: 25 from the replacement and 5 from the orphan.");

        await repository.InsertQuotaSampleAsync(
            "legacy-quota",
            "codex",
            "legacy-session",
            now,
            new QuotaWindow(
                "primary",
                42,
                300,
                now.AddHours(2),
                "pro",
                ProvenanceGrade.OfficialLive));
        var currentOverview = await repository.GetOverviewAsync();
        Expect(currentOverview.Codex.IndexedSessions == 1, "Current session was not visible.");
        Expect(currentOverview.Codex.TotalIndexedTokens == 30, "Current exact indexed total was wrong.");
        Expect(
            currentOverview.Codex.CumulativeSnapshotTokens == 300,
            "Current cumulative snapshot diagnostic was wrong.");
        Expect(currentOverview.Codex.ExactDeltaTokensToday == 30, "Current exact today total was wrong.");
        Expect(currentOverview.Codex.QuotaUsedPercent == 42, "Current quota did not replace legacy quota.");

        await repository.UpsertCheckpointAsync(
            new CollectorCheckpoint(
                "legacy-session.jsonl",
                9,
                10,
                now,
                null,
                now));
        Expect(
            (await repository.GetCheckpointAsync("legacy-session.jsonl"))?.ByteOffset == 9,
            "Current checkpoint did not replace legacy checkpoint.");
        await repository.UpsertSourceContinuityMarkerAsync(
            new SourceContinuityMarker(
                "history",
                "legacy-history.jsonl",
                96,
                "current-fingerprint",
                now));
        Expect(
            (await repository.GetSourceContinuityMarkerAsync(
                "history",
                "legacy-history.jsonl"))?.Fingerprint == "current-fingerprint",
            "Current continuity marker did not replace legacy marker.");
        await repository.UpsertHistoryBackfillCheckpointAsync(
            new HistoryBackfillCheckpoint(
                "legacy-history.jsonl",
                256,
                1024,
                now,
                "complete",
                null,
                "legacy-session",
                new TokenUsage(25, 0, 0, 0, 0, 25),
                true,
                4,
                3,
                0,
                0,
                now,
                now));
        var currentHistoryCheckpoint =
            (await repository.GetHistoryBackfillCheckpointsAsync())["legacy-history.jsonl"];
        Expect(
            currentHistoryCheckpoint.ByteOffset == 256,
            "Current history checkpoint did not replace legacy checkpoint.");
        Expect(
            currentHistoryCheckpoint.SequenceTrusted,
            "Current history checkpoint did not persist a trusted sequence.");
        await repository.RecordHistoryBackfillIssueAsync(
            new HistoryBackfillIssue(
                "legacy-history.jsonl",
                128,
                "legacy-kind",
                "current issue",
                now));
        await repository.UpsertHistoryTokenFingerprintsAsync(
            new[]
            {
                new HistoryTokenFingerprint(
                    "legacy-history.jsonl",
                    1,
                    new TokenUsage(25, 0, 0, 0, 0, 25),
                    new TokenUsage(25, 0, 0, 0, 0, 25),
                    200000)
            });
        Expect(
            (await repository.GetHistoryTokenFingerprintsAsync("legacy-history.jsonl"))
                .Single().Total.ReportedTotalTokens == 25,
            "Current history fingerprint did not replace legacy fingerprint.");

        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var finalCommand = connection.CreateCommand();
            finalCommand.CommandText =
                """
                SELECT
                    (SELECT COUNT(*) FROM sessions),
                    (SELECT COUNT(*) FROM token_samples),
                    (SELECT COUNT(*) FROM quota_samples),
                    (SELECT COUNT(*) FROM collector_checkpoints),
                    (SELECT COUNT(*) FROM source_continuity_markers),
                    (SELECT COUNT(*) FROM history_backfill_files),
                    (SELECT COUNT(*) FROM history_backfill_issues),
                    (SELECT COUNT(*) FROM history_token_fingerprints),
                    (SELECT quality_epoch FROM sessions WHERE session_id = 'legacy-session'),
                    (SELECT COUNT(*) FROM token_samples WHERE quality_epoch = 0),
                    (SELECT quality_epoch FROM quota_samples WHERE event_key = 'legacy-quota'),
                    (SELECT quality_epoch FROM collector_checkpoints
                        WHERE source_path = 'legacy-session.jsonl'),
                    (SELECT quality_epoch FROM source_continuity_markers
                        WHERE source_path = 'legacy-history.jsonl'),
                    (SELECT quality_epoch FROM history_backfill_files
                        WHERE source_path = 'legacy-history.jsonl'
                          AND replay_contract_version = 2),
                    (SELECT quality_epoch FROM history_backfill_issues
                        WHERE source_path = 'legacy-history.jsonl'
                          AND replay_contract_version = 2),
                    (SELECT quality_epoch FROM history_token_fingerprints
                        WHERE source_path = 'legacy-history.jsonl'
                          AND replay_contract_version = 2);
                """;
            await using var finalReader = await finalCommand.ExecuteReaderAsync();
            await finalReader.ReadAsync();
            var expectedCountsAndEpochs = new long[]
            {
                1, 5, 1, 1, 1, 2, 2, 2, 1, 2, 1, 1, 1, 1, 1, 1
            };
            for (var index = 0; index < expectedCountsAndEpochs.Length; index++)
            {
                Expect(
                    finalReader.GetInt64(index) == expectedCountsAndEpochs[index],
                    $"Quality upgrade result column {index} expected "
                    + $"{expectedCountsAndEpochs[index]} but saw {finalReader.GetInt64(index)}.");
            }
        }
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task FailedV0MigrationRollsBackAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "failed-v0-migration.db");
    var connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Pooling = false
    }.ToString();

    try
    {
        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE token_samples (
                    event_key TEXT PRIMARY KEY,
                    provider TEXT NOT NULL,
                    session_id TEXT NOT NULL,
                    observed_at TEXT NOT NULL
                );
                PRAGMA user_version = 0;
                """;
            await command.ExecuteNonQueryAsync();
        }

        var repository = new TelemetryRepository(databasePath);
        await ExpectThrowsAsync<SqliteException>(() => repository.InitializeAsync());

        await using var verified = new SqliteConnection(connectionString);
        await verified.OpenAsync();
        await using (var versionCommand = verified.CreateCommand())
        {
            versionCommand.CommandText = "PRAGMA user_version;";
            Expect(
                Convert.ToInt32(await versionCommand.ExecuteScalarAsync()) == 0,
                "Failed migration advanced user_version.");
        }

        await using (var schemaCommand = verified.CreateCommand())
        {
            schemaCommand.CommandText = "PRAGMA table_info(\"token_samples\");";
            var hasQualityEpoch = false;
            await using var reader = await schemaCommand.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                hasQualityEpoch |= string.Equals(
                    reader.GetString(1),
                    "quality_epoch",
                    StringComparison.OrdinalIgnoreCase);
            }

            Expect(
                !hasQualityEpoch,
                "Failed migration retained a quality_epoch column from the rolled-back transaction.");
        }

        await using (var tableCommand = verified.CreateCommand())
        {
            tableCommand.CommandText =
                """
                SELECT COUNT(*)
                FROM sqlite_master
                WHERE type = 'table'
                  AND name = 'accounting_quality_epochs';
                """;
            Expect(
                Convert.ToInt32(await tableCommand.ExecuteScalarAsync()) == 0,
                "Failed migration retained a table created inside the rolled-back transaction.");
        }
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task PurgeContentUpdatesStorageAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var now = DateTimeOffset.UtcNow;
    Expect(
        await fixture.Repository.InsertMessageAsync(
            new MessageObservation(
                "message-alpha",
                "codex",
                "session-content",
                now.AddMinutes(-2),
                "user",
                "purgeproofalpha retained before deletion",
                @"C:\fixture")),
        "First fixture message was not inserted.");
    Expect(
        await fixture.Repository.InsertMessageAsync(
            new MessageObservation(
                "message-beta",
                "codex",
                "session-content",
                now.AddMinutes(-1),
                "assistant",
                "purgeproofbeta retained before deletion",
                @"C:\fixture")),
        "Second fixture message was not inserted.");

    var before = await fixture.Repository.GetContentStorageSnapshotAsync();
    var hitsBefore = await fixture.Repository.SearchMessagesAsync("purgeproofalpha");
    Expect(before.MessageCount == 2, "Storage stats did not count inserted messages.");
    Expect(before.OldestMessageAt is not null, "Storage stats omitted the oldest timestamp.");
    Expect(before.NewestMessageAt is not null, "Storage stats omitted the newest timestamp.");
    Expect(before.DatabaseBytes > 0, "Storage stats did not report database bytes.");
    Expect(hitsBefore.Count == 1, "FTS did not index the fixture message.");

    var deleted = await fixture.Repository.PurgeMessageContentAsync();
    var hitsAfter = await fixture.Repository.SearchMessagesAsync("purgeproofalpha");
    var after = await fixture.Repository.GetContentStorageSnapshotAsync();
    Expect(deleted == 2, $"Purge reported {deleted} rows instead of 2.");
    Expect(await fixture.Repository.CountAsync("messages") == 0, "Message rows survived purge.");
    Expect(hitsAfter.Count == 0, "FTS still returned deleted message content.");
    Expect(after.MessageCount == 0, "Storage stats retained the purged message count.");
    Expect(after.OldestMessageAt is null, "Storage stats retained a purged oldest timestamp.");
    Expect(after.NewestMessageAt is null, "Storage stats retained a purged newest timestamp.");
    Expect(after.DatabaseBytes > 0, "Storage stats lost the database size after purge.");
    Expect(after.WalBytes >= 0, "Storage stats returned an invalid WAL size.");
}

static async Task SearchHandlesChineseAndMalformedInputAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    await fixture.Repository.InsertMessageAsync(
        new MessageObservation(
            "message-chinese",
            "codex",
            "session-search",
            DateTimeOffset.UtcNow,
            "user",
            "这是一个中文仪表盘搜索功能测试",
            @"C:\fixture"));

    var chinese = await fixture.Repository.SearchMessagesAsync("中文仪表盘");
    var malformed = await fixture.Repository.SearchMessagesAsync("\" OR NEAR(");
    Expect(chinese.Count == 1, "Chinese substring search did not find the stored prompt.");
    Expect(malformed.Count == 0, "Malformed FTS syntax was interpreted as an operator query.");
}

static async Task ObservationEpochUpgradeIsIsolatedAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var now = DateTimeOffset.UtcNow;
    const string sessionId = "epoch-observation-session";
    const string toolEventKey = "epoch-tool-event";
    const string messageEventKey = "epoch-message-event";
    const string legacyToolName = "legacy_epoch_tool";
    const string currentToolName = "current_epoch_tool";
    const string legacyMessage = "legacyepochmessage";
    const string currentMessage = "currentepochmessage";
    await fixture.Repository.UpsertSessionAsync(
        CreateSession(sessionId, now, "Epoch project"));

    var databasePath = Path.Combine(fixture.Root, "spec.db");
    await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
    {
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO tool_events (
                event_key, provider, session_id, observed_at, tool_name,
                tool_namespace, call_id, duration_ms, project_path, quality_epoch
            ) VALUES (
                $tool_event_key, 'codex', $session_id, $observed_at, $legacy_tool,
                'functions', 'legacy-call', NULL, 'C:\legacy', 0
            );
            INSERT INTO messages (
                event_key, provider, session_id, observed_at, role, content,
                project_path, quality_epoch
            ) VALUES (
                $message_event_key, 'codex', $session_id, $observed_at, 'user',
                $legacy_message, 'C:\legacy', 0
            );
            """;
        command.Parameters.AddWithValue("$tool_event_key", toolEventKey);
        command.Parameters.AddWithValue("$message_event_key", messageEventKey);
        command.Parameters.AddWithValue("$session_id", sessionId);
        command.Parameters.AddWithValue("$observed_at", now.UtcDateTime.ToString("O"));
        command.Parameters.AddWithValue("$legacy_tool", legacyToolName);
        command.Parameters.AddWithValue("$legacy_message", legacyMessage);
        await command.ExecuteNonQueryAsync();
    }

    Expect(
        (await fixture.Repository.GetTopToolsAsync(20)).All(item => item.ToolName != legacyToolName),
        "A legacy-epoch tool polluted the current top-tools view.");
    Expect(
        (await fixture.Repository.SearchMessagesAsync(legacyMessage)).Count == 0,
        "A legacy-epoch message polluted current search.");
    Expect(
        (await fixture.Repository.GetSessionsAsync(10, includeDerivedTitle: true))
            .Single(item => item.SessionId == sessionId)
            .DerivedTitle is null,
        "A legacy-epoch message polluted the derived session title.");

    Expect(
        await fixture.Repository.InsertToolObservationAsync(
            new ToolObservation(
                toolEventKey,
                "codex",
                sessionId,
                now.AddSeconds(1),
                currentToolName,
                "functions",
                "current-call",
                null,
                @"C:\current")),
        "A current tool observation did not upgrade a legacy same-key row.");
    Expect(
        await fixture.Repository.InsertMessageAsync(
            new MessageObservation(
                messageEventKey,
                "codex",
                sessionId,
                now.AddSeconds(1),
                "user",
                currentMessage,
                @"C:\current")),
        "A current message observation did not upgrade a legacy same-key row.");

    var topTools = await fixture.Repository.GetTopToolsAsync(20);
    Expect(
        topTools.Any(item => item.ToolName == currentToolName)
        && topTools.All(item => item.ToolName != legacyToolName),
        "The upgraded tool row did not replace legacy metadata.");
    Expect(
        (await fixture.Repository.SearchMessagesAsync(currentMessage)).Count == 1
        && (await fixture.Repository.SearchMessagesAsync(legacyMessage)).Count == 0,
        "The upgraded message did not replace the legacy FTS/search value.");
    var titled = (await fixture.Repository.GetSessionsAsync(10, includeDerivedTitle: true))
        .Single(item => item.SessionId == sessionId);
    Expect(
        titled.DerivedTitle == currentMessage,
        "The upgraded current message was not eligible for the session title.");

    await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
    {
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                (SELECT COUNT(*) FROM tool_events
                 WHERE event_key = $tool_event_key
                   AND quality_epoch = $quality_epoch
                   AND tool_name = $current_tool),
                (SELECT COUNT(*) FROM messages
                 WHERE event_key = $message_event_key
                   AND quality_epoch = $quality_epoch
                   AND content = $current_message);
            """;
        command.Parameters.AddWithValue("$tool_event_key", toolEventKey);
        command.Parameters.AddWithValue("$message_event_key", messageEventKey);
        command.Parameters.AddWithValue("$quality_epoch", TelemetryRepository.CurrentQualityEpoch);
        command.Parameters.AddWithValue("$current_tool", currentToolName);
        command.Parameters.AddWithValue("$current_message", currentMessage);
        await using var reader = await command.ExecuteReaderAsync();
        Expect(
            await reader.ReadAsync() && reader.GetInt64(0) == 1 && reader.GetInt64(1) == 1,
            "Same-key epoch upgrade duplicated a row or retained the old epoch.");
    }
}

static async Task SessionTitlesAreDerivedSafelyAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var now = DateTimeOffset.UtcNow;
    await fixture.Repository.UpsertSessionAsync(
        CreateSession("title-english", now, "English project"));
    await fixture.Repository.UpsertSessionAsync(
        CreateSession("title-chinese", now.AddSeconds(-1), "中文项目"));
    await fixture.Repository.UpsertSessionAsync(
        CreateSession("title-long", now.AddSeconds(-2), "Long project"));
    await fixture.Repository.UpsertSessionAsync(
        CreateSession("title-injected-next", now.AddSeconds(-3), "Injected project"));
    await fixture.Repository.UpsertSessionAsync(
        CreateSession("title-injected-tail", now.AddSeconds(-4), "Tail project"));
    await fixture.Repository.UpsertSessionAsync(
        CreateSession("title-injected-only", now.AddSeconds(-5), "Context-only project"));
    await fixture.Repository.UpsertSessionAsync(
        CreateSession("title-path-question", now.AddSeconds(-6), "Path project"));
    await fixture.Repository.UpsertSessionAsync(
        CreateSession("title-unknown-envelope", now.AddSeconds(-7), "Unknown project"));
    await fixture.Repository.UpsertSessionAsync(
        CreateSession("title-incomplete-envelope", now.AddSeconds(-8), "Incomplete project"));
    await fixture.Repository.UpsertSessionAsync(
        CreateSession("title-files-request", now.AddSeconds(-9), "Files project"));
    await fixture.Repository.UpsertSessionAsync(
        CreateSession("title-files-only", now.AddSeconds(-10), "Files-only project"));

    const string injectedContext =
        """
        # AGENTS.md instructions for C:\workspace\Injected project

        <INSTRUCTIONS>
        Keep generated artifacts traceable.
        </INSTRUCTIONS>
        <environment_context>
          <cwd>C:\workspace\Injected project</cwd>
          <shell>powershell</shell>
        </environment_context>
        """;

    var observations = new[]
    {
        new MessageObservation(
            "title-assistant",
            "codex",
            "title-english",
            now.AddMinutes(-9),
            "assistant",
            "Assistant text must never become a title",
            @"C:\fixture"),
        new MessageObservation(
            "title-system",
            "codex",
            "title-english",
            now.AddMinutes(-8),
            "system",
            "System text must never become a title",
            @"C:\fixture"),
        new MessageObservation(
            "title-developer",
            "codex",
            "title-english",
            now.AddMinutes(-7),
            "developer",
            "Developer text must never become a title",
            @"C:\fixture"),
        new MessageObservation(
            "title-tool",
            "codex",
            "title-english",
            now.AddMinutes(-6),
            "tool",
            "Tool text must never become a title",
            @"C:\fixture"),
        new MessageObservation(
            "title-blank-user",
            "codex",
            "title-english",
            now.AddMinutes(-5),
            "user",
            " \t\r\n　 ",
            @"C:\fixture"),
        new MessageObservation(
            "title-first-user",
            "codex",
            "title-english",
            now.AddMinutes(-4),
            "user",
            "\r\n  Build   a\tbeautiful token dashboard  \r\nIgnore this second line",
            @"C:\fixture"),
        new MessageObservation(
            "title-later-user",
            "codex",
            "title-english",
            now.AddMinutes(-3),
            "user",
            "A later user message must not replace the first",
            @"C:\fixture"),
        new MessageObservation(
            "title-chinese-user",
            "codex",
            "title-chinese",
            now.AddMinutes(-2),
            "user",
            "\n\t制作　一个   美观的 Codex 仪表盘\n第二行不应进入标题",
            @"C:\fixture"),
        new MessageObservation(
            "title-long-user",
            "codex",
            "title-long",
            now.AddMinutes(-1),
            "user",
            new string('界', 65),
            @"C:\fixture"),
        new MessageObservation(
            "title-injected-next-context",
            "codex",
            "title-injected-next",
            now.AddMinutes(-12),
            "user",
            injectedContext,
            @"C:\fixture"),
        new MessageObservation(
            "title-injected-next-request",
            "codex",
            "title-injected-next",
            now.AddMinutes(-11),
            "user",
            "Build the real session title",
            @"C:\fixture"),
        new MessageObservation(
            "title-injected-tail-request",
            "codex",
            "title-injected-tail",
            now.AddMinutes(-10),
            "user",
            injectedContext + "\r\n\r\nSeparate titles from projects\r\nIgnore this second line",
            @"C:\fixture"),
        new MessageObservation(
            "title-injected-only-context",
            "codex",
            "title-injected-only",
            now.AddMinutes(-9),
            "user",
            """
            <INSTRUCTIONS>
            Keep this synthetic context out of the title.
            </INSTRUCTIONS>
            <environment_context>
              <cwd>C:\workspace\Context-only project</cwd>
            </environment_context>
            """,
            @"C:\fixture"),
        new MessageObservation(
            "title-path-question-user",
            "codex",
            "title-path-question",
            now.AddMinutes(-8),
            "user",
            @"How should I handle C:\workspace\AGENTS.md in this project?",
            @"C:\fixture"),
        new MessageObservation(
            "title-unknown-envelope-user",
            "codex",
            "title-unknown-envelope",
            now.AddMinutes(-7),
            "user",
            "<request>Keep this ordinary XML user prompt</request>",
            @"C:\fixture"),
        new MessageObservation(
            "title-incomplete-envelope-user",
            "codex",
            "title-incomplete-envelope",
            now.AddMinutes(-6),
            "user",
            "<environment_context>\r\nThis incomplete block is user text",
            @"C:\fixture"),
        new MessageObservation(
            "title-files-request-user",
            "codex",
            "title-files-request",
            now.AddMinutes(-5),
            "user",
            """
            # Files mentioned by the user:

            ## fixture.txt

            Fixture attachment metadata.

            ## My request for Codex:

            Use the official conversation name
            """,
            @"C:\fixture"),
        new MessageObservation(
            "title-files-only-user",
            "codex",
            "title-files-only",
            now.AddMinutes(-4),
            "user",
            """
            # Files mentioned by the user:

            ## fixture.txt

            Fixture attachment metadata.

            ## My request for Codex:

            """,
            @"C:\fixture")
    };
    foreach (var observation in observations)
    {
        Expect(
            await fixture.Repository.InsertMessageAsync(observation),
            $"Message fixture {observation.EventKey} was not inserted.");
    }

    var sessions = await fixture.Repository.GetSessionsAsync(
        20,
        includeDerivedTitle: true);
    var english = sessions.Single(static session => session.SessionId == "title-english");
    var chinese = sessions.Single(static session => session.SessionId == "title-chinese");
    var longTitle = sessions.Single(static session => session.SessionId == "title-long");
    var injectedNext = sessions.Single(
        static session => session.SessionId == "title-injected-next");
    var injectedTail = sessions.Single(
        static session => session.SessionId == "title-injected-tail");
    var injectedOnly = sessions.Single(
        static session => session.SessionId == "title-injected-only");
    var pathQuestion = sessions.Single(
        static session => session.SessionId == "title-path-question");
    var unknownEnvelope = sessions.Single(
        static session => session.SessionId == "title-unknown-envelope");
    var incompleteEnvelope = sessions.Single(
        static session => session.SessionId == "title-incomplete-envelope");
    var filesRequest = sessions.Single(
        static session => session.SessionId == "title-files-request");
    var filesOnly = sessions.Single(
        static session => session.SessionId == "title-files-only");

    Expect(
        english.DerivedTitle == "Build a beautiful token dashboard",
        $"Unexpected English derived title: {english.DerivedTitle}");
    Expect(
        english.TitleProvenance == "derived",
        "Derived title provenance was not explicit.");
    Expect(
        chinese.DerivedTitle == "制作 一个 美观的 Codex 仪表盘",
        $"Unexpected Chinese derived title: {chinese.DerivedTitle}");
    Expect(
        longTitle.DerivedTitle == new string('界', 60),
        "Derived title was not bounded to 60 characters.");
    Expect(
        injectedNext.DerivedTitle == "Build the real session title",
        $"The next real user request was not selected: {injectedNext.DerivedTitle}");
    Expect(
        injectedNext.DerivedTitle != injectedNext.ProjectName,
        "A project display name was used as the session title.");
    Expect(
        injectedTail.DerivedTitle == "Separate titles from projects",
        $"A request after injected context was not extracted: {injectedTail.DerivedTitle}");
    Expect(
        injectedOnly.DerivedTitle is null,
        "A context-only synthetic message produced a session title.");
    Expect(
        pathQuestion.DerivedTitle == @"How should I handle C:\workspace\AGENTS.md in this project?",
        "An ordinary user question containing an AGENTS.md path was filtered.");
    Expect(
        unknownEnvelope.DerivedTitle == "<request>Keep this ordinary XML user prompt</request>",
        "An unknown XML user envelope was filtered.");
    Expect(
        incompleteEnvelope.DerivedTitle == "<environment_context>",
        "An incomplete known envelope was filtered.");
    Expect(
        filesRequest.DerivedTitle == "Use the official conversation name",
        "The attached-files envelope replaced the actual user request title.");
    Expect(
        filesOnly.DerivedTitle is null,
        "An attached-files context-only message produced a duplicate synthetic title.");

    await using var planConnection = new SqliteConnection(
        new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(fixture.Root, "spec.db"),
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
    await planConnection.OpenAsync();
    await using var planCommand = planConnection.CreateCommand();
    planCommand.CommandText =
        """
        EXPLAIN QUERY PLAN
        SELECT content
        FROM messages INDEXED BY ix_messages_session_role_time
        WHERE provider = 'codex'
          AND session_id = 'title-english'
          AND role = 'user'
        ORDER BY observed_at, rowid
        LIMIT 1;
        """;
    var planDetails = new List<string>();
    await using var planReader = await planCommand.ExecuteReaderAsync();
    while (await planReader.ReadAsync())
    {
        planDetails.Add(planReader.GetString(3));
    }

    Expect(
        planDetails.Any(
            static detail => detail.Contains(
                "ix_messages_session_role_time",
                StringComparison.Ordinal)),
        "SQLite did not use the bounded session/role/time title index.");
}

static async Task CodexTitleIndexIsResilientAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var now = DateTimeOffset.UtcNow;
    const string firstId = "11111111-1111-4111-8111-111111111111";
    const string secondId = "22222222-2222-4222-8222-222222222222";
    await fixture.Repository.UpsertSessionAsync(
        CreateSession(firstId, now.AddMinutes(-2), "Title project"));
    await fixture.Repository.UpsertSessionAsync(
        CreateSession(secondId, now.AddMinutes(-1), "Title project"));
    await fixture.Repository.InsertTokenSampleAsync(
        DeltaSampleForSession("title-index-token", firstId, now, 73));
    var sessionCountBefore = await fixture.Repository.CountAsync("sessions");
    var tokenCountBefore = await fixture.Repository.CountAsync("token_samples");

    var indexPath = Path.Combine(fixture.Root, "session_index.jsonl");
    var missing = await new CodexSessionTitleIndex(
            fixture.Repository,
            indexPath)
        .RefreshAsync();
    Expect(
        missing.State == "missing"
        && !missing.ReachedCurrentEnd
        && !missing.SnapshotChanged,
        "A missing title source was not reported distinctly.");

    static string Entry(string id, string title, DateTimeOffset updatedAt)
    {
        return JsonSerializer.Serialize(
            new
            {
                id,
                thread_name = title,
                updated_at = updatedAt.UtcDateTime.ToString("O")
            });
    }

    var original = Entry(firstId, "Official title v1", now.AddMinutes(-10))
                   + "\n"
                   + Entry(firstId, "Stale appended title", now.AddMinutes(-20))
                   + "\n";
    await File.WriteAllTextAsync(indexPath, original);
    var index = new CodexSessionTitleIndex(fixture.Repository, indexPath);
    var initial = await index.RefreshAsync();
    Expect(
        initial.State == "healthy"
        && initial.ParsedLines == 2
        && !initial.PendingPartialLine
        && initial.ReachedCurrentEnd
        && initial.SnapshotChanged,
        "Initial title index refresh was not healthy.");
    var first = (await fixture.Repository.GetSessionsAsync(
            10,
            includeDerivedTitle: false))
        .Single(session => session.SessionId == firstId);
    Expect(
        first.DisplayTitle == "Official title v1"
        && first.DerivedTitle == "Official title v1"
        && first.TitleProvenance == "codex_session_index"
        && first.PromptPreview is null,
        "An older append replaced the latest official title or content gating hid metadata.");

    var renamed = Entry(firstId, "Official title v2", now.AddMinutes(-5));
    var second = Entry(secondId, "Second official title", now.AddMinutes(-4));
    var split = second.Length / 2;
    await File.AppendAllTextAsync(indexPath, renamed + "\n" + second[..split]);
    var partial = await index.RefreshAsync();
    Expect(
        partial.State == "healthy"
        && partial.PendingPartialLine
        && !partial.ReachedCurrentEnd
        && partial.SnapshotChanged,
        "A partial trailing line was not retained for a later refresh.");
    var partialSessions = await fixture.Repository.GetSessionsAsync(
        10,
        includeDerivedTitle: false);
    Expect(
        partialSessions.Single(session => session.SessionId == firstId).DisplayTitle
        == "Official title v2",
        "A completed rename was not applied before the partial line.");
    Expect(
        partialSessions.Single(session => session.SessionId == secondId).DisplayTitle
        is null,
        "A partial JSON line was published as a title.");

    await File.AppendAllTextAsync(indexPath, second[split..] + "\n");
    var completed = await index.RefreshAsync();
    Expect(
        completed.State == "healthy"
        && !completed.PendingPartialLine
        && completed.ReachedCurrentEnd
        && completed.SnapshotChanged,
        "Completing a partial title line did not recover.");
    Expect(
        (await fixture.Repository.GetSessionsAsync(
                10,
                includeDerivedTitle: false))
            .Single(session => session.SessionId == secondId)
            .DisplayTitle == "Second official title",
        "The completed partial line was not indexed.");

    await File.WriteAllTextAsync(
        indexPath,
        Entry(firstId, "Official title v3", now.AddMinutes(-3)) + "\n");
    var truncated = await index.RefreshAsync();
    var afterTruncation = await fixture.Repository.GetSessionsAsync(
        10,
        includeDerivedTitle: false);
    Expect(
        truncated.State == "healthy"
        && afterTruncation.Single(session => session.SessionId == firstId).DisplayTitle
        == "Official title v3"
        && afterTruncation.Single(session => session.SessionId == secondId).DisplayTitle
        is null,
        "A truncated/rebuilt title index did not atomically replace its old snapshot.");

    var originalWriteTime = File.GetLastWriteTimeUtc(indexPath);
    var sameLengthReplacement =
        Entry(firstId, "Official title r3", now.AddMinutes(-3)) + "\n";
    Expect(
        Encoding.UTF8.GetByteCount(sameLengthReplacement)
        == Encoding.UTF8.GetByteCount(
            Entry(firstId, "Official title v3", now.AddMinutes(-3)) + "\n"),
        "The same-length title rewrite fixture changed byte length.");
    var replacementPath = indexPath + ".replacement";
    await File.WriteAllTextAsync(replacementPath, sameLengthReplacement);
    File.SetLastWriteTimeUtc(replacementPath, originalWriteTime);
    File.Move(replacementPath, indexPath, overwrite: true);
    File.SetLastWriteTimeUtc(indexPath, originalWriteTime);

    var sameLengthRewrite = await index.RefreshAsync();
    var afterSameLengthRewrite = await fixture.Repository.GetSessionsAsync(
        10,
        includeDerivedTitle: false);
    Expect(
        sameLengthRewrite.State == "healthy"
        && sameLengthRewrite.ParsedLines == 1
        && sameLengthRewrite.SnapshotChanged
        && afterSameLengthRewrite
            .Single(session => session.SessionId == firstId)
            .DisplayTitle == "Official title r3",
        "A same-length atomic title-index replacement retained the old official title.");

    var largerReplacement =
        Entry(
            secondId,
            "Second official title from a larger replacement",
            now.AddMinutes(-2))
        + "\n"
        + Entry(
            secondId,
            "Second official title from a larger replacement, latest",
            now.AddMinutes(-1))
        + "\n";
    Expect(
        Encoding.UTF8.GetByteCount(largerReplacement)
        > Encoding.UTF8.GetByteCount(sameLengthReplacement),
        "The larger title-index replacement fixture is not larger than the committed snapshot.");
    await File.WriteAllTextAsync(replacementPath, largerReplacement);
    File.Move(replacementPath, indexPath, overwrite: true);

    var largerRewrite = await index.RefreshAsync();
    var afterLargerRewrite = await fixture.Repository.GetSessionsAsync(
        10,
        includeDerivedTitle: false);
    Expect(
        largerRewrite.State == "healthy"
        && largerRewrite.ParsedLines == 2
        && largerRewrite.ReachedCurrentEnd
        && largerRewrite.SnapshotChanged
        && afterLargerRewrite
            .Single(session => session.SessionId == firstId)
            .DisplayTitle is null
        && afterLargerRewrite
            .Single(session => session.SessionId == secondId)
            .DisplayTitle
            == "Second official title from a larger replacement, latest",
        "A larger atomic title-index replacement was mistaken for an append.");

    await using (var locked = new FileStream(
                     indexPath,
                     FileMode.Open,
                     FileAccess.ReadWrite,
                     FileShare.None))
    {
        var blocked = await index.RefreshAsync();
        Expect(
            blocked.State == "locked"
            && !blocked.SnapshotChanged,
            "An exclusively locked title source escaped as an exception.");
    }

    await File.AppendAllTextAsync(
        indexPath,
        Entry(firstId, "Official title v4", now.AddMinutes(-2)) + "\n");
    var recovered = await index.RefreshAsync();
    Expect(
        recovered.State == "healthy"
        && (await fixture.Repository.GetSessionsAsync(
                10,
                includeDerivedTitle: false))
            .Single(session => session.SessionId == firstId)
            .DisplayTitle == "Official title v4",
        "Title indexing did not recover after the source lock was released.");

    var deniedIndex = new CodexSessionTitleIndex(
        fixture.Repository,
        indexPath,
        _ => throw new UnauthorizedAccessException("fixture denial"));
    var denied = await deniedIndex.RefreshAsync();
    Expect(
        denied.State == "access_denied",
        "AccessDenied was not converted into a safe title-source state.");

    await fixture.Repository.SetSessionManualAliasAsync(
        "codex",
        firstId,
        "Local alias");
    await File.AppendAllTextAsync(
        indexPath,
        Entry(firstId, "Official title v5", now.AddMinutes(-1)) + "\n");
    await index.RefreshAsync();
    var aliased = (await fixture.Repository.GetSessionsAsync(
            10,
            includeDerivedTitle: false))
        .Single(session => session.SessionId == firstId);
    Expect(
        aliased.DisplayTitle == "Local alias"
        && aliased.DerivedTitle == "Local alias"
        && aliased.TitleProvenance == "manual_alias",
        "An official rename overwrote the local manual alias.");
    await fixture.Repository.SetSessionManualAliasAsync(
        "codex",
        firstId,
        null);
    var cleared = (await fixture.Repository.GetSessionsAsync(
            10,
            includeDerivedTitle: false))
        .Single(session => session.SessionId == firstId);
    Expect(
        cleared.DisplayTitle == "Official title v5"
        && cleared.TitleProvenance == "codex_session_index",
        "Clearing a manual alias did not reveal the latest official title.");

    await File.WriteAllTextAsync(indexPath, string.Empty);
    var emptySnapshot = await index.RefreshAsync();
    var afterEmptySnapshot = (await fixture.Repository.GetSessionsAsync(
            10,
            includeDerivedTitle: false))
        .Single(session => session.SessionId == firstId);
    Expect(
        emptySnapshot.State == "healthy"
        && emptySnapshot.ReachedCurrentEnd
        && emptySnapshot.SnapshotChanged
        && afterEmptySnapshot.DisplayTitle is null,
        "A valid empty title snapshot did not clear stale official titles.");
    var unchangedEmptySnapshot = await index.RefreshAsync();
    Expect(
        !unchangedEmptySnapshot.SnapshotChanged,
        "An unchanged empty title snapshot emitted a repeated change.");

    Expect(
        await fixture.Repository.CountAsync("sessions") == sessionCountBefore
        && await fixture.Repository.CountAsync("token_samples") == tokenCountBefore,
        "Title indexing or alias changes modified session/token accounting rows.");
}

static async Task CodexTitleIndexSkipsMalformedRowsAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var now = DateTimeOffset.UtcNow;
    const string firstId = "33333333-3333-4333-8333-333333333333";
    const string secondId = "44444444-4444-4444-8444-444444444444";
    await fixture.Repository.UpsertSessionAsync(
        CreateSession(firstId, now.AddMinutes(-2), "Malformed title project"));
    await fixture.Repository.UpsertSessionAsync(
        CreateSession(secondId, now.AddMinutes(-1), "Malformed title project"));
    await fixture.Repository.InsertTokenSampleAsync(
        DeltaSampleForSession("malformed-title-token", firstId, now, 41));
    var sessionCountBefore = await fixture.Repository.CountAsync("sessions");
    var tokenCountBefore = await fixture.Repository.CountAsync("token_samples");

    static string Entry(string id, string title, DateTimeOffset updatedAt)
    {
        return JsonSerializer.Serialize(
            new
            {
                id,
                thread_name = title,
                updated_at = updatedAt.UtcDateTime.ToString("O")
            });
    }

    var indexPath = Path.Combine(fixture.Root, "malformed-session-index.jsonl");
    var content =
        Entry(firstId, "Valid before malformed", now.AddMinutes(-2))
        + "\n{not-json}\n"
        + Entry(secondId, "Valid after malformed", now.AddMinutes(-1))
        + "\n";
    await File.WriteAllTextAsync(indexPath, content, Encoding.UTF8);

    var index = new CodexSessionTitleIndex(fixture.Repository, indexPath);
    var first = await index.RefreshAsync();
    var expectedLength = new FileInfo(indexPath).Length;
    Expect(
        first.State == "degraded"
        && first.ParsedLines == 2
        && first.ParseErrors == 1
        && first.ReachedCurrentEnd
        && first.ByteOffset == expectedLength,
        "Valid-malformed-valid title input did not publish valid rows and advance to EOF.");
    var sessions = await fixture.Repository.GetSessionsAsync(
        10,
        includeDerivedTitle: false);
    Expect(
        sessions.Single(item => item.SessionId == firstId).DisplayTitle
            == "Valid before malformed"
        && sessions.Single(item => item.SessionId == secondId).DisplayTitle
            == "Valid after malformed",
        "A malformed title row suppressed adjacent valid official titles.");

    var second = await index.RefreshAsync();
    Expect(
        second.State == "degraded"
        && second.ParsedLines == 0
        && second.ByteOffset == expectedLength
        && second.ReachedCurrentEnd,
        "An unchanged malformed title source was rescanned from the beginning.");
    Expect(
        await fixture.Repository.CountAsync("sessions") == sessionCountBefore
        && await fixture.Repository.CountAsync("token_samples") == tokenCountBefore,
        "Malformed-row title recovery modified session or token accounting.");
}

static async Task SessionTitleMaintenanceRunsWithoutDashboardAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var now = DateTimeOffset.UtcNow;
    const string firstId = "85858585-8585-4585-8585-858585858585";
    const string secondId = "96969696-9696-4696-8696-969696969696";
    await fixture.Repository.UpsertSessionAsync(
        CreateSession(firstId, now.AddMinutes(-2), "Runtime title project"));
    await fixture.Repository.UpsertSessionAsync(
        CreateSession(secondId, now.AddMinutes(-1), "Runtime title project"));

    static string Entry(
        string id,
        string title,
        DateTimeOffset updatedAt)
    {
        return JsonSerializer.Serialize(
                   new
                   {
                       id,
                       thread_name = title,
                       updated_at = updatedAt.UtcDateTime.ToString("O")
                   })
               + "\n";
    }

    var indexPath = Path.Combine(fixture.Root, "runtime-session-index.jsonl");
    await File.WriteAllTextAsync(
        indexPath,
        Entry(firstId, "Runtime first title", now.AddMinutes(-2)),
        Encoding.UTF8);
    await using var maintenance = new SessionTitleMaintenanceService(
        fixture.Repository,
        new CodexSessionTitleIndex(fixture.Repository, indexPath),
        TimeSpan.FromMilliseconds(25));
    await maintenance.StartAsync();

    async Task<SessionCatalogPage> WaitForCatalogAsync(
        Func<SessionCatalogPage, bool> condition,
        string failureMessage)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(3))
        {
            var page = await fixture.Repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 10,
                    TitleMode = "official"
                });
            if (condition(page))
            {
                return page;
            }

            await Task.Delay(20);
        }

        throw new InvalidOperationException(failureMessage);
    }

    await WaitForCatalogAsync(
        page => page.Items.Single(item => item.SessionId == firstId)
                    .OfficialTitle
                == "Runtime first title",
        "The independent session-title runtime did not import its initial title.");

    await File.AppendAllTextAsync(
        indexPath,
        Entry(secondId, "Runtime appended title", now.AddMinutes(-1)),
        Encoding.UTF8);
    await WaitForCatalogAsync(
        page => page.Items.Single(item => item.SessionId == secondId)
                    .OfficialTitle
                == "Runtime appended title",
        "The independent session-title runtime did not import an appended title.");

    var replacement =
        Entry(
            secondId,
            "Runtime atomic replacement latest title",
            now.AddMinutes(1))
        + Entry(
            secondId,
            "Runtime atomic replacement latest title, final",
            now.AddMinutes(2));
    var replacementPath = indexPath + ".replacement";
    await File.WriteAllTextAsync(
        replacementPath,
        replacement,
        Encoding.UTF8);
    File.Move(replacementPath, indexPath, overwrite: true);
    var replaced = await WaitForCatalogAsync(
        page =>
        {
            var first = page.Items.Single(item => item.SessionId == firstId);
            var second = page.Items.Single(item => item.SessionId == secondId);
            return first.OfficialTitle is null
                   && second.OfficialTitle
                   == "Runtime atomic replacement latest title, final";
        },
        "The independent session-title runtime did not atomically replace its snapshot.");
    Expect(
        replaced.Items.Count == 2,
        "Session-title maintenance changed the session catalog cardinality.");
    Expect(
        maintenance.LatestResult is
        {
            ReachedCurrentEnd: true,
            State: "healthy"
        },
        "The independent runtime did not expose its latest committed refresh snapshot.");
}

static async Task ForkTitlesDoNotInheritParentMessagesAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var now = DateTimeOffset.UtcNow;
    const string parentId = "title-parent-session";
    const string childId = "title-child-session";
    await fixture.Repository.UpsertSessionAsync(
        CreateSession(parentId, now.AddSeconds(-1), "Hierarchy project") with
        {
            SessionKind = "root"
        });
    await fixture.Repository.UpsertSessionAsync(
        CreateSession(childId, now, "Hierarchy project") with
        {
            ParentSessionId = parentId,
            SessionKind = "fork",
            AgentNickname = "child-worker",
            AgentRole = "explorer",
            AgentPath = "/root/child_worker",
            AgentDepth = 1,
            ThreadSource = "sub_agent"
        });
    await fixture.Repository.InsertMessageAsync(
        new MessageObservation(
            "title-parent-user",
            "codex",
            parentId,
            now.AddMinutes(-1),
            "user",
            "Parent-only title",
            @"C:\fixture"));

    var sessions = await fixture.Repository.GetSessionsAsync(
        10,
        includeDerivedTitle: true);
    var parent = sessions.Single(item => item.SessionId == parentId);
    var child = sessions.Single(item => item.SessionId == childId);
    Expect(parent.DerivedTitle == "Parent-only title", "Parent title fixture was not available.");
    Expect(
        child.DerivedTitle is null,
        "A fork without an owned user message inherited its parent's title.");
    Expect(
        child.AgentNickname == "child-worker"
        && child.AgentRole == "explorer"
        && child.SessionKind == "fork",
        "A title-less fork lost the safe identity fields needed for its UI fallback.");
}

static async Task SessionTitlesHonorDisableAndPurgeAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var now = DateTimeOffset.UtcNow;
    await fixture.Repository.UpsertSessionAsync(
        CreateSession("title-purge", now, "Purge project"));
    await fixture.Repository.InsertMessageAsync(
        new MessageObservation(
            "title-purge-user",
            "codex",
            "title-purge",
            now.AddMinutes(-1),
            "user",
            "This title must disappear with message retention",
            @"C:\fixture"));

    var disabled = await fixture.Repository.GetSessionsAsync();
    Expect(
        disabled.Single(static session => session.SessionId == "title-purge").DerivedTitle is null,
        "The default low-overhead query unexpectedly returned a title.");
    var enabled = await fixture.Repository.GetSessionsAsync(
        10,
        includeDerivedTitle: true);
    Expect(
        enabled.Single(static session => session.SessionId == "title-purge").DerivedTitle
            == "This title must disappear with message retention",
        "The opt-in query omitted a stored user title.");

    await fixture.Repository.PurgeMessageContentAsync(compactStorage: false);
    var afterPurge = await fixture.Repository.GetSessionsAsync(
        10,
        includeDerivedTitle: true);
    Expect(
        afterPurge.Single(static session => session.SessionId == "title-purge").DerivedTitle is null,
        "A derived title survived message-content purge.");
}

static async Task TraySummaryUsesActiveWindowAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var now = DateTimeOffset.UtcNow;
    await fixture.Repository.UpsertSessionAsync(
        new SessionSnapshot
        {
            Provider = "codex",
            SessionId = "tray-active",
            SourcePath = "tray-active.jsonl",
            LastEventAt = now,
            TotalUsage = new TokenUsage(800, 0, 0, 0, 0, 800),
            LastUsage = new TokenUsage(800, 0, 0, 0, 0, 800),
            ContextWindow = 1000
        });
    await fixture.Repository.UpsertSessionAsync(
        new SessionSnapshot
        {
            Provider = "codex",
            SessionId = "tray-stale",
            SourcePath = "tray-stale.jsonl",
            LastEventAt = now.AddMinutes(-20),
            TotalUsage = new TokenUsage(990, 0, 0, 0, 0, 990),
            LastUsage = new TokenUsage(990, 0, 0, 0, 0, 990),
            ContextWindow = 1000
        });

    var activity = await fixture.Repository.GetSessionActivityAsync();
    Expect(activity.Sessions == 1, "Tray counted a stale session as active.");
    Expect(
        Math.Abs(activity.MaxContextPercent - 80) < 0.01,
        "Tray context was not restricted to active sessions.");
}

static async Task ConcurrentProcessSamplesCoalesceAsync()
{
    var monitor = new CodexProcessMonitor();
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var tasks = Enumerable.Range(0, 8)
        .Select(
            async _ =>
            {
                await release.Task;
                return monitor.Sample();
            })
        .ToArray();

    release.SetResult();
    var samples = await Task.WhenAll(tasks);
    Expect(
        samples.Select(static sample => sample.ObservedAt).Distinct().Count() == 1,
        "Concurrent callers received different CPU observation baselines.");
    Expect(
        samples.All(sample => ReferenceEquals(sample, samples[0])),
        "Concurrent callers did not share the coalesced snapshot instance.");
    Expect(
        ReferenceEquals(samples[0], monitor.Sample()),
        "An immediate follow-up unexpectedly replaced the cached process sample.");
}

static async Task DashboardHostRetriesAfterCanceledStartAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var webRoot = Path.Combine(root, "wwwroot");
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(webRoot);
    await File.WriteAllTextAsync(
        Path.Combine(webRoot, "index.html"),
        "<!doctype html><title>TokenScope retry fixture</title>");

    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "retry.db"));
        await repository.InitializeAsync();
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsRoot,
                CaptureMessageContent = false,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);
        await using var host = new LocalDashboardHost(
            repository,
            collector,
            settings,
            new CodexProcessMonitor(),
            webRoot);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await ExpectThrowsAsync<OperationCanceledException>(
            () => host.StartAsync(canceled.Token));
        Expect(host.BaseUri is null, "A canceled dashboard start retained an address.");

        await host.StartAsync();
        Expect(host.BaseUri is not null, "Dashboard retry did not bind an address.");
        using var client = new HttpClient();
        using var health = await client.GetAsync(new Uri(host.BaseUri!, "health"));
        Expect(health.StatusCode == HttpStatusCode.OK, "Dashboard retry health check failed.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task DashboardHostFallsBackWhenStablePortIsOccupiedAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var webRoot = Path.Combine(root, "wwwroot");
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(webRoot);
    await File.WriteAllTextAsync(
        Path.Combine(webRoot, "index.html"),
        "<!doctype html><title>TokenScope stable port fixture</title>");

    using var occupiedPort = new TcpListener(IPAddress.Loopback, 0);
    occupiedPort.Start();
    var preferredPort = ((IPEndPoint)occupiedPort.LocalEndpoint).Port;
    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "stable-port.db"));
        await repository.InitializeAsync();
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsRoot,
                CaptureMessageContent = false,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);
        await using var host = new LocalDashboardHost(
            repository,
            collector,
            settings,
            new CodexProcessMonitor(),
            webRoot,
            preferredPort: preferredPort);

        await host.StartAsync();
        Expect(
            host.BaseUri is not null && host.BaseUri.Port != preferredPort,
            "An occupied stable port did not fall back to an assigned loopback port.");
        using var client = new HttpClient();
        using var health = await client.GetAsync(new Uri(host.BaseUri!, "health"));
        Expect(
            health.StatusCode == HttpStatusCode.OK,
            "The fallback dashboard listener did not become healthy.");
    }
    finally
    {
        occupiedPort.Stop();
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task DashboardHostStopsWithActiveEventStreamAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var webRoot = Path.Combine(root, "wwwroot");
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(webRoot);
    await File.WriteAllTextAsync(
        Path.Combine(webRoot, "index.html"),
        "<!doctype html><title>TokenScope event stream fixture</title>");

    HttpResponseMessage? eventStream = null;
    Task? stopTask = null;
    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "event-stream.db"));
        await repository.InitializeAsync();
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsRoot,
                CaptureMessageContent = false,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);
        await using var host = new LocalDashboardHost(
            repository,
            collector,
            settings,
            new CodexProcessMonitor(),
            webRoot);
        await host.StartAsync();

        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(host.BaseUri!, "api/v1/events"));
        request.Headers.Add(
            "X-TokenScope-Token",
            ExtractFragmentToken(host.GetDashboardUri()));
        eventStream = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead);
        Expect(
            eventStream.StatusCode == HttpStatusCode.OK,
            "Event stream did not connect before the lifecycle probe.");

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        stopTask = host.StopAsync();
        var completed = await Task.WhenAny(
            stopTask,
            Task.Delay(TimeSpan.FromSeconds(2)));
        if (!ReferenceEquals(completed, stopTask))
        {
            eventStream.Dispose();
            eventStream = null;
            await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException(
                "Dashboard stop waited on its own active SSE connection for over 2 seconds.");
        }

        await stopTask;
        stopwatch.Stop();
        Console.WriteLine($"PERF dashboard_stop_active_sse_ms={stopwatch.ElapsedMilliseconds}");
    }
    finally
    {
        eventStream?.Dispose();
        if (stopTask is not null && !stopTask.IsCompleted)
        {
            await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task DashboardLiveOverviewCacheUsesFiveSecondWindowAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var webRoot = Path.Combine(root, "wwwroot");
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(webRoot);
    await File.WriteAllTextAsync(
        Path.Combine(webRoot, "index.html"),
        "<!doctype html><title>TokenScope live cache fixture</title>");

    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "live-cache.db"));
        await repository.InitializeAsync();
        var quotaObservedAt = DateTimeOffset.UtcNow;
        await repository.InsertQuotaSampleAsync(
            "live-cache-warning-quota",
            "codex",
            "live-cache-quota-session",
            quotaObservedAt,
            new QuotaWindow(
                "primary",
                80,
                300,
                quotaObservedAt.AddHours(1),
                "pro",
                ProvenanceGrade.LocalExact)
            {
                Source = QuotaSources.CodexLocalJsonl,
                FetchedAt = quotaObservedAt
            });
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsRoot,
                CaptureMessageContent = false,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);
        var titleIndexOpenCount = 0;
        await using var titleMaintenance =
            new SessionTitleMaintenanceService(
                repository,
                new CodexSessionTitleIndex(
                    repository,
                    Path.Combine(root, "denied-session-index.jsonl"),
                    _ =>
                    {
                        Interlocked.Increment(ref titleIndexOpenCount);
                        throw new UnauthorizedAccessException("fixture denial");
                    }));
        await using var host = new LocalDashboardHost(
            repository,
            collector,
            settings,
            new CodexProcessMonitor(),
            webRoot,
            sessionTitleMaintenance: titleMaintenance);
        await host.StartAsync();

        var lifetimeField = typeof(LocalDashboardHost).GetField(
            "LiveOverviewCacheLifetime",
            System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.NonPublic);
        var timestampField = typeof(LocalDashboardHost).GetField(
            "_liveOverviewCachedAtTimestamp",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic);
        Expect(
            lifetimeField?.GetValue(null) is TimeSpan lifetime
            && lifetime == TimeSpan.FromSeconds(5),
            "The production live overview cache lifetime is not exactly five seconds.");
        Expect(
            timestampField is not null,
            "The live overview cache timestamp was unavailable to the boundary probe.");

        var accessToken = ExtractFragmentToken(host.GetDashboardUri());
        using var client = new HttpClient();
        string? lastQuotaSeverity = null;
        async Task<int> ReadIndexedSessionCountAsync()
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                new Uri(host.BaseUri!, "api/v1/live"));
            request.Headers.Add("X-TokenScope-Token", accessToken);
            using var response = await client.SendAsync(request);
            Expect(
                response.StatusCode == HttpStatusCode.OK,
                "The live overview cache probe could not read the dashboard.");
            using var payload = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync());
            lastQuotaSeverity = payload.RootElement
                .GetProperty("codex")
                .GetProperty("quotaSeverity")
                .GetString();
            return payload.RootElement
                .GetProperty("codex")
                .GetProperty("indexedSessions")
                .GetInt32();
        }

        Expect(
            await ReadIndexedSessionCountAsync() == 0,
            "The live overview cache fixture was not initially empty.");
        Expect(
            lastQuotaSeverity == "warning",
            "The dashboard API did not publish the shared threshold-aware quota severity.");
        Expect(
            Volatile.Read(ref titleIndexOpenCount) == 0,
            "The critical live endpoint waited on optional session-title metadata.");
        using (var titleRefreshRequest = new HttpRequestMessage(
                   HttpMethod.Get,
                   new Uri(host.BaseUri!, "api/v1/doctor")))
        {
            titleRefreshRequest.Headers.Add(
                "X-TokenScope-Token",
                accessToken);
            using var titleRefreshResponse =
                await client.SendAsync(titleRefreshRequest);
            Expect(
                titleRefreshResponse.StatusCode == HttpStatusCode.OK,
                "Source Doctor could not refresh optional title metadata.");
        }
        await WaitForConditionAsync(
            () => Volatile.Read(ref titleIndexOpenCount) == 1,
            TimeSpan.FromSeconds(2),
            "Source Doctor did not start its explicit title refresh.");
        Expect(
            Volatile.Read(ref titleIndexOpenCount) == 1,
            "Source Doctor did not attempt its explicit title refresh.");
        var titleIndexDiagnostic = (await repository.GetDiagnosticsAsync())
            .SingleOrDefault(
                static item =>
                    item.SourceId == "codex-session-title-index");
        Expect(
            titleIndexDiagnostic is
            {
                State: "degraded",
                CoveragePercent: 0
            }
            && titleIndexDiagnostic.Message.Contains(
                "access denied",
                StringComparison.OrdinalIgnoreCase)
            && titleIndexDiagnostic.Message.Contains(
                "explicit pending-title and child metadata fallbacks remain active",
                StringComparison.Ordinal),
            "The dashboard silently swallowed title-index AccessDenied.");
        await repository.UpsertSessionAsync(
            CreateSession(
                "live-cache-session",
                DateTimeOffset.UtcNow,
                "live-cache-project"));

        timestampField!.SetValue(
            host,
            System.Diagnostics.Stopwatch.GetTimestamp()
            - System.Diagnostics.Stopwatch.Frequency * 4L);
        Expect(
            await ReadIndexedSessionCountAsync() == 0,
            "A four-second-old live overview was refreshed before its five-second TTL.");

        timestampField.SetValue(
            host,
            System.Diagnostics.Stopwatch.GetTimestamp()
            - System.Diagnostics.Stopwatch.Frequency * 6L);
        Expect(
            await ReadIndexedSessionCountAsync() == 1,
            "A six-second-old live overview was not refreshed after its five-second TTL.");

        await repository.UpsertSessionAsync(
            CreateSession(
                "live-cache-event-session",
                DateTimeOffset.UtcNow,
                "live-cache-event-project"));
        collector.NotifyExternalDataChanged();
        Expect(
            await ReadIndexedSessionCountAsync() == 1,
            "An established live cache was discarded by a high-frequency collector event.");
        timestampField.SetValue(
            host,
            System.Diagnostics.Stopwatch.GetTimestamp()
            - System.Diagnostics.Stopwatch.Frequency * 6L);
        Expect(
            await ReadIndexedSessionCountAsync() == 2,
            "A coalesced collector change was not visible after the five-second live TTL.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task DashboardForegroundRefreshIsAuthenticatedAndFreshAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-foreground-refresh-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var webRoot = Path.Combine(root, "wwwroot");
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(webRoot);
    await File.WriteAllTextAsync(
        Path.Combine(webRoot, "index.html"),
        "<!doctype html><title>TokenScope foreground refresh fixture</title>");

    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "foreground.db"));
        await repository.InitializeAsync();
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsRoot,
                CaptureMessageContent = false,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 0
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);
        await using var titleMaintenance =
            new SessionTitleMaintenanceService(
                repository,
                new CodexSessionTitleIndex(
                    repository,
                    Path.Combine(root, "session-index.jsonl")));
        var runtimeMetrics = new RuntimeOperationMetrics();
        await using var host = new LocalDashboardHost(
            repository,
            collector,
            settings,
            new CodexProcessMonitor(),
            webRoot,
            sessionTitleMaintenance: titleMaintenance,
            runtimeMetrics: runtimeMetrics);
        await host.StartAsync();

        var accessToken = ExtractFragmentToken(host.GetDashboardUri());
        using var client = new HttpClient();
        async Task<(HttpStatusCode Status, int? Sessions)> ReadAsync(
            HttpMethod method,
            string path,
            bool authorized)
        {
            using var request = new HttpRequestMessage(
                method,
                new Uri(host.BaseUri!, path));
            if (authorized)
            {
                request.Headers.Add("X-TokenScope-Token", accessToken);
            }

            using var response = await client.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                return (response.StatusCode, null);
            }

            using var payload = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync());
            return (
                response.StatusCode,
                payload.RootElement
                    .GetProperty("codex")
                    .GetProperty("indexedSessions")
                    .GetInt32());
        }

        async Task<DateTimeOffset> ReadUsageGeneratedAtAsync(bool refresh = false)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                new Uri(
                    host.BaseUri!,
                    "api/v1/analytics/usage?hours=24&limit=12"
                    + (refresh ? "&refresh=true" : string.Empty)));
            request.Headers.Add("X-TokenScope-Token", accessToken);
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            using var payload = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync());
            return payload.RootElement
                .GetProperty("generatedAt")
                .GetDateTimeOffset();
        }

        var initial = await ReadAsync(HttpMethod.Get, "api/v1/live", true);
        Expect(initial is { Status: HttpStatusCode.OK, Sessions: 0 },
            "The foreground endpoint fixture did not warm an empty live cache.");
        var usageGeneratedAt = await ReadUsageGeneratedAtAsync();
        var usageTimestampField = typeof(LocalDashboardHost).GetField(
            "_usageAnalyticsCachedAtTimestamp",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException(
                "Usage analytics cache timestamp field was unavailable.");
        usageTimestampField.SetValue(
            host,
            System.Diagnostics.Stopwatch.GetTimestamp()
            - System.Diagnostics.Stopwatch.Frequency * 3600L);
        Expect(
            await ReadUsageGeneratedAtAsync() == usageGeneratedAt
            && runtimeMetrics.Snapshot().Operations.Single(
                static item => item.Operation
                    == "dashboard.query.usage_analytics").Count == 1,
            "An hour-old usage analytics snapshot was automatically regenerated while the dashboard remained active.");
        await repository.UpsertSessionAsync(
            CreateSession(
                "foreground-refresh-session",
                DateTimeOffset.UtcNow,
                "foreground-refresh-project"));

        var ordinary = await ReadAsync(HttpMethod.Get, "api/v1/live", true);
        Expect(ordinary is { Status: HttpStatusCode.OK, Sessions: 0 },
            "Ordinary GET /live stopped reusing its five-second cache.");
        var unauthorized = await ReadAsync(
            HttpMethod.Post,
            "api/v1/live/foreground-refresh",
            false);
        Expect(unauthorized.Status == HttpStatusCode.Unauthorized,
            "The foreground refresh endpoint accepted an unauthenticated POST.");
        var fresh = await ReadAsync(
            HttpMethod.Post,
            "api/v1/live/foreground-refresh",
            true);
        Expect(fresh is { Status: HttpStatusCode.OK, Sessions: 1 },
            "Authenticated foreground refresh did not bypass the live cache.");
        Expect(
            await ReadUsageGeneratedAtAsync() == usageGeneratedAt
            && runtimeMetrics.Snapshot().Operations.Single(
                static item => item.Operation
                    == "dashboard.query.usage_analytics").Count == 1,
            "Foreground refresh cold-invalidated the usage analytics cache.");
        _ = await ReadUsageGeneratedAtAsync(refresh: true);
        Expect(
            runtimeMetrics.Snapshot().Operations.Single(
                static item => item.Operation
                    == "dashboard.query.usage_analytics").Count == 2,
            "An explicit usage analytics refresh did not regenerate the active range.");
        var warmedByFresh = await ReadAsync(HttpMethod.Get, "api/v1/live", true);
        Expect(warmedByFresh is { Status: HttpStatusCode.OK, Sessions: 1 },
            "Foreground refresh did not publish the fresh snapshot into the ordinary cache.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task DashboardForegroundMissedAppendSurvivesRestartExactlyOnceAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-foreground-restart-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions", "2026", "08", "13");
    var webRoot = Path.Combine(root, "wwwroot");
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(webRoot);
    await File.WriteAllTextAsync(
        Path.Combine(webRoot, "index.html"),
        "<!doctype html><title>TokenScope foreground restart fixture</title>");

    const string sessionId = "00000000-0000-0000-0000-000000000048";
    var startedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
    var sourcePath = Path.Combine(
        sessionsRoot,
        $"rollout-2026-08-13T00-00-00-{sessionId}.jsonl");
    await File.WriteAllTextAsync(
        sourcePath,
        ForegroundSessionMetaLine(sessionId, startedAt)
        + "\n"
        + ForegroundTokenLine(startedAt.AddSeconds(1), 100, 100)
        + "\n");

    var databasePath = Path.Combine(root, "foreground-restart.db");
    var repository = new TelemetryRepository(databasePath);
    await repository.InitializeAsync();
    var settings = new SettingsStore(Path.Combine(root, "settings.json"));
    using var client = new HttpClient();

    async Task PostForegroundAsync(LocalDashboardHost host)
    {
        var accessToken = ExtractFragmentToken(host.GetDashboardUri());
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(host.BaseUri!, "api/v1/live/foreground-refresh"));
        request.Headers.Add("X-TokenScope-Token", accessToken);
        using var response = await client.SendAsync(request);
        Expect(
            response.StatusCode == HttpStatusCode.OK,
            $"Foreground refresh returned {response.StatusCode}.");
    }

    CodexCollector CreateCollector() =>
        new(
            new CodexCollectorOptions
            {
                SessionsRoot = Path.Combine(root, "sessions"),
                CaptureMessageContent = false,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 1
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);

    try
    {
        await using (var collector = CreateCollector())
        {
            await collector.StartAsync();
            await collector.ColdIndexCompletion;
            Expect(
                await repository.CountAsync("token_samples") == 1,
                "The restart fixture did not establish exactly one baseline row.");

            await using var titles = new SessionTitleMaintenanceService(
                repository,
                new CodexSessionTitleIndex(
                    repository,
                    Path.Combine(root, "session-index-first.jsonl")));
            await using var host = new LocalDashboardHost(
                repository,
                collector,
                settings,
                new CodexProcessMonitor(),
                webRoot,
                sessionTitleMaintenance: titles);
            await host.StartAsync();

            await File.AppendAllTextAsync(
                sourcePath,
                ForegroundTokenLine(startedAt.AddSeconds(2), 150, 50) + "\n");
            await PostForegroundAsync(host);

            var firstCheckpoint = await repository.GetCheckpointAsync(sourcePath);
            var firstOverview = await repository.GetOverviewAsync();
            Expect(
                await repository.CountAsync("token_samples") == 2
                && firstOverview.Codex.TotalIndexedTokens == 50
                && firstCheckpoint?.ByteOffset == new FileInfo(sourcePath).Length
                && firstCheckpoint.NextTokenOrdinal == 2
                && firstCheckpoint.PendingReason is null,
                "Host foreground refresh did not commit the missed append exactly once.");

            await PostForegroundAsync(host);
            var repeatedCheckpoint = await repository.GetCheckpointAsync(sourcePath);
            var repeatedOverview = await repository.GetOverviewAsync();
            Expect(
                await repository.CountAsync("token_samples") == 2
                && repeatedOverview.Codex.TotalIndexedTokens == 50
                && repeatedCheckpoint == firstCheckpoint,
                "A repeated foreground POST duplicated or rewrote committed telemetry.");

            await host.StopAsync();
            await collector.StopAsync();
        }

        await using (var restartedCollector = CreateCollector())
        {
            await restartedCollector.StartAsync();
            await restartedCollector.ColdIndexCompletion;
            var restartCheckpoint = await repository.GetCheckpointAsync(sourcePath);
            var restartOverview = await repository.GetOverviewAsync();
            Expect(
                await repository.CountAsync("token_samples") == 2
                && restartOverview.Codex.TotalIndexedTokens == 50
                && restartCheckpoint?.ByteOffset == new FileInfo(sourcePath).Length
                && restartCheckpoint.NextTokenOrdinal == 2,
                "Collector restart duplicated the recovered append or lost its exact boundary.");

            await using var titles = new SessionTitleMaintenanceService(
                repository,
                new CodexSessionTitleIndex(
                    repository,
                    Path.Combine(root, "session-index-restart.jsonl")));
            await using var host = new LocalDashboardHost(
                repository,
                restartedCollector,
                settings,
                new CodexProcessMonitor(),
                webRoot,
                sessionTitleMaintenance: titles);
            await host.StartAsync();

            await PostForegroundAsync(host);
            Expect(
                await repository.CountAsync("token_samples") == 2
                && (await repository.GetOverviewAsync()).Codex.TotalIndexedTokens == 50,
                "An unchanged foreground POST after restart duplicated exact usage.");

            await File.AppendAllTextAsync(
                sourcePath,
                ForegroundTokenLine(startedAt.AddSeconds(3), 180, 30) + "\n");
            await PostForegroundAsync(host);
            var finalCheckpoint = await repository.GetCheckpointAsync(sourcePath);
            var finalOverview = await repository.GetOverviewAsync();
            Expect(
                await repository.CountAsync("token_samples") == 3
                && finalOverview.Codex.TotalIndexedTokens == 80
                && finalCheckpoint?.ByteOffset == new FileInfo(sourcePath).Length
                && finalCheckpoint.NextTokenOrdinal == 3
                && finalCheckpoint.PendingReason is null,
                "Restarted foreground refresh did not resume from the durable token anchor.");

            await host.StopAsync();
            await restartedCollector.StopAsync();
        }
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static string ForegroundSessionMetaLine(
    string sessionId,
    DateTimeOffset timestamp) =>
    JsonSerializer.Serialize(
        new
        {
            timestamp,
            type = "session_meta",
            payload = new
            {
                id = sessionId,
                cwd = @"C:\foreground-restart",
                cli_version = "1.2.3"
            }
        });

static string ForegroundTokenLine(
    DateTimeOffset timestamp,
    long cumulativeTokens,
    long lastTokens) =>
    JsonSerializer.Serialize(
        new
        {
            timestamp,
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new
                {
                    last_token_usage = new
                    {
                        input_tokens = lastTokens,
                        cached_input_tokens = 0,
                        cache_write_input_tokens = 0,
                        output_tokens = 0,
                        reasoning_output_tokens = 0,
                        total_tokens = lastTokens
                    },
                    total_token_usage = new
                    {
                        input_tokens = cumulativeTokens,
                        cached_input_tokens = 0,
                        cache_write_input_tokens = 0,
                        output_tokens = 0,
                        reasoning_output_tokens = 0,
                        total_tokens = cumulativeTokens
                    },
                    model_context_window = 200_000
                }
            }
        });

static async Task DashboardHostStartsOwnedTitleMaintenanceAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-owned-title-runtime",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var webRoot = Path.Combine(root, "wwwroot");
    var titleIndexPath = Path.Combine(root, "session-index.jsonl");
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(webRoot);
    await File.WriteAllTextAsync(
        Path.Combine(webRoot, "index.html"),
        "<!doctype html><title>owned title runtime</title>");

    try
    {
        const string sessionId = "owned-title-runtime-session";
        var repository = new TelemetryRepository(
            Path.Combine(root, "owned-title-runtime.db"));
        await repository.InitializeAsync();
        await repository.UpsertSessionAsync(
            CreateSession(
                sessionId,
                DateTimeOffset.UtcNow,
                "owned-title-runtime-project"));
        await File.WriteAllTextAsync(
            titleIndexPath,
            JsonSerializer.Serialize(
                new
                {
                    id = sessionId,
                    thread_name = "Owned runtime title",
                    updated_at = DateTimeOffset.UtcNow.UtcDateTime.ToString("O")
                }) + "\n",
            Encoding.UTF8);

        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsRoot,
                CaptureMessageContent = false,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);
        await using var host = new LocalDashboardHost(
            repository,
            collector,
            settings,
            new CodexProcessMonitor(),
            webRoot,
            sessionTitleIndex: new CodexSessionTitleIndex(
                repository,
                titleIndexPath));
        await host.StartAsync();

        var titleImported = false;
        var titleWait = System.Diagnostics.Stopwatch.StartNew();
        while (titleWait.Elapsed < TimeSpan.FromSeconds(3))
        {
            var catalog = await repository.GetSessionCatalogAsync(
                new SessionCatalogQuery
                {
                    Limit = 10,
                    TitleMode = "official"
                });
            if (catalog.Items.Single().OfficialTitle
                == "Owned runtime title")
            {
                titleImported = true;
                break;
            }

            await Task.Delay(20);
        }

        Expect(
            titleImported,
            "The dashboard host did not start its owned session-title runtime.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task DashboardTitleRefreshPublishesDedicatedEventAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var webRoot = Path.Combine(root, "wwwroot");
    var titleIndexPath = Path.Combine(root, "session_index.jsonl");
    const string sessionId = "55555555-5555-4555-8555-555555555555";
    const string pendingSessionId = "66666666-6666-4666-8666-666666666666";
    const string subagentSessionId = "77777777-7777-4777-8777-777777777777";
    const string technicalValidationSessionId =
        "88888888-8888-4888-8888-888888888888";
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(webRoot);
    await File.WriteAllTextAsync(
        Path.Combine(webRoot, "index.html"),
        "<!doctype html><title>TokenScope title event fixture</title>");

    static string TitleEntry(string id, string title)
    {
        return JsonSerializer.Serialize(
            new
            {
                id,
                thread_name = title,
                updated_at = DateTimeOffset.UtcNow.UtcDateTime.ToString("O")
            }) + "\n";
    }

    HttpResponseMessage? eventResponse = null;
    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "title-event.db"));
        await repository.InitializeAsync();
        await repository.UpsertSessionAsync(
            CreateSession(
                sessionId,
                DateTimeOffset.UtcNow,
                "title-event-project") with
            {
                ThreadSource = "user"
            });
        await repository.UpsertSessionAsync(
            CreateSession(
                pendingSessionId,
                DateTimeOffset.UtcNow.AddMinutes(-1),
                "title-event-project") with
            {
                ThreadSource = "user"
            });
        await repository.UpsertSessionAsync(
            CreateSession(
                subagentSessionId,
                DateTimeOffset.UtcNow.AddMinutes(-2),
                "title-event-project") with
            {
                SessionKind = "subagent",
                ParentSessionId = sessionId
            });
        await repository.UpsertSessionAsync(
            CreateSession(
                technicalValidationSessionId,
                DateTimeOffset.UtcNow.AddMinutes(-3),
                "title-event-project") with
            {
                ThreadSource = "test"
            });
        await repository.SetSessionManualAliasAsync(
            "codex",
            subagentSessionId,
            "Manual subagent alias");
        await File.WriteAllTextAsync(
            titleIndexPath,
            TitleEntry(sessionId, "Official event title")
            + "{malformed-title-index-row}\n");
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsRoot,
                CaptureMessageContent = false,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);
        await using var titleMaintenance =
            new SessionTitleMaintenanceService(
                repository,
                new CodexSessionTitleIndex(
                    repository,
                    titleIndexPath));
        await using var host = new LocalDashboardHost(
            repository,
            collector,
            settings,
            new CodexProcessMonitor(),
            webRoot,
            sessionTitleMaintenance: titleMaintenance);
        await host.StartAsync();

        var accessToken = ExtractFragmentToken(host.GetDashboardUri());
        using var client = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        using var eventRequest = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(host.BaseUri!, "api/v1/events"));
        eventRequest.Headers.Add("X-TokenScope-Token", accessToken);
        eventResponse = await client.SendAsync(
            eventRequest,
            HttpCompletionOption.ResponseHeadersRead);
        Expect(
            eventResponse.StatusCode == HttpStatusCode.OK,
            "The title-event SSE stream did not connect.");
        await using var eventStream =
            await eventResponse.Content.ReadAsStreamAsync();
        using var eventReader = new StreamReader(eventStream);

        async Task<JsonDocument> ReadCatalogAsync()
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                new Uri(host.BaseUri!, "api/v1/sessions/page?limit=10"));
            request.Headers.Add("X-TokenScope-Token", accessToken);
            using var response = await client.SendAsync(request);
            Expect(
                response.StatusCode == HttpStatusCode.OK,
                "The title-event catalog request failed.");
            return JsonDocument.Parse(
                await response.Content.ReadAsStringAsync());
        }

        async Task<string> ReadEventNameAsync()
        {
            while (true)
            {
                var line = await eventReader.ReadLineAsync()
                    .WaitAsync(TimeSpan.FromSeconds(3));
                if (line is null)
                {
                    throw new InvalidOperationException(
                        "The title-event SSE stream closed.");
                }

                if (line.StartsWith("event: ", StringComparison.Ordinal))
                {
                    return line["event: ".Length..];
                }
            }
        }

        using (var doctorRequest = new HttpRequestMessage(
                   HttpMethod.Get,
                   new Uri(host.BaseUri!, "api/v1/doctor")))
        {
            doctorRequest.Headers.Add("X-TokenScope-Token", accessToken);
            using var doctorResponse = await client.SendAsync(doctorRequest);
            using var doctor = JsonDocument.Parse(
                await doctorResponse.Content.ReadAsStringAsync());
            var titleSources = doctor.RootElement
                .GetProperty("sources")
                .EnumerateArray()
                .Where(
                    item => item.GetProperty("sourceId").GetString()
                            is "codex-session-title-index"
                            or "codex-session-title-coverage")
                .ToArray();
            Expect(
                doctorResponse.StatusCode == HttpStatusCode.OK
                && titleSources.Length == 2
                && titleSources.Single(
                        item => item.GetProperty("sourceId").GetString()
                                == "codex-session-title-index")
                    .GetProperty("state")
                    .GetString() == "degraded"
                && titleSources.Single(
                        item => item.GetProperty("sourceId").GetString()
                                == "codex-session-title-coverage")
                    .GetProperty("state")
                    .GetString() == "partial",
                "Source Doctor did not refresh degraded-at-EOF index and current coverage independently.");
        }
        Expect(
            await ReadEventNameAsync() == "session_titles",
            "A Doctor-triggered title snapshot did not publish its dedicated SSE event.");
        using (var catalog = await ReadCatalogAsync())
        {
            var titledSession = catalog.RootElement
                .GetProperty("items")
                .EnumerateArray()
                .Single(
                    item => item.GetProperty("sessionId").GetString()
                            == sessionId);
            Expect(
                titledSession
                    .GetProperty("officialTitle")
                    .GetString() == "Official event title",
                "The catalog did not converge after the title SSE event.");
        }
        var partialCoverage = (await repository.GetDiagnosticsAsync())
            .Single(
                static item =>
                    item.SourceId == "codex-session-title-coverage");
        Expect(
            partialCoverage.State == "partial"
            && Math.Abs(partialCoverage.CoveragePercent - 50) < 0.001
            && partialCoverage.ParsedEvents == 1
            && partialCoverage.Message.Contains(
                "eligible_user_tasks=2",
                StringComparison.Ordinal)
            && partialCoverage.Message.Contains(
                "pending_user_tasks=1",
                StringComparison.Ordinal),
            "Title coverage confused index EOF, technical tasks, subagents, or aliases with complete user-task coverage.");
        var healthyIndex = (await repository.GetDiagnosticsAsync())
            .Single(
                static item =>
                    item.SourceId == "codex-session-title-index");
        Expect(
            healthyIndex.State == "degraded"
            && healthyIndex.CoveragePercent == 100,
            "A malformed-at-EOF title index was not kept separate from current coverage.");

        using (var liveRequest = new HttpRequestMessage(
                   HttpMethod.Get,
                   new Uri(host.BaseUri!, "api/v1/live")))
        {
            liveRequest.Headers.Add("X-TokenScope-Token", accessToken);
            using var liveResponse = await client.SendAsync(liveRequest);
            Expect(
                liveResponse.StatusCode == HttpStatusCode.OK,
                "The title-event cache probe could not warm live overview.");
        }
        var liveOverviewCacheField = typeof(LocalDashboardHost).GetField(
            "_cachedLiveOverview",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic);
        Expect(
            liveOverviewCacheField?.GetValue(host) is not null,
            "The title-event cache probe did not warm the live overview.");
        await File.AppendAllTextAsync(
            titleIndexPath,
            TitleEntry(pendingSessionId, "Second official event title"));
        await titleMaintenance.RefreshNowAsync();
        Expect(
            liveOverviewCacheField!.GetValue(host) is null,
            "The host did not invalidate its session presentation cache after the runtime title change.");
        Expect(
            await ReadEventNameAsync() == "session_titles",
            "Completing official-title coverage did not publish a catalog event.");
        var completeCoverage = (await repository.GetDiagnosticsAsync())
            .Single(
                static item =>
                    item.SourceId == "codex-session-title-coverage");
        Expect(
            completeCoverage.State == "healthy"
            && Math.Abs(completeCoverage.CoveragePercent - 100) < 0.001
            && completeCoverage.ParsedEvents == 2,
            "Complete Root title coverage was not reported independently.");

        var previousTitleIndexLength = new FileInfo(titleIndexPath).Length;
        var largerReplacement =
            TitleEntry(
                pendingSessionId,
                "Second official event title from a larger atomic replacement")
            + TitleEntry(
                pendingSessionId,
                "Second official event title from a larger atomic replacement, latest");
        Expect(
            Encoding.UTF8.GetByteCount(largerReplacement)
            > previousTitleIndexLength,
            "The title-event atomic replacement fixture is not larger than the committed source.");
        var largerReplacementPath = titleIndexPath + ".replacement";
        await File.WriteAllTextAsync(
            largerReplacementPath,
            largerReplacement,
            Encoding.UTF8);
        File.Move(largerReplacementPath, titleIndexPath, overwrite: true);
        await titleMaintenance.RefreshNowAsync();
        Expect(
            await ReadEventNameAsync() == "session_titles",
            "A larger atomic title-index replacement did not publish a catalog event.");
        using (var replacedCatalog = await ReadCatalogAsync())
        {
            var replacedItems = replacedCatalog.RootElement
                .GetProperty("items")
                .EnumerateArray()
                .ToArray();
            var formerTitle = replacedItems.Single(
                item => item.GetProperty("sessionId").GetString()
                        == sessionId);
            var replacementTitle = replacedItems.Single(
                item => item.GetProperty("sessionId").GetString()
                        == pendingSessionId);
            Expect(
                (!formerTitle.TryGetProperty(
                        "officialTitle",
                        out var formerOfficialTitle)
                    || formerOfficialTitle.ValueKind == JsonValueKind.Null)
                && replacementTitle
                    .GetProperty("officialTitle")
                    .GetString()
                    == "Second official event title from a larger atomic replacement, latest",
                "A larger atomic title-index replacement retained the old snapshot or lost its prefix.");
        }
        var replacementCoverage = (await repository.GetDiagnosticsAsync())
            .Single(
                static item =>
                    item.SourceId == "codex-session-title-coverage");
        Expect(
            replacementCoverage.State == "partial"
            && Math.Abs(replacementCoverage.CoveragePercent - 50) < 0.001
            && replacementCoverage.ParsedEvents == 1,
            "A larger atomic title-index replacement did not refresh Root coverage.");

        await File.WriteAllTextAsync(titleIndexPath, string.Empty);
        await titleMaintenance.RefreshNowAsync();
        Expect(
            await ReadEventNameAsync() == "session_titles",
            "An empty replacement did not publish a title-clearing SSE event.");
        using (var clearedCatalog = await ReadCatalogAsync())
        {
            var clearedItem = clearedCatalog.RootElement
                .GetProperty("items")
                .EnumerateArray()
                .Single(
                    item => item.GetProperty("sessionId").GetString()
                            == sessionId);
            Expect(
                !clearedItem.TryGetProperty(
                    "officialTitle",
                    out var clearedOfficialTitle)
                || clearedOfficialTitle.ValueKind == JsonValueKind.Null,
                "The catalog retained an official title after an empty snapshot.");
        }
        var emptyCoverage = (await repository.GetDiagnosticsAsync())
            .Single(
                static item =>
                    item.SourceId == "codex-session-title-coverage");
        Expect(
            emptyCoverage.State == "partial"
            && emptyCoverage.CoveragePercent == 0
            && emptyCoverage.ParsedEvents == 0,
            "An empty title snapshot retained false official-title coverage.");
    }
    finally
    {
        eventResponse?.Dispose();
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task DashboardIdleReleaseKeepsListenerAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var webRoot = Path.Combine(root, "wwwroot");
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(webRoot);
    await File.WriteAllTextAsync(
        Path.Combine(webRoot, "index.html"),
        "<!doctype html><title>TokenScope idle release fixture</title>");

    var idleDelay = TimeSpan.FromMilliseconds(300);
    HttpResponseMessage? firstEventStream = null;
    HttpResponseMessage? secondEventStream = null;
    SemaphoreSlim? heavyOverviewGate = null;
    var heavyOverviewGateHeld = false;
    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "idle-release.db"));
        await repository.InitializeAsync();
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsRoot,
                CaptureMessageContent = false,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);
        await using var host = new LocalDashboardHost(
            repository,
            collector,
            settings,
            new CodexProcessMonitor(),
            webRoot,
            dashboardIdleResourceReleaseDelay: idleDelay,
            officialAccountActivityLoader: _ => Task.FromResult(
                new OfficialAccountActivitySnapshot(
                    "ready",
                    null,
                    new OfficialAccountActivitySummary(100, 25, 60, 2, 3),
                    new[]
                    {
                        new OfficialAccountDailyUsageBucket(
                            DateOnly.FromDateTime(DateTime.UtcNow),
                            25)
                    },
                    DateTimeOffset.UtcNow,
                    "fixture")));
        await host.StartAsync();

        var originalBaseUri = host.BaseUri!;
        var accessToken = ExtractFragmentToken(host.GetDashboardUri());
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        async Task<HttpResponseMessage> SendAuthorizedAsync(
            string relativePath,
            HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                new Uri(originalBaseUri, relativePath));
            request.Headers.Add("X-TokenScope-Token", accessToken);
            return await client.SendAsync(request, completionOption);
        }

        async Task WarmAllDashboardCachesAsync()
        {
            foreach (var path in new[]
                     {
                          "api/v1/overview",
                          "api/v1/activity/daily?days=90",
                          "api/v1/analytics/usage?hours=24&limit=12",
                          "api/v1/usage/capacity",
                          "api/v1/account/activity"
                     })
            {
                using var response = await SendAuthorizedAsync(path);
                Expect(
                    response.StatusCode == HttpStatusCode.OK,
                    $"Dashboard cache warm-up failed for {path}.");
            }

            Expect(
                host.CachedDashboardReadModelCount == 6,
                $"Expected six warm dashboard read models, observed "
                + $"{host.CachedDashboardReadModelCount}.");
        }

        firstEventStream = await SendAuthorizedAsync(
            "api/v1/events",
            HttpCompletionOption.ResponseHeadersRead);
        Expect(
            firstEventStream.StatusCode == HttpStatusCode.OK,
            "The first dashboard event stream did not connect.");
        await WaitForConditionAsync(
            () => host.ActiveDashboardEventStreamCount == 1,
            TimeSpan.FromSeconds(2),
            "The dashboard did not record its active event stream.");
        Expect(
            !host.HasRecentFiniteDashboardActivity(TimeSpan.FromMinutes(1)),
            "A passive SSE connection was treated as recent finite dashboard activity.");
        await WarmAllDashboardCachesAsync();
        Expect(
            host.HasRecentFiniteDashboardActivity(TimeSpan.FromMinutes(1)),
            "Completed finite requests did not leave a bounded recent-activity signal.");
        await Task.Delay(idleDelay + idleDelay);
        Expect(
            host.IdleDashboardResourceReleaseCount == 1,
            "An otherwise idle dashboard did not release resources while SSE stayed connected.");
        Expect(
            host.CachedDashboardReadModelCount == 0,
            "An idle SSE connection pinned one or more dashboard read models.");

        firstEventStream.Dispose();
        firstEventStream = null;
        await WaitForConditionAsync(
            () => host.ActiveDashboardEventStreamCount == 0,
            TimeSpan.FromSeconds(3),
            "The dashboard did not observe its closed event stream.");
        Expect(
            host.CachedDashboardReadModelCount == 0,
            "Closing an already idle event stream recreated dashboard read models.");
        Expect(
            host.BaseUri == originalBaseUri,
            "Idle cache release stopped or rebound the dashboard listener.");
        using (var health = await client.GetAsync(new Uri(originalBaseUri, "health")))
        {
            Expect(
                health.StatusCode == HttpStatusCode.OK,
                "The dashboard listener was unavailable after idle cache release.");
        }

        await Task.Delay(idleDelay + idleDelay);
        Expect(
            host.IdleDashboardResourceReleaseCount == 1,
            "One idle activity epoch released resources more than once.");

        secondEventStream = await SendAuthorizedAsync(
            "api/v1/events",
            HttpCompletionOption.ResponseHeadersRead);
        Expect(
            secondEventStream.StatusCode == HttpStatusCode.OK,
            "The dashboard event stream did not reconnect after idle release.");
        await WaitForConditionAsync(
            () => host.ActiveDashboardEventStreamCount == 1,
            TimeSpan.FromSeconds(2),
            "The dashboard did not record its reconnected event stream.");
        await WarmAllDashboardCachesAsync();

        var gateField = typeof(LocalDashboardHost).GetField(
            "_heavyOverviewCacheGate",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic);
        var timestampField = typeof(LocalDashboardHost).GetField(
            "_heavyOverviewCachedAtTimestamp",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic);
        heavyOverviewGate = gateField?.GetValue(host) as SemaphoreSlim;
        Expect(
            heavyOverviewGate is not null && timestampField is not null,
            "The finite-request probe could not reach the heavy overview gate.");
        await heavyOverviewGate!.WaitAsync();
        heavyOverviewGateHeld = true;
        timestampField!.SetValue(host, 0L);

        var blockedOverviewTask = SendAuthorizedAsync("api/v1/overview");
        await WaitForConditionAsync(
            () => host.ActiveDashboardRequestCount == 1,
            TimeSpan.FromSeconds(2),
            "The dashboard did not record its in-flight finite request.");
        secondEventStream.Dispose();
        secondEventStream = null;
        await WaitForConditionAsync(
            () => host.ActiveDashboardEventStreamCount == 0,
            TimeSpan.FromSeconds(3),
            "The reconnected event stream did not close.");
        await Task.Delay(idleDelay + idleDelay);
        Expect(
            host.IdleDashboardResourceReleaseCount == 1,
            "Dashboard resources were released while a finite API request was active.");

        heavyOverviewGate.Release();
        heavyOverviewGateHeld = false;
        using (var blockedOverview = await blockedOverviewTask)
        {
            Expect(
                blockedOverview.StatusCode == HttpStatusCode.OK,
                "The finite API request failed after its test gate was released.");
        }
        await WaitForConditionAsync(
            () => host.ActiveDashboardRequestCount == 0,
            TimeSpan.FromSeconds(2),
            "The dashboard retained a completed finite request.");
        await WaitForConditionAsync(
            () => host.IdleDashboardResourceReleaseCount == 2,
            TimeSpan.FromSeconds(3),
            "A later idle activity epoch did not release resources again.");
        Expect(
            host.CachedDashboardReadModelCount == 0,
            "The later idle release retained dashboard read models.");
        Expect(
            host.BaseUri == originalBaseUri,
            "The later idle release changed the dashboard listener.");
        using (var health = await client.GetAsync(new Uri(originalBaseUri, "health")))
        {
            Expect(
                health.StatusCode == HttpStatusCode.OK,
                "The listener did not survive the later idle release.");
        }
    }
    finally
    {
        firstEventStream?.Dispose();
        secondEventStream?.Dispose();
        if (heavyOverviewGateHeld)
        {
            heavyOverviewGate?.Release();
        }

        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task RetentionRunsWithoutDashboardStartAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var webRoot = Path.Combine(root, "wwwroot");
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(webRoot);
    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "retention.db"));
        await repository.InitializeAsync();
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        await settings.SaveAsync(
            settings.Current with
            {
                CaptureMessageContent = true,
                ContentRetentionDays = 30
            });
        await repository.InsertMessageAsync(
            new MessageObservation(
                "retention-expired",
                "codex",
                "retention-session",
                DateTimeOffset.UtcNow.AddDays(-31),
                "user",
                "expired content",
                @"C:\fixture"));
        await repository.InsertMessageAsync(
            new MessageObservation(
                "retention-current",
                "codex",
                "retention-session",
                DateTimeOffset.UtcNow,
                "user",
                "current content",
                @"C:\fixture"));
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsRoot,
                CaptureMessageContent = true,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);
        await using var host = new LocalDashboardHost(
            repository,
            collector,
            settings,
            new CodexProcessMonitor(),
            webRoot);

        host.StartContentRetentionMaintenance();
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        Expect(
            await repository.CountAsync("messages") == 2,
            "Content retention ran before the collector left its warm-index phase.");

        // A canceled warm-index attempt still crosses the explicit boundary in
        // finally, so best-effort retention continues instead of waiting forever.
        var warmIndexCanceled = false;
        using (var canceledWarmIndex = new CancellationTokenSource())
        {
            canceledWarmIndex.Cancel();
            try
            {
                await collector.StartAsync(canceledWarmIndex.Token);
            }
            catch (OperationCanceledException)
            {
                warmIndexCanceled = true;
            }
        }
        Expect(
            warmIndexCanceled,
            "The canceled warm-index fixture did not exercise its failure boundary.");
        await collector.WarmIndexCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        var secondStartRejected = false;
        try
        {
            await collector.StartAsync();
        }
        catch (InvalidOperationException)
        {
            secondStartRejected = true;
        }
        Expect(
            secondStartRejected,
            "A second collector start was accepted after the one-shot warm boundary.");
        for (var attempt = 0;
             attempt < 300 && await repository.CountAsync("messages") != 1;
             attempt++)
        {
            await Task.Delay(20);
        }

        Expect(
            await repository.CountAsync("messages") == 1,
            "App-level maintenance did not remove expired content.");
        Expect(
            host.BaseUri is null,
            "Content maintenance unexpectedly started the large dashboard host.");
        var remaining = await repository.SearchMessagesAsync("current content");
        Expect(remaining.Count == 1, "Content maintenance removed an in-policy message.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task RetentionWaitsForActiveWarmIndexReadWriteAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var webRoot = Path.Combine(root, "wwwroot");
    var databasePath = Path.Combine(root, "warm-retention.db");
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(webRoot);
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        var settings = new SettingsStore(Path.Combine(root, "settings.json"));
        await settings.SaveAsync(
            settings.Current with
            {
                CaptureMessageContent = true,
                ContentRetentionDays = 30
            });
        await repository.InsertMessageAsync(
            new MessageObservation(
                "warm-retention-expired",
                "codex",
                "warm-retention-session",
                DateTimeOffset.UtcNow.AddDays(-31),
                "user",
                "expired during warm index",
                @"C:\fixture"));
        await WriteCollectorFixtureAsync(
            Path.Combine(sessionsRoot, "warm-retention.jsonl"),
            Guid.NewGuid().ToString("D"),
            DateTimeOffset.UtcNow.AddMinutes(-1),
            37);

        var runtimeMetrics = new RuntimeOperationMetrics();
        using var maintenanceCoordinator =
            new BackgroundMaintenanceCoordinator(runtimeMetrics);
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsRoot,
                CaptureMessageContent = true,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                RuntimeMetrics = runtimeMetrics,
                MaintenanceCoordinator = maintenanceCoordinator
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository);
        await using var host = new LocalDashboardHost(
            repository,
            collector,
            settings,
            new CodexProcessMonitor(),
            webRoot,
            runtimeMetrics: runtimeMetrics,
            maintenanceCoordinator: maintenanceCoordinator);

        var getPathGate = typeof(CodexCollector).GetMethod(
            "GetPathGate",
            System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic);
        var warmPath = Path.GetFullPath(
            Path.Combine(sessionsRoot, "warm-retention.jsonl"));
        var warmPathGate = getPathGate?.Invoke(collector, new object[] { warmPath })
            as SemaphoreSlim;
        Expect(
            warmPathGate is not null,
            "The warm-index read/write barrier could not be resolved.");

        host.StartContentRetentionMaintenance();
        await warmPathGate!.WaitAsync();
        Task collectorStart;
        try
        {
            collectorStart = collector.StartAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(1300));
            Expect(
                !collectorStart.IsCompleted,
                "The path barrier did not hold a real StartAsync warm-index phase.");
            Expect(
                !runtimeMetrics.Snapshot().Operations.Any(
                    static item => item.Operation == "maintenance.content.retention.run"),
                "Retention entered its maintenance lease while warm indexing was active.");
            Expect(
                await repository.CountAsync("messages") == 1,
                "Expired content changed before the warm-index boundary was released.");
        }
        finally
        {
            warmPathGate.Release();
        }
        await collectorStart.WaitAsync(TimeSpan.FromSeconds(5));
        for (var attempt = 0;
             attempt < 300 && await repository.CountAsync("messages") != 0;
             attempt++)
        {
            await Task.Delay(20);
        }

        Expect(
            await repository.CountAsync("messages") == 0,
            "Retention did not continue after the active warm index completed.");
        Expect(
            runtimeMetrics.Snapshot().Operations.Any(
                static item => item.Operation == "maintenance.content.retention.run"
                    && item.Count == 1),
            "The post-warm retention sweep was not recorded exactly once.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task CollectorRetriesDeniedSubtreeAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var readableRoot = Path.Combine(sessionsRoot, "readable");
    var deniedRoot = Path.Combine(sessionsRoot, "denied");
    Directory.CreateDirectory(readableRoot);
    Directory.CreateDirectory(deniedRoot);
    var readableSessionId = Guid.NewGuid().ToString("D");
    var deniedSessionId = Guid.NewGuid().ToString("D");
    var observedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
    await WriteCollectorFixtureAsync(
        Path.Combine(readableRoot, $"rollout-{readableSessionId}.jsonl"),
        readableSessionId,
        observedAt,
        11);
    await WriteCollectorFixtureAsync(
        Path.Combine(deniedRoot, $"rollout-{deniedSessionId}.jsonl"),
        deniedSessionId,
        observedAt,
        22);

    try
    {
        var repository = new TelemetryRepository(Path.Combine(root, "collector.db"));
        await repository.InitializeAsync();
        var access = new ReliabilityToggleDenySourceTreeAccess(deniedRoot);
        var statuses = new SourcePathStatusRegistry(
            baseRetryDelay: TimeSpan.FromMilliseconds(50),
            maximumRetryDelay: TimeSpan.FromMilliseconds(100));
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsRoot,
                CaptureMessageContent = false,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 8,
                ColdIndexDelayMilliseconds = 0
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository,
            statuses,
            access);

        await collector.StartAsync();
        Expect(
            await repository.CountAsync("sessions") == 1,
            "The denied subtree stopped its readable sibling from being collected.");
        Expect(
            statuses.Snapshot().Any(
                status =>
                    status.Path == Path.GetFullPath(deniedRoot)
                    && status.State == "degraded"
                    && status.ErrorCode == "access_denied"),
            "Collector did not expose path-level access-denied state.");

        access.Deny = false;
        for (var attempt = 0;
             attempt < 80 && await repository.CountAsync("sessions") != 2;
             attempt++)
        {
            await Task.Delay(25);
        }
        Expect(
            await repository.CountAsync("sessions") == 2,
            "Collector did not automatically retry the recovered subtree.");
        Expect(
            statuses.Snapshot()
                .Where(status => status.Path == Path.GetFullPath(deniedRoot))
                .All(
                    status =>
                        status.State == "recovered"
                        && status.RecoveredAt is not null
                        && status.Attempts >= 2),
            "Collector did not preserve retry and recovery evidence.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task CollectorLifecycleDeniedScanIsUnknownAndRecoversAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var readableRoot = Path.Combine(sessionsRoot, "readable");
    var deniedRoot = Path.Combine(sessionsRoot, "denied");
    Directory.CreateDirectory(readableRoot);
    Directory.CreateDirectory(deniedRoot);
    var readableSessionId = Guid.NewGuid().ToString("D");
    var ghostSessionId = Guid.NewGuid().ToString("D");
    var readablePath = Path.Combine(
        readableRoot,
        $"rollout-{readableSessionId}.jsonl");
    var ghostPath = Path.Combine(
        deniedRoot,
        $"rollout-{ghostSessionId}.jsonl");
    var otherProviderSessionId = Guid.NewGuid().ToString("D");
    var otherProviderPath = Path.Combine(
        root,
        $"other-provider-{otherProviderSessionId}.jsonl");
    var observedAt = DateTimeOffset.UtcNow;
    await WriteCollectorFixtureAsync(
        readablePath,
        readableSessionId,
        observedAt.AddMinutes(-2),
        11);
    await WriteCollectorFixtureAsync(
        ghostPath,
        ghostSessionId,
        observedAt.AddMinutes(-1),
        22);

    try
    {
        var databasePath = Path.Combine(root, "collector-lifecycle.db");
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "codex",
                SessionId = ghostSessionId,
                SourcePath = ghostPath,
                SessionKind = "subagent",
                ThreadSource = "subagent",
                LastEventAt = observedAt.AddDays(-8),
                Coverage = "fork_partial",
                Provenance = ProvenanceGrade.LocalExact
            });
        await repository.UpsertSessionAsync(
            new SessionSnapshot
            {
                Provider = "other-provider",
                SessionId = otherProviderSessionId,
                SourcePath = otherProviderPath,
                SessionKind = "subagent",
                ThreadSource = "subagent",
                LastEventAt = observedAt.AddDays(-8),
                Coverage = "fork_partial",
                Provenance = ProvenanceGrade.LocalExact
            });
        await repository.RefreshSourceLifecycleAsync(
            "other-provider",
            Array.Empty<string>(),
            scanComplete: true,
            now: observedAt);

        var allowColdIndex = false;
        var access = new ReliabilityToggleDenySourceTreeAccess(deniedRoot)
        {
            Deny = false
        };
        var statuses = new SourcePathStatusRegistry(
            baseRetryDelay: TimeSpan.FromSeconds(5),
            maximumRetryDelay: TimeSpan.FromSeconds(5));
        await using var collector = new CodexCollector(
            new CodexCollectorOptions
            {
                SessionsRoot = sessionsRoot,
                CaptureMessageContent = false,
                EnableFileSystemWatcher = false,
                WarmSessionLimit = 0,
                ColdIndexDelayMilliseconds = 0,
                ColdIndexGatePollMilliseconds = 20,
                CanRunColdIndex = () => Volatile.Read(ref allowColdIndex)
            },
            new TelemetryIngestor(new CodexEventParser(), repository),
            repository,
            statuses,
            access);

        await collector.StartAsync();
        var afterCompleteScan = await ReadSourceLifecycleAsync(
            databasePath,
            ghostPath);
        var completeDiagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-session-lifecycle");
        Expect(
            afterCompleteScan.State == "present"
            && afterCompleteScan.ConsecutiveMissingScans == 0,
            "The first complete scan did not retain the readable source as present.");
        Expect(
            completeDiagnostic.State == "healthy"
            && !completeDiagnostic.Message.Contains(
                "1 eligible",
                StringComparison.Ordinal),
            "The initial present source was incorrectly eligible as a shell.");

        access.Deny = true;
        await collector.ReconcileAsync();
        var afterDeniedScan = await ReadSourceLifecycleAsync(
            databasePath,
            ghostPath);
        var deniedDiagnostics = await repository.GetDiagnosticsAsync();
        var deniedLifecycle = deniedDiagnostics
            .Single(item => item.SourceId == "codex-session-lifecycle");
        var otherProviderAfterDeniedScan = await ReadSourceLifecycleAsync(
            databasePath,
            otherProviderPath);
        var schemaDiagnostic = deniedDiagnostics
            .SingleOrDefault(
                item => item.SourceId == "codex-schema-compatibility");
        Expect(
            afterDeniedScan.State == "unknown"
            && afterDeniedScan.ConsecutiveMissingScans == 0,
            "An incomplete access-denied scan left an unenumerated present source present.");
        Expect(
            otherProviderAfterDeniedScan.State == "missing"
            && otherProviderAfterDeniedScan.ConsecutiveMissingScans == 1,
            "A Codex incomplete scan changed another provider's missing lifecycle row.");
        Expect(
            deniedLifecycle.State == "partial"
            && deniedLifecycle.Message.Contains("1 unknown", StringComparison.Ordinal)
            && deniedLifecycle.Message.Contains(
                "no session was hidden",
                StringComparison.Ordinal),
            "The incomplete lifecycle diagnostic did not explain the neutral unknown state.");
        Expect(
            schemaDiagnostic is null
            || !string.Equals(
                schemaDiagnostic.State,
                "degraded",
                StringComparison.OrdinalIgnoreCase),
            "The lifecycle access-denied scan incorrectly degraded schema compatibility.");
        Expect(
            await repository.CountAsync("sessions") == 3,
            "The incomplete scan deleted a session instead of retaining source uncertainty.");

        access.Deny = false;
        await collector.ReconcileAsync();
        var afterRecovery = await ReadSourceLifecycleAsync(
            databasePath,
            ghostPath);
        var recoveryDiagnostic = (await repository.GetDiagnosticsAsync())
            .Single(item => item.SourceId == "codex-session-lifecycle");
        Expect(
            afterRecovery.State == "present"
            && afterRecovery.ConsecutiveMissingScans == 0,
            "A restored source file did not recover its lifecycle state to present.");
        Expect(
            recoveryDiagnostic.State == "healthy",
            "The complete recovery scan did not restore a healthy lifecycle diagnostic.");
        Expect(
            await repository.CountAsync("sessions") == 3,
            "Source recovery deleted or duplicated a session.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task DatabaseIntegrityFileSizesAreTriStateAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "tri-state.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        var missing = await repository.InspectDatabaseIntegrityAsync();
        Expect(
            !missing.DatabaseExists
            && missing.ErrorCode == "database_missing"
            && missing.DatabaseBytes == 0
            && missing.WalBytes == 0
            && missing.ShmBytes == 0,
            "Explicitly absent database files were not reported as zero bytes.");

        await repository.InitializeAsync();
        var deniedLength = await repository.InspectDatabaseIntegrityAsync(
            fileLengthReader: path =>
                string.Equals(
                    Path.GetFullPath(path),
                    Path.GetFullPath(databasePath),
                    StringComparison.OrdinalIgnoreCase)
                    ? throw new UnauthorizedAccessException(
                        "fixture metadata denial")
                    : new FileInfo(path).Length);
        Expect(
            deniedLength.DatabaseExists
            && deniedLength.DatabaseBytes is null,
            "An access-denied metadata read was flattened to a byte count.");

        var ioFailureLength = await repository.InspectDatabaseIntegrityAsync(
            fileLengthReader: path =>
                string.Equals(
                    Path.GetFullPath(path),
                    Path.GetFullPath(databasePath),
                    StringComparison.OrdinalIgnoreCase)
                    ? throw new IOException("fixture metadata I/O failure")
                    : new FileInfo(path).Length);
        Expect(
            ioFailureLength.DatabaseExists
            && ioFailureLength.DatabaseBytes is null,
            "An I/O metadata failure was flattened to a byte count.");

        var corruptPath = Path.Combine(root, "tri-state-corrupt.db");
        await File.WriteAllBytesAsync(
            corruptPath,
            Encoding.UTF8.GetBytes("not a sqlite database"));
        var corruptRepository = new TelemetryRepository(corruptPath);
        var unavailable = await corruptRepository.InspectDatabaseIntegrityAsync(
            fileLengthReader: path =>
                string.Equals(
                    Path.GetFullPath(path),
                    Path.GetFullPath(corruptPath),
                    StringComparison.OrdinalIgnoreCase)
                    ? throw new UnauthorizedAccessException(
                        "fixture metadata denial")
                    : new FileInfo(path).Length);
        Expect(
            unavailable.State == "unavailable"
            && unavailable.DatabaseBytes is null,
            "Unavailable integrity reported an invented zero-byte database size.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task SourceDoctorDefaultIsQuickAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var service = new SourceDoctorService(
        fixture.Repository,
        new SourcePathStatusRegistry(),
        diagnosticsLoader: _ => Task.FromResult<IReadOnlyList<SourceDiagnostic>>(
            Array.Empty<SourceDiagnostic>()));

    var quick = await service.InspectAsync();
    var full = await service.InspectFullAsync();
    Expect(
        quick.InspectionLevel == "quick"
        && quick.Database.InspectionLevel == "quick"
        && !quick.Database.FullIntegrityCheckPerformed
        && quick.Database.QuickCheck.Count == 1
        && quick.Database.IntegrityCheck.Count == 0,
        "Source Doctor default inspection did not remain a quick_check-only health check.");
    Expect(
        full.InspectionLevel == "full"
        && full.Database.InspectionLevel == "full"
        && full.Database.FullIntegrityCheckPerformed
        && full.Database.IntegrityCheck.Count == 1,
        "Explicit Source Doctor full inspection did not run integrity_check.");
}

static async Task SourceDoctorDiagnosticsFailureIsDegradedAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var pathStatuses = new SourcePathStatusRegistry();
    var healthy = await new SourceDoctorService(
            fixture.Repository,
            pathStatuses,
            diagnosticsLoader: _ =>
                Task.FromResult<IReadOnlyList<SourceDiagnostic>>(
                    Array.Empty<SourceDiagnostic>()))
        .InspectAsync();
    Expect(
        healthy.State == "healthy"
        && healthy.Sources.Count == 0,
        "A legitimate empty diagnostics result was not kept healthy.");

    const string sensitiveExceptionText =
        "fixture secret path and SQL must never reach the diagnostic";
    var degraded = await new SourceDoctorService(
            fixture.Repository,
            pathStatuses,
            diagnosticsLoader: _ =>
                Task.FromException<IReadOnlyList<SourceDiagnostic>>(
                    new IOException(sensitiveExceptionText)))
        .InspectAsync();
    var queryDiagnostic = degraded.Sources.SingleOrDefault(
        static source =>
            source.SourceId == "tokenscope-diagnostics-query");
    Expect(
        degraded.State == "degraded"
        && queryDiagnostic is not null
        && queryDiagnostic.State == "degraded"
        && queryDiagnostic.Message.Contains(
            "io_error",
            StringComparison.Ordinal)
        && queryDiagnostic.Message.Contains(
            nameof(IOException),
            StringComparison.Ordinal)
        && !queryDiagnostic.Message.Contains(
            sensitiveExceptionText,
            StringComparison.Ordinal)
        && degraded.Recommendations.Any(
            static recommendation =>
                recommendation.Contains(
                    "Retry Source Doctor",
                    StringComparison.Ordinal)),
        "A diagnostics query exception was hidden as a healthy empty source list.");
}

static async Task SourceDoctorForkLineagePartialIsHealthyAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    await fixture.Repository.UpsertSourceDiagnosticAsync(
        new SourceDiagnostic(
            "codex-fork-lineage",
            "codex",
            "partial",
            "Historical sub-agent sessions contain incomplete parent lineage.",
            DateTimeOffset.UtcNow,
            ParsedEvents: 6,
            ParseErrors: 0,
            SkippedOversizedLines: 0,
            CoveragePercent: 99));

    var snapshot = await new SourceDoctorService(
            fixture.Repository,
            new SourcePathStatusRegistry())
        .InspectAsync();
    Expect(
        snapshot.State == "healthy"
        && snapshot.CoreState == "healthy"
        && snapshot.OptionalState == "partial"
        && snapshot.Sources.Single(
                static source => source.SourceId == "codex-fork-lineage")
            .State == "partial",
        "An informational partial-lineage diagnostic degraded Source Doctor.");
}

static async Task SourceDoctorSeverityMatrixIsSourceAwareAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    var pathStatuses = new SourcePathStatusRegistry();

    static SourceDiagnostic Diagnostic(
        string sourceId,
        string state) =>
        new(
            sourceId,
            "codex",
            state,
            $"Fixture {sourceId} is {state}.",
            DateTimeOffset.UtcNow,
            ParsedEvents: 1,
            ParseErrors: 0,
            SkippedOversizedLines: 0,
            CoveragePercent: 100);

    var blockingCases = new[]
    {
        Diagnostic("codex-local-jsonl", "error"),
        Diagnostic("codex-accounting-quality", "failed"),
        Diagnostic("codex-schema-compatibility", "unavailable"),
        Diagnostic("codex-session-lifecycle", "stale")
    };
    foreach (var diagnostic in blockingCases)
    {
        var snapshot = await new SourceDoctorService(
                fixture.Repository,
                pathStatuses,
                diagnosticsLoader: _ =>
                    Task.FromResult<IReadOnlyList<SourceDiagnostic>>(
                        [diagnostic]))
            .InspectAsync();
        Expect(
            snapshot.State == "degraded"
            && snapshot.CoreState == "degraded",
            $"Core source state {diagnostic.State} was reported healthy.");
    }

    var partial = await new SourceDoctorService(
            fixture.Repository,
            pathStatuses,
            diagnosticsLoader: _ =>
                Task.FromResult<IReadOnlyList<SourceDiagnostic>>(
                [
                    Diagnostic("codex-accounting-quality", "partial"),
                    Diagnostic("codex-schema-compatibility", "partial")
                ]))
        .InspectAsync();
    Expect(
        partial.State == "degraded"
        && partial.CoreState == "partial",
        "Core accounting/schema partial coverage was not surfaced.");

    foreach (var neutralState in new[] { "disabled", "listening", "waiting" })
    {
        var snapshot = await new SourceDoctorService(
                fixture.Repository,
                pathStatuses,
                diagnosticsLoader: _ =>
                    Task.FromResult<IReadOnlyList<SourceDiagnostic>>(
                    [
                        Diagnostic("codex-official-otel", neutralState)
                    ]))
            .InspectAsync();
        Expect(
            snapshot.State == "healthy"
            && snapshot.CoreState == "healthy"
            && snapshot.OptionalState == "neutral",
            $"Optional OTel state {neutralState} incorrectly degraded core health.");
    }

    var optionalFailure = await new SourceDoctorService(
            fixture.Repository,
            pathStatuses,
            diagnosticsLoader: _ =>
                Task.FromResult<IReadOnlyList<SourceDiagnostic>>(
                [
                    Diagnostic("codex-official-otel", "failed")
                ]))
        .InspectAsync();
    Expect(
        optionalFailure.State == "healthy"
        && optionalFailure.CoreState == "healthy"
        && optionalFailure.OptionalState == "degraded",
        "An optional OTel failure was not separated from core health.");

    foreach (var historyState in new[] { "partial", "degraded" })
    {
        var snapshot = await new SourceDoctorService(
                fixture.Repository,
                pathStatuses,
                diagnosticsLoader: _ =>
                    Task.FromResult<IReadOnlyList<SourceDiagnostic>>(
                    [
                        Diagnostic("codex-history-backfill", historyState)
                    ]))
            .InspectAsync();
        Expect(
            snapshot.State == "healthy"
            && snapshot.CoreState == "healthy"
            && snapshot.OptionalState == historyState,
            $"Optional history-backfill state {historyState} contaminated core health.");
    }

    foreach (var titleSourceId in new[]
             {
                 "codex-session-title-index",
                 "codex-session-title-coverage"
             })
    {
        var snapshot = await new SourceDoctorService(
                fixture.Repository,
                pathStatuses,
                diagnosticsLoader: _ =>
                    Task.FromResult<IReadOnlyList<SourceDiagnostic>>(
                        [
                            Diagnostic(titleSourceId, "partial")
                        ]))
            .InspectAsync();
        Expect(
            snapshot.State == "healthy"
            && snapshot.CoreState == "healthy"
            && snapshot.OptionalState == "partial",
            $"Optional title source {titleSourceId} contaminated token health.");
    }
}

static async Task SourceDoctorInspectionIsSingleFlightAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    using var coordinator = new BackgroundMaintenanceCoordinator(
        new RuntimeOperationMetrics());
    var entered = new TaskCompletionSource(
        TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(
        TaskCreationOptions.RunContinuationsAsynchronously);
    var calls = 0;
    var service = new SourceDoctorService(
        fixture.Repository,
        new SourcePathStatusRegistry(),
        diagnosticsLoader: async _ =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await release.Task;
            return Array.Empty<SourceDiagnostic>();
        },
        maintenanceCoordinator: coordinator);

    using var canceled = new CancellationTokenSource();
    var canceledCaller = service.InspectAsync(canceled.Token);
    await entered.Task;
    using (var probeCancellation = new CancellationTokenSource(
               TimeSpan.FromMilliseconds(100)))
    {
        await ExpectThrowsAsync<OperationCanceledException>(
            async () =>
            {
                await using var ignored = await coordinator.AcquireAsync(
                    "source-doctor-probe",
                    probeCancellation.Token);
            });
    }

    var survivingCaller = service.InspectAsync();
    canceled.Cancel();
    await ExpectThrowsAsync<OperationCanceledException>(
        async () => await canceledCaller);
    release.SetResult();

    var survivingSnapshot = await survivingCaller;
    Expect(
        calls == 1
        && survivingSnapshot.State == "healthy",
        "Concurrent Source Doctor callers did not share one complete inspection.");

    await using (var releasedLease = await coordinator.AcquireAsync(
                     "source-doctor-probe"))
    {
        // The producer owns its maintenance lease until the shared inspection
        // completes, rather than tying it to the first canceled HTTP request.
    }

    await service.InspectAsync();
    Expect(
        calls == 2,
        "A completed shared Source Doctor inspection remained stuck in-flight.");

    var failureCalls = 0;
    var failureService = new SourceDoctorService(
        fixture.Repository,
        new SourcePathStatusRegistry(),
        diagnosticsLoader: _ =>
        {
            var call = Interlocked.Increment(ref failureCalls);
            return call == 1
                ? Task.FromException<IReadOnlyList<SourceDiagnostic>>(
                    new IOException("fixture diagnostics failure"))
                : Task.FromResult<IReadOnlyList<SourceDiagnostic>>(
                    Array.Empty<SourceDiagnostic>());
        });
    var failedInspection = await failureService.InspectAsync();
    var recoveredInspection = await failureService.InspectAsync();
    Expect(
        failedInspection.State == "degraded"
        && recoveredInspection.State == "healthy"
        && failureCalls == 2,
        "A failed Source Doctor inspection permanently blocked a later retry.");

    var orphanEntered = new TaskCompletionSource(
        TaskCreationOptions.RunContinuationsAsynchronously);
    var orphanCancellationObserved = new TaskCompletionSource(
        TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseOrphan = new TaskCompletionSource(
        TaskCreationOptions.RunContinuationsAsynchronously);
    var orphanExited = new TaskCompletionSource(
        TaskCreationOptions.RunContinuationsAsynchronously);
    var orphanCalls = 0;
    var orphanService = new SourceDoctorService(
        fixture.Repository,
        new SourcePathStatusRegistry(),
        diagnosticsLoader: async token =>
        {
            if (Interlocked.Increment(ref orphanCalls) != 1)
            {
                return Array.Empty<SourceDiagnostic>();
            }

            orphanEntered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Array.Empty<SourceDiagnostic>();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                orphanCancellationObserved.TrySetResult();
                await releaseOrphan.Task;
                throw;
            }
            finally
            {
                orphanExited.TrySetResult();
            }
        },
        maintenanceCoordinator: coordinator);
    using var orphanCancellation = new CancellationTokenSource();
    var orphanCaller = orphanService.InspectAsync(orphanCancellation.Token);
    await orphanEntered.Task;
    orphanCancellation.Cancel();
    await ExpectThrowsAsync<OperationCanceledException>(
        async () => await orphanCaller);
    await orphanCancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var replacementCaller = orphanService.InspectAsync();
    releaseOrphan.TrySetResult();
    var replacementSnapshot = await replacementCaller.WaitAsync(TimeSpan.FromSeconds(2));
    await orphanExited.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Expect(
        orphanCalls == 2 && replacementSnapshot.State == "healthy",
        "A caller arriving after the last cancellation inherited a doomed Source Doctor flight.");
    using var postOrphanAcquireTimeout = new CancellationTokenSource(
        TimeSpan.FromSeconds(2));
    await using var postOrphanLease = await coordinator.AcquireAsync(
        "source-doctor-probe",
        postOrphanAcquireTimeout.Token);
}

static async Task DatabaseRepairIsStagedAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "repair.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        await repository.UpsertSessionAsync(
            CreateSession(
                "repair-preserved-session",
                DateTimeOffset.UtcNow,
                "Repair Project"));
        SqliteConnection.ClearAllPools();

        var dryRun = await repository.PrepareDatabaseRepairAsync(
            new DatabaseRepairRequest(
                DryRun: true,
                Action: DatabaseRepairRequest.RebuildAction,
                Confirmation: null));
        Expect(dryRun.State == "dry_run", "Healthy rebuild dry-run was not accepted.");
        Expect(!dryRun.Changed, "Dry-run reported a filesystem mutation.");
        Expect(
            !Directory.Exists(Path.Combine(root, "backups"))
            && !File.Exists(databasePath + ".repair-pending.json"),
            "Dry-run created repair artifacts.");

        var prepared = await repository.PrepareDatabaseRepairAsync(
            new DatabaseRepairRequest(
                DryRun: false,
                Action: DatabaseRepairRequest.RebuildAction,
                Confirmation: DatabaseRepairRequest.RequiredConfirmation));
        Expect(prepared.State == "prepared", prepared.Message);
        Expect(
            prepared.BackupPath is not null
            && File.Exists(prepared.BackupPath)
            && prepared.CandidatePath is not null
            && File.Exists(prepared.CandidatePath)
            && prepared.PendingManifestPath is not null
            && File.Exists(prepared.PendingManifestPath),
            "Prepared repair omitted a mandatory artifact.");

        SqliteConnection.ClearAllPools();
        var applied = await TelemetryRepository.ApplyPendingDatabaseRepairAsync(databasePath);
        Expect(applied.Applied && !applied.RolledBack, applied.Message);
        var after = new TelemetryRepository(databasePath);
        await after.InitializeAsync();
        Expect(
            await after.CountAsync("sessions") == 1,
            "The data-preserving rebuild lost the existing session.");
        var integrity = await after.InspectDatabaseIntegrityAsync();
        Expect(integrity.State == "healthy", "Applied database failed integrity checks.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task DatabaseRepairCancellationCleansTemporaryArtifactsAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "repair-cancellation.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        using var cancellation = new CancellationTokenSource();
        await ExpectThrowsAsync<OperationCanceledException>(
            () => repository.PrepareDatabaseRepairCoreAsync(
                new DatabaseRepairRequest(
                    DryRun: false,
                    Action: DatabaseRepairRequest.BackupAction,
                    Confirmation: DatabaseRepairRequest.RequiredConfirmation),
                cancellation.Token,
                cancellation.Cancel));

        var backups = Path.Combine(root, "backups");
        Expect(
            Directory.Exists(backups)
            && !Directory.EnumerateFiles(backups, "*", SearchOption.TopDirectoryOnly).Any(),
            "Cancellation after SQLite backup capture published or retained a temporary repair artifact.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task CancellableDatabaseArtifactCopyCleansTemporaryArtifactsAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var source = Path.Combine(root, "source.db");
    var temporary = Path.Combine(root, "candidate.db.copy.tmp");
    try
    {
        await File.WriteAllBytesAsync(source, new byte[1024 * 1024]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await ExpectThrowsAsync<OperationCanceledException>(
            () => TelemetryRepository.CopyDatabaseArtifactCancellableAsync(
                source,
                temporary,
                cancellation.Token));
        Expect(
            !File.Exists(temporary)
            && !File.Exists(temporary + "-wal")
            && !File.Exists(temporary + "-shm"),
            "Canceled chunked artifact copy left a non-authoritative temporary file.");
    }
    finally
    {
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task StaleRepairCandidateFailsClosedAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "stale-repair.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        await repository.UpsertSessionAsync(
            CreateSession(
                "before-repair",
                DateTimeOffset.UtcNow.AddMinutes(-1),
                "Before Repair"));
        SqliteConnection.ClearAllPools();
        var prepared = await repository.PrepareDatabaseRepairAsync(
            new DatabaseRepairRequest(
                DryRun: false,
                Action: DatabaseRepairRequest.RebuildAction,
                Confirmation: DatabaseRepairRequest.RequiredConfirmation));
        Expect(prepared.State == "prepared", prepared.Message);

        await repository.UpsertSessionAsync(
            CreateSession(
                "after-repair",
                DateTimeOffset.UtcNow,
                "After Repair"));
        SqliteConnection.ClearAllPools();
        var applied = await TelemetryRepository.ApplyPendingDatabaseRepairAsync(
            databasePath);
        Expect(
            !applied.Applied
            && !applied.RolledBack
            && applied.ErrorCode == "pending_repair_stale",
            "A stale repair candidate replaced or moved a newer database generation.");
        Expect(
            !File.Exists(databasePath + ".repair-pending.json")
            && Directory.GetFiles(
                    root,
                    "stale-repair.db.repair-pending.json.stale-*",
                    SearchOption.TopDirectoryOnly)
                .Length == 1,
            "The stale manifest was not archived for audit and retry.");
        Expect(
            await repository.CountAsync("sessions") == 2,
            "The stale-candidate guard lost a post-backup write.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task DatabaseRepairLateCancellationIsAtomicAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "cancel-after-move.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        await repository.UpsertSessionAsync(
            CreateSession(
                "cancel-preserved-session",
                DateTimeOffset.UtcNow,
                "Cancel Repair"));
        SqliteConnection.ClearAllPools();
        var prepared = await repository.PrepareDatabaseRepairAsync(
            new DatabaseRepairRequest(
                DryRun: false,
                Action: DatabaseRepairRequest.RebuildAction,
                Confirmation: DatabaseRepairRequest.RequiredConfirmation));
        Expect(prepared.State == "prepared", prepared.Message);

        using var cancellation = new CancellationTokenSource();
        var applied = await TelemetryRepository.ApplyPendingDatabaseRepairCoreAsync(
            databasePath,
            cancellation.Token,
            cancellation.Cancel);
        Expect(
            applied.Applied && !applied.RolledBack,
            "Cancellation after the candidate move left a partial repair state.");
        var reopened = new TelemetryRepository(databasePath);
        await reopened.InitializeAsync();
        Expect(
            await reopened.CountAsync("sessions") == 1
            && !File.Exists(databasePath + ".repair-pending.json"),
            "Late cancellation lost data or left a stale pending manifest.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task DatabaseRepairWriterLeaseFailsClosedAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "writer-lease.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        await repository.UpsertSessionAsync(
            CreateSession(
                "writer-lease-preserved",
                DateTimeOffset.UtcNow,
                "Writer Lease"));
        SqliteConnection.ClearAllPools();
        var prepared = await repository.PrepareDatabaseRepairAsync(
            new DatabaseRepairRequest(
                DryRun: false,
                Action: DatabaseRepairRequest.RebuildAction,
                Confirmation: DatabaseRepairRequest.RequiredConfirmation));
        Expect(prepared.State == "prepared", prepared.Message);
        SqliteConnection.ClearAllPools();

        await using (var competingWriter = new FileStream(
                         databasePath + ".writer.lock",
                         FileMode.OpenOrCreate,
                         FileAccess.ReadWrite,
                         FileShare.Read))
        {
            await ExpectThrowsAsync<InvalidOperationException>(
                () => TelemetryRepository.ApplyPendingDatabaseRepairAsync(databasePath));
            Expect(
                File.Exists(databasePath)
                && File.Exists(databasePath + ".repair-pending.json"),
                "Writer contention moved the live database or consumed the manifest.");
        }

        var applied = await TelemetryRepository.ApplyPendingDatabaseRepairAsync(databasePath);
        Expect(applied.Applied, applied.Message);
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static Task PendingRepairHostGuardFailsClosedAsync()
{
    var unsafeFailure = new PendingDatabaseRepairResult(
        DateTimeOffset.UtcNow,
        "failed",
        Applied: false,
        RolledBack: false,
        "Rollback could not be proven.",
        "access_denied",
        "backup.db",
        "tokenscope.db.pre-repair");
    Expect(
        unsafeFailure.UnsafeToContinue,
        "A post-swap failure without a proven rollback did not block startup.");

    var rejectedBeforeSwap = unsafeFailure with { RollbackPath = null };
    Expect(
        !rejectedBeforeSwap.UnsafeToContinue,
        "A repair rejected before moving the live database incorrectly blocked startup.");

    var restored = unsafeFailure with
    {
        State = "rolled_back",
        RolledBack = true
    };
    Expect(
        !restored.UnsafeToContinue,
        "A proven rollback incorrectly remained unsafe to continue.");
    return Task.CompletedTask;
}

static async Task DatabaseRepairRollsBackAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "rollback.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        await repository.UpsertSessionAsync(
            CreateSession(
                "rollback-preserved-session",
                DateTimeOffset.UtcNow,
                "Rollback Project"));
        SqliteConnection.ClearAllPools();
        var prepared = await repository.PrepareDatabaseRepairAsync(
            new DatabaseRepairRequest(
                DryRun: false,
                Action: DatabaseRepairRequest.RebuildAction,
                Confirmation: DatabaseRepairRequest.RequiredConfirmation));
        Expect(prepared.State == "prepared", prepared.Message);

        await using (var lockCandidate = new FileStream(
                         prepared.CandidatePath!,
                         FileMode.Open,
                         FileAccess.Read,
                         FileShare.Read))
        {
            var result =
                await TelemetryRepository.ApplyPendingDatabaseRepairAsync(databasePath);
            Expect(
                !result.Applied && result.RolledBack,
                "A failed post-move candidate swap did not restore the original database.");
        }

        var restored = new TelemetryRepository(databasePath);
        await restored.InitializeAsync();
        Expect(
            await restored.CountAsync("sessions") == 1,
            "Rollback did not restore the original session data.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task LockedDatabaseFailsClosedAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "locked.db");
    try
    {
        var repository = new TelemetryRepository(databasePath);
        await repository.InitializeAsync();
        SqliteConnection.ClearAllPools();
        await using var lockConnection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = 1
            }.ToString());
        await lockConnection.OpenAsync();
        await using (var mode = lockConnection.CreateCommand())
        {
            mode.CommandText = "PRAGMA journal_mode=DELETE;";
            await mode.ExecuteNonQueryAsync();
        }
        await using (var begin = lockConnection.CreateCommand())
        {
            begin.CommandText = "BEGIN EXCLUSIVE;";
            await begin.ExecuteNonQueryAsync();
        }

        var integrity = await repository.InspectDatabaseIntegrityAsync();
        Expect(
            integrity.State == "unavailable"
            && integrity.ErrorCode == "database_locked",
            $"Locked database was classified as {integrity.State}/{integrity.ErrorCode}.");
        var repair = await repository.PrepareDatabaseRepairAsync(
            new DatabaseRepairRequest(
                DryRun: false,
                Action: DatabaseRepairRequest.RebuildAction,
                Confirmation: DatabaseRepairRequest.RequiredConfirmation,
                AllowDataLoss: true));
        Expect(
            repair.State == "failed"
            && repair.ErrorCode == "database_locked"
            && !repair.Changed,
            "A transient database lock was treated as corruption.");
        Expect(
            !Directory.Exists(Path.Combine(root, "backups"))
            && !File.Exists(databasePath + ".repair-pending.json"),
            "Locked database handling created repair artifacts.");

        await using var rollback = lockConnection.CreateCommand();
        rollback.CommandText = "ROLLBACK;";
        await rollback.ExecuteNonQueryAsync();
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task CorruptDatabaseIsDiagnosedAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "corrupt.db");
    await File.WriteAllBytesAsync(
        databasePath,
        Encoding.UTF8.GetBytes("this is not a sqlite database"));
    try
    {
        var repository = new TelemetryRepository(databasePath);
        var integrity = await repository.InspectDatabaseIntegrityAsync();
        Expect(
            integrity.State == "unavailable"
            && integrity.ErrorCode == "database_corrupt",
            $"Corrupt database was classified as {integrity.State}/{integrity.ErrorCode}.");
        var dryRun = await repository.PrepareDatabaseRepairAsync(
            new DatabaseRepairRequest(
                DryRun: true,
                Action: DatabaseRepairRequest.RebuildAction,
                Confirmation: null));
        Expect(
            dryRun.State == "blocked"
            && dryRun.ErrorCode == "data_loss_confirmation_required",
            "Corrupt rebuild did not fail closed behind explicit data-loss consent.");
        Expect(
            !Directory.Exists(Path.Combine(root, "backups"))
            && !File.Exists(databasePath + ".repair-pending.json"),
            "Corrupt database dry-run mutated repair state.");

        var rawBackup = await repository.PrepareDatabaseRepairAsync(
            new DatabaseRepairRequest(
                DryRun: false,
                Action: DatabaseRepairRequest.BackupAction,
                Confirmation: DatabaseRepairRequest.RequiredConfirmation));
        Expect(
            rawBackup.State == "backup_created_unverified"
            && rawBackup.BackupPath is not null
            && File.Exists(rawBackup.BackupPath)
            && !File.Exists(databasePath + ".repair-pending.json"),
            "Corrupt database backup did not preserve a raw snapshot without scheduling a swap.");

        var prepared = await repository.PrepareDatabaseRepairAsync(
            new DatabaseRepairRequest(
                DryRun: false,
                Action: DatabaseRepairRequest.RebuildAction,
                Confirmation: DatabaseRepairRequest.RequiredConfirmation,
                AllowDataLoss: true));
        Expect(
            prepared.State == "prepared"
            && prepared.DataLossExpected
            && prepared.BackupPath is not null
            && File.Exists(prepared.BackupPath),
            "Explicit corrupt-database recovery did not retain a raw backup.");
        var applied = await TelemetryRepository.ApplyPendingDatabaseRepairAsync(
            databasePath);
        Expect(applied.Applied, applied.Message);
        var recovered = new TelemetryRepository(databasePath);
        await recovered.InitializeAsync();
        Expect(
            (await recovered.InspectDatabaseIntegrityAsync()).State == "healthy",
            "Explicit corrupt-database recovery did not create a healthy schema.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task MaintenancePreflightBlocksRepairAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    long? availableBytes = long.MaxValue;
    var databasePath = Path.Combine(root, "preflight.db");
    try
    {
        var repository = new TelemetryRepository(
            databasePath,
            _ => availableBytes);
        await repository.InitializeAsync();
        availableBytes = 0;

        var dryRun = await repository.PrepareDatabaseRepairAsync(
            new DatabaseRepairRequest(
                DryRun: true,
                Action: DatabaseRepairRequest.RebuildAction,
                Confirmation: null));
        Expect(
            dryRun.State == "blocked"
            && dryRun.ErrorCode == "insufficient_disk_space"
            && dryRun.MaintenancePreflight is { IsReady: false }
            && !Directory.Exists(Path.Combine(root, "backups")),
            "Low disk space did not block repair dry-run before artifacts were created.");

        var confirmed = await repository.PrepareDatabaseRepairAsync(
            new DatabaseRepairRequest(
                DryRun: false,
                Action: DatabaseRepairRequest.RebuildAction,
                Confirmation: DatabaseRepairRequest.RequiredConfirmation));
        Expect(
            confirmed.State == "failed"
            && confirmed.ErrorCode == "insufficient_disk_space"
            && !confirmed.Changed
            && !Directory.Exists(Path.Combine(root, "backups"))
            && !File.Exists(databasePath + ".repair-pending.json"),
            "Low disk space created repair artifacts or did not fail closed.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task MigrationPreflightBlocksSchemaWritesAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "migration-preflight.db");
    try
    {
        await using (var seed = new SqliteConnection(
                         new SqliteConnectionStringBuilder
                         {
                             DataSource = databasePath,
                             Mode = SqliteOpenMode.ReadWriteCreate,
                             Pooling = false
                         }.ToString()))
        {
            await seed.OpenAsync();
            await using var command = seed.CreateCommand();
            command.CommandText = "PRAGMA user_version = 9;";
            await command.ExecuteNonQueryAsync();
        }

        var repository = new TelemetryRepository(databasePath, _ => 0);
        await ExpectThrowsAsync<IOException>(
            async () => await repository.InitializeAsync());

        await using var verify = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
        await verify.OpenAsync();
        await using var version = verify.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        var schemaVersion = Convert.ToInt32(await version.ExecuteScalarAsync());
        await using var schemaObject = verify.CreateCommand();
        schemaObject.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'sessions';";
        var sessionsTableCount = Convert.ToInt32(
            await schemaObject.ExecuteScalarAsync());
        Expect(
            schemaVersion == 9 && sessionsTableCount == 0,
            "Low disk space allowed schema migration writes before the preflight passed.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task ContentPurgeAndReclaimAreSeparateAsync()
{
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    long? availableBytes = long.MaxValue;
    try
    {
        var repository = new TelemetryRepository(
            Path.Combine(root, "content-maintenance.db"),
            _ => availableBytes);
        await repository.InitializeAsync();
        availableBytes = 0;
        var noOpReclaim = await repository.ReclaimContentStorageAsync();
        Expect(
            noOpReclaim.State == "not_needed"
            && !noOpReclaim.Changed
            && noOpReclaim.Preflight.State == "not_required"
            && noOpReclaim.Preflight.AvailableBytes is null,
            "A zero-freelist reclaim still performed or was blocked by a disk-space preflight.");

        availableBytes = long.MaxValue;
        const int messageCount = 12;
        var contentTail = new string('x', 64 * 1024);
        for (var index = 0; index < messageCount; index++)
        {
            await repository.InsertMessageAsync(
                new MessageObservation(
                    $"content-maintenance-message-{index}",
                    "codex",
                    "content-maintenance-session",
                    DateTimeOffset.UtcNow.AddSeconds(index),
                    "user",
                    index == 0
                        ? "logical deletion remains separate from vacuum " + contentTail
                        : $"content-maintenance-row-{index} " + contentTail,
                    @"C:\fixture"));
        }

        var logical = await repository.PurgeMessageContentLogicallyAsync();
        Expect(
            logical.State == "deleted"
            && logical.DeletedMessages == messageCount
            && logical.After.FreePageCount is > 0
            && (await repository.SearchMessagesAsync("logical deletion")).Count == 0,
            "Logical content deletion did not remove rows/FTS hits or create reclaimable pages.");

        availableBytes = 0;
        var reclaim = await repository.ReclaimContentStorageAsync();
        Expect(
            reclaim.State == "blocked"
            && reclaim.ErrorCode == "insufficient_disk_space"
            && !reclaim.Changed
            && reclaim.Preflight.Operation == DatabaseMaintenanceOperations.Vacuum,
            "Physical reclaim did not independently fail closed behind its preflight.");
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task CjkSearchCapabilityIsExplicitAsync()
{
    await using var fixture = await RepositoryFixture.CreateAsync();
    await fixture.Repository.InsertMessageAsync(
        new MessageObservation(
            "cjk-shadow-message",
            "codex",
            "cjk-shadow-session",
            DateTimeOffset.UtcNow,
            "user",
            "这是一个中文仪表盘检索影子索引验证",
            @"C:\fixture"));

    var result = await fixture.Repository.GetKeywordSearchSummaryAsync(
        "\"中文仪表盘\"",
        DateTimeOffset.UtcNow.AddDays(-1));
    var capability = await fixture.Repository.GetContentSearchCapabilityAsync();
    Expect(
        result.MessageCount == 1
        && result.SearchMode is "cjk_trigram" or "cjk_like_slow_path"
        && (result.SearchMode != "cjk_like_slow_path"
            || !string.IsNullOrWhiteSpace(result.SearchNotice))
        && (capability.CjkTrigramAvailable || capability.State == "slow_path"),
        "CJK search neither returned the stored content nor exposed its index/slow-path state.");
}

static async Task SupportSummaryIsAuthenticatedAndRedactedAsync()
{
    const string PromptSecret = "SUPPORT-PROMPT-SECRET-9572";
    const string ResponseSecret = "SUPPORT-RESPONSE-SECRET-9572";
    const string TitleSecret = "SUPPORT-TITLE-SECRET-9572";
    const string SessionSecret = "support-session-id-9572";
    const string PathSecret = "support-private-path-9572";
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var webRoot = Path.Combine(root, "wwwroot");
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(webRoot);
    await File.WriteAllTextAsync(
        Path.Combine(webRoot, "index.html"),
        "<!doctype html><title>TokenScope support fixture</title>");

    var repository = new TelemetryRepository(Path.Combine(root, "support.db"));
    await repository.InitializeAsync();
    var settings = new SettingsStore(Path.Combine(root, "settings.json"));
    await settings.SaveAsync(
        settings.Current with
        {
            CaptureMessageContent = true,
            MinimizeToTray = true,
            StartMinimized = false,
            CodexOtelEnabled = true,
            HistoryBackfillEnabled = true,
            HistoryBackfillOnlyWhenIdle = true,
            ReduceMotion = true
        });
    var now = DateTimeOffset.UtcNow;
    await repository.UpsertSourceDiagnosticAsync(
        new SourceDiagnostic(
            "codex-support-fixture",
            "codex",
            "partial",
            $"Prompt={PromptSecret}; Response={ResponseSecret}; "
            + $"Title={TitleSecret}; Session={SessionSecret}; "
            + $@"Path=C:\Users\fixture\{PathSecret}\session.jsonl",
            now,
            ParsedEvents: 12,
            ParseErrors: 2,
            SkippedOversizedLines: 1,
            CoveragePercent: 87.5,
            LastAttemptAt: now.AddSeconds(-2),
            LastSuccessAt: now.AddSeconds(-3),
            LastFailureCode: "fixture_denied"));
    await repository.UpsertSourceDiagnosticAsync(
        new SourceDiagnostic(
            $@"C:\Users\fixture\{PathSecret}\private-session.jsonl",
            "codex",
            "degraded",
            PromptSecret,
            now.AddSeconds(1),
            ParsedEvents: 0,
            ParseErrors: 1,
            SkippedOversizedLines: 0,
            CoveragePercent: double.PositiveInfinity,
            LastFailureCode: "Bearer " + ResponseSecret));

    var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
    await using var collector = new CodexCollector(
        new CodexCollectorOptions
        {
            SessionsRoot = sessionsRoot,
            CaptureMessageContent = true,
            EnableFileSystemWatcher = false,
            WarmSessionLimit = 8
        },
        ingestor,
        repository);
    await using var host = new LocalDashboardHost(
        repository,
        collector,
        settings,
        new CodexProcessMonitor(),
        webRoot);

    try
    {
        await host.StartAsync();
        var accessToken = ExtractFragmentToken(host.GetDashboardUri());
        await repository.UpsertSourceDiagnosticAsync(
            new SourceDiagnostic(
                "codex-access-token-fixture",
                "codex",
                "degraded",
                PromptSecret,
                now.AddSeconds(2),
                ParsedEvents: 0,
                ParseErrors: 1,
                SkippedOversizedLines: 0,
                CoveragePercent: 0,
                LastFailureCode: accessToken));
        using var client = new HttpClient();
        var endpoint = new Uri(host.BaseUri!, "api/v1/support/summary");

        using var unauthorized = await client.GetAsync(endpoint);
        Expect(
            unauthorized.StatusCode == HttpStatusCode.Unauthorized,
            "The support summary was available without authentication.");
        ExpectNoStore(unauthorized, "unauthorized support summary response");

        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Add("X-TokenScope-Token", accessToken);
        using var response = await client.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        Expect(
            response.StatusCode == HttpStatusCode.OK,
            $"Support summary returned {(int)response.StatusCode}.");
        ExpectNoStore(response, "authorized support summary response");
        foreach (var secret in new[]
                 {
                     accessToken,
                     PromptSecret,
                     ResponseSecret,
                     TitleSecret,
                     SessionSecret,
                     PathSecret
                 })
        {
            Expect(
                !json.Contains(secret, StringComparison.Ordinal),
                $"Support summary leaked sentinel {secret}.");
        }

        using var document = JsonDocument.Parse(json);
        var summary = document.RootElement;
        var topLevelProperties = summary.EnumerateObject()
            .Select(static property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
        Expect(
            topLevelProperties.SetEquals(
                new[]
                {
                    "schemaVersion",
                    "generatedAt",
                    "application",
                    "settings",
                    "diagnostics",
                    "semanticContracts"
                }),
            "Support summary exposed an unexpected top-level property.");
        Expect(
            summary.GetProperty("schemaVersion").GetInt32() == 1
            && !string.IsNullOrWhiteSpace(
                summary.GetProperty("application")
                    .GetProperty("version")
                    .GetString()),
            "Support summary omitted its schema or application version.");

        var supportSettings = summary.GetProperty("settings");
        var settingProperties = supportSettings.EnumerateObject().ToArray();
        Expect(
            settingProperties.Select(static property => property.Name)
                .ToHashSet(StringComparer.Ordinal)
                .SetEquals(
                    new[]
                    {
                        "captureMessageContent",
                        "minimizeToTray",
                        "startMinimized",
                        "codexOtelEnabled",
                        "historyBackfillEnabled",
                        "historyBackfillOnlyWhenIdle",
                        "reduceMotion"
                    })
            && settingProperties.All(
                static property =>
                    property.Value.ValueKind is
                        JsonValueKind.True or JsonValueKind.False),
            "Support summary settings were not a boolean-only allowlist.");

        var diagnostics = summary.GetProperty("diagnostics")
            .EnumerateArray()
            .ToArray();
        Expect(
            diagnostics.Length >= 3,
            "Support summary omitted the fixture diagnostics.");
        var expectedDiagnosticProperties = new[]
        {
            "sourceId",
            "state",
            "parsedEvents",
            "parseErrors",
            "skippedOversizedLines",
            "coveragePercent",
            "updatedAt",
            "lastAttemptAt",
            "lastSuccessAt",
            "lastFailureCode"
        };
        Expect(
            diagnostics.All(
                diagnostic => diagnostic.EnumerateObject()
                    .Select(static property => property.Name)
                    .ToHashSet(StringComparer.Ordinal)
                    .SetEquals(expectedDiagnosticProperties)),
            "Support summary diagnostics exposed a non-allowlisted property.");
        var preserved = diagnostics.Single(
            static diagnostic =>
                diagnostic.GetProperty("sourceId").GetString()
                == "codex-support-fixture");
        Expect(
            preserved.GetProperty("state").GetString() == "partial"
            && preserved.GetProperty("parsedEvents").GetInt64() == 12
            && preserved.GetProperty("parseErrors").GetInt64() == 2
            && preserved.GetProperty("skippedOversizedLines").GetInt64() == 1
            && Math.Abs(
                preserved.GetProperty("coveragePercent").GetDouble() - 87.5)
                < 0.001
            && preserved.GetProperty("lastFailureCode").GetString()
                == "fixture_denied",
            "Support summary changed safe diagnostic fields.");
        var redacted = diagnostics.Single(
            static diagnostic =>
                diagnostic.GetProperty("sourceId").GetString() == "redacted");
        Expect(
            redacted.GetProperty("coveragePercent").ValueKind
                == JsonValueKind.Null
            && redacted.GetProperty("lastFailureCode").GetString()
                == "redacted",
            "Support summary did not redact unsafe diagnostic codes.");
        var accessTokenDiagnostic = diagnostics.Single(
            static diagnostic =>
                diagnostic.GetProperty("sourceId").GetString()
                == "codex-access-token-fixture");
        Expect(
            accessTokenDiagnostic.GetProperty("lastFailureCode").GetString()
                == "redacted",
            "Support summary retained a local access token as a failure code.");

        var contracts = summary.GetProperty("semanticContracts");
        Expect(
            contracts.GetProperty("contractId").GetString()
                == CodexSemanticContract.ContractId
            && contracts.GetProperty("tokenAccountingContractId").GetString()
                == CodexSemanticContract.TokenAccountingContractId
            && contracts.GetProperty("tokenOrdinalContractId").GetString()
                == CodexSemanticContract.TokenOrdinalContractId
            && contracts.GetProperty("historyReplayContractVersion").GetInt32()
                == CodexSemanticContract.HistoryReplayContractVersion
            && contracts.GetProperty("sessionIdentityContractId").GetString()
                == CodexSemanticContract.SessionIdentityContractId
            && contracts.GetProperty("projectIdentityContractId").GetString()
                == CodexSemanticContract.ProjectIdentityContractId
            && contracts.GetProperty("sessionTitleContractId").GetString()
                == CodexSemanticContract.SessionTitleContractId,
            "Support summary semantic contracts drifted.");
    }
    finally
    {
        await host.StopAsync();
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static async Task ApiRequiresHeaderTokenAsync()
{
    const string loggingLevelKey = "Logging__LogLevel__Default";
    var previousLoggingLevel = Environment.GetEnvironmentVariable(loggingLevelKey);
    var root = Path.Combine(
        Path.GetTempPath(),
        "tokenscope-reliability-specs",
        Guid.NewGuid().ToString("N"));
    var sessionsRoot = Path.Combine(root, "sessions");
    var webRoot = Path.Combine(root, "wwwroot");
    Directory.CreateDirectory(sessionsRoot);
    Directory.CreateDirectory(webRoot);
    await File.WriteAllTextAsync(
        Path.Combine(webRoot, "index.html"),
        "<!doctype html><title>TokenScope reliability fixture</title>");

    var repository = new TelemetryRepository(Path.Combine(root, "host.db"));
    await repository.InitializeAsync();
    var settings = new SettingsStore(Path.Combine(root, "settings.json"));
    await settings.SaveAsync(
        settings.Current with
        {
            CaptureMessageContent = false,
            HistoryBackfillEnabled = true
        });
    var backfillUpdatedAt = DateTimeOffset.UtcNow;
    await repository.UpsertHistoryBackfillCheckpointAsync(
        new HistoryBackfillCheckpoint(
            Path.Combine(sessionsRoot, "completed-with-gaps.jsonl"),
            ByteOffset: 128,
            FileLength: 128,
            LastWriteAt: backfillUpdatedAt.AddMinutes(-5),
            State: "complete",
            PendingReason: null,
            SessionId: "api-backfill-status",
            PreviousTotal: null,
            SequenceTrusted: false,
            TokenEvents: 1,
            ExactSamples: 0,
            ParseErrors: 1,
            SkippedOversizedLines: 0,
            UpdatedAt: backfillUpdatedAt,
            CompletedAt: backfillUpdatedAt));
    await repository.UpsertSourceDiagnosticAsync(
        new SourceDiagnostic(
            "codex-history-backfill",
            "codex",
            "partial",
            "Historical quality gaps retained: parse_errors=1.",
            backfillUpdatedAt,
            ParsedEvents: 1,
            ParseErrors: 1,
            SkippedOversizedLines: 0,
            CoveragePercent: 75.57));
    await repository.UpsertSessionAsync(
        CreateSession(
            "api-derived-title",
            DateTimeOffset.UtcNow,
            "API title project"));
    await repository.InsertMessageAsync(
        new MessageObservation(
            "api-derived-title-user",
            "codex",
            "api-derived-title",
            DateTimeOffset.UtcNow.AddMinutes(-1),
            "user",
            "API derived title must respect capture disable",
            @"C:\fixture"));
    var ingestor = new TelemetryIngestor(new CodexEventParser(), repository);
    await using var collector = new CodexCollector(
        new CodexCollectorOptions
        {
            SessionsRoot = sessionsRoot,
            CaptureMessageContent = false,
            EnableFileSystemWatcher = false,
            WarmSessionLimit = 8
        },
        ingestor,
        repository);
    var schedulerAttemptAt = backfillUpdatedAt.AddSeconds(2);
    HistoryBackfillSchedulerStatus? schedulerStatus =
        new(
            "waiting_for_idle",
            schedulerAttemptAt,
            schedulerAttemptAt.AddMinutes(1),
            "waiting_for_idle");
    await using var host = new LocalDashboardHost(
        repository,
        collector,
        settings,
        new CodexProcessMonitor(),
        webRoot,
        otelRuntime: null,
        otelConfigurationInspector: null,
        sessionTitleIndex: null,
        sessionTitleMaintenance: null,
        runHistoryBackfillNow: null,
        dashboardIdleResourceReleaseDelay: null,
        preferredPort: null,
        runtimeMetrics: null,
        maintenanceCoordinator: null,
        officialAccountActivityLoader: null,
        dashboardSnapshots: null,
        getHistoryBackfillSchedulerStatus: () => schedulerStatus);

    Environment.SetEnvironmentVariable(loggingLevelKey, "Warning");
    try
    {
        await host.StartAsync();
        var accessToken = ExtractFragmentToken(host.GetDashboardUri());
        using var client = new HttpClient();

        using var queryResponse = await client.GetAsync(
            new Uri(
                host.BaseUri!,
                $"api/v1/overview?token={Uri.EscapeDataString(accessToken)}"));
        Expect(
            queryResponse.StatusCode == HttpStatusCode.Unauthorized,
            "A query-string token unexpectedly authorized the API.");
        ExpectNoStore(queryResponse, "unauthorized API response");

        using var repeatedHeaderRequest = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(host.BaseUri!, "api/v1/settings"));
        repeatedHeaderRequest.Headers.TryAddWithoutValidation(
            "X-TokenScope-Token",
            new[] { accessToken, accessToken });
        using var repeatedHeaderResponse = await client.SendAsync(repeatedHeaderRequest);
        Expect(
            repeatedHeaderResponse.StatusCode == HttpStatusCode.Unauthorized,
            "Repeated dashboard authorization headers were not rejected.");
        ExpectNoStore(repeatedHeaderResponse, "repeated-header API response");

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(host.BaseUri!, "api/v1/settings"));
        request.Headers.Add("X-TokenScope-Token", accessToken);
        using var headerResponse = await client.SendAsync(request);
        Expect(
            headerResponse.StatusCode == HttpStatusCode.OK,
            $"Header token returned {(int)headerResponse.StatusCode}.");
        ExpectNoStore(headerResponse, "authorized sensitive API response");

        using var backfillRequest = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(host.BaseUri!, "api/v1/backfill/status"));
        backfillRequest.Headers.Add("X-TokenScope-Token", accessToken);
        using var backfillResponse = await client.SendAsync(backfillRequest);
        using var backfillJson = JsonDocument.Parse(
            await backfillResponse.Content.ReadAsStringAsync());
        var backfillRoot = backfillJson.RootElement;
        Expect(
            backfillResponse.StatusCode == HttpStatusCode.OK
            && backfillRoot.GetProperty("semanticContractId").GetString()
                == CodexSemanticContract.ContractId
            && backfillRoot.GetProperty("tokenAccountingContractId").GetString()
                == CodexSemanticContract.TokenAccountingContractId
            && backfillRoot.GetProperty("tokenOrdinalContractId").GetString()
                == CodexSemanticContract.TokenOrdinalContractId
            && backfillRoot.GetProperty("historyReplayContractVersion").GetInt32()
                == CodexSemanticContract.HistoryReplayContractVersion
            && backfillRoot.GetProperty("sessionIdentityContractId").GetString()
                == CodexSemanticContract.SessionIdentityContractId
            && backfillRoot.GetProperty("projectIdentityContractId").GetString()
                == CodexSemanticContract.ProjectIdentityContractId
            && backfillRoot.GetProperty("sessionTitleContractId").GetString()
                == CodexSemanticContract.SessionTitleContractId
            && backfillRoot.GetProperty("state").GetString() == "partial"
            && backfillRoot.GetProperty("executionState").GetString()
                == "waiting_for_idle"
            && backfillRoot.GetProperty("qualityState").GetString() == "partial"
            && !backfillRoot.GetProperty("manualAvailable").GetBoolean()
            && backfillRoot.GetProperty("automaticSchedulerAvailable").GetBoolean()
            && backfillRoot.GetProperty("schedulerState").GetString()
                == "waiting_for_idle"
            && backfillRoot.GetProperty("schedulerLastAttemptAt").ValueKind
                == JsonValueKind.String
            && backfillRoot.GetProperty("schedulerNextAttemptAt").ValueKind
                == JsonValueKind.String
            && backfillRoot.GetProperty("schedulerLastResult").GetString()
                == "waiting_for_idle"
            && backfillRoot.GetProperty("observedFiles").GetInt32() == 1
            && backfillRoot.GetProperty("completedFiles").GetInt32() == 1
            && Math.Abs(
                backfillRoot.GetProperty("checkpointProgressPercent").GetDouble() - 100)
                < 0.001
            && Math.Abs(
                backfillRoot.GetProperty("observedProgressPercent").GetDouble() - 75.57)
                < 0.001
            && Math.Abs(
                backfillRoot.GetProperty("coveragePercent").GetDouble() - 75.57)
                < 0.001
            && backfillRoot.GetProperty("parseErrors").GetInt64() == 1
            && backfillRoot.GetProperty("skippedOversizedLines").GetInt64() == 0,
            "Backfill API let checkpoint completion override observed source coverage.");
        ExpectNoStore(backfillResponse, "backfill status response");

        schedulerStatus = new HistoryBackfillSchedulerStatus(
            "queued",
            LastAttemptAt: null,
            NextAttemptAt: null,
            LastResult: "complete");
        using var queuedBackfillRequest = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(host.BaseUri!, "api/v1/backfill/status"));
        queuedBackfillRequest.Headers.Add(
            "X-TokenScope-Token",
            accessToken);
        using var queuedBackfillResponse =
            await client.SendAsync(queuedBackfillRequest);
        using var queuedBackfillJson = JsonDocument.Parse(
            await queuedBackfillResponse.Content.ReadAsStringAsync());
        var queuedBackfillRoot = queuedBackfillJson.RootElement;
        Expect(
            queuedBackfillResponse.StatusCode == HttpStatusCode.OK
            && queuedBackfillRoot.GetProperty("executionState").GetString()
                == "queued"
            && queuedBackfillRoot.GetProperty("schedulerState").GetString()
                == "queued"
            && queuedBackfillRoot.GetProperty("schedulerLastAttemptAt").ValueKind
                == JsonValueKind.Null
            && queuedBackfillRoot.GetProperty("schedulerLastResult").GetString()
                == "complete",
            "A queued scheduler was mislabeled as an executing attempt.");
        ExpectNoStore(
            queuedBackfillResponse,
            "queued backfill status response");

        schedulerStatus = new HistoryBackfillSchedulerStatus(
            "waiting_for_idle",
            schedulerAttemptAt,
            schedulerAttemptAt.AddMinutes(1),
            "waiting_for_idle");

        await settings.SaveAsync(
            settings.Current with { HistoryBackfillEnabled = false });
        using var disabledBackfillRequest = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(host.BaseUri!, "api/v1/backfill/status"));
        disabledBackfillRequest.Headers.Add(
            "X-TokenScope-Token",
            accessToken);
        using var disabledBackfillResponse =
            await client.SendAsync(disabledBackfillRequest);
        using var disabledBackfillJson = JsonDocument.Parse(
            await disabledBackfillResponse.Content.ReadAsStringAsync());
        var disabledBackfillRoot = disabledBackfillJson.RootElement;
        Expect(
            disabledBackfillResponse.StatusCode == HttpStatusCode.OK
            && !disabledBackfillRoot.GetProperty("enabled").GetBoolean()
            && disabledBackfillRoot.GetProperty("executionState").GetString()
                == "disabled"
            && disabledBackfillRoot.GetProperty("qualityState").GetString()
                == "partial"
            && disabledBackfillRoot.GetProperty("state").GetString()
                == "partial"
            && disabledBackfillRoot.GetProperty("observedFiles").GetInt32() == 1
            && disabledBackfillRoot.GetProperty("schedulerState").GetString()
                == "waiting_for_idle",
            "Disabled scheduling erased retained history-quality evidence or failed to override execution.");
        ExpectNoStore(
            disabledBackfillResponse,
            "disabled backfill status response");

        await settings.SaveAsync(
            settings.Current with { HistoryBackfillEnabled = true });
        schedulerStatus = new HistoryBackfillSchedulerStatus(
            "complete",
            schedulerAttemptAt.AddMinutes(1),
            schedulerAttemptAt.AddMinutes(31),
            "complete");

        await repository.UpsertSourceDiagnosticAsync(
            new SourceDiagnostic(
                "codex-history-backfill",
                "codex",
                "partial",
                "Historical quality gaps retained: parse_errors=1.",
                backfillUpdatedAt.AddSeconds(1),
                ParsedEvents: 1,
                ParseErrors: 1,
                SkippedOversizedLines: 0,
                CoveragePercent: 100));
        using var completeBackfillRequest = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(host.BaseUri!, "api/v1/backfill/status"));
        completeBackfillRequest.Headers.Add("X-TokenScope-Token", accessToken);
        using var completeBackfillResponse =
            await client.SendAsync(completeBackfillRequest);
        using var completeBackfillJson = JsonDocument.Parse(
            await completeBackfillResponse.Content.ReadAsStringAsync());
        Expect(
            completeBackfillResponse.StatusCode == HttpStatusCode.OK
            && completeBackfillJson.RootElement
                .GetProperty("executionState")
                .GetString() == "complete"
            && completeBackfillJson.RootElement
                .GetProperty("qualityState")
                .GetString() == "partial"
            && completeBackfillJson.RootElement
                .GetProperty("schedulerLastResult")
                .GetString() == "complete"
            && completeBackfillJson.RootElement
                .GetProperty("message")
                .GetString()!
                .Contains(
                    "不证明正式精确历史已经完整",
                    StringComparison.Ordinal),
            "Backfill API did not limit complete to the last observed inventory independently of quality gaps.");
        ExpectNoStore(completeBackfillResponse, "complete backfill status response");

        using var doctorRequest = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(host.BaseUri!, "api/v1/doctor"));
        doctorRequest.Headers.Add("X-TokenScope-Token", accessToken);
        using var doctorResponse = await client.SendAsync(doctorRequest);
        var doctorJson = await doctorResponse.Content.ReadAsStringAsync();
        Expect(
            doctorResponse.StatusCode == HttpStatusCode.OK
            && doctorJson.Contains("\"database\"", StringComparison.Ordinal)
            && doctorJson.Contains("\"state\":\"healthy\"", StringComparison.Ordinal),
            "Source Doctor did not return a healthy database snapshot.");
        ExpectNoStore(doctorResponse, "Source Doctor response");

        using var repairRequest = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(host.BaseUri!, "api/v1/doctor/database/repair"));
        repairRequest.Headers.Add("X-TokenScope-Token", accessToken);
        repairRequest.Content = new StringContent(
            JsonSerializer.Serialize(
                new DatabaseRepairRequest(
                    DryRun: true,
                    Action: DatabaseRepairRequest.BackupAction,
                    Confirmation: null)),
            Encoding.UTF8,
            "application/json");
        using var repairResponse = await client.SendAsync(repairRequest);
        var repairJson = await repairResponse.Content.ReadAsStringAsync();
        Expect(
            repairResponse.StatusCode == HttpStatusCode.OK
            && repairJson.Contains("\"dryRun\":true", StringComparison.Ordinal)
            && repairJson.Contains("\"changed\":false", StringComparison.Ordinal),
            "Doctor repair dry-run was not exposed through the local API.");
        ExpectNoStore(repairResponse, "Doctor repair dry-run response");

        using var disabledSessionsRequest = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(host.BaseUri!, "api/v1/sessions"));
        disabledSessionsRequest.Headers.Add("X-TokenScope-Token", accessToken);
        using var disabledSessionsResponse =
            await client.SendAsync(disabledSessionsRequest);
        var disabledSessionsJson =
            await disabledSessionsResponse.Content.ReadAsStringAsync();
        Expect(
            !disabledSessionsJson.Contains(
                "derivedTitle",
                StringComparison.OrdinalIgnoreCase),
            "The sessions API exposed a title property while content capture was disabled.");
        Expect(
            !disabledSessionsJson.Contains(
                "API derived title must respect capture disable",
                StringComparison.Ordinal),
            "The sessions API exposed title text while content capture was disabled.");

        using var disabledOverviewRequest = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(host.BaseUri!, "api/v1/overview"));
        disabledOverviewRequest.Headers.Add("X-TokenScope-Token", accessToken);
        using var disabledOverviewResponse =
            await client.SendAsync(disabledOverviewRequest);
        var disabledOverviewJson =
            await disabledOverviewResponse.Content.ReadAsStringAsync();
        Expect(
            !disabledOverviewJson.Contains(
                "derivedTitle",
                StringComparison.OrdinalIgnoreCase),
            "The overview API exposed a title property while content capture was disabled.");

        await settings.SaveAsync(
            settings.Current with { CaptureMessageContent = true });
        using var smartSessionsRequest = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(host.BaseUri!, "api/v1/sessions"));
        smartSessionsRequest.Headers.Add("X-TokenScope-Token", accessToken);
        using var smartSessionsResponse =
            await client.SendAsync(smartSessionsRequest);
        var smartSessionsJson =
            await smartSessionsResponse.Content.ReadAsStringAsync();
        Expect(
            !smartSessionsJson.Contains(
                "API derived title must respect capture disable",
                StringComparison.Ordinal),
            "Smart title mode unexpectedly derived a Prompt title.");

        using var detailedSessionsRequest = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(host.BaseUri!, "api/v1/sessions?titleMode=official"));
        detailedSessionsRequest.Headers.Add("X-TokenScope-Token", accessToken);
        using var detailedSessionsResponse =
            await client.SendAsync(detailedSessionsRequest);
        var detailedSessionsJson =
            await detailedSessionsResponse.Content.ReadAsStringAsync();
        Expect(
            detailedSessionsJson.Contains(
                "\"derivedTitle\":\"API derived title must respect capture disable\"",
                StringComparison.Ordinal)
            && detailedSessionsJson.Contains(
                "\"titleProvenance\":\"derived\"",
                StringComparison.Ordinal),
            "Detailed title mode did not return the explicitly requested Prompt context.");
    }
    finally
    {
        await host.StopAsync();
        Environment.SetEnvironmentVariable(loggingLevelKey, previousLoggingLevel);
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(root);
    }
}

static Task WriteCollectorFixtureAsync(
    string path,
    string sessionId,
    DateTimeOffset observedAt,
    long totalTokens)
{
    var sessionMeta = JsonSerializer.Serialize(
        new
        {
            timestamp = observedAt.ToString("O"),
            type = "session_meta",
            payload = new
            {
                id = sessionId,
                cwd = @"C:\fixture\AccessDenied",
                cli_version = "spec"
            }
        });
    var token = JsonSerializer.Serialize(
        new
        {
            timestamp = observedAt.AddSeconds(1).ToString("O"),
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new
                {
                    last_token_usage = new
                    {
                        input_tokens = totalTokens,
                        cached_input_tokens = 0,
                        cache_write_input_tokens = 0,
                        output_tokens = 0,
                        reasoning_output_tokens = 0,
                        total_tokens = totalTokens
                    },
                    total_token_usage = new
                    {
                        input_tokens = totalTokens,
                        cached_input_tokens = 0,
                        cache_write_input_tokens = 0,
                        output_tokens = 0,
                        reasoning_output_tokens = 0,
                        total_tokens = totalTokens
                    },
                    model_context_window = 258400
                }
            }
        });
    return File.WriteAllLinesAsync(path, new[] { sessionMeta, token });
}

static async Task<ReliabilitySourceLifecycleRow> ReadSourceLifecycleAsync(
    string databasePath,
    string sourcePath)
{
    await using var connection = new SqliteConnection($"Data Source={databasePath}");
    await connection.OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText =
        """
        SELECT state, consecutive_missing_scans
        FROM source_lifecycle
        WHERE source_path = $source_path COLLATE NOCASE;
        """;
    command.Parameters.AddWithValue("$source_path", Path.GetFullPath(sourcePath));
    await using var reader = await command.ExecuteReaderAsync();
    if (!await reader.ReadAsync())
    {
        throw new InvalidOperationException(
            $"Source lifecycle row was not found for '{sourcePath}'.");
    }

    return new ReliabilitySourceLifecycleRow(
        reader.GetString(0),
        reader.GetInt32(1));
}

static TokenSample DeltaSample(string key, DateTimeOffset timestamp, long delta)
{
    return DeltaSampleForSession(key, "session-today", timestamp, delta);
}

static TokenSample DeltaSampleForSession(
    string key,
    string sessionId,
    DateTimeOffset timestamp,
    long delta)
{
    var total = new TokenUsage(delta, 0, 0, 0, 0, delta);
    var tokenOrdinal = timestamp.UtcTicks;
    return new TokenSample(
        key,
        "codex",
        sessionId,
        timestamp,
        total,
        total,
        false,
        ProvenanceGrade.LocalExact)
    {
        LogicalEventKey = EventKeyFactory.CreateLogicalToken(
            "codex",
            sessionId,
            tokenOrdinal),
        TokenOrdinal = tokenOrdinal,
        SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(
            timestamp,
            total,
            total,
            null)
    };
}

static SessionSnapshot CreateSession(
    string sessionId,
    DateTimeOffset lastEventAt,
    string projectName)
{
    return new SessionSnapshot
    {
        Provider = "codex",
        SessionId = sessionId,
        SourcePath = sessionId + ".jsonl",
        ProjectPath = Path.Combine(@"C:\fixture", projectName),
        ProjectName = projectName,
        Model = "gpt-5.6",
        StartedAt = lastEventAt.AddMinutes(-10),
        LastEventAt = lastEventAt,
        Coverage = "live_exact",
        Provenance = ProvenanceGrade.LocalExact
    };
}

static async Task WaitForConditionAsync(
    Func<bool> condition,
    TimeSpan timeout,
    string failureMessage)
{
    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
    while (stopwatch.Elapsed < timeout)
    {
        if (condition())
        {
            return;
        }

        await Task.Delay(20);
    }

    throw new InvalidOperationException(failureMessage);
}

static string ExtractFragmentToken(Uri dashboardUri)
{
    var values = dashboardUri.Fragment.TrimStart('#')
        .Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(
            pair =>
            {
                var separator = pair.IndexOf('=');
                return separator < 0
                    ? (Name: Uri.UnescapeDataString(pair), Value: string.Empty)
                    : (
                        Name: Uri.UnescapeDataString(pair[..separator]),
                        Value: Uri.UnescapeDataString(pair[(separator + 1)..]));
            });
    var token = values.FirstOrDefault(
        static value => string.Equals(value.Name, "token", StringComparison.Ordinal)).Value;
    if (string.IsNullOrWhiteSpace(token))
    {
        throw new InvalidOperationException("Dashboard URI did not contain a fragment token.");
    }

    return token;
}

static void ExpectNoStore(HttpResponseMessage response, string description)
{
    Expect(
        response.Headers.CacheControl?.NoStore == true,
        $"{description} did not include Cache-Control: no-store.");
    Expect(
        response.Headers.CacheControl?.Private == true,
        $"{description} did not include Cache-Control: private.");
}

static void Expect(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static async Task ExpectThrowsAsync<TException>(Func<Task> action)
    where TException : Exception
{
    try
    {
        await action();
    }
    catch (TException)
    {
        return;
    }

    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

sealed class RepositoryFixture : IAsyncDisposable
{
    private RepositoryFixture(string root, TelemetryRepository repository)
    {
        Root = root;
        Repository = repository;
    }

    public string Root { get; }

    public TelemetryRepository Repository { get; }

    public static async Task<RepositoryFixture> CreateAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "tokenscope-reliability-specs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var repository = new TelemetryRepository(Path.Combine(root, "spec.db"));
        await repository.InitializeAsync();
        return new RepositoryFixture(root, repository);
    }

    public async ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        await ReliabilityPaths.DeleteDirectoryWithRetryAsync(Root);
    }
}

static class ReliabilityPaths
{
    public static async Task DeleteDirectoryWithRetryAsync(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                await Task.Delay(50 * (attempt + 1));
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                await Task.Delay(50 * (attempt + 1));
            }
        }
    }
}

sealed class ReliabilityToggleDenySourceTreeAccess : ISourceTreeAccess
{
    private readonly PhysicalSourceTreeAccess _inner = new();
    private readonly string _deniedDirectory;

    public ReliabilityToggleDenySourceTreeAccess(string deniedDirectory)
    {
        _deniedDirectory = Path.GetFullPath(deniedDirectory);
    }

    public bool Deny { get; set; } = true;

    public IReadOnlyList<string> GetFiles(string directory, string searchPattern)
    {
        ThrowWhenDenied(directory);
        return _inner.GetFiles(directory, searchPattern);
    }

    public IReadOnlyList<string> GetDirectories(string directory)
    {
        ThrowWhenDenied(directory);
        return _inner.GetDirectories(directory);
    }

    public FileAttributes GetAttributes(string path)
    {
        return _inner.GetAttributes(path);
    }

    public FileInfo GetFileInfo(string path)
    {
        return _inner.GetFileInfo(path);
    }

    private void ThrowWhenDenied(string directory)
    {
        if (Deny
            && string.Equals(
                Path.GetFullPath(directory),
                _deniedDirectory,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Simulated path-level denial.");
        }
    }
}

sealed record ReliabilitySourceLifecycleRow(
    string State,
    int ConsecutiveMissingScans);
