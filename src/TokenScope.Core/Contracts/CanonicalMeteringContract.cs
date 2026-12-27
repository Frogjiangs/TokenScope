namespace TokenScope.Core.Contracts;

/// <summary>
/// Names the additive, shadow-only canonical metering contract. Epoch 1 remains
/// the active accounting epoch until a separately audited shadow cutover.
/// </summary>
public static class CanonicalMeteringContract
{
    public const string ContractId = "tokenscope-canonical-metering-v3";
    public const int ShadowQualityEpoch = 2;
}
