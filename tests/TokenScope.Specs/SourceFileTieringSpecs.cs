using TokenScope.Core.IO;

internal static class SourceFileTieringSpecs
{
    public static Task RunAllAsync()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var tiering = new SourceFileTiering(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10));
        Expect(tiering.Begin(0).Full, "the first round must be a full round");
        tiering.CompleteFull(0, now, new[]
        {
            new SourceFileSeen(@"C:\logs\Recent.jsonl", now.AddMinutes(-2), Unfinished: false, Tag: "a"),
            new SourceFileSeen(@"C:\logs\old-done.jsonl", now.AddHours(-3), Unfinished: false),
            new SourceFileSeen(@"C:\logs\old-open.jsonl", now.AddHours(-3), Unfinished: true, Tag: "b")
        });
        Expect(tiering.ListedCount == 3, "the listing must keep every file a full round saw");
        Expect(tiering.HotFiles.Count == 2 && tiering.HotFiles[@"C:\logs\Recent.jsonl"] == "a"
               && tiering.HotFiles[@"C:\logs\old-open.jsonl"] == "b",
            "the hot set must be the recently written and the unfinished files, with their tags");

        Expect(!tiering.Begin(9_999).Full, "a round inside the interval must be a hot round");
        Expect(tiering.Begin(10_000).Full, "a round at the interval must be a full round");
        // A full round that was begun and never completed is due again, with or without Fail().
        Expect(tiering.Begin(10_500).Full, "a full round left unfinished must be followed by a full round");
        tiering.CompleteFull(0, now, new[]
        {
            new SourceFileSeen(@"C:\logs\Recent.jsonl", now.AddMinutes(-2), Unfinished: false, Tag: "a"),
            new SourceFileSeen(@"C:\logs\old-done.jsonl", now.AddHours(-3), Unfinished: false),
            new SourceFileSeen(@"C:\logs\old-open.jsonl", now.AddHours(-3), Unfinished: true, Tag: "b")
        }, completedMilliseconds: 0);
        Expect(tiering.Begin(-1).Full, "a backward clock step must make the full round due");
        tiering.CompleteFull(0, now, new[]
        {
            new SourceFileSeen(@"C:\logs\Recent.jsonl", now.AddMinutes(-2), Unfinished: false, Tag: "a"),
            new SourceFileSeen(@"C:\logs\old-done.jsonl", now.AddHours(-3), Unfinished: false),
            new SourceFileSeen(@"C:\logs\old-open.jsonl", now.AddHours(-3), Unfinished: true, Tag: "b")
        }, completedMilliseconds: 0);

        // A listed file named in another spelling comes back in the stored one and stays a hot round.
        tiering.Name(@"c:\LOGS\OLD-DONE.JSONL");
        var round = tiering.Begin(1_000);
        Expect(!round.Full && round.Named.Count == 1 && round.Named[0] == @"C:\logs\old-done.jsonl",
            "a listed name must be returned in its stored spelling without forcing a full round");
        Expect(tiering.Begin(1_500).Named.Count == 0, "a name must be taken only once");

        // An unlisted name is handed over as given; whether it forces a full round is the reader's choice.
        tiering.Name(@"C:\logs\new.jsonl");
        round = tiering.Begin(2_000);
        Expect(!round.Full && round.Named.Count == 1 && round.Named[0] == @"C:\logs\new.jsonl",
            "an unlisted name must not force a full round unless the reader asked for that");
        var strict = new SourceFileTiering(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10), unlistedNameForcesFull: true);
        strict.Begin(0);
        strict.CompleteFull(0, now, new[] { new SourceFileSeen(@"C:\logs\a.jsonl", now, false) }, completedMilliseconds: 0);
        strict.Name(@"C:\logs\A.JSONL");
        Expect(!strict.Begin(1_000).Full, "a listed name must not force a full round for a strict reader either");
        strict.Name(@"C:\logs\new.jsonl");
        Expect(strict.Begin(2_000).Full, "an unlisted name must force a full round for a strict reader");

        tiering.RequireFull();
        Expect(tiering.Begin(3_000).Full, "a required full round must be the next round");
        tiering.CompleteFull(3_000, now, new[]
        {
            new SourceFileSeen(@"C:\logs\Recent.jsonl", now.AddMinutes(-2), Unfinished: false, Tag: "a")
        }, completedMilliseconds: 3_000);
        Expect(!tiering.Begin(3_500).Full, "the requirement must be consumed by the round that completed it");
        tiering.Fail();
        Expect(tiering.Begin(4_000).Full, "a failed round must be followed by a full round");

        // The interval counts from the start of the last full round that completed.
        tiering.CompleteFull(4_000, now, Array.Empty<SourceFileSeen>(), completedMilliseconds: 4_000);
        Expect(!tiering.Begin(13_999).Full && tiering.Begin(14_000).Full,
            "the interval must count from the start of the last completed full round");
        Expect(tiering.HotFiles.Count == 0 && !tiering.TryGetListed(@"C:\logs\Recent.jsonl", out _),
            "a full round replaces the earlier listing");

        // A slow full round is still followed by a whole interval of hot rounds: the interval
        // counts from the end of the last full round.
        var slow = new SourceFileTiering(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10));
        Expect(slow.Begin(0).Full, "the first round of a slow reader must be a full round");
        slow.CompleteFull(0, now, Array.Empty<SourceFileSeen>(), completedMilliseconds: 9_000);
        Expect(!slow.Begin(10_000).Full && !slow.Begin(18_999).Full,
            "a full round must not follow within the interval of the end of a slow one");
        Expect(slow.Begin(19_000).Full, "the full round must be due one interval after the slow one ended");
        slow.CompleteFull(19_000, now, Array.Empty<SourceFileSeen>(), completedMilliseconds: 19_100);
        Expect(!slow.Begin(29_099).Full && slow.Begin(29_100).Full,
            "the interval must count from the end of a quick full round too");

        // Without a completion time the round counts as instantaneous.
        var self = new SourceFileTiering(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10));
        self.Begin(0);
        self.CompleteFull(0, now, Array.Empty<SourceFileSeen>());
        Expect(!self.Begin(9_999).Full && self.Begin(10_000).Full,
            "a round without a completion time must keep the plain interval rule");

        // A reading earlier than the recorded end means the clocks disagreed: the interval counts
        // from that reading, it does not wait for the clock to catch up.
        var skewed = new SourceFileTiering(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10));
        skewed.Begin(1_000);
        skewed.CompleteFull(1_000, now, Array.Empty<SourceFileSeen>(), completedMilliseconds: 900_000);
        Expect(!skewed.Begin(11_000).Full && !skewed.Begin(20_999).Full && skewed.Begin(21_000).Full,
            "a recorded end ahead of the clock must not hold the full round back beyond one interval");

        // A file read since the full round before stays hot through the next one, whatever its
        // last write time says; with no further read it turns cold at the one after.
        var read = new SourceFileTiering(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10));
        var old = new[] { new SourceFileSeen(@"C:\logs\held-open.jsonl", now.AddHours(-3), Unfinished: false) };
        read.Begin(0);
        read.CompleteFull(0, now, old, completedMilliseconds: 0);
        Expect(read.HotFiles.Count == 0, "an old finished file must start cold");
        read.MarkRead(@"c:\LOGS\HELD-OPEN.JSONL");
        read.Begin(10_000);
        read.CompleteFull(10_000, now, old, completedMilliseconds: 10_000);
        Expect(read.HotFiles.ContainsKey(@"C:\logs\held-open.jsonl"),
            "a file read since the last full round must stay in the hot set");
        read.Begin(20_000);
        read.CompleteFull(20_000, now, old, completedMilliseconds: 20_000);
        Expect(read.HotFiles.Count == 0, "a file not read again must leave the hot set at the next full round");
        return Task.CompletedTask;
    }

    public static Task ListedFilesAsync()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var tiering = new SourceFileTiering(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(10));
        tiering.Begin(0);
        tiering.CompleteFull(0, now, new[]
        {
            new SourceFileSeen(@"C:\logs\a.jsonl", now.AddMinutes(-1), Unfinished: false, Tag: "root-a"),
            new SourceFileSeen(@"C:\logs\b.jsonl", now.AddHours(-2), Unfinished: true, Tag: "root-b")
        });
        var listed = tiering.ListedFiles;
        Expect(listed.Count == 2
               && listed[@"C:\logs\a.jsonl"]
                   == new SourceFileSeen(@"C:\logs\a.jsonl", now.AddMinutes(-1), Unfinished: false, Tag: "root-a")
               && listed[@"C:\logs\b.jsonl"].Unfinished
               && listed[@"C:\logs\b.jsonl"].Tag == "root-b",
            "the listing must expose every file the last full round saw with its stored details");
        tiering.Begin(10_000);
        tiering.CompleteFull(10_000, now, new[] { new SourceFileSeen(@"C:\logs\c.jsonl", now, Unfinished: false) });
        Expect(tiering.ListedFiles.Count == 1 && tiering.ListedFiles.ContainsKey(@"C:\logs\c.jsonl")
               && !tiering.ListedFiles.ContainsKey(@"C:\logs\a.jsonl"),
            "a full round must replace the exposed listing");
        return Task.CompletedTask;
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
