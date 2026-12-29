using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Configuration;
using TokenScope.Core.Harnesses;
using TokenScope.Core.Harnesses.Collectors;

internal static partial class LocalHarnessCollectorsSpecs
{
    private const string AiderFile = ".aider.chat.history.md";
    private const string AiderHeader = "# aider chat started at 2026-12-20 10:00:00\n#### /model claude-3-7-sonnet\n";
    private const string AiderSummary = "#### Tokens: 1.2k sent, 345 received, 50 cache write, 100 cache hit. Cost: $0.0123.\n";
    private static readonly DateTimeOffset LaneDTime = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    public static async Task AiderContinueGooseAndProbesAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "tokenscope-r48-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await AiderTailEstimateAndTier4IsolationAsync(LaneDDirectory(root, "aider"));
            await AiderTruncationAndTieringAsync(LaneDDirectory(root, "tiering"));
            await ContinueTailJsonlAsync(LaneDDirectory(root, "continue"));
            await ContinueEqualLengthReplacementAndLegacyReplayAsync(LaneDDirectory(root, "continue-fix"));
            await GooseSignatureDeltaAndSchemaDegradationAsync(LaneDDirectory(root, "goose"));
            await ProbeOnlyAndSettingsAsync(LaneDDirectory(root, "probes"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static string LaneDDirectory(string root, string name) =>
        Directory.CreateDirectory(Path.Combine(root, name)).FullName;

    private static HarnessDiscoveryContext LaneDDiscovery(string root, params string[] projects) =>
        new(LaneDTime, root, root, root, [], projects, new HashSet<string>(StringComparer.Ordinal));

    private static void LaneDExpect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task AiderTailEstimateAndTier4IsolationAsync(string root)
    {
        var project = LaneDDirectory(root, "project");
        var path = Path.Combine(project, AiderFile);
        var other = Path.Combine(LaneDDirectory(project, "unregistered"), AiderFile);
        await File.WriteAllTextAsync(other, AiderSummary);
        var store = new LaneDStore(root);
        var discovery = LaneDDiscovery(root, project, "relative", @"\\untrusted\share");
        await using var collector = new AiderHistoryCollector();
        var absent = await collector.ProbeAsync(discovery);
        var context = new HarnessCollectContext(LaneDTime, store, discovery, absent);
        LaneDExpect(absent.InstallState == HarnessInstallState.NotInstalled && absent.RootLocatorHash is null
            && (await collector.CollectOnceAsync(context)).EventsRead == 0 && store.Calls == 0,
            "Aider must not discover children of a known project or consult storage when absent.");

        await File.WriteAllTextAsync(path, AiderHeader + new string('x', 512 * 1024) + "\n" + AiderSummary);
        File.SetLastWriteTimeUtc(path, LaneDTime.UtcDateTime);
        var probe = await collector.ProbeAsync(discovery);
        LaneDExpect(probe.InstallState == HarnessInstallState.Active && probe.InstanceSlot == "windows"
            && probe.RootLocatorHash == HarnessFingerprints.HashLocator(path) && collector.LastBytesRead == 0,
            "Aider probe must only stat the registered history file.");
        context = context with { Probe = probe };
        var first = await collector.CollectOnceAsync(context);
        var usage = store.Events.Single();
        LaneDExpect(first.EventsRead == 1 && first.EventsInserted == 1 && store.CheckpointReads == 1
            && usage.HarnessId == HarnessIds.Aider && usage.HarnessSourceTier == HarnessSourceTier.FallbackEstimate
            && usage.Exactness == HarnessExactness.Estimated && usage.ObservedAt == LaneDTime
            && usage.Tokens == new HarnessTokenBreakdown(1050, 100, 50, 0, 345) && usage.TotalTokens == 1545
            && usage.CostUsd == 0.0123m && usage.BillingProviderId == BillingProviderIds.Anthropic
            && usage.BillingMode == BillingMode.Unknown && usage.QuotaPoolRef is null
            && usage.ModelRaw == "claude-3-7-sonnet" && usage.SourceLocatorHash == probe.RootLocatorHash
            && !usage.EventKey.Contains(project, StringComparison.Ordinal) && usage.SessionId.Length == 22,
            "Aider model, UTC chat time, cache accounting or stable private identity was lost.");
        var overview = await store.Inner.GetUsageOverviewAsync();
        var row = overview.ByHarness.Single(r => r.HarnessId == HarnessIds.Aider);
        LaneDExpect(row.EstimatedTokens.TotalTokens == 1545 && row.ExactTokens.IsZero
            && overview.GlobalEstimatedTokens.TotalTokens == 1545 && overview.GlobalExactTokens.IsZero
            && overview.IsExactConserved, "Aider Tier 4 leaked into the exact usage ledger.");

        var append = "# aider chat started at 2026-12-20 11:00:00\nModel: gpt-4.1\n> Tokens: 1.5k sent, 20 received.";
        await File.AppendAllTextAsync(path, append.PadRight(199) + "\n");
        // Include any work performed on a different thread after the asynchronous read.
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var second = await collector.CollectOnceAsync(context with { NowUtc = LaneDTime.AddSeconds(29) });
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        LaneDExpect(second.EventsRead == 1 && second.EventsInserted == 1 && store.Events[^1].TotalTokens == 1520
            && store.Events[^1].ObservedAt == LaneDTime.AddHours(1) && store.Events[^1].ModelRaw == "gpt-4.1"
            && collector.LastBytesRead is >= 200 and < 2048 && allocated < 1_048_576,
            $"Aider 200-byte append used {collector.LastBytesRead} bytes of I/O and allocated {allocated}.");
        LaneDExpect(store.CheckpointWrites == 0, "Aider flushed before 30 seconds.");
        var flush = await collector.CollectOnceAsync(context with { NowUtc = LaneDTime.AddSeconds(30) });
        var checkpoint = await store.Inner.GetCheckpointAsync(HarnessIds.Aider, path);
        LaneDExpect(flush.CheckpointsUpdated == 1 && flush.EventsRead == 0 && store.CheckpointWrites == 1
            && store.CheckpointReads == 1 && checkpoint is { RecordsSeen: 2, Completed: true }
            && checkpoint.ByteOffset == new FileInfo(path).Length && checkpoint.FileIdentity?.StartsWith("v1:") == true,
            "Aider did not coalesce its offsets into a single durable checkpoint.");

        await using var restarted = new AiderHistoryCollector(new() { ProjectRootOverrides = [project] });
        await File.AppendAllTextAsync(path, "Tokens: 0.001M sent, 0.5 received.");
        var resumed = context with { Discovery = LaneDDiscovery(root), NowUtc = LaneDTime.AddMinutes(1) };
        LaneDExpect((await restarted.CollectOnceAsync(resumed)).EventsRead == 0,
            "Aider committed a partial markdown line.");
        await File.AppendAllTextAsync(path, "\n");
        LaneDExpect((await restarted.CollectOnceAsync(resumed)).EventsRead == 1
            && store.Events[^1].TotalTokens == 1001 && store.Events[^1].ModelRaw == "gpt-4.1"
            && store.Events[^1].ObservedAt == LaneDTime.AddHours(1),
            "The Aider checkpoint did not restore the model and chat start across a restart.");
    }

    private static async Task AiderTruncationAndTieringAsync(string root)
    {
        var path = Path.Combine(root, AiderFile);
        var initial = AiderHeader + AiderSummary;
        await File.WriteAllTextAsync(path, initial);
        var store = new LaneDStore(root);
        long clock = 1000;
        var options = new AiderHistoryCollectorOptions
        {
            MonotonicMilliseconds = () => clock,
            UtcNow = () => LaneDTime
        };
        await using var collector = new AiderHistoryCollector(options);
        var discovery = LaneDDiscovery(root, root);
        var context = new HarnessCollectContext(LaneDTime, store, discovery, await collector.ProbeAsync(discovery));
        LaneDExpect((await collector.CollectOnceAsync(context)).EventsRead == 1 && collector.LastFullRounds == 1,
            "First Aider round was not full.");
        await File.AppendAllTextAsync(path, AiderSummary);
        LaneDExpect((await collector.CollectOnceAsync(context)).EventsRead == 1 && collector.LastFullRounds == 0,
            "Hot Aider append was missed.");
        await File.WriteAllTextAsync(path, initial);
        var replay = await collector.CollectOnceAsync(context);
        LaneDExpect(replay.EventsRead == 1 && replay.EventsInserted == 0 && store.Events[0].EventKey == store.Events[^1].EventKey,
            "Aider truncation double counted a committed summary.");
        await File.WriteAllTextAsync(path, initial.Replace("345", "346", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, LaneDTime.AddMinutes(-11).UtcDateTime);
        LaneDExpect((await collector.CollectOnceAsync(context)).EventsRead == 1 && store.Events[^1].OutputTokens == 346,
            "Same-length Aider replacement did not reset the offset.");

        // A file marked read survives one more full round even with an old mtime.
        clock += 60_000;
        await collector.CollectOnceAsync(context);
        clock += 60_000;
        await collector.CollectOnceAsync(context);
        await File.AppendAllTextAsync(path, AiderSummary);
        clock += 59_999;
        LaneDExpect((await collector.CollectOnceAsync(context)).EventsRead == 0
            && collector.LastFullRounds == 0 && collector.LastBytesRead == 0, "Aider polled a cold file early.");
        clock++;
        LaneDExpect((await collector.CollectOnceAsync(context)).EventsRead == 1 && collector.LastFullRounds == 1,
            "Aider missed its 60-second full round.");
        clock = 500;
        await collector.CollectOnceAsync(context);
        LaneDExpect(collector.LastFullRounds == 1, "Aider failed to recover from clock rollback.");
        File.Delete(path);
        await collector.CollectOnceAsync(context);
        await File.WriteAllTextAsync(path, initial);
        await collector.CollectOnceAsync(context);
        LaneDExpect(collector.LastFullRounds == 1, "A missing hot Aider file did not force a full retry.");
        options.ColdFileTiering = false;
        await collector.CollectOnceAsync(context);
        await collector.CollectOnceAsync(context);
        LaneDExpect(collector.LastFullRounds == 1, "Disabling Aider tiering must force every round full.");

        var projects = Enumerable.Range(0, 65).Select(i => LaneDDirectory(root, $"workspace{i}")).ToArray();
        foreach (var project in projects) await File.WriteAllTextAsync(Path.Combine(project, AiderFile), AiderSummary);
        var many = await collector.CollectOnceAsync(context with { Discovery = LaneDDiscovery(root, projects) });
        LaneDExpect(many.EventsRead == 65 && collector.CachedSessionCount == 64, "Aider file cache exceeded 64.");
    }

    private static async Task ContinueTailJsonlAsync(string root)
    {
        var directory = LaneDDirectory(LaneDDirectory(root, ".continue"), "dev_data");
        var path = Path.Combine(directory, "session-1.jsonl");
        const string first = """{"promptTokens":100,"completionTokens":40,"model":"gpt-4.1","timestamp":"2026-12-20T10:00:00Z"}""";
        const string second = """{"promptTokens":20,"completionTokens":7,"provider":"openai","timestamp":1797760800000,"sessionId":"other","cost":0.02}""";
        const string third = """{"promptTokens":1,"completionTokens":2,"timestamp":1797760800}""";
        var prefix = first.PadRight(512 * 1024) + "\n";
        await File.WriteAllTextAsync(path, prefix + second + "\n");
        File.SetLastWriteTimeUtc(path, LaneDTime.AddMinutes(-11).UtcDateTime);
        var store = new LaneDStore(root);
        var discovery = LaneDDiscovery(root);
        long clock = 1000;
        var options = new ContinueCollectorOptions { MonotonicMilliseconds = () => clock, UtcNow = () => LaneDTime };
        await using var collector = new ContinueCollector(options);
        var probe = await collector.ProbeAsync(discovery);
        var context = new HarnessCollectContext(LaneDTime, store, discovery, probe);
        var read = await collector.CollectOnceAsync(context);
        var one = store.Events[0];
        var two = store.Events[1];
        LaneDExpect(read.EventsRead == 2 && read.EventsInserted == 2 && collector.LastFullRounds == 1
            && one.SessionId == "session-1" && one.HarnessId == HarnessIds.ContinueDev
            && one.HarnessSourceTier == HarnessSourceTier.WrapperHarnessTurn
            && one.Tokens == new HarnessTokenBreakdown(100, 0, 0, 0, 40)
            && one.ModelRaw == "gpt-4.1" && one.ObservedAt == LaneDTime && one.Exactness == HarnessExactness.Exact
            && one.BillingProviderId == BillingProviderIds.OpenAi && one.QuotaPoolRef is null
            && two.BillingProviderId == BillingProviderIds.OpenAi && two.TotalTokens == 27
            && two.SessionId == "other" && two.CostUsd == 0.02m && !one.EventKey.Contains(path, StringComparison.Ordinal),
            "Continue JSONL fields or default path were not mapped.");

        await File.AppendAllTextAsync(path, third.PadRight(199) + "\n");
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var append = await collector.CollectOnceAsync(context);
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        LaneDExpect(append.EventsRead == 1 && append.EventsInserted == 1 && store.Events[^1].ObservedAt == two.ObservedAt
            && collector.LastBytesRead is >= 200 and < 262144 && allocated < 1_048_576,
            $"Continue 200-byte append used {collector.LastBytesRead} bytes of I/O and allocated {allocated}.");
        var committed = new FileInfo(path).Length;
        await File.AppendAllTextAsync(path, first);
        LaneDExpect((await collector.CollectOnceAsync(context with { NowUtc = LaneDTime.AddSeconds(29) })).EventsRead == 0
            && collector.LastBytesRead < 262144 && store.CheckpointWrites == 0, "Continue advanced an incomplete line.");
        context = context with { NowUtc = LaneDTime.AddSeconds(30) };
        await collector.CollectOnceAsync(context);
        var saved = await store.Inner.GetCheckpointAsync(HarnessIds.ContinueDev, path);
        LaneDExpect(saved is { RecordsSeen: 3, Completed: true } && saved.ByteOffset == committed
            && saved.CursorToken == $"offset:{committed}" && store.CheckpointWrites == 1 && store.CheckpointReads == 1,
            "Continue checkpoint crossed the last complete line or was not coalesced.");

        await File.AppendAllTextAsync(path, "\n");
        LaneDExpect((await collector.CollectOnceAsync(context)).EventsRead == 1 && collector.LastBytesRead < 262144,
            "Continue did not consume the completed tail.");
        await File.AppendAllTextAsync(path,
            "bad json\n{\"timestamp\":1,\"completionTokens\":2}\n{\"promptTokens\":-1,\"completionTokens\":2,\"timestamp\":1}\n"
            + "{\"promptTokens\":2,\"completionTokens\":1,\"timestamp\":\"invalid\"}\n"
            + new string('x', 1_048_577) + "\n" + second + "\n");
        LaneDExpect((await collector.CollectOnceAsync(context)).EventsRead == 1 && collector.SkippedLines == 5
            && (await collector.CollectOnceAsync(context)).EventsRead == 0, "Continue stalled or accepted invalid rows.");
        await File.WriteAllTextAsync(path, prefix);
        File.SetLastWriteTimeUtc(path, LaneDTime.AddMinutes(-11).UtcDateTime);
        var replay = await collector.CollectOnceAsync(context);
        LaneDExpect(replay.EventsRead == 1 && replay.EventsInserted == 0 && one.EventKey == store.Events[^1].EventKey,
            "Continue truncation double counted a line.");

        var newFile = Path.Combine(directory, "new.jsonl");
        await File.WriteAllTextAsync(newFile, third + "\n");
        clock += 29_999;
        LaneDExpect((await collector.CollectOnceAsync(context)).EventsRead == 0 && collector.LastFullRounds == 0,
            "Continue enumerated the directory during a hot round.");
        clock++;
        LaneDExpect((await collector.CollectOnceAsync(context)).EventsRead == 1 && collector.LastFullRounds == 1,
            "Continue missed the 30-second full boundary.");
        clock += 30_000;
        await collector.CollectOnceAsync(context);
        await File.AppendAllTextAsync(path, third + "\n");
        LaneDExpect((await collector.CollectOnceAsync(context)).EventsRead == 0, "Continue polled a cold file early.");
        clock += 30_000;
        LaneDExpect((await collector.CollectOnceAsync(context)).EventsRead == 1, "Continue did not revisit a cold file.");
        var named = Path.Combine(directory, "named.jsonl");
        await File.WriteAllTextAsync(named, third + "\n");
        collector.Name(named);
        LaneDExpect((await collector.CollectOnceAsync(context)).EventsRead == 1 && collector.LastFullRounds == 0,
            "Continue ignored a named append.");
        clock = 1;
        await collector.CollectOnceAsync(context);
        LaneDExpect(collector.LastFullRounds == 1, "Continue clock rollback did not force a full round.");
        for (var i = 0; i < 65; i++)
            await File.WriteAllTextAsync(Path.Combine(directory, $"many-{i}.jsonl"), third + "\n");
        options.ColdFileTiering = false;
        var many = await collector.CollectOnceAsync(context);
        LaneDExpect(many.EventsRead == 65 && collector.CachedSessionCount == 64, "Continue LRU or forced scan failed.");
        var writes = store.CheckpointWrites;
        await collector.DisposeAsync();
        LaneDExpect(store.CheckpointWrites == writes + 1, "Continue disposal did not flush pending files together.");
        await using var resumed = new ContinueCollector(new() { DataDirectoryOverrides = [directory] });
        LaneDExpect((await resumed.CollectOnceAsync(context)).EventsRead == 0, "Restart replayed committed JSONL lines.");
    }

    private static async Task ContinueEqualLengthReplacementAndLegacyReplayAsync(string root)
    {
        const string lineA =
            """{"eventName":"tokensGenerated","sessionId":"session-A","model":"gpt-4.1","provider":"openai","promptTokens":10,"completionTokens":2,"cost":0.015,"timestamp":"2026-12-20T10:00:00Z","prompt":"alpha-prompt"}""" + "\n";
        const string lineB =
            """{"eventName":"tokensGenerated","sessionId":"session-B","model":"gpt-4.1","provider":"openai","promptTokens":20,"completionTokens":2,"cost":0.025,"timestamp":"2026-12-20T10:01:00Z","prompt":"bravo-prompt"}""" + "\n";
        const string lineAUntrustedChange =
            """{"eventName":"tokensGenerated","sessionId":"session-A","model":"gpt-4.1","provider":"openai","promptTokens":10,"completionTokens":2,"cost":0.015,"timestamp":"2026-12-20T10:00:00Z","prompt":"gamma-prompt"}""" + "\n";
        const string lineASameSessionReplacement =
            """{"eventName":"tokensGenerated","sessionId":"session-A","model":"gpt-4.1","provider":"openai","promptTokens":30,"completionTokens":2,"cost":0.035,"timestamp":"2026-12-20T10:02:00Z","prompt":"delta-prompt"}""" + "\n";
        const string lineId1 =
            """{"eventName":"chatInteraction","eventId":"evt-0001","sessionId":"session-C","model":"gpt-4.1","provider":"openai","promptTokens":10,"completionTokens":2,"timestamp":"2026-12-20T10:05:00Z"}""" + "\n";
        const string lineId2 =
            """{"eventName":"chatInteraction","eventId":"evt-0002","sessionId":"session-C","model":"gpt-4.1","provider":"openai","promptTokens":10,"completionTokens":2,"timestamp":"2026-12-20T10:05:00Z"}""" + "\n";

        var expectedLength = Encoding.UTF8.GetByteCount(lineA);
        LaneDExpect(
            Encoding.UTF8.GetByteCount(lineB) == expectedLength
            && Encoding.UTF8.GetByteCount(lineAUntrustedChange) == expectedLength
            && Encoding.UTF8.GetByteCount(lineASameSessionReplacement) == expectedLength
            && Encoding.UTF8.GetByteCount(lineId1) == Encoding.UTF8.GetByteCount(lineId2),
            "Continue synthetic equal-length fixtures must have identical UTF-8 byte lengths.");

        static async Task WriteHotJsonlAsync(string targetPath, string content)
        {
            await File.WriteAllTextAsync(targetPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.SetLastWriteTimeUtc(targetPath, LaneDTime.UtcDateTime);
        }

        // 1) Fresh store: equal-length replacement (cross-session and same-session), untrusted prompt invariance,
        //    explicit source record ID distinction, replay, and restart.
        var freshRoot = LaneDDirectory(root, "fresh");
        var freshDir = LaneDDirectory(LaneDDirectory(freshRoot, ".continue"), "dev_data");
        var freshPath = Path.Combine(freshDir, "tokensGenerated.jsonl");
        var freshStore = new HarnessUsageStore(Path.Combine(freshRoot, "tokenscope.db"));
        var freshDiscovery = LaneDDiscovery(freshRoot);
        var freshOptions = new ContinueCollectorOptions
        {
            MonotonicMilliseconds = static () => 1_000,
            UtcNow = () => LaneDTime,
            CheckpointFlushInterval = TimeSpan.Zero
        };

        await WriteHotJsonlAsync(freshPath, lineA);
        await using (var collector = new ContinueCollector(freshOptions))
        {
            var probe = await collector.ProbeAsync(freshDiscovery);
            var ctx = new HarnessCollectContext(LaneDTime, freshStore, freshDiscovery, probe);
            var first = await collector.CollectOnceAsync(ctx);
            var ov1 = await freshStore.GetUsageOverviewAsync();
            LaneDExpect(first is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                && ov1.IsExactConserved && ov1.ActiveEventCount == 1 && ov1.GlobalExactTokens.TotalTokens == 12,
                $"Initial Continue collect failed: {first}, total={ov1.GlobalExactTokens.TotalTokens}");

            // Equal-length replacement: session A (10+2) -> session B (20+2) => total 34.
            await WriteHotJsonlAsync(freshPath, lineB);
            LaneDExpect(new FileInfo(freshPath).Length == expectedLength, "Replaced Continue file changed length.");
            var replaced = await collector.CollectOnceAsync(ctx with { NowUtc = LaneDTime.AddSeconds(5) });
            var ov2 = await freshStore.GetUsageOverviewAsync();
            LaneDExpect(replaced is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                && ov2.IsExactConserved && ov2.ActiveEventCount == 2 && ov2.GlobalExactTokens.TotalTokens == 34,
                $"Equal-length Continue replacement must preserve both histories (12 + 22 = 34): {replaced}, total={ov2.GlobalExactTokens.TotalTokens}");

            // Exact replay of original prefix A must not double count.
            await WriteHotJsonlAsync(freshPath, lineA);
            var replayA = await collector.CollectOnceAsync(ctx with { NowUtc = LaneDTime.AddSeconds(10) });
            var ov3 = await freshStore.GetUsageOverviewAsync();
            LaneDExpect(replayA is { EventsRead: 1, EventsInserted: 0, ErrorCode: null }
                && ov3.IsExactConserved && ov3.ActiveEventCount == 2 && ov3.GlobalExactTokens.TotalTokens == 34,
                $"Replaying original Continue prefix must remain at 34: {replayA}, total={ov3.GlobalExactTokens.TotalTokens}");

            // Mutating only an untrusted non-metering field ("prompt") must keep the same metering identity.
            await WriteHotJsonlAsync(freshPath, lineAUntrustedChange);
            var untrustedReplay = await collector.CollectOnceAsync(ctx with { NowUtc = LaneDTime.AddSeconds(15) });
            var ov4 = await freshStore.GetUsageOverviewAsync();
            LaneDExpect(untrustedReplay is { EventsRead: 1, EventsInserted: 0, ErrorCode: null }
                && ov4.IsExactConserved && ov4.ActiveEventCount == 2 && ov4.GlobalExactTokens.TotalTokens == 34,
                $"Untrusted prompt text must not alter Continue metering identity: {untrustedReplay}, total={ov4.GlobalExactTokens.TotalTokens}");

            // Equal-length replacement within the SAME session (session-A) must also keep distinct TurnId (no L2 conflict).
            await WriteHotJsonlAsync(freshPath, lineASameSessionReplacement);
            var sameSessionReplace = await collector.CollectOnceAsync(ctx with { NowUtc = LaneDTime.AddSeconds(20) });
            var ov5 = await freshStore.GetUsageOverviewAsync();
            LaneDExpect(sameSessionReplace is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                && ov5.IsExactConserved && ov5.ActiveEventCount == 3 && ov5.GlobalExactTokens.TotalTokens == 66,
                $"Same-session equal-length Continue replacement lost usage to L2 conflict: {sameSessionReplace}, total={ov5.GlobalExactTokens.TotalTokens}");

            // Explicit stable record ID ("eventId") distinguishes equal-length replacements even with identical metering fields.
            var idPath = Path.Combine(freshDir, "chatInteraction.jsonl");
            await WriteHotJsonlAsync(idPath, lineId1);
            var rId1 = await collector.CollectOnceAsync(ctx with { NowUtc = LaneDTime.AddSeconds(25), FullScan = true });
            await WriteHotJsonlAsync(idPath, lineId2);
            var rId2 = await collector.CollectOnceAsync(ctx with { NowUtc = LaneDTime.AddSeconds(30) });
            await WriteHotJsonlAsync(idPath, lineId1);
            var rId1Replay = await collector.CollectOnceAsync(ctx with { NowUtc = LaneDTime.AddSeconds(35) });
            var ov6 = await freshStore.GetUsageOverviewAsync();
            LaneDExpect(rId1 is { EventsRead: 1, EventsInserted: 1 }
                && rId2 is { EventsRead: 1, EventsInserted: 1 }
                && rId1Replay is { EventsRead: 1, EventsInserted: 0 }
                && ov6.IsExactConserved && ov6.ActiveEventCount == 5 && ov6.GlobalExactTokens.TotalTokens == 90,
                $"Continue explicit eventId distinction/replay failed: r1={rId1}, r2={rId2}, replay={rId1Replay}, total={ov6.GlobalExactTokens.TotalTokens}");
        }

        await using (var restarted = new ContinueCollector(freshOptions))
        {
            var probe = await restarted.ProbeAsync(freshDiscovery);
            var ctx = new HarnessCollectContext(LaneDTime.AddMinutes(1), freshStore, freshDiscovery, probe);
            var idle = await restarted.CollectOnceAsync(ctx);
            var ov = await freshStore.GetUsageOverviewAsync();
            LaneDExpect(idle is { EventsRead: 0, EventsInserted: 0, ErrorCode: null }
                && ov.IsExactConserved && ov.ActiveEventCount == 5 && ov.GlobalExactTokens.TotalTokens == 90,
                $"Continue restart replayed committed history: {idle}, total={ov.GlobalExactTokens.TotalTokens}");
        }

        // 2) Legacy key compatibility: pre-existing store row with old key format ("continue_dev:windows:<hash16>:<offset>", TurnId "offset:<offset>").
        var legacyRoot = LaneDDirectory(root, "legacy");
        var legacyDir = LaneDDirectory(LaneDDirectory(legacyRoot, ".continue"), "dev_data");
        var legacyPath = Path.Combine(legacyDir, "tokensGenerated.jsonl");
        var legacyStore = new HarnessUsageStore(Path.Combine(legacyRoot, "tokenscope.db"));
        await legacyStore.EnsureSchemaAsync();
        await WriteHotJsonlAsync(legacyPath, lineA);
        var legacyOffset = new FileInfo(legacyPath).Length;
        var locatorHash = HarnessFingerprints.HashLocator(legacyPath);
        var legacyEventKey = $"continue_dev:windows:{locatorHash[..16]}:{legacyOffset}";
        await legacyStore.UpsertUsageEventsAsync(
        [
            new HarnessUsageEvent
            {
                HarnessId = HarnessIds.ContinueDev,
                HarnessSourceTier = HarnessSourceTier.WrapperHarnessTurn,
                EventKey = legacyEventKey,
                SessionId = "session-A",
                TurnId = $"offset:{legacyOffset}",
                ObservedAt = LaneDTime,
                ModelRaw = "gpt-4.1",
                ModelNormalized = "gpt-4.1",
                BillingProviderId = BillingProviderIds.OpenAi,
                BillingMode = BillingMode.Unknown,
                FreshInputTokens = 10,
                OutputTokens = 2,
                CostUsd = 0.015m,
                Exactness = HarnessExactness.Exact,
                PlatformEnv = HarnessPlatformEnvs.Windows,
                SourceLocatorHash = locatorHash,
                SourcePosition = $"bytes:{legacyOffset}"
            }
        ]);

        var legacyDiscovery = LaneDDiscovery(legacyRoot);
        var legacyOptions = new ContinueCollectorOptions
        {
            MonotonicMilliseconds = static () => 1_000,
            UtcNow = () => LaneDTime,
            CheckpointFlushInterval = TimeSpan.Zero
        };

        await using (var upgraded = new ContinueCollector(legacyOptions))
        {
            var probe = await upgraded.ProbeAsync(legacyDiscovery);
            var ctx = new HarnessCollectContext(LaneDTime, legacyStore, legacyDiscovery, probe);

            // Replaying lineA with no checkpoint must recognize and reuse the pre-existing legacy EventKey (no double count).
            var replayLegacy = await upgraded.CollectOnceAsync(ctx);
            var ovLegacy = await legacyStore.GetUsageOverviewAsync();
            LaneDExpect(replayLegacy is { EventsRead: 1, EventsInserted: 0, ErrorCode: null }
                && ovLegacy.IsExactConserved && ovLegacy.ActiveEventCount == 1
                && ovLegacy.GlobalExactTokens.TotalTokens == 12
                && await legacyStore.GetEventByKeyAsync(legacyEventKey) is { SupersedeState: HarnessSupersedeState.Active },
                $"Upgraded Continue collector double-counted a legacy-key line on replay: {replayLegacy}, total={ovLegacy.GlobalExactTokens.TotalTokens}");

            // Equal-length replacement on top of the legacy key must NOT collide with legacyKey -> 12 + 22 = 34.
            await WriteHotJsonlAsync(legacyPath, lineB);
            LaneDExpect(new FileInfo(legacyPath).Length == legacyOffset, "Legacy Continue replacement changed file length.");
            var replacedLegacy = await upgraded.CollectOnceAsync(ctx with { NowUtc = LaneDTime.AddSeconds(5) });
            var ovReplaced = await legacyStore.GetUsageOverviewAsync();
            LaneDExpect(replacedLegacy is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                && ovReplaced.IsExactConserved && ovReplaced.ActiveEventCount == 2
                && ovReplaced.GlobalExactTokens.TotalTokens == 34,
                $"Equal-length replacement over a legacy Continue key must total 34: {replacedLegacy}, total={ovReplaced.GlobalExactTokens.TotalTokens}");
        }

        // Restart upgraded collector, verify idle 0, then replay both legacy lineA and new lineB without double counting.
        await using (var restartedLegacy = new ContinueCollector(legacyOptions))
        {
            var probe = await restartedLegacy.ProbeAsync(legacyDiscovery);
            var ctx = new HarnessCollectContext(LaneDTime.AddMinutes(1), legacyStore, legacyDiscovery, probe);
            LaneDExpect((await restartedLegacy.CollectOnceAsync(ctx)) is { EventsRead: 0, EventsInserted: 0, ErrorCode: null },
                "Restarted upgraded Continue collector replayed unchanged file.");

            await WriteHotJsonlAsync(legacyPath, lineA);
            var backToLegacy = await restartedLegacy.CollectOnceAsync(ctx with { NowUtc = LaneDTime.AddMinutes(2) });
            await WriteHotJsonlAsync(legacyPath, lineB);
            var backToNew = await restartedLegacy.CollectOnceAsync(ctx with { NowUtc = LaneDTime.AddMinutes(3) });
            var finalOv = await legacyStore.GetUsageOverviewAsync();
            LaneDExpect(backToLegacy is { EventsRead: 1, EventsInserted: 0, ErrorCode: null }
                && backToNew is { EventsRead: 1, EventsInserted: 0, ErrorCode: null }
                && finalOv.IsExactConserved && finalOv.ActiveEventCount == 2
                && finalOv.GlobalExactTokens.TotalTokens == 34,
                $"Post-restart replay of legacy/new Continue lines changed totals: legacy={backToLegacy}, new={backToNew}, total={finalOv.GlobalExactTokens.TotalTokens}");
        }

        await ContinueMiddleReplacementAsync(LaneDDirectory(root, "middle"), lineA, lineB);
    }

    private static async Task ContinueMiddleReplacementAsync(string root, string lineA, string lineB)
    {
        var directory = LaneDDirectory(root, "dev_data");
        var path = Path.Combine(directory, "tokensGenerated.jsonl");
        // Valid non-metering lines keep both 256-byte identity samples unchanged.
        var edge = "{}".PadRight(4096) + "\n";
        async Task ReplaceMiddleAsync(string line, int seconds)
        {
            await File.WriteAllTextAsync(path, edge + line + edge);
            File.SetLastWriteTimeUtc(path, LaneDTime.AddSeconds(seconds).UtcDateTime);
        }

        var store = new HarnessUsageStore(Path.Combine(root, "tokenscope.db"));
        var discovery = LaneDDiscovery(root);
        var options = new ContinueCollectorOptions
        {
            DataDirectoryOverrides = [directory], UtcNow = () => LaneDTime,
            MonotonicMilliseconds = static () => 1_000, CheckpointFlushInterval = TimeSpan.Zero
        };
        await ReplaceMiddleAsync(lineA, 0);
        await using (var collector = new ContinueCollector(options))
        {
            var ctx = new HarnessCollectContext(LaneDTime, store, discovery, await collector.ProbeAsync(discovery));
            var first = await collector.CollectOnceAsync(ctx);
            var previous = await store.GetCheckpointAsync(HarnessIds.ContinueDev, path);
            LaneDExpect(first is { EventsRead: 1, EventsInserted: 1, ErrorCode: null }
                && (await store.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 12,
                $"Initial Continue middle row was not collected: {first}");

            await ReplaceMiddleAsync(lineB, 10);
            var changed = await collector.CollectOnceAsync(ctx);
            var current = await store.GetCheckpointAsync(HarnessIds.ContinueDev, path);
            var overview = await store.GetUsageOverviewAsync();
            LaneDExpect(changed is { EventsRead: 1, EventsInserted: 1, ErrorCode: null } && collector.LastFullRounds == 0
                && previous is not null && current is not null && previous.FileLength == current.FileLength
                && previous.FileIdentity == current.FileIdentity && previous.LastWriteUtc < current.LastWriteUtc
                && overview.ActiveEventCount == 2 && overview.GlobalExactTokens.TotalTokens == 34,
                $"Continue missed the equal-length middle replacement: {changed}, {overview}");
        }

        await using var restarted = new ContinueCollector(options);
        var resumed = new HarnessCollectContext(LaneDTime, store, discovery, await restarted.ProbeAsync(discovery));
        var idle = await restarted.CollectOnceAsync(resumed with { FullScan = true });
        LaneDExpect(idle is { EventsRead: 0, CheckpointsUpdated: 0, ErrorCode: null } && restarted.LastBytesRead <= 512,
            $"Continue reread unchanged history after restart: {idle}, bytes={restarted.LastBytesRead}");
        await ReplaceMiddleAsync(lineA, 20);
        var replay = await restarted.CollectOnceAsync(resumed with { FullScan = true });
        LaneDExpect(replay is { EventsRead: 1, EventsInserted: 0, ErrorCode: null }
            && (await store.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 34,
            $"Replaying the Continue middle row double counted usage: {replay}");
        await File.AppendAllTextAsync(path, lineA);
        File.SetLastWriteTimeUtc(path, LaneDTime.AddSeconds(30).UtcDateTime);
        var append = await restarted.CollectOnceAsync(resumed);
        LaneDExpect(append is { EventsRead: 1, EventsInserted: 1, ErrorCode: null } && restarted.LastBytesRead < 2048
            && (await store.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 46,
            $"Continue must read just the new record on append: {append}, bytes={restarted.LastBytesRead}");
    }

    private static void LaneDSql(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long LaneDLength(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    private static async Task GooseSignatureDeltaAndSchemaDegradationAsync(string root)
    {
        const string schema = """
            CREATE TABLE sessions (
                id TEXT PRIMARY KEY, model TEXT, provider TEXT,
                input_tokens INTEGER NOT NULL, output_tokens INTEGER NOT NULL,
                cached_input_tokens INTEGER NOT NULL DEFAULT 0, created_at TEXT, updated_at TEXT
            );
            """;
        var path = Path.Combine(root, "sessions.db");
        LaneDSql(path, schema + """
            INSERT INTO sessions VALUES ('a','claude-3-7-sonnet',NULL,100,40,5,NULL,'2026-12-20T10:00:00Z');
            INSERT INTO sessions VALUES ('b','gpt-4.1','openai',10,7,0,'2026-12-20T10:01:00Z',NULL);
            INSERT INTO sessions VALUES ('broken',NULL,NULL,22,33,0,NULL,'bad date');
            """);
        var store = new LaneDStore(root);
        LaneDSql(store.Inner.DatabasePath, "PRAGMA journal_mode=WAL;");
        var discovery = LaneDDiscovery(root);
        var options = new GooseCollectorOptions { DatabasePathOverride = path };
        await using var collector = new GooseCollector(options);
        var probe = await collector.ProbeAsync(discovery);
        LaneDExpect(probe.InstallState is HarnessInstallState.InstalledIdle or HarnessInstallState.Active
            && collector.SqliteOpenCount == 0, "Goose opened SQLite in its probe.");
        var context = new HarnessCollectContext(LaneDTime, store, discovery, probe);
        var original = await File.ReadAllBytesAsync(path);
        var first = await collector.CollectOnceAsync(context);
        LaneDExpect(first.EventsRead == 2 && first.EventsInserted == 2 && collector.SqliteOpenCount == 1
            && collector.SkippedRows == 1 && store.CheckpointWrites == 0
            && store.Events[0].Tokens == new HarnessTokenBreakdown(100, 5, 0, 0, 40)
            && store.Events[0].HarnessSourceTier == HarnessSourceTier.WrapperHarnessTurn
            && store.Events[0].BillingProviderId == BillingProviderIds.Anthropic
            && store.Events[1].ObservedAt == LaneDTime.AddMinutes(1) && store.Events[1].TotalTokens == 17,
            "Goose did not ingest the first valid cumulative snapshot.");
        context = context with { NowUtc = LaneDTime.AddSeconds(30) };
        var flush = await collector.CollectOnceAsync(context);
        LaneDExpect(flush.CheckpointsUpdated == 1 && store.CheckpointWrites == 1 && collector.SqliteOpenCount == 1,
            "Goose failed to flush a pending checkpoint without reopening the database.");
        var calls = store.Calls;
        var wal = store.Inner.DatabasePath + "-wal";
        var length = LaneDLength(wal);
        for (var i = 0; i < 60; i++)
        {
            var idle = await collector.CollectOnceAsync(context with { NowUtc = context.NowUtc.AddSeconds(30 * i) });
            LaneDExpect(idle.EventsRead == 0 && idle.CheckpointsUpdated == 0 && idle.ErrorCode is null,
                "An unchanged Goose database produced activity.");
        }
        LaneDExpect(collector.SqliteOpenCount == 1 && store.Calls == calls && LaneDLength(wal) == length
            && original.SequenceEqual(await File.ReadAllBytesAsync(path)) && !File.Exists(path + "-wal")
            && !File.Exists(path + "-shm"), "Idle Goose scans touched SQLite, storage, or external data.");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }

        LaneDSql(path, """
            UPDATE sessions SET input_tokens=130, output_tokens=48, cached_input_tokens=6,
                updated_at='2026-12-20T10:02:00Z' WHERE id='a';
            """);
        var delta = await collector.CollectOnceAsync(context);
        LaneDExpect(delta.EventsRead == 1 && collector.SqliteOpenCount == 2 && store.CheckpointReads == 1
            && store.Events[^1].Tokens == new HarnessTokenBreakdown(30, 1, 0, 0, 8)
            && (await store.Inner.GetUsageOverviewAsync()).GlobalExactTokens.TotalTokens == 201,
            "Goose counted prior totals twice or missed cached tokens.");
        await collector.DisposeAsync();
        var checkpoint = await store.Inner.GetCheckpointAsync(HarnessIds.Goose, path);
        LaneDExpect(checkpoint is { RecordsSeen: 3, ByteOffset: 0, CursorToken: not null },
            "Goose did not flush its baseline on disposal.");

        await using var restarted = new GooseCollector(options);
        LaneDExpect((await restarted.CollectOnceAsync(context)).EventsRead == 0,
            "Goose failed to restore the persisted cumulative baseline.");
        LaneDSql(path, """
            UPDATE sessions SET input_tokens=0,output_tokens=0,cached_input_tokens=0,
                updated_at='2026-12-20T10:03:00Z' WHERE id='a';
            """);
        LaneDExpect((await restarted.CollectOnceAsync(context)).EventsRead == 0, "Goose emitted a zero reset.");
        LaneDSql(path, """
            UPDATE sessions SET input_tokens=5,output_tokens=2,cached_input_tokens=1,
                updated_at='2026-12-20T10:04:00Z' WHERE id='a';
            """);
        LaneDExpect((await restarted.CollectOnceAsync(context)).EventsRead == 1 && store.Events[^1].TotalTokens == 8,
            "Goose failed to count from the reset baseline.");
        LaneDSql(path, """
            UPDATE sessions SET input_tokens=2,output_tokens=1,cached_input_tokens=0,
                updated_at='2026-12-20T10:05:00Z' WHERE id='a';
            """);
        LaneDExpect((await restarted.CollectOnceAsync(context)).EventsRead == 1 && store.Events[^1].TotalTokens == 3,
            "Goose did not reset on a decreased nonzero snapshot.");

        foreach (var variant in new[]
        {
            "CREATE TABLE other(id TEXT);",
            schema.Replace("input_tokens INTEGER NOT NULL,", "other INTEGER NOT NULL,", StringComparison.Ordinal),
            schema.Replace("output_tokens INTEGER", "output_tokens TEXT", StringComparison.Ordinal)
        })
        {
            var bad = Path.Combine(root, Guid.NewGuid().ToString("N") + ".db");
            LaneDSql(bad, variant);
            await using var unsupported = new GooseCollector(new() { DatabasePathOverride = bad });
            var badContext = context with { Probe = await unsupported.ProbeAsync(discovery) };
            var before = store.Calls;
            for (var i = 0; i < 2; i++)
            {
                var result = await unsupported.CollectOnceAsync(badContext);
                LaneDExpect(result.ErrorCode == "unsupported_schema" && result.EventsRead == 0
                    && result.CheckpointsUpdated == 0 && store.Calls == before && unsupported.SqliteOpenCount == 1,
                    "Unknown Goose schema was accepted, reopened or wrote a checkpoint.");
            }
            File.Delete(bad);
        }
    }

    private static async Task ProbeOnlyAndSettingsAsync(string root)
    {
        var windsurf = Path.Combine(root, "Windsurf", "User", "globalStorage");
        var copilot = Path.Combine(root, ".copilot", "session-state");
        var store = new LaneDStore(root);
        var discovery = LaneDDiscovery(root);
        var wslContext = discovery with
        {
            WslHomes = [new WslDistroHome("Ubuntu", @"\\wsl.localhost\Ubuntu\home\dev", true)]
        };
        var candidates = LocalUsageSource.Candidates(wslContext,
        [
            @"\\wsl$\Ubuntu\home\dev\work", @"\\wsl$\Ubuntu\home\developer\work",
            @"\\wsl$\Fake\home\dev\work", @"\\wsl$\Ubuntu\home\dev\..\other",
            @"\\host\share\work", root
        ]).ToArray();
        LaneDExpect(candidates.Length == 2 && candidates[0].Slot == "windows"
            && candidates[1].Slot == "wsl:Ubuntu" && candidates[1].Platform == HarnessPlatformEnvs.Wsl
            && candidates[1].FilePath == @"\\wsl.localhost\Ubuntu\home\dev\work",
            "Local discovery must prefer Windows and restrict WSL roots to reachable homes.");

        await using var absentContinue = new ContinueCollector();
        await using var absentGoose = new GooseCollector();
        foreach (var collector in new IHarnessCollector[] { absentContinue, absentGoose })
        {
            var absent = await collector.ProbeAsync(discovery);
            var context = new HarnessCollectContext(LaneDTime, store, discovery, absent);
            LaneDExpect(absent.InstallState == HarnessInstallState.NotInstalled
                && (await collector.CollectOnceAsync(context)).EventsRead == 0
                && (await collector.CollectOnceAsync(context with
                {
                    Probe = absent with { InstallState = HarnessInstallState.Disabled }
                })).EventsRead == 0 && store.Calls == 0 && absentGoose.SqliteOpenCount == 0,
                "Absent or disabled collectors must not access storage or SQLite.");
        }
        foreach (var (id, name, wsl, directory) in new[]
        {
            (HarnessIds.Windsurf, "Windsurf", false, windsurf),
            (HarnessIds.CopilotCli, "Copilot CLI", true, copilot)
        })
        {
            await using var collector = new ProbeOnlyHarnessCollector(id, name, HarnessSourceTier.WrapperHarnessTurn, wsl);
            var absent = await collector.ProbeAsync(discovery);
            LaneDExpect(absent.InstallState == HarnessInstallState.NotInstalled && absent.RootLocatorHash is null,
                $"{name} probe guessed an installation.");
            Directory.CreateDirectory(directory);
            using var locked = File.Open(Path.Combine(directory, "private.pb"), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None);
            var probe = await collector.ProbeAsync(discovery);
            var context = new HarnessCollectContext(LaneDTime, store, discovery, probe);
            LaneDExpect(probe.InstallState == HarnessInstallState.InstalledIdle && probe.HarnessId == id
                && probe.LastActivityAtUtc is not null && probe.RootLocatorHash == HarnessFingerprints.HashLocator(directory)
                && probe.MetadataJson == """{"collector":"probe_only"}"""
                && await collector.CollectOnceAsync(context) == new HarnessCollectResult(id, "windows", 0, 0, 0, 0, 0, 0)
                && (await collector.CollectOnceAsync(context with { Probe = absent })).EventsRead == 0 && store.Calls == 0,
                $"{name} must remain a directory-only probe.");
        }

        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var old = JsonSerializer.Deserialize<TokenScopeSettings>("""{"schemaVersion":2,"future":{"a":1}}""", json)!.Normalize();
        LaneDExpect(old.SchemaVersion == 2 && old.HarnessDiscoveryEnabled && !old.WslLocalDiscoveryEnabled
            && !new HarnessDiscoveryOptions().WslDiscoveryEnabled
            && old.AiderProjectRoots.Length == 0 && old.DisabledHarnesses.Length == 0
            && old.ExtensionData["future"].GetProperty("a").GetInt32() == 1, "Old settings lost defaults or extension data.");
        var dirtyJson = JsonSerializer.Serialize(new
        {
            harnessDiscoveryEnabled = false,
            wslLocalDiscoveryEnabled = true,
            disabledHarnesses = new[] { " Codex ", "codex-cli", "unrecognized", "unknown", " Aider ", " " },
            aiderProjectRoots = new[] { " /Work ", "/work", "", new string('z', 1025) }
                .Concat(Enumerable.Range(0, 40).Select(i => $"/root/{i}")),
            futureKey = "preserved"
        });
        var cleaned = JsonSerializer.Deserialize<TokenScopeSettings>(dirtyJson, json)!.Normalize();
        LaneDExpect(!cleaned.HarnessDiscoveryEnabled && cleaned.WslLocalDiscoveryEnabled
            && cleaned.DisabledHarnesses.SequenceEqual([HarnessIds.Aider, HarnessIds.CodexCli])
            && cleaned.AiderProjectRoots.Length == 32 && cleaned.AiderProjectRoots[0] == "/Work"
            && cleaned.AiderProjectRoots[^1] == "/root/30" && cleaned.ExtensionData["futureKey"].GetString() == "preserved",
            "Harness aliases, roots or extension data did not normalize.");
        var many = (old with { DisabledHarnesses = Enumerable.Range(0, 70).Select(i => $"otlp:app{i}").ToArray() }).Normalize();
        LaneDExpect(many.DisabledHarnesses.Length == 64 && many.DisabledHarnesses.SequenceEqual(
            many.DisabledHarnesses.Order(StringComparer.Ordinal)), "Disabled harness cap or ordinal sort failed.");
    }

    // Count every collector call, while retaining the real store's insert, replay and aggregation semantics.
    private sealed class LaneDStore(string root) : IHarnessUsageStore
    {
        internal HarnessUsageStore Inner { get; } = new(Path.Combine(root, "tokenscope.db"));
        internal List<HarnessUsageEvent> Events { get; } = [];
        internal int CheckpointReads { get; private set; }
        internal int CheckpointWrites { get; private set; }
        private int EventWrites { get; set; }
        internal int Calls => CheckpointReads + CheckpointWrites + EventWrites;

        public Task<HarnessCheckpoint?> GetCheckpointAsync(
            string harnessId, string sourcePath, CancellationToken cancellationToken = default)
        {
            CheckpointReads++;
            return Inner.GetCheckpointAsync(harnessId, sourcePath, cancellationToken);
        }

        public Task UpsertCheckpointsAsync(
            IReadOnlyList<HarnessCheckpoint> checkpoints, CancellationToken cancellationToken = default)
        {
            CheckpointWrites++;
            return Inner.UpsertCheckpointsAsync(checkpoints, cancellationToken);
        }

        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(
            IReadOnlyList<HarnessUsageEvent> events, CancellationToken cancellationToken = default)
        {
            EventWrites++;
            Events.AddRange(events);
            return Inner.UpsertUsageEventsAsync(events, cancellationToken);
        }

        public Task EnsureSchemaAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpsertRegistryEntryAsync(HarnessRegistryEntry entry, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task UpsertRegistryEntriesAsync(IReadOnlyList<HarnessRegistryEntry> entries,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<HarnessRegistryEntry>> GetRegistryEntriesAsync(bool includeNotInstalled = false,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(IReadOnlyList<HarnessUsageEvent> events,
            HarnessDedupContext? dedupContext, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> ReconcileHigherTierEventsAsync(IReadOnlyList<HarnessUsageEvent> higherTierEvents,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpsertCheckpointAsync(HarnessCheckpoint checkpoint, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<HarnessUsageOverviewSnapshot> GetUsageOverviewAsync(DateTimeOffset? fromUtc = null,
            DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<HarnessUsageBreakdownRow>> GetUsageByHarnessAsync(DateTimeOffset? fromUtc = null,
            DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<BillingProviderUsageBreakdownRow>> GetUsageByBillingProviderAsync(DateTimeOffset? fromUtc = null,
            DateTimeOffset? toUtc = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
