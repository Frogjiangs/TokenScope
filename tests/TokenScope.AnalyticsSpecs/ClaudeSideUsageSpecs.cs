using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Monitoring;
using TokenScope.Core.T3Code;

/// <summary>
/// The calls Claude Code makes beside the conversation, from the files it writes to what one percent is worth. The same
/// script plays both sides: it writes the files and keeps what the turn has to report.
/// </summary>
internal static class ClaudeSideUsageSpecs
{
    private const string Opus = ClaudeModelPricing.CurrentOpus, Haiku = "claude-haiku-5-5", DeepSeek = "deepseek-v4.1-flash";
    private const string First = "11111111-1111-4111-8111-111111111111", Second = "33333333-3333-4333-8333-333333333333";
    private const string Org = "22222222-2222-4222-8222-222222222222";

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>
    /// The report of a turn was gone before it was read. An agent went on after it, which the next report has and the ledger too.
    /// </summary>
    public static async Task AMissedTurnAsync()
    {
        await using var world = await World.CreateAsync();
        world.Respond(10, "m1", 5m);
        world.Report(60, started: 5);
        world.LoseLog();
        world.Respond(80, "agent", 6m);
        world.Respond(110, "m2", 1m);
        world.Report(160, started: 100);
        world.Respond(210, "m3", 1m);
        world.Report(260, started: 200);
        await world.ScanAsync();
        Require(await world.CountAsync("SELECT COUNT(DISTINCT result_id) FROM cc_turn_usage;") == 2, "The reports are not the two that were left.");
        Require((await world.BookAsync()).Usage is { Count: 0 }, $"The response of an agent counts once more: {await world.BookTextAsync()}.");
        // The turns after it add up again, a call without a record among them.
        world.Respond(310, "m4", 1m);
        world.Use(Opus, new(539, 212, 636, 0, 445_265, 0));
        world.Report(360, started: 300);
        world.Respond(410, "m5", 1m);
        world.Report(460, started: 400);
        await world.ScanAsync();
        Require((await world.BookAsync()).Usage.Single() is { Source: "unrecorded" } hidden && hidden.At == world.At(360), "The turns after the missed one no longer add up.");
    }

    /// <summary>The turns of a round are found without reading those of all others, however many there are.</summary>
    public static async Task TurnsAreFoundByTimeAsync()
    {
        await using var world = await World.CreateAsync();
        world.Respond(10, "m1", 5m);
        world.Report(60, started: 5);
        await world.ScanAsync();
        var steps = await world.StepsAsync(ClaudeSideBook.TurnsOfPeriod);
        Require(steps.Count(x => x.StartsWith("SEARCH", StringComparison.Ordinal)) == 3
            && steps.Any(x => x.Contains("ix_cc_turn_usage_time (observed_at>? AND observed_at<?)", StringComparison.Ordinal))
            && !steps.Any(x => x.StartsWith("SCAN", StringComparison.Ordinal) && x is not ("SCAN s" or "SCAN p")), "All turns are read: " + string.Join("; ", steps));
    }

    /// <summary>Three searches sent in one millisecond are three, in a new ledger, in one of r54 and after going back to r54.</summary>
    public static async Task ParallelSearchesAsync()
    {
        await using var world = await World.CreateAsync();
        world.Respond(10, "m1", 5m);
        foreach (var n in new[] { 1, 2, 3 }) world.Send(11, "WebSearch", "s" + n, Opus);
        world.Send(11, "WebFetch", "f1", Haiku);
        await world.ScanAsync();
        Require(await world.CountAsync("SELECT COUNT(*) FROM cc_side_calls;") == 4, "Calls sent together were stored as one.");
        var keys = await world.TextAsync("SELECT group_concat(call_key) FROM (SELECT call_key FROM cc_side_calls ORDER BY call_key);");
        await world.ScanAsync(restart: true);
        Require(await world.TextAsync("SELECT group_concat(call_key) FROM (SELECT call_key FROM cc_side_calls ORDER BY call_key);") == keys,
            "Reading the file again after a start changed the calls.");

        // What r54 does with this file: its index by the same name, and its insert of all four lines under one key each.
        const string old = """
            CREATE TABLE IF NOT EXISTS cc_side_calls (call_key TEXT PRIMARY KEY, root_kind TEXT NOT NULL, session_key TEXT NOT NULL,
                observed_at TEXT NOT NULL, plugin TEXT, source TEXT, model TEXT NOT NULL, recorded_at TEXT);
            CREATE UNIQUE INDEX IF NOT EXISTS ix_cc_side_calls_native ON cc_side_calls (session_key, observed_at, COALESCE(plugin, ''));
            CREATE INDEX IF NOT EXISTS ix_cc_side_calls_observed ON cc_side_calls (observed_at);
            """;
        await world.RunAsync(old);
        var first = await world.TextAsync("SELECT call_key FROM cc_side_calls WHERE ordinal=0;");
        for (var n = 0; n < 4; n++)
            await world.RunAsync($"""
                INSERT OR IGNORE INTO cc_side_calls (call_key, root_kind, session_key, observed_at, plugin, source, model, recorded_at)
                SELECT call_key, root_kind, session_key, observed_at, plugin, source, model, recorded_at FROM cc_side_calls WHERE call_key='{first}';
                """);
        Require(await world.CountAsync("SELECT COUNT(*) FROM cc_side_calls;") == 4, "The version before added a call of its own.");

        // A ledger r54 has written holds the first of them, under the key it has always had.
        await world.RunAsync($"DROP TABLE cc_side_calls; {old}");
        await world.RunAsync("INSERT INTO cc_side_calls VALUES ($key,'t3:one',$session,$at,NULL,'WebSearch',$model,$at);",
            ("$key", first), ("$session", ClaudeQuotaSignalKeys.ShortHash(World.Session)), ("$at", ClaudeCodeStore.Format(world.At(11))),
            ("$model", Opus));
        await world.ScanAsync(restart: true);
        Require(await world.TextAsync("SELECT group_concat(call_key) FROM (SELECT call_key FROM cc_side_calls ORDER BY call_key);") == keys,
            "The upgrade lost a call or stored the old one twice.");
    }

    /// <summary>A turn at a time: the messages and what is settled beside them are what Claude Code has reported.</summary>
    public static async Task EveryTurnAddsUpAsync()
    {
        await using var world = await World.CreateAsync();
        // Three searches at once, one more that failed, all without usage.
        world.Respond(10, "m1", 5m);
        foreach (var n in new[] { 1, 2, 3 }) world.Send(11, "WebSearch", "s" + n, Opus);
        world.Send(12, "WebSearch", "s4", Opus);
        world.Came(13, "s4", answered: false);
        world.Came(15, "s2", side: new(13_700, 900, 0, 0, 0, 1));
        world.Came(16, "s1", side: new(13_650, 1_100, 0, 0, 0, 1));
        world.Came(18, "s3", side: new(14_002, 731, 0, 0, 0, 1));
        world.Respond(20, "m2", 3m);
        world.Report(60, started: 5);
        // The next one was only half written when the log was read.
        world.Send(100, "fork", "k1", Opus, "cache-keepwarm");
        world.Came(102, "k1", side: new(3, 1, 0, 0, 640_000, 0), written: true);
        world.Respond(125, "m3", 2m);
        world.Send(126, "WebFetch", "f1", Haiku);
        world.Came(130, "f1", side: new(16_000, 1_800, 0, 0, 0, 0));
        world.Send(140, "compact", "c1", Opus);
        world.Came(170, "c1", side: new(2_000, 9_000, 400, 12, 450_000, 0), written: true);
        world.Report(180, started: 120, half: true);
        await world.ScanAsync();
        Require(await world.CountAsync("SELECT COUNT(DISTINCT result_id) FROM cc_turn_usage;") == 1, "Half a line was taken for a report.");
        world.CompleteLine();
        await world.ScanAsync();
        await world.AddsUpAsync(60, 180);
        Require((await world.BookAsync()).Usage.Where(x => x.Source == "WebSearch").Select(x => (x.At, x.Tokens.Searches))
            .SequenceEqual([(world.At(15), 1), (world.At(16), 1), (world.At(18), 1)]), "The searches are not at their moments, or the failed one got a part.");

        // Claude Code did not write the search down. The conversation has when it asked for it.
        world.Respond(205, "m4", 1m, "WebSearch");
        world.Use(Opus, new(13_900, 850, 0, 0, 0, 1));
        world.Report(240, started: 200);
        // A call nothing has written down. It reads the cache as a response does, which waits for the next turn.
        world.Respond(260, "m5", 1m);
        world.Use(Opus, new(539, 212, 636, 0, 445_265, 0));
        world.Report(300, started: 250);
        await world.ScanAsync();
        await world.AddsUpAsync(60, 180, 240);
        Require((await world.BookAsync()).Usage.All(x => x.Source != "unrecorded"), "A response that may still come was taken for a side call.");
        world.Respond(330, "m6", 1m);
        world.Report(360, started: 310);
        await world.ScanAsync();
        await world.AddsUpAsync(60, 180, 240, 300, 360);
        Require((await world.BookAsync()).Usage.Single(x => x.Source == "unrecorded") is { From: var from } hidden
            && from == world.At(240) && hidden.At == world.At(300), "A call of an unknown moment got one.");

        // The turn at 380 never ended: T3 was started again, the counters are at zero and the log has another name.
        world.Respond(380, "m7", 4m, reported: false);
        world.Rotate();
        world.Restart();
        world.Respond(405, "m8", 1m);
        world.Send(406, "WebSearch", "s5", Opus);
        world.Came(410, "s5", side: new(13_800, 640, 0, 0, 0, 1));
        world.Report(420, started: 400);
        // The report counts a response the conversation dates after it.
        world.Respond(481, "m9", 1m);
        world.Report(480, started: 430);
        await world.ScanAsync();
        await world.AddsUpAsync(60, 180, 240, 300, 360, 420);
        Require(!(await world.BookAsync()).Usage.Any(x => x.At > world.At(420)), "A response dated after its report was counted twice.");
        world.Respond(500, "m10", 1m);
        world.Report(540, started: 490);
        await world.ScanAsync();
        await world.AddsUpAsync(60, 180, 240, 300, 360, 420, (480, 540));

        // Two accounts in one turn, then the second one alone.
        world.Respond(560, "m11", 1m);
        world.SignIn(Second);
        world.Respond(570, "m12", 1m, "WebSearch");
        world.Use(Opus, new(13_600, 900, 0, 0, 0, 1));
        world.Report(600, started: 550);
        world.Respond(620, "m13", 1m, "WebSearch");
        world.Use(Opus, new(13_500, 950, 0, 0, 0, 1));
        world.Report(660, started: 610);
        await world.ScanAsync();
        await world.AddsUpAsync(60, 180, 240, 300, 360, 420, (480, 540), 600, 660);
        var book = await world.BookAsync();
        // The search of the turn with both is of nobody known. It counts, and for the limit of an account it stays open.
        Require(book.Usage.Where(x => x.At > world.At(540)).ToArray() is [{ At: var both, Account: null, Tokens.Input: 13_600 }, { At: var at, Account: var account }]
            && both == world.At(570) && at == world.At(620) && account == ClaudeQuotaSignalKeys.Hash(Second)
            && book.Open.Single().At == world.At(570), "A turn of two accounts was given to one of them, or its search was lost.");
        Require(book.Usage.Where(x => x.At < world.At(540)).All(x => x.Account == ClaudeQuotaSignalKeys.Hash(First)),
            "Use before the change went to another account.");

        // The same reports come again in another log. Everything is read once more, twice.
        var stored = await world.CountAsync("SELECT COUNT(*) FROM cc_turn_usage;");
        world.RepeatLog();
        for (var n = 0; n < 2; n++)
        {
            await world.ScanAsync(restart: true, again: true);
            var same = await world.BookAsync();
            Require(await world.CountAsync("SELECT COUNT(*) FROM cc_turn_usage;") == stored && same.Usage.SequenceEqual(book.Usage)
                && same.Settled.SetEquals(book.Settled) && same.Open.SequenceEqual(book.Open), "Reading everything again changed the side calls.");
        }
        Require((await world.Store.GetTotalsAsync()).Messages == 13
            && !(await world.TextAsync("SELECT group_concat(sql) FROM sqlite_schema WHERE name LIKE 'cc_side%' OR name LIKE 'cc_turn%';"))!
                .Contains("text", StringComparison.Ordinal), "Side calls entered the messages, or their tables hold a text.");
    }

    /// <summary>A response that is not in the ledger yet is no side call, and is none afterwards.</summary>
    public static async Task IncompleteLedgerWaitsAsync()
    {
        await using var world = await World.CreateAsync();
        world.Respond(10, "m1", 1m, "WebSearch");
        world.Use(Opus, new(13_700, 900, 0, 0, 0, 1));
        var late = world.Lines(() => world.Respond(20, "m2", 6m)).Single().Write;
        world.Report(60, started: 5);
        await world.ScanAsync();
        var book = await world.BookAsync();
        Require(await world.CountAsync("SELECT COUNT(*) FROM cc_turn_usage;") == 1 && book.Usage.Count == 0 && book.Open.Count == 1,
            "A turn was settled without one of its responses.");
        await late();
        await world.ScanAsync();
        await world.AddsUpAsync(60);
        Require((await world.BookAsync()) is { Open.Count: 0, Usage: [{ Source: "WebSearch", Tokens.Input: 13_700 }] },
            "The turn was not settled once its responses were there.");
        // The answer to the user stands in the same line and can be long. The same words in a tool's output are no report.
        world.Respond(80, "m3", 1m, "WebSearch");
        world.Use(Opus, new(13_701, 901, 0, 0, 0, 1));
        world.Report(120, started: 70, answer: new string('a', 300_000));
        world.Log(JsonSerializer.Serialize(new { type = "user", text = world.LastLine }), 121);
        await world.ScanAsync();
        await world.AddsUpAsync(60, 120);
        Require(await world.CountAsync("SELECT COUNT(*) FROM cc_turn_usage;") == 2, "A quoted report was counted.");
    }

    /// <summary>One percent is a dollar here. Segments with side calls say so too, once the calls are known.</summary>
    public static async Task ConversionCountsSettledCallsAsync()
    {
        await using var world = await World.CreateAsync();
        async Task<decimal?> RoundAsync()
        {
            await world.ScanAsync();
            return (await OverviewHeroEstimates.CalibrateClaudePoolUsdAsync(world.Database, ClaudeQuotaSignalKeys.Hash(First)!,
                "five_hour", 50, default)).StandardRoundUsd;
        }
        async Task ReadingAsync(int second) => await world.ReadingAsync(second, world.Spent);

        await ReadingAsync(0);
        world.Respond(10, "m1", 1.5m);
        foreach (var n in new[] { 1, 2, 3 }) world.Send(11, "WebSearch", "s" + n, Opus);
        foreach (var n in new[] { 1, 2, 3 }) world.Came(20 + n, "s" + n, side: new(50_000, 4_000, 0, 0, 0, 1));
        world.Report(50, started: 5);
        await ReadingAsync(60);
        world.Respond(70, "m2", 1.2m);
        world.Send(75, "compact", "c1", Opus);
        world.Came(110, "c1", side: new(20_000, 9_000, 400, 0, 450_000, 0), written: true);
        await ReadingAsync(120);
        Require(await RoundAsync() is 100m, $"Known side calls did not count: {await RoundAsync()}.");

        // Not reported yet: as before, the segment says nothing.
        world.Respond(130, "m3", 1m, "WebSearch");
        world.Use(Opus, new(200_000, 40_000, 0, 0, 0, 5));
        await ReadingAsync(180);
        Require(await RoundAsync() is 100m, "A search of unknown usage changed the figure.");
        world.Report(190, started: 125);
        Require(await RoundAsync() is 100m, $"A search that was reported did not count: {await RoundAsync()}.");

        // A call of an unknown moment in a turn across two segments: neither says anything. Within one it counts.
        world.Respond(200, "m4", 1m);
        await ReadingAsync(240);
        world.Respond(250, "m5", 1m);
        world.Use(Opus, new(539, 40_000, 636, 0, 445_265, 0));
        world.Report(310, started: 195);
        await ReadingAsync(312);
        world.Restart();
        world.Respond(330, "m6", 1m);
        world.Use(Opus, new(539, 40_000, 636, 0, 445_265, 0));
        world.Report(350, started: 320);
        await ReadingAsync(360);
        world.Respond(370, "m7", 1m);
        world.Report(390, started: 365);
        await ReadingAsync(420);
        Require(await RoundAsync() is 100m, $"A call of an unknown moment was put somewhere: {await RoundAsync()}.");

        // Under an official offer the meter counts everything for less, the side calls too.
        await world.PlanAsync("claude_max");
        var before = OfficialOffers.Table;
        OfficialOffers.Table = [new("claude", world.At(-7200), world.At(6000), [300], 2m, ["claude_max"], "made up")];
        OverviewHeroEstimates.ForgetKeptClaudeFigures();
        try { Require(await RoundAsync() is 50m, $"The offer was not for the side calls: {await RoundAsync()}."); }
        finally
        {
            OfficialOffers.Table = before;
            OverviewHeroEstimates.ForgetKeptClaudeFigures();
        }
    }

    /// <summary>
    /// The lines arrive in any order between the files, and the page asks all the time. What it says in the end is what a
    /// ledger says that has read everything at once and was never asked before.
    /// </summary>
    public static async Task LateLinesLeaveNothingBehindAsync()
    {
        // One percent is a dollar throughout. Only the page, which is not counted, takes a fifth of a cent more.
        static void Talk(World world)
        {
            world.Read(0);
            world.Respond(10, "m1", 2m);
            foreach (var n in new[] { 1, 2, 3 }) world.Send(11, "WebSearch", "s" + n, Opus);
            foreach (var n in new[] { 1, 2, 3 }) world.Came(20 + n, "s" + n, side: new(50_000 + n, 4_000, 0, 0, 0, 1));
            world.Report(50, started: 5);
            world.Read(60);
            world.Respond(70, "m2", 1.2m);
            world.Send(75, "compact", "c1", Opus);
            world.Came(110, "c1", side: new(20_000, 9_000, 400, 0, 450_000, 0), written: true);
            world.Report(115, started: 65);
            world.Read(120);
            world.Respond(130, "m3", 1m, "WebSearch");
            world.Use(Opus, new(200_000, 40_000, 0, 0, 0, 5));
            world.Report(170, started: 125);
            world.Read(180);
            world.Respond(190, "m4", 1m);
            world.Use(Opus, new(539, 40_000, 636, 0, 445_265, 0));
            world.Report(230, started: 185);
            world.Read(240);
            world.Respond(250, "m5", 2m);
            world.Send(255, "WebFetch", "f1", Haiku);
            world.Came(260, "f1", side: new(16_000, 1_800, 0, 0, 0, 0));
            world.Report(290, started: 245);
            world.Read(300);
            world.Restart();
            // The report at 390 has a response the conversation dates after it.
            world.Respond(391, "m6", 1m);
            world.Report(390, started: 320);
            world.Respond(400, "m7", 1m, "WebSearch");
            world.Use(Opus, new(60_000, 9_000, 0, 0, 0, 2));
            world.Report(415, started: 392);
            world.Read(420);
            world.Respond(430, "m8", 1m);
            world.Report(470, started: 425);
            world.Read(480);
        }

        var offers = OfficialOffers.Table;
        try
        {
            for (var seed = 1; seed <= 4; seed++)
            {
                OverviewHeroEstimates.ForgetKeptClaudeFigures();
                await using var cold = await World.CreateAsync();
                await using var warm = await World.CreateAsync(cold.Now);
                OfficialOffers.Table = seed % 2 == 1 ? []
                    : [new("claude", cold.At(-7200), cold.At(6000), [300], 2m, ["claude_max"], "made up")];
                foreach (var world in new[] { cold, warm }) await world.PlanAsync("claude_max");

                foreach (var (_, write) in cold.Lines(() => Talk(cold))) await write();
                await cold.ScanAsync();
                var expected = (Round: await cold.RoundAsync(), Book: await cold.BookTextAsync());
                Require(expected.Round is > 99.9m and <= 100m && expected.Book.Contains("unrecorded") && expected.Book.Contains("open 0"),
                    $"Read at once, a percent is {expected.Round} of 100.\n{expected.Book}");

                var random = new Random(seed);
                var files = warm.Lines(() => Talk(warm)).GroupBy(x => x.File).Select(x => new Queue<Func<Task>>(x.Select(y => y.Write))).ToArray();
                var others = 0;
                while (files.Where(x => x.Count > 0).ToArray() is { Length: > 0 } left)
                {
                    // Sometimes one file is far ahead of the others.
                    var file = left[random.Next(left.Length)];
                    for (var n = random.Next(1, 7); n > 0 && file.Count > 0; n--) await file.Dequeue()();
                    await warm.ScanAsync(restart: random.Next(5) == 0);
                    if (await warm.RoundLaterAsync() != expected.Round) others++;
                }
                Require(others > 0, "No figure was ever worked out from half a ledger.");
                var after = (Round: await warm.RoundLaterAsync(), Book: await warm.BookTextAsync());
                OverviewHeroEstimates.ForgetKeptClaudeFigures();
                Require(after == expected && await warm.RoundAsync() == expected.Round,
                    $"Order {seed}: {after.Round} instead of {expected.Round}.\n{after.Book}\ninstead of\n{expected.Book}");
            }
        }
        finally
        {
            OfficialOffers.Table = offers;
            OverviewHeroEstimates.ForgetKeptClaudeFigures();
        }
    }

    // Two accounts, another provider's model, and every way in which side calls become known.
    private static void Day(World world)
    {
        world.Respond(10, "m1", 2m);
        foreach (var n in new[] { 1, 2, 3 }) world.Send(11, "WebSearch", "s" + n, Opus);
        foreach (var n in new[] { 1, 2, 3 }) world.Came(20 + n, "s" + n, side: new(50_000 + n, 4_000, 0, 0, 0, 1));
        world.Respond(30, "m2", 1m);
        world.Report(50, started: 5);
        world.Send(75, "compact", "c1", Opus);
        world.Came(110, "c1", side: new(20_000, 9_000, 400, 12, 450_000, 0), written: true);
        world.Respond(112, "m3", 1m);
        world.Report(115, started: 65);
        world.Respond(130, "m4", 1m, "WebSearch");
        world.Use(Opus, new(200_000, 40_000, 0, 0, 0, 5));
        world.Report(170, started: 125);
        world.Send(172, "fork", "k1", Opus, "cache-keepwarm");
        world.Came(174, "k1", side: new(3, 1, 0, 0, 640_000, 0), written: true);
        world.Respond(190, "m5", 1m);
        world.Use(Opus, new(539, 40_000, 636, 0, 445_265, 0));
        world.Report(230, started: 185);
        // Another provider through Claude Code, whose calls are its own.
        world.Respond(235, "d1", 1m, model: DeepSeek);
        world.Use(DeepSeek, new(7_000, 300, 0, 0, 0, 0));
        world.Report(240, started: 232);
        world.Respond(250, "m6", 2m);
        world.Send(255, "WebFetch", "f1", Haiku);
        world.Came(260, "f1", side: new(16_000, 1_800, 0, 0, 0, 0));
        world.Report(290, started: 245);
        world.SignIn(Second);
        world.Respond(310, "m7", 1m);
        world.Send(315, "WebFetch", "f2", Haiku);
        world.Came(320, "f2", side: new(12_000, 1_100, 0, 0, 0, 0));
        world.Report(350, started: 305);
        world.Respond(380, "m8", 1m);
        world.Report(420, started: 375);
        world.Respond(430, "m9", 1m);
        world.Report(470, started: 425);
    }

    /// <summary>
    /// While the lines arrive the overview, the page and the cards never say different things. Read in their order the count
    /// never goes back, and in the end it is what the turns have reported: by model, by account and by kind of token.
    /// </summary>
    public static async Task EveryPageCountsThemAsync()
    {
        for (var seed = 0; seed <= 3; seed++)
        {
            await using var world = await World.CreateAsync();
            var random = new Random(seed);
            var lines = world.Lines(() => Day(world));
            var files = (seed == 0 ? [lines] : lines.GroupBy(x => x.File).Select(x => x.ToList())).Select(x => new Queue<Func<Task>>(x.Select(y => y.Write))).ToArray();
            var before = 0L;
            while (files.Where(x => x.Count > 0).ToArray() is { Length: > 0 } left)
            {
                var file = left[random.Next(left.Length)];
                for (var n = random.Next(1, seed == 0 ? 2 : 7); n > 0 && file.Count > 0; n--) await file.Dequeue()();
                await world.ScanAsync(restart: random.Next(12) == 0);
                var (overview, page, _, _, cards, today) = await world.PagesAsync();
                var (whole, all) = (overview.Exact!.Value, page.Totals?.TotalTokens ?? 0);
                Require(whole == all && whole == cards && today, $"Order {seed}: the overview says {whole}, the page {all}, the cards {cards}.");
                Require(seed != 0 || whole >= before, $"The count went back from {before} to {whole}.");
                before = whole;
            }

            var (last, full, usd, windows, _, _) = await world.PagesAsync();
            var claude = world.Used.Where(x => x.Key != DeepSeek).ToDictionary();
            var found = full.Models.ToDictionary(x => x.Model, x => new ClaudeSideTokens(x.Totals.InputTokens, x.Totals.OutputTokens,
                x.Totals.CacheWrite5mTokens, x.Totals.CacheWrite1hTokens, x.Totals.CacheReadTokens, 0));
            Require(claude.Count == 2 && found.Count == 2 && claude.All(x => (x.Value with { Usd = 0m, Searches = 0 }) == found[x.Key]),
                $"Order {seed}: reported {World.Text(claude)}, on the page {World.Text(found)}.");
            Require(Math.Abs(usd - claude.Values.Sum(x => x.Usd)) < 0.000001m, $"Order {seed}: {usd} instead of {claude.Values.Sum(x => x.Usd)}.");
            Require(last.Parts.Single().MismatchCount == 0 && last.Exact == claude.Values.Sum(World.All), "T3 and the ledger no longer mean the same turns.");
            Require(windows == last.Exact, $"Order {seed}: the five-hour windows have {windows} of {last.Exact}.");
            Require(full.Totals!.Messages == 9 && full.Models.Sum(x => x.Totals.Messages) == 9, "A side call was counted as a response.");
            // The second account has the last three responses and one page.
            Require(full.Accounts.Select(x => x.Totals.TotalTokens).Order().First() == 3 * World.All(World.Response(1m)) + 13_100,
                "The accounts do not have what is theirs: " + string.Join(", ", full.Accounts.Select(x => $"{x.AccountKey} {x.Totals.TotalTokens}")));
        }
    }

    /// <summary>
    /// What is followed is what a read of everything finds, whatever arrives in whatever order. A conversation nothing has
    /// happened to is not looked at again, and nobody is told of a change when there is none.
    /// </summary>
    public static async Task FollowedEqualsReadAtOnceAsync()
    {
        static string Text(ClaudeSideRows rows) => rows.Since + "\n" + string.Join("\n", rows.All.Select(row => row.ToString()));
        var kinds = new HashSet<string>();
        for (var seed = 1; seed <= 6; seed++)
        {
            await using var world = await World.CreateAsync();
            var random = new Random(seed);
            var side = new ClaudeSideLedger(world.Store.DatabasePath) { Keep = true };
            var files = world.Lines(() => Day(world)).GroupBy(x => x.File).Select(x => new Queue<Func<Task>>(x.Select(y => y.Write))).ToArray();
            while (files.Where(x => x.Count > 0).ToArray() is { Length: > 0 } left)
            {
                var file = left[random.Next(left.Length)];
                for (var n = random.Next(1, 5); n > 0 && file.Count > 0; n--) await file.Dequeue()();
                await world.ScanAsync(restart: random.Next(12) == 0);
                // Now and then somebody closes and opens it, or lets several changes pass.
                if (random.Next(5) == 0) continue;
                side.Keep = random.Next(6) != 0;
                var rows = await side.ReadAsync(default);
                var fresh = await new ClaudeSideLedger(world.Store.DatabasePath).ReadAsync(default);
                Require(Text(rows) == Text(fresh), $"Order {seed}: followed\n{Text(rows)}\nread at once\n{Text(fresh)}");
                foreach (var row in rows.All) kinds.Add($"{row.Kind} {row.Timed}");
                Require(ReferenceEquals(rows, await side.ReadAsync(default)), "Nothing was written, and it is another answer.");
            }
            var end = await side.ReadAsync(default);
            var counts = side.Counts;
            Require(counts is { Built: <= 3, Followed: > 5 }, $"Order {seed}: it was read in full {counts.Built} times and followed {counts.Followed} times.");

            // A response of a turn that goes on settles nothing, and one more turn settles its conversation alone.
            world.Respond(500, "n1", 1m);
            await world.ScanAsync();
            await side.ReadAsync(default);
            var again = side.Counts.Settled;
            world.Respond(510, "n2", 1m);
            await world.ScanAsync();
            Require(ReferenceEquals(end, await side.ReadAsync(default)) && side.Counts.Settled == again, "A response of a running turn settled its conversation again.");
            world.Send(511, "WebFetch", "f9", Haiku);
            world.Came(515, "f9", side: new(9_000, 800, 0, 0, 0, 0));
            world.Report(530, started: 495);
            await world.ScanAsync();
            var one = (await side.ReadAsync(default)).All;
            Require(one.Length == end.All.Length + 1 && one[^1] is { Kind: "page", Tokens.Input: 9_000, Timed: true } && side.Counts.Settled == again + 1
                && side.Counts.Built == counts.Built, "One more turn was not one more turn.");
            Require(end.Share(one, one[0].At) is { Parts.Count: 5, Since: null } share && share.Tokens == share.Parts.Sum(x => x.Tokens)
                && share.Tokens == one.Sum(x => x.Tokens.Total) && end.Share(one, null)!.Since == world.At(5) && end.Share([], null) is null,
                "The parts are not the whole, or it does not say since when all are known.");
            side.Close();
        }
        Require(kinds.IsSupersetOf(["search True", "page True", "compact True", "keep_warm True", "other False"]),
            "Not every kind came up: " + string.Join(", ", kinds));
    }

    private sealed class World : ClaudeLedgerWorld
    {
        public const string Session = "44444444-4444-4444-8444-444444444444";
        private readonly ClaudeQuotaSignalStore _signals;
        private readonly Dictionary<string, (string Parent, string Source, string Model)> _sent = [];
        private readonly Dictionary<string, ClaudeSideTokens> _since = [];
        private readonly List<(int To, Dictionary<string, ClaudeSideTokens> Models)> _reports = [];
        private ClaudeCodeCollector? _collector;
        private ClaudeQuotaSignalCollector? _logs;
        private List<(string File, Func<Task> Write)>? _held;
        private readonly List<(int At, string? Line, long Tokens)> _ended = [];
        private (string? Line, long Tokens) _said;
        private decimal _total;
        private int _line, _rest;

        private World(DateTimeOffset? now) : base(0, now ?? DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600))
        {
            _signals = new(Store.DatabasePath);
        }

        private string Projects => Path.Combine(Folder, "config", "projects");
        private string Transcript => Path.Combine(Projects, "p", Session + ".jsonl");
        private string Calls => Path.Combine(Projects, "p", Session, "subagents", "model-calls", "calls.jsonl.record");
        private string Logs => Path.Combine(Folder, "t3", "userdata", "logs", "provider");
        private string LogFile => Path.Combine(Logs, "events.thread.log");
        public SqliteConnection Database => Peer;
        public decimal Spent { get; private set; }
        public string LastLine { get; private set; } = "";
        public DateTimeOffset At(int second) => Now.AddSeconds(second);

        public static async Task<World> CreateAsync(DateTimeOffset? now = null)
        {
            var world = new World(now);
            Directory.CreateDirectory(Path.GetDirectoryName(world.Calls)!);
            Directory.CreateDirectory(world.Logs);
            await File.WriteAllTextAsync(Path.Combine(world.Folder, "t3", "userdata", "settings.json"), JsonSerializer.Serialize(new
            {
                providerInstances = new { one = new { driver = "claudeAgent", config = new { homePath = Path.Combine(world.Folder, "config") } } }
            }));
            world.WriteLogin(First);
            await world.Store.InitializeAsync();
            await world._signals.InitializeAsync();
            await world.OpenAsync();
            world.SignIn(First);
            return world;
        }

        private void WriteLogin(string account) => File.WriteAllText(Path.Combine(Folder, "config", ".claude.json"),
            JsonSerializer.Serialize(new { firstStartTime = At(-120), oauthAccount = new { accountUuid = account, organizationUuid = Org } }));

        public void SignIn(string account)
        {
            WriteLogin(account);
            Write(Transcript, new { type = "session-owner", accountUuid = account, organizationUuid = Org });
        }

        private void Write(string path, object line) => Append(path, JsonSerializer.Serialize(line) + "\n");

        private void Append(string path, string text)
        {
            if (_held is null) File.AppendAllText(path, text);
            else _held.Add((path, () => File.AppendAllTextAsync(path, text)));
        }

        /// <summary>What the action would write, each with its file.</summary>
        public List<(string File, Func<Task> Write)> Lines(Action action)
        {
            var held = _held = [];
            action();
            _held = null;
            return held;
        }

        /// <summary>The quota as it is at this point of the script.</summary>
        public void Read(int second)
        {
            var used = Spent;
            _held!.Add(("the meter", () => ReadingAsync(second, used)));
        }

        /// <summary>Everything that was used, by model.</summary>
        public Dictionary<string, ClaudeSideTokens> Used { get; } = [];

        public void Use(string model, ClaudeSideTokens used, bool reported = true)
        {
            used = used with
            {
                Usd = ClaudeModelPricing.Estimate(model, used.Input, used.Output, used.Write5m, used.Write1h, used.CacheRead,
                    webSearchRequests: used.Searches) ?? 0m
            };
            Spent += used.Usd;
            Used[model] = Used.GetValueOrDefault(model) + used;
            if (reported) _since[model] = _since.GetValueOrDefault(model) + used;
        }

        public static long All(ClaudeSideTokens used) => used.Input + used.Output + used.Write5m + used.Write1h + used.CacheRead;
        public static ClaudeSideTokens Response(decimal usd) => new(2, (long)(usd * 50_000m) - 1_000, 0, 0, 100_000, 0);

        /// <summary>
        /// The last two days as the overview, the Claude page and the account cards have them, the dollars of the page for its week, what
        /// its five-hour windows have together, and whether all of them also agree on today. T3 has counted the turns too: only the main responses, as it does.
        /// </summary>
        public async Task<(OverviewPeriod Overview, ClaudeRollingUsage Page, decimal Usd, long Windows, long Cards, bool Today)> PagesAsync()
        {
            var at = At(1_200);
            var status = new ClaudeCodeCollectorStatus("watching", [], 1, at, at, 1, null);
            var zone = TimeZoneInfo.Local;
            var service = new T3CodeAnalyticsService([]);
            service.AttachClaudeLedger(Store, () => status);
            var turns = new OverviewT3([.. _ended.Select((turn, n) => new OverviewTurn("anthropic", "claudeAgent", Session, turn.Line, "turn-" + n,
                At(turn.At), null, turn.Tokens, true))], true);
            OverviewPeriod[] overview;
            try
            {
                var ledger = await service.ReadClaudePassAsync(at.AddDays(1), new RuntimeOperationMetrics(), default, turns);
                overview = new OverviewProjection().Build(new("bootstrap", zone), at, OverviewLedger.Missing, ledger, turns, new([], [])).Anthropic.Usage;
            }
            finally { service.CloseClaudePass(); }
            var page = await new ClaudeCodeAnalyticsService(Store, () => status, Folder).GetOverviewAsync(at, tz: zone.Id);
            var cards = await ClaudeSchemeBService.ProjectAsync(Store, status, null, at, default);
            long Day(string key) => page.Periods.Single(x => x.Key == key).Totals.TotalTokens;
            return (overview.Single(x => x.Period == "48h"), page.Rolling48HoursExact!, page.Periods.Single(x => x.Key == "7d").Totals.CostUsd,
                page.RecentBlocks.Sum(x => x.TotalTokens), cards.Accounts.Sum(x => x.Exact48h ?? 0) + (cards.Unassigned48h ?? 0) + (cards.OtherAssigned48h ?? 0),
                new[] { "today", "yesterday", "7d", "30d" }.All(key => overview.Single(x => x.Period == key).Exact == Day(key)));
        }

        /// <summary>A response of the conversation for about this much.</summary>
        public void Respond(int second, string id, decimal usd, string? tool = null, bool reported = true, string model = Opus)
        {
            var (used, line) = (Response(usd), Guid.NewGuid());
            Use(model, used, reported);
            _said = (line.ToString(), _said.Tokens + All(used));
            Write(Transcript, new
            {
                type = "assistant", uuid = line, sessionId = Session, timestamp = At(second), message = new
                {
                    id, model,
                    content = tool is null ? new object[] { new { type = "text", text = "answer" } }
                        : [new { type = "tool_use", id = "toolu_" + id, name = tool, input = new { query = "words" } }],
                    usage = new
                    {
                        input_tokens = used.Input, output_tokens = used.Output, cache_read_input_tokens = used.CacheRead,
                        cache_creation_input_tokens = 0, cache_creation = new { ephemeral_5m_input_tokens = 0, ephemeral_1h_input_tokens = 0 }
                    }
                }
            });
        }

        public void Send(int second, string source, string name, string model, string? plugin = null)
        {
            var (sent, prompt) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
            Write(Calls, new
            {
                parentUuid = (string?)null, agentId = "model-calls", type = "attachment", uuid = sent, sessionId = Session,
                timestamp = At(second), attachment = new { type = "model_call", source, plugin, sent = new { model, max_tokens = 1 } }
            });
            Write(Calls, new { parentUuid = sent, type = "user", uuid = prompt, sessionId = Session, timestamp = At(second) });
            _sent[name] = (prompt, source, model);
        }

        public void Came(int second, string name, bool answered = true, ClaudeSideTokens? side = null, bool written = false)
        {
            var (parent, source, model) = _sent[name];
            if (side is { } used) Use(model, used);
            Write(Calls, new
            {
                parentUuid = parent, agentId = "model-calls", type = "attachment", uuid = Guid.NewGuid(), sessionId = Session,
                timestamp = At(second), attachment = new
                {
                    type = "model_call", source, came = new
                    {
                        isAborted = false, isAnswered = answered, usage = !written ? null : new
                        {
                            input_tokens = side!.Value.Input, output_tokens = side.Value.Output, cache_read_input_tokens = side.Value.CacheRead,
                            cache_creation_input_tokens = side.Value.Write5m + side.Value.Write1h,
                            cache_creation = new { ephemeral_5m_input_tokens = side.Value.Write5m, ephemeral_1h_input_tokens = side.Value.Write1h },
                            server_tool_use = new { web_search_requests = side.Value.Searches }, speed = "standard"
                        }
                    }
                }
            });
        }

        public void Restart() => _total = 0m;

        public void Report(int second, int started, bool half = false, string answer = "done")
        {
            _total += _since.Values.Sum(x => x.Usd);
            Log(JsonSerializer.Serialize(new
            {
                type = "result", subtype = "success", session_id = Session, uuid = Guid.NewGuid(), written_at = At(second), result = answer,
                duration_ms = (second - started) * 1000, total_cost_usd = (double)_total,
                model_usage_since_last_result = _since.ToDictionary(x => x.Key, x => new
                {
                    inputTokens = x.Value.Input, outputTokens = x.Value.Output, cacheReadInputTokens = x.Value.CacheRead,
                    cacheCreationInputTokens = x.Value.Write5m + x.Value.Write1h, cacheCreationEphemeral5mInputTokens = x.Value.Write5m,
                    cacheCreationEphemeral1hInputTokens = x.Value.Write1h, webSearchRequests = x.Value.Searches, costUSD = (double)x.Value.Usd
                })
            }), second, half);
            _reports.Add((second, new(_since)));
            _ended.Add((second, _said.Line, _said.Tokens));
            _said = default;
            _since.Clear();
        }

        public void Log(string payload, int second, bool half = false)
        {
            LastLine = $"[{ClaudeCodeStore.Format(At(second))}] NTIVE: {{\"provider\":\"claudeAgent\",\"kind\":\"protocol\","
                + $"\"providerSessionId\":\"provider-session:provider-instance:one:thread:x:{Session}\","
                + $"\"event\":{{\"direction\":\"incoming\",\"stage\":\"decoded\",\"payload\":{payload}}}}}\n";
            _rest = half ? LastLine.Length / 2 : 0;
            Append(LogFile, LastLine[..^_rest]);
        }

        public void CompleteLine() => File.AppendAllText(LogFile, LastLine[^_rest..]);
        public void LoseLog() => File.WriteAllText(LogFile, "");
        public void Rotate() => File.Move(LogFile, LogFile + ".1");
        public void RepeatLog() => File.Copy(LogFile, Path.Combine(Logs, $"events.copy{++_line}.log"));

        public async Task ScanAsync(bool restart = false, bool again = false)
        {
            if (restart && _collector is not null)
            {
                await _collector.DisposeAsync();
                (_collector, _logs) = (null, null);
                await new ClaudeCodeStore(Store.DatabasePath).InitializeAsync();
            }
            _collector ??= new(Store, new ClaudeCodeCollectorOptions
            {
                Discover = () => new([new("t3:one", Path.Combine(Folder, "config"), Projects,
                    [new(ClaudeRootKinds.T3Instance, "one", true)])], [], [], Now)
            });
            _logs ??= new(_signals, new ClaudeQuotaSignalOptions { T3Homes = [Path.Combine(Folder, "t3")] });
            await _logs.RunOnceAsync();
            if (again) await _collector.RescanAllAsync();
            else await _collector.ScanAsync();
            var identities = new ClaudeQuotaIdentities();
            identities.Account(Second);
            await _signals.ResolveAsync(identities, [new("one", identities.Account(First)!, identities.Organization(Org)!,
                At(-120), "claude_json_snapshot")], [], [], DateTimeOffset.UtcNow, default);
        }

        public Task<ClaudeSideBook> BookAsync() => ClaudeSideBook.ReadAsync(Peer, null, At(0), At(3000), DateTimeOffset.UtcNow, default);

        /// <summary>Of each turn, or of two that only add up together. The turn before the first begins at the start.</summary>
        public async Task AddsUpAsync(params object[] turns)
        {
            var book = await BookAsync();
            foreach (var turn in turns)
            {
                var (from, to) = turn is (int a, int b) ? (a, b) : ((int)turn, (int)turn);
                var reported = new Dictionary<string, ClaudeSideTokens>();
                foreach (var (_, models) in _reports.Where(x => x.To >= from && x.To <= to))
                    foreach (var (model, used) in models) reported[model] = reported.GetValueOrDefault(model) + used;
                var after = _reports.Where(x => x.To < from).Select(x => x.To).DefaultIfEmpty(0).Max();
                // The turn that never ended is not in the one after it.
                if (from == 420) after = 400;
                var found = new Dictionary<string, ClaudeSideTokens>();
                await using (var command = Query("""
                    SELECT model, input_tokens, output_tokens, cache_write_5m_tokens, cache_write_1h_tokens, cache_read_tokens, cost_usd
                    FROM cc_messages WHERE observed_at > $from AND observed_at <= $to;
                    """, ("$from", Time(At(after))), ("$to", Time(At(to)))))
                await using (var row = await command.ExecuteReaderAsync())
                    while (await row.ReadAsync())
                        found[row.GetString(0)] = found.GetValueOrDefault(row.GetString(0)) + new ClaudeSideTokens(row.GetInt64(1),
                            row.GetInt64(2), row.GetInt64(3), row.GetInt64(4), row.GetInt64(5), 0, (decimal)row.GetDouble(6));
                foreach (var x in book.Usage.Where(x => x.At > At(after) && x.At <= At(to)))
                    found[x.Model] = found.GetValueOrDefault(x.Model) + x.Tokens;
                Require(reported.Keys.Order().SequenceEqual(found.Keys.Order())
                    && reported.All(x => (found[x.Key] with { Usd = 0m }) == (x.Value with { Usd = 0m })
                        && Math.Abs(found[x.Key].Usd - x.Value.Usd) < 0.000001m),
                    $"The turn until {turn} reported {Text(reported)} and the messages and side calls are {Text(found)}.");
            }

        }

        public static string Text(Dictionary<string, ClaudeSideTokens> models) =>
            string.Join(", ", models.Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.Key} {x.Value}")));

        public async Task ReadingAsync(int second, decimal used) => await RunAsync("""
            INSERT INTO cc_quota_readings (reading_key, observation_key, source, observed_at, account_hash, window_key, limit_scope,
                used_percent, value_scale, resets_at, is_active)
            VALUES ($key, $key, 'claude_config_cache', $at, $account, 'five_hour', 'five_hour', $used, 'percent', $reset, 1);
            """, ("$key", "r" + second), ("$at", Time(At(second))), ("$account", ClaudeQuotaSignalKeys.Hash(First)),
            ("$used", (double)used), ("$reset", Time(At(9000))));

        public async Task PlanAsync(string plan) => await RunAsync("""
            INSERT INTO cc_quota_observations (observation_key, source, observed_at, observed_at_raw, ingested_at, account_basis, account_hash,
                plan_type, content_hash)
            VALUES ('plan', 'claude_config_cache', $at, $at, $at, 'made up', $account, $plan, 'plan');
            """, ("$at", Time(At(0))), ("$account", ClaudeQuotaSignalKeys.Hash(First)), ("$plan", plan));

        /// <summary>What one round is worth, with the offers of the moment. Nothing that was worked out earlier is asked.</summary>
        public async Task<decimal?> RoundAsync() => (await OverviewHeroEstimates.CalibrateClaudePoolUsdAsync(Database,
            ClaudeQuotaSignalKeys.Hash(First)!, "five_hour", 50, default)).InForce(At(3000)).StandardRoundUsd;

        /// <summary>The same as the page gets it, a quarter of an hour after it asked before.</summary>
        public async Task<decimal?> RoundLaterAsync()
        {
            async Task<decimal?> PageAsync() => (await OverviewHeroEstimates.CalibrateClaudePoolUsdKeptAsync(Database,
                ClaudeQuotaSignalKeys.Hash(First)!, "one", "five_hour", 50, default, At(3000))).InForce(At(3000)).StandardRoundUsd;
            await PageAsync();
            OverviewHeroEstimates.AgeKeptClaudeFigures(TimeSpan.FromMinutes(16));
            await OverviewHeroEstimates.RenewKeptClaudeFiguresAsync(null, default);
            return await PageAsync();
        }

        /// <summary>The side calls without what differs between two ledgers: their keys and when they were read.</summary>
        public async Task<string> BookTextAsync()
        {
            var book = await BookAsync();
            return string.Join("\n", book.Usage.Select(x => FormattableString.Invariant(
                    $"{(x.From - Now).TotalSeconds}-{(x.At - Now).TotalSeconds} {x.Source} {x.Model} {x.Account} {x.CallKey is not null} {x.Tokens}")).Order(StringComparer.Ordinal))
                + $"\nsettled {book.Settled.Count}, open {book.Open.Count}";
        }

        /// <summary>How the database goes about it.</summary>
        public async Task<List<string>> StepsAsync(string sql)
        {
            await using var command = Query("EXPLAIN QUERY PLAN " + sql, ("$from", Time(At(0))), ("$until", Time(At(0))), ("$known", Time(At(0))));
            await using var row = await command.ExecuteReaderAsync();
            var steps = new List<string>();
            while (await row.ReadAsync()) steps.Add(row.GetString(3));
            return steps;
        }

        public async Task<long> CountAsync(string sql) => Convert.ToInt64(await ScalarAsync(sql));
        public async Task<string?> TextAsync(string sql) => await ScalarAsync(sql) as string;

        public override async ValueTask DisposeAsync()
        {
            if (_collector is not null) await _collector.DisposeAsync();
            // The cards and the page keep connections of their own.
            SqliteConnection.ClearAllPools();
            await base.DisposeAsync();
        }
    }
}
