using System.Diagnostics;
using System.Runtime.Versioning;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Collectors;
using TokenScope.Core.Configuration;
using TokenScope.Core.History;
using TokenScope.Core.Ingestion;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

internal static class InventoryRegressionSpecs
{
    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // Every ACL, junction, source and target is private to this one freshly
    // created temp tree. Never enumerate or clean up another run's artifacts.
    public static Task CheckPathSemanticsAsync()
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-reparse-");
        try
        {
            var root = home.CreateSubdirectory("sessions");
            var options = new HistoryBackfillOptions { SessionsRoot = root.FullName };
            // Check the gate with strings only. Even a failed network stat can start WSL.
            foreach (var path in new[] { @"\\wsl.localhost\fixture\x", @"\\wsl$\fixture\x", @"\\?\C:\x", @"C:x" })
                Expect(!SourceFileStat.IsDrivePath(path), "A provider or device path entered the drive fast path.");
            void Compare(string path, bool activePath, long discovered, string? forbiddenMemo = null)
            {
                var memo = new HashSet<string>(StringComparer.Ordinal);
                var inventory = new[] { (path, new ActiveFileProgress(3, 1, "budget_paused")) };
                foreach (var cache in new HashSet<string>?[] { null, memo, memo })
                {
                    var lane = new ActiveHistoryLane();
                    Expect(CodexHistoryBackfill.IsActivePath(path, options, checkedDirectories: cache) == activePath,
                        "Inventory and direct reparse checks disagreed.");
                    lane.Discover(inventory, options, cache);
                    Expect(lane.Snapshot(null).FileCount == discovered, "Unexpected discovery through an ancestor.");
                    Expect(!memo.Contains(path) && (forbiddenMemo is null || !memo.Contains(forbiddenMemo)),
                        "A missing, restricted or reparse path was cached.");
                }
            }

            var absent = Path.Combine(root.FullName, "missing");
            Compare(Path.Combine(absent, "child.jsonl"), true, 0, absent);
            Compare(Path.Combine(root.FullName, "missing.jsonl"), true, 0);
            var normal = root.CreateSubdirectory("normal");
            var leaf = Path.Combine(normal.FullName, "changed.jsonl");
            var checkedDirectories = new HashSet<string>(StringComparer.Ordinal);
            var progress = new[] { (leaf, new ActiveFileProgress(3, 3, null, Complete: true)) };
            void CheckLeaf(long expected)
            {
                var lane = new ActiveHistoryLane();
                lane.Discover(progress, options, checkedDirectories);
                Expect(lane.Snapshot(null).FileCount == expected && !checkedDirectories.Contains(leaf),
                    "A memoized parent must not hide a removed, replaced or restored leaf.");
            }
            File.WriteAllText(leaf, "{}\n");
            CheckLeaf(1);
            File.Move(leaf, leaf + ".moved");
            CheckLeaf(0);
            Directory.CreateDirectory(leaf);
            CheckLeaf(0);
            Directory.Delete(leaf);
            File.Move(leaf + ".moved", leaf);
            CheckLeaf(1);
            // The parent is already in the batch. A leaf can still disappear, reappear
            // as a directory, or point to a different file between successive checks.
            var random = new Random(59);
            for (var step = 0; step < 48; step++)
            {
                if (File.Exists(leaf)) File.Delete(leaf);
                else if (Directory.Exists(leaf)) Directory.Delete(leaf);
                switch (random.Next(4))
                {
                    case 0: File.WriteAllText(leaf, ""); break;
                    case 1: File.WriteAllText(leaf, "more"); break;
                    case 2: Directory.CreateDirectory(leaf); break;
                }
                var expected = File.Exists(leaf) && (File.GetAttributes(leaf) & FileAttributes.ReparsePoint) == 0;
                CheckLeaf(expected ? 1 : 0);
                Compare(leaf, true, expected ? 1 : 0);
            }
            if (Directory.Exists(leaf)) Directory.Delete(leaf);
            File.WriteAllText(leaf, "back");
            var target = Path.Combine(normal.FullName, "target.jsonl");
            File.WriteAllText(target, "linked");
            var symbolic = Path.Combine(normal.FullName, "symbolic.jsonl");
            try { File.CreateSymbolicLink(symbolic, target); }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { }
            catch (IOException error) when (OperatingSystem.IsWindows() && (error.HResult & 0xffff) == 1314)
            {
                Console.WriteLine("SKIP file symlink creation requires a Windows privilege.");
            }
            if (File.Exists(symbolic))
            {
                Compare(symbolic, false, 0);
                Expect(!ActiveHistoryLane.IsPresentActiveFile(symbolic, options, checkedDirectories),
                    "A checked parent hid a symbolic link.");
                File.Delete(symbolic);
            }
            var deep = normal.FullName;
            while (deep.Length < 260) deep = Path.Combine(deep, new string('d', 40));
            Directory.CreateDirectory(deep);
            var far = Path.Combine(deep, "long.jsonl");
            File.WriteAllText(far, "long");
            Expect(!SourceFileStat.TryPlainAttributes(far, out _), "A long path bypassed the framework.");
            Compare(far, true, 1);
            if (OperatingSystem.IsWindows())
            {
                File.Move(leaf, leaf + ".moved");
                normal.CreateSubdirectory("target");
                CreateJunction(normal.FullName, "changed.jsonl", "target");
                try { CheckLeaf(0); }
                finally { Directory.Delete(leaf, recursive: false); }
                File.Move(leaf + ".moved", leaf);
                CheckLeaf(1);
                var restricted = root.CreateSubdirectory("restricted");
                var child = Path.Combine(restricted.FullName, "child.jsonl");
                File.WriteAllText(child, "{}\n");
                WithRestrictedAncestor(root, restricted, () =>
                {
                    Expect(!Directory.Exists(restricted.FullName) && File.Exists(child),
                        "The fixture must hide the ancestor but still allow traversal to the file.");
                    Compare(child, true, 1, restricted.FullName);
                });
                Expect(Directory.Exists(restricted.FullName), "The fixture did not restore directory access.");

                var link = Path.Combine(root.FullName, "link");
                CreateJunction(root.FullName, "link", "restricted");
                try
                {
                    Compare(Path.Combine(link, "child.jsonl"), false, 0, link);
                    Expect(!SourceFileStat.KnownMissing(Path.Combine(link, "absent.jsonl"), root.FullName),
                        "A junction was used to prove a transcript missing.");
                }
                finally
                {
                    Directory.Delete(link, recursive: false);
                }
            }
            return Task.CompletedTask;
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void WithRestrictedAncestor(DirectoryInfo root, DirectoryInfo child, Action test) =>
        WithDeniedAccess(root, FileSystemRights.ListDirectory, () =>
            WithDeniedAccess(child, FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes
                | FileSystemRights.ReadExtendedAttributes, test));

    [SupportedOSPlatform("windows")]
    internal static void WithDeniedAccess(DirectoryInfo dir, FileSystemRights rights, Action test)
    {
        const AccessControlSections section = AccessControlSections.Access;
        var security = dir.GetAccessControl(section);
        var original = security.GetSecurityDescriptorBinaryForm();
        using var current = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new FileSystemAccessRule(current.User!, rights,
            InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
        try
        {
            dir.SetAccessControl(security);
            test();
        }
        finally
        {
            security.SetSecurityDescriptorBinaryForm(original, section);
            dir.SetAccessControl(security); // Never swallow a restore failure.
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CreateJunction(string workingDirectory, string link, string target)
    {
        // Fixed relative fixture names only; no user paths are interpolated into a shell command.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            WorkingDirectory = workingDirectory,
            ArgumentList = { "/d", "/c", "mklink", "/J", link, target },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Expect(process.ExitCode == 0, "Failed to create the private directory junction.");
    }

    private static FieldInfo Field(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(name);

    internal static async Task WithInventoryAsync(Func<string, Task> run)
    {
        var home = Directory.CreateTempSubdirectory("tokenscope-inventory-");
        try
        {
            await run(home.FullName);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            home.Delete(recursive: true);
        }
    }

    private static string Line(DateTimeOffset timestamp, string type, object payload) =>
        JsonSerializer.Serialize(new { timestamp, type, payload }) + "\n";

    internal static string Turn(DateTimeOffset start, string key, int output) =>
        Line(start, "event_msg", new { type = "task_started" }) +
        Line(start.AddSeconds(1), "token_usage_record", new
        {
            response_id = key, turn_id = key, model = "test",
            usage = new { input_tokens = 1, output_tokens = output, total_tokens = output + 1 }
        });

    internal static string WriteRollout(string directory, int index, DateTimeOffset stamp, bool archive = false)
    {
        Directory.CreateDirectory(directory);
        var id = $"74000000-0000-0000-0000-{index:D12}";
        var path = Path.Combine(directory, $"rollout-2026-12-01T12-00-00-{id}.jsonl");
        var content = Line(stamp, "session_meta", new { id, model_provider = "openai", originator = "codex_cli_rs" })
            + Turn(stamp.AddSeconds(1), $"turn-{index}", 11);
        if (archive)
        {
            path += ".zst";
            using var compressor = new ZstdSharp.Compressor();
            File.WriteAllBytes(path, compressor.Wrap(Encoding.UTF8.GetBytes(content)).ToArray());
        }
        else File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, stamp.UtcDateTime);
        return path;
    }

    public static Task SweepBudgetAsync() => WithInventoryAsync(async home =>
    {
        var roots = new[] { Path.Combine(home, "sessions"), Path.Combine(home, "archive") };
        var stamp = DateTimeOffset.UtcNow.AddDays(-1);
        for (var i = 0; i < 24; i++)
            WriteRollout(roots[i / 12], i, stamp, archive: i % 2 == 0);

        // Reconstruct the old two-pass input before each unstable time sort.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        var pending = roots.SelectMany(root => new[] { "*.jsonl", "*.jsonl.zst" }
            .SelectMany(pattern => Directory.EnumerateFiles(root, pattern, options)))
            .Select(path => new FileInfo(path)).ToList();
        Expect(pending.Count == 24 && pending.Select(f => f.LastWriteTimeUtc).Distinct().Count() == 1,
            "Expected an IntroSort-size time tie.");
        Expect(roots.SelectMany(CodexResponseLedgerService.EnumerateRollouts).Select(f => f.FullName)
            .SequenceEqual(pending.Select(f => f.FullName)), "Plain/archive input order changed.");

        var repo = new TelemetryRepository(Path.Combine(home, "ledger.db"));
        await repo.InitializeAsync();
        var ledger = new CodexResponseLedgerService(repo, roots);
        // The public constructor clamps budgets to >=64 MiB. Use tiny real files.
        Field(ledger, "_maximumBytesPerSweep").SetValue(ledger, 1L);
        for (var pass = 1; pass <= 4; pass++)
        {
            var ordered = pending.ToList();
            ordered.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            var first = ordered[0];
            var outcome = await ledger.SweepOnceAsync();
            var saved = await repo.GetCodexResponseLedgerCheckpointsAsync(default);
            Expect(outcome.FilesRead == 1 && outcome.FilesFailed == 0 && outcome.MoreWorkPending
                && saved.Count == pass && saved.TryGetValue(first.FullName, out var checkpoint) && checkpoint.Completed,
                $"Sweep {pass} selected the wrong file at the byte boundary.");
            pending.Remove(first);
        }
    });

    public static Task SpeedScanAsync() => WithInventoryAsync(async home =>
    {
        Expect(!CodexSpeedMonitor.CanUseScanMetadata(TimeSpan.FromTicks(-1)), "Negative scan age was accepted.");
        foreach (var useFixture in new[] { false, true })
        {
            var root = Directory.CreateDirectory(Path.Combine(home, useFixture ? "fixture" : "physical"));
            var fixture = useFixture ? FixtureSources.Open(root.FullName) : null;
            var sessions = fixture?.CodexSessionsRoot ?? root.FullName;
            var now = DateTimeOffset.UtcNow;
            var path = WriteRollout(sessions, 1, now.AddMinutes(-1));
            var monitor = new CodexSpeedMonitor(sessions, fixture: fixture);
            await monitor.ScanAsync(now);
            Expect(monitor.GetSnapshot(1, now).Points.Sum(x => x.OutputTokens) == 11, "Missing speed seed.");

            // A prior read_metadata failure makes the status clock run just after
            // the scanner captures FileInfo. Append exactly there, not on a timer.
            var append = false;
            var observed = false;
            var statuses = new SourcePathStatusRegistry(() =>
            {
                if (append)
                {
                    append = false;
                    File.AppendAllText(path, Turn(now.AddSeconds(-20), "added", 31));
                    if (!useFixture) Thread.Sleep(120);
                    observed = true;
                }
                return DateTimeOffset.UtcNow;
            });
            statuses.RecordFailure("codex-speed", path, "read_metadata", new IOException("fixture"));
            Field(monitor, "_scanner").SetValue(monitor, new SafeSourceTreeScanner(statuses, fixture?.SourceTreeAccess));
            append = true;
            await monitor.ScanAsync(now);
            Expect(observed && monitor.GetSnapshot(1, now).Points.Sum(x => x.OutputTokens) == 42,
                useFixture ? "Fixture mode skipped its refresh." : "A slow scan reused a stale length.");
        }
    });

    public static Task ReusedManifestAsync() => WithInventoryAsync(async home =>
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(home, "sessions");
        var stamp = DateTimeOffset.UtcNow.AddHours(-1);
        var paths = Enumerable.Range(1, 4)
            .Select(i => WriteRollout(Path.Combine(root, $"set{i}"), i, stamp.AddMinutes(i))).ToArray();
        var repo = new TelemetryRepository(Path.Combine(home, "history.db"));
        await repo.InitializeAsync();
        var history = new CodexHistoryBackfill(new CodexEventParser(), repo);
        var options = new HistoryBackfillOptions
        {
            SessionsRoot = root, ScheduledSweep = true, Enabled = true, MaxFilesPerBatch = 1
        };
        var manifest = Field(history, "_activeSweepManifest");
        int Age()
        {
            var saved = manifest.GetValue(history) ?? throw new InvalidOperationException("No sweep manifest.");
            return (int)saved.GetType().GetProperty("BatchesSinceDiscovery")!.GetValue(saved)!;
        }

        var first = await history.RunBatchAsync(options, isSystemIdle: true);
        Expect(first.Status == HistoryBackfillBatchStatus.Progress && Age() == 0
            && repo.ActiveTokens.Snapshot(null).FileCount == 4, "Expected a new four-file sweep.");

        // The only move is a single synthetic-log subdirectory. The original
        // location, destination and junction target are all inside this run's temp tree.
        var link = Path.Combine(root, "set4");
        Directory.Move(link, Path.Combine(home, "held"));
        CreateJunction(home, @"sessions\set4", "held");
        try
        {
            Expect(File.Exists(paths[3]) && !CodexHistoryBackfill.IsActivePath(paths[3], options)
                && !CodexHistoryBackfill.IsActivePath(paths[3], options, checkedDirectories: new(StringComparer.Ordinal)),
                "A readable junction must be rejected with or without memoization.");
            await history.RunBatchAsync(options, isSystemIdle: true);
            Expect(Age() == 1 && repo.ActiveTokens.Snapshot(null).FileCount == 3,
                "A reused manifest trusted the previous batch's directory check.");
            var lane = new ActiveHistoryLane();
            var prior = new ActiveFileProgress(3, 1, "conflict");
            lane.Record(new FileInfo(paths[0]), prior);
            lane.Discover([(paths[0], new ActiveFileProgress(3, 3, null, Complete: true))],
                options, new(StringComparer.Ordinal));
            Expect(lane.Owns(paths[0], options) && lane.Snapshot(null).DurableBytes == 1,
                "Discovery replaced the blocked owner's progress.");
        }
        finally
        {
            Directory.Delete(link, recursive: false);
        }
    });

    public static Task ReconcileAndGrowAsync() => WithInventoryAsync(async home =>
    {
        var sessions = Path.Combine(home, "sessions");
        var stamp = DateTimeOffset.UtcNow.AddHours(-1);
        var changed = WriteRollout(sessions, 1, stamp);
        var untouched = WriteRollout(sessions, 2, stamp);
        var repo = new TelemetryRepository(Path.Combine(home, "history.db"));
        await repo.InitializeAsync();
        var options = new HistoryBackfillOptions { SessionsRoot = sessions, Enabled = true };
        var append = false;
        var statuses = new SourcePathStatusRegistry(() =>
        {
            // Inject an append on read_content recovery, between publishing the
            // changed file and refreshing coverage. The sibling is not eligible.
            if (append)
            {
                append = false;
                File.AppendAllText(untouched, "x");
            }
            return DateTimeOffset.UtcNow;
        });
        var history = new CodexHistoryBackfill(new CodexEventParser(), repo, statuses);
        await history.RunBatchAsync(options, isSystemIdle: true);
        var checkpoints = (await repo.GetHistoryBackfillCheckpointsAsync(default))
            .ToDictionary(k => k.Key, k => k.Value, StringComparer.OrdinalIgnoreCase);
        Expect(checkpoints.Count == 2 && checkpoints.Values.All(c => c.State == "complete"),
            "Expected two complete checkpoints before growth.");

        var reconcile = typeof(CodexHistoryBackfill).GetMethod("ReconcileGrownCompletedCheckpointsAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        Task<bool> Invoke(string path) => (Task<bool>)reconcile.Invoke(history,
            [new[] { new FileInfo(path) }, checkpoints, options, CancellationToken.None])!;
        Expect(await Invoke(changed), "An unchanged file should permit reuse.");
        Expect(!await Invoke(Path.Combine(sessions, "missing.jsonl")), "An absent file did not force a refresh.");
        File.AppendAllText(changed, Turn(stamp.AddMinutes(1), "next", 12));
        File.SetLastWriteTimeUtc(changed, stamp.UtcDateTime);
        Expect(!await Invoke(changed), "Writing a checkpoint must interrupt metadata reuse.");
        var saved = (await repo.GetHistoryBackfillCheckpointsAsync(default))[changed];
        Expect(saved.State == "pending" && saved.PendingReason == "source_grew_after_complete"
            && saved.FileLength == new FileInfo(changed).Length, "Grown checkpoint was not persisted.");

        statuses.RecordFailure("history", changed, "read_content", new IOException("fixture"));
        append = true;
        var result = await history.RunBatchAsync(options, isSystemIdle: true);
        var total = new FileInfo(changed).Length + new FileInfo(untouched).Length;
        Expect(!append && result.FilesTouched == 1 && result.FilesCompleted == 1
            && Math.Abs(result.CoveragePercent - 100d * (total - 1) / total) < 1e-8,
            "Growth on the untouched sibling was not reflected in end-of-batch coverage.");
    });
}
