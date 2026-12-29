using Microsoft.Data.Sqlite;
using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.ClaudeCode;

// What this computer used after the last official reading is taken off what that reading left. One call of Opus is $10 or
// half a million Tokens; a whole round is $1000 or 50 million Tokens, so a call is one point.
internal static class SinceReadingSpecs
{
    private const string Account = "aaaaaaaaaa", Opus = "claude-opus-5-6", Fable = "claude-fable-5-2";
    private static readonly DateTimeOffset Read = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task WithLedgerAsync(Func<Func<DateTimeOffset, string, string?, Task>, Func<HeroAnthropicAccount, DateTimeOffset, OfficialOffer[]?, Task<HeroSince?>>, Task> run, bool keeps = false, DateTimeOffset? latest = null)
    {
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync();
        async Task RunAsync(string sql, params (string Name, object Value)[] values)
        {
            await using var c = db.CreateCommand();
            c.CommandText = sql;
            foreach (var (name, value) in values) c.Parameters.AddWithValue(name, value);
            await c.ExecuteNonQueryAsync();
        }
        await RunAsync("""
            CREATE TABLE cc_messages(message_key TEXT PRIMARY KEY, observed_at TEXT, model TEXT, input_tokens INTEGER,
                output_tokens INTEGER, cache_write_5m_tokens INTEGER, cache_write_1h_tokens INTEGER, cache_read_tokens INTEGER, speed TEXT);
            CREATE TABLE cc_message_attribution(message_key TEXT PRIMARY KEY, account TEXT);
            """);
        var n = 0;
        await run(async (at, model, owner) =>
        {
            var key = "c" + n++;
            await RunAsync("INSERT INTO cc_messages VALUES($key,$at,$model,0,$output,0,0,0,NULL);", ("$key", key),
                ("$at", ClaudeCodeStore.Format(at)), ("$model", model), ("$output", model == Fable ? 250_000L : 500_000L));
            // Whose a call is can be unknown for a while.
            if (owner is not null) await RunAsync("INSERT INTO cc_message_attribution VALUES($key,$owner);", ("$key", key), ("$owner", owner));
        }, async (row, at, offers) =>
        {
            if (!keeps) OverviewHeroEstimates.ForgetKeptClaudeFigures();
            return (await OverviewHeroEstimates.WithClaudeUseSinceAsync(db, Account, row, latest ?? row.ObservedAt!.Value, row.RemainingPercent!.Value, offers, at, default)).Since;
        });
        OverviewHeroEstimates.ForgetKeptClaudeFigures();
    }

    private static HeroAnthropicAccount Row(double left, decimal? round = 1000m, decimal? fable = 500m) => new("personal", "weekly_all", "", left, Read,
        Read.AddDays(3), round * (decimal)left / 100m, round,
        [new(Opus, "", "", left, null, null, 50_000_000, 20m, null, round), new(Fable, "", "", left, null, null, 12_500_000, 40m, null, fable)]);

    public static Task ClaudeAsync() => WithLedgerAsync(async (use, since) =>
    {
        var at = Read.AddHours(2);
        await use(Read, Opus, Account + "001122");              // the reading has it already
        Check(await since(Row(40), at, null) is null, "Nothing was used after the reading, and something was taken off.");
        await use(Read.AddMinutes(20), Opus, null);
        await use(Read.AddMinutes(21), Opus, "bbbbbbbbbb001122");
        Check(await since(Row(40), at, null) is null, "Use of nobody or of another account was taken off this one.");

        for (var i = 0; i < 10; i++) await use(Read.AddMinutes(30 + i), Opus, Account + "001122");
        var ten = await since(Row(40), at, null);
        // 40 % less ten calls of one point each.
        Check(ten is { Tokens: 5_000_000, ReadAt: var from, UsedUp: false, ApiRefLeftUsd: 300m } && ten.Models![Opus] == new HeroLeft(15_000_000, 300m)
            && ten.Models[Fable] == new HeroLeft(3_750_000, 150m) && from == Read, $"Ten points of forty are left as {ten}.");
        // A call of Fable costs the same money and takes twice as much from the limit.
        await use(Read.AddMinutes(50), Fable, Account + "001122");
        Check(await since(Row(40), at, null) is { Tokens: 5_250_000, ApiRefLeftUsd: 280m }, "A call was not taken off by the worth of its own model.");
        Check(await since(Row(40), Read.AddMinutes(35), null) is { Tokens: 3_000_000 }, "Use from after the moment asked for was counted.");

        var none = await since(Row(8), at, null);
        Check(none is { UsedUp: true, ApiRefLeftUsd: 0m } && none.Models!.Values.All(m => m is { LeftTokens: 0, ApiRefLeftUsd: 0m }), $"Less than nothing is left: {none}.");
        Check(await since(Row(40, fable: null), at, null) is null && await since(Row(40, null, null), at, null) is null,
            "Something was taken off without knowing what it is worth.");
        await use(Read.AddMinutes(55), "claude-unheard-of", Account + "001122");
        Check(await since(Row(40), at, null) is null, "A call without a price was left out in silence.");
    });

    // After a start the round that was saved goes on, and the reading that it was saved with may not be the last one. The
    // same percentage read again knows of the use between the two.
    public static Task ClaudeSavedAsync() => WithLedgerAsync(async (use, since) =>
    {
        for (var i = 0; i < 3; i++) await use(Read.AddMinutes(5 + i), Opus, Account + "001122");
        Check(await since(Row(40) with { Saved = true }, Read.AddMinutes(40), null) is null, "What the last reading knows of was taken off it.");
        await use(Read.AddMinutes(30), Opus, Account + "001122");
        Check(await since(Row(40) with { Saved = true }, Read.AddMinutes(40), null) is { Tokens: 500_000, ApiRefLeftUsd: 390m } one && one.ReadAt == Read.AddMinutes(20),
            "One call after the last reading is one point of its forty.");
    }, latest: Read.AddMinutes(20));

    // A limit is worth twice as much while the offer runs. The figures of the row are those of the moment that is asked for.
    public static Task ClaudeOfferAsync() => WithLedgerAsync(async (use, since) =>
    {
        OfficialOffer Offer(DateTimeOffset from, DateTimeOffset until) => new("claude", from, until, [10080], 2m, [], "made up");
        for (var i = 0; i < 10; i++) await use(Read.AddMinutes(30 + i), Opus, Account + "001122");
        var at = Read.AddHours(2);
        Check(await since(Row(40, 2000m, 1000m), at, [Offer(Read.AddDays(-1), Read.AddDays(1))]) is { ApiRefLeftUsd: 700m },
            "During the offer ten calls are five points of forty.");
        Check(await since(Row(40), at, [Offer(Read.AddDays(-1), Read.AddHours(1))]) is { ApiRefLeftUsd: 350m },
            "What was used before the end of the offer took half as much, although the round is the usual one again.");
        Check(await since(Row(40, 2000m, 1000m), at, [Offer(Read.AddHours(1), Read.AddDays(1))]) is { ApiRefLeftUsd: 600m },
            "What was used before the beginning took its usual part.");
    });

    // Hours without a reading are not gone through with every glance, and yet no call is lost or counted twice.
    public static Task LongAgoAsync() => WithLedgerAsync(async (use, since) =>
    {
        for (var i = 0; i < 10; i++) await use(Read.AddMinutes(30 * i + 10), Opus, Account + "001122");
        async Task<long?> TokensAsync(double hours) => (await since(Row(90), Read.AddHours(hours), null))?.Tokens / 500_000;
        Check(await TokensAsync(5) == 10, "The first look did not count every call.");
        await use(Read.AddHours(5).AddMinutes(1), Opus, Account + "001122");
        Check(await TokensAsync(5.05) == 11, "A new call has to count at once.");
        await use(Read.AddMinutes(15), Opus, Account + "001122");
        Check(await TokensAsync(5.06) == 11, "Everything was read again.");
        OverviewHeroEstimates.AgeKeptClaudeFigures(TimeSpan.FromMinutes(6));
        Check(await TokensAsync(5.07) == 12, "A call that was stored late never counted.");
        Check(await TokensAsync(2) == 5, "An earlier moment was answered with what came after it.");
        // Another reading begins anew.
        Check(await since(Row(90) with { ObservedAt = Read.AddHours(5) }, Read.AddHours(6.5), null) is { Tokens: 500_000 }, "The use before a new reading was taken off it.");
    }, keeps: true);

    public static Task GoogleAsync()
    {
        var reset = Read.AddHours(4);
        AgCalibrationSample[] week = [new(Read.AddHours(-2), 10, reset), new(Read, 60, reset)];
        AgTurnSample Turn(double minutes, string model = "gemini-4-neon", decimal tokens = 5_000_000m) => new(Read.AddMinutes(minutes), model, tokens, tokens, 0m, 0m);
        // Fifty points took 50 million Tokens: a round is 100 million.
        AgTurnSample[] before = [.. Enumerable.Range(0, 10).Select(i => Turn(-10 * i))];
        AgWindowEstimate Week(DateTimeOffset at, params AgTurnSample[] later) =>
            OverviewHeroEstimates.CalibrateAntigravityWindows([], null, week, 40, [.. before, .. later], at, weeklyReadAt: Read).Weekly;
        var quiet = Week(Read.AddHours(1));
        Check(quiet is { RoundTokens: 100_000_000, LeftTokens: 40_000_000, Since: null }, $"Nothing was used since: {quiet}.");
        var used = Week(Read.AddHours(1), Turn(20), Turn(40), Turn(41, "claude-opus-5-5"), Turn(90));
        Check(used is { LeftTokens: 40_000_000, RemainingPercent: 40, Since: { Tokens: 10_000_000, LeftTokens: 30_000_000, UsedUp: false } later } && later.ReadAt == Read,
            $"Two calls of five points: {used}.");
        Check(Week(Read.AddHours(1), [.. Enumerable.Range(1, 9).Select(i => Turn(i))]).Since is { UsedUp: true, LeftTokens: 0, ApiRefLeftUsd: 0m },
            "Less than nothing is left.");
        Check(OverviewHeroEstimates.CalibrateAntigravityWindows([], null, week, 40, [], Read.AddHours(1), weeklyReadAt: Read).Weekly.Since is null,
            "Use that belongs to no single installation was taken off one.");

        // An offer that the meter shows: a point takes 2 million Tokens before it and 4 million during it.
        DateTimeOffset from = Read.AddDays(-3), until = Read.AddDays(3);
        var readings = new List<AgCalibrationSample>();
        var turns = new List<AgTurnSample>();
        foreach (var (begin, step) in new[] { (from.AddDays(-5), 2_000_000m), (Read.AddMinutes(-200), 4_000_000m) })
            for (var i = 0; i <= 20; i++)
            {
                readings.Add(new(begin.AddMinutes(10 * i), i, begin.AddDays(7)));
                if (i > 0) turns.Add(new(begin.AddMinutes(10 * i - 1), "gemini-4-neon", step, step, 0m, 0m));
            }
        turns.AddRange([Turn(20, tokens: 12_000_000m), Turn(40, tokens: 12_000_000m)]);
        var table = OfficialOffers.Table;
        try
        {
            AgWindowEstimate Then(DateTimeOffset end, DateTimeOffset at)
            {
                OfficialOffers.Table = [new("google", from, end, [10080], 2m, [], "made up")];
                return OverviewHeroEstimates.CalibrateAntigravityWindows([], null, readings, 80, turns, at, weeklyReadAt: Read).Weekly;
            }
            var during = Then(until, Read.AddHours(1));
            // Eighty points less three and three.
            Check(during is { RoundTokens: 400_000_000, Since: { Tokens: 24_000_000, LeftTokens: 296_000_000 } }, $"During the offer: {during}.");
            // It ended between the two calls: the first took three points, the second six.
            var across = Then(Read.AddMinutes(30), Read.AddHours(1));
            Check(across is { RoundTokens: 200_000_000, Since: { Tokens: 24_000_000, LeftTokens: 142_000_000 } }, $"Across the end of the offer: {across}.");
        }
        finally { OfficialOffers.Table = table; }
        return Task.CompletedTask;
    }
}
