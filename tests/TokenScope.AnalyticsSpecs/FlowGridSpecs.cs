using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;
using TokenScope.Core.Parsing;
using TokenScope.Core.Storage;

/// <summary>One stream of Tokens is cut at the same moments and has the same gaps wherever it is drawn.</summary>
internal static class FlowGridSpecs
{
    private static readonly (string Range, int Hours, int Seconds)[] Ranges =
        [("1h", 1, 60), ("6h", 6, 300), ("24h", 24, 900), ("7d", 168, 3600), ("30d", 720, 14400), ("90d", 2160, 43200)];

    private static OverviewQuery Query((string Range, int Hours, int Seconds) range) =>
        new("token-flow", TimeZoneInfo.Utc, "overview", 1, range.Range, range.Hours, range.Seconds);

    /// <summary>What the OpenAI page calls not observed is a gap in the overview and never a zero. A point is only called partial when the source chain began again in it.</summary>
    public static async Task GapsAsOnTheOpenAiPageAsync()
    {
        var (gaps, partial, zeros, chains, silent) = (0, 0, 0, 0, 0);
        for (var seed = 1; seed <= 4; seed++)
        {
            var folder = Directory.CreateTempSubdirectory("tokenscope-flow-grid-");
            try
            {
                var random = new Random(seed);
                var repository = new TelemetryRepository(Path.Combine(folder.FullName, "spec.db"));
                await repository.InitializeAsync();
                var now = DateTimeOffset.UtcNow;
                var total = 0L;
                // Up to the present, or silent for a while: seed 2 ends twelve minutes ago, seed 3 three hours ago.
                var end = now - (seed switch { 2 => TimeSpan.FromMinutes(12), 3 => TimeSpan.FromHours(3), _ => TimeSpan.FromSeconds(3) });
                for (var time = now.AddHours(-26); time < end; time += random.Next(14) switch
                {
                    0 => TimeSpan.FromMinutes(random.Next(16, 260)), 1 => TimeSpan.FromSeconds(900), 2 => TimeSpan.FromSeconds(902),
                    3 => TimeSpan.FromMinutes(random.Next(10, 15)), _ => TimeSpan.FromSeconds(random.Next(20, 420))
                })
                {
                    var tokens = random.Next(12) == 0 ? 0 : random.Next(1, 90_000);
                    await repository.InsertTokenSampleAsync(Sample(time, total += tokens, tokens));
                    // Now and then the source chain begins again in a quiet spell, which is a gap whatever lies beside it.
                    if (random.Next(2) == 0) await repository.InsertTokenSampleAsync(Sample(time.AddSeconds(random.Next(60, 700)).AddTicks(1), total, 0, baseline: true));
                }
                foreach (var range in Ranges.Take(3))
                {
                    // At the finest the page goes for this range, and no coarser than its own five minutes.
                    var page = await repository.GetTokenFlowSeriesAsync(range.Hours, Math.Min(5, range.Seconds / 60));
                    var at = page.GeneratedAt;
                    var ledger = await repository.ReadOverviewCodexAsync(at, default) with { Complete = true };
                    var flow = new OverviewProjection().Build(Query(range), at, ledger, OverviewLedger.Missing, new([], true), new([], []),
                            codexGaps: await repository.ReadTokenFlowSourceGapsAsync(at.AddHours(-range.Hours).AddSeconds(-range.Seconds), at, default))
                        .Openai.TokenFlow.Single();
                    Expect(flow.Buckets[0].From <= page.WindowStart && flow.Buckets[^1].To == at, $"seed {seed} {range.Range}: {flow.Buckets[0].From:O} to {flow.Buckets[^1].To:O} for the page's {page.WindowStart:O} to {at:O}.");
                    foreach (var bucket in flow.Buckets)
                    {
                        // The overview may begin a little earlier, on its own coarser grid.
                        if (bucket.From < page.WindowStart) continue;
                        var points = page.Points.Where(point => point.BucketStart >= bucket.From && point.BucketStart < bucket.From.AddSeconds(range.Seconds)).ToArray();
                        var lost = points.Count(point => TokenFlowCoverageStates.BreaksContinuity(point.CoverageState));
                        var seen = points.Any(point => point.CoverageState is TokenFlowCoverageStates.Exact or TokenFlowCoverageStates.NoEvent);
                        var broken = points.Count(point => point.CoverageState == TokenFlowCoverageStates.SourceGap);
                        chains += broken;
                        // It is known to be going on. Its silence so far must not make it come and go.
                        var running = bucket.To == at && broken == 0;
                        var where = $"seed {seed}, {range.Range}, {bucket.From:MM-dd HH:mm}: {bucket.Exact?.ToString() ?? "null"} {bucket.Gap}, page {string.Join(",", points.Select(point => point.CoverageState + " " + point.TotalTokens))}";
                        if (lost > 0 && !seen && !running) { gaps++; Expect(bucket is { Exact: null, Gap: "no_coverage" }, "A time nobody observed is no zero. " + where); continue; }
                        Expect(bucket.Exact == points.Sum(point => point.TotalTokens), "The amount differs from the page. " + where);
                        if (broken > 0) { partial++; Expect(bucket.Gap == "partial", "A point with a broken chain is not marked. " + where); }
                        else { if (bucket.Exact == 0) zeros++; if (lost > 0) silent++; Expect(bucket.Gap is null, "A point with a long silence and no broken chain is marked. " + where); }
                    }
                }
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                folder.Delete(true);
            }
        }
        Expect(gaps > 100 && partial > 5 && zeros > 20 && chains > 20 && silent > 10, $"Too little was compared: {gaps} gaps, {partial} partial, {zeros} zeros, {chains} broken chains, {silent} with a silence.");
        Console.WriteLine($"PASS the overview has the gaps of the OpenAI page ({gaps} gaps, {partial} partly observed, {zeros} observed zeros, {chains} broken chains, {silent} with a long silence)");
    }

    /// <summary>A finished point keeps its limits and its amount however often the page is refreshed, for every provider and range.</summary>
    public static Task FinishedPointsStandStillAsync()
    {
        var random = new Random(7);
        var first = new DateTimeOffset(2026, 12, 28, 7, 28, 13, 412, TimeSpan.Zero);
        OverviewNativeRow[] Rows(string session, int seconds) => Enumerable.Range(0, 95 * 86400 / seconds)
            .Select(n => new OverviewNativeRow(first.AddMinutes(20).AddSeconds(-n * seconds - random.Next(seconds)), null, random.Next(1, 9_000), session)).ToArray();
        // A row on a limit, to the tick: it belongs to the bucket that begins there.
        var minute = new DateTimeOffset(2026, 12, 28, 7, 28, 0, TimeSpan.Zero);
        var codex = new OverviewLedger([.. Rows("a", 240), new(minute, null, 1_000_000, "a"), new(minute.AddTicks(-1), null, 3_000_000, "a")], [], true);
        var claude = new OverviewLedger(Rows("b", 500), [], true)
            { DeepSeek = [.. Rows("d", 700).Select(row => new DeepSeekReading(row.At, "d", "deepseek-v4.1", row.Tokens, 0, 0))] };
        var google = new OverviewLedger(Rows("c", 600), [], true);
        var turn = new OverviewTurn("google", "i", "other", "t", "id", first.AddMinutes(-3), null, 700_000, true, StartedAt: first.AddMinutes(-9.4));
        var t3 = new OverviewT3([turn], true) { OpenCode = new([], [], true) };
        var projection = new OverviewProjection();
        foreach (var range in Ranges)
        {
            OverviewSeries[]? before = null;
            foreach (var later in new[] { 0, 0.3, 17, 46.588, 46.589, 61, 200, 907 })
            {
                var at = first.AddSeconds(later);
                var flows = projection.Build(Query(range), at, codex, claude, t3, new([], []), googleLedger: google).Overview.TokenFlow;
                Expect(flows.Length == 4, "A provider has no flow.");
                foreach (var flow in flows)
                {
                    var where = $"{flow.Provider} {range.Range} at {at:HH:mm:ss.fff}";
                    var width = TimeSpan.FromSeconds(range.Seconds);
                    Expect(flow.Buckets.All(b => b.From.ToUnixTimeMilliseconds() % (range.Seconds * 1000L) == 0), where + ": a point does not begin on the grid.");
                    Expect(flow.Buckets.SkipLast(1).All(b => b.To == b.From + width) && flow.Buckets.Zip(flow.Buckets.Skip(1)).All(pair => pair.First.To == pair.Second.From), where + ": the points do not follow each other.");
                    Expect(flow.Buckets[^1].To == at && flow.Buckets[^1].From < at && at - flow.Buckets[^1].From <= width, where + ": the last point does not end at the time of reading.");
                    Expect(flow.Buckets[0].From <= at.AddHours(-range.Hours) && flow.Buckets[0].To > at.AddHours(-range.Hours), where + ": the range does not begin with the point that holds its start.");
                    var from = flow.Buckets[0].From;
                    var rows = flow.Provider switch { "openai" => codex.Rows, "anthropic" => claude.Rows, "google" => google.Rows, _ => claude.DeepSeek.Select(r => new OverviewNativeRow(r.At, null, r.Total!.Value)).ToArray() };
                    var expected = rows.Where(r => r.At >= from && r.At < at).Sum(r => r.Tokens) + (flow.Provider == "google" && turn.At < at ? 700_000 : 0);
                    Expect(flow.Buckets.Sum(b => (decimal)(b.Exact ?? 0)) == expected, $"{where}: {flow.Buckets.Sum(b => b.Exact)} instead of {expected}.");
                    foreach (var bucket in before?.Single(s => s.Provider == flow.Provider).Buckets.SkipLast(1) ?? [])
                        if (bucket.From >= from)
                        {
                            var now = flow.Buckets.Single(b => b.From == bucket.From);
                            // Only the next use shows that Codex was observed since the last one: then the open end becomes a quiet time.
                            var settled = flow.Provider == "openai" && now.Gap is null && now.Exact == (bucket.Exact ?? 0);
                            Expect(now == bucket || settled, $"{where}: the finished point {bucket.From:MM-dd HH:mm} changed from {bucket.Exact} {bucket.Gap} to {now.Exact} {now.Gap}.");
                        }
                }
                before = flows;
            }
        }
        // An hour after the last use, minute by minute: the point that is still running is always there, and only behind it is a gap.
        foreach (var range in Ranges)
            for (var minutes = 60; minutes < 60 + range.Seconds / 60 && minutes < 200; minutes++)
            {
                var at = first.AddMinutes(20 + minutes);
                var last = projection.Build(Query(range), at, codex, OverviewLedger.Missing, new([], true), new([], [])).Openai.TokenFlow.Single().Buckets[^1];
                Expect(last is { Exact: not null, Gap: null }, $"{range.Range}: the running point is gone {minutes} minutes after the last use.");
            }
        Console.WriteLine("PASS finished points stand still for every provider and range");
        return Task.CompletedTask;
    }

    private static TokenSample Sample(DateTimeOffset at, long total, long delta, bool baseline = false)
    {
        var (sum, step) = (new TokenUsage(total, 0, 0, 0, 0, total), new TokenUsage(delta, 0, 0, 0, 0, delta));
        return new TokenSample("flow-" + at.UtcTicks, "codex", "flow-grid", at, sum, baseline ? TokenUsage.Empty : step, baseline, ProvenanceGrade.LocalExact)
        {
            LogicalEventKey = EventKeyFactory.CreateLogicalToken("codex", "flow-grid", at.UtcTicks), TokenOrdinal = at.UtcTicks,
            SemanticFingerprint = EventKeyFactory.CreateTokenSemanticFingerprint(at, sum, step, null)
        };
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
