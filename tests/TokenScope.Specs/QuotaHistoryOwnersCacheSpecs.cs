using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

/// <summary>
/// Risk 2 regression guard: QuotaHistoryBook caches owners.ResolveAsync by
/// database identity + sample/observation/link watermarks so warm overview rebuilds
/// execute zero extra owner/competitor SQL queries when nothing changed, while
/// immediately invalidating on new observations, links, revocations, samples,
/// pending updates, same-path database replacement, or out-of-order concurrent reads.
/// </summary>
internal static class QuotaHistoryOwnersCacheSpecs
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-owners-cache-");
        try
        {
            await WarmReuseAndImmediateInvalidationAsync(Path.Combine(root.FullName, "cache.db"));
            await DownsampledResetsParityAndReuseAsync(Path.Combine(root.FullName, "sampled.db"));
            await SamePathDatabaseReplacementNeverReusesStaleOwnersOrLayoutAsync(
                Path.Combine(root.FullName, "replace"));
            await ConcurrentStaleReadCannotOverwriteNewerRevokedCacheAsync(
                Path.Combine(root.FullName, "concurrent.db"));
            await LargerReplacementAfterPoolClearNeverReusesStaleBlocksAsync(
                Path.Combine(root.FullName, "larger-replace"));
            await OldPrefixPendingMismatchRebuildsAfterReplacementAsync(
                Path.Combine(root.FullName, "pending-replace"));
            await ConcurrentHistoryResetCannotDowngradeV3WritesAsync(
                Path.Combine(root.FullName, "layout-race"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static CodexQuotaFetchResult BuildPoll(
        DateTimeOffset endAnchor,
        DateTimeOffset at,
        string accountId,
        char? scope,
        int used = 40,
        bool both = false,
        int secondaryUsed = 20)
    {
        // Keep resets aligned to fixed 5h / 7d cycle boundaries so V12 admission accepts the series cleanly.
        var cycleStart = new DateTimeOffset(at.Year, at.Month, at.Day, at.Hour / 5 * 5, 0, 0, TimeSpan.Zero);
        var primaryReset = cycleStart.AddHours(5).ToUnixTimeSeconds();
        var secondaryReset = endAnchor.AddDays(5).ToUnixTimeSeconds();
        var primary = new { usedPercent = used, windowDurationMins = 300, resetsAt = primaryReset };
        var secondary = both ? new { usedPercent = secondaryUsed, windowDurationMins = 10080, resetsAt = secondaryReset } : null;
        var json = JsonSerializer.Serialize(new
        {
            accountId,
            rateLimitsByLimitId = new { codex = new { planType = "pro", primary, secondary } }
        });
        var native = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, at, at);
        return CodexAppServerQuotaClient.ParseRateLimitsResult(json, at) with
        {
            AccountScopeHash = scope is char ch ? new string(ch, 64) : null,
            AccountScopeProvenance = scope is null ? null : TelemetryRepository.AccountReadEmailScopeSourceV12,
            RateLimitObservations = native.Observations,
            RateLimitAccountLinks = native.AccountLinks
        };
    }

    private static async Task WarmReuseAndImmediateInvalidationAsync(string dbPath)
    {
        var db = new TelemetryRepository(dbPath);
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);

        var end = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var keyA = CodexRateLimitObservationExtractor.AccountScopeHash("acct-A");
        var keyB = CodexRateLimitObservationExtractor.AccountScopeHash("acct-B");
        var keyC = CodexRateLimitObservationExtractor.AccountScopeHash("acct-C");

        CodexQuotaFetchResult Poll(DateTimeOffset at, string accountId, char? scope, int used = 40, bool both = false, int secondaryUsed = 20) =>
            BuildPoll(end, at, accountId, scope, used, both, secondaryUsed);

        Task Collect(CodexQuotaFetchResult poll) =>
            new CodexQuotaCollector(db, _ => Task.FromResult(poll)).CollectOnceAsync();

        // Populate 30 hours of polls across two accounts so 1d window cuts through history.
        for (var h = 30; h >= 1; h--)
        {
            var at = end.AddHours(-h).AddMinutes(10);
            var acct = h > 12 ? "acct-A" : "acct-B";
            var used = 10 + (at.Hour % 5) * 15;
            await Collect(Poll(at, acct, 'a', used: used, both: h % 3 == 0, secondaryUsed: 20 + (30 - h)));
        }
        // Keep one specific poll near the end for link/observation/revocation mutation tests.
        var pivotAt = end.AddMinutes(-5);
        var pivotPoll = Poll(pivotAt, "acct-A", 'a', used: 55, both: true, secondaryUsed: 55);
        await Collect(pivotPoll with { RateLimitAccountLinks = [] });

        // Attach SQLite trace hook on the single pooled connection of `db`.
        db.ClearIdleConnectionPool();
        var poolConnString = PoolConnectionString(dbPath);
        int watermarkSql = 0, ownerResolveSql = 0, competitorSql = 0;

        await using (var probe = new SqliteConnection(poolConnString))
        {
            await probe.OpenAsync();
            SQLitePCL.raw.sqlite3_trace(probe.Handle!, (object _, string sql) =>
            {
                if (sql.Contains("FROM codex_rate_limit_account_links ORDER BY rowid DESC LIMIT 1", StringComparison.OrdinalIgnoreCase))
                {
                    watermarkSql++;
                }
                if (sql.Contains("codex_rate_limit_observations", StringComparison.OrdinalIgnoreCase)
                    && sql.Contains("json_each", StringComparison.OrdinalIgnoreCase))
                {
                    ownerResolveSql++;
                }
                if (sql.Contains("ix_quota_samples_quality_session_time", StringComparison.OrdinalIgnoreCase))
                {
                    competitorSql++;
                }
            }, null);
        }

        async Task<(QuotaHistorySnapshot Snap, int OwnersSql, int CompSql)> TracedReadAsync(int days, DateTimeOffset at)
        {
            watermarkSql = 0;
            ownerResolveSql = 0;
            competitorSql = 0;
            var snap = await db.GetQuotaHistoryWithAccountsAsync(days, at, default);
            var counts = (watermarkSql, ownerResolveSql, competitorSql);
            Require(counts.watermarkSql >= 1,
                $"Traced pooled connection handle did not execute mandatory watermark SQL (days={days}, at={at:O}, watermarkSql={counts.watermarkSql}).");
            await AssertMatchesFullAsync(dbPath, snap, days, at);
            return (snap, counts.ownerResolveSql, counts.competitorSql);
        }

        try
        {
            // 1. Cold read: builds book and resolves owners once.
            var first = await TracedReadAsync(1, end);
            Require(first.Snap.Points.Count >= 20, $"Expected >=20 points in 1d history, got {first.Snap.Points.Count}.");
            Require(first.OwnersSql == 1 && first.CompSql >= 1,
                $"Expected cold read to run owner resolution once, saw owners={first.OwnersSql}, comp={first.CompSql}.");
            Require(FindOwner(first.Snap, pivotAt, "primary") is null, "Unlinked pivot poll must not have an owner yet.");

            // 2. Identical warm read: ZERO owner/competitor queries on the verified same handle.
            var warmSame = await TracedReadAsync(1, end);
            Require(warmSame.OwnersSql == 0 && warmSame.CompSql == 0,
                $"Expected zero extra owner queries on unchanged warm read, saw owners={warmSame.OwnersSql}, comp={warmSame.CompSql}.");

            // 3. Advancing windowEnd (+4s, +30s, and +25m which ages out the oldest poll on the left edge):
            //    Still ZERO owner/competitor queries and exact match with full read!
            foreach (var delta in new[] { TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(25) })
            {
                var moved = await TracedReadAsync(1, end + delta);
                Require(moved.OwnersSql == 0 && moved.CompSql == 0,
                    $"Expected zero extra owner queries on advancing windowEnd (+{delta}), saw owners={moved.OwnersSql}, comp={moved.CompSql}.");
            }

            // 4. Adding a new account link immediately invalidates the cache.
            Require(await db.InsertCodexRateLimitAccountLinksAsync(pivotPoll.RateLimitAccountLinks) == 1,
                "Failed to insert pivot link.");
            var afterLink = await TracedReadAsync(1, end.AddMinutes(26));
            Require(afterLink.OwnersSql == 1,
                $"Expected immediate invalidation after inserting link, saw owners={afterLink.OwnersSql}.");
            Require(FindOwner(afterLink.Snap, pivotAt, "primary") == keyA,
                "Newly linked pivot poll was not attributed after cache invalidation.");

            // Warm again immediately after invalidation -> 0 extra queries.
            var afterLinkWarm = await TracedReadAsync(1, end.AddMinutes(26).AddSeconds(5));
            Require(afterLinkWarm.OwnersSql == 0 && afterLinkWarm.CompSql == 0,
                $"Expected warm hit after link re-resolve, saw owners={afterLinkWarm.OwnersSql}, comp={afterLinkWarm.CompSql}.");

            // 5. Adding a conflicting observation at pivotAt immediately invalidates the cache.
            var baseObs = pivotPoll.RateLimitObservations.Single(o => o.LimitId == "codex");
            var conflictObs = baseObs with { SourceEventKey = "conflict-obs-key", PrimaryUsedPercent = 56 };
            Require(await db.InsertCodexRateLimitObservationsAsync([conflictObs]) == 1,
                "Failed to insert conflicting observation.");
            var afterObs = await TracedReadAsync(1, end.AddMinutes(27));
            Require(afterObs.OwnersSql == 1,
                $"Expected immediate invalidation after inserting observation, saw owners={afterObs.OwnersSql}.");
            Require(FindOwner(afterObs.Snap, pivotAt, "primary") is null,
                "Conflicting observation did not invalidate cached attribution.");

            // Link another poll, warm cache, then insert a REVOKES link -> must invalidate immediately.
            var revAt = end.AddMinutes(-2);
            var revPoll = Poll(revAt, "acct-B", 'a', used: 60);
            await Collect(revPoll);
            var beforeRevoke = await TracedReadAsync(1, end.AddMinutes(28));
            Require(beforeRevoke.OwnersSql == 1 && FindOwner(beforeRevoke.Snap, revAt, "primary") == keyB,
                "Expected revAt poll to resolve to acct-B.");
            var warmBeforeRevoke = await TracedReadAsync(1, end.AddMinutes(28).AddSeconds(4));
            Require(warmBeforeRevoke.OwnersSql == 0 && warmBeforeRevoke.CompSql == 0,
                "Expected warm hit before revocation.");

            var revLink = revPoll.RateLimitAccountLinks.Single();
            var revoke = CodexRateLimitObservationExtractor.CreateAccountLink(
                revLink.ScopeKind, revLink.ScopeRef, null, revLink.AccountScopeHash,
                revLink.EvidenceType, revLink.EvidenceRef, revLink.EvidenceObservedAt,
                end.AddMinutes(29), CodexRateLimitAccountEvidence.Revokes, revLink.LinkKey);
            Require(await db.InsertCodexRateLimitAccountLinksAsync([revoke]) == 1, "Failed to insert revoke link.");
            var afterRevoke = await TracedReadAsync(1, end.AddMinutes(29));
            Require(afterRevoke.OwnersSql == 1 && FindOwner(afterRevoke.Snap, revAt, "primary") is null,
                "Revoking a link did not immediately invalidate cached owner attribution.");

            // 6. Pending quota sample: inserting a pending sample, mutating its admission metadata while
            //    still pending, and finally deciding it must each invalidate cleanly and match full read.
            var pendAt = end.AddMinutes(-1);
            var pendPoll = Poll(pendAt, "acct-A", 'a', used: 62);
            await Collect(pendPoll);
            await TracedReadAsync(1, end.AddMinutes(30));

            await using (var raw = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await raw.OpenAsync();
                await using var cmd = raw.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO quota_samples(event_key, provider, session_id, observed_at, window_name,
                        used_percent, window_minutes, resets_at, plan_type, provenance, source, fetched_at, quality_epoch)
                    VALUES ('pending-comp', 'codex', NULL, $at, 'primary', 62, 300, $reset, 'pro', 'OfficialLive',
                        'codex_app_server_v2', $at, 1);
                    """;
                var pendCycleStart = new DateTimeOffset(pendAt.Year, pendAt.Month, pendAt.Day, pendAt.Hour / 5 * 5, 0, 0, TimeSpan.Zero);
                cmd.Parameters.AddWithValue("$at", pendAt.AddTicks(10).UtcDateTime.ToString("O"));
                cmd.Parameters.AddWithValue("$reset", pendCycleStart.AddHours(5).UtcDateTime.ToString("O"));
                await cmd.ExecuteNonQueryAsync();
            }
            var afterPendingInsert = await TracedReadAsync(1, end.AddMinutes(30).AddSeconds(2));
            Require(afterPendingInsert.OwnersSql == 1, "Inserting pending sample did not invalidate owner cache.");
            var warmWithPending = await TracedReadAsync(1, end.AddMinutes(30).AddSeconds(6));
            Require(warmWithPending.OwnersSql == 0 && warmWithPending.CompSql == 0,
                "Expected warm hit when pending sample metadata is unchanged.");

            // Update pending admission scope in place while keeping state='pending'.
            await using (var raw = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await raw.OpenAsync();
                await using var cmd = raw.CreateCommand();
                cmd.CommandText = """
                    UPDATE quota_sample_admissions
                    SET account_scope_hash = $scope,
                        account_scope_source = $source
                    WHERE event_key = 'pending-comp' AND admission_state = 'pending';
                    """;
                cmd.Parameters.AddWithValue("$scope", new string('a', 64));
                cmd.Parameters.AddWithValue("$source", TelemetryRepository.AccountReadEmailScopeSourceV12);
                await cmd.ExecuteNonQueryAsync();
            }
            var afterPendingUpdate = await TracedReadAsync(1, end.AddMinutes(30).AddSeconds(10));
            Require(afterPendingUpdate.OwnersSql == 1,
                "Updating pending admission metadata did not invalidate owner cache.");

            // Decide pending row as rejected -> invalidates again.
            await using (var raw = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await raw.OpenAsync();
                await using var cmd = raw.CreateCommand();
                cmd.CommandText = """
                    UPDATE quota_sample_admissions
                    SET admission_state = 'rejected',
                        reason_code = 'spec',
                        series_key = $series,
                        material_fingerprint = $fp,
                        decided_at = created_at
                    WHERE event_key = 'pending-comp';
                    """;
                cmd.Parameters.AddWithValue("$series", new string('b', 64));
                cmd.Parameters.AddWithValue("$fp", new string('c', 64));
                await cmd.ExecuteNonQueryAsync();
            }
            var afterDecision = await TracedReadAsync(1, end.AddMinutes(30).AddSeconds(14));
            Require(afterDecision.OwnersSql == 1, "Deciding pending sample did not invalidate owner cache.");

            // 7. Right-edge exact NextExcluded boundary vs +1 tick:
            //    windowEnd == nextPollAt remains excluded (warm hit); windowEnd == nextPollAt + 1 tick includes it (miss).
            var edgeAt = end.AddMinutes(35);
            await Collect(Poll(edgeAt, "acct-B", 'a', used: 66));
            var beforeEdge = await TracedReadAsync(1, edgeAt.AddSeconds(-10));
            Require(beforeEdge.OwnersSql == 1 && beforeEdge.Snap.Points.All(p => p.ObservedAt != edgeAt),
                "Expected poll after windowEnd to be excluded before reaching edgeAt.");

            var exactEdge = await TracedReadAsync(1, edgeAt);
            Require(exactEdge.OwnersSql == 0 && exactEdge.CompSql == 0,
                $"Expected warm hit when windowEnd == nextExcluded ({edgeAt:O}), saw owners={exactEdge.OwnersSql}, comp={exactEdge.CompSql}.");
            Require(exactEdge.Snap.Points.All(p => p.ObservedAt != edgeAt),
                "Right-open windowEnd == edgeAt must still exclude the poll at edgeAt.");

            var plusOneTick = await TracedReadAsync(1, edgeAt.AddTicks(1));
            Require(plusOneTick.OwnersSql == 1,
                $"Advancing windowEnd by 1 tick past edgeAt must invalidate cache, saw owners={plusOneTick.OwnersSql}.");
            Require(FindOwner(plusOneTick.Snap, edgeAt, "primary") == keyB,
                "Newly included right-edge poll at edgeAt was not attributed to acct-B.");

            // 8. Logout (no new writes) preserves existing historical labels on warm cache;
            //    switching accounts with a new write segments the new run without renaming prior runs.
            var afterLogoutIdle = await TracedReadAsync(1, edgeAt.AddMinutes(2));
            Require(afterLogoutIdle.OwnersSql == 0 && afterLogoutIdle.CompSql == 0,
                "Expected warm hit and preserved historical labels when logged out with no writes.");
            Require(FindOwner(afterLogoutIdle.Snap, pendAt, "primary") == keyA
                && FindOwner(afterLogoutIdle.Snap, edgeAt, "primary") == keyB,
                "Logout without new writes must keep prior historical account labels intact.");

            var switchAt = edgeAt.AddMinutes(3);
            await Collect(Poll(switchAt, "acct-C", 'a', used: 70));
            var afterSwitch = await TracedReadAsync(1, switchAt.AddSeconds(5));
            Require(afterSwitch.OwnersSql == 1, "Account-switch write did not invalidate owner cache.");
            Require(FindOwner(afterSwitch.Snap, pendAt, "primary") == keyA
                && FindOwner(afterSwitch.Snap, edgeAt, "primary") == keyB
                && FindOwner(afterSwitch.Snap, switchAt, "primary") == keyC,
                "Account switch must create a new segment without relabeling earlier runs.");
        }
        finally
        {
            await using var detach = new SqliteConnection(poolConnString);
            await detach.OpenAsync();
            SQLitePCL.raw.sqlite3_trace(detach.Handle!, (SQLitePCL.strdelegate_trace)null!, null);
        }
    }

    /// <summary>
    /// Blocker 1 regression: two databases with identical schema, identical quota_samples,
    /// identical observations, and identical trailing link watermark (old: A/A, new: B/A)
    /// swapped at the same file path must never reuse cached owner A or stale layout cache.
    /// </summary>
    private static async Task SamePathDatabaseReplacementNeverReusesStaleOwnersOrLayoutAsync(string rootDir)
    {
        Directory.CreateDirectory(rootDir);
        var dbPath = Path.Combine(rootDir, "active.db");
        var replacementPath = Path.Combine(rootDir, "replacement.db");
        var legacyUnpackedPath = Path.Combine(rootDir, "legacy-unpacked.db");

        var end = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var t1 = end.AddMinutes(-2);
        var t2 = end.AddMinutes(-1);
        var keyA = CodexRateLimitObservationExtractor.AccountScopeHash("acct-A");
        var keyB = CodexRateLimitObservationExtractor.AccountScopeHash("acct-B");

        var db = new TelemetryRepository(dbPath);
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);
        await new CodexQuotaCollector(db, _ => Task.FromResult(BuildPoll(end, t1, "acct-A", 'a', used: 40))).CollectOnceAsync();
        await new CodexQuotaCollector(db, _ => Task.FromResult(BuildPoll(end, t2, "acct-A", 'a', used: 45))).CollectOnceAsync();

        var replacement = new TelemetryRepository(replacementPath);
        await replacement.InitializeAsync(runAccountingQualityDiagnostic: false);
        await new CodexQuotaCollector(replacement, _ => Task.FromResult(BuildPoll(end, t1, "acct-B", 'a', used: 40))).CollectOnceAsync();
        await new CodexQuotaCollector(replacement, _ => Task.FromResult(BuildPoll(end, t2, "acct-A", 'a', used: 45))).CollectOnceAsync();

        // Confirm the adversarial precondition: both databases have identical trailing watermarks.
        var tailOld = await ReadTailWatermarksAsync(dbPath);
        var tailNew = await ReadTailWatermarksAsync(replacementPath);
        Require(tailOld == tailNew,
            $"Test setup failed: expected identical trailing watermarks across old ({tailOld}) and new ({tailNew}) DBs.");

        // Warm the repository's book and owners cache against the old A/A database.
        var warmOld1 = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
        var warmOld2 = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
        Require(FindOwner(warmOld1, t1, "primary") == keyA && FindOwner(warmOld1, t2, "primary") == keyA,
            "Expected initial old DB read to resolve A, A.");
        Require(FindOwner(warmOld2, t1, "primary") == keyA && FindOwner(warmOld2, t2, "primary") == keyA,
            "Expected warm old DB read to resolve A, A.");

        // Overwrite the active database path in place (matching QuotaHistoryBookSpecs.RestoreAsync,
        // deliberately using only SqliteConnection.ClearAllPools without calling db.ClearIdleConnectionPool).
        await CheckpointAndOverwriteAsync(replacementPath, dbPath);

        // Reading again through the SAME TelemetryRepository instance must detect the replaced DB
        // and return B for the first point, matching an independent FollowQuotaHistory=false read.
        var afterReplace = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
        Require(FindOwner(afterReplace, t1, "primary") == keyB,
            $"Same-path DB replacement returned stale owner for first point: expected B ({keyB}), got {FindOwner(afterReplace, t1, "primary") ?? "<null>"}.");
        Require(FindOwner(afterReplace, t2, "primary") == keyA,
            $"Same-path DB replacement returned wrong owner for second point: expected A ({keyA}), got {FindOwner(afterReplace, t2, "primary") ?? "<null>"}.");
        await AssertMatchesFullAsync(dbPath, afterReplace, 1, end);

        // Now overwrite the same path with a legacy unpacked (v2) observation schema DB to prove
        // the RateLimitObservations layout cache is also reset instead of writing packed v3 columns.
        var legacyRepo = new TelemetryRepository(legacyUnpackedPath);
        await legacyRepo.InitializeAsync(runAccountingQualityDiagnostic: false);
        await using (var setup = new SqliteConnection($"Data Source={legacyUnpackedPath};Pooling=False"))
        {
            await setup.OpenAsync();
            await using var cmd = setup.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE codex_rate_limit_observations (
                    source_event_key TEXT PRIMARY KEY,
                    equivalence_key TEXT NOT NULL,
                    source TEXT NOT NULL,
                    thread_id TEXT,
                    page_id TEXT,
                    origin_thread_id TEXT,
                    event_ordinal INTEGER,
                    line_number INTEGER,
                    line_offset INTEGER,
                    collection_item TEXT,
                    first_event_key TEXT,
                    first_scan_file_id INTEGER,
                    observed_at TEXT NOT NULL,
                    observed_at_raw TEXT NOT NULL,
                    fetched_at TEXT,
                    ingested_at TEXT NOT NULL,
                    limit_id TEXT,
                    limit_name TEXT,
                    plan_type TEXT,
                    primary_used_percent REAL,
                    primary_window_minutes INTEGER,
                    primary_resets_at_unix INTEGER,
                    secondary_used_percent REAL,
                    secondary_window_minutes INTEGER,
                    secondary_resets_at_unix INTEGER,
                    credits_balance_text TEXT,
                    credits_balance_e10 INTEGER,
                    credits_has_credits INTEGER,
                    credits_unlimited INTEGER,
                    rate_limit_reached_type TEXT,
                    spend_control_reached_json TEXT,
                    individual_limit_json TEXT,
                    extra_json TEXT,
                    parse_warnings TEXT
                );
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        // Explicitly prove the shared layout cache is warm as v3 on this instance,
        // then swap in the legacy unpacked (v2) database without any intervening
        // history read that would have cleared the layout on its own.
        await db.EnsureCodexRateLimitObservationSchemaAsync();
        Require(ReadCodexObservationLayoutVersion(db) == 3,
            "Expected the explicitly warmed schema layout to be packed v3.");

        await CheckpointAndOverwriteAsync(legacyUnpackedPath, dbPath);
        var legacyObs = BuildPoll(end, end.AddMinutes(-3), "acct-B", 'a', used: 33).RateLimitObservations;
        Require(await db.InsertCodexRateLimitObservationsAsync(legacyObs) == legacyObs.Count,
            "Inserting observations after replacing packed DB with legacy unpacked DB failed.");
        Require(ReadCodexObservationLayoutVersion(db) == 2,
            "Same-path switch to the legacy unpacked DB did not invalidate the warmed v3 layout.");
        var readBack = await db.GetCodexRateLimitObservationsAsync(end.AddMinutes(-4), end);
        Require(readBack.Any(o => o.SourceEventKey == legacyObs[0].SourceEventKey),
            "Observation written after same-path switch to unpacked DB was not persisted.");
    }

    /// <summary>
    /// Regression guard for a replacement database that is longer than the held one:
    /// old DB has 10:01 A/35%, 10:11 A/40%; replacement has the same first row and
    /// old tail key plus 10:11 B/45% and 10:21 A/50%. After ClearAllPools hides the
    /// dead publisher handle, the tail growth alone must not keep the old 10:10 block.
    /// </summary>
    private static async Task LargerReplacementAfterPoolClearNeverReusesStaleBlocksAsync(string rootDir)
    {
        Directory.CreateDirectory(rootDir);
        var dbPath = Path.Combine(rootDir, "active.db");
        var replacementPath = Path.Combine(rootDir, "replacement.db");
        var end = new DateTimeOffset(2026, 12, 20, 11, 0, 0, TimeSpan.Zero);
        var t1 = end.AddMinutes(-59);
        var t2 = end.AddMinutes(-49);
        var t3 = end.AddMinutes(-39);
        var keyA = CodexRateLimitObservationExtractor.AccountScopeHash("acct-A");
        var keyB = CodexRateLimitObservationExtractor.AccountScopeHash("acct-B");

        var db = new TelemetryRepository(dbPath);
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);
        await new CodexQuotaCollector(db, _ => Task.FromResult(BuildPoll(end, t1, "acct-A", 'a', used: 35))).CollectOnceAsync();
        await new CodexQuotaCollector(db, _ => Task.FromResult(BuildPoll(end, t2, "acct-A", 'a', used: 40))).CollectOnceAsync();
        var warmOld = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
        Require(FindOwner(warmOld, t1, "primary") == keyA && FindOwner(warmOld, t2, "primary") == keyA,
            "Old database warm read did not resolve A at 10:01 and 10:11.");

        var replacement = new TelemetryRepository(replacementPath);
        await replacement.InitializeAsync(runAccountingQualityDiagnostic: false);
        await new CodexQuotaCollector(replacement, _ => Task.FromResult(BuildPoll(end, t1, "acct-A", 'a', used: 35))).CollectOnceAsync();
        await new CodexQuotaCollector(replacement, _ => Task.FromResult(BuildPoll(end, t2, "acct-B", 'a', used: 45))).CollectOnceAsync();
        await new CodexQuotaCollector(replacement, _ => Task.FromResult(BuildPoll(end, t3, "acct-A", 'a', used: 50))).CollectOnceAsync();

        await CheckpointAndOverwriteAsync(replacementPath, dbPath);
        var after = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
        Require(FindOwner(after, t1, "primary") == keyA,
            "Replaced database lost owner A at 10:01.");
        Require(FindOwner(after, t2, "primary") == keyB,
            $"Replaced database reused stale owner at 10:11: expected B ({keyB}), got {FindOwner(after, t2, "primary") ?? "<null>"}.");
        Require(after.Points.Single(p => p.ObservedAt == t2 && p.WindowName == "primary").UsedPercent == 45,
            "Replaced database reused stale 40% reading at 10:11.");
        Require(FindOwner(after, t3, "primary") == keyA
            && after.Points.Any(p => p.ObservedAt == t3 && p.WindowName == "primary" && p.UsedPercent == 50),
            "Replaced database did not expose the newly appended 10:21 A/50% reading.");
        Require(db.QuotaBookCounts.Built == 2,
            $"Unproven longer replacement must rebuild the book, saw builds={db.QuotaBookCounts.Built}.");
        await AssertMatchesFullAsync(dbPath, after, 1, end);
    }

    /// <summary>
    /// Regression guard for a replaced database whose old prefix has a sample rejected
    /// in the old ledger and pending in the replacement: verification must compare the
    /// old-prefix pending set and rebuild so the later acceptance of that pending sample
    /// is followed into the history.
    /// </summary>
    private static async Task OldPrefixPendingMismatchRebuildsAfterReplacementAsync(string rootDir)
    {
        Directory.CreateDirectory(rootDir);
        var dbPath = Path.Combine(rootDir, "active.db");
        var replacementPath = Path.Combine(rootDir, "replacement.db");
        var end = new DateTimeOffset(2026, 12, 20, 11, 0, 0, TimeSpan.Zero);
        var tA = end.AddMinutes(-59); // 10:01
        var tP = end.AddMinutes(-49); // 10:11
        var tC = end.AddMinutes(-39); // 10:21
        var tD = end.AddMinutes(-29); // 10:31

        async Task InsertAsync(string path, string key, DateTimeOffset at, double used)
        {
            await using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO quota_samples(event_key, provider, session_id, observed_at, window_name,
                    used_percent, window_minutes, resets_at, plan_type, provenance, source, quality_epoch)
                VALUES ($key, 'codex', 'session-0', $at, 'primary', $used, 300, NULL, 'pro',
                    'OfficialLive', 'codex_jsonl', 1);
                """;
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$at", at.UtcDateTime.ToString("O"));
            cmd.Parameters.AddWithValue("$used", used);
            await cmd.ExecuteNonQueryAsync();
        }

        async Task DecideAsync(string path, string key, string state)
        {
            await using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE quota_sample_admissions
                SET admission_state = $state, reason_code = 'legacy_current_v12', decided_at = created_at
                WHERE event_key = $key;
                """;
            cmd.Parameters.AddWithValue("$state", state);
            cmd.Parameters.AddWithValue("$key", key);
            await cmd.ExecuteNonQueryAsync();
        }

        var db = new TelemetryRepository(dbPath);
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);
        await InsertAsync(dbPath, "hist-a", tA, 35);
        await DecideAsync(dbPath, "hist-a", "accepted");
        await InsertAsync(dbPath, "hist-p", tP, 40);
        await DecideAsync(dbPath, "hist-p", "rejected");
        var oldFirst = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
        Require(oldFirst.Points.Any(p => p.ObservedAt == tA && p.WindowName == "primary" && p.UsedPercent == 35),
            "Old database did not show accepted 10:01 A.");
        Require(oldFirst.Points.All(p => p.ObservedAt != tP),
            "Rejected 10:11 P appeared in the old database.");
        await AssertMatchesFullAsync(dbPath, oldFirst, 1, end);

        await InsertAsync(dbPath, "hist-c", tC, 45);
        await DecideAsync(dbPath, "hist-c", "accepted");
        var oldSecond = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
        Require(oldSecond.Points.Any(p => p.ObservedAt == tC && p.WindowName == "primary" && p.UsedPercent == 45),
            "Old database did not follow accepted 10:21 C.");
        await AssertMatchesFullAsync(dbPath, oldSecond, 1, end);

        var replacement = new TelemetryRepository(replacementPath);
        await replacement.InitializeAsync(runAccountingQualityDiagnostic: false);
        await InsertAsync(replacementPath, "hist-a", tA, 35);
        await DecideAsync(replacementPath, "hist-a", "accepted");
        await InsertAsync(replacementPath, "hist-p", tP, 40); // stays pending in the replacement
        await InsertAsync(replacementPath, "hist-c", tC, 45);
        await DecideAsync(replacementPath, "hist-c", "accepted");
        await InsertAsync(replacementPath, "hist-d", tD, 50);
        await DecideAsync(replacementPath, "hist-d", "accepted");

        await CheckpointAndOverwriteAsync(replacementPath, dbPath);
        var afterSwap = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
        Require(afterSwap.Points.Any(p => p.ObservedAt == tA && p.WindowName == "primary" && p.UsedPercent == 35)
            && afterSwap.Points.Any(p => p.ObservedAt == tC && p.WindowName == "primary" && p.UsedPercent == 45)
            && afterSwap.Points.Any(p => p.ObservedAt == tD && p.WindowName == "primary" && p.UsedPercent == 50),
            "Replacement read did not show accepted A, C, and D.");
        Require(afterSwap.Points.All(p => p.ObservedAt != tP),
            "Pending 10:11 P appeared in the replacement history before acceptance.");
        await AssertMatchesFullAsync(dbPath, afterSwap, 1, end);
        Require(db.QuotaBookCounts.Built == 2,
            $"Replacement with changed old-prefix pending set must rebuild the book, saw builds={db.QuotaBookCounts.Built}.");

        await DecideAsync(dbPath, "hist-p", "accepted");
        var afterAccept = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
        var pointP = afterAccept.Points.SingleOrDefault(p => p.ObservedAt == tP && p.WindowName == "primary");
        Require(pointP is not null && pointP.UsedPercent == 40,
            "Accepting replacement-only pending 10:11 P was not followed into the history.");
        Require(afterAccept.Points.Any(p => p.ObservedAt == tA && p.WindowName == "primary" && p.UsedPercent == 35)
            && afterAccept.Points.Any(p => p.ObservedAt == tC && p.WindowName == "primary" && p.UsedPercent == 45)
            && afterAccept.Points.Any(p => p.ObservedAt == tD && p.WindowName == "primary" && p.UsedPercent == 50),
            "Accepted history lost A, C, or D after following 10:11 P.");
        await AssertMatchesFullAsync(dbPath, afterAccept, 1, end);
        Require(db.QuotaBookCounts.Built == 2,
            $"Following a decided pending reading must reuse the rebuilt book, saw builds={db.QuotaBookCounts.Built}.");
    }

    /// <summary>
    /// Regression guard for concurrent layout cache clearing between Ensure and the
    /// INSERT column choice, covering both InsertCodexRateLimitObservationsAsync and
    /// PublishCodexRateLimitScanChunkAsync on a packed v3 database.
    /// </summary>
    private static async Task ConcurrentHistoryResetCannotDowngradeV3WritesAsync(string rootDir)
    {
        Directory.CreateDirectory(rootDir);
        await ConcurrentLayoutResetEntryAsync(Path.Combine(rootDir, "insert.db"), scanChunk: false);
        await ConcurrentLayoutResetEntryAsync(Path.Combine(rootDir, "chunk.db"), scanChunk: true);
    }

    private static async Task ConcurrentLayoutResetEntryAsync(string dbPath, bool scanChunk)
    {
        var db = new TelemetryRepository(dbPath);
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);
        var end = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var keyB = CodexRateLimitObservationExtractor.AccountScopeHash("acct-B");
        await new CodexQuotaCollector(db, _ => Task.FromResult(BuildPoll(end, end.AddMinutes(-5), "acct-A", 'a', used: 35))).CollectOnceAsync();
        await db.EnsureCodexRateLimitObservationSchemaAsync();
        Require(ReadCodexObservationLayoutVersion(db) == 3,
            "Expected packed v3 observation layout before the concurrent reset.");
        _ = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);

        var writeAt = end.AddMinutes(-1);
        var poll = BuildPoll(end, writeAt, "acct-B", 'b', used: 45);
        Require(poll.RateLimitObservations.Count > 0 && poll.RateLimitAccountLinks.Count > 0,
            "Test setup failed to build an observation with a native account link.");
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = 1;
        db.BeforeCodexRateLimitObservationInsertAsync = async ct =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                paused.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
        };

        Task<int> writeTask;
        if (scanChunk)
        {
            var checkpoint = new CodexRateLimitScanCheckpoint
            {
                SourcePath = Path.Combine(Path.GetDirectoryName(dbPath)!, "rollout.jsonl"),
                RootKind = "sessions",
                Format = "jsonl",
                State = "complete",
                LastWriteUtc = writeAt,
                UpdatedAt = writeAt
            };
            writeTask = WriteChunkAsync();
            async Task<int> WriteChunkAsync()
            {
                var published = await db.PublishCodexRateLimitScanChunkAsync(
                    poll.RateLimitObservations, poll.RateLimitAccountLinks, checkpoint, default);
                Require(published.InsertedObservations == poll.RateLimitObservations.Count
                    && published.InsertedLinks == poll.RateLimitAccountLinks.Count,
                    $"Scan chunk inserted observations={published.InsertedObservations}, links={published.InsertedLinks}.");
                return published.InsertedObservations;
            }
        }
        else
        {
            writeTask = db.InsertCodexRateLimitObservationsAsync(poll.RateLimitObservations);
        }

        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (scanChunk)
        {
            db.ClearIdleConnectionPool();
        }
        else
        {
            // Expanding the history range forces a book rebuild, which resets the
            // observation layout cache for this repository instance.
            _ = await db.GetQuotaHistoryWithAccountsAsync(7, end, default);
        }

        Require(IsCodexObservationLayoutCacheEmpty(db),
            "Test setup failed: concurrent reset did not empty the shared layout cache.");
        release.TrySetResult();
        try
        {
            Require(await writeTask.WaitAsync(TimeSpan.FromSeconds(5)) == poll.RateLimitObservations.Count,
                "Writer did not insert every observation after the concurrent layout reset.");
        }
        finally
        {
            db.BeforeCodexRateLimitObservationInsertAsync = null;
        }

        var readBack = await db.GetCodexRateLimitObservationsAsync(writeAt.AddSeconds(-1), writeAt.AddSeconds(1));
        Require(readBack.Any(o => o.SourceEventKey == poll.RateLimitObservations[0].SourceEventKey),
            "Observation written after the concurrent layout reset was not persisted.");
        if (scanChunk)
        {
            var stats = await db.GetCodexRateLimitObservationStatsAsync();
            Require(stats.AccountLinks >= poll.RateLimitAccountLinks.Count,
                $"Account links written by the scan chunk were not persisted (links={stats.AccountLinks}).");
            var persisted = readBack.Single(o => o.SourceEventKey == poll.RateLimitObservations[0].SourceEventKey);
            Require(persisted.AccountScopeHash == keyB && persisted.AccountState == "scoped",
                $"Scan chunk observation {persisted.SourceEventKey} was not attributed to acct-B ({keyB}); "
                + $"got scope={persisted.AccountScopeHash ?? "<null>"}, state={persisted.AccountState ?? "<null>"}.");
        }
    }

    private static int ReadCodexObservationLayoutVersion(TelemetryRepository db)
    {
        var field = typeof(TelemetryRepository).GetField(
            "_codexRateLimitObservationLayout",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Require(field is not null, "TelemetryRepository layout cache field is missing.");
        var cache = field!.GetValue(db);
        Require(cache is not null, "Expected a populated observation layout cache.");
        var property = cache!.GetType().GetProperty("LayoutVersion", BindingFlags.Instance | BindingFlags.Public);
        Require(property is not null, "Observation layout cache LayoutVersion property is missing.");
        var value = property!.GetValue(cache);
        Require(value is int, "Observation layout cache LayoutVersion was not an int.");
        return (int)value!;
    }

    private static bool IsCodexObservationLayoutCacheEmpty(TelemetryRepository db)
    {
        var field = typeof(TelemetryRepository).GetField(
            "_codexRateLimitObservationLayout",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Require(field is not null, "TelemetryRepository layout cache field is missing.");
        return field!.GetValue(db) is null;
    }

    /// <summary>
    /// Deterministic interleaving test: an older read pins snapshot S1 (pre-revoke) inside
    /// _quotaBookGate and pauses before reading the owners cache; a revocation commits and
    /// a newer read publishes the post-revoke cache; the older read resumes last and must
    /// NOT overwrite the newer cache, so the subsequent read observes revoked attribution
    /// with zero duplicate owner/competitor SQL.
    /// </summary>
    private static async Task ConcurrentStaleReadCannotOverwriteNewerRevokedCacheAsync(string dbPath)
    {
        var db = new TelemetryRepository(dbPath);
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);

        var end = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var baseAt = end.AddMinutes(-5);
        var revAt = end.AddMinutes(-2);
        var keyB = CodexRateLimitObservationExtractor.AccountScopeHash("acct-B");

        await new CodexQuotaCollector(db, _ => Task.FromResult(BuildPoll(end, baseAt, "acct-A", 'a', used: 35))).CollectOnceAsync();
        var revPoll = BuildPoll(end, revAt, "acct-B", 'a', used: 50);
        await new CodexQuotaCollector(db, _ => Task.FromResult(revPoll)).CollectOnceAsync();
        var revLink = revPoll.RateLimitAccountLinks.Single();

        // Pre-attach trace hooks to TWO concurrently opened pooled connections so both
        // concurrent readers and the follow-up read run on traced handles.
        db.ClearIdleConnectionPool();
        var poolConnString = PoolConnectionString(dbPath);
        int watermarkSql = 0, ownerResolveSql = 0, competitorSql = 0;

        void AttachTrace(SqliteConnection connection)
        {
            SQLitePCL.raw.sqlite3_trace(connection.Handle!, (object _, string sql) =>
            {
                if (sql.Contains("FROM codex_rate_limit_account_links ORDER BY rowid DESC LIMIT 1", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref watermarkSql);
                }
                if (sql.Contains("codex_rate_limit_observations", StringComparison.OrdinalIgnoreCase)
                    && sql.Contains("json_each", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref ownerResolveSql);
                }
                if (sql.Contains("ix_quota_samples_quality_session_time", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref competitorSql);
                }
            }, null);
        }

        var preOpened = new List<SqliteConnection>();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var conn = new SqliteConnection(poolConnString);
                preOpened.Add(conn);
                await conn.OpenAsync();
                AttachTrace(conn);
            }
        }
        finally
        {
            foreach (var conn in preOpened) await conn.DisposeAsync();
        }

        // Prime layout cache on one of the traced pooled connections before interleaving.
        await db.EnsureCodexRateLimitObservationSchemaAsync();

        var oldReadPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = 1;

        try
        {
            SetBeforeQuotaOwnersResolveHook(db, async ct =>
            {
                if (Interlocked.Exchange(ref armed, 0) == 1)
                {
                    oldReadPaused.TrySetResult();
                    await releaseOldRead.Task.WaitAsync(ct);
                }
            });

            // 1. Start old read: pins pre-revoke snapshot S1 and receives readGeneration=1, then pauses.
            var oldReadTask = db.GetQuotaHistoryWithAccountsAsync(1, end, default);
            await oldReadPaused.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 2. While old read is paused, commit revocation and run newer read (readGeneration=2).
            var revoke = CodexRateLimitObservationExtractor.CreateAccountLink(
                revLink.ScopeKind, revLink.ScopeRef, null, revLink.AccountScopeHash,
                revLink.EvidenceType, revLink.EvidenceRef, revLink.EvidenceObservedAt,
                end.AddSeconds(-10), CodexRateLimitAccountEvidence.Revokes, revLink.LinkKey);
            Require(await db.InsertCodexRateLimitAccountLinksAsync([revoke]) == 1,
                "Failed to insert concurrent revoke link.");

            var newReadSnap = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
            Require(FindOwner(newReadSnap, revAt, "primary") is null,
                "Newer concurrent read did not observe the committed revocation.");

            // 3. Resume old read: sees newer cache as priorCached, resolves S1 (acct-B),
            //    and must be rejected from overwriting the newer revoked cache.
            releaseOldRead.TrySetResult();
            var oldReadSnap = await oldReadTask.WaitAsync(TimeSpan.FromSeconds(5));
            Require(FindOwner(oldReadSnap, revAt, "primary") == keyB,
                "Old concurrent read did not run against its pre-revoke snapshot.");

            TryClearBeforeQuotaOwnersResolveHook(db);

            // 4. Subsequent read must hit the newer revoked cache on a traced handle with
            //    0 owner/competitor SQL and must NOT restore acct-B.
            Interlocked.Exchange(ref watermarkSql, 0);
            Interlocked.Exchange(ref ownerResolveSql, 0);
            Interlocked.Exchange(ref competitorSql, 0);

            var nextSnap = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
            var seenWatermark = Volatile.Read(ref watermarkSql);
            var seenOwners = Volatile.Read(ref ownerResolveSql);
            var seenComp = Volatile.Read(ref competitorSql);

            Require(seenWatermark >= 1,
                $"Expected traced pooled connection to execute watermark SQL after concurrent interleave, saw {seenWatermark}.");
            Require(FindOwner(nextSnap, revAt, "primary") is null,
                "Stale concurrent read restored revoked attribution.");
            Require(seenOwners == 0 && seenComp == 0,
                $"Stale concurrent read evicted or overwrote newer revoked cache (owners={seenOwners}, comp={seenComp}).");
            await AssertMatchesFullAsync(dbPath, nextSnap, 1, end);
        }
        finally
        {
            TryClearBeforeQuotaOwnersResolveHook(db);
            releaseOldRead.TrySetResult();
            var detachConns = new List<SqliteConnection>();
            try
            {
                for (var i = 0; i < 2; i++)
                {
                    var conn = new SqliteConnection(poolConnString);
                    detachConns.Add(conn);
                    await conn.OpenAsync();
                    SQLitePCL.raw.sqlite3_trace(conn.Handle!, (SQLitePCL.strdelegate_trace)null!, null);
                }
            }
            finally
            {
                foreach (var conn in detachConns) await conn.DisposeAsync();
                db.ClearIdleConnectionPool();
            }
        }
    }

    private static async Task<(long SampleRow, string? SampleKey, long ObsRow, string? ObsKey, long LinkRow, string? LinkKey, long PendingCount)>
        ReadTailWatermarksAsync(string dbPath)
    {
        await using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT rowid FROM quota_samples ORDER BY rowid DESC LIMIT 1),
                   (SELECT event_key FROM quota_samples ORDER BY rowid DESC LIMIT 1),
                   (SELECT rowid FROM codex_rate_limit_observations ORDER BY rowid DESC LIMIT 1),
                   (SELECT source_event_key FROM codex_rate_limit_observations ORDER BY rowid DESC LIMIT 1),
                   (SELECT rowid FROM codex_rate_limit_account_links ORDER BY rowid DESC LIMIT 1),
                   (SELECT link_key FROM codex_rate_limit_account_links ORDER BY rowid DESC LIMIT 1),
                   (SELECT COUNT(*) FROM quota_sample_admissions WHERE admission_state = 'pending');
            """;
        await using var r = await cmd.ExecuteReaderAsync();
        Require(await r.ReadAsync(), "Failed to read tail watermarks.");
        return (
            r.IsDBNull(0) ? 0 : r.GetInt64(0),
            r.IsDBNull(1) ? null : r.GetString(1),
            r.IsDBNull(2) ? 0 : r.GetInt64(2),
            r.IsDBNull(3) ? null : r.GetString(3),
            r.IsDBNull(4) ? 0 : r.GetInt64(4),
            r.IsDBNull(5) ? null : r.GetString(5),
            r.GetInt64(6));
    }

    private static async Task CheckpointAndOverwriteAsync(string sourcePath, string destinationPath)
    {
        foreach (var path in new[] { sourcePath, destinationPath })
        {
            await using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            await cmd.ExecuteNonQueryAsync();
        }

        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = destinationPath + suffix;
            if (File.Exists(sidecar)) File.Delete(sidecar);
        }

        File.Copy(sourcePath, destinationPath, overwrite: true);
    }

    private static async Task DownsampledResetsParityAndReuseAsync(string dbPath)
    {
        var db = new TelemetryRepository(dbPath);
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);
        var start = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var scope = new QuotaAccountScopeV12(new string('a', 64), TelemetryRepository.AccountReadEmailScopeSourceV12);
        var samples = new List<QuotaSampleEnvelopeV12>();
        var observations = new List<CodexRateLimitObservation>();
        var links = new List<CodexRateLimitAccountLink>();
        for (var i = 0; i < 2000; i++)
        {
            var at = start.AddMinutes(i);
            var used = i is >= 20 and <= 40 or >= 200 and <= 220 ? 15 : 80;
            var id = i is >= 200 and <= 220 ? "acct-B" : "acct-A";
            var json = JsonSerializer.Serialize(new
            {
                accountId = id,
                rateLimits = new
                {
                    limitId = "codex",
                    primary = new { usedPercent = used, windowDurationMins = 10080, resetsAt = start.AddDays(7).ToUnixTimeSeconds() }
                }
            });
            var quota = CodexAppServerQuotaClient.ParseRateLimitsResult(json, at).Windows.Single();
            var key = EventKeyFactory.CreateCodexQuotaPoll(quota.Source, quota.WindowName, quota.ResetsAt, at);
            samples.Add(TelemetryRepository.CreateQuotaEnvelopeV12(new(key, "codex", null, at, quota), scope));
            var native = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, at, at);
            observations.AddRange(native.Observations);
            links.AddRange(native.AccountLinks);
        }
        await db.StoreQuotaSamplesV12Async(samples);
        await db.InsertCodexRateLimitObservationsAsync(observations);
        await db.InsertCodexRateLimitAccountLinksAsync(links);

        var end = start.AddDays(3);
        var first = await db.GetQuotaHistoryWithAccountsAsync(3, end, default);
        Require(first.Points.Count == 1500 && first.ResetEvents.Count >= 2 && first.AccountRuns is { Count: >= 2 },
            "Expected downsampled points, resets, and multi-account runs.");
        await AssertMatchesFullAsync(dbPath, first, 3, end);

        // Second call (cached) + shifted call must still match full read bit-for-bit
        // (verifying AttributeResets / VisibleRuns never duplicate or mutate cached runs).
        var second = await db.GetQuotaHistoryWithAccountsAsync(3, end, default);
        await AssertMatchesFullAsync(dbPath, second, 3, end);
        var shifted = await db.GetQuotaHistoryWithAccountsAsync(3, end.AddMinutes(10), default);
        await AssertMatchesFullAsync(dbPath, shifted, 3, end.AddMinutes(10));
    }

    private static string? FindOwner(QuotaHistorySnapshot snap, DateTimeOffset at, string slot)
    {
        var point = snap.Points.Single(p => p.ObservedAt == at && p.WindowName == slot);
        return snap.AccountRuns?.SingleOrDefault(r =>
            r.WindowName == slot && r.SeriesKey == point.SeriesKey
            && r.From <= at && r.Through >= at)?.AccountKey;
    }

    private static async Task AssertMatchesFullAsync(string dbPath, QuotaHistorySnapshot warm, int days, DateTimeOffset end)
    {
        var fullRepo = new TelemetryRepository(dbPath) { FollowQuotaHistory = false };
        var full = await fullRepo.GetQuotaHistoryWithAccountsAsync(days, end, default);
        var a = JsonSerializer.Serialize(warm, Wire);
        var b = JsonSerializer.Serialize(full, Wire);
        if (a == b) return;
        var idx = a.Zip(b).TakeWhile(pair => pair.First == pair.Second).Count();
        throw new InvalidOperationException(
            $"Cached owners history diverged from full read at char {idx} (days={days}, end={end:O}).\n"
            + $"warm: {a[Math.Max(0, idx - 200)..Math.Min(a.Length, idx + 200)]}\n"
            + $"full: {b[Math.Max(0, idx - 200)..Math.Min(b.Length, idx + 200)]}");
    }

    private static string PoolConnectionString(string dbPath) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(dbPath),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            ForeignKeys = true,
            DefaultTimeout = 10
        }.ToString();

    private static void SetBeforeQuotaOwnersResolveHook(
        TelemetryRepository repository,
        Func<CancellationToken, Task>? hook)
    {
        var prop = typeof(TelemetryRepository).GetProperty(
            "BeforeQuotaOwnersResolveAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Require(prop is not null, "TelemetryRepository.BeforeQuotaOwnersResolveAsync hook is missing.");
        prop!.SetValue(repository, hook);
    }

    private static void TryClearBeforeQuotaOwnersResolveHook(TelemetryRepository repository)
    {
        var prop = typeof(TelemetryRepository).GetProperty(
            "BeforeQuotaOwnersResolveAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        prop?.SetValue(repository, null);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
