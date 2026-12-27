using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class QuotaPollEvidenceSpecs
{
    private static readonly string KeyA = CodexRateLimitObservationExtractor.AccountScopeHash("fixture-A");
    private static readonly string KeyB = CodexRateLimitObservationExtractor.AccountScopeHash("fixture-B");

    public static Task DifferentTicksAsync() => CheckCollisionsAsync((0, 1), (1, 0));
    public static Task SameTickAsync() => CheckCollisionsAsync((0, 0));

    private static async Task CheckCollisionsAsync(params (int A, int B)[] ticks)
    {
        var start = RecentMillisecond();
        var errors = new List<string>();
        foreach (var (a, b) in ticks)
        foreach (var both in new[] { false, true })
        {
            var label = $"A+{a} B+{b} {(both ? "pair" : "single")}";
            var first = Poll(start.AddTicks(a), native: false);
            var next = Poll(start.AddTicks(b), native: true, both);
            await WithDatabaseAsync(async db =>
            {
                // Neither poll has account/read. A already owns the primary minute key.
                await CollectAsync(db, first);
                Require(await db.CountAsync("quota_samples") == 1 && (await ObservationsAsync(db, start)).Count == 0,
                    $"{label} expected one unlinked primary before B.");
                await CollectAsync(db, next);
                await CheckNativeAsync(db, next);
                await CheckReadingsAsync(db, label, errors, first.FetchedAt, null, both ? next.FetchedAt : null);
            });
        }
        Require(errors.Count == 0, string.Join(", ", errors));
    }

    public static async Task VerifiedAsync()
    {
        var start = RecentMillisecond();
        var errors = new List<string>();
        var single = Poll(start, native: true);
        await WithDatabaseAsync(async db =>
        {
            await CollectAsync(db, single);
            await CheckReadingsAsync(db, "single", errors, start, KeyB);
        });

        var offset = start.AddTicks(1234).ToOffset(TimeSpan.FromMinutes(330));
        var pair = Poll(offset, native: true, both: true);
        var retry = Poll(offset.ToUniversalTime().AddTicks(1), native: true, both: true);
        Require(pair.RateLimitObservations.Single().SourceEventKey == retry.RateLimitObservations.Single().SourceEventKey
            && pair.RateLimitAccountLinks.Single().LinkKey == retry.RateLimitAccountLinks.Single().LinkKey,
            "A sub-millisecond retry split the native observation or link.");
        await WithDatabaseAsync(async db =>
        {
            await CollectAsync(db, pair);
            await CheckReadingsAsync(db, "offset", errors, offset, KeyB, offset);
            await CollectAsync(db, pair);
            await CollectAsync(db, retry);
            await CheckNativeAsync(db, pair);
            await CheckReadingsAsync(db, "repeated", errors, offset, KeyB, offset);
        });

        Require(errors.Count == 0, string.Join(", ", errors));
    }

    public static async Task LegacyPairAsync()
    {
        var at = RecentMillisecond().AddTicks(1234).ToOffset(TimeSpan.FromMinutes(330));
        var errors = new List<string>();
        foreach (var missing in new[] { false, true })
        {
            var label = missing ? "null" : "batch";
            await WithDatabaseAsync(async db =>
            {
                await CollectLegacyAsync(db, Poll(at, native: true, both: true), missing);
                await CheckReadingsAsync(db, label, errors, at, KeyB, at);
                await UnclaimedPrimaryAsync(db, at);
                await CheckReadingsAsync(db, label + " with unproved primary", errors, at, null, at);
            });
        }
        Require(errors.Count == 0, string.Join(", ", errors));
    }

    // Insert the old assertion directly so the collector cannot stamp it as a new write.
    private static async Task CollectLegacyAsync(TelemetryRepository db, CodexQuotaFetchResult poll, bool nullReference)
    {
        await CollectAsync(db, poll with { RateLimitAccountLinks = [] });
        var link = poll.RateLimitAccountLinks.Single();
        Require(link.EvidenceRef?.StartsWith("batch:", StringComparison.Ordinal) == true, "Expected a batch reference.");
        if (nullReference) link = link with { EvidenceRef = null };
        Require(await db.InsertCodexRateLimitAccountLinksAsync([link]) == 1, "Missing legacy assertion.");
    }

    private static Task UnclaimedPrimaryAsync(TelemetryRepository db, DateTimeOffset at) =>
        CollectAsync(db, Poll(at.AddTicks(2), null, null));

    public static Task LegacyRevokedAsync(bool nullReference) => WithDatabaseAsync(async db =>
    {
        var at = RecentMillisecond().AddTicks(1234);
        await CollectLegacyAsync(db, Poll(at, "fixture-A", null, null, 18), nullReference);
        var b = Poll(at, "fixture-B", 'b', null, 18);
        await CollectAsync(db, b);
        await UnclaimedPrimaryAsync(db, at);
        await RevokeAsync(db, b, KeyA);
        await CheckCompetingSecondaryAsync(db, at, KeyA, count: 2);
    });

    public static Task LegacyPendingAsync(bool nullReference) => WithDatabaseAsync(async db =>
    {
        var at = RecentMillisecond().AddTicks(1234);
        var cut = at.AddTicks(1);
        await CollectAsync(db, Poll(at.AddMinutes(-2), "fixture-B", 'b', null, 88, at.AddHours(3).ToUnixTimeSeconds()));
        await CollectAsync(db, Poll(at, null, null, null, 18));
        await CollectLegacyAsync(db, Poll(cut, "fixture-B", 'b', null, 18), nullReference);
        await UnclaimedPrimaryAsync(db, at);
        Require(await AdmissionAsync(db, cut, "secondary") == "pending", "B's same-value drop was not pending.");
        await CheckCompetingSecondaryAsync(db, at, KeyB);
    });

    public static Task LegacyLostWindowAsync(bool nullReference) => WithDatabaseAsync(async db =>
    {
        var at = RecentMillisecond().AddTicks(1234);
        await CollectAsync(db, Poll(at, "fixture-A", null, null, 18, native: false));
        await CollectLegacyAsync(db, Poll(at.AddTicks(1), "fixture-B", null, 42, 18), nullReference);
        await UnclaimedPrimaryAsync(db, at);
        var primary = await LiveAsync(db);
        Require(primary.ObservedAt == at.AddTicks(1) && primary.UsedPercent == 42 && await db.CountAsync("quota_samples") == 2,
            "B must have written only the primary.");
        await CheckCompetingSecondaryAsync(db, at, KeyB);
    });

    public static Task LegacyIndependentResetAsync(bool nullReference) => WithDatabaseAsync(async db =>
    {
        if (nullReference) await CreateTextLedgerAsync(db);
        var at = RecentMillisecond().AddTicks(1234);
        var reset = at.AddHours(3).ToUnixTimeSeconds();
        // The live tie-breaker is the larger event key. Keep B selected across the second write.
        string Bucket(long seconds) => EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2,
            "primary", DateTimeOffset.FromUnixTimeSeconds(seconds), at);
        var cycles = new[] { reset, reset + 600 }.OrderByDescending(Bucket, StringComparer.Ordinal).ToArray();
        var b = Poll(at, "fixture-B", null, 42, null, cycles[0]);
        await CollectLegacyAsync(db, b, nullReference);
        var before = await LiveAsync(db);
        Require(before.AccountKey == KeyB, "Missing B's original primary.");
        await CollectAsync(db, Poll(at, "fixture-A", null, 41, null, cycles[1], native: false));
        await CheckNativeAsync(db, b);
        Require(await ScalarAsync(db, """
            SELECT count(*) = 2 AND count(DISTINCT q.resets_at) = 2 AND count(DISTINCT q.used_percent) = 2
            FROM quota_samples q JOIN quota_sample_admissions a USING(event_key)
            WHERE a.admission_state = 'accepted' AND a.account_scope_hash IS NULL AND q.window_name = 'primary'
            """) is 1L, "Expected two distinct admitted unscoped primaries.");
        var live = await LiveAsync(db);
        Require(live.ObservedAt == at && live.UsedPercent == 42 && live.ResetsAt == before.ResetsAt
            && !live.IsStale && !live.HasConflict && live.AccountKey == KeyB,
            $"Different reset cycle changed B's live primary: {live.UsedPercent}% owner={Name(live.AccountKey)}.");
    });

    public static Task LegacyAndStampedAsync(bool nullReference) => WithDatabaseAsync(async db =>
    {
        var at = RecentMillisecond().AddTicks(1234);
        await CollectLegacyAsync(db, Poll(at, "fixture-B", null, 42, 18), nullReference);
        await CheckStampedSecondaryAsync(db, at);
    });

    // B's exact proof stays valid while the old pair's own secondary waits, unless that pair is another account's.
    public static Task LegacyPendingStampedAsync(bool conflict) => WithDatabaseAsync(async db =>
    {
        var at = RecentMillisecond().AddTicks(1234);
        var later = at.AddTicks(1);
        var reset = at.AddHours(3).ToUnixTimeSeconds();
        await CollectAsync(db, Poll(at.AddMinutes(-2), "fixture-A", 'a', null, 88, reset));
        await CollectLegacyAsync(db, Poll(at, conflict ? "fixture-A" : "fixture-B", 'a', 42, 18, reset), nullReference: false);
        await KeepHistoryAsync(db, later);
        var stamp = await CheckStampedSecondaryAsync(db, at, reset, conflict);
        Require(await AdmissionAsync(db, at, "secondary") == "pending" && await AdmissionAsync(db, later, "secondary") == "accepted",
            "Expected only the stamped secondary to be admitted.");
        await CheckPairWindowAsync(db, later, "secondary", conflict ? null : KeyB, scoped: true, readings: 1, conflict: conflict);
        Require(db.QuotaBookCounts.Followed == 2, "The kept history did not add the stamped secondary.");
        if (conflict) return;
        await RevokeLinkAsync(db, stamp);
        await CheckPairWindowAsync(db, later, "secondary", null, scoped: true, readings: 1);
    });

    private static async Task<CodexRateLimitAccountLink> CheckStampedSecondaryAsync(
        TelemetryRepository db, DateTimeOffset at, long? reset = null, bool conflict = false)
    {
        var count = await db.CountAsync("quota_samples");
        var next = Poll(at.AddTicks(1), "fixture-B", 'b', null, 18, reset);
        await CollectAsync(db, next);
        var native = await ObservationsAsync(db, at);
        var stamp = QuotaPollEvidence.Reference(QuotaPollEvidence.Fingerprint(next.FetchedAt, next.AccountScopeHash),
            QuotaPollEvidence.Slot("secondary"));
        var stored = await ScalarAsync(db, """
            SELECT a.evidence_ref FROM codex_rate_limit_account_links a
            JOIN codex_rate_limit_observations o ON o.source_event_key = a.scope_ref
            WHERE a.relation = 'asserts' AND o.primary_used_percent IS NULL AND o.secondary_used_percent = 18
            """);
        Require(native.Count == 2 && native.All(o => o.SecondaryUsedPercent == 18
                && o.AccountScopeHash == (conflict && o.PrimaryUsedPercent is not null ? KeyA : KeyB))
            && await db.CountAsync("quota_samples") == count + 1 && stored as string == stamp,
            "Expected both native owners and exact proof of the newer secondary.");
        var live = await LiveAsync(db, "secondary");
        Require(live.ObservedAt == next.FetchedAt && live.UsedPercent == 18 && !live.IsStale
            && live.HasConflict == conflict && live.AccountKey == (conflict ? null : KeyB),
            $"Wrong live secondary beside the legacy pair: owner={Name(live.AccountKey)} conflict={live.HasConflict}.");
        return next.RateLimitAccountLinks.Single() with { EvidenceRef = stamp };
    }

    private const string AcceptedOrderSql = """
        SELECT group_concat(item, ',') FROM (
            SELECT CASE q.used_percent WHEN 29 THEN 'other' ELSE q.window_name END item
            FROM quota_samples q JOIN quota_sample_admissions a USING(event_key)
            WHERE a.admission_state = 'accepted' ORDER BY q.rowid)
        """;

    public static Task LegacyScopedPairAsync(bool primaryFirst, bool reversed) => WithDatabaseAsync(async db =>
    {
        var at = RecentMillisecond().AddTicks(1234);
        var (first, last) = primaryFirst ? ("primary", "secondary") : ("secondary", "primary");
        await CollectScopedPairAsync(db, at, primaryFirst, held: reversed ? last : null);
        await CheckPairWindowAsync(db, at, first, KeyB, scoped: true);
        await CheckPairWindowAsync(db, at, last, reversed ? null : KeyB, scoped: true);
    });

    // A scoped poll stores both windows in one transaction. Only a sample stored between them
    // proves two polls. An unused row number does not.
    public static Task LegacySplitPairAsync(bool primaryFirst, bool split) => WithDatabaseAsync(async db =>
    {
        var at = RecentMillisecond().AddTicks(1234);
        var (first, last) = primaryFirst ? ("primary", "secondary") : ("secondary", "primary");
        await CollectScopedPairAsync(db, at, primaryFirst, held: split ? first : null, other: true);
        if (!split) await SkipRowNumberAsync(db);
        await CheckPairWindowAsync(db, at, first, split ? null : KeyB, scoped: true);
        // Renumbering changes the schema version. The kept history then starts again after the pair.
        Require(db.QuotaBookCounts.Followed == (split ? 2 : 1), "The kept history did not add the pair.");
        await CheckPairWindowAsync(db, at, last, KeyB, scoped: true);
    });

    // Unscoped windows are separate writes, so another writer can come between those of one poll.
    public static Task LegacyUnscopedSplitAsync() => WithDatabaseAsync(async db =>
    {
        var at = RecentMillisecond().AddTicks(1234);
        await CollectAsync(db, Poll(at, "fixture-B", null, native: false));
        await CollectOtherAsync(db, at, poll: false);
        await CollectLegacyAsync(db, Poll(at, "fixture-B", null, 42, 18), nullReference: false);
        Require(await ScalarAsync(db, AcceptedOrderSql) is "primary,other,secondary", "Expected a sample between B's two writes.");
        await CheckPairWindowAsync(db, at, "primary", KeyB, scoped: false);
        await CheckPairWindowAsync(db, at, "secondary", KeyB, scoped: false);
    });

    // An independent sample: another poll in the same millisecond, or old local history that no page here reaches.
    private static Task CollectOtherAsync(TelemetryRepository db, DateTimeOffset at, bool poll) => poll
        ? CollectAsync(db, Poll(at.AddTicks(-1), "fixture-A", null, 29, null, at.AddHours(4).ToUnixTimeSeconds(), native: false))
        : db.InsertQuotaSampleAsync("fixture-local", "codex", "fixture", at.AddDays(-3),
            new QuotaWindow("primary", 29, 300, at.AddDays(-3).AddHours(4), "pro", ProvenanceGrade.OfficialLive)
                { Source = QuotaSources.CodexLocalJsonl, FetchedAt = at.AddDays(-3) });

    // Move the newest row up by one number. No row is stored at the number this leaves free.
    private static async Task SkipRowNumberAsync(TelemetryRepository db)
    {
        var guard = await ScalarAsync(db, "SELECT sql FROM sqlite_schema WHERE name = 'quota_samples_immutable_bu'");
        await using var connection = new SqliteConnection($"Data Source={db.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            DROP TRIGGER quota_samples_immutable_bu;
            UPDATE quota_samples SET rowid = rowid + 1 WHERE rowid = (SELECT max(rowid) FROM quota_samples);
            {guard};
            """;
        await command.ExecuteNonQueryAsync();
        Require(await ScalarAsync(db, "SELECT max(rowid) - count(*) FROM quota_samples") is 1L, "Expected one unused row number.");
    }

    // The next incremental read then has to add whatever is stored after this. Create the native ledger first,
    // because a new table changes the schema version and the kept history would start again.
    private static async Task KeepHistoryAsync(TelemetryRepository db, DateTimeOffset at)
    {
        await db.EnsureCodexRateLimitObservationSchemaAsync();
        await db.GetQuotaHistoryWithAccountsAsync(1, at.AddTicks(1), default);
    }

    // Another poll can already hold either window of the pair. An independent sample can follow it.
    private static async Task<long> CollectScopedPairAsync(TelemetryRepository db, DateTimeOffset at,
        bool primaryFirst, string? held = null, bool other = false)
    {
        // Scoped polls write in requested-key order, which can start with either window.
        string Key(string slot, long seconds) => EventKeyFactory.CreateCodexQuotaPoll(QuotaSources.CodexAppServerV2,
            slot, DateTimeOffset.FromUnixTimeSeconds(seconds), at);
        var basis = at.AddHours(3).ToUnixTimeSeconds();
        var reset = Enumerable.Range(0, 256).Select(i => basis + i).First(r =>
            (string.CompareOrdinal(Key("primary", r), Key("secondary", r + 86400)) < 0) == primaryFirst);
        var first = primaryFirst ? "primary" : "secondary";
        var last = primaryFirst ? "secondary" : "primary";
        if (held is not null)
        {
            // A has the same admission scope but leaves no native observation.
            var before = Poll(at, "fixture-A", 'b', held == "primary" ? 42 : null, held == "secondary" ? 18 : null, reset);
            await CollectAsync(db, before with { RateLimitObservations = [], RateLimitAccountLinks = [] });
            Require(await ScalarAsync(db, AcceptedOrderSql) as string == held && (await LiveAsync(db, held)).AccountKey is null,
                $"Expected A's anonymous {held} before the pair.");
        }
        if (other) await CollectOtherAsync(db, at, poll: primaryFirst);
        await KeepHistoryAsync(db, at);
        var pair = Poll(at, "fixture-B", 'b', 42, 18, reset);
        await CollectLegacyAsync(db, pair, nullReference: !primaryFirst);
        await CheckNativeAsync(db, pair);
        var byKey = await ScalarAsync(db, """
            SELECT group_concat(window_name, ',') FROM (
                SELECT window_name FROM quota_samples WHERE used_percent <> 29 ORDER BY event_key)
            """) as string;
        var stored = await ScalarAsync(db, AcceptedOrderSql) as string;
        var written = string.Join(",", new[] { held, other ? "other" : null, first, last }.OfType<string>().Distinct());
        Require(await ScalarAsync(db, """
            SELECT count(*) = 2 AND count(DISTINCT q.observed_at) = 1 AND count(DISTINCT a.account_scope_hash) = 1
                AND count(a.account_scope_hash) = 2 AND count(a.material_fingerprint) = 2
                AND sum(q.event_key GLOB 'quota-v12:*') = 0
            FROM quota_samples q JOIN quota_sample_admissions a USING(event_key) WHERE q.used_percent <> 29
            """) is 1L && byKey == $"{first},{last}" && stored == written,
            $"Unexpected scoped pair: keys={byKey}, admitted={stored}.");
        return reset;
    }

    public static Task LegacyReversedStampAsync() => WithDatabaseAsync(async db =>
    {
        var at = RecentMillisecond().AddTicks(1234);
        var reset = await CollectScopedPairAsync(db, at, primaryFirst: true, held: "secondary");
        var stamp = await CheckStampedSecondaryAsync(db, at, reset);
        var other = Poll(at.AddTicks(1), "fixture-A", 'a', null, 18, reset);
        await CollectAsync(db, other);
        await RevokeAsync(db, other, KeyB);
        await CheckLiveAsync(KeyB);
        await RevokeLinkAsync(db, stamp);
        await CheckLiveAsync(null);

        async Task CheckLiveAsync(string? expected)
        {
            var live = await LiveAsync(db, "secondary");
            Require(live.ObservedAt == other.FetchedAt && live.UsedPercent == 18 && !live.IsStale && !live.HasConflict
                && live.AccountKey == expected, $"After revocation expected {Name(expected)}, got {Name(live.AccountKey)}.");
        }
    });

    public static Task LegacyReversePairAsync(bool nullReference, bool widePrimary = false) => WithDatabaseAsync(async db =>
    {
        var at = RecentMillisecond().AddTicks(1234);
        await CollectAsync(db, Poll(at, "fixture-A", null, null, 18, native: false));
        Require(await ScalarAsync(db, AcceptedOrderSql) is "secondary", "Expected A's secondary before B's pair.");
        var pair = widePrimary ? WideMinutesPoll(at, widePrimary: true) : Poll(at, "fixture-B", null, 42, 18);
        Require(pair.Windows is [{ WindowName: "primary" }, { WindowName: "secondary" }], "Unexpected poll order.");
        await CollectLegacyAsync(db, pair, nullReference);
        await CheckNativeAsync(db, pair);
        Require(await db.CountAsync("quota_samples") == 2 && await ScalarAsync(db, AcceptedOrderSql) is "secondary,primary",
            "B must have lost the secondary to A's earlier write.");
        if (widePrimary)
            Require((await ObservationsAsync(db, at)).Single().PrimaryWindowMinutes == WideMinutes
                && await ScalarAsync(db, """
                    SELECT q.window_minutes IS NULL AND a.account_scope_hash IS NULL
                    FROM quota_samples q JOIN quota_sample_admissions a USING(event_key) WHERE q.window_name = 'primary'
                    """) is 1L, "Expected 64-bit native minutes and an unscoped primary with null minutes.");
        await CheckPairWindowAsync(db, at, "secondary", null, scoped: false);
    });

    private static async Task CheckPairWindowAsync(TelemetryRepository db, DateTimeOffset at, string slot,
        string? expected, bool scoped, int readings = 2, bool conflict = false)
    {
        var used = slot == "primary" ? 42 : 18;
        var live = await LiveAsync(db, slot);
        Require(live.ObservedAt == at && live.UsedPercent == used && !live.IsStale && live.HasConflict == conflict,
            $"Changed the live {slot} reading or its conflict.");
        var owners = new List<(string Read, string? Key)> { ("live", live.AccountKey) };
        foreach (var follow in new[] { false, true })
        {
            db.FollowQuotaHistory = follow;
            foreach (var (page, end) in new[] { ("left", at.AddTicks(1)), ("whole", at.AddMinutes(1)) })
            {
                var history = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
                var point = history.Points.Single(p => p.WindowName == slot && p.ObservedAt == at);
                Require(history.Points.Count(p => p.ObservedAt == at) == readings && point.UsedPercent == used
                    && (point.SeriesKey is not null) == scoped, $"Changed the {slot} reading in history.");
                owners.Add(($"{(follow ? "incremental" : "full")} {page}", Owner(history, point)));
            }
        }
        Require(owners.All(o => o.Key == expected), $"{slot} expected {Name(expected)}: "
            + string.Join(", ", owners.Select(o => $"{o.Read}={Name(o.Key)}")) + ".");
    }

    public static Task LegacyWideMinutesAsync() => WithDatabaseAsync(async db =>
    {
        var at = RecentMillisecond().AddTicks(1234);
        await CollectLegacyAsync(db, WideMinutesPoll(at, widePrimary: false), false);
        var live = await LiveAsync(db);
        Require(live.ObservedAt == at && live.UsedPercent == 42 && live.WindowMinutes == 300 && !live.IsStale
            && !live.HasConflict && live.AccountKey == KeyB, "Wide secondary minutes lost B's valid primary.");
    });

    private const long WideMinutes = (long)int.MaxValue + 1;

    private static CodexQuotaFetchResult WideMinutesPoll(DateTimeOffset at, bool widePrimary)
    {
        var reset = at.AddHours(3).ToUnixTimeSeconds();
        var json = JsonSerializer.Serialize(new
        {
            accountId = "fixture-B",
            rateLimitsByLimitId = new { codex = new
            {
                planType = "pro",
                primary = new { usedPercent = 42, windowDurationMins = widePrimary ? WideMinutes : 300, resetsAt = reset },
                secondary = new { usedPercent = 18, windowDurationMins = widePrimary ? 10080 : WideMinutes, resetsAt = reset + 86400 }
            } }
        });
        var poll = CodexAppServerQuotaClient.ParseRateLimitsResult(json, at);
        var reading = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, at, DateTimeOffset.UtcNow);
        var native = reading.Observations.Single();
        var wideSlot = widePrimary ? "primary" : "secondary";
        Require(poll.State == "partial" && poll.Windows.Single(w => w.WindowName == wideSlot).WindowMinutes is null
            && (widePrimary ? native.PrimaryWindowMinutes : native.SecondaryWindowMinutes) == WideMinutes,
            $"Expected a partial poll with 64-bit native {wideSlot} minutes.");
        return poll with { RateLimitObservations = reading.Observations, RateLimitAccountLinks = reading.AccountLinks };
    }

    private static async Task<object?> ScalarAsync(TelemetryRepository db, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={db.DatabasePath};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private static async Task CreateTextLedgerAsync(TelemetryRepository db)
    {
        await using var connection = new SqliteConnection($"Data Source={db.DatabasePath};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE codex_rate_limit_observations (
                source_event_key TEXT PRIMARY KEY, equivalence_key TEXT, source TEXT, thread_id TEXT,
                page_id TEXT, origin_thread_id TEXT, event_ordinal INTEGER, line_number INTEGER,
                line_offset INTEGER, collection_item TEXT, first_event_key TEXT, first_scan_file_id INTEGER,
                observed_at TEXT, observed_at_raw TEXT, fetched_at TEXT, ingested_at TEXT, limit_id TEXT,
                limit_name TEXT, plan_type TEXT, primary_used_percent REAL, primary_window_minutes INTEGER,
                primary_resets_at_unix INTEGER, secondary_used_percent REAL, secondary_window_minutes INTEGER,
                secondary_resets_at_unix INTEGER, credits_balance_text TEXT, credits_balance_e10 INTEGER,
                credits_has_credits INTEGER, credits_unlimited INTEGER, rate_limit_reached_type TEXT,
                spend_control_reached_json TEXT, individual_limit_json TEXT, extra_json TEXT, parse_warnings TEXT
            ) WITHOUT ROWID;
            """;
        await command.ExecuteNonQueryAsync();
    }

    public static async Task ScopedWinnerAsync()
    {
        var at = RecentMillisecond().AddTicks(1234);
        var b = Poll(at, "fixture-B", 'b', null, 18);
        var old = b.RateLimitAccountLinks.Single() with { EvidenceRef = $"poll1:2:{at.UtcTicks}" };
        foreach (var stamped in new[] { false, true })
        {
            await WithDatabaseAsync(async db =>
            {
                await CollectAsync(db, Poll(at, null, null, null, 18));
                await CollectAsync(db, stamped ? b : b with { RateLimitAccountLinks = [old] });
                await UnclaimedPrimaryAsync(db, at);
                await CheckCompetingSecondaryAsync(db, at, KeyB, count: 2, liveOwner: stamped ? KeyB : null);
            });
        }
    }

    private static async Task CheckCompetingSecondaryAsync(TelemetryRepository db, DateTimeOffset at,
        string nativeOwner, int count = 1, string? liveOwner = null)
    {
        var observations = await ObservationsAsync(db, at);
        Require(observations.Count == 2 && observations.Single(o => o.SecondaryUsedPercent == 18).AccountScopeHash == nativeOwner
            && observations.Single(o => o.SecondaryUsedPercent is null).AccountScopeHash is null, "Unexpected native owners.");
        foreach (var end in new[] { at.AddMinutes(1), at.AddTicks(1) })
        {
            var history = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
            var points = history.Points.Where(p => p.WindowName == "secondary" && p.ObservedAt >= at).ToArray();
            Require(points.Length == count && points.All(p => p.ObservedAt == at && p.UsedPercent == 18 && Owner(history, p) is null),
                "Expected the same anonymous secondary readings on the whole and left pages.");
        }
        var live = await LiveAsync(db, "secondary");
        Require(live.ObservedAt == at && live.UsedPercent == 18 && !live.IsStale && !live.HasConflict,
            "Changed the live secondary or reported a false conflict.");
        Require(live.AccountKey == liveOwner, $"Live secondary expected {Name(liveOwner)}, got {Name(live.AccountKey)}.");
    }

    public static async Task MixedRevocationAsync()
    {
        var at = RecentMillisecond().AddTicks(1234);
        var a = Poll(at, "fixture-A", null);
        var b = Poll(at, "fixture-B", 'b');

        // B first: A loses the minute key. Revoking A must leave B's genuine claim intact.
        await WithDatabaseAsync(async db =>
        {
            await CollectAsync(db, b);
            await CollectAsync(db, a);
            await RevokeAsync(db, a, KeyB);
            var live = await LiveAsync(db);
            var history = await db.GetQuotaHistoryWithAccountsAsync(1, default);
            var point = history.Points.Single();
            Require(live.AccountKey == KeyB && !live.HasConflict && point.SeriesKey is not null
                && Owner(history, point) == KeyB, "The first scoped poll lost its verified primary.");
        });

        // A first: both samples survive. The live primary and the scoped history point are B's.
        await WithDatabaseAsync(async db =>
        {
            await CollectAsync(db, a);
            Require((await LiveAsync(db)).AccountKey == KeyA, "Missing A's unscoped native claim.");
            await CollectAsync(db, b);
            await RevokeAsync(db, b, KeyA);
            var live = await LiveAsync(db);
            var history = await db.GetQuotaHistoryWithAccountsAsync(1, default);
            Require(history.Points.Count == 2 && history.Points.All(p => p.WindowName == "primary"
                && p.ObservedAt == at && p.UsedPercent == 42) && history.Points.Count(p => p.SeriesKey is null) == 1,
                "Expected two same-tick primaries in distinct series.");
            var owner = Owner(history, history.Points.Single(p => p.SeriesKey is not null));
            Require(live.ObservedAt == at && live.UsedPercent == 42 && !live.IsStale && !live.HasConflict
                && live.AccountKey is null && owner is null,
                $"Revoked B collision: live={Name(live.AccountKey)}, history={Name(owner)}.");
        });
    }

    public static Task PendingRevocationAsync() => WithDatabaseAsync(async db =>
    {
        var at = RecentMillisecond().AddTicks(1234);
        var high = Poll(at.AddMinutes(-2), "fixture-A", 'a', primaryUsed: 88, resetAt: at.AddHours(3).ToUnixTimeSeconds());
        var drop = Poll(at, "fixture-A", 'a');
        var b = Poll(at, "fixture-B", 'b');
        await CollectAsync(db, high);
        await CollectAsync(db, drop);
        var previous = await LiveAsync(db);
        Require(previous.ObservedAt == high.FetchedAt && previous.UsedPercent == 88
            && previous.Waiting is { UsedPercent: 42 } waiting && waiting.ObservedAt == at
            && await db.CountAsync("quota_samples") == 2, "A's drop was not pending.");

        await CollectAsync(db, b);
        await RevokeAsync(db, b, KeyA);
        var live = await LiveAsync(db);
        var history = await db.GetQuotaHistoryWithAccountsAsync(1, default);
        var anchor = history.Points.Single(p => p.ObservedAt == high.FetchedAt);
        var restart = history.Points.Single(p => p.ObservedAt == at);
        Require(await db.CountAsync("quota_samples") == 2 && history.Points.Count == 2
            && anchor.UsedPercent == 88 && Owner(history, anchor) == KeyA && restart.UsedPercent == 42
            && restart.BreakBefore && restart.SeriesKey is not null && restart.SeriesKey != anchor.SeriesKey,
            "Expected B to reuse the pending sample and start a new series after A's verified anchor.");
        var owner = Owner(history, restart);
        Require(live.ObservedAt == at && live.UsedPercent == 42 && !live.IsStale && !live.HasConflict
            && live.AccountKey is null && owner is null,
            $"Revoked B restart: live={Name(live.AccountKey)}, history={Name(owner)}.");
    });

    public static async Task UniqueSecondaryAsync()
    {
        var at = RecentMillisecond().AddTicks(1234);
        var errors = new List<string>();
        foreach (var delta in new[] { 1, -1 })
        {
            var pair = Poll(at.AddTicks(delta), "fixture-B", 'b', secondaryUsed: 18);
            await WithDatabaseAsync(async db =>
            {
                await CollectAsync(db, Poll(at, native: false));
                await CollectAsync(db, pair);
                var live = await LiveAsync(db, "secondary");
                var history = await db.GetQuotaHistoryWithAccountsAsync(1, default);
                var secondary = history.Points.Single(p => p.WindowName == "secondary");
                Require(history.Points.Count(p => p.WindowName == "primary") == 2
                    && secondary.ObservedAt == pair.FetchedAt && secondary.UsedPercent == 18
                    && live.ObservedAt == pair.FetchedAt && live.UsedPercent == 18 && !live.IsStale,
                    "Expected two competing primaries and B's only secondary.");
                var owner = Owner(history, secondary);
                if (live.HasConflict || live.AccountKey != KeyB || owner != KeyB)
                    errors.Add($"Unique B secondary at A{delta:+0;-0} tick: live={Name(live.AccountKey)}, history={Name(owner)}.");
            });
        }
        Require(errors.Count == 0, string.Join(" ", errors));
    }

    public static Task PrimaryDropAsync() => CheckSecondaryAsync(primaryOnly: true, dropAccount: "fixture-A");
    public static Task UnclaimedSecondaryDropAsync() => CheckSecondaryAsync(primaryOnly: false, dropAccount: null);
    public static Task RevokedSecondaryDropAsync() => CheckSecondaryAsync(primaryOnly: false, dropAccount: "fixture-A");

    private static Task CheckSecondaryAsync(bool primaryOnly, string? dropAccount) => WithDatabaseAsync(async db =>
    {
        var at = RecentMillisecond().AddTicks(1234);
        var cut = at.AddTicks(1); // The left page ends just before A's drop in the same native millisecond.
        var later = at.AddMinutes(1);
        var reset = at.AddHours(3).ToUnixTimeSeconds();
        var errors = new List<string>();
        CodexQuotaFetchResult Peer(DateTimeOffset time, int used, string? id = "fixture-A") =>
            Poll(time, id, 'a', primaryOnly ? used : null, primaryOnly ? null : used, reset);

        // B has native proof but no account/read scope. Only a secondary-only drop shares its native key.
        var saved = Poll(at, "fixture-B", null, primaryOnly ? 42 : null, 18, reset);
        var drop = Peer(cut, primaryOnly ? 42 : 18, dropAccount);
        Require((saved.RateLimitObservations.Single().SourceEventKey != drop.RateLimitObservations.Single().SourceEventKey)
            == primaryOnly, "Unexpected native key for A's drop.");
        await CollectAsync(db, Peer(at.AddMinutes(-2), 88));
        await CollectAsync(db, saved);
        await CheckAsync("before");
        await CollectAsync(db, drop);

        var slot = drop.Windows.Single().WindowName;
        Require(await AdmissionAsync(db, cut, slot) == "pending", "A's drop was not pending.");
        if (!primaryOnly && dropAccount is not null)
        {
            await CheckAsync("conflict", conflict: true);
            await RevokeAsync(db, drop, KeyB);
        }
        await CheckAsync("pending");
        await CollectAsync(db, Peer(later, 88));
        Require(await AdmissionAsync(db, cut, slot) == "rejected", "A's drop was not rejected.");
        await CheckAsync("rejected", advanced: !primaryOnly);
        Require(errors.Count == 0, string.Join(", ", errors));

        async Task CheckAsync(string stage, bool conflict = false, bool advanced = false)
        {
            var expected = conflict ? null : KeyB;
            var native = (await ObservationsAsync(db, at)).Single(o => o.SecondaryUsedPercent == 18);
            Require(native.AccountState == (conflict ? "conflict" : "scoped") && native.AccountScopeHash == expected,
                $"{stage} unexpected native secondary owner.");
            var live = await LiveAsync(db, "secondary");
            Require(live.ObservedAt == (advanced ? later : at) && live.UsedPercent == (advanced ? 88 : 18) && !live.IsStale,
                $"{stage} unexpected live secondary reading.");
            if (live.HasConflict != conflict || live.AccountKey != (advanced ? KeyA : expected))
                errors.Add($"{stage} live={Name(live.AccountKey)} conflict={live.HasConflict}");

            foreach (var (page, end) in new[] { ("whole", later.AddSeconds(1)), ("left", cut) })
            {
                var history = await db.GetQuotaHistoryWithAccountsAsync(1, end, default);
                var point = history.Points.Single(p => p.WindowName == "secondary" && p.ObservedAt == at);
                Require(point.UsedPercent == 18 && point.SeriesKey is null && history.Points.All(p => p.ObservedAt != cut),
                    $"{stage} {page} changed B's secondary or admitted A's drop.");
                var owner = Owner(history, point);
                if (owner != expected) errors.Add($"{stage} {page}={Name(owner)}");
            }
        }
    });

    public static async Task ConflictOrderAsync()
    {
        var at = RecentMillisecond().AddTicks(1234);
        var single = Poll(at, "fixture-A", 'a');
        var pair = Poll(at.AddTicks(1), "fixture-B", 'b', secondaryUsed: 18);
        var duplicate = Poll(pair.FetchedAt, "fixture-A", 'a', secondaryUsed: 18);
        foreach (var pairFirst in new[] { true, false })
        {
            await WithDatabaseAsync(async db =>
            {
                if (!pairFirst) await CollectAsync(db, single);
                await CollectAsync(db, pair);
                await CollectAsync(db, duplicate);
                if (pairFirst) await CollectAsync(db, single);
                var observations = await ObservationsAsync(db, at);
                Require(observations.Count == 2
                    && observations.Single(o => o.SecondaryUsedPercent is null).AccountScopeHash == KeyA
                    && observations.Single(o => o.SecondaryUsedPercent == 18).AccountState == "conflict",
                    "Expected a verified single and a conflicting pair in the same millisecond.");
                var live = await LiveAsync(db);
                Require(live.ObservedAt == pair.FetchedAt && live.UsedPercent == 42 && !live.IsStale
                    && live.HasConflict && live.AccountKey is null,
                    $"Live primary missed the native conflict (pair first={pairFirst}, conflict={live.HasConflict}).");
            });
        }
    }

    private static async Task<string?> AdmissionAsync(TelemetryRepository db, DateTimeOffset at, string slot)
    {
        await using var connection = new SqliteConnection($"Data Source={db.DatabasePath};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var admission = connection.CreateCommand();
        admission.CommandText = """
            SELECT a.admission_state FROM quota_samples q JOIN quota_sample_admissions a USING(event_key)
            WHERE q.observed_at = $at AND q.window_name = $window;
            """;
        admission.Parameters.AddWithValue("$at", at.UtcDateTime.ToString("O"));
        admission.Parameters.AddWithValue("$window", slot);
        return (string?)await admission.ExecuteScalarAsync();
    }

    private static async Task<QuotaWindowStatus> LiveAsync(TelemetryRepository db, string slot = "primary") =>
        (await db.GetDashboardLiveSnapshotAsync()).Codex.QuotaAssessment.Windows.Single(w => w.WindowName == slot);

    private static string? Owner(QuotaHistorySnapshot history, QuotaHistoryPoint point) =>
        history.AccountRuns!.SingleOrDefault(r => r.WindowName == point.WindowName && r.SeriesKey == point.SeriesKey
            && r.From <= point.ObservedAt && r.Through >= point.ObservedAt)?.AccountKey;

    private static async Task RevokeAsync(TelemetryRepository db, CodexQuotaFetchResult poll, string survivor)
    {
        Require((await LiveAsync(db, poll.Windows.Single().WindowName)) is { HasConflict: true, AccountKey: null },
            "Both native claims must conflict before revocation.");
        var link = poll.RateLimitAccountLinks.Single();
        await RevokeLinkAsync(db, link);
        Require((await ObservationsAsync(db, poll.FetchedAt)).Single(o => o.SourceEventKey == link.ScopeRef).AccountScopeHash == survivor,
            "Revoking one native claim must preserve the other.");
    }

    private static async Task RevokeLinkAsync(TelemetryRepository db, CodexRateLimitAccountLink link)
    {
        var revoke = CodexRateLimitObservationExtractor.CreateAccountLink(link.ScopeKind, link.ScopeRef, null,
            link.AccountScopeHash, link.EvidenceType, link.EvidenceRef, link.EvidenceObservedAt, DateTimeOffset.UtcNow,
            CodexRateLimitAccountEvidence.Revokes, link.LinkKey);
        Require(await db.InsertCodexRateLimitAccountLinksAsync([revoke]) == 1, "Missing native claim revocation.");
    }

    private static async Task CheckReadingsAsync(TelemetryRepository db, string label, List<string> errors,
        DateTimeOffset primaryAt, string? primaryOwner, DateTimeOffset? secondaryAt = null)
    {
        var count = secondaryAt.HasValue ? 2 : 1;
        var live = (await db.GetDashboardLiveSnapshotAsync()).Codex.QuotaAssessment;
        var history = await db.GetQuotaHistoryWithAccountsAsync(1, default);
        Require(await db.CountAsync("quota_samples") == count && live.Windows.Count == count && history.Points.Count == count,
            $"{label} lost or duplicated a quota reading.");
        Check("primary", primaryAt, 42, primaryOwner);
        if (secondaryAt is { } time) Check("secondary", time, 18, KeyB);

        void Check(string slot, DateTimeOffset at, int used, string? owner)
        {
            var window = live.Windows.Single(w => w.WindowName == slot);
            var point = history.Points.Single(p => p.WindowName == slot);
            Require(window.ObservedAt == at && window.FetchedAt == at && window.UsedPercent == used && !window.IsStale
                && point.ObservedAt == at && point.UsedPercent == used && point.SeriesKey is null
                && window.Source == QuotaSources.CodexAppServerV2 && point.Source == window.Source,
                $"{label} changed the stored {slot} reading.");
            if (window.AccountKey != owner) errors.Add($"{label} live {slot}={Name(window.AccountKey)}");
            var runs = history.AccountRuns!.Where(r => r.WindowName == slot).ToArray();
            if (owner is null ? runs.Length != 0 :
                runs.Length != 1 || runs[0].AccountKey != owner || runs[0].SeriesKey != point.SeriesKey
                || runs[0].From != at || runs[0].Through != at)
                errors.Add($"{label} history {slot}={Name(runs.FirstOrDefault()?.AccountKey)}");
        }
    }

    private static string Name(string? key) => key is null ? "anonymous" : key == KeyA ? "A" : key == KeyB ? "B" : "other";

    private static async Task CheckNativeAsync(TelemetryRepository db, CodexQuotaFetchResult poll)
    {
        var observation = (await ObservationsAsync(db, poll.FetchedAt)).Single();
        Require(observation.AccountScopeHash == KeyB && observation.SourceEventKey == poll.RateLimitObservations.Single().SourceEventKey,
            "B's native observation and account must survive a quota collision.");
        await using var connection = new SqliteConnection($"Data Source={db.DatabasePath};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT link_key FROM codex_rate_limit_account_links;";
        await using var rows = await command.ExecuteReaderAsync();
        Require(await rows.ReadAsync() && rows.GetString(0) == poll.RateLimitAccountLinks.Single().LinkKey && !await rows.ReadAsync(),
            "The collector changed or duplicated the native link key.");
    }

    private static Task<IReadOnlyList<CodexRateLimitObservation>> ObservationsAsync(TelemetryRepository db, DateTimeOffset at) =>
        db.GetCodexRateLimitObservationsAsync(at.AddSeconds(-1), at.AddSeconds(1));

    private static DateTimeOffset RecentMillisecond() =>
        DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeMilliseconds());

    private static CodexQuotaFetchResult Poll(DateTimeOffset at, bool native, bool both = false) =>
        Poll(at, native ? "fixture-B" : "fixture-A", null, secondaryUsed: both ? 18 : null, native: native);

    private static CodexQuotaFetchResult Poll(DateTimeOffset at, string? accountId, char? scope,
        int? primaryUsed = 42, int? secondaryUsed = null, long? resetAt = null, bool native = true)
    {
        var reset = resetAt ?? at.AddHours(3).ToUnixTimeSeconds();
        var primary = primaryUsed is null ? null : new { usedPercent = primaryUsed.Value, windowDurationMins = 300, resetsAt = reset };
        var secondary = secondaryUsed is null ? null : new { usedPercent = secondaryUsed.Value, windowDurationMins = 10080, resetsAt = reset + 86400 };
        var json = JsonSerializer.Serialize(new
        {
            accountId,
            rateLimitsByLimitId = new { codex = new { planType = "pro", primary, secondary } }
        });
        var poll = CodexAppServerQuotaClient.ParseRateLimitsResult(json, at);
        Require(poll.State == "ready" && poll.AccountScopeHash is null, "Expected a successful unscoped poll.");
        if (!native) return poll;
        var reading = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, at, DateTimeOffset.UtcNow);
        return poll with
        {
            AccountScopeHash = scope is char ch ? new string(ch, 64) : null,
            AccountScopeProvenance = scope is null ? null : TelemetryRepository.AccountReadEmailScopeSourceV12,
            RateLimitObservations = reading.Observations,
            RateLimitAccountLinks = reading.AccountLinks
        };
    }

    private static Task CollectAsync(TelemetryRepository db, CodexQuotaFetchResult poll) =>
        new CodexQuotaCollector(db, _ => Task.FromResult(poll)).CollectOnceAsync();

    private static async Task WithDatabaseAsync(Func<TelemetryRepository, Task> test)
    {
        var root = Directory.CreateTempSubdirectory("quota-poll-evidence-");
        var db = new TelemetryRepository(Path.Combine(root.FullName, "poll.db"));
        try
        {
            await db.InitializeAsync(runAccountingQualityDiagnostic: false);
            await test(db);
        }
        finally
        {
            db.ClearIdleConnectionPool();
            root.Delete(recursive: true);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
