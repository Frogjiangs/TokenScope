namespace TokenScope.Core.Harnesses;

/// <summary>
/// Static catalog descriptor for a known or dynamically discovered agent harness.
/// </summary>
public sealed record HarnessDescriptor(
    string HarnessId,
    string DisplayName,
    HarnessSourceTier DefaultSourceTier,
    HarnessDiscoveryKind DefaultDiscoveryKind,
    bool SupportsWsl,
    bool IsWrapperShell,
    bool HasLocalTier1Ledger,
    IReadOnlyList<string> KnownInnerHarnesses)
{
    public string SourceDoctorId => HarnessIds.IsOtlpDynamic(HarnessId)
        ? "otel:" + HarnessId[HarnessIds.OtlpPrefix.Length..]
        : "harness:" + HarnessId;
}

/// <summary>
/// Built-in metadata defaults, Source Doctor optional-source predicates, and dedup role labels
/// for all r48 local, wrapper, and OTLP harnesses.
/// </summary>
public static class HarnessRegistryDefaults
{
    public const string DedupRolePrimary = "primary";
    public const string DedupRoleCorroboratingNative = "corroborating_native";
    public const string DedupRoleOuterAttributed = "outer_attributed";
    public const string DedupRoleEstimatedFallback = "estimated_fallback";

    private static readonly IReadOnlyList<string> EmptyInnerHarnesses = Array.Empty<string>();

    private static readonly IReadOnlyList<string> T3KnownInnerHarnesses =
    [
        HarnessIds.CodexCli,
        HarnessIds.ClaudeCode,
        HarnessIds.Antigravity,
        HarnessIds.OpenCode,
        HarnessIds.GeminiCli
    ];

    public static IReadOnlyDictionary<string, HarnessDescriptor> BuiltinCatalog { get; } =
        BuildBuiltinCatalog();

    public static HarnessDescriptor GetDescriptor(string? harnessId)
    {
        var normalized = HarnessIds.Normalize(harnessId);
        if (BuiltinCatalog.TryGetValue(normalized, out var descriptor))
        {
            return descriptor;
        }

        if (HarnessIds.IsOtlpDynamic(normalized))
        {
            var suffix = normalized[HarnessIds.OtlpPrefix.Length..];
            return new HarnessDescriptor(
                normalized,
                $"OTLP ({suffix})",
                HarnessSourceTier.VerifiedOtlpGenAi,
                HarnessDiscoveryKind.OtlpAuto,
                SupportsWsl: false,
                IsWrapperShell: false,
                HasLocalTier1Ledger: false,
                KnownInnerHarnesses: EmptyInnerHarnesses);
        }

        return new HarnessDescriptor(
            normalized,
            string.Equals(normalized, HarnessIds.Unknown, StringComparison.Ordinal)
                ? "Unknown Harness"
                : normalized,
            HarnessSourceTier.FallbackEstimate,
            HarnessDiscoveryKind.Manual,
            SupportsWsl: false,
            IsWrapperShell: false,
            HasLocalTier1Ledger: false,
            KnownInnerHarnesses: EmptyInnerHarnesses);
    }

    public static string ResolveDisplayName(string? harnessId) =>
        GetDescriptor(harnessId).DisplayName;

    public static bool IsWrapperShell(string? harnessId) =>
        GetDescriptor(harnessId).IsWrapperShell;

    public static bool HasLocalTier1Ledger(string? harnessId) =>
        GetDescriptor(harnessId).HasLocalTier1Ledger;

    /// <summary>
    /// Returns true if a Source Doctor source ID belongs to an optional harness or OTLP extension
    /// (<c>harness:*</c> or <c>otel:*</c>) and therefore must never degrade <c>CoreState</c>.
    /// </summary>
    public static bool IsOptionalSourceId(string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return false;
        }

        return sourceId.StartsWith("harness:", StringComparison.OrdinalIgnoreCase)
            || sourceId.StartsWith("otel:", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNeutralOptionalInstallState(HarnessInstallState state) =>
        state is HarnessInstallState.NotInstalled
            or HarnessInstallState.InstalledIdle
            or HarnessInstallState.Disabled;

    public static string DeriveDedupRole(
        HarnessSourceTier sourceTier,
        bool isWrapperShell,
        bool isCorroboratingActiveTier1)
    {
        if (sourceTier == HarnessSourceTier.FallbackEstimate)
        {
            return DedupRoleEstimatedFallback;
        }

        if (sourceTier == HarnessSourceTier.VerifiedOtlpGenAi && isCorroboratingActiveTier1)
        {
            return DedupRoleCorroboratingNative;
        }

        if (isWrapperShell)
        {
            return DedupRoleOuterAttributed;
        }

        return DedupRolePrimary;
    }

    public static HarnessRegistryEntry CreateOtlpAutoRegistryEntry(
        string harnessId,
        DateTimeOffset observedAtUtc,
        string? metadataJson = null)
    {
        var normalized = HarnessIds.Normalize(harnessId);
        var descriptor = GetDescriptor(normalized);
        return new HarnessRegistryEntry(
            HarnessId: normalized,
            InstanceSlot: "otlp",
            DisplayName: descriptor.DisplayName,
            SourceTier: HarnessSourceTier.VerifiedOtlpGenAi,
            DiscoveryKind: HarnessDiscoveryKind.OtlpAuto,
            InstallState: HarnessInstallState.Active,
            PlatformEnv: HarnessPlatformEnvs.OtlpLoopback,
            WslDistro: null,
            RootLocatorHash: HarnessFingerprints.HashLocator("otlp:127.0.0.1:4319:" + normalized),
            LastProbeAt: observedAtUtc,
            LastActivityAt: observedAtUtc,
            LastErrorCode: null,
            MetadataJson: metadataJson);
    }

    public static DiscoveredHarnessStatus ToDiscoveredStatus(
        HarnessRegistryEntry entry,
        bool isCorroboratingActiveTier1 = false)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var descriptor = GetDescriptor(entry.HarnessId);
        return new DiscoveredHarnessStatus(
            HarnessId: entry.HarnessId,
            InstanceSlot: entry.InstanceSlot,
            DisplayName: string.IsNullOrWhiteSpace(entry.DisplayName) ? descriptor.DisplayName : entry.DisplayName,
            SourceTier: entry.SourceTier,
            DiscoveryKind: entry.DiscoveryKind,
            InstallState: entry.InstallState,
            PlatformEnv: entry.PlatformEnv,
            WslDistro: entry.WslDistro,
            DedupRole: DeriveDedupRole(entry.SourceTier, descriptor.IsWrapperShell, isCorroboratingActiveTier1),
            LastProbeAt: entry.LastProbeAt,
            LastActivityAt: entry.LastActivityAt,
            LastErrorCode: entry.LastErrorCode);
    }

    private static IReadOnlyDictionary<string, HarnessDescriptor> BuildBuiltinCatalog()
    {
        var entries = new HarnessDescriptor[]
        {
            new(HarnessIds.CodexCli, "Codex CLI", HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.Builtin, true, false, true, EmptyInnerHarnesses),
            new(HarnessIds.CodexDesktop, "Codex Desktop", HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.Builtin, false, false, true, EmptyInnerHarnesses),
            new(HarnessIds.CodexIde, "Codex IDE", HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.Builtin, false, false, true, EmptyInnerHarnesses),
            new(HarnessIds.ClaudeCode, "Claude Code", HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.Builtin, true, false, true, EmptyInnerHarnesses),
            new(HarnessIds.ClaudeDesktop, "Claude Desktop", HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.Builtin, false, false, true, EmptyInnerHarnesses),
            new(HarnessIds.T3Code, "T3 Code", HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.Builtin, false, true, false, T3KnownInnerHarnesses),
            new(HarnessIds.Antigravity, "Antigravity", HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.Builtin, false, false, true, EmptyInnerHarnesses),
            new(HarnessIds.OpenCode, "OpenCode", HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.LocalProbe, true, false, true, EmptyInnerHarnesses),
            new(HarnessIds.GeminiCli, "Gemini CLI", HarnessSourceTier.NativeResponseLedger, HarnessDiscoveryKind.LocalProbe, true, false, true, EmptyInnerHarnesses),
            new(HarnessIds.Cursor, "Cursor", HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, true, false, false, EmptyInnerHarnesses),
            new(HarnessIds.Cline, "Cline", HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, true, false, false, EmptyInnerHarnesses),
            new(HarnessIds.RooCode, "Roo Code", HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, true, false, false, EmptyInnerHarnesses),
            new(HarnessIds.Aider, "Aider", HarnessSourceTier.FallbackEstimate, HarnessDiscoveryKind.LocalProbe, true, false, false, EmptyInnerHarnesses),
            new(HarnessIds.ContinueDev, "Continue", HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, true, false, false, EmptyInnerHarnesses),
            new(HarnessIds.Goose, "Goose", HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, true, false, false, EmptyInnerHarnesses),
            new(HarnessIds.Windsurf, "Windsurf", HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, false, false, false, EmptyInnerHarnesses),
            new(HarnessIds.CopilotCli, "Copilot CLI", HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, true, false, false, EmptyInnerHarnesses),
            new(HarnessIds.Zed, "Zed", HarnessSourceTier.WrapperHarnessTurn, HarnessDiscoveryKind.LocalProbe, false, false, false, EmptyInnerHarnesses)
        };

        var map = new Dictionary<string, HarnessDescriptor>(entries.Length, StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            map[entry.HarnessId] = entry;
        }

        return map;
    }
}
