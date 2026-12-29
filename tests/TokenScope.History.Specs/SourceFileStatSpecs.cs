using System.Text.Json;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.History;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

/// <summary>
/// The cheap file query must never be the reason a reader sees less, or sees it later, than with a
/// full refresh. The folder listing of an open file lags on NTFS, so most of these run behind a
/// writer that keeps its handle open. All files are made up and private to the run.
/// </summary>
internal static class SourceFileStatSpecs
{
    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static FileStream OpenWriter(string path) => new(
        path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);

    private static void Put(FileStream writer, string text) => writer.Write(System.Text.Encoding.UTF8.GetBytes(text));

    private static (string, bool, long, DateTime, DateTime, FileAttributes) Seen(FileInfo file) => file.Exists
        ? (file.FullName, true, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc, file.Attributes)
        : (file.FullName, false, 0, default, default, default);

    // The branch every injected access takes: plain listings and one full refresh per file, as before.
    private sealed class FullQueries : ISourceTreeAccess
    {
        private readonly PhysicalSourceTreeAccess _inner = new();
        public IReadOnlyList<string> GetFiles(string directory, string searchPattern) => _inner.GetFiles(directory, searchPattern);
        public IReadOnlyList<string> GetDirectories(string directory) => _inner.GetDirectories(directory);
        public FileAttributes GetAttributes(string path) => _inner.GetAttributes(path);
        public FileInfo GetFileInfo(string path) => _inner.GetFileInfo(path);
    }

    private static string Quota(DateTimeOffset at, double used) => JsonSerializer.Serialize(new
    {
        timestamp = at.ToString("O"), type = "event_msg",
        payload = new
        {
            type = "token_count", info = (object?)null,
            rate_limits = new
            {
                limit_id = "codex", plan_type = "pro",
                primary = new { used_percent = used, window_minutes = 10080, resets_at = at.AddDays(2).ToUnixTimeSeconds() }
            }
        }
    }) + "\n";

    /// <summary>An old session taken up again by a program that never closes the file.</summary>
    public static Task HeldOpenGrowthAsync() => InventoryRegressionSpecs.WithInventoryAsync(async home =>
    {
        var sessions = Path.Combine(home, "sessions");
        var old = DateTimeOffset.UtcNow.AddDays(-20);
        var path = InventoryRegressionSpecs.WriteRollout(Path.Combine(sessions, "2026"), 1, old);
        InventoryRegressionSpecs.WriteRollout(Path.Combine(sessions, "2026"), 2, old);
        var repo = new TelemetryRepository(Path.Combine(home, "spec.db"));
        await repo.InitializeAsync();
        var parser = new CodexEventParser();
        var ledger = new CodexResponseLedgerService(repo, [sessions]) { ColdFileTiering = true };
        var rates = new CodexRateLimitObservationCollector(repo,
            new CodexRateLimitObservationCollectorOptions { Roots = [sessions], ColdFileTiering = true });
        var history = new CodexHistoryBackfill(parser, repo);
        var quota = new CodexQuotaHistoryBackfill(parser, repo);
        var speed = new CodexSpeedMonitor(sessions);
        var options = new HistoryBackfillOptions
        {
            SessionsRoot = sessions, Enabled = true, OnlyWhenIdle = false, MinimumFileAge = TimeSpan.Zero,
            DelayBetweenChunksMilliseconds = 0
        };
        for (var settle = 0; settle < 2; settle++)
        {
            await ledger.SweepOnceAsync();
            await rates.RunPassAsync();
            await history.RunBatchAsync(options, isSystemIdle: true);
            await quota.RunBatchAsync(options, isSystemIdle: true);
            await speed.ScanAsync(DateTimeOffset.UtcNow);
        }

        using var writer = OpenWriter(path);
        // Each reader opens the file, which refreshes its folder entry: grow it again for the next one.
        void Grow(string text)
        {
            Put(writer, text);
            var listed = new DirectoryInfo(Path.GetDirectoryName(path)!).EnumerateFiles().Single(f => f.FullName == path);
            Expect(!OperatingSystem.IsWindows() || listed.Length < writer.Length,
                "The fixture must show a folder entry that lags its open file.");
        }

        var now = DateTimeOffset.UtcNow;
        Grow(InventoryRegressionSpecs.Turn(now.AddMinutes(-3), "resumed-1", 21));
        Expect((await ledger.SweepOnceAsync()).ResponsesInserted == 1, "The response ledger missed a resumed session.");
        Grow(Quota(now.AddMinutes(-2), 41));
        Expect((await rates.RunPassAsync()).ObservationsInserted == 1, "The rate limit pass missed a resumed session.");
        Grow(Quota(now.AddSeconds(-90), 42));
        Expect((await quota.RunBatchAsync(options, isSystemIdle: true)).QuotaSamples == 2, "Quota history missed a resumed session.");
        Grow(Quota(now.AddSeconds(-80), 43));
        await history.RunBatchAsync(options, isSystemIdle: true);
        Expect((await repo.GetHistoryBackfillCheckpointsAsync(default))[path].ByteOffset == writer.Length,
            "The history sweep missed a resumed session.");
        Grow(InventoryRegressionSpecs.Turn(now.AddSeconds(-60), "resumed-2", 31));
        await speed.ScanAsync(now);
        Expect(speed.GetSnapshot(1, now).Points.Sum(x => x.OutputTokens) == 52, "The speed monitor missed a resumed session.");

        // Growth on an untouched file still ends the batch as incomplete.
        Grow("{\"unfinished\":");
        var end = CodexHistoryBackfill.RefreshAvailableFiles([new DirectoryInfo(Path.GetDirectoryName(path)!)
            .EnumerateFiles().Single(f => f.FullName == path)]).Single();
        Expect(end.Length == writer.Length, "Batch-end coverage used the length of the folder entry.");
    });

    /// <summary>
    /// NTFS tells a folder watcher about growth behind an open handle only when something brings the
    /// folder entry up to date. Whole-tree rounds always did that; the cheap query alone would not.
    /// </summary>
    public static Task WatcherHearsHeldOpenGrowthAsync() => InventoryRegressionSpecs.WithInventoryAsync(async home =>
    {
        if (!OperatingSystem.IsWindows()) return;
        var sessions = Path.Combine(home, "sessions");
        var path = InventoryRegressionSpecs.WriteRollout(Path.Combine(sessions, "2026"), 1, DateTimeOffset.UtcNow.AddDays(-20));
        var scanner = new SafeSourceTreeScanner(new SourcePathStatusRegistry());
        using var heard = new SemaphoreSlim(0);
        using var watcher = new FileSystemWatcher(sessions, "*.jsonl")
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        watcher.Changed += (_, change) =>
        {
            if (string.Equals(change.FullPath, path, StringComparison.OrdinalIgnoreCase)) heard.Release();
        };
        watcher.EnableRaisingEvents = true;
        using var writer = OpenWriter(path);
        var listed = CodexResponseLedgerService.EnumerateRollouts(sessions).ToArray();
        var rounds = new Action[]
        {
            () => scanner.Scan(sessions, "*.jsonl", "spec"),
            () => { foreach (var file in CodexResponseLedgerService.EnumerateRollouts(sessions)) file.RefreshLive(); },
            // A manifest kept over several batches asks the same objects again.
            () => CodexHistoryBackfill.RefreshAvailableFiles(listed),
            () => CodexHistoryBackfill.RefreshAvailableFiles(listed)
        };
        for (var round = 0; round < rounds.Length; round++)
        {
            Put(writer, "{\"line\":1}\n");
            await Task.Delay(100);
            while (heard.Wait(0)) { }
            Put(writer, "{\"line\":2}\n");
            rounds[round]();
            Expect(await heard.WaitAsync(TimeSpan.FromSeconds(10)), $"Round {round} left the folder watcher unaware of the growth.");
        }
    });

    /// <summary>Whatever happens to the files, a scan answers what listings plus full refreshes answer.</summary>
    public static Task SameAnswersAsync() => InventoryRegressionSpecs.WithInventoryAsync(home =>
    {
        foreach (var seed in new[] { 1, 2, 3 })
        {
            var random = new Random(seed);
            var root = Path.Combine(home, "tree" + seed);
            var folders = new[] { "sessions/2026/11", "sessions/2026/12", "archived_sessions" }
                .Select(name => Directory.CreateDirectory(Path.Combine(root, name)).FullName).ToArray();
            var writers = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
            var kept = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
            var cheap = new SafeSourceTreeScanner(new SourcePathStatusRegistry());
            var full = new SafeSourceTreeScanner(new SourcePathStatusRegistry(), new FullQueries());
            void Release(string path)
            {
                if (writers.Remove(path, out var writer)) writer.Dispose();
            }
            try
            {
                for (var step = 0; step < 220; step++)
                {
                    var files = folders.SelectMany(Directory.GetFiles).ToArray();
                    var path = files.Length == 0 ? null : files[random.Next(files.Length)];
                    var operation = path is null ? 0 : random.Next(11);
                    switch (operation)
                    {
                        case 0: // a new file, sometimes the compressed twin of an existing one
                            var fresh = path is not null && path.EndsWith(".jsonl") && random.Next(2) == 0
                                ? path + ".zst"
                                : Path.Combine(folders[random.Next(3)], $"rollout-{random.Next(12)}.jsonl");
                            if (!File.Exists(fresh) && !Directory.Exists(fresh)) File.WriteAllText(fresh, new string('n', random.Next(200)));
                            break;
                        case 1 or 2: // a writer that keeps its handle
                            if (!writers.TryGetValue(path!, out var writer)) writers[path!] = writer = OpenWriter(path!);
                            Put(writer, new string('w', random.Next(1, 300)));
                            break;
                        case 3:
                            using (var once = OpenWriter(path!)) Put(once, "closed at once");
                            break;
                        case 4 or 5: // other content, same length; in one of two cases the old time comes back too
                            var stamp = File.GetLastWriteTimeUtc(path!);
                            using (var same = new FileStream(path!, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                                same.Write(new byte[(int)same.Length]);
                            if (operation == 5) File.SetLastWriteTimeUtc(path!, stamp);
                            break;
                        case 6: // another file of the same length takes the name
                            Release(path!);
                            File.WriteAllText(path! + ".new", new string('r', (int)new FileInfo(path!).Length));
                            File.Move(path! + ".new", path!, overwrite: true);
                            break;
                        case 7: // moved to the archive, the writer still attached; or back again
                            var target = Path.Combine(folders[random.Next(3)], Path.GetFileName(path!));
                            if (File.Exists(target)) break;
                            File.Move(path!, target);
                            if (writers.Remove(path!, out var moved)) writers[target] = moved;
                            break;
                        case 8:
                            Release(path!);
                            File.Delete(path!);
                            break;
                        case 9:
                            using (var cut = new FileStream(path!, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                                cut.SetLength(cut.Length / 2);
                            break;
                        case 10:
                            if (OperatingSystem.IsWindows())
                                File.SetAttributes(path!, File.GetAttributes(path!) ^ FileAttributes.Hidden);
                            break;
                    }

                    // The cheap side goes first: a full refresh would bring the folder entries up to date for it.
                    foreach (var known in kept.Values) known.RefreshLive();
                    var actual = cheap.Scan(root, "*.jsonl*", "spec");
                    var expected = full.Scan(root, "*.jsonl*", "spec");
                    Expect(actual.Files.Select(Seen).SequenceEqual(expected.Files.Select(Seen))
                        && actual.Failures == expected.Failures && actual.DirectoriesVisited == expected.DirectoriesVisited,
                        $"Seed {seed}, step {step}, operation {operation}: the scan differs from full refreshes.");
                    foreach (var (name, known) in kept)
                    {
                        var truth = new FileInfo(name);
                        truth.Refresh();
                        Expect(Seen(known) == Seen(truth),
                            $"Seed {seed}, step {step}, operation {operation}: a kept file object differs from a full refresh.");
                    }
                    foreach (var file in actual.Files) kept.TryAdd(file.FullName, file);
                }
            }
            finally
            {
                foreach (var writer in writers.Values) writer.Dispose();
            }
        }
        return Task.CompletedTask;
    });

    /// <summary>A folder that cannot be read for a while loses nothing that was written meanwhile.</summary>
    public static Task UnreadableFolderAsync() => InventoryRegressionSpecs.WithInventoryAsync(home =>
    {
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
        var root = Directory.CreateDirectory(Path.Combine(home, "sessions"));
        var closed = root.CreateSubdirectory("closed");
        var path = Path.Combine(closed.FullName, "a.jsonl");
        File.WriteAllText(path, "one\n");
        File.WriteAllText(Path.Combine(root.FullName, "b.jsonl"), "other\n");
        var scanner = new SafeSourceTreeScanner(new SourcePathStatusRegistry());
        Expect(scanner.Scan(root.FullName, "*.jsonl", "spec").Files.Count == 2, "Expected both files.");
        using (var writer = OpenWriter(path))
        {
            InventoryRegressionSpecs.WithDeniedAccess(closed, System.Security.AccessControl.FileSystemRights.ListDirectory, () =>
            {
                Put(writer, "two\n");
                var blocked = scanner.Scan(root.FullName, "*.jsonl", "spec");
                Expect(blocked.Failures > 0 && blocked.Files.Single().Name == "b.jsonl",
                    "An unreadable folder must be reported and must not hide its neighbours.");
            });
            var back = scanner.Scan(root.FullName, "*.jsonl", "spec");
            Expect(back.Failures == 0 && back.Files.Single(f => f.Name == "a.jsonl").Length == writer.Length,
                "A folder that became readable again came back with its old length.");
        }
        return Task.CompletedTask;
    });

    /// <summary>Several readers at once: nobody gets a length older than its own question.</summary>
    public static Task NeverOlderThanTheQuestionAsync() => InventoryRegressionSpecs.WithInventoryAsync(async home =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(home, "sessions"));
        var path = Path.Combine(folder.FullName, "busy.jsonl");
        using var writer = OpenWriter(path);
        long written = 0;
        var asked = new int[4];
        using var stop = new CancellationTokenSource();
        // Threads of their own, and an end by count: the runner may give all of this one processor.
        var readers = asked.Select((_, index) => Task.Factory.StartNew(() =>
        {
            var kept = new FileInfo(path);
            while (!stop.IsCancellationRequested)
            {
                var before = Volatile.Read(ref written);
                var listed = folder.EnumerateFiles().Single();
                listed.RefreshLive();
                kept.RefreshLive();
                Expect(listed.Length >= before && kept.Length >= before, "A reader got a length from before its question.");
                Interlocked.Increment(ref asked[index]);
            }
        }, TaskCreationOptions.LongRunning)).ToArray();
        var random = new Random(7);
        for (var line = 0; line < 200_000 && asked.Any(static count => count < 500) && !readers.Any(r => r.IsFaulted); line++)
        {
            writer.Write(new byte[random.Next(1, 4000)]);
            Volatile.Write(ref written, writer.Length);
            if (random.Next(20) == 0) Thread.Sleep(1);
        }
        stop.Cancel();
        await Task.WhenAll(readers);
        Expect(asked.All(static count => count >= 500), "A reader hardly got to ask.");
    });

    public static Task ExistsAsync() => InventoryRegressionSpecs.WithInventoryAsync(home =>
    {
        var file = Path.Combine(home, "a.jsonl");
        File.WriteAllText(file, "x");
        var deep = home;
        while (deep.Length < 280) deep = Path.Combine(deep, new string('d', 50));
        Directory.CreateDirectory(deep);
        var far = Path.Combine(deep, "far.jsonl");
        File.WriteAllText(far, "x");
        foreach (var path in new[]
                 {
                     file, file.ToUpperInvariant(), file + " ", file + ".", file + ".zst", home, home + Path.DirectorySeparatorChar,
                     Path.Combine(home, "gone", "a.jsonl"), Path.Combine(file, "below.jsonl"), far, far + "x", string.Empty, "a?b.jsonl"
                 })
        {
            Expect(SourceFileStat.Exists(path) == File.Exists(path), "Existence differs from the framework: " + path.Replace(home, "~"));
        }
        var known = new FileInfo(far);
        File.AppendAllText(far, "y");
        known.RefreshLive();
        Expect(known.Length == 2, "A long path was not refreshed.");
        return Task.CompletedTask;
    });

    /// <summary>One file with a time that no DateTime can hold must not end the round of all the others.</summary>
    public static Task ImpossibleTimeAsync() => InventoryRegressionSpecs.WithInventoryAsync(home =>
    {
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
        var folder = Directory.CreateDirectory(Path.Combine(home, "times")).FullName;
        foreach (var name in new[] { "a", "b", "c" }) File.WriteAllText(Path.Combine(folder, name + ".jsonl"), "x");
        using (var handle = File.OpenHandle(Path.Combine(folder, "b.jsonl"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            var beyond = DateTime.MaxValue.ToFileTimeUtc() + 10_000_000;
            Expect(SetFileTime(handle, ref beyond, IntPtr.Zero, IntPtr.Zero), "The time was not set.");
        }
        for (var round = 1; round <= 2; round++)
        {
            var files = new SafeSourceTreeScanner(new SourcePathStatusRegistry()).Scan(folder, "*.jsonl", "spec", default).Files;
            Expect(files.Count == 3 && files.All(file => file.Length == round), $"Round {round}: {files.Count} files.");
            foreach (var file in files) File.AppendAllText(file.FullName, "y");
        }
        return Task.CompletedTask;
    });

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileTime(Microsoft.Win32.SafeHandles.SafeFileHandle file, ref long creation, IntPtr access, IntPtr write);
}
