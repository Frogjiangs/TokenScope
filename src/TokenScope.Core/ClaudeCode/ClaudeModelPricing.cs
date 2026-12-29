namespace TokenScope.Core.ClaudeCode;

public sealed record ClaudeModelPrice(
    string Family,
    decimal InputPerMillion,
    decimal OutputPerMillion,
    decimal CacheWrite5mPerMillion,
    decimal CacheWrite1hPerMillion,
    decimal CacheReadPerMillion,
    decimal? LongPromptInputPerMillion = null,
    decimal? LongPromptOutputPerMillion = null,
    long LongPromptThresholdTokens = 0);

/// <summary>
/// First-party Anthropic API list prices (USD per million tokens). Claude Code
/// on a Pro/Max subscription is not billed per token; this card turns tokens
/// into an "API-equivalent cost" so models can be compared on one scale, the
/// same way the subscription weighs a heavier model more than a lighter one.
/// Unknown model ids stay unpriced instead of borrowing a neighbour's price.
/// </summary>
public static class ClaudeModelPricing
{
    // 2026-12-12: Sonnet 5.5 cache hits are 0.05x its $2 input, $0.10/MTok
    // (platform.claude.com pricing page fetched 2026-12-12T02:35Z), not $0.20.
    internal const string PreviousSourceId = "anthropic_api_list_prices_2026-12-12";
    internal const string Opus56SourceId = "anthropic_api_list_prices_2026-12-21";
    public const string SourceId = "anthropic_api_list_prices_2026-12-28";
    public const decimal WebSearchUsdPerRequest = 0.01m;
    internal const string CurrentOpus = "claude-opus-5-6";
    private const string CurrentSonnet = "claude-sonnet-5-6";
    // https://platform.claude.com/docs/en/about-claude/pricing
    // Release date of both models (UTC day) and the actual checks of the five rates.
    internal static DateTimeOffset Opus56EffectiveAt { get; } = new(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset Opus56RecordedAt { get; } = new(2026, 12, 21, 23, 24, 39, TimeSpan.Zero);
    private static DateTimeOffset Sonnet56RecordedAt { get; } = new(2026, 12, 28, 9, 17, 2, TimeSpan.Zero);
    internal static (string Source, DateTimeOffset EffectiveAt, DateTimeOffset RecordedAt) ReferenceFor(string model) =>
        NormalizeModel(model) switch
        {
            CurrentOpus => (Opus56SourceId, Opus56EffectiveAt, Opus56RecordedAt),
            CurrentSonnet => (SourceId, Opus56EffectiveAt, Sonnet56RecordedAt),
            _ => (PreviousSourceId, ReferenceEffectiveAt, ReferenceRecordedAt)
        };

    /// <summary>Whether this model got its first price after that card.</summary>
    internal static bool IsNewSince(string model, string source) => ReferenceFor(model).Source switch
    {
        SourceId => true,
        Opus56SourceId => source == PreviousSourceId,
        _ => false
    };

    // v036 reference-card period and the actual capture of its official
    // source. The earlier reference period does not backdate availability.
    public static DateTimeOffset ReferenceEffectiveAt { get; } = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    public static DateTimeOffset ReferenceRecordedAt { get; } = new(2026, 12, 12, 2, 35, 11, TimeSpan.Zero);

    private static readonly IReadOnlyDictionary<string, ClaudeModelPrice> Prices =
        new Dictionary<string, ClaudeModelPrice>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-fable-5-2"] = new("fable", 8m, 40m, 10m, 16m, 0.2m),
            ["claude-mythos-5-2"] = new("fable", 8m, 40m, 10m, 16m, 0.2m),
            ["claude-fable-5-1"] = new("fable", 10m, 50m, 12.5m, 20m, 0.25m),
            ["claude-mythos-5-1"] = new("fable", 10m, 50m, 12.5m, 20m, 0.25m),
            ["claude-fable-5"] = new("fable", 10m, 50m, 12.5m, 20m, 1m),
            ["claude-mythos-5"] = new("fable", 10m, 50m, 12.5m, 20m, 1m),
            [CurrentOpus] = new("opus", 4m, 20m, 5m, 8m, 0.2m),
            ["claude-opus-5-5"] = new("opus", 4m, 20m, 5m, 8m, 0.2m),
            ["claude-opus-5"] = new("opus", 5m, 25m, 6.25m, 10m, 0.5m),
            ["claude-opus-4-8"] = new("opus", 5m, 25m, 6.25m, 10m, 0.5m),
            ["claude-opus-4-7"] = new("opus", 5m, 25m, 6.25m, 10m, 0.5m),
            ["claude-opus-4-6"] = new("opus", 5m, 25m, 6.25m, 10m, 0.5m),
            ["claude-opus-4-5"] = new("opus", 5m, 25m, 6.25m, 10m, 0.5m),
            ["claude-opus-4-1"] = new("opus", 15m, 75m, 18.75m, 30m, 1.5m),
            ["claude-opus-4"] = new("opus", 15m, 75m, 18.75m, 30m, 1.5m),
            [CurrentSonnet] = new("sonnet", 2m, 10m, 2.5m, 4m, 0.1m),
            ["claude-sonnet-5-5"] = new("sonnet", 2m, 10m, 2.5m, 4m, 0.1m),
            ["claude-sonnet-5"] = new("sonnet", 2m, 10m, 2.5m, 4m, 0.2m),
            ["claude-sonnet-4-6"] = new("sonnet", 3m, 15m, 3.75m, 6m, 0.3m),
            ["claude-sonnet-4-5"] = new("sonnet", 3m, 15m, 3.75m, 6m, 0.3m),
            ["claude-sonnet-4"] = new("sonnet", 3m, 15m, 3.75m, 6m, 0.3m),
            ["claude-3-7-sonnet"] = new("sonnet", 3m, 15m, 3.75m, 6m, 0.3m),
            ["claude-haiku-5-5"] = new(
                "haiku", 0.1m, 0.5m, 0.125m, 0.2m, 0.01m,
                LongPromptInputPerMillion: 0.5m,
                LongPromptOutputPerMillion: 2.5m,
                LongPromptThresholdTokens: 100_000),
            ["claude-haiku-4-5"] = new("haiku", 1m, 5m, 1.25m, 2m, 0.1m),
            ["claude-3-5-haiku"] = new("haiku", 0.8m, 4m, 1m, 1.6m, 0.08m)
        };

    /// <summary>
    /// Maps a transcript model id to its card entry, dropping the date suffix
    /// of pinned snapshots (claude-sonnet-4-5-20250929 → claude-sonnet-4-5).
    /// </summary>
    public static string NormalizeModel(string? model)
    {
        var value = (model ?? string.Empty).Trim().ToLowerInvariant();
        if (value.Length == 0)
        {
            return string.Empty;
        }

        var bracket = value.IndexOf('[');
        if (bracket > 0)
        {
            value = value[..bracket];
        }

        if (value.StartsWith("anthropic.", StringComparison.Ordinal))
        {
            value = value["anthropic.".Length..];
        }

        var at = value.IndexOf('@');
        if (at > 0)
        {
            value = value[..at];
        }

        var lastDash = value.LastIndexOf('-');
        if (lastDash > 0
            && value.Length - lastDash - 1 == 8
            && value[(lastDash + 1)..].All(char.IsDigit))
        {
            value = value[..lastDash];
        }

        if (value.EndsWith("-v1:0", StringComparison.Ordinal))
        {
            value = value[..^"-v1:0".Length];
        }

        return value;
    }

    public static bool TryGetPrice(string? model, out ClaudeModelPrice price)
    {
        return Prices.TryGetValue(NormalizeModel(model), out price!);
    }

    public static string FamilyOf(string? model)
    {
        if (TryGetPrice(model, out var price))
        {
            return price.Family;
        }

        var normalized = NormalizeModel(model);
        return normalized.Contains("opus", StringComparison.Ordinal) ? "opus"
            : normalized.Contains("sonnet", StringComparison.Ordinal) ? "sonnet"
            : normalized.Contains("haiku", StringComparison.Ordinal) ? "haiku"
            : normalized.Contains("fable", StringComparison.Ordinal)
              || normalized.Contains("mythos", StringComparison.Ordinal) ? "fable"
            : "other";
    }

    /// <summary>
    /// API-equivalent cost of one request. Fast mode is billed at twice the
    /// standard token rate on the models that offer it; server-side web search
    /// requests add a flat $0.01 per search ($10 / 1,000 searches).
    /// </summary>
    public static decimal? Estimate(
        string? model,
        long inputTokens,
        long outputTokens,
        long cacheWrite5mTokens,
        long cacheWrite1hTokens,
        long cacheReadTokens,
        string? speed = null,
        long webSearchRequests = 0)
    {
        if (!TryGetPrice(model, out var price))
        {
            return null;
        }

        var promptTokens = Math.Max(0, inputTokens)
            + Math.Max(0, cacheWrite5mTokens)
            + Math.Max(0, cacheWrite1hTokens)
            + Math.Max(0, cacheReadTokens);
        var longPrompt = price.LongPromptThresholdTokens > 0
                         && promptTokens > price.LongPromptThresholdTokens;
        var inputRate = longPrompt
            ? price.LongPromptInputPerMillion ?? price.InputPerMillion
            : price.InputPerMillion;
        var outputRate = longPrompt
            ? price.LongPromptOutputPerMillion ?? price.OutputPerMillion
            : price.OutputPerMillion;
        var scale = longPrompt && price.InputPerMillion > 0
            ? inputRate / price.InputPerMillion
            : 1m;
        var cost =
            (Math.Max(0, inputTokens) * inputRate
             + Math.Max(0, outputTokens) * outputRate
             + Math.Max(0, cacheWrite5mTokens) * price.CacheWrite5mPerMillion * scale
             + Math.Max(0, cacheWrite1hTokens) * price.CacheWrite1hPerMillion * scale
             + Math.Max(0, cacheReadTokens) * price.CacheReadPerMillion * scale)
            / 1_000_000m;
        // Fable/Mythos 5.2 Fast input/output are 2x Standard and prompt-cache
        // multipliers stack on those rates (pricing docs, 2026-11-20).
        var tokenCost = string.Equals(speed, "fast", StringComparison.OrdinalIgnoreCase)
               && (price.Family == "opus"
                   || NormalizeModel(model) is "claude-fable-5-2" or "claude-mythos-5-2")
            ? cost * 2m
            : cost;
        return tokenCost + Math.Max(0L, webSearchRequests) * WebSearchUsdPerRequest;
    }

    /// <summary>
    /// The share of a request's API-equivalent cost that its cache reads make
    /// up. Fast mode scales every part alike, so it does not change the share.
    /// </summary>
    public static decimal CacheReadShare(
        string? model,
        long inputTokens,
        long outputTokens,
        long cacheWrite5mTokens,
        long cacheWrite1hTokens,
        long cacheReadTokens)
    {
        if (cacheReadTokens <= 0
            || !TryGetPrice(model, out var price)
            || Estimate(model, inputTokens, outputTokens, cacheWrite5mTokens, cacheWrite1hTokens, cacheReadTokens)
                is not { } total
            || total <= 0)
        {
            return 0;
        }

        var promptTokens = Math.Max(0, inputTokens)
            + Math.Max(0, cacheWrite5mTokens)
            + Math.Max(0, cacheWrite1hTokens)
            + cacheReadTokens;
        var scale = price.LongPromptThresholdTokens > 0
                    && promptTokens > price.LongPromptThresholdTokens
                    && price.InputPerMillion > 0
            ? (price.LongPromptInputPerMillion ?? price.InputPerMillion) / price.InputPerMillion
            : 1m;
        return Math.Min(1m, cacheReadTokens * price.CacheReadPerMillion * scale / 1_000_000m / total);
    }
}
