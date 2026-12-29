using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using TokenScope.Core.T3Code;

/// <summary>
/// Cold-file tiering for the Antigravity transcript ledger. Full rounds list
/// every brain root; rounds inside the thirty-second interval check only the
/// hot set and can take the last full round's completeness away, never restore it.
/// </summary>
internal static class AntigravityLedgerTieringSpecs
{
    private const string Model = "gemini-4-neon-xhigh";
    private static readonly DateTimeOffset At = new(2026, 12, 16, 23, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await SwitchOffAlwaysFullAsync();
        await FirstFullThenHotWithinTheIntervalAsync();
        await HotAppendReadsInHotRoundAsync();
        await ColdAppendWaitsForFullRoundAsync();
        await RequiredFullRoundReadsColdAppendAtOnceAsync();
        await HotRoundKeepsDeletedFileUntilFullRoundAsync();
        await HotRoundTakesCompletenessAwayAsync();
        await LossyTranscriptDoesNotForceFullRoundsAsync();
        await UnlistableDirectoryForcesFullRoundAsync();
        await ClockRollbackForcesFullRoundAsync();
        await EveryFullRoundSeesLiveValuesAsync();
        await MissingAndMovedAsync();
    }

    private static Task SwitchOffAlwaysFullAsync() => WithLedgerAsync(false, (root, ledger, clock) =>
    {
        Expect(!ledger.ColdFileTiering, "ColdFileTiering must default to off.");
        WriteTranscript(root, "conv-a", Step(At.AddMinutes(-60), 10));
        var first = ledger.ReadSnapshot(At);
        Expect(first.Steps.Length == 1 && first.Ledger.Complete,
            $"off/first: the first round did not read the transcript ({first.Steps.Length}).");
        clock.Advance(1_000);
        WriteTranscript(root, "conv-b", Step(At.AddMinutes(-59), 20));
        var second = ledger.ReadSnapshot(At);
        Expect(second.Steps.Length == 2 && second.Ledger.Complete,
            $"off/second: a new conversation was not found by the next round ({second.Steps.Length}).");
        return Task.CompletedTask;
    });

    private static Task FirstFullThenHotWithinTheIntervalAsync() => WithLedgerAsync(true, (root, ledger, clock) =>
    {
        // A cold transcript proves the first round lists every root, not only the hot set.
        var cold = WriteTranscript(root, "conv-a", Step(At.AddMinutes(-60), 10));
        File.SetLastWriteTimeUtc(cold, DateTime.UtcNow.AddMinutes(-30));
        var started = clock.Read();
        var first = ledger.ReadSnapshot(At);
        Expect(first.Steps.Length == 1 && first.Ledger.Complete,
            $"on/first: the first round was not a full round ({first.Steps.Length}).");
        WriteTranscript(root, "conv-b", Step(At.AddMinutes(-59), 20));
        clock.Set(started + 2_000);
        var hot = ledger.ReadSnapshot(At);
        Expect(hot.Steps.Length == 1 && hot.Ledger.Complete,
            $"on/hot: a new conversation was listed inside the interval ({hot.Steps.Length}).");
        clock.Set(started + 29_999);
        var stillHot = ledger.ReadSnapshot(At);
        Expect(stillHot.Steps.Length == 1,
            $"on/before-interval: 29.999 seconds after the full round was not hot ({stillHot.Steps.Length}).");
        clock.Set(started + 30_000);
        var full = ledger.ReadSnapshot(At);
        Expect(full.Steps.Length == 2 && full.Ledger.Complete,
            $"on/after-interval: thirty seconds after the full round was not full ({full.Steps.Length}).");
        return Task.CompletedTask;
    });

    private static Task HotAppendReadsInHotRoundAsync() => WithLedgerAsync(true, (root, ledger, clock) =>
    {
        WriteTranscript(root, "conv-a", Step(At.AddMinutes(-60), 10));
        var first = ledger.ReadSnapshot(At);
        Expect(first.Steps.Length == 1, $"append/first: unexpected step count {first.Steps.Length}.");
        File.AppendAllText(TranscriptPath(root, "conv-a"), Step(At.AddMinutes(-30), 25) + Environment.NewLine);
        clock.Advance(2_000);
        var hot = ledger.ReadSnapshot(At);
        Expect(hot.Steps.Length == 2 && hot.Steps.Sum(static step => step.TotalTokens) == 35,
            $"append/hot: the hot round did not read the appended step ({hot.Steps.Length}).");
        return Task.CompletedTask;
    });

    private static Task ColdAppendWaitsForFullRoundAsync() => WithLedgerAsync(true, (root, ledger, clock) =>
    {
        var path = WriteTranscript(root, "conv-a", Step(At.AddMinutes(-60), 10));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-30));
        var started = clock.Read();
        var first = ledger.ReadSnapshot(At);
        Expect(first.Steps.Length == 1, $"cold/first: the full round did not read the cold transcript ({first.Steps.Length}).");
        // A transcript parsed by a full round stays hot until the next one; that one parses nothing
        // and leaves it cold.
        clock.Set(started + 30_000);
        var settled = ledger.ReadSnapshot(At);
        Expect(settled.Steps.Length == 1, $"cold/settled: unexpected step count {settled.Steps.Length}.");
        File.AppendAllText(path, Step(At.AddMinutes(-59), 25) + Environment.NewLine);
        clock.Advance(2_000);
        var hot = ledger.ReadSnapshot(At);
        Expect(hot.Steps.Length == 1,
            $"cold/hot: a cold transcript was read inside the full-round interval ({hot.Steps.Length}).");
        clock.Set(started + 60_000);
        var full = ledger.ReadSnapshot(At);
        Expect(full.Steps.Length == 2 && full.Steps.Sum(static step => step.TotalTokens) == 35,
            $"cold/full: the full round did not read the appended cold transcript ({full.Steps.Length}).");
        return Task.CompletedTask;
    });

    // The T3 turns name the transcripts: when they change, the next read lists everything, so a turn
    // is never excluded as overlapping steps that were not read yet.
    private static Task RequiredFullRoundReadsColdAppendAtOnceAsync() => WithLedgerAsync(true, (root, ledger, clock) =>
    {
        var path = WriteTranscript(root, "conv-a", Step(At.AddMinutes(-60), 10));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-30));
        var started = clock.Read();
        ledger.ReadSnapshot(At);
        clock.Set(started + 30_000);
        ledger.ReadSnapshot(At);
        File.AppendAllText(path, Step(At.AddMinutes(-59), 25) + Environment.NewLine);
        WriteTranscript(root, "conv-new", Step(At.AddMinutes(-58), 40));
        clock.Advance(2_000);
        ledger.RequireFullRound();
        var read = ledger.ReadSnapshot(At);
        Expect(read.Steps.Length == 3 && read.Steps.Sum(static step => step.TotalTokens) == 75 && read.Ledger.Complete,
            $"required/full: a required full round did not read the cold append and the new conversation ({read.Steps.Length}).");
        clock.Advance(2_000);
        WriteTranscript(root, "conv-later", Step(At.AddMinutes(-57), 5));
        var hot = ledger.ReadSnapshot(At);
        Expect(hot.Steps.Length == 3, $"required/hot: the requirement was not consumed by one round ({hot.Steps.Length}).");
        return Task.CompletedTask;
    });

    private static Task HotRoundKeepsDeletedFileUntilFullRoundAsync() => WithLedgerAsync(true, (root, ledger, clock) =>
    {
        WriteTranscript(root, "conv-a", Step(At.AddMinutes(-60), 10));
        var cold = WriteTranscript(root, "conv-b", Step(At.AddMinutes(-59), 20));
        File.SetLastWriteTimeUtc(cold, DateTime.UtcNow.AddMinutes(-30));
        var first = ledger.ReadSnapshot(At);
        Expect(first.Steps.Length == 2, $"deleted/first: unexpected step count {first.Steps.Length}.");
        File.Delete(TranscriptPath(root, "conv-a"));
        clock.Advance(2_000);
        var hot = ledger.ReadSnapshot(At);
        Expect(hot.Steps.Length == 2 && hot.Steps.Any(static step => step.ConversationId == "conv-a"),
            "deleted/hot: a hot round removed a deleted transcript.");
        clock.Advance(2_000);
        var full = ledger.ReadSnapshot(At);
        Expect(full.Steps.Length == 1 && full.Steps[0].ConversationId == "conv-b",
            $"deleted/full: the full round did not remove the deleted transcript ({full.Steps.Length}).");
        return Task.CompletedTask;
    });

    // A hot round that cannot read a changed transcript, or reads one with a lost line, does not
    // repeat the last full round's claim of completeness.
    private static Task HotRoundTakesCompletenessAwayAsync() => WithLedgerAsync(true, (root, ledger, clock) =>
    {
        var path = WriteTranscript(root, "conv-a", Step(At.AddMinutes(-60), 10));
        var first = ledger.ReadSnapshot(At);
        Expect(first.Steps.Length == 1 && first.Ledger.Complete,
            $"claim/first: unexpected snapshot ({first.Steps.Length}, complete={first.Ledger.Complete}).");
        File.AppendAllText(path, Step(At.AddMinutes(-59), 25) + Environment.NewLine);
        clock.Advance(2_000);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var failed = ledger.ReadSnapshot(At);
            Expect(failed.Steps.Length == 1 && !failed.Ledger.Complete,
                $"claim/unreadable: a hot round that could not read a changed transcript still claimed completeness ({failed.Steps.Length}, complete={failed.Ledger.Complete}).");
        }

        clock.Advance(2_000);
        var mended = ledger.ReadSnapshot(At);
        Expect(mended.Steps.Length == 2 && mended.Ledger.Complete,
            $"claim/mended: the round after an unreadable transcript did not read it ({mended.Steps.Length}, complete={mended.Ledger.Complete}).");

        // A token line that cannot be parsed and is followed by another line is lost for good.
        File.AppendAllText(path, "{\"input_tokens\": 7, \"created_at\": " + Environment.NewLine
            + Step(At.AddMinutes(-58), 5) + Environment.NewLine);
        clock.Advance(2_000);
        var lossy = ledger.ReadSnapshot(At);
        Expect(lossy.Steps.Length == 3 && !lossy.Ledger.Complete,
            $"claim/lossy: a hot round that lost a line still claimed completeness ({lossy.Steps.Length}, complete={lossy.Ledger.Complete}).");
        return Task.CompletedTask;
    });

    // A transcript with a line that can never be counted keeps the snapshot incomplete, but it must
    // not turn every round into a full one.
    private static Task LossyTranscriptDoesNotForceFullRoundsAsync() => WithLedgerAsync(true, (root, ledger, clock) =>
    {
        var path = TranscriptPath(root, "conv-a");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{\"input_tokens\": 7, \"created_at\": " + Environment.NewLine
            + Step(At.AddMinutes(-60), 10) + Environment.NewLine);
        var first = ledger.ReadSnapshot(At);
        Expect(first.Steps.Length == 1 && !first.Ledger.Complete,
            $"lossy/first: unexpected snapshot ({first.Steps.Length}, complete={first.Ledger.Complete}).");
        WriteTranscript(root, "conv-b", Step(At.AddMinutes(-59), 20));
        clock.Advance(2_000);
        var hot = ledger.ReadSnapshot(At);
        Expect(hot.Steps.Length == 1 && !hot.Ledger.Complete,
            $"lossy/hot: a lossy transcript forced a full round ({hot.Steps.Length}, complete={hot.Ledger.Complete}).");
        return Task.CompletedTask;
    });

    private static Task UnlistableDirectoryForcesFullRoundAsync() => WithLedgerAsync(true, (root, ledger, clock) =>
    {
        WriteTranscript(root, "conv-a", Step(At.AddMinutes(-60), 10));
        var started = clock.Read();
        var first = ledger.ReadSnapshot(At);
        Expect(first.Steps.Length == 1 && first.Ledger.Complete,
            $"unreadable/first: unexpected snapshot ({first.Steps.Length}, complete={first.Ledger.Complete}).");
        WriteTranscript(root, "conv-b", Step(At.AddMinutes(-59), 20));
        if (OperatingSystem.IsWindows())
        {
            WithDeniedListDirectory(new DirectoryInfo(root), () =>
            {
                clock.Set(started + 60_000);
                var failed = ledger.ReadSnapshot(At);
                Expect(!failed.Ledger.Complete,
                    "unreadable/full: a root that could not be listed was still claimed complete.");
            });
        }
        else
        {
            clock.Set(started + 60_000);
            ledger.ReadSnapshot(At);
        }

        clock.Advance(2_000);
        var next = ledger.ReadSnapshot(At);
        Expect(next.Steps.Length == 2 && next.Ledger.Complete,
            $"unreadable/next: the round after an unlistable root was not full ({next.Steps.Length}, complete={next.Ledger.Complete}).");
        return Task.CompletedTask;
    });

    private static Task ClockRollbackForcesFullRoundAsync() => WithLedgerAsync(true, (root, ledger, clock) =>
    {
        WriteTranscript(root, "conv-a", Step(At.AddMinutes(-60), 10));
        var first = ledger.ReadSnapshot(At);
        Expect(first.Steps.Length == 1, $"rollback/first: unexpected step count {first.Steps.Length}.");
        clock.Advance(1_000);
        var hot = ledger.ReadSnapshot(At);
        Expect(hot.Steps.Length == 1, $"rollback/hot: expected a hot round ({hot.Steps.Length}).");
        WriteTranscript(root, "conv-b", Step(At.AddMinutes(-59), 20));
        clock.Advance(-1_500);
        var full = ledger.ReadSnapshot(At);
        Expect(full.Steps.Length == 2, "rollback/full: a backward clock step did not make the full round due.");
        clock.Advance(500);
        var hotAgain = ledger.ReadSnapshot(At);
        Expect(hotAgain.Steps.Length == 2, $"rollback/hot-again: expected a hot round ({hotAgain.Steps.Length}).");
        return Task.CompletedTask;
    });

    // A full round asks for each file without opening it. Neither a writer that keeps its handle open, nor a file that
    // went and came back, may be taken for unchanged.
    private static Task EveryFullRoundSeesLiveValuesAsync() => WithLedgerAsync(false, (root, ledger, clock) =>
    {
        var path = WriteTranscript(root, "conv-a", Step(At.AddMinutes(-60), 10));
        WriteTranscript(root, "conv-b", Step(At.AddMinutes(-59), 5));
        long Total() { clock.Advance(1_000); return ledger.ReadSnapshot(At).Steps.Sum(step => step.TotalTokens); }
        Expect(Total() == 15 && Total() == 15, "live/first: the first rounds do not agree.");
        using (var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0))
            for (var n = 1; n <= 3; n++)
            {
                writer.Write(System.Text.Encoding.UTF8.GetBytes(Step(At.AddMinutes(-58 + n), 100) + "\n"));
                var total = Total();
                Expect(total == 15 + n * 100, $"live/open handle: {total} after {n} more.");
            }
        File.Delete(path);
        Expect(Total() == 5, "live/deleted: a deleted transcript still counts.");
        WriteTranscript(root, "conv-a", Step(At.AddMinutes(-50), 40));
        Expect(Total() == 45, "live/back: a transcript that came back was not read.");
        return Task.CompletedTask;
    });

    private static Task MissingAndMovedAsync() => WithLedgerAsync(false, (root, ledger, _) =>
    {
        void Compare()
        {
            var current = ledger.ReadSnapshot(At);
            var fresh = new AntigravityTranscriptLedger([root]).ReadSnapshot(At);
            Expect(current.Ledger.Complete == fresh.Ledger.Complete && current.Steps.SequenceEqual(fresh.Steps),
                "A full listing disagreed with a fresh transcript reader.");
        }
        var folder = Directory.CreateDirectory(Path.Combine(root, "first"));
        Compare();
        var file = WriteTranscript(root, "first", Step(At.AddMinutes(-2), 6), Step(At.AddMinutes(-1), 2));
        Compare();
        Expect(ledger.ReadSnapshot(At).Steps.Length == 2, "The first transcript was missed.");
        File.WriteAllText(file, "");
        Compare();
        File.Move(file, file + ".old");
        Compare();
        WriteTranscript(root, "first", Step(At.AddMinutes(-1), 12));
        Compare();
        folder.MoveTo(Path.Combine(root, "second"));
        Compare();
        Expect(ledger.ReadSnapshot(At).Steps.Single().TotalTokens == 12, "Lost the renamed conversation.");
        return Task.CompletedTask;
    });

    private static async Task WithLedgerAsync(
        bool coldFileTiering,
        Func<string, AntigravityTranscriptLedger, ManualClock, Task> run)
    {
        var root = Directory.CreateTempSubdirectory("tokenscope-ag-tiering-").FullName;
        var clock = new ManualClock();
        try
        {
            var plain = new AntigravityTranscriptLedger([root]);
            Expect(!plain.ColdFileTiering, "ColdFileTiering must default to off.");
            var ledger = new AntigravityTranscriptLedger([root])
            {
                ColdFileTiering = coldFileTiering,
                MonotonicMilliseconds = clock.Read
            };
            await run(root, ledger, clock);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void WithDeniedListDirectory(DirectoryInfo directory, Action test)
    {
        const AccessControlSections section = AccessControlSections.Access;
        var security = directory.GetAccessControl(section);
        var original = security.GetSecurityDescriptorBinaryForm();
        using var current = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new FileSystemAccessRule(current.User!, FileSystemRights.ListDirectory,
            InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
        try
        {
            directory.SetAccessControl(security);
            test();
        }
        finally
        {
            security.SetSecurityDescriptorBinaryForm(original, section);
            directory.SetAccessControl(security);
        }
    }

    private sealed class ManualClock
    {
        private long _milliseconds = 1_000_000;

        public long Read() => _milliseconds;

        public void Set(long value) => _milliseconds = value;

        public void Advance(long delta) => _milliseconds += delta;
    }

    private static string TranscriptPath(string root, string conversation) =>
        Path.Combine(root, conversation, ".system_generated", "logs", "transcript.jsonl");

    private static string WriteTranscript(string root, string conversation, params string[] lines)
    {
        var path = TranscriptPath(root, conversation);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines);
        return path;
    }

    private static string Step(DateTimeOffset at, long fresh) => JsonSerializer.Serialize(new
    {
        type = "PLANNER_RESPONSE",
        created_at = at.ToString("O"),
        model = Model,
        input_tokens = fresh,
        cache_read_tokens = 0,
        output_tokens = 0
    });

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
