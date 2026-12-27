namespace TokenScope.Core.Accounting;

public sealed record CodexCreditRate(
    decimal InputPerMillion,
    decimal CachedInputPerMillion,
    decimal OutputPerMillion);

/// <summary>
/// Versioned ChatGPT Codex credit rate card. Unknown model identifiers are
/// deliberately left unpriced instead of being guessed as a nearby model.
/// </summary>
public static class CodexCreditRateCard
{
    public const string SourceId = "official_openai_credits_2026-10-24";
    public const string NoPricedSamplesSourceId =
        "official_openai_credits_no_priced_samples_2026-10-24";
    // The former Codex rate card article now redirects to this combined card.
    public const string SourceUrl =
        "https://help.openai.com/en/articles/11481834-chatgpt-rate-card-business-enterpriseedu-credit-based-pricing";

    // Original metadata identifies the historical report version, not today's card.
    private static readonly IReadOnlyDictionary<string, CodexCreditRate> Rates = CodexRateLedger.October;

    public static RateCardMetadata Metadata { get; } = new(
        SourceId,
        SourceUrl,
        "verified_official",
        new DateOnly(2026, 10, 24),
        new DateTimeOffset(2026, 10, 26, 0, 0, 0, TimeSpan.Zero),
        new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero),
        "explicit_model_ids_only",
        Rates.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray());

    public static RateCardCoverageState EvaluateCoverage(
        string? model,
        DateTimeOffset observedAtUtc)
    {
        if (DateOnly.FromDateTime(observedAtUtc.UtcDateTime) >= CodexRateLedger.CheckedOn)
            return CodexRateLedger.Quote(model, observedAtUtc, "pro", "standard").Credits is not null
                ? RateCardCoverageState.Verified : RateCardCoverageState.UnknownModel;
        return Metadata.EvaluateCoverage(model, observedAtUtc);
    }

    public static bool TryGetRate(string? model, out CodexCreditRate rate)
    {
        rate = CodexRateLedger.Quote(model, DateTimeOffset.UtcNow, "pro", "standard").Credits!;
        return rate is not null;
    }

    public static decimal? Estimate(
        string? model,
        long inputTokens,
        long cachedInputTokens,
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

        var rate = CodexRateLedger.Quote(model, at, "pro", "standard").Credits;
        if (rate is null)
        {
            return null;
        }

        var safeInput = Math.Max(0, inputTokens);
        var safeCached = Math.Clamp(cachedInputTokens, 0, safeInput);
        var nonCachedInput = safeInput - safeCached;
        // Codex reports reasoning_output_tokens as a detail subset of
        // output_tokens (total_tokens == input_tokens + output_tokens). Keep the
        // detail parameter for report compatibility, but never bill it twice.
        _ = reasoningOutputTokens;
        var billableOutput = Math.Max(0, outputTokens);
        return (
                nonCachedInput * rate.InputPerMillion
                + safeCached * rate.CachedInputPerMillion
                + billableOutput * rate.OutputPerMillion)
            / 1_000_000m;
    }
}
