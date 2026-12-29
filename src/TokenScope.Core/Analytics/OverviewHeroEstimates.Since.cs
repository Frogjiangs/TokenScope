using Microsoft.Data.Sqlite;
using TokenScope.Core.ClaudeCode;

namespace TokenScope.Core.Analytics;

/// <summary>What is left for one model after the use that no reading has yet.</summary>
internal sealed record HeroLeft(long? LeftTokens, decimal? ApiRefLeftUsd);

/// <summary>
/// What this computer has used of a limit after the last official reading of it, and what that leaves. A supplier that is
/// not read any more can still be used, and then the last percentage promises too much. The percentage itself stays the one
/// that was read: none is worked out. The page takes these figures once the reading has become old.
/// Of a Codex limit there is none: a call names its account only through the reading that came with it, so a call after
/// the last reading is nobody's.
/// </summary>
/// <param name="ReadAt">The reading that it counts from. It says nothing about what an earlier or a later one left, not even
/// about one with the same percentage: that knows of the use before it.</param>
/// <param name="Tokens">Of this account and this limit alone. What nobody knows the owner of is not in it.</param>
/// <param name="UsedUp">By this count nothing is left. That is no official word.</param>
/// <param name="Models">By model, for a limit that several share.</param>
internal sealed record HeroSince(DateTimeOffset ReadAt, long Tokens, bool UsedUp, long? LeftTokens, decimal? ApiRefLeftUsd,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Dictionary<string, HeroLeft>? Models = null)
{
    /// <summary>The one place where it is taken off, for every supplier.</summary>
    /// <param name="share">The part of a whole round that was used since. Every model takes from the round by its own worth.</param>
    internal static HeroSince? Of(DateTimeOffset readAt, double remainingPercent, long tokens, decimal share, long? roundTokens, decimal? roundUsd,
        IEnumerable<HeroModelQuote>? models = null)
    {
        if (tokens <= 0 || share <= 0m) return null;
        var left = Math.Max(0m, (decimal)remainingPercent / 100m - share);
        HeroLeft Worth(long? wholeTokens, decimal? wholeUsd) => new(
            wholeTokens is { } t ? (long)Math.Round(t * left, MidpointRounding.AwayFromZero) : null,
            wholeUsd is { } usd ? Math.Round(usd * left, 2) : null);
        var all = Worth(roundTokens, roundUsd);
        return new(readAt, tokens, left == 0m, all.LeftTokens, all.ApiRefLeftUsd,
            models?.ToDictionary(m => m.ModelId, m => Worth(m.RoundTokens, m.ApiRefRoundUsd), StringComparer.Ordinal));
    }
}

internal static partial class OverviewHeroEstimates
{
    // What the messages and side calls of an account cost by the price list, as the limit counted them, for the two worths a
    // limit has. Priced is false when a call has no known debit: then nobody can say what is left.
    private readonly record struct ClaudeUse(decimal Opus, decimal Fable, long Tokens, bool Priced)
    {
        public static ClaudeUse operator +(ClaudeUse a, ClaudeUse b) => new(a.Opus + b.Opus, a.Fable + b.Fable, a.Tokens + b.Tokens, a.Priced && b.Priced);
    }

    // A limit can go days without a reading. All but the last half hour is gone through once in five minutes, as the other
    // figures of the ledger are, and the rest with every answer.
    private static readonly TimeSpan ClaudeRecentUse = TimeSpan.FromMinutes(30);
    private static readonly Dictionary<string, (DateTimeOffset Read, DateTimeOffset Until, long At, ClaudeUse Use)> ClaudeEarlierUseKept = new(StringComparer.Ordinal);

    // The worth of a round may have been saved with an earlier reading of it. What was used counts from the last one.
    internal static async Task<HeroAnthropicAccount> WithClaudeUseSinceAsync(SqliteConnection db, string acct10,
        HeroAnthropicAccount row, DateTimeOffset read, double remaining, IReadOnlyList<OfficialOffer>? offers, DateTimeOffset at, CancellationToken token)
    {
        if (read >= at) return row;
        decimal? opus = SavedRound(row, ClaudeModelPricing.CurrentOpus), fable = SavedRound(row, "claude-fable-5-2");
        if (opus is null && fable is null) return row;

        ClaudeUse use = new(0m, 0m, 0, true);
        var from = read;
        if (at - read > 2 * ClaudeRecentUse)
        {
            var key = string.Join('\u001f', [db.DataSource, acct10, row.WindowScope, .. (offers ?? []).Select(o => $"{o.From:O}{o.Until:O}{o.Factor}")]);
            var now = Environment.TickCount64;
            (DateTimeOffset Read, DateTimeOffset Until, long At, ClaudeUse Use) kept;
            bool known;
            lock (CacheGate) known = ClaudeEarlierUseKept.TryGetValue(key, out kept);
            if (!known || kept.Read != read || kept.Until > at || !StillKept(kept.At, now))
            {
                kept = (read, at - ClaudeRecentUse, now, await ReadClaudeUseAsync(db, acct10, offers, read, read, at - ClaudeRecentUse, token));
                lock (CacheGate) ClaudeEarlierUseKept[key] = kept;
            }
            (use, from) = (kept.Use, kept.Until);
        }
        use += await ReadClaudeUseAsync(db, acct10, offers, read, from, at, token);
        // Without the worth of a model that was used the rest is not known either.
        if (!use.Priced || use.Opus > 0m && opus is null || use.Fable > 0m && fable is null) return row;
        // The round is that of now. What was used under another offer took another part of it.
        var share = OfficialOffers.Factor(offers, at) * ((opus is { } o ? use.Opus / o : 0m) + (fable is { } f ? use.Fable / f : 0m));
        return row with { Since = HeroSince.Of(read, remaining, use.Tokens, share, null, row.ApiRefRoundUsd, row.Models) };
    }

    // The price of a model without a round of its own is that of Opus, as the replay of two weeks has it. One without a list
    // price, or in fast mode, has no known debit.
    private static async Task<ClaudeUse> ReadClaudeUseAsync(SqliteConnection db, string acct10, IReadOnlyList<OfficialOffer>? offers,
        DateTimeOffset read, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        ClaudeUse sum = new(0m, 0m, 0, true);
        void Add(string? model, decimal? usd, long tokens, DateTimeOffset when)
        {
            var paid = (usd ?? 0m) / OfficialOffers.Factor(offers, when);
            sum += IsFableModel(model) ? new(0m, paid, tokens, usd is not null) : new(paid, 0m, tokens, usd is not null);
        }

        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT m.model, m.input_tokens, m.output_tokens, m.cache_write_5m_tokens, m.cache_write_1h_tokens,
                       m.cache_read_tokens, m.speed, m.observed_at
                FROM cc_messages m
                JOIN cc_message_attribution a ON a.message_key = m.message_key
                WHERE a.account LIKE $acctPrefix AND m.observed_at > $from AND m.observed_at <= $to
                  AND {DeepSeekUsage.ClaudeOnly("m.model")};
                """;
            cmd.Parameters.AddWithValue("$acctPrefix", acct10 + "%");
            cmd.Parameters.AddWithValue("$from", ClaudeCodeStore.Format(from));
            cmd.Parameters.AddWithValue("$to", ClaudeCodeStore.Format(to));
            await using var r = await cmd.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token))
            {
                var model = ClaudeModelPricing.NormalizeModel(r.IsDBNull(0) ? null : r.GetString(0));
                long input = r.GetInt64(1), output = r.GetInt64(2), write5m = r.GetInt64(3), write1h = r.GetInt64(4), cached = r.GetInt64(5);
                var fast = !r.IsDBNull(6) && string.Equals(r.GetString(6), "fast", StringComparison.OrdinalIgnoreCase);
                Add(model, fast ? null : ClaudeModelPricing.Estimate(model, input, output, write5m, write1h, cached),
                    input + output + write5m + write1h + cached, ClaudeCodeStore.ParseTime(r.GetString(7)));
            }
        }
        // The same calls beside the messages as the round was measured with. A turn that had begun before the reading may be in it.
        var book = await ClaudeSideBook.ReadAsync(db, null, from, to, DateTimeOffset.MaxValue, token);
        foreach (var x in book.Usage)
            if (x.Account == acct10 && x.At > from && x.At <= to && (x.From == x.At || x.From >= read)
                && (x.Source == "unrecorded" || IsHighCostClaudeSideCall(x.Source, x.Plugin)))
                Add(x.Model, x.Tokens.Usd, x.Tokens.Total, x.At);
        return sum;
    }
}
