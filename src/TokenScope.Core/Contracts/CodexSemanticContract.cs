namespace TokenScope.Core.Contracts;

public static class CodexSemanticContract
{
    public const string ContractId = "tokenscope-codex-semantic-v1";
    public const string TokenAccountingContractId =
        "codex-canonical-ordinal-exact-v2";
    public const string TokenOrdinalContractId = "token-envelope-v1";
    public const string LegacyTokenOrdinalContractId = "legacy-unkeyed-v0";
    public const string UntrustedTokenOrdinalContractId = "untrusted";
    public const int HistoryReplayContractVersion = 2;
    public const string SessionIdentityContractId =
        "codex-canonical-session-v2";
    public const string ProjectIdentityContractId =
        "codex-project-identity-v1";
    public const string SessionTitleContractId =
        "codex-visible-title-v1";
}
