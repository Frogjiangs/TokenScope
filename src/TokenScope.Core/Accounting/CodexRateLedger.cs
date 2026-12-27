namespace TokenScope.Core.Accounting;

/// <summary>Quoted base prices are per million tokens. Usage is not an invoice.</summary>
public sealed record CodexQuote(
    string Version,
    DateOnly CheckedOn,
    CodexCreditRate? Credits,
    OpenAiApiStandardRate? Api,
    decimal? IncludedMultiplier,
    decimal? PaidMultiplier,
    decimal? ApiMultiplier)
{
    public decimal? Included(long input, long cached, long output) =>
        Standard(input, cached, output) * IncludedMultiplier;

    public decimal? Standard(long input, long cached, long output) =>
        Credits is not { } c || cached < 0 || input < cached || output < 0
            ? null
            : ((input - cached) * c.InputPerMillion + cached * c.CachedInputPerMillion
                + output * c.OutputPerMillion) / 1_000_000m;

    public decimal? ApiEquivalent(long input, long cached, long writes, long output) =>
        Api is not { } a || writes < 0 || cached < 0 || input - cached < writes || output < 0
            ? null
            : ((input - cached - writes) * a.InputPerMillion + cached * a.CachedInputPerMillion
                + writes * a.CacheWriteInputPerMillion + output * a.OutputPerMillion)
                * ApiMultiplier / 1_000_000m;
}

/// <summary>
/// Standard base cards and the three independent speed schedules. A historical
/// replay uses the documented price proxy (not a claim of a past charge).
/// No model aliases, family inference or conversion between USD and credits.
/// </summary>
public static class CodexRateLedger
{
    public const string CreditsUrl = "https://learn.chatgpt.com/docs/pricing?codex-pricing-plans=individual";
    public const string ApiUrl = "https://developers.openai.com/api/docs/pricing";
    public const string CardVersion = "codex-individual-2026-12-11";
    public const string Astra63 = "gpt-6.3-astra";
    public static readonly DateOnly CheckedOn = new(2026, 12, 11);
    // 2027-03-01 00:00 Pacific. Only eligible paid overages and API change.
    private static readonly DateTimeOffset UltraChange = new(2027, 3, 1, 8, 0, 0, TimeSpan.Zero);

    internal static bool IntroductoryUltra(DateTimeOffset at) => at < UltraChange;

    private sealed record Row(
        DateOnly ReplayFrom, CodexCreditRate Credits, OpenAiApiStandardRate Api,
        decimal? Fast, decimal? Ultra = null, bool DiscountedUltra = false);

    // ReplayFrom is the start of coverage in the recalled data, not a
    // fabricated publication date. Older promotions are separate versions.
    private static readonly Dictionary<string, Row> Rows = new(StringComparer.OrdinalIgnoreCase)
    {
        [Astra63]         = new(CheckedOn,        new(200, 10, 1000), new(8, .4m, 10, 40), 2),
        ["gpt-6.2-astra"] = new(new(2026,11,17), new(200, 10, 1000), new(8, .4m, 10, 40), 2, 6, true),
        ["gpt-6.2-sol"]   = new(new(2026,11,17), new(50, 2.5m, 250), new(2, .1m, 2.5m, 10), 2, 6, true),
        ["gpt-6.1-sol"]   = new(new(2026,10,2),  new(50, 2.5m, 250), new(2, .1m, 2.5m, 10), 2.5m, 8),
        ["gpt-6.1-terra"] = new(new(2026,11,12), new(25, 1.25m,125), new(1, .05m, 1.25m, 5), 2.5m),
        ["gpt-6-astra"]   = new(new(2026,9,18),  new(250, 25, 1250), new(10, 1, 12.5m, 50), 2.5m, 8),
        ["gpt-6-sol"]     = new(new(2026,10,24), new(50, 5, 250), new(2, .2m, 2.5m, 10), 2.5m),
        ["gpt-6-luna"]    = new(new(2026,10,24), new(2.5m, .25m, 12.5m), new(.1m, .01m, .125m, .5m), 2.5m),
        ["gpt-5.6-sol"]   = new(CheckedOn,        new(125, 12.5m, 750), new(5, .5m, 6.25m, 30), null),
        ["gpt-5.6-terra"] = new(new(2026,10,24), new(50, 5, 300), new(2, .2m, 2.5m, 12), null),
        ["gpt-5.6-luna"]  = new(new(2026,9,18),  new(5, .5m, 30), new(.2m, .02m, .25m, 1.2m), null)
    };

    // Historical snapshots kept for the accounting contracts and the frozen
    // v1 forecast. The promotional 5.6 Sol row must never be repriced as 125.
    internal static readonly IReadOnlyDictionary<string, CodexCreditRate> October =
        new Dictionary<string, CodexCreditRate>(StringComparer.OrdinalIgnoreCase)
        {
            ["gpt-6.1-sol"] = Rows["gpt-6.1-sol"].Credits,
            ["gpt-6-astra"] = Rows["gpt-6-astra"].Credits,
            ["gpt-6-sol"] = Rows["gpt-6-sol"].Credits,
            ["gpt-6-luna"] = Rows["gpt-6-luna"].Credits,
            ["gpt-5.6-sol"] = new(100m, 10m, 500m),
            ["gpt-5.6-terra"] = Rows["gpt-5.6-terra"].Credits,
            ["gpt-5.6-luna"] = Rows["gpt-5.6-luna"].Credits,
            ["gpt-5.3-codex"] = new(43.75m, 4.375m, 350m),
            ["gpt-5.2"] = new(43.75m, 4.375m, 350m)
        };

    internal static readonly IReadOnlyDictionary<string, OpenAiApiStandardRate> August =
        new Dictionary<string, OpenAiApiStandardRate>(StringComparer.OrdinalIgnoreCase)
        {
            ["gpt-5.6-sol"] = Rows["gpt-5.6-sol"].Api,
            ["gpt-5.6-terra"] = new(2.5m, 0.25m, 3.125m, 15m),
            ["gpt-5.6-luna"] = new(1m, 0.1m, 1.25m, 6m),
            ["gpt-5.5"] = new(5m, 0.5m, 5m, 30m),
            ["gpt-5.4"] = new(2.5m, 0.25m, 2.5m, 15m),
            ["gpt-5.4-mini"] = new(0.75m, 0.075m, 0.75m, 4.5m),
            ["gpt-5.3-codex"] = new(1.75m, 0.175m, 1.75m, 14m),
            ["gpt-5.2"] = new(1.75m, 0.175m, 1.75m, 14m)
        };

    // Order comes from the effective public card, not from prior personal usage.
    internal static IEnumerable<string> StandardModels(DateTimeOffset at, string plan) =>
        Rows.Keys.Where(id => Quote(id, at, plan, "standard") is { Credits: not null, IncludedMultiplier: > 0 })
            .OrderByDescending(id => id, StringComparer.Ordinal);

    public static string Tier(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "default" or "standard" => "standard",
        "priority" or "fast" => "fast",
        "ultrafast" => "ultrafast",
        _ => "unknown"
    };

    public static CodexQuote Quote(string? model, DateTimeOffset at, string plan, string? serviceTier,
        bool eligibleOverage = true)
    {
        var tier = Tier(serviceTier);
        var date = DateOnly.FromDateTime(at.UtcDateTime);
        var key = model?.Trim() ?? "";
        var personal = plan is "pro" or "plus";
        if (!Rows.TryGetValue(key, out var row) || date < row.ReplayFrom)
        {
            if (October.TryGetValue(key, out var old) && date >= new DateOnly(2026, 10, 24)
                && at <= CodexCreditRateCard.Metadata.ReviewDueAtUtc && personal && tier == "standard")
                return new(CodexCreditRateCard.SourceId, new(2026, 10, 26), old, null, 1, 1, null);
            if (August.TryGetValue(key, out var api) && date >= new DateOnly(2026, 8, 8)
                && at <= OpenAiApiStandardRateCard.Metadata.ReviewDueAtUtc && tier == "standard")
                return new(OpenAiApiStandardRateCard.SourceId, new(2026, 8, 10), null, api, null, null, 1);
            return new("unpriced", CheckedOn, null, null, null, null, null);
        }

        var promo = row.DiscountedUltra && IntroductoryUltra(at);
        decimal? included = tier switch
        {
            "standard" => 1,
            "fast" => row.Fast,
            "ultrafast" => row.Ultra,
            _ => null
        };
        decimal? paid = tier switch
        {
            "standard" => 1,
            "fast" when row.Fast.HasValue => 2,
            "ultrafast" when row.Ultra.HasValue => promo && eligibleOverage ? 3 : 6,
            _ => null
        };
        decimal? apiSpeed = tier switch
        {
            "standard" => 1,
            "fast" => 2,
            "ultrafast" when row.Ultra.HasValue => promo ? 3 : 6,
            _ => null
        };
        return new(date < CheckedOn ? CardVersion + "-replay" : CardVersion,
            CheckedOn, personal ? row.Credits : null, row.Api,
            personal ? included : null, personal ? paid : null, apiSpeed);
    }
}
