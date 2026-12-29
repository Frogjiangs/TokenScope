using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TokenScope.Core.Harnesses;

/// <summary>
/// Authoritative evidence tier of a harness telemetry source.
/// Lower numeric value means higher accounting authority during cross-harness deduplication.
/// </summary>
public enum HarnessSourceTier
{
    /// <summary>T1: Per-response native persistent ledger (Codex, Claude Code, Antigravity, OpenCode, Gemini CLI).</summary>
    NativeResponseLedger = 10,

    /// <summary>T2: Verified OTLP GenAI span/log/metric ingested via local loopback receiver.</summary>
    VerifiedOtlpGenAi = 20,

    /// <summary>T3: Orchestrator wrapper or IDE extension turn projection (T3 Code, Cursor, Cline, Roo, Continue, Goose).</summary>
    WrapperHarnessTurn = 30,

    /// <summary>T4: Coarse text history or cost back-calculation fallback (never enters exact totals).</summary>
    FallbackEstimate = 40
}

/// <summary>
/// Orthogonal billing mode dimension describing whether an invocation consumes a subscription quota pool
/// or is metered outside subscription pools.
/// </summary>
public enum BillingMode
{
    Unknown = 0,
    SubscriptionPool = 1,
    ApiMetered = 2,
    FreeTier = 3,
    LocalCompute = 4
}

/// <summary>
/// Exactness classification of a recorded harness usage event.
/// Lower enum values rank higher during deterministic tie-breaking.
/// </summary>
public enum HarnessExactness
{
    Exact = 0,
    Partial = 1,
    Estimated = 2
}

/// <summary>
/// Deterministic deduplication fingerprint level assigned to a harness usage event.
/// </summary>
public enum HarnessDedupLevel
{
    L1Resp = 1,
    L2Turn = 2,
    L3Tuple = 3,
    None = 4
}

/// <summary>
/// Lifecycle accounting state of a persisted harness usage event after cross-harness arbitration.
/// Only <see cref="Active"/> rows contribute to deduplicated token totals.
/// </summary>
public enum HarnessSupersedeState
{
    Active = 0,
    SupersededByHigherTier = 1,
    CorroborationOnly = 2,
    Duplicate = 3,
    Conflict = 4
}

/// <summary>
/// Probe-first installation and runtime activity state of a discovered harness slot.
/// </summary>
public enum HarnessInstallState
{
    NotInstalled = 0,
    InstalledIdle = 1,
    Active = 2,
    Unavailable = 3,
    Disabled = 4
}

/// <summary>
/// Mechanism by which a harness slot was registered or discovered.
/// </summary>
public enum HarnessDiscoveryKind
{
    Builtin = 0,
    LocalProbe = 1,
    WslProbe = 2,
    OtlpAuto = 3,
    Manual = 4
}

/// <summary>
/// Canonical platform environment tags for harness instances and OTLP telemetry.
/// </summary>
public static class HarnessPlatformEnvs
{
    public const string Windows = "windows";
    public const string Wsl = "wsl";
    public const string OtlpLoopback = "otlp_loopback";
    public const string Container = "container";
    public const string Remote = "remote";

    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Windows;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "windows" or "win" or "win32" or "win64" => Windows,
            "wsl" or "wsl2" or "linux" => Wsl,
            "otlp" or "otlp_loopback" or "loopback" => OtlpLoopback,
            "container" or "docker" => Container,
            "remote" or "ssh" => Remote,
            _ => Windows
        };
    }
}

/// <summary>
/// Canonical billing provider identifiers (orthogonal to both model author and driver harness).
/// </summary>
public static class BillingProviderIds
{
    public const string OpenAi = "openai";
    public const string Anthropic = "anthropic";
    public const string Google = "google";
    public const string DeepSeek = "deepseek";
    public const string OpenRouter = "openrouter";
    public const string AwsBedrock = "aws_bedrock";
    public const string GcpVertex = "gcp_vertex";
    public const string AzureOpenAi = "azure_openai";
    public const string GitHubCopilot = "github_copilot";
    public const string XAi = "xai";
    public const string LocalOllama = "local_ollama";
    public const string Custom = "custom";
    public const string Unknown = "unknown";

    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Unknown;
        }

        var value = raw.Trim().ToLowerInvariant();
        return value switch
        {
            "openai" or "open_ai" or "codex" or "chatgpt" => OpenAi,
            "anthropic" or "claude" => Anthropic,
            "google" or "google_genai" or "google-genai" or "gcp.gemini" or "gemini" or "google_ai" or "antigravity" => Google,
            "deepseek" or "deep_seek" => DeepSeek,
            "openrouter" or "open_router" => OpenRouter,
            "aws_bedrock" or "aws.bedrock" or "bedrock" or "amazon_bedrock" => AwsBedrock,
            "gcp_vertex" or "gcp.vertex_ai" or "gcp.vertex" or "vertex" or "vertex_ai" or "vertexai" => GcpVertex,
            "azure_openai" or "azure.openai" or "azure.ai.openai" or "az.ai.inference" or "az.ai.openai" or "azure" => AzureOpenAi,
            "github_copilot" or "github-copilot" or "copilot" => GitHubCopilot,
            "xai" or "x.ai" or "grok" => XAi,
            "local_ollama" or "ollama" or "lmstudio" or "local" => LocalOllama,
            "custom" => Custom,
            "unknown" => Unknown,
            _ => Custom
        };
    }

    /// <summary>
    /// Infers the billing provider from an explicit provider hint first, falling back to model prefix
    /// only when the provider hint is absent or unknown.
    /// </summary>
    public static string Resolve(string? providerRaw, string? modelRaw)
    {
        var normalized = Normalize(providerRaw);
        if (!string.Equals(normalized, Unknown, StringComparison.Ordinal))
        {
            return normalized;
        }

        if (string.IsNullOrWhiteSpace(modelRaw))
        {
            return Unknown;
        }

        var model = modelRaw.Trim().ToLowerInvariant();
        if (model.StartsWith("deepseek", StringComparison.Ordinal))
        {
            return DeepSeek;
        }

        if (model.StartsWith("claude", StringComparison.Ordinal))
        {
            return Anthropic;
        }

        if (model.StartsWith("gemini", StringComparison.Ordinal))
        {
            return Google;
        }

        if (model.StartsWith("gpt-", StringComparison.Ordinal)
            || model.StartsWith("o1", StringComparison.Ordinal)
            || model.StartsWith("o3", StringComparison.Ordinal)
            || model.StartsWith("o4", StringComparison.Ordinal)
            || model.StartsWith("codex", StringComparison.Ordinal))
        {
            return OpenAi;
        }

        if (model.StartsWith("grok", StringComparison.Ordinal))
        {
            return XAi;
        }

        return Unknown;
    }
}

/// <summary>
/// Canonical driver harness identifiers (outer interactive/orchestration shell or inner execution driver).
/// </summary>
public static class HarnessIds
{
    // Built-in core harnesses
    public const string CodexCli = "codex_cli";
    public const string CodexDesktop = "codex_desktop";
    public const string CodexIde = "codex_ide";
    public const string ClaudeCode = "claude_code";
    public const string ClaudeDesktop = "claude_desktop";
    public const string T3Code = "t3_code";
    public const string Antigravity = "antigravity";
    public const string OpenCode = "opencode";

    // r48 local harnesses
    public const string GeminiCli = "gemini_cli";
    public const string Cursor = "cursor";
    public const string Cline = "cline";
    public const string RooCode = "roo_code";
    public const string Aider = "aider";
    public const string ContinueDev = "continue_dev";
    public const string Goose = "goose";
    public const string Windsurf = "windsurf";
    public const string CopilotCli = "copilot_cli";
    public const string Zed = "zed";

    // Zero-code dynamic OTLP prefix ("otlp:<normalized_service_name>")
    public const string OtlpPrefix = "otlp:";
    public const string Unknown = "unknown";

    public static bool IsOtlpDynamic(string? harnessId) =>
        !string.IsNullOrWhiteSpace(harnessId)
        && harnessId.StartsWith(OtlpPrefix, StringComparison.Ordinal);

    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Unknown;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith(OtlpPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var suffix = SanitizeSlug(trimmed[OtlpPrefix.Length..]);
            return string.IsNullOrEmpty(suffix) ? Unknown : OtlpPrefix + suffix;
        }

        var lower = trimmed.ToLowerInvariant();
        return lower switch
        {
            "codex" or "codex_cli" or "codex-cli" or "codex_cli_rs" or "codex_exec" => CodexCli,
            "codex_desktop" or "codex-desktop" or "codex desktop" => CodexDesktop,
            "codex_ide" or "codex-ide" or "codex_vscode" or "codex-vscode" => CodexIde,
            "claude_code" or "claude-code" or "claudeagent" or "claude_agent" or "claude-vscode" or "claude_vscode" => ClaudeCode,
            "claude_desktop" or "claude-desktop" or "claude desktop" => ClaudeDesktop,
            "t3" or "t3_code" or "t3-code" or "t3code" => T3Code,
            "antigravity" or "anti_gravity" or "anti-gravity" or "ag" => Antigravity,
            "opencode" or "open_code" or "open-code" => OpenCode,
            "gemini_cli" or "gemini-cli" or "gemini" => GeminiCli,
            "cursor" or "cursor_ide" or "cursor-ide" => Cursor,
            "cline" or "claude-dev" or "saoudrizwan.claude-dev" => Cline,
            "roo_code" or "roo-code" or "roo_cline" or "roo-cline" or "rooveterinaryinc.roo-cline" => RooCode,
            "aider" or "aider-chat" => Aider,
            "continue" or "continue_dev" or "continue-dev" or "continue.dev" => ContinueDev,
            "goose" or "block-goose" => Goose,
            "windsurf" or "codeium-windsurf" => Windsurf,
            "copilot_cli" or "copilot-cli" or "github-copilot-cli" => CopilotCli,
            "zed" or "zed-editor" => Zed,
            "unknown" => Unknown,
            _ => SanitizeSlug(lower) is { Length: > 0 } slug ? slug : Unknown
        };
    }

    /// <summary>
    /// Resolves a canonical harness identifier from OTLP resource attributes (<c>harness.name</c>,
    /// <c>tokenscope.harness</c>, or <c>service.name</c>). Known harnesses map to their canonical ID;
    /// unknown services map to <c>otlp:&lt;slug&gt;</c>.
    /// </summary>
    public static string FromOtlpService(string? serviceName, string? explicitHarness = null)
    {
        var candidate = !string.IsNullOrWhiteSpace(explicitHarness) ? explicitHarness : serviceName;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return Unknown;
        }

        if (candidate.Trim().StartsWith(OtlpPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return Normalize(candidate);
        }

        if (TryMapKnownBuiltin(candidate, out var known))
        {
            return known;
        }

        var slug = SanitizeSlug(candidate);
        return string.IsNullOrEmpty(slug) ? Unknown : OtlpPrefix + slug;
    }

    public static string FromCodexOriginator(string? originator)
    {
        if (string.IsNullOrWhiteSpace(originator))
        {
            return CodexCli;
        }

        var value = originator.Trim().ToLowerInvariant();
        if (value.Contains("desktop", StringComparison.Ordinal))
        {
            return CodexDesktop;
        }

        if (value.Contains("vscode", StringComparison.Ordinal)
            || value.Contains("ide", StringComparison.Ordinal)
            || value.Contains("cursor", StringComparison.Ordinal))
        {
            return CodexIde;
        }

        return CodexCli;
    }

    public static string FromClaudeEntrypoint(string? entrypoint)
    {
        if (string.IsNullOrWhiteSpace(entrypoint))
        {
            return ClaudeCode;
        }

        var value = entrypoint.Trim().ToLowerInvariant();
        if (value.Contains("desktop", StringComparison.Ordinal))
        {
            return ClaudeDesktop;
        }

        return ClaudeCode;
    }

    public static string SanitizeSlug(string? raw, int maxLength = 64)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxLength <= 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(raw.Length, maxLength));
        var previousSeparator = true;
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if (builder.Length >= maxLength)
            {
                break;
            }

            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                builder.Append(ch);
                previousSeparator = false;
            }
            else if ((ch == '_' || ch == '-' || ch == '.' || ch == ' ') && !previousSeparator)
            {
                builder.Append('_');
                previousSeparator = true;
            }
        }

        while (builder.Length > 0 && builder[^1] == '_')
        {
            builder.Length--;
        }

        return builder.ToString();
    }

    private static bool TryMapKnownBuiltin(string raw, out string harnessId)
    {
        var lower = raw.Trim().ToLowerInvariant();
        harnessId = lower switch
        {
            "codex" or "codex_cli" or "codex-cli" or "codex_cli_rs" or "codex_exec" => CodexCli,
            "codex_desktop" or "codex-desktop" or "codex desktop" => CodexDesktop,
            "codex_ide" or "codex-ide" or "codex_vscode" or "codex-vscode" => CodexIde,
            "claude_code" or "claude-code" or "claudeagent" or "claude_agent" or "claude-vscode" or "claude_vscode" => ClaudeCode,
            "claude_desktop" or "claude-desktop" or "claude desktop" => ClaudeDesktop,
            "t3" or "t3_code" or "t3-code" or "t3code" => T3Code,
            "antigravity" or "anti_gravity" or "anti-gravity" => Antigravity,
            "opencode" or "open_code" or "open-code" => OpenCode,
            "gemini_cli" or "gemini-cli" => GeminiCli,
            "cursor" or "cursor_ide" or "cursor-ide" => Cursor,
            "cline" or "claude-dev" or "saoudrizwan.claude-dev" => Cline,
            "roo_code" or "roo-code" or "roo_cline" or "roo-cline" or "rooveterinaryinc.roo-cline" => RooCode,
            "aider" or "aider-chat" => Aider,
            "continue" or "continue_dev" or "continue-dev" or "continue.dev" => ContinueDev,
            "goose" or "block-goose" => Goose,
            "windsurf" or "codeium-windsurf" => Windsurf,
            "copilot_cli" or "copilot-cli" or "github-copilot-cli" => CopilotCli,
            "zed" or "zed-editor" => Zed,
            _ => string.Empty
        };
        return harnessId.Length > 0;
    }
}

/// <summary>
/// Canonical SQLite storage string codec for harness domain enums.
/// </summary>
public static class HarnessStorageCodec
{
    public static string ToStorageValue(BillingMode mode) => mode switch
    {
        BillingMode.SubscriptionPool => "subscription_pool",
        BillingMode.ApiMetered => "api_metered",
        BillingMode.FreeTier => "free_tier",
        BillingMode.LocalCompute => "local_compute",
        _ => "unknown"
    };

    public static BillingMode ParseBillingMode(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "subscription_pool" => BillingMode.SubscriptionPool,
            "api_metered" => BillingMode.ApiMetered,
            "free_tier" => BillingMode.FreeTier,
            "local_compute" => BillingMode.LocalCompute,
            _ => BillingMode.Unknown
        };

    public static string ToStorageValue(HarnessExactness exactness) => exactness switch
    {
        HarnessExactness.Exact => "exact",
        HarnessExactness.Partial => "partial",
        _ => "estimated"
    };

    public static HarnessExactness ParseExactness(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "exact" => HarnessExactness.Exact,
            "partial" => HarnessExactness.Partial,
            _ => HarnessExactness.Estimated
        };

    public static string ToStorageValue(HarnessDedupLevel level) => level switch
    {
        HarnessDedupLevel.L1Resp => "l1_resp",
        HarnessDedupLevel.L2Turn => "l2_turn",
        HarnessDedupLevel.L3Tuple => "l3_tuple",
        _ => "none"
    };

    public static HarnessDedupLevel ParseDedupLevel(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "l1_resp" => HarnessDedupLevel.L1Resp,
            "l2_turn" => HarnessDedupLevel.L2Turn,
            "l3_tuple" => HarnessDedupLevel.L3Tuple,
            _ => HarnessDedupLevel.None
        };

    public static string ToStorageValue(HarnessSupersedeState state) => state switch
    {
        HarnessSupersedeState.Active => "active",
        HarnessSupersedeState.SupersededByHigherTier => "superseded_by_higher_tier",
        HarnessSupersedeState.CorroborationOnly => "corroboration_only",
        HarnessSupersedeState.Duplicate => "duplicate",
        HarnessSupersedeState.Conflict => "conflict",
        _ => "active"
    };

    public static HarnessSupersedeState ParseSupersedeState(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "active" => HarnessSupersedeState.Active,
            "superseded_by_higher_tier" => HarnessSupersedeState.SupersededByHigherTier,
            "corroboration_only" => HarnessSupersedeState.CorroborationOnly,
            "duplicate" => HarnessSupersedeState.Duplicate,
            "conflict" => HarnessSupersedeState.Conflict,
            _ => HarnessSupersedeState.Active
        };

    public static string ToStorageValue(HarnessInstallState state) => state switch
    {
        HarnessInstallState.NotInstalled => "not_installed",
        HarnessInstallState.InstalledIdle => "installed_idle",
        HarnessInstallState.Active => "active",
        HarnessInstallState.Unavailable => "unavailable",
        HarnessInstallState.Disabled => "disabled",
        _ => "not_installed"
    };

    public static HarnessInstallState ParseInstallState(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "not_installed" => HarnessInstallState.NotInstalled,
            "installed_idle" => HarnessInstallState.InstalledIdle,
            "active" => HarnessInstallState.Active,
            "unavailable" => HarnessInstallState.Unavailable,
            "disabled" => HarnessInstallState.Disabled,
            _ => HarnessInstallState.NotInstalled
        };

    public static string ToStorageValue(HarnessDiscoveryKind kind) => kind switch
    {
        HarnessDiscoveryKind.Builtin => "builtin",
        HarnessDiscoveryKind.LocalProbe => "local_probe",
        HarnessDiscoveryKind.WslProbe => "wsl_probe",
        HarnessDiscoveryKind.OtlpAuto => "otlp_auto",
        HarnessDiscoveryKind.Manual => "manual",
        _ => "local_probe"
    };

    public static HarnessDiscoveryKind ParseDiscoveryKind(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "builtin" => HarnessDiscoveryKind.Builtin,
            "local_probe" => HarnessDiscoveryKind.LocalProbe,
            "wsl_probe" => HarnessDiscoveryKind.WslProbe,
            "otlp_auto" => HarnessDiscoveryKind.OtlpAuto,
            "manual" => HarnessDiscoveryKind.Manual,
            _ => HarnessDiscoveryKind.LocalProbe
        };

    public static HarnessSourceTier ParseSourceTier(int value) => value switch
    {
        10 => HarnessSourceTier.NativeResponseLedger,
        20 => HarnessSourceTier.VerifiedOtlpGenAi,
        30 => HarnessSourceTier.WrapperHarnessTurn,
        40 => HarnessSourceTier.FallbackEstimate,
        _ => HarnessSourceTier.FallbackEstimate
    };
}

/// <summary>
/// Verified subscription quota pool identity aligned with r47 <c>UnifiedPoolInput</c>
/// (<c>(BillingProviderId, AccountHash, PlanId, PoolKey)</c>).
/// Only subscription-billed calls with verified account ownership may populate this reference.
/// </summary>
public sealed record QuotaPoolRef(
    string BillingProviderId,
    string AccountHash,
    string PlanId,
    string PoolKey)
{
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(BillingProviderId)
        && !string.IsNullOrWhiteSpace(AccountHash)
        && !string.IsNullOrWhiteSpace(PlanId)
        && !string.IsNullOrWhiteSpace(PoolKey);
}

/// <summary>
/// Unambiguous 5-component disaggregated token breakdown aligned bit-for-bit with r47 <c>UnifiedCall</c>.
/// <para>
/// <see cref="FreshInputTokens"/> excludes cached input and cache writes.
/// <see cref="OutputTokens"/> already includes <see cref="ReasoningOutputTokens"/>; reasoning tokens are never added twice.
/// </para>
/// </summary>
public readonly record struct HarnessTokenBreakdown(
    long FreshInputTokens,
    long CachedInputTokens,
    long CacheWrite5mTokens,
    long CacheWrite1hTokens,
    long OutputTokens,
    long ReasoningOutputTokens = 0)
{
    public static HarnessTokenBreakdown Empty => default;

    public long CacheWriteTotalTokens => SaturatingAdd(
        Math.Max(0L, CacheWrite5mTokens),
        Math.Max(0L, CacheWrite1hTokens));

    /// <summary>
    /// Exact total aligned with r47 <c>UnifiedCall.TotalTokens</c>:
    /// <c>FreshInputTokens + CachedInputTokens + CacheWrite5mTokens + CacheWrite1hTokens + OutputTokens</c>.
    /// </summary>
    public long TotalTokens
    {
        get
        {
            decimal sum = (decimal)Math.Max(0L, FreshInputTokens)
                + Math.Max(0L, CachedInputTokens)
                + Math.Max(0L, CacheWrite5mTokens)
                + Math.Max(0L, CacheWrite1hTokens)
                + Math.Max(0L, OutputTokens);
            return sum >= long.MaxValue ? long.MaxValue : (long)sum;
        }
    }

    public bool IsZero => TotalTokens == 0;

    /// <summary>
    /// Normalizes a provider payload whose reported <paramref name="totalInputIncludingCache"/> already includes
    /// cached reads and cache writes (e.g., Codex / T3 Code / OpenAI Responses) into the canonical 5-tuple.
    /// </summary>
    public static HarnessTokenBreakdown FromInclusiveInputUsage(
        long totalInputIncludingCache,
        long cachedInputTokens,
        long cacheWrite5mTokens,
        long cacheWrite1hTokens,
        long outputTokens,
        long reasoningOutputTokens = 0)
    {
        var totalInput = Math.Max(0L, totalInputIncludingCache);
        var cached = Math.Max(0L, cachedInputTokens);
        var write5m = Math.Max(0L, cacheWrite5mTokens);
        var write1h = Math.Max(0L, cacheWrite1hTokens);
        var cacheTotal = SaturatingAdd(cached, SaturatingAdd(write5m, write1h));
        var fresh = totalInput > cacheTotal ? totalInput - cacheTotal : 0L;
        var output = Math.Max(0L, outputTokens);
        var reasoning = Math.Clamp(Math.Max(0L, reasoningOutputTokens), 0L, output);
        return new HarnessTokenBreakdown(fresh, cached, write5m, write1h, output, reasoning);
    }

    /// <summary>
    /// Normalizes a provider payload whose input count is already fresh (e.g., Claude Messages API / OTel GenAI).
    /// </summary>
    public static HarnessTokenBreakdown FromDisaggregatedUsage(
        long freshInputTokens,
        long cachedInputTokens,
        long cacheWrite5mTokens,
        long cacheWrite1hTokens,
        long outputTokens,
        long reasoningOutputTokens = 0)
    {
        var output = Math.Max(0L, outputTokens);
        return new HarnessTokenBreakdown(
            Math.Max(0L, freshInputTokens),
            Math.Max(0L, cachedInputTokens),
            Math.Max(0L, cacheWrite5mTokens),
            Math.Max(0L, cacheWrite1hTokens),
            output,
            Math.Clamp(Math.Max(0L, reasoningOutputTokens), 0L, output));
    }

    public HarnessTokenBreakdown Add(HarnessTokenBreakdown other)
    {
        return new HarnessTokenBreakdown(
            SaturatingAdd(Math.Max(0L, FreshInputTokens), Math.Max(0L, other.FreshInputTokens)),
            SaturatingAdd(Math.Max(0L, CachedInputTokens), Math.Max(0L, other.CachedInputTokens)),
            SaturatingAdd(Math.Max(0L, CacheWrite5mTokens), Math.Max(0L, other.CacheWrite5mTokens)),
            SaturatingAdd(Math.Max(0L, CacheWrite1hTokens), Math.Max(0L, other.CacheWrite1hTokens)),
            SaturatingAdd(Math.Max(0L, OutputTokens), Math.Max(0L, other.OutputTokens)),
            SaturatingAdd(Math.Max(0L, ReasoningOutputTokens), Math.Max(0L, other.ReasoningOutputTokens)));
    }

    private static long SaturatingAdd(long a, long b)
    {
        decimal sum = (decimal)a + b;
        return sum >= long.MaxValue ? long.MaxValue : (long)sum;
    }
}

/// <summary>
/// Canonical cross-harness usage observation stored in <c>harness_usage_events</c>.
/// Separates billing provider/mode/pool, outer/inner driver harness, authority tier, lineage, and 5-tuple token counts.
/// </summary>
public sealed record HarnessUsageEvent
{
    public required string EventKey { get; init; }

    /// <summary>Outer interactive/orchestration harness receiving attribution (e.g. <c>t3_code</c>, <c>codex_cli</c>, <c>otlp:my_agent</c>).</summary>
    public required string HarnessId { get; init; }

    /// <summary>Optional inner execution harness when invoked through a wrapper (e.g. <c>codex_cli</c> under <c>t3_code</c>).</summary>
    public string? InnerHarnessId { get; init; }

    public required HarnessSourceTier HarnessSourceTier { get; init; }

    public required string BillingProviderId { get; init; }

    public BillingMode BillingMode { get; init; } = BillingMode.Unknown;

    /// <summary>Optional verified subscription quota pool reference (null for non-subscription or unverified calls).</summary>
    public QuotaPoolRef? QuotaPoolRef { get; init; }

    /// <summary>Optional truncated account hash for internal alignment (never raw PII).</summary>
    public string? AccountHintHash { get; init; }

    public required string SessionId { get; init; }

    public string? ParentSessionId { get; init; }

    public string? RootSessionId { get; init; }

    public string? TurnId { get; init; }

    /// <summary>Upstream API response ID (<c>resp_...</c>, <c>msg_...</c>, <c>req_...</c>, <c>responseId</c>).</summary>
    public string? ResponseId { get; init; }

    // A directional metric can contradict an L3 match without claiming a whole response at L1.
    internal string? MetricResponseId { get; init; }

    // An attached log yields only to a metered descendant span. A child log can cover a rollup span.
    internal bool IsOtlpLog { get; init; }

    public string? TraceId { get; init; }

    public string? SpanId { get; init; }

    public string? ParentSpanId { get; init; }

    public string? AgentName { get; init; }

    public string? OperationName { get; init; }

    /// <summary>
    /// For OTel traces, true for leaf LLM calls (<c>chat</c>, <c>text_completion</c>, <c>generate_content</c>, <c>embeddings</c>);
    /// false for parent rollup spans (<c>invoke_agent</c>, <c>execute_tool</c>).
    /// </summary>
    public bool IsLeafLlmOperation { get; init; } = true;

    public required DateTimeOffset ObservedAt { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public string? ModelRaw { get; init; }

    public string? ModelNormalized { get; init; }

    public long FreshInputTokens { get; init; }

    public long CachedInputTokens { get; init; }

    public long CacheWrite5mTokens { get; init; }

    public long CacheWrite1hTokens { get; init; }

    public long OutputTokens { get; init; }

    public long ReasoningOutputTokens { get; init; }

    public HarnessTokenBreakdown Tokens => new(
        FreshInputTokens,
        CachedInputTokens,
        CacheWrite5mTokens,
        CacheWrite1hTokens,
        OutputTokens,
        ReasoningOutputTokens);

    public long TotalTokens => Tokens.TotalTokens;

    public decimal? CostUsd { get; init; }

    public HarnessExactness Exactness { get; init; } = HarnessExactness.Exact;

    public HarnessDedupLevel DedupLevel { get; init; } = HarnessDedupLevel.None;

    public string DedupFingerprint { get; init; } = string.Empty;

    public HarnessSupersedeState SupersedeState { get; init; } = HarnessSupersedeState.Active;

    public string? SupersededByKey { get; init; }

    public string? ContentFingerprint { get; init; }

    public string PlatformEnv { get; init; } = HarnessPlatformEnvs.Windows;

    /// <summary>64-hex SHA-256 hash of the local file/DB/endpoint locator (no raw filesystem paths in public DTOs).</summary>
    public string SourceLocatorHash { get; init; } = string.Empty;

    /// <summary>Byte offset, SQLite rowid, or OTLP batch+index coordinate.</summary>
    public string SourcePosition { get; init; } = string.Empty;

    public DateTimeOffset IngestedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Execution harness identity used for L2/L3 cross-source correlation (<see cref="InnerHarnessId"/> when wrapped,
    /// otherwise <see cref="HarnessId"/>).
    /// </summary>
    public string ExecutionHarnessId =>
        !string.IsNullOrWhiteSpace(InnerHarnessId)
            ? HarnessIds.Normalize(InnerHarnessId)
            : HarnessIds.Normalize(HarnessId);
}

/// <summary>
/// Persisted discovery/registration status row in <c>harness_registry</c>.
/// Never stores raw user filesystem paths in public fields; paths are represented by 64-hex SHA-256 <see cref="RootLocatorHash"/>.
/// </summary>
public sealed record HarnessRegistryEntry(
    string HarnessId,
    string InstanceSlot,
    string DisplayName,
    HarnessSourceTier SourceTier,
    HarnessDiscoveryKind DiscoveryKind,
    HarnessInstallState InstallState,
    string PlatformEnv,
    string? WslDistro,
    string? RootLocatorHash,
    DateTimeOffset LastProbeAt,
    DateTimeOffset? LastActivityAt = null,
    string? LastErrorCode = null,
    string? MetadataJson = null);

/// <summary>
/// Persisted incremental collection cursor row in <c>harness_checkpoints</c>.
/// </summary>
public sealed record HarnessCheckpoint(
    string HarnessId,
    string SourcePath,
    long ByteOffset,
    long FileLength,
    DateTimeOffset LastWriteUtc,
    string? FileIdentity,
    string? CursorToken,
    long RecordsSeen,
    bool Completed,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Wrapper attribution anchor allowing an outer shell (such as <c>t3_code</c>) to claim harness attribution
/// for events whose exact accounting values are owned by a higher-authority inner ledger.
/// </summary>
public sealed record HarnessWrapperAnchor(
    string OuterHarnessId,
    string InnerHarnessId,
    string CanonicalSessionId,
    string? NativeTurnId = null,
    string? ResponseId = null,
    string? RootSessionId = null,
    string? WrapperEventKey = null);

/// <summary>
/// Context supplied to <see cref="CrossHarnessDeduplicator"/> and <see cref="IHarnessUsageStore"/>
/// describing active Tier 1 harnesses (for OTLP anti-double-count gating) and outer wrapper attribution anchors.
/// </summary>
public sealed record HarnessDedupContext
{
    public static HarnessDedupContext Empty { get; } = new();

    /// <summary>Normalized <c>harness_id</c> set whose local Tier 1 ledger is currently active and complete.</summary>
    public IReadOnlySet<string>? ActiveTier1Harnesses { get; init; }

    /// <summary>
    /// Platform-scoped active Tier 1 set (<c>(HarnessId, PlatformEnv)</c>). When non-empty, supersedes
    /// <see cref="ActiveTier1Harnesses"/> so unmounted WSL or remote OTLP can still be promoted to <c>active</c>.
    /// </summary>
    public IReadOnlySet<(string HarnessId, string PlatformEnv)>? ActiveTier1ByPlatform { get; init; }

    /// <summary>Wrapper anchors that re-attribute inner T1/T2 events to an outer harness without changing numeric totals.</summary>
    public IReadOnlyList<HarnessWrapperAnchor>? WrapperAnchors { get; init; }

    // Discovery-supplied loopback evidence: when either set is non-null, otlp_loopback only matches
    // explicit otlp_loopback platform entries or recently collected session/response identities,
    // rather than treating one healthy local platform as proof for every loopback source.
    internal IReadOnlySet<(string HarnessId, string SessionId)>? ActiveTier1LoopbackSessions { get; init; }

    internal IReadOnlySet<(string HarnessId, string ResponseFingerprint)>? ActiveTier1LoopbackResponses { get; init; }

    private bool HasScopedLoopbackEvidence =>
        ActiveTier1LoopbackSessions is not null || ActiveTier1LoopbackResponses is not null;

    public bool IsTier1ActiveFor(string? harnessId, string? platformEnv)
    {
        var normalizedHarness = HarnessIds.Normalize(harnessId);
        if (string.Equals(normalizedHarness, HarnessIds.Unknown, StringComparison.Ordinal))
        {
            return false;
        }

        var normalizedPlatform = HarnessPlatformEnvs.Normalize(platformEnv);

        if (ActiveTier1ByPlatform is { Count: > 0 })
        {
            if (ActiveTier1ByPlatform.Contains((normalizedHarness, normalizedPlatform)))
            {
                return true;
            }

            if (!HasScopedLoopbackEvidence
                && string.Equals(normalizedPlatform, HarnessPlatformEnvs.OtlpLoopback, StringComparison.Ordinal)
                && (ActiveTier1ByPlatform.Contains((normalizedHarness, HarnessPlatformEnvs.Windows))
                    || ActiveTier1ByPlatform.Contains((normalizedHarness, HarnessPlatformEnvs.Wsl))))
            {
                return true;
            }

            return false;
        }

        if (ActiveTier1Harnesses is { Count: > 0 })
        {
            if (string.Equals(normalizedPlatform, HarnessPlatformEnvs.Remote, StringComparison.Ordinal)
                || string.Equals(normalizedPlatform, HarnessPlatformEnvs.Container, StringComparison.Ordinal)
                || (HasScopedLoopbackEvidence
                    && string.Equals(normalizedPlatform, HarnessPlatformEnvs.OtlpLoopback, StringComparison.Ordinal)))
            {
                return false;
            }

            return ActiveTier1Harnesses.Contains(normalizedHarness);
        }

        return false;
    }

    public bool IsTier1ActiveFor(HarnessUsageEvent usageEvent)
    {
        ArgumentNullException.ThrowIfNull(usageEvent);

        var normalizedHarness = usageEvent.ExecutionHarnessId;
        if (string.Equals(normalizedHarness, HarnessIds.Unknown, StringComparison.Ordinal))
        {
            return false;
        }

        var normalizedPlatform = HarnessPlatformEnvs.Normalize(usageEvent.PlatformEnv);
        if (IsTier1ActiveFor(normalizedHarness, normalizedPlatform))
        {
            return true;
        }

        if (!HasScopedLoopbackEvidence
            || !string.Equals(normalizedPlatform, HarnessPlatformEnvs.OtlpLoopback, StringComparison.Ordinal))
        {
            return false;
        }

        if (ActiveTier1LoopbackSessions is { Count: > 0 } loopbackSessions
            && (ContainsLoopbackSession(loopbackSessions, normalizedHarness, usageEvent.SessionId)
                || ContainsLoopbackSession(loopbackSessions, normalizedHarness, usageEvent.ParentSessionId)
                || ContainsLoopbackSession(loopbackSessions, normalizedHarness, usageEvent.RootSessionId)))
        {
            return true;
        }

        var responseId = !string.IsNullOrWhiteSpace(usageEvent.ResponseId)
            ? usageEvent.ResponseId
            : usageEvent.MetricResponseId;
        if (ActiveTier1LoopbackResponses is { Count: > 0 } loopbackResponses
            && !string.IsNullOrWhiteSpace(responseId))
        {
            var provider = BillingProviderIds.Resolve(
                usageEvent.BillingProviderId,
                usageEvent.ModelNormalized ?? usageEvent.ModelRaw);
            var fpResp = HarnessFingerprints.ComputeLevel1ResponseFingerprint(provider, responseId);
            if (loopbackResponses.Contains((normalizedHarness, fpResp)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsLoopbackSession(
        IReadOnlySet<(string HarnessId, string SessionId)> sessions,
        string normalizedHarness,
        string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId)
        && sessions.Contains((normalizedHarness, sessionId.Trim().ToLowerInvariant()));
}

/// <summary>
/// Deterministic SHA-256 fingerprint helpers shared by collectors, OTLP normalizers, and the deduplicator.
/// </summary>
public static class HarnessFingerprints
{
    public const int TupleBucketSeconds = 5;

    public static string ComputeSha256Hex(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    public static string HashLocator(string locator)
    {
        if (string.IsNullOrWhiteSpace(locator))
        {
            return ComputeSha256Hex("locator:empty");
        }

        return ComputeSha256Hex("locator:v1|" + locator.Trim().ToLowerInvariant());
    }

    /// <summary>Level 1 deterministic response fingerprint: <c>SHA256("resp:v1|provider|lower(trim(response_id))")</c>.</summary>
    public static string ComputeLevel1ResponseFingerprint(string billingProviderId, string responseId)
    {
        var provider = BillingProviderIds.Normalize(billingProviderId);
        var normalizedResp = responseId.Trim().ToLowerInvariant();
        return ComputeSha256Hex($"resp:v1|{provider}|{normalizedResp}");
    }

    /// <summary>Level 2 deterministic turn anchor fingerprint: <c>SHA256("turn:v1|inner_harness|canonical_session|turn_or_uuid")</c>.</summary>
    public static string ComputeLevel2TurnFingerprint(
        string innerHarnessId,
        string canonicalSessionId,
        string nativeTurnOrUuid)
    {
        var harness = HarnessIds.Normalize(innerHarnessId);
        var session = canonicalSessionId.Trim().ToLowerInvariant();
        var turn = nativeTurnOrUuid.Trim().ToLowerInvariant();
        return ComputeSha256Hex($"turn:v1|{harness}|{session}|{turn}");
    }

    /// <summary>Level 3 deterministic OTLP/T1 tuple fingerprint with 5-second bucket alignment.</summary>
    public static string ComputeLevel3TupleFingerprint(
        string executionHarnessId,
        string sessionId,
        string? modelNormalized,
        DateTimeOffset observedAt,
        HarnessTokenBreakdown tokens,
        long bucketOffset = 0)
    {
        var harness = HarnessIds.Normalize(executionHarnessId);
        var session = sessionId.Trim().ToLowerInvariant();
        var model = NormalizeModel(modelNormalized);
        var bucket = FloorBucket(observedAt.ToUnixTimeSeconds(), TupleBucketSeconds) + bucketOffset;
        var payload = string.Create(
            CultureInfo.InvariantCulture,
            $"tuple:v1|{harness}|{session}|{model}|{bucket}|{Math.Max(0L, tokens.FreshInputTokens)}|{Math.Max(0L, tokens.CachedInputTokens)}|{tokens.CacheWriteTotalTokens}|{Math.Max(0L, tokens.OutputTokens)}");
        return ComputeSha256Hex(payload);
    }

    public static (HarnessDedupLevel Level, string Fingerprint) ComputePrimaryFingerprint(HarnessUsageEvent usageEvent)
    {
        ArgumentNullException.ThrowIfNull(usageEvent);

        if (!string.IsNullOrWhiteSpace(usageEvent.ResponseId))
        {
            return (
                HarnessDedupLevel.L1Resp,
                ComputeLevel1ResponseFingerprint(usageEvent.BillingProviderId, usageEvent.ResponseId));
        }

        if (!string.IsNullOrWhiteSpace(usageEvent.TurnId)
            && !string.IsNullOrWhiteSpace(usageEvent.SessionId))
        {
            return (
                HarnessDedupLevel.L2Turn,
                ComputeLevel2TurnFingerprint(
                    usageEvent.ExecutionHarnessId,
                    usageEvent.SessionId,
                    usageEvent.TurnId));
        }

        if (!string.IsNullOrWhiteSpace(usageEvent.SessionId))
        {
            return (
                HarnessDedupLevel.L3Tuple,
                ComputeLevel3TupleFingerprint(
                    usageEvent.ExecutionHarnessId,
                    usageEvent.SessionId,
                    usageEvent.ModelNormalized ?? usageEvent.ModelRaw,
                    usageEvent.ObservedAt,
                    usageEvent.Tokens));
        }

        return (HarnessDedupLevel.None, ComputeSha256Hex("event:v1|" + usageEvent.EventKey));
    }

    public static string ComputeContentFingerprint(HarnessUsageEvent usageEvent)
    {
        ArgumentNullException.ThrowIfNull(usageEvent);
        var provider = BillingProviderIds.Normalize(usageEvent.BillingProviderId);
        var model = NormalizeModel(usageEvent.ModelNormalized ?? usageEvent.ModelRaw);
        var tokens = usageEvent.Tokens;
        var exactness = HarnessStorageCodec.ToStorageValue(usageEvent.Exactness);
        var payload = string.Create(
            CultureInfo.InvariantCulture,
            $"content:v1|{provider}|{model}|{Math.Max(0L, tokens.FreshInputTokens)}|{Math.Max(0L, tokens.CachedInputTokens)}|{Math.Max(0L, tokens.CacheWrite5mTokens)}|{Math.Max(0L, tokens.CacheWrite1hTokens)}|{Math.Max(0L, tokens.OutputTokens)}|{Math.Max(0L, tokens.ReasoningOutputTokens)}|{exactness}");
        return ComputeSha256Hex(payload);
    }

    public static string NormalizeModel(string? modelRaw)
    {
        return string.IsNullOrWhiteSpace(modelRaw)
            ? "unknown"
            : modelRaw.Trim().ToLowerInvariant();
    }

    private static long FloorBucket(long epochSeconds, int bucketSize)
    {
        return epochSeconds >= 0
            ? epochSeconds / bucketSize
            : (epochSeconds - bucketSize + 1) / bucketSize;
    }
}

/// <summary>
/// Write outcome statistics for a batch upsert into <see cref="IHarnessUsageStore"/>.
/// </summary>
public sealed record HarnessUsageWriteResult(
    int InputCount,
    int InsertedCount,
    int UpdatedCount,
    int ActiveCount,
    int SupersededCount,
    int CorroborationOnlyCount,
    int DuplicateCount,
    int ConflictCount,
    int ExistingRowsSuperseded);

/// <summary>
/// Read-only usage aggregate grouped by effective outer <c>HarnessId</c>.
/// </summary>
public sealed record HarnessUsageBreakdownRow(
    string HarnessId,
    IReadOnlyList<string> InnerHarnessIds,
    long EventCount,
    long SessionCount,
    HarnessTokenBreakdown ExactTokens,
    HarnessTokenBreakdown PartialTokens,
    HarnessTokenBreakdown EstimatedTokens,
    decimal ExactCostUsd,
    decimal EstimatedCostUsd,
    DateTimeOffset? FirstObservedAt,
    DateTimeOffset? LastObservedAt)
{
    /// <summary>Strongest tier among active events attributed to this harness in the window. Older snapshots may omit it.</summary>
    public HarnessSourceTier? StrongestSourceTier { get; init; }
}

/// <summary>
/// Read-only usage aggregate grouped by orthogonal <c>BillingProviderId</c>.
/// </summary>
public sealed record BillingProviderUsageBreakdownRow(
    string BillingProviderId,
    long EventCount,
    long SessionCount,
    HarnessTokenBreakdown ExactTokens,
    HarnessTokenBreakdown PartialTokens,
    HarnessTokenBreakdown EstimatedTokens,
    decimal ExactCostUsd,
    decimal EstimatedCostUsd,
    DateTimeOffset? FirstObservedAt,
    DateTimeOffset? LastObservedAt);

/// <summary>
/// Conservation-verified read-only overview across both orthogonal axes (By Harness and By Billing Provider).
/// Guarantees <c>Sum(ByHarness.ExactTokens) == GlobalExactTokens == Sum(ByBillingProvider.ExactTokens)</c>.
/// </summary>
public sealed record HarnessUsageOverviewSnapshot(
    DateTimeOffset? FromUtc,
    DateTimeOffset? ToUtc,
    long ActiveEventCount,
    long ActiveSessionCount,
    HarnessTokenBreakdown GlobalExactTokens,
    HarnessTokenBreakdown GlobalPartialTokens,
    HarnessTokenBreakdown GlobalEstimatedTokens,
    decimal GlobalExactCostUsd,
    decimal GlobalEstimatedCostUsd,
    IReadOnlyList<HarnessUsageBreakdownRow> ByHarness,
    IReadOnlyList<BillingProviderUsageBreakdownRow> ByBillingProvider,
    bool IsExactConserved);

/// <summary>
/// Read-only status DTO for Source Doctor and dashboard harness inventory surfaces.
/// </summary>
public sealed record DiscoveredHarnessStatus(
    string HarnessId,
    string InstanceSlot,
    string DisplayName,
    HarnessSourceTier SourceTier,
    HarnessDiscoveryKind DiscoveryKind,
    HarnessInstallState InstallState,
    string PlatformEnv,
    string? WslDistro,
    string DedupRole,
    DateTimeOffset LastProbeAt,
    DateTimeOffset? LastActivityAt,
    string? LastErrorCode);

/// <summary>
/// Storage contract for v12-compatible sidecar harness tables (<c>harness_registry</c>,
/// <c>harness_usage_events</c>, <c>harness_checkpoints</c>).
/// </summary>
public interface IHarnessUsageStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task UpsertRegistryEntryAsync(
        HarnessRegistryEntry entry,
        CancellationToken cancellationToken = default);

    Task UpsertRegistryEntriesAsync(
        IReadOnlyList<HarnessRegistryEntry> entries,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<HarnessRegistryEntry>> GetRegistryEntriesAsync(
        bool includeNotInstalled = false,
        CancellationToken cancellationToken = default);

    Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(
        IReadOnlyList<HarnessUsageEvent> events,
        CancellationToken cancellationToken = default);

    Task<HarnessUsageWriteResult> UpsertUsageEventsAsync(
        IReadOnlyList<HarnessUsageEvent> events,
        HarnessDedupContext? dedupContext,
        CancellationToken cancellationToken = default);

    Task<int> ReconcileHigherTierEventsAsync(
        IReadOnlyList<HarnessUsageEvent> higherTierEvents,
        CancellationToken cancellationToken = default);

    Task<HarnessCheckpoint?> GetCheckpointAsync(
        string harnessId,
        string sourcePath,
        CancellationToken cancellationToken = default);

    Task UpsertCheckpointAsync(
        HarnessCheckpoint checkpoint,
        CancellationToken cancellationToken = default);

    Task UpsertCheckpointsAsync(
        IReadOnlyList<HarnessCheckpoint> checkpoints,
        CancellationToken cancellationToken = default);

    Task<HarnessUsageOverviewSnapshot> GetUsageOverviewAsync(
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<HarnessUsageBreakdownRow>> GetUsageByHarnessAsync(
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BillingProviderUsageBreakdownRow>> GetUsageByBillingProviderAsync(
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Discovered local WSL2 distribution home directory metadata.
/// </summary>
public sealed record WslDistroHome(
    string DistroName,
    string HomePath,
    bool IsReachable);

/// <summary>
/// Shared probe-first discovery environment passed to <see cref="IHarnessCollector.ProbeAsync"/>.
/// </summary>
public sealed record HarnessDiscoveryContext(
    DateTimeOffset NowUtc,
    string? UserProfileDirectory,
    string? LocalAppDataDirectory,
    string? RoamingAppDataDirectory,
    IReadOnlyList<WslDistroHome> WslHomes,
    IReadOnlyList<string> KnownProjectRoots,
    IReadOnlySet<string> DisabledHarnesses);

/// <summary>
/// Fast metadata-only stat probe result returned by <see cref="IHarnessCollector.ProbeAsync"/>.
/// </summary>
public sealed record HarnessProbeResult(
    string HarnessId,
    string InstanceSlot,
    HarnessInstallState InstallState,
    HarnessDiscoveryKind DiscoveryKind,
    string PlatformEnv,
    string? WslDistro,
    string? RootLocatorHash,
    DateTimeOffset ProbedAtUtc,
    DateTimeOffset? LastActivityAtUtc = null,
    string? ErrorCode = null,
    string? MetadataJson = null);

/// <summary>
/// Context passed to <see cref="IHarnessCollector.CollectOnceAsync"/> when a harness slot is installed.
/// </summary>
public sealed record HarnessCollectContext(
    DateTimeOffset NowUtc,
    IHarnessUsageStore Store,
    HarnessDiscoveryContext Discovery,
    HarnessProbeResult Probe,
    bool FullScan = false);

/// <summary>
/// Bounded collection pass summary returned by <see cref="IHarnessCollector.CollectOnceAsync"/>.
/// </summary>
public sealed record HarnessCollectResult(
    string HarnessId,
    string InstanceSlot,
    int EventsRead,
    int EventsInserted,
    int EventsSuperseded,
    int EventsCorroborationOnly,
    int EventsDuplicate,
    int CheckpointsUpdated,
    DateTimeOffset? LatestObservedAtUtc = null,
    string? ErrorCode = null);

/// <summary>
/// Plug-in collector contract for local and WSL2 agent harnesses.
/// Implementations must keep <see cref="ProbeAsync"/> strictly metadata-only (no SQLite opens or file reads).
/// </summary>
public interface IHarnessCollector : IAsyncDisposable
{
    string HarnessId { get; }
    string DisplayName { get; }
    HarnessSourceTier SourceTier { get; }
    bool SupportsWsl { get; }

    /// <summary>Pure metadata stat probe (must not open SQLite or read file contents; budget &lt; 1 ms/tool).</summary>
    ValueTask<HarnessProbeResult> ProbeAsync(
        HarnessDiscoveryContext context,
        CancellationToken cancellationToken = default);

    /// <summary>Collects incremental usage only when the probe reported <see cref="HarnessInstallState.InstalledIdle"/> or <see cref="HarnessInstallState.Active"/>.</summary>
    Task<HarnessCollectResult> CollectOnceAsync(
        HarnessCollectContext context,
        CancellationToken cancellationToken = default);
}
