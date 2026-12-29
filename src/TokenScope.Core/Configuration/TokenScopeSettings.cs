using System.Text.Json;
using System.Text.Json.Serialization;
using TokenScope.Core.Harnesses;

namespace TokenScope.Core.Configuration;

public sealed record DashboardLayoutProfile
{
    public int SchemaVersion { get; init; } = 2;
    public string[] CardOrder { get; init; } = [];
    public Dictionary<string, int> CardSpans { get; init; } =
        new(StringComparer.Ordinal);
    public Dictionary<string, int> CardHeights { get; init; } =
        new(StringComparer.Ordinal);
    public string[] HiddenCards { get; init; } = [];
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record TokenScopeSettings
{
    public const int CurrentSchemaVersion = 2;

    private static readonly string[] DefaultCardOrder =
    [
        "usage-summary",
        "quota",
        "live",
        "runtime",
        "processes",
        "sessions",
        "speed",
        "advanced-token-flow",
        "runway-analytics",
        "history",
        "quota-history",
        "usage-reports",
        "tools",
        "content",
        "diagnostics",
        "otel"
    ];

    private static readonly IReadOnlyDictionary<string, int> DefaultCardSpans =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["usage-summary"] = 12,
            ["quota"] = 4,
            ["live"] = 4,
            ["runtime"] = 4,
            ["speed"] = 12,
            ["advanced-token-flow"] = 8,
            ["runway-analytics"] = 4,
            ["usage-reports"] = 12,
            ["history"] = 8,
            ["quota-history"] = 12,
            ["processes"] = 5,
            ["sessions"] = 12,
            ["tools"] = 5,
            ["content"] = 12,
            ["diagnostics"] = 5,
            ["otel"] = 12
        };

    private static readonly HashSet<int> SupportedCardSpans =
        [2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
    private const int MaximumCardHeight = 1_400;
    private const int CardHeightStep = 20;
    private static readonly IReadOnlyDictionary<string, int> MinimumCardHeights =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["usage-summary"] = 260,
            ["quota"] = 220,
            ["live"] = 180,
            ["runtime"] = 180,
            ["processes"] = 240,
            ["sessions"] = 320,
            ["speed"] = 300,
            ["advanced-token-flow"] = 300,
            ["runway-analytics"] = 260,
            ["history"] = 280,
            ["quota-history"] = 300,
            ["usage-reports"] = 320,
            ["tools"] = 240,
            ["content"] = 280,
            ["diagnostics"] = 240,
            ["otel"] = 280
        };

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public bool CaptureMessageContent { get; init; }
    public int ContentRetentionDays { get; init; } = 90;
    public double QuotaWarningPercent { get; init; } = 75;
    public double QuotaCriticalPercent { get; init; } = 90;
    public double ContextWarningPercent { get; init; } = 75;
    public double ContextCriticalPercent { get; init; } = 90;
    public int ActiveRefreshMilliseconds { get; init; } = 1500;
    public int IdleRefreshMilliseconds { get; init; } = 15000;
    public int HiddenRefreshMilliseconds { get; init; } = 30000;
    public string SessionTitleDisplayMode { get; init; } = "smart";
    public string Theme { get; init; } = "graphite";
    public bool MinimizeToTray { get; init; } = true;
    public bool StartMinimized { get; init; }
    public int WarmSessionLimit { get; init; } = 16;
    public bool CodexOtelEnabled { get; init; } = true;
    public int CodexOtelPort { get; init; } = 4319;
    public bool HistoryBackfillEnabled { get; init; }
    public bool HistoryBackfillOnlyWhenIdle { get; init; } = true;
    /// <summary>How many logical processors the service may use; 0 means no limit.</summary>
    public int MaxCpuLogicalProcessors { get; init; } = 4;
    public int HistoryBackfillMaxFilesPerBatch { get; init; } = 1;
    public int HistoryBackfillMaxMiBPerBatch { get; init; } = 16;
    public int HistoryBackfillChunkMiB { get; init; } = 4;
    public int HistoryBackfillDelayMilliseconds { get; init; } = 250;
    public int HistoryBackfillMinimumFileAgeSeconds { get; init; } = 120;
    public string[] CardOrder { get; init; } = [.. DefaultCardOrder];
    public Dictionary<string, int> CardSpans { get; init; } =
        DefaultCardSpans.ToDictionary(static pair => pair.Key, static pair => pair.Value);
    public string[] HiddenCards { get; init; } = [];
    public Dictionary<string, DashboardLayoutProfile> LayoutProfiles { get; init; } =
        new(StringComparer.Ordinal);
    public bool ReduceMotion { get; init; }

    /// <summary>
    /// Extra Claude Code config directories (or their projects folders) to
    /// follow, in addition to ~/.claude and every T3 Code Claude instance.
    /// </summary>
    public string[] ClaudeConfigDirectories { get; init; } = [];

    /// <summary>
    /// Attribute a response to the account of the T3 instance directory it
    /// was only ever seen in, from the time that directory was first used,
    /// when every identity seen for the directory agrees. Conflicting or
    /// missing evidence always leaves a response unattributed.
    /// </summary>
    public bool ClaudeInstanceDirectoryAttribution { get; init; } = true;

    public bool HarnessDiscoveryEnabled { get; init; } = true;
    public bool WslLocalDiscoveryEnabled { get; init; } = false;
    public string[] DisabledHarnesses { get; init; } = [];
    public string[] AiderProjectRoots { get; init; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement> ExtensionData { get; init; } =
        new(StringComparer.Ordinal);

    public TokenScopeSettings Normalize()
    {
        var warningQuota = Math.Clamp(QuotaWarningPercent, 1, 99);
        var criticalQuota = Math.Clamp(QuotaCriticalPercent, warningQuota + 1, 100);
        var warningContext = Math.Clamp(ContextWarningPercent, 1, 99);
        var criticalContext = Math.Clamp(ContextCriticalPercent, warningContext + 1, 100);
        var theme = Theme is "graphite"
            or "light"
            or "midnight"
            or "colorblind"
            or "high-contrast"
                ? Theme
                : "graphite";
        var sessionTitleDisplayMode = SessionTitleDisplayMode is
            "smart" or "stable" or "official"
            ? SessionTitleDisplayMode
            : "smart";
        var knownCards = DefaultCardOrder.ToHashSet(StringComparer.Ordinal);
        var normalizedOrder = NormalizeCardOrder(CardOrder, knownCards);
        var suppliedSpans = CardSpans
            ?? new Dictionary<string, int>(StringComparer.Ordinal);
        var normalizedSpans = DefaultCardSpans.ToDictionary(
            static pair => pair.Key,
            pair => suppliedSpans.TryGetValue(pair.Key, out var span)
                && SupportedCardSpans.Contains(span)
                    ? span
                    : pair.Value,
            StringComparer.Ordinal);
        var normalizedHiddenCards = (HiddenCards ?? [])
            .Where(knownCards.Contains)
            .Distinct(StringComparer.Ordinal)
            .Take(DefaultCardOrder.Length - 1)
            .ToArray();
        var normalizedProfiles = (LayoutProfiles
                ?? new Dictionary<string, DashboardLayoutProfile>(StringComparer.Ordinal))
            .Where(static pair =>
                !string.IsNullOrWhiteSpace(pair.Key)
                && pair.Key.Length <= 160
                && pair.Value is not null)
            .Select(static pair => new
            {
                Key = pair.Key.Trim(),
                pair.Value
            })
            .GroupBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static group => group.Last())
            .Take(24)
            .ToDictionary(
                static pair => pair.Key,
                pair => NormalizeLayoutProfile(pair.Value, knownCards),
                StringComparer.Ordinal);
        return this with
        {
            SchemaVersion = CurrentSchemaVersion,
            QuotaWarningPercent = warningQuota,
            QuotaCriticalPercent = criticalQuota,
            ContextWarningPercent = warningContext,
            ContextCriticalPercent = criticalContext,
            ActiveRefreshMilliseconds = Math.Clamp(ActiveRefreshMilliseconds, 500, 10000),
            IdleRefreshMilliseconds = Math.Clamp(IdleRefreshMilliseconds, 2000, 120000),
            HiddenRefreshMilliseconds = Math.Clamp(HiddenRefreshMilliseconds, 5000, 300000),
            ContentRetentionDays = Math.Clamp(ContentRetentionDays, 0, 3650),
            SessionTitleDisplayMode = sessionTitleDisplayMode,
            Theme = theme,
            WarmSessionLimit = Math.Clamp(WarmSessionLimit, 8, 512),
            CodexOtelPort = CodexOtelPort is >= 1024 and <= 65535
                ? CodexOtelPort
                : 4319,
            HistoryBackfillMaxFilesPerBatch = Math.Clamp(
                HistoryBackfillMaxFilesPerBatch,
                1,
                256),
            HistoryBackfillChunkMiB = Math.Clamp(HistoryBackfillChunkMiB, 1, 64),
            HistoryBackfillMaxMiBPerBatch = Math.Clamp(
                HistoryBackfillMaxMiBPerBatch,
                Math.Clamp(HistoryBackfillChunkMiB, 1, 64),
                1024),
            HistoryBackfillDelayMilliseconds = Math.Clamp(HistoryBackfillDelayMilliseconds, 0, 10_000),
            HistoryBackfillMinimumFileAgeSeconds = Math.Clamp(
                HistoryBackfillMinimumFileAgeSeconds,
                0,
                7 * 24 * 60 * 60),
            CardOrder = normalizedOrder,
            CardSpans = normalizedSpans,
            HiddenCards = normalizedHiddenCards,
            LayoutProfiles = normalizedProfiles,
            ClaudeConfigDirectories = (ClaudeConfigDirectories ?? [])
                .Where(static path => !string.IsNullOrWhiteSpace(path) && path.Length <= 1024)
                .Select(static path => path.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(16)
                .ToArray(),
            DisabledHarnesses = (DisabledHarnesses ?? [])
                .Select(HarnessIds.Normalize)
                .Where(static id => HarnessRegistryDefaults.BuiltinCatalog.ContainsKey(id)
                    || HarnessIds.IsOtlpDynamic(id))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Take(64)
                .ToArray(),
            AiderProjectRoots = (AiderProjectRoots ?? [])
                .Where(static path => !string.IsNullOrWhiteSpace(path) && path.Length <= 1024)
                .Select(static path => path.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(32)
                .ToArray()
        };
    }

    private static DashboardLayoutProfile NormalizeLayoutProfile(
        DashboardLayoutProfile profile,
        IReadOnlySet<string> knownCards)
    {
        var order = NormalizeCardOrder(profile.CardOrder, knownCards);
        var suppliedSpans = profile.CardSpans
            ?? new Dictionary<string, int>(StringComparer.Ordinal);
        var spans = DefaultCardSpans.ToDictionary(
            static pair => pair.Key,
            pair => suppliedSpans.TryGetValue(pair.Key, out var span)
                && SupportedCardSpans.Contains(span)
                    ? span
                    : pair.Value,
            StringComparer.Ordinal);
        var suppliedHeights = profile.CardHeights
            ?? new Dictionary<string, int>(StringComparer.Ordinal);
        var heights = suppliedHeights
            .Where(pair => knownCards.Contains(pair.Key) && pair.Value > 0)
            .ToDictionary(
                static pair => pair.Key,
                static pair =>
                {
                    var minimum = MinimumCardHeights.TryGetValue(pair.Key, out var value)
                        ? value
                        : 180;
                    return Math.Clamp(
                        minimum + (int)Math.Round(
                            (pair.Value - minimum) / (double)CardHeightStep,
                            MidpointRounding.AwayFromZero) * CardHeightStep,
                        minimum,
                        MaximumCardHeight);
                },
                StringComparer.Ordinal);
        var hidden = (profile.HiddenCards ?? [])
            .Where(knownCards.Contains)
            .Distinct(StringComparer.Ordinal)
            .Take(DefaultCardOrder.Length - 1)
            .ToArray();

        return profile with
        {
            SchemaVersion = 2,
            CardOrder = order,
            CardSpans = spans,
            CardHeights = heights,
            HiddenCards = hidden,
            UpdatedAt = profile.UpdatedAt == default
                ? DateTimeOffset.UtcNow
                : profile.UpdatedAt
        };
    }

    private static string[] NormalizeCardOrder(
        IEnumerable<string>? suppliedOrder,
        IReadOnlySet<string> knownCards)
    {
        var supplied = (suppliedOrder ?? [])
            .Where(knownCards.Contains)
            .Distinct(StringComparer.Ordinal)
            .Take(DefaultCardOrder.Length)
            .ToList();
        if (!supplied.Contains("usage-summary", StringComparer.Ordinal))
        {
            supplied.Insert(0, "usage-summary");
        }

        return supplied
            .Concat(DefaultCardOrder)
            .Distinct(StringComparer.Ordinal)
            .Take(DefaultCardOrder.Length)
            .ToArray();
    }
}
