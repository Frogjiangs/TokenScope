using System.Text;
using System.Text.Json;
using TokenScope.Core.Domain;
using TokenScope.Core.History;
using TokenScope.Core.Hosting;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

// Cold history sources whose last record has no newline yet. A sweep that can only see the same
// unterminated bytes again has nothing to replay: it must not count a touched file or inspected
// bytes (the App resets the sweep back-off and announces a data change for either), rewrite the
// durable checkpoint or advance the snapshot revision. Any real change to those bytes must still
// be read, and a completed record must be counted exactly once.
internal static class QuietTailSpecs
{
    private const string AppendedSessionId = "e2600000-0000-0000-0000-000000000261";
    private const string OversizedSessionId = "e2600000-0000-0000-0000-000000000262";
    private const string MovedSessionId = "e2600000-0000-0000-0000-000000000263";

    private sealed record Observed(
        HistoryBackfillCheckpoint? Checkpoint,
        SourceContinuityMarker? Marker,
        long Samples,
        long ExactTotal,
        long BackfillRevision);

    public static async Task UnchangedTailIsNotReplayedAsync()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var (sessions, archived) = CreateRoots(directory);
            var source = Path.Combine(archived, $"rollout-2026-12-20T00-00-00-{AppendedSessionId}.jsonl");
            var started = DateTimeOffset.UtcNow.AddHours(-2);
            var prefix = SessionMeta(started, AppendedSessionId) + "\n"
                         + TokenLine(started.AddMinutes(1), 100) + "\n";
            // The writer stopped inside the second record; a same-length rewrite changes its value.
            var cut = TokenLine(started.AddMinutes(2), 160)[..^1];
            var rewrittenCut = TokenLine(started.AddMinutes(2), 170)[..^1];
            Expect(
                Encoding.UTF8.GetByteCount(cut) == Encoding.UTF8.GetByteCount(rewrittenCut),
                "The rewrite fixture changed the tail length.");
            await File.WriteAllTextAsync(source, prefix + cut);
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddMinutes(-30));
            var length = new FileInfo(source).Length;
            long tail = Encoding.UTF8.GetByteCount(cut);

            var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
            await repository.InitializeAsync();
            var revisions = new SnapshotRevisionTracker();
            repository.SnapshotRevisions = revisions;
            var options = Options(sessions, archived);
            var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);

            var first = await backfill.RunBatchAsync(options, isSystemIdle: true);
            var opened = await ObserveAsync(repository, revisions, source);
            Expect(
                opened.Checkpoint is { State: "paused", PendingReason: "incomplete_tail", TokenEvents: 1 } checkpoint
                && checkpoint.ByteOffset == length - tail
                && opened.Marker?.ByteOffset == length - tail
                && opened.Samples == 1
                && opened.ExactTotal == 100,
                $"The first read did not record the unterminated record: {Describe(first)}; {opened}.");

            var quiet = await backfill.RunBatchAsync(options, isSystemIdle: true);
            var afterQuiet = await ObserveAsync(repository, revisions, source);
            Expect(
                first.BytesInspected == length
                && IsIdle(quiet)
                && quiet.Status == HistoryBackfillBatchStatus.NoEligibleFiles
                && string.Equals(quiet.NextSourcePath, source, StringComparison.OrdinalIgnoreCase)
                && afterQuiet == opened
                && !ResetsSweepBackoff(quiet),
                "An unchanged unterminated record was treated as work again: "
                + $"first batch read {first.BytesInspected} of {length} bytes (tail {tail}); "
                + $"second batch {Describe(quiet)}; "
                + $"checkpoint rewritten={afterQuiet.Checkpoint != opened.Checkpoint} "
                + $"(updated {opened.Checkpoint?.UpdatedAt:O} -> {afterQuiet.Checkpoint?.UpdatedAt:O}); "
                + $"marker rewritten={afterQuiet.Marker != opened.Marker}; "
                + $"backfill revision {opened.BackfillRevision} -> {afterQuiet.BackfillRevision}; "
                + $"sweep back-off reset={ResetsSweepBackoff(quiet)}.");

            // Ordinary active turns must not clear the cache. A requested check
            // routed to that same lane must survive until its cold turn.
            var active = options with { ActiveLane = true, ScheduledSweep = false };
            await backfill.RunBatchAsync(active, isSystemIdle: true);
            Expect(IsIdle(await backfill.RunBatchAsync(options, true)), "An automatic active turn discarded quiet tails.");
            await backfill.RunBatchAsync(active with { RecheckQuietTails = true }, true);
            var once = await backfill.RunBatchAsync(options, true);
            Expect(once.FilesTouched == 1 && once.BytesInspected == tail &&
                IsIdle(await backfill.RunBatchAsync(options, true)) &&
                await ObserveAsync(repository, revisions, source) == opened,
                "An active turn dropped the user's recheck or repeated it on later sweeps.");

            // A manual scan must still inspect the tail. It must not rewrite the cursor.
            var manual = await backfill.RunBatchAsync(options with { ScheduledSweep = false }, isSystemIdle: true);
            Expect(manual.FilesTouched == 1 && manual.BytesInspected == tail
                && await ObserveAsync(repository, revisions, source) == opened,
                $"An explicit recheck skipped the tail or rewrote unchanged progress: {Describe(manual)}.");

            // A restart has no memory of the last read: it checks the tail once, honestly counted,
            // but finds nothing new to write.
            var restarted = new CodexHistoryBackfill(new CodexEventParser(), repository);
            var reopened = await restarted.RunBatchAsync(options, isSystemIdle: true);
            var afterRestart = await ObserveAsync(repository, revisions, source);
            var quietAfterRestart = await restarted.RunBatchAsync(options, isSystemIdle: true);
            Expect(
                reopened.FilesTouched == 1
                && reopened.BytesInspected == tail
                && reopened.TokenEvents == 0
                && afterRestart == opened
                && IsIdle(quietAfterRestart),
                $"A restart did not check the tail once without rewriting it: restart {Describe(reopened)}; "
                + $"next {Describe(quietAfterRestart)}; {afterRestart}.");

            // Same length and last-write time, new content: still a new generation of the file.
            var stamp = File.GetLastWriteTimeUtc(source);
            await File.WriteAllTextAsync(source, prefix + rewrittenCut);
            File.SetLastWriteTimeUtc(source, stamp);
            Expect(
                new FileInfo(source).Length == length && File.GetLastWriteTimeUtc(source) == stamp,
                "The in-place rewrite fixture did not keep length and last-write time.");
            var rewritten = await restarted.RunBatchAsync(options, isSystemIdle: true);
            var afterRewrite = await ObserveAsync(repository, revisions, source);
            var quietAfterRewrite = await restarted.RunBatchAsync(options, isSystemIdle: true);
            Expect(
                rewritten.FilesTouched == 1
                && rewritten.BytesInspected == tail
                && afterRewrite == opened
                && IsIdle(quietAfterRewrite),
                $"A same-length, same-time rewrite was not read again: {Describe(rewritten)}; "
                + $"next {Describe(quietAfterRewrite)}; {afterRewrite}.");

            // The newline arrives: the rewritten record is counted at once, and only once.
            await File.AppendAllTextAsync(source, "}\n");
            var completed = await restarted.RunBatchAsync(options, isSystemIdle: true);
            var afterComplete = await ObserveAsync(repository, revisions, source);
            var settled = await restarted.RunBatchAsync(options, isSystemIdle: true);
            var afterSettled = await ObserveAsync(repository, revisions, source);
            Expect(
                afterComplete.Checkpoint is { State: "complete", TokenEvents: 2 } done
                && done.ByteOffset == length + 2
                && afterComplete.Samples == 2
                && afterComplete.ExactTotal == 170
                && completed.FilesCompleted == 1
                && IsIdle(settled)
                && afterSettled == afterComplete,
                $"The completed record was not counted exactly once: {Describe(completed)}; "
                + $"next {Describe(settled)}; {afterComplete}; then {afterSettled}.");
        }
        finally
        {
            ClearPoolsAndDelete(directory);
        }
    }

    public static async Task OversizedTailAtEndOfFileWaitsAsync()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var (sessions, archived) = CreateRoots(directory);
            var source = Path.Combine(archived, $"rollout-2026-12-20T00-10-00-{OversizedSessionId}.jsonl");
            var started = DateTimeOffset.UtcNow.AddHours(-2);
            await File.WriteAllTextAsync(
                source,
                SessionMeta(started, OversizedSessionId) + "\n"
                + TokenLine(started.AddMinutes(1), 100) + "\n"
                + new string('z', 70 * 1024));
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddMinutes(-30));
            var length = new FileInfo(source).Length;

            var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
            await repository.InitializeAsync();
            var revisions = new SnapshotRevisionTracker();
            repository.SnapshotRevisions = revisions;
            var options = Options(sessions, archived) with { MaxLineBytes = 64 * 1024 };
            var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);

            var first = await backfill.RunBatchAsync(options, isSystemIdle: true);
            var opened = await ObserveAsync(repository, revisions, source);
            Expect(
                opened.Checkpoint is { State: "paused", PendingReason: "oversized_line", TokenEvents: 1 } checkpoint
                && checkpoint.ByteOffset == length
                && first.BytesInspected == length,
                $"The oversized tail fixture did not pause at end of file: {Describe(first)}; {opened}.");

            var quiet = await backfill.RunBatchAsync(options, isSystemIdle: true);
            var afterQuiet = await ObserveAsync(repository, revisions, source);
            Expect(
                IsIdle(quiet)
                && quiet.Status == HistoryBackfillBatchStatus.NoEligibleFiles
                && string.Equals(quiet.NextSourcePath, source, StringComparison.OrdinalIgnoreCase)
                && afterQuiet == opened
                && !ResetsSweepBackoff(quiet),
                $"An oversized record cut at end of file was treated as work again: {Describe(quiet)}; "
                + $"state unchanged={afterQuiet == opened}; sweep back-off reset={ResetsSweepBackoff(quiet)}.");

            var restarted = new CodexHistoryBackfill(new CodexEventParser(), repository);
            var reopened = await restarted.RunBatchAsync(options, isSystemIdle: true);
            var afterRestart = await ObserveAsync(repository, revisions, source);
            var quietAfterRestart = await restarted.RunBatchAsync(options, isSystemIdle: true);
            Expect(
                reopened.FilesTouched == 1
                && reopened.BytesInspected == 0
                && afterRestart == opened
                && IsIdle(quietAfterRestart),
                $"A restart did not settle the oversized tail after one check: {Describe(reopened)}; "
                + $"next {Describe(quietAfterRestart)}; {afterRestart}.");

            await File.AppendAllTextAsync(source, "\n" + TokenLine(started.AddMinutes(3), 130) + "\n");
            var grown = new FileInfo(source).Length;
            var resumed = await restarted.RunBatchAsync(options, isSystemIdle: true);
            var afterResume = await ObserveAsync(repository, revisions, source);
            var settled = await restarted.RunBatchAsync(options, isSystemIdle: true);
            Expect(
                afterResume.Checkpoint is { State: "complete", TokenEvents: 2, SkippedOversizedLines: 1 } done
                && done.ByteOffset == grown
                && resumed.FilesCompleted == 1
                && IsIdle(settled),
                $"The oversized record did not finish once its newline arrived: {Describe(resumed)}; "
                + $"next {Describe(settled)}; {afterResume}.");
        }
        finally
        {
            ClearPoolsAndDelete(directory);
        }
    }

    public static async Task MovedRestoredAndShortenedTailsAreRecheckedAsync()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var (sessions, archived) = CreateRoots(directory);
            var source = Path.Combine(archived, $"rollout-2026-12-20T00-20-00-{MovedSessionId}.jsonl");
            var started = DateTimeOffset.UtcNow.AddHours(-2);
            var cut = TokenLine(started.AddMinutes(2), 160)[..^1];
            await File.WriteAllTextAsync(
                source,
                SessionMeta(started, MovedSessionId) + "\n"
                + TokenLine(started.AddMinutes(1), 100) + "\n"
                + cut);
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddMinutes(-30));
            long tail = Encoding.UTF8.GetByteCount(cut);

            var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
            await repository.InitializeAsync();
            var revisions = new SnapshotRevisionTracker();
            repository.SnapshotRevisions = revisions;
            var options = Options(sessions, archived);
            var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);

            await backfill.RunBatchAsync(options, isSystemIdle: true);
            var opened = await ObserveAsync(repository, revisions, source);
            var quiet = await backfill.RunBatchAsync(options, isSystemIdle: true);
            Expect(
                opened.Checkpoint is { State: "paused", PendingReason: "incomplete_tail" }
                && IsIdle(quiet)
                && await ObserveAsync(repository, revisions, source) == opened,
                $"The unterminated record was treated as work again: {Describe(quiet)}; {opened}.");

            var bytes = await File.ReadAllBytesAsync(source);
            var stamp = File.GetLastWriteTimeUtc(source);
            File.Move(source, Path.Combine(directory, "moved-away.jsonl"));
            var missing = await backfill.RunBatchAsync(options, isSystemIdle: true);
            var whileMissing = await ObserveAsync(repository, revisions, source);
            Expect(
                IsIdle(missing) && whileMissing == opened,
                $"A source that left the roots was read or lost its checkpoint: {Describe(missing)}; {whileMissing}.");

            // Restored from a copy: same bytes, length and last-write time, but a different file.
            await File.WriteAllBytesAsync(source, bytes);
            File.SetLastWriteTimeUtc(source, stamp);
            var restored = await backfill.RunBatchAsync(options, isSystemIdle: true);
            var afterRestore = await ObserveAsync(repository, revisions, source);
            var settled = await backfill.RunBatchAsync(options, isSystemIdle: true);
            Expect(
                restored.FilesTouched == 1
                && restored.BytesInspected == tail
                && afterRestore == opened
                && IsIdle(settled),
                $"A restored copy was not checked once without rewriting progress: {Describe(restored)}; "
                + $"next {Describe(settled)}; {afterRestore}.");

            // Shortened inside the verified prefix, as a rotation or truncation would leave it.
            await File.WriteAllBytesAsync(source, bytes[..(int)(opened.Checkpoint!.ByteOffset - 10)]);
            var shortened = await backfill.RunBatchAsync(options, isSystemIdle: true);
            var afterShort = await ObserveAsync(repository, revisions, source);
            Expect(
                afterShort.Checkpoint is { State: "invalidated", PendingReason: "source_truncated" }
                && afterShort.ExactTotal == 100
                && afterShort.Samples == 1,
                $"A shortened quiet source did not fail closed: {Describe(shortened)}; {afterShort}.");
        }
        finally
        {
            ClearPoolsAndDelete(directory);
        }
    }

    private static (string Sessions, string Archived) CreateRoots(string directory)
    {
        var sessions = Directory.CreateDirectory(Path.Combine(directory, "sessions")).FullName;
        var archived = Directory.CreateDirectory(Path.Combine(directory, "archived_sessions")).FullName;
        return (sessions, archived);
    }

    // The archive is not an active path, so these sources stay with the scheduled cold sweep.
    private static HistoryBackfillOptions Options(string sessions, string archived) =>
        new()
        {
            SessionsRoot = sessions,
            AdditionalSessionsRoots = new[] { archived },
            Enabled = true,
            OnlyWhenIdle = false,
            ScheduledSweep = true,
            MinimumFileAge = TimeSpan.Zero,
            DelayBetweenChunksMilliseconds = 0
        };

    private static async Task<Observed> ObserveAsync(
        TelemetryRepository repository,
        SnapshotRevisionTracker revisions,
        string source)
    {
        var checkpoints = await repository.GetHistoryBackfillCheckpointsAsync();
        return new Observed(
            checkpoints.GetValueOrDefault(source),
            await repository.GetSourceContinuityMarkerAsync("history", source),
            await repository.CountAsync("token_samples"),
            (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens),
            revisions.Capture().InputRevisions.Backfill);
    }

    private static bool IsIdle(HistoryBackfillBatchResult result) =>
        result.FilesTouched == 0
        && result.BytesInspected == 0
        && result.FilesCompleted == 0
        && result.TokenEvents == 0
        && result.ExactSamplesWritten == 0;

    // Mirrors App.RecordPacedSweep and App.HasHistoryBackfillDataChanges for a sweep turn:
    // any of these counters resets the sweep back-off and announces an external data change.
    private static bool ResetsSweepBackoff(HistoryBackfillBatchResult result)
    {
        var pacer = new HistorySweepPacer();
        var clock = TimeSpan.FromHours(1);
        pacer.Record(clock, madeProgress: false);
        pacer.Record(
            clock,
            result.FilesTouched > 0 || result.BytesInspected > 0 || result.FilesCompleted > 0
            || result.TokenEvents > 0 || result.ExactSamplesWritten > 0);
        return pacer.Remaining(clock, sourcesActive: false) == TimeSpan.Zero;
    }

    private static string Describe(HistoryBackfillBatchResult result) =>
        $"status={result.Status} files={result.FilesTouched} bytes={result.BytesInspected} "
        + $"completed={result.FilesCompleted} tokens={result.TokenEvents} exact={result.ExactSamplesWritten} "
        + $"next={Path.GetFileName(result.NextSourcePath ?? "-")}";

    private static string SessionMeta(DateTimeOffset timestamp, string sessionId) =>
        JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type = "session_meta",
                payload = new { id = sessionId, cwd = @"C:\fixture", cli_version = "spec" }
            });

    private static string TokenLine(DateTimeOffset timestamp, long total)
    {
        var usage = new
        {
            input_tokens = total,
            cached_input_tokens = 0L,
            cache_write_input_tokens = 0L,
            output_tokens = 0L,
            reasoning_output_tokens = 0L,
            total_tokens = total
        };
        return JsonSerializer.Serialize(
            new
            {
                timestamp = timestamp.ToString("O"),
                type = "event_msg",
                payload = new
                {
                    type = "token_count",
                    info = new
                    {
                        last_token_usage = usage,
                        total_token_usage = usage,
                        model_context_window = 258400
                    }
                }
            });
    }

    private static string CreateTemporaryDirectory() =>
        Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "tokenscope-history-specs", Guid.NewGuid().ToString("N"))).FullName;

    private static void ClearPoolsAndDelete(string directory)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
