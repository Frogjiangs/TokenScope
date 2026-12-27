using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TokenScope.Core.History;
using TokenScope.Core.IO;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

// A rollout says in its own session record, normally the first line, which session it was forked
// from. Replay asks for it again on every append to a fork child and used to read a whole history
// chunk (more than 16 MiB) for the answer. Reading the head first may only change the cost: any
// other answer would block a child or count its copied prefix twice.
internal static class ForkDeclarationHeadSpecs
{
    private const string ParentId = "e9200000-0000-4000-8000-000000000001";
    private const string ChildId = "e9200000-0000-4000-8000-000000000002";
    private const string OtherId = "e9200000-0000-4000-8000-000000000003";
    private const int HeadBytes = SharedJsonlReader.DefaultChunkBytes;
    private static readonly Process Self = Process.GetCurrentProcess();

    private readonly record struct Answer(bool Readable, bool Ambiguous, string? Parent, bool ZeroPrefix);

    // Every expectation below is the rule as it was with whole chunks, so this list also passes
    // without the head read. Only the byte count at the end needs it.
    public static async Task HeadMatchesWholeChunkAsync()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var at = DateTimeOffset.UtcNow.AddHours(-2);
            var own = Meta(at, new { id = ChildId, forked_from_id = ParentId, parent_thread_id = ParentId });
            var ancestor = Meta(at, new { id = ParentId });
            var root = Meta(at, new { id = ChildId });
            var subagent = Meta(at, new { id = ChildId, thread_source = "subagent" });
            var conflicting = Meta(at, new { id = ChildId, forked_from_id = ParentId, parent_thread_id = OtherId });
            var large = Meta(at, new { id = ChildId, forked_from_id = ParentId, text = new string('i', 300 * 1024) });
            const string damaged = "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\"\n";
            var oversized = new string('z', 70 * 1024) + "\n";
            var rest = Filler(600 * 1024);

            // 64 KiB records in 320 KiB chunks: the smallest chunk the options allow, still larger
            // than the head. The wide variant accepts a first record that the head cannot hold.
            var narrow = new HistoryBackfillOptions
            {
                SessionsRoot = directory,
                Enabled = true,
                MaxLineBytes = 64 * 1024,
                ReadChunkBytes = 320 * 1024
            }.Normalize();
            var wide = (narrow with { MaxLineBytes = 512 * 1024 }).Normalize();
            Expect(narrow.ReadChunkBytes > HeadBytes && large.Length > HeadBytes,
                "The fixture no longer separates the head from a whole chunk.");

            var forked = new Answer(true, false, ParentId, false);
            var ambiguous = new Answer(true, true, null, false);
            var unreadable = new Answer(false, true, null, false);
            var unproven = new Answer(false, false, null, false);
            var cases = new (string Name, string Content, HistoryBackfillOptions Options, Answer Expected)[]
            {
                ("own record first", own + rest, narrow, forked),
                ("copied ancestor record first", ancestor + own + rest, narrow, forked),
                ("own record behind the head", Filler(300 * 1024) + own + rest, narrow, forked),
                ("own record behind the first chunk", Filler(500 * 1024) + own + rest, narrow, forked),
                ("own record longer than the head", large + rest, wide, forked),
                ("own record ends with the head", Filler(HeadBytes - own.Length) + own + rest, narrow, forked),
                ("own record ends one byte later", Filler(HeadBytes + 1 - own.Length) + own + rest, narrow, forked),
                ("file shorter than the head", own + Filler(4 * 1024), narrow, forked),
                ("blank lines and CRLF", "\r\n\n" + own.Replace("\n", "\r\n") + rest, narrow, forked),
                ("root", root + rest, narrow, new(true, false, null, false)),
                ("parentless subagent first", subagent + rest, narrow, new(true, false, null, true)),
                ("parentless subagent later", Filler(1024) + subagent + rest, narrow, ambiguous),
                ("conflicting ancestry", conflicting + rest, narrow, ambiguous),
                ("damage before the own record", damaged + own + rest, narrow, unreadable),
                ("damage after the own record", own + damaged + rest, narrow, forked),
                ("damage behind the head", Filler(300 * 1024) + damaged + own + rest, narrow, unreadable),
                ("oversized, then the own record", oversized + own + rest, narrow, forked),
                ("oversized, own record in a later chunk", oversized + Filler(500 * 1024) + own, narrow, unreadable),
                ("no own record", ancestor + rest, narrow, unproven),
                ("own record without its newline", Filler(300 * 1024) + own.TrimEnd('\n'), narrow, unproven)
            };

            var path = Path.Combine(directory, $"rollout-2026-12-21T10-00-00-{ChildId}.jsonl");
            var backfill = new CodexHistoryBackfill(
                new CodexEventParser(), new TelemetryRepository(Path.Combine(directory, "spec.db")));
            var wrong = new List<string>();
            foreach (var (name, content, options, expected) in cases)
            {
                await File.WriteAllTextAsync(path, content);
                var answer = await DeclareAsync(backfill, path, options);
                if (answer != expected) wrong.Add($"{name}: {answer}, expected {expected}");
            }

            Expect(wrong.Count == 0, "The declaration changed: " + string.Join("; ", wrong));

            // The app's own options read more than 16 MiB per chunk.
            var app = new HistoryBackfillOptions { SessionsRoot = directory, Enabled = true }.Normalize();
            await File.WriteAllTextAsync(path, own + Filler(4 * 1024 * 1024));
            var before = ReadBytes();
            var first = await DeclareAsync(backfill, path, app);
            var read = ReadBytes() - before;
            Expect(first == forked && read <= 2 * HeadBytes,
                $"A declaration in the first line of a 4 MiB file cost {read} bytes ({first}).");
        }
        finally
        {
            ClearPoolsAndDelete(directory);
        }
    }

    public static async Task AppendsReadOnlyTheHeadAsync()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var sessions = Directory.CreateDirectory(Path.Combine(directory, "sessions")).FullName;
            var parent = Path.Combine(sessions, $"rollout-2026-12-21T09-00-00-{ParentId}.jsonl");
            var child = Path.Combine(sessions, $"rollout-2026-12-21T10-00-00-{ChildId}.jsonl");
            var at = DateTimeOffset.UtcNow.AddHours(-2);
            await File.WriteAllTextAsync(
                parent,
                Meta(at, new { id = ParentId })
                + Token(at.AddMinutes(1), 50)
                + Token(at.AddMinutes(2), 100));
            // Both parent records are copied; 130 is the child's first own total.
            await File.WriteAllTextAsync(
                child,
                Meta(at.AddMinutes(3), new { id = ChildId, forked_from_id = ParentId, parent_thread_id = ParentId })
                + Token(at.AddMinutes(3), 50)
                + Token(at.AddMinutes(3), 100)
                + Filler(6 * 1024 * 1024)
                + Token(at.AddMinutes(4), 130));
            File.SetLastWriteTimeUtc(parent, DateTime.UtcNow.AddMinutes(-40));
            File.SetLastWriteTimeUtc(child, DateTime.UtcNow.AddMinutes(-30));

            var repository = new TelemetryRepository(Path.Combine(directory, "spec.db"));
            await repository.InitializeAsync();
            var backfill = new CodexHistoryBackfill(new CodexEventParser(), repository);
            backfill.EnableIncrementalActiveVerification();
            var sweep = new HistoryBackfillOptions
            {
                SessionsRoot = sessions,
                Enabled = true,
                OnlyWhenIdle = false,
                MinimumFileAge = TimeSpan.Zero,
                DelayBetweenChunksMilliseconds = 0
            };
            var status = HistoryBackfillBatchStatus.Progress;
            for (var pass = 0; pass < 6 && status != HistoryBackfillBatchStatus.Complete; pass++)
            {
                status = (await backfill.RunBatchAsync(sweep, isSystemIdle: true)).Status;
            }

            var replayed = (await repository.GetHistoryBackfillCheckpointsAsync()).GetValueOrDefault(child);
            Expect(
                replayed is { State: "complete", TokenEvents: 3, ExactSamples: 1 },
                $"The fork child fixture was not replayed by the sweep: {status}; {replayed}.");

            var live = sweep with { ActiveLane = true };
            long worst = 0;
            for (var step = 1; step <= 4; step++)
            {
                await File.AppendAllTextAsync(child, Token(at.AddMinutes(5 + step), 130 + 30 * step));
                repository.NotifyActiveSource(child);
                var before = ReadBytes();
                var turn = await backfill.RunBatchAsync(live, isSystemIdle: true);
                var read = ReadBytes() - before;
                Expect(
                    turn is { CommittedCompleteLines: 1, ExactSamplesWritten: 1 },
                    $"Append {step} was not replayed by its active turn: {turn.Status}, "
                    + $"{turn.CommittedCompleteLines} lines, {turn.ExactSamplesWritten} exact.");
                // The first turn proves the whole prefix once. Later turns extend that proof.
                if (step > 1) worst = Math.Max(worst, read);
            }

            var length = new FileInfo(child).Length;
            Expect(
                worst < length / 2,
                $"One appended record made an active turn read {worst} bytes of a {length}-byte fork child.");

            var final = (await repository.GetHistoryBackfillCheckpointsAsync())[child];
            var total = (await repository.GetHistoryAsync(24)).Sum(static point => point.TotalTokens);
            Expect(
                final.ByteOffset == length && final.TokenEvents == 7 && final.ExactSamples == 5 && total == 250,
                $"The fork child lost or repeated usage: {total} tokens; {final}.");
        }
        finally
        {
            ClearPoolsAndDelete(directory);
        }
    }

    private static async Task<Answer> DeclareAsync(
        CodexHistoryBackfill backfill, string path, HistoryBackfillOptions options)
    {
        var method = typeof(CodexHistoryBackfill).GetMethod(
            "ReadForkDeclarationAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = (Task)method.Invoke(backfill, [new FileInfo(path), options, CancellationToken.None])!;
        await task;
        var declaration = task.GetType().GetProperty("Result")!.GetValue(task)!;
        object? Field(string name) => declaration.GetType().GetProperty(name)!.GetValue(declaration);
        return new Answer(
            (bool)Field("Readable")!,
            (bool)Field("Ambiguous")!,
            (string?)Field("ParentSessionId"),
            (bool)Field("IndependentZeroPrefix")!);
    }

    private static string Meta(DateTimeOffset at, object payload) =>
        JsonSerializer.Serialize(new { timestamp = at.ToString("O"), type = "session_meta", payload }) + "\n";

    private static string Token(DateTimeOffset at, long total)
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
        return JsonSerializer.Serialize(new
        {
            timestamp = at.ToString("O"),
            type = "event_msg",
            payload = new
            {
                type = "token_count",
                info = new { last_token_usage = usage, total_token_usage = usage, model_context_window = 258400 }
            }
        }) + "\n";
    }

    // Exactly this many ASCII bytes of complete records that replay ignores.
    private static string Filler(int bytes)
    {
        const string start = "{\"type\":\"ignored\",\"payload\":{\"pad\":\"";
        const string end = "\"}}\n";
        const int smallest = 64;
        const int largest = 30 * 1024;
        var text = new StringBuilder(bytes);
        while (bytes > 0)
        {
            var line = bytes <= largest ? bytes : Math.Min(largest, bytes - smallest);
            text.Append(start).Append('x', line - start.Length - end.Length).Append(end);
            bytes -= line;
        }

        return text.ToString();
    }

    // Everything this process read through file handles; zero where the counter does not exist.
    private static long ReadBytes() =>
        OperatingSystem.IsWindows() && GetProcessIoCounters(Self.Handle, out var counters)
            ? checked((long)counters.ReadTransferCount)
            : 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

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
