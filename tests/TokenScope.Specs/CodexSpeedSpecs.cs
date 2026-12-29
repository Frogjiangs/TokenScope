using System.IO.Compression;
using System.Text.Json;
using TokenScope.Core.Collectors;

internal static class CodexSpeedSpecs
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "tokenscope-speed-" + Guid.NewGuid().ToString("N"));
        var sessions = Path.Combine(root, "sessions");
        var archive = Path.Combine(root, "archived_sessions");
        Directory.CreateDirectory(sessions);
        Directory.CreateDirectory(archive);
        try
        {
            var at = DateTimeOffset.UtcNow.AddMinutes(-2);
            const string session = "7b9e54d0-bf2f-482f-b73e-ab847ff4f80f";
            var active = Path.Combine(sessions, $"rollout-{session}.jsonl");
            await File.WriteAllLinesAsync(active, new[]
            {
                Line(at, "session_meta", new { id = session, subagent_history_start_ordinal = 3 }, 0),
                Line(at.AddSeconds(1), "event_msg", new { type = "task_started" }, 1),
                Usage(at.AddSeconds(2), "inherited", 300, 2),
                Line(at.AddSeconds(3), "turn_context", new { model = "gpt-6.2-sol" }, 3),
                Line(at.AddSeconds(4), "event_msg", new { type = "task_started" }, 4),
                Usage(at.AddSeconds(6), "first", 100, 5),
                Line(at.AddSeconds(7), "event_msg", new { type = "token_count", info = new
                    { total_token_usage = new { output_tokens = 100, total_tokens = 200 },
                      last_token_usage = new { output_tokens = 100 } } }, 6),
                Usage(at.AddSeconds(9), "missing-start", 500, 7),
                Line(at.AddSeconds(10), "response_item", new { type = "function_call_output" }, 8)
            });
            var archived = Path.Combine(archive, Path.GetFileName(active));
            File.Copy(active, archived);

            var monitor = new CodexSpeedMonitor(sessions, archive);
            var now = at.AddSeconds(30);
            await monitor.ScanAsync(now);
            var initial = monitor.GetSnapshot(1, now);
            Expect(initial.Latest is { TokensPerSecond: 50, Model: "gpt-6.2-sol" }
                && initial.Points.Sum(point => point.Samples) == 1,
                "Inherited, repeated, legacy-mirrored or unpaired responses entered the speed series.");

            await File.AppendAllTextAsync(active, Usage(at.AddSeconds(14), "second", 80, 9) + "\n");
            await monitor.ScanAsync(now);
            var result = monitor.GetSnapshot(24, now);
            Expect(result.Latest is { TokensPerSecond: 20, ActiveSeconds: 4 }
                && result.Points.Sum(point => point.Samples) == 2
                && result.Points.Sum(point => point.OutputTokens) == 180
                && result.Points.Sum(point => point.ActiveSeconds) == 6,
                "An appended response was not reflected exactly once in latest speed and historical buckets.");

            const string legacy = "73982042-0569-4d0e-86f2-8f14c5ea1337";
            await File.WriteAllLinesAsync(Path.Combine(archive, $"rollout-{legacy}.jsonl"), new[]
            {
                Line(at, "session_meta", new { id = legacy }, 0),
                Line(at.AddSeconds(1), "event_msg", new { type = "task_started" }, 1),
                LegacyUsage(at.AddSeconds(3), 530, 30, 2),
                LegacyUsage(at.AddSeconds(4), 530, 30, 3),
                Line(at.AddSeconds(20), "response_item", new { type = "function_call_output" }, 4),
                LegacyUsage(at.AddSeconds(22), 570, 40, 5)
            });
            await monitor.ScanAsync(now);
            var mixed = monitor.GetSnapshot(24, now);
            Expect(mixed.Latest is { TokensPerSecond: 20, ActiveSeconds: 2 }
                && mixed.Points.Sum(point => point.Samples) == 4
                && mixed.Points.Sum(point => point.OutputTokens) == 250,
                "Legacy logs used the inherited cumulative usage or counted tool time as response time.");

            // A saved index resumes offsets and samples after a restart without
            // re-reading; an append after the restart is still counted once.
            var indexPath = Path.Combine(root, "codex-speed-index.json");
            var indexed = new CodexSpeedMonitor(sessions, archive, indexPath);
            await indexed.ScanAsync(now);
            using (var stop = new CancellationTokenSource())
            {
                stop.Cancel();
                await indexed.RunAsync(stop.Token);
            }
            Expect(File.Exists(indexPath), "The speed index was not saved.");
            var restarted = new CodexSpeedMonitor(sessions, archive, indexPath);
            await restarted.ScanAsync(now);
            var resumed = restarted.GetSnapshot(24, now);
            Expect(restarted.RestoredFiles == 3
                && resumed.Points.Sum(point => point.Samples) == 4
                && resumed.Points.Sum(point => point.OutputTokens) == 250,
                "A restarted speed monitor did not resume the saved index exactly.");
            await File.AppendAllTextAsync(active, Line(at.AddSeconds(16), "event_msg", new { type = "task_started" }, 10) + "\n"
                + Usage(at.AddSeconds(19), "third", 60, 11) + "\n");
            await restarted.ScanAsync(now);
            var appended = restarted.GetSnapshot(24, now);
            Expect(appended.Points.Sum(point => point.Samples) == 5
                && appended.Points.Sum(point => point.OutputTokens) == 310,
                "An append after a resumed index was missed or double counted.");
            using (var done = new CancellationTokenSource())
            {
                done.Cancel();
                await restarted.RunAsync(done.Token);
            }
            Expect(File.Exists(indexPath + ".delta"), "An append should replace only the overlay.");
            var packed = await File.ReadAllBytesAsync(indexPath + ".delta");
            Expect(packed is [0x1f, 0x8b, ..], "A changed rollout rewrote the full uncompressed speed overlay.");
            var deltaPath = indexPath + ".delta";
            var dayBase = await File.ReadAllBytesAsync(indexPath);
            byte[] plain;
            using (var gzip = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress))
            using (var decoded = new MemoryStream())
            {
                await gzip.CopyToAsync(decoded);
                plain = decoded.ToArray();
            }
            // Keep the source's size and timestamp but remove its contents in
            // this fixture. A base-only resume or full rescan would lose "third".
            var original = await File.ReadAllBytesAsync(active);
            var written = File.GetLastWriteTimeUtc(active);
            await File.WriteAllTextAsync(active, new string('\n', original.Length));
            File.SetLastWriteTimeUtc(active, written);
            foreach (var overlay in new[] { plain, packed })
            {
                await File.WriteAllBytesAsync(deltaPath, overlay);
                var resume = new CodexSpeedMonitor(sessions, archive, indexPath);
                await resume.ScanAsync(now);
                var cached = resume.GetSnapshot(24, now);
                Expect(resume.RestoredFiles == 3 && cached.Latest == appended.Latest
                    && cached.Points.SequenceEqual(appended.Points) && File.ReadAllBytes(indexPath).SequenceEqual(dayBase),
                    "The old or compressed overlay was ignored or the daily base was rewritten.");
            }
            await File.WriteAllBytesAsync(active, original);
            File.SetLastWriteTimeUtc(active, written);

            var corrupt = (byte[])packed.Clone();
            corrupt[^8] ^= 1;
            foreach (var bad in new[] { packed[..(packed.Length / 2)], corrupt })
            {
                await File.WriteAllBytesAsync(deltaPath, bad);
                var recover = new CodexSpeedMonitor(sessions, archive, indexPath);
                await recover.ScanAsync(now);
                Expect(recover.RestoredFiles == 0 && recover.GetSnapshot(24, now).Points.SequenceEqual(appended.Points),
                    "Damaged speed data was trusted or failed to rebuild from the source.");
                await File.WriteAllBytesAsync(indexPath, dayBase);
            }
            await File.WriteAllBytesAsync(deltaPath, packed);

            var restored = new CodexSpeedMonitor(sessions, archive, indexPath);
            await restored.ScanAsync(now);
            Expect(restored.RestoredFiles == 3 && restored.GetSnapshot(24, now).Points.Sum(p => p.OutputTokens) == 310,
                "The restored speed overlay lost or repeated a previously counted response.");
            // The next daily checkpoint must stand alone, with no stale overlay.
            await File.AppendAllTextAsync(active, Line(at.AddSeconds(21), "event_msg",
                new { type = "task_started" }, 12) + "\n");
            var tomorrow = now.AddDays(1);
            await restored.ScanAsync(tomorrow);
            Expect(!File.Exists(indexPath + ".delta"), "Compaction left the old speed overlay behind.");
            var compacted = new CodexSpeedMonitor(sessions, archive, indexPath);
            await compacted.ScanAsync(tomorrow);
            Expect(compacted.RestoredFiles == 3
                && compacted.GetSnapshot(168, tomorrow).Points.Sum(p => p.OutputTokens) == 310,
                "The new daily base did not retain the overlaid samples.");
            await File.WriteAllLinesAsync(active, new[]
            {
                Line(at, "session_meta", new { id = session }, 0),
                Line(at.AddSeconds(1), "event_msg", new { type = "task_started" }, 1),
                Usage(at.AddSeconds(5), "rewritten", 40, 2)
            });
            var rewrittenMonitor = new CodexSpeedMonitor(sessions, archive, indexPath);
            await rewrittenMonitor.ScanAsync(now);
            // archive copy "first" 100 + legacy 70 + rewritten 40; the dropped
            // "second"/"third" responses of the rewritten file must be gone.
            Expect(rewrittenMonitor.GetSnapshot(24, now).Points.Sum(point => point.OutputTokens) == 210,
                "A shortened source was not re-read from the start after a restart.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static readonly DateTimeOffset TierNow = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    private const string TierSessionA = "11111111-1111-4111-8111-111111111111";
    private const string TierSessionB = "22222222-2222-4222-8222-222222222222";

    private static async Task WithSpeedRootAsync(Func<string, string, Task> run)
    {
        var root = Path.Combine(Path.GetTempPath(), "tokenscope-speed-tier-" + Guid.NewGuid().ToString("N"));
        var sessions = Path.Combine(root, "sessions");
        var archive = Path.Combine(root, "archived_sessions");
        Directory.CreateDirectory(sessions);
        Directory.CreateDirectory(archive);
        try { await run(sessions, archive); }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static long SpeedOutput(CodexSpeedMonitor monitor, DateTimeOffset at) =>
        monitor.GetSnapshot(1, at).Points.Sum(point => point.OutputTokens);

    private static async Task<string> WriteSpeedRolloutAsync(string directory, string session,
        string responseId, long output, DateTimeOffset startedAt, DateTimeOffset usedAt, DateTime lastWriteUtc)
    {
        var path = Path.Combine(directory, $"rollout-{session}.jsonl");
        await File.WriteAllLinesAsync(path, new[]
        {
            Line(startedAt.AddSeconds(-1), "session_meta", new { id = session }, 0),
            Line(startedAt, "event_msg", new { type = "task_started" }, 1),
            Usage(usedAt, responseId, output, 2)
        });
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }

    private static async Task AppendSpeedTurnAsync(string path,
        DateTimeOffset startedAt, DateTimeOffset usedAt, string responseId, long output, DateTime lastWriteUtc)
    {
        await File.AppendAllTextAsync(path,
            Line(startedAt, "event_msg", new { type = "task_started" }, 3) + "\n"
            + Usage(usedAt, responseId, output, 4) + "\n");
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
    }

    public static Task ColdTieringFirstScanAsync() => WithSpeedRootAsync(async (sessions, archive) =>
    {
        var now = TierNow;
        await WriteSpeedRolloutAsync(sessions, TierSessionA, "a-first", 100,
            now.AddSeconds(-5), now.AddSeconds(-3), now.AddSeconds(-1).UtcDateTime);
        var monitor = new CodexSpeedMonitor(sessions, archive) { ColdFileTiering = true };
        await monitor.ScanAsync(now);
        Expect(SpeedOutput(monitor, now) == 100, "The first tiered scan did not read existing files.");
    });

    public static Task ColdTieringNewFileAsync() => WithSpeedRootAsync(async (sessions, archive) =>
    {
        var now = TierNow;
        await WriteSpeedRolloutAsync(sessions, TierSessionA, "a-first", 100,
            now.AddSeconds(-5), now.AddSeconds(-3), now.AddSeconds(-1).UtcDateTime);
        var monitor = new CodexSpeedMonitor(sessions, archive) { ColdFileTiering = true };
        await monitor.ScanAsync(now);
        Expect(SpeedOutput(monitor, now) == 100, "The first tiered scan did not read existing files.");
        await WriteSpeedRolloutAsync(sessions, TierSessionB, "b-first", 40,
            now.AddSeconds(1), now.AddSeconds(2), now.AddSeconds(1).UtcDateTime);
        var two = now.AddSeconds(2);
        await monitor.ScanAsync(two);
        Expect(SpeedOutput(monitor, two) == 100, "A hot scan discovered a new file before the next full scan.");
        var later = now.AddSeconds(31);
        await monitor.ScanAsync(later);
        Expect(SpeedOutput(monitor, later) == 140, "The next full scan did not discover the new file.");
    });

    public static Task ColdTieringHotAppendAsync() => WithSpeedRootAsync(async (sessions, archive) =>
    {
        var now = TierNow;
        var path = await WriteSpeedRolloutAsync(sessions, TierSessionA, "a-first", 100,
            now.AddSeconds(-5), now.AddSeconds(-3), now.AddSeconds(-1).UtcDateTime);
        var monitor = new CodexSpeedMonitor(sessions, archive) { ColdFileTiering = true };
        await monitor.ScanAsync(now);
        Expect(SpeedOutput(monitor, now) == 100, "The first tiered scan did not read existing files.");
        await AppendSpeedTurnAsync(path, now.AddSeconds(1), now.AddSeconds(2), "a-second", 60,
            now.AddSeconds(2).UtcDateTime);
        var two = now.AddSeconds(2);
        await monitor.ScanAsync(two);
        Expect(SpeedOutput(monitor, two) == 160,
            "A hot scan missed an append to a recently written file.");
    });

    public static Task ColdTieringColdAppendAsync() => WithSpeedRootAsync(async (sessions, archive) =>
    {
        var now = TierNow;
        var path = await WriteSpeedRolloutAsync(sessions, TierSessionA, "a-first", 100,
            now.AddSeconds(-5), now.AddSeconds(-3), now.AddHours(-1).UtcDateTime);
        var monitor = new CodexSpeedMonitor(sessions, archive) { ColdFileTiering = true };
        await monitor.ScanAsync(now);
        Expect(SpeedOutput(monitor, now) == 100, "The first tiered scan did not read existing files.");
        // A file read by a full scan stays hot until the next one; that scan reads nothing and leaves it cold.
        var settled = now.AddSeconds(31);
        await monitor.ScanAsync(settled);
        Expect(SpeedOutput(monitor, settled) == 100, "The second full scan changed the samples of an unchanged file.");
        await AppendSpeedTurnAsync(path, now.AddSeconds(32), now.AddSeconds(33), "a-second", 60,
            now.AddSeconds(33).UtcDateTime);
        var hot = now.AddSeconds(33);
        await monitor.ScanAsync(hot);
        Expect(SpeedOutput(monitor, hot) == 100, "A hot scan read a file whose last write was over ten minutes old.");
        var later = now.AddSeconds(42);
        await monitor.ScanAsync(later);
        Expect(SpeedOutput(monitor, later) == 160, "The full scan ten seconds after the last one did not read an append to a cold file.");
    });

    // A file the full scan just read stays in the hot set even when its last write time is old:
    // a writer that keeps its handle open may not move that time.
    public static Task ColdTieringReadFileStaysHotAsync() => WithSpeedRootAsync(async (sessions, archive) =>
    {
        var now = TierNow;
        var path = await WriteSpeedRolloutAsync(sessions, TierSessionA, "a-first", 100,
            now.AddSeconds(-5), now.AddSeconds(-3), now.AddHours(-1).UtcDateTime);
        var monitor = new CodexSpeedMonitor(sessions, archive) { ColdFileTiering = true };
        await monitor.ScanAsync(now);
        Expect(SpeedOutput(monitor, now) == 100, "The first tiered scan did not read existing files.");
        await AppendSpeedTurnAsync(path, now.AddSeconds(1), now.AddSeconds(2), "a-second", 60,
            now.AddHours(-1).AddSeconds(1).UtcDateTime);
        var two = now.AddSeconds(2);
        await monitor.ScanAsync(two);
        Expect(SpeedOutput(monitor, two) == 160, "A hot scan missed an append to a file the full scan had just read.");
    });

    public static Task ColdTieringDeletedFileAsync() => WithSpeedRootAsync(async (sessions, archive) =>
    {
        var now = TierNow;
        var path = await WriteSpeedRolloutAsync(sessions, TierSessionA, "a-first", 100,
            now.AddSeconds(-5), now.AddSeconds(-3), now.AddSeconds(-1).UtcDateTime);
        var monitor = new CodexSpeedMonitor(sessions, archive) { ColdFileTiering = true };
        await monitor.ScanAsync(now);
        Expect(SpeedOutput(monitor, now) == 100, "The first tiered scan did not read existing files.");
        File.Delete(path);
        var two = now.AddSeconds(2);
        await monitor.ScanAsync(two);
        Expect(SpeedOutput(monitor, two) == 100, "A hot scan dropped samples without waiting for the full scan.");
        var later = now.AddSeconds(31);
        await monitor.ScanAsync(later);
        Expect(SpeedOutput(monitor, later) == 0, "A deleted file remained after the next full scan.");
    });

    public static Task ColdTieringDisabledAsync() => WithSpeedRootAsync(async (sessions, archive) =>
    {
        var now = TierNow;
        await WriteSpeedRolloutAsync(sessions, TierSessionA, "a-first", 100,
            now.AddSeconds(-5), now.AddSeconds(-3), now.AddSeconds(-1).UtcDateTime);
        var monitor = new CodexSpeedMonitor(sessions, archive);
        await monitor.ScanAsync(now);
        Expect(SpeedOutput(monitor, now) == 100, "The first default scan did not read existing files.");
        await WriteSpeedRolloutAsync(sessions, TierSessionB, "b-first", 40,
            now.AddSeconds(1), now.AddSeconds(2), now.AddSeconds(1).UtcDateTime);
        var two = now.AddSeconds(2);
        await monitor.ScanAsync(two);
        Expect(SpeedOutput(monitor, two) == 140, "The default scan missed a new file on the next pass.");
    });

    public static Task ColdTieringClockRollbackAsync() => WithSpeedRootAsync(async (sessions, archive) =>
    {
        var now = TierNow;
        await WriteSpeedRolloutAsync(sessions, TierSessionA, "a-first", 100,
            now.AddSeconds(-25), now.AddSeconds(-23), now.AddSeconds(-21).UtcDateTime);
        var monitor = new CodexSpeedMonitor(sessions, archive) { ColdFileTiering = true };
        await monitor.ScanAsync(now);
        Expect(SpeedOutput(monitor, now) == 100, "The first tiered scan did not read existing files.");
        await WriteSpeedRolloutAsync(sessions, TierSessionB, "b-first", 40,
            now.AddSeconds(-10), now.AddSeconds(-8), now.AddSeconds(-8).UtcDateTime);
        var earlier = now.AddSeconds(-5);
        await monitor.ScanAsync(earlier);
        Expect(SpeedOutput(monitor, earlier) == 140, "A backward clock step did not force a full scan.");
    });

    private static string Line(DateTimeOffset at, string type, object payload, long ordinal) =>
        JsonSerializer.Serialize(new { timestamp = at.ToString("O"), type, payload, ordinal });

    private static string Usage(DateTimeOffset at, string id, long output, long ordinal) =>
        Line(at, "token_usage_record", new { response_id = id, usage = new { output_tokens = output } }, ordinal);

    private static string LegacyUsage(DateTimeOffset at, long running, long last, long ordinal) =>
        Line(at, "event_msg", new { type = "token_count", info = new
        {
            total_token_usage = new { total_tokens = running * 2, output_tokens = running },
            last_token_usage = new { output_tokens = last }
        } }, ordinal);

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
