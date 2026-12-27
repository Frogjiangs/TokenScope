namespace TokenScope.Core.Accounting;

public enum RateCardCoverageState
{
    Verified,
    Stale,
    NotYetEffective,
    UnknownModel
}

public sealed record RateCardMetadata(
    string SourceId,
    string SourceUrl,
    string VerificationStatus,
    DateOnly EffectiveOn,
    DateTimeOffset VerifiedAtUtc,
    DateTimeOffset ReviewDueAtUtc,
    string CoveragePolicy,
    IReadOnlyList<string> CoveredModels)
{
    public RateCardCoverageState EvaluateCoverage(
        string? model,
        DateTimeOffset observedAtUtc)
    {
        var normalized = model?.Trim();
        if (string.IsNullOrEmpty(normalized)
            || !CoveredModels.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            return RateCardCoverageState.UnknownModel;
        }

        if (DateOnly.FromDateTime(observedAtUtc.UtcDateTime) < EffectiveOn)
        {
            return RateCardCoverageState.NotYetEffective;
        }

        return observedAtUtc > ReviewDueAtUtc
            ? RateCardCoverageState.Stale
            : RateCardCoverageState.Verified;
    }
}
