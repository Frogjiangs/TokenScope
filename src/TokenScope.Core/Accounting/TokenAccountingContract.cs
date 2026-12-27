using TokenScope.Core.Contracts;

namespace TokenScope.Core.Accounting;

public static class TokenAccountingContract
{
    public const string ContractId =
        CodexSemanticContract.TokenAccountingContractId;
    public const int HistoryReplayVersion =
        CodexSemanticContract.HistoryReplayContractVersion;
    public const string SupersededExactAuditProvenance =
        "SupersededExactAudit";
    public const string LegacyUnknownAuditProvenance =
        "LegacyUnknown";

    public static string BuildCanonicalExactEligibilitySql(string tokenAlias)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenAlias);
        return
            $"""
            (
                {tokenAlias}.is_baseline = 0
                AND TRIM(COALESCE({tokenAlias}.raw_event_key, '')) <> ''
                AND TRIM(COALESCE({tokenAlias}.logical_event_key, '')) <> ''
                AND {tokenAlias}.token_ordinal IS NOT NULL
                AND {tokenAlias}.token_ordinal >= 0
                AND TRIM(COALESCE(
                    {tokenAlias}.semantic_fingerprint,
                    '')) <> ''
                AND {tokenAlias}.delta_input_tokens IS NOT NULL
                AND {tokenAlias}.delta_cached_input_tokens IS NOT NULL
                AND {tokenAlias}.delta_cache_write_input_tokens IS NOT NULL
                AND {tokenAlias}.delta_output_tokens IS NOT NULL
                AND {tokenAlias}.delta_reasoning_output_tokens IS NOT NULL
                AND {tokenAlias}.delta_total_tokens IS NOT NULL
                AND {tokenAlias}.delta_input_tokens >= 0
                AND {tokenAlias}.delta_cached_input_tokens >= 0
                AND {tokenAlias}.delta_cache_write_input_tokens >= 0
                AND {tokenAlias}.delta_output_tokens >= 0
                AND {tokenAlias}.delta_reasoning_output_tokens >= 0
                AND {tokenAlias}.delta_total_tokens >= 0
                AND {tokenAlias}.provenance = 'LocalExact'
            )
            """;
    }
}
