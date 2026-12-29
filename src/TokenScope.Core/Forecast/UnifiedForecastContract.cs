namespace TokenScope.Core.Forecast;

/// <summary>
/// Source tier of the API-equivalent price card used to normalize calls for forecasting.
/// Accounting ledgers remain strictly explicit-card-only; forecasting layers graceful priors
/// on top so a newly launched model never poisons known models in the same quota span.
/// </summary>
public enum ForecastPriceTier
{
    ExactOfficial,
    FamilyPrior,
    UnlistedPrior
}

/// <summary>
/// Explicit confidence grading for unified quota forecasts (zero defensive blanking).
/// </summary>
public enum ForecastConfidenceTier
{
    T1_Calibrated,
    T2_PoolExtrapolated,
    T3_Adapting,
    T4_OfficialOnly
}

/// <summary>
/// Point estimate with a central 90% interval, marginal over unresolved regimes.
/// </summary>
public sealed record ForecastInterval(
    decimal Value,
    decimal Low90,
    decimal High90);

/// <summary>
/// Online regime-tracking telemetry for a quota pool.
/// </summary>
public sealed record ForecastRegimeState(
    bool ChangePointDetected,
    double ActivePoints,
    int ActiveSteps,
    int ExternalGlitchSteps,
    bool PriorCarried,
    bool PriorRejected)
{
    /// <summary>The latest deviation is unresolved, independent of any older selected change.</summary>
    public bool PendingChange { get; init; }
}

/// <summary>
/// Per-model dynamic quota forecast inside a shared or scoped quota pool.
/// </summary>
public sealed record UnifiedModelForecast(
    string ModelId,
    ForecastConfidenceTier ConfidenceTier,
    ForecastPriceTier PriceTier,
    double MultiplierBeta,
    ForecastInterval RoundUsd,
    decimal LeftUsd,
    decimal UsdPerMillion,
    long RoundTokens,
    long LeftTokens,
    double RelativeHalfWidth90,
    string BasisNote);

/// <summary>
/// Pool-level unified forecast snapshot (shared capacity + per-model breakdown).
/// </summary>
public sealed record UnifiedPoolForecast(
    string Provider,
    string AccountId,
    string PlanId,
    string PoolKey,
    string PoolLabel,
    int WindowMinutes,
    double RemainingPercent,
    DateTimeOffset? ResetsAt,
    ForecastConfidenceTier PoolConfidenceTier,
    ForecastInterval? PoolRoundUsd,
    ForecastRegimeState Regime,
    IReadOnlyList<UnifiedModelForecast> Models,
    string? UnavailableReason = null)
{
    public UnifiedModelForecast? FindModel(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        for (int i = 0; i < Models.Count; i++)
        {
            if (string.Equals(Models[i].ModelId, modelId, StringComparison.OrdinalIgnoreCase))
                return Models[i];
        }
        return null;
    }
}

/// <summary>
/// Top-level unified cross-platform forecast contract (schemaVersion 4, unified-bayesian-v1).
/// </summary>
public sealed record UnifiedForecastSnapshot(
    int SchemaVersion,
    string MethodVersion,
    string Provider,
    DateTimeOffset AsOf,
    IReadOnlyList<UnifiedPoolForecast> Pools);

public static class UnifiedForecastContract
{
    public const int SchemaVersion = 4;
    public const string MethodVersion = "unified-bayesian-v1";
}
