namespace TokenScope.Core.Accounting;

public sealed record OpenAiApiStandardRate(
    decimal InputPerMillion,
    decimal CachedInputPerMillion,
    decimal CacheWriteInputPerMillion,
    decimal OutputPerMillion);

/// <summary>
/// Versioned OpenAI API standard base prices. This is intentionally separate
/// from the ChatGPT Codex credit rate card: the result is an API-price
/// equivalent, never a subscription charge or purchased-credit bill.
/// </summary>
public static class OpenAiApiStandardRateCard
{
    public const string SourceId = "official_openai_api_standard_base_2026-08-08";
    public const string SourceUrl = "https://developers.openai.com/api/docs/pricing";

    // Original metadata identifies the historical report version, not today's card.
    private static readonly IReadOnlyDictionary<string, OpenAiApiStandardRate> Rates = CodexRateLedger.August;

    public static RateCardMetadata Metadata { get; } = new(
        SourceId,
        SourceUrl,
        "verified_official",
        new DateOnly(2026, 8, 8),
        new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 9, 9, 0, 0, 0, TimeSpan.Zero),
        "explicit_model_ids_only_standard_api_base_price",
        Rates.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray());

    public static RateCardCoverageState EvaluateCoverage(
        string? model,
        DateTimeOffset observedAtUtc)
    {
        if (DateOnly.FromDateTime(observedAtUtc.UtcDateTime) >= CodexRateLedger.CheckedOn)
            return CodexRateLedger.Quote(model, observedAtUtc, "pro", "standard").Api is not null
                ? RateCardCoverageState.Verified : RateCardCoverageState.UnknownModel;
        return Metadata.EvaluateCoverage(model, observedAtUtc);
    }

    public static bool TryGetRate(string? model, out OpenAiApiStandardRate rate)
    {
        rate = CodexRateLedger.Quote(model, DateTimeOffset.UtcNow, "pro", "standard").Api!;
        return rate is not null;
    }

    public static decimal? Estimate(
        string? model,
        long inputTokens,
        long cachedInputTokens,
        long cacheWriteInputTokens,
        long outputTokens,
        long reasoningOutputTokens,
        DateTimeOffset? observedAtUtc = null)
    {
        var at = observedAtUtc ?? DateTimeOffset.UtcNow;
        if (EvaluateCoverage(model, at)
            is not RateCardCoverageState.Verified)
        {
            return null;
        }

        var rate = CodexRateLedger.Quote(model, at, "pro", "standard").Api;
        if (rate is null)
        {
            return null;
        }

        var safeInput = Math.Max(0, inputTokens);
        var safeCached = Math.Clamp(cachedInputTokens, 0, safeInput);
        var safeCacheWrite = Math.Clamp(
            cacheWriteInputTokens,
            0,
            safeInput - safeCached);
        var regularInput = safeInput - safeCached - safeCacheWrite;
        _ = reasoningOutputTokens;
        var billableOutput = Math.Max(0, outputTokens);
        return (
                regularInput * rate.InputPerMillion
                + safeCached * rate.CachedInputPerMillion
                + safeCacheWrite * rate.CacheWriteInputPerMillion
                + billableOutput * rate.OutputPerMillion)
            / 1_000_000m;
    }
}
