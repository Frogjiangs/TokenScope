using System.Text.Json;
using System.Text.Json.Serialization;
using TokenScope.Core.Accounting;
using TokenScope.Core.Analytics;
using TokenScope.Core.Domain;

// Each quota step here replaced a LINQ expression, a repeated quote or an index
// that never had a result. The replaced form stays as the reference: the same
// rows, order, offsets and prices, or the spec fails.
internal static class QuotaRowsSpecs
{
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(180);
    private static readonly JsonSerializerOptions Exact = new()
    {
        IncludeFields = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    // DateTimeOffset equality ignores the offset. JSON keeps it.
    private static string Json<T>(T value) => JsonSerializer.Serialize(value, Exact);

    private static bool Same(IEnumerable<ForecastReading> left, IEnumerable<ForecastReading> right) =>
        left.SequenceEqual<ForecastReading>(right, ReferenceEqualityComparer.Instance);

    public static Task Order()
    {
        for (var seed = 0; seed < 24; seed++)
        {
            // Add the values that only an exact comparison keeps in place.
            var rows = QuotaRandomSeries.Next(seed, 80, seed % 4).Readings.Select((r, i) => (i % 17) switch
            {
                3 => r with { Used = double.NaN },
                5 => r with { Used = -0d },
                7 => r with { Used = 0 },
                _ => r
            }).ToArray();
            SameGroups(rows, r => ValueTuple.Create(r.Limit));
            SameGroups(rows, r => (r.Limit, r.Window));
            SameGroups(rows, r => (r.Plan, r.Minutes));
            SameGroups(rows, r => (r.Minutes, r.Reset));
            SameGroups(rows, r => r.Reset);
            foreach (var until in new[] { DateTimeOffset.MinValue, rows[rows.Length / 2].At, DateTimeOffset.MaxValue })
                Check(Same(QuotaRows.Keep(rows, r => r.At <= until), rows.Where(r => r.At <= until)),
                    "Filtering lost, moved or copied a row.");
            for (var n = 0; n < 10; n++) SameTimes(rows[..n]);
            SameTimes(rows);
            SameTimes(Enumerable.Reverse(rows).ToArray());
            // Thousands of years with ties: beyond one integer key.
            SameTimes(rows.Select((r, i) => r with { At = DateTimeOffset.MinValue.AddDays(i % 50 * 60_000) }).ToArray());
        }
        // The widest span three packed keys can hold, then one tick more.
        foreach (var extra in new[] { 0L, 1L })
        {
            ForecastReading Row(long ticks, double used)
            {
                var at = new DateTimeOffset(ticks, TimeSpan.Zero);
                return new(at, at, at, used, "codex_rollout");
            }
            var last = (long.MaxValue >> 2) + extra;
            SameTimes([Row(last, 2), Row(0, 9), Row(last, 1)]);
        }
        Check(QuotaRows.Partition(Array.Empty<ForecastReading>(), r => r.Reset).Count == 0, "No rows formed a group.");
        return Task.CompletedTask;
    }

    private static void SameGroups<TKey>(ForecastReading[] rows, Func<ForecastReading, TKey> key)
        where TKey : struct, IEquatable<TKey>
    {
        var expected = rows.GroupBy(key).ToArray();
        var actual = QuotaRows.Partition(rows, key);
        Check(actual.Count == expected.Length, "A group appeared or disappeared.");
        for (var i = 0; i < expected.Length; i++)
            Check(Json(actual[i].Key) == Json(expected[i].Key) && Same(actual[i].Rows, expected[i]),
                "A group changed its place, its first key or the order of its rows.");
    }

    private static void SameTimes(ForecastReading[] rows)
    {
        var before = rows.ToArray();
        var expected = rows.OrderBy(r => r.At.UtcTicks).ThenBy(r => r.Used).ThenBy(QuotaEvidenceClock.Seen).ToArray();
        Check(Same(QuotaRows.ByTime(rows), expected), "Readings left the order of time, value, arrival and input.");
        Check(Same(rows, before), "Sorting moved the caller's rows.");
    }

    public static Task Windows()
    {
        int filled = 0, merged = 0, falls = 0;
        for (var seed = 0; seed < 40; seed++)
            foreach (var series in QuotaRandomSeries.Next(seed, 120, seed % 4).Readings.GroupBy(r => (r.Limit, r.Window)))
            {
                var rows = series.ToArray();
                List<string> issues = [], before = [];
                var plans = QuotaForecastV2Service.ResolveSparsePlans(rows, Tolerance, issues).ToArray();
                Check(Json(plans) == Json(PlansBefore(rows, Tolerance, before).ToArray()) && issues.SequenceEqual(before),
                    "A missing plan was filled from other evidence, or reported differently.");
                filled += issues.Count;
                foreach (var group in plans.GroupBy(r => (r.Plan, r.Minutes)))
                    SameWindows(group.ToArray(), ref merged, ref falls);
                Check(Same(rows, series), "The calculation changed its source rows.");
            }
        Check(filled > 0 && merged > 0 && falls > 0, "The random series no longer reach plans, reset jitter or falls.");
        return Task.CompletedTask;
    }

    // The clusters, the modal reset and the row order as plain expressions. Where
    // a cluster is cut depends on nothing else, so its pieces joined again must be it.
    private static void SameWindows(ForecastReading[] rows, ref int merged, ref int falls)
    {
        var windows = QuotaRuler.Split(rows, Tolerance);
        var resets = rows.Select(QuotaEvidenceClock.Normalize).GroupBy(r => r.Reset).OrderBy(g => g.Key.UtcTicks).ToArray();
        var found = 0;
        for (int i = 0, end; i < resets.Length; i = end)
        {
            end = i + 1;
            while (end < resets.Length && resets[end].Key - resets[i].Key <= Tolerance) end++;
            var cluster = resets[i..end];
            var reset = cluster.MaxBy(g => g.Count())!.Key;
            var expected = cluster.SelectMany(g => g).OrderBy(r => r.At.UtcTicks).ThenBy(r => r.Used)
                .ThenBy(QuotaEvidenceClock.Seen).ToArray();
            var pieces = windows.Where(w => w.Reset.EqualsExact(reset)).ToArray();
            Check(Json(pieces.SelectMany(w => w.Readings).ToArray()) == Json(expected),
                "A reset cluster changed its reset, its rows or their order.");
            found += pieces.Length;
            if (cluster.Length > 1) merged++;
            falls += pieces.Count(w => w.Rebased);
        }
        Check(found == windows.Count, "A window belongs to no reset cluster.");
    }

    // ResolveSparsePlans as released in 6.7.0-beta.62, unchanged.
    private static IEnumerable<ForecastReading> PlansBefore(
        IEnumerable<ForecastReading> series, TimeSpan tolerance, List<string> issues)
    {
        // Missing metadata is not a plan transition. This series already
        // has a single account, limit and slot. Require exactly one plan
        // within the original, non-transitive reset cluster.
        if (!series.Any(r => r.Plan == "unknown")) return series;
        var readings = series.GroupBy(r => (r.Minutes, r.Reset)).OrderBy(g => g.Key.Minutes)
            .ThenBy(g => g.Key.Reset.UtcTicks).SelectMany(g => g).ToArray();
        var resolved = 0;
        for (int start = 0, end; start < readings.Length; start = end)
        {
            end = start + 1;
            while (end < readings.Length && readings[end].Minutes == readings[start].Minutes &&
                   readings[end].Reset - readings[start].Reset <= tolerance) end++;
            var witnesses = readings[start..end].Where(r => r.Plan != "unknown").ToArray();
            if (witnesses.Length == 0 || witnesses.Any(r => r.Plan != witnesses[0].Plan)) continue;
            var firstKnown = witnesses.Min(r => QuotaEvidenceClock.Seen(r));
            for (var i = start; i < end; i++)
            {
                if (readings[i].Plan != "unknown") continue;
                var at = QuotaEvidenceClock.Seen(readings[i]);
                readings[i] = readings[i] with
                {
                    Plan = witnesses[0].Plan, AvailableAt = at > firstKnown ? at : firstKnown
                };
                resolved++;
            }
        }
        if (resolved > 0) issues.Add($"历史上有 {resolved} 条读数没写套餐，已按同一轮里唯一出现的套餐补上，把握较低。");
        return readings;
    }

    public static Task Cards()
    {
        static ForecastCall Call(DateTimeOffset at, string model, string tier) =>
            new(at, model, tier, 800_000, 300_000, 40_000, 10_000, 840_000, CacheWrite: 1_000);
        DateTimeOffset[] cutovers = [new(2026, 9, 9, 0, 0, 0, TimeSpan.Zero), new(2026, 11, 22, 0, 0, 0, TimeSpan.Zero),
            new(2027, 3, 1, 8, 0, 0, TimeSpan.Zero)];
        var end = new DateTimeOffset(2027, 3, 3, 0, 0, 0, TimeSpan.Zero);
        var models = CodexRateLedger.StandardModels(end, "pro").Concat(CodexRateLedger.October.Keys)
            .Concat(CodexRateLedger.August.Keys).Append("unlisted").Distinct().ToArray();
        string[] tiers = ["standard", "fast", "ultrafast", "unknown"], plans = ["pro", "business"];

        // Every hour of the dated cards. This also stops a later ledger edit with
        // two cut-overs in one day, which equal first and last ticks would hide.
        foreach (var model in models)
        {
            var cards = new DailyCards();
            for (var at = new DateTimeOffset(2026, 8, 7, 0, 30, 0, TimeSpan.Zero); at < end; at = at.AddHours(1))
                foreach (var tier in tiers)
                {
                    var call = Call(at, model, tier);
                    foreach (var plan in plans)
                        if (cards.Quote(call, plan) != CodexRateLedger.Quote(model, at, plan, tier))
                            throw new InvalidOperationException($"{model} {tier} {plan} {at:O} got another card.");
                }
        }

        // One tick around each cut-over, with more pairs than a day keeps and a
        // local date that differs from the UTC date.
        var mixed = new DailyCards();
        foreach (var cutover in cutovers)
            foreach (var ticks in new[] { -TimeSpan.TicksPerDay, -1, 0, 1, TimeSpan.TicksPerHour, TimeSpan.TicksPerDay })
                foreach (var model in models)
                    foreach (var tier in tiers)
                    {
                        var call = Call(cutover.AddTicks(ticks).ToOffset(TimeSpan.FromHours(-5)), model, tier);
                        foreach (var plan in plans)
                            if (PricedCall.Price(call, mixed.Quote(call, plan)) != PricedCall.Price(call, plan))
                                throw new InvalidOperationException($"{model} {tier} {plan} {call.At:O} changed its price.");
                    }

        var day = new DailyCards();
        var usual = Call(new(2026, 12, 14, 3, 0, 0, TimeSpan.Zero), "gpt-6.2-sol", "ultrafast");
        Check(ReferenceEquals(day.Quote(usual, "pro"), day.Quote(usual with { At = usual.At.AddHours(9) }, "pro")),
            "An ordinary day no longer shares its card.");
        var change = cutovers[2];
        Check(day.Quote(usual with { At = change.AddTicks(-1) }, "pro").PaidMultiplier == 3 &&
            day.Quote(usual with { At = change }, "pro").PaidMultiplier == 6, "A cut-over day used one card for both sides.");
        return Task.CompletedTask;
    }

    public static Task Unbounded()
    {
        // Ten steps of one point and one response, then five points for one more
        // response. With settlement clocks the ten steps bound the last one.
        var start = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset At(int minute) => start.AddMinutes(minute);
        QuotaRuler Window(Func<ForecastReading, ForecastReading> reading, Func<ForecastCall, ForecastCall> call)
        {
            var windows = QuotaRuler.Split(Enumerable.Range(0, 12).Select(i => reading(
                new(At(i), At(i), At(10080), i == 11 ? 15 : i, "codex_rollout", Session: "a"))), TimeSpan.Zero);
            QuotaForecastV2Service.PriceWindows(windows, Enumerable.Range(1, 11).Select(i => call(
                new(At(i), "gpt-6.2-sol", "standard", 1_000_000, 0, 0, 0, 1_000_000))).ToArray(), "round", TimeSpan.Zero, []);
            return windows.Single();
        }
        var open = Window(r => r, c => c);
        Check(open.Jumps[^1] is { Points: 5, Reason: null, HasJointUpperBound: false } &&
            open.Meter.Unexplained(open.Jumps[^1]) is null, "A window without clocks got a joint bound.");
        var settled = Window(r => r with { Earliest = r.At, Latest = r.At }, c => c with { ChargeLatest = c.At });
        Check(settled.Jumps[^1] is { Points: 5, Reason: "source_gap", HasJointUpperBound: true, Unexplained: true },
            "Settled evidence no longer reaches the joint bound.");
        // The bracket of a single reading is enough: no response fits before it.
        var stale = Window(r => r.Used == 15 ? r with { Latest = At(0).AddSeconds(30) } : r, c => c);
        Check(stale.Jumps[^1] is { Points: 5, Reason: "source_gap", HasJointUpperBound: true, Unexplained: true },
            "One bracketed reading was treated as a window without clocks.");

        var skipped = 0;
        for (var seed = 0; seed < 32; seed++)
        {
            var input = QuotaRandomSeries.Next(seed, 150, clocks: 0);
            foreach (var series in input.Readings.GroupBy(r => (r.Limit, r.Window)))
            {
                var windows = series.GroupBy(r => (r.Plan, r.Minutes)).SelectMany(g => QuotaRuler.Split(g, Tolerance))
                    .OrderBy(w => w.First.At).ToList();
                QuotaForecastV2Service.PriceWindows(windows, input.Calls.Where(c => c.Limit == series.Key.Limit)
                    .OrderBy(c => c.At.UtcTicks).ToArray(), "round", Tolerance, input.Gaps.Order().ToArray(), replay: false);
                foreach (var window in windows)
                    foreach (var jump in window.Jumps)
                    {
                        if (jump.Points < 2 || jump.Reason is not null || window.Through(jump.From).Points == 0) continue;
                        Check(window.Meter.Unexplained(jump) is null, "The joint meter was skipped where it has a bound.");
                        skipped++;
                    }
            }
        }
        Check(skipped > 0, "The random series no longer reach the skipped test.");
        return Task.CompletedTask;
    }
}
