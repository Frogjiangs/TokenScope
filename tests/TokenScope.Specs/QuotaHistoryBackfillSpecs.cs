using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.IO;
using TokenScope.Core.Storage;
using TokenScope.Core.Parsing;

internal static class QuotaHistoryBackfillSpecs
{
    public static async Task RunAllAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tokenscope-quota-history", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var sessions = Path.Combine(directory, "sessions");
            var archive = Path.Combine(directory, "archived_sessions");
            Directory.CreateDirectory(sessions);
            Directory.CreateDirectory(archive);
            var source = Path.Combine(sessions, "rollout-85000000-0000-0000-0000-000000000085.jsonl");
            var archived = Path.Combine(archive, "rollout-86000000-0000-0000-0000-000000000086.jsonl");
            var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds());
            await File.WriteAllTextAsync(source, QuotaLine(at, 20) + "\n" + QuotaLine(at.AddMinutes(1), 35) + "\n");
            await File.WriteAllTextAsync(archived, QuotaLine(at.AddMinutes(2), 50) + "\n");
            var database = Path.Combine(directory, "spec.db");
            var repository = new TelemetryRepository(database);
            await repository.InitializeAsync();
            var options = new HistoryBackfillOptions { SessionsRoot = sessions, AdditionalSessionsRoots = new[] { archive }, Enabled = true, OnlyWhenIdle = false, MaxFilesPerBatch = 16, MaxBytesPerBatch = 64 * 1024 * 1024, DelayBetweenChunksMilliseconds = 0, MinimumFileAge = TimeSpan.Zero };
            var backfill = new CodexQuotaHistoryBackfill(new CodexEventParser(), repository);
            var first = await backfill.RunBatchAsync(options, true);
            var history = await repository.GetQuotaHistoryAsync(1);
            Expect(first.Complete && history.Points.Count == 3 && history.Points.Select(p => p.UsedPercent).SequenceEqual(new[] {20d,35d,50d}), "Historical rate-limit observations were omitted from the percentage curve.");
            Expect(await repository.CountAsync("token_samples") == 0, "Quota restoration manufactured token usage.");
            var repeat = await new CodexQuotaHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(options, true);
            Expect(repeat.Complete && repeat.BytesInspected == 0 && await repository.CountAsync("quota_samples") == 3, "A restart re-scanned or duplicated completed percentage history.");
            await File.AppendAllTextAsync(source, QuotaLine(at.AddMinutes(3), 65));
            var partial = await backfill.RunBatchAsync(options, true);
            Expect(!partial.Complete && await repository.CountAsync("quota_samples") == 3, "An incomplete JSONL tail was counted as a completed quota observation.");
            await File.AppendAllTextAsync(source, "\n");
            var appended = await backfill.RunBatchAsync(options, true);
            Expect(appended.Complete && await repository.CountAsync("quota_samples") == 4, "The completed append was missed by quota history backfill.");
            // A non-account/model-specific bucket must never enter account quota.
            await File.AppendAllTextAsync(source, QuotaLine(at.AddMinutes(4), 90, "gpt-model-only") + "\n");
            await backfill.RunBatchAsync(options, true);
            Expect(await repository.CountAsync("quota_samples") == 4, "Model-specific rate limits were guessed as account quota.");
            var oversized = Path.Combine(sessions, "rollout-87000000-0000-0000-0000-000000000087.jsonl");
            await File.WriteAllTextAsync(oversized, JsonSerializer.Serialize(new { type="compacted", payload=new string('x', 34 * 1024 * 1024) }) + "\n" + QuotaLine(at.AddMinutes(5), 75) + "\n");
            var bounded = options with { MaxBytesPerBatch = 17 * 1024 * 1024 };
            var firstLarge = await backfill.RunBatchAsync(bounded, true);
            Expect(!firstLarge.Complete, "A partially scanned oversized source was prematurely completed.");
            QuotaHistoryBackfillResult lastLarge = firstLarge;
            for (var index = 0; index < 4 && !lastLarge.Complete; index++)
                lastLarge = await new CodexQuotaHistoryBackfill(new CodexEventParser(), repository).RunBatchAsync(bounded, true);
            Expect(lastLarge.Complete && lastLarge.SkippedOversizedLines == 0 && await repository.CountAsync("quota_samples") == 5, "An oversized non-token record lost quota evidence or discard state across restart.");
            // Replay the same active rollouts from an archived path and from
            // the same-name decoded .zst directory, with independent cursors.
            var decoded = Path.Combine(directory, "history-decoded");
            Directory.CreateDirectory(decoded);
            File.Copy(source, Path.Combine(archive, Path.GetFileName(source)));
            File.Copy(source, Path.Combine(decoded, Path.GetFileName(source)));
            var copies = await backfill.RunBatchAsync(options with { AdditionalSessionsRoots = [archive, decoded] }, true);
            Expect(copies.Complete && copies.QuotaSamples == 0 && await repository.CountAsync("quota_samples") == 5,
                "A rollout changed quota identity when archived/decoded or inflated the insertion count.");
            // A same-length rewrite behind the committed cursor must not publish
            // contradictory observations under new event keys.
            var original = await File.ReadAllTextAsync(archived);
            await File.WriteAllTextAsync(archived, original.Replace("used_percent\":50", "used_percent\":95"));
            File.SetLastWriteTimeUtc(archived, DateTime.UtcNow);
            var rewritten = await backfill.RunBatchAsync(options, true);
            Expect(!rewritten.Complete && rewritten.SourceFailures > 0 && await repository.CountAsync("quota_samples") == 5,  $"A rewritten quota prefix bypassed continuity verification: complete={rewritten.Complete}, failures={rewritten.SourceFailures}, rows={await repository.CountAsync("quota_samples")}.");
            await CheckSemanticQuotaKeysAsync(repository, database, source, at);
            await CheckLocalBoundariesAsync(directory);
            await CheckCoincidentQuotaSourcesAsync(directory);
            await CheckQuotaHistoryMarkersAsync(directory);
            await CheckScanStatReuseAsync(directory);
            await CheckIncompleteSourceFairnessAsync(directory);
            await CheckBudgetLimitedStallFairnessAsync(directory);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, recursive: true); }
    }

    private static async Task CheckIncompleteSourceFairnessAsync(string directory)
    {
        var sessions = Directory.CreateDirectory(Path.Combine(directory, "small-batch")).FullName;
        var archive = Directory.CreateDirectory(Path.Combine(directory, "small-archive")).FullName;
        var partial = Path.Combine(archive, "rollout-88000000-0000-0000-0000-000000000088.jsonl");
        var growing = Path.Combine(archive, "rollout-89000000-0000-0000-0000-000000000089.jsonl");
        var options = new HistoryBackfillOptions
        {
            SessionsRoot = sessions, AdditionalSessionsRoots = [archive], ScheduledSweep = true,
            Enabled = true, OnlyWhenIdle = false, MaxFilesPerBatch = 1, MinimumFileAge = TimeSpan.Zero,
            DelayBetweenChunksMilliseconds = 0
        };
        var repo = new TelemetryRepository(Path.Combine(directory, "small-batch.db"));
        await repo.InitializeAsync();
        var backfill = new CodexQuotaHistoryBackfill(new CodexEventParser(), repo);
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        await File.WriteAllTextAsync(growing, QuotaLine(at, 10) + "\n");
        Expect((await backfill.RunBatchAsync(options, true)).Complete, "The first archive did not settle.");

        // An unmarked partial record sorts before any source with a committed offset.
        await File.WriteAllTextAsync(partial, QuotaLine(at.AddMinutes(1), 20));
        await File.AppendAllTextAsync(growing, QuotaLine(at.AddMinutes(2), 30) + "\n");
        var first = await backfill.RunBatchAsync(options, true);
        var next = await backfill.RunBatchAsync(options, true);
        Expect(!first.Complete && !next.Complete && first.FilesTouched <= 1 && next.FilesTouched <= 1
            && first.QuotaSamples + next.QuotaSamples == 1 && await repo.CountAsync("quota_samples") == 2
            && await repo.GetSourceContinuityMarkerAsync("quota-history", partial) is null,
            $"A partial record starved the appended quota sample: restored {first.QuotaSamples} then {next.QuotaSamples}.");

        await File.AppendAllTextAsync(partial, "\n");
        var finished = await backfill.RunBatchAsync(options, true);
        var settled = await backfill.RunBatchAsync(options, true);
        Expect(finished.Complete && finished.QuotaSamples == 1 && settled.Complete && settled.FilesTouched == 0
            && await repo.CountAsync("quota_samples") == 3 && await repo.CountAsync("token_samples") == 0,
            "Finishing a partial quota record lost or duplicated a reading.");
    }

    private static async Task CheckBudgetLimitedStallFairnessAsync(string directory)
    {
        var root = Path.Combine(directory, "budget-stall");
        var sessions = Directory.CreateDirectory(Path.Combine(root, "sessions")).FullName;
        var archive = Directory.CreateDirectory(Path.Combine(root, "archived_sessions")).FullName;
        var zSource = Path.Combine(sessions, "rollout-81000000-0000-0000-0000-000000000081.jsonl");
        var n1Source = Path.Combine(archive, "rollout-82000000-0000-0000-0000-000000000082.jsonl");
        var database = Path.Combine(root, "budget-stall.db");
        var options = new HistoryBackfillOptions
        {
            SessionsRoot = sessions, AdditionalSessionsRoots = [archive],
            Enabled = true, OnlyWhenIdle = false, MaxFilesPerBatch = 2,
            MaxBytesPerBatch = 1, ReadChunkBytes = 1, MaxLineBytes = 1,
            MinimumFileAge = TimeSpan.Zero, DelayBetweenChunksMilliseconds = 0
        }.Normalize();
        Expect(options.MaxLineBytes == 64 * 1024 && options.ReadChunkBytes == 320 * 1024
            && options.MaxBytesPerBatch == 320 * 1024,
            $"The fixture did not use the normalized minimum read bounds: line={options.MaxLineBytes}, chunk={options.ReadChunkBytes}, batch={options.MaxBytesPerBatch}.");

        var maxLineContentBytes = options.MaxLineBytes;
        var maxLineBytes = maxLineContentBytes + 1;
        var spareBytes = 32;
        var n1BatchBytes = options.MaxBytesPerBatch - spareBytes;
        var n1TailLineBytes = n1BatchBytes - 4 * maxLineBytes;
        var n1TailContentBytes = n1TailLineBytes - 1;
        Expect(n1TailContentBytes > 0 && n1TailContentBytes <= maxLineContentBytes,
            "The fixture's last N1 line did not fit the normalized line bound.");

        string PaddedLine(DateTimeOffset when, double used, int contentBytes)
        {
            var line = QuotaLine(when, used);
            var padding = contentBytes - Encoding.UTF8.GetByteCount(line);
            Expect(padding >= 0, "The fixture's padded quota line was shorter than its JSON.");
            return line + new string(' ', padding);
        }

        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds());
        var zSeed = QuotaLine(at, 10) + "\n";
        var zAppend = QuotaLine(at.AddMinutes(1), 20) + "\n";
        var zSeedBytes = Encoding.UTF8.GetByteCount(zSeed);
        var zAppendBytes = Encoding.UTF8.GetByteCount(zAppend);
        Expect(zAppendBytes > spareBytes && zAppendBytes == zSeedBytes,
            $"The fixture's Z line did not exceed the spare budget: line={zAppendBytes}, spare={spareBytes}.");

        var repository = new TelemetryRepository(database);
        await repository.InitializeAsync();
        var backfill = new CodexQuotaHistoryBackfill(new CodexEventParser(), repository);

        async Task<double[]> StoredUsedPercentsAsync()
        {
            await using var connection = new SqliteConnection($"Data Source={database}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT used_percent FROM quota_samples ORDER BY observed_at;";
            var values = new List<double>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) values.Add(reader.GetDouble(0));
            return values.ToArray();
        }

        await File.WriteAllTextAsync(zSource, zSeed);
        var seeded = await backfill.RunBatchAsync(options, true);
        Expect(seeded.Complete && seeded.BytesInspected == zSeedBytes && seeded.QuotaSamples == 1
            && await repository.CountAsync("quota_samples") == 1,
            $"The budget fixture did not seed Z: complete={seeded.Complete}, bytes={seeded.BytesInspected}, samples={seeded.QuotaSamples}.");

        // N1 sorts first while unmarked. Each of its two batches fills one
        // normalized read except for the 32-byte spare Z receives.
        var n1At = at.AddMinutes(10);
        var n1Lines = new List<string>();
        for (var batch = 0; batch < 2; batch++)
        {
            for (var index = 0; index < 4; index++)
                n1Lines.Add(PaddedLine(n1At.AddMinutes(batch * 10 + index), 31 + batch * 10 + index, maxLineContentBytes));
            n1Lines.Add(PaddedLine(n1At.AddMinutes(batch * 10 + 4), 35 + batch * 10, n1TailContentBytes));
        }
        await File.WriteAllTextAsync(n1Source, string.Join("\n", n1Lines) + "\n");
        Expect(new FileInfo(n1Source).Length == 2L * n1BatchBytes,
            "The fixture's N1 file did not contain two exact budget-filling batches.");
        await File.AppendAllTextAsync(zSource, zAppend);

        var first = await backfill.RunBatchAsync(options, true);
        var afterFirst = await StoredUsedPercentsAsync();
        Expect(!first.Complete && first.BytesInspected == n1BatchBytes && first.QuotaSamples == 5
            && afterFirst.SequenceEqual(new[] { 10d, 31d, 32d, 33d, 34d, 35d }),
            $"The first budget-limited batch did not leave Z with only {spareBytes} bytes: complete={first.Complete}, bytes={first.BytesInspected}, samples={first.QuotaSamples}, stored={string.Join(",", afterFirst)}.");

        var second = await backfill.RunBatchAsync(options, true);
        var afterSecond = await StoredUsedPercentsAsync();
        Expect(afterSecond.Contains(20d),
            $"A budget-limited zero-progress read demoted Z behind N1: first={first.BytesInspected}, second={second.BytesInspected}, samples={second.QuotaSamples}, stored={string.Join(",", afterSecond)}.");
        Expect(!second.Complete && second.BytesInspected == zAppendBytes + 4L * maxLineBytes
            && second.QuotaSamples == 5
            && afterSecond.SequenceEqual(new[] { 10d, 20d, 31d, 32d, 33d, 34d, 35d, 41d, 42d, 43d, 44d }),
            $"The next batch did not process older Z before N1: bytes={second.BytesInspected}, samples={second.QuotaSamples}, stored={string.Join(",", afterSecond)}.");

        var third = await backfill.RunBatchAsync(options, true);
        var afterThird = await StoredUsedPercentsAsync();
        Expect(third.Complete && third.BytesInspected == n1TailLineBytes && third.QuotaSamples == 1
            && await repository.CountAsync("quota_samples") == 12
            && await repository.CountAsync("token_samples") == 0
            && afterThird.SequenceEqual(new[] { 10d, 20d, 31d, 32d, 33d, 34d, 35d, 41d, 42d, 43d, 44d, 45d }),
            $"The budget fixture did not settle with every real quota observation: complete={third.Complete}, bytes={third.BytesInspected}, samples={third.QuotaSamples}, stored={string.Join(",", afterThird)}.");
    }

    // A scheduled sweep may skip a settled source on the scanner's direct stat
    // only while that stat is younger than 100 ms and nothing was read yet.
    // Appends land exactly after the scanner's stat: a prior read_metadata
    // failure makes the status clock run right there, not on a timer.
    private static async Task CheckScanStatReuseAsync(string directory)
    {
        var limit = TimeSpan.FromMilliseconds(100);
        Expect(CodexQuotaHistoryBackfill.CanReuseScanStat(true, limit - TimeSpan.FromTicks(1)),
            "A fresh, uninterrupted scan stat should be reusable.");
        Expect(!CodexQuotaHistoryBackfill.CanReuseScanStat(true, limit)
            && !CodexQuotaHistoryBackfill.CanReuseScanStat(true, limit * 2)
            && !CodexQuotaHistoryBackfill.CanReuseScanStat(true, TimeSpan.FromTicks(-1))
            && !CodexQuotaHistoryBackfill.CanReuseScanStat(false, TimeSpan.Zero),
            "A 100 ms old, negative or interrupted scan stat must force a live stat.");

        var root = Path.Combine(directory, "scan-stat-reuse");
        var sessions = Path.Combine(root, "sessions");
        var archive = Path.Combine(root, "archived_sessions");
        Directory.CreateDirectory(sessions);
        Directory.CreateDirectory(archive);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeMilliseconds());
        var active = Path.Combine(sessions, "rollout-88000001-0000-0000-0000-000000000881.jsonl");
        var settled = Path.Combine(archive, "rollout-88000002-0000-0000-0000-000000000882.jsonl");
        var added = Path.Combine(archive, "rollout-88000003-0000-0000-0000-000000000883.jsonl");
        await File.WriteAllTextAsync(active, QuotaLine(at, 10) + "\n");
        await File.WriteAllTextAsync(settled, QuotaLine(at.AddMinutes(1), 20) + "\n");

        Action? afterStat = null;
        var statuses = new SourcePathStatusRegistry(() =>
        {
            var action = afterStat;
            afterStat = null;
            action?.Invoke();
            return DateTimeOffset.UtcNow;
        });
        void AfterNextStat(string path, Action action)
        {
            statuses.RecordFailure(CodexQuotaHistoryBackfill.ContinuityScope, path, "read_metadata", new IOException("fixture"));
            afterStat = action;
        }
        var repository = new TelemetryRepository(Path.Combine(root, "scan-stat-reuse.db"));
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        var backfill = new CodexQuotaHistoryBackfill(new CodexEventParser(), repository, statuses);
        // A zero minimum age keeps a fresh append eligible, so a skipped source
        // differs from a read one. The default age would hide both alike.
        var sweep = new HistoryBackfillOptions { SessionsRoot = sessions, AdditionalSessionsRoots = new[] { archive }, Enabled = true, OnlyWhenIdle = false, ScheduledSweep = true, MaxFilesPerBatch = 16, MaxBytesPerBatch = 64 * 1024 * 1024, DelayBetweenChunksMilliseconds = 0, MinimumFileAge = TimeSpan.Zero };
        var seeded = await backfill.RunBatchAsync(sweep, true);
        Expect(seeded.Complete && await repository.CountAsync("quota_samples") == 2, "The scan-reuse fixture did not settle.");

        // Stale: the stat is older than 100 ms when the loop reaches it.
        AfterNextStat(settled, () =>
        {
            File.AppendAllText(settled, QuotaLine(at.AddMinutes(2), 30) + "\n");
            Thread.Sleep(150);
        });
        var stale = await backfill.RunBatchAsync(sweep, true);
        Expect(afterStat is null && stale.Complete && stale.QuotaSamples == 1
            && await repository.CountAsync("quota_samples") == 3,
            "A scan stat older than 100 ms hid an append from the same batch.");

        // Fresh: a skip is allowed, a completion without the append is not.
        AfterNextStat(settled, () => File.AppendAllText(settled, QuotaLine(at.AddMinutes(3), 40) + "\n"));
        var watch = Stopwatch.StartNew();
        var fresh = await backfill.RunBatchAsync(sweep, true);
        watch.Stop();
        var rows = await repository.CountAsync("quota_samples");
        Expect(afterStat is null && (fresh.Complete
                ? rows == 4 && fresh.QuotaSamples == 1
                : rows == 3 && fresh.QuotaSamples == 0 && fresh.CoveragePercent < 100),
            $"Batch-end coverage reported an unread append: complete={fresh.Complete}, rows={rows}, coverage={fresh.CoveragePercent}.");
        // Each stat is younger than the batch itself, so a batch under 100 ms
        // proves the settled source was skipped on its scan stat.
        Expect(watch.Elapsed >= limit || !fresh.Complete,
            "A fresh, uninterrupted scan stat of a settled source was not reused.");
        var caughtUp = await backfill.RunBatchAsync(sweep, true);
        Expect(caughtUp.Complete && await repository.CountAsync("quota_samples") == 4,
            "The next batch missed an append that landed after a reused scan stat.");

        // Interrupted: a new source sorts first and is read, so the settled
        // source behind it needs a live stat however young its scan stat is.
        await File.WriteAllTextAsync(added, QuotaLine(at.AddMinutes(4), 50) + "\n");
        AfterNextStat(settled, () => File.AppendAllText(settled, QuotaLine(at.AddMinutes(5), 60) + "\n"));
        var interrupted = await backfill.RunBatchAsync(sweep, true);
        Expect(afterStat is null && interrupted.Complete && interrupted.QuotaSamples == 2
            && await repository.CountAsync("quota_samples") == 6,
            "A scan stat was reused after this batch had already read a source.");

        // Owned and parked: the wakeup check needs a live stat. Only the time
        // changes, so batch-end discovery (length only) cannot requeue it.
        var lane = repository.ActiveQuota;
        var length = new FileInfo(active).Length;
        lane.Record(new FileInfo(active), new ActiveFileProgress(length, length, "incomplete_tail"), identity: "spec-identity");
        Expect(lane.IsParked(active) && !lane.HasWork, "The owned fixture was not parked without work.");
        AfterNextStat(active, () => File.SetLastWriteTimeUtc(active, new FileInfo(active).LastWriteTimeUtc.AddSeconds(-30)));
        await backfill.RunBatchAsync(sweep, true);
        Expect(afterStat is null && lane.HasWork, "An owned parked source was compared with a reused scan stat.");
    }

    private static async Task CheckLocalBoundariesAsync(string directory)
    {
        var repository = new TelemetryRepository(Path.Combine(directory, "boundaries.db"));
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        var now = DateTimeOffset.UtcNow;
        var target = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 30, TimeSpan.Zero).AddDays(-2);
        var next = target.AddDays(7);
        var batch = new List<QuotaSampleWrite>();
        void Add(string name, DateTimeOffset at, double used, DateTimeOffset? reset,
            int minutes = 10080, string plan = "pro", string source = QuotaSources.CodexLocalJsonl) =>
            batch.Add(new($"sample-{batch.Count}", "codex", "rollout", at,
                new QuotaWindow(name, used, minutes, reset, plan, ProvenanceGrade.OfficialLive)
                    { Source = source, FetchedAt = at }));

        // Reverse insertion order, a reset within one minute and enough
        // observations to force display decimation on the API.
        Add("primary", target.AddSeconds(20), 3, next);
        Add("primary", target.AddSeconds(1), 2, next);
        for (var i = 0; i < 1_710; i++)
            Add("primary", target.AddSeconds(-2).AddMinutes(-i), 73, target);

        // S11: the targets jump by five weeks, then advance by one.
        Add("secondary", target.AddDays(-36), 9, target.AddDays(-35));
        Add("secondary", target.AddDays(-5), 0, target);
        Add("secondary", target.AddHours(-3), 71, target);
        Add("secondary", target.AddHours(6), 0, next);

        var pre = target.AddMinutes(-1);
        var post = target.AddMinutes(1);
        foreach (var name in new[] { "plan", "jitter", "late", "no-drop", "different-size", "missing",
                     "early", "backwards", "island", "same-time", "mixed", "scheduled" })
            Add(name, pre, 75, target);
        Add("plan", post, 0, next, plan: "other");
        Add("jitter", post, 0, target.AddMinutes(3));
        Add("late", target.AddSeconds(1), 76, target);
        Add("late", post, 0, next);
        Add("no-drop", post, 75, next);
        Add("different-size", post, 0, next, minutes: 300);
        Add("missing", post, 0, null);
        Add("early", target.AddSeconds(-1), 0, next);
        Add("backwards", post, 0, target.AddDays(-7));
        Add("island", post, 0, next);
        Add("island", post.AddSeconds(3), 75, target);
        Add("same-time", post, 0, next);
        Add("same-time", post, 75, target);
        Add("mixed", post, 0, next, source: QuotaSources.CodexAppServerV2);
        Add("gap", target.AddDays(-6), 8, target);
        Add("gap", target.AddHours(25), 0, next);
        await repository.CommitCollectorBatchAsync([], batch, null, null, null,
            new CollectorCheckpoint("boundary.jsonl", 1, 1, now, null, now),
            new SourceContinuityMarker("collector", "boundary.jsonl", 1, "test-fingerprint", now));
        var history = await repository.GetQuotaHistoryAsync(60);
        Expect(history.ResetEvents.Count == 0 && history.LocalBoundaries.Count == 2
            && history.Points.Count(p => p.BreakBefore) == 2
            && history.Points.All(p => p.SeriesKey is null)
            && await repository.CountAsync("quota_samples") == batch.Count,
            "Missing, contradictory or planned windows were counted, or the local projection changed the ledger.");
        var primary = history.Points.Where(p => p.WindowName == "primary").ToArray();
        Expect(primary.Length == TelemetryRepository.MaximumQuotaHistoryPointsPerWindow
            && primary[^3].ObservedAt == target.AddSeconds(-2) && primary[^2].BreakBefore
            && primary[^2].ObservedAt == target.AddSeconds(1) && primary[^1].UsedPercent == 3
            && history.LocalBoundaries[0] == new QuotaLocalBoundary(target.AddSeconds(1),
                target.AddSeconds(-2), "primary", 73, 2, target, next)
            && history.LocalBoundaries[1] == new QuotaLocalBoundary(target.AddHours(6),
                target.AddHours(-3), "secondary", 71, 0, target, next),
            "An observed target advance and drop lost its first post-boundary reading, before value or break.");
    }

    private static async Task CheckCoincidentQuotaSourcesAsync(string directory)
    {
        var now = DateTimeOffset.UtcNow;
        var target = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 30, TimeSpan.Zero).AddDays(-2);
        var next = target.AddDays(7);
        var pre = target.AddSeconds(-2);
        var post = target.AddSeconds(1);
        var copies = new List<QuotaSampleWrite>();
        var scoped = new List<QuotaSampleEnvelopeV12>();
        var serial = 0;
        QuotaSampleWrite Row(string name, DateTimeOffset at, double used, DateTimeOffset reset,
            string source = QuotaSources.CodexLocalJsonl, int? minutes = 10080, string? plan = "pro") =>
            new($"tie-{serial++}", "codex", source == QuotaSources.CodexLocalJsonl ? $"session-{serial}" : null,
                at, new QuotaWindow(name, used, minutes, reset, plan, ProvenanceGrade.OfficialLive)
                    { Source = source, FetchedAt = at });
        void Poll(string name, DateTimeOffset at, double used, DateTimeOffset reset, char account) =>
            scoped.Add(TelemetryRepository.CreateQuotaEnvelopeV12(
                Row(name, at, used, reset, QuotaSources.CodexAppServerV2),
                new QuotaAccountScopeV12(new string(account, 64), TelemetryRepository.AccountReadEmailScopeSourceV12)));

        foreach (var name in new[] { "primary", "secondary", "same-time-scopes", "switch", "duration",
                     "plan", "used", "different-target", "no-local-duration", "pre-conflict", "island" })
        {
            copies.Add(Row(name, pre, 82, target));
            copies.Add(Row(name, post, 7, next, minutes: name == "no-local-duration" ? null : 10080));
        }
        const string app = QuotaSources.CodexAppServerV2;
        // Multiple physical copies at the first reading in the new window,
        // followed by a later minute representative. The JSONL anchor survives.
        copies.Add(Row("primary", post, 7, next));
        copies.Add(Row("primary", post.AddSeconds(4), 8, next));
        Poll("primary", pre, 82, target, 'a');
        Poll("primary", post, 7, next, 'a');
        Poll("primary", post.AddSeconds(4), 8, next, 'a');
        copies.Add(Row("secondary", post, 7, next, app, null, null));
        copies.Add(Row("secondary", post, 7, next, app, plan: " PRO "));
        // A contradictory reading can sort before or after the agreement.
        // It must invalidate the whole instant even if hidden by minute rank.
        copies.Add(Row("duration", post, 7, next, app, 300));
        copies.Add(Row("duration", post.AddSeconds(5), 8, next, app));
        copies.Add(Row("plan", post, 7, next, app, plan: "other"));
        copies.Add(Row("plan", post, 7, next, app, plan: null));
        copies.Add(Row("used", post, 8, next, app));
        copies.Add(Row("used", post, 7, next, app));
        copies.Add(Row("different-target", post, 7, next.AddSeconds(1), app));
        copies.Add(Row("no-local-duration", post, 7, next, app));
        copies.Add(Row("pre-conflict", pre, 81, target, app));
        copies.Add(Row("island", post, 7, next, app));
        copies.Add(Row("island", post.AddSeconds(2), 82, target));
        Poll("same-time-scopes", post, 7, next, 'a');
        Poll("same-time-scopes", post, 7, next, 'b');
        Poll("switch", pre, 82, target, 'a');
        Poll("switch", post, 7, next, 'b');

        foreach (var reverse in new[] { false, true })
        {
            var repository = new TelemetryRepository(Path.Combine(directory, $"ties-{reverse}.db"));
            await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
            if (reverse) await repository.StoreQuotaSamplesV12Async(scoped);
            await repository.CommitCollectorBatchAsync([], reverse ? copies.AsEnumerable().Reverse().ToArray() : copies,
                null, null, null, new CollectorCheckpoint("ties.jsonl", 1, 1, now, null, now),
                new SourceContinuityMarker("collector", "ties.jsonl", 1, "tie-test", now));
            if (!reverse) await repository.StoreQuotaSamplesV12Async(scoped);
            var history = await repository.GetQuotaHistoryAsync(60);
            var local = history.Points.Where(p => p.Source == QuotaSources.CodexLocalJsonl && p.BreakBefore).ToArray();
            Expect(history.LocalBoundaries.Count == 2 && local.Length == 2 && history.ResetEvents.Count == 0
                && await repository.CountAsync("quota_samples") == copies.Count + scoped.Count,
                $"Coincident evidence lost, double counted or promoted: {string.Join(",", history.LocalBoundaries.Select(e => e.WindowName))}.");
            foreach (var name in new[] { "primary", "secondary" })
                Expect(history.LocalBoundaries.Contains(new QuotaLocalBoundary(post, pre, name, 82, 7, target, next))
                    && local.Single(p => p.WindowName == name) is { SeriesKey: null, UsedPercent: 7 } p
                    && p.ObservedAt == post && history.Points.Any(x => x.WindowName == name && x.Source == app),
                    "An equal poll must not replace a local anchor or transfer its scope.");
        }
    }

    private static async Task CheckSemanticQuotaKeysAsync(TelemetryRepository repository, string database,
        string source, DateTimeOffset at)
    {
        const string session = "85000000-0000-0000-0000-000000000085";
        var parsed = new CodexEventParser().Parse(source, QuotaLine(at, 20), false)!;
        var quota = parsed.PrimaryQuota!;
        await repository.InsertQuotaSampleAsync("new-path", "codex", session, at.AddTicks(9_999), quota);
        await repository.CommitCollectorBatchAsync([], [
                new QuotaSampleWrite("new-live-path", "codex", session, at, quota)
            ], null, null, null, new CollectorCheckpoint(source, 1, 1, at, null, at),
            new SourceContinuityMarker("collector", source, 1, "test-fingerprint", at));
        Expect(await repository.CountAsync("quota_samples") == 5,
            "A direct or batched live write duplicated an existing millisecond.");

        await repository.InsertQuotaSampleAsync("other-session", "codex", "other", at, quota);
        await repository.InsertQuotaSampleAsync("other-window", "codex", session, at, quota with { WindowName = "secondary" });
        await repository.InsertQuotaSampleAsync("other-value", "codex", session, at, quota with { UsedPercent = 21 });
        await repository.InsertQuotaSampleAsync("other-reset", "codex", session, at, quota with { ResetsAt = at.AddDays(9) });
        await repository.InsertQuotaSampleAsync("other-time", "codex", session, at.AddMilliseconds(1), quota);
        await repository.InsertQuotaSampleAsync("other-source", "codex", session, at, quota with { Source = QuotaSources.CodexAppServerV2 });
        Expect(await repository.CountAsync("quota_samples") == 11, "Distinct quota observations were collapsed.");

        // Historical copies remain physical audit rows. Simulate one original
        // and one accepted copy on a private fixture, never on a real ledger.
        await using var db = new SqliteConnection($"Data Source={database}");
        await db.OpenAsync();
        await using var seed = db.CreateCommand();
        seed.CommandText = """
            INSERT INTO quota_samples
                (event_key,provider,session_id,observed_at,window_name,used_percent,window_minutes,
                 resets_at,plan_type,provenance,source,fetched_at,quality_epoch)
            SELECT 'old-copy',provider,session_id,observed_at,window_name,used_percent,window_minutes,
                   resets_at,plan_type,provenance,source,fetched_at,quality_epoch
            FROM quota_samples WHERE event_key=$key;
            UPDATE quota_sample_admissions SET admission_state='accepted', reason_code='legacy_current_v12'
            WHERE event_key='old-copy';
            """;
        seed.Parameters.AddWithValue("$key", parsed.EventKey);
        await seed.ExecuteNonQueryAsync();
        await using var count = db.CreateCommand();
        count.CommandText = $"SELECT COUNT(*) FROM ({TelemetryRepository.BuildQuotaSeriesRowsSql()})";
        Expect(Convert.ToInt64(await count.ExecuteScalarAsync()) == 11 && await repository.CountAsync("quota_samples") == 12,
            "Historical duplicates either entered the quota series or were removed from the raw ledger.");
    }

    private static async Task CheckQuotaHistoryMarkersAsync(string directory)
    {
        var root = Path.Combine(directory, "synthetic-marker-paths");
        var upper = Path.Combine(root, "Synthetic-Rollout.JSONL");
        var lower = Path.Combine(root, "synthetic-rollout.jsonl");
        var mixed = Path.Combine(root, "mixed-discards.jsonl");
        var expired = Path.Combine(root, "expired-epoch.jsonl");
        var unrelated = Path.Combine(root, "unrelated.jsonl");
        var database = Path.Combine(directory, "quota-markers-synthetic.db");
        var repository = new TelemetryRepository(database);
        await repository.InitializeAsync(runAccountingQualityDiagnostic: false);
        var now = DateTimeOffset.UtcNow;
        SourceContinuityMarker Marker(string scope, string path, long offset) =>
            new(scope, path, offset, $"synthetic-fp-{offset}", now);
        foreach (var marker in new[] {
                     Marker(CodexQuotaHistoryBackfill.ContinuityScope, upper, 10),
                     Marker(CodexQuotaHistoryBackfill.ContinuityScope, lower, 20),
                     Marker("collector", lower, 21),
                     Marker(CodexQuotaHistoryBackfill.ContinuityScope, mixed, 30),
                     Marker(CodexQuotaHistoryBackfill.DiscardScope, mixed, 31),
                     Marker(CodexQuotaHistoryBackfill.NonTokenDiscardScope, mixed, 32),
                     Marker(CodexQuotaHistoryBackfill.ContinuityScope, expired, 40),
                     Marker(CodexQuotaHistoryBackfill.DiscardScope, expired, 41),
                     Marker(CodexQuotaHistoryBackfill.ContinuityScope, unrelated, 50),
                     Marker("collector", upper, 51) })
            await repository.UpsertSourceContinuityMarkerAsync(marker);
        await using (var db = new SqliteConnection($"Data Source={database}"))
        {
            await db.OpenAsync();
            await using var expire = db.CreateCommand();
            expire.CommandText = "UPDATE source_continuity_markers SET quality_epoch = $epoch WHERE source_path = $path;";
            expire.Parameters.AddWithValue("$epoch", TelemetryRepository.CurrentQualityEpoch - 1);
            expire.Parameters.AddWithValue("$path", expired);
            Expect(await expire.ExecuteNonQueryAsync() == 2, "Synthetic expired-epoch markers were not seeded.");
        }
        var scopes = new[] {
            CodexQuotaHistoryBackfill.ContinuityScope,
            CodexQuotaHistoryBackfill.DiscardScope,
            CodexQuotaHistoryBackfill.NonTokenDiscardScope };
        async Task CheckAsync(IReadOnlySet<string> paths, int expectedCount)
        {
            var actual = await repository.GetQuotaHistoryMarkersAsync(paths);
            var gold = new Dictionary<(string Scope, string Path), SourceContinuityMarker>();
            foreach (var path in paths)
                foreach (var scope in scopes)
                    if (await repository.GetSourceContinuityMarkerAsync(scope, path) is { } marker)
                        gold[(scope, path)] = marker;
            Expect(actual.Count == expectedCount && actual.Count == gold.Count
                && gold.All(pair => actual.TryGetValue(pair.Key, out var value) && value == pair.Value)
                && actual.Keys.All(key => paths.Contains(key.Path) && scopes.Contains(key.Scope)),
                $"Quota markers diverged from per-path markers: actual={actual.Count}, expected={expectedCount}, gold={gold.Count}.");
        }
        await CheckAsync(new HashSet<string>(StringComparer.Ordinal) { upper, lower, mixed, expired }, 5);
        await CheckAsync(new HashSet<string>(StringComparer.Ordinal) { upper }, 1);
        await CheckAsync(new HashSet<string>(StringComparer.Ordinal), 0);
    }

    private static string QuotaLine(DateTimeOffset at, double used, string? limitId = null) => JsonSerializer.Serialize(new { timestamp=at.ToString("O"), type="event_msg", payload=new { type="token_count", info=(object?)null, rate_limits=new { limit_id=limitId, primary=new { used_percent=used, window_minutes=10080, resets_at=at.AddDays(2).ToUnixTimeSeconds() }, plan_type="pro" } } });
    private static void Expect(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
