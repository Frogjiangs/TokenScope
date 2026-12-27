using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;

// Seeded synthetic meters, never recorded ones. The equivalence specs and the
// comparison of two builds share the same ties, reset jitter, falls and clocks.
internal static class QuotaRandomSeries
{
    private static readonly DateTimeOffset Start = new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] Models =
        ["gpt-6.2-sol", "gpt-6.2-sol", "gpt-6.2-astra", "gpt-6.1-sol", "gpt-5.3-codex"];
    private static readonly string[] Tiers = ["standard", "standard", "standard", "fast", "ultrafast"];
    private static readonly int[] Steps = [0, 0, 1, 20, 61, 300, 900, 1800];
    // Both sides of the 180 second reset tolerance.
    private static readonly int[] Jitter = [0, 0, 0, 0, 1, 2, 179, 180, 181, 361];
    private static readonly (string Limit, string Window, int Minutes)[] Slots =
        [("codex", "primary", 10080), ("codex", "secondary", 300), ("spark", "primary", 10080)];

    // clocks: 1 gives responses a settlement time, 2 gives readings a bracket, 3 both.
    public static ForecastInput Next(int seed, int size, int clocks)
    {
        var random = new Random(seed);
        bool Rare(int n) => random.Next(n) == 0;
        T Pick<T>(T[] values) => values[random.Next(values.Length)];
        // The same instant under another offset is equal, but not identical.
        var travels = Rare(2);
        DateTimeOffset Zone(DateTimeOffset t) => travels && Rare(12) ? t.ToOffset(TimeSpan.FromHours(2)) : t;

        var settled = (clocks & 1) != 0;
        var bracketed = (clocks & 2) != 0;
        var owner = Rare(4) ? null : "abcdef0123";
        var shared = Rare(5);
        // Without use elsewhere the meter fits its price card and yields estimates.
        var alone = Rare(2);
        List<ForecastReading> readings = [];
        List<ForecastCall> calls = [];
        List<DateTimeOffset> gaps = [];
        foreach (var (limit, window, minutes) in Slots)
        {
            if (limit != "codex" && !Rare(3)) continue;
            var at = Start.AddMinutes(random.Next(600));
            var reset = at.AddMinutes(minutes);
            var plan = Rare(8) ? "plus" : "pro";
            var scale = random.Next(20, 90);
            double units = Rare(3) ? random.Next(60) * scale : 0;
            for (var i = 0; i < size; i++)
            {
                at = at.AddSeconds(Pick(Steps));
                if (at >= reset || Rare(70))
                {
                    reset = at.AddMinutes(minutes);
                    units = 0;
                    if (Rare(6)) plan = plan == "pro" ? "plus" : "pro";
                }
                var account = shared && Rare(4) ? "0123abcdef" : owner;
                var target = reset.AddSeconds(Pick(Jitter));
                if (!Rare(4))
                {
                    var input = random.Next(1, 40) * 25_000L;
                    var cached = input / random.Next(1, 5);
                    var output = random.Next(8) * 2_000L;
                    var call = new ForecastCall(Zone(at), Rare(12) ? "unlisted" : Pick(Models),
                        Rare(12) ? "unknown" : Pick(Tiers), input, cached, output, output / 2, input + output,
                        CacheWrite: Rare(6) ? 1_000 : 0, Account: account,
                        PairedReset: Rare(25) ? null : Zone(target), Limit: limit,
                        ChargeEarliest: settled && Rare(8) ? at.AddSeconds(-10) : null,
                        ChargeLatest: settled && !Rare(20) ? at.AddSeconds(Rare(10) ? 45 : 0) : null,
                        AvailableAt: Rare(30) ? at.AddMinutes(3) : null);
                    calls.Add(call);
                    units += PricedCall.Price(call, plan).Included ?? 0;
                }
                else if (!alone && Rare(6)) units += random.Next(2, 9) * scale;
                if (Rare(40)) units = Math.Max(0, units - random.Next(2, 30) * scale);

                var used = Math.Min(100, Math.Floor(units / scale));
                if (used < 100 && Rare(25)) used += .5;
                var reading = new ForecastReading(Zone(at), Zone(at.AddSeconds(Rare(6) ? 5 : 0)), Zone(target), used,
                    "codex_rollout", account, Rare(15) ? "unknown" : plan, limit, minutes, window,
                    Break: Rare(90), Session: Rare(9) ? null : Rare(9) ? "b" : "a",
                    HasNativeAccountId: account is not null, AvailableAt: Rare(30) ? at.AddMinutes(2) : null);
                if (bracketed)
                    reading = random.Next(20) switch
                    {
                        0 => reading with { Earliest = at.AddSeconds(-30), Latest = at },
                        1 => reading with { EffectiveAt = at.AddSeconds(-5) },
                        2 => reading with { Earliest = at, Latest = at.AddSeconds(-1) },
                        3 => reading with { Latest = at.AddHours(-3) },
                        _ => reading with { Earliest = at, Latest = at }
                    };
                readings.Add(reading);
                // One row twice, or an equal copy. Neither may be merged or moved.
                if (Rare(8)) readings.Add(Rare(2) ? reading : reading with { });
                if (Rare(5))
                {
                    var poll = new ForecastReading(at.AddSeconds(20), at.AddSeconds(20), Zone(target), used,
                        "codex_app_server", owner, plan, limit, minutes, window,
                        HasNativeAccountId: owner is not null && Rare(2));
                    readings.Add(poll);
                    // A legacy rollout without any identity that contradicts the poll.
                    if (Rare(12))
                        readings.Add(poll with
                        {
                            Source = "codex_rollout", Account = null, HasNativeAccountId = false, Used = Math.Max(0, used - 4)
                        });
                }
                if (Rare(80)) gaps.Add(at);
            }
        }
        // The reader delivers time order. A replay or a merged ledger may not.
        var rows = Rare(2) ? readings.OrderBy(r => r.At.UtcTicks).ToList() : readings;
        var ledger = Rare(3) ? calls : calls.OrderBy(c => c.At.UtcTicks).ToList();
        var missing = Rare(4) ? new[] { readings[^1] with { Reset = default } } : null;
        return new(rows, ledger, gaps, [], null, missing);
    }
}
