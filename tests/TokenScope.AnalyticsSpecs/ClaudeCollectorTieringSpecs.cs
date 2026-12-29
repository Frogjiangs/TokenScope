using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Configuration;
using TokenScope.Core.Monitoring;

/// <summary>
/// Card A4: cold-file tiering for the Claude Code collector. The RunAsync loop
/// picks a full or hot round per the documented rules while one-shot scans
/// stay full rounds.
/// </summary>
internal static class ClaudeCollectorTieringSpecs
{
    private static readonly DateTimeOffset At = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await SwitchOffAlwaysFullAsync();
        await FullThenHotWithinTheIntervalAsync();
        await HotAppendMatchesFullRoundAsync();
        await ColdAppendWaitsForFullRoundAsync();
        await ColdAppendBehindOpenHandleAsync();
        await NamedColdAppendReadsInHotRoundAsync();
        await NamedNewFileForcesFullRoundAsync();
        await NameOutsideRootsIsIgnoredAsync();
        await NamedPathUsesStoredSpellingAsync();
        await WatcherErrorForcesFullRoundAsync();
        await ExhaustedBudgetForcesFullRoundAsync();
        await FixtureModeAlwaysFullAsync();
        await ClockRollbackForcesFullRoundAsync();
        await PublicScanStaysFullAsync();
    }

    private static Task SwitchOffAlwaysFullAsync()
    {
        var metrics = new RuntimeOperationMetrics();
        return WithCollectorAsync(false, async (projects, store, collector, clock) =>
        {
            await using (var plain = new ClaudeCodeCollector(store, [projects]))
            {
                Expect(!plain.ColdFileTiering, "ColdFileTiering must default to off.");
            }

            var file = Path.Combine(projects, "proj", "s1.jsonl");
            Write(file, Assistant("s1", At, "msg_a", 10, 1));
            var (_, first) = await StepAsync(collector, true, "off/first");
            Expect(first == 1, $"off/first: the first full round did not read the file ({first}).");
            clock.Advance(1_000);
            await StepAsync(collector, true, "off/second");
            var newFile = Path.Combine(projects, "proj", "s2.jsonl");
            Write(newFile, Assistant("s2", At.AddSeconds(1), "msg_b", 10, 1));
            clock.Advance(500);
            var (_, third) = await StepAsync(collector, true, "off/third");
            Expect(third == 1, $"off/third: a new file was not read by the next full round ({third}).");
            Expect(OperationCount(metrics, "claude.pass.full") == 3
                   && OperationCount(metrics, "claude.pass.hot") == 0,
                "off/metrics: every round with the switch off must be timed as claude.pass.full.");
        }, metrics);
    }

    private static Task FullThenHotWithinTheIntervalAsync()
    {
        var metrics = new RuntimeOperationMetrics();
        return WithCollectorAsync(true, async (projects, store, collector, clock) =>
        {
            Write(Path.Combine(projects, "proj", "s1.jsonl"), Assistant("s1", At, "msg_a", 10, 1));
            await StepAsync(collector, true, "on/first");
            clock.Advance(2_000);
            await StepAsync(collector, false, "on/hot");
            clock.Advance(27_999);
            await StepAsync(collector, false, "on/before-interval");
            clock.Advance(1);
            await StepAsync(collector, true, "on/after-interval");
            Expect(OperationCount(metrics, "claude.pass.full") == 2
                   && OperationCount(metrics, "claude.pass.hot") == 2,
                "on/metrics: full and hot rounds must be timed as claude.pass.full and claude.pass.hot.");
        }, metrics);
    }

    private static Task HotAppendMatchesFullRoundAsync() => WithCollectorAsync(true, async (projects, store, collector, clock) =>
    {
        var path = Path.Combine(projects, "proj", "recent.jsonl");
        Write(path, Assistant("s1", At, "msg_first", 100, 5));
        await StepAsync(collector, true, "append/first");
        File.AppendAllText(path, Assistant("s1", At.AddSeconds(5), "msg_second", 40, 7) + "\n");
        clock.Advance(2_000);
        var (_, records) = await StepAsync(collector, false, "append/hot");
        Expect(records == 1, $"append/hot: the hot round did not read the appended message ({records}).");
        var hotRows = await store.GetMessagesAsync(At.AddMinutes(-1), At.AddHours(1));

        var reference = Path.Combine(Path.GetTempPath(), "tokenscope-claude-tiering-ref", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(reference);
        try
        {
            var referenceProjects = Path.Combine(reference, "projects");
            Write(Path.Combine(referenceProjects, "proj", "recent.jsonl"),
                Assistant("s1", At, "msg_first", 100, 5),
                Assistant("s1", At.AddSeconds(5), "msg_second", 40, 7));
            var referenceStore = new ClaudeCodeStore(Path.Combine(reference, "claude-code.db"));
            await referenceStore.InitializeAsync();
            await using var referenceCollector = new ClaudeCodeCollector(referenceStore, [referenceProjects]);
            await referenceCollector.ScanAsync();
            var fullRows = await referenceStore.GetMessagesAsync(At.AddMinutes(-1), At.AddHours(1));
            Expect(hotRows.Count == 2 && hotRows.SequenceEqual(fullRows),
                "append/hot: rows read by the hot round differ from a full round over the same file.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(reference, recursive: true);
        }
    });

    private static Task ColdAppendWaitsForFullRoundAsync() => WithCollectorAsync(true, async (projects, store, collector, clock) =>
    {
        var path = Path.Combine(projects, "proj", "cold.jsonl");
        Write(path, Assistant("s1", At, "msg_first", 10, 1));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-30));
        await StepAsync(collector, true, "cold/first");
        clock.Advance(30_000);
        // The second full round sees the unchanged cold file and leaves it out of the hot set.
        await StepAsync(collector, true, "cold/second-full");
        File.AppendAllText(path, Assistant("s1", At.AddMinutes(1), "msg_second", 20, 2) + "\n");
        clock.Advance(2_000);
        var (_, hotRecords) = await StepAsync(collector, false, "cold/hot");
        Expect(hotRecords == 0, $"cold/hot: a cold, unnamed file was read inside the full-pass interval ({hotRecords}).");
        var before = await store.GetMessagesAsync(At.AddMinutes(-1), At.AddHours(1));
        Expect(before.Count == 1 && before[0].MessageKey == "msg_first",
            "cold/hot: the cold append was stored before the next full round.");
        clock.Advance(28_000);
        var (_, fullRecords) = await StepAsync(collector, true, "cold/full");
        Expect(fullRecords == 1, $"cold/full: the next full round did not read the appended cold file ({fullRecords}).");
        var after = await store.GetMessagesAsync(At.AddMinutes(-1), At.AddHours(1));
        Expect(after.Count == 2 && after.Any(static row => row.MessageKey == "msg_second"),
            "cold/full: the appended cold file was not stored after the full round.");
    });

    // The listed length of an open transcript lags on NTFS; the full round must not go by it.
    private static Task ColdAppendBehindOpenHandleAsync() => WithCollectorAsync(true, async (projects, store, collector, clock) =>
    {
        var path = Path.Combine(projects, "proj", "resumed.jsonl");
        Write(path, Assistant("s1", At, "msg_first", 10, 1));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-20));
        await StepAsync(collector, true, "held/first");
        clock.Advance(30_000);
        await StepAsync(collector, true, "held/second-full");
        using var writer = new FileStream(path, FileMode.Append, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        writer.Write(System.Text.Encoding.UTF8.GetBytes(Assistant("s1", At.AddMinutes(1), "msg_second", 20, 2) + "\n"));
        var listed = new DirectoryInfo(Path.GetDirectoryName(path)!).EnumerateFiles().Single();
        Expect(!OperatingSystem.IsWindows() || listed.Length < writer.Length,
            "held: the fixture must show a folder entry that lags its open file.");
        clock.Advance(30_000);
        var (_, records) = await StepAsync(collector, true, "held/full");
        Expect(records == 1, $"held/full: the full round did not read a transcript still held open ({records}).");
    });

    private static Task NamedColdAppendReadsInHotRoundAsync() => WithCollectorAsync(true, async (projects, store, collector, clock) =>
    {
        var path = Path.Combine(projects, "proj", "cold.jsonl");
        Write(path, Assistant("s1", At, "msg_first", 10, 1));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-30));
        await StepAsync(collector, true, "named/first");
        clock.Advance(30_000);
        await StepAsync(collector, true, "named/second-full");
        File.AppendAllText(path, Assistant("s1", At.AddMinutes(1), "msg_second", 20, 2) + "\n");
        collector.SimulateWatcherEvent(namedPath: path);
        clock.Advance(2_000);
        var (_, hotRecords) = await StepAsync(collector, false, "named/hot");
        Expect(hotRecords == 1, $"named/hot: a watcher-named cold append was not read by the hot round ({hotRecords}).");
        var rows = await store.GetMessagesAsync(At.AddMinutes(-1), At.AddHours(1));
        Expect(rows.Count == 2 && rows.Any(static row => row.MessageKey == "msg_second"),
            "named/hot: the named cold append was not stored.");
    });

    // A named transcript the last listing did not have is a new file: the listing's spelling is
    // not known yet, so the round becomes a full round, which reads every new file.
    private static Task NamedNewFileForcesFullRoundAsync() => WithCollectorAsync(true, async (projects, store, collector, clock) =>
    {
        await StepAsync(collector, true, "new/first");
        var named = Path.Combine(projects, "proj", "named.jsonl");
        var unnamed = Path.Combine(projects, "proj", "unnamed.jsonl");
        Write(named, Assistant("n", At, "msg_named", 10, 1));
        Write(unnamed, Assistant("u", At, "msg_unnamed", 10, 1));
        var otherExtension = Path.Combine(projects, "notes.txt");
        File.WriteAllText(otherExtension, Assistant("x", At, "msg_txt", 10, 1));
        collector.SimulateWatcherEvent(namedPath: otherExtension);
        clock.Advance(2_000);
        var (_, hotRecords) = await StepAsync(collector, false, "new/hot-unnamed");
        Expect(hotRecords == 0, $"new/hot-unnamed: a hot round read a new transcript nobody named ({hotRecords}).");
        collector.SimulateWatcherEvent(namedPath: named);
        clock.Advance(1_000);
        var (_, fullRecords) = await StepAsync(collector, true, "new/named-is-full");
        Expect(fullRecords == 2, $"new/named-is-full: the full round did not read both new transcripts ({fullRecords}).");
        var rows = await store.GetMessagesAsync(At.AddMinutes(-1), At.AddHours(1));
        Expect(rows.Count == 2 && rows.Any(static row => row.MessageKey == "msg_named")
               && rows.Any(static row => row.MessageKey == "msg_unnamed"),
            "new/named-is-full: the new transcripts were not stored.");
        clock.Advance(1_000);
        await StepAsync(collector, false, "new/back-to-hot");
    });

    // Review F1-1: a name outside every root that is read can never be listed, so it must not turn
    // the round into a full one.
    private static Task NameOutsideRootsIsIgnoredAsync() => WithCollectorAsync(true, async (projects, store, collector, clock) =>
    {
        Write(Path.Combine(projects, "proj", "s1.jsonl"), Assistant("s1", At, "msg_a", 10, 1));
        await StepAsync(collector, true, "outside/first");
        var outside = Path.Combine(Path.GetDirectoryName(projects)!, "elsewhere", "proj", "stray.jsonl");
        collector.SimulateWatcherEvent(namedPath: outside);
        collector.SimulateWatcherEvent(namedPath: projects + "-sibling" + Path.DirectorySeparatorChar + "stray.jsonl");
        clock.Advance(2_000);
        await StepAsync(collector, false, "outside/hot");
    });

    // Review R2-1: a watcher may spell a path differently from the listing. The stored spelling is
    // the only key ever written, so no second offset row appears and nothing is read twice.
    private static Task NamedPathUsesStoredSpellingAsync() => WithCollectorAsync(true, async (projects, store, collector, clock) =>
    {
        var path = Path.Combine(projects, "proj", "cold.jsonl");
        Write(path, Assistant("s1", At, "msg_first", 10, 1));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-30));
        await StepAsync(collector, true, "spelling/first");
        clock.Advance(30_000);
        await StepAsync(collector, true, "spelling/second-full");
        File.AppendAllText(path, Assistant("s1", At.AddMinutes(1), "msg_second", 20, 2) + "\n");
        collector.SimulateWatcherEvent(namedPath: path.ToUpperInvariant());
        clock.Advance(2_000);
        var (_, hotRecords) = await StepAsync(collector, false, "spelling/hot");
        Expect(hotRecords == 1, $"spelling/hot: the differently spelled name was not read by the hot round ({hotRecords}).");
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Mode=ReadOnly;Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM cc_files;";
            var fileRows = Convert.ToInt64(await command.ExecuteScalarAsync());
            Expect(fileRows == 1, $"spelling/hot: a second offset row was written for the same file ({fileRows}).");
        }

        clock.Advance(1_000);
        var (_, againRecords) = await StepAsync(collector, false, "spelling/hot-again");
        Expect(againRecords == 0, $"spelling/hot-again: the same bytes were read a second time ({againRecords}).");
        var rows = await store.GetMessagesAsync(At.AddMinutes(-1), At.AddHours(1));
        Expect(rows.Count == 2, $"spelling/hot-again: expected two stored messages ({rows.Count}).");
    });

    private static Task WatcherErrorForcesFullRoundAsync() => WithCollectorAsync(true, async (projects, store, collector, clock) =>
    {
        Write(Path.Combine(projects, "proj", "s1.jsonl"), Assistant("s1", At, "msg_a", 10, 1));
        await StepAsync(collector, true, "error/first");
        clock.Advance(2_000);
        collector.SimulateWatcherEvent(error: true);
        await StepAsync(collector, true, "error/next-is-full");
        clock.Advance(2_000);
        await StepAsync(collector, false, "error/cleared");
    });

    private static Task ExhaustedBudgetForcesFullRoundAsync() => WithCollectorAsync(true, async (projects, store, collector, clock) =>
    {
        collector.MaximumBytesPerPass = 64;
        Write(Path.Combine(projects, "proj", "s1.jsonl"), Assistant("s1", At, "msg_a", 10, 1));
        var (_, firstRecords) = await StepAsync(collector, true, "budget/first");
        Expect(firstRecords == 1 && collector.GetStatus().TranscriptScanPending,
            "budget/first: the small byte budget did not leave the pass exhausted.");
        clock.Advance(1_000);
        var (_, secondRecords) = await StepAsync(collector, true, "budget/next-is-full");
        Expect(secondRecords == 0 && !collector.GetStatus().TranscriptScanPending,
            "budget/next-is-full: the forced full round did not settle the replay state.");
        clock.Advance(1_000);
        await StepAsync(collector, false, "budget/after-clean-full-is-hot");
    });

    private static async Task FixtureModeAlwaysFullAsync()
    {
        var temp = Path.Combine(Path.GetTempPath(), "tokenscope-claude-tiering-fixture", Guid.NewGuid().ToString("N"));
        var fixtureRoot = Path.Combine(temp, "fixture");
        var projects = Path.Combine(fixtureRoot, ".claude", "projects");
        Directory.CreateDirectory(projects);
        try
        {
            var store = new ClaudeCodeStore(Path.Combine(temp, "claude-code.db"));
            await store.InitializeAsync();
            var fixture = FixtureSources.Open(fixtureRoot);
            var clock = new ManualClock();
            var path = Path.Combine(projects, "proj", "s1.jsonl");
            Write(path, Assistant("s1", At, "msg_a", 10, 1));
            await using var collector = new ClaudeCodeCollector(store, new ClaudeCodeCollectorOptions
            {
                Fixture = fixture,
                Discover = () => ClaudeProjectRootDiscovery.Discover(fixture.ClaudeDiscoveryOptions())
            })
            {
                ColdFileTiering = true,
                MonotonicMilliseconds = clock.Read
            };
            var (_, first) = await StepAsync(collector, true, "fixture/first");
            Expect(first == 1, $"fixture/first: the fixture transcript was not read ({first}).");
            clock.Advance(1_000);
            await StepAsync(collector, true, "fixture/second");
            File.AppendAllText(path, Assistant("s1", At.AddSeconds(5), "msg_b", 10, 2) + "\n");
            clock.Advance(1_000);
            var (_, third) = await StepAsync(collector, true, "fixture/third");
            Expect(third == 1, $"fixture/third: the fixture append was not read in a full round ({third}).");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(temp, recursive: true);
        }
    }

    private static Task ClockRollbackForcesFullRoundAsync() => WithCollectorAsync(true, async (projects, store, collector, clock) =>
    {
        Write(Path.Combine(projects, "proj", "s1.jsonl"), Assistant("s1", At, "msg_a", 10, 1));
        await StepAsync(collector, true, "rollback/first");
        clock.Advance(1_000);
        await StepAsync(collector, false, "rollback/hot");
        clock.Advance(-1_500);
        await StepAsync(collector, true, "rollback/full");
        clock.Advance(500);
        await StepAsync(collector, false, "rollback/hot-again");
    });

    private static Task PublicScanStaysFullAsync() => WithCollectorAsync(true, async (projects, store, collector, clock) =>
    {
        var path = Path.Combine(projects, "proj", "cold.jsonl");
        Write(path, Assistant("s1", At, "msg_first", 10, 1));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-30));
        await StepAsync(collector, true, "public/first");
        clock.Advance(30_000);
        await StepAsync(collector, true, "public/second-full");
        File.AppendAllText(path, Assistant("s1", At.AddMinutes(1), "msg_second", 20, 2) + "\n");
        clock.Advance(2_000);
        // ScanAsync is a one-shot full round even with the switch on and the
        // cold file neither recent nor named.
        var records = await collector.ScanAsync();
        Expect(records == 1, $"public/scan: ScanAsync did not read the cold append ({records}).");
        var rows = await store.GetMessagesAsync(At.AddMinutes(-1), At.AddHours(1));
        Expect(rows.Count == 2 && rows.Any(static row => row.MessageKey == "msg_second"),
            "public/scan: ScanAsync did not store the cold append.");
    });

    private static async Task WithCollectorAsync(
        bool coldFileTiering,
        Func<string, ClaudeCodeStore, ClaudeCodeCollector, ManualClock, Task> run,
        RuntimeOperationMetrics? metrics = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "tokenscope-claude-tiering", Guid.NewGuid().ToString("N"));
        var projects = Path.Combine(root, "projects");
        Directory.CreateDirectory(projects);
        var clock = new ManualClock();
        var store = new ClaudeCodeStore(Path.Combine(root, "claude-code.db"));
        try
        {
            await store.InitializeAsync();
            await using var collector = new ClaudeCodeCollector(store, [projects])
            {
                ColdFileTiering = coldFileTiering,
                MonotonicMilliseconds = clock.Read,
                Metrics = metrics
            };
            await run(projects, store, collector, clock);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ManualClock
    {
        private long _milliseconds = 1_000_000;

        public long Read() => _milliseconds;

        public void Advance(long delta) => _milliseconds += delta;
    }

    private static async Task<(int Files, long Records)> StepAsync(
        ClaudeCodeCollector collector, bool expectedFull, string label)
    {
        var (files, records, full) = await collector.ScanLoopStepAsync();
        Expect(full == expectedFull,
            $"{label}: expected a {(expectedFull ? "full" : "hot")} round, got a {(full ? "full" : "hot")} round.");
        return (files, records);
    }

    private static long OperationCount(RuntimeOperationMetrics metrics, string operation) =>
        metrics.Snapshot().Operations.Where(item => item.Operation == operation).Sum(static item => item.Count);

    private static void Write(string path, params string[] lines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines);
    }

    private static string Assistant(
        string sessionId,
        DateTimeOffset at,
        string messageId,
        long input,
        long output) =>
        JsonSerializer.Serialize(new
        {
            parentUuid = "parent",
            isSidechain = false,
            message = new
            {
                model = "claude-opus-5-5",
                id = messageId,
                type = "message",
                role = "assistant",
                content = new[] { new { type = "text", text = "ok" } },
                usage = new
                {
                    input_tokens = input,
                    cache_creation_input_tokens = 0,
                    cache_read_input_tokens = 0,
                    output_tokens = output
                }
            },
            requestId = "req_" + messageId,
            type = "assistant",
            uuid = Guid.NewGuid().ToString(),
            timestamp = at.ToString("O"),
            sessionId,
            entrypoint = "t3-code"
        });

    private static void Expect(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
