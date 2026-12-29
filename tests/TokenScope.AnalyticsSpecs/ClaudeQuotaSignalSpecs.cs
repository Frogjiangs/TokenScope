using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;

/// <summary>
/// Claude quota signals: parsing (scale, precision, rounding, privacy),
/// append-only storage, idempotent replay across log rotation and seed
/// overlap, account evidence and the series cross-check.
/// </summary>
internal static class ClaudeQuotaSignalSpecs
{
    private const string SchoolAccount = "11111111-1111-4111-8111-111111111111";
    private const string SchoolOrg = "22222222-2222-4222-8222-222222222222";
    private const string PersonalAccount = "33333333-3333-4333-8333-333333333333";
    private const string PersonalOrg = "44444444-4444-4444-8444-444444444444";
    private const string SessionA = "aaaaaaaa-0000-4000-8000-000000000001";
    private const string SessionB = "bbbbbbbb-0000-4000-8000-000000000002";

    public static Task ParsersKeepScalePrecisionAndRoundingAsync()
    {
        var at = new DateTimeOffset(2026, 12, 8, 23, 51, 47, 72, TimeSpan.Zero);
        var line = LogLine(at, "claude-school", "e-1", SessionA, "five_hour", "0.29", 1796781600, "allowed");
        var parsed = ClaudeQuotaSignalParsers.ParseT3LogLine(line);
        Expect(parsed is not null, "A rate_limit_event line was not parsed.");
        Expect(parsed!.Instance == "claude-school" && parsed.SessionKey == ClaudeQuotaSignalKeys.Hash(SessionA) && parsed.EventKey == ClaudeQuotaSignalKeys.ShortHash("e-1"),
            "Instance, session or event id was lost.");
        Expect(parsed.ObservedAt == at, "written_at was not used as the observation time.");
        var record = ClaudeQuotaSignalRecords.FromRateLimitEvent(
            parsed, ClaudeQuotaSources.T3ProviderLog, "events.x.log", at);
        var reading = record.Readings.Single();
        Expect(reading.UsedPercent == 29d, $"0.29 must be exactly 29 points, not {reading.UsedPercent:R}.");
        Expect(reading.ValueRaw == "0.29" && reading.ValueScale == ClaudeQuotaValueScales.Ratio
               && reading.ValuePrecision == 0.01 && reading.Rounding == ClaudeQuotaRounding.Unknown
               && reading.ResolutionPoints == 1.0,
            "A T3 ratio must keep its raw text, the 0–1 scale, 0.01 precision and unknown rounding.");
        Expect(reading.ResetsAt == DateTimeOffset.FromUnixTimeSeconds(1796781600) && reading.LimitScope == ClaudeQuotaScopes.FiveHour,
            "The five-hour reset was not read.");

        // The same text inside a message or tool call is not an event.
        var mention = "[2026-12-08T23:51:47.072Z] NTIVE: " + JsonSerializer.Serialize(new
        {
            provider = "claudeAgent",
            kind = "protocol",
            providerSessionId = "provider-session:provider-instance:claude-school:thread:x",
            @event = new { payload = new { type = "assistant", note = "rate_limit_event" } }
        });
        Expect(ClaudeQuotaSignalParsers.MayContainRateLimitEvent(Encoding.UTF8.GetBytes(mention))
               && ClaudeQuotaSignalParsers.ParseT3LogLine(mention) is null,
            "A mention of rate_limit_event inside another payload was taken as an event.");

        // An event with no window still confirms the limit and its reset.
        var bare = BareEventLine(at, "claude-school", "e-bare", SessionA, "five_hour", 1796799600, "allowed");
        var bareRecord = ClaudeQuotaSignalRecords.FromRateLimitEvent(
            ClaudeQuotaSignalParsers.ParseT3LogLine(bare)!, ClaudeQuotaSources.T3ProviderLog, null,
            at);
        var bareReading = bareRecord.Readings.Single();
        Expect(bareReading.UsedPercent is null && bareReading.ValueScale == ClaudeQuotaValueScales.Absent
               && bareReading.ResetsAt == DateTimeOffset.FromUnixTimeSeconds(1796799600),
            "A window-less event must keep its reset and store no number.");
        var rejected = BareEventLine(at, "claude-school", "e-rej", SessionA, "five_hour", 1796799600, "rejected");
        Expect(ClaudeQuotaSignalRecords.FromRateLimitEvent(
                ClaudeQuotaSignalParsers.ParseT3LogLine(rejected)!, ClaudeQuotaSources.T3ProviderLog, null,
                at).Readings.Single().ValueScale == ClaudeQuotaValueScales.CensoredAtLimit,
            "A rejected event without a number is a censored point at the limit.");

        Expect(ClaudeQuotaScopes.Normalize("seven_day_overage_included") == ClaudeQuotaScopes.WeeklyAll
               && ClaudeQuotaScopes.Normalize("seven_day") == ClaudeQuotaScopes.WeeklyAll
               && ClaudeQuotaScopes.Normalize("limit:weekly_scoped:fable") == ClaudeQuotaScopes.WeeklyScoped
               && ClaudeQuotaScopes.Normalize("seven_day_oauth_apps") == ClaudeQuotaScopes.WeeklyOauthApps
               && ClaudeQuotaScopes.Normalize("something_new") == ClaudeQuotaScopes.Other,
            "Limit families were merged or mislabeled.");
        Expect(ClaudeQuotaSignalRecords.ScopeModelFromNotice("You've hit your Fable limit · resets Dec 2") == "Fable"
               && ClaudeQuotaSignalRecords.ScopeModelFromNotice("You've hit your session limit · resets 7pm") is null
               && ClaudeQuotaSignalRecords.ScopeModelFromNotice("You've hit your weekly limit") is null,
            "The model named by a refusal was not read, or a generic limit was taken as a model.");
        return Task.CompletedTask;
    }

    /// <summary>Official list prices (platform.claude.com, fetched 2026-12-12T02:35Z).</summary>
    public static Task PriceCardMatchesOfficialCacheReadsAsync()
    {
        static decimal PerMillion(string model, long input, long output, long write5m, long write1h, long read) =>
            ClaudeModelPricing.Estimate(model, input, output, write5m, write1h, read)!.Value;
        Expect(PerMillion("claude-sonnet-5-5", 0, 0, 0, 0, 1_000_000) == 0.10m,
            "Sonnet 5.5 cache hits are 0.05x its $2 input: $0.10 per million.");
        Expect(PerMillion("claude-sonnet-5-5", 1_000_000, 1_000_000, 1_000_000, 1_000_000, 0) == 2m + 10m + 2.5m + 4m,
            "Sonnet 5.5 input, output and cache writes changed.");
        Expect(PerMillion("claude-opus-5-5", 0, 0, 0, 0, 1_000_000) == 0.20m
               && PerMillion("claude-fable-5-2", 0, 0, 0, 0, 1_000_000) == 0.20m
               && PerMillion("claude-sonnet-5", 0, 0, 0, 0, 1_000_000) == 0.20m,
            "Opus 5.5, Fable 5.2 and Sonnet 5 cache reads stay at $0.20 per million.");
        Expect(ClaudeModelPricing.TryGetPrice("anthropic.claude-opus-5-6[1m]", out var current)
            && current == new ClaudeModelPrice("opus", 4m, 20m, 5m, 8m, 0.20m)
            && ClaudeModelPricing.Estimate("claude-opus-5-6-20261221", 1_000_000, 1_000_000,
                1_000_000, 1_000_000, 1_000_000, "fast") == 74.4m
            && !ClaudeModelPricing.TryGetPrice("claude-opus-5-60", out _),
            "Opus 5.6 must have its own supported model id, cache rates and Fast tier.");
        Expect(ClaudeModelPricing.TryGetPrice("claude-sonnet-5-6-20261221", out var sonnet)
            && sonnet == new ClaudeModelPrice("sonnet", 2m, 10m, 2.5m, 4m, 0.10m)
            && ClaudeModelPricing.ReferenceFor("claude-sonnet-5-6") is { Source: "anthropic_api_list_prices_2026-12-28" }
            && ClaudeModelPricing.ReferenceFor("claude-opus-5-6") is { Source: "anthropic_api_list_prices_2026-12-21" },
            "Sonnet 5.6 must have the five official rates, and Opus 5.6 the source it was read from.");
        Expect(ClaudeModelPricing.SourceId == "anthropic_api_list_prices_2026-12-28",
            "The price card version must change with the card, so stored costs are repriced.");
        return Task.CompletedTask;
    }

    public static async Task Opus56UpgradeAsync()
    {
        var root = Directory.CreateTempSubdirectory("opus-price-");
        try
        {
            var path = Path.Combine(root.FullName, "fixture.db");
            var store = new ClaudeCodeStore(path);
            await store.InitializeAsync();
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = """
                UPDATE cc_meta SET value='anthropic_api_list_prices_2026-12-12' WHERE key='pricing_source';
                INSERT INTO cc_messages(message_key, model, speed, cost_usd, observed_at, session_id, source_path,
                    input_tokens, output_tokens, cache_write_5m_tokens, cache_write_1h_tokens, cache_read_tokens)
                VALUES ('a','claude-opus-5-5',null,7,'2026-12-21T19:30:00.000Z','s','f',10,1,0,0,0),
                       ('b','claude-opus-5-6',null,null,'2026-12-21T20:00:00.000Z','s','f',1000000,0,0,0,0),
                       ('c','anthropic.claude-opus-5-6[1m]','fast',null,'2026-12-21T20:01:00.000Z','s','f',0,0,0,0,1000000),
                       ('d','claude-opus-5-60',null,null,'2026-12-21T20:05:00.000Z','s','f',0,1,0,0,0),
                       ('e','claude-opus-5-6',null,8,'2026-12-21T20:09:00.000Z','s','f',0,1,0,0,0);
                CREATE TABLE touched(id TEXT);
                CREATE TRIGGER counted AFTER UPDATE OF cost_usd ON cc_messages
                BEGIN INSERT INTO touched VALUES(NEW.message_key); END;
                CREATE TRIGGER interrupted BEFORE UPDATE OF cost_usd ON cc_messages WHEN OLD.message_key='c'
                BEGIN SELECT RAISE(ABORT,'interrupted'); END;
                """;
            await cmd.ExecuteNonQueryAsync();
            var failed = false;
            try { await store.InitializeAsync(); }
            catch (SqliteException e) when (e.SqliteErrorCode == 19) { failed = true; }
            cmd.CommandText = """
                SELECT NOT EXISTS(SELECT 1 FROM touched)
                    AND (SELECT value FROM cc_meta WHERE key='pricing_source')='anthropic_api_list_prices_2026-12-12';
                """;
            Expect(failed && await cmd.ExecuteScalarAsync() is 1L,
                "The interrupted upgrade did not roll back its charge rows and price source together.");
            cmd.CommandText = "DROP TRIGGER interrupted;";
            await cmd.ExecuteNonQueryAsync();
            await store.InitializeAsync();
            await store.InitializeAsync();
            cmd.CommandText = """
                SELECT count(*)=5 AND (SELECT count(*) FROM touched)=2
                    AND sum(message_key='a' AND cost_usd=7 AND model='claude-opus-5-5')=1
                    AND sum(message_key='b' AND cost_usd=4)=1 AND sum(message_key='c' AND cost_usd=0.4)=1
                    AND sum(message_key='d' AND cost_usd IS NULL)=1 AND sum(message_key='e' AND cost_usd=8)=1
                    AND (SELECT value FROM cc_meta WHERE key='pricing_source')=$source
                FROM cc_messages;
                """;
            cmd.Parameters.AddWithValue("$source", ClaudeModelPricing.SourceId);
            Expect(await cmd.ExecuteScalarAsync() is 1L, "Only previously unpriced Opus 5.6 rows should change once.");

            // The card of 2026-12-21 lacked Sonnet 5.6. Its rows get a cost, no other row changes.
            cmd.CommandText = """
                DELETE FROM touched;
                UPDATE cc_meta SET value='anthropic_api_list_prices_2026-12-21' WHERE key='pricing_source';
                INSERT INTO cc_messages(message_key, model, speed, cost_usd, observed_at, session_id, source_path,
                    input_tokens, output_tokens, cache_write_5m_tokens, cache_write_1h_tokens, cache_read_tokens)
                VALUES ('f','claude-sonnet-5-6',null,null,'2026-12-27T20:00:00.000Z','s','f',1000000,100000,0,0,1000000);
                """;
            await cmd.ExecuteNonQueryAsync();
            await store.InitializeAsync();
            await store.InitializeAsync();
            cmd.CommandText = "SELECT (SELECT group_concat(id) FROM touched)='f' AND cost_usd=3.1 FROM cc_messages WHERE message_key='f';";
            Expect(await cmd.ExecuteScalarAsync() is 1L, "The Sonnet 5.6 row did not get its cost once.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    public static Task ClaudeConfigParserReadsOnlyNumbersAndHashesAsync()
    {
        var json = ClaudeJson(PersonalAccount, PersonalOrg, "claude_max", 1797046226912, sevenDayPrecise: "19.1",
            sevenDayInt: "20", fiveHourNull: true, scoped: true);
        var snapshot = ClaudeQuotaSignalParsers.ParseClaudeConfig(Encoding.UTF8.GetBytes(json));
        Expect(snapshot is not null && snapshot.HasUsage, "The cached usage was not read.");
        Expect(snapshot!.OauthAccountHash == ClaudeQuotaSignalKeys.Hash(PersonalAccount)
               && snapshot.CachedAccountHash == ClaudeQuotaSignalKeys.Hash(PersonalAccount)
               && snapshot.OauthOrgHash == ClaudeQuotaSignalKeys.Hash(PersonalOrg)
               && snapshot.OauthAccountHash!.Length == 10,
            "Account and organization must be 10-digit hashes.");
        Expect(snapshot.PlanType == "claude_max" && snapshot.RateLimitTier == "default_claude_max_20x"
               && snapshot.Profile is { BillingType: "stripe_subscription", HasExtraUsageEnabled: false },
            "Plan enums were not read.");
        var serialized = JsonSerializer.Serialize(snapshot) + snapshot.Profile!.FieldsJson + snapshot.ExtraJson;
        foreach (var secret in new[] { "person@example.invalid", "Synthetic Person", "Synthetic Org", PersonalAccount, PersonalOrg, "2026-04-18" })
        {
            Expect(!serialized.Contains(secret, StringComparison.OrdinalIgnoreCase),
                $"A personal or identity field leaked into the parsed snapshot: {secret}.");
        }

        var injected = json.Replace("\"spend\":", "\"future_metric\":{\"utilization\":9},\"" + SessionA
            + "\":{\"utilization\":8},\"spend\":", StringComparison.Ordinal);
        var redacted = ClaudeQuotaSignalParsers.ParseClaudeConfig(Encoding.UTF8.GetBytes(injected))!;
        Expect(redacted.Windows.Count == snapshot.Windows.Count && redacted.ExtraJson!.Contains("future_metric")
            && !redacted.ExtraJson.Contains(SessionA) && !redacted.ExtraJson.Contains("used_amount_minor"),
            "Unknown config fields leaked dynamic keys or non-whitelisted values.");
        var weekly = snapshot.Windows.Single(window => window.WindowKey == "limit:weekly_all");
        Expect(weekly.PreciseRaw == "19.1" && weekly.ReportedRaw == "20" && weekly.IsActive == true,
            "The shared weekly limit lost its 0.1-point value, its integer or its state.");
        Expect(snapshot.Windows.All(window => window.WindowKey != "seven_day"),
            "The utilization map repeated the weekly window already carried by the limits list.");
        var scoped = snapshot.Windows.Single(window => window.WindowKey == "limit:weekly_scoped:fable");
        Expect(scoped.ScopeModel == "Fable" && scoped.IsActive == false && scoped.PreciseRaw == "0",
            "The Fable-scoped weekly limit was not kept as its own limit.");
        Expect(snapshot.ExtraJson is { } extras
               && extras.Contains("\"allowance_percent_of_weekly\":50", StringComparison.Ordinal)
               && extras.Contains("\"claude_code\"", StringComparison.Ordinal),
            "Scoped shares or the weekly breakdown were not kept.");

        var record = ClaudeQuotaSignalRecords.FromConfigSnapshot(
            snapshot, "t3:claude-personal-1",
            null, DateTimeOffset.UtcNow)!;
        var stored = record.Readings.Single(r => r.WindowKey == "limit:weekly_all");
        Expect(stored.ExtraJson!.Contains("\"limit_index\":0") && stored.ExtraJson.Contains("\"group\":\"weekly\""),
            "The source limit_index or group was lost.");
        Expect(stored.UsedPercent == 19.1 && stored.ValueScale == ClaudeQuotaValueScales.Percent
               && stored.ValuePrecision == 0.1 && stored.Rounding == ClaudeQuotaRounding.Precise
               && stored.ReportedPercent == 20,
            "A 0.1-point reading must keep the 0–100 scale and its rounded-up integer companion.");
        var profile = ClaudeQuotaSignalRecords.FromProfile(snapshot, "t3:claude-personal-1", DateTimeOffset.UtcNow)!;
        Expect(profile.Readings.Count == 0 && profile.Observation.PlanType == "claude_max"
               && profile.Observation.ObservedAt == DateTimeOffset.FromUnixTimeMilliseconds(1797046000000),
            "The plan profile must be an observation of its own fetch time without readings.");

        var desktop = ClaudeQuotaSignalParsers.ParseDesktopHistory(Encoding.UTF8.GetBytes(
            "﻿{\"version\":1,\"samples\":[{\"t\":1797046109804,\"org\":\"" + PersonalOrg + "\",\"u\":{\"sd\":20}},"
            + "{\"t\":1797046209804,\"org\":\"" + SchoolOrg + "\",\"u\":{}}]}"));
        Expect(desktop.Count == 2 && desktop[0].OrgHash == ClaudeQuotaSignalKeys.Hash(PersonalOrg)
               && desktop[0].Values.Single() == ("sd", "20") && desktop[1].Values.Count == 0,
            "Desktop samples were not read with hashed organizations and raw values.");
        var desktopReading = ClaudeQuotaSignalRecords.FromDesktopSample(desktop[0], DateTimeOffset.UtcNow)
            .Readings.Single();
        Expect(desktopReading.Rounding == ClaudeQuotaRounding.Unknown && desktopReading.ValuePrecision == 1.0
               && desktopReading.LimitScope == ClaudeQuotaScopes.WeeklyAll,
            "A Desktop integer must be stored as a whole percentage of unknown rounding.");
        return Task.CompletedTask;
    }

    public static async Task StoreIsAppendOnlyAndIdempotentAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var store = new ClaudeQuotaSignalStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            await store.InitializeAsync();
            var at = new DateTimeOffset(2026, 12, 9, 7, 0, 0, TimeSpan.Zero);
            var record = ClaudeQuotaSignalRecords.FromRateLimitEvent(
                ClaudeQuotaSignalParsers.ParseT3LogLine(
                    LogLine(at, "claude-school", "e-1", SessionA, "five_hour", "0.07", 1796817600, "allowed"))!,
                ClaudeQuotaSources.T3ProviderLog, "events.a.log", at);
            var first = await store.InsertAsync([record]);
            var again = await store.InsertAsync([record with { Observation = record.Observation with { SourceDetail = "other.log" } }]);
            Expect(first == new ClaudeQuotaInsertResult(1, 1) && again == new ClaudeQuotaInsertResult(0, 0),
                $"Replaying a stored event must add nothing (first {first}, again {again}).");
            var rows = await store.GetReadingsAsync(new ClaudeQuotaSignalQuery());
            Expect(rows.Single().SourceDetail == "events.a.log", "The first stored observation was changed by a replay.");

            await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
            await connection.OpenAsync();
            // This temporary database is writable: the append-only triggers must reject each change.
            string[] rejected = [
                "UPDATE cc_quota_readings SET used_percent = 1;", "DELETE FROM cc_quota_readings;",
                "UPDATE cc_quota_observations SET account_hash = 'x';", "DELETE FROM cc_quota_observations;"];
            var before = await ReadObservationsAsync();
            Expect(before.Count == 1 && before[0].Key == record.Observation.ObservationKey && before[0].AccountHash is null,
                "Expected one original T3 observation with a NULL account hash.");
            foreach (var sql in rejected)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                var refused = false;
                try
                {
                    await command.ExecuteNonQueryAsync();
                }
                catch (SqliteException exception) when (exception.Message.Contains("append-only", StringComparison.Ordinal))
                {
                    refused = true;
                }

                Expect(refused, $"The store accepted a change to a stored signal: {sql}");
                var after = await ReadObservationsAsync();
                Expect(after.Count == before.Count, $"The observation count changed after: {sql}");
                Expect(after.SequenceEqual(before), $"An observation key or account hash changed after: {sql}");
            }

            Expect((await store.GetReadingsAsync(new ClaudeQuotaSignalQuery())).Single().UsedPercent == 7d,
                "A stored reading changed.");

            async Task<List<(string Key, string? AccountHash)>> ReadObservationsAsync()
            {
                await using var query = connection.CreateCommand();
                query.CommandText = "SELECT observation_key, account_hash FROM cc_quota_observations ORDER BY observation_key;";
                await using var reader = await query.ExecuteReaderAsync();
                var observations = new List<(string Key, string? AccountHash)>();
                while (await reader.ReadAsync())
                    observations.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
                return observations;
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    public static async Task CollectorKeepsEverySourceOnceAcrossRotationAndSeedsAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var fixture = Fixture.Create(root);
            var store = new ClaudeQuotaSignalStore(Path.Combine(root, "data", "claude-code.db"));
            await store.InitializeAsync();
            var collector = new ClaudeQuotaSignalCollector(store, fixture.Options);
            Expect(await collector.RunOnceAsync(), "The first pass did not catch up with the logs.");
            var status = collector.GetStatus();
            var totals = (await store.GetTotalsAsync()).ToDictionary(t => t.Source, t => t.Observations);
            Expect(totals.GetValueOrDefault(ClaudeQuotaSources.T3ProviderLog) == 5,
                $"Expected 5 logged events (one repeated across rotation, one partial line pending), got {totals.GetValueOrDefault(ClaudeQuotaSources.T3ProviderLog)}.");
            Expect(totals.GetValueOrDefault(ClaudeQuotaSources.T3SeedCsv) == 1,
                "The seed must add only the event the logs no longer hold.");
            Expect(totals.GetValueOrDefault(ClaudeQuotaSources.DesktopPlanHistory) == 3,
                "Every Desktop sample must be kept, not only the latest.");
            Expect(totals.GetValueOrDefault(ClaudeQuotaSources.ClaudeConfigCache) == 5,
                $"Expected 5 distinct config fetches (plateaus are evidence), got {totals.GetValueOrDefault(ClaudeQuotaSources.ClaudeConfigCache)}.");
            Expect(totals.GetValueOrDefault(ClaudeQuotaSources.TranscriptLimitEvent) == 2,
                "Both transcript notices must be copied.");
            Expect(totals.GetValueOrDefault(ClaudeQuotaSources.ClaudeConfigProfile) == 2,
                $"Expected one plan profile per account and fetch, got {totals.GetValueOrDefault(ClaudeQuotaSources.ClaudeConfigProfile)}.");
            Expect(status.Seeds.Single().RowsParsed == 2 && status.Seeds.Single().NewObservations == 1,
                "The seed status does not say what was new.");

            var all = await store.GetReadingsAsync(new ClaudeQuotaSignalQuery(Limit: 1000));
            var school = ClaudeQuotaSignalKeys.Hash(SchoolAccount);
            var personal = ClaudeQuotaSignalKeys.Hash(PersonalAccount);
            Expect(all.Where(r => r.Source == ClaudeQuotaSources.T3ProviderLog && r.Instance == "claude-school")
                       .All(r => r.AccountHash == school && r.AccountBasis == ClaudeQuotaAccountBases.InstanceLink && r.QuarantineReason is null),
                "T3 school events did not use the mapping effective at the event time.");
            Expect(all.Where(r => r.Instance == "claude-personal-1" && r.Source == ClaudeQuotaSources.T3ProviderLog)
                       .All(r => r.AccountHash == personal && r.LimitScope is ClaudeQuotaScopes.WeeklyAll or ClaudeQuotaScopes.WeeklyScoped),
                "Personal events did not use the mapping effective at the event time.");
            Expect(all.Any(r => r.Source == ClaudeQuotaSources.T3ProviderLog && r.Instance == "claude-gone" && r.AccountHash is null
                                && r.AccountBasis == ClaudeQuotaAccountBases.None && r.QuarantineReason == "unlinked_instance"),
                "An event of an instance no longer configured must stay unassigned.");
            Expect(all.Where(r => r.Source == ClaudeQuotaSources.DesktopPlanHistory && r.OrgHash == ClaudeQuotaSignalKeys.Hash(SchoolOrg))
                       .All(r => r.AccountHash is null && r.QuarantineReason == "org_ambiguous"),
                "Historical Desktop samples were backfilled from a current login.");
            var notices = all.Where(r => r.Source == ClaudeQuotaSources.TranscriptLimitEvent).ToArray();
            Expect(notices.Any(r => r.WindowKey == "seven_day_overage_included" && r.LimitScope == ClaudeQuotaScopes.WeeklyScoped
                                    && r.ScopeModel == "Fable" && r.AccountHash == personal
                                    && r.AccountBasis == ClaudeQuotaAccountBases.SameSessionRateLimitEvent)
                   && notices.Any(r => r.WindowKey == "five_hour" && r.AccountHash is null && r.QuarantineReason == "copy_without_original"),
                "Transcript notices lost their raw kind, their Fable scope or their account evidence.");

            // The default directory names the personal account but carries the
            // school five-hour window: it is quarantined, not merged.
            var views = ClaudeQuotaSignalReader.Classify(all);
            var home = views.Where(v => v.Reading.Instance == "home" && v.Reading.Source == ClaudeQuotaSources.ClaudeConfigCache).ToArray();
            Expect(home.Length > 0 && home.All(v => v.Quarantined)
                   && home.Any(v => v.SeriesCheck == ClaudeQuotaSignalReader.ConflictsWithOtherAccount),
                "A snapshot whose reset belongs to another account's series was not quarantined.");
            var filtered = await store.GetReadingsAsync(new ClaudeQuotaSignalQuery(LimitScope: ClaudeQuotaScopes.WeeklyAll,
                Source: ClaudeQuotaSources.ClaudeConfigCache));
            Expect(filtered.Where(r => r.Instance == "home").Single() is
                { QuarantineReason: "phase_conflict", AccountHash: null, ClaimedAccountHash: not null },
                "Scope filtering lost a conflict found in a sibling reading.");
            var instanceSnapshots = views.Where(v => v.Reading.Instance == "t3:claude-personal-1" && v.Reading.Source == ClaudeQuotaSources.ClaudeConfigCache).ToArray();
            Expect(instanceSnapshots.Length > 0 && instanceSnapshots.All(v => !v.Quarantined)
                   && instanceSnapshots.Any(v => v.SeriesCheck == ClaudeQuotaSignalReader.MatchesAccountSeries),
                "The instance's own snapshot must match its account series.");
            await CheckNativeOverviewAsync(root, store, collector);

            // Replay: nothing new. Then rotate the live log and append one event.
            Expect(await collector.RunOnceAsync(), "The second pass did not stay caught up.");
            var replay = await store.GetTotalsAsync();
            Expect(replay.Sum(t => t.Observations) == totals.Values.Sum(),
                "A replay over unchanged sources added rows.");
            fixture.RotateAndAppend();
            await new ClaudeQuotaSignalCollector(store, fixture.Options).RunOnceAsync();
            var afterRotation = (await store.GetTotalsAsync()).ToDictionary(t => t.Source, t => t.Observations);
            Expect(afterRotation[ClaudeQuotaSources.T3ProviderLog] == 7,
                $"After rotation only the completed partial line and the new event may be added (got {afterRotation[ClaudeQuotaSources.T3ProviderLog]}).");
            Expect(afterRotation[ClaudeQuotaSources.ClaudeConfigCache] == totals[ClaudeQuotaSources.ClaudeConfigCache],
                "A restarted collector stored an unchanged config snapshot again.");
            fixture.ChangeConfig();
            await collector.RunOnceAsync();
            var changed = await store.GetReadingsAsync(new ClaudeQuotaSignalQuery(Source: ClaudeQuotaSources.ClaudeConfigCache, Limit: 1000));
            var newest = changed.Where(r => r.Instance == "t3:claude-personal-1" && r.WindowKey == "limit:weekly_all")
                .MaxBy(r => r.ObservedAt)!;
            Expect(newest.UsedPercent == 21.2 && newest.PreviousFetchAt is not null,
                "A changed config snapshot was not stored with the fetch it follows.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckNativeOverviewAsync(
        string root, ClaudeQuotaSignalStore signals, ClaudeQuotaSignalCollector collector)
    {
        var desktop = Path.Combine(root, "overview-metadata");
        var profile = Directory.CreateDirectory(Path.Combine(desktop, "profile")).FullName;
        foreach (var id in new[] { SchoolAccount, PersonalAccount })
            Directory.CreateDirectory(Path.Combine(profile, "claude-code-sessions", id));
        var config = Path.Combine(profile, "config.json");
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new { lastKnownAccountUuid = PersonalAccount }));
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1797046226912).AddMinutes(1);
        var native = new ClaudeCodeStore(signals.DatabasePath);
        var service = new ClaudeCodeAnalyticsService(native,
            () => new ClaudeCodeCollectorStatus("ready", [], 0, now, now, 0, null), desktop)
        {
            QuotaSource = () => collector
        };
        var overview = await service.GetOverviewAsync(now, accountScope: "current");
        var personal = overview.AccountModels.Single(row => row.AccountKey == overview.AccountScope);
        var school = overview.AccountModels.Single(row => !row.IsCurrent);
        Expect(overview.QuotaSummary is { CollectorState: "watching", ReplayPending: false,
                   QuarantinedObservations: > 0, UnlinkedObservations: 0 }
               && personal.IsCurrent && personal.Quota is { Status: "observed" }
               && personal.Quota.Pools.Single(p => p.LimitScope == "weekly_all")
                  is { Percent: 19.1, IsActive: true, State: "observed", Source: "claude_config_cache" }
               && personal.Quota.Pools.Single(p => p.LimitScope == "weekly_scoped")
                  is { Percent: 0, IsActive: false, State: "inactive", ScopeModel: "Fable" }
               && personal.Quota.Pools.All(p => p.LimitScope != "five_hour")
               && school.Quota!.Pools.Single(p => p.LimitScope == "five_hour")
                  is { State: "expired", Source: "t3_provider_log", Percent: 8 }
               && school.Quota.Pools.Single(p => p.LimitScope == "weekly_all")
                  is { State: "inactive", Percent: 0, IsActive: false },
            "A quarantined Desktop/home sample or a stale reset crossed account or pool boundaries.");
        var json = JsonSerializer.Serialize(overview.AccountModels.Select(row => row.Quota));
        Expect(!json.Contains(SchoolAccount) && !json.Contains(PersonalAccount)
               && !json.Contains(ClaudeQuotaSignalKeys.Hash(PersonalAccount)!)
               && !json.Contains(ClaudeQuotaSignalKeys.Hash(SchoolAccount)!),
            "The inline quota reader exposed another identity instead of using its parent account row.");
        await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new { lastKnownAccountUuid = SchoolAccount }));
        var reset = personal.Quota!.Pools.Single(p => p.LimitScope == "weekly_all").ResetsAt!.Value;
        var switched = await service.GetOverviewAsync(reset, accountScope: "current");
        Expect(switched.AccountScope == school.AccountKey
               && switched.AccountModels.Single(row => !row.IsCurrent).Quota!.Pools
                   .Single(p => p.LimitScope == "weekly_all") is { State: "expired", Percent: 19.1 },
            "Crossing a reset or switching the Desktop login must not turn an old reading into a current one.");
    }

    public static async Task IdentityAndIntervalEvidenceAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var store = new ClaudeQuotaSignalStore(Path.Combine(root, "claude-code.db"));
            await store.InitializeAsync();
            var ids = new ClaudeQuotaIdentities();
            var a = ids.Account(SchoolAccount)!;
            var b = ids.Account(PersonalAccount)!;
            var orgA = ids.Organization(SchoolOrg)!;
            var orgB = ids.Organization(PersonalOrg)!;
            Expect(ids.Account("") == null && ids.Session(null) == null && ids.Event("") == null, "Empty identity was hashed.");
            var at = new DateTimeOffset(2026, 12, 8, 22, 0, 0, TimeSpan.Zero);
            var links = new List<ClaudeQuotaLink>
            {
                new("isolated", a, orgA, at, "claude_json_snapshot"),
                new("isolated", a, orgA, at.AddMinutes(2), "claude_json_snapshot")
            };
            ClaudeQuotaRecord Event(int minute, string instance, string session, int offset = 0)
            {
                var time = at.AddMinutes(minute);
                var line = LogLine(time, instance, Guid.NewGuid().ToString(), session, "five_hour", "1.01",
                    at.AddHours(4).ToUnixTimeSeconds() + offset, "rejected");
                var e = ClaudeQuotaSignalParsers.ParseT3LogLine(line, ids)!;
                return ClaudeQuotaSignalRecords.FromRateLimitEvent(e, ClaudeQuotaSources.T3ProviderLog,
                    "events." + session + ".log", at);
            }

            var rows = new[] { Event(-1, "isolated", SessionA), Event(1, "isolated", SessionA),
                Event(2, "isolated", SessionA, 180), Event(3, "isolated", SessionA),
                Event(4, "isolated", SessionB), Event(5, "isolated", SessionB, 181),
                Event(10, "conflict", SessionA) };
            var duplicate = Event(1, "isolated", SessionB);
            Expect(duplicate.Observation.ObservationKey == rows[1].Observation.ObservationKey
                && duplicate.Observation.SourceRecordId != rows[1].Observation.SourceRecordId,
                "The natural event key depends on the UUID or session.");
            Expect(rows.All(x => x.Observation.AccountHash == null && x.Observation.SourceDetail == null
                && x.Observation.SessionKey?.Length == 10 && x.Observation.SourceRecordId?.Length == 10
                && x.Readings.Single().UsedPercent == 101 && x.Readings.Single().Rounding == "unknown"),
                "A log identity, current account or incorrect over-limit percent was stored.");
            await store.InsertAsync(rows);
            Expect((await store.InsertAsync([duplicate])).Observations == 0, "A renamed SDK event was counted twice.");
            await store.ResolveAsync(ids, links, [], [], at.AddMinutes(3), default);
            Expect(store.Resolutions[rows[3].Observation.ObservationKey].Account == a, "Open interval ignored.");
            links = [new("isolated", b, orgB, at.AddMinutes(4), "claude_json_snapshot"),
                new("conflict", a, orgA, at, "claude_json_snapshot"), new("conflict", b, orgB, at, "claude_json_snapshot")];
            await store.ResolveAsync(ids, links, [], [], at.AddMinutes(11), default);
            var result = await store.GetReadingsAsync(new());
            Expect(result.Count == rows.Length && result[0].QuarantineReason == "unlinked_instance"
                && result[1].AccountHash == a && result[2].AccountHash == a
                && result[3].QuarantineReason == "unlinked_instance" && result[4].AccountHash == b
                && result[5].QuarantineReason == "phase_conflict" && result[6].QuarantineReason == "account_conflict",
                "Switch, +/-180 s reset clustering, ambiguous instance or unlinked gap failed.");
            Expect((await store.GetReadingsAsync(new(AccountHash:b))).Count == 1, "A quarantined observation entered an account series.");

            var schoolScope = ClaudeQuotaSignalKeys.Digest(SchoolAccount);
            var personalScope = ClaudeQuotaSignalKeys.Digest(PersonalAccount);
            static ClaudeAccountModelUsage Row(string key) =>
                new(key, "test", false, new ClaudeUsageTotals(0, 0, 0, 0, 0, 0, 0, 0), []);
            var replay = new ClaudeQuotaSignalStatus("catching_up", at.AddMinutes(11), at, null,
                [], [], [], new Dictionary<string, long>(), []);
            var projected = ClaudeQuotaSignalStore.AttachNativePools(
                [Row(schoolScope), Row(personalScope), Row(schoolScope[..16]), Row(a + new string('0', 54))],
                at.AddMinutes(11), store, replay);
            Expect(projected.Summary is { ReplayPending: true, QuarantinedObservations: 4 }
                && projected.Accounts[0].Quota!.Pools.Single() is { Percent: 100, Source: "t3_provider_log" } first
                && first.ObservedAt == at.AddMinutes(2)
                && projected.Accounts[1].Quota!.Pools.Single().ObservedAt == at.AddMinutes(4)
                && projected.Accounts.Skip(2).All(row => row.Quota is { Status: "unlinked", Pools.Count: 0 }),
                "An event was attached by the current login, a common prefix, or through a gap in event-time ownership.");
            Expect(result[2].UsedPercent == 101 && store.CapturePools().Accounts.Single(g => g.Matches(schoolScope)).Pools.Single().Percent == 101,
                "Projecting a full pool changed the original over-limit reading.");

            // Same prefix, different namespace: not a conflict. Same namespace and
            // different suffixes: both the earlier and later matches are isolated.
            ids.Register(ClaudeIdentityKind.Organization, a + new string('a', 54));
            Expect(ids.Issue(ClaudeIdentityKind.Account, a) is null, "Two namespaces collided.");
            ids.Register(ClaudeIdentityKind.Account, a + new string('0', 54));
            await store.ResolveAsync(ids, links, [], [], at.AddMinutes(12), default);
            var collision = ClaudeQuotaSignalStore.AttachNativePools([Row(schoolScope), Row(personalScope)],
                at.AddMinutes(12), store, replay);
            Expect(collision.Accounts[0].Quota is { Status: "unlinked", Pools.Count: 0 }
                && collision.Accounts[1].Quota!.Pools.Single().ObservedAt == at.AddMinutes(4),
                "A quarantined identity survived in the published overview after re-resolution.");
            result = await store.GetReadingsAsync(new());
            Expect(result.Count == rows.Length && result[1].QuarantineReason == "key_collision"
                   && result[2].AccountHash == null && result[4].AccountHash == b
                   && (await store.GetReadingsAsync(new(AccountHash:a))).Count == 0,
                "A full-hash collision expanded or merged rows.");
            ids.Register(ClaudeIdentityKind.Session, ids.Session(SessionB) + new string('f', 54));
            await store.ResolveAsync(ids, links, [], [], at.AddMinutes(13), default);
            Expect((await store.GetReadingsAsync(new(AccountHash:b))).Count == 0, "A session collision was attributed.");

            await using var db = new SqliteConnection($"Data Source={store.DatabasePath};Mode=ReadOnly");
            await db.OpenAsync();
            async Task<long> Count(string sql)
            {
                using var command = db.CreateCommand();
                command.CommandText = sql;
                return Convert.ToInt64(await command.ExecuteScalarAsync());
            }
            Expect(await Count("SELECT COUNT(*) FROM claude_instance_account_links WHERE action='close';") == 1
                && await Count("SELECT COUNT(*) FROM claude_observation_quarantine WHERE reason='key_collision';") == 4
                && await Count("SELECT COUNT(*) FROM cc_quota_observations WHERE account_hash IS NOT NULL;") == 0
                && await Count("SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND name IN ('claude_links_update','claude_links_delete','claude_quarantine_update','claude_quarantine_delete');") == 4,
                "Close/quarantine evidence missing, duplicated, or not append-only.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    public static async Task NativeEvidenceLinksRefusalsAndSeparatesSideCallsAsync()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var fixture = Fixture.Create(root);
            var store = new ClaudeQuotaSignalStore(Path.Combine(root, "data", "claude-code.db"));
            var collector = new ClaudeQuotaSignalCollector(store, fixture.Options);
            await collector.RunOnceAsync();
            var before = await store.GetTotalsAsync();
            var account = ClaudeQuotaSignalKeys.Digest(PersonalAccount)[..16];
            var org = ClaudeQuotaSignalKeys.Digest(PersonalOrg)[..16];
            await using var connection = new SqliteConnection($"Data Source={store.DatabasePath}");
            await connection.OpenAsync();
            using var setup = connection.CreateCommand();
            setup.CommandText = """
                INSERT INTO cc_instance_roots
                    (root_path, instance_ids, mapped_account, identity_organization, mapped_since,
                     mapping_state, first_seen_at, last_seen_at)
                VALUES ('personal','claude-personal-1',$account,$org,'2026-12-08T18:00:00.000Z',
                    'sole-principal','2026-12-08T18:00:00.000Z','2026-12-08T19:20:00.000Z');
                INSERT INTO cc_owner_segments
                    (path, seq, root_path, session_id, owner_account, owner_organization, starts_at, recorded_at)
                VALUES ('personal/session.jsonl',1,'personal',$session,$account,$org,
                    '2026-12-08T19:10:00.000Z','2026-12-08T19:10:00.000Z');
                INSERT INTO cc_side_calls (call_key, root_kind, session_key, observed_at, model) VALUES
                    ('before-owner','t3:claude-personal-1',$short,'2026-12-08T19:09:59.000Z','Fable'),
                    ('verified','t3:claude-personal-1',$short,'2026-12-08T19:10:01.000Z','Fable'),
                    ('copy','t3:claude-school',$short,'2026-12-08T19:10:02.000Z','Fable');
                INSERT INTO cc_limit_events(event_key,session_id,observed_at,kind,message)
                    VALUES ('native',$session,'2026-12-08T19:20:00.000Z','weekly','You''ve hit your Fable limit');
                INSERT INTO cc_limit_event_supplements VALUES ('native','limit_type','seven_day_overage_included'),
                    ('native','resets_at','2026-12-16T17:00:00.000Z');
                """;
            setup.Parameters.AddWithValue("$account", account);
            setup.Parameters.AddWithValue("$org", org);
            setup.Parameters.AddWithValue("$session", SessionB);
            setup.Parameters.AddWithValue("$short", ClaudeQuotaSignalKeys.Hash(SessionB)!);
            await setup.ExecuteNonQueryAsync();
            await new ClaudeQuotaSignalCollector(store, fixture.Options).RunOnceAsync();
            var current = await store.GetTotalsAsync();
            Expect(current.Sum(t => t.Observations) == before.Sum(t => t.Observations) + 1
                && current.All(t => t.Source != ClaudeQuotaSources.SideCall), "Side calls leaked into quota facts.");
            Expect(store.Resolutions["verified"].Account == account[..10]
                && store.Resolutions["copy"].Reason == "copy_without_original"
                && store.Resolutions["before-owner"].Account == null, "Copy or pre-owner call acquired this login.");
            var refusals = await store.GetReadingsAsync(new ClaudeQuotaSignalQuery(Source: ClaudeQuotaSources.TranscriptLimitEvent));
            Expect(refusals.Any(r => r.AccountBasis == ClaudeQuotaAccountBases.OwnerSegment
                && r.WindowKey == "seven_day_overage_included" && r.ScopeModel == "Fable"
                && r.LimitScope == ClaudeQuotaScopes.WeeklyScoped && r.ResetsAt != null),
                "Original weekly type, late reset, model or dated owner evidence was lost.");
            using var count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM cc_messages;";
            Expect(Convert.ToInt64(await count.ExecuteScalarAsync()) == 0, "Side calls entered the exact usage ledger.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Read-only probe of this machine's real sources into a throw-away
    /// database (run with --claude-quota-live-probe [seed.csv]); prints counts only.
    /// </summary>
    public static async Task ProbeLiveAsync(string? seedCsv, string? evidenceCopy = null)
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var seedDirectory = Path.Combine(root, "seed");
            Directory.CreateDirectory(seedDirectory);
            if (seedCsv is not null)
            {
                foreach (var csv in Directory.Exists(seedCsv) ? Directory.GetFiles(seedCsv, "*.csv") : [seedCsv])
                    File.Copy(csv, Path.Combine(seedDirectory, Path.GetFileName(csv)));
            }

            var path = Path.Combine(root, "claude-code.db");
            if (evidenceCopy != null)
            {
                // Only the disposable database receives signals; the caller's
                // independent copy, including its WAL, is read-only.
                using var source = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = evidenceCopy, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                using var target = new SqliteConnection($"Data Source={path};Pooling=False");
                source.Open();
                target.Open();
                source.BackupDatabase(target);
            }
            var store = new ClaudeQuotaSignalStore(path);
            await store.InitializeAsync();
            var collector = new ClaudeQuotaSignalCollector(store, ClaudeQuotaSignalOptions.ForCurrentUser(seedDirectory));
            var passes = 0;
            while (!await collector.RunOnceAsync() && passes < 20)
            {
                passes++;
            }

            await collector.RunOnceAsync();
            var status = collector.GetStatus();
            Console.WriteLine($"passes={passes + 2} state={status.State}");
            foreach (var log in status.Logs)
            {
                Console.WriteLine($"logs files={log.Files} bytesRead={log.BytesRead} caughtUp={log.CaughtUp}");
            }

            foreach (var config in status.Configs)
            {
                Console.WriteLine($"config {config.Label} instances=[{string.Join(',', config.Instances)}] account={config.AccountHash?[..10]} org={config.OrgHash?[..10]} plan={config.PlanType} tier={config.RateLimitTier} cached={config.CachedUsageAccountHash?[..10]} accountsInBackups={config.AccountsSeenInBackups}");
            }

            foreach (var seed in status.Seeds)
            {
                Console.WriteLine($"seed {seed.File} rows={seed.RowsParsed} new={seed.NewObservations}");
            }

            foreach (var total in await store.GetTotalsAsync())
            {
                Console.WriteLine($"total {total.Source} observations={total.Observations} first={total.FirstAt:O} last={total.LastAt:O}");
            }

            foreach (var count in await store.GetCountsAsync())
            {
                Console.WriteLine($"count {count.Source} account={count.AccountHash?[..10] ?? "none"} scope={count.LimitScope} readings={count.Readings} first={count.FirstAt:O} last={count.LastAt:O}");
            }

            var all = await store.GetReadingsAsync(new ClaudeQuotaSignalQuery(Limit: 200_000));
            foreach (var group in ClaudeQuotaSignalReader.Classify(all)
                         .GroupBy(v => (v.Reading.Source, v.SeriesCheck, v.Quarantined)))
            {
                Console.WriteLine($"check {group.Key.Source} {group.Key.SeriesCheck} quarantined={group.Key.Quarantined} readings={group.Count()}");
            }

            foreach (var summary in store.Summary)
                Console.WriteLine("evidence " + JsonSerializer.Serialize(summary));
            foreach (var group in all.GroupBy(r => (r.Source, r.AccountHash, r.QuarantineReason, r.AccountBasis)))
                Console.WriteLine($"assignment {group.Key.Source} account={group.Key.AccountHash ?? "none"} " +
                    $"quarantine={group.Key.QuarantineReason ?? "none"} basis={group.Key.AccountBasis} rows={group.Count()}");
            var byKey = all.GroupBy(r => r.ReadingKey).Count(g => g.Count() > 1);
            var leaked = all.Count(r => r.AccountHash != null && r.QuarantineReason != null);
            Console.WriteLine($"duplicate_readings={byKey} quarantined_in_account={leaked} home_quarantined={all.Count(r => r.Instance == "home" && r.QuarantineReason != null)}");
            Expect(byKey == 0 && leaked == 0, "Duplicate or quarantined reading joined an account.");
            foreach (var issue in status.Issues)
            {
                Console.WriteLine("issue " + issue);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class Fixture
    {
        public required ClaudeQuotaSignalOptions Options { get; init; }
        public required string LogDirectory { get; init; }
        public required string PersonalConfig { get; init; }

        public static Fixture Create(string root)
        {
            var t3 = Path.Combine(root, "t3");
            var logs = Path.Combine(t3, "userdata", "logs", "provider");
            Directory.CreateDirectory(logs);
            var schoolConfig = Path.Combine(root, "school-config");
            var personalConfig = Path.Combine(root, "personal-config");
            var home = Path.Combine(root, "home");
            Directory.CreateDirectory(Path.Combine(schoolConfig, "backups"));
            Directory.CreateDirectory(Path.Combine(personalConfig, "backups"));
            Directory.CreateDirectory(Path.Combine(home, ".claude", "backups"));
            File.WriteAllText(Path.Combine(t3, "userdata", "settings.json"), JsonSerializer.Serialize(new
            {
                providerInstances = new Dictionary<string, object>
                {
                    ["claude-school"] = new { driver = "claudeAgent", config = new { homePath = schoolConfig } },
                    ["claude-personal-1"] = new { driver = "claudeAgent", config = new { homePath = personalConfig } },
                    ["codex"] = new { driver = "codex", config = new { } }
                }
            }));

            var t0 = new DateTimeOffset(2026, 12, 8, 21, 4, 8, TimeSpan.Zero);
            const long schoolReset = 1796781600; // 2026-12-09T02:00:00Z
            const long personalReset = 1797440400; // 2026-12-16T17:00:00Z
            // Rotated file: two events, one of them repeated in the live file.
            File.WriteAllLines(Path.Combine(logs, "events.thread-1.log.1"),
            [
                LogLine(t0, "claude-school", "e-1", SessionA, "five_hour", "0.07", schoolReset, "allowed"),
                "[2026-12-08T21:05:00.000Z] NTIVE: " + new string('x', 200_000),
                LogLine(t0.AddMinutes(1), "claude-school", "e-2", SessionA, "five_hour", "0.08", schoolReset, "allowed")
            ]);
            File.WriteAllText(Path.Combine(logs, "events.thread-1.log"),
                LogLine(t0.AddMinutes(1), "claude-school", "e-2", SessionA, "five_hour", "0.08", schoolReset, "allowed") + "\n"
                + LogLine(t0.AddMinutes(2), "claude-personal-1", "e-3", SessionB, "seven_day", "0.19", personalReset, "allowed") + "\n"
                + BareEventLine(t0.AddMinutes(3), "claude-personal-1", "e-4", SessionB, "seven_day_overage_included", personalReset, "rejected") + "\n"
                + LogLine(t0.AddMinutes(4), "claude-gone", "e-5", SessionA, "five_hour", "0.09", schoolReset, "allowed")[..120]);
            File.WriteAllLines(Path.Combine(logs, "events._global.log"),
            [
                LogLine(t0.AddMinutes(5), "claude-gone", "e-6", SessionA, "five_hour", "0.10", schoolReset, "allowed")
            ]);

            // Seed: one event the logs still hold, one they lost.
            var seed = Path.Combine(root, "seed");
            Directory.CreateDirectory(seed);
            File.WriteAllText(Path.Combine(seed, "t3_rate_limit_events.csv"),
                "﻿at_utc,instance,session_id,status,type,top_util,resets_at,surpassed,overage_status,windows,util_five_hour,resets_five_hour,util_seven_day,resets_seven_day,other_windows,event_uuid,file\n"
                + $"2026-12-08T21:04:08.000Z,claude-school,{SessionA},allowed,five_hour,,{schoolReset},,rejected,five_hour,0.07,{schoolReset},,,,e-1,events.old.log\n"
                + $"2026-12-08T20:00:00.000Z,claude-school,{SessionA},allowed,five_hour,,{schoolReset},,rejected,five_hour,0.05,{schoolReset},,,,e-0,\"events.gone,log\"\n");

            // Config directories: two backups of the personal instance, one
            // unchanged; the default directory carries the school window under
            // the personal account.
            File.WriteAllText(Path.Combine(schoolConfig, ".claude.json"),
                ClaudeJson(SchoolAccount, SchoolOrg, "claude_enterprise", t0.AddMinutes(-1).ToUnixTimeMilliseconds(), fiveHourPrecise: "53.9", fiveHourInt: "54",
                    fiveHourResets: "2026-12-09T01:59:59.846758+00:00"));
            File.WriteAllText(Path.Combine(personalConfig, "backups", ".claude.json.backup.1"),
                ClaudeJson(PersonalAccount, PersonalOrg, "claude_max", t0.AddMinutes(-2).ToUnixTimeMilliseconds(), sevenDayPrecise: "18.8", sevenDayInt: "19", fiveHourNull: true, scoped: true));
            File.WriteAllText(Path.Combine(personalConfig, "backups", ".claude.json.backup.2"),
                ClaudeJson(PersonalAccount, PersonalOrg, "claude_max", 1797046160000, sevenDayPrecise: "18.8", sevenDayInt: "19", fiveHourNull: true, scoped: true));
            File.WriteAllText(Path.Combine(personalConfig, ".claude.json"),
                ClaudeJson(PersonalAccount, PersonalOrg, "claude_max", 1797046226912, sevenDayPrecise: "19.1", sevenDayInt: "20", fiveHourNull: true, scoped: true));
            File.WriteAllText(Path.Combine(home, ".claude.json"),
                ClaudeJson(PersonalAccount, PersonalOrg, "claude_max", 1796774109836, fiveHourPrecise: "53.9", fiveHourInt: "54",
                    fiveHourResets: "2026-12-09T01:59:59.846758+00:00"));

            var desktop = Path.Combine(root, "desktop", "profile-1");
            Directory.CreateDirectory(desktop);
            File.WriteAllText(Path.Combine(desktop, "plan-usage-history.json"),
                "{\"version\":1,\"samples\":["
                + $"{{\"t\":1794462210419,\"org\":\"{SchoolOrg}\",\"u\":{{\"fh\":0,\"cw\":0}}}},"
                + $"{{\"t\":1794463110419,\"org\":\"{SchoolOrg}\",\"u\":{{\"fh\":3,\"cw\":0}}}},"
                + $"{{\"t\":1797046109804,\"org\":\"{PersonalOrg}\",\"u\":{{\"sd\":20}}}}]}}");

            // Transcript notices as the Claude store keeps them.
            var data = Path.Combine(root, "data");
            Directory.CreateDirectory(data);
            var claudeStore = new ClaudeCodeStore(Path.Combine(data, "claude-code.db"));
            claudeStore.InitializeAsync().GetAwaiter().GetResult();
            using (var connection = new SqliteConnection($"Data Source={claudeStore.DatabasePath}"))
            {
                connection.Open();
                using var insert = connection.CreateCommand();
                insert.CommandText =
                    """
                    INSERT INTO cc_limit_events (event_key, session_id, observed_at, kind, resets_at, message) VALUES
                    ('n-1', $b, '2026-12-08T21:07:30.000Z', 'seven_day_overage_included', '2026-12-16T17:00:00.000Z', 'You''ve hit your Fable limit · resets Dec 16'),
                    ('n-2', $a, '2026-11-01T10:00:00.000Z', 'five_hour', '2026-11-01T12:00:00.000Z', 'You''ve hit your session limit');
                    """;
                insert.Parameters.AddWithValue("$a", SessionA);
                insert.Parameters.AddWithValue("$b", SessionB);
                insert.ExecuteNonQuery();
            }

            return new Fixture
            {
                LogDirectory = logs,
                PersonalConfig = personalConfig,
                Options = new ClaudeQuotaSignalOptions
                {
                    T3Homes = [t3],
                    DefaultConfigDirectory = Path.Combine(home, ".claude"),
                    DefaultClaudeJsonPath = Path.Combine(home, ".claude.json"),
                    DesktopDataRoot = Path.Combine(root, "desktop"),
                    SeedDirectory = seed,
                    LogByteBudgetPerPass = 64L * 1024 * 1024
                }
            };
        }

        /// <summary>T3 rotates the live file and starts a new one; the partial line completes in the rotated copy.</summary>
        public void RotateAndAppend()
        {
            var live = Path.Combine(LogDirectory, "events.thread-1.log");
            var text = File.ReadAllText(live);
            var cut = text.LastIndexOf('\n') + 1;
            var completed = text[..cut]
                            + LogLine(new DateTimeOffset(2026, 12, 8, 21, 8, 8, TimeSpan.Zero), "claude-gone", "e-5", SessionA, "five_hour", "0.09", 1796781600, "allowed")
                            + "\n";
            File.Delete(Path.Combine(LogDirectory, "events.thread-1.log.1"));
            File.WriteAllText(Path.Combine(LogDirectory, "events.thread-1.log.1"), completed);
            File.Delete(live);
            File.WriteAllText(live,
                LogLine(new DateTimeOffset(2026, 12, 8, 21, 20, 0, TimeSpan.Zero), "claude-school", "e-7", SessionA, "five_hour", "0.12", 1796781600, "allowed") + "\n");
        }

        public void ChangeConfig() =>
            File.WriteAllText(Path.Combine(PersonalConfig, ".claude.json"),
                ClaudeJson(PersonalAccount, PersonalOrg, "claude_max", 1797047500000, sevenDayPrecise: "21.2", sevenDayInt: "22", fiveHourNull: true, scoped: true));
    }

    private static string LogLine(DateTimeOffset at, string instance, string uuid, string session, string window,
        string utilization, long resets, string status)
    {
        var written = at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        return $"[{written}] NTIVE: {{\"provider\":\"claudeAgent\",\"protocol\":\"claude-agent-sdk.query\",\"kind\":\"protocol\","
               + $"\"providerSessionId\":\"provider-session:provider-instance:{instance}:thread:t%3Ax:{session}\","
               + "\"event\":{\"direction\":\"incoming\",\"stage\":\"decoded\",\"payload\":{\"type\":\"rate_limit_event\","
               + $"\"rate_limit_info\":{{\"status\":\"{status}\",\"resetsAt\":{resets},\"rateLimitType\":\"{window}\","
               + "\"overageStatus\":\"rejected\",\"overageDisabledReason\":\"org_level_disabled\",\"isUsingOverage\":false,"
               + $"\"unifiedWindows\":{{\"{window}\":{{\"utilization\":{utilization},\"resetsAt\":{resets},\"status\":\"{status}\"}}}}}},"
               + $"\"uuid\":\"{uuid}\",\"session_id\":\"{session}\",\"written_at\":\"{written}\"}}}}}}";
    }

    private static string BareEventLine(DateTimeOffset at, string instance, string uuid, string session, string window,
        long resets, string status)
    {
        var written = at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        return $"[{written}] NTIVE: {{\"provider\":\"claudeAgent\",\"kind\":\"protocol\","
               + $"\"providerSessionId\":\"provider-session:provider-instance:{instance}:thread:t%3Ax:{session}\","
               + "\"event\":{\"direction\":\"incoming\",\"payload\":{\"type\":\"rate_limit_event\","
               + $"\"rate_limit_info\":{{\"status\":\"{status}\",\"resetsAt\":{resets},\"rateLimitType\":\"{window}\"}},"
               + $"\"uuid\":\"{uuid}\",\"session_id\":\"{session}\",\"written_at\":\"{written}\"}}}}}}";
    }

    private static string ClaudeJson(string account, string org, string plan, long fetchedAtMs,
        string? sevenDayPrecise = null, string? sevenDayInt = null, bool fiveHourNull = false, bool scoped = false,
        string? fiveHourPrecise = null, string? fiveHourInt = null, string? fiveHourResets = null)
    {
        var limits = new List<string>();
        if (fiveHourPrecise is not null)
        {
            limits.Add($"{{\"kind\":\"session\",\"group\":\"session\",\"percent\":{fiveHourInt},\"severity\":\"normal\",\"resets_at\":\"{fiveHourResets}\",\"scope\":null,\"is_active\":true,\"percent_precise\":{fiveHourPrecise}}}");
        }

        limits.Add($"{{\"kind\":\"weekly_all\",\"group\":\"weekly\",\"percent\":{sevenDayInt ?? "0"},\"severity\":\"normal\",\"resets_at\":\"2026-12-16T17:00:00.231753+00:00\",\"scope\":null,\"is_active\":{(sevenDayPrecise is null ? "false" : "true")},\"percent_precise\":{sevenDayPrecise ?? "0"}}}");
        if (scoped)
        {
            limits.Add("{\"kind\":\"weekly_scoped\",\"group\":\"weekly\",\"percent\":0,\"severity\":\"normal\",\"resets_at\":\"2026-12-16T17:00:00.231919+00:00\",\"scope\":{\"model\":{\"id\":null,\"display_name\":\"Fable\"},\"surface\":null},\"is_active\":false,\"percent_precise\":0}");
        }

        var fiveHour = fiveHourNull || fiveHourPrecise is null
            ? "null"
            : $"{{\"utilization\":{fiveHourInt},\"utilization_precise\":{fiveHourPrecise},\"resets_at\":\"{fiveHourResets}\"}}";
        return "{\"numStartups\":4,\"theme\":\"dark\",\"oauthAccount\":{"
               + $"\"accountUuid\":\"{account}\",\"emailAddress\":\"person@example.invalid\",\"organizationUuid\":\"{org}\","
               + "\"displayName\":\"Synthetic Person\",\"fullName\":\"Synthetic Person\",\"organizationName\":\"Synthetic Org\","
               + $"\"organizationType\":\"{plan}\",\"organizationRateLimitTier\":\"default_claude_max_20x\",\"billingType\":\"stripe_subscription\","
               + "\"subscriptionCreatedAt\":\"2026-04-18T02:36:58.754709Z\",\"hasExtraUsageEnabled\":false,\"profileFetchedAt\":1797046000000},"
               + "\"cachedUsageUtilization\":{"
               + $"\"fetchedAtMs\":{fetchedAtMs},\"accountUuid\":\"{account}\",\"utilization\":{{"
               + $"\"five_hour\":{fiveHour},"
               + $"\"seven_day\":{{\"utilization\":{sevenDayInt ?? "0"},\"utilization_precise\":{sevenDayPrecise ?? "0"},\"resets_at\":\"2026-12-16T17:00:00.231753+00:00\"}},"
               + "\"seven_day_oauth_apps\":null,\"seven_day_opus\":null,"
               + "\"extra_usage\":{\"is_enabled\":false,\"utilization\":null},"
               + $"\"limits\":[{string.Join(',', limits)}],"
               + "\"spend\":{\"used\":{\"amount_minor\":0,\"currency\":\"USD\",\"exponent\":2},\"percent\":0,\"enabled\":false,\"disclaimer\":\"text\"},"
               + "\"seven_day_breakdown\":{\"as_of\":\"2026-12-12T03:28:21.257828+00:00\",\"window_started_at\":\"2026-12-09T17:00:00.231753+00:00\",\"rows\":[{\"key\":\"claude_code\",\"display_name\":\"Claude Code\",\"percent\":100,\"percent_of_limit\":20},{\"key\":\"chat\",\"display_name\":\"Chat\",\"percent\":0,\"percent_of_limit\":0}]},"
               + (scoped ? "\"weekly_scoped_shares\":[{\"limit_index\":1,\"used_percent_of_weekly\":0,\"allowance_percent_of_weekly\":50}]" : "\"weekly_scoped_shares\":null")
               + "}}}";
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "tokenscope-claude-quota-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
