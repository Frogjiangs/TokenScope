using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Domain;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Monitoring;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;
using ZstdSharp;

/// <summary>
/// WS-A: codex_rate_limit_observations contract v0.3 (two-layer identity,
/// append-only account links) and the rollout scan that fills it.
/// </summary>
internal static class RateLimitObservationSpecs
{
    private const string ThreadA = "0199aaaa-0000-7000-8000-00000000000a";
    private const string ThreadB = "0199bbbb-0000-7000-8000-00000000000b";
    private const string ThreadFork = "0199cccc-0000-7000-8000-00000000000c";
    private const string PageOne = "0199dddd-0000-7000-8000-000000000001";
    private const string PageTwo = "0199dddd-0000-7000-8000-000000000002";
    // Synthetic fixture accounts (drift_scan S04 fixture convention: 00000000- prefix).
    private const string AccountOne = "00000000-0000-4000-8000-000000000001";
    private const string AccountTwo = "00000000-0000-4000-8000-000000000002";
    private const string CreatorOne = """{"creator_account_id":"00000000-0000-4000-8000-000000000001"}""";
    private const string CreatorTwo = """{"creator_account_id":"00000000-0000-4000-8000-000000000002"}""";

    public static async Task RunAllAsync()
    {
        BalanceTextToE10IsExactWithoutFloatingPoint();
        NullAndAbsentRateLimitsCreateNoRow();
        UnknownKeysAreKeptInExtraJson();
        SourceKeyIgnoresFieldOrderAndWhitespace();
        AppServerReadingKeepsEveryLimitAndHashesAccount();
        await ScanDeduplicatesCopiesAndKeepsDistinctEventsAsync();
        await ReceiptsReachTheScannerBeforeFullStartupAsync();
        await SupplementalReceiptsReachTheScannerAsync();
        await RestartReportsVerifiedTailDuringMaintenanceAsync(mainAlreadyCommitted: false);
        await RestartReportsVerifiedTailDuringMaintenanceAsync(mainAlreadyCommitted: true);
        await LiveReceiptsDoNotQueueBehindTheSweepAsync();
        await SmallUnannouncedAppendWhileQueuedAsync();
        await CoalescedReceiptsRetainOverflowAsync();
        await ColdFileTieringDisabledAlwaysFullPassAsync();
        await ColdFileTieringHotRoundsWithinThirtySecondsAsync();
        await ColdFileTieringHotPassMatchesFullPassAsync();
        await ColdFileTieringReadInFullPassStaysHotAsync();
        await ColdFileTieringDefersColdAppendAsync();
        await ColdFileTieringNamedColdAppendAsync();
        await ColdFileTieringNamedNewFileAsync();
        await ColdFileTieringArchivedMoveHotRoundAsync();
        await ColdFileTieringIncompleteTailStaysHotAsync();
        await ColdFileTieringFailureForcesFullPassAsync();
        await CompactStorageRoundTripsThePublicProjectionAsync();
        await StatusPreservesScopeGroupsAcrossAppendsAsync();
        await LiveQuotaIdentitiesAsync();
    }

    private static void BalanceTextToE10IsExactWithoutFloatingPoint()
    {
        (string Text, long? E10)[] cases =
        [
            ("27233.7413390000", 272_337_413_390_000L),
            ("0", 0L),
            ("4.2414", 42_414_000_000L),
            ("-1.5", -15_000_000_000L),
            ("1.12345678900", 11_234_567_890L),          // 11 decimals, extra digit is zero
            ("922337203.6854775807", long.MaxValue),     // not representable as double
            ("922337203.6854775808", null),              // overflow
            ("0.00000000015", null),                     // finer than 1e-10
            ("1e3", null),
            (" 1.0", null),
            ("1.", null),
            (".5", null)
        ];
        foreach (var (text, expected) in cases)
        {
            var parsed = CodexRateLimitObservationExtractor.TryParseBalanceE10(text, out var value);
            Expect(parsed == expected.HasValue && (!parsed || value == expected!.Value),
                $"Balance '{text}' parsed as {(parsed ? value : "rejected")} instead of {expected?.ToString() ?? "rejected"}.");
        }

        // Through double the same text would round to 9223372036854775808 (2^63): e10 must not use double.
        Expect((decimal)double.Parse("922337203.6854775807", System.Globalization.CultureInfo.InvariantCulture) * 10_000_000_000m != long.MaxValue,
            "Fixture sanity: the long.MaxValue case is not representable through double.");
        var line = TokenLine(ThreadA, 1, "2026-11-29T18:30:58.123Z", "\"27233.7413390000\"");
        var result = CodexRateLimitObservationExtractor.ExtractFromRolloutLine(Context(ThreadA), line, 2, 100, DateTimeOffset.UtcNow);
        Expect(result.Observation is { CreditsBalanceText: "27233.7413390000", CreditsBalanceE10: 272_337_413_390_000L },
            "The rollout balance text or its exact e10 value was not preserved.");
    }

    private static void NullAndAbsentRateLimitsCreateNoRow()
    {
        var nullLine = "{\"timestamp\":\"2026-12-01T00:00:00.000Z\",\"type\":\"event_msg\",\"ordinal\":4,\"payload\":{\"type\":\"token_count\",\"info\":null,\"rate_limits\":null}}";
        var absentLine = "{\"timestamp\":\"2026-12-01T00:00:00.000Z\",\"type\":\"event_msg\",\"ordinal\":5,\"payload\":{\"type\":\"token_count\",\"info\":null}}";
        var nullResult = CodexRateLimitObservationExtractor.ExtractFromRolloutLine(Context(ThreadA), nullLine, 1, 0, DateTimeOffset.UtcNow);
        var absentResult = CodexRateLimitObservationExtractor.ExtractFromRolloutLine(Context(ThreadA), absentLine, 1, 0, DateTimeOffset.UtcNow);
        Expect(nullResult.Kind == CodexRateLimitLineKind.RateLimitsNull && nullResult.Observation is null,
            "rate_limits = null must not create an observation.");
        Expect(absentResult.Kind == CodexRateLimitLineKind.RateLimitsAbsent && absentResult.Observation is null,
            "An absent rate_limits must not create an observation.");
    }

    private static void UnknownKeysAreKeptInExtraJson()
    {
        var line = "{\"timestamp\":\"2026-12-01T00:00:00.000Z\",\"type\":\"event_msg\",\"ordinal\":7,\"payload\":{\"type\":\"token_count\",\"info\":null,"
                   + "\"rate_limits\":{\"limit_id\":\"codex\",\"limit_name\":null,\"plan_type\":\"pro\","
                   + "\"primary\":{\"used_percent\":93,\"window_minutes\":10080,\"resets_at\":1797000000,\"burst\":2},"
                   + "\"secondary\":null,\"credits\":{\"has_credits\":true,\"unlimited\":false,\"balance\":\"10.5\",\"currency\":\"credit\"},"
                   + "\"individual_limit\":null,\"rate_limit_reached_type\":null,\"spend_control_reached\":null,"
                   + "\"new_quota_hint\":{\"z\":1,\"a\":[1,2]}}}}";
        var observation = CodexRateLimitObservationExtractor.ExtractFromRolloutLine(Context(ThreadA), line, 1, 0, DateTimeOffset.UtcNow).Observation!;
        using var extra = JsonDocument.Parse(observation.ExtraJson!);
        Expect(extra.RootElement.GetProperty("new_quota_hint").GetProperty("a").GetArrayLength() == 2
               && extra.RootElement.GetProperty("primary.burst").GetInt32() == 2
               && extra.RootElement.GetProperty("credits.currency").GetString() == "credit"
               && extra.RootElement.EnumerateObject().Count() == 3,
            "Unknown top-level and nested keys must be kept verbatim in extra_json.");
        Expect(observation is { PrimaryUsedPercent: 93, PrimaryWindowMinutes: 10080, CreditsBalanceE10: 105_000_000_000L, LimitId: "codex" },
            "Known fields were not mapped next to the unknown keys.");
    }

    private static void SourceKeyIgnoresFieldOrderAndWhitespace()
    {
        var compact = TokenLine(ThreadA, 3, "2026-12-01T01:02:03.004Z", "\"5.0000000000\"");
        using var document = JsonDocument.Parse(compact);
        // Same event re-serialized: reversed key order everywhere and extra whitespace.
        var reordered = Reorder(document.RootElement);
        var first = CodexRateLimitObservationExtractor.ExtractFromRolloutLine(Context(ThreadA), compact, 4, 10, DateTimeOffset.UtcNow).Observation!;
        var second = CodexRateLimitObservationExtractor.ExtractFromRolloutLine(Context(ThreadA), reordered, 4, 10, DateTimeOffset.UtcNow).Observation!;
        Expect(first.SourceEventKey == second.SourceEventKey && first.EquivalenceKey == second.EquivalenceKey,
            "Field order or whitespace changes must not split one event into two source keys.");
        var otherThread = CodexRateLimitObservationExtractor.ExtractFromRolloutLine(Context(ThreadB), compact, 4, 10, DateTimeOffset.UtcNow).Observation!;
        Expect(otherThread.SourceEventKey != first.SourceEventKey && otherThread.EquivalenceKey == first.EquivalenceKey,
            "Identical readings in the same millisecond on another thread must stay separate source events.");
        var otherPage = CodexRateLimitObservationExtractor.ExtractFromRolloutLine(Context(ThreadA, PageTwo), compact, 4, 10, DateTimeOffset.UtcNow).Observation!;
        Expect(otherPage.SourceEventKey != first.SourceEventKey, "Ordinals are per page: another page is another event.");
    }

    private static void AppServerReadingKeepsEveryLimitAndHashesAccount()
    {
        var snapshot = "{\"limitId\":\"codex\",\"limitName\":null,\"planType\":\"pro\",\"primary\":{\"usedPercent\":93,\"windowDurationMins\":10080,\"resetsAt\":1797000000},"
                       + "\"secondary\":null,\"credits\":{\"hasCredits\":true,\"unlimited\":false,\"balance\":\"27233.7413390000\"},\"normalModelSlug\":\"gpt-x\"}";
        var premium = "{\"limitId\":\"premium\",\"limitName\":null,\"planType\":\"pro\",\"primary\":{\"usedPercent\":4,\"windowDurationMins\":10080,\"resetsAt\":1797000000},"
                      + "\"secondary\":null,\"credits\":null}";
        var json = "{\"accountId\":\"" + AccountOne + "\",\"rateLimits\":" + snapshot
                   + ",\"rateLimitsByLimitId\":{\"codex\":" + snapshot + ",\"premium\":" + premium + "},\"ordinaryUsageAllowed\":true}";
        var fetchedAt = new DateTimeOffset(2026, 12, 11, 21, 2, 3, 456, TimeSpan.Zero);
        var reading = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(json, fetchedAt, fetchedAt.AddSeconds(1));
        Expect(reading.Observations.Count == 2
               && reading.Observations.Select(static o => o.CollectionItem).SequenceEqual(new[] { "rateLimitsByLimitId.codex", "rateLimitsByLimitId.premium" }),
            "Every by-limit-id snapshot must be observed once; the verbatim single-bucket copy is not stored twice.");
        var differentDefault = json.Replace("\"rateLimits\":" + snapshot, "\"rateLimits\":" + snapshot.Replace("\"usedPercent\":93", "\"usedPercent\":94"), StringComparison.Ordinal);
        var withDefault = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(differentDefault, fetchedAt, fetchedAt);
        Expect(withDefault.Observations.Count == 3 && withDefault.Observations.Any(static o => o.CollectionItem == "rateLimits" && o.PrimaryUsedPercent == 94),
            "A single-bucket view that differs from every by-id snapshot must be kept as its own item.");
        var codexItems = reading.Observations.Where(static o => o.LimitId == "codex").ToArray();
        Expect(codexItems.All(static o => o.CreditsBalanceE10 == 272_337_413_390_000L && o.ExtraJson!.Contains("normalModelSlug", StringComparison.Ordinal)),
            "App-server credits or unmapped keys were lost.");
        var expectedHash = CodexRateLimitObservationExtractor.AccountScopeHash(AccountOne);
        Expect(reading.AccountLinks.Count == 2
               && reading.AccountLinks.All(link => link.AccountScopeHash == expectedHash && link.AccountScopeHash.Length == 10)
               && !JsonSerializer.Serialize(reading).Contains(AccountOne, StringComparison.OrdinalIgnoreCase),
            "The app-server account id must be linked only as a 10-hex truncated hash.");
        Expect(expectedHash == Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(AccountOne))).ToLowerInvariant()[..10],
            "The account hash must follow the Claude contract: sha256(lower(uuid))[:10].");
    }

    private static async Task ScanDeduplicatesCopiesAndKeepsDistinctEventsAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tokenscope-rate-limit-observations", Guid.NewGuid().ToString("N"));
        var sessions = Path.Combine(directory, "sessions", "2026", "12", "01");
        var archive = Path.Combine(directory, "archived_sessions");
        Directory.CreateDirectory(sessions);
        Directory.CreateDirectory(archive);
        try
        {
            // Thread A: 3 readings, one null, one more reading in the same ms as thread B with identical values.
            var a = new StringBuilder()
                .Append(MetaLine(ThreadA, CreatorOne)).Append('\n')
                .Append(TokenLine(ThreadA, 1, "2026-12-01T00:00:01.000Z", "\"100.0000000000\"")).Append('\n')
                .Append(TokenLine(ThreadA, 2, "2026-12-01T00:00:02.000Z", "\"99.5000000000\"")).Append('\n')
                .Append("{\"timestamp\":\"2026-12-01T00:00:03.000Z\",\"type\":\"event_msg\",\"ordinal\":3,\"payload\":{\"type\":\"token_count\",\"info\":null,\"rate_limits\":null}}\n")
                .Append(TokenLine(ThreadA, 4, "2026-12-01T00:00:04.000Z", "\"99.0000000000\"")).Append('\n')
                .ToString();
            var aName = $"rollout-2026-12-01T00-00-00-{ThreadA}.jsonl";
            var aPath = Path.Combine(sessions, aName);
            await File.WriteAllTextAsync(aPath, a);
            // Archived compressed copy of the same rollout (moved and compressed by Codex): no new rows.
            await File.WriteAllBytesAsync(Path.Combine(archive, aName + ".zst"), Compress(a));
            // Thread B, another account: same millisecond, identical values as A ordinal 4.
            var b = MetaLine(ThreadB, CreatorTwo) + "\n" + TokenLine(ThreadB, 4, "2026-12-01T00:00:04.000Z", "\"99.0000000000\"") + "\n";
            await File.WriteAllTextAsync(Path.Combine(sessions, $"rollout-2026-12-01T00-00-00-{ThreadB}.jsonl"), b);
            // Fork child of A copying A's first two token lines verbatim, plus one own reading.
            var fork = new StringBuilder()
                .Append(MetaLine(ThreadFork, CreatorOne, forkedFrom: ThreadA, forkedExclusive: 3)).Append('\n')
                .Append(TokenLine(ThreadA, 1, "2026-12-01T00:00:01.000Z", "\"100.0000000000\"")).Append('\n')
                .Append(TokenLine(ThreadA, 2, "2026-12-01T00:00:02.000Z", "\"99.5000000000\"")).Append('\n')
                .Append(TokenLine(ThreadFork, 3, "2026-12-01T00:00:05.000Z", "\"98.0000000000\"")).Append('\n')
                .ToString();
            await File.WriteAllTextAsync(Path.Combine(sessions, $"rollout-2026-12-01T00-00-01-{ThreadFork}.jsonl"), fork);
            // Paginated thread without creator evidence: same ordinal on two pages = two events.
            var page1 = MetaLine(ThreadB, null) + "\n" + TokenLine(ThreadB, 1, "2026-12-01T01:00:00.000Z", "\"50.0000000000\"") + "\n";
            var page2 = MetaLine(ThreadB, null) + "\n" + TokenLine(ThreadB, 1, "2026-12-01T02:00:00.000Z", "\"49.0000000000\"") + "\n";
            await File.WriteAllTextAsync(Path.Combine(sessions, $"rollout-2026-12-01T01-00-00-{ThreadB}_{PageOne}.jsonl"), page1);
            await File.WriteAllTextAsync(Path.Combine(sessions, $"rollout-2026-12-01T02-00-00-{ThreadB}_{PageTwo}.jsonl"), page2);
            // A corrupt archive (zstd magic, garbage frame) fails alone and is counted.
            var broken = Compress(TokenLine(ThreadA, 100, "2026-12-02T00:00:00.000Z", "\"1.0000000000\"") + "\n");
            for (var index = 4; index < broken.Length; index++)
            {
                broken[index] = 0xFF;
            }

            await File.WriteAllBytesAsync(Path.Combine(archive, $"rollout-2026-12-02T00-00-00-{ThreadA}_{PageTwo}.jsonl.zst"), broken);

            var database = Path.Combine(directory, "spec.db");
            var repository = new TelemetryRepository(database);
            await repository.InitializeAsync();
            var collector = new CodexRateLimitObservationCollector(repository, new CodexRateLimitObservationCollectorOptions
            {
                Roots = [Path.Combine(directory, "sessions"), archive],
                StartupDelay = TimeSpan.Zero
            });
            var first = await collector.RunPassAsync();
            // A: 3 readings; B: 1; fork: 2 copies (same source keys as A) + 1 own; pages: 2.
            Expect(await CountAsync(database, "codex_rate_limit_observations") == 7,
                $"Expected 7 observations after the first pass, found {await CountAsync(database, "codex_rate_limit_observations")}.");
            Expect(first.FilesFailed == 1 && collector.GetStatus().FilesFailed == 1,
                "The truncated archive must fail alone and be counted.");
            Expect(collector.GetStatus().InitialBackfillCompletedAt is not null,
                "The initial backfill must complete with the failed archive reported.");
            var snapshot = await DumpAsync(database);

            // Repeated ingestion: a second pass and a forced full re-read change nothing.
            var second = await collector.RunPassAsync();
            Expect(second.ObservationsInserted == 0 && await DumpAsync(database) == snapshot,
                "A repeated pass changed or added observation rows.");
            await ExecuteAsync(database, "DELETE FROM codex_rate_limit_scan_files;");
            var reread = await new CodexRateLimitObservationCollector(repository, new CodexRateLimitObservationCollectorOptions
            {
                Roots = [Path.Combine(directory, "sessions"), archive],
                StartupDelay = TimeSpan.Zero
            }).RunPassAsync();
            Expect(reread.ObservationsSeen > 0 && reread.ObservationsInserted == 0 && await DumpAsync(database) == snapshot,
                "Re-reading every rollout from byte zero changed existing observation rows.");

            // Appends are followed and resume from the committed boundary.
            await File.AppendAllTextAsync(aPath, TokenLine(ThreadA, 5, "2026-12-01T00:00:06.000Z", "\"97.0000000000\"") + "\n");
            var appended = await collector.RunPassAsync();
            Expect(appended.ObservationsInserted == 1 && await CountAsync(database, "codex_rate_limit_observations") == 8,
                "An appended reading was not followed exactly once.");

            var all = await repository.GetCodexRateLimitObservationsAsync(DateTimeOffset.MinValue.AddYears(1), DateTimeOffset.MaxValue.AddYears(-1));
            var sameMillisecond = all.Where(static o => o.ObservedAtRaw == "2026-12-01T00:00:04.000Z").ToArray();
            Expect(sameMillisecond.Length == 2
                   && sameMillisecond.Select(static o => o.EquivalenceKey).Distinct().Count() == 1
                   && sameMillisecond.Select(static o => o.AnalysisGroupKey).Distinct().Count() == 2
                   && sameMillisecond.All(static o => o.AccountState == "scoped"),
                "Two accounts' identical same-millisecond readings must stay two rows and two analysis groups.");
            var pages = all.Where(static o => o.PageId is not null).ToArray();
            Expect(pages.Length == 2 && pages.All(static o => o.AccountState == "unscoped" && o.EventOrdinal == 1)
                   && pages.Select(static o => o.AnalysisGroupKey).Distinct().Count() == 2,
                "Paginated events with the same ordinal must stay distinct and unscoped without evidence.");
            var forkOwn = all.Single(static o => o.ThreadId == ThreadFork);
            Expect(forkOwn.OriginThreadId == ThreadFork && forkOwn.EventOrdinal == 3 && forkOwn.AccountState == "scoped",
                "The fork's own reading lost its identity or account scope.");
            Expect(all.Count(static o => o.ThreadId == ThreadA) == 4,
                "Copies in the archive or the fork prefix were stored again instead of once.");

            // Account links are append-only evidence: a revocation makes the scope unscoped again.
            var aLink = CodexRateLimitObservationExtractor.CreateAccountLink(
                CodexRateLimitAccountEvidence.ScopeThreadPage, ThreadA + "|", null,
                CodexRateLimitObservationExtractor.AccountScopeHash(AccountOne),
                CodexRateLimitAccountEvidence.RolloutCreatorAccountHash, null, null, DateTimeOffset.UtcNow);
            var revoke = CodexRateLimitObservationExtractor.CreateAccountLink(
                CodexRateLimitAccountEvidence.ScopeThreadPage, ThreadA + "|", null,
                CodexRateLimitObservationExtractor.AccountScopeHash(AccountOne),
                CodexRateLimitAccountEvidence.RolloutCreatorAccountHash, null, null, DateTimeOffset.UtcNow,
                CodexRateLimitAccountEvidence.Revokes, aLink.LinkKey);
            Expect(await repository.InsertCodexRateLimitAccountLinksAsync([aLink, revoke]) == 1,
                "The creator link must already exist (same link key) and only the revocation is new.");
            var afterRevoke = await repository.GetCodexRateLimitObservationsAsync(DateTimeOffset.MinValue.AddYears(1), DateTimeOffset.MaxValue.AddYears(-1));
            Expect(afterRevoke.Where(static o => o.ThreadId == ThreadA).All(static o => o.AccountState == "unscoped"),
                "A revocation link must remove the account scope without updating any row.");

            // Privacy: raw account ids never reach the database.
            var text = await DumpAllTextAsync(database);
            Expect(!text.Contains(AccountOne, StringComparison.OrdinalIgnoreCase) && !text.Contains(AccountTwo, StringComparison.OrdinalIgnoreCase),
                "A raw account id was stored.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static readonly DateTimeOffset TierNow = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private sealed class RateLimitManualTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public bool ThrowOnUtcNow { get; set; }

        public override DateTimeOffset GetUtcNow() =>
            ThrowOnUtcNow ? throw new InvalidOperationException("fixture clock failure") : Now;

        public override long GetTimestamp() => Now.UtcTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private static async Task WithTierDirectoryAsync(Func<string, string, Task> run)
    {
        var directory = Path.Combine(Path.GetTempPath(), "tokenscope-rate-limit-tier", Guid.NewGuid().ToString("N"));
        var sessions = Path.Combine(directory, "sessions");
        Directory.CreateDirectory(sessions);
        try
        {
            await run(directory, sessions);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<string> WriteTierRolloutAsync(
        string directory, string thread, IEnumerable<long> ordinals, DateTimeOffset lastWriteUtc)
    {
        var path = Path.Combine(directory, $"rollout-2026-12-18T00-00-00-{thread}.jsonl");
        var text = new StringBuilder().Append(MetaLine(thread, CreatorOne)).Append('\n');
        foreach (var ordinal in ordinals)
        {
            text.Append(TierTokenLine(thread, ordinal)).Append('\n');
        }

        await File.WriteAllTextAsync(path, text.ToString());
        File.SetLastWriteTimeUtc(path, lastWriteUtc.UtcDateTime);
        return path;
    }

    private static async Task AppendTierTokenAsync(string path, string thread, long ordinal, DateTimeOffset lastWriteUtc)
    {
        await File.AppendAllTextAsync(path, TierTokenLine(thread, ordinal) + "\n");
        File.SetLastWriteTimeUtc(path, lastWriteUtc.UtcDateTime);
    }

    private static string TierTokenLine(string thread, long ordinal) =>
        TokenLine(thread, ordinal, $"2026-12-18T00:00:{ordinal:00}.000Z", $"\"{100 - ordinal}.0000000000\"");

    private static async Task<(TelemetryRepository Repository, CodexRateLimitObservationCollector Collector, RateLimitManualTime Clock)>
        CreateTierCollectorAsync(string database, string sessions, DateTimeOffset start, bool coldFileTiering)
    {
        var repository = new TelemetryRepository(database);
        await repository.InitializeAsync();
        var clock = new RateLimitManualTime(start);
        var collector = new CodexRateLimitObservationCollector(repository, new CodexRateLimitObservationCollectorOptions
        {
            Roots = [sessions],
            StartupDelay = TimeSpan.Zero,
            ColdFileTiering = coldFileTiering
        }, clock);
        return (repository, collector, clock);
    }

    private static Task ReceiptsReachTheScannerBeforeFullStartupAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        var active = await WriteTierRolloutAsync(sessions, ThreadB, [1], TierNow);
        var older = await WriteTierRolloutAsync(sessions, ThreadA, [3], TierNow.AddMinutes(-1));
        var outside = await WriteTierRolloutAsync(directory, ThreadFork, [4], TierNow);
        var database = Path.Combine(directory, "published.db");
        var repository = new TelemetryRepository(database);
        await repository.InitializeAsync();
        await repository.EnsureCodexRateLimitObservationSchemaAsync(default);
        var collector = new CodexRateLimitObservationCollector(repository, new CodexRateLimitObservationCollectorOptions
        {
            Roots = [sessions], ColdFileTiering = true, StartupDelay = TimeSpan.FromSeconds(60),
            ReceiptBatchBytes = checked((int)new FileInfo(active).Length)
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = collector.RunAsync(stop.Token);
        try
        {
            async Task AwaitCount(int expected)
            {
                var before = System.Diagnostics.Stopwatch.StartNew();
                while (await CountAsync(database, "codex_rate_limit_observations") < expected &&
                    before.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(40, stop.Token);
                Expect(await CountAsync(database, "codex_rate_limit_observations") == expected,
                    "The active rollout waited for full discovery or included an unrelated source.");
            }
            collector.RequestCurrentPage(outside);
            collector.RequestCurrentPage(older, TierNow.AddMinutes(-1));
            for (var i = 0; i < 5; i++) collector.RequestCurrentPage(active, TierNow);
            await AwaitCount(1);
            var checkpoints = await repository.GetCodexRateLimitScanCheckpointsAsync(default);
            Expect(checkpoints.ContainsKey(active) && !checkpoints.ContainsKey(older),
                "The newest page must take priority within the shared byte allowance.");
            Expect(await CountAsync(database, "codex_rate_limit_account_links") == 1,
                "A priority scan skipped the independent native identity receipt.");
            var closedAt = new FileInfo(active).Length;
            await AppendTierTokenAsync(active, ThreadB, 2, TierNow.AddSeconds(3));
            await using (var snapshot = RolloutLineReader.Open(active, new RolloutReadOptions { EndOffset = closedAt }))
            {
                while (await snapshot.ReadLineAsync(stop.Token) is not null) { }
                Expect(snapshot.Offset == closedAt && snapshot.LinesRead == 2,
                    "An append made after budget selection leaked into the priority pass.");
            }
            collector.RequestCurrentPage(active);
            await AwaitCount(2);
            Expect(collector.GetStatus().InitialBackfillCompletedAt is null,
                "Reading one named file claimed coverage of the whole directory.");
        }
        finally
        {
            stop.Cancel();
            await running;
        }
        var audit = await collector.RunPassAsync();
        Expect(audit.ObservationsInserted == 1 && await CountAsync(database, "codex_rate_limit_observations") == 3,
            "The scheduled pass duplicated the active page or skipped the cold page.");
    });

    private static Task SupplementalReceiptsReachTheScannerAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        var path = await WriteTierRolloutAsync(sessions, ThreadA, [], TierNow);
        var line = TierTokenLine(ThreadA, 5).Replace("\"limit_id\":\"codex\"", "\"limit_id\":\"other_pool\"");
        await File.AppendAllTextAsync(path, line + "\n");
        var database = Path.Combine(directory, "secondary.db");
        var repository = new TelemetryRepository(database);
        await repository.InitializeAsync();
        await repository.EnsureCodexRateLimitObservationSchemaAsync();
        await using var collector = new CodexCollector(new CodexCollectorOptions
        {
            SessionsRoot = sessions, EnableFileSystemWatcher = false, EnableRateLimitObservations = true,
            RateLimitObservationRoots = [sessions], RateLimitObservationStartupDelay = TimeSpan.FromSeconds(60)
        }, new TelemetryIngestor(new CodexEventParser(), repository), repository);
        await collector.StartAsync();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (await CountAsync(database, "codex_rate_limit_observations") == 0 &&
               elapsed.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(40);
        Expect(await CountAsync(database, "codex_rate_limit_observations") == 1 &&
            await CountAsync(database, "quota_samples") == 0,
            "A separate pool must be observed promptly without becoming the primary account balance.");
    });

    private static Task RestartReportsVerifiedTailDuringMaintenanceAsync(bool mainAlreadyCommitted) => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        var db = Path.Combine(directory, "restart.db");
        var repository = new TelemetryRepository(db);
        await repository.InitializeAsync();
        await repository.EnsureCodexRateLimitObservationSchemaAsync();
        using var gate = new BackgroundMaintenanceCoordinator(new RuntimeOperationMetrics());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var options = new CodexCollectorOptions
        {
            SessionsRoot = sessions, EnableFileSystemWatcher = false, EnableRateLimitObservations = true,
            RateLimitObservationRoots = [sessions], RateLimitObservationStartupDelay = TimeSpan.FromMinutes(1),
            MaintenanceCoordinator = gate, ColdIndexDelayMilliseconds = 0
        };
        CodexCollector Open() => new(options, new TelemetryIngestor(new CodexEventParser(), repository), repository);
        var clock = DateTimeOffset.UtcNow.AddMinutes(-6);
        var path = await WriteTierRolloutAsync(sessions, ThreadB, [1], clock);
        var child = (await File.ReadAllTextAsync(path)).Replace("\"cwd\":",
            "\"thread_source\":\"subagent\",\"parent_thread_id\":\"" + ThreadA + "\",\"cwd\":");
        await File.WriteAllTextAsync(path, child);
        File.SetLastWriteTimeUtc(path, clock.UtcDateTime);
        await using (var first = Open())
        {
            await first.StartAsync(timeout.Token);
            await first.ColdIndexCompletion.WaitAsync(timeout.Token);
            await first.RateLimitObservations!.RunPassAsync(timeout.Token);
        }
        var offset = (await repository.GetCheckpointAsync(path, timeout.Token))!.ByteOffset;
        Expect(offset == new FileInfo(path).Length && await CountAsync(db, "codex_rate_limit_observations") == 1,
            "The starting file did not have two complete independent checkpoints.");

        // The writer retains the mtime until it closes the file. No live file
        // notification can be expected for bytes appended while we were away.
        await AppendTierTokenAsync(path, ThreadB, 2, clock);
        if (mainAlreadyCommitted)
        {
            // A clean commit by the main collector need not have reached the
            // independent scanner when the service exits.
            await using var main = new CodexCollector(options with { EnableRateLimitObservations = false },
                new TelemetryIngestor(new CodexEventParser(), repository), repository);
            await main.StartAsync(timeout.Token);
            await main.ColdIndexCompletion.WaitAsync(timeout.Token);
            offset = (await repository.GetCheckpointAsync(path, timeout.Token))!.ByteOffset;
            Expect(offset == new FileInfo(path).Length && await CountAsync(db, "codex_rate_limit_observations") == 1,
                "The main cursor must be caught up while the observation cursor is still behind.");
        }
        await using var restarted = Open();
        using (await gate.AcquireAsync("history.backfill", timeout.Token))
        {
            await restarted.StartAsync(timeout.Token);
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (await CountAsync(db, "codex_rate_limit_observations") == 1 &&
                wait.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(40, timeout.Token);
            Expect(await CountAsync(db, "codex_rate_limit_observations") == 2,
                mainAlreadyCommitted ? "A complete main cursor hid an unprocessed quota page on restart."
                    : "A proven startup append waited for the delayed full scan while maintenance held the main collector.");
            Expect((await repository.GetCheckpointAsync(path, timeout.Token))!.ByteOffset == offset
                && restarted.RateLimitObservations!.GetStatus().InitialBackfillCompletedAt is null,
                "The two collectors crossed checkpoints or claimed an early full sweep.");
        }
        await restarted.ColdIndexCompletion.WaitAsync(timeout.Token);
        await restarted.RateLimitObservations!.RunPassAsync(timeout.Token);
        Expect(await CountAsync(db, "codex_rate_limit_observations") == 2
            && (await repository.GetCheckpointAsync(path, timeout.Token))!.ByteOffset == new FileInfo(path).Length,
            "The scheduled scan replayed the append or prevented normal ingestion.");
    });

    private static Task LiveReceiptsDoNotQueueBehindTheSweepAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        var active = await WriteTierRolloutAsync(sessions, ThreadA, [1], TierNow);
        await WriteTierRolloutAsync(sessions, ThreadB, [2], TierNow.AddHours(-1));
        var database = Path.Combine(directory, "busy.db");
        var repository = new TelemetryRepository(database);
        await repository.InitializeAsync();
        await repository.EnsureCodexRateLimitObservationSchemaAsync();
        using var gate = new BackgroundMaintenanceCoordinator(new RuntimeOperationMetrics());
        var scanner = new CodexRateLimitObservationCollector(repository, new CodexRateLimitObservationCollectorOptions
        {
            Roots = [sessions], ColdFileTiering = true, MaintenanceCoordinator = gate
        });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var sweep = await gate.AcquireAsync("history.backfill", limit.Token);
        var full = scanner.RunPassAsync(limit.Token);
        bool first, second;
        try
        {
            while (scanner.GetStatus().JsonlFiles != 2) await Task.Delay(20, limit.Token);
            async Task<bool> Confirm(int count)
            {
                var wait = System.Diagnostics.Stopwatch.StartNew();
                while (await CountAsync(database, "codex_rate_limit_observations") < count &&
                    wait.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(40, limit.Token);
                return !full.IsCompleted && await CountAsync(database, "codex_rate_limit_observations") == count;
            }
            scanner.RequestCurrentPage(active, TierNow);
            first = await Confirm(1);
            await AppendTierTokenAsync(active, ThreadA, 3, TierNow.AddSeconds(4));
            scanner.RequestCurrentPage(active, TierNow.AddSeconds(4));
            second = first && await Confirm(2);
        }
        finally { sweep.Dispose(); }
        await full;
        Expect(first && second, "A named live receipt was trapped behind an unrelated history sweep.");
        var checkpoints = await repository.GetCodexRateLimitScanCheckpointsAsync(limit.Token);
        Expect(checkpoints[active].DecodedOffset == new FileInfo(active).Length &&
            await CountAsync(database, "codex_rate_limit_observations") == 3 &&
            (await scanner.RunPassAsync(limit.Token)).ObservationsSeen == 0,
            "The interrupted pass lost its place, double counted a receipt or skipped the unrelated cold page.");
        await using var released = await gate.AcquireAsync("after", limit.Token);
    });

    private static Task SmallUnannouncedAppendWhileQueuedAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        var now = DateTimeOffset.UtcNow;
        var active = await WriteTierRolloutAsync(sessions, ThreadA, [1], now.AddSeconds(-10));
        var database = Path.Combine(directory, "unannounced.db");
        var repository = new TelemetryRepository(database);
        await repository.InitializeAsync();
        await repository.EnsureCodexRateLimitObservationSchemaAsync();
        using var gate = new BackgroundMaintenanceCoordinator(new RuntimeOperationMetrics());
        var scanner = new CodexRateLimitObservationCollector(repository, new CodexRateLimitObservationCollectorOptions
        {
            Roots = [sessions], ColdFileTiering = true, MaintenanceCoordinator = gate
        });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await scanner.RunPassAsync(limit.Token);
        // Simulate a commit that a separate reader already inserted. It does
        // not send a dedicated quota notification. This is a known small tail.
        await AppendTierTokenAsync(active, ThreadA, 2, DateTimeOffset.UtcNow);
        await WriteTierRolloutAsync(sessions, ThreadB, [3], now.AddDays(-1));
        var held = await gate.AcquireAsync("history.backfill", limit.Token);
        var pass = scanner.RunPassAsync(limit.Token);
        bool seen;
        try
        {
            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (await CountAsync(database, "codex_rate_limit_observations") < 2 &&
                wait.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(50, limit.Token);
            var pending = await repository.GetCodexRateLimitScanCheckpointsAsync(limit.Token);
            seen = !pass.IsCompleted && pending.Count == 1 &&
                pending[active].DecodedOffset == new FileInfo(active).Length &&
                await CountAsync(database, "codex_rate_limit_observations") == 2;
            if (seen)
            {
                // Ordinary messages are not quota evidence. Repeated cursor
                // notifications must not trigger reads or writes while queued.
                await File.AppendAllTextAsync(active, "{\"type\":\"event_msg\",\"payload\":{}}\n");
                for (var i = 0; i < 10; i++) repository.NotifyActiveSource(active);
                await Task.Delay(700, limit.Token);
                var afterNoise = await repository.GetCodexRateLimitScanCheckpointsAsync(limit.Token);
                Expect(afterNoise[active].DecodedOffset == pending[active].DecodedOffset,
                    "Generic activity caused a redundant quota checkpoint while waiting.");
                await AppendTierTokenAsync(active, ThreadA, 4, DateTimeOffset.UtcNow);
                scanner.RequestCurrentPage(active, DateTimeOffset.UtcNow);
                wait.Restart();
                while (await CountAsync(database, "codex_rate_limit_observations") < 3 &&
                    wait.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(50, limit.Token);
                seen = !pass.IsCompleted && await CountAsync(database, "codex_rate_limit_observations") == 3;
            }
        }
        finally { held.Dispose(); }
        await pass;
        Expect(seen, "A known small append waited for all historical maintenance despite a known boundary.");
        Expect(await CountAsync(database, "codex_rate_limit_observations") == 4 &&
            (await scanner.RunPassAsync(limit.Token)).ObservationsSeen == 0,
            "An early scan repeated work or starved a cold file.");
    });

    private static Task CoalescedReceiptsRetainOverflowAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        var db = Path.Combine(directory, "overflow.db");
        var repository = new TelemetryRepository(db);
        await repository.InitializeAsync();
        await repository.EnsureCodexRateLimitObservationSchemaAsync();
        var scanner = new CodexRateLimitObservationCollector(repository, new CodexRateLimitObservationCollectorOptions
        {
            Roots = [sessions], ColdFileTiering = true, StartupDelay = TimeSpan.FromMinutes(1)
        });
        for (var i = 1; i <= 10; i++)
        {
            var stamp = TierNow.AddSeconds(i);
            var path = await WriteTierRolloutAsync(sessions, $"0199aaaa-0000-7000-8000-{i:000000000000}", [i], stamp);
            scanner.RequestCurrentPage(path, stamp);
        }
        using var token = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var running = scanner.RunAsync(token.Token);
        try
        {
            while (await CountAsync(db, "codex_rate_limit_observations") < 10) await Task.Delay(50, token.Token);
            Expect(scanner.GetStatus().InitialBackfillCompletedAt is null, "A burst forced early full discovery.");
        }
        finally { token.Cancel(); await running; }
        Expect((await scanner.RunPassAsync()).ObservationsSeen == 0, "Overflow forced a second read.");
    });

    private static Task ColdFileTieringDisabledAlwaysFullPassAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        Expect(!new CodexRateLimitObservationCollectorOptions { Roots = [sessions] }.ColdFileTiering,
            "Cold file tiering must be off by default.");
        var path = await WriteTierRolloutAsync(sessions, ThreadA, [1], TierNow.AddMinutes(-20));
        var database = Path.Combine(directory, "tier.db");
        var (_, collector, clock) = await CreateTierCollectorAsync(database, sessions, TierNow, coldFileTiering: false);
        var first = await collector.RunScheduledPassAsync();
        Expect(first.FullPass && first.Result.ObservationsInserted == 1,
            "The first pass with tiering disabled was not a full pass.");
        await AppendTierTokenAsync(path, ThreadA, 2, TierNow.AddSeconds(2));
        clock.Now = TierNow.AddSeconds(5);
        var second = await collector.RunScheduledPassAsync();
        Expect(second.FullPass && second.Result.ObservationsInserted == 1,
            "A cold-file append was not read on the next pass with tiering disabled.");
        clock.Now = TierNow.AddSeconds(10);
        var third = await collector.RunScheduledPassAsync();
        Expect(third.FullPass, "A later pass with tiering disabled was not a full pass.");
        Expect(await CountAsync(database, "codex_rate_limit_observations") == 2,
            "Passes with tiering disabled did not store the append exactly once.");
    });

    private static Task ColdFileTieringHotRoundsWithinThirtySecondsAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        await WriteTierRolloutAsync(sessions, ThreadA, [1], TierNow.AddSeconds(-1));
        var database = Path.Combine(directory, "tier.db");
        var (_, collector, clock) = await CreateTierCollectorAsync(database, sessions, TierNow, coldFileTiering: true);
        var first = await collector.RunScheduledPassAsync();
        Expect(first.FullPass, "The first tiered pass was not a full pass.");
        var fullStatus = collector.GetStatus();
        clock.Now = TierNow.AddSeconds(10);
        var second = await collector.RunScheduledPassAsync();
        Expect(!second.FullPass && second.Result.Files == first.Result.Files,
            "A round within thirty seconds was not a hot pass reporting the full-pass file total.");
        clock.Now = TierNow.AddSeconds(29);
        var third = await collector.RunScheduledPassAsync();
        Expect(!third.FullPass, "A round at twenty-nine seconds was not a hot pass.");
        var hotStatus = collector.GetStatus();
        Expect(hotStatus.JsonlFiles == fullStatus.JsonlFiles
               && hotStatus.ZstFiles == fullStatus.ZstFiles
               && hotStatus.InitialBackfillCompletedAt == fullStatus.InitialBackfillCompletedAt
               && hotStatus.Passes == fullStatus.Passes + 2,
            "A hot pass changed full-pass inventory, backfill or pass counters.");
        clock.Now = TierNow.AddSeconds(30);
        var fourth = await collector.RunScheduledPassAsync();
        Expect(fourth.FullPass, "A round at thirty seconds after the full pass started was not a full pass.");
    });

    private static async Task ColdFileTieringHotPassMatchesFullPassAsync()
    {
        await WithTierDirectoryAsync(async (directory, sessions) =>
        {
            var path = await WriteTierRolloutAsync(sessions, ThreadA, [1, 2], TierNow.AddMinutes(-2));
            var hotDatabase = Path.Combine(directory, "hot.db");
            var hotRepository = new TelemetryRepository(hotDatabase);
            await hotRepository.InitializeAsync();
            var hotClock = new RateLimitManualTime(TierNow);
            var hotCollector = new CodexRateLimitObservationCollector(hotRepository,
                new CodexRateLimitObservationCollectorOptions
                {
                    Roots = [sessions],
                    StartupDelay = TimeSpan.Zero,
                    ColdFileTiering = true
                }, hotClock);
            Expect((await hotCollector.RunScheduledPassAsync()).FullPass,
                "The first tiered pass was not a full pass.");
            var fullDatabase = Path.Combine(directory, "full.db");
            var fullRepository = new TelemetryRepository(fullDatabase);
            await fullRepository.InitializeAsync();
            var fullClock = new RateLimitManualTime(TierNow);
            var fullCollector = new CodexRateLimitObservationCollector(fullRepository,
                new CodexRateLimitObservationCollectorOptions
                {
                    Roots = [sessions],
                    StartupDelay = TimeSpan.Zero
                }, fullClock);
            await fullCollector.RunPassAsync();

            await AppendTierTokenAsync(path, ThreadA, 3, TierNow.AddSeconds(2));
            hotClock.Now = TierNow.AddSeconds(5);
            fullClock.Now = TierNow.AddSeconds(5);
            var hot = await hotCollector.RunScheduledPassAsync();
            Expect(!hot.FullPass && hot.Result.ObservationsInserted == 1,
                "The hot pass did not read the append to a recently written file.");
            var full = await fullCollector.RunPassAsync();
            Expect(full.ObservationsInserted == 1, "The full pass did not read the same append.");
            Expect(await CountAsync(hotDatabase, "codex_rate_limit_observations") == 3,
                "The hot pass did not store the appended observation exactly once.");
            Expect(await DumpAsync(hotDatabase) == await DumpAsync(fullDatabase),
                "Hot-pass observations differed from a full pass over the same append.");
        });
    }

    private static Task ColdFileTieringReadInFullPassStaysHotAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        // A file read by the last full pass stays a hot candidate even when old.
        var path = await WriteTierRolloutAsync(sessions, ThreadA, [1], TierNow.AddMinutes(-20));
        var database = Path.Combine(directory, "tier.db");
        var (_, collector, clock) = await CreateTierCollectorAsync(database, sessions, TierNow, coldFileTiering: true);
        var first = await collector.RunScheduledPassAsync();
        Expect(first.FullPass && first.Result.ObservationsInserted == 1,
            "The first tiered pass did not read the cold file.");
        await AppendTierTokenAsync(path, ThreadA, 2, TierNow.AddSeconds(2));
        clock.Now = TierNow.AddSeconds(10);
        var hot = await collector.RunScheduledPassAsync();
        Expect(!hot.FullPass && hot.Result.ObservationsInserted == 1,
            "A file read by the last full pass was not checked by the next hot pass.");
    });

    private static Task ColdFileTieringDefersColdAppendAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        var path = await WriteTierRolloutAsync(sessions, ThreadA, [1], TierNow.AddMinutes(-20));
        var database = Path.Combine(directory, "tier.db");
        var (_, collector, clock) = await CreateTierCollectorAsync(database, sessions, TierNow, coldFileTiering: true);
        var first = await collector.RunScheduledPassAsync();
        Expect(first.FullPass && first.Result.ObservationsInserted == 1,
            "The first tiered pass did not read the cold file.");
        clock.Now = TierNow.AddSeconds(30);
        var second = await collector.RunScheduledPassAsync();
        Expect(second.FullPass && second.Result.FilesRead == 0 && second.Result.ObservationsInserted == 0,
            "The second full pass did not leave the completed cold file unchanged.");
        await AppendTierTokenAsync(path, ThreadA, 2, TierNow.AddSeconds(32));
        clock.Now = TierNow.AddSeconds(40);
        var hot = await collector.RunScheduledPassAsync();
        Expect(!hot.FullPass && hot.Result.FilesRead == 0 && hot.Result.ObservationsInserted == 0,
            "A hot pass read an append to a cold, complete file.");
        Expect(await CountAsync(database, "codex_rate_limit_observations") == 1,
            "A cold-file append entered the ledger before the next full pass.");
        clock.Now = TierNow.AddSeconds(60);
        var full = await collector.RunScheduledPassAsync();
        Expect(full.FullPass && full.Result.ObservationsInserted == 1,
            "The next full pass did not read the cold-file append.");
        Expect(await CountAsync(database, "codex_rate_limit_observations") == 2,
            "The cold-file append was not stored exactly once.");
    });

    private static Task ColdFileTieringNamedColdAppendAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        var path = await WriteTierRolloutAsync(sessions, ThreadA, [1], TierNow.AddMinutes(-20));
        var database = Path.Combine(directory, "tier.db");
        var (repository, collector, clock) = await CreateTierCollectorAsync(database, sessions, TierNow, coldFileTiering: true);
        Expect((await collector.RunScheduledPassAsync()).FullPass, "The first tiered pass was not a full pass.");
        clock.Now = TierNow.AddSeconds(30);
        Expect((await collector.RunScheduledPassAsync()).FullPass, "The second tiered pass was not a full pass.");
        await AppendTierTokenAsync(path, ThreadA, 2, TierNow.AddSeconds(32));
        clock.Now = TierNow.AddSeconds(40);
        repository.NotifyActiveSource(path);
        var hot = await collector.RunScheduledPassAsync();
        Expect(!hot.FullPass && hot.Result.ObservationsInserted == 1,
            "A named cold-file append was not read by the next hot pass.");
        Expect(await CountAsync(database, "codex_rate_limit_observations") == 2,
            "The named cold-file append was not stored exactly once.");
    });

    private static Task ColdFileTieringNamedNewFileAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        const string threadC = "0199eeee-0000-7000-8000-00000000000e";
        await WriteTierRolloutAsync(sessions, ThreadA, [1], TierNow.AddSeconds(-1));
        var database = Path.Combine(directory, "tier.db");
        var (repository, collector, clock) = await CreateTierCollectorAsync(database, sessions, TierNow, coldFileTiering: true);
        Expect((await collector.RunScheduledPassAsync()).FullPass, "The first tiered pass was not a full pass.");
        var named = await WriteTierRolloutAsync(sessions, ThreadB, [1], TierNow.AddSeconds(2));
        await WriteTierRolloutAsync(sessions, threadC, [1], TierNow.AddSeconds(2));
        clock.Now = TierNow.AddSeconds(5);
        repository.NotifyActiveSource(named);
        var hot = await collector.RunScheduledPassAsync();
        var afterHot = await repository.GetCodexRateLimitObservationsAsync(
            DateTimeOffset.MinValue.AddYears(1), DateTimeOffset.MaxValue.AddYears(-1));
        Expect(!hot.FullPass && hot.Result.ObservationsInserted == 1
               && afterHot.Any(o => o.ThreadId == ThreadB)
               && afterHot.All(o => o.ThreadId != threadC),
            "The hot pass did not read exactly the named new file.");
        clock.Now = TierNow.AddSeconds(30);
        var full = await collector.RunScheduledPassAsync();
        var afterFull = await repository.GetCodexRateLimitObservationsAsync(
            DateTimeOffset.MinValue.AddYears(1), DateTimeOffset.MaxValue.AddYears(-1));
        Expect(full.FullPass && full.Result.ObservationsInserted == 1
               && afterFull.Any(o => o.ThreadId == threadC),
            "The next full pass did not discover the unnamed new file.");
        Expect(await CountAsync(database, "codex_rate_limit_observations") == 3,
            "The named and unnamed new files were not stored exactly once.");
    });

    private static Task ColdFileTieringArchivedMoveHotRoundAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        const string ThreadC = "0199eeee-0000-7000-8000-00000000000e";
        var archive = Directory.CreateDirectory(Path.Combine(directory, "archived_sessions")).FullName;
        var day = Directory.CreateDirectory(Path.Combine(sessions, "2026", "12", "18")).FullName;
        // The archive already holds one rollout; the live session starts with one reading.
        var oldArchive = await WriteTierRolloutAsync(archive, ThreadA, [1], TierNow.AddMinutes(-20));
        var live = await WriteTierRolloutAsync(day, ThreadB, [1], TierNow.AddSeconds(-1));
        var archived = Path.Combine(archive, Path.GetFileName(live));
        var database = Path.Combine(directory, "tier.db");
        var repository = new TelemetryRepository(database);
        await repository.InitializeAsync();
        var clock = new RateLimitManualTime(TierNow);
        using var gate = new BackgroundMaintenanceCoordinator(new RuntimeOperationMetrics());
        var collector = new CodexRateLimitObservationCollector(repository, new CodexRateLimitObservationCollectorOptions
        {
            Roots = [sessions, archive], StartupDelay = TimeSpan.Zero, ColdFileTiering = true,
            MaintenanceCoordinator = gate, ReceiptBatchBytes = checked((int)new FileInfo(live).Length * 2)
        }, clock);
        var first = await collector.RunScheduledPassAsync();
        Expect(first.FullPass && first.Result.Files == 2 && first.Result.ObservationsInserted == 2 && await CountAsync(database, "codex_rate_limit_observations") == 2,
            "The first full pass did not read the archived and live rollouts once each.");

        // Two unannounced cold rollouts appear; a hot round must not discover them.
        var coldArchive = await WriteTierRolloutAsync(archive, ThreadC, [1, 2, 3, 4], TierNow.AddMinutes(-30));
        var coldLive = await WriteTierRolloutAsync(day, ThreadFork, [1], TierNow.AddMinutes(-30));

        // Append a second reading to the live rollout, then immediately move it into the archive under the same name.
        await AppendTierTokenAsync(live, ThreadB, 2, TierNow.AddSeconds(2));
        File.Move(live, archived);
        clock.Now = TierNow.AddSeconds(5);
        // The watcher's deletion signal hands over the vanished original path; repeated signals coalesce.
        collector.RequestArchivedPage(Path.Combine(day, Path.GetFileName(coldArchive)));
        collector.RequestArchivedPage(live);
        collector.RequestArchivedPage(live);
        var hot = await collector.RunScheduledPassAsync();
        var checkpoints = await repository.GetCodexRateLimitScanCheckpointsAsync(default);
        var rows = await repository.GetCodexRateLimitObservationsAsync(DateTimeOffset.MinValue.AddYears(1), DateTimeOffset.MaxValue.AddYears(-1));
        // The interleaved receipt has its own counters. The regular pass
        // must see the completed checkpoint, not parse the same file again.
        Expect(!hot.FullPass && hot.Result.FilesRead == 0 && hot.Result.ObservationsInserted == 0,
            "The normal hot round re-read an archive already processed by the bounded receipt.");
        Expect(checkpoints.TryGetValue(archived, out var archivedCheckpoint)
               && archivedCheckpoint.DecodedOffset == new FileInfo(archived).Length && archivedCheckpoint.State == "complete"
               && archivedCheckpoint.RateLimitObservations == 2 && archivedCheckpoint.InsertedObservations == 1
               && !checkpoints.ContainsKey(coldArchive) && !checkpoints.ContainsKey(coldLive),
            "The archive hint skipped the archived page or dragged other cold files into the hot round.");
        Expect(rows.Count == 3 && rows.Count(o => o.ThreadId == ThreadB) == 2 && rows.Count(o => o.ThreadId == ThreadA) == 1
               && rows.All(o => o.ThreadId != ThreadC && o.ThreadId != ThreadFork),
            "The hot round duplicated the old reading, lost the new one, or read a cold rollout.");

        // Repeating the notification after the archived page is committed changes nothing.
        var settled = await DumpAsync(database);
        clock.Now = TierNow.AddSeconds(10);
        collector.RequestArchivedPage(live);
        var repeat = await collector.RunScheduledPassAsync();
        Expect(!repeat.FullPass && repeat.Result.FilesRead == 0 && repeat.Result.ObservationsInserted == 0
               && await DumpAsync(database) == settled && await CountAsync(database, "codex_rate_limit_observations") == 3,
            "A repeated archive hint re-read the archived page or changed the ledger.");

        // The next full pass at thirty seconds discovers the cold files without repeating the archived reading.
        clock.Now = TierNow.AddSeconds(30);
        var full = await collector.RunScheduledPassAsync();
        var afterFull = await repository.GetCodexRateLimitObservationsAsync(DateTimeOffset.MinValue.AddYears(1), DateTimeOffset.MaxValue.AddYears(-1));
        Expect(full.FullPass && full.Result.Files == 4 && full.Result.FilesRead == 2 && full.Result.ObservationsInserted == 5
               && afterFull.Count == 8 && afterFull.Count(o => o.ThreadId == ThreadB) == 2
               && afterFull.Any(o => o.ThreadId == ThreadC) && afterFull.Any(o => o.ThreadId == ThreadFork),
            "The next full pass duplicated the archived reading or missed a cold rollout.");

        // Explicit roots without the sibling archive must not guess the unconfigured archive directory.
        var narrowDatabase = Path.Combine(directory, "narrow.db");
        var (narrowRepository, narrow, narrowClock) = await CreateTierCollectorAsync(narrowDatabase, sessions, TierNow, coldFileTiering: true);
        var narrowFirst = await narrow.RunScheduledPassAsync();
        narrowClock.Now = TierNow.AddSeconds(5);
        narrow.RequestArchivedPage(live);
        var narrowHot = await narrow.RunScheduledPassAsync();
        var narrowCheckpoints = await narrowRepository.GetCodexRateLimitScanCheckpointsAsync(default);
        Expect(narrowFirst.FullPass && narrowFirst.Result.FilesRead == 1 && !narrowHot.FullPass && narrowHot.Result.FilesRead == 0
               && narrowHot.Result.ObservationsInserted == 0 && !narrowCheckpoints.ContainsKey(archived) && !narrowCheckpoints.ContainsKey(oldArchive)
               && await CountAsync(narrowDatabase, "codex_rate_limit_observations") == 1,
            "An archive hint crossed into an archive directory that was not explicitly configured.");
    });

    private static Task ColdFileTieringIncompleteTailStaysHotAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        var path = Path.Combine(sessions, $"rollout-2026-12-18T00-00-00-{ThreadA}.jsonl");
        var tail = TierTokenLine(ThreadA, 2);
        await File.WriteAllTextAsync(path,
            MetaLine(ThreadA, CreatorOne) + "\n" + TierTokenLine(ThreadA, 1) + "\n" + tail[..20]);
        File.SetLastWriteTimeUtc(path, TierNow.AddMinutes(-20).UtcDateTime);
        var database = Path.Combine(directory, "tier.db");
        var (_, collector, clock) = await CreateTierCollectorAsync(database, sessions, TierNow, coldFileTiering: true);
        var first = await collector.RunScheduledPassAsync();
        Expect(first.FullPass && first.Result.ObservationsInserted == 1,
            "The first tiered pass did not read the complete part of the unfinished cold file.");
        await File.AppendAllTextAsync(path, tail[20..] + "\n");
        File.SetLastWriteTimeUtc(path, TierNow.AddSeconds(2).UtcDateTime);
        clock.Now = TierNow.AddSeconds(10);
        var hot = await collector.RunScheduledPassAsync();
        Expect(!hot.FullPass && hot.Result.ObservationsInserted == 1,
            "A hot pass did not read the completed tail of an unfinished cold file.");
        Expect(await CountAsync(database, "codex_rate_limit_observations") == 2,
            "The completed tail of the unfinished file was not stored exactly once.");
    });

    private static Task ColdFileTieringFailureForcesFullPassAsync() => WithTierDirectoryAsync(async (directory, sessions) =>
    {
        await WriteTierRolloutAsync(sessions, ThreadA, [1], TierNow.AddSeconds(-1));
        var database = Path.Combine(directory, "tier.db");
        var (_, collector, clock) = await CreateTierCollectorAsync(database, sessions, TierNow, coldFileTiering: true);
        Expect((await collector.RunScheduledPassAsync()).FullPass, "The first tiered pass was not a full pass.");
        clock.Now = TierNow.AddSeconds(10);
        clock.ThrowOnUtcNow = true;
        var threw = false;
        try
        {
            await collector.RunScheduledPassAsync();
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        Expect(threw, "The fixture clock did not fail the round.");
        clock.ThrowOnUtcNow = false;
        var recovered = await collector.RunScheduledPassAsync();
        Expect(recovered.FullPass, "The round after an exception was not a full pass.");
        clock.Now = TierNow.AddSeconds(15);
        var followUp = await collector.RunScheduledPassAsync();
        Expect(!followUp.FullPass, "The round after a successful full pass was not a hot pass.");
    });

    private static async Task CompactStorageRoundTripsThePublicProjectionAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tokenscope-rate-limit-compact", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var database = Path.Combine(directory, "spec.db");
            var repository = new TelemetryRepository(database);
            await repository.InitializeAsync();
            var time = DateTimeOffset.UnixEpoch.AddMilliseconds(-1);
            CodexRateLimitObservation reading = new()
            {
                SourceEventKey = new string('A', 32),
                EquivalenceKey = new string('B', 32),
                Source = CodexRateLimitObservationSources.CodexJsonl,
                ThreadId = ThreadA,
                PageId = PageOne,
                OriginThreadId = ThreadA,
                EventOrdinal = 2,
                LineNumber = 3,
                LineOffset = 123,
                FirstEventKey = new string('C', 64),
                FirstScanFileId = 7,
                ObservedAt = time,
                ObservedAtRaw = CodexRateLimitObservationExtractor.FormatUtcMilliseconds(time),
                IngestedAt = time.AddMilliseconds(15),
                LimitId = "codex",
                LimitName = "test limit",
                PlanType = "pro",
                PrimaryUsedPercent = 93.5,
                PrimaryWindowMinutes = 10080,
                PrimaryResetsAtUnix = 100,
                SecondaryUsedPercent = 0.25,
                SecondaryWindowMinutes = 300,
                SecondaryResetsAtUnix = 200,
                CreditsBalanceText = "+922337203.6854775807",
                CreditsBalanceE10 = long.MaxValue,
                CreditsHasCredits = true,
                CreditsUnlimited = false,
                SpendControlReachedJson = "{\"code\":1}",
                ExtraJson = "{\"future\":true}",
                ParseWarnings = "fixture_warning"
            };
            var unusual = reading with
            {
                SourceEventKey = "case-sensitive-fixture",
                EquivalenceKey = new string('b', 32),
                Source = "0",
                OriginThreadId = "0",
                FirstEventKey = new string('a', 64),
                ObservedAt = time.AddMilliseconds(1),
                ObservedAtRaw = "1969-12-31T19:00:00.0000000-05:00",
                FetchedAt = time.AddMilliseconds(7),
                LimitId = "0",
                PlanType = "0",
                CreditsBalanceText = "0.00000000015",
                CreditsBalanceE10 = null
            };
            Expect(await repository.InsertCodexRateLimitObservationsAsync([reading, unusual, reading]) == 2,
                "A compact observation is append-only under the same source key.");
            var rows = await repository.GetCodexRateLimitObservationsAsync(time, time.AddSeconds(1));
            var projected = rows.Select(static row => row with
            {
                AccountScopeHash = null,
                AccountState = null,
                AnalysisGroupKey = null
            });
            Expect(projected.SequenceEqual(new[] { reading, unusual }),
                "The compact table must reproduce every logical field, including original text and the exact balance.");
            await using var connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT COUNT(*) FROM sqlite_master
                WHERE (type = 'table' AND name = 'codex_rate_limit_observations')
                   OR (type = 'view' AND name = 'codex_rate_limit_observation_scopes_v2');
                """;
            Expect(Convert.ToInt64(await command.ExecuteScalarAsync()) == 2,
                "WS-B's unchanged table/view discovery must find the compact observation ledger.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task StatusPreservesScopeGroupsAcrossAppendsAsync()
    {
        var directory = Directory.CreateTempSubdirectory("tokenscope-rate-limit-status-");
        try
        {
            var database = Path.Combine(directory.FullName, "status.db");
            var reader = new TelemetryRepository(database);
            Expect(!(await reader.GetCodexRateLimitObservationStatsAsync()).TableExists,
                "A missing observation schema must keep the existing empty status.");
            var writer = new TelemetryRepository(database);
            await writer.InitializeAsync();

            var now = DateTimeOffset.UnixEpoch.AddMilliseconds(123);
            var first = new CodexRateLimitObservation
            {
                SourceEventKey = new string('1', 32), EquivalenceKey = new string('A', 32),
                Source = CodexRateLimitObservationSources.CodexJsonl, LimitId = "codex",
                ThreadId = ThreadA, PageId = PageOne, OriginThreadId = ThreadFork,
                ObservedAt = now, ObservedAtRaw = "1970-01-01T00:00:00.123Z", IngestedAt = now,
                PrimaryResetsAtUnix = 60, CreditsBalanceText = "0", CreditsBalanceE10 = 0
            };
            var direct = first with
            {
                SourceEventKey = new string('4', 32), Source = CodexRateLimitObservationSources.CodexAppServer,
                LimitId = null, ThreadId = null, PageId = null, OriginThreadId = null
            };
            await writer.InsertCodexRateLimitObservationsAsync([
                first, first with { SourceEventKey = new string('2', 32), EventOrdinal = 5 },
                first with { SourceEventKey = new string('3', 32), EventOrdinal = 6 }, direct
            ]);

            var a = CodexRateLimitObservationExtractor.AccountScopeHash(AccountOne);
            var b = CodexRateLimitObservationExtractor.AccountScopeHash(AccountTwo);
            var page = ThreadA + "|" + PageOne;
            var startsAtFive = CodexRateLimitObservationExtractor.CreateAccountLink(
                "thread_page", page, 5, b, "rollout.creator_account_hash", null, now, now);
            await writer.InsertCodexRateLimitAccountLinksAsync([
                CodexRateLimitObservationExtractor.CreateAccountLink(
                    "thread_page", page, null, a, "rollout.creator_account_hash", null, now, now),
                startsAtFive,
                CodexRateLimitObservationExtractor.CreateAccountLink(
                    "observation", direct.SourceEventKey, 9, a, "app_server.account_hash", null, now, now)
            ]);
            var seen = await reader.GetCodexRateLimitObservationStatsAsync();
            Expect(seen.TotalRows == 4 && seen.AccountStates["scoped"] == 2 && seen.AccountStates["conflict"] == 2
                   && seen.ByGroup.Single(g => g.LimitId == "codex").AnalysisGroups == 2,
                "Position, observation scope, or the conflict lineage in the analysis key changed.");

            var checkpoint = new CodexRateLimitScanCheckpoint
            {
                SourcePath = Path.Combine(directory.FullName, "rollout.jsonl"),
                RootKind = "sessions", Format = "jsonl", State = "pending",
                LastWriteUtc = now, UpdatedAt = now
            };
            await writer.SaveCodexRateLimitScanFileAsync(checkpoint, CancellationToken.None);
            Expect((await reader.GetCodexRateLimitObservationStatsAsync()).ScanFilesComplete == 0,
                "A pending checkpoint is not complete.");
            await writer.SaveCodexRateLimitScanFileAsync(checkpoint with { State = "complete" }, CancellationToken.None);
            var completed = await reader.GetCodexRateLimitObservationStatsAsync();
            Expect(completed.ScanFiles == 1 && completed.ScanFilesComplete == 1 && completed.ByGroup.SequenceEqual(seen.ByGroup),
                "Status must read mutable bookkeeping even when the append-only counts are unchanged.");

            await writer.InsertCodexRateLimitAccountLinksAsync([
                CodexRateLimitObservationExtractor.CreateAccountLink(
                    "thread_page", page, 5, b, "rollout.creator_account_hash", null, now, now,
                    "revokes", startsAtFive.LinkKey)
            ]);
            var revoked = await reader.GetCodexRateLimitObservationStatsAsync();
            Expect(revoked.AccountLinks == 4 && revoked.AccountStates.Count == 1 && revoked.AccountStates["scoped"] == 4
                   && revoked.ByGroup.Single(g => g.LimitId == "codex").AnalysisGroups == 1,
                "An appended revocation must invalidate the grouping and state projection.");

            await writer.InsertCodexRateLimitObservationsAsync([
                first with { SourceEventKey = new string('5', 32), ThreadId = ThreadB, OriginThreadId = null }
            ]);
            var appended = await reader.GetCodexRateLimitObservationStatsAsync();
            Expect(appended.TotalRows == 5 && appended.AccountStates["unscoped"] == 1
                   && appended.ByGroup.Single(g => g.LimitId == "codex").AnalysisGroups == 2,
                "A newly appended unscoped observation must enter the right group.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var name in new[] { "status.db", "status.db-wal", "status.db-shm" })
            {
                var path = Path.Combine(directory.FullName, name);
                if (File.Exists(path)) File.Delete(path);
            }
            Directory.Delete(directory.FullName);
        }
    }

    private static async Task LiveQuotaIdentitiesAsync()
    {
        var directory = Directory.CreateTempSubdirectory("tokenscope-live-quota-");
        try
        {
            var repository = new TelemetryRepository(Path.Combine(directory.FullName, "live.db"));
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            var now = DateTimeOffset.UtcNow;
            var minute = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 60 * 60).AddMinutes(-3);
            var reset = minute.AddHours(2).ToUnixTimeSeconds();
            var keyA = CodexRateLimitObservationExtractor.AccountScopeHash(AccountOne);
            var keyB = CodexRateLimitObservationExtractor.AccountScopeHash(AccountTwo);
            CodexQuotaFetchResult Poll(string id, DateTimeOffset fetched, char legacy)
            {
                var primary = new { usedPercent = 42, windowDurationMins = 300, resetsAt = reset };
                var secondary = new { usedPercent = 18, windowDurationMins = 10080, resetsAt = reset + 86400 };
                var result = JsonSerializer.Serialize(new
                {
                    accountId = id,
                    rateLimitsByLimitId = new { codex = new { planType = "pro", primary, secondary } },
                    rateLimits = new { limitId = "premium", planType = "pro", primary }
                });
                var native = CodexRateLimitObservationExtractor.ExtractFromAppServerResult(result, fetched, now);
                return CodexAppServerQuotaClient.ParseRateLimitsResult(result, fetched) with
                {
                    AccountScopeHash = new string(legacy, 64),
                    AccountScopeProvenance = TelemetryRepository.AccountReadEmailScopeSourceV12,
                    RateLimitObservations = native.Observations, RateLimitAccountLinks = native.AccountLinks
                };
            }
            var first = Poll(AccountOne, minute.AddSeconds(1).AddTicks(1234), 'a');
            var result = first with { RateLimitObservations = [], RateLimitAccountLinks = [] };
            var collector = new CodexQuotaCollector(repository, _ => Task.FromResult(result));
            await collector.CollectOnceAsync();
            Expect((await repository.GetQuotaWindowsAsync()).All(w => w.AccountKey is null && w.AccountKeySource is null),
                "An admission's legacy email digest impersonated a native ID.");
            var nearby = Poll(AccountTwo, first.FetchedAt.AddMilliseconds(1), 'b');
            await repository.InsertCodexRateLimitObservationsAsync(nearby.RateLimitObservations);
            await repository.InsertCodexRateLimitAccountLinksAsync(nearby.RateLimitAccountLinks);
            Expect((await repository.GetQuotaWindowsAsync()).All(w => w.AccountKey is null),
                "A one-millisecond neighbor supplied an identity.");

            await repository.InsertCodexRateLimitObservationsAsync(first.RateLimitObservations);
            await repository.InsertCodexRateLimitAccountLinksAsync(first.RateLimitAccountLinks);
            var liveA = (await repository.GetDashboardLiveSnapshotAsync()).Codex;
            Expect(liveA.QuotaAssessment.Lead?.AccountKey == keyA && liveA.QuotaAssessment.Windows.Count == 2
                && liveA.QuotaWindows.All(w => w.AccountKey == keyA && w.AccountKeySource == "codex_account_id"),
                "The current canonical polling batch did not reach the live assessment.");

            // Same minute bucket, same reset and percentages, new account:
            // the v12 collision key must still identify the selected poll.
            result = Poll(AccountTwo, minute.AddSeconds(34), 'b');
            await collector.CollectOnceAsync();
            var liveB = (await repository.GetOverviewAsync()).Codex;
            var assessment = liveB.QuotaAssessment;
            Expect(assessment.Lead is { UsedPercent: 42 } && assessment.Lead.AccountKey == keyB
                && assessment.Primary == assessment.Lead && assessment.Secondary?.AccountKey == keyB
                && assessment.Windows.All(w => w.AccountKey == keyB && w.AccountKeySource == "codex_account_id")
                && liveB.QuotaWindows.SequenceEqual(assessment.Windows) && keyA != keyB
                && !JsonSerializer.Serialize(assessment).Contains(AccountTwo, StringComparison.Ordinal)
                && !JsonSerializer.Serialize(assessment).Contains(result.AccountScopeHash!, StringComparison.Ordinal),
                "An unchanged reading retained the old account or disclosed a raw identifier.");

            var link = result.RateLimitAccountLinks.Single(l =>
                l.ScopeRef == result.RateLimitObservations.Single(o => o.LimitId == "codex").SourceEventKey);
            CodexRateLimitAccountLink Revoke(CodexRateLimitAccountLink active) =>
                CodexRateLimitObservationExtractor.CreateAccountLink(active.ScopeKind, active.ScopeRef, null,
                    active.AccountScopeHash, active.EvidenceType, active.EvidenceRef, active.EvidenceObservedAt,
                    now, CodexRateLimitAccountEvidence.Revokes, active.LinkKey);
            var conflict = CodexRateLimitObservationExtractor.CreateAccountLink(link.ScopeKind, link.ScopeRef, null,
                keyA, link.EvidenceType, link.EvidenceRef, link.EvidenceObservedAt, now);
            await repository.InsertCodexRateLimitAccountLinksAsync([conflict]);
            Expect((await repository.GetQuotaWindowsAsync()).All(w => w.HasConflict && w.AccountKey is null),
                "A conflicting native identity escaped the scope view.");
            await repository.InsertCodexRateLimitAccountLinksAsync([Revoke(conflict)]);
            Expect((await repository.GetQuotaWindowsAsync()).All(w => w.AccountKey == keyB), "Revocation did not restore identity.");
            await repository.InsertCodexRateLimitAccountLinksAsync([Revoke(link)]);
            Expect((await repository.GetQuotaWindowsAsync()).All(w => w.AccountKeySource is null),
                "An old link or premium bucket supplied a revoked account.");
            var foreign = CodexRateLimitObservationExtractor.CreateAccountLink(link.ScopeKind, link.ScopeRef, null,
                keyA, TelemetryRepository.AccountReadEmailScopeSourceV12, null, null, now);
            await repository.InsertCodexRateLimitAccountLinksAsync([foreign]);
            Expect((await repository.GetQuotaWindowsAsync()).All(w => w.AccountKey is null),
                "A ten-character key of the wrong evidence type was treated as a native account.");

            var context = Context(ThreadA, PageOne);
            var line = JsonSerializer.Serialize(new
            {
                timestamp = minute.AddMinutes(1), type = "event_msg", ordinal = 5,
                payload = new { type = "token_count", info = (object?)null, rate_limits = new
                {
                    limit_id = "codex", plan_type = "pro",
                    primary = new { used_percent = 42, window_minutes = 300, resets_at = reset },
                    secondary = new { used_percent = 18, window_minutes = 10080, resets_at = reset + 86400 }
                } }
            });
            var parsed = new CodexEventParser().Parse(context.LogicalJsonlPath, line, false)!;
            var row = CodexRateLimitObservationExtractor.ExtractFromRolloutLine(context, line, 6, 100, now).Observation!;
            await repository.InsertQuotaSampleAsync(parsed.EventKey, "codex", ThreadA, parsed.Timestamp, parsed.PrimaryQuota!);
            await repository.InsertQuotaSampleAsync(EventKeyFactory.Create(parsed.EventKey, "quota:secondary"),
                "codex", ThreadA, parsed.Timestamp, parsed.SecondaryQuota!);
            var otherPath = context with { PageId = PageTwo, LogicalJsonlPath = context.LogicalJsonlPath + ".copy" };
            var otherRow = CodexRateLimitObservationExtractor.ExtractFromRolloutLine(otherPath, line, 6, 100, now).Observation!;
            CodexRateLimitAccountLink Page(string page, string key, long? from) =>
                CodexRateLimitObservationExtractor.CreateAccountLink("thread_page", ThreadA + "|" + page, from,
                    key, CodexRateLimitAccountEvidence.RolloutCreatorAccountHash, null, null, now);
            await repository.InsertCodexRateLimitObservationsAsync([otherRow, row]);
            await repository.InsertCodexRateLimitAccountLinksAsync([Page(PageTwo, keyB, null), Page(PageOne, keyB, 6)]);
            Expect((await repository.GetQuotaWindowsAsync()).All(w => w.AccountKey is null),
                "Evidence from another page or a later ordinal leaked to the selected rollout.");
            await repository.InsertCodexRateLimitAccountLinksAsync([Page(PageOne, keyA, null)]);
            Expect((await repository.GetQuotaWindowsAsync()).All(w =>
                    w.Source == QuotaSources.CodexLocalJsonl && w.AccountKey == keyA),
                "Primary and derived secondary rollout keys must resolve against their own event.");
            result = Poll(AccountTwo, minute.AddMinutes(2), 'b');
            await collector.CollectOnceAsync();
            Expect((await repository.GetQuotaWindowsAsync()).All(w => w.HasConflict && w.AccountKey is null),
                "Equal numbers across two fresh sources hid conflicting native accounts.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static CodexRolloutContext Context(string thread, string? page = null) => new()
    {
        LogicalJsonlPath = $@"C:\fixture\rollout-2026-12-01T00-00-00-{thread}.jsonl",
        ThreadId = thread,
        PageId = page
    };

    private static string MetaLine(string thread, string? creatorFragment, string? forkedFrom = null, long? forkedExclusive = null)
    {
        var payload = "\"id\":\"" + thread + "\",\"session_id\":\"" + thread + "\",\"cwd\":\"C:\\\\fixture\"";
        if (creatorFragment is not null)
        {
            payload += "," + creatorFragment[1..^1];
        }

        if (forkedFrom is not null)
        {
            payload += ",\"forked_from_id\":\"" + forkedFrom + "\",\"forked_from_ordinal_exclusive\":" + forkedExclusive;
        }

        return "{\"timestamp\":\"2026-12-01T00:00:00.000Z\",\"type\":\"session_meta\",\"payload\":{" + payload + "}}";
    }

    private static string TokenLine(string thread, long ordinal, string timestamp, string balanceJson) =>
        "{\"timestamp\":\"" + timestamp + "\",\"type\":\"event_msg\",\"ordinal\":" + ordinal
        + ",\"payload\":{\"type\":\"token_count\",\"info\":null,\"rate_limits\":{\"limit_id\":\"codex\",\"limit_name\":null,\"plan_type\":\"pro\","
        + "\"primary\":{\"used_percent\":93,\"window_minutes\":10080,\"resets_at\":1797000000},\"secondary\":null,"
        + "\"credits\":{\"has_credits\":true,\"unlimited\":false,\"balance\":" + balanceJson + "},"
        + "\"individual_limit\":null,\"rate_limit_reached_type\":null,\"spend_control_reached\":null}}}";

    private static string Reorder(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Object => "{ " + string.Join(" , ", element.EnumerateObject().Reverse()
                .Select(property => JsonSerializer.Serialize(property.Name) + " : " + Reorder(property.Value))) + " }",
            JsonValueKind.Array => "[ " + string.Join(" , ", element.EnumerateArray().Select(Reorder)) + " ]",
            _ => element.GetRawText()
        };
    }

    private static byte[] Compress(string text)
    {
        using var compressor = new Compressor(3);
        return compressor.Wrap(Encoding.UTF8.GetBytes(text)).ToArray();
    }

    private static async Task<long> CountAsync(string database, string table)
    {
        await using var connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(string database, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Every column of every observation row except ingested_at (a write-time stamp of the first insert, also unchanged).</summary>
    private static async Task<string> DumpAsync(string database)
    {
        await using var connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM codex_rate_limit_observations ORDER BY source_event_key;";
        var builder = new StringBuilder();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            for (var index = 0; index < reader.FieldCount; index++)
            {
                builder.Append(reader.IsDBNull(index) ? "∅" : Convert.ToString(reader.GetValue(index), System.Globalization.CultureInfo.InvariantCulture)).Append('|');
            }

            builder.Append('\n');
        }

        return builder.ToString();
    }

    private static async Task<string> DumpAllTextAsync(string database)
    {
        var builder = new StringBuilder();
        foreach (var table in new[] { "codex_rate_limit_observations", "codex_rate_limit_account_links", "codex_rate_limit_scan_files" })
        {
            await using var connection = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table};";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                for (var index = 0; index < reader.FieldCount; index++)
                {
                    builder.Append(reader.IsDBNull(index) ? string.Empty : Convert.ToString(reader.GetValue(index), System.Globalization.CultureInfo.InvariantCulture)).Append('|');
                }
            }
        }

        return builder.ToString();
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
