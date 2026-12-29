namespace TokenScope.Core.Forecast;

/// <summary>
/// Standardized official quota observation emitted by any provider adapter.
/// </summary>
public readonly record struct UnifiedReading(
    DateTimeOffset At,
    double UsedPercent,
    DateTimeOffset? ResetAt,
    double Step,
    string Rounding,
    string PlanId,
    string AccountId,
    bool HasConflict = false,
    bool IsGapBefore = false,
    DateTimeOffset? AvailableAt = null);

/// <summary>
/// Standardized local model invocation with disaggregated token counts.
/// When <see cref="SideChargeUsd"/> is non-null, the row represents a settled side-charge
/// adjustment (e.g., Claude cost-state side-call delta) rather than a main-line token turn.
/// </summary>
public readonly record struct UnifiedCall(
    DateTimeOffset At,
    string Provider,
    string ModelId,
    string Tier,
    long FreshInput,
    long CachedInput,
    long CacheWrite5m,
    long CacheWrite1h,
    long OutputTokens,
    long WebSearchRequests = 0,
    DateTimeOffset? AvailableAt = null,
    decimal? SideChargeUsd = null)
{
    public long TotalTokens
    {
        get
        {
            decimal sum = (decimal)Math.Max(0L, FreshInput)
                + Math.Max(0L, CachedInput)
                + Math.Max(0L, CacheWrite5m)
                + Math.Max(0L, CacheWrite1h)
                + Math.Max(0L, OutputTokens);
            return sum >= long.MaxValue ? long.MaxValue : (long)sum;
        }
    }
}

/// <summary>
/// Complete causal input stream for one quota pool of one account.
/// </summary>
public sealed record UnifiedPoolInput(
    string ProviderId,
    string AccountId,
    string PlanId,
    string PoolKey,
    string PoolLabel,
    int WindowMinutes,
    IReadOnlyList<UnifiedReading> Readings,
    IReadOnlyList<UnifiedCall> Calls,
    IReadOnlyList<string> HighlightModelIds,
    double? OverrideRemainingPercent = null);

/// <summary>
/// Minimal provider onboarding contract. Any subscription LLM provider implementing this
/// interface automatically inherits the five-layer Bayesian forecast pipeline.
/// </summary>
public interface IQuotaProviderAdapter
{
    string ProviderId { get; }

    Task<IReadOnlyList<UnifiedPoolInput>> ReadPoolsAsync(
        DateTimeOffset asOf,
        bool live,
        CancellationToken cancellationToken = default);
}
