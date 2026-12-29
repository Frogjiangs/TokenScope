using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;
using TokenScope.Core.Domain;

namespace TokenScope.Core.Analytics;

/// <summary>A published period in which use counts for less against a limit: a limit is worth Factor times what it is otherwise.</summary>
/// <param name="From">The first moment of it.</param>
/// <param name="Until">The first moment after it.</param>
/// <param name="WindowMinutes">The limits it is for.</param>
/// <param name="Plans">The plans that the page includes. Others have to show it.</param>
internal sealed record OfficialOffer(string Provider, DateTimeOffset From, DateTimeOffset Until, int[] WindowMinutes,
    decimal Factor, string[] Plans, string Source);

/// <summary>What the page says about the offer that runs now.</summary>
internal sealed record HeroOffer(DateTimeOffset Until, decimal Factor, string Source);

/// <summary>A piece of a limit that was seen to be used, without a reset inside.</summary>
internal readonly record struct OfferStretch(DateTimeOffset After, DateTimeOffset To, double Points);

/// <summary>What was paid for in a stretch, if it was nearly all of one kind: of one price list, or of one model without a list.</summary>
internal readonly record struct OfferUse(object Kind, decimal Amount);

/// <summary>The offers that hold for an account, begun or not.</summary>
internal sealed record HeldOffers(OfficialOffer[] Stated)
{
    internal static readonly HeldOffers None = new([]);
    /// <summary>For what was measured. The hour in which the meter may differ is left out, see Unsettled.</summary>
    internal OfficialOffer[] Metered => Stated;
    internal bool Unsettled(DateTimeOffset after, DateTimeOffset to) => Stated.Any(o => OfficialOffers.Unsettled(o, after, to));
}

/// <summary>
/// How much a percent is worth is measured from an account's own past. An offer changes it overnight, so the past is
/// brought to one measure: every call made during an offer counts for 1/Factor of its price, the way the meter counted it.
/// What comes out is the worth at the normal rate, and times the factor of a moment it is the worth at that moment.
/// </summary>
internal static class OfficialOffers
{
    // Only what an official page says. A new offer is one more row.
    internal static readonly OfficialOffer[] Published =
    [
        // December 21, 2026, 11am PT to January 3, 2027, 4pm PT. Of Enterprise only some plans, and the login does not say
        // which. Of the others every account and organization created before the first day, also with a plan that began later.
        // When this computer first saw an account says nothing about that, and nearly all are older. Read on 2026-12-28.
        new("claude", new(2026, 12, 21, 19, 0, 0, TimeSpan.Zero), new(2027, 1, 4, 0, 0, 0, TimeSpan.Zero), [300, 10080], 2m,
            ["claude_pro", "claude_max", "claude_ultra", "claude_team"],
            "https://support.claude.com/en/articles/19096155-holiday-2026-usage-promotion")
    ];

    // Specs put their own rows here.
    internal static IReadOnlyList<OfficialOffer> Table { get; set; } = Published;

    // On 2026-12-21 the meter changed its pace half an hour later than the page had said. What was used in the hour after
    // an edge is of the one pace or the other, so it measures neither.
    private static readonly TimeSpan Settling = TimeSpan.FromHours(1);
    // The nearest ones before an offer: hours of work on a short limit, days on a week.
    private const int Nearest = 60;
    // With fewer a median says nothing at one in twenty.
    private const int Fewest = 6;
    // Two clocks that are read one after the other. As for a quota figure.
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(1);

    private static IEnumerable<OfficialOffer> Rows(string provider, int minutes) =>
        Table.Where(o => o.Provider == provider && o.WindowMinutes.Contains(minutes));

    /// <summary>The offers of a limit that this past reaches into, and those to come.</summary>
    internal static OfficialOffer[] Since(string provider, int minutes, DateTimeOffset first) =>
        [.. Rows(provider, minutes).Where(o => o.Until > first).OrderBy(o => o.From)];

    internal static decimal Factor(IReadOnlyList<OfficialOffer>? offers, DateTimeOffset at)
    {
        var factor = 1m;
        if (offers is not null) foreach (var o in offers) if (o.From <= at && at < o.Until) factor *= o.Factor;
        return factor;
    }

    /// <summary>Whether a figure may be of another measure than one of now: an edge lies between them, or it is from the future.</summary>
    internal static bool Between(string provider, int minutes, DateTimeOffset made, DateTimeOffset at) =>
        Rows(provider, minutes).Any(o => made - at > ClockTolerance || made < o.From != at < o.From || made < o.Until != at < o.Until);

    internal static HeroOffer? Running(IReadOnlyList<OfficialOffer>? offers, DateTimeOffset at) =>
        offers?.Where(o => o.From <= at && at < o.Until).MinBy(o => o.Until) is { } now ? new(now.Until, now.Factor, now.Source) : null;

    internal static bool Unsettled(OfficialOffer offer, DateTimeOffset after, DateTimeOffset to) =>
        new[] { offer.From, offer.Until }.Any(edge => after < edge + Settling && to >= edge);

    /// <summary>
    /// Which of the offers hold for an account: those of which the page says so (stated), and else those that its meter shows.
    /// It shows one if the usual price of a percent during it is nearer to Factor times the one before it than to the same.
    /// Nothing is remembered, so one ledger has one answer.
    /// </summary>
    /// <param name="stretches">Oldest first.</param>
    internal static async Task<HeldOffers> HoldingAsync(OfficialOffer[] rows, IReadOnlyList<OfferStretch> stretches,
        Func<OfferStretch, Task<OfferUse?>> use, Func<OfficialOffer, Task<bool>> stated)
    {
        var holding = new List<OfficialOffer>();
        foreach (var offer in rows)
            if (await stated(offer) || await ShownAsync(offer)) holding.Add(offer);
        return holding.Count == 0 ? HeldOffers.None : new([.. holding]);

        async Task<bool> ShownAsync(OfficialOffer offer)
        {
            // Nor is a stretch compared that lies in another offer which does not hold.
            var clear = stretches.Where(s => s.Points > 0 && !rows.Any(o => Unsettled(o, s.After, s.To)
                || o != offer && !holding.Contains(o) && s.To >= o.From && s.After < o.Until)).ToArray();
            var during = await RatesAsync(clear.Where(s => s.After >= offer.From && s.To < offer.Until));
            if (!during.Values.Any(rates => rates.Count >= Fewest)) return false;
            var before = await RatesAsync(clear.Where(s => s.To < offer.From).TakeLast(Nearest));
            // Only what is compared with its like says anything, and what was used most says most.
            var kind = during.Keys.Where(k => during[k].Count >= Fewest && before.GetValueOrDefault(k)?.Count >= Fewest)
                .MaxBy(k => during[k].Count);
            if (kind is null) return false;
            var times = Math.Log((double)(Median(during[kind]) / Median(before[kind])));
            return Math.Abs(times - Math.Log((double)offer.Factor)) < Math.Abs(times);
        }

        async Task<Dictionary<object, List<decimal>>> RatesAsync(IEnumerable<OfferStretch> some)
        {
            var rates = new Dictionary<object, List<decimal>>();
            foreach (var s in some)
                if (await use(s) is { Amount: > 0m } paid)
                {
                    if (!rates.TryGetValue(paid.Kind, out var own)) rates[paid.Kind] = own = [];
                    own.Add(paid.Amount / (decimal)s.Points / Factor(holding, s.To));
                }
            return rates;
        }

        static decimal Median(List<decimal> rates)
        {
            rates.Sort();
            return (rates[(rates.Count - 1) / 2] + rates[rates.Count / 2]) / 2m;
        }
    }
}

internal static partial class OverviewHeroEstimates
{
    private static int ClaudeMinutes(string scope) => scope == "five_hour" ? 300 : 10080;

    // For a card without figures of its own: what the last calibration of the account has found.
    private static HeroOffer? ClaudeOfferNow(string source, string scopeKey, DateTimeOffset at)
    {
        lock (CacheGate)
            return new[] { "weekly_all", "five_hour" }.Select(scope => ClaudeCalibrationsKept.TryGetValue(KeptKey(source, scopeKey, scope), out var kept)
                ? OfficialOffers.Running(kept.Round.Offers, at) : null).FirstOrDefault(offer => offer is not null);
    }

    private static async Task<HeldOffers> ClaudeOffersAsync(SqliteConnection db, string acct10, string scope,
        List<List<(DateTimeOffset At, double Used, DateTimeOffset? Reset)>> cycles, DateTimeOffset[] highCostSideCalls, CancellationToken token)
    {
        var first = cycles[0][0].At;
        var rows = OfficialOffers.Since("claude", ClaudeMinutes(scope), first);
        if (rows.Length == 0) return HeldOffers.None;
        // The same stretches as the calibration takes.
        var stretches = new List<OfferStretch>();
        foreach (var cycle in cycles)
        {
            if (!cycle[0].Reset.HasValue) continue;
            var from = cycle[0];
            foreach (var to in cycle.Skip(1))
            {
                var points = (double)((decimal)to.Used - (decimal)from.Used);
                if (points < 0.8) continue;
                if (!HasTimestampInRange(highCostSideCalls, from.At, to.At)) stretches.Add(new(from.At, to.At, points));
                from = to;
            }
        }
        return await OfficialOffers.HoldingAsync(rows, stretches, UseAsync,
            async offer => offer.Plans.Contains(await ReadClaudePlanAsync(db, acct10, offer.Until, token)));

        async Task<OfferUse?> UseAsync(OfferStretch s)
        {
            token.ThrowIfCancellationRequested();
            var usd = await ReadSegmentUsdAsync(db, acct10, s.After, s.To, token);
            if (usd.Count == 0) return null;
            var (model, most) = usd.MaxBy(x => x.Value);
            var all = usd.Values.Sum();
            return most < 0.9m * all ? null : new(ClaudeModelPricing.TryGetPrice(model, out var price) ? price : model, all);
        }
    }

    // The plan the account had last while the offer ran. One it took after the end says nothing about the offer.
    private static async Task<string?> ReadClaudePlanAsync(SqliteConnection db, string acct10, DateTimeOffset until, CancellationToken token)
    {
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('cc_quota_observations') WHERE name IN ('source', 'account_hash', 'plan_type');";
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) < 3) return null;
        cmd.CommandText = """
            SELECT plan_type FROM cc_quota_observations
            WHERE source = 'claude_config_cache' AND account_hash = $acct AND plan_type IS NOT NULL AND observed_at < $until
            ORDER BY observed_at DESC LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$acct", acct10);
        cmd.Parameters.AddWithValue("$until", ClaudeCodeStore.Format(until));
        return await cmd.ExecuteScalarAsync(token) as string;
    }

    // The usage of a segment as the meter counted it. One factor holds in it: the hour after an edge is left out before.
    private static async Task<Dictionary<string, decimal>> ReadMeteredUsdAsync(SqliteConnection db, string acct10,
        OfficialOffer[] offers, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        var usd = await ReadSegmentUsdAsync(db, acct10, from, to, token);
        var factor = OfficialOffers.Factor(offers, to);
        return factor == 1m ? usd : usd.ToDictionary(x => x.Key, x => x.Value / factor, StringComparer.Ordinal);
    }

    // The other two suppliers measure in units of their own. Both ask their meter in the same way, and neither says which
    // plan an official page would mean: without proof nothing changes.
    private static HeldOffers OpenAiOffers(List<OpenAiQuotaCycle> cycles, List<ForecastCall> calls, List<DateTimeOffset> gaps,
        ForecastReading[] readings, string plan, DateTimeOffset at)
    {
        if (cycles.Count == 0 || OfficialOffers.Since("openai", 10080, cycles[0].FirstAt) is not { Length: > 0 } rows) return HeldOffers.None;
        var seen = new List<OpenAiQuotaJump>();
        for (int last = cycles.Count - 1, first; last >= 0; last = first - 1)
        {
            for (first = last; first > 0 && cycles[first - 1].Round == cycles[first].Round;) first--;
            MeasureOpenAiRound(cycles, first, last, calls, gaps, readings, plan, at, known: null, seen: seen);
        }
        var jumps = seen.OrderBy(j => j.At).ToDictionary(j => new OfferStretch(j.From!.Value, j.At, j.DeltaPoints));
        return Asked(rows, [.. jumps.Keys], s =>
        {
            var j = jumps[s];
            var all = j.Astra63Units + j.Sol62Units + j.OtherUnits;
            return j.Astra63Units >= 0.9m * all ? new("astra", all) : j.Sol62Units >= 0.9m * all ? new("sol", all) : null;
        });
    }

    private static HeldOffers GoogleOffers(int minutes, List<(AgCycle Cycle, AgCalibrationSample[] Samples, double[] Settled)> cycles,
        Func<DateTimeOffset, DateTimeOffset, decimal> usage)
    {
        if (cycles.Count == 0 || OfficialOffers.Since("google", minutes, cycles[0].Cycle.Start) is not { Length: > 0 } rows) return HeldOffers.None;
        var stretches = new List<OfferStretch>();
        foreach (var (_, samples, settled) in cycles)
            for (int k = 1, first = 0; k < samples.Length; k++)
                if (settled[k] - settled[first] >= 0.8)
                {
                    stretches.Add(new(samples[first].CheckedAt, samples[k].CheckedAt, settled[k] - settled[first]));
                    first = k;
                }
        return Asked(rows, stretches, s => new("gemini", usage(s.After.AddTicks(1), s.To)));
    }

    // A cycle around an edge is two, without the readings of the hour in which the meter may differ. One factor holds in each.
    private static List<(AgCycle Cycle, AgCalibrationSample[] Samples, double[] Settled)> CutAtEdges(
        List<(AgCycle Cycle, AgCalibrationSample[] Samples, double[] Settled)> cycles, HeldOffers offers)
    {
        if (offers.Stated.Length == 0) return cycles;
        var parts = new List<(AgCycle, AgCalibrationSample[], double[])>();
        foreach (var (_, samples, settled) in cycles)
            for (int k = 0, first = 0; k < samples.Length; k++)
            {
                var more = k + 1 < samples.Length && !offers.Unsettled(samples[k].CheckedAt, samples[k + 1].CheckedAt);
                if (more) continue;
                parts.Add((new(samples[first].CheckedAt, samples[k].CheckedAt, settled[first], settled[k]), samples[first..(k + 1)], settled[first..(k + 1)]));
                first = k + 1;
            }
        return parts;
    }

    private static HeldOffers Asked(OfficialOffer[] rows, List<OfferStretch> stretches, Func<OfferStretch, OfferUse?> use) =>
        // Everything is in memory: it is done when it returns.
        OfficialOffers.HoldingAsync(rows, stretches, s => Task.FromResult(use(s)), _ => Task.FromResult(false))
            .GetAwaiter().GetResult();
}
