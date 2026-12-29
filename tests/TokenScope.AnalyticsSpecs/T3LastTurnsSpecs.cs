using System.IO.Compression;
using System.Text;
using TokenScope.Core.Analytics;
using TokenScope.Core.Hosting;
using TokenScope.Core.T3Code;

// What the overview knew of T3 when the program ended stands in for the first reading of the next start.
internal static class T3LastTurnsSpecs
{
    private static readonly DateTimeOffset At = new(2026, 12, 22, 17, 33, 10, TimeSpan.Zero);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static Task EveryNumberComesBackAsync()
    {
        var folder = Directory.CreateTempSubdirectory("tokenscope-last-turns-");
        try
        {
            var path = Path.Combine(folder.FullName, T3CodeAnalyticsService.LastTurnsFile);
            var at = At.AddMinutes(-5);
            OverviewTurn Turn(string provider, string session, string? instance, string? model, bool go = false) =>
                new(provider, instance, session, "turn-" + session, "id-" + session, at.AddTicks(1), model, 100.5m, true, false,
                    20, 70, 10.5m, at.AddMinutes(-1)) { OpenCode = go };
            var turns = new OverviewT3([Turn("deepseek", "g", "opencode", "deepseek-v4.1-flash:1214", true),
                Turn("deepseek", "h", "opencode_go_2", "deepseek-v4.1-flash:1214", true) with { Known = null, FreshInput = null, Complete = false },
                Turn("google", "a", "antigravity", null), Turn("anthropic", "o", "claudeAgent", "deepseek-v4.1-flash:1214"),
                Turn("openai", "c", null, "gpt-6.3-astra") with { At = null, StartedAt = null, Session = null, Conflict = true, Identity = "" }], true)
            {
                OpenCode = new([new(at, "g", "DeepSeek V4.1 Flash 1214", 1, 2, 3), new(at.AddDays(-3), "g", "DeepSeek V4.1 Flash 1214", null, 5, 7)],
                    ["g", "gone"], true)
            };
            AntigravityStepUsage[] steps = [new("a", at.AddMinutes(-2), "gemini-4-neon-xhigh", 3, 40_000_000_000, 5), new("b", at, null, 0, 0, 0)];
            T3CodeAnalyticsService.WriteLastTurns(path, turns, steps);
            var (back, ag) = T3CodeAnalyticsService.ReadLastTurns(path) ?? throw new InvalidOperationException("It cannot read its own file.");
            Check(back.Turns.SequenceEqual(turns.Turns) && back.Turns.Select(t => t.OpenCode).SequenceEqual(turns.Turns.Select(t => t.OpenCode)),
                "A turn changed on its way.");
            Check(back.OpenCode.Rows.SequenceEqual(turns.OpenCode.Rows) && back.OpenCode.Covered.SetEquals(turns.OpenCode.Covered),
                "An OpenCode answer changed on its way.");
            Check(ag.Steps.SequenceEqual(steps) && ag.Ledger.Rows is [{ Tokens: 40_000_000_008, Session: "a" }, { Tokens: 0, Model: null }],
                "An Antigravity call changed on its way.");
            Check(!back.Complete && !back.OpenCode.Complete && !ag.Ledger.Complete, "What stands in was called complete.");

            // The pages get the same amounts from it as from the reading it was made of, and are told that it is a part.
            var query = new OverviewQuery("bootstrap", TimeZoneInfo.Utc);
            OverviewViews Views(OverviewT3 t3, AntigravityLedgerSnapshot steps) => OverviewUsageProjector.Build(query, At,
                new([], [], true), new([], [], true), t3, new([], []), googleLedger: steps.Ledger);
            var (before, after) = (Views(turns, AntigravityTranscriptLedger.Snapshot(steps, true, 1)), Views(back, ag));
            foreach (var (name, one, two) in new[] { ("DeepSeek", before.Deepseek, after.Deepseek), ("Google", before.Google, after.Google) })
                for (var i = 0; i < one.Usage.Length; i++)
                    Check(one.Usage[i].Exact == two.Usage[i].Exact || one.Usage[i].Exact == 0 && two.Usage[i].Exact is null,
                        $"{name} {one.Usage[i].Period}: {one.Usage[i].Exact} became {two.Usage[i].Exact}.");
            Check(after.Deepseek.Usage[0] is { Exact: > 0, Coverage: "partial" } && after.Google.Usage[0] is { Exact: > 0, Coverage: "partial" },
                "What stands in is there and is a part.");

            // A file that is not whole gives nothing. It holds no text of any conversation: there is no place for one.
            var whole = File.ReadAllBytes(path);
            foreach (var (name, bytes) in new (string, byte[])[] { ("cut", whole[..(whole.Length / 2)]), ("empty", []), ("text", "{}"u8.ToArray()),
                ("other format", Zip("""{"Format":2,"Turns":[],"OpenCodeTurns":[],"OpenCode":[],"Covered":[],"Steps":[]}""")),
                ("no turns", Zip("""{"Format":1,"OpenCodeTurns":[],"OpenCode":[],"Covered":[],"Steps":[]}""")),
                ("null turn", Zip("""{"Format":1,"Turns":[null],"OpenCodeTurns":[],"OpenCode":[],"Covered":[],"Steps":[]}""")),
                ("mark outside", Zip("""{"Format":1,"Turns":[],"OpenCodeTurns":[0],"OpenCode":[],"Covered":[],"Steps":[]}""")),
                ("nothing", Zip("null")) })
            {
                File.WriteAllBytes(path, bytes);
                Check(T3CodeAnalyticsService.ReadLastTurns(path) is null, "Taken although damaged: " + name);
            }
            File.WriteAllBytes(path, Zip("""{"Format":1,"Turns":[],"OpenCodeTurns":[],"OpenCode":[],"Covered":[],"Steps":[]}"""));
            Check(T3CodeAnalyticsService.ReadLastTurns(path) is not null, "The smallest whole file was refused.");
            File.Delete(path);
            Check(T3CodeAnalyticsService.ReadLastTurns(path) is null, "A missing file.");
        }
        finally { folder.Delete(recursive: true); }
        return Task.CompletedTask;

        static byte[] Zip(string text)
        {
            using var bytes = new MemoryStream();
            using (var zip = new GZipStream(bytes, CompressionLevel.Fastest)) zip.Write(Encoding.UTF8.GetBytes(text));
            return bytes.ToArray();
        }
    }

    public static async Task TheNextStartBeginsWithItAsync()
    {
        await T3CodeSpecs.WithFixtureAsync(async fixture =>
        {
            var at = DateTimeOffset.UtcNow.AddHours(-1);
            var usage = new { usageStatus = "complete", usageScope = "main_agent", inputTokens = 10, outputTokens = 2, cachedInputTokens = 1,
                models = new[] { "m" } };
            await fixture.AddTurnAsync("one", "one", "gemini-4-neon-xhigh", at, usage, "antigravity", "antigravity");
            var home = Path.Combine(fixture.Root, "t3-home");
            var folder = Directory.CreateDirectory(Path.Combine(fixture.Root, "last-turns")).FullName;
            var path = Path.Combine(folder, T3CodeAnalyticsService.LastTurnsFile);
            long now = 0;
            T3CodeAnalyticsService Service() => new([home]) { KeepsLastTurns = true, MonotonicMilliseconds = () => now };

            var first = Service();
            var revisions = new SnapshotRevisionTracker("first");
            first.StandInLastTurns(folder, revisions);
            Check(ReferenceEquals(first.OverviewTurns, OverviewT3.Missing) && revisions.Capture().InputRevisions.T3 == 0, "There is no file yet.");
            first.KeepLastTurns(folder, ending: true);
            Check(!File.Exists(path), "Nothing was known and it was written.");
            await first.RefreshOverviewTurnsAsync(revisions, default);
            first.KeepLastTurns(folder, ending: false);
            var written = File.ReadAllBytes(path);
            Check(!File.Exists(path + ".tmp"), "The unfinished file stayed.");

            // While the program runs, at most once an hour, and only when something is new.
            var stamp = File.GetLastWriteTimeUtc(path);
            async Task<bool> Writes(long later, string? turn, bool ending = false)
            {
                now += later;
                if (turn is not null) await fixture.AddTurnAsync(turn, turn, "gemini-4-neon-xhigh", at, usage, "antigravity", "antigravity");
                await first.RefreshOverviewTurnsAsync(revisions, default);
                File.SetLastWriteTimeUtc(path, stamp);
                first.KeepLastTurns(folder, ending);
                return File.GetLastWriteTimeUtc(path) != stamp;
            }
            Check(!await Writes(3_600_001, null), "Written again with nothing new.");
            Check(await Writes(0, "two"), "More than an hour old and not renewed.");
            Check(!await Writes(3_599_000, "three"), "Written twice within an hour.");
            Check(await Writes(0, null, ending: true), "The end of the program must keep the newest state.");

            // The next start: at once what the last run knew, as a part, and one new revision for the pages.
            var next = Service();
            var tracker = new SnapshotRevisionTracker("next");
            var scope = tracker.Capture().ScopeEpoch;
            next.StandInLastTurns(folder, tracker);
            Check(next.OverviewTurns.Turns.SequenceEqual(first.OverviewTurns.Turns) && next.OverviewTurns.Turns.Length == 3, "The last state is not there.");
            Check(!next.OverviewTurns.Complete && tracker.Capture().InputRevisions.T3 == 1, "It is not called a part, or the pages are not told.");
            written = File.ReadAllBytes(path);
            next.KeepLastTurns(folder, ending: true);
            Check(File.ReadAllBytes(path).SequenceEqual(written), "What stands in was written back.");

            // A T3 database that cannot be read just now leaves it in place.
            var database = File.ReadAllBytes(fixture.DatabasePath);
            foreach (var side in new[] { "-wal", "-shm" }) if (File.Exists(fixture.DatabasePath + side)) File.Delete(fixture.DatabasePath + side);
            File.WriteAllBytes(fixture.DatabasePath, Encoding.ASCII.GetBytes(new string('x', 8192)));
            await next.RefreshOverviewTurnsAsync(tracker, default);
            Check(next.OverviewTurns.Turns.Length == 3 && tracker.Capture().InputRevisions.T3 == 1, "A failed first reading took the last state away.");
            File.WriteAllBytes(fixture.DatabasePath, database);

            // The first reading takes its place, without a new scope: the pages keep what they show.
            await fixture.AddTurnAsync("four", "four", "gemini-4-neon-xhigh", at, usage, "antigravity", "antigravity");
            await next.RefreshOverviewTurnsAsync(tracker, default);
            var fence = tracker.Capture();
            Check(next.OverviewTurns is { Complete: true, Turns.Length: 4 } && fence.InputRevisions.T3 == 2 && fence.ScopeEpoch == scope,
                "The first reading did not take its place, or began a new scope.");
            await next.RefreshOverviewTurnsAsync(tracker, default);
            Check(tracker.Capture() == fence, "An unchanged second reading counted as news.");
            next.StandInLastTurns(folder, tracker);
            Check(next.OverviewTurns.Turns.Length == 4 && tracker.Capture() == fence, "The file replaced a reading.");

            // Sources that are named, as in a demonstration, neither read nor write it.
            var named = new T3CodeAnalyticsService([home]);
            named.StandInLastTurns(folder, tracker);
            Check(ReferenceEquals(named.OverviewTurns, OverviewT3.Missing), "A named source took the file of this PC.");
        });
    }

    // Before T3 has been read once, the routes that are known without it are a part of DeepSeek, and are called one. That
    // nothing was used is not known then.
    public static Task PartOfDeepSeekIsNotTheWholeAsync()
    {
        OverviewViews Views(OverviewT3 t3, TimeSpan age, bool used = true) => OverviewUsageProjector.Build(new("bootstrap", TimeZoneInfo.Utc), At,
            new([], [], true), new OverviewLedger([], [], true)
                { DeepSeek = [new(At - age, "s", "DeepSeek V4.1 Flash 1214", used ? 3 : 0, used ? 5 : 0, used ? 2 : 0)] }, t3, new([], []));
        var age = TimeSpan.FromHours(30);
        var before = Views(OverviewT3.Missing, age);
        foreach (var panel in new[] { before.Deepseek, before.Overview })
        {
            var (seen, empty) = (0, 0);
            foreach (var period in panel.Usage)
                if (period.From <= At - age)
                {
                    seen++;
                    Check(period is { Exact: 10, Coverage: "partial" } && period.Reasons.Contains("t3_coverage_unknown"),
                        $"{period.Period}: the 10 tokens that were counted are {period.Exact?.ToString() ?? "gone"}, {period.Coverage}");
                }
                else if (ReferenceEquals(panel, before.Deepseek))
                {
                    empty++;
                    Check(period is { Exact: null, Coverage: "unavailable" }, $"{period.Period}: nothing was counted, and that passes for {period.Exact} used");
                }
            Check(seen > 1 && (empty > 0 || ReferenceEquals(panel, before.Overview)), $"Of the periods {seen} have usage and {empty} have none.");
        }
        Check(Views(OverviewT3.Missing, age, used: false).Deepseek.Usage.All(period => period is { Exact: null, Coverage: "unavailable" }), "A call without tokens stands for no usage at all.");
        foreach (var t3 in new OverviewT3[] { new([], false), new([], true) })
            Check(Views(t3, TimeSpan.FromMinutes(5)).Deepseek.Usage[0].Exact == 10, "Without T3 on this PC the other routes are all there is.");
        return Task.CompletedTask;
    }
}
