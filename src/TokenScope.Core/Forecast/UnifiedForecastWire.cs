using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using TokenScope.Core.Accounting;
using TokenScope.Core.ClaudeCode;

namespace TokenScope.Core.Forecast;

/// <summary>
/// Canonical constants and structural validators for the sanitized r47 v4 unified forecast wire protocol.
/// Every wire enum, provider name, slot, figure ID, basis code, and error code is restricted to an explicit allowlist.
/// </summary>
public static class UnifiedForecastWireContract
{
    public const int SchemaVersion = UnifiedForecastContract.SchemaVersion;
    public const string MethodVersion = UnifiedForecastContract.MethodVersion;
    public const string SharingExclusiveScenarios = "exclusive_scenarios";

    // IEEE-754 Number.MAX_SAFE_INTEGER (2^53 - 1) for safe JavaScript JSON integer interop.
    public const long MaxSafeJsonInteger = 9_007_199_254_740_991L;

    public const string ProviderOpenAi = "openai";
    public const string ProviderClaude = "claude";
    public const string ProviderGoogle = "google";

    public const string TierT1 = "T1";
    public const string TierT2 = "T2";
    public const string TierT3 = "T3";
    public const string TierT4 = "T4";

    public const string PriceTierExactOfficial = "exact_official";
    public const string PriceTierFamilyPrior = "family_prior";
    public const string PriceTierUnlistedPrior = "unlisted_prior";

    public const string BasisRegimeChange = "regime_change";
    public const string BasisPendingChange = "pending_change";
    public const string BasisFamilyPrior = "family_prior";
    public const string BasisUnlistedPrior = "unlisted_prior";
    public const string BasisPriorCarried = "prior_carried";
    public const string BasisFirstSpan = "first_span";
    public const string BasisCalibratedRatio = "calibrated_ratio";
    public const string BasisCalibrated = "calibrated";
    public const string BasisPoolExtrapolated = "pool_extrapolated";

    public const string ReasonNoVerifiedReadings = "no_verified_readings";
    public const string ReasonInsufficientInitialEvidence = "insufficient_initial_evidence";
    public const string ReasonUnmatched = "unmatched";

    public const string SlotCurrent = "current";
    public const string SlotPersonal = "personal";
    public const string SlotSchool = "school";
    public const string SlotSelected = "selected";
    public const string SlotGooglePrimary = "google";

    public const string ErrorInvalidQuery = "invalid_query";
    public const string ErrorForecastDisabled = "forecast_disabled";
    public const string ErrorScopeChanged = "scope_changed";
    public const string ErrorForecastUnavailable = "forecast_unavailable";

    public static IReadOnlyList<string> CanonicalProviders { get; } =
        [ProviderOpenAi, ProviderClaude, ProviderGoogle];

    public static IReadOnlyList<string> AllConfidenceTiers { get; } =
        [TierT1, TierT2, TierT3, TierT4];

    public static IReadOnlyList<string> AllPriceTiers { get; } =
        [PriceTierExactOfficial, PriceTierFamilyPrior, PriceTierUnlistedPrior];

    public static IReadOnlyList<string> AllBasisCodes { get; } =
    [
        BasisRegimeChange,
        BasisPendingChange,
        BasisFamilyPrior,
        BasisUnlistedPrior,
        BasisPriorCarried,
        BasisFirstSpan,
        BasisCalibratedRatio,
        BasisCalibrated,
        BasisPoolExtrapolated
    ];

    public static IReadOnlyList<string> AllUnavailableReasons { get; } =
    [
        ReasonNoVerifiedReadings,
        ReasonInsufficientInitialEvidence,
        ReasonUnmatched
    ];

    public static IReadOnlyList<string> AllErrorCodes { get; } =
    [
        ErrorInvalidQuery,
        ErrorForecastDisabled,
        ErrorScopeChanged,
        ErrorForecastUnavailable
    ];

    public static bool IsCanonicalProvider(string? provider) =>
        provider is ProviderOpenAi or ProviderClaude or ProviderGoogle;

    public static bool IsValidConfidenceTier(string? tier) =>
        tier is TierT1 or TierT2 or TierT3 or TierT4;

    public static bool IsValidPriceTier(string? priceTier) =>
        priceTier is PriceTierExactOfficial or PriceTierFamilyPrior or PriceTierUnlistedPrior;

    public static bool IsValidBasisCode(string? basisCode) =>
        basisCode is BasisRegimeChange
            or BasisPendingChange
            or BasisFamilyPrior
            or BasisUnlistedPrior
            or BasisPriorCarried
            or BasisFirstSpan
            or BasisCalibratedRatio
            or BasisCalibrated
            or BasisPoolExtrapolated;

    public static bool IsValidUnavailableReason(string? reason) =>
        reason is ReasonNoVerifiedReadings or ReasonInsufficientInitialEvidence or ReasonUnmatched;

    public static bool IsValidErrorCode(string? errorCode) =>
        errorCode is ErrorInvalidQuery
            or ErrorForecastDisabled
            or ErrorScopeChanged
            or ErrorForecastUnavailable;

    public static bool IsValidGoogleSlot(string? slot)
    {
        if (string.IsNullOrEmpty(slot))
            return false;
        if (string.Equals(slot, SlotGooglePrimary, StringComparison.Ordinal))
            return true;
        const string prefix = "google-";
        if (!slot.StartsWith(prefix, StringComparison.Ordinal) || slot.Length <= prefix.Length)
            return false;
        var suffix = slot.AsSpan(prefix.Length);
        // Reject leading zeros and "google-0" / "google-1" to match unified-forecast.js GOOGLE_SLOT_PATTERN.
        if (suffix[0] == '0')
            return false;
        if (suffix.Length == 1 && suffix[0] == '1')
            return false;
        for (int i = 0; i < suffix.Length; i++)
        {
            if (!char.IsAsciiDigit(suffix[i]))
                return false;
        }
        return suffix.Length <= 6;
    }

    public static bool IsValidSlot(string? slot) =>
        slot is SlotCurrent or SlotPersonal or SlotSchool or SlotSelected
        || IsValidGoogleSlot(slot);

    public static bool IsValidSlotForProvider(string? slot, string? provider) =>
        provider switch
        {
            ProviderOpenAi => string.Equals(slot, SlotCurrent, StringComparison.Ordinal),
            ProviderClaude => slot is SlotPersonal or SlotSchool or SlotSelected,
            ProviderGoogle => IsValidGoogleSlot(slot),
            _ => false
        };

    public static bool IsControlledFigureIdForSlot(string? figureId, string? slot)
    {
        if (string.IsNullOrEmpty(figureId) || figureId.Length > 64 || string.IsNullOrEmpty(slot) || !IsValidSlot(slot))
            return false;

        if (string.Equals(slot, SlotCurrent, StringComparison.Ordinal))
        {
            const string prefix = "openai.";
            return figureId.StartsWith(prefix, StringComparison.Ordinal)
                && IsValidWindowTag(figureId.AsSpan(prefix.Length));
        }

        if (slot is SlotPersonal or SlotSchool or SlotSelected)
        {
            string prefix = $"claude.{slot}.";
            if (!figureId.StartsWith(prefix, StringComparison.Ordinal))
                return false;
            var rest = figureId.AsSpan(prefix.Length);
            int dot = rest.IndexOf('.');
            if (dot < 0)
                return IsValidWindowTag(rest);
            var windowPart = rest[..dot];
            var scopePart = rest[(dot + 1)..];
            return IsValidWindowTag(windowPart) && IsValidClaudeScopeToken(scopePart);
        }

        if (IsValidGoogleSlot(slot))
        {
            string prefix = $"{slot}.gemini.";
            return figureId.StartsWith(prefix, StringComparison.Ordinal)
                && IsValidWindowTag(figureId.AsSpan(prefix.Length));
        }

        return false;
    }

    internal static bool IsValidWindowTag(ReadOnlySpan<char> tag)
    {
        if (tag.Length < 2 || tag.Length > 7)
            return false;
        char unit = tag[^1];
        if (unit is not ('h' or 'd' or 'm'))
            return false;
        var digits = tag[..^1];
        if (digits[0] == '0')
            return false;
        for (int i = 0; i < digits.Length; i++)
        {
            if (!char.IsAsciiDigit(digits[i]))
                return false;
        }
        return true;
    }

    internal static bool IsValidClaudeScopeToken(ReadOnlySpan<char> token)
    {
        if (token.Length is < 4 or > 32)
            return false;

        var work = token;
        if (work.StartsWith("scoped-".AsSpan(), StringComparison.Ordinal))
            work = work["scoped-".Length..];

        if (work.Length == 0)
            return false;

        // First hyphen segment must be an allowlisted public Claude model family.
        int dash = work.IndexOf('-');
        var family = dash < 0 ? work : work[..dash];
        if (!IsPublicClaudeFamily(family))
            return false;

        if (dash < 0)
            return true;

        // Optional trailing version segments such as "-5" or "-5-2" (at most 2 short numeric segments).
        var tail = work[(dash + 1)..];
        if (tail.Length == 0 || tail[^1] == '-')
            return false;

        int segmentCount = 0;
        while (tail.Length > 0)
        {
            segmentCount++;
            if (segmentCount > 2)
                return false;
            int nextDash = tail.IndexOf('-');
            var seg = nextDash < 0 ? tail : tail[..nextDash];
            if (seg.Length is 0 or > 2)
                return false;
            for (int i = 0; i < seg.Length; i++)
            {
                if (!char.IsAsciiDigit(seg[i]))
                    return false;
            }
            if (nextDash < 0)
                break;
            tail = tail[(nextDash + 1)..];
            if (tail.Length == 0)
                return false;
        }

        return true;
    }

    internal static bool IsPublicClaudeFamily(ReadOnlySpan<char> family) =>
        family.SequenceEqual("opus".AsSpan())
        || family.SequenceEqual("sonnet".AsSpan())
        || family.SequenceEqual("haiku".AsSpan())
        || family.SequenceEqual("fable".AsSpan())
        || family.SequenceEqual("mythos".AsSpan());
}

/// <summary>
/// Explicit, self-contained JSON serialization options for v4 unified forecast wire DTOs.
/// Uses camelCase, Never-ignore nulls, strict numeric handling, and UTC 'Z' timestamps without
/// altering or depending on global ASP.NET Core serializer settings.
/// </summary>
public static class UnifiedForecastWireJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            PropertyNameCaseInsensitive = false,
            WriteIndented = false,
            NumberHandling = JsonNumberHandling.Strict
        };
        options.Converters.Add(new UtcDateTimeOffsetJsonConverter());
        return options;
    }

    private sealed class UtcDateTimeOffsetJsonConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException("Expected an ISO-8601 UTC timestamp string.");
            return reader.GetDateTimeOffset().ToUniversalTime();
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
        {
            var utc = value.ToUniversalTime();
            string formatted = utc.Ticks % TimeSpan.TicksPerSecond == 0
                ? utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
                : utc.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
            writer.WriteStringValue(formatted);
        }
    }
}

/// <summary>
/// Sanitized full-round API-equivalent USD 90% interval on the v4 wire contract.
/// Guarantees finite ordered bounds: 0 <= Low90 <= Value <= High90.
/// </summary>
public sealed record UnifiedForecastWireInterval
{
    [JsonPropertyName("value")]
    public decimal Value { get; }

    [JsonPropertyName("low90")]
    public decimal Low90 { get; }

    [JsonPropertyName("high90")]
    public decimal High90 { get; }

    [JsonConstructor]
    public UnifiedForecastWireInterval(decimal value, decimal low90, decimal high90)
    {
        if (low90 < 0m)
            throw new ArgumentOutOfRangeException(nameof(low90), "low90 must be non-negative.");
        if (value < low90)
            throw new ArgumentOutOfRangeException(nameof(value), "value must be greater than or equal to low90.");
        if (high90 < value)
            throw new ArgumentOutOfRangeException(nameof(high90), "high90 must be greater than or equal to value.");

        Value = value;
        Low90 = low90;
        High90 = high90;
    }

    public static UnifiedForecastWireInterval FromDoubles(double value, double low90, double high90)
    {
        if (!double.IsFinite(value))
            throw new ArgumentOutOfRangeException(nameof(value), "value must be finite.");
        if (!double.IsFinite(low90))
            throw new ArgumentOutOfRangeException(nameof(low90), "low90 must be finite.");
        if (!double.IsFinite(high90))
            throw new ArgumentOutOfRangeException(nameof(high90), "high90 must be finite.");
        if (low90 < 0.0 || value < low90 || high90 < value)
            throw new ArgumentOutOfRangeException(nameof(value), "Interval must satisfy 0 <= low90 <= value <= high90.");
        if (high90 > (double)decimal.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(high90), "high90 exceeds decimal range.");

        return new UnifiedForecastWireInterval((decimal)value, (decimal)low90, (decimal)high90);
    }
}

/// <summary>
/// Sanitized per-model forecast row on the v4 wire contract.
/// Never carries raw BasisNote, account handles, plan IDs, or private model identifiers.
/// </summary>
public sealed record UnifiedForecastWireModel
{
    [JsonPropertyName("modelId")]
    public string ModelId { get; }

    [JsonPropertyName("confidenceTier")]
    public string ConfidenceTier { get; }

    [JsonPropertyName("priceTier")]
    public string PriceTier { get; }

    [JsonPropertyName("multiplierBeta")]
    public double MultiplierBeta { get; }

    [JsonPropertyName("roundUsd")]
    public UnifiedForecastWireInterval RoundUsd { get; }

    [JsonPropertyName("leftUsd")]
    public decimal LeftUsd { get; }

    [JsonPropertyName("usdPerMillion")]
    public decimal UsdPerMillion { get; }

    [JsonPropertyName("roundTokens")]
    public long RoundTokens { get; }

    [JsonPropertyName("leftTokens")]
    public long LeftTokens { get; }

    [JsonPropertyName("relativeHalfWidth90")]
    public double RelativeHalfWidth90 { get; }

    [JsonPropertyName("basisCode")]
    public string BasisCode { get; }

    [JsonConstructor]
    public UnifiedForecastWireModel(
        string modelId,
        string confidenceTier,
        string priceTier,
        double multiplierBeta,
        UnifiedForecastWireInterval roundUsd,
        decimal leftUsd,
        decimal usdPerMillion,
        long roundTokens,
        long leftTokens,
        double relativeHalfWidth90,
        string basisCode)
    {
        if (!UnifiedForecastWireProjector.IsWireSafeModelId(modelId))
            throw new ArgumentException("modelId must be a sanitized public model identifier or neutral ordinal.", nameof(modelId));
        if (!UnifiedForecastWireContract.IsValidConfidenceTier(confidenceTier))
            throw new ArgumentException("confidenceTier must be T1, T2, T3, or T4.", nameof(confidenceTier));
        if (!UnifiedForecastWireContract.IsValidPriceTier(priceTier))
            throw new ArgumentException("priceTier must be exact_official, family_prior, or unlisted_prior.", nameof(priceTier));
        if (!double.IsFinite(multiplierBeta) || multiplierBeta <= 0.0)
            throw new ArgumentOutOfRangeException(nameof(multiplierBeta), "multiplierBeta must be finite and positive.");
        ArgumentNullException.ThrowIfNull(roundUsd);
        if (leftUsd < 0m)
            throw new ArgumentOutOfRangeException(nameof(leftUsd), "leftUsd must be non-negative.");
        if (usdPerMillion < 0m)
            throw new ArgumentOutOfRangeException(nameof(usdPerMillion), "usdPerMillion must be non-negative.");
        if (roundTokens < 0L || roundTokens > UnifiedForecastWireContract.MaxSafeJsonInteger)
            throw new ArgumentOutOfRangeException(nameof(roundTokens), "roundTokens must be a safe non-negative integer.");
        if (leftTokens < 0L || leftTokens > roundTokens)
            throw new ArgumentOutOfRangeException(nameof(leftTokens), "leftTokens must be non-negative and <= roundTokens.");
        if (!double.IsFinite(relativeHalfWidth90) || relativeHalfWidth90 < 0.0)
            throw new ArgumentOutOfRangeException(nameof(relativeHalfWidth90), "relativeHalfWidth90 must be finite and non-negative.");
        if (!UnifiedForecastWireContract.IsValidBasisCode(basisCode))
            throw new ArgumentException("basisCode must be one of the fixed wire basis codes.", nameof(basisCode));

        ModelId = modelId;
        ConfidenceTier = confidenceTier;
        PriceTier = priceTier;
        MultiplierBeta = multiplierBeta;
        RoundUsd = roundUsd;
        LeftUsd = leftUsd;
        UsdPerMillion = usdPerMillion;
        RoundTokens = roundTokens;
        LeftTokens = leftTokens;
        RelativeHalfWidth90 = relativeHalfWidth90;
        BasisCode = basisCode;
    }
}

/// <summary>
/// Sanitized pool forecast on the v4 wire contract.
/// Uses controlled FigureId and Slot exclusively; never exposes AccountId, OrgKey, PlanId, PoolKey, PoolLabel, WindowKey, or Regime.
/// </summary>
public sealed record UnifiedForecastWirePool
{
    [JsonPropertyName("figureId")]
    public string FigureId { get; }

    [JsonPropertyName("slot")]
    public string Slot { get; }

    [JsonPropertyName("windowMinutes")]
    public int WindowMinutes { get; }

    [JsonPropertyName("calculatedAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? CalculatedAt { get; init; }

    [JsonPropertyName("observedAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DateTimeOffset? ObservedAt { get; }

    [JsonPropertyName("resetsAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DateTimeOffset? ResetsAt { get; }

    [JsonPropertyName("remainingPercent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public double? RemainingPercent { get; }

    [JsonPropertyName("poolConfidenceTier")]
    public string PoolConfidenceTier { get; }

    [JsonPropertyName("poolRoundUsd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public UnifiedForecastWireInterval? PoolRoundUsd { get; }

    [JsonPropertyName("sharing")]
    public string Sharing { get; }

    [JsonPropertyName("unavailableReason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? UnavailableReason { get; }

    [JsonPropertyName("models")]
    public IReadOnlyList<UnifiedForecastWireModel> Models { get; }

    public UnifiedForecastWirePool(
        string figureId,
        string slot,
        int windowMinutes,
        DateTimeOffset? observedAt,
        DateTimeOffset? resetsAt,
        double? remainingPercent,
        string poolConfidenceTier,
        UnifiedForecastWireInterval? poolRoundUsd,
        string? unavailableReason,
        IReadOnlyList<UnifiedForecastWireModel> models)
        : this(
            figureId,
            slot,
            windowMinutes,
            observedAt,
            resetsAt,
            remainingPercent,
            poolConfidenceTier,
            poolRoundUsd,
            UnifiedForecastWireContract.SharingExclusiveScenarios,
            unavailableReason,
            models)
    {
    }

    [JsonConstructor]
    public UnifiedForecastWirePool(
        string figureId,
        string slot,
        int windowMinutes,
        DateTimeOffset? observedAt,
        DateTimeOffset? resetsAt,
        double? remainingPercent,
        string poolConfidenceTier,
        UnifiedForecastWireInterval? poolRoundUsd,
        string sharing,
        string? unavailableReason,
        IReadOnlyList<UnifiedForecastWireModel> models)
    {
        if (!UnifiedForecastWireContract.IsValidSlot(slot))
            throw new ArgumentException("slot must be a whitelisted display slot.", nameof(slot));
        if (!UnifiedForecastWireContract.IsControlledFigureIdForSlot(figureId, slot))
            throw new ArgumentException("figureId must be a controlled public figure identifier matching slot.", nameof(figureId));
        if (windowMinutes <= 0)
            throw new ArgumentOutOfRangeException(nameof(windowMinutes), "windowMinutes must be positive.");
        if (!UnifiedForecastWireContract.IsValidConfidenceTier(poolConfidenceTier))
            throw new ArgumentException("poolConfidenceTier must be T1, T2, T3, or T4.", nameof(poolConfidenceTier));
        if (!string.Equals(sharing, UnifiedForecastWireContract.SharingExclusiveScenarios, StringComparison.Ordinal))
            throw new ArgumentException("sharing must be exclusive_scenarios.", nameof(sharing));
        ArgumentNullException.ThrowIfNull(models);

        bool isT4 = string.Equals(poolConfidenceTier, UnifiedForecastWireContract.TierT4, StringComparison.Ordinal);
        bool hasObserved = observedAt.HasValue;
        bool hasRemaining = remainingPercent.HasValue;

        if (hasObserved != hasRemaining)
            throw new ArgumentException("observedAt and remainingPercent must both be present or both be null.", nameof(remainingPercent));

        if (remainingPercent is { } remPct && (!double.IsFinite(remPct) || remPct < 0.0 || remPct > 100.0))
            throw new ArgumentOutOfRangeException(nameof(remainingPercent), "remainingPercent must be finite and within [0, 100].");

        if (isT4)
        {
            if (poolRoundUsd is not null)
                throw new ArgumentException("poolRoundUsd must be null for T4 pools.", nameof(poolRoundUsd));
            if (models.Count > 0)
                throw new ArgumentException("models must be empty for T4 pools.", nameof(models));
            if (unavailableReason is not null && !UnifiedForecastWireContract.IsValidUnavailableReason(unavailableReason))
                throw new ArgumentException("unavailableReason must be a whitelisted fixed code or null.", nameof(unavailableReason));
            if (string.Equals(unavailableReason, UnifiedForecastWireContract.ReasonNoVerifiedReadings, StringComparison.Ordinal)
                && (hasObserved || hasRemaining))
            {
                throw new ArgumentException("T4 no_verified_readings must have null observedAt and null remainingPercent.", nameof(remainingPercent));
            }
        }
        else
        {
            if (!hasObserved || !hasRemaining)
                throw new ArgumentException("T1-T3 pools require verified observedAt and remainingPercent.", nameof(observedAt));
            if (unavailableReason is not null)
                throw new ArgumentException("unavailableReason must be null for T1-T3 pools.", nameof(unavailableReason));
        }

        var copiedModels = new UnifiedForecastWireModel[models.Count];
        var seenModelIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < models.Count; i++)
        {
            var model = models[i] ?? throw new ArgumentException("models cannot contain null elements.", nameof(models));
            if (!seenModelIds.Add(model.ModelId))
                throw new ArgumentException($"Duplicate modelId '{model.ModelId}' in pool.", nameof(models));
            copiedModels[i] = model;
        }

        FigureId = figureId;
        Slot = slot;
        WindowMinutes = windowMinutes;
        ObservedAt = observedAt?.ToUniversalTime();
        ResetsAt = resetsAt?.ToUniversalTime();
        RemainingPercent = remainingPercent;
        PoolConfidenceTier = poolConfidenceTier;
        PoolRoundUsd = poolRoundUsd;
        Sharing = sharing;
        UnavailableReason = unavailableReason;
        Models = copiedModels;
    }
}

/// <summary>
/// Top-level sanitized v4 unified forecast HTTP response payload (also nested inside Hero forecasts[]).
/// </summary>
public sealed record UnifiedForecastWireResponse
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; }

    [JsonPropertyName("methodVersion")]
    public string MethodVersion { get; }

    [JsonPropertyName("provider")]
    public string Provider { get; }

    [JsonPropertyName("asOf")]
    public DateTimeOffset AsOf { get; }

    [JsonPropertyName("bootId")]
    public string BootId { get; }

    [JsonPropertyName("scopeEpoch")]
    public long ScopeEpoch { get; }

    [JsonPropertyName("pools")]
    public IReadOnlyList<UnifiedForecastWirePool> Pools { get; }

    public UnifiedForecastWireResponse(
        string provider,
        DateTimeOffset asOf,
        string bootId,
        long scopeEpoch,
        IReadOnlyList<UnifiedForecastWirePool> pools)
        : this(
            UnifiedForecastWireContract.SchemaVersion,
            UnifiedForecastWireContract.MethodVersion,
            provider,
            asOf,
            bootId,
            scopeEpoch,
            pools)
    {
    }

    [JsonConstructor]
    public UnifiedForecastWireResponse(
        int schemaVersion,
        string methodVersion,
        string provider,
        DateTimeOffset asOf,
        string bootId,
        long scopeEpoch,
        IReadOnlyList<UnifiedForecastWirePool> pools)
    {
        if (schemaVersion != UnifiedForecastWireContract.SchemaVersion)
            throw new ArgumentOutOfRangeException(nameof(schemaVersion), $"schemaVersion must be {UnifiedForecastWireContract.SchemaVersion}.");
        if (!string.Equals(methodVersion, UnifiedForecastWireContract.MethodVersion, StringComparison.Ordinal))
            throw new ArgumentException($"methodVersion must be {UnifiedForecastWireContract.MethodVersion}.", nameof(methodVersion));
        if (!UnifiedForecastWireContract.IsCanonicalProvider(provider))
            throw new ArgumentException("provider must be openai, claude, or google.", nameof(provider));
        if (string.IsNullOrWhiteSpace(bootId))
            throw new ArgumentException("bootId must be a non-empty string.", nameof(bootId));
        if (scopeEpoch < 0L || scopeEpoch > UnifiedForecastWireContract.MaxSafeJsonInteger)
            throw new ArgumentOutOfRangeException(nameof(scopeEpoch), "scopeEpoch must be a safe non-negative integer.");
        ArgumentNullException.ThrowIfNull(pools);

        var asOfUtc = asOf.ToUniversalTime();
        var copiedPools = new UnifiedForecastWirePool[pools.Count];
        var seenFigureIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < pools.Count; i++)
        {
            var pool = pools[i] ?? throw new ArgumentException("pools cannot contain null elements.", nameof(pools));
            if (!UnifiedForecastWireContract.IsValidSlotForProvider(pool.Slot, provider))
                throw new ArgumentException($"Pool slot '{pool.Slot}' does not belong to provider '{provider}'.", nameof(pools));
            if (!seenFigureIds.Add(pool.FigureId))
                throw new ArgumentException($"Duplicate figureId '{pool.FigureId}' in response.", nameof(pools));
            if (pool.ObservedAt is { } obs && obs > asOfUtc)
                throw new ArgumentException($"Pool observedAt ({obs:O}) cannot exceed response asOf ({asOfUtc:O}).", nameof(pools));
            copiedPools[i] = pool;
        }

        SchemaVersion = schemaVersion;
        MethodVersion = methodVersion;
        Provider = provider;
        AsOf = asOfUtc;
        BootId = bootId;
        ScopeEpoch = scopeEpoch;
        Pools = copiedPools;
    }
}

/// <summary>
/// Fixed non-leaking error body for v4 unified forecast routes.
/// Serializes strictly as {"error":"invalid_query|forecast_disabled|scope_changed|forecast_unavailable"}.
/// </summary>
public sealed record UnifiedForecastWireError
{
    public static UnifiedForecastWireError InvalidQuery { get; } = new(UnifiedForecastWireContract.ErrorInvalidQuery);
    public static UnifiedForecastWireError ForecastDisabled { get; } = new(UnifiedForecastWireContract.ErrorForecastDisabled);
    public static UnifiedForecastWireError ScopeChanged { get; } = new(UnifiedForecastWireContract.ErrorScopeChanged);
    public static UnifiedForecastWireError ForecastUnavailable { get; } = new(UnifiedForecastWireContract.ErrorForecastUnavailable);

    [JsonPropertyName("error")]
    public string Error { get; }

    [JsonConstructor]
    public UnifiedForecastWireError(string error)
    {
        if (!UnifiedForecastWireContract.IsValidErrorCode(error))
            throw new ArgumentException("error must be one of the 4 fixed v4 error codes.", nameof(error));
        Error = error;
    }

    /// <summary>
    /// Converts any internal exception into the fixed <c>forecast_unavailable</c> wire error
    /// without inspecting or echoing exception messages, file paths, queries, or stack traces.
    /// </summary>
    public static UnifiedForecastWireError FromException(Exception? exception)
    {
        _ = exception;
        return ForecastUnavailable;
    }

    public static UnifiedForecastWireError FromCodeOrDefault(string? code, UnifiedForecastWireError? fallback = null) =>
        code switch
        {
            UnifiedForecastWireContract.ErrorInvalidQuery => InvalidQuery,
            UnifiedForecastWireContract.ErrorForecastDisabled => ForecastDisabled,
            UnifiedForecastWireContract.ErrorScopeChanged => ScopeChanged,
            UnifiedForecastWireContract.ErrorForecastUnavailable => ForecastUnavailable,
            _ => fallback ?? ForecastUnavailable
        };
}

/// <summary>
/// Per-provider rollout policy parsed from <c>TOKENSCOPE_UNIFIED_FORECAST</c>.
/// Empty or unset disables unified v4 for all providers; supports canonical names and aliases
/// (<c>codex</c> -&gt; <c>openai</c>, <c>anthropic</c> -&gt; <c>claude</c>, <c>antigravity</c>/<c>gemini</c> -&gt; <c>google</c>)
/// and fails closed on unknown tokens.
/// </summary>
public sealed class UnifiedForecastRolloutPolicy
{
    public const string EnvironmentVariableName = "TOKENSCOPE_UNIFIED_FORECAST";

    private static readonly char[] TokenSeparators = [',', ';', ' ', '\t', '\r', '\n'];

    public static UnifiedForecastRolloutPolicy Disabled { get; } = new(ImmutableHashSet<string>.Empty);

    public static UnifiedForecastRolloutPolicy AllEnabled { get; } = new(
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            UnifiedForecastWireContract.ProviderOpenAi,
            UnifiedForecastWireContract.ProviderClaude,
            UnifiedForecastWireContract.ProviderGoogle));

    private readonly ImmutableHashSet<string> _enabled;

    private UnifiedForecastRolloutPolicy(ImmutableHashSet<string> enabled)
    {
        _enabled = enabled;
        var ordered = new List<string>(3);
        foreach (var provider in UnifiedForecastWireContract.CanonicalProviders)
        {
            if (_enabled.Contains(provider))
                ordered.Add(provider);
        }
        OrderedEnabledProviders = ordered;
    }

    public IReadOnlySet<string> EnabledProviders => _enabled;

    public IReadOnlyList<string> OrderedEnabledProviders { get; }

    public bool IsAnyEnabled => _enabled.Count > 0;

    public bool IsAllEnabled => _enabled.Count == UnifiedForecastWireContract.CanonicalProviders.Count;

    public bool IsEnabled(string? provider) =>
        UnifiedForecastWireProjector.NormalizePublicProvider(provider) is { } canonical
        && _enabled.Contains(canonical);

    public static UnifiedForecastRolloutPolicy FromEnvironment() =>
        Parse(Environment.GetEnvironmentVariable(EnvironmentVariableName));

    public static UnifiedForecastRolloutPolicy Parse(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
            return Disabled;

        var builder = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        var parts = rawValue.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            if (UnifiedForecastWireProjector.NormalizePublicProvider(parts[i]) is { } canonical)
                builder.Add(canonical);
        }

        if (builder.Count == 0)
            return Disabled;
        if (builder.Count == UnifiedForecastWireContract.CanonicalProviders.Count)
            return AllEnabled;
        return new UnifiedForecastRolloutPolicy(builder.ToImmutable());
    }
}

/// <summary>
/// Binding metadata pairing an in-process <see cref="UnifiedPoolForecast"/> with its controlled display slot
/// and verified reading timestamp for safe projection into <see cref="UnifiedForecastWirePool"/>.
/// </summary>
public sealed record UnifiedForecastPoolProjection(
    UnifiedPoolForecast Pool,
    string Slot,
    DateTimeOffset? ObservedAt,
    string? FigureId = null,
    string? ScopedModelFamily = null,
    double? VerifiedRemainingPercent = null,
    DateTimeOffset? VerifiedResetsAt = null,
    bool HasVerifiedResetsAt = false);

/// <summary>
/// Strict whitelist projector from in-process forecast engine types to sanitized v4 wire DTOs.
/// Never serializes <see cref="UnifiedForecastSnapshot"/> or <see cref="UnifiedPoolForecast"/> directly.
/// </summary>
public static class UnifiedForecastWireProjector
{
    private static readonly HashSet<string> ForbiddenModelSegments = new(StringComparer.Ordinal)
    {
        "acct",
        "account",
        "accounts",
        "user",
        "users",
        "usr",
        "org",
        "orgs",
        "tenant",
        "workspace",
        "ws",
        "project",
        "proj",
        "session",
        "sess",
        "token",
        "secret",
        "key",
        "email",
        "mail",
        "home",
        "local",
        "private",
        "internal",
        "personal",
        "school",
        "device",
        "host",
        "inst",
        "instance",
        "client",
        "customer",
        "cust",
        "uid",
        "uuid",
        "guid",
        "sentinel",
        "canary",
        "debug",
        "path",
        "file",
        "dir",
        "tmp",
        "temp",
        "ft",
        "finetune",
        "custom",
        "deploy",
        "deployment",
        "endpoint"
    };

    private static readonly string[] ForbiddenModelSubstrings =
    [
        "acct",
        "account",
        "user",
        "tenant",
        "workspace",
        "session",
        "secret",
        "email",
        "private",
        "internal",
        "personal",
        "school",
        "instance",
        "customer",
        "sentinel",
        "canary",
        "finetune",
        "deployment",
        "endpoint",
        "token"
    ];

    private static readonly HashSet<string> AllowedGeminiEffortParens = new(StringComparer.OrdinalIgnoreCase)
    {
        "xhigh",
        "high",
        "medium",
        "low",
        "minimal"
    };

    private static readonly DateTimeOffset OfficialOpenAiCardProbeDate =
        new(CodexRateLedger.CheckedOn.Year, CodexRateLedger.CheckedOn.Month, CodexRateLedger.CheckedOn.Day, 0, 0, 0, TimeSpan.Zero);

    // Closed set of confirmed public OpenAI model IDs & aliases outside CodexRateLedger
    // (never constructed via free-form version + family-word combinations).
    private static readonly HashSet<string> ConfirmedOpenAiPublicModels = new(StringComparer.Ordinal)
    {
        "gpt-6.4-astra",
        "gpt-6.4-preview",
        "gpt-7-nova",
        "gpt-5.3-codex-spark",
        "gpt-5.2-codex",
        "gpt-5.1-codex",
        "gpt-5.1-codex-mini",
        "gpt-5.1-codex-max",
        "gpt-5-codex",
        "codex-mini-latest",
        "gpt-5",
        "gpt-5-mini",
        "gpt-5-nano",
        "gpt-5-pro",
        "gpt-5.1",
        "gpt-5.2-pro",
        "gpt-5.4-nano",
        "gpt-5.4-pro",
        "gpt-4o",
        "gpt-4o-mini",
        "gpt-4.1",
        "gpt-4.1-mini",
        "gpt-4.1-nano",
        "gpt-4.5-preview",
        "gpt-4-turbo",
        "gpt-4",
        "chatgpt-4o-latest",
        "o1",
        "o1-mini",
        "o1-pro",
        "o1-preview",
        "o3",
        "o3-mini",
        "o3-pro",
        "o4-mini"
    };

    // Closed set of confirmed public Claude base model IDs outside ClaudeModelPricing.
    private static readonly HashSet<string> ConfirmedClaudePublicModels = new(StringComparer.Ordinal)
    {
        "claude-opus-5-7",
        "claude-3-5-sonnet",
        "claude-3-opus",
        "claude-3-sonnet",
        "claude-3-haiku"
    };

    // Closed set of confirmed public Google Gemini & Gemma base model IDs outside GoogleGeminiRateCard.
    private static readonly HashSet<string> ConfirmedGooglePublicModels = new(StringComparer.Ordinal)
    {
        "gemini-2.5-pro",
        "gemini-2.5-flash",
        "gemini-2.5-flash-lite",
        "gemini-2.0-flash",
        "gemini-2.0-flash-lite",
        "gemini-2.0-pro",
        "gemini-1.5-pro",
        "gemini-1.5-flash",
        "gemini-1.5-flash-8b",
        "gemini-1.0-pro",
        "gemini-4-pro",
        "gemini-4-argon",
        "gemini-argon",
        "gemma-3-27b-it",
        "gemma-3-12b-it",
        "gemma-3-4b-it",
        "gemma-3-1b-it",
        "gemma-2-27b-it",
        "gemma-2-9b-it",
        "gemma-2-2b-it"
    };

    public static string? NormalizePublicProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
            return null;

        return UnifiedRateCardRegistry.NormalizeProvider(provider) switch
        {
            UnifiedForecastWireContract.ProviderOpenAi => UnifiedForecastWireContract.ProviderOpenAi,
            UnifiedForecastWireContract.ProviderClaude => UnifiedForecastWireContract.ProviderClaude,
            UnifiedForecastWireContract.ProviderGoogle => UnifiedForecastWireContract.ProviderGoogle,
            _ => null
        };
    }

    public static string FormatConfidenceTier(ForecastConfidenceTier tier) =>
        tier switch
        {
            ForecastConfidenceTier.T1_Calibrated => UnifiedForecastWireContract.TierT1,
            ForecastConfidenceTier.T2_PoolExtrapolated => UnifiedForecastWireContract.TierT2,
            ForecastConfidenceTier.T3_Adapting => UnifiedForecastWireContract.TierT3,
            ForecastConfidenceTier.T4_OfficialOnly => UnifiedForecastWireContract.TierT4,
            _ => throw new ArgumentOutOfRangeException(nameof(tier), tier, "Unsupported ForecastConfidenceTier.")
        };

    public static string FormatPriceTier(ForecastPriceTier priceTier) =>
        priceTier switch
        {
            ForecastPriceTier.ExactOfficial => UnifiedForecastWireContract.PriceTierExactOfficial,
            ForecastPriceTier.FamilyPrior => UnifiedForecastWireContract.PriceTierFamilyPrior,
            ForecastPriceTier.UnlistedPrior => UnifiedForecastWireContract.PriceTierUnlistedPrior,
            _ => throw new ArgumentOutOfRangeException(nameof(priceTier), priceTier, "Unsupported ForecastPriceTier.")
        };

    public static string FormatGoogleSlot(int oneBasedInstanceIndex)
    {
        if (oneBasedInstanceIndex < 1)
            throw new ArgumentOutOfRangeException(nameof(oneBasedInstanceIndex), "Google slot index must be >= 1.");
        return oneBasedInstanceIndex == 1
            ? UnifiedForecastWireContract.SlotGooglePrimary
            : $"google-{oneBasedInstanceIndex.ToString(CultureInfo.InvariantCulture)}";
    }

    public static string BuildFigureId(
        string provider,
        string slot,
        int windowMinutes,
        string? scopedModelFamily = null)
    {
        var canonicalProvider = NormalizePublicProvider(provider)
            ?? throw new ArgumentException("provider must be openai, claude, or google.", nameof(provider));
        if (!UnifiedForecastWireContract.IsValidSlotForProvider(slot, canonicalProvider))
            throw new ArgumentException($"slot '{slot}' is not allowed for provider '{canonicalProvider}'.", nameof(slot));
        if (windowMinutes <= 0)
            throw new ArgumentOutOfRangeException(nameof(windowMinutes), "windowMinutes must be positive.");

        string windowTag = FormatWindowTag(windowMinutes);

        if (canonicalProvider == UnifiedForecastWireContract.ProviderOpenAi)
        {
            if (!string.IsNullOrWhiteSpace(scopedModelFamily))
                throw new ArgumentException("OpenAI figure IDs do not accept a scoped model family.", nameof(scopedModelFamily));
            return $"openai.{windowTag}";
        }

        if (canonicalProvider == UnifiedForecastWireContract.ProviderClaude)
        {
            string? scopeToken = NormalizeClaudeScopeSuffix(scopedModelFamily);
            return scopeToken is null
                ? $"claude.{slot}.{windowTag}"
                : $"claude.{slot}.{windowTag}.{scopeToken}";
        }

        if (!string.IsNullOrWhiteSpace(scopedModelFamily)
            && !string.Equals(scopedModelFamily.Trim(), "gemini", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Google unified forecast figure IDs only allow the gemini pool family.", nameof(scopedModelFamily));
        }

        return $"{slot}.gemini.{windowTag}";
    }

    /// <summary>
    /// Deterministically maps a <see cref="UnifiedModelForecast"/> (and optional pool <see cref="ForecastRegimeState"/>)
    /// onto the fixed v4 wire <c>basisCode</c> without relying on the frontend to parse Chinese <c>BasisNote</c>.
    /// </summary>
    public static string ResolveBasisCode(UnifiedModelForecast model, ForecastRegimeState? regime = null)
    {
        ArgumentNullException.ThrowIfNull(model);

        if (model.ConfidenceTier == ForecastConfidenceTier.T3_Adapting
            && (regime?.PendingChange ?? (model.BasisNote == UnifiedForecastEngine.PendingChangeNote)))
            return UnifiedForecastWireContract.BasisPendingChange;

        if (regime is not null)
        {
            if (model.ConfidenceTier == ForecastConfidenceTier.T3_Adapting
                && (regime.ChangePointDetected || regime.PriorRejected)
                && regime.ActiveSteps < 4)
            {
                return UnifiedForecastWireContract.BasisRegimeChange;
            }

            if (model.PriceTier == ForecastPriceTier.FamilyPrior)
                return UnifiedForecastWireContract.BasisFamilyPrior;
            if (model.PriceTier == ForecastPriceTier.UnlistedPrior)
                return UnifiedForecastWireContract.BasisUnlistedPrior;

            return model.ConfidenceTier switch
            {
                ForecastConfidenceTier.T1_Calibrated =>
                    double.IsFinite(model.MultiplierBeta) && Math.Abs(model.MultiplierBeta - 1.0) > 0.12
                        ? UnifiedForecastWireContract.BasisCalibratedRatio
                        : UnifiedForecastWireContract.BasisCalibrated,
                ForecastConfidenceTier.T3_Adapting =>
                    regime.PriorCarried
                        ? UnifiedForecastWireContract.BasisPriorCarried
                        : UnifiedForecastWireContract.BasisFirstSpan,
                _ => UnifiedForecastWireContract.BasisPoolExtrapolated
            };
        }

        // Single-argument fallback when no ForecastRegimeState was supplied:
        // uses structured PriceTier / ConfidenceTier / MultiplierBeta first, and only inspects exact
        // internal engine constants for the 3-way T3 ExactOfficial split (never echoing BasisNote).
        if (model.ConfidenceTier == ForecastConfidenceTier.T3_Adapting
            && IsEngineRegimeChangeNote(model.BasisNote))
        {
            return UnifiedForecastWireContract.BasisRegimeChange;
        }

        if (model.PriceTier == ForecastPriceTier.FamilyPrior)
            return UnifiedForecastWireContract.BasisFamilyPrior;
        if (model.PriceTier == ForecastPriceTier.UnlistedPrior)
            return UnifiedForecastWireContract.BasisUnlistedPrior;

        return model.ConfidenceTier switch
        {
            ForecastConfidenceTier.T1_Calibrated =>
                double.IsFinite(model.MultiplierBeta) && Math.Abs(model.MultiplierBeta - 1.0) > 0.12
                    ? UnifiedForecastWireContract.BasisCalibratedRatio
                    : UnifiedForecastWireContract.BasisCalibrated,
            ForecastConfidenceTier.T3_Adapting =>
                IsEnginePriorCarriedNote(model.BasisNote)
                    ? UnifiedForecastWireContract.BasisPriorCarried
                    : UnifiedForecastWireContract.BasisFirstSpan,
            _ => UnifiedForecastWireContract.BasisPoolExtrapolated
        };
    }

    public static string SanitizePublicModelId(string? rawModelId, int fallbackOrdinal = 1) =>
        SanitizePublicModelId(rawModelId, provider: null, fallbackOrdinal);

    /// <summary>
    /// Normalizes a public model identifier and falls back to a neutral ordinal (<c>model-1</c>, <c>model-2</c>, ...)
    /// whenever the raw or normalized value resembles a path, email, account/org handle, hash, HTML, or internal identifier.
    /// </summary>
    public static string SanitizePublicModelId(string? rawModelId, string? provider, int fallbackOrdinal = 1)
    {
        string fallback = FormatNeutralModelId(fallbackOrdinal);
        if (string.IsNullOrWhiteSpace(rawModelId))
            return fallback;

        string trimmed = rawModelId.Trim();
        if (trimmed.Length is < 2 or > 80)
            return fallback;

        string? canonicalProvider = NormalizePublicProvider(provider);
        if (!PassesRawModelSafetyCheck(trimmed, canonicalProvider))
            return fallback;

        string normalized = canonicalProvider is not null
            ? UnifiedRateCardRegistry.NormalizeModel(canonicalProvider, trimmed)
            : NormalizeUnknownProviderModel(trimmed);

        if (!IsSafeNormalizedPublicModelId(normalized, canonicalProvider))
            return fallback;

        return normalized;
    }

    public static UnifiedForecastWireInterval ProjectInterval(ForecastInterval interval)
    {
        ArgumentNullException.ThrowIfNull(interval);
        return new UnifiedForecastWireInterval(interval.Value, interval.Low90, interval.High90);
    }

    public static UnifiedForecastWirePool ProjectPool(
        UnifiedPoolForecast pool,
        string slot,
        DateTimeOffset? observedAt,
        DateTimeOffset asOf,
        string? figureId = null,
        string? scopedModelFamily = null,
        double? verifiedRemainingPercent = null) =>
        ProjectPool(
            new UnifiedForecastPoolProjection(
                pool,
                slot,
                observedAt,
                figureId,
                scopedModelFamily,
                verifiedRemainingPercent),
            asOf);

    public static UnifiedForecastWirePool ProjectPool(
        UnifiedForecastPoolProjection projection,
        DateTimeOffset asOf)
    {
        ArgumentNullException.ThrowIfNull(projection);
        var pool = projection.Pool ?? throw new ArgumentNullException(nameof(projection), "Pool cannot be null.");

        var canonicalProvider = NormalizePublicProvider(pool.Provider)
            ?? throw new ArgumentException("Pool provider must be openai, claude, or google.", nameof(projection));
        if (!UnifiedForecastWireContract.IsValidSlotForProvider(projection.Slot, canonicalProvider))
            throw new ArgumentException($"Slot '{projection.Slot}' is not valid for provider '{canonicalProvider}'.", nameof(projection));

        string resolvedFigureId = projection.FigureId is { Length: > 0 } explicitFigureId
            && !string.IsNullOrWhiteSpace(explicitFigureId)
            ? explicitFigureId
            : BuildFigureId(canonicalProvider, projection.Slot, pool.WindowMinutes, projection.ScopedModelFamily);

        if (!UnifiedForecastWireContract.IsControlledFigureIdForSlot(resolvedFigureId, projection.Slot))
            throw new ArgumentException("Explicit figureId is not a controlled public figure identifier for slot.", nameof(projection));

        var asOfUtc = asOf.ToUniversalTime();
        string poolTier = FormatConfidenceTier(pool.PoolConfidenceTier);

        if (pool.PoolConfidenceTier == ForecastConfidenceTier.T4_OfficialOnly)
        {
            string? wireReason = NormalizeUnavailableReason(pool.UnavailableReason);
            if (string.Equals(wireReason, UnifiedForecastWireContract.ReasonNoVerifiedReadings, StringComparison.Ordinal)
                || projection.ObservedAt is not { } t4ObservedAt)
            {
                // Internal no_verified_readings default (0.0) must never be reported as 0% exhausted on the wire.
                return new UnifiedForecastWirePool(
                    resolvedFigureId,
                    projection.Slot,
                    pool.WindowMinutes,
                    observedAt: null,
                    resetsAt: null,
                    remainingPercent: null,
                    poolConfidenceTier: UnifiedForecastWireContract.TierT4,
                    poolRoundUsd: null,
                    unavailableReason: wireReason,
                    models: []);
            }

            var obsUtc = t4ObservedAt.ToUniversalTime();
            if (obsUtc > asOfUtc)
                throw new ArgumentException($"ObservedAt ({obsUtc:O}) cannot exceed asOf ({asOfUtc:O}).", nameof(projection));

            double remPct = projection.VerifiedRemainingPercent ?? pool.RemainingPercent;
            if (!double.IsFinite(remPct) || remPct < 0.0 || remPct > 100.0)
                throw new ArgumentOutOfRangeException(nameof(projection), "Verified remainingPercent must be finite and within [0, 100].");

            DateTimeOffset? resetsUtc = (projection.HasVerifiedResetsAt ? projection.VerifiedResetsAt : pool.ResetsAt)?.ToUniversalTime();

            return new UnifiedForecastWirePool(
                resolvedFigureId,
                projection.Slot,
                pool.WindowMinutes,
                observedAt: obsUtc,
                resetsAt: resetsUtc,
                remainingPercent: remPct,
                poolConfidenceTier: UnifiedForecastWireContract.TierT4,
                poolRoundUsd: null,
                unavailableReason: wireReason,
                models: []);
        }

        if (projection.ObservedAt is not { } liveObservedAt)
            throw new ArgumentException("T1-T3 pool projections require a verified observedAt timestamp.", nameof(projection));

        var observedUtc = liveObservedAt.ToUniversalTime();
        if (observedUtc > asOfUtc)
            throw new ArgumentException($"ObservedAt ({observedUtc:O}) cannot exceed asOf ({asOfUtc:O}).", nameof(projection));

        double verifiedPercent = projection.VerifiedRemainingPercent ?? pool.RemainingPercent;
        if (!double.IsFinite(verifiedPercent) || verifiedPercent < 0.0 || verifiedPercent > 100.0)
            throw new ArgumentOutOfRangeException(nameof(projection), "remainingPercent must be finite and within [0, 100].");

        DateTimeOffset? poolResetsUtc = (projection.HasVerifiedResetsAt ? projection.VerifiedResetsAt : pool.ResetsAt)?.ToUniversalTime();
        UnifiedForecastWireInterval? poolRoundUsd = pool.PoolRoundUsd is { } pr ? ProjectInterval(pr) : null;

        var sourceModels = pool.Models ?? [];
        var projectedModels = new List<UnifiedForecastWireModel>(sourceModels.Count);
        var seenModelIds = new HashSet<string>(StringComparer.Ordinal);
        int neutralOrdinal = 1;

        for (int i = 0; i < sourceModels.Count; i++)
        {
            var m = sourceModels[i] ?? throw new ArgumentException("Pool models cannot contain null entries.", nameof(projection));
            string sanitizedId = SanitizePublicModelId(m.ModelId, canonicalProvider, neutralOrdinal);
            if (IsNeutralModelId(sanitizedId))
            {
                while (seenModelIds.Contains(sanitizedId))
                {
                    neutralOrdinal++;
                    sanitizedId = FormatNeutralModelId(neutralOrdinal);
                }
                neutralOrdinal++;
            }
            else if (seenModelIds.Contains(sanitizedId))
            {
                throw new ArgumentException($"Duplicate normalized modelId '{sanitizedId}' in pool.", nameof(projection));
            }

            seenModelIds.Add(sanitizedId);

            var roundUsd = ProjectInterval(m.RoundUsd);
            long roundTokens = Math.Clamp(m.RoundTokens, 0L, UnifiedForecastWireContract.MaxSafeJsonInteger);
            long leftTokens = Math.Min(Math.Clamp(m.LeftTokens, 0L, UnifiedForecastWireContract.MaxSafeJsonInteger), roundTokens);

            projectedModels.Add(new UnifiedForecastWireModel(
                modelId: sanitizedId,
                confidenceTier: FormatConfidenceTier(m.ConfidenceTier),
                priceTier: FormatPriceTier(m.PriceTier),
                multiplierBeta: m.MultiplierBeta,
                roundUsd: roundUsd,
                leftUsd: m.LeftUsd,
                usdPerMillion: m.UsdPerMillion,
                roundTokens: roundTokens,
                leftTokens: leftTokens,
                relativeHalfWidth90: m.RelativeHalfWidth90,
                basisCode: ResolveBasisCode(m, pool.Regime)));
        }

        return new UnifiedForecastWirePool(
            resolvedFigureId,
            projection.Slot,
            pool.WindowMinutes,
            observedAt: observedUtc,
            resetsAt: poolResetsUtc,
            remainingPercent: verifiedPercent,
            poolConfidenceTier: poolTier,
            poolRoundUsd: poolRoundUsd,
            unavailableReason: null,
            models: projectedModels);
    }

    public static UnifiedForecastWirePool CreateOfficialOnlyPool(
        string provider,
        string slot,
        int windowMinutes,
        DateTimeOffset asOf,
        DateTimeOffset? observedAt,
        DateTimeOffset? resetsAt,
        double? remainingPercent,
        string? unavailableReason,
        string? figureId = null,
        string? scopedModelFamily = null)
    {
        var canonicalProvider = NormalizePublicProvider(provider)
            ?? throw new ArgumentException("provider must be openai, claude, or google.", nameof(provider));
        if (!UnifiedForecastWireContract.IsValidSlotForProvider(slot, canonicalProvider))
            throw new ArgumentException($"Slot '{slot}' is not valid for provider '{canonicalProvider}'.", nameof(slot));

        string resolvedFigureId = figureId is { Length: > 0 } explicitFigureId
            && !string.IsNullOrWhiteSpace(explicitFigureId)
            ? explicitFigureId
            : BuildFigureId(canonicalProvider, slot, windowMinutes, scopedModelFamily);

        string? wireReason = NormalizeUnavailableReason(unavailableReason);
        if (string.Equals(wireReason, UnifiedForecastWireContract.ReasonNoVerifiedReadings, StringComparison.Ordinal)
            || observedAt is not { } verifiedObservedAt
            || remainingPercent is not { } verifiedRemaining)
        {
            return new UnifiedForecastWirePool(
                resolvedFigureId,
                slot,
                windowMinutes,
                observedAt: null,
                resetsAt: null,
                remainingPercent: null,
                poolConfidenceTier: UnifiedForecastWireContract.TierT4,
                poolRoundUsd: null,
                unavailableReason: wireReason,
                models: []);
        }

        var obsUtc = verifiedObservedAt.ToUniversalTime();
        if (obsUtc > asOf.ToUniversalTime())
            throw new ArgumentException($"ObservedAt ({obsUtc:O}) cannot exceed asOf ({asOf.ToUniversalTime():O}).", nameof(observedAt));

        return new UnifiedForecastWirePool(
            resolvedFigureId,
            slot,
            windowMinutes,
            observedAt: obsUtc,
            resetsAt: resetsAt?.ToUniversalTime(),
            remainingPercent: verifiedRemaining,
            poolConfidenceTier: UnifiedForecastWireContract.TierT4,
            poolRoundUsd: null,
            unavailableReason: wireReason,
            models: []);
    }

    public static UnifiedForecastWireResponse ProjectProvider(
        string provider,
        DateTimeOffset asOf,
        string bootId,
        long scopeEpoch,
        IEnumerable<UnifiedForecastPoolProjection> pools)
    {
        var canonicalProvider = NormalizePublicProvider(provider)
            ?? throw new ArgumentException("provider must be openai, claude, or google.", nameof(provider));
        ArgumentNullException.ThrowIfNull(pools);

        var asOfUtc = asOf.ToUniversalTime();
        var wirePools = new List<UnifiedForecastWirePool>();
        foreach (var item in pools)
        {
            if (item is null)
                throw new ArgumentException("pools cannot contain null projections.", nameof(pools));
            var poolProvider = NormalizePublicProvider(item.Pool?.Provider);
            if (!string.Equals(poolProvider, canonicalProvider, StringComparison.Ordinal))
                throw new ArgumentException($"Pool provider '{poolProvider ?? "(null)"}' does not match response provider '{canonicalProvider}'.", nameof(pools));
            wirePools.Add(ProjectPool(item, asOfUtc));
        }

        return new UnifiedForecastWireResponse(canonicalProvider, asOfUtc, bootId, scopeEpoch, wirePools);
    }

    public static UnifiedForecastWireResponse CreateProviderResponse(
        string provider,
        DateTimeOffset asOf,
        string bootId,
        long scopeEpoch,
        IEnumerable<UnifiedForecastWirePool> pools)
    {
        var canonicalProvider = NormalizePublicProvider(provider)
            ?? throw new ArgumentException("provider must be openai, claude, or google.", nameof(provider));
        ArgumentNullException.ThrowIfNull(pools);

        var wirePools = pools as IReadOnlyList<UnifiedForecastWirePool> ?? [.. pools];
        return new UnifiedForecastWireResponse(canonicalProvider, asOf.ToUniversalTime(), bootId, scopeEpoch, wirePools);
    }

    public static string Serialize(UnifiedForecastWireResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return JsonSerializer.Serialize(response, UnifiedForecastWireJson.Options);
    }

    public static string Serialize(UnifiedForecastWireError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return JsonSerializer.Serialize(error, UnifiedForecastWireJson.Options);
    }

    public static string Serialize(UnifiedForecastWirePool pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        return JsonSerializer.Serialize(pool, UnifiedForecastWireJson.Options);
    }

    public static string Serialize(UnifiedForecastWireModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return JsonSerializer.Serialize(model, UnifiedForecastWireJson.Options);
    }

    public static string Serialize(UnifiedForecastWireInterval interval)
    {
        ArgumentNullException.ThrowIfNull(interval);
        return JsonSerializer.Serialize(interval, UnifiedForecastWireJson.Options);
    }

    public static bool IsWireSafeModelId(string? modelId) =>
        !string.IsNullOrEmpty(modelId)
        && (IsNeutralModelId(modelId) || IsSafeNormalizedPublicModelId(modelId, canonicalProvider: null));

    internal static bool IsNeutralModelId(string? modelId)
    {
        if (string.IsNullOrEmpty(modelId))
            return false;
        const string prefix = "model-";
        if (!modelId.StartsWith(prefix, StringComparison.Ordinal) || modelId.Length <= prefix.Length)
            return false;
        var digits = modelId.AsSpan(prefix.Length);
        if (digits[0] == '0' || digits.Length > 6)
            return false;
        for (int i = 0; i < digits.Length; i++)
        {
            if (!char.IsAsciiDigit(digits[i]))
                return false;
        }
        return true;
    }

    private static string FormatNeutralModelId(int ordinal) =>
        $"model-{Math.Max(1, ordinal).ToString(CultureInfo.InvariantCulture)}";

    private static string FormatWindowTag(int windowMinutes) =>
        windowMinutes % 1440 == 0
            ? $"{(windowMinutes / 1440).ToString(CultureInfo.InvariantCulture)}d"
            : windowMinutes % 60 == 0
                ? $"{(windowMinutes / 60).ToString(CultureInfo.InvariantCulture)}h"
                : $"{windowMinutes.ToString(CultureInfo.InvariantCulture)}m";

    private static string? NormalizeUnavailableReason(string? reason)
    {
        if (reason is null)
            return null;
        string trimmed = reason.Trim();
        if (trimmed.Length == 0)
            return null;
        if (string.Equals(trimmed, UnifiedForecastWireContract.ReasonNoVerifiedReadings, StringComparison.OrdinalIgnoreCase))
            return UnifiedForecastWireContract.ReasonNoVerifiedReadings;
        if (string.Equals(trimmed, UnifiedForecastWireContract.ReasonInsufficientInitialEvidence, StringComparison.OrdinalIgnoreCase))
            return UnifiedForecastWireContract.ReasonInsufficientInitialEvidence;
        if (string.Equals(trimmed, UnifiedForecastWireContract.ReasonUnmatched, StringComparison.OrdinalIgnoreCase))
            return UnifiedForecastWireContract.ReasonUnmatched;

        // Any unexpected internal reason string is collapsed to the fixed safe code to prevent text leakage.
        return UnifiedForecastWireContract.ReasonUnmatched;
    }

    private static string? NormalizeClaudeScopeSuffix(string? scopedModelFamily)
    {
        if (string.IsNullOrWhiteSpace(scopedModelFamily))
            return null;

        string work = scopedModelFamily.Trim().ToLowerInvariant();
        if (work is "five_hour" or "weekly_all" or "all")
            return null;

        bool isScoped = false;
        if (work.StartsWith("weekly_", StringComparison.Ordinal))
            work = work["weekly_".Length..];
        if (work.StartsWith("scoped:", StringComparison.Ordinal))
        {
            isScoped = true;
            work = work["scoped:".Length..];
        }
        else if (work.StartsWith("scoped-", StringComparison.Ordinal))
        {
            isScoped = true;
            work = work["scoped-".Length..];
        }
        if (work.StartsWith("model:", StringComparison.Ordinal))
        {
            isScoped = true;
            work = work["model:".Length..];
        }

        string candidate = isScoped ? $"scoped-{work}" : work;
        if (!UnifiedForecastWireContract.IsValidClaudeScopeToken(candidate))
            throw new ArgumentException("scopedModelFamily is not a controlled public Claude model family.", nameof(scopedModelFamily));
        return candidate;
    }

    private static bool IsEngineRegimeChangeNote(string? note) =>
        note == UnifiedForecastEngine.RegimeChangeNote
        || (!string.IsNullOrEmpty(note) && note.StartsWith("检测到官方额度动态调整", StringComparison.Ordinal));

    private static bool IsEnginePriorCarriedNote(string? note) =>
        !string.IsNullOrEmpty(note) && note.Contains("上轮弱先验", StringComparison.Ordinal);

    private static bool PassesRawModelSafetyCheck(string trimmed, string? canonicalProvider)
    {
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (char.IsControl(c)
                || c is '\\' or '<' or '>' or '"' or '\'' or '`' or ';' or '=' or '?' or '#' or '&' or '%' or '$' or '*' or '|' or '~' or '!' or '{' or '}' or ',')
            {
                return false;
            }
        }

        if (trimmed.Contains("..", StringComparison.Ordinal) || trimmed.Contains("://", StringComparison.Ordinal))
            return false;

        int atIdx = trimmed.IndexOf('@');
        if (atIdx >= 0)
        {
            // Only allow Vertex-style claude-...@YYYYMMDD; reject emails and every other '@' pattern.
            if (canonicalProvider is not (null or UnifiedForecastWireContract.ProviderClaude))
                return false;
            if (!IsVertexClaudeDateStamp(trimmed, atIdx))
                return false;
        }

        int colonIdx = trimmed.IndexOf(':');
        if (colonIdx >= 0)
        {
            // Only allow Bedrock-style claude-...-v1:0; reject drive letters, URIs, and fine-tune IDs (ft:...).
            if (canonicalProvider is not (null or UnifiedForecastWireContract.ProviderClaude))
                return false;
            if (!trimmed.EndsWith("-v1:0", StringComparison.OrdinalIgnoreCase)
                || colonIdx != trimmed.Length - 2
                || !StartsWithClaudePrefix(trimmed))
            {
                return false;
            }
        }

        int slashIdx = trimmed.IndexOf('/');
        if (slashIdx >= 0)
        {
            // Only allow a single leading "models/" prefix for Google models; reject paths.
            if (canonicalProvider is not (null or UnifiedForecastWireContract.ProviderGoogle))
                return false;
            if (!trimmed.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                || trimmed.IndexOf('/', 7) >= 0)
            {
                return false;
            }
        }

        int openBracket = trimmed.IndexOf('[');
        int closeBracket = trimmed.IndexOf(']');
        if (openBracket >= 0 || closeBracket >= 0)
        {
            if (canonicalProvider is not (null or UnifiedForecastWireContract.ProviderClaude))
                return false;
            if (!IsClaudeContextBracketSuffix(trimmed, openBracket, closeBracket))
                return false;
        }

        bool hasSpace = trimmed.IndexOf(' ') >= 0;
        int openParen = trimmed.IndexOf('(');
        int closeParen = trimmed.IndexOf(')');
        if (hasSpace || openParen >= 0 || closeParen >= 0)
        {
            if (canonicalProvider is not (null or UnifiedForecastWireContract.ProviderGoogle))
                return false;
            if (!IsSafeGoogleDisplayName(trimmed, openParen, closeParen))
                return false;
        }

        if (!PassesRawDateSuffixCalendarCheck(trimmed, canonicalProvider))
            return false;

        return true;
    }

    private static bool PassesRawDateSuffixCalendarCheck(string trimmed, string? canonicalProvider)
    {
        if (canonicalProvider is null or UnifiedForecastWireContract.ProviderClaude
            && StartsWithClaudePrefix(trimmed))
        {
            var span = trimmed.AsSpan();
            int bracket = span.IndexOf('[');
            if (bracket > 0)
                span = span[..bracket];
            if (span.EndsWith("-v1:0".AsSpan(), StringComparison.OrdinalIgnoreCase))
                span = span[..^5];
            int atIdx = span.IndexOf('@');
            if (atIdx < 0 && span.Length > 9 && span[^9] == '-' && AllAsciiDigits(span[^8..]))
            {
                if (!IsValidCompactCalendarDate(span[^8..]))
                    return false;
            }
        }

        if (canonicalProvider is null or UnifiedForecastWireContract.ProviderGoogle
            && (trimmed.StartsWith("gemini", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("models/gemini", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("gemma", StringComparison.OrdinalIgnoreCase)))
        {
            var span = trimmed.AsSpan();
            int openParen = span.IndexOf('(');
            if (openParen > 0 && span[^1] == ')')
                span = span[..openParen].TrimEnd();

            if (span.Length > 11
                && span[^11] is '-' or '_' or ' '
                && span[^6] == '-'
                && span[^3] == '-'
                && AllAsciiDigits(span.Slice(span.Length - 10, 4))
                && AllAsciiDigits(span.Slice(span.Length - 5, 2))
                && AllAsciiDigits(span.Slice(span.Length - 2, 2)))
            {
                if (!IsValidIsoCalendarDate(span[^10..]))
                    return false;
            }
            else if (span.Length > 6
                && span[^6] is '-' or '_' or ' '
                && span[^3] == '-'
                && AllAsciiDigits(span.Slice(span.Length - 5, 2))
                && AllAsciiDigits(span.Slice(span.Length - 2, 2)))
            {
                string syntheticLeapDate = $"2024-{span[^5..]}";
                if (!DateOnly.TryParseExact(
                        syntheticLeapDate,
                        "yyyy-MM-dd",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out _))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool AllAsciiDigits(ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            if (!char.IsAsciiDigit(span[i]))
                return false;
        }
        return span.Length > 0;
    }

    private static bool IsValidIsoCalendarDate(ReadOnlySpan<char> isoDate) =>
        DateOnly.TryParseExact(
            isoDate,
            "yyyy-MM-dd".AsSpan(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed)
        && parsed.Year is >= 2020 and <= 2099;

    private static bool IsValidCompactCalendarDate(ReadOnlySpan<char> compactDate) =>
        DateOnly.TryParseExact(
            compactDate,
            "yyyyMMdd".AsSpan(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed)
        && parsed.Year is >= 2020 and <= 2099;

    private static bool StartsWithClaudePrefix(string value) =>
        value.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("anthropic.claude-", StringComparison.OrdinalIgnoreCase);

    private static bool IsVertexClaudeDateStamp(string value, int atIdx)
    {
        if (!StartsWithClaudePrefix(value))
            return false;
        if (value.IndexOf('@', atIdx + 1) >= 0)
            return false;
        var suffix = value.AsSpan(atIdx + 1);
        return suffix.Length == 8 && IsValidCompactCalendarDate(suffix);
    }

    private static bool IsClaudeContextBracketSuffix(string value, int openBracket, int closeBracket)
    {
        if (!StartsWithClaudePrefix(value) || openBracket <= 0 || closeBracket != value.Length - 1 || closeBracket <= openBracket + 2)
            return false;
        if (value.IndexOf('[', openBracket + 1) >= 0)
            return false;
        var inner = value.AsSpan(openBracket + 1, closeBracket - openBracket - 1);
        char unit = char.ToLowerInvariant(inner[^1]);
        if (unit is not ('k' or 'm'))
            return false;
        var digits = inner[..^1];
        if (digits.Length is 0 or > 4)
            return false;
        for (int i = 0; i < digits.Length; i++)
        {
            if (!char.IsAsciiDigit(digits[i]))
                return false;
        }
        return true;
    }

    private static bool IsSafeGoogleDisplayName(string trimmed, int openParen, int closeParen)
    {
        if (!trimmed.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
            return false;

        ReadOnlySpan<char> head = trimmed.AsSpan();
        if (openParen >= 0 || closeParen >= 0)
        {
            if (openParen <= 0 || closeParen != trimmed.Length - 1 || closeParen <= openParen + 1)
                return false;
            if (trimmed.IndexOf('(', openParen + 1) >= 0)
                return false;
            var effort = trimmed.Substring(openParen + 1, closeParen - openParen - 1).Trim();
            if (!AllowedGeminiEffortParens.Contains(effort))
                return false;
            head = trimmed.AsSpan(0, openParen).TrimEnd();
        }

        for (int i = 0; i < head.Length; i++)
        {
            char c = head[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.'))
                return false;
        }

        return head.Length >= 6;
    }

    private static string NormalizeUnknownProviderModel(string trimmed)
    {
        if (StartsWithClaudePrefix(trimmed))
            return UnifiedRateCardRegistry.NormalizeModel(UnifiedForecastWireContract.ProviderClaude, trimmed);
        if (trimmed.StartsWith("models/gemini", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("gemini", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("gemma", StringComparison.OrdinalIgnoreCase))
        {
            return UnifiedRateCardRegistry.NormalizeModel(UnifiedForecastWireContract.ProviderGoogle, trimmed);
        }
        return trimmed.ToLowerInvariant();
    }

    private static bool IsSafeNormalizedPublicModelId(string? normalized, string? canonicalProvider)
    {
        if (string.IsNullOrEmpty(normalized) || normalized.Length is < 2 or > 48)
            return false;

        if (!char.IsAsciiLetterLower(normalized[0]) || !(char.IsAsciiLetterLower(normalized[^1]) || char.IsAsciiDigit(normalized[^1])))
            return false;

        for (int i = 0; i < normalized.Length; i++)
        {
            char c = normalized[i];
            if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '.'))
                return false;
            if (i > 0 && c is '-' or '.' && normalized[i - 1] is '-' or '.')
                return false;
        }

        if (!HasAllowedPublicModelPrefix(normalized, canonicalProvider))
            return false;

        var segments = normalized.Split('-');
        if (segments.Length > 7)
            return false;

        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (seg.Length == 0 || seg.Length > 20)
                return false;
            if (ForbiddenModelSegments.Contains(seg))
                return false;

            for (int j = 0; j < ForbiddenModelSubstrings.Length; j++)
            {
                if (seg.Contains(ForbiddenModelSubstrings[j], StringComparison.Ordinal))
                    return false;
            }

            if (LooksLikeOpaqueIdentifierSegment(seg))
                return false;

            // Check dot-separated sub-segments as well (e.g. "gpt-6.secret").
            if (seg.IndexOf('.') >= 0)
            {
                var dotParts = seg.Split('.');
                for (int d = 0; d < dotParts.Length; d++)
                {
                    if (dotParts[d].Length == 0 || ForbiddenModelSegments.Contains(dotParts[d]))
                        return false;
                }
            }
        }

        return MatchesConfirmedPublicModelId(normalized, segments, canonicalProvider);
    }

    private static bool MatchesConfirmedPublicModelId(
        string normalized,
        string[] segments,
        string? canonicalProvider) =>
        canonicalProvider switch
        {
            UnifiedForecastWireContract.ProviderOpenAi => MatchesConfirmedOpenAiModelId(normalized, segments),
            UnifiedForecastWireContract.ProviderClaude => MatchesConfirmedClaudeModelId(normalized),
            UnifiedForecastWireContract.ProviderGoogle => MatchesConfirmedGoogleModelId(normalized, segments),
            _ => MatchesConfirmedOpenAiModelId(normalized, segments)
                 || MatchesConfirmedClaudeModelId(normalized)
                 || MatchesConfirmedGoogleModelId(normalized, segments)
        };

    private static bool MatchesConfirmedOpenAiModelId(string normalized, string[] segments)
    {
        if (IsOfficialOrConfirmedOpenAiBaseModel(normalized))
            return true;

        // Allow exact pinned real-calendar ISO date snapshots ("<confirmed-base>-YYYY-MM-DD",
        // e.g. "gpt-4o-2024-08-06") strictly over the closed public base model allowlist.
        if (HasValidIsoDateSuffix(segments))
        {
            string baseId = string.Join('-', segments, 0, segments.Length - 3);
            if (IsOfficialOrConfirmedOpenAiBaseModel(baseId))
                return true;
        }

        return false;
    }

    private static bool IsOfficialOrConfirmedOpenAiBaseModel(string modelId) =>
        CodexRateLedger.October.ContainsKey(modelId)
        || CodexRateLedger.August.ContainsKey(modelId)
        || CodexRateLedger.Quote(modelId, OfficialOpenAiCardProbeDate, "pro", "standard").Api is not null
        || ConfirmedOpenAiPublicModels.Contains(modelId);

    private static bool MatchesConfirmedClaudeModelId(string normalized) =>
        ClaudeModelPricing.TryGetPrice(normalized, out _)
        || ConfirmedClaudePublicModels.Contains(normalized);

    private static bool MatchesConfirmedGoogleModelId(string normalized, string[] segments)
    {
        if (IsOfficialOrConfirmedGoogleBaseModel(normalized))
            return true;

        // Allow exact 3-digit Google revision suffix ("-001" .. "-999", e.g. "gemini-2.0-flash-001")
        // strictly over the closed public base model allowlist.
        if (segments.Length >= 4 && IsGoogleNumericRevisionSegment(segments[^1]))
        {
            string baseId = string.Join('-', segments, 0, segments.Length - 1);
            if (IsOfficialOrConfirmedGoogleBaseModel(baseId))
                return true;
        }

        return false;
    }

    private static bool IsOfficialOrConfirmedGoogleBaseModel(string modelId) =>
        GoogleGeminiRateCard.TryGetPrice(modelId, out _)
        || ConfirmedGooglePublicModels.Contains(modelId);

    private static bool HasValidIsoDateSuffix(string[] segments)
    {
        if (segments.Length < 4)
            return false;

        string y = segments[^3];
        string m = segments[^2];
        string d = segments[^1];
        if (y.Length != 4 || m.Length != 2 || d.Length != 2)
            return false;

        string isoDate = $"{y}-{m}-{d}";
        return DateOnly.TryParseExact(
            isoDate,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed)
            && parsed.Year is >= 2020 and <= 2099;
    }

    private static bool IsGoogleNumericRevisionSegment(string segment) =>
        segment.Length == 3
        && char.IsAsciiDigit(segment[0])
        && char.IsAsciiDigit(segment[1])
        && char.IsAsciiDigit(segment[2])
        && !string.Equals(segment, "000", StringComparison.Ordinal);

    private static bool HasAllowedPublicModelPrefix(string normalized, string? canonicalProvider)
    {
        bool isOpenAi = normalized.StartsWith("gpt-", StringComparison.Ordinal)
            || normalized.StartsWith("codex-", StringComparison.Ordinal)
            || normalized.StartsWith("chatgpt-", StringComparison.Ordinal)
            || IsOpenAiOSeries(normalized);
        bool isClaude = normalized.StartsWith("claude-", StringComparison.Ordinal);
        bool isGoogle = normalized.StartsWith("gemini-", StringComparison.Ordinal)
            || normalized.StartsWith("gemma-", StringComparison.Ordinal);

        return canonicalProvider switch
        {
            UnifiedForecastWireContract.ProviderOpenAi => isOpenAi,
            UnifiedForecastWireContract.ProviderClaude => isClaude,
            UnifiedForecastWireContract.ProviderGoogle => isGoogle,
            _ => isOpenAi || isClaude || isGoogle
        };
    }

    private static bool IsOpenAiOSeries(string normalized) =>
        normalized.Length >= 2
        && normalized[0] == 'o'
        && normalized[1] is >= '1' and <= '9'
        && (normalized.Length == 2 || normalized[2] == '-');

    private static bool LooksLikeOpaqueIdentifierSegment(string segment)
    {
        int digitCount = 0;
        int letterCount = 0;
        bool allHex = true;

        for (int i = 0; i < segment.Length; i++)
        {
            char c = segment[i];
            if (char.IsAsciiDigit(c))
            {
                digitCount++;
            }
            else if (char.IsAsciiLetterLower(c))
            {
                letterCount++;
                if (c > 'f')
                    allHex = false;
            }
            else
            {
                allHex = false;
            }
        }

        // Reject long numeric IDs (>= 5 digits, e.g. user IDs or unstripped stamps).
        if (digitCount >= 5)
            return true;

        // Reject mixed alphanumeric opaque tokens with >= 4 digits (e.g. "id1234", "u99887").
        if (letterCount > 0 && digitCount >= 4)
            return true;

        // Reject hex digest fragments (>= 8 hex characters containing at least 2 digits).
        if (segment.Length >= 8 && allHex && digitCount >= 2)
            return true;

        return false;
    }
}
