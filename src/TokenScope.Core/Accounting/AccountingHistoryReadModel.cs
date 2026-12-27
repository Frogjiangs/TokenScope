using TokenScope.Core.Domain;

namespace TokenScope.Core.Accounting;

/// <summary>
/// Defines the immutable boundary between exact accounting and conservative
/// historical estimates. Presentation layers may add both views, but must
/// never write estimates back into the exact ledger.
/// </summary>
public static class AccountingHistoryReadModel
{
    public const string ContractId = "tokenscope.accounting-read-model.v1";
    public const string ExactLayer = "exact";
    public const string EstimatedLayer = "estimated";

    public static TokenUsage Add(TokenUsage left, TokenUsage right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return new TokenUsage(
            checked(left.InputTokens + right.InputTokens),
            checked(left.CachedInputTokens + right.CachedInputTokens),
            checked(left.CacheWriteInputTokens + right.CacheWriteInputTokens),
            checked(left.OutputTokens + right.OutputTokens),
            checked(left.ReasoningOutputTokens + right.ReasoningOutputTokens),
            checked(left.ReportedTotalTokens + right.ReportedTotalTokens));
    }

    /// <summary>
    /// Uniformly allocates a non-negative usage total into integer buckets.
    /// Remainders are assigned from the first bucket onward so the result is
    /// deterministic and every component sums back to the source total.
    /// </summary>
    public static IReadOnlyList<TokenUsage> AllocateUniformly(
        TokenUsage total,
        int bucketCount)
    {
        ArgumentNullException.ThrowIfNull(total);
        if (bucketCount <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bucketCount),
                "At least one allocation bucket is required.");
        }

        ValidateNonNegative(total);
        var input = AllocateComponent(total.InputTokens, bucketCount);
        var cached = AllocateComponent(total.CachedInputTokens, bucketCount);
        var cacheWrite = AllocateComponent(
            total.CacheWriteInputTokens,
            bucketCount);
        var output = AllocateComponent(total.OutputTokens, bucketCount);
        var reasoning = AllocateComponent(
            total.ReasoningOutputTokens,
            bucketCount);
        var reportedTotal = AllocateComponent(
            total.ReportedTotalTokens,
            bucketCount);

        var result = new TokenUsage[bucketCount];
        for (var index = 0; index < bucketCount; index++)
        {
            result[index] = new TokenUsage(
                input[index],
                cached[index],
                cacheWrite[index],
                output[index],
                reasoning[index],
                reportedTotal[index]);
        }

        return result;
    }

    private static long[] AllocateComponent(long total, int bucketCount)
    {
        var quotient = total / bucketCount;
        var remainder = total % bucketCount;
        var result = new long[bucketCount];
        for (var index = 0; index < bucketCount; index++)
        {
            result[index] = quotient + (index < remainder ? 1 : 0);
        }

        return result;
    }

    private static void ValidateNonNegative(TokenUsage usage)
    {
        if (usage.InputTokens < 0
            || usage.CachedInputTokens < 0
            || usage.CacheWriteInputTokens < 0
            || usage.OutputTokens < 0
            || usage.ReasoningOutputTokens < 0
            || usage.ReportedTotalTokens < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(usage),
                "Historical accounting allocations cannot contain negative values.");
        }
    }
}
