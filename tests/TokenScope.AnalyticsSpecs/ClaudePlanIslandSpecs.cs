using TokenScope.Core.ClaudeCode;
using TokenScope.Core.ClaudeCode.Forecast;

/// <summary>
/// A login file that is read half-written names another plan for a while, in the middle of a round. What was used in that
/// time is in the official percentage. The forecast may leave it open, but it must not count the points and lose the
/// usage: a point then seemed to be worth up to a third less until the round was over. Here a point is always worth the
/// same, so the answer is known. All data are made up.
/// </summary>
internal static class ClaudePlanIslandSpecs
{
    private static readonly DateTimeOffset Start = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
    private const double Truth = 1.5;

    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    /// <summary>Four hours of a round with a call every minute and a reading every three.</summary>
    /// <param name="half">When the default directory was read half-written, in minutes.</param>
    /// <param name="whole">When the rest of it was read.</param>
    /// <param name="fetch">When the directory of T3 confirmed the right plan in between, if it did.</param>
    /// <param name="quiet">For how long nothing was used after the first of them.</param>
    internal static ClaudeForecastInput Input(double? half = null, double whole = 0, double? fetch = null, double quiet = 0)
    {
        const double end = 240;
        DateTimeOffset At(double minutes) => new(Start.AddMinutes(minutes).UtcTicks / 10_000 * 10_000, TimeSpan.Zero);
        ClaudePlanFact Plan(string key, string plan, string channel, double at, double seen) =>
            new(key, "i", "a", "o", plan, plan + "1", At(at), At(seen), SourceChannel: channel, IngestedAt: At(seen));
        List<ClaudePlanFact> plans = [Plan("p0", "A", "t3:x", -1500, -1499.5)];
        if (half is { } from)
        {
            plans.Add(Plan("p1", "B", "home", from, from + 0.3));
            plans.Add(Plan("p2", "A", "home", from, whole));
            if (fetch is { } at) plans.Add(Plan("p3", "A", "t3:x", at, at + 0.2));
        }
        List<ClaudeUsageFact> calls = [];
        List<ClaudeDecisionFact> decisions = [];
        List<ClaudeReadingFact> readings = [];
        var used = 0d;
        for (var n = 0; n < 539; n++)
        {
            var minute = n - 300;
            if (half is { } since && minute + 0.25 >= since && minute + 0.25 < since + quiet) continue;
            var at = At(minute + 0.25);
            calls.Add(new($"c{n}", at, at.AddSeconds(1), "claude-opus-5-5", "standard", new(100_000, 0, 0, 0, 0))
                { Instance = "i", AccountKey = "a", OrgKey = "o", OwnerKey = "w", OwnerRecordedAt = At(-400), ProofVisibleAt = At(-400) });
            decisions.Add(new($"c{n}", 1, "a", "session-owner", "3", at.AddSeconds(1), at.AddSeconds(1)));
            if (minute < 0) continue;
            used += 0.5;
            if (n % 3 != 0) continue;
            var seen = At(minute + 0.5);
            readings.Add(new($"r{n}", $"f{n}", "S2", "i", seen, seen.AddSeconds(1), ClaudeQuotaScopes.FiveHour, At(300), Math.Round(used / Truth, 1))
                { AccountKey = "a", OrgKey = "o", Plan = "A", IsActive = true, Step = 0.1, Rounding = "precise", ProofVisibleAt = seen.AddSeconds(1), LimitIndex = 0 });
        }
        return new(At(end), At(end))
        {
            Live = true, Calls = calls, Decisions = decisions, Readings = readings, Profiles = plans,
            Bridges = [new("personal", "i", "a", "o", "native")], Links = [new("l", "i", "a", "o", "open", At(-3000), At(-3000), "r")],
            Prices = [new("v", "claude-opus-5-5", "standard", At(-90_000), At(-90_000), 5, 25, 6.25m, 10, 0.5m)]
        };
    }

    internal static ClaudePoolSlice? Pool(ClaudeForecastInput input) =>
        new ClaudeForecastEngine().Evaluate(input).Pools.LastOrDefault(p => p.Id.LimitKind == ClaudeQuotaScopes.FiveHour);

    internal static Task RunAsync()
    {
        static string? Wrong(double? half, double whole, double? fetch, double quiet)
        {
            var pool = Pool(Input(half, whole, fetch, quiet));
            var off = pool?.ReportRuler is { } ruler ? ruler.Value / Truth - 1 : double.NaN;
            return Math.Abs(off) <= 0.01 ? null : $"half {half}, whole {whole}, fetched {fetch}, quiet {quiet}: "
                + (pool is null ? "no answer" : FormattableString.Invariant($"{off * 100:+0.0;-0.0}% with {pool.Gaps.Length} gaps marked"));
        }

        Check(Wrong(null, 0, null, 0) is null, "Without any change: " + Wrong(null, 0, null, 0));
        // The three the reviewer measured: 0.5%, 1.7% and 25% too little, and nothing said that something was missing.
        List<string?> wrong = [Wrong(90, 92, 90.5, 0.6), Wrong(90, 95, 90.5, 0.6), Wrong(90, 150, 90.5, 0.6)];
        var island = Pool(Input(90, 150, 90.5, 0.6))!;
        if (island.Gaps.Length < 50 || island.Gaps.Any(g => g.Kind != "unverified_epoch"))
            wrong.Add($"An hour under another name is marked by {island.Gaps.Length} gaps.");
        // Any times: early or late in the round, for minutes or hours, with or without a confirmation in between.
        foreach (var half in new[] { 20d, 90, 160 })
        foreach (var length in new[] { 1d, 7, 30, 70 })
        foreach (var fetch in new double?[] { null, 0.5, length / 2, length + 3 })
        foreach (var quiet in new[] { 0d, 0.6, 5 })
            wrong.Add(Wrong(half, half + length, half + fetch, quiet));
        wrong.RemoveAll(w => w is null);
        Check(wrong.Count == 0, $"{wrong.Count} answers are wrong:\n" + string.Join("\n", wrong.Take(12)));
        return Task.CompletedTask;
    }
}
