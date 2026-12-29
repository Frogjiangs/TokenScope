using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

/// <summary>
/// Risk 1 regression guard: after ANALYZE with zero revoke links, active-link
/// predicates (including live identity, split-write peer confirmation, and the
/// observation scopes view on both fresh and upgraded legacy DBs) must never
/// degrade to a full table scan (SCAN r) of codex_rate_limit_account_links,
/// and must preserve exact revocation semantics across pre-existing non-null
/// revokes, NULL targets, same-timestamp revokes, and cross-account targets.
/// </summary>
internal static class RateLimitRevokePlanSpecs
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("ts-rl-revoke-plan-");
        try
        {
            await FreshDatabaseUsesIndexAfterAnalyzeWithZeroRevokesAsync(
                Path.Combine(root.FullName, "fresh.db"));
            await UpgradedLegacyViewUsesPartialIndexAfterAnalyzeAsync(
                Path.Combine(root.FullName, "legacy-zero-revokes.db"));
            await LegacyUpgradeAndBetweenParityWithPreExistingRevokesAsync(
                Path.Combine(root.FullName, "legacy-pre-revokes.db"),
                Path.Combine(root.FullName, "fresh-parity.db"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    private static async Task FreshDatabaseUsesIndexAfterAnalyzeWithZeroRevokesAsync(string dbPath)
    {
        var db = new TelemetryRepository(dbPath);
        await db.InitializeAsync(runAccountingQualityDiagnostic: false);
        await db.EnsureCodexRateLimitObservationSchemaAsync();

        var now = DateTimeOffset.FromUnixTimeMilliseconds(
            DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeMilliseconds());
        var reset = now.AddHours(3).ToUnixTimeSeconds();
        var scopeHash = new string('a', 64);

        // Seed 2,000 observations and 2,000 assert links with zero revokes.
        var obs = new List<CodexRateLimitObservation>(2000);
        var links = new List<CodexRateLimitAccountLink>(2000);
        for (var i = 0; i < 2000; i++)
        {
            var at = now.AddSeconds(-3000 + i);
            var json = JsonSerializer.Serialize(new
            {
                accountId = i % 2 == 0 ? "acct-alpha" : "acct-beta",
                rateLimitsByLimitId = new
                {
                    codex = new
                    {
                        planType = "pro",
                        primary = new { usedPercent = 10 + (i % 50), windowDurationMins = 300, resetsAt = reset }
                    }
                }
            });
            var extracted = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, at, at);
            obs.AddRange(extracted.Observations);
            links.AddRange(extracted.AccountLinks);
        }
        Require(await db.InsertCodexRateLimitObservationsAsync(obs) == 2000, "Expected 2,000 seeded observations.");
        Require(await db.InsertCodexRateLimitAccountLinksAsync(links) == 2000, "Expected 2,000 seeded assert links.");

        // Add a live split-write pair at `now` so GetQuotaWindowsAsync exercises both
        // ResolveLiveQuotaIdentityAsync and ConfirmsSplitWriteAsync.
        CodexQuotaFetchResult BuildPoll(bool both)
        {
            var primary = new { usedPercent = 42, windowDurationMins = 300, resetsAt = reset };
            var secondary = both ? new { usedPercent = 18, windowDurationMins = 10080, resetsAt = reset + 86400 } : null;
            var json = JsonSerializer.Serialize(new
            {
                accountId = "acct-alpha",
                rateLimitsByLimitId = new { codex = new { planType = "pro", primary, secondary } }
            });
            var extracted = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, now, now);
            return CodexAppServerQuotaClient.ParseRateLimitsResult(json, now) with
            {
                AccountScopeHash = scopeHash,
                AccountScopeProvenance = TelemetryRepository.AccountReadEmailScopeSourceV12,
                RateLimitObservations = extracted.Observations,
                RateLimitAccountLinks = extracted.AccountLinks
            };
        }

        var collector = new CodexQuotaCollector(db, _ => Task.FromResult(BuildPoll(both: false)));
        await collector.CollectOnceAsync();
        var splitCollector = new CodexQuotaCollector(db, _ => Task.FromResult(BuildPoll(both: true)));
        await splitCollector.CollectOnceAsync();

        // Run ANALYZE with 0 revokes rows (every revokes_link_key is NULL).
        await using (var admin = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await admin.OpenAsync();
            await using var cmd = admin.CreateCommand();
            cmd.CommandText = """
                ANALYZE;
                SELECT COUNT(*) FROM codex_rate_limit_account_links WHERE revokes_link_key IS NOT NULL;
                """;
            Require(Convert.ToInt64(await cmd.ExecuteScalarAsync()) == 0, "Expected zero revoke rows.");
        }

        // Attach trace to the pooled connection used by TelemetryRepository.
        db.ClearIdleConnectionPool();
        var traced = new List<string>();
        var poolConnString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(dbPath),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            ForeignKeys = true,
            DefaultTimeout = 10
        }.ToString();

        await using (var probe = new SqliteConnection(poolConnString))
        {
            await probe.OpenAsync();
            SQLitePCL.raw.sqlite3_trace(probe.Handle!, (object _, string sql) =>
            {
                if (sql.Contains("codex_rate_limit_account_links", StringComparison.OrdinalIgnoreCase)
                    || sql.Contains("codex_rate_limit_observation_scopes_v2", StringComparison.OrdinalIgnoreCase))
                {
                    traced.Add(sql);
                }
            }, null);
        }

        try
        {
            var windows = await db.GetQuotaWindowsAsync("codex");
            var keyAlpha = CodexRateLimitObservationExtractor.AccountScopeHash("acct-alpha");
            Require(windows.Single(w => w.WindowName == "primary").AccountKey == keyAlpha
                && windows.Single(w => w.WindowName == "secondary").AccountKey == keyAlpha,
                "Split-write live attribution failed after ANALYZE.");

            var readObs = await db.GetCodexRateLimitObservationsAsync(now.AddSeconds(-1), now.AddSeconds(1));
            Require(readObs.Count >= 2 && readObs.All(o => o.AccountState == "scoped" && o.AccountScopeHash == keyAlpha),
                "Observation scope view failed after ANALYZE.");

            // Individually verify all 3 distinct scope-joined SQL paths actually executed:
            // 1. ResolveLiveQuotaIdentityAsync (selects o.first_event_key, s.account_state)
            // 2. ConfirmsSplitWriteAsync peer check (filters _used_percent IS NULL AND _used_percent IS NOT NULL)
            // 3. GetCodexRateLimitObservationsAsync (selects s.analysis_group_key)
            var scopeJoined = traced
                .Where(s => s.Contains("JOIN codex_rate_limit_observation_scopes_v2", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var liveIdentitySql = scopeJoined.FirstOrDefault(s =>
                s.Contains("o.first_event_key", StringComparison.OrdinalIgnoreCase)
                && s.Contains("s.account_state", StringComparison.OrdinalIgnoreCase)
                && !s.Contains("s.analysis_group_key", StringComparison.OrdinalIgnoreCase));
            var splitPeerSql = scopeJoined.FirstOrDefault(s =>
                s.Contains("_used_percent IS NULL", StringComparison.OrdinalIgnoreCase)
                && s.Contains("_used_percent IS NOT NULL", StringComparison.OrdinalIgnoreCase));
            var observationViewSql = scopeJoined.FirstOrDefault(s =>
                s.Contains("s.analysis_group_key", StringComparison.OrdinalIgnoreCase));

            Require(liveIdentitySql is not null, "Expected ResolveLiveQuotaIdentityAsync SQL to be traced.");
            Require(splitPeerSql is not null,
                "Expected ConfirmsSplitWriteAsync peer SQL (TelemetryRepository.QuotaHistoryOwners.cs) to be traced.");
            Require(observationViewSql is not null, "Expected GetCodexRateLimitObservationsAsync SQL to be traced.");

            var verifiedQueries = new[] { liveIdentitySql!, splitPeerSql!, observationViewSql! };
            await AssertNoRevokeTableScanAsync(dbPath, verifiedQueries, "fresh analyzed DB (0 revokes)");

            await using (var verifyIdx = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False"))
            {
                await verifyIdx.OpenAsync();
                await using var cmd = verifyIdx.CreateCommand();
                cmd.CommandText = """
                    SELECT sql FROM sqlite_schema
                    WHERE type = 'index' AND name = 'ix_crlal_revokes_nonnull';
                    """;
                var partialIndexSql = await cmd.ExecuteScalarAsync() as string;
                Require(partialIndexSql is not null
                    && partialIndexSql.Contains("revokes_link_key IS NOT NULL", StringComparison.OrdinalIgnoreCase),
                    "Missing partial index ix_crlal_revokes_nonnull on codex_rate_limit_account_links.");
            }

            // Revoking a link must still immediately remove its account attribution,
            // and re-running ANALYZE with 1 revoke row must still never scan r.
            var targetObs = readObs[0];
            var targetLink = await ReadLinkForScopeAsync(dbPath, targetObs.SourceEventKey);
            var revoke = CodexRateLimitObservationExtractor.CreateAccountLink(
                targetLink.ScopeKind, targetLink.ScopeRef, null, targetLink.AccountScopeHash,
                targetLink.EvidenceType, targetLink.EvidenceRef, targetLink.EvidenceObservedAt,
                now.AddSeconds(5), CodexRateLimitAccountEvidence.Revokes, targetLink.LinkKey);
            Require(await db.InsertCodexRateLimitAccountLinksAsync([revoke]) == 1, "Failed to insert revoke link.");

            var afterRevoke = (await db.GetCodexRateLimitObservationsAsync(now.AddSeconds(-1), now.AddSeconds(1)))
                .Single(o => o.SourceEventKey == targetObs.SourceEventKey);
            Require(afterRevoke.AccountState == "unscoped" && afterRevoke.AccountScopeHash is null,
                "Revoking a link did not clear account attribution.");

            await using (var admin = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await admin.OpenAsync();
                await using var cmd = admin.CreateCommand();
                cmd.CommandText = "ANALYZE;";
                await cmd.ExecuteNonQueryAsync();
            }
            await AssertNoRevokeTableScanAsync(dbPath, verifiedQueries, "fresh analyzed DB (1 revoke)");
        }
        finally
        {
            await using var detach = new SqliteConnection(poolConnString);
            await detach.OpenAsync();
            SQLitePCL.raw.sqlite3_trace(detach.Handle!, (SQLitePCL.strdelegate_trace)null!, null);
        }
    }

    private static async Task UpgradedLegacyViewUsesPartialIndexAfterAnalyzeAsync(string dbPath)
    {
        await SeedLegacyObservationSchemaAsync(dbPath, rowCount: 2000);

        const string viewQuery = """
            SELECT account_scope_hash, account_state
            FROM codex_rate_limit_observation_scopes_v2
            WHERE source_event_key = 'obs-1000';
            """;

        // Upgrade the existing legacy DB via EnsureCodexRateLimitObservationSchemaAsync.
        // Do not couple upgraded-plan assertions to an assumption about pre-upgrade SQLite
        // planner defects, which may vary across SQLite versions.
        var upgraded = new TelemetryRepository(dbPath);
        await upgraded.EnsureCodexRateLimitObservationSchemaAsync();

        await AssertNoRevokeTableScanAsync(dbPath, [viewQuery], "upgraded legacy DB before re-ANALYZE");
        await using (var admin = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await admin.OpenAsync();
            await using var cmd = admin.CreateCommand();
            cmd.CommandText = "ANALYZE;";
            await cmd.ExecuteNonQueryAsync();
        }
        await AssertNoRevokeTableScanAsync(dbPath, [viewQuery], "upgraded legacy DB after re-ANALYZE (0 revokes)");

        // Revocation must still work on the upgraded legacy DB.
        var revoke = CodexRateLimitObservationExtractor.CreateAccountLink(
            CodexRateLimitAccountEvidence.ScopeObservation, "obs-1000", null, "0123456789",
            CodexRateLimitAccountEvidence.AppServerAccountHash, null, null,
            new DateTimeOffset(2026, 12, 20, 2, 0, 0, TimeSpan.Zero),
            CodexRateLimitAccountEvidence.Revokes, "lnk-1000");
        Require(await upgraded.InsertCodexRateLimitAccountLinksAsync([revoke]) == 1, "Failed to revoke on legacy DB.");
        var obs = await upgraded.GetCodexRateLimitObservationsAsync(
            new DateTimeOffset(2026, 12, 20, 0, 16, 39, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 20, 0, 16, 41, TimeSpan.Zero));
        var target = obs.Single(o => o.SourceEventKey == "obs-1000");
        Require(target.AccountState == "unscoped" && target.AccountScopeHash is null,
            "Revocation failed on upgraded legacy DB.");
    }

    /// <summary>
    /// Verifies exact result parity before vs after upgrading a legacy DB that ALREADY
    /// contains non-null revokes, NULL revocation targets, same-timestamp revokes, and
    /// cross-account revocation targets, and compares all results against a fresh DB
    /// whose view uses the BETWEEN active-link predicate.
    /// </summary>
    private static async Task LegacyUpgradeAndBetweenParityWithPreExistingRevokesAsync(
        string legacyPath,
        string freshPath)
    {
        await SeedLegacyObservationSchemaAsync(legacyPath, rowCount: 500);

        const string edgeSeedSql = """
            INSERT INTO codex_rate_limit_observations(
                source_event_key, equivalence_key, source, observed_at, observed_at_raw, ingested_at, limit_id, plan_type)
            VALUES
                ('obs-pre-revoked',  'eq-pre-revoked',  'codex_app_server', '2026-12-20T05:00:01.000Z', '2026-12-20T05:00:01.000Z', '2026-12-20T05:00:01.000Z', 'codex', 'pro'),
                ('obs-null-target',  'eq-null-target',  'codex_app_server', '2026-12-20T05:00:02.000Z', '2026-12-20T05:00:02.000Z', '2026-12-20T05:00:02.000Z', 'codex', 'pro'),
                ('obs-same-time',    'eq-same-time',    'codex_app_server', '2026-12-20T05:00:03.000Z', '2026-12-20T05:00:03.000Z', '2026-12-20T05:00:03.000Z', 'codex', 'pro'),
                ('obs-cross-acct',   'eq-cross-acct',   'codex_app_server', '2026-12-20T05:00:04.000Z', '2026-12-20T05:00:04.000Z', '2026-12-20T05:00:04.000Z', 'codex', 'pro'),
                ('obs-active',       'eq-active',       'codex_app_server', '2026-12-20T05:00:05.000Z', '2026-12-20T05:00:05.000Z', '2026-12-20T05:00:05.000Z', 'codex', 'pro');

            INSERT INTO codex_rate_limit_account_links(
                link_key, scope_kind, scope_ref, account_scope_hash, evidence_type, relation, revokes_link_key, recorded_at)
            VALUES
                -- 1. Pre-existing non-null revoke BEFORE upgrade
                ('lnk-pre-revoked', 'observation', 'obs-pre-revoked', '1111111111', 'app_server.account_hash', 'asserts', NULL,              '2026-12-20T05:00:01.000Z'),
                ('rev-pre-revoked', 'observation', 'obs-pre-revoked', '1111111111', 'app_server.account_hash', 'revokes', 'lnk-pre-revoked', '2026-12-20T05:00:11.000Z'),
                -- 2. Revoke row with NULL revokes_link_key must never revoke any assertion
                ('lnk-null-target', 'observation', 'obs-null-target', '2222222222', 'app_server.account_hash', 'asserts', NULL,              '2026-12-20T05:00:02.000Z'),
                ('rev-null-target', 'observation', 'obs-null-target', '2222222222', 'app_server.account_hash', 'revokes', NULL,              '2026-12-20T05:00:12.000Z'),
                -- 3. Same-timestamp revoke (recorded_at equals assertion recorded_at)
                ('lnk-same-time',   'observation', 'obs-same-time',   '3333333333', 'app_server.account_hash', 'asserts', NULL,              '2026-12-20T05:00:03.000Z'),
                ('rev-same-time',   'observation', 'obs-same-time',   '3333333333', 'app_server.account_hash', 'revokes', 'lnk-same-time',   '2026-12-20T05:00:03.000Z'),
                -- 4. Cross-account revoke explicitly naming target assertion link_key
                ('lnk-cross-acct',  'observation', 'obs-cross-acct',  'aaaaaaaaaa', 'app_server.account_hash', 'asserts', NULL,              '2026-12-20T05:00:04.000Z'),
                ('rev-cross-acct',  'observation', 'obs-cross-acct',  'bbbbbbbbbb', 'app_server.account_hash', 'revokes', 'lnk-cross-acct',  '2026-12-20T05:00:09.000Z'),
                -- 5. Active sibling observation untouched by other revokes
                ('lnk-active',      'observation', 'obs-active',      'aaaaaaaaaa', 'app_server.account_hash', 'asserts', NULL,              '2026-12-20T05:00:05.000Z');
            ANALYZE;
            """;

        await using (var setup = new SqliteConnection($"Data Source={legacyPath};Pooling=False"))
        {
            await setup.OpenAsync();
            await using var cmd = setup.CreateCommand();
            cmd.CommandText = edgeSeedSql;
            await cmd.ExecuteNonQueryAsync();
        }

        var keys = new[] { "obs-pre-revoked", "obs-null-target", "obs-same-time", "obs-cross-acct", "obs-active" };
        var beforeUpgrade = await ReadScopeResultsAsync(legacyPath, keys);

        // Verify expected semantics before upgrade:
        Require(beforeUpgrade["obs-pre-revoked"] is (null, "unscoped", _), "Pre-existing non-null revoke failed before upgrade.");
        Require(beforeUpgrade["obs-null-target"] is ("2222222222", "scoped", _), "NULL revoke target unexpectedly revoked an assertion.");
        Require(beforeUpgrade["obs-same-time"] is (null, "unscoped", _), "Same-timestamp revoke failed before upgrade.");
        Require(beforeUpgrade["obs-cross-acct"] is (null, "unscoped", _), "Cross-account revoke target failed before upgrade.");
        Require(beforeUpgrade["obs-active"] is ("aaaaaaaaaa", "scoped", _), "Active sibling assertion was unexpectedly affected.");

        // Upgrade legacy DB in place (adds ix_crlal_revokes_nonnull over pre-existing non-null revokes) and re-ANALYZE.
        var upgraded = new TelemetryRepository(legacyPath);
        await upgraded.EnsureCodexRateLimitObservationSchemaAsync();
        await using (var admin = new SqliteConnection($"Data Source={legacyPath};Pooling=False"))
        {
            await admin.OpenAsync();
            await using var cmd = admin.CreateCommand();
            cmd.CommandText = "ANALYZE;";
            await cmd.ExecuteNonQueryAsync();
        }

        var afterUpgrade = await ReadScopeResultsAsync(legacyPath, keys);
        foreach (var key in keys)
        {
            Require(afterUpgrade[key] == beforeUpgrade[key],
                $"Upgraded legacy DB diverged for {key}: before={beforeUpgrade[key]}, after={afterUpgrade[key]}.");
        }

        const string parityViewQuery = """
            SELECT account_scope_hash, account_state, analysis_group_key
            FROM codex_rate_limit_observation_scopes_v2
            WHERE source_event_key = 'obs-active';
            """;
        await AssertNoRevokeTableScanAsync(legacyPath, [parityViewQuery], "upgraded legacy DB with pre-existing revokes");

        // Now build a fresh DB (using the new BETWEEN view + packed table + partial index),
        // seed the exact same 5 edge cases, and confirm 100% parity with the legacy '=' view.
        var freshRepo = new TelemetryRepository(freshPath);
        await freshRepo.InitializeAsync(runAccountingQualityDiagnostic: false);
        await freshRepo.EnsureCodexRateLimitObservationSchemaAsync();

        var baseObsTime = new DateTimeOffset(2026, 12, 20, 5, 0, 0, TimeSpan.Zero);
        CodexRateLimitObservation MakeObs(string key, string eq, int sec) => new()
        {
            SourceEventKey = key,
            EquivalenceKey = eq,
            Source = CodexRateLimitObservationSources.CodexAppServer,
            ObservedAt = baseObsTime.AddSeconds(sec),
            ObservedAtRaw = CodexRateLimitObservationExtractor.FormatUtcMilliseconds(baseObsTime.AddSeconds(sec)),
            IngestedAt = baseObsTime.AddSeconds(sec),
            LimitId = "codex",
            PlanType = "pro"
        };

        await freshRepo.InsertCodexRateLimitObservationsAsync([
            MakeObs("obs-pre-revoked", "eq-pre-revoked", 1),
            MakeObs("obs-null-target", "eq-null-target", 2),
            MakeObs("obs-same-time", "eq-same-time", 3),
            MakeObs("obs-cross-acct", "eq-cross-acct", 4),
            MakeObs("obs-active", "eq-active", 5)
        ]);

        CodexRateLimitAccountLink MakeLink(
            string linkKey, string scopeRef, string acct, string relation, string? revokesKey, int recordedSec) => new()
        {
            LinkKey = linkKey,
            ScopeKind = CodexRateLimitAccountEvidence.ScopeObservation,
            ScopeRef = scopeRef,
            AccountScopeHash = acct,
            EvidenceType = CodexRateLimitAccountEvidence.AppServerAccountHash,
            Relation = relation,
            RevokesLinkKey = revokesKey,
            RecordedAt = baseObsTime.AddSeconds(recordedSec)
        };

        await freshRepo.InsertCodexRateLimitAccountLinksAsync([
            MakeLink("lnk-pre-revoked", "obs-pre-revoked", "1111111111", CodexRateLimitAccountEvidence.Asserts, null, 1),
            MakeLink("rev-pre-revoked", "obs-pre-revoked", "1111111111", CodexRateLimitAccountEvidence.Revokes, "lnk-pre-revoked", 11),
            MakeLink("lnk-null-target", "obs-null-target", "2222222222", CodexRateLimitAccountEvidence.Asserts, null, 2),
            MakeLink("rev-null-target", "obs-null-target", "2222222222", CodexRateLimitAccountEvidence.Revokes, null, 12),
            MakeLink("lnk-same-time", "obs-same-time", "3333333333", CodexRateLimitAccountEvidence.Asserts, null, 3),
            MakeLink("rev-same-time", "obs-same-time", "3333333333", CodexRateLimitAccountEvidence.Revokes, "lnk-same-time", 3),
            MakeLink("lnk-cross-acct", "obs-cross-acct", "aaaaaaaaaa", CodexRateLimitAccountEvidence.Asserts, null, 4),
            MakeLink("rev-cross-acct", "obs-cross-acct", "bbbbbbbbbb", CodexRateLimitAccountEvidence.Revokes, "lnk-cross-acct", 9),
            MakeLink("lnk-active", "obs-active", "aaaaaaaaaa", CodexRateLimitAccountEvidence.Asserts, null, 5)
        ]);

        await using (var admin = new SqliteConnection($"Data Source={freshPath};Pooling=False"))
        {
            await admin.OpenAsync();
            await using var cmd = admin.CreateCommand();
            cmd.CommandText = "ANALYZE;";
            await cmd.ExecuteNonQueryAsync();
        }

        var freshResults = await ReadScopeResultsAsync(freshPath, keys);
        foreach (var key in keys)
        {
            Require(freshResults[key] == beforeUpgrade[key],
                $"Fresh BETWEEN view diverged from legacy '=' view for {key}: legacy={beforeUpgrade[key]}, fresh={freshResults[key]}.");
        }

        await AssertNoRevokeTableScanAsync(freshPath, [parityViewQuery], "fresh BETWEEN DB with pre-existing revokes");
    }

    private static async Task SeedLegacyObservationSchemaAsync(string dbPath, int rowCount)
    {
        var init = new TelemetryRepository(dbPath);
        await init.InitializeAsync(runAccountingQualityDiagnostic: false);
        init.ClearIdleConnectionPool();

        // Manually construct a legacy DB whose view uses `r.revokes_link_key = a.link_key`
        // and lacks ix_crlal_revokes_nonnull.
        await using var setup = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        await setup.OpenAsync();
        await using var cmd = setup.CreateCommand();
        cmd.CommandText = $"""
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
            CREATE TABLE codex_rate_limit_account_links (
                link_key               TEXT PRIMARY KEY,
                scope_kind             TEXT NOT NULL,
                scope_ref              TEXT NOT NULL,
                effective_from_ordinal INTEGER,
                account_scope_hash     TEXT NOT NULL,
                evidence_type          TEXT NOT NULL,
                evidence_ref           TEXT,
                evidence_observed_at   TEXT,
                relation               TEXT NOT NULL,
                revokes_link_key       TEXT,
                recorded_at            TEXT NOT NULL
            );
            CREATE INDEX ix_crlal_scope
                ON codex_rate_limit_account_links(scope_kind, scope_ref);
            CREATE INDEX ix_crlal_revokes
                ON codex_rate_limit_account_links(revokes_link_key);
            CREATE VIEW codex_rate_limit_observation_scopes_v2 AS
            SELECT
                s.source_event_key,
                CASE WHEN s.account_count = 1 THEN s.account_min END AS account_scope_hash,
                CASE WHEN s.account_count = 0 THEN 'unscoped'
                     WHEN s.account_count = 1 THEN 'scoped'
                     ELSE 'conflict' END AS account_state,
                s.evidence_types,
                s.equivalence_key || '|' ||
                    CASE WHEN s.account_count = 1 THEN s.account_min
                         ELSE 'unscoped:' || COALESCE(s.origin_thread_id, s.source_event_key) END
                    AS analysis_group_key
            FROM (
                SELECT
                    o.source_event_key,
                    o.equivalence_key,
                    o.origin_thread_id,
                    (SELECT COUNT(DISTINCT a.account_scope_hash) FROM codex_rate_limit_account_links AS a
                     WHERE a.relation = 'asserts'
                       AND NOT EXISTS (
                           SELECT 1 FROM codex_rate_limit_account_links AS r
                           WHERE r.relation = 'revokes' AND r.revokes_link_key = a.link_key)
                       AND ((a.scope_kind = 'observation' AND a.scope_ref = o.source_event_key)
                            OR (a.scope_kind = 'thread_page' AND a.scope_ref = o.thread_id || '|' || COALESCE(o.page_id, '')
                                AND (a.effective_from_ordinal IS NULL OR o.event_ordinal >= a.effective_from_ordinal)))) AS account_count,
                    (SELECT MIN(a.account_scope_hash) FROM codex_rate_limit_account_links AS a
                     WHERE a.relation = 'asserts'
                       AND NOT EXISTS (
                           SELECT 1 FROM codex_rate_limit_account_links AS r
                           WHERE r.relation = 'revokes' AND r.revokes_link_key = a.link_key)
                       AND ((a.scope_kind = 'observation' AND a.scope_ref = o.source_event_key)
                            OR (a.scope_kind = 'thread_page' AND a.scope_ref = o.thread_id || '|' || COALESCE(o.page_id, '')
                                AND (a.effective_from_ordinal IS NULL OR o.event_ordinal >= a.effective_from_ordinal)))) AS account_min,
                    (SELECT GROUP_CONCAT(DISTINCT a.evidence_type) FROM codex_rate_limit_account_links AS a
                     WHERE a.relation = 'asserts'
                       AND NOT EXISTS (
                           SELECT 1 FROM codex_rate_limit_account_links AS r
                           WHERE r.relation = 'revokes' AND r.revokes_link_key = a.link_key)
                       AND ((a.scope_kind = 'observation' AND a.scope_ref = o.source_event_key)
                            OR (a.scope_kind = 'thread_page' AND a.scope_ref = o.thread_id || '|' || COALESCE(o.page_id, '')
                                AND (a.effective_from_ordinal IS NULL OR o.event_ordinal >= a.effective_from_ordinal)))) AS evidence_types
                FROM codex_rate_limit_observations AS o
            ) AS s;
            WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < {rowCount})
            INSERT INTO codex_rate_limit_observations(
                source_event_key, equivalence_key, source, observed_at, observed_at_raw, ingested_at, limit_id, plan_type)
            SELECT 'obs-' || n, 'eq-' || n, 'codex_app_server',
                   strftime('%Y-%m-%dT%H:%M:%S.000Z', '2026-12-20 00:00:00', '+' || n || ' seconds'),
                   strftime('%Y-%m-%dT%H:%M:%S.000Z', '2026-12-20 00:00:00', '+' || n || ' seconds'),
                   '2026-12-20T01:00:00.000Z', 'codex', 'pro'
            FROM seq;
            WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < {rowCount})
            INSERT INTO codex_rate_limit_account_links(
                link_key, scope_kind, scope_ref, account_scope_hash, evidence_type, relation, revokes_link_key, recorded_at)
            SELECT 'lnk-' || n, 'observation', 'obs-' || n, '0123456789',
                   'app_server.account_hash', 'asserts', NULL, '2026-12-20T01:00:00.000Z'
            FROM seq;
            ANALYZE;
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<Dictionary<string, (string? Hash, string State, string AnalysisKey)>> ReadScopeResultsAsync(
        string dbPath,
        string[] keys)
    {
        await using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT source_event_key, account_scope_hash, account_state, analysis_group_key
            FROM codex_rate_limit_observation_scopes_v2
            WHERE source_event_key IN (SELECT value FROM json_each($keys));
            """;
        cmd.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(keys));
        var map = new Dictionary<string, (string? Hash, string State, string AnalysisKey)>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            map[r.GetString(0)] = (r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3));
        }

        Require(map.Count == keys.Length, $"Expected {keys.Length} scope rows, got {map.Count}.");
        return map;
    }

    private static async Task<List<string>> ExplainAsync(string dbPath, string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        var lines = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            lines.Add(reader.GetString(3));
        }
        return lines;
    }

    private static async Task AssertNoRevokeTableScanAsync(string dbPath, IEnumerable<string> queries, string label)
    {
        foreach (var sql in queries)
        {
            var plan = await ExplainAsync(dbPath, sql);
            var bad = plan.FirstOrDefault(line =>
                line.Contains("SCAN r", StringComparison.OrdinalIgnoreCase)
                || line.Contains("SCAN codex_rate_limit_account_links", StringComparison.OrdinalIgnoreCase));
            Require(bad is null,
                $"[{label}] Degraded to full table scan ({bad}) for SQL:\n{sql}\nPlan:\n{string.Join("\n", plan)}");
            Require(plan.Any(line => line.Contains("SEARCH r USING INDEX", StringComparison.OrdinalIgnoreCase)),
                $"[{label}] Expected SEARCH r USING INDEX in plan:\n{string.Join("\n", plan)}");
        }
    }

    private static async Task<CodexRateLimitAccountLink> ReadLinkForScopeAsync(string dbPath, string scopeRef)
    {
        await using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT link_key, scope_kind, scope_ref, account_scope_hash, evidence_type, evidence_ref, evidence_observed_at, recorded_at
            FROM codex_rate_limit_account_links
            WHERE scope_ref = $ref AND relation = 'asserts'
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$ref", scopeRef);
        await using var r = await cmd.ExecuteReaderAsync();
        Require(await r.ReadAsync(), "Expected assert link for " + scopeRef);
        return new CodexRateLimitAccountLink
        {
            LinkKey = r.GetString(0),
            ScopeKind = r.GetString(1),
            ScopeRef = r.GetString(2),
            AccountScopeHash = r.GetString(3),
            EvidenceType = r.GetString(4),
            EvidenceRef = r.IsDBNull(5) ? null : r.GetString(5),
            EvidenceObservedAt = r.IsDBNull(6) ? null : CodexRateLimitObservationExtractor.ParseUtcMilliseconds(r.GetString(6)),
            Relation = CodexRateLimitAccountEvidence.Asserts,
            RecordedAt = CodexRateLimitObservationExtractor.ParseUtcMilliseconds(r.GetString(7))
        };
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
