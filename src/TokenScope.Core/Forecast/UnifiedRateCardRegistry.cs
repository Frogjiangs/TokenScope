using TokenScope.Core.Accounting;
using TokenScope.Core.ClaudeCode;

namespace TokenScope.Core.Forecast;

/// <summary>
/// Declarative API-equivalent rate entry (USD per 1M tokens) used by the forecast registry.
/// </summary>
public readonly record struct UnifiedRateCardEntry(
    string Family,
    decimal InputPerMillion,
    decimal CachedPerMillion,
    decimal CacheWrite5mPerMillion,
    decimal CacheWrite1hPerMillion,
    decimal OutputPerMillion,
    decimal FastMultiplier = 1m,
    decimal UltraMultiplier = 1m);

/// <summary>
/// Result of pricing one call under the three-tier forecast prior hierarchy.
/// </summary>
public readonly record struct UnifiedPricingQuote(
    decimal ApiUsd,
    ForecastPriceTier Tier,
    double PriorLogSigma,
    string Family,
    decimal InputPerMillion,
    decimal CachedPerMillion,
    decimal CacheWrite5mPerMillion,
    decimal CacheWrite1hPerMillion,
    decimal OutputPerMillion);

/// <summary>
/// Official Google Gemini Global Standard API list-price card (USD per 1M tokens;
/// output includes reasoning/thinking tokens). Decouples Gemini multi-model pricing
/// from hardcoded Neon-only constants.
/// </summary>
public static class GoogleGeminiRateCard
{
    public const string SourceId = "google_gemini_api_list_prices_2026-12";

    private static readonly Dictionary<string, UnifiedRateCardEntry> Cards =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // Standard, flat across context lengths. Implicit cache only, no 5m/1h writes.
            // https://ai.google.dev/gemini-api/docs/pricing and https://ai.google.dev/gemini-api/docs/changelog
            ["gemini-4-carbon"]   = new("carbon",   4.00m, 0.20m,  0m, 0m, 20.00m), // 2026-12-01
            ["gemini-4-hydrogen"] = new("hydrogen", 1.50m, 0.075m, 0m, 0m,  7.50m), // 2026-11-12
            ["gemini-helium"]     = new("helium",   1.50m, 0.075m, 0m, 0m,  7.50m), // 2026-12-18
            ["gemini-4-neon"]     = new("neon",     3.00m, 0.15m,  0m, 0m, 15.00m), // 2026-11-18
            ["gemini-4-flash"] = new("flash", 0.30m, 0.03m,  0.375m,  0.60m,  1.50m),
            ["gemini-3-pro"]   = new("pro",   2.00m, 0.20m,  2.50m,   4.00m, 12.00m),
            ["gemini-3-flash"] = new("flash", 0.25m, 0.025m, 0.3125m, 0.50m,  1.25m),
        };

    public static IReadOnlyDictionary<string, UnifiedRateCardEntry> All => Cards;

    public static string NormalizeModel(string? modelId)
    {
        var raw = (modelId ?? string.Empty).Trim().ToLowerInvariant();
        if (raw.Length == 0) return "gemini-4-neon";
        if (raw.StartsWith("models/", StringComparison.Ordinal))
            raw = raw["models/".Length..];

        // Normalize spaces and underscores to hyphens and collapse consecutive hyphens. What stands in brackets counts
        // like any other ending: the effort of "Gemini 4 Neon (High)" goes below, "(Lite)" is another model.
        if (raw.IndexOfAny([' ', '_', '(', ')']) >= 0)
        {
            raw = string.Join('-', raw.Split([' ', '_', '-', '(', ')'], StringSplitOptions.RemoveEmptyEntries));
        }

        string[] suffixes = ["-xhigh", "-extra-high", "-high", "-medium", "-low", "-minimal", "-thinking", "-tiered", "-preview", "-latest", "-exp"];
        bool changed = true;
        while (changed && raw.Length > 0)
        {
            changed = false;
            foreach (var suffix in suffixes)
            {
                if (raw.EndsWith(suffix, StringComparison.Ordinal))
                {
                    raw = raw[..^suffix.Length];
                    changed = true;
                    break;
                }
            }
            if (!changed && TryStripDateSuffix(raw, out var stripped))
            {
                raw = stripped;
                changed = true;
            }
        }

        return raw switch
        {
            "" or "gemini-neon" => "gemini-4-neon",
            "gemini-carbon" => "gemini-4-carbon",
            "gemini-hydrogen" => "gemini-4-hydrogen",
            "gemini-4-helium" => "gemini-helium",
            _ => raw
        };
    }

    private static bool TryStripDateSuffix(string s, out string stripped)
    {
        // -YYYY-MM-DD (11 chars)
        if (s.Length > 11 && s[^11] == '-' && s[^6] == '-' && s[^3] == '-'
            && AllDigits(s, s.Length - 10, 4) && AllDigits(s, s.Length - 5, 2) && AllDigits(s, s.Length - 2, 2))
        {
            stripped = s[..^11];
            return true;
        }
        // -MM-DD (6 chars)
        if (s.Length > 6 && s[^6] == '-' && s[^3] == '-'
            && AllDigits(s, s.Length - 5, 2) && AllDigits(s, s.Length - 2, 2))
        {
            stripped = s[..^6];
            return true;
        }
        stripped = s;
        return false;
    }

    private static bool AllDigits(string s, int start, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (!char.IsAsciiDigit(s[start + i])) return false;
        }
        return true;
    }

    public static bool TryGetPrice(string? modelId, out UnifiedRateCardEntry entry) =>
        Cards.TryGetValue(NormalizeModel(modelId), out entry);

    internal static bool TryGetPriceAt(string normalizedModel, DateTimeOffset at, out UnifiedRateCardEntry entry)
    {
        // Carbon introductory rates, by UTC day as in the forecast unit quote cache.
        // https://cloud.google.com/vertex-ai/generative-ai/pricing
        if (normalizedModel == "gemini-4-carbon" && at.UtcDateTime is { Year: 2026, Month: 11, Day: >= 10 })
        {
            entry = new("carbon", 2.00m, 0.10m, 0m, 0m, 10.00m);
            return true;
        }
        return Cards.TryGetValue(normalizedModel, out entry);
    }

    public static string FamilyOf(string? modelId)
    {
        var norm = NormalizeModel(modelId);
        if (Cards.TryGetValue(norm, out var entry)) return entry.Family;
        return norm.Contains("neon", StringComparison.Ordinal) ? "neon"
            : norm.Contains("flash", StringComparison.Ordinal) ? "flash"
            : norm.Contains("pro", StringComparison.Ordinal) ? "pro"
            : "other";
    }
}

/// <summary>
/// Cross-platform physical rate-card registry with three-tier prior degradation:
/// Tier 1 exact official card (tau = 0.30) -> Tier 2 same-family prior (tau = 0.65)
/// -> Tier 3 generic prior (tau = 1.40). Accounting remains strictly explicit-only;
/// forecasting never poisons a quota segment when a newly launched model appears.
/// </summary>
public sealed class UnifiedRateCardRegistry
{
    public const double ExactOfficialPriorLogSigma = 0.30;
    public const double FamilyPriorLogSigma = 0.65;
    public const double UnlistedPriorLogSigma = 1.40;

    public static UnifiedRateCardRegistry Default { get; } = new();

    private static readonly Dictionary<string, UnifiedRateCardEntry> OpenAiFamilyPriors =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["astra"] = new("astra", 8.0m, 0.40m, 10.0m, 10.0m, 40.0m, 2m, 6m),
            ["sol"]   = new("sol",   2.0m, 0.10m,  2.5m,  2.5m, 10.0m, 2m, 6m),
            ["terra"] = new("terra", 1.0m, 0.05m, 1.25m, 1.25m,  5.0m, 2.5m, 1m),
            ["luna"]  = new("luna",  0.1m, 0.01m, 0.125m, 0.125m, 0.5m, 2.5m, 1m),
        };

    private static readonly Dictionary<string, UnifiedRateCardEntry> ClaudeFamilyPriors =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["fable"]  = new("fable",  8.0m, 0.20m, 10.0m, 16.0m, 40.0m, 2m),
            ["mythos"] = new("fable",  8.0m, 0.20m, 10.0m, 16.0m, 40.0m, 2m),
            ["opus"]   = new("opus",   4.0m, 0.20m,  5.0m,  8.0m, 20.0m, 2m),
            ["sonnet"] = new("sonnet", 2.0m, 0.10m,  2.5m,  4.0m, 10.0m, 1m),
            ["haiku"]  = new("haiku",  0.5m, 0.05m, 0.625m, 1.0m,  2.5m, 1m),
        };

    private static readonly Dictionary<string, UnifiedRateCardEntry> GoogleFamilyPriors =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["neon"]  = GoogleGeminiRateCard.All["gemini-4-neon"],
            ["pro"]   = GoogleGeminiRateCard.All["gemini-3-pro"],
            ["flash"] = GoogleGeminiRateCard.All["gemini-4-flash"],
        };

    private static readonly UnifiedRateCardEntry GenericPrior =
        new("unknown", 2.50m, 0.15m, 3.125m, 5.00m, 12.50m, 2m, 6m);

    private readonly Dictionary<(string Provider, string ModelId), UnifiedRateCardEntry> _customCards;

    internal bool HasCustomCards => _customCards.Count > 0;

    public UnifiedRateCardRegistry(
        IEnumerable<(string Provider, string ModelId, UnifiedRateCardEntry Entry)>? customCards = null)
    {
        _customCards = new Dictionary<(string, string), UnifiedRateCardEntry>();
        if (customCards is null) return;
        foreach (var (provider, modelId, entry) in customCards)
        {
            var p = NormalizeProvider(provider);
            var m = NormalizeModel(p, modelId);
            if (p.Length > 0 && m.Length > 0)
                _customCards[(p, m)] = entry;
        }
    }

    public static string NormalizeProvider(string? provider) =>
        (provider ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "codex" => "openai",
            "anthropic" => "claude",
            "antigravity" or "gemini" => "google",
            var other => other
        };

    public static string NormalizeModel(string provider, string? modelId)
    {
        var p = NormalizeProvider(provider);
        var raw = (modelId ?? string.Empty).Trim().ToLowerInvariant();
        if (raw.Length == 0) return p == "google" ? "gemini-4-neon" : "(unknown)";
        if (p == "claude") return ClaudeModelPricing.NormalizeModel(raw);
        if (p == "google") return GoogleGeminiRateCard.NormalizeModel(raw);
        return raw;
    }

    public UnifiedPricingQuote Price(UnifiedCall call, string planId = "pro")
    {
        var quote = PriceCore(call, planId);
        return call.SideChargeUsd is { } sideUsd
            ? quote with { ApiUsd = Math.Clamp(sideUsd, 0m, 1_000_000_000m) }
            : quote;
    }

    private UnifiedPricingQuote PriceCore(UnifiedCall call, string planId)
    {
        var provider = NormalizeProvider(call.Provider);
        var norm = NormalizeModel(provider, call.ModelId);
        var tier = (call.Tier ?? "standard").Trim().ToLowerInvariant();
        decimal claudeToolUsd = provider == "claude"
            ? Math.Max(0L, call.WebSearchRequests) * ClaudeModelPricing.WebSearchUsdPerRequest
            : 0m;

        if (_customCards.TryGetValue((provider, norm), out var customEntry))
        {
            return PriceFromCard(customEntry, call, tier, ForecastPriceTier.ExactOfficial, ExactOfficialPriorLogSigma, claudeToolUsd);
        }

        if (provider == "openai")
        {
            var quote = CodexRateLedger.Quote(norm, call.At, planId, tier);
            if (quote.Api is { } api && quote.ApiMultiplier is > 0)
            {
                const long MaxTok = 1_000_000_000_000_000L;
                long fresh = Math.Clamp(call.FreshInput, 0L, MaxTok);
                long cached = Math.Clamp(call.CachedInput, 0L, MaxTok);
                long writes = Math.Clamp(call.CacheWrite5m, 0L, MaxTok) + Math.Clamp(call.CacheWrite1h, 0L, MaxTok);
                long output = Math.Clamp(call.OutputTokens, 0L, MaxTok);
                long totalIn = fresh + cached + writes;
                var usd = quote.ApiEquivalent(totalIn, cached, writes, output) ?? 0m;
                var mult = quote.ApiMultiplier.Value;
                return new UnifiedPricingQuote(
                    usd,
                    ForecastPriceTier.ExactOfficial,
                    ExactOfficialPriorLogSigma,
                    InferOpenAiFamily(norm),
                    api.InputPerMillion * mult,
                    api.CachedInputPerMillion * mult,
                    api.CacheWriteInputPerMillion * mult,
                    api.CacheWriteInputPerMillion * mult,
                    api.OutputPerMillion * mult);
            }

            var fam = InferOpenAiFamily(norm);
            if (OpenAiFamilyPriors.TryGetValue(fam, out var fp))
                return PriceFromCard(fp, call, tier, ForecastPriceTier.FamilyPrior, FamilyPriorLogSigma);
            return PriceFromCard(GenericPrior, call, tier, ForecastPriceTier.UnlistedPrior, UnlistedPriorLogSigma);
        }

        if (provider == "claude")
        {
            if (ClaudeModelPricing.TryGetPrice(norm, out var cp))
            {
                var usd = ClaudeModelPricing.Estimate(
                    norm,
                    call.FreshInput,
                    call.OutputTokens,
                    call.CacheWrite5m,
                    call.CacheWrite1h,
                    call.CachedInput,
                    tier,
                    call.WebSearchRequests) ?? 0m;
                var claudeCanon = ClaudeModelPricing.NormalizeModel(norm);
                var mult = string.Equals(tier, "fast", StringComparison.OrdinalIgnoreCase)
                           && (cp.Family == "opus" || claudeCanon is "claude-fable-5-2" or "claude-mythos-5-2")
                    ? 2m
                    : 1m;
                return new UnifiedPricingQuote(
                    usd,
                    ForecastPriceTier.ExactOfficial,
                    ExactOfficialPriorLogSigma,
                    cp.Family,
                    cp.InputPerMillion * mult,
                    cp.CacheReadPerMillion * mult,
                    cp.CacheWrite5mPerMillion * mult,
                    cp.CacheWrite1hPerMillion * mult,
                    cp.OutputPerMillion * mult);
            }

            var fam = ClaudeModelPricing.FamilyOf(norm);
            if (ClaudeFamilyPriors.TryGetValue(fam, out var fp))
                return PriceFromCard(fp, call, tier, ForecastPriceTier.FamilyPrior, FamilyPriorLogSigma, claudeToolUsd);
            return PriceFromCard(GenericPrior, call, tier, ForecastPriceTier.UnlistedPrior, UnlistedPriorLogSigma, claudeToolUsd);
        }

        if (provider == "google")
        {
            if (GoogleGeminiRateCard.TryGetPriceAt(norm, call.At, out var gp))
                return PriceFromCard(gp, call, tier, ForecastPriceTier.ExactOfficial, ExactOfficialPriorLogSigma);
            var fam = GoogleGeminiRateCard.FamilyOf(norm);
            if (GoogleFamilyPriors.TryGetValue(fam, out var fp))
                return PriceFromCard(fp, call, tier, ForecastPriceTier.FamilyPrior, FamilyPriorLogSigma);
            return PriceFromCard(GenericPrior, call, tier, ForecastPriceTier.UnlistedPrior, UnlistedPriorLogSigma);
        }

        return PriceFromCard(GenericPrior, call, tier, ForecastPriceTier.UnlistedPrior, UnlistedPriorLogSigma);
    }

    public UnifiedPricingQuote UnitQuoteForMix(
        string provider,
        string modelId,
        DateTimeOffset at,
        double freshShare,
        double cachedShare,
        double cw5Share,
        double cw1Share,
        double outShare,
        string planId = "pro",
        string tier = "standard")
    {
        const long Million = 1_000_000;
        long f = Math.Max(0L, (long)Math.Round(freshShare * Million));
        long c = Math.Max(0L, (long)Math.Round(cachedShare * Million));
        long w5 = Math.Max(0L, (long)Math.Round(cw5Share * Million));
        long w1 = Math.Max(0L, (long)Math.Round(cw1Share * Million));
        long o = Math.Max(0L, Million - f - c - w5 - w1);
        _ = outShare;
        return Price(new UnifiedCall(at, provider, modelId, tier, f, c, w5, w1, o), planId);
    }

    private static string InferOpenAiFamily(string norm) =>
        norm.Contains("astra", StringComparison.Ordinal) ? "astra"
        : norm.Contains("sol", StringComparison.Ordinal) ? "sol"
        : norm.Contains("terra", StringComparison.Ordinal) ? "terra"
        : norm.Contains("luna", StringComparison.Ordinal) ? "luna"
        : "other";

    private static UnifiedPricingQuote PriceFromCard(
        UnifiedRateCardEntry e,
        UnifiedCall c,
        string tier,
        ForecastPriceTier pt,
        double sigma,
        decimal extraToolUsd = 0m)
    {
        decimal mult = tier == "ultrafast" ? e.UltraMultiplier
            : tier == "fast" ? e.FastMultiplier
            : 1m;
        decimal usd = (Math.Max(0L, c.FreshInput) * e.InputPerMillion
            + Math.Max(0L, c.CachedInput) * e.CachedPerMillion
            + Math.Max(0L, c.CacheWrite5m) * e.CacheWrite5mPerMillion
            + Math.Max(0L, c.CacheWrite1h) * e.CacheWrite1hPerMillion
            + Math.Max(0L, c.OutputTokens) * e.OutputPerMillion) * mult / 1_000_000m + extraToolUsd;
        return new UnifiedPricingQuote(
            usd,
            pt,
            sigma,
            e.Family,
            e.InputPerMillion * mult,
            e.CachedPerMillion * mult,
            e.CacheWrite5mPerMillion * mult,
            e.CacheWrite1hPerMillion * mult,
            e.OutputPerMillion * mult);
    }
}
